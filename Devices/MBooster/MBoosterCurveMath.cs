using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using Azom.Protocol;

namespace Azom.Devices.MBooster
{
    /// <summary>
    /// The mBooster's curve math, all pure: the output mapping (travel ⇄ output through
    /// the device's Min/Max + Y1..Y5), the retired host-side output curve kept for
    /// resampling saved and imported curves, the Pedal Feel curve (Deadzone → Max Force
    /// through the 8-point graph), and the Sensor Output Ratio / auto-deadzone helpers.
    /// </summary>
    internal static class MBoosterCurveMath
    {
        private static double CubicBezier(double p0, double c1, double c2, double p1, double t)
        {
            double mt = 1 - t;
            return mt * mt * mt * p0 + 3 * mt * mt * t * c1 + 3 * mt * t * t * c2 + t * t * t * p1;
        }

        /// <summary>
        /// Catmull-Rom evaluation through nodes at arbitrary X, with an
        /// implicit (0,0) origin and a flat plateau past the last node — the
        /// shape the retired host-side output curve
        /// (<c>CurveX</c>/<c>CurveY</c>) had. Kept for resampling saved and
        /// imported curves onto the device curve (see AzomPlugin's curve
        /// migrations and PitHousePedalsMapper).
        /// </summary>
        internal static double EvaluateCurveArbitraryX(float[] xs, float[] ys, double x)
        {
            if (xs == null || ys == null || xs.Length < 2 || xs.Length != ys.Length) return x;
            int n = xs.Length;
            CurvePoints(xs, ys, out var px, out var py);

            if (x <= 0) return 0;
            if (x >= px[n + 1]) return py[n + 1];

            int i = 0;
            for (int k = 0; k <= n; k++)
            {
                if (x >= px[k] && x <= px[k + 1]) { i = k; break; }
            }
            if (px[i + 1] <= px[i]) return py[i]; // degenerate (equal X) — shouldn't happen given drag clamping

            // Control Y clamped to 0-100 so (convex hull) the output never
            // leaves 0-100 — a first node at Y=0 is then a true flat deadzone
            // instead of dipping negative.
            SegmentControls(px, py, i, clampY: true, out double c1x, out double c1y, out double c2x, out double c2y);

            double lo = 0, hi = 1;
            for (int iter = 0; iter < 24; iter++)
            {
                double t = (lo + hi) / 2.0;
                double bx = CubicBezier(px[i], c1x, c2x, px[i + 1], t);
                if (bx < x) lo = t; else hi = t;
            }
            return CubicBezier(py[i], c1y, c2y, py[i + 1], (lo + hi) / 2.0);
        }

        // Samples per segment when looking for where a curve first reaches a
        // value, as MozaCurveEditor's threshold marker does.
        private const int CrossingSteps = 32;

        /// <summary>
        /// Pedal travel (0..100) where an output mapping (Min, Max, y1..y5; see
        /// <see cref="ResolveOutputMapping"/>) first reaches
        /// <paramref name="outputPct"/>, on the curve its graph draws
        /// (MozaCurveEditor, EndpointRangeMode): 0 up to Min, y1..y5 evenly
        /// spaced on to Max, flat after. NaN when it never does.
        /// </summary>
        internal static double OutputMappingTravelAt(int min, int max, float[] curve, double outputPct)
        {
            if (double.IsNaN(outputPct) || !OutputMappingPoints(min, max, curve, out var px, out var py)) return double.NaN;
            int n = MBoosterUiConstants.SimInputMappingNodeCount;

            // Segment 0, the lead-in from (0,0), isn't drawn: output is 0 there.
            for (int i = 1; i < n; i++)
            {
                SegmentControls(px, py, i, clampY: false, out double c1x, out double c1y, out double c2x, out double c2y);
                double prevT = 0;
                for (int s = 0; s <= CrossingSteps; s++)
                {
                    double t = (double)s / CrossingSteps;
                    if (CubicBezier(py[i], c1y, c2y, py[i + 1], t) < outputPct)
                    {
                        prevT = t;
                        continue;
                    }
                    // A later segment starts where the previous one ended, so
                    // this is the start point.
                    if (s == 0) return px[i];
                    double lo = prevT, hi = t;
                    for (int iter = 0; iter < 24; iter++)
                    {
                        double tm = (lo + hi) / 2.0;
                        if (CubicBezier(py[i], c1y, c2y, py[i + 1], tm) < outputPct) lo = tm; else hi = tm;
                    }
                    return CubicBezier(px[i], c1x, c2x, px[i + 1], hi);
                }
            }
            return double.NaN;
        }

