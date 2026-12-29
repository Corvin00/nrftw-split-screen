using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Photon.Deterministic;
using Quantum;

namespace NrftwLocal
{
    /// <summary>
    /// T-039b (J6): spawn point of the joiner close to a player already present.
    ///
    /// Game path (raw disassembly, docs/re/coop-relay.md "Constats T-039b"): SerializationSystem.OnPlayerAdded (0x5E2F890)
    /// reads RuntimePlayer.NewCharacterToIntegrate.SpawnInfo (CharacterIntegrationData +0x180, StartupSpawnInfo) and, in Delayed mode,
    /// calls PlayerAPI.SpawnHeroPositionProbe (0x5F54F10) → PlayerAPI.ResolvePlayerSpawnpoint (0x5F55680). Order of priority:
    /// director override, RealmContents.DebugRealmSpawnPosition, UsePlayerStart*Override flags of the game,
    /// RealmPlayerSpawnData of the character in the realm (saved position or Cerim Whisper), then
    /// SpawnInfo.WorldSpawnPointDataRef (WorldSpawnPointData: Position +0x20, Rotation +0x38), then the world's initial point
    /// (Sacrament). A new joiner has no RealmPlayerSpawnData in the host's realm: without SpawnInfo, it appears in
    /// Sacrament. Session.InsertPlayer only fills WorldSpawnPointDataRef in Quickplay (SessionDefinition.Quickplay).
    ///
    /// This hook fills, in the joiner's RuntimePlayer BEFORE it is sent (QuantumGame.AddPlayer), WorldSpawnPointDataRef =
    /// the WorldSpawnPointData (static game asset, identical in all instances) closest to the hero of a player already
    /// present in the verified frame. The RuntimePlayer travels in the join RPC: every client resolves the same point in the
    /// simulation. Nothing is written into a frame; no action outside the inputs seen by all clients.
    /// </summary>
    internal static class CoopSpawn
    {
        private const string L = "[NrftwLocal] coop spawn ";
        internal static ConfigEntry<bool> LocalCoopSpawnNearHost;

        internal static void Bind(ConfigFile cfg)
        {
            LocalCoopSpawnNearHost = cfg.Bind("Coop", "LocalCoopSpawnNearHost", true,
                "T-039b: a player joining a co-op session already in progress appears at the game's spawn point (WorldSpawnPointData) " +
                "closest to the hero of a player already present, passed in its RuntimePlayer (StartupSpawnInfo.WorldSpawnPointDataRef, like the " +
                "game's Quickplay). No effect if the character already has a saved position in this realm (the game's own priority). " +
                "false: the game's behaviour (initial point of the world, Sacrament, for a newcomer).");
        }

        internal static void Init(Harmony harmony)
        {
            HookUtil.TryPatch(harmony, "S1 QuantumGame.AddPlayer(RuntimePlayer) (spawn close to the host)",
                () => AccessTools.Method(typeof(QuantumGame), nameof(QuantumGame.AddPlayer), new[] { typeof(RuntimePlayer) }),
                typeof(CoopSpawn), prefix: nameof(AddPlayer_Prefix));
        }

        internal static void InitWalk(Harmony harmony)
        {
            HookUtil.TryPatch(harmony, "S2 QuantumInputHandler.OnPollInputs (pilot walk-to-ally: movement input)",
                () => AccessTools.Method(typeof(Moon.Forsaken.Inputs.QuantumInputHandler), nameof(Moon.Forsaken.Inputs.QuantumInputHandler.OnPollInputs)),
                typeof(CoopWalk), postfix: nameof(CoopWalk.OnPollInput_Postfix));
        }

        private static int s_offSpawnInfo = -1;

