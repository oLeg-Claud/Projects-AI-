using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using ProvodkaNG.Core.Depth;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Protocols.Wits;
using ProvodkaNG.Core.Witsml;

namespace ProvodkaNG.Core;

public sealed record HistoricalValue(string Channel, int Vector, double Value, int Reliability,
    double TransmissionSeconds, double? MeasurementSeconds, DateTimeOffset? MeasurementUtc,
    double? UncertaintySeconds, DepthFix? Depth, string Quality);

public sealed record RecoveredFrame(int Segment, double SpSample, double SpSeconds, DateTimeOffset SpUtc,
    bool Historical, FrameSnapshot Frame, double?[] VectorSamples, HistoricalValue[] Measurements,
    bool PredictedSp = false, double PeriodSamples = 0);

// One writer per run session. Raw and filtered doubles are separate little-endian arrays.
// The filtered stream is a checkpoint of the actual live front end, including warm-up.
public sealed class TelemetryArchive : IDisposable, IAsyncDisposable
{
    private sealed record Plan(int Segment, long Origin, double Reference, DateTimeOffset Utc,
        double Delay, DspSettings Settings, byte[] Grid);
    private sealed record Layout(double At, double Zts, double Gk, double Ndm);
    private static readonly JsonSerializerOptions Json = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };
    private readonly string _folder;
    private readonly Action<string> _status;
    private readonly Channel<Action> _queue = Channel.CreateBounded<Action>(8192);
    private readonly Task _writer;
    private readonly long _zero = Stopwatch.GetTimestamp();
    private double Now => Stopwatch.GetElapsedTime(_zero).TotalSeconds;
    private FileStream? _raw, _filtered;
    private StreamWriter? _blocks;
    private object? _engine;
    private int _segment;
    private long _origin, _next, _nativeSegment;
    private double _reference;
    private DateTimeOffset _utc;
    private Layout? _layout;
    private readonly State _state = new();
    private int _failed;
    private int _sourceEpoch;
    private DepthSourceKind? _source;
    private readonly object _gate = new();

    public TelemetryArchive(string runDirectory, Action<string> status)
    {
        _folder = Path.Combine(runDirectory, "USO32", Guid.NewGuid().ToString("N"));
        _status = status;
        _writer = Task.Run(async () =>
        {
            try
            {
                await foreach (var action in _queue.Reader.ReadAllAsync()) action();
                Flush();
                if (_state.Plans.Count > 0) _state.Render(_folder, _status);
            }
            catch (Exception ex) { Fail(ex.Message); }
            finally { _blocks?.Dispose(); _raw?.Dispose(); _filtered?.Dispose(); }
        });
    }

    private void Fail(string reason)
    {
        if (Interlocked.Exchange(ref _failed, 1) == 0) _status("Архив УСО32 остановлен — " + reason);
        _queue.Writer.TryComplete();
    }
    private void Post(Action work)
    {
        if (_failed == 0 && !_queue.Writer.TryWrite(work)) Fail("очередь записи заполнена или закрыта");
    }
    private void Append<T>(string file, T entry)
    {
        Directory.CreateDirectory(_folder);
        File.AppendAllText(Path.Combine(_folder, file), JsonSerializer.Serialize(entry, Json) + "\n");
    }
    private void Flush() { _blocks?.Flush(); _raw?.Flush(); _filtered?.Flush(); }
    private void Source(DepthSourceKind source)
    {
        if (_source != source) { _source = source; ++_sourceEpoch; }
    }

    public void ObserveDepth(SensorDepths depth, SensorOffsets offsets)
    {
        lock (_gate)
        {
            Source(depth.Source);
            var now = Now;
            var epoch = _sourceEpoch;
            Post(() =>
            {
                SaveLayout(now, offsets);
                if (depth.Source == DepthSourceKind.WitsLevel0) return;
                var point = new DepthPoint(now, depth.Source, depth.BitMdM, depth.BottomHoleMdM,
                    epoch.ToString(), depth.TimestampUtc);
                _state.Depth.Add(point);
                Append("depth.jsonl", point);
            });
        }
    }

    public void ObserveWits(WitsInboundPacket packet, DepthSourceKind active)
    {
        lock (_gate)
        {
            Source(active);
            double t = Now + (packet.DepthTimeUtc - packet.ReceivedUtc).TotalSeconds;
            var point = new DepthPoint(t, DepthSourceKind.WitsLevel0, packet.BitMdM, packet.BottomHoleMdM,
                $"{_sourceEpoch}/{packet.ClockId}/{packet.ClockSegment}/{packet.GtiTimestampUtc.HasValue}",
                packet.ReceivedUtc, packet.GtiTimestampUtc, packet.RawFrame);
            Post(() =>
            {
                Append("wits.jsonl", point);
                if (active != DepthSourceKind.WitsLevel0) return;
                _state.Depth.Add(point);
                Append("depth.jsonl", point);
            });
        }
    }

    private void SaveLayout(double t, SensorOffsets offsets)
    {
        var current = new Layout(t, offsets.MkonecZtsM, offsets.MkonecGkZtsM, offsets.MkonecNdmM);
        if (_layout != null && (_layout with { At = t }) == current) return;
        _layout = current;
        _state.Layouts.Add(current);
        Append("layout.jsonl", current);
    }

    public void ObserveSignal(object engine, SignalSnapshot signal, SensorOffsets offsets)
    {
        if (signal.History is not { } h ||
            h.Config.SourceType is not (DspSourceType.LegacySerial or DspSourceType.NewAdc32)) return;
        double now = Now;
        var utc = DateTimeOffset.UtcNow;
        Post(() =>
        {
            int length = signal.RawSamples.Length;
            double fs = h.Config.SampleRateHz;
            bool reset = engine != _engine || h.Segment != _nativeSegment || _next != h.First || h.Flags != 0;
            if (reset)
            {
                _raw?.Dispose(); _filtered?.Dispose();
                _engine = engine;
                _nativeSegment = h.Segment;
                _origin = h.First;
                _segment++;
                _reference = now - (length - 1) / fs;
                _utc = utc.AddSeconds(_reference - now);
                Directory.CreateDirectory(_folder);
                _raw = File.Create(Path.Combine(_folder, $"{_segment}.raw"));
                _filtered = new FileStream(Path.Combine(_folder, $"{_segment}.filtered"), FileMode.CreateNew,
                    FileAccess.Write, FileShare.Read);
                Append("segments.jsonl", new { Segment = _segment, _origin, _reference, _utc,
                    h.Delay, Config = DspSettings.FromNative(h.Config) });
                _status($"Запись УСО32 · участок {_segment} · {fs:G6} Гц");
            }
            SaveLayout(_reference + (h.First - _origin) / fs, offsets);
            _raw!.Write(MemoryMarshal.AsBytes(signal.RawSamples.AsSpan()));
            _filtered!.Write(MemoryMarshal.AsBytes(signal.FilteredSamples.AsSpan()));
            _next = h.First + length;
            _blocks ??= new StreamWriter(Path.Combine(_folder, "blocks.jsonl"), true);
            _blocks.WriteLine(JsonSerializer.Serialize(new { Segment = _segment, h.First, length,
                h.Flags, h.BatchIndex, h.BatchOffset, h.BatchMs, now, utc }, Json));
            if (h.Grids.Length == 0) return;
            Flush();
            foreach (var grid in h.Grids)
            {
                var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<HistoryGrid>(in grid)).ToArray();
                var plan = new Plan(_segment, _origin, _reference, _utc, h.Delay, DspSettings.FromNative(h.Config), bytes);
                Append("plans.jsonl", plan);
                _state.Plans.Add(plan);
                _state.Decode(_folder, plan);
            }
            _state.Render(_folder, _status);
        });
    }

    public bool LastCloseTimedOut { get; private set; }
    public bool IsCompleted => _writer.IsCompleted;

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        try
        {
            if (!_writer.Wait(TimeSpan.FromSeconds(10)))
            {
                LastCloseTimedOut = true;
                _status("Предупреждение: запись архива УСО32 не успела завершиться за 10 с");
            }
        }
        catch
        {
            // Never crash shutdown if archive writer faulted
        }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        try
        {
            await _writer.ConfigureAwait(false);
        }
        catch
        {
            // Never crash shutdown if archive writer faulted
        }
    }

    public static IEnumerable<RecoveredFrame> Read(string runDirectory)
    {
        var path = Path.Combine(runDirectory, "USO32");
        if (!Directory.Exists(path)) yield break;
        foreach (var file in Directory.EnumerateFiles(path, "frames.jsonl", SearchOption.AllDirectories))
        {
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } row) yield return JsonSerializer.Deserialize<RecoveredFrame>(row, Json)!;
        }
    }

    /// <summary>Read-only projection of raw recovered measurements for the selected run.
    /// Storage remains in the instrument coordinate system, including after rebuild.</summary>
    public static IEnumerable<RecoveredFrame> ReadForDisplay(string runDirectory, double offsetDeg)
        => Read(runDirectory).Select(row => ArchivedToolfaceProjection.Project(row, offsetDeg));

    public void Rebuild() => Post(() =>
    {
        Flush();
        try { RebuildRun(Directory.GetParent(_folder)!.Parent!.FullName, _status, depthOnly: true); }
        catch (Exception ex) { _status("Ошибка пересчёта архива УСО32 — " + ex.Message); }
    });

    public static void RebuildRun(string runDirectory, Action<string> status, bool depthOnly = false)
    {
        var root = Path.Combine(runDirectory, "USO32");
        if (!Directory.Exists(root)) { status("Нет записи УСО32"); return; }
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            IEnumerable<T> Rows<T>(string file) => File.Exists(Path.Combine(folder, file))
                ? File.ReadLines(Path.Combine(folder, file)).Select(line => JsonSerializer.Deserialize<T>(line, Json)!)
                : [];
            var state = new State();
            foreach (var point in Rows<DepthPoint>("depth.jsonl")) state.Depth.Add(point);
            state.Layouts.AddRange(Rows<Layout>("layout.jsonl"));
            if (depthOnly && File.Exists(Path.Combine(folder, "frames.jsonl")))
            {
                state.Rebind(folder, Rows<RecoveredFrame>("frames.jsonl"), status);
                continue;
            }
            foreach (var plan in Rows<Plan>("plans.jsonl")) state.Decode(folder, plan);
            state.Render(folder, status);
        }
    }

    private sealed class State
    {
        public readonly HistoricalDepth Depth = new();
        public readonly List<Layout> Layouts = new();
        public readonly List<Plan> Plans = new();
        private readonly Dictionary<int, SortedDictionary<long, (Plan Plan, HistoryGrid Grid, HistoryNative.Result Data)>> _frames = new();
        private int _missing;
        private int _nextHistoricalNumber = -1;

        // Read only the preamble neighbourhood, always within the same recording segment.
        // The native correlator applies the exact format/carrier tolerance including pauses.
        private static unsafe bool Previous(FileStream input, Plan plan, in DspConfigNative config,
            HistoryGrid next, int intervals, double[] profile, out HistoryGrid earlier)
        {
            earlier = next;
            double expected = next.Sp - intervals * next.Period;
            double margin = intervals * next.Period * 0.01 + 32 * next.Step;
            if (expected + margin < plan.Origin) return false;
            long from = Math.Max(plan.Origin, (long)Math.Floor(expected - margin));
            input.Position = checked((from - plan.Origin) * sizeof(double));
            // Include the confirming SP only once to initialise the signed reference profile.
            double referenceSpan = profile[6] == 0 && intervals == 1 ? next.Period : 0;
            int n = (int)Math.Min(Math.Ceiling(referenceSpan + 2 * margin + DspConstants.SyncSamples * next.Step + 4),
                (input.Length - input.Position) / sizeof(double));
            if (n < 2) return false;
            var samples = new double[n];
            input.ReadExactly(MemoryMarshal.AsBytes(samples.AsSpan()));
            fixed (double* shape = profile)
            fixed (double* ptr = samples)
            {
                int status = HistoryNative.Previous(in config, ref earlier, intervals, shape, from, ptr, n);
                if (status == (int)DspStatusCode.NotFound) return false;
                if (status != 0 || !(earlier.Sp < next.Sp && earlier.Sp >= plan.Origin))
                    throw new InvalidDataException("Ошибка обратного поиска СП");
                return true;
            }
        }

        private static List<HistoryGrid> TraceBack(FileStream input, Plan plan, DspConfigNative config,
            HistoryGrid next, SortedDictionary<long, (Plan Plan, HistoryGrid Grid, HistoryNative.Result Data)> known)
        {
            var reverse = new List<HistoryGrid>();
            var profile = new double[13];
            next.Sp += next.PriorCount * next.Period;
            while (next.Sp > plan.Origin)
            {
                if (!Previous(input, plan, config, next, 1, profile, out var earlier))
                {
                    if (!Previous(input, plan, config, next, 2, profile, out earlier)) break;
                    // One lost preamble with a unique frame number between two anchors.
                    var predicted = earlier;
                    predicted.Sp += earlier.Period;
                    predicted.SyncPct = -1;
                    reverse.Add(predicted);
                }
                reverse.Add(earlier);
                if (known.Keys.Any(k => Math.Abs(k - earlier.Sp) < earlier.Period * 0.1)) break;
                next = earlier;
            }
            reverse.Reverse();
            return reverse;
        }

        public unsafe void Decode(string folder, Plan plan)
        {
            if (plan.Grid.Length != sizeof(HistoryGrid)) throw new InvalidDataException("Версия сетки СП");
            var grid = MemoryMarshal.Read<HistoryGrid>(plan.Grid);
            var config = plan.Settings.ToNative();
            bool replay = grid.PriorCount > 0;
            if (!(grid.Period > 0 && grid.Period < 10_000_000) || grid.PriorCount is < 0 or > 10000)
                throw new InvalidDataException("Период СП");
            if (!_frames.TryGetValue(plan.Segment, out var frames)) _frames[plan.Segment] = frames = new();
            using var input = replay ? File.Open(Path.Combine(folder, $"{plan.Segment}.filtered"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null;
            if (!(grid.Step > 0 && grid.Step < 1000) || !double.IsFinite(grid.Sp))
                throw new InvalidDataException("Координаты СП");
            List<HistoryGrid> track = input == null ? [grid] : TraceBack(input, plan, config, grid, frames);
            int count = track.Count;
            for (int i = 0; i < count; i++)
            {
                grid = track[i];
                if (grid.Sp < plan.Origin) { ++_missing; continue; }
                var existing = frames.Keys.FirstOrDefault(key => Math.Abs(key - grid.Sp) < grid.Period * 0.1, -1L);
                if (existing >= 0 && replay && (frames[existing].Grid.SyncPct >= 0 || grid.SyncPct < 0)) continue;
                long from = Math.Max(plan.Origin, (long)Math.Floor(grid.Sp - 8 * grid.Step));
                double[] samples = [];
                if (input != null)
                {
                    input.Position = checked((from - plan.Origin) * sizeof(double));
                    int available = (int)Math.Min(Math.Ceiling(grid.Period + 16 * grid.Step + 3),
                        (input.Length - input.Position) / sizeof(double));
                    if (available < 2) { ++_missing; continue; }
                    samples = new double[available];
                    input.ReadExactly(MemoryMarshal.AsBytes(samples.AsSpan()));
                    // Overlapping plans have separate local indices. Number only new rows.
                    grid.FrameNumber = existing >= 0 ? frames[existing].Grid.FrameNumber : _nextHistoricalNumber;
                }
                fixed (double* ptr = samples)
                {
                    if (HistoryNative.Decode(in config, in grid, from, ptr, samples.Length, out var result) != 0)
                    { ++_missing; continue; }
                    grid.Sp = result.ResolvedSp;
                    if (existing >= 0) frames.Remove(existing);
                    else if (replay) --_nextHistoricalNumber;
                    frames[(long)Math.Round(grid.Sp)] = (plan, grid, result);
                }
            }
        }

        private unsafe RecoveredFrame Bind(Plan plan, HistoryGrid grid, HistoryNative.Result data)
        {
            var frame = FrameSnapshot.FromNative(in data.Frame);
            double fs = plan.Settings.SampleRateHz;
            double Time(double sample) => plan.Reference + (sample - plan.Origin - Math.Max(plan.Delay, 0)) / fs;
            DateTimeOffset Utc(double time) => plan.Utc.AddSeconds(time - plan.Reference);
            double sp = Time(grid.Sp);
            var positions = new double?[frame.Vectors5Bit.Length];
            var values = new List<HistoricalValue>();
            bool direct = frame.FormatId is DspFrameFormat.Std or DspFrameFormat.StdGk;
            void Add(string name, int vector, double value, int quality, double tx, double? center, double? uncertainty)
            {
                if (!double.IsFinite(value) || value <= -9000) return;
                double? at = center.HasValue && plan.Delay >= 0 ? (name == "OTK_STATIC" ? sp : tx) - center : null;
                var fix = Locate(name, at);
                string status = quality < plan.Settings.DcpThreshold || frame.CrcValid == 0 ? "low-quality"
                    : at == null ? "unknown-time" : "estimated";
                values.Add(new(name, vector, value, quality, tx, at, at.HasValue ? Utc(at.Value) : null,
                    at.HasValue ? uncertainty : null, fix, status));
            }
            // Nominal midpoints for unsynchronised cycles, not measured timestamps.
            const double cycle = 2.097152, poll = 2.097;
            const double age = (cycle + poll) / 2;
            const double angles = 1.114112 + age;
            int q = frame.Reliabilities.Length == 0 ? 0 : frame.Reliabilities.Min();
            if (frame.FormatId is not (DspFrameFormat.Geomash or DspFrameFormat.GeomashRetr
                or DspFrameFormat.Geomash256 or DspFrameFormat.Geomash256Retr))
            {
                foreach (var (name, value) in new (string, double)[] {
                    ("ZU",frame.ZuDeg), ("AZ",frame.AzTrueDeg), ("HX",frame.Hx), ("HY",frame.Hy), ("HZ",frame.Hz),
                    ("G",frame.GTotal), ("H",frame.HTotal), ("DIP",frame.DipCalcDeg) })
                    Add(name, -1, value, q, sp, direct ? angles : null, age);
            }
            for (int i = 0; i < positions.Length; i++)
            {
                if (data.Positions[i] < 0) continue; // pause in a repeater format
                positions[i] = data.Positions[i];
                int kind = data.Kinds[i];
                if (kind == 0 || i == 0) continue;
                string channel = kind switch { 1 => "OTK", 2 => "AZ_OTK", 3 => "OTK_STATIC", 4 => "GK",
                    5 => "GK_UP_NDM", _ => "GK_DN_NDM" };
                if (positions[i-1] is not double start) continue;
                double tx = Time(start);
                int rel = Math.Min(frame.Reliabilities[i-1], frame.Reliabilities[i]);
                bool gk = kind == 4;
                // The first window after start may not yet be populated.
                bool timed = direct && (!gk || tx - plan.Reference >= 9 * cycle);
                Add(channel, i-1, data.Values[i], rel, tx, timed ? (gk ? 4 * cycle + age : angles) : null, age);
            }
            return new(plan.Segment, grid.Sp, sp, Utc(sp), grid.PriorCount > 0, frame, positions, values.ToArray(),
                grid.SyncPct < 0, grid.Period);
        }

        private DepthFix? Locate(string name, double? seconds)
        {
            if (seconds is not double t) return null;
            var layout = Layouts.LastOrDefault(l => l.At <= t);
            if (layout == null) return Depth.At(t, 0) with { Sensor = null, Status = "unknown-layout" };
            return Depth.At(t, name == "GK" ? layout.Gk :
                name.EndsWith("_NDM", StringComparison.Ordinal) ? layout.Ndm : layout.Zts);
        }

        public void Rebind(string folder, IEnumerable<RecoveredFrame> rows, Action<string> status)
        {
            string file = Path.Combine(folder, "frames.jsonl");
            int count = 0;
            using (var output = new StreamWriter(file + ".tmp"))
            {
                foreach (var row in rows)
                {
                    var values = row.Measurements.Select(m => m with
                        { Depth = Locate(m.Channel, m.MeasurementSeconds) }).ToArray();
                    output.WriteLine(JsonSerializer.Serialize(row with { Measurements = values }, Json));
                    count++;
                }
            }
            File.Move(file + ".tmp", file, true);
            status($"УСО32 · привязка пересчитана · кадров {count}");
        }

        public void Render(string folder, Action<string> status)
        {
            string file = Path.Combine(folder, "frames.jsonl");
            int total = 0, historical = 0;
            using (var output = new StreamWriter(file + ".tmp"))
            {
                foreach (var segment in _frames.OrderBy(x => x.Key))
                foreach (var item in segment.Value.Values)
                {
                    var row = Bind(item.Plan, item.Grid, item.Data);
                    output.WriteLine(JsonSerializer.Serialize(row, Json));
                    total++;
                    if (row.Historical) historical++;
                }
            }
            File.Move(file + ".tmp", file, true);
            status($"УСО32 · кадров {total} · из истории {historical} · пропусков {_missing}");
        }
    }
}
