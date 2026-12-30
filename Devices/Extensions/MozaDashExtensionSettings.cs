using System;
using Azom.Settings;

namespace Azom.Devices.Extensions
{
    /// <summary>
    /// Dashboard-specific settings stored in SimHub device profiles.
    /// Serialized to/from JSON via GetSettings()/SetSettings() on the device extension.
    /// Uses -1 sentinel for "not included" (same convention as MozaProfile).
    /// Colors packed as R&lt;&lt;16 | G&lt;&lt;8 | B.
    /// </summary>
    public class MozaDashExtensionSettings
    {
        // Brightness (0-100)
        public int DashRpmBrightness { get; set; } = -1;
        public int DashFlagsBrightness { get; set; } = -1;
        public int DashDisplayBrightness { get; set; } = -1;
        public int DashDisplayStandbyMin { get; set; } = -1;

        // Indicator/display modes
        public int DashRpmIndicatorMode { get; set; } = -1;
        public int DashFlagsIndicatorMode { get; set; } = -1;
        public int DashRpmDisplayMode { get; set; } = -1;

        // Color arrays (packed as R<<16 | G<<8 | B)
        public int[]? DashRpmColors { get; set; }
        public int[]? DashRpmBlinkColors { get; set; }
        public int[]? DashFlagColors { get; set; }

        /// <summary>
        /// Capture current dash state from the plugin. When <paramref name="profile"/>
        /// is provided, capture from the profile (the new R5 source of truth)
        /// rather than the flat-field path.
        /// </summary>
        public void CaptureFromCurrent(AzomPluginSettings settings, MozaData data,
            MozaDashProfile? profile = null, DevicePageSettings? page = null)
        {
            if (!data.BaseSettingsRead) return;

            if (profile != null)
            {
                DashRpmBrightness     = profile.DashRpmBrightness;
                DashFlagsBrightness   = profile.DashFlagsBrightness;
                DashDisplayBrightness = page?.ScreenBrightness ?? profile.DashDisplayBrightness;
                DashDisplayStandbyMin = page?.ScreenStandbyMin
                    ?? (profile.DashDisplayStandbyMin >= 0 ? profile.DashDisplayStandbyMin : settings.DashDisplayStandbyMin);
                DashRpmColors      = profile.DashRpmColors      ?? MozaProfile.PackColors(data.DashRpmColors);
                DashFlagColors     = profile.DashFlagColors     ?? MozaProfile.PackColors(data.DashFlagColors);
                DashRpmBlinkColors = profile.DashRpmBlinkColors ?? settings.DashRpmBlinkColors;
            }
            else
            {
                DashRpmBrightness = settings.DashRpmBrightness;
                DashFlagsBrightness = settings.DashFlagsBrightness;
                DashDisplayBrightness = settings.DashDisplayBrightness;
                DashDisplayStandbyMin = settings.DashDisplayStandbyMin;
                DashRpmColors = MozaProfile.PackColors(data.DashRpmColors);
                DashRpmBlinkColors = settings.DashRpmBlinkColors;
                DashFlagColors = MozaProfile.PackColors(data.DashFlagColors);
            }
            DashRpmIndicatorMode = data.DashRpmIndicatorMode;
            DashFlagsIndicatorMode = data.DashFlagsIndicatorMode;
            DashRpmDisplayMode = data.DashRpmDisplayMode;
        }

        /// <summary>
        /// One-time migration of this device JSON into the page's profile, FILL-ONLY:
        /// a value lands only where the profile is still unset. Brightness is never
        /// unset (<see cref="BrightnessMax"/>), so it stays the profile's. Indicator and
        /// display modes are device-read state and are not carried. Called once per page
        /// (<c>HardwareApplier.ApplyDashExtensionSettings</c>).
        /// </summary>
        internal void DrainInto(MozaDashProfile profile)
        {
            if (profile.DashDisplayStandbyMin < 0 && DashDisplayStandbyMin >= 0) profile.DashDisplayStandbyMin = DashDisplayStandbyMin;
            if (profile.DashRpmColors      == null && DashRpmColors      != null) profile.DashRpmColors      = (int[])DashRpmColors.Clone();
            if (profile.DashRpmBlinkColors == null && DashRpmBlinkColors != null) profile.DashRpmBlinkColors = (int[])DashRpmBlinkColors.Clone();
            if (profile.DashFlagColors     == null && DashFlagColors     != null) profile.DashFlagColors     = (int[])DashFlagColors.Clone();
        }
    }
}
