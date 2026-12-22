using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using Azom.Protocol;

namespace Azom.Devices.MBooster
{
    /// <summary>
    /// Multi-device owner for Moza mBooster Pedals (PID <c>0x0008</c>).
    /// Walks <see cref="MozaPortDiscovery"/> for every connected mBooster,
    /// spawns one <see cref="MBoosterDeviceController"/> per device, fans
    /// out game-data updates, and merges per-device HID positions into the
    /// shared <c>MozaData.{Throttle,Brake,Clutch}Position</c> fields based
    /// on each device's user-assigned role.
    ///
    /// Stable per-device identity is the USB device instance ID — survives
    /// reconnects so the profile's per-device settings (role, per-effect
    /// knobs) stick across replug.
    /// </summary>
    public sealed class MozaMBoosterRegistry : IDisposable
    {
        // identity → controller (one per physical mBooster)
        private readonly Dictionary<string, MBoosterDeviceController> _byIdentity =
            new Dictionary<string, MBoosterDeviceController>(StringComparer.OrdinalIgnoreCase);
        // Enumeration order (matches first-seen ordering) so role-merge
        // can deterministically resolve collisions (first-wins).
        private readonly List<MBoosterDeviceController> _order =
            new List<MBoosterDeviceController>();
        // Copy-on-write mirror of _order for the 60 Hz DataUpdate fan-out and the
        // per-HID-report merge: iterating it needs no lock, so those paths no
        // longer hold _lock across the settings lookup and the workers' locks.
        // Rebuilt wherever _order changes (under _lock).
        private volatile MBoosterDeviceController[] _orderSnapshot = System.Array.Empty<MBoosterDeviceController>();
        private readonly object _lock = new object();

        // HID (identity, containerId) → paired lane, copy-on-write so the per-axis
        // HID path needs no lock. Every pairing rung depends only on the set of
        // registered lanes (identity and ContainerId are fixed per controller),
        // so it is emptied wherever that set changes (under _lock).
        private volatile Dictionary<(string, string), MBoosterDeviceController> _hidPairings =
            new Dictionary<(string, string), MBoosterDeviceController>();

        // Lock-free fast-path counter for the DataUpdate hot path. Updated
        // only on Refresh() add/drop, which happens on the reconnect timer
        // (5s cadence). Reading is a volatile int load — no lock, no alloc.
        private int _controllerCount;
        /// <summary>True iff at least one controller is registered. Lock-free; safe to call from DataUpdate.</summary>
        public bool HasControllers => Volatile.Read(ref _controllerCount) > 0;

        /// <summary>True when a lane has answered and its pipe is up. Lock-free;
        /// SimHub polls it every frame through the ShakeIt device's IsConnected.</summary>
        public bool AnyReady
        {
            get
            {
                foreach (var c in _orderSnapshot)
                    if (c.Detected && c.IsConnected) return true;
                return false;
            }
        }

        /// <summary>The first lane that has answered, or null. Lock-free.</summary>
        public MBoosterDeviceController? FirstDetected
        {
            get
            {
                foreach (var c in _orderSnapshot)
                    if (c.Detected) return c;
                return null;
            }
        }

        /// <summary>
        /// Shaped position (0..1) of the first pedal holding <paramref name="role"/>
        /// whose effect worker plays, in the same order and role resolution as
        /// MergePositions. Lock-free.
        /// </summary>
        /// <returns>False when no connected, motorized pedal holds the role.</returns>
        public bool TryGetEffectPedalPosition(MBoosterRole role, out double position01)
        {
            position01 = 0;
            if (!TryGetEffectPedal(role, out var c, out int axis) || c == null) return false;
            position01 = c.AxisPedalPosition(axis);
            return true;
        }

        /// <summary>
        /// Lane and axis of the first pedal holding <paramref name="role"/> whose
        /// effect worker plays (connected and motorized), in MergePositions'
        /// order and role resolution. Lock-free.
        /// </summary>
        public bool TryGetEffectPedal(MBoosterRole role, out MBoosterDeviceController? controller, out int axis)
        {
            // One worker per motor device id, each gated on its own axis.
            int workerAxes = MozaMBoosterProtocol.MotorDeviceIds.Length;
            foreach (var c in _orderSnapshot)
            {
                if (!c.IsConnected) continue;
                var s = c.CurrentSettings;
                for (int a = 0; a < workerAxes; a++)
                {
                    if (!c.IsAxisEffectCapable(a) || c.AxisRole(a, s) != role) continue;
                    controller = c;
                    axis = a;
                    return true;
                }
            }
            controller = null;
            axis = -1;
            return false;
        }

        private readonly MozaData _data;
        private readonly Func<string, MBoosterDeviceSettings?> _settingsLookup;
        private readonly Func<bool> _isShuttingDown;
        private readonly Action<MBoosterDeviceController>? _onDeviceDetectedEdge;
        private readonly Func<string, double> _customEffectFormulaEvaluator;
        private readonly Action<string, string>? _onSerialResolved;
        private readonly Func<string, bool[]?>? _connectivitySeedLookup;
        private readonly Action<string, bool[]>? _onConnectivityResolved;
        private readonly Func<string, byte[]?>? _chainRolesSeedLookup;
        private readonly Action<string, byte[]>? _onChainRolesResolved;
        private readonly Func<string, byte[]?>? _axisTypesSeedLookup;
        private readonly Action<string, byte[]>? _onAxisTypesResolved;
        private readonly Func<MBoosterDeviceController, bool>? _settingsReady;
        private readonly Action<string, string>? _onChainUnitSerialResolved;
        internal Func<string, IMBoosterPedalConfig, MBoosterLoadCellPreference>? LoadCellLookup { get; set; }
        private readonly Func<string, MBoosterBrakeFadeOverride[]?>? _brakeFadeOverridesLookup;
        private readonly Action<MBoosterDeviceController>? _onBrakeFadeOverridesChanged;
        private readonly MBoosterShakeItSink? _shakeItSink;
        private readonly Func<bool>? _rescaleEffects;
        private readonly Func<bool>? _pedalSlotDetected;

        // Highest merged position (0..100) each role has reached this session —
        // diagnostics-only, so a support bundle can prove whether pedal input
        // ever flowed through the merge to MozaData (vs. "the graph never
        // moved" with no way to tell if anyone pressed).
        private int _maxThrottleSeen, _maxBrakeSeen, _maxClutchSeen;
        public (int throttle, int brake, int clutch) MaxMergedPositionsSeen =>
            (_maxThrottleSeen, _maxBrakeSeen, _maxClutchSeen);

        // Collision logging — emit at most one warning per (role, identity-tail)
        // combo per session to avoid spam.
        private readonly HashSet<string> _collisionsLogged =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// True iff an mBooster occupies the relayed pedal sub-device (0x19) on
        /// a base/hub pipe. A routed lane only reaches the registry once the
        /// model-name read confirmed an mBooster, so this is proof — not a
        /// guess — that the pedal slot is NOT plain pedals. The pedals-*
        /// command set writes the same group/cmd bytes as mbooster-*, so any
        /// pedals surface aimed at 0x19 would land on the mBooster.
        /// </summary>
        public bool AnyRoutedPedalLane
        {
            get
            {
                lock (_lock)
                    return _order.Any(c => c.IsRouted && c.HostDeviceId == MozaProtocol.DevicePedals);
            }
        }

        /// <summary>
        /// Whether this axis is a PASSIVE pedal (no motor — e.g. a CRP2
        /// throttle/clutch an mBooster hosts) that the Pedals tab configures
        /// instead of the mBooster tab. Such a pedal has no Pedal Feel, effects
        /// or motor calibration; what it does have — direction, range, the
        /// 5-point output curve and the pot calibration — is the CRP pedal
        /// surface. Requires the complete type verdict and a role; the first
        /// passive pedal per role wins, so two lanes can't both claim one
        /// Pedals-tab group. False while real CRP/SRP pedals own the pedal slot.
        /// Lock-free: the HID path asks this per report.
        /// </summary>
        public bool IsPedalsTabPassive(MBoosterDeviceController c, int axisIndex)
        {
            if (c == null) return false;
            int role = PassiveRoleIndex(c, axisIndex);
            if (role < 0 || PedalSlotHoldsPlainPedals()) return false;
            foreach (var d in _orderSnapshot)
            {
                int n = d.AxisSlotCount;
                for (int a = 0; a < n; a++)
                    if (PassiveRoleIndex(d, a) == role)
                        return ReferenceEquals(d, c) && a == axisIndex;
            }
            return false;
        }

        /// <summary>Every <see cref="IsPedalsTabPassive"/> pedal, indexed by
        /// role (0 Throttle, 1 Brake, 2 Clutch); null where no passive pedal
        /// holds that role.</summary>
        public (MBoosterDeviceController Controller, int Axis)?[] PedalsTabPassivePedals()
        {
            var result = new (MBoosterDeviceController, int)?[3];
            if (PedalSlotHoldsPlainPedals()) return result;
            foreach (var d in _orderSnapshot)
            {
                int n = d.AxisSlotCount;
                for (int a = 0; a < n; a++)
                {
                    int role = PassiveRoleIndex(d, a);
                    if (role >= 0 && result[role] == null) result[role] = (d, a);
                }
            }
            return result;
        }

        // AnyRoutedPedalLane over the lock-free snapshot — the HID path calls this.
        private bool PedalSlotHoldsPlainPedals()
        {
            if (!(_pedalSlotDetected?.Invoke() ?? false)) return false;
            foreach (var c in _orderSnapshot)
                if (c.IsRouted && c.HostDeviceId == MozaProtocol.DevicePedals) return false;
            return true;
        }

