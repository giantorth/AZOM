using System;
using Azom.Telemetry.Sessions;

namespace UnitTests
{
    /// <summary>Retransmit tracking per target device.</summary>
    public static class SessionTrackingTests
    {
        private static byte[] DataFrame(byte device, byte session, int seq)
            => SessionFrames.Data(device, session, (ushort)seq, new byte[] { 1, 2, 3, 4, 5, 6 });

        // The CM2 (bridged 0x14, standalone 0x12) fc:00-acks data chunks like the wheel.
        public static void TestTracksEveryTargetDevice()
        {
            foreach (byte dev in new byte[] { 0x17, 0x14, 0x12 })
            {
                var r = new SessionRetransmitter();
                r.Track(DataFrame(dev, 0x02, 40));
                Assert.True(r.Contains(0x02, 40), $"dev 0x{dev:X2} tracked");
                r.Ack(0x02, 40);
                Assert.True(!r.Contains(0x02, 40), $"dev 0x{dev:X2} acked");
            }
        }

        public static void TestIgnoresOtherGroups()
        {
            var frame = DataFrame(0x17, 0x02, 40);
            frame[2] = 0x41;
            var r = new SessionRetransmitter();
            r.Track(frame);
            Assert.Equal(0, r.QueueSize, "queue");
        }
    }
}
