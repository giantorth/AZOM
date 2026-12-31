using Azom.Devices;
using Azom.Protocol;

namespace UnitTests
{
    /// <summary>The wheel's screen and a bridged CM2 answer the same probe (bundle T4MZ1S3Y).</summary>
    public static class DisplayIdentityTests
    {
        private static void Feed(DisplayIdentity wheel, DisplayIdentity dash, params byte[] frame)
        {
            var r = MozaResponseParser.Parse(frame)!.Value;
            Assert.True((DisplayIdentity.IsDash(r.DeviceId) ? dash : wheel).TryUpdate(r.Name!, r.ArrayValue!), "display reply");
        }

        public static void TestCm2ReplyLeavesWheelScreenAlone()
        {
            var wheel = new DisplayIdentity();
            var dash = new DisplayIdentity();
            byte[] s09 = { 0xC3, 0x41, 0x87, 0x01, 0x53, 0x30, 0x39, 0x20, 0x44, 0x69, 0x73, 0x70, 0x6C, 0x61, 0x79, 0, 0, 0, 0, 0 };
            byte[] w18 = { 0xC3, 0x71, 0x87, 0x01, 0x57, 0x31, 0x38, 0x20, 0x44, 0x69, 0x73, 0x70, 0x6C, 0x61, 0x79, 0, 0, 0, 0, 0 };
            Feed(wheel, dash, s09);
            Assert.True(!wheel.Answered, "a CM2 alone is not a wheel screen");
            Feed(wheel, dash, w18);
            Feed(wheel, dash, s09);
            Assert.Equal("W18 Display", wheel.ModelName, "wheel");
            Assert.Equal("S09 Display", dash.ModelName, "dash");
            wheel.Clear();
            Assert.True(!wheel.Answered && dash.Answered, "a rim swap keeps the dash");
        }

        public static void TestDashIds()
        {
            foreach (byte id in new byte[] { 0x14, 0x41, 0x12, 0x21 }) Assert.True(DisplayIdentity.IsDash(id), $"0x{id:X2}");
            foreach (byte id in new byte[] { 0x17, 0x71 }) Assert.True(!DisplayIdentity.IsDash(id), $"0x{id:X2}");
        }
    }
}
