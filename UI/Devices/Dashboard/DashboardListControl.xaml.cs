using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Azom.Diagnostics;
using Azom.Telemetry;
using Azom.Telemetry.Dashboard;
using Azom.UI;
using Azom.UI.DashboardShare;
using Azom.UI.DjsonImport;
using Azom.Resources;
using Newtonsoft.Json.Linq;

namespace Azom.Devices.Ui
{
    /// <summary>
    /// Dashboard list of the Dashboard tab: the device's dashboards and the PC library in
    /// one table marking the active one, a preview of the selected row, and show / upload /
    /// edit / export / delete for it. Selecting a row only previews it. Hosted by
    /// <see cref="DashboardManagementControl"/> on the wheel and CM2 pages; FSR1 and CM1
    /// list their built-in pages, without the preview and the file actions.
    /// Self-contained: own 500 ms refresh timer gated on Loaded/Unloaded, plugin resolved
    /// per tick so plugin reloads self-heal.
    ///
    /// <para><c>.Switch.cs</c>: the active dashboard and switching to another.
    /// <c>.Preview.cs</c>: the preview. <c>.Delete.cs</c>: deleting.</para>
    /// </summary>
    public partial class DashboardListControl : UserControl
    {
        private AzomPlugin? _plugin;
        private readonly EventSuppressor _suppressor = new EventSuppressor();
        private bool _suppressEvents => _suppressor.Suppressed;

        private readonly DispatcherTimer _refreshTimer;

        /// <summary>When true this control targets the CM2 dash pipeline
        /// (<c>ActiveCm2Sender</c>), not the wheel. Set by the hosting page.</summary>
        internal bool IsCm2Target { get; set; }

        /// <summary>The hosting wheel page's own store, set by that page; null on the
        /// generic pages, which follow the attached wheel.</summary>
        internal Func<Guid?>? WheelPageGuid { get; set; }

        private Guid? MappingPageGuid() => ShareActions.MappingPage(_plugin, IsCm2Target, WheelPageGuid);

        private TelemetrySender? ActiveSender =>
            _plugin == null ? null : (IsCm2Target ? _plugin.ActiveCm2Sender : _plugin.TelemetrySender);

        public DashboardListControl()
        {
            using (_suppressor.Begin())
                InitializeComponent();

            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _refreshTimer.Tick += (_, _) => RefreshNow();

            // The first refresh runs here, not in the ctor: AzomPlugin.Instance can
            // still be null at construction, and the host sets IsCm2Target after it.
            Loaded += (_, _) =>
            {
                RefreshNow();
                if (!_refreshTimer.IsEnabled) _refreshTimer.Start();
            };
            Unloaded += (_, _) => _refreshTimer.Stop();
        }

        private bool ResolvePlugin()
        {
            _plugin = AzomPlugin.Instance;
            return _plugin != null;
        }

        /// <summary>True when this (CM2) page's dash is a confirmed CM1 (group-0x35) —
        /// it's driven by the Cm1DisplayDriver with a flat field set, not tier-def.</summary>
        internal bool IsCm1 => IsCm2Target && (AzomPlugin.Instance?.DashIsCm1 ?? false);

        /// <summary>True when this screen shows mzdash dashboards; FSR1 and CM1 have only
        /// built-in pages, with field defaults from their own catalogs.</summary>
        internal bool IsMzdashSurface =>
            AzomPlugin.Instance is AzomPlugin p && !IsCm1 && !(!IsCm2Target && p.IsFsr1DisplayWheel);

        internal void RefreshNow()
        {
            try { Refresh(); }
            catch (Exception ex) { MozaLog.DebugIfChanged("ui-tick-dashlist", $"[AZOM] Dashboard list tick failed: {ex}"); }
        }

        private void Refresh()
        {
            if (!ResolvePlugin()) return;
            var ts = ActiveSender;
            bool mzdash = IsMzdashSurface;
            UpdateSurface(mzdash);
            if (mzdash)
            {
                RefreshUploadStatus(ts);
                ProbeStudio(force: false);
                EnsureLibraryLoaded();
                MaybeRescanLibraryAfterStudio();
                ShowRows(BuildRows(ts));
            }
            else ShowRows(BuiltInPageRows());
            ShowStorage(mzdash ? ts?.DisplayStorage : null);
            UpdateActions(ts);
            UpdateDashboardPreview();
            SyncPreviewPage();
        }

        private void ShowStorage(Tuple<long, long>? storage)
        {
            StoragePanel.Visibility = storage != null ? Visibility.Visible : Visibility.Collapsed;
            if (storage == null) return;
            var (free, total) = storage;
            StorageBar.Maximum = total;
            StorageBar.Value = total - free;
            StorageText.Text = string.Format(Strings.Status_DisplayStorage, UiHelpers.FormatBytes(free), UiHelpers.FormatBytes(total));
        }

        /// <summary>FSR1 and CM1 take no dashboard files. Re-evaluated every tick: the CM1
        /// discriminator and the wheel model both resolve after the page has loaded.</summary>
        private void UpdateSurface(bool mzdash)
        {
            var want = mzdash ? Visibility.Visible : Visibility.Collapsed;
            if (LibraryBar.Visibility == want && FileActions.Visibility == want) return;
            LibraryBar.Visibility = want;
            FileActions.Visibility = want;
            DeviceColumn.Visibility = want;
            LibraryColumn.Visibility = want;
            SizeColumn.Visibility = want;
            ModifiedColumn.Visibility = want;
            ShareColumn.Visibility = want;
            if (!mzdash) FoldersPanel.Visibility = Visibility.Collapsed;
        }

        private void SetStatus(string text, bool busy = false)
        {
            StatusText.Text = text;
            StatusText.Foreground = (Brush)(TryFindResource(busy ? "AmberBrush" : "TextDimBrush")
                                            ?? (busy ? Brushes.Goldenrod : Brushes.Gray));
        }

        // ── Table ───────────────────────────────────────────────────────

