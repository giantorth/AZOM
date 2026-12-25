using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Azom.Devices.MBooster;

namespace Azom
{
    /// <summary>
    /// Automatic bite point: a clutch pedal's Pedal Feel curve drawn from
    /// <see cref="MBoosterAutoBiteCurve"/>'s template, peaking at the calibrated
    /// bite point (On) or at one set on the graph (Manual).
    ///
    /// The calibration is stored in the clutch source's units; the curve's X is
    /// the pedal's travel, before the unit's Sim Input Mapping. The bite point
    /// goes first into the pedal's output (its HID reading, what the game
    /// sees): the mBooster pedal source already is that reading; every other
    /// source goes through a per-game <see cref="MBoosterBitePointPedalMap"/>
    /// learned while source and pedal both hold steady. Then into travel, where
    /// the pedal's Sim Input Mapping first reaches that output. Until the map
    /// covers the bite point, or when the mapping never reaches it, the stored
    /// curve stays.
    ///
    /// The data thread keeps the unit on the right curve as the game, vehicle,
    /// calibration or mapping changes, writing only while the clutch is released.
    ///
    /// Manual goes the other way for the clutch effects: its bite point in
    /// travel, through the mapping into output, then for a source other than
    /// the pedal back through the map into the source's units
    /// (<see cref="ClutchBiteManualPct"/>), where they trigger instead.
    ///
    /// While the clutch is calibrated (<see cref="ClutchCalibrationOn"/>) it gets
    /// the Linear curve instead of either.
    /// </summary>
    public partial class AzomPlugin
    {
        // A map sample needs both positions within this range (%) over the
        // window: 10 %/s, so the telemetry's lag costs well under 1 %.
        private const double MapSteadyRangePct = 2.0;
        private const double MapSteadyWindowSec = 0.2;
        private const int MapHistorySize = 64;
        private static readonly TimeSpan MapSaveInterval = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan AutoBiteCheckInterval = TimeSpan.FromMilliseconds(250);
        // A queued push still not on the unit after this is queued again.
        private static readonly TimeSpan AutoBiteRequeueAfter = TimeSpan.FromSeconds(2);
        // Clutch travel (%) below which the pedal counts as released.
        private const double AutoBiteRestPct = 5.0;

        // Data thread only.
        private readonly long[] _mapHistTicks = new long[MapHistorySize];
        private readonly double[] _mapHistSource = new double[MapHistorySize];
        private readonly double[] _mapHistPedal = new double[MapHistorySize];
        private int _mapHistHead;
        private int _mapHistCount;
        private string? _mapHistKey;
        private bool _mapDirty;
        private DateTime _mapSavedAt;
        private DateTime _autoBiteCheckedAt;
        private DateTime _autoBiteQueuedAt;
        // ClutchCalibrationOn as of the last tick.
        private bool _calibrationWasOn;
        // Calibrating, but the pedal hasn't been sent the Linear curve yet.
        private bool _calibrationFeelPending;
        // Calibration ended, but the pedal hasn't been sent its own curve back yet.
        private bool _calibrationFeelRestore;

        // Calibrated bite point in the clutch pedal's output (0..100), refreshed
        // every data tick, as double bits: a plain double can tear on the x86
        // build. NaN when unknown.
        private long _clutchBiteOutputBits = BitConverter.DoubleToInt64Bits(double.NaN);

        /// <summary>The current calibrated bite point in the clutch pedal's output —
        /// its HID reading, after the unit's Sim Input Mapping (0..100); NaN when unknown.</summary>
        internal double ClutchBiteOutputPct =>
            BitConverter.Int64BitsToDouble(Interlocked.Read(ref _clutchBiteOutputBits));

        // ClutchBiteManualPct, refreshed every data tick, as double bits.
        private long _clutchBiteManualBits = BitConverter.DoubleToInt64Bits(double.NaN);

        /// <summary>The clutch pedal's Manual bite point in the clutch source's
        /// units (0..100), where the clutch effects trigger while it is set; NaN
        /// when not on Manual, or not yet known in the source's units. Any thread.</summary>
        internal double ClutchBiteManualPct =>
            BitConverter.Int64BitsToDouble(Interlocked.Read(ref _clutchBiteManualBits));

        /// <inheritdoc cref="MBoosterCurveMath.ClutchBiteTravelPct"/>
        internal double ClutchBiteTravelPct(IMBoosterPedalConfig cfg, MBoosterDeviceController c, int axis) =>
            MBoosterCurveMath.ClutchBiteTravelPct(cfg, c, axis, ClutchBiteOutputPct);