        private static unsafe void AddPlayer_Prefix(QuantumGame __instance, RuntimePlayer data)
        {
            try
            {
                if (!Coop.Configured || LocalCoopSpawnNearHost == null || !LocalCoopSpawnNearHost.Value) return;
                if (!Coop.Active(out string why)) { HookUtil.Log.LogInfo(L + $"not applied: co-op inactive ({why})"); return; }
                var cid = data?.NewCharacterToIntegrate;
                if (cid == null) { HookUtil.Log.LogInfo(L + "not applied: RuntimePlayer without NewCharacterToIntegrate (reconnection?)"); return; }

                if (s_offSpawnInfo < 0)
                {
                    s_offSpawnInfo = HookUtil.FieldOffset(Il2CppClassPointerStore<CharacterIntegrationData>.NativeClassPtr, "SpawnInfo");
                    HookUtil.Log.LogInfo(L + $"offset CharacterIntegrationData.SpawnInfo=0x{s_offSpawnInfo:X} (dump.cs 0x180)");
                }
                if (s_offSpawnInfo <= 0) { HookUtil.Log.LogError(L + "SpawnInfo offset not found: not applied"); return; }
                byte* si = (byte*)cid.Pointer + s_offSpawnInfo;
                long current = *(long*)si;                 // WorldSpawnPointDataRef (AssetGuid) at +0x0
                int mode = *(int*)(si + 0xC);               // HeroSpawnMode: 0 NoSpawn, 1 Delayed, 2 Immediate
                if (current != 0) { HookUtil.Log.LogInfo(L + $"not applied: WorldSpawnPointDataRef already set by the game ({current:X})"); return; }
                if (mode != 1) { HookUtil.Log.LogInfo(L + $"not applied: HeroSpawnMode={mode} (Delayed expected)"); return; }

                Frame f = null;
                try { f = __instance.Frames?.Verified; } catch { }
                if (f == null) { HookUtil.Log.LogInfo(L + "not applied: no verified frame"); return; }

                // Heroes already present in the verified frame (the local player is not added yet).
                bool found = false;
                double hx = 0, hy = 0, hz = 0;
                int hostRef = 0;
                for (int i = 1; i <= 8 && !found; i++)
                {
                    EntityRef hero;
                    try { hero = f.GetPlayerHero(new PlayerRef { _index = i }); } catch { continue; }
                    if (hero.Version == 0) continue;
                    FPVector3 p;
                    try { p = AiUtils.GetPosition(f, hero); } catch (Exception e) { HookUtil.Log.LogWarning(L + $"unreadable position of hero PlayerRef {i} ({e.GetType().Name})"); continue; }
                    hx = Fp(p.X); hy = Fp(p.Y); hz = Fp(p.Z);
                    hostRef = i;
                    found = true;
                }
                if (!found) { HookUtil.Log.LogInfo(L + "not applied: no hero present in the verified frame (empty session: the game's own spawn)"); return; }

                if (!TryNearestSpawnPoint(__instance, hx, hy, hz, out long guid, out double dist, out double sx, out double sy, out double sz, out int scanned, out string note))
                {
                    HookUtil.Log.LogWarning(L + $"not applied: no WorldSpawnPointData found ({note}); hero PlayerRef {hostRef} at {V(hx, hy, hz)}");
                    return;
                }
                *(long*)si = guid;
                HookUtil.Log.LogInfo(L + $"applied: present hero PlayerRef {hostRef} at {V(hx, hy, hz)}; WorldSpawnPointDataRef={guid:X} at {V(sx, sy, sz)} " +
                                     $"(distance {dist:0.0} m, {scanned} points examined, {note}) written to the RuntimePlayer before sending (frame {f.Number})");
            }
            catch (Exception e)
            {
                try { HookUtil.Log.LogError(L + $"error: {e.GetType().Name}: {e.Message} (the game's own spawn kept)"); } catch { }
            }
        }

        private static double Fp(FP v) => v.RawValue / 65536.0;   // Quantum FP: 16 fractional bits

        private static string V(double x, double y, double z)
        {
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            return $"({x.ToString("0.00", ci)}, {y.ToString("0.00", ci)}, {z.ToString("0.00", ci)})";
        }

