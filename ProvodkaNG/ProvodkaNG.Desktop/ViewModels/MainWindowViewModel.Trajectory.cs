using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProvodkaNG.Core;
using ProvodkaNG.Core.Depth;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Recording;
using ProvodkaNG.Core.Witsml;
using ProvodkaNG.Desktop.Services;

namespace ProvodkaNG.Desktop.ViewModels;

public sealed record BitForecastModelOption(BitForecastModelMode Mode, string DisplayName);
public sealed record RmContextModeOption(DspRmContextMode Mode, string DisplayName);

public sealed partial class MainWindowViewModel
{
    private static readonly BitForecastModelOption DefaultBitForecastModel = new(BitForecastModelMode.Auto, "Авто (кривизна / направление)");
    private static readonly RmContextModeOption DefaultRmContextMode = new(DspRmContextMode.Off, "Выкл (OFF)");

    public IReadOnlyList<BitForecastModelOption> BitForecastModelOptions { get; } =
    [
        DefaultBitForecastModel,
        new(BitForecastModelMode.HoldDirection, "Продолжение направления"),
        new(BitForecastModelMode.HoldCurvature, "Продолжение кривизны")
    ];

    public IReadOnlyList<RmContextModeOption> RmContextModeOptions { get; } =
    [
        DefaultRmContextMode,
        new(DspRmContextMode.Monitor, "Монитор (MONITOR)")
    ];

    public Func<string, Task<string?>>? PickPlanFileAsync { get; set; }

    public bool IsTrajectoryPanelOpen
    {
        get => _dockFactory.IsPanelOpen("TrajectoryDoc");
        set => SetPanelOpen("TrajectoryDoc", value);
    }

    // --- Wellbore Tie-in (wellbore.xml extension) ---
    [ObservableProperty] private bool _wellboreHasTieIn;
    [ObservableProperty] private double _wellboreTieInMdM;
    [ObservableProperty] private double _wellboreTieInIncDeg;
    [ObservableProperty] private double _wellboreTieInAzDeg;
    [ObservableProperty] private double _wellboreTieInTvdM;
    [ObservableProperty] private double _wellboreTieInNorthM;
    [ObservableProperty] private double _wellboreTieInEastM;

    // --- Manual technological DLS alarm thresholds per run (bharun.xml extension, Q1) ---
    [ObservableProperty] private double _runDlsWarnDegPer30m = 2.0;
    [ObservableProperty] private double _runDlsCriticalDegPer30m = 3.5;
    [ObservableProperty] private string _dlsAlarmSummaryText = "DLS: нет станций";
    [ObservableProperty] private bool _hasDlsWarning;
    [ObservableProperty] private bool _hasDlsCritical;

    // --- Planned trajectory & computed 2D views ---
    [ObservableProperty] private IReadOnlyList<ComputedTrajectoryPoint> _computedTrajectoryStations = Array.Empty<ComputedTrajectoryPoint>();
    [ObservableProperty] private IReadOnlyList<PlannedTrajectoryPoint> _plannedTrajectoryPoints = Array.Empty<PlannedTrajectoryPoint>();
    [ObservableProperty] private TrajectoryTieIn? _activeTieIn;
    [ObservableProperty] private string? _selectedTrajectoryStationUid;
    [ObservableProperty] private bool _hasPlannedTrajectory;
    [ObservableProperty] private string _planStatusText = "План не загружен";

