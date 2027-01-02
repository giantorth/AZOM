using System;
using System.Collections.Generic;
using System.Linq;

namespace Azom.Settings
{
    /// <summary>What a <see cref="BaseField"/> is, for the paths that treat kinds differently.</summary>
    internal enum BaseFieldKind
    {
        /// <summary>Motor, effect and protection registers; -1 = leave the base alone.</summary>
        Register,
        /// <summary>Not on the profile: kept per wheel page (Steering Wheel Inertia).</summary>
        PerWheel,
        /// <summary>FFB equalizer band; -1000 = leave the base alone.</summary>
        Equalizer,
        /// <summary>FFB curve breakpoint X: not persisted by the base, so never read back.</summary>
        CurveX,
        /// <summary>FFB curve point Y.</summary>
        CurveY,
        /// <summary>Plugin-side gearshift event coalescing: on the profile, never on the wire.</summary>
        PluginOnly,
    }

    /// <summary>One wheelbase setting: where the profile and <see cref="MozaData"/> hold it,
    /// and the commands that read and write it (same raw encoding both ways).</summary>
    internal sealed class BaseField
    {
        public readonly string Name;
        public readonly BaseFieldKind Kind;
        /// <summary>The profile's member (<see cref="IBaseTabFields"/>); null for <see cref="BaseFieldKind.PerWheel"/>.</summary>
        public readonly Func<IBaseTabFields, int>? Get;
        public readonly Action<IBaseTabFields, int>? Set;
        public readonly Func<MozaData, int>? DataGet;
        public readonly Action<MozaData, int>? DataSet;
        public readonly string? ReadCommand;
        public readonly string? WriteCommand;
        /// <summary>Firmware gate: null = every base has the register.</summary>
        public readonly Func<MozaData, bool>? Supported;
        /// <summary>For a setting the base can't report back.</summary>
        public readonly int? Default;
        public int Unset => Kind == BaseFieldKind.Equalizer ? BaseTabFields.EqUnset : BaseTabFields.Unset;

        public BaseField(string name, BaseFieldKind kind,
            Func<IBaseTabFields, int>? get, Action<IBaseTabFields, int>? set,
            Func<MozaData, int>? dataGet, Action<MozaData, int>? dataSet,
            string? readCommand, string? writeCommand, Func<MozaData, bool>? supported = null,
            int? unsetDefault = null)
        {
            Name = name; Default = unsetDefault; Kind = kind; Get = get; Set = set; DataGet = dataGet; DataSet = dataSet;
            ReadCommand = readCommand; WriteCommand = writeCommand; Supported = supported;
        }

        public bool IsSupported(MozaData d) => Supported?.Invoke(d) ?? true;
    }

    /// <summary>
    /// Every wheelbase setting the Base tab edits, once: the profile copy, store and
    /// fill (<see cref="BaseTabFields"/>), the apply
    /// (<c>HardwareApplier.ApplyBaseToHardware</c>), the connect-time reads
    /// (<c>DeviceProber</c>), the readback reconcile and <see cref="BaseSettingCatalog"/>
    /// all walk it. <see cref="All"/> is in apply order, which is load-bearing for
    /// base-limit before base-max-angle: the base rejects a max-angle write made while a
    /// higher old limit still stands.
    /// </summary>
    internal static class BaseSettingTable
    {
        private static BaseField Register(string name, Func<IBaseTabFields, int> get, Action<IBaseTabFields, int> set,
            Func<MozaData, int> dataGet, Action<MozaData, int> dataSet, string command, string? readCommand = null,
            Func<MozaData, bool>? supported = null)
            => new BaseField(name, BaseFieldKind.Register, get, set, dataGet, dataSet, readCommand ?? command, command, supported);

