using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Azom.Devices;
using Azom.Devices.Extensions;
using Azom.Protocol;
using Azom.Resources;

namespace Azom.UI
{
    /// <summary>
    /// Builds the Status tab: one row per detected device, rows for MOZA USB
    /// ports nothing accounts for, and the MOZA devices added in SimHub that
    /// aren't connected. Problems come from <see cref="StatusHintBuilder"/>'s
    /// keyed hints, so the tab and the device-page banners can't disagree.
    /// UI thread only (SimHub's device list is WPF-owned).
    /// </summary>
    internal static class DeviceStatusBuilder
    {
        // Lanes open on the 5 s reconnect tick; before then an idle port is
        // just not opened yet.
        private static readonly TimeSpan PortSettling = TimeSpan.FromSeconds(8);

        private const string Moza = "MOZA ";
        private const string Separator = " · ";

        private sealed class Draft
        {
            public readonly string Key;
            public string Name;
            public readonly MozaDeviceCategory Category;
            // Distinguishes HGP from SGP within the Shifter category.
            public readonly string CoverKey;
            public readonly List<string> DetailParts = new List<string>();
            public readonly List<string> Messages = new List<string>();
            public DeviceStatusState State = DeviceStatusState.Ready;
            public DeviceIdentity Identity;
            public DeviceStatusTab Tab;
            public Guid? SimHubInstance;

            public Draft(string key, string name, MozaDeviceCategory category, string? coverKey = null)
            {
                Key = key;
                Name = name;
                Category = category;
                CoverKey = coverKey ?? category.ToString();
            }

            public Draft Detail(string? part)
            {
                if (!string.IsNullOrEmpty(part)) DetailParts.Add(part!);
                return this;
            }

            public void Raise(DeviceStatusState state)
            {
                if (state > State) State = state;
            }

            public DeviceStatusRow Freeze() => new DeviceStatusRow(
                Key, Name, string.Join(Separator, DetailParts), State, StateText(State),
                Messages.ToArray(), Identity, Tab, SimHubInstance);
        }

        public static DeviceStatusReport Build(AzomPlugin plugin, DateTime nowUtc,
            IReadOnlyList<StatusHint> hints, bool includeSimHubDevices)
        {
            var rows = new List<Draft>();
            AddDetectedDevices(plugin, rows);
            AddUnclaimedPorts(plugin, nowUtc, rows);
            AttachHints(hints, rows);
            MarkRestartRequired(rows);

            var simHub = includeSimHubDevices ? TryReadSimHubDevices(plugin) : null;
            if (simHub != null) LinkSimHubDevices(simHub, rows);

            var devices = new List<DeviceStatusRow>(rows.Count);
            foreach (var r in rows) devices.Add(r.Freeze());

            var offline = simHub != null
                ? BuildOffline(simHub, rows)
                : (IReadOnlyList<DeviceStatusRow>)Array.Empty<DeviceStatusRow>();
            return new DeviceStatusReport(devices, offline);
        }

        // ===== Detected devices =====

