using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows.Media;
using Azom.Devices;

namespace Azom.UI
{
    /// <summary>Row keys shared by <see cref="StatusHint.DeviceKey"/> and <see cref="DeviceStatusRow.Key"/>.</summary>
    internal static class DeviceStatusKeys
    {
        public const string Base = "base";
        public const string Hub = "hub";
        public const string Wheel = "wheel";
        public const string Dash = "dash";
        public const string Pedals = "pedals";
        public const string Handbrake = "handbrake";
        public const string Hgp = "hgp";
        public const string Sgp = "sgp";
        public const string Ab9 = "ab9";
        public const string Stalks = "stalks";
        public const string MBooster = "mbooster";
        public const string PedalHaptics = "s12";
        public const string Fcs = "fcs";
        public const string Motion = "motion";

        /// <summary>A USB port no detected device accounts for.</summary>
        public static string Port(string? portName) => "port:" + (portName ?? "");

        /// <summary>A Universal Hub port (1-based) whose device has no row of its own.</summary>
        public static string HubPort(int port) => "hubport:" + port;

        /// <summary>A chained unit or passive pedal behind the host of mBooster lane <paramref name="lane"/>.</summary>
        public static string MBoosterPedal(string lane, string pedal) => "mbooster-pedal:" + lane + ":" + pedal;
    }

    /// <summary>Row state in rising priority: the highest condition on a row wins.</summary>
    internal enum DeviceStatusState
    {
        Offline,
        // Reported on a hub port; not a device the plugin detects itself.
        Connected,
        Ready,
        NotConnected,
        Identifying,
        Attention,
        NotAdded,
        RestartRequired,
        Error,
    }

    internal enum DeviceStatusSeverity
    {
        Muted,
        Ok,
        Info,
        Warning,
        Error,
    }

    /// <summary>The plugin tab a row opens.</summary>
    internal enum DeviceStatusTab
    {
        None,
        Base,
        Pedals,
        Handbrake,
        Hgp,
        Sgp,
        Ab9,
        Stalks,
        MBooster,
        PedalHaptics,
    }

    internal enum DeviceIdentityKind
    {
        None,
        Base,
        Wheel,
        DashCm1,
        DashCm2,
        PedalHaptics,
        MBooster,
        Fcs,
    }

