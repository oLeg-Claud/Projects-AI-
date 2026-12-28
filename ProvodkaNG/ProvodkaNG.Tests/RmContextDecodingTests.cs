using System.Text.Json;
using ProvodkaNG.Core;
using ProvodkaNG.Core.Depth;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Recording;
using ProvodkaNG.Desktop.Services;
using ProvodkaNG.Desktop.ViewModels;
using Xunit;

namespace ProvodkaNG.Tests;

/// <summary>
/// C# P/Invoke, Evaluator, Diagnostics JSONL, and ViewModel tests for RM_CONTEXT_DECODING_SPEC v0.1.
/// </summary>
public sealed class RmContextDecodingTests
{
    private static RmWordCandidates MakeStrongWord(int kod, int code5, double absCorr = 0.96, double b2 = 0.20)
    {
        double signedR = (code5 & 16) != 0 ? -absCorr : absCorr;
        int tpl = code5 & 15;
        int otherTpl = (tpl + 1) & 15;
        return new RmWordCandidates(
            LogicalKod: kod,
            Present: true,
            StdCode5Bit: code5,
            SignalLeaderCode: code5,
            EffIg: 0,
            Energy: 1000.0,
            B1: absCorr,
            B2: b2,
            StdRefinedCorr: signedR,
            Candidates:
            [
                new RmCandidate(tpl, code5, 0, 0, signedR, signedR, absCorr, 0.0),
                new RmCandidate(otherTpl, otherTpl, 0, 1, b2, b2, b2, absCorr - b2)
            ]);
    }

    private static RmContextObservation BuildSpec53Observation(DspFrameFormat fmt, bool withOverridePred, int qualStat)
    {
        bool is12 = fmt == DspFrameFormat.Std;
        var zuH = new RmWordCandidates(
            LogicalKod: is12 ? 3 : 4,
            Present: true,
            StdCode5Bit: 12,
            SignalLeaderCode: 12,
            EffIg: 0,
            Energy: 1000.0,
            B1: 0.72,
            B2: 0.69,
            StdRefinedCorr: 0.72,
            Candidates:
            [
                new RmCandidate(12, 12, 0, 0, 0.72, 0.72, 0.72, 0.00),
                new RmCandidate(11, 27, 0, 1, -0.69, -0.69, 0.69, 0.03),
                new RmCandidate(6, 22, 0, 2, -0.43, -0.43, 0.43, 0.29),
                new RmCandidate(5, 5, 0, 3, 0.31, 0.31, 0.31, 0.41)
            ]);
        var zuL = MakeStrongWord(is12 ? 4 : 5, 10);
        var vibrH = MakeStrongWord(is12 ? 29 : 33, 16);
        var hxH = MakeStrongWord(is12 ? 13 : 15, qualStat != 0 ? 0x02 : 0x00);

        return new RmContextObservation
        {
            FrameNumber = 10,
            FormatId = fmt,
            SegmentId = 1,
            IsStaticMode = true,
            SyncCorrPct = 92,
            HadDiscontinuity = false,
            MdValid = true,
            MeasuredDepthM = 2000.0,
            TimestampUs = 1_700_000_000_000_000L,
            HasOverridePred = withOverridePred,
            OverrideZPredDeg = 87.45,
            OverrideSigmaZDeg = 0.20,
            Words = [zuH, zuL, vibrH, hxH]
        };
    }

    [Fact]
    public void ManagedDefaults_MatchNativeConfigDefaults_AndDefaultModeIsOff()
    {
        RmContextConfig nativeDef = RmContextConfig.CreateFromNativeDefault();
        var managedDef = new RmContextConfig();

        Assert.Equal(DspRmContextMode.Off, nativeDef.Mode);
        Assert.Equal(nativeDef, managedDef);
    }

