using System;
using System.Collections.Generic;

namespace Azom.Devices.MBooster
{
    /// <summary>
    /// A line of the Pedal Feel graph an effect is set on. The stored curve's are
    /// numbered from the start point; the automatic bite point curve's are counted
    /// outward from the peak, since its nodes renumber as the peak or Width moves.
    /// Values are saved.
    /// </summary>
    public enum MBoosterFeelSegment
    {
        Line1 = 0,
        Line2 = 1,
        Line3 = 2,
        Line4 = 3,
        Line5 = 4,
        Line6 = 5,
        Line7 = 6,
        // Up to Before, then the lines below it down to the start point.
        BiteApproach = 10,
        BiteApproach2 = 20,
        BiteApproach3 = 21,
        BiteApproach4 = 22,
        // Before up to the peak.
        BiteRise = 11,
        // The peak down to After.
        BiteFall = 12,
        // On from After, then the lines above it up to the last point.
        BiteEnd = 13,
        BiteEnd2 = 30,
        BiteEnd3 = 31,
        BiteEnd4 = 32,
    }

    /// <summary>The stroke an effect plays on. Values are saved.</summary>
    public enum MBoosterSegmentEffectKind
    {
        // On the way in: the friction facings starting to slip.
        Press = 0,
        // On the way out: the driveline loading up as they take hold.
        Release = 1,
    }

    /// <summary>
    /// One effect on one Pedal Feel segment (IMBoosterPedalConfig.SegmentEffects).
    /// Scalars only, so the effect worker reads them while the UI writes; the list
    /// itself is replaced, never changed in place. The clutch model behind the
    /// properties: docs/protocol/devices/mbooster.md "Segment effects".
    /// </summary>
    public sealed class MBoosterSegmentEffect
    {
        public MBoosterFeelSegment Segment { get; set; }
        public MBoosterSegmentEffectKind Kind { get; set; }
        public bool Enabled { get; set; }
        public int IntensityPct { get; set; } = 60;
        // How much of the strength comes only on nearing the bite point: 0 = even
        // over the segment, 100 = from nothing at the far end.
        public int BuildUpPct { get; set; } = 70;
        public MBoosterBitePointFrequencyMode FrequencyMode { get; set; } = MBoosterBitePointFrequencyMode.EngineRpm;
        public int RpmFractionPct { get; set; } = MBoosterUiConstants.BitePointRpmFractionDefaultPct;
        public int FrequencyHz { get; set; } = 30;
        // Stick-slip: the strength builds and lets go this often, by this much.
        public int JudderRateHz { get; set; } = 10;
        public int JudderDepthPct { get; set; } = 30;
        // Uneven friction: random strength loss.
        public int RoughnessPct { get; set; } = 35;
        // Strength left while the pedal is held still.
        public int HoldPct { get; set; } = 60;
        // How much the strength follows engine torque: less off the throttle,
        // none in neutral.
        public int EngineLoadPct { get; set; } = 50;

        /// <summary>A new effect of this kind: Press a light, rough rub, Release a
        /// strong, slower judder.</summary>
        public static MBoosterSegmentEffect Create(MBoosterFeelSegment segment, MBoosterSegmentEffectKind kind)
        {
            var e = new MBoosterSegmentEffect { Segment = segment, Kind = kind };
            if (kind == MBoosterSegmentEffectKind.Release)
            {
                e.IntensityPct = 80;
                e.BuildUpPct = 85;
                e.FrequencyHz = 20;
                e.JudderRateHz = 8;
                e.JudderDepthPct = 60;
                e.RoughnessPct = 15;
                e.HoldPct = 100;
                e.EngineLoadPct = 70;
            }
            return e;
        }

        public static MBoosterSegmentEffect? Find(List<MBoosterSegmentEffect>? list,
            MBoosterFeelSegment segment, MBoosterSegmentEffectKind kind) =>
            list?.Find(e => e != null && e.Segment == segment && e.Kind == kind);
    }

    /// <summary>Segment layout and strength, all pure.</summary>
    internal static class MBoosterSegmentFeel
    {
        /// <summary>Lines of the graph: start point, the nodes, last point.</summary>
        public const int LineCount = MBoosterUiConstants.PedalFeelNodeCount + 1;

        /// <summary>The segment a graph line belongs to. <paramref name="peakNode"/> is
        /// the automatic curve's peak node, -1 for the stored curve.</summary>
        public static MBoosterFeelSegment Of(int line, int peakNode)
        {
            if (peakNode < 0) return (MBoosterFeelSegment)Math.Max(0, Math.Min(LineCount - 1, line));
            // Line i runs from point i to i + 1, and node k is point k + 1.
            if (line == peakNode) return MBoosterFeelSegment.BiteRise;
            if (line == peakNode + 1) return MBoosterFeelSegment.BiteFall;
            int below = peakNode - 1 - line, above = line - peakNode - 2;
            if (below == 0) return MBoosterFeelSegment.BiteApproach;
            if (above == 0) return MBoosterFeelSegment.BiteEnd;
            return below > 0 ? MBoosterFeelSegment.BiteApproach2 + (below - 1) : MBoosterFeelSegment.BiteEnd2 + (above - 1);
        }

        /// <summary>A segment's line; -1 when the curve shown doesn't have it.</summary>
        public static int LineOf(MBoosterFeelSegment segment, int peakNode)
        {
            for (int i = 0; i < LineCount; i++)
                if (Of(i, peakNode) == segment) return i;
            return -1;
        }

