using Azom.Devices.MBooster;

namespace UnitTests
{
    public static class LoadCellTests
    {
        public static void TestCloneKeepsSeparateLoadCellMigrationValues()
        {
            var original = new MBoosterDeviceSettings
            {
                LoadCellCompensation = true, LoadCellFactor10000 = 9156,
                Pedals = { [1] = new MBoosterPedalSettings { LoadCellFactor10000 = 9321 } }
            };
            var copy = original.Clone();
            var master = MBoosterLoadCellPreference.FromProfile(copy);
            var chained = MBoosterLoadCellPreference.FromProfile(copy.Pedals[1].Clone());
            Assert.True(master.Enabled && !chained.Enabled, "per-pedal enable flags");
            Assert.Equal(9156, master.Factor10000, "master factor");
            Assert.Equal(9321, chained.Factor10000, "chained factor");
            copy.Pedals[1].LoadCellFactor10000 = 9500;
            Assert.Equal(9321, original.Pedals[1].LoadCellFactor10000, "independent profile copy");
        }

        public static void TestOnlyBrakeThresholdUsesDeviceFactor()
        {
            var pedal = new MBoosterPedalSettings { MaxThresholdKg = 30, SensorOutputRatioPct = 50 };
            var saved = new MBoosterLoadCellPreference { Enabled = true, Factor10000 = 9156 };
            Assert.Equal(27.468f, MBoosterLoadCell.DeviceKg(pedal, MBoosterRole.Brake, saved), "mixed brake");
            Assert.Equal(30f, MBoosterLoadCell.DeviceKg(pedal, MBoosterRole.Throttle, saved), "throttle");
            Assert.Equal(30f, MBoosterLoadCell.DeviceKg(pedal, MBoosterRole.Clutch, saved), "clutch");
            Assert.Equal(30f, pedal.MaxThresholdKg, "nominal threshold");
        }
    }
}
