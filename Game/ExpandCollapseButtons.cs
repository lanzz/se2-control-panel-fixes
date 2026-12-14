using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel.Views;
using Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel;
using SE2Core;
using SixLabors.ImageSharp.PixelFormats;
using AvaloniaPixelFormat = Avalonia.Platform.PixelFormat;

namespace SE2ControlPanelFixes.Game;

/// <summary>
/// "Collapse all" / "Expand all" buttons in the Control Panel block list heading, just before the
/// game's show-hidden and grouping buttons, built exactly like them (classes FixedSize +
/// GroupButton, Margin 1, Padding 5,6,5,6, 28x24 UniformToFill image) so spacing and hover match.
///
/// Expand/collapse: every grid and group wrapper has a public IsExpanded; setting it stores the
/// game's own (client-side) expansion state and the tree view follows. Groups are reached through
/// the group models + FindGroupWrapper, so filtered-out groups change too.
///
/// Icons: SE2's Avalonia platform can't decode a PNG stream (LoadBitmap only takes the game's own
/// asset streams), so the embedded PNGs are decoded with the game's ImageSharp and written into a
/// WriteableBitmap - the game's runtime-image path. Its RowBytes is wrong (width*32); the game
/// reads the buffer tightly packed, so it is written tightly packed. The bitmaps are kept for the
/// whole session: disposing one releases its image.
/// </summary>
internal static class ExpandCollapseButtons
{
    private const string CollapseName = "CPF_CollapseAllButton";
    private const string ExpandName = "CPF_ExpandAllButton";

    private static Feature _feature = null!;
    private static FieldInfo? _showHiddenButtonField;
    private static IImage? _collapseIcon, _expandIcon;   // created lazily on the UI thread
    private static bool _loggedFirst;

    public static void Declare(Feature f)
    {
        _feature = f;
        f.Postfix(typeof(ControlPanelLeftScreen), "OnLoaded", typeof(ExpandCollapseButtons), nameof(OnLoadedPostfix));
        _showHiddenButtonField = f.NeedField(typeof(ControlPanelLeftScreen), "PART_ShowHiddenButton");
    }

    // UI thread. OnLoaded runs every time the screen is shown: add the buttons once per screen.
    private static void OnLoadedPostfix(ControlPanelLeftScreen __instance)
    {
        if (_showHiddenButtonField?.GetValue(__instance) is not Button showHiddenButton || showHiddenButton.Parent is not Panel panel)
            return;
        foreach (var child in panel.Children)
            if (child is Control { Name: CollapseName })
                return;

        _collapseIcon ??= LoadIcon("collapse-all.png");
        _expandIcon ??= LoadIcon("expand-all.png");

        int at = panel.Children.IndexOf(showHiddenButton);   // before the game's buttons
        panel.Children.Insert(at, MakeButton(CollapseName, _collapseIcon, "Collapse all", __instance, expand: false));
        panel.Children.Insert(at + 1, MakeButton(ExpandName, _expandIcon, "Expand all", __instance, expand: true));
        if (!_loggedFirst)
        {
            _loggedFirst = true;
            Log.Write("Expand/collapse: buttons added to the Control Panel heading.");
        }
    }

    private static Button MakeButton(string name, IImage icon, string tip, ControlPanelLeftScreen screen, bool expand)
    {
        var button = new Button
        {
            Name = name,
            Margin = new Thickness(1),
            Padding = new Thickness(5, 6, 5, 6),   // same as the game's heading buttons
            Content = new Image { Width = 28, Height = 24, Stretch = Stretch.UniformToFill, Source = icon },
        };
        button.Classes.Add("FixedSize");
        button.Classes.Add("GroupButton");
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => _feature.Run(() => SetAllExpanded(screen, expand));
        return button;
    }

    private static void SetAllExpanded(ControlPanelLeftScreen screen, bool expand)
    {
        if (screen.DataContext is not ControlPanelViewModel vm)
            return;
        int grids = 0, groups = 0;
        // Expanding: groups before their grid; collapsing: grid first. Either way most changes
        // happen under a collapsed parent, where the tree has less to re-flatten.
        foreach (var grid in vm.Tree.TreeNodes.ToArray())
        {
            if (!expand)
                grid.IsExpanded = false;
            var models = new List<ControlPanelGroupModel>();
            CollectGroups(grid.Model.RootGroups, models);
            foreach (var model in models)
            {
                var wrapper = grid.FindGroupWrapper(model.Group.Id);
                if (wrapper != null)
                {
                    wrapper.IsExpanded = expand;
                    groups++;
                }
            }
            if (expand)
                grid.IsExpanded = true;
            grids++;
        }
        Log.Write($"Expand/collapse: {(expand ? "expanded" : "collapsed")} {grids} grids, {groups} groups.");
    }

    private static void CollectGroups(IEnumerable<ControlPanelGroupModel> groups, List<ControlPanelGroupModel> into)
    {
        foreach (var group in groups)
        {
            into.Add(group);
            CollectGroups(group.SubGroups, into);
        }
    }

    /// <summary>An embedded icon as an image the game can draw. UI thread; keep the result.</summary>
    internal static IImage LoadIcon(string file)
    {
        using var stream = typeof(ExpandCollapseButtons).Assembly.GetManifestResourceStream("SE2ControlPanelFixes.Assets." + file)
            ?? throw new FileNotFoundException("Embedded icon missing: " + file);
        using var image = SixLabors.ImageSharp.Image.Load<Rgba32>(stream);
        var pixels = new byte[image.Width * image.Height * 4];
        image.CopyPixelDataTo(pixels);

        var bitmap = new WriteableBitmap(new PixelSize(image.Width, image.Height), new Vector(96, 96),
            AvaloniaPixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using (var fb = bitmap.Lock())
            Marshal.Copy(pixels, 0, fb.Address, pixels.Length);   // tightly packed, not fb.RowBytes
        return bitmap;
    }
}
