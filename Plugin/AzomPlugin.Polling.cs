using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using System.Windows.Media;
using GameReaderCommon;
using SimHub.Plugins;
using Azom.Devices;
using Azom.Devices.StalksTruckSim;
using Azom.Hardware;
using Azom.Protocol;
using Azom.Resources;
using Azom.Settings;
using Azom.Telemetry;
using Azom.Telemetry.Dashboard;
using Azom.Telemetry.Era;
using Azom.Telemetry.Frames;
using Azom.Telemetry.TileServer;
using Azom.UI.UpdateCheck;
using Timer = System.Timers.Timer;

namespace Azom
{
    public partial class AzomPlugin
    {

        // Background-responsiveness reconcile. Idempotent + thread-safe, so it is driven
        // from DataUpdate (responsive raise), PollStatus (release backstop for when
        // DataUpdate goes quiet on game exit), and the UI FFB-Lag-Fix toggle handler.
        //
        //  - EcoQoS execution-speed opt-out: ON only while a game is active (and a device
        //    is connected), so mid-game control writes (e.g. RSF steering lock over UDP)
        //    reach AND engage the base while SimHub is the background app. PitHouse does
        //    the same — without it the base only adopts the change on alt-tab, when the
        //    foreground lifts the Windows background throttle. Scoped to gameplay so we
        //    never hold the process un-throttled while sitting idle on the desktop.
        //  - 1 ms timer (kept honoured in the background): during active gameplay — the
        //    legacy "FFB Lag Fix" (e.g. Forza/FH6 half-fps), now always-on when it matters.
        internal void ApplyResponsivenessState()
        {
            var mgr = _responsiveness;
            if (mgr == null) return;
            bool wanted = !IsShuttingDown && _data != null && _data.IsConnected && IsGameActive;
            mgr.SetExecutionThrottleOptOut(wanted);
            mgr.SetTimerResolution(wanted);
        }

        /// <summary>Hold the 1 ms timer outside gameplay (e.g. dashboard-upload
        /// frame pacing). Null when the manager isn't up; dispose to release.</summary>
        internal IDisposable? AcquireTimerResolutionHold() => _responsiveness?.AcquireTimerResolution();

        // SimHub's LED brightness can churn at startup (day/night brightness-mode settling
        // as the profile loads), and a slider drag passes through every value on the way;
        // writing each to the flash-backed registers flickered the LEDs and wore the
        // param store. Commit a value only after it has held steady this many 250 ms
        // ticks (~0.75 s) — absorbs both, while still landing on the final value since
        // this timer always ticks.
        private const int LedBrightnessSettleTicks = 3;

        /// <summary>Settle and write SimHub's LED brightness for the wheel and the wheelbase
        /// ambient strips. 250 ms poll timer.</summary>
        private void TickLedBrightness()
        {
            int generation = Volatile.Read(ref s_ledBriGeneration);
            if (generation != _ledBriGenerationSeen)
            {
                _ledBriGenerationSeen = generation;
                for (int z = 0; z < _ledBriApplied.Length; z++) _ledBriApplied[z] = -1;
            }
            TickWheelLedBrightness();
            TickBaseAmbientBrightness();
        }

        /// <summary>
        /// <see cref="TickWheelLedBrightness"/> for the wheelbase ambient strips, whose one
        /// register dims the live frames and the idle and sleep effects alike. Published by
        /// the base's LED driver (<see cref="BaseAmbientLiveBrightness"/>).
        /// </summary>
        private void TickBaseAmbientBrightness()
        {
            const int zone = 3;
            int value = SettleLedBrightness(zone, BaseAmbientLiveBrightness);
            if (value < 0) return;
            if (_hardwareApplier?.ApplyBaseAmbientBrightness(value, assert: _ledBriApplied[zone] < 0) == true)
                _ledBriApplied[zone] = value;
        }

        /// <summary>The base is gone: drop its LED brightness so the next one is set from
        /// SimHub's values for its own device, not this one's.</summary>
        private void ResetBaseAmbientBrightness()
        {
            BaseAmbientLiveBrightness = BaseAmbientAppliedBrightness = -1;
            RearmWheelLedBrightness();
        }

        /// <summary>
        /// Write SimHub's wheel LED brightness to the firmware registers, ticked from the
        /// steady 250 ms poll timer. The active wheel's LED driver publishes the live
        /// per-zone values (<see cref="WheelLedBrightnessRpm"/> and siblings); each zone
        /// is settled here and handed to
        /// <see cref="HardwareApplier.ApplyWheelLedZoneBrightness"/>. This runs here, not
        /// on Display()/DataUpdate, because both go quiet at idle (#113): the value would
        /// then lag a whole gesture behind the slider, or never be applied at a connect
        /// with no game running. A zone's first value since the wheel (re)connected, a
        /// profile apply (<see cref="RearmWheelLedBrightness"/>) or a plugin reload is an
        /// assertion, held back wherever an apply's write would be; later ones are slider
        /// moves.
        /// </summary>
        private void TickWheelLedBrightness()
        {
            var conn = _connection;   // nulled by CleanupPartialInit
            if (conn == null || !conn.IsConnected) return;

            int rpm  = SettleLedBrightness(0, WheelLedBrightnessRpm);
            int btn  = SettleLedBrightness(1, WheelLedBrightnessButtons);
            int knob = SettleLedBrightness(2, WheelLedBrightnessKnob);
            if (rpm < 0 && btn < 0 && knob < 0) return;

            var hw = _hardwareApplier;
            if (hw == null) return;
            bool aRpm = _ledBriApplied[0] < 0, aBtn = _ledBriApplied[1] < 0, aKnob = _ledBriApplied[2] < 0;
            if (!hw.ApplyWheelLedZoneBrightness(aRpm ? rpm : -1, aBtn ? btn : -1, aKnob ? knob : -1, assert: true))
                return;   // wheel not identified yet — retry next tick
            hw.ApplyWheelLedZoneBrightness(aRpm ? -1 : rpm, aBtn ? -1 : btn, aKnob ? -1 : knob, assert: false);

            if (rpm >= 0) _ledBriApplied[0] = rpm;
            if (btn >= 0) _ledBriApplied[1] = btn;
            if (knob >= 0) _ledBriApplied[2] = knob;
        }

