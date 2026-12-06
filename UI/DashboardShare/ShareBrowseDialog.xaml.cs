using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Azom.Resources;
using Azom.Telemetry;

namespace Azom.UI.DashboardShare
{
    /// <summary>
    /// The shared-dashboard catalog: what's published, which of it fits the attached
    /// display, what's installed, and this PC's own submissions. Installing goes through
    /// the same import dialog as a file.
    /// </summary>
    public partial class ShareBrowseDialog : Window
    {
        private readonly AzomPlugin _plugin;
        private readonly Guid? _pageGuid;
        private readonly bool _cm2;
        private readonly TelemetrySender? _sender;
        private readonly Action<string, bool>? _onInstalled;
        private readonly string? _connected;
        private readonly ObservableCollection<EntryView> _items = new ObservableCollection<EntryView>();
        private readonly ICollectionView _view;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private CancellationTokenSource? _thumbs;
        private int _total;

        /// <param name="onInstalled">Called with the installed name and whether the user
        /// asked for an upload — the opening tab does the selecting and uploading.</param>
        internal ShareBrowseDialog(AzomPlugin plugin, Guid? pageGuid, bool cm2, TelemetrySender? sender,
            Action<string, bool>? onInstalled)
        {
            _plugin = plugin;
            _pageGuid = pageGuid;
            _cm2 = cm2;
            _sender = sender;
            _onInstalled = onInstalled;
            InitializeComponent();

            _connected = ShareDevice.ConnectedProductType(plugin, cm2);
            if (_connected != null)
            {
                FitsCheck.Content = string.Format(Strings.Check_ShareFitsDisplay, DashboardDisplayInfo.DisplayName(_connected));
                FitsCheck.Visibility = Visibility.Visible;
                FitsCheck.IsChecked = true;
            }

            EntryList.ItemsSource = _items;
            _view = CollectionViewSource.GetDefaultView(_items);
            _view.Filter = Matches;

            Loaded += async (_, _) =>
            {
                await LoadCatalogAsync();
                await RefreshSubmissionsAsync();
            };
            Closed += (_, _) => _cts.Cancel();
        }

        // ── catalog ──────────────────────────────────────────────────────

        private async Task LoadCatalogAsync()
        {
            RefreshButton.IsEnabled = false;
            StatusText.Text = Strings.Status_ShareCatalogLoading;
            ShareCallResult<ShareCatalog> r;
            try { r = await ShareService.CatalogAsync(_cts.Token); }
            catch (OperationCanceledException) { return; }
            finally { RefreshButton.IsEnabled = true; }

            if (!r.Ok)
            {
                MozaLog.Warn($"[AZOM] Share: catalog not loaded: {r.Error} {r.Status} {r.Detail}");
                StatusText.Text = string.Format(Strings.Status_ShareCatalogFailed, ShareUi.CallError(r));
                return;
            }

            var installed = InstalledVersions();
            var brushes = (Fit: Brush("GreenBrush"), Bad: Brush("AmberBrush"), Plain: Brush("TextBrush"));
            _items.Clear();
            foreach (var e in r.Value!.Entries)
                _items.Add(new EntryView(e, _connected, installed, ShareAccount.Owns(e.Id), brushes));
            _total = _items.Count;
            UpdateCount();
            StatusText.Text = r.Value.Stale ? Strings.Status_ShareCatalogStale : "";
            _thumbs?.Cancel();
            _thumbs = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            _ = LoadThumbnailsAsync(_items.ToList(), _thumbs.Token);
        }

