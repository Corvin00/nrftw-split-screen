using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Photon.Deterministic;
using Photon.Deterministic.Protocol;
using ProtocolQ3 = Quantum.Moon.Protocol.ProtocolQ3;
using Message = Photon.Deterministic.Protocol.Message;

namespace NrftwLocal
{
    /// <summary>
    /// Quantum relay inside the host instance (lot L1: fake; lot L2, T-038: real and minimal, docs/re/coop-relay.md §2 and §3.2).
    /// Listens on 127.0.0.1 only, actor numbers 1 to 4.
    ///
    /// The whole protocol runs on ONE dedicated thread ("NrftwLocal coop relais Q"), attached to the IL2CPP domain, which calls the
    /// game's serializers through the interop: Protocol.Serializer (ReadNext, PackMessages), BitStream,
    /// DeterministicTickInput.SimpleDeserializeMultiple (102 inputs from the clients), DeterministicTickInputEncodeHeader.Serialize
    /// and DeterministicTickInput.SerializeForDecoder / SerializeForDecoderRPC (102 packets from the server, format read in
    /// DeterministicTickInputDecoder.Decode 0x70E8770), ProtocolQ3.SaveCycleFinishResponse / BackendSaveResult.Serialize.
    /// The thread does not depend on the main thread (which may block while loading).
    ///
    /// Clock (read in DeterministicSession.OnProtocolSimulationStart 0x70E0B40): the client starts at tick
    /// startTick = InitialTick or, if that is 0, SessionConfig.RollbackWindow, and its accumulated time is
    /// ServerTime - startTick / UpdateFPS. The relay therefore sends ServerTime = startTick / UpdateFPS + elapsed time, and the server
    /// tick is startTick + floor(elapsed time x UpdateFPS). Tick T is confirmed when the server tick reaches T + tolerance.
    /// </summary>
    internal sealed class CoopRelay
    {
        private const string L = "[NrftwLocal] coop relay ";
        private const byte FrameDisconnected = 250; // internal frame (reader thread -> Q thread)

        private readonly TcpListener _listener;
        private readonly bool _fakeStart;
        private readonly string _saveDir;
        private volatile bool _stopped;
        private readonly ConcurrentDictionary<int, Conn> _conns = new ConcurrentDictionary<int, Conn>();
        private readonly ConcurrentQueue<(int actor, CoopWire.Frame f)> _in = new ConcurrentQueue<(int, CoopWire.Frame)>();
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

        private sealed class Conn
        {
            public int Actor;
            public TcpClient Tcp;
            public NetworkStream Stream;
            public readonly object Lock = new object();
            /// <summary>Q thread: the actor has received its SimulationStart (and, for a joiner, the snapshot): it gets the 102 packets.</summary>
            public volatile bool Started;
        }

        // ---------------- joining a running game (T-039, Q thread) ----------------
        private sealed class SnapChunk { public int Tick, TotalSize; public bool Last; public byte[] Data; }
        private readonly HashSet<int> _joiners = new HashSet<int>();      // actors waiting for a snapshot
        private int _snapProvider;                                          // actor the snapshot was requested from (0: none)
        private double _snapRequestedAt;
        private int _snapRequests;
        private readonly List<SnapChunk> _snapChunks = new List<SnapChunk>();
        private readonly Dictionary<int, byte[]> _history = new Dictionary<int, byte[]>();   // tick -> 102 packet sent
        private const int HistoryTicks = 1800;                              // 30 s at 60 Hz
        private DeterministicSessionConfig _cfg;
        private Il2CppStructArray<byte> _rtcfg;
        private long _joinsServed, _historyReplayed;
        private readonly Dictionary<int, int> _finishedCycles = new Dictionary<int, int>();  // index -> number of BackendSaveResult sent
        private readonly Dictionary<int, Dictionary<int, byte[]>> _cycleInfos = new Dictionary<int, Dictionary<int, byte[]>>();
        private long _moonChecksumCompared;
        private readonly Dictionary<int, long> _inputsByActor = new Dictionary<int, long>();

        // ---------------- Quantum state (Q thread only) ----------------
        private sealed class PlayerState
        {
            public int Actor, Slot, JoinTick = -1;
            public bool Present;
            public byte[] Last;
            public byte[] PendingRpc;
            public readonly Queue<(int tick, byte[] data)> Commands = new Queue<(int, byte[])>();
        }

        private long _commandsRecv, _commandsSent, _commandsDropped;

        private sealed class InputRec
        {
            public byte[] Data, Rpc;
            public byte Flags;
        }

        private Serializer _ser;
        private bool _started;
        private int _startActor, _playerCount, _fps, _rollback, _inputSize, _hardTol, _tol, _startTick, _nextTick, _checksumInterval;
        private bool _deltaCompression;
        private DeterministicDeltaCompression _dc;
        private int _deltaChecks;
        private double _startTime;
        private PlayerState[] _players = Array.Empty<PlayerState>();
        private readonly Dictionary<int, InputRec[]> _inputs = new Dictionary<int, InputRec[]>();
        private readonly Dictionary<int, int> _rtt = new Dictionary<int, int>();
        private readonly Dictionary<int, Dictionary<int, ulong>> _tickChecksums = new Dictionary<int, Dictionary<int, ulong>>();
        private readonly Dictionary<int, Dictionary<int, ulong>> _moonChecksums = new Dictionary<int, Dictionary<int, ulong>>();
        private int _selfChecks;

        // statistics (Q thread)
        private long _packets, _ticksSent, _inputsRecv, _inputsReplaced, _inputsLate, _inputsUnknown, _inputDecodeErrors;
        private long _tickChecksumCount, _tickChecksumMismatch, _moonChecksumCount, _moonChecksumMismatch, _rttUpdates;
        private int _lastChecksumTick = -1;
        private readonly Dictionary<string, int> _otherMessages = new Dictionary<string, int>();
        private readonly Dictionary<int, int> _countByCode = new Dictionary<int, int>();
        private int _logged;
        private double _nextSummary;

        // save cycles (Q thread)
        private sealed class ChunkSet
        {
            public int MessageId;
            public uint Count;
            public byte[][] Chunks;
            public uint Received;
            public double FirstAt;
        }
        private readonly Dictionary<int, ChunkSet> _chunkSets = new Dictionary<int, ChunkSet>();
        private readonly Dictionary<int, HashSet<int>> _cycleParticipants = new Dictionary<int, HashSet<int>>();
        private int _lastChunkMessageId = int.MinValue;
        private long _savesOk, _savesMissing;

        private CoopRelay(TcpListener l, bool fakeStart, string saveDir, bool allowDelta, bool allowLan)
        {
            _listener = l;
            _fakeStart = fakeStart;
            _saveDir = saveDir;
            _allowDelta = allowDelta;
            _allowLan = allowLan;
        }

        private readonly bool _allowDelta;
        private readonly bool _allowLan;
        private long _refusedPeers;

        /// <summary>
        /// bind: listening address already validated by CoopNet.ParseBind (127.0.0.1 by default; private or 0.0.0.0 only if allowLan).
        /// Every peer is filtered by CoopNet.PeerAllowed (loopback, plus RFC 1918 if allowLan).
        /// </summary>
        internal static CoopRelay Start(IPAddress bind, int port, bool allowLan, bool fakeStart, string saveDir, string saveNote, bool allowDelta)
        {
            try
            {
                var l = new TcpListener(bind, port);
                l.ExclusiveAddressUse = true;
                l.Start(4);
                var r = new CoopRelay(l, fakeStart, saveDir, allowDelta, allowLan);
                new Thread(r.AcceptLoop) { IsBackground = true, Name = "NrftwLocal coop relay" }.Start();
                r._worker = new Thread(r.WorkerMain) { IsBackground = true, Name = "NrftwLocal coop relay Q" };
                r._worker.Start();
                HookUtil.Log.LogInfo(L + $"listening on {l.LocalEndpoint} ({(allowLan ? "LAN allowed: loopback or RFC 1918 peers only" : "loopback only")}), " +
                                     $"mode={(fakeStart ? "fake L1 (SimulationStart only)" : "real (ticks, AddPlayer, joining by snapshot, saves)")}, " +
                                     $"save packets: {saveNote}");
                return r;
            }
            catch (Exception e)
            {
                string why = e is SocketException se ? se.SocketErrorCode.ToString() : e.GetType().Name + ": " + e.Message;
                HookUtil.Log.LogError(L + $"cannot listen on {bind}:{port} ({why}): port already in use? change LocalCoopPort in the instance cfg files");
                return null;
            }
        }

        private Thread _worker;

        internal void Stop(string why)
        {
            if (_stopped) return;
            _stopped = true;
            try { _listener.Stop(); } catch { }
            foreach (var c in _conns.Values) { try { c.Tcp.Close(); } catch { } }
            HookUtil.Log.LogInfo(L + $"stopped ({why})");
        }

