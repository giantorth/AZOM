using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using Azom.Devices.MBooster;
using MozaControls;
using static Azom.UI.UiHelpers;

namespace Azom.UI
{
    /// <summary>
    /// Effects on segments of the mBooster Pedal Feel graph: a click on the graph
    /// picks the segment, a second one on it lets it go; the controls below, shown
    /// while one is picked, edit that segment's Press or Release effect. Segments
    /// with an effect on are drawn as waves (MBoosterLineWave). Played by
    /// MBoosterEffectWorker.UpdateSegmentRequest.
    /// </summary>
    public partial class MBoosterSettingsPanel
    {
        // null = none selected.
        private MBoosterFeelSegment? _mboosterSegment;

        // The selected pedal's graph takes segment effects: an active clutch.
        private bool _mboosterSegmentsAvailable;

        private MBoosterSegmentEffectKind MBoosterSelectedSegmentKind =>
            MBoosterSegmentKind.SelectedIndex == 1 ? MBoosterSegmentEffectKind.Release : MBoosterSegmentEffectKind.Press;

        private void OnMBoosterFeelLineClicked(int line)
        {
            if (!_mboosterSegmentsAvailable) return;
            var clicked = MBoosterSegmentFeel.Of(line, _autoBitePeakNode);
            SelectMBoosterSegment(clicked == _mboosterSegment ? null : clicked);
            var fx = PeekMBoosterEffectTarget();
            using (_suppressor.Begin())
            {
                ShowMBoosterSegments(fx);
                OpenMBoosterSegment(fx);
            }
        }

        private void SelectMBoosterSegment(MBoosterFeelSegment? segment)
        {
            _mboosterSegment = segment;
            // Its toggle hides with the panel, so a running test would have no way off.
            if (segment == null && MBoosterSegmentTestToggle.IsChecked == true)
            {
                using (_suppressor.Begin()) MBoosterSegmentTestToggle.IsChecked = false;
                CurrentMBoosterController()?.SetSegmentTestActive(false, _mboosterEffectPedalIndex);
            }
            UpdateMBoosterSegmentPanelVisibility();
        }

        private void UpdateMBoosterSegmentPanelVisibility() =>
            MBoosterSegmentPanel.Visibility = _mboosterSegmentsAvailable && _mboosterSegment != null
                ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>Draw the graph's segments and show the selected one's travel. A
        /// selection the curve shown doesn't have is let go. Assumes the event
        /// suppressor is active.</summary>
        private void ShowMBoosterSegments(IMBoosterPedalConfig? fx)
        {
            if (!_mboosterSegmentsAvailable)
            {
                MBoosterInputCurveEditor.ShowLines(null, null);
                return;
            }
            int peakNode = _autoBitePeakNode;
            if (_mboosterSegment is { } held && MBoosterSegmentFeel.LineOf(held, peakNode) < 0)
                SelectMBoosterSegment(null);
            var selected = _mboosterSegment;
            var editor = MBoosterInputCurveEditor;
            var x = new[] { (float)editor.X1, (float)editor.X2, (float)editor.X3, (float)editor.X4, (float)editor.X5, (float)editor.X6 };
            double bite = peakNode >= 0 ? _autoBitePeakX
                : fx != null && CurrentMBoosterController() is { } c
                    ? _plugin.AutoBiteTravelPct(fx, c, _mboosterEffectPedalIndex) : double.NaN;
            editor.ShowLines(
                line => MBoosterSegmentFeel.Of(line, peakNode) == selected,
                line => MBoosterLineWave(fx, MBoosterSegmentFeel.Of(line, peakNode), peakNode, x, bite));

            if (selected is not { } segment) return;
            MBoosterSegmentRange.Text = MBoosterSegmentFeel.TryBounds(segment, peakNode, x, out double lo, out double hi)
                ? $"{lo:F0}–{hi:F0}%" : "—";
        }

