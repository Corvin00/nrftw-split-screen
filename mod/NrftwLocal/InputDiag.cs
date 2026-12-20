using System;
using System.Text;
using HarmonyLib;
using Moon.Forsaken;
using Moon.TheLoop;

namespace NrftwLocal
{
    /// <summary>
    /// T-046: read-only diagnostic of the loss of controls (player 1's gamepad lost when player 2 dies).
    /// QuantumLocalInputSource.PumpInput (RVA 0x9273F80) clears the input if: blocking overlay, open menu,
    /// map being changed, or camera outside its gameplay mode. The reads also depend on RevisedInput's action categories
    /// and locks. One line is written when any of these states changes; nothing is modified.
    /// </summary>
    internal static class InputDiag
    {
        private const int MaxLines = 400; // log limit
        private static int s_lines;
        private static long s_next;
        private static bool s_pumped, s_errorLogged;
        private static string s_last = "";

        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            HookUtil.TryPatch(harmony, "diag QuantumLocalInputSource.OnUpdate",
                () => AccessTools.Method(typeof(QuantumLocalInputSource), nameof(QuantumLocalInputSource.OnUpdate), Type.EmptyTypes),
                typeof(InputDiag), prefix: nameof(OnUpdate_Prefix));
            HookUtil.TryPatch(harmony, "diag QuantumLocalInputSource.PumpInput",
                () => AccessTools.Method(typeof(QuantumLocalInputSource), nameof(QuantumLocalInputSource.PumpInput), new[] { typeof(QuantumLocalInputSource) }),
                typeof(InputDiag), postfix: nameof(PumpInput_Postfix));
        }

        // Called by PumpInput only if no blocking condition is true.
        private static void OnUpdate_Prefix() { s_pumped = true; }

        private static void PumpInput_Postfix()
        {
            bool pumped = s_pumped;
            s_pumped = false;
            long now = Environment.TickCount64;
            if (now < s_next || s_lines >= MaxLines) return;
            s_next = now + 100;
            try
            {
                string state = Describe(pumped);
                if (state == s_last) return;
                s_last = state;
                s_lines++;
                HookUtil.Log.LogInfo($"[NrftwLocal] input {DateTime.UtcNow:HH:mm:ss.fff}Z {state}" + (s_lines == MaxLines ? " (last line: limit reached)" : ""));
            }
            catch (Exception e)
            {
                if (s_errorLogged) return;
                s_errorLogged = true;
                HookUtil.Log.LogWarning($"[NrftwLocal] input diagnostic: {e.GetType().Name}: {e.Message}");
            }
        }

        private static string Describe(bool pumped)
        {
            var sb = new StringBuilder(pumped ? "controls=YES" : "controls=NO");
            var vf = ViewFrame.Active;
            var api = vf?.Players.Item2;
            if (api == null) return sb.Append(" views=none").ToString();

            if (api.TryGetLocalPlayerRef(out var pr) && api.TryGetPlayerControllerView(pr, out var pcv) && pcv != null)
                sb.Append(" superposition=").Append(pcv.OverlayBlockingInput ? 1 : 0);
            else sb.Append(" local_player=missing");

            if (api.TryGetBoundMenu(out var menu) && menu != null)
            {
                var st = menu.CurrentState;
                bool closed = st != null && menu.ClosedState != null && st.Pointer == menu.ClosedState.Pointer;
                sb.Append(" menu=").Append(st == null ? "null" : closed ? "closed" : new Il2CppSystem.Object(st.Pointer).GetIl2CppType().Name);
            }
            else sb.Append(" menu=missing");

            if (api.TryGetBoundCamera(out var cam) && cam != null)
                sb.Append(" camera=").Append(cam.Mode).Append('/').Append(cam.DefaultGameplayMode);
            else sb.Append(" camera=missing");

            var game = vf.Players.Item1?.Game;
            if (game != null) sb.Append(" session=").Append(game.State);

            var ri = Core.Revised_Input;
            if (ri == null) return sb.Append(" RevisedInput=null").ToString();
            sb.Append(" game=").Append(ri.GetCategoryActiveState(1) ? 1 : 0)
              .Append(" ui=").Append(ri.GetCategoryActiveState(2) ? 1 : 0)
              .Append(" cinematic=").Append(ri.CinematicLock ? 1 : 0)
              .Append(" scrutation=").Append(ri.Polling ? 1 : 0)
              .Append(" focusWindows=").Append(UnityEngine.Application.isFocused ? 1 : 0)
              .Append(" style=").Append(ri.CurrentInputStyleDetected);
            var pad = ri.Control?.revisedController;
            if (pad == null) return sb.Append(" manette=null").ToString();
            int i = pad.gamepadIndex;
            var slots = pad.m_xInputStateContainers;
            sb.Append(" gamepad=").Append(i).Append(slots != null && i >= 0 && i < slots.Length && slots[i] != null && slots[i].isConnected ? ":connected" : ":MISSING");
            return sb.ToString();
        }
    }
}