        /// <summary>Stops, then waits (bounded) for the end of the Q thread, which then detaches from IL2CPP.</summary>
        internal bool StopAndWait(string why, int ms)
        {
            Stop(why);
            var t = _worker;
            return t == null || t.Join(ms);
        }

        /// <summary>Called by the main-thread pump: nothing left to do (everything is on the Q thread).</summary>
        internal void PumpMainThread() { }

        // =====================================================================================================
        // Network (accept and reader threads): no IL2CPP interop here
        // =====================================================================================================

        private void AcceptLoop()
        {
            while (!_stopped)
            {
                TcpClient tcp;
                try { tcp = _listener.AcceptTcpClient(); }
                catch { if (_stopped) return; Thread.Sleep(100); continue; }
                try
                {
                    EndPoint rep = tcp.Client.RemoteEndPoint;
                    if (!CoopNet.PeerAllowed(rep, _allowLan))
                    {
                        long n = Interlocked.Increment(ref _refusedPeers);
                        string who = rep is IPEndPoint rip ? Coop.MaskAddress(rip.Address.ToString()) : "?";
                        if (n <= 20 || n % 50 == 0)
                            HookUtil.Log.LogError(L + $"connection REFUSED from {who} ({(_allowLan ? "neither loopback nor RFC 1918" : "not loopback, LocalCoopAllowLan=false")}, n={n})");
                        tcp.Close();
                        continue;
                    }
                    int actor = 0;
                    for (int i = 1; i <= 4; i++) if (!_conns.ContainsKey(i)) { actor = i; break; }
                    if (actor == 0) { HookUtil.Log.LogWarning(L + "room full (4 actors): connection refused"); tcp.Close(); continue; }
                    tcp.NoDelay = true;
                    var c = new Conn { Actor = actor, Tcp = tcp, Stream = tcp.GetStream() };
                    _conns[actor] = c;
                    HookUtil.Log.LogInfo(L + $"actor {actor} connected from {tcp.Client.RemoteEndPoint}");
                    Send(c, CoopWire.EncodeHello(actor));
                    new Thread(() => ReadLoop(c)) { IsBackground = true, Name = "NrftwLocal coop relay actor " + actor }.Start();
                }
                catch (Exception e) { HookUtil.Log.LogError(L + $"accept: {e.GetType().Name}: {e.Message}"); }
            }
        }

        private void ReadLoop(Conn c)
        {
            try
            {
                using var r = new BinaryReader(c.Stream, System.Text.Encoding.UTF8, true);
                while (!_stopped)
                {
                    var f = CoopWire.Read(r);
                    if (f == null) break;
                    if (f.Type == CoopWire.Ping) { Send(c, CoopWire.EncodeTicks(CoopWire.Pong, f.Ticks)); continue; }
                    if (f.Type != CoopWire.Event) continue;
                    _in.Enqueue((c.Actor, f));
                }
            }
            catch (Exception e)
            {
                if (!_stopped) HookUtil.Log.LogWarning(L + $"actor {c.Actor}: reading interrupted ({e.GetType().Name}: {e.Message})");
            }
            _conns.TryRemove(c.Actor, out _);
            try { c.Tcp.Close(); } catch { }
            if (!_stopped)
            {
                HookUtil.Log.LogInfo(L + $"actor {c.Actor} disconnected");
                _in.Enqueue((c.Actor, new CoopWire.Frame { Type = FrameDisconnected }));
            }
        }

        private void Send(Conn c, byte[] frame)
        {
            try { lock (c.Lock) c.Stream.Write(frame, 0, frame.Length); }
            catch (Exception e) { HookUtil.Log.LogWarning(L + $"cannot send to actor {c.Actor} ({e.GetType().Name})"); }
        }

        private void SendTo(int actor, byte code, byte[] data, bool reliable)
        {
            if (_conns.TryGetValue(actor, out var c)) Send(c, CoopWire.EncodeEvent(code, data, reliable, 0, new[] { actor }));
        }

        /// <summary>To started actors only (a joiner gets the ticks only after its snapshot, then the history).</summary>
        private void Broadcast(byte code, byte[] data, bool reliable)
        {
            foreach (var c in _conns.Values) if (c.Started) Send(c, CoopWire.EncodeEvent(code, data, reliable, 0, new[] { c.Actor }));
        }

        private void MarkStarted(int actor)
        {
            if (_conns.TryGetValue(actor, out var c)) c.Started = true;
        }

        private bool IsStarted(int actor) => _conns.TryGetValue(actor, out var c) && c.Started;

        // =====================================================================================================
        // Q thread: protocol
        // =====================================================================================================

        private void WorkerMain()
        {
            IntPtr thread = IntPtr.Zero;
            try
            {
                thread = IL2CPP.il2cpp_thread_attach(IL2CPP.il2cpp_domain_get());
                // T-039b: a thread attached to IL2CPP is a "foreground" thread by default: on exit, the IL2CPP runtime waits for it
                // (T-039 host: Application.Quit without the process ending). Marked as background, and stopped by Coop.StopForQuit.
                string bg = "unknown";
                try { Il2CppSystem.Threading.Thread.CurrentThread.IsBackground = true; bg = "yes"; } catch (Exception e) { bg = "failed " + e.GetType().Name; }
                HookUtil.Log.LogInfo(L + $"Q thread attached to the IL2CPP domain (IL2CPP background thread: {bg})");
            }
            catch (Exception e)
            {
                HookUtil.Log.LogError(L + $"Q thread: cannot attach to IL2CPP ({e.GetType().Name}: {e.Message}): relay inactive");
                return;
            }
            int errors = 0;
            try
            {
                while (!_stopped)
                {
                    try
                    {
                        for (int i = 0; i < 512 && _in.TryDequeue(out var item); i++) Handle(item.actor, item.f);
                        if (_started && !_fakeStart) SendDueTicks();
                        if (_joiners.Count > 0) CheckSnapshotTimeout();
                        if (Now >= _nextSummary) { _nextSummary = Now + 10; Summary(); }
                    }
                    catch (Exception e)
                    {
                        if (++errors <= 20) HookUtil.Log.LogError(L + $"Q thread error: {e.GetType().Name}: {e.Message}");
                    }
                    Thread.Sleep(1);
                }
            }
            finally
            {
                try { if (thread != IntPtr.Zero) IL2CPP.il2cpp_thread_detach(thread); } catch { }
            }
        }

        private double Now => _clock.Elapsed.TotalSeconds;

        private void Count(int code)
        {
            _countByCode.TryGetValue(code, out int n);
            _countByCode[code] = n + 1;
        }

        private static string MoonName(int code) => code switch
        {
            0 => "Checksum", 1 => "FrameDump", 7 => "ChatMessage", 9 => "PlayerEnteredGameAfterInitialLoadingScreen",
            10 => "ClientUnreliableSaveBinaryBundle", 11 => "ClientSaveCycleInformation", 12 => "ClientSaveCycleFinishRequest",
            100 => "Quantum protocol", 101 => "Quantum simulation", 102 => "Quantum inputs", 103 => "Quantum delta inputs", _ => "?",
        };

        private void Handle(int actor, CoopWire.Frame f)
        {
            if (f.Type == FrameDisconnected) { OnActorGone(actor); return; }
            Count(f.Code);
            if (++_logged <= 40 || (f.Code != 102 && f.Code != 101 && f.Code != 0 && f.Code != 10 && _logged <= 400))
                HookUtil.Log.LogInfo(L + $"received actor={actor} code={f.Code} ({MoonName(f.Code)}) len={f.Data.Length} reliable={f.Reliable}" +
                                     ((f.Code == 100 || f.Code == 101) && f.Data.Length > 0 ? $" octet0=0x{f.Data[0]:X2}" : ""));
            switch (f.Code)
            {
                case 100:
                case 101: HandleProtocol(actor, f.Data); break;
                case 102: HandleInputs(actor, f.Data); break;
                case 0: HandleMoonChecksum(actor, f.Data); break;
                case 7: foreach (var c in _conns.Values) if (c.Actor != actor) Send(c, CoopWire.EncodeEvent(7, f.Data, true, actor, null)); break;
                case 10: HandleChunk(actor, f.Data); break;
                case 11: HandleCycleInfo(actor, f.Data); break;
                case 12: HandleFinishRequest(actor, f.Data); break;
                default: break; // 1 (FrameDump), 9 (PlayerEntered...): ignored (counted in the summary)
            }
        }

