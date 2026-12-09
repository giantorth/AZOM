using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Controls;
using MozaPlugin.Devices.Motion;
using MozaPlugin.Resources;
using Newtonsoft.Json;
using SimHub.Plugins.Motion.Contracts;
using SimHub.Plugins.Motion.Geometry;
using SimHub.Plugins.Motion.Geometry.Common;
using SimHub.Plugins.Motion.Models;
using SimHub.Plugins.Motion.Outputs;
using Simhub.Plugins.Motion.Models;
using Simhub.Plugins.Motion.Settings;

namespace MozaPlugin.Integration.Motion
{
    /// <summary>What the output streams to the controller.</summary>
    public enum MozaHma150Source
    {
        /// <summary>Raw game physics, as Motion Manager sends; the controller's effects do the cueing.</summary>
        GameTelemetry = 0,
        /// <summary>SimHub Motion's pose (its effects profile), followed as positions in the controller's full control mode.</summary>
        SimHubPose = 1,
    }

    /// <summary>Persisted output settings; the controller stores its own setup.</summary>
    public class MozaHma150OutputSettings : OutputSettingsBase
    {
        private MozaHma150Source _source = MozaHma150Source.SimHubPose;
        private bool _includeCornerHaptics = true;
        private int _crestBoost;
        private bool _slowManualControl = true;

        /// <summary>Defaults to the SimHub pose.</summary>
        public MozaHma150Source Source
        {
            get => _source;
            set
            {
                if (_source == value) return;
                _source = value;
                // What the base properties' change hook does: re-clone the running settings.
                Output?.ApplySettings();
            }
        }

        /// <summary>
        /// Pose source only: fold the corner haptics into the streamed pitch, roll and heave
        /// (<see cref="MozaHma150Output"/>.WithCorners). Haptics that write heave directly are in either way.
        /// </summary>
        public bool IncludeCornerHaptics
        {
            get => _includeCornerHaptics;
            set
            {
                if (_includeCornerHaptics == value) return;
                _includeCornerHaptics = value;
                Output?.ApplySettings();
            }
        }

        /// <summary>Pose source only, 0–100 (0 = off): share of <see cref="MotionGameFeed.CrestPush"/> taken off f6.</summary>
        public int CrestBoost
        {
            get => _crestBoost;
            set
            {
                value = Math.Max(0, Math.Min(100, value));
                if (_crestBoost == value) return;
                _crestBoost = value;
                Output?.ApplySettings();
            }
        }

        private int _engineVibrationPitch = 50;
        private int _engineTickover;
        private bool _maxPerformance;

        /// <summary>
        /// Pose source only, off by default. Either way the platform tilts by SimHub's angles 1:1. Off:
        /// every actuator within game mode's travel, speed and acceleration capped. On: only each
        /// angle's own bound, no combined travel, speed or acceleration cap, which can make the rig hop
        /// or shift.
        /// </summary>
        public bool MaxPerformance
        {
            get => _maxPerformance;
            set
            {
                if (_maxPerformance == value) return;
                _maxPerformance = value;
                Output?.ApplySettings();
            }
        }

        /// <summary>
        /// Pose source only, 0–100 (0 = off): a heave tick-over pulse of up to 3 mm at idle that fades
        /// out as the controller's engine vibration fades in (use instead of the profile's engine effect).
        /// </summary>
        public int EngineTickover
        {
            get => _engineTickover;
            set
            {
                value = Math.Max(0, Math.Min(100, value));
                if (_engineTickover == value) return;
                _engineTickover = value;
                Output?.ApplySettings();
            }
        }

        /// <summary>
        /// Pose source only, 0–100, 50 = Motion Manager's frequencies (25–60 Hz): pitch of the controller's
        /// engine vibration, a factor of 2^((value − 50) / 25), so 100 is four times higher and 25 half.
        /// </summary>
        public int EngineVibrationPitch
        {
            get => _engineVibrationPitch;
            set
            {
                value = Math.Max(0, Math.Min(100, value));
                if (_engineVibrationPitch == value) return;
                _engineVibrationPitch = value;
                Output?.ApplySettings();
            }
        }

        private double _mcSeatFromFrontMm, _mcSeatHeightMm;
        private bool _mcUseDrivenPose = true;

