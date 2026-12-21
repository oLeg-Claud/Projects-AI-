using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using ProvodkaNG.Desktop.ViewModels;

namespace ProvodkaNG.Desktop.Views;

public sealed partial class TelemetryMenu : ContextMenu
{
    protected override Type StyleKeyOverride => typeof(ContextMenu);

    public TelemetryMenu() => AvaloniaXamlLoader.Load(this);

    // Dock chrome keeps its own menu; share the entries without sharing a popup or its parenting.
    public static IReadOnlyList<Control> CreateItems(MainWindowViewModel viewModel)
    {
        var menu = new TelemetryMenu();
        Control[] items = menu.Items.OfType<Control>().ToArray();
        menu.Items.Clear();
        foreach (Control item in items)
            item.DataContext = viewModel;
        return items;
    }
}
