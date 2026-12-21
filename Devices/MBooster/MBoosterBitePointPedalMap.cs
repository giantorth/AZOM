using System;

namespace Azom.Devices.MBooster
{
    /// <summary>
    /// One game's map from the bite point source's clutch position to the
    /// clutch mBooster pedal's output (its HID reading, after the unit's Sim
    /// Input Mapping), the first step in placing a bite point calibrated in the
    /// source's units on the Pedal Feel curve. Output rather than travel, so
    /// editing the mapping doesn't stale it.
    /// Learned only while both hold steady, so the game's telemetry lag doesn't
    /// skew it; in-game deadzones and curves end up in it. Bins update in place
    /// (single float stores); the dictionary holding the maps is copy-on-write.
    /// </summary>
    public sealed class MBoosterBitePointPedalMap
    {
        public const int Bins = 101;
        // Furthest a seen bin may be from the looked-up position (source %).
        private const int MaxGap = 5;
        // Weight of each new steady sample.
        private const double Smoothing = 0.1;
        // Bin change (pedal %) worth saving.
        private const double SaveDelta = 0.5;

        /// <summary>Pedal output (0..100) per whole source percent; -1 = not seen.</summary>
        public float[] Pedal { get; set; } = Empty();

        /// <summary>Fold in one steady sample.</summary>
        /// <returns>True when the bin is new or moved enough to save.</returns>
        public bool Learn(double sourcePct, double pedalPct)
        {
            var bins = Valid();
            int bin = (int)Math.Round(Math.Max(0, Math.Min(100, sourcePct)), MidpointRounding.AwayFromZero);
            double p = Math.Max(0, Math.Min(100, pedalPct));
            float old = bins[bin];
            float next = old < 0 ? (float)p : (float)(old + Smoothing * (p - old));
            bins[bin] = next;
            return old < 0 || Math.Abs(next - old) >= SaveDelta;
        }

        /// <summary>Pedal output at a source position: its own bin, else between
        /// the nearest seen bins on both sides within MaxGap.</summary>
        public bool TryMap(double sourcePct, out double pedalPct)
        {
            pedalPct = double.NaN;
            var bins = Pedal;
            if (bins == null || bins.Length != Bins) return false;
            int bin = (int)Math.Round(Math.Max(0, Math.Min(100, sourcePct)), MidpointRounding.AwayFromZero);
            if (bins[bin] >= 0)
            {
                pedalPct = bins[bin];
                return true;
            }
            int lo = -1, hi = -1;
            for (int d = 1; d <= MaxGap && (lo < 0 || hi < 0); d++)
            {
                if (lo < 0 && bin - d >= 0 && bins[bin - d] >= 0) lo = bin - d;
                if (hi < 0 && bin + d < Bins && bins[bin + d] >= 0) hi = bin + d;
            }
            if (lo < 0 || hi < 0) return false;
            pedalPct = bins[lo] + (bins[hi] - bins[lo]) * (bin - lo) / (double)(hi - lo);
            return true;
        }

        /// <summary>Source position where the map first reaches a pedal output:
        /// between two neighbouring seen bins, where <see cref="TryMap"/> would
        /// interpolate. The inverse of <see cref="TryMap"/>.</summary>
        public bool TryUnmap(double pedalPct, out double sourcePct)
        {
            sourcePct = double.NaN;
            var bins = Pedal;
            if (bins == null || bins.Length != Bins || double.IsNaN(pedalPct)) return false;
            int prev = -1;
            for (int i = 0; i < Bins; i++)
            {
                if (bins[i] < 0) continue;
                if (bins[i] < pedalPct)
                {
                    prev = i;
                    continue;
                }
                // Below the first seen bin the crossing could be anywhere.
                if (prev < 0)
                {
                    if (i != 0 && bins[i] != pedalPct) return false;
                    sourcePct = i;
                    return true;
                }
                double s = prev + (pedalPct - bins[prev]) / (bins[i] - bins[prev]) * (i - prev);
                int bin = (int)Math.Round(s, MidpointRounding.AwayFromZero);
                if (bin != prev && bin != i && (bin - prev > MaxGap || i - bin > MaxGap)) return false;
                sourcePct = s;
                return true;
            }
            return false;
        }

        // A saved map of the wrong size (hand-edited, or a future layout) starts over.
        private float[] Valid()
        {
            var bins = Pedal;
            if (bins != null && bins.Length == Bins) return bins;
            return Pedal = Empty();
        }

        private static float[] Empty()
        {
            var a = new float[Bins];
            for (int i = 0; i < a.Length; i++) a[i] = -1;
            return a;
        }
    }
}
