using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using BepInEx;
using frameworks.session;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Moon.Forsaken;
using Moon.GameSession;
using Moon.TheLoop;
using Quantum;

namespace NrftwLocal
{
    /// <summary>
    /// T-017: test pilot. Reads BepInEx\nrftw-test\commands.txt and runs the commands one by one from
    /// a postfix on Moon.GameSession.UpdateClientFlow.Tick(ViewFrame) (RVA 0x890FBA0, main thread).
    /// Source: docs/re/menu-api.md (T-016), §10.
    ///
    /// Safeguards (rule 5): "join" is refused if the realm is not solo (original value of IsSoloRealm,
    /// without the forcing of hook A) or if the official backend is active (ViewFrame.MoonBackendNew not null, or
    /// SaveDataManager.Status other than Offline).
    /// </summary>
    internal static class Pilot
    {
        private const string P = "[Pilot] ";

        // ---------- script state ----------
        private sealed class Cmd
        {
            public string Line;
            public string Name;
            public string[] Args;
            public int LineNo;
        }

        private static readonly List<Cmd> s_cmds = new List<Cmd>();
        private static int s_index = -1;            // current command
        private static bool s_started;              // current command initialized
        private static bool s_finished;             // DONE or FAIL emitted
        private static bool s_quitIssued;
        private static readonly Stopwatch s_cmdClock = new Stopwatch();
        private static double s_timeoutSec;
        private static bool s_loadFailed;
        private static string s_loadError;

        // ---------- selection ----------
        private static SaveDataManager.Character s_character;
        private static int s_characterIdx = -1;
        private static SaveDataManager.Realm s_realm;
        private static int s_realmIdx = -1;
        private static string s_createdRealmId;

        // ---------- sub-states ----------
        private static double s_stableSince = -1;
        private static int s_phase;
        private static string s_screenshotPath;
        private static ClientFlowStage s_stageAtCmdStart;

        // ---------- saves (background hooks) ----------
        private static int s_writeImplCount;
        private static int s_handleLocalSaveCount;
        private static long s_lastWriteTicks;
        private static int s_loggedWriteImpl;
        private static int s_loggedHandleLocal;
        private static int s_saveBaseline = -1;

        // ---------- transition tracing ----------
        private static int s_lastStage = -1;
        private static int s_lastSdmStatus = -2;
        private static int s_lastSvbState = -2;
        private static int s_lastInit = -1;
        private static int s_lastCinematic = -1;

        private static readonly Stopwatch s_global = Stopwatch.StartNew();
        private static double Now => s_global.Elapsed.TotalSeconds;
        private static double CmdElapsed => s_cmdClock.Elapsed.TotalSeconds;

        internal static string ScreenshotDir;
        /// <summary>Script to run (absolute path); empty: BepInEx\nrftw-test\commands.txt (T-033: one script per instance).</summary>
        internal static string CommandsFile;

        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            LoadScript();

            HookUtil.TryPatch(harmony, "P UpdateClientFlow.Tick",
                () => AccessTools.Method(typeof(UpdateClientFlow), nameof(UpdateClientFlow.Tick)),
                typeof(Pilot), postfix: nameof(Tick_Postfix));

            // Read only: save write counters (background threads, no Unity call).
            HookUtil.TryPatch(harmony, "P2 SaveFileIO.WriteImpl",
                () => AccessTools.Method(typeof(SaveFileIO), "WriteImpl"),
                typeof(Pilot), postfix: nameof(WriteImpl_Postfix));
            HookUtil.TryPatch(harmony, "P3 SaveDataHandler.HandleLocalSave",
                () => AccessTools.Method(typeof(SaveDataHandler), "HandleLocalSave"),
                typeof(Pilot), postfix: nameof(HandleLocalSave_Postfix));
        }

        // ================= script loading =================
        private static void LoadScript()
        {
            string path = Path.Combine(Paths.BepInExRootPath, "nrftw-test", "commands.txt");
            if (!string.IsNullOrWhiteSpace(CommandsFile))
            {
                if (!Path.IsPathRooted(CommandsFile.Trim()))
                {
                    s_loadFailed = true;
                    s_loadError = $"TestCommandsFile must be an absolute path: {CommandsFile}";
                    HookUtil.Log.LogError(P + s_loadError);
                    return;
                }
                path = CommandsFile.Trim();
            }
            HookUtil.Log.LogInfo(P + $"script: {path}");
            try
            {
                if (!File.Exists(path))
                {
                    s_loadFailed = true;
                    s_loadError = $"script not found: {path}";
                    HookUtil.Log.LogError(P + s_loadError);
                    return;
                }
                string[] lines = File.ReadAllLines(path);
                for (int i = 0; i < lines.Length; i++)
                {
                    string l = lines[i];
                    int hash = l.IndexOf('#');
                    if (hash >= 0) l = l.Substring(0, hash);
                    l = l.Trim();
                    if (l.Length == 0) continue;
                    string[] parts = l.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                    var c = new Cmd { Line = l, Name = parts[0].ToLowerInvariant(), Args = parts[1..], LineNo = i + 1 };
                    if (!IsKnown(c.Name))
                    {
                        s_loadFailed = true;
                        s_loadError = $"unknown command, line {c.LineNo}: {l}";
                        HookUtil.Log.LogError(P + s_loadError);
                        return;
                    }
                    s_cmds.Add(c);
                }
                HookUtil.Log.LogInfo(P + $"script loaded: {s_cmds.Count} commands ({path})");
                for (int i = 0; i < s_cmds.Count; i++)
                    HookUtil.Log.LogInfo(P + $"  {i + 1}. {s_cmds[i].Line}");
            }
            catch (Exception e)
            {
                s_loadFailed = true;
                s_loadError = $"cannot read the script: {e.Message}";
                HookUtil.Log.LogError(P + s_loadError);
            }
        }

        private static bool IsKnown(string n) => n switch
        {
            "wait-menu" or "list" or "select-character" or "ensure-solo-realm" or "join" or "wait-ingame"
                or "wait" or "wait-host" or "screenshot" or "to-menu" or "wait-save" or "stats" or "quit" or "coop-start" or "walk-to-ally" or "clone-character" => true,
            _ => false,
        };

        // ================= save hooks (background threads) =================
        private static void WriteImpl_Postfix()
        {
            Interlocked.Increment(ref s_writeImplCount);
            Interlocked.Exchange(ref s_lastWriteTicks, DateTime.UtcNow.Ticks);
        }

        private static void HandleLocalSave_Postfix()
        {
            Interlocked.Increment(ref s_handleLocalSaveCount);
        }

        private static int SaveCount => Volatile.Read(ref s_writeImplCount);

        // ================= loop =================
        private static void Tick_Postfix(ViewFrame vf)
        {
            try
            {
                TraceTransitions(vf);
                if (s_finished) return;

                if (s_loadFailed)
                {
                    Fail("load", s_loadError, vf);
                    return;
                }

                if (s_index < 0) { s_index = 0; s_started = false; }
                if (s_index >= s_cmds.Count)
                {
                    Done(vf, quitAfter: false);
                    return;
                }

                Cmd c = s_cmds[s_index];
                if (!s_started)
                {
                    s_started = true;
                    s_phase = 0;
                    s_stableSince = -1;
                    s_cmdClock.Restart();
                    s_timeoutSec = DefaultTimeout(c);
                    s_stageAtCmdStart = SafeStage(vf);
                    HookUtil.Log.LogInfo(P + $"start {s_index + 1}/{s_cmds.Count} '{c.Line}' (timeout {s_timeoutSec:0} s, stage={s_stageAtCmdStart})");
                }

                string failReason = null;
                bool done;
                try
                {
                    done = Step(c, vf, ref failReason);
                }
                catch (Exception e)
                {
                    done = false;
                    failReason = $"exception {e.GetType().Name}: {e.Message}";
                    HookUtil.Log.LogError(P + $"pile: {e}");
                }

                if (failReason != null) { Fail(c.Line, failReason, vf); return; }

                if (done)
                {
                    HookUtil.Log.LogInfo(P + $"ok '{c.Line}' in {CmdElapsed:0.0} s");
                    s_index++;
                    s_started = false;
                    return;
                }

                if (CmdElapsed > s_timeoutSec)
                    Fail(c.Line, $"timed out ({s_timeoutSec:0} s); {DescribeState(vf)}", vf);
            }
            catch (Exception e)
            {
                // Never let an exception escape into the game loop.
                if (!s_finished)
                {
                    HookUtil.Log.LogError(P + $"internal error: {e}");
                    Fail("tick", "internal error of the pilot", vf);
                }
            }
        }

