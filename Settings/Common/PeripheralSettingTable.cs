using System;
using System.Collections.Generic;
using System.Linq;

namespace Azom.Settings
{
    /// <summary>One wheelbase-relayed pedals or handbrake setting: where the profile and
    /// <see cref="MozaData"/> hold it, and the command that reads and writes it.</summary>
    internal sealed class PeripheralField
    {
        public readonly string Command;
        public readonly Func<MozaProfile, int> Get;
        public readonly Action<MozaProfile, int> Set;
        public readonly Func<MozaData, int> DataGet;
        public readonly Action<MozaData, int> DataSet;
        /// <summary>Written as a float (<c>WriteFloat</c>) rather than an int.</summary>
        public readonly bool Float;
        /// <summary>The smallest value that is a setting: 0, or 1 for a range end, where 0
        /// is as unset as -1.</summary>
        public readonly int MinSet;
        /// <summary>Its reply marks the device's settings read.</summary>
        public readonly bool MarksRead;

        public PeripheralField(string command, Func<MozaProfile, int> get, Action<MozaProfile, int> set,
            Func<MozaData, int> dataGet, Action<MozaData, int> dataSet, bool isFloat = false, int minSet = 0, bool marksRead = false)
        {
            Command = command; Get = get; Set = set; DataGet = dataGet; DataSet = dataSet;
            Float = isFloat; MinSet = minSet; MarksRead = marksRead;
        }

        public bool IsSet(int value) => value >= MinSet;
    }

    /// <summary>A five-point output curve, written point by point as floats
    /// (<c>&lt;prefix&gt;1..5</c>). A null profile curve is unset.</summary>
    internal sealed class PeripheralCurve
    {
        public const int Points = 5;
        public readonly string CommandPrefix;
        public readonly Func<MozaProfile, int[]?> Get;
        public readonly Action<MozaProfile, int[]?> Set;
        public readonly Func<MozaData, int[]> Data;

        public PeripheralCurve(string commandPrefix, Func<MozaProfile, int[]?> get, Action<MozaProfile, int[]?> set,
            Func<MozaData, int[]> data)
        {
            CommandPrefix = commandPrefix; Get = get; Set = set; Data = data;
        }

        public string Command(int point) => CommandPrefix + (point + 1);
    }

    /// <summary>The settings of one wheelbase-relayed device, in apply order.</summary>
    internal sealed class PeripheralSettings
    {
        public readonly PeripheralField[] Fields;
        public readonly PeripheralCurve[] Curves;
        /// <summary>Every field's then every curve point's command: the connect-time reads.</summary>
        public readonly string[] ReadCommands;

        public PeripheralSettings(PeripheralField[] fields, PeripheralCurve[] curves)
        {
            Fields = fields;
            Curves = curves;
            ReadCommands = fields.Select(f => f.Command)
                .Concat(curves.SelectMany(c => Enumerable.Range(0, PeripheralCurve.Points).Select(c.Command)))
                .ToArray();
        }

        public void Copy(MozaProfile from, MozaProfile to)
        {
            foreach (var f in Fields) f.Set(to, f.Get(from));
            foreach (var c in Curves) c.Set(to, (int[]?)c.Get(from)?.Clone());
        }

        public void Capture(MozaProfile p, MozaData data)
        {
            foreach (var f in Fields) f.Set(p, f.DataGet(data));
            foreach (var c in Curves) c.Set(p, (int[])c.Data(data).Clone());
        }

