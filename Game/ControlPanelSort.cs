using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using SE2Core;

namespace SE2ControlPanelFixes.Game;

/// <summary>
/// Control Panel block list: sorted A-Z by default, and the "Name" header toggles A-Z / Z-A only.
///
/// The game already sorts the tree: ControlPanelTreeViewModel.SortComparers is
/// [null, A-Z, Z-A], its constructor starts at SortComparers.First() (null = unsorted) and
/// CycleSortMethod (the "Name" header) does
///     Comparer = SortComparers[(IndexOf(SortComparers, Comparer) + 1) % Length].
/// A constructor postfix sets Comparer to A-Z and puts the Z-A comparer into the null slot:
/// [Z-A, A-Z, Z-A]. IndexOf finds the first match, so from A-Z (slot 1) the next is Z-A (slot 2),
/// and from Z-A (found at slot 0) the next is A-Z (slot 1): a two-way toggle. CycleSortMethod
/// itself is left untouched.
///
/// Why not a postfix on the SortComparers getter: Game2.Client.dll is ReadyToRun, and the trivial
/// getter is inlined into the precompiled constructor and CycleSortMethod, so such a postfix
/// never runs (verified on 4.1.1.90). The constructor is patched instead: a patched method is
/// recompiled by Harmony, so precompiled inlining can't bypass it.
/// </summary>
internal static class ControlPanelSort
{
    private static bool _logged;

    public static void Declare(Feature f)
    {
        f.Postfix(typeof(ControlPanelTreeViewModel), ".ctor", typeof(ControlPanelSort), nameof(CtorPostfix), allOverloads: true);
    }

    private static void CtorPostfix(ControlPanelTreeViewModel __instance)
    {
        var comparers = __instance.SortComparers;
        // Expected shape: [null (unsorted), A-Z, Z-A]. Anything else: leave the game's behaviour.
        bool expected = comparers is { Length: 3 } && comparers[0] == null && comparers[1] != null && comparers[2] != null;
        if (expected)
        {
            comparers[0] = comparers[2];          // no "unsorted" step: Z-A wraps back to A-Z
            __instance.Comparer = comparers[1];   // open sorted A-Z
        }
        if (!_logged)
        {
            _logged = true;
            Log.Write(expected
                ? "Sort: Control Panel opens A-Z; Name header toggles A-Z / Z-A."
                : $"Sort: unexpected SortComparers ({comparers?.Length.ToString() ?? "null"} entries) - left as the game has it.");
        }
    }
}