        private static void AddDetectedDevices(AzomPlugin plugin, List<Draft> rows)
        {
            var d = plugin.DetectionState;
            var data = plugin.Data;

            if (d.BaseDetected)
            {
                string token = BaseModelInfo.ExtractToken(data.BaseModelName);
                var r = new Draft(DeviceStatusKeys.Base,
                        Moza + (token.Length != 0 ? BaseModelInfo.GetFriendlyName(token) : Strings.DeviceName_Wheelbase),
                        MozaDeviceCategory.Wheelbase)
                    { Identity = new DeviceIdentity(DeviceIdentityKind.Base, token), Tab = DeviceStatusTab.Base };
                r.Detail(PortOf(d.BaseOwner?.Connection ?? plugin.Connection)).Detail(Firmware(data.BaseFwVersionText));
                if (token.Length == 0) r.Raise(DeviceStatusState.Identifying);
                rows.Add(r);
            }

            if (d.HubDetected)
            {
                var hub = plugin.HubConnection;
                var conn = hub?.IsConnected == true ? hub : plugin.Connection;
                rows.Add(new Draft(DeviceStatusKeys.Hub, Moza + "Universal Hub", MozaDeviceCategory.Hub)
                    { Tab = DeviceStatusTab.Hub }.Detail(PortOf(conn)));
            }

            if (d.NewWheelDetected || d.OldWheelDetected)
            {
                string model = d.LastKnownWheelModel ?? "";
                var r = new Draft(DeviceStatusKeys.Wheel,
                        Moza + (model.Length != 0
                            ? WheelModelInfo.GetFriendlyName(WheelModelInfo.ExtractPrefix(model))
                            : Strings.DeviceName_Wheel),
                        MozaDeviceCategory.Unknown)
                    { Identity = new DeviceIdentity(DeviceIdentityKind.Wheel, model) };
                r.Detail(RelayOf(plugin, plugin.Connection)).Detail(Firmware(data.WheelFwVersionText));
                // An old-protocol wheel may never report a model; that is final, not pending.
                if (model.Length == 0 && d.NewWheelDetected) r.Raise(DeviceStatusState.Identifying);
                rows.Add(r);
            }

            if (plugin.IsDashDetected)
            {
                // A USB dash is always a CM2; a bridged one is whichever the CM1
                // discriminator settled on.
                bool usb = plugin.DashboardUsbConnected;
                bool cm1 = !usb && plugin.DashIsCm1;
                var r = new Draft(DeviceStatusKeys.Dash,
                        cm1 ? DeviceDefinitionDeployer.DashCm1DeviceName : DeviceDefinitionDeployer.DashCm2DeviceName,
                        MozaDeviceCategory.Dashboard)
                    { Identity = new DeviceIdentity(cm1 ? DeviceIdentityKind.DashCm1 : DeviceIdentityKind.DashCm2) };
                r.Detail(usb ? PortOf(plugin.DashboardConnection) : RelayOf(plugin, plugin.Connection));
                rows.Add(r);
            }

            if (d.PedalsDetected)
                rows.Add(new Draft(DeviceStatusKeys.Pedals, Moza + Strings.TabHeader_Pedals, MozaDeviceCategory.Pedals)
                    { Tab = DeviceStatusTab.Pedals }.Detail(RelayOf(plugin, d.PedalsOwner?.Connection)));

            if (d.HandbrakeDetected)
                rows.Add(new Draft(DeviceStatusKeys.Handbrake, Moza + Strings.TabHeader_Handbrake, MozaDeviceCategory.Handbrake)
                    { Tab = DeviceStatusTab.Handbrake }.Detail(RelayOf(plugin, d.HandbrakeOwner?.Connection)));

            if (d.HgpDetected)
                rows.Add(new Draft(DeviceStatusKeys.Hgp, Moza + Strings.TabHeader_ShifterHgp, MozaDeviceCategory.Shifter, ShifterCoverKey(sgp: false))
                    { Tab = DeviceStatusTab.Hgp }.Detail(RelayOf(plugin, d.HgpOwner?.Connection)));

            if (d.SgpDetected)
                rows.Add(new Draft(DeviceStatusKeys.Sgp, Moza + Strings.TabHeader_ShifterSgp, MozaDeviceCategory.Shifter, ShifterCoverKey(sgp: true))
                    { Tab = DeviceStatusTab.Sgp }.Detail(RelayOf(plugin, d.SgpOwner?.Connection)));

            var ab9 = plugin.Ab9Manager?.Connection;
            if (d.Ab9Detected || ab9?.IsConnected == true)
            {
                var r = new Draft(DeviceStatusKeys.Ab9, Moza + MozaUsbIds.ActiveShifterShortName(ab9?.DiscoveredPid),
                        MozaDeviceCategory.Ab9)
                    { Tab = DeviceStatusTab.Ab9 };
                r.Detail(PortOf(ab9)).Detail(Firmware(data.Ab9FwVersionText));
                rows.Add(r);
            }

            if (data.IsStalksConnected)
                rows.Add(new Draft(DeviceStatusKeys.Stalks, Moza + Strings.TabHeader_Stalks, MozaDeviceCategory.Stalks)
                    { Tab = DeviceStatusTab.Stalks });

            var boosters = plugin.MBoosterRegistry?.Devices;
            if (boosters != null)
            {
                int detected = 0;
                foreach (var c in boosters) if (c.Detected) detected++;
                foreach (var c in boosters)
                {
                    if (!c.Detected) continue;
                    var r = new Draft(DeviceStatusKeys.MBooster, Moza + Strings.TabHeader_MBooster, MozaDeviceCategory.MBooster)
                        { Identity = new DeviceIdentity(DeviceIdentityKind.MBooster), Tab = DeviceStatusTab.MBooster };
                    r.Detail(c.IsRouted ? RelayOf(plugin, c.Connection) : c.PortName);
                    if (detected > 1)
                        r.Detail(AzomPlugin.ScreenId(Devices.MBooster.MBoosterDeviceController.ShortIdentity(c.Identity)));
                    if (!c.IsConnected) r.Raise(DeviceStatusState.NotConnected);
                    rows.Add(r);
                }
            }

            var haptics = plugin.PedalHapticsRegistry?.Devices;
            if (haptics != null)
            {
                var identity = new DeviceIdentity(DeviceIdentityKind.PedalHaptics, combined: plugin.PedalHapticsCombined);
                foreach (var c in haptics)
                {
                    if (!c.Detected) continue;
                    var r = new Draft(DeviceStatusKeys.PedalHaptics, Moza + Strings.TabHeader_PedalHaptics,
                            MozaDeviceCategory.PedalHaptics)
                        { Identity = identity, Tab = DeviceStatusTab.PedalHaptics };
                    // A routed lane always rides the primary pipe.
                    r.Detail(c.IsRouted ? RelayOf(plugin, plugin.Connection) : c.PortName);
                    if (!c.IsConnected) r.Raise(DeviceStatusState.NotConnected);
                    rows.Add(r);
                }
            }

            if (d.FcsDetected)
                rows.Add(new Draft(DeviceStatusKeys.Fcs, DeviceDefinitionDeployer.FcsDeviceName, MozaDeviceCategory.Fcs)
                    { Identity = new DeviceIdentity(DeviceIdentityKind.Fcs) }.Detail(PortOf(d.FcsOwner?.Connection)));

            // Presence, not connection: the lane only opens the port while motion runs.
            var motion = plugin.MotionController;
            if (motion != null && (motion.IsPresent || motion.IsConnected))
                rows.Add(new Draft(DeviceStatusKeys.Motion, Moza + "Motion Controller", MozaDeviceCategory.Motion));
        }

