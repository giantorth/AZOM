using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Azom.Sdk;

namespace Azom.UI
{
    /// <summary>
    /// Finds files in the MOZA Pit House install's <c>bin\</c> (Dashboard Studio,
    /// FirmwareManager). Only ever READS MOZA-owned state (the registry, the
    /// stub's backup of it).
    /// </summary>
    internal static class PitHouseInstall
    {
        private const string MozaRegSubKey = @"Software\MOZA\PitHouse";
        private const string MozaRegValueName = "path";

        // Per file name. Both the hit and the miss are cached so a missing install
        // doesn't re-stat four paths on every UI interaction; callers pass
        // force:true (a Refresh) to pick up a mid-session install.
        private static readonly Dictionary<string, string?> s_cache =
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        private static readonly object s_gate = new object();

        /// <summary>
        /// Full path of <paramref name="fileName"/> in the PitHouse install, or null
        /// when PitHouse isn't installed. Never resolves into the plugin's own CoAP
        /// stub — see the registry-hijack note on <see cref="Probe"/>.
        /// </summary>
        public static string? FindBinFile(string fileName, bool force = false)
        {
            lock (s_gate)
            {
                if (!force && s_cache.TryGetValue(fileName, out var cached)) return cached;
                string? hit = Probe(fileName);
                s_cache[fileName] = hit;
                return hit;
            }
        }

        /// <summary>
        /// Probe order matters. <see cref="CoapStubManager"/> deliberately
        /// redirects <c>HKCU\Software\MOZA\PitHouse\path</c> to its own
        /// impersonation stub while SDK emulation runs, so the live registry
        /// value is frequently OURS, not the user's PitHouse. The saved
        /// original in <see cref="CoapStubManager.RegistryBackupPath"/>
        /// therefore wins, and any value that resolves inside our stub
        /// directory is rejected outright.
        /// </summary>
        private static string? Probe(string fileName)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return null;

            // 1. The user's original PitHouse path, saved before we hijacked it.
            string? hit = TryFromPitHouseExe(ReadRegistryBackupValue(), fileName);
            if (hit != null) return hit;

            // 2. The live registry value — unless it's our own stub.
            hit = TryFromPitHouseExe(ReadRegistryPathValue(), fileName);
            if (hit != null) return hit;

            // 3. Well-known install roots.
            foreach (var special in new[] { Environment.SpecialFolder.ProgramFilesX86,
                                            Environment.SpecialFolder.ProgramFiles })
            {
                string root;
                try { root = Environment.GetFolderPath(special); }
                catch { continue; }
                if (string.IsNullOrEmpty(root)) continue;
                string install = Path.Combine(root, "MOZA Pit House");
                hit = TryCandidate(Path.Combine(install, "bin", fileName))
                   ?? TryCandidate(Path.Combine(install, fileName));
                if (hit != null)
                {
                    MozaLog.Debug($"[AZOM] {fileName} found at {hit}");
                    return hit;
                }
            }

            MozaLog.Debug($"[AZOM] {fileName} not found (PitHouse not installed?)");
            return null;
        }

        /// <summary>
        /// Given a path to <c>MOZA Pit House.exe</c>, look for the file beside it.
        /// The observed layout puts them in the same <c>bin\</c>; the other two
        /// shapes cover a value pointing at the install root instead.
        /// </summary>
        private static string? TryFromPitHouseExe(string? pitHouseExe, string fileName)
        {
            if (string.IsNullOrEmpty(pitHouseExe)) return null;
            string? dir;
            try { dir = Path.GetDirectoryName(NormalizePath(pitHouseExe!)); }
            catch { return null; }
            if (string.IsNullOrEmpty(dir)) return null;

            string? hit = TryCandidate(Path.Combine(dir!, fileName))
                       ?? TryCandidate(Path.Combine(dir!, "bin", fileName));
            if (hit == null)
            {
                try
                {
                    var parent = Path.GetDirectoryName(dir!);
                    if (!string.IsNullOrEmpty(parent))
                        hit = TryCandidate(Path.Combine(parent!, "bin", fileName));
                }
                catch { /* unnormalizable — treat as no candidate */ }
            }
            if (hit != null) MozaLog.Debug($"[AZOM] {fileName} found at {hit}");
            return hit;
        }

        private static string? TryCandidate(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                string full = NormalizePath(path!);
                return File.Exists(full) ? full : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Contents of the CoapStub registry backup — the user's real PitHouse
        /// exe path. An EMPTY file is meaningful: it records "no value existed
        /// before we wrote ours", so it is not a path. Values are stored with
        /// forward slashes, hence the shared normalizer.
        /// </summary>
        private static string? ReadRegistryBackupValue()
        {
            try
            {
                string backup = CoapStubManager.RegistryBackupPath;
                if (!File.Exists(backup)) return null;
                string value = File.ReadAllText(backup, Encoding.UTF8).Trim().Trim('"');
                if (value.Length == 0) return null;
                if (CoapStubManager.IsOwnStubPath(value)) return null;
                return value;
            }
            catch { return null; }
        }

        private static string? ReadRegistryPathValue()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(MozaRegSubKey, writable: false);
                if (key?.GetValue(MozaRegValueName) is not string value) return null;
                value = value.Trim().Trim('"');
                if (value.Length == 0) return null;
                if (CoapStubManager.IsOwnStubPath(value))
                {
                    MozaLog.Debug("[AZOM] Ignoring MOZA registry path: it points at our own CoAP stub.");
                    return null;
                }
                return value;
            }
            catch { return null; }
        }

        /// <summary>
        /// PitHouse writes paths with DOUBLED backslashes and mixed separators,
        /// e.g. <c>C:\\Users\\me\\AppData\\Local/MOZA Pit House/_dashes/dashes</c>.
        /// Collapse the doubles FIRST — doing it after the slash substitution
        /// would turn every forward slash into a backslash and then eat
        /// legitimate separators.
        /// </summary>
        internal static string NormalizePath(string raw)
        {
            string s = raw.Trim().Trim('"');
            s = s.Replace("\\\\", "\\");
            s = s.Replace('/', Path.DirectorySeparatorChar);
            try { return Path.GetFullPath(s); }
            catch { return s; }
        }
    }
}
