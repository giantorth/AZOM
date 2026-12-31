using System;
using Azom.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Azom.UI.DjsonImport
{
    /// <summary>The images a converted dashboard references.</summary>
    public sealed class ImageSet : IDisposable
    {
        /// <summary>SimHub image name (no extension) → the mzdash-relative
        /// <c>MD5/&lt;md5&gt;.&lt;ext&gt;</c> path, for every name resolved so far.</summary>
        public Dictionary<string, string> ByName { get; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The paths referenced since the last <see cref="ResetReferences"/>, for
        /// the document's <c>imageResources</c> array.</summary>
        public List<string> Resources { get; } = new List<string>();
        private readonly HashSet<string> _referenced = new HashSet<string>(StringComparer.Ordinal);

        internal string OutputDir { get; set; } = "";
        internal string? StudioImageRoot { get; set; }
        internal string? SimHubRoot { get; set; }
        internal ConversionReport? Report { get; set; }

        /// <summary>Every image the archives and loose files offer, by name, in
        /// first-wins order. Nothing is decompressed until a name is resolved.</summary>
        internal Dictionary<string, List<ImageCandidate>> Index { get; } =
            new Dictionary<string, List<ImageCandidate>>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _unresolvable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ZipArchive?> _openArchives =
            new Dictionary<string, ZipArchive?>(StringComparer.OrdinalIgnoreCase);

        private readonly HashSet<JObject> _embeddedRead = new HashSet<JObject>();

        /// <summary>Index the images a <c>.djson</c> carries inline as base64
        /// (<c>Images[].Data</c>), as older dashboards do. Archive entries of the same name
        /// win. Call for the dashboard and for every widget as it is inlined.</summary>
        internal void AddEmbedded(JObject root)
        {
            if (!_embeddedRead.Add(root)) return;
            foreach (var image in DjsonReader.Items(root["Images"]))
            {
                string name = DjsonReader.Str(image, "Name").Trim();
                string data = DjsonReader.Str(image, "Data");
                if (name.Length == 0 || data.Length == 0) continue;

                if (!Index.TryGetValue(name, out var list))
                {
                    list = new List<ImageCandidate>(1);
                    Index[name] = list;
                }
                list.Add(new ImageCandidate
                {
                    Name = name,
                    Ext = DjsonReader.Str(image, "Extension"),
                    EntryName = name,
                    Base64 = data,
                });
                _unresolvable.Remove(name);
            }
        }

        /// <summary>Start a fresh <see cref="Resources"/> list. Earlier conversion passes
        /// resolve images for content the final tree may not keep (pages held back by the
        /// node budget); the bundle should list only what the final pass references.</summary>
        internal void ResetReferences()
        {
            Resources.Clear();
            _referenced.Clear();
        }

        /// <summary>Drop from <see cref="Resources"/>, and from the disk, what the finished
        /// dashboard doesn't show.</summary>
        internal void KeepReferenced(IrDashboard dashboard)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            void Walk(IrNode n)
            {
                foreach (var s in new[] { n.ImageSrc, n.Gauge?.GaugeImage, n.Gauge?.BackgroundImage })
                    if (!string.IsNullOrEmpty(s)) used.Add(s!);
                foreach (var b in n.Bindings)
                    foreach (var r in ByName.Values)
                        if (b.Target == "image.src" && (b.Format.Contains(r) || b.Expression.Contains(r))) used.Add(r);
                foreach (var c in n.Children) Walk(c);
            }
            foreach (var s in dashboard.Screens) Walk(s);
            Resources.RemoveAll(r => !used.Contains(r));
            foreach (var r in ByName.Values.Distinct())
            {
                if (used.Contains(r)) continue;
                try { File.Delete(Path.Combine(OutputDir, "Resource", r)); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            }
        }

        /// <summary>The dashboard's folder; its SVG files are in <c>svg</c> there.</summary>
        internal string SourceDir { get; set; } = "";
        /// <summary>Canvas pixels per unit of the source, to draw SVG files large enough.</summary>
        internal double PixelScale { get; set; } = 1;
        private bool _noSvg;

        /// <summary>The SVG files whose names start like this, for a formula that puts a name together.</summary>
        internal IEnumerable<string> SvgNames(string prefix)
        {
            string folder = Path.Combine(SourceDir, "svg");
            if (prefix.Length < 4 || !Directory.Exists(folder)) return Array.Empty<string>();
            return Directory.GetFiles(folder, "*.svg").Select(f => Path.GetFileName(f)!).Where(f => f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Whether a name from a dashboard can be one of a file: a formula gives any text,
        /// and .NET Framework's Path throws at what Windows doesn't allow.</summary>
        internal static bool CanBeFile(string name) => !name.Any(c => c < ' ' || "\"<>|:*?".IndexOf(c) >= 0);

        /// <summary>An SVG file of the dashboard as a picture, in a size and color. Drawn once for
        /// each.</summary>
        /// <param name="guess">The name may be no file at all: say nothing then.</param>
        public bool TryResolveSvg(string? file, double width, double height, string? tint, out string src, bool guess = false)
        {
            src = "";
            string name = (file ?? "").Trim();
            if (name.Length == 0 || width <= 0 || height <= 0 || !CanBeFile(name) || name.IndexOfAny(new[] { '/', '\\' }) >= 0) return false;
            double w = width * PixelScale, h = height * PixelScale;
            string key = FormattableString.Invariant($"svg:{name}|{w:0}x{h:0}|{tint}");
            if (ByName.ContainsKey(key)) return TryResolve(key, out src);
            if (_noSvg || _unresolvable.Contains(key)) return false;

            string path = Path.Combine(SourceDir, "svg", name);
            byte[]? png = null;
            try
            {
                if (File.Exists(path)) png = DrawSvg(File.ReadAllText(path), w, h, tint);
                else if (!guess) Report?.Notes.Add($"'{name}' isn't among the dashboard's SVG files");
            }
            catch (Exception ex) when (ex is TypeLoadException || ex is MissingMemberException || ex is BadImageFormatException || ex is DllNotFoundException
                                       || ex is FileNotFoundException || ex is TypeInitializationException)
            {
                _noSvg = true;
                Report?.Notes.Add($"SVG files left out: this SimHub can't draw them ({ex.GetType().Name})");
                MozaLog.Warn($"[AZOM] DjsonImport: SVG drawing isn't available: {ex.Message}");
            }
            catch (Exception ex)
            {
                Report?.Notes.Add($"'{name}' can't be drawn: {ex.Message}");
            }
            if (png == null || !ResourceExtractor.Register(this, key, ".png", png))
            {
                _unresolvable.Add(key);
                return false;
            }
            src = ByName[key];
            return true;
        }

        // On its own, so the drawing library is only looked for in here.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static byte[]? DrawSvg(string svg, double width, double height, string? tint) => SvgPicture.Draw(svg, width, height, tint);

        internal void NoteReferenced(string relative)
        {
            if (_referenced.Add(relative)) Resources.Add(relative);
        }

        /// <summary>
        /// Resolve an image reference from an item to its <c>MD5/…</c> path.
        ///
        /// <para>Names are looked up in what the archives offer; the first source that
        /// yields a usable image is hashed, written and registered here, on first use. A
        /// <c>library:</c> reference — <c>library:Icons\ABS.png</c> — is SimHub's shared
        /// image library at <c>&lt;SimHub&gt;/ImageLibrary/</c>, never in a dashboard's own
        /// archive, so it is read from there on first use and content-addressed like the
        /// rest.</para>
        /// </summary>
        public bool TryResolve(string? name, out string src)
        {
            src = "";
            string n = (name ?? "").Trim();
            if (n.Length == 0) return false;
            if (ByName.TryGetValue(n, out var hit))
            {
                NoteReferenced(hit);
                src = hit;
                return true;
            }
            if (_unresolvable.Contains(n)) return false;

            if (Index.TryGetValue(n, out var candidates))
            {
                foreach (var c in candidates)
                {
                    byte[]? content = ReadCandidate(c);
                    if (content == null) continue;
                    if (ResourceExtractor.Register(this, n, c.Ext, content))
                    {
                        src = ByName[n];
                        return true;
                    }
                }
                _unresolvable.Add(n);
                return false;
            }

            const string prefix = "library:";
            if (!n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            if (string.IsNullOrEmpty(SimHubRoot) || !CanBeFile(n.Substring(prefix.Length))) return false;

            string relative = n.Substring(prefix.Length).Replace('\\', Path.DirectorySeparatorChar)
                                                        .Replace('/', Path.DirectorySeparatorChar)
                                                        .TrimStart(Path.DirectorySeparatorChar);
            string path = Path.Combine(SimHubRoot!, "ImageLibrary", relative);
            if (!File.Exists(path)) return false;

            byte[] bytes;
            try { bytes = File.ReadAllBytes(path); }
            catch (Exception ex)
            {
                Report?.Notes.Add($"library image '{relative}' could not be read: {ex.Message}");
                return false;
            }

            if (!ResourceExtractor.Register(this, n, Path.GetExtension(path), bytes)) return false;
            src = ByName[n];
            return true;
        }

        private byte[]? ReadCandidate(ImageCandidate c)
        {
            if (c.Base64 != null)
            {
                try
                {
                    // Tolerate a data: URI prefix; a comma is never base64.
                    return Convert.FromBase64String(c.Base64.Substring(c.Base64.IndexOf(',') + 1));
                }
                catch (FormatException ex)
                {
                    Report?.Notes.Add($"embedded image '{c.Name}' could not be decoded: {ex.Message}");
                    return null;
                }
            }

            if (c.ArchivePath == null)
            {
                try { return File.ReadAllBytes(c.FilePath!); }
                catch (Exception ex)
                {
                    Report?.Notes.Add($"could not read '{Path.GetFileName(c.FilePath)}': {ex.Message}");
                    return null;
                }
            }

            if (!_openArchives.TryGetValue(c.ArchivePath, out var zip))
            {
                try { zip = ZipFile.OpenRead(c.ArchivePath); }
                catch (Exception ex)
                {
                    zip = null;
                    Report?.Notes.Add($"resource archive '{Path.GetFileName(c.ArchivePath)}' "
                                    + $"could not be opened: {ex.Message}");
                }
                _openArchives[c.ArchivePath] = zip;
            }
            if (zip == null) return null;

            try
            {
                var entry = zip.Entries[c.EntryIndex];
                using var stream = entry.Open();
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                return ms.ToArray();
            }
            catch (Exception ex)
            {
                Report?.Notes.Add($"image '{c.EntryName}' failed to extract: {ex.Message}");
                return null;
            }
        }

        public void Dispose()
        {
            foreach (var zip in _openArchives.Values) zip?.Dispose();
            _openArchives.Clear();
        }
    }

    /// <summary>One place an image of a given name can be read from: an archive entry
    /// (by position, so the archive can be reopened on demand) or a loose file.</summary>
    internal sealed class ImageCandidate
    {
        /// <summary>Image name as items reference it (no extension).</summary>
        public string Name { get; set; } = "";
        public string Ext { get; set; } = "";
        /// <summary>Archive entry name, for notes.</summary>
        public string EntryName { get; set; } = "";
        public string? ArchivePath { get; set; }
        public int EntryIndex { get; set; }
        /// <summary>Loose file, when <see cref="ArchivePath"/> is null.</summary>
        public string? FilePath { get; set; }
        /// <summary>Inline content from the <c>.djson</c> itself, when embedded.</summary>
        public string? Base64 { get; set; }
    }

    /// <summary>
    /// Extracts a SimHub dashboard's images into the content-addressed layout the wheel
    /// expects.
    ///
    /// <para>The top-level <c>Images[]</c> array is usually metadata only (name, extension,
    /// size, MD5), with the bytes in a sibling ZIP named
    /// <c>&lt;Dashboard&gt;.djson.ressources</c> (SimHub's own French spelling, two s). Older
    /// dashboards have no archive and carry the bytes inline as base64 in <c>Data</c>
    /// (<see cref="ImageSet.AddEmbedded"/>). Items reference an image by bare name.</para>
    ///
    /// <para>Files are written to <c>Resource/MD5/&lt;md5&gt;.&lt;ext&gt;</c> beside the
    /// dashboard, which is where <c>DashboardUploader</c> looks when building the upload
    /// bundle, <b>and</b> copied into Dashboard Studio's shared image pool — Studio
    /// resolves <c>image.src</c> against its <c>imageRoot</c>, not the project folder, so
    /// without the second copy the editor shows blanks even though the wheel is fine.</para>
    /// </summary>
    public static class ResourceExtractor
    {
        /// <summary>Extensions the upload path's image scanner recognises.</summary>
        private static readonly HashSet<string> AllowedExtensions =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".png", ".jpg", ".jpeg", ".bmp", ".gif" };

        /// <summary>Index every image the dashboard could reference. Only the names a
        /// conversion actually resolves (<see cref="ImageSet.TryResolve"/>) are extracted,
        /// written and listed — the sibling and <c>_Library</c> archives hold every
        /// installed widget's artwork, nearly all of it unrelated to this dashboard.
        /// Dispose the set when the conversion is done.</summary>
        /// <param name="djsonPath">The source dashboard file.</param>
        /// <param name="outputDir">The converted dashboard's folder; images land under
        /// <c>Resource/MD5/</c> inside it.</param>
        /// <param name="studioImageRoot">Dashboard Studio's shared image pool, or null to
        /// skip that copy.</param>
        /// <param name="simHubRoot">The SimHub install, for <c>library:</c> image references
        /// (<c>&lt;root&gt;/ImageLibrary/</c>). Null when unknown; those images then report
        /// as not found.</param>
        public static ImageSet Extract(string djsonPath, string outputDir,
                                       string? studioImageRoot, ConversionReport report,
                                       string? simHubRoot = null)
        {
            var set = new ImageSet
            {
                OutputDir = outputDir,
                SourceDir = Path.GetDirectoryName(djsonPath) ?? "",
                StudioImageRoot = studioImageRoot,
                SimHubRoot = simHubRoot,
                Report = report,
            };

            foreach (var candidate in EnumerateSources(djsonPath, report))
            {
                if (!set.Index.TryGetValue(candidate.Name, out var list))
                {
                    list = new List<ImageCandidate>(1);
                    set.Index[candidate.Name] = list;
                }
                list.Add(candidate);
            }

            return set;
        }

        /// <summary>
        /// Content-address one image into the set and write it beside the dashboard (and
        /// into Studio's pool). The type comes from the bytes, not the name: SimHub stores
        /// some archive entries with no extension at all, and a PNG called <c>RPM</c> is
        /// still a PNG.
        /// </summary>
        internal static bool Register(ImageSet set, string name, string declaredExt, byte[] bytes)
        {
            var report = set.Report;
            string ext = SniffExtension(bytes) ?? declaredExt;
            if (!AllowedExtensions.Contains(ext))
            {
                report?.Notes.Add($"image '{name}{declaredExt}' skipped — not a png/jpg/jpeg/bmp/gif");
                return false;
            }
            ext = ext.ToLowerInvariant();

            // Recompute rather than trusting Images[].MD5: the bundle is content-addressed
            // and a stale hash would point the wheel at nothing.
            string hash = Md5Hex(bytes);
            string relative = $"MD5/{hash}{ext}";

            if (!set.ByName.ContainsKey(name)) set.ByName[name] = relative;
            set.NoteReferenced(relative);

            Write(Path.Combine(set.OutputDir, "Resource", "MD5", $"{hash}{ext}"), bytes, report);
            if (!string.IsNullOrEmpty(set.StudioImageRoot))
                Write(Path.Combine(set.StudioImageRoot!, "MD5", $"{hash}{ext}"), bytes, report);
            return true;
        }

        /// <summary>File type from the first bytes, or null when unrecognised.</summary>
        internal static string? SniffExtension(byte[] b)
        {
            if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return ".png";
            if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ".jpg";
            if (b.Length >= 6 && b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x38) return ".gif";
            if (b.Length >= 2 && b[0] == 0x42 && b[1] == 0x4D) return ".bmp";
            return null;
        }

        /// <summary>
        /// Images from every <c>.ressources</c> archive beside the dashboard, then any
        /// loose files (a handful of stock templates ship one that way).
        ///
        /// <para>The dashboard's own archive is read first so its names win, but the
        /// sibling archives matter just as much: SimHub keeps one per <c>.djson</c>, and a
        /// dashboard built from <c>WidgetItem</c> includes — as the community ones are —
        /// holds most of its artwork in the widgets' archives, not its own. Reading only
        /// the main file's leaves every inlined widget's images blank.</para>
        /// </summary>
        private static IEnumerable<ImageCandidate> EnumerateSources(
            string djsonPath, ConversionReport report)
        {
            string archive = djsonPath + ".ressources";
            if (File.Exists(archive))
            {
                foreach (var entry in IndexArchive(archive, report)) yield return entry;
            }

            string? dir = Path.GetDirectoryName(djsonPath);
            if (string.IsNullOrEmpty(dir)) yield break;

            foreach (var sibling in SafeListFiles(dir!, report, "*.djson.ressources"))
            {
                if (string.Equals(sibling, archive, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var entry in IndexArchive(sibling, report)) yield return entry;
            }

            // Widgets included from SimHub's shared _Library tree keep their images in
            // their own archives there, not in the host dashboard's folder.
            string? parent = null;
            try { parent = Directory.GetParent(dir!)?.FullName; } catch { }
            if (parent != null)
            {
                string library = Path.Combine(parent, "_Library");
                if (Directory.Exists(library))
                {
                    IEnumerable<string> archives;
                    try { archives = Directory.GetFiles(library, "*.djson.ressources", SearchOption.AllDirectories); }
                    catch (Exception ex)
                    {
                        report.Notes.Add($"could not scan '{library}': {ex.Message}");
                        archives = Array.Empty<string>();
                    }
                    foreach (var a in archives)
                        foreach (var entry in IndexArchive(a, report)) yield return entry;
                }
            }

            foreach (var file in SafeListFiles(dir!, report))
            {
                string ext = Path.GetExtension(file);
                if (!AllowedExtensions.Contains(ext)) continue;

                // SimHub's own per-screen preview thumbnails are named after the
                // dashboard (Foo.djson.png, Foo.djson.00.png) and are not content.
                string fileName = Path.GetFileName(file);
                if (fileName.IndexOf(".djson.", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                yield return new ImageCandidate
                {
                    Name = Path.GetFileNameWithoutExtension(file),
                    Ext = ext,
                    EntryName = fileName,
                    FilePath = file,
                };
            }
        }

        /// <summary>An archive's non-empty entries, read from its central directory
        /// only — nothing is decompressed here.</summary>
        private static List<ImageCandidate> IndexArchive(string archivePath, ConversionReport report)
        {
            var results = new List<ImageCandidate>();
            try
            {
                using var zip = ZipFile.OpenRead(archivePath);
                var entries = zip.Entries;
                for (int i = 0; i < entries.Count; i++)
                {
                    var entry = entries[i];
                    if (entry.Length == 0) continue;
                    results.Add(new ImageCandidate
                    {
                        Name = Path.GetFileNameWithoutExtension(entry.Name),
                        Ext = Path.GetExtension(entry.Name),
                        EntryName = entry.Name,
                        ArchivePath = archivePath,
                        EntryIndex = i,
                    });
                }
            }
            catch (Exception ex)
            {
                report.Notes.Add($"resource archive '{Path.GetFileName(archivePath)}' "
                               + $"could not be opened: {ex.Message}");
            }
            return results;
        }

        private static IEnumerable<string> SafeListFiles(string dir, ConversionReport report,
                                                         string pattern = "*")
        {
            try { return Directory.GetFiles(dir, pattern); }
            catch (Exception ex)
            {
                report.Notes.Add($"could not list '{dir}': {ex.Message}");
                return Array.Empty<string>();
            }
        }

        private static void Write(string path, byte[] bytes, ConversionReport? report)
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                // Content-addressed: identical bytes, identical name. Rewriting is
                // pointless and would churn Studio's shared pool on every conversion.
                if (File.Exists(path) && new FileInfo(path).Length == bytes.Length) return;

                File.WriteAllBytes(path, bytes);
            }
            catch (Exception ex)
            {
                report?.Notes.Add($"could not write '{path}': {ex.Message}");
            }
        }

        internal static string Md5Hex(byte[] bytes)
        {
            using var md5 = MD5.Create();
            byte[] hash = md5.ComputeHash(bytes);
            var sb = new StringBuilder(32);
            foreach (byte b in hash) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }
}
