using System;
using System.Collections.Generic;
using System.Linq;
using Azom;
using Azom.Settings;

namespace ProfileTests
{
    /// <summary>A switch gives the same result whatever ran before, and an edit changes one setting.</summary>
    public static class ApplyTests
    {
        // What the device holds after the profile's writes.
        private static void Apply(Dictionary<string, int> device, MozaPedalsProfile p) =>
            PeripheralSettingTable.Pedals.Write(p, (c, v) => { device[c] = v; return true; }, (c, v) => { device[c] = (int)v; return true; });

        public static void TestPedalsThereAndBack()
        {
            var own = PeripheralSettingTable.Pedals.ReadCommands.Select((c, i) => (c, i)).ToDictionary(x => x.c, x => x.i + 1);
            var a = new MozaPedalsProfile { PedalsThrottleMax = 80, PedalsBrakeCurve = new[] { 10, 20, 30, 40, 50 } };
            var blank = new MozaPedalsProfile();
            foreach (var p in new[] { a, blank })
            {
                var left = new List<string>();
                PeripheralSettingTable.Pedals.FillUnset(p, c => own.TryGetValue(c, out var v) ? v : (int?)null, left);
                Check.Equal("", string.Join(",", left), "nothing stays unset");
            }
            var device = new Dictionary<string, int>(own);
            Apply(device, a);
            var afterA = new Dictionary<string, int>(device);
            Check.Equal(80, device["pedals-throttle-max"], "A's value");
            Apply(device, blank);
            foreach (var kv in own) Check.Equal(kv.Value, device[kv.Key], "blank gives the device's own " + kv.Key);
            Apply(device, a);
            foreach (var kv in afterA) Check.Equal(kv.Value, device[kv.Key], "A again " + kv.Key);
        }

        public static void TestWhatIsNeitherSetNorKnownIsReported()
        {
            var left = new List<string>();
            var p = new MozaHandbrakeProfile { HandbrakeMin = 5 };
            int filled = PeripheralSettingTable.Handbrake.FillUnset(p, c => c == "handbrake-mode" ? 1 : (int?)null, left);
            Check.Equal(1, filled, "filled");
            Check.Equal(5, p.HandbrakeMin, "a set value stays");
            Check.True(left.Contains("handbrake-max") && !left.Contains("handbrake-min") && !left.Contains("handbrake-mode"), "the rest is named");
        }

        public static void TestBaseFill()
        {
            var data = new MozaData();
            var p = new MozaBaseDeviceProfile { Limit = 300 };
            BaseTabFields.FillUnset(p, data, n => n == nameof(IBaseTabFields.Equalizer1) ? 0 : n == nameof(IBaseTabFields.Damper) ? 7 : (int?)null, new List<string>());
            Check.Equal(300, p.MaxAngle, "max angle follows the limit");
            Check.Equal(0, p.Equalizer1, "an equalizer band at 0 is a value");
            Check.Equal(7, p.Damper, "register");
            Check.Equal(500, p.GearshiftDebounceMs, "declared default");
            Check.Equal(-1, p.Torque, "unknown stays unset");
        }

        public static void TestAnEditStoresOneSetting()
        {
            var b = new MozaBaseDeviceProfile { Limit = 450 };
            string before = Newtonsoft.Json.JsonConvert.SerializeObject(b);
            Check.True(BaseTabFields.Store(b, "base-torque", 80), "known command");
            Check.Equal(80, b.Torque, "stored");
            b.Torque = -1;
            Check.Equal(before, Newtonsoft.Json.JsonConvert.SerializeObject(b), "nothing else changed");
            Check.True(!BaseTabFields.Store(b, "base-calibration", 1), "a command that isn't a setting");
            BaseTabFields.Replace(b, "base-limit", 449, 30);
            Check.Equal(450, b.Limit, "a refused value only replaces itself");
            BaseTabFields.Replace(b, "base-limit", 450, 30);
            Check.Equal(30, b.Limit, "refused");

            var data = new MozaData();
            data.PedalsClutchCurve[0] = 11;
            var q = new MozaPedalsProfile();
            Check.True(PeripheralSettingTable.Pedals.Store(q, "pedals-clutch-y3", 42, data), "curve point");
            Check.Equal(42, q.PedalsClutchCurve[2], "point");
            Check.Equal(11, q.PedalsClutchCurve[0], "the others come from the device");
            Check.True(data.PedalsClutchCurve[2] != 42, "the device mirror isn't shared");
        }

        public static void TestFirstReadingIsKept()
        {
            var s = new AzomPluginSettings();
            var own = new DeviceOwnValues(() => s);
            string key = DeviceOwnValues.KeyOf(DeviceProfileKind.Pedals, Guid.Empty);
            Check.True(own.Note(key, "pedals-throttle-max", 95), "first");
            Check.True(!own.Note(key, "pedals-throttle-max", 50), "second");
            Check.Equal(95, own.Get(key, "pedals-throttle-max").Value, "kept");
        }

        public static void TestShifterColours()
        {
            var p = new MozaSgpProfile();
            Check.True(!PeripheralSettingTable.Sgp.Field("shifter-colors").IsSet(PeripheralSettingTable.Sgp.Field("shifter-colors").Get(p)), "unset");
            PeripheralSettingTable.Sgp.Store(p, "shifter-colors", PeripheralSettingTable.PackShifterColors(3, 6), new MozaData());
            Check.Equal(3, p.SgpLed1Index, "first light");
            Check.Equal(6, p.SgpLed2Index, "second light");
        }
    }
}
