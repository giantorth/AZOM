using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Azom.Resources;
using Azom.Telemetry;
using Azom.Telemetry.Dashboard;
using Azom.Telemetry.Display;

namespace Azom.Devices.Ui
{
    // The active dashboard, and switching the screen to another one.
    public partial class DashboardListControl
    {
        /// <summary>Raised after a switch made here, successful or deferred.</summary>
        internal event EventHandler? DashboardSwitched;

        /// <summary>The built-in pages of an FSR1 wheel (0-based) or CM1 dash (1-based).</summary>
        private List<DashboardFileRow> BuiltInPageRows()
        {
            var rows = new List<DashboardFileRow>();
            bool cm1 = IsCm1;
            int min = cm1 ? Cm1DisplayEmitter.MinDashboardIndex : 0;
            int max = cm1 ? Cm1DisplayEmitter.MaxDashboardIndex : Fsr1DisplayEmitter.MaxDashboardIndex;
            // The stored pick, not an idle page showing.
            int active = cm1 ? _plugin!.GetStoredCm1Index()
                : (_plugin!.IdleDashboards?.Fsr1OverrideIndex ?? -1) >= 0
                    ? _plugin.GetStoredFsr1Index()
                    : _plugin.GetActiveFsr1Index();
            if (active < min || active > max) active = min;
            for (int i = min; i <= max; i++)
            {
                string title = $"Dashboard {(cm1 ? i : i + 1)}";
                rows.Add(new DashboardFileRow
                {
                    Title = title,
                    Name = title,
                    PageIndex = i,
                    IsActive = i == active,
                    CanShow = true,
                });
            }
            return rows;
        }

        /// <summary>Mark the active dashboard and those the screen can switch to.</summary>
        private void MarkActive(List<DashboardFileRow> rows, TelemetrySender? ts)
        {
            var list = ts?.WheelState?.ConfigJsonList;
            if (list != null && list.Count > 0)
            {
                foreach (var row in rows) row.CanShow = row.OnDevice && DashboardKey.SlotOf(list, row.Name) >= 0;
                string? name = ActiveName(ts!, list);
                var active = rows.FirstOrDefault(r => r.CanShow
                    && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
                if (active != null) active.IsActive = true;
                return;
            }

            // The wheel runs without having listed its dashboards: the pick only decides
            // which channels are sent, so any library dashboard, or none, can be it.
            if (IsCm2Target || ts?.IsActive != true) return;
            string path = _plugin!.ActiveTelemetryMzdashPath ?? "";
            string saved = _plugin.SavedTelemetryProfileName;
            foreach (var row in rows)
            {
                row.CanShow = !row.IsLocalFile;
                row.IsActive = path.Length > 0
                    ? string.Equals(row.FilePath, path, StringComparison.OrdinalIgnoreCase)
                    : !row.IsLocalFile && string.Equals(row.Name, saved, StringComparison.OrdinalIgnoreCase);
            }
            if (path.Length > 0 && !rows.Any(r => r.IsActive))
                rows.Insert(0, new DashboardFileRow
                {
                    Title = Path.GetFileNameWithoutExtension(path),
                    Name = Path.GetFileNameWithoutExtension(path),
                    IsLocalFile = true,
                    FilePath = path,
                    LastModified = FileDate(path),
                    IsActive = true,
                });
            rows.Insert(0, new DashboardFileRow
            {
                Title = Strings.Status_DashFolderNone,
                Name = "",
                IsNone = true,
                CanShow = true,
                IsActive = !rows.Any(r => r.IsActive),
            });
        }

        /// <summary>
        /// The device-reported dashboard once it matches the latest switch (ours echoed, or
        /// the device's own, which is saved only with SaveOnDeviceChanges); otherwise the
        /// saved name, so a fresh pick doesn't snap back to the pre-switch dashboard before
        /// the echo lands; the stale reported one as last resort. While an idle dashboard
        /// shows, the profile's own pick, not the screen's.
        /// </summary>
        private string? ActiveName(TelemetrySender ts, IReadOnlyList<string> list)
        {
            string saved = IsCm2Target ? _plugin!.SavedCm2DashboardName : _plugin!.SavedTelemetryProfileName;
            bool savedInList = !string.IsNullOrEmpty(saved) && DashboardKey.SlotOf(list, saved) >= 0;
            if (IdleShowingOnTarget()) return savedInList ? saved : null;
            int slot = ts.WheelReportedSlot;
            string? reported = slot >= 0 && slot < list.Count ? list[slot] : null;
            if (!string.IsNullOrEmpty(reported) && slot == ts.LastEmittedKind4Slot) return reported;
            return savedInList ? saved : reported ?? list[0];
        }

        private bool IdleShowingOnTarget()
        {
            var idle = _plugin?.IdleDashboards;
            if (idle == null) return false;
            if (IsCm1) return idle.Cm1OverrideIndex >= 0;
            if (IsCm2Target) return idle.Cm2OverrideName != null;
            if (_plugin!.IsFsr1DisplayWheel) return idle.Fsr1OverrideIndex >= 0;
            return idle.WheelEngaged;
        }

        /// <summary>Whether a switch would go out now. The CM2 keeps a pick made before its
        /// pipeline is ready and sends it later.</summary>
        private bool SwitchReady(TelemetrySender? ts)
        {
            if (_plugin == null) return false;
            if (IsCm1) return true;
            if (IsCm2Target) return ts != null;
            // FSR V1 renders via its standalone 0x42 driver, not the tier-def sender.
            if (_plugin.IsFsr1DisplayWheel) return _plugin.IsFsr1DriverRunning;
            // Pending stays true across the whole switch transient.
            return ts != null && ts.CanSendDashboardSwitch && !_plugin.IsPendingDashboardApply(false);
        }

        private void Show_Click(object sender, RoutedEventArgs e) => Show(Selected);

        private void ActiveDot_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not DashboardFileRow row) return;
            DashGrid.SelectedItem = row;
            Show(row);
        }

