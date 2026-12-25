using System.Buffers.Binary;
using System.Text.Json;
using ProvodkaNG.Core;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Recording;
using ProvodkaNG.Core.Witsml;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed class UsoArchiveReplayTests
{
    private static DspSettings Config(double rate = 500, DspSourceType type = DspSourceType.LegacySerial) =>
        new()
        {
            CarrierFreqHz = 16, FormatId = DspFrameFormat.Std, SampleRateHz = rate,
            SourceType = type, PortOrPath = @"COM9999", FirFilePath = @"Z:\archive-does-not-open-this.fir"
        };

    [Fact]
    public async Task UsesWriterMetadataAndOriginalLittleEndianSamplesAcrossSegments()
    {
        using var archive = new TestArchive();
        var cfg = Config();
        using (var writer = new TelemetryArchive(archive.Folder, _ => { }))
        {
            var handle = new object();
            writer.ObserveSignal(handle, new SignalSnapshot([1.25, -2.5], [100, 200], false)
                { History = new(cfg.ToNative(), 1, 100, 0, [], 0, null, null, null) }, new SensorOffsets());
            cfg = Config(400);
            writer.ObserveSignal(handle, new SignalSnapshot([8.5, 9.75], [300, 400], true)
                { History = new(cfg.ToNative(), 2, 300, 0, [], 2, null, null, null) }, new SensorOffsets());
        }
        string session = Directory.EnumerateDirectories(Path.Combine(archive.Folder, "USO32")).Single();
        var originalRaw = File.ReadAllBytes(Path.Combine(session, "1.raw"));
        var replayed = new List<SignalSnapshot>();
        await new UsoArchiveReplayService().ReplayAsync(session, replayed.Add, _ => { }, speed: 0);

        Assert.Collection(replayed,
            first =>
            {
                Assert.Equal(new[] { 1.25, -2.5 }, first.RawSamples);
                Assert.Equal(first.RawSamples, first.FilteredSamples);
                Assert.Equal(500, first.ReplaySampleRateHz);
                Assert.False(first.OverflowDetected);
                Assert.Null(first.History);
            },
            second =>
            {
                Assert.Equal(new[] { 8.5, 9.75 }, second.RawSamples);
                Assert.Equal(400, second.ReplaySampleRateHz);
                Assert.True(second.OverflowDetected);
                Assert.Null(second.History);
            });
        Assert.Equal(originalRaw, File.ReadAllBytes(Path.Combine(session, "1.raw")));
        Assert.False(File.Exists(Path.Combine(session, "frames.jsonl")));
    }

    [Fact]
    public async Task RawModulationIsActuallyDecodedIntoTheExpectedFrame()
    {
        using var archive = new TestArchive();
        archive.Segment(Config(128, DspSourceType.NewAdc32));
        byte[] expected = Enumerable.Range(0, 33).Select(i => (byte)(i % 16)).ToArray();
        var samples = Modulate(expected);
        archive.Block(0, samples.Length);
        archive.Raw(samples);
        var output = new List<FrameSnapshot>();
        int count = 0;
        await new UsoArchiveReplayService().ReplayAsync(archive.Folder, signal =>
        {
            Assert.InRange(signal.RawSamples.Length, 1, 512);
            count += signal.RawSamples.Length;
        }, output.Add, speed: 0);

        Assert.Equal(samples.Length, count);
        Assert.Equal(expected, Assert.Single(output).Vectors5Bit);
    }

    [Fact]
    public async Task RealReplayProjectsThreeToolfaceChannelsWithoutRewritingRawSamples()
    {
        using var archive = new TestArchive();
        archive.Segment(Config(128, DspSourceType.NewAdc32));
        var codes = Enumerable.Range(0, 33).Select(i => (byte)(i % 16)).ToArray();
        var samples = Modulate(codes);
        archive.Block(0, samples.Length);
        archive.Raw(samples);
        string file = Path.Combine(archive.Folder, "1.raw");
        var before = File.ReadAllBytes(file);
        var output = new List<FrameSnapshot>();
        await new UsoArchiveReplayService().ReplayForDisplayAsync(archive.Folder,
            _ => { }, output.Add, 80, speed: 0);
        var corrected = Assert.Single(output);
        Assert.Equal(108 * 360.0 / 254.0 + 80, corrected.OtkGravDeg, 5);
        Assert.Equal(224 * 360.0 / 254.0 + 80 - 360, corrected.OtkMagDeg, 5);
        Assert.Equal(186, corrected.OtkStatDeg, 5);
        output.Clear();
        await new UsoArchiveReplayService().ReplayForDisplayAsync(archive.Folder,
            _ => { }, output.Add, null, speed: 0);
        var detached = Assert.Single(output);
        Assert.True(double.IsNaN(detached.OtkGravDeg));
        Assert.True(double.IsNaN(detached.OtkMagDeg));
        Assert.True(double.IsNaN(detached.OtkStatDeg));
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task GapDoesNotJoinTwoFragmentsAndOverflowStaysMarkedInEveryChunk()
    {
        using var archive = new TestArchive();
        archive.Segment(Config(128, DspSourceType.NewAdc32));
        var samples = Modulate(new byte[33]);
        int half = samples.Length / 2;
        archive.Block(0, half);
        archive.Block(half + 17, samples.Length - half);
        archive.Block(samples.Length + 17, 700, flags: 1);
        archive.Raw(samples.Concat(new double[700]).ToArray());
        var output = new List<FrameSnapshot>();
        var blocks = new List<SignalSnapshot>();
        await new UsoArchiveReplayService().ReplayAsync(archive.Folder, blocks.Add, output.Add, speed: 0);

        Assert.Empty(output); // No sync-to-frame completion across the unrecorded samples.
        Assert.Equal(3, blocks.Count(x => x.OverflowDetected)); // inferred gap + both overflow chunks
        Assert.Equal(samples.Length + 700, blocks.Sum(x => x.RawSamples.Length));
    }

    [Theory]
    [InlineData(7, 3)]
    [InlineData(1, 3)]
    public async Task DoesNotSilentlyIgnoreUnindexedOrMissingSamples(int indexed, int actual)
    {
        using var archive = new TestArchive();
        archive.Segment(Config());
        archive.Block(0, indexed);
        archive.Raw(new double[actual]);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new UsoArchiveReplayService().ReplayAsync(archive.Folder, _ => { }, _ => { }, speed: 0));
        Assert.Contains("1.raw", error.Message);
    }

    [Fact]
    public async Task ReservedSourceTypeIsNotReplayedAsRawUso32()
    {
        Assert.Equal(new[] { 0, 1 }, Enum.GetValues<DspSourceType>().Select(source => (int)source));
        using var archive = new TestArchive();
        archive.Segment(Config(type: (DspSourceType)2));
        archive.Block(0, 3);
        archive.Raw(new[] { 1d, 2d, 3d });
        var signals = new List<SignalSnapshot>();
        var frames = new List<FrameSnapshot>();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new UsoArchiveReplayService().ReplayAsync(archive.Folder, signals.Add, frames.Add, speed: 0));
        Assert.Contains("segments.jsonl (line 1)", error.Message);
        Assert.Contains("Unsupported source", error.Message);
        Assert.Empty(signals);
        Assert.Empty(frames);
    }

    [Fact]
    public async Task CorruptMetadataReportsWhichFileAndLine()
    {
        using var archive = new TestArchive();
        File.WriteAllText(Path.Combine(archive.Folder, "segments.jsonl"), "{}");
        archive.Block(0, 3);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new UsoArchiveReplayService().ReplayAsync(archive.Folder, _ => { }, _ => { }, speed: 0));
        Assert.Contains("segments.jsonl (line 1)", error.Message);
    }

    [Fact]
    public async Task CancellationDuringReplayStopsBeforeTheNextChunk()
    {
        using var archive = new TestArchive();
        archive.Segment(Config());
        archive.Block(0, 1050);
        archive.Raw(new double[1050]);
        using var cts = new CancellationTokenSource();
        int calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new UsoArchiveReplayService().ReplayAsync(archive.Folder, _ => { calls++; cts.Cancel(); },
                _ => { }, speed: 0, cancellationToken: cts.Token));
        Assert.Equal(1, calls);
    }

    private static double[] Modulate(byte[] codes)
    {
        uint[] sync = [0xa5995a55u, 0x955aaa66u, 0x6969a9a6u, 0x596a5669u];
        uint[] words =
        [
            0x33339999u, 0x33cc9966u, 0x363c6369u, 0x36c36396u, 0x39336c66u, 0x39cc6c99u,
            0x3c3c9696u, 0x3cc39669u, 0x6369363cu, 0x639636c3u, 0x6666ccccu, 0x6699cc33u,
            0x6969c3c3u, 0x6996c33cu, 0x6c663933u, 0x6c9939ccu
        ];
        var samples = new List<double>(Enumerable.Repeat(0d, 100));
        void Add(uint word)
        {
            for (int i = 31; i >= 0; i--)
                for (int j = 0; j < 8; j++)
                    samples.Add((word & (1u << i)) == 0 ? -100000 : 100000);
        }

        foreach (uint s in sync) Add(s);
        foreach (byte c in codes) Add(words[c]);
        samples.AddRange(Enumerable.Repeat(0d, 160));
        return samples.ToArray();
    }

    private sealed class TestArchive : IDisposable
    {
        public string Folder { get; } = Directory.CreateTempSubdirectory("uso-replay-test-").FullName;

        public void Segment(DspSettings settings) =>
            Append("segments.jsonl", new { Segment = 1, _origin = 0, _reference = 0, Config = settings });

        public void Block(long first, int length, int flags = 0) =>
            Append("blocks.jsonl", new { Segment = 1, First = first, length, Flags = flags });

        public void Raw(double[] samples)
        {
            byte[] bytes = new byte[samples.Length * sizeof(double)];
            for (int i = 0; i < samples.Length; i++)
                BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(i * sizeof(double), sizeof(double)),
                    BitConverter.DoubleToInt64Bits(samples[i]));
            File.WriteAllBytes(Path.Combine(Folder, "1.raw"), bytes);
        }

        private void Append(string file, object row) =>
            File.AppendAllText(Path.Combine(Folder, file), JsonSerializer.Serialize(row) + "\n");

        public void Dispose() => Directory.Delete(Folder, recursive: true);
    }
}
