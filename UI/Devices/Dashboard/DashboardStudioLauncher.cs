using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Azom.Telemetry.Dashboard;

namespace Azom.UI
{
    /// <summary>
    /// Discovers and launches MOZA's standalone dashboard editor,
    /// <c>&lt;PitHouseRoot&gt;\bin\MOZA Dashboard Studio.exe</c>.
    ///
    /// <para>The launch forms were captured from PitHouse's own Edit action
    /// (2026-09-05, Studio 1.0.6.14):</para>
    /// <code>
    /// "…\bin\MOZA Dashboard Studio.exe" "C:/…/_dashes/dashes/ETS2-ATS/ETS2-ATS.mzdash"
    /// "…\bin\MOZA Dashboard Studio.exe" "C:/…/_dashes/&lt;wheel-uid&gt;/radarrr/radarrr.mzdash"
    /// </code>
    /// The second is load-bearing: <c>radarrr</c> lives only in the per-wheel
    /// synced folder, NOT under Studio's configured <c>projectRoot</c> — so the
    /// positional path is arbitrary and Studio opens any mzdash anywhere on
    /// disk. Nothing here has to reconcile folders.
    ///
    /// <para>Creating a new dashboard uses <c>--create-by-idealDeviceInfos &lt;json&gt;</c>.
    /// The headless <c>--update-preview-image</c> mode is driven by
    /// <see cref="DashboardPreviewRenderer"/>, not from here.</para>
    ///
    /// <para>This class only ever READS MOZA-owned files (settings.ini, the
    /// registry). It never writes them.</para>
    /// </summary>
    internal static class DashboardStudioLauncher
    {
        public const string StudioExeFileName = "MOZA Dashboard Studio.exe";

        private static string LocalAppData =>
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        /// <summary>PitHouse's Qt settings file. Read-only for our purposes.</summary>
        public static string PitHouseSettingsIniPath =>
            Path.Combine(LocalAppData, "MOZA Pit House", "settings.ini");

        /// <summary>Where a default PitHouse install keeps Studio's projects.</summary>
        public static string DefaultProjectRoot =>
            Path.Combine(LocalAppData, "MOZA Pit House", "_dashes", "dashes");

        /// <summary>
        /// Where a default PitHouse install keeps the SHARED widget-image pool.
        /// Images sit at <c>&lt;imageRoot&gt;\MD5\&lt;32hex&gt;.png</c> and are
        /// shared by every dashboard — Studio does not copy them into the
        /// project folder.
        /// </summary>
        public static string DefaultImageRoot =>
            Path.Combine(LocalAppData, "MOZA Pit House", "_dashes", "images");

        // ── Discovery ───────────────────────────────────────────────────

        /// <summary>
        /// Locate <c>MOZA Dashboard Studio.exe</c>, or null when PitHouse isn't
        /// installed. Never returns the plugin's own CoAP stub — see
        /// <see cref="PitHouseInstall"/>.
        /// </summary>
        public static string? FindStudioExe(bool force = false) =>
            PitHouseInstall.FindBinFile(StudioExeFileName, force);

        // ── Studio's project root (hint only) ───────────────────────────

        /// <summary>
        /// Where Studio saves a NEWLY created dashboard. Used only to tell the
        /// user where to find it — nothing in this feature depends on it, so a
        /// wrong answer degrades to a slightly-off hint, never broken behaviour.
        /// Reads <c>[DashboardStudio] projectRoot</c> from PitHouse's
        /// settings.ini; never writes it.
        /// </summary>
        public static string? ResolveProjectRoot() =>
            ResolveIniDirectory("projectRoot", DefaultProjectRoot);

        /// <summary>
        /// The SHARED widget-image pool, i.e. the directory holding
        /// <c>MD5\&lt;32hex&gt;.png</c>. Studio references images out of this
        /// pool rather than copying them into each project folder, so an upload
        /// that only looks beside the .mzdash finds nothing and the widget
        /// renders blank on the wheel.
        /// </summary>
        public static string? ResolveImageRoot() =>
            ResolveIniDirectory("imageRoot", DefaultImageRoot);

