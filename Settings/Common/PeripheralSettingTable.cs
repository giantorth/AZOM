using System;
using System.Collections.Generic;
using System.Linq;

namespace Azom.Settings
{
    /// <summary>One setting of a pedals / handbrake / shifter device: the command that reads
    /// and writes it, and where <see cref="MozaData"/> holds it.</summary>
    internal class PeripheralField
    {
        public readonly string Command;
        public readonly Func<MozaData, int> DataGet;
        public readonly Action<MozaData, int> DataSet;
        /// <summary>Written as a float (<c>WriteFloat</c>) rather than an int.</summary>
        public readonly bool Float;
        /// <summary>The smallest value that is a setting: 0, or 1 for a range end, where 0
        /// is as unset as -1.</summary>
        public readonly int MinSet;
        /// <summary>Its reply marks the device's settings read.</summary>
        public readonly bool MarksRead;

        protected PeripheralField(string command, Func<MozaData, int> dataGet, Action<MozaData, int> dataSet,
            bool isFloat, int minSet, bool marksRead)
        {
            Command = command; DataGet = dataGet; DataSet = dataSet;
            Float = isFloat; MinSet = minSet; MarksRead = marksRead;
        }

        public bool IsSet(int value) => value >= MinSet;
    }

    /// <summary>A <see cref="PeripheralField"/> and where the device's profile holds it.</summary>
    internal sealed class PeripheralField<TProfile> : PeripheralField
    {
        public readonly Func<TProfile, int> Get;
        public readonly Action<TProfile, int> Set;

        public PeripheralField(string command, Func<TProfile, int> get, Action<TProfile, int> set,
            Func<MozaData, int> dataGet, Action<MozaData, int> dataSet, bool isFloat = false, int minSet = 0, bool marksRead = false)
            : base(command, dataGet, dataSet, isFloat, minSet, marksRead)
        {
            Get = get; Set = set;
        }
    }

    /// <summary>A five-point output curve, written point by point as floats
    /// (<c>&lt;prefix&gt;1..5</c>). A null profile curve is unset.</summary>
    internal class PeripheralCurve
    {
        public const int Points = 5;
        public readonly string CommandPrefix;
        public readonly Func<MozaData, int[]> Data;

        protected PeripheralCurve(string commandPrefix, Func<MozaData, int[]> data)
        {
            CommandPrefix = commandPrefix; Data = data;
        }

        public string Command(int point) => CommandPrefix + (point + 1);
    }

    internal sealed class PeripheralCurve<TProfile> : PeripheralCurve
    {
        public readonly Func<TProfile, int[]?> Get;
        public readonly Action<TProfile, int[]?> Set;

        public PeripheralCurve(string commandPrefix, Func<TProfile, int[]?> get, Action<TProfile, int[]?> set,
            Func<MozaData, int[]> data) : base(commandPrefix, data)
        {
            Get = get; Set = set;
        }
    }

    /// <summary>The settings of one device, in apply order.</summary>
    internal abstract class PeripheralSettings
    {
        public readonly DeviceProfileKind Kind;
        /// <summary>Every field's then every curve point's command: the connect-time reads.</summary>
        public readonly string[] ReadCommands;

        protected PeripheralSettings(DeviceProfileKind kind, IEnumerable<PeripheralField> fields, IEnumerable<PeripheralCurve> curves)
        {
            Kind = kind;
            ReadCommands = fields.Select(f => f.Command)
                .Concat(curves.SelectMany(c => Enumerable.Range(0, PeripheralCurve.Points).Select(c.Command)))
                .ToArray();
        }
    }

    /// <inheritdoc/>
    internal sealed class PeripheralSettings<TProfile> : PeripheralSettings where TProfile : class
    {
        public readonly PeripheralField<TProfile>[] Fields;
        public readonly PeripheralCurve<TProfile>[] Curves;

        public PeripheralSettings(DeviceProfileKind kind, PeripheralField<TProfile>[] fields, params PeripheralCurve<TProfile>[] curves)
            : base(kind, fields, curves)
        {
            Fields = fields;
            Curves = curves;
        }

        public PeripheralField<TProfile>? Field(string command) => Array.Find(Fields, f => f.Command == command);