        private void OnActorGone(int actor)
        {
            for (int p = 0; p < _players.Length; p++)
            {
                if (_players[p] != null && _players[p].Actor == actor)
                {
                    HookUtil.Log.LogInfo(L + $"actor {actor} left: player {p} released (PlayerNotPresent from the next tick)");
                    _players[p] = null;
                }
            }
            if (_joiners.Remove(actor)) HookUtil.Log.LogWarning(L + $"actor {actor} left before its snapshot");
            if (_snapProvider == actor)
            {
                HookUtil.Log.LogWarning(L + $"the snapshot provider (actor {actor}) left: new request");
                _snapProvider = 0;
                _snapChunks.Clear();
                if (_joiners.Count > 0) RequestSnapshot("provider left");
            }
            int left = 0;
            foreach (var c in _conns.Values) if (c.Started) left++;
            HookUtil.Log.LogInfo(L + $"actor {actor} disconnected: started actors remaining={left}, players present={PresentPlayers()}");
        }

        private string DescribePlayers()
        {
            var parts = new List<string>();
            for (int i = 0; i < _players.Length; i++)
                if (_players[i] != null) parts.Add($"{i}=actor{_players[i].Actor}/slot{_players[i].Slot}{(_players[i].Present ? "" : "(waiting for RPC)")}");
            return parts.Count == 0 ? "none" : string.Join(" ", parts);
        }

        private int PresentPlayers()
        {
            int n = 0;
            foreach (var p in _players) if (p != null) n++;
            return n;
        }

        // ---------------- joining a running game: FrameSnapshotRequest (17) -> FrameSnapshot (13) -> joiner ----------------

        /// <summary>
        /// Snapshot provider ("designated provider"): the lowest started actor number that has a player present and
        /// is not itself waiting for a snapshot. OnProtocolFrameSnapshotRequest (0x70E1740) only answers if the session is
        /// running (state 2), through SendSnapshot (0x70E1A20): current verified frame in chunks of 49152 bytes.
        /// </summary>
        private int PickProvider()
        {
            int best = 0;
            foreach (var c in _conns.Values)
            {
                if (!c.Started || _joiners.Contains(c.Actor)) continue;
                bool hasPlayer = false;
                foreach (var p in _players) if (p != null && p.Actor == c.Actor && p.Present) { hasPlayer = true; break; }
                if (!hasPlayer) continue;
                if (best == 0 || c.Actor < best) best = c.Actor;
            }
            return best;
        }

        private void RequestSnapshot(string why)
        {
            int prov = PickProvider();
            if (prov == 0)
            {
                HookUtil.Log.LogError(L + $"snapshot requested ({why}) but no possible provider (no started actor with a player present): joiners waiting {string.Join(",", _joiners)}");
                return;
            }
            _snapProvider = prov;
            _snapRequestedAt = Now;
            _snapRequests++;
            _snapChunks.Clear();
            var req = new FrameSnapshotRequest();
            req.ReferenceTick = _nextTick - 1;
            byte[] data = Pack(req);
            SendTo(prov, 100, data, true);
            HookUtil.Log.LogInfo(L + $"FrameSnapshotRequest (17) sent to provider actor {prov} (ReferenceTick={req.ReferenceTick}, {data.Length} bytes, request no. {_snapRequests}, {why}); joiners: {string.Join(",", _joiners)}");
        }

        private void CheckSnapshotTimeout()
        {
            if (_snapProvider == 0) { if (Now - _snapRequestedAt > 2) { _snapRequestedAt = Now; RequestSnapshot("no provider for the previous request"); } return; }
            if (_snapChunks.Count == 0 && Now - _snapRequestedAt > 5)
            {
                if (_snapRequests >= 12)
                {
                    HookUtil.Log.LogError(L + $"no snapshot received after {_snapRequests} requests: joining abandoned for {string.Join(",", _joiners)}");
                    _joiners.Clear();
                    _snapProvider = 0;
                    return;
                }
                RequestSnapshot("no answer within 5 s (provider's session not running yet?)");
            }
        }

        private void OnFrameSnapshot(int actor, FrameSnapshot fs)
        {
            if (actor != _snapProvider || _joiners.Count == 0)
            {
                HookUtil.Log.LogWarning(L + $"unexpected FrameSnapshot from actor {actor} (provider={_snapProvider}, joiners={_joiners.Count}): ignored");
                return;
            }
            var ch = new SnapChunk { Tick = fs.Tick, TotalSize = fs.TotalSize, Last = fs.Last, Data = ToManaged(fs.Data) ?? Array.Empty<byte>() };
            if (_snapChunks.Count > 0 && _snapChunks[0].Tick != ch.Tick)
            {
                HookUtil.Log.LogWarning(L + $"FrameSnapshot: tick {ch.Tick} differs from the first chunk ({_snapChunks[0].Tick}): restarting from this chunk");
                _snapChunks.Clear();
            }
            _snapChunks.Add(ch);
            if (_snapChunks.Count == 1)
                HookUtil.Log.LogInfo(L + $"FrameSnapshot (13): first chunk from actor {actor}, tick={ch.Tick} total size={ch.TotalSize} bytes, {Now - _snapRequestedAt:0.00} s after the request");
            if (!ch.Last) return;

            int tick = ch.Tick;
            long got = 0;
            foreach (var c in _snapChunks) got += c.Data.Length;
            HookUtil.Log.LogInfo(L + $"FrameSnapshot complete: tick={tick}, {_snapChunks.Count} chunk(s), {got}/{ch.TotalSize} bytes; next tick to confirm {_nextTick}");
            if (got != ch.TotalSize) HookUtil.Log.LogWarning(L + "FrameSnapshot: received size differs from TotalSize (passed on as is)");
            int oldest = int.MaxValue;
            foreach (var k in _history.Keys) if (k < oldest) oldest = k;
            if (tick + 1 < _nextTick && (oldest == int.MaxValue || oldest > tick + 1))
                HookUtil.Log.LogError(L + $"history too short: ticks {tick + 1}..{_nextTick - 1} requested, oldest kept={oldest} (the joiner may not catch up)");

            foreach (int j in new List<int>(_joiners))
            {
                double serverTime = _startTick / (double)_fps + (Now - _startTime);
                var ss = new SimulationStart();
                ss.Reconnect = false;
                ss.ServerTime = serverTime;
                ss.WaitingForSnapshot = true;
                ss.RuntimeConfig = _rtcfg;
                ss.SessionConfig = _cfg;
                byte[] ssData = Pack(ss);
                SendTo(j, 100, ssData, true);
                int sent = 0;
                foreach (var c in _snapChunks)
                {
                    var m = new FrameSnapshot();
                    m.Tick = c.Tick;
                    m.TotalSize = c.TotalSize;
                    m.Last = c.Last;
                    m.Data = new Il2CppStructArray<byte>(c.Data);
                    SendTo(j, 100, Pack(m), true);
                    sent++;
                }
                // Inputs confirmed since the snapshot frame: the joiner restarts from the verified frame "tick"
                // (Reset 0x70E1770 -> DeterministicSession.Reset), then needs ticks tick+1 .. last sent.
                int replayed = 0, missing = 0;
                for (int t = tick + 1; t < _nextTick; t++)
                {
                    if (_history.TryGetValue(t, out var pkt)) { SendTo(j, 102, pkt, false); replayed++; }
                    else missing++;
                }
                _historyReplayed += replayed;
                MarkStarted(j);
                _joinsServed++;
                HookUtil.Log.LogInfo(L + $"actor {j} joining: SimulationStart(WaitingForSnapshot=True, ServerTime={serverTime:0.000}, host's configs, {ssData.Length} bytes), " +
                                     $"{sent} FrameSnapshot chunk(s) (tick {tick}), 102 history replayed: ticks {tick + 1}..{_nextTick - 1} ({replayed} packets, {missing} missing); actor started");
            }
            _joiners.Clear();
            _snapProvider = 0;
            _snapChunks.Clear();
        }

        /// <summary>Starts from scratch (StartRequest from a lone actor, for example the host reconnecting with no other actor).</summary>
        private void ResetSession(string why)
        {
            HookUtil.Log.LogWarning(L + $"relay session reset ({why})");
            _started = false;
            _players = Array.Empty<PlayerState>();
            _inputs.Clear();
            _history.Clear();
            _tickChecksums.Clear();
            _moonChecksums.Clear();
            _joiners.Clear();
            _snapProvider = 0;
            _snapChunks.Clear();
            foreach (var c in _conns.Values) c.Started = false;
        }

        // ---------------- Quantum messages 100 / 101 ----------------

