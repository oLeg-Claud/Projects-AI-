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

            ApplyDockThemeToApplication(vm.DockTheme);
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
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyThemeModeToApplication(mode);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ApplyThemeModeToApplication(mode));
        }
    }

    private void OnViewModelDockThemeChanged(object? sender, DockVisualTheme dockTheme)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyDockThemeToApplication(dockTheme);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ApplyDockThemeToApplication(dockTheme));
        }
    }

    private void OnApplicationActualThemeVariantChanged(object? sender, EventArgs e)
    {
        if (_isSyncingTheme || _mainViewModel is null)
            return;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnApplicationActualThemeVariantChanged(sender, e));
            return;
        }

        if (_mainViewModel.ThemeMode == AppThemeMode.System)
        {
            bool systemIsDark = ActualThemeVariant != ThemeVariant.Light;
            _mainViewModel.UpdateSystemTheme(systemIsDark);
            RefreshOpenWindowsVisuals(relayout: false);
        }
    }

    private void ApplyDockThemeToApplication(DockVisualTheme dockTheme)
    {
        if (_appliedDockTheme == dockTheme)
            return;

        _isSyncingTheme = true;
        try
        {
            // Remove existing base Avalonia and Dock theme entries while preserving ShiftThemes.axaml.
            for (int i = Styles.Count - 1; i >= 0; i--)
            {
                IStyle style = Styles[i];
                if (style is FluentTheme or SimpleTheme or DockFluentTheme or DockSimpleTheme or BrowserTabTheme)
                {
                    Styles.RemoveAt(i);
                }
            }

            // Insert the selected base Avalonia + Dock theme pair before ShiftThemes.axaml.
            // Note: BrowserTabTheme already embeds DockFluentTheme internally.
            switch (dockTheme)
            {
                case DockVisualTheme.Simple:
                    Styles.Insert(0, new DockSimpleTheme());
                    Styles.Insert(0, new SimpleTheme());
                    break;

                case DockVisualTheme.Browser:
                    Styles.Insert(0, new BrowserTabTheme());
                    Styles.Insert(0, new FluentTheme());
                    break;

                default:
                    Styles.Insert(0, new DockFluentTheme());
                    Styles.Insert(0, new FluentTheme());
                    break;
            }

            _appliedDockTheme = dockTheme;

            if (_mainViewModel is not null)
            {
                ThemeVariant variant = AppThemeResolver.ToThemeVariant(_mainViewModel.ThemeMode);
                RequestedThemeVariant = variant;

                if (_desktop is not null)
                {
                    foreach (Window window in _desktop.Windows)
                    {
                        window.RequestedThemeVariant = variant;
                    }
                }
            }

            RefreshOpenWindowsVisuals(relayout: true);
        }
        finally
        {
            _isSyncingTheme = false;
        }
    }

    private void ApplyThemeModeToApplication(AppThemeMode mode)
    {
        _isSyncingTheme = true;
        try
        {
            ThemeVariant variant = AppThemeResolver.ToThemeVariant(mode);
            RequestedThemeVariant = variant;

            if (_desktop is not null)
            {
                foreach (Window window in _desktop.Windows)
                {
                    window.RequestedThemeVariant = variant;
                }
            }

            if (mode == AppThemeMode.System && _mainViewModel is not null)
            {
                bool systemIsDark = ActualThemeVariant != ThemeVariant.Light;
                _mainViewModel.UpdateSystemTheme(systemIsDark);
            }

            RefreshOpenWindowsVisuals(relayout: false);
        }
        finally
        {
            _isSyncingTheme = false;
        }
    }

    private void RefreshOpenWindowsVisuals(bool relayout)
    {
        if (_desktop is null)
            return;

        foreach (Window window in _desktop.Windows)
        {
            if (relayout)
            {
                window.InvalidateMeasure();
                window.InvalidateArrange();
            }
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
