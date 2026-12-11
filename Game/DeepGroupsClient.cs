using System.Reflection;
using Avalonia.Collections;
using Keen.Game2.Client.UI.Library.Controls.CustomControls.AdvancedTreeView;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel.Controls;
using Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.VRage.Multiplayer.SecureIds;
using SE2Core;
using KTask = Keen.VRage.Library.Threading.Task;

namespace SE2ControlPanelFixes.Game;

/// <summary>
/// Client half of deeper Control Panel groups: the places in the UI that stop at 2 levels.
///
/// - Drop rules (ControlPanelDropPlanner.TryResolve): in single player the plugin resolves drops
///   itself - the game's rules with <see cref="GroupRules.CanNest"/> instead of "destination depth
///   &lt; 2, no subgroups". The resulting DropPlan (internal type, built by reflection) goes back to
///   the game's own ControlPanelViewModel.Drop, which sends the usual requests. A drop past the cap
///   resolves to null, exactly like any refused drop.
/// - Grouping button (UpdateGroupingControls): "Remove from group" instead of "Group" for
///   selections at depth 2+ becomes "Group" again below the cap.
/// - Group button action (AddSelectionToNewGroup): asserts depth &lt; 2; for deeper selections the
///   plugin runs the same steps without the assert.
/// - Reveal paths (ControlPanelGridWrapper): jump-to-block / scroll-to-new-group looked one
///   subgroup level deep; recursive versions (same result at vanilla depth).
/// </summary>
internal static class DeepGroupsClient
{
    private static Type? _dropPlan, _dropPlanKind;
    private static MethodInfo? _createGroupAndNotify;   // ControlPanelViewModel.CreateGroupAndNotify(blocks, grid, parentId, childId)
    private static MethodInfo? _updateGroupingControls; // ControlPanelViewModel.UpdateGroupingControls()
    private static MethodInfo? _tryGetEntitiesGroup;    // static ControlPanelViewModel.TryGetEntitiesGroup(selection)
    private static MethodInfo? _wholeGroupIsSelected;   // static ControlPanelViewModel.WholeGroupIsSelected(group, selection)
    private static MethodInfo? _getEntityCount;         // static ControlPanelViewModel.GetEntityCount(selection)
    private static FieldInfo? _rootGroupWrappers;       // ExpandableFilteredGroup<T>._groups (grid wrapper's root groups)

    public static void Declare(Feature f)
    {
        f.Prefix("Keen.Game2.Client.UI.TerminalScreen.ControlPanel.ControlPanelDropPlanner", "TryResolve",
            typeof(DeepGroupsClient), nameof(TryResolvePrefix));
        f.Postfix(typeof(ControlPanelViewModel), "UpdateGroupingControls", typeof(DeepGroupsClient), nameof(UpdateGroupingControlsPostfix));
        f.Prefix(typeof(ControlPanelViewModel), "AddSelectionToNewGroup", typeof(DeepGroupsClient), nameof(AddSelectionToNewGroupPrefix));
        f.Prefix(typeof(ControlPanelGridWrapper), "GetRevealPathToEntity", typeof(DeepGroupsClient), nameof(GetRevealPathToEntityPrefix));
        f.Prefix(typeof(ControlPanelGridWrapper), "TryGetRevealPathToGroup", typeof(DeepGroupsClient), nameof(TryGetRevealPathToGroupPrefix));

        _dropPlan = f.NeedType("Keen.Game2.Client.UI.TerminalScreen.ControlPanel.DropPlan");
        _dropPlanKind = f.NeedType("Keen.Game2.Client.UI.TerminalScreen.ControlPanel.DropPlanKind");
        foreach (var property in new[] { "Kind", "GridModel", "Destination", "ChildGroup", "BlocksToMove", "GroupsToMove" })
            f.NeedProperty(_dropPlan, property);
        _createGroupAndNotify = f.NeedMethod(typeof(ControlPanelViewModel), "CreateGroupAndNotify") as MethodInfo;
        _updateGroupingControls = f.NeedMethod(typeof(ControlPanelViewModel), "UpdateGroupingControls") as MethodInfo;
        _tryGetEntitiesGroup = f.NeedMethod(typeof(ControlPanelViewModel), "TryGetEntitiesGroup") as MethodInfo;
        _wholeGroupIsSelected = f.NeedMethod(typeof(ControlPanelViewModel), "WholeGroupIsSelected") as MethodInfo;
        _getEntityCount = f.NeedMethod(typeof(ControlPanelViewModel), "GetEntityCount") as MethodInfo;
        _rootGroupWrappers = f.NeedField(typeof(ControlPanelGridWrapper), "_groups");
    }

    // ------------------------------------------------------------------ drop rules

    private enum Kind { Move = 0, CreateNewGroup = 1, MergeGroupWithBlock = 2 }   // DropPlanKind values

    private static bool TryResolvePrefix(IReadOnlyList<IDraggableControlPanelItem> draggedItems, IControlPanelItem target, ref object? __result)
    {
        if (!SessionMode.SinglePlayer)
            return true;
        __result = Resolve(draggedItems, target);
        return false;
    }

