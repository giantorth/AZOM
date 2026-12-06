using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using Microsoft.Win32;
using Azom.Resources;

namespace Azom.UI.DashboardShare
{
    /// <summary>
    /// Export one dashboard as a <c>.azomdash</c>: the mzdash, its images and previews, and
    /// the channel mappings that differ from the catalog defaults. The file is read back
    /// through the importer's own checks before it is offered for saving.
    /// </summary>
    public partial class ShareExportDialog : Window
    {
        private readonly AzomPlugin _plugin;
        private readonly IShareCatalog _catalog;
        private readonly ShareExportDraft _draft;
        private readonly List<MappingRowView> _rows;
        private bool _rendering;
        private bool _publishing;

        internal ShareExportDialog(AzomPlugin plugin, ShareExportSource source, Guid? pageGuid, bool cm2)
        {
            _plugin = plugin;
            _catalog = new PluginShareCatalog(plugin.DashProfileStore);
            _draft = ShareExporter.Prepare(plugin, source, pageGuid, cm2, _catalog);
            _rows = _draft.Mappings.Select(r => new MappingRowView(r)).ToList();
            InitializeComponent();

            var settings = plugin.Settings;
            NameBox.Text = ShareExporter.SuggestName(source.Name);
            AuthorBox.Text = settings?.ShareAuthorName ?? "";
            foreach (var l in ShareBundleFormat.Licenses) LicenseCombo.Items.Add(l);
            string license = settings?.ShareLicense ?? "";
            LicenseCombo.SelectedItem = ShareBundleFormat.Licenses.Contains(license) ? license : ShareBundleFormat.DefaultLicense;

            DisplayText.Text = ShareUi.Display(_draft.Display);
            MappingGrid.ItemsSource = _rows;
            UpdateContents();

            if (!_draft.IsDashboard)
                ShowProblems(Strings.Share_Err_BadMzdash);
            else if (_draft.MissingImages.Count > 0)
                ShowProblems(string.Join(Environment.NewLine,
                    _draft.MissingImages.Select(f => string.Format(Strings.Share_Err_ImageMissing, f))));

            Loaded += async (_, _) =>
            {
                if (!_draft.IsDashboard) return;
                _rendering = true;
                StatusText.Text = Strings.Status_ShareRendering;
                UpdateSave();
                try { _draft.Previews = await ShareExporter.CollectPreviewsAsync(source, _draft.Display); }
                finally
                {
                    _rendering = false;
                    StatusText.Text = "";
                }
                PreviewImage.Source = ShareUi.Preview(_draft.Previews.FirstOrDefault());
                UpdateContents();
                UpdateSave();
            };
        }

        private void UpdateContents()
            => ContentsText.Text = _draft.IsDashboard
                ? ShareUi.Contents(ShareBundleFormat.CountNodes(_draft.Root!, out _), _draft.Images.Count, _draft.Previews.Count)
                : "—";

        private void Field_Changed(object sender, RoutedEventArgs e) => UpdateSave();

        private void UpdateSave()
        {
            if (SaveButton == null || PublishButton == null) return;
            bool ready = _draft.IsDashboard
                && _draft.MissingImages.Count == 0
                && !_rendering
                && !_publishing
                && RightsCheck.IsChecked == true
                && ShareBundleFormat.IsValidName(NameBox.Text.Trim());
            SaveButton.IsEnabled = ready;
            PublishButton.IsEnabled = ready;
        }

        private ShareManifest BuildManifest()
        {
            var tags = TagsBox.Text.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(ShareBundleFormat.NormalizeTag)
                .Where(t => t.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .Take(ShareBundleFormat.MaxTags)
                .ToList();
            var manifest = new ShareManifest
            {
                Name = NameBox.Text.Trim(),
                Author = AuthorBox.Text.Trim(),
                Description = DescriptionBox.Text.Trim(),
                Tags = tags,
                License = LicenseCombo.SelectedItem as string ?? ShareBundleFormat.DefaultLicense,
            };
            foreach (var r in _rows.Where(r => r.Include && r.CanInclude))
                manifest.Mappings[r.Row.Url] = r.Row.Value;
            return manifest;
        }

        /// <summary>The file, read back through the importer's checks; null (with the
        /// problems shown) when it doesn't pass.</summary>
        private ShareExportResult? BuildChecked(ShareManifest manifest)
        {
            ShareExportResult built;
            try { built = ShareExporter.Build(_draft, manifest, _catalog); }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Share: export of '{manifest.Name}' failed: {ex}");
                StatusText.Text = string.Format(Strings.Status_ShareSaveFailed, ex.Message);
                return null;
            }
            var errors = built.Check.Problems.Where(p => p.IsError).ToList();
            if (errors.Count > 0)
            {
                ShowProblems(ShareUi.Problems(errors));
                return null;
            }
            HideProblems();
            return built;
        }