        // One at a time: a catalog's worth of parallel downloads would only compete.
        private static async Task LoadThumbnailsAsync(List<EntryView> items, CancellationToken ct)
        {
            foreach (var v in items)
            {
                if (ct.IsCancellationRequested) return;
                if (v.Entry.Previews.Count == 0) continue;
                try
                {
                    var png = await ShareService.PreviewAsync(v.Entry.Id, v.Entry.Previews[0], ct);
                    v.Thumbnail = ShareUi.Preview(png);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { MozaLog.Debug($"[AZOM] Share: preview of {v.Entry.Id} not loaded: {ex.Message}"); }
            }
        }

        /// <summary>Installed catalog dashboards by id, from the sidecars imports write.</summary>
        private static Dictionary<string, int> InstalledVersions()
        {
            var map = new Dictionary<string, int>(StringComparer.Ordinal);
            try
            {
                string root = AzomPlugin.SharedDashboardsFolder;
                if (!Directory.Exists(root)) return map;
                foreach (var dir in Directory.GetDirectories(root))
                {
                    var s = ShareSidecar.Read(dir);
                    if (s == null || s.Id.Length == 0) continue;
                    if (!map.TryGetValue(s.Id, out var v) || s.Version > v) map[s.Id] = s.Version;
                }
            }
            catch (Exception ex) { MozaLog.Debug($"[AZOM] Share: installed scan failed: {ex.Message}"); }
            return map;
        }

        private bool Matches(object o)
        {
            if (!(o is EntryView v)) return false;
            if (FitsCheck.IsChecked == true && _connected != null
                && v.Fit != DisplayFit.Exact && v.Fit != DisplayFit.Compatible) return false;
            string q = SearchBox.Text.Trim();
            if (q.Length == 0) return true;
            var e = v.Entry;
            return Contains(e.Name, q) || Contains(e.Author, q) || Contains(e.Description, q) || e.Tags.Any(t => Contains(t, q));
        }

        private static bool Contains(string s, string q) => s.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0;

        private void Filter_Changed(object sender, RoutedEventArgs e)
        {
            if (_view == null) return;
            _view.Refresh();
            UpdateCount();
        }

        private void UpdateCount()
        {
            int shown = _view.Cast<object>().Count();
            CountText.Text = string.Format(Strings.Status_ShareCatalogCount, shown, _total);
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            await LoadCatalogAsync();
            await RefreshSubmissionsAsync();
        }

        // ── install / withdraw ───────────────────────────────────────────

        private async void Install_Click(object sender, RoutedEventArgs e)
        {
            if (!(((Button)sender).Tag is EntryView v)) return;
            v.Busy = true;
            StatusText.Text = string.Format(Strings.Status_ShareDownloading, v.Entry.Name);
            try
            {
                ShareCallResult<byte[]> r;
                try { r = await ShareService.DownloadBundleAsync(v.Entry, _cts.Token); }
                catch (OperationCanceledException) { return; }
                if (!r.Ok)
                {
                    MozaLog.Warn($"[AZOM] Share: download of {v.Entry.Id} failed: {r.Error} {r.Status} {r.Detail}");
                    StatusText.Text = string.Format(Strings.Status_ShareDownloadFailed, ShareUi.CallError(r));
                    return;
                }
                StatusText.Text = "";
                ShareReadResult read;
                try { read = ShareBundleFormat.Read(r.Value!, new PluginShareCatalog(_plugin.DashProfileStore)); }
                catch (Exception ex)
                {
                    StatusText.Text = string.Format(Strings.Status_ShareImportFailed, ex.Message);
                    return;
                }
                var dialog = new ShareImportDialog(_plugin, read, _pageGuid, _cm2, _sender) { Owner = this };
                HostBackdrop.Attach(dialog, this, "share import");
                if (dialog.ShowDialog() != true || dialog.InstalledName == null) return;

                StatusText.Text = string.Format(Strings.Status_ShareImported, dialog.InstalledName);
                var installed = InstalledVersions();
                foreach (var item in _items) item.SetInstalled(installed);
                _onInstalled?.Invoke(dialog.InstalledName, dialog.UploadRequested);
            }
            finally
            {
                v.Busy = false;
            }
        }

        private async void Withdraw_Click(object sender, RoutedEventArgs e)
        {
            if (!(((Button)sender).Tag is EntryView v)) return;
            string? token = ShareAccount.TokenFor(v.Entry.Id);
            if (token == null) return;
            if (MessageBox.Show(this, string.Format(Strings.Dialog_ShareWithdraw, v.Entry.Name), Strings.Title_ShareBrowse,
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            v.Busy = true;
            try
            {
                ShareCallResult<bool> r;
                try { r = await ShareService.WithdrawAsync(v.Entry.Id, token, _cts.Token); }
                catch (OperationCanceledException) { return; }
                StatusText.Text = r.Ok
                    ? string.Format(Strings.Status_ShareWithdrawn, v.Entry.Name)
                    : string.Format(Strings.Status_ShareWithdrawFailed, ShareUi.CallError(r));
                if (r.Ok) MozaLog.Info($"[AZOM] Share: withdrawal of {v.Entry.Id} requested");
            }
            finally
            {
                v.Busy = false;
            }
        }

        // ── this PC's submissions ────────────────────────────────────────

        /// <summary>Show the history, asking the service about anything still in flight.</summary>
        private async Task RefreshSubmissionsAsync()
        {
            ShowSubmissions();
            foreach (var s in ShareAccount.Submissions().Where(x => !x.Final))
            {
                try
                {
                    var r = await ShareService.StatusAsync(s.Sid, _cts.Token);
                    if (r.Ok) ShareAccount.Update(r.Value!);
                }
                catch (OperationCanceledException) { return; }
            }
            ShowSubmissions();
        }

        private void ShowSubmissions()
        {
            var rows = ShareAccount.Submissions().Select(s => new SubmissionView(s)).ToList();
            SubmissionList.ItemsSource = rows;
            SubmissionsPanel.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void RefreshSubmissions_Click(object sender, RoutedEventArgs e) => await RefreshSubmissionsAsync();

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        private Brush Brush(string key) => TryFindResource(key) as Brush ?? Brushes.Gray;

        // ── views ────────────────────────────────────────────────────────

        public sealed class EntryView : INotifyPropertyChanged
        {
            private readonly (Brush Fit, Brush Bad, Brush Plain) _brushes;
            private BitmapSource? _thumbnail;
            private bool _busy;
            private int? _installed;

            internal EntryView(ShareCatalogEntry entry, string? connected, IReadOnlyDictionary<string, int> installed,
                bool owned, (Brush Fit, Brush Bad, Brush Plain) brushes)
            {
                Entry = entry;
                _brushes = brushes;
                Fit = entry.FitFor(connected);
                DisplayText = Fit == DisplayFit.Exact || Fit == DisplayFit.Compatible ? ShareUi.Fit(connected, Fit)
                    : Fit == DisplayFit.Incompatible ? ShareUi.Display(entry) + " \u00B7 " + Strings.Share_FitIncompatible
                    : ShareUi.Display(entry);
                IsOwned = owned;
                SetInstalled(installed);
            }

            internal ShareCatalogEntry Entry { get; }
            internal DisplayFit Fit { get; }

            public string Name => Entry.Name;
            public string Meta
            {
                get
                {
                    var parts = new List<string>();
                    if (Entry.Author.Length > 0) parts.Add(Entry.Author);
                    parts.Add("v" + Entry.Version);
                    if (DateTime.TryParse(Entry.Updated, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var when))
                        parts.Add(when.ToLocalTime().ToString("d"));
                    parts.Add(Entry.License);
                    if (Entry.Tags.Count > 0) parts.Add(string.Join(", ", Entry.Tags));
                    return string.Join(" · ", parts);
                }
            }
            /// <summary>How it fits the attached display when it does; otherwise what it
            /// was made for.</summary>
            public string DisplayText { get; }
            public Brush DisplayBrush => Fit == DisplayFit.Exact || Fit == DisplayFit.Compatible ? _brushes.Fit
                : Fit == DisplayFit.Incompatible ? _brushes.Bad : _brushes.Plain;
            public string Description => Entry.Description;
            public bool IsOwned { get; }

            public BitmapSource? Thumbnail
            {
                get => _thumbnail;
                set { _thumbnail = value; Changed(nameof(Thumbnail)); }
            }

            public bool Busy
            {
                get => _busy;
                set { _busy = value; Changed(nameof(CanAct)); }
            }

            public bool CanAct => !_busy;

            public string ActionText => _installed == null ? Strings.Button_ShareInstall
                : _installed < Entry.Version ? Strings.Button_ShareUpdate
                : Strings.Button_ShareReinstall;

            public string InstalledText => _installed == null ? ""
                : _installed < Entry.Version ? string.Format(Strings.Share_UpdateAvailable, _installed, Entry.Version)
                : Strings.Share_Installed;

            internal void SetInstalled(IReadOnlyDictionary<string, int> installed)
            {
                _installed = installed.TryGetValue(Entry.Id, out var v) ? v : (int?)null;
                Changed(nameof(ActionText));
                Changed(nameof(InstalledText));
            }

            public event PropertyChangedEventHandler? PropertyChanged;
            private void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        public sealed class SubmissionView
        {
            internal SubmissionView(ShareSubmission s)
            {
                Name = s.Name;
                When = s.Submitted.ToLocalTime().ToString("g");
                StateText = ShareUi.State(s.State);
                Detail = ShareUi.SubmissionDetail(s);
            }

            public string Name { get; }
            public string When { get; }
            public string StateText { get; }
            public string Detail { get; }
        }
    }
}
