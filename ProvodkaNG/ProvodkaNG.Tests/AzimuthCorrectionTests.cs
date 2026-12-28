using ProvodkaNG.Core;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Desktop.Services;
using ProvodkaNG.Desktop.ViewModels;
using Xunit;

namespace ProvodkaNG.Tests;

/// <summary>
/// End-to-end C# / P/Invoke / ViewModel verification of AZIMUTH_CORRECTION_SPEC v1.1:
/// native/C# defaults parity, forward-model accuracy, near-90 deg switching,
/// NUBT dual-branch ambiguity, no silent cross-substitution in UI/Survey/CurrentMeasurements,
/// QUAL_STAT error polarity, and WorkspaceState persistence.
/// </summary>
public sealed class AzimuthCorrectionTests
{
    private static (double Hx, double Hy, double Hz) ForwardMag(
        double magAzDeg,
        double zuDeg,
        double otkDeg,
        double hopNt,
        double dipDeg,
        double axialBiasHz = 0.0)
    {
        double a = magAzDeg * Math.PI / 180.0;
        double z = zuDeg * Math.PI / 180.0;
        double o = otkDeg * Math.PI / 180.0;
        double i = dipDeg * Math.PI / 180.0;

        double hx = hopNt * ((Math.Cos(z) * Math.Cos(o) * Math.Cos(a) - Math.Sin(o) * Math.Sin(a)) * Math.Cos(i) - Math.Sin(z) * Math.Cos(o) * Math.Sin(i));
        double hy = hopNt * ((-Math.Cos(z) * Math.Sin(o) * Math.Cos(a) - Math.Cos(o) * Math.Sin(a)) * Math.Cos(i) + Math.Sin(z) * Math.Sin(o) * Math.Sin(i));
        double hz = hopNt * (Math.Sin(z) * Math.Cos(a) * Math.Cos(i) + Math.Cos(z) * Math.Sin(i)) + axialBiasHz;
        return (hx, hy, hz);
    }

    private static double CircDist(double a, double b)
    {
        double d = (a - b + 540.0) % 360.0;
        if (d < 0.0) d += 360.0;
        return Math.Abs(d - 180.0);
    }

    [Fact]
    public void ManagedDefaults_MatchNativeDefaultsBitForBit()
    {
        var nativeDef = AzimuthCorrectionConfig.CreateFromNativeDefault();
        var managedDef = new AzimuthCorrectionConfig();

        Assert.Equal(nativeDef.StructVersion, managedDef.StructVersion);
        Assert.Equal(nativeDef.MethodMode, managedDef.MethodMode);
        Assert.Equal(nativeDef.WellParamsConfirmed, managedDef.WellParamsConfirmed);
        Assert.Equal(nativeDef.GridConvergenceSign, managedDef.GridConvergenceSign);
        Assert.Equal(nativeDef.UncertaintyCalibrated, managedDef.UncertaintyCalibrated);
        Assert.Equal(nativeDef.MinRelPct, managedDef.MinRelPct);
        Assert.Equal(nativeDef.RefHopNt, managedDef.RefHopNt);
        Assert.Equal(nativeDef.RefDipDeg, managedDef.RefDipDeg);
        Assert.Equal(nativeDef.SigmaHNt, managedDef.SigmaHNt);
        Assert.Equal(nativeDef.InputCorrFactor, managedDef.InputCorrFactor);
        Assert.Equal(nativeDef.NumDenomEps, managedDef.NumDenomEps);
        Assert.Equal(nativeDef.NumQEpsNt2, managedDef.NumQEpsNt2);
        Assert.Equal(nativeDef.SwitchConfirmFrames, managedDef.SwitchConfirmFrames);
        Assert.Equal(nativeDef.NubtBranchResolveDeg, managedDef.NubtBranchResolveDeg);
        Assert.Equal(nativeDef.RefMaxAgeSec, managedDef.RefMaxAgeSec);
        Assert.Equal(nativeDef.RefMaxDeltaMdM, managedDef.RefMaxDeltaMdM);
    }

