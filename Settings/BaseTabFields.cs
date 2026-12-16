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

    /// <summary>The one field list for <see cref="IBaseTabFields"/>: copy, clear, capture.</summary>
    internal static class BaseTabFields
    {
        internal const int Unset = -1;
        internal const int EqUnset = -1000;

        public static void Copy(IBaseTabFields from, IBaseTabFields to)
        {
            to.Limit = from.Limit; to.MaxAngle = from.MaxAngle;
            to.FfbStrength = from.FfbStrength; to.Interpolation = from.Interpolation;
            to.Torque = from.Torque; to.Speed = from.Speed;
            to.Damper = from.Damper; to.Friction = from.Friction;
            to.Inertia = from.Inertia; to.Spring = from.Spring;
            to.SpeedDamping = from.SpeedDamping; to.SpeedDampingPoint = from.SpeedDampingPoint;
            to.SoftLimitStiffness = from.SoftLimitStiffness; to.SoftLimitStrength = from.SoftLimitStrength;
            to.SoftLimitRetain = from.SoftLimitRetain;
            to.FfbReverse = from.FfbReverse; to.Protection = from.Protection;
            to.FfbStyle = from.FfbStyle;

            to.GameDamper = from.GameDamper; to.GameFriction = from.GameFriction;
            to.GameInertia = from.GameInertia; to.GameSpring = from.GameSpring;

            to.GearshiftVibration = from.GearshiftVibration;
            to.TempStrategy = from.TempStrategy;

            to.Equalizer1 = from.Equalizer1; to.Equalizer2 = from.Equalizer2;
            to.Equalizer3 = from.Equalizer3; to.Equalizer4 = from.Equalizer4;
            to.Equalizer5 = from.Equalizer5; to.Equalizer6 = from.Equalizer6;
            to.Equalizer7 = from.Equalizer7; to.Equalizer8 = from.Equalizer8;
            to.Equalizer9 = from.Equalizer9; to.Equalizer10 = from.Equalizer10;
            to.RoadSensitivity = from.RoadSensitivity;

            to.FfbCurveX1 = from.FfbCurveX1; to.FfbCurveX2 = from.FfbCurveX2;
            to.FfbCurveX3 = from.FfbCurveX3; to.FfbCurveX4 = from.FfbCurveX4;
            to.FfbCurveY1 = from.FfbCurveY1; to.FfbCurveY2 = from.FfbCurveY2;
            to.FfbCurveY3 = from.FfbCurveY3; to.FfbCurveY4 = from.FfbCurveY4;
            to.FfbCurveY5 = from.FfbCurveY5;

            to.GearshiftVibrateOnNeutral = from.GearshiftVibrateOnNeutral;
            to.GearshiftDebounceMs = from.GearshiftDebounceMs;
        }

        /// <summary>Every field back to "leave the base alone".</summary>
        public static void Clear(IBaseTabFields p)
        {
            p.Limit = Unset; p.MaxAngle = Unset;
            p.FfbStrength = Unset; p.Interpolation = Unset;
            p.Torque = Unset; p.Speed = Unset;
            p.Damper = Unset; p.Friction = Unset;
            p.Inertia = Unset; p.Spring = Unset;
            p.SpeedDamping = Unset; p.SpeedDampingPoint = Unset;
            p.SoftLimitStiffness = Unset; p.SoftLimitStrength = Unset;
            p.SoftLimitRetain = Unset;
            p.FfbReverse = Unset; p.Protection = Unset;
            p.FfbStyle = Unset;

            p.GameDamper = Unset; p.GameFriction = Unset;
            p.GameInertia = Unset; p.GameSpring = Unset;

            p.GearshiftVibration = Unset;
            p.TempStrategy = Unset;

            p.Equalizer1 = EqUnset; p.Equalizer2 = EqUnset;
            p.Equalizer3 = EqUnset; p.Equalizer4 = EqUnset;
            p.Equalizer5 = EqUnset; p.Equalizer6 = EqUnset;
            p.Equalizer7 = EqUnset; p.Equalizer8 = EqUnset;
            p.Equalizer9 = EqUnset; p.Equalizer10 = EqUnset;
            p.RoadSensitivity = Unset;

            p.FfbCurveX1 = Unset; p.FfbCurveX2 = Unset;
            p.FfbCurveX3 = Unset; p.FfbCurveX4 = Unset;
            p.FfbCurveY1 = Unset; p.FfbCurveY2 = Unset;
            p.FfbCurveY3 = Unset; p.FfbCurveY4 = Unset;
            p.FfbCurveY5 = Unset;

            p.GearshiftVibrateOnNeutral = Unset;
            p.GearshiftDebounceMs = Unset;
        }

        /// <summary>True when any field holds a value (not a sentinel).</summary>
        public static bool HasAny(IBaseTabFields p)
        {
            var probe = new Probe();
            Copy(p, probe);
            return probe.Any;
        }

        /// <summary>
        /// Capture the device-read base state into <paramref name="p"/>. The
        /// gearshift coalescing pair is written by its UI handlers, not captured.
        /// </summary>
        public static void CaptureFromCurrent(IBaseTabFields p, MozaData data)
        {
            // Base/Motor + game effects. These carry the -1 sentinel until the base
            // reports them, so capturing an unread field stores -1 and every
            // downstream write skips it (HardwareApplier's Apply helper). Ungated
            // on purpose: a value the user just set in the UI must reach the
            // profile even on a base that never answered its read sweep.
            p.Limit = data.Limit; p.MaxAngle = data.MaxAngle;
            p.FfbStrength = data.FfbStrength; p.Torque = data.Torque;
            p.Interpolation = data.Interpolation;
            p.Speed = data.Speed; p.Damper = data.Damper; p.Friction = data.Friction;
            p.Inertia = data.Inertia; p.Spring = data.Spring;
            p.SpeedDamping = data.SpeedDamping; p.SpeedDampingPoint = data.SpeedDampingPoint;
            p.SoftLimitStiffness = data.SoftLimitStiffness;
            p.SoftLimitStrength = data.SoftLimitStrength;
            p.SoftLimitRetain = data.SoftLimitRetain; p.FfbReverse = data.FfbReverse;
            p.Protection = data.Protection;
            // A base without the register must not wipe a value saved on one that has it.
            if (data.BaseSupportsFfbStyle)
                p.FfbStyle = data.FfbStyle;

            p.GameDamper = data.GameDamper; p.GameFriction = data.GameFriction;
            p.GameInertia = data.GameInertia; p.GameSpring = data.GameSpring;
            p.GearshiftVibration = data.GearshiftVibration;
            p.TempStrategy = data.TempStrategy;
            p.RoadSensitivity = data.RoadSensitivity;

            // EQ and the FFB curve default to real neutral values (flat / linear),
            // not a sentinel, so they still need the read gate: capturing them
            // unread would overwrite the base's own curve on the next apply.
            if (!data.BaseSettingsRead) return;

            // Bands 7-10 only on 10-band firmware — an old-fw session must not
            // bake the untouched _data defaults over the sentinel.
            p.Equalizer1 = data.Equalizer1; p.Equalizer2 = data.Equalizer2; p.Equalizer3 = data.Equalizer3;
            p.Equalizer4 = data.Equalizer4; p.Equalizer5 = data.Equalizer5; p.Equalizer6 = data.Equalizer6;
            if (data.BaseSupportsEq10)
            {
                p.Equalizer7 = data.Equalizer7; p.Equalizer8 = data.Equalizer8;
                p.Equalizer9 = data.Equalizer9; p.Equalizer10 = data.Equalizer10;
            }

            p.FfbCurveX1 = data.FfbCurveX1; p.FfbCurveX2 = data.FfbCurveX2; p.FfbCurveX3 = data.FfbCurveX3; p.FfbCurveX4 = data.FfbCurveX4;
            p.FfbCurveY1 = data.FfbCurveY1; p.FfbCurveY2 = data.FfbCurveY2; p.FfbCurveY3 = data.FfbCurveY3; p.FfbCurveY4 = data.FfbCurveY4; p.FfbCurveY5 = data.FfbCurveY5;
        }

        /// <summary>
        /// A profile with all core base settings at zero was captured from
        /// uninitialized device data (first-launch race). Reset it to sentinels so
        /// it's skipped and the device keeps its own values. True when reset.
        /// </summary>
        public static bool ResetIfZeroed(IBaseTabFields p)
        {
            if (p.Limit != 0 || p.FfbStrength != 0 || p.Torque != 0 || p.Speed != 0) return false;
            p.Limit = Unset; p.MaxAngle = Unset;
            p.FfbStrength = Unset; p.Torque = Unset; p.Speed = Unset;
            p.Damper = Unset; p.Friction = Unset; p.Inertia = Unset; p.Spring = Unset;
            p.SpeedDamping = Unset; p.SpeedDampingPoint = Unset;
            p.SoftLimitStiffness = Unset;
            p.SoftLimitStrength = Unset; p.SoftLimitRetain = Unset; p.FfbReverse = Unset; p.Protection = Unset;
            p.FfbStyle = Unset;
            p.GameDamper = Unset; p.GameFriction = Unset;
            p.GameInertia = Unset; p.GameSpring = Unset;
            return true;
        }

        // Records whether any field Copy writes is a value rather than a sentinel,
        // so HasAny can't drift from the field list.
        private sealed class Probe : IBaseTabFields
        {
            public bool Any { get; private set; }
            private int V { set { if (value != Unset) Any = true; } }
            private int Eq { set { if (value != EqUnset) Any = true; } }

            public string Name => "";
            public int Limit { get => Unset; set => V = value; }
            public int MaxAngle { get => Unset; set => V = value; }
            public int FfbStrength { get => Unset; set => V = value; }
            public int Interpolation { get => Unset; set => V = value; }
            public int Torque { get => Unset; set => V = value; }
            public int Speed { get => Unset; set => V = value; }
            public int Damper { get => Unset; set => V = value; }
            public int Friction { get => Unset; set => V = value; }
            public int Inertia { get => Unset; set => V = value; }
            public int Spring { get => Unset; set => V = value; }
            public int SpeedDamping { get => Unset; set => V = value; }
            public int SpeedDampingPoint { get => Unset; set => V = value; }
            public int SoftLimitStiffness { get => Unset; set => V = value; }
            public int SoftLimitStrength { get => Unset; set => V = value; }
            public int SoftLimitRetain { get => Unset; set => V = value; }
            public int FfbReverse { get => Unset; set => V = value; }
            public int Protection { get => Unset; set => V = value; }
            public int FfbStyle { get => Unset; set => V = value; }
            public int GameDamper { get => Unset; set => V = value; }
            public int GameFriction { get => Unset; set => V = value; }
            public int GameInertia { get => Unset; set => V = value; }
            public int GameSpring { get => Unset; set => V = value; }
            public int GearshiftVibration { get => Unset; set => V = value; }
            public int TempStrategy { get => Unset; set => V = value; }
            public int Equalizer1 { get => EqUnset; set => Eq = value; }
            public int Equalizer2 { get => EqUnset; set => Eq = value; }
            public int Equalizer3 { get => EqUnset; set => Eq = value; }
            public int Equalizer4 { get => EqUnset; set => Eq = value; }
            public int Equalizer5 { get => EqUnset; set => Eq = value; }
            public int Equalizer6 { get => EqUnset; set => Eq = value; }
            public int Equalizer7 { get => EqUnset; set => Eq = value; }
            public int Equalizer8 { get => EqUnset; set => Eq = value; }
            public int Equalizer9 { get => EqUnset; set => Eq = value; }
            public int Equalizer10 { get => EqUnset; set => Eq = value; }
            public int RoadSensitivity { get => Unset; set => V = value; }
            public int FfbCurveX1 { get => Unset; set => V = value; }
            public int FfbCurveX2 { get => Unset; set => V = value; }
            public int FfbCurveX3 { get => Unset; set => V = value; }
            public int FfbCurveX4 { get => Unset; set => V = value; }
            public int FfbCurveY1 { get => Unset; set => V = value; }
            public int FfbCurveY2 { get => Unset; set => V = value; }
            public int FfbCurveY3 { get => Unset; set => V = value; }
            public int FfbCurveY4 { get => Unset; set => V = value; }
            public int FfbCurveY5 { get => Unset; set => V = value; }
            public int GearshiftVibrateOnNeutral { get => Unset; set => V = value; }
            public int GearshiftDebounceMs { get => Unset; set => V = value; }
        }
    }
}
