using Azom.Telemetry.Sessions;

namespace UnitTests
{
    public static class DisplaySettingSyncTests
    {
        public static void TestMatchingReportSendsNothing()
        {
            var s = new DisplaySettingSync();
            s.Want(1);
            s.OnReported(1);
            Assert.True(!s.TryTake(out _), "screen already holds it");
        }

        public static void TestDifferenceSentOnce()
        {
            var s = new DisplaySettingSync();
            s.Want(5);
            s.OnReported(1);
            Assert.True(s.TryTake(out int m), "differs");
            Assert.Equal(5, m, "minutes");
            s.NoteSent(5, delivered: true);
            s.OnReported(5);
            Assert.True(!s.TryTake(out _), "echo");
        }

        public static void TestRoundingScreenDoesNotLoop()
        {
            var s = new DisplaySettingSync();
            s.NoteSent(7, delivered: true);
            s.OnReported(5);
            Assert.True(!s.TryTake(out _), "no resend on a differing echo");
        }

        public static void TestProfileSwitchAndReconnect()
        {
            var s = new DisplaySettingSync();
            s.Want(1);
            s.OnReported(1);
            s.TryTake(out _);
            s.Want(10);
            Assert.True(s.TryTake(out int m) && m == 10, "new profile's value");
            s.NoteSent(10, delivered: true);
            s.SessionReset();
            s.OnReported(1);
            Assert.True(s.TryTake(out m) && m == 10, "other value after a reconnect");
        }

        public static void TestUndeliveredIsRetried()
        {
            var s = new DisplaySettingSync();
            s.NoteSent(3, delivered: false);
            Assert.True(s.TryTake(out int m) && m == 3, "sent once the session is up");
        }

        public static void TestScreenThatNeverReports()
        {
            var s = new DisplaySettingSync();
            s.Want(80);
            Assert.True(s.TryTake(out int v) && v == 80, "unknown, so sent");
            s.NoteSent(80, delivered: true);
            s.Want(80);
            Assert.True(!s.TryTake(out _), "repeat apply sends nothing");
        }

        public static void TestZeroDropsTheOldValue()
        {
            var s = new DisplaySettingSync();
            s.Want(50);
            s.Want(0);
            s.OnReported(100);
            Assert.True(!s.TryTake(out _), "previous profile's value isn't sent");
        }

        public static void TestNothingWanted()
        {
            var s = new DisplaySettingSync();
            s.Want(-1);
            s.OnReported(1);
            Assert.True(!s.HasWanted && !s.TryTake(out _), "leaves the screen alone");
        }
    }
}
