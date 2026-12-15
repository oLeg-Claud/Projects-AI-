using ProvodkaNG.Core;
using ProvodkaNG.Core.Depth;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Protocols.Wits;
using ProvodkaNG.Core.Witsml;
using Xunit;

namespace ProvodkaNG.Tests;

public class HistoricalTelemetryTests
{
    [Fact]
    public void DepthUsesStationTimeWithSignedOffsetAndSeparateChannels()
    {
        var clock = new WitsClock();
        var profile = WitsMappingProfile.CreateDefault();
        var start = new DateTimeOffset(2026,12,14,12,0,0,TimeSpan.Zero);
        var history = new HistoricalDepth();
        foreach (var (time,bit,delay) in new[]{("120000","2500",37),("120010","2500.1",49)})
        {
            var p = clock.Align(WitsCodec.TryParseInboundPacket($"0105261214\n0106{time}\n0108{bit}\n01102600", profile, start.AddSeconds(delay))!);
            history.Add(new((p.DepthTimeUtc-start).TotalSeconds, DepthSourceKind.WitsLevel0,
                p.BitMdM,p.BottomHoleMdM,"A",p.ReceivedUtc,p.GtiTimestampUtc));
        }
        var fix = history.At(42,12);
        Assert.Equal(2488.05,fix.Sensor!.Value,5);
        Assert.Equal(2600,fix.Hole);
        Assert.Null(history.At(50,12).Bit);
        history.Add(new(52,DepthSourceKind.WitsLevel0,2499,null,"A",start));
        Assert.Equal(2499.55,history.At(49.5,0).Bit!.Value,4);
        Assert.Null(history.At(49.5,0).Hole);
        history.Add(new(55,DepthSourceKind.WitsLevel0,2500,2600,"B",start));
        Assert.Null(history.At(54,0).Sensor);
        history.Add(new(56,DepthSourceKind.WitsLevel0,2100,2600,"B",start));
        Assert.Equal("jump",history.At(55.5,0).Status);
        history.Add(new(58,DepthSourceKind.Manual,2300,2600,"C",start));
        Assert.Null(history.At(57,0).Bit);
        Assert.Equal(2300,history.At(58,0).Bit);
    }

