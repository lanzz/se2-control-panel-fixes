# SE2ControlPanelFixes

Space Engineers 2 prototype plugin: fixes for the terminal Control Panel and inventories.

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust the person who gave you this zip, and back up any
save you care about first.

## Try it

1. Unzip anywhere.
2. Double-click `launch.cmd`. It finds Space Engineers 2 through Steam and starts it with the plugin.
   If it can't find Steam, run `.\find-game.ps1 -SteamDir "<folder containing steam.exe>"` once in PowerShell.
3. Load a world, open the terminal (G) on a grid and go to the Control Panel. Try out the new functionality
   described under the "What it does" section below.

Prefer starting from Steam? Add this to the game's Launch Options instead:
`-plugins:"C:\full\path\to\SE2ControlPanelFixes.dll"`

## What it does

- **Sorted block list by default.** The game can already sort the Control Panel list by name
  (click the "Name" header above it), but it starts unsorted and the header cycles
  unsorted / A-Z / Z-A. With this plugin the list opens sorted A-Z and the header toggles
  between A-Z and Z-A only.
- **Collapse all / Expand all buttons.** Two new buttons in the block list heading, next to the
  show-hidden and grouping buttons: collapse or expand every grid and group in the list at once.
- **Groups nested up to 10 levels (single player).** The game allows a group inside a group, but
  no deeper. In single player this plugin lets you nest groups up to 10 levels, by dragging or
  with the grouping button. Drops that would go past 10 levels, or put a group inside itself, are
  refused like any other invalid drop.
- **No hosting of worlds with deep groups.** Players without the plugin can't edit groups deeper
  than 2 levels correctly, so a world started with `-enableMultiplayer` keeps the game's normal
  2-level limit. If such a world already contains deeper groups, loading it stops before the
  world starts, the game returns to the main menu, and a dialog lists the groups that are too deep.
- **Invalid drop targets are marked.** While dragging blocks or groups in the Control Panel, the
  row under the cursor turns red when the drop isn't allowed there.
- **The list keeps its place when expanding or collapsing.** Expanding or collapsing a group or
  grid (or using Collapse all / Expand all) no longer makes the list jump: the rows you were
  looking at stay where they were on screen.
- **Batch rename.** Select two or more related blocks (no groups) and a "Batch rename" form
  appears at the top of the block properties: type a name and press Rename to give it to every
  selected block. Blocks are related if they are sizes of the same block (small and large hydrogen
  thrusters) or share a block group in the build menu (interior and corner lights). With "Add
  sequential numbers" on, the blocks are numbered in the order they appear in the list ("Light 1",
  "Light 2", ...), zero-padded to the number of digits needed for the selection ("Light 001" ...
  "Light 188").
- **Sort button for inventories.** Every inventory heading in the terminal has a button to the
  right of its capacity bar. It sorts that inventory by category, then by name, and combines stacks
  of the same item. The categories, in order: hand tools and weapons; ammo; consumables (medkits,
  suit batteries, oxygen and hydrogen refills); ores and ice; components you can make in the
  backpack; then those made in the smelter, assembler, refinery and fabricator; power cells and
  modules; anything that fits no other category; block schematics; and datapads last. They are read
  from the game's own data, and an item goes in the first category that fits. The new
  order shows at once; the items are then moved one at a time in the background, the same way as
  when you drag them yourself. If you close the screen before that's done, press the button again to
  finish.
- **Inventories stay in place while you move items.** The game sorts the Inventory tab's containers
  again at every item change, so they jump around as they empty and fill. Now they are sorted only
  when you open the tab or pick another grid, by the game's own rules (empty ones last, then by
  name). Containers with the same name are ordered by their place in the grid, so their order is the
  same every time.
- **Seat toolbars stay put.** The game shows a cockpit's toolbar under its settings only while that
  cockpit is selected, so dragging a block onto the toolbar (which selects the dragged block) makes
  it disappear. With this plugin the toolbar has its own row at the bottom of the centre panel, with
  a dropdown of every cockpit, control seat or other block with a toolbar on the grid, listed as
  "Grid name > Block name". Showing a toolbar shortens the block settings list rather than moving
  it. Selecting blocks in the list no longer changes the toolbar; only the dropdown does. If you're
  sitting in a seat, its toolbar is shown when you open the Control Panel; otherwise pick one from "Select cockpit to edit
  toolbar". Drag blocks or groups onto a slot to add an action, click a slot to change it, and
  right-click to clear it, as before. The × button next to the dropdown puts the toolbar away again.

## Keys

None.

## Known limits

- Prototype: single player only unless stated otherwise.
- A world saved with groups deeper than 2 levels needs this plugin to stay fully editable. Without
  it the game still shows them, but editing those groups can fail or leave empty groups behind.
- Built against Space Engineers 2 4.1.1.97 (Steam). A game update can break it.

## Logs

- Plugin: `%APPDATA%\SpaceEngineers2\ControlPanelFixes\`
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`.

## Build from source

`run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game.
`package.ps1` makes the shareable zip in `dist\`.
