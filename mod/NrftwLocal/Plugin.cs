using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

namespace NrftwLocal
{
    public enum PluginMode
    {
        /// <summary>The plugin does nothing (default).</summary>
        Off,
        /// <summary>Logging only, no redirection.</summary>
        Log,
        /// <summary>Redirection to the local server.</summary>
        Local,
    }

    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class Plugin : BasePlugin
    {
        public const string PluginGuid = "nrftw.local";
        public const string PluginName = "NrftwLocal";
        public const string PluginVersion = "0.9.12";

        internal static Plugin Instance { get; private set; }

        public ConfigFile LocalConfig { get; private set; }
        /// <summary>Mode entry of the open cfg (common or instance).</summary>
        public ConfigEntry<PluginMode> ModeEntry { get; private set; }
        /// <summary>Effective mode, fixed at load time (with an instance: inherited from the common cfg if InheritMode).</summary>
        public PluginMode Mode { get; private set; }
        public ConfigEntry<string> ServerUrl { get; private set; }
        public ConfigEntry<bool> TestAutoContinue { get; private set; }
        public ConfigEntry<bool> TestDriver { get; private set; }
        public ConfigEntry<bool> TestAllowCreateRealm { get; private set; }
        public ConfigEntry<string> TestScreenshotDir { get; private set; }
        public ConfigEntry<string> TestCommandsFile { get; private set; }
        public ConfigEntry<bool> SilenceNetwork { get; private set; }
        public ConfigEntry<bool> SilenceCrashReports { get; private set; }

        public Harmony Harmony { get; private set; }

        public override void Load()
        {
            Instance = this;

            // T-033: instance number (--nrftw-instance=N). Without the argument: common cfg, as in 0.4.0.
            NrftwLocal.Instance.ParseArgs();
            string cfgPath = NrftwLocal.Instance.PrepareCfg(out string cfgNote);

            LocalConfig = new ConfigFile(cfgPath, true);
            ModeEntry = LocalConfig.Bind("General", "Mode", PluginMode.Off,
                "Off: the plugin does nothing. Log: logging only. Local: redirects to the local server.");
            ServerUrl = LocalConfig.Bind("General", "ServerUrl", "http://127.0.0.1:8080",
                "Address of the local server (used in Local mode).");
            TestAutoContinue = LocalConfig.Bind("General", "TestAutoContinue", false,
                "Automated tests only: skips the intro and the title screen unattended, up to the main menu.");

            TestDriver = LocalConfig.Bind("General", "TestDriver", false,
                "Automated tests only: runs the script BepInEx\\nrftw-test\\commands.txt (pilot, T-017). If false, no pilot patch is installed.");
            TestAllowCreateRealm = LocalConfig.Bind("General", "TestAllowCreateRealm", false,
                "Pilot: ensure-solo-realm may create a local realm (CreateRealmOffline) if it finds none.");
            TestScreenshotDir = LocalConfig.Bind("General", "TestScreenshotDir", Path.Combine(Path.GetTempPath(), "nrftw-local-captures"),
                "Pilot: ABSOLUTE folder for screenshots (refused if it is inside the game folder).");
            TestCommandsFile = LocalConfig.Bind("General", "TestCommandsFile", "",
                "Pilot: script to run (absolute path). Empty: BepInEx\\nrftw-test\\commands.txt.");

            SilenceNetwork = LocalConfig.Bind("General", "SilenceNetwork", true,
                "Offline only (ForceOfflineMode and official backend off, checked on every call; Mode other than Off): " +
                "turns off the old gatekeeper, the Photon region ping and Amplitude, and rewrites any request to an official host to 127.0.0.1:9 (T-024).");
            SilenceCrashReports = LocalConfig.Bind("General", "SilenceCrashReports", true,
                "Offline only (same conditions): does not send the Backtrace error reports and metrics. false to keep them.");

            NrftwLocal.Instance.BindOptions(LocalConfig);
            if (NrftwLocal.Instance.Active) Coop.Bind(LocalConfig); // T-037: [Coop] options, instance cfg only

            Mode = ModeEntry.Value;
            string modeSrc = "cfg";
            if (NrftwLocal.Instance.Active && NrftwLocal.Instance.InheritMode.Value)
            {
                PluginMode? common = NrftwLocal.Instance.ReadCommonMode();
                Mode = common ?? PluginMode.Off;
                modeSrc = common.HasValue ? "inherited from nrftw.local.cfg" : "common cfg unreadable: Off";
            }

            Harmony = new Harmony(PluginGuid);

            Log.LogInfo($"[NrftwLocal] loaded v{PluginVersion} mode={Mode} ({modeSrc}) testAutoContinue={TestAutoContinue.Value} " +
                        $"testDriver={TestDriver.Value} testAllowCreateRealm={TestAllowCreateRealm.Value} " +
                        $"silenceNetwork={SilenceNetwork.Value} silenceCrashReports={SilenceCrashReports.Value}");

            if (NrftwLocal.Instance.ArgError != null)
            {
                // Argument present but invalid: we do not know which DataStore to use, so we use none.
                Log.LogError($"[NrftwLocal] invalid instance argument: {NrftwLocal.Instance.ArgError}");
                NrftwLocal.Instance.Abort("M6 REFUSED invalid instance argument");
                return;
            }
            if (NrftwLocal.Instance.Active)
            {
                Log.LogInfo($"[NrftwLocal] instance {NrftwLocal.Instance.Number}: cfg {Path.GetFileName(cfgPath)} ({cfgNote}); " +
                            $"IndependentInput={NrftwLocal.Instance.IndependentInput.Value} GamepadSlot={NrftwLocal.Instance.EffectiveGamepadSlot} " +
                            $"DataStoreBase='{NrftwLocal.Instance.DataStoreBase.Value}'");
            }

            try
            {
                // T-033: per-instance DataStore safeguard, independent of Mode (otherwise two instances would share the saves).
                if (NrftwLocal.Instance.Active)
                {
                    NrftwLocal.Instance.PrepareDataStore();
                    NrftwLocal.Instance.Apply(Harmony);
                    if (NrftwLocal.Instance.Refused) return; // stop requested: no other hook
                    DeviceSettingsPerInstance.Apply(Harmony); // T-055
                    if (NrftwLocal.Instance.IndependentInput.Value)
                    {
                        InputHooks.Apply(Harmony, NrftwLocal.Instance.EffectiveGamepadSlot);
                        InputDiag.Apply(Harmony); // T-046, read only
                    }
                    else
                        Log.LogInfo("[NrftwLocal] IndependentInput=false: hooks M1 to M4 not applied");

                    // T-037: offline local co-op (LocalCoop = true), independent of Mode; otherwise nothing is installed.
                    Coop.Init(Harmony);
                }

                if (Mode != PluginMode.Off)
                {
                    SoloGuards.Apply(Harmony);
                    // T-024: residual offline network traffic. The hooks check by themselves, on every call, that the game is offline.
                    if (SilenceNetwork.Value || SilenceCrashReports.Value)
                        NetSilence.Apply(Harmony, SilenceNetwork.Value, SilenceCrashReports.Value);
                }

                // Explicit test option, independent of the mode.
                if (TestAutoContinue.Value)
                    AutoContinue.Apply(Harmony);

                // Test pilot (T-017), explicit option.
                if (TestDriver.Value)
                {
                    Pilot.ScreenshotDir = TestScreenshotDir.Value;
                    Pilot.CommandsFile = TestCommandsFile.Value;
                    Pilot.Apply(Harmony);
                    if (Coop.Configured) CoopSpawn.InitWalk(Harmony); // T-039b: walk-to-ally (pilot + co-op only)
                }
            }
            catch (Exception e)
            {
                Log.LogError($"[NrftwLocal] error while applying the hooks: {e}");
                if (NrftwLocal.Instance.Active && !NrftwLocal.Instance.HooksVerified)
                    NrftwLocal.Instance.Abort("M6 REFUSED exception while installing the instance hooks");
            }
        }
    }
}
