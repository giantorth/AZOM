using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Azom.Resources;
using Azom.Settings;

namespace Azom.UI.UpdateCheck
{
    /// <summary>
    /// Session-scoped coordinator for the in-app update install. Owns the single
    /// install flow plus the shared "install in progress" state and the
    /// visibility rule, so every surface that renders the update banner stays in
    /// sync: the cross-tab <c>PluginBanners</c> control (plugin pane + every
    /// device page) and the pane's Updates tab.
    ///
    /// Deliberately UI-agnostic — it raises <see cref="Progress"/> / <see
    /// cref="Completed"/> events and each surface paints itself. A process
    /// singleton, so its state survives the plugin's game-switch reload.
    /// </summary>
    internal sealed class UpdateInstallCoordinator
    {
        public static UpdateInstallCoordinator Instance { get; } = new UpdateInstallCoordinator();

        private UpdateInstallCoordinator() { }

        /// <summary>
        /// True while a download+install is running. Surfaces gate their repaint
        /// paths on this so a 500 ms refresh tick doesn't clobber live progress.
        /// </summary>
        public bool InstallInProgress { get; private set; }

        // Outcome of the last failed install and the version it was for; cleared
        // when the next one starts.
        private InstallResult? _lastFailure;
        private string _lastFailureVersion = "";

        /// <summary>The last install's error text when it was for <paramref name="version"/>,
        /// else empty. Persistent so a banner's refresh tick can repaint it.</summary>
        public string FailureTextFor(string version)
            => _lastFailure is InstallResult r
                && string.Equals(_lastFailureVersion, version, StringComparison.Ordinal)
                ? DescribeFailure(r.ErrorKind, r.ErrorMessage)
                : "";

        /// <summary>User-facing text for a failed install; empty for a cancellation.</summary>
        public static string DescribeFailure(InstallErrorKind kind, string detail)
        {
            string desc;
            switch (kind)
            {
                case InstallErrorKind.Cancelled:
                    return "";
                case InstallErrorKind.Network:
                case InstallErrorKind.Http:
                    desc = Strings.Status_UpdateFailedNetwork;
                    break;
                case InstallErrorKind.Incomplete:
                    desc = Strings.Status_InstallFailedIncomplete;
                    break;
                case InstallErrorKind.ZipMalformed:
                case InstallErrorKind.Validation:
                    desc = Strings.Status_InstallFailedBadPackage;
                    break;
                case InstallErrorKind.FileBlocked:
                    desc = Strings.Status_InstallFailedBlocked;
                    break;
                case InstallErrorKind.OldPending:
                    desc = Strings.Status_InstallFailedPendingRestart;
                    break;
                case InstallErrorKind.WriteFailed:
                    desc = Strings.Status_InstallFailedWriteDenied;
                    break;
                default:
                    desc = string.IsNullOrEmpty(detail) ? "unknown" : detail;
                    break;
            }
            return string.Format(Strings.Status_InstallFailed, desc);
        }

        /// <summary>
        /// Hides the banner for the currently offered version on every surface,
        /// persisted so it stays hidden across restarts until a different
        /// version is published.
        /// </summary>
        public static void DismissLatest(AzomPlugin? plugin)
        {
            var s = plugin?.Settings;
            if (s == null) return;
            string latest = s.LastSeenLatestVersion ?? "";
            if (string.Equals(s.LastSkippedVersion, latest, StringComparison.Ordinal)) return;
            s.LastSkippedVersion = latest;
            try { plugin!.PersistSettings(); } catch { /* persistence is best-effort */ }
        }

        /// <summary>Streaming progress (Downloading → Extracting → Installing).
        /// Raised on the UI thread — <see cref="RunInstallAsync"/> captures the
        /// caller's <see cref="SynchronizationContext"/> via <see cref="Progress{T}"/>.</summary>
        public event Action<InstallProgress>? Progress;

        /// <summary>Fired once when an install finishes — success, or a
        /// synthesized failure for cancellation / unexpected exception so
        /// subscribers can repaint uniformly. Raised on the UI thread.</summary>
        public event Action<InstallResult>? Completed;

        /// <summary>
        /// An install completed earlier (this session or a prior one without a
        /// restart) — a <c>AzomPlugin.dll.old</c> sits next to the loaded DLL.
        /// Until SimHub restarts we can't install again (the .old is the rollback
        /// target). Pure file probe; never touches the network.
        /// </summary>
        public static bool IsInstallPending()
        {
            try
            {
                string p = UpdateInstallService.GetPluginAssemblyPath();
                return !string.IsNullOrEmpty(p)
                    && File.Exists(p + UpdateInstallService.OldSuffix);
            }
            catch { return false; }
        }