        private static int PassiveRoleIndex(MBoosterDeviceController c, int axisIndex)
        {
            // Tab placement, so last session's seed counts until live types land.
            var types = c.TabAxisTypes;
            if (types == null) return -1;
            if (axisIndex < 0 || axisIndex >= types.Length || types[axisIndex] != 2) return -1;
            if (!c.IsAxisConnected(axisIndex)) return -1;
            return c.RoleIndexForAxis(axisIndex);
        }

        /// <summary>Snapshot of all known controllers in enumeration order.</summary>
        public IReadOnlyList<MBoosterDeviceController> Devices
        {
            get
            {
                lock (_lock)
                    return new ReadOnlyCollection<MBoosterDeviceController>(_order.ToList());
            }
        }

        // Owns the two hardware calibration routines. Deliberately NOT on the
        // controller: both routines soft-reboot the pedal, and Refresh() above
        // disposes and removes a controller whose port disappears, so
        // controller-scoped run state would die mid-flow. Identity survives the
        // re-enumeration; the runner keys on it. See MBoosterCalibrationRunner.
        private MBoosterCalibrationRunner? _calibrationRunner;
        private readonly object _calibrationRunnerLock = new object();

        /// <summary>The calibration routine runner for this session, created on
        /// first use. One per registry: the routines reboot the unit, so two
        /// cannot be allowed to interleave even across different lanes.</summary>
        internal MBoosterCalibrationRunner CalibrationRunner
        {
            get
            {
                lock (_calibrationRunnerLock)
                    return _calibrationRunner ??= new MBoosterCalibrationRunner(this);
            }
        }

        /// <summary>Runner state without forcing it into existence — the UI asks
        /// this on every tab refresh.</summary>
        internal MBoosterCalibrationRunner? CalibrationRunnerOrNull
        {
            get { lock (_calibrationRunnerLock) return _calibrationRunner; }
        }

        public MozaMBoosterRegistry(
            MozaData data,
            Func<string, MBoosterDeviceSettings?> settingsLookup,
            Func<bool> isShuttingDown,
            Action<MBoosterDeviceController>? onDeviceDetectedEdge = null,
            Func<string, double>? customEffectFormulaEvaluator = null,
            Action<string, string>? onSerialResolved = null,
            Func<string, bool[]?>? connectivitySeedLookup = null,
            Action<string, bool[]>? onConnectivityResolved = null,
            Func<string, byte[]?>? chainRolesSeedLookup = null,
            Action<string, byte[]>? onChainRolesResolved = null,
            Func<bool>? pedalSlotDetected = null,
            Func<string, byte[]?>? axisTypesSeedLookup = null,
            Action<string, byte[]>? onAxisTypesResolved = null,
            Func<MBoosterDeviceController, bool>? settingsReady = null,
            Action<string, string>? onChainUnitSerialResolved = null,
            MBoosterShakeItSink? shakeItSink = null,
            Func<string, MBoosterBrakeFadeOverride[]?>? brakeFadeOverridesLookup = null,
            Action<MBoosterDeviceController>? onBrakeFadeOverridesChanged = null,
            Func<bool>? rescaleEffects = null)
        {
            _shakeItSink = shakeItSink;
            _rescaleEffects = rescaleEffects;
            _brakeFadeOverridesLookup = brakeFadeOverridesLookup;
            _onBrakeFadeOverridesChanged = onBrakeFadeOverridesChanged;
            _data = data ?? throw new ArgumentNullException(nameof(data));
            _settingsLookup = settingsLookup ?? throw new ArgumentNullException(nameof(settingsLookup));
            _isShuttingDown = isShuttingDown ?? (() => false);
            _onDeviceDetectedEdge = onDeviceDetectedEdge;
            _customEffectFormulaEvaluator = customEffectFormulaEvaluator ?? (_ => 0.0);
            _onSerialResolved = onSerialResolved;
            _connectivitySeedLookup = connectivitySeedLookup;
            _onConnectivityResolved = onConnectivityResolved;
            _chainRolesSeedLookup = chainRolesSeedLookup;
            _onChainRolesResolved = onChainRolesResolved;
            _pedalSlotDetected = pedalSlotDetected;
            _axisTypesSeedLookup = axisTypesSeedLookup;
            _onAxisTypesResolved = onAxisTypesResolved;
            _settingsReady = settingsReady;
            _onChainUnitSerialResolved = onChainUnitSerialResolved;
        }

        /// <summary>
        /// Walk the port-discovery cache for mBooster PIDs; spawn a controller
        /// for any newly-attached device, drop any whose port has disappeared.
        /// Called from the plugin's 5 s reconnect timer alongside the AB9
        /// reconnect path. Idempotent — no-ops on a healthy steady state.
        /// </summary>
        public void Refresh()
        {
            if (_isShuttingDown() || DeviceIoGate.IsHeld) return;

            var ports = MozaPortDiscovery.Instance.EnumerateMatching(MozaUsbIds.IsMBoosterPid);

            // Map current identities → port info for quick add/drop diff.
            var currentByIdentity = new Dictionary<string, MozaPortDiscovery.PortInfo>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < ports.Count; i++)
            {
                var p = ports[i];
                // Identity falls back to "port:<COMx>" if the registry gave us
                // no instance ID — keeps the controller distinct from siblings
                // while making the limitation visible in the UI.
                string id = !string.IsNullOrEmpty(p.InstanceId)
                    ? p.InstanceId
                    : "port:" + p.PortName;
                currentByIdentity[id] = p;
            }

            List<MBoosterDeviceController>? added = null;
            List<MBoosterDeviceController>? removed = null;