    /// <summary>Which SimHub device definitions belong to a row, by DeviceTypeID.</summary>
    internal readonly struct DeviceIdentity : IEquatable<DeviceIdentity>
    {
        public readonly DeviceIdentityKind Kind;
        private readonly string? _model;
        // S12: the combined device is the active layout.
        public readonly bool Combined;
        private readonly int _deviceNumber;

        /// <summary>Base: firmware model token. Wheel: firmware model name. Empty while unidentified (and for <c>default</c>).</summary>
        public string Model => _model ?? "";

        /// <summary>Wheel: which device of its model the wheel belongs to (1 for <c>default</c>).</summary>
        public int DeviceNumber => _deviceNumber > WheelDeviceRef.ModelDevice ? _deviceNumber : WheelDeviceRef.ModelDevice;

        public DeviceIdentity(DeviceIdentityKind kind, string? model = null, bool combined = false,
            int deviceNumber = WheelDeviceRef.ModelDevice)
        {
            Kind = kind;
            _model = model;
            Combined = combined;
            _deviceNumber = deviceNumber;
        }

        /// <summary>
        /// True when <paramref name="deviceTypeId"/> is this device's definition.
        /// <paramref name="forAdd"/> leaves out what is claimed but never offered:
        /// the legacy shared wheel/base identities and the S12's inactive layout.
        /// </summary>
        public bool Matches(string deviceTypeId, bool forAdd)
        {
            if (string.IsNullOrEmpty(deviceTypeId)) return false;
            switch (Kind)
            {
                case DeviceIdentityKind.Base:
                {
                    var p = MozaDeviceConstants.GetBaseModelPrefix(deviceTypeId);
                    if (p == null) return false;
                    if (p.Length == 0) return !forAdd;
                    return Model.Length != 0
                        && (string.Equals(p, Model, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(p, BaseModelInfo.ExtractPrefix(Model), StringComparison.OrdinalIgnoreCase));
                }
                case DeviceIdentityKind.Wheel:
                {
                    var device = WheelDeviceRef.FromDeviceTypeId(deviceTypeId);
                    if (device == null) return false;
                    if (!device.IsModelSpecific) return !forAdd;
                    if (Model.Length == 0 || device.Number != DeviceNumber) return false;
                    // Same rule as AzomPlugin.IsWheelDeviceExtensionActive.
                    return string.Equals(device.Prefix, WheelModelInfo.ExtractPrefix(Model), StringComparison.OrdinalIgnoreCase);
                }
                case DeviceIdentityKind.DashCm1:
                    return MozaDeviceConstants.IsDashCm1Device(deviceTypeId);
                case DeviceIdentityKind.DashCm2:
                    return MozaDeviceConstants.IsDashCm2Device(deviceTypeId);
                case DeviceIdentityKind.PedalHaptics:
                    if (!forAdd) return MozaDeviceConstants.IsPedalHapticsDevice(deviceTypeId);
                    return Combined
                        ? MozaDeviceConstants.IsPedalHapticsCombinedDevice(deviceTypeId)
                        : MozaDeviceConstants.PedalHapticsPedalFor(deviceTypeId) != 0;
                case DeviceIdentityKind.MBooster:
                    return MozaDeviceConstants.IsMBoosterShakeItDevice(deviceTypeId);
                case DeviceIdentityKind.Fcs:
                    return MozaDeviceConstants.IsFcsDevice(deviceTypeId);
                default:
                    return false;
            }
        }

        public bool Equals(DeviceIdentity other) =>
            Kind == other.Kind
            && string.Equals(Model, other.Model, StringComparison.Ordinal)
            && Combined == other.Combined
            && DeviceNumber == other.DeviceNumber;

        public override bool Equals(object? obj) => obj is DeviceIdentity o && Equals(o);

        public override int GetHashCode()
        {
            unchecked
            {
                return ((int)Kind * 397) ^ Model.GetHashCode() ^ (Combined ? 1 : 0) ^ (DeviceNumber << 1);
            }
        }
    }

    /// <summary>
    /// A row's live traffic on the pipe it's reached through. Not part of row
    /// equality: the host copies each tick's values into the bound rows' holders,
    /// so changing rates redraw the graph without re-rendering the list.
    /// </summary>
    internal sealed class DeviceStatusTraffic : INotifyPropertyChanged
    {
        private static readonly double[] NoSamples = new double[0];

        // 115200 baud 8N1 = 10 bits per byte.
        private static readonly double LogLinkCap = Math.Log(1 + Azom.Protocol.MozaProtocol.BaudRate / 10.0);

        /// <summary>The device's pipe is open; otherwise there's no graph.</summary>
        public bool IsActive { get; private set; }
        /// <summary>Oldest first, as a 0..1 share of the link's byte cap on a log
        /// scale: a few bytes a second of polling still shows, and the busiest
        /// device still reads highest.</summary>
        public double[] In { get; private set; } = NoSamples;
        public double[] Out { get; private set; } = NoSamples;
        /// <summary>Outbound rate over the last second.</summary>
        public string OutText { get; private set; } = "";
        /// <summary>Highest <see cref="OutText"/> rate this session; empty until any traffic.</summary>
        public string OutMaxText { get; private set; } = "";

        public event PropertyChangedEventHandler? PropertyChanged;

        public DeviceStatusTraffic() { }

        /// <param name="inBytesPerSec">Bytes/s, oldest first.</param>
        public DeviceStatusTraffic(double[] inBytesPerSec, double[] outBytesPerSec, double outLastSecond, double outMax)
        {
            IsActive = true;
            In = ToLogShare(inBytesPerSec);
            Out = ToLogShare(outBytesPerSec);
            OutText = BandwidthHistory.FormatRate(outLastSecond);
            OutMaxText = outMax > 0 ? $"max {BandwidthHistory.FormatRate(outMax)}" : "";
        }

        private static double[] ToLogShare(double[] bytesPerSec)
        {
            var share = new double[bytesPerSec.Length];
            for (int i = 0; i < share.Length; i++)
                share[i] = Math.Log(1 + Math.Max(0, bytesPerSec[i])) / LogLinkCap;
            return share;
        }

        /// <param name="counter">Also take the rate texts; the host passes it once a second.</param>
        public void CopyFrom(DeviceStatusTraffic other, bool counter)
        {
            bool activityChanged = IsActive != other.IsActive;
            if (activityChanged) { IsActive = other.IsActive; Raise(nameof(IsActive)); }
            if (!ReferenceEquals(In, other.In)) { In = other.In; Raise(nameof(In)); }
            if (!ReferenceEquals(Out, other.Out)) { Out = other.Out; Raise(nameof(Out)); }
            // A row coming back shows a fresh figure, not the one it went idle with.
            if (!counter && !activityChanged) return;
            if (OutText != other.OutText) { OutText = other.OutText; Raise(nameof(OutText)); }
            if (OutMaxText != other.OutMaxText) { OutMaxText = other.OutMaxText; Raise(nameof(OutMaxText)); }
        }

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>
    /// The wheelbase row's live readouts: motor temperature and torque, over the
    /// same minute as the row's traffic graph. Kept out of row equality and
    /// copied in place, as <see cref="DeviceStatusTraffic"/> is.
    /// </summary>
    internal sealed class DeviceStatusBaseTelemetry : INotifyPropertyChanged
    {
        private static readonly double[] NoSamples = new double[0];

        /// <summary>The base is reporting; otherwise nothing shows.</summary>
        public bool IsActive { get; private set; }
        /// <summary>Motor temperature in °C, oldest first; 0 while the base was away.</summary>
        public double[] Motor { get; private set; } = NoSamples;
        /// <summary>The temperature graph's ceiling in °C.</summary>
        public double MotorScale { get; private set; }
        public string MotorText { get; private set; } = "";
        public string MotorMaxText { get; private set; } = "";
        /// <summary>|Torque| in Nm, oldest first.</summary>
        public double[] Torque { get; private set; } = NoSamples;
        /// <summary>The torque graph's ceiling in Nm.</summary>
        public double TorqueScale { get; private set; }
        public string TorqueText { get; private set; } = "";
        public string TorqueMaxText { get; private set; } = "";

        public event PropertyChangedEventHandler? PropertyChanged;

        public DeviceStatusBaseTelemetry() { }

        public DeviceStatusBaseTelemetry(double[] motorC, double motorScaleC, string motorText, string motorMaxText,
            double[] torqueNm, double torqueScaleNm, double torqueNowNm, double torqueMaxNm)
        {
            IsActive = true;
            Motor = motorC;
            MotorScale = motorScaleC;
            MotorText = motorText;
            MotorMaxText = motorMaxText;
            Torque = torqueNm;
            TorqueScale = torqueScaleNm;
            TorqueText = $"{torqueNowNm:F1} Nm";
            TorqueMaxText = torqueMaxNm > 0 ? $"max {torqueMaxNm:F1} Nm" : "";
        }

        public void CopyFrom(DeviceStatusBaseTelemetry other)
        {
            if (IsActive != other.IsActive) { IsActive = other.IsActive; Raise(nameof(IsActive)); }
            // Scales before samples, so each graph's last rebuild has both.
            if (MotorScale != other.MotorScale) { MotorScale = other.MotorScale; Raise(nameof(MotorScale)); }
            if (!ReferenceEquals(Motor, other.Motor)) { Motor = other.Motor; Raise(nameof(Motor)); }
            if (MotorText != other.MotorText) { MotorText = other.MotorText; Raise(nameof(MotorText)); }
            if (MotorMaxText != other.MotorMaxText) { MotorMaxText = other.MotorMaxText; Raise(nameof(MotorMaxText)); }
            if (TorqueScale != other.TorqueScale) { TorqueScale = other.TorqueScale; Raise(nameof(TorqueScale)); }
            if (!ReferenceEquals(Torque, other.Torque)) { Torque = other.Torque; Raise(nameof(Torque)); }
            if (TorqueText != other.TorqueText) { TorqueText = other.TorqueText; Raise(nameof(TorqueText)); }
            if (TorqueMaxText != other.TorqueMaxText) { TorqueMaxText = other.TorqueMaxText; Raise(nameof(TorqueMaxText)); }
        }

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>
    /// A screen row's dashboard on screen, and whether it can be switched now.
    /// Kept out of row equality and copied in place, as <see cref="DeviceStatusTraffic"/>
    /// is; the list it indexes is the row's <see cref="DeviceStatusRow.Dashboards"/>.
    /// </summary>
    internal sealed class DeviceStatusDashboard : INotifyPropertyChanged
    {
        /// <summary>Index into the row's dashboards; -1 while unknown.</summary>
        public int Selected { get; private set; } = -1;
        public bool CanSwitch { get; private set; }

        public event PropertyChangedEventHandler? PropertyChanged;

        public DeviceStatusDashboard() { }

        public DeviceStatusDashboard(int selected, bool canSwitch)
        {
            Selected = selected;
            CanSwitch = canSwitch;
        }

        public void CopyFrom(DeviceStatusDashboard other)
        {
            if (Selected != other.Selected) { Selected = other.Selected; Raise(nameof(Selected)); }
            if (CanSwitch != other.CanSwitch) { CanSwitch = other.CanSwitch; Raise(nameof(CanSwitch)); }
        }

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>
    /// One line of the Status tab, in tree order: a device's children follow it,
    /// one <see cref="Depth"/> deeper. Immutable apart from <see cref="CanOpenSettings"/>,
    /// which the host sets from its tab visibility before diffing, and
    /// <see cref="Traffic"/>, <see cref="BaseTelemetry"/> and <see cref="Dashboard"/>,
    /// which it updates in place; equality covers every other field so an unchanged list skips the re-render.
    /// </summary>
    internal sealed class DeviceStatusRow : IEquatable<DeviceStatusRow>
    {
        public string Key { get; }
        public string Name { get; }
        public string Detail { get; }
        /// <summary>Firmware of the device's screen, which runs its own; empty elsewhere.</summary>
        public string DisplayDetail { get; }
        public bool HasDisplayDetail => DisplayDetail.Length != 0;
        public DeviceStatusState State { get; }
        public string StateText { get; }
        public IReadOnlyList<string> Messages { get; }
        public DeviceIdentity Identity { get; }
        public DeviceStatusTab Tab { get; }
        /// <summary>The instance in SimHub's Devices list whose page has the device: its own,
        /// or the one it's plugged into (<see cref="AzomPlugin.DevicePageOf"/>).</summary>
        public Guid? SimHubInstanceId { get; }
        /// <summary>Nesting under the device it's reached through; 0 = top level.</summary>
        public int Depth { get; }
        /// <summary>The last child of its parent (the tree connector stops at this row).</summary>
        public bool IsLastChild { get; }
        /// <summary>Rows follow that hang off this one (the connector leaves its picture).</summary>
        public bool HasChildren { get; }
        /// <summary>Product render key (<see cref="DeviceThumbnails"/>); empty when none ships.</summary>
        public string ThumbnailKey { get; }

        public ImageSource? Thumbnail => DeviceThumbnails.Get(ThumbnailKey);

        /// <summary>This row's own holder, never shared, so copying into it touches one row.</summary>
        public DeviceStatusTraffic Traffic { get; }

        /// <summary>Wheelbase row only (inactive elsewhere); own holder, as <see cref="Traffic"/>.</summary>
        public DeviceStatusBaseTelemetry BaseTelemetry { get; }

        /// <summary>The dashboards a device with a screen can show, in slot order; empty elsewhere.</summary>
        public IReadOnlyList<string> Dashboards { get; }
        public bool HasDashboards => Dashboards.Count != 0;

        /// <summary>Own holder, as <see cref="Traffic"/>.</summary>
        public DeviceStatusDashboard Dashboard { get; }

        public DeviceStatusSeverity Severity => SeverityOf(State);

        public MozaControls.StatusTone Tone
        {
            get
            {
                switch (Severity)
                {
                    case DeviceStatusSeverity.Ok: return MozaControls.StatusTone.Green;
                    case DeviceStatusSeverity.Info: return MozaControls.StatusTone.Cyan;
                    case DeviceStatusSeverity.Warning: return MozaControls.StatusTone.Amber;
                    case DeviceStatusSeverity.Error: return MozaControls.StatusTone.Red;
                    default: return MozaControls.StatusTone.Muted;
                }
            }
        }
        public bool CanRestart => State == DeviceStatusState.RestartRequired;
        // A device SimHub has but whose extension isn't running (e.g. disabled) gets
        // Open Device rather than a second Add.
        public bool CanAdd => State == DeviceStatusState.NotAdded && Identity.Kind != DeviceIdentityKind.None
            && !SimHubInstanceId.HasValue;
        public bool CanOpenDevice => SimHubInstanceId.HasValue;
        /// <summary>The state in words; empty where the dot says it all.</summary>
        public string ShownState => State == DeviceStatusState.Ready || State == DeviceStatusState.Offline ? "" : StateText;
        /// <summary><see cref="Detail"/> as it follows <see cref="ShownState"/> on the row's second line.</summary>
        public string DetailAfterState => Detail.Length != 0 && ShownState.Length != 0 ? " · " + Detail : Detail;
        public bool HasSecondLine => Detail.Length != 0 || ShownState.Length != 0;
        public bool HasMessages => Messages.Count != 0;
        public bool IsChild => Depth > 0;
        // DeviceStatusRowTemplate's connector column: each level's picture slot
        // (54 px) sits 43 px right of its parent's, and the column ends 4 px short
        // of it (the child row's left padding), so the stem 12 px in from its end
        // drops from the middle of the parent's slot.
        public double IndentWidth => Depth == 0 ? 0 : 6 + Inset;
        /// <summary>How much narrower than a top-level row the indent leaves this one.</summary>
        public double Inset => 43 * Depth;

        /// <summary>The row's plugin tab exists and is showing.</summary>
        public bool CanOpenSettings { get; set; }

        /// <summary>Clicking the row opens its plugin tab, else its SimHub device page.</summary>
        public bool CanOpen => CanOpenSettings || CanOpenDevice;

        public DeviceStatusRow(string key, string name, string detail, DeviceStatusState state, string stateText,
            IReadOnlyList<string> messages, DeviceIdentity identity, DeviceStatusTab tab, Guid? simHubInstanceId = null,
            int depth = 0, bool isLastChild = false, string? thumbnailKey = null, DeviceStatusTraffic? traffic = null,
            DeviceStatusBaseTelemetry? baseTelemetry = null, IReadOnlyList<string>? dashboards = null,
            DeviceStatusDashboard? dashboard = null, bool hasChildren = false, string? displayDetail = null)
        {
            Key = key ?? "";
            Name = name ?? "";
            Detail = detail ?? "";
            State = state;
            StateText = stateText ?? "";
            Messages = messages ?? Array.Empty<string>();
            Identity = identity;
            Tab = tab;
            SimHubInstanceId = simHubInstanceId;
            Depth = depth;
            IsLastChild = isLastChild;
            HasChildren = hasChildren;
            DisplayDetail = displayDetail ?? "";
            ThumbnailKey = thumbnailKey ?? "";
            Traffic = traffic ?? new DeviceStatusTraffic();
            BaseTelemetry = baseTelemetry ?? new DeviceStatusBaseTelemetry();
            Dashboards = dashboards ?? Array.Empty<string>();
            Dashboard = dashboard ?? new DeviceStatusDashboard();
        }

        public static DeviceStatusSeverity SeverityOf(DeviceStatusState state)
        {
            switch (state)
            {
                case DeviceStatusState.Connected:
                case DeviceStatusState.Ready: return DeviceStatusSeverity.Ok;
                case DeviceStatusState.Identifying: return DeviceStatusSeverity.Info;
                case DeviceStatusState.Attention:
                case DeviceStatusState.NotAdded:
                case DeviceStatusState.RestartRequired: return DeviceStatusSeverity.Warning;
                case DeviceStatusState.Error: return DeviceStatusSeverity.Error;
                default: return DeviceStatusSeverity.Muted;
            }
        }

        public bool Equals(DeviceStatusRow? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            if (!(string.Equals(Key, other.Key, StringComparison.Ordinal)
                  && string.Equals(Name, other.Name, StringComparison.Ordinal)
                  && string.Equals(Detail, other.Detail, StringComparison.Ordinal)
                  && string.Equals(DisplayDetail, other.DisplayDetail, StringComparison.Ordinal)
                  && State == other.State
                  && string.Equals(StateText, other.StateText, StringComparison.Ordinal)
                  && Identity.Equals(other.Identity)
                  && Tab == other.Tab
                  && SimHubInstanceId == other.SimHubInstanceId
                  && Depth == other.Depth
                  && IsLastChild == other.IsLastChild
                  && HasChildren == other.HasChildren
                  && string.Equals(ThumbnailKey, other.ThumbnailKey, StringComparison.Ordinal)
                  && CanOpenSettings == other.CanOpenSettings
                  && SameTexts(Messages, other.Messages)
                  && SameTexts(Dashboards, other.Dashboards)))
                return false;
            return true;
        }

        private static bool SameTexts(IReadOnlyList<string> a, IReadOnlyList<string> b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
            return true;
        }

        public override bool Equals(object? obj) => obj is DeviceStatusRow r && Equals(r);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = Key.GetHashCode();
                hash = (hash * 397) ^ (int)State;
                hash = (hash * 397) ^ Name.GetHashCode();
                return hash;
            }
        }

        public static bool ListEquals(IReadOnlyList<DeviceStatusRow>? a, IReadOnlyList<DeviceStatusRow>? b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a is null || b is null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (!a[i].Equals(b[i])) return false;
            return true;
        }
    }

    /// <summary>The Status tab's two lists plus the count the badge and plugin-pane banner show.</summary>
    internal sealed class DeviceStatusReport
    {
        public IReadOnlyList<DeviceStatusRow> Devices { get; }
        public IReadOnlyList<DeviceStatusRow> Offline { get; }

        /// <summary>Rows needing the user: warnings and errors.</summary>
        public int AttentionCount { get; }
        public bool HasError { get; }

        public DeviceStatusReport(IReadOnlyList<DeviceStatusRow> devices, IReadOnlyList<DeviceStatusRow> offline)
        {
            Devices = devices;
            Offline = offline;
            foreach (var r in devices)
            {
                var sev = r.Severity;
                if (sev >= DeviceStatusSeverity.Warning) AttentionCount++;
                if (sev == DeviceStatusSeverity.Error) HasError = true;
            }
        }
    }
}