        /// <inheritdoc cref="MBoosterCurveMath.AutoBiteTravelPct"/>
        internal double AutoBiteTravelPct(IMBoosterPedalConfig cfg, MBoosterDeviceController c, int axis) =>
            MBoosterCurveMath.AutoBiteTravelPct(cfg, c, axis, ClutchBiteOutputPct);

        /// <summary>The calibrated bite point in travel of the clutch pedal the
        /// effects drive; NaN as above.</summary>
        internal double ClutchBiteTravelPct()
        {
            var registry = _mboosterRegistry;
            if (registry == null || !registry.TryGetEffectPedal(MBoosterRole.Clutch, out var c, out int axis) || c == null)
                return double.NaN;
            var cfg = MozaMBoosterRegistry.PeekPedalConfig(c.CurrentSettings, axis, c.SoleConnectedAxis());
            return cfg == null ? double.NaN : ClutchBiteTravelPct(cfg, c, axis);
        }

        /// <inheritdoc cref="MBoosterCurveMath.TryAutoBiteFeelCurve"/>
        internal bool TryAutoBiteFeelCurve(IMBoosterPedalConfig cfg, MBoosterDeviceController c, int axis,
            out float[] y, out float[] x, out float endY, out double bite)
        {
            if (!IsClutchCalibrating(c, axis))
                return MBoosterCurveMath.TryAutoBiteFeelCurve(cfg, c, axis, ClutchBiteOutputPct, out y, out x, out endY, out bite);
            y = x = Array.Empty<float>();
            endY = -1;
            bite = double.NaN;
            return false;
        }

        /// <summary>This pedal is an active clutch being calibrated, so its feel is linear.</summary>
        internal bool IsClutchCalibrating(MBoosterDeviceController c, int axis) =>
            ClutchCalibrationOn && c.AxisRole(axis) == MBoosterRole.Clutch && c.IsAxisMotorized(axis);

        /// <summary>The feel curve a pedal gets: Linear while it is calibrated, the
        /// automatic one when it applies, else the stored one. Deadzone and Max
        /// Force are the stored values in every case.</summary>
        /// <returns>False for the stored curve.</returns>
        internal bool ResolveMBoosterFeelCurve(IMBoosterPedalConfig cfg, MBoosterDeviceController c, int axis,
            out double deadzoneKg, out double maxForceKg, out float[]? y, out float[]? x, out float endY)
        {
            deadzoneKg = cfg.DeadzoneKg >= 0 ? cfg.DeadzoneKg : 0;
            maxForceKg = MBoosterCurveMath.EffectiveMaxForceKg(cfg, c.AxisRole(axis));
            if (IsClutchCalibrating(c, axis))
            {
                y = x = null;
                endY = -1;
                return true;
            }
            if (TryAutoBiteFeelCurve(cfg, c, axis, out var ay, out var ax, out float aEnd, out _))
            {
                y = ay;
                x = ax;
                endY = aEnd;
                return true;
            }
            y = cfg.InputCurveY;
            x = cfg.InputCurveX;
            endY = cfg.InputCurveEndY;
            return false;
        }

        /// <summary>Push a pedal's resolved feel curve (see
        /// <see cref="ResolveMBoosterFeelCurve"/>) to <paramref name="dev"/>.</summary>
        /// <returns>False when <paramref name="guard"/> skipped it.</returns>
        internal bool PushResolvedFeelCurve(IMBoosterPedalConfig cfg, MBoosterDeviceController c, int axis, byte dev,
            bool allX = false, MBoosterFeelPushGuard guard = MBoosterFeelPushGuard.None)
        {
            bool auto = ResolveMBoosterFeelCurve(cfg, c, axis, out double dz, out double mf, out var y, out var x, out float endY);
            if (!FeelPushAllowed(guard, auto, cfg, c, dev)) return false;
            c.PushFeelCurveResync(dz, mf, y, x, endY, dev, allX);
            return true;
        }

        private static bool FeelPushAllowed(MBoosterFeelPushGuard guard, bool auto, IMBoosterPedalConfig cfg,
            MBoosterDeviceController c, byte dev) =>
            guard == MBoosterFeelPushGuard.None || auto || MBoosterCurveMath.IsFeelCurveSet(cfg)
            || (guard == MBoosterFeelPushGuard.IfSetOrSent && c.AnyFeelCurvePushed(dev));