        /// <summary>
        /// PitHouse's synced copy for one wheel, <c>_dashes\&lt;24-hex display MCU UID&gt;</c>,
        /// or null when the UID is unknown or PitHouse never synced that wheel.
        /// </summary>
        public static string? ResolveWheelSyncFolder(string uidHex)
        {
            if (string.IsNullOrEmpty(uidHex)) return null;
            try
            {
                string root = Path.Combine(LocalAppData, "MOZA Pit House", "_dashes");
                if (!Directory.Exists(root)) return null;
                // Case-insensitive: the name is hex and Proton's FS is case-sensitive.
                foreach (var dir in Directory.EnumerateDirectories(root))
                    if (string.Equals(Path.GetFileName(dir), uidHex, StringComparison.OrdinalIgnoreCase))
                        return dir;
            }
            catch { }
            return null;
        }

        private static string? ResolveIniDirectory(string key, string fallback)
        {
            string? fromIni = ReadIniValue(PitHouseSettingsIniPath, "DashboardStudio", key);
            if (!string.IsNullOrEmpty(fromIni))
            {
                try
                {
                    string full = PitHouseInstall.NormalizePath(fromIni!);
                    if (Directory.Exists(full)) return full;
                }
                catch { /* fall through to the default */ }
            }
            try { if (Directory.Exists(fallback)) return fallback; }
            catch { /* fall through */ }
            return null;
        }

