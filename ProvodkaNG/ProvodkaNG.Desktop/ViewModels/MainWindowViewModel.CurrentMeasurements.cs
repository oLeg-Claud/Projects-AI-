using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Depth;
using ProvodkaNG.Core.Protocols.Geomash;
using ProvodkaNG.Core.Witsml;
using ProvodkaNG.Desktop.Services;
using ProvodkaNG.Desktop.Docking;

namespace ProvodkaNG.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    public const int CurrentMeasurementLimit = 1000;
    private readonly CurrentMeasurementProjector _currentMeasurementProjector = new();
    private long _currentMeasurementEpoch;
    private string? _currentMeasurementLastError;
    private string? _currentMeasurementStorePath;
    private int _currentMeasurementDiskLines;
    public ObservableCollection<CurrentMeasurementRow> CurrentMeasurementRows { get; } = [];

    [ObservableProperty]
    private IReadOnlyList<string> _currentMeasurementColumnIds = CurrentMeasurementCatalog.Default(WorkspaceLayoutPreset.Drilling);

    public bool IsCurrentMeasurementsPanelOpen
    {
        get => _dockFactory.IsPanelOpen("CurrentMeasurementsDoc");
        set => SetPanelOpen("CurrentMeasurementsDoc", value);
    }

    private void AppendCurrentMeasurement(FrameSnapshot frame, DateTimeOffset receivedUtc,
        SensorDepths depths, RunWorkspace? run, IReadOnlyList<GeomashPacket> packets, long epoch,
        AzimuthCorrectionResult? azResult)
    {
        // The format/session may have changed while the native callback waited for UI dispatch.
        if (epoch != Interlocked.Read(ref _currentMeasurementEpoch) || SelectedFormat?.Format != frame.FormatId)
            return;
        string context = _activeProject is { } ws
            ? $"{ws.Well.Name} / {ws.Wellbore.Name}" + (run is null ? " / без рейса" : $" / {run.RunCode}")
            : "Без заезда";
        var measurement = _currentMeasurementProjector.Project(frame, DcpThreshold, receivedUtc, depths,
            context, run is not null, packets, azResult);
        CurrentMeasurementRows.Insert(0, measurement);
        if (CurrentMeasurementRows.Count > CurrentMeasurementLimit)
            CurrentMeasurementRows.RemoveAt(CurrentMeasurementRows.Count - 1);
        PersistAppendedCurrentMeasurement(measurement);
    }

    private void PersistAppendedCurrentMeasurement(CurrentMeasurementRow measurement)
    {
        string? path = _currentMeasurementStorePath;
        if (string.IsNullOrWhiteSpace(path)) return;
        _currentMeasurementDiskLines++;
        if (_currentMeasurementDiskLines >= CurrentMeasurementLimit * 2)
        {
            CurrentMeasurementStore.SaveNewestFirst(path, CurrentMeasurementRows);
            _currentMeasurementDiskLines = CurrentMeasurementRows.Count;
        }
        else
        {
            CurrentMeasurementStore.Append(path, measurement);
        }
    }

    private void RestoreCurrentMeasurementsForRun(RunWorkspace? run)
    {
        string? path = run is not null && !string.IsNullOrWhiteSpace(run.RunDirectory)
            ? CurrentMeasurementStore.GetRunFilePath(run.RunDirectory, run.BhaRun.RunNumber)
            : null;
        RestoreCurrentMeasurementsFromStore(path);
    }

    private void RestoreCurrentMeasurementsForSession() =>
        RestoreCurrentMeasurementsFromStore(CurrentMeasurementStore.GetSessionFilePath(_stateFilePath));

    private void RestoreCurrentMeasurementsFromStore(string? path)
    {
        if (string.Equals(_currentMeasurementStorePath, path, StringComparison.OrdinalIgnoreCase) &&
            CurrentMeasurementRows.Count > 0)
        {
            return;
        }

        _currentMeasurementStorePath = path;
        _currentMeasurementDiskLines = 0;
        ResetCurrentMeasurementSession();

        if (string.IsNullOrWhiteSpace(path))
            return;

        var rows = CurrentMeasurementStore.LoadNewestFirst(path, CurrentMeasurementLimit, out _currentMeasurementDiskLines);
        foreach (var row in rows)
            CurrentMeasurementRows.Add(row);
    }

    private void ResetCurrentMeasurementService()
    {
        Interlocked.Increment(ref _currentMeasurementEpoch);
        _currentMeasurementProjector.Reset();
    }

    private void TryAppendCurrentMeasurement(FrameSnapshot frame, DateTimeOffset receivedUtc,
        SensorDepths depths, RunWorkspace? run, IReadOnlyList<GeomashPacket> packets, long epoch,
        AzimuthCorrectionResult? azResult = null)
    {
        try
        {
            AppendCurrentMeasurement(frame, receivedUtc, depths, run, packets, epoch, azResult);
            _currentMeasurementLastError = null;
        }
        catch (Exception ex)
        {
            // An optional UI panel must never prevent an archive write or gateway dispatch.
            System.Diagnostics.Trace.TraceError("Current measurements: {0}", ex);
            if (_currentMeasurementLastError == ex.Message) return;
            _currentMeasurementLastError = ex.Message;
            AppendEventLog("ТЕКУЩИЕ ЗАМЕРЫ", $"Ошибка таблицы: {ex.Message}");
        }
    }

    private void ResetCurrentMeasurementSession()
    {
        ResetCurrentMeasurementService();
        CurrentMeasurementRows.Clear();
    }

    private void RestoreCurrentMeasurementColumns(IEnumerable<string>? ids) =>
        CurrentMeasurementColumnIds = CurrentMeasurementCatalog.Normalize(ids, ActiveLayoutPreset);

    public void SetCurrentMeasurementColumnVisible(string id, bool visible)
    {
        if (!CurrentMeasurementCatalog.Columns.Any(c => c.Id == id)) return;
        var ids = CurrentMeasurementColumnIds.ToList();
        if (visible && !ids.Contains(id)) ids.Add(id);
        else if (!visible && ids.Count > 1) ids.Remove(id);
        else return;
        CommitCurrentMeasurementColumns(ids);
    }

    public void MoveCurrentMeasurementColumn(string id, int delta)
    {
        var ids = CurrentMeasurementColumnIds.ToList();
        int from = ids.IndexOf(id);
        int to = from + Math.Sign(delta);
        if (from < 0 || delta == 0 || to < 0 || to >= ids.Count) return;
        (ids[from], ids[to]) = (ids[to], ids[from]);
        CommitCurrentMeasurementColumns(ids);
    }

    [RelayCommand]
    private void ResetCurrentMeasurementColumns() =>
        CommitCurrentMeasurementColumns(CurrentMeasurementCatalog.Default(ActiveLayoutPreset));

    [RelayCommand]
    private void ClearCurrentMeasurements()
    {
        ResetCurrentMeasurementSession();
        CurrentMeasurementStore.Clear(_currentMeasurementStorePath);
        _currentMeasurementDiskLines = 0;
    }

    private void CommitCurrentMeasurementColumns(IEnumerable<string> ids)
    {
        var normalized = CurrentMeasurementCatalog.Normalize(ids, ActiveLayoutPreset);
        if (CurrentMeasurementColumnIds.SequenceEqual(normalized)) return;
        CurrentMeasurementColumnIds = normalized;
        SaveSettingsIfReady();
    }
}
