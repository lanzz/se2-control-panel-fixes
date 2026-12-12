using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel.BlockDetails;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel.Views;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel.PropertyElements;
using Keen.Game2.Simulation.StreamedUI.Categories;
using Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.BlockDetails;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using SE2Core;

namespace SE2ControlPanelFixes.Game;

/// <summary>
/// "Batch rename" in the Control Panel's centre panel (BlockControlsScreen). When two or more
/// related blocks (see <see cref="AreRelated"/>) are selected (no groups, no grids), a small panel at the top of the
/// block properties list offers a name, an "Add sequential numbers" toggle and a Rename button.
/// Rename gives every selected block that name - with " 1", " 2", ... (zero-padded to the largest number's width) in the order the blocks are
/// listed in the block list, if the toggle is on - the same way a rename typed into a block row
/// is applied (row DisplayName, then ValidateDisplayName, which updates the block's streamed name).
/// The toggle is the Control Panel's own TogglePropertyControl (label + switch, as "Show on HUD"),
/// whose constructor binds Label/Value to its DataContext. The terminal styles hide the label of the
/// shared string control, so the name row is a label + plain text box laid out like the toggle row:
/// its column widths, indent and label font follow the toggle's template parts.
/// </summary>
internal static class BatchRename
{
    /// <summary>DataContext for the game's toggle control: the members its bindings read.</summary>
    private sealed class ValueBox<T> : INotifyPropertyChanged
    {
        private T _value;
        public ValueBox(string label, T value) { Label = label; _value = value; }
        public string Label { get; }
        public bool IsWritableInInspector => true;
        public object? BaseValueToolTip => null;
        public T Value
        {
            get => _value;
            set
            {
                if (EqualityComparer<T>.Default.Equals(_value, value))
                    return;
                _value = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class Widget
    {
        public required StackPanel Panel;
        public required Button RenameButton;
        public required TextBox NameBox;
        public readonly ValueBox<bool> AddNumbers = new("Add sequential numbers:", false);
        public ControlPanelViewModel? Vm;
    }

    private static readonly ConditionalWeakTable<BlockControlsScreen, Widget> Widgets = new();
    private static bool _loggedNoList;

    public static void Declare(Feature f)
    {
        // Runs once the screen has built its layout (in its constructor) and whenever its view model changes.
        f.Postfix(typeof(BlockControlsScreen), "OnDataContextChanged", typeof(BatchRename), nameof(DataContextPostfix));
        f.Postfix(typeof(ModelDispatcher), nameof(ModelDispatcher.Init), typeof(BatchRename), nameof(DispatcherInitPostfix));
    }

    /// <summary>
    /// Keeps the properties panel from copying one block's name to the whole selection.
    /// With several blocks selected, the panel has its own copy of each block's data, separate from
    /// the list rows', and a ModelDispatcher per data type copies every change of the first block's
    /// copy to the others. A rename reaches those copies a moment later, through the server, so after
    /// a numbered rename the first block's "... 01" was sent out again as everybody's name. The name
    /// is the only writable member of BlockVisualsBlockDetailModel and the panel has no field for it,
    /// so that one dispatcher is simply left unsubscribed; the others (Show on HUD, ...) still work.
    /// </summary>
    private static void DispatcherInitPostfix(ModelDispatcher __instance)
    {
        if (__instance.DispatcherViewModel is BlockVisualsBlockDetailModel)
            __instance.ClearModelSubscriptions();
    }

    private static void DataContextPostfix(BlockControlsScreen __instance)
    {
        var screen = __instance;
        if (!Widgets.TryGetValue(screen, out var widget))
        {
            widget = Build();
            Widgets.Add(screen, widget);
            if (!Insert(screen, widget.Panel))
            {
                // The layout isn't there yet: try again once the screen is loaded.
                void Retry(object? s, Avalonia.Interactivity.RoutedEventArgs e)
                {
                    screen.Loaded -= Retry;
                    Hooks.BatchRename.Run(() =>
                    {
                        if (!Insert(screen, widget.Panel) && !_loggedNoList)
                        {
                            _loggedNoList = true;
                            Log.Write("Batch rename: couldn't find the block properties list in the Control Panel - not shown.");
                        }
                    });
                }
                screen.Loaded += Retry;
            }
        }
        Attach(widget, screen.DataContext as ControlPanelViewModel);
    }

    // ------------------------------------------------------------------ building

    private static Widget Build()
    {
        // Name row: [label | text box], in the toggle row's columns (label column, then the rest).
        var label = new TextBlock { Text = "Batch rename:", VerticalAlignment = VerticalAlignment.Center };
        var box = new TextBox
        {
            Height = 47,                                  // as the terminal styles size inspector text boxes
            Padding = new Thickness(10, 0, 10, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            Watermark = null,
        };
        Grid.SetColumn(box, 2);
        var nameRow = new Grid
        {
            Margin = new Thickness(0, 6, 0, 6),      // vanilla rows are ~60 px apart: 6 px above and below

            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            },
            Children = { label, box },
        };

        var numbers = new TogglePropertyControl();

        // Button row: the button fills the value column, like the colour picker button in vanilla rows.
        var rename = new Button
        {
            Content = "Rename",
            IsEnabled = false,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        Grid.SetColumn(rename, 2);
        var buttonRow = new Grid
        {
            Margin = new Thickness(0, 6, 0, 6),
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            },
            Children = { rename },
        };

        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            // Same box as the vanilla rows: the list has 10 px right padding and its items panel
            // a further 0,7.5,4,0 margin.
            Margin = new Thickness(0, 7.5, 14, 0),
            IsVisible = false,
            Children = { nameRow, numbers, buttonRow },
        };
        var widget = new Widget { Panel = panel, RenameButton = rename, NameBox = box };
        numbers.DataContext = widget.AddNumbers;

        // Once the toggle has its template, make the name row match it: same columns, indent and label look.
        numbers.TemplateApplied += (_, e) => Hooks.BatchRename.Run(() =>
        {
            if (e.NameScope.Find<Grid>("PART_root") is { } root)
                foreach (var row in new[] { nameRow, buttonRow })
                    for (int i = 0; i < Math.Min(root.ColumnDefinitions.Count, row.ColumnDefinitions.Count); i++)
                        row.ColumnDefinitions[i][!ColumnDefinition.WidthProperty] = root.ColumnDefinitions[i][!ColumnDefinition.WidthProperty];
            // The value area (where the switch sits: fixed width, right-aligned, small margin) - the
            // text box and the button take exactly that place, as every vanilla row's widget does.
            if (e.NameScope.Find<Grid>("PART_Value") is { } value)
                foreach (var target in new Control[] { box, rename })
                {
                    target[!Layoutable.WidthProperty] = value[!Layoutable.WidthProperty];
                    target[!Layoutable.MarginProperty] = value[!Layoutable.MarginProperty];
                    target[!Layoutable.HorizontalAlignmentProperty] = value[!Layoutable.HorizontalAlignmentProperty];
                }
            if (e.NameScope.Find<TextBlock>("PART_Label") is { } toggleLabel)
            {
                label[!TextBlock.FontSizeProperty] = toggleLabel[!TextBlock.FontSizeProperty];
                label[!TextBlock.FontWeightProperty] = toggleLabel[!TextBlock.FontWeightProperty];
                label[!TextBlock.FontFamilyProperty] = toggleLabel[!TextBlock.FontFamilyProperty];
                label[!TextBlock.ForegroundProperty] = toggleLabel[!TextBlock.ForegroundProperty];
                label[!Layoutable.MarginProperty] = toggleLabel[!Layoutable.MarginProperty];
            }
        });

        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
                Hooks.BatchRename.Run(() => UpdateButton(widget));
        };
        rename.Click += (_, _) => Hooks.BatchRename.Run(() => Rename(widget));
        return widget;
    }