        /// <summary>
        /// Output (0..100) an output mapping gives at pedal travel
        /// <paramref name="travelPct"/>, on the curve its graph draws (see
        /// <see cref="OutputMappingTravelAt"/>, its inverse): 0 up to Min, flat
        /// after Max. NaN on a collapsed range.
        /// </summary>
        internal static double OutputMappingOutputAt(int min, int max, float[] curve, double travelPct)
        {
            if (double.IsNaN(travelPct) || !OutputMappingPoints(min, max, curve, out var px, out var py)) return double.NaN;
            int n = MBoosterUiConstants.SimInputMappingNodeCount;
            if (travelPct <= px[1]) return 0;
            int i = 1;
            while (i < n && travelPct > px[i + 1]) i++;
            if (i >= n) return py[n];
            SegmentControls(px, py, i, clampY: false, out double c1x, out double c1y, out double c2x, out double c2y);
            double lo = 0, hi = 1;
            for (int iter = 0; iter < 24; iter++)
            {
                double tm = (lo + hi) / 2.0;
                if (CubicBezier(px[i], c1x, c2x, px[i + 1], tm) < travelPct) lo = tm; else hi = tm;
            }
            return Math.Max(0, Math.Min(100, CubicBezier(py[i], c1y, c2y, py[i + 1], (lo + hi) / 2.0)));
        }

        // An output mapping's curve points (CurvePoints): Min at 0, y1..y5
        // evenly spaced on to Max. False on a collapsed range.
        private static bool OutputMappingPoints(int min, int max, float[] curve, out double[] px, out double[] py)
        {
            int n = MBoosterUiConstants.SimInputMappingNodeCount;
            px = py = Array.Empty<double>();
            if (curve == null || curve.Length != n - 1 || max <= min) return false;
            var xs = new float[n];
            var ys = new float[n];
            for (int k = 0; k < n; k++)
            {
                xs[k] = min + k * (max - min) / (float)(n - 1);
                ys[k] = k == 0 ? 0f : Math.Max(0f, Math.Min(100f, curve[k - 1]));
            }
            CurvePoints(xs, ys, out px, out py);
            return true;
        }

        /// <summary>
        /// The least travel (0..100) that gives the output reading
        /// <paramref name="outputPct"/> through this mapping: 0 for no output
        /// (travel up to Min doesn't show), where the mapping first tops out
        /// for a reading at or past its top. NaN on a collapsed range.
        /// </summary>
        internal static double OutputMappingTravelOf(int min, int max, float[] curve, double outputPct)
        {
            if (double.IsNaN(outputPct) || curve == null || curve.Length == 0) return double.NaN;
            if (outputPct <= 0) return 0;
            // Every point lies on the curve, so it reaches the highest.
            double top = 0;
            foreach (float y in curve) top = Math.Max(top, Math.Min(100f, y));
            return OutputMappingTravelAt(min, max, curve, Math.Min(outputPct, top));
        }