    [Fact]
    public unsafe void DirectFrame_UsesFourGammaWindowsAndSeparateSensorOffsets()
    {
        var root = Directory.CreateTempSubdirectory("uso-direct-");
        try
        {
            var cfg = DspEngineClient.CreateDefaultSettings();
            cfg.SampleRateHz = 500;
            cfg.FormatId = DspFrameFormat.StdGk;
            var grid = new HistoryGrid { Sp = 12000, Step = 1, Period = 17888, FrameNumber = 1 };
            for (int i = 0; i < 39; i++)
            {
                grid.VectorStart[i] = grid.Sp + 1664 + 416 * i;
                grid.Quality[i] = 90;
                grid.Codes[i] = (byte)(i % 31);
            }
            var offsets = new SensorOffsets { MkonecGkZtsM = 14, MkonecZtsM = 12 };
            using (var recorder = new TelemetryArchive(root.FullName, _ => { }))
            {
                var history = new HistoryBlock(cfg.ToNative(), 1, 0, 0, [grid], 0, 900, 2000, 0);
                recorder.ObserveSignal(this, new SignalSnapshot(new double[31000], new double[31000], false)
                    { History = history }, offsets);
                var utc = DateTimeOffset.UtcNow;
                for (int t = -65; t <= 0; t += 5)
                    recorder.ObserveWits(new WitsInboundPacket(utc, "", new Dictionary<string,string>(), 2600, 2500,
                        utc.AddSeconds(t - 37)) { DepthTimeUtc = utc.AddSeconds(t) }, DepthSourceKind.WitsLevel0);
            }
            var frame = Assert.Single(TelemetryArchive.Read(root.FullName));
            var gamma = frame.Measurements.Where(m => m.Channel == "GK").ToArray();
            Assert.Equal(new[]{3,14,25,35}, gamma.Select(m => m.Vector));
            Assert.All(gamma, m =>
            {
                Assert.Equal(2486, m.Depth!.Sensor);
                Assert.Equal(10.485684, m.TransmissionSeconds - m.MeasurementSeconds!.Value, 5);
            });
            Assert.Equal(2488, frame.Measurements.Single(m => m.Channel == "ZU").Depth!.Sensor);
            Assert.Equal(4, gamma.Select(m => m.MeasurementSeconds).Distinct().Count());
            var folder = Directory.GetDirectories(Path.Combine(root.FullName, "USO32")).Single();
            File.Delete(Path.Combine(folder, "1.filtered"));
            File.Delete(Path.Combine(folder, "plans.jsonl"));
            TelemetryArchive.RebuildRun(root.FullName, _ => { }, depthOnly: true);
            var rebound = Assert.Single(TelemetryArchive.Read(root.FullName));
            Assert.Equal(frame.Measurements, rebound.Measurements);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(0, -1, 0)]
    [InlineData(1, 4, 0)]
    [InlineData(0, 4, 3)]
    [InlineData(1, -2, 0)]
    [InlineData(0, -3, 0)]
    public void ReverseSearch_TracksChangingPeriodsFromLateLock(int codebook, int missing, int cut)
    {
        // Independent transmitter on the 500 Hz grid. The search was only started
        // two frames before confirmation. Most of the recording precedes it.
        uint[] words = codebook == 0
            ? [0xa5995a55, 0x955aaa66, 0x6969a9a6, 0x596a5669]
            : [0x9955a956, 0x595a6966, 0x99a9aa5a, 0x56665aa9];
        uint[] codes = codebook == 0
            ? [0x33339999,0x33cc9966,0x363c6369,0x36c36396,0x39336c66,
               0x39cc6c99,0x3c3c9696,0x3cc39669,0x6369363c,0x639636c3]
            : [0xa95a9a69,0x565a6569,0x59aa6a99,0xa6aa9599,0x659656a5,
               0x9a96a9a5,0x9566a655,0x6a665955,0x5556999a,0x55a99965];
        int[] periods = [20124,20129,20136,20144,20144,20160,20170,20180,20175,20165];
        if (missing == -3) periods[0] = 20196; // main peak outside ±32 samples
        var starts = new List<int> { 0 };
        foreach (int period in periods) starts.Add(starts[^1] + period);
        int origin = starts[cut];
        var samples = new double[starts[^1] - origin + 2100];
        for (int i = cut; i < starts.Count; ++i)
        {
            double chip = periods[Math.Min(i, periods.Length - 1)] / 1312.0;
            if (i < periods.Length)
            {
                // Both ends carry the frame identifier even if the SP is erased.
                foreach (int slot in new[] { 0, 36 })
                {
                    int start = 128 + slot * 32;
                    for (int j = (int)Math.Ceiling(start * chip); j < (start + 32) * chip && j < periods[i]; j++)
                    {
                        int bit = (int)(j / chip) - start;
                        samples[starts[i] - origin + j] = ((codes[i] >> (31 - bit)) & 1) == 1 ? 1 : -1;
                    }
                }
            }
            if (i == missing || (missing == -2 && i is 4 or 5)) continue;
            for (int j = 0; j < 128 * chip; j++)
            {
                int bit = (int)(j / chip);
                samples[starts[i] - origin + j] = ((words[bit / 32] >> (31 - bit % 32)) & 1) == 1 ? 1 : -1;
            }
        }
        var root = Directory.CreateTempSubdirectory("uso-drift-");
        try
        {
            var cfg = DspEngineClient.CreateDefaultSettings();
            cfg.SampleRateHz = 500; cfg.CarrierFreqHz = 16;
            cfg.FormatId = DspFrameFormat.StdRetr; cfg.Ncod = codebook;
            var grid = new HistoryGrid { PriorCount = 2, Period = periods[^1],
                Step = periods[^1] / 17056.0, Sp = starts[^1] - 2 * periods[^1] };
            var earlierLock = grid;
            earlierLock.Sp = starts[7] - 2 * periods[6];
            earlierLock.Period = periods[6];
            earlierLock.Step = periods[6] / 17056.0;
            var messages = new List<string>();
            using (var recorder = new TelemetryArchive(root.FullName, messages.Add))
            {
                recorder.ObserveSignal(this, new SignalSnapshot(samples, samples, false)
                {
                    History = new HistoryBlock(cfg.ToNative(), 1, origin, 0, [earlierLock, grid, grid], 0, null, null, null)
                }, new SensorOffsets());
            }
            void Check()
            {
                var rows = TelemetryArchive.Read(root.FullName).ToArray();
                // Do not fabricate frames across two consecutive missing preambles.
                int first = missing switch { -2 => 6, -3 => 1, _ => cut };
                Assert.True(rows.Length == periods.Length - first,
                    string.Join(", ", rows.Select(r => r.SpSample)) + " / " + string.Join(", ", messages));
                Assert.Equal(rows.Length, rows.Select(r => r.Frame.FrameNumber).Distinct().Count());
                for (int j = 0; j < rows.Length; j++)
                {
                    int i = j + first;
                    Assert.InRange(Math.Abs(rows[j].SpSample - starts[i]), 0, 1.5);
                    Assert.InRange(Math.Abs(rows[j].PeriodSamples - periods[i]), 0, 2);
                    Assert.Equal(i == missing, rows[j].PredictedSp);
                    Assert.Equal((byte)i, rows[j].Frame.Vectors5Bit[0]);
                    Assert.Equal((byte)i, rows[j].Frame.Vectors5Bit[36]);
                    Assert.True(rows[j].Frame.Reliabilities[36] > 80);
                }
            }
            Check();
            TelemetryArchive.RebuildRun(root.FullName, messages.Add);
            Check();
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("badph", 2)]
    [InlineData("lowpwr", 1)]
    public void WeakRecording_ReplaysFromCandidateWithoutLiveDuplicates(string recording, int expectedLive)
    {
        var root = Directory.CreateTempSubdirectory("uso-history-");
        try
        {
            var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                $"../../../../../dsp_core/tests/fixtures/ads1282_500hz_f13_16hz_{recording}.i32"));
            var cfg = DspEngineClient.CreateDefaultSettings();
            cfg.SampleRateHz=500; cfg.CarrierFreqHz=16; cfg.FormatId=DspFrameFormat.StdRetr;
            cfg.Ncod=0; cfg.DcpThreshold=55; cfg.CorrectorEnabled=true; cfg.EnableStepTrack=true;
            using var client = new DspEngineClient(cfg);
            Assert.Equal(DspStatusCode.Ok,client.SetPcFilterMode(1));
            var live = new List<FrameSnapshot>();
            var messages = new List<string>();
            client.FrameCompleted += (_,f) => live.Add(f);
            using (var recorder = new TelemetryArchive(root.FullName,messages.Add))
            {
                client.SignalBlockReceived += (_,b) => recorder.ObserveSignal(client,b,new SensorOffsets());
                using var input = new BinaryReader(File.OpenRead(path));
                while (input.BaseStream.Position < input.BaseStream.Length)
                {
                    var block = new double[Math.Min(250,(input.BaseStream.Length-input.BaseStream.Position)/4)];
                    for (int i=0;i<block.Length;++i) block[i]=input.ReadInt32();
                    Assert.Equal(DspStatusCode.Ok,client.PushSamples(block));
                }
            }
            var frames = TelemetryArchive.Read(root.FullName).ToArray();
            Assert.True(frames.Any(x=>x.Historical),string.Join("; ",messages));
            Assert.True(frames[0].Historical);
            Assert.Equal(3, frames.Count(f => f.Historical));
            Assert.Equal(expectedLive, live.Count);
            Assert.Equal(live.Count,frames.Count(x=>!x.Historical));
            if (recording == "lowpwr")
            {
                // Full-record IQ envelope reference, without reverse-search gates.
                double[] expected = [7717.81, 27873.67, 48024.81, 68179.50];
                Assert.Equal(expected.Length, frames.Length);
                for (int i = 0; i < expected.Length; ++i)
                    Assert.InRange(Math.Abs(frames[i].SpSample - expected[i]), 0, 8);
                Assert.DoesNotContain(frames, f => f.PredictedSp);
            }
            else
            {
                Assert.InRange(frames[0].SpSample, 3345, 3355);
                Assert.False(frames[0].PredictedSp);
                Assert.InRange(frames[0].Frame.SyncCorrPct, 18, 24);
            }
            Assert.All(frames, f =>
            {
                var samples = f.VectorSamples.OfType<double>().ToArray();
                Assert.Contains(null, f.VectorSamples);
                Assert.True(samples.Length > 10);
                Assert.True(samples.Zip(samples.Skip(1)).All(t=>t.First<t.Second));
            });
            Assert.True(frames.Zip(frames.Skip(1)).All(t=>t.Second.SpSample-t.First.SpSample>19000));
            Assert.All(frames.Where(f=>!f.Historical),f=>Assert.Equal(live.Single(l=>l.FrameNumber==f.Frame.FrameNumber).Vectors5Bit,f.Frame.Vectors5Bit));
            TelemetryArchive.RebuildRun(root.FullName,messages.Add);
            var replay = TelemetryArchive.Read(root.FullName).ToArray();
            Assert.Equal(frames.Select(x=>x.SpSample), replay.Select(x=>x.SpSample));
            Assert.Equal(frames.SelectMany(x=>x.Frame.Vectors5Bit),replay.SelectMany(x=>x.Frame.Vectors5Bit));
        }
        finally { root.Delete(true); }
    }
}
