using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using BepInEx.Configuration;
using frameworks.session;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Moon.Forsaken;
using Moon.GameSession;
using Moon.TheLoop;
using Photon.Client;
using Photon.Deterministic;
using Photon.Deterministic.Protocol;
using Photon.Realtime;

namespace NrftwLocal
{
    /// <summary>
    /// T-037 (J6, lot L1): offline local co-op. The SessionHandlerOnline transport is replaced with a loopback TCP
    /// channel (docs/re/coop-relay.md §3.1). Fake relay in the host instance: logs the messages and answers
    /// StartRequest (Quantum 21) with a SimulationStart (5) built with the game's serializers.
    ///
    /// Activation (all required, otherwise nothing changes compared with 0.5.0):
    ///   --nrftw-instance=N; LocalCoop = true (instance cfg); ForceOfflineMode=true in config_overrides.csv
    ///   at load time; then, each time the channel opens, ViewFrame.MoonBackendNew null and ForceOfflineMode true
    ///   as read in the game (same rule as OfflineGate, independent of Mode).
    /// Absolute safeguard (as soon as LocalCoop is configured): every Photon connection is refused, whatever the
    /// address (ConnectUsingSettings, CallConnect, ReconnectToMaster, ReconnectAndRejoin, PhotonPeer.Connect x2).
    /// The local channel only connects to 127.0.0.1 and the relay only listens on 127.0.0.1.
    /// </summary>
    internal static class Coop
    {
        private const string L = "[NrftwLocal] coop ";
        internal const int DefaultPort = 47015;
        private const int ClientStateJoined = 9;

        // ---------- options (section [Coop] of the instance cfg) ----------
        internal static ConfigEntry<bool> LocalCoop;
        internal static ConfigEntry<bool> LocalCoopHost;
        internal static ConfigEntry<int> LocalCoopPort;
        internal static ConfigEntry<bool> LocalCoopFakeStart;

        /// <summary>Load-time conditions met (instance, LocalCoop, offline CSV). The Photon safeguard is in place.</summary>
        internal static bool Configured { get; private set; }
        internal static string NotConfiguredReason { get; private set; } = "not evaluated";
        internal static int Port => LocalCoopPort == null ? DefaultPort : LocalCoopPort.Value;

        // ---------- channel state (written on the main thread, read everywhere) ----------
        private static CoopLink s_link;
        private static SessionHandlerOnline s_handler;       // strong reference (gchandle) for as long as the channel lives
        private static IntPtr s_handlerPtr;                    // fast comparison inside the hooks
        private static IntPtr s_peerPtr;                       // RealtimeClient.RealtimePeer of the co-op session
        private static int s_stateOffset = -1, s_actorOffset = -1;
        private static double s_nextConnectTry;
        private static CoopRelay s_relay;
        private static int s_sessionPermit;                    // 1: the next multiplayer StartSession is allowed (SoloGuards B)

        private static readonly System.Diagnostics.Stopwatch s_clock = System.Diagnostics.Stopwatch.StartNew();
        internal static double Now => s_clock.Elapsed.TotalSeconds;

        // =====================================================================================================
        // Configuration and hook installation
        // =====================================================================================================

        internal static void Bind(ConfigFile cfg)
        {
            LocalCoop = cfg.Bind("Coop", "LocalCoop", false,
                "J6 (T-037): OFFLINE local co-op. Only active with --nrftw-instance=N and ForceOfflineMode=true, official backend off. " +
                "Replaces the Photon transport of SessionHandlerOnline with a TCP channel on 127.0.0.1 and refuses every Photon connection.");
            LocalCoopHost = cfg.Bind("Coop", "LocalCoopHost", false,
                "This instance hosts the relay (listens on 127.0.0.1:LocalCoopPort only). Lot L1: fake relay (log + SimulationStart).");
            LocalCoopPort = cfg.Bind("Coop", "LocalCoopPort", DefaultPort,
                "TCP port of the local relay (127.0.0.1). 47015 by default: outside the Steam ranges (27015-27050) and outside the Windows dynamic range (49152+).");
            LocalCoopFakeStart = cfg.Bind("Coop", "LocalCoopFakeStart", true,
                "true: fake relay of lot L1 (SimulationStart only, no tick loop). false: real relay of lot L2 " +
                "(SimulationStart, AddPlayer, tick loop, RttUpdate, TickChecksum, save answers 13 and 8).");
            LocalCoopRelaySaveDir = cfg.Bind("Coop", "LocalCoopRelaySaveDir", "",
                "Relay (host): ABSOLUTE folder where the received save packets are written (cycle by cycle, for analysis). " +
                "Empty: nothing is written. Refused inside the game folder and under LocalLow\\Moon Studios.");
            LocalCoopRelayInputDelta = cfg.Bind("Coop", "LocalCoopRelayInputDelta", false,
                "Relay (host): false (default): the relay sends the SessionConfig back with InputDeltaCompression=false in SimulationStart " +
                "(the client applies the server's config): full inputs 102 both ways. true: keeps the delta compression " +
                "(the relay sends 103 with the game's DeterministicDeltaCompression.ComputeDelta; delta inputs from the clients are not decoded yet).");
            LocalCoopDiag = cfg.Bind("Coop", "LocalCoopDiag", false,
                "Diagnostic (T-038b): logs the verified frames and the RPCs read (T17, DeterministicFrame.GetRawRpc) and the decoded " +
                "inputs that carry an RPC (T18, DeterministicTickInputDecoder.Decode). false by default: hooks not installed.");
            LocalCoopAllowLan = cfg.Bind("Coop", "LocalCoopAllowLan", false,
                "D-009 phase 1 (LAN): false (default): loopback only. true: the relay may listen on a private address (or 0.0.0.0) " +
                "and only accepts loopback or RFC 1918 peers (10/8, 172.16/12, 192.168/16); any other peer is refused and logged. " +
                "The client then only accepts a loopback or RFC 1918 host. A Windows firewall rule may be needed: this is up to the user.");
            LocalCoopDistinctCharacterId = cfg.Bind("Coop", "LocalCoopDistinctCharacterId", false,
                "T-039, no longer needed since T-040: from instance 2 on, derived REMOTE identifier of the character (workaround when both " +
                "instances play two copies of the SAME character). false (default): identifier used as is; each instance plays its own " +
                "character (instance 2: clone created once by the pilot command clone-character, new GUID). Two copies of the same " +
                "character with false make ConvertRemoteToLocal fail (T-039 attempt 3).");
            LocalCoopBindAddress = cfg.Bind("Coop", "LocalCoopBindAddress", "127.0.0.1",
                "Relay (host): IPv4 listening address. 127.0.0.1 by default. A private RFC 1918 address or 0.0.0.0 only if LocalCoopAllowLan=true; never a public address.");
            LocalCoopHostAddress = cfg.Bind("Coop", "LocalCoopHostAddress", "127.0.0.1",
                "Client: IPv4 address of the relay (host instance). 127.0.0.1 by default. A private RFC 1918 address only if LocalCoopAllowLan=true.");
            LocalCoopFriendlyFire = cfg.Bind("Coop", "LocalCoopFriendlyFire", true,
                "T-050: true (default): the game's friendly fire is unchanged. false: an ally's hits no longer hurt the players. " +
                "Must be IDENTICAL in all instances (deterministic simulation), otherwise the worlds diverge.");
            CoopSpawn.Bind(cfg);
            CoopSaves.Bind(cfg);
        }

        internal static ConfigEntry<bool> LocalCoopFriendlyFire;
        internal static ConfigEntry<bool> LocalCoopDistinctCharacterId;
        internal static ConfigEntry<bool> LocalCoopAllowLan;
        internal static ConfigEntry<string> LocalCoopBindAddress;
        internal static ConfigEntry<string> LocalCoopHostAddress;
        private static IPAddress s_bind, s_host;
        internal static bool AllowLan => LocalCoopAllowLan != null && LocalCoopAllowLan.Value;

        internal static ConfigEntry<bool> LocalCoopDiag;

        internal static ConfigEntry<bool> LocalCoopRelayInputDelta;

        internal static ConfigEntry<string> LocalCoopRelaySaveDir;

        /// <summary>Folder where the relay writes the save packets, or null (empty or refused).</summary>
        internal static string RelaySaveDir(out string note)
        {
            note = null;
            string d = LocalCoopRelaySaveDir?.Value?.Trim();
            if (string.IsNullOrEmpty(d)) { note = "empty: packets only logged"; return null; }
            try
            {
                if (!Path.IsPathRooted(d)) { note = "refused (relative path)"; return null; }
                string full = Path.GetFullPath(d).TrimEnd('\\') + "\\";
                string game = Path.GetFullPath(BepInEx.Paths.GameRootPath).TrimEnd('\\') + "\\";
                if (full.StartsWith(game, StringComparison.OrdinalIgnoreCase)) { note = "refused (inside the game folder)"; return null; }
                if (full.IndexOf("\\Moon Studios\\", StringComparison.OrdinalIgnoreCase) >= 0) { note = "refused (under LocalLow\\Moon Studios)"; return null; }
                Directory.CreateDirectory(full);
                note = full;
                return full;
            }
            catch (Exception e) { note = $"refused ({e.GetType().Name})"; return null; }
        }

