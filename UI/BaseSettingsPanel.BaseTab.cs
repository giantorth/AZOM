using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Azom.Resources;
using static Azom.UI.UiHelpers;

namespace Azom.UI
{
    public partial class BaseSettingsPanel
    {
        // ===== Slider handlers =====
        // Each handler writes to device AND updates _data so the refresh timer doesn't revert.

        private void RotationSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int deg = (int)Math.Round(e.NewValue);
            // Expression: /2 (display degrees → raw)
            int raw = deg / 2;
            RotationValue.Text = $"{deg}°";
            _data.Limit = raw;
            _data.MaxAngle = raw;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-limit", raw);
            _plugin.HardwareApplier.WriteIfBaseConnected("base-max-angle", raw);
            _plugin.SaveSettings();

            // Diagnostic — confirms the value reached the active profile.
            // CaptureFromCurrent inside SaveSettings should have set
            // profile.Limit from _data.Limit; the post-capture value lets us
            // verify the persist path on future bug reports. Debug-level so
            // it doesn't spam SimHub.txt during slider drags (~100 ticks per
            // full sweep with the 10° snap); the in-process MozaLog ring
            // buffer still records it for the Diagnostics export bundle.
            var profile = _plugin.BaseTabProfile;
            MozaLog.Debug(
                $"[AZOM] Rotation slider → {deg}° (raw={raw}); " +
                $"active profile='{profile?.Name ?? "(none)"}', " +
                $"profile.Limit={profile?.Limit.ToString() ?? "n/a"}, " +
                $"baseConnected={_data.IsBaseConnected}");

            // Restart the readback debounce so it fires once, after the last
            // tick of a drag.
            _rotationLastWrittenDeg = deg;
            _rotationReadbackLogPhase = false;
            _rotationReadbackTimer.Stop();
            _rotationReadbackTimer.Interval = TimeSpan.FromMilliseconds(400);
            _rotationReadbackTimer.Start();
        }

        private void OnRotationReadbackTick(object? sender, EventArgs e)
        {
            if (!_rotationReadbackLogPhase)
            {
                // Phase 1: ask the base what it actually stored. The replies
                // land in _data.Limit/_data.MaxAngle and the refresh tick
                // snaps the slider to device truth.
                _plugin.HardwareApplier.ReadIfBaseConnected("base-limit");
                _plugin.HardwareApplier.ReadIfBaseConnected("base-max-angle");
                _rotationReadbackLogPhase = true;
                _rotationReadbackTimer.Interval = TimeSpan.FromMilliseconds(500);
                return;
            }

            _rotationReadbackTimer.Stop();
            int reportedDeg = _data.Limit * 2;
            if (reportedDeg == _rotationLastWrittenDeg)
                MozaLog.Debug($"[AZOM] Rotation readback: device kept {reportedDeg}°");
            else
                MozaLog.Info($"[AZOM] Rotation readback: wrote {_rotationLastWrittenDeg}°, device reports {reportedDeg}° (firmware clamp)");
        }

