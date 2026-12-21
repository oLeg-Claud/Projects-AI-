using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProvodkaNG.Core.Protocols.Geomash;

namespace ProvodkaNG.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    public Func<Task<string?>>? PickGeomashReplayFileAsync { get; set; }
    [ObservableProperty] private bool _isGeomashReplayRunning;
    private CancellationTokenSource? _geomashReplayCancellation;

    [RelayCommand]
    private async Task PlayGeomashReference()
    {
        if (IsGeomashReplayRunning) return;
        using var stream = typeof(MainWindowViewModel).Assembly.GetManifestResourceStream(
            "ProvodkaNG.Desktop.GeomashReference.txt");
        if (stream is null) { AppendGeomashReplayLog("Не найден встроенный эталон 5Гц.txt"); return; }
        using var reader = new StreamReader(stream);
        await ReplayGeomashTextAsync(reader, "5Гц.txt (встроенный эталон)");
    }

    [RelayCommand]
    private async Task OpenGeomashReplay()
    {
        if (IsGeomashReplayRunning || PickGeomashReplayFileAsync is null) return;
        string? path = await PickGeomashReplayFileAsync();
        if (path is null || IsGeomashReplayRunning) return;
        try
        {
            using var reader = File.OpenText(path);
            await ReplayGeomashTextAsync(reader, Path.GetFileName(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { AppendGeomashReplayLog("Не удалось открыть запись: " + ex.Message); }
    }

    [RelayCommand]
    private void StopGeomashReplay() => _geomashReplayCancellation?.Cancel();

    public async Task ReplayGeomashTextAsync(TextReader reader, string name, int delayMilliseconds = 100)
    {
        if (IsGeomashReplayRunning) return;
        IsGeomashReplayRunning = true;
        _dispatchToUi(() =>
        {
            SetPanelOpen("EventLogDoc", true);
            _dockFactory.TryActivatePanel("EventLogDoc");
        });
        using var cancellation = new CancellationTokenSource();
        _geomashReplayCancellation = cancellation;
        var replay = new GeomashTextReplay();
        _dispatchToUi(() => { foreach (var plot in FidPlots) plot.BeginReplay(name); });
        replay.PacketReady += packet => _dispatchToUi(() => AddFidPacket(packet, true));
        AppendGeomashReplayLog($"Начало: {name}. Ускоренное воспроизведение пакетов ({delayMilliseconds} мс/строка), без сигнала АЦП.");
        try
        {
            while (await reader.ReadLineAsync(cancellation.Token) is { } line)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                foreach (string message in replay.ProcessLine(line)) AppendGeomashReplayLog(message);
                if (delayMilliseconds > 0) await Task.Delay(delayMilliseconds, cancellation.Token);
            }
            AppendGeomashReplayLog("Завершено. " + replay.Summary);
        }
        catch (OperationCanceledException) { AppendGeomashReplayLog("Остановлено. " + replay.Summary); }
        catch (IOException ex) { AppendGeomashReplayLog("Ошибка чтения: " + ex.Message); }
        finally
        {
            _geomashReplayCancellation = null;
            IsGeomashReplayRunning = false;
        }
    }

    // Deliberately does not mirror test data into the active well/project or WITS.
    private void AppendGeomashReplayLog(string message) => _dispatchToUi(() =>
    {
        if (_disposed) return;
        EventLogEntries.Insert(0, new EventLogEntry(DateTime.Now.ToString("HH:mm:ss"), "ТЕСТ ГЕОМАШ", message));
        while (EventLogEntries.Count > MaxEventLogEntries) EventLogEntries.RemoveAt(EventLogEntries.Count - 1);
    });
}