        // ===== USB ports nothing accounts for =====

        private static void AddUnclaimedPorts(AzomPlugin plugin, DateTime nowUtc, List<Draft> rows)
        {
            var covered = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in rows) covered.Add(r.CoverKey);

            bool settling = nowUtc - plugin.StartupUtc < PortSettling;
            var ports = MozaPortDiscovery.Instance.Enumerate();
            for (int i = 0; i < ports.Count; i++)
            {
                var p = ports[i];
                // Motion is presence-based above; stalks are detected over HID.
                if (p.Category == MozaDeviceCategory.Unknown
                    || p.Category == MozaDeviceCategory.Motion
                    || p.Category == MozaDeviceCategory.Stalks)
                    continue;

                string coverKey = p.Category == MozaDeviceCategory.Shifter
                    ? ShifterCoverKey(MozaUsbIds.IsShifterSgpPid(p.Pid))
                    : p.Category.ToString();
                if (covered.Contains(coverKey)) continue;

                var r = new Draft(DeviceStatusKeys.Port(p.PortName), PortDeviceName(p), p.Category, coverKey)
                    .Detail(p.PortName);
                if (MozaSerialConnection.IsPortHeld(p.PortName) || settling)
                {
                    r.Raise(DeviceStatusState.Identifying);
                }
                else
                {
                    r.Raise(DeviceStatusState.NotConnected);
                    if (!plugin.ConnectionEnabled)
                        r.Messages.Add(Strings.DeviceStatus_ConnectionOff);
                    else if (p.Category == MozaDeviceCategory.Ab9 && plugin.Settings?.Ab9DetectionEnabled == false)
                        r.Messages.Add(Strings.DeviceStatus_Ab9DetectionOff);
                }
                rows.Add(r);
            }
        }

        private static string PortDeviceName(in MozaPortDiscovery.PortInfo p)
        {
            switch (p.Category)
            {
                case MozaDeviceCategory.Wheelbase: return Moza + Strings.DeviceName_Wheelbase;
                case MozaDeviceCategory.Pedals: return Moza + Strings.TabHeader_Pedals;
                case MozaDeviceCategory.Handbrake: return Moza + Strings.TabHeader_Handbrake;
                case MozaDeviceCategory.Shifter:
                    return Moza + (MozaUsbIds.IsShifterSgpPid(p.Pid) ? Strings.TabHeader_ShifterSgp : Strings.TabHeader_ShifterHgp);
                case MozaDeviceCategory.Hub: return Moza + "Universal Hub";
                case MozaDeviceCategory.Dashboard: return DeviceDefinitionDeployer.DashCm2DeviceName;
                case MozaDeviceCategory.Ab9: return Moza + MozaUsbIds.ActiveShifterShortName("0x" + p.Pid.ToString("X4"));
                case MozaDeviceCategory.MBooster: return Moza + Strings.TabHeader_MBooster;
                case MozaDeviceCategory.PedalHaptics: return Moza + Strings.TabHeader_PedalHaptics;
                case MozaDeviceCategory.Fcs: return DeviceDefinitionDeployer.FcsDeviceName;
                default: return Strings.DeviceName_UnknownDevice;
            }
        }