    // --- Isolated Bit Forecast (ROADMAP §7 — never included in WITSML survey exports) ---
    [ObservableProperty] private BitForecastModelOption _selectedBitForecastModel = DefaultBitForecastModel;
    [ObservableProperty] private double _maxBitForecastLengthM = 60.0;
    [ObservableProperty] private BitForecastResult? _latestBitForecast;
    [ObservableProperty] private string _refStationSummaryText = "Нет подтверждённых станций";
    [ObservableProperty] private string _bitForecastStatusText = "Нет данных";
    [ObservableProperty] private string _bitForecastMethodText = "—";
    [ObservableProperty] private string _bitForecastLengthText = "—";
    [ObservableProperty] private string _bitForecastIncText = "—";
    [ObservableProperty] private string _bitForecastAzText = "—";
    [ObservableProperty] private string _bitForecastTvdText = "—";
    [ObservableProperty] private string _bitForecastNorthEastText = "—";
    [ObservableProperty] private string _bitForecastUncertText = "—";
    [ObservableProperty] private string _bitForecastReasonText = string.Empty;
    [ObservableProperty] private string _bitForecastPlanDeviationText = string.Empty;
    [ObservableProperty] private bool _hasBitForecastPlanDeviation;
    [ObservableProperty] private bool _isBitForecastActive;

    // --- Background Field Diagnostics JSONL logger (RM 16-code scores + Azimuth) ---
    private FieldDiagnosticsRecorder? _fieldDiagnostics;
    private readonly object _fieldDiagnosticsLock = new();
    [ObservableProperty] private bool _fieldDiagnosticsEnabled = true;
    [ObservableProperty] private string _fieldDiagnosticsStatusText = "Ожидание активного рейса";

    // --- Context-Aware RM(1,4) Analysis (RM_CONTEXT_DECODING_SPEC v0.1: OFF / MONITOR only) ---
    [ObservableProperty] private RmContextModeOption _selectedRmContextMode = DefaultRmContextMode;
    [ObservableProperty] private RmContextResult? _lastRmContextResult;
    [ObservableProperty] private string _rmContextSummaryText = "RM-анализ выкл. (OFF)";

    partial void OnWellboreHasTieInChanged(bool value) { UpdateUnsavedProjectChangesState(); RefreshTrajectoryAndForecast(); }
    partial void OnWellboreTieInMdMChanged(double value) { UpdateUnsavedProjectChangesState(); RefreshTrajectoryAndForecast(); }
    partial void OnWellboreTieInIncDegChanged(double value) { UpdateUnsavedProjectChangesState(); RefreshTrajectoryAndForecast(); }
    partial void OnWellboreTieInAzDegChanged(double value) { UpdateUnsavedProjectChangesState(); RefreshTrajectoryAndForecast(); }
    partial void OnWellboreTieInTvdMChanged(double value) { UpdateUnsavedProjectChangesState(); RefreshTrajectoryAndForecast(); }
    partial void OnWellboreTieInNorthMChanged(double value) { UpdateUnsavedProjectChangesState(); RefreshTrajectoryAndForecast(); }
    partial void OnWellboreTieInEastMChanged(double value) { UpdateUnsavedProjectChangesState(); RefreshTrajectoryAndForecast(); }

    partial void OnRunDlsWarnDegPer30mChanged(double value) { UpdateUnsavedProjectChangesState(); RefreshDlsAlarmSummary(); }
    partial void OnRunDlsCriticalDegPer30mChanged(double value) { UpdateUnsavedProjectChangesState(); RefreshDlsAlarmSummary(); }

    partial void OnSelectedBitForecastModelChanged(BitForecastModelOption value)
    {
        if (value is null) return;
        RefreshBitForecastOnly();
        SaveSettingsIfReady();
    }

    partial void OnMaxBitForecastLengthMChanged(double value) => RefreshBitForecastOnly();

    partial void OnFieldDiagnosticsEnabledChanged(bool value)
    {
        if (!value)
        {
            CloseFieldDiagnostics();
            FieldDiagnosticsStatusText = "Запись диагностики выкл.";
        }
        else if (_activeProject?.GetActiveRun() is { } run)
        {
            OpenFieldDiagnostics(run.RawDirectory, run.BhaRun.RunNumber);
        }
        SaveSettingsIfReady();
    }

