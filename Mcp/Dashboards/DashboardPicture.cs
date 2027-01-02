using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Azom.Telemetry.Frames;
using Azom.UI.DjsonImport;

namespace Azom.Mcp
{
    /// <summary>An image file an app adds to a dashboard: complete, PNG or JPEG, and not larger
    /// than the screen can use. Host-free.</summary>
    internal sealed class DashboardPicture
    {
        /// <summary>The largest image seen on a wheel is 2340x744, on a 780x248 screen.</summary>
        internal const int MaxScale = 3;

        public byte[] Bytes { get; private set; } = Array.Empty<byte>();
        public int Width { get; private set; }
        public int Height { get; private set; }
        /// <summary>As an element's src names it. The name is the hash of the content.</summary>
        public string Src { get; private set; } = "";
        public string FileName => Src.Substring("MD5/".Length);

        internal static DashboardPicture FromBase64(string text)
        {
            int comma = text.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? text.IndexOf(',') : -1;
            try { return Read(Convert.FromBase64String(text.Substring(comma + 1))); }
            catch (FormatException) { throw new McpToolException("data isn't valid base64."); }
        }

        internal static DashboardPicture Read(byte[] bytes)
        {
            string? ext = ResourceExtractor.SniffExtension(bytes);
            var (width, height) = ext == ".png" ? Png(bytes) : ext == ".jpg" ? Jpeg(bytes) : throw new McpToolException("The image has to be a PNG or a JPEG.");
            if (width <= 0 || height <= 0) throw new McpToolException("The image is damaged or not complete.");
            return new DashboardPicture { Bytes = bytes, Width = width, Height = height, Src = "MD5/" + ResourceExtractor.Md5Hex(bytes) + ext };
        }

        /// <summary>Throws when it is too large for the dashboard; returns a warning when it is
        /// larger than the dashboard can show.</summary>
        internal string? CheckSize(int width, int height)
        {
            if (Width > width * MaxScale || Height > height * MaxScale)
                throw new McpToolException($"The image is {Width}x{Height}, the dashboard {width}x{height}. Make it as large as its element, and not larger than the dashboard. Nothing was added.");
            return Width > width || Height > height
                ? $"The image is {Width}x{Height}, larger than the dashboard ({width}x{height}). That only costs memory: make it as large as its element." : null;
        }

        /// <summary>Whether a file is in one of the folders or below. "..", "." and slashes are
        /// resolved first; the disk isn't asked.</summary>
        internal static bool IsIn(string file, IEnumerable<string> folders)
        {
            string full = Path.GetFullPath(file);
            return folders.Any(f => full.StartsWith(Path.GetFullPath(f).TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        }

        private static int Int(byte[] b, int at) => b[at] << 24 | b[at + 1] << 16 | b[at + 2] << 8 | b[at + 3];

        /// <summary>The size, or 0 when a chunk is damaged or the end is missing.</summary>
        private static (int, int) Png(byte[] b)
        {
            int width = 0, height = 0;
            for (int at = 8; at <= b.Length - 12;)
            {
                int length = Int(b, at);
                if (length < 0 || length > b.Length - at - 12) break;
                if (TierDefinitionBuilder.Crc32(b, at + 4, length + 4) != (uint)Int(b, at + 8 + length)) break;
                string type = Encoding.ASCII.GetString(b, at + 4, 4);
                if (type == "IHDR" && length == 13) (width, height) = (Int(b, at + 8), Int(b, at + 12));
                if (type == "IEND") return (width, height);
                at += length + 12;
            }
            return (0, 0);
        }

        /// <summary>The size from the frame header, or 0 when there is none or the end is missing.</summary>
        private static (int, int) Jpeg(byte[] b)
        {
            int end = b.Length;
            while (end > 2 && b[end - 1] == 0) end--;
            if (b[end - 2] != 0xFF || b[end - 1] != 0xD9) return (0, 0);
            for (int at = 2; at <= b.Length - 9 && b[at] == 0xFF;)
            {
                int marker = b[at + 1];
                if (marker == 0xFF) { at++; continue; }
                if (marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC)
                    return (b[at + 7] << 8 | b[at + 8], b[at + 5] << 8 | b[at + 6]);
                at += 2 + (b[at + 2] << 8 | b[at + 3]);
            }
            return (0, 0);
        }
    }
}
