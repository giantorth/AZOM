using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Azom.Devices;
using Azom.Devices.Extensions;
using Azom.Devices.MBooster;
using Azom.Protocol;
using Azom.Resources;
using Azom.Settings;
using Azom.Telemetry;
using Azom.Telemetry.Display;

namespace Azom.UI
{
    /// <summary>
    /// Builds the Status tab: one row per detected device, rows for MOZA USB
    /// ports nothing accounts for, and the MOZA devices added in SimHub that
    /// aren't connected. Detected devices form a tree: each sits under the
    /// device whose pipe the plugin reaches it through (wheelbase, Universal Hub,
    /// or an S12 relaying its pedals), and the hub's occupied ports are labelled
    /// on the rows they report. Problems come from <see cref="StatusHintBuilder"/>'s
    /// keyed hints, so the tab and the device-page banners can't disagree.
    /// UI thread only (SimHub's device list is WPF-owned).
    /// </summary>
    internal static class DeviceStatusBuilder
    {
        // Lanes open on the 5 s reconnect tick; before then an idle port is
        // just not opened yet.
        private static readonly TimeSpan PortSettling = TimeSpan.FromSeconds(8);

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
            // Product render key when Identity doesn't name one.
            public string? Art;

            // Topology. Pipe: the connection the plugin reaches the device on.
            // PortLabel: a device's own port when only its lane knows the name.
            // Hosts: the pipes it relays for other devices. BusId: the id a hub
            // port reports it as (0 = none).
            public MozaSerialConnection? Pipe;
            public string? PortLabel;
            public Func<MozaSerialConnection, bool>? Hosts;
            public int BusId;
            public Draft? Parent;
            // How it's reached, when no parent row shows it.
            public string? Route;
            public string? HubPort;

            // Traffic: the pipe and bus ids it's on, where Pipe and BusId don't say.
            public MozaSerialConnection? TrafficPipe;
            public byte[]? TrafficIds;
            public DeviceStatusTraffic? TrafficView;
            public DeviceStatusBaseTelemetry? BaseTelemetryView;
            public IReadOnlyList<string>? Dashboards;
            public DeviceStatusDashboard? DashboardView;
            public string? DisplayDetail;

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

            public DeviceStatusRow Freeze(int depth, bool isLastChild, bool hasChildren)
            {
                var parts = new List<string>(DetailParts.Count + 2);
                if (!string.IsNullOrEmpty(Route)) parts.Add(Route!);
                if (HubPort != null) parts.Add(HubPort);
                parts.AddRange(DetailParts);
                return new DeviceStatusRow(Key, Name, string.Join(Separator, parts), State, StateText(State),
                    Messages.ToArray(), Identity, Tab, SimHubInstance, depth, isLastChild,
                    Art ?? DeviceThumbnails.KeyFor(Identity), TrafficView, BaseTelemetryView,
                    Dashboards, DashboardView, hasChildren, DisplayDetail);
            }
        }

