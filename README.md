# SE2ControlPanelFixes

Space Engineers 2 prototype plugin: fixes for the terminal Control Panel. First fix: the block list is sorted by name by default.

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust the person who gave you this zip, and back up any
save you care about first.

## Try it

1. Unzip anywhere.
2. Double-click `launch.cmd`. It finds Space Engineers 2 through Steam and starts it with the plugin.
   If it can't find Steam, run `.\find-game.ps1 -SteamDir "<folder containing steam.exe>"` once in PowerShell.
3. Load a world, open the terminal (G) on a grid and go to the Control Panel. The block list is sorted A-Z;
   click the "Name" header above the list to switch between A-Z and Z-A. The two new buttons
   next to the show-hidden and grouping buttons collapse or expand the whole list.

Prefer starting from Steam? Add this to the game's Launch Options instead:
`-plugins:"C:\full\path\to\SE2ControlPanelFixes.dll"`

## What it does

- **Sorted block list by default.** The game can already sort the Control Panel list by name
  (click the "Name" header above it), but it starts unsorted and the header cycles
  unsorted / A-Z / Z-A. With this plugin the list opens sorted A-Z and the header toggles
  between A-Z and Z-A only. The order itself is the game's own (name only, at every level).
- **Collapse all / Expand all buttons.** Two new buttons in the block list heading, next to the
  show-hidden and grouping buttons: collapse or expand every grid and group in the list at once.
- **Groups nested up to 10 levels (single player).** The game allows a group inside a group, but
  no deeper. In single player this plugin lets you nest groups up to 10 levels, by dragging or
  with the grouping button. Drops that would go past 10 levels, or put a group inside itself, are
  refused like any other invalid drop.
- **Invalid drop targets are marked.** While dragging blocks or groups in the Control Panel, the
  row under the cursor turns red when the drop isn't allowed there.
- **The list keeps its place when expanding or collapsing.** Expanding or collapsing a group or
  grid (or using Collapse all / Expand all) no longer makes the list jump: the rows you were
  looking at stay where they were on screen.
- **Batch rename.** Select two or more blocks of the same type (no groups) and a "Batch rename"
  form appears at the top of the block properties: type a name and press Rename to give it to
  every selected block. With "Add sequential numbers" on, the blocks are numbered in the order
  they appear in the list ("Light 1", "Light 2", ...), zero-padded to the largest number
  ("Light 001" ... "Light 188").
- **No hosting of worlds with deep groups.** Players without the plugin can't edit groups deeper
  than 2 levels correctly, so a world started with `-enableMultiplayer` keeps the game's normal
  2-level limit. If such a world already contains deeper groups, loading it stops before the
  world starts, the game returns to the main menu, and a dialog lists the groups that are too deep.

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
