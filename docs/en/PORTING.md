# Adapting the mod to another game version

The mod supports one version of the game: **buildid 27657695** (Steam `experimental` branch, Build `37081`, Unity `6000.3.30f1`). After a game update, the scripts refuse to start. This is on purpose: hooks made for another version could damage co-op saves.

This procedure was carried out for the port from April buildid `22928553` to experimental buildid `27657695` (`SavesPath` / `SavesPTR*`, `MoonInput` + per-slot XInput via `Router.UpdatePlatforms`, merged `Quantum.Engine.dll` / `SimpleSerialize`, `RuntimeAssetResolutionContext`, `UnityLogListening = false`).

## What depends on the game version

| Item | Where | How it can break |
|---|---|---|
| Classes and methods of the game | Every hook, by name through the interop DLLs | Compile error, or `hook ... FAILED` in the log |
| Positions of fields in memory | `Coop.cs`, `CoopSaves.cs`, `CoopSpawn.cs`, `InputHooks.cs`, `Pilot.cs`, `SoloGuards.cs` | Read from the game at run time where possible. The values expected for this version are logged or checked. A few are fixed fallbacks |
| Messages between the game and the relay | `CoopRelay.cs`, codes 7 to 13 and 100 to 103 | Player 2 cannot join, or the worlds diverge |
| Supported buildid | `ExpectedBuildId` in `tools\lib\game-files.ps1` | Safety check only |

Addresses such as `0x890CA70` in the comments are notes for version 22928553. The code does not use them.

## Steps

1. **Back up** `<LocalLow>\NrftwLocal-Instances` (co-op saves) and your usual saves.
2. Note the new buildid: `"buildid"` in `steamapps\appmanifest_1371980.acf`.
3. Start the game once through Steam, so that BepInEx generates the new interop DLLs.
4. Change `ExpectedBuildId` **on your development PC only**.
5. Run `tools\recompile.ps1 -NoInstall` and fix the compile errors. To see the new names, open the DLLs of `<game>\BepInEx\interop` in a .NET viewer such as ILSpy. They contain signatures, not the game's code.
6. Install the DLL, then start one window with `Create-characters.cmd`. In `LogOutput*.log`, there must be no `FAILED` line. Compare each logged offset with the value printed next to it.
7. Test with new characters in a separate DataStore folder: create empty `inst1` and `inst2` folders in it, then run `Create-characters.cmd "D:\test-saves"` and `Play-coop.cmd "D:\test-saves"`.
8. Play a session: fight, change area, save, quit, restart. `coop-check` must print `RESULT=OK` with 0 mismatches.
9. Only then, raise the plugin version and publish.

If the checksums differ between the players, stop: look first for a hook that changes the simulation in one window only. Every hook that affects the simulation must act identically in all windows.

## Limits to keep

- Do not modify the game's original files, its DRM or `steam_api64.dll`.
- Do not send requests to the publisher's servers, and do not enable the mod online.
- Do not publish game files, interop DLLs or decompiled code.
