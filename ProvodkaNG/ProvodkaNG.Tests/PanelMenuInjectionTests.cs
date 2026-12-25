using System.Collections;
using ProvodkaNG.Desktop.Docking;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed class PanelMenuInjectionTests
{
    private sealed class Item(string label, bool isTransient = false)
    {
        public string Label { get; } = label;
        public bool IsTransient { get; set; } = isTransient;
    }

    [Fact]
    public void ReplacingPanelItems_MarksEveryItemAndPreservesNativeItemsOnReopenAndSwitch()
    {
        var native = new Item("Dock");
        IList items = new ArrayList { native };
        for (int i = 0; i < 20; i++)
        {
            // The read-only caption is deliberately initially untagged, as in the actual bug.
            Item[] generated = [new("settings", true), new("run-offset")];
            OscilloscopeContextMenuHelper.ReplaceInjectedItems(items, generated,
                item => item is Item { IsTransient: true }, item => item.IsTransient = true);
            Assert.Equal(3, items.Count);
            Assert.Same(native, items[0]);
            Assert.All(items.Cast<Item>().Skip(1), item => Assert.True(item.IsTransient));
            Assert.Single(items.Cast<Item>(), item => item.Label == "run-offset");
        }
        OscilloscopeContextMenuHelper.ReplaceInjectedItems<Item>(items, null,
            item => item is Item { IsTransient: true }, item => item.IsTransient = true);
        Assert.Same(native, Assert.Single(items.Cast<Item>()));
    }
}