        private void HandleProtocol(int actor, byte[] data)
        {
            _ser ??= new Serializer();
            var bs = new BitStream(new Il2CppStructArray<byte>(data), data.Length, 0);
            for (int guard = 0; guard < 64; guard++)
            {
                Message msg;
                if (!_ser.ReadNext(bs, out msg) || msg == null) break;
                var sr = msg.TryCast<StartRequest>();
                if (sr != null) { OnStartRequest(actor, sr); continue; }
                var tc = msg.TryCast<TickChecksum>();
                if (tc != null) { OnTickChecksum(actor, tc.Tick, tc.Checksum); continue; }
                var rt = msg.TryCast<RttUpdate>();
                if (rt != null) { _rtt[actor] = rt.Rtt; if (++_rttUpdates <= 3) HookUtil.Log.LogInfo(L + $"RttUpdate actor={actor} rtt={rt.Rtt} ms"); continue; }
                var ap = msg.TryCast<AddPlayer>();
                if (ap != null) { OnAddPlayer(actor, ap.PlayerSlot, ap.Data); continue; }
                var rp = msg.TryCast<RemovePlayer>();
                if (rp != null) { OnRemovePlayer(actor, rp.PlayerSlot); continue; }
                var cm = msg.TryCast<Command>();
                if (cm != null) { OnCommand(actor, cm.PlayerSlot, cm.PredictedTick, cm.Data); continue; }
                var fs = msg.TryCast<FrameSnapshot>();
                if (fs != null) { OnFrameSnapshot(actor, fs); continue; }
                string tn = "?";
                try { tn = msg.GetIl2CppType().Name; } catch { }
                _otherMessages.TryGetValue(tn, out int n);
                _otherMessages[tn] = n + 1;
                if (n < 3) HookUtil.Log.LogInfo(L + $"Quantum message {tn} from actor {actor}: ignored (outside lot L2)");
            }
        }

        private void OnStartRequest(int actor, StartRequest sr)
        {
            HookUtil.Log.LogInfo(L + $"StartRequest actor={actor} (InitialTick={sr.InitialTick}, ProtocolVersion={sr.ProtocolVersion}, " +
                                 $"RuntimeConfig={(sr.RuntimeConfig == null ? "null" : sr.RuntimeConfig.Length + " bytes")}, Id={(string.IsNullOrEmpty(sr.Id) ? "empty" : "<masked>")})");
            if (_started)
            {
                // T-039: joining a running game, or a new attempt (second StartRequest after a client-side delay, T-038).
                bool hadPlayer = false;
                for (int i = 0; i < _players.Length; i++)
                {
                    if (_players[i] != null && _players[i].Actor == actor)
                    {
                        HookUtil.Log.LogWarning(L + $"StartRequest from actor {actor}, which already had player {i}: reconnection, player {i} released (PlayerNotPresent)");
                        _players[i] = null;
                        hadPlayer = true;
                    }
                }
                if (_conns.TryGetValue(actor, out var rc)) rc.Started = false;
                int others = 0;
                foreach (var c in _conns.Values) if (c.Actor != actor && c.Started) others++;
                if (others == 0)
                {
                    // Nobody can provide a snapshot: the session restarts from this StartRequest (a lone host that reconnects).
                    ResetSession($"StartRequest from actor {actor}{(hadPlayer ? " (reconnection)" : "")} with no other started actor");
                }
                else
                {
                    bool pending = _joiners.Count > 0 && _snapProvider != 0;
                    _joiners.Add(actor);
                    HookUtil.Log.LogInfo(L + $"StartRequest from actor {actor} during the game (server tick ≈ {_nextTick}): joining by snapshot" +
                                         (pending ? $" (request already pending with actor {_snapProvider})" : ""));
                    if (!pending) RequestSnapshot($"actor {actor} joining");
                    return;
                }
            }
            var cfg = sr.SessionConfig;
            if (cfg == null) { HookUtil.Log.LogError(L + "StartRequest without SessionConfig: not started"); return; }
            _playerCount = cfg.PlayerCount;
            _fps = cfg.UpdateFPS;
            _rollback = cfg.RollbackWindow;
            _inputSize = cfg.InputFixedSize;
            _hardTol = cfg.InputHardTolerance;
            _deltaCompression = cfg.InputDeltaCompression;
            _checksumInterval = cfg.ChecksumInterval;
            HookUtil.Log.LogInfo(L + $"SessionConfig: PlayerCount={_playerCount} UpdateFPS={_fps} RollbackWindow={_rollback} InputFixedSize={_inputSize} " +
                                 $"InputHardTolerance={_hardTol} InputRedundancy={cfg.InputRedundancy} InputRepeatMaxDistance={cfg.InputRepeatMaxDistance} " +
                                 $"InputDelayMin={cfg.InputDelayMin} InputDelayMax={cfg.InputDelayMax} InputDelayPingStart={cfg.InputDelayPingStart} " +
                                 $"InputDeltaCompression={_deltaCompression} LockstepSimulation={cfg.LockstepSimulation} ChecksumInterval={_checksumInterval} " +
                                 $"SessionStartTimeout={cfg.SessionStartTimeout} TimeCorrectionRate={cfg.TimeCorrectionRate} MinTimeCorrectionFrames={cfg.MinTimeCorrectionFrames} " +
                                 $"MinOffsetCorrectionDiff={cfg.MinOffsetCorrectionDiff} TimeScaleMin={cfg.TimeScaleMin} TimeScalePingMin={cfg.TimeScalePingMin} TimeScalePingMax={cfg.TimeScalePingMax}");
            if (_fps <= 0 || _playerCount <= 0 || _playerCount > 64 || _inputSize < 0 || _inputSize > 1023)
            {
                HookUtil.Log.LogError(L + "SessionConfig outside the supported limits (UpdateFPS>0, 1<=PlayerCount<=64, 0<=InputFixedSize<=1023): not started");
                return;
            }
            if (_deltaCompression && !_allowDelta)
            {
                // OnProtocolSimulationStart (DeterministicSession, ISIL l.71-72) copies SimulationStart.SessionConfig into the session:
                // the server's config is authoritative. Without delta compression: full 102 inputs both ways, no RawInputCache.
                cfg.InputDeltaCompression = false;
                _deltaCompression = false;
                HookUtil.Log.LogInfo(L + "InputDeltaCompression=true requested by the client: sent back as false in SimulationStart (LocalCoopRelayInputDelta=false), full inputs 102");
            }
            else if (_deltaCompression)
                HookUtil.Log.LogWarning(L + "InputDeltaCompression=true kept (LocalCoopRelayInputDelta=true): 103 output through ComputeDelta; delta inputs from the clients not decoded (replaced)");
            _startTick = sr.InitialTick != 0 ? sr.InitialTick : _rollback;
            _tol = Math.Max(2, Math.Min(10, _hardTol));
            _players = new PlayerState[_playerCount];
            _started = true;
            _startActor = actor;
            _startTime = Now;
            _nextTick = _startTick;
            _cfg = cfg;
            _rtcfg = sr.RuntimeConfig;
            MarkStarted(actor);

            var ss = new SimulationStart();
            ss.Reconnect = false;
            ss.ServerTime = _startTick / (double)_fps;
            ss.WaitingForSnapshot = false;
            ss.RuntimeConfig = sr.RuntimeConfig;
            ss.SessionConfig = sr.SessionConfig;
            byte[] data = Pack(ss);
            SendTo(actor, 100, data, true);
            HookUtil.Log.LogInfo(L + $"SimulationStart sent to actor {actor}: {data.Length} bytes, byte0=0x{(data.Length > 0 ? data[0] : 0):X2}, ServerTime={ss.ServerTime:0.000} " +
                                 $"(start tick {_startTick}), WaitingForSnapshot=False, configs taken from the StartRequest. " +
                                 (_fakeStart ? "Fake relay: no tick loop." : $"Tick loop: {_fps} Hz, confirmation at server tick - {_tol}."));
        }

        private byte[] Pack(Message m)
        {
            var q = new Il2CppSystem.Collections.Generic.Queue<Message>();
            q.Enqueue(m);
            var outArr = new Il2CppStructArray<byte>(0x64000 / 8);
            var outBs = new BitStream(outArr);
            _ser.PackMessages(outBs, q);
            return CopyOut(outArr, outBs.BytesRequired);
        }

        private static unsafe byte[] CopyOut(Il2CppStructArray<byte> arr, int n)
        {
            if (n <= 0) return Array.Empty<byte>();
            if (n > arr.Length) n = arr.Length;
            var b = new byte[n];
            Marshal.Copy((IntPtr)((byte*)arr.Pointer + 0x20), b, 0, n);
            return b;
        }

        private static byte[] ToManaged(Il2CppStructArray<byte> a)
        {
            if (a == null) return null;
            return CopyOut(a, a.Length);
        }