            lock (_lock)
            {
                // Add new ones.
                foreach (var kvp in currentByIdentity)
                {
                    if (_byIdentity.ContainsKey(kvp.Key)) continue;
                    var c = new MBoosterDeviceController(
                        identity: kvp.Key,
                        portName: kvp.Value.PortName,
                        settingsLookup: () => _settingsLookup(kvp.Key),
                        isShuttingDown: _isShuttingDown,
                        customEffectFormulaEvaluator: _customEffectFormulaEvaluator,
                        containerId: kvp.Value.ContainerId,
                        shakeItSink: _shakeItSink,
                        rescaleEffects: _rescaleEffects);
                    if (_settingsReady != null) c.SettingsGate = () => _settingsReady(c);
                    c.LoadCellLookup = LoadCellLookup;
                    c.ChainUnitSerialResolved += ser =>
                    {
                        try { _onChainUnitSerialResolved?.Invoke(c.Identity, ser); }
                        catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] OnChainUnitSerialResolved: {ex.Message}"); }
                    };
                    // Wire rising-edge detection to the plugin-level handler
                    // (applies profile, reads calibration, etc.).
                    c.DetectedRisingEdge += () => OnControllerDetected(c);
                    c.FirmwareLogLine += line => OnFirmwareLogLine(c, line);
                    // Forward the serial-interrogation result so the plugin can
                    // re-key per-device settings from the transport identity to
                    // the stable serial (settings follow the physical unit).
                    c.SerialResolved += (id, ser) =>
                    {
                        try { _onSerialResolved?.Invoke(id, ser); }
                        catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] OnSerialResolved: {ex.Message}"); }
                    };
                    // Forward live connectivity so the plugin can persist it
                    // (the seed for the NEXT controller) and heal stale roles.
                    c.ConnectivityResolved += conn =>
                    {
                        try { _onConnectivityResolved?.Invoke(c.Identity, conn); }
                        catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] OnConnectivityResolved: {ex.Message}"); }
                    };
                    // Same for the host/remote locality of each role — the seed
                    // for the NEXT controller's role→unit map.
                    c.ChainRolesResolved += loc =>
                    {
                        try { _onChainRolesResolved?.Invoke(c.Identity, loc); }
                        catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] OnChainRolesResolved: {ex.Message}"); }
                    };
                    // And the active/passive types — the seed for the NEXT
                    // controller's tab placement.
                    c.AxisTypesResolved += types =>
                    {
                        try { _onAxisTypesResolved?.Invoke(c.Identity, types); }
                        catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] OnAxisTypesResolved: {ex.Message}"); }
                    };
                    c.RoutingResolved += _ => OnControllerRoutingResolved(c);
                    // Arm phantom-axis protection immediately from the persisted
                    // last-known connectivity (live diagnostic overrides later).
                    try { c.SeedConnectedAxes(_connectivitySeedLookup?.Invoke(kvp.Key)); }
                    catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] Connectivity seed: {ex.Message}"); }
                    try { c.SeedChainRoles(_chainRolesSeedLookup?.Invoke(kvp.Key)); }
                    catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] Chain-roles seed: {ex.Message}"); }
                    try { c.SeedAxisTypes(_axisTypesSeedLookup?.Invoke(kvp.Key)); }
                    catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] Pedal-types seed: {ex.Message}"); }
                    WireBrakeFadeOverrides(c);
                    _byIdentity[kvp.Key] = c;
                    _order.Add(c);
                    (added ??= new List<MBoosterDeviceController>()).Add(c);
                }

                // Drop stale ones. Routed lanes have no USB port to diff
                // against — their lifecycle follows the owning base/hub pipe.
                var toRemove = new List<string>();
                foreach (var kvp in _byIdentity)
                {
                    if (kvp.Value.IsRouted) continue;
                    if (!currentByIdentity.ContainsKey(kvp.Key))
                        toRemove.Add(kvp.Key);
                }
                foreach (var key in toRemove)
                {
                    var c = _byIdentity[key];
                    _byIdentity.Remove(key);
                    _order.Remove(c);
                    (removed ??= new List<MBoosterDeviceController>()).Add(c);
                }

                // Publish the new count for the lock-free hot-path gate.
                _orderSnapshot = _order.ToArray();
                Volatile.Write(ref _controllerCount, _order.Count);
                if (added != null || removed != null) ClearHidPairingsLocked();
            }

            // Connect newcomers + dispose removed (outside the lock — Connect
            // may block briefly and we don't want to hold the registry lock).
            if (added != null)
            {
                foreach (var c in added)
                {
                    MozaLog.Info($"[AZOM/mBooster] Discovered {MBoosterDeviceController.ShortIdentity(c.Identity)} on {c.PortName}");
                    try { c.TryConnect(); }
                    catch (Exception ex) { MozaLog.Warn($"[AZOM/mBooster] Connect failed for {c.Identity}: {ex.Message}"); }
                }
            }
            if (removed != null)
            {
                foreach (var c in removed)
                {
                    MozaLog.Info($"[AZOM/mBooster] Removed {MBoosterDeviceController.ShortIdentity(c.Identity)} (port gone from registry)");
                    try { c.Dispose(); } catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] Dispose: {ex.Message}"); }
                    // A running calibration expects exactly this: its own soft
                    // reboot takes the port away. Tell the runner so it can't
                    // miss the drop.
                    try { CalibrationRunnerOrNull?.OnDeviceRemoved(c); } catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] runner OnDeviceRemoved: {ex.Message}"); }
                }
            }

            // Reconnect any healthy-port-but-disconnected controllers (port
            // wedged, restored on next attempt). Snapshot under the lock, then
            // connect outside it: SerialPort.Open can block ~600ms under Wine
            // and must not stall other _lock holders (the telemetry/HID fan-out
            // takes _lock every tick).
            List<MBoosterDeviceController>? toReconnect = null;
            lock (_lock)
            {
                foreach (var c in _order)
                    if (!c.IsConnected)
                        (toReconnect ??= new List<MBoosterDeviceController>()).Add(c);
            }
            if (toReconnect != null)
            {
                foreach (var c in toReconnect)
                {
                    try { c.TryConnect(); }
                    catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] Reconnect: {ex.Message}"); }
                }
            }

            // Routed lanes: re-elicit detection after the owning pipe comes
            // back (a USB lane does this from its own TryConnect; a routed
            // lane never opens the shared pipe itself). Runs on the same 5 s
            // cadence and stops as soon as an mbooster-* response re-latches.
            List<MBoosterDeviceController>? toNudge = null;
            lock (_lock)
            {
                foreach (var c in _order)
                    if (c.IsRouted && c.IsConnected && !c.Detected)
                        (toNudge ??= new List<MBoosterDeviceController>()).Add(c);
            }
            if (toNudge != null)
            {
                foreach (var c in toNudge)
                {
                    try { c.RequestCalibrationReads(); }
                    catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] Routed re-detect: {ex.Message}"); }
                }
            }
        }

        /// <summary>
        /// Register a ROUTED lane — an mBooster tunneled behind a wheelbase/hub
        /// pedal port (dev 0x19) rather than on its own USB pipe. The caller
        /// (AzomPlugin) creates the controller against the owning pipe's shared
        /// connection and only registers it once the model-name read has
        /// confirmed an actual mBooster. Wires the same events as USB discovery;
        /// identity/detection already latched during the pre-registration probe
        /// are replayed so settings apply and serial re-keying happen exactly
        /// once, same as a USB lane's rising edge.
        /// </summary>
        public void AddRoutedLane(MBoosterDeviceController c)
        {
            if (c == null || !c.IsRouted) return;
            lock (_lock)
            {
                if (_byIdentity.ContainsKey(c.Identity)) return;
                if (_settingsReady != null) c.SettingsGate = () => _settingsReady(c);
                c.LoadCellLookup = LoadCellLookup;
                c.ChainUnitSerialResolved += ser =>
                {
                    try { _onChainUnitSerialResolved?.Invoke(c.Identity, ser); }
                    catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] OnChainUnitSerialResolved: {ex.Message}"); }
                };
                c.DetectedRisingEdge += () => OnControllerDetected(c);
                c.FirmwareLogLine += line => OnFirmwareLogLine(c, line);
                c.SerialResolved += (id, ser) =>
                {
                    try { _onSerialResolved?.Invoke(id, ser); }
                    catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] OnSerialResolved: {ex.Message}"); }
                };
                c.ConnectivityResolved += conn =>
                {
                    try { _onConnectivityResolved?.Invoke(c.Identity, conn); }
                    catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] OnConnectivityResolved: {ex.Message}"); }
                };
                c.ChainRolesResolved += loc =>
                {
                    try { _onChainRolesResolved?.Invoke(c.Identity, loc); }
                    catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] OnChainRolesResolved: {ex.Message}"); }
                };
                c.AxisTypesResolved += types =>
                {
                    try { _onAxisTypesResolved?.Invoke(c.Identity, types); }
                    catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] OnAxisTypesResolved: {ex.Message}"); }
                };
                c.RoutingResolved += _ => OnControllerRoutingResolved(c);
                try { c.SeedConnectedAxes(_connectivitySeedLookup?.Invoke(c.Identity)); }
                catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] Connectivity seed: {ex.Message}"); }
                try { c.SeedChainRoles(_chainRolesSeedLookup?.Invoke(c.Identity)); }
                catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] Chain-roles seed: {ex.Message}"); }
                try { c.SeedAxisTypes(_axisTypesSeedLookup?.Invoke(c.Identity)); }
                catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] Pedal-types seed: {ex.Message}"); }
                WireBrakeFadeOverrides(c);
                _byIdentity[c.Identity] = c;
                _order.Add(c);
                _orderSnapshot = _order.ToArray();
                Volatile.Write(ref _controllerCount, _order.Count);
                ClearHidPairingsLocked();
            }
            MozaLog.Info($"[AZOM/mBooster] Routed lane registered: {MBoosterDeviceController.ShortIdentity(c.Identity)} ({c.PortName}, dev 0x{c.HostDeviceId:x2})");
            c.StartWorkers();
            // Replay identity already gathered by the probe: the rising edge
            // and serial both fired before these handlers were wired.
            if (c.Detected) OnControllerDetected(c);
            if (!string.IsNullOrEmpty(c.Serial))
            {
                try { _onSerialResolved?.Invoke(c.Identity, c.Serial!); }
                catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] OnSerialResolved replay: {ex.Message}"); }
            }
        }

        /// <summary>Persisted Brake Fade overrides in and out — see
        /// MBoosterDeviceController.ServiceBrakeFadeLeftovers.</summary>
        private void WireBrakeFadeOverrides(MBoosterDeviceController c)
        {
            c.BrakeFadeOverridesLookup = () => _brakeFadeOverridesLookup?.Invoke(c.Identity);
            c.BrakeFadeOverridesChanged += () =>
            {
                try { _onBrakeFadeOverridesChanged?.Invoke(c); }
                catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] OnBrakeFadeOverridesChanged: {ex.Message}"); }
            };
        }

        private void OnControllerDetected(MBoosterDeviceController c)
        {
            try { _onDeviceDetectedEdge?.Invoke(c); } catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] OnDetectedEdge: {ex.Message}"); }
            // A calibration run crossing its own soft reboot resumes from here.
            // After _onDeviceDetectedEdge, so the reconnect's config re-push is
            // already queued when the runner re-arms the effect suspension.
            try { CalibrationRunnerOrNull?.OnDeviceDetected(c); } catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] runner OnDeviceDetected: {ex.Message}"); }
        }

        /// <summary>Route a controller's group-0x0E firmware-log line to a
        /// running calibration, which reports the firmware's own progress
        /// wording instead of just a countdown.</summary>
        internal void OnFirmwareLogLine(MBoosterDeviceController c, string line)
        {
            try { CalibrationRunnerOrNull?.OnFirmwareLogLine(c, line); }
            catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] runner OnFirmwareLogLine: {ex.Message}"); }
        }

        /// <summary>
        /// The lane's motor/config device-id routing just became authoritative
        /// (or changed) — re-run the detection-edge path so every calibration
        /// value is re-pushed to the CORRECT device id. The detection edge fires
        /// long before the once-a-minute pedal-type diagnostic that decides
        /// routing, so the original apply may have gone to a device id the
        /// coarser fallback guessed (bundle KY3HK4QP: a phantom 0x1d that
        /// answered nothing). Same handler, so the writes stay sentinel-guarded —
        /// a lane with no overrides still produces zero traffic.
        /// </summary>
        private void OnControllerRoutingResolved(MBoosterDeviceController c)
        {
            if (_isShuttingDown() || !c.Detected) return;
            try { _onDeviceDetectedEdge?.Invoke(c); }
            catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] OnRoutingResolved: {ex.Message}"); }
        }

        private MBoosterTelemetrySnapshot _latestTelemetry = MBoosterTelemetrySnapshot.Empty;
        private readonly object _latestTelemetryLock = new object();

        /// <summary>The telemetry last fanned out, for UI readouts (Brake Fade's source temperature).</summary>
        public MBoosterTelemetrySnapshot LatestTelemetry
        {
            get { lock (_latestTelemetryLock) return _latestTelemetry; }
        }

        /// <summary>
        /// Fan-out the latest game telemetry to every controller's worker.
        /// Called from <c>AzomPlugin.DataUpdate</c> once per SimHub tick.
        /// </summary>
        public void OnDataUpdate(in MBoosterTelemetrySnapshot snap)
        {
            lock (_latestTelemetryLock) _latestTelemetry = snap;
            // Snapshot iteration — no registry lock across the settings lookup
            // (its own lock) and PostTelemetry (each worker's lock).
            var order = _orderSnapshot;
            {
                for (int i = 0; i < order.Length; i++)
                {
                    var c = order[i];
                    if (c.IsRouted)
                    {
                        // A routed lane has no mBooster HID of its own — its
                        // positions arrive via the base HID → MozaData. Mirror
                        // them back in by role so the UI bars/curve markers and
                        // the workers' live-position feeds (test toggles, Brake
                        // Fade) track the real pedal.
                        var s = c.CurrentSettings;
                        int axisCount = c.AxisCount > 0 ? c.AxisCount : 3;
                        if (axisCount > MBoosterDeviceController.MaxAxes) axisCount = MBoosterDeviceController.MaxAxes;
                        for (int a = 0; a < axisCount; a++)
                        {
                            double v;
                            switch (c.AxisRole(a, s))
                            {
                                case MBoosterRole.Throttle: v = _data.ThrottlePosition / 100.0; break;
                                case MBoosterRole.Brake:    v = _data.BrakePosition / 100.0; break;
                                case MBoosterRole.Clutch:   v = _data.ClutchPosition / 100.0; break;
                                default: v = 0; break;
                            }
                            c.LastAxisPositions[a] = v;
                            if (a == 0) c.LastHidPosition = v;
                        }
                    }
                    c.PostTelemetry(snap);
                }
            }
        }

        /// <summary>
        /// Update one device's HID position (called from <see cref="Protocol.MozaHidReader"/>
        /// when an mBooster HID axis changes). After saving the position on
        /// the controller, the merge step writes per-role values into
        /// <c>MozaData.{Throttle,Brake,Clutch}Position</c>. First-wins on
        /// role collision (logged once per (role, identity) combo).
        /// </summary>
        public void OnHidAxisUpdate(string identity, string containerId, int axisIndex, double pos01)
        {
            if (string.IsNullOrEmpty(identity)) return;
            if (axisIndex < 0) axisIndex = 0;
            if (axisIndex >= MBoosterDeviceController.MaxAxes) return;
            if (double.IsNaN(pos01)) pos01 = 0;
            if (pos01 < 0) pos01 = 0;
            if (pos01 > 1) pos01 = 1;

            var key = (identity, containerId ?? string.Empty);
            if (!_hidPairings.TryGetValue(key, out var c))
                c = PairHidLane(identity, containerId ?? string.Empty, key);
            if (c == null) return;

            // Taken as the unit reports it: Pedal Feel, Sensor Output Ratio,
            // Max Threshold and the output curve are all device calibration,
            // so this is already the value the game sees.
            if (axisIndex == 0) c.LastHidPosition = pos01;

            c.LastAxisPositions[axisIndex] = pos01;
            if (axisIndex + 1 > c.AxisCount) c.AxisCount = axisIndex + 1;

            // Merge step: re-compute the active positions across all devices
            // every time any one of them ticks. Cheap (N ≤ 3 typically).
            MergePositions(c, c.CurrentSettings);
        }

        /// <summary>
        /// Resolve the lane a HID axis stream belongs to and cache it (see
        /// <see cref="_hidPairings"/>); null, uncached, when nothing matches.
        /// </summary>
        private MBoosterDeviceController? PairHidLane(string identity, string containerId,
            (string, string) key)
        {
            MBoosterDeviceController? c;
            lock (_lock)
            {
                if (!_byIdentity.TryGetValue(identity, out c))
                {
                    // Container-ID rung: the HID + CDC interfaces of one physical
                    // device share a Container ID, so this pairs them even when
                    // Windows gives the two interfaces unrelated instance IDs (the
                    // common multi-lane case — see docs). No-ops when the ID is
                    // empty/absent (older drivers / Wine), falling through to the
                    // prefix + single-device rungs exactly as before.
                    c = FindByContainerIdLocked(containerId);
                    if (c == null) c = FindByInstancePrefixLocked(identity);
                    if (c == null && _byIdentity.Count == 1)
                    {
                        // Real-hardware logs show the HID and CDC interfaces of
                        // the same physical mBooster can get entirely unrelated
                        // Windows instance IDs (not just a differing trailing
                        // segment — see docs/protocol/devices/mbooster.md), so
                        // prefix matching can't always pair them. With exactly
                        // one mBooster registered there's no ambiguity: it must
                        // be this one.
                        using (var e = _byIdentity.GetEnumerator())
                        {
                            e.MoveNext();
                            c = e.Current.Value;
                        }
                        LogSingleDeviceFallbackOnceLocked(identity, c.Identity);
                    }
                    if (c == null) LogUnmatchedHidIdentityOnceLocked(identity);
                }
                if (c != null)
                    _hidPairings = new Dictionary<(string, string), MBoosterDeviceController>(_hidPairings) { [key] = c };
            }
            return c;
        }

        private void ClearHidPairingsLocked()
        {
            if (_hidPairings.Count > 0)
                _hidPairings = new Dictionary<(string, string), MBoosterDeviceController>();
        }

        private static double CubicBezier(double p0, double c1, double c2, double p1, double t)
        {
            double mt = 1 - t;
            return mt * mt * mt * p0 + 3 * mt * mt * t * c1 + 3 * mt * t * t * c2 + t * t * t * p1;
        }

        /// <summary>
        /// Catmull-Rom evaluation through nodes at arbitrary X, with an
        /// implicit (0,0) origin and a flat plateau past the last node — the
        /// shape the retired host-side output curve
        /// (<c>CurveX</c>/<c>CurveY</c>) had. Kept for resampling saved and
        /// imported curves onto the device curve (see AzomPlugin's curve
        /// migrations and PitHousePedalsMapper).
        /// </summary>
        internal static double EvaluateCurveArbitraryX(float[] xs, float[] ys, double x)
        {
            if (xs == null || ys == null || xs.Length < 2 || xs.Length != ys.Length) return x;
            int n = xs.Length;
            CurvePoints(xs, ys, out var px, out var py);

            if (x <= 0) return 0;
            if (x >= px[n + 1]) return py[n + 1];

            int i = 0;
            for (int k = 0; k <= n; k++)
            {
                if (x >= px[k] && x <= px[k + 1]) { i = k; break; }
            }
            if (px[i + 1] <= px[i]) return py[i]; // degenerate (equal X) — shouldn't happen given drag clamping

            // Control Y clamped to 0-100 so (convex hull) the output never
            // leaves 0-100 — a first node at Y=0 is then a true flat deadzone
            // instead of dipping negative.
            SegmentControls(px, py, i, clampY: true, out double c1x, out double c1y, out double c2x, out double c2y);

            double lo = 0, hi = 1;
            for (int iter = 0; iter < 24; iter++)
            {
                double t = (lo + hi) / 2.0;
                double bx = CubicBezier(px[i], c1x, c2x, px[i + 1], t);
                if (bx < x) lo = t; else hi = t;
            }
            return CubicBezier(py[i], c1y, c2y, py[i + 1], (lo + hi) / 2.0);
        }

        // Samples per segment when looking for where a curve first reaches a
        // value, as MozaCurveEditor's threshold marker does.
        private const int CrossingSteps = 32;

        /// <summary>
        /// Pedal travel (0..100) where an output mapping (Min, Max, y1..y5; see
        /// <see cref="ResolveOutputMapping"/>) first reaches
        /// <paramref name="outputPct"/>, on the curve its graph draws
        /// (MozaCurveEditor, EndpointRangeMode): 0 up to Min, y1..y5 evenly
        /// spaced on to Max, flat after. NaN when it never does.
        /// </summary>
        internal static double OutputMappingTravelAt(int min, int max, float[] curve, double outputPct)
        {
            if (double.IsNaN(outputPct) || !OutputMappingPoints(min, max, curve, out var px, out var py)) return double.NaN;
            int n = MBoosterUiConstants.SimInputMappingNodeCount;

            // Segment 0, the lead-in from (0,0), isn't drawn: output is 0 there.
            for (int i = 1; i < n; i++)
            {
                SegmentControls(px, py, i, clampY: false, out double c1x, out double c1y, out double c2x, out double c2y);
                double prevT = 0;
                for (int s = 0; s <= CrossingSteps; s++)
                {
                    double t = (double)s / CrossingSteps;
                    if (CubicBezier(py[i], c1y, c2y, py[i + 1], t) < outputPct)
                    {
                        prevT = t;
                        continue;
                    }
                    // A later segment starts where the previous one ended, so
                    // this is the start point.
                    if (s == 0) return px[i];
                    double lo = prevT, hi = t;
                    for (int iter = 0; iter < 24; iter++)
                    {
                        double tm = (lo + hi) / 2.0;
                        if (CubicBezier(py[i], c1y, c2y, py[i + 1], tm) < outputPct) lo = tm; else hi = tm;
                    }
                    return CubicBezier(px[i], c1x, c2x, px[i + 1], hi);
                }
            }
            return double.NaN;
        }

        /// <summary>
        /// Output (0..100) an output mapping gives at pedal travel
        /// <paramref name="travelPct"/>, on the curve its graph draws (see
        /// <see cref="OutputMappingTravelAt"/>, its inverse): 0 up to Min, flat
        /// after Max. NaN on a collapsed range.
        /// </summary>
        internal static double OutputMappingOutputAt(int min, int max, float[] curve, double travelPct)
        {
            if (double.IsNaN(travelPct) || !OutputMappingPoints(min, max, curve, out var px, out var py)) return double.NaN;
            int n = MBoosterUiConstants.SimInputMappingNodeCount;
            if (travelPct <= px[1]) return 0;
            int i = 1;
            while (i < n && travelPct > px[i + 1]) i++;
            if (i >= n) return py[n];
            SegmentControls(px, py, i, clampY: false, out double c1x, out double c1y, out double c2x, out double c2y);
            double lo = 0, hi = 1;
            for (int iter = 0; iter < 24; iter++)
            {
                double tm = (lo + hi) / 2.0;
                if (CubicBezier(px[i], c1x, c2x, px[i + 1], tm) < travelPct) lo = tm; else hi = tm;
            }
            return Math.Max(0, Math.Min(100, CubicBezier(py[i], c1y, c2y, py[i + 1], (lo + hi) / 2.0)));
        }

        // An output mapping's curve points (CurvePoints): Min at 0, y1..y5
        // evenly spaced on to Max. False on a collapsed range.
        private static bool OutputMappingPoints(int min, int max, float[] curve, out double[] px, out double[] py)
        {
            int n = MBoosterUiConstants.SimInputMappingNodeCount;
            px = py = Array.Empty<double>();
            if (curve == null || curve.Length != n - 1 || max <= min) return false;
            var xs = new float[n];
            var ys = new float[n];
            for (int k = 0; k < n; k++)
            {
                xs[k] = min + k * (max - min) / (float)(n - 1);
                ys[k] = k == 0 ? 0f : Math.Max(0f, Math.Min(100f, curve[k - 1]));
            }
            CurvePoints(xs, ys, out px, out py);
            return true;
        }

        /// <summary>
        /// The least travel (0..100) that gives the output reading
        /// <paramref name="outputPct"/> through this mapping: 0 for no output
        /// (travel up to Min doesn't show), where the mapping first tops out
        /// for a reading at or past its top. NaN on a collapsed range.
        /// </summary>
        internal static double OutputMappingTravelOf(int min, int max, float[] curve, double outputPct)
        {
            if (double.IsNaN(outputPct) || curve == null || curve.Length == 0) return double.NaN;
            if (outputPct <= 0) return 0;
            // Every point lies on the curve, so it reaches the highest.
            double top = 0;
            foreach (float y in curve) top = Math.Max(top, Math.Min(100f, y));
            return OutputMappingTravelAt(min, max, curve, Math.Min(outputPct, top));
        }

        /// <summary>
        /// Travel (0..100) of an active pedal whose HID axis reads
        /// <paramref name="outputPct"/> (<see cref="OutputMappingTravelOf"/>).
        /// Only while the angle sensor alone drives its output — Sensor Output
        /// Ratio 0, the profile's or else the unit's — since a load cell share
        /// isn't travel. NaN otherwise, or for an axis with no role.
        /// </summary>
        internal static double PedalTravelPct(IMBoosterPedalConfig cfg, MBoosterDeviceController c, int axis, double outputPct)
        {
            float ratio = EffectiveSensorRatioPct(cfg, c.AxisRole(axis));
            if (ratio < 0 && c.OwnsSingletonRegisters(axis) && c.TryCalibDeviceForAxis(axis, out byte dev))
                ratio = c.OutputRegisterValue(dev, "mbooster-brake-angle-ratio");
            if (ratio != 0 || !ResolveOutputMapping(cfg, c, axis, out int min, out int max, out float[] curve))
                return double.NaN;
            return OutputMappingTravelOf(min, max, curve, outputPct);
        }

        // (0,0), the nodes, and the last node again: the points the
        // Catmull-Rom curve above runs through, padded so the end tangents
        // are flat — as MozaCurveEditor draws it.
        private static void CurvePoints(float[] xs, float[] ys, out double[] px, out double[] py)
        {
            int n = xs.Length;
            px = new double[n + 2];
            py = new double[n + 2];
            for (int k = 0; k < n; k++) { px[k + 1] = xs[k]; py[k + 1] = ys[k]; }
            px[n + 1] = xs[n - 1];
            py[n + 1] = ys[n - 1];
        }

        // Bezier control points of the segment px[i] → px[i + 1].
        private static void SegmentControls(double[] px, double[] py, int i, bool clampY,
            out double c1x, out double c1y, out double c2x, out double c2y)
        {
            int p0 = i == 0 ? 0 : i - 1;
            int p3 = i + 2 >= px.Length ? i + 1 : i + 2;
            c1x = px[i] + (px[i + 1] - px[p0]) / 6.0;
            c1y = py[i] + (py[i + 1] - py[p0]) / 6.0;
            c2x = px[i + 1] - (px[p3] - px[i]) / 6.0;
            c2y = py[i + 1] - (py[p3] - py[i]) / 6.0;
            if (!clampY) return;
            c1y = Math.Max(0, Math.Min(100, c1y));
            c2y = Math.Max(0, Math.Min(100, c2y));
        }

        // Un-dragged node X of the retired host-side output curve (CurveY
        // with CurveX null): 100/6 * k for k=1..6.
        internal static readonly float[] LegacyOutputCurveDefaultX =
            { 100f / 6f, 200f / 6f, 300f / 6f, 400f / 6f, 500f / 6f, 600f / 6f };

        /// <summary>
        /// Move one pedal's retired host-side output curve (CurveY/CurveX) onto
        /// the device curve (HardwareCurveY over Min..Max) and clear it. The
        /// host curve shaped the device's already range-mapped output, so the
        /// two compose: a leading run of nodes at 0 becomes the range start, the
        /// last node's X the range end (the host curve plateaued past it), and
        /// y1..y5 are the composed output at the five evenly spaced points. An
        /// unset Min/Max is taken as 0/100 and only written when it moves. A
        /// HardwareCurveY already set is what the device ran — it wins. True if
        /// anything changed.
        /// </summary>
        internal static bool MigrateLegacyOutputCurve(IMBoosterPedalConfig cfg)
        {
            if (cfg.CurveY == null && cfg.CurveX == null) return false;
            var ys = cfg.CurveY;
            var xs = cfg.CurveX;
            cfg.CurveY = null;
            cfg.CurveX = null;
            int n = MBoosterUiConstants.SimInputMappingNodeCount;
            if (ys == null || ys.Length != n) return true;
            if (cfg.HardwareCurveY != null && cfg.HardwareCurveY.Length == 5) return true;
            if (xs == null || xs.Length != n) xs = LegacyOutputCurveDefaultX;

            // Legacy curve domain: 0..100 across the device's own range.
            double start = 0;
            for (int k = 0; k < n && ys[k] <= 0; k++) start = xs[k];
            double end = Math.Max(start, xs[n - 1]);

            int m0 = cfg.Min >= 0 ? cfg.Min : 0;
            int m1 = cfg.Max >= 0 ? cfg.Max : 100;
            if (m1 <= m0) m1 = Math.Min(100, m0 + MBoosterUiConstants.OutputCurveMinRangePct);
            double span = m1 - m0;
            int newMin = (int)Math.Round(m0 + start / 100.0 * span);
            int newMax = (int)Math.Round(m0 + end / 100.0 * span);
            if (newMax - newMin < MBoosterUiConstants.OutputCurveMinRangePct)
            {
                newMax = Math.Min(100, newMin + MBoosterUiConstants.OutputCurveMinRangePct);
                newMin = newMax - MBoosterUiConstants.OutputCurveMinRangePct;
            }

            var curve = new float[5];
            for (int k = 1; k <= 5; k++)
            {
                double raw = newMin + k * (newMax - newMin) / 5.0;
                double u = span > 0 ? (raw - m0) / span * 100.0 : 100.0;
                double y = EvaluateCurveArbitraryX(xs, ys, u);
                curve[k - 1] = (float)Math.Round(Math.Max(0, Math.Min(100, y)));
            }
            cfg.HardwareCurveY = curve;
            if (cfg.Min >= 0 || newMin != 0) cfg.Min = newMin;
            if (cfg.Max >= 0 || newMax != 100) cfg.Max = newMax;
            return true;
        }

        /// <summary>
        /// The output mapping (curve, Min, Max) part by part: the profile's
        /// value where set, else what the unit reports
        /// (<paramref name="reported"/>: "min", "max", "y1".."y5" → value, -1
        /// unknown), else Linear 0–100.
        /// </summary>
        internal static void ResolveOutputMapping(IMBoosterPedalConfig? cfg, Func<string, int> reported,
            out int min, out int max, out float[] curve)
        {
            int r = reported("min");
            min = cfg != null && cfg.Min >= 0 ? cfg.Min : r >= 0 ? r : 0;
            r = reported("max");
            max = cfg != null && cfg.Max >= 0 ? cfg.Max : r >= 0 ? r : 100;
            var stored = cfg?.HardwareCurveY;
            if (stored != null && stored.Length == 5)
            {
                curve = (float[])stored.Clone();
                return;
            }
            curve = (float[])MBoosterUiConstants.LinearOutputCurve.Clone();
            for (int i = 0; i < 5; i++)
            {
                r = reported($"y{i + 1}");
                if (r >= 0) curve[i] = r;
            }
        }

        /// <summary>As above for one axis of <paramref name="c"/>, with the
        /// read-back of the unit its role writes to. False, and Linear 0–100,
        /// for an axis with no role.</summary>
        internal static bool ResolveOutputMapping(IMBoosterPedalConfig? cfg, MBoosterDeviceController c, int axis,
            out int min, out int max, out float[] curve)
        {
            string? prefix = c.RolePrefixForAxis(axis);
            bool haveDev = c.TryCalibDeviceForAxis(axis, out byte dev);
            ResolveOutputMapping(prefix == null ? null : cfg,
                f => prefix != null && haveDev ? c.OutputRegisterValue(dev, $"mbooster-{prefix}-{f}") : -1,
                out min, out max, out curve);
            return prefix != null;
        }

        /// <summary>Store the whole output mapping
        /// (<see cref="ResolveOutputMapping"/>), so no part of it is left to
        /// whatever the previous profile wrote.</summary>
        internal static void PinOutputMapping(IMBoosterPedalConfig cfg, Func<string, int> reported)
        {
            ResolveOutputMapping(cfg, reported, out int min, out int max, out float[] curve);
            cfg.Min = min;
            cfg.Max = max;
            cfg.HardwareCurveY = curve;
        }

        /// <summary>Some, not all, of the output mapping stored.</summary>
        internal static bool IsPartialOutputMapping(IMBoosterPedalConfig cfg)
        {
            int set = (cfg.Min >= 0 ? 1 : 0) + (cfg.Max >= 0 ? 1 : 0)
                    + (cfg.HardwareCurveY != null && cfg.HardwareCurveY.Length == 5 ? 1 : 0);
            return set > 0 && set < 3;
        }

        /// <summary>The unit has reported all seven output registers.</summary>
        internal static bool HasOutputReadBack(Func<string, int> reported)
        {
            if (reported("min") < 0 || reported("max") < 0) return false;
            for (int i = 1; i <= 5; i++)
                if (reported($"y{i}") < 0) return false;
            return true;
        }

        // Default/un-dragged shape of the Pedal Feel curve's 6 Y nodes
        // (mbooster-brake-feelcurve-1..6, cmdId 0xAB selectors 0x08-0x0D),
        // as a fraction (0-1) of the way from Deadzone to Max Force —
        // REVISED to evenly-spaced sevenths (k/7 for k=1..6). Sevenths are
        // what "evenly spaced" means here: these 6 are the interior points
        // of an 8-point graph whose two ends are fixed and undraggable —
        // (0,0) = Deadzone (0x07) and (100,100) = Max Force (0x0E). A "Deadzone
        // slider does nothing" report prompted 4 fresh sweeps
        // (clutch-0-8kg-deadzone-sweep.pcapng, clutch-4-20kg-maxforce-sweep
        // .pcapng, throttle-0-6kg-deadzone-sweep.pcapng, throttle-4-20kg-
        // maxforce-sweep.pcapng): (value - deadzone) / (maxForce - deadzone)
        // landed within ~0.005 of k/7 at every sweep point on both roles,
        // while the previous asymmetric constants below were off by up to
        // 1.7kg — enough to visibly distort the curve on every Deadzone/Max
        // Force edit. Those constants were originally measured off a single
        // Brake unit's un-dragged curve (max-force-24-75-128-166-200.pcapng
        // / deadzone-0-5-11-14.pcapng) and assumed to be the factory Linear
        // default; that unit almost certainly already carried a non-default
        // curve from earlier testing, not evidence of a genuinely
        // non-uniform default shape. Previous (WRONG) measured values, kept
        // for history: { 0.08049, 0.19495, 0.44245, 0.72433, 0.90040,
        // 0.97910 }. See docs/protocol/devices/mbooster.md "Pedal Feel" and
        // bug bundles 5VR5AQ8Y / mBooster-deadzone-no-effect.
        internal static readonly double[] FeelCurveFractions =
            { 1.0 / 7, 2.0 / 7, 3.0 / 7, 4.0 / 7, 5.0 / 7, 6.0 / 7 };

        /// <summary>
        /// The 6 Y points of the Pedal Feel curve, in kg, ready to write to
        /// <c>mbooster-brake-feelcurve-1..6</c> — see
        /// <see cref="MBoosterDeviceController.PushFeelCurveResync"/>. Each
        /// node in <paramref name="inputCurve"/> is a percentage (0-100) of
        /// the Deadzone-Max Force span; falls back to
        /// <see cref="FeelCurveFractions"/> (the Linear default) for any
        /// node the user hasn't customized (null or wrong-length array).
        /// </summary>
        internal static double[] ComputeFeelCurveY(double deadzoneKg, double maxForceKg, float[]? inputCurve = null)
        {
            double range = maxForceKg - deadzoneKg;
            int n = FeelCurveFractions.Length;
            bool haveCurve = inputCurve != null && inputCurve.Length == n;
            var result = new double[n];
            for (int i = 0; i < n; i++)
            {
                double frac01 = haveCurve ? inputCurve![i] / 100.0 : FeelCurveFractions[i];
                result[i] = deadzoneKg + frac01 * range;
            }
            return result;
        }

        /// <summary>
        /// The Pedal Feel graph's last point in kg (selector 0x0E) —
        /// <paramref name="endPct"/> of the Deadzone-Max Force span, Max
        /// Force itself when unset (&lt; 0).
        /// </summary>
        internal static double ComputeFeelCurveEndY(double deadzoneKg, double maxForceKg, float endPct)
            => endPct >= 0 ? deadzoneKg + endPct / 100.0 * (maxForceKg - deadzoneKg) : maxForceKg;

        /// <summary>
        /// The 6 X points of the Pedal Feel curve, in kg, ready to write to
        /// <c>mbooster-brake-feelcurve-x-1..6</c>. UNLIKE the Y nodes above,
        /// X is NOT relative to the pedal's own Deadzone-Max Force span —
        /// the same 4 sweeps documented on <see cref="FeelCurveFractions"/>
        /// showed the X selectors (0xAB 0x01-0x06) sent bit-for-bit
        /// identical values across an ENTIRE Deadzone sweep and an entire
        /// Max Force sweep, on both Throttle and Clutch, landing within
        /// ~0.15kg of k/7 * 200 — the fixed 0-200kg full-scale every other
        /// Pedal Feel field shares (see
        /// <see cref="MozaMBoosterProtocol.EncodeThresholdKg"/>) —
        /// regardless of that pedal's actual configured Deadzone/Max Force.
        /// Each node in <paramref name="inputCurve"/> is a percentage
        /// (0-100) of that same fixed 0-200kg scale (NOT of Deadzone-Max
        /// Force, unlike Y's <paramref name="inputCurve"/> above).
        /// </summary>
        internal static double[] ComputeFeelCurveX(float[]? inputCurve = null)
        {
            int n = FeelCurveFractions.Length;
            bool haveCurve = inputCurve != null && inputCurve.Length == n;
            var result = new double[n];
            for (int i = 0; i < n; i++)
            {
                double frac01 = haveCurve ? inputCurve![i] / 100.0 : FeelCurveFractions[i];
                result[i] = frac01 * 200.0;
            }
            return result;
        }

        /// <summary>Whether the profile sets any part of the 8-value feel curve
        /// family (Deadzone, Max Force, nodes, last point). Without one, a push
        /// would write defaults over the unit's own values.</summary>
        internal static bool IsFeelCurveSet(IMBoosterPedalConfig cfg) =>
            cfg.DeadzoneKg >= 0 || cfg.MaxForceKg >= 0
            || (cfg.InputCurveY != null && cfg.InputCurveY.Length == MBoosterUiConstants.PedalFeelNodeCount)
            || (cfg.InputCurveX != null && cfg.InputCurveX.Length == MBoosterUiConstants.PedalFeelNodeCount)
            || cfg.InputCurveEndY >= 0;

        /// <summary>Sensor Output Ratio the pedal runs with: angle only (0) for a
        /// clutch on Automatic bite point — with load cell in the mix its output
        /// would dip after the force peak and the bite point it's placed by would
        /// follow the curve — else the stored value (-1 unset).</summary>
        internal static float EffectiveSensorRatioPct(IMBoosterPedalConfig cfg, MBoosterRole role) =>
            role == MBoosterRole.Clutch && cfg.AutoBiteFeel?.Enabled == true ? 0f : cfg.SensorOutputRatioPct;

        /// <summary>
        /// Automatic deadzone's Sim Input Mapping start (Min, whole %): the
        /// output as the pedal leaves the Pedal Feel deadzone. The pedal hasn't
        /// moved yet, so the angle sensor still reads 0 and only the load cell's
        /// share of the blend has risen — Deadzone over Max Threshold (the load
        /// cell's 100%), capped at full.
        /// </summary>
        internal static int AutoDeadzoneStartPct(double sensorRatioPct, double deadzoneKg, double maxThresholdKg)
        {
            if (sensorRatioPct <= 0 || deadzoneKg <= 0) return 0;
            double loadCell01 = maxThresholdKg > 0 ? Math.Min(1.0, deadzoneKg / maxThresholdKg) : 1.0;
            return (int)Math.Round(Math.Min(100.0, sensorRatioPct) * loadCell01, MidpointRounding.AwayFromZero);
        }

        /// <summary>
        /// Fallback pairing for <see cref="OnHidAxisUpdate"/> when the HID
        /// identity doesn't exactly match a known CDC identity. Per
        /// docs/protocol/devices/mbooster.md "HID identity reconciliation",
        /// the two instance IDs come from different USB interfaces of the
        /// same composite device and share every segment except the trailing
        /// interface-index one (e.g. CDC <c>a&amp;399b951f&amp;0&amp;0000</c> vs
        /// HID <c>a&amp;399b951f&amp;0&amp;0002</c>) — strip that last
        /// "&amp;NNNN" segment from both sides and match on what remains.
        /// Must be called with <see cref="_lock"/> already held.
        /// </summary>
        private MBoosterDeviceController? FindByInstancePrefixLocked(string hidIdentity)
        {
            string prefix = InstancePrefix(hidIdentity);
            if (prefix.Length == 0) return null;
            foreach (var kvp in _byIdentity)
            {
                if (string.Equals(InstancePrefix(kvp.Key), prefix, StringComparison.OrdinalIgnoreCase))
                {
                    LogPrefixPairingOnce(hidIdentity, kvp.Key);
                    return kvp.Value;
                }
            }
            return null;
        }

        /// <summary>
        /// Pair a HID axis stream to its CDC lane by Windows Container ID — the
        /// robust path when the two interfaces of one physical device get
        /// unrelated instance IDs (so exact + prefix both fail), which the
        /// real-hardware finding in docs/protocol/devices/mbooster.md shows is
        /// the norm. The Container ID is identical across all interfaces of one
        /// composite device. Must be called with <see cref="_lock"/> held.
        /// Returns null when the HID side reported no Container ID (older
        /// drivers / Wine) so the caller falls through to the other rungs.
        /// </summary>
        private MBoosterDeviceController? FindByContainerIdLocked(string containerId)
        {
            if (string.IsNullOrEmpty(containerId)) return null;
            foreach (var kvp in _byIdentity)
            {
                var c = kvp.Value;
                if (!string.IsNullOrEmpty(c.ContainerId) &&
                    string.Equals(c.ContainerId, containerId, StringComparison.OrdinalIgnoreCase))
                {
                    LogContainerPairingOnce(containerId, c.Identity);
                    return c;
                }
            }
            return null;
        }

        private readonly HashSet<string> _containerPairingsLogged =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private void LogContainerPairingOnce(string containerId, string cdcIdentity)
        {
            bool isNew;
            lock (_containerPairingsLogged)
                isNew = _containerPairingsLogged.Add(containerId);
            if (isNew)
            {
                MozaLog.Info(
                    $"[AZOM/mBooster] Paired HID axis to CDC device " +
                    $"'{MBoosterDeviceController.ShortIdentity(cdcIdentity)}' via Container ID " +
                    $"'{containerId}' (exact identity match failed — the expected multi-lane path).");
            }
        }

        private static string InstancePrefix(string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            int lastAmp = id.LastIndexOf('&');
            return lastAmp > 0 ? id.Substring(0, lastAmp) : "";
        }

        private readonly HashSet<string> _prefixPairingsLogged =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private void LogPrefixPairingOnce(string hidIdentity, string cdcIdentity)
        {
            bool isNew;
            lock (_prefixPairingsLogged)
                isNew = _prefixPairingsLogged.Add(hidIdentity);
            if (isNew)
            {
                MozaLog.Info(
                    $"[AZOM/mBooster] Paired HID axis identity '{hidIdentity}' to CDC device " +
                    $"'{MBoosterDeviceController.ShortIdentity(cdcIdentity)}' via instance-prefix fallback " +
                    "(exact identity match failed — see docs/protocol/devices/mbooster.md).");
            }
        }

        private readonly HashSet<string> _singleDeviceFallbacksLogged =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private void LogSingleDeviceFallbackOnceLocked(string hidIdentity, string cdcIdentity)
        {
            bool isNew;
            lock (_singleDeviceFallbacksLogged)
                isNew = _singleDeviceFallbacksLogged.Add(hidIdentity);
            if (isNew)
            {
                MozaLog.Info(
                    $"[AZOM/mBooster] Paired HID axis identity '{hidIdentity}' to CDC device " +
                    $"'{MBoosterDeviceController.ShortIdentity(cdcIdentity)}' via single-device fallback " +
                    "(exact and prefix identity matches both failed, but only one mBooster is registered " +
                    "so there's no ambiguity — see docs/protocol/devices/mbooster.md).");
            }
        }

        private readonly HashSet<string> _unmatchedHidLogged =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// One-time-per-identity Warn (so it's visible in SimHub's regular
        /// log, not just the support bundle) when a HID axis identity
        /// matches no known CDC device by either exact or prefix match.
        /// Logs full, untruncated identities — needed to actually diagnose
        /// the HID/CDC reconciliation gap rather than guess at it again.
        /// Must be called with <see cref="_lock"/> already held.
        /// </summary>
        private void LogUnmatchedHidIdentityOnceLocked(string hidIdentity)
        {
            bool isNew;
            lock (_unmatchedHidLogged)
                isNew = _unmatchedHidLogged.Add(hidIdentity);
            if (!isNew) return;
            string known = _byIdentity.Count == 0 ? "(none)" : string.Join(", ", _byIdentity.Keys);
            MozaLog.Warn(
                $"[AZOM/mBooster] HID axis identity '{hidIdentity}' matched no known CDC device " +
                $"(known CDC identities: [{known}]) — position will not update for this device. " +
                "See docs/protocol/devices/mbooster.md \"HID identity reconciliation\".");
        }

        /// <summary>
        /// Walk all devices in enumeration order and assign each device's
        /// position to the matching <c>MozaData</c> field if its role is set.
        /// First-wins on collision (later devices with the same role are
        /// ignored). Devices with Role=Disabled contribute nothing. Axes the
        /// "PD Linked" diagnostic reports as having no pedal are skipped —
        /// the HID exposes 3 axes regardless of how many pedals are wired,
        /// and a phantom axis's role claim would otherwise first-wins a real
        /// pedal's role with a frozen 0 position.
        /// </summary>
        /// <param name="updated">The lane whose axis just moved; its
        /// <paramref name="updatedSettings"/> were already fetched.</param>
        private void MergePositions(MBoosterDeviceController updated, MBoosterDeviceSettings? updatedSettings)
        {
            bool throttleSet = false, brakeSet = false, clutchSet = false;
            // First-wins iteration over the copy-on-write snapshot (runs per HID
            // report; the list itself only changes on the 5 s reconnect tick). Each
            // lane hosts up to 3 pedal axes; every axis routes independently by role.
            var order = _orderSnapshot;
            {
                for (int i = 0; i < order.Length; i++)
                {
                    var c = order[i];
                    // Routed lanes never merge: their positions already ARRIVE
                    // as MozaData.{Throttle,Brake,Clutch}Position via the base
                    // HID path — merging the mirrored copies back would just
                    // echo (or, before the mirror ticks, zero) the real values.
                    if (c.IsRouted) continue;
                    var s = ReferenceEquals(c, updated) ? updatedSettings : c.CurrentSettings;
                    int rawAxisCount = c.AxisSlotCount;

                    for (int a = 0; a < rawAxisCount; a++)
                    {
                        if (!c.IsAxisConnected(a)) continue;
                        var role = c.AxisRole(a, s);
                        if (role == MBoosterRole.Disabled) continue;
                        // MozaData position fields are int (0..100, the same scale
                        // the existing HID reader writes). Round explicitly.
                        double pct = c.LastAxisPositions[a] * 100.0;
                        int tenths = (int)Math.Round(Math.Min(100.0, Math.Max(0.0, pct)) * 10.0);
                        int v100 = (int)Math.Round(pct);
                        if (v100 < 0) v100 = 0; if (v100 > 100) v100 = 100;
                        switch (role)
                        {
                            case MBoosterRole.Throttle:
                                if (!throttleSet)
                                {
                                    _data.ThrottleHidTenths = tenths;
                                    _data.ThrottlePosition = v100;
                                    throttleSet = true;
                                    if (v100 > _maxThrottleSeen) _maxThrottleSeen = v100;
                                }
                                else { LogCollisionOnce("throttle", c.Identity); }
                                break;
                            case MBoosterRole.Brake:
                                if (!brakeSet)
                                {
                                    _data.BrakeHidTenths = tenths;
                                    _data.BrakePosition = v100;
                                    brakeSet = true;
                                    if (v100 > _maxBrakeSeen) _maxBrakeSeen = v100;
                                }
                                else { LogCollisionOnce("brake", c.Identity); }
                                break;
                            case MBoosterRole.Clutch:
                                if (!clutchSet)
                                {
                                    _data.ClutchHidTenths = tenths;
                                    _data.ClutchPosition = v100;
                                    clutchSet = true;
                                    if (v100 > _maxClutchSeen) _maxClutchSeen = v100;
                                }
                                else { LogCollisionOnce("clutch", c.Identity); }
                                break;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Role for one axis of a lane. An explicit per-axis override
        /// (<see cref="MBoosterDeviceSettings.AxisRoles"/>, set by the UI when
        /// the user remaps) always wins. Otherwise: a single-axis device uses
        /// the legacy <see cref="MBoosterDeviceSettings.Role"/> (exact backward
        /// compat); axis 0 of a grown-but-not-yet-remapped chain ALSO honors an
        /// already-explicit Role rather than the position default, so a pedal
        /// the user set to Brake while solo doesn't silently become "Throttle"
        /// the moment a second pedal gets chained onto the same lane. Any other
        /// axis (or axis 0 with Role still at its Disabled default) falls back
        /// to axis order: [Throttle, Brake, Clutch]. That order is the standard
        /// Moza pedal usage convention — real hardware (support bundle
        /// 2026-07-07) exposes the chain's pedals as GenericDesktop axes
        /// Rx(0x33)/Ry(0x34)/Rz(0x35), which ascending-sorted give index 0/1/2,
        /// and Moza maps Rx→throttle, Ry→brake, Rz→clutch (see
        /// MozaHidClass.Pedals). The user remaps via the UI if a given unit's
        /// wiring differs. Null settings (lane not ready, see
        /// <see cref="MBoosterDeviceController.SettingsReady"/>) is Disabled.
        /// </summary>
        internal static MBoosterRole ResolveAxisRole(MBoosterDeviceSettings? s, int axisIndex, int axisCount)
        {
            if (s == null) return MBoosterRole.Disabled;
            var roles = s.AxisRoles;
            if (roles != null && axisIndex >= 0 && axisIndex < roles.Length)
                return roles[axisIndex];
            if (axisCount <= 1)
                return s?.Role ?? MBoosterRole.Disabled;
            // Axis 0 IS the legacy Role field's slot for a single-axis device
            // (see the axisCount<=1 branch above) — if the chain then grows to
            // a multi-pedal lane before AxisRoles is ever explicitly seeded,
            // honor whatever the user already set there instead of silently
            // reverting axis 0 to the position-based Throttle default below.
            // Losing an explicitly-set Brake there used to hide the brake-only
            // Sensor Output Ratio/Max Threshold sliders (and mis-route
            // calibration writes) for a pedal the user never touched.
            var legacy = s?.Role ?? MBoosterRole.Disabled;
            if (axisIndex == 0 && legacy != MBoosterRole.Disabled)
                return legacy;
            return PositionalRole(axisIndex, legacy);
        }

        /// <summary>
        /// The role the profile itself sets for an axis — the same fields
        /// <see cref="ResolveAxisRole"/> reads, minus its axis-order default.
        /// False when the profile holds no role there, so a default never
        /// overrides a role set on the device (e.g. from Pit House).
        /// </summary>
        internal static bool TryExplicitAxisRole(MBoosterDeviceSettings? s, int axisIndex, int axisCount, out MBoosterRole role)
        {
            role = MBoosterRole.Disabled;
            if (s == null) return false;
            var roles = s.AxisRoles;
            if (roles != null && axisIndex >= 0 && axisIndex < roles.Length) role = roles[axisIndex];
            else if (axisCount <= 1 || axisIndex == 0) role = s.Role;
            return role != MBoosterRole.Disabled;
        }

        // Axis order → role, the standard Moza pedal convention: Rx(0x33) =
        // Throttle, Ry(0x34) = Brake, Rz(0x35) = Clutch.
        private static readonly MBoosterRole[] PositionalRoles =
            { MBoosterRole.Throttle, MBoosterRole.Brake, MBoosterRole.Clutch };

        /// <summary>
        /// The positional default for an axis, EXCLUDING whatever role axis 0
        /// already took from the legacy <see cref="MBoosterDeviceSettings.Role"/>
        /// field (<see cref="MBoosterRole.Disabled"/> = nothing claimed, plain
        /// axis order).
        ///
        /// Without the exclusion, a lane that grew from one pedal to several
        /// while Role said "Brake" handed BOTH axis 0 (honoring Role, above)
        /// and axis 1 (positional default) the Brake role. A DEFAULT must never
        /// put two pedals on one role (a user may, as in Pit House) — it
        /// broke both halves of the pedal pipeline: the second pedal's position
        /// was dropped as a collision (see LogCollisionOnce), and because
        /// MBoosterEffectWorker.TargetDevice addresses frames by ROLE, both
        /// pedals' effect streams were sent to the SAME motor — one pedal
        /// playing the other's effects while the other stayed silent.
        /// </summary>
        private static MBoosterRole PositionalRole(int axisIndex, MBoosterRole claimedByAxis0)
        {
            if (axisIndex < 0 || axisIndex >= PositionalRoles.Length) return MBoosterRole.Disabled;
            var positional = PositionalRoles[axisIndex];
            if (claimedByAxis0 == MBoosterRole.Disabled || positional != claimedByAxis0)
                return positional;
            // This axis's positional role is the one axis 0 just took from the
            // legacy Role field, so the two SWAP: this axis inherits axis 0's
            // own positional role (Throttle) instead. A swap keeps the lane a
            // permutation — every role on exactly one pedal — while leaving
            // every non-colliding axis on its documented positional default.
            return PositionalRoles[0];
        }

        /// <summary>
        /// The full per-pedal config object for one axis of a lane, creating a
        /// missing chained-pedal entry on demand: the master's flat fields for
        /// axis 0, else <see cref="MBoosterDeviceSettings.Pedals"/>[axis].
        /// A lane whose SOLE connected pedal is this (non-zero) axis with no
        /// per-pedal entry gets the flat fields instead (and never creates the
        /// entry) — that's where the config landed while the UI still showed the
        /// axis-0 row, and creating an empty entry here would orphan it. See
        /// <see cref="MBoosterDeviceController.SoleConnectedAxis"/>.
        /// </summary>
        internal static IMBoosterPedalConfig? GetOrCreatePedalConfig(
            MBoosterDeviceSettings? s, int axisIndex, int soleConnectedAxis)
        {
            if (s == null) return null;
            if (axisIndex <= 0) return s;
            if (!s.Pedals.TryGetValue(axisIndex, out var p))
            {
                if (soleConnectedAxis == axisIndex) return s;
                // Copy-on-write: publish a NEW dictionary via atomic reference
                // swap rather than mutating in place, so the 50 Hz effect worker
                // threads reading s.Pedals never see a dictionary mid-resize.
                p = new MBoosterPedalSettings();
                s.Pedals = new Dictionary<int, MBoosterPedalSettings>(s.Pedals) { [axisIndex] = p };
            }
            return p;
        }

        /// <summary>
        /// Same resolution as <see cref="GetOrCreatePedalConfig"/> but WITHOUT
        /// creating a missing chained-pedal entry — for read-only callers
        /// (control seeding, import previews) so merely looking at a pedal never
        /// persists an empty entry. Null when that pedal has no config yet.
        /// </summary>
        internal static IMBoosterPedalConfig? PeekPedalConfig(
            MBoosterDeviceSettings? s, int axisIndex, int soleConnectedAxis)
        {
            if (s == null) return null;
            if (axisIndex <= 0) return s;
            if (s.Pedals.TryGetValue(axisIndex, out var p)) return p;
            return soleConnectedAxis == axisIndex ? s : null;
        }

        private void LogCollisionOnce(string role, string identity)
        {
            string key = role + ":" + identity;
            bool isNew;
            lock (_collisionsLogged)
                isNew = _collisionsLogged.Add(key);
            if (isNew)
            {
                MozaLog.Warn(
                    $"[AZOM/mBooster] Role collision: {MBoosterDeviceController.ShortIdentity(identity)} " +
                    $"is configured as '{role}' but another mBooster already claimed that role — its position will be ignored.");
            }
        }

        /// <summary>Lookup a controller by identity (e.g. for UI selection).</summary>
        public MBoosterDeviceController? FindByIdentity(string identity)
        {
            if (string.IsNullOrEmpty(identity)) return null;
            lock (_lock)
            {
                _byIdentity.TryGetValue(identity, out var c);
                return c;
            }
        }

        /// <summary>
        /// Close and drop every USB lane, the same as their ports vanishing. Not
        /// terminal: the next <see cref="Refresh"/> rediscovers them. Routed lanes
        /// stay — they hold no port, and their owner's pipe is closed separately.
        /// </summary>
        public void ReleaseUsbLanes()
        {
            List<MBoosterDeviceController> removed;
            lock (_lock)
            {
                removed = _order.Where(c => !c.IsRouted).ToList();
                if (removed.Count == 0) return;
                foreach (var c in removed)
                {
                    _byIdentity.Remove(c.Identity);
                    _order.Remove(c);
                }
                _orderSnapshot = _order.ToArray();
                Volatile.Write(ref _controllerCount, _order.Count);
                ClearHidPairingsLocked();
            }
            foreach (var c in removed)
            {
                MozaLog.Info($"[AZOM/mBooster] Released {MBoosterDeviceController.ShortIdentity(c.Identity)} on {c.PortName}");
                try { c.Dispose(); } catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] Dispose: {ex.Message}"); }
                try { CalibrationRunnerOrNull?.OnDeviceRemoved(c); } catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] runner OnDeviceRemoved: {ex.Message}"); }
            }
        }

        /// <summary>
        /// Suspend or resume the effects of every routed lane. Suspending queues the
        /// disable frames and restores Brake Fade, so nothing stays latched when the
        /// owner's pipe is closed on purpose.
        /// </summary>
        public void SetRoutedEffectsSuspended(bool on)
        {
            MBoosterDeviceController[] routed;
            lock (_lock) routed = _order.Where(c => c.IsRouted).ToArray();
            foreach (var c in routed) c.SetEffectsSuspended(on);
        }

        public void Dispose()
        {
            MBoosterCalibrationRunner? runner;
            lock (_calibrationRunnerLock) { runner = _calibrationRunner; _calibrationRunner = null; }
            try { runner?.Dispose(); } catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] runner Dispose: {ex.Message}"); }

            List<MBoosterDeviceController> all;
            lock (_lock)
            {
                all = _order.ToList();
                _order.Clear();
                _orderSnapshot = System.Array.Empty<MBoosterDeviceController>();
                _byIdentity.Clear();
                ClearHidPairingsLocked();
            }
            foreach (var c in all)
            {
                try { c.Dispose(); } catch (Exception ex) { MozaLog.Debug($"[AZOM/mBooster] Dispose {c.Identity}: {ex.Message}"); }
            }
        }
    }
}
