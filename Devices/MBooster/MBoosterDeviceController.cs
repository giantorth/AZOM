using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Azom.Protocol;

namespace Azom.Devices.MBooster
{
    /// <summary>
    /// Owns the lifecycle of one Moza mBooster Pedals unit on its own COM port:
    /// a dedicated <see cref="MozaSerialConnection"/>, identity tracking, motor
    /// frame builders, and the per-device effect worker. Multiple instances may
    /// run side-by-side under <see cref="MozaMBoosterRegistry"/> when a user
    /// has more than one mBooster attached (one each for throttle / brake /
    /// clutch is the common case).
    ///
    /// Identity is the USB device instance ID surfaced by
    /// <see cref="MozaPortDiscovery.PortInfo.InstanceId"/> — stable across
    /// reconnects so per-device profile settings (role + per-effect knobs)
    /// survive replug.
    ///
    /// Reference: <c>docs/MozamBooster — Protocol Note.md</c>.
    /// </summary>
    public sealed class MBoosterDeviceController : IPeripheralLane
    {
        private readonly MozaSerialConnection _connection;
        // One effect worker per possible HID axis slot (0/1/2). Each resolves
        // its own target device id LIVE (MotorDeviceForCurrentAxis) rather
        // than owning a fixed one — 0x12 (host) unless this controller
        // genuinely has more than one axis connected (a real chain), since a
        // standalone unit's sole pedal commonly reports on a non-zero axis
        // regardless of chain status. _workers[0] is the primary (owns the
        // shared keepalive + Brake Fade).
        private readonly MBoosterEffectWorker[] _workers;
        private readonly Func<MBoosterDeviceSettings?> _settingsLookup;
        private readonly Func<bool> _isShuttingDown;
        private volatile bool _detected;
        private volatile bool _disposed;

        // Identity is the USB device instance ID from MozaPortDiscovery —
        // canonical key for per-device settings in the profile dict. Survives
        // reconnects within the same USB port; a user moving the device to a
        // different USB hub may get a different instance id (Windows quirk),
        // which is the same way every other USB peripheral identity-tracks.
        // A ROUTED lane (mBooster on the wheelbase/hub pedal port — see the
        // routed constructor) uses a synthetic "routedpedals:<port>" identity
        // instead; both re-key to "mbooster:<serial>" once interrogated, so
        // the same physical unit keeps its settings across hookups.
        public string Identity { get; }

        // Sub-device id this lane's mBooster answers as. A unit on its own
        // USB CDC pipe is the pipe's main device (0x12); routed through a
        // wheelbase/hub it is that bus's pedals sub-device (0x19) — the same
        // id Pit House addresses in that hookup, and the same relayed-id
        // pattern the shifter uses (0x12 on USB, 0x1A relayed).
        public byte HostDeviceId { get; } = MozaProtocol.DeviceMain;
        // HostDeviceId nibble-swapped — the source byte inbound frames carry.
        private readonly byte _swappedHostId = 0x21;
        // False for a routed lane: the connection belongs to the base/hub
        // manager — never open/close/pin/dispose it from here, and filter
        // inbound traffic to our sub-device id (the shared pipe carries
        // every peripheral's frames).
        private readonly bool _ownsConnection = true;
        public bool IsRouted => !_ownsConnection;

        // Motor/config device ids this lane may address: the whole chain id set
        // on a dedicated USB pipe; on a ROUTED lane it starts as the host
        // sub-device id alone and grows only as chained units PROVE themselves
        // (see DiscoverRoutedChainDevice). 0x1d/0x1e are other peripherals' bus
        // ids on a base/hub pipe (0x1c is the E-stop), so a routed lane must
        // never spray keepalives, disables or writes at an id that hasn't
        // identified itself as an mBooster.
        //
        // Volatile whole-array swap rather than in-place mutation: the 50 Hz
        // effect workers and SendAllDisableFrames iterate this without a lock.
        private volatile byte[] _motorIds = MozaMBoosterProtocol.MotorDeviceIds;
        public byte[] MotorIds => _motorIds;

        // Port name at construction time. May change on reconnect — read live
        // via Connection.LastPortName if needed.
        public string PortName { get; private set; }

        // Windows Container ID (from MozaPortDiscovery) — identical across the
        // CDC + HID interfaces of this one physical mBooster. Used by the
        // registry to pair the HID axis stream to this CDC lane. Empty when the
        // registry key had none (some driver stacks / Wine).
        public string ContainerId { get; }

        // Device-reported identity, learned over the Moza wire (group 0x10 serial
        // read + group 7 model-name + group 9 presence). Capture-verified that the
        // mBooster answers these exactly like the wheelbase — see
        // docs/protocol/devices/mbooster.md. Null/0 until the reads reply (or if
        // the firmware never answers, in which case identity stays the transport
        // instance id).
        public string? Serial { get; private set; }
        public string? ModelName { get; private set; }
        public int SubDeviceCount { get; private set; } = -1;

        // Load-cell force (kg) the DEVICE itself reports as its Max Threshold —
        // the raw 100% point of its HID axis. Read back by RequestCalibrationReads
        // (mbooster-brake-threshold); -1 until it answers. Live only, never
        // persisted and never copied into MBoosterDeviceSettings.MaxThresholdKg:
        // that field's -1 means "user set no override", and seeding it would make
        // the plugin start writing the value back on every connect. Surfaced in
        // Diagnostics (see DiagnosticsTextBuilder) as a read-back sanity check.
        // Volatile: written on the serial read thread, read by the HID thread
        // and the UI.
        private volatile float _deviceReportedMaxThresholdKg = -1;
        public float DeviceReportedMaxThresholdKg
        {
            get => _deviceReportedMaxThresholdKg;
            private set => _deviceReportedMaxThresholdKg = value;
        }

        // The host heartbeat names the unit's local CHANNELS (T/B/C — the motor
        // pedal is always B), but each channel reports on the HID axis of the
        // role the unit's pedal-role map (0x21/0x22/0x23) gives it: a standalone
        // unit set to Throttle (0x22 = 1) says "Brake pedal is connected" and
        // moves Rx (bundle GQ8HAWCV). The heartbeat state is kept channel-
        // indexed as heard (and persisted that way); ConnectedAxes, AxisTypes,
        // TabAxisTypes and RoleLocality are the axis-indexed views of it
        // through _slotAxis — see RederiveAxisViews.
        private volatile bool[]? _slotConnected;
        private volatile byte[]? _slotTypes;
        private volatile byte[]? _seededSlotTypes;
        private volatile byte[]? _slotLocality;
        // Channel → HID axis from the host's role map; identity until it is
        // read. Topology: kept across a port bounce like the heartbeat state.
        private volatile int[] _slotAxis = { 0, 1, 2 };
        // _slotAxis came from the host's registers, not the identity default.
        private volatile bool _deviceRoleMap;
        private int _roleMapVersion;
        /// <summary>Bumped whenever the channel→axis map changes.</summary>
        public int RoleMapVersion => Volatile.Read(ref _roleMapVersion);
        private string _lastSlotAxisLogged = "0,1,2";
        private string _lastChannelAxes = "";
        /// <summary>HID axis of each channel by the unit's own roles; null until <see cref="DeviceRolesKnown"/>.</summary>
        public int[]? ChannelAxes => DeviceRolesKnown ? (int[])_slotAxis.Clone() : null;

        // Which pedals the device reports physically connected, indexed by HID
        // axis (0 = throttle/Rx, 1 = brake/Ry, 2 = clutch/Rz). From the
        // device's "PD Linked:[T x B y C z]" group-0x0E diagnostic through
        // _slotAxis. null until that line arrives (the device streams it only
        // under some conditions); when null the UI falls back to showing every
        // detected axis. Volatile reference swap so the UI thread sees a
        // consistent array.
        private volatile bool[]? _connectedAxes;
        public bool[]? ConnectedAxes => _connectedAxes;

        // Per-axis pedal type from the device's "type: active/passive pedal"
        // diagnostic: 0 = unknown / not connected, 1 = active (a motorized
        // mBooster — can play vibration effects), 2 = passive (no motor, e.g. a
        // CRP2 — effects don't apply). Indexed like ConnectedAxes. null until the
        // device streams the diagnostic. Used by the UI to hide effect controls
        // for passive pedals, and — critically — to tell a real multi-unit chain
        // from ONE mBooster hosting passive pedals: see ActiveAxisCount.
        private volatile byte[]? _axisTypes;
        public byte[]? AxisTypes => _axisTypes;

        // Last session's types (persisted by the plugin), for UI tab placement
        // only until this session's diagnostic completes — it streams ~30s
        // after connect. Routing, chain detection and effects never read it.
        private volatile byte[]? _seededAxisTypes;

        /// <summary>Types for deciding which tab lists a pedal: live once
        /// <see cref="AxisTypesComplete"/>, else the persisted seed. Not for
        /// routing — see <see cref="AxisTypes"/>.</summary>
        public byte[]? TabAxisTypes => AxisTypesComplete ? _axisTypes : _seededAxisTypes;

        /// <summary>Seed <see cref="TabAxisTypes"/> from the persisted
        /// last-known value. May replace an earlier seed (the serial-keyed entry
        /// lands after the transport-keyed one); no-op once live types are in.</summary>
        public void SeedAxisTypes(byte[]? types)
        {
            if (types == null || types.Length == 0 || AxisTypesComplete) return;
            _seededSlotTypes = (byte[])types.Clone();
            RederiveAxisViews();
            MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} seeded pedal types from cache: {AxisTypesSignature(types)} (live diagnostic will confirm/override)");
        }

