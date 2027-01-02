using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using System.Windows.Media;
using GameReaderCommon;
using SimHub.Plugins;
using Azom.Devices;
using Azom.Devices.StalksTruckSim;
using Azom.Hardware;
using Azom.Protocol;
using Azom.Resources;
using Azom.Settings;
using Azom.Telemetry;
using Azom.Telemetry.Dashboard;
using Azom.Telemetry.Era;
using Azom.Telemetry.Frames;
using Azom.Telemetry.TileServer;
using Azom.UI.UpdateCheck;
using Timer = System.Timers.Timer;
using Azom.Telemetry.Display;
using Azom.UI;
using Azom.Integration;
using Azom.Devices.MBooster;
using Azom.Devices.Haptics;

namespace Azom
{
    [PluginDescription("Configure MOZA Racing hardware and send SimHub game telemetry to wheel/dashboard RPM LEDs")]
    [PluginAuthor("giantorth")]
    [PluginName("AZOM")]
    public partial class AzomPlugin : IPlugin, IDataPlugin, IWPFSettingsV2
    {
        internal static AzomPlugin? Instance { get; private set; }

        /// <summary>
        /// Folder under %LOCALAPPDATA% for the dashboard cache and previews. Kept
        /// from AZOM 1.x so an upgrade keeps them (tests/simhub-interface pins it).
        /// </summary>
        internal const string LocalDataFolder = "MozaSimHubPlugin";

        // Persistent wire: survives plugin reload on game switch so the
        // wheel never sees the ~10–14s sess=0x09 settle. Disposed only on
        // process exit or on wheel unplug (Init checks "still connected?").
        private static MozaSerialConnection? s_persistentConnection;
        private static TelemetrySender? s_persistentTelemetrySender;
        // One-shot guard so the stale-instance DataUpdate fallback warns once.
        private bool _warnedStaleDataFeed;

        // Auto-standby (idle-timeout Work Mode standby) + the HID-activity
        // baseline that feeds it — see Devices/Common/StandbyCoordinator.cs.
        private StandbyCoordinator? _standby;
        // Speed-triggered damper boost — see Devices/Base/HighSpeedDampingCoordinator.cs.
        private HighSpeedDampingCoordinator? _highSpeedDamping;
        // Per-channel + global-default SimHub property mapping —
        // see Telemetry/Dashboard/ChannelMappingCoordinator.cs.
        private ChannelMappingCoordinator _channelMapping = null!;
        internal ChannelMappingCoordinator ChannelMapping => _channelMapping;

        // True while a game is actively feeding telemetry. The LED keepalive reads
        // this to never let the wheel sleep mid-game; false before Init completes.
        public bool IsGameActive => _standby?.IsGameActive ?? false;

        /// <summary>Auto-standby coordinator. Null until Init constructs it.</summary>
        internal StandbyCoordinator? Standby => _standby;

        /// <summary>Manual work-mode write (1 = standby, 0 = active), read back and
        /// re-sent by the standby coordinator if the base doesn't take it.</summary>
        internal void SetWorkMode(int value)
        {
            if (_standby != null) { _standby.SetWorkMode(value); return; }
            if (_data != null) _data.WorkMode = value;
            _hardwareApplier?.WriteIfBaseConnected("main-set-work-mode", value);
        }

        // AppDomain.ProcessExit registration is one-shot per process. End()
        // intentionally leaves the persistent wire alive across plugin
        // reloads (game switches) — the wheel never sees the 10–14 s
        // sess=0x09 settle, so the next Init reuses an already-engaged
        // session. On full SimHub exit that optimization becomes a
        // liability: with no SessionClose 0x01/0x02/0x03 on the way out
        // the wheel retains its host-side sess state, and on the next
        // SimHub launch keeps emitting heartbeat chunks on its old
        // sess=0x09 instead of re-engaging via a fresh SessionOpen 0x81.
        // The s09 watchdog then burns its 56 s retry budget (10 rounds,
        // DisplayWatchdog.S09BackoffMs) and parks the dashboard
        // pipeline — observed as "dashboard display failed to connect"
        // on cold start until the user toggles telemetry.
        //
        // The ProcessExit hook closes those sessions on the persistent
        // wire so the wheel sees a clean shutdown regardless of which
        // End() path ran (keepWireAlive=true is the common case).
        private static int s_processExitHandlerRegistered;
        // Detection-flag bag captured alongside the persistent wire. When a
        // game switch reloads the plugin while the hardware stays physically
        // attached, restoring this preserves sub-device tab visibility
        // (handbrake/pedals/hub/dash) instead of waiting for presence probes
        // to re-ACK on the new instance — which is unreliable on the reused
        // wire and would otherwise leave tabs hidden until SimHub restarts.
        private static DeviceDetectionState? s_persistentDetectionState;
        // The data that went with it (MozaData.CarryIdentityFrom).
        private static MozaData? s_persistentData;

        private MozaSerialConnection _connection = null!;
        private MozaData _data = null!;
        private MozaDeviceManager _deviceManager = null!;
        private MozaAb9DeviceManager _ab9Manager = null!;
        private DeviceLane _dashboardManager = null!;
        // Dedicated connection for a Universal Hub when a wheelbase is also
        // present (base = primary, hub enumerates its own peripherals).
        private DeviceLane _hubManager = null!;
        // Dedicated connection for the wheelbase AFTER a base→hub primary
        // migration (broken base + wheel on hub): keeps base-only traffic
        // (temps/state/FFB/ambient) on the base port while the primary drives the
        // wheel over the hub. The mirror of _hubManager. Dormant (never opens)
        // while the base IS the primary — gated on PrimaryBoundToHub.
        private DeviceLane _baseManager = null!;
        private MozaMBoosterRegistry? _mboosterRegistry;
        // Pedal-haptics units (bus device 0x1F). See Plugin/AzomPlugin.PedalHaptics.cs.
        private Devices.PedalHaptics.MozaPedalHapticsRegistry? _pedalHapticsRegistry;
        // Dedicated lane for peripherals plugged STRAIGHT into the PC (their own
        // USB port + PID) rather than through a base/hub — one connection per
        // attached pedal set / handbrake. Config/calibration only; axes stay HID.
        private MozaStandalonePeripheralRegistry? _peripheralRegistry;

        // Captures unsolicited firmware-debug frames (raw wire group 0x0E,
        // subtype 0x05) for the Diagnostics tab. Owned by the plugin so the
        // ring buffer's lifetime matches the connection's: cleared on
        // disconnect so chatter from a prior wheel doesn't leak into a new
        // session's diagnostics view. See OnMessageReceived (0x0E branch)
        // for the capture site and DiagnosticsTextBuilder.BuildFirmwareDebug
        // for the render site.
        private readonly global::Azom.Diagnostics.FirmwareDebugLog _firmwareDebugLog
            = new global::Azom.Diagnostics.FirmwareDebugLog();
        internal global::Azom.Diagnostics.FirmwareDebugLog FirmwareDebugLogForDiagnostics
            => _firmwareDebugLog;

        // Wheel-display application log, pulled over the session layer (FF
        // kind=14 request / kind=15 receipt) by TelemetrySender's slow path.
        // Distinct source from the group-0x0E ring above: that is base/wheel
        // MCU chatter, this is the display's own MOZADash logger.
        private readonly global::Azom.Diagnostics.DeviceLogStore _deviceLog
            = new global::Azom.Diagnostics.DeviceLogStore();
        internal global::Azom.Diagnostics.DeviceLogStore DeviceLogForDiagnostics
            => _deviceLog;

