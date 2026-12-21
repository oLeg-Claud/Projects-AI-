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

    public bool CanSaveProjectDocuments => HasActiveProject && HasUnsavedProjectChanges;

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
    }

    private void HandleMissingStartupProject(string missingPath, string reason)
    {
        CloseArchive();
        _activeProject = null;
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
            StrDiff(WellboreName, _activeProject.Wellbore.Name) ||
            DblDiff(WellboreRefHopNt, _activeProject.Wellbore.RefHopNt) ||
            DblDiff(WellboreRefDipDeg, _activeProject.Wellbore.RefDipDeg) ||
            DblDiff(WellboreRefDecDeg, _activeProject.Wellbore.RefDecDeg) ||
            DblDiff(WellboreMeridianConvDeg, _activeProject.Wellbore.MeridianConvergenceDeg) ||
            DblDiff(WellboreRefAzOpDeg, _activeProject.Wellbore.RefAzOpDeg) ||
            DblDiff(WellborePlannedMdM, _activeProject.Wellbore.PlannedMdM);

        var run = _activeProject.GetActiveRun();
        if (!dirty && run is not null)
        {
            dirty =
                StrDiff(BhaDescription, run.BhaRun.BhaDescription) ||
                DblDiff(BhaBitDiameterMm, run.BhaRun.BitDiameterMm) ||
                DblDiff(OffsetMkonecZtsM, run.BhaRun.Offsets.MkonecZtsM) ||
                DblDiff(OffsetMkonecGkZtsM, run.BhaRun.Offsets.MkonecGkZtsM) ||
                DblDiff(OffsetMkonecNdmM, run.BhaRun.Offsets.MkonecNdmM);
        }

        HasUnsavedProjectChanges = dirty;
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
        _dispatchToUi(() =>
        {
            BottomHoleMdM = Math.Round(d.BottomHoleMdM, 2);
            BitMdM = Math.Round(d.BitMdM, 2);
            ZtsSensorMdM = Math.Round(d.ZtsMdM, 2);
            GkZtsSensorMdM = Math.Round(d.GkZtsMdM, 2);
            NdmSensorMdM = Math.Round(d.NdmMdM, 2);
            if (d.Source == DepthSourceKind.Manual)
                ManualDepthInputM = BitMdM;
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

    public WellProjectWorkspace CreateProjectInDirectory(string parentDirectory, bool createNamedSubfolder = true)
    {
        var well = new WellPassport
        {
            Field = WellFieldName,
            Pad = WellPadName,
            Name = WellName,
            OperatorName = WellOperatorName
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
        var ws = _projectStore.OpenProject(projectDirectory);
        if (selectRunNumber.HasValue && ws.Runs.Any(r => r.BhaRun.RunNumber == selectRunNumber.Value))
            ws.ActiveRunNumber = selectRunNumber.Value;

        AttachWorkspace(ws);
        AppendEventLog("ПРОЕКТ", $"Открыт заезд WITSML: {Path.GetFileName(ws.RootDirectory)} (рейсов: {ws.Runs.Count})");
        StatusBanner = ws.Runs.Count > 0
            ? $"Открыт заезд: {ws.Well.Name} / {ws.Wellbore.Name} (Рейс {ws.ActiveRunNumber:D2})"
            : $"Открыт заезд: {ws.Well.Name} / {ws.Wellbore.Name} (рейсов нет)";
        SaveSettingsIfReady();
        return ws;
    }

    private void AttachWorkspace(WellProjectWorkspace ws)
    {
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
        WellboreRefHopNt = ws.Wellbore.RefHopNt;
        WellboreRefDipDeg = ws.Wellbore.RefDipDeg;
        WellboreRefDecDeg = ws.Wellbore.RefDecDeg;
        WellboreMeridianConvDeg = ws.Wellbore.MeridianConvergenceDeg;
        WellboreRefAzOpDeg = ws.Wellbore.RefAzOpDeg;
        WellborePlannedMdM = ws.Wellbore.PlannedMdM;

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
    [ObservableProperty] private string _archiveStatus = "Для записи УСО32 выберите рейс";
    [ObservableProperty] private bool _showArchive;
    [ObservableProperty] private string[] _archiveRows = [];

    private void CloseArchive()
    {
        _archiveRun = null;
        Interlocked.Exchange(ref _archive, null)?.Dispose();
        ArchiveRows = [];
        ShowArchive = false;
        ArchiveStatus = "Для записи УСО32 выберите рейс";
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
        if (path == null) return;
        try
        {
            var rows = await Task.Run(() => TelemetryArchive.Read(path).OrderBy(f => f.SpUtc)
                .SelectMany(f => f.Measurements.Select(m =>
                {
                    var stamp = m.MeasurementUtc?.ToString("HH:mm:ss.fff") ?? "—";
                    var depth = m.Depth?.Sensor?.ToString("F2") ?? "—";
                    string source = f.PredictedSp ? "прогноз СП" : f.Historical ? "архив" : "поток";
                    return $"{f.SpUtc:dd.MM HH:mm:ss.fff}   {source}   {m.Channel,-12} {m.Vector,4}   {m.Value,10:G6}   {stamp,12}   {depth,9}   {m.Reliability,3}%   {m.Quality} {m.Depth?.Status}";
                })).ToArray());
            if (_archiveRun == path) ArchiveRows = rows;
        }
        catch (Exception ex) { ArchiveStatus = "Ошибка чтения архива УСО32 — " + ex.Message; }
    }

    private void SelectRunInternal(int runNumber)
    {
        if (_activeProject is null) return;
        ProjectHeaderBadge = $"{_activeProject.Well.Field} / {_activeProject.Well.Name} ({_activeProject.Wellbore.Name})";

        var run = _activeProject.Runs.FirstOrDefault(r => r.BhaRun.RunNumber == runNumber)
                  ?? _activeProject.Runs.LastOrDefault();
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

        if (PickProjectFolderAsync is null) return;
        string? parentDir = await PickProjectFolderAsync("Выберите родительскую папку для нового заезда WITSML");
        if (string.IsNullOrWhiteSpace(parentDir)) return;

        try
        {
            CreateProjectInDirectory(parentDir, createNamedSubfolder: true);
        }
        catch (Exception ex)
        {
            StatusBanner = $"Ошибка создания заезда: {ex.Message}";
            AppendEventLog("ПРОЕКТ", StatusBanner);
        }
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

        SaveProjectDocuments();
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

        SaveProjectDocuments();
        var nextRun = _projectStore.CreateNextRun(_activeProject, new BhaRunPassport
        {
            BhaDescription = BhaDescription,
            BitDiameterMm = BhaBitDiameterMm,
            Offsets = BuildCurrentOffsets()
        });

        ProjectRuns.Add(nextRun);
        SelectRunInternal(nextRun.BhaRun.RunNumber);
        RefreshProjectViews();
        AppendEventLog("ПРОЕКТ", $"Открыт новый рейс {nextRun.RunCode} ({nextRun.BhaRun.UidBhaRun}).");
        StatusBanner = $"Создан новый рейс: {nextRun.RunCode}";
        SaveSettingsIfReady();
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
    private void SaveProjectDocuments()
    {
        if (_activeProject is null)
        {
            StatusBanner = "Нет открытого заезда для сохранения.";
            return;
        }

        _activeProject.Well.Field = WellFieldName;
        _activeProject.Well.Pad = WellPadName;
        _activeProject.Well.Name = WellName;
        _activeProject.Well.OperatorName = WellOperatorName;

        _activeProject.Wellbore.Name = WellboreName;
        _activeProject.Wellbore.RefHopNt = WellboreRefHopNt;
        _activeProject.Wellbore.RefDipDeg = WellboreRefDipDeg;
        _activeProject.Wellbore.RefDecDeg = WellboreRefDecDeg;
        _activeProject.Wellbore.MeridianConvergenceDeg = WellboreMeridianConvDeg;
        _activeProject.Wellbore.RefAzOpDeg = WellboreRefAzOpDeg;
        _activeProject.Wellbore.PlannedMdM = WellborePlannedMdM;

        _projectStore.SavePassports(_activeProject);

        var run = _activeProject.GetActiveRun();
        if (run is not null)
        {
            run.BhaRun.BhaDescription = BhaDescription;
            run.BhaRun.BitDiameterMm = BhaBitDiameterMm;
            run.BhaRun.Offsets = BuildCurrentOffsets();
            _depthDispatcher.UpdateOffsets(run.BhaRun.Offsets);
            _projectStore.SaveRunDocuments(_activeProject, run, enqueueOutbox: false);
        }

        _projectStore.RebuildAndSaveSummaries(_activeProject);
        ProjectHeaderBadge = $"{_activeProject.Well.Field} / {_activeProject.Well.Name} ({_activeProject.Wellbore.Name})";
        UpdateUnsavedProjectChangesState();
        RefreshProjectViews();
        ApplyLiveConfigIfRunning();
        AppendEventLog("WITSML", run is not null
            ? "Документы заезда и КНБК (bharun.xml / well.xml / wellbore.xml) сохранены."
            : "Документы заезда (well.xml / wellbore.xml) сохранены (рейсы отсутствуют).");
        StatusBanner = "Документы WITSML сохранены.";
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

        var station = new TrajectoryStationRecord
        {
            RunNumber = run.BhaRun.RunNumber,
            UidBhaRun = run.BhaRun.UidBhaRun,
            TimestampUtc = DateTimeOffset.UtcNow,
            BitMdM = depths.BitMdM,
            MdM = depths.ZtsMdM,
            InclinationDeg = f?.ZuDeg ?? ZuDeg,
            AzimuthTrueDeg = f is not null && f.AzTrueDeg > -9000 ? f.AzTrueDeg : AzimuthDeg,
            AzimuthMagDeg = f is not null && f.AzKorrDeg > -9000 ? f.AzKorrDeg : AzimuthDeg,
            AzimuthRawDeg = f is not null && f.AzRawDeg > -9000 ? f.AzRawDeg : AzimuthDeg,
            OtkStaticDeg = f is not null && f.OtkStatDeg > -9000 ? f.OtkStatDeg : ToolfaceAngleDeg,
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
            QualityPct = f?.QualStat > 0 ? f.QualStat : SyncCorrPct,
            CrcValid = f?.CrcValid ?? 1,
            IsApproved = true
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
        if (_activeProject is null)
        {
            OutboxStatusText = "Нет активного заезда.";
            return;
        }

        var summary = await _outboxClient.FlushOutboxAsync(_activeProject, _projectStore, WitsmlServerUrl);
        OutboxPendingCount = summary.RemainingCount;
        OutboxStatusText = summary.LastStatusMessage;
        AppendEventLog("WITSML SYNC", $"{summary.LastStatusMessage} (отправлено: {summary.SentCount}, осталось: {summary.RemainingCount})");
        SaveSettingsIfReady();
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
        string suggestedFileName = exporter.DefaultExtension.StartsWith('_')
            ? baseName + exporter.DefaultExtension
            : baseName + exporter.DefaultExtension;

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

    private void RecordFrameToProject(FrameSnapshot frame)
    {
        _lastCompletedFrame = frame;
        if (_activeProject is null) return;

        var run = _activeProject.GetActiveRun();
        if (run is null) return;

        var depths = _depthDispatcher.CurrentDepths;
        bool geomash = IsGeomashFormat(frame.FormatId);
        double azTrue = frame.AzTrueDeg > -9000.0 ? frame.AzTrueDeg
            : frame.AzKorrDeg > -9000.0 ? frame.AzKorrDeg
            : frame.AzRawDeg;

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
            OtkDeg = geomash ? double.NaN : (frame.OtkGravDeg > -9000.0 ? frame.OtkGravDeg : ToolfaceAngleDeg),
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

        bool flushTime = (++_timeLogFlushCounter % 10 == 0) || run.TimeLogs.Count == 0;
        _projectStore.AppendTimeLog(_activeProject, run, timeRow, flushImmediately: flushTime);

        // 2. Append depth log ONLY in drilling mode when bit advances forward within tolerance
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
                AzMagZtsDeg = geomash ? double.NaN : (frame.AzKorrDeg > -9000.0 ? frame.AzKorrDeg : azTrue),
                AzTrueZtsDeg = geomash ? double.NaN : (azTrue),
                OtkZtsDeg = geomash ? double.NaN : (frame.OtkGravDeg > -9000.0 ? frame.OtkGravDeg : ToolfaceAngleDeg),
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

            _projectStore.AppendDepthLog(_activeProject, run, depthRow, flushImmediately: true);
            OutboxPendingCount = _activeProject.Outbox.Count;
        }

        RefreshLogViews();
    }

    private void MirrorEventToProjectMessages(string category, string message)
    {
        if (_activeProject is null) return;
        var run = _activeProject.GetActiveRun();
        if (run is null) return;

        string severity = message.Contains("Ошибка", StringComparison.OrdinalIgnoreCase) ||
                          message.Contains("ОШИБКА", StringComparison.Ordinal)
            ? "alarm"
            : "informational";

        _projectStore.AppendMessage(_activeProject, run, new RunMessageRecord
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            MdM = BitMdM > 0 ? BitMdM : null,
            Category = category,
            Severity = severity,
            MessageText = message
        }, flushImmediately: true);
    }

    private void FlushActiveProjectDocuments()
    {
        if (_activeProject is null) return;
        try
        {
            var run = _activeProject.GetActiveRun();
            if (run is not null)
                _projectStore.SaveRunDocuments(_activeProject, run, enqueueOutbox: false);
            _projectStore.RebuildAndSaveSummaries(_activeProject);
            _projectStore.SaveOutbox(_activeProject);
        }
        catch
        {
            // Never crash shutdown on disk I/O errors
        }
    }

    private void DisposeProjectAndDepthSubsystem()
    {
        CloseArchive();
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

        var computed = TrajectoryCalculator.ComputeMinimumCurvature(source, _activeProject.Wellbore.RefAzOpDeg);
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