        public static DeviceStatusReport Build(AzomPlugin plugin, DateTime nowUtc,
            IReadOnlyList<StatusHint> hints, bool includeSimHubDevices, bool includeLive = false)
        {
            var rows = new List<Draft>();
            AddDetectedDevices(plugin, rows);
            AddUnclaimedPorts(plugin, nowUtc, rows);
            AttachHints(hints, rows);
            MarkRestartRequired(rows);
            PlaceRows(plugin, rows);
            AttachHubPorts(plugin.Data, rows);
            if (includeLive)
            {
                AttachTraffic(plugin, rows);
                AttachBaseTelemetry(plugin, rows);
                AttachDashboards(plugin, rows);
            }

            var simHub = includeSimHubDevices ? TryReadSimHubDevices(plugin) : null;
            if (simHub != null)
            {
                LinkSimHubDevices(plugin, simHub, rows);
                // With wheels of one model told apart, a wheel row goes by its device's
                // SimHub name, which the user can rename there.
                if (plugin.Settings?.MultipleWheelsPerModel == true)
                    NameWheelBySimHubDevice(simHub, rows);
            }

            var devices = Flatten(rows);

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
                        token.Length != 0 ? BaseModelInfo.GetFriendlyName(token) : Strings.DeviceName_Wheelbase,
                        MozaDeviceCategory.Wheelbase)
                {
                    Identity = new DeviceIdentity(DeviceIdentityKind.Base, token),
                    Tab = DeviceStatusTab.Base,
                    Pipe = d.BaseOwner?.Connection ?? plugin.Connection,
                    Hosts = c => plugin.IsBasePipe(c),
                    BusId = MozaProtocol.DeviceBase,
                };
                r.Detail(Firmware(data.BaseFwVersionText));
                if (token.Length == 0) r.Raise(DeviceStatusState.Identifying);
                rows.Add(r);
            }

            if (d.HubDetected)
            {
                // Its own pipe, or the primary on a hub-only rig.
                var hub = plugin.HubConnection;
                rows.Add(new Draft(DeviceStatusKeys.Hub, "Universal Hub", MozaDeviceCategory.Hub)
                {
                    Pipe = hub?.IsConnected == true ? hub : plugin.PrimaryBoundToHub ? plugin.Connection : null,
                    Hosts = c => plugin.IsHubPipe(c),
                });
            }

            if (d.NewWheelDetected || d.OldWheelDetected)
            {
                string model = d.LastKnownWheelModel ?? "";
                var r = new Draft(DeviceStatusKeys.Wheel,
                        model.Length != 0
                            ? WheelModelInfo.GetFriendlyName(WheelModelInfo.ExtractPrefix(model))
                            : Strings.DeviceName_Wheel,
                        MozaDeviceCategory.Unknown)
                {
                    Identity = new DeviceIdentity(DeviceIdentityKind.Wheel, model,
                        deviceNumber: plugin.GetCurrentWheelDevice()?.Number ?? WheelDeviceRef.ModelDevice),
                    Pipe = plugin.Connection,
                    BusId = MozaProtocol.DeviceWheel,
                };
                r.Detail(Firmware(data.WheelFwVersionText));
                if (plugin.WheelModelInfo?.HasDisplay != false)
                    r.DisplayDetail = DisplayFirmware(data.WheelDisplay);
                // An old-protocol wheel may never report a model; that is final, not pending.
                if (model.Length == 0 && d.NewWheelDetected) r.Raise(DeviceStatusState.Identifying);
                if (plugin.Settings?.MultipleWheelsPerModel == true && model.Length != 0)
                {
                    r.Detail(WheelDeviceText.Attached(plugin));
                    if (d.WheelIdentityKey == WheelIdentity.None)
                        r.Messages.Add(string.Format(Strings.Status_WheelNoSerialFmt,
                            DeviceDefinitionDeployer.WheelDeviceName(WheelModelInfo.GetFriendlyName(WheelModelInfo.ExtractPrefix(model)))));
                }
                rows.Add(r);
            }

            if (plugin.IsDashDetected)
            {
                bool usb = plugin.DashboardUsbConnected;
                bool cm1 = IsCm1Row(plugin);
                rows.Add(new Draft(DeviceStatusKeys.Dash,
                        WithoutBrand(cm1 ? DeviceDefinitionDeployer.DashCm1DeviceName : DeviceDefinitionDeployer.DashCm2DeviceName),
                        MozaDeviceCategory.Dashboard)
                {
                    Identity = new DeviceIdentity(cm1 ? DeviceIdentityKind.DashCm1 : DeviceIdentityKind.DashCm2),
                    Pipe = usb ? plugin.DashboardConnection : plugin.Connection,
                    BusId = MozaProtocol.DeviceDash,
                    DisplayDetail = cm1 ? null : DisplayFirmware(data.DashDisplay),
                });
            }

            if (d.PedalsDetected)
                rows.Add(new Draft(DeviceStatusKeys.Pedals, Strings.TabHeader_Pedals, MozaDeviceCategory.Pedals)
                {
                    Tab = DeviceStatusTab.Pedals,
                    Pipe = d.PedalsOwner?.Connection,
                    BusId = MozaProtocol.DevicePedals,
                    Art = DeviceThumbnails.KeyForPedals(plugin.PedalsModelName),
                }.Detail(Firmware(data.PedalsFwVersionText)));

            if (d.HandbrakeDetected)
                rows.Add(new Draft(DeviceStatusKeys.Handbrake, Strings.TabHeader_Handbrake, MozaDeviceCategory.Handbrake)
                {
                    Tab = DeviceStatusTab.Handbrake,
                    Pipe = d.HandbrakeOwner?.Connection,
                    BusId = MozaProtocol.DeviceHandbrake,
                    Art = DeviceThumbnails.Handbrake,
                }.Detail(Firmware(data.HandbrakeFwVersionText)));

            if (d.HgpDetected)
                rows.Add(new Draft(DeviceStatusKeys.Hgp, Strings.TabHeader_ShifterHgp, MozaDeviceCategory.Shifter, ShifterCoverKey(sgp: false))
                {
                    Tab = DeviceStatusTab.Hgp,
                    Pipe = d.HgpOwner?.Connection,
                    BusId = MozaProtocol.DeviceHPattern,
                    Art = DeviceThumbnails.ShifterHgp,
                }.Detail(Firmware(data.ShifterHgp.FwVersionText)));

            if (d.SgpDetected)
                rows.Add(new Draft(DeviceStatusKeys.Sgp, Strings.TabHeader_ShifterSgp, MozaDeviceCategory.Shifter, ShifterCoverKey(sgp: true))
                {
                    Tab = DeviceStatusTab.Sgp,
                    Pipe = d.SgpOwner?.Connection,
                    BusId = MozaProtocol.DeviceHPattern,
                    Art = DeviceThumbnails.ShifterSgp,
                }.Detail(Firmware(data.ShifterSgp.FwVersionText)));

            var ab9 = plugin.Ab9Manager?.Connection;
            if (d.Ab9Detected || ab9?.IsConnected == true)
            {
                var r = new Draft(DeviceStatusKeys.Ab9, MozaUsbIds.ActiveShifterShortName(ab9?.DiscoveredPid),
                        MozaDeviceCategory.Ab9)
                    { Tab = DeviceStatusTab.Ab9, Pipe = ab9, Art = MozaUsbIds.ActiveShifterShortName(ab9?.DiscoveredPid) };
                r.Detail(Firmware(data.Ab9FwVersionText));
                rows.Add(r);
            }

            if (data.IsStalksConnected)
                rows.Add(new Draft(DeviceStatusKeys.Stalks, Strings.TabHeader_Stalks, MozaDeviceCategory.Stalks)
                    { Tab = DeviceStatusTab.Stalks, Art = DeviceThumbnails.Stalks });

            var boosters = plugin.MBoosterRegistry?.Devices;
            if (boosters != null)
            {
                int detected = 0;
                foreach (var c in boosters) if (c.Detected) detected++;
                foreach (var c in boosters)
                {
                    if (!c.Detected) continue;
                    var units = c.ChainUnits();
                    var settings = c.CurrentSettings;
                    var r = new Draft(DeviceStatusKeys.MBooster, Strings.TabHeader_MBooster, MozaDeviceCategory.MBooster)
                    {
                        Identity = new DeviceIdentity(DeviceIdentityKind.MBooster),
                        Tab = DeviceStatusTab.MBooster,
                        TrafficPipe = c.Connection,
                    };
                    if (c.IsRouted) r.Pipe = c.Connection;
                    else r.PortLabel = c.PortName;
                    r.Detail(PedalRoleName(c, units[0].axis, settings));
                    if (detected > 1)
                        r.Detail(AzomPlugin.ScreenId(MBoosterDeviceController.ShortIdentity(c.Identity)));
                    r.Detail(Firmware(c.FirmwareVersionText(units[0].dev)));
                    if (!c.IsConnected) r.Raise(DeviceStatusState.NotConnected);
                    rows.Add(r);
                    // Routed: the pedal id plus each chained unit proven on that
                    // bus; a chained unit's own id is its row's.
                    var ids = new List<byte>(c.MotorIds);
                    if (c.IsConnected)
                        AddMBoosterPedals(plugin.MBoosterRegistry!, c, units, settings, r, ids, rows);
                    r.TrafficIds = ids.ToArray();
                }
            }

            var haptics = plugin.PedalHapticsRegistry?.Devices;
            if (haptics != null)
            {
                var identity = new DeviceIdentity(DeviceIdentityKind.PedalHaptics, combined: plugin.PedalHapticsCombined);
                foreach (var c in haptics)
                {
                    if (!c.Detected) continue;
                    var r = new Draft(DeviceStatusKeys.PedalHaptics, Strings.TabHeader_PedalHaptics,
                            MozaDeviceCategory.PedalHaptics)
                        { Identity = identity, Tab = DeviceStatusTab.PedalHaptics, TrafficPipe = c.Connection };
                    // A routed lane always rides the primary pipe.
                    if (c.IsRouted)
                    {
                        r.Pipe = plugin.Connection;
                        r.TrafficIds = RoutedPedalHapticsIds;
                    }
                    else
                    {
                        r.PortLabel = c.PortName;
                        // Pedals wired into the unit answer on its pipe.
                        r.Hosts = c.SharesConnection;
                    }
                    if (!c.IsConnected) r.Raise(DeviceStatusState.NotConnected);
                    rows.Add(r);
                }
            }

            if (d.FcsDetected)
                rows.Add(new Draft(DeviceStatusKeys.Fcs, WithoutBrand(DeviceDefinitionDeployer.FcsDeviceName), MozaDeviceCategory.Fcs)
                    { Identity = new DeviceIdentity(DeviceIdentityKind.Fcs), Pipe = d.FcsOwner?.Connection }
                    .Detail(Firmware(data.Fcs.FwVersionText)));

            // Presence, not connection: the lane only opens the port while motion runs.
            if (plugin.IsMotionPresent)
                rows.Add(new Draft(DeviceStatusKeys.Motion, "Motion Controller", MozaDeviceCategory.Motion)
                    { TrafficPipe = plugin.MotionController?.Connection }
                    .Detail(Firmware(plugin.MotionController?.Snapshot().FirmwareVersion)));
        }

        // The pedals behind a lane's host, under its row in pedal order: units
        // chained to it, and passive pedals wired into it. A chained unit the
        // host heartbeat reaches but that hasn't answered, or that answers but
        // holds no pedal yet, can't be configured: Identifying.
        private static void AddMBoosterPedals(MozaMBoosterRegistry registry, MBoosterDeviceController c,
            List<(byte dev, int axis, string? serial, string? model, bool answered)> units,
            MBoosterDeviceSettings? settings, Draft host, List<byte> hostIds, List<Draft> rows)
        {
            var pedals = new List<(int axis, Draft row)>();
            for (int i = 1; i < units.Count; i++)
            {
                var u = units[i];
                var r = new Draft(DeviceStatusKeys.MBoosterPedal(c.Identity, u.axis >= 0 ? "ax" + u.axis : "0x" + u.dev.ToString("x2")),
                        Strings.TabHeader_MBooster, MozaDeviceCategory.MBooster)
                {
                    Tab = DeviceStatusTab.MBooster,
                    Parent = host,
                    Art = DeviceDefinitionDeployer.MBoosterThumbnailKey,
                };
                r.Detail(PedalRoleName(c, u.axis, settings));
                if (u.dev != 0)
                {
                    r.Detail(Firmware(c.FirmwareVersionText(u.dev)));
                    r.TrafficPipe = c.Connection;
                    r.TrafficIds = new[] { u.dev };
                    hostIds.Remove(u.dev);
                }
                if (u.dev == 0 || !u.answered || u.axis < 0) r.Raise(DeviceStatusState.Identifying);
                pedals.Add((u.axis, r));
            }

            // Placement types, as the tabs use: last session's until live ones land.
            var types = c.TabAxisTypes;
            if (types != null)
                foreach (int a in c.ConnectedAxisIndices())
                {
                    if (a >= types.Length || types[a] != 2) continue;
                    var r = new Draft(DeviceStatusKeys.MBoosterPedal(c.Identity, "passive" + a),
                            Strings.DeviceName_PassivePedal, MozaDeviceCategory.MBooster)
                    {
                        Tab = registry.IsPedalsTabPassive(c, a) ? DeviceStatusTab.Pedals : DeviceStatusTab.MBooster,
                        Parent = host,
                        Art = DeviceThumbnails.PassivePedal,
                    };
                    r.Detail(PedalRoleName(c, a, settings));
                    pedals.Add((a, r));
                }

            // Unplaced units last; ties keep build order.
            for (int i = 1; i < pedals.Count; i++)
                for (int j = i; j > 0 && PedalOrder(pedals[j].axis) < PedalOrder(pedals[j - 1].axis); j--)
                    (pedals[j], pedals[j - 1]) = (pedals[j - 1], pedals[j]);
            foreach (var p in pedals) rows.Add(p.row);
        }

        private static int PedalOrder(int axis) => axis < 0 ? int.MaxValue : axis;

        private static string? PedalRoleName(MBoosterDeviceController c, int axis, MBoosterDeviceSettings? settings)
        {
            if (axis < 0) return null;
            switch (c.AxisRole(axis, settings))
            {
                case MBoosterRole.Throttle: return Strings.Option_Throttle;
                case MBoosterRole.Brake: return Strings.Option_Brake;
                case MBoosterRole.Clutch: return Strings.Option_Clutch;
                default: return null;
            }
        }

        // A USB dash is always a CM2; a bridged one is whichever the CM1
        // discriminator settled on.
        private static bool IsCm1Row(AzomPlugin plugin) => !plugin.DashboardUsbConnected && plugin.DashIsCm1;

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
                    { Art = PortArt(p) }.Detail(p.PortName);
                if (MozaSerialConnection.IsPortHeld(p.PortName) || settling)
                {
                    r.Raise(DeviceStatusState.Identifying);
                }
                else
                {
                    r.Raise(DeviceStatusState.NotConnected);
                    if (DeviceIoGate.IsHeldFor(DeviceIoHold.FirmwareUpdate))
                        r.Messages.Add(Strings.DeviceStatus_FirmwareUpdate);
                    else if (!plugin.ConnectionEnabled)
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
                case MozaDeviceCategory.Wheelbase: return Strings.DeviceName_Wheelbase;
                case MozaDeviceCategory.Pedals: return Strings.TabHeader_Pedals;
                case MozaDeviceCategory.Handbrake: return Strings.TabHeader_Handbrake;
                case MozaDeviceCategory.Shifter:
                    return MozaUsbIds.IsShifterSgpPid(p.Pid) ? Strings.TabHeader_ShifterSgp : Strings.TabHeader_ShifterHgp;
                case MozaDeviceCategory.Hub: return "Universal Hub";
                case MozaDeviceCategory.Dashboard: return WithoutBrand(DeviceDefinitionDeployer.DashCm2DeviceName);
                case MozaDeviceCategory.Ab9: return MozaUsbIds.ActiveShifterShortName("0x" + p.Pid.ToString("X4"));
                case MozaDeviceCategory.MBooster: return Strings.TabHeader_MBooster;
                case MozaDeviceCategory.PedalHaptics: return Strings.TabHeader_PedalHaptics;
                case MozaDeviceCategory.Fcs: return WithoutBrand(DeviceDefinitionDeployer.FcsDeviceName);
                default: return Strings.DeviceName_UnknownDevice;
            }
        }

        // A USB-only dash is always a CM2. Pedals have no art here: only the model
        // name they report picks theirs.
        private static string? PortArt(in MozaPortDiscovery.PortInfo p)
        {
            switch (p.Category)
            {
                case MozaDeviceCategory.Handbrake: return DeviceThumbnails.Handbrake;
                case MozaDeviceCategory.Shifter:
                    return MozaUsbIds.IsShifterSgpPid(p.Pid) ? DeviceThumbnails.ShifterSgp : DeviceThumbnails.ShifterHgp;
                case MozaDeviceCategory.Ab9: return PortDeviceName(p);
                case MozaDeviceCategory.Dashboard: return DeviceDefinitionDeployer.DashCm2ThumbnailKey;
                case MozaDeviceCategory.MBooster: return DeviceDefinitionDeployer.MBoosterThumbnailKey;
                case MozaDeviceCategory.PedalHaptics: return DeviceDefinitionDeployer.PedalHapticsThumbnailKey;
                case MozaDeviceCategory.Fcs: return DeviceDefinitionDeployer.FcsThumbnailKey;
                default: return null;
            }
        }

        private static string ShifterCoverKey(bool sgp) => sgp ? "Shifter:SGP" : "Shifter:HGP";

        // ===== Topology =====

        // Each row goes under the row whose device relays its pipe. A row nothing
        // relays shows how it's reached instead: its own port, or via wheelbase/hub
        // while that device has no row.
        private static void PlaceRows(AzomPlugin plugin, List<Draft> rows)
        {
            foreach (var r in rows)
            {
                var pipe = r.Pipe;
                if (pipe == null)
                {
                    r.Route = r.PortLabel;
                    continue;
                }
                if (!pipe.IsConnected) continue;
                foreach (var host in rows)
                {
                    if (ReferenceEquals(host, r) || host.Hosts == null || !host.Hosts(pipe) || IsWithin(host, r)) continue;
                    r.Parent = host;
                    break;
                }
                if (r.Parent == null)
                    r.Route = r.Hosts?.Invoke(pipe) == true ? pipe.LastPortName : RelayOf(plugin, pipe);
            }
        }

        private static bool IsWithin(Draft row, Draft ancestor)
        {
            for (var p = row; p != null; p = p.Parent)
                if (ReferenceEquals(p, ancestor)) return true;
            return false;
        }

        // The hub reports each port's device by bus id. An occupied port labels
        // that device's row: "Port n" under the hub, "Hub port n" on a row reached
        // through another pipe. A port no row matches gets a row of its own;
        // empty ports show nothing.
        private static void AttachHubPorts(MozaData data, List<Draft> rows)
        {
            Draft? hub = null;
            foreach (var r in rows)
            {
                if (r.Key != DeviceStatusKeys.Hub) continue;
                hub = r;
                break;
            }
            if (hub == null) return;

            for (int i = 0; i < data.HubPortDevice.Length; i++)
            {
                int code = data.HubPortDevice[i];
                if (code <= 0) continue;
                int busId = code + 0x10;

                Draft? target = null;
                foreach (var r in rows)
                {
                    if (r.HubPort != null || !ReportsAs(r, busId)) continue;
                    // HGP and SGP report the same id: prefer the one on the hub.
                    if (target == null || (ReferenceEquals(r.Parent, hub) && !ReferenceEquals(target.Parent, hub)))
                        target = r;
                }

                bool onHub = target == null || ReferenceEquals(target.Parent, hub);
                string label = string.Format(onHub ? Strings.DeviceStatus_HubPortFmt : Strings.DeviceStatus_OnHubPortFmt, i + 1);
                int loss = data.HubPortLoss[i];
                if (loss >= 0 && loss < 1000)
                    label += Separator + string.Format(Strings.HubPort_LossFormat, loss / 10.0);

                if (target != null)
                    target.HubPort = label;
                else
                    rows.Add(new Draft(DeviceStatusKeys.HubPort(i + 1), HubPortDeviceName(code), MozaDeviceCategory.Unknown)
                    {
                        Parent = hub,
                        HubPort = label,
                        BusId = busId,
                        TrafficPipe = hub.Pipe,
                        State = DeviceStatusState.Connected,
                        // HGP and SGP share an id; only the handbrake is one product.
                        Art = busId == MozaProtocol.DeviceHandbrake ? DeviceThumbnails.Handbrake : null,
                    });
            }

            // Pedals on the hub's pipe but no numbered port are on its pedal port,
            // whose own connect byte is unresolved (main-hub-0x12.md).
            foreach (var r in rows)
            {
                if (r.Key == DeviceStatusKeys.Pedals && ReferenceEquals(r.Parent, hub) && r.HubPort == null)
                    r.HubPort = Strings.DeviceStatus_HubPedalPort;
            }
        }

        private static bool ReportsAs(Draft r, int busId) =>
            r.BusId != 0
            && (r.BusId == busId
                // The wheel row covers an ES wheel, which answers at its own id.
                || (r.BusId == MozaProtocol.DeviceWheel && busId == MozaProtocol.DeviceEsWheel));

        private static string HubPortDeviceName(int code)
        {
            switch (code + 0x10)
            {
                case MozaProtocol.DeviceBase: return Strings.HubDevice_Wheelbase;
                case MozaProtocol.DeviceDash: return Strings.HubDevice_Dashboard;
                case MozaProtocol.DeviceWheel: return Strings.HubDevice_Wheel;
                case MozaProtocol.DeviceEsWheel: return Strings.HubDevice_EsWheel;
                case MozaProtocol.DevicePedals: return Strings.HubDevice_Pedals;
                case MozaProtocol.DeviceHPattern: return Strings.HubDevice_Shifter;
                case MozaProtocol.DeviceHandbrake: return Strings.TabHeader_Handbrake;
                default: return string.Format(Strings.HubDevice_Unknown, code);
            }
        }

        // Tree order: each row, then its children in build order, one level deeper.
        private static List<DeviceStatusRow> Flatten(List<Draft> rows)
        {
            var children = new Dictionary<Draft, List<Draft>>();
            foreach (var r in rows)
            {
                if (r.Parent == null) continue;
                if (!children.TryGetValue(r.Parent, out var list))
                    children[r.Parent] = list = new List<Draft>();
                list.Add(r);
            }

            var result = new List<DeviceStatusRow>(rows.Count);
            foreach (var r in rows)
                if (r.Parent == null) Emit(r, 0, false, children, result);
            return result;
        }

        private static void Emit(Draft row, int depth, bool isLastChild,
            Dictionary<Draft, List<Draft>> children, List<DeviceStatusRow> result)
        {
            bool hasChildren = children.TryGetValue(row, out var kids);
            result.Add(row.Freeze(depth, isLastChild, hasChildren));
            if (!hasChildren) return;
            for (int i = 0; i < kids.Count; i++)
                Emit(kids[i], depth + 1, i == kids.Count - 1, children, result);
        }

        // ===== Traffic =====

        // The wheel row covers every wheel identity, as ReportsAs does.
        private static readonly byte[] WheelBusIds =
            { MozaProtocol.DeviceWheel15, MozaProtocol.DeviceWheel, MozaProtocol.DeviceEsWheel };

        private static readonly byte[] RoutedPedalHapticsIds = { MozaPedalHapticsProtocol.AddressExtended };

        // A row's graph is the traffic on its open pipe to and from its bus ids.
        // The device at the pipe's end also takes every id no row on that pipe
        // claims (its own main id, probes of absent devices), so all of a pipe's
        // traffic shows somewhere. Rows sharing an id both show it: an mBooster
        // on the pedal port is the pedals.
        private static void AttachTraffic(AzomPlugin plugin, List<Draft> rows)
        {
            var claimed = new Dictionary<MozaSerialConnection, bool[]>();
            var ends = new Dictionary<MozaSerialConnection, Draft>();
            foreach (var r in rows)
            {
                var pipe = TrafficPipeOf(r);
                if (pipe == null || !pipe.IsConnected) continue;
                if (!claimed.TryGetValue(pipe, out var ids)) claimed[pipe] = ids = new bool[256];
                foreach (byte id in BusIdsOf(r)) ids[id] = true;
                if (!ends.ContainsKey(pipe) && IsPipeEnd(plugin, r, pipe, rows)) ends[pipe] = r;
            }

            var history = plugin.DeviceTrafficHistory;
            foreach (var r in rows)
            {
                var pipe = TrafficPipeOf(r);
                if (pipe == null || !pipe.IsConnected) continue;
                var own = BusIdsOf(r);
                var others = claimed[pipe];
                bool end = ends.TryGetValue(pipe, out var e) && ReferenceEquals(e, r);
                var s = history.Take(pipe.Traffic, id => Array.IndexOf(own, (byte)id) >= 0 || (end && !others[id]));
                r.TrafficView = new DeviceStatusTraffic(s.In, s.Out, s.OutLastSecond, s.OutMax);
            }
        }

        private static MozaSerialConnection? TrafficPipeOf(Draft r) => r.TrafficPipe ?? r.Pipe;

        private static byte[] BusIdsOf(Draft r)
        {
            if (r.TrafficIds != null) return r.TrafficIds;
            if (r.BusId == MozaProtocol.DeviceWheel) return WheelBusIds;
            return r.BusId != 0 ? new[] { (byte)r.BusId } : Array.Empty<byte>();
        }

        // The pipe's own device: the row that relays it, or any row on a
        // dedicated lane nothing relays.
        private static bool IsPipeEnd(AzomPlugin plugin, Draft r, MozaSerialConnection pipe, List<Draft> rows)
        {
            if (r.Hosts?.Invoke(pipe) == true) return true;
            if (plugin.IsHubPipe(pipe) || plugin.IsBasePipe(pipe)) return false;
            foreach (var h in rows)
                if (h.Hosts?.Invoke(pipe) == true) return false;
            return true;
        }

        // ===== Wheelbase readouts =====

        private static void AttachBaseTelemetry(AzomPlugin plugin, List<Draft> rows)
        {
            var data = plugin.Data;
            var resolver = plugin.PropertyResolver;
            if (resolver == null || !data.IsBaseConnected) return;
            foreach (var r in rows)
            {
                if (r.Key != DeviceStatusKeys.Base) continue;
                string unit = data.UseFahrenheit ? "°F" : "°C";
                string Temp(int raw) => $"{resolver.ConvertTemp(raw):F0} {unit}";
                var motorC = plugin.TemperatureHistory.TakeMotorC(AzomPlugin.StatusTempSamples, out int motorMaxRaw);
                int limitRaw = Diagnostics.ThermalLimitMonitor.LimitRawFor(data.TempStrategy);
                if (limitRaw == 0) limitRaw = Diagnostics.ThermalLimitMonitor.FullLimitRaw;
                var torque = plugin.TorqueHistory;
                r.BaseTelemetryView = new DeviceStatusBaseTelemetry(
                    motorC, limitRaw / 100.0, Temp(data.MotorTemp),
                    motorMaxRaw >= 0 ? "max " + Temp(motorMaxRaw) : "",
                    torque.Take(AzomPlugin.StatusTorqueSamples), torque.ScaleNm(data.BaseRatedNm),
                    data.LiveTorqueNm, data.LiveTorquePeakNm);
                return;
            }
        }

        // ===== Dashboards =====

        // The FSR V1 and CM1 show fixed built-in pages.
        private static readonly string[] Fsr1Pages = PageNames(Fsr1DisplayEmitter.MaxDashboardIndex + 1);
        private static readonly string[] Cm1Pages =
            PageNames(Cm1DisplayEmitter.MaxDashboardIndex - Cm1DisplayEmitter.MinDashboardIndex + 1);

        private static string[] PageNames(int count)
        {
            var names = new string[count];
            for (int i = 0; i < count; i++) names[i] = $"Dashboard {i + 1}";
            return names;
        }

        private static void AttachDashboards(AzomPlugin plugin, List<Draft> rows)
        {
            foreach (var r in rows)
            {
                if (r.Key != DeviceStatusKeys.Wheel && r.Key != DeviceStatusKeys.Dash) continue;
                r.Dashboards = DashboardsOf(plugin, r.Key);
                r.DashboardView = ReadDashboard(plugin, r.Key);
            }
        }

        /// <summary>The dashboards the wheel or dash row's screen offers, in slot order.</summary>
        private static IReadOnlyList<string> DashboardsOf(AzomPlugin plugin, string key)
        {
            bool dash = key == DeviceStatusKeys.Dash;
            if (dash && IsCm1Row(plugin)) return Cm1Pages;
            if (!dash && plugin.IsFsr1DisplayWheel) return Fsr1Pages;
            if (!dash && !plugin.ShouldDriveDashboard()) return Array.Empty<string>();
            var sender = dash ? plugin.ActiveCm2Sender : plugin.TelemetrySender;
            return sender?.WheelState?.ConfigJsonList ?? Array.Empty<string>();
        }

        /// <summary>What that screen shows now (an idle dashboard included), and whether a switch would go out.</summary>
        public static DeviceStatusDashboard ReadDashboard(AzomPlugin plugin, string key)
        {
            bool dash = key == DeviceStatusKeys.Dash;
            if (dash && IsCm1Row(plugin))
                return new DeviceStatusDashboard(
                    plugin.GetActiveCm1Index() - Cm1DisplayEmitter.MinDashboardIndex, plugin.IsCm1DriverRunning);
            if (!dash && plugin.IsFsr1DisplayWheel)
                return new DeviceStatusDashboard(plugin.GetActiveFsr1Index(), plugin.IsFsr1DriverRunning);

            var names = DashboardsOf(plugin, key);
            TelemetrySender? sender = dash ? plugin.ActiveCm2Sender : plugin.TelemetrySender;
            int slot = sender?.ShowingSlot ?? -1;
            if (slot < 0 || slot >= names.Count)
            {
                // Not reported yet: the saved pick.
                string saved = dash ? plugin.ActiveCm2DashboardName : plugin.ActiveTelemetryProfileName;
                slot = -1;
                for (int i = 0; i < names.Count && slot < 0; i++)
                    if (string.Equals(names[i], saved, StringComparison.OrdinalIgnoreCase)) slot = i;
            }
            return new DeviceStatusDashboard(slot,
                sender != null && sender.CanSendDashboardSwitch && !plugin.IsPendingDashboardApply(dash));
        }

        /// <summary>Switch the row's screen to a dashboard of its list, as the device page's list does.</summary>
        public static void SwitchDashboard(AzomPlugin plugin, DeviceStatusRow row, int index)
        {
            // The device's list may have changed since the row was built.
            var names = DashboardsOf(plugin, row.Key);
            if (index < 0 || index >= names.Count || index >= row.Dashboards.Count
                || !string.Equals(names[index], row.Dashboards[index], StringComparison.Ordinal)) return;

            if (row.Key == DeviceStatusKeys.Dash)
            {
                if (IsCm1Row(plugin))
                {
                    plugin.SetActiveCm1Index(index + Cm1DisplayEmitter.MinDashboardIndex, sendToWheel: true);
                    return;
                }
                plugin.ActiveCm2DashboardName = names[index];
                plugin.SaveSettings();
                plugin.OnCm2DashboardSwitched((uint)index);
            }
            else if (plugin.IsFsr1DisplayWheel)
                plugin.SetActiveFsr1Index(index, sendToWheel: true);
            else
                plugin.SwitchWheelDashboardTo((uint)index, names[index]);
        }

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

        /// <summary>The SimHub device whose page holds a profile list's settings; a connected one first.</summary>
        /// <param name="tab">The list's device tab, which another device's page may hold.</param>
        internal static Guid? SimHubDeviceFor(AzomPlugin plugin, DeviceProfileKind kind, Guid page, DeviceStatusTab tab)
        {
            var host = plugin.DevicePageOf(tab);
            if (host.Kind != DeviceIdentityKind.None)
                return TryReadSimHubDevices(plugin) is { } all ? DeviceOf(all, host) : null;

            bool Holds(string typeId)
            {
                switch (kind)
                {
                    case DeviceProfileKind.Wheel: return WheelDeviceRef.FromDeviceTypeId(typeId)?.DefinitionGuid == page;
                    case DeviceProfileKind.Base:
                        return MozaDeviceConstants.GetBaseModelPrefix(typeId) is { Length: > 0 } prefix
                            && Guid.TryParse(MozaDeviceConstants.ResolveBaseGuid(prefix), out var g) && g == page;
                    case DeviceProfileKind.Dash: return new DeviceIdentity(page == AzomPlugin.Cm1PageGuid ? DeviceIdentityKind.DashCm1 : DeviceIdentityKind.DashCm2).Matches(typeId, forAdd: true);
                    case DeviceProfileKind.Fcs: return new DeviceIdentity(DeviceIdentityKind.Fcs).Matches(typeId, forAdd: true);
                    case DeviceProfileKind.MBooster: return new DeviceIdentity(DeviceIdentityKind.MBooster).Matches(typeId, forAdd: true);
                    default: return false;
                }
            }
            var found = TryReadSimHubDevices(plugin)?.Where(d => Holds(d.TypeId)).OrderByDescending(d => d.Connected).ToList();
            return found?.Count > 0 ? found[0].InstanceId : (Guid?)null;
        }

        // Each row's SimHub device, for Open Device: the one whose page holds the
        // row's tab (pedals on the wheelbase's), else its own.
        private static void LinkSimHubDevices(AzomPlugin plugin, List<SimHubDevice> devices, List<Draft> rows)
        {
            foreach (var r in rows)
            {
                var host = plugin.DevicePageOf(r.Tab);
                r.SimHubInstance = DeviceOf(devices, host.Kind != DeviceIdentityKind.None ? host : r.Identity);
            }
        }

        // An identity's own definition over a legacy shared one, then a connected
        // instance over an idle duplicate.
        private static Guid? DeviceOf(List<SimHubDevice> devices, DeviceIdentity identity)
        {
            if (identity.Kind == DeviceIdentityKind.None) return null;
            int best = -1;
            Guid? pick = null;
            foreach (var dev in devices)
            {
                int score = identity.Matches(dev.TypeId, forAdd: true) ? 2
                    : identity.Matches(dev.TypeId, forAdd: false) ? 0
                    : -1;
                if (score < 0) continue;
                if (dev.Connected) score++;
                if (score <= best) continue;
                best = score;
                pick = dev.InstanceId;
            }
            return pick;
        }

        private static void NameWheelBySimHubDevice(List<SimHubDevice> devices, List<Draft> rows)
        {
            foreach (var r in rows)
            {
                if (r.Identity.Kind != DeviceIdentityKind.Wheel || !r.SimHubInstance.HasValue) continue;
                foreach (var dev in devices)
                    if (dev.InstanceId == r.SimHubInstance.Value && dev.Name.Length != 0)
                    {
                        r.Name = WithoutBrand(dev.Name);
                        break;
                    }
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
                    "simhub:" + dev.InstanceId, WithoutBrand(dev.Name),
                    dev.Enabled ? "" : Strings.DeviceStatus_DisabledInSimHub,
                    DeviceStatusState.Offline, StateText(DeviceStatusState.Offline),
                    Array.Empty<string>(), default, DeviceStatusTab.None, dev.InstanceId,
                    thumbnailKey: DeviceThumbnails.KeyForTypeId(dev.TypeId)));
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

        private const string Brand = "MOZA ";

        // Every row is a MOZA device, so names drop the brand SimHub's device names carry.
        internal static string WithoutBrand(string name) =>
            name.Length > Brand.Length && name.StartsWith(Brand, StringComparison.OrdinalIgnoreCase)
                ? name.Substring(Brand.Length)
                : name;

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

        private static string? Firmware(string? version, string? format = null) =>
            string.IsNullOrEmpty(version) || version == "unknown"
                ? null
                : string.Format(format ?? Strings.DeviceStatus_FirmwareFmt, version);

        private static string? DisplayFirmware(DisplayIdentity display) =>
            Firmware(MozaData.FormatFwVersion(display.DeviceType), Strings.DeviceStatus_DisplayFmt);

        /// <summary>How a device behind a pipe is reached: through the wheelbase,
        /// through the hub, or on its own USB port (a dedicated lane).</summary>
        private static string? RelayOf(AzomPlugin plugin, MozaSerialConnection conn)
        {
            if (plugin.IsHubPipe(conn)) return Strings.DeviceStatus_ViaHub;
            if (plugin.IsBasePipe(conn)) return Strings.DeviceStatus_ViaBase;
            return conn.LastPortName;
        }
    }
}
