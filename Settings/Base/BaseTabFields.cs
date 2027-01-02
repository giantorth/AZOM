using System;
using System.Collections.Generic;

namespace Azom.Settings
{
    /// <summary>
    /// The wheelbase settings the Base tab edits (motor, FFB, effects, EQ, output
    /// curve, gearshift), on the base's <see cref="MozaBaseDeviceProfile"/>; the legacy
    /// <see cref="MozaProfile"/> still has them for the split. -1 (EQ: -1000) = not set.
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

    /// <summary>Copy, store and fill for <see cref="IBaseTabFields"/>, over <see cref="BaseSettingTable"/>.</summary>
    internal static class BaseTabFields
    {
        internal const int Unset = -1;
        internal const int EqUnset = -1000;

        public static void Copy(IBaseTabFields from, IBaseTabFields to)
        {
            foreach (var f in BaseSettingTable.ProfileFields)
                f.Set!(to, f.Get!(from));
        }

        /// <summary>Store one edited setting by its write command. False for a command that
        /// isn't a profile setting.</summary>
        public static bool Store(IBaseTabFields p, string writeCommand, int value)
        {
            var f = Array.Find(BaseSettingTable.ProfileFields, x => x.WriteCommand == writeCommand);
            if (f == null) return false;
            f.Set!(p, value);
            return true;
        }

        /// <summary>Change one setting to <paramref name="to"/> if it still is <paramref name="from"/>.</summary>
        public static void Replace(IBaseTabFields p, string writeCommand, int from, int to)
        {
            var f = Array.Find(BaseSettingTable.ProfileFields, x => x.WriteCommand == writeCommand);
            if (f != null && f.Get!(p) == from) f.Set!(p, to);
        }

        /// <summary>Give every unset setting this base has the value <paramref name="own"/>
        /// has for its name. Returns how many were filled; the names that stay unset go to
        /// <paramref name="left"/>.</summary>
        public static int FillUnset(IBaseTabFields p, MozaData data, Func<string, int?> own, ICollection<string> left)
        {
            int filled = 0;
            foreach (var f in BaseSettingTable.ProfileFields)
            {
                if (f.Get!(p) != f.Unset || !f.IsSupported(data)) continue;
                // No control sets max-angle on its own: it follows the rotation limit.
                int? v = f == BaseSettingTable.MaxAngle && p.Limit >= 0 ? p.Limit : own(f.Name) ?? f.Default;
                if (v.HasValue) { f.Set!(p, v.Value); filled++; }
                else left.Add(f.Name);
            }
            return filled;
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
