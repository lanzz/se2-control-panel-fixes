using System.Collections;
using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Keen.Game2.Client.UI.TerminalScreen;
using Keen.Game2.Client.UI.TerminalScreen.Character;
using Keen.Game2.Client.UI.TerminalScreen.Inventory;
using Keen.Game2.Simulation.GameSystems.ProjectileSystems;
using Keen.Game2.Simulation.StreamedUI.Terminal.Inventories;
using Keen.Game2.Simulation.WorldObjects.BlockSchematics;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.Characters.Consumables;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Production.ItemConverters;
using Keen.Game2.Simulation.WorldObjects.Datapads;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.Game2.Simulation.WorldObjects.Items.ResourceContainers;
using Keen.Game2.Simulation.WorldObjects.Tools;
using Keen.Game2.Simulation.WorldObjects.Tools.Voxels;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer.SecureIds;
using SE2Core;

namespace SE2ControlPanelFixes.Game;

/// <summary>
/// A sort button in the heading of every inventory (terminal: Inventory tab and the character's own
/// inventory). Sorts that one inventory by category, then by name, and merges stacks of the same item.
///
/// Categories come from the game's own data, read on every click: the items of the tools and weapons
/// a character can hold (the paint gun has no item), ammo, consumables, what voxel materials yield to
/// a drill, the recipes of the backpack and of each production block, then items that store power (power
/// cell and module). After those come the items without a category (none in the current game, kept for
/// items the game may add), then block schematics, and datapads last. An item belongs to the first
/// category that has it (the backpack's components can also be made in the smelter).
///
/// Items are moved with the request the game sends when a player drags a stack to another slot of the
/// same inventory, so the server does the moving and doesn't need this plugin. One move at a time: every
/// change makes the server replace the item models after it, and a request naming a replaced model is
/// dropped. So each move is planned from the list as it is now, sent, and followed by the next one when
/// the list shows the result. Changes by others in between are simply part of the next plan.
///
/// That takes a visible time, so meanwhile the screen already shows the sorted order: both item grids
/// read their items through the getter function of their Items property, which is wrapped to sort the
/// result for an inventory that is being sorted. (A patch on the methods behind it never runs: they are
/// inlined in the game's precompiled code.) Only what is drawn changes. The game's lists keep the server's order, which they must:
/// the server sends changes by position, and drops look up the slot of the item they land on.
///
/// The first version wrote the new order straight into the server's data: instant, but only possible
/// where the server runs in this process. It is kept, commented out, at the end of the class.
/// </summary>
internal static class InventorySort
{
    private const string ButtonName = "CPF_SortInventoryButton";

    /// <summary>The production blocks' item converters, in category order. Only the blocks are
    /// identified here; what they make is read from their recipes.</summary>
    private static readonly (string Name, Guid Converter)[] Producers =
    {
        ("smelter", new Guid("f15e0139-a120-4f16-a313-fb892e2ec603")),
        ("assembler", new Guid("eb3aad9b-6567-4743-b28f-ac3856541aa2")),
        ("refinery", new Guid("6d1752d7-5e4f-48e5-a80e-2a5f8b1c2161")),
        ("fabricator", new Guid("88db561d-82fd-4cc1-baa6-63415984e387")),
    };

    private static Feature _feature = null!;
    private static FieldInfo? _characterInventoryBorder;
    private const string GetterField = "<Getter>k__BackingField";
    private static FieldInfo? _gridItemsGetter, _characterItemsGetter;
    private static bool _gettersWrapped;
    private static MethodBase? _refreshGrid, _refreshCharacterInventory;
    private static IImage? _icon;   // created lazily on the UI thread, kept for the session
    private static bool _loggedButton, _loggedCategories, _loggedDisplay;

