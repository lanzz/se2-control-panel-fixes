using System.Collections;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using Keen.Game2.Client.UI.TerminalScreen;
using Keen.Game2.Client.UI.TerminalScreen.Inventory;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2ControlPanelFixes.Game;

/// <summary>
/// Keeps the containers of the terminal's Inventory tab in place while items are moved.
///
/// The game sorts them by (block the terminal was opened from, character, its grid, connected, not
/// empty, name) and sorts again at every change of any item list, reading those values afresh. So a
/// container that empties - even for a moment, while the server replaces its stacks - drops to the
/// end, and one that shares its name with others doesn't come back to where it was, as nothing
/// decides between equal names.
///
/// Here each container's sort key is taken once and kept, so sorting again changes nothing. Keys are
/// taken afresh when a grid is chosen in the list's dropdown and when the player switches to the tab. A
/// rebuilt list (a block was added or removed) has new view models, so new keys. The game's key is
/// kept, with the block's place in its grid added to decide between equal names (a list shows one grid
/// at a time). The game's EntityId won't do: a new random one is made every time the terminal is opened.
///
/// A block's inventories (a smelter's input and output) are inside one container, so they stay together.
/// </summary>
internal static class InventoryOrder
{
    private static FieldInfo? _containers;
    private static PropertyInfo? _items;
    private static MethodBase? _applyPrimaryFilter;

    private sealed class Key : IComparable
    {
        public required IComparable Game;
        public BoundingBoxI? Cells;

        public int CompareTo(object? obj)
        {
            if (obj is not Key other)
                return obj == null ? 1 : Game.CompareTo(obj);
            int order = Game.CompareTo(other.Game);
            if (order != 0 || Cells is not { } a || other.Cells is not { } b)
                return order;
            order = Compare(a.Min, b.Min);
            return order != 0 ? order : Compare(a.Max, b.Max);
        }

        private static int Compare(Vector3I a, Vector3I b) => (a.X, a.Y, a.Z).CompareTo((b.X, b.Y, b.Z));
    }

    private static readonly ConditionalWeakTable<InventoryContainerViewModel, Key> Keys = new();

    public static void Declare(Feature f)
    {
        f.Postfix(typeof(GridInventoryViewModel), "InventoriesSortMethod", typeof(InventoryOrder), nameof(SortKeyPostfix));
        f.Prefix(typeof(InventoryListViewModel), "OnPropertyChanged", typeof(InventoryOrder), nameof(ListPropertyChangedPrefix),
            new[] { typeof(object), typeof(PropertyChangedEventArgs) });
        f.Postfix(typeof(TerminalScreenViewModel), "OnSelfPropertyChanged", typeof(InventoryOrder), nameof(TabChangedPostfix));
        _containers = f.NeedField(typeof(InventoryListViewModel), "_inventoryContainers");
        _items = f.NeedProperty(_containers?.FieldType, "Items");
        _applyPrimaryFilter = f.NeedMethod(typeof(InventoryListViewModel), "OnSelectedPrimaryFilterChanged");
    }

    /// <summary>The key a container is sorted by: the first one taken, until it is forgotten.</summary>
    private static void SortKeyPostfix(InventoryContainerViewModel x, ref IComparable __result)
    {
        if (!Keys.TryGetValue(x, out var key))
        {
            // The game's (not the opened block, not a character, not on its grid, not connected, empty,
            // name). It reads "connected" and "empty" through the search box and the show-empty toggle;
            // a key that is kept has to have the real values.
            var game = __result;
            if (game is ValueTuple<bool, bool, bool, bool, bool, string> g)
            {
                g.Item4 = !x.Model.Inventories.Any(i => i.IsConnected);
                g.Item5 = x.Model.Inventories.All(i => i.Items.Count == 0);
                game = g;
            }
            key = new Key { Game = game, Cells = x.Entity.TryGet<CubeBlockComponent>()?.AABB };
            Keys.AddOrUpdate(x, key);
        }
        __result = key;
    }

    /// <summary>Another grid was chosen: the game filters and sorts the list right after this.</summary>
    private static void ListPropertyChangedPrefix(InventoryListViewModel __instance, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(InventoryListViewModel.SelectedPrimaryFilter) && __instance.SelectedPrimaryFilter != null)
            Forget(__instance);
    }

    /// <summary>The player switched to the Inventory tab. The game keeps an opened tab's view model and
    /// view until the terminal closes, so nothing on them says so. On the first visit the view model may
    /// not exist yet; it then starts with new keys anyway.</summary>
    private static void TabChangedPostfix(TerminalScreenViewModel __instance, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TerminalScreenViewModel.SelectedSubScreen)
            || __instance.SelectedSubScreen?.CachedContent is not GridInventoryViewModel vm)
            return;
        foreach (var list in new[] { vm.LeftInventory, vm.RightInventory })
        {
            if (list?.SelectedPrimaryFilter == null)
                continue;
            Forget(list);
            _applyPrimaryFilter!.Invoke(list, null);
        }
    }

    private static void Forget(InventoryListViewModel list)
    {
        foreach (InventoryContainerViewModel container in (IEnumerable)_items!.GetValue(_containers!.GetValue(list))!)
            Keys.Remove(container);
    }
}
