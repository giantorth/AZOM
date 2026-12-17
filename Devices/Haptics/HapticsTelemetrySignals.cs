using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using GameReaderCommon;
using GameReaderCommon.Feedback;

namespace Azom.Devices.Haptics
{
    /// <summary>Telemetry a <see cref="WheelSlipDetector"/> reading comes from.</summary>
    internal enum WheelSlipSource
    {
        None,
        /// <summary>The reader's own per-wheel lock (WheelsLockDirectMode, SimHub 9.13+).</summary>
        DirectLock,
        /// <summary>The reader's own per-wheel slip (WheelsSlipDirectMode).</summary>
        DirectSlip,
        /// <summary>Wheel RPS over a fixed circumference vs body speed (DetectLockFromWheelsRPSAndDummyRadius).</summary>
        DummyRadius,
        /// <summary>Per-wheel speed vs ground speed.</summary>
        WheelSpeed,
        /// <summary>Wheel RPS vs the RPS-to-speed ratio learned while cruising.</summary>
        WheelRps,
        /// <summary>Frame-to-frame change of speed/RPM: driven wheels, clutch engaged.</summary>
        RpmVsSpeed,
    }

    /// <summary>
    /// Wheel lockup / wheelspin for the mBooster effects and the exported
    /// <c>AzomPlugin.WheelLockup</c> / <c>AzomPlugin.WheelSlip</c>. Each takes the best source the
    /// game reader declares, after SimHub's ShakeIt Wheels lock / slip at default
    /// sensitivity. ShakeIt's brake pedal × speed path (WheelSlipUseSimpleBraking) is
    /// never used: it fires on every hard stop, so those readers fall through to
    /// their wheel RPS or RPM vs speed.
    /// <see cref="Update"/> is data-thread only; the getters are safe from any thread.
    /// </summary>
    internal sealed class WheelSlipDetector
    {
        // Pedal gates in SimHub's 0..100: ShakeIt's Wheels lock brake filter and
        // its Wheels slip throttle filter default.
        private const double LockMinBrakePct = 20;
        private const double SpinMinThrottlePct = 10;
        // ShakeIt's CheckSpeed: nothing below 1 km/h.
        private const double MinGroundKmh = 1;
        // Spin is a launch / corner-exit cue; flat out at speed is not spin.
        private const double SpinMaxGroundKmh = 144;
        // Absolute overspeed (2 m/s) before spin counts; keeps normal launch slip out.
        private const double SpinMinOverspeedKmh = 7.2;
        // Overspeed fraction where spin starts / is full.
        private const double SpinStart = 0.3;
        private const double SpinFull = 0.6;

        // Per-wheel speed: lock from 40 % slower to a stopped wheel.
        private const double WheelSpeedLockStart = 0.4;
        private const double WheelSpeedLockFull = 1.0;
        // DetectLockFromWheelsSpeed readers: wheel speed × 1.2 vs ground, faded in over 0–30 km/h.
        private const double WheelSpeedDetectScale = 1.2;
        private const double WheelSpeedDetectRampKmh = 30;

        // Learned RPS: lock from 50 % to 80 % below the cruising ratio, faded in over 0–20 km/h.
        private const double RpsLockStartPct = 50;
        private const double RpsLockFullPct = 80;
        private const double RpsLockRampKmh = 20;
        // Learned off the brake above 50 km/h; usable after ~1 s, then a ~50 s window at 60 Hz.
        private const double RpsLearnMaxBrakePct = 5;
        private const double RpsLearnMinGroundKmh = 50;
        private const int RpsMinSamples = 60;
        private const int RpsWindow = 3000;

        // Dummy radius (ShakeIt's SimpleLock01).
        private const double DummyCircumferenceM = 2.05;
        private const double DummyMinSpeedMs = 1.0;
        private const double DummyZeroLockRatio = 0.6;
        private const double DummyFullLockRatio = 0.05;
        private const double DummySmoothing = 0.25;
        private const double DummyRampMs = 5.56;

