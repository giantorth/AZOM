using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Azom.Devices;
using Azom.Resources;
using Azom.Settings;

namespace Azom.UI
{
    // Options › Wheels: the multiple-wheels-per-model toggle and the rim list
    // (docs/multi-wheel-same-model.md).
    public partial class SettingsControl
    {
        // What the list last showed; the 500 ms refresh rebuilds only on a change, so
        // an open device dropdown isn't torn down under the user.
        private string? _wheelDevicesShown;

        private void MultipleWheelsCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            var settings = _plugin.Settings;
            bool on = MultipleWheelsCheck.IsChecked == true;
            if (on == settings.MultipleWheelsPerModel) return;
            if (on && MessageBox.Show(
                    Strings.Dialog_MultipleWheels_Body,
                    Strings.Dialog_MultipleWheels_Caption,
                    MessageBoxButton.OKCancel,
                    MessageBoxImage.Information) != MessageBoxResult.OK)
            {
                using (_suppressor.Begin()) MultipleWheelsCheck.IsChecked = false;
                return;
            }
            settings.MultipleWheelsPerModel = on;
            _plugin.SaveSettings();
            _plugin.WheelDeviceBindings?.Reconcile();
            RefreshWheelDevicesList();
        }

        private sealed class WheelDeviceRowView
        {
            public WheelDeviceBinding Binding = null!;
            public string Model = "";
            public string Identity = "";
            public string LastSeen = "";
            public bool Attached;
            // Another rim of this model is on the same device; only then can "New device" split one off.
            public bool Shared;
            public bool ForgetDeletes;
            public string DeviceName = "";
            public readonly List<(int Number, string Name)> Choices = new List<(int, string)>();
        }

        private void RefreshWheelDevicesList()
        {
            var bindings = _plugin.WheelDeviceBindings;
            bool on = _plugin.Settings?.MultipleWheelsPerModel == true;
            var rows = on && bindings != null ? bindings.Rows : Array.Empty<WheelDeviceBinding>();

            var names = rows.Count > 0 ? WheelDeviceText.SimHubNames(_plugin) : new Dictionary<WheelDeviceRef, string>();
            var views = new List<WheelDeviceRowView>();
            var shown = new StringBuilder(on ? "on" : "off");
            foreach (var b in rows)
            {
                if (b == null) continue;
                var v = new WheelDeviceRowView
                {
                    Binding = b,
                    Model = WheelModelInfo.GetFriendlyName(b.Prefix),
                    Identity = WheelDeviceText.Identity(b.IdentityKey, b.IdentityTail),
                    LastSeen = b.LastSeenUtc == default ? "" : b.LastSeenUtc.ToLocalTime().ToString("d", CultureInfo.CurrentCulture),
                    Attached = bindings!.IsAttached(b),
                    DeviceName = WheelDeviceText.DeviceName(names, b.Prefix, b.Number),
                };
                foreach (var other in rows)
                    if (other != null && !ReferenceEquals(other, b) && other.Number == b.Number
                        && string.Equals(other.Prefix, b.Prefix, StringComparison.OrdinalIgnoreCase))
                        v.Shared = true;
                v.ForgetDeletes = b.Number > WheelDeviceRef.ModelDevice && !v.Shared;
                foreach (var n in bindings.DeviceNumbersFor(b.Prefix))
                    v.Choices.Add((n, WheelDeviceText.DeviceName(names, b.Prefix, n)));
                views.Add(v);

                shown.Append('\n').Append(b.Prefix).Append('|').Append(b.IdentityKey).Append('|').Append(b.Number)
                     .Append('|').Append(v.Identity).Append('|').Append(v.LastSeen).Append('|').Append(v.Attached)
                     .Append('|').Append(v.Shared).Append('|').Append(v.ForgetDeletes);
                foreach (var c in v.Choices) shown.Append('|').Append(c.Number).Append('=').Append(c.Name);
            }

            var signature = shown.ToString();
            if (signature == _wheelDevicesShown) return;
            _wheelDevicesShown = signature;
            using (_suppressor.Begin()) BuildWheelDevicesList(views);
        }