    [Fact]
    public void Evaluator_Near90Transition_Wrap359To1_AndAmbiguousBranches()
    {
        var cfg = new AzimuthCorrectionConfig
        {
            WellParamsConfirmed = true,
            RefHopNt = 50000.0,
            RefDipDeg = 70.0,
            RefDecDeg = 10.0,
            MeridianConvergenceDeg = 1.5,
            GridConvergenceSign = -1,
            SwitchConfirmFrames = 2
        };

        using var eval = new AzimuthCorrectionEvaluator(cfg);

        // 1. Standard at ZU = 45 deg, magnetic azimuth = 359.5 deg (true = 9.5, grid = 8.0)
        var (hx1, hy1, hz1) = ForwardMag(359.5, 45.0, 25.0, cfg.RefHopNt, cfg.RefDipDeg, axialBiasHz: 5000.0);
        var r1 = eval.Process(new AzimuthObservation(
            1, DspFrameFormat.StdGk, true, 0, -1, true, 95, 92, false, false,
            45.0, 25.0, 1.0, hx1, hy1, hz1, 2000.0, 1700000000000000L));

        Assert.Equal(DspAzimuthStatus.Valid, r1.Status);
        Assert.Equal(DspAzimuthMethod.Standard, r1.ActiveMethod);
        Assert.True(CircDist(r1.CorrMagAzDeg, 359.5) < 1e-4);
        Assert.True(CircDist(r1.TrueAzDeg, 9.5) < 1e-4);
        Assert.True(CircDist(r1.GridAzDeg, 8.0) < 1e-4);
        Assert.False(r1.UncertaintyCalibrated);
        Assert.Contains("(оценка)", AzimuthCorrectionFormatter.FormatUncertainty(r1.UncertaintyDeg, r1.UncertaintyCalibrated));

        // 2. Sudden ZU = 90 deg, magnetic azimuth = 0.7 deg -> frame 2 starts 1/2 confirm => UNAVAILABLE immediately!
        var (hx2, hy2, hz2) = ForwardMag(0.7, 90.0, 25.0, cfg.RefHopNt, cfg.RefDipDeg);
        var r2 = eval.Process(new AzimuthObservation(
            2, DspFrameFormat.StdGk, true, 0, -1, true, 95, 92, false, false,
            90.0, 25.0, 1.0, hx2, hy2, hz2, 2005.0, 1700000010000000L));
        Assert.Equal(DspAzimuthStatus.Unavailable, r2.Status);
        Assert.True(double.IsNaN(r2.TrueAzDeg));
        Assert.True(r2.ReasonFlags.HasFlag(DspAzimuthReasonFlags.SwitchConfirming));
        Assert.True(r2.HasLastGood);
        Assert.Equal(1, r2.LastGoodFrameNumber);

        // 3. Second distinct new frame confirms NUBT across 359 <-> 1 wraparound!
        var r3 = eval.Process(new AzimuthObservation(
            3, DspFrameFormat.StdGk, true, 0, -1, true, 95, 92, false, false,
            90.0, 25.0, 1.0, hx2, hy2, hz2, 2010.0, 1700000020000000L));
        Assert.Equal(DspAzimuthStatus.Valid, r3.Status);
        Assert.Equal(DspAzimuthMethod.Nubt, r3.ActiveMethod);
        Assert.True(CircDist(r3.CorrMagAzDeg, 0.7) < 1e-4);
        Assert.True(CircDist(r3.TrueAzDeg, 10.7) < 1e-4);

        // 4. Reset carried ref with no operator ref -> AMBIGUOUS returning BOTH branches
        eval.Reset(clearLastGood: false);
        var r4 = eval.Process(new AzimuthObservation(
            4, DspFrameFormat.StdGk, true, 0, -1, true, 95, 92, false, false,
            90.0, 45.0, 1.0, hx2, hy2, hz2, 2015.0, 1700000030000000L));
        Assert.Equal(DspAzimuthStatus.Ambiguous, r4.Status);
        Assert.True(r4.HasBothNubtBranches);
        Assert.True(double.IsNaN(r4.TrueAzDeg));
        Assert.True(r4.HasLastGood);
        Assert.Equal(3, r4.LastGoodFrameNumber);
    }