        /// <summary>
        /// Minimal INI reader. Deliberately splits on the FIRST '=' only — a
        /// Windows path can contain '=' in a folder name, so Split would
        /// truncate it.
        /// </summary>
        private static string? ReadIniValue(string iniPath, string section, string key)
        {
            try
            {
                if (!File.Exists(iniPath)) return null;
                bool inSection = false;
                foreach (var raw in File.ReadAllLines(iniPath))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                    if (line[0] == '[' && line[line.Length - 1] == ']')
                    {
                        inSection = string.Equals(
                            line.Substring(1, line.Length - 2).Trim(), section,
                            StringComparison.OrdinalIgnoreCase);
                        continue;
                    }
                    if (!inSection) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    if (!string.Equals(line.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase))
                        continue;
                    return line.Substring(eq + 1).Trim();
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch { }
            return null;
        }

        // ── idealDeviceInfos ────────────────────────────────────────────

        // Shape of one --create-by-idealDeviceInfos element. Mapped to a local
        // DTO rather than attributing WheelDashboardDeviceInfo, which is
        // parse-side wire model and shouldn't carry serializer concerns.
        private sealed class IdealDeviceInfoDto
        {
            [JsonProperty("hardwareVersion")] public string HardwareVersion { get; set; } = "";
            [JsonProperty("productType")] public string ProductType { get; set; } = "";
            [JsonProperty("networkId")] public int NetworkId { get; set; }
            [JsonProperty("deviceId")] public int DeviceId { get; set; }
        }

        /// <summary>
        /// Serialize the connected display's descriptor for
        /// <c>--create-by-idealDeviceInfos</c>. Key order matches the literal
        /// embedded in the exe:
        /// <c>[{"hardwareVersion":"RS21-W08-HW SM-DU-V14","productType":"Display","networkId":1,"deviceId":8}]</c>
        /// </summary>
        public static string BuildIdealDeviceInfosJson(IReadOnlyList<WheelDashboardDeviceInfo> infos)
        {
            var list = new List<IdealDeviceInfoDto>(infos?.Count ?? 0);
            if (infos != null)
            {
                foreach (var i in infos)
                    list.Add(new IdealDeviceInfoDto
                    {
                        HardwareVersion = i.HardwareVersion ?? "",
                        ProductType = i.ProductType ?? "",
                        NetworkId = i.NetworkId,
                        DeviceId = i.DeviceId,
                    });
            }
            return JsonConvert.SerializeObject(list, Formatting.None);
        }

        // ── Launch ──────────────────────────────────────────────────────

        public enum LaunchOutcome { Started, NotFound, Failed }

        public readonly struct LaunchResult
        {
            public LaunchOutcome Outcome { get; }
            public string? Error { get; }

            public LaunchResult(LaunchOutcome outcome, string? error)
            {
                Outcome = outcome;
                Error = error;
            }
        }

        /// <summary>
        /// Open one dashboard for editing. <paramref name="mzdashPath"/> may be
        /// anywhere on disk — Studio does not require it to sit under its
        /// configured projectRoot (verified against PitHouse's own Edit action).
        /// </summary>
        public static LaunchResult LaunchEdit(string mzdashPath)
        {
            string arg;
            try { arg = ToForwardSlashes(Path.GetFullPath(mzdashPath)); }
            catch { arg = ToForwardSlashes(mzdashPath); }
            return Start(QuoteArg(arg), $"edit {arg}");
        }

        /// <summary>
        /// Start Studio's new-dashboard flow. Pass null to open it unseeded —
        /// never substitute the exe's built-in <c>RS21-W08-HW SM-DU-V14</c>
        /// literal, which describes one specific wheel's display and would give
        /// a different wheel the wrong canvas geometry with no way to fix it
        /// afterwards.
        /// </summary>
        public static LaunchResult LaunchCreate(string? idealDeviceInfosJson)
        {
            if (string.IsNullOrEmpty(idealDeviceInfosJson))
                return Start("", "create (unseeded)");
            return Start("--create-by-idealDeviceInfos " + QuoteArg(idealDeviceInfosJson!), "create");
        }

        /// <summary>
        /// Spawn Studio detached. No Process handle is retained, no JobObject,
        /// no Kill on teardown: Studio is the user's editor and must outlive a
        /// plugin reload.
        ///
        /// <para>Deliberately no "already running" short-circuit. Studio holds a
        /// single-instance lock AND a shared-memory command channel — that pair
        /// is how PitHouse hands a second dashboard to a live editor — so we
        /// launch unconditionally, exactly as PitHouse does, and let Studio
        /// route it.</para>
        /// </summary>
        private static LaunchResult Start(string arguments, string what)
        {
            string? exe = FindStudioExe();
            if (exe == null) return new LaunchResult(LaunchOutcome.NotFound, null);
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = arguments,
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                };
                Process.Start(psi)?.Dispose();
                MozaLog.Info($"[AZOM] Dashboard Studio launched: {what}");
                return new LaunchResult(LaunchOutcome.Started, null);
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Dashboard Studio launch failed ({what}): " +
                             $"{ex.GetType().Name}: {ex.Message}");
                return new LaunchResult(LaunchOutcome.Failed, ex.Message);
            }
        }

        private static string ToForwardSlashes(string path) => path.Replace('\\', '/');

        /// <summary>
        /// Quote one argument per the CommandLineToArgvW rules Qt's
        /// QCoreApplication::arguments() ultimately parses. net48 has no
        /// ProcessStartInfo.ArgumentList, so this is hand-rolled — and it is
        /// load-bearing for the create-JSON, which carries a quote on every key.
        /// </summary>
        internal static string QuoteArg(string arg)
        {
            var sb = new StringBuilder(arg.Length + 8);
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"')
                {
                    // Double the pending run, then escape the quote itself.
                    sb.Append('\\', backslashes * 2 + 1).Append('"');
                    backslashes = 0;
                    continue;
                }
                sb.Append('\\', backslashes);
                backslashes = 0;
                sb.Append(c);
            }
            // A trailing run precedes the closing quote, so it must be doubled.
            sb.Append('\\', backslashes * 2).Append('"');
            return sb.ToString();
        }
    }
}
