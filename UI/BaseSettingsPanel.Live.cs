using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Azom.Resources;
using Azom.Settings;

namespace Azom.UI
{
    // Live telemetry header: steering arc, temperature graph, and the
    // bandwidth / torque graph BaseGraphModeCombo selects. Every graph renders a
    // snapshot of a plugin-side history (TemperatureHistory, BandwidthHistory,
    // TorqueHistory) sampled on background timers, so this panel does no
    // per-sample work and shows the full window the moment it opens.
    public partial class BaseSettingsPanel
    {
        // The torque window is 2 min, NOT the 5 min the two graphs beside it
        // show — 5 min at a property-useful sample rate is more points than the
        // card can resolve.
        private const double TorqueScaleFloorNm = 2.0;  // only used when the rating is unknown
        private double _torqueScaleNm;                  // last MaxValue pushed; avoids redundant sets

        private void InitLiveDisplays()
        {
            // Capacity readout mirrors the graph's saturation ceiling so the
            // label and the chart's full-scale line agree.
            if (BandwidthGraphViz.MaxValue > 0)
                BandwidthCapacityText.Text = FormatBytesPerSec(BandwidthGraphViz.MaxValue);
            RefreshLiveDisplays();
        }

        private void UpdateLiveDisplays()
        {
            UpdateTemperatureDisplays();
            UpdateBandwidthDisplays();
            UpdateTorqueDisplays();

            // The arc's Angle is fed GetCurrentAngleDegrees(MaxAngle * 2),
            // which halves the range internally and so returns
            // ±_data.MaxAngle at full lock. The arc's MaxAngle must equal
            // that same value for the dot to reach the arc endpoint at the
            // configured rotation limit — doubling it filled only halfway.
            SteeringArcViz.MaxAngle = _data.MaxAngle > 0 ? _data.MaxAngle : 270;
        }

        // Push the current legend readings + the background history window into
        // the temp graph. The graph is fed fresh display-unit arrays each call so
        // a °C/°F toggle reflows the whole window, not just samples taken after
        // the toggle. Disconnected samples render as 0 (the graph's no-data
        // sentinel, filtered from auto-scale).
        private void UpdateTemperatureDisplays()
        {
            bool has = _data.IsBaseConnected;
            string unit = _data.UseFahrenheit ? "°F" : "°C";

            double mcu = has ? ConvertTemp(_data.McuTemp) : 0;
            double mosfet = has ? ConvertTemp(_data.MosfetTemp) : 0;
            double motor = has ? ConvertTemp(_data.MotorTemp) : 0;

            var hist = _plugin.TemperatureHistory.Take();
            TemperatureGraphViz.McuSamples    = ToDisplayTemps(hist.Mcu, hist.Connected);
            TemperatureGraphViz.MosfetSamples = ToDisplayTemps(hist.Mosfet, hist.Connected);
            TemperatureGraphViz.MotorSamples  = ToDisplayTemps(hist.Motor, hist.Connected);

            RenderRankedTempLegend(mcu, mosfet, motor, has, unit,
                hist.McuMaxRaw, hist.MosfetMaxRaw, hist.MotorMaxRaw);
        }

        private double ConvertTemp(int raw) => _plugin.PropertyResolver.ConvertTemp(raw);

        // Raw 100×°C history → display-unit doubles; disconnected samples become
        // 0 so the graph drops them to baseline instead of drawing a stale line.
        private double[] ToDisplayTemps(int[] raw, bool[] connected)
        {
            var outArr = new double[raw.Length];
            for (int i = 0; i < raw.Length; i++)
                outArr[i] = connected[i] ? ConvertTemp(raw[i]) : 0.0;
            return outArr;
        }

        // Repopulate the 3 named temp-legend rows sorted top→bottom by current
        // reading. Per-component brushes stay stable (MCU=red, MOSFET=cyan,
        // Motor=green — match their graph line). Each row shows: dot, name,
        // "{cur} {unit}", "max {peak} {unit}".
        private void RenderRankedTempLegend(double mcu, double mosfet, double motor, bool has, string unit,
            int mcuMaxRaw, int mosfetMaxRaw, int motorMaxRaw)
        {
            var red = (Brush?)TryFindResource("RedBrush") ?? Brushes.Red;
            var cyan = (Brush?)TryFindResource("CyanBrush") ?? Brushes.Cyan;
            var green = (Brush?)TryFindResource("GreenBrush") ?? Brushes.LimeGreen;

            var entries = new[]
            {
                (name: Strings.Brand_Mcu,    cur: mcu,    maxRaw: mcuMaxRaw,    brush: red),
                (name: Strings.Brand_Mosfet, cur: mosfet, maxRaw: mosfetMaxRaw, brush: cyan),
                (name: Strings.Brand_Motor,  cur: motor,  maxRaw: motorMaxRaw,  brush: green),
            };
            // OrderByDescending is stable — components with equal temps (e.g. all
            // zero when disconnected) keep declaration order so rows don't jitter.
            var ranked = entries.OrderByDescending(e => e.cur).ToArray();

            var rows = new (Ellipse dot, TextBlock name, TextBlock value, TextBlock max)[]
            {
                (TempLegendDot1, TempLegendName1, TempLegendValue1, TempLegendMax1),
                (TempLegendDot2, TempLegendName2, TempLegendValue2, TempLegendMax2),
                (TempLegendDot3, TempLegendName3, TempLegendValue3, TempLegendMax3),
            };

            for (int i = 0; i < 3; i++)
            {
                var (dot, name, value, max) = rows[i];
                var e = ranked[i];
                dot.Fill = e.brush;
                name.Text = e.name;
                value.Text = has ? $"{e.cur:F0} {unit}" : "—";
                value.Foreground = e.brush;
                max.Text = e.maxRaw >= 0
                    ? $"max {ConvertTemp(e.maxRaw):F0} {unit}"
                    : "";
            }
        }

