using System;
using System.Threading;
using BepInEx.Configuration;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Moon.Forsaken;
using Quantum;
using Quantum.Moon.Protocol;

namespace NrftwLocal
{
    /// <summary>
    /// T-040 (J6, lot L4): persistence of the co-op saves.
    ///
    /// Static finding (ISIL + T-039b DataStores): in a shared session, each client receives the full packet of the cycle
    /// (ClientPendingSaveCycle.Bundle: remote realm metadata, realm contents, characters). After the
    /// BackendSaveResult (8), SaveDataHandler.ProcessFinishedBackendSave (0x5953D40) writes ONLY the local character
    /// (ConvertRemoteToLocal on its metadata, then SaveFileIO with an empty realm): online, the shared realm only exists
    /// on the backend (written by Moon's plugin). Without a backend, the realm was therefore never kept.
    ///
    /// C1 (host only, owner of the realm): postfix of ProcessFinishedBackendSave: the realm of the same cycle is written
    /// to the instance's DataStore, in its local form, with the game's functions:
    ///   SavesAPI.SaveDataManagement.LoadOnlineRealmMetadataFollowUp (0x5E26B10: deserializes, checks the self-reference,
    ///   ConvertRemoteToLocal) → SaveDataHandler.SerializeForSave&lt;RealmMetadata&gt; → SaveFileIO.MakeSave(localRealmId, …)
    ///   → SaveFileIO.ExecuteCommand(realm, empty). The realm contents are byte-for-byte the same in both forms
    ///   (HandleCommandOnThread only converts the metadata before HandleBackendSave).
    /// C2: disconnection save. ThreadMain of the SaveDataHandler leaves its loop as soon as m_shutdown is set, without draining the
    ///   queue of finished cycles, and SaveFileIO is only released in Core.OnApplicationQuit (T-038b: ObjectDisposedException when the
    ///   answer to the last cycle arrives during shutdown). Counters of the cycles queued
    ///   (NotifyFinishedBackendSaveEnqueuedLocalSave) and processed (ProcessFinishedBackendSave); SaveDataHandler.Dispose and
    ///   Core.OnApplicationQuit wait (8 s at most) for the queue to be empty.
    /// </summary>
    internal static class CoopSaves
    {
        private const string L = "[NrftwLocal] coop save ";

        internal static ConfigEntry<bool> LocalCoopPersistRealm;

        private static int s_pending;            // finished cycles queued, not processed yet
        private static int s_enqueued, s_processed, s_realmWrites, s_realmErrors;
        private static IntPtr s_serializeRealmMeta;
        private static int s_offRemoteAcc = -1, s_offLocalRealm = -1, s_offHas, s_offVal;

        internal static void Bind(ConfigFile cfg)
        {
            LocalCoopPersistRealm = cfg.Bind("Coop", "LocalCoopPersistRealm", true,
                "T-040: the host instance (LocalCoopHost) writes the realm of each successful co-op save cycle to its DataStore " +
                "(local form, the game's own functions). Without this, only each player's character is kept (the game's behaviour without a backend).");
        }

        internal static void Init(Harmony harmony)
        {
            HookUtil.TryPatch(harmony, "C0 SaveDataHandler.NotifyFinishedBackendSaveEnqueuedLocalSave (compteur)",
                () => AccessTools.Method(typeof(SaveDataHandler), nameof(SaveDataHandler.NotifyFinishedBackendSaveEnqueuedLocalSave)),
                typeof(CoopSaves), prefix: nameof(Notify_Prefix));
            HookUtil.TryPatch(harmony, "C1 SaveDataHandler.ProcessFinishedBackendSave (host's realm, counter)",
                () => AccessTools.Method(typeof(SaveDataHandler), nameof(SaveDataHandler.ProcessFinishedBackendSave)),
                typeof(CoopSaves), prefix: nameof(Process_Prefix), postfix: nameof(Process_Postfix));
            HookUtil.TryPatch(harmony, "C2 SaveDataHandler.Dispose (waits for the queued cycles)",
                () => AccessTools.Method(typeof(SaveDataHandler), nameof(SaveDataHandler.Dispose)),
                typeof(CoopSaves), prefix: nameof(HandlerDispose_Prefix));
            HookUtil.TryPatch(harmony, "C3 Core.OnApplicationQuit (waits for the queued cycles before SaveFileIO is released)",
                () => AccessTools.Method(typeof(Moon.Forsaken.Core), "OnApplicationQuit"),
                typeof(CoopSaves), prefix: nameof(AppQuit_Prefix));
            HookUtil.Log.LogInfo(L + $"realm written by the host={(Coop.LocalCoopHost.Value && LocalCoopPersistRealm.Value)}");
        }

