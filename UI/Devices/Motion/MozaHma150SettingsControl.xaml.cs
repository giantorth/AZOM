using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Azom.Devices.Motion;
using Azom.Protocol;
using Azom.Resources;

namespace Azom.Integration.Motion
{
    /// <summary>
    /// HMA150 controller setup, shown inside SimHub Motion's controller settings: live
    /// status, port → corner assignment with identify and the port self-test, travel
    /// self-check, Max Available Stroke, rig dimensions, the Motion Effects sliders and
    /// lighting, all stored on the controller; the motion source is the one SimHub output setting. Holds the
    /// lane's port open while loaded; refreshes every 500 ms.
    /// </summary>
    public partial class MozaHma150SettingsControl : UserControl
    {
        private static readonly MotionCorner[] Corners =
            { MotionCorner.FrontLeft, MotionCorner.FrontRight, MotionCorner.RearLeft, MotionCorner.RearRight };

        // Lighting: global brightness is zone 3 param 1; zones 4–6 carry one colour per actuator port, param = port.
        private const byte BrightnessZone = 3, BrightnessParam = 1;
        private static readonly byte[] ColorZones = { 4, 5, 6 };

        private readonly DispatcherTimer _timer;
        private readonly Dictionary<int, ComboBox> _cornerCombos = new Dictionary<int, ComboBox>();
        private readonly Dictionary<int, Button> _identifyButtons = new Dictionary<int, Button>();
        private readonly Dictionary<byte, Border> _zoneSwatches = new Dictionary<byte, Border>();
        private readonly Dictionary<byte, Button> _zoneButtons = new Dictionary<byte, Button>();
        private readonly List<(TextBox Intensity, TextBox Smoothness)> _effectBoxes = new List<(TextBox, TextBox)>();
        private TextBox? _engineBox, _tactileBox;
        private string _portLayout = string.Empty;
        private bool _setupLoaded;
        private bool _effectsLoaded;
        // The profile the effect boxes show.
        private Azom.Settings.MozaMotionProfile? _effectsProfile;
        private bool _readsRequested;
        private MozaMotionController? _held;
        private readonly MozaHma150Output? _output;
        private bool _crestSyncing;

        public MozaHma150SettingsControl(MozaHma150Output? output = null)
        {
            _output = output;
            InitializeComponent();
            BuildSourceItems();
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _timer.Tick += (_, __) => Refresh();
            Loaded += (_, __) => { Hold(); BuildZoneRows(); BuildEffectRows(); SyncCrestSlider(); Refresh(); _timer.Start(); };
            Unloaded += (_, __) => { _timer.Stop(); Unhold(); };
            Azom.UI.UserActivity.Track(this, () => AzomPlugin.Instance);
        }

        private void Hold()
        {
            if (_held != null) return;
            _held = Lane;
            _held?.Acquire();
            _readsRequested = _setupLoaded = _effectsLoaded = false;
        }

        private void Unhold()
        {
            _held?.Release();
            _held = null;
        }

        private static MozaMotionController? Lane => AzomPlugin.SharedMotionController;

        private void RequestReads()
        {
            var lane = Lane;
            if (lane == null) return;
            lane.ReadLighting(BrightnessZone, BrightnessParam);
            foreach (var zone in ColorZones)
                for (byte port = 1; port <= MozaMotionProtocol.PortCount; port++)
                    lane.ReadLighting(zone, port);
        }

