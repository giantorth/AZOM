using System;
using System.Collections.Generic;

namespace Azom.UI
{
    /// <summary>
    /// Discriminator for the user-facing footgun banners surfaced under the
    /// top bar of the plugin settings panel. One <see cref="StatusHint"/>
    /// instance per active condition; multiple banners can stack.
    /// </summary>
    internal enum StatusHintKind
    {
        // Registry sees a MOZA device but every Open returns access-denied
        // (PitHouse or another app holds the port).
        PortLockedByOtherApp,
        // A fresh device.json was deployed this session; SimHub must restart
        // before it picks the file up.
        DeviceDefinitionDeployed,
        // Dashboard hardware detected over the wire, but "MOZA CM2 Racing Dash"
        // hasn't been added under SimHub > Devices.
        ProfileNotAddedDash,
        // Wheelbase has an ambient LED strip but "MOZA Wheel Base" hasn't
        // been added under SimHub > Devices.
        ProfileNotAddedBase,
        // A wheel was detected (new or old protocol) and its corresponding
        // model-specific device extension is not active in SimHub.
        ProfileNotAddedWheel,
        // Registry saw the MOZA port but Open can't find it (hot-unplug / pty
        // teardown) — remediation is replug, distinct from PortLockedByOtherApp.
        PortVanished,
        // The device stopped answering at the USB level (write/close/open hung).
        // Remediation is a different USB port/hub or dropping extension cables.
        DeviceUnresponsive,
        // The recovery ladder exhausted its restart budget / hit a terminal park
        // and stopped the telemetry pipeline. Surfaces the park reason + how to retry.
        TelemetryParked,
        // The pipeline parked in a benign DEGRADED state (e.g. a screenless wheel
        // with no display sub-device) — expected, not a failure; calm wording.
        TelemetryDegraded,
        // A wheel on a new-protocol-only id (0x17/0x15) classified old-protocol —
        // a current-generation wheel answering like a legacy one, i.e. outdated
        // firmware. Remediation: update wheel/base firmware in MOZA Pit House.
        WheelFirmwareOutdated,
        // A pedal-haptics unit answered but none of its per-pedal devices has
        // been added under SimHub > Devices.
        ProfileNotAddedPedalHaptics,
        // An mBooster answered with ShakeIt selected, but the mBooster device has
        // not been added under SimHub > Devices.
        ProfileNotAddedMBooster,
        // An FCS is connected but its device has not been added under SimHub > Devices.
        ProfileNotAddedFcs,
        // The motion controller is connected but SimHub's Motion plugin is off.
        MotionPluginDisabled,
        // The motion controller is connected but the active SimHub Motion setup has
        // no MOZA HMA150 output.
        ProfileNotAddedMotion,
        // Host SimHub is older than the minimum the plugin supports.
        SimHubOutdated,
        // Wine/Linux: the user has no read/write permission on a MOZA tty or
        // hidraw node (missing udev rule). Remediation is a udev rule + replug.
        LinuxDeviceAccessDenied,
        // The wheelbase motor was held at its thermal limit at some point since
        // SimHub started, so its force may have been reduced.
        ThermalThrottling,
    }

    /// <summary>
    /// View model for a single status banner. Pure data; equality is by all
    /// fields so the UI refresh tick can short-circuit unchanged renders.
    /// </summary>
    internal sealed class StatusHint : IEquatable<StatusHint>
    {
        public StatusHintKind Kind { get; }
        public string Title { get; }
        public string Body { get; }
        public string? RelatedModel { get; }

        /// <summary>
        /// The Status-tab row this hint belongs to (<see cref="DeviceStatusKeys"/>);
        /// null for plugin-wide hints. The plugin pane folds keyed hints into its
        /// Status tab; device pages show them as banners.
        /// </summary>
        public string? DeviceKey { get; }

        /// <summary>
        /// True for banners whose remediation is a SimHub restart — drives the
        /// "Restart SimHub" button in the hint template. Currently only the
        /// device-definition-deployed banner (a fresh device.json needs a restart
        /// before SimHub loads it). Derived from <see cref="Kind"/>, so it doesn't
        /// participate in equality.
        /// </summary>
        public bool ShowRestartButton => Kind == StatusHintKind.DeviceDefinitionDeployed;

        public StatusHint(StatusHintKind kind, string title, string body, string? relatedModel = null,
            string? deviceKey = null)
        {
            Kind = kind;
            Title = title ?? string.Empty;
            Body = body ?? string.Empty;
            RelatedModel = relatedModel;
            DeviceKey = deviceKey;
        }

        public bool Equals(StatusHint? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            return Kind == other.Kind
                && string.Equals(Title, other.Title, StringComparison.Ordinal)
                && string.Equals(Body, other.Body, StringComparison.Ordinal)
                && string.Equals(RelatedModel, other.RelatedModel, StringComparison.Ordinal)
                && string.Equals(DeviceKey, other.DeviceKey, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj) => obj is StatusHint h && Equals(h);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)Kind;
                hash = (hash * 397) ^ (Title?.GetHashCode() ?? 0);
                hash = (hash * 397) ^ (Body?.GetHashCode() ?? 0);
                hash = (hash * 397) ^ (RelatedModel?.GetHashCode() ?? 0);
                hash = (hash * 397) ^ (DeviceKey?.GetHashCode() ?? 0);
                return hash;
            }
        }

        public static bool ListEquals(IReadOnlyList<StatusHint>? a, IReadOnlyList<StatusHint>? b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a is null || b is null) return false;
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (!a[i].Equals(b[i])) return false;
            }
            return true;
        }
    }
}
