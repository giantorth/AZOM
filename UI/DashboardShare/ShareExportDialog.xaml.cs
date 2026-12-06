using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
            if (SaveButton == null) return;
            SaveButton.IsEnabled = _draft.IsDashboard
                && _draft.MissingImages.Count == 0
                && !_rendering
                && RightsCheck.IsChecked == true
                && ShareBundleFormat.IsValidName(NameBox.Text.Trim());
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

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            var manifest = BuildManifest();
            ShareExportResult built;
            try { built = ShareExporter.Build(_draft, manifest, _catalog); }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Share: export of '{manifest.Name}' failed: {ex}");
                StatusText.Text = string.Format(Strings.Status_ShareSaveFailed, ex.Message);
                return;
            }
            var errors = built.Check.Problems.Where(p => p.IsError).ToList();
            if (errors.Count > 0)
            {
                ShowProblems(ShareUi.Problems(errors));
                return;
            }
            HideProblems();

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

            if (settings != null)
            {
                settings.ShareAuthorName = manifest.Author;
                settings.ShareLicense = manifest.License;
                settings.LastShareDirectory = Path.GetDirectoryName(dlg.FileName) ?? "";
                _plugin.SaveSettings();
            }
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
