using Azom.Telemetry.Dashboard;

namespace UnitTests
{
    public static class IdleGameStateTests
    {
        private const int Step = 50;

        // Feeds a constant state for the given time; returns the new clock.
        private static long Feed(IdleGameState s, long now, bool open, bool driving, int ms)
        {
            for (long end = now + ms; now < end; now += Step) s.Update(open, driving, now);
            return now;
        }

        public static void TestTelemetryDropoutsKeepDriving()
        {
            var s = new IdleGameState();
            long t = Feed(s, 0, true, true, 5000);
            for (int i = 0; i < 5; i++)
            {
                // Process still detected, then a telemetry-only game that looks closed.
                t = Feed(s, t, true, false, 29_000);
                t = Feed(s, t, true, true, 200);
                t = Feed(s, t, false, false, 29_000);
                t = Feed(s, t, true, true, 200);
                Assert.True(s.GameOpen && s.Driving, "dropout " + i);
            }
        }

        public static void TestSustainedStopGoesIdle()
        {
            var s = new IdleGameState();
            long t = Feed(s, 0, true, true, 5000);
            t = Feed(s, t, true, false, 29_900);
            Assert.True(s.Driving, "not before the hold");
            t = Feed(s, t, true, false, 300);
            Assert.True(s.GameOpen && !s.Driving, "paused");
            Feed(s, t, false, false, 30_100);
            Assert.True(!s.GameOpen, "closed");
        }

        public static void TestDrivingLeavesIdleAtOnce()
        {
            var s = new IdleGameState();
            long t = Feed(s, 0, true, true, 1000);
            t = Feed(s, t, false, false, 31_000);
            Assert.True(!s.GameOpen && !s.Driving, "idle");
            Assert.True(s.Update(true, true, t), "reported");
            Assert.True(s.GameOpen && s.Driving, "first driving sample");
        }

        public static void TestGameOpeningInMenusNeverCountsAsDriving()
        {
            var s = new IdleGameState();
            long t = Feed(s, 0, false, false, 1000);
            for (int i = 0; i < 60; i++)
            {
                t = Feed(s, t, true, false, Step);
                Assert.True(!s.Driving, "menus");
            }
            Assert.True(s.GameOpen, "open");
        }

        public static void TestQuietFeedMeansNoGame()
        {
            var s = new IdleGameState();
            long t = Feed(s, 0, true, true, 1000);
            s.ExpireQuietFeed(t + 29_000);
            Assert.True(s.GameOpen && s.Driving, "a stall is held");
            s.ExpireQuietFeed(t + 30_000);
            Assert.True(!s.GameOpen && !s.Driving, "expired");
        }
    }
}