        /// <summary>
        /// Walks through the WorldSpawnPointData assets of the game's resource manager (RuntimeAssetResolutionContext
        /// on the experimental build, or ResourceManagerStatic as fallback): only assets already loaded are read,
        /// no loading is triggered here.
        /// </summary>
        private static bool TryNearestSpawnPoint(QuantumGame game, double hx, double hy, double hz, out long guid, out double dist,
            out double sx, out double sy, out double sz, out int scanned, out string note)
        {
            guid = 0; dist = double.MaxValue; sx = sy = sz = 0; scanned = 0; note = null;

            // Experimental build: game.ResourceManager is RuntimeAssetResolutionContext (__forsaken.dll).
            var ctx = game.ResourceManager?.TryCast<RuntimeAssetResolutionContext>() ?? RuntimeAssetResolutionContext.s_activeContext;
            if (ctx != null && ctx.m_assetByGuid != null)
            {
                int entries = 0;
                var seen = new HashSet<long>();
                var en = ctx.m_assetByGuid.GetEnumerator();
                while (en.MoveNext())
                {
                    entries++;
                    var kv = en.Current;
                    var asset = kv.Value;
                    if (asset == null) continue;
                    var sp = asset.TryCast<WorldSpawnPointData>();
                    if (sp == null) continue;
                    long g = kv.Key.Value;
                    if (!seen.Add(g)) continue;
                    scanned++;
                    double x = Fp(sp.Position.X), y = Fp(sp.Position.Y), z = Fp(sp.Position.Z);
                    double d = Math.Sqrt((x - hx) * (x - hx) + (y - hy) * (y - hy) + (z - hz) * (z - hz));
                    if (d < dist) { dist = d; guid = g; sx = x; sy = y; sz = z; }
                }
                note = $"RuntimeAssetResolutionContext, {entries} entries";
                return guid != 0;
            }

            var rm = game.ResourceManager?.TryCast<ResourceManagerStatic>();
            if (rm == null) { note = $"resource manager {(game.ResourceManager == null ? "null" : new Il2CppSystem.Object(game.ResourceManager.Pointer).GetIl2CppType().Name)}"; return false; }
            int managers = 0, sEntries = 0, unloaded = 0;
            var sSeen = new HashSet<long>();
            for (var cur = rm; cur != null && managers < 4; cur = cur.FallbackResourceManager)
            {
                managers++;
                var dict = cur._assets;
                if (dict == null) continue;
                var en = dict.GetEnumerator();
                while (en.MoveNext())
                {
                    sEntries++;
                    var kv = en.Current;
                    var entry = kv.Value;
                    if (entry == null) continue;
                    var asset = entry.Asset;
                    if (asset == null) { unloaded++; continue; }
                    var sp = asset.TryCast<WorldSpawnPointData>();
                    if (sp == null) continue;
                    long g = kv.Key.Value;
                    if (!sSeen.Add(g)) continue;
                    scanned++;
                    double x = Fp(sp.Position.X), y = Fp(sp.Position.Y), z = Fp(sp.Position.Z);
                    double d = Math.Sqrt((x - hx) * (x - hx) + (y - hy) * (y - hy) + (z - hz) * (z - hz));
                    if (d < dist) { dist = d; guid = g; sx = x; sy = y; sz = z; }
                }
            }
            note = $"{managers} manager(s), {sEntries} entries, {unloaded} not loaded";
            return guid != 0;
        }
    }
}

namespace NrftwLocal
{
    /// <summary>
    /// T-039b, pilot only (walk-to-ally command, TestDriver): replaces the movement direction of the local player's input
    /// (Quantum.Input.MovementInputDirection) produced by QuantumInputHandler.OnPollInputs, before it goes to the relay:
    /// equivalent to a gamepad stick, seen by all clients.
    /// </summary>
    internal static class CoopWalk
    {
        private static volatile bool s_active;
        private static float s_x, s_z;
        internal static long Written;

        internal static void Set(float x, float z) { s_x = x; s_z = z; s_active = true; }
        internal static void Stop() { s_active = false; }

        internal static void PollLambda_Postfix(Quantum.CallbackPollInput c) => OnPollInput_Postfix(c);

        internal static void OnPollInput_Postfix(Quantum.CallbackPollInput callback)
        {
            if (!s_active || callback == null) return;
            try
            {
                var v = new Photon.Deterministic.FPVector2();
                v.X = new Photon.Deterministic.FP { RawValue = (long)(s_x * 65536f) };
                v.Y = new Photon.Deterministic.FP { RawValue = (long)(s_z * 65536f) };
                Quantum.InputDirectionMagnitude dm = v;
                var inp = callback.Input;
                inp.MovementInputDirection = dm;
                callback.SetInput(inp, callback.Flags);
                if (++Written == 1) HookUtil.Log.LogInfo($"[NrftwLocal] walk: first movement input written (frame {callback.Frame})");
            }
            catch (Exception e)
            {
                s_active = false;
                try { HookUtil.Log.LogError($"[NrftwLocal] walk: error {e.GetType().Name}: {e.Message} (walk stopped)"); } catch { }
            }
        }
    }
}
