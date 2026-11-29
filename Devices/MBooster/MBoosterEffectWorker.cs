using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using MozaPlugin.Protocol;
using MozaPlugin.Devices.Haptics;

namespace MozaPlugin.Devices.MBooster
{
    /// <summary>
    /// 50 Hz motor-frame producer + 500 ms keepalive for one mBooster device.
    /// Owns per-effect synthesis state (phase, elapsed, last amplitude) and
    /// the telemetry → freq/intensity mapping per protocol note § 4.
    ///
    /// One worker per pedal axis on a <see cref="MBoosterDeviceController"/>,
    /// each with its OWN <c>StreamKind.MBoosterEffect</c>/
    /// <c>MBoosterEffectAxis1</c>/<c>MBoosterEffectAxis2</c> lane on the
    /// device's connection. A lane coalesces frames if the writer lags — at
    /// 50 Hz with one frame per tick this is harmless (older tick gets
    /// dropped, newer tick lands) and, being per axis, identical for every
    /// pedal in a chain.
    /// </summary>
    internal sealed class MBoosterEffectWorker : IDisposable
    {
        // Motor loop @ 50 Hz (20 ms period — protocol note § 4).
        private const int TickPeriodMs = 20;
        internal const double TickPeriodSec = 0.020;
        // Keepalive @ ~2 Hz — 25 ticks × 20 ms = 500 ms (protocol note § 3 / § 4).
        private const int KeepaliveTickInterval = 25;

        // Per-effect maximum scale at user IntensityPct = 100, per protocol note § 4
        // ("Suggested defaults: 0.01 / 0.10 / 0.15 / 0.10"). The note treats those
        // numbers as the suggested *applied* scale, so user 100 % maps to those
        // ceilings; user 0 % is silent. Matches PitHouse's perceived loudness at
        // equivalent slider positions.
        //
        // Engine briefly ran uncapped (0-100 % mapped ~1:1 to the device's
        // full 0..1 amplitude range, matching AB9's parametric engine-vibration
        // slider) but that made the slider only usable in its bottom few
        // percent — full amplitude at continuous-effect duty cycle is far
        // stronger than the other effects' brief pulses. Capped again at the
        // same 10 % ceiling as its wire-slot reusers (Custom Effects, Traction
        // Control, Wheel Spin, Gear Shift) — see UpdateEngineRequest.
        private const double AbsScaleMax       = 0.10;
        private const double LockupScaleMax    = 0.15;
        private const double ThresholdScaleMax = 0.10;
        private const double ThresholdMinSpeedMs = 1.0;
        private const double EngineScaleMax   = 0.10;
        // Custom effects share Engine's verified wire shape (see
        // ProcessCustomEffect) so they share a scale cap too — a
        // continuous-mode custom effect (no Threshold gate) can run
        // indefinitely just like Engine does, and would otherwise dominate.
        private const double CustomEffectScaleMax = 0.10;
        // Traction Control shares Engine's wire shape too (see
        // ProcessTractionControlEffect) — same cap as ABS since it's the
        // same oscillating-pulse implementation, just a different trigger.
        private const double TractionControlScaleMax = 0.10;
        // Wheel Spin shares Engine's wire shape too (see
        // ProcessWheelSpinEffect) — same cap as ABS/Traction Control.
        private const double WheelSpinScaleMax = 0.10;
        // Gear Shift shares Engine's wire shape too (see
        // ProcessGearShiftEffect) — same cap as the other Engine-slot
        // reusers.
        private const double GearShiftScaleMax = 0.10;
        // Bite Point (Clutch-only) shares Engine's wire shape too (see
        // ProcessBitePointEffect) — same cap as the other Engine-slot
        // reusers.
        private const double BitePointScaleMax = 0.10;
        // Fixed one-shot pulse duration for Gear Shift — the only mBooster
        // effect that's a genuine self-terminating pulse rather than a
        // level-triggered continuous effect. See UpdateGearShiftRequest.
        private const double GearShiftPulseDurationSec = 0.15;
        // ShakeIt gain 1.0 maps to the same ceiling as Engine/Custom at 100 %.
        private const double ShakeItScaleMax = 0.10;
        private const double ShakeItMinAmp = 1e-4;

        // The firmware plays a vibration amplitude in proportion to the unit's
        // travel span (End − Start), so with Rescale Effects on every amplitude
        // is scaled by this ÷ that span: the ceilings above hold at the pedal's
        // full travel.
        private const double EffectReferenceTravelMm =
            MBoosterUiConstants.TravelMaxMm - MBoosterUiConstants.TravelMinMm;
        // This tick's EffectReferenceTravelMm ÷ span, 1 with Rescale Effects off; see TravelGain.
        private double _travelGain = 1.0;
        private readonly Func<bool> _rescaleEffects;

        private readonly MBoosterDeviceController _device;
        private readonly Func<MBoosterDeviceSettings?> _settingsLookup;
        private readonly Func<bool> _isShuttingDown;
        // Evaluates a custom effect's Formula, or Brake Fade's source formula
        // (bare SimHub property, NCalc or js:), to a double each tick. Defaults
        // to "always 0" if the caller didn't wire one up.
        private readonly Func<string, double> _customEffectFormulaEvaluator;

        private Thread? _thread;
        private volatile bool _stop;

        // Latest telemetry snapshot — published from MozaPlugin.DataUpdate via the
        // registry. Read via Volatile.Read; struct itself is small (≤ ~64 B).
        // We can't make `MBoosterTelemetrySnapshot` volatile so use a holder.
        private MBoosterTelemetrySnapshot _latest = MBoosterTelemetrySnapshot.Empty;
        private readonly object _telemetryLock = new object();

        // Per-effect synthesis state.
        private EffectState _abs;
        private EffectState _tc;
        private EffectState _wheelSpin;
        private EffectState _gearShift;
        private EffectState _lockup;
        private EffectState _threshold;
        private EffectState _engine;
        private EffectState _roadTexture;
        private EffectState _gforce;
        private EffectState _bitePoint;
        // ShakeIt's tone for this pedal's role, on Engine's wire slot.
        private EffectState _shakeIt;
        private readonly MBoosterShakeItSink? _shakeItSink;
        // Source seen by the last tick; an edge silences what the old source left playing.
        private bool _shakeItRouted;
        private bool _thresholdLatched; // hysteresis flag for the Threshold effect (doc § 4)
        // Bite Point (Clutch-only) trigger around the bite point; see UpdateBitePointRequest.
        private MBoosterBitePointTrigger _bitePointTrigger;
        // Debounce countdown for the Gear Shift effect, decremented each
        // tick by TickPeriodSec — separate from EffectState.ElapsedSec
        // (which resets every time the pulse (re)activates) since the
        // debounce window must survive across the pulse's own on/off
        // cycle. See UpdateGearShiftRequest.
        private double _gearShiftDebounceRemainingSec;
        // Last GearShiftSeq this worker acted on — compared against the
        // snapshot's monotonic counter (MBoosterTelemetrySnapshot.GearShiftSeq)
        // so a shift can't be missed even though this worker samples telemetry
        // on its own ~20ms timer (a one-tick bool edge would drop whenever
        // SimHub's DataUpdate runs faster). -1 = not yet synced; the first
        // tick adopts the current value without firing so a shift that
        // happened before the effect was enabled / the worker started doesn't
        // produce a spurious pulse.
        private int _lastConsumedGearShiftSeq = -1;

        // Custom (NCalc) effects — one EffectState per user-created effect,
        // keyed by MBoosterCustomEffect.Id (stable across list edits/reorders,
        // unlike an index). Pruned each tick against the live settings list —
        // see UpdateAndProcessCustomEffects.
        private readonly Dictionary<string, EffectState> _customEffectStates =
            new Dictionary<string, EffectState>(StringComparer.Ordinal);

        // Brake Fade — NOT part of the vibration-motor effect pipeline
        // above; ramps TWO real hardware-calibration overrides in lockstep,
        // see UpdateBrakeFadeTravelEnd/UpdateBrakeFadeThreshold. -1 = we
        // haven't overridden that value (device presumably still holds the
        // user's configured base).
        private float _brakeFadeAppliedTravelEndMm = -1;
        private float _brakeFadeAppliedThresholdKg = -1;
        // The configured value each applied override replaced — restored when
        // the profile no longer sets one. Meaningful while that one is applied.
        private float _brakeFadeFromTravelEndMm = -1;
        private float _brakeFadeFromThresholdKg = -1;
        // Last Brake Fade write of either register (0 = none yet), and the
        // Test/Enabled state last tick — see UpdateBrakeFade.
        private long _brakeFadeLastWriteTicks;
        private bool _brakeFadeLastTest;
        private bool _brakeFadeLastEnabled;
        // Unit the Brake Fade overrides were written to; meaningful while one is applied.
        private byte _brakeFadeDevice;
        // Last tick's Brake Fade state for the UI; inactive unless this
        // worker's pedal ran it.
        private MBoosterBrakeFadeStatus _brakeFadeStatus;
        private readonly object _brakeFadeStatusLock = new object();

        /// <summary>Brake Fade as this worker last ran it (inactive unless its pedal holds the Brake role).</summary>
        public MBoosterBrakeFadeStatus BrakeFadeStatus
        {
            get { lock (_brakeFadeStatusLock) return _brakeFadeStatus; }
        }
        // Unit the Active effect states' frames went to.
        private byte _effectsDevice;
        // Set while a calibration routine owns the pedal — see SetSuspended.
        private volatile bool _suspended;

        // Held by the tick's output pass, SetSuspended and Stop's restore, so the
        // effect states, Brake Fade tracking and TargetDevice memo have one
        // writer at a time and no tick frame can follow a suspend's disables.
        private readonly object _outputLock = new object();

        // Built-in sustained Test toggles, one MBoosterTestEffect bit each.
        // A test runs indefinitely while on, live-tracking Frequency/
        // Intensity/Smoothness/Decay from settings every tick so slider drags
        // are felt immediately. Set from the UI thread, read here every tick;
        // one word so StopAllTests clears every test at once.
        private int _testMask;

        // Custom effects' sustained Test toggles — same semantics as the
        // built-ins above (runs indefinitely, live-tracks Frequency/Intensity,
        // bypasses Enabled/Formula/Threshold entirely), but keyed by
        // MBoosterCustomEffect.Id since the count is unbounded. A
        // ConcurrentDictionary (value unused) rather than a plain HashSet +
        // lock — set/cleared from the UI thread, read every tick from the
        // worker thread. Presence = on.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _customEffectTestSustained =
            new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

        // Keepalive tick counter (mod KeepaliveTickInterval).
        private int _keepaliveCounter;

        // This worker drives ONE pedal on the lane: its HID axis index (for the
        // brake-position feed + role resolution), the motor device id its frames
        // are addressed to (0x12 host / 0x1d / 0x1e chain — configured effects
        // go to the device the pedal belongs to), and whether it's the primary
        // worker (only the primary sends the shared keepalive and runs Brake
        // Fade, which rewrites the brake's calibration once per lane).
        private readonly int _pedalAxisIndex;
        private readonly bool _isPrimary;
        private readonly string _tickErrorLogKey;

        /// <summary>
        /// The motor device id THIS worker's frames are addressed to. Resolved
        /// fresh each use by this pedal's ROLE (from the role dropdown /
        /// <see cref="MozaMBoosterRegistry.ResolveAxisRole"/>) through the
        /// calibration-derived chain map (<see cref="MBoosterDeviceController.MotorDeviceForRole"/>),
        /// so a role's effects reach the physical pedal that role belongs to
        /// even when the chain plug order (motor device id) doesn't match the
        /// HID axis order. Falls back to the axis-index mapping when the role
        /// isn't mapped yet (standalone, or chain not yet fingerprinted).
        /// </summary>
        private byte TargetDevice
        {
            get
            {
                // Memoised per tick: the getter is read several times per frame and
                // _settingsLookup takes the plugin-wide settings lock each call.
                int seq = _tickSeq;
                if (seq == _targetDeviceSeq) return _targetDeviceCached;
                var role = PedalRole(_settingsLookup());
                int roleIdx = MBoosterDeviceController.RoleIndexOf(role);
                byte dev = _device.MotorDeviceForRole(roleIdx, _pedalAxisIndex);
                _targetDeviceCached = dev;
                _targetDeviceSeq = seq;
                return dev;
            }
        }

        private int _tickSeq;
        private int _targetDeviceSeq = -1;
        private byte _targetDeviceCached;

        /// <summary>
        /// Whether THIS worker's pedal axis can actually play an effect (see
        /// <see cref="MBoosterDeviceController.IsAxisEffectCapable"/>). Guards the
        /// per-pedal effect portion of <see cref="Tick"/>: without it, once
        /// TargetDevice above stopped trusting axis index blindly, every phantom
        /// or motorless axis's worker would ALSO resolve to the one real device
        /// and race the genuine pedal's worker for it.
        /// </summary>
        private bool IsPedalAxisConnected() => _device.IsAxisEffectCapable(_pedalAxisIndex);

