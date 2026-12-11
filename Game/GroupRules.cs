using Keen.Game2.Game.RuntimeSystems.GameSessions;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.VRage.Core.Services.GameSessions;

namespace SE2ControlPanelFixes.Game;

/// <summary>
/// Depth rules for Control Panel block groups, shared by the client (drop rules, grouping button)
/// and the in-process server (create / move requests) so both always agree.
///
/// Depth counts group levels below the grid: a group directly under the grid has
/// <see cref="GridGroup.Depth"/> 1. The game allows 2; this plugin allows <see cref="MaxDepth"/>
/// in single player only.
/// </summary>
internal static class GroupRules
{
    /// <summary>The game's own limit (ControlPanelViewModel.MAX_GROUP_DEPTH, enforced with literal 2s).</summary>
    public const int VanillaMaxDepth = 2;

    /// <summary>Sanity cap: keeps the game's recursive group code far from any stack limit and the
    /// tree readable in the 532 px wide left pane (16 px indent per level).</summary>
    public const int MaxDepth = 10;

    /// <summary>Depth of a group's position; the grid itself (null) is 0.</summary>
    public static int DepthOf(GridGroup? group) => group?.GetDepth() ?? 0;

    /// <summary>Number of group levels in a subtree: a group without subgroups is 1.</summary>
    public static int Height(GridGroup group)
    {
        int below = 0;
        foreach (var sub in group.SubGroups)
            below = Math.Max(below, Height(sub));
        return below + 1;
    }

    /// <summary>
    /// True when <paramref name="group"/> (with its whole subtree) may become a child of
    /// <paramref name="parent"/> (null = the grid): no nesting into itself or its own subgroups,
    /// and the deepest moved group stays within <see cref="MaxDepth"/>. Compares by Id because the
    /// client's GridGroup copies have no ParentGroup (it isn't replicated).
    /// </summary>
    public static bool CanNest(GridGroup group, GridGroup? parent)
    {
        if (parent == null)
            return true;
        if (parent.Id == group.Id || group.ContainsId(parent.Id))
            return false;
        return DepthOf(parent) + Height(group) <= MaxDepth;
    }
}

/// <summary>
/// Whether the current session is single player, i.e. hosted in this process and not joinable.
///
/// Every locally loaded world gets a GameSessionHostComponent whose session type is Private unless
/// the game was started with -enableMultiplayer (then Hidden: joinable by code). Joining a remote
/// server creates no host component here. So "single player" = a live host component of this
/// load, created as Private. Deeper groups are allowed only then.
/// </summary>
internal static class SessionMode
{
    private static volatile GameSessionHostComponent? _host;
    private static volatile bool _private;

    public static GameSessionHostComponent? Host => _host;

    /// <summary>Single player: deeper groups allowed.</summary>
    public static bool SinglePlayer => _host != null && _private;

    /// <summary>This process hosts a session that others can join (game started with -enableMultiplayer).</summary>
    public static bool HostedJoinable => _host != null && !_private;

    public static void HostCreated(GameSessionHostComponent host, JoinableSessionType type)
    {
        _private = type == JoinableSessionType.Private;
        _host = host;
    }

    public static void HostDestroyed(GameSessionHostComponent host)
    {
        if (_host == host)
            _host = null;
    }

    /// <summary>A new world (local or remote) starts loading: forget the previous session.</summary>
    public static void Reset() => _host = null;
}
