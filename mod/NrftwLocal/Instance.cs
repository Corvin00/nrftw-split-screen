using System;
using System.IO;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using Moon;

namespace NrftwLocal
{
    /// <summary>
    /// T-033 (J6): several instances on the same PC (docs/re/multi-instance.md §3.3 and §4.4).
    /// The instance number comes from the argument --nrftw-instance=N (N from 1 to 4). Without it: nothing changes.
    /// With it: own cfg (nrftw.local.inst&lt;N&gt;.cfg), own DataStore (M6), inputs without focus (M1 to M4, InputHooks.cs).
    /// M6 is a safeguard: it applies as soon as the argument is present, whatever Mode is, and stops the instance
    /// rather than letting it fall back on a shared DataStore.
    /// </summary>
    internal static class Instance
    {
        internal const string ArgPrefix = "--nrftw-instance=";
        internal const int MaxInstances = 4;

        /// <summary>0 = no argument (0.4.0 behaviour); otherwise 1 to 4.</summary>
        internal static int Number { get; private set; }
        internal static bool Active => Number > 0;
        /// <summary>Argument present but invalid: the instance is stopped (we do not know which DataStore to use).</summary>
        internal static string ArgError { get; private set; }

        internal static string CommonCfgPath => Path.Combine(Paths.ConfigPath, "nrftw.local.cfg");
        internal static string CfgPath => Active ? Path.Combine(Paths.ConfigPath, $"nrftw.local.inst{Number}.cfg") : CommonCfgPath;

        // ---------- options of the instance cfg ----------
        internal static ConfigEntry<string> DataStoreBase;
        internal static ConfigEntry<bool> IndependentInput;
        internal static ConfigEntry<int> GamepadSlot;
        internal static ConfigEntry<bool> InheritMode;

        // ---------- M6 state, prepared at load time (the prefix only reads these fields) ----------
        private static string s_target;      // <DataStoreBase>\inst<N>, validated
        private static string s_refusal;     // reason of the refusal, or null
        private static int s_firstCall;      // 0 until M6 has been called
        private static int s_checkLogged;
        private static int s_quitRequested;

