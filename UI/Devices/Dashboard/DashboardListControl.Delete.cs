using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using Azom.Protocol;
using Azom.Resources;
using Azom.Telemetry.Dashboard;
using Azom.UI;
using Microsoft.VisualBasic.FileIO;

namespace Azom.Devices.Ui
{
    // Deleting the selected dashboard from the device, the PC library or both.
    public partial class DashboardListControl
    {
        private void Delete_Click(object sender, RoutedEventArgs e)
        {
            if (_plugin == null || Selected is not DashboardFileRow row) return;
            IReadOnlyList<string> files;
            try { files = LibraryTargets(row); }
            catch (Exception ex)
            {
                SetStatus(string.Format(Strings.Status_DeleteFailed, row.Title, ex.Message));
                return;
            }
            if (!row.OnDevice && files.Count == 0) return;

            var dialog = new DashboardDeleteDialog(row.Title, row.OnDevice, row.DeviceIcon, files.Select(ScreenPath).ToList())
            {
                Owner = Window.GetWindow(this),
            };
            HostBackdrop.Attach(dialog, this, "dashboard delete");
            if (dialog.ShowDialog() != true) return;
            SetStatus("");
            if (dialog.FromDevice) DeleteFromDevice(row);
            if (dialog.FromLibrary) DeleteFromLibrary(row, files);
        }

        // ── Library ─────────────────────────────────────────────────────

        // A download from the wheel is cached under the title, a library file under its name.
        private static IEnumerable<string> CachedNames(DashboardFileRow row) =>
            new[] { row.Name, row.Title }.Distinct(StringComparer.OrdinalIgnoreCase);

        /// <summary>Whether there is a copy to delete: builtins are part of the plugin, and an
        /// imported local file isn't in the library.</summary>
        private bool InDeletableLibrary(DashboardFileRow row) =>
            !row.IsLocalFile && !row.IsNone && row.CopyName != null
            && (row.FilePath.Length > 0 || CachedNames(row).Any(n => _plugin?.DashCache?.TryGetDownloadPath(n) != null));

        /// <summary>Every file or folder holding a copy, downloads from the wheel included.</summary>
        private IReadOnlyList<string> LibraryTargets(DashboardFileRow row)
        {
            var targets = new List<string>();
            if (_plugin == null || !InDeletableLibrary(row)) return targets;
            if (row.FilePath.Length > 0)
                targets.AddRange(DashboardLibraryFiles.DeleteTargets(
                    _plugin.DashboardLibraryFolders(), Path.GetFileNameWithoutExtension(row.FilePath)));
            foreach (var n in CachedNames(row))
                if (_plugin.DashCache?.TryGetDownloadPath(n) is string path && !targets.Contains(path)) targets.Add(path);
            return targets;
        }

