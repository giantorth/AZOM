namespace Azom.Settings
{
    /// <summary>
    /// One wheelbase page's ambient LED settings, shared by every profile
    /// (<see cref="DevicePageSettings.BaseAmbient"/>). -1 / null = unset: the plugin
    /// default applies where there is one, else the base keeps its stored value.
    /// Brightness isn't here: the register follows SimHub's LED brightness slider
    /// (<c>AzomPlugin.TickBaseAmbientBrightness</c>).
    /// </summary>
    public sealed class BaseAmbientSettings
    {
        public int StandbyMode { get; set; } = -1;
        public int IndicatorState { get; set; } = -1;
        public int SleepMode { get; set; } = -1;
        public int SleepTimeout { get; set; } = -1;
        public int StartupColor { get; set; } = -1;   // packed RGB
        public int ShutdownColor { get; set; } = -1;  // packed RGB

        // Per-LED palettes, packed RGB, index = strip * BaseModelInfo.MaxLedsPerStrip + led.
        public int[]? IdleColorsConstant { get; set; }
        public int[]? IdleColorsBreath { get; set; }
        public int[]? SleepColors { get; set; }

        // Indexed by standby mode 0..5 (only 2..5 have a register).
        public int[]? StandbyIntervals { get; set; }
        public int SleepBreathInterval { get; set; } = -1;  // ms

        /// <summary>The values a page starts with: the ones its profile held while
        /// they were per profile.</summary>
        internal static BaseAmbientSettings FromProfile(MozaBaseDeviceProfile p) => new BaseAmbientSettings
        {
            StandbyMode = p.BaseAmbientStandbyMode,
            IndicatorState = p.BaseAmbientIndicatorState,
            SleepMode = p.BaseAmbientSleepMode,
            SleepTimeout = p.BaseAmbientSleepTimeout,
            StartupColor = p.BaseAmbientStartupColor,
            ShutdownColor = p.BaseAmbientShutdownColor,
            IdleColorsConstant = DeviceProfileCopy.Arr(p.BaseAmbientIdleColorsConstant),
            IdleColorsBreath = DeviceProfileCopy.Arr(p.BaseAmbientIdleColorsBreath),
            SleepColors = DeviceProfileCopy.Arr(p.BaseAmbientSleepColors),
            StandbyIntervals = DeviceProfileCopy.Arr(p.BaseAmbientStandbyIntervals),
            SleepBreathInterval = p.BaseAmbientSleepBreathInterval,
        };

        internal BaseAmbientSettings Clone()
        {
            var c = (BaseAmbientSettings)MemberwiseClone();
            c.IdleColorsConstant = DeviceProfileCopy.Arr(IdleColorsConstant);
            c.IdleColorsBreath = DeviceProfileCopy.Arr(IdleColorsBreath);
            c.SleepColors = DeviceProfileCopy.Arr(SleepColors);
            c.StandbyIntervals = DeviceProfileCopy.Arr(StandbyIntervals);
            return c;
        }

        /// <summary>Fill the unset scalars from the plugin-wide defaults. Idempotent.</summary>
        internal void SeedDefaults(AzomPluginSettings settings)
        {
            if (StandbyMode    < 0) StandbyMode    = settings.BaseAmbientStandbyMode;
            if (IndicatorState < 0) IndicatorState = settings.BaseAmbientIndicatorState;
            if (SleepMode      < 0) SleepMode      = settings.BaseAmbientSleepMode;
            if (SleepTimeout   < 0) SleepTimeout   = settings.BaseAmbientSleepTimeout;
            if (StartupColor   < 0) StartupColor   = settings.BaseAmbientStartupColor;
            if (ShutdownColor  < 0) ShutdownColor  = settings.BaseAmbientShutdownColor;
        }
    }
}