        /// <summary>This pedal's full config — the master's flat fields for
        /// axis 0, else the per-pedal entry (both implement
        /// <see cref="IMBoosterPedalConfig"/>, a superset of
        /// <see cref="IMBoosterEffects"/> that also covers Travel End/Max
        /// Threshold/calibration — needed by Brake Fade, which ramps THIS
        /// pedal's own hardware calibration, not necessarily the master's).
        /// Null when no per-pedal entry exists.</summary>
        private IMBoosterPedalConfig? PedalEffects(MBoosterDeviceSettings? lane)
        {
            if (_pedalAxisIndex == 0) return lane;
            // Snapshot the dictionary reference: the UI publishes new pedal
            // entries via copy-on-write (atomic reference swap in
            // CurrentMBoosterEffectTarget), so a snapshot is an immutable view —
            // safe to read from this worker thread without a lock.
            var pedals = lane?.Pedals;
            if (pedals != null && pedals.TryGetValue(_pedalAxisIndex, out var p)) return p;
            // A standalone unit's sole pedal on a non-zero axis: its config
            // may live in the lane's flat fields (configured on the axis-0
            // row before connectivity was known) — see
            // MBoosterDeviceController.SoleConnectedAxis.
            if (_device.SoleConnectedAxis() == _pedalAxisIndex) return lane;
            return null;
        }

        /// <summary>
        /// This pedal's role — which motor its frames are addressed to
        /// (<see cref="TargetDevice"/>), which telemetry channel drives it,
        /// and whether the Brake-only (Brake Fade) and Clutch-only (Bite
        /// Point) effects run at all. Same resolver as the UI rows, the
        /// calibration writes and the position merge
        /// (<see cref="MBoosterDeviceController.AxisRole(int, MBoosterDeviceSettings?)"/>).
        /// </summary>
        private MBoosterRole PedalRole(MBoosterDeviceSettings? lane) =>
            _device.AxisRole(_pedalAxisIndex, lane);

        /// <summary>This pedal's own shaped HID position (0..1).</summary>
        private double PedalHid() => _device.AxisPedalPosition(_pedalAxisIndex);

        /// <summary>
        /// Emit a motor frame (already addressed to this pedal's device id) for
        /// this pedal, on THIS axis's own coalescing stream lane — so every
        /// axis gets identical delivery and the latest-wins priority ladder
        /// works per pedal.
        ///
        /// Chained axes used to fall back to the one-shot FIFO instead, to
        /// avoid clobbering the single shared StreamKind lane. But that FIFO
        /// delivers EVERY frame where the stream lane coalesces, so a chained
        /// brake got the full ~50 Hz noise stream while the throttle on the
        /// stream lane dropped frames whenever the write loop lagged — the
        /// brake's Road Texture felt far stronger for identical settings. It
        /// also queued ~50 motor frames/sec PER chained axis onto the paced
        /// FIFO, starving everything else sharing it. Each axis now has its
        /// own lane (StreamKind.MBoosterEffect / MBoosterEffectAxis1/2).
        /// </summary>
        private void SendMotor(byte[] frame)
        {
            _device.SendMotorStream(frame, _pedalAxisIndex);
        }

        private struct EffectState
        {
            public bool Active;
            public double PhaseRad;     // wraps at 2π
            public double ElapsedSec;
            public double IntensityRequest;  // 0..1
            public double FreqHz;            // user/telemetry-mapped frequency
            public double SmoothnessRequest01; // 0..1, ABS (user-set); Traction Control/Wheel Spin fix this at 1
            public double RoadTextureRoughness01; // 0..1, Road-Texture-only: live suspension-derived intensity scale
            public double ThresholdDecayRequest01; // 0..1, Threshold-only: sustain-decay depth
            public double GForceSigned01; // -1..1, G-Force-only: live longitudinal-G fraction (+ accel, - brake)
            // Amplitude-ripple oscillator, separate from the tone (Bite Point's
            // Pulse rate); 0 Hz for every other effect, so it never moves.
            public double PulsePhaseRad;
            public double PulseRateHz;
        }

        public MBoosterEffectWorker(
            MBoosterDeviceController device,
            Func<MBoosterDeviceSettings?> settingsLookup,
            Func<bool> isShuttingDown,
            Func<string, double>? customEffectFormulaEvaluator = null,
            int pedalAxisIndex = 0,
            bool isPrimary = true,
            MBoosterShakeItSink? shakeItSink = null,
            Func<bool>? rescaleEffects = null)
        {
            _device = device;
            _settingsLookup = settingsLookup;
            _isShuttingDown = isShuttingDown;
            _customEffectFormulaEvaluator = customEffectFormulaEvaluator ?? (_ => 0.0);
            _pedalAxisIndex = pedalAxisIndex;
            _isPrimary = isPrimary;
            _shakeItSink = shakeItSink;
            _rescaleEffects = rescaleEffects ?? (() => false);
            _tickErrorLogKey = "mbooster-tick:" + device.Identity + ":" + pedalAxisIndex;
        }

        public void Start()
        {
            _stop = false;
            if (_thread != null && _thread.IsAlive) return;
            _thread = new Thread(Loop)
            {
                Name = "MozaMBoosterEffect-" + MBoosterDeviceController.ShortIdentity(_device.Identity),
                IsBackground = true,
            };
            _thread.Start();
        }

        /// <summary>Signal the loop to exit without joining — lets a controller stop
        /// all its workers first so the joins in <see cref="Stop"/> overlap instead of
        /// costing up to a second each in series.</summary>
        public void RequestStop() => _stop = true;

        public void Stop()
        {
            _stop = true;
            try { _thread?.Join(1000); } catch { }
            _thread = null;
            // Covers a clean disconnect/shutdown while connected. What an
            // abrupt exit (or a restore that can't go out) leaves stays in the
            // persisted override record and is undone on the next connect —
            // see MBoosterDeviceController.ServiceBrakeFadeLeftovers.
            lock (_outputLock) RestoreBrakeFade();
            PublishBrakeFadeStatus(default);
        }

        private bool BrakeFadeApplied => _brakeFadeAppliedTravelEndMm >= 0 || _brakeFadeAppliedThresholdKg >= 0;

        /// <summary>
        /// Write Brake Fade's overridden calibrations back to their base values
        /// on the unit they were written to — right away, not on the fade's
        /// write schedule: these are lifecycle restores. An override is dropped
        /// once its restore is queued, or when there is no base to restore; one
        /// whose write didn't go out (disconnected) stays applied for a retry.
        /// </summary>
        private void RestoreBrakeFade()
        {
            if (!BrakeFadeApplied) return;
            var pedalConfig = PedalEffects(_settingsLookup());
            bool wrote = false;
            float wasMm = _brakeFadeAppliedTravelEndMm, wasKg = _brakeFadeAppliedThresholdKg;
            if (_brakeFadeAppliedTravelEndMm >= 0)
            {
                float baseMm = RestoreBase(pedalConfig?.TravelEndMm ?? -1, _brakeFadeFromTravelEndMm);
                if (baseMm < 0 || Math.Abs(_brakeFadeAppliedTravelEndMm - baseMm) < 0.01f)
                    _brakeFadeAppliedTravelEndMm = -1;
                else if (_device.SendIntWrite("mbooster-brake-travel-end", MozaMBoosterProtocol.EncodeTravelMm(baseMm), _brakeFadeDevice))
                {
                    _brakeFadeAppliedTravelEndMm = -1;
                    wrote = true;
                }
            }
            if (_brakeFadeAppliedThresholdKg >= 0)
            {
                float baseKg = RestoreBase(pedalConfig?.MaxThresholdKg ?? -1, _brakeFadeFromThresholdKg);
                if (baseKg < 0 || Math.Abs(_brakeFadeAppliedThresholdKg - baseKg) < 0.5f)
                    _brakeFadeAppliedThresholdKg = -1;
                else if (_device.SendIntWrite("mbooster-brake-threshold", MozaMBoosterProtocol.EncodeThresholdKg(baseKg), _brakeFadeDevice))
                {
                    _brakeFadeAppliedThresholdKg = -1;
                    wrote = true;
                }
            }
            if (wrote) _brakeFadeLastWriteTicks = Stopwatch.GetTimestamp();
            if (wasMm != _brakeFadeAppliedTravelEndMm || wasKg != _brakeFadeAppliedThresholdKg) PublishBrakeFadeOverride();
        }

        /// <summary>What a restore writes: the configured value, else the one the override replaced.</summary>
        private static float RestoreBase(float configured, float replaced) => configured >= 0 ? configured : replaced;

        /// <summary>Hand what this pedal holds now to the controller, which persists it.</summary>
        private void PublishBrakeFadeOverride()
        {
            var o = !BrakeFadeApplied ? null : new MBoosterBrakeFadeOverride
            {
                Device = _brakeFadeDevice,
                BaseTravelEndMm = _brakeFadeAppliedTravelEndMm >= 0 ? _brakeFadeFromTravelEndMm : -1,
                TravelEndMm = _brakeFadeAppliedTravelEndMm,
                BaseThresholdKg = _brakeFadeAppliedThresholdKg >= 0 ? _brakeFadeFromThresholdKg : -1,
                ThresholdKg = _brakeFadeAppliedThresholdKg,
            };
            _device.SetBrakeFadeLive(_pedalAxisIndex, o);
        }

        public void Dispose() => Stop();

        public void PostFrame(in MBoosterTelemetrySnapshot snap)
        {
            lock (_telemetryLock) _latest = snap;
        }

        /// <summary>Turn one built-in sustained test toggle on/off. See <see cref="_testMask"/>.</summary>
        public void SetTestSustained(MBoosterTestEffect test, bool on)
        {
            int bit = (int)test, cur, next;
            do
            {
                cur = Volatile.Read(ref _testMask);
                next = on ? cur | bit : cur & ~bit;
            }
            while (Interlocked.CompareExchange(ref _testMask, next, cur) != cur);
        }

        /// <summary>Turn off every sustained test on this worker, built-in and custom.</summary>
        public void StopAllTests()
        {
            Interlocked.Exchange(ref _testMask, 0);
            _customEffectTestSustained.Clear();
        }

        private bool TestOn(MBoosterTestEffect test) => (Volatile.Read(ref _testMask) & (int)test) != 0;

        /// <summary>
        /// Park this worker's effect + Brake Fade output while a hardware
        /// calibration routine owns the pedal, WITHOUT stopping the thread —
        /// the ~500ms keepalive keeps flowing, exactly as real Pit House keeps
        /// sending it right through both calibrations.
        ///
        /// Load-bearing for the travel calibration: the firmware drives the
        /// pedal through its own motor sweep, and Brake Fade rewrites
        /// mbooster-brake-travel-end every Update Rate while fading, or at once on an
        /// Enable/Test toggle (<see cref="UpdateBrakeFade"/>), so an unsuspended worker
        /// would rewrite a travel register mid-sweep. Suspending also silences
        /// any latched waveform, since the motor is about to be commanded by
        /// the firmware itself.
        ///
        /// Brake Fade's overrides are restored to their base values on the way
        /// in (same path <see cref="Stop"/> uses) so the calibration doesn't
        /// measure against a fade-extended Travel End.
        ///
        /// Runs under the tick's output lock, so the disables and the restore
        /// are queued before the caller's next frame (the calibration start)
        /// and no tick frame follows them.
        /// </summary>
        public void SetSuspended(bool on)
        {
            lock (_outputLock)
            {
                if (on == _suspended) return;
                _suspended = on;
                if (!on) return;
                // Resolve TargetDevice now, not from the last tick's memo.
                unchecked { _tickSeq++; }
                try { RestoreBrakeFade(); } catch { }
                if (_device.IsConnected)
                {
                    byte dev = TargetDevice;
                    if (dev != _effectsDevice) SilenceEffects();
                    foreach (var id in MozaMBoosterProtocol.AllEffectIds)
                    {
                        try { _device.SendOneShot(MozaMBoosterProtocol.BuildDisableFrame(id, dev)); }
                        catch { }
                    }
                }
                ResetEffectStates();
            }
        }

        /// <summary>
        /// Disable every active effect on the unit its frames went to
        /// (<see cref="_effectsDevice"/>), one frame per wire id, and reset
        /// the states — the effect gate closed or the pedal's unit changed.
        /// </summary>
        private void SilenceEffects() => SilenceEffects(keepGForce: false);

        /// <param name="keepGForce">Leave G-Force playing: a vibration source change
        /// (plugin tab ↔ ShakeIt) doesn't touch it.</param>
        private void SilenceEffects(bool keepGForce)
        {
            int mask = 0;
            if (_abs.Active) mask |= 1 << (int)MBoosterEffectId.Abs;
            if (_lockup.Active) mask |= 1 << (int)MBoosterEffectId.Lockup;
            if (_threshold.Active) mask |= 1 << (int)MBoosterEffectId.Threshold;
            if (_roadTexture.Active) mask |= 1 << (int)MBoosterEffectId.RoadTexture;
            if (_gforce.Active && !keepGForce) mask |= 1 << (int)MBoosterEffectId.GForce;
            // Engine's wire slot carries every effect without a verified id of its own.
            bool engine = _engine.Active || _tc.Active || _wheelSpin.Active || _gearShift.Active
                          || _bitePoint.Active || _shakeIt.Active;
            if (!engine)
                foreach (var st in _customEffectStates.Values)
                    if (st.Active) { engine = true; break; }
            if (engine) mask |= 1 << (int)MBoosterEffectId.Engine;
            if (mask == 0) return;
            foreach (var id in MozaMBoosterProtocol.AllEffectIds)
                if ((mask & (1 << (int)id)) != 0)
                    _device.SendOneShot(MozaMBoosterProtocol.BuildDisableFrame(id, _effectsDevice));
            ResetEffectStates(keepGForce);
        }

