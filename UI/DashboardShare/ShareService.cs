using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Azom.UI.DashboardShare
{
    internal enum ShareCallError
    {
        None,
        /// <summary>No answer at all (DNS, TLS, proxy, timeout).</summary>
        Network,
        /// <summary>The CDN answered on every endpoint instead of the service.</summary>
        EdgeBlocked,
        RateLimited,
        TooLarge,
        /// <summary>Owner token missing or wrong.</summary>
        Forbidden,
        NotFound,
        /// <summary>The service refused the request (HTTP 400).</summary>
        Refused,
        Server,
        /// <summary>A download whose bytes don't match the catalog, or an asset URL outside it.</summary>
        BadContent,
    }

    internal sealed class ShareCallResult<T>
    {
        public T? Value { get; set; }
        public ShareCallError Error { get; set; }
        public int Status { get; set; }
        /// <summary>For the log: the service's error text, or the exception.</summary>
        public string Detail { get; set; } = "";
        public bool Ok => Error == ShareCallError.None;

        public static ShareCallResult<T> Fail(ShareCallError error, int status = 0, string detail = "")
            => new ShareCallResult<T> { Error = error, Status = status, Detail = detail };
    }

    internal sealed class SubmitReceipt
    {
        public string Sid { get; set; } = "";
        public string Id { get; set; } = "";
        public string State { get; set; } = "";
        /// <summary>Only on a new dashboard's first submission.</summary>
        public string? OwnerToken { get; set; }
    }

    internal sealed class SubmissionStatus
    {
        public string Sid { get; set; } = "";
        public string Id { get; set; } = "";
        public string State { get; set; } = "";
        public int? Version { get; set; }
        /// <summary>The maintainer's reason for a refusal.</summary>
        public string? Reason { get; set; }
        /// <summary>The validator's findings for an automatic refusal.</summary>
        public List<ShareProblem> Problems { get; } = new List<ShareProblem>();
        /// <summary>published, pending, factory or unchanged when refused as a copy.</summary>
        public string? Duplicate { get; set; }
    }

    /// <summary>One dashboard in the catalog's <c>index.json</c>.</summary>
    internal sealed class ShareCatalogEntry
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Author { get; set; } = "";
        public string Description { get; set; } = "";
        public List<string> Tags { get; set; } = new List<string>();
        public int Version { get; set; }
        public string Updated { get; set; } = "";
        public int Width { get; set; }
        public int Height { get; set; }
        public string Shape { get; set; } = "";
        /// <summary>The productTypes it was made for.</summary>
        public List<string> Targets { get; set; } = new List<string>();
        /// <summary>Every productType that takes it as-is: targets, then same canvas + outline.</summary>
        public List<string> Fits { get; set; } = new List<string>();
        public int Nodes { get; set; }
        public int Channels { get; set; }
        public Dictionary<string, string> Mappings { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public List<string> Requires { get; set; } = new List<string>();
        public long Size { get; set; }
        public string Sha256 { get; set; } = "";
        /// <summary><see cref="ShareFingerprint"/> of this version's content.</summary>
        public string Fingerprint { get; set; } = "";
        public string Bundle { get; set; } = "";
        public List<string> Previews { get; set; } = new List<string>();

        public DisplayFit FitFor(string? productType)
        {
            if (string.IsNullOrWhiteSpace(productType)) return DisplayFit.Unknown;
            string t = productType!.Trim();
            if (Targets.Contains(t, StringComparer.OrdinalIgnoreCase)) return DisplayFit.Exact;
            if (Fits.Contains(t, StringComparer.OrdinalIgnoreCase)) return DisplayFit.Compatible;
            return DisplayFit.Incompatible;
        }
    }

    /// <summary>What the share Worker counts for one dashboard.</summary>
    internal readonly struct ShareStats
    {
        public ShareStats(int likes, int downloads)
        {
            Likes = likes;
            Downloads = downloads;
        }

        public int Likes { get; }
        public int Downloads { get; }
    }

    internal sealed class ShareCatalog
    {
        public List<ShareCatalogEntry> Entries { get; } = new List<ShareCatalogEntry>();
        /// <summary>Served from the local copy because the network was unavailable.</summary>
        public bool Stale { get; set; }
    }

    /// <summary>
    /// The plugin's side of dashboard sharing: the share Worker (submit, status,
    /// withdraw, likes and counts) and the catalog repo (index, release assets). See
    /// docs/dashboard-sharing.md.
    /// </summary>
    internal static class ShareService
    {
        // The custom domain first; the workers.dev host is outside the zone, so the
        // zone's bot protection can't challenge it. Only an edge block or a transport
        // failure moves on — an answer from the Worker is final.
        internal const string ServiceEndpoint = "https://share.azom.app";
        internal const string ServiceEndpointFallback = "https://azom-share.ryan-894.workers.dev";
        private static readonly string[] s_endpoints = { ServiceEndpoint, ServiceEndpointFallback };

        internal const string CatalogRepo = "giantorth/AZOM-Dashboards";
        internal const string IndexUrl = "https://raw.githubusercontent.com/" + CatalogRepo + "/main/index.json";
        // Downloads only ever come from the catalog repo's own releases.
        private const string AssetPrefix = "https://github.com/" + CatalogRepo + "/releases/download/d-";

        private const int MaxIndexBytes = 16 * 1024 * 1024;
        private const int MaxPreviewCacheFiles = 300;
        private static readonly Regex s_id = new Regex("^[0-9a-z]{6,32}$", RegexOptions.CultureInvariant);
        private static readonly Regex s_sid = new Regex("^[0-9a-z]{16}$", RegexOptions.CultureInvariant);
        private static readonly Regex s_hex64 = new Regex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

        private static readonly HttpClient s_http;
        internal static string PluginVersion { get; }

        static ShareService()
        {
            WorkerHttp.EnableModernTls();
            var asm = typeof(ShareService).Assembly;
            PluginVersion = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                            ?? asm.GetName().Version?.ToString() ?? "unknown";
            s_http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
            s_http.DefaultRequestHeaders.UserAgent.ParseAdd($"AzomPlugin/{PluginVersion.Split('+')[0]}");
        }

        internal static string CacheRoot => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AzomPlugin.LocalDataFolder, "ShareCatalog");

        // ── the share Worker ─────────────────────────────────────────────

        /// <summary>Submit a bundle for review. With <paramref name="id"/> and
        /// <paramref name="ownerToken"/> it is a new version of that dashboard.</summary>
        internal static async Task<ShareCallResult<SubmitReceipt>> SubmitAsync(byte[] bundle, string? id, string? ownerToken,
            CancellationToken ct)
        {
            var fields = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>("plugin", PluginVersion) };
            if (!string.IsNullOrEmpty(id)) fields.Add(new KeyValuePair<string, string>("id", id!));
            var r = await SendAsync(endpoint =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, endpoint + "/submit")
                {
                    Content = WorkerHttp.Multipart(fields,
                        new WorkerHttp.FilePart("bundle", "dashboard" + ShareBundleFormat.Extension, "application/zip", bundle)),
                };
                if (!string.IsNullOrEmpty(ownerToken)) req.Headers.Add("X-Owner-Token", ownerToken);
                return req;
            }, ct).ConfigureAwait(false);
            if (!r.Ok) return ShareCallResult<SubmitReceipt>.Fail(r.Error, r.Status, r.Detail);

            JObject o;
            try { o = JObject.Parse(r.Value!); }
            catch (Exception ex) { return ShareCallResult<SubmitReceipt>.Fail(ShareCallError.Server, r.Status, ex.Message); }
            var receipt = new SubmitReceipt
            {
                Sid = (string?)o["sid"] ?? "",
                Id = (string?)o["id"] ?? "",
                State = (string?)o["state"] ?? "",
                OwnerToken = (string?)o["ownerToken"],
            };
            if (!s_sid.IsMatch(receipt.Sid) || !s_id.IsMatch(receipt.Id)
                || (receipt.OwnerToken != null && !s_hex64.IsMatch(receipt.OwnerToken)))
                return ShareCallResult<SubmitReceipt>.Fail(ShareCallError.Server, r.Status, "malformed receipt");
            return new ShareCallResult<SubmitReceipt> { Value = receipt, Status = r.Status };
        }

        internal static async Task<ShareCallResult<SubmissionStatus>> StatusAsync(string sid, CancellationToken ct)
        {
            if (!s_sid.IsMatch(sid ?? "")) return ShareCallResult<SubmissionStatus>.Fail(ShareCallError.NotFound);
            var r = await SendAsync(e => new HttpRequestMessage(HttpMethod.Get, $"{e}/status/{sid}"), ct).ConfigureAwait(false);
            if (!r.Ok) return ShareCallResult<SubmissionStatus>.Fail(r.Error, r.Status, r.Detail);
            try
            {
                var o = JObject.Parse(r.Value!);
                var s = new SubmissionStatus
                {
                    Sid = sid!,
                    Id = (string?)o["id"] ?? "",
                    State = (string?)o["state"] ?? "",
                    Version = o["version"]?.Type == JTokenType.Integer ? (int?)o["version"] : null,
                    Reason = (string?)o["reason"],
                    Duplicate = (string?)o["duplicate"],
                };
                if (o["problems"] is JArray problems)
                {
                    foreach (var p in problems.OfType<JObject>().Take(50))
                    {
                        if (!Enum.TryParse((string?)p["code"], out ShareProblemCode code)) continue;
                        var args = (p["args"] as JArray)?.Select(a => (string?)a ?? "").Take(4).ToArray() ?? Array.Empty<string>();
                        s.Problems.Add(new ShareProblem(code, args));
                    }
                }
                return new ShareCallResult<SubmissionStatus> { Value = s, Status = r.Status };
            }
            catch (Exception ex)
            {
                return ShareCallResult<SubmissionStatus>.Fail(ShareCallError.Server, r.Status, ex.Message);
            }
        }

        internal static async Task<ShareCallResult<bool>> WithdrawAsync(string id, string ownerToken, CancellationToken ct)
        {
            if (!s_id.IsMatch(id ?? "")) return ShareCallResult<bool>.Fail(ShareCallError.NotFound);
            var r = await SendAsync(e =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, $"{e}/withdraw/{id}");
                req.Headers.Add("X-Owner-Token", ownerToken);
                return req;
            }, ct).ConfigureAwait(false);
            return r.Ok ? new ShareCallResult<bool> { Value = true, Status = r.Status }
                        : ShareCallResult<bool>.Fail(r.Error, r.Status, r.Detail);
        }

        /// <summary>Likes and downloads by dashboard id; one that has neither isn't listed.</summary>
        internal static async Task<ShareCallResult<Dictionary<string, ShareStats>>> StatsAsync(CancellationToken ct)
        {
            var r = await SendAsync(e => new HttpRequestMessage(HttpMethod.Get, e + "/stats"), ct).ConfigureAwait(false);
            if (!r.Ok) return ShareCallResult<Dictionary<string, ShareStats>>.Fail(r.Error, r.Status, r.Detail);
            try
            {
                var map = new Dictionary<string, ShareStats>(StringComparer.Ordinal);
                if (JObject.Parse(r.Value!)["dashboards"] is JObject list)
                    foreach (var p in list.Properties())
                        map[p.Name] = new ShareStats((int?)p.Value["likes"] ?? 0, (int?)p.Value["downloads"] ?? 0);
                return new ShareCallResult<Dictionary<string, ShareStats>> { Value = map, Status = r.Status };
            }
            catch (Exception ex)
            {
                return ShareCallResult<Dictionary<string, ShareStats>>.Fail(ShareCallError.Server, r.Status, ex.Message);
            }
        }

        /// <summary>Like a dashboard or take the like back; the result is its new like count.</summary>
        internal static async Task<ShareCallResult<int>> LikeAsync(string id, bool like, string voterToken, CancellationToken ct)
        {
            if (!s_id.IsMatch(id ?? "")) return ShareCallResult<int>.Fail(ShareCallError.NotFound);
            var r = await SendAsync(e =>
            {
                var req = new HttpRequestMessage(like ? HttpMethod.Post : HttpMethod.Delete, $"{e}/like/{id}");
                req.Headers.Add("X-Voter-Token", voterToken);
                return req;
            }, ct).ConfigureAwait(false);
            if (!r.Ok) return ShareCallResult<int>.Fail(r.Error, r.Status, r.Detail);
            try
            {
                return new ShareCallResult<int> { Value = (int?)JObject.Parse(r.Value!)["likes"] ?? 0, Status = r.Status };
            }
            catch (Exception ex)
            {
                return ShareCallResult<int>.Fail(ShareCallError.Server, r.Status, ex.Message);
            }
        }

        // Each attempt builds a fresh request: an HttpRequestMessage is single-use.
        private static async Task<ShareCallResult<string>> SendAsync(Func<string, HttpRequestMessage> build, CancellationToken ct)
        {
            ShareCallResult<string> last = ShareCallResult<string>.Fail(ShareCallError.Network);
            foreach (var endpoint in s_endpoints)
            {
                try
                {
                    using var req = build(endpoint);
                    using var resp = await s_http.SendAsync(req, ct).ConfigureAwait(false);
                    string body = "";
                    try { body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false); } catch { /* keep the status */ }
                    int code = (int)resp.StatusCode;
                    if (resp.IsSuccessStatusCode) return new ShareCallResult<string> { Value = body, Status = code };
                    if (WorkerHttp.IsEdgeBlock(resp, body))
                    {
                        last = ShareCallResult<string>.Fail(ShareCallError.EdgeBlocked, code, Snip(body));
                        MozaLog.Debug($"[AZOM] Share: {endpoint} refused by the CDN edge (HTTP {code}); trying the next endpoint");
                        continue;
                    }
                    var error = code switch
                    {
                        429 => ShareCallError.RateLimited,
                        413 => ShareCallError.TooLarge,
                        403 => ShareCallError.Forbidden,
                        404 => ShareCallError.NotFound,
                        400 => ShareCallError.Refused,
                        _ => ShareCallError.Server,
                    };
                    return ShareCallResult<string>.Fail(error, code, Snip(body));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException || ex is IOException)
                {
                    last = ShareCallResult<string>.Fail(ShareCallError.Network, 0, ex.GetBaseException().Message);
                    MozaLog.Debug($"[AZOM] Share: no answer from {endpoint}: {ex.GetBaseException().Message}");
                }
            }
            return last;
        }

        // ── the catalog ──────────────────────────────────────────────────

        /// <summary>
        /// The catalog index, revalidated with its ETag so an unchanged index costs a 304.
        /// Falls back to the last copy on disk when the network is unavailable.
        /// </summary>
        internal static async Task<ShareCallResult<ShareCatalog>> CatalogAsync(CancellationToken ct)
        {
            string file = Path.Combine(CacheRoot, "index.json");
            string etagFile = Path.Combine(CacheRoot, "index.etag");
            string? cached = TryRead(file);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, IndexUrl);
                string? etag = cached != null ? TryRead(etagFile) : null;
                if (!string.IsNullOrEmpty(etag)) req.Headers.TryAddWithoutValidation("If-None-Match", etag);
                using var resp = await s_http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.NotModified && cached != null)
                    return new ShareCallResult<ShareCatalog> { Value = ParseCatalog(cached), Status = 304 };
                if (!resp.IsSuccessStatusCode)
                    return cached != null ? Stale(cached) : ShareCallResult<ShareCatalog>.Fail(ShareCallError.Server, (int)resp.StatusCode);
                var bytes = await ReadCappedAsync(resp, MaxIndexBytes).ConfigureAwait(false);
                if (bytes == null) return ShareCallResult<ShareCatalog>.Fail(ShareCallError.BadContent, 200, "index too large");
                string text = Encoding.UTF8.GetString(bytes);
                var catalog = ParseCatalog(text);
                try
                {
                    Directory.CreateDirectory(CacheRoot);
                    File.WriteAllText(file, text);
                    string? newTag = resp.Headers.ETag?.ToString();
                    if (newTag != null) File.WriteAllText(etagFile, newTag);
                    else if (File.Exists(etagFile)) File.Delete(etagFile);
                }
                catch (Exception ex) { MozaLog.Debug($"[AZOM] Share: catalog cache not written: {ex.Message}"); }
                return new ShareCallResult<ShareCatalog> { Value = catalog, Status = 200 };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException || ex is IOException)
            {
                return cached != null ? Stale(cached) : ShareCallResult<ShareCatalog>.Fail(ShareCallError.Network, 0, ex.GetBaseException().Message);
            }
            catch (Exception ex)
            {
                return ShareCallResult<ShareCatalog>.Fail(ShareCallError.BadContent, 0, ex.Message);
            }
        }

        private static ShareCallResult<ShareCatalog> Stale(string cached)
        {
            var c = ParseCatalog(cached);
            c.Stale = true;
            return new ShareCallResult<ShareCatalog> { Value = c, Status = 0 };
        }

        /// <summary>The index, defensively: an entry that breaks the format or points
        /// anywhere but the catalog's own releases is dropped.</summary>
        internal static ShareCatalog ParseCatalog(string json)
        {
            var catalog = new ShareCatalog();
            var root = JObject.Parse(json);
            if (!(root["dashboards"] is JArray list)) return catalog;
            foreach (var e in list.OfType<JObject>().Take(5000))
            {
                string id = (string?)e["id"] ?? "";
                if (!s_id.IsMatch(id)) continue;
                string bundle = (string?)e["bundle"] ?? "";
                if (!IsAssetOf(id, bundle)) continue;
                var d = e["display"] as JObject;
                var entry = new ShareCatalogEntry
                {
                    Id = id,
                    Name = Clip((string?)e["name"], 64),
                    Author = Clip((string?)e["author"], 64),
                    Description = Clip((string?)e["description"], 2000),
                    Tags = Strings(e["tags"], 8, 32),
                    Version = e["version"]?.Type == JTokenType.Integer ? (int)e["version"]! : 0,
                    Updated = Clip((string?)e["updated"], 40),
                    Width = d?["width"]?.Type == JTokenType.Integer ? (int)d["width"]! : 0,
                    Height = d?["height"]?.Type == JTokenType.Integer ? (int)d["height"]! : 0,
                    Shape = Clip((string?)d?["shape"], 32),
                    Targets = Strings(d?["targets"], 16, 40),
                    Fits = Strings(d?["fits"], 32, 40),
                    Nodes = e["nodes"]?.Type == JTokenType.Integer ? (int)e["nodes"]! : 0,
                    Channels = e["channels"]?.Type == JTokenType.Integer ? (int)e["channels"]! : 0,
                    Requires = Strings(e["requires"], 20, 64),
                    Size = e["size"]?.Type == JTokenType.Integer ? (long)e["size"]! : 0,
                    Sha256 = Clip((string?)e["sha256"], 64).ToLowerInvariant(),
                    Fingerprint = Clip((string?)e["fingerprint"], 64),
                    Bundle = bundle,
                };
                if (!s_hex64.IsMatch(entry.Sha256) || entry.Name.Length == 0 || entry.Version < 1) continue;
                if (e["mappings"] is JObject maps)
                    foreach (var p in maps.Properties().Take(500))
                        if (p.Value.Type == JTokenType.String) entry.Mappings[Clip(p.Name, 120)] = Clip((string?)p.Value, 1100);
                if (e["previews"] is JArray previews)
                    foreach (var p in previews.Take(ShareBundleFormat.MaxPreviews))
                        if (p.Type == JTokenType.String && IsAssetOf(id, (string)p!)) entry.Previews.Add((string)p!);
                catalog.Entries.Add(entry);
            }
            return catalog;
        }

        private static bool IsAssetOf(string id, string url)
            => url.StartsWith(AssetPrefix + id + "/", StringComparison.Ordinal)
               && url.IndexOf("..", StringComparison.Ordinal) < 0 && Uri.IsWellFormedUriString(url, UriKind.Absolute);

        /// <summary>A catalog bundle, checked against the SHA-256 the index lists for it.</summary>
        internal static async Task<ShareCallResult<byte[]>> DownloadBundleAsync(ShareCatalogEntry entry, CancellationToken ct)
        {
            if (!IsAssetOf(entry.Id, entry.Bundle)) return ShareCallResult<byte[]>.Fail(ShareCallError.BadContent);
            var r = await DownloadAsync(entry.Bundle, ShareBundleFormat.MaxBundleBytes, ct).ConfigureAwait(false);
            if (!r.Ok) return r;
            using var sha = SHA256.Create();
            if (!string.Equals(ShareBundleFormat.Hex(sha.ComputeHash(r.Value!)), entry.Sha256, StringComparison.Ordinal))
                return ShareCallResult<byte[]>.Fail(ShareCallError.BadContent, r.Status, "checksum mismatch");
            return r;
        }

        /// <summary>A catalog preview, cached on disk by URL (asset URLs never change content).</summary>
        internal static async Task<byte[]?> PreviewAsync(string id, string url, CancellationToken ct)
        {
            if (!IsAssetOf(id, url)) return null;
            string file;
            using (var sha = SHA1.Create())
                file = Path.Combine(CacheRoot, "previews", ShareBundleFormat.Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(url))) + ".png");
            try
            {
                if (File.Exists(file)) return File.ReadAllBytes(file);
            }
            catch { /* refetch */ }
            var r = await DownloadAsync(url, ShareBundleFormat.MaxPreviewBytes, ct).ConfigureAwait(false);
            if (!r.Ok || !ShareBundleFormat.MagicMatches(r.Value!, "png")) return null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, r.Value!);
                PrunePreviews(Path.GetDirectoryName(file)!);
            }
            catch (Exception ex) { MozaLog.Debug($"[AZOM] Share: preview not cached: {ex.Message}"); }
            return r.Value;
        }

        private static async Task<ShareCallResult<byte[]>> DownloadAsync(string url, int maxBytes, CancellationToken ct)
        {
            try
            {
                using var resp = await s_http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return ShareCallResult<byte[]>.Fail(resp.StatusCode == HttpStatusCode.NotFound ? ShareCallError.NotFound : ShareCallError.Server,
                        (int)resp.StatusCode);
                var bytes = await ReadCappedAsync(resp, maxBytes).ConfigureAwait(false);
                return bytes == null ? ShareCallResult<byte[]>.Fail(ShareCallError.TooLarge, 200)
                                     : new ShareCallResult<byte[]> { Value = bytes, Status = 200 };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException || ex is IOException)
            {
                return ShareCallResult<byte[]>.Fail(ShareCallError.Network, 0, ex.GetBaseException().Message);
            }
        }

        private static async Task<byte[]?> ReadCappedAsync(HttpResponseMessage resp, int maxBytes)
        {
            if (resp.Content.Headers.ContentLength > maxBytes) return null;
            using var s = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[81920];
            int n;
            while ((n = await s.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + n > maxBytes) return null;
                ms.Write(buf, 0, n);
            }
            return ms.ToArray();
        }

        private static void PrunePreviews(string dir)
        {
            var files = new DirectoryInfo(dir).GetFiles("*.png");
            if (files.Length <= MaxPreviewCacheFiles) return;
            foreach (var f in files.OrderBy(f => f.LastWriteTimeUtc).Take(files.Length - MaxPreviewCacheFiles))
            {
                try { f.Delete(); } catch { /* next prune */ }
            }
        }

        private static List<string> Strings(JToken? t, int max, int len)
            => (t as JArray)?.Where(x => x.Type == JTokenType.String).Take(max).Select(x => Clip((string?)x, len)).ToList()
               ?? new List<string>();

        private static string Clip(string? s, int n) => s == null ? "" : s.Length > n ? s.Substring(0, n) : s;

        private static string Snip(string s) => s.Length > 300 ? s.Substring(0, 300) : s;

        private static string? TryRead(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : null; }
            catch { return null; }
        }
    }
}
