using System;
using System.Windows;
using System.Windows.Controls;
using Azom.Devices.MBooster;
using MozaControls;
using static Azom.UI.UiHelpers;

namespace Azom.UI
{
    /// <summary>
    /// Automatic bite point in the mBooster Pedal Feel card (see
    /// Plugin/AzomPlugin.MBoosterAutoBiteFeel.cs): Off, On (the peak at the calibrated
    /// bite point) or Manual (the peak where it's dragged). While it owns the
    /// selected clutch's curve, the graph shows the curve the pedal gets and
    /// holds its points except the template's: Before and After drag Width (X)
    /// and their own force (Y), the last point End, and on Manual the peak the
    /// bite point; the sliders follow. The presets are off, and Sensor Output
    /// Ratio stays at angle only. The stored curve is kept for when it's
    /// turned off.
    /// </summary>
    public partial class MBoosterSettingsPanel
    {
        // MBoosterAutoBiteMode's items.
        private const int AutoBiteOff = 0;
        private const int AutoBiteOn = 1;
        private const int AutoBiteManual = 2;

        // Whether the graph last showed the automatic or calibration's curve, so the stored one is
        // put back once when it stops applying.
        private bool _mboosterAutoBiteShown;

        // The automatic curve as last shown: its peak's node index and X, and
        // whether that was Manual's. -1 = the graph shows the stored curve.
        private int _autoBitePeakNode = -1;
        private int _autoBitePeakX;
        private bool _autoBiteShownManual;

        private AutoBiteGraph? _autoBiteGraph;

        /// <summary>The automatic bite point owns this pedal's curve: On or
        /// Manual, and an active clutch (the gate AzomPlugin.TryAutoBiteFeelCurve applies).</summary>
        private bool MBoosterAutoBiteActive(IMBoosterPedalConfig? fx) =>
            fx?.AutoBiteFeel?.Enabled == true
            && MBoosterSelectedPedalRole() == MBoosterRole.Clutch
            && (CurrentMBoosterController()?.IsAxisMotorized(_mboosterEffectPedalIndex) ?? false);

        /// <summary>The selected pedal is being calibrated, so the graph shows Linear.</summary>
        private bool MBoosterCalibrating =>
            CurrentMBoosterController() is { } c && _plugin.IsClutchCalibrating(c, _mboosterEffectPedalIndex);

        /// <summary>The stored curve isn't the one shown, so the graph can't edit it.</summary>
        private bool MBoosterFeelCurveHeld(IMBoosterPedalConfig? fx) => MBoosterAutoBiteActive(fx) || MBoosterCalibrating;

        /// <summary>Seed the Automatic bite point controls and the curve. Assumes
        /// the event suppressor is active.</summary>
        private void SeedMBoosterAutoBite(IMBoosterPedalConfig? fx)
        {
            var p = fx?.AutoBiteFeel;
            MBoosterAutoBiteMode.SelectedIndex = p?.Enabled != true ? AutoBiteOff : p.Manual ? AutoBiteManual : AutoBiteOn;
            SeedAutoBiteSliders(p);
            ApplyMBoosterAutoBiteState(fx, showCurve: true);
            OpenMBoosterSegment(fx);
        }

        private void SeedAutoBiteSliders(MBoosterAutoBiteFeel? p)
        {
            SeedAutoBiteSlider(MBoosterAutoBiteWidthSlider, MBoosterAutoBiteWidthValue,
                p?.WidthPct ?? MBoosterUiConstants.AutoBiteWidthDefaultPct);
            SeedAutoBiteSlider(MBoosterAutoBiteBeforeSlider, MBoosterAutoBiteBeforeValue,
                p?.BeforePct ?? MBoosterUiConstants.AutoBiteBeforeDefaultPct);
            SeedAutoBiteSlider(MBoosterAutoBiteAfterSlider, MBoosterAutoBiteAfterValue,
                p?.AfterPct ?? MBoosterUiConstants.AutoBiteAfterDefaultPct);
            SeedAutoBiteSlider(MBoosterAutoBiteEndSlider, MBoosterAutoBiteEndValue,
                p?.EndPct ?? MBoosterUiConstants.AutoBiteEndDefaultPct);
        }