        private void Refresh()
        {
            var lane = Lane;
            var s = lane?.Snapshot();
            bool connected = s?.Connected == true;
            // Lighting reads need the port, which may open only after this panel took its hold.
            if (connected && !_readsRequested && s!.Phase != MotionLanePhase.Enrolling)
            {
                _readsRequested = true;
                RequestReads();
            }

            ConnectionValue.Text = connected ? s!.PortName ?? "" : Strings.Motion_Panel_NotConnected;
            StateValue.Text = s == null ? "" : PhaseLabel(s.Phase)
                + (s.FaultReason != null ? " — " + s.FaultReason : "");
            ModeValue.Text = s == null || s.ModeCurrent < 0 ? "" : $"{s.ModeCurrent} (0x{s.Flags:X2})";
            FirmwareValue.Text = s == null || s.FirmwareVersion.Length == 0 ? "" : $"{s.ModelName} {s.FirmwareVersion}";
            ActuatorsValue.Text = s == null ? "" : $"{s.ActuatorsPresent} / {Math.Max(s.SupportedActuators, MozaMotionProtocol.SupportedActuators)}";

            var problems = new List<string>();
            if (lane != null) problems.AddRange(lane.GetConfigurationErrors().Select(MozaHma150Output.FormatIssue));
            if (s != null && s.ActiveErrorCodes.Count > 0) problems.Add(string.Join(", ", s.ActiveErrorCodes));
            ErrorsValue.Text = problems.Count == 0 ? Strings.Motion_Panel_None : string.Join("\n", problems);

            bool idle = connected && (s!.Phase == MotionLanePhase.Ready || s.Phase == MotionLanePhase.Faulted);
            RefreshPorts(s, idle);
            PortSelfTestButton.IsEnabled = idle && _cornerCombos.Count > 0;
            TravelSelfCheckButton.IsEnabled = idle;
            MaxStrokeApply.IsEnabled = RigApply.IsEnabled = BrightnessApply.IsEnabled = idle;
            foreach (var b in _zoneButtons.Values) b.IsEnabled = idle;
            // Effects are live-tunable like Motion Manager's sliders, also while running.
            EffectsApply.IsEnabled = connected && s!.Phase != MotionLanePhase.Enrolling && _effectsLoaded;

            if (s != null && connected && !_setupLoaded && s.MaxStroke.HasValue)
            {
                _setupLoaded = true;
                MaxStrokeBox.Text = (s.MaxStroke.Value * 100).ToString("0", CultureInfo.CurrentCulture);
                if (s.RigLengthMm.HasValue) RigLengthBox.Text = s.RigLengthMm.Value.ToString("0", CultureInfo.CurrentCulture);
                if (s.RigWidthMm.HasValue) RigWidthBox.Text = s.RigWidthMm.Value.ToString("0", CultureInfo.CurrentCulture);
            }
            var lists = AzomPlugin.Instance?.DeviceProfiles;
            Azom.Devices.Ui.DeviceProfileSelector.Bind(ProfileRow, EffectsProfileList, lists?.Store(Azom.Settings.DeviceProfileKind.Motion));
            var profile = lists?.MotionProfile;
            if (!ReferenceEquals(profile, _effectsProfile))
            {
                _effectsProfile = profile;
                _effectsLoaded = false;
            }
            // After the enrol: it decides whether defaults replace an all-zero controller.
            if (s != null && connected && !_effectsLoaded && s.Phase != MotionLanePhase.Enrolling
                && s.RoadDetail.HasValue && s.Effects.All(e => e.HasValue))
            {
                // The active profile's values where it has them, else the lane's defaults, else what the controller holds.
                _effectsLoaded = true;
                var profileEffects = profile?.MotionEffects;
                var desired = AzomPlugin.ToDesiredEffects(profileEffects);
                for (int i = 0; i < _effectBoxes.Count; i++)
                {
                    var held = i < s.Effects.Length ? s.Effects[i]!.Value : s.RoadDetail.Value;
                    ShowEffect(_effectBoxes[i], desired[i] ?? lane!.SeededEffect(i) ?? held);
                }
                int engine = profileEffects?.EngineVibrationStrength ?? -1;
                int tactile = profileEffects?.TactileIntensity ?? -1;
                _engineBox!.Text = (engine >= 0 ? engine : MozaMotionController.DefaultEngineStrengthPercent)
                    .ToString(CultureInfo.CurrentCulture);
                _tactileBox!.Text = tactile >= 0 ? tactile.ToString(CultureInfo.CurrentCulture)
                    : s.HapticIntensity.HasValue ? (s.HapticIntensity.Value * 100).ToString("0", CultureInfo.CurrentCulture) : "";
            }
            RefreshLighting(lane, s);
            // The rig length comes from the controller, read after connecting or rewritten by Apply.
            ShowMcPivot();
        }

        // ------------------------------------------------------------ source

