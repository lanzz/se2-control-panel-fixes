using System.Reflection;
using Keen.Game2.Client.UI.Library;
using Keen.Game2.Client.UI.Library.Dialogs.OneOptionDialog;
using Keen.Game2.Game.RuntimeSystems.GameSessions;
using Keen.Game2.Simulation;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Services.GameSessions;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Localization;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2ControlPanelFixes.Game;

/// <summary>
/// Hosting guard for deeper Control Panel groups. Everything here is needed before the plugin may
/// let anyone nest groups deeper than the game's 2 levels:
///
/// 1. SESSION MODE. GameSessionHostComponent.Init tells whether this local world is single player
///    (Private) or joinable (game started with -enableMultiplayer); its Destroy clears it, and so
///    does the start of every world load, which covers joining a remote game (no local host).
///    See <see cref="SessionMode"/>.
///
/// 2. LOAD FIX. Saves store the group tree as nested SubGroups lists. The game's
///    CubeGridGroupsComponent.Init re-links ParentGroup only for the 2nd level, and Depth isn't
///    saved (it's derived from ParentGroup), so deeper groups would load parentless with Depth 1.
///    A postfix re-links every level. At vanilla depth this changes nothing.
///
/// 3. REFUSING TO HOST. With -enableMultiplayer on, groups deeper than 2 levels are recorded as the
///    server spawns the grids, the session is switched to Private (nobody can join), and the
///    server's save loader is made to fail right after spawning, before the world is marked ready
///    to simulate - the same way a missing save fails. A TaskCanceledException makes
///    LoadGameAsync return to the main menu without its own error dialog; Tick then shows ours.
///    How the load is made to fail is explained in <see cref="Declare"/>.
/// </summary>
internal static class DeepGroupsGuard
{
    private const int ListedGroups = 5;

    private static FieldInfo? _hostedSessionTask;   // GameSessionHostComponent._hostedGameSessionTask
    private static MethodBase? _getSharedUI;        // GameAppComponent.GetSharedUI()
    private static FieldInfo? _trState, _trThis;                // GameAppComponent.<TransitionToGame>d__N
    private static FieldInfo? _sdState;                         // WorldSessionComponent.<SetDisplayName>d__N
    private static Keen.VRage.Library.Threading.TaskCompletionSource? _gate;   // see Declare
    private static FieldInfo? _isTransitioning;                 // GameAppComponent._isTransitioning (AtomicFlag)
    private static WeakReference<object>? _app;                 // the GameAppComponent running the current load
    private static List<string>? _pendingLines;                 // refusal to show once back in the main menu

    private readonly record struct TooDeep(Entity Grid, string Path);

    private static readonly object Lock = new();
    private static readonly List<TooDeep> Found = new();
    private static readonly HashSet<Guid> Seen = new();
    private static bool _joiningClosed;