        internal static void Init(Harmony harmony)
        {
            Configured = false;
            if (!Instance.Active) { NotConfiguredReason = "no --nrftw-instance argument"; return; }
            if (LocalCoop == null || !LocalCoop.Value) { NotConfiguredReason = "LocalCoop=false"; HookUtil.Log.LogInfo(L + "inactive: LocalCoop=false"); return; }
            // D-008: Mode = Off means "the plugin changes nothing in the game": no co-op hook.
            if (Plugin.Instance == null || Plugin.Instance.Mode == PluginMode.Off)
            {
                NotConfiguredReason = "Mode=Off (D-008: co-op needs a Mode other than Off)";
                HookUtil.Log.LogWarning(L + "inactive: " + NotConfiguredReason);
                return;
            }
            bool? csv = OfflineGate.ReadCsvBool("ForceOfflineMode", OfflineGate.SafeDataPath(), OfflineGate.SafePersistentPath());
            if (csv != true)
            {
                NotConfiguredReason = "ForceOfflineMode is not true in config_overrides.csv";
                HookUtil.Log.LogWarning(L + "inactive: " + NotConfiguredReason + " (local co-op only works offline)");
                return;
            }
            int port = Port;
            if (port < 1024 || port > 65535)
            {
                NotConfiguredReason = $"invalid LocalCoopPort ({port})";
                HookUtil.Log.LogError(L + "inactive: " + NotConfiguredReason);
                return;
            }
            s_host = CoopNet.ParseHost(LocalCoopHostAddress?.Value, AllowLan, out string hostWhy);
            if (s_host == null)
            {
                NotConfiguredReason = "LocalCoopHostAddress: " + hostWhy;
                HookUtil.Log.LogError(L + "inactive: " + NotConfiguredReason);
                return;
            }
            s_bind = null;
            if (LocalCoopHost.Value)
            {
                s_bind = CoopNet.ParseBind(LocalCoopBindAddress?.Value, AllowLan, out string bindWhy);
                if (s_bind == null)
                {
                    NotConfiguredReason = "LocalCoopBindAddress: " + bindWhy;
                    HookUtil.Log.LogError(L + "inactive: " + NotConfiguredReason);
                    return;
                }
            }
            Configured = true;
            if (LocalCoopFriendlyFire.Value) HookUtil.Log.LogInfo(L + "friendly fire: the game's setting (LocalCoopFriendlyFire=true)");
            else FriendlyFire.Apply(harmony);
            CoopHouse.Apply(harmony);
            NotConfiguredReason = null;
            HookUtil.Log.LogInfo(L + $"configured: instance {Instance.Number}, host={LocalCoopHost.Value}" +
                                 (s_bind != null ? $", relay listening on {s_bind}:{port}" : "") + $", channel to {s_host}:{port} (TCP), " +
                                 $"LAN={(AllowLan ? "allowed (loopback + RFC 1918)" : "no (loopback only)")}, " +
                                 $"fake SimulationStart={LocalCoopFakeStart.Value}. Offline check in the game each time the channel is opened.");

            // ---- absolute safeguard: no Photon connection, whatever the address ----
            HookUtil.TryPatch(harmony, "K1 RealtimeClient.ConnectUsingSettings",
                () => AccessTools.Method(typeof(RealtimeClient), nameof(RealtimeClient.ConnectUsingSettings), new[] { typeof(AppSettings) }),
                typeof(Coop), prefix: nameof(ConnectUsingSettings_Prefix));
            HookUtil.TryPatch(harmony, "K2 RealtimeClient.CallConnect",
                () => AccessTools.Method(typeof(RealtimeClient), "CallConnect"),
                typeof(Coop), prefix: nameof(CallConnect_Prefix));
            HookUtil.TryPatch(harmony, "K3 RealtimeClient.ReconnectToMaster",
                () => AccessTools.Method(typeof(RealtimeClient), nameof(RealtimeClient.ReconnectToMaster)),
                typeof(Coop), prefix: nameof(ReconnectToMaster_Prefix));
            HookUtil.TryPatch(harmony, "K4 RealtimeClient.ReconnectAndRejoin",
                () => AccessTools.Method(typeof(RealtimeClient), nameof(RealtimeClient.ReconnectAndRejoin)),
                typeof(Coop), prefix: nameof(ReconnectAndRejoin_Prefix));
            HookUtil.TryPatch(harmony, "K5 PhotonPeer.Connect(addr, proxy, appId, token, init)",
                () => AccessTools.Method(typeof(PhotonPeer), nameof(PhotonPeer.Connect),
                    new[] { typeof(string), typeof(string), typeof(string), typeof(Il2CppSystem.Object), typeof(Il2CppSystem.Object) }),
                typeof(Coop), prefix: nameof(PeerConnect_Prefix));
            HookUtil.TryPatch(harmony, "K6 PhotonPeer.Connect(addr, appId, token, init, proxy)",
                () => AccessTools.Method(typeof(PhotonPeer), nameof(PhotonPeer.Connect),
                    new[] { typeof(string), typeof(string), typeof(Il2CppSystem.Object), typeof(Il2CppSystem.Object), typeof(string) }),
                typeof(Coop), prefix: nameof(PeerConnect_Prefix));

            // ---- SessionHandlerOnline transport ----
            HookUtil.TryPatch(harmony, "T1 SessionHandlerOnline.SetupConnectionUpdate",
                () => AccessTools.Method(typeof(SessionHandlerOnline), nameof(SessionHandlerOnline.SetupConnectionUpdate)),
                typeof(Coop), prefix: nameof(SetupConnectionUpdate_Prefix));
            HookUtil.TryPatch(harmony, "T2 SessionHandlerOnline.get_State",
                () => AccessTools.PropertyGetter(typeof(SessionHandlerOnline), nameof(SessionHandlerOnline.State)),
                typeof(Coop), prefix: nameof(GetState_Prefix));
            HookUtil.TryPatch(harmony, "T3 SessionHandlerOnline.get_IsConnected",
                () => AccessTools.PropertyGetter(typeof(SessionHandlerOnline), nameof(SessionHandlerOnline.IsConnected)),
                typeof(Coop), prefix: nameof(GetIsConnected_Prefix));
            HookUtil.TryPatch(harmony, "T4 SessionHandlerOnline.get_ActorNumber",
                () => AccessTools.PropertyGetter(typeof(SessionHandlerOnline), nameof(SessionHandlerOnline.ActorNumber)),
                typeof(Coop), prefix: nameof(GetActorNumber_Prefix));
            HookUtil.TryPatch(harmony, "T5 SessionHandlerOnline.get_RoundTripTime",
                () => AccessTools.PropertyGetter(typeof(SessionHandlerOnline), nameof(SessionHandlerOnline.RoundTripTime)),
                typeof(Coop), prefix: nameof(GetRoundTripTime_Prefix));
            HookUtil.TryPatch(harmony, "T6 SessionHandlerOnline.RaiseEvent",
                () => AccessTools.Method(typeof(SessionHandlerOnline), nameof(SessionHandlerOnline.RaiseEvent)),
                typeof(Coop), prefix: nameof(RaiseEvent_Prefix));
            HookUtil.TryPatch(harmony, "T7 SessionHandlerOnline.SendMessageToServer",
                () => AccessTools.Method(typeof(SessionHandlerOnline), "SendMessageToServer"),
                typeof(Coop), prefix: nameof(SendMessageToServer_Prefix));
            HookUtil.TryPatch(harmony, "T8 SessionHandlerOnline.SendMessageToServerUnreliable",
                () => AccessTools.Method(typeof(SessionHandlerOnline), "SendMessageToServerUnreliable"),
                typeof(Coop), prefix: nameof(SendMessageToServerUnreliable_Prefix));
            HookUtil.TryPatch(harmony, "T9 PhotonPeer.DispatchIncomingCommands (receiving, Quantum thread)",
                () => AccessTools.Method(typeof(PhotonPeer), nameof(PhotonPeer.DispatchIncomingCommands)),
                typeof(Coop), prefix: nameof(DispatchIncomingCommands_Prefix));
            HookUtil.TryPatch(harmony, "T10 SessionHandlerOnline.OnDestroy",
                () => AccessTools.Method(typeof(SessionHandlerOnline), nameof(SessionHandlerOnline.OnDestroy)),
                typeof(Coop), postfix: nameof(OnDestroy_Postfix));
            HookUtil.TryPatch(harmony, "T19 SessionHandlerOnline.OnDestroyAsync (departure: RemovePlayer)",
                () => AccessTools.Method(typeof(SessionHandlerOnline), nameof(SessionHandlerOnline.OnDestroyAsync)),
                typeof(Coop), prefix: nameof(OnDestroyAsync_Prefix));

            // ---- log (evidence) and main-thread pump ----
            HookUtil.TryPatch(harmony, "T11 DeterministicSession.OnProtocolSimulationStart (journal)",
                () => AccessTools.Method(typeof(DeterministicSession), "OnProtocolSimulationStart"),
                typeof(Coop), postfix: nameof(OnProtocolSimulationStart_Postfix));
            HookUtil.TryPatch(harmony, "T12 UpdateClientFlow.Tick (co-op pump)",
                () => AccessTools.Method(typeof(UpdateClientFlow), nameof(UpdateClientFlow.Tick)),
                typeof(Coop), postfix: nameof(Pump_Postfix));
            HookUtil.TryPatch(harmony, "T13 SessionHandlerAPI.StartSession (co-op session armed)",
                () => AccessTools.Method(typeof(SessionHandlerAPI), nameof(SessionHandlerAPI.StartSession), new[] { typeof(SessionDefinition) }),
                typeof(Coop), prefix: nameof(StartSession_Prefix));
            HookUtil.TryPatch(harmony, "T14 DeterministicSession.OnPlayerAdded (journal)",
                () => AccessTools.Method(typeof(DeterministicSession), "OnPlayerAdded"),
                typeof(Coop), postfix: nameof(OnPlayerAdded_Postfix));
            HookUtil.TryPatch(harmony, "T15 DeterministicSession.OnPlayerRemoved (journal)",
                () => AccessTools.Method(typeof(DeterministicSession), "OnPlayerRemoved"),
                typeof(Coop), postfix: nameof(OnPlayerRemoved_Postfix));
            HookUtil.TryPatch(harmony, "T16 DeterministicSession.OnProtocolChecksumError (journal)",
                () => AccessTools.Method(typeof(DeterministicSession), "OnProtocolChecksumError"),
                typeof(Coop), postfix: nameof(OnProtocolChecksumError_Postfix));
            if (LocalCoopDiag != null && LocalCoopDiag.Value)
            {
                HookUtil.TryPatch(harmony, "T17 DeterministicFrame.GetRawRpc (joining diagnostic)",
                    () => AccessTools.Method(typeof(DeterministicFrame), nameof(DeterministicFrame.GetRawRpc)),
                    typeof(Coop), postfix: nameof(GetRawRpc_Postfix));
                HookUtil.TryPatch(harmony, "T18 DeterministicTickInputDecoder.Decode (decoded RPC diagnostic)",
                    () => AccessTools.Method(typeof(DeterministicTickInputDecoder), nameof(DeterministicTickInputDecoder.Decode)),
                    typeof(Coop), postfix: nameof(Decode_Postfix));
            }
            else HookUtil.Log.LogInfo(L + "diagnostic T17/T18 not installed (LocalCoopDiag=false)");

            // ---- T-039b: departure confirmed by the game (Session.Tick: SendRemovePlayer -> WaitingForPlayerRemoval -> Complete) ----
            HookUtil.TryPatch(harmony, "T20 QuantumGame.OnLocalPlayerRemoveConfirmed (departure confirmed)",
                () => AccessTools.Method(typeof(Quantum.QuantumGame), nameof(Quantum.QuantumGame.OnLocalPlayerRemoveConfirmed)),
                typeof(Coop), postfix: nameof(OnLocalPlayerRemoveConfirmed_Postfix));
            HookUtil.TryPatch(harmony, "T21 QuantumGame.OnLocalPlayerRemoveFailed (departure refused)",
                () => AccessTools.Method(typeof(Quantum.QuantumGame), nameof(Quantum.QuantumGame.OnLocalPlayerRemoveFailed)),
                typeof(Coop), postfix: nameof(OnLocalPlayerRemoveFailed_Postfix));
            HookUtil.TryPatch(harmony, "T22 Session.DestroyAsync (journal)",
                () => AccessTools.Method(typeof(Session), nameof(Session.DestroyAsync)),
                typeof(Coop), prefix: nameof(SessionDestroyAsync_Prefix));
            HookUtil.TryPatch(harmony, "T23 ClientFlowAPI.QuitGame (stops the relay and the channel; in game: after the last save)",
                () => AccessTools.Method(typeof(ClientFlowAPI), nameof(ClientFlowAPI.QuitGame)),
                typeof(Coop), prefix: nameof(QuitGame_Prefix), postfix: nameof(QuitGame_Postfix));
            CoopSpawn.Init(harmony);
            CoopSaves.Init(harmony);
        }

