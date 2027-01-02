using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Azom.Telemetry.Sessions;
using R = Azom.Telemetry.Sessions.SessionDataReassembler.ChunkInsertResult;

namespace UnitTests
{
    /// <summary>SessionDataReassembler: cumulative high-water mark, out-of-order hold
    /// (bundle VG9V7XB2), re-burst duplicates, restarts.</summary>
    public static class ReassemblerTests
    {
        // 9-byte envelope + zlib stream, as sessions 0x09/0x0a carry it.
        private static byte[] Message(string text)
        {
            byte[] raw = System.Text.Encoding.UTF8.GetBytes(text);
            byte[] z;
            using (var ms = new MemoryStream())
            {
                using (var zs = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                    zs.Write(raw, 0, raw.Length);
                z = ms.ToArray();
            }
            var env = new byte[9 + z.Length];
            env[0] = 0;
            BitConverter.GetBytes(z.Length + 4).CopyTo(env, 1);
            BitConverter.GetBytes(raw.Length).CopyTo(env, 5);
            z.CopyTo(env, 9);
            return env;
        }

        // Split into chunks of `size` payload bytes, each with a 4-byte trailer.
        private static List<byte[]> Chunks(byte[] msg, int size, byte trailer = 0xAA)
        {
            var list = new List<byte[]>();
            for (int i = 0; i < msg.Length; i += size)
            {
                int n = Math.Min(size, msg.Length - i);
                var c = new byte[n + 4];
                Array.Copy(msg, i, c, 0, n);
                for (int t = 0; t < 4; t++) c[n + t] = trailer;
                list.Add(c);
            }
            return list;
        }

        private static string Text(byte[]? b) => b == null ? "<null>" : System.Text.Encoding.UTF8.GetString(b);

        // Pseudo-random so it barely compresses and spans many chunks.
        private static string Payload(int n, int seed = 1)
        {
            var rnd = new Random(seed);
            return string.Concat(Enumerable.Range(0, n).Select(_ => (char)('!' + rnd.Next(90))));
        }

        public static void TestInOrder()
        {
            string text = Payload(400);
            var chunks = Chunks(Message(text), 32);
            var r = new SessionDataReassembler();
            for (int i = 0; i < chunks.Count; i++)
                Assert.Equal(R.Contiguous, r.Insert(10 + i, chunks[i]), $"chunk {i}");
            Assert.Equal(10 + chunks.Count - 1, r.HighWaterSeq, "high-water");
            Assert.Equal(text, Text(r.TryDecompress()), "message");
        }

        // VG9V7XB2: one chunk lands after the ones above it. The late chunk closes the
        // hole over every chunk already held, and the mark jumps past them.
        public static void TestOutOfOrderHeldUntilHoleFills()
        {
            string text = Payload(500);
            var chunks = Chunks(Message(text), 32);
            Assert.True(chunks.Count >= 8, "enough chunks");
            var r = new SessionDataReassembler();
            r.Insert(10, chunks[0]);
            r.Insert(11, chunks[1]);
            for (int i = 3; i < chunks.Count; i++)
            {
                Assert.Equal(R.GapDetected, r.Insert(10 + i, chunks[i]), $"ahead chunk {i}");
                Assert.Equal(11, r.HighWaterSeq, "mark holds at the hole");
            }
            Assert.True(r.TryDecompress() == null, "incomplete while the hole is open");
            Assert.Equal(R.Contiguous, r.Insert(12, chunks[2]), "hole filler");
            Assert.Equal(10 + chunks.Count - 1, r.HighWaterSeq, "mark past every held chunk");
            Assert.Equal(text, Text(r.TryDecompress()), "message");
        }

        // The hole filled by the wheel's own re-burst: the rest of that re-burst follows
        // and must read as duplicates, not as a restart that clears the buffer.
        public static void TestReburstAfterDrainIsDuplicate()
        {
            string text = Payload(500);
            var chunks = Chunks(Message(text), 32);
            var r = new SessionDataReassembler();
            r.Insert(10, chunks[0]);
            for (int i = 2; i < 6; i++) r.Insert(10 + i, chunks[i]);
            Assert.Equal(R.Contiguous, r.Insert(11, chunks[1]), "filler");
            Assert.Equal(15, r.HighWaterSeq, "drained");
            for (int i = 2; i < 6; i++)
                Assert.Equal(R.Duplicate, r.Insert(10 + i, chunks[i]), $"re-burst {i}");
            for (int i = 6; i < chunks.Count; i++)
                Assert.Equal(R.Contiguous, r.Insert(10 + i, chunks[i]), $"tail {i}");
            Assert.Equal(text, Text(r.TryDecompress()), "message");
        }

        // VQG40JE0 / 4YHV5HB4: after the re-burst behind a filled hole, the wheel sent
        // the first chunk past it once more after newer ones. Read as a restart it
        // cleared the buffer and pinned the ack below what the wheel had acked.
        public static void TestResendPastReburstIsDuplicate()
        {
            string text = Payload(900);
            var chunks = Chunks(Message(text), 32);
            Assert.True(chunks.Count >= 20, "enough chunks");
            var r = new SessionDataReassembler();
            for (int i = 0; i < 6; i++) r.Insert(10 + i, chunks[i]);
            r.Insert(18, chunks[8]);
            r.Insert(19, chunks[9]);
            Assert.Equal(R.Contiguous, r.Insert(16, chunks[6]), "late 16");
            r.Insert(20, chunks[10]);
            Assert.Equal(R.Contiguous, r.Insert(17, chunks[7]), "late 17 drains");
            Assert.Equal(20, r.HighWaterSeq, "drained");
            for (int i = 8; i <= 10; i++)
                Assert.Equal(R.Duplicate, r.Insert(10 + i, chunks[i]), $"re-burst {i}");
            for (int i = 11; i <= 15; i++)
                Assert.Equal(R.Contiguous, r.Insert(10 + i, chunks[i]), $"new {i}");
            Assert.Equal(R.Duplicate, r.Insert(21, chunks[11]), "first chunk past the re-burst, again");
            Assert.Equal(25, r.HighWaterSeq, "mark kept");
            for (int i = 16; i < chunks.Count; i++)
                Assert.Equal(R.Contiguous, r.Insert(10 + i, chunks[i]), $"tail {i}");
            Assert.Equal(text, Text(r.TryDecompress()), "message");
        }

        // A late copy of a decoded message's chunk is not the next message's start.
        public static void TestResendAfterDecodeIsDuplicate()
        {
            string first = Payload(300);
            var a = Chunks(Message(first), 32);
            var r = new SessionDataReassembler();
            for (int i = 0; i < a.Count; i++) r.Insert(10 + i, a[i]);
            Assert.Equal(first, Text(r.TryDecompress()), "first message");
            Assert.Equal(R.Duplicate, r.Insert(10 + a.Count - 3, a[a.Count - 3]), "late copy");
            string second = Payload(300, seed: 4);
            var b = Chunks(Message(second), 32, trailer: 0x33);
            for (int i = 0; i < b.Count; i++)
                r.Insert(10 + a.Count + i, b[i]);
            Assert.Equal(second, Text(r.TryDecompress()), "second message");
        }

        // A different message restarting on seqs the drain covered is a restart, not a
        // duplicate: the bytes differ.
        public static void TestRestartOnDrainedSeqsIsNotSwallowed()
        {
            var first = Chunks(Message(Payload(300)), 32);
            var r = new SessionDataReassembler();
            r.Insert(1, first[0]);
            r.Insert(3, first[2]);
            r.Insert(2, first[1]);
            Assert.Equal(3, r.HighWaterSeq, "drained");
            string second = "second message " + Payload(200, seed: 2);
            var next = Chunks(Message(second), 32, trailer: 0x55);
            Assert.Equal(R.Restart, r.Insert(2, next[0]), "restart");
            for (int i = 1; i < next.Count; i++)
                Assert.Equal(R.Contiguous, r.Insert(2 + i, next[i]), $"chunk {i}");
            Assert.Equal(second, Text(r.TryDecompress()), "second message");
        }

        public static void TestDuplicateOfLastAndOldRestart()
        {
            var chunks = Chunks(Message(Payload(200)), 32);
            var r = new SessionDataReassembler();
            r.Insert(20, chunks[0]);
            r.Insert(21, chunks[1]);
            Assert.Equal(R.Duplicate, r.Insert(21, chunks[1]), "same seq again");
            Assert.Equal(R.Restart, r.Insert(5, chunks[0]), "older seq, no drain");
            Assert.Equal(5, r.HighWaterSeq, "restarted at 5");
        }

        // A chunk that never comes leaves the held chunks unused; the next message
        // starting fresh (restart) clears them.
        public static void TestRestartClearsHeldChunks()
        {
            var chunks = Chunks(Message(Payload(300)), 32);
            var r = new SessionDataReassembler();
            r.Insert(10, chunks[0]);
            r.Insert(12, chunks[2]);
            string second = Payload(150, seed: 3);
            var next = Chunks(Message(second), 32, trailer: 0x11);
            Assert.Equal(R.Restart, r.Insert(1, next[0]), "restart");
            for (int i = 1; i < next.Count; i++) r.Insert(1 + i, next[i]);
            Assert.Equal(second, Text(r.TryDecompress()), "second message");
        }
    }
}
