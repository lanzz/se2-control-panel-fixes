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

## Keys

None.

## Known limits

- Prototype: single player only unless stated otherwise.
- Built against Space Engineers 2 4.1.1.90 (Steam). A game update can break it.

## Logs

- Plugin: `%APPDATA%\SpaceEngineers2\ControlPanelFixes\`
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`.

## Build from source

`run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game.
`package.ps1` makes the shareable zip in `dist\`.
