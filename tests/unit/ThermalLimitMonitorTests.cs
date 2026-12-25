using Azom.Diagnostics;

namespace UnitTests
{
    public static class ThermalLimitMonitorTests
    {
        private const int Step = 500;

        // Feeds a constant temperature for the given time; returns the new clock.
        private static long Feed(ThermalLimitMonitor m, long now, int raw, int mode, int seconds, bool connected = true)
        {
            for (long end = now + seconds * 1000L; now < end; now += Step)
                m.Update(raw, mode, connected, now);
            return now;
        }

        public static void TestSustainedLimitSetsAndLatches()
        {
            var m = new ThermalLimitMonitor();
            long t = Feed(m, 0, 5950, 0, 29);
            Assert.True(!m.AtLimit && m.ReachedLimitRaw == 0, "not before the hold");
            t = Feed(m, t, 5950, 0, 3);
            Assert.True(m.AtLimit, "set after the hold");
            Assert.Equal(6000, m.ReachedLimitRaw, "limit reached");
            Feed(m, t, 4000, 0, 15);
            Assert.True(!m.AtLimit, "released");
            Assert.Equal(6000, m.ReachedLimitRaw, "still latched");
        }

        public static void TestBriefPeakIgnored()
        {
            var m = new ThermalLimitMonitor();
            long t = Feed(m, 0, 6100, 0, 20);
            t = Feed(m, t, 5800, 0, 1);
            Feed(m, t, 6100, 0, 20);
            Assert.True(!m.AtLimit && m.ReachedLimitRaw == 0, "dip restarts the hold");
        }

        public static void TestHysteresis()
        {
            var m = new ThermalLimitMonitor();
            long t = Feed(m, 0, 6000, 0, 31);
            t = Feed(m, t, 5750, 0, 60);
            Assert.True(m.AtLimit, "held inside the band");
            t = Feed(m, t, 5600, 0, 8);
            t = Feed(m, t, 5750, 0, 1);
            t = Feed(m, t, 5600, 0, 8);
            Assert.True(m.AtLimit, "short dips don't release");
            Feed(m, t, 5600, 0, 5);
            Assert.True(!m.AtLimit, "sustained dip releases");
        }

        public static void TestLimitFollowsPerformanceOutput()
        {
            var m = new ThermalLimitMonitor();
            long t = Feed(m, 0, 6500, 1, 60);
            Assert.True(!m.AtLimit, "65 C is under the Full limit");
            t = Feed(m, t, 7000, 1, 31);
            Assert.True(m.AtLimit, "Full limit");
            Assert.Equal(7000, m.ReachedLimitRaw, "Full limit reached");
        }

        public static void TestUnknownModeAndDisconnect()
        {
            var m = new ThermalLimitMonitor();
            long t = Feed(m, 0, 9000, -1, 60);
            Assert.True(!m.AtLimit, "unknown mode has no limit");
            t = Feed(m, t, 6000, 0, 31);
            Assert.True(m.AtLimit, "at limit");
            Feed(m, t, 6000, 0, 1, connected: false);
            Assert.True(!m.AtLimit, "disconnect clears");
            Assert.Equal(6000, m.ReachedLimitRaw, "disconnect keeps the latch");
        }
    }
}