        // Data thread, from UpdateClutchBitePoint: learn the map, refresh the bite
        // point in pedal output and Manual's in the source, keep the unit's curve current.
        private void UpdateAutoBiteFeel(string? gameKey, bool driving, double source01)
        {
            var registry = _mboosterRegistry;
            if (registry == null || !registry.TryGetEffectPedal(MBoosterRole.Clutch, out var found, out int axis))
            {
                SetClutchBiteOutput(double.NaN);
                SetClutchBiteManual(double.NaN);
                _mapHistCount = 0;
                _calibrationWasOn = _calibrationFeelPending = false;
                return;
            }
            var c = found!;
            double pedalPct = c.AxisPedalPosition(axis) * 100.0;

            if (BitePointSource != MBoosterBitePointSource.MBoosterPedal && gameKey != null && driving && !double.IsNaN(source01))
                LearnBitePedalMap(gameKey, source01 * 100.0, pedalPct);
            else
                _mapHistCount = 0;

            SetClutchBiteOutput(BiteInPedalOutput(gameKey));
            SetClutchBiteManual(ManualBiteInSource(c, axis, gameKey));
            KeepAutoBiteFeelPushed(c, axis, pedalPct);
        }

        private void SetClutchBiteOutput(double pct) =>
            Interlocked.Exchange(ref _clutchBiteOutputBits, BitConverter.DoubleToInt64Bits(pct));

        private void SetClutchBiteManual(double pct) =>
            Interlocked.Exchange(ref _clutchBiteManualBits, BitConverter.DoubleToInt64Bits(pct));

        // Manual's bite point in the clutch source's units: its travel through
        // the Sim Input Mapping is the pedal's output, what the mBooster pedal
        // source reads; any other source takes it back through the game's map.
        // NaN when not on Manual, or until the map covers it.
        private double ManualBiteInSource(MBoosterDeviceController c, int axis, string? gameKey)
        {
            var cfg = MozaMBoosterRegistry.PeekPedalConfig(c.CurrentSettings, axis, c.SoleConnectedAxis());
            if (cfg?.AutoBiteFeel?.IsManual != true || !c.IsAxisMotorized(axis)) return double.NaN;
            double travel = AutoBiteTravelPct(cfg, c, axis);
            if (double.IsNaN(travel)
                || !MBoosterCurveMath.ResolveOutputMapping(cfg, c, axis, out int min, out int max, out float[] curve))
                return double.NaN;
            double output = MBoosterCurveMath.OutputMappingOutputAt(min, max, curve, travel);
            if (double.IsNaN(output) || BitePointSource == MBoosterBitePointSource.MBoosterPedal) return output;
            var maps = _settings?.MBoosterBitePointPedalMaps;
            if (gameKey == null || maps == null || !maps.TryGetValue(gameKey, out var map) || map == null) return double.NaN;
            return map.TryUnmap(output, out double source) ? source : double.NaN;
        }