        private void ResetEffectStates(bool keepGForce = false)
        {
            ResetEffectState(ref _abs);
            ResetEffectState(ref _tc);
            ResetEffectState(ref _wheelSpin);
            ResetEffectState(ref _gearShift);
            ResetEffectState(ref _lockup);
            ResetEffectState(ref _threshold);
            ResetEffectState(ref _engine);
            ResetEffectState(ref _roadTexture);
            if (!keepGForce) ResetEffectState(ref _gforce);
            ResetEffectState(ref _bitePoint);
            ResetEffectState(ref _shakeIt);
            _customEffectStates.Clear();
        }

        private static void ResetEffectState(ref EffectState st)
        {
            st.Active = false;
            st.PhaseRad = 0;
            st.PulsePhaseRad = 0;
            st.ElapsedSec = 0;
        }

        /// <summary>
        /// Turn one custom effect's sustained test toggle on/off. See
        /// <see cref="_customEffectTestSustained"/>. Effects with no id are
        /// never testable (nothing to key the toggle on).
        /// </summary>
        public void SetCustomEffectTestSustained(string effectId, bool on)
        {
            if (string.IsNullOrEmpty(effectId)) return;
            if (on) _customEffectTestSustained[effectId] = true;
            else _customEffectTestSustained.TryRemove(effectId, out _);
        }

        private void Loop()
        {
            long stopwatchFreq = Stopwatch.Frequency;
            long periodTicks = stopwatchFreq * TickPeriodMs / 1000;
            long next = Stopwatch.GetTimestamp() + periodTicks;
            while (!_stop)
            {
                try { Tick(); }
                catch (Exception ex)
                {
                    // Repeat-suppressed per worker: a persistent throw would
                    // otherwise log at the 50 Hz tick rate.
                    MozaLog.DebugIfChanged(_tickErrorLogKey,
                        $"[AZOM/mBooster] worker tick ({MBoosterDeviceController.ShortIdentity(_device.Identity)} axis {_pedalAxisIndex}): {ex.GetType().Name}: {ex.Message}");
                }

                long now = Stopwatch.GetTimestamp();
                long delta = next - now;
                if (delta <= 0)
                {
                    next = now + periodTicks;
                    continue;
                }
                int sleepMs = (int)Math.Min(50, Math.Max(1, delta * 1000 / stopwatchFreq));
                Thread.Sleep(sleepMs);
                next += periodTicks;
            }
        }

        private void Tick()
        {
            if (_isShuttingDown()) return;
            if (!_device.IsConnected) return;
            lock (_outputLock) TickOutput();
        }

        private void TickOutput()
        {
            unchecked { _tickSeq++; }
            var lane = _settingsLookup();

            MBoosterTelemetrySnapshot snap;
            lock (_telemetryLock) snap = _latest;

            // Vibration source flipped: stop what the old one left latched.
            bool shakeItRouted = _shakeItSink?.Routed == true;
            if (shakeItRouted != _shakeItRouted)
            {
                _shakeItRouted = shakeItRouted;
                SilenceEffects(keepGForce: true);
            }

            // Only compute/send THIS pedal's vibration effects if its axis is
            // actually wired AND motorized. This controller's HID interface
            // commonly reports 3 axes regardless of how many pedals are
            // physically connected, and a lane's passive pedals have no motor
            // at all (see IsPedalAxisConnected); TargetDevice no longer assumes
            // axis index maps to a real chain device id — without this guard, a
            // phantom or passive axis's worker would ALSO resolve to the one
            // real device and fight the genuine pedal's worker over it. Brake
            // Fade below has its own, similar gate
            // (IsPedalAxisConnected + PedalRole == Brake, not primary-only);
            // the 500ms keepalive stays primary-only/lane-wide unconditionally
            // — including while _suspended, matching Pit House, which keeps
            // sending it right through a calibration routine (see SetSuspended).
            bool gate = IsPedalAxisConnected() && !_suspended;
            if (gate)
            {
                // The pedal's unit moved (role change, role map or locality
                // resolved): stop what is playing on the old one first.
                byte dev = TargetDevice;
                if (dev != _effectsDevice)
                {
                    SilenceEffects();
                    _effectsDevice = dev;
                }

                var effects = PedalEffects(lane);
                var role = PedalRole(lane);
                _travelGain = _rescaleEffects() ? TravelGain(dev, effects) : 1.0;

                if (shakeItRouted)
                {
                    TickShakeItMode(effects, snap, role);
                }
                else
                {
                    // Brake/throttle signal for THIS pedal: the game's value, rising to
                    // this pedal's own HID position when it's the one assigned that role
                    // (so its modulated test pulses feel right with no game running).
                    double brakeSignal = EffectiveBrake(role, snap);
                    // Test-toggle modulator: THIS pedal's own press, whatever role
                    // it holds. Traction Control / Wheel Spin used to test against
                    // the throttle, which a single-active-pedal lane can never
                    // supply — only the motorized axis runs a worker, so on a brake
                    // booster the gate never opened and both tests were dead
                    // (bundle NWS6EY7X). Telemetry-driven activation still keys off
                    // real throttle/slip below; only the tests use this.
                    double ownPressSignal = EffectiveOwnPress(role, snap);

                    // --- Compute per-effect requests from telemetry per doc § 4 -----

                    UpdateEngineRequest(effects, snap, ref _engine);
                    UpdateAbsRequest(effects, brakeSignal, snap, ref _abs);
                    UpdateTractionControlRequest(effects, ownPressSignal, snap, ref _tc);
                    UpdateWheelSpinRequest(effects, ownPressSignal, snap, ref _wheelSpin);
                    UpdateGearShiftRequest(effects, snap, ref _gearShift);
                    UpdateLockupRequest(effects, brakeSignal, snap, ref _lockup);
                    UpdateThresholdRequest(effects, brakeSignal, snap, ref _threshold);
                    UpdateRoadTextureRequest(effects, snap, ref _roadTexture);
                    UpdateGForceRequest(effects, snap, ref _gforce);
                    UpdateBitePointRequest(effects, snap, role, ref _bitePoint);

                    // --- Apply per-effect activation edges + emit motor frame ------
                    //
                    // All of THIS axis's vibration effects share its one latest-wins
                    // motor stream slot (SendMotor — SendStream overwrites the
                    // pending value), so when more than one effect is
                    // active in the same tick only the LAST frame emitted here
                    // reaches the motor. Emission order is therefore a priority
                    // ladder, lowest first: the two continuous "ambient" effects
                    // (Engine, Road Texture) are emitted BEFORE the transient
                    // wheel-slip cues (ABS, Traction Control, Wheel Spin, Lockup,
                    // Threshold) and the Gear Shift pulse, so a lockup/ABS/TC/
                    // wheel-spin/threshold/gear-shift pulse always overrides the
                    // ambient vibration instead of being masked by it.
                    ProcessEffect(MBoosterEffectId.Engine,    ref _engine);
                    // (ProcessRoadTextureEffect / custom below now take this pedal's effects.)
                    // Road Texture has a materially different wire payload (see
                    // MozaMBoosterProtocol.BuildRoadTextureFrame) so it doesn't go
                    // through the shared ProcessEffect/BuildMotorFrame path. Even
                    // though it now only streams frames for the duration of a bump's
                    // decaying pulse (see UpdateRoadTextureRequest) rather than the
                    // whole time the car is moving, it still needs to sit here
                    // (ambient tier, before the braking cues) so a lockup/ABS/
                    // threshold pulse that lands in the same tick as a bump always
                    // wins instead of being masked by it.
                    ProcessRoadTextureEffect(effects, ref _roadTexture);
                    // G-Force — same ambient tier as Engine/Road Texture (before
                    // the wheel-slip cues) so a lockup/ABS/TC/wheel-spin/
                    // threshold/gear-shift pulse always wins if it lands in the
                    // same tick, matching every other continuous effect's
                    // priority. Its own frame shape is unrelated to any of the
                    // others' (see ProcessGForceEffect).
                    ProcessGForceEffect(effects, ref _gforce);
                    // Custom (NCalc) effects — Experimental. Placed in the ambient
                    // tier (after Engine/Road Texture, before the wheel-slip cues) so
                    // a user-authored effect can override built-in ambient vibration
                    // but never masks a real ABS/TC/Wheel Spin/Gear Shift/Lockup/
                    // Threshold safety pulse. They also share Engine's wire slot (effect type 4 — see
                    // ProcessCustomEffect), so a custom effect active in the same
                    // tick as the real Engine effect wins on the wire, same
                    // last-write-wins masking rule as every other pair on this ladder.
                    UpdateAndProcessCustomEffects(effects);
                    ProcessEffect(MBoosterEffectId.Abs,       ref _abs);
                    ProcessEffect(MBoosterEffectId.Lockup,    ref _lockup);
                    ProcessEffect(MBoosterEffectId.Threshold, ref _threshold);
                    // Traction Control, Wheel Spin, Gear Shift, and Bite Point —
                    // same wheel-slip-adjacent cue tier as ABS/Lockup/Threshold,
                    // emitted last so they always win over ambient vibration.
                    // None has a verified wire effect-type of its own (unlike
                    // ABS's confirmed type 1), so — like Custom Effects — all
                    // four reuse Engine's already-verified frame shape (effect
                    // type 4) rather than an invented, unconfirmed protocol ID
                    // (see each one's Process*/UpdateBitePointRequest method
                    // for details). Bite Point is additionally hard-gated to
                    // the Clutch role inside UpdateBitePointRequest itself, so
                    // it stays silent here (IntensityRequest 0) on any other
                    // role regardless of this ordering.
                    ProcessTractionControlEffect(ref _tc);
                    ProcessWheelSpinEffect(ref _wheelSpin);
                    ProcessGearShiftEffect(ref _gearShift);
                    ProcessBitePointEffect(ref _bitePoint);
                }
            }
            else
            {
                // Axis went passive/unconnected (or suspended, which already
                // silenced everything): nothing else would disable what plays.
                SilenceEffects();
            }

            // Brake Fade is NOT a vibration effect — it rewrites the ACTUAL
            // brake pedal's Travel End/Max Threshold hardware calibration, so
            // it runs on whichever worker's axis actually plays the Brake
            // role — not necessarily axis 0/the primary worker (a standalone
            // unit's sole pedal can report on any HID axis; see
            // IsPedalAxisConnected). BrakeFade's own Enabled/Onset config
            // stays device-level (lane.BrakeFade — one shared setting per
            // physical unit, since there's only one real brake-temperature
            // reading, not one per axis), but the Travel End/Max Threshold
            // base values it ramps, and the device id its calibration writes
            // are addressed to (TargetDevice), are THIS axis's own. See
            // UpdateBrakeFade.
            // Overrides an unclean exit left on the lane's units are resolved
            // first (MBoosterDeviceController.ServiceBrakeFadeLeftovers), on
            // the primary's tick; no worker fades until they are.
            if (_isPrimary && !_suspended) _device.ServiceBrakeFadeLeftovers();
            if (gate && PedalRole(lane) == MBoosterRole.Brake && _device.BrakeFadeLeftoversPending())
            {
                PublishBrakeFadeStatus(default);
            }
            else if (gate && PedalRole(lane) == MBoosterRole.Brake)
            {
                // An override lives on the unit it was written to: restore it
                // there before fading another (retried while the write can't go out).
                byte dev = TargetDevice;
                if (BrakeFadeApplied && dev != _brakeFadeDevice) RestoreBrakeFade();
                if (!BrakeFadeApplied) _brakeFadeDevice = dev;
                if (_brakeFadeDevice == dev)
                    UpdateBrakeFade(lane, PedalEffects(lane), snap);
                else
                    PublishBrakeFadeStatus(default);
            }
            else
            {
                // Role moved off Brake or the axis dropped out: nothing would
                // ever restore the override otherwise. Suspension restored it already.
                if (!_suspended) RestoreBrakeFade();
                PublishBrakeFadeStatus(default);
            }

            // --- 500 ms keepalive (separate from motor frames) -------------
            // Primary worker only, and to ALL of this lane's motor device ids
            // (USB: 0x12 host + 0x1d/0x1e chain ports, matching PitHouse — a
            // chained active mBooster's motor drops its connection state if
            // its own device id isn't kept alive; harmless for empty/passive
            // ports. Routed: the tunneled pedal sub-device only — 0x1d/0x1e
            // are other peripherals on a shared base/hub pipe).
            if (_isPrimary)
            {
                _keepaliveCounter++;
                if (_keepaliveCounter >= KeepaliveTickInterval)
                {
                    _keepaliveCounter = 0;
                    foreach (var dev in _device.MotorIds)
                        _device.SendOneShot(MozaMBoosterProtocol.BuildKeepalive(dev));
                }
            }
        }

