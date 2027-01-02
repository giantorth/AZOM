using System;
using System.Text;
using Azom.Diagnostics;
using Azom.Protocol;

namespace Azom.Devices.PedalHaptics
{
    /// <summary>
    /// One S12 pedal vibration unit. Two lanes, same as the mBooster:
    ///
    /// <list type="bullet">
    /// <item>USB — plugged straight into the PC on its own CDC port
    /// (PID <c>0x002F</c>), addressed <c>0x12</c>. A pedal set wired into the
    /// unit answers as dev <c>0x19</c> on this pipe (<see cref="RelayedPedalsLane"/>).</item>
    /// <item>ROUTED — reached through a wheelbase/hub pipe, so frames ride that
    /// connection using the extended envelope (<c>0x1F</c> + extended id
    /// <c>0x1E</c>) and the pipe's lifecycle stays with its owning manager.</item>
    /// </list>
    ///
    /// Simpler than <see cref="MBooster.MBoosterDeviceController"/> in one
    /// important way: the three motors are selected by a payload field, not by
    /// three different bus device ids, so there is no chain topology to resolve
    /// and no role→device-id map.
    ///
    /// Protocol reference: <c>docs/protocol/devices/pedal-haptics.md</c>.
    /// </summary>
    internal sealed class PedalHapticsDeviceController : IPeripheralLane
    {
        /// <summary>
        /// Slot used for the presence query. Any slot would do — the query is
        /// asking whether the device speaks this protocol at all, not what that
        /// slot is doing.
        /// </summary>
        private const byte ProbeSlot = (byte)PedalHapticsEffectSlot.TractionControl;

        private readonly MozaSerialConnection _connection;
        private readonly bool _ownsConnection;
        private readonly Func<bool> _isShuttingDown;
        private readonly PedalHapticsEffectScheduler _effects;
        // USB lane only: pedals wired into this unit, relayed on its pipe.
        private readonly RelayedPedalsLane? _relayedPedals;

        private int _detected;      // 0/1, latched on the first vibration reply
        private int _probeAttempts;
        private bool _disposed;

        /// <summary>Stable key for this unit — the USB instance id, or a port label for a routed lane.</summary>
        public string Identity { get; }

        /// <summary>Port name for a USB lane; the owner's port label for a routed one.</summary>
        public string PortName { get; private set; }

        /// <summary>Which envelope this lane's frames use.</summary>
        public PedalHapticsAddressing Addressing { get; }

        /// <summary>True when the unit has answered a vibration query at least once.</summary>
        public bool Detected => System.Threading.Volatile.Read(ref _detected) != 0;

        /// <summary>True for a lane sharing a wheelbase/hub pipe rather than owning a CDC port.</summary>
        public bool IsRouted => !_ownsConnection;

        /// <summary>The PID this lane's USB port enumerated as. Null on a routed lane.</summary>
        public string? DiscoveredPid => _ownsConnection ? _connection.DiscoveredPid : null;

        /// <summary>Pedals relayed on this unit's own pipe. Null on a routed lane.</summary>
        public RelayedPedalsLane? RelayedPedals => _relayedPedals;

        /// <summary>Raised the first time the unit answers a vibration query.</summary>
        public event Action<PedalHapticsDeviceController>? DetectedRisingEdge;

        /// <summary>ROUTED lane: shares the wheelbase/hub connection that already owns the pipe.</summary>
        internal PedalHapticsDeviceController(
            string identity,
            MozaSerialConnection sharedConnection,
            string portLabel,
            Func<bool>? isShuttingDown)
        {
            Identity = identity ?? throw new ArgumentNullException(nameof(identity));
            _connection = sharedConnection ?? throw new ArgumentNullException(nameof(sharedConnection));
            PortName = portLabel ?? string.Empty;
            Addressing = PedalHapticsAddressing.Extended;
            _ownsConnection = false;
            _isShuttingDown = isShuttingDown ?? (() => false);

            _connection.MessageReceived += OnConnectionMessage;
            _effects = new PedalHapticsEffectScheduler(this, _isShuttingDown);
        }

