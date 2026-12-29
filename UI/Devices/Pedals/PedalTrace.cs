using System.Collections.ObjectModel;

namespace Azom.UI
{
    /// <summary>
    /// The scrolling throttle/brake/clutch trace: the merged 0-100 positions in
    /// <see cref="MozaData"/>, whichever device holds each role. Brake on the In
    /// line (red), Throttle on Out (green), Clutch on Third (cyan). 150 samples
    /// × 1/30 s = 5 s of history.
    /// </summary>
    internal sealed class PedalTrace
    {
        private const int Samples = 150;
        private readonly ObservableCollection<double> _brake = new ObservableCollection<double>();
        private readonly ObservableCollection<double> _throttle = new ObservableCollection<double>();
        private readonly ObservableCollection<double> _clutch = new ObservableCollection<double>();

        internal PedalTrace(MozaControls.BandwidthSparkline viz)
        {
            for (int i = 0; i < Samples; i++)
            {
                _brake.Add(0);
                _throttle.Add(0);
                _clutch.Add(0);
            }
            viz.InSamples = _brake;
            viz.OutSamples = _throttle;
            viz.ThirdSamples = _clutch;
        }

        /// <summary>Append the current positions (zeros while HID input is down).</summary>
        internal void Push(MozaData data, bool connected)
        {
            Push(connected ? data.BrakePosition : 0, connected ? data.ThrottlePosition : 0,
                connected ? data.ClutchPosition : 0);
        }

        // The mBooster legend and trace share a single snapshot in tenths of a percent.
        internal void Push(double brake, double throttle, double clutch)
        {
            UiHelpers.PushSample(_brake, brake, Samples);
            UiHelpers.PushSample(_throttle, throttle, Samples);
            UiHelpers.PushSample(_clutch, clutch, Samples);
        }
    }
}
