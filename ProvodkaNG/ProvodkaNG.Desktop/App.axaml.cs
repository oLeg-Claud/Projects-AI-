using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using ProvodkaNG.Desktop.Services;
using ProvodkaNG.Desktop.ViewModels;
using ProvodkaNG.Desktop.Views;

namespace ProvodkaNG.Desktop;

public partial class App : Application
{
    private MainWindowViewModel? _mainViewModel;
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private bool _isSyncingTheme;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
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
            ActualThemeVariantChanged += OnApplicationActualThemeVariantChanged;

            ApplyThemeModeToApplication(vm.ThemeMode);

            var mainWindow = new MainWindow
            {
                DataContext = vm
            };

            desktop.ShutdownRequested += (_, _) =>
            {
                ActualThemeVariantChanged -= OnApplicationActualThemeVariantChanged;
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
            RefreshOpenWindowsVisuals();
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

        foreach (Window window in _desktop.Windows)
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
