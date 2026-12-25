using System;
using System.Collections.Generic;
using System.Linq;

namespace Azom.Devices.MBooster
{
    // Serial force is the motion guide, including in the brake deadzone.
    // Only the part with a measurable output can identify the gain.
    internal sealed class LoadCellCalibration
    {
        internal enum Stage { Rest, Countdown, Press, Release, More, Result, Failed }
        internal enum Issue { None, Settings, Range, Sensor, Gap, Samples, Coverage, Scatter, Offset, Mismatch, Scale, RestTimeout, Stalled }
        internal const int Required = 16, Sections = 8, RequiredSections = 6;
        internal const double Seconds = 7;
        internal const int CountdownSeconds = 3;
        private const double StartTimeout = 10, IdleTimeout = 5, StageLimit = 25;
        private const double RestToleranceKg = 0.4;
        internal Stage Phase { get; private set; }
        internal Issue Problem { get; private set; }
        internal bool DownstrokeProblem { get; private set; }
        internal double Detail { get; private set; }
        internal double RestKg { get; private set; }
        internal double GoalKg { get; private set; }
        internal double CurrentKg { get; private set; }
        internal double DeadzoneKg { get; private set; }
        internal double Position => Math.Max(0, Math.Min(1, (CurrentKg - RestKg) / Math.Max(0.1, GoalKg - RestKg)));
        internal double Guide { get; private set; }
        internal bool Moving { get; private set; }
        internal bool RestOutputHigh { get; private set; }
        internal bool ReturningToRest => Phase == Stage.Release && _steadyFrom >= 0;
        internal bool InDeadzone { get; private set; }
        internal bool TooFast { get; private set; }
        internal int CountdownLeft { get; private set; }
        internal int IdleWarning { get; private set; }
        internal int Readings { get; private set; }
        internal int Samples => Press.Count + Release.Count;
        internal int Factor { get; private set; }
        internal double PressFactor { get; private set; }
        internal double ReleaseFactor { get; private set; }
        internal double ResidualPct { get; private set; }
        internal bool Finished => Phase == Stage.Result || Phase == Stage.Failed;
        internal readonly Pass Press = new Pass(), Release = new Pass();

        internal sealed class Pass
        {
            // X is kg / reported device threshold (also valid with compensation on).
            internal readonly List<(double X, double Y, int Band)> Values = new List<(double, double, int)>();
            internal int Count => Values.Count;
            internal int Bands { get; private set; }
            internal int Mask { get; private set; }
            internal bool Enough => Count >= Required && Bands >= RequiredSections;
            internal void Record(double x, double y, int band)
            {
                if ((Mask & (1 << band)) == 0) { Mask |= 1 << band; Bands++; }
                Values.Add((x, y, band));
            }
        }

        private readonly double _threshold, _min, _max, _estimate;
        private double _last = -1, _steadyFrom = -1, _restOutput, _peak, _guideTime, _pace;
        private double _lowKg, _lastMotion, _lastPosition, _restSum, _initialRest;
        private double _phaseStart, _readyAt, _movingSince, _lastProgress, _bestProgress;
        private int _steadySamples, _reverseCount;
        private bool _additional;

        internal LoadCellCalibration(double thresholdKg, double minFraction, double maxFraction,
            double hintFactor = 0.9153)
        {
            _threshold = thresholdKg;
            _min = minFraction;
            _max = maxFraction;
            // The previous factor estimates a comfortable target only. It never
            // scales the measured data or the regression.
            _estimate = hintFactor >= 0.5 && hintFactor <= 1 ? hintFactor : 0.9153;
            if (!(thresholdKg > 0 && thresholdKg <= 200 && minFraction >= 0 &&
                  maxFraction <= 1 && maxFraction > minFraction))
                Fail(Issue.Settings);
        }

        private void Fail(Issue problem, double detail = 0)
        {
            Detail = detail;
            Problem = problem;
            Phase = Stage.Failed;
        }

        internal void Continue()
        {
            if (Phase != Stage.More) return;
            _additional = true;
            _last = -1;
            _steadyFrom = -1;
            _steadySamples = 0;
            RestOutputHigh = Moving = TooFast = false;
            IdleWarning = 0;
            Problem = Issue.None;
            Phase = Stage.Rest;
        }