        /// <summary>USB lane: owns its own CDC connection, selected by PID.</summary>
        internal PedalHapticsDeviceController(
            string identity,
            string portName,
            Func<bool>? isShuttingDown,
            Func<MozaSerialConnection, RelayedPedalsLane?>? relayedPedalsFactory = null)
        {
            Identity = identity ?? throw new ArgumentNullException(nameof(identity));
            PortName = portName ?? throw new ArgumentNullException(nameof(portName));
            Addressing = PedalHapticsAddressing.UsbDirect;
            _ownsConnection = true;
            _isShuttingDown = isShuttingDown ?? (() => false);

            _connection = new MozaSerialConnection(
                pidFilter: MozaUsbIds.IsPedalHapticsPid,
                probeTarget: MozaProbeTarget.PedalHaptics,
                // Registry-driven like every other peripheral lane: the port is
                // already classified by PID, so this must never scan.
                disableProbeFallback: () => true)
            {
                CaptureLabel = "pedal-haptics",
                LastPortName = portName,
            };
            _connection.MessageReceived += OnConnectionMessage;
            _effects = new PedalHapticsEffectScheduler(this, _isShuttingDown);
            _relayedPedals = relayedPedalsFactory?.Invoke(_connection);
        }

        public bool IsConnected => _connection.IsConnected;

        /// <summary>The pipe this lane talks on: its own CDC port, or the owner's for a routed lane.</summary>
        public MozaSerialConnection Connection => _connection;

        /// <summary>Probe for pedals relayed on this unit's pipe. No-op on a routed lane.</summary>
        public void PollRelayedPedals() => _relayedPedals?.Poll();

        /// <summary>Retransmit the relayed pedals' tracked reads on this pipe.</summary>
        public void TickRelayedPedalsRetransmits() => _relayedPedals?.TickRetransmits();

        /// <summary>True when this lane is bound to <paramref name="connection"/>. A routed lane
        /// borrows its owner's pipe, so if the owner ever swaps in a fresh connection object the
        /// lane is stranded on a dead one and has to be rebuilt.</summary>
        public bool SharesConnection(MozaSerialConnection connection)
            => ReferenceEquals(_connection, connection);

        /// <summary>Open the USB lane and start effect output. Routed lanes use <see cref="StartEffects"/>.</summary>
        public bool TryConnect()
        {
            if (!_ownsConnection) return _connection.IsConnected;
            if (_connection.IsConnected) return true;
            if (!_connection.Connect()) return false;

            PortName = _connection.LastPortName ?? PortName;
            StartEffects();
            SendPresenceProbe();
            return true;
        }

        /// <summary>Hand the effect state to the pipe's write loop — the registry calls this for a routed lane.</summary>
        public void StartEffects()
        {
            if (!_disposed) _connection.AddPacedSource(_effects);
        }

        /// <summary>
        /// Ask the unit whether one slot is enabled. Any well-formed
        /// answer proves it speaks the vibration protocol, which is what
        /// detection is really asking; the reported state itself is ignored.
        /// </summary>
        public void SendPresenceProbe()
        {
            System.Threading.Interlocked.Increment(ref _probeAttempts);
            SendOneShot(MozaPedalHapticsProtocol.BuildQueryFrame(
                Addressing, (byte)PedalHapticsPedal.Brake, ProbeSlot));
        }

        /// <summary>How many presence queries this lane has sent. Lets the registry back
        /// off a speculative routed lane that is never going to answer.</summary>
        public int ProbeAttempts => System.Threading.Volatile.Read(ref _probeAttempts);

        /// <summary>
        /// Queue an effect frame on the FIFO. Live effect output does not come
        /// through here — the write loop pulls it from <see cref="PedalHapticsEffectScheduler"/>;
        /// this is only for the final disables once that source is stopped.
        /// </summary>
        public void SendFrame(byte[] frame)
        {
            // Gated on Detected, not just Connected: a routed lane is registered
            // speculatively on every base pipe, and a base with no S12 attached
            // must never be written effect frames.
            if (frame == null || !Detected || !_connection.IsConnected) return;
            _connection.Send(frame);
        }

