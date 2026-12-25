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
    public ObservableCollection<CurrentMeasurementRow> CurrentMeasurementRows { get; } = [];

    [ObservableProperty]
    private IReadOnlyList<string> _currentMeasurementColumnIds = CurrentMeasurementCatalog.Default(WorkspaceLayoutPreset.Drilling);

    public bool IsCurrentMeasurementsPanelOpen
    {
        get => _dockFactory.IsPanelOpen("CurrentMeasurementsDoc");
        set => SetPanelOpen("CurrentMeasurementsDoc", value);
    }

    private void AppendCurrentMeasurement(FrameSnapshot frame, DateTimeOffset receivedUtc,
        SensorDepths depths, RunWorkspace? run, IReadOnlyList<GeomashPacket> packets, long epoch)
    {
        // The format/session may have changed while the native callback waited for UI dispatch.
        if (epoch != Interlocked.Read(ref _currentMeasurementEpoch) || SelectedFormat?.Format != frame.FormatId)
            return;
        string context = _activeProject is { } ws
            ? $"{ws.Well.Name} / {ws.Wellbore.Name}" + (run is null ? " / без рейса" : $" / {run.RunCode}")
            : "Без заезда";
        var measurement = _currentMeasurementProjector.Project(frame, DcpThreshold, receivedUtc, depths,
            context, run is not null, packets);
        CurrentMeasurementRows.Insert(0, measurement);
        if (CurrentMeasurementRows.Count > CurrentMeasurementLimit)
            CurrentMeasurementRows.RemoveAt(CurrentMeasurementRows.Count - 1);
    }

    private void ResetCurrentMeasurementService()
    {
        Interlocked.Increment(ref _currentMeasurementEpoch);
        _currentMeasurementProjector.Reset();
    }

    private void TryAppendCurrentMeasurement(FrameSnapshot frame, DateTimeOffset receivedUtc,
        SensorDepths depths, RunWorkspace? run, IReadOnlyList<GeomashPacket> packets, long epoch)
    {
        try
        {
            AppendCurrentMeasurement(frame, receivedUtc, depths, run, packets, epoch);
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
    private void ClearCurrentMeasurements() => ResetCurrentMeasurementSession();

    private void CommitCurrentMeasurementColumns(IEnumerable<string> ids)
    {
        var normalized = CurrentMeasurementCatalog.Normalize(ids, ActiveLayoutPreset);
        if (CurrentMeasurementColumnIds.SequenceEqual(normalized)) return;
        CurrentMeasurementColumnIds = normalized;
        SaveSettingsIfReady();
    }
}
