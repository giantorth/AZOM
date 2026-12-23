using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Azom.Telemetry.Dashboard;
using Azom.UI.DjsonImport;
using Newtonsoft.Json.Linq;

namespace Azom.UI.DashboardShare
{
    /// <summary>A dashboard picked for export.</summary>
    internal sealed class ShareExportSource
    {
        public string Name { get; set; } = "";
        public byte[] Mzdash { get; set; } = Array.Empty<byte>();
        /// <summary>Folder the mzdash lives in, for its <c>Resource\MD5\</c> images and
        /// preview PNGs; null for a wheel-cache copy.</summary>
        public string? SourceDir { get; set; }
        /// <summary>The file itself, when there is one (its <c>file:</c> mapping key).</summary>
        public string? FilePath { get; set; }
    }

    /// <summary>One channel mapping offered for export.</summary>
    internal sealed class ShareMappingRow
    {
        public string Url { get; set; } = "";
        public string Channel { get; set; } = "";
        public string Value { get; set; } = "";
        /// <summary>True when the value comes from this dashboard's own mapping, false
        /// when from the active channel-defaults profile.</summary>
        public bool FromDashboard { get; set; }
        public MappingRejection? Rejection { get; set; }
        public string RejectionDetail { get; set; } = "";
        public bool CanInclude => Rejection == null;
        public bool Include { get; set; }
    }

    /// <summary>Everything the export dialog shows before the author fills in the details.</summary>
    internal sealed class ShareExportDraft
    {
        public ShareExportSource Source { get; set; } = new ShareExportSource();
        public JObject? Root { get; set; }
        public DashboardDisplayInfo? Display { get; set; }
        public List<ShareImage> Images { get; } = new List<ShareImage>();
        /// <summary>Referenced images found nowhere on disk; export is blocked while any remain.</summary>
        public List<string> MissingImages { get; } = new List<string>();
        public List<ShareMappingRow> Mappings { get; } = new List<ShareMappingRow>();
        public List<byte[]> Previews { get; set; } = new List<byte[]>();
        public bool IsDashboard => Root != null;
    }

    internal sealed class ShareExportResult
    {
        public byte[] Bytes { get; set; } = Array.Empty<byte>();
        public ShareReadResult Check { get; set; } = new ShareReadResult();
    }

