# Sixth Sense

A BepInEx mod for **Biofactory** that turns the whole map dark. The only light comes from your buildings and the starting Flesh Tile zone.

![Sixth Sense](mod-image.png)

## Features

- The entire map is covered by a black layer.
- Buildings punch soft light holes in the darkness:
  - conveyor / pipe / colon — **1** cell;
  - regular building — **2** cells;
  - Energy Node — **3** cells;
  - Spore Light — **6** cells;
  - **Research Brain / Hive Mind Brain — 5 cells**;
  - buildings with `Flesh` in the name — **0** (only their own cells);
  - natural geysers and resource nodes — **no light**.
- A small light around the mouse cursor (2.5 cells by default) so you can build in the dark.
- Optional soft glow inside lit areas.
- **Starting zone** in every new world: a circular room with a radius of **20 cells**, covered with **Flesh Tile**, with a **Research Brain** in the centre.
- Flesh Tile cells light themselves, so the centre of the map is visible from the start.
- Every radius, the softness and the glow are configurable.

The mod only changes rendering and adds the starting zone. It does not modify game files or saves.

## Requirements

- **Biofactory** (Steam Playtest). Tested on **v0.0.53**, Unity 6.1, Mono.
- **BepInEx 5.4.23.x (x64)**.

## Before installing

Back up your saves before installing the mod. Sixth Sense does not modify save files, but a backup is always a good idea.

Saves are stored in:

```
%USERPROFILE%\AppData\LocalLow\Bioreactor Studios\Biofactory\saves
```

## Installation

### One-line script

Open PowerShell and run:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -Command "iwr https://raw.githubusercontent.com/MrHori/Sixth-Sense/main/install.ps1 -UseBasicParsing | iex"
```

The script installs BepInEx if it is missing, downloads the latest release and copies the mod into the game folder. Your existing config is kept.

### Manual

1. Install **BepInEx 5.4.23.3 x64** into the game folder and run the game once.
2. Download `SixthSense.zip` from [Releases](https://github.com/MrHori/Sixth-Sense/releases) and extract it into the game folder.
3. Launch the game.

Default game folder:

```
C:\Program Files (x86)\Steam\steamapps\common\Biofactory Playtest
```

If the game is installed elsewhere, download `install.ps1` and run:

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1 -GameDir "D:\Steam\steamapps\common\Biofactory Playtest"
```

## Hotkeys

| Key | Action |
|---|---|
| **F9** | enable / disable the mod |
| **F6** | reload the config |

## Configuration

Config path:

```
BepInEx\config\dsh.biofactory.sixthsense.cfg
```

### General

| Option | Default | Description |
|---|---|---|
| `Enabled` | `true` | Enable the darkness overlay. |
| `DefaultRadius` | `2` | Light radius for buildings that are not listed in `[Radii]`. |
| `CursorRadius` | `2.5` | Light around the cursor. `0` disables it. |
| `Softness` | `1` | Soft edge width in cells. |
| `GlowIntensity` | `0.06` | Extra brightness inside lit areas (`0..1`). |
| `ScanInterval` | `0.4` | How often placed/removed buildings are checked. |

### Start zone

| Option | Default | Description |
|---|---|---|
| `StarterFleshPlaza` | `true` | Create the Flesh Tile circle in a new world. |
| `PlazaRadius` | `20` | Radius of the circle in cells. |
| `PlaceBrain` | `true` | Place a brain in the centre. |
| `BrainItem` | `Research Brain` | Item name of the brain. |
| `FleshTerrainLight` | `true` | Flesh terrain cells light themselves. |
| `FleshTerrainRadius` | `0` | Radius of a flesh terrain cell. |

### Building radii

```ini
[Radii]
Conveyor Colon = 1
Energy Node = 3
Research Brain = 5
Spore Light = 6
```

- `0` — the building lights only its own cells.
- `-1` — the building gives no light at all.
- Missing buildings use `DefaultRadius`.

After editing press **F6** in game (or restart the game).

## How it works

- A world-space quad with a map-sized black RGBA texture is rendered above the world.
- The alpha channel is `1` everywhere except soft circles around light sources.
- Buildings are read from ECS (`ModuleComponent` + `GridOccupant` + `LocalTransform`); occupied cells are computed with the game's own `GridOccupancySystem.GetFootprintCell`.
- Flesh Tile is a background layer (`TerrainBackground`); the mod scans it too, so the starting zone is lit.
- The game's cave darkening post-process is temporarily disabled while the overlay is active.
- The starting brain is placed as a regular module through `PlacementRules.Place`.

## Uninstall

Delete `BepInEx\plugins\SixthSense.dll`.
Optionally delete `BepInEx\config\dsh.biofactory.sixthsense.cfg`.

## License

MIT © 2026 Mr. Hori