        /// <summary>
        /// Whether an update notification should show right now and in which mode.
        /// Pure read of persisted state + the .old pending probe.
        /// <paramref name="pendingRestart"/> means an install
        /// already landed and SimHub must restart — never offer another install
        /// in that mode (it would fail with OldPending).
        /// </summary>
        public void Compute(
            AzomPluginSettings? s, string current, string latest,
            out bool visible, out bool pendingRestart, out bool hasAsset)
        {
            visible = false;
            pendingRestart = false;
            hasAsset = false;

            if (s == null) return;
            if (!s.UpdateCheckEnabled) return;
            if (string.IsNullOrEmpty(latest)) return;
            if (!UpdateCheckService.IsUpdateAvailable(
                    latest, current, s.UpdateChannelId, s.StableDowngradeFromVersion)) return;
            if (!string.IsNullOrEmpty(s.LastSkippedVersion)
                && string.Equals(s.LastSkippedVersion, latest, StringComparison.Ordinal)) return;

            visible = true;
            hasAsset = !string.IsNullOrEmpty(s.LastSeenAssetUrl);
            pendingRestart = IsInstallPending();
        }

        /// <summary>
        /// Runs the download+extract+swap. Re-entry guarded. Raises <see
        /// cref="Progress"/> as it streams and <see cref="Completed"/> exactly
        /// once at the end. Must be called on the UI thread so the captured
        /// context marshals the events back to it.
        /// </summary>
        /// <summary>A banner's Install button: install the latest release unless one is
        /// installing or no asset is known; <paramref name="onStarting"/> paints the banner first.</summary>
        public async Task InstallLatestAsync(AzomPluginSettings? s, Action onStarting)
        {
            if (s == null || string.IsNullOrEmpty(s.LastSeenAssetUrl) || InstallInProgress) return;
            onStarting();
            await RunInstallAsync(s);
        }

        /// <summary>A banner's Restart button: ask SimHub to relaunch so the installed DLL
        /// loads. Disabled while the request goes out so a double-click can't fire two
        /// exits; re-enabled when it couldn't be issued, so the user can retry.</summary>
        public static void RestartSimHub(System.Windows.Controls.Button? button)
        {
            if (button != null) button.IsEnabled = false;
            bool ok = AzomPlugin.Instance?.RestartSimHub() ?? false;
            if (!ok && button != null) button.IsEnabled = true;
        }

        public async Task RunInstallAsync(AzomPluginSettings? s)
        {
            if (s == null) return;
            if (string.IsNullOrEmpty(s.LastSeenAssetUrl)) return;
            if (InstallInProgress) return;

            // Defensive: a pending .old means the swap would fail with OldPending.
            // Surface the restart-required state instead of hitting the network.
            if (IsInstallPending())
            {
                MozaLog.Warn("[UpdateInstall] not started: a previous install awaits a SimHub restart");
                Completed?.Invoke(InstallResult.Fail(InstallErrorKind.OldPending, ""));
                return;
            }

            InstallInProgress = true;
            _lastFailure = null;
            _lastFailureVersion = s.LastSeenLatestVersion ?? "";
            MozaLog.Info($"[UpdateInstall] installing {_lastFailureVersion} from {s.LastSeenAssetUrl}");

            // Progress<T> captures the originating (UI) SynchronizationContext so
            // the callback marshals back to the UI thread automatically.
            var progress = new Progress<InstallProgress>(p => Progress?.Invoke(p));

            InstallResult result;
            try
            {
                result = await Task.Run(
                    () => UpdateInstallService.DownloadAndInstallAsync(
                        s.LastSeenAssetUrl,
                        s.LastSeenAssetSha256,
                        UpdateCheckService.Http,
                        progress,
                        CancellationToken.None)).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                result = InstallResult.Fail(InstallErrorKind.Cancelled, "");
            }
            catch (Exception ex)
            {
                result = InstallResult.Fail(InstallErrorKind.Unknown, $"{ex.GetType().Name}: {ex.Message}");
            }

            InstallInProgress = false;
            if (!result.Success)
            {
                _lastFailure = result;
                MozaLog.Warn($"[UpdateInstall] failed: {result.ErrorKind}: {result.ErrorMessage}");
            }
            Completed?.Invoke(result);

            // Restart straight away to load the new DLL. If the exit request
            // can't be issued, the pending-restart banner's Restart button remains.
            if (result.Success)
                AzomPlugin.Instance?.RestartSimHub();
        }
    }
}