    public static void Declare(Feature f)
    {
        _feature = f;
        f.Postfix(typeof(InventoryGrid), "OnApplyTemplate", typeof(InventorySort), nameof(InventoryGridTemplatePostfix));
        f.Postfix(typeof(CharacterScreen), "OnLoaded", typeof(InventorySort), nameof(CharacterScreenLoadedPostfix));
        _gridItemsGetter = f.NeedField(typeof(DirectProperty<InventoryGrid, IEnumerable>), GetterField);
        _characterItemsGetter = f.NeedField(typeof(DirectProperty<CharacterInventory, IEnumerable>), GetterField);
        _refreshGrid = f.NeedMethod(typeof(InventoryGrid), "InventoryItemsChanged");
        _refreshCharacterInventory = f.NeedMethod(typeof(CharacterInventory), "InventoryItemsChanged");
        _characterInventoryBorder = f.NeedField(typeof(CharacterScreen), "PART_InventoryBorder");
    }

    // ------------------------------------------------------------------ button (UI thread)

    private static void InventoryGridTemplatePostfix(InventoryGrid __instance) => AddButton(__instance);

    private static void CharacterScreenLoadedPostfix(CharacterScreen __instance)
        => AddButton(_characterInventoryBorder?.GetValue(__instance) as Control);

    /// <summary>Adds the button to the heading next to an inventory's item grid: the row of
    /// [mass text, capacity bar, icon], found by its capacity bar.</summary>
    private static void AddButton(Control? itemGrid)
    {
        if (itemGrid?.Parent is not Panel parent || FindHeading(parent) is not { } heading)
            return;
        foreach (var child in heading.Children)
            if (child.Name == ButtonName)
                return;

        var button = new Button
        {
            Name = ButtonName,
            Width = 25,      // as the inventory icon next to it
            Height = 25,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(3.75),   // the bevel; the game's 5 looks too big on a button this small
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            // Must fit between the bevelled corners: 25 - 2 x (3.75 bevel + 1 border) = 15.5.
            Content = new Image { Width = 13, Height = 13, Stretch = Stretch.Uniform, Source = _icon ??= ExpandCollapseButtons.LoadIcon("sort.png") },
        };
        button.Classes.Add("FixedSize");   // the default button template is at least 40 high: its top and bottom would be cut off
        ToolTip.SetTip(button, "Sort by type and name");
        button.Click += OnClick;
        heading.Children.Add(button);
        if (!_loggedButton)
        {
            _loggedButton = true;
            Log.Write("Inventory sort: button added to an inventory heading.");
        }
    }

    private static StackPanel? FindHeading(Panel panel)
    {
        foreach (var child in panel.Children)
        {
            if (child is StackPanel row && row.Children.Any(c => c is ProgressBar))
                return row;
            if (child is Panel inner && FindHeading(inner) is { } found)
                return found;
        }
        return null;
    }