        private static int CycleIndex(ClientPendingSaveCycle c)
        {
            try { return c?.Info?.SaveCycleIndex ?? -1; } catch { return -1; }
        }

        private static void Notify_Prefix(ClientPendingSaveCycle pendingLocalSave)
        {
            try
            {
                int p = Interlocked.Increment(ref s_pending);
                int n = Interlocked.Increment(ref s_enqueued);
                if (n <= 30 || n % 20 == 0)
                    HookUtil.Log.LogInfo(L + $"cycle {CycleIndex(pendingLocalSave)} queued for the local write (in queue={p})");
            }
            catch { }
        }

        [ThreadStatic] private static bool t_inProcess;

        private static void Process_Prefix() { t_inProcess = true; }

        /// <summary>SaveDataHandler thread. The game has just scheduled the local character; the host also writes the realm.</summary>
        private static void Process_Postfix(SaveDataHandler __instance, ClientPendingSaveCycle finishedCycle)
        {
            if (!t_inProcess) return;
            t_inProcess = false;
            try
            {
                int idx = CycleIndex(finishedCycle);
                if (Coop.Configured && Coop.LocalCoopHost.Value && LocalCoopPersistRealm.Value)
                    WriteRealm(__instance, finishedCycle, idx);
                int n = Interlocked.Increment(ref s_processed);
                if (n <= 30 || n % 20 == 0)
                    HookUtil.Log.LogInfo(L + $"cycle {idx} processed by ProcessFinishedBackendSave (local character scheduled by the game)");
            }
            catch (Exception e)
            {
                try { HookUtil.Log.LogError(L + $"postfix: {e.GetType().Name}: {e.Message}"); } catch { }
            }
            finally
            {
                if (Interlocked.Decrement(ref s_pending) < 0) Interlocked.Exchange(ref s_pending, 0);
            }
        }

        private static unsafe Guid ReadNullableGuidField(SaveDataHandler h, string fieldName, ref int cachedOff)
        {
            if (cachedOff < 0)
            {
                IntPtr hk = Il2CppClassPointerStore<SaveDataHandler>.NativeClassPtr;
                IntPtr f = IL2CPP.GetIl2CppField(hk, fieldName);
                if (f == IntPtr.Zero) throw new MissingFieldException(fieldName);
                IntPtr nk = IL2CPP.il2cpp_class_from_type(IL2CPP.il2cpp_field_get_type(f));
                IntPtr hv = IL2CPP.GetIl2CppField(nk, "hasValue");
                if (hv == IntPtr.Zero) hv = IL2CPP.GetIl2CppField(nk, "has_value");
                IntPtr v = IL2CPP.GetIl2CppField(nk, "value");
                s_offHas = (int)IL2CPP.il2cpp_field_get_offset(hv) - 0x10;
                s_offVal = (int)IL2CPP.il2cpp_field_get_offset(v) - 0x10;
                cachedOff = (int)IL2CPP.il2cpp_field_get_offset(f);
            }
            byte* p = (byte*)h.Pointer + cachedOff;
            if (p[s_offHas] == 0) return Guid.Empty;
            return *(Guid*)(p + s_offVal);
        }

