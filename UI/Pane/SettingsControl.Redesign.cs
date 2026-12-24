using System;
using System.Globalization;
using System.Windows;
using Azom.Resources;
using static Azom.UI.UiHelpers;

namespace Azom.UI
{
    // Partial-class continuation of SettingsControl that holds wiring for the
    // redesigned layout (top bar connection pill, MozaCurveEditor bindings,
    // Full Diagnostic Report expander). The Base, Pedals and mBooster tabs' own
    // live displays are BaseSettingsPanel's, PedalsSettingsPanel's and
    // MBoosterSettingsPanel's.
    public partial class SettingsControl
    {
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

                // Update-notification banner + settings (Updates tab). Reads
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