        /// <summary>Store one edited setting. A curve that was unset takes its other points
        /// from <paramref name="data"/>. False for a command that isn't a setting.</summary>
        public bool Store(TProfile p, string command, int value, MozaData data)
        {
            var f = Field(command);
            if (f != null) { f.Set(p, value); return true; }
            foreach (var c in Curves)
                for (int i = 0; i < PeripheralCurve.Points; i++)
                {
                    if (c.Command(i) != command) continue;
                    var curve = (int[])(c.Get(p) ?? c.Data(data)).Clone();
                    if (i >= curve.Length) return false;
                    curve[i] = value;
                    c.Set(p, curve);
                    return true;
                }
            return false;
        }

        /// <summary>Give every unset setting the value <paramref name="own"/> has for its
        /// command. Returns how many were filled; the commands that stay unset go to
        /// <paramref name="left"/>.</summary>
        public int FillUnset(TProfile p, Func<string, int?> own, ICollection<string> left)
        {
            int filled = 0;
            foreach (var f in Fields)
            {
                if (f.IsSet(f.Get(p))) continue;
                if (own(f.Command) is int v && f.IsSet(v)) { f.Set(p, v); filled++; }
                else left.Add(f.Command);
            }
            foreach (var c in Curves)
            {
                if (c.Get(p) != null) continue;
                var points = Enumerable.Range(0, PeripheralCurve.Points).Select(i => own(c.Command(i))).ToArray();
                if (points.All(v => v.HasValue)) { c.Set(p, points.Select(v => v!.Value).ToArray()); filled++; }
                else left.Add(c.CommandPrefix);
            }
            return filled;
        }

        /// <summary>Mirror the profile's set values into <paramref name="data"/>.</summary>
        public void Mirror(TProfile p, MozaData data)
        {
            foreach (var f in Fields)
            {
                int v = f.Get(p);
                if (f.IsSet(v)) f.DataSet(data, v);
            }
            foreach (var c in Curves)
            {
                var curve = c.Get(p);
                if (curve == null) continue;
                var target = c.Data(data);
                for (int i = 0; i < Math.Min(PeripheralCurve.Points, curve.Length); i++) target[i] = curve[i];
            }
        }

        /// <summary>Write the profile's set values.</summary>
        public void Write(TProfile p, Func<string, int, bool> writeInt, Func<string, float, bool> writeFloat)
        {
            foreach (var f in Fields)
            {
                int v = f.Get(p);
                if (!f.IsSet(v)) continue;
                if (f.Float) writeFloat(f.Command, v);
                else writeInt(f.Command, v);
            }
            foreach (var c in Curves)
            {
                var curve = c.Get(p);
                if (curve == null) continue;
                for (int i = 0; i < Math.Min(PeripheralCurve.Points, curve.Length); i++)
                    writeFloat(c.Command(i), curve[i]);
            }
        }
    }

