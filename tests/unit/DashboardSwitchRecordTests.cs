using System;
using Azom.Telemetry.Dashboard;
using Azom.Telemetry.Sessions;

namespace UnitTests
{
    /// <summary>kind=4 dashboard-switch record: slot and page, both directions.</summary>
    public static class DashboardSwitchRecordTests
    {
        // Session chunk as the dispatcher hands it over: record + 4-byte CRC trailer.
        private static byte[] Chunk(byte[] record)
        {
            var chunk = new byte[record.Length + 4];
            Array.Copy(record, chunk, record.Length);
            return chunk;
        }

        public static void TestCarriesSlotAndPage()
        {
            foreach (var (slot, page) in new[] { (0, 0), (1, 0), (1, 1), (12, 11) })
            {
                var body = SessionPropertyPushBuilder.BuildDashboardSwitchBody((uint)slot, (uint)page);
                Assert.Equal(page, (int)body[17], "page field");
                Assert.True(FfRecordReader.TryFindDashboardSwitch(Chunk(body), out int s, out int p), "found");
                Assert.Equal(slot, s, "slot");
                Assert.Equal(page, p, "page");
            }
        }

        // The saved page belongs to a dashboard, whichever key form names it.
        public static void TestKeyFormsNameTheSameDashboard()
        {
            foreach (var key in new[] { "wheel:No Hesi", "file:No Hesi.mzdash:0123abcd", "builtin:No Hesi" })
                Assert.Equal("No Hesi", DashboardKey.NameOf(key)!, key);
            Assert.True(DashboardKey.NameOf(null) == null && DashboardKey.NameOf("other") == null, "no name");
        }

        // A captured kind=16 value: the display's free and total bytes.
        public static void TestReadsStorage()
        {
            var value = new byte[] { 0, 0xe0, 0x07, 0xb1, 0, 0, 0, 0, 0, 0x40, 0xfc, 0xb8, 0, 0, 0, 0 };
            Assert.True(SessionPropertyPushBuilder.TryParseStorage(value, out long free, out long total), "parsed");
            Assert.Equal(2970083328L, free, "free");
            Assert.Equal(3103539200L, total, "total");
            value[4] = 1;
            Assert.True(!SessionPropertyPushBuilder.TryParseStorage(value, out _, out _), "free above total");
            Assert.True(!SessionPropertyPushBuilder.TryParseStorage(new byte[8], out _, out _), "wrong size");
        }

        public static void TestRejectsOtherRecordsAndDamage()
        {
            var other = SessionPropertyPushBuilder.BuildU64Body(SessionPropertyPushBuilder.KindDashStandbyMs, 1);
            Assert.True(!FfRecordReader.TryFindDashboardSwitch(Chunk(other), out _, out _), "other kind");
            var body = SessionPropertyPushBuilder.BuildDashboardSwitchBody(1, 1);
            body[17] = 2;
            Assert.True(!FfRecordReader.TryFindDashboardSwitch(Chunk(body), out _, out _), "bad crc");
        }
    }
}
