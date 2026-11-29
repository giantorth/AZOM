using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using MozaPlugin.Devices;
using MozaPlugin.Resources;
using MozaPlugin.Telemetry;
using MozaPlugin.Telemetry.Dashboard;
using MozaPlugin.Telemetry.Era;
using MozaPlugin.UI;
using SimHub.Plugins.OutputPlugins.Dash.GLCDTemplating;
using SimHub.Plugins.OutputPlugins.Dash.TemplatingCommon;
using SimHub.Plugins.OutputPlugins.EditorControls;
using SimHub.Plugins.OutputPlugins.GraphicalDash.Models;
using static MozaPlugin.UI.UiHelpers;
using SerialTrafficCapture = MozaPlugin.Diagnostics.SerialTrafficCapture;
using CaptureRedactor = MozaPlugin.Diagnostics.CaptureRedactor;
using MozaPlugin.Devices.MBooster;

namespace MozaPlugin.UI
{
    public partial class SettingsControl : UserControl
    {

        // Output curve — device calibration, the registers Pit House drives
        // (moza-simulator bridge, 2026-10-10): y1..y5 (mbooster-{role}-y1..y5)
        // evenly spaced from range start (Min, mbooster-{role}-min) to range
        // end (Max), output 0 below the start. Stored in HardwareCurveY/Min/
        // Max, the same fields the Pedals tab edits for a passive pedal.
        // Presets are PedalCurvePresets, Pit House's own set.
        private void SetMBoosterCurveY()
        {
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            var curve = new[]
            {
                (float)Math.Round(MBoosterY2Slider.Value), (float)Math.Round(MBoosterY3Slider.Value),
                (float)Math.Round(MBoosterY4Slider.Value), (float)Math.Round(MBoosterY5Slider.Value),
                (float)Math.Round(MBoosterY6Slider.Value),
            };
            MozaMBoosterRegistry.PinOutputMapping(s, MBoosterReportedOutput());
            s.HardwareCurveY = curve;
            string? prefix = MBoosterSelectedPedalRolePrefix();
            if (prefix == null) return;
            // One key for all five, so a drag across nodes stays latest-wins;
            // only the points the unit doesn't already report go out, as Pit
            // House sends just the point dragged.
            QueueMBoosterCalibPush($"mbooster-{prefix}-curve", (c, dev) =>
            {
                for (int i = 0; i < 5; i++)
                {
                    string name = $"mbooster-{prefix}-y{i + 1}";
                    if (!c.UnitHoldsFloat(dev, name, curve[i]))
                        c.SendFloatWrite(name, curve[i], dev);
                }
            });
        }

        private void SetMBoosterRangeEnd(bool isMin, double value)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            int v = (int)Math.Round(value);
            MozaMBoosterRegistry.PinOutputMapping(s, MBoosterReportedOutput());
            if (isMin) s.Min = v; else s.Max = v;
            _plugin.SaveSettings();
            string? prefix = MBoosterSelectedPedalRolePrefix();
            if (prefix == null) return;
            string field = isMin ? "min" : "max";
            QueueMBoosterCalibPush($"mbooster-{prefix}-{field}",
                (c, dev) => c.SendIntWrite($"mbooster-{prefix}-{field}", v, dev));
        }

        /// <summary>Seed the output curve and range
        /// (<see cref="MozaMBoosterRegistry.ResolveOutputMapping"/>). Assumes
        /// the event suppressor is active.</summary>
        private void SeedMBoosterOutputCurve(IMBoosterPedalConfig? fx)
        {
            MozaMBoosterRegistry.ResolveOutputMapping(fx, MBoosterReportedOutput(), out int lo, out int hi, out float[] curve);
            MBoosterRangeStartSlider.Value = Clamp(lo, 0, 100);
            MBoosterRangeEndSlider.Value = Clamp(hi, 0, 100);
            var ySliders = new[] { MBoosterY2Slider, MBoosterY3Slider, MBoosterY4Slider, MBoosterY5Slider, MBoosterY6Slider };
            for (int i = 0; i < 5; i++)
                SetDataSlider(ySliders[i], (int)Math.Round(curve[i]), 0, 100);
            MBoosterY1Slider.Value = 0;
        }

        /// <summary>The selected pedal's output registers as its unit reports
        /// them ("min", "max", "y1".."y5"; -1 unknown).</summary>
        private Func<string, int> MBoosterReportedOutput()
        {
            var c = CurrentMBoosterController();
            string? prefix = MBoosterSelectedPedalRolePrefix();
            byte dev = 0;
            bool haveDev = c != null && prefix != null && c.TryCalibDeviceForAxis(_mboosterEffectPedalIndex, out dev);
            return field => haveDev ? c!.OutputRegisterValue(dev, $"mbooster-{prefix}-{field}") : -1;
        }

        /// <summary>The selected pedal's Pedal Feel register (full command
        /// name) as its unit reports it; -1 unknown, or when this pedal
        /// doesn't own the unit's singleton registers.</summary>
        private Func<string, int> MBoosterReportedPedalFeel()
        {
            var c = CurrentMBoosterController();
            byte dev = 0;
            bool haveDev = c != null && c.OwnsSingletonRegisters(_mboosterEffectPedalIndex)
                && TryMBoosterCalibDevice(c, _mboosterEffectPedalIndex, out dev);
            return name => haveDev ? c!.OutputRegisterValue(dev, name) : -1;
        }

        /// <summary>The selected pedal's own End of Travel (screw mm) and Max
        /// Threshold (kg) as its unit reports them, Brake Fade's override
        /// excluded (<see cref="MBoosterDeviceController.UnfadedTravelEndMm"/>);
        /// -1 unknown, or when this pedal doesn't own the unit's singleton
        /// registers.</summary>
        private (float TravelEndMm, float ThresholdKg) MBoosterUnfadedReadback()
        {
            var c = CurrentMBoosterController();
            if (c == null || !c.OwnsSingletonRegisters(_mboosterEffectPedalIndex)
                || !TryMBoosterCalibDevice(c, _mboosterEffectPedalIndex, out byte dev))
                return (-1, -1);
            return (c.UnfadedTravelEndMm(dev), c.UnfadedThresholdKg(dev));
        }