        // The segment's effects as a wave: the stronger one's strength, tone and
        // Build-up, with an arrow to the end each one's stroke moves to. Null with none on.
        private static CurveLineWave? MBoosterLineWave(IMBoosterPedalConfig? fx, MBoosterFeelSegment segment,
            int peakNode, float[] x, double bite)
        {
            MBoosterSegmentEffect? On(MBoosterSegmentEffectKind kind) =>
                MBoosterSegmentEffect.Find(fx?.SegmentEffects, segment, kind) is { Enabled: true } e ? e : null;
            var press = On(MBoosterSegmentEffectKind.Press);
            var release = On(MBoosterSegmentEffectKind.Release);
            var drawn = press == null || (release != null && release.IntensityPct > press.IntensityPct) ? release : press;
            if (drawn == null) return null;

            bool bounded = MBoosterSegmentFeel.TryBounds(segment, peakNode, x, out double lo, out double hi);
            bool releasing = drawn.Kind == MBoosterSegmentEffectKind.Release;
            double Gain(double across01)
            {
                double travel = lo + (hi - lo) * across01;
                return MBoosterSegmentFeel.TryReach(lo, hi, travel, travel, bite, releasing, out double near01)
                    ? MBoosterSegmentFeel.BuildUp(drawn, near01) : 1;
            }
            return new CurveLineWave
            {
                Height01 = MBoosterSegmentFeel.Pct(drawn.IntensityPct),
                Pitch01 = MBoosterWavePitch(drawn),
                Gain = bounded ? Gain : null,
                ArrowAtStart = release != null,
                ArrowAtEnd = press != null,
            };
        }

        // Engine RPM's tone has no fixed Hz, so it is drawn as at these revs.
        private const double WaveRpm = 3000;

        // Where an effect's tone sits in the frequency range, by ratio: 0..1.
        private static double MBoosterWavePitch(MBoosterSegmentEffect e)
        {
            double hz = MBoosterUiConstants.BitePointToneHz(e.FrequencyMode, e.FrequencyHz, WaveRpm, e.RpmFractionPct);
            double lo = MBoosterUiConstants.BitePointFreqMinHz, hi = MBoosterUiConstants.BitePointFreqMaxHz;
            return Math.Log(Math.Max(lo, Math.Min(hi, hz)) / lo) / Math.Log(hi / lo);
        }

        private void RedrawMBoosterSegments()
        {
            using (_suppressor.Begin()) ShowMBoosterSegments(PeekMBoosterEffectTarget());
        }

        /// <summary>Show the selected segment, on the kind it has on; the kind shown
        /// stays when both or neither are. Assumes the event suppressor is active.</summary>
        private void OpenMBoosterSegment(IMBoosterPedalConfig? fx)
        {
            if (_mboosterSegment is not { } segment) return;
            bool On(MBoosterSegmentEffectKind kind) =>
                MBoosterSegmentEffect.Find(fx?.SegmentEffects, segment, kind)?.Enabled == true;
            bool press = On(MBoosterSegmentEffectKind.Press);
            if (press != On(MBoosterSegmentEffectKind.Release)) MBoosterSegmentKind.SelectedIndex = press ? 0 : 1;
            SeedMBoosterSegment(fx);
        }

        /// <summary>Seed the controls from the selected segment's effect, its kind's
        /// defaults where never set. Assumes the event suppressor is active.</summary>
        private void SeedMBoosterSegment(IMBoosterPedalConfig? fx)
        {
            if (_mboosterSegment is not { } segment) return;
            if (MBoosterSegmentKind.SelectedIndex < 0) MBoosterSegmentKind.SelectedIndex = 0;
            var kind = MBoosterSelectedSegmentKind;
            var e = MBoosterSegmentEffect.Find(fx?.SegmentEffects, segment, kind)
                    ?? MBoosterSegmentEffect.Create(segment, kind);
            MBoosterSegmentEnable.IsChecked = e.Enabled;
            MBoosterSegmentFrequencyMode.SelectedIndex = (int)e.FrequencyMode;
            ShowMBoosterSegmentFrequencyRows();
            Seed(MBoosterSegmentIntensitySlider, MBoosterSegmentIntensityValue, e.IntensityPct);
            Seed(MBoosterSegmentBuildUpSlider, MBoosterSegmentBuildUpValue, e.BuildUpPct);
            Seed(MBoosterSegmentRpmFractionSlider, MBoosterSegmentRpmFractionValue, e.RpmFractionPct);
            Seed(MBoosterSegmentFrequencySlider, MBoosterSegmentFrequencyValue, e.FrequencyHz);
            Seed(MBoosterSegmentJudderRateSlider, MBoosterSegmentJudderRateValue, e.JudderRateHz);
            Seed(MBoosterSegmentJudderDepthSlider, MBoosterSegmentJudderDepthValue, e.JudderDepthPct);
            Seed(MBoosterSegmentRoughnessSlider, MBoosterSegmentRoughnessValue, e.RoughnessPct);
            Seed(MBoosterSegmentHoldSlider, MBoosterSegmentHoldValue, e.HoldPct);
            Seed(MBoosterSegmentEngineLoadSlider, MBoosterSegmentEngineLoadValue, e.EngineLoadPct);

            static void Seed(Slider slider, TextBox box, int v)
            {
                slider.Value = v;
                SetValueText(box, slider.Value.ToString("F0"));
            }
        }

