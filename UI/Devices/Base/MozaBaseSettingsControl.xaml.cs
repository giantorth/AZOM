using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Azom.UI;
using Azom.UI.Import;
using Azom.Resources;
using Azom.Settings;

namespace Azom.Devices.Ui
{
    public partial class MozaBaseSettingsControl : UserControl, IDeviceTabPage
    {
        private AzomPlugin? _plugin;
        private MozaData? _data;
        private readonly EventSuppressor _suppressor = new EventSuppressor();
        private bool _suppressEvents => _suppressor.Suppressed;

        // Per-LED swatch rows, rebuilt when the resolved strip length changes (it
        // is unknown until the base model name arrives) or when the active idle
        // mode switches to a different palette. Index matches the flat palette
        // index: strip * MaxLedsPerStrip + led.
        private readonly System.Collections.Generic.Dictionary<PaletteKind, Border[]> _perLedSwatches
            = new System.Collections.Generic.Dictionary<PaletteKind, Border[]>();
        private int _idleBuiltLeds = -1;
        private PaletteKind? _idleBuiltKind;
        private int _sleepBuiltLeds = -1;

        private enum PaletteKind { IdleConstant, IdleBreath, Sleep }

        /// <summary>Model token of the wheelbase device this page belongs to ("" =
        /// the legacy shared device, which follows the attached base).</summary>
        public string ModelPrefix { get; set; } = "";

        /// <summary>This page's own profile store key.</summary>
        private Guid? PageGuid => _plugin?.DeviceProfiles?.BasePageGuidFor(ModelPrefix);

        public MozaBaseSettingsControl()
        {
            using (_suppressor.Begin())
            {
                InitializeComponent();
                ResolvePlugin();
            }
            DeviceProfileSelector.CenterOnDropdown(ImportPresetButton, DeviceProfileList);

            new DevicePageHost(this, () => _plugin, "Base", Refresh, refreshOnLoad: true);
        }

        private bool ResolvePlugin()
        {
            _plugin = AzomPlugin.Instance;
            if (_plugin == null) return false;
            _data = _plugin.Data;
            return true;
        }

        // ===== Refresh =====

        private void Refresh()
        {
            if (!ResolvePlugin())
            {
                BaseAmbientNotDetectedPanel.Visibility = Visibility.Visible;
                AmbientLedPanel.Visibility = Visibility.Collapsed;
                BaseSettingsTab.Visibility = Visibility.Collapsed;
                PedalsTab.Visibility = Visibility.Collapsed;
                HandbrakeTab.Visibility = Visibility.Collapsed;
                HgpTab.Visibility = Visibility.Collapsed;
                SgpTab.Visibility = Visibility.Collapsed;
                ImportPresetButton.Visibility = Visibility.Collapsed;
                ClearPanels();
                Tabs.EnsureVisibleSelected();
                return;
            }

            // ResolvePlugin() returning true means both fields were just assigned;
            // flow analysis can't tie the bool to them, so snapshot into locals.
            var plugin = _plugin;
            var data = _data;
            if (plugin == null || data == null) return;

            RefreshTabs(plugin);

            BindProfileList(plugin);

            // Detection-based (matches MozaBaseLedDeviceManager.IsConnected) so the
            // tab reflects detection independent of the lazily-injected LED driver.
            bool detected = plugin.IsBaseAmbientLedSupported;

            using (_suppressor.Begin())
            {
                BaseAmbientNotDetectedPanel.Visibility = detected ? Visibility.Collapsed : Visibility.Visible;
                AmbientLedPanel.Visibility = detected ? Visibility.Visible : Visibility.Collapsed;

                if (detected)
                {
                    // 0 off, 1 SimHub mode, 2 on — the selector index IS the register value
                    // written to 0x1C.
                    UiHelpers.SetComboSafe(IndicatorStateCombo, Clamp(data.BaseAmbientIndicatorState, 0, 2));
                    // Standby dropdown index == device mode: 0 off, 1 constant,
                    // 2 breathing, 3 color cycle, 4 rainbow, 5 sand flow.
                    UiHelpers.SetComboSafe(StandbyModeCombo, Clamp(data.BaseAmbientStandbyMode, 0, 5));
                    UiHelpers.SetComboSafe(SleepModeCombo, Clamp(data.BaseAmbientSleepMode, 0, 1));

                    SleepTimeoutSlider.Value = Clamp(data.BaseAmbientSleepTimeout, 0, (int)SleepTimeoutSlider.Maximum);
                    SleepTimeoutValue.Text = $"{(int)SleepTimeoutSlider.Value}";

                    RefreshEffectRows();
                    RefreshPerLedSwatches();
                }
            }
        }