        private void BuildWheelDevicesList(List<WheelDeviceRowView> views)
        {
            var grid = WheelDevicesList;
            grid.Children.Clear();
            grid.RowDefinitions.Clear();
            grid.ColumnDefinitions.Clear();
            grid.Visibility = views.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (views.Count == 0) return;

            // Model | identity | device | last seen | attached | forget
            // Device gives way when the card is half width.
            for (int c = 0; c < 6; c++)
                grid.ColumnDefinitions.Add(c == 2
                    ? new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 234 }
                    : new ColumnDefinition { Width = GridLength.Auto });

            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            AddCell(grid, 0, 0, Header(Strings.Header_WheelModel));
            AddCell(grid, 0, 1, Header(Strings.Header_WheelIdentity));
            AddCell(grid, 0, 2, Header(Strings.Header_WheelDevice));
            AddCell(grid, 0, 3, Header(Strings.Header_WheelLastSeen));

            for (int i = 0; i < views.Count; i++)
            {
                var v = views[i];
                int row = i + 1;
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                AddCell(grid, row, 0, Text(v.Model));
                AddCell(grid, row, 1, Text(v.Identity));

                var binding = v.Binding;
                // Choices always hold the rim's own device; with nothing else to pick, just name it.
                if (v.Choices.Count > 1 || v.Shared)
                {
                    var combo = new ComboBox { VerticalAlignment = VerticalAlignment.Center };
                    foreach (var (number, name) in v.Choices)
                    {
                        var item = new ComboBoxItem { Content = name, Tag = number };
                        combo.Items.Add(item);
                        if (number == binding.Number) combo.SelectedItem = item;
                    }
                    if (v.Shared)
                        combo.Items.Add(new ComboBoxItem { Content = Strings.Option_NewWheelDevice, Tag = 0 });
                    combo.SelectionChanged += (s, e) =>
                    {
                        if (_suppressEvents) return;
                        if (!(combo.SelectedItem is ComboBoxItem ci) || !(ci.Tag is int number)) return;
                        _plugin.WheelDeviceBindings?.Link(binding, number);
                        RefreshWheelDevicesList();
                    };
                    AddCell(grid, row, 2, combo);
                }
                else
                {
                    AddCell(grid, row, 2, Text(v.DeviceName));
                }

                AddCell(grid, row, 3, Text(v.LastSeen));
                if (v.Attached)
                    AddCell(grid, row, 4, new TextBlock
                    {
                        Text = "●",
                        Foreground = (System.Windows.Media.Brush)FindResource("GreenBrush"),
                        VerticalAlignment = VerticalAlignment.Center,
                    });

                var forget = new Button
                {
                    Content = Strings.Button_ForgetWheel,
                    IsEnabled = !v.Attached,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                bool deletes = v.ForgetDeletes;
                string deviceName = v.DeviceName;
                forget.Click += (s, e) =>
                {
                    var body = deletes
                        ? string.Format(Strings.Dialog_ForgetWheelDevice_BodyFmt, deviceName)
                        : Strings.Dialog_ForgetWheel_Body;
                    if (MessageBox.Show(body, Strings.Dialog_ForgetWheel_Caption,
                            MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
                        return;
                    _plugin.WheelDeviceBindings?.Forget(binding);
                    RefreshWheelDevicesList();
                };
                AddCell(grid, row, 5, forget);
            }
        }

        private static void AddCell(Grid grid, int row, int column, FrameworkElement element)
        {
            element.Margin = new Thickness(0, 4, 14, 4);
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            grid.Children.Add(element);
        }

        private TextBlock Text(string text) => new TextBlock
        {
            Text = text,
            Style = (Style)FindResource("LabelText"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

        private TextBlock Header(string text) => new TextBlock
        {
            Text = text,
            Style = (Style)FindResource("MutedHintText"),
            VerticalAlignment = VerticalAlignment.Center,
        };
    }
}
