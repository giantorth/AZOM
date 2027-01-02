using System;
using Azom.Protocol;
using Azom.Settings;

namespace Azom.Devices
{
    /// <summary>
    /// Where one pipe's port name and USB device id are saved, so the next start opens
    /// the same device first. The device id is preferred on reconnect: a port name only
    /// holds until the device is replugged. Settings are passed in live —
    /// ProfileCoordinator.ClearSettings replaces the settings object.
    /// </summary>
    internal sealed class SavedLanePort
    {
        public static readonly SavedLanePort Wheelbase = new SavedLanePort("wheelbase",
            s => s.LastWheelbasePort, (s, v) => s.LastWheelbasePort = v,
            s => s.LastWheelbaseDeviceId, (s, v) => s.LastWheelbaseDeviceId = v);
        public static readonly SavedLanePort Ab9 = new SavedLanePort("AB9",
            s => s.LastAb9Port, (s, v) => s.LastAb9Port = v,
            s => s.LastAb9DeviceId, (s, v) => s.LastAb9DeviceId = v);
        public static readonly SavedLanePort Dashboard = new SavedLanePort("dashboard",
            s => s.LastDashboardPort, (s, v) => s.LastDashboardPort = v,
            s => s.LastDashboardDeviceId, (s, v) => s.LastDashboardDeviceId = v);
        public static readonly SavedLanePort Hub = new SavedLanePort("hub",
            s => s.LastHubPort, (s, v) => s.LastHubPort = v,
            s => s.LastHubDeviceId, (s, v) => s.LastHubDeviceId = v);
        public static readonly SavedLanePort BaseAux = new SavedLanePort("base-aux",
            s => s.LastBaseAuxPort, (s, v) => s.LastBaseAuxPort = v,
            s => s.LastBaseAuxDeviceId, (s, v) => s.LastBaseAuxDeviceId = v);
        public static readonly SavedLanePort Motion = new SavedLanePort("motion",
            s => s.LastMotionPort, (s, v) => s.LastMotionPort = v,
            s => s.LastMotionDeviceId, (s, v) => s.LastMotionDeviceId = v);

        private readonly string _label;
        private readonly Func<AzomPluginSettings, string> _port, _id;
        private readonly Action<AzomPluginSettings, string> _setPort, _setId;

        private SavedLanePort(string label,
            Func<AzomPluginSettings, string> port, Action<AzomPluginSettings, string> setPort,
            Func<AzomPluginSettings, string> id, Action<AzomPluginSettings, string> setId)
        {
            _label = label;
            _port = port; _setPort = setPort;
            _id = id; _setId = setId;
        }

        /// <summary>Seed <paramref name="conn"/> with the saved port and device id.</summary>
        public void Restore(MozaSerialConnection conn, AzomPluginSettings s)
        {
            var port = _port(s);
            if (!string.IsNullOrEmpty(port)) conn.LastPortName = port;
            var id = _id(s);
            if (!string.IsNullOrEmpty(id)) conn.LastDeviceId = id;
        }

        /// <summary>
        /// After a connect attempt: save the port <paramref name="conn"/> opened, or drop
        /// a saved one it discarded as stale (another device after a USB port change), so
        /// every reconnect tick doesn't repeat the stale-port check; and save the device
        /// id, which the connection clears together with its port name. True when the
        /// settings changed and need saving.
        /// </summary>
        public bool Persist(MozaSerialConnection conn, bool connected, AzomPluginSettings s)
        {
            bool changed = false;
            var port = conn.LastPortName;
            if (connected)
            {
                if (!string.IsNullOrEmpty(port) && _port(s) != port)
                {
                    _setPort(s, port!);
                    changed = true;
                }
            }
            else if (!string.IsNullOrEmpty(_port(s)) && string.IsNullOrEmpty(port))
            {
                MozaLog.Info($"[AZOM] Cleared stale saved {_label} port {_port(s)}");
                _setPort(s, "");
                changed = true;
            }
            string id = conn.LastDeviceId ?? "";
            if (_id(s) != id)
            {
                _setId(s, id);
                changed = true;
            }
            return changed;
        }
    }
}