        private void MBoosterRangeStartSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => SetMBoosterRangeEnd(true, e.NewValue);
        private void MBoosterRangeEndSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => SetMBoosterRangeEnd(false, e.NewValue);

        /// <summary>The wire-command role prefix (throttle/brake/clutch) for the
        /// currently-selected config pedal, or null if it has no game role.</summary>
        private string? MBoosterSelectedPedalRolePrefix()
        {
            var role = MBoosterSelectedPedalRole();
            return role == global::MozaPlugin.Devices.MBooster.MBoosterRole.Throttle ? "throttle"
                 : role == global::MozaPlugin.Devices.MBooster.MBoosterRole.Brake ? "brake"
                 : role == global::MozaPlugin.Devices.MBooster.MBoosterRole.Clutch ? "clutch" : null;
        }

        /// <summary>The currently-selected config pedal's role; Disabled when no
        /// device is selected.</summary>
        private global::MozaPlugin.Devices.MBooster.MBoosterRole MBoosterSelectedPedalRole()
        {
            var s = CurrentMBoosterSettings();
            var c = CurrentMBoosterController();
            if (s == null || c == null) return global::MozaPlugin.Devices.MBooster.MBoosterRole.Disabled;
            return c.AxisRole(_mboosterEffectPedalIndex, s);
        }

        private void MBoosterY2Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnIntSliderChanged(e.NewValue, _ => SetMBoosterCurveY());
        private void MBoosterY3Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnIntSliderChanged(e.NewValue, _ => SetMBoosterCurveY());
        private void MBoosterY4Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnIntSliderChanged(e.NewValue, _ => SetMBoosterCurveY());
        private void MBoosterY5Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnIntSliderChanged(e.NewValue, _ => SetMBoosterCurveY());
        private void MBoosterY6Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnIntSliderChanged(e.NewValue, _ => SetMBoosterCurveY());

        // Y only, as Pit House's preset buttons (Linear: y1..y4 alone, the
        // range untouched).
        private void ApplyMBoosterCurvePreset(int[] curve)
        {
            if (CurrentMBoosterEffectTarget() == null) return;
            using (_suppressor.Begin())
            {
                MBoosterY2Slider.Value = curve[0];
                MBoosterY3Slider.Value = curve[1];
                MBoosterY4Slider.Value = curve[2];
                MBoosterY5Slider.Value = curve[3];
                MBoosterY6Slider.Value = curve[4];
            }
            SetMBoosterCurveY();
            _plugin.SaveSettings();
        }

        private void MBoosterCurvePreset_Linear(object s, RoutedEventArgs e)      => ApplyMBoosterCurvePreset(PedalCurvePresets[0]);
        private void MBoosterCurvePreset_SCurve(object s, RoutedEventArgs e)      => ApplyMBoosterCurvePreset(PedalCurvePresets[1]);
        private void MBoosterCurvePreset_Exponential(object s, RoutedEventArgs e) => ApplyMBoosterCurvePreset(PedalCurvePresets[2]);
        private void MBoosterCurvePreset_Parabolic(object s, RoutedEventArgs e)   => ApplyMBoosterCurvePreset(PedalCurvePresets[3]);

        // Pedal Feel curve presets — the 6 interior nodes. The graph is 8
        // points: (0,0) (Deadzone), these 6 evenly spaced, and the last point
        // at X=100, which every preset puts back at 100% (Max Force). Each
        // preset is the 5-point PedalCurvePresets shape (which spans that
        // same 0-100 square) resampled at k/7 for k=1..6 — see
        // MozaMBoosterRegistry.FeelCurveFractions.
        private static readonly int[][] MBoosterInputCurvePresets =
        {
            new[] { 14, 29, 43, 57, 71, 86 }, // Linear
            new[] { 5, 12, 30, 70, 88, 95 },  // S Curve
            new[] { 4, 9, 16, 25, 41, 66 },   // Exponential
            new[] { 34, 59, 75, 84, 91, 96 }, // Parabolic
        };

        // The curve's fixed X breakpoints, as a percentage. Derived straight
        // from FeelCurveFractions so the two can never drift apart again —
        // Linear above is the identity over these, and a preset click resets
        // dragged X positions back to them.
        private static readonly float[] MBoosterInputCurveDefault =
            Array.ConvertAll(
                global::MozaPlugin.Devices.MBooster.MozaMBoosterRegistry.FeelCurveFractions,
                f => (float)Math.Round(f * 100.0));

        // Pedal Feel input curve — CONFIRMED real hardware calibration (see
        // MozaMBoosterRegistry.ComputeFeelCurveY and
        // MBoosterDeviceController.PushFeelCurveResync): its 6 nodes (0-100%
        // of the Deadzone-Max Force span) populate mbooster-brake-
        // feelcurve-1..6 directly. Every edit here calls PushMBoosterFeelCurve.
        private void SetMBoosterInputCurveY(int index, float v)
        {
            var s = CurrentMBoosterEffectTarget();
            if (s == null || MBoosterAutoBiteActive(s)) return;
            int n = global::MozaPlugin.Devices.MBooster.MBoosterUiConstants.PedalFeelNodeCount;
            if (s.InputCurveY == null || s.InputCurveY.Length != n)
                s.InputCurveY = Array.ConvertAll(MBoosterInputCurvePresets[0], x => (float)x);
            s.InputCurveY[index] = v;
            PushMBoosterFeelCurve(s);
        }

