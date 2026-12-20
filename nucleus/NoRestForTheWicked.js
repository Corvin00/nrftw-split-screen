// Nucleus Co-op handler for No Rest for the Wicked: nrftw-local project, OFFLINE local co-op (T-041, milestone J6).
// Copied to <Nucleus>\handlers\ by tools\install-nucleus-handler.ps1, which also writes the path of the game exe in it.
// A session goes through tools\nucleus-coop.ps1: it sets the offline mode and the co-op config, starts Nucleus, then restores everything.
//
// Compliance with decision D-007:
//   - no Steam emulator (UseGoldberg, NeedsSteamEmulation, SSE), no Steamless, no SteamStub DRM Patcher;
//   - no file written, replaced or copied in the original game folder: no proxy DLL, no steam_appid.txt,
//     no custom xinput (Hook.CustomDllEnabled = false), no hook at process start (HookInit);
//   - no linking of the game (SymlinkGame, HardlinkGame and HardcopyGame false): without elevation, Windows refuses symbolic
//     links, and a hard link shares the attributes of the original file;
//   - the game is registered in Nucleus through a STAGING FOLDER outside the game (tools\bin\nrftw-nucleus-staging): 70-byte dummy
//     exe + marker nrftw-nucleus-staging.txt (ExecutableContext). Nucleus applies to that folder, and not to the game folder,
//     its "unlock" of file attributes and its DPI compatibility value (HKCU registry). The original exe is started as is
//     through LauncherExe, with SteamAppId=1371980 in the environment of that process only (Steam ownership is still checked).
// What is used, and allowed by D-007: SetWindowHook, ResetWindows, StartArguments, environment variable SteamAppId.

Game.GameName = "No Rest for the Wicked (nrftw-local, offline co-op)";
Game.GUID = "NoRestForTheWickedLocal";
Game.ExecutableName = "NoRestForTheWicked.exe";
Game.ExecutableContext = ["nrftw-nucleus-staging.txt"];      // present only in the staging folder, never in the game
// Original game exe, started directly. Line rewritten by tools\install-nucleus-handler.ps1 (-GameDir).
Game.LauncherExe = "C:\\Program Files (x86)\\Steam\\steamapps\\common\\NoRestForTheWicked\\NoRestForTheWicked.exe";
// Folder of the instances' Player.log files (outside the game). Line rewritten by tools\install-nucleus-handler.ps1.
var nrftwLogDir = "C:\\nrftw-local\\re-output\\runs\\nucleus";
Game.SteamID = "1371980";
Game.MaxPlayers = 4;                    // the plugin accepts --nrftw-instance=1 to 4; tested with 2 (T-039, T-040)
Game.MaxPlayersOneMonitor = 4;
Game.ForceGameArch = "x64";
Game.Description = "Offline local co-op (nrftw-local project). Start the session with Play-coop.cmd, not directly. " +
    "Quit the game through its menus before stopping Nucleus. Steam must be running.";

// --- File system: nothing is linked, copied or written in the game ---
Game.SymlinkGame = false;
Game.HardlinkGame = false;
Game.HardcopyGame = false;
Game.SymlinkExe = false;
Game.SymlinkFolders = false;
Game.ChangeExe = false;
Game.CreateSteamAppIdByExe = false;

// --- Steam: never an emulator, never DRM removal (D-006, D-007) ---
Game.UseGoldberg = false;
Game.NeedsSteamEmulation = false;
Game.UseSteamless = false;
Game.UseSteamStubDRMPatcher = false;
Game.UseEACBypass = false;

// --- Environment: normal Windows profile (each instance's DataStore comes from the plugin, hook M6) ---
Game.UseNucleusEnvironment = false;
Game.LaunchAsDifferentUsers = false;
Game.LaunchAsDifferentUsersAlt = false;

// --- Launch ---
Game.StartArguments = "";               // replaced per instance in Game.Play (Context.StartArguments)
// (Game.ForceFinishOnPlay no longer exists in Nucleus 2.4.2. At the end of a session, Nucleus force-closes all the
//  NoRestForTheWicked processes: tools\nucleus-coop.ps1 therefore refuses to start if the game is already running.)
Game.PauseBetweenStarts = 10;           // seconds: lets instance 1 (relay host) take LogOutput.log and open the relay
Game.PauseBetweenProcessGrab = 5;       // seconds before looking for the started NoRestForTheWicked process
// NEVER write Game.KillMutex = []: an empty list makes Nucleus loop forever before instance 2 (seen on 2026-12-19).
Game.HookInit = false;
Game.RenameNotKillMutex = false;
Game.SetWindowHookStart = false;
Game.BlockRawInput = false;
Game.CMDLaunch = false;
Game.UseForceBindIP = false;

