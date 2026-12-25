using System;
using Azom.Devices.MBooster;
using Azom.Protocol;

namespace UnitTests
{
    public static class PedalThetaTests
    {
        private static ParsedResponse Reply(byte source, byte selector, int value) =>
            MozaResponseParser.Parse(new byte[] { 0xa5, source, selector,
                (byte)(value >> 8), (byte)value }, "mbooster")!.Value;

        public static void TestChainedThrottleAndHostBrake()
        {
            var samples = new MBoosterPedalTheta();
            var throttle = MBoosterRole.Throttle;
            var brake = MBoosterRole.Brake;
            var fresh = TimeSpan.FromSeconds(1);
            var read = MozaCommandDatabase.Get(MBoosterPedalTheta.Command(throttle)!)!.BuildReadMessage(0x1e)!;
            Assert.True(read[2] == 0x25 && read[3] == 0x1e && read[4] == 1, "throttle read on owner");
            samples.Store(Reply(0xe1, 1, 62258));
            samples.Store(Reply(0x21, 2, 23128));
            samples.Store(Reply(0x21, 1, 0));
            samples.Store(Reply(0xe1, 2, 0));
            Assert.Equal(62258, samples.Read(0x1e, throttle, fresh), "host zero cannot overwrite remote angle");
            Assert.Equal(23128, samples.Read(0x12, brake, fresh), "brake unchanged");
            Assert.Equal(-1, samples.Read(0x1d, throttle, fresh), "no reading from a different unit");
            samples.Store(Reply(0xe1, 1, 65535));
            Assert.Equal(65535, samples.Read(0x1e, throttle, fresh), "full travel beyond mapping end");
            Assert.Equal(-1, samples.Read(0x1e, throttle, TimeSpan.FromSeconds(-1)), "expired reading");
            samples.Clear();
            Assert.Equal(-1, samples.Read(0x1e, throttle, fresh), "clear on disconnect");
        }

        public static void TestChainedBrakeWithDifferentHost()
        {
            var samples = new MBoosterPedalTheta();
            samples.Store(Reply(0xd1, 2, 45678));
            samples.Store(Reply(0x91, 1, 12345));
            var truncated = MozaResponseParser.Parse(new byte[] { 0xa5, 0xd1, 2, 0 }, "mbooster");
            if (truncated.HasValue) samples.Store(truncated.Value);
            Assert.Equal(45678, samples.Read(0x1d, MBoosterRole.Brake, TimeSpan.FromSeconds(1)), "remote brake");
            Assert.Equal(12345, samples.Read(0x19, MBoosterRole.Throttle, TimeSpan.FromSeconds(1)), "routed host");
        }
    }
}
