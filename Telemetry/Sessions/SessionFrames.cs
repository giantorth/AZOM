using Azom.Protocol;

namespace Azom.Telemetry.Sessions
{
    /// <summary>
    /// The host's session-layer frames on group <c>0x43</c>, addressed to the display
    /// device: <c>7C 00</c> session chunks, <c>FC 00</c> acks, the <c>7C 27</c> /
    /// <c>7C 23</c> port open + activate pair and the <c>7C 1E</c> configJson open
    /// request. Every sender builds them here. Seqs are little-endian. See
    /// docs/protocol/sessions/.
    /// </summary>
    internal static class SessionFrames
    {
        private const byte Group = MozaProtocol.TelemetrySendGroup;

        /// <summary>Channel open (type <c>0x81</c>): seq and session id = <paramref name="port"/>,
        /// receive window 765.</summary>
        public static byte[] Open(byte device, byte session, byte port)
            => MozaFrame.Build(Group, device, 0x7C, 0x00, session, 0x81, port, 0x00, port, 0x00, 0xFD, 0x02);

        /// <summary>End marker (type <c>0x00</c>), which also closes the session.</summary>
        public static byte[] End(byte device, byte session, ushort seq)
            => MozaFrame.Build(Group, device, 0x7C, 0x00, session, 0x00, Lo(seq), Hi(seq));

        /// <summary>Data chunk (type <c>0x01</c>) carrying <paramref name="payload"/>.</summary>
        public static byte[] Data(byte device, byte session, ushort seq, byte[] payload)
        {
            var frame = MozaFrame.Create(Group, device, 6 + payload.Length);
            int p = MozaFrame.PayloadOffset;
            frame[p] = 0x7C;
            frame[p + 1] = 0x00;
            frame[p + 2] = session;
            frame[p + 3] = 0x01;
            frame[p + 4] = Lo(seq);
            frame[p + 5] = Hi(seq);
            System.Buffer.BlockCopy(payload, 0, frame, p + 6, payload.Length);
            return MozaFrame.Seal(frame);
        }

        /// <summary>Cumulative ack of everything up to <paramref name="seq"/>.</summary>
        public static byte[] Ack(byte device, byte session, ushort seq)
            => MozaFrame.Build(Group, device, 0xFC, 0x00, session, Lo(seq), Hi(seq));

        /// <summary>Port open, <c>7C 27 0F 80</c>.</summary>
        public static byte[] PortOpen(byte device, byte port, byte session)
            => MozaFrame.Build(Group, device, 0x7C, 0x27, 0x0F, 0x80, port, 0x00, session, 0x00, 0xFE, 0x01);

        /// <summary>Port activate, <c>7C 23 46 80</c> (file-transfer / display activate).</summary>
        public static byte[] PortActivate(byte device, byte port, byte session)
            => MozaFrame.Build(Group, device, 0x7C, 0x23, 0x46, 0x80, port, 0x00, session, 0x00, 0xFE, 0x01);

        /// <summary>configJson open request, <c>7C 1E 6C 80</c>.</summary>
        public static byte[] ConfigJsonOpenRequest(byte device, byte port, ushort seq)
            => MozaFrame.Build(Group, device, 0x7C, 0x1E, 0x6C, 0x80, Lo(seq), Hi(seq), port, 0x00, 0xFE, 0x01);

        private static byte Lo(ushort v) => (byte)(v & 0xFF);
        private static byte Hi(ushort v) => (byte)(v >> 8);
    }
}