    [Fact]
    public void LiveDspEngineClient_AcceptsAzimuthConfigContextAndReset()
    {
        using var client = new DspEngineClient();
        var cfg = new AzimuthCorrectionConfig
        {
            WellParamsConfirmed = true,
            RefHopNt = 51000.0,
            RefDipDeg = 69.0,
            RefDecDeg = 8.5,
            MeridianConvergenceDeg = 1.2
        };

        Assert.Equal(DspStatusCode.Ok, client.SetAzimuthConfig(cfg));
        Assert.Equal(DspStatusCode.Ok, client.SetAzimuthContext(1850.5, 1700000500000000L));
        var initial = client.GetAzimuthResult();
        Assert.NotNull(initial);
        Assert.Equal(DspAzimuthStatus.Unavailable, initial!.Status);
        Assert.Equal(DspStatusCode.Ok, client.ResetAzimuthState(clearLastGood: true));
    }

    private sealed class AzimuthStubEngine : IDspEngineClient
    {
        public bool IsRunning => true;
        public string SimdIsa => "TEST";
        public double CurrentStepH => 2.0;
        public AzimuthCorrectionConfig? LastConfig { get; private set; }
        public AzimuthCorrectionResult? NextResult { get; set; }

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
        public DspStatusCode SetAzimuthConfig(AzimuthCorrectionConfig config)
        {
            LastConfig = config;
            return DspStatusCode.Ok;
        }
        public AzimuthCorrectionResult? GetAzimuthResult() => NextResult;
        public void EmitFrame(FrameSnapshot frame) => FrameCompleted?.Invoke(this, frame);
        public void Dispose() { _ = ToolfaceReceived; _ = VectorDecoded; _ = SignalBlockReceived; }
    }