        // RPM vs speed.
        private const double RpmSpeedGain = 4000;
        private const int GearChangeMuteMs = 500;
        private const double RpmLockBrakeFromPct = 55, RpmLockBrakeToPct = 90;
        private const double RpmSpinMinThrottlePct = 40;
        private const double RpmSpinThrottleFromPct = 70, RpmSpinThrottleToPct = 100;
        // Clutch pressed decouples RPM from the wheels.
        private const double RpmMaxClutchPct = 5;

        // Hysteresis on the 0..1 amount behind the on/off outputs.
        private const double OnLevel = 0.10;
        private const double OffLevel = 0.05;

        // Cleared on a MissingMemberException: WheelsLockDirectMode / WheelLock are SimHub 9.13+.
        private static bool s_directLockAvailable = true;

        private readonly double[] _dummyLock = new double[4];
        // Game and car the RPS ratio was learned on.
        private string? _rpsGame, _rpsCarId, _rpsCarModel;
        // Front / rear axle: |RPS| per km/h of ground speed while rolling.
        private readonly double[] _rpsRatio = new double[2];
        private readonly int[] _rpsSamples = new int[2];
        private long _gearMuteUntilTicks;
        private bool _locking, _spinning;
        private double _lock01, _spin01;
        private volatile WheelSlipSource _lockSource, _spinSource;

        /// <summary>Lock amount 0..1, 0 while not locking.</summary>
        public double Lock01 => Volatile.Read(ref _lock01);

        /// <summary>Spin amount 0..1, 0 while not spinning.</summary>
        public double Spin01 => Volatile.Read(ref _spin01);

        public WheelSlipSource LockSource => _lockSource;
        public WheelSlipSource SpinSource => _spinSource;

        /// <summary>Diagnostics line: sources, live amounts and, when used, the RPS ratio's learning.</summary>
        public string Describe()
        {
            var lockSource = _lockSource;
            var spinSource = _spinSource;
            string s = $"lock={lockSource} ({Lock01:0.00})  spin={spinSource} ({Spin01:0.00})";
            if (lockSource != WheelSlipSource.WheelRps && spinSource != WheelSlipSource.WheelRps) return s;
            int f = Volatile.Read(ref _rpsSamples[0]), r = Volatile.Read(ref _rpsSamples[1]);
            string Cal(int n) => n >= RpsMinSamples ? "ready" : n + "/" + RpsMinSamples;
            return s + $"  rps ratio F={Cal(f)} R={Cal(r)}";
        }

        /// <param name="active">Game running, not paused or in a menu.</param>
        /// <param name="caps">The game manager's feedback capabilities; null = no game.</param>
        public void Update(bool active, GameData data, FeedbackCapabilities? caps)
        {
            var nd = data.NewData;
            var fb = nd?.FeedbackData;
            if (caps == null || nd == null || fb == null)
            {
                _lockSource = _spinSource = WheelSlipSource.None;
                Clear();
                return;
            }
            var lockSource = PickLockSource(caps);
            var spinSource = PickSpinSource(caps);
            _lockSource = lockSource;
            _spinSource = spinSource;

            long now = Stopwatch.GetTimestamp();
            var od = data.OldData;
            if (od != null && !string.Equals(od.Gear, nd.Gear, StringComparison.Ordinal))
                _gearMuteUntilTicks = now + GearChangeMuteMs * Stopwatch.Frequency / 1000;
            if (!active)
            {
                Clear();
                return;
            }

            double groundKmh = GroundKmh(nd, fb);
            if (lockSource == WheelSlipSource.WheelRps || spinSource == WheelSlipSource.WheelRps)
                LearnRps(data, nd, fb, groundKmh);
            // Smoothed per wheel, so it runs every active frame whatever the gates.
            double dummy = lockSource == WheelSlipSource.DummyRadius ? DummyRadiusLock(fb) : 0;

            double lockRaw = 0, spinRaw = 0;
            if (fb.IsFlying <= 0)
            {
                bool braking = nd.Brake > LockMinBrakePct || !caps.Brake;
                if (braking && groundKmh > MinGroundKmh)
                {
                    lockRaw = lockSource switch
                    {
                        WheelSlipSource.DirectLock => DirectLock(fb),
                        WheelSlipSource.DummyRadius => dummy,
                        WheelSlipSource.WheelSpeed => WheelSpeedLock(fb, groundKmh, caps.DetectLockFromWheelsSpeed),
                        WheelSlipSource.WheelRps => RpsLock(fb, groundKmh),
                        WheelSlipSource.RpmVsSpeed => RpmSpeedDelta(data, nd, now)
                            * Ramp(RpmLockBrakeFromPct, RpmLockBrakeToPct, nd.Brake),
                        _ => 0,
                    };
                }
                bool throttle = nd.Throttle > SpinMinThrottlePct || !caps.Throttle;
                if (throttle && groundKmh < SpinMaxGroundKmh)
                {
                    spinRaw = spinSource switch
                    {
                        WheelSlipSource.DirectSlip => groundKmh > MinGroundKmh ? DirectSlip(fb) : 0,
                        WheelSlipSource.WheelSpeed => WheelSpeedSpin(fb, groundKmh),
                        WheelSlipSource.WheelRps => RpsSpin(fb, groundKmh),
                        // ShakeIt reads the brake first: no spin while braking.
                        WheelSlipSource.RpmVsSpeed => nd.Brake <= LockMinBrakePct && nd.Throttle > RpmSpinMinThrottlePct
                            ? RpmSpeedDelta(data, nd, now) * Ramp(RpmSpinThrottleFromPct, RpmSpinThrottleToPct, nd.Throttle)
                            : 0,
                        _ => 0,
                    };
                }
            }
            Publish(ref _locking, ref _lock01, lockRaw);
            Publish(ref _spinning, ref _spin01, spinRaw);
        }

