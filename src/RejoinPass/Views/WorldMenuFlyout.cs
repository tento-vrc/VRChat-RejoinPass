using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using RejoinPass.Localization;

namespace RejoinPass.Views;

/// <summary>The "…" menu of a world row. Items are created when it opens.</summary>
public sealed partial class WorldMenuFlyout : MenuFlyout
{
    public WorldMenuFlyout()
    {
        Placement = FlyoutPlacementMode.BottomEdgeAlignedRight;
        Opening += (_, _) => Build();
    }

    /// <summary>The row the menu belongs to (set from the item template).</summary>
    public WorldItem? World { get; set; }

    private void Build()
    {
        Items.Clear();
        if (World is not { } world) return;

        Items.Add(Item("World_OpenInstancePage", "", () => WorldActions.OpenInstancePage(world.Visit)));
        Items.Add(new MenuFlyoutSeparator());
        Items.Add(Item("World_Exclude", "", () => WorldActions.Exclude(world.Visit)));
        Items.Add(Item("World_RemoveFromHistory", "", () => WorldActions.Remove(world.Visit)));
    }

    private static MenuFlyoutItem Item(string key, string glyph, Action action)
    {
        var item = new MenuFlyoutItem { Text = L.Get(key), Icon = new FontIcon { Glyph = glyph } };
        item.Click += (_, _) => action();
        return item;
    }
}