        /// <summary>Reads the argument. Called first of all in Plugin.Load.</summary>
        internal static void ParseArgs()
        {
            Number = 0;
            ArgError = null;
            string[] args;
            try { args = Environment.GetCommandLineArgs(); }
            catch (Exception e) { ArgError = "cannot read the command line: " + e.Message; return; }
            foreach (string a in args)
            {
                if (a == null || !a.StartsWith(ArgPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                string v = a.Substring(ArgPrefix.Length).Trim();
                if (int.TryParse(v, out int n) && n >= 1 && n <= MaxInstances)
                {
                    if (Number != 0 && Number != n) { ArgError = $"several instance numbers ({Number} and {n})"; Number = 0; return; }
                    Number = n;
                }
                else
                {
                    ArgError = $"invalid value '{a}' (expected {ArgPrefix}1 to {MaxInstances})";
                    Number = 0;
                    return;
                }
            }
        }

        /// <summary>
        /// Prepares the instance cfg: copy of the common cfg, once only. The common cfg is never written
        /// by a numbered instance. Returns the path to open with ConfigFile.
        /// </summary>
        internal static string PrepareCfg(out string note)
        {
            note = null;
            if (!Active) return CommonCfgPath;
            string path = CfgPath;
            try
            {
                if (!File.Exists(path))
                {
                    if (File.Exists(CommonCfgPath))
                    {
                        File.Copy(CommonCfgPath, path, false); // no overwriting: if the other file appears in the meantime, an exception is thrown and that file is used
                        note = $"created by copying {Path.GetFileName(CommonCfgPath)}";
                    }
                    else note = "created (no common cfg: default values)";
                }
                else note = "existing";
            }
            catch (IOException) when (File.Exists(path)) { note = "existing (created in parallel)"; }
            return path;
        }

        internal static void BindOptions(ConfigFile cfg)
        {
            if (!Active) return;
            DataStoreBase = cfg.Bind("Instance", "DataStoreBase", "",
                "ABSOLUTE folder that contains inst1, inst2... (one DataStore per instance). Empty: the DataStorePath of config_overrides.csv. " +
                "The subfolder inst<N> must exist, otherwise the instance stops (M6 REFUSED).");
            IndependentInput = cfg.Bind("Instance", "IndependentInput", true,
                "Hooks M1 to M4: the gamepad GamepadSlot is read without the focus and the uGUI menus respond without the focus. Keyboard and mouse still need the focus.");
            GamepadSlot = cfg.Bind("Instance", "GamepadSlot", -1,
                "XInput slot (0 to 3) of this instance's gamepad. -1: N-1. Any other value outside 0..3 (for example -2) gives this instance no gamepad (keyboard player).");
            InheritMode = cfg.Bind("Instance", "InheritMode", true,
                "true: Mode is read (never written) from the common cfg nrftw.local.cfg, set by enable-offline.ps1 / disable-offline.ps1. false: Mode of this cfg.");
        }

        internal static int EffectiveGamepadSlot => GamepadSlot == null || GamepadSlot.Value == -1 ? Number - 1 : GamepadSlot.Value;

        /// <summary>Mode read from the common cfg, without opening it for writing. null if unreadable.</summary>
        internal static PluginMode? ReadCommonMode()
        {
            try
            {
                if (!File.Exists(CommonCfgPath)) return null;
                string section = "";
                foreach (string raw in File.ReadAllLines(CommonCfgPath))
                {
                    string l = raw.Trim();
                    Match s = Regex.Match(l, @"^\[(.+)\]$");
                    if (s.Success) { section = s.Groups[1].Value.Trim(); continue; }
                    if (section != "General") continue;
                    Match m = Regex.Match(l, @"^Mode\s*=\s*(\S*)\s*$");
                    if (m.Success && Enum.TryParse(m.Groups[1].Value, true, out PluginMode pm)) return pm;
                }
            }
            catch { }
            return null;
        }

        // =====================================================================================================
        // M6: one DataStore per instance
        // =====================================================================================================

        /// <summary>Validates the instance folder. To be called at load time, after BindOptions.</summary>
        internal static void PrepareDataStore()
        {
            if (!Active) return;
            try
            {
                string persistent = OfflineGate.SafePersistentPath();
                string dataPath = OfflineGate.SafeDataPath();
                bool? offline = OfflineGate.ReadCsvBool("ForceOfflineMode", dataPath, persistent);
                string csvDs = OfflineGate.ReadCsvString("SavesPath", dataPath, persistent)
                               ?? OfflineGate.ReadCsvString("DataStorePath", dataPath, persistent);

                if (offline != true)
                {
                    s_refusal = "ForceOfflineMode is not true in config_overrides.csv: several instances are only allowed offline (tools\\enable-offline.ps1)";
                    return;
                }
                string baseDir = (DataStoreBase?.Value ?? "").Trim();
                string baseSrc = "DataStoreBase (cfg d'instance)";
                if (baseDir.Length == 0) { baseDir = (csvDs ?? "").Trim(); baseSrc = "SavesPath of config_overrides.csv"; }
                if (baseDir.Length == 0) { s_refusal = "neither DataStoreBase nor SavesPath in the CSV: refusing to fall back to the usual saves"; return; }
                if (!Path.IsPathRooted(baseDir)) { s_refusal = $"relative base refused: {baseDir} ({baseSrc})"; return; }

                string target = Norm(Path.Combine(baseDir, "inst" + Number));
                string persistentNorm = Norm(persistent);
                string habitual = Norm(Path.Combine(persistent, "DataStore"));
                string habitualSaves = Norm(Path.Combine(persistent, "Saves"));
                string offlineCopy = Norm(Path.Combine(persistent, "NrftwLocal-Offline", "DataStore"));
                string game = Norm(Paths.GameRootPath);

                bool isPtrSave = false;
                if (Under(target, persistentNorm))
                {
                    string rel = target.Substring(persistentNorm.Length + 1);
                    int sep = rel.IndexOf('\\');
                    string top = sep >= 0 ? rel.Substring(0, sep) : rel;
                    isPtrSave = top.StartsWith("SavesPTR", StringComparison.OrdinalIgnoreCase);
                }

                if (Same(target, habitual) || Under(target, habitual) ||
                    Same(target, habitualSaves) || Under(target, habitualSaves) ||
                    isPtrSave)
                { s_refusal = $"{target} is (or is inside) the usual saves folder"; return; }
                if (Same(target, offlineCopy))
                { s_refusal = $"{target} is the offline copy itself"; return; }
                if (Same(target, game) || Under(target, game))
                { s_refusal = $"{target} is inside the game folder (rule 1)"; return; }
                if (!Directory.Exists(target))
                { s_refusal = $"missing folder: {target} (base: {baseSrc}). Create it, with a DataStore copied into it"; return; }

                s_target = target;
                HookUtil.Log.LogInfo($"[NrftwLocal] M6 instance {Number}: planned DataStore {target} (base: {baseSrc})");
            }
            catch (Exception e)
            {
                s_refusal = $"preparation error: {e.GetType().Name}: {e.Message}";
            }
        }

        internal static bool Refused => Active && s_target == null;
        internal static bool HooksVerified { get; private set; }
        internal static string RefusalReason => s_refusal ?? (ArgError != null ? "argument: " + ArgError : "path not prepared");

        internal static void Apply(Harmony harmony)
        {
            bool okA = HookUtil.TryPatch(harmony, "M6 ConfigurationOverrides.GetStringOverride",
                () => AccessTools.Method(typeof(ConfigurationOverrides), "GetStringOverride", new[] { typeof(string), typeof(bool) }),
                typeof(Instance), prefix: nameof(GetStringOverride_Prefix));

            // M6b: last safety net, checks the path really passed to the initialization of the saves.
            bool okB = HookUtil.TryPatch(harmony, "M6b OfflineSaveDataAPI.ExecuteInitializationMayBeThreaded",
                () => AccessTools.Method(typeof(Moon.Forsaken.OfflineSaveDataAPI), "ExecuteInitializationMayBeThreaded"),
                typeof(Instance), prefix: nameof(ExecuteInit_Prefix));

            if (Refused) Abort("M6 REFUSED " + RefusalReason);
            else if (!okA || !okB) Abort("M6 REFUSED hook M6 or M6b not installed: cannot guarantee a separate DataStore");
            else HooksVerified = true;
        }

        // Any thread: only reads prepared fields, no Unity API.
        private static bool GetStringOverride_Prefix(string key, ref string __result)
        {
            try
            {
                if (key != "SavesPath" && key != "DataStorePath") return true;
                if (s_target == null) return true; // refusal: M6b blocks the initialization
                __result = s_target;
                if (System.Threading.Interlocked.Exchange(ref s_firstCall, 1) == 0)
                    HookUtil.Log.LogInfo($"[NrftwLocal] M6 instance {Number}: effective DataStorePath = {s_target}");
                return false;
            }
            catch { return true; }
        }

        private static bool ExecuteInit_Prefix(string savesPathOverride)
        {
            try
            {
                string got = savesPathOverride == null ? null : Norm(savesPathOverride);
                if (s_target != null && got != null && Same(got, s_target))
                {
                    if (System.Threading.Interlocked.Exchange(ref s_checkLogged, 1) == 0)
                        HookUtil.Log.LogInfo($"[NrftwLocal] M6b instance {Number}: save initialization on {got} (verified)");
                    return true;
                }
                string why = s_target == null ? RefusalReason : $"received path {got ?? "null (usual saves)"} instead of {s_target}";
                Abort($"M6 REFUSED save initialization blocked: {why}");
                return false;
            }
            catch (Exception e)
            {
                Abort($"M6 REFUSED error in M6b ({e.GetType().Name}): initialization blocked");
                return false;
            }
        }

        /// <summary>Stops the instance before any save is loaded.</summary>
        internal static void Abort(string message)
        {
            try { HookUtil.Log.LogError("[NrftwLocal] " + message + ": stopping instance " + Number); } catch { }
            if (System.Threading.Interlocked.Exchange(ref s_quitRequested, 1) != 0) return;
            try
            {
                UnityEngine.Application.Quit();
                HookUtil.Log.LogInfo("[NrftwLocal] Application.Quit requested");
            }
            catch (Exception e)
            {
                // Application.Quit outside the main thread: exits the process (no save is loaded yet).
                try { HookUtil.Log.LogError($"[NrftwLocal] Application.Quit failed ({e.GetType().Name}): Environment.Exit(77)"); } catch { }
                Environment.Exit(77);
            }
        }

        private static string Norm(string p) => Path.GetFullPath(p.Replace('/', '\\')).TrimEnd('\\');
        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        private static bool Under(string a, string root) => a.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
    }
}
