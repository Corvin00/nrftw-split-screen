# Configuration files

For normal play, you only edit the two settings at the top of `Play-coop.cmd`. This page describes every other configuration file, for people who build or modify the project. Commented examples are in [`config/`](../../config).

`<game>` is the game folder. `<LocalLow>` is `%USERPROFILE%\AppData\LocalLow\Moon Studios\NoRestForTheWicked`.

## 1. Overview

| File | Written by | Edit it? | Role |
|---|---|---|---|
| `Play-coop.cmd` | you | **yes** | Friendly fire, delay of player 2 |
| `tools\pc-settings.json` | `Install.cmd` | if a folder moved | Location of the game and of Nucleus |
| `<game>\BepInEx\config\nrftw.local.cfg` | the plugin | rarely | Plugin settings shared by all windows, and `Mode` |
| `<game>\BepInEx\config\nrftw.local.instN.cfg` | `Play-coop.cmd`, each session | no, overwritten | Settings of window N |
| `<LocalLow>\config_overrides.csv` | `Play-coop.cmd`, each session | no | Turns on the game's offline mode |
| `re-output\nucleus-session\commands-instN.txt` | `Play-coop.cmd`, each session | no, overwritten | What window N does in the menus |
| `nucleus\NoRestForTheWicked.js` | you | for developers | Nucleus handler |
| `mod\NrftwLocal\NrftwLocal.csproj` | you | for developers | Build settings, version, references |
| `global.json` | you | for developers | Version of the .NET SDK |

To change a value that `Play-coop.cmd` overwrites, change it in `tools\nucleus-coop.ps1`, in the list that starts with `@('General', 'TestAutoContinue'...`.

## 2. `Play-coop.cmd`

| Setting | Values | Default |
|---|---|---|
| `FRIENDLY_FIRE` | `yes`, `no` | `no` |
| `AUTO_ENTER` | `yes`, `no` | `yes` |
| `PLAYER2_DELAY` | 0 to 600 seconds | 45 |

Close the launcher window before editing. With `AUTO_ENTER=yes`, player 2 always waits until player 1 is in game, even at 0. With `AUTO_ENTER=no` (`-ManualMenu`), both windows stop on the main menu; player 1 enters their realm first, and player 2 enters any solo realm in their own menu to join player 1's world.

## 3. `tools\pc-settings.json`

Example: [`pc-settings.example.json`](../../config/pc-settings.example.json). Double each backslash. You can also run `Install.cmd` again instead of editing it.

## 4. Plugin: `nrftw.local.cfg` and `nrftw.local.instN.cfg`

Examples: [player 1](../../config/nrftw.local.inst1.example.cfg) and [player 2](../../config/nrftw.local.inst2.example.cfg). The plugin creates missing keys with their default value and a description.

### [General]

| Key | Default | Role |
|---|---|---|
| `Mode` | `Off` | `Off`: the plugin changes nothing. `Log`: logging, and offline features allowed. `Local`: also forces solo play. Set by the scripts |
| `SilenceNetwork` | `true` | When offline, cuts the game's residual network traffic |
| `SilenceCrashReports` | `true` | When offline, does not send crash reports |
| `TestAutoContinue` | `false` | Skips the intro and the title screen |
| `TestDriver` | `false` | Runs the command file below |
| `TestCommandsFile` | empty | Absolute path of the command file |
| `TestAllowCreateRealm` | `false` | The command file may create a local realm if there is none |
| `TestScreenshotDir` | temporary folder | Absolute folder for the pilot's screenshots |
| `ServerUrl` | `http://127.0.0.1:8080` | Left from an earlier approach, not used in co-op |

### [Instance], only in `instN` files

| Key | Default | Role |
|---|---|---|
| `DataStoreBase` | empty | Absolute folder that contains `inst1`, `inst2`... |
| `IndependentInput` | `true` | The gamepad works even if the window is not active |
| `GamepadSlot` | `-1` | 0 to 3. `-1`: window number minus 1. `-2`: no gamepad. The Nucleus handler writes it |
| `InheritMode` | `true` | Reads `Mode` from `nrftw.local.cfg` |

### [Coop], only in `instN` files

| Key | Default | Session value | Role |
|---|---|---|---|
| `LocalCoop` | `false` | `true` | Turns local co-op on |
| `LocalCoopHost` | `false` | `true` for player 1 | This window runs the relay |
| `LocalCoopPort` | `47015` | `47015` | Relay port, the same in all windows |
| `LocalCoopFriendlyFire` | `true` | from `FRIENDLY_FIRE` | **Must be the same in all windows**, otherwise the worlds diverge |
| `LocalCoopFakeStart` | `true` | `false` | `true` is an old test relay that cannot run a session |
| `LocalCoopPersistRealm` | `true` | `true` | The host saves the realm |
| `LocalCoopSpawnNearHost` | `true` | not changed | A player who joins a running session appears near the others |
| `LocalCoopAllowLan` | `false` | `false` | Accepts private addresses (RFC 1918). Never tested between two PCs |
| `LocalCoopBindAddress` | `127.0.0.1` | `127.0.0.1` | Address the relay listens on |
| `LocalCoopHostAddress` | `127.0.0.1` | `127.0.0.1` | Address the guest connects to |
| `LocalCoopDiag` | `false` | `false` | Detailed diagnostic log |
| `LocalCoopRelaySaveDir` | empty | empty | Writes the received save packets to this folder |
| `LocalCoopRelayInputDelta` | `false` | not changed | Compresses the inputs sent by the relay |
| `LocalCoopDistinctCharacterId` | `false` | `false` (`true` in `-ManualMenu`) | Derives a distinct remote character ID for instances >= 2 so players never collide even when picking a copied character manually |

## 5. `config_overrides.csv`

Example: [`config_overrides.example.csv`](../../config/config_overrides.example.csv). The game itself reads this file. It must not exist when you play online.

- Turn the offline mode on or off with `tools\enable-offline.ps1` and `tools\disable-offline.ps1`, not by hand.
- The first column is the drive of the game, for example `C:/`.
- The line `# nrftw-local offline` identifies our file. The handler refuses to start without it.

## 6. Command files (`commands-instN.txt`)

Example: [`commands-inst2.example.txt`](../../config/commands-inst2.example.txt). One command per line. `#` starts a comment.

| Command | Effect |
|---|---|
| `wait-menu` | Waits for the main menu |
| `select-character coop-last` | Chooses the last character played. Character identifiers after `:` are skipped |
| `ensure-solo-realm` | Chooses the last compatible realm |
| `wait-host 45` | Waits 45 seconds, and until player 1 is in game |
| `coop-start` | Enters the co-op session |

Other commands exist for tests: see `Pilot.cs`.

## 7. `NrftwLocal.csproj` and `global.json`

| Setting | Role |
|---|---|
| `Version` | Version of the DLL. Keep it equal to `PluginVersion` in `Plugin.cs` |
| `TargetFramework` = `net6.0` | Imposed by the runtime inside BepInEx. Do not raise it |
| `GameDir` | Game folder. Override it with `-p:GameDir="..."` |
| `InteropRef` | Game assemblies used by the code. Add a name here to use another one |
| `Deterministic`, `PathMap` | Same sources, same DLL, with no path of your PC in it |
| `global.json` | Requires a .NET SDK 8.0.428 or later, in the 8.0 series |