        private void OnAddPlayer(int actor, int slot, Il2CppStructArray<byte> data)
        {
            byte[] d = ToManaged(data) ?? Array.Empty<byte>();
            if (!_started) { HookUtil.Log.LogWarning(L + $"AddPlayer actor={actor} slot={slot} before the start: ignored"); return; }
            int p = -1;
            for (int i = 0; i < _players.Length; i++) if (_players[i] != null && _players[i].Actor == actor && _players[i].Slot == slot) { p = i; break; }
            if (p >= 0) { HookUtil.Log.LogWarning(L + $"AddPlayer actor={actor} slot={slot}: already player {p}, ignored"); return; }
            for (int i = 0; i < _players.Length; i++) if (_players[i] == null) { p = i; break; }
            if (p < 0)
            {
                HookUtil.Log.LogWarning(L + $"AddPlayer actor={actor} slot={slot}: room full, AddPlayerFailed");
                var f = new AddPlayerFailed();
                f.PlayerSlot = slot;
                f.Message = "local relay full";
                SendTo(actor, 100, Pack(f), true);
                return;
            }
            // Join RPC read by Frame.UpdatePlayerData (0x5976FD0): [int32 actorNumber][int32 playerSlot][RuntimePlayer]; UpdatePlayerData tests "test al,8 ; jne ignore" (raw disassembly): the RPC is read only WITHOUT Command, on a verified frame.
            var rpc = new byte[8 + d.Length];
            BitConverter.TryWriteBytes(new Span<byte>(rpc, 0, 4), actor);
            BitConverter.TryWriteBytes(new Span<byte>(rpc, 4, 4), slot);
            Buffer.BlockCopy(d, 0, rpc, 8, d.Length);
            _players[p] = new PlayerState { Actor = actor, Slot = slot, PendingRpc = rpc };
            HookUtil.Log.LogInfo(L + $"AddPlayer actor={actor} slot={slot} RuntimePlayer={d.Length} bytes: player {p} (PlayerRef {p + 1}), joining RPC of {rpc.Length} bytes at the next confirmed tick (≥ {_nextTick})");
        }

        /// <summary>
        /// Command (14, C→S: PlayerSlot, PredictedTick, Data), T-038b. The Quantum server injects it back into the player's confirmed input:
        /// Rpc = Data and Flags |= Command (8). On the client, DeterministicFrameInput.DeserializeCommands (0x70D4EA0, raw asm:
        /// "test byte [Flags+p],8 ; je", then Rpcs[p] not null → DeterministicCommandSerializer.TryDecodeCommand) turns it into the
        /// player's command for that tick; Assign (0x70D51C0) copies Rpc and Flags unconditionally. One command per tick and per player
        /// (queue), at the first unconfirmed tick ≥ PredictedTick.
        /// </summary>
        private void OnCommand(int actor, int slot, int predictedTick, Il2CppStructArray<byte> data)
        {
            byte[] d = ToManaged(data);
            _commandsRecv++;
            int p = FindPlayer(actor, slot);
            if (p < 0 || d == null || d.Length == 0 || !_started)
            {
                _commandsDropped++;
                if (_commandsDropped <= 5) HookUtil.Log.LogWarning(L + $"Command actor={actor} slot={slot} predicted tick={predictedTick} {(d == null ? 0 : d.Length)} bytes: unknown player or empty, ignored");
                return;
            }
            int tick = predictedTick;
            if (tick < _nextTick || tick > _nextTick + 4 * Math.Max(_fps, 1)) tick = _nextTick;
            _players[p].Commands.Enqueue((tick, d));
            if (_commandsRecv <= 10 || _commandsRecv % 100 == 0)
                HookUtil.Log.LogInfo(L + $"Command no. {_commandsRecv} actor={actor} slot={slot} -> player {p}, predicted tick={predictedTick}, {d.Length} bytes, " +
                                     $"inserted at tick ≥ {tick} (next to confirm {_nextTick}, queue {_players[p].Commands.Count})");
        }

        private void OnRemovePlayer(int actor, int slot)
        {
            // T-040: the RemovePlayer sent by the game itself (Session.Tick step 1, after the disconnection
            // save) carries PlayerSlot = -1, meaning "all the local players of this actor".
            bool any = false;
            for (int i = 0; i < _players.Length; i++)
            {
                if (_players[i] != null && _players[i].Actor == actor && (slot < 0 || _players[i].Slot == slot))
                {
                    HookUtil.Log.LogInfo(L + $"RemovePlayer actor={actor} slot={slot}: player {i} released (PlayerNotPresent from the next tick)");
                    _players[i] = null;
                    any = true;
                    if (slot >= 0) return;
                }
            }
            if (!any) HookUtil.Log.LogWarning(L + $"RemovePlayer actor={actor} slot={slot}: unknown player");
        }

        private void OnTickChecksum(int actor, int tick, ulong checksum)
        {
            _tickChecksumCount++;
            _lastChecksumTick = tick;
            if (_tickChecksumCount <= 3) HookUtil.Log.LogInfo(L + $"TickChecksum actor={actor} tick={tick} (log; compared between actors)");
            CompareChecksum(_tickChecksums, actor, tick, checksum, "TickChecksum", ref _tickChecksumMismatch);
        }

        private void HandleMoonChecksum(int actor, byte[] d)
        {
            if (d.Length < 12) return;
            _moonChecksumCount++;
            if (_moonChecksumCount <= 3 || _moonChecksumCount % 50 == 0)
                HookUtil.Log.LogInfo(L + $"Moon checksum no. {_moonChecksumCount} actor={actor} tick={BitConverter.ToInt32(d, 0)} (next tick to confirm {_nextTick})");
            int cmp = CompareChecksum(_moonChecksums, actor, BitConverter.ToInt32(d, 0), BitConverter.ToUInt64(d, 4), "Checksum Moon (0)", ref _moonChecksumMismatch);
            if (cmp > 0 && ++_moonChecksumCompared <= 3)
                HookUtil.Log.LogInfo(L + $"Moon checksum tick={BitConverter.ToInt32(d, 0)} compared between actors (actor {actor} against {cmp} other(s)): comparison no. {_moonChecksumCompared}");
            else if (cmp > 0 && _moonChecksumCompared % 500 == 0)
                HookUtil.Log.LogInfo(L + $"Moon checksum: {_moonChecksumCompared} comparisons between actors, mismatches {_moonChecksumMismatch}");
        }

        private int CompareChecksum(Dictionary<int, Dictionary<int, ulong>> store, int actor, int tick, ulong value, string what, ref long mismatches)
        {
            if (!store.TryGetValue(tick, out var byActor)) { byActor = new Dictionary<int, ulong>(); store[tick] = byActor; }
            int compared = 0;
            foreach (var kv in byActor)
            {
                if (kv.Key == actor) continue;
                compared++;
                if (kv.Value != value)
                {
                    mismatches++;
                    if (mismatches <= 20) HookUtil.Log.LogError(L + $"MISMATCH {what} tick={tick}: actor {kv.Key} != actor {actor} (logged, session kept)");
                }
            }
            byActor[actor] = value;
            if (store.Count > 256)
            {
                int min = int.MaxValue;
                foreach (var k in store.Keys) if (k < min) min = k;
                store.Remove(min);
            }
            return compared;
        }

        // ---------------- 102 inputs from the clients ----------------

        private void HandleInputs(int actor, byte[] data)
        {
            if (!_started || _fakeStart) return;
            if (_deltaCompression)
            {
                // DeltaCompressInput (0x70D81C0): [PlayerIndex 8][Tick 32][reference tick 32][Flags 8][1 bit][words 16][Pack(input, reference)];
                // the reference comes from the client's verified frame: decoding not implemented (next lot), inputs replaced.
                if (_inputsUnknown++ == 0)
                    HookUtil.Log.LogWarning(L + $"first 102 input in delta mode from actor {actor} ({data.Length} bytes): not decoded, inputs replaced (Flags 5)");
                return;
            }
            _ser ??= new Serializer();
            var list = new List<DeterministicTickInput>();
            try
            {
                var bs = new BitStream(new Il2CppStructArray<byte>(data), data.Length, 0);
                bs.Writing = false;
                // Experimental Quantum 3: QueueLocalInput writes each input via SimpleSerialize(ser, bs, _inputSize, ignoreRpc=true, includeHeader=true)
                // Layout: PlayerIndex(8) + Tick(32) + Data(_inputSize*8) + RpcFlag(1) + Flags(8) = 49 + 8*_inputSize bits.
                int inputBits = 8 + 32 + _inputSize * 8 + 1 + 8;
                int totalBits = data.Length * 8;
                while (bs.Position + inputBits <= totalBits)
                {
                    var inp = new DeterministicTickInput();
                    inp.SimpleSerialize(_ser, bs, _inputSize, true, true);
                    list.Add(inp);
                }
            }
            catch (Exception e)
            {
                if (++_inputDecodeErrors <= 10) HookUtil.Log.LogError(L + $"102 inputs from actor {actor} ({data.Length} bytes): cannot decode ({e.GetType().Name}: {e.Message})");
                return;
            }
            int n = list.Count;
            for (int i = 0; i < n; i++)
            {
                var inp = list[i];
                if (inp == null) continue;
                int slot = inp.PlayerIndex, tick = inp.Tick;
                int p = FindPlayer(actor, slot);
                if (_inputsRecv == 0 && _inputsUnknown == 0)
                    HookUtil.Log.LogInfo(L + $"first 102 input: actor={actor} PlayerIndex={slot} -> player {p}, tick={tick} (next tick to confirm {_nextTick}), " +
                                         $"DataLength={inp.DataLength} Rpc={(inp.Rpc == null ? "null" : inp.Rpc.Length + " bytes")} Flags={(int)inp.Flags}, {n} input(s) in the packet");
                if (p < 0) { _inputsUnknown++; continue; }
                if (tick < _nextTick) { _inputsLate++; continue; }
                if (tick > _nextTick + 4 * Math.Max(_fps, 1)) { _inputsUnknown++; continue; }
                if (!_inputs.TryGetValue(tick, out var set)) { set = new InputRec[_playerCount]; _inputs[tick] = set; }
                if (set[p] == null)
                {
                    _inputsRecv++;
                    _inputsByActor.TryGetValue(actor, out long na);
                    _inputsByActor[actor] = na + 1;
                    if (na == 0) HookUtil.Log.LogInfo(L + $"first 102 input from actor {actor}: player {p}, tick {tick}");
                }
                set[p] = new InputRec { Data = ToManaged(inp.DataArray), Rpc = inp.Rpc == null || inp.Rpc.Length == 0 ? null : ToManaged(inp.Rpc), Flags = (byte)inp.Flags };
            }
        }