        private void FfbStrengthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int pct = (int)Math.Round(e.NewValue);
            int raw = pct * 10;
            FfbStrengthValue.Text = $"{pct}%";
            _data.FfbStrength = raw;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-ffb-strength", raw);
            _plugin.SaveSettings();
        }

        private void InterpolationSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int display = (int)Math.Round(e.NewValue);   // 0-10
            int raw = display * 10;                       // wire value 0-100
            InterpolationValue.Text = $"{display}";
            _data.Interpolation = raw;
            _plugin.HardwareApplier.WriteIfBaseConnected("main-set-interpolation", raw);
            _plugin.SaveSettings();
        }

        private void TorqueSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int val = TorqueSliderPercent(e.NewValue);
            TorqueValue.Text = TorqueBoxText(val);
            TorquePercentRun.Text = TorquePercentText(val);
            _data.Torque = val;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-torque", val);
            _plugin.SaveSettings();
        }

        // Base Torque Output is set in Nm once the base's rating (boost included) is
        // known, and in % until then. The wire value is always the % (50–100).
        private const int TorqueMinPct = 50, TorqueMaxPct = 100;

        // Rating the slider is laid out for; 0 = the XAML's % layout.
        private double _torqueSliderRatedNm;

        private const double TorqueStepNm = 0.5;

        // Ticks sit on whole 0.5 Nm steps, plus the 50 % and 100 % ends wherever
        // those fall.
        private void LayoutTorqueSlider(double rated)
        {
            if (rated == _torqueSliderRatedNm) return;
            _torqueSliderRatedNm = rated;
            if (rated <= 0)
            {
                TorqueSlider.ClearValue(Slider.TicksProperty);
                TorqueSlider.Minimum = TorqueMinPct;
                TorqueSlider.Maximum = TorqueMaxPct;
                TorqueSlider.TickFrequency = 5;
                return;
            }

            double min = rated * TorqueMinPct / 100.0;
            var ticks = new DoubleCollection { min };
            for (int k = (int)Math.Floor(min / TorqueStepNm + 1e-9) + 1; k * TorqueStepNm < rated - 1e-9; k++)
                ticks.Add(k * TorqueStepNm);
            ticks.Add(rated);
            TorqueSlider.Ticks = ticks;
            TorqueSlider.Minimum = min;
            TorqueSlider.Maximum = rated;
            TorqueSlider.TickFrequency = TorqueStepNm;
        }

        private int TorqueSliderPercent(double value)
        {
            double pct = _torqueSliderRatedNm > 0 ? value / _torqueSliderRatedNm * 100.0 : value;
            return (int)Clamp(Math.Round(pct), TorqueMinPct, TorqueMaxPct);
        }

        // A whole % rarely lands on a 0.5 Nm stop (81 % of 18 Nm is 14.58), so a %
        // that a stop rounds to shows as that stop; any other % shows its true Nm.
        private double TorqueSliderValue(int pct)
        {
            if (_torqueSliderRatedNm <= 0) return pct;
            foreach (double tick in TorqueSlider.Ticks)
                if (TorqueSliderPercent(tick) == pct) return tick;
            return _torqueSliderRatedNm * pct / 100.0;
        }

        private string TorqueBoxText(int pct)
            => _torqueSliderRatedNm > 0 ? $"{TorqueSliderValue(pct):0.0#} Nm" : $"{pct}%";

        private string TorquePercentText(int pct)
            => _torqueSliderRatedNm > 0 ? $" ({pct}%)" : "";

        private void PerformanceOutputCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            int val = PerformanceOutputCombo.SelectedIndex;
            if (val < 0) return;
            _data.TempStrategy = val;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-temp-strategy", val);
            _plugin.SaveSettings();
        }

        private void GearshiftVibrationSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int val = (int)Math.Round(e.NewValue);
            GearshiftVibrationValue.Text = val.ToString();
            _data.GearshiftVibration = val;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-gearshift-vibration", val);
            _plugin.SaveSettings();
        }

        private void GearshiftVibrateOnNeutralCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            bool on = GearshiftVibrateOnNeutralCheck.IsChecked == true;
            _plugin.UpdateBaseTabProfile(p => p.GearshiftVibrateOnNeutral = on ? 1 : 0);
            _plugin.SaveSettings();
        }

        private void GearshiftDebounceSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int val = (int)Math.Round(e.NewValue);
            // Snap to 50 ms grid (IsSnapToTickEnabled + TickFrequency=50 already
            // enforces this on user input, but be defensive against external
            // sources that bypass the tick grid).
            val = ((val + 25) / 50) * 50;
            if (val < 0) val = 0;
            if (val > 1000) val = 1000;
            GearshiftDebounceValue.Text = $"{val} ms";
            _plugin.UpdateBaseTabProfile(p => p.GearshiftDebounceMs = val);
            _plugin.SaveSettings();
        }

        // ===== Checkbox handlers =====

        private void FfbReverseCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            int val = FfbReverseCheck.IsChecked == true ? 1 : 0;
            _data.FfbReverse = val;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-ffb-reverse", val);
            _plugin.SaveSettings();
        }

        private void ProtectionCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            int val = ProtectionCheck.IsChecked == true ? 1 : 0;
            _data.Protection = val;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-protection", val);
            _plugin.SaveSettings();
        }

        private void SoftLimitRetainCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            // PitHouse writes 20 for on, never 1 (cmd 0x1C, see wheelbase-0x13.md).
            int val = SoftLimitRetainCheck.IsChecked == true ? 20 : 0;
            _data.SoftLimitRetain = val;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-soft-limit-retain", val);
            _plugin.SaveSettings();
        }

        // cmd 0x1B, % of max. Index order matches the XAML items.
        private static readonly int[] SoftLimitStrengthValues = { 50, 75, 100 };

        private void SoftLimitStrengthCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            int idx = SoftLimitStrengthCombo.SelectedIndex;
            if (idx < 0 || idx >= SoftLimitStrengthValues.Length) return;
            int val = SoftLimitStrengthValues[idx];
            _data.SoftLimitStrength = val;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-soft-limit-strength", val);
            _plugin.SaveSettings();
        }

        // cmd 0x36: the selector index is the wire value (0 soft, 1 normal, 2 strong).
        private void FfbStyleSelector_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            int val = FfbStyleSelector.SelectedIndex;
            if (val < 0 || val > 2 || !_data.BaseSupportsFfbStyle) return;
            _data.FfbStyle = val;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-ffb-style", val);
            _plugin.SaveSettings();
        }

        private void StandbyCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            int val = StandbyCheck.IsChecked == true ? 1 : 0;
            _plugin.SetWorkMode(val);
            _plugin.SaveSettings();
        }

        private void AutoStandbyTimeoutCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            if (!(AutoStandbyTimeoutCombo.SelectedItem is ComboBoxItem item
                  && item.Tag is string tag && int.TryParse(tag, out int minutes)))
                return;

            if (minutes <= 0)
            {
                // "Disabled" — turn auto-standby off and wake the base if we put
                // it to sleep. The timeout value is left as-is for next time.
                _plugin.Settings.AutoStandbyWhenNoGame = false;
                _plugin.SaveSettings();
                _plugin.Standby?.Cancel();
            }
            else
            {
                _plugin.Settings.AutoStandbyWhenNoGame = true;
                _plugin.Settings.AutoStandbyTimeoutMinutes = minutes;
                _plugin.SaveSettings();
                // Selecting a timeout counts as activity so we never standby
                // immediately; the idle timer starts fresh from here.
                _plugin.Standby?.NotifyUserActivity();
                _plugin.Standby?.Apply();
            }
        }

        // Selects "Disabled" when auto-standby is off, else the saved timeout.
        private void SyncAutoStandbyCombo()
        {
            int target = _plugin.Settings.AutoStandbyWhenNoGame
                ? _plugin.Settings.AutoStandbyTimeoutMinutes
                : 0;
            foreach (var obj in AutoStandbyTimeoutCombo.Items)
            {
                if (obj is ComboBoxItem it && it.Tag is string t
                    && int.TryParse(t, out int m) && m == target)
                {
                    AutoStandbyTimeoutCombo.SelectedItem = it;
                    return;
                }
            }
        }

        private void LedStatusCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            int val = LedStatusCheck.IsChecked == true ? 1 : 0;
            _data.LedStatus = val;
            _plugin.HardwareApplier.WriteIfBaseConnected("main-set-led-status", val);
            _plugin.SaveSettings();
        }

        // ===== Startup music (device state, not profile) =====

        private void StartupMusicCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            int val = StartupMusicCheck.IsChecked == true ? 1 : 0;
            _data.BaseMusicEnabled = val;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-music-enabled-set", val);
        }

        // Set then preview, as PitHouse does.
        private void StartupMusicTrackCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            if (!(StartupMusicTrackCombo.SelectedItem is ComboBoxItem item
                  && item.Tag is string tag && int.TryParse(tag, out int index)))
                return;
            _data.BaseMusicIndex = index;
            if (_plugin.HardwareApplier.WriteIfBaseConnected("base-music-index-set", index))
                _plugin.HardwareApplier.WriteIfBaseConnected("base-music-preview", index);
        }

        private void StartupMusicTest_Click(object sender, RoutedEventArgs e)
        {
            int index = _data.BaseMusicIndex;
            if (index >= 1 && index <= 10)
                _plugin.HardwareApplier.WriteIfBaseConnected("base-music-preview", index);
        }

        private void StartupMusicVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int pct = (int)Math.Round(e.NewValue);
            int raw = (int)Math.Round(pct * 2.55);
            StartupMusicVolumeValue.Text = $"{pct}%";
            _data.BaseMusicVolume = raw;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-music-volume-set", raw);
        }

        // ===== Effect / damping / soft-limit sliders =====

        private void SpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int pct = (int)Math.Round(e.NewValue);
            int raw = pct * 10;
            SpeedValue.Text = $"{pct}%";
            _data.Speed = raw;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-speed", raw);
            _plugin.SaveSettings();
        }

        private void DamperSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int pct = (int)Math.Round(e.NewValue);
            int raw = pct * 10;
            DamperValue.Text = $"{pct}%";
            _data.Damper = raw;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-damper", raw);
            _plugin.SaveSettings();
        }

        private void FrictionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int pct = (int)Math.Round(e.NewValue);
            int raw = pct * 10;
            FrictionValue.Text = $"{pct}%";
            _data.Friction = raw;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-friction", raw);
            _plugin.SaveSettings();
        }

        private void InertiaSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int val = (int)Math.Round(e.NewValue);
            int raw = val * 10;
            InertiaValue.Text = $"{val}";
            _data.Inertia = raw;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-inertia", raw);
            _plugin.SaveSettings();
        }

        private void SpringSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int pct = (int)Math.Round(e.NewValue);
            int raw = pct * 10;
            SpringValue.Text = $"{pct}%";
            _data.Spring = raw;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-spring", raw);
            _plugin.SaveSettings();
        }

        private void GameDamperSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int pct = (int)Math.Round(e.NewValue);
            int raw = (int)Math.Round(pct * 2.55);
            GameDamperValue.Text = $"{pct}%";
            _data.GameDamper = raw;
            _plugin.HardwareApplier.WriteIfBaseConnected("main-set-damper-gain", raw);
            _plugin.SaveSettings();
        }

        private void GameFrictionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int pct = (int)Math.Round(e.NewValue);
            int raw = (int)Math.Round(pct * 2.55);
            GameFrictionValue.Text = $"{pct}%";
            _data.GameFriction = raw;
            _plugin.HardwareApplier.WriteIfBaseConnected("main-set-friction-gain", raw);
            _plugin.SaveSettings();
        }

        private void GameInertiaSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int pct = (int)Math.Round(e.NewValue);
            int raw = (int)Math.Round(pct * 2.55);
            GameInertiaValue.Text = $"{pct}%";
            _data.GameInertia = raw;
            _plugin.HardwareApplier.WriteIfBaseConnected("main-set-inertia-gain", raw);
            _plugin.SaveSettings();
        }

        private void GameSpringSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int pct = (int)Math.Round(e.NewValue);
            int raw = (int)Math.Round(pct * 2.55);
            GameSpringValue.Text = $"{pct}%";
            _data.GameSpring = raw;
            _plugin.HardwareApplier.WriteIfBaseConnected("main-set-spring-gain", raw);
            _plugin.SaveSettings();
        }

        private void SpeedDampingSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int val = (int)Math.Round(e.NewValue);
            SpeedDampingValue.Text = $"{val}%";
            _data.SpeedDamping = val;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-speed-damping", val);
            _plugin.SaveSettings();
        }

        private void SpeedDampingPointSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int val = (int)Math.Round(e.NewValue);
            SpeedDampingPointValue.Text = $"{val} kph";
            _data.SpeedDampingPoint = val;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-speed-damping-point", val);
            _plugin.SaveSettings();
        }

        private void NaturalInertiaSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int val = (int)Math.Round(e.NewValue);
            NaturalInertiaValue.Text = $"{val}";
            _data.NaturalInertia = val;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-natural-inertia", val);
            _plugin.SetActiveWheelNaturalInertia(val);
            _plugin.SaveSettings();
        }

        private void SoftLimitStiffnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int display = (int)Math.Round(e.NewValue);
            int raw = (int)Math.Round(display * (400.0 / 9.0) - (400.0 / 9.0) + 100.0);
            SoftLimitStiffnessValue.Text = $"{display}";
            _data.SoftLimitStiffness = raw;
            _plugin.HardwareApplier.WriteIfBaseConnected("base-soft-limit-stiffness", raw);
            _plugin.SaveSettings();
        }

        // ===== Restart =====

        private void SoftRebootButton_Click(object sender, RoutedEventArgs e)
        {
            var result = MessageBox.Show(
                Strings.Dialog_RestartWheelbase_Body,
                Strings.Dialog_RestartWheelbase_Caption,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes)
                return;
            _plugin.HardwareApplier.WriteIfBaseConnected("main-soft-reboot", 1);
        }
    }
}
