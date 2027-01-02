using System;
using Azom.Protocol;

namespace Azom.Devices
{
    /// <summary>
    /// One MOZA USB pipe the plugin talks over besides the primary: its
    /// <see cref="MozaSerialConnection"/>, the command channel on it
    /// (<see cref="MozaDeviceManager"/>) and that channel's own read-retransmit
    /// tracker, so the pipe's tracked reads are re-emitted on IT, never the primary.
    ///
    /// <para>An opened lane (<see cref="Open"/> and the named factories) owns its
    /// connection. It is registry/USB-enumeration only: the probe fallback is
    /// force-disabled, so it NEVER writes scan bytes to unclassified COM ports, and a
    /// lane whose port the primary already holds (the _activePorts guard) no-ops
    /// rather than double-open or steal it. A <see cref="Borrow"/>ed lane is a second
    /// command channel over another lane's connection — pedals relayed by an S12.</para>
    /// </summary>
    public sealed class DeviceLane : IDisposable
    {
        private readonly MozaSerialConnection _connection;
        private readonly MozaDeviceManager _deviceManager;
        private readonly PendingResponseTracker _pendingResponses = new PendingResponseTracker();
        private readonly string _connectedLog;
        private readonly bool _ownsConnection;

        private DeviceLane(MozaSerialConnection connection, bool ownsConnection, string connectedLog, byte? deviceIdOverride)
        {
            _connection = connection;
            _ownsConnection = ownsConnection;
            _deviceManager = new MozaDeviceManager(_connection, _pendingResponses, deviceIdOverride);
            _connectedLog = connectedLog;
        }

        /// <summary>
        /// A lane on its own connection, admitting only <paramref name="pidFilter"/>'s
        /// PIDs. <paramref name="deviceIdOverride"/> addresses every command to one device
        /// id — a peripheral on its own CDC pipe answers as the root (0x12), not as its
        /// bus sub-device.
        /// </summary>
        public static DeviceLane Open(Func<string?, bool> pidFilter, MozaProbeTarget probe,
            string captureLabel, string connectedLog, byte? deviceIdOverride = null)
        {
            var connection = new MozaSerialConnection(pidFilter, probe, disableProbeFallback: () => true);
            connection.CaptureLabel = captureLabel;
            return new DeviceLane(connection, ownsConnection: true, connectedLog, deviceIdOverride);
        }

        /// <summary>
        /// A second command channel, with its own retransmit tracker, over a connection
        /// another lane owns. <see cref="Dispose"/> leaves the connection alone.
        /// </summary>
        public static DeviceLane Borrow(MozaSerialConnection connection)
            => new DeviceLane(connection, ownsConnection: false, "", null);

        /// <summary>
        /// A MOZA wheelbase on its own COM port, in the broken-base case where the wheel
        /// is reachable only via a Universal Hub: the primary migrates to the hub and runs
        /// the full wheel/session/telemetry pipeline, and this lane keeps base-only traffic
        /// (motor temps, base-state, FFB read/write, base-ambient LEDs, base identity)
        /// on the base's pipe. Normally the base IS the primary and this lane only claims
        /// a port the primary has left; <see cref="AzomPlugin.PrimaryBoundToHub"/> gates
        /// the reconnect tick's attempt.
        /// </summary>
        public static DeviceLane Wheelbase() => Open(
            pid => MozaUsbIds.IsWheelbasePid(pid), MozaProbeTarget.BaseAndHub, "base", "base aux pipe");

        /// <summary>
        /// A Universal Hub (PID 0x0020) on its own COM port while a wheelbase is the
        /// primary: this lane enumerates the hub's peripherals (pedals, handbrake, port
        /// status). Hub-only setups run on the primary, which falls back to the hub, so
        /// this lane then finds the port held and no-ops.
        /// </summary>
        public static DeviceLane Hub() => Open(
            pid => MozaUsbIds.IsHubPid(pid), MozaProbeTarget.HubOnly, "hub", "Universal Hub");

        /// <summary>
        /// A standalone-USB dashboard (CM2, PID 0x0025) on its own cable, which works
        /// even with a base connected — the wheelbase connection would otherwise claim
        /// the base port and leave the CM2's unopened. The telemetry sender is repointed
        /// here while one is present (see <see cref="AzomPlugin.DashboardUsbConnected"/>).
        /// </summary>
        public static DeviceLane Dashboard() => Open(
            pid => MozaUsbIds.IsDashboardPid(pid), MozaProbeTarget.BaseAndHub, "dashboard", "standalone dashboard");

        public bool IsConnected => _connection.IsConnected;
        public MozaSerialConnection Connection => _connection;
        public MozaDeviceManager DeviceManager => _deviceManager;
        public PendingResponseTracker PendingResponses => _pendingResponses;

        public event Action<byte[]>? MessageReceived
        {
            add    => _connection.MessageReceived += value;
            remove => _connection.MessageReceived -= value;
        }

        public bool TryConnect()
        {
            if (_connection.IsConnected) return true;
            bool ok = _connection.Connect();
            if (ok && _connectedLog.Length != 0)
                MozaLog.Info($"[AZOM] Connected to {_connectedLog} ({_connection.DiscoveredPid})");
            return ok;
        }

        /// <summary>Re-emit this lane's overdue tracked reads on its own pipe.</summary>
        public void TickRetransmits()
        {
            if (_connection.IsConnected)
                _pendingResponses.TickRetransmits(_connection.SendDeviceCommand);
        }

        public void Disconnect() => _connection.Disconnect();

        public void Dispose()
        {
            try { _deviceManager.Dispose(); } catch { }
            if (_ownsConnection) { try { _connection.Dispose(); } catch { } }
            try { _pendingResponses.Clear(); } catch { }
        }
    }
}