        private static string ShifterCoverKey(bool sgp) => sgp ? "Shifter:SGP" : "Shifter:HGP";

        // ===== Problems =====

        private static void AttachHints(IReadOnlyList<StatusHint> hints, List<Draft> rows)
        {
            foreach (var hint in hints)
            {
                if (hint.DeviceKey == null) continue;
                var state = StateFor(hint.Kind);
                bool attached = false;
                foreach (var r in rows)
                {
                    if (!string.Equals(r.Key, hint.DeviceKey, StringComparison.Ordinal)) continue;
                    r.Raise(state);
                    r.Messages.Add(hint.Body);
                    attached = true;
                }
                if (attached) continue;

                // The failing port isn't enumerated (the probe path retried the
                // saved port), or nothing else matched: still give it a row.
                string port = hint.DeviceKey.StartsWith(DeviceStatusKeys.Port(""), StringComparison.Ordinal)
                    ? hint.DeviceKey.Substring(DeviceStatusKeys.Port("").Length)
                    : "";
                var orphan = new Draft(hint.DeviceKey, port.Length != 0 ? Strings.DeviceName_UnknownDevice : hint.Title,
                        MozaDeviceCategory.Unknown, hint.DeviceKey)
                    .Detail(port);
                orphan.Raise(state);
                orphan.Messages.Add(hint.Body);
                rows.Add(orphan);
            }
        }

        private static DeviceStatusState StateFor(StatusHintKind kind)
        {
            switch (kind)
            {
                case StatusHintKind.PortLockedByOtherApp:
                case StatusHintKind.PortVanished:
                case StatusHintKind.DeviceUnresponsive:
                    return DeviceStatusState.Error;
                case StatusHintKind.ProfileNotAddedDash:
                case StatusHintKind.ProfileNotAddedBase:
                case StatusHintKind.ProfileNotAddedWheel:
                case StatusHintKind.ProfileNotAddedPedalHaptics:
                case StatusHintKind.ProfileNotAddedMBooster:
                case StatusHintKind.ProfileNotAddedFcs:
                case StatusHintKind.ProfileNotAddedMotion:
                    return DeviceStatusState.NotAdded;
                default:
                    return DeviceStatusState.Attention;
            }
        }

        private static void MarkRestartRequired(List<Draft> rows)
        {
            foreach (var r in rows)
            {
                if (r.Identity.Kind == DeviceIdentityKind.None) continue;
                var identity = r.Identity;
                if (!DeviceDefinitionDeployer.ChangedThisSession(id => identity.Matches(id, forAdd: false))) continue;
                r.Raise(DeviceStatusState.RestartRequired);
                r.Messages.Insert(0, Strings.DeviceStatus_RestartRequiredBody);
            }
        }

        // ===== SimHub's devices: page links, and the added-but-not-connected list =====

        private static List<SimHubDevice>? TryReadSimHubDevices(AzomPlugin plugin)
        {
            try { return ReadSimHubDevices(plugin); }
            catch (Exception ex)
            {
                // An older SimHub without these members, or the list changing mid-walk.
                MozaLog.DebugIfChanged("status-simhub-devices", $"[AZOM] Status tab: SimHub device list unavailable: {ex.Message}");
                return null;
            }
        }

        // Each row's SimHub device, for Open in SimHub: its own definition over a
        // legacy shared one, then a connected instance over an idle duplicate.
        private static void LinkSimHubDevices(List<SimHubDevice> devices, List<Draft> rows)
        {
            foreach (var r in rows)
            {
                if (r.Identity.Kind == DeviceIdentityKind.None) continue;
                int best = -1;
                SimHubDevice pick = default;
                foreach (var dev in devices)
                {
                    int score = r.Identity.Matches(dev.TypeId, forAdd: true) ? 2
                        : r.Identity.Matches(dev.TypeId, forAdd: false) ? 0
                        : -1;
                    if (score < 0) continue;
                    if (dev.Connected) score++;
                    if (score <= best) continue;
                    best = score;
                    pick = dev;
                }
                if (best >= 0) r.SimHubInstance = pick.InstanceId;
            }
        }

