using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;
using ProvodkaNG.Desktop.Controls;
using ProvodkaNG.Desktop.Services;
using ProvodkaNG.Desktop.ViewModels;
using ProvodkaNG.Desktop.Views;

namespace ProvodkaNG.Desktop.Docking;

/// <summary>
/// Dynamically injects panel-specific settings (Oscilloscope, Spectrum/Spectrogram, Toolface, and SP Correlation)
/// into the Non-Client (NC) chrome menu (<see cref="ToolChromeControl.ToolFlyout"/>) and
/// tab context menu (<see cref="ToolTabStripItem.TabContextMenu"/>) whenever the user
/// right-clicks or opens the header menu of the corresponding tool window (both docked and floating).
/// Works identically across Fluent, Simple, and Browser Dock themes.
/// </summary>
public static class OscilloscopeContextMenuHelper
{
    private const string PanelMenuTag = "ProvodkaNG.PanelSettingsItem";

    public static void AttachToWindow(Window window, MainWindowViewModel vm)
    {
        window.AddHandler(
            Control.ContextRequestedEvent,
            (_, e) => HandleContextRequested(e, vm),
            RoutingStrategies.Tunnel,
            handledEventsToo: true);

        window.AddHandler(
            InputElement.PointerPressedEvent,
            (_, e) =>
            {
                // Sync before PART_MenuButton left-click flyout OR right-click context flyout opens
                PointerPointProperties props = e.GetCurrentPoint(window).Properties;
                if (props.IsRightButtonPressed || props.IsLeftButtonPressed)
                {
                    HandleTargetElement(e.Source, vm);
                }
            },
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
    }

    private static void HandleContextRequested(ContextRequestedEventArgs e, MainWindowViewModel vm)
    {
        if (e.Source is Visual visual &&
            FindAncestor<ToolTabStripItem>(visual) is null &&
            FindAncestor<DocumentTabStripItem>(visual) is null &&
            TryFindToolfaceClientTarget(visual, out ContextMenu menu, out ToolfaceDialControl dial))
        {
            double? mouseAngleDeg = null;
            if (e.TryGetPosition(dial, out Point mousePos) &&
                ToolfaceDialControl.TryComputeAngleFromPoint(dial.Bounds.Size, mousePos, out double computedDeg))
            {
                mouseAngleDeg = computedDeg;
            }

            PopulateToolfaceClientContextMenu(menu.Items, vm, mouseAngleDeg);
            return;
        }

        HandleTargetElement(e.Source, vm);
    }

    private static bool TryFindToolfaceClientTarget(
        Visual start,
        out ContextMenu menu,
        out ToolfaceDialControl dial)
    {
        menu = null!;
        dial = null!;

        Visual? current = start;
        while (current is not null)
        {
            if (current is ToolChromeControl)
                return false;

            if (current is Control ctrl &&
                ctrl.DataContext is ToolfaceTool &&
                ctrl.ContextMenu is ContextMenu existingMenu)
            {
                ToolfaceDialControl? foundDial = FindDescendant<ToolfaceDialControl>(ctrl);
                if (foundDial is not null)
                {
                    menu = existingMenu;
                    dial = foundDial;
                    return true;
                }
            }

            current = current.GetVisualParent();
        }

        return false;
    }

    private static T? FindDescendant<T>(Visual root) where T : Visual
    {
        if (root is T self)
            return self;

        foreach (Visual child in root.GetVisualChildren())
        {
            T? match = FindDescendant<T>(child);
            if (match is not null)
                return match;
        }
        return null;
    }

    private static void PopulateToolfaceClientContextMenu(
        ItemCollection items,
        MainWindowViewModel vm,
        double? mouseAngleDeg)
    {
        items.Clear();

        if (mouseAngleDeg is { } targetByMouse)
        {
            string formatted = ToolfaceSettingsHelper.FormatAngle(targetByMouse, vm.ToolfaceAngleFormat);
            var setMouseTargetItem = new MenuItem
            {
                Header = $"Задать целевой угол: {formatted}"
            };
            setMouseTargetItem.Click += (_, _) => vm.SetToolfaceTargetDeg(targetByMouse, enableTarget: true);
            items.Add(setMouseTargetItem);
        }

        var snapCurrentItem = new MenuItem
        {
            Header = "Задать текущий угол как целевой",
            IsEnabled = vm.IsToolfaceAngleValid
        };
        snapCurrentItem.Click += (_, _) => vm.SetCurrentToolfaceAsTargetCommand.Execute(null);
        items.Add(snapCurrentItem);

        items.Add(CreateCheckItem(
            "Показать целевой сектор",
            vm.ToolfaceTargetEnabled,
            v => vm.ToolfaceTargetEnabled = v));

        var tolSub = new MenuItem { Header = "Допуск сектора" };
        double[] tolerances = [5.0, 10.0, 15.0, 30.0];
        foreach (double tol in tolerances)
        {
            double targetTol = tol;
            tolSub.Items.Add(CreateRadioItem(
                $"±{targetTol:0}°",
                "TfClientTol",
                Math.Abs(vm.ToolfaceToleranceDeg - targetTol) < 0.1,
                () => vm.SetToolfaceToleranceDeg(targetTol)));
        }
        items.Add(tolSub);

        items.Add(new Separator());

        items.Add(CreateCheckItem(
            "Пауза (стоп-кадр)",
            vm.ToolfaceIsFrozen,
            v => vm.ToolfaceIsFrozen = v));

        var clearItem = new MenuItem { Header = "Очистить историю точек" };
        clearItem.Click += (_, _) => vm.ClearToolfaceHistoryCommand.Execute(null);
        items.Add(clearItem);
    }

    private static void HandleTargetElement(object? source, MainWindowViewModel vm)
    {
        if (source is not Visual visual)
            return;

        if (FindAncestor<DocumentTabStripItem>(visual) is { DocumentContextMenu: ContextMenu documentMenu } document)
        {
            FloatingDockMenu.Prepare(documentMenu, document.DataContext as IDockable);
            SyncMenuItems(documentMenu.Items, vm, document.DataContext is SyncCorrelationDocument sp ? sp : null);
            return;
        }

        ToolTabStripItem? tabItem = FindAncestor<ToolTabStripItem>(visual);
        if (tabItem is not null && tabItem.TabContextMenu is ContextMenu tabMenu)
        {
            FloatingDockMenu.Prepare(tabMenu, tabItem.DataContext as IDockable);
            SyncMenuItems(tabMenu.Items, vm, tabItem.DataContext);
            return;
        }

        ToolChromeControl? chrome = FindAncestor<ToolChromeControl>(visual);
        if (chrome is not null && chrome.ToolFlyout is MenuFlyout flyout)
        {
            IDockable? activePanel = (chrome.DataContext as IToolDock)?.ActiveDockable;
            FloatingDockMenu.Prepare(flyout, activePanel);
            SyncMenuItems(flyout.Items, vm, activePanel);
        }
    }

    private static T? FindAncestor<T>(Visual? current) where T : Visual
    {
        while (current is not null)
        {
            if (current is T match)
                return match;
            current = current.GetVisualParent();
        }
        return null;
    }

    private static void SyncMenuItems(ItemCollection items, MainWindowViewModel vm, object? activePanel)
    {
        // Always strip previously injected tagged items first (ToolChromeControlContextMenu is a shared resource).
        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (items[i] is Control ctrl && Equals(ctrl.Tag, PanelMenuTag))
            {
                items.RemoveAt(i);
            }
        }

        IReadOnlyList<Control>? injected = activePanel switch
        {
            OscilloscopeDocument => BuildOscilloscopeMenuItems(vm),
            SpectrumDocument => BuildSpectrumMenuItems(vm),
            ToolfaceTool => BuildToolfaceMenuItems(vm),
            SyncCorrelationDocument => BuildSyncCorrelationMenuItems(vm),
            _ => null
        };

        if (injected is null)
            return;

        foreach (Control item in injected)
        {
            items.Add(item);
        }
    }

