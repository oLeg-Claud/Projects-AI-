using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProvodkaNG.Core;
using ProvodkaNG.Core.Depth;
using ProvodkaNG.Core.Export;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Witsml;
using ProvodkaNG.Desktop.Services;

namespace ProvodkaNG.Desktop.ViewModels;

public sealed record DepthSourceOption(DepthSourceKind Kind, string DisplayName, int DefaultPort);

public sealed record ProjectFileNodeViewModel(
    string DisplayName,
    string RoleDescription,
    string RelativePath,
    bool Exists);

public sealed record ProjectRunChipViewModel(
    int RunNumber,
    string RunCode,
    bool IsActive,
    ICommand SelectCommand);

public sealed record SurveyStationRowViewModel(
    string Uid,
    int RunNumber,
    double MdM,
    double BitMdM,
    double InclinationDeg,
    double AzimuthTrueDeg,
    double AzimuthMagDeg,
    double OtkStaticDeg,
    double TvdM,
    double NorthM,
    double EastM,
    double DoglegDegPer30M,
    double GTotal,
    double HTotal,
    double DipCalcDeg,
    int QualityPct,
    bool IsApproved,
    string TimestampLocal,
    string Comment,
    ICommand ToggleApprovalCommand,
    ICommand DeleteCommand)
{
    public string ApprovalLabel => IsApproved ? "ОК" : "БРАК";
    public string RunLabel => $"Р{RunNumber:D2}";
}

public sealed partial class MainWindowViewModel
{
    private readonly WitsmlProjectStore _projectStore = new();
    private readonly DepthDispatcher _depthDispatcher = new();
    private readonly WitsmlSoapOutboxClient _outboxClient = new();

    private WellProjectWorkspace? _activeProject;
    private FrameSnapshot? _lastCompletedFrame;
    private int _timeLogFlushCounter;
    private string? _savedLastProjectPath;
    private int _savedActiveRunNumber;
    private string? _pendingMissingProjectNotice;
    private readonly List<string> _recentProjectDirs = new();

    // Coalescing background persistence queue keyed by (workspace, run) for growing WITSML XML logs/messages (PNG-01).
    private sealed class PendingRunFlushState
    {
        public required WellProjectWorkspace Workspace { get; init; }
        public required RunWorkspace Run { get; init; }
        public bool DirtyTime;
        public bool DirtyDepth;
        public bool DirtyMessages;
        public bool FailedTime;
        public bool FailedDepth;
        public bool FailedMessages;
        public bool HasAnyDirty => DirtyTime || DirtyDepth || DirtyMessages;
        public bool HasAnyFailed => FailedTime || FailedDepth || FailedMessages;
    }

    private readonly object _persistLock = new();
    private readonly object _persistExecLock = new();
    private readonly SemaphoreSlim _persistSignal = new(0, 1);
    private CancellationTokenSource? _persistCts;
    private Task? _persistWorker;
    private readonly List<PendingRunFlushState> _pendingFlushes = new();
    private bool? _deferProjectDiskFlushesOverride;
    private readonly object _outboxSyncLock = new();
    private CancellationTokenSource? _outboxSyncCts;

    /// <summary>
    /// When true (default in live UI mode), growing WITSML logs and messages are coalesced
    /// and flushed asynchronously on a background worker instead of blocking the caller thread.
    /// </summary>
    internal bool DeferProjectDiskFlushes
    {
        get => _deferProjectDiskFlushesOverride ?? (_uiPlotTimer is not null);
        set => _deferProjectDiskFlushesOverride = value;
    }

    internal string? LastProjectDiskError { get; private set; }

    /// <summary>True when startup detected a deleted or unreadable previously active visit folder.</summary>
    public bool HasPendingMissingProjectPrompt => !string.IsNullOrWhiteSpace(_pendingMissingProjectNotice);

    /// <summary>Folder picker delegate wired by MainWindow.axaml.cs (StorageProvider.OpenFolderPickerAsync).</summary>
    public Func<string, Task<string?>>? PickProjectFolderAsync { get; set; }

    /// <summary>Modal CreateVisitDialog delegate wired by MainWindow.axaml.cs.</summary>
    public Func<CreateVisitDialogViewModel, Task<CreateVisitDialogResult?>>? ShowCreateVisitDialogAsync { get; set; }

    /// <summary>Modal CreateRunDialog delegate wired by MainWindow.axaml.cs.</summary>
    public Func<CreateRunDialogViewModel, Task<CreateRunDialogResult?>>? ShowCreateRunDialogAsync { get; set; }

    /// <summary>File save picker delegate wired by MainWindow.axaml.cs (StorageProvider.SaveFilePickerAsync).</summary>
    public Func<string, string, string, Task<string?>>? SaveExportFileAsync { get; set; }

    public WitsmlProjectStore ProjectStore => _projectStore;
    public DepthDispatcher DepthDispatcher => _depthDispatcher;
    public WellProjectWorkspace? ActiveProject => _activeProject;

    public IReadOnlyList<DepthSourceOption> DepthSourceOptions { get; } =
    [
        new(DepthSourceKind.Manual, "Ручной ввод (DZ)", 0),
        new(DepthSourceKind.WitsLevel0, "WITS Level 0 (0108/0110)", 5000),
        new(DepthSourceKind.LeuzaTcp, "ПО «Леуза» (TCP UDataStorage)", 6001),
        new(DepthSourceKind.GeosensorTcp, "«Геосенсор» (TCP 1k..po)", 6002)
    ];

    public ObservableCollection<RunWorkspace> ProjectRuns { get; } = new();
    public ObservableCollection<ProjectRunChipViewModel> ProjectRunChips { get; } = new();
    public ObservableCollection<ProjectFileNodeViewModel> ProjectFileNodes { get; } = new();
    public ObservableCollection<SurveyStationRowViewModel> SurveyStations { get; } = new();

