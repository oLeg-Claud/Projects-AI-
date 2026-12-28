using Dock.Model.Controls;
using Dock.Model.Core;
using ProvodkaNG.Core;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Desktop.Controls;
using ProvodkaNG.Desktop.Docking;
using ProvodkaNG.Desktop.Services;
using ProvodkaNG.Desktop.ViewModels;
using Xunit;

namespace ProvodkaNG.Tests;

/// <summary>
/// Headless unit tests for autonomous USO32 MainWindowViewModel, Dock layout,
/// oscilloscope/FFT updates, SP + 16-code correlation, workspace persistence, and Zero-Latency toolface updates.
/// </summary>
public sealed partial class MainWindowViewModelTests
{
    private sealed class FakeDspEngine : IDspEngineClient
    {
        public bool IsRunning { get; private set; }
        public string SimdIsa => "AVX2";
        public double CurrentStepH => 1.923077;
        public DspSettings? LastConfigured { get; private set; }
        public SyncCorrTraceSnapshot? NextSyncTrace { get; set; }
        public UsoRuntimeInfo? UsoInfo { get; set; }
        public SpSearchStatusSnapshot? NextSpStatus { get; set; }
        public double[]? NextAccumProfile { get; set; }
        public bool FrameMaxMode { get; private set; }
        public DspStatusCode SetFrameMaxMode(bool enabled)
        {
            FrameMaxMode = enabled;
            return DspStatusCode.Ok;
        }
        public int CancelSyncCalls { get; private set; }
        public int ResetSpHistoryCalls { get; private set; }

        public event EventHandler<ToolfaceReading>? ToolfaceReceived;
        public event EventHandler<VectorReading>? VectorDecoded;
        public event EventHandler<FrameSnapshot>? FrameCompleted;
        public event EventHandler<SignalSnapshot>? SignalBlockReceived;

        public DspStatusCode Configure(DspSettings settings)
        {
            LastConfigured = settings;
            return DspStatusCode.Ok;
        }

        public int LoadFirFile(string path) => 3887;
        public DspStatusCode Start() { IsRunning = true; return DspStatusCode.Ok; }
        public void Stop() { IsRunning = false; }
        public DspStatusCode PushSamples(ReadOnlySpan<double> samples, bool overflowFlag = false) => DspStatusCode.Ok;
        public FrameSnapshot? GetLastFrame() => null;
        public SyncCorrTraceSnapshot? GetSyncCorrTrace(int maxCount = 1024) => NextSyncTrace;
        public UsoRuntimeInfo? GetUsoInfo() => UsoInfo;
        public SpSearchStatusSnapshot? GetSpSearchStatus() => NextSpStatus;
        public double[]? GetAccumProfile() => NextAccumProfile;

        public DspStatusCode CancelSync()
        {
            CancelSyncCalls++;
            int usable = NextSpStatus?.UsableFrames ?? 0;
            int span = NextSpStatus?.SpanFrames ?? 0;
            double nom = NextSpStatus?.NominalPeriodSec ?? 40.3;
            NextSpStatus = new SpSearchStatusSnapshot(
                DspSpSearchState.Search,
                DspSpBranch.None,
                usable,
                span,
                0,
                0,
                0,
                false,
                nom,
                nom,
                0.0,
                0.25,
                0.0,
                0.0,
                0.0,
                0.0,
                DspSpRejectReason.ManualCancel);
            return DspStatusCode.Ok;
        }

        public DspStatusCode ResetSpHistory()
        {
            ResetSpHistoryCalls++;
            double nom = NextSpStatus?.NominalPeriodSec ?? 40.3;
            NextSpStatus = new SpSearchStatusSnapshot(
                DspSpSearchState.Search,
                DspSpBranch.None,
                0,
                0,
                0,
                0,
                0,
                false,
                nom,
                nom,
                0.0,
                0.25,
                0.0,
                0.0,
                0.0,
                0.0,
                DspSpRejectReason.None);
            NextAccumProfile = null;
            return DspStatusCode.Ok;
        }

        public void Dispose() { IsRunning = false; }

        public void EmitToolface(ToolfaceReading reading) => ToolfaceReceived?.Invoke(this, reading);
        public void EmitVector(VectorReading reading) => VectorDecoded?.Invoke(this, reading);
        public void EmitFrame(FrameSnapshot frame) => FrameCompleted?.Invoke(this, frame);
        public void EmitSignal(SignalSnapshot signal) => SignalBlockReceived?.Invoke(this, signal);
    }

    [Fact]
    public async Task AutoSupervisor_DiscoversUso32AndStartsStreamingAutomatically()
    {
        var fake = new FakeDspEngine
        {
            NextSyncTrace = new SyncCorrTraceSnapshot([5, -12, 88, 10], 10, 88, 1)
        };
        DspSettings? capturedSettings = null;

        using var vm = new MainWindowViewModel(
            engineFactory: cfg =>
            {
                capturedSettings = cfg;
                return fake;
            },
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM4", true, 206, DspStatusCode.Ok),
            autoStart: true);

        // Wait briefly for background auto-discovery to connect
        for (int i = 0; i < 40 && !vm.IsConnected; i++)
            await Task.Delay(25);

        Assert.True(vm.IsConnected);
        Assert.Equal("COM4", vm.DetectedPort);
        Assert.Equal(206, vm.DetectedUsoId);
        Assert.NotNull(capturedSettings);
        Assert.Equal(DspSourceType.LegacySerial, capturedSettings!.SourceType);
        Assert.Equal(32, capturedSettings.UsoBitMode);
        Assert.NotNull(vm.Layout);

        // Push 128 samples and verify Oscilloscope, Spectrum, and live SP correlation trace update immediately
        double[] sig = new double[128];
        for (int i = 0; i < sig.Length; i++)
            sig[i] = 10_000_000.0 + 50_000.0 * Math.Sin(2.0 * Math.PI * 5.0 * i / 250.0);

        fake.EmitSignal(new SignalSnapshot(sig, sig, OverflowDetected: true));
        Assert.NotNull(vm.OscRawSamples);
        Assert.Equal(128, vm.TotalSamplesReceived);
        Assert.True(vm.AdcOverflowFlag);
        Assert.NotNull(vm.LatestSpectrum);
        Assert.NotNull(vm.LiveSyncCorrTrace);
        Assert.Equal(88, vm.LiveSyncPeakPct);
        Assert.Equal(88, vm.SyncCorrPct);
        Assert.Contains(88, vm.SyncCorrHistory);

        // Emit RM(1,4) vector with 16 correlation scores and verify Correlation panel data
        int[] scores = new int[16];
        scores[7] = -94;
        fake.EmitVector(new VectorReading(1, 0, 39, 0x17, 94, 0, 1, scores));
        Assert.Equal(0x17, vm.LatestWinningCode5Bit);
        Assert.NotNull(vm.LatestCodeScoresPct);
        Assert.Equal(-94, vm.LatestCodeScoresPct![7]);

        // Emit Zero-Latency Toolface
        fake.EmitToolface(new ToolfaceReading(1000, DspToolfaceChannel.Gravity, 0, 180.0, 92, 0.25));
        Assert.Equal(180.0, vm.ToolfaceAngleDeg);
        Assert.Equal(1, vm.ToolfaceUpdatesCount);
    }

    [Fact]
    public void LiveSettings_KeepNegotiatedSampleRate()
    {
        var fake = new FakeDspEngine();
        using var vm = new MainWindowViewModel(
            engineFactory: _ => fake, uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
            autoStart: false);
        vm.ActiveSampleRateHz = 400;
        DspSettings settings = vm.BuildLiveSettings(" COM10 ");
        Assert.Equal(DspSourceType.LegacySerial, settings.SourceType);
        Assert.Equal("COM10", settings.PortOrPath);
        Assert.Equal(400, settings.SampleRateHz);
        vm.ActiveSampleRateHz = 0;
        Assert.Equal(250, vm.BuildLiveSettings("COM10").SampleRateHz);
    }