        // ===== Telemetry → effect parameters (doc § 4) ====================

        // Frequency AB9's engine-vibration slider hits exactly at redline —
        // there's no user-facing equivalent on mBooster any more, so this
        // plays the role AB9's freq slider does in UpdateEngineRequest's
        // rpm/redline scaling below. Matches the top of the device's
        // hardware-safe engine range (MBoosterUiConstants.EngineFreqMaxHz).
        private const double EngineRedlineFreqHz = MBoosterUiConstants.EngineFreqMaxHz;

        private void UpdateEngineRequest(IMBoosterEffects? effects, in MBoosterTelemetrySnapshot snap, ref EffectState st)
        {
            // Engine's frequency follows AB9's parametric model (see
            // Ab9EngineVibrationWorker.Tick): audible = EngineRedlineFreqHz ×
            // (rpm / redline), so pitch climbs with RPM and tops out at
            // EngineRedlineFreqHz right at redline. There's no user-facing
            // frequency slider any more — Intensity is the only thing
            // telemetry (or the test pulse) modulates.

            // Sustained test toggle overrides telemetry-driven engine
            // entirely (ignores Enabled/RPM-idle gates, matching how the
            // other effects' test pulses also bypass them) and, unlike a
            // one-shot pulse, re-reads Intensity live every tick so slider
            // drags are felt immediately while testing. Games aren't
            // guaranteed to be running during a test, so play the redline
            // tone rather than an RPM-scaled one.
            if (TestOn(MBoosterTestEffect.Engine))
            {
                st.IntensityRequest = Clamp01((effects?.Engine?.IntensityPct ?? 0) / 100.0) * EngineScaleMax;
                st.FreqHz = ClampEngineFreq(EngineRedlineFreqHz);
                return;
            }

            if (effects?.Engine == null || !effects.Engine.Enabled)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }

            double rpm = snap.Rpm;
            double idle = Math.Max(snap.IdleRpm, 500);
            if (!snap.GameRunning || rpm <= 0.8 * idle)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }

