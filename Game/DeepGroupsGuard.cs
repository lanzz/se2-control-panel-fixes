using System.Reflection;
using Keen.Game2.Client.UI.Library;
using Keen.Game2.Client.UI.Library.Dialogs.OneOptionDialog;
using Keen.Game2.Game.RuntimeSystems.GameSessions;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Services.GameSessions;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Localization;
using Keen.VRage.Library.Utils;
using SE2Core;
using KTask = Keen.VRage.Library.Threading.Task;

namespace SE2ControlPanelFixes.Game;

/// <summary>
/// Hosting guard for deeper Control Panel groups. Everything here is needed before the plugin may
/// let anyone nest groups deeper than the game's 2 levels:
///
/// 1. SESSION MODE. GameSessionHostComponent.Init tells whether this local world is single player
///    (Private) or joinable (game started with -enableMultiplayer); its Destroy, and the start of
///    every world load (GameAppComponent.TransitionToGame), clear it. See <see cref="SessionMode"/>.
///
/// 2. LOAD FIX. Saves store the group tree as nested SubGroups lists. The game's
///    CubeGridGroupsComponent.Init re-links ParentGroup only for the 2nd level, and Depth isn't
///    saved (it's derived from ParentGroup), so deeper groups would load parentless with Depth 1.
///    A postfix re-links every level. At vanilla depth this changes nothing.
///
/// 3. REFUSING TO HOST. If a joinable world contains groups deeper than 2 levels, the session is
///    switched to Private at once (closing the join window), and when TransitionToGame has
///    finished building the world, a dialog explains the problem; after it is dismissed a
///    TaskCanceledException aborts the load. The game's LoadGameAsync treats a cancellation as a
///    failed load without showing its own error dialog and returns to the main menu.
/// </summary>
internal static class DeepGroupsGuard
{
    private const int ListedGroups = 5;

    private static FieldInfo? _hostedSessionTask;   // GameSessionHostComponent._hostedGameSessionTask
    private static MethodBase? _getSharedUI;        // GameAppComponent.GetSharedUI()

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
        f.Prefix("Keen.Game2.GameAppComponent", "TransitionToGame", typeof(DeepGroupsGuard), nameof(TransitionPrefix));
        f.Postfix("Keen.Game2.GameAppComponent", "TransitionToGame", typeof(DeepGroupsGuard), nameof(TransitionPostfix));
        f.Postfix(typeof(CubeGridGroupsComponent), "Init", typeof(DeepGroupsGuard), nameof(GroupsInitPostfix));
        // The save loader's check for this component rejects any group nested more than 2 levels,
        // and the error makes it drop the WHOLE GRID from the world. It checks nothing else.
        f.Prefix("Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeGridGroupsComponentValidator", "Validate",
            typeof(DeepGroupsGuard), nameof(ValidatePrefix));

        _hostedSessionTask = f.NeedField(typeof(GameSessionHostComponent), "_hostedGameSessionTask");
        _getSharedUI = f.NeedMethod("Keen.Game2.GameAppComponent", "GetSharedUI");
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

    private static void TransitionPrefix()
    {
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

        if (!SessionMode.HostedJoinable)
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

    private static void TransitionPostfix(object __instance, ref KTask __result)
    {
        if (Hooks.DeepGuard.On)
            __result = Guard(__instance, __result);
    }

    private static async KTask Guard(object app, KTask load)
    {
        await load;

        try
        {
            List<TooDeep> found;
            lock (Lock)
                found = Found.ToList();
            if (found.Count == 0 || !SessionMode.HostedJoinable)
                return;

            var lines = found.Select(d => $"{SafeGridName(d.Grid)}: {d.Path}").ToList();
            Log.Write($"Groups: refusing to host - {lines.Count} group(s) nested deeper than 2 levels:");
            foreach (var line in lines)
                Log.Write("   " + line);
            await ShowRefusal(app, lines);
        }
        catch (Exception ex)
        {
            // Still refuse: the world is known to have deep groups at this point.
            Log.Write("Groups: couldn't show the hosting refusal dialog: " + Feature.Describe(ex));
        }
        throw new TaskCanceledException("Control Panel Fixes: this world has groups nested deeper than multiplayer allows.");
    }

    private static string SafeGridName(Entity grid)
    {
        try { return GridName(grid); }
        catch { return "(unnamed grid)"; }
    }

    private static async KTask ShowRefusal(object app, List<string> lines)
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
        var dismissed = Keen.VRage.Library.Threading.TaskCompletionSource<bool>.Create("ControlPanelFixes hosting refusal");
        try
        {
            var dialog = new OneOptionDialogViewModel(definition)
            {
                ConfirmAction = () => dismissed.TrySetResult(true),
                EscapeAction = () => dismissed.TrySetResult(true),
            };
            using (ui.ShowDialog(dialog))
                await dismissed.Task;
        }
        finally
        {
            dismissed.Dispose();
        }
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
