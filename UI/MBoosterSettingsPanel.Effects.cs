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
using Azom.Devices;
using Azom.Resources;
using Azom.Telemetry;
using Azom.Telemetry.Dashboard;
using Azom.Telemetry.Era;
using Azom.UI;
using SimHub.Plugins.OutputPlugins.Dash.GLCDTemplating;
using SimHub.Plugins.OutputPlugins.Dash.TemplatingCommon;
using SimHub.Plugins.OutputPlugins.EditorControls;
using SimHub.Plugins.OutputPlugins.GraphicalDash.Models;
using static Azom.UI.UiHelpers;
using SerialTrafficCapture = Azom.Diagnostics.SerialTrafficCapture;
using CaptureRedactor = Azom.Diagnostics.CaptureRedactor;
using Azom.Devices.MBooster;

namespace Azom.UI
{
    public partial class MBoosterSettingsPanel
    {

        // ===== Custom Effects =====
        // Dynamic per-device list — unlike the eight built-in effects (static
        // named XAML controls wired one-by-one), the count here is
        // user-defined, so the ItemsControl is bound to an ObservableCollection
        // of row view-models (MBoosterCustomEffectRow) instead. Rebuilt wholesale
        // (not incrementally synced) whenever the tab reseeds — simpler than
        // diffing, and this list is edited far less often than a slider is dragged.

        private void PopulateMBoosterCustomEffectsList(IMBoosterEffects? fx)
        {
            MBoosterCustomEffectsList.ItemsSource = _mboosterCustomEffectRows;
            _mboosterCustomEffectRows.Clear();
            var list = fx?.CustomEffects;
            if (list == null || _plugin == null) return;
            // Snapshot once so every row shares one backing list for the
            // simple editor, same as ChannelMappingRowFactory.Build does for
            // the (unrelated) telemetry channel-mapping rows.
            var plugin = _plugin;
            var props = plugin.GetAllSimHubPropertyNames();
            var engine = plugin.ChannelFormulaEngine;
            for (int i = 0; i < list.Count; i++)
            {
                _mboosterCustomEffectRows.Add(new MBoosterCustomEffectRow(list[i], () => plugin.SaveSettings(), OnCustomEffectTestToggle)
                {
                    AllProperties = props,
                    Engine = engine,
                });
            }
        }

        private void OnCustomEffectTestToggle(string effectId, bool on)
        {
            // Resolved at call time (not captured at row-construction time) so
            // this always targets whichever device is currently selected —
            // matters for StopAllCustomEffectTests, called just BEFORE the
            // selected device changes.
            CurrentMBoosterController()?.SetCustomEffectTestActive(effectId, on, _mboosterEffectPedalIndex);
        }

        /// <summary>
        /// Turn off every custom effect's sustained Test toggle for the
        /// currently-selected device. Called from
        /// <see cref="StopMBoosterPedalTests"/>, so a forgotten toggle doesn't
        /// leave the pedal buzzing with no UI left to turn it off.
        /// </summary>
        private void StopAllCustomEffectTests()
        {
            foreach (var row in _mboosterCustomEffectRows)
                if (row.TestActive) row.TestActive = false;
        }

        private void MBoosterAddCustomEffectButton_Click(object sender, RoutedEventArgs e)
        {
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            var current = s.CustomEffects ?? new List<MBoosterCustomEffect>();
            var effect = new MBoosterCustomEffect
            {
                Name = $"{Strings.DefaultName_CustomEffect} {current.Count + 1}",
            };
            // COW swap: the 50 Hz effect workers index this list (Pedals uses the
            // same rule in MozaMBoosterRegistry).
            s.CustomEffects = new List<MBoosterCustomEffect>(current) { effect };
            _plugin.SaveSettings();
            _mboosterCustomEffectRows.Add(new MBoosterCustomEffectRow(effect, () => _plugin.SaveSettings(), OnCustomEffectTestToggle)
            {
                AllProperties = _plugin?.GetAllSimHubPropertyNames() ?? Array.Empty<string>(),
                Engine = _plugin?.ChannelFormulaEngine,
            });
        }

