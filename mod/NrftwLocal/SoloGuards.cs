using System;
using System.Collections.Generic;
using frameworks.session;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Moon.Forsaken;

namespace NrftwLocal
{
    /// <summary>
    /// T-011: safeguards of the solo scope (see docs/re/quantum-session.md, T-004).
    /// Log mode: logging only. Local mode: solo is forced and every multiplayer session is blocked.
    /// Off mode: nothing is patched (Apply is not called).
    /// </summary>
    internal static class SoloGuards
    {
        private static bool LocalMode => Plugin.Instance.Mode == PluginMode.Local;

        /// <summary>
        /// True while the pilot reads IsSoloRealm (T-017): hook A then returns the original
        /// value, without forcing, so that the pilot's safeguard judges the real realm. Main thread only.
        /// </summary>
        [ThreadStatic] internal static bool RawQuery;

        // Offset of the Nullable<MultiplayerConfiguration> in a boxed SessionDefinition (0x10 header included).
        // 0x310 in dump.cs; the hasValue boolean is the first byte of the Nullable (cf. Session +0x330 = +0x20 + 0x310).
        private const int MultiplayerOffsetFallback = 0x10 + 0x310;
        private static int s_multiplayerOffset = int.MinValue;

        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            // A : SaveDataManager.Realm.get_IsSoloRealm (RVA 0x8AEE5A0)
            HookUtil.TryPatch(harmony, "A Realm.get_IsSoloRealm",
                () => AccessTools.PropertyGetter(typeof(SaveDataManager.Realm), nameof(SaveDataManager.Realm.IsSoloRealm)),
                typeof(SoloGuards), postfix: nameof(IsSoloRealm_Postfix));

            // B: SessionHandlerAPI.StartSession(SessionDefinition) (RVA 0x8726A60) and StartEntangleSession (same signature)
            HookUtil.TryPatch(harmony, "B SessionHandlerAPI.StartSession",
                () => AccessTools.Method(typeof(SessionHandlerAPI), nameof(SessionHandlerAPI.StartSession), new[] { typeof(SessionDefinition) }),
                typeof(SoloGuards), prefix: nameof(StartSession_Prefix));
            HookUtil.TryPatch(harmony, "B2 SessionHandlerAPI.StartEntangleSession",
                () => AccessTools.Method(typeof(SessionHandlerAPI), nameof(SessionHandlerAPI.StartEntangleSession), new[] { typeof(SessionDefinition) }),
                typeof(SoloGuards), prefix: nameof(StartEntangleSession_Prefix));

            // B3: SessionHandlerAPI.RequestHeadlessOnlineSession (RVA 0x87265C0): "invitation" entry to a shared realm.
            // Void method: blocking it upstream is clean (no session is created).
            HookUtil.TryPatch(harmony, "B3 SessionHandlerAPI.RequestHeadlessOnlineSession",
                () => AccessTools.Method(typeof(SessionHandlerAPI), nameof(SessionHandlerAPI.RequestHeadlessOnlineSession)),
                typeof(SoloGuards), prefix: nameof(RequestHeadless_Prefix));

            // C: Session.CreateDeterministicSession (RVA 0x87191C0): logging only.
            HookUtil.TryPatch(harmony, "C Session.CreateDeterministicSession",
                () => AccessTools.Method(typeof(Session), nameof(Session.CreateDeterministicSession)),
                typeof(SoloGuards), prefix: nameof(CreateDeterministicSession_Prefix));
        }

        // ---------- A ----------
        private static readonly Dictionary<IntPtr, bool> s_soloSeen = new Dictionary<IntPtr, bool>();

        private static void IsSoloRealm_Postfix(SaveDataManager.Realm __instance, ref bool __result)
        {
            try
            {
                bool original = __result;
                if (LocalMode && !RawQuery) __result = true;

                // The UI may call the getter on every frame: we only log the first call per realm
                // and whenever the original value changes.
                IntPtr key = __instance?.Pointer ?? IntPtr.Zero;
                if (s_soloSeen.Count < 256 && (!s_soloSeen.TryGetValue(key, out bool last) || last != original))
                {
                    s_soloSeen[key] = original;
                    HookUtil.Log.LogInfo($"[NrftwLocal] A IsSoloRealm realm=0x{key.ToInt64():X} original={original} returned={__result}");
                }
            }
            catch (Exception e)
            {
                HookUtil.Log.LogError($"[NrftwLocal] A IsSoloRealm error: {e.Message}");
            }
        }

