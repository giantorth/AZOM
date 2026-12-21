using System.Linq;
using System;

namespace Azom.Settings
{
    /// <summary>
    /// The wheelbase settings the Base tab edits (motor, FFB, effects, EQ, output
    /// curve, gearshift). Carried by the main <see cref="MozaProfile"/>, or by the
    /// attached base's <see cref="MozaBaseDeviceProfile"/> while they live on the
    /// device page (<see cref="BaseSettingsHome"/>). -1 (EQ: -1000) = leave the
    /// base's value alone.
    /// </summary>
    public interface IBaseTabFields
    {
        string Name { get; }

        int Limit { get; set; }
        int MaxAngle { get; set; }
        int FfbStrength { get; set; }
        int Interpolation { get; set; }
        int Torque { get; set; }
        int Speed { get; set; }
        int Damper { get; set; }
        int Friction { get; set; }
        int Inertia { get; set; }
        int Spring { get; set; }
        int SpeedDamping { get; set; }
        int SpeedDampingPoint { get; set; }
        int SoftLimitStiffness { get; set; }
        int SoftLimitStrength { get; set; }
        int SoftLimitRetain { get; set; }
        int FfbReverse { get; set; }
        int Protection { get; set; }
        int FfbStyle { get; set; }

        int GameDamper { get; set; }
        int GameFriction { get; set; }
        int GameInertia { get; set; }
        int GameSpring { get; set; }

        int GearshiftVibration { get; set; }
        int TempStrategy { get; set; }

        int Equalizer1 { get; set; }
        int Equalizer2 { get; set; }
        int Equalizer3 { get; set; }
        int Equalizer4 { get; set; }
        int Equalizer5 { get; set; }
        int Equalizer6 { get; set; }
        int Equalizer7 { get; set; }
        int Equalizer8 { get; set; }
        int Equalizer9 { get; set; }
        int Equalizer10 { get; set; }
        int RoadSensitivity { get; set; }

        int FfbCurveX1 { get; set; }
        int FfbCurveX2 { get; set; }
        int FfbCurveX3 { get; set; }
        int FfbCurveX4 { get; set; }
        int FfbCurveY1 { get; set; }
        int FfbCurveY2 { get; set; }
        int FfbCurveY3 { get; set; }
        int FfbCurveY4 { get; set; }
        int FfbCurveY5 { get; set; }

        // Plugin-side gearshift event coalescing (GearshiftDetector).
        int GearshiftVibrateOnNeutral { get; set; }
        int GearshiftDebounceMs { get; set; }
    }

    /// <summary>Copy, clear and capture for <see cref="IBaseTabFields"/>, over <see cref="BaseSettingTable"/>.</summary>
    internal static class BaseTabFields
    {
        internal const int Unset = -1;
        internal const int EqUnset = -1000;

        public static void Copy(IBaseTabFields from, IBaseTabFields to)
        {
            foreach (var f in BaseSettingTable.ProfileFields)
                f.Set!(to, f.Get!(from));
        }

        /// <summary>Every field back to "leave the base alone".</summary>
        public static void Clear(IBaseTabFields p)
        {
            foreach (var f in BaseSettingTable.ProfileFields)
                f.Set!(p, f.Unset);
        }

        /// <summary>True when any field holds a value (not a sentinel).</summary>
        public static bool HasAny(IBaseTabFields p)
            => BaseSettingTable.ProfileFields.Any(f => f.Get!(p) != f.Unset);

        /// <summary>
        /// Capture the device-read base state into <paramref name="p"/>. The
        /// gearshift coalescing pair is written by its UI handlers, not captured.
        /// </summary>
        public static void CaptureFromCurrent(IBaseTabFields p, MozaData data)
        {
            foreach (var f in BaseSettingTable.ProfileFields)
            {
                switch (f.Kind)
                {
                    // These carry the -1 sentinel until the base reports them, so
                    // capturing an unread field stores -1 and every downstream write
                    // skips it. Ungated on purpose: a value the user just set in the UI
                    // must reach the profile even on a base that never answered its
                    // read sweep. A base without a register must not wipe a value saved
                    // on one that has it.
                    case BaseFieldKind.Register:
                        if (f.IsSupported(data)) f.Set!(p, f.DataGet!(data));
                        break;
                    // EQ and the FFB curve default to real neutral values (flat / linear),
                    // not a sentinel, so they need the read gate: capturing them unread
                    // would overwrite the base's own curve on the next apply. Bands 7-10
                    // only on 10-band firmware.
                    case BaseFieldKind.Equalizer:
                    case BaseFieldKind.CurveX:
                    case BaseFieldKind.CurveY:
                        if (data.BaseSettingsRead && f.IsSupported(data)) f.Set!(p, f.DataGet!(data));
                        break;
                }
            }
        }

        /// <summary>
        /// A profile with all core base settings at zero was captured from
        /// uninitialized device data (first-launch race). Reset its registers to
        /// sentinels so they're skipped and the device keeps its own values. True
        /// when reset.
        /// </summary>
        public static bool ResetIfZeroed(IBaseTabFields p)
        {
            if (p.Limit != 0 || p.FfbStrength != 0 || p.Torque != 0 || p.Speed != 0) return false;
            foreach (var f in BaseSettingTable.ProfileFields)
                if (f.Kind == BaseFieldKind.Register) f.Set!(p, Unset);
            return true;
        }
    }
}