    /// <summary>Puts the panel at the top of the properties list: the list's scroll viewer gets a
    /// stack of [panel, the game's list] instead of just the list.</summary>
    private static bool Insert(BlockControlsScreen screen, Control panel)
    {
        if (FindListViewer(screen.Content) is not { Content: ItemsControl list } viewer)
            return false;
        viewer.Content = null;
        viewer.Content = new StackPanel { Orientation = Orientation.Vertical, Children = { panel, list } };
        return true;
    }

    /// <summary>The scroll viewer holding the properties list, found through the screen's own
    /// content (panels' children, content controls' content) - that exists as soon as the screen
    /// is constructed, unlike the logical/visual tree, which needs templates applied.</summary>
    private static ScrollViewer? FindListViewer(object? node)
    {
        switch (node)
        {
            case ScrollViewer { Content: ItemsControl } viewer:
                return viewer;
            case Panel panel:
                foreach (var child in panel.Children)
                    if (FindListViewer(child) is { } found)
                        return found;
                return null;
            case ContentControl content:
                return FindListViewer(content.Content);
            case Decorator decorator:
                return FindListViewer(decorator.Child);
            default:
                return null;
        }
    }

    // ------------------------------------------------------------------ selection

    private static void Attach(Widget widget, ControlPanelViewModel? vm)
    {
        if (widget.Vm == vm)
        {
            UpdateVisibility(widget);
            return;
        }
        if (widget.Vm is { } old)
        {
            old.BlockTerminalSelection.CollectionChanged -= widget.OnSelectionChanged();
            old.PropertyChanged -= widget.OnVmPropertyChanged();
        }
        widget.Vm = vm;
        if (vm != null)
        {
            vm.BlockTerminalSelection.CollectionChanged += widget.OnSelectionChanged();
            vm.PropertyChanged += widget.OnVmPropertyChanged();
        }
        UpdateVisibility(widget);
    }