    [Fact]
    public void MainWindowViewModel_NoCrossSubstitution_ShowsAmbiguousBranchesAndLastGood_AndPersistsMode()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "ProvodkaNG_AzTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string stateFile = Path.Combine(tmpDir, "workspace_state.json");
        try
        {
            var stub = new AzimuthStubEngine();
            using (var vm = new MainWindowViewModel(
                uiDispatcher: a => a(),
                engineFactory: _ => stub,
                usoScanner: () => new UsoProbeResult("COM99", true, 32, DspStatusCode.Ok),
                autoStart: false,
                stateFilePath: stateFile))
            {
                // Change mode -> persists to workspace_state.json
                vm.SelectedAzimuthMethodMode = vm.AzimuthMethodModeOptions.Single(o => o.Mode == DspAzimuthMethodMode.ManualNubt);

                // Emit an AMBIGUOUS result with a valid RawMagAzDeg and a preserved LastGood
                var ambiguousResult = new AzimuthCorrectionResult(
                    Status: DspAzimuthStatus.Ambiguous,
                    ActiveMethod: DspAzimuthMethod.Nubt,
                    RequestedMode: DspAzimuthMethodMode.Auto,
                    ConfigVersion: 2,
                    ReasonFlags: DspAzimuthReasonFlags.NubtBranchAmbiguous | DspAzimuthReasonFlags.NubtNoRef | DspAzimuthReasonFlags.UncertaintyUncalibrated,
                    FrameNumber: 12,
                    UncertaintyCalibrated: false,
                    TimestampUs: 1700000100000000L,
                    MeasuredDepthM: 2050.0,
                    RawMagAzDeg: 184.2,
                    CorrMagAzDeg: double.NaN,
                    TrueAzDeg: double.NaN,
                    GridAzDeg: double.NaN,
                    UncertaintyDeg: double.NaN,
                    StdAvailable: false, StdSuitable: false, StdMagAzDeg: double.NaN, StdUncertaintyDeg: double.NaN, StdDenomAbs: 0.0, StdReasonFlags: DspAzimuthReasonFlags.StdNear90Denom,
                    NubtAvailable: true, NubtSuitable: false, NubtSelectedSign: 0, NubtHzSignDetermined: false, NubtQNt2: 1.2e9,
                    NubtBranchPosMagDeg: 35.0, NubtBranchNegMagDeg: 145.0,
                    NubtBranchPosTrueDeg: 45.0, NubtBranchNegTrueDeg: 155.0,
                    NubtBranchPosGridDeg: 43.5, NubtBranchNegGridDeg: 153.5,
                    NubtBranchPosUncertDeg: 0.7, NubtBranchNegUncertDeg: 0.7,
                    NubtBranchSeparationDeg: 110.0, NubtUncertaintyDeg: double.NaN,
                    NubtReasonFlags: DspAzimuthReasonFlags.NubtBranchAmbiguous,
                    RefOriginUsed: DspAzimuthRefOrigin.None, RefFrameUsed: DspAzimuthRefFrame.Magnetic,
                    RefAzUsedMagDeg: double.NaN, RefEffectiveUncertaintyDeg: double.NaN, RefDeltaMdM: double.NaN, RefAgeSec: double.NaN, RefDistPosDeg: double.NaN, RefDistNegDeg: double.NaN,
                    HasLastGood: true, LastGoodMethod: DspAzimuthMethod.Standard, LastGoodStatus: DspAzimuthStatus.Valid,
                    LastGoodFrameNumber: 11, LastGoodTimestampUs: 1700000050000000L, LastGoodMdM: 2040.0,
                    LastGoodMagAzDeg: 34.0, LastGoodTrueAzDeg: 44.0, LastGoodGridAzDeg: 42.5, LastGoodUncertaintyDeg: 0.5,
                    PendingSwitchMethod: DspAzimuthMethod.None, PendingSwitchCount: 0);

                stub.NextResult = ambiguousResult;
                // Attach stub through reflection-free start helper? Use OnFrameCompleted via stub by starting session:
                var nativeFrame = new DspFrameDataNative
                {
                    FrameNumber = 12,
                    FormatId = DspFrameFormat.StdGk,
                    IsStaticMode = 1,
                    QualStat = 0,
                    SyncCorrPct = 90,
                    ZuDeg = 90.0,
                    AzRawDeg = 184.2,
                    AzKorrDeg = -9999.0,
                    AzTrueDeg = -9999.0
                };
                Assert.False(vm.BuildAzimuthCorrectionConfig().WellParamsConfirmed);
                Assert.True(vm.AttachEngineForTest(vm.BuildLiveSettings("COM99")));
                Assert.NotNull(stub.LastConfig);
                Assert.Equal(DspAzimuthMethodMode.ManualNubt, stub.LastConfig!.MethodMode);
                stub.EmitFrame(FrameSnapshot.FromNative(in nativeFrame));

                // Strict no cross-substitution: True/Mag/Grid MUST be "—" while Raw stays 184.2°!
                Assert.Equal("—", vm.AzimuthTrueDisplay);
                Assert.Equal("—", vm.AzimuthMagDisplay);
                Assert.Equal("—", vm.AzimuthGridDisplay);
                Assert.Equal("184.2°", vm.AzimuthRawDisplay);
                Assert.True(double.IsNaN(vm.AzimuthDeg));
                Assert.True(vm.IsAzimuthAmbiguous);
                Assert.True(vm.HasAzimuthBranches);
                Assert.Contains("45.0°", vm.AzimuthNubtBranchesText);
                Assert.Contains("155.0°", vm.AzimuthNubtBranchesText);
                Assert.True(vm.HasAzimuthLastGood);
                Assert.Contains("44.0°", vm.AzimuthLastGoodText);
                Assert.Contains("2040.0", vm.AzimuthLastGoodText);
            }

            // Reload from persisted WorkspaceState -> ManualNubt restored!
            using (var vm2 = new MainWindowViewModel(
                uiDispatcher: a => a(),
                engineFactory: _ => new AzimuthStubEngine(),
                usoScanner: () => new UsoProbeResult("COM99", true, 32, DspStatusCode.Ok),
                autoStart: false,
                stateFilePath: stateFile))
            {
                Assert.Equal(DspAzimuthMethodMode.ManualNubt, vm2.SelectedAzimuthMethodMode.Mode);
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void CurrentMeasurements_AndSurveyCapture_RespectQualStatErrorAndSeparateAzimuthFrames()
    {
        var projector = new CurrentMeasurementProjector();
        byte[] vecs = new byte[39];
        byte[] rels = Enumerable.Repeat((byte)95, 39).ToArray();
        vecs[0] = 0x11; // static=1, service=1

        var frame = new FrameSnapshot(
            FrameNumber: 7,
            FormatId: DspFrameFormat.StdGk,
            IsStaticMode: true,
            ServiceMode: 1,
            PhasePolarity: 1,
            SyncCorrPct: 91,
            StepH: 2.0,
            LastPikDrift: 0,
            QualStat: 1, // ZBT-AMK error bit!
            CrcValid: -1,
            OtkGravDeg: 10.0, OtkMagDeg: 20.0, OtkStatDeg: 30.0,
            ZuDeg: 89.5, AzRawDeg: 184.2, AzKorrDeg: -9999.0, AzTrueDeg: -9999.0,
            GkZts: 50.0, GTotal: 1.0, Gx: 0.0, Gy: 0.0, Gz: 0.0,
            Hx: 10000, Hy: 20000, Hz: 30000, HTotal: 37416.6, DipCalcDeg: 65.0,
            RpmZts: 0, TempZts: 40.0, VoltZts: 24.0, VibrZts: 0, BatteryPct: 80, KksSignalMv: 0.0,
            ZuNdmDeg: 0, GkUpNdm: 0, GkDnNdm: 0, TempNdm: 0, RpmNdm: 0, WobNdm: 0, TorqueNdm: 0, PressNdm: 0,
            TokNdm: 0, PeakNdm: 0, DuNdm: 0, MahNdm: 0,
            Vectors5Bit: vecs, Reliabilities: rels);

        var azUnavailable = new AzimuthCorrectionResult(
            Status: DspAzimuthStatus.Unavailable,
            ActiveMethod: DspAzimuthMethod.None,
            RequestedMode: DspAzimuthMethodMode.Auto,
            ConfigVersion: 1,
            ReasonFlags: DspAzimuthReasonFlags.BadQualStat | DspAzimuthReasonFlags.UncertaintyUncalibrated,
            FrameNumber: 7, UncertaintyCalibrated: false, TimestampUs: 1700000100000000L, MeasuredDepthM: 1800.0,
            RawMagAzDeg: 184.2, CorrMagAzDeg: double.NaN, TrueAzDeg: double.NaN, GridAzDeg: double.NaN, UncertaintyDeg: double.NaN,
            StdAvailable: false, StdSuitable: false, StdMagAzDeg: double.NaN, StdUncertaintyDeg: double.NaN, StdDenomAbs: 0.008, StdReasonFlags: DspAzimuthReasonFlags.StdUncertaintyHigh,
            NubtAvailable: false, NubtSuitable: false, NubtSelectedSign: 0, NubtHzSignDetermined: false, NubtQNt2: 1e9,
            NubtBranchPosMagDeg: double.NaN, NubtBranchNegMagDeg: double.NaN, NubtBranchPosTrueDeg: double.NaN, NubtBranchNegTrueDeg: double.NaN,
            NubtBranchPosGridDeg: double.NaN, NubtBranchNegGridDeg: double.NaN, NubtBranchPosUncertDeg: double.NaN, NubtBranchNegUncertDeg: double.NaN,
            NubtBranchSeparationDeg: double.NaN, NubtUncertaintyDeg: double.NaN, NubtReasonFlags: DspAzimuthReasonFlags.None,
            RefOriginUsed: DspAzimuthRefOrigin.None, RefFrameUsed: DspAzimuthRefFrame.Magnetic,
            RefAzUsedMagDeg: double.NaN, RefEffectiveUncertaintyDeg: double.NaN, RefDeltaMdM: double.NaN, RefAgeSec: double.NaN, RefDistPosDeg: double.NaN, RefDistNegDeg: double.NaN,
            HasLastGood: false, LastGoodMethod: DspAzimuthMethod.None, LastGoodStatus: DspAzimuthStatus.Unavailable,
            LastGoodFrameNumber: -1, LastGoodTimestampUs: 0, LastGoodMdM: double.NaN, LastGoodMagAzDeg: double.NaN, LastGoodTrueAzDeg: double.NaN, LastGoodGridAzDeg: double.NaN, LastGoodUncertaintyDeg: double.NaN,
            PendingSwitchMethod: DspAzimuthMethod.None, PendingSwitchCount: 0);

        var row = projector.Project(
            frame, 55, DateTimeOffset.UtcNow,
            new ProvodkaNG.Core.Depth.SensorDepths(
                ProvodkaNG.Core.Depth.DepthSourceKind.Manual,
                1812.0, 1812.0, 1800.0, 1805.0, 1810.0,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
            "Test / R1", true, [], azUnavailable);

        // Raw azimuth shown, corrected/true/grid MUST be "—" (no silent substitution), status = Недоступен
        Assert.Equal("184.2", row["azRaw"]);
        Assert.Equal("—", row["azMag"]);
        Assert.Equal("—", row["azTrue"]);
        Assert.Equal("—", row["azGrid"]);
        Assert.Equal("Недоступен", row["azStatus"]);
        Assert.Equal("—", row["azMethod"]);
    }
}