    // ==================== PROJECT & PASSPORT STATE ====================
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveProjectDocuments))]
    [NotifyCanExecuteChangedFor(nameof(SaveProjectDocumentsCommand))]
    private bool _hasActiveProject;

    [ObservableProperty] private bool _hasActiveRun;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveProjectDocuments))]
    [NotifyCanExecuteChangedFor(nameof(SaveProjectDocumentsCommand))]
    private bool _hasUnsavedProjectChanges;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveProjectDocuments))]
    [NotifyCanExecuteChangedFor(nameof(SaveProjectDocumentsCommand))]
    private bool _wellTimeZoneMissing;

    [ObservableProperty] private string _wellTimeZoneError = string.Empty;

    public bool CanSaveProjectDocuments =>
        HasActiveProject &&
        (HasUnsavedProjectChanges || WellTimeZoneMissing) &&
        WitsmlXmlSerializer.IsValidTimeZone(WellTimeZone);

    [ObservableProperty] private string _projectRootPath = string.Empty;
    [ObservableProperty] private string _projectHeaderBadge = "Заезд не открыт";
    [ObservableProperty] private string _activeRunBadge = "Рейсов нет";
    [ObservableProperty] private int _selectedRunNumber;

    // Editable Well / Wellbore / BHA passport fields
    [ObservableProperty] private string _wellFieldName = "Приобское";
    [ObservableProperty] private string _wellPadName = "Куст_101";
    [ObservableProperty] private string _wellName = "Скв_1011";
    [ObservableProperty] private string _wellboreName = "Ствол_1";
    [ObservableProperty] private string _wellOperatorName = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveProjectDocuments))]
    [NotifyCanExecuteChangedFor(nameof(SaveProjectDocumentsCommand))]
    private string _wellTimeZone = string.Empty;
    [ObservableProperty] private double _wellboreRefHopNt = 46500.0;
    [ObservableProperty] private double _wellboreRefDipDeg = 71.0;
    [ObservableProperty] private double _wellboreRefDecDeg = 0.0;
    [ObservableProperty] private double _wellboreMeridianConvDeg = 0.0;
    [ObservableProperty] private double _wellboreRefAzOpDeg = 0.0;
    [ObservableProperty] private double _wellborePlannedMdM = 3000.0;

    [ObservableProperty] private string _bhaDescription = "КНБК ЗТС + НДМ";
    [ObservableProperty] private double _bhaBitDiameterMm = 215.9;
    [ObservableProperty] private double _offsetMkonecZtsM = 12.5;
    [ObservableProperty] private double _offsetMkonecGkZtsM = 14.0;
    [ObservableProperty] private double _offsetMkonecNdmM = 2.0;

    // ==================== DEPTH DISPATCHER STATE ====================
    [ObservableProperty] private DepthSourceOption _selectedDepthSource = null!;
    [ObservableProperty] private double _bitMdM;
    [ObservableProperty] private double _bottomHoleMdM;
    [ObservableProperty] private double _ztsSensorMdM;
    [ObservableProperty] private double _gkZtsSensorMdM;
    [ObservableProperty] private double _ndmSensorMdM;
    [ObservableProperty] private double _manualDepthInputM;
    [ObservableProperty] private double _depthStepDzM = 1.0;
    [ObservableProperty] private string _depthRemoteHost = "127.0.0.1";
    [ObservableProperty] private int _depthRemotePort = 5000;
    [ObservableProperty] private string _depthStatusText = "Ручной ввод";

    // ==================== LOG & SURVEY & OUTBOX STATE ====================
    [ObservableProperty] private bool _logChartIsDepthMode = true;
    [ObservableProperty] private int _logChartRenderRevision;
    [ObservableProperty] private IReadOnlyList<DepthLogRecord> _activeDepthLogs = Array.Empty<DepthLogRecord>();
    [ObservableProperty] private IReadOnlyList<TimeLogRecord> _activeTimeLogs = Array.Empty<TimeLogRecord>();
    [ObservableProperty] private int _depthLogPointCount;
    [ObservableProperty] private int _timeLogPointCount;
    [ObservableProperty] private int _approvedSurveyCount;
    [ObservableProperty] private int _totalSurveyCount;
    [ObservableProperty] private bool _showAllRunsInSurveyTable = true;
    [ObservableProperty] private string _witsmlServerUrl = string.Empty;
    [ObservableProperty] private int _outboxPendingCount;
    [ObservableProperty] private string _outboxStatusText = "Очередь синхронизации пуста";

    public bool IsManualDepthSource => SelectedDepthSource?.Kind == DepthSourceKind.Manual;
    public bool IsTcpDepthSource => SelectedDepthSource?.Kind != DepthSourceKind.Manual;
    public bool LogChartIsTimeMode => !LogChartIsDepthMode;

    private void InitializeProjectAndDepthSubsystem()
    {
        SelectedDepthSource ??= DepthSourceOptions[0];
        _depthDispatcher.SensorDepthsUpdated += OnSensorDepthsUpdated;
        _depthDispatcher.StatusChanged += OnDepthStatusChanged;
        _depthDispatcher.UpdateOffsets(BuildCurrentOffsets());

        if (SelectedDepthSource.Kind != DepthSourceKind.Manual)
        {
            _ = SwitchDepthSourceInternalAsync(SelectedDepthSource.Kind, autoConnectTcp: false);
        }

        if (!string.IsNullOrWhiteSpace(_savedLastProjectPath))
        {
            string lastPath = _savedLastProjectPath;
            string wellPath = Path.Combine(lastPath, WitsmlProjectStore.WellFileName);
            string wbPath = Path.Combine(lastPath, WitsmlProjectStore.WellboreFileName);

            if (!Directory.Exists(lastPath) || !File.Exists(wellPath) || !File.Exists(wbPath))
            {
                HandleMissingStartupProject(lastPath, "Папка предыдущего заезда не найдена или была удалена");
            }
            else
            {
                try
                {
                    LoadProjectFromDirectory(lastPath, _savedActiveRunNumber > 0 ? _savedActiveRunNumber : null);
                }
                catch (Exception ex)
                {
                    HandleMissingStartupProject(lastPath, $"Не удалось открыть предыдущий заезд ({ex.Message})");
                }
            }
        }
        else
        {
            RestoreCurrentMeasurementsForSession();
        }
    }

    private void HandleMissingStartupProject(string missingPath, string reason)
    {
        CloseArchive();
        _activeProject = null;
        BindToolfaceRun(null, 0.0);
        RestoreEventLogForRun(null);
        RestoreCurrentMeasurementsForSession();
        _savedLastProjectPath = null;
        _savedActiveRunNumber = 0;

        HasActiveProject = false;
        HasActiveRun = false;
        HasUnsavedProjectChanges = false;
        ProjectRootPath = string.Empty;
        SelectedRunNumber = 0;
        ProjectHeaderBadge = "Заезд не открыт";
        ActiveRunBadge = "Рейсов нет";
        ProjectRuns.Clear();

        _pendingMissingProjectNotice =
            $"{reason}:\n{missingPath}\nСоздайте новый заезд или нажмите «Отмена» и откройте существующий.";

        string folderHint = Path.GetFileName(missingPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(folderHint))
            folderHint = missingPath;

        StatusBanner = $"Предыдущий заезд не найден ({folderHint}). Создайте новый или откройте существующий.";
        AppendEventLog("ПРОЕКТ", $"{reason}: {missingPath}. Создайте новый заезд или откройте существующий.");
        RefreshProjectViews();
        SaveSettingsIfReady();
    }

    /// <summary>
    /// Invoked once after MainWindow opens: if the previously saved visit folder was deleted or unreadable,
    /// prompts the operator via CreateVisitDialog with an explicit alert banner (Cancel remains allowed).
    /// </summary>
    public async Task HandleStartupProjectPromptAsync()
    {
        if (HasActiveProject || string.IsNullOrWhiteSpace(_pendingMissingProjectNotice))
            return;

        string notice = _pendingMissingProjectNotice;
        _pendingMissingProjectNotice = null;

        if (ShowCreateVisitDialogAsync is null)
            return;

        var dialogVm = BuildCreateVisitDialogViewModel(startupNotice: notice);
        CreateVisitDialogResult? result = await ShowCreateVisitDialogAsync(dialogVm);
        if (result is null)
        {
            StatusBanner = "Предыдущий заезд был удалён. Создайте новый заезд или откройте существующий.";
            return;
        }

        try
        {
            CreateProjectFromDialogResult(result);
        }
        catch (Exception ex)
        {
            StatusBanner = $"Ошибка создания заезда: {ex.Message}";
            AppendEventLog("ПРОЕКТ", StatusBanner);
        }
    }

    private void ApplySavedProjectAndDepthSettings(AppSettingsDto s)
    {
        _savedLastProjectPath = s.LastProjectPath;
        _savedActiveRunNumber = Math.Max(0, s.ActiveRunNumber);
        DepthStepDzM = s.DepthStepDz > 0.01 ? s.DepthStepDz : 1.0;
        DepthRemoteHost = string.IsNullOrWhiteSpace(s.DepthRemoteHost) ? "127.0.0.1" : s.DepthRemoteHost;
        DepthRemotePort = s.DepthRemotePort > 0 ? s.DepthRemotePort : 5000;
        WitsmlServerUrl = s.WitsmlServerUrl ?? string.Empty;
        LogChartIsDepthMode = s.LogChartIsDepthMode;

        _recentProjectDirs.Clear();
        if (s.RecentProjectDirs is not null)
        {
            foreach (string dir in s.RecentProjectDirs)
            {
                if (!string.IsNullOrWhiteSpace(dir) &&
                    !_recentProjectDirs.Contains(dir.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    _recentProjectDirs.Add(dir.Trim());
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(s.DepthSource) &&
            Enum.TryParse<DepthSourceKind>(s.DepthSource, ignoreCase: true, out var kind))
        {
            var match = DepthSourceOptions.FirstOrDefault(o => o.Kind == kind);
            if (match is not null)
                SelectedDepthSource = match;
        }
    }

    private void PopulateProjectAndDepthSettings(AppSettingsDto dto)
    {
        dto.LastProjectPath = HasActiveProject ? ProjectRootPath : _savedLastProjectPath;
        dto.ActiveRunNumber = SelectedRunNumber;
        dto.DepthSource = (SelectedDepthSource?.Kind ?? DepthSourceKind.Manual).ToString();
        dto.DepthStepDz = DepthStepDzM;
        dto.DepthRemoteHost = DepthRemoteHost;
        dto.DepthRemotePort = DepthRemotePort;
        dto.WitsmlServerUrl = WitsmlServerUrl;
        dto.LogChartIsDepthMode = LogChartIsDepthMode;
        dto.RecentProjectDirs = _recentProjectDirs.Count > 0 ? new List<string>(_recentProjectDirs) : null;
    }

    partial void OnSelectedDepthSourceChanged(DepthSourceOption value)
    {
        if (value is null) return;
        OnPropertyChanged(nameof(IsManualDepthSource));
        OnPropertyChanged(nameof(IsTcpDepthSource));
        if (!_isLoadingState)
        {
            if (value.DefaultPort > 0)
                DepthRemotePort = value.DefaultPort;
            _ = SwitchDepthSourceInternalAsync(value.Kind, autoConnectTcp: false);
        }
        SaveSettingsIfReady();
    }

    partial void OnLogChartIsDepthModeChanged(bool value)
    {
        OnPropertyChanged(nameof(LogChartIsTimeMode));
        LogChartRenderRevision++;
        SaveSettingsIfReady();
    }

    partial void OnShowAllRunsInSurveyTableChanged(bool value)
    {
        RefreshSurveyTableView();
    }

    partial void OnWellFieldNameChanged(string value) => UpdateUnsavedProjectChangesState();
    partial void OnWellPadNameChanged(string value) => UpdateUnsavedProjectChangesState();
    partial void OnWellNameChanged(string value) => UpdateUnsavedProjectChangesState();
    partial void OnWellboreNameChanged(string value) => UpdateUnsavedProjectChangesState();
    partial void OnWellOperatorNameChanged(string value) => UpdateUnsavedProjectChangesState();
    partial void OnWellTimeZoneChanged(string value)
    {
        WellTimeZoneError = WitsmlXmlSerializer.IsValidTimeZone(value)
            ? string.Empty
            : "Не задан или некорректен стандартный часовой пояс скважины (Z или ±HH:MM, например +05:00)";
        UpdateUnsavedProjectChangesState();
    }
    partial void OnWellboreRefHopNtChanged(double value) => UpdateUnsavedProjectChangesState();
    partial void OnWellboreRefDipDegChanged(double value) => UpdateUnsavedProjectChangesState();
    partial void OnWellboreRefDecDegChanged(double value) => UpdateUnsavedProjectChangesState();
    partial void OnWellboreMeridianConvDegChanged(double value) => UpdateUnsavedProjectChangesState();
    partial void OnWellboreRefAzOpDegChanged(double value) => UpdateUnsavedProjectChangesState();
    partial void OnWellborePlannedMdMChanged(double value) => UpdateUnsavedProjectChangesState();
    partial void OnBhaDescriptionChanged(string value) => UpdateUnsavedProjectChangesState();
    partial void OnBhaBitDiameterMmChanged(double value) => UpdateUnsavedProjectChangesState();
    partial void OnOffsetMkonecZtsMChanged(double value) => UpdateUnsavedProjectChangesState();
    partial void OnOffsetMkonecGkZtsMChanged(double value) => UpdateUnsavedProjectChangesState();
    partial void OnOffsetMkonecNdmMChanged(double value) => UpdateUnsavedProjectChangesState();

    private void UpdateUnsavedProjectChangesState()
    {
        if (_activeProject is null)
        {
            HasUnsavedProjectChanges = false;
            return;
        }

        static bool StrDiff(string? a, string? b) =>
            !string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.Ordinal);

        static bool DblDiff(double a, double b) =>
            Math.Abs(a - b) > 1e-6;

        bool dirty =
            StrDiff(WellFieldName, _activeProject.Well.Field) ||
            StrDiff(WellPadName, _activeProject.Well.Pad) ||
            StrDiff(WellName, _activeProject.Well.Name) ||
            StrDiff(WellOperatorName, _activeProject.Well.OperatorName) ||
            StrDiff(WellTimeZone.Trim(), _activeProject.Well.TimeZone) ||
            StrDiff(WellboreName, _activeProject.Wellbore.Name) ||
            DblDiff(WellboreRefHopNt, _activeProject.Wellbore.RefHopNt) ||
            DblDiff(WellboreRefDipDeg, _activeProject.Wellbore.RefDipDeg) ||
            DblDiff(WellboreRefDecDeg, _activeProject.Wellbore.RefDecDeg) ||
            DblDiff(WellboreMeridianConvDeg, _activeProject.Wellbore.MeridianConvergenceDeg) ||
            DblDiff(WellboreRefAzOpDeg, _activeProject.Wellbore.RefAzOpDeg) ||
            DblDiff(WellborePlannedMdM, _activeProject.Wellbore.PlannedMdM) ||
            WellboreHasTieIn != _activeProject.Wellbore.HasTieIn ||
            (WellboreHasTieIn && (
                DblDiff(WellboreTieInMdM, _activeProject.Wellbore.TieInMdM) ||
                DblDiff(WellboreTieInIncDeg, _activeProject.Wellbore.TieInInclinationDeg) ||
                DblDiff(WellboreTieInAzDeg, _activeProject.Wellbore.TieInAzimuthTrueDeg) ||
                DblDiff(WellboreTieInTvdM, _activeProject.Wellbore.TieInTvdM) ||
                DblDiff(WellboreTieInNorthM, _activeProject.Wellbore.TieInNorthM) ||
                DblDiff(WellboreTieInEastM, _activeProject.Wellbore.TieInEastM)));

        var run = _activeProject.GetActiveRun();
        if (!dirty && run is not null)
        {
            dirty =
                StrDiff(BhaDescription, run.BhaRun.BhaDescription) ||
                DblDiff(BhaBitDiameterMm, run.BhaRun.BitDiameterMm) ||
                DblDiff(OffsetMkonecZtsM, run.BhaRun.Offsets.MkonecZtsM) ||
                DblDiff(OffsetMkonecGkZtsM, run.BhaRun.Offsets.MkonecGkZtsM) ||
                DblDiff(OffsetMkonecNdmM, run.BhaRun.Offsets.MkonecNdmM) ||
                DblDiff(RunDlsWarnDegPer30m, run.BhaRun.DlsWarnDegPer30m) ||
                DblDiff(RunDlsCriticalDegPer30m, run.BhaRun.DlsCriticalDegPer30m);
        }

        HasUnsavedProjectChanges = dirty || _activeProject.IsProjectSaveIncomplete ||
            _activeProject.HasPassportSaveFailure;
    }

    private async Task SwitchDepthSourceInternalAsync(DepthSourceKind kind, bool autoConnectTcp)
    {
        await _depthDispatcher.SwitchSourceAsync(
            kind,
            DepthRemoteHost,
            DepthRemotePort,
            autoConnectTcp: autoConnectTcp);
    }

    private void OnSensorDepthsUpdated(object? sender, SensorDepths d)
    {
        _archive?.ObserveDepth(d, _depthDispatcher.Offsets);
        IDspEngineClient? eng = _engine;
        if (eng is not null)
        {
            var now = DateTimeOffset.UtcNow;
            try
            {
                PushAzimuthContextToEngine(eng, d, now);
                PushRmContextFrameContextToEngine(eng, d, now);
            }
            catch (ObjectDisposedException) { }
        }
        _dispatchToUi(() =>
        {
            BottomHoleMdM = Math.Round(d.BottomHoleMdM, 2);
            BitMdM = Math.Round(d.BitMdM, 2);
            ZtsSensorMdM = Math.Round(d.ZtsMdM, 2);
            GkZtsSensorMdM = Math.Round(d.GkZtsMdM, 2);
            NdmSensorMdM = Math.Round(d.NdmMdM, 2);
            if (d.Source == DepthSourceKind.Manual)
                ManualDepthInputM = BitMdM;
            RefreshBitForecastOnly();
        });
    }

    private void OnDepthStatusChanged(object? sender, string status)
    {
        _dispatchToUi(() => DepthStatusText = status);
    }

    private SensorOffsets BuildCurrentOffsets() => new()
    {
        MkonecZtsM = Math.Max(0.0, OffsetMkonecZtsM),
        MkonecGkZtsM = Math.Max(0.0, OffsetMkonecGkZtsM),
        MkonecNdmM = Math.Max(0.0, OffsetMkonecNdmM)
    };

    // ==================== PROJECT LIFECYCLE API & COMMANDS ====================

    public WellProjectWorkspace CreateProjectInDirectory(string parentDirectory, string timeZone, bool createNamedSubfolder = true)
    {
        if (!WitsmlXmlSerializer.IsValidTimeZone(timeZone))
            throw new InvalidOperationException("Укажите стандартный часовой пояс скважины (<timeZone>, Z или ±HH:MM).");

        EnsureCurrentProjectFlushedBeforeSwitch();
        var well = new WellPassport
        {
            Field = WellFieldName,
            Pad = WellPadName,
            Name = WellName,
            OperatorName = WellOperatorName,
            TimeZone = timeZone.Trim()
        };
        var wb = new WellborePassport
        {
            Name = WellboreName,
            RefHopNt = WellboreRefHopNt,
            RefDipDeg = WellboreRefDipDeg,
            RefDecDeg = WellboreRefDecDeg,
            MeridianConvergenceDeg = WellboreMeridianConvDeg,
            RefAzOpDeg = WellboreRefAzOpDeg,
            PlannedMdM = WellborePlannedMdM
        };
        var ws = _projectStore.CreateProject(parentDirectory, well, wb, initialRun: null, createNamedSubfolder);
        AttachWorkspace(ws);
        AppendEventLog("ПРОЕКТ", $"Создан заезд WITSML: {Path.GetFileName(ws.RootDirectory)} (рейсы отсутствуют).");
        StatusBanner = $"Создан заезд WITSML: {ws.Well.Name} / {ws.Wellbore.Name} (рейсы отсутствуют — создайте рейс)";
        SaveSettingsIfReady();
        return ws;
    }

    public CreateVisitDialogViewModel BuildCreateVisitDialogViewModel(string? startupNotice = null)
    {
        var dirs = new List<string>(_recentProjectDirs);
        if (!string.IsNullOrWhiteSpace(ProjectRootPath))
        {
            string? parent = Path.GetDirectoryName(ProjectRootPath);
            if (!string.IsNullOrWhiteSpace(parent) && !dirs.Contains(parent, StringComparer.OrdinalIgnoreCase))
                dirs.Insert(0, parent);
        }

        return new CreateVisitDialogViewModel(
            recentWorkDirs: dirs,
            defaultRefHopNt: WellboreRefHopNt,
            defaultRefDipDeg: WellboreRefDipDeg,
            defaultRefDecDeg: WellboreRefDecDeg,
            defaultMeridianConvDeg: WellboreMeridianConvDeg,
            defaultRefAzOpDeg: WellboreRefAzOpDeg,
            defaultPlannedMdM: WellborePlannedMdM,
            startupNotice: startupNotice);
    }

    public WellProjectWorkspace CreateProjectFromDialogResult(CreateVisitDialogResult result)
    {
        _recentProjectDirs.Clear();
        foreach (string dir in result.UpdatedWorkDirs)
        {
            if (!string.IsNullOrWhiteSpace(dir) &&
                !_recentProjectDirs.Contains(dir.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                _recentProjectDirs.Add(dir.Trim());
            }
        }

        EnsureCurrentProjectFlushedBeforeSwitch();
        var ws = _projectStore.CreateProject(
            result.FullProjectDirectory,
            result.Well,
            result.Wellbore,
            initialRun: null,
            createNamedSubfolder: false);

        AttachWorkspace(ws);
        AppendEventLog("ПРОЕКТ", $"Создан заезд WITSML: {Path.GetFileName(ws.RootDirectory)} ({ws.Well.Field} / {ws.Well.Name} / {ws.Wellbore.Name}), рейсов: 0");
        StatusBanner = $"Создан заезд WITSML: {ws.Well.Name} / {ws.Wellbore.Name} (рейсы отсутствуют — создайте рейс)";
        SaveSettingsIfReady();
        return ws;
    }

    public WellProjectWorkspace LoadProjectFromDirectory(string projectDirectory, int? selectRunNumber = null)
    {
        // Flush ALL unflushed data (including frames 1..9 and failed writes) BEFORE reopening.
        // If disk persistence fails, refuse to silently drop unsaved data and keep old workspace intact.
        EnsureCurrentProjectFlushedBeforeSwitch();
        var ws = _projectStore.OpenProject(projectDirectory);
        if (selectRunNumber.HasValue && ws.Runs.Any(r => r.BhaRun.RunNumber == selectRunNumber.Value))
            ws.ActiveRunNumber = selectRunNumber.Value;

        AttachWorkspace(ws);
        AppendEventLog("ПРОЕКТ", $"Открыт заезд WITSML: {Path.GetFileName(ws.RootDirectory)} (рейсов: {ws.Runs.Count})");
        if (!ws.Well.IsTimeZoneConfirmed)
        {
            StatusBanner = $"Открыт заезд {ws.Well.Name}: не задан часовой пояс скважины (<timeZone>) — укажите и сохраните паспорт";
            AppendEventLog("WITSML", "В старом well.xml отсутствует обязательный <timeZone>; требуется подтверждение часового пояса скважины перед сохранением или отправкой в ЦСБ.");
        }
        else
        {
            StatusBanner = ws.Runs.Count > 0
                ? $"Открыт заезд: {ws.Well.Name} / {ws.Wellbore.Name} (Рейс {ws.ActiveRunNumber:D2})"
                : $"Открыт заезд: {ws.Well.Name} / {ws.Wellbore.Name} (рейсов нет)";
        }
        SaveSettingsIfReady();
        return ws;
    }

    private CancellationToken GetOutboxSyncToken()
    {
        lock (_outboxSyncLock)
        {
            _outboxSyncCts ??= new CancellationTokenSource();
            return _outboxSyncCts.Token;
        }
    }

    private void ResetOutboxSyncCts(bool createNew)
    {
        CancellationTokenSource? oldCts;
        lock (_outboxSyncLock)
        {
            oldCts = _outboxSyncCts;
            _outboxSyncCts = createNew ? new CancellationTokenSource() : null;
        }
        if (oldCts is not null)
        {
            try { oldCts.Cancel(); } catch { }
            oldCts.Dispose();
        }
    }

    private void AttachWorkspace(WellProjectWorkspace ws)
    {
        var previous = _activeProject;
        if (previous is not null && !ReferenceEquals(previous, ws))
        {
            // For a same-directory reopen the latest persisted queue must be loaded
            // before detaching the old instance. Failure leaves the previous workspace
            // attached and its token untouched, not a stale or empty replacement queue.
            _projectStore.TransferWorkspaceOutbox(previous, ws);
            ResetOutboxSyncCts(createNew: true);
        }

        _activeProject = ws;
        _pendingMissingProjectNotice = null;
        HasActiveProject = true;
        ProjectRootPath = ws.RootDirectory;
        _savedLastProjectPath = ws.RootDirectory;
        ProjectHeaderBadge = $"{ws.Well.Field} / {ws.Well.Name} ({ws.Wellbore.Name})";

        WellFieldName = ws.Well.Field;
        WellPadName = ws.Well.Pad;
        WellName = ws.Well.Name;
        WellboreName = ws.Wellbore.Name;
        WellOperatorName = ws.Well.OperatorName;
        WellTimeZone = ws.Well.TimeZone;
        WellTimeZoneMissing = !ws.Well.IsTimeZoneConfirmed;
        WellTimeZoneError = ws.Well.IsTimeZoneConfirmed
            ? string.Empty
            : "Не задан стандартный часовой пояс скважины (<timeZone>, формат Z или ±HH:MM) — подтвердите перед сохранением или отправкой";
        WellboreRefHopNt = ws.Wellbore.RefHopNt;
        WellboreRefDipDeg = ws.Wellbore.RefDipDeg;
        WellboreRefDecDeg = ws.Wellbore.RefDecDeg;
        WellboreMeridianConvDeg = ws.Wellbore.MeridianConvergenceDeg;
        WellboreRefAzOpDeg = ws.Wellbore.RefAzOpDeg;
        WellborePlannedMdM = ws.Wellbore.PlannedMdM;
        SyncWellboreTieInFromPassport(ws.Wellbore);
        SyncPlanFromActiveProject();

        ProjectRuns.Clear();
        foreach (var r in ws.Runs)
            ProjectRuns.Add(r);

        SelectRunInternal(ws.ActiveRunNumber);
        UpdateUnsavedProjectChangesState();
        RefreshProjectViews();
        ApplyLiveConfigIfRunning();
    }

    private TelemetryArchive? _archive;
    private string? _archiveRun;
    private readonly object _archiveCloseLock = new();
    private Task _archiveCloseChain = Task.CompletedTask;
    internal bool LastArchiveCloseTimedOut { get; private set; }
    [ObservableProperty] private string _archiveStatus = "Для записи УСО32 выберите рейс";
    [ObservableProperty] private bool _showArchive;
    [ObservableProperty] private string[] _archiveRows = [];

    private void CloseArchive(bool waitSynchronously = false)
    {
        _archiveRun = null;
        var prev = Interlocked.Exchange(ref _archive, null);
        ArchiveRows = [];
        ShowArchive = false;
        ArchiveStatus = "Для записи УСО32 выберите рейс";

        if (prev is not null)
        {
            if (waitSynchronously)
            {
                prev.Dispose();
                if (prev.LastCloseTimedOut)
                {
                    LastArchiveCloseTimedOut = true;
                    _dispatchToUi(() => StatusBanner = "Предупреждение: запись архива УСО32 не успела завершиться за 10 с");
                }
            }
            else
            {
                lock (_archiveCloseLock)
                {
                    var prior = _archiveCloseChain;
                    _archiveCloseChain = Task.Run(async () =>
                    {
                        try { await prior.ConfigureAwait(false); } catch { }
                        try { await prev.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception ex)
                        {
                            _dispatchToUi(() => StatusBanner = $"Ошибка закрытия архива УСО32: {ex.Message}");
                        }
                    });
                }
            }
        }

        if (waitSynchronously)
        {
            Task pendingClose;
            lock (_archiveCloseLock)
                pendingClose = _archiveCloseChain;
            try
            {
                if (!pendingClose.Wait(TimeSpan.FromSeconds(10)))
                {
                    LastArchiveCloseTimedOut = true;
                    _dispatchToUi(() => StatusBanner = "Предупреждение: фоновое закрытие архива УСО32 превысило 10 с");
                }
            }
            catch (Exception ex)
            {
                _dispatchToUi(() => StatusBanner = $"Ошибка закрытия архива УСО32: {ex.Message}");
            }
        }
    }

    private void OpenArchive(string? path)
    {
        if (path == _archiveRun) return;
        CloseArchive();
        if (string.IsNullOrWhiteSpace(path)) return;
        _archiveRun = path;
        ArchiveStatus = "Архив УСО32 · ожидание данных";
        _archive = new TelemetryArchive(path, message => _dispatchToUi(() =>
        {
            if (_archiveRun != path) return;
            ArchiveStatus = message;
            if (ShowArchive) _ = LoadArchiveAsync();
        }));
    }

    [RelayCommand]
    private void RebuildArchive() => _archive?.Rebuild();

    [RelayCommand]
    private async Task ToggleArchiveAsync()
    {
        ShowArchive = !ShowArchive;
        if (ShowArchive) await LoadArchiveAsync();
    }

    private async Task LoadArchiveAsync()
    {
        var path = _archiveRun;
        var binding = Volatile.Read(ref _toolfaceRun);
        if (path is null || binding.Run is not RunWorkspace run ||
            !string.Equals(run.RunDirectory, path, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var rows = await Task.Run(() => TelemetryArchive.ReadForDisplay(path, binding.Offset).OrderBy(f => f.SpUtc)
                .SelectMany(f => f.Measurements.Select(m =>
                {
                    var stamp = m.MeasurementUtc?.ToString("HH:mm:ss.fff") ?? "—";
                    var depth = m.Depth?.Sensor?.ToString("F2") ?? "—";
                    string source = f.PredictedSp ? "прогноз СП" : f.Historical ? "архив" : "поток";
                    string value = double.IsFinite(m.Value) ? m.Value.ToString("G6") : "—";
                    return $"{f.SpUtc:dd.MM HH:mm:ss.fff}   {source}   {m.Channel,-12} {m.Vector,4}   {value,10}   {stamp,12}   {depth,9}   {m.Reliability,3}%   {m.Quality} {m.Depth?.Status}";
                })).ToArray());
            if (_archiveRun == path && ReferenceEquals(binding, Volatile.Read(ref _toolfaceRun))) ArchiveRows = rows;
        }
        catch (Exception ex)
        {
            if (_archiveRun == path && ReferenceEquals(binding, Volatile.Read(ref _toolfaceRun)))
                ArchiveStatus = "Ошибка чтения архива УСО32 — " + ex.Message;
        }
    }

    private void SelectRunInternal(int runNumber)
    {
        if (_activeProject is null) return;
        ProjectHeaderBadge = $"{_activeProject.Well.Field} / {_activeProject.Well.Name} ({_activeProject.Wellbore.Name})";

        var run = _activeProject.Runs.FirstOrDefault(r => r.BhaRun.RunNumber == runNumber)
                  ?? _activeProject.Runs.LastOrDefault();
        BindToolfaceRun(run, run?.BhaRun.ToolfaceOffsetDeg ?? 0.0);
        RestoreCurrentMeasurementsForRun(run);
        RestoreEventLogForRun(run);
        OpenArchive(run?.RunDirectory);
        if (run is null)
        {
            _activeProject.ActiveRunNumber = 0;
            SelectedRunNumber = 0;
            HasActiveRun = false;
            ActiveRunBadge = "Рейсов нет";
            _depthDispatcher.UpdateOffsets(BuildCurrentOffsets());
            _depthDispatcher.ResetDrillingTracker(null);
            UpdateUnsavedProjectChangesState();
            return;
        }

        _activeProject.ActiveRunNumber = run.BhaRun.RunNumber;
        SelectedRunNumber = run.BhaRun.RunNumber;
        HasActiveRun = true;
        ActiveRunBadge = run.RunCode;

        BhaDescription = run.BhaRun.BhaDescription;
        BhaBitDiameterMm = run.BhaRun.BitDiameterMm;
        OffsetMkonecZtsM = run.BhaRun.Offsets.MkonecZtsM;
        OffsetMkonecGkZtsM = run.BhaRun.Offsets.MkonecGkZtsM;
        OffsetMkonecNdmM = run.BhaRun.Offsets.MkonecNdmM;
        RunDlsWarnDegPer30m = run.BhaRun.DlsWarnDegPer30m;
        RunDlsCriticalDegPer30m = run.BhaRun.DlsCriticalDegPer30m;
        try { _engine?.ResetRmContextState(); } catch (ObjectDisposedException) { }
        OpenFieldDiagnostics(run.RawDirectory, run.BhaRun.RunNumber);

        _depthDispatcher.UpdateOffsets(run.BhaRun.Offsets);
        double lastBit = run.DepthLogs.Count > 0 ? run.DepthLogs[^1].BitMdM : run.BhaRun.EndMdM;
        _depthDispatcher.ResetDrillingTracker(lastBit > 0 ? lastBit : null);

        if (_depthDispatcher.ActiveSourceKind == DepthSourceKind.Manual && lastBit > 0 && BitMdM <= 0)
            _depthDispatcher.ManualProvider.SetDepth(lastBit, lastBit);

        UpdateUnsavedProjectChangesState();
    }

    [RelayCommand]
    private async Task CreateProjectAsync()
    {
        if (ShowCreateVisitDialogAsync is not null)
        {
            var dialogVm = BuildCreateVisitDialogViewModel();
            CreateVisitDialogResult? result = await ShowCreateVisitDialogAsync(dialogVm);
            if (result is null) return;

            try
            {
                CreateProjectFromDialogResult(result);
            }
            catch (Exception ex)
            {
                StatusBanner = $"Ошибка создания заезда: {ex.Message}";
                AppendEventLog("ПРОЕКТ", StatusBanner);
            }
            return;
        }

        // Without the create-visit dialog there is no explicit timezone confirmation
        // for the NEW well. Do not copy the previously active well's passport/zone.
        StatusBanner = "Заезд не создан: требуется диалог ввода паспорта и подтверждения часового пояса скважины.";
    }

    [RelayCommand]
    private async Task OpenProjectAsync()
    {
        if (PickProjectFolderAsync is null) return;
        string? projectDir = await PickProjectFolderAsync("Выберите папку заезда WITSML (содержащую well.xml)");
        if (string.IsNullOrWhiteSpace(projectDir)) return;

        try
        {
            LoadProjectFromDirectory(projectDir);
        }
        catch (Exception ex)
        {
            StatusBanner = $"Ошибка открытия заезда: {ex.Message}";
            AppendEventLog("ПРОЕКТ", StatusBanner);
        }
    }

    public CreateRunDialogViewModel BuildCreateRunDialogViewModel()
    {
        if (_activeProject is null)
            throw new InvalidOperationException("Нет активного заезда для создания рейса.");

        int nextRunNumber = _activeProject.Runs.Count == 0
            ? 1
            : _activeProject.Runs.Max(r => r.BhaRun.RunNumber) + 1;

        var prevRun = _activeProject.GetActiveRun() ?? _activeProject.Runs.LastOrDefault();
        double defaultStartMd = prevRun is not null
            ? Math.Max(prevRun.BhaRun.EndMdM, prevRun.DepthLogs.Count > 0 ? prevRun.DepthLogs[^1].BitMdM : prevRun.BhaRun.StartMdM)
            : Math.Max(0.0, BitMdM);

        string summary = $"{_activeProject.Well.Field} / {_activeProject.Well.Pad} / {_activeProject.Well.Name} ({_activeProject.Wellbore.Name})";
        return new CreateRunDialogViewModel(
            projectSummaryTitle: summary,
            projectRootDirectory: _activeProject.RootDirectory,
            nextRunNumber: nextRunNumber,
            defaultBhaDescription: BhaDescription,
            defaultBitDiameterMm: BhaBitDiameterMm,
            defaultStartMdM: defaultStartMd,
            defaultOffsets: BuildCurrentOffsets());
    }

    public RunWorkspace CreateRunFromDialogResult(CreateRunDialogResult result)
    {
        if (_activeProject is null)
            throw new InvalidOperationException("Нет активного заезда для создания рейса.");

        if (!_projectStore.HasPersistedWellTimeZone(_activeProject) ||
            !string.Equals(WellTimeZone.Trim(), _activeProject.Well.TimeZone, StringComparison.Ordinal))
        {
            string msg = "Перед созданием рейса и сохранением паспорта укажите и подтвердите стандартный часовой пояс скважины (<timeZone>, Z или ±HH:MM).";
            StatusBanner = msg;
            throw new InvalidOperationException(msg);
        }

        if (!TrySaveProjectDocuments(out string saveError))
            throw new InvalidOperationException(saveError);

        var nextRun = _projectStore.CreateNextRun(_activeProject, result.BhaRun);
        _projectStore.SaveRunDocuments(_activeProject, nextRun, enqueueOutbox: false);
        _projectStore.RebuildAndSaveSummaries(_activeProject);

        ProjectRuns.Add(nextRun);
        SelectRunInternal(nextRun.BhaRun.RunNumber);
        RefreshProjectViews();
        AppendEventLog("ПРОЕКТ", $"Создан и сохранён рейс {nextRun.RunCode} ({nextRun.BhaRun.Name}, {nextRun.BhaRun.BhaDescription}) -> bharun.xml.");
        StatusBanner = $"Создан и сохранён рейс: {nextRun.RunCode} (bharun.xml)";
        SaveSettingsIfReady();
        return nextRun;
    }

    [RelayCommand]
    private async Task CreateNewRunAsync()
    {
        if (_activeProject is null)
        {
            StatusBanner = "Сначала создайте или откройте заезд WITSML.";
            return;
        }

        if (!_projectStore.HasPersistedWellTimeZone(_activeProject) ||
            !string.Equals(WellTimeZone.Trim(), _activeProject.Well.TimeZone, StringComparison.Ordinal))
        {
            StatusBanner = "Перед созданием рейса подтвердите и успешно сохраните паспорт скважины (<timeZone>).";
            return;
        }

        if (ShowCreateRunDialogAsync is not null)
        {
            var dialogVm = BuildCreateRunDialogViewModel();
            CreateRunDialogResult? result = await ShowCreateRunDialogAsync(dialogVm);
            if (result is null) return;

            try
            {
                CreateRunFromDialogResult(result);
            }
            catch (Exception ex)
            {
                StatusBanner = $"Ошибка создания рейса: {ex.Message}";
                AppendEventLog("ПРОЕКТ", StatusBanner);
            }
            return;
        }

        // A missing/unwired dialog must not quietly create a run with an unconfirmed zero.
        StatusBanner = "Рейс не создан: нужен диалог ввода и подтверждения сдвига метки отклонителя.";
    }

    [RelayCommand]
    private void SelectRun(int runNumber)
    {
        if (_activeProject is null) return;
        SelectRunInternal(runNumber);
        RefreshProjectViews();
        AppendEventLog("ПРОЕКТ", $"Активный рейс переключён на {ActiveRunBadge}.");
        SaveSettingsIfReady();
    }

    [RelayCommand(CanExecute = nameof(CanSaveProjectDocuments))]
    private void SaveProjectDocuments() => TrySaveProjectDocuments(out _);

    private bool TrySaveProjectDocuments(out string error)
    {
        var project = _activeProject;
        if (project is null)
        {
            StatusBanner = error = "Нет открытого заезда для сохранения.";
            return false;
        }

        if (!WitsmlXmlSerializer.IsValidTimeZone(WellTimeZone))
        {
            WellTimeZoneMissing = !_projectStore.HasPersistedWellTimeZone(project);
            WellTimeZoneError = "Не задан или некорректен стандартный часовой пояс скважины (Z или ±HH:MM, например +05:00)";
            StatusBanner = error = "Невозможно сохранить well.xml: укажите стандартный часовой пояс скважины (<timeZone>).";
            return false;
        }

        // Keep drafts distinct from the committed passports until the store writes them.
        var well = project.Well.Clone();
        well.Field = WellFieldName;
        well.Pad = WellPadName;
        well.Name = WellName;
        well.OperatorName = WellOperatorName;
        well.TimeZone = WellTimeZone.Trim();

        var wellbore = project.Wellbore.Clone();
        wellbore.Name = WellboreName;
        wellbore.RefHopNt = WellboreRefHopNt;
        wellbore.RefDipDeg = WellboreRefDipDeg;
        wellbore.RefDecDeg = WellboreRefDecDeg;
        wellbore.MeridianConvergenceDeg = WellboreMeridianConvDeg;
        wellbore.RefAzOpDeg = WellboreRefAzOpDeg;
        wellbore.PlannedMdM = WellborePlannedMdM;
        ApplyWellboreTieInToPassport(wellbore);

        project.IsProjectSaveIncomplete = true;
        var run = project.GetActiveRun();
        try
        {
            _projectStore.SavePassports(project, well, wellbore);
            if (run is not null)
            {
                run.BhaRun.BhaDescription = BhaDescription;
                run.BhaRun.BitDiameterMm = BhaBitDiameterMm;
                run.BhaRun.Offsets = BuildCurrentOffsets();
                run.BhaRun.DlsWarnDegPer30m = RunDlsWarnDegPer30m;
                run.BhaRun.DlsCriticalDegPer30m = RunDlsCriticalDegPer30m;
                _projectStore.SaveRunDocuments(project, run, enqueueOutbox: false);
                _depthDispatcher.UpdateOffsets(run.BhaRun.Offsets);
            }

            _projectStore.RebuildAndSaveSummaries(project);
            project.IsProjectSaveIncomplete = false;
        }
        catch (Exception ex)
        {
            // Leave retry enabled, keep the old committed passport when its write failed,
            // and block outgoing traffic/run creation until the complete save succeeds.
            StatusBanner = error = $"Не удалось сохранить документы WITSML: {ex.Message}. Повторите сохранение паспорта.";
            WellTimeZoneMissing = !project.Well.IsTimeZoneConfirmed || project.HasPassportSaveFailure ||
                                  project.IsProjectSaveIncomplete;
            WellTimeZoneError = error;
            UpdateUnsavedProjectChangesState();
            return false;
        }

        WellTimeZone = project.Well.TimeZone;
        WellTimeZoneMissing = false;
        WellTimeZoneError = string.Empty;
        ProjectHeaderBadge = $"{project.Well.Field} / {project.Well.Name} ({project.Wellbore.Name})";
        UpdateUnsavedProjectChangesState();
        RefreshProjectViews();
        ApplyLiveConfigIfRunning();
        AppendEventLog("WITSML", run is not null
            ? "Документы заезда и КНБК (bharun.xml / well.xml / wellbore.xml) сохранены."
            : "Документы заезда (well.xml / wellbore.xml) сохранены (рейсы отсутствуют).");
        StatusBanner = "Документы WITSML сохранены.";
        error = string.Empty;
        return true;
    }

    // ==================== STATIC SURVEY CAPTURE & MANAGEMENT ====================

    [RelayCommand]
    public void CaptureStaticSurvey()
    {
        if (_activeProject is null)
        {
            StatusBanner = "Откройте или создайте заезд WITSML перед фиксацией замера статики.";
            return;
        }

        var run = _activeProject.GetActiveRun();
        if (run is null)
        {
            StatusBanner = "Сначала создайте рейс (+ Новый рейс) перед фиксацией замера статики.";
            return;
        }

        var depths = _depthDispatcher.CurrentDepths;
        var f = _lastCompletedFrame;
        var az = LastAzimuthResult;

        double azTrue = az is not null
            ? (az.HasValidCorrection ? az.TrueAzDeg : double.NaN)
            : (f is not null
                ? (f.AzTrueDeg > -9000 ? f.AzTrueDeg : double.NaN)
                : AzimuthDeg);
        double azMag = az is not null
            ? (az.HasValidCorrection ? az.CorrMagAzDeg : double.NaN)
            : (f is not null
                ? (f.AzKorrDeg > -9000 ? f.AzKorrDeg : double.NaN)
                : double.NaN);
        double azRaw = az is not null
            ? az.RawMagAzDeg
            : (f is not null
                ? (f.AzRawDeg > -9000 ? f.AzRawDeg : double.NaN)
                : double.NaN);

        // ZBT-AMK convention: QUAL_STAT == 0 is OK, QUAL_STAT == 1 is downhole static error.
        bool staticQualityOk = (f is null || f.QualStat == 0) && (az is null || az.HasValidCorrection);

        var station = new TrajectoryStationRecord
        {
            RunNumber = run.BhaRun.RunNumber,
            UidBhaRun = run.BhaRun.UidBhaRun,
            TimestampUtc = DateTimeOffset.UtcNow,
            BitMdM = depths.BitMdM,
            MdM = depths.ZtsMdM,
            InclinationDeg = f?.ZuDeg ?? ZuDeg,
            AzimuthTrueDeg = azTrue,
            AzimuthMagDeg = azMag,
            AzimuthRawDeg = azRaw,
            OtkStaticDeg = f?.OtkStatDeg ?? double.NaN,
            ZuNdmDeg = f is not null && IsNdmVisible ? f.ZuNdmDeg : double.NaN,
            Gx = f?.Gx ?? 0.0,
            Gy = f?.Gy ?? 0.0,
            Gz = f?.Gz ?? 0.0,
            GTotal = f?.GTotal ?? GTotal,
            Hx = f?.Hx ?? 0.0,
            Hy = f?.Hy ?? 0.0,
            Hz = f?.Hz ?? 0.0,
            HTotal = f?.HTotal ?? HTotal,
            DipCalcDeg = f?.DipCalcDeg ?? DipCalcDeg,
            RefHopNt = _activeProject.Wellbore.RefHopNt,
            RefGravityG = _activeProject.Wellbore.RefGravityG,
            QualityPct = SyncCorrPct,
            CrcValid = f?.CrcValid ?? 1,
            IsApproved = staticQualityOk
        };

        _projectStore.AddOrUpdateStation(_activeProject, run, station);
        PublishStaticSurveyToWits(station);
        RefreshProjectViews();
        AppendEventLog("СТАТИКА", $"Зафиксирован замер MD={station.MdM:F2} м (ЗУ={station.InclinationDeg:F2}°, Аз={station.AzimuthTrueDeg:F2}°).");
        StatusBanner = $"Замер статики записан в trajectory_run{run.BhaRun.RunNumber:D2}.xml и trajectory_survey.xml.";
    }

    [RelayCommand]
    private void ToggleSurveyApproval(string? stationUid)
    {
        if (_activeProject is null || string.IsNullOrWhiteSpace(stationUid)) return;
        var row = SurveyStations.FirstOrDefault(s => string.Equals(s.Uid, stationUid, StringComparison.Ordinal));
        if (row is null) return;

        bool nextState = !row.IsApproved;
        if (_projectStore.SetStationApproved(_activeProject, stationUid, nextState))
        {
            RefreshProjectViews();
            AppendEventLog("СТАТИКА", $"Замер MD={row.MdM:F2} м помечен как {(nextState ? "ПОДТВЕРЖДЁН" : "БРАК")}.");
        }
    }

    [RelayCommand]
    private void DeleteSurveyStation(string? stationUid)
    {
        if (_activeProject is null || string.IsNullOrWhiteSpace(stationUid)) return;
        if (_projectStore.DeleteStation(_activeProject, stationUid))
        {
            RefreshProjectViews();
            AppendEventLog("СТАТИКА", $"Удалён замер ({stationUid}). Сводная траектория пересчитана.");
        }
    }

    // ==================== DEPTH COMMANDS ====================

    [RelayCommand]
    private void ApplyManualDepth()
    {
        if (_depthDispatcher.ActiveSourceKind != DepthSourceKind.Manual)
            SelectedDepthSource = DepthSourceOptions[0];

        _depthDispatcher.ManualProvider.SetDepth(ManualDepthInputM);
    }

    [RelayCommand]
    private void StepManualDepth(string? signText)
    {
        if (_depthDispatcher.ActiveSourceKind != DepthSourceKind.Manual)
            SelectedDepthSource = DepthSourceOptions[0];

        double sign = signText == "-" ? -1.0 : 1.0;
        _depthDispatcher.ManualProvider.StepBy(sign * Math.Abs(DepthStepDzM));
    }

    [RelayCommand]
    private async Task ConnectDepthTcpAsync()
    {
        if (SelectedDepthSource is null || SelectedDepthSource.Kind == DepthSourceKind.Manual)
            return;

        await SwitchDepthSourceInternalAsync(SelectedDepthSource.Kind, autoConnectTcp: true);
        AppendEventLog("ГЛУБИНА", $"Подключение {SelectedDepthSource.DisplayName} -> {DepthRemoteHost}:{DepthRemotePort}");
    }

    [RelayCommand]
    private void SetLogChartMode(string? mode)
    {
        LogChartIsDepthMode = !string.Equals(mode, "Time", StringComparison.OrdinalIgnoreCase);
    }

    // ==================== OUTBOX & EXPORTS ====================

    [RelayCommand]
    private async Task SyncOutboxNowAsync()
    {
        var project = _activeProject;
        if (project is null)
        {
            OutboxStatusText = "Нет активного заезда.";
            return;
        }

        if (!_projectStore.HasPersistedWellTimeZone(project) ||
            !string.Equals(WellTimeZone.Trim(), project.Well.TimeZone, StringComparison.Ordinal))
        {
            OutboxStatusText = "Отправка заблокирована: не подтверждён или не сохранён паспорт (<timeZone>) скважины.";
            StatusBanner = "Подтвердите стандартный часовой пояс скважины (<timeZone>) и сохраните паспорт перед отправкой в ЦСБ.";
            return;
        }

        var ct = GetOutboxSyncToken();
        try
        {
            var summary = await _outboxClient.FlushOutboxAsync(project, _projectStore, WitsmlServerUrl, ct: ct);
            if (!ReferenceEquals(_activeProject, project)) return;
            OutboxPendingCount = summary.RemainingCount;
            OutboxStatusText = summary.LastStatusMessage;
            AppendEventLog("WITSML SYNC", $"{summary.LastStatusMessage} (отправлено: {summary.SentCount}, осталось: {summary.RemainingCount})");
            SaveSettingsIfReady();
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_activeProject, project))
                OutboxStatusText = "Синхронизация Outbox отменена.";
        }
    }

    [RelayCommand]
    private async Task ExportProjectFileAsync(string? formatKey)
    {
        if (_activeProject is null)
        {
            StatusBanner = "Откройте или создайте заезд WITSML перед экспортом.";
            return;
        }

        IFileExporter? exporter = TelemetryExporterRegistry.FindByKey(formatKey);
        if (exporter is null) return;

        string baseName = $"{_activeProject.Well.Name}_{_activeProject.Wellbore.Name}";
        string suggestedFileName = baseName + exporter.DefaultExtension;

        string? outputPath = null;
        if (SaveExportFileAsync is not null)
        {
            outputPath = await SaveExportFileAsync($"Экспорт {exporter.DisplayName}", suggestedFileName, exporter.DefaultExtension);
            if (string.IsNullOrWhiteSpace(outputPath)) return;
        }
        else
        {
            outputPath = Path.Combine(_activeProject.RootDirectory, suggestedFileName);
        }

        try
        {
            exporter.ExportToFile(_activeProject, outputPath);
            AppendEventLog("ЭКСПОРТ", $"Сформирован файл {exporter.DisplayName}: {Path.GetFileName(outputPath)}");
            StatusBanner = $"Экспорт выполнен: {outputPath}";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Ошибка экспорта {exporter.DisplayName}: {ex.Message}";
            AppendEventLog("ЭКСПОРТ", StatusBanner);
        }
    }

    // ==================== LIVE FRAME & MESSAGE HOOKS ====================

    internal void RecordFrameToProject(FrameSnapshot raw) =>
        RecordProjectedFrameToProject(ToolfaceCorrection.Apply(raw, ToolfaceOffsetDeg));

    private static double RepresentativeOtk(FrameSnapshot frame) =>
        frame.IsStaticMode && double.IsFinite(frame.OtkStatDeg) ? frame.OtkStatDeg :
        double.IsFinite(frame.OtkGravDeg) ? frame.OtkGravDeg : frame.OtkMagDeg;

    private void RecordProjectedFrameToProject(FrameSnapshot frame)
    {
        _lastCompletedFrame = frame;
        if (_activeProject is null) return;

        var run = _activeProject.GetActiveRun();
        if (run is null) return;

        var depths = _depthDispatcher.CurrentDepths;
        bool geomash = IsGeomashFormat(frame.FormatId);
        var az = LastAzimuthResult;
        double azTrue = az is not null
            ? (az.HasValidCorrection ? az.TrueAzDeg : double.NaN)
            : (frame.AzTrueDeg > -9000.0 ? frame.AzTrueDeg : double.NaN);
        double azMag = az is not null
            ? (az.HasValidCorrection ? az.CorrMagAzDeg : double.NaN)
            : (frame.AzKorrDeg > -9000.0 ? frame.AzKorrDeg : double.NaN);

        // 1. Always append time log row (batch flush to disk every 10 frames or on shutdown)
        var timeRow = new TimeLogRecord
        {
            GtiTimestampUtc = depths.GtiTimestampUtc,
            DepthReceivedUtc = depths.ReceivedUtc,
            DepthTimeUtc = depths.ReceivedUtc.HasValue ? depths.TimestampUtc : null,
            TimestampUtc = DateTimeOffset.UtcNow,
            FrameNumber = frame.FrameNumber,
            IsStaticMode = frame.IsStaticMode,
            BitMdM = depths.BitMdM,
            BottomHoleMdM = depths.BottomHoleMdM,
            ZuZtsDeg = geomash ? double.NaN : (frame.ZuDeg),
            AzTrueZtsDeg = geomash ? double.NaN : (azTrue),
            OtkDeg = geomash ? double.NaN : RepresentativeOtk(frame),
            GkZts = geomash ? double.NaN : (frame.GkZts),
            TempZtsC = geomash ? double.NaN : (frame.TempZts),
            VoltZts = frame.VoltZts,
            RpmZts = geomash ? double.NaN : (frame.RpmZts),
            VibrZts = frame.VibrZts,
            BatteryPct = frame.BatteryPct,
            SyncCorrPct = frame.SyncCorrPct,
            ZuNdmDeg = frame.FormatId == DspFrameFormat.NdmGkRetr ? frame.ZuNdmDeg : double.NaN,
            GkUpNdm = frame.FormatId == DspFrameFormat.NdmGkRetr ? frame.GkUpNdm : double.NaN,
            GkDnNdm = frame.FormatId == DspFrameFormat.NdmGkRetr ? frame.GkDnNdm : double.NaN
        };

        bool flushTimeNow = (++_timeLogFlushCounter % 10 == 0) || run.TimeLogs.Count == 0;
        _projectStore.AppendTimeLog(_activeProject, run, timeRow, flushImmediately: false);
        // Always mark TimeLog dirty on every frame (including frames 2..9) so reopen/shutdown
        // never drops unflushed in-memory frames even when periodic disk flush has not fired yet.
        MarkProjectDirty(_activeProject, run, dirtyTime: true, dirtyDepth: false, dirtyMessages: false);

        // 2. Append depth log ONLY in drilling mode when bit advances forward within tolerance
        bool flushDepth = false;
        if (_depthDispatcher.TryConsumeDrillingAdvance(frame.IsStaticMode, out var adv))
        {
            var depthRow = new DepthLogRecord
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                RunNumber = run.BhaRun.RunNumber,
                MdM = adv.ZtsMdM,
                BitMdM = adv.BitMdM,
                BottomHoleMdM = adv.BottomHoleMdM,
                GkZtsMdM = adv.GkZtsMdM,
                NdmMdM = adv.NdmMdM,
                ZuZtsDeg = geomash ? double.NaN : (frame.ZuDeg),
                AzMagZtsDeg = geomash ? double.NaN : azMag,
                AzTrueZtsDeg = geomash ? double.NaN : azTrue,
                OtkZtsDeg = geomash ? double.NaN : RepresentativeOtk(frame),
                GkZts = geomash ? double.NaN : (frame.GkZts),
                TempZtsC = geomash ? double.NaN : (frame.TempZts),
                RpmZts = geomash ? double.NaN : (frame.RpmZts),
                VibrZts = frame.VibrZts,
                ZuNdmDeg = frame.FormatId == DspFrameFormat.NdmGkRetr ? frame.ZuNdmDeg : double.NaN,
                GkUpNdm = frame.FormatId == DspFrameFormat.NdmGkRetr ? frame.GkUpNdm : double.NaN,
                GkDnNdm = frame.FormatId == DspFrameFormat.NdmGkRetr ? frame.GkDnNdm : double.NaN,
                WobNdm = frame.FormatId == DspFrameFormat.NdmGkRetr ? frame.WobNdm : double.NaN,
                TorqueNdm = frame.FormatId == DspFrameFormat.NdmGkRetr ? frame.TorqueNdm : double.NaN,
                PressNdm = frame.FormatId == DspFrameFormat.NdmGkRetr ? frame.PressNdm : double.NaN
            };

            _projectStore.AppendDepthLog(_activeProject, run, depthRow, flushImmediately: false);
            MarkProjectDirty(_activeProject, run, dirtyTime: false, dirtyDepth: true, dirtyMessages: false);
            flushDepth = true;
        }

        if (flushTimeNow || flushDepth)
        {
            TriggerProjectFlush(_activeProject, run, flushTimeNow, flushDepth, flushMessages: false);
            if (flushDepth && !DeferProjectDiskFlushes)
                OutboxPendingCount = _projectStore.GetOutboxCount(_activeProject);
        }

        RefreshLogViews();
    }

    private RunWorkspace? _eventLogLoadedRun;

    private void RestoreEventLogForRun(RunWorkspace? run)
    {
        if (ReferenceEquals(_eventLogLoadedRun, run))
            return;

        _eventLogLoadedRun = run;
        var restored = new List<EventLogEntry>();
        if (run is not null && run.Messages.Count > 0)
        {
            int start = Math.Max(0, run.Messages.Count - MaxEventLogEntries);
            for (int i = run.Messages.Count - 1; i >= start; i--)
            {
                RunMessageRecord m = run.Messages[i];
                if (string.IsNullOrWhiteSpace(m.MessageText))
                    continue;
                string ts = m.TimestampUtc.ToLocalTime().ToString("dd.MM HH:mm:ss", CultureInfo.InvariantCulture);
                string cat = string.IsNullOrWhiteSpace(m.Category) ? "СИСТЕМА" : m.Category;
                restored.Add(new EventLogEntry(ts, cat, m.MessageText));
            }
        }

        _dispatchToUi(() =>
        {
            EventLogEntries.Clear();
            foreach (var entry in restored)
                EventLogEntries.Add(entry);
        });
    }

    private void MirrorEventToProjectMessages(string category, string message)
    {
        var project = _activeProject;
        if (project is null) return;
        var run = project.GetActiveRun();
        if (run is null) return;

        string severity = message.Contains("Ошибка", StringComparison.OrdinalIgnoreCase) ||
                          message.Contains("ОШИБКА", StringComparison.Ordinal)
            ? "alarm"
            : "informational";

        _projectStore.AppendMessage(project, run, new RunMessageRecord
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            MdM = BitMdM > 0 ? BitMdM : null,
            Category = category,
            Severity = severity,
            MessageText = message
        }, flushImmediately: false);

        MarkProjectDirty(project, run, dirtyTime: false, dirtyDepth: false, dirtyMessages: true);
        TriggerProjectFlush(project, run, flushTime: false, flushDepth: false, flushMessages: true);
    }

    private PendingRunFlushState GetOrCreatePendingStateLocked(WellProjectWorkspace workspace, RunWorkspace run)
    {
        foreach (var entry in _pendingFlushes)
        {
            if (ReferenceEquals(entry.Workspace, workspace) && ReferenceEquals(entry.Run, run))
                return entry;
        }
        var created = new PendingRunFlushState { Workspace = workspace, Run = run };
        _pendingFlushes.Add(created);
        return created;
    }

    private void MarkProjectDirty(
        WellProjectWorkspace workspace,
        RunWorkspace run,
        bool dirtyTime,
        bool dirtyDepth,
        bool dirtyMessages)
    {
        lock (_persistLock)
        {
            var entry = GetOrCreatePendingStateLocked(workspace, run);
            entry.DirtyTime |= dirtyTime;
            entry.DirtyDepth |= dirtyDepth;
            entry.DirtyMessages |= dirtyMessages;
        }
    }

    private void TriggerProjectFlush(
        WellProjectWorkspace workspace,
        RunWorkspace run,
        bool flushTime,
        bool flushDepth,
        bool flushMessages)
    {
        if (!DeferProjectDiskFlushes)
        {
            FlushSingleTargetSynchronously(workspace, run, flushTime, flushDepth, flushMessages);
            return;
        }

        lock (_persistLock)
        {
            if (_persistWorker is null || _persistWorker.IsCompleted)
            {
                _persistCts ??= new CancellationTokenSource();
                var ct = _persistCts.Token;
                _persistWorker = Task.Run(() => RunProjectPersistenceLoopAsync(ct), ct);
            }
        }

        try { _persistSignal.Release(); } catch (SemaphoreFullException) { }
    }

    private async Task RunProjectPersistenceLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            bool retryNeeded;
            lock (_persistLock)
                retryNeeded = _pendingFlushes.Any(e => e.HasAnyFailed);

            try
            {
                if (retryNeeded)
                {
                    await _persistSignal.WaitAsync(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                }
                else
                {
                    await _persistSignal.WaitAsync(ct).ConfigureAwait(false);
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }

            _ = TryDrainPendingProjectWrites(out _);
        }

        _ = TryDrainPendingProjectWrites(out _);
    }

    internal void DrainPendingProjectWrites() => _ = TryDrainPendingProjectWrites(out _);

    internal bool TryDrainPendingProjectWrites(out string? error)
    {
        lock (_persistExecLock)
        {
            for (int pass = 0; pass < 16; pass++)
            {
                List<(WellProjectWorkspace Ws, RunWorkspace Run, bool Time, bool Depth, bool Messages)> work;
                lock (_persistLock)
                {
                    work = new List<(WellProjectWorkspace, RunWorkspace, bool, bool, bool)>(_pendingFlushes.Count);
                    foreach (var entry in _pendingFlushes)
                    {
                        bool t = entry.DirtyTime || entry.FailedTime;
                        bool d = entry.DirtyDepth || entry.FailedDepth;
                        bool m = entry.DirtyMessages || entry.FailedMessages;
                        if (!t && !d && !m) continue;
                        entry.DirtyTime = entry.FailedTime = false;
                        entry.DirtyDepth = entry.FailedDepth = false;
                        entry.DirtyMessages = entry.FailedMessages = false;
                        work.Add((entry.Workspace, entry.Run, t, d, m));
                    }
                }

                if (work.Count == 0)
                {
                    LastProjectDiskError = null;
                    error = null;
                    return true;
                }

                foreach (var item in work)
                {
                    ExecuteFlushItemLocked(item.Ws, item.Run, item.Time, item.Depth, item.Messages);
                }

                bool anyFailed;
                bool anyDirty;
                lock (_persistLock)
                {
                    _pendingFlushes.RemoveAll(e => !e.HasAnyDirty && !e.HasAnyFailed);
                    anyFailed = _pendingFlushes.Any(e => e.HasAnyFailed);
                    anyDirty = _pendingFlushes.Any(e => e.HasAnyDirty);
                }

                if (anyFailed)
                {
                    error = LastProjectDiskError ?? "Ошибка записи XML проекта на диск.";
                    return false;
                }

                if (!anyDirty)
                {
                    LastProjectDiskError = null;
                    error = null;
                    return true;
                }
            }

            error = LastProjectDiskError ?? "Не удалось завершить синхронизацию грязных документов проекта на диск.";
            return false;
        }
    }

    private void FlushSingleTargetSynchronously(
        WellProjectWorkspace workspace,
        RunWorkspace run,
        bool flushTime,
        bool flushDepth,
        bool flushMessages)
    {
        lock (_persistExecLock)
        {
            lock (_persistLock)
            {
                var entry = GetOrCreatePendingStateLocked(workspace, run);
                if (flushTime) { entry.DirtyTime = false; entry.FailedTime = false; }
                if (flushDepth) { entry.DirtyDepth = false; entry.FailedDepth = false; }
                if (flushMessages) { entry.DirtyMessages = false; entry.FailedMessages = false; }
            }

            ExecuteFlushItemLocked(workspace, run, flushTime, flushDepth, flushMessages);

            bool anyFailed;
            lock (_persistLock)
            {
                _pendingFlushes.RemoveAll(e => !e.HasAnyDirty && !e.HasAnyFailed);
                anyFailed = _pendingFlushes.Any(e => e.HasAnyFailed);
            }
            if (!anyFailed)
                LastProjectDiskError = null;
        }
    }

    private void EnsureCurrentProjectFlushedBeforeSwitch()
    {
        // Only flush dirty project XMLs here. Do NOT detach the active Outbox or cancel
        // _outboxSyncCts until OpenProject/CreateProject succeeds and AttachWorkspace swaps it,
        // otherwise a failed open/create would permanently detach the still-active workspace!
        if (!TryDrainPendingProjectWrites(out string? err))
        {
            string msg = $"Невозможно переключить заезд — не удалось сохранить текущие данные на диск: {err}";
            _dispatchToUi(() => StatusBanner = msg);
            throw new IOException(msg);
        }
    }

    private void ExecuteFlushItemLocked(
        WellProjectWorkspace workspace,
        RunWorkspace run,
        bool flushTime,
        bool flushDepth,
        bool flushMessages)
    {
        bool failedTime = false;
        bool failedDepth = false;
        bool failedMessages = false;
        string? firstError = null;

        if (flushTime)
        {
            try
            {
                _projectStore.FlushTimeLog(workspace, run);
            }
            catch (Exception ex)
            {
                failedTime = true;
                firstError ??= ex.Message;
            }
        }

        if (flushDepth)
        {
            try
            {
                _projectStore.FlushDepthLog(workspace, run);
                int outboxCount = _projectStore.GetOutboxCount(workspace);
                _dispatchToUi(() => OutboxPendingCount = outboxCount);
            }
            catch (Exception ex)
            {
                failedDepth = true;
                firstError ??= ex.Message;
            }
        }

        if (flushMessages)
        {
            try
            {
                _projectStore.FlushMessages(workspace, run);
            }
            catch (Exception ex)
            {
                failedMessages = true;
                firstError ??= ex.Message;
            }
        }

        if (failedTime || failedDepth || failedMessages)
        {
            lock (_persistLock)
            {
                var entry = GetOrCreatePendingStateLocked(workspace, run);
                entry.DirtyTime |= failedTime;
                entry.FailedTime |= failedTime;
                entry.DirtyDepth |= failedDepth;
                entry.FailedDepth |= failedDepth;
                entry.DirtyMessages |= failedMessages;
                entry.FailedMessages |= failedMessages;
            }

            LastProjectDiskError = firstError;
            string bannerMsg = $"Ошибка записи проекта на диск: {firstError}";
            _dispatchToUi(() => StatusBanner = bannerMsg);
        }
    }

    private void StopProjectPersistenceWorker()
    {
        CancellationTokenSource? cts;
        Task? worker;
        lock (_persistLock)
        {
            cts = _persistCts;
            worker = _persistWorker;
            _persistCts = null;
            _persistWorker = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { _persistSignal.Release(); } catch (SemaphoreFullException) { }
        }
        if (worker is not null)
        {
            try { worker.Wait(TimeSpan.FromSeconds(5)); } catch { }
        }
        cts?.Dispose();
        DrainPendingProjectWrites();
    }

    private void FlushActiveProjectDocuments()
    {
        DrainPendingProjectWrites();
        if (_activeProject is null) return;
        try
        {
            var run = _activeProject.GetActiveRun();
            if (run is not null)
                _projectStore.SaveRunDocuments(_activeProject, run, enqueueOutbox: false);
            _projectStore.RebuildAndSaveSummaries(_activeProject);
            _projectStore.SaveOutbox(_activeProject);
        }
        catch (Exception ex)
        {
            LastProjectDiskError = ex.Message;
        }
    }

    private void DisposeProjectAndDepthSubsystem()
    {
        StopProjectPersistenceWorker();
        ResetOutboxSyncCts(createNew: false);
        if (_activeProject is not null)
            _projectStore.DetachWorkspaceOutbox(_activeProject);
        _persistSignal.Dispose();
        CloseArchive(waitSynchronously: true);
        CloseFieldDiagnostics();
        _depthDispatcher.SensorDepthsUpdated -= OnSensorDepthsUpdated;
        _depthDispatcher.StatusChanged -= OnDepthStatusChanged;
        _depthDispatcher.Dispose();
        _outboxClient.Dispose();
    }

    private void RefreshProjectViews()
    {
        RefreshProjectRunChips();
        RefreshProjectFileTree();
        RefreshSurveyTableView();
        RefreshLogViews();
        OutboxPendingCount = _activeProject?.Outbox.Count ?? 0;
        OutboxStatusText = OutboxPendingCount == 0
            ? "Очередь синхронизации пуста"
            : $"Ожидает отправки в ЦСБ: {OutboxPendingCount}";
    }

    private void RefreshProjectRunChips()
    {
        ProjectRunChips.Clear();
        if (_activeProject is null) return;

        foreach (var run in _activeProject.Runs)
        {
            int runNo = run.BhaRun.RunNumber;
            ProjectRunChips.Add(new ProjectRunChipViewModel(
                runNo,
                run.RunCode,
                runNo == _activeProject.ActiveRunNumber,
                new RelayCommand(() => SelectRun(runNo))));
        }
    }

    private void RefreshProjectFileTree()
    {
        ProjectFileNodes.Clear();
        if (_activeProject is null) return;

        void AddNode(string name, string role, string rel)
        {
            string full = Path.Combine(_activeProject.RootDirectory, rel);
            ProjectFileNodes.Add(new ProjectFileNodeViewModel(name, role, rel, File.Exists(full) || Directory.Exists(full)));
        }

        AddNode("well.xml", "Паспорт скважины (WITSML 1.4.1.1)", WitsmlProjectStore.WellFileName);
        AddNode("wellbore.xml", "Параметры ствола и опорное магнитное поле", WitsmlProjectStore.WellboreFileName);
        AddNode("trajectory_survey.xml", $"Сводная инклинометрия ({_activeProject.SummaryTrajectory.Count} ст.)", WitsmlProjectStore.SummaryTrajectoryFileName);
        if (_activeProject.PlannedTrajectory.Count > 0)
            AddNode("plan_trajectory.csv", $"Проектная траектория ({_activeProject.PlannedTrajectory.Count} точ.)", WitsmlProjectStore.PlannedTrajectoryFileName);
        AddNode("log_summary_depth.xml", $"Сводный каротаж по стволу ({_activeProject.SummaryDepthLogs.Count} точ.)", WitsmlProjectStore.SummaryDepthLogFileName);
        AddNode("outbox.json", $"Очередь синхронизации ЦСБ ({_activeProject.Outbox.Count})", WitsmlProjectStore.OutboxFileName);

        foreach (var run in _activeProject.Runs)
        {
            string nn = $"{run.BhaRun.RunNumber:D2}";
            string dir = WitsmlProjectStore.FormatRunFolderName(run.BhaRun.RunNumber);
            AddNode($"{dir}/bharun.xml", $"КНБК и мертвые концы ({run.BhaRun.Offsets.MkonecZtsM:F1}/{run.BhaRun.Offsets.MkonecGkZtsM:F1}/{run.BhaRun.Offsets.MkonecNdmM:F1} м)", Path.Combine(dir, "bharun.xml"));
            AddNode($"{dir}/trajectory_run{nn}.xml", $"Статические замеры рейса ({run.Stations.Count})", Path.Combine(dir, $"trajectory_run{nn}.xml"));
            AddNode($"{dir}/log_depth_run{nn}.xml", $"Динамический каротаж по глубине ({run.DepthLogs.Count})", Path.Combine(dir, $"log_depth_run{nn}.xml"));
            AddNode($"{dir}/log_time_run{nn}.xml", $"Телеметрия по времени ({run.TimeLogs.Count})", Path.Combine(dir, $"log_time_run{nn}.xml"));
            AddNode($"{dir}/message_run{nn}.xml", $"Журнал сообщений рейса ({run.Messages.Count})", Path.Combine(dir, $"message_run{nn}.xml"));
        }
    }

    private void RefreshSurveyTableView()
    {
        SurveyStations.Clear();
        if (_activeProject is null)
        {
            TotalSurveyCount = 0;
            ApprovedSurveyCount = 0;
            return;
        }

        IReadOnlyList<TrajectoryStationRecord> source = ShowAllRunsInSurveyTable
            ? _activeProject.Runs.OrderBy(r => r.BhaRun.RunNumber).SelectMany(r => r.Stations).ToList()
            : (_activeProject.GetActiveRun()?.Stations ?? new List<TrajectoryStationRecord>());

        var computed = TrajectoryCalculator.ComputeMinimumCurvature(source, _activeProject.Wellbore.RefAzOpDeg, BuildActiveTieIn());
        foreach (var pt in computed)
        {
            var s = pt.Station;
            string uid = s.Uid;
            SurveyStations.Add(new SurveyStationRowViewModel(
                uid,
                s.RunNumber,
                s.MdM,
                s.BitMdM,
                s.InclinationDeg,
                s.AzimuthTrueDeg,
                s.AzimuthMagDeg,
                s.OtkStaticDeg,
                pt.TvdM,
                pt.NorthM,
                pt.EastM,
                pt.DoglegDegPer30M,
                s.GTotal,
                s.HTotal,
                s.DipCalcDeg,
                s.QualityPct,
                s.IsApproved,
                s.TimestampUtc.ToLocalTime().ToString("dd.MM HH:mm:ss", CultureInfo.InvariantCulture),
                s.Comment,
                new RelayCommand(() => ToggleSurveyApproval(uid)),
                new RelayCommand(() => DeleteSurveyStation(uid))));
        }

        TotalSurveyCount = SurveyStations.Count;
        ApprovedSurveyCount = SurveyStations.Count(r => r.IsApproved);
        RefreshTrajectoryAndForecast();
    }

    private void RefreshLogViews()
    {
        if (_activeProject is null)
        {
            ActiveDepthLogs = Array.Empty<DepthLogRecord>();
            ActiveTimeLogs = Array.Empty<TimeLogRecord>();
            DepthLogPointCount = 0;
            TimeLogPointCount = 0;
            LogChartRenderRevision++;
            return;
        }

        var run = _activeProject.GetActiveRun();
        ActiveDepthLogs = _activeProject.SummaryDepthLogs.Count > 0
            ? _activeProject.SummaryDepthLogs.ToArray()
            : (run?.DepthLogs.ToArray() ?? Array.Empty<DepthLogRecord>());
        ActiveTimeLogs = run?.TimeLogs.ToArray() ?? Array.Empty<TimeLogRecord>();
        DepthLogPointCount = ActiveDepthLogs.Count;
        TimeLogPointCount = ActiveTimeLogs.Count;
        LogChartRenderRevision++;
    }
}