        /// <summary>T-039b: before Application.Quit (ClientFlowAPI.QuitGame 0x890CA70: DisposeAll… if in game, then Application.Quit),
        /// stops the relay (Q thread attached to IL2CPP, waited for at most 3 s) and closes the channel.
        /// T-043: when quitting from inside the game, QuitGame first calls Session.SyncDestroyAndAwait (0x871D790) -> UploadFinalClientState
        /// (0x871D8A0), which blocks the main thread until the relay has validated one last save cycle
        /// (WaitForDisconnectSave reset to 0 by the Quantum thread on BackendSaveResult), or for 60 s. The relay and the channel therefore
        /// stay open during QuitGame, and the postfix stops them. Neither of them depends on the main thread.</summary>
        private static void QuitGame_Prefix()
        {
            try
            {
                s_quitting = true;
                if (DeferQuitStop()) return;
                StopRelayAndLink();
            }
            catch (Exception e) { try { HookUtil.Log.LogError(L + $"QuitGame: {e.GetType().Name}: {e.Message}"); } catch { } }
        }

        private static void QuitGame_Postfix()
        {
            if (!s_quitDeferred) return; // not in game: the prefix did everything
            s_quitReturned = true;       // from here on, the watchdog no longer reads IL2CPP memory
            s_quitDeferred = false;
            try
            {
                HookUtil.Log.LogInfo(L + $"QuitGame in game: session destroyed by the game in {Now - s_quitSince:0.0} s");
                CoopSaves.AfterInGameQuit();
            }
            catch (Exception e) { try { HookUtil.Log.LogError(L + $"QuitGame (end): {e.GetType().Name}: {e.Message}"); } catch { } }
            StopRelayAndLink();
        }

        private static volatile bool s_quitDeferred, s_quitReturned;
        private static double s_quitSince;
        private static bool s_quitGuardStarted;
        private const double QuitNoReplySeconds = 3;   // no answer possible (channel closed, or player already removed)
        private const double QuitSaveSeconds = 20;     // answer possible but missing (a normal cycle takes about 1 s)
        private const double QuitKillSeconds = 90;     // beyond the game's own timeouts (60 s) and SaveDataHandler.Dispose (8 s + 10 s)

        /// <summary>True if QuitGame is going to destroy the co-op session itself (same test as the game: LoadingToGame or InGame).</summary>
        private static bool DeferQuitStop()
        {
            if (!Configured || s_handler == null || s_session == null) return false;
            ClientFlowStage stage;
            try
            {
                var st = ViewFrame.Active?.ClientFlow.Item1;
                if (st == null) return false;
                stage = st.Stage;
            }
            catch { return false; }
            if (stage != ClientFlowStage.InGame && stage != ClientFlowStage.LoadingToGame) return false;

            var link = s_link;
            string state = SessionDestructionState(); // also initializes the offsets
            s_quitSince = Now;
            StartQuitGuard(s_session.Pointer);
            s_quitDeferred = true;
            HookUtil.Log.LogInfo(L + $"QuitGame in game (stage={stage}): relay={(s_relay != null ? "kept" : "none")} channel={(link != null && !link.Closed ? "kept" : "already closed")} " +
                                 $"until the last save (at most {QuitSaveSeconds:0} s); {state}");
            return true;
        }

        /// <summary>
        /// Upper time limit for quitting from inside the game, on a background thread (the main thread is blocked in QuitGame).
        /// 1) Last save unanswered: resets Session.WaitForDisconnectSave to 0, the byte the game polls every ms
        ///    (UploadFinalClientState, ISIL l. 358-388); the game then carries on quitting without that cycle.
        /// 2) Last resort: the game then waits for the Quantum thread with no timeout (Thread.Join(-1), Monitor.Wait); if the process is
        ///    still alive after QuitKillSeconds, it terminates itself.
        /// </summary>
        private static void StartQuitGuard(IntPtr session)
        {
            if (s_quitGuardStarted) return;
            s_quitGuardStarted = true;
            int offWait = s_offWaitSave;
            double t0 = Now;
            new Thread(() =>
            {
                try
                {
                    bool released = false;
                    while (Now - t0 < QuitKillSeconds)
                    {
                        Thread.Sleep(100);
                        if (released || s_quitReturned || offWait <= 0) continue;
                        double t = Now - t0;
                        var l = s_link;
                        string why = t >= QuitSaveSeconds ? $"no answer within {QuitSaveSeconds:0} s"
                            : t < QuitNoReplySeconds ? null
                            : l == null || l.Closed ? "channel closed, no answer possible"
                            : s_leaveSent ? "local player already removed from the game" : null;
                        if (why == null || !ClearWaitSave(session, offWait)) continue;
                        released = true;
                        HookUtil.Log.LogWarning(L + $"QuitGame in game: last save abandoned after {t:0.0} s ({why}); the previous cycle stays the last one written");
                    }
                    HookUtil.Log.LogError(L + $"QuitGame in game: process still alive after {QuitKillSeconds:0} s: this process is forced to stop");
                    Thread.Sleep(2500); // gives BepInEx time to write its log to disk
                    System.Diagnostics.Process.GetCurrentProcess().Kill();
                }
                catch (Exception e) { try { HookUtil.Log.LogError(L + $"closing safeguard: {e.GetType().Name}: {e.Message}"); } catch { } }
            }) { IsBackground = true, Name = "NrftwLocal coop closing" }.Start();
        }

        /// <summary>Resets the wait for the disconnection save to 0; false if the game was not waiting.</summary>
        private static unsafe bool ClearWaitSave(IntPtr session, int off)
        {
            byte* p = (byte*)session + off;
            if (Volatile.Read(ref *p) == 0) return false;
            Volatile.Write(ref *p, (byte)0);
            return true;
        }

        private static void StopRelayAndLink()
        {
            try
            {
                var r = s_relay;
                s_relay = null;
                if (r != null)
                {
                    bool ok = r.StopAndWait("game closing (ClientFlowAPI.QuitGame)", 3000);
                    HookUtil.Log.LogInfo(L + $"QuitGame: relay stopped, Q thread {(ok ? "finished (detached from IL2CPP)" : "still active after 3 s")}");
                }
                CloseLink("game closing (ClientFlowAPI.QuitGame)");
            }
            catch (Exception e) { try { HookUtil.Log.LogError(L + $"QuitGame: {e.GetType().Name}: {e.Message}"); } catch { } }
        }

        // T18 (T-038b diagnostic): DeterministicTickInputDecoder.Decode (0x70E8770), Quantum thread. Logs the decoded inputs
        // that carry an RPC (tick, player, flags, length) and the shape of the first calls.
        private static long s_decodeCalls, s_decodeRpc;
        private static void Decode_Postfix(Il2CppSystem.Collections.Generic.List<DeterministicTickInput> result)
        {
            try
            {
                if (!Configured || result == null) return;
                long n = ++s_decodeCalls;
                int c = result.Count;
                if (n <= 3) HookUtil.Log.LogInfo(L + $"client: Decode call no. {n}: {c} input(s) in the list");
                for (int i = 0; i < c; i++)
                {
                    var e = result[i];
                    if (e == null || e.Rpc == null || e.Rpc.Length == 0) continue;
                    if (++s_decodeRpc <= 8)
                        HookUtil.Log.LogInfo(L + $"client: Decode call no. {n}: input {i}/{c} tick={e.Tick} player={e.PlayerIndex} flags={(int)e.Flags} RPC={e.Rpc.Length} bytes");
                }
            }
            catch { }
        }

        // T17 (T-038 diagnostic): DeterministicFrame.GetRawRpc (0x70D4840), called by Quantum.Frame.UpdatePlayerData for every player
        // of every verified frame. Shows whether verified frames arrive and whether they contain the join RPC.
        private static long s_rpcCalls, s_rpcVerified, s_rpcNonNull;
        private static void GetRawRpc_Postfix(DeterministicFrame __instance, Il2CppStructArray<byte> __result)
        {
            try
            {
                if (!Configured || __instance == null) return;
                long n = ++s_rpcCalls;
                bool v = __instance.Verified;
                if (v) s_rpcVerified++;
                if (n == 1 || (v && s_rpcVerified == 1) || (n % 20000) == 0)
                    HookUtil.Log.LogInfo(L + $"client: GetRawRpc call no. {n} frame={__instance.Number} verified={v} (verified={s_rpcVerified}, non-empty RPCs={s_rpcNonNull})");
                if (__result != null && __result.Length > 0 && ++s_rpcNonNull <= 8)
                {
                    string fl = "?";
                    try
                    {
                        var inp = __instance.Input;
                        var sb = new System.Text.StringBuilder();
                        for (int p = 0; p < inp.Flags.Length; p++)
                            sb.Append(p).Append(':').Append((int)inp.Flags[p]).Append('/').Append(inp.Rpcs[p] == null ? 0 : inp.Rpcs[p].Length).Append(' ');
                        fl = sb.ToString();
                    }
                    catch (Exception e) { fl = e.GetType().Name; }
                    HookUtil.Log.LogInfo(L + $"client: non-empty RPC frame={__instance.Number} verified={v} length={__result.Length}; player:flags/rpc = {fl}");
                }
            }
            catch { }
        }