    private static void OnClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button button)
            _feature.Run(() => Start(button));
    }

    private static void Start(Button button)
    {
        // Looked up now, not when the button was made: rows can be reused for other inventories.
        var inventory = button.DataContext as InventoryViewModel ?? (button.DataContext as CharacterScreenViewModel)?.CharacterInventory;
        var screen = button.FindAncestorOfType<TerminalScreen>();
        if (inventory == null || screen?.DataContext is not TerminalScreenViewModel terminal)
        {
            Log.Write("Inventory sort: the button isn't connected to an inventory.");
            return;
        }
        // The game doesn't allow dragging items on the Trade screen either.
        if (terminal.IsSelected(TerminalCategoryId.From(TerminalScreenMode.Trade)))
            return;
        if (Running.Values.Any(r => r.Sorts(inventory.Model)))
            return;
        WrapItemGetters();
        var run = new Run(inventory, screen, terminal);
        Running.Add(inventory, run);
        run.Start();
    }

    // ------------------------------------------------------------------ sorting (UI thread)

    /// <summary>Inventories being sorted; another click on one of them does nothing.</summary>
    private static readonly Dictionary<InventoryViewModel, Run> Running = new(ReferenceEqualityComparer.Instance);

    /// <summary>Wraps the getters of both grids' Items properties, once. On the UI thread, with a grid on
    /// screen, so the properties are already registered.</summary>
    private static void WrapItemGetters()
    {
        if (_gettersWrapped)
            return;
        _gettersWrapped = true;
        Wrap(InventoryGrid.ItemsProperty, _gridItemsGetter);
        Wrap(CharacterInventory.ItemsProperty, _characterItemsGetter);

        static void Wrap<T>(DirectProperty<T, IEnumerable> property, FieldInfo? field) where T : Control
        {
            var original = property.Getter;
            field?.SetValue(property, new Func<T, IEnumerable>(grid => Shown(grid, original(grid))));
        }
    }

    /// <summary>What an item grid shows: its items, then null for every empty slot.</summary>
    private static IEnumerable Shown(Control grid, IEnumerable items)
    {
        if (Running.Count == 0 || grid.DataContext is not InventoryViewModel inventory || !Running.TryGetValue(inventory, out var run))
            return items;
        if (!_loggedDisplay)
        {
            _loggedDisplay = true;
            Log.Write("Inventory sort: the sorted order is shown while the items are being moved.");
        }
        return run.Sorted(items);
    }

    /// <summary>The sorting of one inventory, from the click until the last move has arrived.</summary>
    private sealed class Run(InventoryViewModel inventory, TerminalScreen screen, TerminalScreenViewModel terminal)
    {
        private readonly InventoryModel model = inventory.Model;   // the view model drops it when the screen closes
        private const int MaxFailures = 3;
        private static readonly TimeSpan NoAnswer = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan NoEffect = TimeSpan.FromSeconds(0.5);

        private Dictionary<ItemDefinition, int>? _categories;
        private int _others;
        private readonly int _stacksBefore = inventory.Model.Items.Count;
        private readonly Stopwatch _total = Stopwatch.StartNew();
        private readonly Stopwatch _sinceSent = new(), _sinceAnswer = new();
        private List<ItemStack>? _expected;   // the list once the move that was sent has arrived
        private int _moves, _failures;
        private bool _dragging, _ended;
        private DispatcherTimer? _timer;

        public void Start()
        {
            terminal.OnStartDragItem += DragStarted;
            terminal.OnStopDragItem += DragStopped;
            if (!Step())
                return;
            RefreshScreen();
            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(5), DispatcherPriority.Normal, (_, _) => Step());
            _timer.Start();
        }

        /// <summary>False when the sorting has ended.</summary>
        private bool Step()
        {
            if (_feature.Run(Advance, false))
                return true;
            if (_ended)
                return false;
            _ended = true;
            _timer?.Stop();
            terminal.OnStartDragItem -= DragStarted;
            terminal.OnStopDragItem -= DragStopped;
            Running.Remove(inventory);
            // From here on the grid shows the real order. It has read the items after every change, so it
            // only needs to read them again if that order isn't the sorted one it shows now.
            if (_feature.Run(() => !InOrder(), true))
                RefreshScreen();
            return false;
        }

        public bool Sorts(InventoryModel other) => ReferenceEquals(model, other);

        private void DragStarted() => _dragging = true;

        private void DragStopped() => _dragging = false;

        /// <summary>The same items in sorted order, with the empty slots last. Stacks still to be merged are
        /// next to each other.</summary>
        public IEnumerable Sorted(IEnumerable shown)
        {
            var all = shown.Cast<object?>().ToList();
            return _feature.Run(() =>
            {
                var items = all.OfType<InventoryItemModel>().ToList();
                return SortedPositions(items.Select(i => i.Definition).ToList()).Select(i => (object?)items[i])
                    .Concat(all.Where(i => i is not InventoryItemModel)).ToList();
            }, all);
        }

        /// <summary>Whether the items the grid reads are in sorted order by themselves.</summary>
        private bool InOrder()
        {
            int[] positions = SortedPositions(inventory.InventoryItems.Select(i => i.Definition).ToList());
            return positions.SequenceEqual(Enumerable.Range(0, positions.Length));
        }

        private int[] SortedPositions(List<ItemDefinition> items)
        {
            _categories ??= Categories(out _others);
            return InventorySort.SortedPositions(items, _categories, _others);
        }

        /// <summary>Makes the grid that shows this inventory read its items again.</summary>
        private void RefreshScreen() => _feature.Run(() =>
        {
            if (screen.GetVisualRoot() == null)
                return;   // closed
            foreach (var control in screen.GetVisualDescendants().OfType<Control>().Where(c => ReferenceEquals(c.DataContext, inventory)).ToList())
            {
                var refresh = control is InventoryGrid ? _refreshGrid : control is CharacterInventory ? _refreshCharacterInventory : null;
                refresh?.Invoke(control, [null, null]);
            }
        });

        private bool Advance()
        {
            if (screen.GetVisualRoot() == null)
                return End("stopped, the screen was closed");

            var items = model.Items.Select(i => new ItemStack(i.Definition, i.Amount, i.MetaData as IItemMetaData)).ToList();
            if (_expected != null)
            {
                // Only which item is where: amounts may change meanwhile (production, conveyors).
                if (items.Select(i => i.Definition).SequenceEqual(_expected.Select(i => i.Definition)))
                    _failures = 0;
                else if (!GaveUpWaiting())
                    return true;
                else if (++_failures >= MaxFailures)
                    return End("stopped, the moves have no effect");
                _expected = null;
            }

            // A move replaces the item models behind it, and dropping a replaced one does nothing.
            if (_dragging)
                return true;
            if (NextMove(items, SortedPositions) is not var (from, to))
                return End("sorted");
            if (_moves > 3 * _stacksBefore + 20)
                return End("stopped, the inventory keeps changing");

            _expected = Moved(items, from, to);
            _moves++;
            _sinceSent.Restart();
            _sinceAnswer.Reset();
            Send(model.Items[from], items[from].Amount, to, _moves);
            return true;
        }

        private async void Send(InventoryItemModel item, FixedPoint amount, int slot, int move)
        {
            try
            {
                await terminal.InventoryInteraction.TransferItemAsync(model, item, amount, slot);
            }
            catch (Exception ex)
            {
                // Also when the screen is closed before the answer comes.
                Log.Write("Inventory sort: a move failed: " + Feature.Describe(ex));
            }
            if (move == _moves)
                _sinceAnswer.Start();
        }

        /// <summary>The server has answered but the list isn't as expected (someone else changed it, or
        /// the move was refused), or there is no answer at all.</summary>
        private bool GaveUpWaiting() => _sinceAnswer.Elapsed > NoEffect || _sinceSent.Elapsed > NoAnswer;

        private bool End(string how)
        {
            if (_moves > 0)
                Log.Write($"Inventory sort: \"{model.DisplayName}\" {how}: {_moves} moves in {_total.ElapsedMilliseconds} ms, {_stacksBefore} stacks -> {model.Items.Count}.");
            return false;
        }
    }

    /// <summary>The next stack to move and its new slot (counted without the moved stack), or null when
    /// the inventory is sorted. First merges stacks of the same item, then puts the rest in order with
    /// as few moves as possible: the longest run of stacks already in order stays where it is.</summary>
    private static (int From, int To)? NextMove(List<ItemStack> items, Func<List<ItemDefinition>, int[]> sortedPositions)
    {
        for (int from = 1; from < items.Count; from++)
            for (int to = 0; to < from; to++)
                if (CanMerge(items[to], items[from]))
                    return (from, to);

        int[] position = sortedPositions(items.Select(i => i.Definition).ToList());
        bool[] stays = LongestIncreasing(position);
        int next = Array.IndexOf(stays, false);   // everything that belongs before it stays
        if (next < 0)
            return null;
        int at = position[next];
        int before = next == 0 ? -1 : position[next - 1];
        return (at, at < before ? before : before + 1);
    }

    /// <summary>For every slot of the sorted list: where the item that belongs there is now. OrderBy is
    /// stable: equal items (two rifles) keep their order.</summary>
    private static int[] SortedPositions(List<ItemDefinition> items, Dictionary<ItemDefinition, int> categories, int others)
        => Enumerable.Range(0, items.Count)
            .OrderBy(i => categories.GetValueOrDefault(items[i], others))
            .ThenBy(i => items[i].DisplayName.EvaluateText(), StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(i => items[i].Guid)
            .ToArray();

    /// <summary>Marks the members of the longest increasing subsequence.</summary>
    private static bool[] LongestIncreasing(int[] values)
    {
        var length = new int[values.Length];
        var previous = new int[values.Length];
        int last = -1;
        for (int i = 0; i < values.Length; i++)
        {
            length[i] = 1;
            previous[i] = -1;
            for (int j = 0; j < i; j++)
                if (values[j] < values[i] && length[j] + 1 > length[i])
                    (length[i], previous[i]) = (length[j] + 1, j);
            if (last < 0 || length[i] > length[last])
                last = i;
        }
        var members = new bool[values.Length];
        for (; last >= 0; last = previous[last])
            members[last] = true;
        return members;
    }

    /// <summary>The list after a move, by the server's rules.</summary>
    private static List<ItemStack> Moved(List<ItemStack> items, int from, int to)
    {
        var result = new List<ItemStack>(items);
        var moved = result[from];
        result.RemoveAt(from);
        if (to < result.Count && CanMerge(result[to], moved))
        {
            var stack = result[to];
            stack.Amount += moved.Amount;
            result[to] = stack;
        }
        else
        {
            result.Insert(to, moved);
        }
        return result;
    }

    /// <summary>Whether the server adds <paramref name="moved"/> to <paramref name="target"/> when it is
    /// dropped there.</summary>
    private static bool CanMerge(in ItemStack target, in ItemStack moved)
        => moved.Definition.IsStackable && target.Definition == moved.Definition
            && (moved.MetaData == null || moved.MetaData.Equals(target.MetaData));

    // ------------------------------------------------------------------ categories

    /// <summary>Category number of every item that has one; everything else is <paramref name="others"/>.</summary>
    private static Dictionary<ItemDefinition, int> Categories(out int others)
    {
        var definitions = Singleton<DefinitionManager>.Instance;
        var categories = new Dictionary<ItemDefinition, int>();
        var summary = new List<string>();
        int category = 0;

        void Add(string name, IEnumerable<ItemDefinition?> items)
        {
            int count = 0;
            foreach (var item in items)
                if (item != null && categories.TryAdd(item, category))
                    count++;
            summary.Add($"{name} {count}");
            category++;
        }

        // The game's link between a tool in the toolbar and the item it needs.
        Add("tools", definitions.TryGetConfiguration<ToolsConfiguration>(out var tools) && tools != null ? tools.ItemPrefabs.Values : []);
        Add("ammo", definitions.TryGetConfiguration<AmmoDefinitionsConfiguration>(out var ammo) && ammo != null ? ammo.AmmoTypes.Keys : []);
        // Block schematics are consumables to the game too, but have their own category below.
        Add("consumables", definitions.GetDefinitionsOfTypeAndDescendants<ConsumableDefinition>().ToArray()
            .Where(c => c is not BlockSchematicItemDefinition));
        Add("drill", definitions.GetDefinitionsOfTypeAndDescendants<VoxelMaterialGameDefinition>().ToArray().Select(m => m.YieldType));
        Add("backpack", definitions.GetDefinitionsOfTypeAndDescendants<BackpackItemConverterDefinition>().ToArray()
            .SelectMany(b => b.RecipeDefinitions).SelectMany(Outputs));
        foreach (var (name, guid) in Producers)
        {
            var recipes = new List<ItemRecipeDefinition>();
            if (definitions.TryGetDefinition<ItemConverterDefinition>(guid, out var converter) && converter != null)
                foreach (var entry in converter.RecipeDefinitions)
                    foreach (var list in entry.Value)
                        recipes.AddRange(list.Recipes);
            Add(name, recipes.SelectMany(Outputs));
        }
        Add("power", definitions.TryGetConfiguration<ResourceContainerItemsConfiguration>(out var power) && power != null ? power.Containers.Keys : []);
        others = category++;   // items in no category sort here
        Add("schematics", definitions.GetDefinitionsOfTypeAndDescendants<BlockSchematicItemDefinition>().ToArray());
        Add("datapads", definitions.GetDefinitionsOfTypeAndDescendants<DatapadDefinition>().ToArray());
        if (!_loggedCategories)
        {
            _loggedCategories = true;
            Log.Write($"Inventory sort: items per category: {string.Join(", ", summary)}.");
        }
        return categories;
    }

    private static IEnumerable<ItemDefinition?> Outputs(ItemRecipeDefinition recipe)
    {
        foreach (var output in recipe.Outputs)
            yield return output.Item;
    }

    // ------------------------------------------------------------------ first version, not in use
    //
    // Writes the new order straight into the server's data, right after a server tick, in one go. Only
    // possible where the server runs in this process. To use it again: in Declare add
    //     f.Postfix(typeof(Scene), "Tick", typeof(InventorySort), nameof(SceneTickPostfix));
    //     _characterInventories = f.NeedField(typeof(CharacterScreenViewModel), "_inventory");
    // call Enqueue instead of Start in OnClick, and add the button only if Sessions.Server != null.
    // CanMerge here replaces the one above.
    //
    // private static FieldInfo? _characterInventories;
    //
    // /// <summary>One inventory: its block/character, and which of that entity's inventories it is.</summary>
    // private sealed record Request(EntityId EntityId, int Index, InventoryDefinition Definition, string Name);
    //
    // private static readonly ConcurrentQueue<Request> Requests = new();
    //
    // private static void Enqueue(Button button)
    // {
    //     // Looked up now, not when the button was made: rows can be reused for other inventories.
    //     InventoryModel? model = null;
    //     InventoryListModelStreamed?[] lists = [];
    //     if (button.DataContext is InventoryViewModel inventory)
    //     {
    //         model = inventory.Model;
    //         var interaction = (button.FindAncestorOfType<TerminalScreen>()?.DataContext as TerminalScreenViewModel)?.InventoryInteraction;
    //         lists = [interaction?.InteractorInventoryView, interaction?.InteractedInventoryView];
    //     }
    //     else if (button.DataContext is CharacterScreenViewModel character)
    //     {
    //         // The character screen has its own copy of the character's inventories.
    //         model = character.CharacterInventory?.Model;
    //         lists = [_characterInventories?.GetValue(character) as InventoryListModelStreamed];
    //     }
    //     if (model == null)
    //     {
    //         Log.Write("Inventory sort: the button isn't connected to an inventory.");
    //         return;
    //     }
    //     foreach (var list in lists)
    //     {
    //         if (list == null)
    //             continue;
    //         foreach (var container in list.InventoryContainers)
    //         {
    //             int index = container.Inventories.IndexOf(model);
    //             if (index < 0)
    //                 continue;
    //             Requests.Enqueue(new Request(container.EntityId, index, model.Definition, model.DisplayName));
    //             return;
    //         }
    //     }
    //     Log.Write($"Inventory sort: \"{model.DisplayName}\" is no longer on this screen.");
    // }
    //
    // private static void SceneTickPostfix(Scene __instance)
    // {
    //     if (Requests.IsEmpty)
    //         return;
    //     var server = Sessions.Server;
    //     if (server == null)
    //     {
    //         Requests.Clear();   // the world is gone
    //         return;
    //     }
    //     if (!ReferenceEquals(__instance, server.Scene))
    //         return;
    //     while (Requests.TryDequeue(out var request))
    //         Sort(server, request);
    // }
    //
    // private static void Sort(Session server, Request request)
    // {
    //     var ids = server.SessionComponents.Components.OfType<ISecureEntityIds>().FirstOrDefault();
    //     var entity = ids?.TryGetEntity(request.EntityId, ids.TryGetContextForEntityId(request.EntityId));
    //     // The screen lists an entity's inventories in this same order.
    //     var inventory = entity?.Components.OfType<InventoryComponent>().ElementAtOrDefault(request.Index);
    //     if (inventory == null || inventory.Definition != request.Definition)
    //     {
    //         Log.Write($"Inventory sort: couldn't find \"{request.Name}\" in the world - not sorted.");
    //         return;
    //     }
    //
    //     var before = inventory.Items.ToArray();
    //     var after = Sorted(before);
    //     if (after.Count == before.Length && after.SequenceEqual(before, SameStack))
    //         return;
    //     Write(inventory, before, after);
    //     Log.Write($"Inventory sort: \"{request.Name}\" sorted, {before.Length} stacks -> {after.Count}.");
    // }
    //
    // private static List<ItemStack> Sorted(ItemStack[] items)
    // {
    //     var merged = new List<ItemStack>(items.Length);
    //     foreach (var item in items)
    //     {
    //         int at = item.Definition.IsStackable ? merged.FindIndex(m => CanMerge(m, item)) : -1;
    //         if (at < 0)
    //         {
    //             merged.Add(item);
    //             continue;
    //         }
    //         var stack = merged[at];
    //         stack.Amount += item.Amount;
    //         merged[at] = stack;
    //     }
    //
    //     var categories = Categories(out int others);
    //     // OrderBy is stable: equal items (two rifles) keep their order.
    //     return merged
    //         .OrderBy(s => categories.GetValueOrDefault(s.Definition, others))
    //         .ThenBy(s => s.Definition.DisplayName.EvaluateText(), StringComparer.CurrentCultureIgnoreCase)
    //         .ThenBy(s => s.Definition.Guid)
    //         .ToList();
    // }
    //
    // private static bool CanMerge(in ItemStack a, in ItemStack b)
    //     => a.Definition == b.Definition && (a.MetaData == null ? b.MetaData == null : a.MetaData.Equals(b.MetaData));
    //
    // private static readonly IEqualityComparer<ItemStack> SameStack = EqualityComparer<ItemStack>.Create(
    //     (a, b) => a.Definition == b.Definition && a.Amount == b.Amount && ReferenceEquals(a.MetaData, b.MetaData),
    //     s => s.Definition.GetHashCode());
    //
    // /// <summary>Replaces the inventory's stacks. An entity's inventories share one item list, each
    // /// owning a range of it, so the ranges after this one move up if stacks were merged. Nothing is
    // /// recorded in the game's ItemChanges: no item was gained or lost.</summary>
    // private static void Write(InventoryComponent inventory, ItemStack[] before, List<ItemStack> after)
    // {
    //     ref var data = ref inventory.Entity.Data.GetWritePtr<InventoryComponent.InventoryData>();
    //     ref var range = ref data.PerInventoryData[inventory.InventoryIndex];
    //     for (int i = 0; i < after.Count; i++)
    //         data.Items[range.StartingIndex + i] = after[i];
    //     int removed = before.Length - after.Count;
    //     for (int i = 0; i < removed; i++)
    //         data.Items.RemoveAt(range.StartingIndex + after.Count);
    //     range.ItemCount = after.Count;
    //     for (int i = inventory.InventoryIndex + 1; i < data.PerInventoryData.Count; i++)
    //         data.PerInventoryData[i].StartingIndex -= removed;
    //     // Same items, so the same mass - except for rounding, where stacks were merged.
    //     range.MassCurrent += Mass(after) - Mass(before);
    // }
    //
    // private static FixedPoint Mass(IEnumerable<ItemStack> items)
    // {
    //     FixedPoint mass = 0;
    //     foreach (var item in items)
    //         mass += item.Amount * item.Definition.MassPerUnit;
    //     return mass;
    // }
}