        /// <summary>
        /// VR motion compensation (mm, 0 = not set): distance from the front actuators' line back to the
        /// centre of the seat. With <see cref="McSeatHeightMm"/> and the controller's rig length it places
        /// SimHub's MC pivot (<see cref="Hma150MotionCompensation"/>).
        /// </summary>
        public double McSeatFromFrontMm { get => _mcSeatFromFrontMm; set => SetMm(ref _mcSeatFromFrontMm, value); }

        /// <summary>VR MC: height of the seat bottom above the floor with the platform parked, actuators fully retracted (mm, 0 = not set).</summary>
        public double McSeatHeightMm { get => _mcSeatHeightMm; set => SetMm(ref _mcSeatHeightMm, value); }

        /// <summary>VR MC measurement range (mm); anything below the minimum is stored as 0, not set.</summary>
        public const double McMinMm = 1.0, McMaxMm = 5000.0;

        /// <summary>
        /// VR MC, on by default, pose source only: give SimHub's motion compensation the pitch, roll and
        /// heave the controller is driven to instead of SimHub's pose (they differ where the limiter or
        /// the controller's own soft limits hold the pose back, and in yaw, surge and sway, which the
        /// platform does not have). Game telemetry always leaves SimHub's pose as it is.
        /// </summary>
        public bool McUseDrivenPose
        {
            get => _mcUseDrivenPose;
            set
            {
                if (_mcUseDrivenPose == value) return;
                _mcUseDrivenPose = value;
                Output?.ApplySettings();
            }
        }

        private void SetMm(ref double field, double value)
        {
            value = double.IsNaN(value) || double.IsInfinity(value) || value < McMinMm ? 0.0 : Math.Min(McMaxMm, value);
            if (field == value) return;
            field = value;
            Output?.ApplySettings();
        }

        /// <summary>
        /// While SimHub's Manual control or Hop-in position moves the platform, use the controller's
        /// Manual Motion Test (mode 2, <c>0x1E/07</c> setpoints) instead of game mode.
        /// </summary>
        public bool SlowManualControl
        {
            get => _slowManualControl;
            set
            {
                if (_slowManualControl == value) return;
                _slowManualControl = value;
                Output?.ApplySettings();
            }
        }
    }

    /// <summary>
    /// SimHub Motion output for the MOZA HMA150 platform. Not in SimHub's hard-coded
    /// controller list; reached through the presets the plugin deploys (resolved by
    /// <c>TypeName</c> from this assembly). Pairs with the 6DOF pose-bypass geometry, which
    /// has no corner channels to map.
    ///
    /// By default it streams SimHub Motion's pose, which the controller's full control mode follows
    /// as positions (<see cref="MotionGameFeed.PoseFrame"/>); with
    /// <see cref="MozaHma150Source.GameTelemetry"/> it streams the game's raw telemetry instead, like
    /// Motion Manager (<see cref="MotionGameFeed"/>), and leaves cueing and strength to the
    /// controller's own Motion Effects sliders. SimHub Motion supplies the lifecycle: start, idle,
    /// stop and failure.
    ///
    /// The port belongs to the plugin's motion lane (<see cref="MozaMotionController"/>),
    /// which this output holds while started:
    /// <list type="bullet">
    /// <item>Start — connect if needed, engage (self-check, game or full control mode); returns at
    /// once, and <see cref="IsReadyForLiveMotionData"/> stays false ("Starting") until the
    /// controller reports that mode.</item>
    /// <item>Idle — stay in that mode, neutral frames with the in-game flag clear.</item>
    /// <item>Stop — run state stop, standby, then the port is released.</item>
    /// <item>Lane fault or disconnect — <c>ConnectionState.Failure</c>; SimHub freezes the pose.</item>
    /// </list>
    /// Reference: docs/simhub.md § Motion Plugin — Custom Outputs.
    /// </summary>
    [JsonObject(MemberSerialization.OptIn)]
    public class MozaHma150Output : MotionOutputBase<MozaHma150OutputSettings>
    {
        public const string DisplayNameText = "MOZA HMA150";

        // Motion Manager streams 0x22/00 at ~33 Hz.
        private const int FrameIntervalMs = 30;
        private const int FeedMaxAgeMs = 500;

        // Manual mode: a Manual control slider at its end maps to Motion Manager's ±100 %. The ends are the
        // geometry's ranges; these are the 6DOF bypass's default capacities, for a geometry that gives none.
        private const double ManualFullScaleDegrees = 20.0, ManualFullScaleHeaveMm = 200.0;