        private static void OnPlayerAdded_Postfix(int playerSlot, int actorNumber)
        {
            try
            {
                if (!Configured) return;
                bool local = s_link != null && actorNumber == s_link.Actor;
                if (local) s_localSlot = playerSlot;
                HookUtil.Log.LogInfo(L + $"client: DeterministicSession.OnPlayerAdded slot={playerSlot} actor={actorNumber} ({(local ? "LOCAL player" : "remote player")})");
            }
            catch { }
        }

        private static void OnPlayerRemoved_Postfix()
        {
            try { if (Configured) HookUtil.Log.LogWarning(L + "client: DeterministicSession.OnPlayerRemoved"); } catch { }
        }

        private static int s_checksumErrors;
        private static void OnProtocolChecksumError_Postfix()
        {
            try { if (Configured) HookUtil.Log.LogError(L + $"client: TickChecksumError received (n={Interlocked.Increment(ref s_checksumErrors)})"); } catch { }
        }

        // =====================================================================================================
        // Really offline (main thread only)
        // =====================================================================================================

        internal static bool RuntimeOffline(out string why)
        {
            try
            {
                var vf = ViewFrame.Active;
                if (vf == null) { why = "no ViewFrame"; return false; }
                if (vf.MoonBackendNew != null) { why = "official backend active (ViewFrame.MoonBackendNew not null)"; return false; }
                var co = vf.ConfigurationOverrides;
                if (co == null) { why = "ConfigurationOverrides null"; return false; }
                if (!co.ForceOfflineMode) { why = "ForceOfflineMode=false (game)"; return false; }
                why = "ForceOfflineMode=true (game), MoonBackendNew null";
                return true;
            }
            catch (Exception e) { why = $"read error ({e.GetType().Name})"; return false; }
        }

        /// <summary>Co-op usable right now (main thread).</summary>
        internal static bool Active(out string why)
        {
            if (!Configured) { why = "not configured: " + NotConfiguredReason; return false; }
            return RuntimeOffline(out why);
        }

        // =====================================================================================================
        // Safeguard: refuses every Photon connection
        // =====================================================================================================

        private static int s_refusals;

        private static void Refuse(string what, string address)
        {
            int n = Interlocked.Increment(ref s_refusals);
            if (n <= 20 || n % 50 == 0)
                HookUtil.Log.LogWarning($"[NrftwLocal] coop REFUSED connection {MaskAddress(address)} ({what}, n={n})");
        }

        /// <summary>127.x stays readable; any other address is masked (first label or first byte only).</summary>
        internal static string MaskAddress(string address)
        {
            if (string.IsNullOrEmpty(address)) return "<empty>";
            string a = address.Trim();
            if (a.StartsWith("127.", StringComparison.Ordinal) || a.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)) return a;
            int sep = a.IndexOfAny(new[] { '.', ':' });
            string first = sep > 0 ? a.Substring(0, sep) : a;
            if (first.Length > 12) first = first.Substring(0, 12);
            return first + ".<masked>";
        }

        private static bool ConnectUsingSettings_Prefix(AppSettings appSettings, ref bool __result)
        {
            try
            {
                string addr = null;
                try { addr = appSettings?.Server; if (string.IsNullOrEmpty(addr)) addr = "default name server (Photon Cloud)"; } catch { addr = "?"; }
                Refuse("RealtimeClient.ConnectUsingSettings", addr);
            }
            catch { }
            __result = false;
            return false;
        }

        private static bool CallConnect_Prefix(RealtimeClient __instance, ServerConnection serverType, ref bool __result)
        {
            try
            {
                string addr = "?";
                try { addr = __instance?.CurrentServerAddress ?? "?"; } catch { }
                Refuse($"RealtimeClient.CallConnect({serverType})", addr);
            }
            catch { }
            __result = false;
            return false;
        }

        private static bool ReconnectToMaster_Prefix(ref bool __result)
        {
            try { Refuse("RealtimeClient.ReconnectToMaster", "master"); } catch { }
            __result = false;
            return false;
        }

        private static bool ReconnectAndRejoin_Prefix(ref bool __result)
        {
            try { Refuse("RealtimeClient.ReconnectAndRejoin", "game server"); } catch { }
            __result = false;
            return false;
        }

        private static bool PeerConnect_Prefix(string serverAddress, ref bool __result)
        {
            try { Refuse("PhotonPeer.Connect", serverAddress); } catch { }
            __result = false;
            return false;
        }

        // =====================================================================================================
        // Transport: SetupConnectionUpdate and accessors
        // =====================================================================================================

        private static bool IsOurs(SessionHandlerOnline h)
        {
            IntPtr p = s_handlerPtr;
            return p != IntPtr.Zero && h != null && h.Pointer == p;
        }

        /// <summary>
        /// Replaces SetupConnectionUpdate (main thread, called by Session.Tick until the room is joined).
        /// Never lets the original run: no Photon connection. Opens the 127.0.0.1 channel, waits for HELLO
        /// (actor number), then writes Joined (9) into RealtimeClient.state, which Session.Tick reads inline.
        /// </summary>
        private static bool SetupConnectionUpdate_Prefix(SessionHandlerOnline __instance)
        {
            try
            {
                if (!Active(out string why))
                {
                    HookUtil.Log.LogError(L + $"SetupConnectionUpdate: channel refused ({why}); no Photon connection (original not run)");
                    return false;
                }

                if (!IsOurs(__instance))
                {
                    CloseLink("new session");
                    s_handler = __instance;
                    s_handlerPtr = __instance.Pointer;
                    try { s_peerPtr = __instance.Client?.RealtimePeer?.Pointer ?? IntPtr.Zero; } catch { s_peerPtr = IntPtr.Zero; }
                    s_nextConnectTry = 0;
                    s_leaving = false;
                    s_leaveSent = false;
                    s_leaveSince = 0;
                    s_leaveSentAt = 0;
                    s_removeConfirmedAt = 0;
                    s_nextLeaveDiag = 0;
                    s_seenInGame = false;
                    s_localSlot = 0;
                    HookUtil.Log.LogInfo(L + $"SessionHandlerOnline taken over (Photon peer {(s_peerPtr != IntPtr.Zero ? "found" : "NOT FOUND")})");
                }

                // Departure already announced (RemovePlayer sent, channel closed): no reconnection for this handler.
                if (s_leaveSent) return false;

                var link = s_link;
                if (link == null || link.Closed)
                {
                    if (Now < s_nextConnectTry) return false;
                    s_nextConnectTry = Now + 1.0;
                    link = CoopLink.TryConnect(s_host, Port, AllowLan, out string err);
                    if (link == null)
                    {
                        HookUtil.Log.LogWarning(L + $"channel: cannot connect to {MaskAddress(s_host?.ToString())}:{Port} ({err}); trying again in 1 s");
                        return false;
                    }
                    s_link = link;
                    HookUtil.Log.LogInfo(L + $"channel opened to {link.Remote} (local {link.Local})");
                    link.WaitHello(1500);
                }

                if (link.Actor > 0 && !link.JoinedWritten)
                {
                    WriteJoined(__instance, link.Actor);
                    link.JoinedWritten = true;
                }
            }
            catch (Exception e)
            {
                try { HookUtil.Log.LogError(L + $"SetupConnectionUpdate error: {e.GetType().Name}: {e.Message}"); } catch { }
            }
            return false;
        }

        private static unsafe void WriteJoined(SessionHandlerOnline h, int actor)
        {
            var client = h.Client;
            if (client == null) { HookUtil.Log.LogError(L + "RealtimeClient null: Joined state not written"); return; }
            if (s_stateOffset < 0)
            {
                s_stateOffset = HookUtil.FieldOffset(Il2CppClassPointerStore<RealtimeClient>.NativeClassPtr, "state");
                s_actorOffset = HookUtil.FieldOffset(Il2CppClassPointerStore<Player>.NativeClassPtr, "actorNumber");
                HookUtil.Log.LogInfo(L + $"offsets: RealtimeClient.state=0x{s_stateOffset:X} (dump.cs 0x7C), Player.actorNumber=0x{s_actorOffset:X} (dump.cs 0x18)");
            }
            if (s_stateOffset <= 0) { HookUtil.Log.LogError(L + "offset RealtimeClient.state not found"); return; }
            int before = *(int*)((byte*)client.Pointer + s_stateOffset);
            *(int*)((byte*)client.Pointer + s_stateOffset) = ClientStateJoined;
            string actorNote = "LocalPlayer null";
            try
            {
                var lp = client.LocalPlayer;
                if (lp != null && s_actorOffset > 0)
                {
                    *(int*)((byte*)lp.Pointer + s_actorOffset) = actor;
                    actorNote = $"LocalPlayer.actorNumber={actor}";
                }
            }
            catch (Exception e) { actorNote = $"unreadable LocalPlayer ({e.GetType().Name})"; }
            HookUtil.Log.LogInfo(L + $"local room joined: actor {actor}, RealtimeClient.state {before} -> {ClientStateJoined} (Joined), {actorNote}");
        }

        private static bool GetState_Prefix(SessionHandlerOnline __instance, ref ClientState __result)
        {
            try
            {
                if (!IsOurs(__instance)) return true;
                var link = s_link;
                // After an announced departure (s_leaveSent) the state stays Joined: otherwise the session would try to reconnect (second StartRequest).
                __result = link != null && link.JoinedWritten && (!link.Closed || s_leaveSent) ? (ClientState)ClientStateJoined : ClientState.PeerCreated;
                return false;
            }
            catch { return true; }
        }

        private static bool GetIsConnected_Prefix(SessionHandlerOnline __instance, ref bool __result)
        {
            try
            {
                if (!IsOurs(__instance)) return true;
                var link = s_link;
                __result = link != null && link.JoinedWritten && (!link.Closed || s_leaveSent);
                return false;
            }
            catch { return true; }
        }