        private int FindPlayer(int actor, int slot)
        {
            for (int i = 0; i < _players.Length; i++) if (_players[i] != null && _players[i].Actor == actor && _players[i].Slot == slot) return i;
            if (slot >= 0 && slot < _players.Length && _players[slot] != null && _players[slot].Actor == actor) return slot;
            return -1;
        }

        // ---------------- tick loop: 102 packets from the server ----------------

        private void SendDueTicks()
        {
            if (_deltaFailed) return;
            double elapsed = Now - _startTime;
            int serverTick = _startTick + (int)Math.Floor(elapsed * _fps);
            int upTo = serverTick - _tol;
            if (upTo < _nextTick) return;
            int count = Math.Min(upTo - _nextTick + 1, 16);
            double serverTime = _startTick / (double)_fps + elapsed;
            int maxPing = 0;
            foreach (var v in _rtt.Values) if (v > maxPing) maxPing = v;
            var header = new DeterministicTickInputEncodeHeader
            {
                MaxPing = maxPing,
                PlayerCount = _playerCount,
                InputFixedSize = _inputSize,
                ServerTime = serverTime,
                ServerTimeScale = 1.0,
            };

            var ticks = new List<DeterministicTickInput[]>(count);
            int rpcBytes = 0;
            bool join = false;
            for (int k = 0; k < count; k++)
            {
                int t = _nextTick + k;
                _inputs.TryGetValue(t, out var recs);
                var set = new DeterministicTickInput[_playerCount];
                for (int p = 0; p < _playerCount; p++)
                {
                    var inp = new DeterministicTickInput();
                    inp.Tick = t;
                    inp.PlayerIndex = p;
                    var pl = _players[p];
                    if (pl == null)
                    {
                        inp.Flags = (DeterministicInputFlags)3; // Repeatable | PlayerNotPresent: encoded on 1 bit
                        inp.DataLength = 0;
                        inp.Rpc = null;
                        inp.DataArray = null;
                    }
                    else if (pl.PendingRpc != null)
                    {
                        inp.Flags = 0; // no Command: otherwise UpdatePlayerData ignores the RPC (raw disassembly; the ISIL had the test inverted, attempt 3)
                        inp.DataArray = new Il2CppStructArray<byte>(Math.Max(1, _inputSize));
                        inp.DataLength = _inputSize;
                        inp.Rpc = new Il2CppStructArray<byte>(pl.PendingRpc);
                        rpcBytes += pl.PendingRpc.Length;
                        HookUtil.Log.LogInfo(L + $"tick {t}: joining RPC of player {p} (actor {pl.Actor}, slot {pl.Slot}) inserted");
                        pl.PendingRpc = null;
                        pl.Present = true;
                        pl.JoinTick = t;
                        join = true;
                    }
                    else
                    {
                        var rec = recs?[p];
                        byte[] d;
                        if (rec != null)
                        {
                            d = rec.Data;
                            inp.Flags = (DeterministicInputFlags)rec.Flags;
                            if (rec.Rpc != null) { inp.Rpc = new Il2CppStructArray<byte>(rec.Rpc); rpcBytes += rec.Rpc.Length; }
                            pl.Last = d;
                        }
                        else
                        {
                            d = pl.Last;
                            inp.Flags = (DeterministicInputFlags)5; // Repeatable | ReplacedByServer
                            _inputsReplaced++;
                        }
                        inp.DataArray = Fit(d, _inputSize);
                        inp.DataLength = _inputSize;
                        if (inp.Rpc == null && pl.Commands.Count > 0 && pl.Commands.Peek().tick <= t)
                        {
                            var c = pl.Commands.Dequeue();
                            inp.Rpc = new Il2CppStructArray<byte>(c.data);
                            inp.Flags = (DeterministicInputFlags)((int)inp.Flags | 8); // Command
                            rpcBytes += c.data.Length;
                            _commandsSent++;
                            if (_commandsSent <= 10)
                                HookUtil.Log.LogInfo(L + $"tick {t}: Command of player {p} inserted ({c.data.Length} bytes, flags {(int)inp.Flags}, target tick {c.tick})");
                        }
                    }
                    set[p] = inp;
                }
                ticks.Add(set);
                _inputs.Remove(t);
            }

            if (_deltaCompression)
            {
                SendDeltaTicks(ticks, header, count, rpcBytes, serverTick, serverTime, join);
                return;
            }

            // ONE tick block per 102 packet (T-038b). DeterministicTickInputDecoder.Decode (0x70E8770, raw disassembly) reads the RPCs
            // of a block with "xor edi,edi" then result.get_Item(edi++): the index restarts at 0 in the packet's CUMULATIVE list. With
            // several blocks, the RPC of block k (even empty) is written into the input of block 0: the join RPC of tick 227 was
            // overwritten by the empty RPC of tick 228 (T-038, attempt 4). The Quantum server only sends one tick per packet.
            ulong mask = _playerCount >= 64 ? ulong.MaxValue : (1UL << _playerCount) - 1;
            for (int k = 0; k < count; k++)
            {
                var set = ticks[k];
                int setRpc = 0;
                foreach (var i in set) if (i.Rpc != null) setRpc += i.Rpc.Length;
                var arr = new Il2CppStructArray<byte>(64 + _playerCount * (_inputSize + 24) + 16 + setRpc);
                var bs = new BitStream(arr);
                bs.Writing = true;
                header.Serialize(bs);
                int r = bs.Position & 7;
                if (r != 0) bs.InternalWriteByte(0, 8 - r);
                bs.WriteUInt((uint)(_nextTick + k), 32);
                bs.WriteBool(true);                         // complete tick
                ulong m = mask;
                bs.Serialize(ref m, _playerCount);
                for (int p = 0; p < _playerCount; p++) set[p].SerializeForDecoder(_ser, bs, header);
                for (int p = 0; p < _playerCount; p++) set[p].SerializeForDecoderRPC(_ser, bs, header);
                byte[] packet = CopyOut(arr, bs.BytesRequired);
                Broadcast(102, packet, false);
                _history[_nextTick + k] = packet;
                _history.Remove(_nextTick + k - HistoryTicks);
                _packets++;
                _ticksSent++;
                bool joinHere = setRpc > 0 && (join || _commandsSent <= 3);
                if (_selfChecks < 2 || joinHere) SelfCheck(packet, _nextTick + k, 1, joinHere);
                if (_packets == 1)
                    HookUtil.Log.LogInfo(L + $"first 102 packet: tick {_nextTick + k} (one tick per packet), {packet.Length} bytes, ServerTime={serverTime:0.000}, server tick={serverTick}");
            }
            if (count > 1 && ++_multiTickSends <= 5)
                HookUtil.Log.LogInfo(L + $"catching up: {count} ticks ({_nextTick}..{_nextTick + count - 1}) sent in {count} separate 102 packets");
            _nextTick += count;
        }

        private int _multiTickSends;