        /// <summary>
        /// Travel (0..100) of an active pedal whose HID axis reads
        /// <paramref name="outputPct"/> (<see cref="OutputMappingTravelOf"/>).
        /// Only while the angle sensor alone drives its output — Sensor Output
        /// Ratio 0, the profile's or else the unit's — since a load cell share
        /// isn't travel. NaN otherwise, or for an axis with no role.
        /// </summary>
        internal static double PedalTravelPct(IMBoosterPedalConfig cfg, MBoosterDeviceController c, int axis, double outputPct)
        {
            float ratio = EffectiveSensorRatioPct(cfg, c.AxisRole(axis));
            if (ratio < 0 && c.OwnsSingletonRegisters(axis) && c.TryCalibDeviceForAxis(axis, out byte dev))
                ratio = c.OutputRegisterValue(dev, "mbooster-brake-angle-ratio");
            if (ratio != 0 || !ResolveOutputMapping(cfg, c, axis, out int min, out int max, out float[] curve))
                return double.NaN;
            return OutputMappingTravelOf(min, max, curve, outputPct);
        }

        // (0,0), the nodes, and the last node again: the points the
        // Catmull-Rom curve above runs through, padded so the end tangents
        // are flat — as MozaCurveEditor draws it.
        private static void CurvePoints(float[] xs, float[] ys, out double[] px, out double[] py)
        {
            int n = xs.Length;
            px = new double[n + 2];
            py = new double[n + 2];
            for (int k = 0; k < n; k++) { px[k + 1] = xs[k]; py[k + 1] = ys[k]; }
            px[n + 1] = xs[n - 1];
            py[n + 1] = ys[n - 1];
        }

        // Bezier control points of the segment px[i] → px[i + 1].
        private static void SegmentControls(double[] px, double[] py, int i, bool clampY,
            out double c1x, out double c1y, out double c2x, out double c2y)
        {
            int p0 = i == 0 ? 0 : i - 1;
            int p3 = i + 2 >= px.Length ? i + 1 : i + 2;
            c1x = px[i] + (px[i + 1] - px[p0]) / 6.0;
            c1y = py[i] + (py[i + 1] - py[p0]) / 6.0;
            c2x = px[i + 1] - (px[p3] - px[i]) / 6.0;
            c2y = py[i + 1] - (py[p3] - py[i]) / 6.0;
            if (!clampY) return;
            c1y = Math.Max(0, Math.Min(100, c1y));
            c2y = Math.Max(0, Math.Min(100, c2y));
        }

        // Un-dragged node X of the retired host-side output curve (CurveY
        // with CurveX null): 100/6 * k for k=1..6.
        internal static readonly float[] LegacyOutputCurveDefaultX =
            { 100f / 6f, 200f / 6f, 300f / 6f, 400f / 6f, 500f / 6f, 600f / 6f };

        /// <summary>
        /// Move one pedal's retired host-side output curve (CurveY/CurveX) onto
        /// the device curve (HardwareCurveY over Min..Max) and clear it. The
        /// host curve shaped the device's already range-mapped output, so the
        /// two compose: a leading run of nodes at 0 becomes the range start, the
        /// last node's X the range end (the host curve plateaued past it), and
        /// y1..y5 are the composed output at the five evenly spaced points. An
        /// unset Min/Max is taken as 0/100 and only written when it moves. A
        /// HardwareCurveY already set is what the device ran — it wins. True if
        /// anything changed.
        /// </summary>
        internal static bool MigrateLegacyOutputCurve(IMBoosterPedalConfig cfg)
        {
            if (cfg.CurveY == null && cfg.CurveX == null) return false;
            var ys = cfg.CurveY;
            var xs = cfg.CurveX;
            cfg.CurveY = null;
            cfg.CurveX = null;
            int n = MBoosterUiConstants.SimInputMappingNodeCount;
            if (ys == null || ys.Length != n) return true;
            if (cfg.HardwareCurveY != null && cfg.HardwareCurveY.Length == 5) return true;
            if (xs == null || xs.Length != n) xs = LegacyOutputCurveDefaultX;

            // Legacy curve domain: 0..100 across the device's own range.
            double start = 0;
            for (int k = 0; k < n && ys[k] <= 0; k++) start = xs[k];
            double end = Math.Max(start, xs[n - 1]);

            int m0 = cfg.Min >= 0 ? cfg.Min : 0;
            int m1 = cfg.Max >= 0 ? cfg.Max : 100;
            if (m1 <= m0) m1 = Math.Min(100, m0 + MBoosterUiConstants.OutputCurveMinRangePct);
            double span = m1 - m0;
            int newMin = (int)Math.Round(m0 + start / 100.0 * span);
            int newMax = (int)Math.Round(m0 + end / 100.0 * span);
            if (newMax - newMin < MBoosterUiConstants.OutputCurveMinRangePct)
            {
                newMax = Math.Min(100, newMin + MBoosterUiConstants.OutputCurveMinRangePct);
                newMin = newMax - MBoosterUiConstants.OutputCurveMinRangePct;
            }

            var curve = new float[5];
            for (int k = 1; k <= 5; k++)
            {
                double raw = newMin + k * (newMax - newMin) / 5.0;
                double u = span > 0 ? (raw - m0) / span * 100.0 : 100.0;
                double y = EvaluateCurveArbitraryX(xs, ys, u);
                curve[k - 1] = (float)Math.Round(Math.Max(0, Math.Min(100, y)));
            }
            cfg.HardwareCurveY = curve;
            if (cfg.Min >= 0 || newMin != 0) cfg.Min = newMin;
            if (cfg.Max >= 0 || newMax != 100) cfg.Max = newMax;
            return true;
        }