        private static bool GetActorNumber_Prefix(SessionHandlerOnline __instance, ref int __result)
        {
            try
            {
                if (!IsOurs(__instance)) return true;
                __result = s_link?.Actor ?? 0;
                return false;
            }
            catch { return true; }
        }

        private static bool GetRoundTripTime_Prefix(SessionHandlerOnline __instance, ref int __result)
        {
            try
            {
                if (!IsOurs(__instance)) return true;
                __result = s_link?.RttMs ?? 0;
                return false;
            }
            catch { return true; }
        }

        // =====================================================================================================
        // Sending (Quantum thread most of the time)
        // =====================================================================================================

        private static int s_dropped;

        private static unsafe byte[] Copy(Il2CppStructArray<byte> message, int len)
        {
            if (message == null || len <= 0) return Array.Empty<byte>();
            int max = message.Length;
            if (len > max) len = max;
            var b = new byte[len];
            // Data of an x64 IL2CPP array: 0x20-byte header (klass, monitor, bounds, max_length).
            byte* src = (byte*)message.Pointer + 0x20;
            fixed (byte* dst = b) Buffer.MemoryCopy(src, dst, len, len);
            return b;
        }

        private static void SendOrDrop(string from, byte code, Il2CppStructArray<byte> message, int len, bool reliable, int[] targets)
        {
            var link = s_link;
            if (link == null || link.Closed)
            {
                int n = Interlocked.Increment(ref s_dropped);
                if (n <= 10 || n % 100 == 0)
                    HookUtil.Log.LogWarning(L + $"{from} code={code} len={len} ignored: channel closed (n={n}); never sent to Photon");
                return;
            }
            link.SendEvent(code, Copy(message, len), reliable, targets);
        }

        private static bool RaiseEvent_Prefix(SessionHandlerOnline __instance, byte eventCode, Il2CppStructArray<byte> message, int messageLength,
            bool reliable, Il2CppStructArray<int> toPlayers)
        {
            if (!IsOurs(__instance)) return !Configured; // co-op configured: never the original (no Photon)
            try
            {
                int[] t = null;
                if (toPlayers != null) { t = new int[toPlayers.Length]; for (int i = 0; i < t.Length; i++) t[i] = toPlayers[i]; }
                SendOrDrop("RaiseEvent", eventCode, message, messageLength, reliable, t);
            }
            catch (Exception e) { try { HookUtil.Log.LogError(L + $"RaiseEvent error: {e.GetType().Name}: {e.Message}"); } catch { } }
            return false;
        }

        private static readonly int[] s_server = { 0 };

        private static bool SendMessageToServer_Prefix(SessionHandlerOnline __instance, byte eventCode, Il2CppStructArray<byte> message, int messageLength)
        {
            if (!IsOurs(__instance)) return !Configured;
            try { SendOrDrop("SendMessageToServer", eventCode, message, messageLength, true, s_server); }
            catch (Exception e) { try { HookUtil.Log.LogError(L + $"SendMessageToServer error: {e.GetType().Name}: {e.Message}"); } catch { } }
            return false;
        }

        private static bool SendMessageToServerUnreliable_Prefix(SessionHandlerOnline __instance, byte eventCode, Il2CppStructArray<byte> message, int messageLength)
        {
            if (!IsOurs(__instance)) return !Configured;
            try { SendOrDrop("SendMessageToServerUnreliable", eventCode, message, messageLength, false, s_server); }
            catch (Exception e) { try { HookUtil.Log.LogError(L + $"SendMessageToServerUnreliable error: {e.GetType().Name}: {e.Message}"); } catch { } }
            return false;
        }

        // =====================================================================================================
        // Receiving: replayed through the real OnEvent, on the thread that calls DispatchIncomingCommands (Quantum)
        // =====================================================================================================

        private static int s_delivered, s_deliverErrors;

        private static bool DispatchIncomingCommands_Prefix(PhotonPeer __instance, ref bool __result)
        {
            IntPtr peer = s_peerPtr;
            if (peer == IntPtr.Zero || __instance == null || __instance.Pointer != peer) return true;
            __result = false;
            try
            {
                var link = s_link;
                var h = s_handler;
                if (link == null || h == null) return false;
                for (int i = 0; i < 64 && link.Inbound.TryDequeue(out CoopLink.Msg m); i++)
                    Deliver(h, m);
            }
            catch (Exception e) { try { HookUtil.Log.LogError(L + $"receive error: {e.GetType().Name}: {e.Message}"); } catch { } }
            return false;
        }

        /// <summary>
        /// Builds a Photon EventData (Code, Sender, CustomData = unpooled ByteArraySlice, stackIndex = -1)
        /// and calls the original method SessionHandlerOnline.OnEvent (0x872C0E0): codes 100 to 103 go to Quantum
        /// (m_onEventReceived), 7, 8 and 13 to the Moon switch, exactly like a real Photon event.
        /// DisposeEventObject does nothing for an unpooled slice.
        /// </summary>
        private static void Deliver(SessionHandlerOnline h, CoopLink.Msg m)
        {
            try
            {
                var data = new Il2CppStructArray<byte>(m.Data.Length == 0 ? new byte[1] : m.Data);
                var slice = new ByteArraySlice(data, 0, m.Data.Length);
                var ed = new EventData();
                ed.Code = m.Code;
                ed.Sender = m.Sender;
                ed.CustomData = slice;
                // T-038b: the Moon cases 8 (BackendSaveResult) and 13 (SaveCycleFinishResponse) of OnEvent (0x872C0E0, raw asm) read
                // the payload in EventData.Parameters (+0x18).paramDict (+0x10) at key 0 ("xor edx,edx ; call FindEntry"),
                // a ByteArraySlice value, and not in CustomData (key 245): without this, "Received … with invalid data".
                if (m.Code < 100 && ed.Parameters != null) ed.Parameters[(byte)0] = slice;
                h.OnEvent(ed);
                int n = Interlocked.Increment(ref s_delivered);
                if (n <= 20 || n % 500 == 0)
                    HookUtil.Log.LogInfo(L + $"received from the relay and replayed through OnEvent: code={m.Code} len={m.Data.Length} sender={m.Sender} (n={n})");
            }
            catch (Exception e)
            {
                int n = Interlocked.Increment(ref s_deliverErrors);
                if (n <= 10) HookUtil.Log.LogError(L + $"OnEvent code={m.Code} len={m.Data.Length}: exception {e.GetType().Name}: {e.Message}");
            }
        }

        // =====================================================================================================
        // Departure (T-039): RemovePlayer (18), then the channel is closed once the disconnection save is finished
        // =====================================================================================================

        private static volatile bool s_leaving;       // OnDestroyAsync called (the game asked to leave the session)
        private static bool s_leaveSent;              // RemovePlayer sent and channel closed for this handler
        private static double s_leaveSince;
        private static bool s_seenInGame;
        private static volatile int s_localSlot;      // slot of the local player (OnPlayerAdded with our actor number)

        private static void OnDestroyAsync_Prefix(SessionHandlerOnline __instance)
        {
            try
            {
                if (!IsOurs(__instance)) return;
                if (!s_leaving) HookUtil.Log.LogInfo(L + "SessionHandlerOnline.OnDestroyAsync: leaving the session requested (RemovePlayer after the disconnection save)");
                s_leaving = true;
            }
            catch { }
        }

        /// <summary>Main thread (pump): decides on the departure and announces it to the relay.</summary>
        private static void PumpLeave()
        {
            var link = s_link;
            if (link == null || link.Closed || !link.JoinedWritten || s_leaveSent || s_handler == null) return;
            string reason = null;
            ClientFlowStage stage = ClientFlowStage.MainMenu;
            bool haveStage = false;
            try { var st = ViewFrame.Active?.ClientFlow.Item1; if (st != null) { stage = st.Stage; haveStage = true; } } catch { }
            if (haveStage && stage == ClientFlowStage.InGame) s_seenInGame = true;
            if (s_leaving) reason = "OnDestroyAsync";
            else if (haveStage && s_seenInGame && stage != ClientFlowStage.InGame && stage != ClientFlowStage.LoadingToGame) reason = $"stage={stage}";
            if (reason == null) return;
            if (s_leaveSince <= 0)
            {
                s_leaveSince = Now;
                HookUtil.Log.LogInfo(L + $"departure detected ({reason}): waiting for the disconnection save to finish before RemovePlayer");
            }
            bool waiting = false;
            try { waiting = s_handler.IsWaitingForDisconnectSave(); } catch { }
            // T-040: Session.Tick (0x871C5D0, ISIL l. 665-709) waits for Session.WaitForDisconnectSave (+0x3A1) to drop back to 0
            // (disconnection cycle finished: "Clearing disconnect wait flag") before calling DeterministicSession.RemovePlayer itself
            // (step SendRemovePlayer -> WaitingForPlayerRemoval). T-039/T-039b: the mod's RemovePlayer got ahead of that cycle, and the
            // progress made since the last periodic cycle (up to 60 s) was lost. So we let the game do it, and the mod's RemovePlayer
            // is now only a fallback (unknown session, or a wait longer than 60 s).
            bool raw = ReadDestruction(out int waitSave, out int step);
            if (raw && step >= 2)
            {
                s_leaveSent = true;
                s_leaveSentAt = Now;
                HookUtil.Log.LogInfo(L + $"departure ({reason}): RemovePlayer sent by the game itself after the disconnection save " +
                                     $"({Now - s_leaveSince:0.0} s after the departure); channel left open until the removal is confirmed");
                return;
            }
            bool gameWaits = raw && (waitSave != 0 || step == 1);
            if ((waiting || gameWaits) && Now - s_leaveSince < 60)
            {
                if (Now >= s_nextLeaveDiag) { s_nextLeaveDiag = Now + 2; HookUtil.Log.LogInfo(L + "departure: waiting for the game (disconnection save): " + SessionDestructionState()); }
                return;
            }
            if (raw && step == 0 && Now - s_leaveSince < 5) return; // DestroyAsync not called yet
            Leave(reason + (waiting || gameWaits ? ", disconnection save still pending after 60 s (mod fallback)" : " (mod fallback)"));
        }

        /// <summary>Session.WaitForDisconnectSave and m_destructionStep read raw (offsets resolved at runtime).</summary>
        private static unsafe bool ReadDestruction(out int waitSave, out int step)
        {
            waitSave = 0; step = 0;
            try
            {
                var s = s_session;
                if (s == null) return false;
                SessionDestructionState(); // initializes the offsets
                if (s_offWaitSave <= 0 || s_offStep <= 0) return false;
                byte* p = (byte*)s.Pointer;
                waitSave = p[s_offWaitSave];
                step = *(int*)(p + s_offStep);
                return true;
            }
            catch { return false; }
        }