        private void RememberAuthor(ShareManifest manifest)
        {
            var settings = _plugin.Settings;
            if (settings == null) return;
            settings.ShareAuthorName = manifest.Author;
            settings.ShareLicense = manifest.License;
            _plugin.SaveSettings();
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            var manifest = BuildManifest();
            var built = BuildChecked(manifest);
            if (built == null) return;

            var settings = _plugin.Settings;
            var dlg = new SaveFileDialog
            {
                Filter = Strings.FileFilter_ShareBundle,
                FileName = manifest.Name + ShareBundleFormat.Extension,
                DefaultExt = ShareBundleFormat.Extension,
                AddExtension = true,
            };
            string lastDir = settings?.LastShareDirectory ?? "";
            if (lastDir.Length > 0 && Directory.Exists(lastDir)) dlg.InitialDirectory = lastDir;
            if (dlg.ShowDialog(this) != true) return;

            try
            {
                File.WriteAllBytes(dlg.FileName, built.Bytes);
            }
            catch (Exception ex)
            {
                StatusText.Text = string.Format(Strings.Status_ShareSaveFailed, ex.Message);
                return;
            }
            StatusText.Text = string.Format(Strings.Status_ShareSaved, dlg.FileName);
            MozaLog.Info($"[AZOM] Share: exported '{manifest.Name}' ({built.Bytes.Length} bytes, " +
                         $"{manifest.Mappings.Count} mappings) to {dlg.FileName}");

            if (settings != null) settings.LastShareDirectory = Path.GetDirectoryName(dlg.FileName) ?? "";
            RememberAuthor(manifest);
        }

        /// <summary>
        /// Submit to the catalog. A dashboard installed from the catalog, or published from
        /// this PC before under the same name, goes in as a new version of that entry when
        /// this PC holds its owner token; anything else is a new dashboard. Every
        /// submission is reviewed before it is listed.
        /// </summary>
        private async void Publish_Click(object sender, RoutedEventArgs e)
        {
            var manifest = BuildManifest();
            string? sidecarId = string.IsNullOrEmpty(_draft.Source.SourceDir)
                ? null : ShareSidecar.Read(_draft.Source.SourceDir!)?.Id;
            string? updateOf = ShareAccount.UpdateTargetFor(manifest.Name, sidecarId);
            if (updateOf != null) manifest.Id = updateOf;

            var built = BuildChecked(manifest);
            if (built == null) return;

            string question = updateOf != null
                ? string.Format(Strings.Dialog_SharePublishUpdate, manifest.Name)
                : string.Format(Strings.Dialog_SharePublishNew, manifest.Name);
            if (MessageBox.Show(this, question, Strings.Title_SharePublish, MessageBoxButton.OKCancel,
                    MessageBoxImage.Question) != MessageBoxResult.OK) return;

            _publishing = true;
            UpdateSave();
            StatusText.Text = Strings.Status_SharePublishing;
            ShareCallResult<SubmitReceipt> r;
            try
            {
                r = await ShareService.SubmitAsync(built.Bytes, updateOf,
                    updateOf != null ? ShareAccount.TokenFor(updateOf) : null, CancellationToken.None);
            }
            finally
            {
                _publishing = false;
                UpdateSave();
            }
            if (!r.Ok)
            {
                MozaLog.Warn($"[AZOM] Share: publish of '{manifest.Name}' failed: {r.Error} {r.Status} {r.Detail}");
                StatusText.Text = string.Format(Strings.Status_SharePublishFailed, ShareUi.CallError(r));
                return;
            }

            var receipt = r.Value!;
            if (receipt.OwnerToken != null) ShareAccount.Remember(receipt.Id, receipt.OwnerToken);
            ShareAccount.AddSubmission(new ShareSubmission
            {
                Sid = receipt.Sid, Id = receipt.Id, Name = manifest.Name,
                Submitted = DateTime.UtcNow, State = receipt.State,
            });
            MozaLog.Info($"[AZOM] Share: submitted '{manifest.Name}' as {receipt.Sid} " +
                         $"({(updateOf != null ? "update of " + updateOf : "new " + receipt.Id)}, {built.Bytes.Length} bytes)");
            StatusText.Text = Strings.Status_SharePublished;
            RememberAuthor(manifest);
        }

        private void ShowProblems(string text)
        {
            ProblemsText.Text = text;
            ProblemsText.Visibility = Visibility.Visible;
        }

        private void HideProblems() => ProblemsText.Visibility = Visibility.Collapsed;

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        /// <summary>Grid row: the mapping plus its localized columns.</summary>
        public sealed class MappingRowView
        {
            internal MappingRowView(ShareMappingRow row)
            {
                Row = row;
                Include = row.Include;
            }

            internal ShareMappingRow Row { get; }
            public bool Include { get; set; }
            public bool CanInclude => Row.CanInclude;
            public string Channel => Row.Channel;
            public string Value => Row.Value;
            public string From => Row.FromDashboard ? Strings.Share_FromDashboard : Strings.Share_FromDefaults;
            public string Blocked => Row.Rejection is MappingRejection why ? ShareUi.Rejection(why, Row.RejectionDetail) : "";
        }
    }
}
