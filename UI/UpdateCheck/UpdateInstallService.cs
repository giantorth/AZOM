using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Azom.UI.UpdateCheck
{
    public enum InstallPhase
    {
        Idle = 0,
        Downloading,
        Extracting,
        Installing,
        Done,
        Failed,
    }

    public enum InstallErrorKind
    {
        None = 0,
        Network,           // download HTTP/socket/timeout/TLS
        Http,              // non-2xx download
        Cancelled,
        Incomplete,        // fewer bytes than Content-Length
        ZipMalformed,      // ZipArchive failed to open or no plugin DLL entry
        Validation,        // SHA-256 mismatch / DLL too small / missing MZ magic
        FileBlocked,       // staged file locked, denied or removed (typically antivirus)
        OldPending,        // AzomPlugin.dll.old exists — caller must restart first
        WriteFailed,       // rename or move failed (perms / locked / etc.)
        Unknown,
    }

    /// <summary>
    /// Streaming progress event delivered as the download/install runs.
    /// </summary>
    public readonly struct InstallProgress
    {
        public InstallPhase Phase { get; }
        public long BytesDownloaded { get; }
        public long TotalBytes { get; } // -1 if Content-Length wasn't provided

        public InstallProgress(InstallPhase phase, long bytesDownloaded, long totalBytes)
        {
            Phase = phase;
            BytesDownloaded = bytesDownloaded;
            TotalBytes = totalBytes;
        }

        public double Fraction
        {
            get
            {
                if (TotalBytes <= 0) return -1;
                if (BytesDownloaded <= 0) return 0;
                if (BytesDownloaded >= TotalBytes) return 1;
                return (double)BytesDownloaded / TotalBytes;
            }
        }
    }

    public readonly struct InstallResult
    {
        public bool Success { get; }
        public InstallErrorKind ErrorKind { get; }
        public string ErrorMessage { get; }

        public InstallResult(bool success, InstallErrorKind kind, string message)
        {
            Success = success;
            ErrorKind = kind;
            ErrorMessage = message ?? "";
        }

        public static InstallResult Ok() => new InstallResult(true, InstallErrorKind.None, "");
        public static InstallResult Fail(InstallErrorKind kind, string message)
            => new InstallResult(false, kind, message);
    }

    /// <summary>
    /// In-app installer for plugin updates. Streams the release ZIP from
    /// GitHub, extracts AzomPlugin.dll, and swaps it into place using the
    /// rename-aside trick (Windows lets a loaded DLL be renamed but not
    /// deleted/overwritten). Caller is responsible for telling the user to
    /// restart SimHub afterward — the previous DLL stays loaded until exit.
    ///
    /// All temp files live alongside the target DLL so move operations
    /// stay within one filesystem.
    /// </summary>
    public static class UpdateInstallService
    {
        public const string OldSuffix = ".old";
        public const string NewSuffix = ".new";
        public const string ZipTempName = "AzomPlugin.update.zip";
        private const string DllName = "AzomPlugin.dll";
        // AZOM 1.x install artifacts (docs/azom-2.0-migration.md).
        private const string LegacyDllName = "MozaPlugin.dll";
        private const string LegacyZipTempName = "MozaPlugin.update.zip";

        // Minimum plausible DLL size — current release is ~1.5MB. A sub-100KB
        // file means the download truncated or the ZIP entry was wrong.
        private const long MinimumValidDllBytes = 100_000;

        // 32 KB read buffer — matches the default FileStream buffer and keeps
        // progress event cadence reasonable on multi-MB downloads.
        private const int ReadBufferBytes = 32 * 1024;

        /// <summary>
        /// Returns the absolute path of the currently loaded AzomPlugin.dll.
        /// This is the file we'll rename to .old during install.
        /// </summary>
        public static string GetPluginAssemblyPath()
        {
            return Assembly.GetExecutingAssembly().Location;
        }

        /// <summary>
        /// Best-effort cleanup of AzomPlugin.dll.old (left over from a
        /// previous successful install), any stale AzomPlugin.dll.new
        /// (download interrupted before the swap) or AzomPlugin.update.zip,
        /// and the same three AZOM 1.x artifacts (MozaPlugin.dll.old, left by
        /// the 1.x installer or by retiring MozaPlugin.dll). Safe to call from
        /// Init. Swallows failures — the files are non-critical, a still-loaded
        /// .old can't be deleted until SimHub restarts, and the next call
        /// retries the deletion.
        /// </summary>
        public static void CleanupLeftoverArtifacts(Action<string>? log = null)
        {
            string dllPath;
            try { dllPath = GetPluginAssemblyPath(); }
            catch { return; }
            if (string.IsNullOrEmpty(dllPath)) return;

            string dir = Path.GetDirectoryName(dllPath) ?? "";
            if (string.IsNullOrEmpty(dir)) return;

            TryDelete(dllPath + OldSuffix, log);
            TryDelete(dllPath + NewSuffix, log);
            TryDelete(Path.Combine(dir, ZipTempName), log);
            string legacyDll = Path.Combine(dir, LegacyDllName);
            TryDelete(legacyDll + OldSuffix, log);
            TryDelete(legacyDll + NewSuffix, log);
            TryDelete(Path.Combine(dir, LegacyZipTempName), log);
        }

        /// <summary>
        /// The asset URL comes from the persisted settings file (written by the
        /// update check). Whatever ends up there is downloaded and swapped in as
        /// the plugin DLL, so only accept https on GitHub's release hosts.
        /// </summary>
        internal static bool IsTrustedAssetUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
            string host = uri.Host;
            return string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
        }

        private static void TryDelete(string path, Action<string>? log)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    log?.Invoke($"[UpdateInstall] cleaned up {Path.GetFileName(path)}");
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"[UpdateInstall] could not delete {Path.GetFileName(path)}: {ex.Message}");
            }
        }

        /// <summary>
        /// Downloads the release ZIP at <paramref name="assetUrl"/>, extracts
        /// the plugin DLL, and swaps it into place. Reports progress through
        /// <paramref name="progress"/> (Downloading → Extracting → Installing
        /// → Done). The currently running DLL is renamed to
        /// <c>AzomPlugin.dll.old</c>; the user must restart SimHub for the new
        /// DLL to load. On failure, any in-place rename is rolled back so the
        /// running plugin remains intact. <paramref name="assetSha256"/> is the
        /// ZIP's published hash; empty skips that check.
        /// </summary>
        public static async Task<InstallResult> DownloadAndInstallAsync(
            string assetUrl,
            string? assetSha256,
            HttpClient http,
            IProgress<InstallProgress>? progress,
            CancellationToken ct)
        {
            if (string.IsNullOrEmpty(assetUrl))
                return InstallResult.Fail(InstallErrorKind.Network, "no asset URL");
            if (!IsTrustedAssetUrl(assetUrl))
                return InstallResult.Fail(InstallErrorKind.Validation, "asset URL is not an https GitHub release URL");
            if (http == null)
                return InstallResult.Fail(InstallErrorKind.Unknown, "http client missing");

            string dllPath;
            try { dllPath = GetPluginAssemblyPath(); }
            catch (Exception ex) { return InstallResult.Fail(InstallErrorKind.Unknown, ex.Message); }
            if (string.IsNullOrEmpty(dllPath))
                return InstallResult.Fail(InstallErrorKind.Unknown, "could not locate plugin DLL");

            string dir = Path.GetDirectoryName(dllPath) ?? "";
            string oldPath = dllPath + OldSuffix;
            string newPath = dllPath + NewSuffix;
            string zipPath = Path.Combine(dir, ZipTempName);

            // Refuse to install if a previous install is still pending (the
            // .old file from that install is still loaded — overwriting it
            // would lose the rollback target). The user must restart first.
            if (File.Exists(oldPath))
            {
                return InstallResult.Fail(
                    InstallErrorKind.OldPending,
                    "a previous install is pending — restart SimHub first");
            }

            // Clean any stale staging files from a prior failed attempt so
            // we start from a known state. Failures here are non-fatal.
            try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
            try { if (File.Exists(newPath)) File.Delete(newPath); } catch { }

            // -------- Download phase --------
            progress?.Report(new InstallProgress(InstallPhase.Downloading, 0, -1));
            var dlResult = await DownloadAsync(assetUrl, http, zipPath, progress, ct).ConfigureAwait(false);
            if (dlResult.Success) dlResult = VerifySha256(zipPath, assetSha256);
            if (!dlResult.Success)
            {
                try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                return dlResult;
            }

            // -------- Extract phase --------
            progress?.Report(new InstallProgress(InstallPhase.Extracting, 0, -1));
            try
            {
                using (var zip = ZipFile.OpenRead(zipPath))
                {
                    var entry = FindDllEntry(zip);
                    if (entry == null)
                    {
                        return InstallResult.Fail(
                            InstallErrorKind.ZipMalformed,
                            $"{DllName} not found in release ZIP");
                    }
                    entry.ExtractToFile(newPath, overwrite: true);
                }
            }
            catch (InvalidDataException ex)
            {
                return InstallResult.Fail(InstallErrorKind.ZipMalformed, ex.Message);
            }
            catch (Exception ex)
            {
                try { if (File.Exists(newPath)) File.Delete(newPath); } catch { }
                return FailStagedFile(ex);
            }
            finally
            {
                try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
            }

            // -------- Validate extracted DLL --------
            try
            {
                var info = new FileInfo(newPath);
                if (!info.Exists)
                    return InstallResult.Fail(InstallErrorKind.FileBlocked, "extracted DLL disappeared");
                if (info.Length < MinimumValidDllBytes)
                {
                    try { File.Delete(newPath); } catch { }
                    return InstallResult.Fail(
                        InstallErrorKind.Validation,
                        $"extracted DLL too small ({info.Length} bytes)");
                }
                if (!HasPeMagic(newPath))
                {
                    try { File.Delete(newPath); } catch { }
                    return InstallResult.Fail(
                        InstallErrorKind.Validation,
                        "extracted file is not a Windows PE binary");
                }
            }
            catch (Exception ex)
            {
                try { if (File.Exists(newPath)) File.Delete(newPath); } catch { }
                return FailStagedFile(ex);
            }

            // -------- Install phase --------
            progress?.Report(new InstallProgress(InstallPhase.Installing, 0, -1));
            var result = SwapInPlace(dllPath, oldPath, newPath);
            if (result.Success)
                progress?.Report(new InstallProgress(InstallPhase.Done, 0, -1));
            return result;
        }

        // Rename-aside + move-into-place.
        private static InstallResult SwapInPlace(string dllPath, string oldPath, string newPath)
        {
            bool renamed = false;
            try
            {
                // Step 1: rename currently loaded DLL to .old. Windows allows
                // this on a loaded image; the process keeps using the in-memory
                // copy. On NTFS this is an atomic metadata operation.
                File.Move(dllPath, oldPath);
                renamed = true;

                // Step 2: move staged DLL into the original path. If this
                // fails we MUST roll back by renaming .old back to its
                // original name — otherwise the plugin is broken on restart.
                File.Move(newPath, dllPath);
            }
            catch (Exception ex)
            {
                // Rollback: if the .old rename succeeded but the new move
                // failed, restore the original so the plugin still loads.
                if (renamed)
                {
                    try
                    {
                        if (File.Exists(oldPath) && !File.Exists(dllPath))
                            File.Move(oldPath, dllPath);
                    }
                    catch { /* rollback best-effort */ }
                }
                try { if (File.Exists(newPath)) File.Delete(newPath); } catch { }
                return FailFile(ex);
            }
            return InstallResult.Ok();
        }

        private static InstallResult VerifySha256(string path, string? expected)
        {
            if (string.IsNullOrEmpty(expected)) return InstallResult.Ok();
            try
            {
                string actual;
                long length;
                using (var sha = SHA256.Create())
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    length = fs.Length;
                    actual = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
                }
                return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)
                    ? InstallResult.Ok()
                    : InstallResult.Fail(
                        InstallErrorKind.Validation,
                        $"SHA-256 mismatch on {length} bytes: expected {expected}, got {actual.ToLowerInvariant()}");
            }
            catch (Exception ex)
            {
                return FailStagedFile(ex);
            }
        }

        private const int HResultSharingViolation = unchecked((int)0x80070020);
        private const int HResultLockViolation = unchecked((int)0x80070021);
        private const int HResultVirusInfected = unchecked((int)0x800700E1);
        private const int HResultVirusDeleted = unchecked((int)0x800700E2);

        private static InstallResult FailFile(Exception ex)
        {
            bool blocked = ex is FileNotFoundException
                || ex.HResult == HResultSharingViolation
                || ex.HResult == HResultLockViolation
                || ex.HResult == HResultVirusInfected
                || ex.HResult == HResultVirusDeleted;
            return InstallResult.Fail(
                blocked ? InstallErrorKind.FileBlocked : InstallErrorKind.WriteFailed, DescribeException(ex));
        }

        // Once the ZIP is written the folder is known to be writable, so a denied
        // access to a staged file is something blocking that file.
        private static InstallResult FailStagedFile(Exception ex)
            => ex is UnauthorizedAccessException
                ? InstallResult.Fail(InstallErrorKind.FileBlocked, DescribeException(ex))
                : FailFile(ex);

        private static string DescribeException(Exception ex)
            => $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}";

        // Streams the asset to disk with progress callbacks. Uses ResponseHeadersRead
        // so we can start emitting progress before the body arrives in full.
        private static async Task<InstallResult> DownloadAsync(
            string url, HttpClient http, string destPath,
            IProgress<InstallProgress>? progress, CancellationToken ct)
        {
            try
            {
                using (var resp = await http.GetAsync(
                    url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode)
                    {
                        return InstallResult.Fail(
                            InstallErrorKind.Http,
                            $"HTTP {(int)resp.StatusCode} downloading asset");
                    }
                    long total = resp.Content.Headers.ContentLength ?? -1;
                    using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var dst = new FileStream(
                        destPath, FileMode.Create, FileAccess.Write, FileShare.None,
                        bufferSize: ReadBufferBytes, useAsync: true))
                    {
                        var buf = new byte[ReadBufferBytes];
                        long copied = 0;
                        long lastReported = -1;
                        while (true)
                        {
                            int n;
                            try { n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false); }
                            catch (IOException ex)
                            {
                                // Keep a dropped connection apart from a file write error.
                                throw new HttpRequestException($"connection lost after {copied} of {total} bytes: {ex.Message}", ex);
                            }
                            if (n <= 0) break;
                            await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                            copied += n;
                            // Report progress at most ~once per 256 KB downloaded
                            // (or at completion) to avoid flooding the dispatcher.
                            if (copied - lastReported >= 256 * 1024 || (total > 0 && copied == total))
                            {
                                lastReported = copied;
                                progress?.Report(new InstallProgress(
                                    InstallPhase.Downloading, copied, total));
                            }
                        }
                        await dst.FlushAsync(ct).ConfigureAwait(false);
                        MozaLog.Debug($"[UpdateInstall] downloaded {copied} of {total} bytes, type={resp.Content.Headers.ContentType}");
                        // .NET Framework ends the stream quietly when the server closes early.
                        if (total > 0 && copied != total)
                            return InstallResult.Fail(
                                InstallErrorKind.Incomplete, $"received {copied} of {total} bytes");
                    }
                }
                return InstallResult.Ok();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return InstallResult.Fail(InstallErrorKind.Cancelled, "");
            }
            catch (OperationCanceledException)
            {
                return InstallResult.Fail(InstallErrorKind.Network, "timeout");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return FailFile(ex);
            }
            catch (Exception ex)
            {
                // HttpRequestException wraps the socket/TLS reason.
                string inner = ex.InnerException != null ? $" ({ex.GetBaseException().Message})" : "";
                return InstallResult.Fail(InstallErrorKind.Network, ex.Message + inner);
            }
        }

        // Find the AzomPlugin.dll entry regardless of whether it's at the
        // archive root or inside a versioned folder. A 1.x ZIP (MozaPlugin.dll)
        // has none, so it can never be installed over 2.0.
        private static ZipArchiveEntry? FindDllEntry(ZipArchive zip)
        {
            foreach (var entry in zip.Entries)
            {
                if (string.Equals(entry.Name, DllName, StringComparison.OrdinalIgnoreCase))
                    return entry;
            }
            return null;
        }

        // PE files start with 'MZ' (0x4D 0x5A) — the DOS stub header. Cheap
        // sanity gate against grabbing the wrong asset or a truncated file.
        private static bool HasPeMagic(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                int b1 = fs.ReadByte();
                int b2 = fs.ReadByte();
                return b1 == 0x4D && b2 == 0x5A;
            }
        }
    }
}