    private static IReadOnlyList<Control> BuildSyncCorrelationMenuItems(MainWindowViewModel vm)
    {
        var settings = TelemetryMenu.CreateItems(vm);
        foreach (Control item in settings)
            item.Tag = PanelMenuTag;

        return [new Separator { Tag = PanelMenuTag }, .. settings];
    }

    private static IReadOnlyList<Control> BuildOscilloscopeMenuItems(MainWindowViewModel vm)
    {
        var list = new List<Control>
        {
            new Separator { Tag = PanelMenuTag }
        };

        // 1. Режим развёртки
        var sweepMenu = new MenuItem { Header = "Режим развёртки", Tag = PanelMenuTag };
        sweepMenu.Items.Add(CreateRadioItem(
            "Циклическая (перезапись без прокрутки)",
            "OscSweepModeNc",
            vm.OscSweepMode == OscilloscopeSweepMode.Cyclic,
            () => vm.SetOscSweepMode(OscilloscopeSweepMode.Cyclic)));
        sweepMenu.Items.Add(CreateRadioItem(
            "Бегущая лента (прокрутка)",
            "OscSweepModeNc",
            vm.OscSweepMode == OscilloscopeSweepMode.Scroll,
            () => vm.SetOscSweepMode(OscilloscopeSweepMode.Scroll)));
        list.Add(sweepMenu);

        // 2. Единицы измерения
        var unitsMenu = new MenuItem { Header = "Единицы измерения", Tag = PanelMenuTag };
        unitsMenu.Items.Add(CreateRadioItem(
            "Вольты (В / мВ / мкВ)",
            "OscUnitNc",
            vm.OscDisplayUnit == OscilloscopeDisplayUnit.Volts,
            () => vm.SetOscDisplayUnit(OscilloscopeDisplayUnit.Volts)));
        unitsMenu.Items.Add(CreateRadioItem(
            "Отсчёты АЦП (код)",
            "OscUnitNc",
            vm.OscDisplayUnit == OscilloscopeDisplayUnit.AdcCounts,
            () => vm.SetOscDisplayUnit(OscilloscopeDisplayUnit.AdcCounts)));
        unitsMenu.Items.Add(new Separator());
        unitsMenu.Items.Add(CreateCheckItem(
            $"Приводить ко входу УСО (÷ ×{OscilloscopeVoltageFormatter.GetPgaGainFactor(vm.EffectiveGainIndex)})",
            vm.OscDivideByPga,
            v => vm.OscDivideByPga = v));
        list.Add(unitsMenu);

        // 3. Связь по входу (AC / DC)
        var couplingMenu = new MenuItem { Header = "Связь по входу (AC / DC)", Tag = PanelMenuTag };
        couplingMenu.Items.Add(CreateRadioItem(
            "AC (центрирование без DC)",
            "OscCouplingNc",
            vm.OscCoupling == OscilloscopeCoupling.Ac,
            () => vm.SetOscCoupling(OscilloscopeCoupling.Ac)));
        couplingMenu.Items.Add(CreateRadioItem(
            "DC (относительно 0 В)",
            "OscCouplingNc",
            vm.OscCoupling == OscilloscopeCoupling.Dc,
            () => vm.SetOscCoupling(OscilloscopeCoupling.Dc)));
        list.Add(couplingMenu);

        // 4. Каналы
        var tracesMenu = new MenuItem { Header = "Каналы", Tag = PanelMenuTag };
        tracesMenu.Items.Add(CreateCheckItem(
            "Входной сигнал",
            vm.OscShowRaw,
            v => vm.OscShowRaw = v));
        tracesMenu.Items.Add(CreateCheckItem(
            "После фильтра",
            vm.OscShowFiltered,
            v => vm.OscShowFiltered = v));
        list.Add(tracesMenu);

        // 5. Масштаб по вертикали
        var scaleMenu = new MenuItem { Header = "Масштаб по вертикали", Tag = PanelMenuTag };
        scaleMenu.Items.Add(CreateRadioItem(
            "Автомасштаб",
            "OscScaleNc",
            vm.OscManualRangeVolts <= 0.0,
            () => vm.SetOscManualRangeVolts(0.0)));
        scaleMenu.Items.Add(new Separator());
        double[] ranges = [0.001, 0.01, 0.05, 0.1, 0.5, 1.0, 2.5];
        foreach (double r in ranges)
        {
            double rangeVal = r;
            string label = $"±{OscilloscopeVoltageFormatter.FormatVolts(rangeVal)}";
            scaleMenu.Items.Add(CreateRadioItem(
                label,
                "OscScaleNc",
                Math.Abs(vm.OscManualRangeVolts - rangeVal) < 1e-6,
                () => vm.SetOscManualRangeVolts(rangeVal)));
        }
        list.Add(scaleMenu);

        // 6. Длина окна (отсчётов)
        var windowMenu = new MenuItem { Header = "Длина окна", Tag = PanelMenuTag };
        int[] lengths = [512, 1024, 2048, 4096];
        foreach (int len in lengths)
        {
            int targetLen = len;
            windowMenu.Items.Add(CreateRadioItem(
                $"{targetLen} отсчётов",
                "OscWindowLenNc",
                vm.OscWindowLength == targetLen,
                () => vm.SetOscWindowLength(targetLen)));
        }
        list.Add(windowMenu);

        // 7. Сетка, пауза, очистка
        list.Add(CreateCheckItem(
            "Сетка осциллографа",
            vm.OscShowGrid,
            v => vm.OscShowGrid = v,
            PanelMenuTag));

        list.Add(CreateCheckItem(
            "Пауза (стоп-кадр)",
            vm.OscIsFrozen,
            v => vm.OscIsFrozen = v,
            PanelMenuTag));

        var clearItem = new MenuItem { Header = "Очистить осциллограмму", Tag = PanelMenuTag };
        clearItem.Click += (_, _) => vm.ClearOscilloscopeCommand.Execute(null);
        list.Add(clearItem);

        return list;
    }

