using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;

namespace ProvodkaNG.Core.Recording;

/// <summary>Read-only playback of the numbered raw streams in one saved USO32 session.</summary>
public sealed class UsoArchiveReplayService
{
    private const int SamplesPerChunk = 512;
    private const int MaxIndexLine = 32 * 1024;
    private const int Overflow = 1;
    private const int Discontinuity = 2;
    private static readonly JsonSerializerOptions ArchiveJson = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private sealed class Segment
    {
        [JsonPropertyName("Segment")]
        public required int SegmentId { get; init; }
        [JsonPropertyName("_origin")]
        public required long Origin { get; init; }
        [JsonPropertyName("_reference")]
        public required double Reference { get; init; }
        public required JsonElement Config { get; init; }
    }

    private sealed class Block
    {
        public required int Segment { get; init; }
        public required long First { get; init; }
        [JsonPropertyName("length")]
        public required int Length { get; init; }
        public required int Flags { get; init; }
    }

    private sealed record IndexRow<T>(T Value, long Line);

    /// <summary>
    /// Plays raw samples, not the saved filtered stream, using an isolated engine for each segment.
    /// The archive does not persist the original front-end filter state or custom FIR coefficients;
    /// playback therefore uses the isolated engine defaults and may decode differently from live.
    /// Callbacks run on a background thread. A speed of zero plays without waiting.
    /// </summary>
    public Task ReplayAsync(string sessionDirectory, Action<SignalSnapshot> onSignal, Action<FrameSnapshot> onFrame,
        double speed = 1.0, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionDirectory);
        ArgumentNullException.ThrowIfNull(onSignal);
        ArgumentNullException.ThrowIfNull(onFrame);
        if (!double.IsFinite(speed) || speed < 0)
            throw new ArgumentOutOfRangeException(nameof(speed), "Replay speed must be finite and non-negative.");
        string folder = Path.GetFullPath(sessionDirectory);
        return Task.Run(() => ReplayCoreAsync(folder, onSignal, onFrame, speed, cancellationToken,
            projectToolface: false, runOffsetDeg: null), cancellationToken);
    }

    /// <summary>Presentation playback: apply the archived run's offset only to actually observed
    /// toolface events. Unobserved channels and detached archives remain unavailable.</summary>
    public Task ReplayForDisplayAsync(string sessionDirectory, Action<SignalSnapshot> onSignal,
        Action<FrameSnapshot> onFrame, double? runOffsetDeg, double speed = 1.0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionDirectory);
        ArgumentNullException.ThrowIfNull(onSignal);
        ArgumentNullException.ThrowIfNull(onFrame);
        if (!double.IsFinite(speed) || speed < 0)
            throw new ArgumentOutOfRangeException(nameof(speed));
        string folder = Path.GetFullPath(sessionDirectory);
        return Task.Run(() => ReplayCoreAsync(folder, onSignal, onFrame, speed, cancellationToken,
            projectToolface: true, runOffsetDeg: runOffsetDeg), cancellationToken);
    }

    private static async Task ReplayCoreAsync(string folder, Action<SignalSnapshot> onSignal,
        Action<FrameSnapshot> onFrame, double speed, CancellationToken ct,
        bool projectToolface, double? runOffsetDeg)
    {
        const string segmentsFile = "segments.jsonl", blocksFile = "blocks.jsonl";
        await using var segments = Rows<Segment>(Path.Combine(folder, segmentsFile), ct).GetAsyncEnumerator(ct);
        await using var blocks = Rows<Block>(Path.Combine(folder, blocksFile), ct).GetAsyncEnumerator(ct);
        bool more = await blocks.MoveNextAsync().ConfigureAwait(false);
        int previousSegment = 0;
        double? startReference = null;
        double lastEnd = 0;
        long start = 0;
        var bytes = new byte[SamplesPerChunk * sizeof(double)];
        var samples = new double[SamplesPerChunk];

        while (await segments.MoveNextAsync().ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var row = segments.Current;
            var info = row.Value;
            if (info.SegmentId <= previousSegment || info.Origin < 0 || !double.IsFinite(info.Reference))
                throw Bad(segmentsFile, row.Line, "Invalid or unordered segment id, origin or reference time.");
            previousSegment = info.SegmentId;

            var config = ReadConfig(info.Config, row.Line);
            if (!more || blocks.Current.Value.Segment != info.SegmentId)
                throw Bad(segmentsFile, row.Line, $"No indexed sample blocks for segment {info.SegmentId}.");

            string rawName = info.SegmentId.ToString(CultureInfo.InvariantCulture) + ".raw";
            await using var raw = OpenRead(Path.Combine(folder, rawName));
            if (raw.Length == 0 || raw.Length % sizeof(double) != 0)
                throw Bad(rawName, null, "Expected a nonempty stream of little-endian 64-bit samples.");

            List<FrameSnapshot> recovered = [];
            SignalSnapshot? pending = null;
            using var engine = new DspEngineClient(config);
            engine.SignalBlockReceived += (_, signal) => pending = signal;
            double grav = double.NaN, mag = double.NaN, stat = double.NaN;
            if (projectToolface)
            {
                engine.VectorDecoded += (_, reading) =>
                {
                    if (reading.VectorIndex == 0) grav = mag = stat = double.NaN;
                };
                engine.ToolfaceReceived += (_, reading) =>
                {
                    switch (reading.Channel)
                    {
                        case DspToolfaceChannel.Gravity: grav = reading.AngleDeg; break;
                        case DspToolfaceChannel.Magnetic: mag = reading.AngleDeg; break;
                        case DspToolfaceChannel.Static: stat = reading.AngleDeg; break;
                    }
                };
            }
            engine.FrameCompleted += (_, frame) =>
            {
                recovered.Add(projectToolface
                    ? ArchivedToolfaceProjection.Project(frame with
                        { OtkGravDeg = grav, OtkMagDeg = mag, OtkStatDeg = stat }, runOffsetDeg)
                    : frame);
                grav = mag = stat = double.NaN;
            };

            // Preserve the recorded gaps between acquisition segments without padding the DSP input.
            startReference ??= info.Reference;
            double baseTime = Math.Max(lastEnd, info.Reference - startReference.Value);
            if (!double.IsFinite(baseTime))
                throw Bad(segmentsFile, row.Line, "Segment reference is outside the replay timeline.");
            if (start == 0) start = Stopwatch.GetTimestamp();

            long next = info.Origin;
            bool firstBlock = true;
            while (more && blocks.Current.Value.Segment == info.SegmentId)
            {
                ct.ThrowIfCancellationRequested();
                var blockRow = blocks.Current;
                Block block = blockRow.Value;
                if (block.First < next || (firstBlock && block.First != info.Origin) ||
                    block.Length <= 0 || block.First > long.MaxValue - block.Length ||
                    (block.Flags & ~(Overflow | Discontinuity)) != 0)
                    throw Bad(blocksFile, blockRow.Line, "Invalid sample index, block length or flags.");
                if ((long)block.Length * sizeof(double) > raw.Length - raw.Position)
                    throw Bad(rawName, null, $"Raw stream is shorter than {blocksFile} line {blockRow.Line} requires.");

                for (int offset = 0; offset < block.Length;)
                {
                    ct.ThrowIfCancellationRequested();
                    int count = Math.Min(SamplesPerChunk, block.Length - offset);
                    int flags = offset == 0 ? block.Flags : block.Flags & Overflow;
                    if (offset == 0 && block.First > next)
                        flags |= Discontinuity;
                    try
                    {
                        await raw.ReadExactlyAsync(bytes.AsMemory(0, count * sizeof(double)), ct).ConfigureAwait(false);
                    }
                    catch (EndOfStreamException ex)
                    {
                        throw Bad(rawName, null, "Raw stream ended during replay.", ex);
                    }
                    for (int i = 0; i < count; i++)
                    {
                        samples[i] = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(
                            bytes.AsSpan(i * sizeof(double), sizeof(double))));
                        if (!double.IsFinite(samples[i]))
                            throw Bad(rawName, null, $"Non-finite sample at source index {block.First + offset + i}.");
                    }

                    double due = baseTime + (block.First - info.Origin + offset + count) / config.SampleRateHz;
                    await PaceAsync(start, due, speed, ct).ConfigureAwait(false);
                    pending = null;
                    recovered.Clear();
                    if ((flags & (Overflow | Discontinuity)) != 0)
                        grav = mag = stat = double.NaN;
                    var status = engine.PushSampleBlock(samples.AsSpan(0, count), flags);
                    if (status != DspStatusCode.Ok || pending is null)
                        throw new InvalidOperationException($"DSP rejected replay segment {info.SegmentId}: {status}.");
                    ct.ThrowIfCancellationRequested();
                    // Deliberately drop the native live-archive marker; replay is not a new acquisition.
                    onSignal(new SignalSnapshot(pending.RawSamples, pending.FilteredSamples, pending.OverflowDetected)
                        { ReplaySampleRateHz = config.SampleRateHz });
                    foreach (var frame in recovered)
                    {
                        ct.ThrowIfCancellationRequested();
                        onFrame(frame);
                    }
                    offset += count;
                    lastEnd = due;
                }

                firstBlock = false;
                next = block.First + block.Length;
                more = await blocks.MoveNextAsync().ConfigureAwait(false);
            }
            if (raw.Position != raw.Length)
                throw Bad(rawName, null, "Raw stream contains samples not indexed in blocks.jsonl.");
        }

        if (previousSegment == 0)
            throw Bad(segmentsFile, null, "No recording segments were found.");
        if (more)
            throw Bad(blocksFile, blocks.Current.Line, "Block refers to an unknown or unordered segment.");
    }

    private static DspSettings ReadConfig(JsonElement data, long line)
    {
        const string file = "segments.jsonl";
        if (data.ValueKind != JsonValueKind.Object ||
            new[] { "SourceType", "SampleRateHz", "CarrierFreqHz", "FormatId", "Ncod" }
                .Any(key => !data.TryGetProperty(key, out _)))
            throw Bad(file, line, "Segment lacks the mandatory DSP configuration.");
        DspSettings cfg;
        try { cfg = data.Deserialize<DspSettings>(ArchiveJson)!; }
        catch (JsonException ex) { throw Bad(file, line, "Invalid DSP configuration.", ex); }

        if (cfg.SourceType is not (DspSourceType.LegacySerial or DspSourceType.NewAdc32) ||
            !Enum.IsDefined(cfg.FormatId) || cfg.Ncod is < 0 or > 1 ||
            !double.IsFinite(cfg.SampleRateHz) || cfg.SampleRateHz is < 1 or > 100_000 ||
            !double.IsFinite(cfg.CarrierFreqHz) || cfg.CarrierFreqHz is < 1 or > 20 ||
            !double.IsFinite(cfg.RefHopNt) || !double.IsFinite(cfg.RefDipDeg) ||
            !double.IsFinite(cfg.RefDecDeg) || !double.IsFinite(cfg.RefAzOpDeg) ||
            !double.IsFinite(cfg.KgkZts))
            throw Bad(file, line, "Unsupported source, format, frequency, coding, or calibration settings.");

        // Timing depends on SourceType, but do not open any archived device or external filter path.
        cfg.PortOrPath = string.Empty;
        cfg.FirFilePath = string.Empty;
        return cfg;
    }

    private static async Task PaceAsync(long start, double due, double speed, CancellationToken ct)
    {
        if (speed == 0) return;
        while (true)
        {
            double remaining = due / speed - Stopwatch.GetElapsedTime(start).TotalSeconds;
            if (remaining <= 0) return;
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(remaining, 0.001, 1)), ct).ConfigureAwait(false);
        }
    }

    private static async IAsyncEnumerable<IndexRow<T>> Rows<T>(string path,
        [EnumeratorCancellation] CancellationToken ct) where T : class
    {
        string name = Path.GetFileName(path);
        await using var input = OpenRead(path);
        using var reader = new StreamReader(input, new UTF8Encoding(false, true));
        var prefix = new StringBuilder();
        var buffer = new char[4096];
        long line = 1;
        while (true)
        {
            int read;
            try { read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false); }
            catch (DecoderFallbackException ex) { throw Bad(name, line, "Invalid index encoding.", ex); }
            if (read == 0) break;
            for (int i = 0; i < read; i++)
            {
                if (buffer[i] == '\n')
                {
                    if (ParseLine<T>(prefix, name, line) is { } row) yield return row;
                    line++;
                    prefix.Clear();
                }
                else
                {
                    if (prefix.Length >= MaxIndexLine) throw Bad(name, line, "Index line is too large.");
                    prefix.Append(buffer[i]);
                }
            }
        }
        if (prefix.Length > 0 && ParseLine<T>(prefix, name, line) is { } finalRow)
            yield return finalRow;
    }

    private static IndexRow<T>? ParseLine<T>(StringBuilder text, string file, long line) where T : class
    {
        string value = text.ToString();
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            return new(JsonSerializer.Deserialize<T>(value, ArchiveJson)
                ?? throw Bad(file, line, "Null index entry."), line);
        }
        catch (JsonException ex) { throw Bad(file, line, "Invalid JSON index entry.", ex); }
    }

    private static FileStream OpenRead(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Bad(Path.GetFileName(path), null, "Cannot open the saved archive file for reading.", ex);
        }
    }

    private static InvalidDataException Bad(string file, long? line, string description, Exception? cause = null) =>
        new($"{file}{(line.HasValue ? $" (line {line})" : "")}: {description}", cause);
}