        private void MBoosterInputY1Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnDataSliderChanged(e.NewValue, MBoosterUiConstants.PedalFeelYDecimals, v => SetMBoosterInputCurveY(0, (float)v));
        private void MBoosterInputY2Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnDataSliderChanged(e.NewValue, MBoosterUiConstants.PedalFeelYDecimals, v => SetMBoosterInputCurveY(1, (float)v));
        private void MBoosterInputY3Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnDataSliderChanged(e.NewValue, MBoosterUiConstants.PedalFeelYDecimals, v => SetMBoosterInputCurveY(2, (float)v));
        private void MBoosterInputY4Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnDataSliderChanged(e.NewValue, MBoosterUiConstants.PedalFeelYDecimals, v => SetMBoosterInputCurveY(3, (float)v));
        private void MBoosterInputY5Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnDataSliderChanged(e.NewValue, MBoosterUiConstants.PedalFeelYDecimals, v => SetMBoosterInputCurveY(4, (float)v));
        private void MBoosterInputY6Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnDataSliderChanged(e.NewValue, MBoosterUiConstants.PedalFeelYDecimals, v => SetMBoosterInputCurveY(5, (float)v));

        // Pedal Feel node X position (0-100% of the Deadzone-Max Force span)
        // — CONFIRMED real hardware calibration alongside InputCurveY (see
        // MBoosterDeviceSettings.InputCurveX and
        // MBoosterDeviceController.PushFeelCurveResync): every edit here
        // pushes the same atomic (X, Y) resync SetMBoosterInputCurveY does.
        private void SetMBoosterInputCurveX(int index, int v)
        {
            var s = CurrentMBoosterEffectTarget();
            if (s == null || MBoosterAutoBiteActive(s)) return;
            int n = global::MozaPlugin.Devices.MBooster.MBoosterUiConstants.PedalFeelNodeCount;
            if (s.InputCurveX == null || s.InputCurveX.Length != n)
                s.InputCurveX = Array.ConvertAll(MBoosterInputCurvePresets[0], x => (float)x);
            s.InputCurveX[index] = v;
            PushMBoosterFeelCurve(s);
        }

        private void MBoosterInputX1Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnIntSliderChanged(e.NewValue, v => SetMBoosterInputCurveX(0, v));
        private void MBoosterInputX2Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnIntSliderChanged(e.NewValue, v => SetMBoosterInputCurveX(1, v));
        private void MBoosterInputX3Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnIntSliderChanged(e.NewValue, v => SetMBoosterInputCurveX(2, v));
        private void MBoosterInputX4Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnIntSliderChanged(e.NewValue, v => SetMBoosterInputCurveX(3, v));
        private void MBoosterInputX5Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnIntSliderChanged(e.NewValue, v => SetMBoosterInputCurveX(4, v));
        private void MBoosterInputX6Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnIntSliderChanged(e.NewValue, v => SetMBoosterInputCurveX(5, v));

        // The graph's last point (see MBoosterDeviceSettings.InputCurveEndY) —
        // moves on its own; only the Max Force slider rescales the graph.
        private void MBoosterInputEndYSlider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => OnDataSliderChanged(e.NewValue, MBoosterUiConstants.PedalFeelYDecimals, v =>
        {
            var cfg = CurrentMBoosterEffectTarget();
            if (cfg == null || MBoosterAutoBiteActive(cfg)) return;
            cfg.InputCurveEndY = (float)v;
            PushMBoosterFeelCurve(cfg);
        });

        private void ApplyMBoosterInputCurvePreset(int[] curve)
        {
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            int n = global::MozaPlugin.Devices.MBooster.MBoosterUiConstants.PedalFeelNodeCount;
            if (s.InputCurveY == null || s.InputCurveY.Length != n) s.InputCurveY = new float[n];
            // Presets are a clean, standard shape — reset any dragged X
            // positions back to the fixed breakpoints too (same convention
            // as ApplyMBoosterCurvePreset for Sim Input Mapping).
            s.InputCurveX = null;
            s.InputCurveEndY = -1;
            using (_suppressor.Begin())
            {
                MBoosterInputEndYSlider.Value = 100;
                MBoosterInputY1Slider.Value = curve[0];
                MBoosterInputY2Slider.Value = curve[1];
                MBoosterInputY3Slider.Value = curve[2];
                MBoosterInputY4Slider.Value = curve[3];
                MBoosterInputY5Slider.Value = curve[4];
                MBoosterInputY6Slider.Value = curve[5];
                MBoosterInputX1Slider.Value = MBoosterInputCurveDefault[0];
                MBoosterInputX2Slider.Value = MBoosterInputCurveDefault[1];
                MBoosterInputX3Slider.Value = MBoosterInputCurveDefault[2];
                MBoosterInputX4Slider.Value = MBoosterInputCurveDefault[3];
                MBoosterInputX5Slider.Value = MBoosterInputCurveDefault[4];
                MBoosterInputX6Slider.Value = MBoosterInputCurveDefault[5];
            }
            for (int i = 0; i < n; i++)
                s.InputCurveY[i] = curve[i];
            PushMBoosterFeelCurve(s);
            _plugin.SaveSettings();
        }

        private void MBoosterInputCurvePreset_Linear(object s, RoutedEventArgs e)      => ApplyMBoosterInputCurvePreset(MBoosterInputCurvePresets[0]);
        private void MBoosterInputCurvePreset_SCurve(object s, RoutedEventArgs e)      => ApplyMBoosterInputCurvePreset(MBoosterInputCurvePresets[1]);
        private void MBoosterInputCurvePreset_Exponential(object s, RoutedEventArgs e) => ApplyMBoosterInputCurvePreset(MBoosterInputCurvePresets[2]);
        private void MBoosterInputCurvePreset_Parabolic(object s, RoutedEventArgs e)   => ApplyMBoosterInputCurvePreset(MBoosterInputCurvePresets[3]);

