using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Azom.Resources;
using static Azom.UI.UiHelpers;

namespace Azom.UI
{
    /// <summary>
    /// The handbrake settings. Hosted by the plugin pane's Handbrake tab and by
    /// the wheelbase device page while the handbrake is plugged into that base
    /// (<see cref="AzomPlugin.HandbrakeOnBase"/>). Self-contained: its timers run
    /// only while it is loaded, i.e. shown.
    /// </summary>
    public partial class HandbrakeSettingsPanel : UserControl
    {
        private readonly AzomPlugin _plugin;
        private readonly MozaData _data;
        private readonly EventSuppressor _suppressor = new EventSuppressor();
        private bool _suppressEvents => _suppressor.Suppressed;
        private readonly SliderCommit _slider;
        private readonly DispatcherTimer _refreshTimer;
        private readonly DispatcherTimer _liveTimer;

        public HandbrakeSettingsPanel(AzomPlugin plugin)
        {
            _plugin = plugin;
            _slider = new SliderCommit(_suppressor, () => _plugin.SaveSettings());
            _data = plugin.Data;

            using (_suppressor.Begin())
            {
                InitializeComponent();
                // Two-way bindings: CurveEditor.YN ↔ the hidden data-store sliders.
                BindEditorToSliders(HandbrakeCurveEditor, new[]
                {
                    HbY1Slider, HbY2Slider, HbY3Slider, HbY4Slider, HbY5Slider
                });
            }

            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _refreshTimer.Tick += OnRefreshTick;
            _liveTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            _liveTimer.Tick += OnLiveTick;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        // ===== Lifecycle =====

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // WPF can fire Loaded more than once if the control is reparented.
            if (_refreshTimer.IsEnabled) return;
            _refreshTimer.Start();
            _liveTimer.Start();
            // Paint now rather than show stale values for up to 500 ms.
            OnRefreshTick(this, EventArgs.Empty);
        }

