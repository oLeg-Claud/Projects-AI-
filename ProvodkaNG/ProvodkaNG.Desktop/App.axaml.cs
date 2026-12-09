using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Themes.Simple;
using Avalonia.Threading;
using Dock.Avalonia.Themes.Browser;
using Dock.Avalonia.Themes.Fluent;
using Dock.Avalonia.Themes.Simple;
using ProvodkaNG.Desktop.Services;
using ProvodkaNG.Desktop.ViewModels;
using ProvodkaNG.Desktop.Views;

namespace ProvodkaNG.Desktop;

public partial class App : Application
{
    private MainWindowViewModel? _mainViewModel;
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private DockVisualTheme? _appliedDockTheme;
    private bool _isSyncingTheme;
    private bool _isReloadingWindows;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        _appliedDockTheme = DockVisualTheme.Fluent;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;

            bool initialSystemIsDark = QueryCurrentSystemIsDark();
            var vm = new MainWindowViewModel(initialSystemIsDark: initialSystemIsDark);
            _mainViewModel = vm;

            vm.ThemeModeChanged += OnViewModelThemeModeChanged;
            vm.DockThemeChanged += OnViewModelDockThemeChanged;
            ActualThemeVariantChanged += OnApplicationActualThemeVariantChanged;

            // Safe before any Window is created: swap root Styles while visual tree is empty.
            SwapApplicationThemeStyles(vm.DockTheme);
            ApplyThemeModeToApplication(vm.ThemeMode);

            var mainWindow = new MainWindow
            {
                DataContext = vm
            };

            desktop.ShutdownRequested += (_, _) =>
            {
                ActualThemeVariantChanged -= OnApplicationActualThemeVariantChanged;
                vm.DockThemeChanged -= OnViewModelDockThemeChanged;
                vm.ThemeModeChanged -= OnViewModelThemeModeChanged;
                vm.Dispose();
            };
            desktop.MainWindow = mainWindow;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnViewModelThemeModeChanged(object? sender, AppThemeMode mode)
    {
        // Always defer past MenuItem/Popup click handling to avoid mid-input re-templating crashes.
        Dispatcher.UIThread.Post(() => ApplyThemeModeToApplication(mode), DispatcherPriority.Background);
    }

    private void OnViewModelDockThemeChanged(object? sender, DockVisualTheme dockTheme)
    {
        // Always defer past MenuItem/Popup click handling; Avalonia does not allow swapping
        // FluentTheme/SimpleTheme/BrowserTabTheme in-place on live open windows (#15798).
        Dispatcher.UIThread.Post(() => ReloadWindowsForDockTheme(dockTheme), DispatcherPriority.Background);
    }

