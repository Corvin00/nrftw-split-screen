# Technical architecture document (TAD)

Offline local co-op for No Rest for the Wicked, NrftwLocal plugin 0.9.12.

Version française : [../fr/DAT.md](../fr/DAT.md). User guide: [DOCUMENTATION.md](DOCUMENTATION.md).

## 1. Purpose and scope

The game only offers co-op online, through the publisher's backend and Photon. This project lets two copies of the game, running on the same PC, share a world without either service.

**In scope**: 2-player split-screen co-op, offline, with progress kept.

**Out of scope**: online play, any advantage over other players, any session reachable from the Internet, and any bypass of game ownership.

## 2. Constraints

| No. | Constraint | Consequence |
|---|---|---|
| C1 | No original game file is modified | Additions only, from a closed list: `BepInEx\`, `dotnet\`, `winhttp.dll`, `doorstop_config.ini`, `.doorstop_version` |
| C2 | Steam DRM left intact | No Steam emulator, `steam_api64.dll` untouched, ownership checked at every launch |
| C3 | Offline only | The co-op and network silence hooks check the offline mode. Every Photon connection is refused |
| C4 | Usual progress protected | One save folder per instance, and a backup before each session |
| C5 | Reversible | Uninstalling compares the game with an inventory made before the installation |
| C6 | A single supported game version | The scripts check for buildid 22928553 |

## 3. Technical context

| Item | Value |
|---|---|
| Engine | Unity 6000.1.15, scripts compiled to native code (IL2CPP) |
| Simulation | Photon Quantum: deterministic, each client computes the same world from the same inputs |
| Mod loader | BepInEx 6, build be.794, for IL2CPP x64 |
| Plugin | C# (.NET 6), Harmony and Il2CppInterop |
| Split screen | Nucleus Co-op, with a JavaScript handler provided by the project |
| Scripts | Windows PowerShell 5.1 and `.cmd` files |

Determinism is the key property: the relay does not need to simulate the game. It only has to give everyone the same inputs, in the same order.

## 4. Overview

```mermaid
flowchart LR
    U["Play-coop.cmd"] --> S["nucleus-coop.ps1<br/>prepares and restores"]
    S --> N["Nucleus Co-op<br/>windows and gamepads"]
    N --> G1
    N --> G2
    subgraph G1["Instance 1: player 1, host"]
        Q1["Game and simulation"] <--> P1["Plugin"]
        P1 <--> R["Relay<br/>127.0.0.1:47015"]
    end
    subgraph G2["Instance 2: player 2, guest"]
        Q2["Game and simulation"] <--> P2["Plugin"]
    end
    P2 <-->|local TCP| R
    G1 --> D1[("inst1")]
    G2 --> D2[("inst2")]
```

Each instance runs the whole game. Instance 1 also carries the relay, which plays the part of the Photon server.

## 5. Components

### 5.1 Plugin (`mod\NrftwLocal`)

| File | Responsibility |
|---|---|
| `Plugin.cs` | Entry point, configuration, setup order |
| `Instance.cs` | Instance number, own configuration, own save folder (M6) |
| `InputHooks.cs` | One gamepad per instance, read even without focus (M1 to M5) |
| `Coop.cs` | Replacement of the Photon transport, session life cycle, refusal of every Photon connection |
| `CoopRelay.cs` | Relay: joining, ticks, commands, save cycles |
| `CoopNet.cs` | Address filter (loopback, private addresses as an option) |
| `CoopSpawn.cs` | Spawns the joiner close to a player already present |
| `CoopSaves.cs` | Writes the host's realm, waits for the last saves |
| `FriendlyFire.cs` | Friendly fire |
| `CoopHouse.cs` | Guest list of the house and of its chests |
| `DeviceSettingsPerInstance.cs` | Sound and display settings per instance |
| `NetSilence.cs` | Cuts residual traffic when offline (H1 to H5) |
| `SoloGuards.cs` | Safeguards: multiplayer sessions blocked outside local co-op |
| `Pilot.cs`, `AutoContinue.cs` | Drive the menus until the game is entered |
| `InputDiag.cs`, `HookUtil.cs` | Read-only diagnostics, shared tools |

### 5.2 Scripts (`tools`)

| Group | Scripts |
|---|---|
| Installation | `install-portable`, `install-bepinex`, `deploy-mod`, `install-nucleus-handler`, `nucleus-profile`, `uninstall-mod` |
| Session | `nucleus-coop`, `enable-offline`, `disable-offline`, `offline-status` |
| Safety and checks | `backup-saves`, `compare-saves`, `coop-check` |
| Build | `recompile` |
| Libraries | `lib\game-files`, `lib\offline` |

### 5.3 Nucleus handler (`nucleus\NoRestForTheWicked.js`)

It starts the original executable with `--nrftw-instance=N`, places the windows and passes on the chosen gamepad. The game is declared in Nucleus through a 70-byte dummy executable in a separate folder. Nucleus changes the file attributes of whatever folder is declared to it, so the real game folder is never targeted.

## 6. Life of a session

### 6.1 Preparation

1. Checks: Steam running, game and Nucleus closed, game version, plugin and handler present.
2. Backup of `Saves\` and `DataStore\`.
3. Offline mode: a `config_overrides.csv` file is written to LocalLow (`ForceOfflineMode=true` and `DataStorePath`). The game itself provides this mechanism.
4. Configuration of each instance, after copying the old one.
5. Nucleus is started, with `SteamAppId` in its own environment only.

### 6.2 Entering the game

```mermaid
sequenceDiagram
    participant J1 as Instance 1 (host)
    participant R as Relay
    participant J2 as Instance 2 (guest)
    J1->>R: StartRequest
    R-->>J1: SimulationStart
    J1->>J1: in game, "host ready" signal
    J2->>J2: waits for the signal and the configured delay
    J2->>R: StartRequest
    R->>J1: snapshot request
    J1-->>R: snapshot of the world
    R-->>J2: SimulationStart, snapshot, missing inputs
    loop every tick (60 per second)
        J1->>R: player 1 inputs
        J2->>R: player 2 inputs
        R-->>J1: confirmed inputs
        R-->>J2: confirmed inputs
    end