    partial void OnSelectedRmContextModeChanged(RmContextModeOption value)
    {
        if (value is null) return;
        if (value.Mode == DspRmContextMode.Off)
        {
            LastRmContextResult = null;
            RmContextSummaryText = "RM-анализ выкл. (OFF)";
        }
        else
        {
            RmContextSummaryText = "RM-монитор активен (без подмены штатных замеров)";
        }
        ApplyRmContextConfigIfRunning();
        SaveSettingsIfReady();
    }

    public RmContextConfig BuildRmContextConfig() => new()
    {
        Mode = SelectedRmContextMode?.Mode == DspRmContextMode.Monitor
            ? DspRmContextMode.Monitor
            : DspRmContextMode.Off
    };

    private void ApplyRmContextConfigIfRunning()
    {
        IDspEngineClient? eng = _engine;
        if (eng is null) return;
        try
        {
            eng.SetRmContextConfig(BuildRmContextConfig());
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void PushRmContextFrameContextToEngine(IDspEngineClient engine, SensorDepths depths, DateTimeOffset utcNow)
    {
        bool mdValid = depths.ReceivedUtc.HasValue && double.IsFinite(depths.ZtsMdM);
        double md = mdValid ? depths.ZtsMdM : double.NaN;
        long tsUs = utcNow.ToUnixTimeMilliseconds() * 1000L;
        engine.SetRmContextFrameContext(md, mdValid, tsUs);
    }

    private static RmContextResult? DrainRmContextResultForFrame(IDspEngineClient? engine, int frameNumber)
    {
        if (engine is null) return null;
        RmContextResult? matched = null;
        try
        {
            for (int guard = 0; guard < 64; guard++)
            {
                RmContextResult? item = engine.TakeRmContextResult();
                if (item is null) break;
                matched = item;
                if (item.FrameNumber == frameNumber) break;
            }
        }
        catch (ObjectDisposedException)
        {
        }
        return matched;
    }

    private void ApplyRmContextPresentation(RmContextResult? rmResult)
    {
        if (rmResult is null)
            return;

        LastRmContextResult = rmResult;
        RmContextSummaryText = RmContextFormatter.FormatSummary(rmResult);

        if (rmResult.Proposed || rmResult.HasHistoryConflict)
        {
            AppendEventLog("RM-МОНИТОР", RmContextSummaryText);
        }
    }

    private void ApplySavedTrajectorySettings(AppSettingsDto s)
    {
        BitForecastModelOption? opt = BitForecastModelOptions.FirstOrDefault(m => (int)m.Mode == s.BitForecastModelMode);
        if (opt is not null)
            SelectedBitForecastModel = opt;
        RmContextModeOption? rmOpt = RmContextModeOptions.FirstOrDefault(m => (int)m.Mode == s.RmContextMode);
        SelectedRmContextMode = rmOpt ?? DefaultRmContextMode;
        FieldDiagnosticsEnabled = s.FieldDiagnosticsEnabled;
    }

    private TrajectoryTieIn? BuildActiveTieIn() =>
        WellboreHasTieIn && double.IsFinite(WellboreTieInMdM) && WellboreTieInMdM >= 0.0
            ? new TrajectoryTieIn(
                WellboreTieInMdM,
                double.IsFinite(WellboreTieInIncDeg) ? WellboreTieInIncDeg : 0.0,
                double.IsFinite(WellboreTieInAzDeg) ? WellboreTieInAzDeg : 0.0,
                double.IsFinite(WellboreTieInTvdM) ? WellboreTieInTvdM : WellboreTieInMdM,
                double.IsFinite(WellboreTieInNorthM) ? WellboreTieInNorthM : 0.0,
                double.IsFinite(WellboreTieInEastM) ? WellboreTieInEastM : 0.0)
            : null;

    private void SyncWellboreTieInFromPassport(WellborePassport wb)
    {
        WellboreHasTieIn = wb.HasTieIn;
        WellboreTieInMdM = wb.TieInMdM;
        WellboreTieInIncDeg = wb.TieInInclinationDeg;
        WellboreTieInAzDeg = wb.TieInAzimuthTrueDeg;
        WellboreTieInTvdM = wb.TieInTvdM;
        WellboreTieInNorthM = wb.TieInNorthM;
        WellboreTieInEastM = wb.TieInEastM;
    }

    private void ApplyWellboreTieInToPassport(WellborePassport wb)
    {
        wb.HasTieIn = WellboreHasTieIn;
        wb.TieInMdM = WellboreTieInMdM;
        wb.TieInInclinationDeg = WellboreTieInIncDeg;
        wb.TieInAzimuthTrueDeg = WellboreTieInAzDeg;
        wb.TieInTvdM = WellboreTieInTvdM;
        wb.TieInNorthM = WellboreTieInNorthM;
        wb.TieInEastM = WellboreTieInEastM;
    }

    private void SyncPlanFromActiveProject()
    {
        if (_activeProject is null || _activeProject.PlannedTrajectory.Count == 0)
        {
            PlannedTrajectoryPoints = Array.Empty<PlannedTrajectoryPoint>();
            HasPlannedTrajectory = false;
            PlanStatusText = "План не загружен";
            return;
        }

        PlannedTrajectoryPoints = _activeProject.PlannedTrajectory.ToArray();
        HasPlannedTrajectory = PlannedTrajectoryPoints.Count > 0;
        PlanStatusText = string.Create(
            CultureInfo.InvariantCulture,
            $"План: {PlannedTrajectoryPoints.Count} т. ({PlannedTrajectoryPoints[0].MdM:0.#}..{PlannedTrajectoryPoints[^1].MdM:0.#} м)");
    }

    [RelayCommand]
    private async Task LoadPlannedTrajectoryAsync()
    {
        if (_activeProject is null)
        {
            StatusBanner = "Откройте или создайте заезд перед загрузкой проектной траектории.";
            return;
        }
        if (PickPlanFileAsync is null)
            return;

        string? filePath = await PickPlanFileAsync("Выберите файл проектной траектории (CSV/TXT)");
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

        ImportPlannedTrajectoryFromFile(filePath);
    }

    public bool ImportPlannedTrajectoryFromFile(string filePath)
    {
        if (_activeProject is null || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        try
        {
            string text = File.ReadAllText(filePath);
            var parsed = PlannedTrajectoryParser.Parse(text, WellboreRefAzOpDeg, BuildActiveTieIn());
            if (parsed.Count < 2)
            {
                StatusBanner = "Не удалось прочитать проектную траекторию: требуется минимум 2 строки с MD, ЗУ, Азимут.";
                return false;
            }

            _projectStore.SavePlannedTrajectory(_activeProject, parsed);
            SyncPlanFromActiveProject();
            RefreshTrajectoryAndForecast();
            RefreshProjectFileTree();
            AppendEventLog("ТРАЕКТОРИЯ", $"Загружен план ({parsed.Count} точек, {parsed[0].MdM:0.#}–{parsed[^1].MdM:0.#} м) из {Path.GetFileName(filePath)}.");
            StatusBanner = $"Проектная траектория загружена ({parsed.Count} точек).";
            return true;
        }
        catch (Exception ex)
        {
            StatusBanner = $"Ошибка чтения плана траектории: {ex.Message}";
            return false;
        }
    }

    [RelayCommand]
    private void ClearPlannedTrajectory()
    {
        if (_activeProject is null) return;
        _projectStore.ClearPlannedTrajectory(_activeProject);
        SyncPlanFromActiveProject();
        RefreshTrajectoryAndForecast();
        RefreshProjectFileTree();
        AppendEventLog("ТРАЕКТОРИЯ", "Проектная траектория очищена.");
    }

    public void RefreshTrajectoryAndForecast()
    {
        TrajectoryTieIn? tieIn = BuildActiveTieIn();
        ActiveTieIn = tieIn;

        if (_activeProject is null)
        {
            ComputedTrajectoryStations = Array.Empty<ComputedTrajectoryPoint>();
            RefreshDlsAlarmSummary();
            RefreshBitForecastOnly();
            return;
        }

        var approvedStations = _activeProject.Runs
            .OrderBy(r => r.BhaRun.RunNumber)
            .SelectMany(r => r.Stations)
            .Where(s => s.IsApproved)
            .ToList();

        ComputedTrajectoryStations = TrajectoryCalculator.ComputeMinimumCurvature(
            approvedStations,
            WellboreRefAzOpDeg,
            tieIn);

        RefreshDlsAlarmSummary();
        RefreshBitForecastOnly();
    }

    private void RefreshDlsAlarmSummary()
    {
        var pts = ComputedTrajectoryStations;
        if (pts.Count == 0)
        {
            DlsAlarmSummaryText = "DLS: нет станций";
            HasDlsWarning = false;
            HasDlsCritical = false;
            return;
        }

        var last = pts[^1];
        double maxDls = pts.Max(p => p.DoglegDegPer30M);
        bool crit = RunDlsCriticalDegPer30m > 0 && last.DoglegDegPer30M >= RunDlsCriticalDegPer30m;
        bool warn = !crit && RunDlsWarnDegPer30m > 0 && last.DoglegDegPer30M >= RunDlsWarnDegPer30m;

        HasDlsCritical = crit;
        HasDlsWarning = warn;

        string tag = crit ? "КРИТИЧЕСКИЙ!" : warn ? "ВНИМАНИЕ" : "Норма";
        DlsAlarmSummaryText = string.Create(
            CultureInfo.InvariantCulture,
            $"DLS посл.: {last.DoglegDegPer30M:F2}°/30м ({tag}) · макс.: {maxDls:F2}°/30м");
    }

    public void RefreshBitForecastOnly()
    {
        var pts = ComputedTrajectoryStations;
        if (pts.Count > 0)
        {
            var last = pts[^1];
            RefStationSummaryText = string.Create(
                CultureInfo.InvariantCulture,
                $"MD {last.Station.MdM:F1} м · ЗУ {last.Station.InclinationDeg:F2}° · Аз {last.Station.AzimuthTrueDeg:F1}° · TVD {last.TvdM:F1} м · N {last.NorthM:F1} / E {last.EastM:F1} м");
        }
        else
        {
            RefStationSummaryText = "Нет подтверждённых станций";
        }

        double currentBitMd = _depthDispatcher.CurrentDepths.ReceivedUtc.HasValue
            ? _depthDispatcher.CurrentDepths.BitMdM
            : BitMdM;

        var res = BitForecastCalculator.Compute(
            pts,
            currentBitMd,
            SelectedBitForecastModel?.Mode ?? BitForecastModelMode.Auto,
            WellboreRefAzOpDeg,
            Math.Clamp(MaxBitForecastLengthM, 5.0, 200.0),
            PlannedTrajectoryPoints);

        LatestBitForecast = res;
        IsBitForecastActive = res.IsForecastActive;
        BitForecastStatusText = res.Status switch
        {
            BitForecastStatus.Valid => "Активен (прогноз)",
            BitForecastStatus.InterpolatedOnSurvey => "Интерполяция (подъём)",
            BitForecastStatus.DisabledOffBottom => "Отключён (подъём)",
            _ => "Недоступен"
        };
        BitForecastMethodText = res.AppliedModel switch
        {
            BitForecastModelMode.HoldCurvature => "Кривизна",
            _ => "Направление"
        };
        BitForecastReasonText = res.Reason;

        if (res.HasPosition)
        {
            BitForecastLengthText = res.Status == BitForecastStatus.Valid
                ? string.Create(CultureInfo.InvariantCulture, $"MD {res.BitMdM:F1} м (+{res.ForecastLengthM:F1} м)")
                : string.Create(CultureInfo.InvariantCulture, $"MD {res.BitMdM:F1} м (по стволу)");
            BitForecastIncText = string.Create(CultureInfo.InvariantCulture, $"{res.InclinationDeg:F2}°");
            BitForecastAzText = string.Create(CultureInfo.InvariantCulture, $"{res.AzimuthTrueDeg:F1}°");
            BitForecastTvdText = string.Create(CultureInfo.InvariantCulture, $"{res.TvdM:F1} м");
            BitForecastNorthEastText = string.Create(CultureInfo.InvariantCulture, $"N {res.NorthM:F1} / E {res.EastM:F1} м (VS {res.VerticalSectionM:F1})");
            BitForecastUncertText = string.Create(
                CultureInfo.InvariantCulture,
                $"±{res.IncUncertaintyDeg:F1}° ЗУ / ±{res.AzUncertaintyDeg:F1}° Аз / ±{res.PositionUncertaintyM:F1} м (оценка)");
        }
        else
        {
            BitForecastLengthText = "—";
            BitForecastIncText = "—";
            BitForecastAzText = "—";
            BitForecastTvdText = "—";
            BitForecastNorthEastText = "—";
            BitForecastUncertText = "—";
        }

        if (res.PlanDeviation is { } dev)
        {
            string sameMdPart = dev.HasSameMd
                ? string.Create(CultureInfo.InvariantCulture, $"На MD: ΔTVD {dev.DeltaTvdM:+0.0;-0.0;0.0} м, 3D {dev.DistanceSameMdM:0.0} м | ")
                : string.Empty;
            string upDownLabel = dev.UpDownM >= 0 ? "выше" : "ниже";
            string lrLabel = dev.LeftRightM >= 0 ? "правее" : "левее";
            BitForecastPlanDeviationText = string.Create(
                CultureInfo.InvariantCulture,
                $"{sameMdPart}До плана: {dev.ClosestDistance3DM:0.1} м ({Math.Abs(dev.UpDownM):0.1} м {upDownLabel}, {Math.Abs(dev.LeftRightM):0.1} м {lrLabel})");
            HasBitForecastPlanDeviation = true;
        }
        else
        {
            BitForecastPlanDeviationText = string.Empty;
            HasBitForecastPlanDeviation = false;
        }
    }

    // ==================== BACKGROUND FIELD DIAGNOSTICS (JSONL) ====================

    private void OpenFieldDiagnostics(string? directoryPath, int runNumber)
    {
        CloseFieldDiagnostics();
        if (!FieldDiagnosticsEnabled || string.IsNullOrWhiteSpace(directoryPath))
            return;

        try
        {
            var rec = new FieldDiagnosticsRecorder(directoryPath, runNumber);
            lock (_fieldDiagnosticsLock)
            {
                _fieldDiagnostics = rec;
            }
            FieldDiagnosticsStatusText = $"Диагностика JSONL: {Path.GetFileName(rec.FilePath)}";
        }
        catch (Exception ex)
        {
            FieldDiagnosticsStatusText = $"Диагностика недоступна: {ex.Message}";
        }
    }

    private void CloseFieldDiagnostics()
    {
        FieldDiagnosticsRecorder? prev;
        lock (_fieldDiagnosticsLock)
        {
            prev = _fieldDiagnostics;
            _fieldDiagnostics = null;
        }
        prev?.Dispose();
    }

    private void ObserveVectorForDiagnostics(VectorReading reading)
    {
        FieldDiagnosticsRecorder? rec;
        lock (_fieldDiagnosticsLock) rec = _fieldDiagnostics;
        rec?.ObserveVector(reading);
    }

    private void RecordFrameForDiagnostics(
        FrameSnapshot frame,
        DateTimeOffset receivedUtc,
        SensorDepths depths,
        AzimuthCorrectionResult? azResult,
        RmContextResult? rmResult = null)
    {
        FieldDiagnosticsRecorder? rec;
        lock (_fieldDiagnosticsLock) rec = _fieldDiagnostics;
        if (rec is null) return;
        rec.RecordFrame(frame, receivedUtc, depths, azResult, LatestBitForecast, GainIndex, CarrierFreqHz, DcpThreshold, rmResult);
    }
}