        /// <summary>
        /// The output mapping (curve, Min, Max) part by part: the profile's
        /// value where set, else what the unit reports
        /// (<paramref name="reported"/>: "min", "max", "y1".."y5" → value, -1
        /// unknown), else Linear 0–100.
        /// </summary>
        internal static void ResolveOutputMapping(IMBoosterPedalConfig? cfg, Func<string, int> reported,
            out int min, out int max, out float[] curve)
        {
            int r = reported("min");
            min = cfg != null && cfg.Min >= 0 ? cfg.Min : r >= 0 ? r : 0;
            r = reported("max");
            max = cfg != null && cfg.Max >= 0 ? cfg.Max : r >= 0 ? r : 100;
            var stored = cfg?.HardwareCurveY;
            if (stored != null && stored.Length == 5)
            {
                curve = (float[])stored.Clone();
                return;
            }
            curve = (float[])MBoosterUiConstants.LinearOutputCurve.Clone();
            for (int i = 0; i < 5; i++)
            {
                r = reported($"y{i + 1}");
                if (r >= 0) curve[i] = r;
            }
        }

        /// <summary>As above for one axis of <paramref name="c"/>, with the
        /// read-back of the unit its role writes to. False, and Linear 0–100,
        /// for an axis with no role.</summary>
        internal static bool ResolveOutputMapping(IMBoosterPedalConfig? cfg, MBoosterDeviceController c, int axis,
            out int min, out int max, out float[] curve)
        {
            string? prefix = c.RolePrefixForAxis(axis);
            bool haveDev = c.TryCalibDeviceForAxis(axis, out byte dev);
            ResolveOutputMapping(prefix == null ? null : cfg,
                f => prefix != null && haveDev ? c.OutputRegisterValue(dev, $"mbooster-{prefix}-{f}") : -1,
                out min, out max, out curve);
            return prefix != null;
        }

        /// <summary>Store the whole output mapping
        /// (<see cref="ResolveOutputMapping"/>), so no part of it is left to
        /// whatever the previous profile wrote.</summary>
        internal static void PinOutputMapping(IMBoosterPedalConfig cfg, Func<string, int> reported)
        {
            ResolveOutputMapping(cfg, reported, out int min, out int max, out float[] curve);
            cfg.Min = min;
            cfg.Max = max;
            cfg.HardwareCurveY = curve;
        }

        /// <summary>Some, not all, of the output mapping stored.</summary>
        internal static bool IsPartialOutputMapping(IMBoosterPedalConfig cfg)
        {
            int set = (cfg.Min >= 0 ? 1 : 0) + (cfg.Max >= 0 ? 1 : 0)
                    + (cfg.HardwareCurveY != null && cfg.HardwareCurveY.Length == 5 ? 1 : 0);
            return set > 0 && set < 3;
        }

