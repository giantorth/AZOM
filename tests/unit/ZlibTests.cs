using System;
using System.IO;
using System.IO.Compression;
using Azom.Telemetry.Sessions;

namespace UnitTests
{
    /// <summary>Zlib against the four compress/envelope copies it replaced (their code,
    /// verbatim), and round-trip through the reassembler's decoder.</summary>
    public static class ZlibTests
    {
        private static byte[] OldCompress(byte[] data)
        {
            using var output = new MemoryStream();
            output.WriteByte(0x78);
            output.WriteByte(0x9C);
            using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
                deflate.Write(data, 0, data.Length);
            uint a = 1, b = 0;
            for (int i = 0; i < data.Length; i++)
            {
                a = (a + data[i]) % 65521;
                b = (b + a) % 65521;
            }
            uint adler = (b << 16) | a;
            output.WriteByte((byte)((adler >> 24) & 0xFF));
            output.WriteByte((byte)((adler >> 16) & 0xFF));
            output.WriteByte((byte)((adler >> 8) & 0xFF));
            output.WriteByte((byte)(adler & 0xFF));
            return output.ToArray();
        }

        private static byte[] OldEnvelope(byte[] uncompressed)
        {
            byte[] compressed = OldCompress(uncompressed);
            var env = new byte[9 + compressed.Length];
            env[0] = 0x00;
            uint c = (uint)compressed.Length + 4;
            env[1] = (byte)(c & 0xFF); env[2] = (byte)((c >> 8) & 0xFF);
            env[3] = (byte)((c >> 16) & 0xFF); env[4] = (byte)((c >> 24) & 0xFF);
            uint u = (uint)uncompressed.Length;
            env[5] = (byte)(u & 0xFF); env[6] = (byte)((u >> 8) & 0xFF);
            env[7] = (byte)((u >> 16) & 0xFF); env[8] = (byte)((u >> 24) & 0xFF);
            Array.Copy(compressed, 0, env, 9, compressed.Length);
            return env;
        }

        public static void TestMatchesOldCopies()
        {
            var rnd = new Random(7);
            foreach (int n in new[] { 0, 1, 2, 100, 5551, 5552, 5553, 20000, 70000 })
            {
                var data = new byte[n];
                // Mixed: compressible runs and noise, all byte values incl. 0xFF.
                for (int i = 0; i < n; i++) data[i] = (i / 64) % 3 == 0 ? (byte)rnd.Next(256) : (byte)(i % 7 == 0 ? 0xFF : 'a');
                Assert.Bytes(OldCompress(data), Zlib.Compress(data), $"compress {n}");
                Assert.Bytes(OldEnvelope(data), Zlib.Envelope(data), $"envelope {n}");
            }
        }

        public static void TestEnvelopeDecodes()
        {
            var text = System.Text.Encoding.UTF8.GetBytes("{\"configJson()\":{\"dashboards\":[\"a\",\"b\"]},\"id\":11}");
            var env = Zlib.Envelope(text);
            var chunk = new byte[env.Length + 4];
            Array.Copy(env, chunk, env.Length);
            var r = new SessionDataReassembler();
            r.Insert(1, chunk);
            Assert.Bytes(text, r.TryDecompress(), "decoded");
        }
    }
}