    /// <summary>
    /// The pedals, handbrake and shifter settings, once: a stored edit, the apply, the
    /// connect-time reads and the readback all walk them.
    /// </summary>
    internal static class PeripheralSettingTable
    {
        public static readonly PeripheralSettings<MozaPedalsProfile> Pedals = new PeripheralSettings<MozaPedalsProfile>(DeviceProfileKind.Pedals,
            new[]
            {
                new PeripheralField<MozaPedalsProfile>("pedals-throttle-dir", p => p.PedalsThrottleDir, (p, v) => p.PedalsThrottleDir = v,
                    d => d.PedalsThrottleDir, (d, v) => d.PedalsThrottleDir = v),
                new PeripheralField<MozaPedalsProfile>("pedals-throttle-min", p => p.PedalsThrottleMin, (p, v) => p.PedalsThrottleMin = v,
                    d => d.PedalsThrottleMin, (d, v) => d.PedalsThrottleMin = v),
                new PeripheralField<MozaPedalsProfile>("pedals-throttle-max", p => p.PedalsThrottleMax, (p, v) => p.PedalsThrottleMax = v,
                    d => d.PedalsThrottleMax, (d, v) => d.PedalsThrottleMax = v, minSet: 1, marksRead: true),
                new PeripheralField<MozaPedalsProfile>("pedals-brake-dir", p => p.PedalsBrakeDir, (p, v) => p.PedalsBrakeDir = v,
                    d => d.PedalsBrakeDir, (d, v) => d.PedalsBrakeDir = v),
                new PeripheralField<MozaPedalsProfile>("pedals-brake-min", p => p.PedalsBrakeMin, (p, v) => p.PedalsBrakeMin = v,
                    d => d.PedalsBrakeMin, (d, v) => d.PedalsBrakeMin = v),
                new PeripheralField<MozaPedalsProfile>("pedals-brake-max", p => p.PedalsBrakeMax, (p, v) => p.PedalsBrakeMax = v,
                    d => d.PedalsBrakeMax, (d, v) => d.PedalsBrakeMax = v, minSet: 1, marksRead: true),
                new PeripheralField<MozaPedalsProfile>("pedals-clutch-dir", p => p.PedalsClutchDir, (p, v) => p.PedalsClutchDir = v,
                    d => d.PedalsClutchDir, (d, v) => d.PedalsClutchDir = v),
                new PeripheralField<MozaPedalsProfile>("pedals-clutch-min", p => p.PedalsClutchMin, (p, v) => p.PedalsClutchMin = v,
                    d => d.PedalsClutchMin, (d, v) => d.PedalsClutchMin = v),
                new PeripheralField<MozaPedalsProfile>("pedals-clutch-max", p => p.PedalsClutchMax, (p, v) => p.PedalsClutchMax = v,
                    d => d.PedalsClutchMax, (d, v) => d.PedalsClutchMax = v, minSet: 1, marksRead: true),
                new PeripheralField<MozaPedalsProfile>("pedals-brake-angle-ratio", p => p.PedalsBrakeAngleRatio, (p, v) => p.PedalsBrakeAngleRatio = v,
                    d => d.PedalsBrakeAngleRatio, (d, v) => d.PedalsBrakeAngleRatio = v, isFloat: true),
            },
            new[]
            {
                new PeripheralCurve<MozaPedalsProfile>("pedals-throttle-y", p => p.PedalsThrottleCurve, (p, v) => p.PedalsThrottleCurve = v,
                    d => d.PedalsThrottleCurve),
                new PeripheralCurve<MozaPedalsProfile>("pedals-brake-y", p => p.PedalsBrakeCurve, (p, v) => p.PedalsBrakeCurve = v,
                    d => d.PedalsBrakeCurve),
                new PeripheralCurve<MozaPedalsProfile>("pedals-clutch-y", p => p.PedalsClutchCurve, (p, v) => p.PedalsClutchCurve = v,
                    d => d.PedalsClutchCurve),
            });

        public static readonly PeripheralSettings<MozaHandbrakeProfile> Handbrake = new PeripheralSettings<MozaHandbrakeProfile>(DeviceProfileKind.Handbrake,
            new[]
            {
                new PeripheralField<MozaHandbrakeProfile>("handbrake-mode", p => p.HandbrakeMode, (p, v) => p.HandbrakeMode = v,
                    d => d.HandbrakeMode, (d, v) => d.HandbrakeMode = v),
                new PeripheralField<MozaHandbrakeProfile>("handbrake-button-threshold", p => p.HandbrakeButtonThreshold,
                    (p, v) => p.HandbrakeButtonThreshold = v,
                    d => d.HandbrakeButtonThreshold, (d, v) => d.HandbrakeButtonThreshold = v),
                new PeripheralField<MozaHandbrakeProfile>("handbrake-direction", p => p.HandbrakeDirection, (p, v) => p.HandbrakeDirection = v,
                    d => d.HandbrakeDirection, (d, v) => d.HandbrakeDirection = v),
                new PeripheralField<MozaHandbrakeProfile>("handbrake-min", p => p.HandbrakeMin, (p, v) => p.HandbrakeMin = v,
                    d => d.HandbrakeMin, (d, v) => d.HandbrakeMin = v),
                new PeripheralField<MozaHandbrakeProfile>("handbrake-max", p => p.HandbrakeMax, (p, v) => p.HandbrakeMax = v,
                    d => d.HandbrakeMax, (d, v) => d.HandbrakeMax = v, minSet: 1, marksRead: true),
            },
            new[]
            {
                new PeripheralCurve<MozaHandbrakeProfile>("handbrake-y", p => p.HandbrakeCurve, (p, v) => p.HandbrakeCurve = v,
                    d => d.HandbrakeCurve),
            });