        private static void SeedAutoBiteSlider(Slider slider, TextBox box, int v)
        {
            slider.Value = v;
            SetValueText(box, ((int)Math.Round(slider.Value)).ToString());
        }

        /// <summary>Lock what the automatic curve owns, show the bite point, and
        /// show the curve the pedal gets — every call while it applies, else
        /// when <paramref name="showCurve"/> or it just stopped applying. Assumes
        /// the event suppressor is active.</summary>
        private void ApplyMBoosterAutoBiteState(IMBoosterPedalConfig? fx, bool showCurve)
        {
            bool active = MBoosterAutoBiteActive(fx);
            bool held = MBoosterFeelCurveHeld(fx);
            MBoosterInputCurvePresetsPanel.IsEnabled = !held;
            MBoosterRatioSlider.IsEnabled = !active;
            MBoosterRatioValue.IsEnabled = !active;
            MBoosterAutoBiteSettingsPanel.IsEnabled = fx?.AutoBiteFeel?.Enabled == true;
            if (active)
            {
                MBoosterRatioSlider.Value = 0;
                SetValueText(MBoosterRatioValue, "0%");
            }
            var c = CurrentMBoosterController();
            double bite = fx != null && c != null
                ? _plugin.AutoBiteTravelPct(fx, c, _mboosterEffectPedalIndex) : double.NaN;
            MBoosterAutoBiteValue.Text = double.IsNaN(bite)
                ? "—" : (int)Math.Round(bite, MidpointRounding.AwayFromZero) + "%";
            if (showCurve || held || _mboosterAutoBiteShown) ShowMBoosterFeelCurve(fx);
            _mboosterAutoBiteShown = held;
            // After the curve, so the held points match it.
            MBoosterInputCurveEditor.DragOwner = held ? _autoBiteGraph ??= new AutoBiteGraph(this) : null;
            ShowMBoosterSegments(fx);
        }

        /// <summary>After a Sim Input Mapping edit: the automatic curve's peak
        /// sits where the mapping reaches the calibrated bite point. Manual's
        /// stays in travel.</summary>
        private void FollowMBoosterOutputMapping(IMBoosterPedalConfig s)
        {
            if (!MBoosterAutoBiteActive(s) || s.AutoBiteFeel?.IsManual == true) return;
            PushMBoosterFeelCurve(s);
            using (_suppressor.Begin()) ApplyMBoosterAutoBiteState(s, showCurve: false);
        }

        /// <summary>Put the curve the pedal gets into the editor's data-store
        /// sliders: Linear while calibrating, the automatic one when it applies,
        /// else the stored one (the Linear default where unset). Assumes the event suppressor is active.</summary>
        private void ShowMBoosterFeelCurve(IMBoosterPedalConfig? fx)
        {
            var c = CurrentMBoosterController();
            _autoBitePeakNode = -1;
            if (fx?.AutoBiteFeel is { } p && c != null
                && _plugin.TryAutoBiteFeelCurve(fx, c, _mboosterEffectPedalIndex, out var y, out var x, out float endY, out double bite))
            {
                _autoBitePeakNode = MBoosterAutoBiteCurve.PeakNode(bite, p.WidthPct);
                _autoBitePeakX = MBoosterAutoBiteCurve.PeakX(bite);
                _autoBiteShownManual = p.IsManual;
            }
            else
            {
                if (MBoosterCalibrating) fx = null;
                int n = MBoosterUiConstants.PedalFeelNodeCount;
                y = fx?.InputCurveY is float[] sy && sy.Length == n ? sy : MBoosterInputCurveDefault;
                x = fx?.InputCurveX is float[] sx && sx.Length == n ? sx : MBoosterInputCurveDefault;
                endY = fx?.InputCurveEndY ?? -1;
            }
            var ys = new[] { MBoosterInputY1Slider, MBoosterInputY2Slider, MBoosterInputY3Slider,
                             MBoosterInputY4Slider, MBoosterInputY5Slider, MBoosterInputY6Slider };
            var xs = new[] { MBoosterInputX1Slider, MBoosterInputX2Slider, MBoosterInputX3Slider,
                             MBoosterInputX4Slider, MBoosterInputX5Slider, MBoosterInputX6Slider };
            for (int i = 0; i < ys.Length; i++)
            {
                ys[i].Value = y[i];
                xs[i].Value = x[i];
            }
            MBoosterInputEndYSlider.Value = endY >= 0 ? endY : 100;
        }