        private static string AxisTypesSignature(byte[] types)
        {
            var sb = new StringBuilder();
            for (int r = 0; r < 3 && r < types.Length; r++)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(RoleName(r)).Append('=')
                  .Append(types[r] == 1 ? "active" : types[r] == 2 ? "passive" : "none");
            }
            return sb.ToString();
        }

        private string _lastAxisTypesResolved = "";

        // Which of the 3 diagnostic slots (T/B/C) have had a "<Pedal> pedal
        // is …" line parsed this session. Distinct from _axisTypes having a
        // non-zero entry: a pedal reported "not connected !" is type 0, so the
        // types array alone can't tell "reported absent" from "not reported
        // yet". The device emits all three lines ~10ms apart inside one
        // heartbeat block, and the routing verdict must not be announced (or
        // acted on) from a half-read block — see LogRoutingDecision.
        private readonly bool[] _axisTypeSeen = new bool[3];

        // ===== Which physical unit each role lives on, from the host heartbeat =====
        // The host's group-0x0E heartbeat names the pedals it reaches over the
        // chain link — "<Role> Mean Loss Rate / Max Loss Rate / Max Recv Gap" —
        // and prints "<T|B|C>-PD:[min …]" with min 65535 for an active role
        // that is not physically on it (absent or chained); every genuine chain
        // shows both (KG143GNC, 34JAASN5, C3SFMXWB). A passive pedal wired to
        // the host gets no link statistics and a real min (ARE6993X, A6N521CS)
        // or 65535 (W0BCF2XF, VFS6EMWG), so only link statistics place it.
        // Accumulated per block — header "Active pedal heartbeat log",
        // committed on "Log the end" or the next header — so a re-plugged chain
        // is re-learned within one heartbeat.
        public const byte LocalityUnknown = 0, LocalityHost = 1, LocalityRemote = 2;
        private readonly bool[] _blockRemote = new bool[3];
        private readonly double[] _blockLocalMin = { double.NaN, double.NaN, double.NaN };
        private bool _blockOpen;
        // "min 65535.00000" is the firmware's unset marker; real pedals read within ±30°.
        private const double LocalMinSentinel = 60000.0;
        // Committed locality, axis-indexed view of _slotLocality. Volatile whole-array swap: read
        // by the routing resolvers and the diagnostics dump. Topology, not
        // connection state — kept across a port bounce like _axisTypes.
        private volatile byte[]? _roleLocality;
        private volatile bool _roleLocalityIsSeed;
        private string _lastLocalityLogged = "";
        public byte[]? RoleLocality => _roleLocality;
        public bool RoleLocalityIsSeed => _roleLocalityIsSeed;
        public static string LocalityLabel(byte v) =>
            v == LocalityHost ? "host" : v == LocalityRemote ? "remote" : "?";

        /// <summary>
        /// Whether the device has reported a type for every pedal slot the
        /// diagnostic covers, i.e. a WHOLE block has been read. The three lines
        /// arrive ~10ms apart, so a half-read block would momentarily under-count
        /// the active pedals — on a genuine chain that flips routing to the host
        /// for the couple of 50 Hz effect ticks in between. Everything that acts
        /// on <see cref="ActiveAxisCount"/> waits for this. Always the three
        /// T/B/C slots: every captured block names all three (absent pedals as
        /// "not connected !"), the long-form 4-axis devices included. Never the
        /// HID axis count — that is 0 until the HID pairs, and judging the block
        /// complete after its first line declared a chain a single unit and
        /// flashed the throttle's config into the brake unit (bug 01MCT5T0).
        /// </summary>
        public bool AxisTypesComplete
        {
            get
            {
                if (_axisTypes == null) return false;
                for (int i = 0; i < _axisTypeSeen.Length; i++)
                    if (!_axisTypeSeen[i]) return false;
                return true;
            }
        }

        /// <summary>
        /// Axis slots worth considering: the HID axis count once the HID has
        /// paired, else however many slots the connectivity diagnostic (or its
        /// seed) describes; never below 1. The HID count alone is 0 until the
        /// first axis event — after a calibration soft-reboot the recreated
        /// controller may wait on that — and a lane's pedals exist whether or
        /// not their positions are streaming (bug 01MCT5T0: the brake row and
        /// its config apply vanished with the HID pairing).
        /// </summary>
        public int AxisSlotCount
        {
            get
            {
                var connected = _connectedAxes;
                int n = Math.Max(AxisCount, connected?.Length ?? 0);
                if (n < 1) n = 1;
                return n > MaxAxes ? MaxAxes : n;
            }
        }

        /// <summary>
        /// How many of this lane's pedals are ACTIVE (motorized mBooster units,
        /// type 1) — the only signal that identifies a genuine multi-unit chain.
        /// -1 = the device hasn't streamed a complete type diagnostic yet (see
        /// <see cref="AxisTypesComplete"/>).
        ///
        /// This is NOT the connected-pedal count: one mBooster commonly hosts
        /// passive pedals (a CRP2 throttle/clutch) on the same lane, which
        /// "PD Linked" reports as connected exactly like a chained unit, and
        /// which the presence read can't separate either (a standalone unit
        /// reports the same [00 02] as a 2-pedal chain). Support bundle
        /// KY3HK4QP: one active brake + two passive pedals, all living at 0x12,
        /// was read as a 3-unit chain — every brake write went to 0x1d and drew
        /// zero responses while 0x12's writes were all echoed. See
        /// docs/protocol/devices/mbooster.md "Chain topology".
        /// </summary>
        public int ActiveAxisCount
        {
            get
            {
                var types = _axisTypes;
                if (types == null || !AxisTypesComplete) return -1;
                int n = 0;
                foreach (var t in types) if (t == 1) n++;
                return n;
            }
        }

        /// <summary>
        /// Whether axis <paramref name="axisIndex"/> has a motor, i.e. can play
        /// vibration effects. True when the type diagnostic hasn't arrived yet
        /// (best-effort, same convention as <see cref="AxisTypes"/>'s UI use) so
        /// nothing regresses before it lands.
        /// </summary>
        public bool IsAxisMotorized(int axisIndex)
        {
            var types = _axisTypes;
            if (types == null || !AxisTypesComplete) return true;
            return axisIndex >= 0 && axisIndex < types.Length && types[axisIndex] == 1;
        }

        /// <summary>
        /// Whether axis <paramref name="axisIndex"/>'s effect worker plays: wired
        /// and motorized. Wiring uses the same "ConnectedAxes null means assume
        /// only axis 0 is real" convention the UI uses (SettingsControl.xaml.cs).
        /// </summary>
        public bool IsAxisEffectCapable(int axisIndex)
        {
            // A passive pedal has no motor, so it can never play an effect. This
            // is load-bearing, not merely tidy: a single-active-pedal lane
            // resolves EVERY axis's target device to the one real device id
            // (MotorDeviceForCurrentAxis), so without this gate the passive axes'
            // workers would all stream at the active pedal's motor and race the
            // genuine worker for it.
            if (!IsAxisMotorized(axisIndex)) return false;
            var connected = ConnectedAxes;
            if (connected != null)
                return axisIndex < connected.Length && connected[axisIndex];
            // PD-Linked connectivity not parsed yet (it arrives seconds after
            // connect, sometimes first as an unparseable short form). Fall back
            // to the chain size known at connect from the presence read: on a
            // multi-motor chain run every HID-reported axis — each routes to its
            // own role-based device id — otherwise only axis 0.
            if (SubDeviceCount > 1)
                return axisIndex < Math.Max(1, AxisCount);
            return axisIndex == 0;
        }

        /// <summary>Axis <paramref name="axisIndex"/>'s HID position (0..1), as the unit reports it.</summary>
        public double AxisPedalPosition(int axisIndex) =>
            axisIndex == 0 ? LastHidPosition
            : (axisIndex < LastAxisPositions.Length ? LastAxisPositions[axisIndex] : 0.0);

        /// <summary>Axis index of this lane's SOLE active (motorized) pedal, or
        /// -1 when the type diagnostic is missing or more than one axis is
        /// active. The counterpart to <see cref="SoleConnectedAxis"/> for the
        /// motor/config routing decision.</summary>
        public int SoleActiveAxis()
        {
            var types = _axisTypes;
            if (types == null || !AxisTypesComplete) return -1;
            int sole = -1, count = 0;
            for (int i = 0; i < types.Length; i++)
                if (types[i] == 1) { sole = i; count++; }
            return count == 1 ? sole : -1;
        }

        // Serial arrives in two halves (part A = selector 0, part B = selector 1);
        // full serial = A + B (32 ASCII chars). Held until both land.
        private string _serialPartA = "";
        private string _serialPartB = "";

        public bool Detected => _detected;
        /// <summary>When the latest detection edge fired (see <see cref="MarkDetected"/>).</summary>
        public DateTime DetectedAtUtc { get; private set; }
        public bool IsConnected => _connection.IsConnected;

        /// <summary>USB PID SimHub detects this lane on: the unit's own on USB, the
        /// host base's on a routed lane (the shared pipe).</summary>
        public string? DiscoveredPid => _connection.DiscoveredPid;
        public MozaSerialConnection Connection => _connection;

        // Latest HID axis value (0..1), AFTER Pedal Feel shaping (deadzone,
        // max force, input curve). Updated by MozaHidReader via the
        // registry; published as a property so the UI panel can show the bar.
        public double LastHidPosition { get; internal set; }

        // GenericDesktop axis usages 0x30..0x37 — a chain host exposes at most
        // this many pedal axes on one HID report.
        public const int MaxAxes = 8;

        // Per-axis normalized position (0..1) for a multi-pedal chain — axis 0
        // is the master unit's pedal, axis 1 the 2nd chained device, etc.
        // Written per axis by MozaMBoosterRegistry.OnHidAxisUpdate; read whole
        // in MergePositions. LastHidPosition above mirrors axis 0 for the UI
        // position bar. Unlocked: on the x86 build a concurrent read of a double
        // can tear (not last-value-wins), so every consumer clamps to 0..1 and a
        // torn sample costs one tick of a wrong amplitude, never a crash.
        public readonly double[] LastAxisPositions = new double[MaxAxes];

        // Highest axis index + 1 the HID has reported for this lane: 1 for a
        // lone pedal, up to 3 for a full chain. 0 until the first axis update.
        public int AxisCount { get; internal set; }

        /// <summary>When this controller was created — the serial-wait clock for a
        /// lane that never answers at all (see <see cref="SettingsGate"/>).</summary>
        public DateTime CreatedAtUtc { get; } = DateTime.UtcNow;

        /// <summary>False while the lane's settings entry is not final yet: until
        /// the serial resolves, the lookup is keyed by the USB instance id, which
        /// changes with the port, so it hands out a defaults placeholder whose
        /// axis-order roles may not be the user's. Null = always ready.</summary>
        internal Func<bool>? SettingsGate { get; set; }

        public bool SettingsReady => SettingsGate?.Invoke() ?? true;

        /// <summary>Latest per-identity settings (role, display name, calibration).
        /// Null until <see cref="SettingsReady"/> — consumers treat that as "no
        /// roles, no effects", never as axis-order defaults.</summary>
        public MBoosterDeviceSettings? CurrentSettings => SettingsReady ? _settingsLookup() : null;

        internal Func<string, MBoosterLoadCellPreference?>? LoadCellLookup { get; set; }

        internal string? LoadCellSerial(byte dev)
        {
            if (dev == HostDeviceId) return string.IsNullOrWhiteSpace(Serial) ? null : Serial;
            lock (_unitIdentity)
                return _unitIdentity.TryGetValue(dev, out var parts) &&
                    !string.IsNullOrEmpty(parts[0]) && !string.IsNullOrEmpty(parts[1])
                    ? parts[0] + parts[1] : null;
        }

        internal float ThresholdKg(IMBoosterPedalConfig? cfg, MBoosterRole role, byte dev)
        {
            if (cfg == null || role != MBoosterRole.Brake || cfg.MaxThresholdKg <= 0)
                return cfg?.MaxThresholdKg ?? -1;
            return MBoosterLoadCell.DeviceKg(cfg, role, LoadCellPreference(dev));
        }

        private MBoosterLoadCellPreference? LoadCellPreference(byte dev)
        {
            var serial = LoadCellSerial(dev);
            return serial == null ? null : LoadCellLookup?.Invoke(serial);
        }

        /// <summary>Device kg per nominal kg of Max Threshold; 1 without compensation.</summary>
        internal double ThresholdFactor(MBoosterRole role, byte dev) =>
            role == MBoosterRole.Brake ? MBoosterLoadCell.Factor(role, LoadCellPreference(dev)) : 1;

        /// <summary><see cref="UnfadedThresholdKg"/> in the units a profile stores.</summary>
        internal float NominalThresholdKg(MBoosterRole role, byte dev) =>
            MBoosterLoadCell.NominalKg(UnfadedThresholdKg(dev), ThresholdFactor(role, dev));

        /// <summary>The settings gate just opened — rebuild the role map, whose
        /// single-pedal branch reads the role from the settings.</summary>
        public void OnSettingsResolved() => RecomputeChainRoleMap();

        /// <summary>
        /// Fired on the rising edge of detection (first valid <c>mbooster-*</c>
        /// response on the connection). UI uses this to refresh the tab.
        /// </summary>
        public event Action? DetectedRisingEdge;

        /// <summary>
        /// Fired once when the device's full 32-char Moza serial has been
        /// interrogated (both halves in). Args: transport identity, serial.
        /// The plugin re-keys per-device settings from the transport identity to
        /// the serial so they follow the physical unit across USB ports.
        /// </summary>
        public event Action<string, string>? SerialResolved;

        /// <summary>
        /// Fired when the device's own connectivity diagnostic ("PD Linked" /
        /// "Pedals connected state") has been parsed — i.e. LIVE data, never a
        /// seed — on the first reading and whenever it changes (a pedal
        /// unplugged or re-plugged). Arg: the channel-indexed [T,B,C]
        /// connected flags. The plugin
        /// persists these per device so the next controller (plugin restart,
        /// next session) can be seeded instead of waiting for the broadcast.
        /// </summary>
        public event Action<bool[]>? ConnectivityResolved;

        /// <summary>
        /// Fired when the host heartbeat has settled which roles live on the
        /// host and which on a chained unit — channel-indexed [T,B,C] of
        /// <see cref="LocalityHost"/> / <see cref="LocalityRemote"/>. LIVE data
        /// only, on change. The plugin persists it so the next controller is
        /// seeded ahead of the first heartbeat (~1 min).
        /// </summary>
        public event Action<byte[]>? ChainRolesResolved;

        /// <summary>
        /// Fired when a complete active/passive type block is read — channel-indexed
        /// (0 none, 1 active, 2 passive). LIVE data only, on change. The plugin
        /// persists it as the next controller's <see cref="SeedAxisTypes"/>.
        /// </summary>
        public event Action<byte[]>? AxisTypesResolved;

        /// <summary>
        /// Fired when the unit's own pedal roles are known, and on change: the HID
        /// axis of each channel [T,B,C]. The plugin persists it for the Profiles tab.
        /// </summary>
        public event Action<int[]>? ChannelAxesResolved;

        /// <summary>
        /// Fired when the active/passive pedal-type diagnostic settles (or
        /// changes) the motor/config device-id routing for this lane — see
        /// <see cref="MotorDeviceForCurrentAxis"/>. Arg: true on the FIRST
        /// resolution of the session. The plugin re-applies the lane's hardware
        /// settings, because the detection-edge apply ran before this arrived and
        /// may have addressed the wrong device id.
        /// </summary>
        public event Action<bool>? RoutingResolved;

        /// <summary>
        /// Fired when the model-name read answers (once per distinct value).
        /// The routed-lane probe uses this to discriminate an mBooster on a
        /// base/hub pedal port from plain pedals before registering the
        /// lane — both answer the same identity groups at dev 0x19.
        /// </summary>
        public event Action<string>? ModelNameResolved;

        /// <summary>
        /// Every printable group-0x0E firmware-log line this lane emits, raw and
        /// un-deduped. The device narrates its own calibration routines here
        /// ("Pedal Calib Start" / "Backward" / "Forward" /
        /// "pressure Calculating" / "End", "B-PD :Min … Max… Speed… B-L …",
        /// "Motor Locate Start", "max_err … compen_theta_e …",
        /// "Rotor Not Located"), which is the only real progress signal either
        /// routine has — see <see cref="MBoosterCalibrationRunner"/>.
        /// Fires on the connection's dispatch thread.
        /// </summary>
        public event Action<string>? FirmwareLogLine;

        /// <summary>
        /// Seed <see cref="ConnectedAxes"/> from a persisted last-known value.
        /// No-op when live connectivity has already been parsed (or on a null/
        /// empty seed) — the device's own diagnostic always wins. Arms the
        /// phantom-axis merge guard, worker gating, and role-map narrowing from
        /// the first HID event instead of after the once-a-minute broadcast.
        /// </summary>
        public void SeedConnectedAxes(bool[]? connected)
        {
            if (connected == null || connected.Length == 0) return;
            if (_slotConnected != null) return;
            _slotConnected = (bool[])connected.Clone();
            RederiveAxisViews();
            MozaLog.Info(
                $"[AZOM/mBooster] {ShortIdentity(Identity)} seeded connectivity from cache: " +
                $"T={connected.Length > 0 && connected[0]} B={connected.Length > 1 && connected[1]} C={connected.Length > 2 && connected[2]} " +
                "(live diagnostic will confirm/override)");
            RecomputeChainRoleMap();
        }

        /// <summary>
        /// Seed <see cref="RoleLocality"/> from the persisted last-known value.
        /// A seed may replace an earlier seed (the serial-keyed entry lands after
        /// the transport-keyed one) but never live evidence. Lets the connect-
        /// time apply and the effect workers address the right unit before the
        /// host's first heartbeat.
        /// </summary>
        public void SeedChainRoles(byte[]? locality)
        {
            if (locality == null || locality.Length == 0) return;
            if (_slotLocality != null && !_roleLocalityIsSeed) return;
            bool any = false;
            foreach (var v in locality) if (v != LocalityUnknown) any = true;
            if (!any) return;
            _slotLocality = (byte[])locality.Clone();
            _roleLocalityIsSeed = true;
            RederiveAxisViews();
            MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} seeded pedal locality from cache: {LocalitySignature(locality)} (live heartbeat will confirm/override)");
            RecomputeChainRoleMap();
        }

        private static string LocalitySignature(byte[] loc)
        {
            var sb = new StringBuilder();
            for (int r = 0; r < 3 && r < loc.Length; r++)
            {
                if (loc[r] == LocalityUnknown) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(RoleName(r)).Append('=').Append(LocalityLabel(loc[r]));
            }
            return sb.Length == 0 ? "(none)" : sb.ToString();
        }

        public MBoosterDeviceController(
            string identity,
            string portName,
            Func<MBoosterDeviceSettings?> settingsLookup,
            Func<bool> isShuttingDown,
            Func<bool>? disableProbeFallback = null,
            Func<string, double>? customEffectFormulaEvaluator = null,
            string containerId = "",
            MBoosterShakeItSink? shakeItSink = null,
            Func<bool>? rescaleEffects = null)
        {
            Identity = identity ?? throw new ArgumentNullException(nameof(identity));
            PortName = portName ?? throw new ArgumentNullException(nameof(portName));
            ContainerId = containerId ?? string.Empty;
            _settingsLookup = settingsLookup ?? throw new ArgumentNullException(nameof(settingsLookup));
            _isShuttingDown = isShuttingDown ?? (() => false);

            // PID-filter accepts only the mBooster PID. We deliberately do NOT
            // include the "unknown PID" fallback set used by the wheelbase /
            // AB9 connections — mBooster discovery is registry-only by design
            // (see MozaProbeTarget.MBooster). The connection's LastPortName
            // pinning below ensures we target THIS specific COM port and never
            // wander to a sibling mBooster's port if the registry order shifts.
            _connection = new MozaSerialConnection(
                pid => MozaUsbIds.IsMBoosterPid(pid),
                MozaProbeTarget.MBooster,
                disableProbeFallback);
            _connection.CaptureLabel = "mbooster-" + ShortIdentity(identity);
            _connection.LastPortName = portName;
            // Detection / response handling lives on the controller — parse with
            // the dedicated "mbooster" bus hint so dev 0x12 responses don't
            // cross-match against base-* (wheelbase main) or ab9-* (AB9 main).
            _connection.MessageReceived += OnConnectionMessage;
            // Reset detection latch when the underlying port wedges. Disconnected
            // fires from HandleIoFailure on the read/write thread, so this stays
            // lightweight (single volatile bool write). Without it, _detected
            // remains true after a silent reconnect and MarkDetected short-circuits
            // → DetectedRisingEdge never re-fires → OnMBoosterDeviceDetected does
            // not re-run RequestCalibrationReads or ApplyMBoosterSettings for the
            // recovered device.
            _connection.Disconnected += OnConnectionDisconnected;

            // One worker per possible HID axis slot (0/1/2). Which physical
            // device each one's frames actually address is resolved live per
            // tick (MBoosterEffectWorker.TargetDevice → MotorDeviceForCurrentAxis),
            // not fixed here — ConnectedAxes isn't known yet at construction
            // time (it arrives asynchronously from a "PD Linked" diagnostic).
            var motorIds = MozaMBoosterProtocol.MotorDeviceIds; // {0x12, 0x1d, 0x1e}
            _workers = new MBoosterEffectWorker[motorIds.Length];
            for (int i = 0; i < motorIds.Length; i++)
                _workers[i] = new MBoosterEffectWorker(
                    this, () => CurrentSettings, _isShuttingDown, customEffectFormulaEvaluator,
                    pedalAxisIndex: i, isPrimary: i == 0, shakeItSink: shakeItSink,
                    rescaleEffects: rescaleEffects);
        }

        /// <summary>
        /// ROUTED-lane constructor: an mBooster attached to a wheelbase/hub
        /// pedal port (RJ45) instead of USB. There is no dedicated CDC pipe —
        /// the base tunnels it as its pedals sub-device (0x19), same as any
        /// other relayed peripheral (Pit House drives it this way too), so
        /// this lane shares the owner's <paramref name="sharedConnection"/>:
        /// frames go out addressed to <paramref name="hostDeviceId"/>, inbound
        /// traffic is filtered to that id's swapped source byte, and the
        /// pipe's lifecycle (open/close/dispose/port pinning/capture label)
        /// stays entirely with its owning manager. Positions come from the
        /// base HID / merged MozaData (mirrored in by the registry), never
        /// from an mBooster HID pairing.
        /// </summary>
        public MBoosterDeviceController(
            string identity,
            MozaSerialConnection sharedConnection,
            byte hostDeviceId,
            string portLabel,
            Func<MBoosterDeviceSettings?> settingsLookup,
            Func<bool> isShuttingDown,
            Func<string, double>? customEffectFormulaEvaluator = null,
            MBoosterShakeItSink? shakeItSink = null,
            Func<bool>? rescaleEffects = null)
        {
            Identity = identity ?? throw new ArgumentNullException(nameof(identity));
            _connection = sharedConnection ?? throw new ArgumentNullException(nameof(sharedConnection));
            PortName = portLabel ?? "";
            ContainerId = string.Empty;
            _settingsLookup = settingsLookup ?? throw new ArgumentNullException(nameof(settingsLookup));
            _isShuttingDown = isShuttingDown ?? (() => false);
            _ownsConnection = false;
            HostDeviceId = hostDeviceId;
            _swappedHostId = (byte)(((hostDeviceId & 0x0f) << 4) | (hostDeviceId >> 4));
            _motorIds = new[] { hostDeviceId };
            // The base HID reports the full 3-axis pedal surface regardless of
            // hookup; connectivity (ConnectedAxes) narrows it as usual.
            AxisCount = 3;

            _connection.MessageReceived += OnConnectionMessage;
            _connection.Disconnected += OnConnectionDisconnected;

            _workers = new MBoosterEffectWorker[MozaMBoosterProtocol.MotorDeviceIds.Length];
            for (int i = 0; i < _workers.Length; i++)
                _workers[i] = new MBoosterEffectWorker(
                    this, () => CurrentSettings, _isShuttingDown, customEffectFormulaEvaluator,
                    pedalAxisIndex: i, isPrimary: i == 0, shakeItSink: shakeItSink,
                    rescaleEffects: rescaleEffects);
        }

        /// <summary>Start the per-axis effect workers — the registry calls this
        /// when a ROUTED lane is registered (a USB lane starts them from its
        /// own <see cref="TryConnect"/>).</summary>
        public void StartWorkers()
        {
            foreach (var w in _workers) w.Start();
        }

        /// <summary>The effect worker driving pedal <paramref name="pedalIndex"/>
        /// (0 = master/host), or null if out of range.</summary>
        private MBoosterEffectWorker? WorkerFor(int pedalIndex) =>
            pedalIndex >= 0 && pedalIndex < _workers.Length ? _workers[pedalIndex] : null;

        /// <summary>The motor/config device id for a pedal by HID axis index
        /// (0x12 host, 0x1d/0x1e chain ports) — used to address a chained
        /// mBooster unit's own load-cell config. Master (0x12) if out of range.
        /// Only meaningful for a GENUINE physical chain (multiple mBooster
        /// units on one connection) — see <see cref="MotorDeviceForCurrentAxis"/>,
        /// which is almost always what callers actually want instead.</summary>
        public static byte MotorDeviceForAxis(int axisIndex)
        {
            var ids = MozaMBoosterProtocol.MotorDeviceIds;
            return (axisIndex >= 0 && axisIndex < ids.Length) ? ids[axisIndex] : MozaProtocol.DeviceMain;
        }

        /// <summary>
        /// The motor/config device id for THIS controller's pedal at HID axis
        /// <paramref name="axisIndex"/> — 0x12 (host) unless this controller
        /// genuinely has more than one axis physically connected (a real
        /// chain of multiple mBooster units on one connection), in which case
        /// chain position maps to 0x1d/0x1e via <see cref="MotorDeviceForAxis"/>.
        /// A STANDALONE unit's sole pedal always lives at 0x12 regardless of
        /// which logical HID axis (Rx/Ry/Rz) it happens to report on — the
        /// axis-index-to-device-id mapping only applies when that axis index
        /// corresponds to a real separate physical unit, not to wherever a
        /// lone pedal's data happens to land in the report descriptor.
        /// Chain-ness comes from <see cref="ActiveAxisCount"/> — the count of
        /// MOTORIZED pedals from the "type: active/passive pedal" diagnostic.
        /// A lane with one active pedal is a single unit no matter how many
        /// passive pedals hang off it, and a single unit keeps everything at
        /// 0x12 regardless of which logical HID axis (Rx/Ry/Rz) its pedal
        /// happens to report on.
        ///
        /// Neither of the two older signals can make this call:
        /// <see cref="ConnectedAxes"/> ("PD Linked") counts passive pedals as
        /// connected exactly like chained units, and a confirmed STANDALONE
        /// unit reports presence [00 02] (<see cref="SubDeviceCount"/> 2), the
        /// same bytes as a 2-pedal chain. Both remain the fallback for the
        /// window before the type diagnostic lands (it streams seconds after
        /// connect, and sometimes first as an unparseable short form
        /// "PD Linked: 1") so a real chain isn't collapsed onto the master
        /// 0x12 for that window — brake effects would fire from the throttle
        /// motor. Once types are known they win outright.
        ///
        /// For a genuine multi-active chain on a USB pipe the ids are
        /// role-based (0x12/0x1d/0x1e per axis).
        ///
        /// A ROUTED lane always falls back to the host sub-device here, even
        /// when it turns out to carry a real chain (bug reports GVT5H8B8 /
        /// 34JAASN5): the only thing that can move one of its pedals onto a
        /// chained id is the calibration-derived role map, which by
        /// construction only ever contains ids that ANSWERED all six min/max
        /// reads. So a chained id that was discovered but stays silent is
        /// never written to — see DiscoverRoutedChainDevice.
        /// </summary>
        public byte MotorDeviceForCurrentAxis(int axisIndex)
        {
            // Routed lane: the safe fallback is the tunneled pedal sub-device.
            // Chained ids are reached only via the role map (see the remarks).
            if (!_ownsConnection) return HostDeviceId;
            int activeCount = ActiveAxisCount;
            if (activeCount >= 0)
                return activeCount > 1 ? MotorDeviceForAxis(axisIndex) : MozaProtocol.DeviceMain;
            // Types not reported yet — fall back to the older, coarser signals.
            var connected = _connectedAxes;
            int connectedCount = 0;
            if (connected != null)
                foreach (var b in connected) if (b) connectedCount++;
            bool isChain = connected != null ? connectedCount > 1 : SubDeviceCount > 1;
            return isChain ? MotorDeviceForAxis(axisIndex) : MozaProtocol.DeviceMain;
        }

        /// <summary>
        /// Whether HID axis <paramref name="axisIndex"/> is a genuinely wired
        /// pedal rather than an unused GenericDesktop usage a chain-capable
        /// hub's report descriptor always exposes (Rx/Ry/Rz) regardless of how
        /// many pedals are actually plugged in. Trusts the parsed "PD Linked"
        /// diagnostic (<see cref="ConnectedAxes"/>) once it arrives; before
        /// that, treats every axis as real if <see cref="SubDeviceCount"/>
        /// already confirmed a multi-motor chain at connect, else assumes only
        /// axis 0 is wired. Same convention <see cref="MBoosterEffectWorker"/>
        /// uses to gate its own per-pedal tick — callers that resolve a HID
        /// axis's role (see <see cref="MozaMBoosterRegistry.ResolveAxisRole"/>)
        /// need this too: raw <see cref="AxisCount"/> alone can't tell a real
        /// chain from a single connected pedal on a chain-capable hub, so
        /// using it directly silently overrides that pedal's own configured
        /// Role with the axis-order default (Throttle/Brake/Clutch by index).
        /// </summary>
        public bool IsAxisConnected(int axisIndex)
        {
            var connected = _connectedAxes;
            if (connected != null)
                return axisIndex < connected.Length && connected[axisIndex];
            if (SubDeviceCount > 1)
                return axisIndex < Math.Max(1, AxisCount);
            return axisIndex == 0;
        }

        /// <summary>
        /// Device id for a pedal CONFIG write (calibration, Pedal Feel, Sim
        /// Input) — the resolved role map when it exists, else the host
        /// <see cref="MozaProtocol.DeviceMain"/>. Never the count-based chain
        /// guess that <see cref="MotorDeviceForCurrentAxis"/> falls back to.
        /// False when the heartbeat says the role lives on a chained unit that
        /// has not been placed yet — the caller must skip the write.
        ///
        /// <para>Config writes are flash-committed on the unit that receives
        /// them, so a guessed id does durable damage: on a single unit hosting a
        /// passive pedal the whole write batch lands on <c>0x1d</c>, which does
        /// not exist and never answers, and the pedal keeps whatever it had
        /// (bug report A6N521CS — 28 group-0x24 writes to 0x1d, nothing to the
        /// real device until the type verdict 6.2 s later); on a genuine chain
        /// the wrong unit commits another pedal's curve and
        /// <c>RoutingResolved</c>'s re-apply only writes the corrected id, so
        /// the foreign values stay (docs/protocol/devices/mbooster.md, bundle
        /// KY3HK4QP). <c>0x12</c> is the one id always present on the pipe, so
        /// it is the only safe guess.</para>
        ///
        /// <para>The count-based guess is wrong on its own terms anyway: pedal
        /// COUNT is explicitly not the chain discriminator — one mBooster
        /// commonly hosts passive pedals that the connectivity diagnostic
        /// reports exactly like chained units, and only the per-pedal active/
        /// passive TYPE separates them (see mbooster.md "Active vs passive is
        /// the chain discriminator"). Until <see cref="ActiveAxisCount"/> is
        /// known there is nothing to route with.</para>
        ///
        /// <para>Effects deliberately keep using
        /// <see cref="MotorDeviceForRole"/>: a motor frame is transient, and
        /// collapsing every axis onto <c>0x12</c> during the unresolved window
        /// would make several axes' workers race for the host's motor (the
        /// hazard <c>MBoosterEffectWorker.IsPedalAxisConnected</c> guards, whose
        /// own <see cref="IsAxisMotorized"/> gate is fail-open in that same
        /// window).</para>
        /// </summary>
        public bool TryConfigDeviceForRole(int roleIndex, int axisFallback, out byte dev)
        {
            if (!ResolveConfigDevice(roleIndex, axisFallback, out dev)) return false;
            // A role just written to a unit: until the heartbeat confirms it,
            // the map is stale — refuse any id that contradicts the write.
            if (ContradictsPendingRole(roleIndex, dev)) { dev = 0; return false; }
            return true;
        }

        private bool ResolveConfigDevice(int roleIndex, int axisFallback, out byte dev)
        {
            var map = _roleToDevice;
            // Two pedals on one role (allowed, as in Pit House): the map and
            // locality are keyed by role, so they can place only one of them.
            // A passive pedal's registers live on the host; a role's SOLE motor
            // pedal still owns the role's placement; two motor pedals on one
            // role can't be told apart, and a guess would flash one pedal's
            // config into the other's unit.
            bool ambiguous = RoleIsAmbiguous(roleIndex);
            if (ambiguous)
            {
                if (!IsAxisMotorized(axisFallback)) { dev = HostDeviceId; return true; }
                if (MotorizedAxesWithRole(roleIndex) > 1)
                {
                    LogChainEvidenceOnce($"two motor pedals hold {RoleName(roleIndex)} — their config writes are held until the roles differ");
                    dev = 0;
                    return false;
                }
            }
            if (map != null && roleIndex >= 0 && map.TryGetValue(roleIndex, out dev))
                return true;
            // Heartbeat locality (see RoleLocality). Host-local: the host, even
            // while the map is being rebuilt after a port bounce. Chained but not
            // yet answered: NO id is right — not the host (34JAASN5 flashed a
            // foreign pedal's registers into it) and not a guess (KG143GNC sent
            // the throttle's config and calibration to the brake unit). The
            // RoutingResolved re-apply covers it once the unit is placed.
            var loc = _roleLocality;
            if (roleIndex >= 0 && loc != null && roleIndex < loc.Length)
            {
                if (loc[roleIndex] == LocalityHost) { dev = HostDeviceId; return true; }
                if (loc[roleIndex] == LocalityRemote) { dev = 0; return false; }
            }
            // ROUTED lane: neither fallback below applies. The reasoning above
            // ("0x12 is the one id always present on the pipe") holds for a
            // dedicated USB pipe only — on a shared base/hub pipe 0x12 is the
            // WHEELBASE MAIN and the mBooster is the tunneled pedal sub-device,
            // so both fallbacks would flash pedal registers into the wrong
            // device entirely. Same guard MotorDeviceForCurrentAxis carries.
            // A routed chain's second unit is reached only through the map
            // above, once it has answered — see DiscoverRoutedChainDevice.
            if (!_ownsConnection) { dev = HostDeviceId; return true; }
            // Types known, a genuine multi-motor chain and no locality evidence
            // at all — the axis order is the only guess left.
            if (ActiveAxisCount > 1) { dev = MotorDeviceForAxis(axisFallback); return true; }
            dev = MozaProtocol.DeviceMain;
            return true;
        }

        /// <summary>
        /// The motor device id for a pedal ROLE (0=Throttle,1=Brake,2=Clutch),
        /// using the calibration-derived chain map (see
        /// <see cref="RecomputeChainRoleMap"/>) so effects reach the physical
        /// pedal that role belongs to even when the chain plug order doesn't
        /// match the HID axis order. Falls back to the axis-index mapping
        /// (<see cref="MotorDeviceForCurrentAxis"/>) when the role isn't
        /// resolved yet — i.e. never routes worse than before the map exists.
        /// </summary>
        public byte MotorDeviceForRole(int roleIndex, int axisFallback)
        {
            var map = _roleToDevice;
            if (map != null && roleIndex >= 0 && !RoleIsAmbiguous(roleIndex)
                && map.TryGetValue(roleIndex, out var dev))
                return dev;
            // Heartbeat locality before the map has placed the unit: a host
            // pedal's motor is the host's; a chained pedal's is on a chain port,
            // and any chain port beats driving the host's motor with another
            // pedal's effect (routed lanes have no proven chain id here and
            // fall through).
            var loc = _roleLocality;
            if (roleIndex >= 0 && loc != null && roleIndex < loc.Length)
            {
                if (loc[roleIndex] == LocalityHost) return HostDeviceId;
                if (loc[roleIndex] == LocalityRemote)
                    foreach (var id in MotorIds) if (id != HostDeviceId) return id;
            }
            return MotorDeviceForCurrentAxis(axisFallback);
        }

        /// <summary>
        /// Give the pedal on <paramref name="axisIndex"/> the role
        /// <paramref name="newRoleIndex"/> on the hardware, on a lane whose roles
        /// are the hardware's (<see cref="DeviceRolesKnown"/>). The host's
        /// 0x21/0x22/0x23 hold the role (1 T, 2 B, 3 C) of its local channels
        /// T/B/C and decide the HID axis each reports on. A connected pedal
        /// already holding the role takes the old one, as the plugin always
        /// did — a passive pedal too, through its host channel register
        /// (<see cref="TryChannelUnit"/>); an unconnected channel keeps its
        /// duplicate, as Pit House leaves it. False (nothing written) until the
        /// heartbeat has typed and placed both pedals.
        /// </summary>
        public bool AssignAxisRole(int axisIndex, int newRoleIndex)
        {
            if (newRoleIndex < 0 || newRoleIndex > 2 || !DeviceRolesKnown) return false;
            var cur = HostChannelRoles();
            if (cur == null) return false;
            int chA = ConnectedChannel(cur, roleIndex: axisIndex);
            if (chA < 0 || cur[chA] == newRoleIndex + 1) return false;
            int oldRoleIndex = cur[chA] - 1;
            var writes = new List<(int Ch, int Role)> { (chA, newRoleIndex) };
            int chB = ConnectedChannel(cur, roleIndex: newRoleIndex);
            if (chB >= 0) writes.Add((chB, oldRoleIndex));
            foreach (var w in writes)
                if (!TryChannelUnit(w.Ch, cur, out _, out _))
                {
                    MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} role change ax{axisIndex} {RoleName(oldRoleIndex)} -> {RoleName(newRoleIndex)} not written: channel {"TBC"[w.Ch]} not placed yet");
                    return false;
                }
            return WriteChannelRoles(writes, cur, $"ax{axisIndex} {RoleName(oldRoleIndex)} -> {RoleName(newRoleIndex)}");
        }

        /// <summary>
        /// Write roles the profile already holds to the motor pedals on the
        /// given axes — lanes whose roles are the profile's (routed lanes, or a
        /// USB lane before its role map and pedal types are known). Each active
        /// pedal gets its own role, a passive or unplaced one nothing, as
        /// before: there the profile keeps the passive pedal's role, and a
        /// write would move it to another axis under the profile's per-axis
        /// roles. True if anything was written.
        /// </summary>
        public bool WriteAxisRoles(IList<(int Axis, int Role)> axisRoles)
        {
            var cur = new int[3];
            for (int ch = 0; ch < 3; ch++) cur[ch] = StatusValue(HostDeviceId, ChannelRoleRegister(ch));
            var writes = new List<(int Ch, int Role)>();
            foreach (var (axis, role) in axisRoles)
            {
                if (role < 0 || role > 2) continue;
                int ch = ConnectedChannel(cur, axis: axis);
                if (ch < 0 || cur[ch] == role + 1 || IsPassiveChannel(ch)
                    || !TryChannelUnit(ch, cur, out _, out _)) continue;
                writes.Add((ch, role));
            }
            return writes.Count > 0 && WriteChannelRoles(writes, cur, "profile roles");
        }

        /// <summary>Write each (channel, role) on the host and, for a chained
        /// unit's link channel, on the unit's own 0x22 — the host register of
        /// the channel the heartbeat marks remote, not always 0x21
        /// (docs/protocol/devices/mbooster.md "pedal-role map"). Every unit is
        /// resolved against the pre-write roles before anything is sent.</summary>
        private bool WriteChannelRoles(List<(int Ch, int Role)> writes, int[] cur, string what)
        {
            var chained = new byte?[writes.Count];
            for (int i = 0; i < writes.Count; i++)
            {
                if (!TryChannelUnit(writes[i].Ch, cur, out bool remote, out byte unit)) return false;
                if (remote) chained[i] = unit;
            }
            var parts = new List<string>();
            for (int i = 0; i < writes.Count; i++)
            {
                var (ch, role) = writes[i];
                SendIntWrite(ChannelRoleRegister(ch), role + 1, HostDeviceId);
                parts.Add($"host {"TBC"[ch]}={RoleName(role)}");
                // A passive pedal isn't in the role→motor map, so a pending
                // entry for it would never resolve (and would hold SyncPedalRole
                // for the full timeout); its map read-back is the confirmation.
                if (chained[i] == null && !IsPassiveChannel(ch)) MarkPendingRole(role, HostDeviceId);
            }
            for (int i = 0; i < writes.Count; i++)
            {
                if (!(chained[i] is byte unit)) continue;
                SendIntWrite("mbooster-status-22", writes[i].Role + 1, unit);
                parts.Add($"0x{unit:x2}={RoleName(writes[i].Role)}");
                MarkPendingRole(writes[i].Role, unit);
            }
            for (int i = 0; i < writes.Count; i++)
                SendRead(ChannelRoleRegister(writes[i].Ch), HostDeviceId);
            for (int i = 0; i < writes.Count; i++)
                if (chained[i] is byte unit) SendRead("mbooster-status-22", unit);
            MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} pedal role {what}: {string.Join(", ", parts)}");
            return true;
        }

        /// <summary>The connected host channel holding <paramref name="roleIndex"/>,
        /// or the one on <paramref name="axis"/> (through the channel→axis map
        /// on a USB lane, the channel itself routed); -1 if none.</summary>
        private int ConnectedChannel(int[] hostRoles, int roleIndex = -1, int axis = -1)
        {
            var connected = _slotConnected;
            var map = _slotAxis;
            for (int ch = 0; ch < 3; ch++)
            {
                if (connected == null || ch >= connected.Length || !connected[ch]) continue;
                if (roleIndex >= 0 ? hostRoles[ch] == roleIndex + 1
                    : (_ownsConnection ? map[ch] : ch) == axis)
                    return ch;
            }
            return -1;
        }

        /// <summary>The unit behind a connected host channel: the host for its
        /// own motor pedal (local active) and for a passive pedal wired to it
        /// (its role is the host's channel register alone — Pit House 1.4.2.7
        /// writes `24 12 23 00 &lt;role&gt;` for one, 2026-11-26), or the chained
        /// unit on its link (remote active). False before the heartbeat has
        /// typed and placed it.</summary>
        private bool TryChannelUnit(int channel, int[] hostRoles, out bool remote, out byte unit)
        {
            remote = false;
            unit = HostDeviceId;
            var types = _slotTypes;
            var loc = _slotLocality;
            if (!AxisTypesComplete || types == null || channel >= types.Length) return false;
            if (types[channel] == 2) return true;
            if (loc == null || channel >= loc.Length || types[channel] != 1)
                return false;
            if (loc[channel] == LocalityHost) return true;
            if (loc[channel] != LocalityRemote) return false;
            var chained = ChainedUnitOnChannel(channel, hostRoles);
            if (chained == null) return false;
            remote = true;
            unit = chained.Value;
            return true;
        }

        /// <summary>
        /// Write the profile's role for the motor pedal to the host when the
        /// host reports otherwise. The role is per profile in the plugin but one
        /// register on the unit, so a profile switch or connect with a
        /// different role left the unit reporting the old one (bug report
        /// NPN9FR6W). Single-active-unit lanes only, and never while a role
        /// write is still waiting for the heartbeat. On a lane whose roles are
        /// the hardware's the profile's role is its lone pedal's
        /// (<paramref name="loneRole"/>); otherwise the profile's role for that
        /// axis (<paramref name="axisRole"/>). True if written.
        /// </summary>
        public bool SyncPedalRole(MBoosterRole loneRole, Func<int, MBoosterRole> axisRole)
        {
            if (ActiveAxisCount != 1) return false;
            int axis = SoleActiveAxis();
            if (axis < 0 || !IsAxisConnected(axis)) return false;
            int roleIndex;
            if (DeviceRolesKnown)
            {
                if (ConnectedAxisCount != 1) return false;
                roleIndex = RoleIndexOf(loneRole);
            }
            else roleIndex = RoleIndexOf(axisRole(axis));
            if (roleIndex < 0) return false;
            var cur = new int[3];
            for (int ch = 0; ch < 3; ch++) cur[ch] = StatusValue(HostDeviceId, ChannelRoleRegister(ch));
            int pedalCh = ConnectedChannel(cur, axis: axis);
            int current = pedalCh >= 0 && cur[pedalCh] >= 1 && cur[pedalCh] <= 3 ? cur[pedalCh] - 1 : -1;
            if (current < 0 || current == roleIndex) return false;
            lock (_pendingRoles)
                if (_pendingRoles.Count > 0) return false;
            MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} unit reports {RoleName(current)}, profile says {RoleName(roleIndex)}");
            return DeviceRolesKnown
                ? AssignAxisRole(axis, roleIndex)
                : WriteAxisRoles(new[] { (axis, roleIndex) });
        }

        /// <summary>Whether the heartbeat typed host channel
        /// <paramref name="channel"/> as a passive pedal (type 2).</summary>
        private bool IsPassiveChannel(int channel)
        {
            var types = _slotTypes;
            return types != null && channel < types.Length && types[channel] == 2;
        }

        private static string ChannelRoleRegister(int channel) =>
            channel == 0 ? "mbooster-status-21" : channel == 1 ? "mbooster-status-22" : "mbooster-status-23";

        /// <summary>The chained unit hanging off host channel
        /// <paramref name="channel"/>, or null. The heartbeat names the link
        /// channel; with one remote channel and one answering unit that is the
        /// unit, otherwise the unit whose own role matches the channel's.</summary>
        private byte? ChainedUnitOnChannel(int channel, int[] hostRoles)
        {
            var loc = _slotLocality;
            if (loc == null || channel >= loc.Length || loc[channel] != LocalityRemote) return null;
            var chained = AnsweredChainIds();
            int remotes = 0;
            foreach (var l in loc) if (l == LocalityRemote) remotes++;
            if (remotes == 1 && chained.Count == 1) return chained[0];
            byte? match = null;
            foreach (var id in chained)
            {
                if (StatusValue(id, "mbooster-status-22") != hostRoles[channel]) continue;
                if (match != null) return null;
                match = id;
            }
            return match;
        }

        private void MarkPendingRole(int roleIndex, byte dev)
        {
            lock (_pendingRoles)
            {
                foreach (var r in new List<int>(_pendingRoles.Keys))
                    if (_pendingRoles[r].Dev == dev) _pendingRoles.Remove(r);
                _pendingRoles[roleIndex] = (dev, DateTime.UtcNow);
            }
        }

        // Roles written by AssignAxisRole that the host heartbeat has not yet
        // placed on the unit they were written to: role index → (unit, when).
        private readonly Dictionary<int, (byte Dev, DateTime AtUtc)> _pendingRoles =
            new Dictionary<int, (byte Dev, DateTime AtUtc)>();
        // Several heartbeats; past this the write is taken as not applied.
        private static readonly TimeSpan PendingRoleTimeout = TimeSpan.FromMinutes(3);

        private bool ContradictsPendingRole(int roleIndex, byte dev)
        {
            lock (_pendingRoles)
            {
                if (_pendingRoles.Count == 0) return false;
                var now = DateTime.UtcNow;
                foreach (var r in new List<int>(_pendingRoles.Keys))
                {
                    var p = _pendingRoles[r];
                    if (now - p.AtUtc < PendingRoleTimeout) continue;
                    _pendingRoles.Remove(r);
                    MozaLog.Warn($"[AZOM/mBooster] {ShortIdentity(Identity)} heartbeat never placed {RoleName(r)} on 0x{p.Dev:x2} — using the role map as reported");
                }
                foreach (var kv in _pendingRoles)
                {
                    if (kv.Key == roleIndex && kv.Value.Dev != dev) return true;
                    // A chained unit holds only its own pedal; the host also
                    // answers for passive pedals.
                    if (kv.Key != roleIndex && kv.Value.Dev == dev && dev != HostDeviceId) return true;
                }
                return false;
            }
        }

        /// <summary>Clear the pending roles <paramref name="roleToDev"/> now places
        /// where they were written, when the live heartbeat's locality agrees —
        /// the single-pedal map is built from the plugin's own role setting and
        /// proves nothing. True if any cleared.</summary>
        private bool ResolvePendingRoles(Dictionary<int, byte> roleToDev)
        {
            var loc = _roleLocality;
            if (loc == null || _roleLocalityIsSeed) return false;
            bool any = false;
            lock (_pendingRoles)
                foreach (var r in new List<int>(_pendingRoles.Keys))
                {
                    byte d = _pendingRoles[r].Dev;
                    byte expected = d == HostDeviceId ? LocalityHost : LocalityRemote;
                    if (!roleToDev.TryGetValue(r, out var mapped) || mapped != d) continue;
                    if (r >= loc.Length || loc[r] != expected) continue;
                    _pendingRoles.Remove(r);
                    any = true;
                }
            return any;
        }

        /// <summary>Role index (0=Throttle, 1=Brake, 2=Clutch, -1=unknown) a HID
        /// axis currently holds — see <see cref="AxisRole(int, MBoosterDeviceSettings?)"/>.</summary>
        public int RoleIndexForAxis(int axisIndex) => RoleIndexOf(AxisRole(axisIndex));

        /// <summary>
        /// Whether a USB lane's roles come from the host's pedal-role map
        /// (0x21/0x22/0x23): once read, each channel reports on the HID axis of
        /// its role, so the axis IS the role (Rx Throttle, Ry Brake, Rz Clutch)
        /// — what games see (bug report 4J8FZ5AF). Passive pedals included:
        /// their channel register moves them the same way, and Pit House writes
        /// it (2026-11-26), so a role change can swap with one instead of
        /// leaving the profile's per-axis roles to go stale as the pedals move.
        /// A routed lane (its axes are its channels) or one whose pedal types
        /// aren't known keeps the profile's roles.
        /// </summary>
        public bool DeviceRolesKnown => _ownsConnection && _deviceRoleMap && AllConnectedTyped();

        private bool AllConnectedTyped()
        {
            var types = AxisTypesComplete ? _slotTypes : _seededSlotTypes;
            var connected = _slotConnected;
            if (types == null || connected == null) return false;
            for (int ch = 0; ch < 3 && ch < connected.Length; ch++)
                if (connected[ch] && (ch >= types.Length || (types[ch] != 1 && types[ch] != 2))) return false;
            return true;
        }

        /// <summary>The host's role (1 T, 2 B, 3 C) per channel T/B/C, or null
        /// until all three have been read with no two connected channels on
        /// one role (unconnected duplicates are normal — see
        /// <see cref="AssignAxisRole"/>).</summary>
        private int[]? HostChannelRoles()
        {
            var v = new int[3];
            var seen = new bool[4];
            var connected = _slotConnected;
            for (int ch = 0; ch < 3; ch++)
            {
                v[ch] = StatusValue(HostDeviceId, ChannelRoleRegister(ch));
                if (v[ch] < 1 || v[ch] > 3) return null;
                if (connected != null && (ch >= connected.Length || !connected[ch])) continue;
                if (seen[v[ch]]) return null;
                seen[v[ch]] = true;
            }
            return v;
        }

        public MBoosterRole AxisRole(int axisIndex) => AxisRole(axisIndex, CurrentSettings);

        /// <summary>
        /// The role an axis holds: the device's own once
        /// <see cref="DeviceRolesKnown"/> (a per-axis profile role goes stale
        /// the moment a role write moves a pedal to another axis), else the
        /// profile's, resolved against the CONNECTED axis count — see
        /// <see cref="MozaMBoosterRegistry.ResolveAxisRole"/>.
        /// </summary>
        public MBoosterRole AxisRole(int axisIndex, MBoosterDeviceSettings? s)
        {
            if (DeviceRolesKnown)
                return axisIndex == 0 ? MBoosterRole.Throttle
                     : axisIndex == 1 ? MBoosterRole.Brake
                     : axisIndex == 2 ? MBoosterRole.Clutch : MBoosterRole.Disabled;
            int axisCount = ConnectedAxisCount;
            if (axisCount <= 0) axisCount = 1;
            return MozaMBoosterRegistry.ResolveAxisRole(s, axisIndex, axisCount);
        }

        /// <summary>The axis the pedal on <paramref name="axisIndex"/> reports
        /// on once <see cref="AssignAxisRole"/> gives it
        /// <paramref name="newRoleIndex"/>: the role's axis on a USB lane, the
        /// same one on a routed lane.</summary>
        public int AxisAfterRoleChange(int axisIndex, int newRoleIndex) =>
            _ownsConnection ? newRoleIndex : axisIndex;

        /// <summary>
        /// Device id an axis's own PHYSICAL (per-unit) calibration writes go to
        /// — travel, endstop, damping, threshold, sensor ratio, and the two
        /// calibration ROUTINES. Routed by role through the chain map, not by
        /// raw HID axis; see <see cref="TryConfigDeviceForRole"/>. Single shared
        /// implementation so the UI sliders, the connect-time apply and
        /// <see cref="MBoosterCalibrationRunner"/> can never disagree about
        /// which physical pedal they are addressing.
        ///
        /// <para>Resolves through <see cref="TryConfigDeviceForRole"/>, so an
        /// unresolved chain falls back to the host rather than to a guessed
        /// 0x1d/0x1e — these writes are flash-committed by whichever unit
        /// receives them — and a chained pedal whose unit hasn't answered yet
        /// resolves to nothing (false). The matching calibration READS already
        /// had this behaviour via <see cref="MotorDeviceForRole(int)"/>.</para>
        /// </summary>
        public bool TryCalibDeviceForAxis(int axisIndex, out byte dev)
            => TryConfigDeviceForRole(RoleIndexForAxis(axisIndex), axisIndex, out dev);

        /// <summary>
        /// Whether this axis may push the brake-named SINGLETON registers —
        /// Travel (0x84/0x85), End Stop (0xB2), Natural Friction (0xAE),
        /// Virtual Damping (0xAD), Segmented Damping (0xB7), Deadzone/Max
        /// Force/feel curve (0xAB), Max Threshold (0xB3), Sensor Ratio (0x1A).
        /// None carries a per-pedal selector: they set the motor pedal of the
        /// unit they are sent to.
        ///
        /// That pedal is always the unit's local channel B, and 0x22 holds its
        /// role — Pit House's model: a role change pushes the new role's feel
        /// config to the unit with the 0x22 write (moza-simulator, 2026-09-29 /
        /// 2026-10-10). So the owner is the axis whose role matches the 0x22
        /// of the unit it addresses. A passive pedal (channel T/C, 0x21/0x23)
        /// never matches, and two axes falling back to one id (34JAASN5's
        /// unresolved routed chain) can't both own it. Until that unit's 0x22
        /// has been read, nobody owns them; the read triggers a re-apply.
        /// </summary>
        public bool OwnsSingletonRegisters(int axisIndex)
        {
            int role = RoleIndexForAxis(axisIndex);
            if (role < 0 || !TryCalibDeviceForAxis(axisIndex, out byte mine)) return false;
            if (StatusValue(mine, "mbooster-status-22") != role + 1) return false;
            for (int a = 0; a < axisIndex; a++)
                if (RoleIndexForAxis(a) == role && TryCalibDeviceForAxis(a, out byte other) && other == mine)
                    return false;
            return true;
        }

        /// <summary>Command-name prefix ("throttle"/"brake"/"clutch") for an
        /// axis's role, or null when unresolved.</summary>
        public string? RolePrefixForAxis(int axisIndex)
        {
            switch (RoleIndexForAxis(axisIndex))
            {
                case 0: return "throttle";
                case 1: return "brake";
                case 2: return "clutch";
                default: return null;
            }
        }

        /// <summary>
        /// Whether more than one connected axis on this lane resolves to
        /// <paramref name="roleIndex"/> — two physical pedals share one role,
        /// which Pit House allows (see
        /// <see cref="MozaMBoosterRegistry.ResolveAxisRole"/>).
        ///
        /// The role→device map is keyed by role alone, so an ambiguous role
        /// would hand every axis claiming it the SAME motor device: two
        /// pedals' effect streams on one motor, the other pedal silent — a
        /// user reported exactly this as effects playing on the wrong pedal.
        /// Fall back to the axis-index mapping for those, which is distinct
        /// per axis by construction; it may not match a chain's plug order
        /// (that's what the map is for), but it never collides.
        /// </summary>
        private int MotorizedAxesWithRole(int roleIndex)
        {
            var s = CurrentSettings;
            int count = 0;
            for (int a = 0; a < AxisSlotCount; a++)
                if (IsAxisConnected(a) && IsAxisMotorized(a)
                    && RoleIndexOf(AxisRole(a, s)) == roleIndex)
                    count++;
            return count;
        }

        private bool RoleIsAmbiguous(int roleIndex)
        {
            if (roleIndex < 0) return false;
            var s = CurrentSettings;
            int raw = AxisSlotCount;
            int count = 0;
            for (int a = 0; a < raw; a++)
            {
                if (!IsAxisConnected(a)) continue;
                if (RoleIndexOf(AxisRole(a, s)) != roleIndex) continue;
                if (++count > 1) { LogRoleAmbiguityOnce(roleIndex); return true; }
            }
            return false;
        }

        // Warn once per (lane, role): this is a settings state the user can
        // see and fix (two pedal rows showing the same role), and it silently
        // costs them one pedal's position and sends both pedals' effects to
        // one motor, so a support bundle needs to say so out loud.
        private readonly HashSet<int> _roleAmbiguityLogged = new HashSet<int>();
        private void LogRoleAmbiguityOnce(int roleIndex)
        {
            lock (_roleAmbiguityLogged)
                if (!_roleAmbiguityLogged.Add(roleIndex)) return;
            MozaLog.Warn(
                $"[AZOM/mBooster] {ShortIdentity(Identity)}: two connected pedals both resolve to " +
                $"'{RoleName(roleIndex)}'. Effects for that role route by axis index instead of the " +
                $"chain map, and one pedal's position is dropped.");
        }

        /// <summary>Role → the 0/1/2 index the chain map and the motor-frame
        /// addressing use (-1 = Disabled/none).</summary>
        internal static int RoleIndexOf(MBoosterRole role) =>
            role == MBoosterRole.Throttle ? 0
            : role == MBoosterRole.Brake ? 1
            : role == MBoosterRole.Clutch ? 2 : -1;

        /// <summary>
        /// How many of this lane's axes are genuinely wired pedals, per
        /// <see cref="IsAxisConnected"/> — the count every role resolution on
        /// this lane must pass to
        /// <see cref="MozaMBoosterRegistry.ResolveAxisRole"/>, since raw
        /// <see cref="AxisCount"/> is 3 on any chain-capable hub no matter how
        /// many pedals are plugged in, and that difference changes the answer
        /// (a sole pedal's own configured Role vs the axis-order default).
        /// Never below 1 — a lane always has at least the one pedal.
        /// </summary>
        public int ConnectedAxisCount
        {
            get
            {
                int raw = AxisSlotCount;
                int n = 0;
                for (int a = 0; a < raw; a++)
                    if (IsAxisConnected(a)) n++;
                return n > 0 ? n : 1;
            }
        }

        /// <summary>Role→motor device id with no axis to fall back on (used by
        /// the calibration reads): the mapped device, else this lane's host id
        /// (0x12 on a USB pipe, 0x19 routed).</summary>
        public byte MotorDeviceForRole(int roleIndex)
        {
            var map = _roleToDevice;
            if (map != null && roleIndex >= 0 && !RoleIsAmbiguous(roleIndex)
                && map.TryGetValue(roleIndex, out var dev))
                return dev;
            var loc = _roleLocality;
            if (roleIndex >= 0 && loc != null && roleIndex < loc.Length && loc[roleIndex] == LocalityRemote)
                foreach (var id in MotorIds) if (id != HostDeviceId) return id;
            return HostDeviceId;
        }

        private static int CalibIndex(string name)
        {
            switch (name)
            {
                case "mbooster-throttle-min": return 0;
                case "mbooster-throttle-max": return 1;
                case "mbooster-brake-min":    return 2;
                case "mbooster-brake-max":    return 3;
                case "mbooster-clutch-min":   return 4;
                case "mbooster-clutch-max":   return 5;
                default: return -1;
            }
        }

        private static string RoleName(int roleIndex) =>
            roleIndex == 0 ? "Throttle" : roleIndex == 1 ? "Brake" : roleIndex == 2 ? "Clutch" : "?";

        /// <summary>Record a per-role min/max calibration read for a device id
        /// (host 0x12 from RequestCalibrationReads, chained 0x1d/0x1e from
        /// ProbeChainDevices) and re-derive the role→motor map.</summary>
        private void StoreCalib(byte device, string name, int value)
        {
            int idx = CalibIndex(name);
            if (idx < 0) return;
            lock (_calibLock)
            {
                if (!_deviceCalib.TryGetValue(device, out var arr))
                {
                    arr = new int[6];
                    for (int i = 0; i < 6; i++) arr[i] = -1;
                    _deviceCalib[device] = arr;
                }
                arr[idx] = value;
            }
            RecomputeChainRoleMap();
        }

        // Latest value of each register in StatusReadNames plus the motor
        // calibration status, keyed "<dev hex>:<command name>" — per device,
        // because a chain answers these from whichever unit was addressed and
        // a calibration routine has to read back the state of the pedal IT is
        // driving, not the host's. mbooster-sleep-minutes, the role registers
        // and mbooster-motor-cal-locate have decoded meanings; the rest ride along
        // so a support bundle shows them (they read as per-unit constants in
        // every capture so far — see docs/protocol/devices/mbooster.md).
        private readonly System.Collections.Generic.Dictionary<string, int> _statusRegs =
            new System.Collections.Generic.Dictionary<string, int>();
        private readonly object _statusLock = new object();

        /// <summary>Host unit's auto-sleep timeout in minutes (register 0xB4,
        /// 0 = off), -1 = not read yet.</summary>
        public int SleepMinutesReadback => StatusValue(HostDeviceId, "mbooster-sleep-minutes");

        /// <summary>
        /// Motor rotor-locate status for a device id, from the group-0x2A echo:
        /// 1 = running, 3 = complete, -1 = nothing seen yet. No failure value
        /// has ever been captured.
        /// </summary>
        public int MotorCalStateFor(byte device) => StatusValue(device, "mbooster-motor-cal-locate");

        private int StatusValue(byte device, string name)
        {
            lock (_statusLock)
                return _statusRegs.TryGetValue($"{device:x2}:{name}", out var v) ? v : -1;
        }

        private void StoreStatusRegister(byte device, string name, int value)
        {
            if (name != "mbooster-motor-cal-locate" && Array.IndexOf(StatusReadNames, name) < 0) return;
            string key = $"{device:x2}:{name}";
            bool firstMotorRole;
            lock (_statusLock)
            {
                firstMotorRole = name == "mbooster-status-22" && !_statusRegs.ContainsKey(key);
                _statusRegs[key] = value;
            }
            // The unit's motor-pedal role decides who owns its singleton
            // registers (OwnsSingletonRegisters); the connect-time apply ran
            // before it was read, so re-apply now that it's known.
            if (firstMotorRole)
            {
                try { RoutingResolved?.Invoke(false); }
                catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] RoutingResolved handler: {ex.Message}"); }
            }
        }

        // Latest read-back / write-echo of each per-role output register
        // (dir, min, max, y1..y5) and the brake config registers below, keyed
        // "<dev hex>:<command name>". Seeds the Pedals tab for a passive pedal
        // the profile holds no override for, and lets the connect/profile apply
        // skip what the unit already holds. Cleared on disconnect.
        private readonly System.Collections.Generic.Dictionary<string, int> _outputRegs =
            new System.Collections.Generic.Dictionary<string, int>();

        private static readonly HashSet<string> CachedConfigRegisters = new HashSet<string>(StringComparer.Ordinal)
        {
            "mbooster-brake-angle-ratio", "mbooster-brake-threshold",
            "mbooster-brake-travel-start", "mbooster-brake-travel-end",
            "mbooster-brake-endstop-front", "mbooster-brake-endstop-end",
            "mbooster-brake-friction-0", "mbooster-brake-friction-1",
            "mbooster-brake-damping-press", "mbooster-brake-damping-release",
            "mbooster-brake-deadzone", "mbooster-brake-maxforce",
            "mbooster-brake-feelcurve-1", "mbooster-brake-feelcurve-2", "mbooster-brake-feelcurve-3",
            "mbooster-brake-feelcurve-4", "mbooster-brake-feelcurve-5", "mbooster-brake-feelcurve-6",
            "mbooster-brake-feelcurve-x-1", "mbooster-brake-feelcurve-x-2", "mbooster-brake-feelcurve-x-3",
            "mbooster-brake-feelcurve-x-4", "mbooster-brake-feelcurve-x-5", "mbooster-brake-feelcurve-x-6",
        };

        private static bool IsOutputRegister(string name)
        {
            if (CachedConfigRegisters.Contains(name)) return true;
            if (!name.StartsWith("mbooster-", StringComparison.Ordinal)) return false;
            int dash = name.LastIndexOf('-');
            // "mbooster-<role>-<field>": a single-segment name
            // (mbooster-capabilities) has no role and threw here.
            if (dash <= 9) return false;
            string field = name.Substring(dash + 1);
            string role = name.Substring(9, dash - 9);
            if (role != "throttle" && role != "brake" && role != "clutch") return false;
            return field == "dir" || field == "min" || field == "max"
                || (field.Length == 2 && field[0] == 'y' && field[1] >= '1' && field[1] <= '5');
        }

        // Float output registers (y1..y5, sensor ratio) as reported, unrounded —
        // what a float write is compared against. Guarded by _statusLock.
        private readonly Dictionary<string, float> _outputFloatRegs = new Dictionary<string, float>();
        // Well below the profile's resolution, above float round-trip noise.
        private const float FloatRegisterTolerance = 0.01f;

        // Latest live load-cell force per unit (N) and when it arrived
        // (Stopwatch ticks). Guarded by _statusLock.
        private readonly Dictionary<byte, (float Newtons, long Ticks)> _pressureWeight =
            new Dictionary<byte, (float, long)>();

        private const string PressureWeightName = "mbooster-pressure-weight";

        private readonly MBoosterPedalTheta _pedalTheta = new MBoosterPedalTheta();

        // The host can report zero for a pedal connected to a chained unit.
        // Address the same physical unit as the pressure read.
        internal void RequestPedalTheta(byte device, MBoosterRole role)
        {
            string? command = MBoosterPedalTheta.Command(role);
            if (command != null) SendRead(command, device);
        }

        internal int PedalThetaRaw(byte device, MBoosterRole role, TimeSpan maxAge) =>
            _pedalTheta.Read(device, role, maxAge);

        private void StorePressureWeight(byte device, in ParsedResponse r)
        {
            if (r.Name != PressureWeightName || !(r.FloatValue is float n) || float.IsNaN(n) || float.IsInfinity(n)) return;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (_statusLock) _pressureWeight[device] = (n, now);
        }

        /// <summary>Ask <paramref name="device"/> for its live load-cell force
        /// (Pit House's <c>pressure_weight</c>); see <see cref="PressureWeightN"/>.</summary>
        public bool RequestPressureWeight(byte device) => SendRead(PressureWeightName, device);

        internal (float Newtons, long Ticks) LastPressureWeight(byte device)
        {
            lock (_statusLock)
                return _pressureWeight.TryGetValue(device, out var sample) ? sample : (float.NaN, 0L);
        }

        /// <summary>The live load-cell force <paramref name="device"/> last
        /// reported, in N; NaN when nothing arrived within
        /// <paramref name="maxAge"/>.</summary>
        public float PressureWeightN(byte device, TimeSpan maxAge)
        {
            var v = LastPressureWeight(device);
            double age = (System.Diagnostics.Stopwatch.GetTimestamp() - v.Ticks) / (double)System.Diagnostics.Stopwatch.Frequency;
            return age <= maxAge.TotalSeconds ? v.Newtons : float.NaN;
        }

        private readonly Dictionary<byte, (float Value, long Ticks)> _ratioSamples =
            new Dictionary<byte, (float, long)>();

        internal (float Value, long Ticks) LastSensorRatio(byte device)
        {
            lock (_statusLock) return _ratioSamples.TryGetValue(device, out var value) ? value : (-1f, 0L);
        }

        private void StoreOutputRegister(byte device, in ParsedResponse r)
        {
            if (!IsOutputRegister(r.Name)) return;
            string key = $"{device:x2}:{r.Name}";
            lock (_statusLock)
            {
                _outputRegs[key] = RegisterValue(r);
                if (r.FloatValue is float f) _outputFloatRegs[key] = f;
                if (r.Name == LoadCellRatioRecovery.Register && r.FloatValue is float ratio)
                    _ratioSamples[device] = (ratio, System.Diagnostics.Stopwatch.GetTimestamp());
            }
        }

        /// <summary>
        /// A read-back as the int cache holds it: float registers rounded (the
        /// parser's IntValue truncates them).
        /// </summary>
        private static int RegisterValue(in ParsedResponse r)
        {
            if (r.FloatValue is float f && !float.IsNaN(f) && !float.IsInfinity(f))
                return (int)Math.Round(f);
            return r.IntValue;
        }

        /// <summary>Device-reported value of a per-role output register on
        /// <paramref name="device"/>, or -1 if it hasn't answered yet.</summary>
        public int OutputRegisterValue(byte device, string name)
        {
            lock (_statusLock)
                return _outputRegs.TryGetValue($"{device:x2}:{name}", out var v) ? v : -1;
        }

        /// <summary>Whether <paramref name="device"/> already reports float
        /// output register <paramref name="name"/> at <paramref name="value"/>
        /// (read-back or write echo). False until it has reported.</summary>
        public bool UnitHoldsFloat(byte device, string name, float value)
        {
            lock (_statusLock)
                return _outputFloatRegs.TryGetValue($"{device:x2}:{name}", out var v)
                    && Math.Abs(v - value) < FloatRegisterTolerance;
        }

        // Every one of these registers is a flash parameter on the unit
        // (firmware param_manage "Written", AA3FY2YZ): a write the unit already
        // reports (read-back or echo) is skipped, from the apply and the UI
        // alike. A dropped write leaves the old value cached, so it's retried.
        private bool UnitHolds(byte device, string name, int value) =>
            IsOutputRegister(name) ? OutputRegisterValue(device, name) == value
            : name == "mbooster-sleep-minutes" && StatusValue(device, name) == value;

        /// <summary>Send a Segmented Damping frame unless it matches the last
        /// one sent to that unit since connect (the frame has no named
        /// read-back to compare against) and no plain damping went out since.
        /// Plain (0xAD) and Segmented (0xB7) damping are latest-wins on the
        /// unit, so whichever is meant to apply must be written last.</summary>
        public void SendSegmentedDampingIfChanged(byte[] frame, byte device)
        {
            lock (_lastSegDamp)
            {
                if (_lastSegDamp.TryGetValue(device, out var last)
                    && System.Linq.Enumerable.SequenceEqual(last, frame))
                    return;
                _lastSegDamp[device] = frame;
                _plainDampingLatest.Remove(device);
            }
            SendSettingsFrame(frame);
        }

        /// <summary>Write plain Virtual Damping (0xAD press/release raw). Both
        /// are forced when a Segmented Damping frame went out after the last
        /// plain write — see <see cref="SendSegmentedDampingIfChanged"/>.</summary>
        public void SendPlainDamping(int pressRaw, int releaseRaw, byte device)
        {
            if (!_connection.IsConnected) return;
            bool force;
            lock (_lastSegDamp)
            {
                force = _plainDampingLatest.Add(device);
                _lastSegDamp.Remove(device);
            }
            SendIntWrite("mbooster-brake-damping-press", pressRaw, device, force);
            SendIntWrite("mbooster-brake-damping-release", releaseRaw, device, force);
        }

        // Last Segmented Damping frame sent, per device id, while it is the
        // unit's latest damping write. Cleared on disconnect.
        private readonly Dictionary<byte, byte[]> _lastSegDamp = new Dictionary<byte, byte[]>();
        // Units whose latest damping write was plain (0xAD). Guarded by _lastSegDamp.
        private readonly HashSet<byte> _plainDampingLatest = new HashSet<byte>();

        /// <summary>Snapshot of the status registers for the diagnostics dump,
        /// keyed "&lt;dev hex&gt;:&lt;command name&gt;".</summary>
        public System.Collections.Generic.Dictionary<string, int> StatusRegisters()
        {
            lock (_statusLock)
                return new System.Collections.Generic.Dictionary<string, int>(_statusRegs);
        }

        /// <summary>
        /// Role→motor/config device map for a chain. Sources, in priority order:
        /// the sole-active shortcut (one motor = the host), the host heartbeat's
        /// locality evidence (<see cref="RoleLocality"/>, applied by
        /// <see cref="ApplyLocalityEvidence"/>), then the per-device min/max
        /// fingerprint (<see cref="FingerprintRoleMap"/>) for whatever the
        /// heartbeat left open. A role none of them decides stays unmapped and
        /// the resolvers fall back as before.
        /// </summary>
        private void RecomputeChainRoleMap()
        {
            // Single active pedal: its role owns the one motor, which is this
            // lane's host — 0x12 on a USB pipe, HostDeviceId (0x19) routed.
            // Passive pedals have no motor at all, and their output calibration
            // lives on the host too (it answers all three roles' min/max), so
            // nothing else needs a mapping.
            int soleActive = SoleActiveAxis();
            if (soleActive >= 0)
            {
                var soleRole = AxisRole(soleActive);
                int soleRoleIdx = RoleIndexOf(soleRole);
                if (soleRoleIdx >= 0)
                {
                    PublishRoleMap(new Dictionary<int, byte> { [soleRoleIdx] = HostDeviceId });
                    return;
                }
            }

            var roleToDev = new Dictionary<int, byte>();
            var decided = new HashSet<int>();
            ApplyLocalityEvidence(roleToDev, decided);
            // The fingerprint fills only what the heartbeat left open and never
            // re-uses a unit the heartbeat already placed.
            foreach (var kv in FingerprintRoleMap())
            {
                if (decided.Contains(kv.Key) || roleToDev.ContainsValue(kv.Value)) continue;
                roleToDev[kv.Key] = kv.Value;
            }
            PublishRoleMap(roleToDev);
        }

        /// <summary>Chained ids that have answered a min/max read on this lane,
        /// ascending — the only ids a remote role may be placed on.</summary>
        private List<byte> AnsweredChainIds()
        {
            var ids = new List<byte>();
            lock (_calibLock)
                foreach (var dev in _deviceCalib.Keys)
                    if (dev != HostDeviceId) ids.Add(dev);
            ids.Sort();
            return ids;
        }

        /// <summary>
        /// Place roles from the host heartbeat's locality evidence (see
        /// <see cref="RoleLocality"/>): the one host-local active role goes to
        /// <see cref="HostDeviceId"/>; remote active roles go to the chained ids
        /// that answered, when the counts agree. Two chained units are told
        /// apart by the fingerprint if it names both on distinct answering ids,
        /// else by role order (logged as unverified). Each active pedal is one
        /// unit, so once every unit but one is placed the last active role takes
        /// it by elimination. Passive pedals have no unit of their own and are
        /// skipped once the types are known.
        /// </summary>
        private void ApplyLocalityEvidence(Dictionary<int, byte> roleToDev, HashSet<int> decided)
        {
            var loc = _roleLocality;
            if (loc == null) return;
            var types = _axisTypes;
            bool typesKnown = types != null && AxisTypesComplete;

            var active = new List<int>();
            int hostRole = -1, hostCount = 0;
            var remotes = new List<int>();
            for (int r = 0; r < 3 && r < loc.Length; r++)
            {
                if (typesKnown)
                {
                    if (r >= types!.Length || types[r] != 1) continue;
                    active.Add(r);
                }
                else if (_connectedAxes != null && !IsAxisConnected(r)) continue;
                if (loc[r] == LocalityHost) { hostRole = r; hostCount++; }
                else if (loc[r] == LocalityRemote) remotes.Add(r);
            }
            if (hostCount > 1)
            {
                LogChainEvidenceOnce("heartbeat marks more than one pedal as local to the host — locality ignored");
                return;
            }
            if (hostCount == 1) { roleToDev[hostRole] = HostDeviceId; decided.Add(hostRole); }

            var chained = AnsweredChainIds();
            if (remotes.Count > 0 && chained.Count > 0)
            {
                if (remotes.Count == 1 && chained.Count == 1)
                {
                    roleToDev[remotes[0]] = chained[0];
                    decided.Add(remotes[0]);
                }
                else if (remotes.Count == chained.Count)
                {
                    var fp = FingerprintRoleMap();
                    var used = new HashSet<byte>();
                    bool fpNamesAll = true;
                    foreach (var r in remotes)
                        if (!fp.TryGetValue(r, out var d) || !chained.Contains(d) || !used.Add(d)) { fpNamesAll = false; break; }
                    for (int i = 0; i < remotes.Count; i++)
                    {
                        roleToDev[remotes[i]] = fpNamesAll ? fp[remotes[i]] : chained[i];
                        decided.Add(remotes[i]);
                    }
                    if (!fpNamesAll)
                        LogChainEvidenceOnce($"{remotes.Count} chained units answer and nothing tells them apart — assigned by role order, unverified");
                }
                else
                    LogChainEvidenceOnce($"heartbeat names {remotes.Count} chained pedal(s) but {chained.Count} chained id(s) answered — those roles stay unplaced");
            }

            if (!typesKnown) return;
            var units = new List<byte> { HostDeviceId };
            units.AddRange(chained);
            if (active.Count != units.Count) return;
            var openRoles = new List<int>();
            foreach (var r in active) if (!decided.Contains(r)) openRoles.Add(r);
            var openUnits = new List<byte>();
            foreach (var u in units) if (!roleToDev.ContainsValue(u)) openUnits.Add(u);
            if (openRoles.Count == 1 && openUnits.Count == 1)
            {
                roleToDev[openRoles[0]] = openUnits[0];
                decided.Add(openRoles[0]);
            }
        }

        private readonly HashSet<string> _chainEvidenceLogged = new HashSet<string>(StringComparer.Ordinal);
        private void LogChainEvidenceOnce(string msg)
        {
            lock (_chainEvidenceLogged)
                if (_chainEvidenceLogged.Count >= LoggedSetCap || !_chainEvidenceLogged.Add(msg)) return;
            MozaLog.Warn($"[AZOM/mBooster] {ShortIdentity(Identity)}: {msg}");
        }

        /// <summary>
        /// Per-device min/max fingerprint. Premise, from the 2026-09-08 Pit House
        /// chain: a unit stores only ITS OWN pedal's calibration and reads the
        /// 0/100 default for the others, so its one non-default pair names its
        /// role (host brake 16/99, chained throttle 3/99). KG143GNC falsified
        /// the "others read 0/100" half on both units (host T 0/95 B 13/100;
        /// chained T 3/97 B 1/97 C 0/97), which is why this is a tie-breaker
        /// behind the heartbeat rather than the primary source. Roles
        /// <see cref="ConnectedAxes"/> reports as absent are excluded (the host
        /// keeps stale registers for detached pedals); a device with zero or
        /// several non-default pairs is left out; two devices claiming one role
        /// cancel each other.
        /// </summary>
        private Dictionary<int, byte> FingerprintRoleMap()
        {
            List<KeyValuePair<byte, int[]>> devices;
            lock (_calibLock)
            {
                devices = new List<KeyValuePair<byte, int[]>>(_deviceCalib.Count);
                foreach (var kv in _deviceCalib)
                    devices.Add(new KeyValuePair<byte, int[]>(kv.Key, (int[])kv.Value.Clone()));
            }
            var connected = _connectedAxes; // axis = hardware role (see _slotAxis); null until PD Linked

            var roleToDev = new Dictionary<int, byte>();
            var conflict = new HashSet<int>();
            foreach (var kv in devices)
            {
                int[] c = kv.Value;
                bool full = true;
                for (int i = 0; i < 6; i++) if (c[i] < 0) full = false;
                if (!full) continue;

                // The one register that isn't the 0..100 unconfigured default
                // names this device's own pedal. Registers for roles with no
                // physically-connected pedal are stale — skip them.
                int role = -1, count = 0;
                for (int r = 0; r < 3; r++)
                {
                    if (connected != null && (r >= connected.Length || !connected[r])) continue;
                    if (!(c[r * 2] == 0 && c[r * 2 + 1] == 100)) { role = r; count++; }
                }
                if (count != 1) continue; // uncalibrated / ambiguous — leave to fallback

                if (roleToDev.TryGetValue(role, out var existing) && existing != kv.Key)
                    conflict.Add(role); // two devices claim one role — trust neither
                else
                    roleToDev[role] = kv.Key;
            }
            foreach (var r in conflict) roleToDev.Remove(r);
            return roleToDev;
        }

        /// <summary>Swap in a resolved role→motor map and log it once per
        /// distinct signature. An empty map is ignored so a transient read gap
        /// never drops a mapping that already resolved.</summary>
        private void PublishRoleMap(Dictionary<int, byte> roleToDev)
        {
            if (roleToDev.Count == 0) return;
            _roleToDevice = roleToDev;
            bool roleConfirmed = ResolvePendingRoles(roleToDev);

            var sb = new StringBuilder();
            for (int role = 0; role < 3; role++)
                if (roleToDev.TryGetValue(role, out var d))
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(RoleName(role)).Append("=0x").Append(d.ToString("x2"));
                }
            string sig = sb.ToString();
            bool reapplied = false;
            if (sig != _lastRoleMapLogged)
            {
                _lastRoleMapLogged = sig;
                MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} mapped pedal roles → motors: {sig}");
                // A map change IS a routing change: announce it and let the
                // RoutingResolved re-apply reach the units it now names — a
                // chained unit answering its probe after the connect-time apply
                // is the normal order of events.
                reapplied = LogRoutingDecision();
            }
            // A confirmed role write re-applies even when the map reads the
            // same, so the role-keyed registers land under the new role.
            if (roleConfirmed && !reapplied)
            {
                MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} role write confirmed by heartbeat — re-applying");
                LogRoutingDecision(force: true);
            }
        }

        private void OnConnectionDisconnected()
        {
            _detected = false;
            _chainProbed = false;
            // _roleLocality (host/remote per role) is topology, kept like
            // _axisTypes; the map re-derives from it as soon as the chain probe
            // answers again.
            _roleToDevice = null;
            _lastRoleMapLogged = "";
            _lastRoutingLogged = "";
            _deviceReportedMaxThresholdKg = -1;
            // Drop parked calibration writes — the port is gone. Every value is
            // already in the profile, so the next connect's ApplyMBoosterToHardware
            // carries it (same rationale as HardwareApplier's own flush teardown).
            try { StopCalibFlushTimer(flush: false); } catch { }
            lock (_calibLock) _deviceCalib.Clear();
            // A different physical pedal may occupy a chain slot after
            // reconnect. Do not combine cached and freshly read serial halves.
            lock (_unitIdentity) { _unitIdentity.Clear(); _unitFirmware.Clear(); }
            _serialPartA = _serialPartB = "";
            // Re-probe proven chained ids on the next connect — their answers
            // are what the role map needs, and _deviceCalib was just cleared.
            // The discovered set itself is kept: it identifies this rig's
            // topology, which a port bounce doesn't change.
            lock (_routedChainProbed) _routedChainProbed.Clear();
            // Status read-backs describe a live device; a stale motor status
            // surviving a reconnect would let a calibration runner conclude
            // "already complete" before the reconnected pedal has answered
            // anything.
            lock (_statusLock) _statusRegs.Clear();
            // Register values describe a live unit; a stale one would let the
            // next apply skip a write the reconnected unit needs.
            lock (_statusLock) { _outputRegs.Clear(); _outputFloatRegs.Clear(); _pressureWeight.Clear(); _ratioSamples.Clear(); }
            _pedalTheta.Clear();
            // The next connect-time apply resends every feel-curve X.
            lock (_lastFeel) _lastFeel.Clear();
            lock (_lastSegDamp) { _lastSegDamp.Clear(); _plainDampingLatest.Clear(); }
        }

        private void OnConnectionMessage(byte[] data)
        {
            if (_disposed || data == null || data.Length < 2) return;
            // Routed lane rides a SHARED base/hub pipe carrying every
            // peripheral's traffic — only frames sourced from OUR pedal
            // sub-device id (nibble-swapped in the source byte) belong to
            // this lane. Applies to the 0x0E diagnostics too, which carry
            // the same swapped source byte (0x91 for dev 0x19).
            if (!_ownsConnection && data[1] != _swappedHostId
                && !IsDiscoveredRoutedChainSource(data))
                return;
            // Firmware debug/diagnostic group (0x0E) is normally silenced as noise,
            // but the mBooster streams useful chain-layout lines here ("PD Linked:
            // [T x B y C z]", "<pedal> is connected, type: active/passive pedal").
            // Surface those once each so a support bundle shows the physical chain;
            // drop the rest.
            if (data[0] == MozaProtocol.FirmwareDebugGroup)
            {
                if (MozaMBoosterProtocol.TryParseErrorReport(data, out ushort errorCode))
                {
                    OnFirmwareErrorReport(data[1], errorCode);
                    return;
                }
                LogPedalDiagnosticIfRelevant(data);
                return;
            }

            // A response from a chained unit carries the nibble-swapped device
            // byte at data[1] (0x1d→0xd1, 0x1e→0xe1); the host 0x12→0x21 falls
            // through to the identity handling below. Everything a chained unit
            // says is booked under ITS id — read-backs feed the role map and
            // the status block, write-echoes (0xa4) included: routed through
            // the host arm they were stored, logged and even latched detection
            // as the host's own values (KG143GNC: both units' Travel / feel-
            // curve read-backs interleaved 74 ms apart under one name). Never
            // let a chain response run the host identity switch.
            if (data[1] == 0xd1 || data[1] == 0xe1)
            {
                if (data[0] == 0x80 || data.Length < 3) return; // keepalive ack
                if (data[0] == 0xa4 && data[2] == MozaMBoosterProtocol.CmdMotorWrite) return; // ~50 Hz motor-write echo
                int unswapped = ((data[1] & 0x0f) << 4) | ((data[1] & 0xf0) >> 4);
                var probe = MozaResponseParser.Parse(data, busHint: "mbooster");
                if (probe.HasValue && probe.Value.Name != null)
                {
                    if (data[0] == 0xa5 && (probe.Value.Name == MBoosterPedalTheta.Throttle ||
                        probe.Value.Name == MBoosterPedalTheta.Brake))
                    {
                        _pedalTheta.Store(probe.Value);
                        return; // High-rate position samples do not belong in the chain probe log.
                    }
                    StoreCalib((byte)unswapped, probe.Value.Name, probe.Value.IntValue);
                    // A calibration routine driving a CHAINED pedal reads its
                    // motor-locate status back through this branch, not the
                    // host arm below.
                    StoreStatusRegister((byte)unswapped, probe.Value.Name, probe.Value.IntValue);
                    StoreOutputRegister((byte)unswapped, probe.Value);
                    StorePressureWeight((byte)unswapped, probe.Value);
                    StoreUnitIdentity((byte)unswapped, probe.Value.Name, probe.Value.ArrayValue);
                }
                // Log each distinct READ response once; write-echoes change with
                // every slider tick and would exhaust the cap, as would the live force.
                if (data[0] == 0xa4 || probe?.Name == PressureWeightName) return;
                string hex = ToHex(data);
                bool isNew;
                // Wire-derived key: cap so a response carrying a changing value can't
                // grow the set for the controller's lifetime.
                lock (_chainProbeLogged) isNew = _chainProbeLogged.Count < LoggedSetCap && _chainProbeLogged.Add(hex);
                if (isNew)
                {
                    string decoded = probe.HasValue
                        ? $"{probe.Value.Name} int={probe.Value.IntValue} bytes=[{ToHex(probe.Value.ArrayValue)}]"
                        : "(unparsed)";
                    MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} chain-probe dev=0x{unswapped:x2} resp=[{hex}] {decoded}");
                }
                return;
            }

            var result = MozaResponseParser.Parse(data, busHint: "mbooster");
            if (!result.HasValue) return;
            var r = result.Value;
            if (r.Name == null || !r.Name.StartsWith("mbooster-", StringComparison.Ordinal))
                return;

            // First valid mbooster-* response latches detection (fires DetectedRisingEdge).
            MarkDetected();

            // Identity read-backs — the mBooster answers the wheelbase's own serial/
            // model/presence probe surface (capture-verified). Reassemble the serial
            // + capture model/presence here so the device is identified by its own
            // stable serial rather than the port-topology instance id.
            switch (r.Name)
            {
                case "mbooster-serial-a":
                    _serialPartA = MozaData.ParseNullTerminatedString(r.ArrayValue ?? Array.Empty<byte>());
                    TryCompleteSerial();
                    break;
                case "mbooster-serial-b":
                    _serialPartB = MozaData.ParseNullTerminatedString(r.ArrayValue ?? Array.Empty<byte>());
                    TryCompleteSerial();
                    break;
                case "mbooster-model-name":
                    string model = MozaData.ParseNullTerminatedString(r.ArrayValue ?? Array.Empty<byte>());
                    bool modelChanged = !string.Equals(model, ModelName, StringComparison.Ordinal);
                    ModelName = model;
                    MozaLog.Debug($"[AZOM/mBooster] {ShortIdentity(Identity)} model='{ModelName}'");
                    if (modelChanged && !string.IsNullOrEmpty(model))
                    {
                        try { ModelNameResolved?.Invoke(model); }
                        catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] ModelNameResolved handler: {ex.Message}"); }
                    }
                    break;
                case "mbooster-presence":
                    // Sub-device COUNT byte offset isn't pinned yet (wheelbase reads
                    // data[0]; a real 2-pedal chain capture shows "00 02", so the
                    // count may be the last byte). Store the best-effort int and log
                    // the raw bytes so the offset can be confirmed from a bundle.
                    SubDeviceCount = r.IntValue;
                    MozaLog.Debug($"[AZOM/mBooster] {ShortIdentity(Identity)} presence raw=[{ToHex(r.ArrayValue)}] intVal={r.IntValue}");
                    if (SubDeviceCount > 1)
                    {
                        // Ambiguous by itself — a STANDALONE unit reports the same
                        // [00 02] as a 2-pedal chain, so this only says "maybe a
                        // chain, route per axis for now". The active/passive type
                        // diagnostic settles it seconds later and LogRoutingDecision
                        // reports the final answer.
                        MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} presence reports subDevs={SubDeviceCount} (ambiguous: standalone and 2-pedal chain look alike) — provisionally routing effects per axis: ax0=0x{MotorDeviceForAxis(0):x2} ax1=0x{MotorDeviceForAxis(1):x2} ax2=0x{MotorDeviceForAxis(2):x2}");
                        ProbeChainDevices();
                    }
                    break;
                case "mbooster-device-type":
                    StoreUnitFirmware(HostDeviceId, r.ArrayValue);
                    MozaLog.Debug($"[AZOM/mBooster] {ShortIdentity(Identity)} device-type=[{ToHex(r.ArrayValue)}]");
                    break;
                case MBoosterPedalTheta.Throttle:
                case MBoosterPedalTheta.Brake:
                    if (data[0] == 0xa5 && data[1] == _swappedHostId) _pedalTheta.Store(r);
                    break;
                case PressureWeightName:
                    // Polled every 80 ms while shown: no per-read log.
                    StorePressureWeight(HostDeviceId, r);
                    StoreStatusRegister(HostDeviceId, r.Name, r.IntValue);
                    break;
                default:
                    // Calibration read-backs — log at Debug so the bundle shows what
                    // the device returned. Mapping into settings happens plugin-side.
                    // The host's (0x12 USB / 0x19 routed) per-role min/max feeds the
                    // chain role→motor map.
                    if (r.Name == "mbooster-brake-threshold")
                        DeviceReportedMaxThresholdKg =
                            (float)MozaMBoosterProtocol.DecodeThresholdKg(r.IntValue);
                    StoreStatusRegister(HostDeviceId, r.Name, r.IntValue);
                    StoreOutputRegister(HostDeviceId, r);
                    StoreCalib(HostDeviceId, r.Name, r.IntValue);
                    MozaLog.Debug($"[AZOM/mBooster] {ShortIdentity(Identity)} {r.Name} = {r.IntValue}");
                    if (r.Name == "mbooster-status-21" || r.Name == "mbooster-status-22" || r.Name == "mbooster-status-23")
                        RederiveAxisViews();
                    break;
            }
        }

        /// <summary>Concatenate the two serial halves once both have arrived.</summary>
        private void TryCompleteSerial()
        {
            if (string.IsNullOrEmpty(_serialPartA) || string.IsNullOrEmpty(_serialPartB)) return;
            string full = _serialPartA + _serialPartB;
            if (string.Equals(full, Serial, StringComparison.Ordinal)) return;
            Serial = full;
            MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} serial={MozaLog.RedactId(full)} (len={full.Length})");
            try { SerialResolved?.Invoke(Identity, full); }
            catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] SerialResolved handler: {ex.Message}"); }
        }

        private static string ToHex(byte[]? b) =>
            b == null ? "" : BitConverter.ToString(b).Replace("-", " ").ToLowerInvariant();

        // Each distinct diagnostic line logged once — the device re-streams these
        // continuously, so an unguarded log would flood the support bundle.
        // Dedupes the LOG only: every line is still parsed.
        private readonly HashSet<string> _diagLinesLogged = new HashSet<string>(StringComparer.Ordinal);
        // The once-only log sets are keyed by device-emitted text; cap them.
        // Once full, new entries just go unlogged.
        private const int LoggedSetCap = 256;
        // _slotConnected holds a live "PD Linked" reading, not the seed.
        private bool _slotConnectedLive;

        // EXPERIMENTAL chain-mapping probe (see ProbeChainDevices): fired once
        // per connection when a chain is detected; each distinct chain-device
        // response is logged once.
        private volatile bool _chainProbed;
        private readonly HashSet<string> _chainProbeLogged = new HashSet<string>(StringComparer.Ordinal);

        // device-id → its reported [Tmin,Tmax,Bmin,Bmax,Cmin,Cmax] calibration
        // (-1 = not read yet). The host 0x12 aggregates every pedal's per-role
        // calibration; a chained single-pedal device reports only its OWN
        // pedal's calibration. That difference is what lets RecomputeChainRoleMap
        // work out which physical pedal (role) each chained motor id is.
        private readonly object _calibLock = new object();
        private readonly Dictionary<byte, int[]> _deviceCalib = new Dictionary<byte, int[]>();
        // Resolved role index (0=Throttle,1=Brake,2=Clutch) → motor device id,
        // from the calibration match. null/absent = unresolved → routing falls
        // back to the axis-index mapping (never worse than before).
        private volatile Dictionary<int, byte>? _roleToDevice;
        private string _lastRoleMapLogged = "";

        // (device, code) pairs already logged — a unit repeats an unacked
        // report once a second.
        private readonly HashSet<int> _errorReportsLogged = new HashSet<int>();

        /// <summary>
        /// A unit's group-0x0E error report. Ack the codes Pit House acks, the
        /// same way it does, so the unit stops repeating them — see
        /// <see cref="MozaMBoosterProtocol.BuildErrorAckFrame"/>.
        /// </summary>
        private void OnFirmwareErrorReport(byte source, ushort code)
        {
            byte dev = (byte)(((source & 0x0f) << 4) | ((source & 0xf0) >> 4));
            bool ack = MozaMBoosterProtocol.IsAcknowledgedErrorCode(code);
            if (ack) SendOneShot(MozaMBoosterProtocol.BuildErrorAckFrame(code, dev));
            bool first;
            lock (_errorReportsLogged)
                first = _errorReportsLogged.Count < LoggedSetCap && _errorReportsLogged.Add((dev << 16) | code);
            if (first)
                MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} firmware error {code} from 0x{dev:x2}"
                    + (ack ? " — acked" : " — not acked (Pit House doesn't ack this code)"));
        }

        private void LogPedalDiagnosticIfRelevant(byte[] data)
        {
            var sb = new StringBuilder(data.Length);
            foreach (var ch in data)
                if (ch >= 0x20 && ch < 0x7f) sb.Append((char)ch);
            string ascii = sb.ToString().Trim();
            if (ascii.Length == 0) return;
            // Publish every printable line BEFORE the connectivity filter and
            // the dedupe set below: a calibration routine's own progress lines
            // ("Pedal Calib Start/Backward/Forward/End", "compen_theta_e …",
            // "Rotor Not Located") are none of the things this method keeps,
            // and they repeat verbatim on a second run, which the dedupe set
            // would swallow.
            try { FirmwareLogLine?.Invoke(ascii); }
            catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] FirmwareLogLine handler: {ex.Message}"); }
            // A chained unit on a ROUTED lane announces itself here and nowhere
            // else — this is the only way to learn it exists without writing
            // blind to an id that may belong to another peripheral.
            DiscoverRoutedChainDevice(data, ascii);
            // Only the HOST describes the lane: its heartbeat lists every pedal
            // slot, each slot's type, link statistics for the units it reaches
            // over the chain and its own pedal's angles. A chained unit's own
            // block ("PD Linked: 1", "Theta:[…]") is one pedal with no role, and
            // on a shared base/hub pipe other peripherals log here too.
            if (data.Length < 2 || data[1] != _swappedHostId) return;
            ParseHostHeartbeatLine(ascii);
        }

        private void ParseHostHeartbeatLine(string ascii)
        {
            if (ascii.IndexOf("Active pedal heartbeat log", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                // A dropped "Log the end" must not lose the previous block.
                CommitHeartbeatBlock();
                Array.Clear(_blockRemote, 0, _blockRemote.Length);
                for (int i = 0; i < _blockLocalMin.Length; i++) _blockLocalMin[i] = double.NaN;
                _blockOpen = true;
                return;
            }
            if (ascii.IndexOf("Log the end", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                CommitHeartbeatBlock();
                return;
            }
            // "<Role> Mean Loss Rate / Max Loss Rate / Max Recv Gap" — link
            // statistics exist only for a pedal reached over the chain link.
            bool linkStats =
                (ascii.IndexOf("Loss", StringComparison.OrdinalIgnoreCase) >= 0 && ascii.IndexOf("Rate", StringComparison.OrdinalIgnoreCase) >= 0)
                || (ascii.IndexOf("Recv", StringComparison.OrdinalIgnoreCase) >= 0 && ascii.IndexOf("Gap", StringComparison.OrdinalIgnoreCase) >= 0);
            if (linkStats)
            {
                int slot = RoleSlotIn(ascii);
                if (slot >= 0) { _blockRemote[slot] = true; _blockOpen = true; }
                return;
            }
            // "B-PD:[min 0.00000 max 24.30 angle 8.10]" (long form: "Brake
            // calibrate theta:[min …") — min 65535 = no local pedal in that role.
            if (TryParsePedalMin(ascii, out int pdSlot, out double pdMin))
            {
                _blockLocalMin[pdSlot] = pdMin;
                _blockOpen = true;
                return;
            }
            if (ascii.IndexOf("PD Linked", StringComparison.OrdinalIgnoreCase) < 0 &&
                ascii.IndexOf("connected state", StringComparison.OrdinalIgnoreCase) < 0 &&
                ascii.IndexOf("pedal is connected", StringComparison.OrdinalIgnoreCase) < 0 &&
                ascii.IndexOf("not connected", StringComparison.OrdinalIgnoreCase) < 0)
                return;
            bool firstSeen;
            lock (_diagLinesLogged) firstSeen = _diagLinesLogged.Count < LoggedSetCap && _diagLinesLogged.Add(ascii);
            if (firstSeen) MozaLog.Debug($"[AZOM/mBooster] {ShortIdentity(Identity)} diag: {ascii}");

            // The heartbeat repeats these lines every block, so each one below
            // acts only when it changes the state it carries — a re-plugged
            // pedal brings back a line already seen once.

            // "PD Linked:[T 0 B 1 C 1]" — or, on newer firmware (device-type
            // 01-02-07-05, support bundle 2026-07-30), the long form "Pedals
            // connected state: [throttle 0 brake 1 clutch 0]". 1 = that pedal
            // slot is physically connected. Slots are the unit's channels; the
            // HID axis each lands on comes from _slotAxis.
            bool shortForm = ascii.IndexOf("PD Linked", StringComparison.OrdinalIgnoreCase) >= 0;
            bool longForm = !shortForm && ascii.IndexOf("connected state", StringComparison.OrdinalIgnoreCase) >= 0;
            if (shortForm || longForm)
            {
                int t = shortForm ? FlagAfter(ascii, 'T') : WordFlagAfter(ascii, "throttle");
                int b = shortForm ? FlagAfter(ascii, 'B') : WordFlagAfter(ascii, "brake");
                int c = shortForm ? FlagAfter(ascii, 'C') : WordFlagAfter(ascii, "clutch");
                var live = new[] { t == 1, b == 1, c == 1 };
                var prev = _slotConnected;
                // The first live reading lands even when it matches the seed:
                // ConnectivityResolved must see live data.
                if (t >= 0 && b >= 0 && c >= 0
                    && (!_slotConnectedLive || prev == null || !System.Linq.Enumerable.SequenceEqual(prev, live)))
                {
                    _slotConnectedLive = true;
                    _slotConnected = live;
                    RederiveAxisViews();
                    MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} connected pedals: T={t == 1} B={b == 1} C={c == 1}");
                    // Connectivity narrows which roles the calibration
                    // fingerprint may consider — re-derive with it known.
                    RecomputeChainRoleMap();
                    try { ConnectivityResolved?.Invoke(live); }
                    catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] ConnectivityResolved handler: {ex.Message}"); }
                }
            }

            // "<Pedal> pedal is [not ]connected[, type: active/passive pedal]" —
            // per-slot type. 1 = active (has a motor), 2 = passive (no motor).
            if (ascii.IndexOf("pedal is", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                int slot = RoleSlotIn(ascii);
                if (slot >= 0)
                {
                    byte type = ascii.IndexOf("not connected", StringComparison.OrdinalIgnoreCase) >= 0 ? (byte)0
                              : ascii.IndexOf("passive", StringComparison.OrdinalIgnoreCase) >= 0 ? (byte)2
                              : ascii.IndexOf("active", StringComparison.OrdinalIgnoreCase) >= 0 ? (byte)1 : (byte)0;
                    var cur = _slotTypes;
                    if (!_axisTypeSeen[slot] || cur == null || cur[slot] != type)
                    {
                        var arr = cur != null ? (byte[])cur.Clone() : new byte[3];
                        arr[slot] = type;
                        _slotTypes = arr;
                        _axisTypeSeen[slot] = true;
                        RederiveAxisViews();
                        // Active/passive is what actually decides chain-ness (see
                        // ActiveAxisCount / MotorDeviceForCurrentAxis), so re-derive
                        // the role→motor map. The routing verdict itself waits for
                        // the block end (CommitHeartbeatBlock): a role's link
                        // statistics follow its type line.
                        _blockOpen = true;
                        RecomputeChainRoleMap();
                    }
                }
            }
        }

        private static int RoleSlotIn(string s) =>
            s.IndexOf("Throttle", StringComparison.OrdinalIgnoreCase) >= 0 ? 0
            : s.IndexOf("Brake", StringComparison.OrdinalIgnoreCase) >= 0 ? 1
            : s.IndexOf("Clutch", StringComparison.OrdinalIgnoreCase) >= 0 ? 2 : -1;

        /// <summary>"T-PD:[min -0.02 max 24.3 angle 8.1]" / "Throttle calibrate
        /// theta:[min …]" → slot and the min value. Anchored on the bracket so
        /// "T-PD OP mode" and "Cut T-PD" don't match.</summary>
        private static bool TryParsePedalMin(string s, out int slot, out double min)
        {
            slot = -1;
            min = double.NaN;
            int br = s.IndexOf("-PD:[", StringComparison.OrdinalIgnoreCase);
            if (br > 0)
            {
                char c = char.ToUpperInvariant(s[br - 1]);
                slot = c == 'T' ? 0 : c == 'B' ? 1 : c == 'C' ? 2 : -1;
            }
            else
            {
                br = s.IndexOf("calibrate theta:[", StringComparison.OrdinalIgnoreCase);
                if (br < 0) return false;
                slot = RoleSlotIn(s.Substring(0, br));
            }
            if (slot < 0) return false;
            int m = s.IndexOf("min", br, StringComparison.OrdinalIgnoreCase);
            if (m < 0) return false;
            int i = m + 3;
            while (i < s.Length && s[i] == ' ') i++;
            int j = i;
            while (j < s.Length && (char.IsDigit(s[j]) || s[j] == '-' || s[j] == '.')) j++;
            return j > i && double.TryParse(s.Substring(i, j - i),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out min);
        }

        /// <summary>
        /// End of a host heartbeat block: fold the link-statistics and angle
        /// lines into <see cref="RoleLocality"/> (absent slots contribute
        /// nothing — their sentinel min means only "no pedal"), re-derive the
        /// role map, then announce the routing verdict. Types, link statistics
        /// and angles are all in by now, which the type lines alone can't
        /// guarantee.
        /// </summary>
        private void CommitHeartbeatBlock()
        {
            if (!_blockOpen) return;
            _blockOpen = false;
            var connected = _slotConnected;
            var slotTypes = _slotTypes;
            var loc = new byte[3];
            bool any = false;
            for (int r = 0; r < 3; r++)
            {
                if (connected != null && (r >= connected.Length || !connected[r])) continue;
                if (_blockRemote[r]) loc[r] = LocalityRemote;
                else if (slotTypes != null && r < slotTypes.Length && slotTypes[r] == 2) loc[r] = LocalityHost;
                else if (!double.IsNaN(_blockLocalMin[r]))
                    loc[r] = _blockLocalMin[r] >= LocalMinSentinel ? LocalityRemote : LocalityHost;
                if (loc[r] != LocalityUnknown) any = true;
            }
            if (any)
            {
                _slotLocality = loc;
                _roleLocalityIsSeed = false;
                RederiveAxisViews();
                string sig = LocalitySignature(loc);
                if (sig != _lastLocalityLogged)
                {
                    _lastLocalityLogged = sig;
                    MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} pedal locality from heartbeat: {sig}");
                    try { ChainRolesResolved?.Invoke((byte[])loc.Clone()); }
                    catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] ChainRolesResolved handler: {ex.Message}"); }
                }
                RecomputeChainRoleMap();
            }
            var types = _slotTypes;
            if (types != null && AxisTypesComplete)
            {
                string typeSig = string.Join(",", types);
                if (typeSig != _lastAxisTypesResolved)
                {
                    _lastAxisTypesResolved = typeSig;
                    try { AxisTypesResolved?.Invoke((byte[])types.Clone()); }
                    catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] AxisTypesResolved handler: {ex.Message}"); }
                }
            }
            LogRoutingDecision();
        }

        /// <summary>
        /// Report the settled motor/config routing — active/passive type, host/
        /// remote locality and device id per pedal — superseding the provisional
        /// per-axis line the ambiguous presence read logs, and re-apply hardware
        /// against it. Announced once per distinct outcome, from the end of a
        /// heartbeat block (<see cref="CommitHeartbeatBlock"/>: the last role's
        /// link statistics follow its type line, so a verdict on the type lines
        /// alone could still mis-place it) and whenever the role map changes
        /// (<see cref="PublishRoleMap"/>).
        /// </summary>
        /// <returns>True if RoutingResolved fired.</returns>
        private bool LogRoutingDecision(bool force = false)
        {
            int activeCount = ActiveAxisCount;
            if (activeCount < 0) return false;
            var sb = new StringBuilder();
            var loc = _roleLocality;
            for (int a = 0; a < MaxAxes; a++)
            {
                var types = _axisTypes;
                if (types == null || a >= types.Length || types[a] == 0) continue;
                if (sb.Length > 0) sb.Append(' ');
                // By ROLE — the way the effect workers and the config writes
                // actually address the pedal.
                int roleIdx = RoleIndexForAxis(a);
                string where = loc != null && roleIdx >= 0 && roleIdx < loc.Length ? LocalityLabel(loc[roleIdx]) : "?";
                sb.Append("ax").Append(a)
                  .Append(types[a] == 1 ? "(active," : "(passive,").Append(where).Append(')')
                  .Append("=0x").Append(MotorDeviceForRole(roleIdx, a).ToString("x2"));
            }
            string sig = $"{activeCount}|{sb}";
            if (sig == _lastRoutingLogged && !force) return false;
            bool firstResolution = _lastRoutingLogged.Length == 0;
            _lastRoutingLogged = sig;
            MozaLog.Info(
                $"[AZOM/mBooster] {ShortIdentity(Identity)} {activeCount} active pedal(s) → " +
                (activeCount > 1 ? "genuine chain, routing per axis: " : "single unit, everything at the host: ")
                + sb);
            // The connect-time apply already ran — the type diagnostic only
            // streams about once a minute, so it fires long AFTER detection
            // (bundle KY3HK4QP: ~37 s later) and every calibration write in
            // that window went to whatever device id the coarser fallback
            // guessed. Re-apply now that the routing is authoritative.
            try { RoutingResolved?.Invoke(firstResolution); }
            catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] RoutingResolved handler: {ex.Message}"); }
            return true;
        }

        private string _lastRoutingLogged = "";

        /// <summary>
        /// Rebuild the axis-indexed views (<see cref="ConnectedAxes"/>,
        /// <see cref="AxisTypes"/>, <see cref="TabAxisTypes"/>,
        /// <see cref="RoleLocality"/>) from the channel-indexed heartbeat state
        /// through the host's pedal-role map, and re-route when the map moved a
        /// pedal to another axis — a role write moves the pedal's HID axis with
        /// it.
        /// </summary>
        private void RederiveAxisViews()
        {
            var map = ResolveSlotAxis();
            _connectedAxes = ToAxes(_slotConnected, map);
            _axisTypes = ToAxes(_slotTypes, map);
            _seededAxisTypes = ToAxes(_seededSlotTypes, map);
            _roleLocality = ToAxes(_slotLocality, map);

            string sig = string.Join(",", map);
            if (DeviceRolesKnown && sig != _lastChannelAxes)
            {
                _lastChannelAxes = sig;
                try { ChannelAxesResolved?.Invoke((int[])map.Clone()); }
                catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] ChannelAxesResolved handler: {ex.Message}"); }
            }
            if (sig == _lastSlotAxisLogged) return;
            _lastSlotAxisLogged = sig;
            Interlocked.Increment(ref _roleMapVersion);
            MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} pedal-role map moves channels to HID axes: "
                + $"T→ax{map[0]} B→ax{map[1]} C→ax{map[2]}");
            RecomputeChainRoleMap();
            LogRoutingDecision();
        }

        /// <summary>
        /// Channel → HID axis: the role (1 T, 2 B, 3 C) the host's 0x21/0x22/0x23
        /// give each channel, once all three have answered. Kept when the read
        /// is incomplete (a port bounce clears the status block) or puts two
        /// connected channels on one axis — not captured, so the map can't say
        /// where they report; seen mid-swap, between a role write's two
        /// registers. USB lanes only: a routed lane has no HID of its own, its
        /// positions are mirrored in by role.
        /// </summary>
        private int[] ResolveSlotAxis()
        {
            if (!_ownsConnection) return _slotAxis;
            int t = StatusValue(HostDeviceId, "mbooster-status-21");
            int b = StatusValue(HostDeviceId, "mbooster-status-22");
            int c = StatusValue(HostDeviceId, "mbooster-status-23");
            if (t < 1 || t > 3 || b < 1 || b > 3 || c < 1 || c > 3) return _slotAxis;
            var map = new[] { t - 1, b - 1, c - 1 };

            var connected = _slotConnected;
            var used = new bool[3];
            for (int s = 0; s < 3; s++)
            {
                if (connected != null && (s >= connected.Length || !connected[s])) continue;
                if (used[map[s]])
                {
                    LogChainEvidenceOnce($"pedal-role map {t}/{b}/{c} puts two connected channels on one axis — keeping the previous map");
                    return _slotAxis;
                }
                used[map[s]] = true;
            }
            _slotAxis = map;
            _deviceRoleMap = true;
            return map;
        }

        /// <summary>Channel-indexed array → axis-indexed through
        /// <paramref name="map"/>. Only non-default entries move, so an
        /// unconnected channel sharing an axis can't blank a connected one.</summary>
        private static T[]? ToAxes<T>(T[]? slots, int[] map)
        {
            if (slots == null) return null;
            var axes = new T[slots.Length];
            var cmp = EqualityComparer<T>.Default;
            for (int s = 0; s < slots.Length; s++)
            {
                if (cmp.Equals(slots[s], default!)) continue;
                int a = s < map.Length ? map[s] : s;
                if (a < axes.Length) axes[a] = slots[s];
            }
            return axes;
        }

        /// <summary>Digit (0/1) immediately following the first <paramref name="slot"/>
        /// letter after a '[' in a "PD Linked:[T 0 B 1 C 1]" line; -1 if absent.</summary>
        private static int FlagAfter(string s, char slot)
        {
            int start = s.IndexOf('[');
            if (start < 0) start = 0;
            for (int i = start; i < s.Length; i++)
            {
                if (s[i] != slot) continue;
                for (int j = i + 1; j < s.Length && j <= i + 3; j++)
                    if (s[j] == '0' || s[j] == '1') return s[j] - '0';
                return -1;
            }
            return -1;
        }

        /// <summary>Digit (0/1) shortly after the first case-insensitive
        /// <paramref name="word"/> in a long-form "Pedals connected state:
        /// [throttle 0 brake 1 clutch 0]" line; -1 if absent.</summary>
        private static int WordFlagAfter(string s, string word)
        {
            int i = s.IndexOf(word, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return -1;
            int after = i + word.Length;
            for (int j = after; j < s.Length && j <= after + 3; j++)
                if (s[j] == '0' || s[j] == '1') return s[j] - '0';
            return -1;
        }

        /// <summary>
        /// Axis index of this lane's SOLE connected pedal, or -1 when
        /// connectivity is unknown or more than one pedal is wired. A
        /// standalone unit's sole pedal commonly reports on a non-zero HID
        /// axis, but its config historically lives in the lane's flat
        /// settings fields — the only row the UI shows before connectivity is
        /// known. The worker / UI / HID-shaping paths use this to fall back
        /// to the flat fields for that pedal when it has no per-pedal entry,
        /// so learning the real axis doesn't orphan the existing config.
        /// </summary>
        public int SoleConnectedAxis()
        {
            var connected = _connectedAxes;
            if (connected == null) return -1;
            int sole = -1, count = 0;
            for (int i = 0; i < connected.Length; i++)
                if (connected[i]) { sole = i; count++; }
            return count == 1 ? sole : -1;
        }

        /// <summary>
        /// HID axis indices of the pedals this lane ACTUALLY hosts. The HID
        /// interface commonly reports 3 axes (Rx/Ry/Rz) regardless of how many
        /// pedals are physically connected — <see cref="ConnectedAxes"/> (from
        /// the "PD Linked" firmware diagnostic) is the only way to tell which
        /// are real. Until that diagnostic arrives (null), only axis 0 counts:
        /// the common case is a standalone single pedal, and a genuine chain's
        /// extra axes appear as soon as the diagnostic confirms them instead of
        /// showing phantom pedals. Shared by the mBooster tab's row list and the
        /// PitHouse import wizard's target list so both show the same pedals.
        /// </summary>
        public List<int> ConnectedAxisIndices()
        {
            int axisCount = AxisSlotCount;
            var connected = _connectedAxes;
            var axes = new List<int>();
            for (int axis = 0; axis < axisCount && axis < MaxAxes; axis++)
            {
                bool known = connected != null && axis < connected.Length ? connected[axis] : axis == 0;
                if (known) axes.Add(axis);
            }
            return axes;
        }

        /// <summary>Short identity slug for capture labels / log lines — last 8 chars of instance id.</summary>
        public static string ShortIdentity(string identity)
        {
            if (string.IsNullOrEmpty(identity)) return "unknown";
            if (identity.Length <= 8) return identity;
            return identity.Substring(identity.Length - 8);
        }

        /// <summary>
        /// Attempt to open the COM port for this mBooster. Idempotent — returns
        /// true if already connected. Worker is started on the first successful
        /// connect. Subsequent calls just re-open if the connection died.
        /// </summary>
        public bool TryConnect()
        {
            if (_disposed) return false;
            // Routed lane: the shared pipe's lifecycle belongs to its owning
            // base/hub manager — never open or pin it from here. Workers are
            // started at lane registration (StartWorkers).
            if (!_ownsConnection) return _connection.IsConnected;
            if (_connection.IsConnected) return true;
            // Pin the cached port name so the connection targets THIS specific
            // mBooster's COM port, not whichever PID 0x0008 device the registry
            // happens to list first.
            _connection.LastPortName = PortName;
            bool ok = _connection.Connect();
            if (ok)
            {
                MozaLog.Info($"[AZOM/mBooster] Connected ({ShortIdentity(Identity)} on {_connection.LastPortName})");
                foreach (var w in _workers) w.Start();
                // Nothing else proactively elicits a response from this device:
                // motor frames and the keepalive are write-only, and with all
                // effects disabled (the default for a fresh device) the worker
                // sends nothing else at all. Without this, MarkDetected() never
                // fires and the UI sits at "Probing…" — fire the read burst
                // here so detection latches on its own.
                RequestCalibrationReads();
            }
            return ok;
        }

        /// <summary>
        /// Mark detected (first recognisable <c>mbooster-*</c> response).
        /// Latched true; rising-edge event fires once per detection cycle.
        /// </summary>
        public void MarkDetected()
        {
            if (_detected) return;
            DetectedAtUtc = DateTime.UtcNow;
            _detected = true;
            MozaLog.Debug($"[AZOM/mBooster] Detected {ShortIdentity(Identity)}");
            try { DetectedRisingEdge?.Invoke(); }
            catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] DetectedRisingEdge handler: {ex.Message}"); }
        }

        // ===== Frame submission =====================================

        /// <summary>
        /// Send a motor-write frame via the latest-wins stream lane (worker
        /// path). Stream lane coalesces stale frames if writer lag piles up,
        /// which is the correct behaviour at 50 Hz cadence. Each pedal axis
        /// gets its OWN lane so a chained lane's axes can't coalesce each
        /// other away — and so every axis gets identical delivery. Routing an
        /// axis to the one-shot FIFO instead is what made a chained brake's
        /// Road Texture far stronger than the throttle's (see the
        /// MBoosterEffectAxis1/2 comment in StreamKind).
        /// </summary>
        /// <param name="gforce">G-Force frame: its own per-axis lane, so a
        /// vibration frame of the same tick can't overwrite it.</param>
        public void SendMotorStream(byte[] frame, int axisIndex, bool gforce = false)
        {
            if (frame == null || !_connection.IsConnected) return;
            _connection.SendStream(StreamSlotForAxis(axisIndex, gforce), frame);
        }

        /// <summary>Per-axis motor stream lane. Axes beyond the mapped ones
        /// share axis 0's lane — the device only ever drives three motor ids
        /// (MozaMBoosterProtocol.MotorDeviceIds), so that branch is unreachable
        /// today and only guards a future axis-count bump from an out-of-range
        /// slot (which SendStream would drop with a loud warning).</summary>
        private static StreamKind StreamSlotForAxis(int axisIndex, bool gforce) => (axisIndex, gforce) switch
        {
            (1, false) => StreamKind.MBoosterEffectAxis1,
            (2, false) => StreamKind.MBoosterEffectAxis2,
            (_, false) => StreamKind.MBoosterEffect,
            (1, true) => StreamKind.MBoosterGForceAxis1,
            (2, true) => StreamKind.MBoosterGForceAxis2,
            _ => StreamKind.MBoosterGForce,
        };

        /// <summary>
        /// Send a one-shot (typically a disable or test-fire frame) via the
        /// FIFO so it is never coalesced away.
        /// </summary>
        public void SendOneShot(byte[] frame)
        {
            if (frame == null || !_connection.IsConnected) return;
            _connection.Send(frame);
        }

        /// <summary>
        /// Settings reads/writes go on the device-command lane: a routed lane
        /// shares the base/hub pipe, and a telemetry Stop's FlushPendingWrites
        /// keeps those frames. Motor, keepalive and disable frames stay on
        /// <see cref="SendOneShot"/>/<see cref="SendMotorStream"/> so a Stop can
        /// still silence them.
        /// </summary>
        private void SendSettingsFrame(byte[] frame)
        {
            if (frame == null || !_connection.IsConnected) return;
            _connection.SendDeviceCommand(frame);
        }

        /// <summary>Publish latest telemetry to the worker.</summary>
        public void PostTelemetry(in MBoosterTelemetrySnapshot snap)
        {
            foreach (var w in _workers) w.PostFrame(snap);
        }

        // ===== Settings reads / calibration writes (experimental per § 6) ====

        /// <summary>
        /// Build + send a write for a registered <c>mbooster-*</c> int command
        /// against this lane's host sub-device (0x12 USB / 0x19 routed) when
        /// <paramref name="device"/> is omitted. Returns true if the frame was
        /// enqueued. The protocol note marks this surface as "likely but
        /// unverified" on mBooster firmware — the UI surfaces a warning so
        /// the user knows the request may not be acknowledged.
        /// </summary>
        public bool SendIntWrite(string commandName, int value, byte? device = null, bool force = false)
        {
            if (!_connection.IsConnected) return false;
            byte dev = device ?? HostDeviceId;
            if (!force && UnitHolds(dev, commandName, value)) return true;
            var cmd = MozaCommandDatabase.Get(commandName);
            if (cmd == null) return false;
            var msg = cmd.BuildWriteInt(dev, value);
            if (msg == null) return false;
            SendSettingsFrame(msg);
            return true;
        }

        /// <summary>Build + send a write for a registered <c>mbooster-*</c> float command.
        /// <paramref name="device"/> selects WHICH mBooster unit on a chain (0x12
        /// host / 0x1d / 0x1e) — used to target a chained unit's own load cell.
        /// Omitted = this lane's host sub-device.</summary>
        public bool SendFloatWrite(string commandName, float value, byte? device = null) =>
            SendFloatWrite(commandName, value, device, force: false);

        internal bool SendFloatWrite(string commandName, float value, byte? device, bool force)
        {
            if (!_connection.IsConnected) return false;
            byte dev = device ?? HostDeviceId;
            if (!force && UnitHoldsFloat(dev, commandName, value)) return true;
            var cmd = MozaCommandDatabase.Get(commandName);
            if (cmd == null) return false;
            var msg = cmd.BuildWriteFloat(dev, value);
            if (msg == null) return false;
            SendSettingsFrame(msg);
            return true;
        }

        /// <summary>
        /// Write Deadzone, Max Force, and the Pedal Feel curve's 6 nodes on
        /// BOTH axes between them (cmdId 0xAB selectors 0x01-0x0E) as one
        /// atomic burst — CONFIRMED real hardware calibration. The Y half
        /// (selectors 0x07-0x0E: Deadzone, 6 nodes, Max Force) is reverse-
        /// engineered from max-force-24-75-128-166-200.pcapng and
        /// deadzone-0-5-11-14.pcapng (bug bundle 5VR5AQ8Y): every Deadzone or
        /// Max Force change in both captures resent the whole 8-value family
        /// together, not just the field that moved — same "no partial
        /// update" shape as Segmented Damping. The X half (selectors
        /// 0x01-0x06, one per node) is reverse-engineered from
        /// pedal-feel-node{2,5}-{x,y}-adjust.pcapng: every isolated single-
        /// node drag (on EITHER axis) wrote that node's X selector and its Y
        /// selector together, X first — sent here in the same order for
        /// consistency, though a full resync's exact intra-burst ordering is
        /// unconfirmed to matter. All fields use the identical kg encoding
        /// as Max Threshold (<see cref="MozaMBoosterProtocol.EncodeThresholdKg"/>).
        /// <paramref name="inputCurveY"/>/<paramref name="inputCurveX"/> are
        /// the Pedal Feel curve's own 6 user-adjustable nodes per axis
        /// (0-100%, null/wrong-length = use the default Linear shape) — Y is
        /// a percentage of the Deadzone-Max Force span, X of the fixed
        /// 0-200kg full scale (the two axes are NOT interchangeable — see
        /// <see cref="MBoosterCurveMath.ComputeFeelCurveY"/> and
        /// <see cref="MBoosterCurveMath.ComputeFeelCurveX"/>).
        /// <paramref name="inputCurveEndY"/> is the last point's Y, same span
        /// (-1 = 100%); it, not Max Force itself, is what 0x0E carries.
        /// </summary>
        /// <param name="allX">Send every X regardless — Pit House's Travel
        /// start/end bursts carry all six.</param>
        public void PushFeelCurveResync(double deadzoneKg, double maxForceKg, float[]? inputCurveY, float[]? inputCurveX,
            float inputCurveEndY, byte device, bool allX = false)
        {
            var raw = new FeelCurveRaw(deadzoneKg, maxForceKg, inputCurveY, inputCurveX, inputCurveEndY);
            // Pit House's bursts (moza-simulator bridge, 2026-09-29): a
            // Deadzone change is 0x07 + 0x08-0x0D + 0x0E, a Max Force change
            // 0x08-0x0D + 0x0E, a node drag adds that node's X. So Deadzone
            // and X go only where they changed since the last push to this
            // unit (everything after a reconnect); the Y nodes and Max Force
            // always.
            FeelCurveRaw? last;
            lock (_lastFeel)
            {
                _lastFeel.TryGetValue(device, out last);
                _lastFeel[device] = raw;
            }
            if (last == null || last.Deadzone != raw.Deadzone)
                SendIntWrite("mbooster-brake-deadzone", raw.Deadzone, device);
            for (int i = 0; i < raw.Y.Length; i++)
            {
                if (allX || last == null || last.X[i] != raw.X[i])
                    SendIntWrite($"mbooster-brake-feelcurve-x-{i + 1}", raw.X[i], device);
                SendIntWrite($"mbooster-brake-feelcurve-{i + 1}", raw.Y[i], device);
            }
            SendIntWrite("mbooster-brake-maxforce", raw.End, device);
        }

        /// <summary>Whether the last feel curve pushed to <paramref name="device"/>
        /// since connect encodes the same as this one; false when none was.</summary>
        public bool IsFeelCurvePushed(byte device, double deadzoneKg, double maxForceKg,
            float[]? inputCurveY, float[]? inputCurveX, float inputCurveEndY)
        {
            FeelCurveRaw? last;
            lock (_lastFeel) _lastFeel.TryGetValue(device, out last);
            return last != null && last.SameAs(new FeelCurveRaw(deadzoneKg, maxForceKg, inputCurveY, inputCurveX, inputCurveEndY));
        }

        /// <summary>A feel curve has been pushed to <paramref name="device"/>
        /// since connect, so it no longer holds its own.</summary>
        public bool AnyFeelCurvePushed(byte device)
        {
            lock (_lastFeel) return _lastFeel.ContainsKey(device);
        }

        // The 0xAB family as written: X/Y nodes, last point (0x0E), Deadzone.
        private sealed class FeelCurveRaw
        {
            public readonly int[] X;
            public readonly int[] Y;
            public readonly int End;
            public readonly int Deadzone;

            public FeelCurveRaw(double deadzoneKg, double maxForceKg, float[]? inputCurveY, float[]? inputCurveX, float inputCurveEndY)
            {
                var midX = MBoosterCurveMath.ComputeFeelCurveX(inputCurveX);
                var midY = MBoosterCurveMath.ComputeFeelCurveY(deadzoneKg, maxForceKg, inputCurveY);
                X = new int[midX.Length];
                Y = new int[midY.Length];
                for (int i = 0; i < midX.Length; i++) X[i] = MozaMBoosterProtocol.EncodeThresholdKg(midX[i]);
                for (int i = 0; i < midY.Length; i++) Y[i] = MozaMBoosterProtocol.EncodeThresholdKg(midY[i]);
                End = MozaMBoosterProtocol.EncodeThresholdKg(
                    MBoosterCurveMath.ComputeFeelCurveEndY(deadzoneKg, maxForceKg, inputCurveEndY));
                Deadzone = MozaMBoosterProtocol.EncodeThresholdKg(deadzoneKg);
            }

            public bool SameAs(FeelCurveRaw o) =>
                End == o.End && Deadzone == o.Deadzone && Same(X, o.X) && Same(Y, o.Y);

            private static bool Same(int[] a, int[] b)
            {
                if (a.Length != b.Length) return false;
                for (int i = 0; i < a.Length; i++)
                    if (a[i] != b[i]) return false;
                return true;
            }
        }

        // Feel curve last written, per device id (see PushFeelCurveResync).
        // Cleared on disconnect.
        private readonly Dictionary<byte, FeelCurveRaw> _lastFeel = new Dictionary<byte, FeelCurveRaw>();

        // ── Coalescing gate for UI-driven calibration writes ──
        // A slider raises ValueChanged per tick, and every one of these
        // commands is a flash-backed calibration register — writing it on
        // every tick of a drag would hammer flash unnecessarily. (An
        // earlier design also dragged a 6-frame curve7 resync behind every
        // write here, motivated by bundle KY3HK4QP's "~2s Max Threshold
        // drag emitted 77 threshold + 462 curve7 frames" cost — that resync
        // was later removed as unconfirmed/unneeded, but the coalescing
        // below is still worth it purely for the primary writes.) UI writes
        // are parked in a latest-wins slot per (device, command) and
        // flushed once the user stops moving, collapsing a whole drag into
        // one write set. Same pending+coalesce+throttle shape
        // HardwareApplier.QueueWheelCfgWrite uses for the wheel's own
        // flash-backed writes, minus its change cache.
        //
        // The connect-time apply (AzomPlugin.ApplyMBoosterToHardware) deliberately
        // does NOT go through this — it fires once and must not be deferred.
        private const double CalibFlushDelayMs = 400.0;
        private readonly Dictionary<string, Action> _pendingCalibWrites =
            new Dictionary<string, Action>(StringComparer.Ordinal);
        // Leaf lock: guards only the dictionary + the lazy timer. Never held
        // across a device write — the flush copies out, releases, then writes.
        private readonly object _pendingCalibLock = new object();
        private System.Timers.Timer? _calibFlushTimer;

        /// <summary>
        /// Park a UI-driven calibration write until the user stops changing it.
        /// Latest write per <paramref name="key"/> wins and the quiet window
        /// restarts on every call, so one slider drag results in one write.
        /// <paramref name="key"/> must identify the (device, command) pair so
        /// edits to different fields — or to the same field on different pedals —
        /// never displace each other.
        /// </summary>
        public void QueueCalibWrite(string key, Action write)
        {
            if (write == null || _disposed) return;
            lock (_pendingCalibLock)
            {
                _pendingCalibWrites[key] = write;
                if (_calibFlushTimer == null)
                {
                    _calibFlushTimer = new System.Timers.Timer(CalibFlushDelayMs) { AutoReset = false };
                    _calibFlushTimer.Elapsed += (_, __) => FlushPendingCalibWrites();
                }
                _calibFlushTimer.Stop();
                _calibFlushTimer.Start();
            }
        }

        /// <summary>The <see cref="QueueCalibWrite"/> key of a unit's feel curve.</summary>
        internal static string FeelCurveWriteKey(byte device) => $"{device:x2}:feel-curve";

        /// <summary>A write under <paramref name="key"/> is still parked.</summary>
        internal bool IsCalibWritePending(string key)
        {
            lock (_pendingCalibLock) return _pendingCalibWrites.ContainsKey(key);
        }

        private void FlushPendingCalibWrites()
        {
            Action[] due;
            lock (_pendingCalibLock)
            {
                if (_pendingCalibWrites.Count == 0) return;
                due = new Action[_pendingCalibWrites.Count];
                _pendingCalibWrites.Values.CopyTo(due, 0);
                _pendingCalibWrites.Clear();
            }
            if (_disposed || _isShuttingDown()) return;
            foreach (var w in due)
            {
                try { w(); }
                catch (Exception ex) { MozaLog.Warn($"[AZOM/mBooster] calib flush: {ex.Message}"); }
            }
        }

        /// <summary>Flush anything still parked immediately — used on teardown so a
        /// drag that ended within the quiet window isn't silently dropped.</summary>
        private void StopCalibFlushTimer(bool flush)
        {
            System.Timers.Timer? t;
            lock (_pendingCalibLock)
            {
                t = _calibFlushTimer;
                _calibFlushTimer = null;
            }
            try { t?.Stop(); t?.Dispose(); } catch { }
            if (flush) FlushPendingCalibWrites();
            else lock (_pendingCalibLock) _pendingCalibWrites.Clear();
        }

        /// <summary>
        /// Build + send a read for a registered <c>mbooster-*</c> command,
        /// addressed to this lane's host sub-device (0x12 USB / 0x19 routed).
        /// Read responses (group 35 + 0x80 = 0xA3) are handled by
        /// <see cref="OnConnectionMessage"/>, which parses them with
        /// <c>busHint: "mbooster"</c> to disambiguate from wheelbase main and AB9.
        /// </summary>
        public bool SendRead(string commandName) => SendRead(commandName, HostDeviceId);

        /// <summary>Build + send an <c>mbooster-*</c> read addressed to a specific
        /// device id (host 0x12 or a chained motor 0x1d/0x1e).</summary>
        public bool SendRead(string commandName, byte device)
        {
            if (!_connection.IsConnected) return false;
            var cmd = MozaCommandDatabase.Get(commandName);
            if (cmd == null) return false;
            var msg = cmd.BuildReadMessage(device);
            if (msg == null) return false;
            SendSettingsFrame(msg);
            return true;
        }

        /// <summary>
        /// EXPERIMENTAL chain-mapping diagnostic — read identity + per-pedal
        /// calibration from the chained motor device ids (0x1d/0x1e), once per
        /// connection, so a support bundle reveals whether a chained pedal
        /// self-reports its role/calibration. That is the missing link for
        /// mapping HID axis (role) to motor device id (chain plug position):
        /// "PD Linked" reports which roles exist but not which device id each
        /// is at, and the host 0x12 aggregates all three roles' calibration so
        /// it can't disambiguate on its own. Responses land in
        /// <see cref="OnConnectionMessage"/> and are logged as "chain-probe …".
        /// Benign — reads only, no writes.
        /// </summary>
        public void ProbeChainDevices()
        {
            // Routed lane: 0x1d/0x1e are OTHER peripherals' bus ids on a shared
            // base/hub pipe, so they are only probed once one has identified
            // itself as an mBooster on its own (DiscoverRoutedChainDevice).
            if (!_ownsConnection)
            {
                ProbeDiscoveredRoutedChain();
                return;
            }
            if (!_connection.IsConnected || _chainProbed) return;
            _chainProbed = true;
            foreach (var dev in new byte[] { 0x1d, 0x1e })
                ProbeChainDevice(dev);
        }

        private void ProbeChainDevice(byte dev)
        {
            foreach (var name in new[]
            {
                "mbooster-model-name", "mbooster-serial-a", "mbooster-serial-b",
                "mbooster-presence", "mbooster-device-type",
                "mbooster-throttle-min", "mbooster-throttle-max",
                "mbooster-brake-min", "mbooster-brake-max",
                "mbooster-clutch-min", "mbooster-clutch-max",
                "mbooster-brake-threshold", "mbooster-brake-angle-ratio",
            })
                SendRead(name, dev);
            // Status block too, so a bundle shows the chained unit's 0x21-0x24
            // next to the host's (the doc's open pedal↔slot-map question).
            foreach (var name in StatusReadNames)
                SendRead(name, dev);
        }

        // ===== Routed multi-unit chains =====
        //
        // A routed lane was assumed to be a single unit at the tunneled pedal
        // sub-device id (0x19), because on a shared base/hub pipe 0x1d/0x1e
        // belong to other peripherals. Bug reports GVT5H8B8 / 34JAASN5 disprove
        // the single-unit half: that W17 carries an mBooster at 0x19 hosting one
        // active pedal AND a second active unit chained behind it at 0x1d, which
        // streams its own group-0x0E diagnostics (own MCU/MOS/MOT temps,
        // "PD Linked: 1", own Theta and load cell) in the scalar chained-unit
        // dialect. With everything forced onto 0x19, both pedals shared one set
        // of the brake-named SINGLETON registers, so their Travel values
        // overwrote each other ~74 ms apart on every apply (34JAASN5) and the
        // motor routine always drove whichever motor 0x19 fronts (GVT5H8B8).
        //
        // Discovery is passive and evidence-gated: nothing is ever emitted to a
        // chained id until that id has, unprompted, logged the active-pedal
        // diagnostic wording. A non-mBooster peripheral sitting at 0x1d never
        // does, so it is never written to.
        private readonly HashSet<byte> _routedChainIds = new HashSet<byte>();
        private readonly HashSet<byte> _routedChainProbed = new HashSet<byte>();

        /// <summary>
        /// Whether a device id has ever answered a parsed <c>mbooster-*</c>
        /// read on this lane. A discovered-but-silent chained id must never be
        /// routed to — writing into the void is the KY3HK4QP/A6N521CS failure
        /// mode, where the real pedal keeps its old values while every write
        /// disappears. The role map enforces this implicitly (it only contains
        /// devices that answered all six min/max reads); this exposes it for
        /// the diagnostics dump.
        /// </summary>
        public bool DeviceHasAnswered(byte device)
        {
            lock (_calibLock) return _deviceCalib.ContainsKey(device);
        }

        // Identity each chained unit reported to the chain probe — serial halves
        // and model, by device id. Diagnostics only: the lane's Serial/ModelName
        // stay the host's.
        private readonly Dictionary<byte, string[]> _unitIdentity = new Dictionary<byte, string[]>();

        // Each unit's group-0x04 reply, the host's included; under _unitIdentity's lock.
        private readonly Dictionary<byte, byte[]> _unitFirmware = new Dictionary<byte, byte[]>();

        private void StoreUnitFirmware(byte dev, byte[]? bytes)
        {
            if (bytes == null || bytes.Length < 4) return;
            lock (_unitIdentity) _unitFirmware[dev] = (byte[])bytes.Clone();
        }

        /// <summary>A unit's firmware version; "unknown" until it reports one.</summary>
        public string FirmwareVersionText(byte dev)
        {
            lock (_unitIdentity)
                return MozaData.FormatFwVersion(_unitFirmware.TryGetValue(dev, out var v) ? v : null);
        }

        private void StoreUnitIdentity(byte dev, string name, byte[]? bytes)
        {
            if (name == "mbooster-device-type") StoreUnitFirmware(dev, bytes);
            int idx = name == "mbooster-serial-a" ? 0 : name == "mbooster-serial-b" ? 1 : name == "mbooster-model-name" ? 2 : -1;
            if (idx < 0) return;
            string text = MozaData.ParseNullTerminatedString(bytes ?? Array.Empty<byte>());
            string? completed = null;
            lock (_unitIdentity)
            {
                if (!_unitIdentity.TryGetValue(dev, out var parts)) _unitIdentity[dev] = parts = new string[3];
                string? before = !string.IsNullOrEmpty(parts[0]) && !string.IsNullOrEmpty(parts[1]) ? parts[0] + parts[1] : null;
                parts[idx] = text;
                if (idx < 2 && !string.IsNullOrEmpty(parts[0]) && !string.IsNullOrEmpty(parts[1]) && parts[0] + parts[1] != before)
                    completed = parts[0] + parts[1];
            }
            if (completed == null) return;
            try { ChainUnitSerialResolved?.Invoke(completed); }
            catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] ChainUnitSerialResolved handler: {ex.Message}"); }
        }

        /// <summary>A chained unit's full serial is in (arg: serial).</summary>
        public event Action<string>? ChainUnitSerialResolved;

        /// <summary>Full serials of the chained units identified so far.</summary>
        public List<string> ChainUnitSerials()
        {
            var list = new List<string>();
            lock (_unitIdentity)
                foreach (var kv in _unitIdentity)
                    if (kv.Key != HostDeviceId && !string.IsNullOrEmpty(kv.Value[0]) && !string.IsNullOrEmpty(kv.Value[1]))
                        list.Add(kv.Value[0] + kv.Value[1]);
            return list;
        }

        /// <summary>Every unit on this lane: the host first, then each chained id
        /// that answered or identified itself, then each pedal the host
        /// heartbeat reaches over the chain link that no such unit holds yet
        /// (dev 0). Axis is the pedal the unit holds, -1 until placed. Serial is
        /// null until both halves are in.</summary>
        public List<(byte dev, int axis, string? serial, string? model, bool answered)> ChainUnits()
        {
            var map = _roleToDevice;
            int hostAxis = AxisOnUnit(map, HostDeviceId);
            // A lone motor pedal is the host's own before any map exists.
            var types = _axisTypes;
            if (hostAxis < 0 && types != null && ActiveAxisCount == 1)
                hostAxis = Array.IndexOf(types, (byte)1);
            var list = new List<(byte, int, string?, string?, bool)> { (HostDeviceId, hostAxis, Serial, ModelName, Detected) };
            var placed = new HashSet<int> { hostAxis };
            var ids = new SortedSet<byte>(AnsweredChainIds());
            lock (_unitIdentity) foreach (var d in _unitIdentity.Keys) ids.Add(d);
            foreach (var dev in ids)
            {
                if (dev == HostDeviceId) continue;
                string? a = null, b = null, model = null;
                lock (_unitIdentity)
                    if (_unitIdentity.TryGetValue(dev, out var p)) { a = p[0]; b = p[1]; model = p[2]; }
                string? serial = !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) ? a + b : null;
                int axis = AxisOnUnit(map, dev);
                placed.Add(axis);
                list.Add((dev, axis, serial, model, DeviceHasAnswered(dev)));
            }
            var loc = _roleLocality;
            var connected = _connectedAxes;
            if (loc != null)
                for (int axis = 0; axis < loc.Length; axis++)
                    if (loc[axis] == LocalityRemote && !placed.Contains(axis)
                        && (connected == null || (axis < connected.Length && connected[axis])))
                        list.Add((0, axis, null, null, false));
            return list;
        }

        private static int AxisOnUnit(Dictionary<int, byte>? map, byte dev)
        {
            if (map != null)
                foreach (var kv in map)
                    if (kv.Value == dev) return kv.Key;
            return -1;
        }

        /// <summary>Chained mBooster ids this ROUTED lane has proven and may
        /// address. Empty on a USB lane (which uses the full id set).</summary>
        public byte[] RoutedChainIds
        {
            get { lock (_routedChainIds) return new List<byte>(_routedChainIds).ToArray(); }
        }

        /// <summary>
        /// Should an inbound frame from a non-host source be handled by this
        /// ROUTED lane? True for a chained id already proven to be an mBooster,
        /// and for the group-0x0E diagnostic frames that do the proving — those
        /// are read-only observations, so letting them through emits nothing.
        /// </summary>
        private bool IsDiscoveredRoutedChainSource(byte[] data)
        {
            byte src = data[1];
            if (src != 0xd1 && src != 0xe1) return false;
            byte dev = (byte)(((src & 0x0f) << 4) | (src >> 4));
            lock (_routedChainIds)
                if (_routedChainIds.Contains(dev)) return true;
            return data[0] == MozaProtocol.FirmwareDebugGroup;
        }

        /// <summary>
        /// Latch a chained id as a real mBooster once its own diagnostics say
        /// so. Called from the 0x0E handler with the decoded ASCII.
        /// </summary>
        private void DiscoverRoutedChainDevice(byte[] data, string ascii)
        {
            if (_ownsConnection) return;
            byte src = data[1];
            if (src != 0xd1 && src != 0xe1) return;
            // The scalar chained-unit dialect. "Active pedal heartbeat log" is
            // the unambiguous one; the others corroborate it on a unit whose
            // heartbeat header was dropped mid-stream.
            if (ascii.IndexOf("Active pedal heartbeat", StringComparison.OrdinalIgnoreCase) < 0
                && ascii.IndexOf("P-Sens raw", StringComparison.OrdinalIgnoreCase) < 0
                && ascii.IndexOf("PD Linked", StringComparison.OrdinalIgnoreCase) < 0)
                return;

            byte dev = (byte)(((src & 0x0f) << 4) | (src >> 4));
            lock (_routedChainIds)
                if (!_routedChainIds.Add(dev)) return;

            _motorIds = BuildRoutedMotorIds();
            MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} routed chain: dev 0x{dev:x2} identified itself as an active mBooster pedal — addressing it directly ({ascii})");
            ProbeDiscoveredRoutedChain();
        }

        private byte[] BuildRoutedMotorIds()
        {
            var ids = new List<byte> { HostDeviceId };
            lock (_routedChainIds)
                foreach (var d in _routedChainIds)
                    if (d != HostDeviceId) ids.Add(d);
            ids.Sort();
            return ids.ToArray();
        }

        /// <summary>Identity + calibration reads at each proven chained id, once
        /// each. Reads only — the role map needs their answers to tell the two
        /// pedals apart, and a chained id that answers nothing is never routed
        /// to (see <see cref="DeviceHasAnswered"/>).</summary>
        private void ProbeDiscoveredRoutedChain()
        {
            if (!_connection.IsConnected) return;
            foreach (var dev in RoutedChainIds)
            {
                lock (_routedChainProbed)
                    if (!_routedChainProbed.Add(dev)) continue;
                ProbeChainDevice(dev);
            }
        }

        /// <summary>Identity/presence reads alone — the routed-lane probe uses
        /// this to identify what's on a base/hub pedal port (model-name is the
        /// mBooster-vs-SGP discriminator) without the calibration burst.</summary>
        public void SendIdentityReads()
        {
            if (!_connection.IsConnected) return;
            // Order matches real Pit House's own connect handshake frame for
            // frame (see tools/cmd-frame-mbooster-cal.txt, checked against the
            // 2026-09-08 captures). It runs again on every reconnect, which is
            // what a calibration's soft reboot produces.
            foreach (var name in IdentityReadOrder)
                SendRead(name);
        }

        /// <summary>Pit House's connect-handshake read order, verbatim.</summary>
        private static readonly string[] IdentityReadOrder =
        {
            "mbooster-presence",
            "mbooster-device-type",
            "mbooster-mcu-uid",
            "mbooster-device-presence",
            "mbooster-capabilities",
            "mbooster-model-name",
            "mbooster-sw-version",
            "mbooster-identity-11",
            "mbooster-hw-version",
            "mbooster-serial-a",
            "mbooster-hw-sub",
            "mbooster-serial-b",
        };

        /// <summary>
        /// Issue a one-time burst of calibration reads (direction / min / max
        /// per pedal + 5-point curves). Mirrors the wheelbase pedal seed.
        /// Called from <see cref="TryConnect"/> (it's also the only thing
        /// that elicits a response a fresh connection can latch detection
        /// on), from the rising-edge handler, and from the registry's routed
        /// re-detect nudge. Experimental: may produce no responses on
        /// mBooster firmware.
        /// </summary>
        public void RequestCalibrationReads()
        {
            if (!_connection.IsConnected) return;
            // Identity/presence come from the host sub-device — they identify
            // the unit, double as the detection-eliciting response, and presence
            // triggers the chain probe that builds the role→motor map.
            SendIdentityReads();
            // Per-role calibration read-backs go to each role's own mapped
            // motor device (host 0x12 until the map resolves — the first burst
            // is what discovers it), so a chained pedal's read reflects THAT
            // pedal's real values rather than the host's defaults. Mirrors the
            // writes (see AzomPlugin.ApplyMBoosterToHardware).
            ReadRoleCalibration("throttle", 0);
            ReadRoleCalibration("brake", 1);
            ReadRoleCalibration("clutch", 2);
            // Singleton registers once per unit, brake's first.
            var units = new List<byte>(3);
            foreach (int role in new[] { 1, 0, 2 })
            {
                byte dev = MotorDeviceForRole(role);
                if (!units.Contains(dev)) { units.Add(dev); ReadUnitRegisters(dev); }
            }
        }

        private void ReadRoleCalibration(string prefix, int roleIndex)
        {
            byte dev = MotorDeviceForRole(roleIndex);
            SendRead($"mbooster-{prefix}-dir", dev);
            SendRead($"mbooster-{prefix}-min", dev);
            SendRead($"mbooster-{prefix}-max", dev);
            for (int i = 1; i <= 5; i++) SendRead($"mbooster-{prefix}-y{i}", dev);
        }

        /// <summary>
        /// The brake-named SINGLETON registers (no per-pedal selector — they
        /// belong to the unit's motor pedal) plus the status block, read from
        /// one unit. Pit House's own per-cycle read set; every unit in a chain
        /// carries its own copy, addressed like any other chained read. See
        /// docs/protocol/devices/mbooster.md.
        /// </summary>
        private void ReadUnitRegisters(byte dev)
        {
            SendRead("mbooster-brake-angle-ratio", dev);
            SendRead("mbooster-brake-threshold", dev);
            SendRead("mbooster-brake-travel-start", dev);
            SendRead("mbooster-brake-travel-end", dev);
            SendRead("mbooster-brake-deadzone", dev);
            SendRead("mbooster-brake-damping-press", dev);
            SendRead("mbooster-brake-damping-release", dev);
            SendRead("mbooster-brake-friction-0", dev);
            SendRead("mbooster-brake-friction-1", dev);
            SendRead("mbooster-brake-endstop-front", dev);
            SendRead("mbooster-brake-endstop-end", dev);
            // Sleep timeout, role map + the constants Pit House also polls;
            // the undecoded ones ride along so a support bundle carries
            // them.
            foreach (var name in StatusReadNames)
                SendRead(name, dev);
        }

        /// <summary>Status registers Pit House polls, decoded or not. Surfaced
        /// in the diagnostics dump — see <see cref="StatusRegisters"/>.</summary>
        internal static readonly string[] StatusReadNames =
        {
            "mbooster-sleep-minutes",
            "mbooster-status-0d",
            "mbooster-status-21",
            "mbooster-status-22",
            "mbooster-status-23",
            PressureWeightName,
        };

        /// <summary>Fire a disable frame for every effect wire id; called on
        /// shutdown. Traction Control, Wheel Spin, Gear Shift, Bite Point and
        /// Custom Effects share Engine's wire ID, so its disable covers them.</summary>
        public void SendAllDisableFrames()
        {
            if (!_connection.IsConnected) return;
            // One-shot FIFO so they all land in order (no coalescing). Disable
            // every effect on EVERY motor device id this lane addresses (USB:
            // host 0x12 + chain ports 0x1d/0x1e so a chained active pedal's
            // motor can't latch its last waveform after the port closes;
            // routed: the tunneled pedal sub-device only).
            foreach (var dev in MotorIds)
                foreach (var id in MozaMBoosterProtocol.AllEffectIds)
                    SendOneShot(MozaMBoosterProtocol.BuildDisableFrame(id, dev));
        }

        /// <summary>
        /// Continuously runs the Engine effect at its currently configured
        /// Frequency/Intensity while <paramref name="on"/> is true — the
        /// Engine card's Test toggle. Both sliders are tracked live by
        /// the worker, not snapshotted at toggle-on time. Turning off is
        /// always allowed (even if disconnected) so a stuck toggle can
        /// always be cleared; turning on requires a live connection.
        /// </summary>
        public void SetEngineTestActive(bool on, int pedalIndex = 0) =>
            SetTestActive(MBoosterTestEffect.Engine, on, pedalIndex);

        /// <summary>
        /// Continuously runs the ABS effect — substituting live brake
        /// position for absActive, same as the old 1s test pulse did — at
        /// its currently configured Frequency/Intensity/Smoothness while
        /// <paramref name="on"/> is true. See <see cref="SetEngineTestActive"/>
        /// for the analogous Engine toggle; same live-tracking and
        /// always-allow-off semantics apply here.
        /// </summary>
        public void SetAbsTestActive(bool on, int pedalIndex = 0) =>
            SetTestActive(MBoosterTestEffect.Abs, on, pedalIndex);

        /// <summary>
        /// Continuously runs Traction Control — substituting live throttle
        /// position for tcActive, same substitution ABS makes with brake
        /// position — at its currently configured Frequency/Intensity/
        /// Smoothness while <paramref name="on"/> is true. See
        /// <see cref="SetAbsTestActive"/> for the analogous ABS toggle; same
        /// live-tracking and always-allow-off semantics apply here.
        /// </summary>
        public void SetTcTestActive(bool on, int pedalIndex = 0) =>
            SetTestActive(MBoosterTestEffect.TractionControl, on, pedalIndex);

        /// <summary>
        /// Continuously runs Wheel Spin — substituting live throttle
        /// position for the wheelspin heuristic, same substitution Traction
        /// Control makes — at its currently configured Frequency/Intensity
        /// while <paramref name="on"/> is true. See
        /// <see cref="SetTcTestActive"/> for the analogous Traction Control
        /// toggle; same live-tracking and always-allow-off semantics apply
        /// here.
        /// </summary>
        public void SetWheelSpinTestActive(bool on, int pedalIndex = 0) =>
            SetTestActive(MBoosterTestEffect.WheelSpin, on, pedalIndex);

        /// <summary>
        /// Continuously runs Gear Shift at its currently configured
        /// Frequency/Intensity while <paramref name="on"/> is true, bypassing
        /// the real one-shot pulse/debounce/neutral-suppression machinery
        /// entirely — there's no live "gear just changed" signal to press
        /// against outside a real shift. See <see cref="SetTcTestActive"/>
        /// for the analogous Traction Control toggle; same live-tracking and
        /// always-allow-off semantics apply here.
        /// </summary>
        public void SetGearShiftTestActive(bool on, int pedalIndex = 0) =>
            SetTestActive(MBoosterTestEffect.GearShift, on, pedalIndex);

        /// <summary>
        /// Continuously runs Road Texture at its currently configured
        /// Intensity/Smoothness while <paramref name="on"/> is true,
        /// bypassing Enabled and the game-running/speed gate entirely —
        /// there's no live "how rough is the road" signal to preview
        /// against outside a real drive. See <see cref="SetEngineTestActive"/>
        /// for the analogous Engine toggle; same live-tracking and
        /// always-allow-off semantics apply here.
        /// </summary>
        public void SetRoadTextureTestActive(bool on, int pedalIndex = 0) =>
            SetTestActive(MBoosterTestEffect.RoadTexture, on, pedalIndex);

        /// <summary>
        /// Continuously alternates G-Force's commanded travel offset
        /// forward/backward at the currently configured Max Travel/Response
        /// Speed while <paramref name="on"/> is true, bypassing Enabled and
        /// the game-running gate — mirrors Pit House's own "Test" demo. See
        /// <see cref="SetEngineTestActive"/> for the analogous Engine
        /// toggle; same live-tracking and always-allow-off semantics apply
        /// here.
        /// </summary>
        public void SetGForceTestActive(bool on, int pedalIndex = 0) =>
            SetTestActive(MBoosterTestEffect.GForce, on, pedalIndex);

        /// <summary>
        /// Continuously runs Lockup — substituting live brake position for
        /// the wheel-slip detection heuristic (which needs vehicle speed),
        /// same as the old 1s test pulse did — at its currently configured
        /// Frequency/Intensity while <paramref name="on"/> is true. See
        /// <see cref="SetEngineTestActive"/> for the analogous Engine
        /// toggle; same live-tracking and always-allow-off semantics apply
        /// here.
        /// </summary>
        public void SetLockupTestActive(bool on, int pedalIndex = 0) =>
            SetTestActive(MBoosterTestEffect.Lockup, on, pedalIndex);

        /// <summary>
        /// Continuously runs Threshold — skipping the rising-edge hysteresis
        /// entirely, substituting live brake position for it (same
        /// substitution the old 1s test pulse used) — at its currently
        /// configured Frequency/Intensity/Decay while <paramref name="on"/>
        /// is true. See <see cref="SetEngineTestActive"/> for the analogous
        /// Engine toggle; same live-tracking and always-allow-off semantics
        /// apply here.
        /// </summary>
        public void SetThresholdTestActive(bool on, int pedalIndex = 0) =>
            SetTestActive(MBoosterTestEffect.Threshold, on, pedalIndex);

        /// <summary>Turn the Pedal Feel segment effects' (Clutch-only) sustained test
        /// toggle on/off for pedal <paramref name="pedalIndex"/>.</summary>
        public void SetSegmentTestActive(bool on, int pedalIndex = 0) =>
            SetTestActive(MBoosterTestEffect.SegmentEffects, on, pedalIndex);

        /// <summary>
        /// Forces Travel End and Max Threshold to their full-fade values
        /// (the lane's Added Travel / Added Max Threshold — see
        /// <see cref="MBoosterBrakeFade"/>) while
        /// <paramref name="on"/> is true, bypassing Enabled and the
        /// brake-temperature gate entirely — there's no live "how hot are
        /// the brakes" signal to preview against outside a real drive with
        /// genuinely hot brakes. Unlike the vibration effects' test toggles,
        /// this writes REAL hardware calibration — see
        /// MBoosterEffectWorker.UpdateBrakeFade. Each of the two
        /// calibrations independently requires its own configured base
        /// value (that pedal's own TravelEndMm / MaxThresholdKg &gt;= 0) or
        /// that one stays a no-op. Always-allow-off semantics apply here
        /// (see <see cref="SetEngineTestActive"/>) so a stuck toggle can
        /// still restore the base values even if disconnected.
        /// </summary>
        public void SetBrakeFadeTestActive(bool on) =>
            SetTestActive(MBoosterTestEffect.BrakeFade, on);

        // ===== Brake Fade overrides (persisted: the registers are EEPROM) =====

        private readonly object _brakeFadeOverridesLock = new object();
        // What each worker's pedal holds now (null = nothing), by worker index.
        private readonly MBoosterBrakeFadeOverride?[] _brakeFadeLive =
            new MBoosterBrakeFadeOverride?[MozaMBoosterProtocol.MotorDeviceIds.Length];
        // Overrides an earlier session left, until resolved (see
        // ServiceBrakeFadeLeftovers). Null = not loaded yet.
        private List<MBoosterBrakeFadeOverride>? _brakeFadeLeftovers;
        private DateTime _brakeFadeLeftoversLoadedUtc;
        // How long a leftover waits for its unit's read-back before it's dropped unverified.
        private static readonly TimeSpan BrakeFadeLeftoverReadBackWait = TimeSpan.FromSeconds(30);

        /// <summary>The lane's persisted overrides (set by the registry).</summary>
        internal Func<MBoosterBrakeFadeOverride[]?>? BrakeFadeOverridesLookup { get; set; }

        /// <summary>The lane's overrides changed — persist <see cref="BrakeFadeOverridesSnapshot"/>.</summary>
        public event Action? BrakeFadeOverridesChanged;

        /// <summary>
        /// Every override the lane's units hold — the workers' live ones and the
        /// unresolved leftovers. Null until the leftovers are loaded, so nothing
        /// persisted is overwritten before then.
        /// </summary>
        public MBoosterBrakeFadeOverride[]? BrakeFadeOverridesSnapshot()
        {
            lock (_brakeFadeOverridesLock)
            {
                if (_brakeFadeLeftovers == null) return null;
                var all = new List<MBoosterBrakeFadeOverride>(_brakeFadeLeftovers);
                foreach (var o in _brakeFadeLive)
                    if (o != null) all.Add(o);
                return all.ToArray();
            }
        }

        /// <summary>
        /// The pedal's own End of Travel (screw mm) on <paramref name="dev"/>, for
        /// a profile that doesn't set one: what a Brake Fade override there
        /// replaced (the read-back is then the faded value), else the
        /// read-back; -1 until the unit has answered.
        /// </summary>
        public float UnfadedTravelEndMm(byte dev) =>
            Unfaded(dev, o => o.TravelEndMm >= 0 ? o.BaseTravelEndMm : -1,
                "mbooster-brake-travel-end", MozaMBoosterProtocol.DecodeTravelMm);

        /// <summary>The pedal's own Max Threshold (kg) on <paramref name="dev"/>; see <see cref="UnfadedTravelEndMm"/>.</summary>
        public float UnfadedThresholdKg(byte dev) =>
            Unfaded(dev, o => o.ThresholdKg >= 0 ? o.BaseThresholdKg : -1,
                "mbooster-brake-threshold", MozaMBoosterProtocol.DecodeThresholdKg);

        private float Unfaded(byte dev, Func<MBoosterBrakeFadeOverride, float> replaced, string name, Func<int, double> decode)
        {
            lock (_brakeFadeOverridesLock)
            {
                foreach (var o in _brakeFadeLive)
                    if (o != null && o.Device == dev && replaced(o) >= 0) return replaced(o);
                if (_brakeFadeLeftovers != null)
                    foreach (var o in _brakeFadeLeftovers)
                        if (o.Device == dev && replaced(o) >= 0) return replaced(o);
            }
            int raw = OutputRegisterValue(dev, name);
            return raw >= 0 ? (float)decode(raw) : -1;
        }

        /// <summary>A worker's pedal now holds <paramref name="o"/> (null = nothing overridden).</summary>
        internal void SetBrakeFadeLive(int workerIndex, MBoosterBrakeFadeOverride? o)
        {
            lock (_brakeFadeOverridesLock)
            {
                if (workerIndex < 0 || workerIndex >= _brakeFadeLive.Length) return;
                _brakeFadeLive[workerIndex] = o;
            }
            RaiseBrakeFadeOverridesChanged();
        }

        private void RaiseBrakeFadeOverridesChanged()
        {
            try { BrakeFadeOverridesChanged?.Invoke(); }
            catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] BrakeFadeOverridesChanged handler: {ex.Message}"); }
        }

        /// <summary>
        /// Whether an override an earlier session left is still unresolved — no
        /// worker fades until none is. Loads them once the lane's settings are
        /// final (keyed by serial; no fade can run before then either).
        /// </summary>
        internal bool BrakeFadeLeftoversPending()
        {
            lock (_brakeFadeOverridesLock)
                if (_brakeFadeLeftovers != null) return _brakeFadeLeftovers.Count > 0;
            if (!SettingsReady) return true;
            // Outside the lock: the lookup takes the plugin's settings lock,
            // which the persist handler holds while it takes this one.
            var saved = BrakeFadeOverridesLookup?.Invoke();
            var leftovers = new List<MBoosterBrakeFadeOverride>();
            if (saved != null)
                foreach (var o in saved)
                    if (o != null && (o.TravelEndMm >= 0 || o.ThresholdKg >= 0)) leftovers.Add(o);
            bool loaded;
            lock (_brakeFadeOverridesLock)
            {
                loaded = _brakeFadeLeftovers == null;
                if (loaded)
                {
                    _brakeFadeLeftovers = leftovers;
                    _brakeFadeLeftoversLoadedUtc = DateTime.UtcNow;
                }
                else leftovers = _brakeFadeLeftovers!;
            }
            if (loaded && leftovers.Count > 0)
                MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} Brake Fade left {leftovers.Count} override(s) from an earlier session; resolving against the unit's read-back");
            if (loaded && saved != null && saved.Length != leftovers.Count) RaiseBrakeFadeOverridesChanged();
            return leftovers.Count > 0;
        }

        /// <summary>
        /// Resolve overrides an earlier session left (an unclean exit mid-fade),
        /// on the primary worker's tick. Once the unit reports a register: if it
        /// still holds the value Brake Fade wrote, write back the value it
        /// replaced — or the profile's, if it sets one, as the connect apply
        /// would; anything else means a profile apply or Pit House changed it
        /// since, and the record is dropped. One that never reports within
        /// <see cref="BrakeFadeLeftoverReadBackWait"/> is dropped unverified.
        /// </summary>
        internal void ServiceBrakeFadeLeftovers()
        {
            if (!BrakeFadeLeftoversPending()) return;
            List<MBoosterBrakeFadeOverride> work;
            DateTime loadedUtc;
            lock (_brakeFadeOverridesLock)
            {
                if (_brakeFadeLeftovers == null || _brakeFadeLeftovers.Count == 0) return;
                work = new List<MBoosterBrakeFadeOverride>(_brakeFadeLeftovers);
                loadedUtc = _brakeFadeLeftoversLoadedUtc;
            }
            bool timedOut = DateTime.UtcNow - loadedUtc >= BrakeFadeLeftoverReadBackWait;
            var remaining = new List<MBoosterBrakeFadeOverride>();
            bool changed = false;
            foreach (var o in work)
            {
                byte dev = (byte)o.Device;
                // A unit id this lane doesn't have (yet: a routed chain finds
                // its units after connect; or USB ↔ routed since) — never written to.
                if (Array.IndexOf(MotorIds, dev) < 0)
                {
                    if (!timedOut) { remaining.Add(o); continue; }
                    MozaLog.Warn($"[AZOM/mBooster] {ShortIdentity(Identity)} Brake Fade override left on unit 0x{dev:x2}, which this lane doesn't have; dropped");
                    changed = true;
                    continue;
                }
                var cfg = SingletonOwnerConfig(dev, out var ownerRole);
                float restoreMm = (cfg?.TravelEndMm ?? -1) >= 0 ? cfg!.TravelEndMm : o.BaseTravelEndMm;
                float configuredKg = ThresholdKg(cfg, ownerRole, dev);
                float restoreKg = configuredKg >= 0 ? configuredKg : o.BaseThresholdKg;
                bool travelPending = o.TravelEndMm >= 0 && !ResolveBrakeFadeLeftover(dev, "mbooster-brake-travel-end",
                    MozaMBoosterProtocol.EncodeTravelMm(o.TravelEndMm),
                    restoreMm >= 0 ? MozaMBoosterProtocol.EncodeTravelMm(restoreMm) : -1, timedOut);
                bool thresholdPending = o.ThresholdKg >= 0 && !ResolveBrakeFadeLeftover(dev, "mbooster-brake-threshold",
                    MozaMBoosterProtocol.EncodeThresholdKg(o.ThresholdKg),
                    restoreKg >= 0 ? MozaMBoosterProtocol.EncodeThresholdKg(restoreKg) : -1, timedOut);
                if (travelPending == o.TravelEndMm >= 0 && thresholdPending == o.ThresholdKg >= 0)
                {
                    remaining.Add(o); // nothing resolved yet
                    continue;
                }
                changed = true;
                if (!travelPending && !thresholdPending) continue;
                remaining.Add(new MBoosterBrakeFadeOverride
                {
                    Device = o.Device,
                    BaseTravelEndMm = travelPending ? o.BaseTravelEndMm : -1,
                    TravelEndMm = travelPending ? o.TravelEndMm : -1,
                    BaseThresholdKg = thresholdPending ? o.BaseThresholdKg : -1,
                    ThresholdKg = thresholdPending ? o.ThresholdKg : -1,
                });
            }
            if (!changed) return;
            lock (_brakeFadeOverridesLock) _brakeFadeLeftovers = remaining;
            RaiseBrakeFadeOverridesChanged();
        }

        /// <param name="restore">Raw value to write back; -1 = none known.</param>
        /// <returns>True once resolved: restored, or dropped.</returns>
        private bool ResolveBrakeFadeLeftover(byte dev, string name, int faded, int restore, bool timedOut)
        {
            int held = OutputRegisterValue(dev, name);
            if (held < 0)
            {
                if (!timedOut) return false;
                MozaLog.Warn($"[AZOM/mBooster] {ShortIdentity(Identity)} unit 0x{dev:x2} never reported {name}; Brake Fade override left from an earlier session dropped unverified");
                return true;
            }
            if (held != faded)
            {
                MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} unit 0x{dev:x2} {name} = {held}, not the {faded} Brake Fade left; record dropped");
                return true;
            }
            if (restore < 0)
            {
                MozaLog.Warn($"[AZOM/mBooster] {ShortIdentity(Identity)} unit 0x{dev:x2} still holds Brake Fade's {name} = {faded} but no value to restore is known; record dropped");
                return true;
            }
            if (!SendIntWrite(name, restore, dev)) return false; // disconnected — retried
            MozaLog.Info($"[AZOM/mBooster] {ShortIdentity(Identity)} unit 0x{dev:x2} still held Brake Fade's {name} = {faded} from an earlier session; restored to {restore}");
            return true;
        }

        /// <summary>The config of the pedal that owns <paramref name="dev"/>'s
        /// brake-named singleton registers (Travel, Max Threshold), as the
        /// connect apply addresses them; null when none does yet.</summary>
        private IMBoosterPedalConfig? SingletonOwnerConfig(byte dev, out MBoosterRole ownerRole)
        {
            ownerRole = MBoosterRole.Disabled;
            var s = CurrentSettings;
            if (s == null) return null;
            var connected = _connectedAxes;
            int sole = SoleConnectedAxis();
            for (int axis = 0; axis < AxisSlotCount; axis++)
            {
                if (connected != null && (axis >= connected.Length || !connected[axis])) continue;
                if (!OwnsSingletonRegisters(axis) || !TryCalibDeviceForAxis(axis, out byte d) || d != dev) continue;
                ownerRole = AxisRole(axis, s);
                return MozaMBoosterRegistry.PeekPedalConfig(s, axis, sole);
            }
            return null;
        }

        /// <summary>
        /// Brake Fade's live state on this lane, from the worker whose pedal
        /// holds the Brake role; inactive when none does or the lane is
        /// disconnected (the workers don't tick then).
        /// </summary>
        public MBoosterBrakeFadeStatus BrakeFadeStatus
        {
            get
            {
                if (!_connection.IsConnected) return default;
                foreach (var w in _workers)
                {
                    var st = w.BrakeFadeStatus;
                    if (st.Active) return st;
                }
                return default;
            }
        }

        /// <summary>
        /// Turn one sustained Test toggle on/off for pedal
        /// <paramref name="pedalIndex"/>. Turning off is always allowed (even
        /// disconnected) so a stuck toggle can always be cleared; turning on
        /// requires a live connection.
        /// </summary>
        public void SetTestActive(MBoosterTestEffect test, bool on, int pedalIndex = 0)
        {
            if (on && !_connection.IsConnected) return;
            if (test == MBoosterTestEffect.BrakeFade)
            {
                // Lane-wide: Brake Fade only acts on whichever axis's role
                // resolves to Brake (see MBoosterEffectWorker.Tick), which
                // isn't necessarily axis 0 — a standalone unit's sole pedal can
                // report on any HID axis. The other workers' bit sits unused.
                foreach (var w in _workers) w.SetTestSustained(test, on);
                return;
            }
            WorkerFor(pedalIndex)?.SetTestSustained(test, on);
        }

        /// <summary>
        /// Stop every sustained test on this lane — all built-in effects,
        /// Brake Fade and every custom effect, on every pedal. The one call any
        /// UI path that hides or re-targets the Test toggles must make.
        /// </summary>
        public void StopAllTests()
        {
            foreach (var w in _workers) w.StopAllTests();
        }

        /// <summary>
        /// Park every effect worker on this lane while a hardware calibration
        /// routine owns the pedal. Broadcast, like Brake Fade above: the
        /// calibration addresses one role's device, but a chain's other
        /// workers share the pipe and their keepalives/effects would still
        /// interleave with it. The keepalive itself keeps flowing — see
        /// <see cref="MBoosterEffectWorker.SetSuspended"/>.
        /// </summary>
        public void SetEffectsSuspended(bool on)
        {
            foreach (var w in _workers)
            {
                try { w.SetSuspended(on); }
                catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] SetSuspended: {ex.Message}"); }
            }
        }

        /// <summary>
        /// Continuously runs one custom effect (by id) at its currently
        /// configured Frequency/Intensity while <paramref name="on"/> is
        /// true, bypassing Enabled/Formula/Threshold entirely — same
        /// always-allow-off, live-tracking semantics as
        /// <see cref="SetEngineTestActive"/>.
        /// </summary>
        public void SetCustomEffectTestActive(string effectId, bool on, int pedalIndex = 0)
        {
            if (on && !_connection.IsConnected) return;
            WorkerFor(pedalIndex)?.SetCustomEffectTestSustained(effectId, on);
        }

        public void Dispose()
        {
            if (_disposed) return;
            // Flush any parked calibration write BEFORE _disposed latches (the
            // flush and QueueCalibWrite both bail on it) so a drag that ended
            // inside the 400 ms quiet window still reaches the device — the
            // connection is still open at this point.
            try { StopCalibFlushTimer(flush: true); } catch { }
            _disposed = true;
            // Workers first, so no tick can stream a motor frame after the
            // disables below; Stop() restores Brake Fade while still connected.
            // Signal all three first so their joins overlap (≤1 s total, not ≤3 s
            // serially on the reconnect timer / End()).
            foreach (var w in _workers) { try { w.RequestStop(); } catch { } }
            foreach (var w in _workers) { try { w.Stop(); } catch { } }
            try
            {
                // Best-effort emit disable frames before tearing down so the
                // motor doesn't latch the last waveform after the port closes
                // (protocol note § 3 "Disable"). Only once the lane has
                // identified as an actual mBooster — a routed probe that
                // turned out to be plain pedals must not write motor
                // frames at the pedals sub-device.
                if (ModelName != null && ModelName.IndexOf("mBooster", StringComparison.OrdinalIgnoreCase) >= 0)
                    SendAllDisableFrames();
            }
            catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] Disable on dispose: {ex.Message}"); }
            try { _connection.MessageReceived -= OnConnectionMessage; } catch { }
            try { _connection.Disconnected -= OnConnectionDisconnected; } catch { }
            // A routed lane shares its owner's pipe — never dispose it.
            if (_ownsConnection) { try { _connection.Dispose(); } catch { } }
        }
    }
}