        public static readonly PeripheralSettings<MozaHgpProfile> Hgp = new PeripheralSettings<MozaHgpProfile>(DeviceProfileKind.Hgp,
            new[]
            {
                new PeripheralField<MozaHgpProfile>("shifter-direction", p => p.HgpDirection, (p, v) => p.HgpDirection = v,
                    d => d.ShifterHgp.Direction, (d, v) => d.ShifterHgp.Direction = v),
                new PeripheralField<MozaHgpProfile>("shifter-paddle-sync", p => p.HgpPaddleSync, (p, v) => p.HgpPaddleSync = v,
                    d => d.ShifterHgp.PaddleSync, (d, v) => d.ShifterHgp.PaddleSync = v),
                new PeripheralField<MozaHgpProfile>("shifter-hid-mode", p => p.HgpHidMode, (p, v) => p.HgpHidMode = v,
                    d => d.ShifterHgp.HidMode, (d, v) => d.ShifterHgp.HidMode = v),
            });

        /// <summary>Both SGP LEDs ride one two-byte command, so they are one setting here.</summary>
        public const string ShifterColors = "shifter-colors";

        public static int PackShifterColors(int s1, int s2) =>
            s1 < 0 || s2 < 0 ? -1 : (Math.Min(7, s1) << 8) | Math.Min(7, s2);

        public static readonly PeripheralSettings<MozaSgpProfile> Sgp = new PeripheralSettings<MozaSgpProfile>(DeviceProfileKind.Sgp,
            new[]
            {
                new PeripheralField<MozaSgpProfile>("shifter-direction", p => p.SgpDirection, (p, v) => p.SgpDirection = v,
                    d => d.ShifterSgp.Direction, (d, v) => d.ShifterSgp.Direction = v),
                new PeripheralField<MozaSgpProfile>("shifter-paddle-sync", p => p.SgpPaddleSync, (p, v) => p.SgpPaddleSync = v,
                    d => d.ShifterSgp.PaddleSync, (d, v) => d.ShifterSgp.PaddleSync = v),
                new PeripheralField<MozaSgpProfile>("shifter-hid-mode", p => p.SgpHidMode, (p, v) => p.SgpHidMode = v,
                    d => d.ShifterSgp.HidMode, (d, v) => d.ShifterSgp.HidMode = v),
                new PeripheralField<MozaSgpProfile>("shifter-brightness", p => p.SgpBrightness, (p, v) => p.SgpBrightness = v,
                    d => d.ShifterSgp.Brightness, (d, v) => d.ShifterSgp.Brightness = v),
                new PeripheralField<MozaSgpProfile>(ShifterColors,
                    p => PackShifterColors(p.SgpLed1Index, p.SgpLed2Index), (p, v) => { p.SgpLed1Index = v >> 8; p.SgpLed2Index = v & 0xFF; },
                    d => PackShifterColors(d.ShifterSgp.Led1Index, d.ShifterSgp.Led2Index),
                    (d, v) => { d.ShifterSgp.Led1Index = v >> 8; d.ShifterSgp.Led2Index = v & 0xFF; }),
            });

        /// <summary>A pedals or handbrake reply's field, or its curve and point, for
        /// <see cref="MozaData"/>'s readback. Shifter replies resolve by model instead.</summary>
        public static readonly IReadOnlyDictionary<string, (PeripheralSettings Device, PeripheralField? Field, PeripheralCurve? Curve, int Point)> ByReply =
            BuildByReply();

        private static Dictionary<string, (PeripheralSettings, PeripheralField?, PeripheralCurve?, int)> BuildByReply()
        {
            var m = new Dictionary<string, (PeripheralSettings, PeripheralField?, PeripheralCurve?, int)>(StringComparer.Ordinal);
            void Add(PeripheralSettings device, IEnumerable<PeripheralField> fields, IEnumerable<PeripheralCurve> curves)
            {
                foreach (var f in fields) m[f.Command] = (device, f, null, -1);
                foreach (var c in curves)
                    for (int i = 0; i < PeripheralCurve.Points; i++) m[c.Command(i)] = (device, null, c, i);
            }
            Add(Pedals, Pedals.Fields, Pedals.Curves);
            Add(Handbrake, Handbrake.Fields, Handbrake.Curves);
            return m;
        }
    }
}