    private static IReadOnlyList<Control> BuildSpectrumMenuItems(MainWindowViewModel vm)
    {
        var list = new List<Control>
        {
            new Separator { Tag = PanelMenuTag }
        };

        // 1. Режим отображения
        var modeMenu = new MenuItem { Header = "Режим отображения", Tag = PanelMenuTag };
        modeMenu.Items.Add(CreateRadioItem(
            "Спектр (БПФ)",
            "SpecModeNc",
            vm.SpecDisplayMode == SpectrumDisplayMode.Spectrum,
            () => vm.SetSpecDisplayMode(SpectrumDisplayMode.Spectrum)));
        modeMenu.Items.Add(CreateRadioItem(
            "Спектрограмма (водопад)",
            "SpecModeNc",
            vm.SpecDisplayMode == SpectrumDisplayMode.Spectrogram,
            () => vm.SetSpecDisplayMode(SpectrumDisplayMode.Spectrogram)));
        modeMenu.Items.Add(CreateRadioItem(
            "Спектр + спектрограмма",
            "SpecModeNc",
            vm.SpecDisplayMode == SpectrumDisplayMode.Combined,
            () => vm.SetSpecDisplayMode(SpectrumDisplayMode.Combined)));
        list.Add(modeMenu);

        // 2. Источник сигнала
        var sourceMenu = new MenuItem { Header = "Источник сигнала", Tag = PanelMenuTag };
        sourceMenu.Items.Add(CreateRadioItem(
            "После фильтра (КИХ)",
            "SpecSourceNc",
            vm.SpecSignalSource == SpectrumSignalSource.Filtered,
            () => vm.SetSpecSignalSource(SpectrumSignalSource.Filtered)));
        sourceMenu.Items.Add(CreateRadioItem(
            "Входной сигнал (RAW)",
            "SpecSourceNc",
            vm.SpecSignalSource == SpectrumSignalSource.Raw,
            () => vm.SetSpecSignalSource(SpectrumSignalSource.Raw)));
        list.Add(sourceMenu);

        // 3. Диапазон частот
        var freqMenu = new MenuItem { Header = "Диапазон частот", Tag = PanelMenuTag };
        freqMenu.Items.Add(CreateRadioItem(
            "0 – 25 Гц (несущие)",
            "SpecFreqNc",
            Math.Abs(vm.SpecMaxFreqHz - 25.0) < 0.1,
            () => vm.SetSpecMaxFreqHz(25.0)));
        freqMenu.Items.Add(CreateRadioItem(
            "0 – 65 Гц (стандарт)",
            "SpecFreqNc",
            Math.Abs(vm.SpecMaxFreqHz - 65.0) < 0.1,
            () => vm.SetSpecMaxFreqHz(65.0)));
        freqMenu.Items.Add(CreateRadioItem(
            "0 – 125 Гц (широкий)",
            "SpecFreqNc",
            Math.Abs(vm.SpecMaxFreqHz - 125.0) < 0.1,
            () => vm.SetSpecMaxFreqHz(125.0)));
        freqMenu.Items.Add(CreateRadioItem(
            "Полный (до Fs/2)",
            "SpecFreqNc",
            vm.SpecMaxFreqHz <= 0.0,
            () => vm.SetSpecMaxFreqHz(0.0)));
        list.Add(freqMenu);

        // 4. Динамический диапазон (дБ)
        var floorMenu = new MenuItem { Header = "Динамический диапазон", Tag = PanelMenuTag };
        double[] floors = [-40.0, -60.0, -80.0, -100.0];
        foreach (double f in floors)
        {
            double floorVal = f;
            int span = (int)Math.Abs(floorVal);
            floorMenu.Items.Add(CreateRadioItem(
                $"{span} дБ (0 … {floorVal:0} дБ)",
                "SpecFloorDbNc",
                Math.Abs(vm.SpecFloorDb - floorVal) < 0.1,
                () => vm.SetSpecFloorDb(floorVal)));
        }
        list.Add(floorMenu);

        // 5. Размер окна БПФ
        var fftMenu = new MenuItem { Header = "Размер окна БПФ", Tag = PanelMenuTag };
        int[] fftSizes = [256, 512, 1024, 2048];
        foreach (int sz in fftSizes)
        {
            int targetSz = sz;
            fftMenu.Items.Add(CreateRadioItem(
                $"{targetSz} точек",
                "SpecFftSizeNc",
                vm.SpecFftSize == targetSz,
                () => vm.SetSpecFftSize(targetSz)));
        }
        list.Add(fftMenu);

        // 6. Палитра спектрограммы
        var paletteMenu = new MenuItem { Header = "Палитра спектрограммы", Tag = PanelMenuTag };
        paletteMenu.Items.Add(CreateRadioItem(
            "Инферно",
            "SpecPaletteNc",
            vm.SpecPalette == SpectrogramPalette.Inferno,
            () => vm.SetSpecPalette(SpectrogramPalette.Inferno)));
        paletteMenu.Items.Add(CreateRadioItem(
            "Виридис",
            "SpecPaletteNc",
            vm.SpecPalette == SpectrogramPalette.Viridis,
            () => vm.SetSpecPalette(SpectrogramPalette.Viridis)));
        paletteMenu.Items.Add(CreateRadioItem(
            "Радуга (Turbo)",
            "SpecPaletteNc",
            vm.SpecPalette == SpectrogramPalette.Turbo,
            () => vm.SetSpecPalette(SpectrogramPalette.Turbo)));
        paletteMenu.Items.Add(CreateRadioItem(
            "Оттенки серого",
            "SpecPaletteNc",
            vm.SpecPalette == SpectrogramPalette.Grayscale,
            () => vm.SetSpecPalette(SpectrogramPalette.Grayscale)));
        list.Add(paletteMenu);

        // 7. Глубина спектрограммы
        var historyMenu = new MenuItem { Header = "Глубина спектрограммы", Tag = PanelMenuTag };
        int[] depths = [120, 240, 480];
        foreach (int depth in depths)
        {
            int targetDepth = depth;
            historyMenu.Items.Add(CreateRadioItem(
                $"{targetDepth} строк",
                "SpecHistoryNc",
                vm.SpecHistoryRows == targetDepth,
                () => vm.SetSpecHistoryRows(targetDepth)));
        }
        list.Add(historyMenu);

        // 8. Сетка, удержание пиков, пауза, очистка
        list.Add(new Separator { Tag = PanelMenuTag });

        list.Add(CreateCheckItem(
            "Сетка и маркер несущей",
            vm.SpecShowGrid,
            v => vm.SpecShowGrid = v,
            PanelMenuTag));

        list.Add(CreateCheckItem(
            "Удержание пиков (Max Hold)",
            vm.SpecPeakHold,
            v => vm.SpecPeakHold = v,
            PanelMenuTag));

        list.Add(CreateCheckItem(
            "Пауза (стоп-кадр)",
            vm.SpecIsFrozen,
            v => vm.SpecIsFrozen = v,
            PanelMenuTag));

        var clearItem = new MenuItem { Header = "Очистить спектрограмму и пики", Tag = PanelMenuTag };
        clearItem.Click += (_, _) => vm.ClearSpectrumCommand.Execute(null);
        list.Add(clearItem);

        return list;
    }