        private static Guid ReadRemoteAccount(SaveDataHandler h) => ReadNullableGuidField(h, "m_remoteAccountId", ref s_offRemoteAcc);
        private static Guid ReadLocalRealm(SaveDataHandler h) => ReadNullableGuidField(h, "m_localRealmId", ref s_offLocalRealm);

        internal static unsafe Il2CppSystem.Guid ToIl2Cpp(Guid g)
        {
            Il2CppSystem.Guid r = default;
            *(Guid*)&r = g;
            return r;
        }

        private static unsafe Guid FromIl2Cpp(Il2CppSystem.Guid g) => *(Guid*)&g;

        /// <summary>SaveDataHandler.SerializeForSave&lt;RealmMetadata&gt;(ref value), called through il2cpp_runtime_invoke with a pointer
        /// to the value (the interop wrapper passes a pointer to the boxed object for a ref struct parameter).</summary>
        private static unsafe Il2CppStructArray<byte> SerializeRealmMetadata(RealmMetadata meta)
        {
            if (s_serializeRealmMeta == IntPtr.Zero)
            {
                System.Reflection.FieldInfo fi = null;
                foreach (var f in typeof(SaveDataHandler).GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static))
                    if (f.Name.StartsWith("NativeMethodInfoPtr_SerializeForSave_", StringComparison.Ordinal)) { fi = f; break; }
                if (fi == null) throw new MissingFieldException("NativeMethodInfoPtr_SerializeForSave…");
                IntPtr baseMi = (IntPtr)fi.GetValue(null);
                var mobj = new Il2CppSystem.Reflection.MethodInfo(IL2CPP.il2cpp_method_get_object(baseMi, Il2CppClassPointerStore<SaveDataHandler>.NativeClassPtr));
                var targs = new Il2CppReferenceArray<Il2CppSystem.Type>(new Il2CppSystem.Type[]
                    { Il2CppSystem.Type.internal_from_handle(IL2CPP.il2cpp_class_get_type(Il2CppClassPointerStore<RealmMetadata>.NativeClassPtr)) });
                var gm = mobj.MakeGenericMethod(targs);
                s_serializeRealmMeta = IL2CPP.il2cpp_method_get_from_reflection(IL2CPP.Il2CppObjectBaseToPtrNotNull(gm));
                if (s_serializeRealmMeta == IntPtr.Zero) throw new InvalidOperationException("SerializeForSave<RealmMetadata> not found");
            }
            IntPtr data = IL2CPP.il2cpp_object_unbox(meta.Pointer);
            void** args = stackalloc void*[1];
            args[0] = (void*)data;
            IntPtr exc = IntPtr.Zero;
            IntPtr res = IL2CPP.il2cpp_runtime_invoke(s_serializeRealmMeta, IntPtr.Zero, args, ref exc);
            Il2CppInterop.Runtime.Il2CppException.RaiseExceptionIfNecessary(exc);
            return res == IntPtr.Zero ? null : new Il2CppStructArray<byte>(res);
        }

