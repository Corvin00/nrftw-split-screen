using System;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;

namespace NrftwLocal
{
    /// <summary>Tools shared by the hooks: protected patching and raw reads of IL2CPP fields.</summary>
    internal static class HookUtil
    {
        internal static ManualLogSource Log => Plugin.Instance.Log;

        /// <summary>
        /// Applies a Harmony patch inside a try/catch and logs "hook X OK" or "hook X FAILED: reason".
        /// Never throws: a missing hook must not crash the plugin.
        /// </summary>
        internal static bool TryPatch(Harmony harmony, string hookName, Func<MethodBase> target,
            Type patchType, string prefix = null, string postfix = null)
        {
            try
            {
                MethodBase original = target();
                if (original == null)
                    throw new MissingMethodException("target method not found in the interop");

                HarmonyMethod pre = prefix != null ? new HarmonyMethod(AccessTools.Method(patchType, prefix)) : null;
                HarmonyMethod post = postfix != null ? new HarmonyMethod(AccessTools.Method(patchType, postfix)) : null;
                harmony.Patch(original, prefix: pre, postfix: post);
                Log.LogInfo($"[NrftwLocal] hook {hookName} OK ({original.DeclaringType?.FullName}.{original.Name})");
                return true;
            }
            catch (Exception e)
            {
                Log.LogError($"[NrftwLocal] hook {hookName} FAILED: {e.GetType().Name}: {e.Message}");
                return false;
            }
        }

        /// <summary>Offset (object header included) of a field of an IL2CPP class, or -1 if not found.</summary>
        internal static int FieldOffset(IntPtr klass, string fieldName)
        {
            if (klass == IntPtr.Zero) return -1;
            IntPtr field = IL2CPP.GetIl2CppField(klass, fieldName);
            if (field == IntPtr.Zero) return -1;
            return (int)IL2CPP.il2cpp_field_get_offset(field);
        }

        /// <summary>Reads one byte at the address of the IL2CPP object (boxed for a struct) + offset.</summary>
        internal static unsafe byte ReadByte(Il2CppObjectBase obj, int offset)
        {
            IntPtr p = obj.Pointer;
            if (p == IntPtr.Zero || offset < 0) throw new InvalidOperationException("invalid pointer or offset");
            return *(byte*)((nint)p + offset);
        }
    }
}
