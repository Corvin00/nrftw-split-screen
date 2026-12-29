using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using HarmonyLib;
using Moon.TheLoop;

namespace NrftwLocal
{
    /// <summary>
    /// T-024: residual network traffic in offline mode (docs/re/offline-residual.md, T-020).
    /// Hooks H1 to H5 only act if Mode != Off AND the game is really running offline, a condition
    /// evaluated on every call (OfflineGate). Official backend active: nothing is changed (rule 5).
    /// The prefixes never throw (Il2CppInterop native boundary): on error, the original call goes through.
    /// </summary>
    internal static class NetSilence
    {
        private const string Blocked = "http://127.0.0.1:9/blocked";

        // Official domains, built from pieces (no full name in the sources or in the commands).
        private static readonly string[] s_officialHosts =
        {
            "moon" + "backend" + ".net",
            "norestforthe" + "wicked" + "backend" + ".net",
        };

        internal static void Apply(HarmonyLib.Harmony harmony, bool silenceNetwork, bool silenceCrashReports)
        {
            OfflineGate.Init();

            if (silenceNetwork)
            {
                // H1/H2: AwsBackend and ForsakenBackendSystemClient were removed in the experimental build (replaced by MoonBackendNew,
                // which stays null when ForceOfflineMode=true). Guard HttpClient.SendAsync on official hosts as belt-and-suspenders H2.
                PatchHttpSendAsync(harmony);
                // H3: RegionFetcher.EnsureConnectedAndPing
                Patch(harmony, "H3 RegionFetcher.EnsureConnectedAndPing", "__forsaken", "Moon.Network.RegionFetcher.RegionFetcher", "EnsureConnectedAndPing", 0, nameof(EnsureConnectedAndPing_Prefix));
                // H4: Amplitude
                Patch(harmony, "H4 AmplitudeIndexer.AddEntry", "moon.telemetria", "Moon.Telemetria.AmplitudeIndexer", "AddEntry", 1, nameof(AddEntry_Prefix));
                Patch(harmony, "H4 AmplitudeIndexer.SendData", "moon.telemetria", "Moon.Telemetria.AmplitudeIndexer", "SendData", 0, nameof(SendData_Prefix));
                Patch(harmony, "H4 AmplitudeIndexer.InitializeConnection", "moon.telemetria", "Moon.Telemetria.AmplitudeIndexer", "InitializeConnection", 0, nameof(InitializeConnection_Prefix));
            }
            else
            {
                HookUtil.Log.LogInfo("[NrftwLocal] SilenceNetwork=false: hooks H1 to H4 not applied");
            }

            if (silenceCrashReports)
            {
                // H5: Backtrace (RVA 0xAE6440, 0xAF2BC0, 0xAF2620). No --disableBacktrace: the Steam launch is not changed.
                Patch(harmony, "H5 BacktraceClient.SendReport", "Backtrace.Unity", "Backtrace.Unity.BacktraceClient", "SendReport", 2, nameof(SendReport_Prefix));
                Patch(harmony, "H5 BacktraceMetrics.Send", "Backtrace.Unity", "Backtrace.Unity.Services.BacktraceMetrics", "Send", 0, nameof(MetricsSend_Prefix));
                Patch(harmony, "H5 BacktraceMetrics.SendStartupEvent", "Backtrace.Unity", "Backtrace.Unity.Services.BacktraceMetrics", "SendStartupEvent", 0, nameof(SendStartupEvent_Prefix));
                // H5b (T-038): the metrics queue (MetricsSubmissionQueue) posts through the IBacktraceHttpClient interface without going through
                // BacktraceMetrics.Send: a TLS connection to Backtrace's event service was seen at startup (T-038 reference
                // launch). BacktraceHttpClient.Post(url, BacktraceJObject, onComplete) (RVA 0xAF97A0) is the only sender of the metrics.
                Patch(harmony, "H5b BacktraceHttpClient.Post(url, json, onComplete)", "Backtrace.Unity", "Backtrace.Unity.Model.BacktraceHttpClient", "Post", 3, nameof(HttpPost3_Prefix));
            }
            else
            {
                HookUtil.Log.LogInfo("[NrftwLocal] SilenceCrashReports=false: hooks H5 not applied (Backtrace reports kept)");
            }
        }