        /// <summary>The unit has reported all seven output registers.</summary>
        internal static bool HasOutputReadBack(Func<string, int> reported)
        {
            if (reported("min") < 0 || reported("max") < 0) return false;
            for (int i = 1; i <= 5; i++)
                if (reported($"y{i}") < 0) return false;
            return true;
        }

        // Default/un-dragged shape of the Pedal Feel curve's 6 Y nodes
        // (mbooster-brake-feelcurve-1..6, cmdId 0xAB selectors 0x08-0x0D),
        // as a fraction (0-1) of the way from Deadzone to Max Force —
        // REVISED to evenly-spaced sevenths (k/7 for k=1..6). Sevenths are
        // what "evenly spaced" means here: these 6 are the interior points
        // of an 8-point graph whose two ends are fixed and undraggable —
        // (0,0) = Deadzone (0x07) and (100,100) = Max Force (0x0E). A "Deadzone
        // slider does nothing" report prompted 4 fresh sweeps
        // (clutch-0-8kg-deadzone-sweep.pcapng, clutch-4-20kg-maxforce-sweep
        // .pcapng, throttle-0-6kg-deadzone-sweep.pcapng, throttle-4-20kg-
        // maxforce-sweep.pcapng): (value - deadzone) / (maxForce - deadzone)
        // landed within ~0.005 of k/7 at every sweep point on both roles,
        // while the previous asymmetric constants below were off by up to
        // 1.7kg — enough to visibly distort the curve on every Deadzone/Max
        // Force edit. Those constants were originally measured off a single
        // Brake unit's un-dragged curve (max-force-24-75-128-166-200.pcapng
        // / deadzone-0-5-11-14.pcapng) and assumed to be the factory Linear
        // default; that unit almost certainly already carried a non-default
        // curve from earlier testing, not evidence of a genuinely
        // non-uniform default shape. Previous (WRONG) measured values, kept
        // for history: { 0.08049, 0.19495, 0.44245, 0.72433, 0.90040,
        // 0.97910 }. See docs/protocol/devices/mbooster.md "Pedal Feel" and
        // bug bundles 5VR5AQ8Y / mBooster-deadzone-no-effect.
        internal static readonly double[] FeelCurveFractions =
            { 1.0 / 7, 2.0 / 7, 3.0 / 7, 4.0 / 7, 5.0 / 7, 6.0 / 7 };

        /// <summary>
        /// The 6 Y points of the Pedal Feel curve, in kg, ready to write to
        /// <c>mbooster-brake-feelcurve-1..6</c> — see
        /// <see cref="MBoosterDeviceController.PushFeelCurveResync"/>. Each
        /// node in <paramref name="inputCurve"/> is a percentage (0-100) of
        /// the Deadzone-Max Force span; falls back to
        /// <see cref="FeelCurveFractions"/> (the Linear default) for any
        /// node the user hasn't customized (null or wrong-length array).
        /// </summary>
        internal static double[] ComputeFeelCurveY(double deadzoneKg, double maxForceKg, float[]? inputCurve = null)
        {
            double range = maxForceKg - deadzoneKg;
            int n = FeelCurveFractions.Length;
            bool haveCurve = inputCurve != null && inputCurve.Length == n;
            var result = new double[n];
            for (int i = 0; i < n; i++)
            {
                double frac01 = haveCurve ? inputCurve![i] / 100.0 : FeelCurveFractions[i];
                result[i] = deadzoneKg + frac01 * range;
            }
            return result;
        }

        /// <summary>
        /// The Pedal Feel graph's last point in kg (selector 0x0E) —
        /// <paramref name="endPct"/> of the Deadzone-Max Force span, Max
        /// Force itself when unset (&lt; 0).
        /// </summary>
        internal static double ComputeFeelCurveEndY(double deadzoneKg, double maxForceKg, float endPct)
            => endPct >= 0 ? deadzoneKg + endPct / 100.0 * (maxForceKg - deadzoneKg) : maxForceKg;