        private void DashGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            // Not the headers, the scroll bar or the empty area; the icons have their own click.
            if (e.ChangedButton != MouseButton.Left
                || e.OriginalSource is not DependencyObject source
                || ItemsControl.ContainerFromElement(DashGrid, source) is not DataGridRow container) return;
            for (var d = source; d is Visual && d != container; d = VisualTreeHelper.GetParent(d))
                if (d is Button) return;
            Show(container.Item as DashboardFileRow);
        }

        /// <summary>Switch the screen to <paramref name="row"/> and save it as the profile's pick.</summary>
        private void Show(DashboardFileRow? row)
        {
            if (_plugin == null || row == null || !row.CanShow) return;
            // While an idle dashboard shows, picking the active one ends idle.
            if (row.IsActive && !IdleShowingOnTarget()) return;
            var ts = ActiveSender;
            if (!SwitchReady(ts))
            {
                SetStatus(Strings.Status_DashboardSwitchNotSent);
                return;
            }

            string status = "";
            var list = ts?.WheelState?.ConfigJsonList;
            if (row.PageIndex >= 0)
            {
                if (IsCm1) _plugin.SetActiveCm1Index(row.PageIndex, sendToWheel: true);
                else _plugin.SetActiveFsr1Index(row.PageIndex, sendToWheel: true);
            }
            else if (list != null && list.Count > 0)
            {
                // The device's list may have changed since the row was built.
                int slot = DashboardKey.SlotOf(list, row.Name);
                if (slot < 0) return;
                if (IsCm2Target)
                {
                    _plugin.ActiveCm2DashboardName = list[slot];
                    _plugin.SaveSettings();
                    if (!_plugin.OnCm2DashboardSwitched((uint)slot))
                        status = $"CM2 → {list[slot]} (deferred: {ts!.Phase}"
                            + (ts.IsInSilenceCooldown ? ", cooldown)" : ")");
                }
                // Keeps the pick only if the switch goes out.
                else if (!_plugin.SwitchWheelDashboardTo((uint)slot, list[slot]))
                {
                    SetStatus(Strings.Status_DashboardSwitchNotSent);
                    return;
                }
            }
            else
            {
                _plugin.ActiveTelemetryProfileName = row.Name;
                _plugin.ActiveTelemetryMzdashPath = "";
                _plugin.SaveSettings();
                _plugin.OnDashboardSwitched();
            }
            SetStatus(status);
            _followActive = true;
            RefreshNow();
            DashboardSwitched?.Invoke(this, EventArgs.Empty);
        }
    }
}
