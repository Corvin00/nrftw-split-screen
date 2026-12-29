using System;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using Moon;
using Moon.Forsaken.Inputs;
using Moon.Forsaken.Inputs.Plumbing;
using Moon.MInput;
using Moon.MInput.Devices;

namespace NrftwLocal
{
    /// <summary>
    /// Experimental branch (build 27657695 / Unity 6000.3) multi-instance input hooks for MoonInput.
    ///
    /// Architecture:
    ///   M1: Forces ConfigurationOverrides.MoonInputWinForceUseLegacyAPIs = true so keyboard & mouse use
    ///       PlatformRawInput (which already enforces foreground focus per-process) and gamepads route exclusively
    ///       through PlatformWindowsGamingInput.
    ///   M2: Keeps SanitizeInputProcessor focused when this instance has an assigned gamepad, so gamepad packets
    ///       reach both gameplay (QuantumInputHandler) and UI menus (ViewInputHandler / ForsakenStandaloneInputModule)
    ///       even when the window does not have focus.
    ///   M3: Replaces PlatformWindowsGamingInput.Update with a direct XInput (xinput1_4/1_3/9_1_0) poller bound
    ///       strictly to XInput slot s_slot (0..3) assigned by Nucleus Co-op. XInput works natively in the background
    ///       without focus and maps 1:1 to Nucleus Player.GamepadId. For a keyboard-only instance (slot outside 0..3),
    ///       all gamepads are suppressed.
    ///   M4: Suppresses UnityInputMousePositionIntegration.UpdateMainThread while unfocused so moving the mouse over
    ///       another player's window does not move their cursor or trigger mouse hover.
    /// </summary>
    internal static unsafe class InputHooks
    {
        private const float TriggerThreshold = 30f / 255f;

        private static int s_slot = -1;
        private static bool s_hasPad;
        private static int s_m2Logged;
        private static int s_m3Logged;
        private static int s_xinputFailedLogged;

        private static delegate* unmanaged[Stdcall]<uint, XINPUT_STATE*, uint> s_xinputGetState;
        private static string s_xinputDll;

        // Input-thread state (owned exclusively by MoonInputSystem's input thread).
        private static IntPtr s_routerPtr;
        private static PlatformOutput s_output;
        private static bool s_connected;
        private static DeviceHandle s_handle;
        private static PlatformGamepadState s_padState;
        private static GamepadDeadzone s_deadzone;
        private static uint s_lastPacket;
        private static ulong s_nextPollTicks;

        internal static int AssignedSlot => s_slot;
        internal static bool PadConnected => Volatile.Read(ref s_connected);

        [StructLayout(LayoutKind.Sequential)]
        private struct XINPUT_GAMEPAD
        {
            public ushort wButtons;
            public byte bLeftTrigger;
            public byte bRightTrigger;
            public short sThumbLX;
            public short sThumbLY;
            public short sThumbRX;
            public short sThumbRY;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XINPUT_STATE
        {
            public uint dwPacketNumber;
            public XINPUT_GAMEPAD Gamepad;
        }

        private static bool ResolveXInput()
        {
            if (s_xinputGetState != null) return true;
            foreach (string dll in new[] { "xinput1_4.dll", "xinput1_3.dll", "xinput9_1_0.dll" })
            {
                if (NativeLibrary.TryLoad(dll, out IntPtr lib) &&
                    NativeLibrary.TryGetExport(lib, "XInputGetState", out IntPtr fn))
                {
                    s_xinputGetState = (delegate* unmanaged[Stdcall]<uint, XINPUT_STATE*, uint>)fn;
                    s_xinputDll = dll;
                    return true;
                }
            }
            return false;
        }

