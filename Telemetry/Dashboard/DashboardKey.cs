using System;
using System.Collections.Generic;
using System.IO;

namespace Azom.Telemetry.Dashboard
{
    /// <summary>
    /// The profile's dashboard key: <c>builtin:&lt;name&gt;</c>, <c>file:&lt;filename&gt;:&lt;sha1-first-8&gt;</c>
    /// (the hash keeps identically-named files with different contents apart), or a
    /// <see cref="WheelDashboardKey"/>. Also the one name → slot lookup against a
    /// device's dashboard list.
    /// </summary>
    public static class DashboardKey
    {
        public const string BuiltinPrefix = "builtin:";
        public const string FilePrefix = "file:";

        public static string Builtin(string name) => BuiltinPrefix + name;

        public static string File(string filename, string hash) => FilePrefix + filename + ":" + hash;

        public static bool IsFileKey(string? key)
            => key != null && key.StartsWith(FilePrefix, StringComparison.OrdinalIgnoreCase);

        /// <summary>The file name (with extension) of a <c>file:</c> key; null for any other key.</summary>
        public static string? FileName(string? key)
        {
            if (!IsFileKey(key)) return null;
            string remainder = key!.Substring(FilePrefix.Length);
            int colon = remainder.LastIndexOf(':');
            return colon > 0 ? remainder.Substring(0, colon) : remainder;
        }

        /// <summary>The dashboard name a <c>file:</c> key's slot carries: its file name without extension.</summary>
        public static string? FileDashboardName(string? key)
            => FileName(key) is string f ? Path.GetFileNameWithoutExtension(f) : null;

        /// <summary>The name of a <c>builtin:</c> key; null for any other key.</summary>
        public static string? BuiltinName(string? key)
            => key != null && key.StartsWith(BuiltinPrefix, StringComparison.OrdinalIgnoreCase)
                ? key.Substring(BuiltinPrefix.Length) : null;

        /// <summary>The dashboard name any key form carries (a legacy <c>wheel:&lt;id&gt;</c>
        /// yields the id); null when there is none.</summary>
        public static string? NameOf(string? key)
            => WheelDashboardKey.IsWheelKey(key) ? key!.Substring(WheelDashboardKey.Prefix.Length)
               : FileDashboardName(key) ?? BuiltinName(key);

        /// <summary>The first slot named <paramref name="name"/> (case-insensitive); -1 when none.</summary>
        public static int SlotOf(IReadOnlyList<string>? slots, string? name)
        {
            if (slots == null || string.IsNullOrEmpty(name)) return -1;
            for (int i = 0; i < slots.Count; i++)
                if (!string.IsNullOrEmpty(slots[i]) && string.Equals(slots[i], name, StringComparison.OrdinalIgnoreCase))
                    return i;
            return -1;
        }
    }
}