        // ===== Tabs =====

        // All but LEDs show only on the attached base's page. The Base tab is the plugin
        // pane's, shown here while Wheelbase LFE is set to Device. The Pedals,
        // Handbrake and shifter tabs show while that device is plugged into this base.
        private void RefreshTabs(AzomPlugin plugin)
        {
            var page = PageGuid;
            bool attached = page.HasValue && page == plugin.DeviceProfiles?.CurrentBasePageGuid;
            var vis = attached && plugin.WheelbaseLfeRoutedToShakeIt ? Visibility.Visible : Visibility.Collapsed;
            BaseSettingsTab.Visibility = vis;
            PedalsTab.Visibility = attached && plugin.PlainPedalsOnBase ? Visibility.Visible : Visibility.Collapsed;
            HandbrakeTab.Visibility = attached && plugin.HandbrakeOnBase ? Visibility.Visible : Visibility.Collapsed;
            HgpTab.Visibility = attached && plugin.HgpShifterOnBase ? Visibility.Visible : Visibility.Collapsed;
            SgpTab.Visibility = attached && plugin.SgpShifterOnBase ? Visibility.Visible : Visibility.Collapsed;
            Tabs.EnsureVisibleSelected();
            EnsureTabContent(plugin);
        }

        // The list of the tab shown, each device having its own. None on LEDs: the
        // ambient LEDs are global.
        private void BindProfileList(AzomPlugin plugin)
        {
            var lists = plugin.DeviceProfiles;
            var page = PageGuid;
            object? store = null;
            var import = PresetImportKinds.None;
            if (IsShownAndSelected(BaseSettingsTab))
            {
                if (page.HasValue) store = lists?.BaseStore(page.Value, seed: true);
                import = PresetImportKinds.Motor;
            }
            else if (IsShownAndSelected(PedalsTab))
            {
                store = lists?.Store(DeviceProfileKind.Pedals);
                if (!(plugin.MBoosterRegistry?.Devices.Count > 0)) import = PresetImportKinds.CrpPedals;
            }
            else if (IsShownAndSelected(HandbrakeTab)) store = lists?.Store(DeviceProfileKind.Handbrake);
            else if (IsShownAndSelected(HgpTab)) store = lists?.Store(DeviceProfileKind.Hgp);
            else if (IsShownAndSelected(SgpTab)) store = lists?.Store(DeviceProfileKind.Sgp);

            DeviceProfileSelector.Bind(DeviceProfileRow, DeviceProfileList, store);
            _importKinds = import;
            var vis = import != PresetImportKinds.None ? Visibility.Visible : Visibility.Collapsed;
            if (ImportPresetButton.Visibility != vis) ImportPresetButton.Visibility = vis;
        }

        private PresetImportKinds _importKinds;

        // The plugin instance the hosted panels were built for.
        private AzomPlugin? _panelsPlugin;

        private void ClearPanels()
        {
            BaseSettingsHost.Content = null;
            PedalsHost.Content = null;
            HandbrakeHost.Content = null;
            HgpHost.Content = null;
            SgpHost.Content = null;
        }