        // Third-party SDK (CoAP-over-UDP) emulation server + name-impersonation
        // stub process. Both are gated on Settings.SdkEmulationEnabled and
        // require a plugin restart to toggle (no runtime enable/disable —
        // see Init()). Null when disabled, so the UI tab uses null-conditional
        // access.
        // Owns the servers, the stub child process and their lifecycle gate —
        // see Sdk/SdkLifecycleCoordinator.cs. Null until Init constructs it.
        // Gear-change edge detection for wheelbase + AB9 one-shot shift effects —
        // see Devices/Common/GearshiftDetector.cs.
        private GearshiftDetector? _gearshift;
        private Sdk.SdkLifecycleCoordinator? _sdk;
        /// <summary>SDK-emulation lifecycle (CoAP server, stub child, UDP control
        /// server). Null until Init constructs it.</summary>
        internal Sdk.SdkLifecycleCoordinator? SdkLifecycle => _sdk;
        private Mcp.McpLifecycleCoordinator? _mcp;
        /// <summary>The local MCP server for AI apps. Null until Init constructs it.</summary>
        internal Mcp.McpLifecycleCoordinator? McpLifecycle => _mcp;
        internal global::Azom.Protocol.PendingResponseTracker PendingResponses { get; }
            = new global::Azom.Protocol.PendingResponseTracker();
        // Internal: ProfileCoordinator.ClearSettings replaces this field with a
        // fresh instance. Everything else reads it live via the Settings property.
        internal AzomPluginSettings _settings = null!;
        private Timer _pollTimer = null!;
        private Timer _retryTimer = null!;
        private Timer _reconnectTimer = null!;
        // LED keepalive re-feed. Its own timer rather than a rider on the 250 ms
        // _retryTimer: that tick shares one re-entry flag with four pipes of
        // retransmits, and a slow pass there would drop the LED feed with it.
        // Period is set by the tightest obligation on the wire — the CM2 flag lane's
        // ~12.5 Hz refresh — not by the wheel's 0.75 s sections.
        private Timer _ledKeepaliveTimer = null!;
        private const int LedKeepaliveIntervalMs = 40;
        // Base-tab temperature-graph history. Sampled every 500 ms by a
        // plugin-lifetime timer (independent of the settings panel) so the graph
        // shows the full 5-minute window the moment the panel opens rather than
        // starting empty. 600 × 0.5 s = 5 min; the temps themselves refresh on
        // the 5 s _pollTimer via PollBaseAux, so 500 ms just reproduces the
        // graph's existing staircase without adding real resolution.
        private const int TempHistorySamples = 600;
        private const int TempHistoryIntervalMs = 500;
        private readonly UI.TemperatureHistory _tempHistory =
            new UI.TemperatureHistory(TempHistorySamples);
        private Timer _tempHistoryTimer = null!;
        internal UI.TemperatureHistory TemperatureHistory => _tempHistory;

        // Static so the "may have throttled" warning outlasts the plugin reload a
        // game switch causes: it clears only when SimHub restarts.
        private static readonly global::Azom.Diagnostics.ThermalLimitMonitor s_thermalLimit =
            new global::Azom.Diagnostics.ThermalLimitMonitor();
        private static readonly System.Diagnostics.Stopwatch s_thermalClock = System.Diagnostics.Stopwatch.StartNew();
        internal static global::Azom.Diagnostics.ThermalLimitMonitor ThermalLimit => s_thermalLimit;

        // Serial-traffic history for the Base-tab bandwidth graph. Sampled on the
        // same timer as the temperatures: the two graphs share a time axis.
        private readonly UI.BandwidthHistory _bandwidthHistory =
            new UI.BandwidthHistory(TempHistorySamples);
        internal UI.BandwidthHistory BandwidthHistory => _bandwidthHistory;

        // Per-device traffic for the Status-tab row graphs, on the same timer:
        // 120 × 0.5 s = 1 min, as many points as a row-sized graph resolves.
        private const int DeviceTrafficSamples = 120;
        private readonly UI.DeviceTrafficHistory _deviceTrafficHistory =
            new UI.DeviceTrafficHistory(DeviceTrafficSamples, TempHistoryIntervalMs);
        internal UI.DeviceTrafficHistory DeviceTrafficHistory => _deviceTrafficHistory;

        // Live-torque history for the Base-tab graph. Sampled on a background
        // timer, NOT on the WPF dispatcher. 600 × 200 ms = 2 min window, whatever
        // the poll interval: each sample is the peak of the replies since the last.
        private const int TorqueHistorySamples = 600;
        private const int TorqueHistoryIntervalMs = 200;
        private readonly UI.TorqueHistory _torqueHistory =
            new UI.TorqueHistory(TorqueHistorySamples);
        private Timer _torqueHistoryTimer = null!;
        internal UI.TorqueHistory TorqueHistory => _torqueHistory;

        // Live-torque wire poll, the sole feed for the torque history and the
        // AzomPlugin.CurrentTorque* / MaxTorque properties. Same rate whether or not
        // the panel is open, since dashboards read the properties with it shut.
        internal const int LiveTorquePollMinMs = 20;
        internal const int LiveTorquePollMaxMs = 1000;
        internal const int LiveTorquePollDefaultMs = 200;
        private Timer _torquePollTimer = null!;
        // Touched only by PollLiveTorque.
        private int _torqueRepliesAtPoll = -1;
        private long _torquePollSentAt;

        // The Status-tab wheelbase row's graphs all span the minute its traffic graph does.
        internal const int StatusTempSamples = DeviceTrafficSamples;
        internal const int StatusTorqueSamples = DeviceTrafficSamples * TempHistoryIntervalMs / TorqueHistoryIntervalMs;

