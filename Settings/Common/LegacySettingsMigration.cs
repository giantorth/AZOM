using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Azom.Integration;
using Azom.UI;
using Azom.UI.UpdateCheck;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;

namespace Azom.Settings
{
    /// <summary>
    /// First start of 2.0 after AZOM 1.x: imports the 1.x settings file
    /// (PluginsData\Common\MozaPlugin.MozaPluginSettings.json). That file is
    /// only ever read, never written: it is the rollback point for 1.x.
    /// See docs/azom-2.0-migration.md.
    /// </summary>
    internal static class LegacySettingsMigration
    {
        private const string LegacyFileName = "MozaPlugin.MozaPluginSettings.json";
        // ReadCommonSettings' fallback depth (FromJsonFileWithVersionning maxVersions).
        private const int Backups = 5;

        private static readonly Regex s_legacyNames =
            new Regex(Regex.Escape(SimHubRegistrar.LegacyPrefix), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary><paramref name="text"/> with every 1.x property-name prefix
        /// (<c>MozaPlugin.AZOM.</c>) rewritten to the 2.0 one.</summary>
        internal static string RewriteLegacyNames(string text)
            => s_legacyNames.Replace(text, SimHubRegistrar.FullName(""));

        /// <summary>
        /// The 1.x settings, converted, when 2.0 has no settings file or backup of
        /// its own yet; null otherwise. Only called while 2.0 is the active plugin,
        /// so no 1.x instance will save over the legacy file this session.
        /// </summary>
        internal static AzomPluginSettings? TryMigrate(PluginManager pm)
        {
            // The file name ReadCommonSettings uses: <plugin type>.<key>.json.
            string settingsPath = pm.GetCommonStoragePath($"{nameof(AzomPlugin)}.{AzomPlugin.SettingsKey}.json");
            if (Versions(settingsPath).Any(File.Exists)) return null;

            foreach (var path in Versions(pm.GetCommonStoragePath(LegacyFileName)))
            {
                if (!File.Exists(path)) continue;
                try
                {
                    // Our own settings hold 1.x property names in channel mappings and
                    // formulas (pedal haptics, LEDs, mBooster, $prop('MozaPlugin.AZOM.' + n)).
                    string text = RewriteLegacyNames(File.ReadAllText(path));
                    AzomPluginSettings? s;
                    // The deserializer SimHub's ReadCommonSettings uses.
                    using (var reader = new JsonTextReader(new StringReader(text)))
                        s = (AzomPluginSettings?)new JsonSerializer().Deserialize(reader, typeof(AzomPluginSettings));
                    if (s == null) continue;

                    ClearUpdateCache(s);
                    s.MigratedFromVersion = LegacyVersion();
                    MozaLog.Info($"[AZOM] Imported AZOM {s.MigratedFromVersion} settings from {Path.GetFileName(path)}");
                    return s;
                }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM] Could not import {Path.GetFileName(path)}: {ex.GetType().Name}: {ex.Message}");
                }
            }
            return null;
        }

        /// <summary>
        /// The 1.x settings as JSON, read-only, from the main file or its newest
        /// readable backup; null when there are none.
        /// </summary>
        internal static JObject? ReadLegacyRaw(PluginManager pm)
        {
            foreach (var path in Versions(pm.GetCommonStoragePath(LegacyFileName)))
            {
                try
                {
                    if (File.Exists(path) && JToken.Parse(File.ReadAllText(path)) is JObject o) return o;
                }
                catch { }
            }
            return null;
        }

        // The file, then _Backups\<name>_b1..b5<ext>: the order SimHub reads them in.
        private static IEnumerable<string> Versions(string path)
        {
            yield return path;
            string dir = Path.GetDirectoryName(path) ?? "";
            string name = Path.GetFileNameWithoutExtension(path);
            string ext = Path.GetExtension(path);
            for (int i = 1; i <= Backups; i++)
                yield return Path.Combine(dir, "_Backups", $"{name}_b{i}{ext}");
        }

        // Everything cached from 1.x release checks describes 1.x builds. A PR
        // channel is kept only when it is the PR this build came from (a 2.0 beta
        // installed from 1.x); any other was tracking a 1.x PR.
        private static void ClearUpdateCache(AzomPluginSettings s)
        {
            s.LastSeenLatestVersion = "";
            s.LastSeenReleaseUrl = "";
            s.LastSeenAssetUrl = "";
            s.LastSeenAssetSha256 = "";
            s.LastSkippedVersion = "";
            s.StableDowngradeFromVersion = "";
            s.LastUpdateCheckUtc = DateTime.MinValue;
            if (UpdateCheckService.TryParsePrChannelId(s.UpdateChannelId, out int pr)
                && pr != UpdateCheckService.PrNumberOfVersion(DiagnosticsTextBuilder.GetPluginVersion()))
            {
                s.UpdateChannelId = UpdateCheckService.StableChannelId;
                s.UpdateChannelLabel = "";
            }
        }

        // The 1.x build being replaced: still loaded in a mixed session, otherwise
        // the retired MozaPlugin.dll.old (deleted later in this Init) or a
        // MozaPlugin.dll that couldn't be retired.
        private static string LegacyVersion()
        {
            try
            {
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (a.FullName?.StartsWith("MozaPlugin,", StringComparison.OrdinalIgnoreCase) != true) continue;
                    var v = a.GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false)
                        .OfType<AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
                    if (!string.IsNullOrWhiteSpace(v)) return v!.Trim();
                }
            }
            catch { }

            string? dll = LegacyPlugin.DllPath;
            if (dll != null)
            {
                foreach (var path in new[] { dll + UpdateInstallService.OldSuffix, dll })
                {
                    try
                    {
                        if (!File.Exists(path)) continue;
                        string? v = FileVersionInfo.GetVersionInfo(path).ProductVersion;
                        if (!string.IsNullOrWhiteSpace(v)) return v!.Trim();
                    }
                    catch { }
                }
            }
            return "unknown";
        }
    }
}
