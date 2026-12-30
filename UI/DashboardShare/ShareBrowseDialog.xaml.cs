using System;
using System.Collections;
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
        private readonly ListCollectionView _view;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private CancellationTokenSource? _thumbs;
        private Dictionary<string, ShareStats>? _stats;
        private HashSet<string>? _published;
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
            _view = (ListCollectionView)CollectionViewSource.GetDefaultView(_items);
            _view.Filter = Matches;
            _view.CustomSort = new EntryOrder((ShareSort)SortCombo.SelectedIndex);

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
            var stats = ShareService.StatsAsync(_cts.Token);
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
            var liked = ShareAccount.Liked();
            var brushes = (Fit: Brush("GreenBrush"), Bad: Brush("AmberBrush"), Plain: Brush("TextBrush"));
            _items.Clear();
            foreach (var e in r.Value!.Entries)
            {
                var v = new EntryView(e, _connected, installed, brushes) { Liked = liked.Contains(e.Id) };
                v.SetStats(_stats);
                _items.Add(v);
            }
            _total = _items.Count;
            _published = r.Value.Stale ? null : new HashSet<string>(r.Value.Entries.Select(e => e.Id), StringComparer.Ordinal);
            UpdateCount();
            StatusText.Text = r.Value.Stale ? Strings.Status_ShareCatalogStale : "";
            _thumbs?.Cancel();
            _thumbs = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            _ = LoadThumbnailsAsync(_items.ToList(), _thumbs.Token);
            await RefreshInstalledAsync();
            await ShowStatsAsync(stats);
        }

        // The list doesn't wait for the counts, and works without them.
        private async Task ShowStatsAsync(Task<ShareCallResult<Dictionary<string, ShareStats>>> pending)
        {
            ShareCallResult<Dictionary<string, ShareStats>> r;
            try { r = await pending; }
            catch (OperationCanceledException) { return; }
            if (!r.Ok)
            {
                MozaLog.Warn($"[AZOM] Share: counts not loaded: {r.Error} {r.Status} {r.Detail}");
                return;
            }
            _stats = r.Value;
            foreach (var v in _items) v.SetStats(_stats);
            _view.Refresh();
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

        /// <summary>Installs from the catalog, plus library dashboards that are a published one:
        /// same content, or submitted from this PC (and maybe edited since).</summary>
        private async Task RefreshInstalledAsync()
        {
            var items = _items.ToList();
            var map = await Task.Run(() =>
            {
                var installed = InstalledVersions();
                void Have(string id, int version)
                {
                    if (!installed.TryGetValue(id, out var v) || version > v) installed[id] = version;
                }
                var local = LibraryFingerprints();
                var prints = new HashSet<string>(local.Values, StringComparer.Ordinal);
                foreach (var v in items)
                    if (prints.Contains(v.Entry.Fingerprint)) Have(v.Entry.Id, v.Entry.Version);
                foreach (var s in ShareAccount.Submissions())
                    if (s.State == "published" && s.Version.HasValue && local.ContainsKey(s.LocalName ?? s.Name))
                        Have(s.Id, s.Version.Value);
                return installed;
            });
            foreach (var v in items) v.SetInstalled(map);
        }

        /// <summary>Library name → content fingerprint. Embedded builtins are left out.</summary>
        private Dictionary<string, string> LibraryFingerprints()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var cache = _plugin.DashCache;
            if (cache == null) return map;
            var catalog = new PluginShareCatalog(_plugin.DashProfileStore);
            foreach (var name in cache.CachedNames)
            {
                try
                {
                    var source = ShareExporter.FromLibrary(cache, name);
                    if (source == null) continue;
                    string text = ShareBundleFormat.DecodeText(source.Mzdash);
                    map[name] = ShareFingerprint.Compute(text, catalog.ReferencedImages(text).Select(i => i.Hex)) ?? "";
                }
                catch (Exception ex) { MozaLog.Debug($"[AZOM] Share: '{name}' not compared with the catalog: {ex.Message}"); }
            }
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

        private void Expand_Click(object sender, RoutedEventArgs e)
        {
            if (((Button)sender).Tag is EntryView v) v.Expanded = !v.Expanded;
        }

        /// <summary>Offer to expand only a description that doesn't fit at this width.</summary>
        private void Description_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            var shown = (TextBlock)sender;
            if (!(shown.DataContext is EntryView v) || !e.WidthChanged) return;
            var full = new TextBlock
            {
                Text = shown.Text, TextWrapping = shown.TextWrapping, FontFamily = shown.FontFamily, FontSize = shown.FontSize,
                FontWeight = shown.FontWeight, FontStyle = shown.FontStyle, FontStretch = shown.FontStretch,
                LineHeight = shown.LineHeight,
            };
            TextOptions.SetTextFormattingMode(full, TextOptions.GetTextFormattingMode(shown));
            full.Measure(new Size(shown.ActualWidth, double.PositiveInfinity));
            v.CanExpand = full.DesiredSize.Height > EntryView.CollapsedDescriptionHeight + 1;
        }

        private void Sort_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_view == null) return;
            _view.CustomSort = new EntryOrder((ShareSort)SortCombo.SelectedIndex);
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
                await RefreshInstalledAsync();
                _onInstalled?.Invoke(dialog.InstalledName, dialog.UploadRequested);
            }
            finally
            {
                v.Busy = false;
            }
        }

        private async void Like_Click(object sender, RoutedEventArgs e)
        {
            if (!(((Button)sender).Tag is EntryView v)) return;
            bool like = !v.Liked;
            v.LikeBusy = true;
            try
            {
                var r = await ShareService.LikeAsync(v.Entry.Id, like, ShareAccount.VoterToken(), _cts.Token);
                if (!r.Ok)
                {
                    MozaLog.Warn($"[AZOM] Share: like of {v.Entry.Id} failed: {r.Error} {r.Status} {r.Detail}");
                    StatusText.Text = string.Format(Strings.Status_ShareLikeFailed, ShareUi.CallError(r));
                    return;
                }
                ShareAccount.SetLiked(v.Entry.Id, like);
                v.Liked = like;
                v.Likes = r.Value;
                StatusText.Text = "";
            }
            catch (OperationCanceledException) { /* window closed */ }
            catch (Exception ex)
            {
                // share-account.json not writable, or DPAPI unavailable.
                MozaLog.Warn($"[AZOM] Share: like of {v.Entry.Id} not saved: {ex.Message}");
                StatusText.Text = string.Format(Strings.Status_ShareLikeFailed, ex.Message);
            }
            finally
            {
                v.LikeBusy = false;
            }
        }

        private async void Withdraw_Click(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            if (!(button.Tag is SubmissionView v)) return;
            string id = v.Id, name = v.Name;
            string? token = ShareAccount.TokenFor(id);
            if (token == null) return;
            if (MessageBox.Show(this, string.Format(Strings.Dialog_ShareWithdraw, name), Strings.Title_ShareBrowse,
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            button.IsEnabled = false;
            try
            {
                ShareCallResult<bool> r;
                try { r = await ShareService.WithdrawAsync(id, token, _cts.Token); }
                catch (OperationCanceledException) { return; }
                StatusText.Text = r.Ok
                    ? string.Format(Strings.Status_ShareWithdrawn, name)
                    : string.Format(Strings.Status_ShareWithdrawFailed, ShareUi.CallError(r));
                if (!r.Ok) return;
                MozaLog.Info($"[AZOM] Share: withdrawal of {id} requested");
                ShareAccount.MarkWithdrawn(id, "withdrawing");
                ShowSubmissions();
            }
            finally
            {
                button.IsEnabled = true;
            }
        }

        // ── this PC's submissions ────────────────────────────────────────

        /// <summary>Show the history, asking the service about anything still in flight.</summary>
        private async Task RefreshSubmissionsAsync()
        {
            ShowSubmissions();
            RefreshSubmissionsButton.IsEnabled = false;
            try
            {
                var open = ShareAccount.CurrentSubmissions().Where(s => !s.Final).ToList();
                var answers = await Task.WhenAll(open.Select(s => ShareService.StatusAsync(s.Sid, _cts.Token)));
                for (int i = 0; i < open.Count; i++)
                {
                    if (answers[i].Ok) ShareAccount.Update(answers[i].Value!);
                    // The service forgets a submission after 180 days; then the catalog tells.
                    else if (answers[i].Error == ShareCallError.NotFound && _published?.Contains(open[i].Id) == false)
                        ShareAccount.MarkWithdrawn(open[i].Id, "withdrawn");
                }
            }
            catch (OperationCanceledException) { return; }
            finally { RefreshSubmissionsButton.IsEnabled = true; }
            ShowSubmissions();
        }

        private void ShowSubmissions()
        {
            var rows = ShareAccount.CurrentSubmissions()
                .Select(s => new SubmissionView(s, ShareAccount.Owns(s.Id), Brush(StateBrushKey(s.State)))).ToList();
            var withdrawn = rows.Where(r => r.Withdrawn).ToList();
            SubmissionList.ItemsSource = rows.Where(r => !r.Withdrawn).ToList();
            WithdrawnList.ItemsSource = withdrawn;
            WithdrawnPanel.Visibility = withdrawn.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            NoSubmissionsText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private static string StateBrushKey(string state)
        {
            switch (state)
            {
                case "published": return "GreenBrush";
                case "rejected":
                case "failed": return "RedBrush";
                case "withdrawn": return "TextFaintBrush";
                default: return "AmberBrush";
            }
        }

        private async void RefreshSubmissions_Click(object sender, RoutedEventArgs e) => await RefreshSubmissionsAsync();

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        private Brush Brush(string key) => TryFindResource(key) as Brush ?? Brushes.Gray;

        // ── views ────────────────────────────────────────────────────────

        /// <summary>In the order of the sort box's items.</summary>
        private enum ShareSort { Newest, Name, Downloads, Likes }

        /// <summary>Ties, and counts that didn't load, fall back to newest first.</summary>
        private sealed class EntryOrder : IComparer
        {
            private readonly ShareSort _by;
            public EntryOrder(ShareSort by) => _by = by;

            public int Compare(object? x, object? y)
            {
                var a = (EntryView)x!;
                var b = (EntryView)y!;
                int c = _by switch
                {
                    ShareSort.Name => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase),
                    ShareSort.Downloads => Nullable.Compare(b.Downloads, a.Downloads),
                    ShareSort.Likes => Nullable.Compare(b.Likes, a.Likes),
                    _ => 0,
                };
                if (c == 0) c = Nullable.Compare(b.Updated, a.Updated);
                return c != 0 ? c : string.CompareOrdinal(a.Entry.Id, b.Entry.Id);
            }
        }

        public sealed class EntryView : INotifyPropertyChanged
        {
            private readonly (Brush Fit, Brush Bad, Brush Plain) _brushes;
            private BitmapSource? _thumbnail;
            private bool _busy;
            private bool _liked;
            private bool _likeBusy;
            private int? _likes;
            private int? _installed;

            internal EntryView(ShareCatalogEntry entry, string? connected, IReadOnlyDictionary<string, int> installed,
                (Brush Fit, Brush Bad, Brush Plain) brushes)
            {
                Entry = entry;
                _brushes = brushes;
                Fit = entry.FitFor(connected);
                // The display's own shape, so the preview fills its frame.
                double w = entry.Width > 0 ? entry.Width : ThumbMaxWidth, h = entry.Height > 0 ? entry.Height : ThumbMaxHeight;
                double scale = Math.Min(ThumbMaxWidth / w, ThumbMaxHeight / h);
                ThumbWidth = Math.Round(w * scale);
                ThumbHeight = Math.Round(h * scale);
                DisplayText = Fit == DisplayFit.Exact || Fit == DisplayFit.Compatible ? ShareUi.Fit(connected, Fit)
                    : Fit == DisplayFit.Incompatible ? ShareUi.Display(entry) + " \u00B7 " + Strings.Share_FitIncompatible
                    : ShareUi.Display(entry);
                if (DateTime.TryParse(entry.Updated, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var when))
                    Updated = when;
                SetInstalled(installed);
            }

            internal ShareCatalogEntry Entry { get; }
            internal DisplayFit Fit { get; }

            internal DateTime? Updated { get; }

            public string Name => Entry.Name;
            public string Meta
            {
                get
                {
                    var parts = new List<string>();
                    if (Entry.Author.Length > 0) parts.Add(Entry.Author);
                    parts.Add("v" + Entry.Version);
                    if (Updated.HasValue) parts.Add(Updated.Value.ToLocalTime().ToString("d"));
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

            internal const double CollapsedDescriptionHeight = 36;
            private bool _expanded;
            private bool _canExpand;

            public bool Expanded
            {
                get => _expanded;
                set { _expanded = value; Changed(nameof(DescriptionMaxHeight)); Changed(nameof(ExpandText)); }
            }

            public bool CanExpand
            {
                get => _canExpand;
                set { _canExpand = value; Changed(nameof(CanExpand)); }
            }

            public double DescriptionMaxHeight => _expanded ? double.PositiveInfinity : CollapsedDescriptionHeight;
            public string ExpandText => _expanded ? Strings.Button_ShareLess : Strings.Button_ShareMore;

            private const double ThumbMaxWidth = 240, ThumbMaxHeight = 136;
            public double ThumbWidth { get; }
            public double ThumbHeight { get; }

            public BitmapSource? Thumbnail
            {
                get => _thumbnail;
                set { _thumbnail = value; Changed(nameof(Thumbnail)); }
            }

            public bool Liked
            {
                get => _liked;
                set { _liked = value; Changed(nameof(Liked)); Changed(nameof(LikeAction)); }
            }

            public string LikeAction => _liked ? Strings.Button_ShareUnlike : Strings.Button_ShareLike;

            /// <summary>Null until the counts have loaded.</summary>
            public int? Likes
            {
                get => _likes;
                set { _likes = value; Changed(nameof(Likes)); }
            }

            public int? Downloads { get; private set; }
            public bool HasDownloads => Downloads.HasValue;

            public bool LikeBusy
            {
                get => _likeBusy;
                set { _likeBusy = value; Changed(nameof(CanLike)); }
            }

            public bool CanLike => !_likeBusy;

            internal void SetStats(IReadOnlyDictionary<string, ShareStats>? stats)
            {
                if (stats == null) return;
                stats.TryGetValue(Entry.Id, out var s);
                Likes = s.Likes;
                Downloads = s.Downloads;
                Changed(nameof(Downloads));
                Changed(nameof(HasDownloads));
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
            internal SubmissionView(ShareSubmission s, bool owned, Brush stateBrush)
            {
                Id = s.Id;
                Withdrawn = s.State == "withdrawn";
                CanWithdraw = owned && s.State == "published";
                StateBrush = stateBrush;
                Name = s.Name;
                When = s.Submitted.ToLocalTime().ToString("g");
                StateText = ShareUi.State(s.State);
                Detail = ShareUi.SubmissionDetail(s);
            }

            internal string Id { get; }
            internal bool Withdrawn { get; }
            public bool CanWithdraw { get; }
            public Brush StateBrush { get; }
            public bool HasDetail => Detail.Length > 0;
            public string Name { get; }
            public string When { get; }
            public string StateText { get; }
            public string Detail { get; }
        }
    }
}
