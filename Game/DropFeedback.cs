using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Keen.Game2.Client.UI.Library.Controls.CustomControls.AdvancedTreeView;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel.Controls;
using SE2Core;

namespace SE2ControlPanelFixes.Game;

/// <summary>
/// Marks the Control Panel row under the cursor when the dragged blocks/groups can't be dropped
/// there. The game decides (BlockListControl.OnDragOver sets DragEffects.None) but shows nothing;
/// this draws an overlay on that row in the game's own "Error" colour - the brush inventory slots
/// use for an invalid drop - and removes it when the cursor moves on, leaves the list or drops.
/// Known limit: Avalonia's adorner layer sits above the whole UI content, and the game draws its
/// cursor and drag preview inside that content, so the (translucent) mark covers them.
/// </summary>
internal static class DropFeedback
{
    private const string ErrorBrushKey = "Error";   // game UI resource (inventory :invalid-drag-over border)

    private sealed class State
    {
        public Visual? Target;
        public Border? Overlay;
    }

    private static readonly ConditionalWeakTable<BlockListControl, State> States = new();
    private static MethodInfo? _tryGetDraggedItems;   // BlockListControl.TryGetDraggedItems(DragEventArgs)
    private static bool _loggedNoLayer;

    public static void Declare(Feature f)
    {
        f.Postfix(typeof(BlockListControl), "OnDragOver", typeof(DropFeedback), nameof(OnDragOverPostfix));
        _tryGetDraggedItems = f.NeedMethod(typeof(BlockListControl), "TryGetDraggedItems") as MethodInfo;
    }

    private static void OnDragOverPostfix(BlockListControl __instance, DragEventArgs e)
    {
        var state = States.GetValue(__instance, list =>
        {
            // DragLeave also fires (bubbling) whenever the cursor crosses from one element to another
            // inside the list, even within a row; only a real exit from the list clears the mark.
            list.AddHandler(DragDrop.DragLeaveEvent, (_, args) => Hooks.DropFeedback.Run(() =>
            {
                if (!new Rect(list.Bounds.Size).Contains(args.GetPosition(list)))
                    Clear(list);
            }), handledEventsToo: true);
            list.DetachedFromVisualTree += (_, _) => Hooks.DropFeedback.Run(() => Clear(list));
            list.AddHandler(DragDrop.DropEvent, (_, _) => Hooks.DropFeedback.Run(() => Clear(list)), handledEventsToo: true);
            return new State();
        });

        Visual? target = null;
        if (e.DragEffects == DragDropEffects.None
            && (e.Source as StyledElement)?.DataContext is IControlPanelItem item
            && _tryGetDraggedItems!.Invoke(__instance, new object[] { e }) is IReadOnlyList<IDraggableControlPanelItem> dragged
            && !(item is IDraggableControlPanelItem self && dragged.Contains(self))   // the drag's own rows: no red flash at drag start
            && !AlreadyThere(dragged, item))                                          // nothing to do is not an error
        {
            target = RowOf(e.Source as Visual, item);
        }
        Show(__instance, state, target);
    }

    /// <summary>True when the target is the group (or grid root) every dragged item is already
    /// directly in: the game refuses because nothing would change, which isn't worth a red mark.</summary>
    private static bool AlreadyThere(IReadOnlyList<IDraggableControlPanelItem> dragged, IControlPanelItem target)
    {
        Guid? destination;
        object gridId;
        switch (target)
        {
            case ControlPanelGroupWrapper group:
                destination = group.Model.Group.Id;
                gridId = group.GridModel.EntityId;
                break;
            case ControlPanelGridWrapper grid:
                destination = null;
                gridId = grid.Model.EntityId;
                break;
            default:
                return false;
        }
        return dragged.All(d => d switch
        {
            ControlPanelEntityViewModel block => block.Model.GridModel.EntityId.Equals(gridId)
                                                 && block.Model.GroupModel?.Group.Id == destination,
            ControlPanelGroupWrapper group => group.GridModel.EntityId.Equals(gridId)
                                              && group.ParentModel?.Group.Id == destination,
            _ => false,
        });
    }

    /// <summary>The row of <paramref name="item"/>: its tree container, or - if that container also
    /// holds child rows - the part of it above the child list.</summary>
    private static Visual? RowOf(Visual? source, IControlPanelItem item)
    {
        if (source == null)
            return null;
        var container = source.GetSelfAndVisualAncestors().OfType<AdvancedTreeViewItem>().FirstOrDefault();
        if (container == null)
            return null;
        if (container.ItemCount == 0)
            return container;
        Visual? row = null;
        foreach (var v in source.GetSelfAndVisualAncestors())
        {
            if (ReferenceEquals(v, container))
                break;
            if ((v as StyledElement)?.DataContext != item || v.GetVisualDescendants().OfType<ItemsPresenter>().Any())
                break;
            row = v;
        }
        return row ?? container;
    }

    private static void Show(BlockListControl list, State state, Visual? target)
    {
        if (ReferenceEquals(state.Target, target))
            return;
        Clear(list);
        if (target == null)
            return;
        if (AdornerLayer.GetAdornerLayer(target) == null)
        {
            if (!_loggedNoLayer)
            {
                _loggedNoLayer = true;
                Log.Write("Drop feedback: the Control Panel has no adorner layer - can't mark invalid drop targets.");
            }
            return;
        }
        state.Overlay ??= CreateOverlay(list);
        AdornerLayer.SetAdorner(target, state.Overlay);
        state.Target = target;
    }

    private static void Clear(BlockListControl list)
    {
        if (!States.TryGetValue(list, out var state) || state.Target == null)
            return;
        AdornerLayer.SetAdorner(state.Target, null);
        state.Target = null;
    }

    private static Border CreateOverlay(BlockListControl list)
    {
        IBrush edge = list.TryFindResource(ErrorBrushKey, out var found) && found is IBrush brush
            ? brush
            : new SolidColorBrush(Color.FromRgb(0xD0, 0x3A, 0x3A));
        var color = (edge as ISolidColorBrush)?.Color ?? Color.FromRgb(0xD0, 0x3A, 0x3A);
        return new Border
        {
            BorderBrush = edge,
            BorderThickness = new Thickness(1),
            // Transparency in the colour itself: the game's renderer ignores a brush's Opacity.
            Background = new SolidColorBrush(Color.FromArgb(0x38, color.R, color.G, color.B)),
            IsHitTestVisible = false,
        };
    }
}
