using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Azom.UI.DjsonImport;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Azom.UI.DashboardShare
{
    internal sealed class ShareReadResult
    {
        public ShareBundle? Bundle { get; set; }
        public List<ShareProblem> Problems { get; } = new List<ShareProblem>();
        /// <summary>Lower-case SHA-256 of the file.</summary>
        public string Sha256 { get; set; } = "";
        public bool Ok => Bundle != null && !Problems.Any(p => p.IsError);
    }

    /// <summary>
    /// The <c>.azomdash</c> format: reader, writer and the validation both run. The catalog's
    /// validator enforces the same rules; docs/dashboard-sharing.md is the spec.
    /// </summary>
    internal static class ShareBundleFormat
    {
        internal const string Extension = ".azomdash";
        internal const int FormatVersion = 1;

        internal const string ManifestPath = "manifest.json";
        internal const string MzdashPath = "dashboard/dashboard.mzdash";
        private const string ImageDir = "dashboard/Resource/MD5/";

        internal const int MaxBundleBytes = 10 * 1024 * 1024;
        internal const long MaxExpandedBytes = 40L * 1024 * 1024;
        internal const int MaxEntries = 512;
        internal const int MaxManifestBytes = 256 * 1024;
        internal const int MaxMzdashBytes = 8 * 1024 * 1024;
        internal const int MaxImageBytes = 4 * 1024 * 1024;
        internal const int MaxPreviewBytes = 1024 * 1024;
        internal const int MaxPreviews = 16;
        internal const int MaxNameLength = 64;
        internal const int MaxAuthorLength = 64;
        internal const int MaxDescriptionLength = 2000;
        internal const int MaxTags = 8;
        internal const int MaxTagLength = 32;
        /// <summary>The largest dashboard a wheel has been shown to run; one ten times the
        /// size locked a wheel's firmware. Shared content has to be safe on hardware the
        /// author never tried.</summary>
        internal const int MaxNodes = DjsonConverter.DefaultMaxNodes;

        /// <summary>What every export is shared under; the export dialog's rights checkbox
        /// says so in plain words, and the catalog accepts nothing else.</summary>
        internal const string ExportLicense = "CC-BY-4.0";
        /// <summary>Licenses an imported bundle may carry.</summary>
        internal static readonly IReadOnlyList<string> Licenses = new[]
        {
            "CC-BY-4.0", "CC-BY-SA-4.0", "CC-BY-NC-4.0", "CC-BY-NC-SA-4.0", "CC0-1.0",
        };

        private static readonly Regex s_preview = new Regex(@"^dashboard/([1-9][0-9]?)\.png$",
            RegexOptions.CultureInvariant);
        private static readonly Regex s_image = new Regex(@"^dashboard/Resource/MD5/([0-9a-f]{32})\.(png|jpg|jpeg|bmp|gif)$",
            RegexOptions.CultureInvariant);
        private static readonly Regex s_id = new Regex(@"^[A-Za-z0-9-]{1,40}$", RegexOptions.CultureInvariant);
        private static readonly HashSet<string> s_dirs = new HashSet<string>(StringComparer.Ordinal)
        {
            "dashboard/", "dashboard/Resource/", ImageDir,
        };
        // Windows refuses these as file or folder names, with or without an extension.
        private static readonly HashSet<string> s_reservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

        private static readonly UTF8Encoding s_utf8NoBom = new UTF8Encoding(false);
        // Earliest DOS time: identical content gives an identical file.
        private static readonly DateTimeOffset s_entryTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // ── Write ────────────────────────────────────────────────────────

        internal static byte[] Write(ShareBundle bundle)
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                Add(zip, ManifestPath, s_utf8NoBom.GetBytes(bundle.Manifest.ToJson()));
                Add(zip, MzdashPath, bundle.Mzdash);
                for (int i = 0; i < bundle.Previews.Count; i++)
                    Add(zip, $"dashboard/{i + 1}.png", bundle.Previews[i]);
                foreach (var img in bundle.Images.OrderBy(x => x.Hex, StringComparer.Ordinal))
                    Add(zip, ImageDir + img.FileName, img.Data);
            }
            return ms.ToArray();
        }

        private static void Add(ZipArchive zip, string path, byte[] data)
        {
            var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
            entry.LastWriteTime = s_entryTime;
            using var s = entry.Open();
            s.Write(data, 0, data.Length);
        }

        // ── Read ─────────────────────────────────────────────────────────

        internal static ShareReadResult Read(byte[] file, IShareCatalog catalog)
        {
            var result = new ShareReadResult();
            var problems = result.Problems;
            using (var sha = SHA256.Create())
                result.Sha256 = Hex(sha.ComputeHash(file));

            if (file.Length > MaxBundleBytes)
            {
                problems.Add(new ShareProblem(ShareProblemCode.TooLarge));
                return result;
            }
            if (file.Length < 4 || file[0] != 0x50 || file[1] != 0x4B || file[2] != 0x03 || file[3] != 0x04)
            {
                problems.Add(new ShareProblem(ShareProblemCode.NotBundle));
                return result;
            }

            byte[]? manifestBytes = null, mzdash = null;
            var previews = new Dictionary<int, byte[]>();
            var images = new List<ShareImage>();
            try
            {
                using var zip = new ZipArchive(new MemoryStream(file, writable: false), ZipArchiveMode.Read);
                if (zip.Entries.Count > MaxEntries)
                {
                    problems.Add(new ShareProblem(ShareProblemCode.NotBundle));
                    return result;
                }

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long expanded = 0;
                foreach (var entry in zip.Entries)
                {
                    string path = entry.FullName;
                    if (path.EndsWith("/", StringComparison.Ordinal) && entry.Length == 0 && s_dirs.Contains(path))
                        continue;
                    if (!seen.Add(path))
                    {
                        problems.Add(new ShareProblem(ShareProblemCode.BadEntry, path));
                        return result;
                    }

                    int cap;
                    Match m;
                    if (path == ManifestPath) cap = MaxManifestBytes;
                    else if (path == MzdashPath) cap = MaxMzdashBytes;
                    else if ((m = s_preview.Match(path)).Success && int.Parse(m.Groups[1].Value) <= MaxPreviews) cap = MaxPreviewBytes;
                    else if (s_image.IsMatch(path)) cap = MaxImageBytes;
                    else
                    {
                        problems.Add(new ShareProblem(ShareProblemCode.BadEntry, path));
                        return result;
                    }

                    // Bounded by what actually inflates, not by what the header claims.
                    int limit = (int)Math.Min(cap, MaxExpandedBytes - expanded);
                    byte[]? data = entry.Length > limit ? null : ReadCapped(entry, limit);
                    if (data == null)
                    {
                        problems.Add(new ShareProblem(ShareProblemCode.TooLarge));
                        return result;
                    }
                    expanded += data.Length;

                    if (path == ManifestPath) manifestBytes = data;
                    else if (path == MzdashPath) mzdash = data;
                    else if ((m = s_preview.Match(path)).Success) previews[int.Parse(m.Groups[1].Value)] = data;
                    else
                    {
                        m = s_image.Match(path);
                        images.Add(new ShareImage(m.Groups[1].Value, m.Groups[2].Value, data));
                    }
                }
            }
            // Damaged archive, an unsupported compression method, or an entry name the
            // framework refuses — all just "not a bundle".
            catch (Exception ex) when (ex is InvalidDataException || ex is NotSupportedException
                                       || ex is IOException || ex is ArgumentException)
            {
                problems.Add(new ShareProblem(ShareProblemCode.NotBundle));
                return result;
            }

            if (manifestBytes == null || mzdash == null)
            {
                problems.Add(new ShareProblem(ShareProblemCode.NotBundle));
                return result;
            }

            var manifest = ShareManifest.FromJson(DecodeText(manifestBytes), problems);
            if (manifest == null) return result;
            var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in manifest.Mappings)
                normalized[kv.Key] = catalog.NormalizePropertyNames(kv.Value);
            manifest.Mappings = normalized;

            // Previews must run 1..n with no gap; a gap is reported against the first
            // missing index.
            var ordered = new List<byte[]>();
            for (int i = 1; i <= previews.Count; i++)
            {
                if (!previews.TryGetValue(i, out var p))
                {
                    problems.Add(new ShareProblem(ShareProblemCode.PreviewBad, i.ToString()));
                    return result;
                }
                ordered.Add(p);
            }

            var bundle = new ShareBundle
            {
                Manifest = manifest,
                Mzdash = mzdash,
                Images = images,
                Previews = ordered,
            };
            problems.AddRange(Validate(bundle, catalog));
            result.Bundle = bundle;
            return result;
        }

        /// <summary>The entry's bytes, or null when it inflates past <paramref name="cap"/>
        /// whatever its header claims.</summary>
        private static byte[]? ReadCapped(ZipArchiveEntry entry, int cap)
        {
            using var s = entry.Open();
            using var ms = new MemoryStream();
            var buf = new byte[81920];
            int n;
            while ((n = s.Read(buf, 0, buf.Length)) > 0)
            {
                if (ms.Length + n > cap) return null;
                ms.Write(buf, 0, n);
            }
            return ms.ToArray();
        }

        // ── Validate ─────────────────────────────────────────────────────

        /// <summary>
        /// Every content rule. Fills the bundle's derived fields (root, display, channels,
        /// node count) as a side effect, so a caller that gets no errors back can use them.
        /// </summary>
        internal static List<ShareProblem> Validate(ShareBundle bundle, IShareCatalog catalog)
        {
            var problems = new List<ShareProblem>();
            ValidateManifest(bundle.Manifest, problems);

            if (bundle.Mzdash.Length == 0 || bundle.Mzdash.Length > MaxMzdashBytes)
            {
                problems.Add(new ShareProblem(ShareProblemCode.BadMzdash));
                return problems;
            }
            string text = DecodeText(bundle.Mzdash);
            JObject root;
            try
            {
                using var reader = new JsonTextReader(new StringReader(text)) { MaxDepth = 256 };
                root = JObject.Load(reader);
            }
            catch (Exception ex) when (ex is JsonException || ex is InvalidCastException)
            {
                problems.Add(new ShareProblem(ShareProblemCode.BadMzdash));
                return problems;
            }

            int nodes = CountNodes(root, out bool idsOk);
            var display = DashboardDisplayInfo.FromMzdash(root);
            if (!string.Equals(root["type"]?.Type == JTokenType.String ? (string?)root["type"] : null,
                    "Window.qml", StringComparison.Ordinal)
                || IntegerOf(root["id"]) != 0
                || !idsOk || !display.HasCanvas)
            {
                problems.Add(new ShareProblem(ShareProblemCode.BadMzdash));
                return problems;
            }
            if (nodes > MaxNodes)
                problems.Add(new ShareProblem(ShareProblemCode.TooManyNodes, nodes.ToString(), MaxNodes.ToString()));

            bundle.MzdashText = text;
            bundle.MzdashRoot = root;
            bundle.Display = display;
            bundle.NodeCount = nodes;

            ValidateImages(bundle, catalog.ReferencedImages(text), problems);
            ValidatePreviews(bundle, display, problems);

            var channels = catalog.ReferencedChannels(text).ToList();
            bundle.Channels = channels;
            // A custom channel the bundle maps is fed through that mapping.
            var unknown = channels.Where(u => !catalog.IsKnownChannel(u) && !bundle.Manifest.Mappings.ContainsKey(u)).ToList();
            if (unknown.Count > 0)
                problems.Add(new ShareProblem(ShareProblemCode.UnknownChannels, string.Join(", ", unknown)));

            var used = new HashSet<string>(channels, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in bundle.Manifest.Mappings.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                var why = CheckMapping(kv.Key, kv.Value, used, out string detail);
                if (why != null) problems.Add(ShareProblem.Mapping(kv.Key, why.Value, detail));
            }
            return problems;
        }

        /// <summary>Why one mapping can't be shared, or null when it can. Any channel the
        /// dashboard references may be mapped, Telemetry.json or custom.</summary>
        internal static MappingRejection? CheckMapping(string url, string value, ISet<string> usedChannels,
            out string detail)
        {
            detail = "";
            if (!usedChannels.Contains(url)) return MappingRejection.NotUsed;
            var check = ShareFormulaPolicy.Check(value);
            detail = check.Detail;
            switch (check.Verdict)
            {
                case FormulaVerdict.Allowed: return null;
                case FormulaVerdict.Empty: return MappingRejection.Empty;
                case FormulaVerdict.TooLong: return MappingRejection.TooLong;
                case FormulaVerdict.Javascript: return MappingRejection.Javascript;
                case FormulaVerdict.Character: return MappingRejection.Character;
                default: return MappingRejection.Function;
            }
        }

        /// <summary>A name a dashboard may be installed under: what the plugin's own
        /// converter would write, a folder Windows accepts, and short.</summary>
        internal static bool IsValidName(string? name)
            => !string.IsNullOrEmpty(name)
               && name!.Length <= MaxNameLength
               && MzdashWriter.SafeName(name) == name
               && !s_reservedNames.Contains(name.Trim());

        /// <summary>A tag as the catalog stores it: lower-case letters and digits joined by
        /// '-', or "" when nothing usable is left.</summary>
        internal static string NormalizeTag(string tag)
        {
            var sb = new StringBuilder();
            foreach (char c in (tag ?? "").Trim().ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c)) sb.Append(c);
                else if ((c == '-' || char.IsWhiteSpace(c)) && sb.Length > 0 && sb[sb.Length - 1] != '-') sb.Append('-');
            }
            string s = sb.ToString().Trim('-');
            return s.Length > MaxTagLength ? s.Substring(0, MaxTagLength).TrimEnd('-') : s;
        }

        private static void ValidateManifest(ShareManifest m, List<ShareProblem> problems)
        {
            if (m.Format < 1 || m.Version < 1 || (m.Id.Length > 0 && !s_id.IsMatch(m.Id)))
                problems.Add(new ShareProblem(ShareProblemCode.BadManifest));
            if (!IsValidName(m.Name))
                problems.Add(new ShareProblem(ShareProblemCode.BadName));
            if (m.Author.Length > MaxAuthorLength || HasControl(m.Author, allowNewline: false))
                problems.Add(new ShareProblem(ShareProblemCode.BadField, "author"));
            if (m.Description.Length > MaxDescriptionLength || HasControl(m.Description, allowNewline: true))
                problems.Add(new ShareProblem(ShareProblemCode.BadField, "description"));
            if (m.Tags.Count > MaxTags
                || m.Tags.Any(t => t.Length == 0 || NormalizeTag(t) != t)
                || m.Tags.Distinct(StringComparer.Ordinal).Count() != m.Tags.Count)
                problems.Add(new ShareProblem(ShareProblemCode.BadField, "tags"));
            if (!Licenses.Contains(m.License, StringComparer.Ordinal))
                problems.Add(new ShareProblem(ShareProblemCode.BadLicense, m.License));
        }

        private static void ValidateImages(ShareBundle bundle, IReadOnlyList<(string Hex, string Ext)> referenced,
            List<ShareProblem> problems)
        {
            var wanted = new HashSet<string>(referenced.Select(r => r.Hex + "." + r.Ext), StringComparer.Ordinal);
            var have = new HashSet<string>(StringComparer.Ordinal);
            foreach (var img in bundle.Images)
            {
                have.Add(img.FileName);
                if (!wanted.Contains(img.FileName))
                    problems.Add(new ShareProblem(ShareProblemCode.ImageExtra, img.FileName));
                // Content, not extension: the display decodes by content, and conversions
                // made before the converter sniffed types carry JPEGs named .png.
                else if (!string.Equals(Md5Hex(img.Data), img.Hex, StringComparison.Ordinal)
                         || !IsSupportedImage(img.Data))
                    problems.Add(new ShareProblem(ShareProblemCode.ImageBad, img.FileName));
            }
            foreach (var w in wanted)
                if (!have.Contains(w))
                    problems.Add(new ShareProblem(ShareProblemCode.ImageMissing, w));
        }

        private static void ValidatePreviews(ShareBundle bundle, DashboardDisplayInfo display, List<ShareProblem> problems)
        {
            for (int i = 0; i < bundle.Previews.Count; i++)
                if (!IsValidPreview(bundle.Previews[i], display))
                    problems.Add(new ShareProblem(ShareProblemCode.PreviewBad, (i + 1).ToString()));
        }

        /// <summary>A PNG within the size cap and at most twice the canvas each way.</summary>
        internal static bool IsValidPreview(byte[] png, DashboardDisplayInfo display)
            => png.Length <= MaxPreviewBytes && TryPngSize(png, out int w, out int h)
               && w > 0 && h > 0 && w <= display.Width * 2 && h <= display.Height * 2;

        /// <summary>Every node in the element tree; <paramref name="idsOk"/> says whether
        /// the ids keep the schema's rules (integer, 0-9999, unique). Iterative — the tree's
        /// depth is the file author's choice.</summary>
        internal static int CountNodes(JObject root, out bool idsOk)
        {
            idsOk = true;
            var ids = new HashSet<int>();
            var stack = new Stack<JObject>();
            stack.Push(root);
            int count = 0;
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                count++;
                long? v = IntegerOf(node["id"]);
                if (v == null || v < 0 || v > MzdashWriter.MaxElementId || !ids.Add((int)v.Value)) idsOk = false;
                if (node["children"] is JArray children)
                    foreach (var c in children)
                    {
                        if (c is JObject child) stack.Push(child);
                        else idsOk = false;
                    }
            }
            return count;
        }

        // An integer that fits a long; null for anything else (a BigInteger included).
        private static long? IntegerOf(JToken? t)
            => t is JValue v && v.Type == JTokenType.Integer && v.Value is long l ? l : (long?)null;

        private static bool HasControl(string s, bool allowNewline)
        {
            foreach (char c in s)
            {
                if (allowNewline && (c == '\n' || c == '\r')) continue;
                if (char.IsControl(c)) return true;
            }
            return false;
        }

        internal static bool IsSupportedImage(byte[] d)
            => MagicMatches(d, "png") || MagicMatches(d, "jpg") || MagicMatches(d, "bmp") || MagicMatches(d, "gif");

        internal static bool MagicMatches(byte[] d, string ext)
        {
            switch (ext)
            {
                case "png": return d.Length > 8 && d[0] == 0x89 && d[1] == 0x50 && d[2] == 0x4E && d[3] == 0x47;
                case "jpg":
                case "jpeg": return d.Length > 3 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF;
                case "bmp": return d.Length > 2 && d[0] == 0x42 && d[1] == 0x4D;
                case "gif": return d.Length > 4 && d[0] == 0x47 && d[1] == 0x49 && d[2] == 0x46 && d[3] == 0x38;
                default: return false;
            }
        }

        // IHDR is always the first chunk: width and height are big-endian at 16 and 20.
        internal static bool TryPngSize(byte[] d, out int width, out int height)
        {
            width = height = 0;
            if (d.Length < 24 || !MagicMatches(d, "png")) return false;
            if (d[12] != (byte)'I' || d[13] != (byte)'H' || d[14] != (byte)'D' || d[15] != (byte)'R') return false;
            width = (d[16] << 24) | (d[17] << 16) | (d[18] << 8) | d[19];
            height = (d[20] << 24) | (d[21] << 16) | (d[22] << 8) | d[23];
            return true;
        }

        internal static string Md5Hex(byte[] data)
        {
            using var md5 = MD5.Create();
            return Hex(md5.ComputeHash(data));
        }

        internal static string Hex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        /// <summary>UTF-8, BOM honoured — the same decode the library scan uses.</summary>
        internal static string DecodeText(byte[] bytes)
        {
            using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
    }
}