        /// <summary>
        /// Delta compression (InputDeltaCompression=true): one 103 event per tick, like LocalInputProvider.ComputeDelta (0x70E9230):
        /// raw blob = header + one 102 block, byte-aligned then padded to a multiple of 4 bytes, then
        /// DeterministicDeltaCompression.ComputeDelta (0x70D36D0): [tick 32][words 16][Pack(current, shared)].
        /// The client (HandleInputDeltaEvent 0x70D8E20) requires consecutive ticks.
        /// </summary>
        private void SendDeltaTicks(List<DeterministicTickInput[]> ticks, DeterministicTickInputEncodeHeader header, int count, int rpcBytes, int serverTick, double serverTime, bool join)
        {
            _dc ??= new DeterministicDeltaCompression();
            ulong mask = _playerCount >= 64 ? ulong.MaxValue : (1UL << _playerCount) - 1;
            int total = 0;
            for (int k = 0; k < count; k++)
            {
                int t = _nextTick + k;
                var set = ticks[k];
                int setRpc = 0;
                foreach (var i in set) if (i.Rpc != null) setRpc += i.Rpc.Length;
                int cap = 64 + _playerCount * (_inputSize + 24) + 16 + setRpc + 8;
                var arr = new Il2CppStructArray<byte>(cap);
                var bs = new BitStream(arr);
                bs.Writing = true;
                header.Serialize(bs);
                int r = bs.Position & 7;
                if (r != 0) bs.InternalWriteByte(0, 8 - r);
                bs.WriteUInt((uint)t, 32);
                bs.WriteBool(true);
                ulong m = mask;
                bs.Serialize(ref m, _playerCount);
                for (int p = 0; p < _playerCount; p++) set[p].SerializeForDecoder(_ser, bs, header);
                int rawInputLength = (bs.Position + 7) >> 3;
                for (int p = 0; p < _playerCount; p++) set[p].SerializeForDecoderRPC(_ser, bs, header);
                r = bs.Position & 7;
                if (r != 0) bs.InternalWriteByte(0, 8 - r);
                int len = bs.Position >> 3;
                while ((len & 3) != 0) { bs.InternalWriteByte(0, 8); len++; }
                int maxRawBytes = (_dc._currentInputSet != null ? _dc._currentInputSet.Length : 1024) * 4;
                if (len > maxRawBytes)
                {
                    HookUtil.Log.LogError(L + $"tick {t}: raw blob of {len} bytes > delta buffer ({maxRawBytes} bytes): tick not sent");
                    return;
                }
                byte[] delta;
                try
                {
                    int deltaLen = 0;
                    var res = _dc.ComputeDeltaNonAlloc(arr, 0, len, t, rawInputLength, out deltaLen);
                    delta = CopyOut(res, deltaLen);
                }
                catch (Exception e)
                {
                    HookUtil.Log.LogError(L + $"tick {t}: ComputeDelta failed ({e.GetType().Name}: {e.Message}): loop stopped");
                    _deltaFailed = true;
                    return;
                }
                Broadcast(103, delta, false);
                total += delta.Length;
                _ticksSent++;
                if (_deltaChecks < 3 || join) DeltaSelfCheck(CopyOut(arr, len), delta, t, join);
                _nextTick = t + 1;
            }
            _packets++;
            if (_packets == 1)
                HookUtil.Log.LogInfo(L + $"first 103 events: ticks {_nextTick - count}..{_nextTick - 1}, {total} bytes in total, ServerTime={serverTime:0.000}, server tick={serverTick}");
        }

        private bool _deltaFailed;
        private int[] _mirror;

        /// <summary>Replays on the relay what HandleInputDeltaEvent does: reads tick and words, Unpack on a mirror copy of the shared state, compares with the raw blob.</summary>
        private void DeltaSelfCheck(byte[] raw, byte[] delta, int tick, bool join)
        {
            _deltaChecks++;
            try
            {
                int rawBufLen = _dc?._currentInputSet != null ? _dc._currentInputSet.Length : 1024;
                _mirror ??= new int[rawBufLen];
                var bs = new BitStream(new Il2CppStructArray<byte>(delta), delta.Length, 0);
                int t = (int)bs.ReadUInt(32);
                int lo = bs.InternalReadByte(8), hi = bs.InternalReadByte(8);
                int words = lo | (hi << 8);
                var target = new Il2CppStructArray<int>(_mirror);
                new DeltaCompressorDefault().Unpack(target, words, bs);
                for (int i = 0; i < _mirror.Length; i++) _mirror[i] = target[i];
                int rawWords = raw.Length / 4;
                int diff = 0;
                for (int i = 0; i < rawWords; i++) if (_mirror[i] != BitConverter.ToInt32(raw, i * 4)) diff++;
                HookUtil.Log.LogInfo(L + $"self-check 103: tick read {t} (expected {tick}), words={words}, raw blob {raw.Length} bytes, delta {delta.Length} bytes, " +
                                     $"different words after Unpack={diff}{(join ? " (joining tick)" : "")}");
                if (_deltaChecks <= 1 || join) SelfCheck(raw, tick, 1, join);
            }
            catch (Exception e)
            {
                HookUtil.Log.LogError(L + $"self-check 103: failed ({e.GetType().Name}: {e.Message})");
            }
        }

        private static Il2CppStructArray<byte> Fit(byte[] d, int size)
        {
            var b = new byte[Math.Max(1, size)];
            if (d != null) Buffer.BlockCopy(d, 0, b, 0, Math.Min(d.Length, size));
            return new Il2CppStructArray<byte>(b);
        }

        /// <summary>
        /// Reads back a sent 102 packet with the same game functions in read mode and logs the result. The read-back reproduces
        /// Decode's real indexing: the RPC loop of each block restarts from input 0 of the cumulative list.
        /// </summary>
        private void SelfCheck(byte[] packet, int firstTick, int count, bool join)
        {
            _selfChecks++;
            try
            {
                var bs = new BitStream(new Il2CppStructArray<byte>(packet), packet.Length, 0);
                var h = new DeterministicTickInputEncodeHeader();
                h.Serialize(bs);
                var parts = new List<string>();
                int blocks = 0;
                var all = new List<DeterministicTickInput>();   // cumulative list, like `result` in Decode
                while (bs.Position + 32 <= packet.Length * 8 && blocks < count)
                {
                    int r = bs.Position & 7;
                    if (r != 0) bs.Position += 8 - r;
                    int tick = (int)bs.ReadUInt(32);
                    bool complete = bs.ReadBool();
                    ulong m = 0;
                    bs.Serialize(ref m, h.PlayerCount);
                    int first = all.Count, present = 0;
                    for (int p = 0; p < h.PlayerCount; p++)
                    {
                        if ((m & (1UL << p)) == 0) continue;
                        var inp = new DeterministicTickInput();
                        inp.SerializeForDecoder(_ser, bs, h);
                        all.Add(inp);
                        present++;
                    }
                    for (int j = 0; j < present; j++)
                    {
                        var inp = all[j];   // Decode: the index restarts at 0 (raw disassembly, see SendDueTicks)
                        if ((int)inp.Flags == 3 && inp.DataLength == 0 && inp.Rpc == null) continue;
                        inp.SerializeForDecoderRPC(_ser, bs, h);
                    }
                    var desc = new List<string>();
                    for (int j = first; j < all.Count; j++)
                    {
                        var inp = all[j];
                        desc.Add($"f{(int)inp.Flags}/d{(inp.DataArray == null ? 0 : inp.DataArray.Length)}/r{(inp.Rpc == null ? 0 : inp.Rpc.Length)}");
                    }
                    if (blocks < 2 || join) parts.Add($"tick {tick} complet={complete} masque=0x{m:X} [{string.Join(" ", desc)}]");
                    blocks++;
                }
                HookUtil.Log.LogInfo(L + $"self-check 102: header MaxPing={h.MaxPing} ServerTime={h.ServerTime:0.000} TimeScale={h.ServerTimeScale} PlayerCount={h.PlayerCount} " +
                                     $"InputFixedSize={h.InputFixedSize}; {blocks}/{count} block(s) read back (expected from {firstTick}): {string.Join("; ", parts)}");
            }
            catch (Exception e)
            {
                HookUtil.Log.LogError(L + $"self-check 102: cannot read back ({e.GetType().Name}: {e.Message})");
            }
        }

        // ---------------- save cycles (ProtocolQ3 10, 11, 12 -> 13, 8) ----------------

        private void HandleCycleInfo(int actor, byte[] d)
        {
            int idx = d.Length >= 4 ? BitConverter.ToInt32(d, 0) : -1;
            // T-039: each participant sends its SaveCycleInformation (checksums of all the participants); we compare
            // the bytes between actors for the same index (identical = the clients agree on the saved content).
            if (!_cycleInfos.TryGetValue(idx, out var infos)) { infos = new Dictionary<int, byte[]>(); _cycleInfos[idx] = infos; }
            string cmp = "";
            foreach (var kv in infos)
                if (kv.Key != actor) cmp += $"; compared with actor {kv.Key}: {(Same(kv.Value, d) ? "identical" : "DIFFERENT")}";
            infos[actor] = d;
            if (_cycleInfos.Count > 64) { int min = int.MaxValue; foreach (var k in _cycleInfos.Keys) if (k < min) min = k; _cycleInfos.Remove(min); }
            if (_finishedCycles.TryGetValue(idx, out int sentCount))
            {
                // Late participant: the cycle is already validated; it also gets its BackendSaveResult.
                byte[] bsr = EncodeBackendSaveResult(idx, true, DateTime.UtcNow.Ticks, out _);
                SendTo(actor, 8, bsr, true);
                _finishedCycles[idx] = sentCount + 1;
                HookUtil.Log.LogInfo(L + $"save cycle: SaveCycleInformation (11) actor={actor} {d.Length} bytes, index read={idx}, cycle already validated: BackendSaveResult (8) sent to this late participant{cmp}");
                return;
            }
            if (!_cycleParticipants.TryGetValue(idx, out var set)) { set = new HashSet<int>(); _cycleParticipants[idx] = set; }
            set.Add(actor);
            HookUtil.Log.LogInfo(L + $"save cycle: SaveCycleInformation (11) actor={actor} {d.Length} bytes, index read={idx}{cmp}");
        }