        public sealed class DashboardFileRow
        {
            public string Title { get; set; } = "";
            public string LastModified { get; set; } = "";
            /// <summary>The PC copy with its images, in bytes; -1 when not known.</summary>
            public long Size { get; set; } = -1;
            public string SizeText => Size < 0 ? "" : UiHelpers.FormatBytes(Size);
            /// <summary>The dashboard this page's screen is set to.</summary>
            public bool IsActive { get; set; }
            /// <summary>The screen can switch to it.</summary>
            public bool CanShow { get; set; }
            public bool HasDot => IsActive || CanShow;
            public string? ActiveTip => IsActive ? Strings.DashState_Active : Strings.Button_ShowDashboard;
            public bool OnDevice { get; set; }
            /// <summary>On the device but not installed; uploading it again enables it.</summary>
            public bool Disabled { get; set; }
            public bool Enabling { get; set; }
            /// <summary>Uploading it would change the device: not on it, disabled or <see cref="Outdated"/>.</summary>
            public bool CanUpload { get; set; }
            /// <summary>The device's copy differs from the library file.</summary>
            public bool Outdated { get; set; }
            /// <summary>Another upload is running.</summary>
            public bool UploadBusy { get; set; }
            /// <summary>This PC holds its bytes; a builtin has none.</summary>
            public bool CanShare { get; set; }
            public bool HasDeviceCell => OnDevice || CanUpload;
            public string DeviceTip => Disabled ? (CanUpload ? Strings.Tooltip_EnableDashboard : Strings.Option_Disabled)
                : Enabling ? Strings.DashState_Enabling
                : Outdated ? Strings.Tooltip_UpdateDashboard
                : CanUpload ? Strings.Tooltip_UploadDashboard : Strings.DashState_OnDevice;
            public Geometry? DeviceIcon { get; set; }
            /// <summary>A file picked from outside the library.</summary>
            public bool IsLocalFile { get; set; }
            /// <summary>This PC holds a copy: a library file, a download from the wheel or a builtin.</summary>
            public bool OnPc => IsLocalFile || CopyName != null;
            /// <summary>Where the copy is; what it is when it has no file of its own.</summary>
            public string LibraryTip => FilePath.Length > 0 ? ScreenPath(FilePath)
                : IsLocalFile ? Strings.DashState_LocalFile : Strings.DashState_Library;

            /// <summary>Name it uploads under: the device's dirName, else the library or file name.</summary>
            internal string Name = "";
            /// <summary>Library entry holding this dashboard's bytes; null when the PC has no copy.</summary>
            internal string? CopyName;
            /// <summary>The copy's file on disk; empty when there is none.</summary>
            internal string FilePath = "";
            /// <summary>Built-in page of an FSR1 or CM1; -1 = an mzdash dashboard.</summary>
            internal int PageIndex = -1;
            /// <summary>"None", offered while the wheel hasn't listed its dashboards.</summary>
            internal bool IsNone;
            // Hash and Id aren't shown; they are part of the rebind signature.
            internal string Hash = "";
            internal string Id = "";

            internal string Key => (PageIndex >= 0 ? "page:" : IsNone ? "none:" : IsLocalFile ? "file:"
                : OnDevice ? "device:" : "library:") + Name;
        }

        private DashboardFileRow? Selected => DashGrid.SelectedItem as DashboardFileRow;

        // Selection carried across rebinds: the exact row, else any row of that name
        // (a library row becomes a device row once uploaded).
        private string _selectedKey = "";
        private string? _selectedName;
        // The selection moves along with the active dashboard until another row is picked.
        private bool _followActive = true;

        // Signature of the bound rows. Rebinding on every tick would recreate the rows
        // under the pointer.
        private string _rowsSignature = "\0";

        // A .mzdash imported from outside the library; listed for this page's lifetime only.
        private string _localFilePath = "";
        private byte[]? _localFileBytes;

        // Library file path → shown write time, so the tick doesn't stat every file.
        // Cleared whenever the library is re-read.
        private readonly Dictionary<string, string> _fileDates =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private List<DashboardFileRow> DeviceRows(TelemetrySender? ts)
        {
            var rows = new List<DashboardFileRow>();
            var state = ts?.WheelState;
            if (state == null) return rows;

            DashboardFileRow Row(WheelDashboardEntry d) => new DashboardFileRow
            {
                Title = d.Title.Length > 0 ? d.Title : d.SlotName,
                Name = d.SlotName,
                OnDevice = true,
                Hash = d.Hash,
                Id = d.Id,
                LastModified = DeviceDate(d.LastModified),
            };
            foreach (var d in state.EnabledDashboards)
                rows.Add(Row(d));
            foreach (var d in state.DisabledDashboards)
            {
                var row = Row(d);
                // A just-uploaded dash sits in disabledManager until the wheel acts on
                // our enable declaration, and that confirming delta often never arrives
                // mid-session — show the declaration rather than a stale "disabled".
                row.Disabled = !ts!.IsEnableDeclared(d.DirName);
                row.Enabling = !row.Disabled;
                rows.Add(row);
            }
            // A freshly-uploaded dash can sit in the wheel's slot table with NO manager
            // entry yet (wire-observed 2026-08-18 upload #2: configJsonList grew while
            // enabled/disabled counts held), so add slot-table names no manager claims.
            foreach (var name in state.ConfigJsonList)
            {
                if (string.IsNullOrEmpty(name)
                    || rows.Any(r => string.Equals(r.Name, name, StringComparison.Ordinal))) continue;
                rows.Add(new DashboardFileRow
                {
                    Title = name,
                    Name = name,
                    OnDevice = true,
                    Enabling = ts!.IsEnableDeclared(name),
                });
            }
            // Ordinal by dirName — the order the wheel keeps its own table in.
            rows.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            return rows;
        }

