using System;
using System.IO;
using System.Windows;
using Azom.Resources;
using Azom.Telemetry;
using Azom.Telemetry.Dashboard;

namespace Azom.UI.DashboardShare
{
    internal sealed class ShareImportOutcome
    {
        /// <summary>The name it was installed under; null when the import failed.</summary>
        public string? InstalledName { get; set; }
        public bool UploadRequested { get; set; }
        /// <summary>Status text for a failure before the dialog could open.</summary>
        public string? Error { get; set; }
    }

    /// <summary>The share flows the Files tab and the Dashboard tab both offer.</summary>
    internal static class ShareActions
    {
        /// <summary>The page store channel mappings are imported into and exported from:
        /// the CM2's, else the hosting wheel page's own, else the attached wheel's (the
        /// generic pages, whose <paramref name="wheelPage"/> resolves nothing).</summary>
        internal static Guid? MappingPage(AzomPlugin? plugin, bool cm2, Func<Guid?>? wheelPage)
        {
            if (cm2) return AzomPlugin.Cm2PageGuid;
            return wheelPage?.Invoke() ?? plugin?.GetCurrentWheelPageGuid();
        }

        /// <param name="opener">The control the user clicked: the dialog's owner window and
        /// its background colour come from it (<see cref="HostBackdrop"/>).</param>
        internal static void Export(FrameworkElement opener, AzomPlugin plugin, ShareExportSource source, Guid? pageGuid, bool cm2)
        {
            var dialog = new ShareExportDialog(plugin, source, pageGuid, cm2) { Owner = Window.GetWindow(opener) };
            HostBackdrop.Attach(dialog, opener, "share export");
            dialog.ShowDialog();
        }

        /// <summary>
        /// A device dashboard by its slot name: the library copy, else the wheel-download
        /// copy, which the cache keys by the dashboard's title rather than its folder name.
        /// </summary>
        internal static ShareExportSource? SourceForDeviceDashboard(AzomPlugin plugin, WheelDashboardState? state, string name)
        {
            var source = ShareExporter.FromLibrary(plugin.DashCache, name);
            if (source != null) return source;
            var entry = WheelDashboardKey.Resolve(state, WheelDashboardKey.Prefix + name, includeDisabled: true);
            if (entry == null || entry.Title.Length == 0
                || string.Equals(entry.Title, name, StringComparison.OrdinalIgnoreCase)) return null;
            source = ShareExporter.FromLibrary(plugin.DashCache, entry.Title);
            if (source != null) source.Name = name;
            return source;
        }

        /// <summary>
        /// Pick a <c>.azomdash</c>, check it, and run the import dialog. Null when the user
        /// cancelled either step.
        /// </summary>
        internal static ShareImportOutcome? Import(FrameworkElement opener, AzomPlugin plugin, Guid? pageGuid, bool cm2,
            TelemetrySender? sender)
        {
            var owner = Window.GetWindow(opener);
            var settings = plugin.Settings;
            var pick = new Microsoft.Win32.OpenFileDialog
            {
                Filter = Strings.FileFilter_ShareBundle,
                CheckFileExists = true,
            };
            string lastDir = settings?.LastShareDirectory ?? "";
            if (lastDir.Length > 0 && Directory.Exists(lastDir)) pick.InitialDirectory = lastDir;
            if ((owner != null ? pick.ShowDialog(owner) : pick.ShowDialog()) != true) return null;
            if (settings != null)
            {
                settings.LastShareDirectory = Path.GetDirectoryName(pick.FileName) ?? "";
                plugin.SaveSettings();
            }

            ShareReadResult read;
            try
            {
                if (new FileInfo(pick.FileName).Length > ShareBundleFormat.MaxBundleBytes)
                {
                    read = new ShareReadResult();
                    read.Problems.Add(new ShareProblem(ShareProblemCode.TooLarge));
                }
                else
                {
                    read = ShareBundleFormat.Read(File.ReadAllBytes(pick.FileName),
                        new PluginShareCatalog(plugin.DashProfileStore));
                }
            }
            catch (Exception ex)
            {
                return new ShareImportOutcome { Error = string.Format(Strings.Status_ShareImportFailed, ex.Message) };
            }

            var dialog = new ShareImportDialog(plugin, read, pageGuid, cm2, sender) { Owner = owner };
            HostBackdrop.Attach(dialog, opener, "share import");
            if (dialog.ShowDialog() != true || dialog.InstalledName == null) return null;
            return new ShareImportOutcome { InstalledName = dialog.InstalledName, UploadRequested = dialog.UploadRequested };
        }

        /// <summary>The shared-dashboard catalog. <paramref name="onInstalled"/> runs after
        /// each install with the installed name and whether an upload was asked for.</summary>
        internal static void Browse(FrameworkElement opener, AzomPlugin plugin, Guid? pageGuid, bool cm2,
            TelemetrySender? sender, Action<string, bool> onInstalled)
        {
            var dialog = new ShareBrowseDialog(plugin, pageGuid, cm2, sender, onInstalled) { Owner = Window.GetWindow(opener) };
            HostBackdrop.Attach(dialog, opener, "share browse");
            dialog.ShowDialog();
        }

        /// <summary>Upload a library dashboard to <paramref name="sender"/>'s device. Null
        /// when the library has no bytes for it; otherwise whether the upload was queued.</summary>
        internal static bool? Upload(AzomPlugin plugin, TelemetrySender sender, string name)
        {
            byte[]? bytes = DashboardLibraryResolver.ResolveBytes(plugin.DashCache, plugin.DashProfileStore, name);
            if (bytes == null) return null;
            string dir = DashboardLibraryResolver.ResolveDirectory(plugin.DashCache, name);
            return sender.TriggerManualUpload(bytes, name, string.IsNullOrEmpty(dir) ? null : dir);
        }
    }
}