        private static double DefaultTimeout(Cmd c)
        {
            switch (c.Name)
            {
                case "wait-menu": return 180;
                case "list": return 5;
                case "select-character": return 10;
                case "clone-character": return 60;
                case "ensure-solo-realm": return 10;
                case "join": return 90;
                case "coop-start": return 90;
                case "wait-ingame": return 300;
                case "wait":
                    return (c.Args.Length > 0 && double.TryParse(c.Args[0], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double s) ? s : 0) + 10;
                case "wait-host":
                    return (c.Args.Length > 0 && double.TryParse(c.Args[0], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double wh) ? wh : 0) + 300;
                case "screenshot": return 10;
                case "to-menu": return 120;
                case "wait-save": return 120;
                case "stats": return 5;
                case "quit": return 30;
                case "walk-to-ally": return (c.Args.Length > 0 && double.TryParse(c.Args[0], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double ws) ? ws : 45) + 10;
                default: return 30;
            }
        }

        /// <summary>Runs one frame of the command. Returns true when it is finished; sets fail to report a failure.</summary>
        private static bool Step(Cmd c, ViewFrame vf, ref string fail)
        {
            switch (c.Name)
            {
                case "wait-menu": return StepWaitMenu(vf, ref fail);
                case "list": return StepList(vf, ref fail);
                case "select-character": return StepSelectCharacter(c, vf, ref fail);
                case "clone-character": return StepCloneCharacter(c, vf, ref fail);
                case "ensure-solo-realm": return StepEnsureSoloRealm(vf, ref fail);
                case "join": return StepJoin(vf, ref fail);
                case "coop-start": return StepCoopStart(vf, ref fail);
                case "wait-ingame": return StepWaitInGame(vf, ref fail);
                case "wait": return StepWait(c, ref fail);
                case "wait-host": return StepWait(c, ref fail) && HostInGame();
                case "screenshot": return StepScreenshot(c, ref fail);
                case "to-menu": return StepToMenu(vf, ref fail);
                case "wait-save": return StepWaitSave(ref fail);
                case "stats": return StepStats(vf);
                case "quit": return StepQuit(vf);
                case "walk-to-ally": return StepWalkToAlly(c, vf);
            }
            fail = "unknown command";
            return false;
        }

        // ================= commands =================

        private static bool StepWaitMenu(ViewFrame vf, ref string fail)
        {
            if (!Plugin.Instance.TestAutoContinue.Value)
            {
                fail = "wait-menu requires TestAutoContinue = true (otherwise the title screen waits for a key)";
                return false;
            }
            bool ready = MenuReady(vf, out _);
            if (!ready) { s_stableSince = -1; return false; }
            if (s_stableSince < 0) s_stableSince = Now;
            if (Now - s_stableSince < 2.0) return false; // the screen is built over several frames
            var sdm = vf.SaveDataManager;
            HookUtil.Log.LogInfo(P + $"menu ready: stage=MainMenu init=True saves={sdm.Status} backend={(vf.MoonBackendNew == null ? "null" : "ACTIVE")} " +
                                 $"characters={sdm.Characters.Count} realms={sdm.Realms.Count}");
            return true;
        }

        private static bool MenuReady(ViewFrame vf, out string why)
        {
            why = null;
            if (vf == null) { why = "ViewFrame null"; return false; }
            if (!vf.IsInitializationComplete) { why = "init incomplete"; return false; }
            var st = vf.ClientFlow;
            if (st == null || st.Stage != ClientFlowStage.MainMenu) { why = $"stage={st?.Stage}"; return false; }
            var sdm = vf.SaveDataManager;
            if (sdm == null) { why = "SaveDataManager null"; return false; }
            var s = sdm.Status;
            if (s != SaveDataStatus.Offline && s != SaveDataStatus.Online) { why = $"saves={s}"; return false; }
            if (st.SessionRequestState != null && st.SessionRequestState.Data != null) { why = "session request in progress"; return false; }
            return true;
        }

        private static bool StepList(ViewFrame vf, ref string fail)
        {
            var sdm = vf.SaveDataManager;
            if (sdm == null) { fail = "SaveDataManager null"; return false; }
            var chars = sdm.Characters;
            var realms = sdm.Realms;
            int nc = chars.Count, nr = realms.Count;

            // Index of the realms by identifier (the identifier is never logged).
            var realmIds = new List<string>();
            for (int i = 0; i < nr; i++)
                realmIds.Add(SafeGuid(() => Meta.GuidOf(realms[i].LocalSaveId)));

            HookUtil.Log.LogInfo(P + $"list: saves={sdm.Status} characters={nc} realms={nr}");
            for (int i = 0; i < nc; i++)
            {
                var ch = chars[i];
                CharacterMetadata m = Meta.Character(ch);
                string last = "none";
                if (m != null)
                {
                    string lid = Meta.LastRealmId(m);
                    if (lid != null) { int k = realmIds.IndexOf(lid); last = k >= 0 ? $"realm #{k}" : "not in the list"; }
                }
                HookUtil.Log.LogInfo(P + $"  character #{i}: name='{(m != null ? Safe(() => m.Name) : "?")}' hardcore={(m != null ? m.Hardcore.ToString() : "?")} " +
                                     $"level={(m != null ? Safe(() => m.Level.ToString()) : "?")} tutoriel_fini={(m != null ? m.TutorialSkippedOrCompleted.ToString() : "?")} " +
                                     $"status={Safe(() => ch.Status.ToString())} LastRealmId={last}");
                if (m != null)
                {
                    HookUtil.Log.LogInfo(P + $"    character values #{i}: {Safe(() => Meta.CharacterValues(m))}");
                    HookUtil.Log.LogInfo(P + $"    raw LastRealmId of character #{i}: {Safe(() => Meta.LastRealmRaw(m))}");
                }
            }
            for (int i = 0; i < nr; i++)
            {
                var r = realms[i];
                RealmMetadata m = Meta.Realm(r);
                HookUtil.Log.LogInfo(P + $"  realm #{i}: name='{(m != null ? Safe(() => m.Name) : "?")}' hardcore={(m != null ? m.IsHardcore.ToString() : "?")} " +
                                     $"difficulty={(m != null ? Safe(() => m.Difficulty.ToString()) : "?")} IsSoloRealm={Safe(() => RawIsSolo(r).ToString())} " +
                                     $"status={Safe(() => r.Status.ToString())}");
                if (m != null)
                    HookUtil.Log.LogInfo(P + $"    realm values #{i}: {Safe(() => Meta.RealmValues(m))}");
            }
            return true;
        }

        // ================= stats (T-023) =================

        /// <summary>
        /// Logs the "live" state: HUD clock (PlayerTimeOfDayHUD), world time
        /// (ViewFrame.TimeOfDay -> TimeOfDayState), position of the local hero (HeroView.transform), then the
        /// metadata of the selected character as SaveDataManager knows them.
        /// </summary>
        private static bool StepStats(ViewFrame vf)
        {
            HookUtil.Log.LogInfo(P + $"stats: stage={SafeStage(vf)} horloge_HUD={Safe(HudClock)} " +
                                 $"world_time={Safe(() => WorldTime(vf))} hero_position={Safe(() => HeroPosition(vf))} writes={SaveCount}");
            try
            {
                var sdm = vf.SaveDataManager;
                if (sdm == null) { HookUtil.Log.LogInfo(P + "stats: SaveDataManager null"); return true; }
                var chars = sdm.Characters;
                int idx = s_characterIdx >= 0 && s_characterIdx < chars.Count ? s_characterIdx : -1;
                if (idx < 0 && chars.Count > 0) idx = 0;
                if (idx < 0) { HookUtil.Log.LogInfo(P + "stats: no character"); return true; }
                var m = Meta.Character(chars[idx]);
                HookUtil.Log.LogInfo(P + $"stats: character values #{idx} (SaveDataManager): {(m != null ? Safe(() => Meta.CharacterValues(m)) : "unreadable")}");
            }
            catch (Exception e)
            {
                HookUtil.Log.LogInfo(P + $"stats: unreadable metadata ({e.GetType().Name}: {e.Message})");
            }
            return true;
        }

        private static string HudClock()
        {
            var all = UnityEngine.Resources.FindObjectsOfTypeAll(Il2CppType.Of<PlayerTimeOfDayHUD>());
            if (all == null || all.Length == 0) return "missing";
            string res = null;
            int n = 0;
            for (int i = 0; i < all.Length; i++)
            {
                var hud = all[i]?.TryCast<PlayerTimeOfDayHUD>();
                if (hud == null) continue;
                var go = hud.gameObject;
                if (go == null || !go.scene.IsValid()) continue; // ignores the prefabs
                n++;
                string txt = null;
                try { txt = hud.TimeText != null ? hud.TimeText.text : null; } catch { }
                string hm = "?";
                try { hm = $"{hud.m_lastTimeOfDay_Hour:00}:{hud.m_lastTimeOfDay_Minute:00}"; } catch { }
                res ??= $"'{txt ?? "?"}' (h:m={hm}, active={go.activeInHierarchy})";
            }
            return res == null ? "missing (no instance in the scene)" : (n > 1 ? res + $" [{n} instances]" : res);
        }

