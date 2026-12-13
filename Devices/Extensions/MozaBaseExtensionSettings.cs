using Azom.Settings;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Azom.Devices.Extensions
{
    /// <summary>
    /// Wheel-base ambient LED settings stored in SimHub device profiles.
    /// Serialized to/from JSON via GetSettings()/SetSettings() on the device extension.
    /// Uses -1 sentinel for "not included" (same convention as MozaProfile / MozaDashExtensionSettings).
    /// Colors packed as R&lt;&lt;16 | G&lt;&lt;8 | B.
    /// </summary>
    public class MozaBaseExtensionSettings
    {
        public int BaseAmbientBrightness { get; set; } = -1;       // 0..100 (percent)
        public int BaseAmbientStandbyMode { get; set; } = -1;      // 0=off, 1=constant, 2=breathing, 3=cycle, 4=rainbow, 5=sand flow
        public int BaseAmbientIndicatorState { get; set; } = -1;   // 0/1
        public int BaseAmbientSleepMode { get; set; } = -1;        // 0/1
        public int BaseAmbientSleepTimeout { get; set; } = -1;
        public int BaseAmbientStartupColor { get; set; } = -1;     // packed RGB
        public int BaseAmbientShutdownColor { get; set; } = -1;    // packed RGB

        /// <summary>
        /// One-shot marker: the ShakeIt Haptics section's stock all-channels-on
        /// defaults have been narrowed to a single oscillator for this device
        /// instance. Persisted so the pass runs once on a fresh device and never
        /// re-clobbers channel choices the user makes afterwards.
        /// </summary>
        public bool LfeChannelDefaultsNormalized { get; set; }

        /// <summary>
        /// One-shot marker: the pre-1.6 wheelbase device's settings have been carried
        /// into this device instance, or deliberately skipped because it was already
        /// configured. Latched either way so the import is attempted exactly once per
        /// device instance and can never overwrite later user edits.
        /// See <see cref="LegacyBaseDeviceMigration"/>.
        /// </summary>
        public bool LegacyLfeImported { get; set; }

        /// <summary>
        /// The device's ShakeIt Haptics section, held while its definition has no
        /// HapticsFeature (Wheelbase LFE on the plugin tab) — SimHub drops a missing
        /// section's settings on save. Null when there is nothing to hand back.
        /// See MozaBaseDeviceExtension.BackUpHapticsFromSavedFile.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public JToken? HapticsBackup { get; set; }

        /// <summary>
        /// Capture current base ambient state from the plugin. When
        /// <paramref name="profile"/> is provided, prefer profile values over
        /// the flat-field fallback — the new R5 source of truth.
        /// </summary>
        public void CaptureFromCurrent(AzomPluginSettings settings, MozaData data,
            MozaBaseDeviceProfile? profile = null)
        {
            int Pick(int p, int s) => p >= 0 ? p : s;
            if (profile != null)
            {
                BaseAmbientBrightness     = profile.BaseAmbientBrightness;
                BaseAmbientStandbyMode    = Pick(profile.BaseAmbientStandbyMode,    settings.BaseAmbientStandbyMode);
                BaseAmbientIndicatorState = Pick(profile.BaseAmbientIndicatorState, settings.BaseAmbientIndicatorState);
                BaseAmbientSleepMode      = Pick(profile.BaseAmbientSleepMode,      settings.BaseAmbientSleepMode);
                BaseAmbientSleepTimeout   = Pick(profile.BaseAmbientSleepTimeout,   settings.BaseAmbientSleepTimeout);
                BaseAmbientStartupColor   = Pick(profile.BaseAmbientStartupColor,   settings.BaseAmbientStartupColor);
                BaseAmbientShutdownColor  = Pick(profile.BaseAmbientShutdownColor,  settings.BaseAmbientShutdownColor);
            }
            else
            {
                BaseAmbientBrightness = settings.BaseAmbientBrightness;
                BaseAmbientStandbyMode = settings.BaseAmbientStandbyMode;
                BaseAmbientIndicatorState = settings.BaseAmbientIndicatorState;
                BaseAmbientSleepMode = settings.BaseAmbientSleepMode;
                BaseAmbientSleepTimeout = settings.BaseAmbientSleepTimeout;
                BaseAmbientStartupColor = settings.BaseAmbientStartupColor;
                BaseAmbientShutdownColor = settings.BaseAmbientShutdownColor;
            }
        }

        /// <summary>
        /// Apply these settings into the active profile (single source of truth)
        /// and mirror into <paramref name="data"/> so the UI sees them immediately.
        /// Does NOT write to hardware — caller routes through
        /// <c>ApplyBaseAmbientToHardware</c> after this.
        /// </summary>
        public void ApplyTo(AzomPluginSettings settings, MozaData data, MozaBaseDeviceProfile? profile = null)
        {
            if (BaseAmbientBrightness     >= 0) data.BaseAmbientBrightness     = BaseAmbientBrightness;
            if (BaseAmbientStandbyMode    >= 0) data.BaseAmbientStandbyMode    = BaseAmbientStandbyMode;
            if (BaseAmbientIndicatorState >= 0) data.BaseAmbientIndicatorState = BaseAmbientIndicatorState;
            if (BaseAmbientSleepMode      >= 0) data.BaseAmbientSleepMode      = BaseAmbientSleepMode;
            if (BaseAmbientSleepTimeout   >= 0) data.BaseAmbientSleepTimeout   = BaseAmbientSleepTimeout;
            if (BaseAmbientStartupColor   >= 0) UnpackColor(BaseAmbientStartupColor,  data.BaseAmbientStartupColor);
            if (BaseAmbientShutdownColor  >= 0) UnpackColor(BaseAmbientShutdownColor, data.BaseAmbientShutdownColor);

            if (profile == null) return;
            if (BaseAmbientBrightness     >= 0) profile.BaseAmbientBrightness     = BaseAmbientBrightness;
            if (BaseAmbientStandbyMode    >= 0) profile.BaseAmbientStandbyMode    = BaseAmbientStandbyMode;
            if (BaseAmbientIndicatorState >= 0) profile.BaseAmbientIndicatorState = BaseAmbientIndicatorState;
            if (BaseAmbientSleepMode      >= 0) profile.BaseAmbientSleepMode      = BaseAmbientSleepMode;
            if (BaseAmbientSleepTimeout   >= 0) profile.BaseAmbientSleepTimeout   = BaseAmbientSleepTimeout;
            if (BaseAmbientStartupColor   >= 0) profile.BaseAmbientStartupColor   = BaseAmbientStartupColor;
            if (BaseAmbientShutdownColor  >= 0) profile.BaseAmbientShutdownColor  = BaseAmbientShutdownColor;
        }

        private static void UnpackColor(int packed, byte[] dst)
        {
            dst[0] = (byte)((packed >> 16) & 0xFF);
            dst[1] = (byte)((packed >> 8) & 0xFF);
            dst[2] = (byte)(packed & 0xFF);
        }
    }
}
