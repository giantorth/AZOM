using System;
using System.Security.Cryptography;
using System.Text;

namespace Azom.Devices
{
    /// <summary>
    /// What tells one rim from another of the same model (docs/multi-wheel-same-model.md):
    /// its serial, else its MCU UID. Keys hold a truncated SHA-256, never the raw value —
    /// the settings file ships in bug reports.
    /// </summary>
    internal static class WheelIdentity
    {
        /// <summary>Settled with nothing to tell the rim by (FSR V1, an unprovisioned rim).</summary>
        public const string None = "none";

        private const string SerialPrefix = "sn:";
        private const string UidPrefix = "uid:";
        private const int TailChars = 4;

        public static bool IsSerial(string? key) =>
            key != null && key.StartsWith(SerialPrefix, StringComparison.Ordinal);

        public static bool IsUid(string? key) =>
            key != null && key.StartsWith(UidPrefix, StringComparison.Ordinal);

        /// <summary>Key for a wheel serial; null when it is empty or one repeated character.</summary>
        public static string? SerialKey(string? serial)
        {
            var s = Usable(serial);
            return s == null ? null : SerialPrefix + Hash(Encoding.UTF8.GetBytes(s));
        }

        /// <summary>Key for a wheel MCU UID; null when <see cref="UidHash"/> is.</summary>
        public static string? UidKey(byte[]? uid) => UidHash(uid) is string h ? UidPrefix + h : null;

        /// <summary>Hash of a wheel MCU UID. Null when the UID is missing or unprovisioned
        /// (all one byte, shared by many wheels).</summary>
        public static string? UidHash(byte[]? uid)
        {
            if (uid == null || uid.Length < 8) return null;
            bool uniform = true;
            for (int i = 1; i < uid.Length && uniform; i++)
                uniform = uid[i] == uid[0];
            return uniform ? null : Hash(uid);
        }

        /// <summary>The last characters of a serial, for display.</summary>
        public static string SerialTail(string? serial)
        {
            var s = Usable(serial) ?? "";
            return s.Length <= TailChars ? s : s.Substring(s.Length - TailChars);
        }

        /// <summary>The last characters of a UID's hex, for display.</summary>
        public static string UidTail(byte[]? uid)
        {
            if (uid == null || uid.Length == 0) return "";
            var hex = BitConverter.ToString(uid).Replace("-", "");
            return hex.Length <= TailChars ? hex : hex.Substring(hex.Length - TailChars);
        }

        private static string? Usable(string? serial)
        {
            var s = serial?.Trim();
            if (string.IsNullOrEmpty(s)) return null;
            for (int i = 1; i < s!.Length; i++)
                if (s[i] != s[0]) return s;
            return null;
        }

        private static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes), 0, 8).Replace("-", "").ToLowerInvariant();
        }
    }
}
