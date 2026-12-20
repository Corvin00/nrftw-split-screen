using System;
using HarmonyLib;
using Moon.Forsaken;
using Moon.TheLoop;
using Quantum;

namespace NrftwLocal
{
    /// <summary>
    /// T-057: the guest list of a house (and the permission list of a house chest) is empty in local co-op.
    /// PlayerManagementScreen.PopulateMembers (RVA 0x901FAC0) lists Realm.GetCitizens(), which comes from the backend; for a local
    /// realm GetParticipationInfo answers an empty array. The postfix adds the co-op accounts with the game's own UpdatePlayer
    /// (RVA 0x9020160), which skips the local player, the duplicates and the accounts unknown to the simulation. Ticking a name then sends
    /// the game's HousingPlayerCommand, executed by every instance: nothing is written to the simulation from here.
    /// Installed only by Coop.Init, hence offline.
    /// </summary>
    internal static class CoopHouse
    {
        private const int MaxPlayers = 4;
        private const string L = "[NrftwLocal] coop house: ";

        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            HookUtil.TryPatch(harmony, "T57 PlayerManagementScreen.PopulateMembers (house guests)",
                () => AccessTools.Method(typeof(PlayerManagementScreen), "PopulateMembers"),
                typeof(CoopHouse), postfix: nameof(PopulateMembers_Postfix));
        }

        private static void PopulateMembers_Postfix(PlayerManagementScreen __instance)
        {
            try
            {
                Frame f = ViewFrame.Active?.GetQtn();
                if (f == null) { HookUtil.Log.LogWarning(L + "no game in progress, list left to the game"); return; }
                int before = __instance.Players.Count;
                for (int n = 1; n <= MaxPlayers; n++)
                    __instance.UpdatePlayer(f, CoopSaves.ToIl2Cpp(Coop.AccountOfInstance(n)), "Player " + n);
                int after = __instance.Players.Count;
                if (after != before) __instance.RefreshNavigation();
                HookUtil.Log.LogInfo(L + $"player list: {before} given by the game, {after - before} added");
            }
            catch (Exception e)
            {
                HookUtil.Log.LogError(L + $"{e.GetType().Name}: {e.Message}");
            }
        }
    }
}