    [Theory]
    [InlineData(DspFrameFormat.Std)]
    [InlineData(DspFrameFormat.StdRetr)]
    public void Evaluator_Spec53ControlExample_MatchesExactScoresAndSafetyGates(DspFrameFormat fmt)
    {
        var cfg = new RmContextConfig { Mode = DspRmContextMode.Monitor };
        using var eval = new RmContextEvaluator(cfg);

        // 1. With override Z_pred = 87.45, sigma_Z = 0.20 -> proposes code 27 (87.45 deg), applied == false
        RmContextResult res = eval.Process(BuildSpec53Observation(fmt, withOverridePred: true, qualStat: 0));
        Assert.Equal(DspRmContextStatus.Recovered, res.Status);
        Assert.True(res.Proposed);
        Assert.False(res.Applied);
        Assert.Equal(39.45, res.StdZuDeg, 6);
        Assert.Equal(87.45, res.ContextZuDeg, 6);
        Assert.Equal(12, res.StdCodes[0]);
        Assert.Equal(27, res.ContextCodes[0]);
        Assert.Equal(9.0, res.JStd, 5);
        Assert.Equal(0.36, res.JBest, 5);
        Assert.Equal(8.64, res.Gap, 5);

        // 2. Without reference history -> AMBIGUOUS + NO_HISTORY
        eval.Reset();
        RmContextResult noHist = eval.Process(BuildSpec53Observation(fmt, withOverridePred: false, qualStat: 0));
        Assert.Equal(DspRmContextStatus.Ambiguous, noHist.Status);
        Assert.False(noHist.Proposed);
        Assert.False(noHist.Applied);
        Assert.True((noHist.ReasonFlags & DspRmContextReasonFlags.NoHistory) != 0);

        // 3. With QUAL_STAT = 1 -> REJECTED + BAD_QUAL_STAT
        eval.Reset();
        RmContextResult badQual = eval.Process(BuildSpec53Observation(fmt, withOverridePred: true, qualStat: 1));
        Assert.Equal(DspRmContextStatus.Rejected, badQual.Status);
        Assert.False(badQual.Proposed);
        Assert.False(badQual.Applied);
        Assert.True((badQual.ReasonFlags & DspRmContextReasonFlags.BadQualStat) != 0);
    }

    [Fact]
    public void LiveDspEngineClient_RmContextApi_ConfiguresAndResetsCleanly()
    {
        using var client = new DspEngineClient(new DspSettings
        {
            FormatId = DspFrameFormat.Std,
            CarrierFreqHz = 5.0,
            SampleRateHz = 250.0
        });

        // Default OFF produces no queued results
        Assert.Null(client.TakeRmContextResult());
        Assert.Null(client.GetLastRmContextResult());

        Assert.Equal(DspStatusCode.Ok, client.SetRmContextConfig(new RmContextConfig { Mode = DspRmContextMode.Monitor }));
        Assert.Equal(DspStatusCode.Ok, client.SetRmContextFrameContext(1520.5, mdValid: true, timestampUs: 1_700_000_000_000_000L));
        Assert.Equal(DspStatusCode.Ok, client.ResetRmContextState());
        Assert.Null(client.TakeRmContextResult());
    }

    [Fact]
    public void FieldDiagnosticsRecorder_SerializesRmContextResultIntoJsonl()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "provodka_rm_diag_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var eval = new RmContextEvaluator(new RmContextConfig { Mode = DspRmContextMode.Monitor });
            RmContextResult rmRes = eval.Process(BuildSpec53Observation(DspFrameFormat.Std, withOverridePred: true, qualStat: 0));

            using var rec = new FieldDiagnosticsRecorder(tmpDir, runNumber: 3, DateTimeOffset.UnixEpoch);
            var nativeFrame = new DspFrameDataNative
            {
                FrameNumber = 10,
                FormatId = DspFrameFormat.Std,
                ZuDeg = 39.45,
                IsStaticMode = 1,
                SyncCorrPct = 92
            };
            FrameSnapshot frame = FrameSnapshot.FromNative(in nativeFrame);
            var depths = new SensorDepths(DepthSourceKind.Manual, 2005.0, 2005.0, 2000.0, 2001.0, 2002.0, DateTimeOffset.UnixEpoch);
            rec.RecordFrame(frame, DateTimeOffset.UnixEpoch, depths, azimuth: null, forecast: null, gainIndex: 1, carrierFreqHz: 5.0, dcpThreshold: 55, rmContext: rmRes);

            Assert.Equal(1, rec.FramesWritten);
            string[] lines = File.ReadAllLines(rec.FilePath);
            Assert.Single(lines);

