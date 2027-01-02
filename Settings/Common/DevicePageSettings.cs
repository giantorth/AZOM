using Newtonsoft.Json;

namespace Azom.Settings
{
    /// <summary>
    /// What the plugin keeps per SimHub device page (a wheel page, <c>Cm2PageGuid</c>,
    /// <c>Cm1PageGuid</c>, a dash, base or FCS page) and shares across every profile: a
    /// property of the device, not of the game. A null member is "no opinion" (the device
    /// keeps what it holds, or the default applies), never an explicit off. Held by
    /// <see cref="AzomPluginSettings.DevicePages"/>.
    /// </summary>
    [JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)]
    public sealed class DevicePageSettings
    {
        /// <summary>Wheel: the mzdash folder library, one per physical wheel.</summary>
        public string? MzdashFolder { get; set; }

        /// <summary>Wheel, and <c>Cm2PageGuid</c> for the dash pipeline: dashboard telemetry
        /// runs. Which dashboard, and which mzdash, stay on the profile.</summary>
        public bool? TelemetryEnabled { get; set; }

        /// <summary>Wheel sleep light: mode, timeout, speed, colour. A firmware preference.</summary>
        public WheelSleepSettings? Sleep { get; set; }

        /// <summary>Wheel idle effects and speeds for the telemetry-area RPM LEDs, buttons and
        /// knob (cmd 0x1D [group], cmd 0x1E [group] [BE u16 ms]).</summary>
        public WheelIdleSettings? Idle { get; set; }

        /// <summary>Wheel multi-mode thumb dial (cmd 0x28 + session FF kind=18 labels).</summary>
        public WheelMultiDialSettings? MultiDial { get; set; }

        /// <summary>Steering Wheel Inertia (hands-off protection, base cmd 0x13, raw
        /// 100..4000). It describes the rim, so it follows the attached wheel; the Hands-off
        /// Protection toggle stays on the profile. Absent: the base keeps its stored value.</summary>
        public int? NaturalInertia { get; set; }

        /// <summary>Wheel LED settings shared by every profile, for the RPM / Buttons / Knobs
        /// tabs whose "Global settings" toggle is on (the toggles live here too). Absent:
        /// every tab uses the active device profile.</summary>
        public WheelGlobalLedSettings? GlobalLed { get; set; }

        /// <summary>Wheelbase ambient LED settings. Absent: not taken over from the base's
        /// profile yet (<c>DeviceProfileCoordinator.BaseAmbient</c>).</summary>
        public BaseAmbientSettings? BaseAmbient { get; set; }

        /// <summary>FSR V1: the active built-in dashboard index (0..18), selected with the
        /// group-0x32 cmd-0x81 write and reported back by the wheel. Absent: 0.</summary>
        public int? Fsr1ActiveDashboard { get; set; }

        /// <summary>CM1: the selected dashboard page (1-based), set with the 0x32/0x81 select
        /// and reported back by the dash's Param-6 log. Absent: 1.</summary>
        public int? Cm1ActiveDashboard { get; set; }

        /// <summary>The dashboard shown while no game runs, a name from the device's list.
        /// Absent: off. See <c>IdleDashboardCoordinator</c>.</summary>
        public string? IdleDashboard { get; set; }

        /// <summary>Index form of <see cref="IdleDashboard"/> for the fixed-page screens:
        /// FSR V1 (0..18) and CM1 (1-based).</summary>
        public int? IdleDashboardIndex { get; set; }

        /// <summary>The idle dashboard also shows in game while not driving (paused, menus,
        /// replay, spectating). Absent: only while no game runs.</summary>
        public bool? IdleDashboardWhenNotDriving { get; set; }

        /// <summary>Tier-def wheel, CM2: a dashboard or page change made on the device is
        /// saved to its profile. Absent: it lasts until the profile's dashboard is applied.</summary>
        public bool? SaveOnDeviceChanges { get; set; }

        /// <summary>Wheel, CM2, CM1: screen brightness (0..100) and standby time in minutes.
        /// Absent: not taken over from the device's profile yet
        /// (<c>DeviceProfileCoordinator.ScreenSettings</c>).</summary>
        public int? ScreenBrightness { get; set; }
        /// <inheritdoc cref="ScreenBrightness"/>
        public int? ScreenStandbyMin { get; set; }

        /// <summary>Dash, base and FCS pages: SimHub's device JSON has been drained into the
        /// profiles (<c>HardwareApplier.DrainExtensionOnce</c>), the per-page form of
        /// <see cref="AzomPluginSettings.WheelExtensionDrained"/>.</summary>
        public bool? ExtensionDrained { get; set; }

        /// <summary>No member set.</summary>
        [JsonIgnore]
        internal bool IsEmpty =>
            MzdashFolder == null && TelemetryEnabled == null && Sleep == null && Idle == null
            && MultiDial == null && NaturalInertia == null && GlobalLed == null && BaseAmbient == null
            && Fsr1ActiveDashboard == null && Cm1ActiveDashboard == null && IdleDashboard == null
            && IdleDashboardIndex == null && IdleDashboardWhenNotDriving == null
            && SaveOnDeviceChanges == null
            && ScreenBrightness == null && ScreenStandbyMin == null && ExtensionDrained == null;
    }
}
