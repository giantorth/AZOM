using System;
using Azom.Devices.MBooster;

namespace UnitTests
{
    /// <summary>Pedal Feel segment effects: layout, strength and pedal motion.</summary>
    public static class SegmentFeelTests
    {
        private const double Tick = 0.02;

        private static void Near(double expected, double actual, string what)
        {
            if (Math.Abs(expected - actual) > 1e-6) throw new Exception($"{what}: expected {expected}, got {actual}");
        }

        public static void TestTemplateSegmentsMeetAtThePeak()
        {
            for (int bite = MBoosterUiConstants.BitePointMinPct; bite <= MBoosterUiConstants.BitePointMaxPct; bite++)
                foreach (int width in new[] { 2, 8, 25 })
                {
                    MBoosterAutoBiteCurve.Build(bite, width, 50, 40, 40, out _, out var x, out _);
                    int peak = MBoosterAutoBiteCurve.PeakNode(bite, width);
                    string at = $"bite {bite} width {width}";
                    double end = 0;
                    var seen = new System.Collections.Generic.HashSet<MBoosterFeelSegment>();
                    for (int line = 0; line < MBoosterSegmentFeel.LineCount; line++)
                    {
                        var s = MBoosterSegmentFeel.Of(line, peak);
                        Assert.True(Enum.IsDefined(typeof(MBoosterFeelSegment), s) && seen.Add(s), $"{at}: line {line} is its own segment");
                        Assert.Equal(line, MBoosterSegmentFeel.LineOf(s, peak), $"{at}: {s}");
                        Assert.True(MBoosterSegmentFeel.TryBounds(s, peak, x, out double lo, out double hi), $"{at}: {s}");
                        Near(end, lo, $"{at}: {s} start");
                        end = hi;
                        if (s == MBoosterFeelSegment.BiteRise) Near(bite, hi, $"{at}: peak");
                    }
                    Near(100, end, $"{at}: end");
                    Assert.Equal(-1, MBoosterSegmentFeel.LineOf(MBoosterFeelSegment.Line1, peak), $"{at}: no stored line");
                }
        }

        public static void TestPeakStaysWithinBitePointRange()
        {
            Assert.Equal(MBoosterUiConstants.BitePointMinPct, MBoosterAutoBiteCurve.PeakX(0), "below");
            Assert.Equal(MBoosterUiConstants.BitePointMaxPct, MBoosterAutoBiteCurve.PeakX(100), "above");
        }

        public static void TestDefaultBiteCurve()
        {
            var p = new MBoosterAutoBiteFeel();
            MBoosterAutoBiteCurve.Build(35, p.WidthPct, p.BeforePct, p.AfterPct, p.EndPct, out var y, out var x, out float endY);
            Assert.Equal("14 27 35 43 62 81", string.Join(" ", x), "x");
            Assert.Equal("25.93 50 100 40 60 80", string.Join(" ", y), "y");
            Near(100, endY, "last point");
        }

        public static void TestStoredSegments()
        {
            var x = new float[] { 10, 20, 30, 40, 50, 60 };
            Assert.True(MBoosterSegmentFeel.TryBounds(MBoosterFeelSegment.Line1, -1, x, out double lo, out double hi), "first");
            Near(0, lo, "first lo"); Near(10, hi, "first hi");
            Assert.True(MBoosterSegmentFeel.TryBounds(MBoosterFeelSegment.Line7, -1, x, out lo, out hi), "last");
            Near(60, lo, "last lo"); Near(100, hi, "last hi");
            Assert.True(!MBoosterSegmentFeel.TryBounds(MBoosterFeelSegment.BiteRise, -1, x, out _, out _), "no bite segment");
        }

        public static void TestReachRisesTowardBite()
        {
            Assert.True(MBoosterSegmentFeel.TryReach(30, 40, 30, 30, 40, false, out double near), "at the far end");
            Near(0, near, "far end");
            MBoosterSegmentFeel.TryReach(30, 40, 38, 40, 40, false, out near);
            Near(1, near, "bite end");
            // Bite below the segment: strongest at its low end.
            MBoosterSegmentFeel.TryReach(40, 50, 40, 40, 30, true, out near);
            Near(1, near, "low end");
            // A stab across the whole segment in one tick still passes its bite.
            Assert.True(MBoosterSegmentFeel.TryReach(30, 40, 5, 90, 35, false, out near), "stab");
            Near(1, near, "stab strength");
            Assert.True(!MBoosterSegmentFeel.TryReach(30, 40, 41, 60, 35, false, out _), "past");
            // No bite point known: strongest at the end the pedal heads for.
            MBoosterSegmentFeel.TryReach(30, 40, 30, 30, double.NaN, true, out near);
            Near(1, near, "releasing end");
        }