```

Without the "host ready" signal, a guest entering first would open its own realm, which could then replace the host's.

If a player's inputs arrive too late, the relay replaces them so as not to block the other player.

### 6.3 Saving

1. Each simulation produces a save cycle.
2. The relay compares the participants' checksums, then validates the cycle.
3. Each instance writes its own character: this is the normal behaviour of the game.
4. The host also writes the realm. Online, only the backend would do it, so the plugin takes care of it with the game's own functions.

### 6.4 End of the session

On departure, the game requests one last save and waits for the relay's answer. The relay and the channel therefore stay open until then.

| Safeguard | Delay |
|---|---|
| No answer possible (channel closed, player already removed) | 3 s |
| Answer missing | 20 s |
| Game still blocked | 90 s, then the process is forced to stop |

These delays apply when quitting straight from the game (version 0.9.9, not tried in game yet). The script then puts the configuration files back exactly as they were, turns the offline mode off and checks the game folder.

## 7. Interfaces

### 7.1 Local channel

TCP on `127.0.0.1:47015`, little-endian. Each frame holds a length (`int32`), a type (`byte`), then its content.

| Type | Name | Content |
|---|---|---|
| 1 | HELLO | actor number, protocol version |
| 2 | EVENT | code, flags, sender, targets, data |
| 3 | PING | timestamp |
| 4 | PONG | timestamp |

EVENT carries the game's original messages. Codes 100 to 103: Quantum. Codes 7 to 13: saves and game events. The content is read and written with the game's own serializers.

### 7.2 Hooks in the game

| Family | Target | Role |
|---|---|---|
| K1 to K6 | Photon connections | Refused, whatever the address |
| T1 to T23 | `SessionHandlerOnline`, `Session`, `QuitGame` | Transport, joining, leaving, logging |
| C0 to C3 | `SaveDataHandler`, `Core` | Realm persistence, waiting for writes |
| S1, S2 | `QuantumGame.AddPlayer`, inputs | Spawn point, testing |
| M1 to M6b | Gamepads, menus, save folder | Separation of the instances |
| D1 to D3 | `PlayerPrefs` | Device settings per instance |
| T50 | `DamageAPI.IgnoreDamageRequest` | Friendly fire |
| H1 to H5b | HTTP, Photon ping, telemetry, crash reports | Network silence when offline |
| A to C | Realm and sessions | Solo safeguards |

Each hook is installed inside a protected block. On failure, a `hook X FAILED` line is written to the log and the game carries on.

### 7.3 Synchronization between instances

The named Windows event `Local\nrftw-local-host-ingame-<port>` signals that the host is in game. It disappears with the host's process.

## 8. Data

| Data | Location | Lifetime |
|---|---|---|
| Co-op saves | `LocalLow\Moon Studios\NoRestForTheWicked\NrftwLocal-Instances\instN` | Permanent, kept when uninstalling |
| Offline mode | `LocalLow\Moon Studios\NoRestForTheWicked\config_overrides.csv` | One session |
| Plugin configuration | `<game>\BepInEx\config\nrftw.local*.cfg` | Restored after each session |
| Sound and display settings | HKCU registry, values `DeviceSettings_Key.nrftw-instN` | Removed when uninstalling |
| PC locations | `tools\pc-settings.json` | Permanent |
| Inventory of the original game | `tools\game-files-baseline.txt` | Permanent |
| Backups | `backups\` | To be deleted by hand |
| Logs | `<game>\BepInEx\LogOutput*.log`, `re-output\runs\` | To be deleted by hand |

## 9. Security

- **Network**: by default the relay only listens on `127.0.0.1`. The LAN option only accepts private RFC 1918 addresses. A public address is always refused.
- **No encryption or authentication** on the local channel. This is acceptable on loopback. With the LAN option, any device on the private network could connect: only enable it on a trusted network.
- **Downloads**: BepInEx (SHA-256) and the .NET SDK (SHA-512) are refused if their hash does not match.
- **Privileges**: no administrator rights. The firewall, the antivirus, the `hosts` file and the certificates are not modified.
- **PowerShell policy**: the `.cmd` files use `-ExecutionPolicy Bypass` for their own process only. The scripts can be read before running them.
- **Personal data**: building the archive fails if a file contains the author's user name, e-mail address or a Steam identifier.

## 10. Build

- Sources: `mod\NrftwLocal\*.cs` and `NrftwLocal.csproj`. SDK pinned by `global.json` (8.0.428).
- The references come from `<game>\BepInEx\core` and `interop`. They are installed or generated on the PC, never shipped.
- Deterministic build: no local path and no git information in the DLL.
- `Rebuild.cmd` builds, compares with the shipped DLL and installs.

The comments mention `T-xxx` and `D-xxx` numbers (project tasks and decisions) and `docs/re/…` files. These analysis notes about the game are not part of the archive.

## 11. Verification

| Check | Result |
|---|---|
| Real 2-player sessions, up to version 0.9.7 | Synchronized with no mismatch; one session of nearly 2 h 30 min with 17,482 comparisons and 146 saves without error |
| Installation, prepared session and uninstallation in a simulated environment (0.9.9) | 16 checks out of 16 passed |
| Rebuild in a simulated environment, with a real download of the compiler | Passed, DLL identical to the shipped one |
| Version 0.9.11 in game, short 2-player sessions | Synchronized with no mismatch, house sharing works (kept after a restart) |
| Version 0.9.12 (same code, two log texts translated) in game | Not done yet |
| Installation on a PC other than the development one | Not done yet |

`coop-check.ps1` repeats the synchronization, save and network checks after each session.

## 12. Limits and risks

| Risk | Effect | Response |
|---|---|---|
| Game update | Invalid hooks | Version checked before installation and session. The mod must be adapted |
| Game physics grid full (defect of the game, seen in one session) | Possible crash | Reported by `coop-check`. Not fixed, so as not to risk desynchronizing the players |
| The host leaves before the guest | The guest's last save may be lost | Have the guest leave first |
| Simulation setting that differs between instances | Diverging worlds | The launcher writes the same value everywhere |
| Antivirus | `winhttp.dll` quarantined | User action, see the troubleshooting section |
| More than 2 players, or LAN between two PCs | Unknown behaviour | Never tested |

## 13. Decisions

| Decision | Reason |
|---|---|
| In-memory plugin rather than modified files or the `hosts` file | Reversible, no administrator rights |
| The game's own offline mode rather than a fake backend | Already provided by the game, nothing to emulate |
| Relay inside instance 1 rather than in a separate program | Reuses the game's serializers, a single binary to maintain |
| Two processes rather than two players in one | A single process was only partly feasible |
| No Steam emulator | Respects the DRM |
| Nucleus Co-op for the split screen | Already handles the windows and the gamepad assignment |

## 14. Glossary

| Term | Meaning |
|---|---|
| Actor | Client connected to the relay, numbered 1 to 4 |
| Checksum | Fingerprint of the world, compared between players to detect a mismatch |
| DataStore | Folder where the game keeps characters and realms |
| Hook | Plugin code run before or after a function of the game |
| Host, guest | Instance 1, which carries the relay and the world; instance 2, which joins it |
| Instance | One running copy of the game |
| Interop | DLLs generated by BepInEx to call the game's native code |
| Realm | World of the game, with its progress |
| Snapshot | Complete state of the world, sent to a joiner |
| Tick | One simulation step, 60 per second |
