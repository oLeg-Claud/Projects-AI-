using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using ProvodkaNG.Desktop.Services;
using ProvodkaNG.Desktop.ViewModels;

namespace ProvodkaNG.Desktop.Docking;

/// <summary>
/// Dynamically injects Oscilloscope settings into the Non-Client (NC) chrome menu
/// (<see cref="ToolChromeControl.ToolFlyout"/>) and tab context menu
/// (<see cref="ToolTabStripItem.TabContextMenu"/>) whenever the user right-clicks
/// or opens the header menu of the Oscilloscope tool window (both docked and floating).
/// Works identically across Fluent, Simple, and Browser Dock themes.
/// </summary>
public static class OscilloscopeContextMenuHelper
{
    private const string OscMenuTag = "ProvodkaNG.OscilloscopeSettingsItem";

    public static void AttachToWindow(Window window, MainWindowViewModel vm)
    {
        window.AddHandler(
            Control.ContextRequestedEvent,
            (_, e) => HandleTargetElement(e.Source, vm),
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

    private static void HandleTargetElement(object? source, MainWindowViewModel vm)
    {
        if (source is not Visual visual)
            return;

        ToolTabStripItem? tabItem = FindAncestor<ToolTabStripItem>(visual);
        if (tabItem is not null && tabItem.TabContextMenu is ContextMenu tabMenu)
        {
            bool isOscTab = tabItem.DataContext is OscilloscopeDocument;
            SyncMenuItems(tabMenu.Items, vm, isOscTab);
            return;
        }

        ToolChromeControl? chrome = FindAncestor<ToolChromeControl>(visual);
        if (chrome is not null && chrome.ToolFlyout is MenuFlyout flyout)
        {
            bool isOscChrome = chrome.DataContext is IToolDock toolDock &&
                               toolDock.ActiveDockable is OscilloscopeDocument;
            SyncMenuItems(flyout.Items, vm, isOscChrome);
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

    private static void SyncMenuItems(ItemCollection items, MainWindowViewModel vm, bool includeOscilloscopeSettings)
    {
        // Always strip previously injected tagged items first (ToolChromeControlContextMenu is a shared resource).
        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (items[i] is Control ctrl && Equals(ctrl.Tag, OscMenuTag))
            {
                items.RemoveAt(i);
            }
        }

        if (!includeOscilloscopeSettings)
            return;

        foreach (Control item in BuildOscilloscopeMenuItems(vm))
        {
            items.Add(item);
        }
    }

    private static IReadOnlyList<Control> BuildOscilloscopeMenuItems(MainWindowViewModel vm)
    {
        var list = new List<Control>
        {
            new Separator { Tag = OscMenuTag }
        };

        // 1. Режим развёртки
        var sweepMenu = new MenuItem { Header = "Режим развёртки", Tag = OscMenuTag };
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
        var unitsMenu = new MenuItem { Header = "Единицы измерения", Tag = OscMenuTag };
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
            $"Приводить ко входу УСО (÷ PGA×{OscilloscopeVoltageFormatter.GetPgaGainFactor(vm.EffectiveGainIndex)})",
            vm.OscDivideByPga,
            v => vm.OscDivideByPga = v));
        list.Add(unitsMenu);

        // 3. Связь по входу (AC / DC)
        var couplingMenu = new MenuItem { Header = "Связь по входу (AC / DC)", Tag = OscMenuTag };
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

        // 4. Каналы (RAW / КИХ)
        var tracesMenu = new MenuItem { Header = "Каналы (RAW / КИХ)", Tag = OscMenuTag };
        tracesMenu.Items.Add(CreateCheckItem(
            "Показывать RAW (входной сигнал)",
            vm.OscShowRaw,
            v => vm.OscShowRaw = v));
        tracesMenu.Items.Add(CreateCheckItem(
            "Показывать КИХ (после фильтра)",
            vm.OscShowFiltered,
            v => vm.OscShowFiltered = v));
        list.Add(tracesMenu);

        // 5. Масштаб по вертикали
        var scaleMenu = new MenuItem { Header = "Масштаб по вертикали", Tag = OscMenuTag };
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
        var windowMenu = new MenuItem { Header = "Длина окна", Tag = OscMenuTag };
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
            OscMenuTag));

        list.Add(CreateCheckItem(
            "Пауза (стоп-кадр)",
            vm.OscIsFrozen,
            v => vm.OscIsFrozen = v,
            OscMenuTag));

        var clearItem = new MenuItem { Header = "Очистить осциллограмму", Tag = OscMenuTag };
        clearItem.Click += (_, _) => vm.ClearOscilloscopeCommand.Execute(null);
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