        private static WheelSlipSource PickLockSource(FeedbackCapabilities caps)
        {
            if (DirectLockDeclared(caps)) return WheelSlipSource.DirectLock;
            if (caps.DetectLockFromWheelsRPSAndDummyRadius) return WheelSlipSource.DummyRadius;
            // Ahead of ShakeIt's order, which takes learned RPS first: wheel speed needs no learning.
            if (caps.WheelsSpeed || caps.DetectLockFromWheelsSpeed) return WheelSlipSource.WheelSpeed;
            if (caps.WheelsRPS) return WheelSlipSource.WheelRps;
            if (caps.GameFamily != GameFamily.Flight && caps.Speed && caps.RPM) return WheelSlipSource.RpmVsSpeed;
            return WheelSlipSource.None;
        }

        private static WheelSlipSource PickSpinSource(FeedbackCapabilities caps)
        {
            if (caps.WheelsSlipDirectMode) return WheelSlipSource.DirectSlip;
            if (caps.WheelsSpeed) return WheelSlipSource.WheelSpeed;
            if (caps.WheelsRPS) return WheelSlipSource.WheelRps;
            if (caps.GameFamily != GameFamily.Flight && caps.Speed && caps.RPM) return WheelSlipSource.RpmVsSpeed;
            return WheelSlipSource.None;
        }