        // Start/End of pedal travel (mm) — a real hardware calibration
        // write, reverse-engineered from two real Pit House USB captures:
        // wire commands mbooster-brake-travel-start/-end (cmdIds 0x84/0x85),
        // 2-byte ints, same shape as Min/Max. See
        // MozaMBoosterProtocol.EncodeTravelMm and
        // docs/protocol/devices/mbooster.md "Pedal Feel". MozaRangeSlider
        // has no built-in "changed" CLR event (its Low/HighValue are plain
        // DPs), so it raises RangeChanged instead of the ValueChanged the
        // other mBooster sliders use.
        /// <summary>Motor/config device id for the currently-selected mBooster
        /// pedal's PHYSICAL (per-unit) calibration writes — travel, endstop,
        /// max threshold, sensor ratio, curve7 — routed by ROLE through the
        /// calibration-derived chain map (same as the effect worker; see
        /// MBoosterDeviceController.MotorDeviceForRole), NOT the raw HID axis.
        /// The motor/config device id follows the chain plug position, which
        /// doesn't match the HID axis order, so an axis-index device sends
        /// these to the wrong physical pedal. Falls back to the axis device
        /// until the map resolves. (Direction/Min/Max/output-curve stay on the
        /// host 0x12, which aggregates the output mapping.)</summary>
        private static bool TryMBoosterCalibDevice(global::MozaPlugin.Devices.MBooster.MBoosterDeviceController? controller, int axisIndex, out byte dev)
        {
            dev = global::MozaPlugin.Protocol.MozaProtocol.DeviceMain;
            if (controller == null) return false;
            // Resolves against the CONNECTED axis count, not the raw HID axis
            // count — same fix as MBoosterSelectedPedalRolePrefix. Otherwise
            // a chain-capable hub with fewer pedals wired than raw axis slots
            // falls into ResolveAxisRole's axis-order fallback here too,
            // routing calibration writes (Travel/Endstop/Max Threshold/
            // Sensor Ratio) to the wrong physical MotorDeviceForRole. The
            // resolution now lives on the controller so the connect-time apply
            // and MBoosterCalibrationRunner share this exact path. False while
            // a chained pedal's unit is unplaced: the value is saved and the
            // RoutingResolved re-apply pushes it.
            return controller.TryCalibDeviceForAxis(axisIndex, out dev);
        }

        /// <summary>
        /// Park a slider-driven mBooster calibration write on the selected
        /// pedal's own unit, coalesced so a drag emits one write set instead
        /// of one per tick (see MBoosterDeviceController.QueueCalibWrite).
        /// </summary>
        private void QueueMBoosterCalibPush(string key, Action<MBoosterDeviceController, byte> push)
        {
            var controller = CurrentMBoosterController();
            if (controller == null) return;
            if (!TryMBoosterCalibDevice(controller, _mboosterEffectPedalIndex, out byte dev)) return;
            controller.QueueCalibWrite($"{dev:x2}:{key}", () => push(controller, dev));
        }

        /// <summary>
        /// Park a PEDAL FEEL write — Travel / End Stop / Natural Friction /
        /// Segmented Damping / Deadzone-Max Force-feel curve. These live on
        /// brake-named SINGLETON cmdIds with no per-pedal selector, so they
        /// can only configure the pedal that owns that hardware. Pushing them
        /// from a PASSIVE pedal's config doesn't configure that pedal — it
        /// overwrites the ACTIVE pedal's registers (bundle J5PSSQG8: selecting
        /// a passive pedal's page pushed its stored values over the brake's
        /// real ones ~400ms later, so nothing the user set ever stuck). Same
        /// gate ApplyMBoosterToHardware applies on connect; this closes the
        /// live-UI path it never covered.
        /// </summary>
        private void QueueMBoosterPedalFeelPush(string key, Action<MBoosterDeviceController, byte> push)
        {
            var controller = CurrentMBoosterController();
            if (controller == null) return;
            if (!controller.OwnsSingletonRegisters(_mboosterEffectPedalIndex)) return;
            if (!TryMBoosterCalibDevice(controller, _mboosterEffectPedalIndex, out byte dev)) return;
            controller.QueueCalibWrite($"{dev:x2}:{key}", () => push(controller, dev));
        }

        /// <summary>
        /// Park a Deadzone/Max Force write (cmdId 0xAB selectors 0x07-0x0E) —
        /// separate from <see cref="QueueMBoosterCalibPush"/> because neither
        /// capture that confirmed this family (max-force-24-75-128-166-200
        /// .pcapng, deadzone-0-5-11-14.pcapng) included the curve7-1..6
        /// resync that helper tacks on for every other calibration write, so
        /// reusing it here would send frames Pit House itself never sends
        /// for this field. Uses the CURRENT value of whichever of the two
        /// fields didn't just change, since the device has no partial-update
        /// form for this 8-value family — see
        /// MBoosterDeviceController.PushFeelCurveResync.
        /// </summary>
        private void PushMBoosterFeelCurve(IMBoosterPedalConfig s,
            global::MozaPlugin.Devices.MBooster.MBoosterFeelPushGuard guard = global::MozaPlugin.Devices.MBooster.MBoosterFeelPushGuard.None)
        {
            var controller = CurrentMBoosterController();
            if (controller == null) return;
            PushMBoosterFeelCurve(s, controller, _mboosterEffectPedalIndex, guard);
        }