        // Game-start edge latch for the per-session torque peak (AzomPlugin.MaxTorque).
        private bool _lastGameRunningForTorquePeak;
        internal bool IsGameRunning => _lastGameRunningForTorquePeak;
        // CAS re-entry guard: a 5 s reconnect tick can outlast its interval
        // (probe fallback ~600 ms/port under Wine, Disconnect joins at 1 s) —
        // overlapping ticks must not run TryConnect* concurrently on a lane.
        private int _reconnectTickInProgress;
        // 1 once SystemEvents.PowerModeChanged is subscribed, so End()/
        // CleanupPartialInit unsubscribe exactly once. PowerModeChanged is a
        // STATIC event — a live subscription leaks this plugin instance (and
        // double-fires the resume handler) across the game-switch reload if not
        // detached. See OnPowerModeChanged.
        private int _powerModeHooked;
        // ComportScanner.Instance.CanBeScanned is likewise a process-wide event
        // on a static singleton — detach on End()/CleanupPartialInit or the
        // game-switch reload leaks this instance and stacks handlers. See
        // OnArduinoPortCanBeScanned.
        private int _arduinoScanHooked;
        // Hub detection belongs ONLY to the dedicated hub connection (_hubManager),
        // which probes for a Universal Hub on the hub's OWN port and skips the
        // wheelbase port. The base/wheelbase connection must NEVER emit hub calls
        // (group 0x64): that device answered the base probe, so it is
        // a known wheelbase and rejects hub commands ("Unexpected cmd: 100").
        private MozaHidReader _hidReader = null!;
        private StalksTruckSimController _stalksController = null!;
        private PluginManager _pluginManager = null!;
        private SimHubPropertyResolver _propertyResolver = null!;
        internal SimHubPropertyResolver PropertyResolver => _propertyResolver;
        private HardwareApplier _hardwareApplier = null!;
        internal HardwareApplier HardwareApplier => _hardwareApplier;
        // Wheel LED brightness per zone, from SimHub: the master slider x the zone's
        // "Brightness limiter and balance" value (Telemetry Leds / Buttons / Encoders),
        // handed to Display() as one factor per zone, so round(factor*100) is that
        // zone's firmware value for cmd 1B [G] FF (G = 0 rpm, 1 buttons, 3 knob; ES/ESX
        // rpm only). The active wheel's LED driver publishes the LIVE values here; the
        // poll timer settles and applies them (TickWheelLedBrightness). -1 = not observed
        // since the wheel connected.
        internal volatile int WheelLedBrightnessRpm = -1;
        internal volatile int WheelLedBrightnessButtons = -1;
        internal volatile int WheelLedBrightnessKnob = -1;
        // Mirror of what the applier believes is actually in the zone's firmware
        // register (-1 = never written / zone not writable on this wheel). The LED
        // driver divides its per-frame factor by this so the firmware's dimming is not
        // applied a second time in software. Written by ApplyWheelLedZoneBrightness,
        // read per-frame on the LED thread.
        internal volatile int WheelLedAppliedBrightnessRpm = -1;
        internal volatile int WheelLedAppliedBrightnessButtons = -1;
        internal volatile int WheelLedAppliedBrightnessKnob = -1;
        // The same pair for the wheelbase ambient strips' one register (cmd 1F FF):
        // SimHub's live value, and what the applier wrote (TickBaseAmbientBrightness).
        internal volatile int BaseAmbientLiveBrightness = -1;
        internal volatile int BaseAmbientAppliedBrightness = -1;
        // Poll-timer-local settle state, per zone (rpm, buttons, knob, base ambient): the value awaiting
        // settle, the ticks it has held, and the last value handed to the applier (-1 =
        // none yet, so the next one is an assertion rather than a slider move).
        private readonly int[] _ledBriCandidate = { int.MinValue, int.MinValue, int.MinValue, int.MinValue };
        private readonly int[] _ledBriStableTicks = new int[4];
        private readonly int[] _ledBriApplied = { -1, -1, -1, -1 };
        // Bumped to have every instance's poll timer re-assert (RearmWheelLedBrightness).
        private static int s_ledBriGeneration;
        private int _ledBriGenerationSeen;
        private DeviceProber _deviceProber = null!;
        internal DeviceProber DeviceProber => _deviceProber;
        // Settles the attached wheel's serial/UID identity. Constructed in Init next to
        // _deviceProber; the retry tick and the prober null-guard.
        private WheelIdentityResolver? _wheelIdentityResolver;
        internal WheelIdentityResolver? WheelIdentityResolver => _wheelIdentityResolver;
        // Which device number the attached wheel uses. Constructed with the resolver;
        // GetCurrentWheelDevice falls back to device 1 before then.
        private WheelDeviceBindings? _wheelDeviceBindings;
        internal WheelDeviceBindings? WheelDeviceBindings => _wheelDeviceBindings;
        // Peripheral-enumeration prober for the dedicated hub pipe. Shares
        // _data + DetectionState with the primary prober; drivesTelemetry:false
        // so it never touches the singular TelemetrySender.
        private DeviceProber _hubDeviceProber = null!;
        // Base-only prober for the dedicated base-aux pipe (post base→hub
        // migration). Shares _data + DetectionState; drivesTelemetry:false so it
        // never touches the singular TelemetrySender (telemetry runs on the hub).
        private DeviceProber _baseDeviceProber = null!;
        // Multi-connection management + base↔hub migration — see
        // Devices/Common/ConnectionCoordinator.cs. Constructed in Init after the
        // managers/probers it injects; timer/serial call sites null-guard.
        private ConnectionCoordinator? _connectionCoordinator;
        private DashboardBindingCoordinator _dashboardBindingCoordinator = null!;
        internal DashboardBindingCoordinator DashboardBindingCoordinator => _dashboardBindingCoordinator;
        // CM2/CM1 dual-display coordination — see Telemetry/Dashboard/DualDisplayCoordinator.cs.
        // Constructed alongside _dashboardBindingCoordinator (after the persistent
        // DetectionState swap); call sites on timer/serial threads null-guard.
        private DualDisplayCoordinator? _dualDisplay;
        // FSR1/CM1 field mappings + active dashboard index store. Constructed
        // early in Init (right after _settings loads) — before the serial
        // MessageReceived subscription — so the shims below are never hit on a
        // null reference from the read thread.
        private Fsr1Cm1MappingCoordinator _fsr1Cm1Mapping = null!;
        // SimHub property/action registration — see SimHubRegistrar.cs.
        private SimHubRegistrar _simHubRegistrar = null!;
        // Settings persistence + profile system + per-wheel-page accessors —
        // see Settings/Common/ProfileCoordinator.cs. Constructed right after _settings
        // loads, before any serial/timer callback can hit the shims below.
        private ProfileCoordinator _profileCoordinator = null!;
        // Each device page's own profile store — see Settings/Common/DeviceProfileCoordinator.cs.
        private DeviceProfileCoordinator _deviceProfiles = null!;
        internal DeviceProfileCoordinator? DeviceProfiles => _deviceProfiles;
        // Multi-mode thumb dial seeding and label push — see Devices/Wheel/MultiDialCoordinator.cs.
        private Devices.MultiDialCoordinator _multiDial = null!;
        internal Devices.MultiDialCoordinator? MultiDial => _multiDial;
        // Rescale offer after a wheelbase swap — see Settings/Base/BaseFfbRescale.cs.
        private BaseFfbRescale? _baseFfbRescale;
        internal BaseFfbRescale? BaseFfbRescale => _baseFfbRescale;
        // Per-device dashboard shown while no game runs — see Telemetry/Dashboard/IdleDashboardCoordinator.cs.
        private IdleDashboardCoordinator? _idleDashboards;
        internal IdleDashboardCoordinator? IdleDashboards => _idleDashboards;
        // Startup GitHub Releases check (24h throttle + per-process dedupe) —
        // see UI/UpdateCheck/UpdateCheckCoordinator.cs.
        private UpdateCheckCoordinator _updateCheck = null!;
        // FSR1 decode probes + live byte-strip viz — see Diagnostics/Fsr1ProbeTool.cs.
        private Diagnostics.Fsr1ProbeTool _fsr1Probe = null!;
        internal Diagnostics.Fsr1ProbeTool Fsr1Probe => _fsr1Probe;

        private TelemetrySender? _telemetrySender;

        // Standalone FSR V1 group-0x42 display driver (dev 0x17), independent of the
        // tier-def _telemetrySender so an FSR1 screen + a CM2 dash run concurrently.
        internal Telemetry.Display.Fsr1DisplayDriver? _fsr1Driver;

        // Dedicated tier-def sender that drives a CM2 dash whenever a CM2 is present —
        // regardless of the wheel (display wheel, screenless wheel, or no wheel at all).
        // Targets dev 0x14 on the shared wheelbase connection (lane base 18) or dev 0x12
        // on the CM2's own USB connection (lane base 0). Null until a CM2 is detected.
        internal TelemetrySender? _cm2Sender;

        // Standalone CM1 base-bridged dash driver (group-0x35 → dev 0x14). Used instead
        // of the tier-def _cm2Sender when a bridged dash is a CM1 (no tier-def catalog).
        internal Telemetry.Display.Cm1DisplayDriver? _cm1Driver;
        // True if Init reused the persistent connection/sender from a
        // prior plugin instance. End() respects this flag and skips
        // disposing them so the next Init can pick up where we left off.
        private bool _usingPersistentWire;
        internal DashboardProfileStore DashProfileStore { get; } = new DashboardProfileStore();
        internal DashboardCache DashCache { get; private set; } = null!;

        /// <summary>Where the dashboard library comes from.</summary>
        internal readonly struct DashboardLibrarySources
        {
            public DashboardLibrarySources(string? studio, string? pitHouseWheel, string? pitHouseDash,
                bool wheelConnected, bool displayKnown, bool dashKnown, string? shared, string custom)
            {
                Studio = studio;
                PitHouseWheel = pitHouseWheel;
                PitHouseDash = pitHouseDash;
                WheelConnected = wheelConnected;
                DisplayKnown = displayKnown;
                DashKnown = dashKnown;
                Shared = shared;
                Custom = custom;
            }

            /// <summary>Dashboard Studio's projectRoot; null when it doesn't exist.</summary>
            public string? Studio { get; }
            /// <summary>PitHouse's synced copy for the connected wheel's display; null
            /// when the display UID is unknown or PitHouse never synced it.</summary>
            public string? PitHouseWheel { get; }
            /// <summary>The same for a connected CM2.</summary>
            public string? PitHouseDash { get; }
            public bool WheelConnected { get; }
            public bool DisplayKnown { get; }
            public bool DashKnown { get; }
            /// <summary><see cref="SharedDashboardsFolder"/>; null until the first import creates it.</summary>
            public string? Shared { get; }
            /// <summary>The user's folder; "" when unset or the same as an automatic source.</summary>
            public string Custom { get; }
        }

        /// <summary>Where imported shared dashboards are installed, one
        /// <c>&lt;Name&gt;\</c> folder each. Scanned as an automatic library source.</summary>
        internal static string SharedDashboardsFolder => System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            LocalDataFolder, "SharedDashboards");