            // fraction clamped to (0,1] so over-rev can't exceed the redline
            // pitch; a missing MaxRpm falls back to the shared redline
            // convention (see EngineVibrationMath.RedlineFraction — the same
            // model Ab9EngineVibrationWorker.Tick uses).
            double fraction = EngineVibrationMath.RedlineFraction(rpm, snap.MaxRpm);
            st.FreqHz = ClampEngineFreq(EngineRedlineFreqHz * fraction);
            // Engine continuous-effect: user 0..100 % maps to output
            // amplitude 0..EngineScaleMax — see the constants block above
            // for why this is capped rather than 1:1.
            st.IntensityRequest = Clamp01(effects.Engine.IntensityPct / 100.0) * EngineScaleMax;
        }

        private static double ClampEngineFreq(double hz)
        {
            if (hz < MBoosterUiConstants.EngineFreqMinHz) return MBoosterUiConstants.EngineFreqMinHz;
            if (hz > MBoosterUiConstants.EngineFreqMaxHz) return MBoosterUiConstants.EngineFreqMaxHz;
            return hz;
        }

        private void UpdateAbsRequest(IMBoosterEffects? effects, double brakeSignal, in MBoosterTelemetrySnapshot snap, ref EffectState st)
        {
            // ABS's frequency used to be derived from ABS-activation depth
            // (doc § 4: 18 + abs01*12, 18-30Hz) — but the plugin's snapshot
            // exposes AbsActive as a bool, not the 0..1 float the doc's
            // pseudocode expects, which collapsed that mapping to a constant
            // 30Hz anyway. It's now a fixed, user-configured value
            // (MBoosterEffectSettings.FrequencyHz, 5-30Hz).
            double freqHz = ClampAbsFreq(effects?.Abs?.FrequencyHz ?? MBoosterUiConstants.AbsFreqMinHz);
            double smoothness01 = Clamp01((effects?.Abs?.SmoothnessPct ?? 100) / 100.0);
            st.SmoothnessRequest01 = smoothness01;

            // Sustained test toggle overrides telemetry-driven ABS entirely
            // (ignoring Enabled), substituting live brake position for
            // absActive — same substitution the old 1s test pulse used
            // (there's no live ABS-activation signal to press against
            // outside a real ABS event) — just indefinite, and live-tracking
            // Frequency/Intensity/Smoothness every tick instead of
            // snapshotting them. Gated at 60% brake (not any nonzero press)
            // so the test only fires once you're pressing hard enough to
            // plausibly trigger real ABS, not on a light tap.
            if (TestOn(MBoosterTestEffect.Abs))
            {
                double brakeT = brakeSignal;
                if (brakeT < 0.6)
                {
                    st.IntensityRequest = 0;
                    st.FreqHz = 0;
                    return;
                }
                double testScale = ((effects?.Abs?.IntensityPct ?? 0) / 100.0) * AbsScaleMax;
                st.IntensityRequest = Clamp01(brakeT * testScale);
                st.FreqHz = freqHz;
                return;
            }

            if (effects?.Abs == null || !effects.Abs.Enabled)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }

            double abs01 = snap.AbsActive ? 1.0 : 0.0;
            if (abs01 <= 0.1)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }
            st.FreqHz = freqHz;
            double absScale = (effects.Abs.IntensityPct / 100.0) * AbsScaleMax;
            st.IntensityRequest = Clamp01(abs01 * absScale);
        }

        private static double ClampAbsFreq(double hz)
        {
            if (hz < MBoosterUiConstants.AbsFreqMinHz) return MBoosterUiConstants.AbsFreqMinHz;
            if (hz > MBoosterUiConstants.AbsFreqMaxHz) return MBoosterUiConstants.AbsFreqMaxHz;
            return hz;
        }

        // Traction Control — same oscillating-pulse implementation as ABS
        // (see UpdateAbsRequest above), just triggered by snap.TcActive
        // instead of snap.AbsActive, and its own Frequency (10-100Hz) and
        // Intensity sliders — no Smoothness slider (unlike ABS), fixed at
        // smoothness01 = 1 instead. The sustained test toggle substitutes
        // the pedal's own press for tcActive, gated at 60% so a light tap
        // doesn't fire it.
        private void UpdateTractionControlRequest(IMBoosterEffects? effects, double testPress, in MBoosterTelemetrySnapshot snap, ref EffectState st)
        {
            double freqHz = ClampTractionControlFreq(effects?.TractionControl?.FrequencyHz ?? MBoosterUiConstants.TractionControlFreqMinHz);
            // No Smoothness slider for Traction Control (unlike ABS) — fixed
            // at the "verified" ABS default ripple depth (smoothness01 = 1).
            st.SmoothnessRequest01 = MBoosterUiConstants.TractionControlSmoothness01;

            // Sustained test toggle substitutes THIS pedal's own press for the
            // TC-active signal (see EffectiveOwnPress) — there's no live TC
            // signal to press against outside a real intervention, and gating
            // on the throttle stranded every lane whose motorized pedal isn't
            // the throttle.
            if (TestOn(MBoosterTestEffect.TractionControl))
            {
                if (testPress < 0.6)
                {
                    st.IntensityRequest = 0;
                    st.FreqHz = 0;
                    return;
                }
                double testScale = ((effects?.TractionControl?.IntensityPct ?? 0) / 100.0) * TractionControlScaleMax;
                st.IntensityRequest = Clamp01(testPress * testScale);
                st.FreqHz = freqHz;
                return;
            }

            if (effects?.TractionControl == null || !effects.TractionControl.Enabled)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }

            double tc01 = snap.TcActive ? 1.0 : 0.0;
            if (tc01 <= 0.1)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }
            st.FreqHz = freqHz;
            double tcScale = (effects.TractionControl.IntensityPct / 100.0) * TractionControlScaleMax;
            st.IntensityRequest = Clamp01(tc01 * tcScale);
        }

        private static double ClampTractionControlFreq(double hz)
        {
            if (hz < MBoosterUiConstants.TractionControlFreqMinHz) return MBoosterUiConstants.TractionControlFreqMinHz;
            if (hz > MBoosterUiConstants.TractionControlFreqMaxHz) return MBoosterUiConstants.TractionControlFreqMaxHz;
            return hz;
        }

        // Wheel Spin — the acceleration-side counterpart to Lockup's own
        // wheel-slip heuristic (see UpdateLockupRequest above): driven wheel
        // speed meaningfully exceeding vehicle speed while the throttle is
        // heavily applied, rather than a game-provided activation flag like
        // ABS/Traction Control. Deliberately gated to vehicleSpeed < 40 m/s
        // (~144 km/h) since wheelspin is a low/mid-speed launch or
        // corner-exit phenomenon — flooring the throttle at high speed in a
        // tall gear is normal driving, not spin. Same Frequency (10-100Hz)/
        // Intensity slider config as Traction Control, no Smoothness slider,
        // fixed at smoothness01 = 1 like Traction Control.
        private void UpdateWheelSpinRequest(IMBoosterEffects? effects, double testPress, in MBoosterTelemetrySnapshot snap, ref EffectState st)
        {
            double freqHz = ClampWheelSpinFreq(effects?.WheelSpin?.FrequencyHz ?? MBoosterUiConstants.WheelSpinFreqMinHz);
            st.SmoothnessRequest01 = 1.0;

            // Sustained test toggle substitutes THIS pedal's own press for the
            // wheelspin heuristic (there's no live wheelspin signal to press
            // against outside a real spin event) — same substitution Traction
            // Control's test makes, at the same gate.
            if (TestOn(MBoosterTestEffect.WheelSpin))
            {
                if (testPress < 0.6)
                {
                    st.IntensityRequest = 0;
                    st.FreqHz = 0;
                    return;
                }
                double testScale = ((effects?.WheelSpin?.IntensityPct ?? 0) / 100.0) * WheelSpinScaleMax;
                st.IntensityRequest = Clamp01(testPress * testScale);
                st.FreqHz = freqHz;
                return;
            }

            if (effects?.WheelSpin == null || !effects.WheelSpin.Enabled)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }

            double throttle = Clamp01(snap.Throttle);
            double groundSpeed = Math.Abs(snap.GroundSpeedMs);

            // Fastest wheel (the driven one) well above ground speed; the
            // absolute margin keeps normal launch slip near standstill out.
            // No wheel-speed data → no effect.
            bool isSpinning = Haptics.WheelSlipDetector.IsSpinning(
                snap.HasWheelSpeeds, throttle, groundSpeed, snap.MaxWheelSpeedMs);

            if (!isSpinning)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }
            st.FreqHz = freqHz;
            double wheelSpinScale = (effects.WheelSpin.IntensityPct / 100.0) * WheelSpinScaleMax;
            st.IntensityRequest = Clamp01(wheelSpinScale);
        }

        private static double ClampWheelSpinFreq(double hz)
        {
            if (hz < MBoosterUiConstants.WheelSpinFreqMinHz) return MBoosterUiConstants.WheelSpinFreqMinHz;
            if (hz > MBoosterUiConstants.WheelSpinFreqMaxHz) return MBoosterUiConstants.WheelSpinFreqMaxHz;
            return hz;
        }

        // Gear Shift — unlike every other mBooster effect, this one is a
        // genuine self-terminating one-shot pulse rather than a
        // level-triggered continuous effect: a shift is signalled by
        // snap.GearShiftSeq advancing (see MozaPlugin.DataUpdate), so firing
        // has to be latched here across ticks for GearShiftPulseDurationSec,
        // using EffectState's own
        // Active/ElapsedSec (already tracked by ProcessEffect-style
        // dispatch) rather than reacting to the raw edge alone. Mirrors the
        // wheelbase's own MozaPlugin.CheckGearshiftEvent: neutral-landing
        // transitions are suppressed unless VibrateOnNeutral opts in, and a
        // DebounceMs window (tracked in _gearShiftDebounceRemainingSec,
        // independent of EffectState so it survives across the pulse's own
        // on/off cycle) absorbs an H-pattern's double transition
        // (gear->N->gear).
        private void UpdateGearShiftRequest(IMBoosterEffects? effects, in MBoosterTelemetrySnapshot snap, ref EffectState st)
        {
            double freqHz = ClampGearShiftFreq(effects?.GearShift?.FrequencyHz ?? MBoosterUiConstants.GearShiftFreqMinHz);

            // Sustained test toggle ignores the pulse/debounce machinery
            // entirely and just holds the effect on continuously at the
            // live Frequency/Intensity slider values — same substitution
            // every other effect's test toggle makes (there's no live
            // "gear just changed" signal to press against outside a real
            // shift).
            if (TestOn(MBoosterTestEffect.GearShift))
            {
                double testScale = ((effects?.GearShift?.IntensityPct ?? 0) / 100.0) * GearShiftScaleMax;
                st.IntensityRequest = Clamp01(testScale);
                st.FreqHz = freqHz;
                return;
            }

            if (effects?.GearShift == null || !effects.GearShift.Enabled)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }

            if (_gearShiftDebounceRemainingSec > 0)
                _gearShiftDebounceRemainingSec = Math.Max(0, _gearShiftDebounceRemainingSec - TickPeriodSec);

            double gearShiftScale = (effects.GearShift.IntensityPct / 100.0) * GearShiftScaleMax;

            // Already mid-pulse from an earlier tick — keep it running until
            // the fixed pulse duration elapses, regardless of the shift
            // counter (this shift was already consumed when the pulse started).
            if (st.Active && st.ElapsedSec < GearShiftPulseDurationSec)
            {
                st.FreqHz = freqHz;
                st.IntensityRequest = Clamp01(gearShiftScale);
                return;
            }

            // Not currently pulsing — check for a fresh shift this tick via
            // the monotonic counter (robust to this worker's timer being
            // slower than DataUpdate, which would drop a one-tick bool edge).
            int seq = snap.GearShiftSeq;
            if (_lastConsumedGearShiftSeq < 0)
                _lastConsumedGearShiftSeq = seq; // warm-up: adopt without firing
            if (seq == _lastConsumedGearShiftSeq)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }

            // Consume the shift regardless of how we act on it, so a
            // suppressed (neutral) or debounced shift can't re-fire on a
            // later tick.
            _lastConsumedGearShiftSeq = seq;

            bool suppressedNeutral = snap.GearIsNeutral && !effects.GearShift.VibrateOnNeutral;
            if (suppressedNeutral || _gearShiftDebounceRemainingSec > 0)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }

            _gearShiftDebounceRemainingSec = Math.Max(0, effects.GearShift.DebounceMs) / 1000.0;
            st.FreqHz = freqHz;
            st.IntensityRequest = Clamp01(gearShiftScale);
        }

        private static double ClampGearShiftFreq(double hz)
        {
            if (hz < MBoosterUiConstants.GearShiftFreqMinHz) return MBoosterUiConstants.GearShiftFreqMinHz;
            if (hz > MBoosterUiConstants.GearShiftFreqMaxHz) return MBoosterUiConstants.GearShiftFreqMaxHz;
            return hz;
        }

        private void UpdateLockupRequest(IMBoosterEffects? effects, double brakeSignal, in MBoosterTelemetrySnapshot snap, ref EffectState st)
        {
            // Lockup's frequency used to be derived from brake position
            // (doc § 4: 40 + brake*30, 40-70Hz); it's now a fixed,
            // user-configured value (MBoosterEffectSettings.FrequencyHz,
            // 10-100Hz), same treatment as Engine/ABS. The wheel-slip
            // detection gate below (brake + speed + wheel-speed heuristic)
            // is unchanged — only frequency became fixed.
            double freqHz = ClampLockupFreq(effects?.Lockup?.FrequencyHz ?? MBoosterUiConstants.LockupFreqMinHz);

            // Sustained test toggle bypasses the lockup-detection heuristic
            // (which needs vehicle speed) entirely, substituting live brake
            // position for it — same substitution the old 1s test pulse
            // used — just indefinite, and live-tracking Frequency/Intensity
            // every tick instead of snapshotting them.
            if (TestOn(MBoosterTestEffect.Lockup))
            {
                double brakeT = brakeSignal;
                if (brakeT <= 0.01)
                {
                    st.IntensityRequest = 0;
                    st.FreqHz = 0;
                    return;
                }
                double testScale = ((effects?.Lockup?.IntensityPct ?? 0) / 100.0) * LockupScaleMax;
                st.IntensityRequest = Clamp01(brakeT * testScale);
                st.FreqHz = freqHz;
                return;
            }

            if (effects?.Lockup == null || !effects.Lockup.Enabled)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }

            double brake = Clamp01(snap.Brake);
            double groundSpeed = Math.Abs(snap.GroundSpeedMs);

            // Any one wheel well below ground speed. No wheel-speed data → no
            // effect; guessing from pedal position alone fires on every hard stop.
            bool isLocking = Haptics.WheelSlipDetector.IsLocking(
                snap.HasWheelSpeeds, brake, groundSpeed, snap.MinWheelSpeedMs);

            if (!isLocking)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }
            st.FreqHz = freqHz;
            double lockupScale = (effects.Lockup.IntensityPct / 100.0) * LockupScaleMax;
            st.IntensityRequest = Clamp01(brake * lockupScale);
        }

        private static double ClampLockupFreq(double hz)
        {
            if (hz < MBoosterUiConstants.LockupFreqMinHz) return MBoosterUiConstants.LockupFreqMinHz;
            if (hz > MBoosterUiConstants.LockupFreqMaxHz) return MBoosterUiConstants.LockupFreqMaxHz;
            return hz;
        }

        // Threshold's frequency used to be derived from brake position
        // (doc § 4: 60 + brake*30, 60-90Hz); it's now a fixed, user-
        // configured value (MBoosterEffectSettings.FrequencyHz, 5-100Hz),
        // same treatment as Engine/ABS/Lockup. The rising-edge trigger
        // point (originally a fixed 0.6, with release at a fixed 0.3) is
        // now also user-configured via TriggerLevelPct (50-100%) — the
        // release point stays a fixed 30 points below it, preserving the
        // original hysteresis gap. Decay (envelope sustain level after the
        // initial burst) is likewise now configurable — see
        // MBoosterEffectSynthesizer.SynthesizeThreshold.
        private void UpdateThresholdRequest(IMBoosterEffects? effects, double brakeSignal, in MBoosterTelemetrySnapshot snap, ref EffectState st)
        {
            double freqHz = ClampThresholdFreq(effects?.Threshold?.FrequencyHz ?? MBoosterUiConstants.ThresholdFreqMinHz);
            double decay01 = Clamp01((effects?.Threshold?.DecayPct ?? 20) / 100.0);
            st.ThresholdDecayRequest01 = decay01;
            double triggerLevel = Clamp01((effects?.Threshold?.TriggerLevelPct ?? MBoosterUiConstants.ThresholdTriggerMinPct) / 100.0);
            double releaseLevel = Math.Max(0, triggerLevel - 0.3);

            // Sustained test toggle shares the same rising-edge hysteresis
            // as real gameplay — the effect shouldn't fire until the
            // configured Trigger Input Level is actually reached, so the
            // user can verify the threshold feels right rather than getting
            // a false "it works" from any light tap. Only Frequency/
            // Intensity/Decay are live-tracked from settings instead of the
            // 1s-pulse snapshot the old mechanism used; the hysteresis logic
            // itself (and _thresholdLatched) is shared with the real path
            // below since only one of the two runs per tick.
            if (TestOn(MBoosterTestEffect.Threshold))
            {
                double brakeT = brakeSignal;
                if (!_thresholdLatched && brakeT >= triggerLevel)
                    _thresholdLatched = true;
                else if (_thresholdLatched && brakeT < releaseLevel)
                    _thresholdLatched = false;

                if (!_thresholdLatched)
                {
                    st.IntensityRequest = 0;
                    st.FreqHz = 0;
                    return;
                }
                double testScale = ((effects?.Threshold?.IntensityPct ?? 0) / 100.0) * ThresholdScaleMax;
                st.IntensityRequest = Clamp01(brakeT * testScale);
                st.FreqHz = freqHz;
                return;
            }

            if (effects?.Threshold == null || !effects.Threshold.Enabled)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                _thresholdLatched = false;
                return;
            }

            // Same GameRunning gate Engine/Lockup use — games commonly report
            // a stale/nonzero Brake baseline outside an active session (menu,
            // garage, replay), which would otherwise latch this immediately.
            // Speed floor: LMU reports full brake while parked in the garage
            // (bundle 7A5GZQRD).
            if (!snap.GameRunning || Math.Abs(snap.VehicleSpeedMs) < ThresholdMinSpeedMs)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                _thresholdLatched = false;
                return;
            }

            double brake = Clamp01(snap.Brake);
            if (!_thresholdLatched && brake >= triggerLevel)
                _thresholdLatched = true;
            else if (_thresholdLatched && brake < releaseLevel)
                _thresholdLatched = false;

            if (!_thresholdLatched)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }
            st.FreqHz = freqHz;
            double thresholdScale = (effects.Threshold.IntensityPct / 100.0) * ThresholdScaleMax;
            st.IntensityRequest = Clamp01(brake * thresholdScale);
        }

        private static double ClampThresholdFreq(double hz)
        {
            if (hz < MBoosterUiConstants.ThresholdFreqMinHz) return MBoosterUiConstants.ThresholdFreqMinHz;
            if (hz > MBoosterUiConstants.ThresholdFreqMaxHz) return MBoosterUiConstants.ThresholdFreqMaxHz;
            return hz;
        }

        // Bite Point (Clutch-only) — tactile feedback while the clutch is
        // within BitePointWidthPct of the bite point, for at least/most the
        // configured pulse lengths (MBoosterBitePointTrigger).
        // The bite point is the current game's calibration or the Trigger
        // Input Level fallback; the clutch position comes from the configured
        // source (this pedal's own HID, game telemetry or a formula — see
        // MozaPlugin.MBoosterBitePoint.cs). Hard-gated to the Clutch role here,
        // so the effect is inert on any other role even if a saved profile has
        // it configured — stronger than Threshold/ABS/Lockup's UI-only role
        // hiding (UpdateMBoosterConfigVisibilityForRole), matching Brake Fade's
        // worker-level role restriction (the PedalRole check in Tick()).
        private void UpdateBitePointRequest(IMBoosterEffects? effects, in MBoosterTelemetrySnapshot snap, MBoosterRole role, ref EffectState st)
        {
            if (role != MBoosterRole.Clutch)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                _bitePointTrigger.Reset();
                return;
            }

            double freqHz = ClampBitePointFreq(effects?.BitePoint?.FrequencyHz ?? MBoosterUiConstants.BitePointFreqMinHz);
            double smoothness01 = Clamp01((effects?.BitePoint?.SmoothnessPct ?? 100) / 100.0);
            st.SmoothnessRequest01 = smoothness01;
            st.PulseRateHz = BitePointPulseRate(effects?.BitePoint, freqHz);
            int triggerPct = (effects?.BitePoint?.UseCalibratedBitePoint ?? true) && snap.ClutchBitePointPct >= 0
                ? snap.ClutchBitePointPct
                : effects?.BitePoint?.TriggerLevelPct ?? (int)MBoosterUiConstants.BitePointTriggerMinPct;
            double triggerLevel = Clamp01(triggerPct / 100.0);
            int widthPct = Math.Max(MBoosterUiConstants.BitePointWidthMinPct, Math.Min(MBoosterUiConstants.BitePointWidthMaxPct,
                effects?.BitePoint?.BitePointWidthPct ?? MBoosterUiConstants.BitePointWidthDefaultPct));
            double width01 = widthPct / 100.0;
            int minMs = Math.Max(MBoosterUiConstants.BitePointMinLengthMinMs, Math.Min(MBoosterUiConstants.BitePointMinLengthMaxMs,
                effects?.BitePoint?.BitePointMinLengthMs ?? MBoosterUiConstants.BitePointMinLengthDefaultMs));
            int maxMs = Math.Max(MBoosterUiConstants.BitePointMaxLengthMinMs, Math.Min(MBoosterUiConstants.BitePointMaxLengthMaxMs,
                effects?.BitePoint?.BitePointMaxLengthMs ?? MBoosterUiConstants.BitePointMaxLengthDefaultMs));
            var direction = effects?.BitePoint?.BitePointDirection ?? MBoosterBitePointDirection.Both;
            bool predict = effects?.BitePoint?.BitePointPredict ?? false;
            long now = Stopwatch.GetTimestamp();

            double sourcePos = snap.BitePointUsesOwnPedal ? PedalHid()
                : snap.BitePointLiveClutch01?.Invoke() ?? snap.BitePointClutch01;
            if (double.IsNaN(sourcePos))
            {
                // The configured clutch source has no value (no game, empty formula).
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                _bitePointTrigger.Reset();
                return;
            }
            double pedalPos = Clamp01(sourcePos);

            // Sustained test toggle uses the same trigger as real gameplay, so
            // moving the pedal through the bite point previews it. The trigger is
            // shared with the real path below since only one runs per tick.
            if (TestOn(MBoosterTestEffect.BitePoint))
            {
                if (!_bitePointTrigger.Update(pedalPos, triggerLevel, width01, minMs / 1000.0, maxMs / 1000.0, direction, predict, now))
                {
                    st.IntensityRequest = 0;
                    st.FreqHz = 0;
                    return;
                }
                double testScale = ((effects?.BitePoint?.IntensityPct ?? 0) / 100.0) * BitePointScaleMax;
                st.IntensityRequest = Clamp01(testScale);
                st.FreqHz = freqHz;
                return;
            }

            if (effects?.BitePoint == null || !effects.BitePoint.Enabled)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                _bitePointTrigger.Reset();
                return;
            }

            // Same GameRunning gate Engine/ABS/Lockup/Threshold use — even
            // though the trigger signal itself is raw pedal position (not
            // telemetry), the effect still shouldn't fire outside an active
            // driving session (menu, garage, replay).
            if (!snap.GameRunning)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                _bitePointTrigger.Reset();
                return;
            }

            if (!_bitePointTrigger.Update(pedalPos, triggerLevel, width01, minMs / 1000.0, maxMs / 1000.0, direction, predict, now))
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }
            st.FreqHz = freqHz;
            double bitePointScale = (effects.BitePoint.IntensityPct / 100.0) * BitePointScaleMax;
            st.IntensityRequest = Clamp01(bitePointScale);
        }

        // Explicit Pulse rate, else the rate the ripple played before the setting existed.
        private static double BitePointPulseRate(MBoosterEffectSettings? bite, double toneHz)
        {
            float? rate = bite?.BitePointPulseRateHz;
            if (rate == null) return MBoosterUiConstants.BitePointLegacyPulseRateHz(toneHz);
            return Math.Max(MBoosterUiConstants.BitePointPulseRateMinHz,
                Math.Min(MBoosterUiConstants.BitePointPulseRateMaxHz, (double)rate.Value));
        }

        private static double ClampBitePointFreq(double hz)
        {
            if (hz < MBoosterUiConstants.BitePointFreqMinHz) return MBoosterUiConstants.BitePointFreqMinHz;
            if (hz > MBoosterUiConstants.BitePointFreqMaxHz) return MBoosterUiConstants.BitePointFreqMaxHz;
            return hz;
        }

        // Road Texture's Smoothness is still sent as a fixed user-configured
        // percentage (the firmware applies it internally to the noise
        // signal we stream; see ProcessRoadTextureEffect). Intensity is
        // driven by a bump/kerb detector, not a constant ambient level:
        // there's no generic suspension-travel telemetry in SimHub (see
        // MBoosterTelemetrySnapshot.SuspensionHeaveG's doc comment), so
        // vertical chassis acceleration (heave) stands in for it. A single
        // bump only spikes AccelerationHeave for one or two ticks (40 ms),
        // too short to feel as a motor pulse, so RoadTextureRoughness01 is a
        // peak-and-decay envelope (fast attack on a heave spike above
        // RoadTextureBumpTriggerG, exponential release with time constant
        // RoadTextureBumpDecayTau) rather than the instantaneous |heave|
        // reading — this also lets the effect go fully silent (activation
        // edge fires, disable frame sent) between bumps instead of
        // streaming near-zero noise the whole time you're driving, same
        // "quiet unless something is actually happening" contract Lockup/
        // Threshold/ABS already have. The sustained test toggle bypasses
        // Enabled/the telemetry gate entirely and previews at full envelope
        // (1.0), same as Engine's and ABS's tests — there's no live road to
        // preview against outside a real drive.
        private const double RoadTextureHeaveScaleMaxG = 1.0; // 1g vertical accel -> envelope saturates at 100%
        // Heuristic, not a hardware-verified value (there's no wire-protocol
        // reference for a host-side telemetry threshold) — chosen so normal
        // tarmac's small accelerometer noise stays under it while a real
        // bump/kerb strike clears it. Same spirit as Lockup's hardcoded
        // brake/speed/wheel-slip heuristic: not user-configurable.
        private const double RoadTextureBumpTriggerG = 0.15;
        // Exponential release time constant, seconds — how long a single
        // bump's pulse takes to decay back toward silence. ~0.15 s gives a
        // punchy, distinct "hit" rather than a lingering buzz.
        private const double RoadTextureBumpDecayTau = 0.15;
        private static readonly double RoadTextureBumpDecayPerTick = Math.Exp(-TickPeriodSec / RoadTextureBumpDecayTau);

        private void UpdateRoadTextureRequest(IMBoosterEffects? effects, in MBoosterTelemetrySnapshot snap, ref EffectState st)
        {
            if (TestOn(MBoosterTestEffect.RoadTexture))
            {
                st.IntensityRequest = 1;
                st.RoadTextureRoughness01 = 1;
                return;
            }
            bool active = effects?.RoadTexture != null && effects.RoadTexture.Enabled
                && snap.GameRunning && snap.VehicleSpeedMs > 0.5;
            if (!active)
            {
                st.IntensityRequest = 0;
                st.RoadTextureRoughness01 = 0;
                return;
            }
            double bumpMagnitude01 = Clamp01(
                (Math.Abs(snap.SuspensionHeaveG) - RoadTextureBumpTriggerG)
                / (RoadTextureHeaveScaleMaxG - RoadTextureBumpTriggerG));
            double decayed = st.RoadTextureRoughness01 * RoadTextureBumpDecayPerTick;
            double envelope = Math.Max(bumpMagnitude01, decayed);
            st.RoadTextureRoughness01 = envelope;
            // Below this, the envelope is inaudible/imperceptible on the
            // motor — treat as fully silent so the activation edge below
            // actually fires (disable frame sent) instead of streaming a
            // frame with a rounds-to-zero amplitude forever.
            st.IntensityRequest = envelope > 0.01 ? 1 : 0;
        }

        // How many G reads as "100 %" commanded travel. Not a Pit House
        // control — its own "Test" demo always commands the full configured
        // Max Travel regardless of any G reading, so this mapping is the
        // plugin's own choice (Experimental). 1.0G covers hard braking/
        // acceleration in most sim content without the effect maxing out on
        // every firm stop.
        private const double GForceFullScaleG = 1.0;
        // Test-toggle demo cadence — mirrors Pit House's own alternating
        // "Test" cycle (~0.6-0.7s per phase in capture) so the user can feel
        // both directions, not a wire-protocol requirement.
        private const double GForceTestPhaseSec = 0.6;

        private void UpdateGForceRequest(IMBoosterEffects? effects, in MBoosterTelemetrySnapshot snap, ref EffectState st)
        {
            if (TestOn(MBoosterTestEffect.GForce))
            {
                st.ElapsedSec += TickPeriodSec;
                double cycle = st.ElapsedSec % (GForceTestPhaseSec * 2);
                st.GForceSigned01 = cycle < GForceTestPhaseSec ? 1.0 : -1.0;
                st.IntensityRequest = 1;
                return;
            }

            bool active = effects?.GForce != null && effects.GForce.Enabled && snap.GameRunning;
            if (!active)
            {
                st.IntensityRequest = 0;
                st.GForceSigned01 = 0;
                return;
            }

            double signed = snap.LongitudinalG / GForceFullScaleG;
            st.GForceSigned01 = Math.Max(-1.0, Math.Min(1.0, signed));
            st.IntensityRequest = 1;
        }

        // Brake Fade — NOT a vibration effect. Dynamically rewrites TWO real
        // hardware calibrations in lockstep as brake temp climbs from
        // Onset to Maximum Fade Temperature, using the SAME fade fraction
        // for both so they progress together (MBoosterBrakeFade):
        // - Travel End (mbooster-brake-travel-end, TravelEndMm's own wire
        //   command) — more physical travel needed to reach 100%, up to
        //   BrakeFadeAddedTravelMm of pedal-face travel.
        // - Max Threshold (mbooster-brake-threshold, MaxThresholdKg's own
        //   wire command) — more load-cell force needed to reach 100%, up
        //   to BrakeFadeAddedThresholdPct more: the real (non-host-side)
        //   equivalent of "softer to press", since it's the device's own
        //   calibration of what the game receives.
        // Both restore to their base as temp cools. The base is the profile's
        // value, else the pedal's own (what the card shows): the value an
        // applied override replaced, else the unit's read-back — only on the
        // pedal that owns these registers. Without one (no read-back yet),
        // that ONE calibration stays inert (the other can still ramp).
        //
        // Both registers are stored in the pedal's EEPROM, so writes are
        // rationed: one shared schedule, at most one round (each register
        // whose target moved by its min-delta, or back to base) per Update
        // Rate (MBoosterBrakeFade.UpdateIntervalSec, 10 s–2 min) — cooling
        // back to base included. Only explicit actions write at once: an
        // Enable/Test toggle edge here, and RestoreBrakeFade's lifecycle
        // restores (role change, unit change, calibration, stop).
        private const float BrakeFadeWriteMinDeltaMm = 0.2f;
        private const float BrakeFadeWriteMinDeltaKg = 1.0f;

        private void UpdateBrakeFade(MBoosterDeviceSettings? lane, IMBoosterPedalConfig? pedalConfig, in MBoosterTelemetrySnapshot snap)
        {
            // Brake Fade's own settings stay device-level (lane, not
            // pedalConfig) — one shared setting per physical unit, since
            // there's only one real brake-temperature reading, not one per axis.
            var bf = lane?.BrakeFade;
            bool test = TestOn(MBoosterTestEffect.BrakeFade);
            bool enabled = bf != null && bf.Enabled;
            double fade01;
            if (test) fade01 = 1.0;
            else if (!enabled) fade01 = 0.0;
            else fade01 = MBoosterBrakeFade.Fade01(bf!,
                MBoosterBrakeFade.SourceTempC(bf, snap.BrakeTempC, snap.BrakeTempUnit, _customEffectFormulaEvaluator));

            bool toggled = test != _brakeFadeLastTest || enabled != _brakeFadeLastEnabled;
            _brakeFadeLastTest = test;
            _brakeFadeLastEnabled = enabled;
            bool due = toggled || BrakeFadeWriteIntervalElapsed(MBoosterBrakeFade.UpdateIntervalSec(bf));

            // Base: the profile's, else the pedal's own (see above). An applied
            // override's replaced value comes first: the read-back is then the
            // faded one.
            byte dev = _brakeFadeDevice;
            bool ownsRegisters = _device.OwnsSingletonRegisters(_pedalAxisIndex)
                && _device.TryCalibDeviceForAxis(_pedalAxisIndex, out byte ownDev) && ownDev == dev;
            float cfgMm = pedalConfig?.TravelEndMm ?? -1;
            float cfgKg = pedalConfig?.MaxThresholdKg ?? -1;
            float baseMm = cfgMm >= 0 ? cfgMm
                : _brakeFadeAppliedTravelEndMm >= 0 ? _brakeFadeFromTravelEndMm
                : ownsRegisters ? _device.UnfadedTravelEndMm(dev) : -1;
            float baseKg = cfgKg >= 0 ? cfgKg
                : _brakeFadeAppliedThresholdKg >= 0 ? _brakeFadeFromThresholdKg
                : ownsRegisters ? _device.UnfadedThresholdKg(dev) : -1;
            float targetMm = MBoosterBrakeFade.TravelEndMm(baseMm, fade01,
                bf?.BrakeFadeAddedTravelMm ?? MBoosterUiConstants.BrakeFadeAddedTravelDefaultMm);
            float targetKg = MBoosterBrakeFade.ThresholdKg(baseKg, fade01,
                bf?.BrakeFadeAddedThresholdPct ?? MBoosterUiConstants.BrakeFadeAddedThresholdDefaultPct);
            bool wrote = UpdateBrakeFadeTravelEnd(baseMm, targetMm, due);
            wrote |= UpdateBrakeFadeThreshold(baseKg, targetKg, due);
            if (wrote)
            {
                _brakeFadeLastWriteTicks = Stopwatch.GetTimestamp();
                PublishBrakeFadeOverride();
            }

            PublishBrakeFadeStatus(new MBoosterBrakeFadeStatus(fade01,
                baseMm, _brakeFadeAppliedTravelEndMm >= 0 ? _brakeFadeAppliedTravelEndMm : baseMm,
                baseKg, _brakeFadeAppliedThresholdKg >= 0 ? _brakeFadeAppliedThresholdKg : baseKg));
        }

        private bool BrakeFadeWriteIntervalElapsed(int intervalSec) =>
            _brakeFadeLastWriteTicks == 0
            || (Stopwatch.GetTimestamp() - _brakeFadeLastWriteTicks) / (double)Stopwatch.Frequency >= intervalSec;

        private void PublishBrakeFadeStatus(in MBoosterBrakeFadeStatus status)
        {
            lock (_brakeFadeStatusLock) _brakeFadeStatus = status;
        }

        /// <param name="targetMm">From <see cref="MBoosterBrakeFade.TravelEndMm"/>, or the base to restore: never below it.</param>
        /// <param name="due">This tick may write (the Update Rate, see UpdateBrakeFade).</param>
        /// <returns>Whether a write went out.</returns>
        private bool UpdateBrakeFadeTravelEnd(float baseMm, float targetMm, bool due)
        {
            if (baseMm < 0) return false; // no known safe base — stay fully inert

            bool isRestoreToBase = Math.Abs(targetMm - baseMm) < 0.01f;
            // Never overridden anything yet this session — assume the device
            // currently holds the base value, so don't write just to "confirm" it.
            if (_brakeFadeAppliedTravelEndMm < 0 && isRestoreToBase) return false;
            if (!due) return false;
            float applied = _brakeFadeAppliedTravelEndMm >= 0 ? _brakeFadeAppliedTravelEndMm : baseMm;

            float delta = Math.Abs(targetMm - applied);
            bool shouldWrite = isRestoreToBase ? delta > 0.01f : delta >= BrakeFadeWriteMinDeltaMm;
            if (!shouldWrite) return false;

            if (!_device.SendIntWrite("mbooster-brake-travel-end", MozaMBoosterProtocol.EncodeTravelMm(targetMm), _brakeFadeDevice))
                return false; // not connected — nothing written, don't update tracking state

            // Back at base: nothing overridden any more.
            _brakeFadeAppliedTravelEndMm = isRestoreToBase ? -1 : targetMm;
            _brakeFadeFromTravelEndMm = isRestoreToBase ? -1 : baseMm;
            return true;
        }

        /// <param name="targetKg">From <see cref="MBoosterBrakeFade.ThresholdKg"/>, or the base to restore: never below it.</param>
        /// <param name="due">This tick may write (the Update Rate, see UpdateBrakeFade).</param>
        /// <returns>Whether a write went out.</returns>
        private bool UpdateBrakeFadeThreshold(float baseKg, float targetKg, bool due)
        {
            if (baseKg < 0) return false; // no known safe base — stay fully inert

            bool isRestoreToBase = Math.Abs(targetKg - baseKg) < 0.5f;
            if (_brakeFadeAppliedThresholdKg < 0 && isRestoreToBase) return false;
            if (!due) return false;
            float applied = _brakeFadeAppliedThresholdKg >= 0 ? _brakeFadeAppliedThresholdKg : baseKg;

            float delta = Math.Abs(targetKg - applied);
            bool shouldWrite = isRestoreToBase ? delta > 0.5f : delta >= BrakeFadeWriteMinDeltaKg;
            if (!shouldWrite) return false;

            if (!_device.SendIntWrite("mbooster-brake-threshold", MozaMBoosterProtocol.EncodeThresholdKg(targetKg), _brakeFadeDevice))
                return false;

            _brakeFadeAppliedThresholdKg = isRestoreToBase ? -1 : targetKg;
            _brakeFadeFromThresholdKg = isRestoreToBase ? -1 : baseKg;
            return true;
        }

        // ===== Edge handling + frame emission =============================

        /// <summary>
        /// Wire-native dispatch for the four effects with their OWN
        /// protocol-verified (or at least self-consistent) effect type —
        /// Abs/Lockup/Threshold/Engine — where the wire id IS the logical
        /// effect. See the <c>(id, ref st, synthesize)</c> overload below for
        /// the shared activation-edge/phase/frame-emission core; effects that
        /// need a DIFFERENT logical waveform than their wire id (Traction
        /// Control, Wheel Spin, Gear Shift, Custom Effects — all reuse
        /// Engine's wire slot) call that overload directly instead.
        /// </summary>
        private void ProcessEffect(MBoosterEffectId id, ref EffectState st) =>
            ProcessEffect(id, ref st, WireNativeSynthesizer(id));

        // Non-capturing lambdas, so each is one cached delegate rather than a
        // closure + delegate per call.
        private static Func<EffectState, double> WireNativeSynthesizer(MBoosterEffectId id) => id switch
        {
            MBoosterEffectId.Abs       => s => MBoosterEffectSynthesizer.SynthesizeAbs(s.IntensityRequest, s.PhaseRad, s.SmoothnessRequest01),
            MBoosterEffectId.Lockup    => s => MBoosterEffectSynthesizer.SynthesizeLockup(s.IntensityRequest, s.ElapsedSec),
            MBoosterEffectId.Threshold => s => MBoosterEffectSynthesizer.SynthesizeThreshold(s.IntensityRequest, s.ElapsedSec, s.ThresholdDecayRequest01),
            MBoosterEffectId.Engine    => s => MBoosterEffectSynthesizer.SynthesizeEngine(s.IntensityRequest, s.PhaseRad),
            _                          => s => 0.0,
        };

        /// <summary>
        /// Shared activation-edge + phase-oscillator + frame-emission core
        /// for every vibration effect that goes out via
        /// <see cref="MozaMBoosterProtocol.BuildMotorFrame"/> (i.e. every
        /// effect except Road Texture and G-Force, which have their own
        /// differently-shaped wire payloads). <paramref name="id"/> is the
        /// WIRE effect type the frame is addressed as — for Traction
        /// Control/Wheel Spin/Gear Shift/Custom Effects that's always
        /// <see cref="MBoosterEffectId.Engine"/> (no verified wire type of
        /// their own), while <paramref name="synthesize"/> picks the actual
        /// waveform for whichever LOGICAL effect this call represents.
        /// </summary>
        private void ProcessEffect(MBoosterEffectId id, ref EffectState st, Func<EffectState, double> synthesize)
        {
            bool wantActive = st.IntensityRequest > 0 && st.FreqHz > 0;

            if (!wantActive && st.Active)
            {
                // Deactivation edge: emit one disable frame and go silent.
                _device.SendOneShot(MozaMBoosterProtocol.BuildDisableFrame(id, TargetDevice));
                st.Active = false;
                st.PhaseRad = 0;
                st.PulsePhaseRad = 0;
                st.ElapsedSec = 0;
                return;
            }
            if (!wantActive)
            {
                return;   // already silent — doc § 4: don't send frames while inactive
            }

            // Activation or already-active path.
            if (!st.Active)
            {
                st.Active = true;
                st.PhaseRad = 0;
                st.PulsePhaseRad = 0;
                st.ElapsedSec = 0;
            }

            st.ElapsedSec += TickPeriodSec;
            st.PhaseRad = EngineVibrationMath.AdvancePhase(st.PhaseRad, st.FreqHz, TickPeriodSec);
            st.PulsePhaseRad = EngineVibrationMath.AdvancePhase(st.PulsePhaseRad, st.PulseRateHz, TickPeriodSec);

            double amp01 = synthesize(st) * _travelGain;

            byte param1 = MozaMBoosterProtocol.ComputeParam1(
                MozaMBoosterProtocol.ParamKFor(id), st.FreqHz);
            ushort freqU16 = MozaMBoosterProtocol.EncodeFreq(st.FreqHz);
            ushort ampU16 = MozaMBoosterProtocol.EncodeAmp(amp01);

            var frame = MozaMBoosterProtocol.BuildMotorFrame(id, enable: true, param1, freqU16, ampU16, TargetDevice);
            SendMotor(frame);
        }

        /// <summary>
        /// Road Texture's activation-edge + frame-emission path — separate
        /// from <see cref="ProcessEffect"/> because its wire payload shape
        /// is different (no ComputeParam1/EncodeFreq/EncodeAmp; Intensity
        /// and Smoothness go out as raw percentages via
        /// <see cref="MozaMBoosterProtocol.EncodeRoadTextureLevel"/>, and the
        /// "freq" slot carries a live noise sample instead of a Hz value —
        /// see <see cref="MozaMBoosterProtocol.BuildRoadTextureFrame"/>).
        /// Mirrors ProcessEffect's activation-edge/disable-frame handling
        /// otherwise (only <see cref="EffectState.IntensityRequest"/> gates
        /// session activity here, not FreqHz, since Road Texture has no
        /// frequency setting of its own). <see cref="EffectState.IntensityRequest"/>
        /// (and hence <paramref name="st"/>'s activation edge) now tracks the
        /// bump/kerb peak-and-decay envelope computed in
        /// <see cref="UpdateRoadTextureRequest"/> — the effect goes fully
        /// silent (disable frame sent) on smooth track and only streams
        /// frames for the duration of a bump's decaying pulse, instead of
        /// running continuously the whole time you're driving. The
        /// transmitted Intensity is the user's configured percentage scaled
        /// by that same envelope (<see cref="EffectState.RoadTextureRoughness01"/>),
        /// by the user's GainPct (a plain host-side multiplier, no
        /// envelope of its own) and by <see cref="TravelGain"/> every tick.
        /// </summary>
        private void ProcessRoadTextureEffect(IMBoosterEffects? effects, ref EffectState st)
        {
            const MBoosterEffectId id = MBoosterEffectId.RoadTexture;
            bool wantActive = st.IntensityRequest > 0;

            if (!wantActive && st.Active)
            {
                _device.SendOneShot(MozaMBoosterProtocol.BuildDisableFrame(id, TargetDevice));
                st.Active = false;
                st.ElapsedSec = 0;
                return;
            }
            if (!wantActive) return;

            if (!st.Active)
            {
                st.Active = true;
                st.ElapsedSec = 0;
            }
            st.ElapsedSec += TickPeriodSec;

            double noise = MBoosterEffectSynthesizer.SynthesizeRoadTextureNoise(st.ElapsedSec);
            if (noise < -1) noise = -1; else if (noise > 1) noise = 1;
            short noiseSample = (short)Math.Round(noise * short.MaxValue);
            ushort noiseRaw = unchecked((ushort)noiseSample);
            double gain01 = (effects?.RoadTexture?.GainPct ?? 100) / 100.0;
            double effectiveIntensityPct = (effects?.RoadTexture?.IntensityPct ?? 0) * st.RoadTextureRoughness01 * gain01 * _travelGain;
            ushort intensityRaw = MozaMBoosterProtocol.EncodeRoadTextureLevel(effectiveIntensityPct);
            ushort smoothnessRaw = MozaMBoosterProtocol.EncodeRoadTextureLevel(effects?.RoadTexture?.SmoothnessPct ?? 0);

            var frame = MozaMBoosterProtocol.BuildRoadTextureFrame(true, intensityRaw, smoothnessRaw, noiseRaw, TargetDevice);
            SendMotor(frame);
        }

        /// <summary>
        /// G-Force (Inertial Pedal Feel) — Experimental. NOT a vibration
        /// effect: unlike every other Process* method here, this holds
        /// enable=1 continuously while active and streams a live directional
        /// TRAVEL OFFSET target every tick (see
        /// MozaMBoosterProtocol.BuildGForceFrame) rather than synthesizing a
        /// waveform. <see cref="EffectState.GForceSigned01"/> (computed in
        /// UpdateGForceRequest, -1..1) selects which of the wire's two
        /// offset slots carries the magnitude — positive (accelerating)
        /// pushes the forward slot, negative (braking) the backward slot —
        /// scaled by the user's MaxTravelMm against the wire's fixed 15mm
        /// full-scale range. ResponseSpeedPct is sent unshaped every frame;
        /// the firmware does the actual ramping, not this worker.
        /// </summary>
        private void ProcessGForceEffect(IMBoosterEffects? effects, ref EffectState st)
        {
            const MBoosterEffectId id = MBoosterEffectId.GForce;
            bool wantActive = st.IntensityRequest > 0;

            if (!wantActive)
            {
                if (st.Active)
                {
                    _device.SendOneShot(MozaMBoosterProtocol.BuildDisableFrame(id, TargetDevice));
                    st.Active = false;
                }
                return;
            }
            st.Active = true;

            var gforce = effects?.GForce;
            double maxTravelMm = Math.Max(0, gforce?.MaxTravelMm ?? 0);
            double responseSpeedPct = Clamp01((gforce?.ResponseSpeedPct ?? 0) / 100.0);

            double travelFraction01 = Clamp01(Math.Abs(st.GForceSigned01))
                * (maxTravelMm / MBoosterUiConstants.GForceMaxTravelMaxMm);

            ushort responseRaw = MozaMBoosterProtocol.EncodeAmp(responseSpeedPct);
            ushort magnitudeRaw = MozaMBoosterProtocol.EncodeAmp(travelFraction01);
            ushort forwardRaw = st.GForceSigned01 >= 0 ? magnitudeRaw : (ushort)0;
            ushort backwardRaw = st.GForceSigned01 < 0 ? magnitudeRaw : (ushort)0;

            var frame = MozaMBoosterProtocol.BuildGForceFrame(true, responseRaw, forwardRaw, backwardRaw, TargetDevice);
            SendMotor(frame);
        }

        /// <summary>
        /// One tick with ShakeIt driving the vibrations: G-Force (not a
        /// vibration) still runs from the plugin, and the pedal's role channel
        /// plays as a constant amplitude + frequency on Engine's wire slot —
        /// ShakeIt has already mixed the effects, so no host-side waveform.
        ///
        /// Both share this axis's single latest-wins lane, so when both are
        /// active they take alternate ticks (25 Hz each) instead of the later
        /// one masking the other every tick. Each id holds its last frame on
        /// the unit between refreshes.
        /// </summary>
        private void TickShakeItMode(IMBoosterEffects? effects, in MBoosterTelemetrySnapshot snap, MBoosterRole role)
        {
            UpdateGForceRequest(effects, snap, ref _gforce);
            UpdateShakeItRequest(role, ref _shakeIt);

            bool shareLane = _gforce.IntensityRequest > 0
                             && _shakeIt.IntensityRequest > 0 && _shakeIt.FreqHz > 0;
            bool gforceTurn = !shareLane || (_tickSeq & 1) == 0;
            if (gforceTurn)
                ProcessGForceEffect(effects, ref _gforce);
            if (!shareLane || !gforceTurn)
                ProcessEffect(MBoosterEffectId.Engine, ref _shakeIt, ShakeItSynthesizer);
        }

        private static readonly Func<EffectState, double> ShakeItSynthesizer = s => s.IntensityRequest;

        private void UpdateShakeItRequest(MBoosterRole role, ref EffectState st)
        {
            st.IntensityRequest = 0;
            st.FreqHz = 0;

            int roleIdx = MBoosterDeviceController.RoleIndexOf(role);
            if (_shakeItSink == null || !_shakeItSink.TryGet(roleIdx, out double gain, out double freq))
                return;
            if (double.IsNaN(gain) || double.IsNaN(freq) || freq <= 0) return;

            double amp = Clamp01(gain) * ShakeItScaleMax;
            if (amp < ShakeItMinAmp) return;

            st.IntensityRequest = amp;
            st.FreqHz = Math.Max(MozaMBoosterProtocol.ShakeItMinFrequencyHz,
                Math.Min(MozaMBoosterProtocol.ShakeItMaxFrequencyHz, freq));
        }

        /// <summary>
        /// Update + process every user-created custom effect for one tick
        /// (Experimental — docs/protocol/devices/mbooster.md "Custom
        /// Effects"). Each effect gets its own <see cref="EffectState"/>,
        /// keyed by <see cref="MBoosterCustomEffect.Id"/> so per-effect phase/
        /// elapsed-time state survives across ticks regardless of list
        /// reordering. States whose effect was deleted from the settings list
        /// are disabled on the wire (if still mid-vibration) and dropped —
        /// same "always send a disable frame on removal" rule every other
        /// effect follows so the last-active waveform can't latch.
        /// </summary>
        private void UpdateAndProcessCustomEffects(IMBoosterEffects? effects)
        {
            var list = effects?.CustomEffects;

            if (_customEffectStates.Count > 0)
            {
                List<string>? stale = null;
                foreach (var kvp in _customEffectStates)
                {
                    bool exists = false;
                    if (list != null)
                    {
                        for (int i = 0; i < list.Count; i++)
                        {
                            if (string.Equals(list[i].Id, kvp.Key, StringComparison.Ordinal)) { exists = true; break; }
                        }
                    }
                    if (!exists) (stale ??= new List<string>()).Add(kvp.Key);
                }
                if (stale != null)
                {
                    foreach (var key in stale)
                    {
                        if (_customEffectStates[key].Active)
                            _device.SendOneShot(MozaMBoosterProtocol.BuildDisableFrame(MBoosterEffectId.Engine, TargetDevice));
                        _customEffectStates.Remove(key);
                        // Also drop a lingering test-toggle flag for a deleted
                        // effect — otherwise a stale UI row's forgotten Test
                        // toggle keeps forcing this id "active" forever
                        // (harmless on its own since UpdateCustomEffectRequest
                        // requires a matching settings-list entry too, but no
                        // reason to keep the entry around).
                        _customEffectTestSustained.TryRemove(key, out _);
                    }
                }
            }

            if (list == null || list.Count == 0) return;
            for (int i = 0; i < list.Count; i++)
            {
                var effect = list[i];
                if (string.IsNullOrEmpty(effect.Id)) continue;
                _customEffectStates.TryGetValue(effect.Id, out var st);
                UpdateCustomEffectRequest(effect, ref st);
                ProcessCustomEffect(ref st);
                _customEffectStates[effect.Id] = st;
            }
        }

        /// <summary>
        /// Compute one custom effect's intensity/frequency request for this
        /// tick. <see cref="MBoosterCustomEffect.Formula"/> is evaluated live
        /// every tick (not cached) via the injected formula evaluator, so
        /// editing the formula text is felt immediately. Two modes:
        /// <see cref="MBoosterCustomEffect.ThresholdEnabled"/> true = pulse
        /// trigger (fixed Intensity while Formula's value clears Threshold,
        /// like Lockup/Threshold); false = continuous proportional (Formula's
        /// value, clamped 0..1, directly scales Intensity, like Engine). The
        /// sustained Test toggle bypasses Enabled/Formula/Threshold entirely
        /// and runs continuously at the live Frequency/Intensity sliders —
        /// same substitution Engine's own test toggle uses (there's no live
        /// signal to preview a user's arbitrary formula against outside
        /// whatever it's actually wired to).
        /// </summary>
        private void UpdateCustomEffectRequest(MBoosterCustomEffect effect, ref EffectState st)
        {
            if (effect == null)
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }

            double freqHz = effect.FrequencyHz;
            if (freqHz < MBoosterUiConstants.CustomEffectFreqMinHz) freqHz = MBoosterUiConstants.CustomEffectFreqMinHz;
            if (freqHz > MBoosterUiConstants.CustomEffectFreqMaxHz) freqHz = MBoosterUiConstants.CustomEffectFreqMaxHz;
            double scale = Clamp01(effect.IntensityPct / 100.0) * CustomEffectScaleMax;

            if (_customEffectTestSustained.ContainsKey(effect.Id))
            {
                st.IntensityRequest = scale;
                st.FreqHz = freqHz;
                return;
            }

            if (!effect.Enabled || string.IsNullOrWhiteSpace(effect.Formula))
            {
                st.IntensityRequest = 0;
                st.FreqHz = 0;
                return;
            }

            double raw = _customEffectFormulaEvaluator(effect.Formula);
            st.IntensityRequest = effect.ThresholdEnabled
                ? (raw >= effect.Threshold ? scale : 0.0)
                : Clamp01(raw) * scale;
            st.FreqHz = freqHz;
        }

        /// <summary>
        /// Activation-edge + frame-emission path for one custom effect —
        /// mirrors <see cref="ProcessEffect"/>, but since there is no
        /// protocol-verified wire effect type for arbitrary user content,
        /// every custom effect is transmitted using the already-verified
        /// Engine (effect type 4) frame shape/ParamK and Engine's plain sine
        /// waveform (<see cref="MBoosterEffectSynthesizer.SynthesizeEngine"/>).
        /// This means a custom effect competes with the real Engine effect
        /// (and any other simultaneously-active custom effect) for that one
        /// wire slot — see the ordering note at this method's call site in
        /// <see cref="Tick"/>.
        /// </summary>
        private void ProcessCustomEffect(ref EffectState st) =>
            ProcessEffect(MBoosterEffectId.Engine, ref st,
                s => MBoosterEffectSynthesizer.SynthesizeEngine(s.IntensityRequest, s.PhaseRad));

        /// <summary>
        /// Activation-edge + frame-emission path for Traction Control —
        /// mirrors <see cref="ProcessEffect"/>'s ABS handling (same
        /// oscillating-pulse waveform via
        /// <see cref="MBoosterEffectSynthesizer.SynthesizeTractionControl"/>),
        /// but since there is no protocol-verified wire effect type for it
        /// (unlike ABS's confirmed type 1), it's transmitted using the
        /// already-verified Engine (effect type 4) frame shape/ParamK —
        /// same reuse <see cref="ProcessCustomEffect"/> makes. This means
        /// Traction Control competes with the real Engine effect and any
        /// active custom effects for that one wire slot — see the ordering
        /// note at this method's call site in <see cref="Tick"/>.
        /// </summary>
        private void ProcessTractionControlEffect(ref EffectState st) =>
            ProcessEffect(MBoosterEffectId.Engine, ref st,
                s => MBoosterEffectSynthesizer.SynthesizeTractionControl(s.IntensityRequest, s.PhaseRad, s.SmoothnessRequest01));

        /// <summary>
        /// Activation-edge + frame-emission path for Wheel Spin — identical
        /// structure to <see cref="ProcessTractionControlEffect"/> (same
        /// Engine-wire-slot reuse rationale; no verified wire effect type of
        /// its own), just using
        /// <see cref="MBoosterEffectSynthesizer.SynthesizeWheelSpin"/> for
        /// the waveform. Competes with the real Engine effect and any
        /// active Custom Effects/Traction Control for that one wire slot —
        /// see the ordering note at this method's call site in
        /// <see cref="Tick"/>.
        /// </summary>
        private void ProcessWheelSpinEffect(ref EffectState st) =>
            ProcessEffect(MBoosterEffectId.Engine, ref st,
                s => MBoosterEffectSynthesizer.SynthesizeWheelSpin(s.IntensityRequest, s.PhaseRad, s.SmoothnessRequest01));

        /// <summary>
        /// Activation-edge + frame-emission path for Gear Shift — same
        /// Engine-wire-slot reuse rationale as
        /// <see cref="ProcessTractionControlEffect"/>/
        /// <see cref="ProcessWheelSpinEffect"/>, but the deactivation edge
        /// here is reached by <see cref="UpdateGearShiftRequest"/>'s own
        /// pulse-duration timeout rather than a telemetry gate going false
        /// (the shift counter is consumed the moment the pulse starts). Uses
        /// <see cref="MBoosterEffectSynthesizer.SynthesizeGearShift"/> for
        /// the waveform — a short oscillating burst that decays to silence
        /// over <see cref="GearShiftPulseDurationSec"/>.
        /// </summary>
        private void ProcessGearShiftEffect(ref EffectState st) =>
            ProcessEffect(MBoosterEffectId.Engine, ref st,
                s => MBoosterEffectSynthesizer.SynthesizeGearShift(s.IntensityRequest, s.PhaseRad, s.ElapsedSec, GearShiftPulseDurationSec));

        /// <summary>
        /// Activation-edge + frame-emission path for Bite Point (Clutch-
        /// only) — same Engine-wire-slot reuse rationale as Traction
        /// Control/Wheel Spin/Gear Shift (no verified wire effect type of
        /// its own), using <see cref="MBoosterEffectSynthesizer.SynthesizeBitePoint"/>
        /// for the waveform. Competes with the real Engine effect and any
        /// active Custom Effects/Traction Control/Wheel Spin/Gear Shift for
        /// that one wire slot — see the ordering note at this method's call
        /// site in Tick().
        /// </summary>
        private void ProcessBitePointEffect(ref EffectState st) =>
            ProcessEffect(MBoosterEffectId.Engine, ref st,
                s => MBoosterEffectSynthesizer.SynthesizeBitePoint(s.IntensityRequest, s.PulsePhaseRad, s.SmoothnessRequest01));

        // ===== Helpers ====================================================

        /// <summary>
        /// <see cref="EffectReferenceTravelMm"/> ÷ the travel span unit
        /// <paramref name="dev"/> holds — its read-back / write echo (Brake
        /// Fade's included), else this pedal's profile value; 1 while either
        /// end is unknown. G-Force is absolute mm and doesn't use it.
        /// </summary>
        private double TravelGain(byte dev, IMBoosterPedalConfig? cfg)
        {
            double start = TravelMm(dev, "mbooster-brake-travel-start", cfg?.TravelStartMm ?? -1);
            double end = TravelMm(dev, "mbooster-brake-travel-end", cfg?.TravelEndMm ?? -1);
            return TravelSpanGain(start, end);
        }

        /// <summary>Rescale Effects' gain for a Start–End span in screw mm; 1
        /// while either end is unknown (&lt; 0).</summary>
        internal static double TravelSpanGain(double startMm, double endMm)
        {
            if (startMm < 0 || endMm < 0 || !(endMm > startMm)) return 1.0;
            return EffectReferenceTravelMm / Math.Max(MBoosterUiConstants.TravelMinGapMm, endMm - startMm);
        }

        private double TravelMm(byte dev, string register, float configured)
        {
            int raw = _device.OutputRegisterValue(dev, register);
            return raw >= 0 ? MozaMBoosterProtocol.DecodeTravelMm(raw) : configured;
        }

        /// <summary>
        /// Live brake reading for test pulses. Prefers <c>snap.Brake</c> (the
        /// game-telemetry source SimHub publishes) and rises to the mBooster's
        /// own HID pedal position when its role is Brake — so the user can feel
        /// brake-modulated test pulses even with no game running.
        /// </summary>
        private double EffectiveBrake(MBoosterRole role, in MBoosterTelemetrySnapshot snap)
        {
            double b = Clamp01(snap.Brake);
            if (role == MBoosterRole.Brake)
            {
                double hid = Clamp01(PedalHid());
                if (hid > b) b = hid;
            }
            return b;
        }

        /// <summary>
        /// This pedal's own press (0..1), role-agnostic — the game's value for
        /// whichever role this pedal holds, raised by its own HID position.
        /// Drives the sustained Test toggles: a test has to respond to the
        /// pedal the motor is actually in. The snapshot carries no clutch
        /// channel, so a Clutch-role pedal tests on its HID alone.
        /// </summary>
        private double EffectiveOwnPress(MBoosterRole role, in MBoosterTelemetrySnapshot snap)
        {
            double game = role == MBoosterRole.Throttle ? snap.Throttle
                        : role == MBoosterRole.Brake ? snap.Brake
                        : 0.0;
            double v = Clamp01(game);
            double hid = Clamp01(PedalHid());
            return hid > v ? hid : v;
        }

        private static double Clamp01(double v)
        {
            if (double.IsNaN(v)) return 0;
            if (v < 0) return 0;
            if (v > 1) return 1;
            return v;
        }
    }
}