        private static IReadOnlyList<DeviceStatusRow> BuildOffline(List<SimHubDevice> devices, List<Draft> rows)
        {
            var result = new List<DeviceStatusRow>();
            foreach (var dev in devices)
            {
                // Connected per SimHub but unclaimed here (e.g. AZOM's connection is
                // off while SimHub drives the LEDs): not offline, nothing to add.
                if (dev.Connected || !MozaDeviceConstants.IsMozaDevice(dev.TypeId)) continue;

                bool claimed = false;
                foreach (var r in rows)
                {
                    if (r.Identity.Kind != DeviceIdentityKind.None && r.Identity.Matches(dev.TypeId, forAdd: false))
                    {
                        claimed = true;
                        break;
                    }
                }
                if (claimed) continue;

                result.Add(new DeviceStatusRow(
                    "simhub:" + dev.InstanceId, dev.Name,
                    dev.Enabled ? "" : Strings.DeviceStatus_DisabledInSimHub,
                    DeviceStatusState.Offline, StateText(DeviceStatusState.Offline),
                    Array.Empty<string>(), default, DeviceStatusTab.None, dev.InstanceId));
            }
            return result;
        }

        private readonly struct SimHubDevice
        {
            public readonly Guid InstanceId;
            public readonly string TypeId;
            public readonly string Name;
            public readonly bool Connected;
            public readonly bool Enabled;

            public SimHubDevice(Guid instanceId, string typeId, string name, bool connected, bool enabled)
            {
                InstanceId = instanceId;
                TypeId = typeId;
                Name = name;
                Connected = connected;
                Enabled = enabled;
            }
        }

        // Kept out of line so a SimHub missing one of these members fails here,
        // inside the caller's try, rather than when the caller is compiled.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static List<SimHubDevice> ReadSimHubDevices(AzomPlugin plugin)
        {
            var list = new List<SimHubDevice>();
            var dp = plugin.SimHubDevicesPlugin;
            if (dp == null) return list;
            // The top-level devices only: GetDevices() also yields each composite
            // device's sub-devices (LEDs, haptics...), which carry the same descriptor.
            foreach (var d in dp.DevicesPluginSettings.Devices)
            {
                if (d == null) continue;
                string typeId = d.DeviceDescriptor?.DeviceTypeID ?? "";
                if (typeId.Length == 0) continue;
                list.Add(new SimHubDevice(d.InstanceId, typeId,
                    d.MainDisplayName ?? d.DeviceDescriptor?.Name ?? typeId, d.IsConnected, d.Enabled));
            }
            return list;
        }

        // ===== Text =====

        private static string StateText(DeviceStatusState state)
        {
            switch (state)
            {
                case DeviceStatusState.Ready: return Strings.DeviceState_Ready;
                case DeviceStatusState.Identifying: return Strings.DeviceState_Identifying;
                case DeviceStatusState.NotConnected: return Strings.DeviceState_NotConnected;
                case DeviceStatusState.Offline: return Strings.DeviceState_Offline;
                case DeviceStatusState.RestartRequired: return Strings.DeviceState_RestartRequired;
                case DeviceStatusState.NotAdded: return Strings.DeviceState_NotAdded;
                case DeviceStatusState.Attention: return Strings.DeviceState_Attention;
                case DeviceStatusState.Error: return Strings.DeviceState_Error;
                default: return "";
            }
        }

        private static string? Firmware(string? version) =>
            string.IsNullOrEmpty(version) || version == "unknown"
                ? null
                : string.Format(Strings.DeviceStatus_FirmwareFmt, version);

        private static string? PortOf(MozaSerialConnection? conn) =>
            conn?.IsConnected == true ? conn.LastPortName : null;

        /// <summary>How a device behind a pipe is reached: through the wheelbase,
        /// through the hub, or on its own USB port (a dedicated lane).</summary>
        private static string? RelayOf(AzomPlugin plugin, MozaSerialConnection? conn)
        {
            if (conn == null || !conn.IsConnected) return null;
            if (ReferenceEquals(conn, plugin.HubConnection)) return Strings.DeviceStatus_ViaHub;
            if (ReferenceEquals(conn, plugin.Connection) || ReferenceEquals(conn, plugin.BaseAuxConnection))
                return MozaUsbIds.IsHubPid(conn.DiscoveredPid) ? Strings.DeviceStatus_ViaHub : Strings.DeviceStatus_ViaBase;
            return conn.LastPortName;
        }
    }
}