        /// <summary>Zone <paramref name="zone"/>'s settled value when it differs from the
        /// last one applied, else -1.</summary>
        private int SettleLedBrightness(int zone, int live)
        {
            if (live != _ledBriCandidate[zone])
            {
                _ledBriCandidate[zone] = live;
                _ledBriStableTicks[zone] = 0;
                return -1;
            }
            if (live < 0) return -1;
            if (_ledBriStableTicks[zone] < LedBrightnessSettleTicks)
            {
                _ledBriStableTicks[zone]++;
                return -1;
            }
            return live != _ledBriApplied[zone] ? live : -1;
        }

        /// <summary>Have the poll timer re-assert SimHub's LED brightness: a wheel
        /// (re)detection, profile apply or newly answering LED group writes what differs.
        /// Any thread.</summary>
        internal void RearmWheelLedBrightness() => Interlocked.Increment(ref s_ledBriGeneration);

        /// <summary>The rim is gone: drop its LED brightness so the next one is set from
        /// SimHub's values for its own device, not this one's.</summary>
        private void ResetWheelLedBrightness()
        {
            WheelLedBrightnessRpm = WheelLedBrightnessButtons = WheelLedBrightnessKnob = -1;
            WheelLedAppliedBrightnessRpm = WheelLedAppliedBrightnessButtons = WheelLedAppliedBrightnessKnob = -1;
            // ES rims may never report a UID, which is what clears the cfg cache on a swap.
            _hardwareApplier?.ForgetWheelCfg("wheel-old-rpm-brightness");
            RearmWheelLedBrightness();
        }

        private void ReconnectTick()
        {
            if (!_connection.IsConnected)
                _connectionCoordinator?.TryConnect();
            else
            {
                // Primary already latched. Two complementary self-heals:
                //  1. base→hub: the base has no wheel but one answered on
                //     the hub (broken base) → run the wheel pipeline over
                //     the hub. Runs FIRST and sets _wheellessBasePort so (2)
                //     can't immediately undo it.
                //  2. hub→base: the primary grabbed a hub before the
                //     wheelbase enumerated (wrong latch order) → hand it
                //     back to the base. Runs before TryConnectHub so the
                //     freed hub port is claimed by the hub manager this tick.
                _connectionCoordinator?.MigratePrimaryToHubIfNeeded();
                _connectionCoordinator?.MigratePrimaryToWheelbaseIfNeeded();
            }
            // Dedicated lanes run only against an authoritative device source —
            // the Windows registry, or Linux sysfs under Wine/Proton. Without one
            // each lane would fall back to a blind sweep of every wine COM
            // symlink, which locks up SimHub and opens other vendors' hardware.
            // (This used to test the registry alone, which is always empty on
            // Wine — it silently disabled every lane below on Linux.)
            bool deviceSourceLive =
                Protocol.MozaPortDiscovery.Instance.IsAuthoritative;
            if (deviceSourceLive && _settings.Ab9DetectionEnabled && !_ab9Manager.IsConnected)
                _connectionCoordinator?.TryConnectAb9();

            // Standalone-USB CM2 on its own port (0x0025) — same gate.
            if (deviceSourceLive && !_dashboardManager.IsConnected)
                _connectionCoordinator?.TryConnectDashboard();

            // Universal Hub on its own port (0x0020) — enumeration-only, same
            // gate. The hub-only case is handled by the primary
            // (BaseAndHub) connection; this dedicated connection only takes
            // a hub the primary didn't claim (i.e. a base is the primary),
            // and no-ops when the hub port is already held by the primary.
            if (deviceSourceLive && !_hubManager.IsConnected)
                _connectionCoordinator?.TryConnectHub();

            // Dedicated base-aux pipe — ONLY after a DELIBERATE base→hub
            // migration (broken base), identified by the _wheellessBasePort
            // latch. Must NOT gate on PrimaryBoundToHub alone: the primary
            // can be TRANSIENTLY on the hub during wrong-latch-order cold
            // start (hub enumerated before the base). If base-aux grabbed
            // the base then, it would hold the port and permanently block
            // MigratePrimaryToWheelbaseIfNeeded from reclaiming it — leaving
            // the primary stuck on the hub (wheel still works via the hub,
            // but the port is mislabeled "Wheelbase"). The latch is set only
            // by a real migration, so a transient hub latch never trips it.
            if (deviceSourceLive && _connectionCoordinator?.WheellessBasePort != null && !_baseManager.IsConnected)
                _connectionCoordinator?.TryConnectBase();

            // Motion controller on its own port (0x2000) — same gate.
            if (deviceSourceLive)
            {
                try { TryConnectMotion(); }
                catch (Exception ex) { MozaLog.Debug($"[AZOM/Motion] Connect: {ex.Message}"); }
            }

            // Slice I: reconnect-timer mBooster Refresh re-enabled.
            try { _mboosterRegistry?.Refresh(); }
            catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] Refresh: {ex.Message}"); }
            try { ServiceMBoosterLoadCells(); }
            catch (Exception ex) { MozaLog.Warn($"[AZOM/mBooster] Load cell service: {ex.Message}"); }
            // Routed-mBooster identity probes that lost their reply get a
            // re-burst on the same cadence (capped — see the method).
            try { NudgeRoutedMBoosterProbes(); }
            catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] Routed probe nudge: {ex.Message}"); }

