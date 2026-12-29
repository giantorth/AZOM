using System;
using Azom.Devices.MBooster;
using Phase = Azom.Devices.MBooster.LoadCellCalibration.Stage;
using Issue = Azom.Devices.MBooster.LoadCellCalibration.Issue;
using Travel = Azom.Devices.MBooster.MBoosterTravelReadout;

// dotnet run --project tests/mbooster-calibration
// Simulated serial and HID data only. No plugin host or hardware required.
static class Program
{
    static void Check(bool success, string label)
    {
        if (!success) throw new Exception(label);
        Console.WriteLine("PASS " + label);
    }

    static LoadCellCalibration Sweep(double threshold, double factor, double min = 0, double rest = 0,
        double? returnFactor = null, int steps = 80, double lag = 0, double offset = 0,
        bool noisy = false, double max = 1, bool nonlinear = false)
    {
        var test = new LoadCellCalibration(threshold, min, max);
        double time = 0, last = rest;
        var rng = new Random(23);
        void Sample(double kg, double k, int index = 0)
        {
            double y = Math.Clamp((kg + (last - kg) * lag) * k / threshold + offset, min, max);
            // Quantise brake output to tenths of a percent and recover the pre-mapping fraction.
            double hid = Math.Round(1000 * (y - min) / (max - min)) / 1000;
            if (nonlinear) hid *= hid;
            y = min + hid * (max - min);
            if (noisy) kg += index == 43 ? 2 : 0.06 * (rng.NextDouble() - 0.5);
            last = kg;
            test.Add(time, kg, y);
            int count = test.Samples;
            test.Add(time, 100, 1);
            if (count != test.Samples) throw new Exception("Duplicate sample counted");
            time += 0.10;
        }
        for (int i = 0; i < 40; i++) Sample(rest, factor);
        double top = Math.Min(14.5, threshold * (min + 0.85 * (max - min))) / factor;
        for (int i = 1; i <= steps; i++) Sample(rest + (top - rest) * i / steps, factor, i);
        for (int i = steps - 1; i >= 0; i--) Sample(rest + (top - rest) * i / steps, returnFactor ?? factor, i);
        for (int i = 0; i < 8; i++) Sample(rest, factor);
        return test;
    }

