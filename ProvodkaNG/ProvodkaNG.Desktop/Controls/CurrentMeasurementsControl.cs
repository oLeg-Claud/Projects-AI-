using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ProvodkaNG.Desktop.Services;
using ProvodkaNG.Desktop.ViewModels;

namespace ProvodkaNG.Desktop.Controls;

/// <summary>A bounded, virtualized read-only live table. No project/archive/gateway side effects.</summary>
public sealed class CurrentMeasurementsControl : UserControl
{
    public static readonly StyledProperty<MainWindowViewModel?> MainProperty =
        AvaloniaProperty.Register<CurrentMeasurementsControl, MainWindowViewModel?>(nameof(Main));
    public MainWindowViewModel? Main { get => GetValue(MainProperty); set => SetValue(MainProperty, value); }

    private MainWindowViewModel? _subscribed;
    private bool _rebuildPending;
    private readonly Grid _layout = new() { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 4, Margin = new Thickness(6) };
    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
    };

    public CurrentMeasurementsControl()
    {
        var hint = new TextBlock
        {
            Text = $"Последние {MainWindowViewModel.CurrentMeasurementLimit} принятых кадров · ПКМ: колонки и порядок · — нет достоверных данных · (посл.) последнее значение",
            FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(3)
        };
        hint.Classes.Add("text-secondary");
        _layout.Children.Add(hint);
        Grid.SetRow(_scroll,1); _layout.Children.Add(_scroll);
        Background = Brushes.Transparent;
        Content = _layout;
        AttachedToVisualTree += (_,_) => Attach();
        DetachedFromVisualTree += (_,_) => Unsubscribe();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MainProperty && this.IsAttachedToVisualTree()) Attach();
    }

    private void Attach()
    {
        if (!ReferenceEquals(_subscribed, Main))
        {
            Unsubscribe();
            _subscribed = Main;
            if (_subscribed is not null) _subscribed.PropertyChanged += ModelChanged;
            // Keep the popup owner stable when columns change. A click may rebuild
            // the table, but never replaces the ContextMenu or the scroll host.
            ContextMenu = Main is { } vm ? CreateMenu(vm, null) : null;
            if (ContextMenu is { } menu)
                menu.Closed += (_, _) => Dispatcher.UIThread.Post(ApplyPendingRebuild, DispatcherPriority.Background);
        }
        Rebuild();
    }

    private void Unsubscribe()
    {
        if (_subscribed is not null) _subscribed.PropertyChanged -= ModelChanged;
        _subscribed = null;
        _rebuildPending = false;
        ContextMenu = null;
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainWindowViewModel.CurrentMeasurementColumnIds)) return;
        // A popup can have focus in a nested menu. Do not remove any visual
        // elements while it processes checkbox clicks; apply the selection on close.
        _rebuildPending = true;
        ApplyPendingRebuild();
    }

    private void ApplyPendingRebuild()
    {
        if (!_rebuildPending || !this.IsAttachedToVisualTree() || ContextMenu?.IsOpen == true)
            return;
        _rebuildPending = false;
        Rebuild();
    }

    private void Rebuild()
    {
        if (Main is not { } vm) { _scroll.Content = null; ContextMenu = null; return; }
        var cols = vm.CurrentMeasurementColumnIds.Select(CurrentMeasurementCatalog.Get).ToArray();
        double width = cols.Sum(c => c.Width);
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Width = width + 18 };
        body.Background = Brushes.Transparent;
        var header = MakeGrid(cols);
        for (int i=0;i<cols.Length;i++)
        {
            var c = cols[i];
            var text = CellText(c.Title, header:true);

            ToolTip.SetTip(text, $"{c.Title} · ПКМ — колонки, порядок");
            Grid.SetColumn(text,i); header.Children.Add(text);
        }
        body.Children.Add(header);

        var list = new ListBox
        {
            ItemsSource = vm.CurrentMeasurementRows,
            ItemTemplate = CreateRowTemplate(cols),
            Padding = new Thickness(0), BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight=0
        };
        // ListBox's default VirtualizingStackPanel remains in charge of the vertical
        // viewport. The outer scroll viewer handles horizontal scrolling only.
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        var itemStyle = new Style(x => x.OfType<ListBoxItem>());
        itemStyle.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(0)));
        itemStyle.Setters.Add(new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        list.Styles.Add(itemStyle);
        Grid.SetRow(list,1); body.Children.Add(list);
        _scroll.Content = body;

    }

    private static Grid MakeGrid(CurrentMeasurementColumn[] cols)
    {
        var g = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var c in cols) g.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(c.Width)));
        return g;
    }

    // VirtualizingStackPanel clears the container's content before reusing it.
    // The template can still be active while the content is null.
    internal static FuncDataTemplate<CurrentMeasurementRow> CreateRowTemplate(CurrentMeasurementColumn[] cols) =>
        new((row, _) => row is null ? null : MakeRow(row, cols), supportsRecycling: false);

    private static Control MakeRow(CurrentMeasurementRow row, CurrentMeasurementColumn[] cols)
    {
        var g = MakeGrid(cols);
        for (int i=0;i<cols.Length;i++)
        {
            string value = row[cols[i].Id];
            var text = CellText(value, header:false);
            ToolTip.SetTip(text, row.Tooltip(cols[i].Id));
            Grid.SetColumn(text,i); g.Children.Add(text);
        }
        return g;
    }

    private static TextBlock CellText(string value, bool header)
    {
        var text = new TextBlock
        {
            Text = value, FontSize = header ? 11 : 12, Margin = new Thickness(5, 3),
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Consolas, monospace"),
            FontWeight = header ? FontWeight.SemiBold : FontWeight.Normal
        };
        if (header) text.Classes.Add("kpi-label");
        return text;
    }

    private static ContextMenu CreateMenu(MainWindowViewModel vm, string? selectedColumn)
    {
        var menu = new ContextMenu();
        PopulateMenu(menu, vm, selectedColumn);
        menu.Opened += (_, _) => PopulateMenu(menu, vm, selectedColumn);
        return menu;
    }

    // Same menu is generated for docked/floating client areas and column headers.
    internal static void PopulateMenu(ContextMenu menu, MainWindowViewModel vm, string? selectedColumn)
    {
        menu.Items.Clear();
        var choose = new MenuItem { Header = "Отображаемые колонки" };
        var order = new MenuItem { Header = "Порядок видимых колонок" };
        foreach (var group in CurrentMeasurementCatalog.Columns.GroupBy(c => c.Group))
        {
            var category = new MenuItem { Header = group.Key };
            foreach (var col in group)
            {
                var item = new MenuItem
                {
                    Header = col.Title, Tag = col.Id, ToggleType = MenuItemToggleType.CheckBox,
                    IsChecked = vm.CurrentMeasurementColumnIds.Contains(col.Id), StaysOpenOnClick = true
                };
                item.Click += (_,_) =>
                {
                    vm.SetCurrentMeasurementColumnVisible(col.Id, item.IsChecked);
                    item.IsChecked = vm.CurrentMeasurementColumnIds.Contains(col.Id);
                    PopulateOrder(order, vm);
                };
                category.Items.Add(item);
            }
            choose.Items.Add(category);
        }
        menu.Items.Add(choose);

        PopulateOrder(order, vm);
        var current = vm.CurrentMeasurementColumnIds;
        menu.Items.Add(order);
        if (selectedColumn is not null && Array.IndexOf(current.ToArray(), selectedColumn) is int index && index >= 0)
        {
            menu.Items.Add(new Separator());
            AddMoveCommands(menu.Items, vm, selectedColumn, index, current.Count,
                CurrentMeasurementCatalog.Get(selectedColumn).Title + ": ");
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "Колонки по умолчанию для пресета", Command = vm.ResetCurrentMeasurementColumnsCommand });
        menu.Items.Add(new MenuItem { Header = "Очистить текущие замеры (только эту таблицу)", Command = vm.ClearCurrentMeasurementsCommand });
    }

    private static void PopulateOrder(MenuItem order, MainWindowViewModel vm)
    {
        order.Items.Clear();
        var current = vm.CurrentMeasurementColumnIds;
        for (int i=0;i<current.Count;i++)
        {
            string id = current[i];
            var item = new MenuItem { Header = $"{i+1}. {CurrentMeasurementCatalog.Get(id).Title}", Tag=id };
            AddMoveCommands(item.Items, vm, id, i, current.Count);
            order.Items.Add(item);
        }
    }

    private static void AddMoveCommands(ItemCollection items, MainWindowViewModel vm, string id, int index, int count,
        string prefix = "")
    {
        var left = new MenuItem { Header = prefix + "Левее", IsEnabled = index > 0 };
        left.Click += (_,_) => vm.MoveCurrentMeasurementColumn(id,-1);
        var right = new MenuItem { Header = prefix + "Правее", IsEnabled = index < count-1 };
        right.Click += (_,_) => vm.MoveCurrentMeasurementColumn(id,1);
        items.Add(left); items.Add(right);
    }
}