        public static readonly BaseField Limit = Register(nameof(IBaseTabFields.Limit),
            p => p.Limit, (p, v) => p.Limit = v, d => d.Limit, (d, v) => d.Limit = v, "base-limit");
        public static readonly BaseField MaxAngle = Register(nameof(IBaseTabFields.MaxAngle),
            p => p.MaxAngle, (p, v) => p.MaxAngle = v, d => d.MaxAngle, (d, v) => d.MaxAngle = v, "base-max-angle");
        public static readonly BaseField FfbStrength = Register(nameof(IBaseTabFields.FfbStrength),
            p => p.FfbStrength, (p, v) => p.FfbStrength = v, d => d.FfbStrength, (d, v) => d.FfbStrength = v, "base-ffb-strength");
        public static readonly BaseField Interpolation = Register(nameof(IBaseTabFields.Interpolation),
            p => p.Interpolation, (p, v) => p.Interpolation = v, d => d.Interpolation, (d, v) => d.Interpolation = v,
            "main-set-interpolation", readCommand: "main-get-interpolation");
        public static readonly BaseField Torque = Register(nameof(IBaseTabFields.Torque),
            p => p.Torque, (p, v) => p.Torque = v, d => d.Torque, (d, v) => d.Torque = v, "base-torque");
        public static readonly BaseField Speed = Register(nameof(IBaseTabFields.Speed),
            p => p.Speed, (p, v) => p.Speed = v, d => d.Speed, (d, v) => d.Speed = v, "base-speed");
        public static readonly BaseField Damper = Register(nameof(IBaseTabFields.Damper),
            p => p.Damper, (p, v) => p.Damper = v, d => d.Damper, (d, v) => d.Damper = v, "base-damper");
        public static readonly BaseField Friction = Register(nameof(IBaseTabFields.Friction),
            p => p.Friction, (p, v) => p.Friction = v, d => d.Friction, (d, v) => d.Friction = v, "base-friction");
        public static readonly BaseField Inertia = Register(nameof(IBaseTabFields.Inertia),
            p => p.Inertia, (p, v) => p.Inertia = v, d => d.Inertia, (d, v) => d.Inertia = v, "base-inertia");
        public static readonly BaseField Spring = Register(nameof(IBaseTabFields.Spring),
            p => p.Spring, (p, v) => p.Spring = v, d => d.Spring, (d, v) => d.Spring = v, "base-spring");
        public static readonly BaseField SpeedDamping = Register(nameof(IBaseTabFields.SpeedDamping),
            p => p.SpeedDamping, (p, v) => p.SpeedDamping = v, d => d.SpeedDamping, (d, v) => d.SpeedDamping = v,
            "base-speed-damping");
        public static readonly BaseField SpeedDampingPoint = Register(nameof(IBaseTabFields.SpeedDampingPoint),
            p => p.SpeedDampingPoint, (p, v) => p.SpeedDampingPoint = v,
            d => d.SpeedDampingPoint, (d, v) => d.SpeedDampingPoint = v, "base-speed-damping-point");
        /// <summary>Steering Wheel Inertia: describes the rim, so it is kept per wheel page
        /// (<see cref="DevicePageSettings.NaturalInertia"/>), not on the profile.</summary>
        public static readonly BaseField NaturalInertia = new BaseField("NaturalInertia", BaseFieldKind.PerWheel,
            null, null, d => d.NaturalInertia, (d, v) => d.NaturalInertia = v, "base-natural-inertia", "base-natural-inertia");
        public static readonly BaseField SoftLimitStiffness = Register(nameof(IBaseTabFields.SoftLimitStiffness),
            p => p.SoftLimitStiffness, (p, v) => p.SoftLimitStiffness = v,
            d => d.SoftLimitStiffness, (d, v) => d.SoftLimitStiffness = v, "base-soft-limit-stiffness");
        public static readonly BaseField SoftLimitStrength = Register(nameof(IBaseTabFields.SoftLimitStrength),
            p => p.SoftLimitStrength, (p, v) => p.SoftLimitStrength = v,
            d => d.SoftLimitStrength, (d, v) => d.SoftLimitStrength = v, "base-soft-limit-strength");
        public static readonly BaseField SoftLimitRetain = Register(nameof(IBaseTabFields.SoftLimitRetain),
            p => p.SoftLimitRetain, (p, v) => p.SoftLimitRetain = v,
            d => d.SoftLimitRetain, (d, v) => d.SoftLimitRetain = v, "base-soft-limit-retain");
        public static readonly BaseField FfbReverse = Register(nameof(IBaseTabFields.FfbReverse),
            p => p.FfbReverse, (p, v) => p.FfbReverse = v, d => d.FfbReverse, (d, v) => d.FfbReverse = v, "base-ffb-reverse");
        public static readonly BaseField Protection = Register(nameof(IBaseTabFields.Protection),
            p => p.Protection, (p, v) => p.Protection = v, d => d.Protection, (d, v) => d.Protection = v, "base-protection");
        public static readonly BaseField GameDamper = Register(nameof(IBaseTabFields.GameDamper),
            p => p.GameDamper, (p, v) => p.GameDamper = v, d => d.GameDamper, (d, v) => d.GameDamper = v,
            "main-set-damper-gain", readCommand: "main-get-damper-gain");
        public static readonly BaseField GameFriction = Register(nameof(IBaseTabFields.GameFriction),
            p => p.GameFriction, (p, v) => p.GameFriction = v, d => d.GameFriction, (d, v) => d.GameFriction = v,
            "main-set-friction-gain", readCommand: "main-get-friction-gain");
        public static readonly BaseField GameInertia = Register(nameof(IBaseTabFields.GameInertia),
            p => p.GameInertia, (p, v) => p.GameInertia = v, d => d.GameInertia, (d, v) => d.GameInertia = v,
            "main-set-inertia-gain", readCommand: "main-get-inertia-gain");
        public static readonly BaseField GameSpring = Register(nameof(IBaseTabFields.GameSpring),
            p => p.GameSpring, (p, v) => p.GameSpring = v, d => d.GameSpring, (d, v) => d.GameSpring = v,
            "main-set-spring-gain", readCommand: "main-get-spring-gain");
        public static readonly BaseField GearshiftVibration = Register(nameof(IBaseTabFields.GearshiftVibration),
            p => p.GearshiftVibration, (p, v) => p.GearshiftVibration = v,
            d => d.GearshiftVibration, (d, v) => d.GearshiftVibration = v, "base-gearshift-vibration");
        public static readonly BaseField TempStrategy = Register(nameof(IBaseTabFields.TempStrategy),
            p => p.TempStrategy, (p, v) => p.TempStrategy = v, d => d.TempStrategy, (d, v) => d.TempStrategy = v,
            "base-temp-strategy");
        public static readonly BaseField RoadSensitivity = Register(nameof(IBaseTabFields.RoadSensitivity),
            p => p.RoadSensitivity, (p, v) => p.RoadSensitivity = v,
            d => d.RoadSensitivity, (d, v) => d.RoadSensitivity = v, "base-road-sensitivity");
        /// <summary>Ultra bases on fw >= 1.2.12.0 only; others must never see cmd 0x36. Read by
        /// the poll's one-shot probe, not the connect-time sweep.</summary>
        public static readonly BaseField FfbStyle = Register(nameof(IBaseTabFields.FfbStyle),
            p => p.FfbStyle, (p, v) => p.FfbStyle = v, d => d.FfbStyle, (d, v) => d.FfbStyle = v, "base-ffb-style",
            supported: d => d.BaseSupportsFfbStyle);