    /// <summary>ControlPanelDropPlanner.TryResolve with this plugin's depth rules (see the game's
    /// version for the cases; only the nesting checks differ).</summary>
    private static object? Resolve(IReadOnlyList<IDraggableControlPanelItem> draggedItems, IControlPanelItem target)
    {
        if (target is IDraggableControlPanelItem draggedTarget && draggedItems.Contains(draggedTarget))
            return null;

        var draggedGroups = draggedItems.OfType<ControlPanelGroupWrapper>().ToList();
        List<ControlPanelEntityViewModel> blocks;
        if (draggedGroups.Count == 0)
        {
            blocks = draggedItems.OfType<ControlPanelEntityViewModel>().ToList();
        }
        else
        {
            blocks = draggedItems.OfType<ControlPanelEntityViewModel>()
                .Where(b => !IsInAnyDraggedGroup(b.Model.GroupModel, draggedGroups)).ToList();
            var outermost = draggedGroups.Where(g => !IsInAnyDraggedGroup(g.ParentModel, draggedGroups)).ToList();
            draggedGroups = outermost;
        }
        if (blocks.Count == 0 && draggedGroups.Count == 0)
            return null;

        GridGroup? destination = null;
        ControlPanelEntityViewModel? targetBlock = null;
        ControlPanelGridModel gridModel;
        switch (target)
        {
            case ControlPanelGridWrapper grid:
                gridModel = grid.Model;
                break;
            case ControlPanelGroupWrapper group:
                destination = group.Model.Group;
                gridModel = group.GridModel;
                break;
            case ControlPanelEntityViewModel block:
                targetBlock = block;
                destination = block.Model.GroupModel?.Group;
                gridModel = block.Model.GridModel;
                break;
            default:
                return null;
        }
        if (blocks.Any(b => b.Model.GridModel.EntityId != gridModel.EntityId)
            || draggedGroups.Any(g => g.GridModel.EntityId != gridModel.EntityId))
            return null;

        // One group dropped on a block: the group moves next to the block, then takes the block in.
        if (targetBlock != null && blocks.Count == 0 && draggedGroups.Count == 1)
        {
            var group = draggedGroups[0].Model.Group;
            if (!GroupRules.CanNest(group, destination))
                return null;
            return Plan(Kind.MergeGroupWithBlock, gridModel, destination, null,
                new[] { targetBlock.Model }, new[] { group });
        }

        // Blocks (and at most one group) dropped on a block: a new group around them, next to the block.
        if (targetBlock != null)
        {
            if (draggedGroups.Count > 1)
                return null;
            var child = draggedGroups.FirstOrDefault()?.Model.Group;
            int newDepth = GroupRules.DepthOf(destination) + 1;
            if (newDepth > GroupRules.MaxDepth)
                return null;
            if (child != null)
            {
                if (destination != null && (destination.Id == child.Id || child.ContainsId(destination.Id)))
                    return null;
                if (newDepth + GroupRules.Height(child) > GroupRules.MaxDepth)
                    return null;
            }
            var toGroup = blocks.Select(b => b.Model).Append(targetBlock.Model).ToList();
            return Plan(Kind.CreateNewGroup, gridModel, destination, child, toGroup, Array.Empty<GridGroup>());
        }

        // Dropped on a group or the grid: move into it.
        var movedBlocks = blocks
            .Where(b => b.Model.GroupModel?.Group.Id != destination?.Id)
            .Select(b => b.Model).ToList();
        var movedGroups = draggedGroups
            .Where(g => g.Model.Group.Id != destination?.Id && g.ParentModel?.Group.Id != destination?.Id)
            .Select(g => g.Model.Group).ToList();
        if (movedGroups.Any(g => !GroupRules.CanNest(g, destination)))
            return null;
        if (movedBlocks.Count == 0 && movedGroups.Count == 0)
            return null;
        return Plan(Kind.Move, gridModel, destination, null, movedBlocks, movedGroups);
    }

    private static bool IsInAnyDraggedGroup(ControlPanelGroupModel? group, List<ControlPanelGroupWrapper> draggedGroups)
        => group != null && draggedGroups.Any(w => w.Model.Group.ContainsId(group.Group.Id));

    private static object Plan(Kind kind, ControlPanelGridModel gridModel, GridGroup? destination, GridGroup? child,
        IEnumerable<ControlPanelEntityModel> blocks, IEnumerable<GridGroup> groups)
    {
        var plan = Activator.CreateInstance(_dropPlan!, nonPublic: true)!;
        Set("Kind", Enum.ToObject(_dropPlanKind!, (int)kind));
        Set("GridModel", gridModel);
        Set("Destination", destination);
        Set("ChildGroup", child);
        ((List<ControlPanelEntityModel>)Get("BlocksToMove")!).AddRange(blocks);
        ((List<GridGroup>)Get("GroupsToMove")!).AddRange(groups);
        return plan;

        void Set(string name, object? value) => _dropPlan!.GetProperty(name)!.SetValue(plan, value);
        object? Get(string name) => _dropPlan!.GetProperty(name)!.GetValue(plan);
    }

