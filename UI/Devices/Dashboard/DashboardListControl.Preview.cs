using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Azom.Resources;
using Azom.UI;

namespace Azom.Devices.Ui
{
    // The selected dashboard's preview, and its page kept in step with the screen's.
    public partial class DashboardListControl
    {
        private string _previewKey = "";
        // The previewed dashboard's name on the device; null when it isn't there.
        private string? _previewDeviceName;
        // DashCache hands back the same array until the dashboard changes, so a
        // reference compare spots a re-download/re-scan without re-hashing.
        private byte[]? _previewCacheRef;
        // Source file write stamp: an edit saved to disk (Studio, PitHouse)
        // leaves the library snapshot unchanged until a rescan.
        private string _previewStamp = "";
        private int _previewRequest;
        // A Studio render started here is still running.
        private bool _previewRendering;
        private bool _previewKeyValid;
        // Folders searched for the selected dashboard when this PC has no copy of it;
        // null when it has (or nothing is selected).
        private string? _previewMissingFrom;

        private void DashboardPreview_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (e.ClickCount != 2) return;
            e.Handled = true;
            UpdateDashboardPreview(force: true);
        }

        /// <summary>Show the selected dashboard's preview when the selection, or its file,
        /// changed since the last call.</summary>
        private void UpdateDashboardPreview(bool force = false)
        {
            if (_plugin == null) return;
            // FSR1/CM1 show built-in pages with no mzdash behind them.
            if (!IsMzdashSurface)
            {
                if (_previewKeyValid)
                {
                    _previewKeyValid = false;
                    _previewRequest++;
                }
                DashboardPreviewPanel.Visibility = Visibility.Collapsed;
                return;
            }

            var row = Selected is DashboardFileRow r && !r.IsNone ? r : null;
            string key = row?.Key ?? "";
            string stamp = FileStamp(row?.FilePath);
            byte[]? cached = row?.CopyName != null ? _plugin.DashCache?.TryGetRawContent(row.CopyName) : null;
            _previewDeviceName = row?.OnDevice == true ? row.Name : null;
            if (!force && _previewKeyValid && key == _previewKey && ReferenceEquals(cached, _previewCacheRef)
                && stamp == _previewStamp) return;
            if (key != _previewKey)
            {
                _previewPage = 0;
                _previewPagePending = false;
                _previewPageFollowed = -1;
            }
            _previewKeyValid = true;
            _previewKey = key;
            _previewCacheRef = cached;
            _previewStamp = stamp;
            _previewMissingFrom = null;
            int request = ++_previewRequest;
            DashboardPreviewPanel.Visibility = Visibility.Visible;

            byte[]? bytes = null;
            string sourceDir = "";
            if (row != null)
            {
                try
                {
                    if (row.FilePath.Length > 0) sourceDir = System.IO.Path.GetDirectoryName(row.FilePath) ?? "";
                    bytes = stamp.Length > 0 ? System.IO.File.ReadAllBytes(row.FilePath)
                        : row.IsLocalFile ? ReadLocalFile(row)
                        : row.CopyName == null ? null
                        : cached ?? DashboardLibraryResolver.ResolveBytes(_plugin.DashCache, _plugin.DashProfileStore, row.CopyName);
                }
                catch (System.IO.IOException ex)
                {
                    // Likely mid-save: retry next tick.
                    MozaLog.DebugIfChanged("dash-preview-read", $"[AZOM] Dashboard preview: cannot read '{row.Name}': {ex.Message}");
                    _previewKeyValid = false;
                    return;
                }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM] Dashboard preview: cannot read '{row.Name}': {ex.Message}");
                }
            }

            if (row == null || bytes == null)
            {
                if (row != null)
                    _previewMissingFrom = row.IsLocalFile ? ScreenPath(sourceDir)
                        : string.Join("; ", _plugin.DashboardLibraryFolders().Select(ScreenPath));
                if (string.IsNullOrEmpty(_previewMissingFrom)) _previewMissingFrom = null;
                ShowPreview(null);
                return;
            }

            // One Studio run at a time: rows passed over while browsing are never rendered.
            var done = DashboardPreviewRenderer.TryGetRendered(bytes);
            if (_previewRendering && (force || done == null))
            {
                _previewKeyValid = false;
                ShowPreviewRendering();
                return;
            }

            bool available = DashboardPreviewRenderer.IsAvailable;
            var render = done != null && !force ? Task.FromResult(done)
                : available ? DashboardPreviewRenderer.GetOrRenderAsync(row.Name, bytes, sourceDir, force)
                : Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            bool started = !render.IsCompleted;
            if (started)
            {
                _previewRendering = true;
                ShowPreviewRendering();
            }
            render.ContinueWith(t => LoadPreviewImages(t.Result.Count > 0 ? t.Result
                    : DashboardPreviewRenderer.StoredPages(sourceDir)), TaskScheduler.Default)
                .ContinueWith(t =>
                {
                    if (started) _previewRendering = false;
                    if (request == _previewRequest) ShowPreview(t.IsFaulted ? null : t.Result);
                    else UpdateDashboardPreview();
                }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void ShowPreviewRendering()
        {
            _previewPages = Array.Empty<ImageSource>();
            ShowPreviewPage();
            SetPreviewPlaceholder(Strings.Status_RenderingPreview);
        }

        private IReadOnlyList<ImageSource> _previewPages = Array.Empty<ImageSource>();
        private int _previewPage;

        private void ShowPreview(IReadOnlyList<ImageSource>? images)
        {
            _previewPages = images ?? Array.Empty<ImageSource>();
            // Stay on the same page across a re-render of the same dashboard.
            if (_previewPage >= _previewPages.Count) _previewPage = 0;
            SetPreviewPlaceholder(_previewPages.Count > 0 ? null
                : _previewMissingFrom != null ? string.Format(Strings.Status_PreviewDashboardNotFoundFmt, _previewMissingFrom)
                : Strings.Status_PreviewUnavailable);
            ShowPreviewPage();
        }

        private void SetPreviewPlaceholder(string? text)
        {
            DashboardPreviewStatus.Text = text ?? "";
            DashboardPreviewPlaceholder.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ShowPreviewPage()
        {
            int count = _previewPages.Count;
            DashboardPreviewImage.Source = count > 0 ? _previewPages[_previewPage] : null;
            DashboardPreviewPageLabel.Text = count > 0 ? $"{_previewPage + 1} / {count}" : "";
            DashboardPreviewPrevBtn.IsEnabled = count > 1;
            DashboardPreviewNextBtn.IsEnabled = count > 1;
        }

        private void DashboardPreviewPrev_Click(object sender, RoutedEventArgs e) => StepPreviewPage(-1);

        private void DashboardPreviewNext_Click(object sender, RoutedEventArgs e) => StepPreviewPage(+1);

        private void StepPreviewPage(int delta)
        {
            int count = _previewPages.Count;
            if (count < 2) return;
            _previewPage = ((_previewPage + delta) % count + count) % count;
            ShowPreviewPage();
            _previewPagePending = true;
            SyncPreviewPage();
        }

        // A page picked here that the screen doesn't show yet: a click inside the
        // post-switch cooldown goes out on a later tick.
        private bool _previewPagePending;
        // Last page followed from the screen; -1 = the selected dashboard isn't on it.
        private int _previewPageFollowed = -1;

        /// <summary>Keep the preview and the screen on the same page while the screen
        /// shows the selected dashboard.</summary>
        private void SyncPreviewPage()
        {
            var sender = ActiveSender;
            var list = sender?.WheelState?.ConfigJsonList;
            int slot = sender?.ShowingSlot ?? -1;
            if (!IsMzdashSurface || sender == null || !sender.IsActive
                || list == null || slot < 0 || slot >= list.Count
                || _previewDeviceName == null
                || !string.Equals(list[slot], _previewDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                _previewPagePending = false;
                _previewPageFollowed = -1;
                return;
            }
            if (_previewPages.Count == 0) return;

            if (_previewPagePending)
            {
                if (_previewPage != sender.ShowingPage
                    && !_plugin!.DashboardBindingCoordinator.SwitchDashboardPage(sender, _previewPage))
                    return;
                _previewPagePending = false;
                _previewPageFollowed = _previewPage;
                return;
            }

            int showing = sender.ShowingPage;
            if (showing == _previewPageFollowed || showing >= _previewPages.Count) return;
            _previewPageFollowed = showing;
            _previewPage = showing;
            ShowPreviewPage();
        }

        /// <summary>Path + write time + size, or "" when there is no readable file.</summary>
        private static string FileStamp(string? path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            try
            {
                var fi = new System.IO.FileInfo(path);
                return fi.Exists ? $"{fi.FullName}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}" : "";
            }
            catch { return ""; }
        }

        // Decoded from memory and frozen so the PNGs stay unlocked for re-render/prune.
        private static IReadOnlyList<ImageSource> LoadPreviewImages(IReadOnlyList<string> paths)
        {
            var list = new List<ImageSource>(paths.Count);
            foreach (var p in paths)
            {
                try
                {
                    var bmp = new System.Windows.Media.Imaging.BitmapImage();
                    using (var ms = new System.IO.MemoryStream(System.IO.File.ReadAllBytes(p)))
                    {
                        bmp.BeginInit();
                        bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                        bmp.StreamSource = ms;
                        bmp.EndInit();
                    }
                    bmp.Freeze();
                    list.Add(bmp);
                }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM] Dashboard preview: cannot load {p}: {ex.Message}");
                }
            }
            return list;
        }
    }
}
