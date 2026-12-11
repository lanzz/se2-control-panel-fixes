using System.Reflection;
using Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Localization;
using Keen.VRage.Multiplayer;
using Keen.VRage.Multiplayer.NetworkStories;
using Keen.VRage.Multiplayer.SecureIds;
using SE2Core;

namespace SE2ControlPanelFixes.Game;

/// <summary>
/// Server half of deeper Control Panel groups (single player: the server runs in this process).
///
/// HOW A GROUP REQUEST RUNS. StreamedControlPanelSessionComponent.RequestCreateNewGroup /
/// RequestMoveGroup are `async NetworkStory` methods: the client calls them, `await MoveTo.Server()`
/// hands the suspended state machine to the server (in process: the same boxed struct), and the
/// server resumes it with MoveNext() on its tick - with the client's model references already
/// translated to the server's. The code after the await checks the depth rules inline (parent must
/// be a top-level group, moved group must have no subgroups) and then edits the grid's
/// CubeGridGroupsComponent. The client learns about the change through replication.
///
/// TAKEOVER. Those checks can't be patched (they're inline in the generated MoveNext). Instead a
/// prefix on that MoveNext, on the server leg only (state 0), in single player only, and only when
/// the game's rules would refuse, applies this plugin's rules itself and finishes the story through
/// its own builder (SetResult) - so the reply still travels back through the game's transport,
/// after the replicated changes, exactly like a normal request. Requests the game accepts run
/// untouched.
///
/// The state machines are structs; Harmony passes the prefix a boxed copy. Reading the arguments
/// from the copy is fine, and the builder is a class, so finishing the story through it works.
///
/// KEEPING THE SERVER CONSISTENT. GridGroup.Depth isn't saved and the ParentGroup setter only
/// updates the moved group's own Depth; the game never moves a group that has subgroups, but this
/// plugin does, so every move re-links the whole subtree. The server's Control Panel model sync
/// (signal handlers -> TryGetGroupModel, TryRemoveGroupModel) only searches 2 levels; both are
/// replaced with recursive versions.
/// </summary>
internal static class DeepGroupsServer
{
    // <RequestMoveGroup>d__N / <RequestCreateNewGroup>d__N state machine fields
    private static FieldInfo? _mvState, _mvBuilder, _mvThis, _mvContext, _mvGrid, _mvGroupId, _mvParentId, _mvAwaiter;
    private static FieldInfo? _crState, _crBuilder, _crThis, _crContext, _crGrid, _crBlocks, _crParentId, _crChildId, _crAwaiter;
    private static FieldInfo? _serverRequestResult;   // ServerRequest.Result (the server's ReplicationEventContext)
    private static MethodInfo? _asEntity;              // StreamedBaseSessionComponent.AsEntity(EntityId, object, ReplicationEventContext?)
    private static FieldInfo? _configuration;          // StreamedControlPanelSessionComponent._configuration
    private static MethodInfo? _onGroupMoved;          // CubeGridGroupsComponent.OnGroupMoved(GridGroup, GridGroup?) - raises the signal
    private static bool _loggedTakeover;

    public static void Declare(Feature f)
    {
        var component = typeof(StreamedControlPanelSessionComponent);
        var move = StateMachine(f, component, "RequestMoveGroup");
        var create = StateMachine(f, component, "RequestCreateNewGroup");
        if (move != null)
        {
            f.Prefix(move, "MoveNext", typeof(DeepGroupsServer), nameof(MoveGroupMoveNextPrefix));
            _mvState = f.NeedField(move, "<>1__state");
            _mvBuilder = f.NeedField(move, "<>t__builder");
            _mvThis = f.NeedField(move, "<>4__this");
            _mvContext = f.NeedField(move, "context");
            _mvGrid = f.NeedField(move, "gridModel");
            _mvGroupId = f.NeedField(move, "groupId");
            _mvParentId = f.NeedField(move, "newParentId");
            _mvAwaiter = f.NeedField(move, "<>u__1");
        }
        if (create != null)
        {
            f.Prefix(create, "MoveNext", typeof(DeepGroupsServer), nameof(CreateGroupMoveNextPrefix));
            _crState = f.NeedField(create, "<>1__state");
            _crBuilder = f.NeedField(create, "<>t__builder");
            _crThis = f.NeedField(create, "<>4__this");
            _crContext = f.NeedField(create, "context");
            _crGrid = f.NeedField(create, "gridModel");
            _crBlocks = f.NeedField(create, "blockModels");
            _crParentId = f.NeedField(create, "parentGroupId");
            _crChildId = f.NeedField(create, "childGroupId");
            _crAwaiter = f.NeedField(create, "<>u__1");
        }
        _serverRequestResult = f.NeedField(typeof(ServerRequest), "Result");
        _asEntity = f.NeedMethod("Keen.Game2.Simulation.StreamedUI.StreamedBaseSessionComponent", "AsEntity") as MethodInfo;
        _configuration = f.NeedField(component, "_configuration");
        _onGroupMoved = f.NeedMethod(typeof(CubeGridGroupsComponent), "OnGroupMoved") as MethodInfo;

        f.Prefix(component, "TryGetGroupModel", typeof(DeepGroupsServer), nameof(TryGetGroupModelPrefix));
        f.Prefix(component, "TryRemoveGroupModel", typeof(DeepGroupsServer), nameof(TryRemoveGroupModelPrefix));
        f.Postfix(typeof(CubeGridGroupsComponent), "MoveGroupToGroup", typeof(DeepGroupsServer), nameof(MoveGroupToGroupPostfix));
    }