        // Stop only — a running DispatcherTimer roots this panel and its host.
        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _refreshTimer.Stop();
            _liveTimer.Stop();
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
                MozaLog.DebugIfChanged("ui-tick-handbrake", $"[AZOM] Handbrake settings tick failed: {ex}");
            }
        }

        private void OnLiveTick(object? sender, EventArgs e)
        {
            try
            {
                bool connected = _plugin.HidReader != null && _data.IsHidConnected;
                HandbrakeBar.Value = connected ? _data.HandbrakePosition : 0;
                UpdateHandbrakeButtonStatus(connected);
            }
            catch (Exception ex)
            {
                MozaLog.DebugIfChanged("ui-tick-handbrake-live", $"[AZOM] Handbrake live tick failed: {ex}");
            }
        }

        private void UpdateHandbrakeButtonStatus(bool connected)
        {
            if (_data.HandbrakeMode != 1) return;

            bool pressed = connected && _data.HandbrakeButtonPressed;
            HandbrakeButtonStatus.Text = pressed ? Strings.Status_Pressed : Strings.Status_Released;
            HandbrakeButtonStatus.FontWeight = pressed ? FontWeights.Bold : FontWeights.Normal;
            HandbrakeButtonStatus.Foreground = pressed ? Brushes.White : Brushes.Gray;
        }

        // ===== Refresh =====

        private void RefreshControls()
        {
            // Nothing attached (the pane's Show all tabs): leave the defaults.
            if (!_plugin.IsHandbrakeDetected) return;

            SetComboSafe(HandbrakeModeCombo, _data.HandbrakeMode);

            bool buttonMode = _data.HandbrakeMode == 1;
            HandbrakeThresholdPanel.Visibility = buttonMode ? Visibility.Visible : Visibility.Collapsed;
            HandbrakeAxisPanel.Visibility = buttonMode ? Visibility.Collapsed : Visibility.Visible;
            HandbrakeButtonStatus.Visibility = buttonMode ? Visibility.Visible : Visibility.Collapsed;

            HandbrakeThresholdSlider.Value = Clamp(_data.HandbrakeButtonThreshold, 0, 100);
            SetValueText(HandbrakeThresholdValue, $"{_data.HandbrakeButtonThreshold}%");

            HandbrakeDirectionCheck.IsChecked = _data.HandbrakeDirection != 0;

            HandbrakeMinSlider.Value = Clamp(_data.HandbrakeMin, 0, 100);
            SetValueText(HandbrakeMinValue, $"{_data.HandbrakeMin}%");
            HandbrakeMaxSlider.Value = Clamp(_data.HandbrakeMax, 0, 100);
            SetValueText(HandbrakeMaxValue, $"{_data.HandbrakeMax}%");

            SetDataSlider(HbY1Slider, _data.HandbrakeCurve[0], 0, 100);
            SetDataSlider(HbY2Slider, _data.HandbrakeCurve[1], 0, 100);
            SetDataSlider(HbY3Slider, _data.HandbrakeCurve[2], 0, 100);
            SetDataSlider(HbY4Slider, _data.HandbrakeCurve[3], 0, 100);
            SetDataSlider(HbY5Slider, _data.HandbrakeCurve[4], 0, 100);
        }

        // ===== Edits =====

        private void HandbrakeModeCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            int val = HandbrakeModeCombo.SelectedIndex;
            _data.HandbrakeMode = val;
            _plugin.HardwareApplier.WriteIfHandbrakeDetected("handbrake-mode", val);
            _plugin.SaveSettings();
        }

        private void HandbrakeThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int val = (int)Math.Round(e.NewValue);
            HandbrakeThresholdValue.Text = $"{val}%";
            _data.HandbrakeButtonThreshold = val;
            _plugin.HardwareApplier.WriteIfHandbrakeDetected("handbrake-button-threshold", val);
            _plugin.SaveSettings();
        }

        private void HandbrakeDirectionCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            int val = HandbrakeDirectionCheck.IsChecked == true ? 1 : 0;
            _data.HandbrakeDirection = val;
            _plugin.HardwareApplier.WriteIfHandbrakeDetected("handbrake-direction", val);
            _plugin.SaveSettings();
        }

        private void ApplyHbCurvePreset(int[] p)
        {
            using (_suppressor.Begin())
            {
                HbY1Slider.Value = p[0]; _data.HandbrakeCurve[0] = p[0];
                HbY2Slider.Value = p[1]; _data.HandbrakeCurve[1] = p[1];
                HbY3Slider.Value = p[2]; _data.HandbrakeCurve[2] = p[2];
                HbY4Slider.Value = p[3]; _data.HandbrakeCurve[3] = p[3];
                HbY5Slider.Value = p[4]; _data.HandbrakeCurve[4] = p[4];
            }
            for (int i = 0; i < 5; i++)
                _plugin.HardwareApplier.WriteFloatIfHandbrakeDetected($"handbrake-y{i + 1}", p[i]);
            _plugin.SaveSettings();
        }

        private void HbCurvePreset_Linear(object s, RoutedEventArgs e) => ApplyHbCurvePreset(CurvePresets[0]);
        private void HbCurvePreset_SCurve(object s, RoutedEventArgs e) => ApplyHbCurvePreset(CurvePresets[1]);
        private void HbCurvePreset_Exponential(object s, RoutedEventArgs e) => ApplyHbCurvePreset(CurvePresets[2]);
        private void HbCurvePreset_Parabolic(object s, RoutedEventArgs e) => ApplyHbCurvePreset(CurvePresets[3]);

        private void HandbrakeMinSlider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => _slider.MinMax(e.NewValue, HandbrakeMinSlider, _data.HandbrakeMax, isMin: true, HandbrakeMinValue, v => { _data.HandbrakeMin = v; _plugin.HardwareApplier.WriteIfHandbrakeDetected("handbrake-min", v); });
        private void HandbrakeMaxSlider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => _slider.MinMax(e.NewValue, HandbrakeMaxSlider, _data.HandbrakeMin, isMin: false, HandbrakeMaxValue, v => { _data.HandbrakeMax = v; _plugin.HardwareApplier.WriteIfHandbrakeDetected("handbrake-max", v); });
        private void HbY1Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => _slider.Int(e.NewValue, v => { _data.HandbrakeCurve[0] = v; _plugin.HardwareApplier.WriteFloatIfHandbrakeDetected("handbrake-y1", v); });
        private void HbY2Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => _slider.Int(e.NewValue, v => { _data.HandbrakeCurve[1] = v; _plugin.HardwareApplier.WriteFloatIfHandbrakeDetected("handbrake-y2", v); });
        private void HbY3Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => _slider.Int(e.NewValue, v => { _data.HandbrakeCurve[2] = v; _plugin.HardwareApplier.WriteFloatIfHandbrakeDetected("handbrake-y3", v); });
        private void HbY4Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => _slider.Int(e.NewValue, v => { _data.HandbrakeCurve[3] = v; _plugin.HardwareApplier.WriteFloatIfHandbrakeDetected("handbrake-y4", v); });
        private void HbY5Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => _slider.Int(e.NewValue, v => { _data.HandbrakeCurve[4] = v; _plugin.HardwareApplier.WriteFloatIfHandbrakeDetected("handbrake-y5", v); });

        private void HbCalStartButton_Click(object sender, RoutedEventArgs e) =>
            CalibrationCountdown.Start("handbrake", HbCalStartButton, HbCalStatus, Strings.Hint_CalibrateHandbrake,
                () => _plugin.HardwareApplier.WriteIfHandbrakeDetected("handbrake-cal-start", 1),
                () => _plugin.HardwareApplier.WriteIfHandbrakeDetected("handbrake-cal-stop", 1));
    }
}