        private void MBoosterDeleteCustomEffect_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not MBoosterCustomEffectRow row) return;
            if (row.TestActive) CurrentMBoosterController()?.SetCustomEffectTestActive(row.Id, false, _mboosterEffectPedalIndex);
            var s = CurrentMBoosterEffectTarget();
            if (s?.CustomEffects != null)
                s.CustomEffects = s.CustomEffects.FindAll(c => !string.Equals(c.Id, row.Id, StringComparison.Ordinal));
            _plugin.SaveSettings();
            _mboosterCustomEffectRows.Remove(row);
        }

        // ── FormulaFieldTemplate's buttons (Custom Effects' rows, Brake Fade's
        // source). See FormulaFieldBase.

        private void FormulaFieldEdit_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not FormulaFieldBase field) return;
            // Only one inline editor expanded at a time, same as the channel mapper.
            foreach (var other in FormulaFields())
                if (!ReferenceEquals(other, field) && other.IsEditing) other.CancelEdit();
            // Current list: the game's properties change with the game.
            field.AllProperties = _plugin?.GetAllSimHubPropertyNames() ?? field.AllProperties;
            field.BeginEdit();
        }

        private void FormulaFieldCommit_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is FormulaFieldBase field) field.CommitEdit();
        }

        private void FormulaFieldCancel_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is FormulaFieldBase field) field.CancelEdit();
        }

        /// <summary>ƒₓ: SimHub's own formula dialog on the shown formula; OK stores it.</summary>
        private async void FormulaFieldAdvancedEdit_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not FormulaFieldBase field) return;
            var engine = field.Engine ??= _plugin?.ChannelFormulaEngine;
            var result = await FormulaEditing.EditAsync(this, engine, field.DisplayFormula, field.FormulaTitle);
            if (result != null) field.Formula = result;
        }

        private IEnumerable<FormulaFieldBase> FormulaFields()
        {
            foreach (var row in _mboosterCustomEffectRows) yield return row;
            if (_mboosterBrakeFadeSource != null) yield return _mboosterBrakeFadeSource;
        }


        // PopulateMBoosterAxisRoles / OnMBoosterAxisRoleChanged / PopulateMBoosterEffectPedalCombo /
        // MBoosterEffectPedalCombo_SelectionChanged used to live here — all three retired in favor
        // of the single unified per-pedal MBoosterDeviceRow list built in RefreshMBoosterTab.

        /// <summary>
        /// Hide the vibration-effect cards when the selected pedal is passive
        /// (type 2 = no motor, e.g. a CRP2 — effects can't play there). When the
        /// device hasn't reported pedal types (0x0E diagnostic not received) the
        /// cards stay visible (best-effort). See MBoosterDeviceController.AxisTypes.
        ///
        /// The same gate hides the Pedal Feel controls that are real hardware
        /// writes on brake-named SINGLETON cmdIds — Travel (0x84/0x85), End Stop
        /// (0xB2), Deadzone/Max Force (0xAB selectors 0x07/0x0E), Natural
        /// Friction (0xAE) and Segmented Damping (0xB7). None of them carries a
        /// per-pedal selector, so editing them from a passive pedal's page
        /// didn't configure that pedal — it silently overwrote the ACTIVE
        /// pedal's registers (bundle KY3HK4QP: the passive throttle page's
        /// 3.8/35.9mm travel is what the brake unit committed as Params 48/49).
        /// Inferred from the wire shape rather than from a Pit House capture of a
        /// passive-pedal edit — see docs/protocol/devices/mbooster.md.
        /// The input curve (host-side-only) and the per-role output curve stay
        /// visible for every pedal.
        /// </summary>
        private void UpdateMBoosterEffectPassiveState()
        {
            var types = CurrentMBoosterController()?.AxisTypes;
            bool passive = types != null
                && _mboosterEffectPedalIndex >= 0 && _mboosterEffectPedalIndex < types.Length
                && types[_mboosterEffectPedalIndex] == 2;
            MBoosterEffectsCardsPanel.Visibility = passive ? Visibility.Collapsed : Visibility.Visible;
            MBoosterEffectsPassiveNote.Visibility = passive ? Visibility.Visible : Visibility.Collapsed;
            var hwVisibility = passive ? Visibility.Collapsed : Visibility.Visible;
            MBoosterTravelEndstopPanel.Visibility = hwVisibility;
            MBoosterDeadzoneMaxForcePanel.Visibility = hwVisibility;
            MBoosterNaturalFrictionPanel.Visibility = hwVisibility;
            MBoosterSegDampCard.Visibility = hwVisibility;
            // The calibration routines are per PEDAL now, so their buttons and
            // status live on each row of the device list (see
            // MBoosterSettingsPanel.Cal.cs) and are gated there per row —
            // this whole-card gate can't express "hide it for pedal 2 only".
            RefreshMBoosterCalUi();
        }

        /// <summary>
        /// Hide the vibration effect cards and Custom Effects while ShakeIt
        /// drives the vibrations; Brake Fade and G-Force stay plugin-driven.
        /// </summary>
        private void ApplyMBoosterEffectSourceVisibility()
        {
            var v = _plugin.MBoosterRoutedToShakeIt ? Visibility.Collapsed : Visibility.Visible;
            if (MBoosterVibrationEffectsLeftPanel.Visibility != v) MBoosterVibrationEffectsLeftPanel.Visibility = v;
            if (MBoosterVibrationEffectsRightPanel.Visibility != v) MBoosterVibrationEffectsRightPanel.Visibility = v;
            if (MBoosterCustomEffectsCard.Visibility != v) MBoosterCustomEffectsCard.Visibility = v;
        }

        /// <summary>
        /// Pedal Feel plots absolute kg, topped at Max Force (or Deadzone, if
        /// higher): moving Max Force changes the labels and the kg in the
        /// points, not where the points sit. Stepped "nice" maxima jumped the
        /// whole curve at each step.
        /// </summary>
        private void UpdateMBoosterFeelAxis()
        {
            var editor = MBoosterInputCurveEditor;
            // Null during InitializeComponent (the sliders' ValueChanged can
            // run before later-declared elements exist).
            if (editor == null || MBoosterMaxForceSlider == null || MBoosterDeadzoneSlider == null) return;
            double yMax = Math.Max(MBoosterMaxForceSlider.Value, MBoosterDeadzoneSlider.Value);
            if (yMax <= 0) yMax = 1;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            editor.YMax = yMax;
            editor.YAxisLabels = string.Join(",",
                yMax.ToString("0.#", inv), (yMax * 0.75).ToString("0.#", inv),
                (yMax * 0.5).ToString("0.#", inv), (yMax * 0.25).ToString("0.#", inv), "0");
        }

        /// <summary>
        /// Pedal Feel's yellow Max Threshold dot, straight from the two
        /// sliders: the editor puts it where the curve first reaches
        /// Threshold's kg, shown only while Threshold is below Max Force.
        /// </summary>
        private void UpdateMBoosterThresholdMarker()
        {
            var editor = MBoosterInputCurveEditor;
            // Null during InitializeComponent, same as UpdateMBoosterFeelAxis.
            if (editor == null || MBoosterMaxThresholdSlider == null || MBoosterMaxForceSlider == null) return;
            double thr = MBoosterMaxThresholdSlider.Value;
            editor.ThresholdY = thr > 0 && thr < MBoosterMaxForceSlider.Value ? thr : double.NaN;
        }

        /// <summary>
        /// Pedal Feel graph weight, straight from the sliders: the first and last
        /// points' outlines follow Front / End Limit stiffness (1 = as drawn,
        /// 10 = 3×), the curve follows Natural Friction as the pedal gets it
        /// (0 = as drawn, 100 = 3×; switched off counts as 0).
        /// </summary>
        private void UpdateMBoosterFeelCurveWeight()
        {
            var editor = MBoosterInputCurveEditor;
            // Null during InitializeComponent, same as UpdateMBoosterFeelAxis.
            if (editor == null || MBoosterEndstopFrontSlider == null || MBoosterEndstopEndSlider == null
                || MBoosterNaturalFrictionSlider == null || MBoosterNaturalFrictionEnable == null) return;
            double StiffnessScale(Slider s) => 1.0 + 2.0 * Math.Max(0, Math.Min(1, (s.Value - 1.0) / 9.0));
            double border = MozaControls.MozaCurveEditor.DefaultNodeBorderThickness;
            editor.AnchorStartBorderThickness = new Thickness(border * StiffnessScale(MBoosterEndstopFrontSlider));
            editor.AnchorEndBorderThickness = new Thickness(border * StiffnessScale(MBoosterEndstopEndSlider));
            double friction = MBoosterNaturalFrictionEnable.IsChecked == true ? MBoosterNaturalFrictionSlider.Value : 0;
            editor.CurveStrokeThickness = MozaControls.MozaCurveEditor.DefaultCurveStrokeThickness
                * (1.0 + 2.0 * Math.Max(0, Math.Min(1, friction / 100.0)));
        }

        /// <summary>
        /// Show the load-cell Sim Input controls (Sensor Output Ratio + Max
        /// Threshold) for any active pedal, whatever its role. Pedal travel,
        /// endstop, the output curve and Pedal Feel stay visible for every pedal.
        /// </summary>
        private void UpdateMBoosterConfigVisibilityForRole()
        {
            string? rolePrefix = MBoosterSelectedPedalRolePrefix();
            bool isThrottle = rolePrefix == "throttle";
            bool isClutch = rolePrefix == "clutch";
            // A passive pedal has no load cell of its own; these would set the
            // active pedal's.
            bool ownsLoadCell = CurrentMBoosterController()?.OwnsSingletonRegisters(_mboosterEffectPedalIndex) ?? false;
            MBoosterLoadCellPanel.Visibility = ownsLoadCell ? Visibility.Visible : Visibility.Collapsed;
            ForceFixPanel.Visibility = ownsLoadCell && rolePrefix == "brake" ? Visibility.Visible : Visibility.Collapsed;
            // Ownership can land after the seed (0x22 read-back).
            MBoosterCurveEditor.LockFirstNodeX = MBoosterAutoDeadzoneActive(PeekMBoosterEffectTarget());
            // Same gate as AzomPlugin.TryAutoBiteFeelCurve.
            bool clutchFeel = isClutch && (CurrentMBoosterController()?.IsAxisMotorized(_mboosterEffectPedalIndex) ?? false);
            MBoosterAutoBitePanel.Visibility = clutchFeel ? Visibility.Visible : Visibility.Collapsed;

            // Max Force/Deadzone slider bounds are role-scoped: Throttle and
            // Clutch are both much lighter springs than a brake's load cell,
            // so they share Max Force's narrower 4-20kg range instead of the
            // Brake-shaped 0-200kg. Deadzone differs per role (Clutch's own
            // spring has more built-in play than Throttle's). Set BEFORE
            // SeedMBoosterConfigControls seeds the actual value (this method
            // runs earlier in RefreshMBoosterTab — see call site) so the
            // seeded value never gets silently clamped by stale bounds.
            //
            // SUPPRESSED (bug reports ARE6993X / QQS3MVDS, "Max Force keeps
            // reverting to 24"): guarding the seed wasn't enough, because
            // moving the bounds makes WPF coerce Slider.Value into the new
            // range RIGHT HERE, which raises ValueChanged — and that handler
            // wrote the coerced number into whichever pedal is now selected.
            // Selecting a throttle after a brake pushed the brake's 80kg down
            // to the throttle's 20kg ceiling and saved it; selecting the brake
            // again pulled 20 up to its own 24kg FLOOR and saved that. Both
            // reporters' settings show exactly that: brake pinned at 24,
            // throttle and clutch at 20. The seed a moment later restores the
            // correct value on screen, so nothing is lost by ignoring these.
            using (_suppressor.Begin())
            {
                // Fail-open to the active range while the active/passive
                // verdict is still outstanding — the wider range can't clamp a
                // real value away, and the panel is hidden for a passive pedal
                // anyway (UpdateMBoosterEffectPassiveState).
                bool motorized = CurrentMBoosterController()?.IsAxisMotorized(_mboosterEffectPedalIndex) ?? true;
                MBoosterUiConstants.ForceRanges(motorized,
                    out float mfMin, out float mfMax, out float dzMin, out float dzMax);
                MBoosterMaxForceSlider.Minimum = mfMin;
                MBoosterMaxForceSlider.Maximum = mfMax;
                MBoosterDeadzoneSlider.Minimum = dzMin;
                MBoosterDeadzoneSlider.Maximum = dzMax;
                UpdateMBoosterFeelAxis();
            }

            // Effects list is role-scoped too: ABS, Lockup, Threshold, and
            // Brake Fade are all brake-specific (ABS/Lockup/Threshold trigger
            // off brake signal or rewrite brake-only calibration; Brake Fade
            // is hard-restricted to the Brake role at the worker level
            // already — see MBoosterEffectWorker.Tick). Engine Vibration, TC,
            // Wheel Spin, Gear Shift, G-Force, and Road Texture are already
            // role-agnostic and fully functional on Throttle/Clutch pedals,
            // so they stay visible for both. Brake keeps showing every card.
            var brakeOnlyEffectVisibility = (isThrottle || isClutch) ? Visibility.Collapsed : Visibility.Visible;
            MBoosterAbsCard.Visibility = brakeOnlyEffectVisibility;
            MBoosterLockupCard.Visibility = brakeOnlyEffectVisibility;
            MBoosterThresholdCard.Visibility = brakeOnlyEffectVisibility;
            MBoosterBrakeFadeCard.Visibility = brakeOnlyEffectVisibility;

            // Bite Point is the opposite — Clutch-only (tactile feedback at
            // the clutch's engagement point has no meaning for Brake or
            // Throttle), hidden for both of those and shown only for
            // Clutch. See MBoosterEffectWorker.UpdateBitePointRequest for
            // the matching worker-level role gate.
            MBoosterBitePointCard.Visibility = isClutch ? Visibility.Visible : Visibility.Collapsed;
        }

        // Force every device-gated mBooster panel visible for the no-hardware
        // demo case (Show-all-tabs with nothing connected). Deliberately shows
        // the role-specific panels too (effects cards, load-cell Sim Input) so
        // the whole surface is demonstrable — the normal device-driven path
        // (RefreshMBoosterTab + the role/passive updaters) re-gates them the
        // moment a real device appears, so this never fights real functionality.
        private void ShowMBoosterDemoPanels()
        {
            MBoosterDevicePanel.Visibility = Visibility.Visible;
            // A real lane's resolve guard may have left these disabled.
            MBoosterDevicePanel.IsEnabled = true;
            MBoosterDeviceRowsList.IsEnabled = true;
            MBoosterEffectsCardsPanel.Visibility = Visibility.Visible;
            MBoosterEffectsPassiveNote.Visibility = Visibility.Collapsed;
            MBoosterLoadCellPanel.Visibility = Visibility.Visible;
            ForceFixPanel.Visibility = Visibility.Collapsed;
            MBoosterAutoBitePanel.Visibility = Visibility.Visible;
            MBoosterTravelEndstopPanel.Visibility = Visibility.Visible;
            MBoosterDeadzoneMaxForcePanel.Visibility = Visibility.Visible;
            MBoosterNaturalFrictionPanel.Visibility = Visibility.Visible;
            MBoosterSegDampCard.Visibility = Visibility.Visible;
            MBoosterAbsCard.Visibility = Visibility.Visible;
            MBoosterLockupCard.Visibility = Visibility.Visible;
            MBoosterThresholdCard.Visibility = Visibility.Visible;
            MBoosterBrakeFadeCard.Visibility = Visibility.Visible;
            MBoosterBitePointCard.Visibility = Visibility.Visible;
            // No real role to resolve without hardware — Brake-shaped bounds
            // are as good a demo default as any (matches this panel's other
            // "show everything" choices above).
            // Suppressed for the same reason as the role-scoped bounds above:
            // moving them coerces Slider.Value, which raises ValueChanged.
            // Harmless here today (the demo target is null), but this path also
            // runs with show-all-tabs while real hardware is attached.
            using (_suppressor.Begin())
            {
                MBoosterMaxForceSlider.Minimum = MBoosterUiConstants.ActiveMaxForceMinKg;
                MBoosterMaxForceSlider.Maximum = MBoosterUiConstants.ActiveMaxForceMaxKg;
                MBoosterDeadzoneSlider.Minimum = MBoosterUiConstants.ActiveDeadzoneMinKg;
                MBoosterDeadzoneSlider.Maximum = MBoosterUiConstants.ActiveDeadzoneMaxKg;
                UpdateMBoosterFeelAxis();
            }

            // Seed every control to its default once. The curve editors take no
            // node data of their own — they two-way bind to the hidden data-store
            // sliders (BindEditorToSliders), so without a seed those sliders sit at
            // 0 and the editors draw a collapsed/garbage curve. A null target makes
            // both seeders fall back to their own Linear-preset default array
            // (Linear over 0–100 / MBoosterInputCurveDefault) and sane
            // per-control defaults; the seed writes go through _suppressor so the
            // slider ValueChanged handlers (which would no-op on the null target
            // anyway) stay quiet while the bindings still update the editors.
            RefreshMBoosterBrakeFadeReadout();
            if (_mboosterDemoSeeded) return;
            using (_suppressor.Begin())
            {
                SeedMBoosterConfigControls(null);
                SeedMBoosterEffectControls(null);
                SeedMBoosterBrakeFadeControls(null);
            }
            _mboosterDemoSeeded = true;
            // Leaves both calibration buttons disabled (no connected pedal) —
            // called here because this path bypasses the passive/role updaters
            // that normally drive them.
            RefreshMBoosterCalUi();
        }

        // ===== Effect handlers =====
        // All five effects (ABS, Engine, Road Texture, Lockup, Threshold)
        // have now been rebuilt with Enable + sustained Test toggles — see
        // docs/protocol/devices/mbooster.md "Effects card UI (mid-rebuild)"
        // for the history.

        private void MBoosterAbsEnable_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.Abs ??= new MBoosterEffectSettings()).Enabled = MBoosterAbsEnable.IsChecked == true;
            _plugin.SaveSettings();
        }
        private void MBoosterAbsIntensity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(0, Math.Min(100, (int)Math.Round(e.NewValue)));
            MBoosterAbsIntensityValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.Abs ??= new MBoosterEffectSettings()).IntensityPct = v;
            _plugin.SaveSettings();
        }
        // Fixed vibration frequency (5-30Hz) — replaces the old ABS-
        // activation-depth mapping (which SimHub's bool AbsActive collapsed
        // to a constant 30Hz anyway). See MBoosterEffectSettings.FrequencyHz
        // and MBoosterEffectWorker.UpdateAbsRequest.
        private void MBoosterAbsFrequencySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max((int)MBoosterUiConstants.AbsFreqMinHz, Math.Min((int)MBoosterUiConstants.AbsFreqMaxHz, (int)Math.Round(e.NewValue)));
            MBoosterAbsFrequencyValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.Abs ??= new MBoosterEffectSettings()).FrequencyHz = v;
            _plugin.SaveSettings();
        }
        // Pulse modulation depth (0-100%) — 100 (default) is the exact
        // original verified waveform; 0 widens it to a sharper, choppier
        // full-swing pulse. See MBoosterEffectSettings.SmoothnessPct and
        // MBoosterEffectSynthesizer.SynthesizeAbs.
        private void MBoosterAbsSmoothness_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(0, Math.Min(100, (int)Math.Round(e.NewValue)));
            MBoosterAbsSmoothnessValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.Abs ??= new MBoosterEffectSettings()).SmoothnessPct = v;
            _plugin.SaveSettings();
        }
        // Sustained test toggle — substitutes live brake position for
        // absActive (there's no live ABS-activation signal to press against
        // outside a real ABS event), vibrating continuously at the live
        // Frequency/Intensity/Smoothness slider values for as long as it's
        // on. See MBoosterDeviceController.SetAbsTestActive and
        // MBoosterTestEffect.Abs.
        private void MBoosterAbsTestToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            CurrentMBoosterController()?.SetAbsTestActive(MBoosterAbsTestToggle.IsChecked == true, _mboosterEffectPedalIndex);
        }

        private void MBoosterTcEnable_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.TractionControl ??= new MBoosterEffectSettings()).Enabled = MBoosterTcEnable.IsChecked == true;
            _plugin.SaveSettings();
        }
        private void MBoosterTcIntensity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(0, Math.Min(100, (int)Math.Round(e.NewValue)));
            MBoosterTcIntensityValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.TractionControl ??= new MBoosterEffectSettings()).IntensityPct = v;
            _plugin.SaveSettings();
        }
        // Fixed vibration frequency (10-100Hz). See MBoosterEffectSettings
        // .FrequencyHz and MBoosterEffectWorker.UpdateTractionControlRequest.
        private void MBoosterTcFrequencySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max((int)MBoosterUiConstants.TractionControlFreqMinHz, Math.Min((int)MBoosterUiConstants.TractionControlFreqMaxHz, (int)Math.Round(e.NewValue)));
            MBoosterTcFrequencyValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.TractionControl ??= new MBoosterEffectSettings()).FrequencyHz = v;
            _plugin.SaveSettings();
        }
        // Sustained test toggle — substitutes live throttle position for
        // tcActive (there's no live TC-activation signal to press against
        // outside a real TC event), vibrating continuously at the live
        // Frequency/Intensity slider values for as long as it's on. See
        // MBoosterDeviceController.SetTcTestActive and
        // MBoosterTestEffect.TractionControl.
        private void MBoosterTcTestToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            CurrentMBoosterController()?.SetTcTestActive(MBoosterTcTestToggle.IsChecked == true, _mboosterEffectPedalIndex);
        }

        private void MBoosterWheelSpinEnable_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.WheelSpin ??= new MBoosterEffectSettings()).Enabled = MBoosterWheelSpinEnable.IsChecked == true;
            _plugin.SaveSettings();
        }
        private void MBoosterWheelSpinIntensity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(0, Math.Min(100, (int)Math.Round(e.NewValue)));
            MBoosterWheelSpinIntensityValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.WheelSpin ??= new MBoosterEffectSettings()).IntensityPct = v;
            _plugin.SaveSettings();
        }
        // Fixed vibration frequency (10-100Hz) — same range as Traction
        // Control. See MBoosterEffectSettings.FrequencyHz and
        // MBoosterEffectWorker.UpdateWheelSpinRequest.
        private void MBoosterWheelSpinFrequencySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max((int)MBoosterUiConstants.WheelSpinFreqMinHz, Math.Min((int)MBoosterUiConstants.WheelSpinFreqMaxHz, (int)Math.Round(e.NewValue)));
            MBoosterWheelSpinFrequencyValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.WheelSpin ??= new MBoosterEffectSettings()).FrequencyHz = v;
            _plugin.SaveSettings();
        }
        // Sustained test toggle — substitutes live throttle position for
        // the wheelspin heuristic (there's no live wheelspin signal to
        // press against outside a real spin event), vibrating continuously
        // at the live Frequency/Intensity slider values for as long as it's
        // on. See MBoosterDeviceController.SetWheelSpinTestActive and
        // MBoosterTestEffect.WheelSpin.
        private void MBoosterWheelSpinTestToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            CurrentMBoosterController()?.SetWheelSpinTestActive(MBoosterWheelSpinTestToggle.IsChecked == true, _mboosterEffectPedalIndex);
        }

        private void MBoosterGearShiftEnable_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.GearShift ??= new MBoosterEffectSettings()).Enabled = MBoosterGearShiftEnable.IsChecked == true;
            _plugin.SaveSettings();
        }
        private void MBoosterGearShiftIntensity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(0, Math.Min(100, (int)Math.Round(e.NewValue)));
            MBoosterGearShiftIntensityValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.GearShift ??= new MBoosterEffectSettings()).IntensityPct = v;
            _plugin.SaveSettings();
        }
        // Fixed vibration frequency (10-100Hz) — same range as Traction
        // Control/Wheel Spin. See MBoosterEffectSettings.FrequencyHz and
        // MBoosterEffectWorker.UpdateGearShiftRequest.
        private void MBoosterGearShiftFrequencySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max((int)MBoosterUiConstants.GearShiftFreqMinHz, Math.Min((int)MBoosterUiConstants.GearShiftFreqMaxHz, (int)Math.Round(e.NewValue)));
            MBoosterGearShiftFrequencyValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.GearShift ??= new MBoosterEffectSettings()).FrequencyHz = v;
            _plugin.SaveSettings();
        }
        // Whether a shift landing in Neutral still fires the pulse — off by
        // default (an H-pattern shift produces two transitions, e.g.
        // "1"->"N"->"2", and the engagement bump into the new gear is
        // normally what's wanted). Same knob/rationale as the wheelbase's
        // own GearshiftVibrateOnNeutralCheck.
        private void MBoosterGearShiftVibrateOnNeutralCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.GearShift ??= new MBoosterEffectSettings()).VibrateOnNeutral = MBoosterGearShiftVibrateOnNeutralCheck.IsChecked == true;
            _plugin.SaveSettings();
        }
        // Minimum time (ms) between fired pulses — absorbs an H-pattern's
        // double transition (gear->N->gear) so one physical shift doesn't
        // fire twice. Same range/step/default as the wheelbase's own
        // GearshiftDebounceSlider.
        private void MBoosterGearShiftDebounceSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = (int)Math.Round(e.NewValue);
            // Snap to 50 ms grid (IsSnapToTickEnabled + TickFrequency=50
            // already enforces this on user input, but be defensive against
            // external sources that bypass the tick grid).
            v = ((v + 25) / 50) * 50;
            v = Math.Max((int)MBoosterUiConstants.GearShiftDebounceMinMs, Math.Min((int)MBoosterUiConstants.GearShiftDebounceMaxMs, v));
            MBoosterGearShiftDebounceValue.Text = $"{v} ms";
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.GearShift ??= new MBoosterEffectSettings()).DebounceMs = v;
            _plugin.SaveSettings();
        }
        // Sustained test toggle — bypasses the real pulse/debounce/neutral
        // machinery entirely, vibrating continuously at the live Frequency/
        // Intensity slider values for as long as it's on (there's no live
        // "gear just changed" signal to press against outside a real
        // shift). See MBoosterDeviceController.SetGearShiftTestActive and
        // MBoosterTestEffect.GearShift.
        private void MBoosterGearShiftTestToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            CurrentMBoosterController()?.SetGearShiftTestActive(MBoosterGearShiftTestToggle.IsChecked == true, _mboosterEffectPedalIndex);
        }

        private void MBoosterLockupEnable_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.Lockup ??= new MBoosterEffectSettings()).Enabled = MBoosterLockupEnable.IsChecked == true;
            _plugin.SaveSettings();
        }
        // Fixed vibration frequency (10-100Hz) — replaces the old brake-
        // position mapping. See MBoosterEffectSettings.FrequencyHz and
        // MBoosterEffectWorker.UpdateLockupRequest.
        private void MBoosterLockupFrequencySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max((int)MBoosterUiConstants.LockupFreqMinHz, Math.Min((int)MBoosterUiConstants.LockupFreqMaxHz, (int)Math.Round(e.NewValue)));
            MBoosterLockupFrequencyValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.Lockup ??= new MBoosterEffectSettings()).FrequencyHz = v;
            _plugin.SaveSettings();
        }
        private void MBoosterLockupIntensity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(0, Math.Min(100, (int)Math.Round(e.NewValue)));
            MBoosterLockupIntensityValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.Lockup ??= new MBoosterEffectSettings()).IntensityPct = v;
            _plugin.SaveSettings();
        }
        // Sustained test toggle — bypasses the wheel-slip detection
        // heuristic entirely, substituting live brake position for it
        // (there's no live "is the wheel actually locking" signal to
        // preview against outside a real drive), vibrating continuously at
        // the live Frequency/Intensity slider values for as long as it's
        // on. See MBoosterDeviceController.SetLockupTestActive and
        // MBoosterTestEffect.Lockup.
        private void MBoosterLockupTestToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            CurrentMBoosterController()?.SetLockupTestActive(MBoosterLockupTestToggle.IsChecked == true, _mboosterEffectPedalIndex);
        }

        private void MBoosterThresholdEnable_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.Threshold ??= new MBoosterEffectSettings()).Enabled = MBoosterThresholdEnable.IsChecked == true;
            _plugin.SaveSettings();
        }
        // Brake position (%) at which the rising-edge trigger fires. The
        // release threshold stays a fixed 30 points below this. See
        // MBoosterEffectSettings.TriggerLevelPct and
        // MBoosterEffectWorker.UpdateThresholdRequest.
        private void MBoosterThresholdTriggerLevel_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max((int)MBoosterUiConstants.ThresholdTriggerMinPct, Math.Min((int)MBoosterUiConstants.ThresholdTriggerMaxPct, (int)Math.Round(e.NewValue)));
            MBoosterThresholdTriggerLevelValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.Threshold ??= new MBoosterEffectSettings()).TriggerLevelPct = v;
            _plugin.SaveSettings();
        }
        // Fixed vibration frequency (5-100Hz) — replaces the old brake-
        // position mapping. See MBoosterEffectSettings.FrequencyHz and
        // MBoosterEffectWorker.UpdateThresholdRequest.
        private void MBoosterThresholdFrequencySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max((int)MBoosterUiConstants.ThresholdFreqMinHz, Math.Min((int)MBoosterUiConstants.ThresholdFreqMaxHz, (int)Math.Round(e.NewValue)));
            MBoosterThresholdFrequencyValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.Threshold ??= new MBoosterEffectSettings()).FrequencyHz = v;
            _plugin.SaveSettings();
        }
        private void MBoosterThresholdIntensity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(0, Math.Min(100, (int)Math.Round(e.NewValue)));
            MBoosterThresholdIntensityValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.Threshold ??= new MBoosterEffectSettings()).IntensityPct = v;
            _plugin.SaveSettings();
        }
        // How much the pulse fades after its initial burst (0 = barely
        // decays, 100 = drops to silence immediately). See
        // MBoosterEffectSettings.DecayPct and
        // MBoosterEffectSynthesizer.SynthesizeThreshold.
        private void MBoosterThresholdDecay_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(0, Math.Min(100, (int)Math.Round(e.NewValue)));
            MBoosterThresholdDecayValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.Threshold ??= new MBoosterEffectSettings()).DecayPct = v;
            _plugin.SaveSettings();
        }
        // Sustained test toggle — skips the rising-edge hysteresis entirely,
        // substituting live brake position for it, vibrating continuously
        // at the live Frequency/Intensity/Decay slider values for as long
        // as it's on. See MBoosterDeviceController.SetThresholdTestActive
        // and MBoosterTestEffect.Threshold.
        private void MBoosterThresholdTestToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            CurrentMBoosterController()?.SetThresholdTestActive(MBoosterThresholdTestToggle.IsChecked == true, _mboosterEffectPedalIndex);
        }

        // Bite Point (Clutch-only) — tactile feedback while the clutch is
        // near its bite point. See MBoosterEffectWorker.UpdateBitePointRequest
        // for the zone logic and the hard Clutch-role gate.
        private void MBoosterBitePointEnable_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.BitePoint ??= new MBoosterEffectSettings()).Enabled = MBoosterBitePointEnable.IsChecked == true;
            _plugin.SaveSettings();
        }
        // Fallback bite point (%), MBoosterEffectSettings.TriggerLevelPct. While
        // the calibration is in use the slider shows it read-only
        // (RefreshMBoosterBiteCal), so edits here only ever reach the fallback.
        private void MBoosterBitePointTriggerLevel_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max((int)MBoosterUiConstants.BitePointTriggerMinPct, Math.Min((int)MBoosterUiConstants.BitePointTriggerMaxPct, (int)Math.Round(e.NewValue)));
            MBoosterBitePointTriggerLevelValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null || BiteTriggerShowsCalibration(s, out _) || !double.IsNaN(_plugin.ClutchBiteManualPct)) return;
            (s.BitePoint ??= new MBoosterEffectSettings()).TriggerLevelPct = v;
            _plugin.SaveSettings();
        }
        // Fire passing the bite point pressing, releasing or both. See
        // MBoosterEffectSettings.BitePointDirection.
        private void MBoosterBitePointDirection_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || MBoosterBitePointDirection.SelectedIndex < 0) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.BitePoint ??= new MBoosterEffectSettings()).BitePointDirection =
                (Devices.MBooster.MBoosterBitePointDirection)MBoosterBitePointDirection.SelectedIndex;
            _plugin.SaveSettings();
        }
        // Clutch travel (%) either side of the bite point that triggers the
        // pulse. See MBoosterEffectSettings.BitePointWidthPct.
        private void MBoosterBitePointWidth_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(MBoosterUiConstants.BitePointWidthMinPct, Math.Min(MBoosterUiConstants.BitePointWidthMaxPct, (int)Math.Round(e.NewValue)));
            MBoosterBitePointWidthValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.BitePoint ??= new MBoosterEffectSettings()).BitePointWidthPct = v;
            _plugin.SaveSettings();
        }
        // Shortest and longest pulse (ms). See MBoosterBitePointTrigger.
        private void MBoosterBitePointMinLength_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(MBoosterUiConstants.BitePointMinLengthMinMs, Math.Min(MBoosterUiConstants.BitePointMinLengthMaxMs, (int)Math.Round(e.NewValue)));
            MBoosterBitePointMinLengthValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.BitePoint ??= new MBoosterEffectSettings()).BitePointMinLengthMs = v;
            _plugin.SaveSettings();
        }
        private void MBoosterBitePointMaxLength_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(MBoosterUiConstants.BitePointMaxLengthMinMs, Math.Min(MBoosterUiConstants.BitePointMaxLengthMaxMs, (int)Math.Round(e.NewValue)));
            MBoosterBitePointMaxLengthValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.BitePoint ??= new MBoosterEffectSettings()).BitePointMaxLengthMs = v;
            _plugin.SaveSettings();
        }
        // Prediction. See MBoosterBitePointTrigger.
        private void MBoosterBitePointPredict_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.BitePoint ??= new MBoosterEffectSettings()).BitePointPredict = MBoosterBitePointPredict.IsChecked == true;
            _plugin.SaveSettings();
        }
        // The set Frequency or the engine's RPM. See
        // MBoosterEffectSettings.BitePointFrequencyMode.
        private void MBoosterBitePointFrequencyMode_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || MBoosterBitePointFrequencyMode.SelectedIndex < 0) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.BitePoint ??= new MBoosterEffectSettings()).BitePointFrequencyMode =
                (Devices.MBooster.MBoosterBitePointFrequencyMode)MBoosterBitePointFrequencyMode.SelectedIndex;
            _plugin.SaveSettings();
            ShowBitePointRpmFraction();
        }
        // RPM fraction only shapes the Engine RPM tone.
        private void ShowBitePointRpmFraction() =>
            MBoosterBitePointRpmFractionRow.Visibility = MBoosterBitePointFrequencyMode.SelectedIndex ==
                (int)Devices.MBooster.MBoosterBitePointFrequencyMode.EngineRpm ? Visibility.Visible : Visibility.Collapsed;
        // Share (%) of the engine's revolutions per second the Engine RPM tone
        // plays. See MBoosterEffectSettings.BitePointRpmFractionPct.
        private void MBoosterBitePointRpmFraction_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(MBoosterUiConstants.BitePointRpmFractionMinPct, Math.Min(MBoosterUiConstants.BitePointRpmFractionMaxPct, (int)Math.Round(e.NewValue)));
            MBoosterBitePointRpmFractionValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.BitePoint ??= new MBoosterEffectSettings()).BitePointRpmFractionPct = v;
            _plugin.SaveSettings();
        }
        // Fixed vibration frequency (2-100Hz), also Engine RPM's while the engine
        // is off. See MBoosterEffectSettings.FrequencyHz and
        // MBoosterEffectWorker.UpdateBitePointRequest.
        private void MBoosterBitePointFrequencySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max((int)MBoosterUiConstants.BitePointFreqMinHz, Math.Min((int)MBoosterUiConstants.BitePointFreqMaxHz, (int)Math.Round(e.NewValue)));
            MBoosterBitePointFrequencyValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.BitePoint ??= new MBoosterEffectSettings()).FrequencyHz = v;
            _plugin.SaveSettings();
            // A never-set Pulse rate follows Frequency (the legacy beat).
            if (s.BitePoint.BitePointPulseRateHz == null)
                using (_suppressor.Begin()) ShowBitePointPulseRate(s.BitePoint);
        }
        // Smoothness ripple rate (Hz). See MBoosterEffectSettings.BitePointPulseRateHz.
        private void MBoosterBitePointPulseRate_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(MBoosterUiConstants.BitePointPulseRateMinHz, Math.Min(MBoosterUiConstants.BitePointPulseRateMaxHz, (int)Math.Round(e.NewValue)));
            MBoosterBitePointPulseRateValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.BitePoint ??= new MBoosterEffectSettings()).BitePointPulseRateHz = v;
            _plugin.SaveSettings();
        }
        // The Pulse rate in effect: the set value, else the one derived from
        // Frequency (shown as a magnitude; the worker keeps its sign).
        private void ShowBitePointPulseRate(MBoosterEffectSettings? bite)
        {
            double toneHz = Math.Max(MBoosterUiConstants.BitePointFreqMinHz, Math.Min(MBoosterUiConstants.BitePointFreqMaxHz,
                bite?.FrequencyHz ?? MBoosterUiConstants.BitePointFreqMinHz));
            int rate = (int)Math.Round(bite?.BitePointPulseRateHz
                ?? Math.Abs(MBoosterUiConstants.BitePointLegacyPulseRateHz(toneHz)));
            MBoosterBitePointPulseRate.Value = rate;
            SetValueText(MBoosterBitePointPulseRateValue, rate.ToString());
        }
        // Pulse modulation depth — same ripple-depth control as ABS's
        // Smoothness (MBoosterEffectSynthesizer.SynthesizeBitePoint uses
        // the identical formula). See MBoosterEffectSettings.SmoothnessPct.
        private void MBoosterBitePointSmoothness_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(0, Math.Min(100, (int)Math.Round(e.NewValue)));
            MBoosterBitePointSmoothnessValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.BitePoint ??= new MBoosterEffectSettings()).SmoothnessPct = v;
            _plugin.SaveSettings();
        }
        private void MBoosterBitePointIntensity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(0, Math.Min(100, (int)Math.Round(e.NewValue)));
            MBoosterBitePointIntensityValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.BitePoint ??= new MBoosterEffectSettings()).IntensityPct = v;
            _plugin.SaveSettings();
        }
        // Sustained test toggle — skips the Enabled/GameRunning gates
        // (there's no live game session needed to test a pedal-position
        // trigger), but shares the SAME zone and Clutch-role gate as the real
        // path, vibrating at the live Frequency/Intensity/Smoothness slider
        // values while the clutch is near the bite point. See
        // MBoosterDeviceController.SetBitePointTestActive and
        // MBoosterTestEffect.BitePoint.
        private void MBoosterBitePointTestToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            CurrentMBoosterController()?.SetBitePointTestActive(MBoosterBitePointTestToggle.IsChecked == true, _mboosterEffectPedalIndex);
        }

        private void MBoosterEngineEnable_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.Engine ??= new MBoosterEffectSettings()).Enabled = MBoosterEngineEnable.IsChecked == true;
            _plugin.SaveSettings();
        }
        private void MBoosterEngineIntensity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(0, Math.Min(100, (int)Math.Round(e.NewValue)));
            MBoosterEngineIntensityValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.Engine ??= new MBoosterEffectSettings()).IntensityPct = v;
            _plugin.SaveSettings();
        }
        // Sustained test toggle — unlike the other effects' fire-and-forget
        // 1s Test button, this vibrates continuously at the live Frequency/
        // Intensity slider values (both tracked in real time, not a
        // snapshot) for as long as it's on. See
        // MBoosterDeviceController.SetEngineTestActive and
        // MBoosterTestEffect.Engine.
        private void MBoosterEngineTestToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            CurrentMBoosterController()?.SetEngineTestActive(MBoosterEngineTestToggle.IsChecked == true, _mboosterEffectPedalIndex);
        }

        private void MBoosterRoadTextureEnable_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.RoadTexture ??= new MBoosterEffectSettings()).Enabled = MBoosterRoadTextureEnable.IsChecked == true;
            _plugin.SaveSettings();
        }
        // Both Intensity and Smoothness are sent to the device as raw
        // percentages — the firmware applies them to the streamed noise
        // signal internally (confirmed from capture: neither affects the
        // noise's shape as transmitted). See
        // MozaMBoosterProtocol.EncodeRoadTextureLevel and
        // MBoosterEffectWorker.ProcessRoadTextureEffect.
        private void MBoosterRoadTextureIntensity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(0, Math.Min(100, (int)Math.Round(e.NewValue)));
            MBoosterRoadTextureIntensityValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.RoadTexture ??= new MBoosterEffectSettings()).IntensityPct = v;
            _plugin.SaveSettings();
        }
        private void MBoosterRoadTextureSmoothness_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(0, Math.Min(100, (int)Math.Round(e.NewValue)));
            MBoosterRoadTextureSmoothnessValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.RoadTexture ??= new MBoosterEffectSettings()).SmoothnessPct = v;
            _plugin.SaveSettings();
        }
        private void MBoosterRoadTextureGain_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(0, Math.Min(100, (int)Math.Round(e.NewValue)));
            MBoosterRoadTextureGainValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.RoadTexture ??= new MBoosterEffectSettings()).GainPct = v;
            _plugin.SaveSettings();
        }
        // Sustained test toggle — bypasses Enabled and the game-running/
        // speed gate entirely (there's no live "how rough is the road"
        // signal to preview against outside a real drive), running
        // continuously at the live Intensity/Smoothness slider values. See
        // MBoosterDeviceController.SetRoadTextureTestActive and
        // MBoosterTestEffect.RoadTexture.
        private void MBoosterRoadTextureTestToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            CurrentMBoosterController()?.SetRoadTextureTestActive(MBoosterRoadTextureTestToggle.IsChecked == true, _mboosterEffectPedalIndex);
        }

        // Brake Fade — NOT a vibration effect. Dynamically rewrites the real
        // Travel End AND Max Threshold hardware calibrations in lockstep
        // while brake temp climbs from Onset to Maximum Fade Temperature
        // (more travel AND more force needed to reach 100%), restoring the
        // user's own configured values as it cools. Lane-wide settings (one
        // brake temperature per unit). See MBoosterEffectWorker.UpdateBrakeFade
        // and MBoosterBrakeFade.
        private void MBoosterBrakeFadeEnable_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            EditedMBoosterBrakeFade(out var lane).Enabled = MBoosterBrakeFadeEnable.IsChecked == true;
            SaveMBoosterBrakeFade(lane);
        }

        // What the card edits with no device selected (the no-hardware preview),
        // so it still responds; never saved.
        private MBoosterEffectSettings _mboosterBrakeFadePreview = new MBoosterEffectSettings();

        /// <summary>The Brake Fade settings the card edits: the lane's, else the preview's.</summary>
        private MBoosterEffectSettings EditedMBoosterBrakeFade(out MBoosterDeviceSettings? lane)
        {
            lane = CurrentMBoosterSettings();
            return lane == null ? _mboosterBrakeFadePreview : lane.BrakeFade ??= new MBoosterEffectSettings();
        }

        private void SaveMBoosterBrakeFade(MBoosterDeviceSettings? lane)
        {
            if (lane != null) _plugin.SaveSettings();
            RefreshMBoosterBrakeFadeReadout();
        }

        /// <summary>Seed the Brake Fade card from the lane's settings (null =
        /// defaults, which the preview then edits). Assumes the event
        /// suppressor is active.</summary>
        private void SeedMBoosterBrakeFadeControls(MBoosterEffectSettings? bf)
        {
            bf ??= _mboosterBrakeFadePreview = new MBoosterEffectSettings();
            MBoosterBrakeFadeEnable.IsChecked = bf.Enabled;
            MBoosterBrakeFadeSource.Reload();
            int updateSec = MBoosterBrakeFade.UpdateIntervalSec(bf);
            MBoosterBrakeFadeUpdateSlider.Value = updateSec;
            SetValueText(MBoosterBrakeFadeUpdateValue, updateSec.ToString());
            RefreshMBoosterBrakeFadeReadout();
        }

        // Seconds between Brake Fade's pedal write rounds — see
        // MBoosterEffectSettings.BrakeFadeUpdateSec.
        private void MBoosterBrakeFadeUpdateSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(MBoosterUiConstants.BrakeFadeUpdateMinSec,
                Math.Min(MBoosterUiConstants.BrakeFadeUpdateMaxSec, (int)Math.Round(e.NewValue)));
            SetValueText(MBoosterBrakeFadeUpdateValue, v.ToString());
            EditedMBoosterBrakeFade(out var lane).BrakeFadeUpdateSec = v;
            SaveMBoosterBrakeFade(lane);
        }

        // The brake temperature's source (MBoosterEffectSettings.BrakeFadeSourceFormula),
        // edited like a custom effect's formula; empty = MBoosterBrakeFade.SourceProperty.
        private FormulaField? _mboosterBrakeFadeSource;
        private FormulaField MBoosterBrakeFadeSource
        {
            get
            {
                if (_mboosterBrakeFadeSource != null) return _mboosterBrakeFadeSource;
                _mboosterBrakeFadeSource = new FormulaField(
                    () =>
                    {
                        var lane = CurrentMBoosterSettings();
                        return (lane == null ? _mboosterBrakeFadePreview : lane.BrakeFade)?.BrakeFadeSourceFormula ?? "";
                    },
                    v =>
                    {
                        var bf = EditedMBoosterBrakeFade(out var lane);
                        // Picking the default property is the default.
                        bf.BrakeFadeSourceFormula = v.Length == 0
                            || string.Equals(v, MBoosterBrakeFade.SourceProperty, StringComparison.OrdinalIgnoreCase) ? null : v;
                        SaveMBoosterBrakeFade(lane);
                    },
                    MBoosterBrakeFade.SourceProperty)
                {
                    Label = Strings.Label_DataSource,
                    Engine = _plugin?.ChannelFormulaEngine,
                };
                MBoosterBrakeFadeSourceField.Content = _mboosterBrakeFadeSource;
                return _mboosterBrakeFadeSource;
            }
        }

        /// <summary>
        /// The Brake Fade card's live state: the graph (settings, the brake
        /// temperature, and what the Brake pedal holds while the fade runs), the
        /// temperature source, and a status pill. Temperatures in SimHub's unit.
        /// </summary>
        private void RefreshMBoosterBrakeFadeReadout()
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var snap = _plugin?.MBoosterRegistry?.LatestTelemetry ?? MBoosterTelemetrySnapshot.Empty;
            string? unit = _plugin?.SimHubTemperatureUnit ?? snap.BrakeTempUnit;
            // The source's value is read in SimHub's unit.
            MBoosterBrakeFadeSource.Label = $"{Strings.Label_DataSource} ({MBoosterBrakeFade.UnitSymbol(unit)})";

            var lane = CurrentMBoosterSettings();
            var bf = lane == null ? _mboosterBrakeFadePreview : lane.BrakeFade ?? new MBoosterEffectSettings();
            var plugin = _plugin;
            double liveC = !snap.GameRunning ? double.NaN : plugin == null ? snap.BrakeTempC
                : MBoosterBrakeFade.SourceTempC(bf, snap.BrakeTempC, unit, f => plugin.EvalHapticsFormula(f));
            var st = CurrentMBoosterController()?.BrakeFadeStatus ?? default;
            var bases = MBoosterBrakeFadeBases(st);
            bool test = MBoosterBrakeFadeTestToggle.IsChecked == true;
            bool running = st.Active && (test || (bf.Enabled && snap.GameRunning));
            MBoosterBrakeFadeGraph.Show(new MozaControls.BrakeFadeGraphState
            {
                Unit = unit,
                OnsetC = MBoosterBrakeFade.OnsetC(bf),
                FullC = MBoosterBrakeFade.FullC(bf),
                BaseTravelEndMm = bases.TravelEndMm,
                AddedTravelMm = bf.BrakeFadeAddedTravelMm,
                BaseThresholdKg = bases.ThresholdKg,
                AddedThresholdPct = bf.BrakeFadeAddedThresholdPct,
                LiveC = liveC,
                Fade01 = running ? st.Fade01 : double.NaN,
                AtFull = test,
                HeldTravelEndMm = st.TravelEndMm,
                HeldThresholdKg = st.ThresholdKg,
            });

            if (!bf.Enabled && !test)
                MBoosterBrakeFadeStatusPill.Show(Strings.Option_Off, MozaControls.StatusTone.Muted);
            else if (!st.Active)
                MBoosterBrakeFadeStatusPill.Show(Strings.Status_BrakeFadeWaitingPedal, MozaControls.StatusTone.Muted);
            else if (test)
                MBoosterBrakeFadeStatusPill.Show(Strings.Label_Test, MozaControls.StatusTone.Cyan);
            else if (!snap.GameRunning)
                MBoosterBrakeFadeStatusPill.Show(Strings.Status_BrakeFadeWaitingGame, MozaControls.StatusTone.Muted);
            else if (!(st.Fade01 > 0))
                MBoosterBrakeFadeStatusPill.Show(Strings.Status_BrakeFadeBelowOnset, MozaControls.StatusTone.Green);
            else if (st.Fade01 >= 1)
                MBoosterBrakeFadeStatusPill.Show(Strings.Status_BrakeFadeFull, MozaControls.StatusTone.Red);
            else
                MBoosterBrakeFadeStatusPill.Show(string.Format(Strings.Status_BrakeFadeFadingFmt,
                    (st.Fade01 * 100).ToString("F0", inv)), MozaControls.StatusTone.Amber);
        }

        /// <summary>
        /// The End of Travel (screw mm) and Max Threshold (kg) Brake Fade starts
        /// from, as the card shows them: the worker's while it runs the fade,
        /// else the profile's, else the pedal's own (the Pedal Feel / Sim Input
        /// Mapping sliders' values); -1 unknown.
        /// </summary>
        private (float TravelEndMm, float ThresholdKg) MBoosterBrakeFadeBases(in MBoosterBrakeFadeStatus st)
        {
            if (st.Active) return (st.BaseTravelEndMm, st.BaseThresholdKg);
            var cfg = PeekMBoosterEffectTarget();
            float mm = cfg?.TravelEndMm ?? -1, kg = PedalThresholdKg(cfg);
            if (mm >= 0 && kg >= 0) return (mm, kg);
            var own = MBoosterUnfadedReadback();
            return (mm >= 0 ? mm : own.TravelEndMm, kg >= 0 ? kg : own.ThresholdKg);
        }

        /// <summary>
        /// A knee dragged on the graph, the card's only editor: Onset, Maximum
        /// Fade (°C; they stay MinGap apart, the dragged one pushing the other),
        /// Added Travel (arc mm) or Added Max Threshold (%), clamped and stored.
        /// </summary>
        private void MBoosterBrakeFadeGraph_Dragged(object sender, MozaControls.BrakeFadeGraphDragEventArgs e)
        {
            if (_suppressEvents) return;
            const double gap = MBoosterUiConstants.BrakeFadeTempMinGapC;
            const double minC = MBoosterUiConstants.BrakeFadeTempMinC, maxC = MBoosterUiConstants.BrakeFadeTempMaxC;
            var bf = EditedMBoosterBrakeFade(out var lane);
            switch (e.Handle)
            {
                case MozaControls.BrakeFadeGraphHandle.Onset:
                {
                    double c = Math.Max(minC, Math.Min(maxC - gap, e.Value));
                    // Pin full fade where it shows before moving Onset, which an
                    // unset one would follow (MBoosterBrakeFade.FullC).
                    double full = MBoosterBrakeFade.FullC(bf);
                    bf.BrakeFadeOnsetC = (float)c;
                    bf.BrakeFadeFullC = (float)Math.Max(full, c + gap);
                    break;
                }
                case MozaControls.BrakeFadeGraphHandle.Full:
                {
                    double c = Math.Max(minC + gap, Math.Min(maxC, e.Value));
                    bf.BrakeFadeFullC = (float)c;
                    bf.BrakeFadeOnsetC = (float)Math.Min(MBoosterBrakeFade.OnsetC(bf), c - gap);
                    break;
                }
                case MozaControls.BrakeFadeGraphHandle.AddedTravel:
                    bf.BrakeFadeAddedTravelMm = (float)Math.Max(MBoosterUiConstants.BrakeFadeAddedTravelMinMm,
                        Math.Min(MBoosterUiConstants.BrakeFadeAddedTravelMaxMm, Math.Round(e.Value, 1)));
                    break;
                case MozaControls.BrakeFadeGraphHandle.AddedThreshold:
                {
                    var st = CurrentMBoosterController()?.BrakeFadeStatus ?? default;
                    int maxPct = MBoosterBrakeFade.AddedThresholdMaxPct(MBoosterBrakeFadeBases(st).ThresholdKg);
                    bf.BrakeFadeAddedThresholdPct = Math.Max(MBoosterUiConstants.BrakeFadeAddedThresholdMinPct,
                        Math.Min(maxPct, (int)Math.Round(e.Value)));
                    break;
                }
                default:
                    return;
            }
            SaveMBoosterBrakeFade(lane);
        }

        // Sustained test toggle — bypasses Enabled and the brake-temperature
        // gate entirely (there's no live "how hot are the brakes" signal to
        // preview against outside a real drive), holding Travel End and Max
        // Threshold at their full-fade values for as long as it's on. Each
        // independently requires its own configured base value — otherwise
        // that one is a no-op (the other can still preview on its own). See
        // MBoosterDeviceController.SetBrakeFadeTestActive and
        // MBoosterTestEffect.BrakeFade.
        private void MBoosterBrakeFadeTestToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            CurrentMBoosterController()?.SetBrakeFadeTestActive(MBoosterBrakeFadeTestToggle.IsChecked == true);
            RefreshMBoosterBrakeFadeReadout();
        }

        private void MBoosterGForceEnable_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.GForce ??= new MBoosterEffectSettings()).Enabled = MBoosterGForceEnable.IsChecked == true;
            _plugin.SaveSettings();
        }
        // Max Pedal Travel: shown and dragged in pedal-face arc mm (0–19.4, 0.1
        // steps), stored as the screw mm the wire carries (0–15), converted with
        // Pit House's screwMmForEdit — see MBoosterEffectSettings.MaxTravelMm.
        private void MBoosterGForceMaxTravel_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            var s = CurrentMBoosterEffectTarget();
            double current = s?.GForce?.MaxTravelMm ?? -1;
            double screw = MBoosterTravelArc.ScrewMmForEdit(e.NewValue, current,
                MBoosterUiConstants.GForceMaxTravelMinMm, MBoosterUiConstants.GForceMaxTravelMaxMm);
            SetValueText(MBoosterGForceMaxTravelValue, MBoosterTravelArc.ShownArcMm(screw).ToString("F1"));
            if (s == null) return;
            (s.GForce ??= new MBoosterEffectSettings()).MaxTravelMm = (float)screw;
            _plugin.SaveSettings();
        }

        /// <summary>Show G-Force's Max Pedal Travel (screw mm) on its arc mm slider.</summary>
        private void ShowMBoosterGForceMaxTravel(double screwMm)
        {
            double arc = MBoosterTravelArc.ShownArcMm(screwMm);
            MBoosterGForceMaxTravel.Value = arc;
            SetValueText(MBoosterGForceMaxTravelValue, arc.ToString("F1"));
        }
        // 0-100% — sent to the firmware unshaped every frame (it does the
        // actual ramping, not the plugin) — see
        // MBoosterEffectSettings.ResponseSpeedPct.
        private void MBoosterGForceResponseSpeed_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int v = Math.Max(0, Math.Min(100, (int)Math.Round(e.NewValue)));
            MBoosterGForceResponseSpeedValue.Text = v.ToString();
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.GForce ??= new MBoosterEffectSettings()).ResponseSpeedPct = v;
            _plugin.SaveSettings();
        }
        // Sustained test toggle — alternates the commanded travel offset
        // forward/backward, mirroring Pit House's own "Test" demo (bypasses
        // Enabled and the game-running gate). See
        // MBoosterDeviceController.SetGForceTestActive.
        private void MBoosterGForceTestToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            CurrentMBoosterController()?.SetGForceTestActive(MBoosterGForceTestToggle.IsChecked == true, _mboosterEffectPedalIndex);
        }

    }
}