        /// <summary>
        /// The 6 X points of the Pedal Feel curve, in kg, ready to write to
        /// <c>mbooster-brake-feelcurve-x-1..6</c>. UNLIKE the Y nodes above,
        /// X is NOT relative to the pedal's own Deadzone-Max Force span —
        /// the same 4 sweeps documented on <see cref="FeelCurveFractions"/>
        /// showed the X selectors (0xAB 0x01-0x06) sent bit-for-bit
        /// identical values across an ENTIRE Deadzone sweep and an entire
        /// Max Force sweep, on both Throttle and Clutch, landing within
        /// ~0.15kg of k/7 * 200 — the fixed 0-200kg full-scale every other
        /// Pedal Feel field shares (see
        /// <see cref="MozaMBoosterProtocol.EncodeThresholdKg"/>) —
        /// regardless of that pedal's actual configured Deadzone/Max Force.
        /// Each node in <paramref name="inputCurve"/> is a percentage
        /// (0-100) of that same fixed 0-200kg scale (NOT of Deadzone-Max
        /// Force, unlike Y's <paramref name="inputCurve"/> above).
        /// </summary>
        internal static double[] ComputeFeelCurveX(float[]? inputCurve = null)
        {
            int n = FeelCurveFractions.Length;
            bool haveCurve = inputCurve != null && inputCurve.Length == n;
            var result = new double[n];
            for (int i = 0; i < n; i++)
            {
                double frac01 = haveCurve ? inputCurve![i] / 100.0 : FeelCurveFractions[i];
                result[i] = frac01 * 200.0;
            }
            return result;
        }

        /// <summary>The Pedal Feel nodes' X in % of travel: the stored ones, else
        /// evenly spaced.</summary>
        internal static float[] FeelCurveXPct(IMBoosterPedalConfig cfg) =>
            cfg.InputCurveX is { } x && x.Length == MBoosterUiConstants.PedalFeelNodeCount
                ? x : Array.ConvertAll(FeelCurveFractions, f => (float)(f * 100.0));

        /// <summary>A bite point in this clutch pedal's output
        /// (<paramref name="outputPct"/>, its HID reading) in its travel (0..100):
        /// where its Sim Input Mapping first reaches it. NaN when unknown, when the
        /// mapping never gets there, or for a pedal without the Clutch role.</summary>
        internal static double ClutchBiteTravelPct(IMBoosterPedalConfig cfg, MBoosterDeviceController c, int axis, double outputPct)
        {
            if (double.IsNaN(outputPct) || c.AxisRole(axis) != MBoosterRole.Clutch
                || !ResolveOutputMapping(cfg, c, axis, out int min, out int max, out float[] curve))
                return double.NaN;
            return OutputMappingTravelAt(min, max, curve, outputPct);
        }

        /// <summary>The bite point the automatic curve peaks at in this clutch
        /// pedal's travel (0..100): Manual's, else the calibrated one
        /// (<see cref="ClutchBiteTravelPct"/>).</summary>
        internal static double AutoBiteTravelPct(IMBoosterPedalConfig cfg, MBoosterDeviceController c, int axis, double outputPct)
        {
            var p = cfg.AutoBiteFeel;
            if (p == null || !p.IsManual) return ClutchBiteTravelPct(cfg, c, axis, outputPct);
            return c.AxisRole(axis) == MBoosterRole.Clutch ? p.ManualBiteTravelPct() : double.NaN;
        }

        /// <summary>
        /// The automatic bite point curve for this pedal when it applies:
        /// Automatic bite point On or Manual, an active clutch, and the bite point
        /// known in pedal travel.
        /// </summary>
        /// <param name="outputPct">The calibrated bite point in the pedal's output; NaN when unknown.</param>
        /// <param name="bite">The bite point it peaks at, travel 0..100 (<see cref="AutoBiteTravelPct"/>).</param>
        internal static bool TryAutoBiteFeelCurve(IMBoosterPedalConfig cfg, MBoosterDeviceController c, int axis, double outputPct,
            out float[] y, out float[] x, out float endY, out double bite)
        {
            y = x = Array.Empty<float>();
            endY = -1;
            bite = double.NaN;
            var p = cfg.AutoBiteFeel;
            if (p == null || !p.Enabled) return false;
            if (c.AxisRole(axis) != MBoosterRole.Clutch || !c.IsAxisMotorized(axis)) return false;
            bite = AutoBiteTravelPct(cfg, c, axis, outputPct);
            if (double.IsNaN(bite)) return false;
            MBoosterAutoBiteCurve.Build(bite, p.WidthPct, p.BeforePct, p.AfterPct, p.EndPct, out y, out x, out endY);
            return true;
        }

