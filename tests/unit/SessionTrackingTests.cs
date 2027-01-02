using System;
using System.Collections.Generic;
using System.Text;
using Azom.Telemetry.Dashboard;
using Azom.Telemetry.Sessions;

namespace UnitTests
{
    /// <summary>Retransmit tracking per target device, and per-session config
    /// reassembly (0x09 and 0x0a run separate seq spaces).</summary>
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

        // The peer discards whatever arrives past a gap. After acks have freed slots
        // the queue's own order is close to backwards.
        public static void TestRetransmitsInSequenceOrder()
        {
            foreach (bool held in new[] { true, false })
            {
                var r = new SessionRetransmitter();
                if (held) r.HoldSession(0x04);
                for (int seq = 1; seq <= 100; seq++) r.Track(DataFrame(0x17, 0x04, seq));
                r.Ack(0x04, 50);
                for (int seq = 101; seq <= 150; seq++) r.Track(DataFrame(0x17, 0x04, seq));
                r.Ack(0x04, 100);
                System.Threading.Thread.Sleep(150);

                var due = r.DueRetransmits(30);
                Assert.Equal(held ? 8 : 50, due.Count, $"held={held} due");
                for (int i = 0; i < due.Count; i++)
                    Assert.Equal(101 + i, due[i][8] | (due[i][9] << 8), $"held={held} seq at {i}");
            }
        }

        // A chunk still in the write queue must not be queued again.
        public static void TestBackoffStartsWhenWritten()
        {
            var r = new SessionRetransmitter();
            var written = new System.Threading.Tasks.TaskCompletionSource<bool>();
            r.Send(DataFrame(0x17, 0x01, 5), _ => written.Task);
            System.Threading.Thread.Sleep(150);
            Assert.Equal(0, r.DueRetransmits(30).Count, "still queued");
            Assert.True(r.HasWaiting(0x01), "waiting");

            written.SetResult(true);
            Assert.Equal(0, r.DueRetransmits(30).Count, "just written");
            Assert.True(!r.HasWaiting(0x01), "no longer waiting");
            System.Threading.Thread.Sleep(150);
            var due = r.DueRetransmits(30);
            Assert.Equal(1, due.Count, "unacked after the backoff");

            var again = new System.Threading.Tasks.TaskCompletionSource<bool>();
            r.Resend(due[0], _ => again.Task);
            System.Threading.Thread.Sleep(250);
            Assert.Equal(0, r.DueRetransmits(30).Count, "the resend is queued");
            r.Ack(0x01, 5);
            Assert.True(!r.HasPending(0x01), "acked");
        }

        // Chunk payloads as the dispatcher hands them over: slice + 4-byte CRC trailer.
        private static List<byte[]> Chunks(byte[] msg, int size)
        {
            var list = new List<byte[]>();
            for (int i = 0; i < msg.Length; i += size)
            {
                int n = Math.Min(size, msg.Length - i);
                var c = new byte[n + 4];
                Array.Copy(msg, i, c, 0, n);
                list.Add(c);
            }
            return list;
        }

        // A wheel pushing on both config sessions: interleaving must not read as a
        // restart of either stream, each ack is its own session's high-water mark, and
        // the RPC reply reaches OtherMessage.
        public static void TestConfigSessionsReassembleSeparately()
        {
            var state = Zlib.Envelope(Encoding.UTF8.GetBytes(
                "{\"TitleId\":1,\"configJsonList\":[\"Core\",\"Grids\"],\"rootDirPath\":\"/home/moza\"}"));
            var reply = Zlib.Envelope(Encoding.UTF8.GetBytes("{\"completelyRemove()\":\"\",\"id\":10}"));
            var s09 = Chunks(state, 8);
            var s0a = Chunks(reply, 8);
            Assert.True(s09.Count > 2 && s0a.Count > 2, "both span several chunks");

            var client = new ConfigJsonClient { CacheKey = 0xEE };
            client.HardReset();
            var others = new List<byte[]>();
            client.OtherMessage = others.Add;
            bool ready = false;
            for (int i = 0; i < Math.Max(s09.Count, s0a.Count); i++)
            {
                if (i < s09.Count)
                {
                    var res = client.OnChunk(0x09, 100 + i, s09[i], out int ack);
                    Assert.Equal(100 + i, ack, $"0x09 ack {i}");
                    ready |= res == ConfigJsonClient.ChunkResult.StateReady;
                }
                if (i < s0a.Count)
                {
                    client.OnChunk(0x0a, 5 + i, s0a[i], out int ack);
                    Assert.Equal(5 + i, ack, $"0x0a ack {i}");
                }
            }
            Assert.True(ready, "0x09 state decoded");
            Assert.Equal("Core,Grids", string.Join(",", client.LastState!.ConfigJsonList), "configJsonList");
            Assert.Equal(1, others.Count, "RPC replies routed");
            Assert.True(Encoding.UTF8.GetString(others[0]).Contains("\"id\":10"), "reply body");
            client.HardReset();
        }

        // A re-opened session restarts at open-seq + 1 (open-seq 9 every time in
        // VQG40JE0), so an unchanged list comes again on the same seqs and bytes.
        public static void TestDeviceInitTakesRepeatedPush()
        {
            var state = Zlib.Envelope(Encoding.UTF8.GetBytes(
                "{\"TitleId\":1,\"configJsonList\":[\"Core\"],\"rootDirPath\":\"/home/moza\"}"));
            var chunks = Chunks(state, 8);
            var client = new ConfigJsonClient { CacheKey = 0xED };
            client.HardReset();
            for (int pass = 0; pass < 2; pass++)
            {
                if (pass == 1) client.ResetSession(0x09);
                var last = ConfigJsonClient.ChunkResult.Buffered;
                for (int i = 0; i < chunks.Count; i++)
                    last = client.OnChunk(0x09, 10 + i, chunks[i], out _);
                Assert.Equal(ConfigJsonClient.ChunkResult.StateReady, last, $"pass {pass}");
            }
            client.HardReset();
        }
    }
}
