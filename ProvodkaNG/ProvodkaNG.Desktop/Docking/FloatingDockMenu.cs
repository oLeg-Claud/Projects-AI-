using System.Runtime.CompilerServices;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Dock.Model.Core;

namespace ProvodkaNG.Desktop.Docking;

/// <summary>Adapts only the current Dock popup; the theme may share it across windows.</summary>
internal static class FloatingDockMenu
{
    private static readonly ConditionalWeakTable<object, PopupState> States = new();

    internal static void Prepare(ContextMenu menu, IDockable? panel)
    {
        var state = States.GetValue(menu, _ =>
        {
            var created = new PopupState(menu.Items);
            menu.Closed += (_, _) => created.Reset();
            return created;
        });
        state.Prepare(panel);
    }

    internal static void Prepare(MenuFlyout menu, IDockable? panel)
    {
        var state = States.GetValue(menu, _ =>
        {
            var created = new PopupState(menu.Items);
            menu.Closed += (_, _) => created.Reset();
            return created;
        });
        state.Prepare(panel);
    }

    private static bool IsFloatOrPinBinding(MenuItem item)
    {
        // Pinned Dock/Avalonia themes declare these as method bindings. Avalonia's
        // expression concrete type is internal, but its public Description exposes
        // the path. Match command identity, not translated text or item index.
        var binding = BindingOperations.GetBindingExpressionBase(item, MenuItem.CommandProperty);
        var path = binding?.GetType().GetProperty("Description")?.GetValue(binding) as string;
        return path is "Owner.Factory.FloatDockable()" or "Owner.Factory.FloatAllDockables()"
            or "Owner.Factory.PinDockable()";
    }

    private sealed class PopupState(ItemCollection items)
    {
        private readonly List<IDisposable> _visibilityOverrides = [];
        private MenuItem? _dock;

        public void Reset()
        {
            if (_dock is not null)
            {
                items.Remove(_dock);
                _dock = null;
            }
            foreach (var visibility in _visibilityOverrides)
                visibility.Dispose();
            _visibilityOverrides.Clear();
        }

        public void Prepare(IDockable? panel)
        {
            Reset();
            if (panel is null || (panel.Factory ?? panel.Owner?.Factory) is not ProvodkaDockFactory factory
                || !factory.IsFloatingInWindow(panel))
                return;

            foreach (var item in items.OfType<MenuItem>().Where(IsFloatOrPinBinding))
            {
                // Override the current popup visibility without replacing its live
                // IsVisible binding (including policies used when the panel is docked).
                if (item.SetValue(MenuItem.IsVisibleProperty, false, BindingPriority.Animation) is { } visibility)
                    _visibilityOverrides.Add(visibility);
            }

            _dock = new MenuItem { Header = "Dock" };
            AutomationProperties.SetAutomationId(_dock, "ProvodkaNG.DockFloatingPanel");
            _dock.Click += (_, _) => factory.DockFloatingDockable(panel);
            items.Insert(0, _dock);
        }
    }
}