        private void MBoosterAutoBiteMode_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || MBoosterAutoBiteMode.SelectedIndex < 0) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            int mode = MBoosterAutoBiteMode.SelectedIndex;
            var p = s.AutoBiteFeel ??= new MBoosterAutoBiteFeel();
            // Manual's first bite point is where On puts the peak.
            if (mode == AutoBiteManual && p.ManualBitePct < 0)
            {
                var c = CurrentMBoosterController();
                double calibrated = c != null ? _plugin.ClutchBiteTravelPct(s, c, _mboosterEffectPedalIndex) : double.NaN;
                p.ManualBitePct = double.IsNaN(calibrated)
                    ? MBoosterUiConstants.AutoBiteManualDefaultPct : MBoosterAutoBiteCurve.PeakX(calibrated);
            }
            p.Enabled = mode != AutoBiteOff;
            p.Manual = mode == AutoBiteManual;
            if (MBoosterAutoBiteActive(s))
            {
                // Angle only: see MBoosterCurveMath.EffectiveSensorRatioPct.
                s.SensorOutputRatioPct = 0;
                QueueMBoosterPedalFeelPush("angle-ratio",
                    (c, dev) => c.SendFloatWrite("mbooster-brake-angle-ratio", 0f, dev));
            }
            // On/Manual: the automatic curve once the bite point is known. Off:
            // the stored curve goes back. Never defaults over the unit's own.
            PushMBoosterFeelCurve(s, MBoosterFeelPushGuard.IfSetOrSent);
            _plugin.SaveSettings();
            using (_suppressor.Begin()) ApplyMBoosterAutoBiteState(s, showCurve: true);
            // Its angle-only Sensor Output Ratio moves the automatic deadzone.
            ApplyMBoosterAutoDeadzone();
        }

        private void MBoosterAutoBiteWidthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
            _slider.Int(e.NewValue, MBoosterAutoBiteWidthValue, "", v => SetMBoosterAutoBite(p => p.WidthPct = v));

        private void MBoosterAutoBiteBeforeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
            _slider.Int(e.NewValue, MBoosterAutoBiteBeforeValue, "", v => SetMBoosterAutoBite(p => p.BeforePct = v));

        private void MBoosterAutoBiteAfterSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
            _slider.Int(e.NewValue, MBoosterAutoBiteAfterValue, "", v => SetMBoosterAutoBite(p => p.AfterPct = v));

        private void MBoosterAutoBiteEndSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
            _slider.Int(e.NewValue, MBoosterAutoBiteEndValue, "", v => SetMBoosterAutoBite(p => p.EndPct = v));

        private void SetMBoosterAutoBite(Action<MBoosterAutoBiteFeel> set)
        {
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            set(s.AutoBiteFeel ??= new MBoosterAutoBiteFeel());
            if (!MBoosterAutoBiteActive(s)) return;
            PushMBoosterFeelCurve(s);
            using (_suppressor.Begin()) ApplyMBoosterAutoBiteState(s, showCurve: false);
        }

        // What a point of the shown automatic curve drags.
        private enum AutoBiteHandle { None, Before, Peak, After, End }

        private AutoBiteHandle AutoBiteHandleAt(int point)
        {
            // The stored curve, shown until the bite point is known, is held.
            if (_autoBitePeakNode < 0) return AutoBiteHandle.None;
            if (point == MozaCurveEditor.EndPoint) return AutoBiteHandle.End;
            if (point == _autoBitePeakNode - 1) return AutoBiteHandle.Before;
            if (point == _autoBitePeakNode + 1) return AutoBiteHandle.After;
            return point == _autoBitePeakNode && _autoBiteShownManual ? AutoBiteHandle.Peak : AutoBiteHandle.None;
        }

        /// <summary>A graph drag of one of the template's points: the peak moves
        /// Manual's bite point, Before and After set Width from their distance to
        /// the peak and their own force, the last point End.</summary>
        private void DragMBoosterAutoBite(AutoBiteHandle handle, double dataX, double storedY)
        {
            if (handle == AutoBiteHandle.None || _autoBitePeakNode < 0) return;
            var s = CurrentMBoosterEffectTarget();
            var p = s?.AutoBiteFeel;
            if (s == null || p == null || !MBoosterAutoBiteActive(s)) return;
            int x = (int)Math.Round(dataX, MidpointRounding.AwayFromZero);
            int y = double.IsNaN(storedY) ? -1 : (int)Math.Round(storedY, MidpointRounding.AwayFromZero);
            var was = (p.ManualBitePct, p.WidthPct, p.BeforePct, p.AfterPct, p.EndPct);
            switch (handle)
            {
                case AutoBiteHandle.Peak:
                    if (!p.IsManual) return;
                    p.ManualBitePct = MBoosterAutoBiteCurve.PeakX(x);
                    break;
                case AutoBiteHandle.Before:
                    // Past the start point it would only widen the After side.
                    p.WidthPct = AutoBiteWidth(_autoBitePeakX - Math.Max(1, x));
                    if (y >= 0) p.BeforePct = y;
                    break;
                case AutoBiteHandle.After:
                    p.WidthPct = AutoBiteWidth(Math.Min(99, x) - _autoBitePeakX);
                    if (y >= 0) p.AfterPct = y;
                    break;
                case AutoBiteHandle.End:
                    if (y >= 0) p.EndPct = y;
                    break;
            }
            if (was == (p.ManualBitePct, p.WidthPct, p.BeforePct, p.AfterPct, p.EndPct)) return;
            using (_suppressor.Begin())
            {
                SeedAutoBiteSliders(p);
                ApplyMBoosterAutoBiteState(s, showCurve: false);
            }
            PushMBoosterFeelCurve(s);
            _plugin.SaveSettings();
        }

        private static int AutoBiteWidth(int v) =>
            Math.Max(MBoosterUiConstants.AutoBiteWidthMinPct, Math.Min(MBoosterUiConstants.AutoBiteWidthMaxPct, v));

        /// <summary>Hands the Pedal Feel graph's drags of the automatic curve to
        /// the panel; the point a drag started on decides what it moves, as the
        /// nodes renumber when the peak or Width moves.</summary>
        private sealed class AutoBiteGraph : ICurveDragOwner
        {
            private readonly MBoosterSettingsPanel _panel;
            private AutoBiteHandle _dragging;

            public AutoBiteGraph(MBoosterSettingsPanel panel) => _panel = panel;

            public bool CanDrag(int point) => _panel.AutoBiteHandleAt(point) != AutoBiteHandle.None;

            public void BeginDrag(int point) => _dragging = _panel.AutoBiteHandleAt(point);

            public void Drag(double dataX, double storedY) => _panel.DragMBoosterAutoBite(_dragging, dataX, storedY);

            public void EndDrag() => _dragging = AutoBiteHandle.None;
        }
    }
}