        private static string WorldTime(ViewFrame vf)
        {
            var st = vf.TimeOfDay;
            if (st == null) return "TimeOfDayControlAPI null";
            var cur = st.CurrentTimeOfDayState;
            if (cur == null) return "CurrentTimeOfDayState null";
            string q = "";
            try
            {
                var qs = cur.QuantumState;
                if (qs != null)
                    q = $" quantum(TimeOfDay={Meta.Fp(qs.TimeOfDay.RawValue)} jours={qs.DaysElapsed} type={qs.TimeOfDayType})";
            }
            catch (Exception e) { q = $" quantum=?({e.GetType().Name})"; }
            return $"TimeOfDay={cur.TimeOfDay.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)} type={cur.TimeOfDayType}{q}";
        }

        private static string HeroPosition(ViewFrame vf)
        {
            var api = vf.Players;
            if (api == null) return "PlayerViewsAPI null";
            if (!api.TryGetLocalPlayerRef(out PlayerRef pr)) return "no local player";
            if (!api.TryGetHeroView(pr, out HeroView hv) || hv == null) return "no view of the hero";
            var p = hv.transform.position;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            string res = $"({p.x.ToString("0.00", ci)}, {p.y.ToString("0.00", ci)}, {p.z.ToString("0.00", ci)})";
            // T-039: hero views of all the players (co-op): PlayerRef._index from 0 to 4, duplicates dropped by pointer.
            try
            {
                var seen = new HashSet<IntPtr>();
                var parts = new List<string>();
                for (int i = 0; i <= 4; i++)
                {
                    var r = new PlayerRef { _index = i };
                    if (!api.TryGetHeroView(r, out HeroView v) || v == null || !seen.Add(v.Pointer)) continue;
                    var q = v.transform.position;
                    parts.Add($"PlayerRef._index={i}{(i == pr._index ? "(local)" : "")}:({q.x.ToString("0.00", ci)}, {q.y.ToString("0.00", ci)}, {q.z.ToString("0.00", ci)})");
                }
                res += $"; known heroes={parts.Count} [{string.Join(" ", parts)}]";
            }
            catch (Exception e) { res += $"; known heroes=?({e.GetType().Name})"; }
            return res;
        }

