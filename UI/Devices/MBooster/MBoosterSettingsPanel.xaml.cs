using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Azom.Devices.MBooster;
using Azom.Protocol;
using Azom.Resources;
using static Azom.UI.UiHelpers;

namespace Azom.UI
{
    /// <summary>
    /// The mBooster settings: pedal list, Pedal Feel, Sim Input Mapping, effects
    /// and calibration. Hosted by the plugin pane's mBooster tab, or by the
    /// mBooster device page while <see cref="AzomPlugin.MBoosterTabOnDevicePage"/>.
    /// Self-contained: its timers run only while it is loaded, i.e. shown.
    /// </summary>
    public partial class MBoosterSettingsPanel : UserControl
    {
        private readonly AzomPlugin _plugin;
        private readonly MozaData _data;
        private readonly EventSuppressor _suppressor = new EventSuppressor();
        private bool _suppressEvents => _suppressor.Suppressed;
        private readonly SliderCommit _slider;

        private readonly DispatcherTimer _refreshTimer;
        private readonly DispatcherTimer _liveTimer;

        // The pinned pedal trace.
        private readonly PedalTrace _trace;

        // Bumped when settings objects are edited in place (an import), which the
        // per-object seed gate can't see: every live panel reseeds.
        private static int s_seedGeneration;
        private int _seededGeneration;
        internal static void InvalidateSeeds() => Interlocked.Increment(ref s_seedGeneration);

        /// <summary>The plugin instance this panel was built for. A game switch
        /// replaces the plugin, so a host that outlives it must rebuild the panel.</summary>
        internal AzomPlugin Plugin => _plugin;