    /// <summary>The compiler-generated state machine of an async method (named "&lt;Method&gt;d__N").</summary>
    private static Type? StateMachine(Feature f, Type owner, string method)
    {
        var type = owner.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)
            .FirstOrDefault(t => t.Name.StartsWith("<" + method + ">d__", StringComparison.Ordinal));
        f.Need($"{owner.Name}.{method} state machine", () => type != null);
        return type;
    }

    // ------------------------------------------------------------------ request takeover

    /// <summary>Once the plugin has decided to answer a request itself it must always answer it:
    /// a skipped original with no SetResult would leave the client's await hanging forever.</summary>
    private static bool MoveGroupMoveNextPrefix(object __instance)
    {
        bool takenOver = false;
        try
        {
            return MoveGroup(__instance, ref takenOver);
        }
        catch (Exception ex)
        {
            return Failed("move", ex, takenOver, () => ((NetworkStoryMethodBuilder)_mvBuilder!.GetValue(__instance)!).SetResult());
        }
    }

    private static bool CreateGroupMoveNextPrefix(object __instance)
    {
        bool takenOver = false;
        try
        {
            return CreateGroup(__instance, ref takenOver);
        }
        catch (Exception ex)
        {
            return Failed("create", ex, takenOver, () => ((NetworkStoryMethodBuilder<bool>)_crBuilder!.GetValue(__instance)!).SetResult(false));
        }
    }

    /// <summary>Before the takeover: let the game's code run as is. After: answer the request (as
    /// "nothing done") so the client doesn't wait forever.</summary>
    private static bool Failed(string what, Exception ex, bool takenOver, Action answer)
    {
        Log.Write($"Groups: deep group {what} failed: " + Feature.Describe(ex));
        if (!takenOver)
            return true;
        try { answer(); }
        catch (Exception inner) { Log.Write("Groups: couldn't answer the request either: " + Feature.Describe(inner)); }
        return false;
    }

    private static bool MoveGroup(object __instance, ref bool takenOver)
    {
        if (!SessionMode.SinglePlayer || (int)_mvState!.GetValue(__instance)! != 0)
            return true;   // multiplayer, or the client leg: the game's code as is

        var self = (StreamedControlPanelSessionComponent)_mvThis!.GetValue(__instance)!;
        var context = (ControlPanelListModel)_mvContext!.GetValue(__instance)!;
        var gridModel = (ControlPanelGridModel)_mvGrid!.GetValue(__instance)!;
        var groupId = (Guid)_mvGroupId!.GetValue(__instance)!;
        var newParentId = (Guid)_mvParentId!.GetValue(__instance)!;
        if (newParentId == default)
            return true;   // to the grid root: the game allows it (the MoveGroupToGroup postfix fixes depths)

        var groups = GroupsOf(self, gridModel.EntityId, context, RequestContext(_mvAwaiter!, __instance));
        var group = groups?.TryGetGroupById(groupId);
        var parent = groups?.TryGetGroupById(newParentId);
        if (groups == null || group == null || parent == null)
            return true;   // let the game handle (and report) the odd cases

        bool gameAllows = !group.IsGroupInGroup(parent) && parent.ParentGroup == null && group.SubGroups.Count <= 0;
        if (gameAllows)
            return true;

        takenOver = true;
        if (GroupRules.CanNest(group, parent))
            GroupOps.Move(groups, group, parent);
        LogTakeover();
        ((NetworkStoryMethodBuilder)_mvBuilder!.GetValue(__instance)!).SetResult();
        return false;
    }

    private static bool CreateGroup(object __instance, ref bool takenOver)
    {
        if (!SessionMode.SinglePlayer || (int)_crState!.GetValue(__instance)! != 0)
            return true;

        var self = (StreamedControlPanelSessionComponent)_crThis!.GetValue(__instance)!;
        var context = (ControlPanelListModel)_crContext!.GetValue(__instance)!;
        var gridModel = (ControlPanelGridModel)_crGrid!.GetValue(__instance)!;
        var blockModels = (List<ControlPanelEntityModel>)_crBlocks!.GetValue(__instance)!;
        var parentId = (Guid)_crParentId!.GetValue(__instance)!;
        var childId = (Guid)_crChildId!.GetValue(__instance)!;
        if (blockModels.Count == 0)
            return true;

        var request = RequestContext(_crAwaiter!, __instance);
        var groups = GroupsOf(self, gridModel.EntityId, context, request);
        if (groups == null)
            return true;
        var parent = parentId != default ? groups.TryGetGroupById(parentId) : null;
        var child = childId != default ? groups.TryGetGroupById(childId) : null;
        if ((parentId != default && parent == null) || (childId != default && child == null))
            return true;

        bool gameAllows = !(parent != null && child != null)
                          && (parent == null || parent.ParentGroup == null)
                          && (child == null || child.SubGroups.Count == 0);
        if (gameAllows)
            return true;

        takenOver = true;
        bool created = false;
        int newDepth = GroupRules.DepthOf(parent) + 1;
        bool fits = newDepth <= GroupRules.MaxDepth
                    && (child == null || (newDepth + GroupRules.Height(child) <= GroupRules.MaxDepth
                                          && (parent == null || !child.IsGroupInGroup(parent))));
        if (fits)
        {
            var blocks = blockModels
                .Select(m => AsEntity(self, m.EntityId, context, request))
                .Where(e => e != null)
                .Cast<Entity>()
                .ToList();
            created = GroupOps.Create(groups, blocks, parent, child, DefaultGroupName(self));
        }
        LogTakeover();
        ((NetworkStoryMethodBuilder<bool>)_crBuilder!.GetValue(__instance)!).SetResult(created);
        return false;
    }

    private static ReplicationEventContext? RequestContext(FieldInfo awaiterField, object stateMachine)
    {
        object? awaiter = awaiterField.GetValue(stateMachine);
        return awaiter == null ? null : _serverRequestResult!.GetValue(awaiter) as ReplicationEventContext;
    }

    private static Entity? AsEntity(StreamedControlPanelSessionComponent self, EntityId id, object context, ReplicationEventContext? request)
        => _asEntity!.Invoke(self, new object?[] { id, context, request }) as Entity;

    private static CubeGridGroupsComponent? GroupsOf(StreamedControlPanelSessionComponent self, EntityId gridId, object context, ReplicationEventContext? request)
        => AsEntity(self, gridId, context, request)?.TryGet<CubeGridGroupsComponent>();

    private static string DefaultGroupName(StreamedControlPanelSessionComponent self)
    {
        object? configuration = _configuration!.GetValue(self);
        object? key = configuration?.GetType().GetProperty("DefaultGroupName")?.GetValue(configuration)
                      ?? configuration?.GetType().GetField("DefaultGroupName")?.GetValue(configuration);
        return key is LocKey loc ? loc.EvaluateText() : "Group";
    }

    private static void LogTakeover()
    {
        if (_loggedTakeover)
            return;
        _loggedTakeover = true;
        Log.Write("Groups: handled a group request deeper than the game allows (server takeover works).");
    }

    // ------------------------------------------------------------------ group operations

    /// <summary>Group edits the game can't do (deeper than 2 levels), built from the game's own
    /// CubeGridGroupsComponent operations so its bookkeeping and change signals stay intact.</summary>
    internal static class GroupOps
    {
        /// <summary>CubeGridGroupsComponent.MoveGroupToGroup without the "no subgroups" / "parent must be
        /// top-level" asserts, plus re-linking the moved subtree so every Depth is right.</summary>
        public static void Move(CubeGridGroupsComponent groups, GridGroup group, GridGroup? newParent)
        {
            if (group.ParentGroup == newParent)
                return;
            var oldParent = group.ParentGroup;
            bool removed = oldParent != null ? oldParent.SubGroups.Remove(group) : groups.RootGroups.Remove(group);
            if (!removed)
            {
                Log.Write($"Groups: '{group.DisplayName}' wasn't found under its parent - move skipped.");
                return;
            }
            group.ParentGroup = newParent;
            if (newParent == null)
                groups.RootGroups.Add(group);
            else
                newParent.SubGroups.Add(group);
            RelinkSubtree(group);
            _onGroupMoved!.Invoke(groups, new object?[] { group, oldParent });
            if (oldParent != null && IsEmpty(oldParent))
                groups.RemoveGroup(oldParent);
        }

        /// <summary>The server half of RequestCreateNewGroup with any parent depth, and with a parent
        /// and a child group at once (the game only nests a child into a new top-level group).</summary>
        public static bool Create(CubeGridGroupsComponent groups, List<Entity> blocks, GridGroup? parent, GridGroup? child, string defaultName)
        {
            int number = (parent != null ? parent.SubGroups.Count : groups.RootGroups.Count) + 1;
            var created = new GridGroup
            {
                ParentGroup = parent,
                DisplayName = $"{defaultName} {number}",
                Blocks = new List<Entity>(),
            };
            // As in the game: a block that already sits in the parent group stays put until the
            // others have moved, so popping it out can't empty (and remove) the parent first.
            var keep = parent != null ? blocks.FirstOrDefault(b => parent.Blocks.Contains(b)) : null;
            foreach (var block in blocks)
            {
                if (block == keep)
                    continue;
                groups.PopOutOfGroups(block);
                created.Blocks.Add(block);
            }
            if (keep != null && created.Blocks.Count == 0)
            {
                groups.PopOutOfGroups(keep);
                created.Blocks.Add(keep);
                keep = null;
            }
            if (created.Blocks.Count == 0)
                return false;
            if (parent != null && groups.TryGetGroupById(parent.Id) == null)
                return false;
            groups.AddNewGroup(created);
            if (keep != null)
            {
                groups.PopOutOfGroups(keep);
                groups.AddToGroup(keep, created);
            }
            if (child != null)
                Move(groups, child, created);
            return true;
        }

        private static bool IsEmpty(GridGroup group) => group.Blocks.Count == 0 && group.SubGroups.Count == 0;
    }

    /// <summary>Sets ParentGroup (and with it Depth) for every group below <paramref name="group"/>.</summary>
    internal static void RelinkSubtree(GridGroup group)
    {
        foreach (var sub in group.SubGroups)
        {
            sub.ParentGroup = group;
            RelinkSubtree(sub);
        }
    }

    /// <summary>The game's own moves (e.g. a group with subgroups moved to the grid root) update only
    /// the moved group's Depth; fix the rest of the subtree.</summary>
    private static void MoveGroupToGroupPostfix(GridGroup group, bool __result)
    {
        if (__result)
            RelinkSubtree(group);
    }

    // ------------------------------------------------------------------ model sync (server)

    /// <summary>Replaces the 2-level search with a breadth-first search of every level.</summary>
    private static bool TryGetGroupModelPrefix(ControlPanelGridModel gridModel, Func<ControlPanelGroupModel, bool> condition,
        ref ControlPanelGroupModel? __result)
    {
        if (!SessionMode.SinglePlayer)
            return true;
        __result = null;
        var level = gridModel.RootGroups.ToList();
        while (level.Count > 0 && __result == null)
        {
            __result = level.FirstOrDefault(condition);
            level = level.SelectMany(g => g.SubGroups).ToList();
        }
        return false;
    }

    /// <summary>Replaces the 2-level removal with one that finds the group model at any level
    /// (the game only removes empty groups, which have no subgroups).</summary>
    private static bool TryRemoveGroupModelPrefix(ControlPanelGridModel gridModel, ControlPanelListModel controlPanelModel,
        GridGroup removedGroup, ref bool __result)
    {
        if (!SessionMode.SinglePlayer)
            return true;
        __result = RemoveFrom(gridModel.RootGroups);
        if (__result)
            RemoveFromList(controlPanelModel.Groups);
        return false;

        bool RemoveFrom(IList<ControlPanelGroupModel> list)
        {
            if (RemoveFromList(list))
                return true;
            foreach (var model in list)
                if (RemoveFrom(model.SubGroups))
                    return true;
            return false;
        }

        bool RemoveFromList(IList<ControlPanelGroupModel> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Group != removedGroup)
                    continue;
                (list[i] as IDisposable)?.Dispose();
                list.RemoveAt(i);
                return true;
            }
            return false;
        }
    }
}
