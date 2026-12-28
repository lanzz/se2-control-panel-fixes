using System.Collections.Specialized;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Keen.Game2.Simulation.GameSystems.Toolbars.Actions;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Client.UI.HUD.Toolbar;
using Keen.Game2.Client.UI.HUD.Toolbar.ToolbarTiles;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel.Views;
using Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar;
using Keen.Game2.Simulation.GameSystems.Toolbars;
using Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel;
using Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.BlockDetails;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer.SecureIds;
using Keen.VRage.UI.Shared;
using SE2Core;

namespace SE2ControlPanelFixes.Game;

/// <summary>
/// "Seat toolbar" in the Control Panel's centre panel (BlockControlsScreen). The game shows a seat's
/// toolbar under the block settings only while that one seat is selected, so dragging a block onto
/// it (which selects the dragged block) makes it disappear. This hides that toolbar row and puts
/// its own in the same place: a dropdown of every block on the panel's grids that has a toolbar
/// (cockpits, control seats...), and the chosen seat's toolbar under it. Selecting blocks in the
/// list never changes it; only the dropdown does. It starts on the seat the player is sitting in
/// (the panel is then opened from that seat, so it is the panel's interacted block), otherwise
/// empty, with a "Select cockpit to edit toolbar" prompt.
///
/// The toolbar itself is the game's: a second ControlPanelToolbarViewModel (same host, factory and
/// session as the panel's own), which this code points at the chosen seat instead of letting it
/// follow the selection - its OnSelectionChanged is simply never called. Editing, clearing and
/// syncing a tile all go through that view model's own EditTile / ClearTile. The tiles are the
/// game's ToolbarTilesControl; drops and clicks on them are handled here (as BlockControlsScreen
/// does for its own toolbar) and marked handled, so the screen's handler, which works on the
/// panel's own toolbar, never sees them.
/// </summary>
internal static class SeatToolbar
{
    private const string Prompt = "Select cockpit to edit toolbar";
    /// <summary>The dropdown row is drawn at this scale of the game's own toolbar dropdown.</summary>
    private const double BoxScale = 0.6;
    private const double BoxWidth = 320;
    /// <summary>The game's colour for a hovered entry in its searchable dropdowns (a muted blue).</summary>
    private const string HoverColorKey = "White-100";

    private static FieldInfo? _factory, _context, _selectedToolbar, _toolbarsService, _controlPanelService;
    private static MethodBase? _setToolbar;
    private static ConstructorInfo? _ctor;