        /// <summary>Bands 1..10 in register order. 7-10 exist only on 10-band firmware: old
        /// bases must never see cmds 0x32..0x35, and read them only once support is known.</summary>
        public static readonly BaseField[] Equalizer =
        {
            Eq(1, p => p.Equalizer1, (p, v) => p.Equalizer1 = v, d => d.Equalizer1, (d, v) => d.Equalizer1 = v),
            Eq(2, p => p.Equalizer2, (p, v) => p.Equalizer2 = v, d => d.Equalizer2, (d, v) => d.Equalizer2 = v),
            Eq(3, p => p.Equalizer3, (p, v) => p.Equalizer3 = v, d => d.Equalizer3, (d, v) => d.Equalizer3 = v),
            Eq(4, p => p.Equalizer4, (p, v) => p.Equalizer4 = v, d => d.Equalizer4, (d, v) => d.Equalizer4 = v),
            Eq(5, p => p.Equalizer5, (p, v) => p.Equalizer5 = v, d => d.Equalizer5, (d, v) => d.Equalizer5 = v),
            Eq(6, p => p.Equalizer6, (p, v) => p.Equalizer6 = v, d => d.Equalizer6, (d, v) => d.Equalizer6 = v),
            Eq(7, p => p.Equalizer7, (p, v) => p.Equalizer7 = v, d => d.Equalizer7, (d, v) => d.Equalizer7 = v),
            Eq(8, p => p.Equalizer8, (p, v) => p.Equalizer8 = v, d => d.Equalizer8, (d, v) => d.Equalizer8 = v),
            Eq(9, p => p.Equalizer9, (p, v) => p.Equalizer9 = v, d => d.Equalizer9, (d, v) => d.Equalizer9 = v),
            Eq(10, p => p.Equalizer10, (p, v) => p.Equalizer10 = v, d => d.Equalizer10, (d, v) => d.Equalizer10 = v),
        };

        private static BaseField Eq(int band, Func<IBaseTabFields, int> get, Action<IBaseTabFields, int> set,
            Func<MozaData, int> dataGet, Action<MozaData, int> dataSet)
            => new BaseField("Equalizer" + band, BaseFieldKind.Equalizer, get, set, dataGet, dataSet,
                "base-equalizer" + band, "base-equalizer" + band, band > 6 ? d => d.BaseSupportsEq10 : (Func<MozaData, bool>?)null);