// --- Windows: Nucleus places and resizes each window in its part of the screen ---
Game.SupportsPositioning = true;
Game.SetWindowHook = true;              // the game does not resize itself (hook injected after launch, allowed by D-007)
Game.ResetWindows = true;
Game.KeepAspectRatio = false;
Game.Hook.ForceFocus = false;
Game.Hook.ForceFocusWindowName = "NoRestForTheWicked";   // title of the Unity window (productName in app.info)
Game.HookFocus = false;                 // not needed: the plugin reads the gamepad and the menus without the focus (M1, M4)
Game.FakeFocus = false;
Game.PreventWindowDeactivation = false;

// --- Inputs: XInput gamepads (one per instance) and at most one keyboard player ---
Game.SupportsKeyboard = true;
Game.SupportsMultipleKeyboardsAndMice = false;
Game.Hook.XInputEnabled = true;         // Nucleus lists the XInput gamepads: Player.GamepadId = XInput index (0 to 3)
Game.Hook.XInputReroute = false;
Game.Hook.DInputEnabled = false;
Game.Hook.SDL2Enabled = false;
Game.Hook.CustomDllEnabled = false;     // true by default in Nucleus: would copy an xinput1_3.dll next to the exe
Game.XInputPlusDll = [];
Game.UseX360ce = false;
Game.UseDevReorder = false;
Game.UseDInputBlocker = false;
Game.UseDirectX9Wrapper = false;

// Called by Nucleus for each player, before its instance is started.
Game.Play = function () {
    var n = Player.PlayerID + 1;                                       // --nrftw-instance=N (N = Nucleus index + 1)
    var gameDir = System.IO.Path.GetDirectoryName(Game.LauncherExe);
    // Nucleus's USERPROFILE, unchanged (UseNucleusEnvironment = false). The Environment.SpecialFolder enumeration cannot
    // be reached from Jint 2.11 ("SpecialFolder is undefined", seen by tools\tests\test-nucleus-handler.ps1).
    var localLow = String(System.Environment.GetEnvironmentVariable("USERPROFILE")) +
        "\\AppData\\LocalLow\\Moon Studios\\NoRestForTheWicked";

    // Safeguard (rule 5): local co-op only in the offline mode set by our scripts.
    var csv = localLow + "\\config_overrides.csv";
    if (!System.IO.File.Exists(csv)) {
        throw new Error("nrftw-local: offline mode inactive (config_overrides.csv missing). Start the session with Play-coop.cmd.");
    }
    var csvText = String(System.IO.File.ReadAllText(csv));
    if (csvText.indexOf("# nrftw-local offline") < 0 || csvText.indexOf("ForceOfflineMode") < 0) {
        throw new Error("nrftw-local: config_overrides.csv does not come from our scripts: launch refused.");
    }

    // Steam ownership is checked normally: only the environment variable of the process is set (D-007).
    // StartGame.exe creates the game without its own environment block: it inherits Nucleus's.
    System.Environment.SetEnvironmentVariable("SteamAppId", "1371980");

    // Gamepad of the instance: the one Nucleus assigned to the player (plugin hooks M2 and M3), -2 for the keyboard player.
    var slot = -2;
    if (!Player.IsKeyboardPlayer && Player.IsXInput && Player.GamepadId >= 0 && Player.GamepadId <= 3) {
        slot = Player.GamepadId;
    }
    var cfg = gameDir + "\\BepInEx\\config\\nrftw.local.inst" + n + ".cfg";
    if (System.IO.File.Exists(cfg)) {
        var lines = String(System.IO.File.ReadAllText(cfg)).split("\n");
        var found = false;
        for (var i = 0; i < lines.length; i++) {
            if (/^GamepadSlot\s*=/.test(lines[i])) {
                var eol = lines[i].charAt(lines[i].length - 1) === "\r" ? "\r" : "";
                lines[i] = "GamepadSlot = " + slot + eol;
                found = true;
            }
        }
        if (found) {
            System.IO.File.WriteAllText(cfg, lines.join("\n"));
        }
        Context.Log("nrftw-local instance " + n + ": GamepadSlot = " + slot + (found ? "" : " (line missing, plugin default N-1)"));
    } else {
        Context.Log("nrftw-local instance " + n + ": " + cfg + " missing (the plugin will create it, GamepadSlot = N-1)");
    }

    // Unity log specific to the instance, outside the game folder.
    var logDir = nrftwLogDir;
    System.IO.Directory.CreateDirectory(logDir);
    var logFile = logDir + "\\inst" + n + "-Player.log";

    Context.StartArguments = "--nrftw-instance=" + n +
        " -logFile \"" + logFile + "\"" +
        " -screen-fullscreen 0 -popupwindow" +
        " -screen-width " + Context.Width + " -screen-height " + Context.Height;
    Context.Log("nrftw-local instance " + n + ": " + Context.StartArguments);
};
