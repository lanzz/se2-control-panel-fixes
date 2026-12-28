using HarmonyLib;
using SE2Core;

namespace SE2ControlPanelFixes.Game;

/// <summary>
/// The plugin's features and every game hook/member each one needs. SE2Core runs Declare() once
/// the engine is up, checks EVERYTHING exists before patching anything, then patches only the
/// features that are complete. A game update that removes something switches off just the feature
/// that needed it, with a log line naming what's gone, and scripts\compat-check.ps1 finds it
/// before anyone launches the new build.
///
/// Rules (they're what make this survive updates):
/// - Write targets as literals: typeof(T) or "Full.Type.Name", a "Method" string (use "New|Old"
///   for a renamed method), the patch via nameof.
/// - Patch methods take only the parameters they use. Harmony matches them BY NAME.
/// - Prefer a postfix; a prefix that returns bool can skip the game's code (and other plugins').
/// - Private members: f.NeedField / NeedMethod / NeedProperty (tolerant, checked up front).
///   Public API: plain C# is fine - a break there is a compile error in compat-check.
/// - Feature code outside hooks (ticks, UI): wrap in feature.Run(() => ...) so it stops cleanly
///   if the feature is off and can't crash the game.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    public static Feature Sort = null!, ExpandCollapse = null!, DeepGuard = null!, DeepGroups = null!, DropFeedback = null!, ScrollAnchor = null!, BatchRename = null!, InventorySort = null!, InventoryOrder = null!, SeatToolbar = null!;

    public static void Declare()
    {
        // Control Panel block list: A-Z by default, "Name" header toggles A-Z / Z-A only.
        Sort = Feature.Define("Control Panel sort: A-Z default, no unsorted", ControlPanelSort.Declare);
        // "Collapse all" / "Expand all" buttons next to the show-hidden and grouping buttons.
        ExpandCollapse = Feature.Define("Control Panel collapse/expand all buttons", ExpandCollapseButtons.Declare);
        // Refuse hosting (-enableMultiplayer) a world whose groups are nested deeper than vanilla's 2 levels.
        DeepGuard = Feature.Define("Deep groups: hosting guard", DeepGroupsGuard.Declare);
        // Groups nested up to 10 levels, single player only. Needs the guard: without it a deep world could be hosted.
        DeepGroups = Feature.Define("Deep groups: up to 10 levels in single player", f =>
        {
            DeepGroupsServer.Declare(f);
            DeepGroupsClient.Declare(f);
        }, DeepGuard);
        // Control Panel drag and drop: mark the row under the cursor red when the drop isn't allowed there.
        DropFeedback = Feature.Define("Control Panel: mark invalid drop targets", Game.DropFeedback.Declare);
        // Expanding/collapsing rebuilds every row of the list; keep the visible rows where they were.
        ScrollAnchor = Feature.Define("Control Panel: keep scroll position on expand/collapse", Game.ScrollAnchor.Declare);
        // Centre panel: rename several selected blocks of the same type at once, optionally numbered.
        BatchRename = Feature.Define("Control Panel: batch rename", Game.BatchRename.Declare);
        // Inventories: a button in each heading sorts that inventory by category, then name.
        InventorySort = Feature.Define("Inventory: sort button", Game.InventorySort.Declare);
        // Inventory tab: containers keep their place while items move; sorted when opened or on a grid change.
        InventoryOrder = Feature.Define("Inventory: keep container order", Game.InventoryOrder.Declare);
        // Centre panel: the seat toolbar gets its own row with a seat dropdown, independent of the selection.
        SeatToolbar = Feature.Define("Control Panel: seat toolbar dropdown", Game.SeatToolbar.Declare);
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick()
    {
        // A refusal to host a world with deep groups waits for the load to finish, then shows.
        DeepGuard.Run(DeepGroupsGuard.Tick);
    }
}
