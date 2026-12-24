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

        /// <summary>Mirror the page's ambient settings, falling back to the plugin-wide
        /// defaults.</summary>
        public void CaptureFromCurrent(AzomPluginSettings settings, BaseAmbientSettings? ambient)
        {
            int Pick(int? p, int s) => p >= 0 ? p.Value : s;
            BaseAmbientStandbyMode    = Pick(ambient?.StandbyMode,    settings.BaseAmbientStandbyMode);
            BaseAmbientIndicatorState = Pick(ambient?.IndicatorState, settings.BaseAmbientIndicatorState);
            BaseAmbientSleepMode      = Pick(ambient?.SleepMode,      settings.BaseAmbientSleepMode);
            BaseAmbientSleepTimeout   = Pick(ambient?.SleepTimeout,   settings.BaseAmbientSleepTimeout);
            BaseAmbientStartupColor   = Pick(ambient?.StartupColor,   settings.BaseAmbientStartupColor);
            BaseAmbientShutdownColor  = Pick(ambient?.ShutdownColor,  settings.BaseAmbientShutdownColor);
        }

        /// <summary>
        /// One-time migration of this device JSON into the page's ambient settings,
        /// FILL-ONLY: a value lands only where they are still unset. Called once per page
        /// (<c>HardwareApplier.ApplyBaseExtensionSettings</c>).
        /// </summary>
        internal void DrainInto(BaseAmbientSettings ambient)
        {
            if (ambient.StandbyMode    < 0) ambient.StandbyMode    = BaseAmbientStandbyMode;
            if (ambient.IndicatorState < 0) ambient.IndicatorState = BaseAmbientIndicatorState;
            if (ambient.SleepMode      < 0) ambient.SleepMode      = BaseAmbientSleepMode;
            if (ambient.SleepTimeout   < 0) ambient.SleepTimeout   = BaseAmbientSleepTimeout;
            if (ambient.StartupColor   < 0) ambient.StartupColor   = BaseAmbientStartupColor;
            if (ambient.ShutdownColor  < 0) ambient.ShutdownColor  = BaseAmbientShutdownColor;
        }
    }
}
