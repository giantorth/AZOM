using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;
using Azom.Diagnostics;
using Azom.Protocol;

namespace Azom.Devices.Motion
{
    /// <summary>
    /// Dedicated lane for the MOZA Motion Controller (HMA150 platform, PID <c>0x2000</c>).
    /// Holds the controller's CDC port only while something needs it — a started SimHub
    /// Motion output or an open settings panel (<see cref="Acquire"/>) — so Motion Manager
    /// or another tool can open it the rest of the time. While held it keeps the host
    /// heartbeat alive (the controller raises error 269 and drops to mode 0 after ~500 ms
    /// of silence), enrols identity / port map / setup / effect values, and runs the engage
    /// sequence (travel self-check, mode-1 entry, 0x22/00 streaming). On release it puts
    /// the controller in standby and closes the port.
    ///
    /// Threading: inbound frames are parsed on the connection's dispatch thread into
    /// volatile/Interlocked fields (no locks — the 0x0E notification ack is sent from
    /// there). Everything that writes is driven from one worker thread: heartbeat,
    /// polls, queued UI requests and the active sequence (a C# iterator yielding wait
    /// times in ms).
    ///
    /// Protocol: docs/protocol/motion/.
    /// </summary>
    public sealed class MozaMotionController : IDisposable
    {
        private const int HeartbeatMs = 250;
        private const int PortPollMs = 500;
        private const int StaleFrameMs = 500;
        private const int SelfCheckTimeoutMs = 30_000;
        private const int GameEntryTimeoutMs = 15_000;
        private const int ModeLossToleranceMs = 1_500;
        private const int PortSelfTestTimeoutMs = 40_000;
        // Motion Manager identifies while a port's corner dropdown is open (1.7–3.5 s in `ports and self test`).
        private const int IdentifyStopMs = 2_000;
        private const int LogRingSize = 200;
        private const int EnrolReadSpacingMs = 15;
        private const int EnrolRetryMs = 500;
        private const int EnrolTimeoutMs = 5_000;
        private const int ConnectRetryMs = 1_000;
        private const int EngageConnectTimeoutMs = 15_000;
        private const int StandbyTimeoutMs = 5_000;
        private const int DesiredCheckMs = 1_000;
        private const int DesiredPushAttempts = 3;
        private const int ManualModeTimeoutMs = 10_000;
        // Actuators follow the controller into mode 3 ~3.3 s after it (capture 2026-11-11).
        private const int ManualActuatorSettleMs = 3_500;
        private const float DefaultEngineStrength = DefaultEngineStrengthPercent / 100f, DefaultTactile = 0.4f;

        /// <summary>Engine vibration strength used while the profile sets none (the "iRacing gt3" preset's).</summary>
        public const int DefaultEngineStrengthPercent = 50;

        /// <summary>
        /// Effect values written when the controller holds zero intensity on every motion slot and the
        /// profile sets none (the "iRacing gt3" preset's), per <see cref="MozaMotionProtocol.EffectSlots"/>.
        /// </summary>
        private static readonly MotionEffect[] DefaultEffects =
        {
            new MotionEffect(0.28f, 0.90f),
            new MotionEffect(0.72f, 0.84f),
            new MotionEffect(0.54f, 0.80f),
            new MotionEffect(0.53f, 1.00f),
            new MotionEffect(0.39f, 1.00f),
        };

        private readonly MozaSerialConnection _connection;
        private readonly Func<bool> _isShuttingDown;
        private readonly Thread _worker;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly ConcurrentQueue<Action> _requests = new ConcurrentQueue<Action>();
        private volatile bool _running = true;

        // ---- state written by the dispatch thread
        private volatile int _modeTarget = -1;
        private volatile int _modeCurrent = -1;
        private volatile int _flags;
        private volatile int _runState = -1;
        private volatile int _actuatorsPresent;
        private volatile int _actuatorsEnrolled;
        private volatile int _supported;
        private volatile int _portCount;
        private volatile bool _selfCheckPassed;
        private volatile bool _selfCheckSeen;
        // Port self-test outcome from the controller log: failed axes ("front", "back"), and the
        // mapped-actuator count it stores last (Table 2 Param 27; -1 until written).
        private volatile string? _portTestFailedAxes;
        private volatile int _portMapCount = -1;
        private volatile bool _countsSeen;
        private int _portRolesSeen;           // bitmask of ports whose role read was answered
        private readonly int[] _portPresent = new int[MozaMotionProtocol.PortCount + 1];   // -1 unknown, 0, 1
        private readonly int[] _portSlave = new int[MozaMotionProtocol.PortCount + 1];
        private readonly int[] _portRole = new int[MozaMotionProtocol.PortCount + 1];      // -1 unknown
        private readonly long[] _portWord = new long[MozaMotionProtocol.PortCount + 1];
        private volatile string _model = string.Empty, _hwId = string.Empty, _hwRev = string.Empty;
        private volatile string _fw = string.Empty, _hw = string.Empty, _uid = string.Empty;
        private float _maxStroke = float.NaN, _hapticIntensity = float.NaN;
        private float _rigLength = float.NaN, _rigWidth = float.NaN;
        private readonly float[] _effectIntensity = new float[MozaMotionProtocol.EffectSlots.Length];
        private readonly float[] _effectSmoothness = new float[MozaMotionProtocol.EffectSlots.Length];
        private float _roadIntensity = float.NaN, _roadSmoothness = float.NaN;
        private MotionEffect?[]? _desiredEffects;
        private volatile bool _seedDefaultEffects;
        private float _desiredEngineStrength = float.NaN, _desiredTactile = float.NaN;
        private int _desiredPushes;
        private long _lastDesiredCheckMs;
        private readonly ConcurrentQueue<byte[]> _paced = new ConcurrentQueue<byte[]>();
        private long _nextPacedMs;
        private readonly ConcurrentDictionary<int, byte> _activeErrors = new ConcurrentDictionary<int, byte>();
        private readonly ConcurrentQueue<string> _logRing = new ConcurrentQueue<string>();
        private readonly ConcurrentDictionary<byte, string> _logPartial = new ConcurrentDictionary<byte, string>();
        private readonly ConcurrentDictionary<(byte Zone, byte Param), byte[]> _lighting
            = new ConcurrentDictionary<(byte, byte), byte[]>();

        // ---- state owned by the worker
        private volatile MotionLanePhase _phase = MotionLanePhase.Disconnected;
        private volatile string? _faultReason;
        private IEnumerator<int>? _sequence;
        private long _sequenceWakeMs;
        private long _lastHeartbeatMs = -HeartbeatMs;
        private long _lastPortPollMs = -PortPollMs;
        private long _nextFrameMs;
        private long _modeLostSinceMs = -1;
        private long _framesSent;
        private bool _vibrating;
        private int _frameIntervalMs = 30;
        private bool _wasConnected;
        private bool _released;
        private long _lastConnectAttemptMs = -ConnectRetryMs;
        private long _identifyStopAtMs = -1;
        private IReadOnlyList<MotionConfigIssue> _lastIssues = Array.Empty<MotionConfigIssue>();
        // Manual mode (controller mode 2) while SimHub's Manual control or Hop-in position is the
        // motion source: wanted = the output's request, driven = the lane has left game mode for it.
        private volatile bool _manualDriven;
        private volatile bool _manualWanted;
        // Pose streaming in the controller's full control mode (mode 11) instead of game mode:
        // wanted = the output's request, _fullControl = what the current / last engage entered.
        private volatile bool _fullControlWanted;
        private volatile bool _fullControl;
        private MotionMode StreamMode => _fullControl ? MotionMode.FullControl : MotionMode.Game;
        private float[]? _manualPose;          // pitch, roll, heave −1..1, posted by the output
        private long _manualPosedAtMs;
        private readonly float[] _manualSent = new float[3];
        private long _nextManualMs;
        private const int ManualSetpointIntervalMs = 100;
        private const float ManualSetpointStep = 0.005f;
        private static readonly byte[] ManualAxes =
            { MozaMotionProtocol.ManualAxisPitch, MozaMotionProtocol.ManualAxisRoll, MozaMotionProtocol.ManualAxisHeave };

        // ---- port demand
        private int _holds;
        private MotionEngageConfig? _pendingEngage;
        private long _pendingEngageSinceMs;

        // ---- posted by the output
        private MotionTelemetryFrame? _postedFrame;
        private long _postedAtMs;
        private volatile bool _idle;

        private static readonly Regex ErrorOccurs = new Regex(@"error_code (\d+) occurs", RegexOptions.Compiled);
        private static readonly Regex ErrorClear = new Regex(@"error_code (\d+) clear", RegexOptions.Compiled);
        private static readonly Regex AxisFailed = new Regex(@"([A-Za-z]+)_Axis Failed", RegexOptions.Compiled);
        private static readonly Regex PortMapWritten = new Regex(@"Table 2, Param 27 Written: (\d+)", RegexOptions.Compiled);

        public MozaMotionController(Func<bool>? isShuttingDown)
        {
            _isShuttingDown = isShuttingDown ?? (() => false);
            for (int p = 0; p <= MozaMotionProtocol.PortCount; p++) { _portPresent[p] = -1; _portRole[p] = -1; }
            ResetEffects();

            // Registry-only like every other PID-classified lane: never scans ports.
            _connection = new MozaSerialConnection(
                pidFilter: MozaUsbIds.IsMotionPid,
                probeTarget: MozaProbeTarget.Motion,
                disableProbeFallback: () => true)
            {
                CaptureLabel = "motion",
            };
            _connection.MessageReceived += OnMessage;

            _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "MozaMotion" };
            _worker.Start();
        }

        public bool IsConnected => _connection.IsConnected;
        public MozaSerialConnection Connection => _connection;
        public MotionLanePhase Phase => _phase;
        public string? FaultReason => _faultReason;
        public bool IsStreaming => _phase == MotionLanePhase.Game;
        public int ModeCurrent => _modeCurrent;
        public string? LastPortName { get => _connection.LastPortName; set => _connection.LastPortName = value; }
        public string? LastDeviceId { get => _connection.LastDeviceId; set => _connection.LastDeviceId = value; }

        /// <summary>Whether the controller is on the USB bus (enumeration only; the port may be closed).</summary>
        public bool IsPresent => MozaPortDiscovery.Instance.EnumerateMatching(MozaUsbIds.IsMotionPid).Count > 0;

        /// <summary>True from <see cref="Engage"/> until the engage sequence starts or gives up.</summary>
        public bool EngagePending => Volatile.Read(ref _pendingEngage) != null;

        /// <summary>Keep the port open until the matching <see cref="Release"/>. The worker connects.</summary>
        public void Acquire() => Interlocked.Increment(ref _holds);