        private static void PatchHttpSendAsync(HarmonyLib.Harmony harmony)
        {
            HookUtil.TryPatch(harmony, "H2 HttpClient.SendAsync(request, completionOption, cancellationToken)", () =>
            {
                var t = typeof(Il2CppSystem.Net.Http.HttpClient);
                return t.GetMethods(BindingFlags.Instance | BindingFlags.Public)
                    .FirstOrDefault(m => m.Name == "SendAsync" && m.GetParameters().Length == 3 &&
                                         m.GetParameters()[0].ParameterType == typeof(Il2CppSystem.Net.Http.HttpRequestMessage));
            }, typeof(NetSilence), prefix: nameof(HandleSendAsync1_Prefix));
        }

        /// <summary>Target found by type name (internal game types: no compile-time reference) and parameter count.</summary>
        private static void Patch(HarmonyLib.Harmony harmony, string hook, string assembly, string typeName, string method, int paramCount, string prefix)
        {
            HookUtil.TryPatch(harmony, hook, () =>
            {
                // Interop assembly loaded explicitly (TypeByName only sees the assemblies already loaded).
                Assembly asm = Assembly.Load(new AssemblyName(assembly));
                Type t = asm.GetType(typeName, false) ?? asm.GetType("Il2Cpp" + typeName, false) ?? AccessTools.TypeByName(typeName);
                if (t == null) throw new TypeLoadException($"type {typeName} not found in the interop");
                MethodInfo[] found = t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    .Where(m => m.Name == method && m.GetParameters().Length == paramCount).ToArray();
                if (found.Length != 1) throw new MissingMethodException($"{typeName}.{method}/{paramCount}: {found.Length} candidat(s)");
                return found[0];
            }, typeof(NetSilence), prefix: prefix);
        }

        // ---------- logging: once per kind, then every 50 occurrences ----------
        private static readonly Dictionary<string, int> s_counts = new Dictionary<string, int>();

        private static void Silenced(string hook, string detail)
        {
            try
            {
                int n;
                lock (s_counts)
                {
                    s_counts.TryGetValue(hook, out n);
                    n++;
                    s_counts[hook] = n;
                }
                if (n == 1 || n % 50 == 0)
                    HookUtil.Log.LogInfo($"[NrftwLocal] silence {hook} {detail} (n={n})");
            }
            catch { /* never throw from a prefix */ }
        }

        // ---------- H1 ----------
        private static bool SetOffline_Prefix(bool offline)
        {
            try
            {
                if (offline) return true;                 // switch to offline: left as is
                if (!OfflineGate.Active("H1")) return true; // official backend possible: we touch nothing
                Silenced("H1", "AwsBackend.SetOffline(false) ignored: the old gatekeeper stays offline");
                return false;
            }
            catch { return true; }
        }

        // ---------- H2 ----------
        private static void HandleSendAsync1_Prefix(Il2CppSystem.Net.Http.HttpRequestMessage request) => GuardRequest(request);
        private static void HandleSendAsync2_Prefix(Il2CppSystem.Net.Http.HttpRequestMessage request) => GuardRequest(request);

        private static void GuardRequest(Il2CppSystem.Net.Http.HttpRequestMessage request)
        {
            try
            {
                if (request == null) return;
                Il2CppSystem.Uri uri = request.RequestUri;
                if (uri == null || !uri.IsAbsoluteUri) return;
                string host = uri.Host ?? "";
                bool official = false;
                foreach (string h in s_officialHosts)
                    if (host.IndexOf(h, StringComparison.OrdinalIgnoreCase) >= 0) { official = true; break; }
                if (!official) return;
                if (!OfflineGate.Active("H2")) return;
                string method = request.Method?.ToString() ?? "?";
                request.RequestUri = new Il2CppSystem.Uri(Blocked);
                // We log the host and the path, never the request (headers: keys, tokens).
                Silenced("H2", $"{method} request to an official host ({MaskHost(host)}{uri.AbsolutePath}) rewritten to {Blocked}");
            }
            catch (Exception e)
            {
                try { HookUtil.Log.LogError($"[NrftwLocal] H2 error: {e.GetType().Name}: {e.Message}"); } catch { }
            }
        }

        /// <summary>First label kept, the rest masked (no full domain name in the logs).</summary>
        private static string MaskHost(string host)
        {
            int dot = host.IndexOf('.');
            string first = dot > 0 ? host.Substring(0, dot) : host;
            foreach (string h in s_officialHosts)
                if (host.EndsWith(h, StringComparison.OrdinalIgnoreCase))
                    return first + ".<" + (h.StartsWith("moon") ? "moonbackend" : "backend") + ">";
            return first + ".<official>";
        }

