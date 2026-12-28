using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ProvodkaNG.Desktop.Docking;
using ProvodkaNG.Desktop.Services;
using ProvodkaNG.Desktop.ViewModels;

namespace ProvodkaNG.Desktop.Views;

public partial class MainWindow : Window
{
    private PixelPoint? _lastNormalPosition;
    private double _lastNormalWidth = 1500;
    private double _lastNormalHeight = 920;
    private bool _placementApplied;
    private bool _suppressSaveOnClose;
    private bool _oscMenuAttached;
    private MainWindowViewModel? _attachedVm;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        PositionChanged += OnWindowPositionChanged;
        PropertyChanged += OnWindowPropertyChanged;
        Opened += OnWindowOpened;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_attachedVm is not null)
        {
            _attachedVm.FloatingWindowsPresentationRequested -= OnFloatingWindowsPresentationRequested;
            _attachedVm.CopyUpdateReleaseAddressAsync = null;
            _attachedVm = null;
        }

        if (DataContext is MainWindowViewModel vm)
        {
            _attachedVm = vm;
            vm.FloatingWindowsPresentationRequested += OnFloatingWindowsPresentationRequested;
            vm.PickProjectFolderAsync = PickProjectFolderAsync;
            vm.PickPlanFileAsync = PickPlanFileAsync;
            vm.ShowCreateVisitDialogAsync = ShowCreateVisitDialogAsync;
            vm.ShowCreateRunDialogAsync = ShowCreateRunDialogAsync;
            vm.SaveExportFileAsync = SaveExportFileAsync;
            vm.CaptureWindowPlacement = CaptureWindowPlacement;
            vm.RequestExit = Close;
            vm.CopyUpdateReleaseAddressAsync = CopyUpdateReleaseAddressAsync;
            ApplySavedPlacementPreOpen(vm.SavedWindowPlacement);

            if (!_oscMenuAttached)
            {
                _oscMenuAttached = true;
                OscilloscopeContextMenuHelper.AttachToWindow(this, vm);
            }
        }
    }

    private void OnFloatingWindowsPresentationRequested(object? sender, EventArgs e)
    {
        if (sender is not MainWindowViewModel vm || !IsVisible)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible && ReferenceEquals(DataContext, vm))
            {
                vm.PresentRestoredFloatingWindows(ClampFloatingWindowToVisibleScreens);
            }
        }, DispatcherPriority.Loaded);
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            if (vm.SavedWindowPlacement is { } saved)
            {
                ClampPositionToVisibleScreens(saved);
                if (saved.IsMaximized)
                {
                    WindowState = WindowState.Maximized;
                }
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (IsVisible && ReferenceEquals(DataContext, vm))
                {
                    vm.PresentRestoredFloatingWindows(ClampFloatingWindowToVisibleScreens);
                    _ = vm.HandleStartupProjectPromptAsync();
                    _ = vm.StartStartupUpdateCheckAsync();
                }
            }, DispatcherPriority.Loaded);
        }

        UpdateClientChromeLayout();
    }

    private async Task CopyUpdateReleaseAddressAsync(string address)
    {
        var clipboard = Clipboard ?? throw new InvalidOperationException("Буфер обмена недоступен.");
        await clipboard.SetTextAsync(address);
    }

    private void OnWindowPositionChanged(object? sender, PixelPointEventArgs e)
    {
        if (WindowState == WindowState.Normal)
        {
            _lastNormalPosition = e.Point;
        }
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty && WindowState == WindowState.Normal)
        {
            if (Bounds.Width >= MinWidth && Bounds.Height >= MinHeight)
            {
                _lastNormalWidth = Bounds.Width;
                _lastNormalHeight = Bounds.Height;
            }
        }
        else if (e.Property == WindowStateProperty || e.Property == OffScreenMarginProperty)
        {
            UpdateClientChromeLayout();
        }
    }

    private void UpdateClientChromeLayout()
    {
        if (RootLayoutGrid is not null)
        {
            RootLayoutGrid.Margin = OffScreenMargin;
        }

        bool isMaximized = WindowState == WindowState.Maximized;
        if (MaximizeIcon is not null)
            MaximizeIcon.IsVisible = !isMaximized;
        if (RestoreIcon is not null)
            RestoreIcon.IsVisible = isMaximized;
        if (MaximizeRestoreButton is not null)
            ToolTip.SetTip(MaximizeRestoreButton, isMaximized ? "Восстановить" : "Развернуть");
    }

    private void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void TitleBarDragZone_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (e.ClickCount == 2)
        {
            ToggleMaximizeRestore();
            e.Handled = true;
            return;
        }

        BeginMoveDrag(e);
    }

    private void MinimizeButton_Click(object? sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void MaximizeRestoreButton_Click(object? sender, RoutedEventArgs e)
        => ToggleMaximizeRestore();

    private void CloseButton_Click(object? sender, RoutedEventArgs e)
        => Close();

    public void PrepareForThemeReload()
    {
        _suppressSaveOnClose = true;
        if (MainDockControl is not null)
        {
            MainDockControl.Layout = null;
        }
        DataContext = null;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_suppressSaveOnClose && DataContext is MainWindowViewModel vm)
        {
            vm.SaveWorkspaceStateOnClosing(CaptureWindowPlacement());
            vm.CloseAllFloatingWindowsForShutdown();
        }
        base.OnClosing(e);
    }

    private void ApplySavedPlacementPreOpen(WindowPlacementDto? saved)
    {
        if (saved is null || _placementApplied)
            return;
        _placementApplied = true;

        double w = double.IsFinite(saved.Width) ? Math.Max(MinWidth, saved.Width) : 1500;
        double h = double.IsFinite(saved.Height) ? Math.Max(MinHeight, saved.Height) : 920;
        Width = w;
        Height = h;
        _lastNormalWidth = w;
        _lastNormalHeight = h;

        if (saved.Left.HasValue && saved.Top.HasValue)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            var pt = new PixelPoint(saved.Left.Value, saved.Top.Value);
            Position = pt;
            _lastNormalPosition = pt;
        }
    }

    private void ClampPositionToVisibleScreens(WindowPlacementDto saved)
    {
        if (!saved.Left.HasValue || !saved.Top.HasValue)
            return;

        IReadOnlyList<Screen> screens = Screens.All;
        if (screens.Count == 0)
            return;

        var savedPt = new PixelPoint(saved.Left.Value, saved.Top.Value);
        bool visibleOnAny = false;
        foreach (Screen scr in screens)
        {
            PixelRect area = scr.WorkingArea;
            if (savedPt.X >= area.X - 80 && savedPt.X < area.Right - 80 &&
                savedPt.Y >= area.Y - 20 && savedPt.Y < area.Bottom - 60)
            {
                visibleOnAny = true;
                break;
            }
        }

        if (!visibleOnAny)
        {
            Screen primary = Screens.Primary ?? screens[0];
            PixelRect area = primary.WorkingArea;
            var safePt = new PixelPoint(
                area.X + Math.Max(0, (area.Width - (int)Math.Min(area.Width, Width)) / 2),
                area.Y + Math.Max(0, (area.Height - (int)Math.Min(area.Height, Height)) / 2));
            Position = safePt;
            _lastNormalPosition = safePt;
        }
    }

    private (double X, double Y, double Width, double Height) ClampFloatingWindowToVisibleScreens(
        double x,
        double y,
        double width,
        double height)
    {
        double safeW = double.IsFinite(width) && width >= 180.0 ? width : 420.0;
        double safeH = double.IsFinite(height) && height >= 140.0 ? height : 360.0;
        double safeX = double.IsFinite(x) ? x : 120.0;
        double safeY = double.IsFinite(y) ? y : 120.0;

        IReadOnlyList<Screen> screens = Screens.All;
        if (screens.Count == 0)
            return (safeX, safeY, safeW, safeH);

        bool visibleOnAny = false;
        foreach (Screen scr in screens)
        {
            PixelRect area = scr.WorkingArea;
            if (safeX >= area.X - 60 && safeX < area.Right - 80 &&
                safeY >= area.Y - 20 && safeY < area.Bottom - 60)
            {
                visibleOnAny = true;
                break;
            }
        }

        if (visibleOnAny)
            return (safeX, safeY, safeW, safeH);

        Screen primary = Screens.Primary ?? screens[0];
        PixelRect primaryArea = primary.WorkingArea;
        double scale = primary.Scaling > 0.1 ? primary.Scaling : 1.0;
        double maxW = Math.Max(220.0, primaryArea.Width / scale - 40.0);
        double maxH = Math.Max(180.0, primaryArea.Height / scale - 40.0);
        safeW = Math.Min(safeW, maxW);
        safeH = Math.Min(safeH, maxH);

        int clampedX = primaryArea.X + Math.Max(20, (primaryArea.Width - (int)Math.Round(safeW * scale)) / 2);
        int clampedY = primaryArea.Y + Math.Max(20, (primaryArea.Height - (int)Math.Round(safeH * scale)) / 2);
        return (clampedX, clampedY, safeW, safeH);
    }

    private WindowPlacementDto CaptureWindowPlacement()
    {
        bool maximized = WindowState == WindowState.Maximized;
        PixelPoint pos = WindowState == WindowState.Normal
            ? Position
            : (_lastNormalPosition ?? Position);
        double w = WindowState == WindowState.Normal && Bounds.Width >= MinWidth
            ? Bounds.Width
            : _lastNormalWidth;
        double h = WindowState == WindowState.Normal && Bounds.Height >= MinHeight
            ? Bounds.Height
            : _lastNormalHeight;

        return new WindowPlacementDto
        {
            Left = pos.X,
            Top = pos.Y,
            Width = Math.Round(w),
            Height = Math.Round(h),
            IsMaximized = maximized
        };
    }

    private async Task<string?> PickProjectFolderAsync(string title)
    {
        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });

        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    private async Task<string?> PickPlanFileAsync(string title)
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("План траектории (CSV / TXT)") { Patterns = ["*.csv", "*.txt", "*.dat", "*.tsv"] },
                FilePickerFileTypes.All
            ]
        });

        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    private async Task<CreateVisitDialogResult?> ShowCreateVisitDialogAsync(CreateVisitDialogViewModel dialogVm)
    {
        var dialog = new CreateVisitDialog(dialogVm);
        return await dialog.ShowDialog<CreateVisitDialogResult?>(this);
    }

    private async Task<CreateRunDialogResult?> ShowCreateRunDialogAsync(CreateRunDialogViewModel dialogVm)
    {
        var dialog = new CreateRunDialog(dialogVm);
        return await dialog.ShowDialog<CreateRunDialogResult?>(this);
    }

    private async Task<string?> SaveExportFileAsync(string title, string suggestedFileName, string defaultExtension)
    {
        string cleanExt = defaultExtension.StartsWith('.') ? defaultExtension : ".txt";
        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = cleanExt.TrimStart('.'),
            FileTypeChoices =
            [
                new FilePickerFileType($"Файл ({cleanExt})") { Patterns = [$"*{cleanExt}"] },
                FilePickerFileTypes.All
            ]
        });

        return file?.TryGetLocalPath();
    }
}
