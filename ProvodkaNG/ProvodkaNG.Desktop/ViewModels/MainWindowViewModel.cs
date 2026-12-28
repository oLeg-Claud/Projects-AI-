using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Controls;
using ProvodkaNG.Core;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Desktop.Docking;
using ProvodkaNG.Desktop.Services;

namespace ProvodkaNG.Desktop.ViewModels;

public sealed record FormatOption(DspFrameFormat Format, string DisplayName);
public sealed record RateModeOption(bool Adaptive, int DrCode, int Decimation, string DisplayName);
public sealed record AdcFilterOption(int FilterCode, string DisplayName);
public sealed record McuLpfOption(int ModeCode, string DisplayName);
public sealed record InputMuxOption(int MuxCode, string DisplayName);

public sealed partial class GainOption : ObservableObject
{
    public int GainIndex { get; }

    [ObservableProperty] private string _displayName;

    public GainOption(int gainIndex, string displayName)
    {
        GainIndex = gainIndex;
        _displayName = displayName;
    }
}

public sealed record VectorCellViewModel(
    int Index,
    byte Code5Bit,
    int ReliabilityPct,
    bool IsReliable)
{
    private static readonly IBrush ReliableBrush = new SolidColorBrush(Color.Parse("#10B981"));
    private static readonly IBrush UnreliableBrush = new SolidColorBrush(Color.Parse("#EF4444"));

    public string CodeHex => Code5Bit.ToString("X2", CultureInfo.InvariantCulture);
    public IBrush StatusBrush => IsReliable ? ReliableBrush : UnreliableBrush;
}

public sealed record EventLogEntry(string Timestamp, string Category, string Message);