    private void OnApplicationActualThemeVariantChanged(object? sender, EventArgs e)
    {
        if (_isSyncingTheme || _isReloadingWindows || _mainViewModel is null)
            return;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnApplicationActualThemeVariantChanged(sender, e), DispatcherPriority.Background);
            return;
        }

        if (_mainViewModel.ThemeMode == AppThemeMode.System)
        {
            bool systemIsDark = ActualThemeVariant != ThemeVariant.Light;
            _mainViewModel.UpdateSystemTheme(systemIsDark);
            RefreshOpenWindowsVisuals();
        }
    }

    private void ReloadWindowsForDockTheme(DockVisualTheme dockTheme)
    {
        if (_appliedDockTheme == dockTheme || _isReloadingWindows)
            return;

        if (_desktop is null || _mainViewModel is null)
        {
            SwapApplicationThemeStyles(dockTheme);
            return;
        }

        _isReloadingWindows = true;
        _isSyncingTheme = true;
        ShutdownMode previousShutdownMode = _desktop.ShutdownMode;
        try
        {
            MainWindowViewModel vm = _mainViewModel;

            // Preserve current window geometry, settings, Dock splits, and floating windows before detaching old windows.
            WindowPlacementDto? placement = vm.CaptureWindowPlacement?.Invoke();
            DockNodeDto? dockSnapshot = vm.CaptureCurrentDockLayout();
            List<DockFloatingWindowDto>? floatingSnapshot = vm.CaptureCurrentFloatingWindows();
            vm.SaveWorkspaceState(placement);

            // Prevent application exit while old MainWindow closes before new MainWindow is shown.
            _desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            Window[] openWindows = _desktop.Windows.ToArray();
            MainWindow? oldMainWindow = _desktop.MainWindow as MainWindow;

            // Close floating HostWindows first so DockManager releases them cleanly.
            foreach (Window w in openWindows)
            {
                if (!ReferenceEquals(w, oldMainWindow))
                {
                    try { w.Close(); } catch { /* ignore closing errors on stale floating windows */ }
                }
            }

            if (oldMainWindow is not null)
            {
                oldMainWindow.PrepareForThemeReload();
                try { oldMainWindow.Close(); } catch { /* ignore */ }
            }

            // Now ZERO live windows exist in the visual tree — root Styles swap is completely safe.
            try
            {
                SwapApplicationThemeStyles(dockTheme);
            }
            catch
            {
                // Fallback to Fluent if an optional theme package fails to initialize.
                _appliedDockTheme = null;
                SwapApplicationThemeStyles(DockVisualTheme.Fluent);
            }

            ThemeVariant variant = AppThemeResolver.ToThemeVariant(vm.ThemeMode);
            RequestedThemeVariant = variant;

            // Rebuild a clean IRootDock tree with the saved splits/tabs/floating windows so the new DockControl
            // never reuses visual elements from the old theme.
            vm.RebuildDockLayout(dockSnapshot, floatingSnapshot);
            vm.SaveWorkspaceState(placement);

            var newMainWindow = new MainWindow
            {
                DataContext = vm,
                RequestedThemeVariant = variant
            };

            _desktop.MainWindow = newMainWindow;
            newMainWindow.Show();

            if (vm.ThemeMode == AppThemeMode.System)
            {
                bool systemIsDark = ActualThemeVariant != ThemeVariant.Light;
                vm.UpdateSystemTheme(systemIsDark);
            }
        }
        finally
        {
            _desktop.ShutdownMode = previousShutdownMode;
            _isSyncingTheme = false;
            _isReloadingWindows = false;
        }
    }

    private void SwapApplicationThemeStyles(DockVisualTheme dockTheme)
    {
        if (_appliedDockTheme == dockTheme)
            return;

        IStyle[] nextThemes = CreateThemeStyles(dockTheme);

        // Remove existing base Avalonia and Dock theme entries while preserving ShiftThemes.axaml.
        for (int i = Styles.Count - 1; i >= 0; i--)
        {
            IStyle style = Styles[i];
            if (style is FluentTheme or SimpleTheme or DockFluentTheme or DockSimpleTheme or BrowserTabTheme)
            {
                Styles.RemoveAt(i);
            }
        }

        // Insert new base Avalonia + Dock theme entries before ShiftThemes.axaml.
        for (int i = nextThemes.Length - 1; i >= 0; i--)
        {
            Styles.Insert(0, nextThemes[i]);
        }

        _appliedDockTheme = dockTheme;
    }

    private static IStyle[] CreateThemeStyles(DockVisualTheme dockTheme) => dockTheme switch
    {
        DockVisualTheme.Simple => [new SimpleTheme(), new DockSimpleTheme()],
        // BrowserTabTheme embeds DockFluentTheme internally.
        DockVisualTheme.Browser => [new FluentTheme(), new BrowserTabTheme()],
        _ => [new FluentTheme(), new DockFluentTheme()]
    };

    private void ApplyThemeModeToApplication(AppThemeMode mode)
    {
        if (_isReloadingWindows)
            return;

        _isSyncingTheme = true;
        try
        {
            ThemeVariant variant = AppThemeResolver.ToThemeVariant(mode);
            RequestedThemeVariant = variant;

            if (_desktop is not null)
            {
                foreach (Window window in _desktop.Windows.ToArray())
                {
                    window.RequestedThemeVariant = variant;
                }
            }

            if (mode == AppThemeMode.System && _mainViewModel is not null)
            {
                bool systemIsDark = ActualThemeVariant != ThemeVariant.Light;
                _mainViewModel.UpdateSystemTheme(systemIsDark);
            }

            RefreshOpenWindowsVisuals();
        }
        finally
        {
            _isSyncingTheme = false;
        }
    }

    private void RefreshOpenWindowsVisuals()
    {
        if (_desktop is null)
            return;

        foreach (Window window in _desktop.Windows.ToArray())
        {
            window.InvalidateVisual();
        }
    }

    private bool QueryCurrentSystemIsDark()
    {
        ThemeVariant? previous = RequestedThemeVariant;
        try
        {
            RequestedThemeVariant = ThemeVariant.Default;
            return ActualThemeVariant != ThemeVariant.Light;
        }
        finally
        {
            RequestedThemeVariant = previous;
        }
    }
}
