using System;

namespace Azom.Protocol
{
    /// <summary>
    /// The one builder for unstuffed host frames <c>7E len group dev payload chk</c>,
    /// len = payload length. Byte-stuffing is the connection's job.
    /// </summary>
    internal static class MozaFrame
    {
        /// <summary>Offset of the payload in a frame.</summary>
        public const int PayloadOffset = 4;

        /// <summary>Header + checksum bytes around a payload.</summary>
        public const int Overhead = 5;

        /// <summary>A whole frame around <paramref name="payload"/>.</summary>
        public static byte[] Build(byte group, byte device, params byte[] payload)
        {
            payload ??= Array.Empty<byte>();
            var frame = Create(group, device, payload.Length);
            Buffer.BlockCopy(payload, 0, frame, PayloadOffset, payload.Length);
            return Seal(frame);
        }

        /// <summary>
        /// A frame with a zeroed <paramref name="payloadLength"/>-byte payload at
        /// <see cref="PayloadOffset"/>, for builders that fill it in place; finish
        /// with <see cref="Seal"/>.
        /// </summary>
        public static byte[] Create(byte group, byte device, int payloadLength)
        {
            var frame = new byte[payloadLength + Overhead];
            frame[0] = MozaProtocol.MessageStart;
            frame[1] = (byte)payloadLength;
            frame[2] = group;
            frame[3] = device;
            return frame;
        }

        /// <summary>Set the trailing wire checksum; returns <paramref name="frame"/>.</summary>
        public static byte[] Seal(byte[] frame)
        {
            frame[frame.Length - 1] = MozaProtocol.CalculateWireChecksum(frame, frame.Length - 1);
            return frame;
        }
    }
}