        private void BuildSourceItems()
        {
            SourceCombo.Items.Add(new ComboBoxItem { Content = Strings.Motion_Source_GameTelemetry, Tag = MozaHma150Source.GameTelemetry });
            SourceCombo.Items.Add(new ComboBoxItem { Content = Strings.Motion_Source_SimHubPose, Tag = MozaHma150Source.SimHubPose });
            var settings = _output?.Settings;
            SourceCombo.IsEnabled = settings != null;
            SourceCombo.SelectedIndex = (settings?.Source ?? MozaHma150Source.SimHubPose) == MozaHma150Source.SimHubPose ? 1 : 0;
            SlowManualCheck.IsEnabled = settings != null;
            SlowManualCheck.IsChecked = settings?.SlowManualControl ?? true;
            SlowManualCheck.Click += (_, __) =>
            {
                var s = _output?.Settings;
                if (s != null) s.SlowManualControl = SlowManualCheck.IsChecked == true;
            };
            CornerHapticsCheck.IsChecked = settings?.IncludeCornerHaptics ?? true;
            MaxPerformanceCheck.IsChecked = settings?.MaxPerformance ?? false;
            MaxPerformanceCheck.Click += (_, __) =>
            {
                var s = _output?.Settings;
                if (s != null) s.MaxPerformance = MaxPerformanceCheck.IsChecked == true;
            };
            SyncCrestSlider();
            UpdatePoseOnlyEnabled();
            SourceCombo.SelectionChanged += (_, __) =>
            {
                var s = _output?.Settings;
                if (s != null && SourceCombo.SelectedItem is ComboBoxItem item && item.Tag is MozaHma150Source source)
                    s.Source = source;
                UpdatePoseOnlyEnabled();
            };
            CornerHapticsCheck.Click += (_, __) =>
            {
                var s = _output?.Settings;
                if (s != null) s.IncludeCornerHaptics = CornerHapticsCheck.IsChecked == true;
            };
            WireIntSlider(CrestBoostSlider, CrestBoostValue, (st, v) => st.CrestBoost = v);
            WireIntSlider(EnginePitchSlider, EnginePitchValue, (st, v) => st.EngineVibrationPitch = v);
            WireIntSlider(EngineTickSlider, EngineTickValue, (st, v) => st.EngineTickover = v);
            WireMcSettings(settings);
        }

        // ------------------------------------------------------------ VR motion compensation

        /// <summary>Seat measurements for SimHub's VR MC: SimHub-side output settings, nothing goes to the controller.</summary>
        private void WireMcSettings(MozaHma150OutputSettings? settings)
        {
            ShowMm(McSeatFromFrontBox, settings?.McSeatFromFrontMm);
            ShowMm(McSeatHeightBox, settings?.McSeatHeightMm);
            McSeatFromFrontBox.IsEnabled = McSeatHeightBox.IsEnabled = McApply.IsEnabled = settings != null;
            ShowMcPivot();
        }

        private static void ShowMm(TextBox box, double? value)
            => box.Text = value is double mm && mm > 0 ? mm.ToString("0", CultureInfo.CurrentCulture) : "";

        /// <summary>Saves both seat measurements together, or neither if one is invalid (empty = not set).</summary>
        private void McApply_Click(object sender, RoutedEventArgs e)
        {
            var s = _output?.Settings;
            if (s == null) return;
            bool fromFrontOk = TryParseMm(McSeatFromFrontBox, out double fromFront);
            bool heightOk = TryParseMm(McSeatHeightBox, out double height);
            if (!fromFrontOk || !heightOk) return;
            s.McSeatFromFrontMm = fromFront;
            s.McSeatHeightMm = height;
            ShowMcPivot();
        }

        private static bool TryParseMm(TextBox box, out double mm)
        {
            mm = 0.0;
            bool ok = string.IsNullOrWhiteSpace(box.Text)
                || (TryParse(box.Text, out mm) && mm >= MozaHma150OutputSettings.McMinMm && mm <= MozaHma150OutputSettings.McMaxMm);
            if (ok) box.ClearValue(TextBox.BorderBrushProperty);
            else box.BorderBrush = Brushes.OrangeRed;
            return ok;
        }