        /// <summary>Drop a hold; with none left the lane goes to standby and closes the port.</summary>
        public void Release()
        {
            if (Interlocked.Decrement(ref _holds) < 0) Interlocked.Exchange(ref _holds, 0);
        }

        private bool Wanted => Volatile.Read(ref _holds) > 0 || Volatile.Read(ref _pendingEngage) != null;

        /// <summary>Something holds the lane or the platform is running: keep it across a plugin reload.</summary>
        public bool InUse
        {
            get
            {
                var phase = _phase;
                return Wanted || phase == MotionLanePhase.Game || phase == MotionLanePhase.EnteringGame
                    || phase == MotionLanePhase.SelfChecking || phase == MotionLanePhase.ManualTest;
            }
        }

        public bool IsDisposed => !_running;

        // ------------------------------------------------------------ output API

        /// <summary>
        /// Self-check if needed, enter game mode and start streaming. Connects and enrols
        /// first when the port is closed; the caller should hold the lane (<see cref="Acquire"/>).
        /// </summary>
        public void Engage(MotionEngageConfig config)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            // Clear a previous fault now, so the output's first update after Start doesn't
            // see it before the worker picks the request up.
            _faultReason = null;
            var phase = _phase;
            if (phase == MotionLanePhase.Game || phase == MotionLanePhase.EnteringGame
                || phase == MotionLanePhase.SelfChecking) return;
            if (phase == MotionLanePhase.ManualTest && _manualDriven) return;
            if (phase == MotionLanePhase.Faulted) _phase = MotionLanePhase.Ready;
            Interlocked.Exchange(ref _pendingEngageSinceMs, _clock.ElapsedMilliseconds);
            Volatile.Write(ref _pendingEngage, config);
        }

        /// <summary>Stop streaming: run state stop, then standby (motors off).</summary>
        public void Disengage()
        {
            Volatile.Write(ref _pendingEngage, null);
            _requests.Enqueue(() =>
            {
                if (_phase == MotionLanePhase.Disconnected || _phase == MotionLanePhase.Enrolling
                    || _phase == MotionLanePhase.PortSelfTest) return;
                StartSequence(DisengageSequence());
            });
        }

        /// <summary>Latest frame from the output. Streamed at the engage frame interval; stale after 500 ms.</summary>
        public void PostFrame(MotionTelemetryFrame frame)
        {
            Volatile.Write(ref _postedFrame, frame);
            Interlocked.Exchange(ref _postedAtMs, _clock.ElapsedMilliseconds);
        }

        /// <summary>Manual mode: SimHub's pose as setpoints, −1..+1 each (+ = pitch up, roll right, heave up).</summary>
        public void PostManualPose(float pitch, float roll, float heave)
        {
            Volatile.Write(ref _manualPose, new[] { pitch, roll, heave });
            Interlocked.Exchange(ref _manualPosedAtMs, _clock.ElapsedMilliseconds);
        }

        /// <summary>True while the lane is in, entering or leaving manual mode for the output.</summary>
        public bool ManualDriven => _manualDriven;

        /// <summary>
        /// The output's motion source is SimHub's Manual control or Hop-in position: while true the
        /// lane leaves game mode for manual mode (mode 2) and follows <see cref="PostManualPose"/>;
        /// false returns to game mode.
        /// </summary>
        public void SetManualWanted(bool wanted) => _manualWanted = wanted;

        /// <summary>
        /// Stream in the controller's full control mode (mode 11), where the frame's pitch, roll and
        /// f6 are followed as a held pose, instead of game mode. A change while streaming re-enters.
        /// </summary>
        public void SetFullControlWanted(bool wanted) => _fullControlWanted = wanted;

        /// <summary>
        /// Full control: false (default) keeps every actuator within game mode's travel and caps speed and
        /// acceleration (<see cref="PoseLimiter"/>); true follows the pose as posted, each of pitch
        /// and roll held only to the angle that moves an actuator 65 mm, leaving the rest to the
        /// controller's own soft limit.
        /// </summary>
        public void SetMaxPerformance(bool on) => _maxPerformance = on;
        private volatile bool _maxPerformance;
        private bool _maxPerformanceApplied;   // lane tick only: the setting FullControlPose last ran with

        // The controller levels mode 11 heave off as 25.5·tanh(f6 / 25.5) mm; f6 = 25.5·atanh(mm / 25.5) undoes it.
        private const double HeaveScaleMm = 25.5, HeaveMaxShare = 0.9;
        private const double MaxPerformanceAxisTravelMm = 65.0;
        private readonly PoseLimiter _poseLimiter = new PoseLimiter();

        // Manual mode: where the platform is expected to be, for VR motion compensation. The controller
        // ramps to a setpoint at about 24 mm/s after a soft start (bench 12 Nov 2026, heave steps); a
        // setpoint of ±1 asks this much travel of its soft limit at Max Available Stroke 1.0 (bench 13 Nov
        // 2026). docs/protocol/motion/game-stream-0x22.md § Manual Motion Test.
        private const double ManualSpeedMmS = 24.0, ManualAccelMmS2 = 140.0;
        private const double ManualTiltMmPerUnit = 65.7, ManualHeaveMmPerUnit = 56.5;
        private const int ManualPlatformStepMs = 10;
        private readonly PoseLimiter _manualPlatform = new PoseLimiter();
        private long _manualPlatformAtMs = -1;   // lane tick only; -1 = not modelling
        private readonly object _manualTiltGate = new object();
        private bool _manualTiltValid;
        private double _manualTiltPitch, _manualTiltRoll;

        /// <summary>
        /// Manual mode: the tilt the platform is expected to have now (rad, + = pitch up, roll right, as
        /// the setpoints), modelled from the setpoints sent; false outside manual mode. Any thread.
        /// </summary>
        public bool TryManualPlatformTilt(out double pitch, out double roll)
        {
            lock (_manualTiltGate)
            {
                pitch = _manualTiltPitch;
                roll = _manualTiltRoll;
                return _manualTiltValid && _running;
            }
        }

        /// <summary>Max Available Stroke as read from the controller (0.9 until it is), which scales the full control travel limits.</summary>
        private double StrokeShare()
        {
            float stroke = Volatile.Read(ref _maxStroke);
            return float.IsNaN(stroke) ? 0.9 : Math.Max(0f, Math.Min(1f, stroke));
        }

        /// <summary>Half the actuator spacing along and across the rig (mm); a 1000 × 700 rig until read.</summary>
        private void RigHalves(out double halfLength, out double halfWidth)
        {
            float l = Volatile.Read(ref _rigLength), w = Volatile.Read(ref _rigWidth);
            halfLength = (float.IsNaN(l) || l < 100f ? 1000f : l) / 2.0;
            halfWidth = (float.IsNaN(w) || w < 100f ? 700f : w) / 2.0;
        }

        /// <summary>
        /// Tilt travel one axis reaches in full control at Max Available Stroke 1.0: where the controller's
        /// soft limit holds pitch or roll alone (bench 13 Nov 2026: 7.2° of pitch asked gave 49.5 mm,
        /// 10.6° of roll 51.0 mm).
        /// </summary>
        public const double AxisTravelMm = 50.0;

        /// <summary>
        /// How far the platform goes on each axis alone in full control, rounded down to 0.1: pitch and
        /// roll as the angles (°) that move an actuator <see cref="AxisTravelMm"/> × Max Available Stroke
        /// on this rig, heave (mm) as far as f6 is sent (unmeasured against Max Available Stroke). False
        /// until the rig size and a Max Available Stroke above 0 have been read.
        /// </summary>
        public bool TryAxisReach(out double pitchDegrees, out double rollDegrees, out double heaveMm)
        {
            float l = Volatile.Read(ref _rigLength), w = Volatile.Read(ref _rigWidth), stroke = Volatile.Read(ref _maxStroke);
            pitchDegrees = rollDegrees = heaveMm = 0.0;
            if (float.IsNaN(l) || l < 100f || float.IsNaN(w) || w < 100f || float.IsNaN(stroke) || stroke <= 0f) return false;
            double travel = AxisTravelMm * Math.Min(1f, stroke);
            pitchDegrees = FloorTenth(Math.Asin(Math.Min(1.0, travel / (l / 2.0))) * 180.0 / Math.PI);
            rollDegrees = FloorTenth(Math.Asin(Math.Min(1.0, travel / (w / 2.0))) * 180.0 / Math.PI);
            heaveMm = FloorTenth(HeaveScaleMm * HeaveMaxShare);
            return pitchDegrees > 0.0 && rollDegrees > 0.0;
        }

        private static double FloorTenth(double value) => Math.Floor(value * 10.0) / 10.0;

        /// <summary>Full control: multiplier on the engine vibration's frequency (1 = Motion Manager's 25–60 Hz).</summary>
        public void SetEngineVibrationPitch(float factor)
            => _enginePitch = float.IsNaN(factor) ? 1f : Math.Max(0.25f, Math.Min(4f, factor));
        private volatile float _enginePitch = 1f;

        /// <summary>Full control: height (mm) of a heave tick-over pulse made by the lane at low revs; 0 = none.</summary>
        public void SetEngineTickover(float mm)
            => _tickoverMm = float.IsNaN(mm) ? 0f : Math.Max(0f, Math.Min(3f, mm));
        // The pulse never exceeds TickoverMaxMm, whatever the start-up kick and throttle add; one pulse is at most TickoverMaxHeight of the strength.
        private const float TickoverMaxMm = 4f, TickoverMaxHeight = 1.15f;
        private volatile float _tickoverMm;
        private double _tickPhase;
        private long _lastStreamMs;
        private readonly Random _tickRandom = new Random();
        // Full control: last pose sent (f0, f1, f6) and the ease between a live pose and neutral frames.
        private const int PoseBlendMs = 2500;
        private const float EngineRunningRpm = 500f;
        private readonly float[] _poseSent = new float[3];
        private readonly float[] _poseBlendFrom = new float[3];
        private bool _poseLive;
        private long _poseBlendStartMs = -100_000;
        private float _tickHeight = 1f;
        private double _tickRate = 1.0, _tickDuty = 0.45;
        private bool _engineWasOn = true;   // armed only once the engine has been seen stopped
        private long _engineStartMs = -100_000;

        /// <summary>SimHub idle: keep game mode, stream neutral frames with the in-game flag clear.</summary>
        public void SetIdle(bool idle) => _idle = idle;

        // ------------------------------------------------------------ setup API (settings panel)

        /// <summary>The actuator on <paramref name="port"/> signals; run state stop follows after <see cref="IdentifyStopMs"/>.</summary>
        public void IdentifyPort(int port)
            => _requests.Enqueue(() =>
            {
                FlushIdentifyStop();
                Send(MozaMotionProtocol.BuildIdentifyPort(port));
                Send(MozaMotionProtocol.BuildRunStateRead());
                _identifyStopAtMs = _clock.ElapsedMilliseconds + IdentifyStopMs;
            });

        /// <summary>Send the stop owed to an identify-port now; false if none is pending.</summary>
        private bool FlushIdentifyStop()
        {
            if (_identifyStopAtMs < 0) return false;
            _identifyStopAtMs = -1;
            SendRunState(MotionRunState.Stop);
            return true;
        }

        /// <summary>
        /// Motion Manager's "Configure to Self-Test": armed mode, a role per populated port,
        /// port self-test (mode 8, each actuator moves in turn), then idle and a re-read.
        /// </summary>
        public void RunPortSelfTest(IReadOnlyDictionary<int, MotionCorner> rolesByPort)
        {
            var roles = new Dictionary<int, MotionCorner>();
            foreach (var kv in rolesByPort) roles[kv.Key] = kv.Value;
            _requests.Enqueue(() =>
            {
                if (_phase != MotionLanePhase.Ready && _phase != MotionLanePhase.Faulted) return;
                StartSequence(PortSelfTestSequence(roles));
            });
        }

        /// <summary>Travel self-check outside an engage (mode 7, then idle).</summary>
        public void RunTravelSelfCheck()
        {
            _requests.Enqueue(() =>
            {
                if (_phase != MotionLanePhase.Ready && _phase != MotionLanePhase.Faulted) return;
                StartSequence(TravelSelfCheckSequence());
            });
        }

        /// <summary>True once the controller reports mode 2 in manual mode; setpoints are sent only then.</summary>
        public bool ManualTestActive => _phase == MotionLanePhase.ManualTest && _modeCurrent == (int)MotionMode.ManualTest;

        /// <summary>Max Available Stroke (0..1). Write inferred from the 0x1F/04 read; read back.</summary>
        public void WriteMaxStroke(float value)
            => _requests.Enqueue(() =>
            {
                Send(MozaMotionProtocol.BuildGlobalWrite(MozaMotionProtocol.GlobalMaxStroke, value));
                Send(MozaMotionProtocol.BuildGlobalRead(MozaMotionProtocol.GlobalMaxStroke));
            });

        /// <summary>Actuator installation distances (mm). Write inferred from the 0x1F/08 read; read back.</summary>
        public void WriteRigDimensions(float lengthMm, float widthMm)
            => _requests.Enqueue(() =>
            {
                Send(MozaMotionProtocol.BuildRigDimensionsWrite(lengthMm, widthMm));
                Send(MozaMotionProtocol.BuildRigDimensionsRead());
            });

        /// <summary>
        /// The active profile's effect values, per <see cref="MozaMotionProtocol.EffectSlots"/>
        /// entry then road detail; null entries are left as the controller holds them, unless it
        /// holds no motion at all (<see cref="SeededEffect"/>). Written
        /// now if enrolled, otherwise once the next enrol has read the current values.
        /// <paramref name="tactile"/> (0..1, null = leave) is also written as the controller's
        /// Haptic Feedback Intensity; with <paramref name="engineStrength"/> it scales the
        /// engine vibration gains.
        /// </summary>
        public void SetDesiredEffects(MotionEffect?[] desired, float? engineStrength, float? tactile)
        {
            if (desired == null || desired.Length != MozaMotionProtocol.EffectSlots.Length + 1)
                throw new ArgumentException("one entry per effect slot plus road detail", nameof(desired));
            Volatile.Write(ref _desiredEffects, (MotionEffect?[])desired.Clone());
            Volatile.Write(ref _desiredEngineStrength, engineStrength ?? float.NaN);
            Volatile.Write(ref _desiredTactile, tactile ?? float.NaN);
            _requests.Enqueue(() => { _desiredPushes = 0; PushDesiredEffects(); });
        }

        /// <summary>
        /// Engine vibration scale: the profile's values, else the controller's haptic intensity
        /// and the strength of the "iRacing gt3" preset the base gains were captured with.
        /// </summary>
        private (float Strength, float Tactile) VibrationScale()
        {
            float s = Volatile.Read(ref _desiredEngineStrength);
            float t = Volatile.Read(ref _desiredTactile);
            if (float.IsNaN(t)) t = Volatile.Read(ref _hapticIntensity);
            return (float.IsNaN(s) ? DefaultEngineStrength : s, float.IsNaN(t) ? DefaultTactile : t);
        }

        /// <summary>
        /// Queue a write + readback for every desired value the controller doesn't hold.
        /// Re-run each second from the tick (capped) so a write the controller dropped is retried.
        /// </summary>
        private void PushDesiredEffects()
        {
            if (!_connection.IsConnected) return;
            if (_phase == MotionLanePhase.Enrolling || _phase == MotionLanePhase.Disconnected) return;
            if (_desiredPushes >= DesiredPushAttempts) return;
            var desired = Volatile.Read(ref _desiredEffects);
            int slots = MozaMotionProtocol.EffectSlots.Length;
            bool any = false;
            for (int i = 0; i <= slots; i++)
            {
                var target = desired?[i] ?? SeededEffect(i);
                if (!target.HasValue) continue;
                var want = target.Value;
                float curI = i < slots ? Volatile.Read(ref _effectIntensity[i]) : Volatile.Read(ref _roadIntensity);
                float curS = i < slots ? Volatile.Read(ref _effectSmoothness[i]) : Volatile.Read(ref _roadSmoothness);
                if (Math.Abs(curI - want.Intensity) < 0.001f && Math.Abs(curS - want.Smoothness) < 0.001f) continue;
                any = true;
                if (i < slots)
                {
                    _paced.Enqueue(MozaMotionProtocol.BuildEffectSlot(MozaMotionProtocol.EffectSlots[i], want.Intensity, want.Smoothness));
                    _paced.Enqueue(MozaMotionProtocol.BuildEffectSlotRead(MozaMotionProtocol.EffectSlots[i]));
                }
                else
                {
                    _paced.Enqueue(MozaMotionProtocol.BuildRoadDetail(want.Intensity, want.Smoothness));
                    _paced.Enqueue(MozaMotionProtocol.BuildRoadDetailRead());
                }
            }
            float tactile = Volatile.Read(ref _desiredTactile);
            if (!float.IsNaN(tactile) && !(Math.Abs(Volatile.Read(ref _hapticIntensity) - tactile) < 0.001f))
            {
                any = true;
                _paced.Enqueue(MozaMotionProtocol.BuildGlobalWrite(MozaMotionProtocol.GlobalHapticIntensity, tactile));
                _paced.Enqueue(MozaMotionProtocol.BuildGlobalRead(MozaMotionProtocol.GlobalHapticIntensity));
            }
            if (any) _desiredPushes++;
        }

        /// <summary>
        /// The default for effect <paramref name="index"/> (road detail = last) when this enrol found
        /// every motion slot at zero intensity; null otherwise. Road detail has no default: 0 is a
        /// normal setting for it.
        /// </summary>
        public MotionEffect? SeededEffect(int index)
            => _seedDefaultEffects && index >= 0 && index < DefaultEffects.Length ? DefaultEffects[index] : (MotionEffect?)null;

        private bool MotionSlotsBlank()
        {
            for (int i = 0; i < MozaMotionProtocol.EffectSlots.Length; i++)
                if (!(Volatile.Read(ref _effectIntensity[i]) == 0f)) return false;
            return true;
        }

        /// <summary>Motion Effects slider pair (0..1 each); the controller keeps it across power cycles. Read back.</summary>
        public void WriteLighting(byte zone, byte param, byte[] value)
            => _requests.Enqueue(() =>
            {
                Send(MozaMotionProtocol.BuildLightingWrite(zone, param, value));
                Send(MozaMotionProtocol.BuildLightingRead(zone, param));
            });

        public void ReadLighting(byte zone, byte param)
            => _requests.Enqueue(() => Send(MozaMotionProtocol.BuildLightingRead(zone, param)));

        public byte[]? GetLighting(byte zone, byte param)
            => _lighting.TryGetValue((zone, param), out var v) ? v : null;

        // ------------------------------------------------------------ snapshot

        public MotionControllerSnapshot Snapshot()
        {
            var s = new MotionControllerSnapshot
            {
                Present = IsPresent,
                Connected = _connection.IsConnected,
                PortName = _connection.LastPortName,
                Phase = _phase,
                FaultReason = _faultReason,
                ModelName = _model,
                HardwareId = _hwId,
                HardwareRevision = _hwRev,
                FirmwareVersion = _fw,
                HardwareVersion = _hw,
                Uid = _uid,
                SupportedActuators = _supported,
                PortCount = _portCount,
                ModeTarget = _modeTarget,
                ModeCurrent = _modeCurrent,
                Flags = (byte)_flags,
                RunState = _runState,
                ActuatorsPresent = _actuatorsPresent,
                ActuatorsEnrolled = _actuatorsEnrolled,
                SelfCheckPassed = _selfCheckPassed,
                MaxStroke = Nullable(Volatile.Read(ref _maxStroke)),
                HapticIntensity = Nullable(Volatile.Read(ref _hapticIntensity)),
                RigLengthMm = Nullable(Volatile.Read(ref _rigLength)),
                RigWidthMm = Nullable(Volatile.Read(ref _rigWidth)),
                FramesSent = Interlocked.Read(ref _framesSent),
            };
            var errors = new List<int>(_activeErrors.Keys);
            errors.Sort();
            s.ActiveErrorCodes = errors;
            var ports = new MotionPortSnapshot[MozaMotionProtocol.PortCount];
            for (int p = 1; p <= MozaMotionProtocol.PortCount; p++)
            {
                int present = Volatile.Read(ref _portPresent[p]);
                int role = Volatile.Read(ref _portRole[p]);
                ports[p - 1] = new MotionPortSnapshot
                {
                    Port = p,
                    Present = present < 0 ? (bool?)null : present != 0,
                    Slave = (byte)Volatile.Read(ref _portSlave[p]),
                    Role = role < 0 ? (MotionCorner?)null : (MotionCorner)role,
                    StatusWord = (uint)Interlocked.Read(ref _portWord[p]),
                };
            }
            s.Ports = ports;
            var effects = new MotionEffect?[MozaMotionProtocol.EffectSlots.Length];
            for (int i = 0; i < effects.Length; i++)
                effects[i] = Effect(Volatile.Read(ref _effectIntensity[i]), Volatile.Read(ref _effectSmoothness[i]));
            s.Effects = effects;
            s.RoadDetail = Effect(Volatile.Read(ref _roadIntensity), Volatile.Read(ref _roadSmoothness));
            s.RecentLog = _logRing.ToArray();
            return s;
        }

        private static float? Nullable(float v) => float.IsNaN(v) ? (float?)null : v;

        private static MotionEffect? Effect(float intensity, float smoothness)
            => float.IsNaN(intensity) || float.IsNaN(smoothness) ? (MotionEffect?)null : new MotionEffect(intensity, smoothness);

        /// <summary>
        /// Configuration problems that block an engage: controller absent, actuators missing,
        /// port map incomplete or duplicated, port configuration pending. Empty = ready.
        /// With the port closed this is what the last session found; an engage re-checks
        /// after enrolling.
        /// </summary>
        public IReadOnlyList<MotionConfigIssue> GetConfigurationErrors()
        {
            if (!_connection.IsConnected)
            {
                if (!IsPresent) return new[] { new MotionConfigIssue(MotionConfigIssueKind.NotConnected) };
                return _lastIssues;
            }
            if (_phase == MotionLanePhase.Enrolling)
                return EngagePending ? Array.Empty<MotionConfigIssue>() : new[] { new MotionConfigIssue(MotionConfigIssueKind.Enrolling) };
            return CurrentIssues();
        }

        private List<MotionConfigIssue> CurrentIssues()
        {
            var issues = new List<MotionConfigIssue>();
            var seen = new HashSet<int>();
            int populated = 0;
            for (int p = 1; p <= MozaMotionProtocol.PortCount; p++)
            {
                if (Volatile.Read(ref _portPresent[p]) != 1) continue;
                populated++;
                int role = Volatile.Read(ref _portRole[p]);
                if (role <= 0) issues.Add(new MotionConfigIssue(MotionConfigIssueKind.PortUnassigned, p));
                else if (!seen.Add(role)) issues.Add(new MotionConfigIssue(MotionConfigIssueKind.PortDuplicate, p, (MotionCorner)role));
            }
            int expected = _supported > 0 ? _supported : MozaMotionProtocol.SupportedActuators;
            if (populated < expected)
                issues.Add(new MotionConfigIssue(MotionConfigIssueKind.ActuatorsMissing, populated, expected: expected));
            if ((_flags & MozaMotionProtocol.FlagPortConfigPending) != 0 && _phase != MotionLanePhase.PortSelfTest)
                issues.Add(new MotionConfigIssue(MotionConfigIssueKind.PortConfigPending));
            return issues;
        }

        // ------------------------------------------------------------ worker

        // Held for each Tick, so Park's standby can't interleave with the worker's frames.
        private readonly object _tickLock = new object();

        private void WorkerLoop()
        {
            while (_running)
            {
                try { lock (_tickLock) Tick(); }
                catch (Exception ex) { MozaLog.Debug($"[AZOM/Motion] Worker: {ex.Message}"); }
                Thread.Sleep(2);
            }
        }

        private void Tick()
        {
            long now = _clock.ElapsedMilliseconds;
            if (_manualPlatformAtMs >= 0 && !(_manualDriven && _phase == MotionLanePhase.ManualTest))
            {
                _manualPlatformAtMs = -1;
                lock (_manualTiltGate) _manualTiltValid = false;
            }
            bool connected = _connection.IsConnected;
            if (!connected)
            {
                if (_wasConnected)
                {
                    _wasConnected = false;
                    bool streaming = _phase == MotionLanePhase.Game || _phase == MotionLanePhase.EnteringGame
                        || _phase == MotionLanePhase.ManualTest;
                    _sequence = null;
                    ResetDeviceState();
                    _phase = MotionLanePhase.Disconnected;
                    if (streaming) _faultReason = "Motion controller disconnected while running";
                    MozaLog.Info(_released ? "[AZOM/Motion] Port released" : "[AZOM/Motion] Controller disconnected");
                    _released = false;
                }
                while (_requests.TryDequeue(out _)) { }
                TryConnect(now);
                // Nothing holds the lane (the usual case with no controller): poll slowly.
                Thread.Sleep(Wanted ? 50 : Haptics.HapticsWorkerBase.IdleSleepMs);
                return;
            }
            if (!_wasConnected)
            {
                _wasConnected = true;
                ResetDeviceState();
                _phase = MotionLanePhase.Enrolling;
                StartSequence(EnrolSequence());
            }

            if (now - _lastHeartbeatMs >= HeartbeatMs)
            {
                _lastHeartbeatMs = now;
                Send(MozaMotionProtocol.BuildModePoll());
                Send(MozaMotionProtocol.BuildControllerStatus());
            }
            if (now - _lastPortPollMs >= PortPollMs)
            {
                _lastPortPollMs = now;
                // MM polls every port id for presence and the populated ports for status.
                for (int p = 1; p <= MozaMotionProtocol.PortCount; p++)
                {
                    Send(MozaMotionProtocol.BuildPresence(MozaMotionProtocol.PortDevice(p)));
                    if (Volatile.Read(ref _portPresent[p]) != 0)
                        Send(MozaMotionProtocol.BuildPortStatus(p));
                }
            }

            while (_requests.TryDequeue(out var request))
            {
                try { request(); }
                catch (Exception ex) { MozaLog.Debug($"[AZOM/Motion] Request: {ex.Message}"); }
            }
            if (_identifyStopAtMs >= 0 && now >= _identifyStopAtMs) FlushIdentifyStop();

            // The controller drops requests that arrive faster than ~13 ms apart.
            if (now >= _nextPacedMs && _paced.TryDequeue(out var paced))
            {
                Send(paced);
                _nextPacedMs = now + EnrolReadSpacingMs;
            }
            if (_paced.IsEmpty && now - _lastDesiredCheckMs >= DesiredCheckMs)
            {
                _lastDesiredCheckMs = now;
                PushDesiredEffects();
            }

            if (_sequence != null && now >= _sequenceWakeMs)
            {
                bool more;
                try { more = _sequence.MoveNext(); }
                catch (Exception ex) { more = false; Fault("sequence failed: " + ex.Message); }
                if (more) _sequenceWakeMs = now + Math.Max(0, _sequence!.Current);
                else _sequence = null;
            }

            if (_sequence == null && (_phase == MotionLanePhase.Ready || _phase == MotionLanePhase.Faulted))
            {
                var engage = Interlocked.Exchange(ref _pendingEngage, null);
                if (engage != null)
                {
                    _frameIntervalMs = Math.Max(5, engage.FrameIntervalMs);
                    _faultReason = null;
                    if (_manualWanted)
                    {
                        // SimHub's Manual control is already open: skip game mode, which it would
                        // only pass through; the lane enters it when Manual control closes.
                        _manualDriven = true;
                        Volatile.Write(ref _manualPose, null);
                        StartSequence(ManualTestSequence(fromGame: false));
                    }
                    else
                        StartSequence(EngageSequence());
                }
                else if (!Wanted)
                    StartSequence(ReleaseSequence());
            }

            if (_phase == MotionLanePhase.Game || _phase == MotionLanePhase.EnteringGame)
                StreamTick(now);
            if (_phase == MotionLanePhase.Game)
                WatchMode(now, StreamMode, _fullControl ? "full control" : "game");
            else if (_phase == MotionLanePhase.ManualTest && _manualDriven && _sequence == null)
                WatchMode(now, MotionMode.ManualTest, "manual");
            // The output's source changed between game telemetry and the SimHub pose while streaming: re-enter.
            if (_sequence == null && _phase == MotionLanePhase.Game && !_manualWanted && _fullControlWanted != _fullControl)
                StartSequence(SwitchStreamModeSequence());
            // SimHub's Manual control or Hop-in went on or off: swap game mode for manual mode and back.
            if (_sequence == null)
            {
                if (_manualWanted && _phase == MotionLanePhase.Game)
                {
                    _manualDriven = true;
                    Volatile.Write(ref _manualPose, null);
                    StartSequence(ManualTestSequence(fromGame: true));
                }
                else if (!_manualWanted && _manualDriven && _phase == MotionLanePhase.ManualTest)
                    StartSequence(ManualTestExitSequence());
            }
            if (_manualDriven && _sequence == null && ManualTestActive)
                ManualSetpointTick(now);
            if (_manualDriven && _phase == MotionLanePhase.ManualTest)
                ManualPlatformTick(now);
        }

        /// <summary>
        /// Manual mode: step the expected platform pose towards the setpoints sent, at the controller's
        /// ramp; level until mode 2 is active and while leaving it. Read by <see cref="TryManualPlatformTilt"/>.
        /// </summary>
        private void ManualPlatformTick(long now)
        {
            if (_manualPlatformAtMs < 0)
            {
                // Mode 3 levels the platform on the way in.
                _manualPlatform.Reset();
                _manualPlatformAtMs = now;
                lock (_manualTiltGate)
                {
                    _manualTiltPitch = _manualTiltRoll = 0.0;
                    _manualTiltValid = true;
                }
                return;
            }
            if (now - _manualPlatformAtMs < ManualPlatformStepMs) return;
            double dt = (now - _manualPlatformAtMs) / 1000.0;
            _manualPlatformAtMs = now;
            RigHalves(out double halfLength, out double halfWidth);
            double stroke = StrokeShare();
            bool active = ManualTestActive;
            double pitchMm = active ? ManualTravel(_manualSent[0], ManualTiltMmPerUnit, stroke) : 0.0;
            double rollMm = active ? ManualTravel(_manualSent[1], ManualTiltMmPerUnit, stroke) : 0.0;
            double heaveMm = active ? ManualTravel(_manualSent[2], ManualHeaveMmPerUnit, stroke) : 0.0;
            _manualPlatform.Step(TiltAngle(pitchMm, halfLength), TiltAngle(rollMm, halfWidth), heaveMm, dt,
                halfLength, halfWidth, stroke, ManualSpeedMmS, ManualAccelMmS2);
            double pitch = TiltAngle(_manualPlatform.PitchTravelMm, halfLength);
            double roll = TiltAngle(_manualPlatform.RollTravelMm, halfWidth);
            lock (_manualTiltGate)
            {
                _manualTiltPitch = pitch;
                _manualTiltRoll = roll;
            }
        }

        /// <summary>Manual mode: actuator travel (mm) the controller holds for a setpoint, after its soft limit.</summary>
        private static double ManualTravel(float setpoint, double mmPerUnit, double stroke)
            => stroke * PoseLimiter.Forward(mmPerUnit * setpoint, PoseLimiter.ControllerTiltScaleMm);

        private static double TiltAngle(double travelMm, double halfMm)
            => Math.Asin(Math.Max(-1.0, Math.Min(1.0, travelMm / halfMm)));

        /// <summary>
        /// Manual mode: send each axis's target when it has moved, at most every 100 ms; SimHub idle
        /// or a stale pose holds the centre. The controller ramps to each target at its own rate.
        /// </summary>
        private void ManualSetpointTick(long now)
        {
            if (now < _nextManualMs) return;
            _nextManualMs = now + ManualSetpointIntervalMs;
            var pose = Volatile.Read(ref _manualPose);
            bool fresh = pose != null && now - Interlocked.Read(ref _manualPosedAtMs) <= StaleFrameMs;
            for (int i = 0; i < ManualAxes.Length; i++)
            {
                float target = _idle || !fresh ? 0f : Math.Max(-1f, Math.Min(1f, pose![i]));
                if (float.IsNaN(target)) continue;
                if (Math.Abs(target - _manualSent[i]) < ManualSetpointStep
                    && !(target == 0f && _manualSent[i] != 0f)) continue;
                Send(MozaMotionProtocol.BuildManualSetpoint(ManualAxes[i], target));
                _manualSent[i] = target;
            }
        }

        /// <summary>Open the port when wanted and present; an engage that can't connect gives up.</summary>
        private void TryConnect(long now)
        {
            if (!Wanted || _isShuttingDown()) return;
            if (EngagePending && now - Interlocked.Read(ref _pendingEngageSinceMs) > EngageConnectTimeoutMs)
            {
                Volatile.Write(ref _pendingEngage, null);
                _faultReason = "Motion controller not found";
                MozaLog.Warn($"[AZOM/Motion] {_faultReason}");
                return;
            }
            if (now - _lastConnectAttemptMs < ConnectRetryMs) return;
            _lastConnectAttemptMs = now;
            if (!IsPresent) return;
            if (_connection.Connect())
            {
                // Leave Disconnected now; the next tick resets state and starts the enrol.
                _phase = MotionLanePhase.Enrolling;
                MozaLog.Info($"[AZOM/Motion] Connected to MOZA Motion Controller on {_connection.LastPortName}");
            }
        }

        private void StartSequence(IEnumerator<int> sequence)
        {
            _sequence = sequence;
            // An identify is stopped before anything else runs, as Motion Manager does.
            _sequenceWakeMs = FlushIdentifyStop() ? _clock.ElapsedMilliseconds + EnrolReadSpacingMs : 0;
        }

        private void StreamTick(long now)
        {
            if (now < _nextFrameMs) return;
            _nextFrameMs = now + _frameIntervalMs;
            MotionTelemetryFrame frame;
            var posted = Volatile.Read(ref _postedFrame);
            long age = now - Interlocked.Read(ref _postedAtMs);
            // Entry and stale data: neutral with the in-game flag set, as the prototype does.
            // SimHub idle: neutral with the flag clear, as MM does while the car is off track.
            if (_phase == MotionLanePhase.Game && _idle)
                frame = MotionTelemetryFrame.Neutral(inGame: false);
            else if (_phase != MotionLanePhase.Game || posted == null || age > StaleFrameMs)
                frame = MotionTelemetryFrame.Neutral(inGame: true);
            else
                frame = posted;
            // A posted frame is only followed in the shape this lane streams. The output posts the SimHub
            // pose as positions (mm of heave) for full control mode and raw game telemetry (heave as
            // acceleration) for game mode; around a source change the two can disagree for a few
            // ticks, and one mode's numbers must never go out in the other's frame.
            bool live = ReferenceEquals(frame, posted);
            if (live && frame.IsPosition != _fullControl)
            {
                frame = MotionTelemetryFrame.Neutral(inGame: true);
                live = false;
            }
            long dtMs = _lastStreamMs > 0 ? Math.Min(200, now - _lastStreamMs) : _frameIntervalMs;
            _lastStreamMs = now;
            float level = 1f, pitch = 1f;
            if (!_fullControl)
                _connection.SendStream(StreamKind.MotionTelemetry, MozaMotionProtocol.BuildTelemetryFrame(frame));
            else
            {
                // iRacing reports a few hundred rpm for a car that is not running yet (capture 13 Nov
                // 2026), so in full control mode the engine counts as running from EngineRunningRpm.
                bool engineRunning = frame.EngineRpm >= EngineRunningRpm;
                float tickMm = 0f, tickCeilingMm = 0f;
                level = 0f;
                if (engineRunning)
                {
                    pitch = _enginePitch;
                    tickMm = EngineTickover(frame, now, dtMs, out level, out tickCeilingMm);
                }
                // Only a live frame with the engine stopped arms the start-up kick: a pause, a stale feed
                // or SimHub idle (neutral frames) leaves it as it was, so resuming does not kick again.
                else if (live) _engineWasOn = false;
                FullControlPose(frame, live, now, dtMs, tickMm, tickCeilingMm, out float f0, out float f1, out float f6);
                // The posted frame is shared with the thread that built it: send a copy with the pose in.
                _connection.SendStream(StreamKind.MotionTelemetry, MozaMotionProtocol.BuildTelemetryFrame(frame, f0, f1, f6));
            }
            Interlocked.Increment(ref _framesSent);

            // Engine vibration rides along with live frames; when it stops, one zero-gain
            // frame silences the last tone.
            if (frame.EngineRpm >= 0)
            {
                var (strength, tactile) = VibrationScale();
                _connection.SendStream(StreamKind.MotionEngineVibration, MozaMotionProtocol.BuildEngineVibration(
                    MozaMotionProtocol.EngineVibrationHz(frame.EngineRpm), frame.Throttle, strength, tactile, pitch, level));
                _vibrating = true;
            }
            else if (_vibrating)
                SilenceVibration();
        }

        private static float Smoothstep(float x)
        {
            x = Math.Max(0f, Math.Min(1f, x));
            return x * x * (3f - 2f * x);
        }

        /// <summary>
        /// Full control engine effects for a running engine. The controller's engine vibration plays at the
        /// chosen pitch. With a tick-over strength set, a heave pulse made here, in step with the
        /// frames, covers low revs (gone between 40 % and 70 % of the redline) and the vibration
        /// fades in over it (<paramref name="vibrationLevel"/>: silent below 30 %, full from 55 %). A
        /// pulse rendered by SimHub's own engine effect is sampled at the 33 Hz frame rate and arrives
        /// uneven (capture 13 Nov 2026), hence the one made here. Returns the pulse's height (mm) on
        /// this frame; <paramref name="ceilingMm"/> is the most it can be at these revs, which the
        /// pose limiter keeps free so the pulse stays inside the travel.
        /// </summary>
        private float EngineTickover(MotionTelemetryFrame frame, long now, long dtMs, out float vibrationLevel, out float ceilingMm)
        {
            vibrationLevel = _tickoverMm > 0f ? Smoothstep((frame.EngineRpmFraction - 0.30f) / 0.25f) : 1f;
            float amp = _tickoverMm * (1f - Smoothstep((frame.EngineRpmFraction - 0.40f) / 0.30f));
            // Start-up: the first 2.5 s after the engine fires kick up to 2.5 times as hard.
            if (!_engineWasOn) { _engineStartMs = now; _engineWasOn = true; }
            long sinceStart = now - _engineStartMs;
            if (sinceStart < 2500) amp *= 1f + 1.5f * (1f - sinceStart / 2500f);
            // Load: up to 40 % more with the throttle open.
            amp *= 1f + 0.4f * Math.Max(0f, Math.Min(1f, frame.Throttle));
            ceilingMm = Math.Min(TickoverMaxMm, amp * TickoverMaxHeight);
            if (amp <= 0f) return 0f;
            // Pulse rate follows the revs (about 7 Hz at a 1600 rpm idle), within what 33 frames a
            // second can draw. Each pulse gets its own height and length so it does not drone.
            double hz = Math.Max(4.0, Math.Min(11.0, frame.EngineRpm / 230.0)) * _tickRate;
            _tickPhase += hz * dtMs / 1000.0;
            if (_tickPhase >= 1.0)
            {
                _tickPhase %= 1.0;
                _tickHeight = 0.65f + (TickoverMaxHeight - 0.65f) * (float)_tickRandom.NextDouble();
                _tickRate = 0.88 + 0.24 * _tickRandom.NextDouble();
                _tickDuty = 0.35 + 0.2 * _tickRandom.NextDouble();
            }
            return _tickPhase < _tickDuty ? Math.Min(TickoverMaxMm, amp * _tickHeight) : 0f;
        }

        /// <summary>
        /// The pose to send in full control mode for this frame. A change of source (live pose to neutral frames
        /// and back: game start, pause, exit, SimHub idle, stale data, a frame of the wrong shape) is
        /// eased over <see cref="PoseBlendMs"/>, since the controller follows whatever it is sent.
        /// Then the travel, speed and acceleration limits (<see cref="PoseLimiter"/>), with
        /// <paramref name="tickCeilingMm"/> of travel kept free for the tick-over pulse, or with Max
        /// performance only each angle's own bound. Heave, pulse included, goes through the inverse
        /// of the controller's soft limit.
        /// </summary>
        private void FullControlPose(MotionTelemetryFrame frame, bool live, long now, long dtMs, float tickMm, float tickCeilingMm,
            out float f0, out float f1, out float f6)
        {
            if (live != _poseLive)
            {
                _poseLive = live;
                _poseBlendStartMs = now;
                Array.Copy(_poseSent, _poseBlendFrom, 3);
            }
            bool maxPerformance = _maxPerformance;
            if (maxPerformance != _maxPerformanceApplied)
            {
                _maxPerformanceApplied = maxPerformance;
                // Into Max performance: ease from the pose last sent to the unlimited one. Back out, the
                // limiter carries on from the pose and speed Follow kept.
                if (maxPerformance)
                {
                    _poseBlendStartMs = now;
                    _poseBlendFrom[0] = (float)_poseLimiter.Pitch;
                    _poseBlendFrom[1] = (float)_poseLimiter.Roll;
                    _poseBlendFrom[2] = (float)_poseLimiter.HeaveMm;
                }
            }
            float p = frame.Fields[0], r = frame.Fields[1], h = frame.Fields[6];
            long since = now - _poseBlendStartMs;
            if (since < PoseBlendMs)
            {
                float k = Smoothstep(since / (float)PoseBlendMs);
                p = _poseBlendFrom[0] + (p - _poseBlendFrom[0]) * k;
                r = _poseBlendFrom[1] + (r - _poseBlendFrom[1]) * k;
                h = _poseBlendFrom[2] + (h - _poseBlendFrom[2]) * k;
            }
            _poseSent[0] = p; _poseSent[1] = r; _poseSent[2] = h;

            RigHalves(out double halfLength, out double halfWidth);
            double stroke = StrokeShare();
            if (maxPerformance)
            {
                // As posted: only each angle's own bound (65 mm at an actuator), no combined travel or rate cap.
                double maxPitch = Math.Asin(Math.Min(1.0, MaxPerformanceAxisTravelMm / halfLength));
                double maxRoll = Math.Asin(Math.Min(1.0, MaxPerformanceAxisTravelMm / halfWidth));
                _poseLimiter.Follow(Math.Max(-maxPitch, Math.Min(maxPitch, p)), Math.Max(-maxRoll, Math.Min(maxRoll, r)), h,
                    dtMs / 1000.0, halfLength, halfWidth, stroke);
            }
            else
            {
                _poseLimiter.Step(p, r, h, dtMs / 1000.0, halfLength, halfWidth, stroke,
                    PoseLimiter.SafeMaxSpeedMmS, PoseLimiter.SafeMaxAccelMmS2, tickCeilingMm);
                // While a shrunk travel is still being moved into, the pulse gets only the room left.
                tickMm = Math.Min(tickMm, (float)_poseLimiter.FreeTravelMm(stroke));
            }
            f0 = (float)_poseLimiter.Pitch;
            f1 = (float)_poseLimiter.Roll;
            f6 = (float)PoseLimiter.Inverse(_poseLimiter.HeaveMm + tickMm, HeaveScaleMm, HeaveMaxShare);
        }

        /// <summary>Front-to-rear actuator spacing as read from the controller (mm); null until read or below 100 mm.</summary>
        public double? RigLengthReadMm
        {
            get
            {
                float l = Volatile.Read(ref _rigLength);
                return float.IsNaN(l) || l < 100f ? (double?)null : l;
            }
        }

        private void SilenceVibration()
        {
            _vibrating = false;
            _connection.SendStream(StreamKind.MotionEngineVibration,
                MozaMotionProtocol.BuildEngineVibrationSilent());
        }

        private void WatchMode(long now, MotionMode mode, string name)
        {
            if (_modeCurrent == (int)mode) { _modeLostSinceMs = -1; return; }
            if (_modeLostSinceMs < 0) { _modeLostSinceMs = now; return; }
            if (now - _modeLostSinceMs > ModeLossToleranceMs)
                Fault($"controller left {name} mode (mode {_modeCurrent}, flags 0x{_flags:X2}{ErrorSuffix()})");
        }

        private string ErrorSuffix()
        {
            var keys = new List<int>(_activeErrors.Keys);
            return keys.Count == 0 ? "" : ", errors " + string.Join(",", keys);
        }

        private void Fault(string reason)
        {
            _faultReason = reason;
            _phase = MotionLanePhase.Faulted;
            _manualDriven = false;
            _sequence = null;
            MozaLog.Warn($"[AZOM/Motion] {reason}");
        }

        private void Send(byte[] frame)
        {
            if (_connection.IsConnected) _connection.Send(frame);
        }

        private void SendRunState(MotionRunState sub)
        {
            Send(MozaMotionProtocol.BuildRunState(sub));
            Send(MozaMotionProtocol.BuildRunStateRead());
        }

        private void ResetDeviceState()
        {
            _modeTarget = _modeCurrent = -1;
            _flags = 0;
            _runState = -1;
            _selfCheckPassed = false;
            _countsSeen = false;
            _model = _hwId = _hwRev = _fw = _hw = _uid = string.Empty;
            Volatile.Write(ref _maxStroke, float.NaN);
            Volatile.Write(ref _hapticIntensity, float.NaN);
            Volatile.Write(ref _rigLength, float.NaN);
            Volatile.Write(ref _rigWidth, float.NaN);
            Interlocked.Exchange(ref _portRolesSeen, 0);
            for (int p = 0; p <= MozaMotionProtocol.PortCount; p++)
            {
                Volatile.Write(ref _portPresent[p], -1);
                Volatile.Write(ref _portRole[p], -1);
                Interlocked.Exchange(ref _portWord[p], 0);
            }
            ResetEffects();
            _seedDefaultEffects = false;
            _desiredPushes = 0;
            _vibrating = false;
            while (_paced.TryDequeue(out _)) { }
            _activeErrors.Clear();
            _logPartial.Clear();
            _modeLostSinceMs = -1;
            _manualDriven = false;
            _identifyStopAtMs = -1;
        }

        private void ResetEffects()
        {
            for (int i = 0; i < _effectIntensity.Length; i++)
            {
                Volatile.Write(ref _effectIntensity[i], float.NaN);
                Volatile.Write(ref _effectSmoothness[i], float.NaN);
            }
            Volatile.Write(ref _roadIntensity, float.NaN);
            Volatile.Write(ref _roadSmoothness, float.NaN);
        }

        // ------------------------------------------------------------ sequences (yield = wait ms)

        // The controller answers about one request per 13 ms and drops what overflows its
        // queue; Motion Manager re-sends unanswered reads every ~500 ms.
        private IEnumerator<int> EnrolSequence()
        {
            var reads = new List<(byte[] Frame, Func<bool>? Answered)>();
            foreach (var probe in MozaMotionProtocol.BuildIdentityProbes())
                reads.Add((probe, IdentityAnswered(probe)));
            reads.Add((MozaMotionProtocol.BuildCountsRead(), () => _countsSeen));
            reads.Add((MozaMotionProtocol.BuildModePoll(), () => _modeCurrent >= 0));
            reads.Add((MozaMotionProtocol.BuildRunStateRead(), () => _runState >= 0));
            reads.Add((MozaMotionProtocol.BuildGlobalRead(MozaMotionProtocol.GlobalMaxStroke),
                () => !float.IsNaN(Volatile.Read(ref _maxStroke))));
            reads.Add((MozaMotionProtocol.BuildGlobalRead(MozaMotionProtocol.GlobalHapticIntensity),
                () => !float.IsNaN(Volatile.Read(ref _hapticIntensity))));
            reads.Add((MozaMotionProtocol.BuildRigDimensionsRead(), () => !float.IsNaN(Volatile.Read(ref _rigLength))));
            for (int i = 0; i < MozaMotionProtocol.EffectSlots.Length; i++)
            {
                int idx = i;
                reads.Add((MozaMotionProtocol.BuildEffectSlotRead(MozaMotionProtocol.EffectSlots[idx]),
                    () => !float.IsNaN(Volatile.Read(ref _effectSmoothness[idx]))));
            }
            reads.Add((MozaMotionProtocol.BuildRoadDetailRead(), () => !float.IsNaN(Volatile.Read(ref _roadSmoothness))));
            for (int p = 1; p <= MozaMotionProtocol.PortCount; p++)
            {
                int port = p, bit = 1 << p;
                reads.Add((MozaMotionProtocol.BuildPortStatus(port), () => Volatile.Read(ref _portPresent[port]) != -1));
                reads.Add((MozaMotionProtocol.BuildPortRoleRead(port), () => (Volatile.Read(ref _portRolesSeen) & bit) != 0));
            }

            var enrol = ReadUntilAnswered(reads, "Enrol");
            while (enrol.MoveNext()) yield return enrol.Current;

            // MM ends its connect push with run-state stop and device type 1.
            SendRunState(MotionRunState.Stop);
            Send(MozaMotionProtocol.BuildDeviceType());
            _lastIssues = CurrentIssues();
            // Zero intensity on every slot: the controller moves nothing.
            _seedDefaultEffects = MotionSlotsBlank();
            _phase = MotionLanePhase.Ready;
            MozaLog.Info($"[AZOM/Motion] Enrolled {_model} fw {_fw}, mode {_modeCurrent}, "
                + $"{CountPresent()} actuators");
            if (_seedDefaultEffects)
                MozaLog.Info("[AZOM/Motion] Controller holds no motion effects; defaults apply where the profile sets none");
            PushDesiredEffects();
        }

        /// <summary>
        /// Send each read spaced, re-send the unanswered every <see cref="EnrolRetryMs"/> until all are
        /// answered or <see cref="EnrolTimeoutMs"/>; a null check means the read is sent once.
        /// </summary>
        private IEnumerator<int> ReadUntilAnswered(List<(byte[] Frame, Func<bool>? Answered)> reads, string label)
        {
            long deadline = _clock.ElapsedMilliseconds + EnrolTimeoutMs;
            for (bool first = true; ; first = false)
            {
                foreach (var (frame, answered) in reads)
                {
                    if (answered == null ? !first : answered()) continue;
                    Send(frame);
                    yield return EnrolReadSpacingMs;
                }
                long retryAt = _clock.ElapsedMilliseconds + EnrolRetryMs;
                while (!AllAnswered(reads) && _clock.ElapsedMilliseconds < retryAt)
                    yield return 20;
                if (AllAnswered(reads) || _clock.ElapsedMilliseconds >= deadline) break;
            }
            if (!AllAnswered(reads))
            {
                var missing = new List<string>();
                foreach (var (frame, answered) in reads)
                    if (answered != null && !answered()) missing.Add(BitConverter.ToString(frame).Replace("-", ""));
                MozaLog.Debug($"[AZOM/Motion] {label} reads unanswered: {string.Join(" ", missing)}");
            }
        }

        private static bool AllAnswered(List<(byte[] Frame, Func<bool>? Answered)> reads)
        {
            foreach (var (_, answered) in reads)
                if (answered != null && !answered()) return false;
            return true;
        }

        /// <summary>Completion check for an identity probe; null = no tracked reply, sent once.</summary>
        private Func<bool>? IdentityAnswered(byte[] probe)
        {
            byte arg = probe.Length > 5 ? probe[4] : (byte)0;
            switch (probe[2])
            {
                case 0x04: return () => _fw.Length != 0;
                case 0x05: return () => _hw.Length != 0;
                case 0x06: return () => _uid.Length != 0;
                case 0x07: return () => _model.Length != 0;
                case 0x08 when arg == 1: return () => _hwId.Length != 0;
                case 0x08 when arg == 2: return () => _hwRev.Length != 0;
                default: return null;
            }
        }

        private int CountPresent()
        {
            int n = 0;
            for (int p = 1; p <= MozaMotionProtocol.PortCount; p++)
                if (Volatile.Read(ref _portPresent[p]) == 1) n++;
            return n;
        }

        private IEnumerator<int> EngageSequence()
        {
            // The port may have opened just for this engage, so the setup is first known here.
            var issues = CurrentIssues();
            if (issues.Count > 0)
            {
                Fault("configuration: " + string.Join("; ", issues));
                yield break;
            }

            if (!_selfCheckPassed)
            {
                _phase = MotionLanePhase.SelfChecking;
                _selfCheckSeen = false;
                MozaLog.Info("[AZOM/Motion] Travel self-check");
                Send(MozaMotionProtocol.BuildSetMode(MotionMode.TravelSelfCheck));
                long deadline = _clock.ElapsedMilliseconds + SelfCheckTimeoutMs;
                while (!_selfCheckSeen)
                {
                    if (_clock.ElapsedMilliseconds > deadline) { Fault("travel self-check did not report success"); yield break; }
                    yield return 20;
                }
                yield return 300;
            }

            // Prototype-proven entry: stream neutral frames and repeat set-mode 1 until the
            // controller reports mode 1 (it passes through 5/3); run state 03 after ~300 ms.
            // Full control (11) is entered the same way (bench 12 Nov 2026: passes through 3, ~3.5 s).
            _phase = MotionLanePhase.EnteringGame;
            _fullControl = _fullControlWanted;
            var target = StreamMode;
            // Mode 3 on the way in levels the platform, so the limiter starts from a level pose.
            _poseLimiter.Reset();
            Array.Clear(_poseSent, 0, 3);
            _poseLive = false;
            _maxPerformanceApplied = _maxPerformance;
            _nextFrameMs = 0;
            long start = _clock.ElapsedMilliseconds;
            bool runSent = false;
            while (_modeCurrent != (int)target)
            {
                long elapsed = _clock.ElapsedMilliseconds - start;
                if (elapsed > GameEntryTimeoutMs) { Fault($"controller did not enter {(_fullControl ? "full control" : "game")} mode (mode {_modeCurrent}{ErrorSuffix()})"); yield break; }
                Send(MozaMotionProtocol.BuildSetMode(target));
                if (!runSent && elapsed > 300) { SendRunState(MotionRunState.Run); runSent = true; }
                yield return 33;
            }
            if (!runSent) SendRunState(MotionRunState.Run);
            _modeLostSinceMs = -1;
            _phase = MotionLanePhase.Game;
            MozaLog.Info(_fullControl ? "[AZOM/Motion] Full control mode (SimHub pose as positions)" : "[AZOM/Motion] Game mode");
        }

        /// <summary>
        /// Game mode to full control mode or back while streaming. A cold entry reaches either mode through
        /// mode 3 (return to centre), which levels the platform; whether the controller does that by
        /// itself between modes 1 and 11 is not known, and full control starts from a level pose. So level
        /// explicitly first, as leaving game mode for manual mode does: hold, mode 3, wait for the
        /// actuators, then the normal entry.
        /// </summary>
        private IEnumerator<int> SwitchStreamModeSequence()
        {
            // Neutral frames keep streaming in this phase (StreamTick), as they do on a cold entry.
            _phase = MotionLanePhase.EnteringGame;
            SendRunState(MotionRunState.Hold);
            Send(MozaMotionProtocol.BuildSetMode(MotionMode.PositionCalibration));
            long deadline = _clock.ElapsedMilliseconds + ManualModeTimeoutMs;
            while (_modeCurrent != (int)MotionMode.PositionCalibration)
            {
                if (_clock.ElapsedMilliseconds > deadline) { Fault($"controller did not reach the ready position (mode {_modeCurrent}{ErrorSuffix()})"); yield break; }
                yield return 50;
            }
            yield return ManualActuatorSettleMs;
            var engage = EngageSequence();
            while (engage.MoveNext()) yield return engage.Current;
        }

        private IEnumerator<int> DisengageSequence()
        {
            _phase = MotionLanePhase.Disengaging;
            _manualDriven = false;
            _connection.ClearStreamSlots((int)StreamKind.MotionTelemetry, 2);
            // Motion Manager's last 0x22/09 when it leaves game mode has every gain at zero.
            if (_vibrating)
            {
                _vibrating = false;
                Send(MozaMotionProtocol.BuildEngineVibrationSilent());
            }
            SendRunState(MotionRunState.Stop);
            yield return 50;
            Send(MozaMotionProtocol.BuildSetMode(MotionMode.Standby));
            long deadline = _clock.ElapsedMilliseconds + StandbyTimeoutMs;
            while (_modeCurrent != (int)MotionMode.Standby && _clock.ElapsedMilliseconds < deadline)
                yield return 50;
            _phase = MotionLanePhase.Ready;
            MozaLog.Info($"[AZOM/Motion] Disengaged (mode {_modeCurrent})");
        }

        /// <summary>Nothing holds the lane: standby (as Motion Manager's Close), then close the port.</summary>
        private IEnumerator<int> ReleaseSequence()
        {
            _phase = MotionLanePhase.Disengaging;
            if (_modeCurrent != (int)MotionMode.Standby)
            {
                SendRunState(MotionRunState.Stop);
                yield return 50;
                Send(MozaMotionProtocol.BuildSetMode(MotionMode.Standby));
                long deadline = _clock.ElapsedMilliseconds + StandbyTimeoutMs;
                while (_modeCurrent != (int)MotionMode.Standby && _clock.ElapsedMilliseconds < deadline)
                    yield return 50;
            }
            if (Wanted)
            {
                _phase = MotionLanePhase.Ready;
                yield break;
            }
            _lastIssues = CurrentIssues();
            _released = true;
            _connection.Disconnect();
        }

        private IEnumerator<int> TravelSelfCheckSequence()
        {
            _phase = MotionLanePhase.SelfChecking;
            _selfCheckSeen = false;
            Send(MozaMotionProtocol.BuildSetMode(MotionMode.TravelSelfCheck));
            long deadline = _clock.ElapsedMilliseconds + SelfCheckTimeoutMs;
            while (!_selfCheckSeen)
            {
                if (_clock.ElapsedMilliseconds > deadline) { Fault("travel self-check did not report success"); yield break; }
                yield return 20;
            }
            yield return 300;
            Send(MozaMotionProtocol.BuildSetMode(MotionMode.Idle));
            _phase = MotionLanePhase.Ready;
        }

        /// <summary>
        /// Into manual mode as Motion Manager does it (capture 2026-11-11): Start = self-check (mode 7),
        /// mode 0, run state hold, mode 3; ticking "Manual Motion Test" = mode 2. Leaving game mode
        /// skips straight to hold + mode 3, the mode the controller passes through on the way into
        /// game mode.
        /// </summary>
        private IEnumerator<int> ManualTestSequence(bool fromGame)
        {
            // Same port-setup gate as EngageSequence; from game mode it already passed.
            if (!fromGame)
            {
                var issues = CurrentIssues();
                if (issues.Count > 0)
                {
                    Fault("configuration: " + string.Join("; ", issues));
                    yield break;
                }
            }
            _phase = MotionLanePhase.ManualTest;
            Array.Clear(_manualSent, 0, _manualSent.Length);
            _nextManualMs = 0;
            if (fromGame)
            {
                _connection.ClearStreamSlots((int)StreamKind.MotionTelemetry, 2);
                if (_vibrating) SilenceVibration();
                MozaLog.Info("[AZOM/Motion] Manual mode: leaving game mode");
            }
            if (!_selfCheckPassed)
            {
                _selfCheckSeen = false;
                MozaLog.Info("[AZOM/Motion] Manual mode: travel self-check");
                Send(MozaMotionProtocol.BuildSetMode(MotionMode.TravelSelfCheck));
                long checkDeadline = _clock.ElapsedMilliseconds + SelfCheckTimeoutMs;
                while (!_selfCheckSeen)
                {
                    if (_clock.ElapsedMilliseconds > checkDeadline) { Fault("travel self-check did not report success"); yield break; }
                    yield return 20;
                }
                yield return 300;
            }
            if (!fromGame)
            {
                Send(MozaMotionProtocol.BuildSetMode(MotionMode.Idle));
                yield return 30;
            }
            SendRunState(MotionRunState.Hold);
            if (!fromGame) yield return 15;
            Send(MozaMotionProtocol.BuildSetMode(MotionMode.PositionCalibration));
            long deadline = _clock.ElapsedMilliseconds + ManualModeTimeoutMs;
            while (_modeCurrent != (int)MotionMode.PositionCalibration)
            {
                if (_clock.ElapsedMilliseconds > deadline) { Fault($"controller did not reach the ready position (mode {_modeCurrent}{ErrorSuffix()})"); yield break; }
                yield return 50;
            }
            yield return ManualActuatorSettleMs;

            Send(MozaMotionProtocol.BuildSetMode(MotionMode.ManualTest));
            deadline = _clock.ElapsedMilliseconds + ManualModeTimeoutMs;
            long resendAt = _clock.ElapsedMilliseconds + 1_000;
            while (_modeCurrent != (int)MotionMode.ManualTest)
            {
                if (_clock.ElapsedMilliseconds > deadline) { Fault($"controller did not enter manual mode (mode {_modeCurrent}{ErrorSuffix()})"); yield break; }
                if (_clock.ElapsedMilliseconds >= resendAt)
                {
                    Send(MozaMotionProtocol.BuildSetMode(MotionMode.ManualTest));
                    resendAt = _clock.ElapsedMilliseconds + 1_000;
                }
                yield return 50;
            }
            _modeLostSinceMs = -1;
            MozaLog.Info("[AZOM/Motion] Manual mode (SimHub Manual control / Hop-in)");
        }

        /// <summary>
        /// Out of manual mode as Motion Manager's toggle off does (mode 3, the ready position), then
        /// the normal engage into game mode. One sequence, so an output stop replaces all of it.
        /// </summary>
        private IEnumerator<int> ManualTestExitSequence()
        {
            Send(MozaMotionProtocol.BuildSetMode(MotionMode.PositionCalibration));
            long deadline = _clock.ElapsedMilliseconds + ManualModeTimeoutMs;
            while (_modeCurrent != (int)MotionMode.PositionCalibration && _clock.ElapsedMilliseconds < deadline)
                yield return 50;
            _manualDriven = false;
            MozaLog.Info($"[AZOM/Motion] Manual mode off (mode {_modeCurrent})");
            var engage = EngageSequence();
            while (engage.MoveNext()) yield return engage.Current;
        }

        private IEnumerator<int> PortSelfTestSequence(Dictionary<int, MotionCorner> roles)
        {
            _phase = MotionLanePhase.PortSelfTest;
            Send(MozaMotionProtocol.BuildSetMode(MotionMode.Armed));
            yield return 20;
            foreach (var kv in roles)
            {
                Send(MozaMotionProtocol.BuildPortRoleWrite(kv.Key, kv.Value));
                Send(MozaMotionProtocol.BuildPortRoleRead(kv.Key));
                yield return 1000;
            }
            _portTestFailedAxes = null;
            _portMapCount = -1;
            Send(MozaMotionProtocol.BuildSetMode(MotionMode.PortSelfTest));

            // Each actuator moves in turn (~14 s). A map that checks out is stored and flag 0x20
            // clears. One that doesn't logs "<Front|Back>_Axis Failed", the controller stores an
            // empty map (Param 27 written last) and stays in mode 8 with the flag set.
            long deadline = _clock.ElapsedMilliseconds + PortSelfTestTimeoutMs;
            bool pendingSeen = false;
            string? failure = null;
            while (true)
            {
                bool pending = (_flags & MozaMotionProtocol.FlagPortConfigPending) != 0;
                if (_modeCurrent == (int)MotionMode.PortSelfTest && pending) pendingSeen = true;
                if (pendingSeen && !pending) break;
                string? failedAxes = _portTestFailedAxes;
                bool timedOut = _clock.ElapsedMilliseconds > deadline;
                if (failedAxes != null && (_portMapCount >= 0 || timedOut))
                {
                    failure = $"port self-test: {failedAxes} axis check failed";
                    break;
                }
                if (timedOut) { failure = "port self-test did not finish"; break; }
                yield return 50;
            }
            // MM returns to idle after the test; a failed one otherwise leaves the controller in mode 8.
            Send(MozaMotionProtocol.BuildSetMode(MotionMode.Idle));
            yield return 100;
            // Fresh role reads: a failed test leaves the controller's map empty.
            Interlocked.Exchange(ref _portRolesSeen, 0);
            var reads = new List<(byte[] Frame, Func<bool>? Answered)>();
            for (int p = 1; p <= MozaMotionProtocol.PortCount; p++)
            {
                int bit = 1 << p;
                reads.Add((MozaMotionProtocol.BuildPortRoleRead(p), () => (Volatile.Read(ref _portRolesSeen) & bit) != 0));
            }
            reads.Add((MozaMotionProtocol.BuildRigDimensionsRead(), null));
            var reread = ReadUntilAnswered(reads, "Port self-test");
            while (reread.MoveNext()) yield return reread.Current;
            if (failure != null) { Fault(failure); yield break; }
            _phase = MotionLanePhase.Ready;
            MozaLog.Info("[AZOM/Motion] Port self-test finished");
        }

        // ------------------------------------------------------------ inbound (dispatch thread)

        private void OnMessage(byte[] d)
        {
            if (d == null || d.Length < 2) return;
            try { Parse(d); }
            catch (Exception ex) { MozaLog.Debug($"[AZOM/Motion] Parse: {ex.Message}"); }
        }

        private void Parse(byte[] d)
        {
            if (MozaMotionProtocol.TryParseLogFragment(d, out byte src, out string text)) { OnLog(src, text); return; }
            if (MozaMotionProtocol.TryParseNotification(d, out byte b1, out byte code, out byte b3))
            {
                if (d[1] == MozaMotionProtocol.ReplyController)
                    _connection.SendPriority(MozaMotionProtocol.BuildNotificationAck(b1, code, b3));
                return;
            }
            if (MozaMotionProtocol.TryParseMode(d, out byte target, out byte current, out byte flags))
            {
                _modeTarget = target;
                _modeCurrent = current;
                _flags = flags;
                if (current == (byte)MotionMode.Standby || (flags & MozaMotionProtocol.FlagTopologyChanged) != 0)
                    _selfCheckPassed = false;
                return;
            }
            if (MozaMotionProtocol.TryParseControllerStatus(d, out _, out byte present, out byte enrolled, out _))
            {
                _actuatorsPresent = present;
                _actuatorsEnrolled = enrolled;
                return;
            }
            if (MozaMotionProtocol.TryParsePortStatus(d, out int port, out bool portPresent, out byte slave, out uint word))
            {
                if (port < 1 || port > MozaMotionProtocol.PortCount) return;
                Volatile.Write(ref _portPresent[port], portPresent ? 1 : 0);
                Volatile.Write(ref _portSlave[port], slave);
                Interlocked.Exchange(ref _portWord[port], word);
                return;
            }
            if (MozaMotionProtocol.TryParseRunState(d, out byte sub)) { _runState = sub; return; }
            if (MozaMotionProtocol.TryParsePortRole(d, out int rolePort, out byte role))
            {
                if (rolePort < 1 || rolePort > MozaMotionProtocol.PortCount) return;
                Volatile.Write(ref _portRole[rolePort], role);
                int bit = 1 << rolePort, seen;
                do { seen = Volatile.Read(ref _portRolesSeen); }
                while (Interlocked.CompareExchange(ref _portRolesSeen, seen | bit, seen) != seen);
                return;
            }
            if (MozaMotionProtocol.TryParseGlobal(d, out byte index, out float value))
            {
                if (index == MozaMotionProtocol.GlobalMaxStroke) Volatile.Write(ref _maxStroke, value);
                else if (index == MozaMotionProtocol.GlobalHapticIntensity) Volatile.Write(ref _hapticIntensity, value);
                return;
            }
            if (MozaMotionProtocol.TryParseRigDimensions(d, out float length, out float width))
            {
                Volatile.Write(ref _rigLength, length);
                Volatile.Write(ref _rigWidth, width);
                return;
            }
            if (MozaMotionProtocol.TryParseCounts(d, out byte supported, out byte ports))
            {
                _supported = supported;
                _portCount = ports;
                _countsSeen = true;
                return;
            }
            if (MozaMotionProtocol.TryParseEffectSlot(d, out byte slot, out float intensity, out float smoothness))
            {
                int idx = Array.IndexOf(MozaMotionProtocol.EffectSlots, slot);
                if (idx < 0) return;
                Volatile.Write(ref _effectIntensity[idx], intensity);
                Volatile.Write(ref _effectSmoothness[idx], smoothness);
                return;
            }
            if (MozaMotionProtocol.TryParseRoadDetail(d, out float roadIntensity, out float roadSmoothness))
            {
                Volatile.Write(ref _roadIntensity, roadIntensity);
                Volatile.Write(ref _roadSmoothness, roadSmoothness);
                return;
            }
            if (MozaMotionProtocol.TryParseLighting(d, out byte zone, out byte param, out byte[] lightValue))
            {
                _lighting[(zone, param)] = lightValue;
                return;
            }
            if (d[1] == MozaMotionProtocol.ReplyController) ParseIdentity(d);
        }

        private void ParseIdentity(byte[] d)
        {
            switch (d[0])
            {
                case 0x84 when d.Length >= 5: _fw = $"{d[3]}.{d[4]}"; break;
                case 0x85 when d.Length >= 5: _hw = $"{d[3]}.{d[4]}"; break;
                case 0x86 when d.Length >= 14: _uid = BitConverter.ToString(d, 2, 12).Replace("-", ""); break;
                case 0x87 when d.Length >= 3 && d[2] == 0x01: _model = MozaMotionProtocol.IdentityString(d); break;
                case 0x88 when d.Length >= 3 && d[2] == 0x01: _hwId = MozaMotionProtocol.IdentityString(d); break;
                case 0x88 when d.Length >= 3 && d[2] == 0x02: _hwRev = MozaMotionProtocol.IdentityString(d); break;
            }
        }

        private void OnLog(byte source, string fragment)
        {
            string buffered = _logPartial.TryGetValue(source, out var prev) ? prev + fragment : fragment;
            int nl;
            while ((nl = buffered.IndexOf('\n')) >= 0)
            {
                string line = buffered.Substring(0, nl).TrimEnd('\r');
                buffered = buffered.Substring(nl + 1);
                OnLogLine(source, line);
            }
            _logPartial[source] = buffered.Length > 512 ? buffered.Substring(buffered.Length - 512) : buffered;
        }

        private void OnLogLine(byte source, string line)
        {
            if (source == MozaMotionProtocol.ReplyController)
            {
                if (line.Contains("selfCheckSuccess")) { _selfCheckPassed = true; _selfCheckSeen = true; }
                var m = ErrorOccurs.Match(line);
                if (m.Success) _activeErrors[int.Parse(m.Groups[1].Value)] = 0;
                m = ErrorClear.Match(line);
                if (m.Success) _activeErrors.TryRemove(int.Parse(m.Groups[1].Value), out _);
                m = AxisFailed.Match(line);
                if (m.Success)
                {
                    string axis = m.Groups[1].Value.ToLowerInvariant();
                    string? prev = _portTestFailedAxes;
                    _portTestFailedAxes = prev == null ? axis : prev + ", " + axis;
                }
                m = PortMapWritten.Match(line);
                if (m.Success) _portMapCount = int.Parse(m.Groups[1].Value);
            }
            // The fault dump is 200 numeric lines; keep it out of the ring.
            if (line.Length == 0 || line.StartsWith("[") && char.IsDigit(line.Length > 1 ? line[1] : 'x')) return;
            _logRing.Enqueue($"{DateTime.Now:HH:mm:ss.fff} [{source:X2}] {line}");
            while (_logRing.Count > LogRingSize && _logRing.TryDequeue(out _)) { }
        }

        // ------------------------------------------------------------ teardown

        /// <summary>
        /// Shutdown: if the platform is running, stop and drop to standby before the port
        /// closes so the actuators don't sit live with no host.
        /// </summary>
        public void Dispose()
        {
            if (!_running) return;
            // Stop the worker first: it would otherwise re-send game mode or refill the
            // stream slots after the standby below. A timed-out join still gets standby.
            _running = false;
            try { _worker.Join(500); } catch { }
            SendStandbyIfLive();
            _connection.MessageReceived -= OnMessage;
            try { _connection.Disconnect(); } catch { }
            try { _connection.Dispose(); } catch { }
        }

        /// <summary>
        /// Device I/O hold (<see cref="DeviceIoGate"/>): stop and drop to standby like
        /// <see cref="Dispose"/>, then close the port. The worker stays; the gate keeps
        /// it from reopening until the hold lifts, and it re-enrols as on a replug.
        /// </summary>
        public void Park()
        {
            if (!_running) return;
            lock (_tickLock)
            {
                SendStandbyIfLive();
                if (_connection.IsConnected) _released = true;
                try { _connection.Disconnect(); } catch { }
            }
        }

        private void SendStandbyIfLive()
        {
            var phase = _phase;
            if (!_connection.IsConnected
                || !(phase == MotionLanePhase.Game || phase == MotionLanePhase.EnteringGame
                     || phase == MotionLanePhase.SelfChecking || phase == MotionLanePhase.ManualTest))
                return;
            try
            {
                _connection.ClearStreamSlots((int)StreamKind.MotionTelemetry, 2);
                _connection.Send(MozaMotionProtocol.BuildEngineVibrationSilent());
                _connection.Send(MozaMotionProtocol.BuildRunState(MotionRunState.Stop));
                _connection.Send(MozaMotionProtocol.BuildSetMode(MotionMode.Standby));
                Thread.Sleep(150);
            }
            catch { /* port going away */ }
        }
    }
}
