using System;
using System.IO;
using Azom.Devices.MBooster;

namespace UnitTests
{
    public static class LoadCellTests
    {
        private static void WithRecovery(Action<LoadCellRatioRecovery, string> test)
        {
            string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
            try { test(new LoadCellRatioRecovery(path), path); }
            finally { File.Delete(path); File.Delete(path + ".tmp"); }
        }

        public static void TestRatioAfterCrashAndUnplug()
        {
            WithRecovery((before, path) =>
            {
                Assert.True(before.TryBegin("unit", 0), "capture even angle-only");
                Assert.True(!before.TryBegin("unit", 75), "cannot replace original during calibration");
                float sent = -1;
                int reads = 0;
                before.Service("unit", -1, false, () => (100, 1), v => sent = v, () => reads++);
                Assert.Equal(0, reads, "no recovery during calibration");
                var after = new LoadCellRatioRecovery(path);
                after.Service("UNIT", -1, false, () => (100, 1), v => sent = v, () => reads++);
                Assert.Equal(0, reads, "wrong serial ignored");
                after.Service("unit", -1, false, () => (100, 1), v => sent = v, () => reads++);
                Assert.Equal(1, reads, "first operation after crash is read");
                Assert.Equal(-1f, sent, "no blind write after reconnect");
                after.Service("unit", -1, false, () => (0, 1), v => sent = v, () => reads++);
                Assert.True(after.HasEntries, "stale sample cannot complete recovery");
                after.Service("unit", -1, false, () => (42, long.MaxValue), v => sent = v, () => reads++);
                Assert.True(!new LoadCellRatioRecovery(path).HasEntries, "external change clears recovery");
                Assert.Equal(-1f, sent, "external change preserved");
            });
        }

        public static void TestResumeOnlyIfTemporaryRatioStillPresent()
        {
            WithRecovery((before, path) =>
            {
                Assert.True(before.TryBegin("unit", 0), "capture hardware ratio before crash");
                long now = 100;
                var after = new LoadCellRatioRecovery(path, () => now);
                int writes = 0, reads = 0;
                void Poll(float value, long timestamp) =>
                    after.Service("unit", -1, false, () => (value, timestamp),
                        v => { Assert.Equal(0f, v, "restore angle only"); writes++; }, () => reads++);
                Poll(100, 1);
                now += System.Diagnostics.Stopwatch.Frequency;
                Poll(100, 101);
                Assert.Equal(1, writes, "temporary ratio still present");
                Assert.Equal(2, reads, "read then verify");
                Assert.True(after.HasEntries, "record kept until confirmed");
                Poll(0, now + 1);
                Assert.True(!after.HasEntries, "confirmed by pedal");
            });
        }

        public static void TestEndUsesNewProfileOrOriginal()
        {
            foreach (int configured in new[] { -1, 0, 50, 100 })
                WithRecovery((recovery, path) =>
                {
                    Assert.True(recovery.TryBegin("unit", 35), "begin");
                    recovery.End("unit");
                    float sent = -1;
                    recovery.Service("unit", configured, true, () => (100, 1), v => sent = v, () => { });
                    Assert.Equal(configured < 0 ? 35f : configured, sent, "current profile wins if set");
                    Assert.True(new LoadCellRatioRecovery(path).HasEntries, "wait for readback");
                    recovery.Service("unit", configured, false, () => (sent, long.MaxValue), v => sent = v, () => { });
                    Assert.True(!new LoadCellRatioRecovery(path).HasEntries, "readback confirmed");
                });
        }

        public static void TestPreferencesAreReadOnlyAndPerPedal()
        {
            var map = new System.Collections.Generic.Dictionary<string, MBoosterLoadCellPreference>
            {
                ["PedalA"] = new MBoosterLoadCellPreference { Enabled = true, Factor10000 = 9156 },
                ["Pedala"] = new MBoosterLoadCellPreference { Factor10000 = 9321 }
            };
            Assert.True(MBoosterLoadCell.Find(map, "PedalA")!.Enabled, "master");
            Assert.Equal(9321, MBoosterLoadCell.Find(map, "Pedala")!.Factor10000, "case-sensitive chain serial");
            Assert.True(MBoosterLoadCell.Find(map, "other") == null, "unknown pedal");
            Assert.True(MBoosterLoadCell.Find(null, "PedalA") == null, "unset map");
            Assert.Equal(2, map.Count, "reading cannot add entries");
            map["PedalA"].Factor10000 = 0;
            Assert.True(MBoosterLoadCell.Find(map, "PedalA") == null, "invalid saved factor");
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