            // Pedal-haptics: a lane per connected pipe, then resolve outstanding
            // probes, retire dead lanes and probe one new candidate port. Both
            // calls are idempotent, so this simply re-runs every tick.
            try { EnsureRoutedPedalHapticsLane(); }
            catch (Exception ex) { MozaLog.Debug($"[AZOM/PedalHaptics] Routed lane: {ex.Message}"); }
            try { _pedalHapticsRegistry?.Refresh(); }
            catch (Exception ex) { MozaLog.Debug($"[AZOM/PedalHaptics] Refresh: {ex.Message}"); }

            // Standalone pedals/handbrake on their own ports (enumeration-
            // only, same device-source gate as the other dedicated lanes).
            if (deviceSourceLive)
            {
                try { _peripheralRegistry?.Refresh(); }
                catch (Exception ex) { MozaLog.Debug($"[AZOM] Standalone peripheral refresh: {ex.Message}"); }
            }
        }

        // Background feed for the Base-tab temperature graph's rolling history and
        // the thermal-limit monitor —
        // fires on _tempHistoryTimer regardless of whether the settings panel is
        // open. Cheap: reads three volatile ints + one bool into a ring buffer.
        private void SampleTemperatureHistory(object sender, ElapsedEventArgs e)
        {
            if (IsShuttingDown) return;
            var data = _data;
            if (data == null) return;
            try { _tempHistory.Record(data.McuTemp, data.MosfetTemp, data.MotorTemp, data.IsBaseConnected); }
            catch (Exception ex) { MozaLog.Warn($"[AZOM] Temp-history sample failed: {ex.Message}"); }

            bool wasAtLimit = s_thermalLimit.AtLimit;
            s_thermalLimit.Update(data.MotorTemp, data.TempStrategy, data.IsBaseConnected, s_thermalClock.ElapsedMilliseconds);
            if (s_thermalLimit.AtLimit != wasAtLimit)
                MozaLog.Info($"[AZOM] Motor {(wasAtLimit ? "left" : "at")} thermal limit: " +
                             $"{data.MotorTemp / 100.0:F1} °C, performance output {data.TempStrategy}");
        }

        // Background feed for the Base-tab bandwidth graph, on _tempHistoryTimer.
        // Two counter reads; the rate is the delta since the previous tick.
        private void SampleBandwidthHistory(object sender, ElapsedEventArgs e)
        {
            if (IsShuttingDown) return;
            try
            {
                var traffic = global::Azom.Diagnostics.SerialTrafficCapture.Instance;
                _bandwidthHistory.Record(traffic.TotalRxBytes, traffic.TotalTxBytes);
            }
            catch (Exception ex) { MozaLog.Warn($"[AZOM] Bandwidth-history sample failed: {ex.Message}"); }
        }

        // Background feed for the Status-tab per-device traffic graphs, on _tempHistoryTimer.
        private void SampleDeviceTrafficHistory(object sender, ElapsedEventArgs e)
        {
            if (IsShuttingDown) return;
            try { _deviceTrafficHistory.Sample(); }
            catch (Exception ex) { MozaLog.Warn($"[AZOM] Device-traffic sample failed: {ex.Message}"); }
        }

        private const int LiveTorqueReplyTimeoutMs = 150;

        // Reads the live-torque register at Settings.LiveTorquePollIntervalMs: one
        // 8-byte read + 8-byte reply per tick, each way ~40 B/s at 200 ms and
        // ~400 B/s at 20 ms of the 11520 B/s ceiling.
        private void PollLiveTorque(object sender, ElapsedEventArgs e)
        {
            if (IsShuttingDown) return;
            try
            {
                // Followed here rather than pushed by the slider, so a settings reset
                // is picked up too.
                int interval = Math.Max(LiveTorquePollMinMs,
                    Math.Min(LiveTorquePollMaxMs, _settings.LiveTorquePollIntervalMs));
                if ((int)_torquePollTimer.Interval != interval) _torquePollTimer.Interval = interval;

                var data = _data;
                if (data == null || !data.IsBaseConnected) return;

                // One read in flight: a busy pipe slows the poll instead of queueing
                // reads ahead of settings writes. A reply is given up on after
                // LiveTorqueReplyTimeoutMs, short of the default interval so timer
                // jitter can't skip a poll there.
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                int replies = data.LiveTorqueReplies;
                if (replies == _torqueRepliesAtPoll
                    && now - _torquePollSentAt < System.Diagnostics.Stopwatch.Frequency * LiveTorqueReplyTimeoutMs / 1000)
                    return;

                // Route to whichever pipe owns the base, the same way
                // HardwareApplier.BaseManager does: after a base→hub migration the
                // primary is hub-bound and a read sent there never reaches the base.
                var dm = DetectionState.BaseOwner ?? _deviceManager;
                // Untracked: a dropped reply costs one sample, where a tracked
                // read re-registered at this rate would stack retransmits on its
                // own backoff.
                if (dm?.ReadSettingUntracked("base-live-torque") != true) return;
                _torqueRepliesAtPoll = replies;
                _torquePollSentAt = now;
            }
            catch (Exception ex) { MozaLog.Warn($"[AZOM] Live-torque poll failed: {ex.Message}"); }
        }

        // Background feed for the Base-tab torque graph's history ring, on
        // _torqueHistoryTimer. No wire traffic; see PollLiveTorque.
        private void SampleTorqueHistory(object sender, ElapsedEventArgs e)
        {
            if (IsShuttingDown) return;
            var data = _data;
            if (data == null) return;

            try { _torqueHistory.Record(data.IsBaseConnected ? data.TakeLiveTorqueWindowPeakNm() : 0.0); }
            catch (Exception ex) { MozaLog.Warn($"[AZOM] Torque-history sample failed: {ex.Message}"); }
        }

        // Attempts spent on the base-fw-version retry burst before giving up.
        // ~5 × the 5 s poll interval ≈ 25 s past base detect, at three small
        // frames per round — enough to ride out a busy cold-start, cheap enough
        // that a genuinely mute base costs 15 frames total and then goes quiet.
        private const int BaseFwVersionProbeRetryLimit = 5;

        /// <summary>
        /// Re-ask for the numeric base firmware while it is still unknown. The
        /// detect-time burst in <see cref="DeviceProber.SendBaseFwVersionProbes"/>
        /// rides the <c>BaseAmbientProbed</c> latch and fires exactly once, so a
        /// base that drops all three replies would leave
        /// <see cref="MozaData.BaseSupportsLfe"/> false — no LFE effects, no LFE
        /// haptics device, no 10-band EQ — for the whole session with nothing
        /// re-asking. Bundle 65HZBQJT is that failure on an R12.
        /// </summary>
        private void TickBaseFwVersionRetry()
        {
            if (!DetectionState.BaseDetected) return;
            // The poll timer starts before Init finishes wiring _data/_deviceProber.
            var data = _data;
            if (data == null || data.BaseFwVersion != 0) return;
            if (DetectionState.BaseFwVersionProbeRetries >= BaseFwVersionProbeRetryLimit) return;
            // Ask on whichever pipe detected the base (primary normally, base-aux
            // after a base→hub migration) — HardwareApplier routes base writes the
            // same way.
            var owner = DetectionState.BaseOwner ?? _deviceManager;
            if (owner == null || !owner.IsConnected) return;

            int attempt = Interlocked.Increment(ref DetectionState.BaseFwVersionProbeRetries);
            _deviceProber?.SendBaseFwVersionProbes(owner);
            MozaLog.Debug(
                $"[AZOM] Base firmware still unknown — re-probing " +
                $"({attempt}/{BaseFwVersionProbeRetryLimit})");
            if (attempt >= BaseFwVersionProbeRetryLimit)
                MozaLog.Info(
                    "[AZOM] Base firmware unanswered after " +
                    $"{BaseFwVersionProbeRetryLimit} retries — LFE effects and the " +
                    "10-band EQ stay disabled (needs >= 1.2.10.10)");
        }

        private int _lastLoggedTorqueBoost = MozaData.TorqueBoostUnread;

        /// <summary>
        /// Re-read the torque-boost flag every tick on a base that carries it, so an
        /// unlock done in PitHouse mid-session reaches the rated torque without a
        /// restart. PitHouse polls the same register every 4–30 s.
        /// </summary>
        private void TickTorqueBoostPoll()
        {
            if (!DetectionState.BaseDetected) return;
            var data = _data;
            if (data == null || !data.BaseSupportsTorqueBoost) return;
            var owner = DetectionState.BaseOwner ?? _deviceManager;
            if (owner == null || !owner.IsConnected) return;

            int boost = data.BaseTorqueBoost;
            if (boost != _lastLoggedTorqueBoost && boost != MozaData.TorqueBoostUnread)
            {
                _lastLoggedTorqueBoost = boost;
                MozaLog.Info($"[AZOM] Base torque boost: {(boost == 1 ? "unlocked" : "stock")} " +
                    $"(rated {data.BaseRatedNm:0.#} Nm)");
            }

            // Untracked: the next tick re-asks.
            owner.ReadSettingUntracked("base-torque-boost");
        }

        /// <summary>
        /// One-shot apply+read of the FFB style register once the base is known to
        /// carry it. Support needs the firmware, model and hardware-code replies,
        /// which arrive in no fixed order, so it is resolved here rather than in a
        /// single reply handler. Old or non-Ultra bases never see cmd 0x36.
        /// </summary>
        private void TickBaseFfbStyleProbe()
        {
            if (!DetectionState.BaseDetected || DetectionState.BaseFfbStyleProbed) return;
            var data = _data;
            if (data == null || !data.BaseSupportsFfbStyle) return;
            var owner = DetectionState.BaseOwner ?? _deviceManager;
            if (owner == null || !owner.IsConnected) return;

            DetectionState.BaseFfbStyleProbed = true;
            // The base's own value before the first write; the read after shows the profile's.
            if (_deviceProfiles?.OwnBaseValueMissing(BaseSettingTable.FfbStyle) == true) owner.ReadSetting("base-ffb-style");
            _hardwareApplier?.ApplyBaseToHardware();
            owner.ReadSetting("base-ffb-style");
        }

        // Same budget as the base: ~25 s past wheel detect, one frame per round.
        private const int WheelFwVersionProbeRetryLimit = 5;

        /// <summary>
        /// Re-ask for the wheel firmware while it is still unknown. The detect-time
        /// identity cascade fires once and its group-0x04 reply is sometimes dropped,
        /// leaving the wheel device page on "unknown" for the session.
        /// New-protocol wheels only: an ES locks id 0x13, where group 0x04 answers
        /// as the base. FSR1 answers no identity read, and each miss is a
        /// param-store failure on that wheel.
        /// </summary>
        private void TickWheelFwVersionRetry()
        {
            if (!DetectionState.NewWheelDetected || IsFsr1DisplayWheel) return;
            var data = _data;
            if (data == null || data.WheelDeviceType.Length >= 4) return;
            // Model name arrives with the detect cascade; until then FSR1 can't be ruled out.
            if (string.IsNullOrEmpty(data.WheelModelName)) return;
            if (data.WheelFwVersionProbeRetries >= WheelFwVersionProbeRetryLimit) return;
            var dm = _deviceManager;
            if (dm == null || !dm.IsConnected) return;

            int attempt = Interlocked.Increment(ref data.WheelFwVersionProbeRetries);
            dm.SendWheelFwVersionProbe();
            MozaLog.Debug(
                $"[AZOM] Wheel firmware still unknown — re-probing " +
                $"({attempt}/{WheelFwVersionProbeRetryLimit})");
        }

        private int _pollTickInProgress;
        private int _retryTickInProgress;
        private int _ledKeepaliveTickInProgress;

        /// <summary>
        /// Re-feed the wheel, dash and base ambient LED frames so the firmware keeps
        /// rendering them. Runs on its own timer because SimHub's <c>Display()</c>
        /// callback is not a cadence we control: when its LED pipeline stalls the re-feed
        /// used to stall with it, the firmware dropped host LED ownership ~1 s later, and
        /// the wheel fell back to its stored idle effect however long the user's keepalive
        /// timeout was set (bundle 2X7HPMMS — an 8 s stall mid-race against a 100 s setting).
        ///
        /// <para>Each driver applies its own hold gates and pacing, so this is a cheap
        /// fall-through on most ticks.</para>
        /// </summary>
        private void TickLedKeepalive()
        {
            // Wheel, dash rim, base ambient strips, FCS button LEDs; each driver guards its own.
            Devices.Led.LedDriverBase.TickKeepaliveAll();
        }

        // Display-UID re-asks this wheel session; 12 × 5 s ≈ a tracked read's 60 s sunset.
        private int _displayUidProbeTries;
        private const int DisplayUidProbeMaxTries = 12;

        private void PollStatus(object sender, ElapsedEventArgs e)
        {
            if (IsShuttingDown) return;
            // AutoReset timer: a slow tick (Disconnect() joins its I/O threads,
            // EnsureCm2Pipeline starts/stops a sender) must not overlap the next
            // one — the miss counter and model-recheck tick are per-tick state.
            if (System.Threading.Interlocked.CompareExchange(ref _pollTickInProgress, 1, 0) != 0) return;
            // System.Timers.Timer swallows exceptions silently — without this
            // wrapper a deterministic throw halts the whole 5 s detection state
            // machine with no log evidence.
            try { PollStatusCore(); }
            catch (Exception ex) { MozaLog.Warn($"[AZOM] PollStatus tick failed: {ex}"); }
            finally { System.Threading.Interlocked.Exchange(ref _pollTickInProgress, 0); }
        }

        private void PollStatusCore()
        {
            // Responsiveness backstop: SimHub stops calling DataUpdate when a game
            // exits, so the timer raise + EcoQoS opt-out can only be released here once
            // IsGameActive goes false via feed-staleness (~3 s) — within one 5 s poll.
            ApplyResponsivenessState();

            // The dedicated hub pipe is polled independently of the primary
            // (base) connection — a Universal Hub can be present with the base
            // unplugged, or vice versa. No-op when the hub isn't connected.
            _connectionCoordinator?.PollHubPeripherals();
            // Likewise the dedicated base-aux pipe (post base→hub migration) is
            // polled independently for base temps/state. No-op unless connected.
            _connectionCoordinator?.PollBaseAux();

            TickBaseFwVersionRetry();
            TickWheelFwVersionRetry();
            TickTorqueBoostPoll();
            TickBaseFfbStyleProbe();
            _deviceProfiles?.Tick();
            _baseFfbRescale?.Tick();
            _multiDial.Tick();

            // CM2 / dashboard-pipeline reconcile runs REGARDLESS of the wheelbase
            // connection. DECOUPLED: a standalone-USB CM2 is driven by the dedicated
            // _cm2Sender on its own pipe with no wheelbase, so gating these behind the
            // wheelbase guard below would never service it. EnsureCm2Pipeline is the
            // periodic reconcile (start when a CM2 appears, reconfigure, and complete
            // the debounced teardown when the CM2 is gone) — it MUST run on a timer for
            // the teardown dwell to elapse; the event-driven apply/detect callers alone
            // can't advance it. Each call is a no-op / idempotent when nothing changed
            // (the Start gate prevents restart churn; the CM1 discriminator early-returns
            // for a non-bus CM2). For a bus CM2 the wheelbase IS connected so the guard
            // below passes anyway — running them here only adds the USB-only case.
            _dualDisplay?.EnsureCm2Pipeline();
            _dualDisplay?.TickCm2LaneHygiene();
            // Before the profile retries / CM2 re-assert: when the idle dashboard
            // applies it binds first and they find nothing left to switch.
            try { _idleDashboards?.Tick(); }
            catch (Exception ex) { MozaLog.Warn($"[AZOM] Idle dashboard tick failed: {ex.Message}"); }
            _dashboardBindingCoordinator?.TickPendingDashboardRetry();
            _dualDisplay?.TickCm2DashboardReassert();
            _dashboardBindingCoordinator?.TickPendingCm2DashboardRetry();
            _dualDisplay?.TickCm1Discriminator();
            // FSR1 self-heal: _fsr1Driver is per-instance (unlike the persistent
            // tier-def sender) and is only started via the event-driven
            // StartTelemetryIfReady, which a persistent-wire reload skips for an
            // already-known wheel (LastKnownWheelModel still set → DeviceProber
            // first-sight block gated out) — orphaning the group-0x42 push into a
            // dark screen with nothing to restart it. Reconcile it here like the
            // CM2/CM1 drivers above. Idempotent: no-op unless a stopped FSR1.
            _dualDisplay?.StartFsr1DriverIfNeeded();

            // Before the primary-connection gate: the base may be on the base-aux pipe.
            _highSpeedDamping?.Reconcile();

            if (!_connection.IsConnected) return;

            // Auto-standby backstop: enters standby when idle (covers the case
            // where SimHub stops calling DataUpdate with no game running) and
            // re-applies the desired work mode after a base reconnect.
            _standby?.Apply();
            _standby?.VerifyWorkMode();

            // Hot-swap detection: track whether the locked wheel is still responding
            // and periodically verify the model name hasn't changed.
            if (DetectionState.NewWheelDetected || DetectionState.OldWheelDetected)
            {
                if (_deviceManager.WheelRespondedSinceLastPoll)
                {
                    DetectionState.ResetWheelPollMisses();
                }
                else
                {
                    int misses = DetectionState.IncrementWheelPollMisses();
                    if (misses >= WheelMissThreshold)
                    {
                        ResetWheelDetection(
                            $"Wheel on ID {_deviceManager.WheelDeviceId} not responding " +
                            $"({misses} misses) — resetting for hot-swap");
                    }
                }
                _deviceManager.ResetWheelResponseFlag();

                // Active wheel maintenance. The 0x00 presence poll and the 1-byte
                // 0x43 keepalive (below) replicate PitHouse's idle footprint to the
                // locked wheel (0x17, or 0x15 for the original CS on an R21 V2 —
                // herve069). The group-0x0E param poll is deliberately NOT sent: group
                // 0x0E is the param-manager channel (param_manage.c) itself, and
                // poking it on the wheel provokes the Table-8 "Failed to Read
                // Parameter" storm. On the matching R9 + bare-"CS" rig PitHouse
                // never sends 0e→0x17 (verified cs v2(1).pcapng — it polls 0x0E
                // only on the base, 0e12/0e13). Liveness is driven by the 0x00
                // presence ACK plus the locked wheel's continuous unsolicited 0x0E
                // frames (0x71, or 0x51 for a wheel on 0x15).
                _deviceManager.SendPresenceProbe(_deviceManager.WheelPresenceProbeId);

                // 1-byte 0x43 keepalive — sent to new-protocol wheels regardless of
                // display capability. PitHouse sends this exact frame to the
                // screenless R5 (and to 0x14/0x15) and the wheel stays healthy; the
                // documented screenless hazard is the 11-frame display PROBE
                // (SendDisplayProbe), NOT this keepalive. FSR1 streams its own via
                // Fsr1DisplayDriver, so exclude it to avoid a double-send. Old ES
                // wheels (id 0x13) are excluded — PitHouse never keepalives them.
                if (DetectionState.NewWheelDetected && !IsFsr1DisplayWheel)
                    _deviceManager.SendWheelKeepalive();

                // Param-storm self-protection: while the wheel is actively logging
                // "Failed to Read/Write Parameter", every identity/config read we add
                // is another failure for a param manager that is already drowning —
                // the documented CS-wheel hazard (wheel-0x17.md § Table 8 storm), and
                // the FSR1 wedge signature (2026-08 bundles: identity reads unanswered,
                // failures advancing table-by-table while we re-polled ~1 Hz). Suspend
                // identity rechecks + hot-swap ID probes until the storm clears; the
                // 0x00 presence poll and 0x43 keepalive above stay on (PitHouse parity,
                // and OnPresenceProbeAck/unsolicited 0x0E logs keep liveness alive).
                bool paramStorm = _firmwareDebugLog.ParamStormActive;
                if (paramStorm && !_paramStormLogged)
                {
                    _paramStormLogged = true;
                    MozaLog.Warn("[AZOM] Wheel param-store storm detected — suspending identity/config "
                        + "rechecks while it persists (wheel may need a power-cycle to recover).");
                }
                else if (!paramStorm && _paramStormLogged)
                {
                    _paramStormLogged = false;
                    MozaLog.Info("[AZOM] Wheel param-store storm cleared — resuming identity rechecks.");
                }

                // Model still unresolved past the first tick: a wheel that answers its
                // MCU UID but not the model name (faulted original CS) takes the model
                // it last reported; see TryRestoreWheelModelFromUid.
                if (DetectionState.NewWheelDetected && WheelModelInfo == null)
                    _deviceProber?.TryRestoreWheelModelFromUid();

                // wheel-model-name recheck: triggers initial identity resolution
                // and hot-swap model-change detection. Every tick while unresolved
                // (fast identity, as before); once resolved the presence ACK is the
                // heartbeat so we recheck only every WheelModelRecheckInterval ticks
                // (kept below WheelMissThreshold so the response still resets the
                // miss counter even if 0x00/0x0e fall silent).
                // FSR1: once identity has resolved, STOP re-polling it. This firmware
                // never answers the model-name read again after initial detection
                // (documented above at MarkWheelAlive) — every recheck is a guaranteed
                // unanswered identity read, i.e. one more param-manager read failure,
                // ~1/s forever (2026-08 wedge bundles: 60 unanswered 07/01 reads per
                // minute). Liveness for this wheel comes from the presence ACK and its
                // continuous unsolicited 0x0E logs; a genuine unplug still trips the
                // miss watchdog, and a rim swap re-resolves identity on re-detect.
                bool fsr1IdentitySettled = IsFsr1DisplayWheel && WheelModelInfo != null;
                // Original CS: once per connect, like Pit House (herve069). Settled
                // once this instance has issued the wheel's reads, so a plugin reload
                // still gets the one reply that triggers RereadWheelAfterReload.
                bool legacyCsIdentitySettled = DetectionState.NewWheelDetected
                    && WheelModelInfo?.LegacyParamStore == true
                    && _deviceProber?.WheelReadsIssued == true;
                if (!paramStorm && !fsr1IdentitySettled && !legacyCsIdentitySettled
                    && (WheelModelInfo == null
                        || ++_wheelModelRecheckTick >= WheelModelRecheckInterval))
                {
                    _wheelModelRecheckTick = 0;
                    _deviceManager.ReadSetting("wheel-model-name");
                    // ES wheels carry their real model at module id 0x18 (the
                    // locked-id read above returns the base/motor name on ES), so
                    // re-read it on the same cadence — a rim swap to a different
                    // model is then caught by model-name hot-swap. No-op on a non-ES
                    // old wheel (0x18 silent); modern wheels skip this branch.
                    if (DetectionState.OldWheelDetected)
                        _deviceManager.ReadSetting("es-wheel-model-name");
                    // A swap to another rim of the same model keeps the model name;
                    // with wheels told apart by serial, re-read it so the resolver
                    // catches the change. Only from a rim that answered both halves
                    // this session: an unanswered read is a param-store miss.
                    if (_settings?.MultipleWheelsPerModel == true
                        && _data.WheelSerialComplete
                        && WheelIdentity.IsSerial(DetectionState.WheelIdentityKey))
                    {
                        _deviceManager.ReadSetting("wheel-serial-a");
                        _deviceManager.ReadSetting("wheel-serial-b");
                    }
                }

                // Probe other wheel IDs for hot-swap detection.
                // Handles ES → new-protocol case where the base keeps responding
                // on the locked ID (19) so miss counter never fires. Storm-gated:
                // these are identity reads too (see the recheck gate above).
                if (!paramStorm)
                    _deviceManager.ProbeOtherWheelIds();
            }

            // Bridged-dash liveness: any 0x14 reply since the last poll resets the miss
            // counter; DashMissThreshold silent polls drop DashDetected so a dash
            // power-cycle re-runs the MarkDashDetected cascade on re-attach. The 0x14
            // presence poll below keeps a quiet-but-healthy dash (parked lane) answering.
            if (DetectionState.DashDetected && !DashboardUsbConnected)
            {
                if (_deviceManager.DashRespondedSinceLastPoll)
                {
                    DetectionState.ResetDashPollMisses();
                }
                else
                {
                    int misses = DetectionState.IncrementDashPollMisses();
                    if (misses >= DashMissThreshold)
                    {
                        MozaLog.Debug($"[AZOM] Bridged dash at 0x14 not responding ({misses} misses) — clearing dash detection");
                        DetectionState.DashDetected = false;
                        _data.DashDisplay.Clear();
                        DetectionState.ResetDashPollMisses();
                    }
                }
            }
            _deviceManager.ResetDashResponseFlag();

            // Base temps/state are dev-0x13 reads the base main controller answers.
            // A hub-bound primary (post base→hub migration) can't reach the base
            // over the hub — the dedicated base-aux pipe polls them instead (see
            // PollBaseAux). A base-bound primary keeps polling them as before.
            if (!(_connectionCoordinator?.PrimaryBoundToHub ?? false))
                _deviceManager.ReadSettings(StatusPollCommands);

            // Device detection probes — only sent until each device is found.
            if (!DetectionState.NewWheelDetected && !DetectionState.OldWheelDetected)
                _deviceManager.ProbeWheelDetection();
            SendPeripheralPresenceProbes();
            // No hub port-status poll on the wheelbase connection — a Universal Hub
            // is found by the dedicated hub connection on its own port, never by
            // sending hub commands to a device we already know is a wheelbase.

            // Re-probe display sub-device until fully identified — initial probe
            // can race power-up and return only partial identity. Skip for wheels
            // we already know have no display: the probe sends 11 frames on the
            // dashboard session group (0x43 dev=0x17), and screenless wheels
            // (CS V2.1 / KS / GS V2P / TSW / RS V2 / "CS") may interpret those as
            // dashboard-pipeline traffic and stop servicing settings reads.
            // For resolved-but-unknown wheels (Default model, HasDisplay==null)
            // the re-probe still runs so the UI can light the dashboard section.
            //
            // WheelModelInfo MUST be resolved (non-null) before probing: a bare
            // `WheelModelInfo?.HasDisplay != false` reads `null != false` == true
            // when WheelModelInfo is null, so the probe fired during the
            // unresolved window — which ResetWheelDetection re-opens every time it
            // nulls WheelModelInfo. On a screenless CS V2 that intermittently
            // misses the model-name poll, the model never re-resolves, the probe
            // re-fires each PollStatus tick, and its 0x43 burst drives the wheel
            // into the Table-8 read-fail storm that makes it miss the next poll —
            // a self-sustaining detect→storm→teardown loop. Gate on a resolved
            // model so the unresolved window can't poke a wheel we can't yet
            // confirm has a display.
            if (DetectionState.NewWheelDetected
                && !IsDisplayDetected
                && WheelModelInfo != null
                && WheelModelInfo.HasDisplay != false)
                _deviceManager.SendDisplayProbe();
            // The full re-probe stops at the first identity field, so a lost UID
            // reply is never asked for again. The UID names PitHouse's synced
            // dashboard folder: re-ask it alone, capped like a tracked read.
            else if (DetectionState.NewWheelDetected
                && IsDisplayDetected
                && _data.WheelDisplay.McuUid.Length == 0
                && WheelModelInfo != null
                && WheelModelInfo.HasDisplay != false
                && _displayUidProbeTries < DisplayUidProbeMaxTries)
            {
                _displayUidProbeTries++;
                _deviceManager.SendDisplayUidProbe();
            }
            if (!DetectionState.NewWheelDetected) _displayUidProbeTries = 0;

            // Display-boot wedge watchdog. The W17 (CS Pro) takes ~20 s for its
            // display sub-device to come up after a hot-attach; KS Pro and other
            // displayed wheels are similar. StartTelemetryIfReady's
            // display-detected gate (DashboardBindingCoordinator.cs) defers
            // pipeline start until the display probe answers — correct under
            // normal conditions, but if the display sub-device is genuinely
            // stuck (firmware wedge, mid-USB-enumeration glitch) the gate would
            // sit forever and the user has no signal that anything's wrong.
            // After DisplayWedgeTimeoutMs of waiting we treat the wheel as
            // wedged and force a serial disconnect; the 5 s reconnect timer
            // reopens the port, which gives the wheel's USB stack a chance to
            // re-enumerate and the display a fresh boot. One-shot per attach:
            // DisplayWedgeRecoveryFired stays set until the next successful
            // display detection (cleared in DeviceProber's display-model-name
            // case) or a manual Connection-enable toggle, so a permanently
            // wedged display can't loop the connection.
            // Same resolved-model gate as the probe above. With WheelModelInfo
            // null — identity reads unanswered (a bare "CS" mid Table-8 storm), or
            // an ES rim, which never resolves it — `?.HasDisplay != false` reads
            // true and the watchdog would bounce the base port over a rim that has
            // no display to wait for.
            const long DisplayWedgeTimeoutMs = 60_000;
            long wheelDetectedTicks = WheelDetectedUtcTicks;
            var wedgeModel = WheelModelInfo;
            if (!DisplayWedgeRecoveryFired
                && DetectionState.NewWheelDetected
                && wedgeModel != null
                && wedgeModel.HasDisplay != false
                && !IsDisplayDetected
                && wheelDetectedTicks != 0)
            {
                long elapsedMs = (DateTime.UtcNow.Ticks - wheelDetectedTicks)
                    / TimeSpan.TicksPerMillisecond;
                if (elapsedMs >= DisplayWedgeTimeoutMs)
                {
                    DisplayWedgeRecoveryFired = true;
                    var hasDisplayStr = wedgeModel.HasDisplay?.ToString() ?? "unknown";
                    MozaLog.Warn(
                        $"[AZOM] Display sub-device wedge: wheel detected " +
                        $"{elapsedMs}ms ago (HasDisplay={hasDisplayStr}) but " +
                        "display has not responded. Forcing serial disconnect — " +
                        "reconnect timer (5 s) will reopen the port and give the " +
                        "wheel's USB stack a chance to re-enumerate. " +
                        "If this recurs, the display firmware is likely stuck; " +
                        "physically detaching the wheel and reattaching is the next step.");
                    try { _connection?.Disconnect(); } catch { }
                }
            }

            // Group 3 (knob ring) brightness read once after group detected +
            // model resolved. The per-LED ring COLORS (wheel-knob-bg-color{N})
            // are not polled here — they're seeded once at detect in
            // DeviceProber.BuildNewWheelLedReadCommands and re-read on Knobs-tab
            // activation, same policy as the RPM and Button colors. Brightness is
            // a single non-color status read, kept here as part of capability
            // discovery.
            if (!DetectionState.Group3ColorsRead && DetectionState.NewWheelDetected && IsWheelLedGroupPresent(3))
            {
                var model = WheelModelInfo;
                if (model?.KnobRingLeds != null && model.KnobRingLedTotal > 0)
                {
                    DetectionState.Group3ColorsRead = true;
                    _deviceManager.ReadSetting("wheel-knob-brightness");
                    MozaLog.Debug("[AZOM] Read knob ring brightness");
                }
            }

            // Poll hub port status while hub is connected (read-only, no settings to save).
            // When the primary is itself bound to a hub (hub-only setup) and the hub
            // hasn't been detected yet, keep issuing the hub-port2-loss presence read
            // — the connect-time read is tracked/retried, but this also recovers if the
            // hub re-enumerates without a full reconnect. Once detected, poll the full
            // port-status set so the Status tab's hub ports stay current. Mirrors
            // PollHubPeripherals' trigger/full-set split for the dedicated hub pipe.
            if (DetectionState.HubDetected)
                _deviceManager.ReadSettings(DeviceProber.HubReadCommands);
            else if (_connectionCoordinator?.PrimaryBoundToHub == true)
                _deviceManager.ReadSetting("hub-port2-loss");
        }

        /// <summary>
        /// PitHouse-style empty presence probes (<c>0x00 dev=&lt;id&gt;</c> →
        /// <c>0x80 dev=&lt;swap&gt;</c>) for the dash, handbrake, pedals and shifter
        /// behind the primary pipe; sent each poll tick and at connect. Untracked, so an
        /// absent device costs one 5-byte frame instead of a retransmitted settings
        /// read. OnPresenceProbeAck flips DetectionState and starts the device's
        /// settings reads.
        ///
        /// Hub stays on the cmd-specific read path because hub shares device id 0x12
        /// with the wheelbase main controller — an empty probe to 0x12 always ACKs
        /// from the base and can't distinguish.
        /// </summary>
        internal void SendPeripheralPresenceProbes()
        {
            // Bridged dash: probed every tick, detected or not — the ACK is its liveness
            // heartbeat for the dash miss counter (a standalone-USB CM2 has no 0x14).
            _deviceManager.SendPresenceProbe(MozaProtocol.DeviceDash);
            // Also re-probe when the flag rode a persistent-wire reload but End()
            // cleared the owner: the ACK is the only thing that re-points it (and,
            // for pedals, re-arms the routed-mBooster probe — see MarkPedalsDetected).
            // Closes as soon as an owner is recorded. HGP/SGP need no equivalent —
            // their gate below is already owner-keyed.
            if (!DetectionState.HandbrakeDetected || DetectionState.HandbrakeOwner == null)
                _deviceManager.SendPresenceProbe(MozaProtocol.DeviceHandbrake);
            if (!DetectionState.PedalsDetected || DetectionState.PedalsOwner == null)
                _deviceManager.SendPresenceProbe(MozaProtocol.DevicePedals);
            // HGP/SGP attached to the base's peripheral port (dev 0x1A). A shifter on
            // its own USB port is found by MozaStandalonePeripheralRegistry instead;
            // one behind the Universal Hub answers on the dedicated hub pipe. Gate on
            // THIS pipe's slot being unresolved — a standalone HGP/SGP elsewhere must
            // not suppress the base-slot probe (both can be attached at once).
            if (DetectionState.ShifterModelForOwner(_deviceManager) == Devices.ShifterModelKind.Unknown)
                _deviceManager.SendPresenceProbe(MozaProtocol.DeviceHPattern);
        }

        internal int _unmatched;   // Interlocked (two dispatch threads increment it)
    }
}