        private static void Leave(string why)
        {
            var link = s_link;
            if (link == null || s_leaveSent) return;
            s_leaveSent = true;
            int slot = s_localSlot;
            string sent = "not sent (channel closed)";
            try
            {
                if (!link.Closed)
                {
                    var ser = new Serializer();
                    var q = new Il2CppSystem.Collections.Generic.Queue<Photon.Deterministic.Protocol.Message>();
                    var rp = new RemovePlayer();
                    rp.PlayerSlot = slot;
                    q.Enqueue(rp);
                    var arr = new Il2CppStructArray<byte>(256);
                    var bs = new BitStream(arr);
                    ser.PackMessages(bs, q);
                    byte[] data = Copy(arr, bs.BytesRequired);
                    link.SendEvent(100, data, true, s_server);
                    sent = $"sent ({data.Length} bytes)";
                }
            }
            catch (Exception e) { sent = $"failed ({e.GetType().Name}: {e.Message})"; }
            // T-039b: the channel stays OPEN. After DeterministicSession.RemovePlayer, Session.Tick (0x871C5D0, raw asm) waits
            // (step WaitingForPlayerRemoval = 2) for the callback CallbackLocalPlayerRemoveConfirmed/Failed (lambdas b__3/b__4 of
            // CreateDeterministicSession, which move the step to Complete = 3); it comes from the verified frame where the local player is
            // PlayerNotPresent (Frame.UpdatePlayerData → DeterministicSession.OnPlayerRemoved). Closing the channel right away left
            // the session stuck at step 2 (T-039 host: session never destroyed, QuitGame without effect). Closing happens when the session is
            // destroyed (OnDestroy), or 2 s after the confirmation, or after LeaveCloseTimeout s at the latest.
            s_leaveSentAt = Now;
            HookUtil.Log.LogInfo(L + $"departure ({why}): RemovePlayer slot={slot} {sent}; channel left open until the removal is confirmed " +
                                 $"(at most {LeaveCloseTimeout:0} s; sent={link.SentCount} received={link.ReceivedCount}), no reconnection for this session");
        }

        private const double LeaveCloseTimeout = 30;
        private static double s_leaveSentAt, s_removeConfirmedAt, s_nextLeaveDiag;
        private static Session s_session;                     // co-op session (StartSession), strong reference for the departure log
        private static int s_offState = -1, s_offIntent, s_offWaitSave, s_offStep;

        /// <summary>Departure announced, channel still open (read by the pilot before QuitGame).</summary>
        internal static bool LeaveInProgress => s_leaveSent && s_link != null && !s_link.Closed;

        private static void PumpLeaveClose()
        {
            var link = s_link;
            if (!s_leaveSent || link == null || link.Closed) return;
            if (Now >= s_nextLeaveDiag) { s_nextLeaveDiag = Now + 2; HookUtil.Log.LogInfo(L + "departure in progress: " + SessionDestructionState()); }
            if (s_removeConfirmedAt > 0 && Now - s_removeConfirmedAt >= 2)
                CloseLink("local player removal confirmed by the game 2 s ago");
            else if (Now - s_leaveSentAt >= LeaveCloseTimeout)
                CloseLink($"{LeaveCloseTimeout:0} s after RemovePlayer without the session being destroyed ({SessionDestructionState()})");
        }

        /// <summary>Session fields read raw (offsets read at runtime; dump.cs: State 0x10, m_intentionalDestruction 0x3A0,
        /// WaitForDisconnectSave 0x3A1, m_destructionStep 0x3B0).</summary>
        internal static unsafe string SessionDestructionState()
        {
            try
            {
                var s = s_session;
                if (s == null) return "unknown session";
                if (s_offState < 0)
                {
                    IntPtr k = Il2CppClassPointerStore<Session>.NativeClassPtr;
                    s_offState = HookUtil.FieldOffset(k, "<State>k__BackingField");
                    s_offIntent = HookUtil.FieldOffset(k, "m_intentionalDestruction");
                    s_offWaitSave = HookUtil.FieldOffset(k, "WaitForDisconnectSave");
                    s_offStep = HookUtil.FieldOffset(k, "m_destructionStep");
                    HookUtil.Log.LogInfo(L + $"offsets Session: State=0x{s_offState:X} m_intentionalDestruction=0x{s_offIntent:X} WaitForDisconnectSave=0x{s_offWaitSave:X} " +
                                         $"m_destructionStep=0x{s_offStep:X} (dump.cs 0x10, 0x3A0, 0x3A1, 0x3B0)");
                }
                if (s_offState <= 0 || s_offIntent <= 0 || s_offWaitSave <= 0 || s_offStep <= 0) return "Session offsets not found";
                byte* p = (byte*)s.Pointer;
                int step = *(int*)(p + s_offStep);
                string stepName = step switch { 0 => "None", 1 => "SendRemovePlayer", 2 => "WaitingForPlayerRemoval", 3 => "Complete", _ => step.ToString() };
                return $"Session.State={*(int*)(p + s_offState)} intentional={p[s_offIntent]} WaitForDisconnectSave={p[s_offWaitSave]} step={stepName}" +
                       (s_removeConfirmedAt > 0 ? $", removal confirmed {Now - s_removeConfirmedAt:0.0} s ago" : "");
            }
            catch (Exception e) { return $"unreadable session state ({e.GetType().Name})"; }
        }

        private static void OnLocalPlayerRemoveConfirmed_Postfix(int playerSlot, Quantum.PlayerRef player)
        {
            try
            {
                if (!Configured) return;
                s_removeConfirmedAt = Now;
                HookUtil.Log.LogInfo(L + $"QuantumGame.OnLocalPlayerRemoveConfirmed slot={playerSlot} PlayerRef={player._index}: local player removal confirmed (verified frame)");
            }
            catch { }
        }

        private static void OnLocalPlayerRemoveFailed_Postfix(int playerSlot, string message)
        {
            try
            {
                if (!Configured) return;
                s_removeConfirmedAt = Now;
                HookUtil.Log.LogWarning(L + $"QuantumGame.OnLocalPlayerRemoveFailed slot={playerSlot}: {message}");
            }
            catch { }
        }

        private static void SessionDestroyAsync_Prefix(Session __instance, bool intentionalDestruct)
        {
            try
            {
                if (!Configured) return;
                bool ours = s_session != null && __instance != null && __instance.Pointer == s_session.Pointer;
                HookUtil.Log.LogInfo(L + $"Session.DestroyAsync(intentional={intentionalDestruct}) {(ours ? "co-op session" : "other session")}; " +
                                     (ours ? SessionDestructionState() : ""));
            }
            catch { }
        }

        private static void OnDestroy_Postfix(SessionHandlerOnline __instance)
        {
            try
            {
                if (!IsOurs(__instance)) return;
                if (!s_leaveSent) Leave("SessionHandlerOnline.OnDestroy");
                CloseLink("SessionHandlerOnline.OnDestroy");
                s_handler = null;
                s_handlerPtr = IntPtr.Zero;
                s_peerPtr = IntPtr.Zero;
            }
            catch { }
        }

        private static void CloseLink(string why)
        {
            var l = s_link;
            s_link = null;
            if (l != null)
            {
                l.Close();
                HookUtil.Log.LogInfo(L + $"channel closed ({why}): sent={l.SentCount} received={l.ReceivedCount}");
            }
        }

        private static void OnProtocolSimulationStart_Postfix(SimulationStart msg)
        {
            try
            {
                if (!Configured) return;
                string s = msg == null ? "null" :
                    $"Reconnect={msg.Reconnect} ServerTime={msg.ServerTime:0.000} WaitingForSnapshot={msg.WaitingForSnapshot} " +
                    $"RuntimeConfig={(msg.RuntimeConfig == null ? "null" : msg.RuntimeConfig.Length + " bytes")} SessionConfig={(msg.SessionConfig == null ? "null" : "present")}";
                HookUtil.Log.LogInfo(L + $"client: DeterministicSession.OnProtocolSimulationStart processed ({s})");
            }
            catch { }
        }

        // =====================================================================================================
        // Pump (main thread): starts the relay, handles the messages received by the relay
        // =====================================================================================================

        private static volatile bool s_quitting;
        private static string s_lastPumpState;
        private static double s_nextRelayTry;

        private static void Pump_Postfix()
        {
            try
            {
                bool active = Active(out string why);
                string st = active ? "active" : "inactive (" + why + ")";
                if (st != s_lastPumpState)
                {
                    s_lastPumpState = st;
                    HookUtil.Log.LogInfo(L + "state: " + st);
                }
                if (!active)
                {
                    if (s_relay != null) { s_relay.Stop("co-op became inactive"); s_relay = null; }
                    return;
                }
                if (LocalCoopHost.Value && s_relay == null && !s_quitting && Now >= s_nextRelayTry)
                {
                    s_nextRelayTry = Now + 5;
                    s_relay = CoopRelay.Start(s_bind ?? IPAddress.Loopback, Port, AllowLan, LocalCoopFakeStart.Value, RelaySaveDir(out string sdNote), sdNote, LocalCoopRelayInputDelta.Value);
                }
                s_relay?.PumpMainThread();
                PumpLeave();
                PumpLeaveClose();
            }
            catch (Exception e)
            {
                try { HookUtil.Log.LogError(L + $"pump error: {e.GetType().Name}: {e.Message}"); } catch { }
            }
        }

        // =====================================================================================================
        // Local "shared" session (pilot: coop-start)
        // =====================================================================================================

        /// <summary>SoloGuards B: is the next multiplayer StartSession allowed (once only)?</summary>
        internal static bool ConsumeSessionPermit() => Configured && Interlocked.Exchange(ref s_sessionPermit, 0) == 1;

        private static int s_pendingCoop;      // 1: the next StartSession(PrivateRealm) becomes the co-op session
        [ThreadStatic] private static bool s_reentrant;
        internal static int SessionsStarted;    // co-op sessions really created (read by the pilot)

