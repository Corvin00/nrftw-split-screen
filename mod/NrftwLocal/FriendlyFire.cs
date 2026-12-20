using System;
using System.Threading;
using HarmonyLib;
using Quantum;

namespace NrftwLocal
{
    /// <summary>
    /// T-050: friendly fire disabled in local co-op ([Coop] LocalCoopFriendlyFire = false). Installed only by Coop.Init, hence offline.
    /// DamageAPI.IgnoreDamageRequest (RVA 0x5C09BB0) is called for every damage request, before it is recorded; if it answers
    /// true, the hit does not exist (no damage, no knockback). The postfix answers true if the target is a player character and
    /// the attacker (TryGetTeamProxy) is ANOTHER allied character (AiUtils.CheckTeams = Allies). Enemies and self-damage are unchanged.
    /// The simulation is deterministic: the setting must be IDENTICAL in all instances (nucleus-coop.ps1 writes it everywhere),
    /// and the decision depends only on the frame. Never copy Damage or PayloadProxyGroup: their fixed array is truncated in
    /// the interop; we work on the reference we receive.
    /// </summary>
    internal static class FriendlyFire
    {
        private static int s_blocked;
        private static int s_error;

        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            HookUtil.TryPatch(harmony, "T50 DamageAPI.IgnoreDamageRequest (friendly fire off)",
                () => AccessTools.Method(typeof(DamageAPI), "IgnoreDamageRequest"),
                typeof(FriendlyFire), postfix: nameof(IgnoreDamageRequest_Postfix));
        }

        private static void IgnoreDamageRequest_Postfix(Frame f, ref Damage damage, ref bool __result)
        {
            if (__result) return;
            try
            {
                EntityRef hit = damage.HitEntity;
                // T-051: without this test, TryGetCharacterReferenceForHero throws when the target is an enemy.
                // IsHero = FrameBase.Has (RVA 0x71AE250): answers false if the component or the entity does not exist, without throwing.
                if (!HeroComponentExtension.IsHero(hit, f)) return;
                if (!HeroAPI.TryGetCharacterReferenceForHero(f, hit, out _)) return;
                if (!damage.Proxy.TryGetTeamProxy(out EntityRef source)) return;
                if (AiUtils.CheckTeams(f, source, hit) != AiUtils.TeamCheckResult.Allies) return;
                __result = true;
                int n = Interlocked.Increment(ref s_blocked); // predicted frames included: the same hit may count several times
                if (n == 1 || n % 100 == 0) HookUtil.Log.LogInfo($"[NrftwLocal] friendly fire: {n} damage request(s) ignored");
            }
            catch (Exception e)
            {
                if (Interlocked.Exchange(ref s_error, 1) == 0)
                    HookUtil.Log.LogError($"[NrftwLocal] friendly fire: {e.GetType().Name}: {e.Message} (hit left to the game)");
            }
        }
    }
}