        // One sample per distinct, time-aligned pressure report.
        internal void Add(double time, double kg, double fraction)
        {
            if (Finished || time <= _last) return;
            if (!(kg >= -2 && kg <= 250 && fraction >= 0 && fraction <= 1))
            {
                Fail(Issue.Sensor);
                return;
            }
            if (_last >= 0 && time - _last > 0.65 && Phase != Stage.More)
            {
                Fail(Issue.Gap, time - _last);
                return;
            }
            if (_last < 0) _phaseStart = time;
            _last = time;
            double previousKg = CurrentKg;
            CurrentKg = kg;
            InDeadzone = fraction <= _min + 0.0005;
            if (Phase == Stage.More) return;
            Readings++;
            if (Phase == Stage.Rest)
            {
                if (time - _phaseStart >= StartTimeout) { Fail(Issue.RestTimeout); return; }
                RestOutputHigh = fraction > _min + 0.18;
                if (_steadyFrom < 0 || Math.Abs(kg - RestKg) > RestToleranceKg ||
                    Math.Abs(fraction - _restOutput) > 0.015 || RestOutputHigh ||
                    (_additional && kg > _initialRest + RestToleranceKg))
                {
                    _steadyFrom = time;
                    _steadySamples = 0;
                    _restSum = 0;
                    RestKg = kg;
                    _restOutput = fraction;
                }
                _restSum += kg;
                if (++_steadySamples < 4 || time - _steadyFrom < 0.4) return;
                RestKg = _restSum / _steadySamples;
                if (!_additional)
                {
                    _initialRest = RestKg;
                    DeadzoneKg = _min * _threshold / _estimate;
                    _lowKg = Math.Max(RestKg, DeadzoneKg);
                    double low = Math.Max(_min, _restOutput);
                    GoalKg = Math.Min(15, Math.Round((low + 0.75 * (_max - low)) * _threshold / _estimate, 0));
                }
                if (GoalKg - Math.Max(RestKg, _lowKg) < Math.Max(2, 0.14 * _threshold))
                {
                    Fail(Issue.Range);
                    return;
                }
                Phase = Stage.Countdown;
                _phaseStart = time;
                _readyAt = time + CountdownSeconds;
                CountdownLeft = CountdownSeconds;
                Guide = 0;
                return;
            }
            if (Phase == Stage.Countdown)
            {
                // Keep the original resting force if the driver starts early.
                // Re-arm only after the foot is off. Never fit a countdown sample.
                if (time - _phaseStart >= StartTimeout) { Fail(Issue.RestTimeout); return; }
                if (_readyAt < 0 || time < _readyAt)
                {
                    if (kg > RestKg + RestToleranceKg || fraction > _restOutput + 0.025)
                        _readyAt = -1;
                    else if (_readyAt < 0)
                        _readyAt = time + CountdownSeconds;
                    CountdownLeft = _readyAt < 0 ? 0 : (int)Math.Ceiling(_readyAt - time);
                    return;
                }
                CountdownLeft = 0;
                Begin(Stage.Press, time);
            }

            // Do not count stationary zero-output readings as evidence of a
            // lower gain. They still drive the cursor, release and live count.
            bool pressing = Phase == Stage.Press;
            bool reversed = pressing ? previousKg - kg > 0.08 : kg - previousKg > 0.08;
            double location = (kg - _lowKg) / (GoalKg - _lowKg);
            if (!reversed && !InDeadzone && fraction < _max - 0.001 && location >= 0.03 && location <= 0.97 && kg > 0)
            {
                int band = Math.Min(Sections - 1, (int)(Sections * (location - 0.03) / 0.94));
                (Phase == Stage.Press ? Press : Release).Record(kg / _threshold, fraction, band);
            }
            if (Phase == Stage.Press)
            {
                // Require two readings near a peak. A single high spike
                // must not turn an otherwise clean press into a release.
                _peak = Math.Max(_peak, Math.Min(previousKg, kg));
                _reverseCount = _peak - kg > Math.Max(0.6, (GoalKg - RestKg) * 0.10) ? _reverseCount + 1 : 0;
                // Allow a little overshoot or an early turn. A short attempt
                // can be completed in another pass without losing either side.
                // A short plateau at 14.6 kg is enough for a 15 kg target.
                // Scale the tolerance down for short sweeps above the deadzone.
                double tolerance = Math.Min(0.5, (GoalKg - _lowKg) * 0.08);
                if (kg >= GoalKg - 0.15 || _peak >= GoalKg - tolerance ||
                    fraction >= _max - 0.015 || _reverseCount >= 2)
                    Begin(Stage.Release, time);
            }
            else
            {
                _peak = Math.Max(_peak, kg);
                if (kg <= RestKg + RestToleranceKg && fraction <= Math.Max(_min, _restOutput) + 0.025)
                {
                    if (_steadyFrom < 0) _steadyFrom = time;
                    if (time - _steadyFrom >= 0.3) { Finish(); return; }
                }
                else _steadyFrom = -1;
            }
            UpdateGuide(time);
            CheckProgress(time);
        }

        private void Begin(Stage phase, double time)
        {
            Phase = phase;
            _steadyFrom = -1;
            _reverseCount = 0;
            _peak = phase == Stage.Press ? RestKg : CurrentKg;
            _lastMotion = _guideTime = _lastProgress = _phaseStart = time;
            _lastPosition = Position;
            _bestProgress = 0;
            _pace = phase == Stage.Press ? 0 : 1 - Position;
            IdleWarning = 0;
            Moving = TooFast = false;
            Guide = phase == Stage.Press ? _pace : Position;
        }

