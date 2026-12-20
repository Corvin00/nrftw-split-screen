using System;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Moon.Forsaken;
using Moon.Forsaken.RewiredInput;

namespace NrftwLocal
{
    /// <summary>
    /// T-033 and T-045: M1 to M5 (docs/re/multi-instance.md §4.2 to §4.4). Active only with --nrftw-instance=N and
    /// IndependentInput = true. M1 to M3 run on RevisedInput's polling thread: they only read
    /// the prepared value s_slot, with no allocation and no Unity API.
    /// Forbidden: OnApplicationFocus of the uGUI module (0x7C086C0) and ShouldIgnoreEventsOnNoFocus (0x9FDEE0), shared bodies.
    /// </summary>
    internal static class InputHooks
    {
        private static int s_slot = -1;
        private static int s_m3Logged;
        private static int s_m4Logged;
        private const int GamepadIndexOffsetDump = 0x7C;

        internal static void Apply(HarmonyLib.Harmony harmony, int slot)
        {
            s_slot = slot;
            string slotNote = slot >= 0 && slot <= 3 ? $"XInput slot {slot}" : $"slot {slot} outside 0..3: no gamepad for this instance";
            HookUtil.Log.LogInfo($"[NrftwLocal] independent input: {slotNote}; keyboard and mouse need the focus");

            try
            {
                int off = HookUtil.FieldOffset(Il2CppClassPointerStore<RevisedXbox360Controller>.NativeClassPtr, "gamepadIndex");
                string cmp = off == GamepadIndexOffsetDump ? "same as dump.cs" : $"dump.cs: 0x{GamepadIndexOffsetDump:X}, different game version?";
                HookUtil.Log.LogInfo($"[NrftwLocal] M3 offset gamepadIndex = 0x{off:X} ({cmp})");
            }
            catch (Exception e) { HookUtil.Log.LogWarning($"[NrftwLocal] M3 unreadable gamepadIndex offset: {e.Message}"); }

            bool hasPad = slot >= 0 && slot <= 3;
            // M1: RevisedXbox360Controller.PollInputs(float, bool) (RVA 0x9279FB0). Not for an instance without a gamepad.
            if (hasPad)
                HookUtil.TryPatch(harmony, "M1 RevisedXbox360Controller.PollInputs",
                    () => AccessTools.Method(typeof(RevisedXbox360Controller), nameof(RevisedXbox360Controller.PollInputs), new[] { typeof(float), typeof(bool) }),
                    typeof(InputHooks), prefix: nameof(PollInputs_Prefix));
            else
                HookUtil.Log.LogInfo("[NrftwLocal] M1 not applied: instance without a gamepad");
            // M2: CheckForActivity(int) (RVA 0x927BCA0)
            HookUtil.TryPatch(harmony, "M2 RevisedXbox360Controller.CheckForActivity",
                () => AccessTools.Method(typeof(RevisedXbox360Controller), "CheckForActivity", new[] { typeof(int) }),
                typeof(InputHooks), prefix: nameof(CheckForActivity_Prefix));
            // M3: GrabStateInternal() (RVA 0x927BB70)
            // Without a gamepad: prefix that skips the XInput read (otherwise gamepadIndex would stay at 0 and the instance would read gamepad 0).
            HookUtil.TryPatch(harmony, "M3 RevisedXbox360Controller.GrabStateInternal",
                () => AccessTools.Method(typeof(RevisedXbox360Controller), "GrabStateInternal", Type.EmptyTypes),
                typeof(InputHooks),
                prefix: hasPad ? null : nameof(GrabStateInternal_NoPadPrefix),
                postfix: hasPad ? nameof(GrabStateInternal_Postfix) : null);
            // M4: ForsakenStandaloneInputModule.Process() (RVA 0x93FEF10)
            HookUtil.TryPatch(harmony, "M4 ForsakenStandaloneInputModule.Process",
                () => AccessTools.Method(typeof(ForsakenStandaloneInputModule), nameof(ForsakenStandaloneInputModule.Process), Type.EmptyTypes),
                typeof(InputHooks), prefix: nameof(Process_Prefix));
            if (!hasPad) return;
            // M5 (T-045): the game's action reads (GetButton*, GetAxis, GetTrigger) return "nothing" if
            // RevisedInput.m_gameInFocus (0x60) is false, even when M1 has read the gamepad. M5 sets this field back to true.
            // The inFocus parameter of UpdateInput is NOT changed: keyboard and mouse stay tied to the real focus.
            HookUtil.TryPatch(harmony, "M5 RevisedInput.UpdateInput",
                () => AccessTools.Method(typeof(RevisedInput), nameof(RevisedInput.UpdateInput), new[] { typeof(float), typeof(bool) }),
                typeof(InputHooks), prefix: nameof(UpdateInput_Prefix));
            // M5b: PollInput recomputes the field just before UpdateInput; each read therefore sets it back to true as well,
            // so that a held button does not look released for one frame. GetMouseWheelDelta is left alone (mouse).
            foreach (string name in new[] { "GetButton", "GetButtonDown", "GetButtonHeld", "GetButtonRepeating", "GetButtonUp",
                                            "GetButtonHeldUp", "GetButtonReleased", "GetAxis", "GetTrigger" })
            {
                string n = name;
                HookUtil.TryPatch(harmony, "M5b RevisedInput." + n,
                    () => AccessTools.Method(typeof(RevisedInput), n, new[] { typeof(int), typeof(bool) }),
                    typeof(InputHooks), prefix: nameof(ReadAction_Prefix));
            }
        }