        /// <summary>The FFB output curve, X1..X4 then Y1..Y5: the wire order of a curve write.</summary>
        public static readonly BaseField[] Curve =
        {
            CurveX(1, p => p.FfbCurveX1, (p, v) => p.FfbCurveX1 = v, d => d.FfbCurveX1, (d, v) => d.FfbCurveX1 = v),
            CurveX(2, p => p.FfbCurveX2, (p, v) => p.FfbCurveX2 = v, d => d.FfbCurveX2, (d, v) => d.FfbCurveX2 = v),
            CurveX(3, p => p.FfbCurveX3, (p, v) => p.FfbCurveX3 = v, d => d.FfbCurveX3, (d, v) => d.FfbCurveX3 = v),
            CurveX(4, p => p.FfbCurveX4, (p, v) => p.FfbCurveX4 = v, d => d.FfbCurveX4, (d, v) => d.FfbCurveX4 = v),
            CurveY(1, p => p.FfbCurveY1, (p, v) => p.FfbCurveY1 = v, d => d.FfbCurveY1, (d, v) => d.FfbCurveY1 = v),
            CurveY(2, p => p.FfbCurveY2, (p, v) => p.FfbCurveY2 = v, d => d.FfbCurveY2, (d, v) => d.FfbCurveY2 = v),
            CurveY(3, p => p.FfbCurveY3, (p, v) => p.FfbCurveY3 = v, d => d.FfbCurveY3, (d, v) => d.FfbCurveY3 = v),
            CurveY(4, p => p.FfbCurveY4, (p, v) => p.FfbCurveY4 = v, d => d.FfbCurveY4, (d, v) => d.FfbCurveY4 = v),
            CurveY(5, p => p.FfbCurveY5, (p, v) => p.FfbCurveY5 = v, d => d.FfbCurveY5, (d, v) => d.FfbCurveY5 = v),
        };

        private static BaseField CurveX(int point, Func<IBaseTabFields, int> get, Action<IBaseTabFields, int> set,
            Func<MozaData, int> dataGet, Action<MozaData, int> dataSet)
            => new BaseField("FfbCurveX" + point, BaseFieldKind.CurveX, get, set, dataGet, dataSet,
                null, "base-ffb-curve-x" + point, unsetDefault: 20 * point);

        private static BaseField CurveY(int point, Func<IBaseTabFields, int> get, Action<IBaseTabFields, int> set,
            Func<MozaData, int> dataGet, Action<MozaData, int> dataSet)
            => new BaseField("FfbCurveY" + point, BaseFieldKind.CurveY, get, set, dataGet, dataSet,
                "base-ffb-curve-y" + point, "base-ffb-curve-y" + point);

        public static readonly BaseField GearshiftVibrateOnNeutral = new BaseField(
            nameof(IBaseTabFields.GearshiftVibrateOnNeutral), BaseFieldKind.PluginOnly,
            p => p.GearshiftVibrateOnNeutral, (p, v) => p.GearshiftVibrateOnNeutral = v, null, null, null, null, unsetDefault: 0);
        public static readonly BaseField GearshiftDebounceMs = new BaseField(
            nameof(IBaseTabFields.GearshiftDebounceMs), BaseFieldKind.PluginOnly,
            p => p.GearshiftDebounceMs, (p, v) => p.GearshiftDebounceMs = v, null, null, null, null, unsetDefault: 500);

        /// <summary>The registers and the per-wheel inertia, in apply order.</summary>
        public static readonly BaseField[] Registers =
        {
            Limit, MaxAngle, FfbStrength, Interpolation, Torque, Speed, Damper, Friction, Inertia, Spring,
            SpeedDamping, SpeedDampingPoint, NaturalInertia, SoftLimitStiffness, SoftLimitStrength, SoftLimitRetain,
            FfbReverse, Protection, GameDamper, GameFriction, GameInertia, GameSpring,
            GearshiftVibration, TempStrategy, RoadSensitivity, FfbStyle,
        };

        /// <summary>Every field, in apply order.</summary>
        public static readonly BaseField[] All = Registers.Concat(Equalizer).Concat(Curve)
            .Concat(new[] { GearshiftVibrateOnNeutral, GearshiftDebounceMs }).ToArray();

        /// <summary>The fields a profile carries (<see cref="IBaseTabFields"/>).</summary>
        public static readonly BaseField[] ProfileFields = All.Where(f => f.Get != null).ToArray();

        /// <summary>Reply name → field, for <see cref="MozaData"/>'s readback: the read
        /// command, or the write command for curve X, which is only ever echoed.</summary>
        public static readonly IReadOnlyDictionary<string, BaseField> ByReply =
            All.Where(f => f.DataSet != null)
               .ToDictionary(f => f.ReadCommand ?? f.WriteCommand!, StringComparer.Ordinal);

        /// <summary>Read command → write command for every field the base reports back.</summary>
        public static readonly IReadOnlyDictionary<string, string> ReadToWrite =
            All.Where(f => f.ReadCommand != null && f.WriteCommand != null)
               .ToDictionary(f => f.ReadCommand!, f => f.WriteCommand!, StringComparer.Ordinal);
    }
}
