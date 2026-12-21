using Azom.Protocol;
using Azom.Telemetry.Sessions;

namespace UnitTests
{
    /// <summary>SessionFrames against the literal frames the senders used to assemble
    /// (header + body, checksum over the whole array with a zero slot).</summary>
    public static class SessionFrameTests
    {
        private static byte[] Literal(params byte[] f)
        {
            f[f.Length - 1] = MozaProtocol.CalculateWireChecksum(f);
            return f;
        }

        private const byte G = MozaProtocol.TelemetrySendGroup;

        public static void TestShapesMatchLiterals()
        {
            foreach (byte dev in new byte[] { 0x17, 0x14, 0x12 })
            foreach (byte s in new byte[] { 0x01, 0x02, 0x09, 0x7E })
            {
                ushort seq = 0x7E21;
                byte lo = 0x21, hi = 0x7E;
                Assert.Bytes(Literal(0x7E, 0x0A, G, dev, 0x7C, 0x00, s, 0x81, 0x05, 0x00, 0x05, 0x00, 0xFD, 0x02, 0x00),
                    SessionFrames.Open(dev, s, 0x05), "open");
                Assert.Bytes(Literal(0x7E, 0x06, G, dev, 0x7C, 0x00, s, 0x00, 0x00, 0x00, 0x00),
                    SessionFrames.End(dev, s, 0), "close");
                Assert.Bytes(Literal(0x7E, 0x06, G, dev, 0x7C, 0x00, s, 0x00, lo, hi, 0x00),
                    SessionFrames.End(dev, s, seq), "end");
                Assert.Bytes(Literal(0x7E, 0x05, G, dev, 0xFC, 0x00, s, lo, hi, 0x00),
                    SessionFrames.Ack(dev, s, seq), "ack");
                Assert.Bytes(Literal(0x7E, 0x0A, G, dev, 0x7C, 0x00, s, 0x01, lo, hi, 0x00, 0x00, 0x00, 0x00, 0x00),
                    SessionFrames.Data(dev, s, seq, new byte[4]), "prime");
                Assert.Bytes(Literal(0x7E, 0x09, G, dev, 0x7C, 0x00, s, 0x01, lo, hi, 0xAA, 0x7E, 0xBB, 0x00),
                    SessionFrames.Data(dev, s, seq, new byte[] { 0xAA, 0x7E, 0xBB }), "data");
                Assert.Bytes(Literal(0x7E, 0x0A, G, dev, 0x7C, 0x27, 0x0F, 0x80, 0x05, 0x00, 0x03, 0x00, 0xFE, 0x01, 0x00),
                    SessionFrames.PortOpen(dev, 0x05, 0x03), "port open");
                Assert.Bytes(Literal(0x7E, 0x0A, G, dev, 0x7C, 0x23, 0x46, 0x80, 0x0D, 0x00, s, 0x00, 0xFE, 0x01, 0x00),
                    SessionFrames.PortActivate(dev, 0x0D, s), "port activate");
                Assert.Bytes(Literal(0x7E, 0x0A, G, dev, 0x7C, 0x1E, 0x6C, 0x80, lo, hi, s, 0x00, 0xFE, 0x01, 0x00),
                    SessionFrames.ConfigJsonOpenRequest(dev, s, seq), "configJson open request");
            }
        }
    }
}
