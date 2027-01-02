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

    /// <summary>The share flows of the dashboard list.</summary>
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
        /// <param name="onPublished">Runs once a submission to the catalog is accepted.</param>
        internal static void Export(FrameworkElement opener, AzomPlugin plugin, ShareExportSource source, Guid? pageGuid, bool cm2,
            Action onPublished)
        {
            var dialog = new ShareExportDialog(plugin, source, pageGuid, cm2, onPublished) { Owner = Window.GetWindow(opener) };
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
        /// Check the <c>.azomdash</c> at <paramref name="path"/> and run the import dialog.
        /// Null when the user cancelled.
        /// </summary>
        internal static ShareImportOutcome? Import(FrameworkElement opener, AzomPlugin plugin, string path, Guid? pageGuid, bool cm2,
            TelemetrySender? sender)
        {
            ShareReadResult read;
            try
            {
                if (new FileInfo(path).Length > ShareBundleFormat.MaxBundleBytes)
                {
                    read = new ShareReadResult();
                    read.Problems.Add(new ShareProblem(ShareProblemCode.TooLarge));
                }
                else
                {
                    read = ShareBundleFormat.Read(File.ReadAllBytes(path),
                        new PluginShareCatalog(plugin.DashProfileStore));
                }
            }
            catch (Exception ex)
            {
                return new ShareImportOutcome { Error = string.Format(Strings.Status_ShareImportFailed, ex.Message) };
            }

            var dialog = new ShareImportDialog(plugin, read, pageGuid, cm2, sender) { Owner = Window.GetWindow(opener) };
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
    }
}