        /// <param name="hostScrolls">The host scrolls the page (SimHub's device
        /// pages): drop the panel's own scroller, which would swallow the wheel,
        /// and with it the pinned trace.</param>
        public MBoosterSettingsPanel(AzomPlugin plugin, bool hostScrolls)
        {
            _plugin = plugin;
            _slider = new SliderCommit(_suppressor, () => _plugin.SaveSettings());
            _data = plugin.Data;
            _seededGeneration = s_seedGeneration;

            using (_suppressor.Begin())
            {
                InitializeComponent();
                BindCurveEditors();
                MBoosterInputCurveEditor.LineClicked += OnMBoosterFeelLineClicked;
            }
            _trace = new PedalTrace(MBoosterPedalTraceViz);
            if (hostScrolls) UnwrapBody();

            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _refreshTimer.Tick += OnRefreshTick;
            _liveTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            _liveTimer.Tick += OnLiveTick;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        // Two-way bindings: CurveEditor.YN/XN ↔ the hidden data-store sliders.
        private void BindCurveEditors()
        {
            BindEditorToSliders(MBoosterCurveEditor, new[]
            {
                MBoosterY1Slider, MBoosterY2Slider, MBoosterY3Slider,
                MBoosterY4Slider, MBoosterY5Slider, MBoosterY6Slider
            });
            // Only the endpoints carry X (range start/end); the four between
            // them are evenly spaced (EndpointRangeMode).
            BindEditorEndpointXToSliders(MBoosterCurveEditor, MBoosterRangeStartSlider, MBoosterRangeEndSlider);
            BindEditorToSliders(MBoosterInputCurveEditor, new[]
            {
                MBoosterInputY1Slider, MBoosterInputY2Slider, MBoosterInputY3Slider,
                MBoosterInputY4Slider, MBoosterInputY5Slider, MBoosterInputY6Slider
            });
            BindEditorXToSliders(MBoosterInputCurveEditor, new[]
            {
                MBoosterInputX1Slider, MBoosterInputX2Slider, MBoosterInputX3Slider,
                MBoosterInputX4Slider, MBoosterInputX5Slider, MBoosterInputX6Slider
            });
        }

        private void UnwrapBody()
        {
            MBoosterBodyScroll.Content = null;
            PanelRoot.Children.Remove(MBoosterBodyScroll);
            Grid.SetRow(MBoosterBody, 1);
            MBoosterBody.Margin = new Thickness(0, 18, 0, 0);
            PanelRoot.Children.Add(MBoosterBody);
            MBoosterHeaderCard.Margin = new Thickness(0);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // WPF can fire Loaded more than once if the control is reparented;
            // Start() twice would double the tick rate.
            if (_refreshTimer.IsEnabled) return;
            _refreshTimer.Start();
            _liveTimer.Start();
            // A genuine (re)load: the settings may have changed while hidden (a
            // profile switch), so reseed and paint now rather than show up to
            // 500 ms of the previous values.
            EnsureMBoosterCalRunner(create: false);
            _mboosterUiSeeded = false;
            OnRefreshTick(this, EventArgs.Empty);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            // A running DispatcherTimer roots this panel and its host.
            _refreshTimer.Stop();
            _liveTimer.Stop();
            // The runner lives on the registry and outlives this panel; staying
            // subscribed would root it. A run in flight keeps going and is picked
            // up again on the next Loaded.
            if (_mboosterCalRunner != null)
            {
                _mboosterCalRunner.ProgressChanged -= OnMBoosterCalProgress;
                _mboosterCalRunner = null;
            }
            // Out of view, no toggle is left to stop a test: stop them.
            StopMBoosterPedalTests();
        }

        // Unguarded, a throw reaches SimHub's dispatcher handler, which logs an
        // Error and flushes the log (up to 2 s) — twice a second.
        private void OnRefreshTick(object? sender, EventArgs e)
        {
            try
            {
                if (_seededGeneration != s_seedGeneration)
                {
                    _seededGeneration = s_seedGeneration;
                    _mboosterUiSeeded = false;
                }
                RefreshMBoosterTab();
            }
            catch (Exception ex)
            {
                MozaLog.DebugIfChanged("ui-tick-mbooster", $"[AZOM] mBooster settings tick failed: {ex}");
            }
        }

        private void OnLiveTick(object? sender, EventArgs e)
        {
            try
            {
                bool hid = _plugin.HidReader != null && _data.IsHidConnected;
                UpdateMBoosterCurveMarkers(hid);
            }
            catch (Exception ex)
            {
                MozaLog.DebugIfChanged("ui-tick-mbooster-live", $"[AZOM] mBooster live tick failed: {ex}");
            }
        }

        /// <summary>The vibration source changed: stop the tests its effect cards
        /// ran and show or hide those cards.</summary>
        internal void OnVibrationSourceChanged()
        {
            StopMBoosterPedalTests();
            ApplyMBoosterEffectSourceVisibility();
        }

        // Selected pedal's live force or position, plus the pinned HID trace.
        // 30 Hz rather than the 500 ms refresh — that felt sluggish for direct
        // pedal feedback.
        private void UpdateMBoosterCurveMarkers(bool hidConnected)
        {
            if (MBoosterDevicePanel.Visibility != Visibility.Visible) return;
            var selected = _plugin?.MBoosterRegistry?.FindByIdentity(_mboosterSelectedIdentity ?? "");

            // Read each volatile sample once. The numeric legend and its
            // matching trace use the same value regardless of selected pedal.
            bool live = hidConnected && selected != null;
            double brake = live ? _data.BrakeHidTenths / 10.0 : 0;
            double throttle = live ? _data.ThrottleHidTenths / 10.0 : 0;
            double clutch = live ? _data.ClutchHidTenths / 10.0 : 0;
            TraceBrakePct.Text = live ? $"{brake:F1}%" : "—";
            TraceThrottlePct.Text = live ? $"{throttle:F1}%" : "—";
            TraceClutchPct.Text = live ? $"{clutch:F1}%" : "—";
            _trace.Push(brake, throttle, clutch);

            if (selected == null)
            {
                // Don't leave a departed device's live dot or reading on the demo panel.
                MBoosterInputCurveEditor.LiveX = double.NaN;
                ShowForceReadouts(false);
                MBoosterPedalFeelLiveLabel.Text = Strings.Label_InputForce;
                MBoosterTareButton.IsEnabled = false;
                return;
            }

            // Track the SELECTED pedal's own axis, not always the master's —
            // otherwise every pedal page showed the master (throttle) input.
            int idx = _mboosterEffectPedalIndex;
            var cfg = PeekMBoosterEffectTarget();
            var role = selected.AxisRole(idx);
            bool showForce = (role == MBoosterRole.Brake || role == MBoosterRole.Throttle)
                && selected.OwnsSingletonRegisters(idx);
            double ratio = cfg?.SensorOutputRatioPct ?? -1;
            int direction = cfg?.Direction ?? -1;
            byte dev = 0;
            bool haveUnit = showForce && selected.TryCalibDeviceForAxis(idx, out dev);
            if (haveUnit)
            {
                int reported = selected.OutputRegisterValue(dev, LoadCellRatioRecovery.Register);
                if (reported >= 0) ratio = reported;
                if (direction < 0) direction = selected.OutputRegisterValue(dev, $"mbooster-{selected.RolePrefixForAxis(idx)}-dir");
            }
            // The Pedal Feel X axis is position. The device mixes theta itself.
            double kg = PollMBoosterLiveForceKg(selected, idx, showForce ? role : MBoosterRole.Disabled);
            MBoosterTareButton.IsEnabled = !double.IsNaN(kg);
            MBoosterCurveEditor.LiveX = double.NaN;
            ShowForceReadouts(showForce);
            if (showForce)
            {
                // Use the nominal threshold. The device may include compensation.
                var editor = MBoosterInputCurveEditor;
                double threshold = MBoosterMaxThresholdSlider.Value;
                bool connected = haveUnit && selected.IsConnected && selected.IsAxisConnected(idx);
                int raw = connected ? selected.PedalThetaRaw(dev, role, LiveForceMaxAge) : -1;
                double anglePct = direction < 0 ? double.NaN : MBoosterTravelReadout.AnglePct(raw, direction == 1, ratio);
                double travelPct = anglePct;
                bool lowerBound = false;
                string? estimate = null;
                if (ratio > 0 && ratio <= 100 && connected)
                {
                    // Raw kg, before Max Threshold clipping. A falling or flat
                    // segment can make the inverse ambiguous. Never pick a branch.
                    travelPct = editor.EstimateTravelPct(kg);
                    estimate = Strings.LoadCell_FeelEstimate;
                }
                // Some throttle units return a constant zero for theta even
                // as their HID axis moves. In angle-only mode we can invert
                // Sim Input Mapping without counting force a second time.
                else if (role == MBoosterRole.Throttle && live && connected &&
                    MBoosterTravelReadout.NeedsMappedTravel(ratio, anglePct, throttle))
                {
                    travelPct = double.NaN;
                    if (MBoosterCurveMath.ResolveOutputMapping(cfg, selected, idx, out int min, out int max, out var curve))
                    {
                        travelPct = MBoosterCurveMath.OutputMappingTravelOf(min, max, curve, throttle);
                        // Once output clips, the inverse gives only the first possible position.
                        lowerBound = MBoosterTravelReadout.IsLowerBound(travelPct, throttle, max, curve);
                    }
                    estimate = lowerBound ? Strings.LoadCell_Clipped : Strings.LoadCell_Estimated;
                }
                TravelCaption.Text = !lowerBound && estimate != null && !double.IsNaN(travelPct)
                    ? Strings.LoadCell_Travel + " ≈" : Strings.LoadCell_Travel;
                SetPedalReadings(kg, threshold, MBoosterTravelReadout.ForcePct(kg, editor.SpanLow, threshold), travelPct, lowerBound);
                editor.LiveX = lowerBound ? double.NaN : travelPct;

                // Reuse the same HID sample as the trace, even if the load cell
                // has stopped reporting or either force scale has saturated.
                var trace = role == MBoosterRole.Throttle ? TraceThrottlePct : TraceBrakePct;
                PedalOutputPct.Text = live && connected ? trace.Text : "—";
                PedalOutputPct.Foreground = trace.Foreground;
                if (MBoosterForceReadouts.ToolTip is ToolTip tip && tip.IsOpen)
                {
                    if (double.IsNaN(travelPct))
                        estimate = connected && ratio > 0 && !double.IsNaN(kg)
                            ? Strings.LoadCell_Ambiguous : Strings.LoadCell_Unavailable;
                    UpdateLoadCellDetails(selected, idx, kg, raw, estimate);
                }
                return;
            }

            // The HID reading is the unit's output, after its Sim Input
            // Mapping; the Pedal Feel X axis is travel before it. Read back
            // through the mapping when the angle sensor alone drives it, else
            // the reading as the best proxy.
            double rawInput = selected.AxisPedalPosition(idx) * 100.0;
            double travel = cfg != null ? MBoosterCurveMath.PedalTravelPct(cfg, selected, idx, rawInput) : double.NaN;
            double input = double.IsNaN(travel) ? rawInput : travel;
            MBoosterInputCurveEditor.LiveX = hidConnected ? input : double.NaN;
            string text = Strings.Label_InputForce;
            if (hidConnected) text += $": {input:F1}%";
            if (!double.IsNaN(kg)) text += (hidConnected ? " · " : ": ") + $"{kg:F1} kg";
            MBoosterPedalFeelLiveLabel.Text = text;
        }

        private void ShowForceReadouts(bool show)
        {
            MBoosterForceReadouts.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            MBoosterPedalFeelLiveLabel.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        }

        private void UpdateLoadCellDetails(MBoosterDeviceController controller, int axis, double kg,
            int raw, string? note)
        {
            // Only use values reported by this unit. A profile can differ
            // from the device and the device can report a compensated threshold.
            int ratio = -1, threshold = -1;
            string source = "";
            if (controller.IsConnected && controller.TryCalibDeviceForAxis(axis, out byte dev))
            {
                source = $" [0x{dev:X2}]";
                ratio = controller.OutputRegisterValue(dev, "mbooster-brake-angle-ratio");
                threshold = controller.OutputRegisterValue(dev, "mbooster-brake-threshold");
            }
            string force = double.IsNaN(kg) ? "—" : $"{kg:F1} kg";
            string mix = ratio >= 0 ? $"{ratio}%" : "—";
            string limit = threshold >= 0 ? $"{MozaMBoosterProtocol.DecodeThresholdKg(threshold):F2} kg" : "—";
            string angle = raw < 0 ? "—" : raw.ToString();
            LoadCellDetails.Text = $"θ{source}  {angle}   ·   {Strings.Label_LoadCell}  {force}\n" +
                $"{Strings.Label_HidDevice}   ·   {Strings.SliderLabel_SensorRatio} {mix}   ·   {Strings.SliderLabel_MaxThresholdKg} {limit}" +
                (note == null ? "" : "\n" + note);
        }

        private void SetPedalReadings(double kg, double threshold, double pressurePct, double travelPct, bool lowerBound)
        {
            double capped = Math.Max(0, Math.Min(kg, threshold));
            PressurePct.Text = double.IsNaN(pressurePct) ? "—" : $"{pressurePct:F1}%";
            PressureKg.Text = double.IsNaN(capped) ? "—" : $"{capped:F1}";

            // Measure from the configured start, on the same arc as Usable travel.
            double mm = MBoosterTravelReadout.DistanceMm(travelPct, _usableTravelMm);
            string prefix = lowerBound ? "≥" : "";
            ForceTravelPct.Text = double.IsNaN(travelPct) ? "—" : $"{prefix}{travelPct:F1}%";
            TravelMm.Text = double.IsNaN(mm) ? "—" : $"{prefix}{mm:F1}";
        }

        // Pit House's Pedal Feel page re-reads pressure_weight every 80 ms, 250 ms
        // while its window isn't active.
        private static readonly TimeSpan LiveForceMaxAge = TimeSpan.FromSeconds(1);
        private long _mboosterForcePolledAt;

        /// <summary>The selected active pedal's live load-cell force in kg, polled
        /// from its unit while the readout is on screen; NaN until it reports.</summary>
        private double PollMBoosterLiveForceKg(MBoosterDeviceController c, int axis,
            MBoosterRole angleRole = MBoosterRole.Disabled)
        {
            if (!MBoosterLiveHeader.IsVisible || !c.OwnsSingletonRegisters(axis)
                || !c.TryCalibDeviceForAxis(axis, out byte dev))
                return double.NaN;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            int intervalMs = Window.GetWindow(this)?.IsActive == true ? 80 : 250;
            if (now - _mboosterForcePolledAt >= intervalMs * System.Diagnostics.Stopwatch.Frequency / 1000)
            {
                _mboosterForcePolledAt = now;
                c.RequestPressureWeight(dev);
                if (angleRole != MBoosterRole.Disabled) c.RequestPedalTheta(dev, angleRole);
            }
            float n = c.PressureWeightN(dev, LiveForceMaxAge);
            return float.IsNaN(n) ? double.NaN : PitHouseKg(n);
        }

        // Deadzone takes the load cell's current kg, as if set on its slider,
        // which clamps it to its range.
        private void MBoosterTare_Click(object sender, RoutedEventArgs e)
        {
            var c = CurrentMBoosterController();
            if (c == null) return;
            double kg = PollMBoosterLiveForceKg(c, _mboosterEffectPedalIndex);
            if (double.IsNaN(kg)) return;
            MBoosterDeadzoneSlider.Value = Math.Round(kg, MBoosterUiConstants.DeadzoneDecimals);
        }

        // ===== Slider helpers =====

    }
}
