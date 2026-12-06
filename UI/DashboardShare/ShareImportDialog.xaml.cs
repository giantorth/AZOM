using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using Azom.Resources;
using Azom.Telemetry;

namespace Azom.UI.DashboardShare
{
    /// <summary>
    /// Shows a validated <c>.azomdash</c> — what it is, which displays it fits, the mappings
    /// it brings and what they need — and installs it under a name that doesn't silently
    /// take over another dashboard.
    /// </summary>
    public partial class ShareImportDialog : Window
    {
        private readonly AzomPlugin _plugin;
        private readonly ShareReadResult _read;
        private readonly Guid? _pageGuid;
        private readonly TelemetrySender? _sender;
        private ShareNameClash _clash;
        private ShareSidecar? _previous;

        /// <summary>The name it was installed under, once the dialog returns true.</summary>
        public string? InstalledName { get; private set; }
        /// <summary>The user asked for an upload right after the install.</summary>
        public bool UploadRequested { get; private set; }

        internal ShareImportDialog(AzomPlugin plugin, ShareReadResult read, Guid? pageGuid, bool cm2,
            TelemetrySender? sender)
        {
            _plugin = plugin;
            _read = read;
            _pageGuid = pageGuid;
            _sender = sender;
            InitializeComponent();

            var bundle = read.Bundle;
            if (bundle == null)
            {
                NameBox.IsEnabled = false;
                UploadCheck.IsEnabled = false;
                ShowProblems(ShareUi.Problems(read.Problems));
                return;
            }

            var m = bundle.Manifest;
            NameBox.Text = m.Name;
            AuthorText.Text = m.Author.Length > 0 ? m.Author : "—";
            LicenseText.Text = m.License;
            DescriptionText.Text = m.Description.Length > 0 ? m.Description : "—";
            DescriptionText.ToolTip = m.Description.Length > 0 ? m.Description : null;
            DisplayText.Text = ShareUi.Display(bundle.Display);
            FitText.Text = ShareUi.Fit(bundle.Display, ShareDevice.ConnectedProductType(plugin, cm2));
            ContentsText.Text = ShareUi.Contents(bundle.NodeCount, bundle.Images.Count, bundle.Previews.Count);
            PreviewImage.Source = ShareUi.Preview(bundle.Previews.FirstOrDefault());

            var names = plugin.DashProfileStore.EnumerateTelemetryChannels()
                .GroupBy(c => c.Url, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);
            MappingGrid.ItemsSource = m.Mappings
                .OrderBy(kv => names.TryGetValue(kv.Key, out var n) ? n : kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new MappingRowView(names.TryGetValue(kv.Key, out var n) && n.Length > 0 ? n : kv.Key, kv.Value))
                .ToList();

            var missing = ShareDevice.MissingPropertyRoots(plugin, m.Mappings.Values);
            if (missing.Count > 0)
            {
                MissingText.Text = string.Format(Strings.Share_MissingPlugins, string.Join(", ", missing));
                MissingText.Visibility = Visibility.Visible;
            }

            if (read.Problems.Count > 0) ShowProblems(ShareUi.Problems(read.Problems));

            bool canUpload = sender != null && plugin.Data != null && plugin.Data.IsConnected;
            UploadCheck.IsEnabled = canUpload;
            UploadCheck.IsChecked = canUpload;

            if (m.Mappings.Count > 0 && !pageGuid.HasValue)
                StatusText.Text = Strings.Status_ShareNoMappingPage;

            Evaluate();
        }

        private void Name_Changed(object sender, RoutedEventArgs e) => Evaluate();

        private void Option_Changed(object sender, RoutedEventArgs e) => Evaluate();

        private void Evaluate()
        {
            if (ImportButton == null || _read.Bundle == null) return;
            var manifest = _read.Bundle.Manifest;
            string name = NameBox.Text.Trim();
            bool valid = ShareBundleFormat.IsValidName(name);

            _clash = valid ? ShareImporter.CheckName(_plugin, _sender, name, manifest, out _previous) : ShareNameClash.None;
            if (!valid) _previous = null;

            string clashText = !valid ? Strings.Share_Err_BadName
                : _clash switch
                {
                    ShareNameClash.Update => string.Format(Strings.Status_ShareUpdate,
                        _previous?.ImportedUtc.ToLocalTime().ToString("g") ?? ""),
                    ShareNameClash.Library => Strings.Status_ShareClashLibrary,
                    ShareNameClash.Device => Strings.Status_ShareClashDevice,
                    ShareNameClash.Blocked => Strings.Status_ShareClashBlocked,
                    _ => "",
                };
            bool replaceable = valid && (_clash == ShareNameClash.Library || _clash == ShareNameClash.Device);
            ClashText.Text = clashText;
            ClashPanel.Visibility = clashText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            ReplaceCheck.Visibility = replaceable ? Visibility.Visible : Visibility.Collapsed;

            bool nameOk = valid && (_clash == ShareNameClash.None || _clash == ShareNameClash.Update
                                    || (replaceable && ReplaceCheck.IsChecked == true));
            bool mappingsOk = manifest.Mappings.Count == 0 || _pageGuid.HasValue;
            ImportButton.IsEnabled = _read.Ok && nameOk && mappingsOk;
        }

        private void Import_Click(object sender, RoutedEventArgs e)
        {
            var bundle = _read.Bundle;
            if (bundle == null) return;
            string name = NameBox.Text.Trim();
            var result = ShareImporter.Install(_plugin, bundle, _read.Sha256, name, _pageGuid,
                _clash == ShareNameClash.Update ? _previous : null);
            if (!result.Ok)
            {
                StatusText.Text = string.Format(Strings.Status_ShareImportFailed, result.Error);
                return;
            }
            InstalledName = result.Name;
            UploadRequested = UploadCheck.IsEnabled && UploadCheck.IsChecked == true;
            DialogResult = true;
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

        private void ShowProblems(string text)
        {
            ProblemsText.Text = text;
            ProblemsText.Visibility = Visibility.Visible;
        }


        public sealed class MappingRowView
        {
            internal MappingRowView(string channel, string value)
            {
                Channel = channel;
                Value = value;
            }

            public string Channel { get; }
            public string Value { get; }
        }
    }
}