        /// <summary>
        /// Arms a co-op session for the next ClientFlowAPI.RequestSessionJoin (pilot: coop-start).
        /// The native path loads the contents of the realm and the character (status Metadata -> Loaded), then
        /// ProceedToSession calls CreatePrivateRealm and StartSession: prefix T13 adds Multiplayer to it.
        /// </summary>
        internal static bool ArmPendingSession(out string error)
        {
            error = null;
            if (!Active(out string why)) { error = "coop inactive: " + why; return false; }
            Interlocked.Exchange(ref s_pendingCoop, 1);
            HookUtil.Log.LogInfo(L + "co-op session armed: the next StartSession(PrivateRealm) will receive Multiplayer (local RoomName)");
            return true;
        }

        internal static void DisarmPendingSession()
        {
            if (Interlocked.Exchange(ref s_pendingCoop, 0) == 1)
                HookUtil.Log.LogInfo(L + "co-op session disarmed (not used)");
        }

        /// <summary>
        /// T13: prefix of SessionHandlerAPI.StartSession (0x8726A60). The parameter a patch receives is a boxed COPY
        /// of the SessionDefinition (Il2CppInterop): changing it does not change the native call in progress. If a
        /// co-op session is armed, the prefix writes Multiplayer into that copy, calls StartSession again with it
        /// (re-entrancy guard: the inner call goes straight to the original), returns the resulting session and
        /// skips the original call. ProceedToSession then carries on normally (ProceedToGame).
        /// </summary>
        private static bool StartSession_Prefix(SessionHandlerAPI __instance, SessionDefinition sessionDef, ref Session __result)
        {
            if (s_reentrant) return true;
            if (Interlocked.Exchange(ref s_pendingCoop, 0) == 0) return true;
            bool called = false;
            try
            {
                if (!Active(out string why)) { HookUtil.Log.LogError(L + $"StartSession: co-op session abandoned ({why}): normal solo session"); return true; }
                SessionType type = sessionDef.Type;
                if (type != SessionType.PrivateRealm) { HookUtil.Log.LogError(L + $"StartSession: Type={type} (PrivateRealm expected): co-op session abandoned"); return true; }
                if (!PatchMultiplayer(sessionDef, out string err)) { HookUtil.Log.LogError(L + "StartSession: " + err + ": session solo normale"); return true; }
                HookUtil.Log.LogInfo(L + "StartSession: Multiplayer written to the SessionDefinition (derived RemoteIds, local RoomName, Region eu), Type unchanged (PrivateRealm); calling StartSession again");
                Interlocked.Exchange(ref s_sessionPermit, 1);
                s_reentrant = true;
                called = true;
                Session session;
                try { session = __instance.StartSession(sessionDef); }
                finally { s_reentrant = false; Interlocked.Exchange(ref s_sessionPermit, 0); }
                bool online = false;
                try { online = session != null && session.IsOnline; } catch { }
                HookUtil.Log.LogInfo(L + $"StartSession: session {(session == null ? "NULL" : "created")}, Session.IsOnline={online}");
                if (session != null) { Interlocked.Increment(ref SessionsStarted); s_session = session; }
                __result = session;
                return false;
            }
            catch (Exception e)
            {
                s_reentrant = false;
                HookUtil.Log.LogError(L + $"StartSession: exception {e.GetType().Name}: {e.Message}");
                if (!called) return true;
                __result = null;
                return false;
            }
        }

        private const int BoxHeader = 0x10;

        private static int Off(IntPtr klass, string field, bool boxedStruct)
        {
            IntPtr f = IL2CPP.GetIl2CppField(klass, field);
            if (f == IntPtr.Zero) throw new MissingFieldException(field);
            return (int)IL2CPP.il2cpp_field_get_offset(f) - (boxedStruct ? BoxHeader : 0);
        }

        private static IntPtr FieldClass(IntPtr klass, string field)
        {
            IntPtr f = IL2CPP.GetIl2CppField(klass, field);
            if (f == IntPtr.Zero) throw new MissingFieldException(field);
            return IL2CPP.il2cpp_class_from_type(IL2CPP.il2cpp_field_get_type(f));
        }

        private static unsafe bool PatchMultiplayer(SessionDefinition def, out string error)
        {
            error = null;
            try
            {
                IntPtr sd = Il2CppClassPointerStore<SessionDefinition>.NativeClassPtr;
                int oMp = Off(sd, "Multiplayer", false);            // inside the box (header included)
                int oLocal = Off(sd, "LocalIds", false);
                IntPtr nk = FieldClass(sd, "Multiplayer");
                int oHas = IL2CPP.GetIl2CppField(nk, "hasValue") != IntPtr.Zero ? Off(nk, "hasValue", true) : Off(nk, "has_value", true);
                int oVal = Off(nk, "value", true);
                IntPtr mc = FieldClass(nk, "value");
                int oRemote = Off(mc, "RemoteIds", true);
                int oRoom = Off(mc, "RoomName", true);
                int oRegion = Off(mc, "Region", true);
                int oChk = Off(mc, "LastLocalCharacterContentChecksum", true);
                IntPtr rc = FieldClass(mc, "RemoteIds");
                int rAcc = Off(rc, "AccountId", true), rRealm = Off(rc, "RealmId", true), rChar = Off(rc, "CharacterId", true);
                IntPtr lc = FieldClass(sd, "LocalIds");
                int lRealm = Off(lc, "RealmId", true), lChar = Off(lc, "CharacterId", true);

                bool asDump = oMp == BoxHeader + 0x310 && oLocal == BoxHeader + 0x1B8 && oHas == 0 && oVal == 8 && oRemote == 0 && oRoom == 0x30
                              && oRegion == 0x38 && oChk == 0x40 && rAcc == 0 && rRealm == 0x10 && rChar == 0x20 && lRealm == 0x8 && lChar == 0x18;
                HookUtil.Log.LogInfo(L + $"offsets SessionDefinition: Multiplayer 0x{oMp - BoxHeader:X} (hasValue +{oHas}, value +{oVal}: RemoteIds +0x{oRemote:X}, " +
                                     $"RoomName +0x{oRoom:X}, Region +0x{oRegion:X}, checksum +0x{oChk:X}), LocalIds 0x{oLocal - BoxHeader:X} " +
                                     $"({(asDump ? "same as dump.cs" : "DIFFERENT from dump.cs")})");

                byte* p = (byte*)def.Pointer;
                byte* local = p + oLocal;
                Guid realmId = *(Guid*)(local + lRealm);
                Guid charId = *(Guid*)(local + lChar);
                if (realmId == Guid.Empty || charId == Guid.Empty) { error = "empty LocalIds (realm or character)"; return false; }
                // T-039: the instance DataStores are copies of the same DataStore, hence the same character (same GUID) in each
                // instance. From instance 2 on, the REMOTE identifier of the character (RemoteIds.CharacterId, reused in
                // CharacterIntegrationData.RemoteCharacterId of the RuntimePlayer) is derived, stable and specific to the instance, so that two
                // players in the same room never share an identifier. The realm (same GUID in the copies) stays common.
                if (Instance.Number >= 2 && (LocalCoopDistinctCharacterId == null || LocalCoopDistinctCharacterId.Value))
                {
                    charId = DerivedGuid("nrftw-local-coop/character/inst" + Instance.Number + "/" + charId.ToString("N"));
                    HookUtil.Log.LogInfo(L + $"instance {Instance.Number}: derived remote identifier of the character (different from instance 1), shared realm");
                }

                byte* mp = p + oMp;
                byte* v = mp + oVal;
                // Fake "remote" account, stable per instance (no real identifier is used or logged).
                Guid account = AccountOfInstance(Instance.Number);

                // Session.InsertPlayer calls SaveDataHandler.AssertIsHandlerForRemoteSaves(RemoteIds): the fields
                // m_remoteAccountId / m_remoteRealmId / m_remoteCharacterId (Nullable<Guid>) of the handler must hold an
                // equal value. The handler of a local realm has none ("Remote account ID not found"): we align them.
                int oSdh = Off(sd, "SaveDataHandler", false);
                IntPtr handler = *(IntPtr*)(p + oSdh);
                if (handler == IntPtr.Zero) { error = "SessionDefinition.SaveDataHandler null"; return false; }
                string hNote = AlignHandlerRemote(handler, ref account, ref realmId, ref charId);

                *(Guid*)(v + oRemote + rAcc) = account;
                *(Guid*)(v + oRemote + rRealm) = realmId;
                *(Guid*)(v + oRemote + rChar) = charId;
                HookUtil.Log.LogInfo(L + "SaveDataHandler: " + hNote);
                string room = "nrftw-local-" + DerivedGuid("room/" + realmId.ToString("N")).ToString("N").Substring(0, 12);
                SetRef(def.Pointer, (IntPtr)(v + oRoom), IL2CPP.ManagedStringToIl2Cpp(room));
                SetRef(def.Pointer, (IntPtr)(v + oRegion), IL2CPP.ManagedStringToIl2Cpp("eu"));
                *(ulong*)(v + oChk) = 0;
                mp[oHas] = 1;
                return true;
            }
            catch (Exception e)
            {
                error = $"cannot write Multiplayer: {e.GetType().Name}: {e.Message}";
                return false;
            }
        }

        /// <summary>
        /// For each remote field of the handler: if it has a value, that value is copied into RemoteIds; otherwise the planned
        /// value is written there (hasValue = 1). Readonly fields written raw (offsets read at runtime). No GUID is logged.
        /// </summary>
        private static unsafe string AlignHandlerRemote(IntPtr handler, ref Guid account, ref Guid realm, ref Guid character)
        {
            IntPtr hk = Il2CppClassPointerStore<SaveDataHandler>.NativeClassPtr;
            string Align(string field, ref Guid value)
            {
                int off = Off(hk, field, false);
                IntPtr nk = FieldClass(hk, field);
                int has = IL2CPP.GetIl2CppField(nk, "hasValue") != IntPtr.Zero ? Off(nk, "hasValue", true) : Off(nk, "has_value", true);
                int val = Off(nk, "value", true);
                byte* f = (byte*)handler + off;
                // Attempt 3: m_remoteAccountId "present" but equal to Guid.Empty makes the assertion
                // "remoteAccountId != default" of SavesAPI.LoadRealmData fail (read by GetSessionAccounts). Empty = absent.
                if (f[has] != 0 && *(Guid*)(f + val) != Guid.Empty)
                {
                    value = *(Guid*)(f + val);
                    return $"{field}=present (kept)";
                }
                string was = f[has] != 0 ? "empty (written)" : "missing (written)";
                *(Guid*)(f + val) = value;
                f[has] = 1;
                return $"{field}={was}";
            }
            return string.Join(", ", Align("m_remoteAccountId", ref account), Align("m_remoteRealmId", ref realm), Align("m_remoteCharacterId", ref character));
        }