        public static void TestStrengthProperties()
        {
            var e = new MBoosterSegmentEffect { IntensityPct = 50, BuildUpPct = 100, HoldPct = 40, EngineLoadPct = 100 };
            Near(0, MBoosterSegmentFeel.Strength(e, 0, 1, 1), "nothing far from the bite");
            Near(0.5, MBoosterSegmentFeel.Strength(e, 1, 1, 1), "full at the bite");
            Near(0.2, MBoosterSegmentFeel.Strength(e, 1, 0, 1), "held still");
            Near(0, MBoosterSegmentFeel.Strength(e, 1, 1, 0), "neutral");
        }

        public static void TestEffectsPlayOnTheirOwnStroke()
        {
            Assert.True(MBoosterSegmentFeel.Plays(MBoosterSegmentEffectKind.Press, 1), "press while pressing");
            Assert.True(!MBoosterSegmentFeel.Plays(MBoosterSegmentEffectKind.Press, -1), "press while releasing");
            Assert.True(MBoosterSegmentFeel.Plays(MBoosterSegmentEffectKind.Release, -1), "release while releasing");
            Assert.True(!MBoosterSegmentFeel.Plays(MBoosterSegmentEffectKind.Release, 1), "release while pressing");
            Assert.True(!MBoosterSegmentFeel.Plays(MBoosterSegmentEffectKind.Press, 0)
                && !MBoosterSegmentFeel.Plays(MBoosterSegmentEffectKind.Release, 0), "nothing before the pedal moves");
        }

        // A steady stroke at 30 %/s with the pedal shaking on top.
        private static int Turned(double shakePct, double hz, int way)
        {
            var m = new MBoosterPedalMotion();
            double start = way > 0 ? 0 : 90;
            for (int i = 0; i < 25; i++) m.Update(way > 0 ? 0 : 60 + i * 1.2, Tick);
            int wrong = 0;
            for (int i = 0; i < 130; i++)
            {
                double at = start + way * i * 0.6;
                m.Update(at + shakePct * Math.Sin(2 * Math.PI * hz * i * Tick), Tick);
                if (Math.Abs(at - start) > 6 && m.Direction != way) wrong++;
            }
            return wrong;
        }

        public static void TestShakingPedalKeepsItsDirection()
        {
            foreach (double hz in new[] { 8.0, 10, 17, 29 })
                foreach (double shake in new[] { 0.3, 0.7, 1.0 })
                {
                    Assert.Equal(0, Turned(shake, hz, 1), $"pressing, {shake} % at {hz} Hz");
                    Assert.Equal(0, Turned(shake, hz, -1), $"releasing, {shake} % at {hz} Hz");
                }
        }

        public static void TestMotionFollowsARealTurn()
        {
            var m = new MBoosterPedalMotion();
            for (int i = 0; i <= 25; i++) m.Update(i * 2, Tick);
            Assert.Equal(1, m.Direction, "pressing");
            for (int i = 0; i < 100; i++) m.Update(49.5, Tick);
            Assert.True(m.Moving01 < 0.01, "settled");
            Assert.Equal(1, m.Direction, "held keeps the way");
            // Slow, 10 %/s: seen within 4 % of travel.
            for (int i = 1; i <= 20; i++) m.Update(49.5 - i * 0.2, Tick);
            Assert.Equal(-1, m.Direction, "slow release");
            // Fast: seen on the tick it moves.
            for (int i = 0; i <= 25; i++) m.Update(50 + i, Tick);
            m.Update(60, Tick);
            Assert.Equal(-1, m.Direction, "fast release");
        }

        public static void TestPedalAtRestIsPressedNext()
        {
            var m = new MBoosterPedalMotion();
            for (int i = 0; i <= 10; i++) m.Update(20 - i * 2, Tick);
            Assert.Equal(-1, m.Direction, "released all the way");
            m.Update(0, Tick);
            m.Update(0, Tick);
            m.Update(1.2, Tick);
            Assert.Equal(1, m.Direction, "pressing at once");
        }

        public static void TestMotionRunsAhead()
        {
            var m = new MBoosterPedalMotion();
            for (int i = 0; i <= 5; i++) m.Update(i * 4, Tick);
            Near(24, m.To, "one tick ahead of 20 %");
            Near(16, m.From, "from the last reading");
            for (int i = 0; i < 3; i++) m.Update(20, Tick);
            Near(20, m.To, "nothing ahead once still");
            for (int i = 0; i < 6; i++) m.Update(20 + 16 * (i + 1), Tick);
            Assert.True(m.To <= 100, "within travel");
        }

        public static void TestClutchWaveformStaysInRange()
        {
            for (int i = 0; i < 500; i++)
            {
                double v = MBoosterEffectSynthesizer.SynthesizeClutch(0.1, i * 0.37, 1, 1, i * Tick);
                Assert.True(v >= 0 && v <= 0.1, $"sample {i}: {v}");
            }
            Near(0.1, MBoosterEffectSynthesizer.SynthesizeClutch(0.1, 0, 0, 0, 0), "smooth and steady");
        }
    }
}
