using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ProvodkaNG.Core;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Recording;

namespace ProvodkaNG.Desktop.Views;

public partial class UsoArchiveReplayWindow : Window
{
    private const int VisibleFrameLimit = 120;
    private readonly ObservableCollection<string> _frameRows = [];
    private readonly Queue<FrameSnapshot> _pendingFrames = new(VisibleFrameLimit);
    private readonly object _incomingLock = new();
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private SignalSnapshot? _pendingSignal;
    private long _frameCount;
    private bool _overflowDetected;
    private bool _closed;
    private bool _chooseFolderOnOpen = true;
    private CancellationTokenSource? _playback;

    public UsoArchiveReplayWindow()
    {
        InitializeComponent();
        FrameList.ItemsSource = _frameRows;
        _refreshTimer.Tick += (_, _) => FlushIncoming();
        Opened += async (_, _) =>
        {
            if (!_chooseFolderOnOpen)
                return;
            _chooseFolderOnOpen = false;
            await ChooseAndReplayAsync();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _refreshTimer.Stop();
            _playback?.Cancel();
        };
    }

    private async void OpenFolder_Click(object? sender, RoutedEventArgs e)
        => await ChooseAndReplayAsync();

    private void Stop_Click(object? sender, RoutedEventArgs e)
    {
        if (_playback is null)
            return;
        StopButton.IsEnabled = false;
        ReplayStatus.Text = "Останавливаю воспроизведение…";
        _playback.Cancel();
    }

    private async Task ChooseAndReplayAsync()
    {
        if (_closed || !OpenFolderButton.IsEnabled || _playback is not null)
            return;

        OpenFolderButton.IsEnabled = false;
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Выберите папку архивной сессии УСО32",
                AllowMultiple = false
            });
            if (_closed || folders.Count == 0)
                return;

            string? directory = folders[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(directory))
            {
                ReplayStatus.Text = "Не удалось получить путь к папке архива.";
                return;
            }
            await ReplayAsync(directory);
        }
        catch (Exception exception)
        {
            if (!_closed)
                ReplayStatus.Text = $"Не удалось открыть архив: {exception.Message}";
        }
        finally
        {
            if (!_closed)
                OpenFolderButton.IsEnabled = true;
        }
    }

    private async Task ReplayAsync(string directory)
    {
        _frameRows.Clear();
        _frameCount = 0;
        _overflowDetected = false;
        FramesTitle.Text = "Декодированные кадры: 0";
        RawTitle.Text = "Сигнал АЦП";
        RawPlot.SetSamples(null);
        FilteredPlot.SetSamples(null);
        double? runOffset = ArchivedToolfaceProjection.ReadSessionOffset(directory);
        SessionPath.Text = directory + (runOffset.HasValue
            ? $" · Сдвиг метки отклонителя: {runOffset.Value:G}°"
            : " · Паспорт рейса отсутствует: углы отклонителя не отображаются");
        ReplayStatus.Text = "Воспроизведение архива…";

        using var playback = new CancellationTokenSource();
        _playback = playback;
        var token = playback.Token;
        double speed = 1 << Math.Clamp(PlaybackSpeed.SelectedIndex, 0, 3);
        PlaybackSpeed.IsEnabled = false;
        StopButton.IsEnabled = true;
        _refreshTimer.Start();
        try
        {
            await new UsoArchiveReplayService().ReplayForDisplayAsync(
                directory, ReceiveSignal, ReceiveFrame, runOffset, speed, token);

            if (!_closed)
                ReplayStatus.Text = token.IsCancellationRequested ? "Воспроизведение остановлено." : "Архив воспроизведён.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!_closed)
                ReplayStatus.Text = "Воспроизведение остановлено.";
        }
        finally
        {
            _refreshTimer.Stop();
            _playback = null;
            if (!_closed)
            {
                FlushIncoming();
                PlaybackSpeed.IsEnabled = true;
                StopButton.IsEnabled = false;
            }
        }
    }

    private void ReceiveSignal(SignalSnapshot signal)
    {
        lock (_incomingLock)
        {
            _pendingSignal = signal;
            _overflowDetected |= signal.OverflowDetected;
        }
    }

    private void ReceiveFrame(FrameSnapshot frame)
    {
        lock (_incomingLock)
        {
            if (_pendingFrames.Count >= VisibleFrameLimit)
                _pendingFrames.Dequeue();
            _pendingFrames.Enqueue(frame);
            _frameCount++;
        }
    }

    private void FlushIncoming()
    {
        SignalSnapshot? signal;
        FrameSnapshot[] frames;
        long count;
        bool overflowDetected;
        lock (_incomingLock)
        {
            signal = _pendingSignal;
            _pendingSignal = null;
            frames = _pendingFrames.Count == 0 ? [] : _pendingFrames.ToArray();
            _pendingFrames.Clear();
            count = _frameCount;
            overflowDetected = _overflowDetected;
        }

        if (signal is not null)
        {
            if (signal.ReplaySampleRateHz is > 0 and { } rate)
                RawTitle.Text = $"Сигнал АЦП · {rate:0.##} отсч/с";
            RawPlot.SetSamples(signal.RawSamples);
            FilteredPlot.SetSamples(signal.FilteredSamples);
        }
        foreach (var frame in frames)
        {
            _frameRows.Insert(0, FormatFrame(frame));
            if (_frameRows.Count > VisibleFrameLimit)
                _frameRows.RemoveAt(_frameRows.Count - 1);
        }
        FramesTitle.Text = $"Декодированные кадры: {count} (до {VisibleFrameLimit} последних)" +
            (overflowDetected ? " · перегрузка АЦП" : string.Empty);
    }

    private static string FormatFrame(FrameSnapshot frame)
    {
        static string Angle(double value) => double.IsFinite(value) && value > -9990
            ? value.ToString("0.##", CultureInfo.CurrentCulture) + "°"
            : "—";
        return $"№{frame.FrameNumber}  {frame.FormatId}  СП {frame.SyncCorrPct}%  " +
            $"ЗУ {Angle(frame.ZuDeg)}  Аз. сырой {Angle(frame.AzRawDeg)}  " +
            $"Аз. истинный {Angle(frame.AzTrueDeg)}  " +
            $"Отк. грав. {Angle(frame.OtkGravDeg)}  Отк. магн. {Angle(frame.OtkMagDeg)}  " +
            $"Отк. стат. {Angle(frame.OtkStatDeg)}";
    }
}