        private void HandleChunk(int actor, byte[] d)
        {
            if (d.Length < 12) return;
            int id = BitConverter.ToInt32(d, 0);
            uint len = BitConverter.ToUInt32(d, 4), num = BitConverter.ToUInt32(d, 8);
            if (len == 0 || len > 100000 || num >= len)
            {
                HookUtil.Log.LogWarning(L + $"invalid chunk (10) actor={actor} id={id} n={num}/{len}");
                return;
            }
            if (!_chunkSets.TryGetValue(id, out var cs) || cs.Count != len)
            {
                cs = new ChunkSet { MessageId = id, Count = len, Chunks = new byte[len][], FirstAt = Now };
                _chunkSets[id] = cs;
                HookUtil.Log.LogInfo(L + $"save cycle: first chunk (10) actor={actor} MessageId={id} chunks expected={len}");
            }
            if (cs.Chunks[num] == null)
            {
                var c = new byte[d.Length - 12];
                Buffer.BlockCopy(d, 12, c, 0, c.Length);
                cs.Chunks[num] = c;
                cs.Received++;
            }
            _lastChunkMessageId = id;
        }

        private void HandleFinishRequest(int actor, byte[] d)
        {
            int idx = d.Length >= 4 ? BitConverter.ToInt32(d, 0) : -1;
            ChunkSet cs = null;
            if (!_chunkSets.TryGetValue(idx, out cs) && _lastChunkMessageId != int.MinValue) _chunkSets.TryGetValue(_lastChunkMessageId, out cs);
            bool complete = cs != null && cs.Received == cs.Count;
            var kind = complete ? ProtocolQ3.SaveCycleFinishResponseKind.Success : ProtocolQ3.SaveCycleFinishResponseKind.MissingData;
            int words = cs == null ? 0 : (int)((cs.Count + 63) / 64);
            var bits = new ulong[words];
            if (cs != null) for (uint i = 0; i < cs.Count; i++) if (cs.Chunks[i] != null) bits[i / 64] |= 1UL << (int)(i % 64);
            long utc = DateTime.UtcNow.Ticks;
            byte[] resp = EncodeFinishResponse(idx, kind, utc, bits, out string how);
            SendTo(actor, 13, resp, true);
            string saved = "";
            if (complete)
            {
                _savesOk++;
                long total = 0;
                foreach (var c in cs.Chunks) total += c.Length;
                saved = $", packet reassembled {total} bytes from {cs.Count} chunk(s) (MessageId={cs.MessageId}, {Now - cs.FirstAt:0.0} s)";
                if (_saveDir != null)
                {
                    try
                    {
                        string path = Path.Combine(_saveDir, $"cycle{idx:D4}-msg{cs.MessageId}-{DateTime.Now:HHmmss}.bin");
                        using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                            foreach (var c in cs.Chunks) fs.Write(c, 0, c.Length);
                        saved += $", written to {path}";
                    }
                    catch (Exception e) { saved += $", cannot write ({e.GetType().Name})"; }
                }
                _chunkSets.Remove(cs.MessageId);
            }
            else _savesMissing++;
            HookUtil.Log.LogInfo(L + $"save cycle {idx}: FinishRequest (12) actor={actor} -> SaveCycleFinishResponse (13) {kind} mask={words} word(s) ({resp.Length} bytes, {how}){saved}");
            if (!complete) return;

            var targets = new HashSet<int> { actor };
            if (_cycleParticipants.TryGetValue(idx, out var parts)) foreach (int a in parts) targets.Add(a);
            byte[] bsr = EncodeBackendSaveResult(idx, true, utc, out string how8);
            foreach (int a in targets) SendTo(a, 8, bsr, true);
            HookUtil.Log.LogInfo(L + $"save cycle {idx}: BackendSaveResult (8) Success sent to {string.Join(",", targets)} ({bsr.Length} bytes, {how8}); designated sender (12) = actor {actor}");
            _cycleParticipants.Remove(idx);
            _finishedCycles[idx] = targets.Count;
            if (_finishedCycles.Count > 64) { int min = int.MaxValue; foreach (var k in _finishedCycles.Keys) if (k < min) min = k; _finishedCycles.Remove(min); }
        }

        /// <summary>Game serializer (ProtocolQ3.SaveCycleFinishResponse.Serialize 0x580A570), compared with the documented format (coop-relay.md §2.4).</summary>
        private static byte[] EncodeFinishResponse(int idx, ProtocolQ3.SaveCycleFinishResponseKind kind, long utc, ulong[] bits, out string how)
        {
            var manual = new byte[17 + 8 * bits.Length];
            BitConverter.TryWriteBytes(new Span<byte>(manual, 0, 4), idx);
            manual[4] = (byte)kind;
            BitConverter.TryWriteBytes(new Span<byte>(manual, 5, 8), utc);
            BitConverter.TryWriteBytes(new Span<byte>(manual, 13, 4), bits.Length);
            for (int i = 0; i < bits.Length; i++) BitConverter.TryWriteBytes(new Span<byte>(manual, 17 + 8 * i, 8), bits[i]);
            try
            {
                var r = new ProtocolQ3.SaveCycleFinishResponse();
                r.SaveCycleIndex = idx;
                r.Kind = kind;
                r.UtcTicks = utc;
                r.ReceivedChunks = new Il2CppStructArray<ulong>(bits);
                byte[] game = ToManaged(r.Serialize());
                how = "game serializer" + (Same(game, manual) ? ", identical to the documented format" : ", DIFFERENT from the documented format");
                return game;
            }
            catch (Exception e)
            {
                how = $"documented format (game serializer unavailable: {e.GetType().Name})";
                return manual;
            }
        }

        private static byte[] EncodeBackendSaveResult(int idx, bool success, long utc, out string how)
        {
            var manual = new byte[13];
            BitConverter.TryWriteBytes(new Span<byte>(manual, 0, 4), idx);
            manual[4] = (byte)(success ? 1 : 0);
            BitConverter.TryWriteBytes(new Span<byte>(manual, 5, 8), utc);
            try
            {
                var r = new ProtocolQ3.BackendSaveResult { SaveCycleIndex = idx, Success = success, UtcTicks = utc };
                byte[] game = ToManaged(r.Serialize());
                how = "game serializer" + (Same(game, manual) ? ", identical to the documented format" : $", DIFFERENT from the documented format ({game.Length} bytes)");
                return game;
            }
            catch (Exception e)
            {
                how = $"documented format (game serializer unavailable: {e.GetType().Name})";
                return manual;
            }
        }

        private static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        // ---------------- periodic summary ----------------

        private void Summary()
        {
            if (_countByCode.Count == 0 && !_started) return;
            var parts = new List<string>();
            foreach (var kv in _countByCode) parts.Add($"{kv.Key}:{kv.Value}");
            string q = "not started";
            if (_started)
            {
                double elapsed = Now - _startTime;
                int serverTick = _startTick + (int)Math.Floor(elapsed * _fps);
                int present = 0;
                foreach (var p in _players) if (p != null && p.Present) present++;
                int rtt = 0;
                foreach (var v in _rtt.Values) if (v > rtt) rtt = v;
                q = $"server tick={serverTick} next to confirm={_nextTick} packets102={_packets} ticks={_ticksSent} players present={present} " +
                    $"inputs received={_inputsRecv} replaced={_inputsReplaced} late={_inputsLate} unknown={_inputsUnknown} decode errors={_inputDecodeErrors} " +
                    $"rtt max={rtt} ms TickChecksum={_tickChecksumCount} (last tick {_lastChecksumTick}, mismatches {_tickChecksumMismatch}) " +
                    $"Moon checksum={_moonChecksumCount} (mismatches {_moonChecksumMismatch}) Command received={_commandsRecv} inserted={_commandsSent} ignored={_commandsDropped} " +
                    $"saves OK={_savesOk} incomplete={_savesMissing} Moon checksum comparisons between actors={_moonChecksumCompared} " +
                    $"joins served={_joinsServed} (history replayed {_historyReplayed} packets) joiners waiting={_joiners.Count} peers refused={Interlocked.Read(ref _refusedPeers)} " +
                    $"inputs per actor={string.Join(",", System.Linq.Enumerable.Select(_inputsByActor, kv => kv.Key + ":" + kv.Value))} " +
                    $"players={DescribePlayers()}";
            }
            HookUtil.Log.LogInfo(L + $"summary: {q}; received (code:count) {string.Join(" ", parts)}; connected actors={_conns.Count}");
        }
    }
}