    // One handler instance per widget, so it can be unsubscribed.
    private static readonly ConditionalWeakTable<Widget, NotifyCollectionChangedEventHandler> SelectionHandlers = new();
    private static readonly ConditionalWeakTable<Widget, PropertyChangedEventHandler> VmHandlers = new();

    private static NotifyCollectionChangedEventHandler OnSelectionChanged(this Widget widget)
        => SelectionHandlers.GetValue(widget, w => (_, _) => Hooks.BatchRename.Run(() => UpdateVisibility(w)));

    private static PropertyChangedEventHandler OnVmPropertyChanged(this Widget widget)
        => VmHandlers.GetValue(widget, w => (_, e) =>
        {
            if (e.PropertyName == nameof(ControlPanelViewModel.BlockTerminalSelection))
                Hooks.BatchRename.Run(() => UpdateVisibility(w));
        });

    private static void UpdateVisibility(Widget widget)
    {
        bool show = SelectedBlocks(widget.Vm) != null;
        // Clear the name each time the panel appears (not while it stays visible as the selection
        // changes); the numbering toggle keeps its last setting.
        if (show && !widget.Panel.IsVisible)
            widget.NameBox.Text = "";
        widget.Panel.IsVisible = show;
        UpdateButton(widget);
    }

    /// <summary>The selected blocks if they are two or more related blocks and nothing
    /// else (no groups, no grids) is selected; otherwise null.</summary>
    private static List<ControlPanelEntityViewModel>? SelectedBlocks(ControlPanelViewModel? vm)
    {
        if (vm == null || vm.BlockTerminalSelection.Count < 2)
            return null;
        var blocks = new List<ControlPanelEntityViewModel>(vm.BlockTerminalSelection.Count);
        var types = new HashSet<CubeBlockDefinition>(ReferenceEqualityComparer.Instance);
        foreach (var item in vm.BlockTerminalSelection)
        {
            if (item is not ControlPanelEntityViewModel block || block.VisualsDetailModel?.BlockDefinition is not { } definition)
                return null;
            types.Add(definition);
            blocks.Add(block);
        }
        return AreRelated(types) ? blocks : null;
    }

