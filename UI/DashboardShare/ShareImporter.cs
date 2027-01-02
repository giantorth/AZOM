using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Azom.Telemetry;
using Azom.Telemetry.Dashboard;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Azom.UI.DashboardShare
{
    /// <summary><c>azom-share.json</c>, written beside every imported dashboard: where it
    /// came from, and the mappings it brought, for the 3-way merge on a later update.</summary>
    internal sealed class ShareSidecar
    {
        internal const string FileName = "azom-share.json";

        public int Format { get; set; } = ShareBundleFormat.FormatVersion;
        public string Id { get; set; } = "";
        public int Version { get; set; }
        /// <summary>The bundle's own name, before any rename on import.</summary>
        public string Name { get; set; } = "";
        public string Author { get; set; } = "";
        public string License { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public DateTime ImportedUtc { get; set; }
        public Dictionary<string, string> Mappings { get; set; }
            = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        internal static ShareSidecar? Read(string dir)
        {
            try
            {
                string path = Path.Combine(dir, FileName);
                if (!File.Exists(path)) return null;
                var s = JsonConvert.DeserializeObject<ShareSidecar>(File.ReadAllText(path));
                if (s == null) return null;
                s.Mappings = new Dictionary<string, string>(s.Mappings ?? new Dictionary<string, string>(),
                    StringComparer.OrdinalIgnoreCase);
                return s;
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Share: unreadable {FileName} in '{dir}': {ex.Message}");
                return null;
            }
        }
    }

    internal enum ShareNameClash
    {
        None,
        /// <summary>An earlier import of this same dashboard: an update, mappings merge.</summary>
        Update,
        /// <summary>Another imported dashboard, or one in PitHouse's or Studio's folder.
        /// Importing shadows it in the library and replaces it on the device at upload.</summary>
        Library,
        /// <summary>On the device but in no library folder; replaced at upload.</summary>
        Device,
        /// <summary>In the custom folder, which outranks imports: the import would never be
        /// what the library resolves. Needs another name.</summary>
        Blocked,
    }

    internal sealed class ShareInstallResult
    {
        public bool Ok { get; set; }
        public string Error { get; set; } = "";
        public string Name { get; set; } = "";
        public string Directory { get; set; } = "";
        /// <summary>Profiles the mappings were written to; 0 with mappings means there was
        /// no page store to write them to.</summary>
        public int ProfilesWritten { get; set; }
    }

    /// <summary>Installs a validated bundle into <see cref="AzomPlugin.SharedDashboardsFolder"/>
    /// and its mappings into the page's profiles.</summary>
    internal static class ShareImporter
    {
        private static string StagingRoot => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AzomPlugin.LocalDataFolder, "ShareStaging");

        /// <summary>
        /// What installing under <paramref name="name"/> would collide with. Library names
        /// match with the cache's own underscore/space folding; device names as the wheel
        /// keys them. <paramref name="sidecar"/> is the earlier import's record, for an
        /// update.
        /// </summary>
        internal static ShareNameClash CheckName(AzomPlugin plugin, TelemetrySender? sender, string name,
            ShareManifest manifest, out ShareSidecar? sidecar)
        {
            sidecar = null;
            string ours = Path.Combine(AzomPlugin.SharedDashboardsFolder, name);
            string? existing = plugin.DashCache?.TryGetFolderFilePath(name);
            string custom = plugin.GetDashboardLibrarySources().Custom;
            if (!string.IsNullOrEmpty(existing) && custom.Length > 0 && IsUnder(existing!, custom))
                return ShareNameClash.Blocked;

            if (Directory.Exists(ours))
            {
                var earlier = ShareSidecar.Read(ours);
                bool same = earlier != null
                    && (manifest.Id.Length > 0
                        ? string.Equals(earlier.Id, manifest.Id, StringComparison.Ordinal)
                        : earlier.Id.Length == 0 && string.Equals(earlier.Name, manifest.Name, StringComparison.OrdinalIgnoreCase));
                if (same)
                {
                    sidecar = earlier;
                    return ShareNameClash.Update;
                }
                return ShareNameClash.Library;
            }
            if (!string.IsNullOrEmpty(existing)) return ShareNameClash.Library;

            var state = sender?.WheelState;
            if (state != null)
            {
                foreach (var variant in new[] { name, name.Replace(' ', '_'), name.Replace('_', ' ') })
                {
                    if (WheelDashboardKey.Resolve(state, WheelDashboardKey.Prefix + variant, includeDisabled: true) != null)
                        return ShareNameClash.Device;
                    if (state.ConfigJsonList.Any(n => string.Equals(n, variant, StringComparison.OrdinalIgnoreCase)))
                        return ShareNameClash.Device;
                }
            }
            return ShareNameClash.None;
        }

        /// <summary>
        /// Write the dashboard folder, then its mappings under <c>wheel:&lt;name&gt;</c> in
        /// every profile of <paramref name="pageGuid"/>'s store, then reload the library.
        /// The folder is built aside and swapped in, so a failure never leaves a half
        /// dashboard where the library scan would pick it up.
        /// </summary>
        internal static ShareInstallResult Install(AzomPlugin plugin, ShareBundle bundle, string sha256,
            string name, Guid? pageGuid, ShareSidecar? previous)
        {
            var result = new ShareInstallResult { Name = name };
            string root = AzomPlugin.SharedDashboardsFolder;
            string target = Path.Combine(root, name);
            string staging = Path.Combine(StagingRoot, Guid.NewGuid().ToString("N"));
            string? old = null;
            try
            {
                // Installs run one at a time (modal dialog), so anything already here is
                // left over from one that died mid-way.
                if (Directory.Exists(StagingRoot))
                    foreach (var leftover in Directory.GetDirectories(StagingRoot)) TryDelete(leftover);
                Directory.CreateDirectory(root);
                Directory.CreateDirectory(staging);

                File.WriteAllBytes(Path.Combine(staging, name + ".mzdash"), MzdashFor(bundle, name));
                for (int i = 0; i < bundle.Previews.Count; i++)
                    File.WriteAllBytes(Path.Combine(staging, (i + 1) + ".png"), bundle.Previews[i]);
                if (bundle.Images.Count > 0)
                {
                    string images = Path.Combine(staging, "Resource", "MD5");
                    Directory.CreateDirectory(images);
                    foreach (var img in bundle.Images)
                        File.WriteAllBytes(Path.Combine(images, img.FileName), img.Data);
                }
                var sidecar = new ShareSidecar
                {
                    Id = bundle.Manifest.Id,
                    Version = bundle.Manifest.Version,
                    Name = bundle.Manifest.Name,
                    Author = bundle.Manifest.Author,
                    License = bundle.Manifest.License,
                    Sha256 = sha256,
                    ImportedUtc = DateTime.UtcNow,
                    Mappings = new Dictionary<string, string>(bundle.Manifest.Mappings, StringComparer.OrdinalIgnoreCase),
                };
                File.WriteAllText(Path.Combine(staging, ShareSidecar.FileName),
                    JsonConvert.SerializeObject(sidecar, Formatting.Indented));

                if (Directory.Exists(target))
                {
                    old = Path.Combine(StagingRoot, "old-" + Guid.NewGuid().ToString("N"));
                    Directory.Move(target, old);
                }
                try { Directory.Move(staging, target); }
                catch
                {
                    if (old != null) Directory.Move(old, target);
                    old = null;
                    throw;
                }
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Share: install of '{name}' failed: {ex}");
                result.Error = ex.Message;
                TryDelete(staging);
                return result;
            }
            if (old != null) TryDelete(old);

            result.Ok = true;
            result.Directory = target;
            MozaLog.Info($"[AZOM] Share: installed '{name}' (v{bundle.Manifest.Version}, " +
                         $"{bundle.Images.Count} images, {bundle.Manifest.Mappings.Count} mappings) to {target}");

            if (pageGuid.HasValue)
            {
                result.ProfilesWritten = plugin.ChannelMapping.ImportDashboardMappings(pageGuid.Value,
                    WheelDashboardKey.Prefix + name, bundle.Manifest.Mappings, previous?.Mappings);
            }
            plugin.ReloadDashboardLibrary();
            return result;
        }

        // The bundle's bytes untouched, unless the import renamed it: then the Window's
        // name follows, so the device's title matches its folder.
        private static byte[] MzdashFor(ShareBundle bundle, string name)
        {
            if (bundle.MzdashRoot == null
                || string.Equals(name, bundle.Manifest.Name, StringComparison.Ordinal))
                return bundle.Mzdash;
            var copy = (JObject)bundle.MzdashRoot.DeepClone();
            copy["name"] = name;
            return new System.Text.UTF8Encoding(false).GetBytes(copy.ToString(Formatting.Indented));
        }

        private static bool IsUnder(string path, string folder)
        {
            try
            {
                string f = Path.GetFullPath(folder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                return Path.GetFullPath(path).StartsWith(f, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static void TryDelete(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (Exception ex) { MozaLog.Debug($"[AZOM] Share: could not remove '{dir}': {ex.Message}"); }
        }
    }
}