        /// <summary>
        /// Studio's projectRoot, PitHouse's copies for the connected screens and the
        /// imported shared dashboards are automatic — neither of the first two is a
        /// superset of the other. The custom folder is an optional extra.
        /// </summary>
        /// <param name="configuredFolder">Overrides <see cref="ActiveTelemetryMzdashFolder"/>.</param>
        internal DashboardLibrarySources GetDashboardLibrarySources(string? configuredFolder = null)
        {
            string? studio = UI.DashboardStudioLauncher.ResolveProjectRoot();
            // PitHouse names the folder after the display sub-device's MCU UID
            // (wrapped 0xC3/0x71 0x86 reply), not the wheel's own.
            static string? SyncFolder(byte[]? uid) => uid?.Length == 12
                ? UI.DashboardStudioLauncher.ResolveWheelSyncFolder(Devices.Ui.WheelUiHelpers.UidToHex(uid))
                : null;
            byte[]? wheelUid = Data?.WheelDisplay.McuUid, dashUid = Data?.DashDisplay.McuUid;
            string? wheel = SyncFolder(wheelUid), dash = SyncFolder(dashUid);
            bool wheelConnected = DetectionState.NewWheelDetected || DetectionState.OldWheelDetected;
            string sharedPath = SharedDashboardsFolder;
            string? shared = System.IO.Directory.Exists(sharedPath) ? sharedPath : null;
            string custom = configuredFolder ?? ActiveTelemetryMzdashFolder ?? "";
            if (SameFolder(custom, studio) || SameFolder(custom, wheel) || SameFolder(custom, dash) || SameFolder(custom, sharedPath)) custom = "";
            return new DashboardLibrarySources(studio, wheel, dash, wheelConnected, wheelUid?.Length == 12, dashUid?.Length == 12, shared, custom);
        }

        /// <summary>True when <paramref name="path"/> is already scanned automatically.</summary>
        internal bool IsAutomaticLibraryFolder(string? path)
        {
            var s = GetDashboardLibrarySources("");
            return SameFolder(path, s.Studio) || SameFolder(path, s.PitHouseWheel)
                || SameFolder(path, s.PitHouseDash)
                || SameFolder(path, SharedDashboardsFolder);
        }

        private static bool SameFolder(string? a, string? b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            static string Norm(string p)
            {
                try { p = System.IO.Path.GetFullPath(p); } catch { }
                return p.TrimEnd('\\', '/');
            }
            return string.Equals(Norm(a!), Norm(b!), StringComparison.OrdinalIgnoreCase);
        }

        // Folder list of the last ReloadDashboardLibrary; null until the first load.
        private volatile string? _loadedLibraryFolders;
        internal string? LoadedLibraryFolders => _loadedLibraryFolders;

        /// <summary>
        /// Reload the folder half of the dashboard library. Single entry point so
        /// the dashboard list, its Refresh button and post-detection load all see the
        /// same set (<see cref="DashboardLibraryFolders"/>).
        /// </summary>
        /// <param name="configuredFolder">Overrides <see cref="ActiveTelemetryMzdashFolder"/>.</param>
        internal void ReloadDashboardLibrary(string? configuredFolder = null)
        {
            var folders = DashboardLibraryFolders(configuredFolder);
            _loadedLibraryFolders = string.Join("|", folders);
            DashCache?.LoadFromFolders(folders.ToArray());
        }