    /// <summary>Whether block types belong together, going by the game's own build menu data: they
    /// are one type, or all sizes of one block kind (small and large hydrogen thrusters), or there
    /// is a block group that contains all of them (interior and corner lights). A type without a
    /// kind is only related to itself.</summary>
    private static bool AreRelated(IReadOnlyCollection<CubeBlockDefinition> types)
    {
        if (types.Count < 2)
            return true;
        var kinds = new HashSet<BlockKindDefinition>(ReferenceEqualityComparer.Instance);
        foreach (var type in types)
        {
            if (type.BlockKind is not { } kind)
                return false;
            kinds.Add(kind);
        }
        if (kinds.Count == 1)
            return true;

        HashSet<BlockGroupDefinition>? shared = null;
        foreach (var kind in kinds)
        {
            if (kind.BlockGroups.IsDefaultOrEmpty)
                return false;
            if (shared == null)
                shared = new HashSet<BlockGroupDefinition>(kind.BlockGroups, ReferenceEqualityComparer.Instance);
            else
                shared.IntersectWith(kind.BlockGroups);
            if (shared.Count == 0)
                return false;
        }
        return true;
    }

    // ------------------------------------------------------------------ renaming

    private static string CurrentName(Widget widget) => widget.NameBox.Text ?? "";

    private static void UpdateButton(Widget widget)
        => widget.RenameButton.IsEnabled = !string.IsNullOrWhiteSpace(CurrentName(widget));

    private static void Rename(Widget widget)
    {
        string name = CurrentName(widget).Trim();
        if (name.Length == 0 || widget.Vm is not { } vm || SelectedBlocks(vm) is not { } blocks)
            return;

        // The order the blocks are listed in; anything not found (shouldn't happen) goes last.
        var order = ListOrder(vm);
        var sorted = blocks
            .Select((block, i) => (block, rank: order.TryGetValue(block, out int r) ? r : int.MaxValue, i))
            .OrderBy(x => x.rank).ThenBy(x => x.i)
            .Select(x => x.block)
            .ToList();

        bool numbered = widget.AddNumbers.Value;
        // Zero-padded to the width of the largest number: 7 blocks -> "1".."7", 188 -> "001".."188".
        int digits = sorted.Count.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
        for (int i = 0; i < sorted.Count; i++)
        {
            var block = sorted[i];
            block.DisplayName = numbered
                ? $"{name} {(i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(digits, '0')}"
                : name;
            block.ValidateDisplayName();
        }
        Log.Write($"Batch rename: renamed {sorted.Count} blocks to \"{name}\"{(numbered ? " with numbers" : "")}.");
    }

    /// <summary>Position of every block in the block list, top to bottom: grids, then each level's
    /// rows in the order shown (the list sorts every level with the tree's comparer when it draws
    /// it - A-Z by default with this plugin), groups' contents in place.</summary>
    private static Dictionary<ControlPanelEntityViewModel, int> ListOrder(ControlPanelViewModel vm)
    {
        var order = new Dictionary<ControlPanelEntityViewModel, int>();
        var comparer = vm.Tree.Comparer;
        List<object> Sorted(IEnumerable<object> items)
        {
            var list = items.ToList();
            if (comparer != null)
                list.Sort(comparer);
            return list;
        }
        void Walk(IEnumerable<IControlPanelItem> items)
        {
            foreach (var item in Sorted(items))
            {
                if (item is ControlPanelEntityViewModel block)
                    order.TryAdd(block, order.Count);
                else if (item is ControlPanelGroupWrapper group)
                    Walk(group.FilteredChildren);
            }
        }
        foreach (var grid in Sorted(vm.Tree.TreeNodes).OfType<ControlPanelGridWrapper>())
            Walk(grid.FilteredChildren);
        return order;
    }
}
