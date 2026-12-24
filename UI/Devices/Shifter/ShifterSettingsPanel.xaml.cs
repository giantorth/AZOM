using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Azom.Devices;
using Azom.Resources;

namespace Azom.UI
{
    /// <summary>
    /// Settings for one passive shifter, HGP (H-pattern) or SGP (sequential).
    /// Hosted by the plugin pane's tab for that model and by the wheelbase device
    /// page while the shifter is plugged into that base
    /// (<see cref="AzomPlugin.HgpShifterOnBase"/> / <see cref="AzomPlugin.SgpShifterOnBase"/>).
    /// They are independent devices — a user can run both at once — so a panel
    /// reads/writes its own model's mirror (<c>MozaData.ShifterHgp</c> /
    /// <c>ShifterSgp</c>) and pipe. Both expose reverse-direction + paddle-sync; the
    /// SGP adds 2 configurable LEDs (fixed 8-colour palette, index 0-7) + brightness;
    /// the HGP has a type selector and an H-pattern calibration routine. Config is
    /// serial-only — gear input stays HID-sourced. Self-contained: its timer runs
    /// only while it is loaded, i.e. shown.
    /// </summary>
    public partial class ShifterSettingsPanel : UserControl
    {
        // SGP LED palette: wire index 0-7 -> swatch RGB. Names are localized (see
        // the constructor). Matches PitHouse / foxblat (data/style.css .c0-.c7).
        private static readonly (byte R, byte G, byte B)[] ShifterPaletteRgb =
        {
            (0xcf, 0x27, 0x27), // 0 red
            (0xdf, 0xa5, 0x00), // 1 orange
            (0xdf, 0xdf, 0x3a), // 2 yellow
            (0x3a, 0x90, 0x3a), // 3 green
            (0x00, 0xd0, 0xd0), // 4 cyan
            (0x3a, 0x3a, 0xff), // 5 blue
            (0x80, 0x20, 0x80), // 6 purple
            (0xdd, 0xdd, 0xdd), // 7 white
        };

        private readonly AzomPlugin _plugin;
        private readonly MozaData _data;
        private readonly bool _hgp;
        private readonly EventSuppressor _suppressor = new EventSuppressor();
        private bool _suppressEvents => _suppressor.Suppressed;
        private readonly DispatcherTimer _refreshTimer;

        public ShifterSettingsPanel(AzomPlugin plugin, ShifterModelKind model)
        {
            _plugin = plugin;
            _data = plugin.Data;
            _hgp = model == ShifterModelKind.Hgp;

            using (_suppressor.Begin())
            {
                InitializeComponent();
                if (_hgp)
                {
                    LedsCard.Visibility = Visibility.Collapsed;
                }
                else
                {
                    TypeRow.Visibility = Visibility.Collapsed;
                    CalibrationCard.Visibility = Visibility.Collapsed;
                    Grid.SetColumnSpan(SettingsCard, 2);
                    SettingsCard.Margin = new Thickness(0, 0, 0, 14);
                    var names = new[]
                    {
                        Strings.ShifterColor_Red, Strings.ShifterColor_Orange, Strings.ShifterColor_Yellow,
                        Strings.ShifterColor_Green, Strings.ShifterColor_Cyan, Strings.ShifterColor_Blue,
                        Strings.ShifterColor_Purple, Strings.ShifterColor_White,
                    };
                    PopulateShifterCombo(Led1Combo, names);
                    PopulateShifterCombo(Led2Combo, names);
                }
            }

            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _refreshTimer.Tick += OnRefreshTick;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private static void PopulateShifterCombo(ComboBox combo, string[] names)
        {
            combo.Items.Clear();
            for (int i = 0; i < ShifterPaletteRgb.Length; i++)
            {
                var (r, g, b) = ShifterPaletteRgb[i];
                var sp = new StackPanel { Orientation = Orientation.Horizontal };
                sp.Children.Add(new Rectangle
                {
                    Width = 14,
                    Height = 14,
                    Margin = new Thickness(0, 0, 8, 0),
                    Fill = new SolidColorBrush(Color.FromRgb(r, g, b)),
                    Stroke = Brushes.Gray,
                    StrokeThickness = 0.5,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                sp.Children.Add(new TextBlock { Text = names[i], VerticalAlignment = VerticalAlignment.Center });
                combo.Items.Add(new ComboBoxItem { Content = sp });
            }
        }

        // ===== Lifecycle =====

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // WPF can fire Loaded more than once if the control is reparented.
            if (_refreshTimer.IsEnabled) return;
            _refreshTimer.Start();
            // Paint now rather than show stale values for up to 500 ms.
            OnRefreshTick(this, EventArgs.Empty);
        }

        // Stop only — a running DispatcherTimer roots this panel and its host.
        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _refreshTimer.Stop();
        }

        // Unguarded, a throw reaches SimHub's dispatcher handler, which logs an
        // Error and flushes the log (up to 2 s) — twice a second.
        private void OnRefreshTick(object? sender, EventArgs e)
        {
            try
            {
                using (_suppressor.Begin()) RefreshControls();
            }
            catch (Exception ex)
            {
                MozaLog.DebugIfChanged("ui-tick-shifter", $"[AZOM] Shifter settings tick failed: {ex}");
            }
        }

        // ===== Refresh =====

        private MozaData.ShifterState State => _hgp ? _data.ShifterHgp : _data.ShifterSgp;

        private void RefreshControls()
        {
            // Nothing attached (the pane's Show all tabs): leave the defaults.
            if (!(_hgp ? _plugin.IsHgpShifterDetected : _plugin.IsSgpShifterDetected)) return;

            var s = State;
            DirectionCheck.IsChecked = s.Direction == 1;
            // Paddle-sync wire range is {1,2}: 2 = enabled, 1 = disabled.
            PaddleSyncCheck.IsChecked = s.PaddleSync == 2;
            if (_hgp)
            {
                TypeCombo.SelectedIndex = ShifterTypeIndex(s.ApplyMode);
                return;
            }

            if (s.Led1Index >= 0 && s.Led1Index < ShifterPaletteRgb.Length)
                Led1Combo.SelectedIndex = s.Led1Index;
            if (s.Led2Index >= 0 && s.Led2Index < ShifterPaletteRgb.Length)
                Led2Combo.SelectedIndex = s.Led2Index;
            if (s.Brightness >= 0)
            {
                BrightnessSlider.Value = s.Brightness;
                BrightnessValue.Text = s.Brightness.ToString();
            }
        }

        // ===== Edits =====

        // Handlers follow the handbrake/pedals convention: set _data, write to the
        // device, save. Persistence to the profile is via MozaProfile.CaptureFromCurrent
        // (shifter fields are device-read + only read on connect, so no drift).
        private void Write(string command, int value)
        {
            if (_hgp) _plugin.HardwareApplier.WriteIfHgpDetected(command, value);
            else _plugin.HardwareApplier.WriteIfSgpDetected(command, value);
        }

        private void DirectionCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            int v = DirectionCheck.IsChecked == true ? 1 : 0;
            State.Direction = v;
            Write("shifter-direction", v);
            _plugin.SaveSettings();
        }