        private void LearnBitePedalMap(string gameKey, double sourcePct, double pedalPct)
        {
            if (!string.Equals(gameKey, _mapHistKey, StringComparison.OrdinalIgnoreCase))
            {
                _mapHistKey = gameKey;
                _mapHistCount = 0;
            }
            long now = Stopwatch.GetTimestamp();
            _mapHistTicks[_mapHistHead] = now;
            _mapHistSource[_mapHistHead] = sourcePct;
            _mapHistPedal[_mapHistHead] = pedalPct;
            _mapHistHead = (_mapHistHead + 1) % MapHistorySize;
            if (_mapHistCount < MapHistorySize) _mapHistCount++;
            if (!MapSamplesSteady(now) || _settings == null) return;

            var maps = _settings.MBoosterBitePointPedalMaps;
            if (maps == null || !maps.TryGetValue(gameKey, out var map) || map == null)
            {
                map = new MBoosterBitePointPedalMap();
                lock (_bitePointLock)
                {
                    var copy = maps == null
                        ? new Dictionary<string, MBoosterBitePointPedalMap>(StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, MBoosterBitePointPedalMap>(maps, StringComparer.OrdinalIgnoreCase);
                    copy[gameKey] = map;
                    _settings.MBoosterBitePointPedalMaps = copy;
                }
            }
            if (map.Learn(sourcePct, pedalPct)) _mapDirty = true;
            var utcNow = DateTime.UtcNow;
            if (_mapDirty && utcNow - _mapSavedAt >= MapSaveInterval)
            {
                _mapDirty = false;
                _mapSavedAt = utcNow;
                PersistSettings();
            }
        }

        // Both positions held within MapSteadyRangePct over the whole window.
        private bool MapSamplesSteady(long now)
        {
            long window = (long)(MapSteadyWindowSec * Stopwatch.Frequency);
            double sMin = double.MaxValue, sMax = double.MinValue, pMin = double.MaxValue, pMax = double.MinValue;
            for (int i = 1; i <= _mapHistCount; i++)
            {
                int idx = (_mapHistHead - i + MapHistorySize) % MapHistorySize;
                if (now - _mapHistTicks[idx] > window)
                    return sMax - sMin <= MapSteadyRangePct && pMax - pMin <= MapSteadyRangePct;
                sMin = Math.Min(sMin, _mapHistSource[idx]);
                sMax = Math.Max(sMax, _mapHistSource[idx]);
                pMin = Math.Min(pMin, _mapHistPedal[idx]);
                pMax = Math.Max(pMax, _mapHistPedal[idx]);
            }
            // History doesn't reach back a whole window yet.
            return false;
        }

        // Unrounded: a flat stretch of the mapping turns a fraction of output
        // into whole percents of travel.
        private double BiteInPedalOutput(string? gameKey)
        {
            int bite = _currentClutchBitePointPct;
            if (bite < 0) return double.NaN;
            // The source is the pedal's own HID position.
            if (BitePointSource == MBoosterBitePointSource.MBoosterPedal) return bite;
            var maps = _settings?.MBoosterBitePointPedalMaps;
            if (gameKey == null || maps == null || !maps.TryGetValue(gameKey, out var map) || map == null) return double.NaN;
            return map.TryMap(bite, out double p) ? p : double.NaN;
        }

        // Push the resolved curve when it differs from what the unit was last
        // sent — the automatic one, or the stored one once the bite point is
        // gone — while the clutch is released. Turning the option off is the
        // UI's to push. Calibration's Linear curve goes on and comes off here.
        private void KeepAutoBiteFeelPushed(MBoosterDeviceController c, int axis, double pedalPct)
        {
            var now = DateTime.UtcNow;
            bool calibrating = ClutchCalibrationOn;
            if (calibrating != _calibrationWasOn)
            {
                _calibrationWasOn = calibrating;
                _calibrationFeelPending = calibrating;
                _calibrationFeelRestore = !calibrating;
                _autoBiteCheckedAt = _autoBiteQueuedAt = default;
            }
            if (now - _autoBiteCheckedAt < AutoBiteCheckInterval) return;
            _autoBiteCheckedAt = now;
            if (!IsMBoosterSettingsResolved(c)) return;
            var cfg = MozaMBoosterRegistry.PeekPedalConfig(c.CurrentSettings, axis, c.SoleConnectedAxis())
                      ?? (calibrating || _calibrationFeelRestore ? new MBoosterPedalSettings() : null);
            if (cfg == null || (cfg.AutoBiteFeel?.Enabled != true && !calibrating && !_calibrationFeelRestore)) return;
            if (!c.OwnsSingletonRegisters(axis) || !c.TryCalibDeviceForAxis(axis, out byte dev)) return;
            bool auto = ResolveMBoosterFeelCurve(cfg, c, axis, out double dz, out double mf, out var y, out var x, out float endY);
            if (!FeelPushAllowed(MBoosterFeelPushGuard.IfSetOrSent, auto, cfg, c, dev)) return;
            if (c.IsFeelCurvePushed(dev, dz, mf, y, x, endY))
            {
                _calibrationFeelPending = _calibrationFeelRestore = false;
                return;
            }
            if (pedalPct >= AutoBiteRestPct || now - _autoBiteQueuedAt < AutoBiteRequeueAfter) return;

            _autoBiteQueuedAt = now;
            MozaLog.Info(calibrating ? "[AZOM/mBooster] Clutch feel curve: linear for calibration"
                : !auto ? "[AZOM/mBooster] Clutch feel curve: stored curve"
                : cfg.AutoBiteFeel?.IsManual == true
                    ? $"[AZOM/mBooster] Clutch feel curve: Manual bite point at {AutoBiteTravelPct(cfg, c, axis):F0}% travel"
                    : $"[AZOM/mBooster] Clutch feel curve: bite point at {ClutchBiteOutputPct:F1}% output, {ClutchBiteTravelPct(cfg, c, axis):F1}% travel");
            // Resolved again when it runs, after the coalescing delay; skipped if
            // the clutch has been pressed since.
            c.QueueCalibWrite($"{dev:x2}:feel-curve", () =>
            {
                if (c.AxisPedalPosition(axis) * 100.0 >= AutoBiteRestPct) return;
                var cfgNow = MozaMBoosterRegistry.PeekPedalConfig(c.CurrentSettings, axis, c.SoleConnectedAxis())
                             ?? new MBoosterPedalSettings();
                PushResolvedFeelCurve(cfgNow, c, axis, dev, guard: MBoosterFeelPushGuard.IfSetOrSent);
            });
        }
    }
}