        /// <summary>
        /// Axis-explicit overload — used when the write must target a
        /// SPECIFIC pedal that isn't necessarily the one currently selected
        /// in the UI (e.g. clamping Max Force/Deadzone into range right after
        /// a role change, before the user has selected that row). The
        /// zero-arg overload above delegates here using the currently
        /// selected controller/axis.
        /// </summary>
        private void PushMBoosterFeelCurve(IMBoosterPedalConfig s, global::MozaPlugin.Devices.MBooster.MBoosterDeviceController controller, int axisIndex,
            global::MozaPlugin.Devices.MBooster.MBoosterFeelPushGuard guard = global::MozaPlugin.Devices.MBooster.MBoosterFeelPushGuard.None)
        {
            // Singleton Pedal Feel hardware — see QueueMBoosterPedalFeelPush.
            if (!controller.IsAxisMotorized(axisIndex)) return;
            if (!TryMBoosterCalibDevice(controller, axisIndex, out byte dev)) return;
            // Resolved when the coalesced write runs: the automatic bite point
            // curve when it applies, else the stored one.
            var plugin = _plugin;
            controller.QueueCalibWrite($"{dev:x2}:feel-curve", () =>
                plugin.PushResolvedFeelCurve(s, controller, axisIndex, dev, guard: guard));
        }

        private void MBoosterTravelRangeSlider_RangeChanged(object sender, EventArgs e)
        {
            // View-only, so it also follows suppressed seeds.
            UpdateMBoosterTravelSpan();
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            float startMm = (float)MBoosterTravelRangeSlider.LowValue;
            float endMm = (float)MBoosterTravelRangeSlider.HighValue;
            bool startChanged = startMm != s.TravelStartMm, endChanged = endMm != s.TravelEndMm;
            s.TravelStartMm = startMm;
            s.TravelEndMm = endMm;
            _plugin.SaveSettings();
            if (!startChanged && !endChanged) return;

            // Pit House (moza-simulator bridge, 2026-09-29): a start change
            // is 0x84 alone, an end change 0x85 alone, each followed by the
            // full feel curve with every X. Ends moved within one coalesced
            // drag accumulate per unit.
            var controller = CurrentMBoosterController();
            if (controller == null) return;
            if (!controller.OwnsSingletonRegisters(_mboosterEffectPedalIndex)) return;
            if (!TryMBoosterCalibDevice(controller, _mboosterEffectPedalIndex, out byte dev)) return;
            lock (_mboosterTravelDirty)
            {
                _mboosterTravelDirty.TryGetValue(dev, out var d);
                _mboosterTravelDirty[dev] = (d.Start || startChanged, d.End || endChanged);
            }
            var plugin = _plugin;
            int axis = _mboosterEffectPedalIndex;
            controller.QueueCalibWrite($"{dev:x2}:travel", () =>
            {
                (bool Start, bool End) dirty;
                lock (_mboosterTravelDirty)
                {
                    _mboosterTravelDirty.TryGetValue(dev, out dirty);
                    _mboosterTravelDirty.Remove(dev);
                }
                if (dirty.Start)
                    controller.SendIntWrite("mbooster-brake-travel-start",
                        global::MozaPlugin.Protocol.MozaMBoosterProtocol.EncodeTravelMm(startMm), dev);
                if (dirty.End)
                    controller.SendIntWrite("mbooster-brake-travel-end",
                        global::MozaPlugin.Protocol.MozaMBoosterProtocol.EncodeTravelMm(endMm), dev);
                // Never push default feel values over the unit's own.
                plugin.PushResolvedFeelCurve(s, controller, axis, dev, allX: true,
                    guard: global::MozaPlugin.Devices.MBooster.MBoosterFeelPushGuard.IfSet);
            });
        }

        // Travel ends changed since the last flushed push, per unit.
        private readonly Dictionary<byte, (bool Start, bool End)> _mboosterTravelDirty =
            new Dictionary<byte, (bool Start, bool End)>();

        /// <summary>Usable travel in arc mm, from the ends the slider shows.</summary>
        private void UpdateMBoosterTravelSpan()
        {
            var slider = MBoosterTravelRangeSlider;
            if (slider == null || MBoosterTravelSpanValue == null) return;
            double start = Math.Max(slider.Minimum, Math.Min(slider.Maximum, slider.LowValue));
            double end = Math.Max(slider.Minimum, Math.Min(slider.Maximum, slider.HighValue));
            MBoosterTravelSpanValue.Text = MBoosterTravelArc.ShownSpanMm(start, end)
                .ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
            UpdateMBoosterRescaleGain();
        }

        /// <summary>Rescale Effects' multiplier for the span the slider shows,
        /// dimmed while the toggle is off.</summary>
        private void UpdateMBoosterRescaleGain()
        {
            var slider = MBoosterTravelRangeSlider;
            if (slider == null || MBoosterRescaleGainValue == null) return;
            double start = Math.Max(slider.Minimum, Math.Min(slider.Maximum, slider.LowValue));
            double end = Math.Max(slider.Minimum, Math.Min(slider.Maximum, slider.HighValue));
            double gain = global::MozaPlugin.Devices.MBooster.MBoosterEffectWorker.TravelSpanGain(start, end);
            MBoosterRescaleGainValue.Text = "×" + gain.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
            MBoosterRescaleGainValue.Opacity = MBoosterRescaleEffectsEnable?.IsChecked == true ? 1.0 : 0.4;
        }

        private void MBoosterRescaleEffectsEnable_Changed(object sender, RoutedEventArgs e)
        {
            // View-only, so it also follows suppressed seeds.
            UpdateMBoosterRescaleGain();
            if (_suppressEvents) return;
            _plugin.MBoosterRescaleEffects = MBoosterRescaleEffectsEnable.IsChecked == true;
        }