        /// <summary>The pivot as saved, once the controller's rig length has been read; hidden until then.</summary>
        private void ShowMcPivot()
        {
            var s = _output?.Settings;
            if (s == null || !Hma150MotionCompensation.TryPivot(Lane?.RigLengthReadMm, s.McSeatFromFrontMm, s.McSeatHeightMm,
                    out double surge, out double heave))
            {
                McPivotRow.Visibility = Visibility.Collapsed;
                return;
            }
            string fmt = surge >= 0 ? Strings.Motion_Panel_VrMcPivotFmt : Strings.Motion_Panel_VrMcPivotBehindFmt;
            McPivotValue.Text = string.Format(CultureInfo.CurrentCulture, fmt, Math.Abs(surge), heave);
            McPivotRow.Visibility = Visibility.Visible;
        }

        /// <summary>A whole-number slider with its value label, stored into the output's settings.</summary>
        private void WireIntSlider(Slider slider, TextBlock label, Action<MozaHma150OutputSettings, int> store)
        {
            slider.ValueChanged += (_, __) =>
            {
                if (_crestSyncing) return;
                int value = (int)Math.Round(slider.Value);
                // Re-set as the local value: WPF drops a drag's "current" value when the page
                // unloads and raises ValueChanged with the stale local one, which got saved.
                _crestSyncing = true;
                try { slider.Value = value; }
                finally { _crestSyncing = false; }
                label.Text = value.ToString(CultureInfo.CurrentCulture);
                var s = _output?.Settings;
                if (s != null) store(s, value);
            };
        }

        private void SyncCrestSlider()
        {
            int value = _output?.Settings?.CrestBoost ?? 0;
            int pitch = _output?.Settings?.EngineVibrationPitch ?? 50;
            int tick = _output?.Settings?.EngineTickover ?? 0;
            _crestSyncing = true;
            try { CrestBoostSlider.Value = value; EnginePitchSlider.Value = pitch; EngineTickSlider.Value = tick; }
            finally { _crestSyncing = false; }
            CrestBoostValue.Text = value.ToString(CultureInfo.CurrentCulture);
            EnginePitchValue.Text = pitch.ToString(CultureInfo.CurrentCulture);
            EngineTickValue.Text = tick.ToString(CultureInfo.CurrentCulture);
        }

        /// <summary>These settings only apply to the pose source (the controller's full control mode).</summary>
        private void UpdatePoseOnlyEnabled()
        {
            bool pose = _output?.Settings?.Source == MozaHma150Source.SimHubPose;
            CornerHapticsCheck.IsEnabled = pose;
            CrestBoostSlider.IsEnabled = pose;
            EnginePitchSlider.IsEnabled = pose;
            EngineTickSlider.IsEnabled = pose;
            EngineTickNote.IsEnabled = pose;
            MaxPerformanceCheck.IsEnabled = pose;
            // The warning's own colour ignores IsEnabled, so it is dimmed by hand.
            MaxPerformanceWarning.Opacity = pose ? 1.0 : 0.4;
        }

        // ------------------------------------------------------------ motion effects

        private static string[] EffectLabels() => new[]
        {
            Strings.Motion_Effect_Pitch, Strings.Motion_Effect_Roll, Strings.Motion_Effect_Heave,
            Strings.Motion_Effect_AccelPitch, Strings.Motion_Effect_AccelRoll, Strings.Motion_Effect_RoadDetail,
        };

