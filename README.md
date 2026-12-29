# Split-screen co-op for No Rest for the Wicked

![Split-screen session: player 2 joins player 1 in the house](docs/split-screen-demo.gif)

Two players in the same world, on one PC, offline, with two gamepads. It combines a [BepInEx](https://github.com/BepInEx/BepInEx) mod with a [Nucleus Co-op](https://nucleus-coop.github.io/) handler.

> **Written mostly by AI.** Most of the code and documentation was written by Claude (Anthropic), directed and tested in game by a human developer. Review it before you rely on it.

Version 0.9.13, for game **buildid 27657695** (Steam `experimental` branch, Build `37081`, Unity `6000.3.30f1`) only. With any other version, the installer stops without changing anything.

## How it works

The game only offers co-op through the publisher's servers. The mod uses the game's own offline mode and links the two instances through a small relay on `127.0.0.1`. Nucleus Co-op handles the windows and the gamepads.

- **You must own the game on Steam, and Steam must be running.** There is no Steam emulator and no DRM bypass.
- **No original game file is modified.** Files are only added, and the uninstaller removes them.
- **Co-op saves are separate** from your usual characters and realms.
- **Not for online play.** The co-op only starts in offline mode.

## Status

| Feature | Status |
|---|---|
| 2 players in the same world, one gamepad each (or 1 KB+M + 1 gamepad) | tested in game |
| Progress kept for both players | tested in game |
| Friendly fire on or off | tested in game |
| Adjustable delay before player 2 joins | built, not tested in game yet |
| Separate sound settings per player | built, not tested in game yet |
| Quitting straight from the game without a freeze | built, not tested in game yet |
| Inviting player 2 into player 1's house | tested in game |
| 3 or 4 players, or two PCs on a LAN | never tested |
| Installation on a PC other than the development one | never tested |

## Two versions

| Version | Contains | For |
|---|---|---|
| `nrftw-split-screen-v0.9.12` | Source code **and** the built DLL | Playing |
| `nrftw-split-screen-v0.9.12-source` | Human-readable files only, no compiled file | Reading, modifying, building it yourself |

Everything else is the same in both.

## Quick start

You need Windows 10 or 11, two XInput gamepads (or 1 keyboard/mouse + 1 XInput gamepad; PlayStation controllers work via DS4Windows in Xbox 360 mode with Steam Input disabled), Nucleus Co-op, and about 10 GB of RAM per copy of the game. The [user guide](docs/en/DOCUMENTATION.md) covers settings and troubleshooting.

1. Put this folder in a permanent place, outside the game folder.
2. Run `Install.cmd`. It downloads BepInEx from its official site and checks its hash.
3. Start the game once, alone, through Steam. Wait for the main menu (several minutes), then quit.
4. **Source version only:** run `Rebuild.cmd` to build and install the DLL, then start the game once more up to the main menu and quit.
5. Run `Create-characters.cmd`. Create one character in each window, finish or skip the prologue, and enter a realm once with player 1. Then quit both games and close Nucleus.
6. Run `Play-coop.cmd`. In Nucleus, drag a gamepad onto each area and click Play.

To remove everything except the co-op saves, run `Uninstall.cmd`.

## Build from source

`NrftwLocal.dll` is the only compiled file of the project. All of its source code is in `mod/NrftwLocal`, and everything else is readable text. After step 3 above, double-click `Rebuild.cmd`, or run this with your own game path:

```powershell
dotnet build mod\NrftwLocal -c Release -p:GameDir="C:\Program Files (x86)\Steam\steamapps\common\NoRestForTheWicked"
```

Built DLL hashes can vary across PCs because BepInEx generates its interop reference files locally. [BUILDING.md](docs/en/BUILDING.md) explains every step.

## Contents

| Path | Content |
|---|---|
| `mod/NrftwLocal/` | Mod source code (C#) |
| `nucleus/` | Nucleus Co-op handler (JavaScript) |
| `tools/` | PowerShell scripts called by the `.cmd` files ([what each one does](docs/en/DOCUMENTATION.md#what-each-launcher-does)) |
| `config/` | Commented examples of the configuration files |
| `docs/fr/` | User guide and architecture in French |

## Documentation

| Document | Content |
|---|---|
| [User guide](docs/en/DOCUMENTATION.md) | Install, play, troubleshoot, uninstall |
| [Building](docs/en/BUILDING.md) | From source code to the DLL |
| [Configuration](docs/en/CONFIGURATION.md) | Every configuration file and setting |
| [Architecture](docs/en/TAD.md) | How it works, hooks, protocol, limits |
| [Porting](docs/en/PORTING.md) | Adapting the mod after a game update |
| [Contributing](CONTRIBUTING.md) | Rules, tests, how to report a problem |

Code comments mention `T-xxx`, `D-xxx` and `docs/re/`: these are internal notes that are not included.

## License and notice

The files in this repository are under the [MIT license](LICENSE). It does not cover the game, BepInEx or Nucleus Co-op, none of which is included.

Unofficial project, not affiliated with Moon Studios, BepInEx or Nucleus Co-op. Use at your own risk.