        /// <summary>The imported file, then the device's dashboards, then the library
        /// entries that aren't on the device. A name is listed once, with all the places it is in.</summary>
        private List<DashboardFileRow> BuildRows(TelemetrySender? ts)
        {
            var rows = new List<DashboardFileRow>();
            if (_localFilePath.Length > 0)
                rows.Add(new DashboardFileRow
                {
                    Title = Path.GetFileNameWithoutExtension(_localFilePath),
                    Name = Path.GetFileNameWithoutExtension(_localFilePath),
                    IsLocalFile = true,
                    FilePath = _localFilePath,
                    LastModified = FileDate(_localFilePath),
                });

            var onDevice = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in DeviceRows(ts))
            {
                onDevice.Add(row.Name);
                row.CopyName = DeviceCopyName(row);
                row.FilePath = LibraryPath(row.CopyName);
                // The wheel-download copy is cached under the title, not the dirName.
                if (row.CopyName != null) onDevice.Add(row.CopyName);
                rows.Add(row);
            }

            var library = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_plugin!.DashCache != null)
                foreach (var name in _plugin.DashCache.CachedNames)
                    // The cache also lists enabled device titles it holds no bytes for.
                    if (HasCopy(name)) library.Add(name);
            foreach (var p in _plugin.DashProfileStore.BuiltinProfiles) library.Add(p.Name);
            var names = library.Where(n => !onDevice.Contains(n)).ToList();
            names.Sort(UiHelpers.NaturalNameComparer);
            foreach (var name in names)
                rows.Add(new DashboardFileRow
                {
                    Title = name,
                    Name = name,
                    CopyName = name,
                    FilePath = LibraryPath(name),
                    LastModified = FileDate(LibraryPath(name)),
                });
            MarkActive(rows, ts);
            MarkUploads(rows, ts);
            return rows;
        }

        private string LibraryPath(string? name) =>
            name == null ? "" : _plugin!.DashCache?.TryGetFolderFilePath(name) ?? "";

        private bool HasCopy(string name) =>
            _plugin!.DashCache?.TryGetFolderFilePath(name) != null
            || _plugin.DashCache?.TryGetRawContent(name) != null;

        /// <summary>The library entry behind a device dashboard: its own name, else the
        /// wheel-download copy under its title. A library FILE that merely shares the
        /// title is another dashboard and keeps its own row.</summary>
        private string? DeviceCopyName(DashboardFileRow row)
        {
            if (HasCopy(row.Name) || IsBuiltin(row.Name)) return row.Name;
            return row.Title.Length > 0 && !IsBuiltin(row.Title)
                && _plugin!.DashCache?.TryGetFolderFilePath(row.Title) == null
                && _plugin.DashCache?.TryGetRawContent(row.Title) != null
                ? row.Title : null;
        }

        private bool IsBuiltin(string name) =>
            _plugin!.DashProfileStore.BuiltinProfiles.Any(p =>
                string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

        private const string DateFormat = "yyyy-MM-dd HH:mm";

        // The device reports ISO UTC ("2025-11-21T07:45:36Z"); anything else is shown as sent.
        private static string DeviceDate(string value)
        {
            if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t))
                return value;
            return (t.Kind == DateTimeKind.Utc ? t.ToLocalTime() : t).ToString(DateFormat, CultureInfo.InvariantCulture);
        }

        private string FileDate(string? path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            if (_fileDates.TryGetValue(path!, out var shown)) return shown;
            try
            {
                shown = File.Exists(path)
                    ? File.GetLastWriteTime(path).ToString(DateFormat, CultureInfo.InvariantCulture)
                    : "";
            }
            catch { shown = ""; }
            _fileDates[path!] = shown;
            return shown;
        }

        // Copy → its size. A copy missing from _sizesFresh is measured (again) off the UI
        // thread, showing the last size meanwhile; cleared with _fileDates.
        private readonly Dictionary<string, long> _sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _sizesFresh = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private System.Threading.Tasks.Task _sizeWork = System.Threading.Tasks.Task.CompletedTask;

        private long SizeOf(DashboardFileRow row)
        {
            string path = row.FilePath;
            string key = path.Length > 0 ? path : row.CopyName + "|" + row.Hash;
            if (_sizesFresh.Add(key))
            {
                var bytes = path.Length > 0 ? null : _plugin!.DashCache?.TryGetRawContent(row.CopyName!);
                _sizeWork = _sizeWork.ContinueWith(_ =>
                {
                    long size = -1;
                    try
                    {
                        size = DashboardImageResolver.TotalSize(bytes ?? File.ReadAllBytes(path),
                            path.Length > 0 ? Path.GetDirectoryName(path) : null) ?? -1;
                    }
                    catch (Exception ex) { MozaLog.Debug($"[AZOM] DashboardFiles: size of '{key}' not read: {ex.Message}"); }
                    Dispatcher.BeginInvoke(new Action(() => _sizes[key] = size));
                }, System.Threading.Tasks.TaskScheduler.Default);
            }
            return _sizes.TryGetValue(key, out long known) ? known : -1;
        }

        private void ShowRows(List<DashboardFileRow> rows)
        {
            var sb = new System.Text.StringBuilder(rows.Count * 64);
            // Masks the paths in the tooltips.
            sb.Append(AzomPlugin.IsStreamerMode).Append('\n');
            foreach (var r in rows)
                sb.Append(r.Key).Append('|').Append(r.Title).Append('|')
                  .Append(r.IsActive).Append(r.CanShow).Append(r.OnDevice).Append(r.Disabled).Append(r.Enabling)
                  .Append(r.CanUpload).Append(r.Outdated).Append(r.UploadBusy).Append(r.CanShare).Append('|')
                  .Append(r.FilePath).Append('|').Append(r.CopyName).Append('|').Append(r.Hash).Append('|').Append(r.Id).Append('|')
                  .Append(r.LastModified).Append('|').Append(r.Size).Append('\n');
            string sig = sb.ToString();
            if (sig == _rowsSignature) return;
            _rowsSignature = sig;

            var active = rows.FirstOrDefault(r => r.IsActive);
            using (_suppressor.Begin())
            {
                // Replacing the source drops the column sort.
                var sort = DashGrid.Items.SortDescriptions.ToList();
                var arrows = DashGrid.Columns.Select(c => c.SortDirection).ToList();
                var scroller = UiHelpers.FindDescendant<ScrollViewer>(DashGrid);
                double offset = scroller?.VerticalOffset ?? 0;
                string before = _selectedKey;
                DashGrid.ItemsSource = rows;
                foreach (var d in sort) DashGrid.Items.SortDescriptions.Add(d);
                for (int i = 0; i < arrows.Count; i++) DashGrid.Columns[i].SortDirection = arrows[i];
                SelectRow((_followActive ? active : null)
                    ?? rows.FirstOrDefault(r => r.Key == _selectedKey)
                    ?? rows.FirstOrDefault(r => string.Equals(r.Name, _selectedName, StringComparison.OrdinalIgnoreCase)));
                // A rebind mustn't move the table away from where the user scrolled it.
                if (_selectedKey == before) scroller?.ScrollToVerticalOffset(offset);
                else if (Selected != null) DashGrid.ScrollIntoView(Selected);
            }
        }

        private void SelectRow(DashboardFileRow? row)
        {
            DashGrid.SelectedItem = row;
            if (row == null) return;
            _selectedKey = row.Key;
            _selectedName = row.Name;
        }

        /// <summary>Rebuild the table and select <paramref name="name"/> — the dashboard an
        /// import just added. False when it isn't listed.</summary>
        private bool ShowAndSelect(string name, bool localFile = false)
        {
            _followActive = false;
            _selectedKey = localFile ? "file:" + name : "";
            _selectedName = name;
            _rowsSignature = "\0";
            RefreshNow();
            if (Selected != null) DashGrid.ScrollIntoView(Selected);
            return Selected != null;
        }

        private void DashGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || Selected is not DashboardFileRow row) return;
            _selectedKey = row.Key;
            _selectedName = row.Name;
            _followActive = row.IsActive;
            UpdateActions(ActiveSender);
            UpdateDashboardPreview();
        }

        // The table scrolls itself; at either end the wheel moves on to SimHub's page
        // scroller, which never sees the event otherwise.
        private void DashGrid_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Handled) return;
            var scroller = UiHelpers.FindDescendant<ScrollViewer>(DashGrid);
            if (scroller != null && (e.Delta > 0
                    ? scroller.VerticalOffset > 0
                    : scroller.VerticalOffset < scroller.ScrollableHeight)) return;
            e.Handled = true;
            if (DashGrid.Parent is not UIElement parent) return;
            parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = MouseWheelEvent,
                Source = sender,
            });
        }

        private void UpdateActions(TelemetrySender? ts)
        {
            var row = Selected;
            ShowButton.IsEnabled = row != null && row.CanShow && SwitchReady(ts)
                && (!row.IsActive || IdleShowingOnTarget());
            bool uploading = ts?.IsUploadAttemptActive ?? false;
            bool hasFile = row != null && !row.IsNone;
            UploadCancelButton.Visibility = uploading ? Visibility.Visible : Visibility.Collapsed;
            UploadCancelButton.IsEnabled = uploading && !(ts?.IsUploadCancelRequested ?? false);
            StudioEditButton.IsEnabled = hasFile && _studioExePath != null;
            StudioCreateButton.IsEnabled = _studioExePath != null;
            DeleteButton.IsEnabled = row != null && (row.OnDevice || InDeletableLibrary(row));
        }

        // ── Library ─────────────────────────────────────────────────────

        // The plugin instance this page asked for a library, once each, so a wheel-less
        // session still gets a populated table. The page outlives a plugin reload.
        private AzomPlugin? _libraryColdLoadPlugin;
        // LoadedLibraryFolders + wheel/display state the folder rows last showed.
        private string? _shownLibraryFolders;

        // PitHouse names its per-wheel folder after the 24-hex display MCU UID.
        private static readonly System.Text.RegularExpressions.Regex s_uidPathSegment =
            new System.Text.RegularExpressions.Regex(@"(?<=[\\/])[0-9A-Fa-f]{24}(?=[\\/]|$)");

        private static string ScreenPath(string path)
            => AzomPlugin.IsStreamerMode && !string.IsNullOrEmpty(path)
                ? s_uidPathSegment.Replace(path, m => AzomPlugin.ScreenId(m.Value))
                : path;

        private void EnsureLibraryLoaded()
        {
            if (_plugin?.DashCache == null) return;
            if (!ReferenceEquals(_libraryColdLoadPlugin, _plugin) && _plugin.LoadedLibraryFolders == null)
            {
                _libraryColdLoadPlugin = _plugin;
                _plugin.LoadDashboardLibraryInBackground();
            }

            // A reload, wheel detection, a display UID with no PitHouse folder, or
            // Streamer Mode changes the folder rows.
            var det = _plugin.DetectionState;
            string folders = (_plugin.LoadedLibraryFolders ?? "") + "|"
                + (det.NewWheelDetected || det.OldWheelDetected) + "|"
                + WheelUiHelpers.UidToHex((IsCm2Target ? _plugin.Data?.DashDisplay : _plugin.Data?.WheelDisplay)?.McuUid ?? Array.Empty<byte>()) + "|"
                + AzomPlugin.IsStreamerMode;
            if (folders == _shownLibraryFolders) return;
            _shownLibraryFolders = folders;
            UpdateFolderInfo();
        }

        private void ReloadLibrary(string? configuredFolder = null)
        {
            if (_plugin == null) return;
            _plugin.ReloadDashboardLibrary(configuredFolder);
            _libraryFolderStamp = ComputeLibraryStamp(_plugin.DashboardLibraryFolders(configuredFolder));
            _fileDates.Clear();
            _sizesFresh.Clear();
        }

        private void Refresh_Click(object sender, RoutedEventArgs e)
        {
            // Re-reads the folders from disk and re-probes Studio, so a mid-session
            // PitHouse install recovers without restarting SimHub.
            ProbeStudio(force: true);
            ReloadLibrary();
            _rowsSignature = "\0";
            RefreshNow();
        }

        private void LibraryFolders_Click(object sender, RoutedEventArgs e) =>
            FoldersPanel.Visibility = FoldersPanel.Visibility == Visibility.Visible
                ? Visibility.Collapsed : Visibility.Visible;

        private void SetFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_plugin == null) return;
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog())
            {
                dlg.Description = Strings.Upload_FolderDialog_Description;
                dlg.ShowNewFolderButton = false;
                if (!string.IsNullOrEmpty(_plugin.ActiveTelemetryMzdashFolder)
                    && Directory.Exists(_plugin.ActiveTelemetryMzdashFolder))
                    dlg.SelectedPath = _plugin.ActiveTelemetryMzdashFolder;
                if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                ApplyCustomFolder(dlg.SelectedPath);
            }
        }

        private void ClearFolder_Click(object sender, RoutedEventArgs e) => ApplyCustomFolder("");

        private void ApplyCustomFolder(string path)
        {
            if (_plugin == null) return;
            // A pick that duplicates an automatic source adds nothing.
            if (_plugin.IsAutomaticLibraryFolder(path)) path = "";
            _plugin.ActiveTelemetryMzdashFolder = path;
            _plugin.SaveSettings();
            ReloadLibrary(path);
            UpdateFolderInfo();
            RefreshNow();
        }

        private void UpdateFolderInfo()
        {
            if (_plugin == null) return;
            var s = _plugin.GetDashboardLibrarySources();
            FolderStudioText.Text = s.Studio ?? Strings.Status_DashFolderNotFound;
            string? synced = IsCm2Target ? s.PitHouseDash : s.PitHouseWheel;
            FolderPitHouseText.Text = synced != null ? ScreenPath(synced)
                : (IsCm2Target ? s.DashKnown : s.DisplayKnown) ? Strings.Status_DashFolderNoWheelCopy
                : (IsCm2Target ? _plugin.IsDashDetected : s.WheelConnected) ? Strings.Status_DashFolderNoDisplay
                : Strings.Status_DashFolderWheelNotConnected;
            FolderSharedText.Text = s.Shared ?? Strings.Status_DashFolderNone;
            bool hasCustom = s.Custom.Length > 0;
            FolderCustomText.Text = hasCustom ? ScreenPath(s.Custom) : Strings.Status_DashFolderNone;
            ClearFolderButton.Visibility = hasCustom ? Visibility.Visible : Visibility.Collapsed;
        }

        // ── Import, browse, export ──────────────────────────────────────

        /// <summary>One picker for every dashboard format; the extension decides what happens.</summary>
        private void Import_Click(object sender, RoutedEventArgs e)
        {
            if (_plugin == null) return;
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = Strings.FileFilter_AnyDashboard,
                CheckFileExists = true,
            };
            string? start = _plugin.Settings?.LastUploadFileDirectory;
            if (string.IsNullOrEmpty(start) || !Directory.Exists(start)) start = DjsonImportDialog.FindSimHubTemplates();
            if (start != null) dlg.InitialDirectory = start;
            var owner = Window.GetWindow(this);
            if ((owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog()) != true) return;
            if (_plugin.Settings != null)
            {
                _plugin.Settings.LastUploadFileDirectory = Path.GetDirectoryName(dlg.FileName) ?? "";
                _plugin.SaveSettings();
            }

            switch (Path.GetExtension(dlg.FileName).ToLowerInvariant())
            {
                case ".azomdash": ImportShared(dlg.FileName); break;
                case ".djson":
                case ".simhubdash": ImportDjson(dlg.FileName); break;
                default: AddLocalFile(dlg.FileName); break;
            }
        }

        /// <summary>List a .mzdash that lives outside the library, ready to upload, edit
        /// or export from where it is.</summary>
        private void AddLocalFile(string path)
        {
            byte[] bytes;
            try { bytes = File.ReadAllBytes(path); }
            catch (Exception ex)
            {
                SetStatus(string.Format(Strings.Dialog_ReadMzdashFailed, ex.Message));
                return;
            }
            string name = Path.GetFileNameWithoutExtension(path);
            SetStatus("");
            // Already a library entry: select that one instead of listing it twice.
            string? listed = _plugin?.DashCache?.TryGetFolderFilePath(name);
            if (!string.IsNullOrEmpty(listed)
                && string.Equals(Path.GetFullPath(listed!), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            {
                ShowAndSelect(name);
                return;
            }
            _localFilePath = path;
            _localFileBytes = bytes;
            _fileDates.Remove(path);
            _sizesFresh.Remove(path);
            ShowAndSelect(name, localFile: true);
        }

        private void ImportShared(string path)
        {
            if (_plugin == null) return;
            var outcome = ShareActions.Import(this, _plugin, path, MappingPageGuid(), IsCm2Target, ActiveSender);
            if (outcome == null) return;
            if (outcome.InstalledName == null)
            {
                SetStatus(outcome.Error ?? "");
                return;
            }
            ShowShareInstalled(outcome.InstalledName, outcome.UploadRequested);
        }

        /// <summary>Open the shared-dashboard catalog; an install shows up in the table.</summary>
        private void BrowseDashboards_Click(object sender, RoutedEventArgs e)
        {
            if (!ResolvePlugin() || _plugin == null) return;
            ShareActions.Browse(this, _plugin, MappingPageGuid(), IsCm2Target, ActiveSender, ShowShareInstalled);
        }

        private void ShowShareInstalled(string name, bool uploadRequested)
        {
            _fileDates.Clear();
            _sizesFresh.Clear();
            SetStatus(string.Format(Strings.Status_ShareImported, name));
            if (ShowAndSelect(name) && uploadRequested) StartUpload();
        }

        private void RowShare_Click(object sender, RoutedEventArgs e)
        {
            if (_plugin == null || (sender as FrameworkElement)?.Tag is not DashboardFileRow row) return;
            DashGrid.SelectedItem = row;
            ShareExportSource? source;
            try
            {
                source = row.IsLocalFile ? ShareExporter.FromFile(row.FilePath)
                    : row.OnDevice ? ShareActions.SourceForDeviceDashboard(_plugin, ActiveSender?.WheelState, row.Name)
                    : ShareExporter.FromLibrary(_plugin.DashCache, row.Name);
            }
            catch (Exception ex)
            {
                SetStatus(string.Format(Strings.Dialog_ReadMzdashFailed, ex.Message));
                return;
            }
            if (source == null)
            {
                SetStatus(string.Format(Strings.Status_ShareNoLocalCopy, row.Title));
                return;
            }
            SetStatus("");
            ShareActions.Export(this, _plugin, source, MappingPageGuid(), IsCm2Target,
                () => SetStatus(Strings.Status_SharePublished));
        }

        /// <summary>
        /// Convert a SimHub <c>.djson</c> dashboard to <c>.mzdash</c>. The converter writes
        /// into a folder the library scan covers, so the new dashboard only needs a rescan
        /// to be listed.
        /// </summary>
        private void ImportDjson(string path)
        {
            if (_plugin == null) return;

            // Seed the target display from the connected wheel's own configJson, never
            // from Studio's built-in literal (it describes one specific wheel).
            JArray? ideal = null;
            var infos = ResolveIdealDeviceInfos();
            if (infos.Count > 0)
            {
                try
                {
                    ideal = JArray.Parse(DashboardStudioLauncher.BuildIdealDeviceInfosJson(infos));
                }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM] DashboardFiles: idealDeviceInfos not usable: {ex.Message}");
                }
            }

            var dialog = new DjsonImportDialog(
                _plugin, ideal, ShareDevice.ConnectedProductType(_plugin, IsCm2Target),
                _plugin.ActiveTelemetryMzdashFolder, _plugin.Settings, path)
            {
                Owner = Window.GetWindow(this),
            };
            HostBackdrop.Attach(dialog, this, "djson import");
            dialog.ShowDialog();

            if (!dialog.Converted) return;

            // The node ceiling typed into the dialog persists with the settings.
            _plugin.SaveSettings();
            PublishChannelOverrides(dialog.Result, dialog.ConvertedPath);
            ReloadLibrary();
            // With no library folder to write to it lands beside the source file.
            if (!string.IsNullOrEmpty(dialog.ConvertedPath)) AddLocalFile(dialog.ConvertedPath!);
        }

        /// <summary>
        /// Persist the channel borrowings a conversion made.
        ///
        /// <para>Properties with no MOZA channel of their own are carried on a spare
        /// catalog channel, with the plugin publishing SimHub's value there. That only
        /// happens if the mapping is stored — the mzdash alone just reads whatever the
        /// channel normally carries — so this runs before the library rescan.</para>
        ///
        /// <para>Keyed <c>wheel:&lt;file name&gt;</c> — the name the upload gives it on the
        /// device, which is the key the telemetry path resolves once it is there — in every
        /// profile of this page, since the dashboard is the same for every game. It is in
        /// place before the user selects the dashboard. A re-conversion replaces the set:
        /// borrowed channels can move between conversions.</para>
        /// </summary>
        private void PublishChannelOverrides(ConversionResult? result, string? mzdashPath)
        {
            var overrides = result?.Report.ChannelOverrides;
            if (_plugin == null || overrides == null || overrides.Count == 0) return;
            if (string.IsNullOrEmpty(mzdashPath)) return;

            var page = MappingPageGuid();
            if (!page.HasValue)
            {
                MozaLog.Warn("[AZOM] DjsonImport: no wheel page to store the channel overrides on; not stored");
                return;
            }
            try
            {
                string dashKey = WheelDashboardKey.Prefix + System.IO.Path.GetFileNameWithoutExtension(mzdashPath);
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var o in overrides) map[o.Url] = o.Source;
                int profiles = _plugin.ChannelMapping.ImportDashboardMappings(page.Value, dashKey, map, previous: null);
                MozaLog.Info($"[AZOM] DjsonImport: stored {map.Count} channel override(s) "
                           + $"for '{dashKey}' in {profiles} profile(s)");
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] DjsonImport: could not store channel overrides: {ex}");
            }
        }

        // ── MOZA Dashboard Studio ───────────────────────────────────────
        // The vendor editor is a standalone exe. Edit hands it the selected
        // dashboard's absolute path; New hands it the connected display's
        // descriptor. See DashboardStudioLauncher.cs for the captured command-line forms.

        // The exe path is probed once per control instance; the rescan bookkeeping only
        // engages after the user has actually launched Studio from here.
        private string? _studioExePath;
        private bool _studioProbed;
        private bool _studioUsedThisSession;
        private int _studioRescanTick;
        private string _libraryFolderStamp = "";

        private void ProbeStudio(bool force)
        {
            if (_studioProbed && !force) return;
            _studioProbed = true;
            _studioExePath = DashboardStudioLauncher.FindStudioExe(force);
            // A disabled button with no explanation is the worse failure.
            StudioCreateButton.ToolTip = _studioExePath == null ? Strings.Studio_NotInstalled : Strings.Tooltip_NewDashboard;
            StudioEditButton.ToolTip = _studioExePath == null ? Strings.Studio_NotInstalled : Strings.Tooltip_EditInStudio;
        }

        private void StudioEdit_Click(object sender, RoutedEventArgs e)
        {
            if (Selected is not DashboardFileRow row) return;
            // Device-only, wheel-download and builtin dashboards have no file on disk.
            string path = row.FilePath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                // Opening Studio bare here would silently discard what the user
                // selected, which reads as a broken button.
                SetStatus(Strings.Studio_NoEditablePath);
                return;
            }
            ApplyLaunchResult(DashboardStudioLauncher.LaunchEdit(path));
        }

        private void StudioCreate_Click(object sender, RoutedEventArgs e)
        {
            var infos = ResolveIdealDeviceInfos();
            string? json = infos.Count > 0
                ? DashboardStudioLauncher.BuildIdealDeviceInfosJson(infos)
                : null;
            var result = DashboardStudioLauncher.LaunchCreate(json);
            ApplyLaunchResult(result);
            if (result.Outcome != DashboardStudioLauncher.LaunchOutcome.Started) return;
            if (json == null) { SetStatus(Strings.Studio_NoDeviceInfo); return; }
            // Studio saves NEW projects under its own projectRoot, which need
            // not be this library's folder — say where, so the user can find it.
            var root = DashboardStudioLauncher.ResolveProjectRoot();
            if (!string.IsNullOrEmpty(root))
                SetStatus(string.Format(Strings.Studio_NewDashboardSavesTo, root));
        }

        /// <summary>
        /// The connected target's display descriptor, sourced from the ACTIVE
        /// sender's configJson state. Deliberately not
        /// <c>_plugin.WheelStateForDiagnostics</c>, which is hardcoded to the
        /// wheel sender and would seed a CM2 project with the wheel's hardware
        /// version.
        /// </summary>
        private IReadOnlyList<WheelDashboardDeviceInfo> ResolveIdealDeviceInfos()
        {
            var st = ActiveSender?.WheelState;
            if (st == null) return Array.Empty<WheelDashboardDeviceInfo>();
            foreach (var d in st.EnabledDashboards)
                if (d.IdealDeviceInfos.Count > 0) return d.IdealDeviceInfos;
            foreach (var d in st.DisabledDashboards)
                if (d.IdealDeviceInfos.Count > 0) return d.IdealDeviceInfos;
            // Nothing known: the caller launches Studio UNSEEDED rather than
            // falling back to the exe's built-in RS21-W08 literal, which
            // describes one specific wheel's display.
            return Array.Empty<WheelDashboardDeviceInfo>();
        }

        private void ApplyLaunchResult(DashboardStudioLauncher.LaunchResult r)
        {
            if (r.Outcome == DashboardStudioLauncher.LaunchOutcome.Started)
                _studioUsedThisSession = true;
            SetStatus(r.Outcome switch
            {
                DashboardStudioLauncher.LaunchOutcome.Started => Strings.Studio_Launched,
                DashboardStudioLauncher.LaunchOutcome.NotFound => Strings.Studio_NotInstalled,
                _ => string.Format(Strings.Studio_LaunchFailed, r.Error ?? ""),
            });
        }

        /// <summary>
        /// Pick up dashboards Studio wrote while the user was away, without
        /// hooking Process.Exited (which fires on a ThreadPool thread, may
        /// arrive after this control is unloaded, and misses a Studio the user
        /// opened outside our button).
        ///
        /// <para>Gated three ways so the cost is near zero: only after Studio
        /// was launched from here, only every 10th tick (~5 s), and only when a
        /// cheap directory-timestamp stamp actually changed. The stamp covers
        /// EVERY library folder: Studio saves a new dashboard into its own
        /// project root, not the custom folder.</para>
        /// </summary>
        private void MaybeRescanLibraryAfterStudio()
        {
            if (!_studioUsedThisSession || _plugin == null) return;
            if (++_studioRescanTick < 10) return;
            _studioRescanTick = 0;

            string stamp = ComputeLibraryStamp(_plugin.DashboardLibraryFolders());
            if (stamp.Length == 0 || stamp == _libraryFolderStamp) return;
            ReloadLibrary();
            SetStatus(string.Format(Strings.Studio_LibraryReloaded, _plugin.DashCache?.FolderProfileCount ?? 0));
        }

        /// <summary>
        /// Cheap change signal across every library folder: each root's own
        /// write time plus its newest immediate-subdirectory write time. Studio
        /// saves into &lt;root&gt;/&lt;Name&gt;/, so a re-save moves the
        /// subdirectory even when the root itself is untouched. Deliberately NOT
        /// recursive. Returns "" when nothing could be read, which suppresses
        /// the rescan.
        /// </summary>
        private static string ComputeLibraryStamp(IReadOnlyList<string> folders)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var f in folders)
            {
                string one = ComputeLibraryStamp(f);
                if (one.Length == 0) continue;
                sb.Append(one).Append('|');
            }
            return sb.ToString();
        }

        private static string ComputeLibraryStamp(string folder)
        {
            try
            {
                var root = new System.IO.DirectoryInfo(folder);
                if (!root.Exists) return "";
                long newest = root.LastWriteTimeUtc.Ticks;
                int count = 0;
                foreach (var sub in root.EnumerateDirectories())
                {
                    count++;
                    long t = sub.LastWriteTimeUtc.Ticks;
                    if (t > newest) newest = t;
                }
                return count + ":" + newest;
            }
            catch { return ""; }
        }

        // ── Upload ──────────────────────────────────────────────────────

        private void RowUpload_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not DashboardFileRow row) return;
            DashGrid.SelectedItem = row;
            // The coordinator drops a second attempt while one runs.
            if (row.CanUpload && ActiveSender?.IsUploadAttemptActive != true) StartUpload();
        }

        /// <summary>Mark the rows an upload would change something for: a copy the device
        /// already has is skipped by the upload itself.</summary>
        private void MarkUploads(List<DashboardFileRow> rows, TelemetrySender? ts)
        {
            var icon = (Geometry)FindResource(IsCm2Target ? "IconScreen" : "IconSteeringWheel");
            bool ready = ts != null && _plugin?.Data?.IsConnected == true;
            bool busy = ts?.IsUploadAttemptActive ?? false;
            foreach (var row in rows)
            {
                row.DeviceIcon = icon;
                row.CanShare = row.IsLocalFile || (row.CopyName != null && HasCopy(row.CopyName));
                if (row.CanShare) row.Size = SizeOf(row);
                if (!ready || row.IsNone || !row.OnPc || row.Enabling) continue;
                row.Outdated = row.OnDevice && !row.Disabled && DiffersFromDevice(row);
                row.CanUpload = !row.OnDevice || row.Disabled || row.Outdated;
                row.UploadBusy = busy;
            }
        }

        // Library content → its hashes, as the device would report it.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], string[]> s_deviceHashes =
            new System.Runtime.CompilerServices.ConditionalWeakTable<byte[], string[]>();

        /// <summary>Only for library files: a builtin is an older copy of a factory dashboard.
        /// Line endings don't count, copies of one dashboard are found with either.</summary>
        private bool DiffersFromDevice(DashboardFileRow row)
        {
            if (row.Hash.Length == 0 || row.FilePath.Length == 0) return false;
            var bytes = _plugin!.DashCache?.TryGetRawContent(row.CopyName!);
            if (bytes == null) return false;
            var hashes = s_deviceHashes.GetValue(bytes, b =>
            {
                var lf = b.Where(c => c != (byte)'\r').ToArray();
                var crlf = new List<byte>(b.Length);
                foreach (byte c in lf)
                {
                    if (c == (byte)'\n') crlf.Add((byte)'\r');
                    crlf.Add(c);
                }
                return new[] { b, lf, crlf.ToArray() }.Select(WheelUploadCoordinator.WireHash).ToArray();
            });
            return !hashes.Contains(row.Hash, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Upload the selected row. The bytes are read now, not when the row was picked:
        /// an edit saved since (Studio, PitHouse) must be what goes out, or it hash-matches
        /// the wheel's copy and is skipped.
        ///
        /// <para>Also how a disabled dashboard is enabled: it has no installed files, and
        /// the library-list declaration only triggers an install when a freshly staged
        /// bundle exists. PitHouse enables by re-sending the dashboard too.</para>
        /// </summary>
        private void StartUpload()
        {
            if (_plugin == null || Selected is not DashboardFileRow row) return;
            var ts = ActiveSender;
            if (ts == null)
            {
                SetStatus(Strings.Status_TelemetrySenderUnavailableInit);
                return;
            }

            byte[]? bytes;
            string? dir;
            if (row.IsLocalFile)
            {
                try { bytes = ReadLocalFile(row); }
                catch (Exception ex)
                {
                    SetStatus(string.Format(Strings.Dialog_ReadMzdashFailed, ex.Message));
                    return;
                }
                dir = Path.GetDirectoryName(row.FilePath);
            }
            else
            {
                string copy = row.CopyName ?? row.Name;
                bytes = DashboardLibraryResolver.ResolveBytes(_plugin.DashCache, _plugin.DashProfileStore, copy);
                // The folder is where its widget images are; none for downloads and builtins.
                dir = DashboardLibraryResolver.ResolveDirectory(_plugin.DashCache, copy);
            }
            if (bytes == null || bytes.Length == 0)
            {
                SetStatus(string.Format(Strings.Upload_CannotResolveBytes, row.Title));
                return;
            }

            if (!ts.TriggerManualUpload(bytes, row.Name, string.IsNullOrEmpty(dir) ? null : dir))
            {
                SetStatus(Strings.Upload_NotStarted);
                return;
            }
            _uploadQueuedHere = true;
            _uploadSeenActive = false;
            _lastUploadPct = 0;
            SetStatus(string.Format(Strings.Upload_Queued, row.Name), busy: true);
        }

        /// <summary>A file deleted since it was imported still yields what was picked.</summary>
        private byte[]? ReadLocalFile(DashboardFileRow row) =>
            File.Exists(row.FilePath) ? File.ReadAllBytes(row.FilePath)
            : row.FilePath == _localFilePath ? _localFileBytes : null;

        private void UploadCancel_Click(object sender, RoutedEventArgs e)
        {
            if (ActiveSender?.CancelUpload() == true) RefreshNow();
        }

        // An attempt started from this list, until its outcome is shown.
        private bool _uploadQueuedHere;
        // An attempt (this list's, the MCP server's or a connect-time one) seen running.
        private bool _uploadSeenActive;
        // Last in-flight percentage: UploadProgress reads 0 once the transfer ends.
        private int _lastUploadPct;

        private void RefreshUploadStatus(TelemetrySender? ts)
        {
            if (ts?.IsUploadAttemptActive == true)
            {
                if (!_uploadSeenActive) _lastUploadPct = 0;
                _uploadSeenActive = true;
                // Content sub-msgs emitted, NOT bytes_written/total: the wheel's
                // ready-ack can report the full size before any content went out
                // (bundle NS9G817J).
                if (ts.IsUploadInFlight) _lastUploadPct = (int)Math.Round(ts.UploadProgress * 100.0);
                string? progress = ts.IsUploadCancelRequested ? Strings.Upload_Cancelling
                    : ts.IsUploadInFlight ? string.Format(Strings.Upload_StatusUploading, _lastUploadPct)
                    : null;
                if (progress != null) SetStatus(progress, busy: true);
            }
            else if (_uploadSeenActive || (_uploadQueuedHere && ts?.UploadLastOutcome != null))
            {
                ShowUploadOutcome(ts);
                _uploadSeenActive = false;
                _uploadQueuedHere = false;
            }
        }

        private void ShowUploadOutcome(TelemetrySender? ts)
        {
            var outcome = ts?.UploadLastOutcome;
            string statusByte = (ts?.UploadLastStatusByte ?? 0).ToString("X2");
            uint total = ts?.UploadLastTotalSize ?? 0;
            if (outcome == WheelUploadCoordinator.UploadOutcome.SkippedHashMatch)
            {
                // The connect-time check skips on every connection; only report ours.
                if (_uploadQueuedHere) SetStatus(string.Format(Strings.Upload_AlreadyOnWheel, ts!.MzdashName));
            }
            else if (outcome == WheelUploadCoordinator.UploadOutcome.Cancelled)
                SetStatus(string.Format(Strings.Upload_Cancelled, _lastUploadPct));
            else if (outcome == WheelUploadCoordinator.UploadOutcome.Succeeded
                     || (total != 0 && ts!.UploadLastBytesWritten == total))
                SetStatus(Strings.Upload_Complete);
            else if (_uploadQueuedHere || _lastUploadPct > 0)
                SetStatus(string.Format(Strings.Upload_Stopped, _lastUploadPct, statusByte));
        }
    }
}