        /// <summary>One row per <see cref="MozaMotionProtocol.EffectSlots"/> entry, then road detail.</summary>
        private void BuildEffectRows()
        {
            if (EffectRows.Children.Count > 0) return;
            foreach (var label in EffectLabels())
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
                row.Children.Add(new TextBlock { Text = label, Width = 260, VerticalAlignment = VerticalAlignment.Center });
                var intensity = new TextBox { Width = 80, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
                var smoothness = new TextBox { Width = 80, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(intensity);
                row.Children.Add(smoothness);
                EffectRows.Children.Add(row);
                _effectBoxes.Add((intensity, smoothness));
            }
            _engineBox = AddSingleRow(Strings.Motion_Effect_EngineVibration);
            _tactileBox = AddSingleRow(Strings.Motion_Effect_TactileFeedback);
        }

        /// <summary>A row with only the intensity column.</summary>
        private TextBox AddSingleRow(string label)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            row.Children.Add(new TextBlock { Text = label, Width = 260, VerticalAlignment = VerticalAlignment.Center });
            var box = new TextBox { Width = 80, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(box);
            EffectRows.Children.Add(row);
            return box;
        }

        private static void ShowEffect((TextBox Intensity, TextBox Smoothness) boxes, MotionEffect e)
        {
            boxes.Intensity.Text = (e.Intensity * 100).ToString("0", CultureInfo.CurrentCulture);
            boxes.Smoothness.Text = (e.Smoothness * 100).ToString("0", CultureInfo.CurrentCulture);
        }

        /// <summary>Saves every valid row into the active profile, which pushes it to the controller.</summary>
        private void EffectsApply_Click(object sender, RoutedEventArgs e)
        {
            var values = new Dictionary<int, (int Intensity, int Smoothness)>();
            for (int i = 0; i < _effectBoxes.Count; i++)
            {
                if (!TryParse(_effectBoxes[i].Intensity.Text, out double ip) || ip < 0 || ip > 100) continue;
                if (!TryParse(_effectBoxes[i].Smoothness.Text, out double sp) || sp < 0 || sp > 100) continue;
                values[i] = ((int)Math.Round(ip), (int)Math.Round(sp));
            }
            AzomPlugin.Instance?.SetMotionEffects(values, Percent(_engineBox), Percent(_tactileBox));
        }

        private static int? Percent(TextBox? box)
            => box != null && TryParse(box.Text, out double v) && v >= 0 && v <= 100 ? (int)Math.Round(v) : (int?)null;

        private void RefreshPorts(MotionControllerSnapshot? s, bool idle)
        {
            var populated = s?.Ports.Where(p => p.Present == true).OrderBy(p => MozaMotionProtocol.SocketNumber(p.Port)).ToList()
                ?? new List<MotionPortSnapshot>();
            string layout = string.Join(",", populated.Select(p => p.Port));
            if (layout != _portLayout)
            {
                _portLayout = layout;
                PortRows.Children.Clear();
                _cornerCombos.Clear();
                _identifyButtons.Clear();
                foreach (var p in populated)
                {
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
                    row.Children.Add(new TextBlock
                    {
                        Text = string.Format(Strings.Motion_Panel_PortFmt, MozaMotionProtocol.SocketNumber(p.Port)),
                        Width = 260,
                        VerticalAlignment = VerticalAlignment.Center,
                    });
                    var combo = new ComboBox { Width = 160, Margin = new Thickness(0, 0, 8, 0) };
                    foreach (var c in Corners)
                        combo.Items.Add(new ComboBoxItem { Content = MozaHma150Output.CornerLabel(c), Tag = c });
                    combo.SelectedIndex = Array.IndexOf(Corners, p.Role ?? MotionCorner.None);
                    row.Children.Add(combo);
                    int port = p.Port;
                    var identify = new Button { Content = Strings.Motion_Panel_Identify };
                    identify.Click += (_, __) => Lane?.IdentifyPort(port);
                    row.Children.Add(identify);
                    PortRows.Children.Add(row);
                    _cornerCombos[port] = combo;
                    _identifyButtons[port] = identify;
                }
            }
            foreach (var kv in _cornerCombos) kv.Value.IsEnabled = idle;
            foreach (var kv in _identifyButtons) kv.Value.IsEnabled = idle;
        }

        private void BuildZoneRows()
        {
            if (ZoneRows.Children.Count > 0) return;
            foreach (var zone in ColorZones)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
                row.Children.Add(new TextBlock
                {
                    Text = string.Format(Strings.Motion_Panel_ZoneFmt, zone),
                    Width = 260,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                var swatch = new Border
                {
                    Width = 40, Height = 20, Margin = new Thickness(0, 0, 8, 0),
                    BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1),
                    Background = Brushes.Transparent,
                };
                row.Children.Add(swatch);
                byte z = zone;
                var change = new Button { Content = Strings.Motion_Panel_ChangeColor };
                change.Click += (_, __) => PickZoneColor(z);
                row.Children.Add(change);
                ZoneRows.Children.Add(row);
                _zoneSwatches[zone] = swatch;
                _zoneButtons[zone] = change;
            }
        }

        /// <summary>The zone's colour on the first populated port; null until read.</summary>
        private static byte[]? ZoneColor(MozaMotionController lane, MotionControllerSnapshot? s, byte zone)
        {
            var port = s?.Ports.FirstOrDefault(p => p.Present == true);
            return port == null ? null : lane.GetLighting(zone, (byte)port.Port);
        }

        private void RefreshLighting(MozaMotionController? lane, MotionControllerSnapshot? s)
        {
            if (lane == null) return;
            foreach (var kv in _zoneSwatches)
            {
                var v = ZoneColor(lane, s, kv.Key);
                if (v != null && v.Length >= 3)
                    kv.Value.Background = Devices.Ui.WheelUiHelpers.GetCachedBrush(v[0], v[1], v[2]);
            }
            if (!BrightnessBox.IsKeyboardFocusWithin)
            {
                var b = lane.GetLighting(BrightnessZone, BrightnessParam);
                if (b != null && b.Length >= 1)
                {
                    string text = b[0].ToString(CultureInfo.CurrentCulture);
                    if (BrightnessBox.Text != text) BrightnessBox.Text = text;
                }
            }
        }

        private void PickZoneColor(byte zone)
        {
            var lane = Lane;
            if (lane == null) return;
            var current = ZoneColor(lane, lane.Snapshot(), zone);
            if (current == null || current.Length < 3) current = new byte[] { 0, 0, 0 };
            var dialog = new UI.ColorPickerDialog(current[0], current[1], current[2]) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() != true) return;
            var rgb = new[] { dialog.SelectedR, dialog.SelectedG, dialog.SelectedB };
            // Empty ports get black, as Motion Manager writes them.
            foreach (var p in lane.Snapshot().Ports)
                lane.WriteLighting(zone, (byte)p.Port, p.Present == false ? new byte[3] : rgb);
        }

