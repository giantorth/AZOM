namespace Azom.Telemetry.Frames
{
    public static partial class TierDefinitionBuilder
    {
        /// <summary>
        /// Standard CRC-32 (ISO 3309 / zlib / Ethernet).
        /// Polynomial 0xEDB88320 (reflected), init 0xFFFFFFFF, xor-out 0xFFFFFFFF.
        /// </summary>
        public static uint Crc32(byte[] data, int offset, int length)
        {
            // Table-driven: this runs on the serial read thread for every inbound
            // chunk (catalog, tile-server, FF records) and per outbound chunk.
            var table = s_crc32Table;
            uint crc = 0xFFFFFFFF;
            int end = offset + length;
            for (int i = offset; i < end; i++)
                crc = table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFF;
        }

        private static readonly uint[] s_crc32Table = BuildCrc32Table();

        private static uint[] BuildCrc32Table()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int bit = 0; bit < 8; bit++)
                    c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320 : c >> 1;
                table[n] = c;
            }
            return table;
        }
    }
}
