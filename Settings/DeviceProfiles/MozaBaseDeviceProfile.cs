using System.Windows.Controls;
using Newtonsoft.Json;
using SimHub.Plugins.ProfilesCommon;

namespace Azom.Settings
{
    /// <summary>
    /// One wheelbase model's settings per game, in that base page's own profile
    /// store (<see cref="DeviceProfileRegistry.Bases"/>, keyed by the base page
    /// GUID): its ambient LEDs, plus the Base tab's settings while
    /// <see cref="BaseSettingsHome"/> keeps them here (otherwise on the main
    /// <see cref="MozaProfile"/>). -1 / null = leave the base's stored value alone,
    /// except brightness, which is never unset (<see cref="BrightnessMax"/>).
    /// </summary>
    public class MozaBaseDeviceProfile
        : ProfileBase<MozaBaseDeviceProfile, MozaBaseDeviceProfileStore>,
          IProfile, IProfile<MozaBaseDeviceProfile, MozaBaseDeviceProfileStore>,
          IBaseTabFields
    {
        [JsonIgnore]
        public override Control ProfileContentControl => null!;

        private int _baseAmbientBrightness = BrightnessMax.Percent;
        public int BaseAmbientBrightness { get => _baseAmbientBrightness; set => _baseAmbientBrightness = BrightnessMax.Fill(value, BrightnessMax.Percent); }
        public int BaseAmbientStandbyMode { get; set; } = -1;
        public int BaseAmbientIndicatorState { get; set; } = -1;
        public int BaseAmbientSleepMode { get; set; } = -1;
        public int BaseAmbientSleepTimeout { get; set; } = -1;
        public int BaseAmbientStartupColor { get; set; } = -1;   // packed RGB
        public int BaseAmbientShutdownColor { get; set; } = -1;  // packed RGB

        // Per-LED palettes, stride BaseModelInfo.MaxLedsPerStrip (see MozaProfile).
        public int[]? BaseAmbientIdleColorsConstant { get; set; }
        public int[]? BaseAmbientIdleColorsBreath { get; set; }
        public int[]? BaseAmbientSleepColors { get; set; }

        // Indexed by standby mode 0..5 (only 2..5 have a register).
        public int[]? BaseAmbientStandbyIntervals { get; set; }
        public int BaseAmbientSleepBreathInterval { get; set; } = -1;  // ms

        // ===== Base tab (IBaseTabFields; same units as MozaProfile) =====
        public int Limit { get; set; } = -1;
        public int MaxAngle { get; set; } = -1;
        public int FfbStrength { get; set; } = -1;
        public int Interpolation { get; set; } = -1;
        public int Torque { get; set; } = -1;
        public int Speed { get; set; } = -1;
        public int Damper { get; set; } = -1;
        public int Friction { get; set; } = -1;
        public int Inertia { get; set; } = -1;
        public int Spring { get; set; } = -1;
        public int SpeedDamping { get; set; } = -1;
        public int SpeedDampingPoint { get; set; } = -1;
        public int SoftLimitStiffness { get; set; } = -1;
        public int SoftLimitStrength { get; set; } = -1;
        public int SoftLimitRetain { get; set; } = -1;
        public int FfbReverse { get; set; } = -1;
        public int Protection { get; set; } = -1;
        public int FfbStyle { get; set; } = -1;
        public int GameDamper { get; set; } = -1;
        public int GameFriction { get; set; } = -1;
        public int GameInertia { get; set; } = -1;
        public int GameSpring { get; set; } = -1;
        public int GearshiftVibration { get; set; } = -1;
        public int TempStrategy { get; set; } = -1;
        public int Equalizer1 { get; set; } = BaseTabFields.EqUnset;
        public int Equalizer2 { get; set; } = BaseTabFields.EqUnset;
        public int Equalizer3 { get; set; } = BaseTabFields.EqUnset;
        public int Equalizer4 { get; set; } = BaseTabFields.EqUnset;
        public int Equalizer5 { get; set; } = BaseTabFields.EqUnset;
        public int Equalizer6 { get; set; } = BaseTabFields.EqUnset;
        public int Equalizer7 { get; set; } = BaseTabFields.EqUnset;
        public int Equalizer8 { get; set; } = BaseTabFields.EqUnset;
        public int Equalizer9 { get; set; } = BaseTabFields.EqUnset;
        public int Equalizer10 { get; set; } = BaseTabFields.EqUnset;
        public int RoadSensitivity { get; set; } = -1;
        public int FfbCurveX1 { get; set; } = -1;
        public int FfbCurveX2 { get; set; } = -1;
        public int FfbCurveX3 { get; set; } = -1;
        public int FfbCurveX4 { get; set; } = -1;
        public int FfbCurveY1 { get; set; } = -1;
        public int FfbCurveY2 { get; set; } = -1;
        public int FfbCurveY3 { get; set; } = -1;
        public int FfbCurveY4 { get; set; } = -1;
        public int FfbCurveY5 { get; set; } = -1;
        public int GearshiftVibrateOnNeutral { get; set; } = -1;
        public int GearshiftDebounceMs { get; set; } = -1;

        public override void CopyProfilePropertiesFrom(MozaBaseDeviceProfile p)
        {
            if (p == null) return;
            BaseTabFields.Copy(p, this);
            BaseAmbientBrightness = p.BaseAmbientBrightness;
            BaseAmbientStandbyMode = p.BaseAmbientStandbyMode;
            BaseAmbientIndicatorState = p.BaseAmbientIndicatorState;
            BaseAmbientSleepMode = p.BaseAmbientSleepMode;
            BaseAmbientSleepTimeout = p.BaseAmbientSleepTimeout;
            BaseAmbientStartupColor = p.BaseAmbientStartupColor;
            BaseAmbientShutdownColor = p.BaseAmbientShutdownColor;
            BaseAmbientIdleColorsConstant = DeviceProfileCopy.Arr(p.BaseAmbientIdleColorsConstant);
            BaseAmbientIdleColorsBreath = DeviceProfileCopy.Arr(p.BaseAmbientIdleColorsBreath);
            BaseAmbientSleepColors = DeviceProfileCopy.Arr(p.BaseAmbientSleepColors);
            BaseAmbientStandbyIntervals = DeviceProfileCopy.Arr(p.BaseAmbientStandbyIntervals);
            BaseAmbientSleepBreathInterval = p.BaseAmbientSleepBreathInterval;
        }

        /// <summary>Fill sentinels from the plugin-wide defaults. Idempotent.</summary>
        public void SeedBaselineFromFlatFields(AzomPluginSettings settings)
        {
            if (settings == null) return;
            if (BaseAmbientStandbyMode    < 0) BaseAmbientStandbyMode    = settings.BaseAmbientStandbyMode;
            if (BaseAmbientIndicatorState < 0) BaseAmbientIndicatorState = settings.BaseAmbientIndicatorState;
            if (BaseAmbientSleepMode      < 0) BaseAmbientSleepMode      = settings.BaseAmbientSleepMode;
            if (BaseAmbientSleepTimeout   < 0) BaseAmbientSleepTimeout   = settings.BaseAmbientSleepTimeout;
            if (BaseAmbientStartupColor   < 0) BaseAmbientStartupColor   = settings.BaseAmbientStartupColor;
            if (BaseAmbientShutdownColor  < 0) BaseAmbientShutdownColor  = settings.BaseAmbientShutdownColor;
        }
    }

    public class MozaBaseDeviceProfileStore
        : ActiveProfileTrackingStore<MozaBaseDeviceProfile, MozaBaseDeviceProfileStore>,
          IProfileSettings<MozaBaseDeviceProfile>, IProfileSettings
    {
        public override string FileFilter => "Moza wheelbase profile (*.shmozabase)|*.shmozabase";

        public override void InitProfile(MozaBaseDeviceProfile p) { }
    }
}
