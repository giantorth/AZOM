using System;
using Azom.Settings;

namespace Azom.Devices.MBooster
{
    /// <summary>
    /// Automatic bite point settings for one pedal (IMBoosterPedalConfig.AutoBiteFeel).
    /// Scalars only, so the data thread reads them while the UI writes.
    /// </summary>
    public sealed class MBoosterAutoBiteFeel
    {
        // On or Manual (Off when false).
        public bool Enabled { get; set; }
        // Manual: the peak sits at ManualBitePct instead of the calibrated bite
        // point, and the clutch effects trigger there.
        public bool Manual { get; set; }
        // Manual bite point, pedal travel (%); -1 = never set.
        public int ManualBitePct { get; set; } = -1;
        // Peak half-width, pedal travel (%).
        public int WidthPct { get; set; } = MBoosterUiConstants.AutoBiteWidthDefaultPct;
        // Force up to the peak, just after it and at the end of travel, % of
        // the Deadzone→Max Force span.
        public int BeforePct { get; set; } = MBoosterUiConstants.AutoBiteBeforeDefaultPct;
        public int AfterPct { get; set; } = MBoosterUiConstants.AutoBiteAfterDefaultPct;
        public int EndPct { get; set; } = MBoosterUiConstants.AutoBiteEndDefaultPct;

        /// <summary>On Manual: the curve and the clutch effects use the Manual bite point.</summary>
        [Newtonsoft.Json.JsonIgnore]
        public bool IsManual => Enabled && Manual;

        /// <summary>The Manual bite point in pedal travel, as the peak takes it;
        /// the default where never set.</summary>
        public int ManualBiteTravelPct() => MBoosterAutoBiteCurve.PeakX(
            ManualBitePct >= 0 ? ManualBitePct : MBoosterUiConstants.AutoBiteManualDefaultPct);

        public MBoosterAutoBiteFeel Clone() => SettingsCopy.Deep(this);
    }

    /// <summary>When a feel curve push may write the pedal's defaults (0 kg
    /// Deadzone, 200 kg Max Force, Linear) for what the profile leaves unset.</summary>
    internal enum MBoosterFeelPushGuard
    {
        // Always: a UI edit of the curve.
        None,
        // Only with the automatic curve or a stored feel value — never over the
        // unit's own values (connect/profile apply, Travel).
        IfSet,
        // As IfSet, or over a curve already sent this connection (Automatic bite
        // point taking its curve back off).
        IfSetOrSent,
    }

    /// <summary>
    /// The automatic bite point Pedal Feel template: a ramp from the Deadzone
    /// start point up to Before at bite − Width, the peak (100 %, Max Force) at
    /// the bite point, After at bite + Width and a straight line on to End at
    /// the last point. The
    /// three other nodes go to the two sides in proportion to their length,
    /// evenly spaced. The peak sits on a node, so it holds whether the unit
    /// interpolates between nodes linearly or by spline.
    /// </summary>
    internal static class MBoosterAutoBiteCurve
    {
        private const int PeakNodes = 3;
        // 1-unit X gaps to the start point (X=0) and the last point (X=100),
        // as the curve editor keeps.
        private const int MinX = 1;
        private const int MaxX = 99;

        /// <summary>Where the peak goes for a bite point in travel: whole, 5..95.</summary>
        public static int PeakX(double bitePct) =>
            (int)Math.Round(MBoosterUiConstants.ClampBitePointPct(bitePct), MidpointRounding.AwayFromZero);

        /// <summary>The peak's node index. Before is the node below it, After the one above.</summary>
        public static int PeakNode(double bitePct, int widthPct)
        {
            Layout(bitePct, widthPct, out _, out _, out _, out int nLeft);
            return nLeft + 1;
        }

        /// <param name="bitePct">Bite point, pedal travel 0..100.</param>
        /// <param name="y">Node Y, % of the Deadzone→Max Force span (InputCurveY's units).</param>
        /// <param name="x">Node X, % of travel (InputCurveX's units), whole and increasing.</param>
        /// <param name="endY">Last point Y (InputCurveEndY's units).</param>
        public static void Build(double bitePct, int widthPct, int beforePct, int afterPct, int endPct,
            out float[] y, out float[] x, out float endY)
        {
            int n = MBoosterUiConstants.PedalFeelNodeCount;
            Layout(bitePct, widthPct, out int bite, out int left, out int right, out int nLeft);
            int nRight = n - PeakNodes - nLeft;
            double before = Clamp(beforePct, 0, 100);
            double after = Clamp(afterPct, 0, 100);
            double end = Clamp(endPct, 0, 100);

            x = new float[n];
            y = new float[n];
            int k = 0;
            // Spacing of at least 1 keeps the rounded positions distinct and
            // strictly inside each side.
            for (int i = 1; i <= nLeft; i++, k++)
            {
                int xi = (int)Math.Round(left * i / (double)(nLeft + 1), MidpointRounding.AwayFromZero);
                x[k] = xi;
                y[k] = Pct(before * xi / left);
            }
            x[k] = left; y[k++] = Pct(before);
            x[k] = bite; y[k++] = 100f;
            x[k] = right; y[k++] = Pct(after);
            for (int i = 1; i <= nRight; i++, k++)
            {
                int xi = right + (int)Math.Round((100 - right) * i / (double)(nRight + 1), MidpointRounding.AwayFromZero);
                x[k] = xi;
                y[k] = Pct(after + (end - after) * (xi - right) / (100 - right));
            }
            endY = Pct(end);
        }

        // The peak and its two sides in travel, and how many of the free nodes
        // go below Before.
        private static void Layout(double bitePct, int widthPct, out int bite, out int left, out int right, out int nLeft)
        {
            int free = MBoosterUiConstants.PedalFeelNodeCount - PeakNodes;
            int w = Clamp(widthPct, MBoosterUiConstants.AutoBiteWidthMinPct, MBoosterUiConstants.AutoBiteWidthMaxPct);
            bite = PeakX(bitePct);
            left = Math.Max(MinX, bite - w);
            right = Math.Min(MaxX, bite + w);

            // Whole X positions left free on each side; together always more
            // than `free`, since Width is at most 25.
            int leftRoom = left - MinX;
            int rightRoom = MaxX - right;
            nLeft = (int)Math.Round(free * (double)left / (left + 100 - right), MidpointRounding.AwayFromZero);
            nLeft = Clamp(nLeft, Math.Max(0, free - rightRoom), Math.Min(free, leftRoom));
        }

        private static float Pct(double v) => (float)Math.Round(v, MBoosterUiConstants.PedalFeelYDecimals);

        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : v > hi ? hi : v;
    }
}