        // Each panel is built on first show (in Plugin-tab mode the Base tab never
        // shows at all), and rebuilt after a game switch, which replaces the
        // plugin instance while this page lives on.
        private void EnsureTabContent(AzomPlugin plugin)
        {
            if (!ReferenceEquals(_panelsPlugin, plugin))
            {
                ClearPanels();
                _panelsPlugin = plugin;
            }
            EnsurePanel(BaseSettingsTab, BaseSettingsHost, () => new BaseSettingsPanel(plugin));
            EnsurePanel(PedalsTab, PedalsHost, () => new PedalsSettingsPanel(plugin));
            EnsurePanel(HandbrakeTab, HandbrakeHost, () => new HandbrakeSettingsPanel(plugin));
            EnsurePanel(HgpTab, HgpHost, () => new ShifterSettingsPanel(plugin, ShifterModelKind.Hgp));
            EnsurePanel(SgpTab, SgpHost, () => new ShifterSettingsPanel(plugin, ShifterModelKind.Sgp));
        }

        private void EnsurePanel(TabItem tab, ContentControl host, Func<object> build)
        {
            if (host.Content == null && IsShownAndSelected(tab)) host.Content = build();
        }

        private bool IsShownAndSelected(TabItem tab) =>
            tab.Visibility == Visibility.Visible && ReferenceEquals(BaseTabs.SelectedItem, tab);

        // The tab to land on whenever it's visible: Base until the user picks one,
        // then Base, else LEDs.
        private PreferredTab? _tabs;
        private PreferredTab Tabs => _tabs ??= new PreferredTab(BaseTabs, new[] { BaseSettingsTab }, LedsTab);

        void IDeviceTabPage.ShowTab(DeviceStatusTab tab)
        {
            TabItem? item = tab switch
            {
                DeviceStatusTab.Base => BaseSettingsTab,
                DeviceStatusTab.Pedals => PedalsTab,
                DeviceStatusTab.Handbrake => HandbrakeTab,
                DeviceStatusTab.Hgp => HgpTab,
                DeviceStatusTab.Sgp => SgpTab,
                _ => null,
            };
            if (item != null) Tabs.Prefer(item);
        }