    public static void Declare(Feature f)
    {
        f.Postfix(typeof(GameSessionHostComponent), "Init", typeof(DeepGroupsGuard), nameof(HostInitPostfix),
            args: new[] { typeof(GameSessionHostComponentObjectBuilder) });
        f.Postfix(typeof(GameSessionHostComponent), "Destroy", typeof(DeepGroupsGuard), nameof(HostDestroyPostfix));
        // How a hosted world with deep groups is refused, cleanly, before the world runs:
        // - GameAppComponent.TransitionToGame's first step marks the start of a load;
        // - CubeGridGroupsComponent.Init (below) records deep groups as the server spawns the grids;
        // - WorldSessionComponent.LoadWorldSession first collects a task from each save-game
        //   listener, then spawns every grid, then starts SetDisplayName, and last awaits the
        //   listeners' tasks - inside its own try/finally, before the session is marked ready for
        //   simulation. With -enableMultiplayer on, the asset journal listener's task is made to
        //   also wait on a gate; SetDisplayName's first step (grids spawned) opens the gate, or
        //   fails it when deep groups were found. The game's own await then throws, and the failure
        //   travels like its "Save does not exist": the server entity (with the spawned grids) is
        //   destroyed and LoadGameAsync returns to the main menu (no dialog of its own for a
        //   TaskCanceledException). Tick then shows ours.
        //   (Failing a state machine's task from a patch doesn't work here: the world loads
        //   without ever suspending, the game creates a method's task only once it suspends, and
        //   state machines are structs we only get a copy of.)
        // Async methods' entry stubs are tiny and the precompiled game inlines them into their
        // callers, even across DLLs, so patches on them never run: these hook state machines
        // (whose MoveNext has exception handling and is never inlined).
        var app = f.NeedType("Keen.Game2.GameAppComponent");
        var transition = StateMachine(f, app, "TransitionToGame");
        if (transition != null)
        {
            _trState = f.NeedField(transition, "<>1__state");
            _trThis = f.NeedField(transition, "<>4__this");
            f.Prefix(transition, "MoveNext", typeof(DeepGroupsGuard), nameof(TransitionMoveNextPrefix));
        }
        var world = f.NeedType("Keen.Game2.Game.SessionComponents.WorldSessionComponent");
        var setName = StateMachine(f, world, "SetDisplayName");
        if (setName != null)
        {
            _sdState = f.NeedField(setName, "<>1__state");
            f.Prefix(setName, "MoveNext", typeof(DeepGroupsGuard), nameof(SetDisplayNameMoveNextPrefix));
        }
        f.Postfix("Keen.Game2.Simulation.RuntimeSystems.Saves.AssetJournalSaveComponent",
            "Keen.Game2.Simulation.RuntimeSystems.Saves.IWorldSessionSaveGameListener.OnGameLoading",
            typeof(DeepGroupsGuard), nameof(OnGameLoadingPostfix));
        f.Postfix(typeof(CubeGridGroupsComponent), "Init", typeof(DeepGroupsGuard), nameof(GroupsInitPostfix));
        // The save loader's check for this component rejects any group nested more than 2 levels,
        // and the error makes it drop the WHOLE GRID from the world. It checks nothing else.
        f.Prefix("Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeGridGroupsComponentValidator", "Validate",
            typeof(DeepGroupsGuard), nameof(ValidatePrefix));

        _hostedSessionTask = f.NeedField(typeof(GameSessionHostComponent), "_hostedGameSessionTask");
        _getSharedUI = f.NeedMethod("Keen.Game2.GameAppComponent", "GetSharedUI");
        _isTransitioning = f.NeedField("Keen.Game2.GameAppComponent", "_isTransitioning");
    }

    // ------------------------------------------------------------------ session mode

    private static void HostInitPostfix(GameSessionHostComponent __instance, GameSessionHostComponentObjectBuilder ob)
    {
        SessionMode.HostCreated(__instance, ob.SessionType);
        Log.Write(SessionMode.SinglePlayer
            ? "Groups: single player session - groups may nest up to " + GroupRules.MaxDepth + " levels."
            : $"Groups: joinable session ({ob.SessionType}) - the game's 2-level group limit applies.");
    }

    private static void HostDestroyPostfix(GameSessionHostComponent __instance) => SessionMode.HostDestroyed(__instance);

