using System;
using System.Collections.Generic;
using Azom.Devices;
using Azom.Protocol;
using Azom.Resources;

namespace Azom.UI
{
    /// <summary>
    /// Pure function over current plugin state that produces the list of
    /// banners shown under the top bar. Called every 500 ms on the UI
    /// refresh tick; the caller diffs the result so unchanged sets don't
    /// rebuild the visual tree. Severity-sorted (port-locked first,
    /// restart notice second, profile-not-added last). Device-specific hints
    /// carry a <see cref="StatusHint.DeviceKey"/>: device pages show them as
    /// banners, the plugin pane in its Status tab (<see cref="DeviceStatusBuilder"/>).
    /// </summary>
    internal static class StatusHintBuilder
    {
        // Allow at least 3 s of plugin lifetime before surfacing the
        // port-in-use banner. Combined with the >= 2 ConsecutiveOpenFailures
        // debounce, this prevents a single transient open failure during
        // plug-in from flashing a misleading banner.
        private static readonly TimeSpan PortLockedSettling = TimeSpan.FromSeconds(3);

        // Allow at least 5 s before surfacing profile-not-added banners.
        // SimHub instantiates device extensions shortly after the plugin
        // Init; this margin keeps the banners off during the cold-start
        // race between probe responses and extension Init calls.
        private static readonly TimeSpan ProfileNotAddedSettling = TimeSpan.FromSeconds(5);

        private const string MinimumSimHubVersion = "9.12.0";

        private static bool s_simHubOutdatedChecked;
        private static bool s_simHubOutdated;

        // Compared with SimHub's own VersionParser so betas sort below their
        // release, matching how the host gates device-definition minimums.
        private static bool IsSimHubOutdated
        {
            get
            {
                if (s_simHubOutdatedChecked) return s_simHubOutdated;
                try
                {
                    var host = SimHub.Plugins.Configuration.SimHubVersion;
                    if (host == null) return false;
                    s_simHubOutdated = host.CompareToVersion(MinimumSimHubVersion) < 0;
                }
                catch { s_simHubOutdated = false; }
                s_simHubOutdatedChecked = true;
                return s_simHubOutdated;
            }
        }

