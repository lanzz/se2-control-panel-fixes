using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Keen.Game2.Client.UI.Library.Controls.CustomControls.AdvancedTreeView;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel.Controls;
using SE2Core;

namespace SE2ControlPanelFixes.Game;

/// <summary>
/// Keeps the Control Panel list from jumping when a group or grid is expanded or collapsed.
/// The game's tree (AdvancedTreeView) is really a flat list of rows: every expand/collapse runs
/// its private RefreshNodes, which clears that list and refills it, so every row is rebuilt and
/// the list loses its place. Before the rebuild, a prefix records the visible rows and where each
/// sits in the viewport; before the next frame is drawn, the new rows are laid out and the first
/// of those rows that is still listed is scrolled back to the same spot. Rows above an expanded/collapsed group don't
/// change, so the group stays put and only what's below it moves.
/// </summary>
internal static class ScrollAnchor
{
    private sealed class Snapshot
    {
        public readonly List<(object Item, double Y)> Rows = new();   // top-down, Y relative to the viewport
        public bool Scheduled;
    }

    private static readonly ConditionalWeakTable<AdvancedTreeView, Snapshot> Snapshots = new();

    public static void Declare(Feature f)
    {
        f.Prefix(typeof(AdvancedTreeView), "RefreshNodes", typeof(ScrollAnchor), nameof(RefreshPrefix));
        f.Postfix(typeof(AdvancedTreeView), "RefreshNodes", typeof(ScrollAnchor), nameof(RefreshPostfix));
    }

    /// <summary>UI thread. Records the visible rows before the list is rebuilt - only the first
    /// rebuild of a burst (collapse all toggles many groups, each rebuilding the list).</summary>
    private static void RefreshPrefix(AdvancedTreeView __instance)
    {
        var tree = __instance;
        if (Snapshots.TryGetValue(tree, out var pending) && pending.Scheduled)
            return;
        if (tree.FindAncestorOfType<BlockListControl>() == null || tree.FindDescendantOfType<ScrollViewer>() is not { } viewer)
            return;

        var snapshot = new Snapshot();
        double height = viewer.Viewport.Height;
        foreach (var container in tree.GetRealizedContainers())
        {
            if (!container.IsVisible || container.TranslatePoint(default, viewer) is not { } top)
                continue;
            if (top.Y + container.Bounds.Height <= 0 || top.Y >= height)
                continue;
            if (tree.ItemFromContainer(container) is { } item)
                snapshot.Rows.Add((item, top.Y));
        }
        if (snapshot.Rows.Count == 0)
            return;
        snapshot.Rows.Sort((a, b) => a.Y.CompareTo(b.Y));
        Snapshots.AddOrUpdate(tree, snapshot);
    }

    /// <summary>UI thread. Restores the position before the next frame is drawn: a job at Normal
    /// priority runs ahead of the game's layout+render job, after the rest of this burst of
    /// rebuilds (they all happen synchronously in the same click).</summary>
    private static void RefreshPostfix(AdvancedTreeView __instance)
    {
        var tree = __instance;
        if (!Snapshots.TryGetValue(tree, out var snapshot) || snapshot.Scheduled)
            return;
        snapshot.Scheduled = true;
        Dispatcher.UIThread.Post(() => Hooks.ScrollAnchor.Run(() => Restore(tree, snapshot)), DispatcherPriority.Normal);
    }

    /// <summary>Lays the new rows out now (instead of waiting for the next frame), puts the anchor
    /// row back where it was and lays out again - so only the final position is ever drawn.</summary>
    private static void Restore(AdvancedTreeView tree, Snapshot snapshot)
    {
        if (!Snapshots.TryGetValue(tree, out var current) || current != snapshot)
            return;
        Snapshots.Remove(tree);
        if (tree.FindDescendantOfType<ScrollViewer>() is not { } viewer || tree.FlattenItems is not { } items)
            return;

        var listed = new HashSet<object>(items);
        foreach (var (item, y) in snapshot.Rows)
        {
            if (!listed.Contains(item))
                continue;   // inside a group that was just collapsed
            tree.UpdateLayout();
            if (tree.ContainerFromItem(item) is not { } container)
            {
                // The list only builds the rows in view, and after being emptied and refilled it
                // lays out somewhere else: bring the row in, then place it exactly.
                tree.ScrollIntoView(item);
                tree.UpdateLayout();
                if (tree.ContainerFromItem(item) is not { } found)
                    return;
                container = found;
            }
            if (container.TranslatePoint(default, viewer) is not { } now)
                return;
            double delta = now.Y - y;
            if (Math.Abs(delta) >= 0.5)
            {
                double max = Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);
                viewer.Offset = new Vector(viewer.Offset.X, Math.Clamp(viewer.Offset.Y + delta, 0, max));
                tree.UpdateLayout();
            }
            return;
        }
    }
}