        // ---------- M1: the gamepad is read without the focus ----------
        private static void PollInputs_Prefix(ref bool inFocus)
        {
            inFocus = true;
        }

        // ---------- M2: only the gamepad of the chosen slot can become active ----------
        private static bool CheckForActivity_Prefix(int index, ref bool __result)
        {
            if (index == s_slot) return true;
            __result = false;
            return false;
        }

        // ---------- M3: fixed gamepad index ----------
        private static void GrabStateInternal_Postfix(RevisedXbox360Controller __instance, ref int __result)
        {
            try
            {
                if (s_slot < 0 || s_slot > 3) return; // no gamepad for this instance: M2 is enough
                if (__instance.gamepadIndex != s_slot) __instance.gamepadIndex = s_slot;
                __result = s_slot;
                if (System.Threading.Interlocked.Exchange(ref s_m3Logged, 1) == 0)
                    HookUtil.Log.LogInfo($"[NrftwLocal] M3 premier appel: gamepadIndex = {s_slot}");
            }
            catch { }
        }

        private static bool GrabStateInternal_NoPadPrefix(ref int __result)
        {
            __result = 0;
            return false;
        }

        // ---------- M5: gamepad actions accepted without the focus ----------
        private static int s_m5Logged;
        private static int s_stepLogged;
        private static void UpdateInput_Prefix(RevisedInput __instance, ref float deltaTime)
        {
            try
            {
                // T-053: without the focus, RevisedInput.PollInput passes a fixed step of 0.06 s and sleeps 16 ms; with the focus, the step is
                // m_pollingFrequency / 1000 (0.001 s) and it sleeps 1 ms. Since m_gameInFocus is set back to true below, before the sleep
                // is chosen, the loop always runs at 1 ms: keeping 0.06 s would make every press last 60 times too long
                // (short press taken for a long press). So we always pass the foreground step of the game.
                int ms = __instance.m_pollingFrequency;
                if (ms > 0)
                {
                    float step = ms / 1000f;
                    if (deltaTime > step)
                    {
                        if (System.Threading.Interlocked.Exchange(ref s_stepLogged, 1) == 0)
                            HookUtil.Log.LogInfo($"[NrftwLocal] M5 read step corrected: {deltaTime} s -> {step} s (window without focus)");
                        deltaTime = step;
                    }
                }
                if (__instance.m_gameInFocus) return;
                __instance.m_gameInFocus = true;
                if (System.Threading.Interlocked.Exchange(ref s_m5Logged, 1) == 0)
                    HookUtil.Log.LogInfo("[NrftwLocal] M5 first forcing of m_gameInFocus (window without focus, gamepad accepted)");
            }
            catch { }
        }

        private static void ReadAction_Prefix(RevisedInput __instance)
        {
            try { if (!__instance.m_gameInFocus) __instance.m_gameInFocus = true; } catch { }
        }

        // ---------- M4: uGUI menus processed without the focus ----------
        private static void Process_Prefix(ForsakenStandaloneInputModule __instance)
        {
            try
            {
                if (!__instance.m_HasFocus)
                {
                    __instance.m_HasFocus = true;
                    if (System.Threading.Interlocked.Exchange(ref s_m4Logged, 1) == 0)
                        HookUtil.Log.LogInfo("[NrftwLocal] M4 first forcing of m_HasFocus (window without focus)");
                }
            }
            catch { }
        }
    }
}
