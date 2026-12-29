using System;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Moon.Forsaken;
using Moon.IntroSequence;

namespace NrftwLocal
{
    /// <summary>
    /// T-013: TestAutoContinue. Gets through the startup screens unattended, for automated tests.
    ///
    /// Sequence read in the ISIL (re-output/cpp2il-isil):
    /// 1. Moon logo and intro video: PlayIntroSequence.Tick then WaitForIntroSequence.Tick (async). The
    ///    WaitForIntroSequence loop waits for the video to end; on every frame it calls
    ///    PlayIntroSequence.ShouldSkip(f, ref hasSkipped) and, if true, MediaPlaybackAPI.StopPlayback. ShouldSkip
    ///    returns false until loading is ready, then true if hasSkipped is already true; otherwise it reads
    ///    the user input ("press any key") and stores it in hasSkipped.
    ///    → prefix: hasSkipped = true. The game's own "loading is ready" check still applies.
    /// 2. MainMenuPressStartScreen.OnUpdateActiveScreen: waits until the saves are loaded
    ///    (SaveDataManager.Status != Loading), then calls ProceedToPlaymodeSelection by itself (no input).
    /// 3. ProceedToPlaymodeSelection: photosensitivity warning screen if the PlayerPref is not set,
    ///    otherwise MainMenuSelectScreen (main menu). → if the warning is shown, we call Continue().
    /// 4. MainMenuSelectScreen.OnEnterState: main menu reached (test marker).
    /// </summary>
    internal static class AutoContinue
    {
        private static bool s_skipRequested;
        private static bool s_skipped;
        private static bool s_photoContinued;
        private static IntPtr s_photoClass = IntPtr.Zero;

        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            HookUtil.TryPatch(harmony, "D PlayIntroSequence.ShouldSkip",
                () => AccessTools.Method(typeof(PlayIntroSequence), nameof(PlayIntroSequence.ShouldSkip)),
                typeof(AutoContinue), prefix: nameof(ShouldSkip_Prefix), postfix: nameof(ShouldSkip_Postfix));

            HookUtil.TryPatch(harmony, "E MainMenuScreen.OnEnterState",
                () => AccessTools.Method(typeof(MainMenuScreen), nameof(MainMenuScreen.OnEnterState)),
                typeof(AutoContinue), postfix: nameof(ScreenEnter_Postfix));

            HookUtil.TryPatch(harmony, "F MainMenuScreen.OnUpdateActiveScreen",
                () => AccessTools.Method(typeof(MainMenuScreen), "OnUpdateActiveScreen"),
                typeof(AutoContinue), postfix: nameof(ScreenUpdate_Postfix));

            HookUtil.TryPatch(harmony, "G MainMenuPressStartScreen.ProceedToPlaymodeSelection",
                () => AccessTools.Method(typeof(MainMenuPressStartScreen), nameof(MainMenuPressStartScreen.ProceedToPlaymodeSelection)),
                typeof(AutoContinue), prefix: nameof(ProceedToPlaymode_Prefix));

            HookUtil.TryPatch(harmony, "H MainMenuSelectScreen.OnEnterState",
                () => AccessTools.Method(typeof(MainMenuSelectScreen), nameof(MainMenuSelectScreen.OnEnterState)),
                typeof(AutoContinue), prefix: nameof(SelectScreenEnter_Prefix), postfix: nameof(SelectScreenEnter_Postfix));
        }

        // 1. Intro: simulates "press any key".
        private static void ShouldSkip_Prefix(ref bool hasSkipped)
        {
            if (hasSkipped) return;
            hasSkipped = true;
            if (!s_skipRequested)
            {
                s_skipRequested = true;
                HookUtil.Log.LogInfo("[NrftwLocal] auto-continue: intro, simulated key press (PlayIntroSequence.ShouldSkip hasSkipped=true)");
            }
        }

        private static void ShouldSkip_Postfix(bool __result)
        {
            if (__result && !s_skipped)
            {
                s_skipped = true;
                HookUtil.Log.LogInfo("[NrftwLocal] auto-continue: intro skipped (ShouldSkip=true, loading ready)");
            }
        }

        // Traces the menu screens (diagnostic help).
        private static void ScreenEnter_Postfix(MainMenuScreen __instance)
        {
            try { HookUtil.Log.LogInfo($"[NrftwLocal] auto-continue: screen {__instance.GetIl2CppType().Name}.OnEnterState"); }
            catch (Exception e) { HookUtil.Log.LogWarning($"[NrftwLocal] auto-continue: screen ? ({e.Message})"); }
        }

        // 3. Photosensitivity warning: same as pressing the "Continue" button.
        private static void ScreenUpdate_Postfix(MainMenuScreen __instance)
        {
            if (s_photoContinued || __instance == null) return;
            try
            {
                if (s_photoClass == IntPtr.Zero)
                    s_photoClass = Il2CppClassPointerStore<MainMenuPhotosensitivityScreen>.NativeClassPtr;
                if (IL2CPP.il2cpp_object_get_class(__instance.Pointer) != s_photoClass) return;

                s_photoContinued = true;
                HookUtil.Log.LogInfo("[NrftwLocal] auto-continue: photosensitivity warning, Continue() called");
                __instance.Cast<MainMenuPhotosensitivityScreen>().Continue();
            }
            catch (Exception e)
            {
                s_photoContinued = true;
                HookUtil.Log.LogError($"[NrftwLocal] auto-continue: photosensitivity, failed: {e.Message}");
            }
        }

        // 2. "Press Start" screen: it moves on by itself once the saves are loaded.
        private static void ProceedToPlaymode_Prefix()
        {
            HookUtil.Log.LogInfo("[NrftwLocal] auto-continue: MainMenuPressStartScreen -> ProceedToPlaymodeSelection (saves loaded)");
        }

        // 4. Main menu (suppress PTR warning modal on experimental builds).
        private static void SelectScreenEnter_Prefix()
        {
            try
            {
                if (!MainMenuSelectScreen.s_hasSeenPtrModal)
                {
                    MainMenuSelectScreen.s_hasSeenPtrModal = true;
                    HookUtil.Log.LogInfo("[NrftwLocal] auto-continue: PTR modal suppressed (s_hasSeenPtrModal=true)");
                }
            }
            catch { }
        }

        private static void SelectScreenEnter_Postfix()
        {
            HookUtil.Log.LogInfo("[NrftwLocal] auto-continue: main menu reached (MainMenuSelectScreen.OnEnterState)");
        }
    }
}