    private static IReadOnlyList<Control> BuildToolfaceMenuItems(MainWindowViewModel vm)
    {
        var list = new List<Control>
        {
            new Separator { Tag = PanelMenuTag }
        };

        // 1. Канал отклонителя
        var channelMenu = new MenuItem { Header = "Канал отклонителя", Tag = PanelMenuTag };
        channelMenu.Items.Add(CreateRadioItem(
            "Авто (GTF / MTF / OTKu)",
            "TfChannelNc",
            vm.ToolfaceChannelFilter == ToolfaceChannelFilter.Auto,
            () => vm.SetToolfaceChannelFilter(ToolfaceChannelFilter.Auto)));
        channelMenu.Items.Add(CreateRadioItem(
            "Только GTF (гравитационный)",
            "TfChannelNc",
            vm.ToolfaceChannelFilter == ToolfaceChannelFilter.GravityOnly,
            () => vm.SetToolfaceChannelFilter(ToolfaceChannelFilter.GravityOnly)));
        channelMenu.Items.Add(CreateRadioItem(
            "Только MTF (магнитный)",
            "TfChannelNc",
            vm.ToolfaceChannelFilter == ToolfaceChannelFilter.MagneticOnly,
            () => vm.SetToolfaceChannelFilter(ToolfaceChannelFilter.MagneticOnly)));
        channelMenu.Items.Add(CreateRadioItem(
            "Только OTKu (статический)",
            "TfChannelNc",
            vm.ToolfaceChannelFilter == ToolfaceChannelFilter.StaticOnly,
            () => vm.SetToolfaceChannelFilter(ToolfaceChannelFilter.StaticOnly)));
        list.Add(channelMenu);

        // 2. Шкала угла
        var formatMenu = new MenuItem { Header = "Шкала угла", Tag = PanelMenuTag };
        formatMenu.Items.Add(CreateRadioItem(
            "0° … 360° (круговая)",
            "TfAngleFmtNc",
            vm.ToolfaceAngleFormat == ToolfaceAngleFormat.Range0To360,
            () => vm.SetToolfaceAngleFormat(ToolfaceAngleFormat.Range0To360)));
        formatMenu.Items.Add(CreateRadioItem(
            "−180° … +180° (Л / П)",
            "TfAngleFmtNc",
            vm.ToolfaceAngleFormat == ToolfaceAngleFormat.SignedLeftRight,
            () => vm.SetToolfaceAngleFormat(ToolfaceAngleFormat.SignedLeftRight)));
        list.Add(formatMenu);

        // 3. История (шлейф точек)
        var historyMenu = new MenuItem { Header = "История (шлейф точек)", Tag = PanelMenuTag };
        historyMenu.Items.Add(CreateRadioItem(
            "Откл. (без точек)",
            "TfHistoryLenNc",
            vm.ToolfaceHistoryLength == 0,
            () => vm.SetToolfaceHistoryLength(0)));
        int[] lengths = [6, 12, 24];
        foreach (int len in lengths)
        {
            int targetLen = len;
            historyMenu.Items.Add(CreateRadioItem(
                $"{targetLen} точек",
                "TfHistoryLenNc",
                vm.ToolfaceHistoryLength == targetLen,
                () => vm.SetToolfaceHistoryLength(targetLen)));
        }
        historyMenu.Items.Add(new Separator());
        historyMenu.Items.Add(CreateCheckItem(
            "Только точки текущего канала",
            vm.ToolfaceHistoryMatchChannel,
            v => vm.ToolfaceHistoryMatchChannel = v));
        list.Add(historyMenu);

        // 4. Смещение угла (поправка КНБК)
        var offsetMenu = new MenuItem { Header = "Смещение угла (поправка)", Tag = PanelMenuTag };
        offsetMenu.Items.Add(CreateRadioItem(
            "0° (без смещения)",
            "TfOffsetNc",
            Math.Abs(vm.ToolfaceOffsetDeg) < 0.05,
            () => vm.SetToolfaceOffsetDeg(0.0)));
        offsetMenu.Items.Add(new Separator());
        double[] offsets = [5.0, 15.0, 45.0, 90.0, 180.0, -90.0, -45.0, -15.0, -5.0];
        foreach (double off in offsets)
        {
            double val = off;
            string lbl = val == 180.0 ? "180°" : (val > 0 ? $"+{val:0}°" : $"{val:0}°");
            offsetMenu.Items.Add(CreateRadioItem(
                lbl,
                "TfOffsetNc",
                Math.Abs(vm.ToolfaceOffsetDeg - val) < 0.05,
                () => vm.SetToolfaceOffsetDeg(val)));
        }
        list.Add(offsetMenu);

        // 5. Целевой сектор
        var targetMenu = new MenuItem { Header = "Целевой сектор", Tag = PanelMenuTag };
        targetMenu.Items.Add(CreateCheckItem(
            "Показать целевой сектор",
            vm.ToolfaceTargetEnabled,
            v => vm.ToolfaceTargetEnabled = v));

        var snapTargetItem = new MenuItem
        {
            Header = "Задать текущий угол как целевой",
            IsEnabled = vm.IsToolfaceAngleValid
        };
        snapTargetItem.Click += (_, _) => vm.SetCurrentToolfaceAsTargetCommand.Execute(null);
        targetMenu.Items.Add(snapTargetItem);

        var targetAngleSub = new MenuItem { Header = "Целевой угол" };
        double[] targetAngles = [0.0, 45.0, 90.0, 135.0, 180.0, 225.0, 270.0, 315.0];
        foreach (double ang in targetAngles)
        {
            double targetAng = ang;
            targetAngleSub.Items.Add(CreateRadioItem(
                $"{targetAng:0}°",
                "TfTargetAngNc",
                Math.Abs(vm.ToolfaceTargetDeg - targetAng) < 0.5,
                () => vm.SetToolfaceTargetDeg(targetAng, enableTarget: true)));
        }
        targetMenu.Items.Add(targetAngleSub);

        var tolSub = new MenuItem { Header = "Допуск сектора" };
        double[] tolerances = [5.0, 10.0, 15.0, 30.0];
        foreach (double tol in tolerances)
        {
            double targetTol = tol;
            tolSub.Items.Add(CreateRadioItem(
                $"±{targetTol:0}°",
                "TfTargetTolNc",
                Math.Abs(vm.ToolfaceToleranceDeg - targetTol) < 0.1,
                () => vm.SetToolfaceToleranceDeg(targetTol)));
        }
        targetMenu.Items.Add(tolSub);
        list.Add(targetMenu);

        // 6. Отображение, фильтрация, пауза, очистка
        list.Add(new Separator { Tag = PanelMenuTag });

        list.Add(CreateCheckItem(
            "Сетка и перекрестие",
            vm.ToolfaceShowCrosshairs,
            v => vm.ToolfaceShowCrosshairs = v,
            PanelMenuTag));

        list.Add(CreateCheckItem(
            "Нижняя панель метрик",
            vm.ToolfaceShowMetrics,
            v => vm.ToolfaceShowMetrics = v,
            PanelMenuTag));

        list.Add(CreateCheckItem(
            "Игнорировать отсчёты ниже порога ДСП",
            vm.ToolfaceIgnoreLowRel,
            v => vm.ToolfaceIgnoreLowRel = v,
            PanelMenuTag));

        list.Add(CreateCheckItem(
            "Пауза (стоп-кадр)",
            vm.ToolfaceIsFrozen,
            v => vm.ToolfaceIsFrozen = v,
            PanelMenuTag));

        var clearItem = new MenuItem { Header = "Очистить историю точек", Tag = PanelMenuTag };
        clearItem.Click += (_, _) => vm.ClearToolfaceHistoryCommand.Execute(null);
        list.Add(clearItem);

        return list;
    }

    private static MenuItem CreateRadioItem(string header, string groupName, bool isChecked, Action onSelect)
    {
        var item = new MenuItem
        {
            Header = header,
            ToggleType = MenuItemToggleType.Radio,
            GroupName = groupName,
            IsChecked = isChecked
        };
        item.Click += (_, _) => onSelect();
        return item;
    }

    private static MenuItem CreateCheckItem(string header, bool isChecked, Action<bool> onToggle, string? tag = null)
    {
        var item = new MenuItem
        {
            Header = header,
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = isChecked,
            Tag = tag
        };
        item.Click += (_, _) => onToggle(item.IsChecked);
        return item;
    }
}
