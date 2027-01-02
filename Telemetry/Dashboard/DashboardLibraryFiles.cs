using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Azom.Telemetry.Dashboard
{
    /// <summary>What a dashboard occupies on disk across the library folders.</summary>
    internal static class DashboardLibraryFiles
    {
        /// <summary>
        /// Everything to remove so that <paramref name="name"/> (an mzdash file name without
        /// extension) is no longer in the library: PitHouse, Studio and the imports can each
        /// hold a copy, and removing only the one in use would bring back the next.
        /// Each entry is the dashboard's own folder, or just the file where the folder isn't
        /// only this dashboard's.
        /// </summary>
        public static IReadOnlyList<string> DeleteTargets(IReadOnlyList<string> libraryFolders, string name)
        {
            var targets = new List<string>();
            if (string.IsNullOrEmpty(name)) return targets;
            foreach (var folder in libraryFolders)
            {
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) continue;
                foreach (var file in Directory.GetFiles(folder, "*.mzdash", SearchOption.AllDirectories))
                {
                    if (!SameName(Path.GetFileNameWithoutExtension(file), name)) continue;
                    string target = TargetFor(file, name, libraryFolders);
                    if (!targets.Contains(target, StringComparer.OrdinalIgnoreCase)) targets.Add(target);
                }
            }
            return targets;
        }

        // <root>/<Name>/<Name>.mzdash is how every source stores one. Anything else (a custom
        // folder can be any folder) loses only the file.
        private static string TargetFor(string file, string name, IReadOnlyList<string> libraryFolders)
        {
            string dir = Path.GetDirectoryName(file) ?? "";
            if (dir.Length == 0 || !SameName(Path.GetFileName(dir), name)) return file;
            string inside = Normalize(dir) + Path.DirectorySeparatorChar;
            if (libraryFolders.Any(f => !string.IsNullOrEmpty(f)
                    && (Normalize(f) + Path.DirectorySeparatorChar).StartsWith(inside, StringComparison.OrdinalIgnoreCase)))
                return file;
            return Directory.GetFiles(dir, "*.mzdash", SearchOption.AllDirectories).Length == 1 ? dir : file;
        }

        private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static string Normalize(string path) =>
            Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