            using JsonDocument doc = JsonDocument.Parse(lines[0]);
            JsonElement rmEl = doc.RootElement.GetProperty("rmContext");
            Assert.Equal("Recovered", rmEl.GetProperty("status").GetString());
            Assert.Equal("Monitor", rmEl.GetProperty("mode").GetString());
            Assert.True(rmEl.GetProperty("proposed").GetBoolean());
            Assert.False(rmEl.GetProperty("applied").GetBoolean());
            Assert.Equal(39.45, rmEl.GetProperty("stdZuDeg").GetDouble(), 4);
            Assert.Equal(87.45, rmEl.GetProperty("contextZuDeg").GetDouble(), 4);
            Assert.Equal(8.64, rmEl.GetProperty("gap").GetDouble(), 4);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    private sealed class RmMonitorStubEngine : IDspEngineClient
    {
        public bool IsRunning => true;
        public string SimdIsa => "TEST";
        public double CurrentStepH => 2.0;
        public RmContextConfig? LastRmConfig { get; private set; }
        public Queue<RmContextResult> RmQueue { get; } = new();

        public event EventHandler<ToolfaceReading>? ToolfaceReceived;
        public event EventHandler<VectorReading>? VectorDecoded;
        public event EventHandler<FrameSnapshot>? FrameCompleted;
        public event EventHandler<SignalSnapshot>? SignalBlockReceived;

        public DspStatusCode Configure(DspSettings settings) => DspStatusCode.Ok;
        public int LoadFirFile(string path) => 0;
        public DspStatusCode Start() => DspStatusCode.Ok;
        public void Stop() { }
        public DspStatusCode PushSamples(ReadOnlySpan<double> samples, bool overflowFlag = false) => DspStatusCode.Ok;
        public FrameSnapshot? GetLastFrame() => null;
        public DspStatusCode SetFrameMaxMode(bool enabled) => DspStatusCode.Ok;
        public DspStatusCode SetRmContextConfig(RmContextConfig config)
        {
            LastRmConfig = config;
            return DspStatusCode.Ok;
        }
        public RmContextResult? TakeRmContextResult() => RmQueue.Count > 0 ? RmQueue.Dequeue() : null;
        public void EmitFrame(FrameSnapshot frame) => FrameCompleted?.Invoke(this, frame);
        public void Dispose() { _ = ToolfaceReceived; _ = VectorDecoded; _ = SignalBlockReceived; }
    }

    [Fact]
    public void MainWindowViewModel_DefaultsRmContextModeToOff_PersistsMonitor_AndNeverSubstitutesZu()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "provodka_rm_vm_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string stateFile = Path.Combine(tmpDir, "workspace_state.json");
        try
        {
            var stub = new RmMonitorStubEngine();
            using var eval = new RmContextEvaluator(new RmContextConfig { Mode = DspRmContextMode.Monitor });
            RmContextResult proposal = eval.Process(BuildSpec53Observation(DspFrameFormat.Std, withOverridePred: true, qualStat: 0));

            using (var vm = new MainWindowViewModel(
                uiDispatcher: a => a(),
                engineFactory: _ => stub,
                usoScanner: () => new UsoProbeResult("COM99", true, 32, DspStatusCode.Ok),
                autoStart: false,
                stateFilePath: stateFile))
            {
                Assert.Equal(DspRmContextMode.Off, vm.SelectedRmContextMode.Mode);
                Assert.Equal(DspRmContextMode.Off, vm.BuildRmContextConfig().Mode);

                vm.SelectedRmContextMode = vm.RmContextModeOptions.Single(o => o.Mode == DspRmContextMode.Monitor);
                Assert.Equal(DspRmContextMode.Monitor, vm.BuildRmContextConfig().Mode);
                Assert.True(vm.AttachEngineForTest(vm.BuildLiveSettings("COM99")));
                Assert.NotNull(stub.LastRmConfig);
                Assert.Equal(DspRmContextMode.Monitor, stub.LastRmConfig!.Mode);

                stub.RmQueue.Enqueue(proposal);
                var nativeFrame = new DspFrameDataNative
                {
                    FrameNumber = 10,
                    FormatId = DspFrameFormat.Std,
                    ZuDeg = 39.45,
                    IsStaticMode = 1,
                    SyncCorrPct = 92
                };
                stub.EmitFrame(FrameSnapshot.FromNative(in nativeFrame));

                // Strict §6 MONITOR invariant: standard ZuDeg MUST remain 39.45 (NEVER substituted with 87.45)!
                Assert.Equal(39.45, vm.ZuDeg, 4);
                Assert.NotNull(vm.LastRmContextResult);
                Assert.True(vm.LastRmContextResult!.Proposed);
                Assert.False(vm.LastRmContextResult.Applied);
                Assert.Contains("87.45", vm.RmContextSummaryText);
                Assert.Contains(vm.EventLogEntries, e => e.Category == "RM-МОНИТОР");

                vm.SaveWorkspaceState();
            }

            using (var vmReloaded = new MainWindowViewModel(
                uiDispatcher: a => a(),
                autoStart: false,
                stateFilePath: stateFile))
            {
                Assert.Equal(DspRmContextMode.Monitor, vmReloaded.SelectedRmContextMode.Mode);
                Assert.Equal(DspRmContextMode.Monitor, vmReloaded.BuildRmContextConfig().Mode);
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }
}