        public static IReadOnlyList<StatusHint> Build(AzomPlugin plugin, DateTime nowUtc)
        {
            if (plugin == null) return Array.Empty<StatusHint>();

            var list = new List<StatusHint>();
            var elapsed = nowUtc - plugin.StartupUtc;

            // Rule 0: SimHubOutdated. Unknown host version → no banner.
            if (IsSimHubOutdated)
            {
                list.Add(new StatusHint(
                    StatusHintKind.SimHubOutdated,
                    Strings.Banner_SimHubOutdated_Title,
                    string.Format(Strings.Banner_SimHubOutdated_BodyFmt,
                        DiagnosticsTextBuilder.GetSimHubVersion(), MinimumSimHubVersion)));
            }
            var detection = plugin.DetectionState;
            var connection = plugin.Connection;
            var data = plugin.Data;

            // Rule 0b: LinuxDeviceAccessDenied — the Linux user can't open a MOZA
            // tty (no connection) or hidraw node (winebus drops the device, so
            // inputs are missing). hidraw only counts while the HID reader lacks
            // that PID: winebus may still reach it through evdev.
            var access = LinuxDeviceAccess.Current;
            if (access.Nodes.Count > 0)
            {
                var openHid = plugin.HidReader?.OpenPidsSnapshot() ?? Array.Empty<ushort>();
                var ttys = new List<string>();
                var hids = new List<string>();
                foreach (var n in access.Nodes)
                {
                    if (!n.Denied) continue;
                    string label = n.Name.Length > 0 ? $"{n.Name} ({n.DevPath})" : n.DevPath;
                    if (n.Kind == LinuxNodeKind.Tty) ttys.Add(label);
                    else if (MozaHidReader.ReadsPid(n.Pid) && Array.IndexOf(openHid, n.Pid) < 0) hids.Add(label);
                }
                if (ttys.Count > 0 || hids.Count > 0)
                {
                    var body = new List<string>();
                    var subsystems = new List<string>();
                    if (ttys.Count > 0)
                    {
                        body.Add(string.Format(Strings.Banner_LinuxAccess_TtyFmt, string.Join(", ", ttys)));
                        subsystems.Add("tty");
                    }
                    if (hids.Count > 0)
                    {
                        body.Add(string.Format(Strings.Banner_LinuxAccess_HidFmt, string.Join(", ", hids)));
                        subsystems.Add("hidraw");
                    }
                    body.Add(string.Format(Strings.Banner_LinuxAccess_FixFmt, string.Join(", ", subsystems)));
                    list.Add(new StatusHint(
                        StatusHintKind.LinuxDeviceAccessDenied,
                        Strings.Banner_LinuxAccess_Title,
                        string.Join(" ", body)));
                }
            }

            // Rule 1: PortLockedByOtherApp
            // Hardware visible in the OS registry (or the failing port is the
            // saved MOZA port the probe fallback retried) AND open keeps failing
            // with access-denied AND we're not connected. The double-failure
            // debounce (>= 2) prevents a single transient open failure from
            // flashing the banner. Not when rule 0b already explains the denial.
            if (elapsed >= PortLockedSettling
                && connection != null
                && !(data?.IsConnected ?? false)
                && connection.ConsecutiveOpenFailures >= 2
                && connection.LastFailure.Kind == ConnectionFailureKind.AccessDenied
                && !access.IsTtyDenied(connection.LastFailure.PortName ?? "")
                && (connection.LastFailure.FromProbe || MozaPortDiscovery.Instance.Enumerate().Count >= 1))
            {
                var port = connection.LastFailure.PortName ?? Strings.Banner_PortFallbackName;
                list.Add(new StatusHint(
                    StatusHintKind.PortLockedByOtherApp,
                    Strings.Banner_PortLocked_Title,
                    string.Format(Strings.Banner_PortLocked_Body, port),
                    deviceKey: DeviceStatusKeys.Port(connection.LastFailure.PortName)));
            }

            // Rule 1b: PortVanished — registry saw the port but Open can't find it
            // (hot-unplug / Wine pty teardown). Distinct remediation from
            // access-denied: replug, not close-another-app. Not for probe-path
            // failures: a missing saved port is just a powered-off device.
            if (elapsed >= PortLockedSettling
                && connection != null
                && !(data?.IsConnected ?? false)
                && connection.ConsecutiveOpenFailures >= 2
                && connection.LastFailure.Kind == ConnectionFailureKind.PortVanished
                && !connection.LastFailure.FromProbe)
            {
                var port = connection.LastFailure.PortName ?? Strings.Banner_PortFallbackName;
                list.Add(new StatusHint(
                    StatusHintKind.PortVanished,
                    Strings.Banner_PortVanished_Title,
                    string.Format(Strings.Banner_PortVanished_Body, port),
                    deviceKey: DeviceStatusKeys.Port(connection.LastFailure.PortName)));
            }

            // Rule 1b2: DeviceUnresponsive — a write/close/open on the port hung.
            // No open-failure debounce: the stuck call isn't retried, so the
            // counter stays at 0–1, and the hang thresholds are already seconds.
            if (elapsed >= PortLockedSettling
                && connection != null
                && !(data?.IsConnected ?? false)
                && connection.LastFailure.Kind == ConnectionFailureKind.DeviceUnresponsive)
            {
                var port = connection.LastFailure.PortName ?? Strings.Banner_PortFallbackName;
                list.Add(new StatusHint(
                    StatusHintKind.DeviceUnresponsive,
                    Strings.Banner_DeviceUnresponsive_Title,
                    string.Format(Strings.Banner_DeviceUnresponsive_Body, port),
                    deviceKey: DeviceStatusKeys.Port(connection.LastFailure.PortName)));
            }

            // Rule 1c: TelemetryParked — the recovery ladder exhausted its restart
            // budget (or hit a terminal park) and stopped the telemetry pipeline.
            // Surface WHY (the verbatim park reason) and how to retry.
            var sender = plugin.TelemetrySender;
            if (sender != null && sender.Phase == global::Azom.Telemetry.PipelinePhase.Parked)
            {
                var rec = sender.Recovery;
                string? reason = rec?.ParkReason;
                if (rec?.ParkIsDegraded ?? false)
                {
                    // Benign degraded state (e.g. screenless wheel) — calm wording,
                    // no "failure", no "toggle to retry" nag.
                    list.Add(new StatusHint(
                        StatusHintKind.TelemetryDegraded,
                        Strings.Banner_TelemetryDegraded_Title,
                        (string.IsNullOrEmpty(reason) ? "" : reason + " ")
                        + Strings.Banner_TelemetryDegraded_Body));
                }
                else
                {
                    list.Add(new StatusHint(
                        StatusHintKind.TelemetryParked,
                        Strings.Banner_TelemetryParked_Title,
                        (string.IsNullOrEmpty(reason) ? "" : reason + " ")
                        + Strings.Banner_TelemetryParked_Body));
                }
            }

            // Rule 1d: WheelFirmwareOutdated — a wheel on a new-protocol-only id
            // (0x17/0x15) classified old-protocol: a current-generation wheel
            // answering like a legacy one, which points at outdated firmware.
            // The session stays old-protocol (limited features) until the user
            // updates firmware in MOZA Pit House, so keep the banner up while
            // the condition holds. Named with the wheel's friendly name once the
            // model resolves; generic wording before that.
            if (detection.NewWheelActingOldProtocol
                && detection.OldWheelDetected
                && (data?.IsConnected ?? false))
            {
                var advisoryModel = detection.NewWheelActingOldModel;
                string subject = string.IsNullOrEmpty(advisoryModel)
                    ? Strings.Banner_WheelFwOutdated_GenericSubject
                    : "MOZA " + WheelModelInfo.GetFriendlyName(WheelModelInfo.ExtractPrefix(advisoryModel));
                list.Add(new StatusHint(
                    StatusHintKind.WheelFirmwareOutdated,
                    Strings.Banner_WheelFwOutdated_Title,
                    string.Format(Strings.Banner_WheelFwOutdated_BodyFmt, subject),
                    relatedModel: string.IsNullOrEmpty(advisoryModel) ? null : advisoryModel,
                    deviceKey: DeviceStatusKeys.Wheel));
            }

            // Rule 1e: ThermalThrottling — stays up after cooldown, until SimHub restarts.
            int thermalLimitRaw = AzomPlugin.ThermalLimit.ReachedLimitRaw;
            if (thermalLimitRaw > 0 && detection.BaseDetected && data != null && plugin.PropertyResolver != null)
            {
                string limit = $"{plugin.PropertyResolver.ConvertTemp(thermalLimitRaw):F0} {(data.UseFahrenheit ? "°F" : "°C")}";
                list.Add(new StatusHint(
                    StatusHintKind.ThermalThrottling,
                    Strings.Banner_ThermalThrottling_Title,
                    string.Format(Strings.Banner_ThermalThrottling_BodyFmt, limit),
                    deviceKey: DeviceStatusKeys.Base));
            }

            // Rule 2: DeviceDefinitionDeployed (existing behaviour, kept verbatim)
            if (plugin.DeviceDefinitionDeployed)
            {
                list.Add(new StatusHint(
                    StatusHintKind.DeviceDefinitionDeployed,
                    Strings.Banner_RestartSimHub_Title,
                    Strings.Banner_RestartSimHub_Body));
            }

            // Rules 3-5: profile-not-added. Suppressed when DeviceDefinitionDeployed
            // is true so we don't double-up "restart" and "add device" in the
            // same session — the user can't add anything until SimHub restarts.
            bool profileGate = elapsed >= ProfileNotAddedSettling
                            && !plugin.DeviceDefinitionDeployed
                            && (data?.IsConnected ?? false);

            if (profileGate)
            {
                // Rule 3: ProfileNotAddedDash. A USB dash is always a CM2; a bridged
                // one is whichever the CM1 discriminator settled on.
                if (detection.DashDetected && !AzomPlugin.DashDeviceExtensionActive)
                {
                    string dashDeviceName = plugin.DashIsCm1 && !plugin.DashboardUsbConnected
                        ? Devices.Extensions.DeviceDefinitionDeployer.DashCm1DeviceName
                        : Devices.Extensions.DeviceDefinitionDeployer.DashCm2DeviceName;
                    list.Add(new StatusHint(
                        StatusHintKind.ProfileNotAddedDash,
                        string.Format(Strings.Banner_ProfileNotAdded_TitleFmt, dashDeviceName),
                        string.Format(Strings.Banner_ProfileNotAddedDash_Body, dashDeviceName),
                        deviceKey: DeviceStatusKeys.Dash));
                }

                // Rule 4: ProfileNotAddedBase. Wheelbase definitions are
                // per model now, so name the one the user actually has to add;
                // fall back to the legacy shared name while the model is unknown.
                bool baseDeviceExpected =
                    detection.BaseAmbientLedSupported || plugin.WheelbaseWantsShakeItHaptics;
                if (baseDeviceExpected && !AzomPlugin.BaseAmbientDeviceExtensionActive)
                {
                    var basePrefix = Devices.BaseModelInfo.ExtractPrefix(plugin.Data?.BaseModelName);
                    string baseDeviceName = basePrefix.Length != 0
                        ? "MOZA " + Devices.BaseModelInfo.GetFriendlyName(basePrefix)
                        : "MOZA Wheel Base";
                    list.Add(new StatusHint(
                        StatusHintKind.ProfileNotAddedBase,
                        string.Format(Strings.Banner_ProfileNotAdded_TitleFmt, baseDeviceName),
                        string.Format(Strings.Banner_ProfileNotAddedBase_Body, baseDeviceName),
                        deviceKey: DeviceStatusKeys.Base));
                }

                // Rule 5: ProfileNotAddedWheel
                // Old-protocol wheels share a single template ("MOZA Old Protocol Wheel"),
                // so model-prefix lookup is bypassed in that path; we fall back to the
                // global DeviceExtensionActive flag, which the old-proto extension also
                // toggles when its Init fires.
                bool wheelDetected = detection.NewWheelDetected || detection.OldWheelDetected;
                var model = detection.LastKnownWheelModel;
                // Reaching here with a resolved model means a model-specific
                // "MOZA <model>" device was deployed — for new-protocol wheels AND
                // for an identified old wheel like ES (id 0x18). Use the
                // model-specific extension + friendly name in both cases. A generic
                // model-less old wheel never gets here (its model is empty) and is
                // covered by the shared old-proto device's own status path.
                // The rim's own device: "MOZA CS Pro #2" for a second CS Pro. None
                // while its device is pending (multiple wheels per model).
                var attached = wheelDetected && !string.IsNullOrEmpty(model) ? plugin.GetCurrentWheelDevice() : null;
                if (attached != null)
                {
                    bool active = plugin.IsWheelDeviceExtensionActive(model, attached.Number);
                    var prefix = WheelModelInfo.ExtractPrefix(model);
                    string friendly = WheelModelInfo.GetFriendlyName(prefix);

                    if (!active)
                    {
                        var wheelDeviceName = Devices.Extensions.DeviceDefinitionDeployer.WheelDeviceName(friendly, attached.Number);
                        list.Add(new StatusHint(
                            StatusHintKind.ProfileNotAddedWheel,
                            string.Format(Strings.Banner_ProfileNotAdded_TitleFmt, wheelDeviceName),
                            string.Format(Strings.Banner_ProfileNotAddedWheel_Body, wheelDeviceName, model),
                            relatedModel: model,
                            deviceKey: DeviceStatusKeys.Wheel));
                    }
                }
            }

            // Rule 6: ProfileNotAddedPedalHaptics. Outside profileGate's
            // IsConnected term: a USB unit doesn't need the wheelbase. One
            // banner for the unit, cleared once ANY pedal device is added —
            // leaving out a pedal with no motor is a valid setup.
            if (elapsed >= ProfileNotAddedSettling
                && !plugin.DeviceDefinitionDeployed
                && plugin.PedalHapticsRoutedToShakeIt
                && plugin.PedalHapticsRegistry?.AnyDetected == true
                && !plugin.PedalHapticsDeviceExtensionActive)
            {
                list.Add(new StatusHint(
                    StatusHintKind.ProfileNotAddedPedalHaptics,
                    Strings.Banner_ProfileNotAddedPedalHaptics_Title,
                    string.Format(Strings.Banner_ProfileNotAddedPedalHaptics_Body,
                        plugin.PedalHapticsCombined
                            ? Devices.Extensions.DeviceDefinitionDeployer.PedalHapticsCombinedDeviceName
                            : "MOZA S12 " + MozaPedalHapticsProtocol.PedalLabel((byte)PedalHapticsPedal.Throttle)
                              + " / " + MozaPedalHapticsProtocol.PedalLabel((byte)PedalHapticsPedal.Brake)
                              + " / " + MozaPedalHapticsProtocol.PedalLabel((byte)PedalHapticsPedal.Clutch)),
                    deviceKey: DeviceStatusKeys.PedalHaptics));
            }

            // Rule 6b: ProfileNotAddedMBooster. Same shape as rule 6.
            if (elapsed >= ProfileNotAddedSettling
                && !plugin.DeviceDefinitionDeployed
                && plugin.MBoosterRoutedToShakeIt
                && plugin.IsMBoosterDetected
                && !plugin.MBoosterDeviceExtensionActive)
            {
                list.Add(new StatusHint(
                    StatusHintKind.ProfileNotAddedMBooster,
                    Strings.Banner_ProfileNotAddedMBooster_Title,
                    string.Format(Strings.Banner_ProfileNotAddedMBooster_Body,
                        Devices.Extensions.DeviceDefinitionDeployer.MBoosterShakeItDeviceName),
                    deviceKey: DeviceStatusKeys.MBooster));
            }

            // Rule 6c: ProfileNotAddedFcs. Own USB device, so no wheelbase gate.
            if (elapsed >= ProfileNotAddedSettling
                && !plugin.DeviceDefinitionDeployed
                && plugin.IsFcsDetected
                && !AzomPlugin.FcsDeviceExtensionActive)
            {
                const string fcsDeviceName = Devices.Extensions.DeviceDefinitionDeployer.FcsDeviceName;
                list.Add(new StatusHint(
                    StatusHintKind.ProfileNotAddedFcs,
                    string.Format(Strings.Banner_ProfileNotAdded_TitleFmt, fcsDeviceName),
                    string.Format(Strings.Banner_ProfileNotAddedFcs_Body, fcsDeviceName),
                    deviceKey: DeviceStatusKeys.Fcs));
            }

            // Rule 7: the motion controller is on USB but SimHub Motion can't drive it —
            // either the Motion plugin is off or its active setup has no HMA150 output.
            // Presence, not connection: the lane only opens the port while motion runs.
            var motionLane = plugin.MotionController;
            if (elapsed >= ProfileNotAddedSettling
                && motionLane != null
                && motionLane.IsPresent)
            {
                switch (plugin.MotionSetupStatus)
                {
                    case Integration.Motion.MotionSetupStatus.MotionPluginDisabled:
                        list.Add(new StatusHint(
                            StatusHintKind.MotionPluginDisabled,
                            Strings.Banner_MotionPluginDisabled_Title,
                            Strings.Banner_MotionPluginDisabled_Body,
                            deviceKey: DeviceStatusKeys.Motion));
                        break;
                    case Integration.Motion.MotionSetupStatus.OutputNotAdded:
                        list.Add(new StatusHint(
                            StatusHintKind.ProfileNotAddedMotion,
                            Strings.Banner_ProfileNotAddedMotion_Title,
                            Strings.Banner_ProfileNotAddedMotion_Body,
                            deviceKey: DeviceStatusKeys.Motion));
                        break;
                }
            }

            return list;
        }
    }
}