        // ---------- H3 ----------
        private static bool EnsureConnectedAndPing_Prefix()
        {
            try
            {
                if (!OfflineGate.Active("H3")) return true;
                Silenced("H3", "RegionFetcher.EnsureConnectedAndPing ignored: no ping of the Photon regions");
                return false;
            }
            catch { return true; }
        }

        // ---------- H4 ----------
        private static bool AddEntry_Prefix()
        {
            try
            {
                if (!OfflineGate.Active("H4")) return true;
                Silenced("H4.AddEntry", "AmplitudeIndexer.AddEntry ignored: telemetry event not queued");
                return false;
            }
            catch { return true; }
        }

        private static bool SendData_Prefix()
        {
            try
            {
                if (!OfflineGate.Active("H4")) return true;
                Silenced("H4.SendData", "AmplitudeIndexer.SendData ignored: nothing sent");
                return false;
            }
            catch { return true; }
        }

        private static bool InitializeConnection_Prefix(ref bool __result)
        {
            try
            {
                if (!OfflineGate.Active("H4")) return true;
                __result = false;
                Silenced("H4.InitializeConnection", "AmplitudeIndexer.InitializeConnection -> false: no connection opened");
                return false;
            }
            catch { return true; }
        }

        // ---------- H5 ----------
        private static bool SendReport_Prefix()
        {
            try
            {
                if (!OfflineGate.Active("H5")) return true;
                Silenced("H5.SendReport", "BacktraceClient.SendReport ignored: report not sent");
                return false;
            }
            catch { return true; }
        }

        private static bool MetricsSend_Prefix()
        {
            try
            {
                if (!OfflineGate.Active("H5")) return true;
                Silenced("H5.MetricsSend", "BacktraceMetrics.Send ignored");
                return false;
            }
            catch { return true; }
        }

        private static bool HttpPost3_Prefix()
        {
            try
            {
                if (!OfflineGate.Active("H5")) return true;
                Silenced("H5b.Post", "BacktraceHttpClient.Post (metrics) ignored: no connection");
                return false;
            }
            catch { return true; }
        }

        private static bool SendStartupEvent_Prefix()
        {
            try
            {
                if (!OfflineGate.Active("H5")) return true;
                Silenced("H5.SendStartupEvent", "BacktraceMetrics.SendStartupEvent ignored");
                return false;
            }
            catch { return true; }
        }
    }

    /// <summary>
    /// "Is the game really running offline?", evaluated on every call:
    ///  1. Mode == Off: no (the plugin does nothing);
    ///  2. ViewFrame.Active exists: ViewFrame.MoonBackendNew not null => no (official backend active, rule 5);
    ///     otherwise the value the game itself reads: ConfigurationOverrides.ForceOfflineMode (RVA 0x8781D90);
    ///  3. no ViewFrame yet (very beginning of the launch): the plugin reads config_overrides.csv,
    ///     with the same rules as the game (persistentDataPath then StreamingAssets, header, '#', Path filter).
    /// Any error answers "no": when in doubt, we touch nothing.
    /// </summary>
    internal static class OfflineGate
    {
        private static bool s_csvOffline;
        private static string s_csvSource = "not read";
        private static int s_cachedForce = -1; // ForceOfflineMode read in the game (does not change during play)
        private static string s_lastState;
        private static readonly object s_lock = new object();

        internal static void Init()
        {
            try
            {
                string dataPath = SafeDataPath();
                string persistent = SafePersistentPath();
                bool? v = null;
                string src = "no file";
                foreach (string dir in new[] { persistent, Path.Combine(Paths.GameRootPath, "NoRestForTheWicked_Data", "StreamingAssets") })
                {
                    if (string.IsNullOrEmpty(dir)) continue;
                    string f = Path.Combine(dir, "config_overrides.csv");
                    bool? r = ReadForceOffline(f, dataPath);
                    if (r.HasValue) { v = r; src = f; }
                }
                s_csvOffline = v ?? false;
                s_csvSource = src;
                HookUtil.Log.LogInfo($"[NrftwLocal] silence: config_overrides.csv => ForceOfflineMode={(v.HasValue ? v.Value.ToString() : "absent")} ({src})");
            }
            catch (Exception e)
            {
                s_csvOffline = false;
                HookUtil.Log.LogWarning($"[NrftwLocal] silence: cannot read config_overrides.csv ({e.Message}): hooks inactive until the game has answered");
            }
        }

