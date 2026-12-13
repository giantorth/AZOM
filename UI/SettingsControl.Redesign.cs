using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using Azom.Resources;
using static Azom.UI.UiHelpers;

namespace Azom.UI
{
    // Partial-class continuation of SettingsControl that holds wiring for the
    // redesigned layout (top bar connection pill, MozaCurveEditor bindings,
    // Pedals-tab trace, Full Diagnostic Report expander). The Base and mBooster
    // tabs' own live displays are BaseSettingsPanel's and MBoosterSettingsPanel's.
    public partial class SettingsControl
    {
        // Pedals-tab live-input trace (throttle/brake/clutch) — the scrolling
        // graph that replaced the three progress bars. 150 samples × 1/30 s =
        // 5 s of history, pushed every Inputs tick.
        private const int PedalTraceSamples = 150;
        private readonly ObservableCollection<double> _pedalBrakeTraceSamples = new ObservableCollection<double>();
        private readonly ObservableCollection<double> _pedalThrottleTraceSamples = new ObservableCollection<double>();
        private readonly ObservableCollection<double> _pedalClutchTraceSamples = new ObservableCollection<double>();

        /// <summary>
        /// Called from the existing constructor after InitializeComponent runs.
        /// Wires the new controls' bindings + initial values. Safe to invoke
        /// even if a subset of the new controls aren't present (FindName guard).
        /// </summary>
        private void InitRedesignControls()
        {
            try
            {
                // Two-way bindings: CurveEditor.YN ↔ underlying slider.Value
                BindEditorToSliders(HandbrakeCurveEditor, new[]
                {
                    HbY1Slider, HbY2Slider, HbY3Slider, HbY4Slider, HbY5Slider
                });
                BindEditorToSliders(ThrottleCurveEditor, new[]
                {
                    ThrottleY1Slider, ThrottleY2Slider, ThrottleY3Slider,
                    ThrottleY4Slider, ThrottleY5Slider
                });
                BindEditorToSliders(BrakeCurveEditor, new[]
                {
                    BrakeY1Slider, BrakeY2Slider, BrakeY3Slider,
                    BrakeY4Slider, BrakeY5Slider
                });
                BindEditorToSliders(ClutchCurveEditor, new[]
                {
                    ClutchY1Slider, ClutchY2Slider, ClutchY3Slider,
                    ClutchY4Slider, ClutchY5Slider
                });

                // Pedals-tab live-input trace: In=Brake (red), Out=Throttle
                // (green), Third=Clutch (cyan) — same colour language as the bars
                // it replaced.
                if (PedalTraceViz != null)
                {
                    PedalTraceViz.InSamples = _pedalBrakeTraceSamples;
                    PedalTraceViz.OutSamples = _pedalThrottleTraceSamples;
                    PedalTraceViz.ThirdSamples = _pedalClutchTraceSamples;
                }
                for (int i = 0; i < PedalTraceSamples; i++)
                {
                    _pedalBrakeTraceSamples.Add(0);
                    _pedalThrottleTraceSamples.Add(0);
                    _pedalClutchTraceSamples.Add(0);
                }

                // Wire the custom hue picker so every PaletteStrip's CUSTOM chip
                // opens the existing ColorPickerDialog. Set globally (static) but
                // each plugin init resets it — that's fine since the factory is
                // pure (no closures over instance state).
                MozaControls.PaletteStrip.CustomPickerFactory = (current) =>
                {
                    var dlg = new ColorPickerDialog(current.R, current.G, current.B)
                    {
                        Owner = System.Windows.Application.Current?.MainWindow,
                    };
                    if (dlg.ShowDialog() == true)
                        return System.Windows.Media.Color.FromRgb(dlg.SelectedR, dlg.SelectedG, dlg.SelectedB);
                    return null;
                };

                // About-tab version line — same source as the diagnostics dump.
                if (AboutVersionText != null)
                    AboutVersionText.Text = "v" + DiagnosticsTextBuilder.GetPluginVersion();
                InitAboutGuides();

                // Update-notification banner + settings (About tab). Reads
                // persisted state from AzomPluginSettings populated by the
                // fire-and-forget check kicked off from AzomPlugin.Init().
                InitUpdateBannerControls();

                // Connection pill initial sync
                UpdateConnectionPill();
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[Redesign] init failed: {ex.Message}");
            }
        }

        private void UpdateConnectionPill()
        {
            if (ConnectionPill == null) return;
            bool active = _plugin.IsAnyHardwareDetected;
            ConnectionPill.IsConnected = active;
            if (_plugin.FirmwareUpdate?.IsActive == true)
            {
                ConnectionPill.StatusText = global::Azom.Resources.Strings.Status_FirmwareUpdate;
            }
            else if (!active)
            {
                ConnectionPill.StatusText = global::Azom.Resources.Strings.Status_Disconnected;
            }
            else
            {
                // Widen the connected pill with telemetry phase so Recovery/Parked
                // are visible at a glance without opening the Diagnostics tab.
                var phase = _plugin.TelemetrySender?.Phase ?? global::Azom.Telemetry.PipelinePhase.Idle;
                string connected = global::Azom.Resources.Strings.Status_Connected;
                if (phase == global::Azom.Telemetry.PipelinePhase.Recovery)
                    ConnectionPill.StatusText = connected + " · " + global::Azom.Resources.Strings.Status_Recovering;
                else if (phase == global::Azom.Telemetry.PipelinePhase.Parked)
                    ConnectionPill.StatusText = connected + " · " + global::Azom.Resources.Strings.Status_Parked;
                else
                    ConnectionPill.StatusText = connected;
            }
        }

        // -------- Full Diagnostic Report expander handler --------

        private bool _fullDiagExpanded;
        private void FullDiagToggle_Click(object sender, RoutedEventArgs e)
        {
            _fullDiagExpanded = !_fullDiagExpanded;
            if (_fullDiagExpanded)
            {
                RenderFullDiagReport();
                FullDiagReportBox.Visibility = Visibility.Visible;
                FullDiagToggleButton.Content = Strings.Button_Collapse;
            }
            else
            {
                FullDiagReportBox.Visibility = Visibility.Collapsed;
                FullDiagToggleButton.Content = Strings.Button_Expand;
            }
        }

        private void RenderFullDiagReport()
        {
            try
            {
                var report = BuildDiagnosticsDump(AzomPlugin.IsStreamerMode);
                FullDiagReportBox.Text = report;
                int lineCount = report.Split('\n').Length;
                FullDiagSummaryText.Text = string.Format(
                    CultureInfo.CurrentCulture, Strings.Hint_FullDiagRendered, lineCount);
            }
            catch (Exception ex)
            {
                FullDiagReportBox.Text = $"[error rendering diagnostic report]\n{ex}";
                FullDiagSummaryText.Text = Strings.Hint_FullDiagRenderFailed;
            }
        }

    }
}