        /// <summary>The first load of this plugin instance, off the calling thread (it
        /// parses every file), then re-stages the sender with what it found.</summary>
        internal void LoadDashboardLibraryInBackground()
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    ReloadDashboardLibrary();
                    if (ReferenceEquals(Instance, this)) ApplyTelemetrySettings();
                }
                catch (Exception ex) { MozaLog.Warn($"[AZOM] Dashboard library load failed: {ex.Message}"); }
            });
        }

        /// <summary>
        /// Reload only if a library was already loaded and its folder set has
        /// changed since — the wheel UID that picks PitHouse's copy can arrive
        /// after the post-detection load.
        /// </summary>
        internal void ReloadDashboardLibraryIfSourcesChanged()
        {
            string? loaded = _loadedLibraryFolders;
            if (loaded == null) return;
            var folders = DashboardLibraryFolders();
            if (string.Join("|", folders) == loaded) return;
            MozaLog.Debug("[AZOM] Dashboard library sources changed, reloading from: " + string.Join(", ", folders));
            ReloadDashboardLibrary();
        }

        /// <summary>Every folder <see cref="ReloadDashboardLibrary"/> scans, in scan
        /// order: later folders win on a duplicate name, so PitHouse's synced copies
        /// (the wheel's, then the CM2's) yield to Studio's editable one, an imported shared dashboard wins over
        /// both, and the custom folder wins over everything.</summary>
        internal IReadOnlyList<string> DashboardLibraryFolders(string? configuredFolder = null)
        {
            var s = GetDashboardLibrarySources(configuredFolder);
            var result = new List<string>(5);
            foreach (var f in new[] { s.PitHouseWheel, s.PitHouseDash, s.Studio, s.Shared, s.Custom })
                if (!string.IsNullOrEmpty(f) && !result.Any(p => SameFolder(p, f)))
                    result.Add(f!);
            return result;
        }

        // Device detection state shared with serial-reader, poll timer, UI, telemetry.
        internal DeviceDetectionState DetectionState { get; private set; } = new DeviceDetectionState();

        // AB9 host-rendered engine-vibration worker. See Devices/Ab9EngineVibrationWorker.cs.
        private Ab9EngineVibrationWorker? _ab9Worker;

        // Wheelbase LFE worker (complex gearshift / engine / ABS on base fw
        // >= 1.2.10.10). See Devices/BaseLfeEffectWorker.cs.
        private BaseLfeEffectWorker? _baseLfeWorker;

        // S12 tab worker (plugin-tab mode). See Devices/PedalHaptics/PedalHapticsEffectWorker.cs.
        private Devices.PedalHaptics.PedalHapticsEffectWorker? _pedalHapticsWorker;

        // Keeps the process responsive in the background: opts out of EcoQoS
        // throttling during active gameplay, and holds the 1 ms timer during gameplay
        // (or whenever the FFB Lag Fix override is on). See ProcessResponsivenessManager.
        private ProcessResponsivenessManager? _responsiveness;

        // Control Mapper IVariantProvider bridge — see Integration/. Registration
        // is reflection-based against an internal SimHub API, so the bridge is wrapped
        // in defensive guards and gated on AzomPluginSettings.EnableControlMapperVariants.
        // Constructed in Init when the toggle is on; null otherwise.
        private Integration.ControlMapperBridge? _controlMapperBridge;
        internal Integration.ControlMapperBridge? ControlMapperBridge => _controlMapperBridge;
        // Tick budget for retrying registration in DataUpdate when ControlMapperPlugin
        // wasn't loaded yet at Init time. ~50 ticks (~0.8 s at 60 Hz). 0 = stop trying.
        private int _controlMapperRetryTicks;
        private const int ControlMapperRegisterRetryTickBudget = 50;

        // Guard against concurrent/duplicate telemetry Start() dispatch.
        // Internal so DashboardBindingCoordinator can Interlocked.* against it.
        internal int _telemetryStartRequested;

        // Set during End() so in-flight callbacks can bail out.
        internal static volatile bool IsShuttingDown;

        internal static readonly string[] StatusPollCommands = new[]
        {
            "base-mcu-temp", "base-mosfet-temp", "base-motor-temp",
            "base-state",
            // base-live-torque is deliberately NOT here: PollLiveTorque reads it
            // unconditionally on the same base-owning pipe, so a copy on this sweep
            // would just double-read the register every 5 s.
        };

        public PluginManager PluginManager { set => _pluginManager = value; }
        public ImageSource? PictureIcon => NavIcon.Value;
        // Tells the two menu entries apart while AZOM 1.x runs alongside.
        public string LeftMenuTitle => _dormant ? "AZOM 2.0" : "AZOM";

        // Wheel-with-screen nav icon. Cyan tint for SimHub's dark nav.
        private static readonly Lazy<ImageSource> NavIcon = new Lazy<ImageSource>(BuildNavIcon);

        private static ImageSource BuildNavIcon()
        {
            // Paths from tools/icon-smooth/smooth.py. EvenOdd makes the screen + grips holes.
            const string silhouette =
                "M120 59.796 C138.96 59.796 162.619 61.39 176.88 63.24 C185.6 64.371 192.128 65.002 197.77 67.42 C202.233 69.332 205.348 71.131 208.68 75.08 C213.705 81.036 219.158 93.188 221.68 102.47 C224.041 111.16 224.598 120.366 224 128.94 C223.422 137.219 221.451 145.183 218.43 153.08 C215.197 161.531 209.84 173.848 204.73 177.92 C201.674 180.354 197.823 180.838 194.98 180.71 C192.71 180.608 190.703 179.682 188.95 178.38 C187.008 176.938 184.96 174.482 184.07 172.12 C183.182 169.761 182.957 167.317 183.61 164.22 C184.683 159.129 191.556 150.924 193.36 145.19 C194.708 140.903 196.706 135.328 194.98 133.35 C193.245 131.362 186.24 132.564 182.91 133.35 C180.326 133.96 178.176 134.53 176.41 136.6 C173.65 139.836 173.746 149.614 171.07 153.54 C169.14 156.372 167.635 158.023 163.88 159.35 C155.7 162.242 134.627 159.35 120 159.35 C105.373 159.35 84.3 162.242 76.12 159.35 C72.365 158.023 70.86 156.372 68.93 153.54 C66.254 149.614 66.35 139.836 63.59 136.6 C61.824 134.53 59.674 133.96 57.09 133.35 C53.76 132.564 46.755 131.362 45.02 133.35 C43.294 135.328 45.292 140.903 46.64 145.19 C48.444 150.924 55.317 159.129 56.39 164.22 C57.043 167.317 56.818 169.761 55.93 172.12 C55.04 174.482 52.992 176.938 51.05 178.38 C49.297 179.682 47.29 180.608 45.02 180.71 C42.177 180.838 38.326 180.354 35.27 177.92 C30.16 173.848 24.803 161.531 21.57 153.08 C18.549 145.183 16.578 137.219 16 128.94 C15.402 120.366 15.959 111.16 18.32 102.47 C20.842 93.188 26.295 81.036 31.32 75.08 C34.652 71.131 37.767 69.332 42.23 67.42 C47.872 65.002 54.4 64.371 63.12 63.24 C77.381 61.39 101.04 59.796 120 59.796 Z";
            const string rightGrip =
                "M181.52 90.63 C183.754 90.597 186.679 90.747 188.48 92.03 C190.368 93.376 191.199 96.014 192.43 98.76 C194.143 102.582 196.537 109.76 197.07 113.15 C197.35 114.932 197.609 116.149 197.07 117.33 C196.504 118.57 195.366 119.687 193.59 120.35 C190.16 121.631 179.84 121.631 176.41 120.35 C174.634 119.687 173.725 119.072 172.93 117.33 C171.2 113.539 171.607 99.554 172.93 95.51 C173.518 93.712 174.253 92.839 175.48 92.03 C176.951 91.06 179.432 90.661 181.52 90.63 Z";
            const string leftGrip =
                "M64.52 92.03 C65.747 92.839 66.482 93.712 67.07 95.51 C68.393 99.554 68.8 113.539 67.07 117.33 C66.275 119.072 65.366 119.687 63.59 120.35 C60.16 121.631 49.84 121.631 46.41 120.35 C44.634 119.687 43.496 118.57 42.93 117.33 C42.391 116.149 42.65 114.932 42.93 113.15 C43.463 109.76 45.857 102.582 47.57 98.76 C48.801 96.014 49.632 93.376 51.52 92.03 C53.321 90.747 56.246 90.597 58.48 90.63 C60.568 90.661 63.049 91.06 64.52 92.03 Z";

            var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
            group.Children.Add(Geometry.Parse(silhouette));
            group.Children.Add(new RectangleGeometry(new System.Windows.Rect(74, 72, 92, 49), 5, 5));
            group.Children.Add(Geometry.Parse(rightGrip));
            group.Children.Add(Geometry.Parse(leftGrip));

            var brush = new SolidColorBrush(Color.FromRgb(0x00, 0xE5, 0xFF));
            var wheel = new GeometryDrawing(brush, null, group);

            // Transparent backing rect gives square bounds so SimHub scales the whole
            // wheel uniformly instead of stretching the bare geometry box.
            var canvas = new GeometryDrawing(
                System.Windows.Media.Brushes.Transparent, null,
                new RectangleGeometry(new System.Windows.Rect(16, 16, 208, 208)));

            var root = new DrawingGroup();
            root.Children.Add(canvas);
            root.Children.Add(wheel);

            var image = new DrawingImage(root);
            image.Freeze();
            return image;
        }

        internal bool ConnectionEnabled => _settings?.ConnectionEnabled ?? true;

        internal MozaData Data => _data;
        internal MozaDeviceManager DeviceManager => _deviceManager;
        internal AzomPluginSettings Settings => _settings;

        internal static bool IsStreamerMode => Instance?._settings?.StreamerMode == true;

        /// <summary>A hardware identifier as shown on screen: fully masked while Streamer Mode is on.</summary>
        internal static string ScreenId(string id)
            => IsStreamerMode && !string.IsNullOrEmpty(id) ? MozaLog.RedactId(id, full: true) : id;

        internal bool IsNewWheelDetected => DetectionState.NewWheelDetected;
        internal bool IsOldWheelDetected => DetectionState.OldWheelDetected;
        internal Devices.WheelModelInfo? WheelModelInfo { get; set; }
        /// <summary>True once the wheel has reported its model name and a per-page
        /// guid can be resolved. UI handlers that persist into per-page bundles
        /// (sleep / idle / wheel overlay) must gate on this — without a guid the
        /// dict write silently drops, and the value is lost on restart.</summary>
        internal bool IsWheelPageReady => GetCurrentWheelPageGuid().HasValue;

        /// <summary>Wheel LED group g (2=Single, 3=Rotary, 4=Ambient). Detected on brightness read.</summary>
        internal bool IsWheelLedGroupPresent(int group) => DetectionState.IsWheelLedGroupPresent(group);
        // Extension registration state is static: device extensions outlive a
        // plugin reload (game switch) without End/Init, so per-instance state
        // would read "not added" on the new instance. Setters are static too: SimHub
        // can Init device extensions before our plugin Init sets Instance.

        /// <summary>Device extension owns wheel LED settings; plugin profile-apply skips wheel writes.</summary>
        private static volatile bool s_deviceExtensionActive;
        internal static bool DeviceExtensionActive
        {
            get => s_deviceExtensionActive;
            set => s_deviceExtensionActive = value;
        }

        private static volatile bool s_dashDeviceExtensionActive;
        internal static bool DashDeviceExtensionActive
        {
            get => s_dashDeviceExtensionActive;
            set => s_dashDeviceExtensionActive = value;
        }

        private static volatile bool s_fcsDeviceExtensionActive;
        internal static bool FcsDeviceExtensionActive
        {
            get => s_fcsDeviceExtensionActive;
            set => s_fcsDeviceExtensionActive = value;
        }

        // Live wheelbase device extensions by model prefix ("" = the legacy shared
        // device, which follows the attached base), counted: the legacy and a
        // per-model device can both be live, and one ending must not report the
        // other gone. Copy-on-write like s_activeWheelDevices; writers lock.
        private static volatile Dictionary<string, int> s_activeBasePrefixes =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static readonly object s_activeBasePrefixesLock = new object();

        internal static bool BaseAmbientDeviceExtensionActive => s_activeBasePrefixes.Count > 0;

        internal static void BaseDeviceExtensionStarted(string modelPrefix)
        {
            lock (s_activeBasePrefixesLock)
            {
                var next = new Dictionary<string, int>(s_activeBasePrefixes, StringComparer.OrdinalIgnoreCase);
                next[modelPrefix] = next.TryGetValue(modelPrefix, out var n) ? n + 1 : 1;
                s_activeBasePrefixes = next;
            }
        }

        internal static void BaseDeviceExtensionEnded(string modelPrefix)
        {
            lock (s_activeBasePrefixesLock)
            {
                var next = new Dictionary<string, int>(s_activeBasePrefixes, StringComparer.OrdinalIgnoreCase);
                if (!next.TryGetValue(modelPrefix, out var n)) return;
                if (n > 1) next[modelPrefix] = n - 1;
                else next.Remove(modelPrefix);
                s_activeBasePrefixes = next;
            }
        }

        /// <summary>True when the attached base has a live wheelbase device page.</summary>
        internal bool AttachedBaseHasDevicePage
        {
            get
            {
                var active = s_activeBasePrefixes;
                if (active.Count == 0) return false;
                var dp = _deviceProfiles;
                var page = dp?.CurrentBasePageGuid;
                if (dp == null || !page.HasValue) return false;
                if (active.ContainsKey("")) return true;
                foreach (var prefix in active.Keys)
                    if (dp.BasePageGuidFor(prefix) == page) return true;
                return false;
            }
        }

        // Counts, not flags: one extension instance per pedal device. Split by
        // layout so an added-but-inactive device does not count as set up.
        private static int s_pedalHapticsDeviceExtensionsActive;
        private static int s_pedalHapticsCombinedExtensionsActive;
        internal bool PedalHapticsDeviceExtensionActive
            => System.Threading.Volatile.Read(ref PedalHapticsCombined
                ? ref s_pedalHapticsCombinedExtensionsActive
                : ref s_pedalHapticsDeviceExtensionsActive) > 0;
        internal static void PedalHapticsDeviceExtensionStarted(bool combined)
            => System.Threading.Interlocked.Increment(ref combined
                ? ref s_pedalHapticsCombinedExtensionsActive
                : ref s_pedalHapticsDeviceExtensionsActive);
        internal static void PedalHapticsDeviceExtensionEnded(bool combined)
            => System.Threading.Interlocked.Decrement(ref combined
                ? ref s_pedalHapticsCombinedExtensionsActive
                : ref s_pedalHapticsDeviceExtensionsActive);

        private static int s_mboosterDeviceExtensionsActive;
        internal bool MBoosterDeviceExtensionActive
            => System.Threading.Volatile.Read(ref s_mboosterDeviceExtensionsActive) > 0;
        internal static void MBoosterDeviceExtensionStarted()
            => System.Threading.Interlocked.Increment(ref s_mboosterDeviceExtensionsActive);
        internal static void MBoosterDeviceExtensionEnded()
            => System.Threading.Interlocked.Decrement(ref s_mboosterDeviceExtensionsActive);

        /// <summary>
        /// Model-specific wheel devices with an active device extension. Copy-on-write:
        /// reads see a consistent snapshot; mutations (extension init/end only) allocate
        /// a new set. Writers lock, like the base set.
        /// </summary>
        private static volatile HashSet<WheelDeviceRef> s_activeWheelDevices = new HashSet<WheelDeviceRef>();
        private static readonly object s_activeWheelDevicesLock = new object();

        internal static void WheelDeviceExtensionStarted(WheelDeviceRef? device)
        {
            if (device == null || !device.IsModelSpecific) return;
            lock (s_activeWheelDevicesLock)
            {
                var next = new HashSet<WheelDeviceRef>(s_activeWheelDevices) { device };
                s_activeWheelDevices = next;
            }
        }

        internal static void WheelDeviceExtensionEnded(WheelDeviceRef? device)
        {
            if (device == null) return;
            lock (s_activeWheelDevicesLock)
            {
                var next = new HashSet<WheelDeviceRef>(s_activeWheelDevices);
                next.Remove(device);
                s_activeWheelDevices = next;
            }
        }

        /// <summary>
        /// Returns true if a model-specific device extension (any device number) is
        /// active for the given wheel model.
        /// </summary>
        internal bool IsModelSpecificExtensionActive(string modelName) =>
            IsWheelDeviceExtensionActive(modelName, number: null);

        /// <summary>
        /// Returns true if device <paramref name="number"/> of the given wheel model
        /// (null = any number) has an active device extension.
        /// </summary>
        internal bool IsWheelDeviceExtensionActive(string modelName, int? number)
        {
            var active = s_activeWheelDevices;
            if (string.IsNullOrEmpty(modelName) || active.Count == 0)
                return false;

            // Exact resolved prefix, not StartsWith: "CS V2.1" must not match the "CS" device.
            var prefix = WheelModelInfo.ExtractPrefix(modelName);
            foreach (var device in active)
            {
                if ((number == null || device.Number == number)
                    && string.Equals(device.Prefix, prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        internal bool IsBaseAmbientLedSupported => DetectionState.BaseAmbientLedSupported;
        internal bool IsBaseDetected => DetectionState.BaseDetected;
        internal bool IsHandbrakeDetected => DetectionState.HandbrakeDetected;
        internal bool IsPedalsDetected => DetectionState.PedalsDetected;

        /// <summary>CRP/SRP pedals answer on the pedal slot. An mBooster on a
        /// base/hub pedal port answers as 0x19 too and so latches PedalsDetected,
        /// but every pedals-* write lands on its own registers — the calibration
        /// routine included, which would run against a motorized pedal — so not
        /// while a routed mBooster lane holds the slot.</summary>
        internal bool IsPlainPedalsDetected =>
            DetectionState.PedalsDetected && !(_mboosterRegistry?.AnyRoutedPedalLane ?? false);

        /// <summary>A peripheral is plugged into the wheelbase: the pipe that owns
        /// it is the base's.</summary>
        private bool IsOnBase(MozaDeviceManager? owner)
        {
            var pipe = owner?.Connection;
            return pipe != null && pipe.IsConnected && DetectionState.BaseDetected && IsBasePipe(pipe);
        }

        /// <summary><see cref="IsPlainPedalsDetected"/> pedals plugged into the wheelbase.</summary>
        internal bool PlainPedalsOnBase => IsPlainPedalsDetected && IsOnBase(DetectionState.PedalsOwner);
        internal bool HandbrakeOnBase => IsHandbrakeDetected && IsOnBase(DetectionState.HandbrakeOwner);
        internal bool HgpShifterOnBase => IsHgpShifterDetected && IsOnBase(DetectionState.HgpOwner);
        internal bool SgpShifterOnBase => IsSgpShifterDetected && IsOnBase(DetectionState.SgpOwner);

        /// <summary>The SimHub device whose page shows a device tab in place of the
        /// plugin pane; Kind None while the pane keeps it, as it does when that
        /// device has no live page.</summary>
        internal UI.DeviceIdentity DevicePageOf(UI.DeviceStatusTab tab)
        {
            bool onBase = false, onMBooster = false;
            switch (tab)
            {
                case UI.DeviceStatusTab.Base: onBase = BaseTabOnDevicePage; break;
                case UI.DeviceStatusTab.MBooster: onMBooster = MBoosterTabOnDevicePage; break;
                case UI.DeviceStatusTab.Pedals:
                    // The panel shows passive pedals over CRP/SRP ones.
                    if (UI.PedalsSettingsPanel.HasPassivePedals(this)) onMBooster = MBoosterDeviceExtensionActive;
                    else onBase = PlainPedalsOnBase && AttachedBaseHasDevicePage;
                    break;
                case UI.DeviceStatusTab.Handbrake: onBase = HandbrakeOnBase && AttachedBaseHasDevicePage; break;
                case UI.DeviceStatusTab.Hgp: onBase = HgpShifterOnBase && AttachedBaseHasDevicePage; break;
                case UI.DeviceStatusTab.Sgp: onBase = SgpShifterOnBase && AttachedBaseHasDevicePage; break;
            }
            if (onBase)
                return new UI.DeviceIdentity(UI.DeviceIdentityKind.Base, BaseModelInfo.ExtractToken(Data.BaseModelName));
            return onMBooster ? new UI.DeviceIdentity(UI.DeviceIdentityKind.MBooster) : default;
        }

        /// <summary>Ask the pedal set for its brake load cell
        /// (<c>pedals-pressure-weight</c>) on the pipe that owns it.</summary>
        internal bool RequestPedalsForce() =>
            DetectionState.PedalsOwner?.ReadSettingUntracked("pedals-pressure-weight") ?? false;

        // Independent per-model gates for the dedicated HGP / SGP tabs — both can be
        // true at once (a user with both shifters, each on its own USB port).
        internal bool IsHgpShifterDetected => DetectionState.HgpDetected;
        internal bool IsSgpShifterDetected => DetectionState.SgpDetected;
        internal bool IsHubDetected => DetectionState.HubDetected;
        /// <summary>The primary pipe is a Universal Hub's (hub-only rig, or after a base→hub migration).</summary>
        internal bool PrimaryBoundToHub => _connectionCoordinator?.PrimaryBoundToHub == true;
        internal bool IsAb9Detected => DetectionState.Ab9Detected;
        internal bool IsFcsDetected => DetectionState.FcsDetected;

        /// <summary>Any MOZA device detected on any lane. Drives the top-bar status pill.</summary>
        internal bool IsAnyHardwareDetected
        {
            get
            {
                var d = DetectionState;
                if (_data?.IsConnected == true
                    || d.BaseDetected || d.HubDetected || d.NewWheelDetected || d.OldWheelDetected
                    || d.HandbrakeDetected || d.PedalsDetected || d.HgpDetected || d.SgpDetected
                    || d.FcsDetected || d.Ab9Detected || IsDashDetected
                    || _data?.IsStalksConnected == true
                    || _ab9Manager?.IsConnected == true
                    || _mboosterRegistry?.AnyReady == true
                    || _pedalHapticsRegistry?.AnyReady == true)
                    return true;
                return IsMotionPresent;
            }
        }

        internal MozaAb9DeviceManager Ab9Manager => _ab9Manager;
        internal MozaMBoosterRegistry? MBoosterRegistry => _mboosterRegistry;
        internal MozaStandalonePeripheralRegistry? PeripheralRegistry => _peripheralRegistry;
        internal MozaSerialConnection Connection => _connection;

        /// <summary>The standalone-USB dashboard connection (CM2 on its own cable), or null.</summary>
        internal MozaSerialConnection? DashboardConnection => _dashboardManager?.Connection;

        /// <summary>The dedicated Universal Hub connection (present when a base + hub coexist), or null.</summary>
        internal MozaSerialConnection? HubConnection => _hubManager?.Connection;

        /// <summary>The dedicated base-aux connection (present only after a base→hub
        /// primary migration — broken base, wheel on hub), or null.</summary>
        internal MozaSerialConnection? BaseAuxConnection => _baseManager?.Connection;

        /// <summary>The pipe is a Universal Hub's: its own lane, the primary on a
        /// hub-bound rig, or a base-aux lane that turned out to be a hub.</summary>
        internal bool IsHubPipe(MozaSerialConnection conn)
        {
            if (ReferenceEquals(conn, HubConnection)) return true;
            if (ReferenceEquals(conn, _connection)) return PrimaryBoundToHub;
            return ReferenceEquals(conn, BaseAuxConnection) && MozaUsbIds.IsHubPid(conn.DiscoveredPid);
        }

        /// <summary>The pipe is the wheelbase's: the primary or the base-aux lane,
        /// unless that is a hub's.</summary>
        internal bool IsBasePipe(MozaSerialConnection conn) =>
            (ReferenceEquals(conn, _connection) || ReferenceEquals(conn, BaseAuxConnection))
            && !IsHubPipe(conn);

        /// <summary>True when a standalone-USB dashboard (CM2, PID 0x0025) is connected on its own port.</summary>
        internal bool DashboardUsbConnected =>
            _dashboardManager?.IsConnected == true
            && MozaUsbIds.IsDashboardPid(_dashboardManager.Connection.DiscoveredPid);

        /// <summary>
        /// Live SDK CoAP server when emulation is enabled; null otherwise.
        /// Surfaced for the Settings UI's SDK tab to read its status and
        /// recent-requests buffer.
        /// </summary>
        internal Sdk.MozaSdkCoapServer? SdkServer => _sdk?.Server;

        /// <summary>
        /// PitHouse-compatible plain-UDP control server (port 40288 by default).
        /// Started/stopped alongside <see cref="SdkServer"/> — both are part of
        /// the third-party SDK emulation surface.
        /// </summary>
        internal Sdk.PitHouseUdp.MozaControlUdpServer? ControlUdpServer => _sdk?.ControlUdpServer;

        /// <summary>
        /// Live CoAP-stub child-process manager when SDK emulation is
        /// enabled; null otherwise. Same UI consumer as <see cref="SdkServer"/>.
        /// </summary>
        internal Sdk.CoapStubManager? SdkStubManager => _sdk?.StubManager;

        internal MozaHidReader HidReader => _hidReader;

        /// <summary>Live truck-sim stalk controller (for the settings UI's
        /// "Re-sync wipers" action). Null until Init runs.</summary>
        internal StalksTruckSimController StalksController => _stalksController;

        /// <summary>True if the wheel's internal Display sub-device responded to probe.
        /// Accepts any populated identity field — some wheels (e.g. W17) return an
        /// empty model-name string but populate HW/SW/MCU UID.</summary>
        internal bool IsDisplayDetected =>
            (_data?.WheelDisplay.Answered ?? false)
            || (_telemetrySender?.DisplayDetected ?? false);

        // UtcTicks at which the wheel was first detected (wheel-telemetry-mode or
        // wheel-rpm-value1 response). 0 = no wheel detected. Read by PollStatus's
        // display-wedge watchdog to bound how long we'll wait for the display
        // sub-device to come up after wheel-MCU detection. Cleared on
        // ResetWheelDetection.
        private long _wheelDetectedUtcTicks;
        internal long WheelDetectedUtcTicks => Interlocked.Read(ref _wheelDetectedUtcTicks);

        // One-shot latch: true once the display-wedge watchdog has forced a
        // serial reconnect. Stays true until a future successful display
        // detection re-arms it — so a permanently-wedged display can't loop
        // the connection. ResetWheelDetection does NOT clear this; only
        // ClearDisplayWedgeRecovery (called from DeviceProber's
        // display-model-name handler) does. SetConnectionEnabled(true) also
        // clears it so the user can manually retry from the UI.
        internal volatile bool DisplayWedgeRecoveryFired;

        /// <summary>Stamp the wheel-detection timestamp for the wedge watchdog.
        /// Idempotent — multiple calls leave the first-detect timestamp in
        /// place so the watchdog measures elapsed time since the rising edge,
        /// not since the most recent probe response.</summary>
        internal void NoteWheelDetected()
        {
            Interlocked.CompareExchange(ref _wheelDetectedUtcTicks, DateTime.UtcNow.Ticks, 0);
        }

        /// <summary>Clear the wedge-recovery one-shot after a successful display
        /// detection. Subsequent wedges (e.g., on a future wheel hot-swap) can
        /// then trigger recovery again.</summary>
        internal void ClearDisplayWedgeRecovery() => DisplayWedgeRecoveryFired = false;

        /// <summary>
        /// True when the detected wheel is the FSR V1 display wheel (box "FSR1";
        /// firmware model-name "FSR", hw-version "RS21-D03-*"). This wheel does not
        /// speak the standard tier-definition telemetry protocol — its screen is
        /// driven by the group-0x42 fixed-schema value push
        /// (<see cref="Telemetry.Display.Fsr1DisplayDriver"/>) instead. Keyed primarily
        /// on the hw-version (most specific; distinguishes it from FSR V2 "W13"),
        /// with the model-name as corroboration.
        /// </summary>
        internal bool IsFsr1DisplayWheel => _data?.IsFsr1DisplayWheel ?? false;

        /// <summary>
        /// Whether the plugin should drive the main (wheel-screen) dashboard sender for
        /// the currently-detected wheel. Trusts <see cref="Devices.WheelModelInfo.HasDisplay"/>
        /// when known; falls back to the probe result for unknown models.
        /// </summary>
        internal bool ShouldDriveDashboard()
        {
            // DECOUPLED: this gates ONLY the MAIN (wheel-screen) sender. A bus CM2 on a
            // screenless wheel is driven by _cm2Sender, not the main sender, so the old
            // `if (IsCm2BehindBaseCandidate) return true;` short-circuit is gone — the
            // main sender must NOT start on a screenless wheel just because a CM2 is on
            // the bus (that would put it on 0x17 with no screen, or collide on 0x14).
            bool? hasDisplay = WheelModelInfo?.HasDisplay;
            if (hasDisplay == false) return false;   // known no-display: never
            if (hasDisplay == true)  return true;    // known display: don't wait for probe
            return IsDisplayDetected;                // unknown model: trust the wheel's own probe reply
        }

        /// <summary>The wheel screen's model name (e.g. "W18 Display"), or empty.</summary>
        internal string DisplayModelName =>
            !string.IsNullOrEmpty(_data?.WheelDisplay.ModelName)
                ? _data!.WheelDisplay.ModelName
                : (_telemetrySender?.DisplayModelName ?? "");
        internal MozaProfileStore ProfileStore => _settings?.ProfileStore!;

        internal void ScheduleSave() => _profileCoordinator.ScheduleSave();

        internal void ClearSettings() => _profileCoordinator.ClearSettings();

        /// <summary>Switch the active-shifter lane on or off. Off releases a held
        /// port; on lets the next reconnect tick claim it.</summary>
        internal void SetAb9DetectionEnabled(bool enabled)
        {
            _settings.Ab9DetectionEnabled = enabled;
            SaveSettings();
            MozaLog.Info($"[AZOM/AB9] Active-shifter detection {(enabled ? "enabled" : "disabled")}");
            if (enabled) return;

            // Drop the latch first: the engine-vib worker and every apply path
            // gate on it, so nothing refills the stream slot behind the silence.
            DetectionState.Ab9Detected = false;
            var ab9 = _ab9Manager;
            if (ab9 == null || !ab9.IsConnected) return;
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    // Without the silence the AB9 keeps buzzing until its ~10 s
                    // keepalive timeout. Disconnect discards unsent frames, so let
                    // the write thread drain them first.
                    ab9.SendEngineSilence();
                    Thread.Sleep(150);
                    if (_settings.Ab9DetectionEnabled) return;
                    ab9.Disconnect();
                    _data.ResetAb9Probe();
                    MozaLog.Info($"[AZOM/AB9] Released {ab9.ModelName} port");
                }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM/AB9] Release failed: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Off releases every MOZA device and keeps them closed; on hands them back
        /// to the hot-plug path (Plugin/AzomPlugin.DeviceIo.cs). Runs in the background.
        /// </summary>
        internal void SetConnectionEnabled(bool enabled)
        {
            _settings.ConnectionEnabled = enabled;
            SaveSettings();
            MozaLog.Info(enabled ? "[AZOM] Connection enabled" : "[AZOM] Connection disabled");
            if (enabled) ReleaseDeviceIoHold(Protocol.DeviceIoHold.ConnectionDisabled);
            else HoldDeviceIo(Protocol.DeviceIoHold.ConnectionDisabled);
        }

        public System.Windows.Controls.Control GetWPFSettingsControl(PluginManager pluginManager)
        {
            if (_dormant) return CreateDormantControl();

            // The WPF UI thread predates plugin Init, so the CurrentUICulture
            // we assigned in Init lives on a different thread. Re-apply it here
            // (we are on the UI thread) so that {x:Static res:Strings.X} bindings
            // in SettingsControl.xaml resolve against the resolved language
            // rather than the default thread culture.
            var c = LanguageResolver.Resolve(_settings?.PreferredLanguage);
            if (!Thread.CurrentThread.CurrentUICulture.Equals(c))
            {
                MozaLog.Info($"[AZOM] GetWPFSettingsControl: switching UI thread culture from " +
                             $"'{Thread.CurrentThread.CurrentUICulture.Name}' to '{c.Name}' " +
                             $"(PreferredLanguage='{_settings?.PreferredLanguage ?? "<auto>"}')");
                Thread.CurrentThread.CurrentUICulture = c;
            }
            return new SettingsControl(this);
        }

        // ===== Telemetry =====

        internal TelemetrySender? TelemetrySender => _telemetrySender;

        /// <summary>The dedicated CM2-dash tier-def sender (drives any attached CM2, bus
        /// or USB, independent of the wheel), or null when no CM2 is present.</summary>
        internal TelemetrySender? Cm2Sender => _cm2Sender;

        /// <summary>
        /// True while a dashboard upload is in flight on either display
        /// pipeline. The live LED pipeline stands down for the duration and the
        /// wheel's RPM bar becomes the transfer's progress meter — see
        /// <see cref="Devices.Led.UploadProgressLedBar"/>.
        /// </summary>
        internal bool IsDashboardUploadInFlight =>
            (_telemetrySender?.IsUploadInFlight ?? false)
            || (_cm2Sender?.IsUploadInFlight ?? false);

        /// <summary>
        /// Monotonic ack count for the pipeline currently uploading, 0 when none
        /// is. Liveness only — the absolute value is meaningless across
        /// pipelines, callers just watch it move.
        /// </summary>
        internal long DashboardUploadAckedChunks
        {
            get
            {
                if (_telemetrySender?.IsUploadInFlight ?? false)
                    return _telemetrySender!.UploadAckedChunkCount;
                if (_cm2Sender?.IsUploadInFlight ?? false)
                    return _cm2Sender!.UploadAckedChunkCount;
                return 0L;
            }
        }

        /// <summary>
        /// 0..1 progress of the in-flight dashboard upload (whichever pipeline
        /// is transferring), 0 when none is. Only one upload runs at a time —
        /// both senders share the wheel's file-transfer sessions — so the max
        /// is just "the one that is live".
        /// </summary>
        internal double DashboardUploadProgress
        {
            get
            {
                double wheel = (_telemetrySender?.IsUploadInFlight ?? false)
                    ? _telemetrySender!.UploadProgress : 0.0;
                double dash = (_cm2Sender?.IsUploadInFlight ?? false)
                    ? _cm2Sender!.UploadProgress : 0.0;
                return wheel > dash ? wheel : dash;
            }
        }

        // "Send Test Pattern" toggle, shared across every display pipeline. The
        // tier-def senders consume it via their own TestMode; the standalone FSR1
        // (0x42) / CM1 (0x35) drivers read this flag in their tick and synthesise a
        // sweep (see Telemetry/DashboardTestPattern). Volatile: written from the UI
        // and SimHub action threads, read from the driver/sender timer threads.
        private volatile bool _dashboardTestPattern;

        /// <summary>True while the dashboard test pattern is active (any display type).</summary>
        internal bool DashboardTestPatternActive => _dashboardTestPattern;

        /// <summary>Toggle the test pattern across every display pipeline: the
        /// tier-def senders (wheel + CM2) via their <see cref="TelemetrySender.TestMode"/>,
        /// and the standalone FSR1/CM1 drivers via <see cref="DashboardTestPatternActive"/>.</summary>
        internal void SetDashboardTestPattern(bool on)
        {
            _dashboardTestPattern = on;
            if (_telemetrySender != null) _telemetrySender.TestMode = on;
            if (_cm2Sender != null) _cm2Sender.TestMode = on;
            if (on) _fsr1Probe?.DisarmAll(); // exclusive with both probes
        }

        /// <summary>Flip the test pattern on every display pipeline. Shared by the
        /// dashboard UI's test button and the <c>AzomPlugin.TestModeToggle</c> action.
        /// Thread-agnostic (no WPF access). Returns the new state.</summary>
        internal bool ToggleDashboardTestPattern()
        {
            bool turningOn = !_dashboardTestPattern;
            // The standalone FSR1/CM1 drivers pick the flag up on their next tick —
            // no start needed while they're already running.
            SetDashboardTestPattern(turningOn);

            // A tier-def DISPLAY wheel (W17/W18) renders only while its sender is
            // Active; bring it up on demand. Never start it for an FSR1 (its screen
            // is the 0x42 driver — starting the idle wheel sender kicks a phantom
            // cold-start) or for a wheel whose screen isn't the tier-def sender.
            var active = _telemetrySender;
            if (active != null && WheelUsesTierDefDisplaySender && !ActiveTelemetryEnabled)
            {
                if (turningOn && !active.IsActive)
                {
                    ApplyTelemetrySettings();
                    // An exception escaping a pool work item terminates the process.
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try { active.Start(); }
                        catch (Exception ex) { MozaLog.Warn($"[AZOM] Test-pattern sender start failed: {ex.Message}"); }
                    });
                }
                else if (!turningOn && active.IsActive)
                {
                    active.Stop();
                }
            }
            return turningOn;
        }
    }
}
