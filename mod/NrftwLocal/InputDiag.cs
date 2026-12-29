using System;
using System.Text;
using HarmonyLib;
using Moon.Forsaken;
using Moon.Forsaken.Inputs;
using Moon.TheLoop;

namespace NrftwLocal
{
    /// <summary>
    /// T-046 (adapted for MoonInput on experimental build): read-only diagnostic of control state changes.
    /// </summary>
    internal static class InputDiag
    {
        private const int MaxLines = 400;
        private static int s_lines;
        private static long s_next;
        private static bool s_errorLogged;
        private static string s_last = "";

        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            HookUtil.TryPatch(harmony, "diag MoonInputAPI.UpdateMainThread",
                () => AccessTools.Method(typeof(MoonInputAPI), nameof(MoonInputAPI.UpdateMainThread), Type.EmptyTypes),
                typeof(InputDiag), postfix: nameof(Update_Postfix));
        }

        private static void Update_Postfix()
        {
            long now = Environment.TickCount64;
            if (now < s_next || s_lines >= MaxLines) return;
            s_next = now + 250;
            try
            {
                string state = Describe();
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

        private static string Describe()
        {
            var sb = new StringBuilder();
            var vf = ViewFrame.ActiveNoAssertMaybeNull;
            var api = vf?.Players;
            if (api == null) return "views=none";

            if (api.TryGetLocalPlayerRef(out var pr) && api.TryGetPlayerControllerView(pr, out var pcv) && pcv != null)
                sb.Append("overlay=").Append(pcv.OverlayBlockingInput ? 1 : 0);
            else sb.Append("local_player=missing");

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

            var sess = vf.GetQtnSession();
            if (sess != null) sb.Append(" session=").Append(sess.State);

            var mi = vf.Input;
            if (mi != null)
                sb.Append(" viewState=").Append(mi.View != null ? mi.View.EvaluatedState.ToString() : "null")
                  .Append(" wasFocused=").Append(mi.m_wasFocused ? 1 : 0);

            sb.Append(" focusWindows=").Append(UnityEngine.Application.isFocused ? 1 : 0)
              .Append(" xinputSlot=").Append(InputHooks.AssignedSlot)
              .Append(InputHooks.PadConnected ? ":connected" : ":disconnected");
            return sb.ToString();
        }
    }
}
