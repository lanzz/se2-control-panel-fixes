using System.Runtime.CompilerServices;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using SE2Core;

namespace SE2ControlPanelFixes.Game;

/// <summary>
/// Control Panel block list: sorted A-Z by default, and the "Name" header toggles A-Z / Z-A only.
///
/// The game already sorts the tree: ControlPanelTreeViewModel.SortComparers is
/// [null, A-Z, Z-A], its constructor starts at SortComparers.First() (null = unsorted) and
/// CycleSortMethod (the "Name" header) steps to the next entry, wrapping by the array's length.
/// A postfix on the SortComparers getter hands both of them the same array without the null, so
/// the constructor starts at A-Z and the cycle wraps between A-Z and Z-A.
///
/// Caveat: Game2.Client.dll is ReadyToRun (precompiled). If a future build's precompiler inlines
/// this trivial getter into the constructor or CycleSortMethod, the postfix stops running there
/// (list opens unsorted, or the header cycles back to unsorted). Verified working on 4.1.1.90.
/// Fallback then: a ctor postfix setting Comparer to the A-Z entry, plus a CycleSortMethod
/// postfix turning null into A-Z.
/// </summary>
internal static class ControlPanelSort
{
    private static bool _loggedGetter;

    // One trimmed copy per original array, so every call returns the same object.
    private static readonly ConditionalWeakTable<IComparer<object>[], IComparer<object>[]> _trimmed = new();

    public static void Declare(Feature f)
    {
        f.Postfix(typeof(ControlPanelTreeViewModel), "get_SortComparers", typeof(ControlPanelSort), nameof(SortComparersPostfix));
    }

    private static void SortComparersPostfix(ref IComparer<object>[] __result)
    {
        if (__result == null || Array.IndexOf(__result, null) < 0)
            return;
        var original = __result;
        __result = _trimmed.GetValue(original, a => a.Where(c => c != null).ToArray());
        if (!_loggedGetter)
        {
            _loggedGetter = true;
            Log.Write($"Sort: SortComparers getter patched ({original.Length} -> {__result.Length} entries).");
        }
    }
}