    static void Main()
    {
        Check(Travel.NeedsMappedTravel(0, 0, 65.3) && Travel.NeedsMappedTravel(0, double.NaN, 65.3),
            "Throttle falls back to inverse mapping for missing or zero angle with live output");
        Check(!Travel.NeedsMappedTravel(0, 63.2, 65.3) && !Travel.NeedsMappedTravel(0, 0, 0) &&
              !Travel.NeedsMappedTravel(1, 0, 65.3) && !Travel.NeedsMappedTravel(100, double.NaN, 65.3),
            "Preserve valid throttle angles and never substitute HID for mixed or load-cell travel");
        var linear = new float[] { 20, 40, 60, 80, 100 };
        Check(Travel.IsLowerBound(95, 100, 95, linear) && !Travel.IsLowerBound(94, 99, 95, linear) &&
              !Travel.IsLowerBound(100, 100, 100, linear) && !Travel.IsLowerBound(double.NaN, 100, 95, linear),
              "End deadzone only gives a lower bound when throttle output is saturated");
        Check(!Travel.NeedsMappedTravel(0, Travel.AnglePct(63569, false, 0), 100) &&
              !Travel.NeedsMappedTravel(0, Travel.AnglePct(65535, false, 0), 100),
              "A valid angle beyond the mapping end takes precedence over clipped HID");
        Check(Travel.AnglePct(0, false, 0) == 0 && Travel.AnglePct(65535, false, 0) == 100 &&
            Travel.AnglePct(65535, true, 0) == 0 && Travel.AnglePct(0, true, 0) == 100, "Angle endpoints and direction");
        Check(double.IsNaN(Travel.AnglePct(-1, false, 0)) && double.IsNaN(Travel.AnglePct(65536, true, 0)),
            "Invalid angle samples stay unavailable");
        Check(double.IsNaN(Travel.AnglePct(43817, false, 100)) &&
              double.IsNaN(Travel.AnglePct(33119, false, 50)) &&
              double.IsNaN(Travel.AnglePct(65535, false, -1)) &&
              Math.Abs(Travel.AnglePct(23128, false, 0) - 35.29) < 0.01,
              "Only angle-only theta is a direct position measurement");
        var inverse = new MozaControls.CurveInverse(12);
        inverse.Add(0, 10, 20, 30, 6, 6, 6, 18);
        Check(Math.Abs(inverse.UniqueX - 30 * Math.Cbrt(0.5)) < 1e-6,
              "Inverse uses the nonlinear shape and actual X coordinates");
        inverse.Add(30, 50, 80, 100, 18, 19, 28, 33);
        Check(double.IsFinite(inverse.UniqueX), "Unrelated segments preserve a unique result");
        inverse.Add(100, 110, 120, 130, 33, 25, 16, 8);
        Check(double.IsNaN(inverse.UniqueX), "Reject a second crossing on a falling segment");
        inverse = new MozaControls.CurveInverse(10);
        inverse.Add(0, 10, 20, 30, 0, 3, 5, 10);
        inverse.Add(30, 40, 50, 60, 10, 15, 20, 25);
        Check(inverse.UniqueX == 30, "Count a shared node once");
        inverse.Add(60, 65, 80, 90, 10, 10, 10, 10);
        Check(double.IsNaN(inverse.UniqueX), "Plateau is ambiguous");
        inverse = new MozaControls.CurveInverse(7);
        inverse.Add(0, 10, 20, 30, 0, 10, 10, 0);
        Check(double.IsNaN(inverse.UniqueX), "Catch two crossings within a single cubic");
        inverse = new MozaControls.CurveInverse(7.5);
        inverse.Add(0, 10, 20, 30, 0, 10, 10, 0);
        Check(Math.Abs(inverse.UniqueX - 15) < 1e-6, "A tangent at a unique peak is a single hit");
        inverse = new MozaControls.CurveInverse(11);
        inverse.Add(0, 10, 20, 30, 0, 10, 10, 0);
        Check(double.IsNaN(inverse.UniqueX), "Do not extrapolate beyond the curve");
        Check(Travel.ForcePct(5, 6, 26) == 0 && Travel.ForcePct(10, 6, 26) == 20 &&
            Travel.ForcePct(28, 6, 26) == 100, "Pressure uses Deadzone and Max Threshold");
        Check(Travel.DistanceMm(0, 26.1) == 0 && Travel.DistanceMm(100, 26.1) == 26.1,
            "Travel starts at zero and ends at the usable span");
        Check(Travel.DistanceMm(50, 16) == 8, "Distance follows position and usable span");
        Check(double.IsNaN(Travel.DistanceMm(double.NaN, 26.1)) && double.IsNaN(Travel.DistanceMm(50, 0)),
            "Missing travel and empty spans have no distance reading");

        void Expect(LoadCellCalibration t, int expected, int tolerance, string label) =>
            Check(t.Phase == Phase.Result && Math.Abs(t.Factor - expected) <= tolerance,
                $"{label} ({t.Phase}, k={t.Factor / 10000.0:F4}, {t.Samples} samples) {t.Problem}");
        Expect(Sweep(15, 0.9153), 9153, 5, "Nominal threshold");
        Expect(Sweep(30 * 0.9153, 0.9153, 0.22, 4.6), 9153, 5, "Already compensated with 22% deadzone and preload");
        Expect(Sweep(30, 0.9153, 0.22, 4.6, noisy: true), 9153, 30, "Deadzone, noise and outliers");
        Expect(Sweep(15, 0.9153, lag: 0.35), 9153, 15, "35 ms delay");
        Expect(Sweep(10, 0.85), 8500, 5, "Different hardware response");
        Expect(Sweep(50, 0.95, max: 0.8), 9500, 5, "Short sweep, limited range");
        Expect(Sweep(15, 1.0), 10000, 0, "No correction");
        Expect(Sweep(15, 0.998), 10000, 0, "No correction within tolerance");
        var fast = Sweep(15, 0.9153, steps: 9);
        Check(fast.Phase == Phase.More && fast.Problem == Issue.Samples, "Fast pass can be supplemented");
        var mismatch = Sweep(15, 0.9153, returnFactor: 0.99);
        Check(mismatch.Phase == Phase.Failed && mismatch.Problem == Issue.Mismatch, "Hysteresis");
        Check(Sweep(15, 0.9153, nonlinear: true).Phase == Phase.Failed, "Unmodelled nonlinear response");
        Check(Sweep(15, 0.9153, offset: 0.08).Phase == Phase.Failed, "Unmodelled offset");
        Check(Sweep(15, 1.08).Phase == Phase.Failed, "Unsupported scale");
        var excessive = Sweep(15, 0.42, steps: 60);
        Check(excessive.Phase == Phase.Failed && excessive.Problem == Issue.Scale, "Excessive correction");
        Check(Sweep(100, 0.9153, 0.2).Phase == Phase.Failed, "Insufficient safe range");
        Check(new LoadCellCalibration(0, 0, 1).Phase == Phase.Failed, "Unset threshold");
        var broken = new LoadCellCalibration(15, 0, 1);
        broken.Add(0, 0, 0);
        broken.Add(1, 1, 0.06);
        Check(broken.Phase == Phase.Failed, "Stale force samples");
        var invalid = new LoadCellCalibration(15, 0, 1);
        invalid.Add(0, double.NaN, 0);
        Check(invalid.Phase == Phase.Failed, "Invalid pressure");
        var reversal = new LoadCellCalibration(15, 0, 1);
        for (int i = 0; i < 40; i++) reversal.Add(i * 0.1, 0, 0);
        reversal.Add(4, 6, 0.4);
        reversal.Add(4.05, 6, 0.4);
        reversal.Add(4.1, 2, 0.12);
        reversal.Add(4.2, 1, 0.06);
        Check(reversal.Phase == Phase.Release, "Early reversal starts release");
        Check(reversal.Guide <= reversal.Position + 0.01, "Guide follows the early turn");
        for (int i = 43; i < 50; i++) reversal.Add(i * 0.1, 0, 0);
        Check(reversal.Phase == Phase.More, "Early return preserves partial pass");

        double t = 0;
        var held = new LoadCellCalibration(15, 0, 1);
        void Hold(double kg, int count = 1, double interval = 0.1)
        {
            for (int j = 0; j < count; j++) held.Add(t += interval, kg, 0.9153 * kg / 15);
        }
        Hold(0, 40);
        Hold(6, 250, 0.015);
        Check(held.Guide <= held.Position + 0.131, "Pacer waits during a pause");
        double before = held.Guide;
        Hold(5.4);
        Check(held.Guide >= before, "A minor dip never moves the press guide backwards");
        Hold(12);
        Hold(6, 25);
        Hold(0, 8);
        Check(held.Phase == Phase.More && held.Problem == Issue.Coverage && held.Samples > 250 &&
              held.Press.Bands == 1, "250 readings at one pressure explain missing coverage");
        int first = held.Samples;
        t += 10;
        held.Continue();
        Hold(0, 40);
        for (int i = 1; i <= 82; i++) Hold(i * 0.15);
        for (int i = 81; i >= 0; i--) Hold(i * 0.15);
        Hold(0, 8);
        Check(held.Samples > first && held.Press.Enough && held.Release.Enough, "Both passes kept");
        Expect(held, 9153, 1, "Retry after pause");

        var dz = new LoadCellCalibration(27.459, 0.22, 1, 0.9153);
        void Pedal(double kg) => dz.Add(t += 0.1, kg, Math.Max(0.22, kg / 30));
        for (int i = 0; i < 40; i++) Pedal(4.6);
        Check(dz.GoalKg == 15 && !dz.Moving, "Wait for movement, cap goal at 15 kg");
        Pedal(5.4);
        Check(dz.InDeadzone && dz.Position > 0 && dz.Samples == 0, "Motion is visible before BRAKE rises");
        for (int i = 55; i <= 153; i++) Pedal(i / 10.0);
        for (int i = 152; i >= 62; i--) Pedal(i / 10.0);
        int raw = dz.Readings, usable = dz.Samples;
        double previous = dz.Position;
        foreach (double kg in new[] { 5.95, 5.75, 5.5, 5.5, 5.5 }) Pedal(kg);
        Check(dz.Phase == Phase.Release && dz.InDeadzone && dz.Readings == raw + 5 &&
              dz.Samples == usable && dz.Position < previous, "BRAKE zero still tracks force down to rest");
        for (int i = 0; i < 8; i++) Pedal(4.6);
        Expect(dz, 9153, 1, "Deadzone return does not bias the factor");

        var high = new LoadCellCalibration(15, 0, 1);
        for (int i = 0; i < 15; i++) high.Add(i * 0.1, 4.6, 0.28);
        Check(high.Phase == Phase.Rest && high.RestOutputHigh, "Explain high BRAKE at rest");
        for (int i = 15; i < 56; i++) high.Add(i * 0.1, 0, 0);
        Check(high.Phase == Phase.Press && !high.RestOutputHigh, "Wait for foot off then start");

        var run = new LoadCellCalibration(27.459, 0.22, 1);
        void Feed(double kg, int samples = 1)
        {
            for (int i = 0; i < samples; i++) run.Add(t += 0.1, kg, Math.Max(0.22, kg / 30));
        }
        Feed(0, 8);
        Check(run.Phase == Phase.Countdown && run.CountdownLeft == 3, "Countdown begins after a stable baseline");
        Feed(0, 10);
        Check(run.CountdownLeft == 2, "Two seconds left");
        Feed(0, 10);
        Check(run.CountdownLeft == 1, "One second left");
        Feed(9, 4);
        Check(run.CountdownLeft == 0 && run.Phase == Phase.Countdown && run.Samples == 0 &&
              run.Guide == 0, "Early press pauses countdown without changing the baseline");
        Feed(0, 26);
        Check(run.Phase == Phase.Countdown && run.RestKg == 0, "Restart the full countdown after an early press");
        Feed(0, 18);
        Check(run.Phase == Phase.Press && run.Guide == 0 && run.Samples == 0, "Pacer stays at start until the driver moves");
        Feed(10, 6);
        Check(run.Guide > 0 && run.Guide < 0.02, "Sudden pressure cannot pull the pacer forward");
        Feed(14.6);
        Check(run.Phase == Phase.Press, "One near-target spike does not trigger release");
        Feed(14.6);
        Check(run.Phase == Phase.Release, "14.6 of 15 kg prompts release without needing to hit 14.85");
        Feed(0, 8);
        Check(run.Phase == Phase.More && run.Problem == Issue.Samples, "Fast tap offers another pass");

        run = new LoadCellCalibration(27.459, 0.22, 1);
        Feed(0, 40);
        for (int i = 1; i <= 146; i++) Feed(i / 10.0);
        Check(run.Press.Enough && run.Phase == Phase.Release, "Full sweep turns near goal with enough samples");
        for (int i = 145; i >= 0; i--) Feed(i / 10.0);
        Feed(0, 6);
        Expect(run, 9153, 1, "Near-target release preserves accuracy");

        run = new LoadCellCalibration(27.459, 0.22, 1);
        Feed(0, 40);
        Feed(9, 26);
        Check(run.IdleWarning > 0 && run.Phase == Phase.Press, "Warn before pausing a stalled press");
        Feed(10);
        Check(run.IdleWarning == 0, "Further movement clears the pause warning");
        for(int i = 0; i < 56; i++) Feed(i % 2 == 0 ? 9.95 : 10.05);
        Check(run.Phase == Phase.More && run.Problem == Issue.Stalled && run.DownstrokeProblem,
            "Sensor noise and fresh readings do not reset the idle timeout");
        int kept = run.Samples;
        t += 50;
        run.Continue();
        Feed(5, 10);
        Check(run.Phase == Phase.Rest, "Continued pass cannot redefine a held pedal as rest");
        Feed(0, 40);
        Check(run.Samples == kept && run.Phase == Phase.Press, "Continue keeps samples and resets timers");
        for (int i = 1; i <= 75; i++) Feed(i / 5.0);
        Feed(6, 55);
        Check(run.Phase == Phase.More && run.Problem == Issue.Stalled && !run.DownstrokeProblem,
            "Release times out even with BRAKE at zero above resting force");
        run.Continue();
        Feed(0, 40);
        for (int i = 1; i <= 75; i++) Feed(i / 5.0);
        for (int i = 74; i >= 0; i--) Feed(i / 5.0);
        Feed(0, 8);
        Expect(run, 9153, 1, "Successful calibration after both timeouts");
        run = new LoadCellCalibration(27.459, 0.22, 1);
        Feed(0, 145);
        Check(run.Phase == Phase.More && run.Problem == Issue.Stalled && run.Samples == 0,
            "Idle start times out without producing a result");
        run = new LoadCellCalibration(27.459, 0.22, 1);
        Feed(14, 110);
        Check(run.Phase == Phase.Failed && run.Problem == Issue.RestTimeout, "Unstable baseline times out");
    }
}