        private void DeleteFromLibrary(DashboardFileRow row, IReadOnlyList<string> targets)
        {
            foreach (var target in targets)
            {
                try
                {
                    Recycle(target);
                    MozaLog.Info($"[AZOM] Deleted from the dashboard library: {target}");
                }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM] Cannot delete {target}: {ex.Message}");
                    SetStatus(string.Format(Strings.Status_DeleteFailed, row.Title, ex.Message));
                }
            }
            foreach (var n in CachedNames(row))
                if (_plugin!.DashCache?.TryGetDownloadPath(n) is string path && !File.Exists(path)) _plugin.DashCache.ForgetDownload(n);
            ReloadLibrary();
            RefreshNow();
        }

        /// <summary>Move a file or folder to the recycle bin. Wine recycles files but deletes
        /// a folder for good, so there the files go one by one.</summary>
        private static void Recycle(string path)
        {
            if (File.Exists(path))
                FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            else if (Directory.Exists(path))
            {
                if (WineHost.IsWine)
                {
                    foreach (var file in Directory.GetFiles(path, "*", System.IO.SearchOption.AllDirectories))
                        FileSystem.DeleteFile(file, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                    // Longest first, so children go before parents; fails if anything was left.
                    foreach (var dir in Directory.GetDirectories(path, "*", System.IO.SearchOption.AllDirectories)
                                 .OrderByDescending(d => d.Length))
                        Directory.Delete(dir);
                    Directory.Delete(path);
                }
                else FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            }
        }

        // ── Device ──────────────────────────────────────────────────────

        // Delete = completelyRemove(id) RPC + library-list re-send without
        // the name — the PitHouse exchange captured 2026-08-16. See
        // docs/protocol/dashboard-upload/config-rpc-session-09.md.
        private void DeleteFromDevice(DashboardFileRow row)
        {
            if (string.IsNullOrEmpty(row.Id))
            {
                MessageBox.Show(string.Format(Strings.Dialog_CannotDeleteNoId, row.Title),
                    "Moza", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var ts = ActiveSender;
            if (ts == null)
            {
                MessageBox.Show(Strings.Dialog_TelemetrySenderUnavailable,
                    "Moza", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            // The RPC blocks on a reply the wheel answers only with a state
            // push — run off the UI thread; the follow-up state push refreshes
            // the grid via the normal tick.
            string dirName = row.Name;
            string id = row.Id;
            var plugin = _plugin;
            // Target is fixed at click time: slot lookup, switch-away and the
            // RPC must all hit the same device.
            bool cm2 = IsCm2Target;
            string lane = cm2 ? "cm2" : "wheel";
            MozaLog.Info($"[AZOM] Delete requested ({lane}): \"{dirName}\" id={id}");
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (plugin == null) return;
                    // The lane switch helpers resolve the sender live; a sender
                    // replaced since the click would split the delete across devices.
                    var laneSender = cm2 ? plugin.ActiveCm2Sender : plugin.TelemetrySender;
                    if (!ReferenceEquals(laneSender, ts))
                    {
                        MozaLog.Warn(
                            $"[AZOM] completelyRemove(\"{dirName}\") aborted: {lane} sender " +
                            "was replaced before the delete ran");
                        return;
                    }

                    // Don't delete the CURRENTLY-RENDERED dash out from under
                    // the device — switch away first. WheelReportedSlot is -1
                    // until the device reports a switch this session (cold
                    // start / post-reconnect), so an UNKNOWN rendered slot is
                    // treated as possibly-active and switched away too.
                    var state = ts.WheelState;
                    var list = state?.ConfigJsonList;
                    int targetSlot = -1, fallbackSlot = -1;
                    if (list != null)
                    {
                        for (int i = 0; i < list.Count; i++)
                        {
                            if (string.Equals(list[i], dirName, StringComparison.Ordinal))
                                targetSlot = i;
                            else if (fallbackSlot < 0)
                                fallbackSlot = i;
                        }
                    }
                    string savedName = cm2 ? plugin.ActiveCm2DashboardName : plugin.ActiveTelemetryProfileName;
                    bool deletingActive = targetSlot >= 0
                        && (ts.WheelReportedSlot == targetSlot
                            || ts.WheelReportedSlot < 0
                            || string.Equals(savedName, dirName, StringComparison.OrdinalIgnoreCase));
                    if (deletingActive && fallbackSlot >= 0)
                    {
                        string fallbackName = list![fallbackSlot];
                        MozaLog.Info(
                            $"[AZOM] Deleting the active/possibly-active {lane} dashboard — switching to " +
                            $"slot {fallbackSlot} (\"{fallbackName}\") first");
                        if (cm2)
                        {
                            // The CM2's saved name is what its pipeline-start
                            // re-assert targets; move it off the deleted dash.
                            string pick = plugin.SavedCm2DashboardName;
                            if (pick.Length == 0 || string.Equals(pick, dirName, StringComparison.OrdinalIgnoreCase))
                                plugin.ActiveCm2DashboardName = fallbackName;
                            else
                                plugin.NoteCm2Browsed(fallbackName);
                            plugin.PersistSettings();
                            plugin.OnCm2DashboardSwitched((uint)fallbackSlot);
                            plugin.RaiseDashboardSelectionChangedInternal();
                        }
                        else
                        {
                            plugin.OnDashboardSwitched((uint)fallbackSlot);
                        }
                        System.Threading.Thread.Sleep(1500);
                    }

                    // Arm BEFORE the verb: SendRpcCall can block its full 2 s
                    // timeout (the wheel answers with a state push, not a
                    // reply) while the wheel's confirm delta lands ~0.6 s in,
                    // so arming afterwards makes the confirm hook miss the
                    // very delta it waits for.
                    ts.RemoveDashboardFromLibrary(dirName, id);
                    byte[]? reply = ts.SendRpcCall("completelyRemove", id);
                    MozaLog.Info(
                        $"[AZOM] completelyRemove(\"{dirName}\") sent; " +
                        $"reply={(reply == null ? "none (state-push expected)" : reply.Length + "B")}");
                }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM] completelyRemove(\"{dirName}\") failed: {ex.Message}");
                }
            });
        }
    }
}