        private static bool StepSelectCharacter(Cmd c, ViewFrame vf, ref string fail)
        {
            var sdm = vf.SaveDataManager;
            if (sdm == null) { fail = "SaveDataManager null"; return false; }
            var chars = sdm.Characters;
            int n = chars.Count;
            if (n == 0) { fail = "no character"; return false; }
            string arg = c.Args.Length > 0 ? c.Args[0].ToLowerInvariant() : "last";

            int idx;
            if (c.Args.Length > 0 && c.Args[0].StartsWith("name:", StringComparison.OrdinalIgnoreCase))
            {
                // T-040: by exact name (clone created by clone-character).
                string want = c.Args[0].Substring(5);
                idx = FindCharacterByName(chars, want);
                if (idx < 0) { fail = $"no character named '{want}'"; return false; }
            }
            else if (arg == "coop-last" || arg.StartsWith("coop-last:", StringComparison.Ordinal))
            {
                // T-049: most recently played character, prologue finished, excluding the listed GUIDs (characters also present in
                // another instance: two players must never use the same one).
                string[] except = arg.Length > 10 ? arg.Substring(10).Split(',', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
                idx = -1;
                long best = long.MinValue;
                for (int i = 0; i < n; i++)
                {
                    var c0 = chars[i];
                    string id = SafeGuid(() => Meta.GuidOf(c0.LocalSaveId));
                    var m = Meta.Character(c0);
                    string skip = null;
                    if (m == null) skip = "unreadable metadata";
                    else if (except.Length > 0 && !Guid.TryParse(id, out _)) skip = "unreadable identifier";
                    else if (Array.IndexOf(except, id) >= 0) skip = "also present in another instance";
                    else if (!m.TutorialSkippedOrCompleted) skip = "prologue not finished";
                    else if (c0.Status == SaveEntryStatus.Invalid || c0.Status == SaveEntryStatus.Conflicted || c0.Status == SaveEntryStatus.Missing) skip = $"status={c0.Status}";
                    if (skip != null) { HookUtil.Log.LogInfo(P + $"character #{i} skipped: {skip}"); continue; }
                    long t;
                    try { t = m.LastLoggedIn.Ticks; } catch { t = 0; }
                    if (t > best) { best = t; idx = i; }
                }
                if (idx < 0) { fail = "no character usable in co-op (see the 'skipped' lines)"; return false; }
            }
            else if (arg == "last")
            {
                // Most recently played character (CharacterMetadata.LastLoggedIn), otherwise the last one of the list.
                idx = n - 1;
                long best = long.MinValue;
                for (int i = 0; i < n; i++)
                {
                    var m = Meta.Character(chars[i]);
                    if (m == null) continue;
                    long t;
                    try { t = m.LastLoggedIn.Ticks; } catch { continue; }
                    if (t > best) { best = t; idx = i; }
                }
            }
            else if (!int.TryParse(arg, out idx) || idx < 0 || idx >= n)
            {
                fail = $"invalid index '{arg}' (0..{n - 1} or last)";
                return false;
            }

            var ch = chars[idx];
            var st = ch.Status;
            if (st == SaveEntryStatus.Invalid || st == SaveEntryStatus.Conflicted || st == SaveEntryStatus.Missing)
            {
                fail = $"character #{idx} not usable (status={st})";
                return false;
            }
            s_character = ch;
            s_characterIdx = idx;
            var meta = Meta.Character(ch);
            HookUtil.Log.LogInfo(P + $"character #{idx} selected (status={st}, hardcore={meta?.Hardcore}, tutorial_done={meta?.TutorialSkippedOrCompleted})");
            return true;
        }

        private static int FindCharacterByName(SaveDataManager.CharacterCollection chars, string name)
        {
            for (int i = 0; i < chars.Count; i++)
            {
                var m = Meta.Character(chars[i]);
                string n = null;
                try { n = m?.Name; } catch { }
                if (n != null && string.Equals(n, name, StringComparison.Ordinal)) return i;
            }
            return -1;
        }

        private static int s_cloneCount;

        /// <summary>
        /// T-040: clone-character NAME. Instance 2 and above only (disposable instance DataStore, M6). Creates ONCE, with the
        /// game's functions, a distinct character (new GUID) from the contents of the selected character:
        /// SaveDataManager.Character.GetContentsCopy → CharacterName = NAME → PlayerSaveData.CreateCharacterOffline (0x8ABA520:
        /// random GUID, SavesAPI.ProduceRemappedLocalCharacterSave, SaveDataManager.CreateCharacter, written by the game).
        /// If a character NAME already exists, it is simply selected (idempotent).
        /// </summary>
        private static bool StepCloneCharacter(Cmd c, ViewFrame vf, ref string fail)
        {
            if (!Instance.Active || Instance.Number < 2) { fail = "clone-character is only for instances >= 2 (disposable instance DataStore)"; return false; }
            string name = c.Args.Length > 0 ? c.Args[0] : "";
            if (name.Length < 2 || name.Length > 20) { fail = "invalid clone name (2 to 20 characters)"; return false; }
            var sdm = vf.SaveDataManager;
            if (sdm == null) { fail = "SaveDataManager null"; return false; }
            var chars = sdm.Characters;
            int existing = FindCharacterByName(chars, name);
            if (existing >= 0)
            {
                s_character = chars[existing];
                s_characterIdx = existing;
                HookUtil.Log.LogInfo(P + $"clone-character: character '{name}' already present (#{existing}): selected, no clone created");
                return true;
            }
            if (s_phase == 2) return false; // waits for the new entry (found above by its name)
            if (s_character is null) { fail = "no source character selected (select-character first)"; return false; }
            var st = s_character.Status;
            if (st != SaveEntryStatus.ContentsAvailable)
            {
                if (st == SaveEntryStatus.ContentsFailed || st == SaveEntryStatus.Invalid || st == SaveEntryStatus.Missing || st == SaveEntryStatus.Conflicted)
                { fail = $"source character not usable (status={st})"; return false; }
                if (s_phase == 0)
                {
                    s_phase = 1;
                    if (st != SaveEntryStatus.ContentsLoading) s_character.StartLoadingContents();
                    HookUtil.Log.LogInfo(P + $"clone-character: loading the contents of the source character (status={st})");
                }
                return false;
            }
            var save = s_character.GetContentsCopy();
            var contents = save?.Contents;
            if (contents == null) { fail = "unreadable contents of the source character"; return false; }
            contents.CharacterName = name;
            contents.CharacterCreationTimeUtcTicks = DateTime.UtcNow.Ticks;
            s_cloneCount = chars.Count;
            var idx = PlayerSaveData.CreateCharacterOffline(vf, contents);
            bool ok = false;
            try { ok = idx != null && idx.IsValid; } catch { }
            HookUtil.Log.LogInfo(P + $"clone-character: CreateCharacterOffline('{name}') called (valid index={ok}, characters before={s_cloneCount}); " +
                                 $"level={contents.Level} xp={contents.XP} or={contents.Gold}");
            if (!ok) { fail = "CreateCharacterOffline returned an invalid index"; return false; }
            s_phase = 2;
            return false;
        }

        private static bool StepEnsureSoloRealm(ViewFrame vf, ref string fail)
        {
            if (s_character is null) { fail = "no character selected (select-character first)"; return false; }
            var sdm = vf.SaveDataManager;
            if (sdm == null) { fail = "SaveDataManager null"; return false; }
            var cm = Meta.Character(s_character);
            if (cm == null) { fail = "unreadable character metadata"; return false; }
            bool hardcore = cm.Hardcore;
            var realms = sdm.Realms;
            int n = realms.Count;

            if (s_phase == 1)
            {
                // After CreateRealmOffline: we wait for the entry of the created realm and read it back from the collection
                // (entries are value types: the copy returned by the creation does not follow their status).
                for (int i = 0; i < n; i++)
                {
                    if (SafeGuid(() => Meta.GuidOf(realms[i].LocalSaveId)) != s_createdRealmId || !UsableRealm(realms[i])) continue;
                    s_realm = realms[i];
                    s_realmIdx = i;
                    HookUtil.Log.LogInfo(P + $"realm created: #{i}, realms={n}, status={s_realm.Status}");
                    return true;
                }
                return false;
            }

            // T-052: last realm chosen for this character in the game menu (LastPlayedRealmsAPI.TryFindRealm,
            // RealmsCache_* file). CharacterMetadata.LastRealmId is useless: always null offline.
            string lastId = null;
            try
            {
                var api = vf.LastPlayedRealms;
                if (api != null && api.TryFindRealm(s_character, out Il2CppSystem.Guid g)) lastId = Meta.GuidOf(g);
            }
            catch (Exception e) { HookUtil.Log.LogWarning(P + $"unreadable last played realm: {e.GetType().Name}: {e.Message}"); }

            int chosen = -1;
            string why = null;
            long best = long.MinValue;
            for (int i = 0; i < n; i++)
            {
                var r = realms[i];
                var rm = Meta.Realm(r);
                bool ok = RawIsSolo(r) && rm != null && rm.IsHardcore == hardcore && UsableRealm(r);
                if (lastId != null && SafeGuid(() => Meta.GuidOf(r.LocalSaveId)) == lastId)
                {
                    if (ok) { chosen = i; why = "last realm played by this character"; break; }
                    HookUtil.Log.LogWarning(P + $"last played realm (#{i}) skipped: solo={RawIsSolo(r)} hardcore={rm?.IsHardcore} status={r.Status}");
                }
                if (!ok) continue;
                long t = Meta.RealmUpdateTicks(rm);
                if (chosen < 0 || t > best) { best = t; chosen = i; why = "most recently saved compatible solo realm"; }
            }
            if (chosen >= 0)
            {
                s_realm = realms[chosen];
                s_realmIdx = chosen;
                HookUtil.Log.LogInfo(P + $"realm #{chosen} chosen ({why}, solo=True, hardcore={hardcore}, status={s_realm.Status})");
                return true;
            }

            if (!Plugin.Instance.TestAllowCreateRealm.Value)
            {
                fail = "no compatible solo realm, and TestAllowCreateRealm = false";
                return false;
            }
            HookUtil.Log.LogInfo(P + $"no compatible solo realm: CreateRealmOffline(\"Coop\", EasyPathOfResolve, hardcore={hardcore})");
            var idx = PlayerSaveData.CreateRealmOffline(vf, "Coop", RealmDifficulty.EasyPathOfResolve, hardcore);
            if (idx is null || !idx.IsValid) { fail = "CreateRealmOffline returned an invalid index"; return false; }
            s_createdRealmId = SafeGuid(() => Meta.GuidOf(idx.Real.LocalSaveId));
            s_phase = 1;
            return false;
        }

        private static bool UsableRealm(SaveDataManager.Realm r)
        {
            var s = r.Status;
            return s != SaveEntryStatus.Invalid && s != SaveEntryStatus.Conflicted && s != SaveEntryStatus.Missing;
        }

        private static bool StepJoin(ViewFrame vf, ref string fail)
        {
            var st = vf.ClientFlow;
            if (s_phase == 0)
            {
                if (s_character is null || s_realm is null) { fail = "character or realm not chosen"; return false; }
                if (st.Stage != ClientFlowStage.MainMenu) { fail = $"stage={st.Stage}, MainMenu expected"; return false; }

                // Rule 5: official backend inactive and solo realm (original value).
                if (!BackendOfficiallyOff(vf, out string bwhy)) { fail = $"REFUSED: backend active ({bwhy})"; return false; }
                bool solo = RawIsSolo(s_realm);
                if (!solo) { fail = "REFUSED: not a solo realm (IsSoloRealm=false)"; return false; }

                var cm = Meta.Character(s_character);
                var rm = Meta.Realm(s_realm);
                if (cm == null || rm == null) { fail = "unreadable metadata"; return false; }
                if (cm.Hardcore != rm.IsHardcore) { fail = $"different hardcore flag (character={cm.Hardcore}, realm={rm.IsHardcore}): silent refusal by the game avoided"; return false; }

                bool playPrologue = !cm.TutorialSkippedOrCompleted;
                HookUtil.Log.LogInfo(P + $"join: RequestSessionJoin(character #{s_characterIdx}, realm #{s_realmIdx}, playPrologue={playPrologue}, respawnAtWhisper=False) " +
                                     $"[backend=null saves={vf.SaveDataManager.Status} solo=True character={s_character.Status} realm={s_realm.Status}]");
                st.RequestSessionJoin(new PlayerSaveData.CharacterIndex(s_character), new PlayerSaveData.RealmIndex(s_realm), playPrologue, false);

                bool accepted = st.SessionRequestState != null && st.SessionRequestState.Data != null;
                if (!accepted) { fail = "request silently refused (SessionRequestState.Data null)"; return false; }
                HookUtil.Log.LogInfo(P + "join: request accepted (SessionRequestState.Data not null)");
                s_phase = 1;
                s_stableSince = Now;
                return false;
            }

            // Waits for LoadingToGame.
            var errors = st.SessionRequestState?.RequestErrors;
            if (errors != null && errors.Count > 0)
            {
                fail = $"RequestErrors not empty ({errors.Count}): {Safe(() => errors.Peek().ToString())}";
                return false;
            }
            if (st.Stage == ClientFlowStage.LoadingToGame || st.Stage == ClientFlowStage.InGame)
            {
                HookUtil.Log.LogInfo(P + $"join: stage={st.Stage}");
                return true;
            }
            if (Now - s_stableSince > 5)
            {
                s_stableSince = Now;
                var d = st.SessionRequestState?.Data;
                HookUtil.Log.LogInfo(P + $"join: waiting, stage={st.Stage} request={(d != null ? "in progress" : "null")} character={Safe(() => s_character.Status.ToString())} realm={Safe(() => s_realm.Status.ToString())}");
            }
            return false;
        }

        /// <summary>
        /// T-037: local Multiplayer session on the solo realm of the copy (Coop.StartLocalSharedSession).
        /// Same safeguards as join (backend off, originally solo realm, same hardcore flag), plus LocalCoop active.
        /// Success as soon as the stage becomes LoadingToGame (or InGame); the rest (StartRequest, SimulationStart) is logged by Coop.
        /// </summary>
        private static int s_coopBase;

        private static bool StepCoopStart(ViewFrame vf, ref string fail)
        {
            var st = vf.ClientFlow;
            if (s_phase == 0)
            {
                if (s_character is null || s_realm is null) { fail = "character or realm not chosen"; return false; }
                if (st.Stage != ClientFlowStage.MainMenu) { fail = $"stage={st.Stage}, MainMenu expected"; return false; }
                if (!Coop.Active(out string cwhy)) { fail = $"REFUSED: local co-op inactive ({cwhy})"; return false; }
                if (!BackendOfficiallyOff(vf, out string bwhy)) { fail = $"REFUSED: backend active ({bwhy})"; return false; }
                if (!RawIsSolo(s_realm)) { fail = "REFUSED: not a solo realm (IsSoloRealm=false): coop-start only starts from a local solo realm"; return false; }
                var cm = Meta.Character(s_character);
                var rm = Meta.Realm(s_realm);
                if (cm == null || rm == null) { fail = "unreadable metadata"; return false; }
                if (cm.Hardcore != rm.IsHardcore) { fail = $"different hardcore flag (character={cm.Hardcore}, realm={rm.IsHardcore})"; return false; }
                if (!cm.TutorialSkippedOrCompleted) { fail = "prologue not finished: coop-start does not handle the prologue session"; return false; }

                if (!Coop.ArmPendingSession(out string aerr)) { fail = "coop-start: " + aerr; return false; }
                s_coopBase = Coop.SessionsStarted;
                HookUtil.Log.LogInfo(P + $"coop-start: RequestSessionJoin(character #{s_characterIdx}, realm #{s_realmIdx}, playPrologue=False, respawnAtWhisper=False), co-op session armed " +
                                     $"[backend=null saves={vf.SaveDataManager.Status} character={s_character.Status} realm={s_realm.Status}]");
                st.RequestSessionJoin(new PlayerSaveData.CharacterIndex(s_character), new PlayerSaveData.RealmIndex(s_realm), false, false);
                bool accepted = st.SessionRequestState != null && st.SessionRequestState.Data != null;
                if (!accepted) { Coop.DisarmPendingSession(); fail = "request silently refused (SessionRequestState.Data null)"; return false; }
                s_phase = 1;
                s_stableSince = Now;
                return false;
            }
            var errors = st.SessionRequestState?.RequestErrors;
            if (errors != null && errors.Count > 0)
            {
                Coop.DisarmPendingSession();
                fail = $"RequestErrors not empty ({errors.Count}): {Safe(() => errors.Peek().ToString())}";
                return false;
            }
            if (st.Stage == ClientFlowStage.LoadingToGame || st.Stage == ClientFlowStage.InGame)
            {
                bool coop = Coop.SessionsStarted > s_coopBase;
                HookUtil.Log.LogInfo(P + $"coop-start: stage={st.Stage}, co-op session created={coop}");
                if (!coop) { Coop.DisarmPendingSession(); fail = "the started session is not the co-op session (see the 'coop StartSession' lines)"; return false; }
                return true;
            }
            if (Now - s_stableSince > 5)
            {
                s_stableSince = Now;
                HookUtil.Log.LogInfo(P + $"coop-start: waiting, stage={st.Stage}");
            }
            return false;
        }

        private static bool StepWaitInGame(ViewFrame vf, ref string fail)
        {
            var st = vf.ClientFlow;
            if (st.Stage == ClientFlowStage.MainMenu && CmdElapsed > 5 && s_stageAtCmdStart != ClientFlowStage.MainMenu)
            {
                fail = "unexpected return to the main menu while loading";
                return false;
            }
            bool inGame = st.Stage == ClientFlowStage.InGame;
            var svb = SessionViewBinding.Instance;
            bool bound = svb != null && svb.State == SessionViewBinding.ViewState.Bound;
            bool cinematic = CinematicLock();
            bool hero = HasHero(vf);
            bool ok = inGame && bound && hero && !cinematic;
            if (!ok) { s_stableSince = -1; return false; }
            if (s_stableSince < 0) s_stableSince = Now;
            if (Now - s_stableSince < 2.0) return false;
            HookUtil.Log.LogInfo(P + $"in game: stage=InGame binding=Bound hero=True cinematic=False (waited {CmdElapsed:0.0} s)");
            return true;
        }

        private static bool StepWait(Cmd c, ref string fail)
        {
            if (c.Args.Length == 0 || !double.TryParse(c.Args[0], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double s) || s < 0)
            {
                fail = "expected argument: seconds";
                return false;
            }
            return CmdElapsed >= s;
        }

        // T-054: "the host is in game", shared between the instances by a named Windows event (disappears with the host's process).
        // Without this guard, a guest entering before the host would start the session in ITS OWN realm, which the host would then save
        // over its own.
        private static EventWaitHandle s_hostEvent;
        private static string HostEventName => $"Local\\nrftw-local-host-ingame-{Coop.Port}";

        private static void SignalHostStage(bool inGame)
        {
            if (!Coop.Configured || !Coop.LocalCoopHost.Value) return;
            try
            {
                s_hostEvent ??= new EventWaitHandle(false, EventResetMode.ManualReset, HostEventName);
                if (inGame) s_hostEvent.Set(); else s_hostEvent.Reset();
            }
            catch (Exception e) { HookUtil.Log.LogError(P + $"cannot signal the host: {e.Message}"); }
        }

        private static bool HostInGame()
        {
            if (!OperatingSystem.IsWindows() || !EventWaitHandle.TryOpenExisting(HostEventName, out var h)) return false;
            using (h) return h.WaitOne(0);
        }

        private static readonly Regex s_safeName = new Regex("^[A-Za-z0-9_-]{1,64}$");

        private static bool StepScreenshot(Cmd c, ref string fail)
        {
            if (s_phase == 0)
            {
                string name = c.Args.Length > 0 ? c.Args[0] : "shot";
                if (!s_safeName.IsMatch(name)) { fail = "invalid name (letters, digits, _ and - only)"; return false; }
                string dir = ScreenshotDir;
                if (string.IsNullOrEmpty(dir) || !Path.IsPathFullyQualified(dir)) { fail = $"TestScreenshotDir must be an absolute path ({dir})"; return false; }
                string full = Path.GetFullPath(dir);
                string game = Path.GetFullPath(Paths.GameRootPath).TrimEnd('\\') + "\\";
                if ((full.TrimEnd('\\') + "\\").StartsWith(game, StringComparison.OrdinalIgnoreCase))
                {
                    fail = "TestScreenshotDir is inside the game folder: refused (rule 1)";
                    return false;
                }
                Directory.CreateDirectory(full);
                s_screenshotPath = Path.Combine(full, name + ".png");
                if (File.Exists(s_screenshotPath)) File.Delete(s_screenshotPath);
                UnityEngine.ScreenCapture.CaptureScreenshot(s_screenshotPath);
                HookUtil.Log.LogInfo(P + $"screenshot requested: {s_screenshotPath}");
                s_phase = 1;
                return false;
            }
            if (File.Exists(s_screenshotPath) && new FileInfo(s_screenshotPath).Length > 0)
            {
                HookUtil.Log.LogInfo(P + $"screenshot written ({new FileInfo(s_screenshotPath).Length} bytes)");
                return true;
            }
            return false;
        }

        private static bool StepToMenu(ViewFrame vf, ref string fail)
        {
            var st = vf.ClientFlow;
            if (s_phase == 0)
            {
                if (st.Stage != ClientFlowStage.InGame && st.Stage != ClientFlowStage.LoadingToGame)
                {
                    fail = $"stage={st.Stage}, InGame or LoadingToGame expected";
                    return false;
                }
                s_saveBaseline = SaveCount;
                HookUtil.Log.LogInfo(P + $"to-menu: ProceedToMainMenu() (save writes so far: {s_saveBaseline})");
                st.ProceedToMainMenu();
                s_phase = 1;
                return false;
            }
            if (st.Stage != ClientFlowStage.InGame && st.Stage != ClientFlowStage.LoadingToGame)
            {
                HookUtil.Log.LogInfo(P + $"to-menu: stage={st.Stage}");
                return true;
            }
            return false;
        }

        private static bool StepWaitSave(ref string fail)
        {
            if (s_phase == 0)
            {
                if (s_saveBaseline < 0) s_saveBaseline = SaveCount;
                HookUtil.Log.LogInfo(P + $"wait-save: waiting for a write (reference={s_saveBaseline}, current={SaveCount})");
                s_phase = 1;
            }
            int now = SaveCount;
            if (now > s_saveBaseline)
            {
                long t = Interlocked.Read(ref s_lastWriteTicks);
                HookUtil.Log.LogInfo(P + $"wait-save: save written (SaveFileIO.WriteImpl x{now - s_saveBaseline}, HandleLocalSave total={Volatile.Read(ref s_handleLocalSaveCount)}, " +
                                     $"last at {new DateTime(t, DateTimeKind.Utc):HH:mm:ss.fff} UTC)");
                s_saveBaseline = -1;
                return true;
            }
            return false;
        }

        // T-039b: walk-to-ally [seconds=45] [distance=3]: the local hero walks to the nearest allied hero, through the movement input
        // of the local player (like a gamepad stick), seen by all clients. World direction XZ; a possible angle
        // offset (camera-relative movement) is measured after 1.5 s of walking, then corrected.
        private static double s_walkStartDist, s_walkLastLog, s_walkProbeAt, s_walkOffset;
        private static bool s_walkCalibrated;
        private static double s_walkCheckAt, s_walkDetourUntil;
        private static int s_walkDetourSign;
        private static float s_walkCheckX, s_walkCheckZ;
        private static float s_walkProbeX, s_walkProbeZ, s_walkCmdAngle;

        private static bool StepWalkToAlly(Cmd c, ViewFrame vf)
        {
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            double max = c.Args.Length > 0 && double.TryParse(c.Args[0], System.Globalization.NumberStyles.Float, ci, out double m) ? m : 45;
            double stop = c.Args.Length > 1 && double.TryParse(c.Args[1], System.Globalization.NumberStyles.Float, ci, out double sd) ? sd : 3;
            if (!TryHeroPositions(vf, out UnityEngine.Vector3 me, out UnityEngine.Vector3 ally, out string why))
            {
                CoopWalk.Stop();
                HookUtil.Log.LogWarning(P + $"walk-to-ally: {why}; command finished without walking");
                return true;
            }
            float dx = ally.x - me.x, dz = ally.z - me.z;
            double dist = System.Math.Sqrt(dx * dx + dz * dz);
            if (s_phase == 0)
            {
                s_phase = 1; s_walkStartDist = dist; s_walkLastLog = 0; s_walkCalibrated = false; s_walkOffset = 0; s_walkProbeAt = -1;
                s_walkCheckAt = -1; s_walkDetourUntil = 0; s_walkDetourSign = -1;
                HookUtil.Log.LogInfo(P + $"walk-to-ally: starting {dist:0.0} m from the ally (local {Vec(me)}, ally {Vec(ally)}), stopping at {stop:0.0} m or after {max:0} s");
            }
            if (dist <= stop || CmdElapsed >= max)
            {
                CoopWalk.Stop();
                HookUtil.Log.LogInfo(P + $"walk-to-ally: {(dist <= stop ? "arrived" : "timed out")} at {dist:0.0} m from the ally (start {s_walkStartDist:0.0} m, {CmdElapsed:0.0} s, " +
                                     $"measured angle offset {s_walkOffset * 180 / System.Math.PI:0} °, inputs written={CoopWalk.Written}); local {Vec(me)}, ally {Vec(ally)}");
                return true;
            }
            double want = System.Math.Atan2(dz, dx);
            if (!s_walkCalibrated)
            {
                if (s_walkProbeAt < 0) { s_walkProbeAt = CmdElapsed; s_walkProbeX = me.x; s_walkProbeZ = me.z; s_walkCmdAngle = (float)want; }
                else if (CmdElapsed - s_walkProbeAt >= 1.5)
                {
                    float mx = me.x - s_walkProbeX, mz = me.z - s_walkProbeZ;
                    if (mx * mx + mz * mz > 0.25f)
                    {
                        double off = System.Math.Atan2(mz, mx) - s_walkCmdAngle;
                        while (off > System.Math.PI) off -= 2 * System.Math.PI;
                        while (off < -System.Math.PI) off += 2 * System.Math.PI;
                        s_walkOffset = off;
                        HookUtil.Log.LogInfo(P + $"walk-to-ally: input/movement angle offset = {off * 180 / System.Math.PI:0} ° (moved {System.Math.Sqrt(mx * mx + mz * mz):0.0} m in 1.5 s)");
                    }
                    else HookUtil.Log.LogWarning(P + "walk-to-ally: no movement measured in 1.5 s (hero stuck or input ignored)");
                    s_walkCalibrated = true;
                }
            }
            double a = s_walkCalibrated ? want - s_walkOffset : s_walkCmdAngle;
            if (s_walkCalibrated)
            {
                // Simple avoidance: if less than 0.4 m was covered in 1.5 s, a ±75° detour (alternating) for 1.5 s.
                if (s_walkCheckAt < 0) { s_walkCheckAt = CmdElapsed; s_walkCheckX = me.x; s_walkCheckZ = me.z; }
                else if (CmdElapsed - s_walkCheckAt >= 1.5)
                {
                    float px = me.x - s_walkCheckX, pz = me.z - s_walkCheckZ;
                    if (px * px + pz * pz < 0.16f && CmdElapsed >= s_walkDetourUntil)
                    {
                        s_walkDetourSign = s_walkDetourSign > 0 ? -1 : 1;
                        s_walkDetourUntil = CmdElapsed + 1.5;
                        HookUtil.Log.LogInfo(P + $"walk-to-ally: stuck at {dist:0.0} m, detour {(s_walkDetourSign > 0 ? "+" : "-")}75 ° for 1.5 s");
                    }
                    s_walkCheckAt = CmdElapsed; s_walkCheckX = me.x; s_walkCheckZ = me.z;
                }
                if (CmdElapsed < s_walkDetourUntil) a += s_walkDetourSign * 75 * System.Math.PI / 180;
            }
            CoopWalk.Set((float)System.Math.Cos(a), (float)System.Math.Sin(a));
            if (CmdElapsed - s_walkLastLog >= 3) { s_walkLastLog = CmdElapsed; HookUtil.Log.LogInfo(P + $"walk-to-ally: {dist:0.0} m (local {Vec(me)})"); }
            return false;
        }

        private static string Vec(UnityEngine.Vector3 p)
        {
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            return $"({p.x.ToString("0.00", ci)}, {p.y.ToString("0.00", ci)}, {p.z.ToString("0.00", ci)})";
        }

        private static bool TryHeroPositions(ViewFrame vf, out UnityEngine.Vector3 me, out UnityEngine.Vector3 ally, out string why)
        {
            me = ally = default; why = null;
            var api = vf.Players;
            if (api == null) { why = "PlayerViewsAPI null"; return false; }
            if (!api.TryGetLocalPlayerRef(out PlayerRef pr)) { why = "no local player"; return false; }
            if (!api.TryGetHeroView(pr, out HeroView hv) || hv == null) { why = "no view of the local hero"; return false; }
            me = hv.transform.position;
            bool found = false; float best = float.MaxValue;
            for (int i = 0; i <= 8; i++)
            {
                if (i == pr._index) continue;
                var r = new PlayerRef { _index = i };
                if (!api.TryGetHeroView(r, out HeroView v) || v == null || v.Pointer == hv.Pointer) continue;
                var q = v.transform.position;
                float d = (q - me).sqrMagnitude;
                if (d < best) { best = d; ally = q; found = true; }
            }
            if (!found) why = "no allied hero visible";
            return found;
        }

        private static bool s_quitWaitLogged;

        private static bool StepQuit(ViewFrame vf)
        {
            // T-039b: co-op, departure announced but session not destroyed yet (channel open, waiting for the removal to be confirmed):
            // QuitGame would wait for the Quantum thread of a stuck session. We let the departure finish (25 s at most).
            if (Coop.LeaveInProgress && CmdElapsed < 25)
            {
                if (!s_quitWaitLogged) { s_quitWaitLogged = true; HookUtil.Log.LogInfo(P + "quit: co-op departure in progress, waiting for the session to be destroyed (" + Coop.SessionDestructionState() + ")"); }
                return false;
            }
            bool last = s_index == s_cmds.Count - 1;
            if (last) { Done(vf, quitAfter: true); return false; }
            Quit(vf, "quit");
            s_finished = true;
            return false;
        }

        // ================= end =================
        private static void Done(ViewFrame vf, bool quitAfter)
        {
            CoopWalk.Stop();
            s_finished = true;
            HookUtil.Log.LogInfo(P + $"DONE ({s_cmds.Count} commands, save writes={SaveCount}, HandleLocalSave={Volatile.Read(ref s_handleLocalSaveCount)})");
            if (quitAfter) Quit(vf, "quit");
        }

        private static void Fail(string cmd, string reason, ViewFrame vf)
        {
            CoopWalk.Stop();
            s_finished = true;
            HookUtil.Log.LogError(P + $"FAIL {cmd} {reason}");
            Quit(vf, "after FAIL");
        }

        private static void Quit(ViewFrame vf, string why)
        {
            if (s_quitIssued) return;
            s_quitIssued = true;
            try
            {
                var api = vf?.ClientFlow;
                if (api == null) { HookUtil.Log.LogError(P + $"quit ({why}) impossible: ClientFlowAPI null"); return; }
                string stage = SafeStage(vf).ToString();
                HookUtil.Log.LogInfo(P + $"quit ({why}): ClientFlowAPI.QuitGame() (stage={stage}" + (Coop.Configured ? "; coop " + Coop.SessionDestructionState() : "") + ")");
                StartQuitWatchdog();
                api.QuitGame();
                HookUtil.Log.LogInfo(P + "quit: ClientFlowAPI.QuitGame() returned (Application.Quit requested)");
            }
            catch (Exception e)
            {
                HookUtil.Log.LogError(P + $"quit ({why}): exception {e.Message}");
            }
        }

        /// <summary>T-039b: log only. Background thread that notes, every 5 s for 90 s, that the process is still alive
        /// after QuitGame (and the state of the co-op session): helps locate a hang on exit. Closes nothing.</summary>
        private static void StartQuitWatchdog()
        {
            try
            {
                var t = new Thread(() =>
                {
                    for (int i = 1; i <= 18; i++)
                    {
                        Thread.Sleep(5000);
                        try { HookUtil.Log.LogInfo(P + $"quit: process still alive {i * 5} s after QuitGame" + (Coop.Configured ? "; coop " + Coop.SessionDestructionState() : "")); } catch { }
                    }
                }) { IsBackground = true, Name = "nrftw-quit-watchdog" };
                t.Start();
            }
            catch { }
        }

        // ================= safeguards =================

        /// <summary>
        /// True if the official backend is off: ViewFrame.MoonBackendNew null (ForceOfflineMode, see
        /// config-overrides.md §4.1) and SaveDataManager.Status == Offline.
        /// </summary>
        private static bool BackendOfficiallyOff(ViewFrame vf, out string why)
        {
            why = null;
            if (vf.MoonBackendNew != null) { why = "ViewFrame.MoonBackendNew not null"; return false; }
            var sdm = vf.SaveDataManager;
            if (sdm == null) { why = "SaveDataManager null"; return false; }
            if (sdm.Status != SaveDataStatus.Offline) { why = $"SaveDataManager.Status={sdm.Status}"; return false; }
            return true;
        }

        /// <summary>IsSoloRealm without the forcing of hook A (Local mode).</summary>
        private static bool RawIsSolo(SaveDataManager.Realm r)
        {
            SoloGuards.RawQuery = true;
            try { return r.IsSoloRealm; }
            finally { SoloGuards.RawQuery = false; }
        }

        // ================= "in game" predicates =================
        private static bool CinematicLock()
        {
            try
            {
                var vf = ViewFrame.ActiveNoAssertMaybeNull;
                if (vf == null) return false;
                var f = vf.GetQtnSession()?.Game?.Frames?.Verified;
                if (f != null && vf.Players != null && vf.Players.TryGetLocalPlayerRef(out var pr))
                {
                    var hero = f.GetPlayerHero(pr);
                    if (hero.Version != 0)
                        return Quantum.CinematicAPI.IsPlayerCharacterCurrentlyPartOfCinematic(f, hero);
                }
                return false;
            }
            catch { return false; }
        }

        private static bool s_heroWarned;
        private static bool HasHero(ViewFrame vf)
        {
            try
            {
                var api = vf.Players;
                if (api == null) return false;
                if (!api.TryGetLocalPlayerRef(out PlayerRef pr)) return false;
                return api.TryGetHeroView(pr, out _);
            }
            catch (Exception e)
            {
                if (!s_heroWarned) { s_heroWarned = true; HookUtil.Log.LogWarning(P + $"cannot test the local hero ({e.Message}): ignored"); }
                return true;
            }
        }

        // ================= tracing =================
        private static ClientFlowStage SafeStage(ViewFrame vf)
        {
            try { return vf.ClientFlow.Stage; } catch { return (ClientFlowStage)(-1); }
        }

        private static void TraceTransitions(ViewFrame vf)
        {
            if (vf == null) return;
            int stage = (int)SafeStage(vf);
            if (stage != s_lastStage)
            {
                HookUtil.Log.LogInfo(P + $"stage {(s_lastStage < 0 ? "?" : ((ClientFlowStage)s_lastStage).ToString())} -> {(ClientFlowStage)stage}");
                SignalHostStage((ClientFlowStage)stage == ClientFlowStage.InGame);
                s_lastStage = stage;
            }
            int init = vf.IsInitializationComplete ? 1 : 0;
            if (init != s_lastInit) { HookUtil.Log.LogInfo(P + $"IsInitializationComplete={init == 1}"); s_lastInit = init; }

            int sdm = -1;
            try { var m = vf.SaveDataManager; sdm = m == null ? -1 : (int)m.Status; } catch { }
            if (sdm != s_lastSdmStatus)
            {
                HookUtil.Log.LogInfo(P + $"SaveDataManager.Status={(sdm < 0 ? "null" : ((SaveDataStatus)sdm).ToString())}");
                s_lastSdmStatus = sdm;
            }
            int svb = -1;
            try { var b = SessionViewBinding.Instance; svb = b == null ? -1 : (int)b.State; } catch { }
            if (svb != s_lastSvbState)
            {
                HookUtil.Log.LogInfo(P + $"SessionViewBinding.State={(svb < 0 ? "null" : ((SessionViewBinding.ViewState)svb).ToString())}");
                s_lastSvbState = svb;
            }
            int cin = CinematicLock() ? 1 : 0;
            if (cin != s_lastCinematic) { HookUtil.Log.LogInfo(P + $"CinematicLock={cin == 1}"); s_lastCinematic = cin; }

            int w = SaveCount;
            if (w != s_loggedWriteImpl) { HookUtil.Log.LogInfo(P + $"SaveFileIO.WriteImpl finished (total {w})"); s_loggedWriteImpl = w; }
            int h = Volatile.Read(ref s_handleLocalSaveCount);
            if (h != s_loggedHandleLocal) { HookUtil.Log.LogInfo(P + $"SaveDataHandler.HandleLocalSave finished (total {h})"); s_loggedHandleLocal = h; }
        }

        private static string DescribeState(ViewFrame vf)
        {
            try
            {
                MenuReady(vf, out string why);
                var svb = SessionViewBinding.Instance;
                return $"stage={SafeStage(vf)} menu={(why ?? "ready")} binding={(svb == null ? "null" : svb.State.ToString())} cinematic={CinematicLock()} writes={SaveCount}";
            }
            catch (Exception e) { return $"unreadable state ({e.Message})"; }
        }

        private static string Safe(Func<string> f)
        {
            try { return f(); } catch (Exception e) { return $"?({e.GetType().Name})"; }
        }

        private static string SafeGuid(Func<string> f)
        {
            try { return f(); } catch { return null; }
        }

        // ================= reading the metadata =================

        /// <summary>
        /// The interop getter "ref CharacterMetadata Metadata" is unusable: CharacterMetadata is exposed
        /// as a class (boxed struct), and the interop reinterprets the native pointer as a managed reference.
        /// We therefore call the native code of the getter directly (method pointer read in the IL2CPP MethodInfo,
        /// no hard-coded RVA), then box a copy of the struct.
        /// </summary>
        private static unsafe class Meta
        {
            private static IntPtr s_charGetter, s_realmGetter;

            private static IntPtr MethodInfoPrefix(Type t, string prefix)
            {
                foreach (var f in t.GetFields(BindingFlags.NonPublic | BindingFlags.Static))
                    if (f.Name.StartsWith(prefix, StringComparison.Ordinal)) return (IntPtr)f.GetValue(null);
                throw new MissingFieldException(t.FullName, prefix + "*");
            }

            private static IntPtr CallRefGetter(IntPtr methodInfo, IntPtr boxedThis)
            {
                IntPtr fn = *(IntPtr*)methodInfo; // Il2CppMethodInfo.methodPointer (first field)
                if (fn == IntPtr.Zero) throw new InvalidOperationException("null methodPointer");
                IntPtr self = IL2CPP.il2cpp_object_unbox(boxedThis);
                return ((delegate* unmanaged<IntPtr, IntPtr, IntPtr>)fn)(self, methodInfo);
            }

            internal static CharacterMetadata Character(SaveDataManager.Character c)
            {
                try
                {
                    if (s_charGetter == IntPtr.Zero)
                        s_charGetter = MethodInfoPrefix(typeof(SaveDataManager.Character), "NativeMethodInfoPtr_get_Metadata_");
                    IntPtr data = CallRefGetter(s_charGetter, c.Pointer);
                    if (data == IntPtr.Zero) return null;
                    return new CharacterMetadata(IL2CPP.il2cpp_value_box(Il2CppClassPointerStore<CharacterMetadata>.NativeClassPtr, data));
                }
                catch (Exception e)
                {
                    HookUtil.Log.LogWarning(P + $"unreadable character metadata: {e.Message}");
                    return null;
                }
            }

            internal static RealmMetadata Realm(SaveDataManager.Realm r)
            {
                try
                {
                    if (s_realmGetter == IntPtr.Zero)
                        s_realmGetter = MethodInfoPrefix(typeof(SaveDataManager.Realm), "NativeMethodInfoPtr_get_Metadata_");
                    IntPtr data = CallRefGetter(s_realmGetter, r.Pointer);
                    if (data == IntPtr.Zero) return null;
                    return new RealmMetadata(IL2CPP.il2cpp_value_box(Il2CppClassPointerStore<RealmMetadata>.NativeClassPtr, data));
                }
                catch (Exception e)
                {
                    HookUtil.Log.LogWarning(P + $"unreadable realm metadata: {e.Message}");
                    return null;
                }
            }

            private static int s_lastRealmOff = int.MinValue, s_hasValueOff, s_valueOff;
            private static bool s_lastRealmWarned;

            /// <summary>
            /// CharacterMetadata.LastRealmId (Nullable&lt;Guid&gt;) read raw: the generic interop accessor
            /// Nullable&lt;Guid&gt; is not reliable (attempt 1: always "none"). Offsets requested at runtime.
            /// </summary>
            internal static string LastRealmId(CharacterMetadata m)
            {
                try
                {
                    if (s_lastRealmOff == int.MinValue)
                    {
                        IntPtr klass = Il2CppClassPointerStore<CharacterMetadata>.NativeClassPtr;
                        IntPtr f = IL2CPP.GetIl2CppField(klass, "LastRealmId");
                        if (f == IntPtr.Zero) throw new MissingFieldException("CharacterMetadata.LastRealmId");
                        IntPtr nk = IL2CPP.il2cpp_class_from_type(IL2CPP.il2cpp_field_get_type(f));
                        IntPtr hv = IL2CPP.GetIl2CppField(nk, "hasValue");
                        if (hv == IntPtr.Zero) hv = IL2CPP.GetIl2CppField(nk, "has_value");
                        IntPtr v = IL2CPP.GetIl2CppField(nk, "value");
                        if (hv == IntPtr.Zero || v == IntPtr.Zero) throw new MissingFieldException("Nullable<Guid>.hasValue/value");
                        // Offsets in the boxed Nullable class: a 0x10 header to subtract for the embedded struct.
                        s_hasValueOff = (int)IL2CPP.il2cpp_field_get_offset(hv) - 0x10;
                        s_valueOff = (int)IL2CPP.il2cpp_field_get_offset(v) - 0x10;
                        s_lastRealmOff = (int)IL2CPP.il2cpp_field_get_offset(f);
                        HookUtil.Log.LogInfo(P + $"LastRealmId: offset 0x{s_lastRealmOff:X} (hasValue +{s_hasValueOff}, value +{s_valueOff})");
                    }
                    byte* p = (byte*)m.Pointer + s_lastRealmOff;
                    if (p[s_hasValueOff] == 0) return null;
                    return new Guid(new ReadOnlySpan<byte>(p + s_valueOff, 16)).ToString();
                }
                catch (Exception e)
                {
                    if (!s_lastRealmWarned) { s_lastRealmWarned = true; HookUtil.Log.LogWarning(P + $"unreadable LastRealmId: {e.Message}"); }
                    return null;
                }
            }

            /// <summary>
            /// Shows the real state of LastRealmId: hasValue byte and number of non-zero bytes of the value
            /// (the GUID is never written). The constructor CharacterMetadata(CharacterContents, ...)
            /// (RVA 0x5E1B7E0) writes 16 zero bytes at +0x5C then 8 zero bytes at +0x6C: the field is therefore
            /// always null for metadata built locally.
            /// </summary>
            internal static string LastRealmRaw(CharacterMetadata m)
            {
                LastRealmId(m); // initializes the offsets
                if (s_lastRealmOff == int.MinValue) return "unknown offsets";
                byte* p = (byte*)m.Pointer + s_lastRealmOff;
                int nz = 0;
                for (int i = 0; i < 16; i++) if (p[s_valueOff + i] != 0) nz++;
                int nzAll = 0;
                for (int i = 0; i < 0x14; i++) if (p[i] != 0) nzAll++;
                return $"hasValue={p[s_hasValueOff]} octets_valeur_non_nuls={nz}/16 octets_non_nuls_du_champ={nzAll}/20 " +
                       (p[s_hasValueOff] == 0 && nzAll == 0 ? "=> really null (default value)" : "=> not null");
            }

            // ---------- values that change while playing (T-023), read raw, offsets requested at runtime ----------
            private static bool s_valOffReady;
            private static int c_common, c_lastLogged, c_lastPos, c_play, c_xp, c_gold, c_level, r_common;
            private static int mc_checksum, mc_create, mc_update;
            private const int BoxHeader = 0x10; // Il2CppObject header subtracted for an embedded struct field

            private static IntPtr Fld(IntPtr klass, string name)
            {
                IntPtr f = IL2CPP.GetIl2CppField(klass, name);
                if (f == IntPtr.Zero) throw new MissingFieldException(name);
                return f;
            }

            private static int Off(IntPtr f) => (int)IL2CPP.il2cpp_field_get_offset(f);

            private static void InitValueOffsets()
            {
                if (s_valOffReady) return;
                IntPtr ck = Il2CppClassPointerStore<CharacterMetadata>.NativeClassPtr;
                IntPtr fCommon = Fld(ck, "Common");
                c_common = Off(fCommon);
                IntPtr mk = IL2CPP.il2cpp_class_from_type(IL2CPP.il2cpp_field_get_type(fCommon));
                mc_checksum = Off(Fld(mk, "ContentsChecksum")) - BoxHeader;
                mc_create = Off(Fld(mk, "CreationTimeUtcTicks")) - BoxHeader;
                mc_update = Off(Fld(mk, "LastUpdateUtcTicks")) - BoxHeader;
                c_lastLogged = Off(Fld(ck, "LastLoggedIn"));
                c_lastPos = Off(Fld(ck, "LastPosition"));
                c_play = Off(Fld(ck, "Playtime"));
                c_xp = Off(Fld(ck, "XP"));
                c_gold = Off(Fld(ck, "Gold"));
                c_level = Off(Fld(ck, "Level"));
                r_common = Off(Fld(Il2CppClassPointerStore<RealmMetadata>.NativeClassPtr, "Common"));
                s_valOffReady = true;
                // dump.cs (build 22928553) + 0x10 header: Common 0x10, LastLoggedIn 0x80, LastPosition 0x88,
                // Playtime 0xA0, Level 0xFC, XP 0x100, Gold 0x128; MetadataCommon: checksum 0x8, creation 0x10, update 0x18.
                bool asDump = c_common == 0x10 && c_lastLogged == 0x80 && c_lastPos == 0x88 && c_play == 0xA0 && c_level == 0xFC
                              && c_xp == 0x100 && c_gold == 0x128 && mc_checksum == 0x8 && mc_create == 0x10 && mc_update == 0x18 && r_common == 0x10;
                var msg = P + $"metadata offsets: Common 0x{c_common:X} (checksum +0x{mc_checksum:X}, creation +0x{mc_create:X}, update +0x{mc_update:X}) " +
                          $"LastLoggedIn 0x{c_lastLogged:X} LastPosition 0x{c_lastPos:X} Playtime 0x{c_play:X} Level 0x{c_level:X} XP 0x{c_xp:X} Gold 0x{c_gold:X} " +
                          $"realm.Common 0x{r_common:X} ({(asDump ? "same as dump.cs" : "DIFFERENT from dump.cs")})";
                if (asDump) HookUtil.Log.LogInfo(msg); else HookUtil.Log.LogWarning(msg);
            }

            private static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

            /// <summary>Photon.Deterministic.FP: 48.16 fixed point (RAW_ONE = 65536).</summary>
            internal static string Fp(long raw) => (raw / 65536.0).ToString("0.###", Inv);

            private static string Duration(long fpRawSeconds)
            {
                double s = fpRawSeconds / 65536.0;
                var ts = TimeSpan.FromSeconds(System.Math.Max(0, s));
                return $"{s.ToString("0.0", Inv)}s ({(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00})";
            }

            /// <summary>Quantum.FPDateTime: 100 ns ticks (get_DaysSinceRealmStart divides by 0xC92A69C000 = 1 day).</summary>
            private static string FpDateTime(long ticks)
            {
                if (ticks < 0) return $"{ticks} (negative)";
                var ts = new TimeSpan(ticks);
                return $"j{ts.Days} {ts.Hours:00}:{ts.Minutes:00}:{ts.Seconds:00} (ticks={ticks})";
            }

            private static string Utc(long ticks)
            {
                if (ticks <= 0 || ticks > DateTime.MaxValue.Ticks) return $"{ticks} (out of range)";
                return new DateTime(ticks, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm:ss.fff", Inv) + "Z";
            }

            /// <summary>Checksum of the contents (not an identifier): first 8 hexadecimal digits.</summary>
            private static string Sum(ulong v) => v.ToString("X16").Substring(0, 8);

            internal static string CharacterValues(CharacterMetadata m)
            {
                InitValueOffsets();
                byte* p = (byte*)m.Pointer;
                byte* c = p + c_common;
                return $"temps_de_jeu={Duration(*(long*)(p + c_play))} updated_utc={Utc(*(long*)(c + mc_update))} " +
                       $"LastLoggedIn={FpDateTime(*(long*)(p + c_lastLogged))} " +
                       $"LastPosition=({Fp(*(long*)(p + c_lastPos))}, {Fp(*(long*)(p + c_lastPos + 8))}, {Fp(*(long*)(p + c_lastPos + 16))}) " +
                       $"level={*(int*)(p + c_level)} xp={Fp(*(long*)(p + c_xp))} or={*(int*)(p + c_gold)} " +
                       $"contents_sum={Sum(*(ulong*)(c + mc_checksum))} created_utc={Utc(*(long*)(c + mc_create))}";
            }

            /// <summary>Real date (UTC ticks) of the last save of the realm; 0 if unreadable.</summary>
            internal static long RealmUpdateTicks(RealmMetadata m)
            {
                try { InitValueOffsets(); return *(long*)((byte*)m.Pointer + r_common + mc_update); }
                catch (Exception e) { HookUtil.Log.LogWarning(P + $"unreadable realm date: {e.Message}"); return 0; }
            }

            internal static string RealmValues(RealmMetadata m)
            {
                InitValueOffsets();
                byte* c = (byte*)m.Pointer + r_common;
                return $"updated_utc={Utc(*(long*)(c + mc_update))} contents_sum={Sum(*(ulong*)(c + mc_checksum))} created_utc={Utc(*(long*)(c + mc_create))}";
            }

            /// <summary>
            /// Identifier of an entry, in the same format as LastRealmId. Il2CppSystem.Guid is a blittable struct
            /// in the interop: its ToString() returns the type name, hence the read of the 16 bytes.
            /// </summary>
            internal static string GuidOf(Il2CppSystem.Guid g)
            {
                if (sizeof(Il2CppSystem.Guid) != 16) throw new InvalidOperationException("unexpected size of Il2CppSystem.Guid");
                return new Guid(new ReadOnlySpan<byte>(&g, 16)).ToString();
            }
        }
    }
}