        private static void WriteRealm(SaveDataHandler h, ClientPendingSaveCycle cycle, int idx)
        {
            try
            {
                var bundle = cycle?.Bundle;
                var remoteMeta = bundle?.RemoteRealmMetadata;
                var contents = bundle?.RealmContents;
                if (remoteMeta == null || contents == null || remoteMeta.Length == 0 || contents.Length == 0)
                {
                    HookUtil.Log.LogWarning(L + $"cycle {idx}: packet without a realm (empty metadata or contents): realm not written");
                    return;
                }
                string localAccount = h.m_localAccountId;
                Guid remoteAccount = ReadRemoteAccount(h);
                Guid localRealmGuid = ReadLocalRealm(h);
                Il2CppSystem.Guid localRealm = ToIl2Cpp(localRealmGuid);
                if (string.IsNullOrEmpty(localAccount) || remoteAccount == Guid.Empty || localRealmGuid == Guid.Empty)
                {
                    HookUtil.Log.LogWarning(L + $"cycle {idx}: incomplete handler identifiers (local account={(string.IsNullOrEmpty(localAccount) ? "missing" : "present")}, " +
                                            $"remote account={(remoteAccount == Guid.Empty ? "missing" : "present")}, local realm={(localRealmGuid == Guid.Empty ? "missing" : "present")}): realm not written");
                    return;
                }
                var t0 = System.Diagnostics.Stopwatch.StartNew();
                RealmMetadata local = SavesAPI.SaveDataManagement.LoadOnlineRealmMetadataFollowUp(localAccount, ToIl2Cpp(remoteAccount), localRealm, remoteMeta);
                if (local == null) throw new InvalidOperationException("LoadOnlineRealmMetadataFollowUp returned null");
                bool remoteAfter = true;
                try { remoteAfter = local.Common.IsRemoteSave; } catch { }
                var metaBytes = SerializeRealmMetadata(local);
                if (metaBytes == null || metaBytes.Length == 0) throw new InvalidOperationException("SerializeForSave<RealmMetadata> returned an empty array");
                var desc = SaveFileIO.MakeSave(SaveFileIO.SaveType.Realm, localRealm, metaBytes, contents);
                var io = h.m_saveFileIO;
                if (io == null) throw new InvalidOperationException("m_saveFileIO null");
                io.ExecuteCommand(desc, new SaveFileIO.Description());
                int n = Interlocked.Increment(ref s_realmWrites);
                ulong sum = 0;
                try { sum = local.Common.ContentsChecksum; } catch { }
                HookUtil.Log.LogInfo(L + $"cycle {idx}: host's realm written to the instance's DataStore (local form={!remoteAfter}, " +
                                     $"metadata {remoteMeta.Length} bytes remote -> {metaBytes.Length} bytes local, contents {contents.Length} bytes, " +
                                     $"contents_sum={sum.ToString("X16").Substring(0, 8)}, {t0.ElapsedMilliseconds} ms, realm writes={n})");
            }
            catch (Exception e)
            {
                int n = Interlocked.Increment(ref s_realmErrors);
                if (n <= 10) HookUtil.Log.LogError(L + $"cycle {idx}: cannot write the realm: {e.GetType().Name}: {e.Message}");
            }
        }

        /// <summary>Waits until the queued cycles are processed (8 s at most). Does not block if the queue is empty.</summary>
        private static void WaitPending(string where)
        {
            int p = Volatile.Read(ref s_pending);
            if (p <= 0) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            HookUtil.Log.LogInfo(L + $"{where}: {p} finished cycle(s) still queued: waiting for their local write");
            while (Volatile.Read(ref s_pending) > 0 && sw.ElapsedMilliseconds < 8000) Thread.Sleep(20);
            int left = Volatile.Read(ref s_pending);
            if (left <= 0) HookUtil.Log.LogInfo(L + $"{where}: queue empty after {sw.ElapsedMilliseconds} ms (local write finished before closing)");
            else HookUtil.Log.LogWarning(L + $"{where}: {left} cycle(s) still queued after 8 s");
        }

        /// <summary>T-043: end of QuitGame from inside the game. Core.OnApplicationQuit may have run before (window closed): its wait
        /// and its report then do not count the last cycle.</summary>
        internal static void AfterInGameQuit()
        {
            WaitPending("QuitGame in game");
            HookUtil.Log.LogInfo(L + $"QuitGame in game: cycles queued={s_enqueued} processed={s_processed} realms written={s_realmWrites} realm errors={s_realmErrors}");
        }

        private static void HandlerDispose_Prefix()
        {
            try { if (Coop.Configured) WaitPending("SaveDataHandler.Dispose"); } catch { }
        }

        private static void AppQuit_Prefix()
        {
            try
            {
                if (!Coop.Configured) return;
                WaitPending("Core.OnApplicationQuit");
                HookUtil.Log.LogInfo(L + $"summary: cycles queued={s_enqueued} processed={s_processed} realms written={s_realmWrites} realm errors={s_realmErrors}");
            }
            catch { }
        }
    }
}