        private void PortSelfTest_Click(object sender, RoutedEventArgs e)
        {
            var roles = new Dictionary<int, MotionCorner>();
            foreach (var kv in _cornerCombos)
            {
                if (kv.Value.SelectedItem is ComboBoxItem item && item.Tag is MotionCorner corner)
                    roles[kv.Key] = corner;
                else
                    return;
            }
            if (roles.Values.Distinct().Count() != roles.Count) return;
            Lane?.RunPortSelfTest(roles);
        }

        private void TravelSelfCheck_Click(object sender, RoutedEventArgs e) => Lane?.RunTravelSelfCheck();

        private void MaxStrokeApply_Click(object sender, RoutedEventArgs e)
        {
            if (TryParse(MaxStrokeBox.Text, out double pct) && pct > 0 && pct <= 100)
                Lane?.WriteMaxStroke((float)(pct / 100.0));
        }

        private void RigApply_Click(object sender, RoutedEventArgs e)
        {
            if (TryParse(RigLengthBox.Text, out double length) && TryParse(RigWidthBox.Text, out double width)
                && length > 0 && width > 0)
                Lane?.WriteRigDimensions((float)length, (float)width);
        }

        private void BrightnessApply_Click(object sender, RoutedEventArgs e)
        {
            if (TryParse(BrightnessBox.Text, out double pct) && pct >= 0 && pct <= 100)
                Lane?.WriteLighting(BrightnessZone, BrightnessParam, new[] { (byte)Math.Round(pct) });
        }

        private static bool TryParse(string text, out double value)
            => double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
               || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

        internal static string PhaseLabel(MotionLanePhase phase) => phase switch
        {
            MotionLanePhase.Disconnected => Strings.Motion_Phase_Disconnected,
            MotionLanePhase.Enrolling => Strings.Motion_Phase_Enrolling,
            MotionLanePhase.Ready => Strings.Motion_Phase_Ready,
            MotionLanePhase.SelfChecking => Strings.Motion_Phase_SelfChecking,
            MotionLanePhase.EnteringGame => Strings.Motion_Phase_EnteringGame,
            MotionLanePhase.Game => Strings.Motion_Phase_Game,
            MotionLanePhase.Disengaging => Strings.Motion_Phase_Disengaging,
            MotionLanePhase.PortSelfTest => Strings.Motion_Phase_PortSelfTest,
            MotionLanePhase.Faulted => Strings.Motion_Phase_Faulted,
            MotionLanePhase.ManualTest => Strings.Motion_Phase_ManualTest,
            _ => phase.ToString(),
        };
    }
}