        // Deadzone at the start of pedal travel (0..37kg Brake) — CONFIRMED real
        // hardware calibration (mbooster-brake-deadzone, cmdId 0xAB selector
        // 0x07), reverse-engineered from deadzone-0-5-11-14.pcapng (bug
        // bundle 5VR5AQ8Y). See MBoosterDeviceController.PushFeelCurveResync
        // and PushMBoosterFeelCurve. Decimal precision (0.1kg ticks), so this
        // doesn't reuse OnIntSliderChanged (which rounds to whole numbers
        // like the other mBooster sliders).
        private void MBoosterDeadzoneSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            // View-only, so it also follows suppressed seeds.
            UpdateMBoosterFeelAxis();
            if (_suppressEvents) return;
            double v = Math.Round(e.NewValue, 1);
            SetValueText(MBoosterDeadzoneValue, v.ToString("F1"));
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            s.DeadzoneKg = (float)v;
            PushMBoosterFeelCurve(s);
            _plugin.SaveSettings();
            ApplyMBoosterAutoDeadzone();
        }

        // Max Force (0..200kg on an active pedal) — the Pedal Feel curve's
        // 100% level, nothing more (Max Threshold sets what reads 100%
        // output): it rescales every point, the last one included. The
        // last point's own drag does not move it (see InputCurveEndY).
        // CONFIRMED real hardware calibration
        // (mbooster-brake-maxforce, cmdId 0xAB selector 0x0E), reverse-
        // engineered from max-force-24-75-128-166-200.pcapng (bug bundle
        // 5VR5AQ8Y) — not clamped to Max Threshold on the wire. See
        // MBoosterDeviceController.PushFeelCurveResync and
        // PushMBoosterFeelCurve.
        private void MBoosterMaxForceSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            UpdateMBoosterFeelAxis();
            UpdateMBoosterThresholdMarker();
            OnIntSliderChanged(e.NewValue, MBoosterMaxForceValue, "", v =>
            {
                var s = CurrentMBoosterEffectTarget();
                if (s == null) return;
                s.MaxForceKg = v;
                PushMBoosterFeelCurve(s);
            });
        }

        // Sensor Output Ratio — blend between the mBooster's angle sensor
        // (0%) and its load cell (100%). Live-pushes on every drag, same as
        // the wheelbase Brake tab's BrakeAngleRatioSlider (pedals-brake-angle-ratio) —
        // this is the mBooster-side twin of that control (mbooster-brake-angle-ratio).
        private void MBoosterRatioSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = (int)Math.Round(e.NewValue);
            SetValueText(MBoosterRatioValue, $"{v}%");
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            s.SensorOutputRatioPct = v;
            QueueMBoosterPedalFeelPush("angle-ratio",
                (c, dev) => c.SendFloatWrite("mbooster-brake-angle-ratio", v, dev));
            _plugin.SaveSettings();
            ApplyMBoosterAutoDeadzone();
        }

        // Max Threshold (kg) — Pit House's load-cell-force-for-100%-output
        // setting. Reverse-engineered from a real capture: wire command
        // mbooster-brake-threshold (cmdId 0xB3), a 4-byte big-endian raw
        // uint (NOT a float) on a fixed 0-200kg scale — see
        // MozaMBoosterProtocol.EncodeThresholdKg and
        // docs/protocol/devices/mbooster.md "Sim Input Mapping".
        private void MBoosterMaxThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            // View-only, so it also follows suppressed seeds.
            UpdateMBoosterThresholdMarker();
            OnIntSliderChanged(e.NewValue, MBoosterMaxThresholdValue, "", v =>
            {
                var s = CurrentMBoosterEffectTarget();
                if (s == null) return;
                s.MaxThresholdKg = v;
                QueueMBoosterPedalFeelPush("brake-threshold", (c, dev) =>
                    c.SendIntWrite("mbooster-brake-threshold",
                        global::MozaPlugin.Protocol.MozaMBoosterProtocol.EncodeThresholdKg(v), dev));
                ApplyMBoosterAutoDeadzone();
            });
        }

        // End Stop Stiffness (Front Limit / End Limit), 1-10 — Pit House's
        // own hardware calibration. Reverse-engineered from two real
        // captures: both share wire command cmdId 0xB2 with a selector byte
        // (mbooster-brake-endstop-front/-end), 2-byte int on a fixed 1-10
        // scale — see MozaMBoosterProtocol.EncodeEndstopStiffness and
        // docs/protocol/devices/mbooster.md "Pedal Feel".
        private void MBoosterEndstopFrontSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            // View-only, so it also follows suppressed seeds.
            UpdateMBoosterFeelCurveWeight();
            OnIntSliderChanged(e.NewValue, MBoosterEndstopFrontValue, "", v =>
            {
                var s = CurrentMBoosterEffectTarget();
                if (s == null) return;
                s.EndstopFrontStiffness = v;
                QueueMBoosterPedalFeelPush("endstop-front", (c, dev) =>
                    c.SendIntWrite("mbooster-brake-endstop-front",
                        global::MozaPlugin.Protocol.MozaMBoosterProtocol.EncodeEndstopStiffness(v), dev));
            });
        }

        private void MBoosterEndstopEndSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            UpdateMBoosterFeelCurveWeight();
            OnIntSliderChanged(e.NewValue, MBoosterEndstopEndValue, "", v =>
            {
                var s = CurrentMBoosterEffectTarget();
                if (s == null) return;
                s.EndstopEndStiffness = v;
                QueueMBoosterPedalFeelPush("endstop-end", (c, dev) =>
                    c.SendIntWrite("mbooster-brake-endstop-end",
                        global::MozaPlugin.Protocol.MozaMBoosterProtocol.EncodeEndstopStiffness(v), dev));
            });
        }

        // Natural Friction (0-100%) — simulates a frictional force
        // independent of game output. Reverse-engineered from two real Pit
        // House USB captures (a toggle on/off, and a 0/25/50/75/100% slider
        // sweep — see docs/protocol/devices/mbooster.md "Pedal Feel"): wire
        // cmdId 0xAE, sharing the same "prefix bytes + selector" shape as
        // End Stop Stiffness (0xB2). Every capture write sent BOTH
        // selectors with the IDENTICAL value in the same burst, so this
        // control always writes mbooster-brake-friction-0 and -1 together
        // rather than exposing them as separate sliders. There is no
        // separate wire enable bit — the capture's toggle-off write simply
        // sent raw 0 (confirmed via the firmware's own debug log echoing
        // it as fixed-point 0.0).
        private void MBoosterNaturalFrictionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            UpdateMBoosterFeelCurveWeight();
            OnIntSliderChanged(e.NewValue, MBoosterNaturalFrictionValue, "", v =>
            {
                var s = CurrentMBoosterEffectTarget();
                if (s == null) return;
                s.NaturalFrictionPct = v;
                int raw = global::MozaPlugin.Protocol.MozaMBoosterProtocol.EncodeFrictionPct(v);
                QueueMBoosterPedalFeelPush("friction", (c, dev) =>
                {
                    c.SendIntWrite("mbooster-brake-friction-0", raw, dev);
                    c.SendIntWrite("mbooster-brake-friction-1", raw, dev);
                });
            });
        }

        // Master on/off for Natural Friction — see
        // MBoosterDeviceSettings.NaturalFrictionEnabled. Off pushes raw 0
        // immediately (same effect as dragging the slider to 0, per Pit
        // House's own toggle-off capture) without touching the stored
        // NaturalFrictionPct, so switching back on restores it. The slider
        // is disabled while off to avoid a drag implicitly re-enabling it.
        private void MBoosterNaturalFrictionEnable_Changed(object sender, RoutedEventArgs e)
        {
            UpdateMBoosterFeelCurveWeight();
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            s.NaturalFrictionEnabled = MBoosterNaturalFrictionEnable.IsChecked == true;
            MBoosterNaturalFrictionSlider.IsEnabled = s.NaturalFrictionEnabled;
            _plugin.SaveSettings();
            float pct = s.NaturalFrictionEnabled ? (float)MBoosterNaturalFrictionSlider.Value : 0f;
            int raw = global::MozaPlugin.Protocol.MozaMBoosterProtocol.EncodeFrictionPct(pct);
            QueueMBoosterPedalFeelPush("friction", (c, dev) =>
            {
                c.SendIntWrite("mbooster-brake-friction-0", raw, dev);
                c.SendIntWrite("mbooster-brake-friction-1", raw, dev);
            });
        }

        // Segmented Damping — "When Pressed". Reverse-engineered from real
        // Pit House USB captures (see docs/protocol/devices/mbooster.md
        // "Segmented Damping"): a SINGLE wire command (cmdId 0xB7) carries
        // the entire feature's state — both "When Pressed" and "When
        // Released" — as one 10-field snapshot, so every edit here must
        // resend all 10 fields, not just the ones this plot owns. The
        // "*Released" fields have no UI yet; they're sent using Pit
        // House's own factory defaults (or whatever was last saved) until
        // "When Released" gets its own plot.
        private void MBoosterSegDampPressedPlot_ValuesChanged(object sender, EventArgs e)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            var sd = s.SegmentedDamping ??= new MBoosterSegmentedDampingSettings();
            sd.Divider1Pressed = (float)MBoosterSegDampPressedPlot.Divider1;
            sd.Divider2Pressed = (float)MBoosterSegDampPressedPlot.Divider2;
            sd.Seg1Pressed = (float)MBoosterSegDampPressedPlot.Seg1Value;
            sd.Seg2Pressed = (float)MBoosterSegDampPressedPlot.Seg2Value;
            sd.Seg3Pressed = (float)MBoosterSegDampPressedPlot.Seg3Value;
            PushSegmentedDamping(sd);
        }

        // Segmented Damping — "When Released". Same shared wire command as
        // "When Pressed" (see that handler and docs/protocol/devices/
        // mbooster.md "Segmented Damping") — every edit here ALSO resends
        // the current Pressed fields alongside the updated Released ones,
        // since the frame is always a whole-feature snapshot.
        private void MBoosterSegDampReleasedPlot_ValuesChanged(object sender, EventArgs e)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            var sd = s.SegmentedDamping ??= new MBoosterSegmentedDampingSettings();
            sd.Divider1Released = (float)MBoosterSegDampReleasedPlot.Divider1;
            sd.Divider2Released = (float)MBoosterSegDampReleasedPlot.Divider2;
            sd.Seg1Released = (float)MBoosterSegDampReleasedPlot.Seg1Value;
            sd.Seg2Released = (float)MBoosterSegDampReleasedPlot.Seg2Value;
            sd.Seg3Released = (float)MBoosterSegDampReleasedPlot.Seg3Value;
            PushSegmentedDamping(sd);
        }

        /// <summary>
        /// Save + send the ONE Segmented Damping wire frame (cmdId 0xB7)
        /// covering both "When Pressed" and "When Released" — shared by
        /// both plots' change handlers since either one touching its own
        /// half still has to resend the other half's current values (the
        /// wire command has no partial-update form). Not-yet-set fields
        /// (-1 sentinel) fall back to Pit House's own factory defaults, same
        /// as <see cref="MozaPlugin.ApplyMBoosterToHardware"/> does on connect.
        /// When <see cref="MBoosterSegmentedDampingSettings.DampingEnabled"/>
        /// is off, every segment field is forced to 0% regardless of what's
        /// stored/displayed — same wire effect as the user zeroing all six
        /// sliders themselves — and the plain damping sliders' values follow,
        /// since the two are latest-wins on the unit.
        /// </summary>
        private void PushSegmentedDamping(MBoosterSegmentedDampingSettings sd)
        {
            _plugin.SaveSettings();

            bool enabled = sd.DampingEnabled;
            var (plainPress, plainRelease) = MBoosterPlainDampingRaw();

            // Built inside the parked action so the flush sends whatever the
            // plots hold when the drag settles, not a mid-drag snapshot.
            QueueMBoosterPedalFeelPush("segdamp", (c, dev) =>
            {
                c.SendSegmentedDampingIfChanged(global::MozaPlugin.Protocol.MozaMBoosterProtocol.BuildSegmentedDampingFrame(
                    sd.Divider1Pressed >= 0 ? sd.Divider1Pressed : MBoosterUiConstants.SegDampDivider1PressedDefaultPct,
                    sd.Divider2Pressed >= 0 ? sd.Divider2Pressed : MBoosterUiConstants.SegDampDivider2PressedDefaultPct,
                    sd.Divider1Released >= 0 ? sd.Divider1Released : MBoosterUiConstants.SegDampDivider1ReleasedDefaultPct,
                    sd.Divider2Released >= 0 ? sd.Divider2Released : MBoosterUiConstants.SegDampDivider2ReleasedDefaultPct,
                    !enabled ? 0 : sd.Seg1Pressed >= 0 ? sd.Seg1Pressed : MBoosterUiConstants.SegDampSegDefaultPct,
                    !enabled ? 0 : sd.Seg1Released >= 0 ? sd.Seg1Released : MBoosterUiConstants.SegDampSegDefaultPct,
                    !enabled ? 0 : sd.Seg2Pressed >= 0 ? sd.Seg2Pressed : MBoosterUiConstants.SegDampSegDefaultPct,
                    !enabled ? 0 : sd.Seg2Released >= 0 ? sd.Seg2Released : MBoosterUiConstants.SegDampSegDefaultPct,
                    !enabled ? 0 : sd.Seg3Pressed >= 0 ? sd.Seg3Pressed : MBoosterUiConstants.SegDampSegDefaultPct,
                    !enabled ? 0 : sd.Seg3Released >= 0 ? sd.Seg3Released : MBoosterUiConstants.SegDampSegDefaultPct,
                    dev), dev);
                if (!enabled) c.SendPlainDamping(plainPress, plainRelease, dev);
            });
        }

        /// <summary>The plain damping sliders' values, wire-encoded (press, release).</summary>
        private (int Press, int Release) MBoosterPlainDampingRaw() => (
            global::MozaPlugin.Protocol.MozaMBoosterProtocol.EncodeFrictionPct(Math.Round(MBoosterDampingPressSlider.Value)),
            global::MozaPlugin.Protocol.MozaMBoosterProtocol.EncodeFrictionPct(Math.Round(MBoosterDampingReleaseSlider.Value)));

        // Segmented Damping on shows its plots; off shows the plain sliders.
        private void ShowMBoosterDampingMode(bool segmented)
        {
            MBoosterSegDampPlotsPanel.Visibility = segmented ? Visibility.Visible : Visibility.Collapsed;
            MBoosterPlainDampingPanel.Visibility = segmented ? Visibility.Collapsed : Visibility.Visible;
        }

        // Master on/off for the whole Segmented Damping feature — see
        // MBoosterSegmentedDampingSettings.DampingEnabled and
        // PushSegmentedDamping's zero-forcing above.
        private void MBoosterSegDampEnable_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            var sd = s.SegmentedDamping ??= new MBoosterSegmentedDampingSettings();
            sd.DampingEnabled = MBoosterSegDampEnable.IsChecked == true;
            // Save the segments the toggle is about to send, so every later
            // apply re-sends them (an all-unset profile sends no 0xB7, which
            // would leave plain damping latest on the unit).
            if (sd.DampingEnabled)
            {
                float Pin(float stored, double shown) => stored >= 0 ? stored : (float)shown;
                sd.Divider1Pressed = Pin(sd.Divider1Pressed, MBoosterSegDampPressedPlot.Divider1);
                sd.Divider2Pressed = Pin(sd.Divider2Pressed, MBoosterSegDampPressedPlot.Divider2);
                sd.Seg1Pressed = Pin(sd.Seg1Pressed, MBoosterSegDampPressedPlot.Seg1Value);
                sd.Seg2Pressed = Pin(sd.Seg2Pressed, MBoosterSegDampPressedPlot.Seg2Value);
                sd.Seg3Pressed = Pin(sd.Seg3Pressed, MBoosterSegDampPressedPlot.Seg3Value);
                sd.Divider1Released = Pin(sd.Divider1Released, MBoosterSegDampReleasedPlot.Divider1);
                sd.Divider2Released = Pin(sd.Divider2Released, MBoosterSegDampReleasedPlot.Divider2);
                sd.Seg1Released = Pin(sd.Seg1Released, MBoosterSegDampReleasedPlot.Seg1Value);
                sd.Seg2Released = Pin(sd.Seg2Released, MBoosterSegDampReleasedPlot.Seg2Value);
                sd.Seg3Released = Pin(sd.Seg3Released, MBoosterSegDampReleasedPlot.Seg3Value);
            }
            ShowMBoosterDampingMode(sd.DampingEnabled);
            PushSegmentedDamping(sd);
        }

        // ------- Language picker (Options tab) -------
        // null Culture = "Auto" row; otherwise a BCP-47 tag the user picked
        // explicitly. Display is the language's own name so a user who can't
        // read the current UI can still find theirs.
        private sealed class LanguageOption
        {
            public string? Culture { get; set; }
            public string Display { get; set; } = "";
            public override string ToString() => Display;
        }

        private void InitLanguageCombo()
        {
            using (_suppressor.Begin())
            {
                var items = new List<LanguageOption>
                {
                    new LanguageOption { Culture = null, Display = "Auto" },
                };
                foreach (var code in LanguageResolver.SupportedCultures)
                {
                    var display = LanguageResolver.DisplayNames.TryGetValue(code, out var name) ? name : code;
                    items.Add(new LanguageOption { Culture = code, Display = display });
                }
                LanguageCombo.ItemsSource = items;

                var current = _plugin.Settings.PreferredLanguage;
                LanguageCombo.SelectedItem = items.Find(i =>
                    string.Equals(i.Culture ?? "", current ?? "", StringComparison.OrdinalIgnoreCase))
                    ?? items[0];
            }
        }

        private void LanguageCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            if (LanguageCombo.SelectedItem is not LanguageOption opt) return;
            _plugin.Settings.PreferredLanguage = opt.Culture; // null = Auto
            _plugin.SaveSettings();
        }

    }
}