        private void BaseTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!Tabs.OnSelectionChanged(e, IsLoaded)) return;
            if (_plugin == null) return;
            EnsureTabContent(_plugin);
            BindProfileList(_plugin);
        }

        // Show only what the selected effects actually have. Standby modes 0
        // (off) and 1 (constant) have no interval register, so the animation
        // speed row applies to 2..5 only; only modes 1 and 2 have a palette, so
        // the idle swatch row shows for those and carries that mode's colours.
        // The sleep speed row and palette apply only while the sleep effect is
        // breathing (mode 1).
        private void RefreshEffectRows()
        {
            if (_data == null) return;

            int standbyMode = _data.BaseAmbientStandbyMode;
            int ledsPerStrip = _data.ResolvedAmbientLedsPerStrip;

            bool standbyAnimated = standbyMode >= 2 && standbyMode <= 5;
            StandbySpeedRow.Visibility = standbyAnimated ? Visibility.Visible : Visibility.Collapsed;
            if (standbyAnimated)
            {
                int ms = _data.BaseAmbientStandbyIntervals[standbyMode];
                if (ms >= 0)
                {
                    StandbySpeedSlider.Value = Clamp(ms, (int)StandbySpeedSlider.Minimum, (int)StandbySpeedSlider.Maximum);
                    StandbySpeedValue.Text = $"{(int)StandbySpeedSlider.Value}";
                }
            }

            // The palette belongs to the active standby mode — one row, not one
            // per mode, so an edit always lands on what is being displayed.
            PaletteKind? idleKind =
                standbyMode == 1 ? PaletteKind.IdleConstant :
                standbyMode == 2 ? PaletteKind.IdleBreath :
                (PaletteKind?)null;
            BuildIdleLedRow(ledsPerStrip, idleKind);
            // The card itself always stays visible — it hosts the animation
            // selector, so collapsing it on a mode with no speed and no palette
            // (i.e. "off") would leave no way to pick a different mode.

            bool sleepBreathing = _data.BaseAmbientSleepMode == 1;
            SleepSpeedRow.Visibility = sleepBreathing ? Visibility.Visible : Visibility.Collapsed;
            if (sleepBreathing && _data.BaseAmbientSleepBreathInterval >= 0)
            {
                SleepSpeedSlider.Value = Clamp(_data.BaseAmbientSleepBreathInterval,
                    (int)SleepSpeedSlider.Minimum, (int)SleepSpeedSlider.Maximum);
                SleepSpeedValue.Text = $"{(int)SleepSpeedSlider.Value}";
            }

            BuildSleepLedRow(ledsPerStrip);
            SleepLedPanel.Visibility = sleepBreathing ? Visibility.Visible : Visibility.Collapsed;
        }

        // Writes the interval slot of the mode that is currently selected —
        // the register is per mode (`1E [mode]`), and the UI exposes one slider.
        private void StandbySpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents || _plugin == null || _data == null) return;
            int mode = _data.BaseAmbientStandbyMode;
            if (mode < 2 || mode > 5) return;

            int ms = (int)Math.Round(e.NewValue);
            StandbySpeedValue.Text = $"{ms}";
            _data.BaseAmbientStandbyIntervals[mode] = ms;
            _plugin.UpdateBaseAmbient(PageGuid, p =>
            {
                p.StandbyIntervals = MozaProfile.WithSlot(p.StandbyIntervals, 6, mode, ms);
            });
            _plugin.HardwareApplier.WriteIfBaseAmbientSupported(
                $"base-ambient-standby-interval-mode{mode}", ms);
            _plugin.SaveSettings();
        }

        private void SleepSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents || _plugin == null || _data == null) return;
            int ms = (int)Math.Round(e.NewValue);
            SleepSpeedValue.Text = $"{ms}";
            _data.BaseAmbientSleepBreathInterval = ms;
            _plugin.UpdateBaseAmbient(PageGuid, p => p.SleepBreathInterval = ms);
            _plugin.HardwareApplier.WriteIfBaseAmbientSupported("base-ambient-sleep-breath-interval", ms);
            _plugin.SaveSettings();
        }

        // Idle palette row for the active standby mode, or nothing when the
        // active mode has no palette. Rebuilt only when the strip length or the
        // active palette changes, so the 500 ms refresh tick does not churn the
        // visual tree.
        private void BuildIdleLedRow(int ledsPerStrip, PaletteKind? kind)
        {
            if (_idleBuiltLeds == ledsPerStrip && _idleBuiltKind == kind) return;
            _idleBuiltLeds = ledsPerStrip;
            _idleBuiltKind = kind;

            IdleLedPanel.Children.Clear();
            _perLedSwatches.Remove(PaletteKind.IdleConstant);
            _perLedSwatches.Remove(PaletteKind.IdleBreath);
            if (!kind.HasValue) return;

            string label = kind == PaletteKind.IdleConstant
                ? Strings.Label_IdleConstant
                : Strings.Label_IdleBreathing;
            IdleLedPanel.Children.Add(BuildLedGrid(kind.Value, label, ledsPerStrip));
        }

        private void BuildSleepLedRow(int ledsPerStrip)
        {
            if (_sleepBuiltLeds == ledsPerStrip) return;
            _sleepBuiltLeds = ledsPerStrip;

            SleepLedPanel.Children.Clear();
            _perLedSwatches.Remove(PaletteKind.Sleep);
            SleepLedPanel.Children.Add(
                BuildLedGrid(PaletteKind.Sleep, Strings.Label_SleepBreathing, ledsPerStrip, perRow: ledsPerStrip));
        }

        // One palette as a Grid: a header row numbering the LEDs the way the
        // vendor UI does (1..2N continuous across both strips) above the swatches,
        // on one line, or a line per strip in the half-width sleep card. A grid
        // rather than stacked panels so each number sits over its own swatch
        // column by construction.
        private Grid BuildLedGrid(PaletteKind kind, string label, int ledsPerStrip, int perRow = 0)
        {
            int stride = BaseModelInfo.MaxLedsPerStrip;
            var grid = SwatchRow.Build(this, label, ledsPerStrip * 2,
                c => new PerLedTag(kind, c / ledsPerStrip, c % ledsPerStrip,
                    (c / ledsPerStrip) * stride + c % ledsPerStrip),
                PerLedSwatch_Click, out var columns, perRow);

            // Swatches by flat palette index (strip * stride + led).
            var swatches = new Border[stride * 2];
            foreach (var s in columns)
                swatches[((PerLedTag)s.Tag).Index] = s;
            _perLedSwatches[kind] = swatches;
            return grid;
        }

        private sealed class PerLedTag
        {
            public readonly PaletteKind Kind;
            public readonly int Strip;
            public readonly int Led;
            public readonly int Index;

            public PerLedTag(PaletteKind kind, int strip, int led, int index)
            {
                Kind = kind; Strip = strip; Led = led; Index = index;
            }
        }

        // Paint each swatch from the last value read back off the device.
        private void RefreshPerLedSwatches()
        {
            if (_data == null) return;
            foreach (var pair in _perLedSwatches)
            {
                var source = PaletteFor(pair.Key);
                var swatches = pair.Value;
                for (int i = 0; i < swatches.Length; i++)
                {
                    if (swatches[i] == null || i >= source.Length) continue;
                    UpdateSwatch(swatches[i], source[i]);
                }
            }
        }

        private byte[][] PaletteFor(PaletteKind kind)
        {
            switch (kind)
            {
                case PaletteKind.IdleConstant: return _data!.BaseAmbientIdleColorsConstant;
                case PaletteKind.IdleBreath:   return _data!.BaseAmbientIdleColorsBreath;
                default:                       return _data!.BaseAmbientSleepColors;
            }
        }

        // Wire command for one palette entry. Each command carries its own mode
        // byte, so a row can be edited whatever standby mode is active — only the
        // active mode's palette is visible on the hardware.
        private static string PerLedCommand(PerLedTag tag)
        {
            switch (tag.Kind)
            {
                case PaletteKind.IdleConstant:
                    return $"base-ambient-led-color-strip{tag.Strip}-mode1-led{tag.Led}";
                case PaletteKind.IdleBreath:
                    return $"base-ambient-led-color-strip{tag.Strip}-mode2-led{tag.Led}";
                default:
                    return $"base-ambient-sleep-led-color-strip{tag.Strip}-led{tag.Led}";
            }
        }

        private void PerLedSwatch_Click(object sender, MouseButtonEventArgs e)
        {
            if (_suppressEvents || _plugin == null || _data == null) return;
            if (!((sender as Border)?.Tag is PerLedTag tag)) return;

            var palette = PaletteFor(tag.Kind);
            if (tag.Index < 0 || tag.Index >= palette.Length) return;

            ShowColorPicker(palette[tag.Index], PerLedCommand(tag),
                packed => PersistPerLed(tag, packed),
                (Border)sender);
        }

        // Persist one entry into the base's flat palette array,
        // allocating it on first use and defaulting untouched entries to -1
        // ("not set") so HardwareApplier leaves them alone.
        private void PersistPerLed(PerLedTag tag, int packed)
        {
            int length = BaseModelInfo.MaxLedsPerStrip * 2;
            _plugin!.UpdateBaseAmbient(PageGuid, p =>
            {
                AssignPalette(p, tag.Kind,
                    MozaProfile.WithSlot(SelectPalette(p, tag.Kind), length, tag.Index, packed));
            });
        }

        private static int[]? SelectPalette(BaseAmbientSettings p, PaletteKind kind)
        {
            switch (kind)
            {
                case PaletteKind.IdleConstant: return p.IdleColorsConstant;
                case PaletteKind.IdleBreath:   return p.IdleColorsBreath;
                default:                       return p.SleepColors;
            }
        }

        private static void AssignPalette(BaseAmbientSettings p, PaletteKind kind, int[] value)
        {
            switch (kind)
            {
                case PaletteKind.IdleConstant: p.IdleColorsConstant = value; break;
                case PaletteKind.IdleBreath:   p.IdleColorsBreath = value; break;
                default:                       p.SleepColors = value; break;
            }
        }

        private static void UpdateSwatch(Border swatch, byte[] rgb)
        {
            swatch.Background = WheelUiHelpers.GetCachedBrush(rgb[0], rgb[1], rgb[2]);
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        // ===== Handlers =====

        private void IndicatorStateCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            int val = IndicatorStateCombo.SelectedIndex;
            if (val < 0) return;
            _data!.BaseAmbientIndicatorState = val;
            _plugin.UpdateBaseAmbient(PageGuid, p => p.IndicatorState = val);
            _plugin.HardwareApplier.WriteIfBaseAmbientSupported("base-ambient-indicator-state", val);
            _plugin.SaveSettings();
        }

        private void StandbyModeCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            // Index is the device mode value directly — see the load path.
            int deviceMode = StandbyModeCombo.SelectedIndex;
            if (deviceMode < 0) return;
            _data!.BaseAmbientStandbyMode = deviceMode;
            _plugin.UpdateBaseAmbient(PageGuid, p => p.StandbyMode = deviceMode);
            _plugin.HardwareApplier.WriteIfBaseAmbientSupported("base-ambient-standby-mode", deviceMode);
            _plugin.SaveSettings();
            // Show/hide the speed row for the newly selected mode without
            // waiting for the next refresh tick.
            using (_suppressor.Begin()) RefreshEffectRows();
        }

        private void SleepModeCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            int val = SleepModeCombo.SelectedIndex;
            if (val < 0) return;
            _data!.BaseAmbientSleepMode = val;
            _plugin.UpdateBaseAmbient(PageGuid, p => p.SleepMode = val);
            _plugin.HardwareApplier.WriteIfBaseAmbientSupported("base-ambient-sleep-mode", val);
            _plugin.SaveSettings();
            using (_suppressor.Begin()) RefreshEffectRows();
        }

        private void SleepTimeoutSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents || _plugin == null) return;
            int val = (int)Math.Round(e.NewValue);
            SleepTimeoutValue.Text = $"{val}";
            _data!.BaseAmbientSleepTimeout = val;
            _plugin.UpdateBaseAmbient(PageGuid, p => p.SleepTimeout = val);
            _plugin.HardwareApplier.WriteIfBaseAmbientSupported("base-ambient-sleep-timeout", val);
            _plugin.SaveSettings();
        }

        private void ImportPresetButton_Click(object sender, RoutedEventArgs e)
            => PitHouseImportDialog.Open(ImportPresetButton, _importKinds);

        private void ShowColorPicker(byte[] target, string command, Action<int> persistPacked, Border swatch)
        {
            if (_suppressEvents || _plugin == null) return;

            var dialog = new ColorPickerDialog(target[0], target[1], target[2]);
            dialog.Owner = Window.GetWindow(this);
            if (dialog.ShowDialog() == true)
            {
                byte r = dialog.SelectedR, g = dialog.SelectedG, b = dialog.SelectedB;
                _plugin.HardwareApplier.WriteColorIfBaseAmbientSupported(command, r, g, b);
                target[0] = r; target[1] = g; target[2] = b;
                swatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
                persistPacked((r << 16) | (g << 8) | b);
                _plugin.SaveSettings();
            }
        }
    }
}