        private void CheckProgress(double time)
        {
            bool press = Phase == Stage.Press;
            // After overshooting the goal the cursor is clamped, but the
            // sensor still sees the user easing off above the top of the scale.
            double progress = press ? Position : (_peak - CurrentKg) / (GoalKg - RestKg);
            // Count new ground, not sample count or jitter around a held force.
            if (progress >= _bestProgress + 0.02)
            {
                _bestProgress = progress;
                _lastProgress = time;
            }
            double limit = press && !Moving ? StartTimeout : IdleTimeout;
            double remaining = Math.Min(limit - (time - _lastProgress), StageLimit - (time - _phaseStart));
            IdleWarning = remaining <= 3 ? (int)Math.Ceiling(remaining) : 0;
            if (remaining > 0 || ReturningToRest) return;
            DownstrokeProblem = press;
            Problem = Issue.Stalled;
            Phase = Stage.More;
        }

        private void UpdateGuide(double time)
        {
            bool up = Phase == Stage.Press;
            if (!Moving)
            {
                Moving = up ? CurrentKg > RestKg + 0.25 : CurrentKg < _peak - 0.2;
                _guideTime = _lastMotion = _movingSince = time;
                _lastPosition = Position;
                return;
            }
            double distance = up ? Position : 1 - Position;
            // Accelerate gently from rest. A fast foot must not pull the
            // pacer forward. Discard elapsed travel when waiting for the foot.
            const double ramp = 1.5;
            double Travel(double t) => (t < ramp ? t * t / (2 * ramp) : t - ramp / 2) / (Seconds - ramp / 2);
            double next = _pace + Travel(time - _movingSince) - Travel(_guideTime - _movingSince);
            _pace = Math.Max(_pace, Math.Min(1, Math.Min(distance + 0.13, next)));
            _guideTime = time;
            Guide = up ? _pace : 1 - _pace;
            if (time - _lastMotion >= 0.45)
            {
                TooFast = Math.Abs(Position - _lastPosition) > 0.32 * (time - _lastMotion);
                _lastPosition = Position;
                _lastMotion = time;
            }
        }

        private void Finish()
        {
            Guide = 0;
            Moving = TooFast = false;
            if (!Press.Enough || !Release.Enough)
            {
                DownstrokeProblem = !Press.Enough;
                Problem = (DownstrokeProblem ? Press : Release).Count < Required ? Issue.Samples : Issue.Coverage;
                Phase = Stage.More;
                return;
            }
            DownstrokeProblem = true;
            if (!Fit(Press, out double up, out double upError)) return;
            DownstrokeProblem = false;
            if (!Fit(Release, out double down, out double downError)) return;
            PressFactor = up;
            ReleaseFactor = down;
            ResidualPct = 100 * Math.Max(upError, downError);
            if (Math.Abs(up - down) > 0.035) { Fail(Issue.Mismatch, Math.Abs(up - down)); return; }
            if (ResidualPct > 1.25)
            {
                DownstrokeProblem = upError > downError;
                Fail(Issue.Scatter, ResidualPct);
                return;
            }
            double k = (up + down) / 2;
            if (!(k >= 0.5 && k <= 1.01)) { Fail(Issue.Scale, k); return; }
            Factor = k >= 0.995 ? 10000 : (int)Math.Round(k * 10000);
            Phase = Stage.Result;
        }

        private bool Fit(Pass pass, out double factor, out double error)
        {
            factor = error = 0;
            var samples = pass.Values;
            // Balance the force bands before estimating the initial slope.
            // A long pause at a single pressure must not dominate the fit.
            var ratios = samples.GroupBy(p => p.Band)
                .Select(g => Median(g.Select(p => p.Y / p.X))).ToArray();
            double median = Median(ratios);
            var good = samples.Where(p => Math.Abs(p.Y - median * p.X) <= 0.025).ToArray();
            if (good.Length < Required || good.Length < 0.85 * samples.Count)
            {
                Fail(Issue.Scatter, 100 * Math.Sqrt(samples.Average(p => Math.Pow(p.Y - median * p.X, 2))));
                return false;
            }
            var bins = good.GroupBy(p => p.Band)
                .Select(g => (X: g.Average(p => p.X), Y: g.Average(p => p.Y))).ToArray();
            if (bins.Length < RequiredSections) { Fail(Issue.Coverage, bins.Length); return false; }
            double k = bins.Sum(p => p.X * p.Y) / bins.Sum(p => p.X * p.X);
            double meanX = bins.Average(p => p.X), meanY = bins.Average(p => p.Y);
            double slope = bins.Sum(p => (p.X - meanX) * (p.Y - meanY)) /
                bins.Sum(p => (p.X - meanX) * (p.X - meanX));
            double bias = meanY - slope * meanX;
            if (!(Math.Abs(bias) <= 0.04)) { Fail(Issue.Offset, 100 * bias); return false; }
            factor = k;
            error = Math.Sqrt(good.Average(p => Math.Pow(p.Y - k * p.X, 2)));
            return true;
        }

        private static double Median(IEnumerable<double> values)
        {
            var sorted = values.OrderBy(x => x).ToArray();
            return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
        }
    }
}