        internal static void Apply(HarmonyLib.Harmony harmony, int slot)
        {
            s_slot = slot;
            s_hasPad = slot >= 0 && slot <= 3;
            string slotNote = s_hasPad ? $"XInput slot {slot}" : $"slot {slot} outside 0..3: no gamepad for this instance";
            HookUtil.Log.LogInfo($"[NrftwLocal] independent input (MoonInput): {slotNote}; keyboard and mouse need the focus");

            if (s_hasPad)
            {
                if (ResolveXInput())
                    HookUtil.Log.LogInfo($"[NrftwLocal] M3 XInput loaded from {s_xinputDll}");
                else
                    HookUtil.Log.LogError("[NrftwLocal] M3 cannot load xinput1_4/1_3/9_1_0.dll: gamepad polling will not work");
            }

            // M1: Force legacy APIs (RawInput for KB/M foreground-only + PlatformWindowsGamingInput for gamepads).
            HookUtil.TryPatch(harmony, "M1 ConfigurationOverrides.get_MoonInputWinForceUseLegacyAPIs",
                () => AccessTools.PropertyGetter(typeof(ConfigurationOverrides), nameof(ConfigurationOverrides.MoonInputWinForceUseLegacyAPIs)),
                typeof(InputHooks), prefix: nameof(ForceLegacyAPIs_Prefix));

            // M3a: Silence PlatformWindowsGamingInput.Update completely (no PlatformOutput struct param in detour ABI).
            HookUtil.TryPatch(harmony, "M3a PlatformWindowsGamingInput.Update (suppress WGI)",
                () => AccessTools.Method(typeof(PlatformWindowsGamingInput), nameof(PlatformWindowsGamingInput.Update), new[] { typeof(PlatformOutput) }),
                typeof(InputHooks), prefix: nameof(WgiUpdate_Prefix));

            if (!s_hasPad)
            {
                HookUtil.Log.LogInfo("[NrftwLocal] M2/M3b/M4 not applied: instance without a gamepad (keeps normal focus rules)");
                return;
            }

            // M3b: Poll XInput slot s_slot on MoonInputSystem's input thread via Router.UpdatePlatforms (plain reference type,
            // zero ValueType parameter ABI hazard) right before Router.TransmitPacketsAcrossProcessors().
            HookUtil.TryPatch(harmony, "M3b Router.UpdatePlatforms (XInput per-slot poller)",
                () => AccessTools.Method(typeof(Router), nameof(Router.UpdatePlatforms), new[] { typeof(long) }),
                typeof(InputHooks), postfix: nameof(RouterUpdatePlatforms_Postfix));

            // M2: Keep SanitizeInputProcessor focused so unfocused gamepad input reaches gameplay and UI menus
            // without flickering m_isApplicationFocused to false inside MoonInputAPI.UpdateMainThread.
            HookUtil.TryPatch(harmony, "M2 MoonInputAPI.UpdateMainThread (keep gamepad active without focus)",
                () => AccessTools.Method(typeof(MoonInputAPI), nameof(MoonInputAPI.UpdateMainThread), Type.EmptyTypes),
                typeof(InputHooks), prefix: nameof(MoonInputUpdate_Prefix));

            // M4: Ignore mouse position updates while unfocused so another player's mouse does not hover this window's UI.
            HookUtil.TryPatch(harmony, "M4 UnityInputMousePositionIntegration.UpdateMainThread (mouse needs focus)",
                () => AccessTools.Method(typeof(UnityInputMousePositionIntegration), nameof(UnityInputMousePositionIntegration.UpdateMainThread)),
                typeof(InputHooks), prefix: nameof(MousePosUpdate_Prefix));
        }

        // ---------- M1 ----------
        private static bool ForceLegacyAPIs_Prefix(ref bool __result)
        {
            __result = true;
            return false;
        }

        // ---------- M2 ----------
        private static void MoonInputUpdate_Prefix(MoonInputAPI __instance)
        {
            try
            {
                if (__instance == null) return;
                bool focused = UnityEngine.Application.isFocused;
                // Match m_wasFocused to Application.isFocused so UpdateMainThread's change-check
                // (isFocused != m_wasFocused) does NOT overwrite SanitizeInputProcessor with false
                // and trigger OnDefocus() while this gamepad window is unfocused.
                __instance.m_wasFocused = focused;
                __instance.m_sanitizeInputProcessor?.SetApplicationFocused(true);
                if (!focused && Interlocked.Exchange(ref s_m2Logged, 1) == 0)
                    HookUtil.Log.LogInfo("[NrftwLocal] M2 first forcing of MoonInput focus (window without focus, gamepad accepted)");
            }
            catch { }
        }

        // ---------- M4 ----------
        private static bool MousePosUpdate_Prefix()
        {
            try { return UnityEngine.Application.isFocused; }
            catch { return true; }
        }

        // ---------- M3a ----------
        private static bool WgiUpdate_Prefix(PlatformWindowsGamingInput __instance, ref PlatformUpdateResult __result)
        {
            try
            {
                if (__instance != null)
                {
                    var dz = __instance.m_deadzone;
                    if (dz.Outer > 0f) s_deadzone = dz;
                }
            }
            catch { }
            __result = PlatformUpdateResult.ExhaustedInputs;
            return false;
        }