        // Rendered only while its card is the one shown; the plugin keeps sampling.
        private void UpdateBandwidthDisplays()
        {
            if (_plugin.Settings.BaseTabGraph != BaseGraphMode.Bandwidth)
                return;

            var snap = _plugin.BandwidthHistory.Take();
            BandwidthGraphViz.InSamples = snap.In;
            BandwidthGraphViz.OutSamples = snap.Out;
            if (!snap.HasRate) return;

            BandwidthInValueText.Text = FormatBytesPerSec(snap.InRate);
            BandwidthOutValueText.Text = FormatBytesPerSec(snap.OutRate);
            // Inline "max NN" suffix once any traffic has been seen.
            BandwidthInPeakText.Text  = snap.PeakIn  > 0 ? $"max {FormatBytesPerSec(snap.PeakIn)}"  : "";
            BandwidthOutPeakText.Text = snap.PeakOut > 0 ? $"max {FormatBytesPerSec(snap.PeakOut)}" : "";
        }

        // One geometry rebuild per refresh tick — the same as the temperature
        // graph beside it. MaxValue is written only when it actually changes,
        // because that DP's callback also rebuilds.
        private void UpdateTorqueDisplays()
        {
            if (_plugin.Settings.BaseTabGraph != BaseGraphMode.Torque)
                return;

            var hist = _plugin.TorqueHistory;
            bool connected = _data.IsBaseConnected;
            double nm = connected ? _data.LiveTorqueNm : 0.0;
            // Two different peaks by design. The legend shows the per-game-session
            // one users also get as AzomPlugin.MaxTorque; the autoscale fallback below
            // uses the ring's own never-reset peak, because a ceiling that drops
            // back at every game start would rescale the trace mid-session.
            double peak = _data.LiveTorquePeakNm;

            // Ceiling is the base's RATED torque, so the trace shows real
            // headroom instead of being restretched every time a new peak
            // arrives. Auto-scale (floored) only when the rating isn't
            // established — see MozaData.BaseRatedNm.
            double rated = _data.BaseRatedNm;
            double scale = rated > 0
                ? rated
                : Math.Max(TorqueScaleFloorNm, Math.Ceiling(hist.PeakNm));

            TorqueGraphViz.InSamples = hist.Take();
            if (Math.Abs(scale - _torqueScaleNm) > 0.001)
            {
                TorqueGraphViz.MaxValue = scale;
                _torqueScaleNm = scale;
            }

            TorqueValueText.Text = connected ? $"{nm:F1} Nm" : "--";
            TorquePeakText.Text = peak > 0 ? $"max {peak:F1} Nm" : "";
            // Ratings aren't all whole numbers (R5 = 5.5), so only spend the
            // decimal where there is one.
            string scaleNm = scale == Math.Floor(scale) ? $"{scale:F0}" : $"{scale:F1}";
            TorqueScaleText.Text = rated > 0 ? $"{scaleNm} Nm" : $"{scaleNm} Nm (auto)";
        }

        private static string FormatBytesPerSec(double bps)
        {
            if (bps < 1024) return $"{bps:F0} B/s";
            if (bps < 1024 * 1024) return $"{bps / 1024:F1} KB/s";
            return $"{bps / (1024.0 * 1024):F2} MB/s";
        }

        // ===== Graph selector (Bandwidth | Torque) =====

        private void BaseGraphModeCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            _plugin.Settings.BaseTabGraph = BaseGraphModeCombo.SelectedIndex == 1
                ? BaseGraphMode.Torque
                : BaseGraphMode.Bandwidth;
            _plugin.SaveSettings();
            ApplyBaseGraphMode();
            RefreshLiveDisplays();
        }

        // Seed the selector from the setting. Caller holds the suppressor.
        private void SyncBaseGraphMode()
        {
            BaseGraphModeCombo.SelectedIndex = (int)_plugin.Settings.BaseTabGraph;
            ApplyBaseGraphMode();
        }

        /// <summary>Show the selected card. Purely visual: the samplers on the
        /// plugin run regardless, so the history is already populated whichever
        /// card was last selected.</summary>
        private void ApplyBaseGraphMode()
        {
            bool torque = _plugin.Settings.BaseTabGraph == BaseGraphMode.Torque;
            BandwidthCard.Visibility = torque ? Visibility.Collapsed : Visibility.Visible;
            TorqueCard.Visibility = torque ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
