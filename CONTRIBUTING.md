# Contributing

Bug reports, tests on other PCs and code changes are welcome.

## Where to start

| You want to | Read |
|---|---|
| Install and play | [User guide](docs/en/DOCUMENTATION.md) |
| Build the mod from its source code | [BUILDING.md](docs/en/BUILDING.md) |
| Understand how it works | [Architecture](docs/en/TAD.md) |
| Change a setting | [CONFIGURATION.md](docs/en/CONFIGURATION.md) |
| Support a newer game version | [PORTING.md](docs/en/PORTING.md) |

## What would help most

- Installing it on a PC other than the development one.
- Trying 3 or 4 players, or two PCs on a private network.
- Separate sound settings, quitting straight from the game, and other values of `PLAYER2_DELAY`.

## Rules for changes

1. **Offline only.** Nothing that works online, gives an advantage there, or affects other players.
2. **Steam ownership stays required.** No emulator, no DRM removal, no change to `steam_api64.dll`.
3. **No original game file is modified**, and `Uninstall.cmd` must still remove everything.
4. **Nothing from the game in the repository**: no assets, interop DLLs or decompiled code.
5. **No compiled file in the repository**: the DLL goes in a release.
6. A hook that changes the simulation must act the same way in every window.

The log texts read by `tools\coop-check.ps1` come from the plugin: if you change one, change the other.

## Before you propose a change

- `Rebuild.cmd` ends without errors, and `tools\tests\test-coopnet.ps1` passes.
- A real 2-player session ends with `RESULT=OK`.
- Say what you tested and what you did not.
- If an AI wrote part of the change, say so.

## Reporting a problem

Give your game buildid, the mod version and the first error shown. Logs may contain character names, account identifiers or folder paths: read them before you share them.