        private static bool DirectLockDeclared(FeedbackCapabilities caps)
        {
            if (!s_directLockAvailable) return false;
            try { return ReadDirectLockCap(caps); }
            catch (MissingMemberException) { s_directLockAvailable = false; return false; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ReadDirectLockCap(FeedbackCapabilities caps) => caps.WheelsLockDirectMode;

        private static double DirectLock(FeedbackData fb)
        {
            try { return MaxAbs01(ReadWheelLock(fb)); }
            catch (MissingMemberException) { s_directLockAvailable = false; return 0; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static double[]? ReadWheelLock(FeedbackData fb) => fb.WheelLock;

        private static double DirectSlip(FeedbackData fb) => MaxAbs01(fb.WheelSlip);

        private static double MaxAbs01(double[]? values)
        {
            if (values == null) return 0;
            double max = 0;
            for (int i = 0; i < values.Length && i < 4; i++)
                max = Math.Max(max, Clamp01(Math.Abs(values[i])));
            return max;
        }

        private double DummyRadiusLock(FeedbackData fb)
        {
            double v = fb.LocalVelocity?.SpeedMPS() ?? 0;
            var rps = fb.WheelRPS;
            double max = 0;
            for (int i = 0; i < 4; i++)
            {
                if (v < DummyMinSpeedMs || rps == null || i >= rps.Length)
                {
                    _dummyLock[i] = 0;
                    continue;
                }
                double ratio = Math.Abs(rps[i]) * DummyCircumferenceM / v;
                double target = Clamp01((DummyZeroLockRatio - ratio) / (DummyZeroLockRatio - DummyFullLockRatio));
                double smoothed = Clamp01(_dummyLock[i] * (1 - DummySmoothing) + target * DummySmoothing);
                if (smoothed < 0.01) smoothed = 0;
                _dummyLock[i] = smoothed;
                max = Math.Max(max, smoothed * Clamp01(v / DummyRampMs));
            }
            return max;
        }

        private static double WheelSpeedLock(FeedbackData fb, double groundKmh, bool detectScaled)
        {
            var ws = fb.WheelSpeed;
            if (ws == null) return 0;
            double max = 0;
            for (int i = 0; i < ws.Length && i < 4; i++)
            {
                double w = Math.Abs(ws[i]);
                double lockAmount = detectScaled
                    ? (1 - w * WheelSpeedDetectScale / groundKmh) * Clamp01(groundKmh / WheelSpeedDetectRampKmh)
                    : Ramp(WheelSpeedLockStart, WheelSpeedLockFull, 1 - w / groundKmh);
                max = Math.Max(max, Clamp01(lockAmount));
            }
            return max;
        }

        private static double WheelSpeedSpin(FeedbackData fb, double groundKmh)
        {
            var ws = fb.WheelSpeed;
            if (ws == null) return 0;
            double max = 0;
            for (int i = 0; i < ws.Length && i < 4; i++)
                max = Math.Max(max, SpinFromWheel(Math.Abs(ws[i]), groundKmh));
            return max;
        }

        private double RpsLock(FeedbackData fb, double groundKmh)
        {
            var rps = fb.WheelRPS;
            if (rps == null) return 0;
            double max = 0;
            for (int i = 0; i < rps.Length && i < 4; i++)
            {
                if (!RpsWheelKmh(rps, i, out double w)) continue;
                double slowerPct = (1 - w / groundKmh) * 100;
                max = Math.Max(max, Ramp(RpsLockStartPct, RpsLockFullPct, slowerPct) * Clamp01(groundKmh / RpsLockRampKmh));
            }
            return max;
        }

        private double RpsSpin(FeedbackData fb, double groundKmh)
        {
            var rps = fb.WheelRPS;
            if (rps == null) return 0;
            double max = 0;
            for (int i = 0; i < rps.Length && i < 4; i++)
                if (RpsWheelKmh(rps, i, out double w))
                    max = Math.Max(max, SpinFromWheel(w, groundKmh));
            return max;
        }

        /// <summary>Wheel <paramref name="i"/>'s speed from its RPS and its axle's learned ratio.</summary>
        private bool RpsWheelKmh(double[] rps, int i, out double kmh)
        {
            int axle = i < 2 ? 0 : 1;
            double ratio = _rpsRatio[axle];
            kmh = 0;
            if (_rpsSamples[axle] < RpsMinSamples || !(ratio > 0)) return false;
            kmh = Math.Abs(rps[i]) / ratio;
            return !double.IsNaN(kmh) && !double.IsInfinity(kmh);
        }

        private static double SpinFromWheel(double wheelKmh, double groundKmh)
        {
            double over = wheelKmh - groundKmh;
            if (!(over > SpinMinOverspeedKmh)) return 0;
            return groundKmh > 0 ? Ramp(SpinStart, SpinFull, over / groundKmh) : 1;
        }

        /// <summary>Learn each axle's |RPS| per km/h while rolling, per game and car.</summary>
        private void LearnRps(GameData data, StatusDataBase nd, FeedbackData fb, double groundKmh)
        {
            if (!string.Equals(data.GameName, _rpsGame, StringComparison.Ordinal)
                || !string.Equals(nd.CarId, _rpsCarId, StringComparison.Ordinal)
                || !string.Equals(nd.CarModel, _rpsCarModel, StringComparison.Ordinal))
            {
                _rpsGame = data.GameName;
                _rpsCarId = nd.CarId;
                _rpsCarModel = nd.CarModel;
                Array.Clear(_rpsRatio, 0, 2);
                for (int a = 0; a < 2; a++) Volatile.Write(ref _rpsSamples[a], 0);
            }
            var rps = fb.WheelRPS;
            if (rps == null || rps.Length < 4 || nd.Brake >= RpsLearnMaxBrakePct
                || groundKmh <= RpsLearnMinGroundKmh || fb.IsFlying > 0)
                return;
            for (int a = 0; a < 2; a++)
            {
                double ratio = (Math.Abs(rps[2 * a]) + Math.Abs(rps[2 * a + 1])) / 2 / groundKmh;
                if (!(ratio > 0) || double.IsInfinity(ratio)) continue;
                int n = Math.Min(_rpsSamples[a] + 1, RpsWindow);
                _rpsRatio[a] += (ratio - _rpsRatio[a]) / n;
                Volatile.Write(ref _rpsSamples[a], n);
            }
        }

        /// <summary>
        /// ShakeIt's RPM vs speed: the change of ground speed / RPM since the last
        /// frame. Steady in gear; it jumps when the driven wheels lock or spin.
        /// </summary>
        private double RpmSpeedDelta(GameData data, StatusDataBase nd, long now)
        {
            var od = data.OldData;
            if (od == null || nd.SpeedKmh <= 1 || nd.Rpms <= 0 || od.SpeedKmh <= 1 || od.Rpms <= 0) return 0;
            if (now < _gearMuteUntilTicks || nd.Gear == "N" || nd.Clutch >= RpmMaxClutchPct) return 0;
            return Math.Abs(GroundKmh(od, od.FeedbackData) / od.Rpms - GroundKmh(nd, nd.FeedbackData) / nd.Rpms) * RpmSpeedGain;
        }

        /// <summary>FeedbackData.GroundSpeed where reported; SpeedKmh can be wheel-derived.</summary>
        private static double GroundKmh(StatusDataBase sd, FeedbackData? fb)
        {
            double? ground = fb?.GroundSpeed;
            return Math.Abs(ground.HasValue && ground.Value > 0 ? ground.Value : sd.SpeedKmh);
        }

        private static void Publish(ref bool on, ref double amount, double raw)
        {
            raw = Clamp01(raw);
            on = on ? raw >= OffLevel : raw >= OnLevel;
            Volatile.Write(ref amount, on ? raw : 0);
        }

        private void Clear()
        {
            _locking = _spinning = false;
            Array.Clear(_dummyLock, 0, _dummyLock.Length);
            Volatile.Write(ref _lock01, 0);
            Volatile.Write(ref _spin01, 0);
        }

        private static double Ramp(double from, double to, double x) => Clamp01((x - from) / (to - from));

        private static double Clamp01(double v) => double.IsNaN(v) ? 0 : v < 0 ? 0 : v > 1 ? 1 : v;
    }

    /// <summary>
    /// S12 Road Texture wants a changing suspension position (0..100). SimHub has
    /// no generic suspension-travel channel, so vertical acceleration stands in:
    /// high-passed (drops gravity and any steady offset, whatever the game's unit)
    /// and centred on 50. Data thread only.
    /// </summary>
    internal sealed class RoadPositionSignal
    {
        private const double LowPassTauSec = 0.3;
        // Position units per unit of high-passed heave; ±5 m/s² spans the full range.
        private const double Scale = 10.0;

        private double _baseline;
        private bool _warm;
        private long _lastTicks;

        /// <summary>0..100, 50 at rest.</summary>
        public double Position { get; private set; } = 50;

        public void Update(bool active, double heave)
        {
            long now = Stopwatch.GetTimestamp();
            if (!active || double.IsNaN(heave))
            {
                _warm = false;
                Position = 50;
                return;
            }
            if (!_warm)
            {
                _baseline = heave;
                _lastTicks = now;
                _warm = true;
            }
            double dt = (now - _lastTicks) / (double)Stopwatch.Frequency;
            _lastTicks = now;
            if (dt < 0 || dt > 1) dt = 0;
            _baseline += (heave - _baseline) * (dt / (LowPassTauSec + dt));
            double pos = 50 + (heave - _baseline) * Scale;
            Position = pos < 0 ? 0 : (pos > 100 ? 100 : pos);
        }
    }
}