        // ---------- M3b ----------
        private static void RouterUpdatePlatforms_Postfix(Router __instance)
        {
            try
            {
                if (!s_hasPad || __instance == null) return;

                if (s_xinputGetState == null)
                {
                    if (Interlocked.Exchange(ref s_xinputFailedLogged, 1) == 0)
                        HookUtil.Log.LogError("[NrftwLocal] M3 XInputGetState unavailable");
                    return;
                }

                MoonStopwatchTicks nowTicks = MoonStopwatchTicks.Now();
                if (nowTicks.Value < s_nextPollTicks) return;
                // Poll at ~500 Hz (2 ms) — fast enough for 60 Hz Quantum, tiny CPU overhead.
                s_nextPollTicks = nowTicks.Value + MoonStopwatchTicks.FromMicroseconds(2000).Value;

                if (s_routerPtr != __instance.Pointer)
                {
                    s_routerPtr = __instance.Pointer;
                    s_output = new PlatformOutput(__instance);
                    s_connected = false;
                    s_padState = default;
                    s_lastPacket = uint.MaxValue;
                }

                XINPUT_STATE st = default;
                uint rc = s_xinputGetState((uint)s_slot, &st);
                if (rc != 0)
                {
                    if (s_connected)
                    {
                        s_padState.Release(s_output, nowTicks, s_handle);
                        s_output.UnregisterDevice(s_handle);
                        s_connected = false;
                        s_lastPacket = uint.MaxValue;
                        HookUtil.Log.LogInfo($"[NrftwLocal] M3 XInput slot {s_slot} disconnected");
                    }
                    return;
                }

                if (!s_connected)
                {
                    var meta = new DeviceMetadata(
                        "XInput",
                        DeviceCategory.Gamepad,
                        new Il2CppSystem.Nullable<uint>((uint)s_slot),
                        0x045E,
                        0x028E,
                        $"Xbox Controller {s_slot + 1}",
                        $"nrftw-xinput-{s_slot}",
                        $"xinput://{s_slot}",
                        IntPtr.Zero,
                        new Il2CppSystem.Nullable<uint>());
                    s_handle = s_output.RegisterDevice(meta);
                    s_padState = default;
                    s_lastPacket = uint.MaxValue;
                    s_connected = true;
                    if (Interlocked.Exchange(ref s_m3Logged, 1) == 0)
                        HookUtil.Log.LogInfo($"[NrftwLocal] M3 first poll: XInput slot {s_slot} connected (handle idx={s_handle.Index})");
                    else
                        HookUtil.Log.LogInfo($"[NrftwLocal] M3 XInput slot {s_slot} reconnected (handle idx={s_handle.Index})");
                }

                if (st.dwPacketNumber == s_lastPacket) return;
                s_lastPacket = st.dwPacketNumber;

                var dz = s_deadzone.Outer > 0f ? s_deadzone : GamepadDeadzone.Default;
                PlatformGamepadState next = DecodeXInput(st.Gamepad, dz);
                s_padState.Update(s_output, nowTicks, s_handle, ref next);
                s_padState = next;
            }
            catch (Exception e)
            {
                if (Interlocked.Exchange(ref s_xinputFailedLogged, 1) == 0)
                    HookUtil.Log.LogError($"[NrftwLocal] M3 XInput poll error: {e.GetType().Name}: {e.Message}");
            }
        }

        private static PlatformGamepadState DecodeXInput(XINPUT_GAMEPAD g, GamepadDeadzone dz)
        {
            PlatformGamepadState s = default;
            ushort b = g.wButtons;
            if ((b & 0x0001) != 0) s.Buttons.Flag(GamepadButton.DPadUp);
            if ((b & 0x0002) != 0) s.Buttons.Flag(GamepadButton.DPadDown);
            if ((b & 0x0004) != 0) s.Buttons.Flag(GamepadButton.DPadLeft);
            if ((b & 0x0008) != 0) s.Buttons.Flag(GamepadButton.DPadRight);
            if ((b & 0x0010) != 0) s.Buttons.Flag(GamepadButton.CenterRight);
            if ((b & 0x0020) != 0) s.Buttons.Flag(GamepadButton.CenterLeft);
            if ((b & 0x0040) != 0) s.Buttons.Flag(GamepadButton.StickLeft);
            if ((b & 0x0080) != 0) s.Buttons.Flag(GamepadButton.StickRight);
            if ((b & 0x0100) != 0) s.Buttons.Flag(GamepadButton.BumperLeft);
            if ((b & 0x0200) != 0) s.Buttons.Flag(GamepadButton.BumperRight);
            if ((b & 0x1000) != 0) s.Buttons.Flag(GamepadButton.FaceDown);
            if ((b & 0x2000) != 0) s.Buttons.Flag(GamepadButton.FaceRight);
            if ((b & 0x4000) != 0) s.Buttons.Flag(GamepadButton.FaceLeft);
            if ((b & 0x8000) != 0) s.Buttons.Flag(GamepadButton.FaceUp);

            float lt = g.bLeftTrigger / 255f;
            float rt = g.bRightTrigger / 255f;
            if (lt > TriggerThreshold) s.Buttons.Flag(GamepadButton.TriggerLeft);
            if (rt > TriggerThreshold) s.Buttons.Flag(GamepadButton.TriggerRight);

            float lx = Math.Clamp(g.sThumbLX / 32767f, -1f, 1f);
            float ly = Math.Clamp(g.sThumbLY / 32767f, -1f, 1f);
            float rx = Math.Clamp(g.sThumbRX / 32767f, -1f, 1f);
            float ry = Math.Clamp(g.sThumbRY / 32767f, -1f, 1f);
            dz.Apply(ref lx, ref ly);
            dz.Apply(ref rx, ref ry);

            s.LeftThumbstickX = lx;
            s.LeftThumbstickY = ly;
            s.RightThumbstickX = rx;
            s.RightThumbstickY = ry;
            s.LeftTrigger = lt;
            s.RightTrigger = rt;
            return s;
        }
    }
}