    private static Type? StateMachine(Feature f, Type? owner, string method)
    {
        var type = owner?.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)
            .FirstOrDefault(t => t.Name.StartsWith("<" + method + ">d__", StringComparison.Ordinal));
        f.Need($"{owner?.Name}.{method} state machine", () => type != null);
        return type;
    }

    /// <summary>GameAppComponent.TransitionToGame: only its first step runs at state -1 (resumed
    /// steps carry their await's number) - a new load starts.</summary>
    private static void TransitionMoveNextPrefix(object __instance)
    {
        if ((int)_trState!.GetValue(__instance)! != -1)
            return;
        StartOfLoad();
        if (_trThis!.GetValue(__instance) is { } app)
            _app = new WeakReference<object>(app);
    }

    /// <summary>The asset journal's part of loading a save. In a joinable game its task also waits
    /// on the gate, which <see cref="SetDisplayNameMoveNextPrefix"/> resolves.</summary>
    private static void OnGameLoadingPostfix(ref Keen.VRage.Library.Threading.Task __result)
    {
        if (!GameFeatureConfig.MultiplayerEnabled)
            return;
        _gate?.TrySetResult();
        var gate = new Keen.VRage.Library.Threading.TaskCompletionSource("ControlPanelFixes host guard");
        _gate = gate;
        __result = Keen.VRage.Library.Threading.Task.AwaitAll(__result, gate.Task);
    }

    /// <summary>WorldSessionComponent.SetDisplayName, first step: while a save loads, every grid has
    /// spawned by now and the save-game listeners haven't been awaited yet.</summary>
    private static void SetDisplayNameMoveNextPrefix(object __instance)
    {
        if ((int)_sdState!.GetValue(__instance)! != -1 || _gate is not { } gate)
            return;
        _gate = null;
        List<string> lines;
        lock (Lock)
            lines = Found.Select(t => GridName(t.Grid) + ": " + t.Path).ToList();
        if (lines.Count == 0)
        {
            gate.TrySetResult();
            return;
        }
        Log.Write($"Groups: refusing to host - {lines.Count} group(s) nested deeper than 2 levels:");
        foreach (var line in lines)
            Log.Write("   " + line);
        _pendingLines = lines;
        gate.TrySetException(new TaskCanceledException("Control Panel Fixes: this world has groups nested deeper than multiplayer allows."));
    }

    /// <summary>Engine thread, 1 Hz: once the failed load is back in the main menu, explains why.</summary>
    public static void Tick()
    {
        if (_pendingLines is not { } lines || _app == null || !_app.TryGetTarget(out var app) || IsTransitioning(app))
            return;
        _pendingLines = null;
        try
        {
            ShowRefusal(app, lines);
        }
        catch (Exception ex)
        {
            Log.Write("Groups: couldn't show the hosting refusal dialog: " + Feature.Describe(ex));
        }
    }

    private static bool IsTransitioning(object app)
        => _isTransitioning!.GetValue(app) is Keen.VRage.Library.Threading.AtomicFlag flag && flag.IsSet;

    private static void StartOfLoad()
    {
        _pendingLines = null;
        _gate?.TrySetResult();   // a gate left from a load that failed before it was resolved
        _gate = null;
        SessionMode.Reset();
        lock (Lock)
        {
            Found.Clear();
            Seen.Clear();
            _joiningClosed = false;
        }
    }

    // ------------------------------------------------------------------ load fix + detection

    private static void GroupsInitPostfix(CubeGridGroupsComponent __instance)
    {
        foreach (var root in __instance.RootGroups)
            LinkSubGroups(root);

        if (!SessionMode.HostedJoinable && !GameFeatureConfig.MultiplayerEnabled)
            return;
        foreach (var root in __instance.RootGroups)
            CollectTooDeep(__instance.Entity, root);
    }

    /// <summary>Sets ParentGroup (and with it Depth) at every level below <paramref name="parent"/>.</summary>
    private static void LinkSubGroups(GridGroup parent)
    {
        foreach (var sub in parent.SubGroups)
        {
            sub.ParentGroup = parent;
            if (sub.Id == default)
                sub.Id = Guid.NewGuid();
            LinkSubGroups(sub);
        }
    }

    /// <summary>Records the top-most groups that are deeper than the game allows (moving those up
    /// fixes everything below them).</summary>
    private static void CollectTooDeep(Entity grid, GridGroup group)
    {
        if (group.GetDepth() > GroupRules.VanillaMaxDepth)
        {
            bool first;
            lock (Lock)
            {
                if (!Seen.Add(group.Id))
                    return;
                Found.Add(new TooDeep(grid, PathOf(group)));
                first = !_joiningClosed;
                _joiningClosed = true;
            }
            if (first && SessionMode.Host is { } host)
                CloseJoining(host);
            return;
        }
        foreach (var sub in group.SubGroups)
            CollectTooDeep(grid, sub);
    }

    private static string PathOf(GridGroup group)
    {
        var names = new List<string>();
        for (var g = group; g != null; g = g.ParentGroup)
            names.Add(g.DisplayName ?? "?");
        names.Reverse();
        return string.Join(" > ", names);
    }

    /// <summary>Skips the save loader's 2-level check (its only check), so a grid with deeper groups
    /// loads instead of being deleted. Always, not just in single player: deleting the grid is never
    /// the better outcome, and a hosted world with deep groups is refused by this guard anyway.</summary>
    private static bool ValidatePrefix()
    {
        if (!_loggedValidation)
        {
            _loggedValidation = true;
            Log.Write("Groups: skipping the save loader's 2-level group check (it would delete grids with deeper groups).");
        }
        return false;
    }

    private static bool _loggedValidation;

    /// <summary>Makes the hosted session non-joinable while the refusal is pending.</summary>
    private static async void CloseJoining(GameSessionHostComponent host)
    {
        try
        {
            var task = (Keen.VRage.Library.Threading.Task<IHostedGameSession>)_hostedSessionTask!.GetValue(host)!;
            var session = await task;
            session.SetJoinableType(JoinableSessionType.Private);
            Log.Write("Groups: this world has groups deeper than 2 levels - the session was made private (nobody can join).");
        }
        catch (Exception ex)
        {
            Log.Write("Groups: couldn't make the session private: " + Feature.Describe(ex));
        }
    }

    // ------------------------------------------------------------------ refusal

    /// <summary>Shows the refusal over the main menu; OK or Escape closes it.</summary>
    private static void ShowRefusal(object app, List<string> lines)
    {
        if (_getSharedUI!.Invoke(app, null) is not SharedUIComponent ui)
        {
            Log.Write("Groups: no UI to show the hosting refusal on.");
            return;
        }

        var listed = lines.Take(ListedGroups).Select(l => "- " + l).ToList();
        if (lines.Count > ListedGroups)
            listed.Add($"...and {lines.Count - ListedGroups} more");
        string body =
            "This world has block groups nested more than 2 levels deep. The Control Panel Fixes plugin " +
            "allows that in single player, but a multiplayer session needs the game's normal limit of 2 levels.\n\n" +
            "Too deep:\n" + string.Join("\n", listed) + "\n\n" +
            "Load this world without -enableMultiplayer, or move these groups up to 2 levels first.";

        var definition = new OneOptionDialogDefinition();
        definition.Init(new OneOptionDialogDefinitionObjectBuilder
        {
            Title = Text("This world can't be hosted"),
            Content = Text(body),
            ConfirmOption = Text("OK"),
        });

        ui.CloseLoadingTransitionScreenIfNeeded();
        IDisposable? shown = null;
        bool done = false;
        void Close()
        {
            if (done)
                return;
            done = true;
            try { shown?.Dispose(); }
            catch (Exception ex) { Log.Write("Groups: closing the refusal dialog failed: " + Feature.Describe(ex)); }
        }
        var dialog = new OneOptionDialogViewModel(definition) { ConfirmAction = Close, EscapeAction = Close };
        shown = ui.ShowDialog(dialog);
    }

    /// <summary>Plain text as a LocKey: a key missing from the language files displays as itself.
    /// Braces would be read as format placeholders, so they're replaced.</summary>
    private static LocKey Text(string text) =>
        new() { TextId = StringId.Get(text.Replace('{', '(').Replace('}', ')')) };

    private static string GridName(Entity grid)
    {
        try
        {
            string? name = grid.TryGet<CubeGridComponent>()?.DisplayName.EvaluateText();
            return string.IsNullOrWhiteSpace(name) ? "Unnamed grid" : name!;
        }
        catch
        {
            return "Unnamed grid";
        }
    }
}