    // ------------------------------------------------------------------ grouping button

    /// <summary>The game shows "Remove from group" for a partial selection inside a depth-2 group
    /// (it can't nest deeper); below the cap it's "Group" again.</summary>
    private static void UpdateGroupingControlsPostfix(ControlPanelViewModel __instance)
    {
        if (!SessionMode.SinglePlayer || __instance.GroupControlsState != GroupingControlsState.Removing)
            return;
        var selection = __instance.BlockTerminalSelection;
        if (_tryGetEntitiesGroup!.Invoke(null, new object[] { selection }) is not ControlPanelGroupModel group)
            return;
        if ((bool)_wholeGroupIsSelected!.Invoke(null, new object[] { group, selection })!)
            return;
        if ((int)_getEntityCount!.Invoke(null, new object[] { selection })! == 1)
            return;
        if (group.Group.GetDepth() < GroupRules.MaxDepth)
            __instance.GroupControlsState = GroupingControlsState.Grouping;
    }

    /// <summary>The game asserts that the selection is at depth &lt; 2; deeper selections are
    /// grouped here with the same steps (new group inside the first block's group).</summary>
    private static bool AddSelectionToNewGroupPrefix(ControlPanelViewModel __instance)
    {
        if (!SessionMode.SinglePlayer)
            return true;
        bool deep = __instance.BlockTerminalSelection.OfType<ControlPanelEntityViewModel>()
            .Any(b => (b.Model.GroupModel?.Group.GetDepth() ?? 0) >= GroupRules.VanillaMaxDepth);
        if (!deep)
            return true;
        AddSelectionToNewGroup(__instance);
        return false;
    }

    private static async void AddSelectionToNewGroup(ControlPanelViewModel viewModel)
    {
        try
        {
            var blocks = viewModel.BlockTerminalSelection.OfType<ControlPanelEntityViewModel>().Select(b => b.Model).ToList();
            var parent = blocks.FirstOrDefault()?.GroupModel?.Group;
            if (blocks.Count > 0 && GroupRules.DepthOf(parent) < GroupRules.MaxDepth)
            {
                var task = (KTask)_createGroupAndNotify!.Invoke(viewModel,
                    new object[] { blocks, blocks[0].GridModel, parent?.Id ?? default, default(Guid) })!;
                await task;
            }
            _updateGroupingControls!.Invoke(viewModel, null);
        }
        catch (Exception ex)
        {
            Log.Write("Groups: grouping the selection failed: " + Feature.Describe(ex));
        }
    }

    // ------------------------------------------------------------------ reveal paths

    /// <summary>Path of tree items to expand so a block shows: the grid and every group down to the
    /// block's own group.</summary>
    private static bool GetRevealPathToEntityPrefix(ControlPanelGridWrapper __instance, EntityId entityId, List<ITreeItem> path)
    {
        path.Add(__instance);
        var chain = new List<ITreeItem>();
        foreach (var root in RootWrappers(__instance))
        {
            if (FindBlock(root, entityId, chain))
            {
                path.AddRange(chain);
                break;
            }
        }
        return false;
    }

    private static bool FindBlock(ControlPanelGroupWrapper group, EntityId entityId, List<ITreeItem> chain)
    {
        chain.Add(group);
        if (group.Model.BlockIds.Contains(entityId))
            return true;
        foreach (var child in group.FilteredChildren.OfType<ControlPanelGroupWrapper>())
            if (FindBlock(child, entityId, chain))
                return true;
        chain.RemoveAt(chain.Count - 1);
        return false;
    }

    /// <summary>Finds a group's wrapper at any level; the path gets the grid and the group's ancestors.</summary>
    private static bool TryGetRevealPathToGroupPrefix(ControlPanelGridWrapper __instance, Guid groupId, List<ITreeItem> path,
        ref ControlPanelGroupWrapper? __result)
    {
        __result = null;
        var chain = new List<ITreeItem> { __instance };
        foreach (var root in RootWrappers(__instance))
        {
            var found = FindGroup(root, groupId, chain);
            if (found != null)
            {
                path.AddRange(chain);
                __result = found;
                break;
            }
        }
        return false;
    }

    private static ControlPanelGroupWrapper? FindGroup(ControlPanelGroupWrapper group, Guid groupId, List<ITreeItem> chain)
    {
        if (group.Model.Group.Id == groupId)
            return group;
        chain.Add(group);
        foreach (var child in group.FilteredChildren.OfType<ControlPanelGroupWrapper>())
        {
            var found = FindGroup(child, groupId, chain);
            if (found != null)
                return found;
        }
        chain.RemoveAt(chain.Count - 1);
        return null;
    }

    private static IEnumerable<ControlPanelGroupWrapper> RootWrappers(ControlPanelGridWrapper grid)
        => _rootGroupWrappers!.GetValue(grid) as AvaloniaList<ControlPanelGroupWrapper> ?? Enumerable.Empty<ControlPanelGroupWrapper>();
}
