using System;
using System.Collections.Generic;
using Azom.Protocol;

namespace Azom.Devices
{
    /// <summary>
    /// Multi-connection owner for MOZA peripherals plugged STRAIGHT into the PC
    /// (their own USB CDC port + PID) rather than through a wheelbase or
    /// Universal Hub. The user may have one of each attached simultaneously
    /// (a pedal set AND a handbrake, each on its own port), so a single shared
    /// connection won't do — each peripheral gets its own
    /// <see cref="StandalonePeripheralController"/>, one per discovered port.
    ///
    /// Modeled on <see cref="MozaMBoosterRegistry"/>: <see cref="Refresh"/> walks
    /// <see cref="MozaPortDiscovery"/> for supported peripheral PIDs, spawns a
    /// controller for each newly-attached device, drops any whose port has
    /// disappeared, and reconnects healthy-but-disconnected ones. Called from
    /// the plugin's 5 s reconnect timer.
    ///
    /// Config/calibration only — axes stay HID-sourced. Detection ownership
    /// (<c>PedalsOwner</c>/<c>HandbrakeOwner</c>) reuse means the existing
    /// Pedals/Handbrake UI tabs + HardwareApplier write paths work unchanged.
    /// </summary>
    internal sealed class MozaStandalonePeripheralRegistry : PeripheralLaneRegistry<StandalonePeripheralController>
    {
        private readonly AzomPlugin _plugin;
        private readonly MozaData _data;
        private readonly DeviceDetectionState _detectionState;
        private readonly Func<bool> _isShuttingDown;

        // Supported peripheral PIDs: pedals, handbrake, the HGP/SGP shifters and the
        // FCS (each gets its own dedicated lane + config surface — see
        // StandalonePeripheralDescriptor).
        private static bool IsSupportedPid(ushort pid) =>
            MozaUsbIds.IsPedalsPid(pid) || MozaUsbIds.IsHandbrakePid(pid) || MozaUsbIds.IsShifterPid(pid)
            || MozaUsbIds.IsFcsPid(pid);

        public MozaStandalonePeripheralRegistry(
            AzomPlugin plugin,
            MozaData data,
            DeviceDetectionState detectionState,
            Func<bool> isShuttingDown)
            : base(IsSupportedPid, "[AZOM]")
        {
            _plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
            _data = data ?? throw new ArgumentNullException(nameof(data));
            _detectionState = detectionState ?? throw new ArgumentNullException(nameof(detectionState));
            _isShuttingDown = isShuttingDown ?? (() => false);
        }

        protected override StandalonePeripheralController? CreateUsbLane(string identity, MozaPortDiscovery.PortInfo port)
        {
            // Pass the PID so a Shifter port resolves to the HGP or SGP descriptor
            // (they share the category; only the SGP has LEDs).
            var desc = StandalonePeripheralDescriptor.ForCategory(port.Category, port.Pid);
            if (desc == null) return null; // unsupported category — shouldn't happen given the PID filter
            return new StandalonePeripheralController(
                desc, identity, port.PortName, _plugin, _data, _detectionState, _isShuttingDown);
        }

        protected override void OnDiscovered(StandalonePeripheralController c)
            => MozaLog.Info($"[AZOM] Discovered standalone {c.Category} on {c.PortName}");

        protected override void OnPortGone(StandalonePeripheralController c)
            => MozaLog.Info($"[AZOM] Removed standalone {c.Category} (port gone from registry)");

        /// <summary>Add/drop lanes, reconnect dropped ones, poll connected ones. Called
        /// from the reconnect timer.</summary>
        public void Refresh()
        {
            if (_isShuttingDown() || DeviceIoGate.IsHeld) return;
            SyncUsbLanes();
            foreach (var c in Snapshot)
            {
                try
                {
                    if (!c.IsConnected) c.TryConnect();
                    else c.Poll();
                }
                catch (Exception ex) { MozaLog.Debug($"[AZOM] Standalone refresh: {ex.Message}"); }
            }
        }

        /// <summary>Retransmit each connected peripheral's tracked reads on ITS
        /// own pipe. Called from the plugin's retry timer alongside the base + hub
        /// pending-tick.</summary>
        public void TickRetransmits()
        {
            foreach (var c in Snapshot)
            {
                if (!c.IsConnected) continue;
                try
                {
                    c.Lane.TickRetransmits();
                    c.TickPeriodic();
                }
                catch (Exception ex) { MozaLog.Warn($"[AZOM] Standalone {c.Category} retransmit tick failed: {ex.Message}"); }
            }
        }

        public void ReleaseAll() => DropLanes(_ => true);
    }
}