/// <summary>
/// Primary MVVM ViewModel for ПРОВОДКА NG Desktop Shell (Stage 2).
/// - Exclusively targets legacy USO32 (uco32: 57600 8N1, 6-byte packets, gain 0x90..0x95, freq 0..5, corr 0x71/0x72).
/// - Fully automatic lifecycle (NO manual Start button): auto-discovers USO32 on all COM/ttyUSB ports,
///   auto-starts acquisition, and automatically re-initializes on cable disconnect or stream stall.
/// - Drives Oscilloscope, FFT Spectrum, RM(1,4) Correlation, and Zero-Latency Toolface windows inside Avalonia Dock Manager.
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private const int DefaultSignalWindowLength = 1024;
    private const int MaxSignalWindowLength = 4096;
    private const int MaxSyncHistory = 40;
    private const int MaxEventLogEntries = 300;
    private const int StreamWatchdogTimeoutMs = 3000;

    private readonly Action<Action> _dispatchToUi;
    private readonly Func<DspSettings, IDspEngineClient> _engineFactory;
    private readonly Func<UsoProbeResult> _usoScanner;
    private readonly Func<double> _clockSeconds;
    private readonly object _signalLock = new();
    private double[] _rawRing = new double[DefaultSignalWindowLength];
    private double[] _firRing = new double[DefaultSignalWindowLength];
    private readonly double[] _specRawRing = new double[SpectrumSettingsHelper.MaxFftSize];
    private readonly double[] _specFirRing = new double[SpectrumSettingsHelper.MaxFftSize];
    private readonly List<SpectrogramSlice> _spectrogramSlices = new(SpectrumSettingsHelper.DefaultHistoryRows);
    private double[]? _specPeakHoldBuf;
    private double _specPeakHoldSampleRateHz;
    private readonly CancellationTokenSource _supervisorCts = new();
    private readonly SemaphoreSlim _wakeupSignal = new(0, 1);
    private readonly ProvodkaDockFactory _dockFactory;
    private readonly Dictionary<string, DockLayoutPresetDto> _savedPresetLayouts = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? _stateFilePath;
    private string? _lastLoggedBanner;

    private int _ringHead;
    private int _ringFilled;
    private int _specRingHead;
    private int _specRingFilled;
    private bool _signalDirty;
    private bool _specDirty;
    private bool _specNewSamplesArrived;
    private bool _latestOverflow;
    private long _totalSamples;
    private long _lastSampleTickMs;
    private int _lastSpLockCount;
    private bool _isLoadingState;
    private bool _systemIsDark;
    private volatile bool _forceReinitRequested;
    private volatile bool _isUsoNotFoundIdle;
    private string? _lastUsoNotFoundDetails;

    private IDspEngineClient? _engine;
    private Task? _supervisorTask;
    private DispatcherTimer? _uiPlotTimer;
    private bool _suppressSaveDuringShutdown;
    private bool _disposed;

    public event EventHandler<AppThemeMode>? ThemeModeChanged;
    public event EventHandler<DockVisualTheme>? DockThemeChanged;
    public event EventHandler? FloatingWindowsPresentationRequested;

    public Func<WindowPlacementDto?>? CaptureWindowPlacement { get; set; }
    public Action? RequestExit { get; set; }
    public WindowPlacementDto? SavedWindowPlacement { get; private set; }

    public IReadOnlyList<FormatOption> FormatOptions { get; } =
    [
        new(DspFrameFormat.StdGk, "№1 — ЗТС + ГК (39 вект.)"),
        new(DspFrameFormat.NdmGkRetr, "№2 — ГК + НДМ + Ретр. (104 вект.)"),
        new(DspFrameFormat.GkRetr, "№11 — ЗТС + ГК + Ретр. (43 вект.)"),
        new(DspFrameFormat.Std, "№12 — ЗТС короткий (33 вект.)"),
        new(DspFrameFormat.StdRetr, "№13 — ЗТС + Ретр. (37 вект.)"),
        new(DspFrameFormat.Geomash, "№30 — Геомаш 128 бит (33 слота)"),
        new(DspFrameFormat.GeomashRetr, "№31 — Геомаш 128 бит + Ретр. (35 слотов)"),
        new(DspFrameFormat.Geomash256, "№28 — Геомаш 256 бит (59 слотов)"),
        new(DspFrameFormat.Geomash256Retr, "№29 — Геомаш 256 бит + Ретр. (63 слота)")
    ];

    public IReadOnlyList<double> CarrierFrequencies { get; } = [16.0, 10.0, 7.0, 5.0, 3.6, 2.5, 1.8];
    public IReadOnlyList<int> GainIndices { get; } = [0, 1, 2, 3, 4, 5];
    public IReadOnlyList<int> Codebooks { get; } = [0, 1];

    public IReadOnlyList<GainOption> GainOptions { get; }

    public IReadOnlyList<RateModeOption> RateModeOptions { get; } =
    [
        new(true, 0x08, 0, "Авто (рабочий профиль)")
    ];

    private static readonly IReadOnlyList<AdcFilterOption> Ads1262FilterOptions =
    [
        new(3, "Sinc4 (рек.)"),
        new(2, "Sinc3"),
        new(1, "Sinc2"),
        new(0, "Sinc1")
    ];

    private static readonly IReadOnlyList<AdcFilterOption> Ads1282FilterOptions =
    [
        new(3, "Sinc+FIR лин. фаза (рек.)"),
        new(2, "Sinc+FIR мин. фаза"),
        new(1, "Sinc+FIR+ФВЧ (АЦП)"),
        new(0, "Sinc (мин. задержка)")
    ];

    [ObservableProperty] private IReadOnlyList<AdcFilterOption> _adcFilterOptions = Ads1262FilterOptions;

    public IReadOnlyList<McuLpfOption> McuLpfOptions { get; } =
    [
        new(0, "Фильтрация на ПК (авто)")
    ];

    private static readonly IReadOnlyList<InputMuxOption> Ads1262InputMuxOptions =
    [
        new(0x89, "Сейсмодатчик"),
        new(0xFF, "Замыкание входа (шум)"),
        new(0xBB, "Датчик темп. АЦП"),
        new(0xCC, "Контроль питания")
    ];

    private static readonly IReadOnlyList<InputMuxOption> Ads1282InputMuxOptions =
    [
        new(0x89, "Сейсмодатчик"),
        new(0xFF, "Замыкание входа (шум)")
    ];

    [ObservableProperty] private IReadOnlyList<InputMuxOption> _inputMuxOptions = Ads1262InputMuxOptions;

    private bool _suppressLiveV2Apply;

    public ObservableCollection<VectorCellViewModel> DecodedVectors { get; } = [];
    public ObservableCollection<EventLogEntry> EventLogEntries { get; } = [];

    // --- Avalonia Dock Manager Layout & Presets ---
    [ObservableProperty] private IRootDock? _layout;
    [ObservableProperty] private WorkspaceLayoutPreset _activeLayoutPreset = WorkspaceLayoutPreset.Drilling;

    public string ActiveLayoutPresetDisplayName => WorkspaceLayoutPresetHelper.GetDisplayName(ActiveLayoutPreset);

    public bool IsDrillingPresetSelected
    {
        get => ActiveLayoutPreset == WorkspaceLayoutPreset.Drilling;
        set
        {
            if (value && ActiveLayoutPreset != WorkspaceLayoutPreset.Drilling)
                SetLayoutPreset(WorkspaceLayoutPreset.Drilling);
        }
    }

    public bool IsStaticPresetSelected
    {
        get => ActiveLayoutPreset == WorkspaceLayoutPreset.Static;
        set
        {
            if (value && ActiveLayoutPreset != WorkspaceLayoutPreset.Static)
                SetLayoutPreset(WorkspaceLayoutPreset.Static);
        }
    }

    public bool IsGeomashPresetSelected
    {
        get => ActiveLayoutPreset == WorkspaceLayoutPreset.Geomash;
        set
        {
            if (value && ActiveLayoutPreset != WorkspaceLayoutPreset.Geomash)
                SetLayoutPreset(WorkspaceLayoutPreset.Geomash);
        }
    }

    public bool IsUsoDiagnosticsPresetSelected
    {
        get => ActiveLayoutPreset == WorkspaceLayoutPreset.UsoDiagnostics;
        set
        {
            if (value && ActiveLayoutPreset != WorkspaceLayoutPreset.UsoDiagnostics)
                SetLayoutPreset(WorkspaceLayoutPreset.UsoDiagnostics);
        }
    }

    // --- Theme & Auto-USO32 Status ---
    [ObservableProperty] private AppThemeMode _themeMode = AppThemeMode.NightShift;
    [ObservableProperty] private DockVisualTheme _dockTheme = DockVisualTheme.Fluent;
    [ObservableProperty] private bool _isDarkTheme = true;
    [ObservableProperty] private string _themeButtonText = "Ночная вахта";

    public bool IsFluentDockThemeSelected
    {
        get => DockTheme == DockVisualTheme.Fluent;
        set
        {
            if (value && DockTheme != DockVisualTheme.Fluent)
                SetDockTheme(DockVisualTheme.Fluent);
        }
    }

    public bool IsSimpleDockThemeSelected
    {
        get => DockTheme == DockVisualTheme.Simple;
        set
        {
            if (value && DockTheme != DockVisualTheme.Simple)
                SetDockTheme(DockVisualTheme.Simple);
        }
    }

    public bool IsBrowserDockThemeSelected
    {
        get => DockTheme == DockVisualTheme.Browser;
        set
        {
            if (value && DockTheme != DockVisualTheme.Browser)
                SetDockTheme(DockVisualTheme.Browser);
        }
    }

    public bool IsNightThemeSelected
    {
        get => ThemeMode == AppThemeMode.NightShift;
        set
        {
            if (value && ThemeMode != AppThemeMode.NightShift)
                SetThemeMode(AppThemeMode.NightShift);
        }
    }

    public bool IsDayThemeSelected
    {
        get => ThemeMode == AppThemeMode.DayShift;
        set
        {
            if (value && ThemeMode != AppThemeMode.DayShift)
                SetThemeMode(AppThemeMode.DayShift);
        }
    }

    public bool IsSystemThemeSelected
    {
        get => ThemeMode == AppThemeMode.System;
        set
        {
            if (value && ThemeMode != AppThemeMode.System)
                SetThemeMode(AppThemeMode.System);
        }
    }

    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private string _detectedUsoLabel = "Поиск УСО32...";
    [ObservableProperty] private string _detectedPort = string.Empty;
    [ObservableProperty] private int _detectedUsoId;
    [ObservableProperty] private int _reinitCount;
    [ObservableProperty] private string _statusBanner = "Автопоиск УСО32...";
    [ObservableProperty] private string _simdIsa = "—";
    [ObservableProperty] private bool _isUsoV2Active;
    [ObservableProperty] private string _activeProtocolLabel = "Автоопределение";
    [ObservableProperty] private double _activeSampleRateHz = 250.0;
    [ObservableProperty] private string _usoDiagSummary = "Пакеты: 0 • Ошибки: 0 • Пропуски: 0";

    // --- USO32 & DSP Configuration (Dual-Mode V2 + Legacy uco32 fallback) ---
    [ObservableProperty] private FormatOption _selectedFormat;
    [ObservableProperty] private RateModeOption _selectedRateMode;
    [ObservableProperty] private AdcFilterOption _selectedAdcFilter;
    [ObservableProperty] private McuLpfOption _selectedMcuLpfMode;
    [ObservableProperty] private InputMuxOption _selectedInputMux;
    [ObservableProperty] private GainOption _selectedGainOption;
    [ObservableProperty] private bool _chopEnabled;
    [ObservableProperty] private int _gainIndex = 0;
    [ObservableProperty] private int _effectiveGainIndex = 0;
    [ObservableProperty] private double _carrierFreqHz = 5.0;

    [ObservableProperty] private bool _correctorEnabled = true;
    [ObservableProperty] private int _ncod = 0;
    private readonly object _spModeLock = new();
    private bool _frameMaxSearch;
    public bool FrameMaxSearch => _frameMaxSearch;
    public bool AutomaticSpSearch => !_frameMaxSearch;

    [RelayCommand]
    private void SelectSpSearch(string mode)
    {
        bool enabled = mode == "FrameMax";
        lock (_spModeLock)
        {
            if (enabled == _frameMaxSearch) return;
            DspStatusCode status;
            try
            {
                status = _engine?.SetFrameMaxMode(enabled) ?? DspStatusCode.Ok;
            }
            catch (ObjectDisposedException)
            {
                // A reconnect has retired this engine. Its successor reads the saved mode.
                status = DspStatusCode.Ok;
            }
            if (status != DspStatusCode.Ok)
            {
                StatusBanner = $"Не удалось переключить режим поиска СП ({status}).";
                OnPropertyChanged(nameof(FrameMaxSearch));
                OnPropertyChanged(nameof(AutomaticSpSearch));
                return;
            }
            _frameMaxSearch = enabled;
        }
        OnPropertyChanged(nameof(FrameMaxSearch));
        OnPropertyChanged(nameof(AutomaticSpSearch));
        LockedProfile = null;
        ApplySpSearchStatus(null);
        SaveSettingsIfReady();
    }

    [ObservableProperty] private int _dcpThreshold = 55;
    [ObservableProperty] private bool _enableStepTrack = true;

    // --- Zero-Latency Toolface (OTK) State ---
    [ObservableProperty] private double _toolfaceAngleDeg;
    [ObservableProperty] private bool _isToolfaceAngleValid;
    [ObservableProperty] private int _toolfaceReliabilityPct;
    [ObservableProperty] private double _toolfaceLatencyMs;
    [ObservableProperty] private double? _toolfaceElapsedSec;
    [ObservableProperty] private string _toolfaceElapsedText = "—";
    [ObservableProperty] private DspToolfaceChannel _toolfaceChannel = DspToolfaceChannel.Gravity;
    [ObservableProperty] private IReadOnlyList<ToolfaceHistoryPoint> _toolfaceHistory = Array.Empty<ToolfaceHistoryPoint>();
    [ObservableProperty] private IReadOnlyList<double> _toolfaceHistoryFreshness = Array.Empty<double>();
    [ObservableProperty] private int _toolfaceUpdatesCount;
    [ObservableProperty] private ToolfaceChannelFilter _toolfaceChannelFilter = ToolfaceChannelFilter.Auto;
    [ObservableProperty] private ToolfaceAngleFormat _toolfaceAngleFormat = ToolfaceAngleFormat.Range0To360;
    [ObservableProperty] private int _toolfaceHistoryLength = ToolfaceSettingsHelper.DefaultHistoryLength;
    [ObservableProperty] private bool _toolfaceHistoryMatchChannel;
    // A distinct binding also acts as a generation token across run changes/reopen.
    private sealed record ToolfaceRunContext(object? Run, double Offset);
    private ToolfaceRunContext _toolfaceRun = new(null, 0.0);
    public double ToolfaceOffsetDeg => Volatile.Read(ref _toolfaceRun).Offset;
    public string RunToolfaceCaption => Volatile.Read(ref _toolfaceRun).Run is null
        ? "Без рейса · показания без сдвига метки"
        : $"Сдвиг метки по рейсу: {ToolfaceOffsetDeg:G}°";
    public string ActiveToolfaceText => IsToolfaceAngleValid ? ToolfaceText(ToolfaceAngleDeg) : "—";
    partial void OnToolfaceAngleDegChanged(double value) => OnPropertyChanged(nameof(ActiveToolfaceText));
    partial void OnIsToolfaceAngleValidChanged(bool value) => OnPropertyChanged(nameof(ActiveToolfaceText));
    private double _frameRawGravity = double.NaN, _frameRawMagnetic = double.NaN, _frameRawStatic = double.NaN;
    [ObservableProperty] private string _gravityToolfaceText = "—";
    [ObservableProperty] private string _magneticToolfaceText = "—";
    [ObservableProperty] private string _staticToolfaceText = "—";

    private void BindToolfaceRun(object? run, double offset)
    {
        if (run is not null && ReferenceEquals(Volatile.Read(ref _toolfaceRun).Run, run)) return;
        Volatile.Write(ref _toolfaceRun, new ToolfaceRunContext(run, offset));
        ResetCurrentMeasurementSession();
        _lastCompletedFrame = null;
        ClearTelemetryReliabilityState();
        OnPropertyChanged(nameof(ToolfaceOffsetDeg));
        OnPropertyChanged(nameof(RunToolfaceCaption));
    }

    private static string ToolfaceText(double corrected) =>
        double.IsFinite(corrected) ? $"{ToolfaceCorrection.Rounded(corrected, 1):F1}°" : "—";

    private void ObserveToolface(DspToolfaceChannel channel, double raw, double corrected)
    {
        switch (channel)
        {
            case DspToolfaceChannel.Gravity:
                _frameRawGravity = raw; GravityToolfaceText = ToolfaceText(corrected); break;
            case DspToolfaceChannel.Magnetic:
                _frameRawMagnetic = raw; MagneticToolfaceText = ToolfaceText(corrected); break;
            case DspToolfaceChannel.Static:
                _frameRawStatic = raw; StaticToolfaceText = ToolfaceText(corrected); break;
        }
    }

    [ObservableProperty] private bool _toolfaceTargetEnabled;
    [ObservableProperty] private double _toolfaceTargetDeg;
    [ObservableProperty] private double _toolfaceToleranceDeg = ToolfaceSettingsHelper.DefaultToleranceDeg;
    [ObservableProperty] private bool _toolfaceShowCrosshairs = true;
    [ObservableProperty] private bool _toolfaceShowMetrics = true;
    [ObservableProperty] private bool _toolfaceIgnoreLowRel;
    [ObservableProperty] private bool _toolfaceIsFrozen;
    private bool _hadValidToolfaceInCurrentFrame;
    private readonly Dictionary<DspToolfaceChannel, ToolfaceReading> _lastValidToolfaceByChannel = new();
    private ToolfaceReading? _lastValidToolfaceAny;
    private readonly List<ToolfaceTrailEntry> _toolfaceTrail = [];
    private double? _lastToolfaceReceivedClockSec;
    private double? _lastToolfaceAgingClockSec;
    private double _measuredToolfaceCadenceSec;
    private int _hasToolfaceClockWork;

    private sealed class ToolfaceTrailEntry
    {
        public required double AngleDeg { get; init; }
        public required DspToolfaceChannel Channel { get; init; }
        public double AgeSlots { get; set; }
    }

    // --- Oscilloscope, Spectrum & Correlation State ---
    [ObservableProperty] private double[]? _oscRawSamples;
    [ObservableProperty] private double[]? _oscFilteredSamples;
    [ObservableProperty] private bool _adcOverflowFlag;
    [ObservableProperty] private long _totalSamplesReceived;
    [ObservableProperty] private OscilloscopeSweepMode _oscSweepMode = OscilloscopeSweepMode.Cyclic;
    [ObservableProperty] private OscilloscopeDisplayUnit _oscDisplayUnit = OscilloscopeDisplayUnit.Volts;
    [ObservableProperty] private OscilloscopeCoupling _oscCoupling = OscilloscopeCoupling.Ac;
    [ObservableProperty] private bool _oscShowRaw = true;
    [ObservableProperty] private bool _oscShowFiltered = true;
    [ObservableProperty] private bool _oscShowGrid = true;
    [ObservableProperty] private bool _oscDivideByPga = true;
    [ObservableProperty] private bool _oscIsFrozen;
    [ObservableProperty] private int _oscWindowLength = DefaultSignalWindowLength;
    [ObservableProperty] private double _oscManualRangeVolts;
    [ObservableProperty] private double _oscFullScaleVolts = OscilloscopeVoltageFormatter.AdcReferenceVolts;
    [ObservableProperty] private bool _isAds1282Active;

    public string AdcPathExpanderHeader => IsAds1282Active
        ? "Диагностика АЦП ADS1282"
        : "Диагностика АЦП ADS1262";

    public string AdcFilterLabel => IsAds1282Active
        ? "Цифровой фильтр ADS1282"
        : "Цифровой фильтр ADS1262";
    [ObservableProperty] private int _oscSweepWriteIndex;
    [ObservableProperty] private int _oscSweepFilledCount;

    public bool IsOscCyclicMode
    {
        get => OscSweepMode == OscilloscopeSweepMode.Cyclic;
        set { if (value) SetOscSweepMode(OscilloscopeSweepMode.Cyclic); }
    }

    public bool IsOscScrollMode
    {
        get => OscSweepMode == OscilloscopeSweepMode.Scroll;
        set { if (value) SetOscSweepMode(OscilloscopeSweepMode.Scroll); }
    }

    public bool IsOscVoltsUnit
    {
        get => OscDisplayUnit == OscilloscopeDisplayUnit.Volts;
        set { if (value) SetOscDisplayUnit(OscilloscopeDisplayUnit.Volts); }
    }

    public bool IsOscCountsUnit
    {
        get => OscDisplayUnit == OscilloscopeDisplayUnit.AdcCounts;
        set { if (value) SetOscDisplayUnit(OscilloscopeDisplayUnit.AdcCounts); }
    }

    public bool IsOscAcCoupling
    {
        get => OscCoupling == OscilloscopeCoupling.Ac;
        set { if (value) SetOscCoupling(OscilloscopeCoupling.Ac); }
    }

    public bool IsOscDcCoupling
    {
        get => OscCoupling == OscilloscopeCoupling.Dc;
        set { if (value) SetOscCoupling(OscilloscopeCoupling.Dc); }
    }

    public bool IsOscAutoScale
    {
        get => OscManualRangeVolts <= 0.0;
        set { if (value) SetOscManualRangeVolts(0.0); }
    }

    public bool IsOscWindow512
    {
        get => OscWindowLength == 512;
        set { if (value) SetOscWindowLength(512); }
    }

    public bool IsOscWindow1024
    {
        get => OscWindowLength == 1024;
        set { if (value) SetOscWindowLength(1024); }
    }

    public bool IsOscWindow2048
    {
        get => OscWindowLength == 2048;
        set { if (value) SetOscWindowLength(2048); }
    }

    public bool IsOscWindow4096
    {
        get => OscWindowLength == 4096;
        set { if (value) SetOscWindowLength(4096); }
    }

    [ObservableProperty] private SpectrumSnapshot? _latestSpectrum;
    [ObservableProperty] private IReadOnlyList<SpectrogramSlice> _spectrogramHistory = Array.Empty<SpectrogramSlice>();
    [ObservableProperty] private double[]? _spectrumPeakHoldDb;
    [ObservableProperty] private SpectrumDisplayMode _specDisplayMode = SpectrumDisplayMode.Spectrum;
    [ObservableProperty] private SpectrumSignalSource _specSignalSource = SpectrumSignalSource.Filtered;
    [ObservableProperty] private SpectrogramPalette _specPalette = SpectrogramPalette.Inferno;
    [ObservableProperty] private int _specFftSize = SpectrumSettingsHelper.DefaultFftSize;
    [ObservableProperty] private double _specMaxFreqHz = SpectrumSettingsHelper.DefaultMaxFreqHz;
    [ObservableProperty] private double _specFloorDb = SpectrumSettingsHelper.DefaultFloorDb;
    [ObservableProperty] private int _specHistoryRows = SpectrumSettingsHelper.DefaultHistoryRows;
    [ObservableProperty] private bool _specShowGrid = true;
    [ObservableProperty] private bool _specPeakHold;
    [ObservableProperty] private bool _specIsFrozen;

    public bool IsSpecModeSpectrum
    {
        get => SpecDisplayMode == SpectrumDisplayMode.Spectrum;
        set { if (value) SetSpecDisplayMode(SpectrumDisplayMode.Spectrum); }
    }

    public bool IsSpecModeSpectrogram
    {
        get => SpecDisplayMode == SpectrumDisplayMode.Spectrogram;
        set { if (value) SetSpecDisplayMode(SpectrumDisplayMode.Spectrogram); }
    }

    public bool IsSpecModeCombined
    {
        get => SpecDisplayMode == SpectrumDisplayMode.Combined;
        set { if (value) SetSpecDisplayMode(SpectrumDisplayMode.Combined); }
    }

    public bool IsSpecSourceFiltered
    {
        get => SpecSignalSource == SpectrumSignalSource.Filtered;
        set { if (value) SetSpecSignalSource(SpectrumSignalSource.Filtered); }
    }

    public bool IsSpecSourceRaw
    {
        get => SpecSignalSource == SpectrumSignalSource.Raw;
        set { if (value) SetSpecSignalSource(SpectrumSignalSource.Raw); }
    }

    public bool IsSpecPaletteInferno
    {
        get => SpecPalette == SpectrogramPalette.Inferno;
        set { if (value) SetSpecPalette(SpectrogramPalette.Inferno); }
    }

    public bool IsSpecPaletteViridis
    {
        get => SpecPalette == SpectrogramPalette.Viridis;
        set { if (value) SetSpecPalette(SpectrogramPalette.Viridis); }
    }

    public bool IsSpecPaletteTurbo
    {
        get => SpecPalette == SpectrogramPalette.Turbo;
        set { if (value) SetSpecPalette(SpectrogramPalette.Turbo); }
    }

    public bool IsSpecPaletteGrayscale
    {
        get => SpecPalette == SpectrogramPalette.Grayscale;
        set { if (value) SetSpecPalette(SpectrogramPalette.Grayscale); }
    }

    public bool IsSpecFft256
    {
        get => SpecFftSize == 256;
        set { if (value) SetSpecFftSize(256); }
    }

    public bool IsSpecFft512
    {
        get => SpecFftSize == 512;
        set { if (value) SetSpecFftSize(512); }
    }

    public bool IsSpecFft1024
    {
        get => SpecFftSize == 1024;
        set { if (value) SetSpecFftSize(1024); }
    }

    public bool IsSpecFft2048
    {
        get => SpecFftSize == 2048;
        set { if (value) SetSpecFftSize(2048); }
    }

    public bool IsSpecMaxFreq25
    {
        get => Math.Abs(SpecMaxFreqHz - 25.0) < 0.1;
        set { if (value) SetSpecMaxFreqHz(25.0); }
    }

    public bool IsSpecMaxFreq65
    {
        get => Math.Abs(SpecMaxFreqHz - 65.0) < 0.1;
        set { if (value) SetSpecMaxFreqHz(65.0); }
    }

    public bool IsSpecMaxFreq125
    {
        get => Math.Abs(SpecMaxFreqHz - 125.0) < 0.1;
        set { if (value) SetSpecMaxFreqHz(125.0); }
    }

    public bool IsSpecMaxFreqFull
    {
        get => SpecMaxFreqHz <= 0.0;
        set { if (value) SetSpecMaxFreqHz(0.0); }
    }

    public bool IsSpecFloor40
    {
        get => Math.Abs(SpecFloorDb - (-40.0)) < 0.1;
        set { if (value) SetSpecFloorDb(-40.0); }
    }

    public bool IsSpecFloor60
    {
        get => Math.Abs(SpecFloorDb - (-60.0)) < 0.1;
        set { if (value) SetSpecFloorDb(-60.0); }
    }

    public bool IsSpecFloor80
    {
        get => Math.Abs(SpecFloorDb - (-80.0)) < 0.1;
        set { if (value) SetSpecFloorDb(-80.0); }
    }

    public bool IsSpecFloor100
    {
        get => Math.Abs(SpecFloorDb - (-100.0)) < 0.1;
        set { if (value) SetSpecFloorDb(-100.0); }
    }

    public bool IsSpecHistory120
    {
        get => SpecHistoryRows == 120;
        set { if (value) SetSpecHistoryRows(120); }
    }

    public bool IsSpecHistory240
    {
        get => SpecHistoryRows == 240;
        set { if (value) SetSpecHistoryRows(240); }
    }

    public bool IsSpecHistory480
    {
        get => SpecHistoryRows == 480;
        set { if (value) SetSpecHistoryRows(480); }
    }

    [ObservableProperty] private int[]? _latestCodeScoresPct;
    [ObservableProperty] private int _latestWinningCode5Bit = -1;
    [ObservableProperty] private IReadOnlyList<int> _syncCorrHistory = Array.Empty<int>();
    [ObservableProperty] private int _syncWindowPoints;
    [ObservableProperty] private int[]? _lockedProfile;
    [ObservableProperty] private int[]? _liveSyncCorrTrace;
    [ObservableProperty] private int _liveSyncCorrSignedPct;
    [ObservableProperty] private int _liveSyncPeakPct;

    // --- SP Search / Accumulation / Tracking Diagnostics (SP_SEARCH_SPEC §12) ---
    [ObservableProperty] private DspSpSearchState _spSearchState = DspSpSearchState.Search;
    [ObservableProperty] private string _spSearchStateLabel = "Поиск";
    [ObservableProperty] private string _spSearchBranchLabel = "—";
    [ObservableProperty] private string _spHistorySummary = "0 кадр.";
    [ObservableProperty] private string _spPeriodSummary = "—";
    [ObservableProperty] private string _spQualitySummary = "Z: — • Форма: —";
    [ObservableProperty] private string _spRejectReasonLabel = string.Empty;
    [ObservableProperty] private bool _hasSpRejectReason;
    [ObservableProperty] private bool _isSpPeriodFrozen;
    [ObservableProperty] private string _spHeaderBadge = string.Empty;
    [ObservableProperty] private bool _isSpSynchronized;
    [ObservableProperty] private bool _isSpSyncLost;
    [ObservableProperty] private string _vectorsStatusMessage = "Ожидание синхронизации СП...";
    [ObservableProperty] private bool _showVectorsEmptyState = true;
    private bool _wasSpTracking;
    private bool _hadSpSyncInSession;
    private double _lastSpPeriodSec;

    // --- Latest Decoded Frame Telemetry ---
    [ObservableProperty] private int _frameNumber;
    [ObservableProperty] private string _modeBadge = "ПОИСК УСО32";
    [ObservableProperty] private int _syncCorrPct;
    [ObservableProperty] private double _stepH = 1.923077;
    [ObservableProperty] private int _lastPikDrift;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFrameControlVisible))]
    private string _crcBadge = "Н/Д";
    public bool IsFrameControlVisible => !IsGeomashTelemetry && CrcBadge != "Н/Д";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFrameControlVisible))]
    private bool _isGeomashTelemetry;
    [ObservableProperty] private int _logTabIndex;
    [ObservableProperty] private double _kksSignalMv;
    public static bool IsGeomashFormat(DspFrameFormat format) => format is
        DspFrameFormat.Geomash or DspFrameFormat.GeomashRetr or
        DspFrameFormat.Geomash256 or DspFrameFormat.Geomash256Retr;

    [ObservableProperty] private double _zuDeg;
    [ObservableProperty] private double _azimuthDeg;
    [ObservableProperty] private double _gkZts;
    [ObservableProperty] private int _rpmZts;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VibrationDisplay))]
    private int _vibrZts;
    [ObservableProperty] private double _tempZts;
    [ObservableProperty] private double _voltZts;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BatteryDisplay))]
    private int _batteryPct;

    public string VibrationDisplay => BatTelemetry.Vibration(VibrZts).Status == BatStatus.Valid
        ? $"V:{VibrZts}" : BatTelemetry.StatusText(BatTelemetry.Vibration(VibrZts).Status);
    public string BatteryDisplay => BatTelemetry.Battery(BatteryPct).Status == BatStatus.Valid
        ? $"({BatteryPct}%)" : BatTelemetry.StatusText(BatTelemetry.Battery(BatteryPct).Status);
    [ObservableProperty] private double _gTotal;
    [ObservableProperty] private double _hTotal;
    [ObservableProperty] private double _dipCalcDeg;

    // --- NDM (Format 2) Telemetry ---
    [ObservableProperty] private bool _isNdmVisible;
    [ObservableProperty] private double _zuNdmDeg;
    [ObservableProperty] private double _gkUpNdm;
    [ObservableProperty] private double _gkDnNdm;
    [ObservableProperty] private double _wobNdm;
    [ObservableProperty] private double _torqueNdm;
    [ObservableProperty] private double _pressNdm;

    // --- Minimum participating vector reliability (%) per displayed telemetry quantity ---
    private int? _toolfaceMinRel;
    private int? _zuMinRel;
    private int? _azimuthMinRel;
    private int? _gkMinRel;
    private int? _rpmMinRel;
    private int? _vibrMinRel;
    private int? _tempMinRel;
    private int? _voltMinRel;
    private int? _batteryMinRel;
    private int? _gTotalMinRel;
    private int? _hTotalMinRel;
    private int? _dipMinRel;
    private int? _zuNdmMinRel;
    private int? _gkUpNdmMinRel;
    private int? _gkDnNdmMinRel;
    private int? _wobNdmMinRel;
    private int? _torqueNdmMinRel;
    private int? _pressNdmMinRel;

    private bool IsBelowDcpThreshold(int? minRel) => minRel.HasValue && minRel.Value < DcpThreshold;

    public bool IsToolfaceLowReliability => IsBelowDcpThreshold(_toolfaceMinRel);
    public bool IsZuLowRel => IsBelowDcpThreshold(_zuMinRel);
    public bool IsAzimuthLowRel => IsBelowDcpThreshold(_azimuthMinRel);
    public bool IsGkLowRel => IsBelowDcpThreshold(_gkMinRel);
    public bool IsRpmLowRel => IsBelowDcpThreshold(_rpmMinRel);
    public bool IsVibrLowRel => IsBelowDcpThreshold(_vibrMinRel);
    public bool IsTempLowRel => IsBelowDcpThreshold(_tempMinRel);
    public bool IsVoltLowRel => IsBelowDcpThreshold(_voltMinRel);
    public bool IsBatteryLowRel => IsBelowDcpThreshold(_batteryMinRel);
    public bool IsGTotalLowRel => IsBelowDcpThreshold(_gTotalMinRel);
    public bool IsHTotalLowRel => IsBelowDcpThreshold(_hTotalMinRel);
    public bool IsDipLowRel => IsBelowDcpThreshold(_dipMinRel);
    public bool IsZuNdmLowRel => IsBelowDcpThreshold(_zuNdmMinRel);
    public bool IsGkUpNdmLowRel => IsBelowDcpThreshold(_gkUpNdmMinRel);
    public bool IsGkDnNdmLowRel => IsBelowDcpThreshold(_gkDnNdmMinRel);
    public bool IsWobNdmLowRel => IsBelowDcpThreshold(_wobNdmMinRel);
    public bool IsTorqueNdmLowRel => IsBelowDcpThreshold(_torqueNdmMinRel);
    public bool IsPressNdmLowRel => IsBelowDcpThreshold(_pressNdmMinRel);

    public MainWindowViewModel(
        Func<DspSettings, IDspEngineClient>? engineFactory = null,
        Action<Action>? uiDispatcher = null,
        Func<UsoProbeResult>? usoScanner = null,
        bool autoStart = true,
        string? stateFilePath = null,
        bool initialSystemIsDark = true,
        Func<double>? clockSeconds = null,
        IReleaseUpdateChecker? updateChecker = null,
        Action<Uri>? openUpdateRelease = null,
        Version? installedVersionForUpdate = null,
        bool? supportsWindowsX64Update = null)
    {
        _updateChecker = updateChecker ?? new GitHubUpdateChecker();
        _openUpdateRelease = openUpdateRelease ?? OpenReleasePage;
        _installedVersion = GitHubUpdateChecker.Normalize(installedVersionForUpdate ?? ResolveInstalledVersion());
        _supportsWindowsX64Update = supportsWindowsX64Update ??
            (OperatingSystem.IsWindows() && System.Runtime.InteropServices.RuntimeInformation.OSArchitecture ==
                System.Runtime.InteropServices.Architecture.X64);
        _engineFactory = engineFactory ?? (cfg => new DspEngineClient(cfg));
        _dispatchToUi = uiDispatcher ?? (action => Dispatcher.UIThread.Post(action, DispatcherPriority.Render));
        _usoScanner = usoScanner ?? DspEngineClient.ScanLegacyUso;
        _clockSeconds = clockSeconds ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        _stateFilePath = stateFilePath
            ?? (engineFactory is null && usoScanner is null ? WorkspaceStateStore.DefaultFilePath : null);
        _systemIsDark = initialSystemIsDark;

        GainOptions =
        [
            new GainOption(0, "×1 (0)"),
            new GainOption(1, "×2 (1)"),
            new GainOption(2, "×4 (2)"),
            new GainOption(3, "×8 (3)"),
            new GainOption(4, "×16 (4)"),
            new GainOption(5, "×32 (5)")
        ];

        _selectedFormat = FormatOptions[0];
        InitializeAzimuthCorrection();
        _selectedRateMode = RateModeOptions[0];
        _selectedAdcFilter = AdcFilterOptions[0];
        _selectedMcuLpfMode = McuLpfOptions[0]; // Adaptive 4th-order Butterworth on MCU
        _selectedInputMux = InputMuxOptions[0];
        _selectedGainOption = GainOptions.First(o => o.GainIndex == _gainIndex);

        _dockFactory = new ProvodkaDockFactory(this);
        _dockFactory.BeforePanelOrWindowClose += () =>
        {
            if (!_isLoadingState && !_suppressSaveDuringShutdown)
                RememberNamedPlan();
        };
        _dockFactory.PanelsStateChanged += (_, _) => OnDockPanelsStateChanged();

        WorkspaceStateDto? saved = _stateFilePath is not null ? WorkspaceStateStore.Load(_stateFilePath) : null;
        _isLoadingState = true;
        try
        {
            ApplySavedSettings(saved?.Settings);
            SavedWindowPlacement = saved?.Window;

            ActiveLayoutPreset = WorkspaceLayoutPresetHelper.Parse(saved?.ActiveLayoutPreset);
            if (saved?.LayoutPresets is not null)
            {
                foreach ((string key, DockLayoutPresetDto presetDto) in saved.LayoutPresets)
                {
                    if (!string.IsNullOrWhiteSpace(key) && presetDto is not null)
                    {
                        WorkspaceLayoutPreset normalizedPreset = WorkspaceLayoutPresetHelper.Parse(key);
                        _savedPresetLayouts[WorkspaceLayoutPresetHelper.ToStoredString(normalizedPreset)] = presetDto;
                    }
                }
            }
            NotifyLayoutPresetSelectionFlags();

            string activeKey = WorkspaceLayoutPresetHelper.ToStoredString(ActiveLayoutPreset);
            _savedPresetLayouts.TryGetValue(activeKey, out DockLayoutPresetDto? initialPlan);
            RestoreCurrentMeasurementColumns(saved?.CurrentMeasurementColumnIds ?? initialPlan?.CurrentMeasurementColumnIds);
            DockNodeDto? initialLayoutDto = saved?.DockLayout;
            List<DockFloatingWindowDto>? initialFloatingDto = saved?.FloatingWindows;
            if (initialLayoutDto is null && _savedPresetLayouts.TryGetValue(activeKey, out DockLayoutPresetDto? storedPreset))
            {
                initialLayoutDto = storedPreset.DockLayout;
                initialFloatingDto = storedPreset.FloatingWindows;
            }

            IRootDock? restored = _dockFactory.RestoreLayout(initialLayoutDto, initialFloatingDto, preset: ActiveLayoutPreset);
            if (restored is not null)
            {
                _dockFactory.InitLayout(restored);
                Layout = restored;
            }
            else
            {
                IRootDock defaultLayout = _dockFactory.CreateLayout(ActiveLayoutPreset);
                _dockFactory.InitLayout(defaultLayout);
                Layout = defaultLayout;
                RememberNamedPlan(isKnownFull: true);
            }
        }
        finally
        {
            _isLoadingState = false;
        }

        InitializeProjectAndDepthSubsystem();
        InitializeGatewaySubsystem();
        AppendEventLog("СИСТЕМА", $"Рабочее пространство инициализировано (пресет «{ActiveLayoutPresetDisplayName}»).");

        TryQueryNativeIsa();

        if (autoStart)
        {
            StartPlotRefreshTimer();
            _supervisorTask = Task.Run(() => RunAutoSupervisorAsync(_supervisorCts.Token));
        }
    }

    partial void OnSelectedFormatChanged(FormatOption value)
    {
        if (value is null) return;
        ResetGeneratorRpm(GeneratorRpmSlots(value.Format) is null
            ? "В выбранном формате обороты генератора не декодируются." : null);
        ResetCurrentMeasurementService();
        if (!IsGeomashFormat(value.Format)) LogTabIndex = 0;
        IsGeomashTelemetry = IsGeomashFormat(value.Format);
        IsNdmVisible = value.Format == DspFrameFormat.NdmGkRetr;
        ApplyLiveConfigIfRunning();
        SaveSettingsIfReady();
    }

    partial void OnSelectedGainOptionChanged(GainOption value)
    {
        if (value is null) return;
        if (GainIndex != value.GainIndex)
        {
            GainIndex = value.GainIndex;
        }
    }

    partial void OnGainIndexChanged(int value)
    {
        int normalized = Math.Clamp(value, 0, 5);
        if (normalized != value)
        {
            GainIndex = normalized;
            return;
        }

        GainOption? match = GainOptions.FirstOrDefault(o => o.GainIndex == normalized);
        if (match is not null && !ReferenceEquals(SelectedGainOption, match))
        {
            SelectedGainOption = match;
        }

        ApplyActiveHardwareGain(normalized);
        ApplyLiveConfigIfRunning();
        SaveSettingsIfReady();
    }

    public void ApplyActiveHardwareGain(int activeGainIndex)
    {
        int clamped = Math.Clamp(activeGainIndex, 0, 5);
        if (EffectiveGainIndex != clamped)
        {
            EffectiveGainIndex = clamped;
        }
    }

    partial void OnCorrectorEnabledChanged(bool value)
    {
        ApplyLiveConfigIfRunning();
        SaveSettingsIfReady();
    }

    partial void OnNcodChanged(int value)
    {
        ApplyLiveConfigIfRunning();
        SaveSettingsIfReady();
    }

    partial void OnDcpThresholdChanged(int value)
    {
        ResetCurrentMeasurementService();
        if (GeneratorRpm.HasValue && _generatorRpmReliability < value)
            ResetGeneratorRpm("Последние принятые обороты не удовлетворяют новому порогу ДСП.");
        NotifyTelemetryReliabilityFlags();
        ApplyLiveConfigIfRunning();
        SaveSettingsIfReady();
    }

    partial void OnEnableStepTrackChanged(bool value)
    {
        ApplyLiveConfigIfRunning();
        SaveSettingsIfReady();
    }

    partial void OnCarrierFreqHzChanged(double value)
    {
        // Fast live reconfigure directly on the open USO32 handle (~25 ms V2 / ~130 ms Legacy, zero COM rescan!)
        ApplyLiveConfigIfRunning();
        SaveSettingsIfReady();
        if (IsConnected)
        {
            StatusBanner = $"Переключение несущей на {value:0.#} Гц...";
        }
    }

    partial void OnSelectedRateModeChanged(RateModeOption value)
    {
        if (value is null) return;
        ApplyV2OptionsLiveIfRunning();
        SaveSettingsIfReady();
    }

    partial void OnSelectedAdcFilterChanged(AdcFilterOption value)
    {
        if (value is null) return;
        ApplyV2OptionsLiveIfRunning();
        SaveSettingsIfReady();
    }

    partial void OnSelectedMcuLpfModeChanged(McuLpfOption value)
    {
        if (value is null) return;
        ApplyV2OptionsLiveIfRunning();
        SaveSettingsIfReady();
    }

    partial void OnSelectedInputMuxChanged(InputMuxOption value)
    {
        if (value is null) return;
        ApplyV2OptionsLiveIfRunning();
        SaveSettingsIfReady();
    }

    partial void OnChopEnabledChanged(bool value) => ApplyV2OptionsLiveIfRunning();

    partial void OnOscShowRawChanged(bool value) => SaveSettingsIfReady();
    partial void OnOscShowFilteredChanged(bool value) => SaveSettingsIfReady();
    partial void OnOscShowGridChanged(bool value) => SaveSettingsIfReady();
    partial void OnOscDivideByPgaChanged(bool value) => SaveSettingsIfReady();

    partial void OnOscIsFrozenChanged(bool value)
    {
        if (!value)
        {
            ForceRefreshOscilloscopeBuffer();
        }
    }

    public void SetOscSweepMode(OscilloscopeSweepMode mode)
    {
        if (OscSweepMode == mode)
            return;

        OscSweepMode = mode;
        OnPropertyChanged(nameof(IsOscCyclicMode));
        OnPropertyChanged(nameof(IsOscScrollMode));
        ForceRefreshOscilloscopeBuffer();
        SaveSettingsIfReady();
    }

    public void SetOscDisplayUnit(OscilloscopeDisplayUnit unit)
    {
        if (OscDisplayUnit == unit)
            return;

        OscDisplayUnit = unit;
        OnPropertyChanged(nameof(IsOscVoltsUnit));
        OnPropertyChanged(nameof(IsOscCountsUnit));
        SaveSettingsIfReady();
    }

    public void SetOscCoupling(OscilloscopeCoupling coupling)
    {
        if (OscCoupling == coupling)
            return;

        OscCoupling = coupling;
        OnPropertyChanged(nameof(IsOscAcCoupling));
        OnPropertyChanged(nameof(IsOscDcCoupling));
        SaveSettingsIfReady();
    }

    public void SetOscManualRangeVolts(double volts)
    {
        double clamped = double.IsFinite(volts) && volts > 0.0 ? volts : 0.0;
        if (Math.Abs(OscManualRangeVolts - clamped) < 1e-9)
            return;

        OscManualRangeVolts = clamped;
        OnPropertyChanged(nameof(IsOscAutoScale));
        SaveSettingsIfReady();
    }

    [RelayCommand]
    private void SetOscManualRange(string? voltsStr)
    {
        if (double.TryParse(voltsStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double volts))
        {
            SetOscManualRangeVolts(volts);
        }
    }

    public void SetOscWindowLength(int length)
    {
        int normalized = length switch
        {
            <= 512 => 512,
            <= 1024 => 1024,
            <= 2048 => 2048,
            _ => MaxSignalWindowLength
        };

        if (OscWindowLength == normalized && _rawRing.Length == normalized)
            return;

        ResizeSignalRings(normalized);
        OscWindowLength = normalized;
        OnPropertyChanged(nameof(IsOscWindow512));
        OnPropertyChanged(nameof(IsOscWindow1024));
        OnPropertyChanged(nameof(IsOscWindow2048));
        OnPropertyChanged(nameof(IsOscWindow4096));
        ForceRefreshOscilloscopeBuffer();
        SaveSettingsIfReady();
    }

    [RelayCommand]
    private void ClearOscilloscope()
    {
        lock (_signalLock)
        {
            Array.Clear(_rawRing);
            Array.Clear(_firRing);
            _ringHead = 0;
            _ringFilled = 0;
            _signalDirty = false;
        }

        _dispatchToUi(() =>
        {
            OscRawSamples = new double[_rawRing.Length];
            OscFilteredSamples = new double[_firRing.Length];
            OscSweepWriteIndex = 0;
            OscSweepFilledCount = 0;
        });
    }

    private void ResizeSignalRings(int newLength)
    {
        lock (_signalLock)
        {
            if (_rawRing.Length == newLength)
                return;

            int oldLen = _rawRing.Length;
            int valid = Math.Min(_ringFilled, oldLen);
            double[] linearRaw = new double[valid];
            double[] linearFir = new double[valid];

            if (valid > 0)
            {
                int start = (_ringHead - valid + oldLen) % oldLen;
                int firstPart = Math.Min(valid, oldLen - start);
                Array.Copy(_rawRing, start, linearRaw, 0, firstPart);
                Array.Copy(_firRing, start, linearFir, 0, firstPart);
                int secondPart = valid - firstPart;
                if (secondPart > 0)
                {
                    Array.Copy(_rawRing, 0, linearRaw, firstPart, secondPart);
                    Array.Copy(_firRing, 0, linearFir, firstPart, secondPart);
                }
            }

            var nextRaw = new double[newLength];
            var nextFir = new double[newLength];
            int keep = Math.Min(valid, newLength);
            if (keep > 0)
            {
                int srcOffset = valid - keep;
                Array.Copy(linearRaw, srcOffset, nextRaw, 0, keep);
                Array.Copy(linearFir, srcOffset, nextFir, 0, keep);
            }

            _rawRing = nextRaw;
            _firRing = nextFir;
            _ringFilled = keep;
            _ringHead = keep % newLength;
            _signalDirty = keep > 0;
        }
    }

    private void ForceRefreshOscilloscopeBuffer()
    {
        lock (_signalLock)
        {
            if (_ringFilled > 0)
                _signalDirty = true;
        }
        FlushPlotsToUi();
    }

    partial void OnSpecShowGridChanged(bool value) => SaveSettingsIfReady();

    partial void OnSpecPeakHoldChanged(bool value)
    {
        if (!value)
        {
            _specPeakHoldBuf = null;
            _specPeakHoldSampleRateHz = 0.0;
            SpectrumPeakHoldDb = null;
        }
        else if (LatestSpectrum is { MagnitudesDb.Length: > 0 } cur)
        {
            _specPeakHoldBuf = (double[])cur.MagnitudesDb.Clone();
            _specPeakHoldSampleRateHz = cur.SampleRateHz;
            SpectrumPeakHoldDb = (double[])_specPeakHoldBuf.Clone();
        }
        SaveSettingsIfReady();
    }

    partial void OnSpecIsFrozenChanged(bool value)
    {
        if (!value)
        {
            ForceRefreshSpectrumBuffer();
        }
    }

    public void SetSpecDisplayMode(SpectrumDisplayMode mode)
    {
        if (SpecDisplayMode == mode)
            return;

        SpecDisplayMode = mode;
        OnPropertyChanged(nameof(IsSpecModeSpectrum));
        OnPropertyChanged(nameof(IsSpecModeSpectrogram));
        OnPropertyChanged(nameof(IsSpecModeCombined));
        SaveSettingsIfReady();
    }

    public void SetSpecSignalSource(SpectrumSignalSource source)
    {
        if (SpecSignalSource == source)
            return;

        SpecSignalSource = source;
        _specPeakHoldBuf = null;
        _specPeakHoldSampleRateHz = 0.0;
        SpectrumPeakHoldDb = null;
        OnPropertyChanged(nameof(IsSpecSourceFiltered));
        OnPropertyChanged(nameof(IsSpecSourceRaw));
        ForceRefreshSpectrumBuffer();
        SaveSettingsIfReady();
    }

    public void SetSpecPalette(SpectrogramPalette palette)
    {
        if (SpecPalette == palette)
            return;

        SpecPalette = palette;
        OnPropertyChanged(nameof(IsSpecPaletteInferno));
        OnPropertyChanged(nameof(IsSpecPaletteViridis));
        OnPropertyChanged(nameof(IsSpecPaletteTurbo));
        OnPropertyChanged(nameof(IsSpecPaletteGrayscale));
        SaveSettingsIfReady();
    }

    public void SetSpecFftSize(int fftSize)
    {
        int normalized = SpectrumSettingsHelper.NormalizeFftSize(fftSize);
        if (SpecFftSize == normalized)
            return;

        SpecFftSize = normalized;
        _specPeakHoldBuf = null;
        _specPeakHoldSampleRateHz = 0.0;
        SpectrumPeakHoldDb = null;
        OnPropertyChanged(nameof(IsSpecFft256));
        OnPropertyChanged(nameof(IsSpecFft512));
        OnPropertyChanged(nameof(IsSpecFft1024));
        OnPropertyChanged(nameof(IsSpecFft2048));
        ForceRefreshSpectrumBuffer();
        SaveSettingsIfReady();
    }

    public void SetSpecMaxFreqHz(double maxFreqHz)
    {
        double normalized = SpectrumSettingsHelper.NormalizeMaxFreqHz(maxFreqHz);
        if (Math.Abs(SpecMaxFreqHz - normalized) < 1e-6)
            return;

        SpecMaxFreqHz = normalized;
        OnPropertyChanged(nameof(IsSpecMaxFreq25));
        OnPropertyChanged(nameof(IsSpecMaxFreq65));
        OnPropertyChanged(nameof(IsSpecMaxFreq125));
        OnPropertyChanged(nameof(IsSpecMaxFreqFull));
        SaveSettingsIfReady();
    }

    public void SetSpecFloorDb(double floorDb)
    {
        double normalized = SpectrumSettingsHelper.NormalizeFloorDb(floorDb);
        if (Math.Abs(SpecFloorDb - normalized) < 1e-6)
            return;

        SpecFloorDb = normalized;
        OnPropertyChanged(nameof(IsSpecFloor40));
        OnPropertyChanged(nameof(IsSpecFloor60));
        OnPropertyChanged(nameof(IsSpecFloor80));
        OnPropertyChanged(nameof(IsSpecFloor100));
        SaveSettingsIfReady();
    }

    public void SetSpecHistoryRows(int rows)
    {
        int normalized = SpectrumSettingsHelper.NormalizeHistoryRows(rows);
        if (SpecHistoryRows == normalized)
            return;

        SpecHistoryRows = normalized;
        if (_spectrogramSlices.Count > normalized)
        {
            _spectrogramSlices.RemoveRange(0, _spectrogramSlices.Count - normalized);
            SpectrogramHistory = _spectrogramSlices.ToArray();
        }
        OnPropertyChanged(nameof(IsSpecHistory120));
        OnPropertyChanged(nameof(IsSpecHistory240));
        OnPropertyChanged(nameof(IsSpecHistory480));
        SaveSettingsIfReady();
    }

    [RelayCommand]
    private void ClearSpectrum()
    {
        _dispatchToUi(() =>
        {
            _spectrogramSlices.Clear();
            _specPeakHoldBuf = null;
            _specPeakHoldSampleRateHz = 0.0;
            SpectrogramHistory = Array.Empty<SpectrogramSlice>();
            SpectrumPeakHoldDb = null;
        });
    }

    private void ForceRefreshSpectrumBuffer()
    {
        lock (_signalLock)
        {
            if (_specRingFilled >= 64)
                _specDirty = true;
        }
        FlushPlotsToUi();
    }

    private void NotifySpectrumSelectionFlags()
    {
        OnPropertyChanged(nameof(IsSpecModeSpectrum));
        OnPropertyChanged(nameof(IsSpecModeSpectrogram));
        OnPropertyChanged(nameof(IsSpecModeCombined));
        OnPropertyChanged(nameof(IsSpecSourceFiltered));
        OnPropertyChanged(nameof(IsSpecSourceRaw));
        OnPropertyChanged(nameof(IsSpecPaletteInferno));
        OnPropertyChanged(nameof(IsSpecPaletteViridis));
        OnPropertyChanged(nameof(IsSpecPaletteTurbo));
        OnPropertyChanged(nameof(IsSpecPaletteGrayscale));
        OnPropertyChanged(nameof(IsSpecFft256));
        OnPropertyChanged(nameof(IsSpecFft512));
        OnPropertyChanged(nameof(IsSpecFft1024));
        OnPropertyChanged(nameof(IsSpecFft2048));
        OnPropertyChanged(nameof(IsSpecMaxFreq25));
        OnPropertyChanged(nameof(IsSpecMaxFreq65));
        OnPropertyChanged(nameof(IsSpecMaxFreq125));
        OnPropertyChanged(nameof(IsSpecMaxFreqFull));
        OnPropertyChanged(nameof(IsSpecFloor40));
        OnPropertyChanged(nameof(IsSpecFloor60));
        OnPropertyChanged(nameof(IsSpecFloor80));
        OnPropertyChanged(nameof(IsSpecFloor100));
        OnPropertyChanged(nameof(IsSpecHistory120));
        OnPropertyChanged(nameof(IsSpecHistory240));
        OnPropertyChanged(nameof(IsSpecHistory480));
    }

    partial void OnToolfaceHistoryMatchChannelChanged(bool value) => SaveSettingsIfReady();
    partial void OnToolfaceTargetEnabledChanged(bool value) => SaveSettingsIfReady();
    partial void OnToolfaceShowCrosshairsChanged(bool value) => SaveSettingsIfReady();
    partial void OnToolfaceShowMetricsChanged(bool value) => SaveSettingsIfReady();
    partial void OnToolfaceIgnoreLowRelChanged(bool value) => SaveSettingsIfReady();

    partial void OnToolfaceIsFrozenChanged(bool value)
    {
        if (!value)
        {
            _lastToolfaceAgingClockSec = _clockSeconds();
            ApplyCachedToolfaceForCurrentFilter(clearIfMissing: false);
            UpdateToolfaceElapsedAndTrail();
        }
    }

    public void SetToolfaceChannelFilter(ToolfaceChannelFilter filter)
    {
        if (ToolfaceChannelFilter == filter)
            return;

        ToolfaceChannelFilter = filter;
        if (!ToolfaceIsFrozen)
        {
            ApplyCachedToolfaceForCurrentFilter(clearIfMissing: true);
        }
        SaveSettingsIfReady();
    }

    public void SetToolfaceAngleFormat(ToolfaceAngleFormat format)
    {
        if (ToolfaceAngleFormat == format)
            return;

        ToolfaceAngleFormat = format;
        SaveSettingsIfReady();
    }

    public void SetToolfaceHistoryLength(int count)
    {
        int normalized = ToolfaceSettingsHelper.NormalizeHistoryLength(count);
        if (ToolfaceHistoryLength == normalized)
            return;

        ToolfaceHistoryLength = normalized;
        if (normalized == 0)
        {
            _toolfaceTrail.Clear();
            ToolfaceHistory = Array.Empty<ToolfaceHistoryPoint>();
            ToolfaceHistoryFreshness = Array.Empty<double>();
        }
        else
        {
            _toolfaceTrail.RemoveAll(e => e.AgeSlots >= normalized);
            if (_toolfaceTrail.Count > normalized)
                _toolfaceTrail.RemoveRange(0, _toolfaceTrail.Count - normalized);
            PublishToolfaceTrailSnapshot(normalized, rebuildPoints: true);
        }
        SaveSettingsIfReady();
    }

    public void SetToolfaceTargetDeg(double targetDeg, bool enableTarget = true)
    {
        double normalized = ToolfaceSettingsHelper.NormalizeAngle360(targetDeg);
        ToolfaceTargetDeg = normalized;
        if (enableTarget)
            ToolfaceTargetEnabled = true;
        SaveSettingsIfReady();
    }

    public void SetToolfaceToleranceDeg(double tolDeg)
    {
        double normalized = ToolfaceSettingsHelper.NormalizeToleranceDeg(tolDeg);
        if (Math.Abs(ToolfaceToleranceDeg - normalized) < 1e-6)
            return;

        ToolfaceToleranceDeg = normalized;
        SaveSettingsIfReady();
    }

    [RelayCommand]
    private void SetCurrentToolfaceAsTarget()
    {
        if (!IsToolfaceAngleValid)
            return;

        double displayedAngle = ToolfaceAngleDeg; // already projected against this run’s mark
        ToolfaceTargetDeg = ToolfaceCorrection.Rounded(displayedAngle, 1);
        ToolfaceTargetEnabled = true;
        SaveSettingsIfReady();
    }

    [RelayCommand]
    private void ClearToolfaceHistory()
    {
        _dispatchToUi(() =>
        {
            _toolfaceTrail.Clear();
            ToolfaceHistory = Array.Empty<ToolfaceHistoryPoint>();
            ToolfaceHistoryFreshness = Array.Empty<double>();
        });
    }

    private void ApplyCachedToolfaceForCurrentFilter(bool clearIfMissing)
    {
        ToolfaceReading? cached = ToolfaceChannelFilter switch
        {
            ToolfaceChannelFilter.GravityOnly => _lastValidToolfaceByChannel.GetValueOrDefault(DspToolfaceChannel.Gravity),
            ToolfaceChannelFilter.MagneticOnly => _lastValidToolfaceByChannel.GetValueOrDefault(DspToolfaceChannel.Magnetic),
            ToolfaceChannelFilter.StaticOnly => _lastValidToolfaceByChannel.GetValueOrDefault(DspToolfaceChannel.Static),
            _ => _lastValidToolfaceAny
        };

        if (cached is not null)
        {
            IsToolfaceAngleValid = true;
            ToolfaceAngleDeg = cached.AngleDeg;
            ToolfaceReliabilityPct = cached.ReliabilityPct;
            ToolfaceChannel = cached.Channel;
            _toolfaceMinRel = cached.ReliabilityPct;
            OnPropertyChanged(nameof(IsToolfaceLowReliability));
        }
        else if (clearIfMissing && ToolfaceChannelFilter != ToolfaceChannelFilter.Auto)
        {
            IsToolfaceAngleValid = false;
            ToolfaceChannel = ToolfaceChannelFilter switch
            {
                ToolfaceChannelFilter.MagneticOnly => DspToolfaceChannel.Magnetic,
                ToolfaceChannelFilter.StaticOnly => DspToolfaceChannel.Static,
                _ => DspToolfaceChannel.Gravity
            };
        }
    }

    public UsoV2Options BuildUsoV2Options() => new()
    {
        AdaptiveRate = true,
        DrCode = 0x08,
        Decimation = 0,
        AdcFilter = SelectedAdcFilter?.FilterCode ?? 3,
        ChopEnabled = false,
        VbiasEnabled = true,
        Inpmux = SelectedInputMux?.MuxCode ?? 0x89,
        McuLpfMode = 0,
        McuLpfCutoffHz = 0.0,
        McuHpfCutoffHz = 0.0,
        BatchSize = 0,
        AutoRecover = true
    };

    public DspSettings BuildLiveSettings(string portName)
    {
        return new DspSettings
        {
            SourceType = DspSourceType.LegacySerial,
            PortOrPath = portName.Trim(),
            UsoBitMode = 32, // Exclusively uco32: 6-byte packets, gain 0x90..0x95
            GainIndex = GainIndex,
            CarrierFreqHz = CarrierFreqHz,
            SampleRateHz = ActiveSampleRateHz > 1.0 ? ActiveSampleRateHz : 250.0,
            CorrectorEnabled = CorrectorEnabled,
            FormatId = SelectedFormat?.Format ?? DspFrameFormat.StdGk,
            Ncod = Ncod,
            SearchWindowIg = 13,
            DcpThreshold = DcpThreshold,
            EnableStepTrack = EnableStepTrack,
            FirFilePath = string.Empty,
            RefHopNt = WellboreRefHopNt,
            RefDipDeg = WellboreRefDipDeg,
            RefDecDeg = WellboreRefDecDeg,
            RefAzOpDeg = WellboreRefAzOpDeg,
            UseNubt = SelectedAzimuthMethodMode?.Mode == DspAzimuthMethodMode.ManualNubt
        };
    }

    public void SetThemeMode(AppThemeMode mode)
    {
        if (ThemeMode == mode)
            return;

        ThemeMode = mode;
        ApplyEffectiveThemePresentation();
        NotifyThemeSelectionFlags();

        if (ThemeModeChanged is not null)
        {
            ThemeModeChanged.Invoke(this, mode);
        }
        else if (Application.Current is not null)
        {
            Application.Current.RequestedThemeVariant = AppThemeResolver.ToThemeVariant(mode);
        }

        SaveSettingsIfReady();
    }

    public void SetDockTheme(DockVisualTheme theme)
    {
        if (DockTheme == theme)
            return;

        DockTheme = theme;
        NotifyDockThemeSelectionFlags();
        DockThemeChanged?.Invoke(this, theme);
        SaveSettingsIfReady();
    }

    public DockNodeDto? CaptureCurrentDockLayout()
        => _dockFactory.CaptureLayout(Layout);

    public List<DockFloatingWindowDto>? CaptureCurrentFloatingWindows()
        => _dockFactory.CaptureFloatingWindows(Layout);

    public void RebuildDockLayout(
        DockNodeDto? snapshot,
        IReadOnlyList<DockFloatingWindowDto>? floatingSnapshot = null)
    {
        IRootDock? restored = snapshot is not null
            ? _dockFactory.RestoreLayout(snapshot, floatingSnapshot, preset: ActiveLayoutPreset)
            : null;
        IRootDock layout = restored ?? _dockFactory.CreateLayout(ActiveLayoutPreset);
        _dockFactory.InitLayout(layout);
        Layout = layout;
    }

    public void PresentRestoredFloatingWindows(
        Func<double, double, double, double, (double X, double Y, double Width, double Height)>? clampBounds = null)
    {
        _dockFactory.PresentFloatingWindows(Layout, clampBounds);
    }

    public void SaveWorkspaceStateOnClosing(WindowPlacementDto? windowPlacement = null)
    {
        FlushActiveProjectDocuments();
        SaveWorkspaceState(windowPlacement);
        _suppressSaveDuringShutdown = true;
    }

    public void CloseAllFloatingWindowsForShutdown()
    {
        _dockFactory.CloseAllFloatingWindows(Layout);
    }

    [RelayCommand]
    private void SelectDockTheme(string? themeName)
    {
        DockVisualTheme parsed = AppThemeResolver.ParseDockTheme(themeName);
        SetDockTheme(parsed);
    }

    public void UpdateSystemTheme(bool systemIsDark)
    {
        _systemIsDark = systemIsDark;
        if (ThemeMode == AppThemeMode.System)
        {
            ApplyEffectiveThemePresentation();
        }
    }

    [RelayCommand]
    private void SelectThemeMode(string? modeName)
    {
        AppThemeMode parsed = AppThemeResolver.ParseStored(modeName, IsDarkTheme);
        SetThemeMode(parsed);
    }

    [RelayCommand]
    private void ToggleShiftTheme()
    {
        AppThemeMode next = ThemeMode switch
        {
            AppThemeMode.NightShift => AppThemeMode.DayShift,
            AppThemeMode.DayShift => AppThemeMode.NightShift,
            _ => IsDarkTheme ? AppThemeMode.DayShift : AppThemeMode.NightShift
        };
        SetThemeMode(next);
    }

    private void ApplyEffectiveThemePresentation()
    {
        bool effectiveDark = AppThemeResolver.ResolveEffectiveIsDark(ThemeMode, _systemIsDark);
        IsDarkTheme = effectiveDark;
        ThemeButtonText = AppThemeResolver.GetCompactButtonText(ThemeMode, effectiveDark);
    }

    private void NotifyThemeSelectionFlags()
    {
        OnPropertyChanged(nameof(IsNightThemeSelected));
        OnPropertyChanged(nameof(IsDayThemeSelected));
        OnPropertyChanged(nameof(IsSystemThemeSelected));
    }

    private void NotifyDockThemeSelectionFlags()
    {
        OnPropertyChanged(nameof(IsFluentDockThemeSelected));
        OnPropertyChanged(nameof(IsSimpleDockThemeSelected));
        OnPropertyChanged(nameof(IsBrowserDockThemeSelected));
    }

    private readonly ProvodkaNG.Core.Protocols.Geomash.GeomashPacketAssembler _geomashPackets = new();

    private void NotifyLayoutPresetSelectionFlags()
    {
        OnPropertyChanged(nameof(ActiveLayoutPresetDisplayName));
        OnPropertyChanged(nameof(IsDrillingPresetSelected));
        OnPropertyChanged(nameof(IsStaticPresetSelected));
        OnPropertyChanged(nameof(IsUsoDiagnosticsPresetSelected));
        OnPropertyChanged(nameof(IsGeomashPresetSelected));
    }

    partial void OnStatusBannerChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || string.Equals(value, _lastLoggedBanner, StringComparison.Ordinal))
            return;

        _lastLoggedBanner = value;
        AppendEventLog("УСО / ЦОС", value);
    }

    public void AppendEventLog(string category, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        var entry = new EventLogEntry(
            DateTime.Now.ToString("dd.MM HH:mm:ss", CultureInfo.InvariantCulture),
            string.IsNullOrWhiteSpace(category) ? "СИСТЕМА" : category,
            message);

        MirrorEventToProjectMessages(entry.Category, entry.Message);

        _dispatchToUi(() =>
        {
            EventLogEntries.Insert(0, entry);
            while (EventLogEntries.Count > MaxEventLogEntries)
            {
                EventLogEntries.RemoveAt(EventLogEntries.Count - 1);
            }
        });
    }

    [RelayCommand]
    private void ClearEventLog()
    {
        EventLogEntries.Clear();
    }

    // Keep the last COMPLETE named plan. Autosaves and session shutdown still record every
    // hidden panel, but a temporary close must not erase a saved tab, split, or floating host.
    // While a member is closed the prior complete plan is authoritative, not the collapsed tree.
    private void RememberNamedPlan(DockNodeDto? tree = null, List<DockFloatingWindowDto>? floats = null,
        bool isKnownFull = false)
    {
        if (Layout is null) return;
        if (tree is null)
        {
            tree = _dockFactory.CaptureLayout(Layout);
            floats = _dockFactory.CaptureFloatingWindows(Layout);
        }
        if (tree is null) return;
        var key = WorkspaceLayoutPresetHelper.ToStoredString(ActiveLayoutPreset);
        _savedPresetLayouts.TryGetValue(key, out var previous);
        if (!isKnownFull && previous?.DockLayout is { } prior)
        {
            // CaptureLayout records all registered-but-unattached IDs, including panels
            // intentionally absent from this preset (notably the factory GeoMash template).
            var previouslyAbsent = (prior.ClosedPanelIds ?? []).ToHashSet(StringComparer.Ordinal);
            if (tree.ClosedPanelIds?.Any(id => !previouslyAbsent.Contains(id)) == true)
            {
                // Column choice is a named preference even when the layout tree
                // is temporarily incomplete (closed panels).
                previous.CurrentMeasurementColumnIds = CurrentMeasurementColumnIds.ToList();
                return;
            }
        }
        _savedPresetLayouts[key] = new DockLayoutPresetDto
        {
            DockLayout = tree, FloatingWindows = floats, HasFullPlan = isKnownFull || previous?.HasFullPlan == true,
            CurrentMeasurementColumnIds = CurrentMeasurementColumnIds.ToList()
        };
    }

    public void SetLayoutPreset(WorkspaceLayoutPreset preset)
    {
        if (_isLoadingState) return;
        _isLoadingState = true; // Ignore close/init callbacks from BOTH transient trees.
        try
        {
            RememberNamedPlan();
            _dockFactory.CloseAllFloatingWindows(Layout);
            ActiveLayoutPreset = preset;
            NotifyLayoutPresetSelectionFlags();

            string key = WorkspaceLayoutPresetHelper.ToStoredString(preset);
            _savedPresetLayouts.TryGetValue(key, out DockLayoutPresetDto? plan);
            RestoreCurrentMeasurementColumns(plan?.CurrentMeasurementColumnIds);
            IRootDock? next = _dockFactory.RestoreLayout(plan?.DockLayout, plan?.FloatingWindows,
                attachUnlistedPanels: false, preset: preset);
            bool migrateLegacy = next is not null && plan?.HasFullPlan == false;
            next ??= _dockFactory.CreateLayout(preset);
            _dockFactory.InitLayout(next);
            Layout = next;

            if (migrateLegacy && plan!.DockLayout!.ClosedPanelIds is { Count: > 0 } legacyClosed)
            {
                // Old sessions used the incomplete session tree as their named plan.
                // Reopen only members of this preset (or panels with an explicit saved anchor).
                // A window position erased by an old version cannot be recovered.
                var defaultsFactory = new ProvodkaDockFactory(this);
                var defaults = defaultsFactory.CreateLayout(preset);
                var excluded = (defaultsFactory.CaptureLayout(defaults)?.ClosedPanelIds ?? [])
                    .ToHashSet(StringComparer.Ordinal);
                foreach (string id in legacyClosed)
                    if (!excluded.Contains(id) || plan.DockLayout.LastDockedAnchors?.ContainsKey(id) == true
                        || plan.DockLayout.ClosedPinnedEdges?.ContainsKey(id) == true)
                        _dockFactory.SetPanelOpen(id, true);
            }
            RememberNamedPlan(isKnownFull: true);
        }
        finally
        {
            _isLoadingState = false;
        }
        NotifyPanelOpenFlags();
        FloatingWindowsPresentationRequested?.Invoke(this, EventArgs.Empty);
        AppendEventLog("РАСКЛАДКА", $"Активирован пресет «{ActiveLayoutPresetDisplayName}».");
        SaveSettingsIfReady();
    }

    [RelayCommand]
    private void SelectLayoutPreset(string? presetName)
    {
        SetLayoutPreset(WorkspaceLayoutPresetHelper.Parse(presetName));
    }

    [RelayCommand]
    private void ResetCurrentPreset()
    {
        string activeKey = WorkspaceLayoutPresetHelper.ToStoredString(ActiveLayoutPreset);
        _isLoadingState = true;
        try
        {
            _savedPresetLayouts.Remove(activeKey);
            RestoreCurrentMeasurementColumns(null);
            _dockFactory.CloseAllFloatingWindows(Layout);
            IRootDock layout = _dockFactory.CreateLayout(ActiveLayoutPreset);
            _dockFactory.InitLayout(layout);
            Layout = layout;
            RememberNamedPlan(isKnownFull: true);
        }
        finally
        {
            _isLoadingState = false;
        }
        NotifyPanelOpenFlags();
        AppendEventLog("РАСКЛАДКА", $"Пресет «{ActiveLayoutPresetDisplayName}» сброшен к значениям по умолчанию.");
        SaveSettingsIfReady();
    }

    [RelayCommand]
    private void ResetDockLayout()
    {
        ResetCurrentPreset();
    }

    public void SaveWorkspaceState(WindowPlacementDto? windowPlacement = null)
    {
        if (_stateFilePath is null)
            return;

        WindowPlacementDto? placement = windowPlacement ?? CaptureWindowPlacement?.Invoke() ?? SavedWindowPlacement;
        if (placement is not null)
            SavedWindowPlacement = placement;

        int rateIdx = 0;
        for (int i = 0; i < RateModeOptions.Count; i++)
        {
            if (ReferenceEquals(RateModeOptions[i], SelectedRateMode))
            {
                rateIdx = i;
                break;
            }
        }

        DockNodeDto? currentLayoutDto = _dockFactory.CaptureLayout(Layout);
        List<DockFloatingWindowDto>? currentFloatingDto = _dockFactory.CaptureFloatingWindows(Layout);
        string activePresetKey = WorkspaceLayoutPresetHelper.ToStoredString(ActiveLayoutPreset);
        if (currentLayoutDto is not null)
            RememberNamedPlan(currentLayoutDto, currentFloatingDto);

        var dto = new WorkspaceStateDto
        {
            Version = 2,
            Window = placement,
            Settings = new AppSettingsDto
            {
                IsDarkTheme = IsDarkTheme,
                AutoCheckUpdates = AutoCheckUpdates,
                ThemeMode = AppThemeResolver.ToStoredString(ThemeMode),
                DockTheme = AppThemeResolver.ToStoredString(DockTheme),
                FormatId = (int)(SelectedFormat?.Format ?? DspFrameFormat.StdGk),
                GainIndex = GainIndex,
                CarrierFreqHz = CarrierFreqHz,
                Ncod = Ncod,
                FrameMaxSearch = FrameMaxSearch,
                DcpThreshold = DcpThreshold,
                AzimuthMethodMode = (int)(SelectedAzimuthMethodMode?.Mode ?? DspAzimuthMethodMode.Auto),
                BitForecastModelMode = (int)(SelectedBitForecastModel?.Mode ?? ProvodkaNG.Core.Witsml.BitForecastModelMode.Auto),
                RmContextMode = (int)(SelectedRmContextMode?.Mode ?? DspRmContextMode.Off),
                FieldDiagnosticsEnabled = FieldDiagnosticsEnabled,
                CorrectorEnabled = CorrectorEnabled,
                EnableStepTrack = EnableStepTrack,
                RateModeIndex = rateIdx,
                AdcFilterCode = SelectedAdcFilter?.FilterCode ?? 3,
                McuLpfModeCode = SelectedMcuLpfMode?.ModeCode ?? 0,
                InputMuxCode = SelectedInputMux?.MuxCode ?? 0x89,
                OscSweepMode = OscilloscopeVoltageFormatter.ToStoredString(OscSweepMode),
                OscDisplayUnit = OscilloscopeVoltageFormatter.ToStoredString(OscDisplayUnit),
                OscCoupling = OscilloscopeVoltageFormatter.ToStoredString(OscCoupling),
                OscShowRaw = OscShowRaw,
                OscShowFiltered = OscShowFiltered,
                OscShowGrid = OscShowGrid,
                OscDivideByPga = OscDivideByPga,
                OscWindowLength = OscWindowLength,
                OscManualRangeVolts = OscManualRangeVolts,
                SpecDisplayMode = SpectrumSettingsHelper.ToStoredString(SpecDisplayMode),
                SpecSignalSource = SpectrumSettingsHelper.ToStoredString(SpecSignalSource),
                SpecPalette = SpectrumSettingsHelper.ToStoredString(SpecPalette),
                SpecFftSize = SpecFftSize,
                SpecMaxFreqHz = SpecMaxFreqHz,
                SpecFloorDb = SpecFloorDb,
                SpecHistoryRows = SpecHistoryRows,
                SpecShowGrid = SpecShowGrid,
                SpecPeakHold = SpecPeakHold,
                ToolfaceChannelFilter = ToolfaceSettingsHelper.ToStoredString(ToolfaceChannelFilter),
                ToolfaceAngleFormat = ToolfaceSettingsHelper.ToStoredString(ToolfaceAngleFormat),
                ToolfaceHistoryLength = ToolfaceHistoryLength,
                ToolfaceHistoryMatchChannel = ToolfaceHistoryMatchChannel,
                ToolfaceTargetEnabled = ToolfaceTargetEnabled,
                ToolfaceTargetDeg = ToolfaceTargetDeg,
                ToolfaceToleranceDeg = ToolfaceToleranceDeg,
                ToolfaceShowCrosshairs = ToolfaceShowCrosshairs,
                ToolfaceShowMetrics = ToolfaceShowMetrics,
                ToolfaceIgnoreLowRel = ToolfaceIgnoreLowRel
            },
            ActiveLayoutPreset = activePresetKey,
            CurrentMeasurementColumnIds = CurrentMeasurementColumnIds.ToList(),
            DockLayout = currentLayoutDto,
            FloatingWindows = currentFloatingDto,
            LayoutPresets = _savedPresetLayouts.Count > 0
                ? new Dictionary<string, DockLayoutPresetDto>(_savedPresetLayouts, StringComparer.OrdinalIgnoreCase)
                : null
        };

        PopulateProjectAndDepthSettings(dto.Settings);
        PopulateGatewaySettings(dto.Settings);
        WorkspaceStateStore.Save(dto, _stateFilePath);
    }

    private void SaveSettingsIfReady()
    {
        if (!_isLoadingState && !_suppressLiveV2Apply && !_suppressSaveDuringShutdown && !_disposed)
            SaveWorkspaceState();
    }

    private void ApplySavedSettings(AppSettingsDto? s)
    {
        if (s is null)
            return;

        AutoCheckUpdates = s.AutoCheckUpdates;
        ThemeMode = AppThemeResolver.ParseStored(s.ThemeMode, s.IsDarkTheme);
        DockTheme = AppThemeResolver.ParseDockTheme(s.DockTheme);
        ApplyEffectiveThemePresentation();
        NotifyThemeSelectionFlags();
        NotifyDockThemeSelectionFlags();

        FormatOption? fmt = FormatOptions.FirstOrDefault(f => (int)f.Format == s.FormatId);
        if (fmt is not null)
        {
            SelectedFormat = fmt;
            IsNdmVisible = fmt.Format == DspFrameFormat.NdmGkRetr;
        }

        GainIndex = Math.Clamp(s.GainIndex, 0, 5);

        double freq = CarrierFrequencies.FirstOrDefault(f => Math.Abs(f - s.CarrierFreqHz) < 0.05);
        if (freq > 0.0)
            CarrierFreqHz = freq;

        Ncod = s.Ncod == 1 ? 1 : 0;
        _frameMaxSearch = s.FrameMaxSearch;
        DcpThreshold = Math.Clamp(s.DcpThreshold, 20, 95);
        ApplySavedAzimuthSettings(s);
        ApplySavedTrajectorySettings(s);
        CorrectorEnabled = s.CorrectorEnabled;
        EnableStepTrack = true;

        // Migrate old manual-rate / Legacy10 settings to the adaptive V2 path.
        SelectedRateMode = RateModeOptions[0];
        SelectedMcuLpfMode = McuLpfOptions[0];

        AdcFilterOption? flt = AdcFilterOptions.FirstOrDefault(o => o.FilterCode == s.AdcFilterCode);
        if (flt is not null)
            SelectedAdcFilter = flt;

        int safeMuxCode = (s.InputMuxCode == 0x89 || s.InputMuxCode == 0xFF) ? s.InputMuxCode : 0x89;
        InputMuxOption? mux = InputMuxOptions.FirstOrDefault(o => o.MuxCode == safeMuxCode);
        if (mux is not null)
            SelectedInputMux = mux;

        OscSweepMode = OscilloscopeVoltageFormatter.ParseSweepMode(s.OscSweepMode);
        OscDisplayUnit = OscilloscopeVoltageFormatter.ParseDisplayUnit(s.OscDisplayUnit);
        OscCoupling = OscilloscopeVoltageFormatter.ParseCoupling(s.OscCoupling);
        OscShowRaw = s.OscShowRaw;
        OscShowFiltered = s.OscShowFiltered;
        OscShowGrid = s.OscShowGrid;
        OscDivideByPga = s.OscDivideByPga;
        OscManualRangeVolts = double.IsFinite(s.OscManualRangeVolts) && s.OscManualRangeVolts > 0.0
            ? s.OscManualRangeVolts
            : 0.0;

        int savedWin = s.OscWindowLength switch
        {
            512 => 512,
            2048 => 2048,
            4096 => 4096,
            _ => DefaultSignalWindowLength
        };
        ResizeSignalRings(savedWin);
        OscWindowLength = savedWin;

        OnPropertyChanged(nameof(IsOscCyclicMode));
        OnPropertyChanged(nameof(IsOscScrollMode));
        OnPropertyChanged(nameof(IsOscVoltsUnit));
        OnPropertyChanged(nameof(IsOscCountsUnit));
        OnPropertyChanged(nameof(IsOscAcCoupling));
        OnPropertyChanged(nameof(IsOscDcCoupling));
        OnPropertyChanged(nameof(IsOscAutoScale));
        OnPropertyChanged(nameof(IsOscWindow512));
        OnPropertyChanged(nameof(IsOscWindow1024));
        OnPropertyChanged(nameof(IsOscWindow2048));
        OnPropertyChanged(nameof(IsOscWindow4096));

        SpecDisplayMode = SpectrumSettingsHelper.ParseDisplayMode(s.SpecDisplayMode);
        SpecSignalSource = SpectrumSettingsHelper.ParseSignalSource(s.SpecSignalSource);
        SpecPalette = SpectrumSettingsHelper.ParsePalette(s.SpecPalette);
        SpecFftSize = SpectrumSettingsHelper.NormalizeFftSize(s.SpecFftSize > 0 ? s.SpecFftSize : SpectrumSettingsHelper.DefaultFftSize);
        SpecMaxFreqHz = SpectrumSettingsHelper.NormalizeMaxFreqHz(s.SpecMaxFreqHz);
        SpecFloorDb = SpectrumSettingsHelper.NormalizeFloorDb(s.SpecFloorDb < -1.0 ? s.SpecFloorDb : SpectrumSettingsHelper.DefaultFloorDb);
        SpecHistoryRows = SpectrumSettingsHelper.NormalizeHistoryRows(s.SpecHistoryRows > 0 ? s.SpecHistoryRows : SpectrumSettingsHelper.DefaultHistoryRows);
        SpecShowGrid = s.SpecShowGrid;
        SpecPeakHold = s.SpecPeakHold;
        NotifySpectrumSelectionFlags();

        ToolfaceChannelFilter = ToolfaceSettingsHelper.ParseChannelFilter(s.ToolfaceChannelFilter);
        ToolfaceAngleFormat = ToolfaceSettingsHelper.ParseAngleFormat(s.ToolfaceAngleFormat);
        ToolfaceHistoryLength = ToolfaceSettingsHelper.NormalizeHistoryLength(s.ToolfaceHistoryLength);
        ToolfaceHistoryMatchChannel = s.ToolfaceHistoryMatchChannel;
        ToolfaceTargetEnabled = s.ToolfaceTargetEnabled;
        ToolfaceTargetDeg = ToolfaceSettingsHelper.NormalizeAngle360(s.ToolfaceTargetDeg);
        ToolfaceToleranceDeg = ToolfaceSettingsHelper.NormalizeToleranceDeg(s.ToolfaceToleranceDeg);
        ToolfaceShowCrosshairs = s.ToolfaceShowCrosshairs;
        ToolfaceShowMetrics = s.ToolfaceShowMetrics;
        ToolfaceIgnoreLowRel = s.ToolfaceIgnoreLowRel;

        ApplySavedProjectAndDepthSettings(s);
        ApplySavedGatewaySettings(s);
    }

    public bool IsSurveyTablePanelOpen
    {
        get => _dockFactory.IsPanelOpen("SurveyTableDoc");
        set => SetPanelOpen("SurveyTableDoc", value);
    }

    public bool IsLogChartPanelOpen
    {
        get => _dockFactory.IsPanelOpen("LogChartDoc");
        set => SetPanelOpen("LogChartDoc", value);
    }

    public bool IsWitsmlProjectPanelOpen
    {
        get => _dockFactory.IsPanelOpen("WitsmlProjectDoc");
        set => SetPanelOpen("WitsmlProjectDoc", value);
    }

    public bool IsEventLogPanelOpen
    {
        get => _dockFactory.IsPanelOpen("EventLogDoc");
        set => SetPanelOpen("EventLogDoc", value);
    }

    public bool IsOscilloscopePanelOpen
    {
        get => _dockFactory.IsPanelOpen("OscilloscopeDoc");
        set => SetPanelOpen("OscilloscopeDoc", value);
    }

    public bool IsSpectrumPanelOpen
    {
        get => _dockFactory.IsPanelOpen("SpectrumDoc");
        set => SetPanelOpen("SpectrumDoc", value);
    }

    public bool IsSyncCorrelationPanelOpen
    {
        get => _dockFactory.IsPanelOpen("SyncCorrelationDoc");
        set => SetPanelOpen("SyncCorrelationDoc", value);
    }

    public bool IsCorrelationPanelOpen
    {
        get => _dockFactory.IsPanelOpen("CorrelationDoc");
        set => SetPanelOpen("CorrelationDoc", value);
    }

    public bool IsToolfacePanelOpen
    {
        get => _dockFactory.IsPanelOpen("ToolfaceTool");
        set => SetPanelOpen("ToolfaceTool", value);
    }

    public bool IsUsoControlPanelOpen
    {
        get => _dockFactory.IsPanelOpen("UsoControlTool");
        set => SetPanelOpen("UsoControlTool", value);
    }

    public bool IsInclinometryPanelOpen
    {
        get => _dockFactory.IsPanelOpen("InclinometryTool");
        set => SetPanelOpen("InclinometryTool", value);
    }

    public bool IsVectorsPanelOpen
    {
        get => _dockFactory.IsPanelOpen("VectorsTool");
        set => SetPanelOpen("VectorsTool", value);
    }

    private bool _isUpdatingPanelOpenState;

    public void SetPanelOpen(string panelId, bool isOpen)
    {
        if (string.IsNullOrWhiteSpace(panelId) || _isUpdatingPanelOpenState)
            return;

        if (_dockFactory.IsPanelOpen(panelId) == isOpen)
            return;

        _isUpdatingPanelOpenState = true;
        try
        {
            _dockFactory.SetPanelOpen(panelId, isOpen);
        }
        finally
        {
            _isUpdatingPanelOpenState = false;
        }

        NotifyPanelOpenFlags();
    }

    [RelayCommand]
    private void ShowAllPanels()
    {
        _dockFactory.ShowAllClosedPanels();
        NotifyPanelOpenFlags();
    }

    private void OnDockPanelsStateChanged()
    {
        if (!_isUpdatingPanelOpenState)
        {
            NotifyPanelOpenFlags();
        }
        SaveSettingsIfReady();
    }

    private void NotifyPanelOpenFlags()
    {
        OnPropertyChanged(nameof(IsSurveyTablePanelOpen));
        OnPropertyChanged(nameof(IsTrajectoryPanelOpen));
        OnPropertyChanged(nameof(IsCurrentMeasurementsPanelOpen));
        OnPropertyChanged(nameof(IsLogChartPanelOpen));
        OnPropertyChanged(nameof(IsWitsmlProjectPanelOpen));
        OnPropertyChanged(nameof(IsEventLogPanelOpen));
        OnPropertyChanged(nameof(IsOscilloscopePanelOpen));
        OnPropertyChanged(nameof(IsSpectrumPanelOpen));
        OnPropertyChanged(nameof(IsSyncCorrelationPanelOpen));
        OnPropertyChanged(nameof(IsCorrelationPanelOpen));
        OnPropertyChanged(nameof(IsToolfacePanelOpen));
        OnPropertyChanged(nameof(IsUsoControlPanelOpen));
        OnPropertyChanged(nameof(IsInclinometryPanelOpen));
        OnPropertyChanged(nameof(IsVectorsPanelOpen));
    }

    [RelayCommand]
    private void ActivatePanel(string? panelId)
    {
        if (!string.IsNullOrWhiteSpace(panelId))
        {
            _dockFactory.TryActivatePanel(panelId);
        }
    }

    [RelayCommand]
    private void ForceReinitUso()
    {
        _isUsoNotFoundIdle = false;
        _lastUsoNotFoundDetails = null;
        _forceReinitRequested = true;
        WakeSupervisor();
        StatusBanner = "Принудительный поиск и переинициализация УСО32...";
    }

    [RelayCommand]
    private async Task RecalibrateUsoAsync()
    {
        IDspEngineClient? eng = _engine;
        if (eng is null || !IsUsoV2Active)
        {
            StatusBanner = "Самокалибровка доступна только в режиме УСО32 V2.";
            return;
        }
        StatusBanner = "Выполняется калибровка АЦП...";
        DspStatusCode rc;
        try
        {
            rc = await Task.Run(() => eng.RecalibrateUso());
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        StatusBanner = rc == DspStatusCode.Ok
            ? "Калибровка АЦП выполнена успешно."
            : $"Ошибка калибровки УСО32 ({rc}).";
    }

    [RelayCommand]
    private async Task ResetUsoAdcAsync()
    {
        IDspEngineClient? eng = _engine;
        if (eng is null || !IsUsoV2Active)
        {
            ForceReinitUso();
            return;
        }
        StatusBanner = "Сброс АЦП...";
        DspStatusCode rc;
        try
        {
            rc = await Task.Run(() => eng.ResetUsoAdc());
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        StatusBanner = rc == DspStatusCode.Ok
            ? "Сброс АЦП выполнен — перезапуск потока..."
            : $"Ошибка сброса АЦП ({rc}) — переинициализация...";
        _forceReinitRequested = true;
        WakeSupervisor();
    }

    [RelayCommand]
    private void SetGain(string? gainStr)
    {
        if (int.TryParse(gainStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int gain))
        {
            GainIndex = Math.Clamp(gain, 0, 5);
        }
    }

    [RelayCommand]
    private void SetCarrierFreq(string? freqStr)
    {
        if (double.TryParse(freqStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double freq))
            CarrierFreqHz = freq;
    }

    [RelayCommand]
    private void SetCodebook(string? ncodStr)
    {
        if (int.TryParse(ncodStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ncod))
            Ncod = ncod == 1 ? 1 : 0;
    }

    [RelayCommand]
    private void CancelSync()
    {
        IDspEngineClient? eng = _engine;
        if (eng is null)
        {
            StatusBanner = "Движок ЦОС не активен.";
            return;
        }

        DspStatusCode rc;
        SpSearchStatusSnapshot? updated;
        try
        {
            rc = eng.CancelSync();
            updated = eng.GetSpSearchStatus();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _dispatchToUi(() =>
        {
            LockedProfile = null;
            ClearSyncDependentVectorsAndCodes();
            ApplySpSearchStatus(updated);
            StatusBanner = rc == DspStatusCode.Ok
                ? "Синхронизация отменена (текущая гипотеза временно исключена)."
                : $"Отмена синхронизации недоступна ({rc}).";
        });
    }

    [RelayCommand]
    private void ResetSpHistory()
    {
        IDspEngineClient? eng = _engine;
        if (eng is null)
        {
            StatusBanner = "Движок ЦОС не активен.";
            return;
        }

        DspStatusCode rc;
        SpSearchStatusSnapshot? updated;
        try
        {
            rc = eng.ResetSpHistory();
            updated = eng.GetSpSearchStatus();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _dispatchToUi(() =>
        {
            _lastSpLockCount = 0;
            LockedProfile = null;
            SyncCorrHistory = Array.Empty<int>();
            ClearSyncDependentVectorsAndCodes();
            ApplySpSearchStatus(updated);
            StatusBanner = rc == DspStatusCode.Ok
                ? "История накопления СП полностью сброшена."
                : $"Сброс истории СП недоступен ({rc}).";
        });
    }

    [RelayCommand]
    private void ExitApplication() => RequestExit?.Invoke();

    /// <summary>
    /// Manually pumps one synchronous signal/plot flush (used both by 30 FPS UI timer and headless unit tests).
    /// </summary>
    public void FlushPlotsToUi()
    {
        double[]? rawSnap = null;
        double[]? firSnap = null;
        double[]? fftLinearSnap = null;
        bool overflow = false;
        long totalSamples = 0;
        int validCount = 0;
        int writeIdx = 0;
        bool hasSignal = false;
        bool hasSpecSignal = false;
        bool appendSpectrogramSlice = false;
        bool isCyclic = OscSweepMode == OscilloscopeSweepMode.Cyclic;
        bool isFrozen = OscIsFrozen;
        bool specFrozen = SpecIsFrozen;
        int fftSize = SpectrumSettingsHelper.NormalizeFftSize(SpecFftSize);
        bool useRawForSpec = SpecSignalSource == SpectrumSignalSource.Raw;

        lock (_signalLock)
        {
            if (_signalDirty)
            {
                _signalDirty = false;
                hasSignal = true;

                int ringLen = _rawRing.Length;
                validCount = _ringFilled;
                writeIdx = _ringHead;
                overflow = _latestOverflow;
                totalSamples = _totalSamples;

                if (!isFrozen)
                {
                    rawSnap = new double[ringLen];
                    firSnap = new double[ringLen];

                    if (isCyclic)
                    {
                        // Stationary cyclic buffer: new samples overwrite at _ringHead without scrolling
                        Array.Copy(_rawRing, 0, rawSnap, 0, ringLen);
                        Array.Copy(_firRing, 0, firSnap, 0, ringLen);
                    }
                    else
                    {
                        // Scrolling chronological ribbon (oldest -> newest)
                        int tailLen = ringLen - _ringHead;
                        Array.Copy(_rawRing, _ringHead, rawSnap, 0, tailLen);
                        Array.Copy(_rawRing, 0, rawSnap, tailLen, _ringHead);
                        Array.Copy(_firRing, _ringHead, firSnap, 0, tailLen);
                        Array.Copy(_firRing, 0, firSnap, tailLen, _ringHead);
                    }
                }
            }

            if (_specDirty && !specFrozen)
            {
                _specDirty = false;
                appendSpectrogramSlice = _specNewSamplesArrived;
                _specNewSamplesArrived = false;
                hasSpecSignal = true;
                totalSamples = _totalSamples;

                int specLen = _specFirRing.Length;
                int fftCount = Math.Min(_specRingFilled, fftSize);
                if (fftCount >= 64)
                {
                    double[] srcRing = useRawForSpec ? _specRawRing : _specFirRing;
                    fftLinearSnap = new double[fftCount];
                    int start = (_specRingHead - fftCount + specLen) % specLen;
                    int firstPart = Math.Min(fftCount, specLen - start);
                    Array.Copy(srcRing, start, fftLinearSnap, 0, firstPart);
                    int secondPart = fftCount - firstPart;
                    if (secondPart > 0)
                        Array.Copy(srcRing, 0, fftLinearSnap, firstPart, secondPart);
                }
            }
        }

        SyncCorrTraceSnapshot? spTrace = null;
        SpSearchStatusSnapshot? spStatus = null;
        int[]? accumProfilePct = null;
        IDspEngineClient? eng = _engine;
        if (eng is not null)
        {
            try
            {
                spTrace = eng.GetSyncCorrTrace(4096);
                spStatus = eng.GetSpSearchStatus();
                if (spTrace?.LockedProfile is null && spStatus is { HasActiveHypothesis: true })
                {
                    accumProfilePct = ConvertAccumProfileToSignedPct(eng.GetAccumProfile());
                }
            }
            catch (ObjectDisposedException)
            {
                spTrace = null;
                spStatus = null;
                accumProfilePct = null;
            }
        }

        bool hasToolfaceClock = Volatile.Read(ref _hasToolfaceClockWork) != 0;
        if (!hasSignal && !hasSpecSignal && spTrace is null && spStatus is null && !hasToolfaceClock)
            return;

        SpectrumSnapshot? spec = null;
        SpectrogramSlice? nextSlice = null;
        if (fftLinearSnap is { Length: >= 64 })
        {
            double fsForFft = ActiveSampleRateHz > 1.0 ? ActiveSampleRateHz : 250.0;
            spec = SignalAnalyzer.ComputeSpectrum(fftLinearSnap, fsForFft, fftSize);
            if (appendSpectrogramSlice)
            {
                float[] rowDb = new float[spec.MagnitudesDb.Length];
                for (int i = 0; i < rowDb.Length; i++)
                    rowDb[i] = (float)spec.MagnitudesDb[i];
                nextSlice = new SpectrogramSlice(spec.SampleRateHz, rowDb, totalSamples / fsForFft);
            }
        }

        int spPeak = 0;
        if (spTrace is { TraceSignedPct.Length: > 0 })
        {
            foreach (int v in spTrace.TraceSignedPct)
            {
                int a = Math.Abs(v);
                if (a > spPeak) spPeak = a;
            }
        }

        _dispatchToUi(() =>
        {
            if (hasSignal)
            {
                if (!isFrozen && rawSnap is not null && firSnap is not null)
                {
                    OscRawSamples = rawSnap;
                    OscFilteredSamples = firSnap;
                    OscSweepWriteIndex = writeIdx;
                    OscSweepFilledCount = validCount;
                }
                AdcOverflowFlag = overflow;
                TotalSamplesReceived = totalSamples;
            }

            if (spec is not null && !SpecIsFrozen)
            {
                LatestSpectrum = spec;

                if (SpecPeakHold)
                {
                    if (_specPeakHoldBuf is null ||
                        _specPeakHoldBuf.Length != spec.MagnitudesDb.Length ||
                        Math.Abs(_specPeakHoldSampleRateHz - spec.SampleRateHz) > 0.1)
                    {
                        _specPeakHoldBuf = (double[])spec.MagnitudesDb.Clone();
                        _specPeakHoldSampleRateHz = spec.SampleRateHz;
                    }
                    else
                    {
                        for (int i = 0; i < _specPeakHoldBuf.Length; i++)
                        {
                            if (spec.MagnitudesDb[i] > _specPeakHoldBuf[i])
                                _specPeakHoldBuf[i] = spec.MagnitudesDb[i];
                        }
                    }
                    SpectrumPeakHoldDb = (double[])_specPeakHoldBuf.Clone();
                }

                if (nextSlice is not null)
                {
                    _spectrogramSlices.Add(nextSlice);
                    int maxRows = SpectrumSettingsHelper.NormalizeHistoryRows(SpecHistoryRows);
                    if (_spectrogramSlices.Count > maxRows)
                    {
                        _spectrogramSlices.RemoveRange(0, _spectrogramSlices.Count - maxRows);
                    }
                    SpectrogramHistory = _spectrogramSlices.ToArray();
                }
            }

            if (spTrace is not null)
            {
                SyncWindowPoints = spTrace.WindowPoints;
                LockedProfile = spTrace.LockedProfile ?? accumProfilePct;
                LiveSyncCorrTrace = spTrace.TraceSignedPct;
                LiveSyncCorrSignedPct = spTrace.LiveSignedPct;
                LiveSyncPeakPct = spPeak;

                if (spTrace.LockCount > _lastSpLockCount && spTrace.LastLockedPct > 0)
                {
                    _lastSpLockCount = spTrace.LockCount;
                    SyncCorrPct = spTrace.LastLockedPct;
                    var syncHist = new List<int>(SyncCorrHistory) { spTrace.LastLockedPct };
                    while (syncHist.Count > MaxSyncHistory)
                        syncHist.RemoveAt(0);
                    SyncCorrHistory = syncHist;
                }
            }
            else if (accumProfilePct is not null)
            {
                LockedProfile = accumProfilePct;
            }

            if (spStatus is not null)
            {
                ApplySpSearchStatus(spStatus);
            }

            if (hasToolfaceClock)
            {
                UpdateToolfaceElapsedAndTrail();
            }
        });
    }

    private void StartPlotRefreshTimer()
    {
        if (Application.Current is null)
            return;

        _uiPlotTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) => FlushPlotsToUi());
        _uiPlotTimer.Start();
    }

    /// <summary>
    /// Scans COM/ttyUSB ports, opens the detected USO32, and restarts the live stream on a fault.
    /// </summary>
    private async Task RunAutoSupervisorAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunUso32SessionAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (DllNotFoundException)
            {
                _dispatchToUi(() =>
                {
                    IsConnected = false;
                    ModeBadge = "НЕТ DLL";
                    DetectedUsoLabel = "DspCore.dll не найдена";
                    StatusBanner = "Не найдена нативная библиотека DspCore.dll / libDspCore.so";
                });
                await Task.Delay(2500, ct);
            }
            catch (Exception ex)
            {
                _dispatchToUi(() =>
                {
                    IsConnected = false;
                    StatusBanner = $"Сбой диспетчера УСО32: {ex.Message} — повтор через 1 с...";
                });
                await Task.Delay(1000, ct);
            }
        }
    }

    private async Task RunUso32SessionAsync(CancellationToken ct)
    {
        bool forceReinit = _forceReinitRequested;
        _forceReinitRequested = false;
        if (forceReinit)
        {
            _isUsoNotFoundIdle = false;
            _lastUsoNotFoundDetails = null;
        }

        if (!_isUsoNotFoundIdle)
        {
            DisposeEngine();
            ResetSignalBuffers();

            _dispatchToUi(() =>
            {
                IsConnected = false;
                IsUsoV2Active = false;
                ModeBadge = "ПОИСК УСО32";
                DetectedUsoLabel = "Поиск УСО32...";
                StatusBanner = "Поиск УСО32 по COM-портам...";
            });
        }

        UsoProbeResult probe = _usoScanner();
        if (!probe.Detected || string.IsNullOrEmpty(probe.PortName))
        {
            string details = string.IsNullOrWhiteSpace(probe.Diagnostics)
                ? "порты не ответили"
                : probe.Diagnostics;

            bool shouldUpdateText = !_isUsoNotFoundIdle ||
                                    !string.Equals(details, _lastUsoNotFoundDetails, StringComparison.Ordinal);
            _isUsoNotFoundIdle = true;
            _lastUsoNotFoundDetails = details;

            if (shouldUpdateText)
            {
                _dispatchToUi(() =>
                {
                    IsConnected = false;
                    IsUsoV2Active = false;
                    ModeBadge = "НЕТ УСО32";
                    DetectedUsoLabel = $"Нет УСО32 ({details})";
                    StatusBanner = $"УСО32 не найдено ({details}) — ожидание подключения...";
                });
            }

            await DelayWithWakeupAsync(1500, ct);
            return;
        }

        _isUsoNotFoundIdle = false;
        _lastUsoNotFoundDetails = null;

        DspSettings cfg = BuildLiveSettings(probe.PortName);
        if (!TryStartEngine(cfg, out DspStatusCode startRc))
        {
            _dispatchToUi(() =>
            {
                ReinitCount++;
                DetectedUsoLabel = $"{probe.PortName} (ошибка {startRc})";
                StatusBanner = $"Ошибка инициализации УСО32 #{probe.UsoId} на {probe.PortName} ({startRc}) — повтор...";
            });
            await DelayWithWakeupAsync(1000, ct);
            return;
        }

        _lastSampleTickMs = Environment.TickCount64;
        UsoRuntimeInfo? info = _engine?.GetUsoInfo();
        double negotiatedFs = (info is not null && info.ActiveSampleRateHz > 1.0) ? info.ActiveSampleRateHz : 250.0;
        bool v2 = info?.IsV2 == true;
        string protoLabel = FormatProtocolLabel(info, negotiatedFs);

        _dispatchToUi(() =>
        {
            ApplyHardwareAdcProfile(v2, info?.AdcClockHz ?? 0u, negotiatedFs);
            if (info is not null)
                ApplyActiveHardwareGain(info.ActiveGainIndex);
            IsConnected = true;
            IsUsoV2Active = v2;
            ActiveSampleRateHz = negotiatedFs;
            ActiveProtocolLabel = protoLabel;
            DetectedPort = probe.PortName;
            DetectedUsoId = probe.UsoId;
            DetectedUsoLabel = $"{probe.PortName} (УСО32 #{probe.UsoId})";
            ModeBadge = v2 ? FormatUsoV2Badge(info!.FirmwareVersionText) : "УСО32 Legacy";
            StepH = _engine?.CurrentStepH ?? StepH;
            StatusBanner = v2
                ? $"УСО32 #{probe.UsoId} V2 ({info!.FirmwareVersionText}) на {probe.PortName} • {negotiatedFs:0.#} Гц"
                : $"УСО32 #{probe.UsoId} на {probe.PortName} • {negotiatedFs:0.#} Гц";
        });

        // Watchdog loop: monitor hardware stream health, reflect live Fs/StepH changes & poll V2 diagnostics
        int diagTick = 0;
        while (!ct.IsCancellationRequested && !_forceReinitRequested)
        {
            await WaitWakeupOrDelayAsync(300, ct);
            if (ct.IsCancellationRequested || _forceReinitRequested)
                break;

            bool engineAlive = _engine is not null && _engine.IsRunning;
            long silenceMs = Environment.TickCount64 - Interlocked.Read(ref _lastSampleTickMs);

            if (!engineAlive || silenceMs > StreamWatchdogTimeoutMs)
            {
                _dispatchToUi(() =>
                {
                    IsConnected = false;
                    IsUsoV2Active = false;
                    ReinitCount++;
                    ModeBadge = "ПЕРЕИНИЦИАЛИЗАЦИЯ";
                    StatusBanner = $"Потеря потока данных с {probe.PortName} ({silenceMs} мс) — переинициализация УСО32...";
                });
                DisposeEngine();
                await DelayWithWakeupAsync(800, ct);
                return;
            }

            if (_engine is not null)
            {
                if (++diagTick >= 6)
                {
                    diagTick = 0;
                    if (v2) _engine.RefreshUsoDiagnostics();
                }

                UsoRuntimeInfo? liveInfo = _engine.GetUsoInfo();
                double curH = _engine.CurrentStepH;
                if (liveInfo is not null)
                {
                    double liveFs = liveInfo.ActiveSampleRateHz > 1.0 ? liveInfo.ActiveSampleRateHz : ActiveSampleRateHz;
                    string liveProto = FormatProtocolLabel(liveInfo, liveFs);
                    string diagLine = liveInfo.IsV2
                        ? $"Пакеты: {liveInfo.RxPackets} • Ошибки: {liveInfo.CrcErrors} • Пропуски: {liveInfo.DroppedSamples}"
                        : $"Пакеты: {liveInfo.RxPackets} • {liveFs:0.#} Гц";
                    _dispatchToUi(() =>
                    {
                        IsUsoV2Active = liveInfo.IsV2;
                        if (liveInfo.IsV2 && ModeBadge.StartsWith("УСО32", StringComparison.Ordinal))
                            ModeBadge = FormatUsoV2Badge(liveInfo.FirmwareVersionText);
                        ApplyActiveHardwareGain(liveInfo.ActiveGainIndex);
                        UsoDiagSummary = diagLine;
                        ActiveSampleRateHz = liveFs;
                        ActiveProtocolLabel = liveProto;
                        StepH = curH;
                    });
                }
            }
        }
    }

    public static string FormatUsoV2Badge(string? firmwareVersion) =>
        string.IsNullOrWhiteSpace(firmwareVersion)
            ? "УСО32 V2"
            : $"УСО32 V2 ({firmwareVersion})";

    public static string FormatProtocolLabel(UsoRuntimeInfo? info, double sampleRateHz)
    {
        if (info?.IsV2 != true)
            return $"Legacy • {sampleRateHz:0.#} Гц";
        return info.IsFixedWorkingProfile
            ? $"V2 ({info.FirmwareVersionText}) • {sampleRateHz:0.#} Гц • фильтр ПК"
            : $"V2 ({info.FirmwareVersionText}) • {sampleRateHz:0.#} Гц";
    }

    public static string FormatSpSearchState(DspSpSearchState state) => state switch
    {
        DspSpSearchState.Search => "Поиск",
        DspSpSearchState.Candidate => "Кандидат",
        DspSpSearchState.Verifying => "Проверка",
        DspSpSearchState.Tracking => "Сопровождение",
        DspSpSearchState.Recovery => "Восстановление",
        _ => "Поиск"
    };

    public static string FormatSpBranch(DspSpBranch branch) => branch switch
    {
        DspSpBranch.Fast => "Быстрая",
        DspSpBranch.Accum => "Накопление",
        DspSpBranch.FrameMax => "Максимум за кадр",
        DspSpBranch.Pair => "Две СП",
        _ => "—"
    };

    public static string FormatSpRejectReason(DspSpRejectReason reason) => reason switch
    {
        DspSpRejectReason.BadCodes => "Превышен лимит плохих кодов",
        DspSpRejectReason.VerifyFailed => "Проверка гипотезы не подтверждена",
        DspSpRejectReason.ManualCancel => "Отмена оператором (гипотеза исключена)",
        DspSpRejectReason.Outlier => "Отсеян одиночный выброс",
        DspSpRejectReason.SignalLost => "Потеря подтверждения СП",
        DspSpRejectReason.GapReset => "Сброс истории из-за разрыва потока",
        _ => string.Empty
    };

    public static string FormatSpHistorySummary(SpSearchStatusSnapshot st)
    {
        string baseSpan = st.SpanFrames > st.UsableFrames
            ? $"{st.UsableFrames} / {st.SpanFrames} кадр."
            : $"{st.UsableFrames} кадр.";

        string verifyPart = st.State == DspSpSearchState.Verifying
            ? $" • +{st.VerifyHits}/-{st.VerifyMisses}"
            : string.Empty;

        string polPart = string.Empty;
        if (st.Polarity != 0 && st.State != DspSpSearchState.Search)
        {
            polPart = st.Polarity > 0 ? " • пол. +" : " • пол. −";
            if (Math.Abs(st.ChannelPhaseDeg) >= 0.5)
            {
                polPart += string.Create(CultureInfo.InvariantCulture, $" (φ {st.ChannelPhaseDeg:+0;-0;0}°)");
            }
        }

        return baseSpan + verifyPart + polPart;
    }

    public static string FormatSpPeriodSummary(SpSearchStatusSnapshot st)
    {
        double period = st.EstimatedPeriodSec > 0.0 ? st.EstimatedPeriodSec : st.NominalPeriodSec;
        if (period <= 0.0)
            return "—";

        string drift = string.Create(CultureInfo.InvariantCulture, $"{st.DriftPpm:+0;-0;0} ppm");
        string frozen = st.PeriodFrozen ? " [заморожен]" : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{period:0.000} с ({drift}){frozen}");
    }

    public static string FormatSpQualitySummary(SpSearchStatusSnapshot st)
    {
        if (st.ProfileZScore <= 0.0 && st.ProfileCosine <= 0.0)
            return "Z: — • Форма: —";

        string zPart = string.Create(CultureInfo.InvariantCulture, $"Z: {st.ProfileZScore:0.0}");
        string cosPart = string.Create(CultureInfo.InvariantCulture, $"Форма: {st.ProfileCosine:0.00}");
        if (st.CompetitorRatio > 0.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{zPart} • {cosPart} • Отрыв: {st.CompetitorRatio:0.0}×");
        }
        return $"{zPart} • {cosPart}";
    }

    public static string FormatSpHeaderBadge(SpSearchStatusSnapshot st)
    {
        string state = FormatSpSearchState(st.State);
        if (st.State == DspSpSearchState.Search)
        {
            return st.UsableFrames > 0 ? $"{state} ({st.UsableFrames} к.)" : state;
        }

        string branch = st.ActiveBranch != DspSpBranch.None ? $" • {FormatSpBranch(st.ActiveBranch)}" : string.Empty;
        string frozen = st.PeriodFrozen ? " • T фикс." : string.Empty;
        return $"{state}{branch}{frozen}";
    }

    public static int[]? ConvertAccumProfileToSignedPct(double[]? accum)
    {
        if (accum is not { Length: 53 })
            return null;

        int[] result = new int[53];
        bool anyNonZero = false;
        for (int i = 0; i < 53; i++)
        {
            int pct = Math.Clamp((int)Math.Round(accum[i] * 100.0, MidpointRounding.AwayFromZero), -100, 100);
            result[i] = pct;
            if (pct != 0)
                anyNonZero = true;
        }
        return anyNonZero ? result : null;
    }

    private void ClearSyncDependentVectorsAndCodes()
    {
        ResetCurrentMeasurementService();
        ResetGeneratorRpm("Нет подтверждённой синхронизации СП; ожидание оборотов генератора.");
        if (DecodedVectors.Count > 0)
            DecodedVectors.Clear();
        LatestCodeScoresPct = null;
        LatestWinningCode5Bit = -1;
    }

    private static string BuildSyncLostStatusMessage(DspSpSearchState state, string rejectReason)
    {
        string stage = state switch
        {
            DspSpSearchState.Recovery => "восстановление СП...",
            DspSpSearchState.Verifying => "проверка гипотезы СП...",
            DspSpSearchState.Candidate => "кандидат СП...",
            _ => "поиск СП..."
        };
        return string.IsNullOrEmpty(rejectReason)
            ? $"Синхронизация СП потеряна — {stage}"
            : $"Синхронизация СП потеряна ({rejectReason}) — {stage}";
    }

    private void ApplySpSearchStatus(SpSearchStatusSnapshot? status)
    {
        if (status is null)
        {
            bool wasTracking = _wasSpTracking;
            _wasSpTracking = false;
            SpSearchState = DspSpSearchState.Search;
            SpSearchStateLabel = "Поиск";
            SpSearchBranchLabel = "—";
            SpHistorySummary = "0 кадр.";
            SpPeriodSummary = "—";
            SpQualitySummary = "Z: — • Форма: —";
            SpRejectReasonLabel = string.Empty;
            HasSpRejectReason = false;
            IsSpPeriodFrozen = false;
            SpHeaderBadge = string.Empty;
            IsSpSynchronized = false;
            if (wasTracking)
            {
                ClearSyncDependentVectorsAndCodes();
                IsSpSyncLost = true;
            }
            ShowVectorsEmptyState = DecodedVectors.Count == 0;
            VectorsStatusMessage = IsSpSyncLost
                ? "Синхронизация СП потеряна — поиск СП..."
                : "Ожидание синхронизации СП...";
            return;
        }

        if (status.EstimatedPeriodSec > 0.5 && double.IsFinite(status.EstimatedPeriodSec))
            _lastSpPeriodSec = status.EstimatedPeriodSec;
        else if (status.NominalPeriodSec > 0.5 && double.IsFinite(status.NominalPeriodSec))
            _lastSpPeriodSec = status.NominalPeriodSec;

        SpSearchState = status.State;
        SpSearchStateLabel = FormatSpSearchState(status.State);
        SpSearchBranchLabel = FormatSpBranch(status.ActiveBranch);
        SpHistorySummary = FormatSpHistorySummary(status);
        SpPeriodSummary = FormatSpPeriodSummary(status);
        SpQualitySummary = FormatSpQualitySummary(status);
        string reject = status.State == DspSpSearchState.Tracking
            ? string.Empty
            : FormatSpRejectReason(status.LastRejectReason);
        SpRejectReasonLabel = reject;
        HasSpRejectReason = !string.IsNullOrEmpty(reject);
        IsSpPeriodFrozen = status.PeriodFrozen;
        SpHeaderBadge = FormatSpHeaderBadge(status);

        bool isTracking = status.State == DspSpSearchState.Tracking;
        if (isTracking)
        {
            _wasSpTracking = true;
            _hadSpSyncInSession = true;
            IsSpSynchronized = true;
            IsSpSyncLost = false;
            ShowVectorsEmptyState = DecodedVectors.Count == 0;
            VectorsStatusMessage = DecodedVectors.Count == 0 ? "Ожидание первого вектора..." : string.Empty;
        }
        else
        {
            bool justLost = _wasSpTracking;
            bool lostByReason = status.State == DspSpSearchState.Recovery
                || status.LastRejectReason is DspSpRejectReason.SignalLost
                    or DspSpRejectReason.BadCodes
                    or DspSpRejectReason.ManualCancel
                    or DspSpRejectReason.Outlier
                    or DspSpRejectReason.GapReset;
            _wasSpTracking = false;
            IsSpSynchronized = false;
            bool syncLost = _hadSpSyncInSession || lostByReason;
            IsSpSyncLost = syncLost;

            if (justLost || lostByReason)
            {
                ClearSyncDependentVectorsAndCodes();
            }

            ShowVectorsEmptyState = DecodedVectors.Count == 0;
            VectorsStatusMessage = syncLost
                ? BuildSyncLostStatusMessage(status.State, reject)
                : status.State switch
                {
                    DspSpSearchState.Verifying => "Проверка синхронизации СП...",
                    DspSpSearchState.Candidate => "Найден кандидат СП — ожидание захвата...",
                    _ => "Ожидание синхронизации СП..."
                };
        }
    }

    private void WakeSupervisor()
    {
        try
        {
            if (_wakeupSignal.CurrentCount == 0)
                _wakeupSignal.Release();
        }
        catch (ObjectDisposedException)
        {
            // Ignored during shutdown
        }
    }

    private async Task WaitWakeupOrDelayAsync(int timeoutMs, CancellationToken ct)
    {
        try
        {
            await _wakeupSignal.WaitAsync(timeoutMs, ct);
        }
        catch (ObjectDisposedException)
        {
            // Ignored during shutdown
        }
    }

    private async Task DelayWithWakeupAsync(int totalMs, CancellationToken ct)
    {
        if (_forceReinitRequested) return;
        await WaitWakeupOrDelayAsync(totalMs, ct);
    }

    private bool TryStartEngine(DspSettings settings, out DspStatusCode status)
    {
        DisposeEngine();
        _engine = _engineFactory(settings);
        string isa = _engine.SimdIsa;
        _dispatchToUi(() => SimdIsa = isa);

        status = _engine.SetUsoV2Options(BuildUsoV2Options());
        if (status != DspStatusCode.Ok)
        {
            DisposeEngine();
            return false;
        }

        lock (_spModeLock)
        {
            status = _engine.SetFrameMaxMode(_frameMaxSearch);
        }
        if (status != DspStatusCode.Ok)
        {
            DisposeEngine();
            return false;
        }

        _engine.SetAzimuthConfig(BuildAzimuthCorrectionConfig());
        var startUtc = DateTimeOffset.UtcNow;
        PushAzimuthContextToEngine(_engine, _depthDispatcher.CurrentDepths, startUtc);
        _engine.SetRmContextConfig(BuildRmContextConfig());
        PushRmContextFrameContextToEngine(_engine, _depthDispatcher.CurrentDepths, startUtc);

        _engine.ToolfaceReceived += OnToolfaceReceived;
        _engine.VectorDecoded += OnVectorDecoded;
        _engine.FrameCompleted += OnFrameCompleted;
        _engine.SignalBlockReceived += OnSignalBlockReceived;

        status = _engine.Start();
        if (status != DspStatusCode.Ok)
        {
            DisposeEngine();
            return false;
        }
        return true;
    }

    private void ResetSignalBuffers()
    {
        lock (_signalLock)
        {
            Array.Clear(_rawRing);
            Array.Clear(_firRing);
            Array.Clear(_specRawRing);
            Array.Clear(_specFirRing);
            _ringHead = 0;
            _ringFilled = 0;
            _specRingHead = 0;
            _specRingFilled = 0;
            _totalSamples = 0;
            _latestOverflow = false;
            _signalDirty = false;
            _specDirty = false;
            _specNewSamplesArrived = false;
        }
        _lastSpLockCount = 0;
        _dispatchToUi(() =>
        {
            _spectrogramSlices.Clear();
            _specPeakHoldBuf = null;
            _specPeakHoldSampleRateHz = 0.0;
            LatestSpectrum = null;
            SpectrogramHistory = Array.Empty<SpectrogramSlice>();
            SpectrumPeakHoldDb = null;
            LockedProfile = null;
            LiveSyncCorrTrace = null;
            LiveSyncCorrSignedPct = 0;
            LiveSyncPeakPct = 0;
            _wasSpTracking = false;
            _hadSpSyncInSession = false;
            _lastSpPeriodSec = 0.0;
            IsSpSyncLost = false;
            ClearSyncDependentVectorsAndCodes();
            ClearTelemetryReliabilityState();
            ApplySpSearchStatus(null);
        });
    }

    private void ApplyLiveConfigIfRunning()
    {
        IDspEngineClient? eng = _engine;
        if (eng is null)
            return;

        try
        {
            eng.Configure(BuildLiveSettings(DetectedPort));
            eng.SetAzimuthConfig(BuildAzimuthCorrectionConfig());
            eng.SetRmContextConfig(BuildRmContextConfig());
            StepH = eng.CurrentStepH;
        }
        catch (ObjectDisposedException)
        {
            // Engine is being reinitialized by supervisor; new session will pick up updated settings.
        }
    }

    /// <summary>
    /// Adapts oscilloscope full-scale voltage (±2.048 V for USO32-2 ADS1282 with ADR392 4.096 V ref,
    /// ±2.5 V for USO32 ADS1262) and ADC filter / input mux dropdown labels to the detected board.
    /// </summary>
    public void ApplyHardwareAdcProfile(bool isV2, uint adcClockHz, double sampleRateHz)
    {
        double resolvedFs = OscilloscopeVoltageFormatter.ResolveFullScaleVolts(isV2, adcClockHz, sampleRateHz);
        bool ads1282 = Math.Abs(resolvedFs - OscilloscopeVoltageFormatter.Ads1282FullScaleVolts) < 1e-6;

        OscFullScaleVolts = resolvedFs;
        if (IsAds1282Active == ads1282)
            return;

        int currentFilterCode = SelectedAdcFilter?.FilterCode ?? 3;
        int currentMuxCode = SelectedInputMux?.MuxCode ?? 0x89;

        _suppressLiveV2Apply = true;
        try
        {
            IsAds1282Active = ads1282;
            OnPropertyChanged(nameof(AdcPathExpanderHeader));
            OnPropertyChanged(nameof(AdcFilterLabel));

            IReadOnlyList<AdcFilterOption> nextFilters = ads1282 ? Ads1282FilterOptions : Ads1262FilterOptions;
            IReadOnlyList<InputMuxOption> nextMuxes = ads1282 ? Ads1282InputMuxOptions : Ads1262InputMuxOptions;

            AdcFilterOptions = nextFilters;
            SelectedAdcFilter = nextFilters.FirstOrDefault(o => o.FilterCode == currentFilterCode) ?? nextFilters[0];

            InputMuxOptions = nextMuxes;
            SelectedInputMux = nextMuxes.FirstOrDefault(o => o.MuxCode == currentMuxCode) ?? nextMuxes[0];
        }
        finally
        {
            _suppressLiveV2Apply = false;
        }
    }

    private void ApplyV2OptionsLiveIfRunning()
    {
        if (_suppressLiveV2Apply)
            return;

        IDspEngineClient? eng = _engine;
        if (eng is null)
            return;

        try
        {
            eng.SetUsoV2Options(BuildUsoV2Options());
            if (IsUsoV2Active)
            {
                StatusBanner = "Применение параметров тракта УСО32...";
            }
        }
        catch (ObjectDisposedException)
        {
            // Engine is being reinitialized by supervisor; new session will pick up updated V2 options.
        }
    }

    private void TryQueryNativeIsa()
    {
        try
        {
            SimdIsa = DspNativeMethods.GetSimdIsa();
        }
        catch
        {
            SimdIsa = "N/A";
        }
    }

    private double GetNominalToolfaceCadenceSec()
    {
        DspFrameFormat format = SelectedFormat?.Format ?? DspFrameFormat.StdGk;
        double? knownPeriod = _lastSpPeriodSec > 0.5 ? _lastSpPeriodSec : null;
        return ToolfaceSettingsHelper.EstimateNominalOtkIntervalSec(format, CarrierFreqHz, knownPeriod);
    }

    private double GetEffectiveToolfaceCadenceSec()
    {
        if (_measuredToolfaceCadenceSec > 0.05 && double.IsFinite(_measuredToolfaceCadenceSec))
            return Math.Clamp(_measuredToolfaceCadenceSec, 0.1, 300.0);
        return GetNominalToolfaceCadenceSec();
    }

    private void PublishToolfaceTrailSnapshot(int maxTrail, bool rebuildPoints)
    {
        int count = _toolfaceTrail.Count;
        if (count == 0 || maxTrail <= 0)
        {
            if (ToolfaceHistory.Count > 0)
                ToolfaceHistory = Array.Empty<ToolfaceHistoryPoint>();
            if (ToolfaceHistoryFreshness.Count > 0)
                ToolfaceHistoryFreshness = Array.Empty<double>();
            return;
        }

        if (rebuildPoints || ToolfaceHistory.Count != count)
        {
            var points = new ToolfaceHistoryPoint[count];
            for (int i = 0; i < count; i++)
                points[i] = new ToolfaceHistoryPoint(_toolfaceTrail[i].AngleDeg, _toolfaceTrail[i].Channel);
            ToolfaceHistory = points;
        }

        var freshness = new double[count];
        for (int i = 0; i < count; i++)
            freshness[i] = Math.Clamp(1.0 - (_toolfaceTrail[i].AgeSlots / maxTrail), 0.0, 1.0);
        ToolfaceHistoryFreshness = freshness;
    }

    private bool AdvanceToolfaceTrailTo(double nowSec, int maxTrail)
    {
        double prevSec = _lastToolfaceAgingClockSec ?? nowSec;
        _lastToolfaceAgingClockSec = nowSec;

        if (_toolfaceTrail.Count == 0 || maxTrail <= 0)
            return false;

        double dt = nowSec - prevSec;
        if (dt <= 0.0 || !double.IsFinite(dt))
            return false;

        double cadenceSec = GetEffectiveToolfaceCadenceSec();
        double deltaSlots = dt / cadenceSec;
        if (deltaSlots <= 0.0)
            return false;

        bool removedAny = false;
        for (int i = _toolfaceTrail.Count - 1; i >= 0; i--)
        {
            _toolfaceTrail[i].AgeSlots += deltaSlots;
            if (_toolfaceTrail[i].AgeSlots >= maxTrail)
            {
                _toolfaceTrail.RemoveAt(i);
                removedAny = true;
            }
        }

        PublishToolfaceTrailSnapshot(maxTrail, rebuildPoints: removedAny);
        return true;
    }

    private void UpdateToolfaceElapsedAndTrail()
    {
        double nowSec = _clockSeconds();
        if (_lastToolfaceReceivedClockSec.HasValue)
        {
            double elapsed = Math.Max(0.0, nowSec - _lastToolfaceReceivedClockSec.Value);
            ToolfaceElapsedSec = elapsed;
            ToolfaceElapsedText = ToolfaceSettingsHelper.FormatElapsedInterval(elapsed);
        }

        if (ToolfaceIsFrozen)
            return;

        int maxTrail = ToolfaceSettingsHelper.NormalizeHistoryLength(ToolfaceHistoryLength);
        AdvanceToolfaceTrailTo(nowSec, maxTrail);
    }

    private void OnToolfaceReceived(object? sender, ToolfaceReading reading)
    {
        // Zero-Latency (< 1 ms) dispatch directly from C++ DspCore callback thread, bypassing UI thread
        var binding = Volatile.Read(ref _toolfaceRun);
        var rawAngle = reading.AngleDeg;
        reading = reading with { AngleDeg = ToolfaceCorrection.Apply(rawAngle, binding.Offset) };
        if (double.IsFinite(reading.AngleDeg))
            PublishToolfaceZeroLatency(reading);

        _dispatchToUi(() =>
        {
            if (!ReferenceEquals(binding, Volatile.Read(ref _toolfaceRun))) return;
            ObserveToolface(reading.Channel, rawAngle, reading.AngleDeg);
            ToolfaceLatencyMs = reading.LatencyMs;
            ToolfaceUpdatesCount++;

            bool validAngle = reading.AngleDeg >= 0.0 && reading.AngleDeg <= 360.0;
            bool lowRelBlocked = ToolfaceIgnoreLowRel && reading.ReliabilityPct < DcpThreshold;
            if (validAngle && !lowRelBlocked)
            {
                _lastValidToolfaceByChannel[reading.Channel] = reading;
                _lastValidToolfaceAny = reading;
            }

            if (ToolfaceIsFrozen)
                return;

            if (!ToolfaceSettingsHelper.MatchesChannelFilter(reading.Channel, ToolfaceChannelFilter))
                return;

            if (validAngle)
            {
                if (lowRelBlocked)
                    return;

                double nowSec = _clockSeconds();
                double nominalCadence = GetNominalToolfaceCadenceSec();
                if (_lastToolfaceReceivedClockSec.HasValue)
                {
                    double dtFromLast = nowSec - _lastToolfaceReceivedClockSec.Value;
                    double maxLearnInterval = Math.Max(15.0, nominalCadence * 3.0);
                    if (dtFromLast >= 0.05 && dtFromLast <= maxLearnInterval)
                    {
                        _measuredToolfaceCadenceSec = _measuredToolfaceCadenceSec <= 0.0
                            ? dtFromLast
                            : (_measuredToolfaceCadenceSec * 0.65 + dtFromLast * 0.35);
                    }
                }
                _lastToolfaceReceivedClockSec = nowSec;
                Volatile.Write(ref _hasToolfaceClockWork, 1);
                ToolfaceElapsedSec = 0.0;
                ToolfaceElapsedText = ToolfaceSettingsHelper.FormatElapsedInterval(0.0);

                _hadValidToolfaceInCurrentFrame = true;
                IsToolfaceAngleValid = true;
                ToolfaceAngleDeg = reading.AngleDeg;
                ToolfaceReliabilityPct = reading.ReliabilityPct;
                ToolfaceChannel = reading.Channel;
                _toolfaceMinRel = reading.ReliabilityPct;
                OnPropertyChanged(nameof(IsToolfaceLowReliability));

                int maxTrail = ToolfaceSettingsHelper.NormalizeHistoryLength(ToolfaceHistoryLength);
                if (maxTrail > 0)
                {
                    AdvanceToolfaceTrailTo(nowSec, maxTrail);
                    _toolfaceTrail.Add(new ToolfaceTrailEntry
                    {
                        AngleDeg = reading.AngleDeg,
                        Channel = reading.Channel,
                        AgeSlots = 0.0
                    });
                    while (_toolfaceTrail.Count > maxTrail)
                        _toolfaceTrail.RemoveAt(0);
                    PublishToolfaceTrailSnapshot(maxTrail, rebuildPoints: true);
                }
                else if (_toolfaceTrail.Count > 0 || ToolfaceHistory.Count > 0)
                {
                    _toolfaceTrail.Clear();
                    ToolfaceHistory = Array.Empty<ToolfaceHistoryPoint>();
                    ToolfaceHistoryFreshness = Array.Empty<double>();
                }
            }
            else if (!IsToolfaceAngleValid)
            {
                // ZTS sentinel ("no toolface data", e.g. raw8=255 or OTKu=1000/400°):
                // surface live DSP reliability & channel while keeping dial in N/A state.
                ToolfaceReliabilityPct = reading.ReliabilityPct;
                ToolfaceChannel = reading.Channel;
                _toolfaceMinRel = reading.ReliabilityPct;
                OnPropertyChanged(nameof(IsToolfaceLowReliability));
            }
        });
    }

    private void OnVectorDecoded(object? sender, VectorReading reading)
    {
        ObserveVectorForDiagnostics(reading);
        var binding = Volatile.Read(ref _toolfaceRun);
        _dispatchToUi(() =>
        {
            if (!ReferenceEquals(binding, Volatile.Read(ref _toolfaceRun))) return;
            if (reading.VectorIndex == 0)
                _frameRawGravity = _frameRawMagnetic = _frameRawStatic = double.NaN;
            _wasSpTracking = true;
            _hadSpSyncInSession = true;
            IsSpSynchronized = true;
            IsSpSyncLost = false;
            ShowVectorsEmptyState = false;
            VectorsStatusMessage = string.Empty;

            if (reading.VectorIndex == 0)
                DecodedVectors.Clear();

            DecodedVectors.Add(new VectorCellViewModel(
                reading.VectorIndex,
                reading.Code5Bit,
                reading.ReliabilityPct,
                reading.ReliabilityPct >= DcpThreshold));

            LatestCodeScoresPct = reading.CodeScoresPct;
            LatestWinningCode5Bit = reading.Code5Bit;
        });
    }

    private void OnFrameCompleted(object? sender, FrameSnapshot frame)
    {
        var receiptUtc = DateTimeOffset.UtcNow;
        var receiptDepths = _depthDispatcher.CurrentDepths;
        AzimuthCorrectionResult? azResult = null;
        IDspEngineClient? srcEngine = sender as IDspEngineClient ?? _engine;
        try { azResult = srcEngine?.GetAzimuthResult(); }
        catch (ObjectDisposedException) { }
        RmContextResult? rmResult = DrainRmContextResultForFrame(srcEngine, frame.FrameNumber);
        long measurementEpoch = Interlocked.Read(ref _currentMeasurementEpoch);
        var binding = Volatile.Read(ref _toolfaceRun);
        _dispatchToUi(() =>
        {
            if (!ReferenceEquals(binding, Volatile.Read(ref _toolfaceRun))) return;
            if (frame.ContainsHeldToolfaces)
                frame = frame with { OtkGravDeg = _frameRawGravity, OtkMagDeg = _frameRawMagnetic, OtkStatDeg = _frameRawStatic };
            frame = ToolfaceCorrection.Apply(frame, binding.Offset);
            _frameRawGravity = _frameRawMagnetic = _frameRawStatic = double.NaN;
            GravityToolfaceText = ToolfaceText(frame.OtkGravDeg);
            MagneticToolfaceText = ToolfaceText(frame.OtkMagDeg);
            StaticToolfaceText = ToolfaceText(frame.OtkStatDeg);
            FrameNumber = frame.FrameNumber;
            ModeBadge = frame.IsStaticMode ? "СТАТИКА" : "БУРЕНИЕ";
            SyncCorrPct = frame.SyncCorrPct;
            StepH = frame.StepH;
            LastPikDrift = frame.LastPikDrift;
            CrcBadge = frame.CrcValid switch
            {
                1 => "OK",
                0 => "ОШИБКА",
                _ => "Н/Д"
            };

            if (_lastSpLockCount == 0)
            {
                var syncHist = new List<int>(SyncCorrHistory) { frame.SyncCorrPct };
                while (syncHist.Count > MaxSyncHistory)
                    syncHist.RemoveAt(0);
                SyncCorrHistory = syncHist;
            }

            ZuDeg = frame.ZuDeg;
            ApplyAzimuthPresentation(frame, azResult);
            GkZts = frame.GkZts;
            RpmZts = frame.RpmZts;
            UpdateGeneratorRpm(frame);
            VibrZts = frame.VibrZts;
            TempZts = frame.TempZts;
            VoltZts = frame.VoltZts;
            BatteryPct = frame.BatteryPct;
            GTotal = frame.GTotal;
            HTotal = frame.HTotal;
            DipCalcDeg = frame.DipCalcDeg;

            KksSignalMv = frame.KksSignalMv;
            IsNdmVisible = frame.FormatId == DspFrameFormat.NdmGkRetr;
            ZuNdmDeg = frame.ZuNdmDeg;
            GkUpNdm = frame.GkUpNdm;
            GkDnNdm = frame.GkDnNdm;
            WobNdm = frame.WobNdm;
            TorqueNdm = frame.TorqueNdm;
            PressNdm = frame.PressNdm;

            if (!_hadValidToolfaceInCurrentFrame && !ToolfaceIsFrozen && !ToolfaceIgnoreLowRel)
            {
                IsToolfaceAngleValid = false;
            }
            _hadValidToolfaceInCurrentFrame = false;

            UpdateFrameMinReliabilities(frame);
            NotifyTelemetryReliabilityFlags();
            var completedGeomashPackets = _geomashPackets.PushFrame(frame);
            foreach (var packet in completedGeomashPackets)
            {
                AddFidPacket(packet);
                AppendEventLog("ГЕОМАШ", $"FID {packet.Fid} · {packet.Data.Length} байт · {packet.Hex} · повторы {packet.RepeatedBlocks} · качество {(packet.SourceError ? "ошибка источника" : "OK")} · достоверность {packet.MinReliability}% · {packet.CrcStatus} · каналы raw: {string.Join(",", packet.ChannelsRaw)} · поле5: {packet.StatusRaw}");
            }
            RecordProjectedFrameToProject(frame);
            PublishFrameToRigGateway(frame);
            TryAppendCurrentMeasurement(frame, receiptUtc, receiptDepths,
                binding.Run as ProvodkaNG.Core.Witsml.RunWorkspace, completedGeomashPackets, measurementEpoch, azResult);
            ApplyRmContextPresentation(rmResult);
            RecordFrameForDiagnostics(frame, receiptUtc, receiptDepths, azResult, rmResult);
        });
    }

    private static int? ComputeMinRel(byte[] reliabilities, params int[] indices)
    {
        if (reliabilities is null || reliabilities.Length == 0 || indices.Length == 0)
            return null;

        int minRel = int.MaxValue;
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = indices[i];
            if ((uint)idx >= (uint)reliabilities.Length)
                return null;
            int rel = reliabilities[idx];
            if (rel < minRel)
                minRel = rel;
        }
        return minRel == int.MaxValue ? null : minRel;
    }

    private void UpdateServiceParamMinRel(int serviceMode, int? svcMinRel)
    {
        switch (serviceMode)
        {
            case 0: _rpmMinRel = svcMinRel; break;
            case 1: _tempMinRel = svcMinRel; break;
            case 2: _voltMinRel = svcMinRel; break;
            case 9: _batteryMinRel = svcMinRel; break;
        }
    }

    private void UpdateFrameMinReliabilities(FrameSnapshot frame)
    {
        byte[] r = frame.Reliabilities;
        switch (frame.FormatId)
        {
            case DspFrameFormat.StdGk:
            case DspFrameFormat.GkRetr:
            {
                bool r1 = frame.FormatId == DspFrameFormat.StdGk;
                int otk1H = r1 ? 1 : 2;
                int gk1H = r1 ? 3 : 4;
                int zuH = r1 ? 5 : 6, zuL = r1 ? 6 : 7;
                int gmodH = r1 ? 7 : 8, gmodL = r1 ? 16 : 18;
                int az1H = r1 ? 8 : 9;
                int otkUH = r1 ? 10 : 11, otkUL = r1 ? 11 : 12;
                int otk2H = r1 ? 12 : 14;
                int gk2H = r1 ? 14 : 16;
                int hxH = r1 ? 17 : 19, hxM = r1 ? 18 : 20, hxL = r1 ? 21 : 23;
                int hyH = r1 ? 22 : 24, hyM = r1 ? 27 : 30, hyL = r1 ? 28 : 31;
                int az3H = r1 ? 29 : 32;
                int hzH = r1 ? 31 : 34, hzL = r1 ? 32 : 35;
                int otk4H = r1 ? 33 : 37;
                int gk4H = r1 ? 35 : 39, gk4L = r1 ? 36 : 40;
                int az4H = r1 ? 37 : 41;

                _zuMinRel = ComputeMinRel(r, zuH, zuL, az4H);
                _gTotalMinRel = ComputeMinRel(r, gmodH, gmodL);
                _hTotalMinRel = ComputeMinRel(r, hxH, hxM, hxL, hyH, hyM, hyL, hzH, hzL);
                int? inclMinRel = ComputeMinRel(r, hxH, hxM, hxL, hyH, hyM, hyL, hzH, hzL, zuH, zuL, az4H, otkUH, otkUL);
                _azimuthMinRel = inclMinRel;
                _dipMinRel = inclMinRel;
                _gkMinRel = ComputeMinRel(r, gk4H, gk4L);
                _vibrMinRel = ComputeMinRel(r, az3H, otk4H, gk4H);
                UpdateServiceParamMinRel(frame.ServiceMode, ComputeMinRel(r, 0, otk1H, gk1H, az1H, otk2H, gk2H));
                _zuNdmMinRel = null;
                _gkUpNdmMinRel = null;
                _gkDnNdmMinRel = null;
                _wobNdmMinRel = null;
                _torqueNdmMinRel = null;
                _pressNdmMinRel = null;
                break;
            }
            case DspFrameFormat.Std:
            case DspFrameFormat.StdRetr:
            {
                bool r12 = frame.FormatId == DspFrameFormat.Std;
                int otk1H = r12 ? 1 : 2, az1H = r12 ? 6 : 7;
                int otk2H = r12 ? 10 : 12, az2H = r12 ? 15 : 17, otk3H = r12 ? 19 : 22;
                int zuH = r12 ? 3 : 4, zuL = r12 ? 4 : 5;
                int gmodH = r12 ? 5 : 6, gmodL = r12 ? 12 : 14;
                int otkUH = r12 ? 8 : 9, otkUL = r12 ? 9 : 10;
                int hxH = r12 ? 13 : 15, hxM = r12 ? 14 : 16, hxL = r12 ? 17 : 19;
                int hyH = r12 ? 18 : 20, hyM = r12 ? 21 : 24, hyL = r12 ? 22 : 25;
                int hzH = r12 ? 25 : 28, hzL = r12 ? 26 : 29;
                int vibrH = r12 ? 29 : 33, vibrL = r12 ? 30 : 34;

                _zuMinRel = ComputeMinRel(r, zuH, zuL, vibrH);
                _gTotalMinRel = ComputeMinRel(r, gmodH, gmodL);
                _hTotalMinRel = ComputeMinRel(r, hxH, hxM, hxL, hyH, hyM, hyL, hzH, hzL);
                int? inclMinRel = ComputeMinRel(r, hxH, hxM, hxL, hyH, hyM, hyL, hzH, hzL, zuH, zuL, vibrH, otkUH, otkUL);
                _azimuthMinRel = inclMinRel;
                _dipMinRel = inclMinRel;
                _vibrMinRel = ComputeMinRel(r, vibrH, vibrL);
                _gkMinRel = null;
                UpdateServiceParamMinRel(frame.ServiceMode, ComputeMinRel(r, 0, otk1H, az1H, otk2H, az2H, otk3H));
                _zuNdmMinRel = null;
                _gkUpNdmMinRel = null;
                _gkDnNdmMinRel = null;
                _wobNdmMinRel = null;
                _torqueNdmMinRel = null;
                _pressNdmMinRel = null;
                break;
            }
            case DspFrameFormat.NdmGkRetr:
            {
                _zuMinRel = ComputeMinRel(r, 12, 13, 100);
                _gTotalMinRel = ComputeMinRel(r, 14, 28);
                _hTotalMinRel = ComputeMinRel(r, 29, 30, 31, 32, 36, 38, 40, 42, 44, 45, 46);
                int? inclMinRel = ComputeMinRel(r, 12, 13, 15, 16, 29, 30, 31, 32, 36, 38, 40, 42, 44, 45, 46, 100);
                _azimuthMinRel = inclMinRel;
                _dipMinRel = inclMinRel;
                _gkMinRel = ComputeMinRel(r, 96, 97);
                _vibrMinRel = ComputeMinRel(r, 24, 26, 34);
                UpdateServiceParamMinRel(frame.ServiceMode, ComputeMinRel(r, 0, 2, 4, 6, 8, 10));
                _zuNdmMinRel = ComputeMinRel(r, 46, 47, 49, 51);
                _gkUpNdmMinRel = ComputeMinRel(r, 98, 99);
                _gkDnNdmMinRel = ComputeMinRel(r, 102, 103);
                _wobNdmMinRel = ComputeMinRel(r, 66, 68, 70, 72, 74);
                _torqueNdmMinRel = ComputeMinRel(r, 74, 79, 81, 83);
                _pressNdmMinRel = ComputeMinRel(r, 83, 85, 87, 89);
                break;
            }
            case DspFrameFormat.Geomash256:
            case DspFrameFormat.Geomash256Retr:
            case DspFrameFormat.Geomash:
            case DspFrameFormat.GeomashRetr:
            {
                _zuMinRel = null;
                _azimuthMinRel = null;
                _gkMinRel = null;
                _gTotalMinRel = null;
                _hTotalMinRel = null;
                _dipMinRel = null;
                bool retr = frame.FormatId is DspFrameFormat.GeomashRetr or DspFrameFormat.Geomash256Retr;
                int service = retr ? 17 : 16;
                int vibr = retr ? 33 : 31;
                _vibrMinRel = ComputeMinRel(r, vibr, vibr + 1);
                UpdateServiceParamMinRel(frame.ServiceMode, ComputeMinRel(r, 0, service, service + 1));
                _zuNdmMinRel = null;
                _gkUpNdmMinRel = null;
                _gkDnNdmMinRel = null;
                _wobNdmMinRel = null;
                _torqueNdmMinRel = null;
                _pressNdmMinRel = null;
                break;
            }
        }
    }

    private void ClearTelemetryReliabilityState()
    {
        ResetCurrentMeasurementService();
        ResetGeneratorRpm();
        _frameRawGravity = _frameRawMagnetic = _frameRawStatic = double.NaN;
        GravityToolfaceText = MagneticToolfaceText = StaticToolfaceText = "—";
        _hadValidToolfaceInCurrentFrame = false;
        _lastValidToolfaceByChannel.Clear();
        _lastValidToolfaceAny = null;
        _toolfaceTrail.Clear();
        _lastToolfaceReceivedClockSec = null;
        _lastToolfaceAgingClockSec = null;
        _measuredToolfaceCadenceSec = 0.0;
        Volatile.Write(ref _hasToolfaceClockWork, 0);
        ToolfaceElapsedSec = null;
        ToolfaceElapsedText = "—";
        IsToolfaceAngleValid = false;
        ToolfaceHistory = Array.Empty<ToolfaceHistoryPoint>();
        ToolfaceHistoryFreshness = Array.Empty<double>();
        _toolfaceMinRel = null;
        _zuMinRel = null;
        _azimuthMinRel = null;
        _gkMinRel = null;
        _rpmMinRel = null;
        _vibrMinRel = null;
        _tempMinRel = null;
        _voltMinRel = null;
        _batteryMinRel = null;
        _gTotalMinRel = null;
        _hTotalMinRel = null;
        _dipMinRel = null;
        _zuNdmMinRel = null;
        _gkUpNdmMinRel = null;
        _gkDnNdmMinRel = null;
        _wobNdmMinRel = null;
        _torqueNdmMinRel = null;
        _pressNdmMinRel = null;
        NotifyTelemetryReliabilityFlags();
    }

    private void NotifyTelemetryReliabilityFlags()
    {
        OnPropertyChanged(nameof(IsToolfaceLowReliability));
        OnPropertyChanged(nameof(IsZuLowRel));
        OnPropertyChanged(nameof(IsAzimuthLowRel));
        OnPropertyChanged(nameof(IsGkLowRel));
        OnPropertyChanged(nameof(IsRpmLowRel));
        OnPropertyChanged(nameof(IsVibrLowRel));
        OnPropertyChanged(nameof(IsTempLowRel));
        OnPropertyChanged(nameof(IsVoltLowRel));
        OnPropertyChanged(nameof(IsBatteryLowRel));
        OnPropertyChanged(nameof(IsGTotalLowRel));
        OnPropertyChanged(nameof(IsHTotalLowRel));
        OnPropertyChanged(nameof(IsDipLowRel));
        OnPropertyChanged(nameof(IsZuNdmLowRel));
        OnPropertyChanged(nameof(IsGkUpNdmLowRel));
        OnPropertyChanged(nameof(IsGkDnNdmLowRel));
        OnPropertyChanged(nameof(IsWobNdmLowRel));
        OnPropertyChanged(nameof(IsTorqueNdmLowRel));
        OnPropertyChanged(nameof(IsPressNdmLowRel));
    }

    private void OnSignalBlockReceived(object? sender, SignalSnapshot block)
    {
        if (sender != null) _archive?.ObserveSignal(sender, block, _depthDispatcher.Offsets);
        Interlocked.Exchange(ref _lastSampleTickMs, Environment.TickCount64);

        bool shouldFlushImmediately = false;
        lock (_signalLock)
        {
            int ringLen = _rawRing.Length;
            int specLen = _specRawRing.Length;
            int n = Math.Min(block.RawSamples.Length, block.FilteredSamples.Length);
            bool wasEmpty = _totalSamples == 0;
            for (int i = 0; i < n; i++)
            {
                double raw = block.RawSamples[i];
                double fir = block.FilteredSamples[i];
                _rawRing[_ringHead] = raw;
                _firRing[_ringHead] = fir;
                _ringHead = (_ringHead + 1) % ringLen;

                _specRawRing[_specRingHead] = raw;
                _specFirRing[_specRingHead] = fir;
                _specRingHead = (_specRingHead + 1) % specLen;
            }
            _ringFilled = Math.Min(ringLen, _ringFilled + n);
            _specRingFilled = Math.Min(specLen, _specRingFilled + n);
            _totalSamples += n;
            _latestOverflow = block.OverflowDetected;
            _signalDirty = true;
            _specDirty = true;
            _specNewSamplesArrived = true;

            // If running without UI timer (headless tests) or first chunk arrives, flush right away
            shouldFlushImmediately = wasEmpty || _uiPlotTimer is null;
        }

        if (shouldFlushImmediately)
        {
            FlushPlotsToUi();
        }
    }

    private void DisposeEngine()
    {
        IDspEngineClient? eng = _engine;
        _engine = null;
        if (eng is null)
            return;

        eng.ToolfaceReceived -= OnToolfaceReceived;
        eng.VectorDecoded -= OnVectorDecoded;
        eng.FrameCompleted -= OnFrameCompleted;
        eng.SignalBlockReceived -= OnSignalBlockReceived;
        eng.Stop();
        eng.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CancelUpdateChecks();

        if (!_suppressSaveDuringShutdown)
        {
            SaveWorkspaceState();
        }

        _uiPlotTimer?.Stop();
        _supervisorCts.Cancel();
        try
        {
            _supervisorTask?.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
            // Ignore cancellation exceptions on shutdown
        }
        _supervisorCts.Dispose();
        _wakeupSignal.Dispose();
        DisposeEngine();
        FlushActiveProjectDocuments();
        DisposeProjectAndDepthSubsystem();
        DisposeGatewaySubsystem();
    }
}