        /// <summary>Mirror the profile's set values into <paramref name="data"/>.</summary>
        public void Mirror(MozaProfile p, MozaData data)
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
        public void Write(MozaProfile p, Func<string, int, bool> writeInt, Func<string, float, bool> writeFloat)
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
    /// The wheelbase-relayed pedals and handbrake settings, once: the profile copy and
    /// capture, the apply, the connect-time reads and <see cref="MozaData"/>'s readback all
    /// walk them.
    /// </summary>
    internal static class PeripheralSettingTable
    {
        public static readonly PeripheralSettings Pedals = new PeripheralSettings(
            new[]
            {
                new PeripheralField("pedals-throttle-dir", p => p.PedalsThrottleDir, (p, v) => p.PedalsThrottleDir = v,
                    d => d.PedalsThrottleDir, (d, v) => d.PedalsThrottleDir = v),
                new PeripheralField("pedals-throttle-min", p => p.PedalsThrottleMin, (p, v) => p.PedalsThrottleMin = v,
                    d => d.PedalsThrottleMin, (d, v) => d.PedalsThrottleMin = v),
                new PeripheralField("pedals-throttle-max", p => p.PedalsThrottleMax, (p, v) => p.PedalsThrottleMax = v,
                    d => d.PedalsThrottleMax, (d, v) => d.PedalsThrottleMax = v, minSet: 1, marksRead: true),
                new PeripheralField("pedals-brake-dir", p => p.PedalsBrakeDir, (p, v) => p.PedalsBrakeDir = v,
                    d => d.PedalsBrakeDir, (d, v) => d.PedalsBrakeDir = v),
                new PeripheralField("pedals-brake-min", p => p.PedalsBrakeMin, (p, v) => p.PedalsBrakeMin = v,
                    d => d.PedalsBrakeMin, (d, v) => d.PedalsBrakeMin = v),
                new PeripheralField("pedals-brake-max", p => p.PedalsBrakeMax, (p, v) => p.PedalsBrakeMax = v,
                    d => d.PedalsBrakeMax, (d, v) => d.PedalsBrakeMax = v, minSet: 1, marksRead: true),
                new PeripheralField("pedals-clutch-dir", p => p.PedalsClutchDir, (p, v) => p.PedalsClutchDir = v,
                    d => d.PedalsClutchDir, (d, v) => d.PedalsClutchDir = v),
                new PeripheralField("pedals-clutch-min", p => p.PedalsClutchMin, (p, v) => p.PedalsClutchMin = v,
                    d => d.PedalsClutchMin, (d, v) => d.PedalsClutchMin = v),
                new PeripheralField("pedals-clutch-max", p => p.PedalsClutchMax, (p, v) => p.PedalsClutchMax = v,
                    d => d.PedalsClutchMax, (d, v) => d.PedalsClutchMax = v, minSet: 1, marksRead: true),
                new PeripheralField("pedals-brake-angle-ratio", p => p.PedalsBrakeAngleRatio, (p, v) => p.PedalsBrakeAngleRatio = v,
                    d => d.PedalsBrakeAngleRatio, (d, v) => d.PedalsBrakeAngleRatio = v, isFloat: true),
            },
            new[]
            {
                new PeripheralCurve("pedals-throttle-y", p => p.PedalsThrottleCurve, (p, v) => p.PedalsThrottleCurve = v,
                    d => d.PedalsThrottleCurve),
                new PeripheralCurve("pedals-brake-y", p => p.PedalsBrakeCurve, (p, v) => p.PedalsBrakeCurve = v,
                    d => d.PedalsBrakeCurve),
                new PeripheralCurve("pedals-clutch-y", p => p.PedalsClutchCurve, (p, v) => p.PedalsClutchCurve = v,
                    d => d.PedalsClutchCurve),
            });

        public static readonly PeripheralSettings Handbrake = new PeripheralSettings(
            new[]
            {
                new PeripheralField("handbrake-mode", p => p.HandbrakeMode, (p, v) => p.HandbrakeMode = v,
                    d => d.HandbrakeMode, (d, v) => d.HandbrakeMode = v),
                new PeripheralField("handbrake-button-threshold", p => p.HandbrakeButtonThreshold,
                    (p, v) => p.HandbrakeButtonThreshold = v,
                    d => d.HandbrakeButtonThreshold, (d, v) => d.HandbrakeButtonThreshold = v),
                new PeripheralField("handbrake-direction", p => p.HandbrakeDirection, (p, v) => p.HandbrakeDirection = v,
                    d => d.HandbrakeDirection, (d, v) => d.HandbrakeDirection = v),
                new PeripheralField("handbrake-min", p => p.HandbrakeMin, (p, v) => p.HandbrakeMin = v,
                    d => d.HandbrakeMin, (d, v) => d.HandbrakeMin = v),
                new PeripheralField("handbrake-max", p => p.HandbrakeMax, (p, v) => p.HandbrakeMax = v,
                    d => d.HandbrakeMax, (d, v) => d.HandbrakeMax = v, minSet: 1, marksRead: true),
            },
            new[]
            {
                new PeripheralCurve("handbrake-y", p => p.HandbrakeCurve, (p, v) => p.HandbrakeCurve = v,
                    d => d.HandbrakeCurve),
            });

        /// <summary>A reply's field, or its curve and point, for <see cref="MozaData"/>'s readback.</summary>
        public static readonly IReadOnlyDictionary<string, (PeripheralSettings Device, PeripheralField? Field, PeripheralCurve? Curve, int Point)> ByReply =
            BuildByReply();

        private static Dictionary<string, (PeripheralSettings, PeripheralField?, PeripheralCurve?, int)> BuildByReply()
        {
            var m = new Dictionary<string, (PeripheralSettings, PeripheralField?, PeripheralCurve?, int)>(StringComparer.Ordinal);
            foreach (var device in new[] { Pedals, Handbrake })
            {
                foreach (var f in device.Fields) m[f.Command] = (device, f, null, -1);
                foreach (var c in device.Curves)
                    for (int i = 0; i < PeripheralCurve.Points; i++) m[c.Command(i)] = (device, null, c, i);
            }
            return m;
        }
    }
}
