using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProvodkaNG.Desktop.Services;

namespace ProvodkaNG.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly IReleaseUpdateChecker _updateChecker;
    private readonly Action<Uri> _openUpdateRelease;
    private readonly Version _installedVersion;
    private readonly bool _supportsWindowsX64Update;
    private readonly CancellationTokenSource _updateLifetime = new();
    private int _startupUpdateCheckStarted;
    private int _updateCheckBusy;

    [ObservableProperty] private bool _autoCheckUpdates = true;
    [ObservableProperty] private bool _updateCheckInProgress;
    [ObservableProperty] private string _updateStatusText = "Обновления не проверялись.";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateAvailable))]
    [NotifyPropertyChangedFor(nameof(UpdateIndicatorText))]
    [NotifyPropertyChangedFor(nameof(UpdateOpenMenuLabel))]
    [NotifyPropertyChangedFor(nameof(UpdateReleaseAddress))]
    private ReleaseUpdateInfo? _availableUpdate;

    public string CurrentAppVersion => _installedVersion.ToString(4);
    public bool HasUpdateAvailable => GitHubUpdateChecker.IsValidOffer(AvailableUpdate, _installedVersion);
    public string UpdateIndicatorText => HasUpdateAvailable ? $"Обновление {AvailableUpdate!.Version.ToString(4)}" : string.Empty;
    public string UpdateOpenMenuLabel => HasUpdateAvailable
        ? $"Открыть выпуск {AvailableUpdate!.Version.ToString(4)} на GitHub"
        : "Открыть выпуск на GitHub";
    public string UpdateReleaseAddress => HasUpdateAvailable ? AvailableUpdate!.ReleasePage.AbsoluteUri : string.Empty;

    // Wired to the actual desktop clipboard by MainWindow. Copying is allowed even
    // while active, to let the operator visit the canonical page after safely exiting.
    public Func<string, Task>? CopyUpdateReleaseAddressAsync { get; set; }

    internal static Version ResolveInstalledVersion()
    {
        var assembly = typeof(MainWindowViewModel).Assembly;
        if (Version.TryParse(assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version, out var fileVersion))
            return GitHubUpdateChecker.Normalize(fileVersion);
        return GitHubUpdateChecker.Normalize(assembly.GetName().Version ??
            throw new InvalidOperationException("Не задана версия сборки ПРОВОДКА NG."));
    }

    private static void OpenReleasePage(Uri uri)
    {
        // Only a canonical HTTPS GitHub release page is passed here, never a command,
        // downloaded binary, or URL taken directly from a release body.
        Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true })?.Dispose();
    }

    partial void OnAutoCheckUpdatesChanged(bool value) => SaveSettingsIfReady();

    public Task StartStartupUpdateCheckAsync()
    {
        // The real MainWindow invokes this once after it opens. Theme reloads/reopens
        // do not repeat it, and VM-only construction never makes a network request.
        if (_disposed || Interlocked.Exchange(ref _startupUpdateCheckStarted, 1) != 0 ||
            !AutoCheckUpdates || !_supportsWindowsX64Update)
            return Task.CompletedTask;
        return CheckForUpdatesAsync();
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (_disposed || Interlocked.CompareExchange(ref _updateCheckBusy, 1, 0) != 0) return;
        try
        {
            AvailableUpdate = null;
            if (!_supportsWindowsX64Update)
            {
                UpdateStatusText = "Автоматическая проверка пакета доступна только для Windows x64.";
                return;
            }

            UpdateCheckInProgress = true;
            UpdateStatusText = "Проверка обновлений на GitHub…";
            var token = _updateLifetime.Token;
            // Do not block the UI, telemetry or startup project prompt, including
            // when DNS/connect stalls. The check is metadata only.
            var result = await Task.Run(() => _updateChecker.CheckAsync(_installedVersion, token), token);
            if (_disposed || token.IsCancellationRequested) return;
            switch (result.Status)
            {
                case ReleaseUpdateStatus.Available when GitHubUpdateChecker.IsValidOffer(result.Release, _installedVersion):
                    AvailableUpdate = result.Release;
                    UpdateStatusText = $"Доступна версия {AvailableUpdate!.Version.ToString(4)}. " +
                        "Установщик не скачан. Закройте рейс и программу перед ручным обновлением; " +
                        "используйте страницу выпуска и проверьте контрольную сумму.";
                    break;
                case ReleaseUpdateStatus.NoStableRelease:
                    UpdateStatusText = "На GitHub не найден стабильный опубликованный выпуск.";
                    break;
                case ReleaseUpdateStatus.NotNewer:
                    UpdateStatusText = $"Установленная версия {CurrentAppVersion} не старее опубликованной.";
                    break;
                case ReleaseUpdateStatus.InvalidRelease:
                case ReleaseUpdateStatus.Available:
                    UpdateStatusText = "Выпуск не соответствует формату безопасного обновления (версия или установщик).";
                    break;
                default:
                    UpdateStatusText = "Не удалось проверить обновления. Работа программы продолжена; повторите позже.";
                    break;
            }
        }
        catch (OperationCanceledException) when (_disposed || _updateLifetime.IsCancellationRequested)
        {
            // Shutdown: no popup, no changes to project/archive/log.
        }
        catch (Exception)
        {
            if (!_disposed)
                UpdateStatusText = "Не удалось проверить обновления. Работа программы продолжена; повторите позже.";
        }
        finally
        {
            if (!_disposed)
                UpdateCheckInProgress = false;
            Interlocked.Exchange(ref _updateCheckBusy, 0);
        }
    }

    private bool IsReleaseOpeningBlocked()
    {
        // A check only reads public release metadata, but opening the web page
        // must never interrupt a run, live acquisition, pending persistence or
        // gateway traffic. An old restored run is treated as active, too.
        if (_disposed || HasActiveRun || IsConnected || IsWitsGatewayRunning || IsDrillerPanelRunning ||
            HasUnsavedProjectChanges || LastProjectDiskError is not null || LastArchiveCloseTimedOut ||
            _archive is not null || !_archiveCloseChain.IsCompleted || SyncOutboxNowCommand.IsRunning)
            return true;
        if (_activeProject is { } ws &&
            (ws.IsProjectSaveIncomplete || ws.HasPassportSaveFailure || _projectStore.GetOutboxCount(ws) > 0))
            return true;
        try
        {
            if (_engine?.IsRunning == true) return true;
        }
        catch (Exception)
        {
            return true; // racing engine shutdown is not evidence that acquisition has stopped
        }

        // Flush worker clears dirty flags before disk I/O, so inspect its execution
        // gate first rather than relying on a UI-only pending-count property.
        if (!Monitor.TryEnter(_persistExecLock)) return true;
        try
        {
            lock (_persistLock)
                return _pendingFlushes.Any(p => p.HasAnyDirty || p.HasAnyFailed);
        }
        finally
        {
            Monitor.Exit(_persistExecLock);
        }
    }

    [RelayCommand]
    private void OpenUpdateRelease()
    {
        if (!HasUpdateAvailable || !_supportsWindowsX64Update) return;
        if (IsReleaseOpeningBlocked())
        {
            UpdateStatusText = "Переход отложен: активен рейс, приём или запись данных. " +
                "Скопируйте адрес выпуска и откройте его после завершения работы и закрытия программы.";
            return;
        }

        try
        {
            _openUpdateRelease(AvailableUpdate!.ReleasePage);
            UpdateStatusText = "Открыта страница выпуска GitHub. Закройте программу перед ручным запуском установщика.";
        }
        catch (Exception)
        {
            UpdateStatusText = "Не удалось открыть страницу выпуска. Скопируйте адрес и откройте его вручную.";
        }
    }

    [RelayCommand]
    private async Task CopyUpdateReleaseLinkAsync()
    {
        if (!HasUpdateAvailable || CopyUpdateReleaseAddressAsync is null) return;
        try
        {
            await CopyUpdateReleaseAddressAsync(UpdateReleaseAddress);
            if (!_disposed)
                UpdateStatusText = "Адрес выпуска скопирован. Откройте его после завершения работы и закрытия программы.";
        }
        catch (Exception)
        {
            if (!_disposed) UpdateStatusText = "Не удалось скопировать адрес выпуска.";
        }
    }

    private void CancelUpdateChecks()
    {
        _updateLifetime.Cancel();
        // Keep the token source alive until an in-flight check finishes. It has no
        // unmanaged wait handle; no synchronous wait is added to app shutdown.
    }
}