        private static unsafe void SetRef(IntPtr obj, IntPtr fieldAddress, IntPtr value)
        {
            // GC write barrier (Unity's incremental GC), then a check.
            IL2CPP.il2cpp_gc_wbarrier_set_field(obj, fieldAddress, value);
            if (*(IntPtr*)fieldAddress != value) *(IntPtr*)fieldAddress = value;
        }

        /// <summary>Fake "remote" account of an instance (RemoteIds.AccountId), the same everywhere.</summary>
        internal static Guid AccountOfInstance(int number) => DerivedGuid("nrftw-local-coop/account/inst" + number);

        private static Guid DerivedGuid(string s)
        {
            using var md5 = System.Security.Cryptography.MD5.Create();
            return new Guid(md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(s)));
        }
    }

    // =========================================================================================================
    // Framing over TCP (little-endian): int32 length (after this field), byte type, content.
    //   1 HELLO  : int32 actor, int32 version (1)
    //   2 EVENT  : byte code, byte flags (bit0 reliable), int32 sender, int16 target count (-1 = null), int32[] targets,
    //              int32 length, bytes
    //   3 PING / 4 PONG : int64 timestamp (ticks)
    // TCP keeps order and reliability: "unreliable" messages become reliable (no effect on loopback).
    // =========================================================================================================
    internal static class CoopWire
    {
        internal const byte Hello = 1, Event = 2, Ping = 3, Pong = 4;
        internal const int Version = 1;
        internal const int MaxFrame = 4 * 1024 * 1024;

        internal sealed class Frame
        {
            public byte Type;
            public int Actor;
            public byte Code;
            public bool Reliable;
            public int Sender;
            public int[] Targets;
            public byte[] Data;
            public long Ticks;
        }

        internal static byte[] EncodeEvent(byte code, byte[] data, bool reliable, int sender, int[] targets)
        {
            using var ms = new MemoryStream(16 + data.Length + (targets?.Length ?? 0) * 4);
            using var w = new BinaryWriter(ms);
            w.Write(0);
            w.Write(Event);
            w.Write(code);
            w.Write((byte)(reliable ? 1 : 0));
            w.Write(sender);
            w.Write((short)(targets == null ? -1 : targets.Length));
            if (targets != null) foreach (int t in targets) w.Write(t);
            w.Write(data.Length);
            w.Write(data);
            return Finish(ms);
        }

        internal static byte[] EncodeHello(int actor)
        {
            using var ms = new MemoryStream(16);
            using var w = new BinaryWriter(ms);
            w.Write(0); w.Write(Hello); w.Write(actor); w.Write(Version);
            return Finish(ms);
        }

        internal static byte[] EncodeTicks(byte type, long ticks)
        {
            using var ms = new MemoryStream(16);
            using var w = new BinaryWriter(ms);
            w.Write(0); w.Write(type); w.Write(ticks);
            return Finish(ms);
        }

        private static byte[] Finish(MemoryStream ms)
        {
            byte[] b = ms.ToArray();
            BitConverter.TryWriteBytes(new Span<byte>(b, 0, 4), b.Length - 4);
            return b;
        }

        /// <summary>Reads one complete frame; null at end of stream. Throws on an invalid frame.</summary>
        internal static Frame Read(BinaryReader r)
        {
            int len;
            try { len = r.ReadInt32(); }
            catch (EndOfStreamException) { return null; }
            if (len < 1 || len > MaxFrame) throw new System.IO.InvalidDataException($"invalid frame length ({len})");
            byte[] body = r.ReadBytes(len);
            if (body.Length != len) return null;
            using var br = new BinaryReader(new MemoryStream(body));
            var f = new Frame { Type = br.ReadByte() };
            switch (f.Type)
            {
                case Hello:
                    f.Actor = br.ReadInt32();
                    int ver = br.ReadInt32();
                    if (ver != Version) throw new System.IO.InvalidDataException($"protocol version {ver} (expected {Version})");
                    break;
                case Event:
                    f.Code = br.ReadByte();
                    f.Reliable = (br.ReadByte() & 1) != 0;
                    f.Sender = br.ReadInt32();
                    short n = br.ReadInt16();
                    if (n >= 0)
                    {
                        if (n > 64) throw new System.IO.InvalidDataException("too many targets");
                        f.Targets = new int[n];
                        for (int i = 0; i < n; i++) f.Targets[i] = br.ReadInt32();
                    }
                    int dl = br.ReadInt32();
                    if (dl < 0 || dl > MaxFrame) throw new System.IO.InvalidDataException("invalid data length");
                    f.Data = br.ReadBytes(dl);
                    if (f.Data.Length != dl) throw new System.IO.InvalidDataException("truncated data");
                    break;
                case Ping:
                case Pong:
                    f.Ticks = br.ReadInt64();
                    break;
                default:
                    throw new System.IO.InvalidDataException($"unknown frame type {f.Type}");
            }
            return f;
        }

        internal static bool IsLoopback(EndPoint ep) => ep is IPEndPoint ip && IPAddress.IsLoopback(ip.Address);
    }

    /// <summary>Client side: one TCP link to the relay on 127.0.0.1, one reader thread, one input queue.</summary>
    internal sealed class CoopLink
    {
        internal struct Msg
        {
            public byte Code;
            public int Sender;
            public byte[] Data;
        }

        private readonly TcpClient _tcp;
        private readonly NetworkStream _stream;
        private readonly object _sendLock = new object();
        private readonly ManualResetEventSlim _hello = new ManualResetEventSlim(false);
        private readonly Timer _ping;
        private volatile bool _closed;

        internal readonly ConcurrentQueue<Msg> Inbound = new ConcurrentQueue<Msg>();
        internal volatile int Actor;
        internal volatile int RttMs;
        internal bool JoinedWritten;
        internal long SentCount, ReceivedCount;
        internal string Remote, Local;
        internal bool Closed => _closed;

        private CoopLink(TcpClient tcp)
        {
            _tcp = tcp;
            _tcp.NoDelay = true;
            _stream = tcp.GetStream();
            Remote = tcp.Client.RemoteEndPoint?.ToString();
            Local = tcp.Client.LocalEndPoint?.ToString();
            var t = new Thread(ReadLoop) { IsBackground = true, Name = "NrftwLocal coop link" };
            t.Start();
            _ping = new Timer(_ => SendRaw(CoopWire.EncodeTicks(CoopWire.Ping, DateTime.UtcNow.Ticks)), null, 1000, 1000);
        }

        /// <summary>
        /// Synchronous connection to the host (address validated by CoopNet.ParseHost: loopback, or RFC 1918 if allowLan);
        /// the peer actually reached is checked again by the same filter.
        /// </summary>
        internal static CoopLink TryConnect(IPAddress host, int port, bool allowLan, out string error)
        {
            error = null;
            if (host == null || !CoopNet.PeerAllowed(host, allowLan)) { error = "host address refused by the filter"; return null; }
            var tcp = new TcpClient(AddressFamily.InterNetwork);
            try
            {
                var ar = tcp.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(2000)) { tcp.Close(); error = "2 s timeout"; return null; }
                tcp.EndConnect(ar);
                if (!CoopNet.PeerAllowed(tcp.Client.RemoteEndPoint, allowLan)) { tcp.Close(); error = "peer outside loopback / RFC 1918: refused"; return null; }
                return new CoopLink(tcp);
            }
            catch (Exception e)
            {
                try { tcp.Close(); } catch { }
                error = e is SocketException se ? $"{se.SocketErrorCode}" : e.GetType().Name + ": " + e.Message;
                return null;
            }
        }

        internal void WaitHello(int ms)
        {
            if (_hello.Wait(ms)) HookUtil.Log.LogInfo($"[NrftwLocal] coop channel: HELLO received, actor {Actor}");
            else HookUtil.Log.LogWarning("[NrftwLocal] coop channel: HELLO not received yet (is the relay answering?)");
        }

        internal void SendEvent(byte code, byte[] data, bool reliable, int[] targets)
        {
            if (SendRaw(CoopWire.EncodeEvent(code, data, reliable, Actor, targets)))
                Interlocked.Increment(ref SentCount);
        }

        private bool SendRaw(byte[] frame)
        {
            if (_closed) return false;
            try
            {
                lock (_sendLock) _stream.Write(frame, 0, frame.Length);
                return true;
            }
            catch (Exception e)
            {
                Fail($"cannot send ({e.GetType().Name})");
                return false;
            }
        }

        private void ReadLoop()
        {
            try
            {
                using var r = new BinaryReader(_stream, System.Text.Encoding.UTF8, true);
                while (!_closed)
                {
                    var f = CoopWire.Read(r);
                    if (f == null) { Fail("end of stream (relay closed)"); return; }
                    switch (f.Type)
                    {
                        case CoopWire.Hello:
                            Actor = f.Actor;
                            _hello.Set();
                            break;
                        case CoopWire.Event:
                            Interlocked.Increment(ref ReceivedCount);
                            Inbound.Enqueue(new Msg { Code = f.Code, Sender = f.Sender, Data = f.Data });
                            break;
                        case CoopWire.Ping:
                            SendRaw(CoopWire.EncodeTicks(CoopWire.Pong, f.Ticks));
                            break;
                        case CoopWire.Pong:
                            RttMs = (int)System.Math.Max(0, (DateTime.UtcNow.Ticks - f.Ticks) / TimeSpan.TicksPerMillisecond);
                            break;
                    }
                }
            }
            catch (Exception e)
            {
                if (!_closed) Fail($"lecture: {e.GetType().Name}: {e.Message}");
            }
        }

        private void Fail(string why)
        {
            if (_closed) return;
            _closed = true;
            try { HookUtil.Log.LogWarning($"[NrftwLocal] coop channel closed: {why}"); } catch { }
            Cleanup();
        }

        internal void Close()
        {
            if (_closed) return;
            _closed = true;
            Cleanup();
        }

        private void Cleanup()
        {
            try { _ping.Dispose(); } catch { }
            try { _tcp.Close(); } catch { }
        }
    }

}
