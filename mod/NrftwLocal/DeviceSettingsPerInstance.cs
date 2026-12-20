using System;
using HarmonyLib;
using UnityEngine;

namespace NrftwLocal
{
    /// <summary>
    /// T-055: device settings (volumes, background sound, display, quality) specific to each instance.
    /// The game keeps them in PlayerPrefs, hence in the registry, under a single key "DeviceSettings_Key"
    /// (SettingsSaveAPI.GetDeviceSettingsOrDefault 0x90C48D0 and SaveDeviceSettings 0x90C4C40): the last instance to save
    /// imposes its settings on the others, and on the game outside co-op. Here that key, and only that one, becomes "DeviceSettings_Key.nrftw-instN".
    /// First read: the common value is copied, so as not to restart from the default settings. The original key is
    /// never written by an instance. Installed only with --nrftw-instance=N; uninstall-mod.ps1 removes these values.
    /// </summary>
    internal static class DeviceSettingsPerInstance
    {
        private const string Key = "DeviceSettings_Key";
        private static string s_key;
        private static bool s_ready;
        [ThreadStatic] private static bool t_bypass;

        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            s_key = $"{Key}.nrftw-inst{Instance.Number}";
            HookUtil.TryPatch(harmony, "D1 PlayerPrefs.HasKey (device settings per instance)",
                () => AccessTools.Method(typeof(PlayerPrefs), "HasKey", new[] { typeof(string) }), typeof(DeviceSettingsPerInstance), prefix: nameof(Key_Prefix));
            HookUtil.TryPatch(harmony, "D2 PlayerPrefs.GetString (device settings per instance)",
                () => AccessTools.Method(typeof(PlayerPrefs), "GetString", new[] { typeof(string), typeof(string) }), typeof(DeviceSettingsPerInstance), prefix: nameof(Key_Prefix));
            HookUtil.TryPatch(harmony, "D3 PlayerPrefs.SetString (device settings per instance)",
                () => AccessTools.Method(typeof(PlayerPrefs), "SetString", new[] { typeof(string), typeof(string) }), typeof(DeviceSettingsPerInstance), prefix: nameof(Key_Prefix));
        }

        private static void Key_Prefix(ref string key)
        {
            if (t_bypass || key != Key) return;
            if (!s_ready) Migrate();
            key = s_key;
        }

        private static void Migrate()
        {
            s_ready = true;
            t_bypass = true;
            try
            {
                if (PlayerPrefs.HasKey(s_key)) HookUtil.Log.LogInfo($"[NrftwLocal] device settings: specific to instance {Instance.Number}");
                else if (PlayerPrefs.HasKey(Key))
                {
                    PlayerPrefs.SetString(s_key, PlayerPrefs.GetString(Key, ""));
                    HookUtil.Log.LogInfo($"[NrftwLocal] device settings: common settings copied for instance {Instance.Number}");
                }
                else HookUtil.Log.LogInfo("[NrftwLocal] device settings: no existing settings, game defaults");
            }
            catch (Exception e) { HookUtil.Log.LogError($"[NrftwLocal] device settings: copy failed: {e.GetType().Name}: {e.Message}"); }
            finally { t_bypass = false; }
        }
    }
}