    [Fact]
    public void ToggleShiftTheme_SwitchesDayAndNightLabels()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
            autoStart: false);

        Assert.True(vm.IsDarkTheme);
        Assert.Equal("Ночная вахта", vm.ThemeButtonText);
        Assert.NotNull(vm.Layout);

        vm.ToggleShiftThemeCommand.Execute(null);

        Assert.False(vm.IsDarkTheme);
        Assert.Equal("Дневная вахта", vm.ThemeButtonText);
    }

    [Fact]
    public async Task SavedFrameMaxMode_IsAppliedAtEngineStart()
    {
        string path = Path.Combine(Path.GetTempPath(), $"provodka_sp_{Guid.NewGuid():N}.json");
        try
        {
            using (var saved = new MainWindowViewModel(autoStart: false, stateFilePath: path))
            {
                Assert.True(saved.AutomaticSpSearch);
                saved.SelectSpSearchCommand.Execute("FrameMax");
            }
            var fake = new FakeDspEngine();
            using var vm = new MainWindowViewModel(
                engineFactory: _ => fake, uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult("COM4", true, 206, DspStatusCode.Ok),
                autoStart: true, stateFilePath: path);
            for (int i = 0; i < 80 && !vm.IsConnected; ++i) await Task.Delay(25);
            Assert.True(vm.IsConnected);
            Assert.True(fake.FrameMaxMode);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void WorkspaceState_SavesAndRestoresSettingsWindowAndLayout()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"provodka_state_{Guid.NewGuid():N}.json");
        try
        {
            using (var vm1 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: tempPath))
            {
                vm1.ToggleShiftThemeCommand.Execute(null);
                vm1.CarrierFreqHz = 16.0;
                vm1.GainIndex = 4;
                vm1.Ncod = 1;
                vm1.SelectSpSearchCommand.Execute("FrameMax");
                vm1.DcpThreshold = 68;
                vm1.CorrectorEnabled = false;
                vm1.SelectedFormat = vm1.FormatOptions[5]; // Geomash #30
                vm1.SaveWorkspaceState(new WindowPlacementDto
                {
                    Left = 120,
                    Top = 80,
                    Width = 1600,
                    Height = 960,
                    IsMaximized = true
                });
            }

            using var vm2 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: tempPath);

            Assert.False(vm2.IsDarkTheme);
            Assert.Equal(AppThemeMode.DayShift, vm2.ThemeMode);
            Assert.True(vm2.IsDayThemeSelected);
            Assert.False(vm2.IsNightThemeSelected);
            Assert.False(vm2.IsSystemThemeSelected);
            Assert.Equal(16.0, vm2.CarrierFreqHz);
            Assert.Equal(4, vm2.GainIndex);
            Assert.Equal(1, vm2.Ncod);
            Assert.True(vm2.FrameMaxSearch);
            Assert.Equal(68, vm2.DcpThreshold);
            Assert.False(vm2.CorrectorEnabled);
            Assert.Equal(DspFrameFormat.Geomash, vm2.SelectedFormat.Format);
            Assert.NotNull(vm2.SavedWindowPlacement);
            Assert.Equal(120, vm2.SavedWindowPlacement!.Left);
            Assert.Equal(1600, vm2.SavedWindowPlacement.Width);
            Assert.True(vm2.SavedWindowPlacement.IsMaximized);
            Assert.NotNull(vm2.Layout);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void ThemeMenu_SelectsAllThreeModesAndReactsToSystemThemeChanges()
    {
        var raisedModes = new List<AppThemeMode>();
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
            autoStart: false,
            initialSystemIsDark: false);

        vm.ThemeModeChanged += (_, mode) => raisedModes.Add(mode);

        // Default is NightShift
        Assert.Equal(AppThemeMode.NightShift, vm.ThemeMode);
        Assert.True(vm.IsNightThemeSelected);
        Assert.False(vm.IsDayThemeSelected);
        Assert.False(vm.IsSystemThemeSelected);
        Assert.True(vm.IsDarkTheme);

        // Select DayShift via radio menu property
        vm.IsDayThemeSelected = true;
        Assert.Equal(AppThemeMode.DayShift, vm.ThemeMode);
        Assert.False(vm.IsNightThemeSelected);
        Assert.True(vm.IsDayThemeSelected);
        Assert.False(vm.IsSystemThemeSelected);
        Assert.False(vm.IsDarkTheme);
        Assert.Equal("Дневная вахта", vm.ThemeButtonText);

        // Select System via radio menu property (OS currently light)
        vm.IsSystemThemeSelected = true;
        Assert.Equal(AppThemeMode.System, vm.ThemeMode);
        Assert.False(vm.IsNightThemeSelected);
        Assert.False(vm.IsDayThemeSelected);
        Assert.True(vm.IsSystemThemeSelected);
        Assert.False(vm.IsDarkTheme);
        Assert.Equal("Система (День)", vm.ThemeButtonText);

        // OS switches from light to dark -> System mode updates effective theme live
        vm.UpdateSystemTheme(true);
        Assert.Equal(AppThemeMode.System, vm.ThemeMode);
        Assert.True(vm.IsSystemThemeSelected);
        Assert.True(vm.IsDarkTheme);
        Assert.Equal("Система (Ночь)", vm.ThemeButtonText);

        // OS switches back to light
        vm.UpdateSystemTheme(false);
        Assert.False(vm.IsDarkTheme);
        Assert.Equal("Система (День)", vm.ThemeButtonText);

        // Fixed NightShift mode must ignore OS theme changes
        vm.IsNightThemeSelected = true;
        Assert.True(vm.IsDarkTheme);
        vm.UpdateSystemTheme(false);
        Assert.True(vm.IsDarkTheme);

        Assert.Equal(
            new[] { AppThemeMode.DayShift, AppThemeMode.System, AppThemeMode.NightShift },
            raisedModes);
    }

    [Fact]
    public void ThemePersistence_SavesAndRestoresSystemNightAndDayModes()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"provodka_theme_{Guid.NewGuid():N}.json");
        try
        {
            // 1. Save System mode
            using (var vm1 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: tempPath,
                initialSystemIsDark: true))
            {
                vm1.SetThemeMode(AppThemeMode.System);
            }

            // Reload when OS is Light -> keeps System selection and resolves Light
            using (var vm2 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: tempPath,
                initialSystemIsDark: false))
            {
                Assert.Equal(AppThemeMode.System, vm2.ThemeMode);
                Assert.True(vm2.IsSystemThemeSelected);
                Assert.False(vm2.IsNightThemeSelected);
                Assert.False(vm2.IsDayThemeSelected);
                Assert.False(vm2.IsDarkTheme);

                // Switch to NightShift and persist
                vm2.SetThemeMode(AppThemeMode.NightShift);
            }

            // Reload NightShift even when OS is Light -> stays Dark
            using (var vm3 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: tempPath,
                initialSystemIsDark: false))
            {
                Assert.Equal(AppThemeMode.NightShift, vm3.ThemeMode);
                Assert.True(vm3.IsNightThemeSelected);
                Assert.True(vm3.IsDarkTheme);

                // Switch to DayShift and persist
                vm3.SetThemeMode(AppThemeMode.DayShift);
            }

            // Reload DayShift even when OS is Dark -> stays Light
            using var vm4 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: tempPath,
                initialSystemIsDark: true);

            Assert.Equal(AppThemeMode.DayShift, vm4.ThemeMode);
            Assert.True(vm4.IsDayThemeSelected);
            Assert.False(vm4.IsDarkTheme);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void ThemePersistence_BackwardCompatibleWithLegacyIsDarkThemeOnlyState()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"provodka_legacy_theme_{Guid.NewGuid():N}.json");
        try
        {
            // Legacy JSON containing only IsDarkTheme = false (no ThemeMode property)
            File.WriteAllText(tempPath, """
                {
                  "Version": 1,
                  "Settings": {
                    "IsDarkTheme": false,
                    "FormatId": 1,
                    "GainIndex": 2,
                    "CarrierFreqHz": 5.0
                  }
                }
                """);

            using (var vmDay = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: tempPath,
                initialSystemIsDark: true))
            {
                Assert.Equal(AppThemeMode.DayShift, vmDay.ThemeMode);
                Assert.True(vmDay.IsDayThemeSelected);
                Assert.False(vmDay.IsDarkTheme);
            }

            // Re-saved state must preserve both ThemeMode and legacy IsDarkTheme
            WorkspaceStateDto? savedDay = WorkspaceStateStore.Load(tempPath);
            Assert.NotNull(savedDay?.Settings);
            Assert.Equal(AppThemeResolver.DayShiftKey, savedDay!.Settings!.ThemeMode);
            Assert.False(savedDay.Settings.IsDarkTheme);

            // Legacy JSON containing only IsDarkTheme = true (no ThemeMode property)
            File.WriteAllText(tempPath, """
                {
                  "Version": 1,
                  "Settings": {
                    "IsDarkTheme": true,
                    "FormatId": 13,
                    "GainIndex": 1,
                    "CarrierFreqHz": 16.0
                  }
                }
                """);

            using var vmNight = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: tempPath,
                initialSystemIsDark: false);

            Assert.Equal(AppThemeMode.NightShift, vmNight.ThemeMode);
            Assert.True(vmNight.IsNightThemeSelected);
            Assert.True(vmNight.IsDarkTheme);
            Assert.Equal(DockVisualTheme.Fluent, vmNight.DockTheme);
            Assert.True(vmNight.IsFluentDockThemeSelected);
            Assert.Equal(DspFrameFormat.StdRetr, vmNight.SelectedFormat.Format);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void DockThemeMenu_SwitchesAndPersistsFluentSimpleAndBrowser()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"provodka_dock_theme_{Guid.NewGuid():N}.json");
        try
        {
            var raised = new List<DockVisualTheme>();
            using (var vm1 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: tempPath))
            {
                vm1.DockThemeChanged += (_, theme) => raised.Add(theme);

                Assert.Equal(DockVisualTheme.Fluent, vm1.DockTheme);
                Assert.True(vm1.IsFluentDockThemeSelected);
                Assert.False(vm1.IsSimpleDockThemeSelected);
                Assert.False(vm1.IsBrowserDockThemeSelected);

                vm1.IsSimpleDockThemeSelected = true;
                Assert.Equal(DockVisualTheme.Simple, vm1.DockTheme);
                Assert.False(vm1.IsFluentDockThemeSelected);
                Assert.True(vm1.IsSimpleDockThemeSelected);
                Assert.False(vm1.IsBrowserDockThemeSelected);

                vm1.IsBrowserDockThemeSelected = true;
                Assert.Equal(DockVisualTheme.Browser, vm1.DockTheme);
                Assert.False(vm1.IsFluentDockThemeSelected);
                Assert.False(vm1.IsSimpleDockThemeSelected);
                Assert.True(vm1.IsBrowserDockThemeSelected);
            }

            Assert.Equal(new[] { DockVisualTheme.Simple, DockVisualTheme.Browser }, raised);

            // Reload -> restores Browser theme
            using (var vm2 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: tempPath))
            {
                Assert.Equal(DockVisualTheme.Browser, vm2.DockTheme);
                Assert.True(vm2.IsBrowserDockThemeSelected);
                Assert.False(vm2.IsFluentDockThemeSelected);
                Assert.False(vm2.IsSimpleDockThemeSelected);

                vm2.SetDockTheme(DockVisualTheme.Simple);
            }

            // Reload -> restores Simple theme
            using var vm3 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: tempPath);

            Assert.Equal(DockVisualTheme.Simple, vm3.DockTheme);
            Assert.True(vm3.IsSimpleDockThemeSelected);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void FloatingUsoPanel_CollapsesLeftDockAndRemainingDocksFillSpace()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
            autoStart: false);

        var factory = new ProvodkaDockFactory(vm);
        IRootDock root = factory.CreateLayout();
        factory.InitLayout(root);

        var mainSplit = Assert.IsAssignableFrom<IProportionalDock>(root.VisibleDockables![0]);
        Assert.False(mainSplit.IsCollapsable);

        var leftDock = mainSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "LeftToolDock");
        Assert.True(leftDock.IsCollapsable);

        IDockable usoTool = Assert.Single(leftDock.VisibleDockables!);
        Assert.Equal("UsoControlTool", usoTool.Id);

        // SplitToWindow/FloatDockable calls RemoveDockable(dockable, collapse: true)
        factory.RemoveDockable(usoTool, collapse: true);

        // LeftToolDock must collapse and its adjacent splitter must be removed
        Assert.DoesNotContain(leftDock, mainSplit.VisibleDockables!);
        var remainingDocks = mainSplit.VisibleDockables!
            .Where(d => d is IDock && d is not IProportionalDockSplitter)
            .Cast<IDock>()
            .ToList();
        var remainingSplitters = mainSplit.VisibleDockables!
            .OfType<IProportionalDockSplitter>()
            .ToList();

        Assert.Equal(2, remainingDocks.Count);
        Assert.Single(remainingSplitters);

        double totalProportion = remainingDocks.Sum(d => d.Proportion);
        Assert.InRange(totalProportion, 0.999, 1.001);

        // Restored layouts must keep inner docks collapsable so floating always frees space
        DockNodeDto? snapshot = factory.CaptureLayout(root);
        IRootDock? restored = factory.RestoreLayout(snapshot);
        Assert.NotNull(restored);
        var restoredMain = Assert.IsAssignableFrom<IProportionalDock>(restored!.VisibleDockables![0]);
        Assert.False(restoredMain.IsCollapsable);
        foreach (IDock inner in restoredMain.VisibleDockables!.OfType<IDock>().Where(d => d is not IProportionalDockSplitter))
        {
            Assert.True(inner.IsCollapsable);
        }
    }

    [Fact]
    public void AllWorkspacePanels_AreToolsInsideToolDocks_AndLegacyDocumentDockMigrates()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
            autoStart: false);

        var factory = new ProvodkaDockFactory(vm);
        IRootDock root = factory.CreateLayout();
        factory.InitLayout(root);

        var tools = new List<ITool>();
        var documents = new List<IDocument>();
        var docDocks = new List<IDocumentDock>();

        void Walk(IDockable node, IDock? parent = null)
        {
            if (node is IDocumentDock dd) docDocks.Add(dd);
            if (node is ITool tool)
            {
                tools.Add(tool);
                Assert.IsAssignableFrom<IToolDock>(parent);
            }
            else if (node is IDocument doc)
            {
                documents.Add(doc);
                Assert.IsAssignableFrom<IDocumentDock>(parent);
            }
            if (node is IDock dock && dock.VisibleDockables is not null)
            {
                foreach (IDockable child in dock.VisibleDockables)
                    Walk(child, dock);
            }
        }

        Walk(root);

        Assert.Equal(8, tools.Count);
        Assert.Equal(6, documents.Count);
        IDocumentDock centerDocDock = Assert.Single(docDocks);
        Assert.Equal("CenterDocumentDock", centerDocDock.Id);
        Assert.False(centerDocDock.IsCollapsable);

        // Legacy v1 saved layout with Tool panels inside DocumentDock kind must migrate those tools to ToolDock,
        // while attaching the 5 new workspace Documents into a central non-collapsable CenterDocumentDock.
        var legacyDto = new DockNodeDto
        {
            Kind = "Proportional",
            Id = "MainSplitDock",
            Orientation = "Horizontal",
            Children =
            [
                new DockNodeDto
                {
                    Kind = "DocumentDock",
                    Id = "OscilloscopeDock",
                    Proportion = 0.5,
                    Children = [new DockNodeDto { Kind = "Panel", Id = "OscilloscopeDoc" }]
                },
                new DockNodeDto
                {
                    Kind = "ToolDock",
                    Id = "LeftToolDock",
                    Proportion = 0.5,
                    Children = [new DockNodeDto { Kind = "Panel", Id = "UsoControlTool" }]
                }
            ]
        };

        IRootDock? migrated = factory.RestoreLayout(legacyDto);
        Assert.NotNull(migrated);

        var expectedToolIds = tools.Select(t => t.Id).OrderBy(id => id).ToArray();
        var expectedDocIds = documents.Select(d => d.Id).OrderBy(id => id).ToArray();
        tools.Clear();
        documents.Clear();
        docDocks.Clear();
        Walk(migrated!);

        Assert.Equal(expectedToolIds, tools.Select(t => t.Id).OrderBy(id => id));
        Assert.Equal(expectedDocIds, documents.Select(d => d.Id).OrderBy(id => id));
        Assert.Equal(8, tools.Count);
        Assert.Equal(6, documents.Count);
        IDocumentDock migratedDocDock = Assert.Single(docDocks);
        Assert.Equal("CenterDocumentDock", migratedDocDock.Id);
        Assert.False(migratedDocDock.IsCollapsable);
    }

    [Fact]
    public void ThemeSwitching_IsIdempotent_AndRebuildDockLayoutPreservesWorkspace()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
            autoStart: false);

        int dockEvents = 0;
        int modeEvents = 0;
        vm.DockThemeChanged += (_, _) => dockEvents++;
        vm.ThemeModeChanged += (_, _) => modeEvents++;

        // Re-selecting already active defaults must be a no-op
        vm.SetDockTheme(DockVisualTheme.Fluent);
        vm.IsFluentDockThemeSelected = true;
        vm.SetThemeMode(AppThemeMode.NightShift);
        vm.IsNightThemeSelected = true;

        Assert.Equal(0, dockEvents);
        Assert.Equal(0, modeEvents);

        // Capturing and rebuilding Dock layout for theme reload yields a fresh valid layout
        IRootDock? previousLayout = vm.Layout;
        DockNodeDto? snapshot = vm.CaptureCurrentDockLayout();
        Assert.NotNull(snapshot);

        vm.RebuildDockLayout(snapshot);
        Assert.NotNull(vm.Layout);
        Assert.NotSame(previousLayout, vm.Layout);
    }

    [Fact]
    public void OscilloscopeVoltageFormatter_ConvertsAds1262CountsToHumanReadableVolts()
    {
        // Full-scale ADS1262: 2^31 counts = 2.5 V at PGA x1 (gainIndex=0)
        Assert.Equal(2.5, OscilloscopeVoltageFormatter.CountsToVolts(2147483648.0, gainIndex: 0), precision: 9);
        Assert.Equal(0.625, OscilloscopeVoltageFormatter.CountsToVolts(2147483648.0, gainIndex: 2), precision: 9);
        Assert.Equal(2.5 / 32.0, OscilloscopeVoltageFormatter.CountsToVolts(2147483648.0, gainIndex: 5), precision: 9);

        // DivideByPga=false ignores PGA gain step
        Assert.Equal(2.5, OscilloscopeVoltageFormatter.CountsToVolts(2147483648.0, gainIndex: 5, divideByPga: false), precision: 9);

        // Human-readable SI unit formatting (В, мВ, мкВ, нВ)
        Assert.Equal("2.500 В", OscilloscopeVoltageFormatter.FormatVolts(2.5));
        Assert.Equal("+12.40 мВ", OscilloscopeVoltageFormatter.FormatVolts(0.0124, showPlusSign: true));
        Assert.Equal("-58.2 мкВ", OscilloscopeVoltageFormatter.FormatVolts(-58.2e-6, showPlusSign: true));
        Assert.Equal("500 нВ", OscilloscopeVoltageFormatter.FormatVolts(500e-9));
        Assert.Equal("0.0 мкВ", OscilloscopeVoltageFormatter.FormatVolts(0.0));

        // Amplitude & signed count helpers
        Assert.Equal("±2.500 В", OscilloscopeVoltageFormatter.FormatAmplitude(2147483648.0, OscilloscopeDisplayUnit.Volts, 0));
        Assert.Equal("±2.048 В", OscilloscopeVoltageFormatter.FormatAmplitude(2147483648.0, OscilloscopeDisplayUnit.Volts, 0, divideByPga: true, fullScaleVolts: OscilloscopeVoltageFormatter.Ads1282FullScaleVolts));
        Assert.Equal(2.048 / 32.0, OscilloscopeVoltageFormatter.CountsToVolts(2147483648.0, gainIndex: 5, divideByPga: true, fullScaleVolts: OscilloscopeVoltageFormatter.Ads1282FullScaleVolts), precision: 9);
        Assert.Equal(2.048, OscilloscopeVoltageFormatter.ResolveFullScaleVolts(isV2: true, adcClockHz: 4_096_000u, sampleRateHz: 250.0), precision: 9);
        Assert.Equal(2.5, OscilloscopeVoltageFormatter.ResolveFullScaleVolts(isV2: true, adcClockHz: 7_372_800u, sampleRateHz: 400.0), precision: 9);
        Assert.Equal(2.048, OscilloscopeVoltageFormatter.ResolveFullScaleVolts(isV2: false, adcClockHz: 0u, sampleRateHz: 250.0), precision: 9);
        Assert.Equal(2.5, OscilloscopeVoltageFormatter.ResolveFullScaleVolts(isV2: false, adcClockHz: 0u, sampleRateHz: 400.0), precision: 9);
        Assert.Equal("±50.0k", OscilloscopeVoltageFormatter.FormatAmplitude(50_000.0, OscilloscopeDisplayUnit.AdcCounts, 0));
        Assert.Equal("+10.00M", OscilloscopeVoltageFormatter.FormatSignedValue(10_000_000.0, OscilloscopeDisplayUnit.AdcCounts, 0));
    }

    [Fact]
    public void SavedManualRateAndLegacyFilter_MigrateToAdaptiveV2()
    {
        string path = Path.Combine(Path.GetTempPath(), $"provodka_auto_{Guid.NewGuid():N}.json");
        try
        {
            WorkspaceStateStore.Save(new WorkspaceStateDto
            {
                Settings = new AppSettingsDto
                {
                    RateModeIndex = 5,
                    McuLpfModeCode = 2,
                    CarrierFreqHz = 16,
                    GainIndex = 5,
                    AdcFilterCode = 2,
                    InputMuxCode = 0xFF
                }
            }, path);
            using var vm = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false, stateFilePath: path);
            foreach (uint clock in new[] { 4_096_000u, 7_372_800u })
            {
                vm.ApplyHardwareAdcProfile(true, clock, 250.0);
                var options = vm.BuildUsoV2Options();
                Assert.True(options.AdaptiveRate);
                Assert.Equal(0, options.Decimation);
                Assert.Equal(0, options.McuLpfMode);
                Assert.Equal(0.0, options.McuHpfCutoffHz, precision: 6);
                Assert.True(vm.SelectedRateMode.Adaptive);
                Assert.Equal(0, vm.SelectedMcuLpfMode.ModeCode);
                Assert.Equal(2, options.AdcFilter);
                Assert.Equal(0xFF, options.Inpmux);
                Assert.Equal(16.0, vm.CarrierFreqHz);
                Assert.Equal(5, vm.GainIndex);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SavedAds1262DiagnosticMux_ResetsToSafeInputOnStartup_ForAds1282Compatibility()
    {
        string path = Path.Combine(Path.GetTempPath(), $"provodka_mux_{Guid.NewGuid():N}.json");
        try
        {
            WorkspaceStateStore.Save(new WorkspaceStateDto
            {
                Settings = new AppSettingsDto
                {
                    InputMuxCode = 0xBB // ADS1262-only temp sensor; invalid on ADS1282
                }
            }, path);

            using var vm = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: path);

            UsoV2Options initialOptions = vm.BuildUsoV2Options();
            Assert.Equal(0x89, vm.SelectedInputMux.MuxCode);
            Assert.Equal(0x89, initialOptions.Inpmux);
            Assert.False(initialOptions.ChopEnabled);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void ApplyHardwareAdcProfile_SwitchesVoltageScaleAndFilterMuxLabelsForAds1282()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
            autoStart: false);

        // Default is ADS1262 (±2.5 V)
        Assert.False(vm.IsAds1282Active);
        Assert.Equal(2.5, vm.OscFullScaleVolts, precision: 9);
        Assert.Equal(4, vm.InputMuxOptions.Count);
        Assert.Contains("Sinc4", vm.SelectedAdcFilter.DisplayName);
        Assert.Contains("ADS1262", vm.AdcPathExpanderHeader);
        Assert.True(Assert.Single(vm.RateModeOptions).Adaptive);

        // Connect USO32-2 (ADS1282, 4.096 MHz)
        vm.ApplyHardwareAdcProfile(isV2: true, adcClockHz: 4_096_000u, sampleRateHz: 250.0);
        Assert.True(vm.IsAds1282Active);
        Assert.Equal(2.048, vm.OscFullScaleVolts, precision: 9);
        Assert.Equal(2, vm.InputMuxOptions.Count);
        Assert.Contains("Sinc+FIR", vm.SelectedAdcFilter.DisplayName);
        Assert.Contains("ADS1282", vm.AdcPathExpanderHeader);
        Assert.Contains("ADS1282", vm.AdcFilterLabel);
        Assert.True(Assert.Single(vm.RateModeOptions).Adaptive);
        Assert.Equal(3, vm.SelectedAdcFilter.FilterCode);
        Assert.Equal(0x89, vm.SelectedInputMux.MuxCode);

        // Switch back to ADS1262 (7.3728 MHz)
        vm.ApplyHardwareAdcProfile(isV2: true, adcClockHz: 7_372_800u, sampleRateHz: 400.0);
        Assert.False(vm.IsAds1282Active);
        Assert.Equal(2.5, vm.OscFullScaleVolts, precision: 9);
        Assert.Equal(4, vm.InputMuxOptions.Count);
        Assert.Contains("Sinc4", vm.SelectedAdcFilter.DisplayName);
        Assert.Contains("ADS1262", vm.AdcPathExpanderHeader);
        Assert.True(Assert.Single(vm.RateModeOptions).Adaptive);
    }

    [Fact]
    public void OscilloscopeSweepMode_CyclicOverwritesWithoutScrolling_AndPersistsSettings()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"provodka_osc_{Guid.NewGuid():N}.json");
        try
        {
            var fake = new FakeDspEngine();
            using (var vm1 = new MainWindowViewModel(
                engineFactory: _ => fake,
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult("COM4", true, 206, DspStatusCode.Ok),
                autoStart: false,
                stateFilePath: tempPath))
            {
                // Default mode is Cyclic + Volts + AC
                Assert.Equal(OscilloscopeSweepMode.Cyclic, vm1.OscSweepMode);
                Assert.True(vm1.IsOscCyclicMode);
                Assert.Equal(OscilloscopeDisplayUnit.Volts, vm1.OscDisplayUnit);
                Assert.Equal(OscilloscopeCoupling.Ac, vm1.OscCoupling);

                // Resize window to 512 and push samples via direct engine session
                vm1.SetOscWindowLength(512);
                Assert.Equal(512, vm1.OscWindowLength);
                Assert.True(vm1.IsOscWindow512);

                // Configure settings and persist
                vm1.SetOscSweepMode(OscilloscopeSweepMode.Scroll);
                vm1.SetOscDisplayUnit(OscilloscopeDisplayUnit.AdcCounts);
                vm1.SetOscCoupling(OscilloscopeCoupling.Dc);
                vm1.OscShowRaw = false;
                vm1.OscShowGrid = false;
                vm1.OscDivideByPga = false;
                vm1.SetOscManualRangeVolts(0.05);
            }

            using var vm2 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: tempPath);

            Assert.Equal(OscilloscopeSweepMode.Scroll, vm2.OscSweepMode);
            Assert.True(vm2.IsOscScrollMode);
            Assert.Equal(OscilloscopeDisplayUnit.AdcCounts, vm2.OscDisplayUnit);
            Assert.True(vm2.IsOscCountsUnit);
            Assert.Equal(OscilloscopeCoupling.Dc, vm2.OscCoupling);
            Assert.True(vm2.IsOscDcCoupling);
            Assert.False(vm2.OscShowRaw);
            Assert.True(vm2.OscShowFiltered);
            Assert.False(vm2.OscShowGrid);
            Assert.False(vm2.OscDivideByPga);
            Assert.Equal(512, vm2.OscWindowLength);
            Assert.Equal(0.05, vm2.OscManualRangeVolts, precision: 6);
            Assert.False(vm2.IsOscAutoScale);

            // Clear command resets cursor and filled count cleanly
            vm2.ClearOscilloscopeCommand.Execute(null);
            Assert.Equal(0, vm2.OscSweepWriteIndex);
            Assert.Equal(0, vm2.OscSweepFilledCount);
            Assert.NotNull(vm2.OscRawSamples);
            Assert.Equal(512, vm2.OscRawSamples!.Length);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void FreshLayoutOnlyExcludesToolfaceFromGeomash()
    {
        using var vm = new MainWindowViewModel(autoStart: false, stateFilePath: null);
        var factory = new ProvodkaDockFactory(vm);
        foreach (var preset in new[] { WorkspaceLayoutPreset.Drilling, WorkspaceLayoutPreset.Static,
            WorkspaceLayoutPreset.UsoDiagnostics, WorkspaceLayoutPreset.Geomash })
        {
            var root = factory.CreateLayout(preset);
            factory.InitLayout(root);
            Assert.Equal(preset != WorkspaceLayoutPreset.Geomash, factory.IsPanelOpen("ToolfaceTool"));
            if (preset == WorkspaceLayoutPreset.Geomash)
                Assert.False(factory.SetPanelOpen("ToolfaceTool", true));
        }
    }

    [Theory]
    [InlineData("Docked")]
    [InlineData("Pinned")]
    [InlineData("Floating")]
    [InlineData("ClosedWithAnchor")]
    public void GeomashPreset_OmitsOldToolfaceAtStartupAndExplicitLoad(string oldSlot)
    {
        using var seed = new MainWindowViewModel(autoStart: false, stateFilePath: null);
        var oldFactory = new ProvodkaDockFactory(seed);
        var oldRoot = oldFactory.CreateLayout(WorkspaceLayoutPreset.Drilling);
        oldFactory.InitLayout(oldRoot);
        var toolface = FindDockableById(oldRoot, "ToolfaceTool")!;
        if (oldSlot == "Floating")
            oldFactory.FloatDockable(toolface);
        else if (oldSlot == "Pinned")
            oldFactory.PinDockable(toolface);
        else if (oldSlot == "ClosedWithAnchor")
            Assert.True(oldFactory.SetPanelOpen("ToolfaceTool", false));
        var oldTree = oldFactory.CaptureLayout(oldRoot)!;
        var oldFloats = oldFactory.CaptureFloatingWindows(oldRoot);
        if (oldSlot == "Floating")
            Assert.Single(oldFloats!);
        else if (oldSlot == "Pinned")
            Assert.Contains("ToolfaceTool", oldTree.RightPinnedIds!);
        else if (oldSlot == "ClosedWithAnchor")
            Assert.True(oldTree.LastDockedAnchors!.ContainsKey("ToolfaceTool"));

        var path = Path.Combine(Path.GetTempPath(), $"provodka_geomash_without_toolface_{Guid.NewGuid():N}.json");
        try
        {
            WorkspaceStateStore.Save(new WorkspaceStateDto
            {
                ActiveLayoutPreset = "Geomash", DockLayout = oldTree, FloatingWindows = oldFloats
            }, path);
            using (var vm = new MainWindowViewModel(autoStart: false, stateFilePath: path))
                AssertExcluded(vm);

            WorkspaceStateStore.Save(new WorkspaceStateDto
            {
                ActiveLayoutPreset = "Drilling",
                LayoutPresets = new() { ["Geomash"] = new()
                    { DockLayout = oldTree, FloatingWindows = oldFloats, HasFullPlan = false } }
            }, path);
            using var explicitVm = new MainWindowViewModel(autoStart: false, stateFilePath: path);
            Assert.True(explicitVm.IsToolfacePanelOpen);
            explicitVm.SetLayoutPreset(WorkspaceLayoutPreset.Geomash);
            AssertExcluded(explicitVm);
            explicitVm.SetLayoutPreset(WorkspaceLayoutPreset.Drilling);
            Assert.True(explicitVm.IsToolfacePanelOpen);
        }
        finally
        {
            File.Delete(path);
        }

        static void AssertExcluded(MainWindowViewModel vm)
        {
            Assert.Equal(WorkspaceLayoutPreset.Geomash, vm.ActiveLayoutPreset);
            Assert.False(vm.IsToolfacePanelOpen);
            Assert.Null(FindDockableById(vm.Layout, "ToolfaceTool"));
            Assert.DoesNotContain("ToolfaceTool", vm.CaptureCurrentDockLayout()!.RightPinnedIds ?? []);
            Assert.Empty(vm.CaptureCurrentFloatingWindows() ?? []);
            vm.SetPanelOpen("ToolfaceTool", true);
            Assert.False(vm.IsToolfacePanelOpen);
            Assert.True(vm.IsInclinometryPanelOpen);
        }
    }

    [Fact]
    public void FloatingDocuments_ReturnInOriginalOrderAfterRestart_EvenWhenRedockedOutOfOrder()
    {
        using var vm = new MainWindowViewModel(autoStart: false, stateFilePath: null);
        var factory = new ProvodkaDockFactory(vm);
        var root = factory.CreateLayout();
        factory.InitLayout(root);
        var original = Assert.IsAssignableFrom<IDocumentDock>(FindDockableById(root, "CenterDocumentDock"));
        string?[] ids = original.VisibleDockables!.Select(tab => tab.Id).ToArray();
        Assert.Equal(new[] { "SurveyTableDoc", "TrajectoryDoc", "LogChartDoc", "WitsmlProjectDoc", "EventLogDoc", "CurrentMeasurementsDoc" }, ids);
        factory.FloatAllDockables(original.VisibleDockables![0], null);
        var layout = factory.CaptureLayout(root);
        var floats = factory.CaptureFloatingWindows(root);
        Assert.NotNull(layout);
        var window = Assert.Single(floats!);
        Assert.Equal(6, layout!.LastDockedAnchors!.Count);
        Assert.All(layout.LastDockedAnchors.Values, slot => Assert.Equal(ids, slot.TabOrderIds));

        var reloaded = new ProvodkaDockFactory(vm);
        var restoredRoot = reloaded.RestoreLayout(layout, [window]);
        Assert.NotNull(restoredRoot);
        reloaded.InitLayout(restoredRoot!);
        var floatLayout = Assert.Single(restoredRoot!.Windows!).Layout!;
        foreach (int logicalIndex in new[] { 3, 1, 5, 4, 0, 2 })
        {
            var floating = FindDockableById(floatLayout, ids[logicalIndex]!)!;
            Assert.True(reloaded.IsFloatingInWindow(floating));
            Assert.True(reloaded.DockFloatingDockable(floating));
        }

        var restored = Assert.IsAssignableFrom<IDocumentDock>(FindDockableById(restoredRoot, "CenterDocumentDock"));
        Assert.Equal(ids, restored.VisibleDockables!.Select(tab => tab.Id));
        Assert.Empty(restoredRoot.Windows ?? []);
    }

    [Fact]
    public void FloatingPanel_EnablesDockViaOriginalOwner_AndRedocksToExactLastSlot()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
            autoStart: false);

        var factory = new ProvodkaDockFactory(vm);
        IRootDock root = factory.CreateLayout();
        factory.InitLayout(root);

        var mainSplit = Assert.IsAssignableFrom<IProportionalDock>(root.VisibleDockables![0]);
        var leftDock = mainSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "LeftToolDock");
        IDockable usoTool = Assert.Single(leftDock.VisibleDockables!);

        // 1. Float a single-panel dock (LeftToolDock collapses so remaining docks fill space)
        factory.FloatDockable(usoTool);

        Assert.True(factory.IsFloatingInWindow(usoTool));
        Assert.NotNull(usoTool.OriginalOwner); // Enables Dock 12.2.0 built-in "Dock" menu item
        Assert.DoesNotContain(leftDock, mainSplit.VisibleDockables!);

        // 2. Invoke PinDockable (the command bound to the "Dock" MenuItem) -> restores to LeftToolDock at index 0
        factory.PinDockable(usoTool);

        Assert.False(factory.IsFloatingInWindow(usoTool));
        Assert.Null(usoTool.OriginalOwner);
        Assert.True(root.Windows is null || root.Windows.Count == 0);

        var restoredMainDocks = mainSplit.VisibleDockables!
            .Where(d => d is IDock && d is not IProportionalDockSplitter)
            .Cast<IDock>()
            .ToList();
        Assert.Equal(3, restoredMainDocks.Count);
        Assert.Equal("LeftToolDock", restoredMainDocks[0].Id);
        Assert.Equal("CenterDock", restoredMainDocks[1].Id);
        var restoredRight = Assert.IsAssignableFrom<IProportionalDock>(restoredMainDocks[2]);
        Assert.Equal("RightSplitDock", restoredRight.Id);
        Assert.Equal(new[] { "RightToolDock", "RightBottomToolDock" },
            restoredRight.VisibleDockables!.OfType<IToolDock>().Select(dock => dock.Id));
        Assert.Contains(usoTool, restoredMainDocks[0].VisibleDockables!);
        Assert.InRange(restoredMainDocks.Sum(d => d.Proportion), 0.999, 1.001);

        // 3. Float the first tab from the current drilling analytics tab group.
        var centerDock = Assert.IsAssignableFrom<IProportionalDock>(restoredMainDocks[1]);
        var bottomZone = centerDock.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "BottomZoneSplit");
        var analytics = bottomZone.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "AnalyticsSplitDock");
        var tabs = analytics.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "SyncCorrelationDock");
        string?[] originalTabs = tabs.VisibleDockables!.Select(panel => panel.Id).ToArray();
        Assert.Equal(new[] { "SyncCorrelationDoc", "CorrelationDoc", "VectorsTool" }, originalTabs);
        IDockable syncCorrelation = tabs.VisibleDockables![0];

        factory.FloatDockable(syncCorrelation);
        Assert.True(factory.IsFloatingInWindow(syncCorrelation));
        Assert.Same(tabs, syncCorrelation.OriginalOwner);
        Assert.Equal(originalTabs.Skip(1), tabs.VisibleDockables!.Select(panel => panel.Id));

        factory.PinDockable(syncCorrelation);
        Assert.False(factory.IsFloatingInWindow(syncCorrelation));
        Assert.Null(syncCorrelation.OriginalOwner);
        Assert.Same(tabs, syncCorrelation.Owner);
        Assert.Same(syncCorrelation, tabs.VisibleDockables![0]);
        Assert.Equal(originalTabs, tabs.VisibleDockables!.Select(panel => panel.Id));

        // 4. Drag-to-float via DockService passes targetWindowOwner=mainSplit (IProportionalDock) and sourceToolDock as dockable
        var oscDock = bottomZone.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "OscilloscopeDock");
        IDockable oscPanel = Assert.Single(oscDock.VisibleDockables!);

        factory.SplitToWindow(mainSplit, oscDock, 100, 100, 600, 320);
        Assert.True(factory.IsFloatingInWindow(oscPanel));
        Assert.NotNull(oscPanel.OriginalOwner);
        Assert.DoesNotContain(oscDock, bottomZone.VisibleDockables!);

        factory.PinDockable(oscPanel);
        Assert.False(factory.IsFloatingInWindow(oscPanel));
        Assert.Null(oscPanel.OriginalOwner);
        var restoredCenterDocks = bottomZone.VisibleDockables!
            .Where(d => d is IDock && d is not IProportionalDockSplitter)
            .Cast<IDock>()
            .ToList();
        Assert.Equal("OscilloscopeDock", restoredCenterDocks[0].Id);
        Assert.Contains(oscPanel, restoredCenterDocks[0].VisibleDockables!);
    }

    [Fact]
    public void PinnedAutoHidePanel_PersistsAcrossRestart_AndUnpinsCleanlyToOriginalEdge()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
            autoStart: false);

        var factory1 = new ProvodkaDockFactory(vm);
        IRootDock root1 = factory1.CreateLayout();
        factory1.InitLayout(root1);

        var mainSplit1 = Assert.IsAssignableFrom<IProportionalDock>(root1.VisibleDockables![0]);
        var leftDock1 = mainSplit1.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "LeftToolDock");
        IDockable usoTool1 = Assert.Single(leftDock1.VisibleDockables!);

        // 1. Auto-Hide (Pin) UsoControlTool and resize its Auto-Hide flyout to 420x780
        factory1.PinDockable(usoTool1);
        Assert.True(factory1.IsDockablePinned(usoTool1));
        Assert.NotNull(root1.LeftPinnedDockables);
        Assert.Contains(usoTool1, root1.LeftPinnedDockables!);
        usoTool1.SetPinnedBounds(0, 0, 420, 780);

        // 2. Capture layout before shutdown
        DockNodeDto? savedDto = factory1.CaptureLayout(root1);
        Assert.NotNull(savedDto);
        Assert.NotNull(savedDto!.LeftPinnedIds);
        Assert.Contains("UsoControlTool", savedDto.LeftPinnedIds!);
        Assert.NotNull(savedDto.PinnedBounds);
        Assert.True(savedDto.PinnedBounds!.TryGetValue("UsoControlTool", out DockPinnedBoundsDto? savedBounds));
        Assert.Equal(420, savedBounds!.Width, precision: 1);
        Assert.Equal(780, savedBounds.Height, precision: 1);

        // 3. Simulate app restart with a fresh factory restoring savedDto
        var factory2 = new ProvodkaDockFactory(vm);
        IRootDock? root2 = factory2.RestoreLayout(savedDto);
        Assert.NotNull(root2);
        factory2.InitLayout(root2!);

        Assert.NotNull(root2!.LeftPinnedDockables);
        IDockable restoredUso = Assert.Single(root2.LeftPinnedDockables!);
        Assert.Equal("UsoControlTool", restoredUso.Id);
        Assert.Same(factory2, restoredUso.Factory);
        Assert.Same(root2, restoredUso.Owner);
        Assert.True(factory2.IsDockablePinned(restoredUso));
        restoredUso.GetPinnedBounds(out _, out _, out double restoredW, out double restoredH);
        Assert.Equal(420, restoredW, precision: 1);
        Assert.Equal(780, restoredH, precision: 1);

        // 4. Unpin after restart with persisted LastDockedAnchors -> restores exact original docked proportion (0.21)
        var mainSplit2 = Assert.IsAssignableFrom<IProportionalDock>(root2.VisibleDockables![0]);
        mainSplit2.SetVisibleBounds(0, 0, 1200, 800);

        factory2.PinDockable(restoredUso);
        Assert.False(factory2.IsDockablePinned(restoredUso));
        Assert.Empty(root2.LeftPinnedDockables!);

        var restoredDocks = mainSplit2.VisibleDockables!
            .Where(d => d is IDock && d is not IProportionalDockSplitter)
            .Cast<IDock>()
            .ToList();
        Assert.Equal("LeftToolDock", restoredDocks[0].Id);
        var restoredLeft = Assert.IsAssignableFrom<IToolDock>(restoredDocks[0]);
        Assert.Equal(Alignment.Left, restoredLeft.Alignment);
        Assert.InRange(restoredLeft.Proportion, 0.19, 0.23);
        Assert.Contains(restoredUso, restoredLeft.VisibleDockables!);

        // 5. Legacy JSON without LastDockedAnchors falls back to saved PinnedBounds proportion (420 / 1200 = 0.35)
        savedDto.LastDockedAnchors = null;
        var factory3 = new ProvodkaDockFactory(vm);
        IRootDock? root3 = factory3.RestoreLayout(savedDto);
        Assert.NotNull(root3);
        factory3.InitLayout(root3!);
        var mainSplit3 = Assert.IsAssignableFrom<IProportionalDock>(root3!.VisibleDockables![0]);
        mainSplit3.SetVisibleBounds(0, 0, 1200, 800);
        IDockable legacyUso = Assert.Single(root3.LeftPinnedDockables!);
        factory3.PinDockable(legacyUso);
        var legacyLeft = Assert.IsAssignableFrom<IToolDock>(mainSplit3.VisibleDockables!
            .Where(d => d is IDock && d is not IProportionalDockSplitter)
            .Cast<IDock>()
            .First());
        Assert.Equal("LeftToolDock", legacyLeft.Id);
        Assert.InRange(legacyLeft.Proportion, 0.34, 0.36);
    }

    [Fact]
    public void ManualGainOnly_DefaultsToOneAndMigratesOldSelection()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"provodka_gain_{Guid.NewGuid():N}.json");
        try
        {
            using var vm = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(), uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false, stateFilePath: tempPath);
            Assert.Equal(0, vm.GainIndex);
            Assert.Equal(6, vm.GainOptions.Count);
            Assert.All(vm.GainOptions, option => Assert.InRange(option.GainIndex, 0, 5));
            vm.SetGainCommand.Execute("3");
            Assert.Equal(3, vm.GainIndex);
            Assert.Equal(3, vm.EffectiveGainIndex);
            vm.GainIndex = -1;
            Assert.Equal(0, vm.GainIndex);
            Assert.Equal(0, vm.BuildLiveSettings("COM4").GainIndex);
            Assert.Equal(0, vm.EffectiveGainIndex);
        }
        finally { if (File.Exists(tempPath)) File.Delete(tempPath); }
    }

    [Fact]
    public async Task UsoV2Connection_ShowsFirmwareVersionInTopBarBadge_AndCleanLabels()
    {
        var fake = new FakeDspEngine
        {
            UsoInfo = new UsoRuntimeInfo(
                ProtocolVersion: 2,
                UsoId: 206,
                FwMajor: 2,
                FwMinor: 0,
                FwPatch: 2,
                AdcId: 0x01,
                DrCode: 0x08,
                Decimation: 1,
                AdcFilter: 3,
                ChopEnabled: false,
                Inpmux: 0x89,
                AdcStatus: 0,
                HwFault: false,
                ActiveSampleRateHz: 400.0,
                HwSampleRateHz: 400.0,
                AdcClockHz: 7_372_800u,
                CrcErrors: 0,
                DroppedSamples: 0,
                MissedDrdy: 0,
                TxOverflows: 0,
                RxPackets: 12,
                ActiveGainIndex: 2)
        };

        using var vm = new MainWindowViewModel(
            engineFactory: _ => fake,
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM4", true, 206, DspStatusCode.Ok),
            autoStart: true);

        for (int i = 0; i < 40 && !vm.IsConnected; i++)
            await Task.Delay(25);

        Assert.True(vm.IsConnected);
        Assert.Equal("УСО32 V2 (v2.0.2)", vm.ModeBadge);
        Assert.Equal("COM4 (УСО32 #206)", vm.DetectedUsoLabel);
        Assert.DoesNotContain("CRC16", vm.ActiveProtocolLabel);
        Assert.DoesNotContain("Fs=", vm.StatusBanner);
        Assert.DoesNotContain("SIMD", vm.StatusBanner);

        // Fixed working profile firmwares (STM32 v3.2.1 @ 250/400 Hz, ADS1282 v2.1.1 @ 500 Hz)
        var stmFixed = fake.UsoInfo! with { FwMajor = 3, FwMinor = 2, FwPatch = 1, ActiveSampleRateHz = 250.0 };
        var ads1282Fixed = fake.UsoInfo! with { FwMajor = 2, FwMinor = 1, FwPatch = 1, ActiveSampleRateHz = 500.0, AdcClockHz = 4_096_000u };
        Assert.True(stmFixed.IsFixedWorkingProfile);
        Assert.True(ads1282Fixed.IsFixedWorkingProfile);
        Assert.Equal("V2 (v3.2.1) • 250 Гц • фильтр ПК", MainWindowViewModel.FormatProtocolLabel(stmFixed, 250.0));
        Assert.Equal("V2 (v2.1.1) • 500 Гц • фильтр ПК", MainWindowViewModel.FormatProtocolLabel(ads1282Fixed, 500.0));
    }

    [Fact]
    public void SpSearchStatusSnapshot_FromNative_MapsAllFieldsAndHelpers()
    {
        var native = new DspSpSearchStatusNative
        {
            State = DspSpSearchState.Recovery,
            ActiveBranch = DspSpBranch.Accum,
            UsableFrames = 6,
            SpanFrames = 8,
            Polarity = -1,
            VerifyHits = 2,
            VerifyMisses = 0,
            PeriodFrozen = 1,
            NominalPeriodSec = 40.300,
            EstimatedPeriodSec = 40.306,
            DriftPpm = 148.9,
            DeltaTMaxSec = 0.250,
            ProfileZScore = 7.4,
            ProfileCosine = 0.96,
            CompetitorRatio = 2.3,
            AccumMeanPeak = 0.28,
            LastRejectReason = DspSpRejectReason.SignalLost,
            ChannelPhaseDegX10 = -875
        };

        SpSearchStatusSnapshot snap = SpSearchStatusSnapshot.FromNative(in native);

        Assert.Equal(DspSpSearchState.Recovery, snap.State);
        Assert.Equal(DspSpBranch.Accum, snap.ActiveBranch);
        Assert.Equal(6, snap.UsableFrames);
        Assert.Equal(8, snap.SpanFrames);
        Assert.Equal(-1, snap.Polarity);
        Assert.True(snap.PeriodFrozen);
        Assert.True(snap.IsLocked);
        Assert.True(snap.HasActiveHypothesis);
        Assert.Equal(40.306, snap.EstimatedPeriodSec, precision: 6);
        Assert.Equal(DspSpRejectReason.SignalLost, snap.LastRejectReason);
        Assert.Equal(-87.5, snap.ChannelPhaseDeg, precision: 3);
    }

    [Fact]
    public void SpSearchFormatters_ProduceClearRussianDiagnostics_WithoutCallingCorrelationProbability()
    {
        Assert.Equal("Поиск", MainWindowViewModel.FormatSpSearchState(DspSpSearchState.Search));
        Assert.Equal("Кандидат", MainWindowViewModel.FormatSpSearchState(DspSpSearchState.Candidate));
        Assert.Equal("Проверка", MainWindowViewModel.FormatSpSearchState(DspSpSearchState.Verifying));
        Assert.Equal("Сопровождение", MainWindowViewModel.FormatSpSearchState(DspSpSearchState.Tracking));
        Assert.Equal("Восстановление", MainWindowViewModel.FormatSpSearchState(DspSpSearchState.Recovery));

        Assert.Equal("Быстрая", MainWindowViewModel.FormatSpBranch(DspSpBranch.Fast));
        Assert.Equal("Накопление", MainWindowViewModel.FormatSpBranch(DspSpBranch.Accum));
        Assert.Equal("—", MainWindowViewModel.FormatSpBranch(DspSpBranch.None));

        var recovery = new SpSearchStatusSnapshot(
            DspSpSearchState.Recovery,
            DspSpBranch.Accum,
            6,
            8,
            -1,
            2,
            0,
            true,
            40.300,
            40.306,
            44.0,
            0.25,
            8.1,
            0.98,
            2.4,
            0.25,
            DspSpRejectReason.SignalLost);

        Assert.Equal("6 / 8 кадр. • пол. −", MainWindowViewModel.FormatSpHistorySummary(recovery));
        var rotated = recovery with { Polarity = 1, ChannelPhaseDeg = -87.0 };
        Assert.Equal("6 / 8 кадр. • пол. + (φ -87°)", MainWindowViewModel.FormatSpHistorySummary(rotated));
        Assert.Equal("40.306 с (+44 ppm) [заморожен]", MainWindowViewModel.FormatSpPeriodSummary(recovery));
        string quality = MainWindowViewModel.FormatSpQualitySummary(recovery);
        Assert.Equal("Z: 8.1 • Форма: 0.98 • Отрыв: 2.4×", quality);
        Assert.DoesNotContain("вероятн", quality, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Восстановление • Накопление • T фикс.", MainWindowViewModel.FormatSpHeaderBadge(recovery));
        Assert.Equal("Потеря подтверждения СП", MainWindowViewModel.FormatSpRejectReason(DspSpRejectReason.SignalLost));
        Assert.NotEmpty(MainWindowViewModel.FormatSpRejectReason(DspSpRejectReason.ManualCancel));
    }

    [Fact]
    public async Task SpSearchDiagnostics_AndExplicitCancelVsReset_WorkEndToEnd()
    {
        double[] accumProfile = new double[53];
        accumProfile[26] = 0.25;
        accumProfile[25] = 0.12;
        accumProfile[27] = 0.12;

        var fake = new FakeDspEngine
        {
            NextSyncTrace = new SyncCorrTraceSnapshot([2, 8, 24, 5], 5, 24, 1, LockedProfile: null, WindowPoints: 400),
            NextAccumProfile = accumProfile,
            NextSpStatus = new SpSearchStatusSnapshot(
                DspSpSearchState.Tracking,
                DspSpBranch.Accum,
                5,
                5,
                1,
                2,
                0,
                false,
                40.300,
                40.306,
                44.0,
                0.25,
                8.1,
                0.98,
                2.4,
                0.25,
                DspSpRejectReason.SignalLost)
        };

        using var vm = new MainWindowViewModel(
            engineFactory: _ => fake,
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM4", true, 206, DspStatusCode.Ok),
            autoStart: true);

        for (int i = 0; i < 40 && !vm.IsConnected; i++)
            await Task.Delay(25);

        Assert.True(vm.IsConnected);
        vm.FlushPlotsToUi();

        Assert.Equal(DspSpSearchState.Tracking, vm.SpSearchState);
        Assert.Equal("Сопровождение", vm.SpSearchStateLabel);
        Assert.Equal("Накопление", vm.SpSearchBranchLabel);
        Assert.Equal("5 кадр. • пол. +", vm.SpHistorySummary);
        Assert.Equal("40.306 с (+44 ppm)", vm.SpPeriodSummary);
        Assert.Equal("Z: 8.1 • Форма: 0.98 • Отрыв: 2.4×", vm.SpQualitySummary);
        Assert.Equal("Сопровождение • Накопление", vm.SpHeaderBadge);
        Assert.False(vm.HasSpRejectReason);
        Assert.NotNull(vm.LockedProfile);
        Assert.Equal(53, vm.LockedProfile!.Length);
        Assert.Equal(25, vm.LockedProfile![26]);

        vm.SelectSpSearchCommand.Execute("FrameMax");
        Assert.True(fake.FrameMaxMode);
        Assert.False(vm.AutomaticSpSearch);
        vm.SelectSpSearchCommand.Execute("Auto");
        Assert.False(fake.FrameMaxMode);
        Assert.True(vm.AutomaticSpSearch);

        // 1. Explicit manual sync cancel: excludes current hypothesis without wiping accumulated frame history
        vm.CancelSyncCommand.Execute(null);
        Assert.Equal(1, fake.CancelSyncCalls);
        Assert.Equal(0, fake.ResetSpHistoryCalls);
        Assert.Equal(DspSpSearchState.Search, vm.SpSearchState);
        Assert.Equal("5 кадр.", vm.SpHistorySummary);
        Assert.True(vm.HasSpRejectReason);
        Assert.Contains("исключена", vm.SpRejectReasonLabel);
        Assert.Null(vm.LockedProfile);

        // 2. Separate explicit full history reset: wipes history & sync correlation history
        vm.ResetSpHistoryCommand.Execute(null);
        Assert.Equal(1, fake.ResetSpHistoryCalls);
        Assert.Equal("0 кадр.", vm.SpHistorySummary);
        Assert.False(vm.HasSpRejectReason);
        Assert.Empty(vm.SyncCorrHistory);
    }

    [Fact]
    public void SpectrumAndSpectrogramSettings_PersistAcrossSessions()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"provodka_spec_{Guid.NewGuid():N}.json");
        try
        {
            using (var vm1 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: tempPath))
            {
                // Defaults match classic Spectrum analyzer
                Assert.Equal(SpectrumDisplayMode.Spectrum, vm1.SpecDisplayMode);
                Assert.True(vm1.IsSpecModeSpectrum);
                Assert.Equal(SpectrumSignalSource.Filtered, vm1.SpecSignalSource);
                Assert.Equal(SpectrogramPalette.Inferno, vm1.SpecPalette);
                Assert.Equal(512, vm1.SpecFftSize);
                Assert.Equal(65.0, vm1.SpecMaxFreqHz, precision: 3);
                Assert.Equal(-80.0, vm1.SpecFloorDb, precision: 3);
                Assert.Equal(240, vm1.SpecHistoryRows);
                Assert.True(vm1.SpecShowGrid);
                Assert.False(vm1.SpecPeakHold);

                // Configure Spectrogram & custom settings
                vm1.SetSpecDisplayMode(SpectrumDisplayMode.Spectrogram);
                vm1.SetSpecSignalSource(SpectrumSignalSource.Raw);
                vm1.SetSpecPalette(SpectrogramPalette.Viridis);
                vm1.SetSpecFftSize(1024);
                vm1.SetSpecMaxFreqHz(25.0);
                vm1.SetSpecFloorDb(-60.0);
                vm1.SetSpecHistoryRows(120);
                vm1.SpecShowGrid = false;
                vm1.SpecPeakHold = true;
            }

            using var vm2 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: tempPath);

            Assert.Equal(SpectrumDisplayMode.Spectrogram, vm2.SpecDisplayMode);
            Assert.True(vm2.IsSpecModeSpectrogram);
            Assert.Equal(SpectrumSignalSource.Raw, vm2.SpecSignalSource);
            Assert.True(vm2.IsSpecSourceRaw);
            Assert.Equal(SpectrogramPalette.Viridis, vm2.SpecPalette);
            Assert.True(vm2.IsSpecPaletteViridis);
            Assert.Equal(1024, vm2.SpecFftSize);
            Assert.True(vm2.IsSpecFft1024);
            Assert.Equal(25.0, vm2.SpecMaxFreqHz, precision: 3);
            Assert.True(vm2.IsSpecMaxFreq25);
            Assert.Equal(-60.0, vm2.SpecFloorDb, precision: 3);
            Assert.True(vm2.IsSpecFloor60);
            Assert.Equal(120, vm2.SpecHistoryRows);
            Assert.True(vm2.IsSpecHistory120);
            Assert.False(vm2.SpecShowGrid);
            Assert.True(vm2.SpecPeakHold);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task SpectrogramHistory_AccumulatesSlices_SwitchesSource_AndRespectsFreezeAndClear()
    {
        var fake = new FakeDspEngine();
        using var vm = new MainWindowViewModel(
            engineFactory: _ => fake,
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM4", true, 206, DspStatusCode.Ok),
            autoStart: true);

        for (int i = 0; i < 40 && !vm.IsConnected; i++)
            await Task.Delay(25);

        Assert.True(vm.IsConnected);
        vm.SetSpecDisplayMode(SpectrumDisplayMode.Combined);
        vm.SpecPeakHold = true;

        const double fs = 250.0;
        double[] raw50Hz = new double[256];
        double[] fir5Hz = new double[256];
        for (int i = 0; i < 256; i++)
        {
            raw50Hz[i] = Math.Sin(2.0 * Math.PI * 50.0 * i / fs);
            fir5Hz[i] = Math.Sin(2.0 * Math.PI * 5.0 * i / fs);
        }

        // Push two blocks (Filtered source -> ~5 Hz peak)
        fake.EmitSignal(new SignalSnapshot(raw50Hz, fir5Hz, OverflowDetected: false));
        fake.EmitSignal(new SignalSnapshot(raw50Hz, fir5Hz, OverflowDetected: false));

        Assert.NotNull(vm.LatestSpectrum);
        Assert.InRange(vm.LatestSpectrum!.PeakFrequencyHz, 4.0, 6.0);
        Assert.Equal(2, vm.SpectrogramHistory.Count);
        Assert.NotNull(vm.SpectrumPeakHoldDb);
        Assert.Equal(vm.LatestSpectrum.MagnitudesDb.Length, vm.SpectrumPeakHoldDb!.Length);

        // Switch signal source to RAW -> immediately recomputes ~50 Hz peak without pushing phantom waterfall row
        vm.SetSpecSignalSource(SpectrumSignalSource.Raw);
        Assert.NotNull(vm.LatestSpectrum);
        Assert.InRange(vm.LatestSpectrum!.PeakFrequencyHz, 48.0, 52.0);
        Assert.Equal(2, vm.SpectrogramHistory.Count);

        // Freeze pauses further spectrogram slices
        vm.SpecIsFrozen = true;
        fake.EmitSignal(new SignalSnapshot(raw50Hz, fir5Hz, OverflowDetected: false));
        Assert.Equal(2, vm.SpectrogramHistory.Count);

        // Unfreeze & clear
        vm.SpecIsFrozen = false;
        vm.ClearSpectrumCommand.Execute(null);
        Assert.Empty(vm.SpectrogramHistory);
        Assert.Null(vm.SpectrumPeakHoldDb);
    }

    [Fact]
    public async Task ToolfaceHistory_PreservesChannelPerPoint_WhenSwitchingGtfAndMtf()
    {
        var fake = new FakeDspEngine();
        using var vm = new MainWindowViewModel(
            engineFactory: _ => fake,
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM4", true, 206, DspStatusCode.Ok),
            autoStart: true);

        for (int i = 0; i < 40 && !vm.IsConnected; i++)
            await Task.Delay(25);

        Assert.True(vm.IsConnected);

        fake.EmitToolface(new ToolfaceReading(1000, DspToolfaceChannel.Gravity, 0, 45.0, 90, 0.2));
        fake.EmitToolface(new ToolfaceReading(2000, DspToolfaceChannel.Magnetic, 1, 135.0, 88, 0.2));
        fake.EmitToolface(new ToolfaceReading(3000, DspToolfaceChannel.Static, 2, 225.0, 92, 0.2));

        Assert.Equal(DspToolfaceChannel.Static, vm.ToolfaceChannel);
        Assert.Equal(3, vm.ToolfaceHistory.Count);
        Assert.Equal(new ToolfaceHistoryPoint(45.0, DspToolfaceChannel.Gravity), vm.ToolfaceHistory[0]);
        Assert.Equal(new ToolfaceHistoryPoint(135.0, DspToolfaceChannel.Magnetic), vm.ToolfaceHistory[1]);
        Assert.Equal(new ToolfaceHistoryPoint(225.0, DspToolfaceChannel.Static), vm.ToolfaceHistory[2]);
    }

    [Fact]
    public void ToolfaceSettings_PersistAcrossSessions()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"provodka_tf_{Guid.NewGuid():N}.json");
        try
        {
            using (var vm1 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: tempPath))
            {
                Assert.Equal(ToolfaceChannelFilter.Auto, vm1.ToolfaceChannelFilter);
                Assert.Equal(ToolfaceAngleFormat.Range0To360, vm1.ToolfaceAngleFormat);
                Assert.Equal(6, vm1.ToolfaceHistoryLength);
                Assert.False(vm1.ToolfaceHistoryMatchChannel);
                Assert.Equal(0.0, vm1.ToolfaceOffsetDeg, precision: 3);
                Assert.False(vm1.ToolfaceTargetEnabled);
                Assert.Equal(15.0, vm1.ToolfaceToleranceDeg, precision: 3);
                Assert.True(vm1.ToolfaceShowCrosshairs);
                Assert.True(vm1.ToolfaceShowMetrics);
                Assert.False(vm1.ToolfaceIgnoreLowRel);

                vm1.SetToolfaceChannelFilter(ToolfaceChannelFilter.MagneticOnly);
                vm1.SetToolfaceAngleFormat(ToolfaceAngleFormat.SignedLeftRight);
                vm1.SetToolfaceHistoryLength(12);
                vm1.ToolfaceHistoryMatchChannel = true;
                vm1.SetToolfaceTargetDeg(135.0, enableTarget: true);
                vm1.SetToolfaceToleranceDeg(10.0);
                vm1.ToolfaceShowCrosshairs = false;
                vm1.ToolfaceShowMetrics = false;
                vm1.ToolfaceIgnoreLowRel = true;
            }

            using var vm2 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                uiDispatcher: a => a(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                autoStart: false,
                stateFilePath: tempPath);

            Assert.Equal(ToolfaceChannelFilter.MagneticOnly, vm2.ToolfaceChannelFilter);
            Assert.Equal(ToolfaceAngleFormat.SignedLeftRight, vm2.ToolfaceAngleFormat);
            Assert.Equal(12, vm2.ToolfaceHistoryLength);
            Assert.True(vm2.ToolfaceHistoryMatchChannel);
            Assert.Equal(0.0, vm2.ToolfaceOffsetDeg, precision: 3);
            Assert.True(vm2.ToolfaceTargetEnabled);
            Assert.Equal(135.0, vm2.ToolfaceTargetDeg, precision: 3);
            Assert.Equal(10.0, vm2.ToolfaceToleranceDeg, precision: 3);
            Assert.False(vm2.ToolfaceShowCrosshairs);
            Assert.False(vm2.ToolfaceShowMetrics);
            Assert.True(vm2.ToolfaceIgnoreLowRel);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task ToolfaceSettings_FilterChannel_IgnoreLowRel_SnapTarget_AndFreezeWorkCorrectly()
    {
        var fake = new FakeDspEngine();
        using var vm = new MainWindowViewModel(
            engineFactory: _ => fake,
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM4", true, 206, DspStatusCode.Ok),
            autoStart: true);

        for (int i = 0; i < 40 && !vm.IsConnected; i++)
            await Task.Delay(25);

        Assert.True(vm.IsConnected);
        vm.DcpThreshold = 60;
        vm.ToolfaceIgnoreLowRel = true;
        vm.SetToolfaceChannelFilter(ToolfaceChannelFilter.GravityOnly);

        // Magnetic reading ignored by GravityOnly filter (though cached)
        fake.EmitToolface(new ToolfaceReading(1000, DspToolfaceChannel.Magnetic, 0, 210.0, 90, 0.2));
        Assert.False(vm.IsToolfaceAngleValid);

        // Low-reliability GTF ignored when ToolfaceIgnoreLowRel is enabled
        fake.EmitToolface(new ToolfaceReading(2000, DspToolfaceChannel.Gravity, 1, 30.0, 40, 0.2));
        Assert.False(vm.IsToolfaceAngleValid);

        // Reliable GTF accepted
        fake.EmitToolface(new ToolfaceReading(3000, DspToolfaceChannel.Gravity, 2, 100.0, 85, 0.2));
        Assert.True(vm.IsToolfaceAngleValid);
        Assert.Equal(100.0, vm.ToolfaceAngleDeg, precision: 3);
        Assert.Single(vm.ToolfaceHistory);

        // Snap already corrected direction: there is no mutable visual offset anymore.
        vm.SetCurrentToolfaceAsTargetCommand.Execute(null);
        Assert.True(vm.ToolfaceTargetEnabled);
        Assert.Equal(100.0, vm.ToolfaceTargetDeg, precision: 1);

        // Switching channel filter to MagneticOnly immediately displays cached MTF reading (210°)
        vm.SetToolfaceChannelFilter(ToolfaceChannelFilter.MagneticOnly);
        Assert.Equal(DspToolfaceChannel.Magnetic, vm.ToolfaceChannel);
        Assert.Equal(210.0, vm.ToolfaceAngleDeg, precision: 3);

        // Freeze prevents new updates from moving the needle; unfreeze catches up to cached reading
        vm.ToolfaceIsFrozen = true;
        fake.EmitToolface(new ToolfaceReading(4000, DspToolfaceChannel.Magnetic, 3, 250.0, 92, 0.2));
        Assert.Equal(210.0, vm.ToolfaceAngleDeg, precision: 3);

        vm.ToolfaceIsFrozen = false;
        Assert.Equal(250.0, vm.ToolfaceAngleDeg, precision: 3);

        // Clear history empties trail cleanly
        vm.ClearToolfaceHistoryCommand.Execute(null);
        Assert.Empty(vm.ToolfaceHistory);
    }

    [Fact]
    public async Task SpSyncLoss_ClearsVectorsAndCodeScores_AndSetsSyncLostStatus()
    {
        var fake = new FakeDspEngine
        {
            NextSpStatus = new SpSearchStatusSnapshot(
                DspSpSearchState.Tracking,
                DspSpBranch.Fast,
                UsableFrames: 6,
                SpanFrames: 6,
                Polarity: 1,
                VerifyHits: 3,
                VerifyMisses: 0,
                PeriodFrozen: false,
                NominalPeriodSec: 137.6,
                EstimatedPeriodSec: 137.6,
                DriftPpm: 0.0,
                DeltaTMaxSec: 0.01,
                ProfileZScore: 8.5,
                ProfileCosine: 0.96,
                CompetitorRatio: 0.25,
                AccumMeanPeak: 0.91,
                LastRejectReason: DspSpRejectReason.None)
        };

        using var vm = new MainWindowViewModel(
            engineFactory: _ => fake,
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM4", true, 206, DspStatusCode.Ok),
            autoStart: true);

        for (int i = 0; i < 40 && !vm.IsConnected; i++)
            await Task.Delay(25);

        Assert.True(vm.IsConnected);

        vm.FlushPlotsToUi();
        Assert.True(vm.IsSpSynchronized);
        Assert.False(vm.IsSpSyncLost);

        int[] scores = new int[16];
        scores[3] = 91;
        fake.EmitVector(new VectorReading(1, 0, 39, 0x03, 91, 0, 1, scores));
        fake.EmitVector(new VectorReading(1, 1, 39, 0x15, 84, 0, 1, scores));

        Assert.Equal(2, vm.DecodedVectors.Count);
        Assert.Equal(0x15, vm.LatestWinningCode5Bit);
        Assert.NotNull(vm.LatestCodeScoresPct);
        Assert.False(vm.ShowVectorsEmptyState);

        // Simulate SP sync loss -> Recovery (SignalLost)
        fake.NextSpStatus = new SpSearchStatusSnapshot(
            DspSpSearchState.Recovery,
            DspSpBranch.Fast,
            UsableFrames: 6,
            SpanFrames: 7,
            Polarity: 1,
            VerifyHits: 3,
            VerifyMisses: 2,
            PeriodFrozen: true,
            NominalPeriodSec: 137.6,
            EstimatedPeriodSec: 137.6,
            DriftPpm: 0.0,
            DeltaTMaxSec: 0.01,
            ProfileZScore: 2.1,
            ProfileCosine: 0.30,
            CompetitorRatio: 0.85,
            AccumMeanPeak: 0.22,
            LastRejectReason: DspSpRejectReason.SignalLost);

        vm.FlushPlotsToUi();

        Assert.False(vm.IsSpSynchronized);
        Assert.True(vm.IsSpSyncLost);
        Assert.Empty(vm.DecodedVectors);
        Assert.Null(vm.LatestCodeScoresPct);
        Assert.Equal(-1, vm.LatestWinningCode5Bit);
        Assert.True(vm.ShowVectorsEmptyState);
        Assert.Contains("потеряна", vm.VectorsStatusMessage, StringComparison.OrdinalIgnoreCase);

        // Re-lock and decode vector -> clears lost state
        fake.NextSpStatus = fake.NextSpStatus with
        {
            State = DspSpSearchState.Tracking,
            LastRejectReason = DspSpRejectReason.None,
            PeriodFrozen = false
        };
        vm.FlushPlotsToUi();
        fake.EmitVector(new VectorReading(2, 0, 39, 0x09, 89, 0, 1, scores));

        Assert.True(vm.IsSpSynchronized);
        Assert.False(vm.IsSpSyncLost);
        Assert.Single(vm.DecodedVectors);
        Assert.False(vm.ShowVectorsEmptyState);

        // Manual CancelSync also clears vectors & code correlations
        vm.CancelSyncCommand.Execute(null);
        Assert.False(vm.IsSpSynchronized);
        Assert.True(vm.IsSpSyncLost);
        Assert.Empty(vm.DecodedVectors);
        Assert.Null(vm.LatestCodeScoresPct);
        Assert.Equal(-1, vm.LatestWinningCode5Bit);
    }

    [Fact]
    public async Task ToolfaceElapsedInterval_UpdatesLiveSinceLastReceivedToolface()
    {
        double nowSec = 100.0;
        var fake = new FakeDspEngine();
        using var vm = new MainWindowViewModel(
            engineFactory: _ => fake,
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM4", true, 206, DspStatusCode.Ok),
            autoStart: true,
            clockSeconds: () => nowSec);

        for (int i = 0; i < 40 && !vm.IsConnected; i++)
            await Task.Delay(25);

        Assert.True(vm.IsConnected);
        Assert.Null(vm.ToolfaceElapsedSec);
        Assert.Equal("—", vm.ToolfaceElapsedText);

        fake.EmitToolface(new ToolfaceReading(1000, DspToolfaceChannel.Gravity, 0, 120.0, 90, 0.2));
        Assert.Equal(0.0, vm.ToolfaceElapsedSec!.Value, precision: 3);
        Assert.Equal("0.0 с", vm.ToolfaceElapsedText);

        nowSec = 104.3;
        vm.FlushPlotsToUi();
        Assert.Equal(4.3, vm.ToolfaceElapsedSec!.Value, precision: 2);
        Assert.Equal("4.3 с", vm.ToolfaceElapsedText);

        nowSec = 165.0;
        vm.FlushPlotsToUi();
        Assert.Equal("1м 05с", vm.ToolfaceElapsedText);

        // Next received toolface resets elapsed interval back to 0
        fake.EmitToolface(new ToolfaceReading(2000, DspToolfaceChannel.Gravity, 1, 130.0, 92, 0.2));
        Assert.Equal(0.0, vm.ToolfaceElapsedSec!.Value, precision: 3);
        Assert.Equal("0.0 с", vm.ToolfaceElapsedText);
    }

    [Fact]
    public async Task ToolfaceHistory_ContinuesShiftingAndExpiringAtSynchronizedCadence_AndPausesWhenFrozen()
    {
        double nowSec = 0.0;
        var fake = new FakeDspEngine();
        using var vm = new MainWindowViewModel(
            engineFactory: _ => fake,
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM4", true, 206, DspStatusCode.Ok),
            autoStart: true,
            clockSeconds: () => nowSec);

        for (int i = 0; i < 40 && !vm.IsConnected; i++)
            await Task.Delay(25);

        Assert.True(vm.IsConnected);
        vm.SetToolfaceHistoryLength(6);

        // Synchronized readings every 5.0 s -> learns cadence = 5.0 s
        fake.EmitToolface(new ToolfaceReading(1000, DspToolfaceChannel.Gravity, 0, 45.0, 90, 0.2));
        nowSec = 5.0;
        fake.EmitToolface(new ToolfaceReading(2000, DspToolfaceChannel.Gravity, 1, 90.0, 91, 0.2));
        nowSec = 10.0;
        fake.EmitToolface(new ToolfaceReading(3000, DspToolfaceChannel.Magnetic, 2, 135.0, 92, 0.2));

        Assert.Equal(3, vm.ToolfaceHistory.Count);
        Assert.Equal(3, vm.ToolfaceHistoryFreshness.Count);
        Assert.Equal(4.0 / 6.0, vm.ToolfaceHistoryFreshness[0], precision: 3);
        Assert.Equal(5.0 / 6.0, vm.ToolfaceHistoryFreshness[1], precision: 3);
        Assert.Equal(1.0, vm.ToolfaceHistoryFreshness[2], precision: 3);

        // Sync lost: no new OTK for 5.0 s -> all 3 dots shift inward by exactly 1 synchronized slot
        nowSec = 15.0;
        vm.FlushPlotsToUi();

        Assert.Equal(3, vm.ToolfaceHistory.Count);
        Assert.Equal(3.0 / 6.0, vm.ToolfaceHistoryFreshness[0], precision: 3);
        Assert.Equal(4.0 / 6.0, vm.ToolfaceHistoryFreshness[1], precision: 3);
        Assert.Equal(5.0 / 6.0, vm.ToolfaceHistoryFreshness[2], precision: 3);

        // While frozen, trail does NOT shift or expire
        vm.ToolfaceIsFrozen = true;
        nowSec = 35.0;
        vm.FlushPlotsToUi();
        Assert.Equal(3, vm.ToolfaceHistory.Count);
        Assert.Equal(3.0 / 6.0, vm.ToolfaceHistoryFreshness[0], precision: 3);

        // Unfreeze -> resumes aging from current clock without losing frozen points in a jump
        vm.ToolfaceIsFrozen = false;
        nowSec = 50.0; // +15.0 s = +3 synchronized intervals -> oldest point reaches age 6 and expires
        vm.FlushPlotsToUi();

        Assert.Equal(2, vm.ToolfaceHistory.Count);
        Assert.Equal(new ToolfaceHistoryPoint(90.0, DspToolfaceChannel.Gravity), vm.ToolfaceHistory[0]);
        Assert.Equal(new ToolfaceHistoryPoint(135.0, DspToolfaceChannel.Magnetic), vm.ToolfaceHistory[1]);
        Assert.Equal(1.0 / 6.0, vm.ToolfaceHistoryFreshness[0], precision: 3);
        Assert.Equal(2.0 / 6.0, vm.ToolfaceHistoryFreshness[1], precision: 3);

        // +10.0 s more (+2 synchronized intervals) -> remaining 2 points expire cleanly
        nowSec = 60.0;
        vm.FlushPlotsToUi();
        Assert.Empty(vm.ToolfaceHistory);
        Assert.Empty(vm.ToolfaceHistoryFreshness);
    }

    [Fact]
    public void ToolfaceDial_TryComputeAngleFromPoint_ResolvesCompassAnglesAndRejectsCenterOrOutside()
    {
        var size = new Avalonia.Size(200, 200);

        // Top (12 o'clock) = 0°
        Assert.True(ProvodkaNG.Desktop.Controls.ToolfaceDialControl.TryComputeAngleFromPoint(size, new Avalonia.Point(100, 20), out double topDeg));
        Assert.Equal(0.0, topDeg, precision: 3);

        // Right (3 o'clock) = 90°
        Assert.True(ProvodkaNG.Desktop.Controls.ToolfaceDialControl.TryComputeAngleFromPoint(size, new Avalonia.Point(180, 100), out double rightDeg));
        Assert.Equal(90.0, rightDeg, precision: 3);

        // Bottom (6 o'clock) = 180°
        Assert.True(ProvodkaNG.Desktop.Controls.ToolfaceDialControl.TryComputeAngleFromPoint(size, new Avalonia.Point(100, 180), out double botDeg));
        Assert.Equal(180.0, botDeg, precision: 3);

        // Left (9 o'clock) = 270°
        Assert.True(ProvodkaNG.Desktop.Controls.ToolfaceDialControl.TryComputeAngleFromPoint(size, new Avalonia.Point(20, 100), out double leftDeg));
        Assert.Equal(270.0, leftDeg, precision: 3);

        // Upper-right diagonal = 45°, upper-left diagonal = 315°
        Assert.True(ProvodkaNG.Desktop.Controls.ToolfaceDialControl.TryComputeAngleFromPoint(size, new Avalonia.Point(150, 50), out double urDeg));
        Assert.Equal(45.0, urDeg, precision: 3);
        Assert.True(ProvodkaNG.Desktop.Controls.ToolfaceDialControl.TryComputeAngleFromPoint(size, new Avalonia.Point(50, 50), out double ulDeg));
        Assert.Equal(315.0, ulDeg, precision: 3);

        // Dead center (< 4 px) and outside bounds are rejected
        Assert.False(ProvodkaNG.Desktop.Controls.ToolfaceDialControl.TryComputeAngleFromPoint(size, new Avalonia.Point(100, 100), out _));
        Assert.False(ProvodkaNG.Desktop.Controls.ToolfaceDialControl.TryComputeAngleFromPoint(size, new Avalonia.Point(100, 220), out _));
    }

    [Fact]
    public void ClosingPanels_CollapsesEmptyDocks_PersistsClosedIds_AndReopensToExactOrDefaultSlot()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            autoStart: false,
            stateFilePath: null);

        Assert.True(vm.IsSpectrumPanelOpen);
        Assert.True(vm.IsToolfacePanelOpen);
        Assert.True(vm.IsVectorsPanelOpen);

        // 1. Close Spectrum & Vectors via ViewModel toggle properties
        vm.IsSpectrumPanelOpen = false;
        vm.IsVectorsPanelOpen = false;

        Assert.False(vm.IsSpectrumPanelOpen);
        Assert.False(vm.IsVectorsPanelOpen);
        Assert.True(vm.IsInclinometryPanelOpen);

        // Reopen Spectrum in same session -> returns to AnalyticsSplitDock index 0
        vm.IsSpectrumPanelOpen = true;
        Assert.True(vm.IsSpectrumPanelOpen);

        // 2. Close Toolface + Vectors, capture layout snapshot -> ClosedPanelIds persisted across restart
        vm.IsToolfacePanelOpen = false;
        DockNodeDto? snapshot = vm.CaptureCurrentDockLayout();
        Assert.NotNull(snapshot);
        Assert.NotNull(snapshot!.ClosedPanelIds);
        Assert.Contains("ToolfaceTool", snapshot.ClosedPanelIds!);
        Assert.Contains("VectorsTool", snapshot.ClosedPanelIds!);
        Assert.DoesNotContain("SpectrumDoc", snapshot.ClosedPanelIds!);

        // Restore in a fresh factory -> closed panels remain closed
        var factory2 = new ProvodkaDockFactory(vm);
        IRootDock? restored = factory2.RestoreLayout(snapshot);
        Assert.NotNull(restored);
        factory2.InitLayout(restored!);

        Assert.False(factory2.IsPanelOpen("ToolfaceTool"));
        Assert.False(factory2.IsPanelOpen("VectorsTool"));
        Assert.True(factory2.IsPanelOpen("OscilloscopeDoc"));

        // Reopen Toolface after restart -> lands in RightToolDock inside RightSplitDock on MainSplitDock
        Assert.True(factory2.SetPanelOpen("ToolfaceTool", true));
        Assert.True(factory2.IsPanelOpen("ToolfaceTool"));
        var mainSplit2 = Assert.IsAssignableFrom<IProportionalDock>(restored!.VisibleDockables![0]);
        var mainDocks2 = mainSplit2.VisibleDockables!
            .Where(d => d is IDock && d is not IProportionalDockSplitter)
            .Cast<IDock>()
            .ToList();
        var rightSplit2 = Assert.IsAssignableFrom<IProportionalDock>(mainDocks2[^1]);
        Assert.Equal("RightSplitDock", rightSplit2.Id);
        Assert.Contains(rightSplit2.VisibleDockables!, d => d is IToolDock td && td.Id == "RightToolDock");
        Assert.InRange(mainDocks2.Sum(d => d.Proportion), 0.999, 1.001);

        // ShowAllClosedPanels reopens Vectors cleanly into the bottom zone
        factory2.ShowAllClosedPanels();
        Assert.True(factory2.IsPanelOpen("VectorsTool"));
    }

    [Fact]
    public void ClosingPinnedPanel_RemovesFromPinnedStrip_AndMarksClosed()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            autoStart: false,
            stateFilePath: null);

        var factory = new ProvodkaDockFactory(vm);
        IRootDock root = factory.CreateLayout();
        factory.InitLayout(root);

        var mainSplit = Assert.IsAssignableFrom<IProportionalDock>(root.VisibleDockables![0]);
        var leftDock = mainSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "LeftToolDock");
        IDockable usoTool = Assert.Single(leftDock.VisibleDockables!);

        Assert.True(usoTool.CanClose);
        factory.PinDockable(usoTool);
        Assert.True(factory.IsDockablePinned(usoTool));
        Assert.True(factory.IsPanelOpen("UsoControlTool"));

        factory.CloseDockable(usoTool);
        Assert.False(factory.IsDockablePinned(usoTool));
        Assert.False(factory.IsPanelOpen("UsoControlTool"));
        Assert.True(root.LeftPinnedDockables is null || root.LeftPinnedDockables.Count == 0);
    }

    [Fact]
    public void TogglePanelOffAndOn_PreservesLiveVisibleBoundsProportions_AndRepeatedCycles()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            autoStart: false,
            stateFilePath: null);

        var factory = new ProvodkaDockFactory(vm);
        IRootDock root = factory.CreateLayout();
        factory.InitLayout(root);

        var mainSplit = Assert.IsAssignableFrom<IProportionalDock>(root.VisibleDockables![0]);
        var mainDocks = mainSplit.VisibleDockables!
            .Where(d => d is IDock && d is not IProportionalDockSplitter)
            .Cast<IDock>()
            .ToList();
        Assert.Equal(3, mainDocks.Count);

        // Simulate user dragging splitters in Avalonia: VisibleBounds updated to 15% / 50% / 35%, while Proportion is NaN/stale
        mainDocks[0].SetVisibleBounds(0, 0, 150, 800);
        mainDocks[1].SetVisibleBounds(150, 0, 500, 800);
        mainDocks[2].SetVisibleBounds(650, 0, 350, 800);
        mainDocks[0].Proportion = double.NaN;
        mainDocks[1].Proportion = double.NaN;
        mainDocks[2].Proportion = double.NaN;

        // 1. Collapse the right column. Its space goes to the workspace, not the opposite toolbar.
        Assert.True(factory.SetPanelOpen("ToolfaceTool", false));
        Assert.True(factory.SetPanelOpen("InclinometryTool", false));
        Assert.False(factory.IsPanelOpen("ToolfaceTool"));
        Assert.False(factory.IsPanelOpen("InclinometryTool"));

        var afterCloseDocks = mainSplit.VisibleDockables!
            .Where(d => d is IDock && d is not IProportionalDockSplitter)
            .Cast<IDock>()
            .ToList();
        Assert.Equal(2, afterCloseDocks.Count);
        Assert.Equal(new[] { "LeftToolDock", "CenterDock" }, afterCloseDocks.Select(dock => dock.Id));
        Assert.Equal(0.15, afterCloseDocks[0].Proportion, precision: 3);
        Assert.Equal(0.85, afterCloseDocks[1].Proportion, precision: 3);

        // 2. Recheck Inclinometry & Toolface -> exact 15% / 50% / 35% outer column proportions and slot order must be restored!
        Assert.True(factory.SetPanelOpen("InclinometryTool", true));
        Assert.True(factory.SetPanelOpen("ToolfaceTool", true));
        Assert.True(factory.IsPanelOpen("ToolfaceTool"));
        Assert.True(factory.IsPanelOpen("InclinometryTool"));

        var restoredDocks = mainSplit.VisibleDockables!
            .Where(d => d is IDock && d is not IProportionalDockSplitter)
            .Cast<IDock>()
            .ToList();
        Assert.Equal(3, restoredDocks.Count);
        Assert.Equal("LeftToolDock", restoredDocks[0].Id);
        Assert.Equal("CenterDock", restoredDocks[1].Id);
        Assert.Equal("RightSplitDock", restoredDocks[2].Id);
        Assert.InRange(restoredDocks[0].Proportion, 0.145, 0.155);
        Assert.InRange(restoredDocks[1].Proportion, 0.495, 0.505);
        Assert.InRange(restoredDocks[2].Proportion, 0.345, 0.355);

        // Verify Owner chain is intact so a second close/reopen cycle works identically
        var restoredRightSplit = Assert.IsAssignableFrom<IProportionalDock>(restoredDocks[2]);
        Assert.Same(mainSplit, restoredRightSplit.Owner);
        var restoredRightTop = restoredRightSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "RightToolDock");
        IDockable reopenedToolface = Assert.Single(restoredRightTop.VisibleDockables!);
        Assert.Same(restoredRightTop, reopenedToolface.Owner);
        Assert.Same(restoredRightSplit, restoredRightTop.Owner);

        // 3. Second cycle: collapse entire AnalyticsSplitDock (all bottom-right analytics panels), then reopen Spectrum -> sole child has Proportion 1.0
        Assert.True(factory.SetPanelOpen("SpectrumDoc", false));
        Assert.True(factory.SetPanelOpen("SyncCorrelationDoc", false));
        Assert.True(factory.SetPanelOpen("CorrelationDoc", false));
        Assert.True(factory.SetPanelOpen("VectorsTool", false));
        Assert.True(factory.SetPanelOpen("SpectrumDoc", true));

        var centerDock = Assert.IsAssignableFrom<IProportionalDock>(restoredDocks[1]);
        var bottomZone = centerDock.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "BottomZoneSplit");
        var analyticsSplit = bottomZone.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "AnalyticsSplitDock");
        var soleChild = Assert.IsAssignableFrom<IToolDock>(Assert.Single(analyticsSplit.VisibleDockables!));
        Assert.Equal(1.0, soleChild.Proportion, precision: 3);
    }

    [Fact]
    public void AutoHidePinnedPanel_TogglingOffAndOn_HidesAndRestoresAutoHideHeaderOnFirstClick_AndPersistsAcrossRestart()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            autoStart: false,
            stateFilePath: null);

        var factory = new ProvodkaDockFactory(vm);
        IRootDock root = factory.CreateLayout();
        factory.InitLayout(root);

        var mainSplit = Assert.IsAssignableFrom<IProportionalDock>(root.VisibleDockables![0]);
        var leftDock = mainSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "LeftToolDock");
        IDockable usoTool = Assert.Single(leftDock.VisibleDockables!);

        // Pin panel into Auto-Hide strip (collapsed: header visible on left edge)
        factory.PinDockable(usoTool);
        Assert.Contains(usoTool, root.LeftPinnedDockables!);
        Assert.True(factory.IsPanelOpen("UsoControlTool"));

        // Simulate Dock leaving Owner pointing at the collapsed ToolDock (where FindRoot returns null)
        usoTool.Owner = leftDock;

        // 1st click (uncheck): Auto-Hide header must immediately disappear on 1st click
        Assert.True(factory.SetPanelOpen("UsoControlTool", false));
        Assert.False(factory.IsPanelOpen("UsoControlTool"));
        Assert.True(root.LeftPinnedDockables is null || root.LeftPinnedDockables.Count == 0);
        Assert.Null(root.PinnedDock);

        // 2nd click (check): Auto-Hide header must immediately reappear collapsed on LeftPinnedDockables (NOT unpinned!)
        Assert.True(factory.SetPanelOpen("UsoControlTool", true));
        Assert.True(factory.IsPanelOpen("UsoControlTool"));
        Assert.NotNull(root.LeftPinnedDockables);
        Assert.Contains(usoTool, root.LeftPinnedDockables!);
        Assert.Null(root.PinnedDock);
        Assert.Same(root, usoTool.Owner);
        Assert.DoesNotContain(mainSplit.VisibleDockables!, d => d is IToolDock td && td.Id == "LeftToolDock");

        // Repeated toggle cycle (3rd & 4th clicks) must also work on 1st click every time
        Assert.True(factory.SetPanelOpen("UsoControlTool", false));
        Assert.False(factory.IsPanelOpen("UsoControlTool"));
        Assert.Empty(root.LeftPinnedDockables!);

        // Capture layout while closed from Auto-Hide -> persists ClosedPanelIds + ClosedPinnedEdges across restart
        DockNodeDto? snapshot = factory.CaptureLayout(root);
        Assert.NotNull(snapshot);
        Assert.NotNull(snapshot!.ClosedPanelIds);
        Assert.Contains("UsoControlTool", snapshot.ClosedPanelIds!);
        Assert.NotNull(snapshot.ClosedPinnedEdges);
        Assert.Equal("Left", snapshot.ClosedPinnedEdges!["UsoControlTool"]);

        // Restore in a fresh factory -> stays closed, and checking it restores Auto-Hide header on left edge
        var factory2 = new ProvodkaDockFactory(vm);
        IRootDock? root2 = factory2.RestoreLayout(snapshot);
        Assert.NotNull(root2);
        factory2.InitLayout(root2!);
        Assert.False(factory2.IsPanelOpen("UsoControlTool"));

        Assert.True(factory2.SetPanelOpen("UsoControlTool", true));
        Assert.True(factory2.IsPanelOpen("UsoControlTool"));
        Assert.NotNull(root2!.LeftPinnedDockables);
        Assert.Single(root2.LeftPinnedDockables!, d => d.Id == "UsoControlTool");
        Assert.Null(root2.PinnedDock);

        // Back in original session: re-check restores Auto-Hide header, and subsequent unpin restores LeftToolDock
        Assert.True(factory.SetPanelOpen("UsoControlTool", true));
        Assert.Contains(usoTool, root.LeftPinnedDockables!);

        factory.PinDockable(usoTool);
        Assert.Empty(root.LeftPinnedDockables!);
        var restoredDocks = mainSplit.VisibleDockables!
            .Where(d => d is IDock && d is not IProportionalDockSplitter)
            .Cast<IDock>()
            .ToList();
        Assert.Equal("LeftToolDock", restoredDocks[0].Id);
        Assert.Contains(usoTool, restoredDocks[0].VisibleDockables!);
    }

    [Fact]
    public void AutoHideToggleOnOff_PreservesPanelForUnsetCenterAndMultiTabDocks_AndDisablesDockAsDocument()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            autoStart: false,
            stateFilePath: null);

        var factory = new ProvodkaDockFactory(vm);
        IRootDock root = factory.CreateLayout();
        factory.InitLayout(root);

        // 1. All 8 tool panels disable "Dock as Tabbed Document", and all 5 central Documents disable Auto-Hide (CanPin=false).
        var allTools = new List<ITool>();
        var allDocs = new List<IDocument>();
        void CollectPanels(IDockable node)
        {
            if (node is IDock dock && dock.VisibleDockables is not null)
            {
                foreach (IDockable child in dock.VisibleDockables)
                    CollectPanels(child);
            }
            else if (node is ITool tool)
            {
                allTools.Add(tool);
            }
            else if (node is IDocument doc)
            {
                allDocs.Add(doc);
            }
        }
        CollectPanels(root);
        Assert.Equal(8, allTools.Count);
        Assert.Equal(6, allDocs.Count);
        Assert.All(allTools, panel => Assert.False(panel.CanDockAsDocument));
        Assert.All(allDocs, doc => Assert.False(doc.CanPin));

        var mainSplit = Assert.IsAssignableFrom<IProportionalDock>(root.VisibleDockables![0]);
        var centerDock = mainSplit.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "CenterDock");
        var bottomZone = centerDock.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "BottomZoneSplit");

        // 2. Sole-child edge dock (LeftToolDock: UsoControlTool):
        //    Auto-Hide ON must cleanly collapse LeftToolDock (never leaving an empty 0px zombie dock);
        //    clicking Pin on the Auto-Hide flyout must restore LeftToolDock with exact proportion, and repeat cleanly.
        var leftDock = mainSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "LeftToolDock");
        IDockable usoTool = Assert.Single(leftDock.VisibleDockables!);

        for (int cycle = 0; cycle < 2; cycle++)
        {
            factory.PinDockable(usoTool);
            Assert.True(factory.IsPanelOpen("UsoControlTool"));
            Assert.NotNull(root.LeftPinnedDockables);
            Assert.Contains(usoTool, root.LeftPinnedDockables!);
            Assert.DoesNotContain(mainSplit.VisibleDockables!, d => d is IToolDock td && td.Id == "LeftToolDock");

            // Simulate user opening the Auto-Hide flyout and clicking the Pin button (PART_PinButton)
            root.PinnedDock = new Dock.Model.Mvvm.Controls.ToolDock
            {
                Alignment = Alignment.Left,
                VisibleDockables = factory.CreateList<IDockable>(usoTool),
                ActiveDockable = usoTool,
                Owner = root,
                Factory = factory
            };
            usoTool.Owner = root.PinnedDock;

            factory.PinDockable(usoTool);
            Assert.True(factory.IsPanelOpen("UsoControlTool"));
            Assert.Empty(root.LeftPinnedDockables!);
            Assert.Null(root.PinnedDock);

            var mainChildren = mainSplit.VisibleDockables!
                .Where(d => d is IDock && d is not IProportionalDockSplitter)
                .Cast<IDock>()
                .ToList();
            Assert.Equal("LeftToolDock", mainChildren[0].Id);
            Assert.Contains(usoTool, mainChildren[0].VisibleDockables!);
            Assert.Same(mainChildren[0], usoTool.Owner);
            Assert.InRange(mainChildren[0].Proportion, 0.17, 0.25);
            Assert.InRange(mainChildren.Sum(d => d.Proportion), 0.999, 1.001);
        }

        // 3. Bottom-zone panel below CenterDocumentDock (OscilloscopeDoc): even if Alignment is Unset,
        //    strict geometric zone rule pins it to Bottom; Auto-Hide OFF returns it to BottomZoneSplit[0].
        var oscDock = bottomZone.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "OscilloscopeDock");
        oscDock.Alignment = Alignment.Unset;
        IDockable oscDoc = Assert.Single(oscDock.VisibleDockables!);

        factory.PinDockable(oscDoc);
        Assert.True(factory.IsPanelOpen("OscilloscopeDoc"));
        Assert.NotNull(root.BottomPinnedDockables);
        Assert.Contains(oscDoc, root.BottomPinnedDockables!);
        Assert.DoesNotContain(bottomZone.VisibleDockables!, d => d is IToolDock td && td.Id == "OscilloscopeDock");

        factory.PinDockable(oscDoc);
        Assert.True(factory.IsPanelOpen("OscilloscopeDoc"));
        Assert.Empty(root.BottomPinnedDockables!);
        var bottomZoneChildren = bottomZone.VisibleDockables!
            .Where(d => d is IDock && d is not IProportionalDockSplitter)
            .Cast<IDock>()
            .ToList();
        Assert.Equal("OscilloscopeDock", bottomZoneChildren[0].Id);
        Assert.Contains(oscDoc, bottomZoneChildren[0].VisibleDockables!);
        Assert.InRange(bottomZoneChildren[0].Proportion, 0.40, 0.50);

        // 4. Multi-tab live bottom dock (SyncCorrelationDock: SyncCorrelationDoc + CorrelationDoc + VectorsTool) with PinnedDock flyout open:
        //    Auto-Hide ON -> BottomPinnedDockables; Auto-Hide OFF -> returns cleanly to SyncCorrelationDock[0] without vanishing
        var analyticsSplit = bottomZone.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "AnalyticsSplitDock");
        var multiTabBottomDock = analyticsSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "SyncCorrelationDock");
        IDockable syncCorrTool = multiTabBottomDock.VisibleDockables!.Single(d => d.Id == "SyncCorrelationDoc");

        factory.PinDockable(syncCorrTool);
        Assert.True(factory.IsPanelOpen("SyncCorrelationDoc"));
        Assert.NotNull(root.BottomPinnedDockables);
        Assert.Contains(syncCorrTool, root.BottomPinnedDockables!);
        Assert.Equal(2, multiTabBottomDock.VisibleDockables!.Count);

        // Simulate user opening the Auto-Hide flyout and clicking Pin on the flyout chrome
        root.PinnedDock = new Dock.Model.Mvvm.Controls.ToolDock
        {
            Alignment = Alignment.Bottom,
            VisibleDockables = factory.CreateList<IDockable>(syncCorrTool),
            ActiveDockable = syncCorrTool,
            Owner = root,
            Factory = factory
        };

        factory.PinDockable(root.PinnedDock);
        Assert.True(factory.IsPanelOpen("SyncCorrelationDoc"));
        Assert.Empty(root.BottomPinnedDockables!);
        Assert.Null(root.PinnedDock);
        Assert.Equal(3, multiTabBottomDock.VisibleDockables!.Count);
        Assert.Equal("SyncCorrelationDoc", multiTabBottomDock.VisibleDockables![0].Id);
        Assert.Equal("CorrelationDoc", multiTabBottomDock.VisibleDockables![1].Id);
        Assert.Equal("VectorsTool", multiTabBottomDock.VisibleDockables![2].Id);
        Assert.Same(multiTabBottomDock, syncCorrTool.Owner);
    }

    [Fact]
    public void SpectrumControl_ClampLabelX_DoesNotThrowWhenPlotNarrowerThanLabel()
    {
        // Previously Math.Clamp threw ArgumentException when width < labelWidth (e.g. spectrogram squeezed to 60..93px).
        double lxNarrow = SpectrumControl.ClampLabelX(centerX: 48.0, labelWidth: 20.0, left: 38.0, width: 10.0);
        Assert.Equal(38.0, lxNarrow);

        double lxZero = SpectrumControl.ClampLabelX(centerX: 38.0, labelWidth: 16.0, left: 38.0, width: 0.0);
        Assert.Equal(38.0, lxZero);

        double lxNan = SpectrumControl.ClampLabelX(centerX: double.NaN, labelWidth: 14.0, left: 38.0, width: 100.0);
        Assert.Equal(38.0, lxNan);

        double lxNormalLeft = SpectrumControl.ClampLabelX(centerX: 38.0, labelWidth: 14.0, left: 38.0, width: 200.0);
        Assert.Equal(38.0, lxNormalLeft);

        double lxNormalRight = SpectrumControl.ClampLabelX(centerX: 238.0, labelWidth: 14.0, left: 38.0, width: 200.0);
        Assert.Equal(224.0, lxNormalRight);

        double lxNormalMid = SpectrumControl.ClampLabelX(centerX: 138.0, labelWidth: 14.0, left: 38.0, width: 200.0);
        Assert.Equal(131.0, lxNormalMid);
    }

    [Fact]
    public void SpectrumControl_ShouldShowColorbar_HidesWhenNarrowOrPlainSpectrum()
    {
        Assert.False(SpectrumControl.ShouldShowColorbar(SpectrumDisplayMode.Spectrum, 400.0));
        Assert.False(SpectrumControl.ShouldShowColorbar(SpectrumDisplayMode.Spectrogram, 90.0));
        Assert.False(SpectrumControl.ShouldShowColorbar(SpectrumDisplayMode.Combined, 139.0));
        Assert.True(SpectrumControl.ShouldShowColorbar(SpectrumDisplayMode.Spectrogram, 140.0));
        Assert.True(SpectrumControl.ShouldShowColorbar(SpectrumDisplayMode.Combined, 320.0));
    }

    [Fact]
    public void SpectrumControl_ComputeCombinedHeights_NeverOverflowsPlotHeight()
    {
        double[] testHeights = [0.0, 2.0, 10.0, 24.0, 48.0, 64.0, 80.0, 150.0, 320.0];
        foreach (double h in testHeights)
        {
            (double topH, double gap, double botH) = SpectrumControl.ComputeCombinedHeights(h);
            if (h <= 2.0)
            {
                Assert.Equal(0.0, topH);
                Assert.Equal(0.0, botH);
                continue;
            }

            Assert.True(topH >= 1.0, $"topH={topH} for h={h}");
            Assert.True(botH >= 1.0, $"botH={botH} for h={h}");
            Assert.True(topH + gap + botH <= h + 1e-6, $"topH({topH})+gap({gap})+botH({botH}) overflowed h={h}");
        }
    }

    [Fact]
    public void FloatingWindow_PersistsAcrossRestart_KeepsMenuChecked_AndDocksBackToExactLastSlot()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
            uiDispatcher: a => a(),
            autoStart: false);
        var factory = new ProvodkaDockFactory(vm);
        IRootDock root = factory.CreateLayout();
        factory.InitLayout(root);

        // Locate SpectrumDoc in BottomZoneSplit -> AnalyticsSplitDock -> SpectrumDock
        var mainSplit = root.VisibleDockables!.OfType<IProportionalDock>().Single();
        var centerDock = mainSplit.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "CenterDock");
        var bottomZone = centerDock.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "BottomZoneSplit");
        var analyticsSplit = bottomZone.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "AnalyticsSplitDock");
        var specDock = analyticsSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "SpectrumDock");
        IDockable specPanel = specDock.VisibleDockables!.Single(d => d.Id == "SpectrumDoc");

        // Float SpectrumDoc into a floating window with custom bounds
        factory.SplitToWindow(specDock, specPanel, 240, 180, 640, 420, null);
        Assert.True(factory.IsFloatingInWindow(specPanel));
        Assert.True(factory.IsPanelOpen("SpectrumDoc"));
        Assert.NotNull(root.Windows);
        IDockWindow floatedWin = Assert.Single(root.Windows!);
        floatedWin.X = 310;
        floatedWin.Y = 220;
        floatedWin.Width = 680;
        floatedWin.Height = 460;
        floatedWin.Topmost = true;

        // Capture full workspace state (DockLayout + FloatingWindows) and round-trip through JSON
        DockNodeDto? savedLayout = factory.CaptureLayout(root);
        List<DockFloatingWindowDto>? savedFloating = factory.CaptureFloatingWindows(root);
        Assert.NotNull(savedLayout);
        Assert.NotNull(savedFloating);
        Assert.Single(savedFloating!);
        Assert.NotNull(savedLayout!.LastDockedAnchors);
        Assert.True(savedLayout.LastDockedAnchors!.ContainsKey("SpectrumDoc"));
        Assert.DoesNotContain("SpectrumDoc", savedLayout.ClosedPanelIds ?? []);

        string statePath = Path.Combine(Path.GetTempPath(), $"provodka_float_test_{Guid.NewGuid():N}.json");
        try
        {
            WorkspaceStateStore.Save(new WorkspaceStateDto
            {
                Version = 1,
                DockLayout = savedLayout,
                FloatingWindows = savedFloating
            }, statePath);

            WorkspaceStateDto? reloadedDto = WorkspaceStateStore.Load(statePath);
            Assert.NotNull(reloadedDto);
            Assert.NotNull(reloadedDto!.FloatingWindows);
            Assert.Single(reloadedDto.FloatingWindows!);
            Assert.Equal(310, reloadedDto.FloatingWindows![0].X);
            Assert.Equal(220, reloadedDto.FloatingWindows[0].Y);
            Assert.Equal(680, reloadedDto.FloatingWindows[0].Width);
            Assert.Equal(460, reloadedDto.FloatingWindows[0].Height);
            Assert.True(reloadedDto.FloatingWindows[0].Topmost);

            // Restore into a brand new factory simulating app restart
            var factory2 = new ProvodkaDockFactory(vm);
            IRootDock? restoredRoot = factory2.RestoreLayout(reloadedDto.DockLayout, reloadedDto.FloatingWindows);
            Assert.NotNull(restoredRoot);
            factory2.InitLayout(restoredRoot!);

            Assert.True(factory2.IsPanelOpen("SpectrumDoc"));
            Assert.NotNull(restoredRoot!.Windows);
            IDockWindow restoredWin = Assert.Single(restoredRoot.Windows!);
            Assert.Equal(310, restoredWin.X);
            Assert.Equal(220, restoredWin.Y);
            Assert.Equal(680, restoredWin.Width);
            Assert.Equal(460, restoredWin.Height);
            Assert.False(restoredWin.Topmost); // Legacy global Topmost must not be applied to an owned host.

            IDockable restoredSpecPanel = FindDockableById(restoredWin.Layout!, "SpectrumDoc")!;
            Assert.NotNull(restoredSpecPanel);
            Assert.True(factory2.IsFloatingInWindow(restoredSpecPanel));
            Assert.NotNull(restoredSpecPanel.OriginalOwner); // Enables built-in "Dock" action

            // Click "Dock" (PinDockable) after app restart -> must dock back to AnalyticsSplitDock slot 0!
            factory2.PinDockable(restoredSpecPanel);
            Assert.False(factory2.IsFloatingInWindow(restoredSpecPanel));
            Assert.True(factory2.IsPanelOpen("SpectrumDoc"));
            Assert.True(restoredRoot.Windows is null || restoredRoot.Windows.Count == 0);

            var mainSplit2 = restoredRoot.VisibleDockables!.OfType<IProportionalDock>().Single();
            var centerDock2 = mainSplit2.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "CenterDock");
            var bottomZone2 = centerDock2.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "BottomZoneSplit");
            var analyticsSplit2 = bottomZone2.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "AnalyticsSplitDock");
            var analyticsDocks = analyticsSplit2.VisibleDockables!.OfType<IToolDock>().ToList();
            Assert.Equal("SpectrumDock", analyticsDocks[0].Id);
            Assert.Contains(analyticsDocks[0].VisibleDockables!, d => d.Id == "SpectrumDoc");
        }
        finally
        {
            if (File.Exists(statePath))
                File.Delete(statePath);
        }
    }

    [Fact]
    public void FloatingWindow_ShutdownSequence_DoesNotOverwriteSavedFloatingWindows()
    {
        string statePath = Path.Combine(Path.GetTempPath(), $"provodka_float_shutdown_{Guid.NewGuid():N}.json");
        try
        {
            using (var vm1 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                uiDispatcher: a => a(),
                autoStart: false,
                stateFilePath: statePath))
            {
                IRootDock root1 = vm1.Layout!;
                var mainSplit = root1.VisibleDockables!.OfType<IProportionalDock>().Single();
                var leftDock = mainSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "LeftToolDock");
                IDockable usoPanel = leftDock.VisibleDockables!.Single(d => d.Id == "UsoControlTool");

                root1.Factory!.SplitToWindow(leftDock, usoPanel, 150, 140, 380, 620, null);
                Assert.True(vm1.IsUsoControlPanelOpen);
                Assert.NotNull(root1.Windows);
                Assert.Single(root1.Windows!);

                // Simulate MainWindow.OnClosing -> save before shutdown -> close floating windows -> Dispose
                vm1.SaveWorkspaceStateOnClosing();
                vm1.CloseAllFloatingWindowsForShutdown();
            }

            // Reopen fresh MainWindowViewModel from the persisted state file
            using var vm2 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                uiDispatcher: a => a(),
                autoStart: false,
                stateFilePath: statePath);

            Assert.True(vm2.IsUsoControlPanelOpen);
            Assert.NotNull(vm2.Layout?.Windows);
            IDockWindow restoredWin = Assert.Single(vm2.Layout!.Windows!);
            Assert.Equal(380, restoredWin.Width);
            Assert.Equal(620, restoredWin.Height);
            Assert.NotNull(FindDockableById(restoredWin.Layout!, "UsoControlTool"));
        }
        finally
        {
            if (File.Exists(statePath))
                File.Delete(statePath);
        }
    }

    [Fact]
    public void AutoHideToggleOnOff_VerticalRightSplit_RestoresExactTopAndBottomPositions_SingleBothAndAfterRestart()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
            uiDispatcher: a => a(),
            autoStart: false,
            stateFilePath: null);

        var factory = new ProvodkaDockFactory(vm);
        IRootDock root = factory.CreateLayout();
        factory.InitLayout(root);

        var mainSplit = Assert.IsAssignableFrom<IProportionalDock>(root.VisibleDockables![0]);
        var existingRightSplit = mainSplit.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "RightSplitDock");
        var rightDock = existingRightSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "RightToolDock");
        var existingBottomRightDock = existingRightSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "RightBottomToolDock");

        IDockable toolface = Assert.Single(rightDock.VisibleDockables!);
        IDockable inclinometry = Assert.Single(existingBottomRightDock.VisibleDockables!);

        // Simulate Dock 12.2.0 SplitToDock creating a vertical right split with generic IDs ("IProportionalDock" / "IToolDock")
        // and even a stale RightToolDock.Owner still pointing to MainSplitDock.
        var bottomRightDock = new Dock.Model.Mvvm.Controls.ToolDock
        {
            Id = "IToolDock",
            Alignment = Alignment.Unset,
            Proportion = 0.60,
            IsCollapsable = true,
            VisibleDockables = factory.CreateList<IDockable>(inclinometry),
            ActiveDockable = inclinometry,
            Factory = factory
        };
        inclinometry.Owner = bottomRightDock;

        rightDock.Proportion = 0.40;
        var rightSplit = new Dock.Model.Mvvm.Controls.ProportionalDock
        {
            Id = "IProportionalDock",
            Orientation = Orientation.Vertical,
            Proportion = 0.23,
            IsCollapsable = true,
            VisibleDockables = factory.CreateList<IDockable>(
                rightDock,
                new Dock.Model.Mvvm.Controls.ProportionalDockSplitter(),
                bottomRightDock),
            Owner = mainSplit,
            Factory = factory
        };
        bottomRightDock.Owner = rightSplit;
        // Intentionally leave rightDock.Owner pointing to mainSplit (stale Owner bug after SplitToDock)
        rightDock.Owner = mainSplit;

        int rightIdx = mainSplit.VisibleDockables!.IndexOf(existingRightSplit);
        mainSplit.VisibleDockables![rightIdx] = rightSplit;

        static List<IDock> ChildrenOf(IProportionalDock prop)
            => prop.VisibleDockables!
                .Where(d => d is IDock && d is not IProportionalDockSplitter)
                .Cast<IDock>()
                .ToList();

        // 1. Auto-Hide ON -> OFF on Toolface (top-right): must restore at index 0 above Inclinometry with 40%/60%
        factory.PinDockable(toolface);
        Assert.Contains(toolface, root.RightPinnedDockables!);
        Assert.Single(ChildrenOf(rightSplit));

        root.PinnedDock = new Dock.Model.Mvvm.Controls.ToolDock
        {
            Alignment = Alignment.Right,
            VisibleDockables = factory.CreateList<IDockable>(toolface),
            ActiveDockable = toolface,
            Owner = root,
            Factory = factory
        };
        toolface.Owner = root.PinnedDock;

        factory.PinDockable(root.PinnedDock);
        Assert.Empty(root.RightPinnedDockables!);
        Assert.Null(root.PinnedDock);

        List<IDock> rightChildren1 = ChildrenOf(rightSplit);
        Assert.Equal(2, rightChildren1.Count);
        Assert.Contains(toolface, rightChildren1[0].VisibleDockables!);
        Assert.Contains(inclinometry, rightChildren1[1].VisibleDockables!);
        Assert.InRange(rightChildren1[0].Proportion, 0.38, 0.42);
        Assert.InRange(rightChildren1[1].Proportion, 0.58, 0.62);

        // 2. Auto-Hide ON -> OFF on Inclinometry (bottom-right): pins to Right edge and restores at index 1 below Toolface with 40%/60%
        factory.PinDockable(inclinometry);
        Assert.Contains(inclinometry, root.RightPinnedDockables!);
        Assert.Single(ChildrenOf(rightSplit));

        factory.PinDockable(inclinometry);
        Assert.Empty(root.RightPinnedDockables!);

        List<IDock> rightChildren2 = ChildrenOf(rightSplit);
        Assert.Equal(2, rightChildren2.Count);
        Assert.Contains(toolface, rightChildren2[0].VisibleDockables!);
        Assert.Contains(inclinometry, rightChildren2[1].VisibleDockables!);
        Assert.InRange(rightChildren2[0].Proportion, 0.38, 0.42);
        Assert.InRange(rightChildren2[1].Proportion, 0.58, 0.62);

        // 3. Auto-Hide ON BOTH (Toolface then Inclinometry, collapsing RightSplit completely) ->
        //    save JSON, restart in fresh factory, and unpin Toolface then Inclinometry ->
        //    must recreate vertical RightSplit with Toolface TOP (40%) and Inclinometry BOTTOM (60%)!
        factory.PinDockable(toolface);
        factory.PinDockable(inclinometry);
        Assert.Equal(2, root.RightPinnedDockables!.Count);
        Assert.DoesNotContain(mainSplit.VisibleDockables!, d => ReferenceEquals(d, rightSplit));

        DockNodeDto? snapshot = factory.CaptureLayout(root);
        Assert.NotNull(snapshot);

        var factory2 = new ProvodkaDockFactory(vm);
        IRootDock? root2 = factory2.RestoreLayout(snapshot);
        Assert.NotNull(root2);
        factory2.InitLayout(root2!);

        IDockable toolface2 = root2!.RightPinnedDockables!.Single(d => d.Id == "ToolfaceTool");
        IDockable incl2 = root2.RightPinnedDockables!.Single(d => d.Id == "InclinometryTool");

        factory2.PinDockable(toolface2);
        factory2.PinDockable(incl2);
        Assert.Empty(root2.RightPinnedDockables!);

        var mainSplit2 = Assert.IsAssignableFrom<IProportionalDock>(root2.VisibleDockables![0]);
        List<IDock> mainCols2 = ChildrenOf(mainSplit2);
        Assert.Equal(3, mainCols2.Count);
        var restoredRightSplit = Assert.IsAssignableFrom<IProportionalDock>(mainCols2[2]);
        Assert.Equal(Orientation.Vertical, restoredRightSplit.Orientation);
        List<IDock> restoredRightChildren = ChildrenOf(restoredRightSplit);
        Assert.Equal(2, restoredRightChildren.Count);
        Assert.Contains(toolface2, restoredRightChildren[0].VisibleDockables!);
        Assert.Contains(incl2, restoredRightChildren[1].VisibleDockables!);
        Assert.InRange(restoredRightChildren[0].Proportion, 0.38, 0.42);
        Assert.InRange(restoredRightChildren[1].Proportion, 0.58, 0.62);
    }

    [Fact]
    public void CentralDocumentDock_IsNonCollapsable_CannotPin_AndRestoresClosedOrFloatingDocuments()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
            uiDispatcher: a => a(),
            autoStart: false,
            stateFilePath: null);

        var factory = new ProvodkaDockFactory(vm);
        IRootDock root = factory.CreateLayout();
        factory.InitLayout(root);

        var mainSplit = Assert.IsAssignableFrom<IProportionalDock>(root.VisibleDockables![0]);
        var centerDock = mainSplit.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "CenterDock");
        var docDock = centerDock.VisibleDockables!.OfType<IDocumentDock>().Single(d => d.Id == "CenterDocumentDock");

        Assert.False(docDock.IsCollapsable);
        Assert.False(docDock.CanCreateDocument);
        Assert.Equal(6, docDock.VisibleDockables!.Count);

        IDockable surveyDoc = docDock.VisibleDockables!.Single(d => d.Id == "SurveyTableDoc");
        IDockable logDoc = docDock.VisibleDockables!.Single(d => d.Id == "LogChartDoc");
        IDockable witsmlDoc = docDock.VisibleDockables!.Single(d => d.Id == "WitsmlProjectDoc");
        IDockable eventDoc = docDock.VisibleDockables!.Single(d => d.Id == "EventLogDoc");

        Assert.False(surveyDoc.CanPin);
        Assert.False(logDoc.CanPin);
        Assert.False(witsmlDoc.CanPin);
        Assert.False(eventDoc.CanPin);

        // 1. Documents cannot be Auto-Hidden/pinned
        factory.PinDockable(surveyDoc);
        Assert.True(root.LeftPinnedDockables is null || root.LeftPinnedDockables.Count == 0);
        Assert.True(root.RightPinnedDockables is null || root.RightPinnedDockables.Count == 0);
        Assert.True(root.TopPinnedDockables is null || root.TopPinnedDockables.Count == 0);
        Assert.True(root.BottomPinnedDockables is null || root.BottomPinnedDockables.Count == 0);
        Assert.Contains(surveyDoc, docDock.VisibleDockables!);

        // 2. Closing ALL 6 documents keeps CenterDocumentDock intact (non-collapsable IDE skeleton)
        Assert.True(factory.SetPanelOpen("SurveyTableDoc", false));
        Assert.True(factory.SetPanelOpen("TrajectoryDoc", false));
        Assert.True(factory.SetPanelOpen("LogChartDoc", false));
        Assert.True(factory.SetPanelOpen("WitsmlProjectDoc", false));
        Assert.True(factory.SetPanelOpen("EventLogDoc", false));
        Assert.True(factory.SetPanelOpen("CurrentMeasurementsDoc", false));
        Assert.Contains(docDock, centerDock.VisibleDockables!);
        Assert.Empty(docDock.VisibleDockables!);

        // Snapshot while empty -> after restart CenterDocumentDock stays present & empty
        DockNodeDto? emptyDocSnapshot = factory.CaptureLayout(root);
        Assert.NotNull(emptyDocSnapshot);
        var factory2 = new ProvodkaDockFactory(vm);
        IRootDock? restored = factory2.RestoreLayout(emptyDocSnapshot);
        Assert.NotNull(restored);
        factory2.InitLayout(restored!);
        Assert.NotNull(FindDockableById(restored!, "CenterDocumentDock"));
        Assert.False(factory2.IsPanelOpen("SurveyTableDoc"));

        // 3. Reopening documents restores canonical tab order
        Assert.True(factory2.SetPanelOpen("EventLogDoc", true));
        Assert.True(factory2.SetPanelOpen("SurveyTableDoc", true));
        var restoredDocDock = Assert.IsAssignableFrom<IDocumentDock>(FindDockableById(restored!, "CenterDocumentDock"));
        Assert.Equal("SurveyTableDoc", restoredDocDock.VisibleDockables![0].Id);
        Assert.Equal("EventLogDoc", restoredDocDock.VisibleDockables![1].Id);

        // 4. Floating a Document and invoking "Dock" (PinDockable) returns it cleanly to CenterDocumentDock
        IDockable reopenedSurvey = restoredDocDock.VisibleDockables![0];
        factory2.SplitToWindow(restoredDocDock, reopenedSurvey, 200, 160, 620, 440, null);
        Assert.True(factory2.IsFloatingInWindow(reopenedSurvey));
        Assert.NotNull(reopenedSurvey.OriginalOwner);

        factory2.PinDockable(reopenedSurvey);
        Assert.False(factory2.IsFloatingInWindow(reopenedSurvey));
        Assert.Contains(reopenedSurvey, restoredDocDock.VisibleDockables!);
        Assert.Equal("SurveyTableDoc", restoredDocDock.VisibleDockables![0].Id);
    }

    [Fact]
    public void StrictAutoHideZones_OverrideStaleAlignment_AndPreserveOuterColumnAndBottomProportions()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
            uiDispatcher: a => a(),
            autoStart: false,
            stateFilePath: null);

        var factory = new ProvodkaDockFactory(vm);
        IRootDock root = factory.CreateLayout();
        factory.InitLayout(root);

        var mainSplit = Assert.IsAssignableFrom<IProportionalDock>(root.VisibleDockables![0]);
        var centerDock = mainSplit.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "CenterDock");
        var rightSplit = mainSplit.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "RightSplitDock");
        var bottomZone = centerDock.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "BottomZoneSplit");

        double initialRightProp = rightSplit.Proportion;
        double initialBottomProp = bottomZone.Proportion;

        // 1. Right column panel with STALE Alignment.Bottom (e.g., dragged from bottom into Right column):
        //    Auto-Hide MUST strictly pin to RightPinnedDockables, NEVER Bottom, and keep RightSplitDock width unchanged!
        var rightBottomDock = rightSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "RightBottomToolDock");
        rightBottomDock.Alignment = Alignment.Bottom; // stale alignment!
        IDockable inclinometry = Assert.Single(rightBottomDock.VisibleDockables!);

        factory.PinDockable(inclinometry);
        Assert.NotNull(root.RightPinnedDockables);
        Assert.Contains(inclinometry, root.RightPinnedDockables!);
        Assert.True(root.BottomPinnedDockables is null || root.BottomPinnedDockables.Count == 0);
        // RightSplitDock must stay mounted in MainSplitDock (NOT unwrapped!) with exact prior width
        Assert.Contains(rightSplit, mainSplit.VisibleDockables!);
        Assert.Equal(initialRightProp, rightSplit.Proportion, precision: 4);
        var soleRightChild = Assert.Single(rightSplit.VisibleDockables!.OfType<IToolDock>());
        Assert.Equal(1.0, soleRightChild.Proportion, precision: 4);

        // Unpin -> restores exact RightSplitDock slot without changing outer RightSplitDock width
        factory.PinDockable(inclinometry);
        Assert.Empty(root.RightPinnedDockables!);
        Assert.Contains(rightSplit, mainSplit.VisibleDockables!);
        Assert.Equal(initialRightProp, rightSplit.Proportion, precision: 4);
        var restoredRightDocks = rightSplit.VisibleDockables!.OfType<IToolDock>().ToList();
        Assert.Equal(2, restoredRightDocks.Count);
        Assert.Contains(inclinometry, restoredRightDocks[1].VisibleDockables!);

        // 2. Bottom zone panel below CenterDocumentDock with STALE Alignment.Right:
        //    Auto-Hide MUST strictly pin to BottomPinnedDockables, NEVER Right, and keep BottomZoneSplit height unchanged!
        var oscDock = bottomZone.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "OscilloscopeDock");
        oscDock.Alignment = Alignment.Right; // stale alignment!
        IDockable oscDoc = Assert.Single(oscDock.VisibleDockables!);

        factory.PinDockable(oscDoc);
        Assert.NotNull(root.BottomPinnedDockables);
        Assert.Contains(oscDoc, root.BottomPinnedDockables!);
        Assert.True(root.RightPinnedDockables is null || root.RightPinnedDockables.Count == 0);
        Assert.Contains(bottomZone, centerDock.VisibleDockables!);
        Assert.Equal(initialBottomProp, bottomZone.Proportion, precision: 4);

        // Unpin -> returns to BottomZoneSplit[0] with BottomZoneSplit height still unchanged
        factory.PinDockable(oscDoc);
        Assert.Empty(root.BottomPinnedDockables!);
        Assert.Contains(bottomZone, centerDock.VisibleDockables!);
        Assert.Equal(initialBottomProp, bottomZone.Proportion, precision: 4);

        // 3. Left column panel with STALE Alignment.Bottom -> MUST strictly pin to LeftPinnedDockables,
        //    and CenterDock absorbs LeftToolDock's width while RightSplitDock keeps its exact width!
        var leftDock = mainSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "LeftToolDock");
        leftDock.Alignment = Alignment.Bottom; // stale alignment!
        IDockable usoTool = Assert.Single(leftDock.VisibleDockables!);

        factory.PinDockable(usoTool);
        Assert.NotNull(root.LeftPinnedDockables);
        Assert.Contains(usoTool, root.LeftPinnedDockables!);
        Assert.True(root.BottomPinnedDockables is null || root.BottomPinnedDockables.Count == 0);
        Assert.Contains(rightSplit, mainSplit.VisibleDockables!);
        Assert.Equal(initialRightProp, rightSplit.Proportion, precision: 4);
    }

    [Fact]
    public void RightColumn_HidingInclinometryViaPinOrClose_NeverUnwrapsOrWidensToolface()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
            uiDispatcher: a => a(),
            autoStart: false,
            stateFilePath: null);

        var factory = new ProvodkaDockFactory(vm);
        IRootDock root = factory.CreateLayout();
        factory.InitLayout(root);

        var mainSplit = Assert.IsAssignableFrom<IProportionalDock>(root.VisibleDockables![0]);
        var leftDock = mainSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "LeftToolDock");
        var centerDock = mainSplit.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "CenterDock");
        var rightSplit = mainSplit.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "RightSplitDock");
        var docDock = centerDock.VisibleDockables!.OfType<IDocumentDock>().Single(d => d.Id == "CenterDocumentDock");
        var bottomZone = centerDock.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "BottomZoneSplit");
        var oscDock = bottomZone.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "OscilloscopeDock");
        var analyticsSplit = bottomZone.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "AnalyticsSplitDock");
        var specDock = analyticsSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "SpectrumDock");
        var syncDock = analyticsSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "SyncCorrelationDock");
        var rightTopDock = rightSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "RightToolDock");
        var rightBottomDock = rightSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "RightBottomToolDock");

        // Simulate real Avalonia live layout where leaf ToolDocks/DocumentDocks have VisibleBounds
        // (user resized right column to 20% = 260px out of 1300px), while ProportionalDocks themselves have (0,0,0,0).
        leftDock.SetVisibleBounds(0, 0, 260, 800);
        docDock.SetVisibleBounds(260, 0, 780, 440);
        oscDock.SetVisibleBounds(260, 440, 350, 360);
        specDock.SetVisibleBounds(610, 440, 215, 360);
        syncDock.SetVisibleBounds(825, 440, 215, 360);
        rightTopDock.SetVisibleBounds(1040, 0, 260, 440);
        rightBottomDock.SetVisibleBounds(1040, 440, 260, 360);

        IDockable inclinometry = Assert.Single(rightBottomDock.VisibleDockables!);

        // 1. Hide Inclinometry via Auto-Hide Pin -> RightSplitDock stays in MainSplitDock at exact 20% width (NOT 54% or 100%)
        factory.PinDockable(inclinometry);
        Assert.Contains(rightSplit, mainSplit.VisibleDockables!);
        Assert.InRange(leftDock.Proportion, 0.19, 0.21);
        Assert.InRange(centerDock.Proportion, 0.59, 0.61);
        Assert.InRange(rightSplit.Proportion, 0.19, 0.21);
        Assert.Same(rightTopDock, Assert.Single(rightSplit.VisibleDockables!.OfType<IToolDock>()));
        Assert.Equal(1.0, rightTopDock.Proportion, precision: 4);

        // Unpin -> restores RightBottomToolDock below RightToolDock while keeping 20% column width
        factory.PinDockable(inclinometry);
        Assert.Contains(rightSplit, mainSplit.VisibleDockables!);
        Assert.InRange(rightSplit.Proportion, 0.19, 0.21);
        var rightChildrenAfterUnpin = rightSplit.VisibleDockables!.OfType<IToolDock>().ToList();
        Assert.Equal(2, rightChildrenAfterUnpin.Count);
        Assert.Contains(inclinometry, rightChildrenAfterUnpin[1].VisibleDockables!);

        // 2. Hide Inclinometry via Close (X / menu checkbox) -> RightSplitDock still stays in MainSplitDock at 20% width
        Assert.True(factory.SetPanelOpen("InclinometryTool", false));
        Assert.Contains(rightSplit, mainSplit.VisibleDockables!);
        Assert.InRange(rightSplit.Proportion, 0.19, 0.21);
        Assert.Same(rightTopDock, Assert.Single(rightSplit.VisibleDockables!.OfType<IToolDock>()));
        Assert.Equal(1.0, rightTopDock.Proportion, precision: 4);

        // Reopen -> returns below Toolface with column width still 20%
        Assert.True(factory.SetPanelOpen("InclinometryTool", true));
        Assert.Contains(rightSplit, mainSplit.VisibleDockables!);
        Assert.InRange(rightSplit.Proportion, 0.19, 0.21);
        Assert.Equal(2, rightSplit.VisibleDockables!.OfType<IToolDock>().Count());

        // 3. Hide BOTH right panels -> ONLY NOW does RightSplitDock collapse out of MainSplitDock,
        //    and CenterDock absorbs the freed 20% while LeftToolDock stays at 20%!
        Assert.True(factory.SetPanelOpen("InclinometryTool", false));
        Assert.True(factory.SetPanelOpen("ToolfaceTool", false));
        Assert.DoesNotContain(rightSplit, mainSplit.VisibleDockables!);
        Assert.InRange(leftDock.Proportion, 0.19, 0.21);
        Assert.InRange(centerDock.Proportion, 0.79, 0.81);
    }

    [Fact]
    public void CenterPanels_AlwaysPinToBottom_NeverTopOrLeft_AndMigrateLegacyTopPinned()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new FakeDspEngine(),
            usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
            uiDispatcher: a => a(),
            autoStart: false,
            stateFilePath: null);

        var factory = new ProvodkaDockFactory(vm);
        IRootDock root = factory.CreateLayout();
        factory.InitLayout(root);

        var mainSplit = Assert.IsAssignableFrom<IProportionalDock>(root.VisibleDockables![0]);
        var centerDock = mainSplit.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "CenterDock");
        var docDock = centerDock.VisibleDockables!.OfType<IDocumentDock>().Single(d => d.Id == "CenterDocumentDock");
        var bottomZone = centerDock.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "BottomZoneSplit");
        var oscDock = bottomZone.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "OscilloscopeDock");
        var analyticsSplit = bottomZone.VisibleDockables!.OfType<IProportionalDock>().Single(d => d.Id == "AnalyticsSplitDock");
        var specDock = analyticsSplit.VisibleDockables!.OfType<IToolDock>().Single(d => d.Id == "SpectrumDock");

        // 1. Even if a user dragged OscilloscopeDock ABOVE CenterDocumentDock with stale Alignment.Top
        //    AND hid LeftToolDock (making CenterDock index 0 of MainSplitDock), pinning it MUST go to Bottom (NEVER Top/Left)!
        Assert.True(factory.SetPanelOpen("UsoControlTool", false));
        bottomZone.VisibleDockables!.Remove(oscDock);
        oscDock.Alignment = Alignment.Top;
        oscDock.Owner = centerDock;
        centerDock.VisibleDockables!.Insert(0, new Dock.Model.Mvvm.Controls.ProportionalDockSplitter());
        centerDock.VisibleDockables!.Insert(0, oscDock);

        IDockable oscDoc = Assert.Single(oscDock.VisibleDockables!);
        factory.PinDockable(oscDoc);
        Assert.Contains(oscDoc, root.BottomPinnedDockables!);
        Assert.True(root.TopPinnedDockables is null || root.TopPinnedDockables.Count == 0);
        Assert.True(root.LeftPinnedDockables is null || root.LeftPinnedDockables.Count == 0);

        // 2. Even if SpectrumDock is split horizontally to the LEFT of CenterDocumentDock inside CenterDock
        //    with stale Alignment.Left, pinning it MUST go to Bottom (NEVER Left/Top)!
        analyticsSplit.VisibleDockables!.Remove(specDock);
        specDock.Alignment = Alignment.Left;
        var innerHoriz = new Dock.Model.Mvvm.Controls.ProportionalDock
        {
            Id = "InnerCenterHoriz",
            Orientation = Orientation.Horizontal,
            Proportion = 0.50,
            IsCollapsable = true,
            VisibleDockables = factory.CreateList<IDockable>(
                specDock,
                new Dock.Model.Mvvm.Controls.ProportionalDockSplitter(),
                docDock),
            Owner = centerDock,
            Factory = factory
        };
        specDock.Owner = innerHoriz;
        docDock.Owner = innerHoriz;
        int docIdx = centerDock.VisibleDockables!.IndexOf(docDock);
        centerDock.VisibleDockables![docIdx] = innerHoriz;

        IDockable specDoc = Assert.Single(specDock.VisibleDockables!);
        factory.PinDockable(specDoc);
        Assert.Contains(specDoc, root.BottomPinnedDockables!);
        Assert.True(root.TopPinnedDockables is null || root.TopPinnedDockables.Count == 0);
        Assert.True(root.LeftPinnedDockables is null || root.LeftPinnedDockables.Count == 0);

        // 3. Legacy JSON containing TopPinnedIds must migrate cleanly into BottomPinnedDockables on RestoreLayout
        DockNodeDto? snapshot = factory.CaptureLayout(root);
        Assert.NotNull(snapshot);
        snapshot!.TopPinnedIds = ["OscilloscopeDoc"];
        snapshot.BottomPinnedIds = snapshot.BottomPinnedIds?.Where(id => id != "OscilloscopeDoc").ToList();

        var factory2 = new ProvodkaDockFactory(vm);
        IRootDock? root2 = factory2.RestoreLayout(snapshot);
        Assert.NotNull(root2);
        factory2.InitLayout(root2!);
        Assert.Contains(root2!.BottomPinnedDockables!, d => d.Id == "OscilloscopeDoc");
        Assert.True(root2.TopPinnedDockables is null || root2.TopPinnedDockables.Count == 0);
    }

    [Fact]
    public void LayoutPresets_SwitchPersistCustomizationsPerPreset_AndResetCleanly()
    {
        string statePath = Path.Combine(Path.GetTempPath(), $"provodka_presets_test_{Guid.NewGuid():N}.json");
        try
        {
            using (var vm1 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                uiDispatcher: a => a(),
                autoStart: false,
                stateFilePath: statePath))
            {
                // Default preset is Drilling («Бурение»)
                Assert.Equal(WorkspaceLayoutPreset.Drilling, vm1.ActiveLayoutPreset);
                Assert.True(vm1.IsDrillingPresetSelected);
                Assert.True(vm1.IsVectorsPanelOpen);

                // Customize Drilling by closing VectorsTool
                vm1.IsVectorsPanelOpen = false;
                Assert.False(vm1.IsVectorsPanelOpen);

                // Switch to Static («Статика»)
                vm1.IsStaticPresetSelected = true;
                Assert.Equal(WorkspaceLayoutPreset.Static, vm1.ActiveLayoutPreset);
                Assert.True(vm1.IsStaticPresetSelected);
                Assert.True(vm1.IsVectorsPanelOpen);
                Assert.Contains(vm1.Layout!.LeftPinnedDockables!, d => d.Id == "UsoControlTool");
                Assert.Contains(vm1.Layout!.BottomPinnedDockables!, d => d.Id == "OscilloscopeDoc");

                // Customize Static by closing LogChartDoc
                vm1.IsLogChartPanelOpen = false;
                Assert.False(vm1.IsLogChartPanelOpen);

                // Switch to UsoDiagnostics («Диагностика УСО»)
                vm1.IsUsoDiagnosticsPresetSelected = true;
                Assert.Equal(WorkspaceLayoutPreset.UsoDiagnostics, vm1.ActiveLayoutPreset);
                Assert.True(vm1.IsUsoDiagnosticsPresetSelected);
                Assert.True(vm1.IsLogChartPanelOpen);
                var diagDocDock = Assert.IsAssignableFrom<IDocumentDock>(FindDockableById(vm1.Layout!, "CenterDocumentDock"));
                Assert.Equal("EventLogDoc", diagDocDock.ActiveDockable?.Id);

                vm1.SaveWorkspaceStateOnClosing();
            }

            // Reopen fresh MainWindowViewModel -> active preset & per-preset customizations persist across restart!
            using var vm2 = new MainWindowViewModel(
                engineFactory: _ => new FakeDspEngine(),
                usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
                uiDispatcher: a => a(),
                autoStart: false,
                stateFilePath: statePath);

            Assert.Equal(WorkspaceLayoutPreset.UsoDiagnostics, vm2.ActiveLayoutPreset);
            Assert.True(vm2.IsUsoDiagnosticsPresetSelected);

            // Explicitly selecting the named template restores its previously closed member.
            vm2.SetLayoutPreset(WorkspaceLayoutPreset.Drilling);
            Assert.True(vm2.IsVectorsPanelOpen);

            // The same rule applies to a closed document tab from a different template.
            vm2.SetLayoutPreset(WorkspaceLayoutPreset.Static);
            Assert.True(vm2.IsLogChartPanelOpen);

            // Reset current preset (Static) -> restores factory Static layout with LogChartDoc open
            vm2.ResetCurrentPresetCommand.Execute(null);
            Assert.Equal(WorkspaceLayoutPreset.Static, vm2.ActiveLayoutPreset);
            Assert.True(vm2.IsLogChartPanelOpen);
            Assert.Contains(vm2.Layout!.LeftPinnedDockables!, d => d.Id == "UsoControlTool");
        }
        finally
        {
            if (File.Exists(statePath))
                File.Delete(statePath);
        }
    }

    [Fact]
    public void LayoutPresets_ExplicitSameTemplateRecoversFloatingPinnedAndTabs_StartupDoesNot()
    {
        string path = Path.Combine(Path.GetTempPath(), $"provodka_named_{Guid.NewGuid():N}.json");
        MainWindowViewModel Open() => new(engineFactory: _ => new FakeDspEngine(),
            usoScanner: () => new UsoProbeResult(string.Empty, false, 0, DspStatusCode.NotFound),
            uiDispatcher: a => a(), autoStart: false, stateFilePath: path);
        try
        {
            string?[] tabs;
            using (var vm = Open())
            {
                vm.SelectLayoutPresetCommand.Execute("Geomash");
                Assert.False(vm.IsToolfacePanelOpen);
                Assert.False(vm.IsSurveyTablePanelOpen);
                var root = vm.Layout!;
                var factory = Assert.IsType<ProvodkaDockFactory>(root.Factory);
                var docs = Assert.IsAssignableFrom<IDocumentDock>(FindDockableById(root, "CenterDocumentDock"));
                tabs = docs.VisibleDockables!.Select(d => d.Id).ToArray();
                var vectors = FindDockableById(root, "VectorsTool")!;
                factory.FloatDockable(vectors);
                var win = Assert.Single(root.Windows!);
                win.X = 321; win.Y = 184; win.Width = 510; win.Height = 340;
                // Close through Dock and the VM toggles, without first explicitly saving any plan.
                factory.CloseDockable(vectors);
                vm.IsLogChartPanelOpen = false;
                vm.IsUsoControlPanelOpen = false;
                vm.SaveWorkspaceStateOnClosing();
            }
            using var reopened = Open();
            Assert.False(reopened.IsVectorsPanelOpen);
            Assert.False(reopened.IsLogChartPanelOpen);
            Assert.False(reopened.IsUsoControlPanelOpen);
            int presentations = 0;
            reopened.FloatingWindowsPresentationRequested += (_, _) => presentations++;
            for (int i = 1; i <= 2; i++)
            {
                reopened.SelectLayoutPresetCommand.Execute("Geomash");
                Assert.Equal(i, presentations);
                var root = reopened.Layout!;
                var win = Assert.Single(root.Windows!);
                Assert.NotNull(FindDockableById(win.Layout!, "VectorsTool"));
                Assert.Null(FindDockableById(root, "VectorsTool"));
                Assert.Equal((321d, 184d, 510d, 340d), (win.X, win.Y, win.Width, win.Height));
                Assert.Contains(root.LeftPinnedDockables!, p => p.Id == "UsoControlTool");
                var docs = Assert.IsAssignableFrom<IDocumentDock>(FindDockableById(root, "CenterDocumentDock"));
                Assert.Equal(tabs, docs.VisibleDockables!.Select(d => d.Id).ToArray());
                Assert.Equal("LogChartDoc", docs.ActiveDockable?.Id);
                Assert.False(reopened.IsToolfacePanelOpen);
                Assert.False(reopened.IsSurveyTablePanelOpen);
            }
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    private static IDockable? FindDockableById(IDockable root, string id)
    {
        if (string.Equals(root.Id, id, StringComparison.Ordinal))
            return root;
        if (root is IDock dock && dock.VisibleDockables is not null)
        {
            foreach (IDockable child in dock.VisibleDockables)
            {
                IDockable? hit = FindDockableById(child, id);
                if (hit is not null)
                    return hit;
            }
        }
        return null;
    }
}