        /// <summary>Whether the profile sets any part of the 8-value feel curve
        /// family (Deadzone, Max Force, nodes, last point). Without one, a push
        /// would write defaults over the unit's own values.</summary>
        internal static bool IsFeelCurveSet(IMBoosterPedalConfig cfg) =>
            cfg.DeadzoneKg >= 0 || cfg.MaxForceKg >= 0
            || (cfg.InputCurveY != null && cfg.InputCurveY.Length == MBoosterUiConstants.PedalFeelNodeCount)
            || (cfg.InputCurveX != null && cfg.InputCurveX.Length == MBoosterUiConstants.PedalFeelNodeCount)
            || cfg.InputCurveEndY >= 0;

        /// <summary>Whether Max Force runs to the pedal's full range instead of
        /// <see cref="MBoosterUiConstants.CappedMaxForceKg"/>. A stored force above
        /// the cap always does. Never set: capped for throttle and clutch, except
        /// where a curve was already in use with Max Force unset (200 kg).</summary>
        internal static bool IsMaxForceUncapped(IMBoosterPedalConfig? cfg, MBoosterRole role)
        {
            if (cfg == null || cfg.MaxForceKg > MBoosterUiConstants.CappedMaxForceKg) return true;
            if (cfg.MaxForceUncapped is bool set) return set;
            if (role != MBoosterRole.Throttle && role != MBoosterRole.Clutch) return true;
            return cfg.MaxForceKg < 0 && (IsFeelCurveSet(cfg) || cfg.AutoBiteFeel?.Enabled == true);
        }

        /// <summary>The stored Max Force, or the top of the pedal's range when unset.</summary>
        internal static float EffectiveMaxForceKg(IMBoosterPedalConfig? cfg, MBoosterRole role) =>
            cfg != null && cfg.MaxForceKg >= 0 ? cfg.MaxForceKg
            : IsMaxForceUncapped(cfg, role) ? MBoosterUiConstants.ActiveMaxForceMaxKg
            : MBoosterUiConstants.CappedMaxForceKg;

        /// <summary>Sensor Output Ratio the pedal runs with: angle only (0) for a
        /// clutch on Automatic bite point — with load cell in the mix its output
        /// would dip after the force peak and the bite point it's placed by would
        /// follow the curve — else the stored value (-1 unset).</summary>
        internal static float EffectiveSensorRatioPct(IMBoosterPedalConfig cfg, MBoosterRole role) =>
            role == MBoosterRole.Clutch && cfg.AutoBiteFeel?.Enabled == true ? 0f : cfg.SensorOutputRatioPct;

        /// <summary>
        /// Automatic deadzone's Sim Input Mapping start (Min, whole %): the
        /// output as the pedal leaves the Pedal Feel deadzone. The pedal hasn't
        /// moved yet, so the angle sensor still reads 0 and only the load cell's
        /// share of the blend has risen — Deadzone over Max Threshold (the load
        /// cell's 100%), capped at full.
        /// </summary>
        internal static int AutoDeadzoneStartPct(double sensorRatioPct, double deadzoneKg, double maxThresholdKg)
        {
            if (sensorRatioPct <= 0 || deadzoneKg <= 0) return 0;
            double loadCell01 = maxThresholdKg > 0 ? Math.Min(1.0, deadzoneKg / maxThresholdKg) : 1.0;
            return (int)Math.Round(Math.Min(100.0, sensorRatioPct) * loadCell01, MidpointRounding.AwayFromZero);
        }
    }
}