    /// <summary>One dropdown entry: a block with a toolbar, shown as "Grid > Block" with the names of
    /// its grid and its row in the block list.</summary>
    private sealed class SeatItem
    {
        public required EntityId Id;
        private ControlPanelEntityModel _model = null!;
        private ControlPanelGridModel? _grid;
        public required ControlPanelEntityModel Model
        {
            get => _model;
            init
            {
                _model = value;
                _model.PropertyChanged += OnModelChanged;
                SetGrid(_model.GridModel);
            }
        }
        private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is null or nameof(ControlPanelEntityModel.GridModel))
            {
                SetGrid(_model.GridModel);
                NameChanged?.Invoke();
            }
        }
        private void SetGrid(ControlPanelGridModel? grid)
        {
            if (_grid == grid)
                return;
            if (_grid is INotifyPropertyChanged old)
                old.PropertyChanged -= OnGridChanged;
            _grid = grid;
            if (_grid is INotifyPropertyChanged now)
                now.PropertyChanged += OnGridChanged;
        }
        private void OnGridChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is null or nameof(ControlPanelGridModel.DisplayName))
                NameChanged?.Invoke();
        }
        private ControlPanelEntityViewModel? _row;
        /// <summary>The block's row in the list; renames there show in the dropdown.</summary>
        public ControlPanelEntityViewModel? Row
        {
            get => _row;
            set
            {
                if (_row == value)
                    return;
                if (_row is INotifyPropertyChanged old)
                    old.PropertyChanged -= OnRowChanged;
                _row = value;
                if (_row is INotifyPropertyChanged now)
                    now.PropertyChanged += OnRowChanged;
                NameChanged?.Invoke();
            }
        }
        private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is null or nameof(ControlPanelEntityViewModel.DisplayName))
                NameChanged?.Invoke();
        }
        public event Action? NameChanged;
        public override string ToString()
            => _grid?.DisplayName is { Length: > 0 } grid ? $"{grid} > {Row?.DisplayName}" : Row?.DisplayName ?? "";
    }

    private sealed class Widget
    {
        public required StackPanel Section;
        public required ComboBox SeatBox;
        public required ComboBox SwitcherBox;
        public required ToolbarTilesControl Tiles;
        public ScrollViewer? Properties;   // the block settings list above, whose height the tiles take from
        public double PropertiesHeight;    // its own height
        public readonly AvaloniaList<SeatItem> Seats = new();
        public readonly AvaloniaList<ToolbarSwitcherItem> Toolbars = new();
        public ControlPanelViewModel? Vm;
        public ControlPanelListModel? Model;
        public ControlPanelToolbarViewModel? Toolbar;
        public SeatItem? Shown;
        public bool Loading;           // switching to Shown: the previous toolbar stays on screen meanwhile, read-only
        public bool Preselected;
        public bool Updating;          // filling the dropdowns: ignore their selection events
        public int Version;            // bumped by every change of what is shown; stale async results check it
        public PropertyChangedEventHandler? VmHandler;
        public NotifyCollectionChangedEventHandler? BlocksHandler;
        public Action? TreeHandler;
    }

    private static readonly ConditionalWeakTable<BlockControlsScreen, Widget> Widgets = new();
    /// <summary>The second toolbar view model of each panel, kept for the panel's lifetime.</summary>
    private static readonly ConditionalWeakTable<ControlPanelViewModel, ControlPanelToolbarViewModel> Toolbars = new();
    private static bool _loggedNoRow;

    public static void Declare(Feature f)
    {
        f.Postfix(typeof(BlockControlsScreen), "OnDataContextChanged", typeof(SeatToolbar), nameof(DataContextPostfix));
        var t = typeof(ControlPanelToolbarViewModel);
        _factory = f.NeedField(t, "_factory");
        _context = f.NeedField(t, "_context");
        _selectedToolbar = f.NeedField(t, "_selectedToolbar");
        _toolbarsService = f.NeedField(t, "_toolbars");
        _controlPanelService = f.NeedField(t, "_controlPanel");
        _setToolbar = f.NeedMethod(t, "SetToolbar");
        f.Need("ControlPanelToolbarViewModel constructor (host, factory, session)", () =>
        {
            _ctor = t.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(c => c.GetParameters().Length == 3);
            return _ctor != null;
        });
    }

    private static void DataContextPostfix(BlockControlsScreen __instance)
    {
        var screen = __instance;
        if (!Widgets.TryGetValue(screen, out var widget))
        {
            if (!TryBuild(screen, out widget))
            {
                // The layout isn't there yet: try again once the screen is loaded.
                void Retry(object? s, Avalonia.Interactivity.RoutedEventArgs e)
                {
                    screen.Loaded -= Retry;
                    Hooks.SeatToolbar.Run(() =>
                    {
                        if (!Widgets.TryGetValue(screen, out _) && TryBuild(screen, out var built))
                            Attach(built, screen.DataContext as ControlPanelViewModel);
                        else if (!_loggedNoRow)
                        {
                            _loggedNoRow = true;
                            Log.Write("Seat toolbar: couldn't find the toolbar row in the Control Panel - not shown.");
                        }
                    });
                }
                screen.Loaded += Retry;
                return;
            }
        }
        Attach(widget, screen.DataContext as ControlPanelViewModel);
    }

    // ------------------------------------------------------------------ building

    /// <summary>Hides the game's toolbar row (dropdown + tiles under the block settings) and puts
    /// this feature's row in the same grid cell, styled like it.</summary>
    private static bool TryBuild(BlockControlsScreen screen, out Widget widget)
    {
        widget = null!;
        var scope = screen.FindNameScope();
        if (scope?.Find<ToolbarTilesControl>("PART_ToolbarControl") is not { Parent: StackPanel row } vanillaTiles
            || row.Parent is not Grid grid)
            return false;
        var vanillaSwitcher = scope.Find<ComboBox>("PART_ToolbarSwitcherButton");

        ComboBox MakeBox()
        {
            var box = new ComboBox
            {
                VerticalAlignment = VerticalAlignment.Center,
                Padding = vanillaSwitcher?.Padding ?? new Thickness(10, 5, 5, 5),
            };
            if (vanillaSwitcher != null)
                box.Classes.AddRange(vanillaSwitcher.Classes.Where(c => !c.StartsWith(':')));
            return box;
        }

        var seatBox = MakeBox();
        // The game's dropdown shows its open list as a ListBox of its own (PART_ItemsPresenter), so the
        // entries are that list's, not the dropdown's. Its "CenterContent" class centres them: seat
        // names read better left-aligned, with the box's left padding at the sides, and closer
        // together. Set on each entry itself, which wins over any style.
        seatBox.Classes.Remove("CenterContent");
        seatBox.TemplateApplied += (_, e) => Hooks.SeatToolbar.Run(() =>
        {
            if (e.NameScope.Find<ListBox>("PART_ItemsPresenter") is not { } list)
            {
                Log.Write("Seat toolbar: no list in the dropdown's template - entries keep the game's size.");
                return;
            }
            AddHoverStyle(seatBox, list);
            list.ContainerPrepared += (_, c) => Hooks.SeatToolbar.Run(() =>
            {
                if (c.Container is not ListBoxItem item)
                    return;
                item.HorizontalContentAlignment = HorizontalAlignment.Left;
                // Tighter than the game's 9 above / 12 below (53.5 tall with the text's 32.5): the same
                // 3 more below than above, which keeps the text optically centred.
                item.Padding = new Thickness(10, 0, 10, 3);
            });
        });
        seatBox.MinWidth = BoxWidth / BoxScale;
        seatBox.PlaceholderText = Prompt;
        // Entry text follows renames. A template's controls are rebuilt with the dropdown, so each one
        // listens only while it is on screen.
        seatBox.ItemTemplate = new FuncDataTemplate<SeatItem>((item, _) =>
        {
            var text = new TextBlock { Text = item?.ToString() };
            void Update() => Hooks.SeatToolbar.Run(() => text.Text = item?.ToString());
            if (item != null)
            {
                text.AttachedToVisualTree += (_, _) => { item.NameChanged += Update; Update(); };
                text.DetachedFromVisualTree += (_, _) => item.NameChanged -= Update;
            }
            return text;
        });

        var switcherBox = MakeBox();
        switcherBox.IsVisible = false;

        // Lets go of the chosen seat: back to the prompt, no toolbar. Shown only while one is chosen.
        var closeButton = new Button
        {
            IsVisible = false,
            VerticalAlignment = VerticalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(14, 0),
            Content = new TextBlock { Text = "\u00D7", FontSize = 28, VerticalAlignment = VerticalAlignment.Center },
        };
        ToolTip.SetTip(closeButton, "Stop editing this toolbar");

        var tiles = new ToolbarTilesControl
        {
            Height = vanillaTiles.Height,
            HorizontalAlignment = vanillaTiles.HorizontalAlignment,
            IsVisible = false,
        };
        DragDrop.SetAllowDrop(tiles, true);

        var section = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = row.HorizontalAlignment,
            Spacing = row.Spacing,
            Margin = row.Margin,
            Children =
            {
                // Smaller than the game's dropdown, so the toolbar keeps the attention. Scaled as a whole
                // (text, bevel and arrow alike); the open list is a popup and keeps its normal size.
                new LayoutTransformControl
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    LayoutTransform = new ScaleTransform(BoxScale, BoxScale),
                    Child = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = row.Spacing / BoxScale,
                        Children = { seatBox, switcherBox, closeButton },
                    },
                },
                tiles,
            },
        };
        Grid.SetRow(section, Grid.GetRow(row));
        Grid.SetColumn(section, Grid.GetColumn(row));
        Grid.SetColumnSpan(section, Grid.GetColumnSpan(row));
        Grid.SetRowSpan(section, Grid.GetRowSpan(row));
        row.IsVisible = false;
        grid.Children.Add(section);

        var properties = grid.Children.OfType<ScrollViewer>().FirstOrDefault();
        var w = new Widget
        {
            Section = section, SeatBox = seatBox, SwitcherBox = switcherBox, Tiles = tiles,
            Properties = properties, PropertiesHeight = properties?.Height ?? double.NaN,
        };
        seatBox.ItemsSource = w.Seats;
        switcherBox.ItemsSource = w.Toolbars;
        closeButton.Click += (_, _) => Hooks.SeatToolbar.Run(() => seatBox.SelectedItem = null);
        seatBox.SelectionChanged += (_, _) => Hooks.SeatToolbar.Run(() =>
        {
            closeButton.IsVisible = seatBox.SelectedItem != null;
            if (w.Updating)
                return;
            CloseAfterPick(seatBox);
            ShowSeat(w, seatBox.SelectedItem as SeatItem);
        });
        switcherBox.SelectionChanged += (_, _) => Hooks.SeatToolbar.Run(() =>
        {
            if (w.Updating)
                return;
            CloseAfterPick(switcherBox);
            if (w.Shown is { } seat && switcherBox.SelectedItem is ToolbarSwitcherItem item)
                ShowToolbar(w, seat, item);
        });
        // Handled even if the feature has switched itself off: the screen's own handler would apply
        // a drop on these tiles to the panel's own (hidden) toolbar.
        tiles.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.Handled = true;
            e.DragEffects = DragDropEffects.None;
            Hooks.SeatToolbar.Run(() => OnDragOver(w, e));
        });
        tiles.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            e.Handled = true;
            Hooks.SeatToolbar.Run(() => OnDrop(w, e));
        });
        tiles.TilePointerPressed += (_, e) => Hooks.SeatToolbar.Run(() => OnTilePointerPressed(w, e));

        Widgets.Add(screen, w);
        widget = w;
        return true;
    }

    /// <summary>Gives the entry under the mouse the blue background the game's searchable dropdowns
    /// use (e.g. an LCD block's "selected surface"); this kind of dropdown shows no visible hover. The
    /// selected entry and a pressed one keep the game's orange.</summary>
    private static void AddHoverStyle(ComboBox box, ListBox list)
    {
        IBrush? hover = box.TryFindResource(HoverColorKey, out var found)
            ? found switch { IBrush brush => brush, Color color => new SolidColorBrush(color), _ => null }
            : null;
        if (hover == null)
        {
            Log.Write($"Seat toolbar: the game has no \"{HoverColorKey}\" colour - dropdown entries get no hover background.");
            return;
        }
        list.Styles.Add(new Style(x => x.OfType<ListBoxItem>().Class(":pointerover")
            .Not(y => y.Class(":selected")).Not(y => y.Class(":pressed"))
            .Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, hover) },
        });
    }

    /// <summary>These dropdowns stay open after a pick (their game style doesn't close them): close
    /// it once the click that picked is done with.</summary>
    private static void CloseAfterPick(ComboBox box)
    {
        if (box.IsDropDownOpen)
            Avalonia.Threading.Dispatcher.UIThread.Post(() => box.IsDropDownOpen = false);
    }

    // ------------------------------------------------------------------ panel and seats

    private static void Attach(Widget w, ControlPanelViewModel? vm)
    {
        if (w.Vm == vm)
            return;
        if (w.Vm is { } old)
        {
            old.PropertyChanged -= w.VmHandler;
            old.Tree.TreeNodesRebuilt -= w.TreeHandler;
        }
        SetModel(w, null);
        Clear(w);
        w.Updating = true;
        try
        {
            w.Seats.Clear();
            w.SeatBox.SelectedItem = null;
        }
        finally { w.Updating = false; }
        w.Vm = vm;
        w.Preselected = false;
        w.Toolbar = vm == null ? null : ToolbarFor(vm);
        if (vm == null)
            return;
        w.VmHandler ??= (_, e) =>
        {
            if (e.PropertyName == nameof(ControlPanelViewModel.ControlPanelModel))
                Hooks.SeatToolbar.Run(() => { SetModel(w, w.Vm?.ControlPanelModel); RefreshSeats(w); });
        };
        w.TreeHandler ??= () => Hooks.SeatToolbar.Run(() => RefreshSeats(w));
        vm.PropertyChanged += w.VmHandler;
        vm.Tree.TreeNodesRebuilt += w.TreeHandler;
        SetModel(w, vm.ControlPanelModel);
        RefreshSeats(w);
    }

    private static ControlPanelToolbarViewModel ToolbarFor(ControlPanelViewModel vm)
        => Toolbars.GetValue(vm, panel =>
        {
            var own = panel.Toolbar;
            var toolbar = (ControlPanelToolbarViewModel)_ctor!.Invoke(new[] { panel, _factory!.GetValue(own), _context!.GetValue(own) });
            // Disposed with the panel, like the panel's own toolbar (that releases the shown toolbar).
            return panel.Attach(toolbar);
        });

    private static void SetModel(Widget w, ControlPanelListModel? model)
    {
        if (w.Model == model)
            return;
        if (w.Model != null && w.BlocksHandler != null)
            w.Model.Blocks.CollectionChanged -= w.BlocksHandler;
        w.Model = model;
        if (model == null)
            return;
        w.BlocksHandler ??= (_, _) => Hooks.SeatToolbar.Run(() => RefreshSeats(w));
        model.Blocks.CollectionChanged += w.BlocksHandler;
    }

    /// <summary>Fills the dropdown with every block of the panel that has a toolbar, A-Z, keeping the
    /// chosen one. A chosen seat that is gone (ground down, grid split off) is let go of.</summary>
    private static void RefreshSeats(Widget w)
    {
        if (w.Vm is not { } vm || w.Model is not { } model)
            return;
        var seats = new List<SeatItem>();
        foreach (var block in model.Blocks)
            if (HasToolbar(block) && vm.Tree.FindBlock(block.EntityId) is { } row)
                seats.Add(w.Seats.FirstOrDefault(s => s.Id == block.EntityId) is { } known
                    ? Renamed(known, row)
                    : new SeatItem { Id = block.EntityId, Model = block, Row = row });
        seats.Sort((a, b) => string.Compare(a.ToString(), b.ToString(), StringComparison.CurrentCultureIgnoreCase));

        var keep = w.Shown is { } shown ? seats.FirstOrDefault(s => s.Id == shown.Id) : null;
        if (!w.Preselected && keep == null && seats.Count > 0)
        {
            // Once per panel, as soon as the list is there: the seat the player sits in.
            w.Preselected = true;
            if (IsSeated())
                keep = seats.FirstOrDefault(s => s.Id == model.InteractedEntity);
        }

        bool same = seats.Count == w.Seats.Count && seats.Zip(w.Seats).All(p => ReferenceEquals(p.First, p.Second));
        w.Updating = true;
        try
        {
            if (!same)
            {
                w.Seats.Clear();
                w.Seats.AddRange(seats);
            }
            w.SeatBox.SelectedItem = keep;
        }
        finally { w.Updating = false; }

        if (keep == null && w.Shown != null)
            Clear(w);
        else if (keep != null && w.Shown?.Id != keep.Id)
            ShowSeat(w, keep);
    }

    private static SeatItem Renamed(SeatItem item, ControlPanelEntityViewModel row)
    {
        item.Row = row;
        return item;
    }

    private static bool HasToolbar(ControlPanelEntityModel block)
    {
        foreach (var type in block.DetailViewTypes)
            if (IsToolbarDetail(type))
                return true;
        return false;
    }

    /// <summary>A block lists the server's subclass of the toolbar details (ToolbarBlockDetailModelServer).</summary>
    private static bool IsToolbarDetail(SubclassOf<BlockDetailModel> type)
        => type.Type is { } t && typeof(ToolbarBlockDetailModel).IsAssignableFrom(t);

    /// <summary>Whether the local player is sitting in a seat (cockpit, control seat...).</summary>
    private static bool IsSeated()
    {
        if (Sessions.Client?.TryGet<ClientPlayersSessionComponent>()?.LocalPlayerController is not { } controller)
            return false;
        foreach (var entry in controller.ControlledEntities)
            if (entry.Controllable?.Entity?.TryGet<SeatComponent>() != null)
                return true;
        return false;
    }

    // ------------------------------------------------------------------ showing a toolbar

    /// <summary>Shows no toolbar (the seat dropdown's own selection is left to the caller).</summary>
    private static void Clear(Widget w)
    {
        w.Version++;
        w.Shown = null;
        w.Loading = false;
        w.Updating = true;
        try
        {
            w.Toolbars.Clear();
            w.SwitcherBox.IsVisible = false;
        }
        finally { w.Updating = false; }
        if (w.Toolbar is { } toolbar)
        {
            _selectedToolbar!.SetValue(toolbar, null);
            _setToolbar!.Invoke(toolbar, new object?[] { null, null });
        }
        UpdateTiles(w);
    }

    /// <summary>Reads the seat's toolbars the way the panel does for a selected block (its toolbar
    /// details, attached just for this), then shows the first. The previous seat's toolbar stays on
    /// screen until then, so switching doesn't flash an empty row.</summary>
    private static async void ShowSeat(Widget w, SeatItem? seat)
    {
        if (seat == null)
        {
            Clear(w);
            return;
        }
        if (w.Shown?.Id == seat.Id)
            return;
        int version = ++w.Version;
        w.Shown = seat;
        w.Loading = true;
        try
        {
            if (w.Toolbar is not { } toolbar || w.Model is not { } model)
            {
                Clear(w);
                return;
            }
            var controlPanel = (StreamedControlPanelSessionComponent)_controlPanelService!.GetValue(toolbar)!;
            var types = new HashSet<SubclassOf<BlockDetailModel>>(seat.Model.DetailViewTypes.Where(IsToolbarDetail));
            var details = await controlPanel.Attach(types, new List<EntityId> { seat.Id }, model);
            var items = new List<ToolbarSwitcherItem>();
            if (details.TryGetValue(seat.Id, out var list))
                foreach (var detail in list)
                {
                    if (detail is ToolbarBlockDetailModel toolbars)
                        foreach (var t in toolbars.Toolbars)
                            items.Add(new ToolbarSwitcherItem(t.ToolbarId, t.ToolbarIndex, t.Name));
                    controlPanel.Detach(detail);
                }
            if (version != w.Version)
                return;
            if (items.Count == 0)
            {
                Log.Write($"Seat toolbar: \"{seat}\" has no toolbar to show.");
                Clear(w);                // also lets go of Shown, so picking it again tries again
                return;
            }
            w.Updating = true;
            try
            {
                w.Toolbars.Clear();
                w.Toolbars.AddRange(items);
                w.SwitcherBox.SelectedItem = items[0];
                w.SwitcherBox.IsVisible = items.Count >= 2;
            }
            finally { w.Updating = false; }
            ShowToolbar(w, seat, items[0]);
        }
        catch (Exception ex)
        {
            Log.Write("Seat toolbar: reading the seat's toolbars failed: " + Feature.Describe(ex));
            if (version == w.Version)
                Clear(w);
        }
    }

    private static async void ShowToolbar(Widget w, SeatItem seat, ToolbarSwitcherItem item)
    {
        int version = ++w.Version;
        w.Loading = true;
        try
        {
            if (w.Toolbar is not { } toolbar)
            {
                Clear(w);
                return;
            }
            var toolbars = (BlockToolbarReplicationSessionComponent)_toolbarsService!.GetValue(toolbar)!;
            var model = await toolbars.TryGetToolbar(item.ToolbarId);
            if (version != w.Version || w.Toolbar != toolbar || toolbar.HasLifetimeExpired)
            {
                // Something else was chosen meanwhile: give this one back.
                if (model != null)
                    toolbars.Detach(model.Id);
                return;
            }
            // As the view model's own AttachSelectedToolbar does, with the seat in place of the selection.
            _selectedToolbar!.SetValue(toolbar, item);
            _setToolbar!.Invoke(toolbar, new object?[] { model, seat.Model });
            w.Loading = false;
            UpdateTiles(w);
        }
        catch (Exception ex)
        {
            Log.Write("Seat toolbar: showing the toolbar failed: " + Feature.Describe(ex));
            if (version == w.Version)
                Clear(w);
        }
    }

    private static void UpdateTiles(Widget w)
    {
        var shown = w.Toolbar?.ToolbarViewModel;
        w.Tiles.DataContext = shown;
        bool visible = shown != null;
        if (w.Tiles.IsVisible == visible)
            return;
        w.Tiles.IsVisible = visible;
        // The tiles take their height from the block settings list rather than adding to the
        // panel's, so the settings above don't move when a toolbar appears or goes.
        if (w.Properties != null && !double.IsNaN(w.PropertiesHeight))
            w.Properties.Height = visible
                ? Math.Max(100, w.PropertiesHeight - w.Tiles.Height - w.Section.Spacing)
                : w.PropertiesHeight;
    }

    // ------------------------------------------------------------------ tiles (as BlockControlsScreen does)

    private static void OnDragOver(Widget w, DragEventArgs e)
    {
        e.Handled = true;
        bool ok = !w.Loading && w.Toolbar?.ToolbarViewModel != null
            && (e.Source as IDataContextProvider)?.DataContext is ToolbarTileViewModel
            && Draggable(e.Data as VRageDataObject) != null;
        e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private static void OnDrop(Widget w, DragEventArgs e)
    {
        e.Handled = true;
        if (w.Loading || w.Toolbar is not { ToolbarViewModel: not null } toolbar
            || (e.Source as IDataContextProvider)?.DataContext is not ToolbarTileViewModel tile)
            return;
        switch (Draggable(e.Data as VRageDataObject))
        {
            case ControlPanelEntityViewModel block:
                toolbar.EditTile(block, tile);
                break;
            case ControlPanelGroupWrapper group:
                toolbar.EditTile(group.Model, tile);
                break;
        }
    }

    private static object? Draggable(VRageDataObject? data)
        => data?.GetInternal("ControlPanelEntityViewModel") as ControlPanelEntityViewModel
            ?? (object?)(data?.GetInternal("ControlPanelGroupWrapper") as ControlPanelGroupWrapper);

    private static void OnTilePointerPressed(Widget w, ToolbarTileEventArgs e)
    {
        if (w.Loading || w.Toolbar is not { ToolbarViewModel: not null } toolbar)
            return;
        if (e.PointerArgs is PointerPressedEventArgs press && press.GetCurrentPoint(w.Tiles).Properties.IsLeftButtonPressed)
        {
            if (e.Tile.Tile is ToolbarActionTile action)
            {
                if (action.Reference.Valid)
                    toolbar.EditTile(e.Tile);
                else
                    toolbar.ClearTile(e.Tile);
            }
        }
        else
            toolbar.ClearTile(e.Tile);
    }
}