        // SimHub's corner fit, reused by every update (update thread only).
        private readonly SixDofInput _cornerFit = new SixDofInput();

        private int _counted;
        private readonly System.Diagnostics.Stopwatch _manualPoll = new System.Diagnostics.Stopwatch();
        private const int ManualPollMs = 200;

        [JsonIgnore]
        public override string Name => DisplayNameText;

        [JsonIgnore]
        public override string PreviewIcon => null!;

        public override int RefreshRateMs => 10;

        public override Control SettingsControl => new MozaHma150SettingsControl(this);

        private static MozaMotionController? Lane => MozaPlugin.SharedMotionController;

        public override IEnumerable<string> GetReservedSerialPorts()
        {
            string? port = Lane?.LastPortName;
            if (port != null && port.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
                yield return port;
        }

        protected override IEnumerable<string> GetOutputConfigurationErrorsInternal(bool ignoreAxisAssignment)
        {
            var lane = Lane;
            if (lane == null)
            {
                yield return Strings.Motion_Error_PluginUnavailable;
                yield break;
            }
            foreach (var issue in lane.GetConfigurationErrors())
                yield return FormatIssue(issue);
        }

        internal static string FormatIssue(MotionConfigIssue issue) => issue.Kind switch
        {
            MotionConfigIssueKind.NotConnected => Strings.Motion_Error_NotConnected,
            MotionConfigIssueKind.Enrolling => Strings.Motion_Error_Enrolling,
            MotionConfigIssueKind.PortUnassigned => string.Format(Strings.Motion_Error_PortUnassignedFmt,
                Protocol.MozaMotionProtocol.SocketNumber(issue.Value)),
            MotionConfigIssueKind.PortDuplicate => string.Format(Strings.Motion_Error_PortDuplicateFmt,
                Protocol.MozaMotionProtocol.SocketNumber(issue.Value), CornerLabel(issue.Corner)),
            MotionConfigIssueKind.ActuatorsMissing => string.Format(Strings.Motion_Error_ActuatorsMissingFmt, issue.Value, issue.Expected),
            MotionConfigIssueKind.PortConfigPending => Strings.Motion_Error_PortConfigPending,
            _ => issue.ToString(),
        };

        internal static string CornerLabel(Protocol.MotionCorner corner) => corner switch
        {
            Protocol.MotionCorner.FrontLeft => Strings.Motion_Corner_FrontLeft,
            Protocol.MotionCorner.FrontRight => Strings.Motion_Corner_FrontRight,
            Protocol.MotionCorner.RearLeft => Strings.Motion_Corner_RearLeft,
            Protocol.MotionCorner.RearRight => Strings.Motion_Corner_RearRight,
            _ => Strings.Motion_Corner_None,
        };

        protected override void StartInternal()
        {
            var lane = Lane;
            if (lane == null || !lane.IsPresent)
            {
                LastErrorMessage = Strings.Motion_Error_NotConnected;
                ConnectionState = OutputConnectionState.NotFound;
                return;
            }
            var issues = lane.GetConfigurationErrors();
            if (issues.Count > 0)
            {
                LastErrorMessage = FormatIssue(issues[0]);
                ConnectionState = OutputConnectionState.Failure;
                return;
            }
            if (Interlocked.Exchange(ref _counted, 1) == 0)
                lane.Acquire();
            lane.SetIdle(false);
            PollManualControl(lane);
            lane.Engage(new MotionEngageConfig { FrameIntervalMs = FrameIntervalMs });
            ConnectionState = OutputConnectionState.Connected;
        }

        public override void StopInternal()
        {
            ReleaseMotionCompensationHook();
            var lane = Lane;
            lane?.SetManualWanted(false);
            lane?.Disengage();
            if (Interlocked.Exchange(ref _counted, 0) == 1)
                lane?.Release();
        }

        public override bool IsReadyForLiveMotionData()
            => base.IsReadyForLiveMotionData()
               && (Lane?.Phase == MotionLanePhase.Game || (Lane?.ManualDriven == true && Lane.ManualTestActive));

        protected override void UpdateInternal(CompositeGeometryResult geometryResult, MozaHma150OutputSettings currentSettings)
        {
            // This runs on the output's worker thread, after SimHub's VR motion compensation may already
            // have read this result: the MC values go in from the motion thread (Hma150MotionCompensationHook).
            _mcSettings = currentSettings;
            EnsureMotionCompensationHook();
            Stream(Lane, geometryResult, currentSettings);
        }

        private readonly Hma150MotionCompensation _motionCompensation = new Hma150MotionCompensation();
        private volatile MozaHma150OutputSettings? _mcSettings;
        private readonly object _mcHookLock = new object();
        private MotionDevice? _mcHookDevice;

        /// <summary>
        /// Called by <see cref="Hma150MotionCompensationHook"/> on SimHub's motion thread, right before the
        /// MC reads <paramref name="geometryResult"/>: the pivot and driven pose, with the settings of the
        /// last update (none before the first one).
        /// </summary>
        internal void ApplyMotionCompensation(CompositeGeometryResult? geometryResult)
            => _motionCompensation.Apply(geometryResult, _mcSettings, Lane);

        /// <summary>Wrap the MC of the device this output runs in, once per device.</summary>
        private void EnsureMotionCompensationHook()
        {
            var device = MotionDevice;
            if (device == null || ReferenceEquals(Volatile.Read(ref _mcHookDevice), device)) return;
            lock (_mcHookLock)
            {
                if (ReferenceEquals(_mcHookDevice, device)) return;
                Hma150MotionCompensationHook.Detach(_mcHookDevice, this);
                Hma150MotionCompensationHook.Attach(device, this);
                Volatile.Write(ref _mcHookDevice, device);
            }
        }

        private void ReleaseMotionCompensationHook()
        {
            lock (_mcHookLock)
            {
                Hma150MotionCompensationHook.Detach(_mcHookDevice, this);
                Volatile.Write(ref _mcHookDevice, null);
                _mcSettings = null;
            }
        }

        private void Stream(MozaMotionController? lane, CompositeGeometryResult geometryResult, MozaHma150OutputSettings currentSettings)
        {
            PollManualControl(lane);
            if (!CheckLane(lane)) return;
            var primary = geometryResult?.PrimaryGeometryResult;
            // SimHub's own state, not the driven pose the MC hook may have put in this result.
            var simHubState = Hma150MotionCompensation.SimHubState(primary);
            if (lane!.ManualDriven)
            {
                // Manual control's Show corners is in the corner axes only.
                if (simHubState != null)
                {
                    var (pitch, roll, heave) = WithCorners(simHubState);
                    // SimHub's +pitch lowers the front; manual mode's raises it.
                    lane.PostManualPose(
                        -ManualShare(pitch, MotionAxis.PitchDegrees, ManualFullScaleDegrees),
                        ManualShare(roll, MotionAxis.RollDegrees, ManualFullScaleDegrees),
                        ManualShare(heave, MotionAxis.HeaveMm, ManualFullScaleHeaveMm));
                }
                return;
            }
            var feed = MozaPlugin.Instance?.MotionFeed;
            var game = feed?.Latest(FeedMaxAgeMs);
            if (currentSettings?.Source == MozaHma150Source.SimHubPose)
            {
                if (simHubState != null)
                {
                    var (pitch, roll, heave) = currentSettings!.IncludeCornerHaptics
                        ? WithCorners(simHubState)
                        : (simHubState.PitchDegrees, simHubState.RollDegrees, simHubState.HeaveMm);
                    // The crest signal belongs to the running game: none without a fresh game frame.
                    double crestPush = game != null ? currentSettings.CrestBoost / 100.0 * feed!.CrestPush : 0.0;
                    // A held drop needs speed: none below 5 m/s, full from 15 m/s. A car being placed
                    // on the track reads as "light" and held the full drop for 10 s (capture 13 Nov 2026).
                    if (game != null)
                        crestPush *= Math.Max(0.0, Math.Min(1.0, (Math.Abs(game.Fields[7]) - 5.0) / 10.0));
                    // SimHub's angles 1:1, with or without Max performance: any scaling here would leave
                    // SimHub's pose, which VR motion compensation reads, apart from what the platform does.
                    // Strength is set in the SimHub profile; the lane's limits still hold the pose.
                    // Until the lane has entered full control mode it drops this frame (IsPosition) and streams neutral.
                    lane!.PostFrame(MotionGameFeed.PoseFrame(pitch, roll, heave, game, crestPush, 1.0));
                }
                return;
            }
            if (game != null) lane!.PostFrame(game);
        }

        /// <summary>
        /// SimHub's pose with its corner axes (corner haptics, Show corners) folded into pitch, roll and
        /// heave by SimHub's own fit, added as its kinematic geometries add it. The 6DOF bypass's
        /// <c>FinalMotionState</c> subtracts the fitted pitch, which raises the opposite end (docs/simhub.md).
        /// </summary>
        private (double Pitch, double Roll, double Heave) WithCorners(IMotionState state)
        {
            _cornerFit.SetCorners(state);
            var fit = _cornerFit.GetHapticsPose();
            return (state.PitchDegrees + fit.Pitch, state.RollDegrees + fit.Roll, state.HeaveMm + fit.Heave);
        }

        /// <summary>
        /// <paramref name="value"/> as a share of its Manual control slider's end on that side: the
        /// geometry's range for <paramref name="axis"/> (capacity, capped by an active axis limit).
        /// </summary>
        private float ManualShare(double value, MotionAxis axis, double fallback)
        {
            var geometry = MotionDevice?.Geometry;
            double? end = value >= 0 ? geometry?.GetMotionAxisMaxValue(axis) : -geometry?.GetMotionAxisMinValue(axis);
            return (float)(value / (end is double e && e > 0 ? e : fallback));
        }

        protected override void KeepAliveInternal(CompositeGeometryResult geometryResult)
        {
            PollManualControl(Lane);
            CheckLane(Lane);
        }

        /// <summary>
        /// Tell the lane, a few times a second, whether SimHub's Manual control or Hop-in position is
        /// the motion source; the lane then swaps game mode for the slow manual mode and back on its own.
        /// </summary>
        private void PollManualControl(MozaMotionController? lane)
        {
            if (lane == null) return;
            // The SimHub pose source runs the controller in full control mode (pose followed as positions).
            lane.SetFullControlWanted(Settings?.Source == MozaHma150Source.SimHubPose);
            lane.SetEngineVibrationPitch((float)Math.Pow(2.0, ((Settings?.EngineVibrationPitch ?? 50) - 50) / 25.0));
            lane.SetEngineTickover((Settings?.EngineTickover ?? 0) / 100f * 3f);
            lane.SetMaxPerformance(Settings?.MaxPerformance == true);
            if (_manualPoll.IsRunning && _manualPoll.ElapsedMilliseconds < ManualPollMs) return;
            // Between plugin instances (SimHub game switch) there is nothing to ask: keep the last answer.
            if (MozaPlugin.Instance == null) return;
            _manualPoll.Restart();
            lane.SetManualWanted(Settings?.SlowManualControl != false
                && MozaPlugin.Instance?.MotionManualControlActive == true);
        }

        protected override void BeforeStartingIdle(CompositeGeometryResult geometryResult) => Lane?.SetIdle(true);

        protected override void BeforeStoppingIdle() => Lane?.SetIdle(false);

        // The controller ramps itself in and out; SimHub's park/unpark transitions need
        // actuator roles, which a pose-bypass output does not have.
        protected override void Park(MozaHma150OutputSettings settings) { }

        protected override void Unpark(CompositeGeometryResult geometryResult, MozaHma150OutputSettings settings) { }

        private bool CheckLane(MozaMotionController? lane)
        {
            if (lane == null)
            {
                Fail(Strings.Motion_Error_NotConnected);
                return false;
            }
            var phase = lane.Phase;
            if (!lane.IsConnected || phase == MotionLanePhase.Enrolling || phase == MotionLanePhase.Disconnected)
            {
                // Started with the port closed: the lane is opening and enrolling it. The port
                // can read open a tick before the phase leaves Disconnected.
                if (lane.EngagePending) return false;
                Fail(lane.FaultReason != null
                    ? string.Format(Strings.Motion_Error_FaultFmt, lane.FaultReason)
                    : Strings.Motion_Error_NotConnected);
                return false;
            }
            if (phase == MotionLanePhase.Faulted)
            {
                Fail(string.Format(Strings.Motion_Error_FaultFmt, lane.FaultReason ?? phase.ToString()));
                return false;
            }
            return true;
        }

        private void Fail(string message)
        {
            if (ConnectionState == OutputConnectionState.Failure) return;
            LastErrorMessage = message;
            ConnectionState = OutputConnectionState.Failure;
        }

        public override void Dispose()
        {
            ReleaseMotionCompensationHook();
            if (Interlocked.Exchange(ref _counted, 0) == 1)
                Lane?.Release();
            base.Dispose();
        }
    }
}