        /// <summary>Pedal travel (%) a segment spans. <paramref name="x"/>: the six node X.</summary>
        public static bool TryBounds(MBoosterFeelSegment segment, int peakNode, float[] x, out double lo, out double hi)
        {
            lo = hi = 0;
            int line = LineOf(segment, peakNode);
            if (x.Length != LineCount - 1 || line < 0) return false;
            lo = line == 0 ? 0 : x[line - 1];
            hi = line == LineCount - 1 ? 100 : x[line];
            return hi > lo;
        }

        /// <summary>
        /// The travel the pedal passed since the last tick that is nearest the bite
        /// point within the segment; false when it never was in it. With no bite
        /// point known, the end the pedal is moving to stands in for it.
        /// </summary>
        /// <param name="near01">1 at the segment's nearest travel to the bite point, 0 at its farthest.</param>
        public static bool TryReach(double lo, double hi, double from, double to, double bite, bool releasing, out double near01)
        {
            near01 = 0;
            double a = Math.Max(lo, Math.Min(from, to));
            double b = Math.Min(hi, Math.Max(from, to));
            if (a > b) return false;
            if (double.IsNaN(bite)) bite = releasing ? lo : hi;
            double nearest = Distance(bite, lo, hi);
            double farthest = Math.Max(Math.Abs(bite - lo), Math.Abs(bite - hi));
            near01 = farthest > nearest ? 1 - (Distance(bite, a, b) - nearest) / (farthest - nearest) : 1;
            return true;
        }

        // From a point to the nearest of a range.
        private static double Distance(double v, double lo, double hi) => v < lo ? lo - v : v > hi ? v - hi : 0;

        /// <summary>Build-up's share (0..1) of an effect's strength.</summary>
        /// <param name="near01">As <see cref="TryReach"/> gives it.</param>
        public static double BuildUp(MBoosterSegmentEffect e, double near01)
        {
            double build = Pct(e.BuildUpPct);
            return 1 - build + build * near01 * near01 * (3 - 2 * near01);
        }

        /// <summary>Effect strength (0..1) before the motor ceiling.</summary>
        /// <param name="moving01">1 while the pedal moves, 0 held still.</param>
        /// <param name="torque01">Engine torque on the clutch: 0 in neutral.</param>
        public static double Strength(MBoosterSegmentEffect e, double near01, double moving01, double torque01)
        {
            double hold = Pct(e.HoldPct);
            double load = Pct(e.EngineLoadPct);
            return Pct(e.IntensityPct)
                * BuildUp(e, near01)
                * (hold + (1 - hold) * moving01)
                * (1 - load + load * torque01);
        }

        /// <summary>Whether an effect plays while the pedal travels this way
        /// (<see cref="MBoosterPedalMotion.Direction"/>).</summary>
        public static bool Plays(MBoosterSegmentEffectKind kind, int motion) =>
            kind == MBoosterSegmentEffectKind.Release ? motion < 0 : motion > 0;

        public static double Pct(int v) => v <= 0 ? 0 : v >= 100 ? 1 : v / 100.0;
    }

    /// <summary>
    /// Which way a pedal travels and whether it still moves, from its travel each
    /// tick. A held pedal keeps the way it last moved; it turns only once its smoothed
    /// travel comes back <see cref="TurnPct"/> from its farthest point, so neither a
    /// trembling foot nor the effect's own shaking can flip it. One at rest can only
    /// be pressed next. <see cref="To"/> runs ahead of a moving pedal by the time a
    /// frame takes to reach the motor, so a fast one is felt on time.
    /// </summary>
    internal struct MBoosterPedalMotion
    {
        /// <summary>Travel (%) below which the pedal is at rest.</summary>
        public const double RestPct = 1.0;
        private const double TurnPct = 2.0;
        private const double SmoothSec = 0.03;
        // Travel speed (%/s) that counts as fully moving.
        private const double MovingPctPerSec = 15.0;
        private const double SettleSec = 0.12;
        // One motor tick.
        private const double LeadSec = 0.02;

        private bool _seen;
        private double _smooth;
        private double _extreme;
        private double _last;
        private double _beforeLast;

        /// <summary>+1 pressing, -1 releasing, 0 not known yet.</summary>
        public int Direction { get; private set; }
        public double Moving01 { get; private set; }
        /// <summary>The stretch passed: from the travel at the previous update to
        /// where the pedal is about to be.</summary>
        public double From { get; private set; }
        public double To { get; private set; }

        public void Update(double travelPct, double dtSec)
        {
            if (!_seen)
            {
                _seen = true;
                _smooth = _extreme = _last = _beforeLast = From = To = travelPct;
                return;
            }
            // Over two updates: the reading can repeat for one.
            double speed = (travelPct - _beforeLast) / (2 * dtSec);
            From = _last;
            _beforeLast = _last;
            _last = travelPct;

            _smooth += (travelPct - _smooth) * (1 - Math.Exp(-dtSec / SmoothSec));
            double delta = _smooth - _extreme;
            if (Math.Max(From, travelPct) < RestPct)
            {
                Direction = 1;
                _smooth = _extreme = travelPct;
            }
            else if (Direction != 0 && delta * Direction >= 0) _extreme = _smooth;
            else if (Math.Abs(delta) >= TurnPct) { Direction = Math.Sign(delta); _extreme = _smooth; }

            To = speed * Direction > 0 ? Math.Max(0, Math.Min(100, travelPct + speed * LeadSec)) : travelPct;
            double speed01 = Math.Min(1, Math.Abs(speed) / MovingPctPerSec);
            Moving01 = Math.Max(speed01, Moving01 * Math.Exp(-dtSec / SettleSec));
        }

        public void Reset() => this = default;
    }
}
