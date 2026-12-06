using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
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
        private readonly SliderValueEntry _sliderEntry;

        private readonly DispatcherTimer _refreshTimer;
        private readonly DispatcherTimer _liveTimer;

        // Pinned pedal trace: 150 samples × 1/30 s = 5 s. One buffer per pedal
        // role (Brake=In, Throttle=Out, Clutch=Third), whichever device holds it.
        private const int TraceSamples = 150;
        private readonly ObservableCollection<double> _mboosterBrakeTraceSamples = new ObservableCollection<double>();
        private readonly ObservableCollection<double> _mboosterThrottleTraceSamples = new ObservableCollection<double>();
        private readonly ObservableCollection<double> _mboosterClutchTraceSamples = new ObservableCollection<double>();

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
            _data = plugin.Data;
            _sliderEntry = new SliderValueEntry(_suppressor);
            _seededGeneration = s_seedGeneration;

            using (_suppressor.Begin())
            {
                InitializeComponent();
                BindCurveEditors();
            }
            MBoosterPedalTraceViz.InSamples = _mboosterBrakeTraceSamples;
            MBoosterPedalTraceViz.OutSamples = _mboosterThrottleTraceSamples;
            MBoosterPedalTraceViz.ThirdSamples = _mboosterClutchTraceSamples;
            for (int i = 0; i < TraceSamples; i++)
            {
                _mboosterBrakeTraceSamples.Add(0);
                _mboosterThrottleTraceSamples.Add(0);
                _mboosterClutchTraceSamples.Add(0);
            }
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
            try { UpdateMBoosterCurveMarkers(_plugin.HidReader != null && _data.IsHidConnected); }
            catch (Exception ex) { MozaLog.DebugIfChanged("ui-tick-mbooster-live", $"[AZOM] mBooster live tick failed: {ex}"); }
        }

        /// <summary>The vibration source changed: stop the tests its effect cards
        /// ran and show or hide those cards.</summary>
        internal void OnVibrationSourceChanged()
        {
            StopMBoosterPedalTests();
            ApplyMBoosterEffectSourceVisibility();
        }

        // Live position markers on the two curve editors, driven by the
        // selected device's latest HID position, plus the pinned pedal trace.
        // 30 Hz rather than the 500 ms refresh — that felt sluggish for direct
        // pedal feedback.
        private void UpdateMBoosterCurveMarkers(bool hidConnected)
        {
            if (MBoosterDevicePanel.Visibility != Visibility.Visible) return;
            var selected = _plugin?.MBoosterRegistry?.FindByIdentity(_mboosterSelectedIdentity ?? "");
            if (selected == null)
            {
                // Don't leave a departed device's live dot on the demo panel.
                MBoosterInputCurveEditor.LiveX = double.NaN;
                return;
            }

            // The pedal trace takes the same merged 0-100 values as the
            // Pedals tab (_data.*Position), so it shows every connected pedal's
            // live position — mBooster or not, whichever device holds each
            // role — not just an mBooster's own HID reading.
            UiHelpers.PushSample(_mboosterBrakeTraceSamples, hidConnected ? _data.BrakePosition : 0, TraceSamples);
            UiHelpers.PushSample(_mboosterThrottleTraceSamples, hidConnected ? _data.ThrottlePosition : 0, TraceSamples);
            UiHelpers.PushSample(_mboosterClutchTraceSamples, hidConnected ? _data.ClutchPosition : 0, TraceSamples);

            // Track the SELECTED pedal's own axis, not always the master's —
            // otherwise every pedal page showed the master (throttle) input.
            int idx = _mboosterEffectPedalIndex;
            // TRUE raw reading — the pedal's HID position as the unit
            // reports it. This is the Pedal Feel curve's real input domain
            // (Deadzone-Max Force span) and what "Input Force" should show.
            double rawInput = selected.AxisPedalPosition(idx) * 100.0;

            // Pedal Feel's curve is now a REAL hardware effect (see
            // MozaMBoosterRegistry.ComputeFeelCurveX) — the device reshapes
            // the raw force before this HID read ever sees it, so AZOM has
            // no live TRUE "input to that curve" value to plot (that would
            // need the raw pre-reshape force, which AZOM never receives).
            // Best available proxy: rawInput — positionally correct against
            // the curve's own Deadzone-Max Force X axis, even though it can't
            // reflect the device's own internal reshaping.
            // The output curve runs on the device too, and AZOM has no
            // reading of its input to place on it.
            MBoosterInputCurveEditor.LiveX = hidConnected ? rawInput : double.NaN;
            MBoosterCurveEditor.LiveX = double.NaN;

            // Live "position % · kg force" readout above the Pedal Feel
            // curve editor (MBoosterPedalFeelLiveLabel) — the raw force the
            // user is applying to the pedal. kg is an estimate, not a
            // directly-read sensor value: rawInput/100 * Max Force's own kg
            // ceiling, falling back to 200kg if Max Force itself is unset.
            if (hidConnected)
            {
                var cfg = PeekMBoosterEffectTarget();
                double fullScaleKg = (cfg != null && cfg.MaxForceKg >= 0) ? cfg.MaxForceKg : 200.0;
                double kg = rawInput / 100.0 * fullScaleKg;
                MBoosterPedalFeelLiveLabel.Text = $"{Strings.Label_InputForce}: {rawInput:F0}% · {kg:F1} kg";
            }
            else
            {
                MBoosterPedalFeelLiveLabel.Text = Strings.Label_InputForce;
            }
        }

        // ===== Slider helpers =====

        // Most int-valued sliders share the same body: drop the event if a refresh
        // is mid-flight, round the new value, paint the label, commit it to the
        // data model + device, then queue a settings save.
        private void OnIntSliderChanged(double newValue, TextBox label, string suffix, Action<int> commit)
        {
            if (_suppressEvents) return;
            int v = (int)Math.Round(newValue);
            label.Text = $"{v}{suffix}";
            commit(v);
            _plugin.SaveSettings();
        }

        // Same, for the hidden data-store sliders behind the curve editors,
        // which have no value box.
        private void OnIntSliderChanged(double newValue, Action<int> commit)
            => OnDataSliderChanged(newValue, 0, v => commit((int)v));

        // Data-store slider kept to <paramref name="decimals"/> places.
        private void OnDataSliderChanged(double newValue, int decimals, Action<double> commit)
        {
            if (_suppressEvents) return;
            commit(Math.Round(newValue, decimals));
            _plugin.SaveSettings();
        }

        private void SliderValueBox_GotFocus(object sender, RoutedEventArgs e) => _sliderEntry.GotFocus(sender);
        private void SliderValueBox_KeyDown(object sender, KeyEventArgs e) => _sliderEntry.KeyDown(sender, e);
        private void SliderValueBox_LostFocus(object sender, RoutedEventArgs e) => _sliderEntry.LostFocus(sender);
    }
}