        private void PaddleSyncCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            int v = PaddleSyncCheck.IsChecked == true ? 2 : 1;   // wire range {1,2}
            State.PaddleSync = v;
            Write("shifter-paddle-sync", v);
            _plugin.SaveSettings();
        }

        // shifter-type (apply-mode, wire {0,1}: 0=H-pattern, 1=sequential; confirmed
        // from a field bundle). HGP-only recovery path for units that v1.5.1 flipped
        // into sequential mode — device-owned, written on user action only, never
        // profile-applied; the SGP deliberately has no selector. A readback
        // follows each write so the combo settles on what the device actually stored.
        private static int ShifterTypeIndex(int applyMode) =>
            applyMode == 0 || applyMode == 1 ? applyMode : -1;

        private void TypeCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            int v = TypeCombo.SelectedIndex;
            if (v != 0 && v != 1) return;
            _data.ShifterHgp.ApplyMode = v;
            MozaLog.Info($"[AZOM] User set Hgp shifter-type (apply-mode) = {v}");
            _plugin.HardwareApplier.WriteIfHgpDetected("shifter-apply-mode", v);
            _plugin.HardwareApplier.ReadIfHgpDetected("shifter-apply-mode");
        }

        private void Led1Combo_Changed(object sender, SelectionChangedEventArgs e) => OnShifterColorChanged();
        private void Led2Combo_Changed(object sender, SelectionChangedEventArgs e) => OnShifterColorChanged();

        private void OnShifterColorChanged()
        {
            if (_suppressEvents) return;
            // Both LEDs ride one 2-byte command [S1,S2], so a change to either
            // re-sends both. If the other combo hasn't been seeded yet (device read
            // still in flight), fall back to its last-known value rather than
            // clobbering that LED with index 0 (red).
            int s1 = ResolveShifterColor(Led1Combo.SelectedIndex, _data.ShifterSgp.Led1Index);
            int s2 = ResolveShifterColor(Led2Combo.SelectedIndex, _data.ShifterSgp.Led2Index);
            _data.ShifterSgp.Led1Index = s1;
            _data.ShifterSgp.Led2Index = s2;
            _plugin.HardwareApplier.WriteArrayIfSgpDetected("shifter-colors", new byte[] { (byte)s1, (byte)s2 });
            _plugin.SaveSettings();
        }

        private static int ResolveShifterColor(int comboIndex, int dataIndex)
        {
            if (comboIndex >= 0) return comboIndex;            // user's current pick
            if (dataIndex >= 0) return dataIndex;              // last device-read value
            return 0;                                          // nothing known yet
        }

        private void BrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = (int)Math.Round(e.NewValue);
            BrightnessValue.Text = v.ToString();
            _data.ShifterSgp.Brightness = v;
            _plugin.HardwareApplier.WriteIfSgpDetected("shifter-brightness", v);
            _plugin.SaveSettings();
        }

        private void CalStartButton_Click(object sender, RoutedEventArgs e)
        {
            _plugin.HardwareApplier.WriteIfHgpDetected("shifter-cal-start", 1);
            CalStatus.Text = Strings.Subtitle_ShifterCalibrate;
            CalStatus.Visibility = Visibility.Visible;
        }
    }
}
