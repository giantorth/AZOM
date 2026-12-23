using System;
using System.IO;
using System.IO.Compression;

namespace Azom.Telemetry.Sessions
{
    /// <summary>
    /// zlib as the wheel speaks it (RFC 1950) — <c>78 9C</c> + deflate + big-endian
    /// Adler-32 — and the 9-byte envelope sessions 0x09/0x0a carry it in. Decoding
    /// is <see cref="SessionDataReassembler"/>'s.
    /// </summary>
    internal static class Zlib
    {
        /// <summary>
        /// zlib-compress. FLG <c>0x9C</c> (FLEVEL 2, default) is PitHouse's choice and
        /// satisfies RFC 1950's FCHECK. The deflate blocks come from .NET's
        /// <see cref="DeflateStream"/> and may differ from PitHouse's native zlib; the
        /// wheel accepts any valid stream.
        /// </summary>
        public static byte[] Compress(byte[] data)
        {
            using var output = new MemoryStream();
            output.WriteByte(0x78);
            output.WriteByte(0x9C);
            using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
                deflate.Write(data, 0, data.Length);
            uint adler = Adler32(data, 0, data.Length);
            output.WriteByte((byte)(adler >> 24));
            output.WriteByte((byte)(adler >> 16));
            output.WriteByte((byte)(adler >> 8));
            output.WriteByte((byte)adler);
            return output.ToArray();
        }

        /// <summary>
        /// <c>[00][comp_size u32 LE][uncomp_size u32 LE][zlib]</c> around
        /// <paramref name="uncompressed"/>. comp_size is the zlib length + 4, PitHouse's
        /// convention everywhere in this protocol: the wheel slices the zlib region as
        /// comp_size − 4, so the bare length truncates the stream and the wheel silently
        /// drops the message.
        /// </summary>
        public static byte[] Envelope(byte[] uncompressed)
        {
            byte[] compressed = Compress(uncompressed);
            var env = new byte[9 + compressed.Length];
            WriteU32LE(env, 1, (uint)compressed.Length + 4);
            WriteU32LE(env, 5, (uint)uncompressed.Length);
            Buffer.BlockCopy(compressed, 0, env, 9, compressed.Length);
            return env;
        }

        /// <summary>Adler-32 (RFC 1950).</summary>
        public static uint Adler32(byte[] data, int offset, int count)
        {
            const uint Mod = 65521;
            // Largest n such that 255n(n+1)/2 + (n+1)(Mod-1) fits in a uint.
            const int Nmax = 5552;
            uint a = 1, b = 0;
            int stop = offset + count;
            while (offset < stop)
            {
                int n = Math.Min(Nmax, stop - offset);
                for (int k = 0; k < n; k++)
                {
                    a += data[offset++];
                    b += a;
                }
                a %= Mod;
                b %= Mod;
            }
            return (b << 16) | a;
        }

        private static void WriteU32LE(byte[] dst, int at, uint v)
        {
            dst[at] = (byte)v;
            dst[at + 1] = (byte)(v >> 8);
            dst[at + 2] = (byte)(v >> 16);
            dst[at + 3] = (byte)(v >> 24);
        }
    }
}