    /// <summary>Builds a <c>.azomdash</c> from a library dashboard and this page's mappings.</summary>
    internal static class ShareExporter
    {
        /// <summary>A library entry: the folder copy (re-read, so a fresh edit exports),
        /// else the wheel-download copy. Embedded builtins are not offered.</summary>
        internal static ShareExportSource? FromLibrary(DashboardCache? cache, string name)
        {
            if (cache == null || string.IsNullOrEmpty(name)) return null;
            string? path = cache.TryGetFolderFilePath(name);
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try { return FromFile(path!); }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM] Share: cannot read '{path}': {ex.Message}");
                    return null;
                }
            }
            var bytes = cache.TryGetRawContent(name);
            return bytes == null ? null : new ShareExportSource { Name = name, Mzdash = bytes };
        }

        internal static ShareExportSource FromFile(string path) => new ShareExportSource
        {
            Name = Path.GetFileNameWithoutExtension(path),
            Mzdash = File.ReadAllBytes(path),
            SourceDir = Path.GetDirectoryName(path),
            FilePath = path,
        };

        /// <summary>
        /// Everything about the dashboard except previews (which may need a Studio render,
        /// see <see cref="CollectPreviewsAsync"/>). <paramref name="pageGuid"/> is the page
        /// whose mappings are exported — this page's store, current profile.
        /// </summary>
        internal static ShareExportDraft Prepare(AzomPlugin plugin, ShareExportSource source,
            Guid? pageGuid, bool cm2, IShareCatalog catalog)
        {
            var draft = new ShareExportDraft { Source = source };
            string text = ShareBundleFormat.DecodeText(source.Mzdash);
            try { draft.Root = JObject.Parse(text); }
            catch (Exception) { return draft; }
            draft.Display = DashboardDisplayInfo.FromMzdash(draft.Root);

            foreach (var img in DashboardImageResolver.Resolve(text, source.SourceDir))
            {
                if (img.Path == null) { draft.MissingImages.Add(img.FileName); continue; }
                try { draft.Images.Add(new ShareImage(img.Hex, img.Ext, File.ReadAllBytes(img.Path))); }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM] Share: cannot read image '{img.Path}': {ex.Message}");
                    draft.MissingImages.Add(img.FileName);
                }
            }

            var channels = catalog.ReferencedChannels(text);
            var used = new HashSet<string>(channels, StringComparer.OrdinalIgnoreCase);
            var bucket = DashboardBucket(plugin, source, pageGuid, cm2);
            var names = plugin.DashProfileStore.EnumerateTelemetryChannels()
                .GroupBy(c => c.Url, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);

            var store = plugin.DashProfileStore;
            foreach (var url in channels)
            {
                string? own = bucket != null && bucket.TryGetValue(url, out var v) && !string.IsNullOrWhiteSpace(v)
                    ? v.Trim() : null;
                string value;
                if (store.TryResolveDefaultBinding(url, out var catalogProp, out var catalogScale, includeProfileDefaults: false))
                {
                    if (DashboardProfileStore.IsInternalChannel(catalogProp)) continue;
                    store.TryResolveDefaultBinding(url, out var defaultProp, out var defaultScale);
                    value = own ?? defaultProp.Trim();
                    // Any override runs at scale 1, so it differs from the catalog binding
                    // unless that is the same property at scale 1 too.
                    bool overridden = own != null
                        || !string.Equals(defaultProp, catalogProp, StringComparison.Ordinal)
                        || defaultScale != catalogScale;
                    if (!overridden) continue;
                    if (string.Equals(value, catalogProp, StringComparison.Ordinal) && catalogScale == 1.0) continue;
                }
                // Custom channel (not in Telemetry.json): only this dashboard's own
                // mapping feeds it; channel defaults apply to Telemetry.json channels only.
                else if (own != null) value = own;
                else continue;

                value = catalog.NormalizePropertyNames(value);
                var why = ShareBundleFormat.CheckMapping(url, value, used, out string detail);
                draft.Mappings.Add(new ShareMappingRow
                {
                    Url = url,
                    Channel = names.TryGetValue(url, out var n) && !string.IsNullOrEmpty(n) ? n : url,
                    Value = value,
                    FromDashboard = own != null,
                    Rejection = why,
                    RejectionDetail = detail,
                    Include = why == null,
                });
            }
            return draft;
        }

        /// <summary>
        /// This dashboard's own mappings on the page's current profile, found the way the
        /// telemetry path finds them: the first candidate key with a bucket wins. CM2 keys
        /// only on <c>wheel:&lt;name&gt;</c>.
        /// </summary>
        private static Dictionary<string, string>? DashboardBucket(AzomPlugin plugin, ShareExportSource source,
            Guid? pageGuid, bool cm2)
        {
            var all = plugin.GetActiveChannelMappings(pageGuid);
            if (all == null || all.Count == 0) return null;

            var keys = new List<string>();
            if (!cm2)
            {
                var entry = WheelDashboardKey.Resolve(plugin.TelemetrySender?.WheelState,
                    WheelDashboardKey.Prefix + source.Name, includeDisabled: true);
                if (entry != null && entry.SlotName.Length > 0) keys.Add(WheelDashboardKey.For(entry));
            }
            keys.Add(WheelDashboardKey.Prefix + source.Name);
            if (!cm2)
            {
                if (!string.IsNullOrEmpty(source.FilePath))
                    keys.Add(DashboardProfileStore.GetDashboardKey(source.FilePath, null!));
                keys.Add(Telemetry.Dashboard.DashboardKey.Builtin(source.Name));
            }

            foreach (var key in keys)
            {
                foreach (var kv in all)
                {
                    if (!string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) || kv.Value == null) continue;
                    return new Dictionary<string, string>(kv.Value, StringComparer.OrdinalIgnoreCase);
                }
            }
            return null;
        }

        /// <summary>
        /// Preview PNGs, page order: a Studio render when Studio is installed (always
        /// current), else the <c>1.png…</c> PitHouse and Studio keep beside the source.
        /// Only the leading run that passes the bundle's preview rule is kept.
        /// </summary>
        internal static async Task<List<byte[]>> CollectPreviewsAsync(ShareExportSource source, DashboardDisplayInfo? display)
        {
            var paths = new List<string>();
            if (DashboardPreviewRenderer.IsAvailable)
            {
                try
                {
                    paths.AddRange(await DashboardPreviewRenderer
                        .GetOrRenderAsync(source.Name, source.Mzdash, source.SourceDir).ConfigureAwait(false));
                }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM] Share: preview render failed for '{source.Name}': {ex.Message}");
                }
            }
            if (paths.Count == 0 && !string.IsNullOrEmpty(source.SourceDir))
            {
                for (int i = 1; i <= ShareBundleFormat.MaxPreviews; i++)
                {
                    string p = Path.Combine(source.SourceDir!, i + ".png");
                    if (!File.Exists(p)) break;
                    paths.Add(p);
                }
            }

            var result = new List<byte[]>();
            foreach (var p in paths.Take(ShareBundleFormat.MaxPreviews))
            {
                byte[] data;
                try { data = File.ReadAllBytes(p); }
                catch (Exception) { break; }
                if (display == null || !ShareBundleFormat.IsValidPreview(data, display)) break;
                result.Add(data);
            }
            return result;
        }

        /// <summary>The file, and the same read-back check an importer runs on it.</summary>
        internal static ShareExportResult Build(ShareExportDraft draft, ShareManifest manifest, IShareCatalog catalog)
        {
            var bundle = new ShareBundle
            {
                Manifest = manifest,
                Mzdash = draft.Source.Mzdash,
                Images = draft.Images,
                Previews = draft.Previews,
            };
            var bytes = ShareBundleFormat.Write(bundle);
            return new ShareExportResult { Bytes = bytes, Check = ShareBundleFormat.Read(bytes, catalog) };
        }

        /// <summary>The library name as a valid bundle name, or "" when nothing usable is left.</summary>
        internal static string SuggestName(string name)
        {
            string s = MzdashWriter.SafeName(name);
            if (s.Length > ShareBundleFormat.MaxNameLength) s = s.Substring(0, ShareBundleFormat.MaxNameLength).TrimEnd();
            return ShareBundleFormat.IsValidName(s) ? s : "";
        }
    }
}