        // ---------- B ----------
        private static bool StartSession_Prefix(SessionDefinition sessionDef, ref Session __result)
            => GuardSession("StartSession", sessionDef, ref __result);

        private static bool StartEntangleSession_Prefix(SessionDefinition sessionDef, ref Session __result)
            => GuardSession("StartEntangleSession", sessionDef, ref __result);

        private static bool GuardSession(string method, SessionDefinition def, ref Session result)
        {
            bool hasMultiplayer;
            string type;
            try
            {
                hasMultiplayer = MultiplayerHasValue(def);
                type = def.Type.ToString();
            }
            catch (Exception e)
            {
                // Read impossible: in Local mode we refuse, to be safe (rule 5); in Log mode we let it through.
                HookUtil.Log.LogError($"[NrftwLocal] B {method}: cannot read SessionDefinition ({e.Message})");
                if (!LocalMode) return true;
                hasMultiplayer = true;
                type = "?";
            }

            HookUtil.Log.LogInfo($"[NrftwLocal] B {method} Type={type} Multiplayer.HasValue={hasMultiplayer} mode={Plugin.Instance.Mode}");

            if (hasMultiplayer && method == "StartSession" && Coop.ConsumeSessionPermit())
            {
                // T-037: local co-op session requested by the pilot (coop-start), LocalCoop active and offline verified.
                HookUtil.Log.LogWarning($"[NrftwLocal] B {method} ALLOWED once: local co-op session (LocalCoop, transport 127.0.0.1, Photon refused)");
                return true;
            }
            if (LocalMode && hasMultiplayer)
            {
                HookUtil.Log.LogError($"[NrftwLocal] B {method} BLOCKED: multiplayer session (Type={type}) refused in Local mode. " +
                                      "No Photon connection will be opened. The game may stay on the loading screen: go back to the menu or restart.");
                result = null;
                return false;
            }
            return true;
        }

        private static bool MultiplayerHasValue(SessionDefinition def)
        {
            if (s_multiplayerOffset == int.MinValue)
            {
                int off = HookUtil.FieldOffset(Il2CppClassPointerStore<SessionDefinition>.NativeClassPtr, "Multiplayer");
                if (off <= 0)
                {
                    off = MultiplayerOffsetFallback;
                    HookUtil.Log.LogWarning($"[NrftwLocal] B offset of the Multiplayer field not found, dump.cs value used (0x{off:X})");
                }
                else if (off != MultiplayerOffsetFallback)
                {
                    HookUtil.Log.LogWarning($"[NrftwLocal] B offset Multiplayer = 0x{off:X} (dump.cs: 0x{MultiplayerOffsetFallback:X}): different game version?");
                }
                s_multiplayerOffset = off;
            }
            return HookUtil.ReadByte(def, s_multiplayerOffset) != 0;
        }

        // ---------- B3 ----------
        private static bool RequestHeadless_Prefix()
        {
            if (LocalMode)
            {
                HookUtil.Log.LogError("[NrftwLocal] B3 RequestHeadlessOnlineSession BLOCKED: shared realm (invitation) refused in Local mode.");
                return false;
            }
            HookUtil.Log.LogInfo("[NrftwLocal] B3 RequestHeadlessOnlineSession called (Log mode: not changed)");
            return true;
        }

        // ---------- C ----------
        private static void CreateDeterministicSession_Prefix(Session __instance)
        {
            try
            {
                bool online = __instance.IsOnline; // reads Definition.Multiplayer.hasValue (+0x330)
                bool handlerNull = __instance.OnlineHandler == null;
                string mode = online ? "Multiplayer" : "Local";
                HookUtil.Log.LogInfo($"[NrftwLocal] C CreateDeterministicSession planned mode={mode} OnlineHandler={(handlerNull ? "null" : "not null")}");
                if (online && Coop.Configured)
                    HookUtil.Log.LogInfo("[NrftwLocal] C session Multiplayer: coop locale (transport 127.0.0.1)");
                else if (LocalMode && (online || !handlerNull))
                    HookUtil.Log.LogError("[NrftwLocal] C ANOMALY: non-local Quantum session in Local mode (hooks A/B should have prevented it).");
            }
            catch (Exception e)
            {
                HookUtil.Log.LogError($"[NrftwLocal] C CreateDeterministicSession error: {e.Message}");
            }
        }
    }
}
