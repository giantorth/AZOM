using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Azom.Mcp
{
    /// <summary>What a TrueType or OpenType file calls itself: its name table. Host-free.</summary>
    internal static class FontNames
    {
        private const int Family = 1, Style = 2, Typographic = 16, TypographicStyle = 17, Windows = 3, English = 0x409;

        /// <summary>Its family names, the one for all weights first, and its style. Empty when the file can't be read.</summary>
        internal static (string[] Families, string Style) Read(byte[] file)
        {
            var names = new Dictionary<int, string>();
            try
            {
                int tables = U16(file, 4);
                for (int i = 0; i < tables; i++)
                {
                    int entry = 12 + 16 * i;
                    if (Encoding.ASCII.GetString(file, entry, 4) != "name") continue;
                    int table = checked((int)U32(file, entry + 8)), count = U16(file, table + 2), texts = table + U16(file, table + 4);
                    for (int n = 0; n < count; n++)
                    {
                        int at = table + 6 + 12 * n, id = U16(file, at + 6);
                        if (U16(file, at) != Windows || (names.ContainsKey(id) && U16(file, at + 4) != English)) continue;
                        names[id] = Encoding.BigEndianUnicode.GetString(file, texts + U16(file, at + 10), U16(file, at + 8));
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IndexOutOfRangeException || ex is OverflowException) { names.Clear(); }
            string Name(int id) => names.TryGetValue(id, out var s) ? s : "";
            return (new[] { Name(Typographic), Name(Family) }.Where(s => s.Length > 0).Distinct().ToArray(), Name(TypographicStyle).Length > 0 ? Name(TypographicStyle) : Name(Style));
        }

        private static int U16(byte[] b, int at) => b[at] << 8 | b[at + 1];
        private static uint U32(byte[] b, int at) => (uint)U16(b, at) << 16 | (uint)U16(b, at + 2);
    }
}