        private void ShowMBoosterSegmentFrequencyRows()
        {
            bool rpm = MBoosterSegmentFrequencyMode.SelectedIndex == (int)Devices.MBooster.MBoosterBitePointFrequencyMode.EngineRpm;
            MBoosterSegmentRpmFractionRow.Visibility = rpm ? Visibility.Visible : Visibility.Collapsed;
            MBoosterSegmentFrequencyRow.Visibility = rpm ? Visibility.Collapsed : Visibility.Visible;
        }

        // Edit the selected segment's effect, adding it first where never set.
        private void SetMBoosterSegment(Action<MBoosterSegmentEffect> set)
        {
            if (_mboosterSegment is not { } segment) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            var kind = MBoosterSelectedSegmentKind;
            var e = MBoosterSegmentEffect.Find(s.SegmentEffects, segment, kind);
            if (e == null)
            {
                e = MBoosterSegmentEffect.Create(segment, kind);
                set(e);
                // The effect worker reads the list without a lock.
                s.SegmentEffects = new List<MBoosterSegmentEffect>(s.SegmentEffects ?? new List<MBoosterSegmentEffect>()) { e };
                return;
            }
            set(e);
        }

        private void MBoosterSegmentKind_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || MBoosterSegmentKind.SelectedIndex < 0) return;
            using (_suppressor.Begin()) SeedMBoosterSegment(PeekMBoosterEffectTarget());
        }

        private void MBoosterSegmentEnable_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            SetMBoosterSegment(x => x.Enabled = MBoosterSegmentEnable.IsChecked == true);
            _plugin.SaveSettings();
            RedrawMBoosterSegments();
        }

        private void MBoosterSegmentTestToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            CurrentMBoosterController()?.SetSegmentTestActive(MBoosterSegmentTestToggle.IsChecked == true, _mboosterEffectPedalIndex);
        }

        private void MBoosterSegmentFrequencyMode_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || MBoosterSegmentFrequencyMode.SelectedIndex < 0) return;
            SetMBoosterSegment(x => x.FrequencyMode = (Devices.MBooster.MBoosterBitePointFrequencyMode)MBoosterSegmentFrequencyMode.SelectedIndex);
            _plugin.SaveSettings();
            ShowMBoosterSegmentFrequencyRows();
            RedrawMBoosterSegments();
        }

        private void MBoosterSegmentIntensitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
            _slider.Int(e.NewValue, MBoosterSegmentIntensityValue, "", v =>
            {
                SetMBoosterSegment(x => x.IntensityPct = v);
                RedrawMBoosterSegments();
            });

        private void MBoosterSegmentBuildUpSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
            _slider.Int(e.NewValue, MBoosterSegmentBuildUpValue, "", v =>
            {
                SetMBoosterSegment(x => x.BuildUpPct = v);
                RedrawMBoosterSegments();
            });

        private void MBoosterSegmentRpmFractionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
            _slider.Int(e.NewValue, MBoosterSegmentRpmFractionValue, "", v =>
            {
                SetMBoosterSegment(x => x.RpmFractionPct = v);
                RedrawMBoosterSegments();
            });

        private void MBoosterSegmentFrequencySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
            _slider.Int(e.NewValue, MBoosterSegmentFrequencyValue, "", v =>
            {
                SetMBoosterSegment(x => x.FrequencyHz = v);
                RedrawMBoosterSegments();
            });

        private void MBoosterSegmentJudderRateSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
            _slider.Int(e.NewValue, MBoosterSegmentJudderRateValue, "", v => SetMBoosterSegment(x => x.JudderRateHz = v));

        private void MBoosterSegmentJudderDepthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
            _slider.Int(e.NewValue, MBoosterSegmentJudderDepthValue, "", v => SetMBoosterSegment(x => x.JudderDepthPct = v));

        private void MBoosterSegmentRoughnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
            _slider.Int(e.NewValue, MBoosterSegmentRoughnessValue, "", v => SetMBoosterSegment(x => x.RoughnessPct = v));

        private void MBoosterSegmentHoldSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
            _slider.Int(e.NewValue, MBoosterSegmentHoldValue, "", v => SetMBoosterSegment(x => x.HoldPct = v));

        private void MBoosterSegmentEngineLoadSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
            _slider.Int(e.NewValue, MBoosterSegmentEngineLoadValue, "", v => SetMBoosterSegment(x => x.EngineLoadPct = v));
    }
}