        /// <summary>Send a frame that must go out regardless of detection state — the presence probe.</summary>
        public void SendOneShot(byte[] frame)
        {
            if (frame == null || !_connection.IsConnected) return;
            _connection.Send(frame);
        }

        /// <summary>Publish one pedal channel's latest ShakeIt output to the effect scheduler.</summary>
        public void PostChannel(int pedalIndex, int channel, double gain01, double freqHz)
            => _effects.PostChannel(pedalIndex, channel, gain01, freqHz);

        /// <summary>Publish one slot's latest level from the plugin's S12 tab.</summary>
        public void PostSlot(int pedalIndex, int slot, double gain01, double freqOrPosition)
            => _effects.PostSlot(pedalIndex, slot, gain01, freqOrPosition);

        /// <summary>Queue one firmware-timed burst on a timed slot.</summary>
        public void PostBurst(int pedalIndex, int slot, double gain01, double freqHz, int durationMs)
            => _effects.PostBurst(pedalIndex, slot, gain01, freqHz, durationMs);

        /// <summary>Drop one pedal to silent (that device's provider Stop path).</summary>
        public void ClearPedal(int pedalIndex) => _effects.ClearPedal(pedalIndex);

        private void OnConnectionMessage(byte[] data)
        {
            if (data == null || data.Length < 3) return;

            // Inbound frames are already de-framed by the read path: data[0] is
            // the group, data[1] the address.
            if (!MozaPedalHapticsProtocol.IsVibrationResponse(data, data.Length, Addressing))
                return;

            if (System.Threading.Interlocked.Exchange(ref _detected, 1) == 0)
            {
                MozaLog.Info($"[AZOM] Pedal-haptics unit detected on {PortName}"
                    + (IsRouted ? " (routed)" : $" (USB, PID {DiscoveredPid ?? "unknown"})"));
                try { DetectedRisingEdge?.Invoke(this); }
                catch (Exception ex) { MozaLog.Debug($"[AZOM] Pedal-haptics detect handler failed: {ex.Message}"); }
            }

            LogQueryReply(data);
        }

        /// <summary>
        /// Surface a query reply at debug level. Worth having: it reports the
        /// unit's own view of a slot — enabled, remaining time, frequency,
        /// strength — which is the only read-back the protocol offers, and the
        /// quickest way to see whether a frame was accepted.
        ///
        /// It reports software effect state, not measured vibration, so it
        /// cannot confirm a motor actually moved.
        /// </summary>
        private void LogQueryReply(byte[] data)
        {
            if (!MozaPedalHapticsProtocol.TryParseQueryResponse(
                    data, data.Length, Addressing,
                    out byte pedal, out byte slot, out bool enabled,
                    out ushort remainingMs, out ushort freq, out ushort strength))
                return;

            MozaLog.DebugIfChanged("pedal-haptics-query",
                $"[AZOM] Pedal-haptics {MozaPedalHapticsProtocol.PedalName(pedal)} slot {slot}: "
                + $"{(enabled ? "on" : "off")}, {remainingMs} ms left, {freq} Hz, "
                + $"strength {strength}");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            // Detach first so the write loop stops pulling, then queue the disables;
            // both must happen before the pipe goes.
            _connection.RemovePacedSource(_effects);
            try { _effects.Stop(); } catch { /* shutting down */ }

            _connection.MessageReceived -= OnConnectionMessage;
            // Before the pipe closes, so pedal ownership doesn't outlive it.
            try { _relayedPedals?.Dispose(); } catch { /* shutting down */ }
            if (_ownsConnection)
            {
                try { _connection.Disconnect(); } catch { /* shutting down */ }
                try { _connection.Dispose(); } catch { /* shutting down */ }
            }
        }
    }
}