        internal static bool Active(string hook)
        {
            string state, why;
            bool result;
            try
            {
                if (Plugin.Instance.Mode == PluginMode.Off) return false;
                ViewFrame vf = ViewFrame.Active;
                if (vf != null)
                {
                    if (vf.MoonBackendNew != null) { result = false; why = "official backend active (ViewFrame.MoonBackendNew not null)"; }
                    else
                    {
                        if (s_cachedForce < 0)
                        {
                            var co = vf.ConfigurationOverrides;
                            if (co != null) s_cachedForce = co.ForceOfflineMode ? 1 : 0;
                        }
                        if (s_cachedForce >= 0)
                        {
                            result = s_cachedForce == 1;
                            why = result ? "ForceOfflineMode=true (game), MoonBackendNew null" : "ForceOfflineMode=false (game)";
                        }
                        else { result = s_csvOffline; why = $"ConfigurationOverrides indisponible, CSV: {s_csvOffline}"; }
                    }
                }
                else { result = s_csvOffline; why = $"no ViewFrame yet, CSV: {s_csvOffline} ({s_csvSource})"; }
            }
            catch (Exception e)
            {
                result = false;
                why = $"read error ({e.GetType().Name}): nothing is changed";
            }

            state = (result ? "active" : "INACTIVE") + ": " + why;
            try
            {
                lock (s_lock)
                {
                    if (state != s_lastState)
                    {
                        s_lastState = state;
                        HookUtil.Log.LogInfo($"[NrftwLocal] silence offline state {state} (seen by {hook})");
                    }
                }
            }
            catch { }
            return result;
        }

        private static bool? ReadForceOffline(string file, string dataPath)
        {
            string s = ReadCsvKey(file, dataPath, "ForceOfflineMode");
            if (s == null) return null;
            return bool.TryParse(s, out bool b) && b;
        }

        /// <summary>Raw value of a key in a CSV, with the game's rules (last value wins), or null.</summary>
        private static string ReadCsvKey(string file, string dataPath, string key)
        {
            if (!File.Exists(file)) return null;
            string text = File.ReadAllText(file); // UTF-8, BOM accepted
            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            if (lines.Length == 0) return null;
            string[] head = lines[0].TrimStart('\uFEFF').Split(',');
            if (head.Length < 3 || head[0].Trim() != "Path" || head[1].Trim() != "Configuration" || head[2].Trim() != "Override")
                return null; // the game ignores the file
            string v = null;
            for (int i = 1; i < lines.Length; i++)
            {
                string[] c = lines[i].Split(',');
                if (c.Length < 3) continue;
                string p = c[0].Trim().Replace('\\', '/');
                if (p.StartsWith("#")) continue;
                if (c[1].Trim() != key) continue;
                if (!(dataPath + "/").StartsWith(p, StringComparison.Ordinal)) continue;
                v = c[2].Trim();
            }
            return v;
        }

        /// <summary>Value of a key: persistentDataPath then StreamingAssets (the last one read wins, like the game).</summary>
        internal static string ReadCsvString(string key, string dataPath, string persistent)
        {
            string v = null;
            foreach (string dir in new[] { persistent, Path.Combine(Paths.GameRootPath, "NoRestForTheWicked_Data", "StreamingAssets") })
            {
                if (string.IsNullOrEmpty(dir)) continue;
                string r = ReadCsvKey(Path.Combine(dir, "config_overrides.csv"), dataPath, key);
                if (r != null) v = r;
            }
            return v;
        }

        internal static bool? ReadCsvBool(string key, string dataPath, string persistent)
        {
            string s = ReadCsvString(key, dataPath, persistent);
            if (s == null) return null;
            return bool.TryParse(s, out bool b) && b;
        }

        internal static string SafeDataPath()
        {
            try { return UnityEngine.Application.dataPath; }
            catch { return Path.Combine(Paths.GameRootPath, "NoRestForTheWicked_Data").Replace('\\', '/'); }
        }

        internal static string SafePersistentPath()
        {
            try { return UnityEngine.Application.persistentDataPath; }
            catch
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "AppData", "LocalLow", "Moon Studios", "NoRestForTheWicked");
            }
        }
    }
}
