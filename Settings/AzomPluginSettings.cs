using System;
using System.Collections.Generic;
using Azom.Devices.MBooster;
using Azom.Devices.StalksTruckSim;
using Azom.Telemetry;
using Azom.UI.UpdateCheck;

namespace Azom.Settings
{
    /// <summary>Which subsystem drives the wheelbase LFE oscillators.</summary>
    public enum WheelbaseLfeSource
    {
        /// <summary>The plugin's own LFE tab (engine / ABS / gearshift effects).</summary>
        PluginTab = 0,
        /// <summary>SimHub's ShakeIt motors editor, via the base device's Haptics section.</summary>
        ShakeIt = 1,
    }

    /// <summary>Which subsystem drives the S12 pedal vibration unit.</summary>
    public enum PedalHapticsSource
    {
        /// <summary>SimHub ShakeIt, via the S12 device definitions (per-pedal or combined).</summary>
        ShakeIt = 0,
        /// <summary>The plugin's own S12 Haptics tab — one card per firmware channel.</summary>
        PluginTab = 1,
    }

    /// <summary>Which subsystem drives the mBooster pedals' vibration effects.</summary>
    public enum MBoosterHapticsSource
    {
        /// <summary>The plugin's own mBooster tab effects.</summary>
        PluginTab = 0,
        /// <summary>SimHub ShakeIt, via the combined mBooster device definition.</summary>
        ShakeIt = 1,
    }

    /// <summary>Which graph fills the right-hand slot of the Base tab's live
    /// telemetry pair. Torque additionally gates its own ~15 Hz wire poll, so
    /// this is not purely cosmetic.</summary>
    public enum BaseGraphMode
    {
        /// <summary>Dual-line serial traffic sparkline (in/out). No extra wire cost.</summary>
        Bandwidth = 0,
        /// <summary>Live wheelbase torque magnitude, polled from base status reg 0x07.</summary>
        Torque = 1,
    }

    /// <summary>Which source the Files tab's dashboard-upload picker reads from.</summary>
    public enum DashboardUploadSource
    {
        /// <summary>Browse for a .mzdash on disk.</summary>
        LocalFile = 0,
        /// <summary>Pick from the cached / folder dashboard library.</summary>
        Library = 1,
    }

    /// <summary>
    /// Persisted plugin settings. Saved/loaded via SimHub's ReadCommonSettings/SaveCommonSettings.
    /// Stores values that the wheel doesn't retain between sessions.
    /// </summary>
    public class AzomPluginSettings
    {
        /// <summary>
        /// Defaults for an install with no settings file yet — the ONE place the code
        /// can tell "brand new user" from "upgraded from a build that predates the
        /// field", since a missing field just deserializes to its initializer.
        ///
        /// Used by both the ReadCommonSettings create-if-not-found factory and
        /// ProfileCoordinator.ClearSettings, which resets to a fresh install and must
        /// not silently hand the user a worse configuration than a real fresh install.
        /// Anything set here MUST keep its conservative value in the field initializer
        /// so an existing settings file is never retroactively changed.
        /// </summary>
        public static AzomPluginSettings CreateForNewInstall() => new AzomPluginSettings
        {
            TelemetryEnabledDefaultForNewWheels = true,
            WheelbaseLfeSource = WheelbaseLfeSource.ShakeIt,
            KnobColorAllBlackRepaired = true,
            PedalHapticsCombinedDevice = true,
            MBoosterHapticsSource = MBoosterHapticsSource.ShakeIt,
            MBoosterRescaleEffects = true,
            DeviceProfilesSplit = true,
            Cm2DashboardKeysReset = true,
            StalksMode = StalkMode.TruckSim,
            StalksTruckSim = StalkTruckSimSettings.CreateEts2Defaults(),
        };

        // Wheel LED mode settings (-1 = not yet saved).
        // Backing-field-volatile auto-properties: torn reads are possible when
        // LoadSlotIntoActive (serial-reader thread) writes while the UI/telemetry
        // threads read. `volatile int` reads/writes are atomic and ordered on
        // .NET, which is sufficient — we hold _slotsLock for the dictionary
        // mutation but not for these flat fields.
        private volatile int _wheelTelemetryMode = -1;
        public int WheelTelemetryMode { get => _wheelTelemetryMode; set => _wheelTelemetryMode = value; }
        private volatile int _wheelIdleEffect = -1;
        public int WheelIdleEffect { get => _wheelIdleEffect; set => _wheelIdleEffect = value; }
        private volatile int _wheelButtonsIdleEffect = -1;
        public int WheelButtonsIdleEffect { get => _wheelButtonsIdleEffect; set => _wheelButtonsIdleEffect = value; }
        private volatile int _wheelKnobIdleEffect = -1;
        public int WheelKnobIdleEffect { get => _wheelKnobIdleEffect; set => _wheelKnobIdleEffect = value; }
        private volatile int _wheelKnobLedMode = -1;
        public int WheelKnobLedMode { get => _wheelKnobLedMode; set => _wheelKnobLedMode = value; }
        private volatile int _wheelButtonsLedMode = -1;
        public int WheelButtonsLedMode { get => _wheelButtonsLedMode; set => _wheelButtonsLedMode = value; }
        // Per-group idle-effect speed (cmd 0x1E [group] [effect_id] [BE u16 ms]).
        // -1 = never set; UI defaults to 1000ms when first showing the slider.
        private volatile int _wheelTelemetryIdleSpeedMs = -1;
        public int WheelTelemetryIdleSpeedMs { get => _wheelTelemetryIdleSpeedMs; set => _wheelTelemetryIdleSpeedMs = value; }
        private volatile int _wheelButtonsIdleSpeedMs = -1;
        public int WheelButtonsIdleSpeedMs { get => _wheelButtonsIdleSpeedMs; set => _wheelButtonsIdleSpeedMs = value; }
        private volatile int _wheelKnobIdleSpeedMs = -1;
        public int WheelKnobIdleSpeedMs { get => _wheelKnobIdleSpeedMs; set => _wheelKnobIdleSpeedMs = value; }
        // Wheel sleep-light settings (cmd 0x20/0x21/0x22/0x24).
        private volatile int _wheelSleepMode = -1;        // cmd 0x20 — 1-byte mode enum
        public int WheelSleepMode { get => _wheelSleepMode; set => _wheelSleepMode = value; }
        private volatile int _wheelSleepTimeoutMin = -1;  // cmd 0x21 — BE u16 minutes
        public int WheelSleepTimeoutMin { get => _wheelSleepTimeoutMin; set => _wheelSleepTimeoutMin = value; }
        private volatile int _wheelSleepSpeedMs = -1;     // cmd 0x22 [mode] [BE u16 ms]
        public int WheelSleepSpeedMs { get => _wheelSleepSpeedMs; set => _wheelSleepSpeedMs = value; }
        public int[]? WheelSleepColor { get; set; }       // packed R<<16|G<<8|B (single)

        // Wheel input settings cached locally — newer KS-family firmware
        // silently drops read-back for these (cmd 9 / cmd 10), so we have to
        // remember them ourselves across restarts.
        private volatile int _wheelPaddlesMode = -1; // display 0/1/2 (Buttons/Combined/Split)
        public int WheelPaddlesMode { get => _wheelPaddlesMode; set => _wheelPaddlesMode = value; }
        private volatile int _wheelClutchPoint = -1; // 0..100
        public int WheelClutchPoint { get => _wheelClutchPoint; set => _wheelClutchPoint = value; }
        private volatile int _wheelKnobMode = -1;    // legacy 0=Buttons, 1=Knob
        public int WheelKnobMode { get => _wheelKnobMode; set => _wheelKnobMode = value; }
        private volatile int _wheelStickMode = -1;   // new FW: 0=off,1=left,2=right,3=both; old FW: 0=off,1=left
        public int WheelStickMode { get => _wheelStickMode; set => _wheelStickMode = value; }

        // ES/Old wheel mode settings (-1 = not yet saved)
        private volatile int _wheelRpmIndicatorMode = -1;
        public int WheelRpmIndicatorMode { get => _wheelRpmIndicatorMode; set => _wheelRpmIndicatorMode = value; }
        private volatile int _wheelRpmDisplayMode = -1;
        public int WheelRpmDisplayMode { get => _wheelRpmDisplayMode; set => _wheelRpmDisplayMode = value; }

        // Dash brightness defaults (wheel LED brightness follows SimHub's sliders).
        public int DashRpmBrightness { get; set; } = 100;
        public int DashFlagsBrightness { get; set; } = 100;
        // Wheel-integrated dashboard display brightness (0..100) and standby
        // timeout (minutes). Sent via session-0x01 ff-record property push;
        // see docs/protocol/findings/2026-04-29-session-01-property-push.md.
        public int DashDisplayBrightness { get; set; } = 100;
        public int DashDisplayStandbyMin { get; set; } = 5;
        // VGS wheel display-rotation mode baseline (0=off, 1=smooth, 2=immediate).
        // Pushed via session-0x02 ff-record kind=5; VGS-only. Default off.
        public int DashDisplayRotation { get; set; } = 0;
        // Catalog-negotiation status LED (first RPM LED pulse). Colour packed 0xRRGGBB.
        private volatile bool _negotiationLedEnabled = true;
        public bool NegotiationLedEnabled { get => _negotiationLedEnabled; set => _negotiationLedEnabled = value; }
        private volatile int _negotiationLedColor = 0x0000FF;
        public int NegotiationLedColor { get => _negotiationLedColor; set => _negotiationLedColor = value; }

        // CM2 dash (dual-screen): the dashboard last selected for the CM2's own
        // pipeline, independent of the wheel's. The per-profile pick lives on the CM2
        // dash profile (AzomPlugin.ActiveCm2DashboardName); this tracks it and seeds a
        // profile that has none. Empty = catalog default.
        public string Cm2SelectedDashboard { get; set; } = "";

        // One-shot: the CM2 dash profiles' dashboard keys were copied from the wheel's
        // at the device-profile split; reset them to the CM2's own pick. True on new installs.
        public bool Cm2DashboardKeysReset { get; set; } = false;

        // Wheelbase ambient LED settings (2 strips; strip length per base model,
        // see BaseModelInfo). Defaults match observed R25 capture (rainbow mode,
        // brightness 100, startup/shutdown #66B8FF).
        // See docs/protocol/leds/base-ambient-0x20-0x22.md.
        public int BaseAmbientBrightness { get; set; } = 100;       // percent, 0..100
        public int BaseAmbientStandbyMode { get; set; } = 4;        // 4 = rainbow
        public int BaseAmbientIndicatorState { get; set; } = 1;     // on
        public int BaseAmbientSleepMode { get; set; } = 1;          // sleep effect: 1 = breathe
        public int BaseAmbientSleepTimeout { get; set; } = 15;      // minutes
        public int BaseAmbientStartupColor { get; set; } = 0x66B8FF;
        public int BaseAmbientShutdownColor { get; set; } = 0x66B8FF;

        // Blink colors (write-only, can't be polled — persisted here)
        // Packed as R<<16 | G<<8 | B, null = defaults not yet customized
        public int[]? WheelRpmBlinkColors { get; set; }
        public int[]? DashRpmBlinkColors { get; set; }

        // Last colour confirmed in the LED picker's CUSTOM dialog — the SAVED chip
        // on every PaletteStrip. Packed R<<16|G<<8|B, -1 = none yet.
        public int LastCustomLedColor { get; set; } = -1;

        // Connection enabled (persisted toggle)
        public bool ConnectionEnabled { get; set; } = true;

        // FirmwareManager's -branch argument (docs/firmware-update.md): "release" or "beta".
        public string FirmwareUpdateBranch { get; set; } = "release";

        // Last model name each new-protocol wheel reported, keyed by a hash of its
        // MCU UID (never the raw UID — this file goes into diagnostics bundles).
        // Lets DeviceProber identify a wheel whose firmware still answers the UID
        // but not the model name, e.g. the original CS after its Table 8 fault.
        // Replaced, not mutated, so a concurrent save serialises a stable copy.
        public Dictionary<string, string> KnownWheelModels { get; set; }
            = new Dictionary<string, string>(StringComparer.Ordinal);

        // Wheels of the same model each get their own device, told apart by serial
        // (docs/multi-wheel-same-model.md). Off = every wheel of a model shares its device.
        public bool MultipleWheelsPerModel { get; set; } = false;

        // The serial identity (WheelIdentity key, a hash) each wheel last settled to,
        // keyed like KnownWheelModels, so a wheel whose serial read fails still lands on
        // its own device. Written only while MultipleWheelsPerModel is on. Replaced,
        // not mutated.
        public Dictionary<string, string> KnownWheelIdentities { get; set; }
            = new Dictionary<string, string>(StringComparer.Ordinal);

        // Which device each wheel identity uses while MultipleWheelsPerModel is on
        // (Devices.WheelDeviceBindings). Replaced, not mutated.
        public List<WheelDeviceBinding> WheelDevices { get; set; } = new List<WheelDeviceBinding>();

        // Last-known physical pedal connectivity per mBooster lane, indexed
        // [throttle, brake, clutch] and keyed like the per-profile device
        // settings ("mbooster:<serial>" once interrogated, transport instance
        // id before/alongside). Seeds a freshly created controller's
        // ConnectedAxes so phantom-axis protection and correct routing are
        // armed from the first HID event, instead of waiting up to a minute
        // for the device's next PD-Linked broadcast — a window every plugin
        // restart used to reopen. The live diagnostic still overwrites the
        // seed when it arrives.
        public Dictionary<string, bool[]> MBoosterKnownPedals { get; set; }
            = new Dictionary<string, bool[]>(StringComparer.OrdinalIgnoreCase);

        // Last-known host/remote locality of each pedal role per mBooster lane,
        // indexed [throttle, brake, clutch] (0 unknown, 1 on the host unit, 2 on
        // a chained unit), keyed like MBoosterKnownPedals. Locality rather than
        // device ids: the same unit is 0x12 on USB and 0x19 routed. Seeds the
        // role→unit map before the host's first heartbeat, the only live source
        // (MBoosterDeviceController.RoleLocality).
        public Dictionary<string, int[]> MBoosterKnownChainRoles { get; set; }
            = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);

        // Last-known active/passive type per pedal axis per mBooster lane (0
        // none, 1 active, 2 passive), keyed like MBoosterKnownPedals. Seeds tab
        // placement only (MBoosterDeviceController.TabAxisTypes) — the live
        // diagnostic takes ~30s after connect.
        public Dictionary<string, int[]> MBoosterKnownPedalTypes { get; set; }
            = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);

        // Brake Fade overrides each mBooster lane's units hold (Travel End / Max
        // Threshold are EEPROM registers), keyed like MBoosterKnownPedals:
        // written with each fade write, removed once restored. Whatever an
        // unclean exit leaves is checked against the unit's read-back on the
        // next connect and undone (MBoosterDeviceController.ServiceBrakeFadeLeftovers).
        public Dictionary<string, MBoosterBrakeFadeOverride[]> MBoosterBrakeFadeOverrides { get; set; }
            = new Dictionary<string, MBoosterBrakeFadeOverride[]>(StringComparer.OrdinalIgnoreCase);

        // Clutch bite point calibration per SimHub game code and clutch source
        // (game key: game, "game:"+game or "formula:"+game), and per vehicle
        // (game key + "|car:" + CarId/CarModel). Absent = uncalibrated; a vehicle
        // without its own inherits the game's. See AzomPlugin.MBoosterBitePoint.cs.
        public Dictionary<string, MBoosterBitePointCalibration> MBoosterClutchBitePointCalibrations { get; set; }
            = new Dictionary<string, MBoosterBitePointCalibration>(StringComparer.OrdinalIgnoreCase);

        // Clutch position the Bite Point trigger and calibration read.
        public MBoosterBitePointSource MBoosterBitePointSource { get; set; } = MBoosterBitePointSource.Game;

        // Formula for MBoosterBitePointSource.Formula: a property path, NCalc, or js:-prefixed, 0..100.
        public string MBoosterBitePointSourceFormula { get; set; } = "";

        // Axis for MBoosterBitePointSource.HidAxis; null = none chosen.
        public Protocol.HidAxisSelection? MBoosterBitePointHidAxis { get; set; }

        // Clutch travel times Prediction learns (MBoosterBitePointTravel); null = none yet.
        public Devices.MBooster.MBoosterBitePointTravelTimes? MBoosterBitePointTravelTimes { get; set; }

        // Clutch source position → clutch mBooster pedal output, per game key as
        // in MBoosterClutchBitePointCalibrations (no vehicle keys). Places the
        // bite point on the Automatic bite point curve. Copy-on-write.
        public Dictionary<string, MBoosterBitePointPedalMap> MBoosterBitePointPedalMaps { get; set; }
            = new Dictionary<string, MBoosterBitePointPedalMap>(StringComparer.OrdinalIgnoreCase);

        // Routed-lane identities ("routedpedals:<port>") whose pedal slot (dev 0x19)
        // last identified as an mBooster rather than CRP/SRP pedals. Read by
        // HardwareApplier.SuppressPedalsWrite to block the pedals-* command set —
        // byte-identical to mbooster-* — during Init, before the model probe can
        // answer. Without it every plugin reload lands one CRP calibration burst on
        // the mBooster's registers. Maintained (added AND removed) by
        // AzomPlugin.OnRoutedMBoosterModelResolved, so a hookup swap self-corrects.
        public List<string> RoutedMBoosterPedalSlots { get; set; } = new List<string>();

        // Last successful COM port per device lane — seeded into that lane's
        // MozaSerialConnection on startup to skip re-probing. Empty = no saved port.
        public string LastWheelbasePort { get; set; } = "";
        public string LastAb9Port { get; set; } = "";
        public string LastDashboardPort { get; set; } = "";
        public string LastHubPort { get; set; } = "";
        // Port the dedicated base-aux pipe last bound (broken base + wheel on hub).
        public string LastBaseAuxPort { get; set; } = "";
        public string LastMotionPort { get; set; } = "";

        // Durable device identity per lane (VID:PID:serial — see
        // MozaPortDiscovery.DurableId), saved alongside the port name and tried
        // first on reconnect. A port name only holds until the device is replugged
        // somewhere else; this holds across that, which is what makes reconnect
        // deterministic under Wine/Proton where tty numbering moves. Empty = none
        // saved yet.
        public string LastWheelbaseDeviceId { get; set; } = "";
        public string LastAb9DeviceId { get; set; } = "";
        public string LastDashboardDeviceId { get; set; } = "";
        public string LastHubDeviceId { get; set; } = "";
        public string LastBaseAuxDeviceId { get; set; } = "";
        public string LastMotionDeviceId { get; set; } = "";

        // SimHub Motion setups (MotionDevice.DeviceId) whose "start mode" AZOM has already
        // switched from SimHub's default "Last" to "Off" for the HMA150. Recorded so it
        // happens once per setup: a user who sets it back to Last or Always on keeps it.
        public List<string> MotionStartModeDefaultedSetups { get; set; } = new List<string>();

        // SimHub Motion setups (MotionDevice.DeviceId) whose pitch, roll and heave axis limits AZOM has
        // set to the HMA150's reach. Once per setup: after that the limits are the user's.
        public List<string> MotionAxisLimitsPresetSetups { get; set; } = new List<string>();

        // Active-shifter (AB9 / AB6) lane. Off = the plugin never opens the
        // shifter's port, and switching it off releases a port already held.
        // Not the pre-1.6 DisableAb9Detection key, so a stale value from that
        // retired toggle can't come back.
        public bool Ab9DetectionEnabled { get; set; } = true;

        // Whether to automatically apply profile settings on launch
        public bool AutoApplyProfileOnLaunch { get; set; } = true;

        // x:Name of the plugin-pane tab selected when the pane opens. Empty or
        // unknown = Base. A hidden device tab is selected once its device appears.
        public string DefaultTab { get; set; } = "";

        // Which graph occupies the right-hand slot of the Base tab's live
        // telemetry pair. Defaults to Bandwidth: it costs nothing on the wire,
        // whereas Torque runs a ~15 Hz poll whenever the panel is open.
        public BaseGraphMode BaseTabGraph { get; set; } = BaseGraphMode.Bandwidth;

        // When true, every device tab in the plugin pane is shown regardless of
        // detection — including the ones normally gated on hardware being present
        // and the retired/in-development ones (wheel, dashboard upload, wheel
        // files) whose content lives elsewhere or isn't finished. Diagnostic; the
        // tabs still render against whatever state the plugin has, so a tab for
        // absent hardware shows empty/idle values rather than live ones.
        public bool ShowAllTabs { get; set; } = false;

        // Masks serial numbers and hardware IDs wherever the UI shows them
        // (AzomPlugin.ScreenId). Bug-report bundles keep their own redaction.
        public bool StreamerMode { get; set; } = false;

        // When true, automatically put the wheelbase into Work Mode standby
        // (main-set-work-mode=1) after the idle timeout elapses with no game
        // running and no recent activity, and wake it (=0) the moment a game
        // starts or the user interacts. Opt-in; default off.
        public bool AutoStandbyWhenNoGame { get; set; } = false;

        // Minutes of inactivity (no game, no wheel/pedal input, no UI use)
        // before auto-standby engages. Only meaningful when AutoStandbyWhenNoGame
        // is true. Selected from a preset combo in the UI.
        public int AutoStandbyTimeoutMinutes { get; set; } = 10;

        // How long (seconds) to keep re-sending the last LED frame after the LEDs go
        // idle before pausing, so the wheel/dash can enter its own idle/sleep mode.
        // 0 = pause immediately. Applies to both the wheel and dash LED keepalives.
        public int WheelKeepaliveTimeoutSec { get; set; } = 45;

        // CM2 meter firmware era, auto-detected from the meter's 0x0E heartbeat
        // vocabulary and persisted so the right LED path is used from boot (the
        // heartbeat only arrives ~1/min). False = legacy RPM-ramp firmware
        // (autonomous thresholds + 41 FD DE bitmask); true = 2026-06 indicator
        // firmware (wheel-style group-0x3F live LED commands).
        public bool Cm2NewLedFirmware { get; set; } = false;

        // Gearshift event tuning (plugin-side; the firmware-stored intensity
        // is `base-gearshift-vibration`). VibrateOnNeutral default is false so
        // H-pattern shifters bump on engagement only — the prior gear → "N"
        // transition is dis-engagement and gets suppressed. Flip to true to
        // also fire on transitions into neutral. DebounceMs coalesces rapid
        // ratcheting (paddle bursts); 500 ms = ~2 shifts/sec ceiling.
        public bool GearshiftVibrateOnNeutral { get; set; } = false;
        public int GearshiftDebounceMs { get; set; } = 500;

        // Diagnostic serial capture is always on (no user toggle): the
        // dual-segment ring (SerialTrafficCapture) keeps the first ~60s of
        // startup plus a rolling last-N-minutes window in RAM so a bug report
        // always has the connect/handshake. See AzomPlugin.Init.

        // Client-side cooldown timestamp for the "Submit bug report" button —
        // guards against accidental double-submits. Server enforces the real
        // per-IP rate limits.
        public DateTime LastBugReportUtc { get; set; }

        // Register a Control Mapper IVariantProvider so SimHub can key per-wheel
        // button mappings off (VID, PID, friendly-wheel-name) instead of treating
        // every MOZA wheel as the same wheelbase controller. Default-on; hidden
        // escape hatch for the rare case where a future SimHub assembly change
        // breaks the reflection-based registration — flip to false in
        // AzomPlugin.Settings.json to disable. See docs/controlmapper.md.
        public bool EnableControlMapperVariants { get; set; } = true;

        // Bridge-format JSONL wire trace at SimHub/Logs/moza-wire-*.jsonl.
        // Code-only toggle — not serialized so changing the default here
        // is the only way to flip it. Avoids stale persisted values.
        [Newtonsoft.Json.JsonIgnore]
        public bool EnableWireTraceFileSink { get; set; } = false;

        // Per-frame wire / firmware-debug / display-driver diagnostic lines
        // (MozaLog.WireDebugEnabled). No UI — flip to true in
        // AzomPlugin.Settings.json when debugging the frame path.
        //
        // Default OFF: measured across the diagnostics bundles in usb-capture/,
        // the WIRE session-chunk line alone was 46–74 % of moza-log.txt at 2–4
        // lines/s, so it evicted the connect/handshake history from the 5 000-line
        // ring before a bug report was ever pulled. SerialTrafficCapture already
        // records the same bytes and ships in the same bundle, so nothing is lost.
        public bool VerboseWireDebugLog { get; set; } = false;

        // One-shot marker for the migration that clears the old serialized
        // VerboseWireDebugLog=true. See AzomPlugin.Init.
        public bool VerboseWireDebugLogDefaultMigrated { get; set; }

        // One-shot marker for the migration that resamples every saved
        // mBooster CurveY/CurveX/InputCurveY array from its old 5-node
        // shape to the current 6-node one, preserving each curve's visual
        // shape instead of silently discarding it to a default. See
        // AzomPlugin.Init and AzomPlugin.MBooster's
        // MigrateMBoosterCurveArraysTo6.
        public bool MBoosterCurveArraysMigratedTo6 { get; set; }

        // One-shot marker for the follow-up migration that fixes the Sim
        // Input Mapping curve's default X breakpoints — they were 100/7 * k
        // (last node ~85.7%, inherited from the disproven/removed curve7
        // mechanism), capping Linear/preset/migrated curves at ~86% output
        // instead of reaching 100%. Any profile already run through
        // MBoosterCurveArraysMigratedTo6, or that clicked a preset button,
        // baked in the too-low shape. See AzomPlugin.Init and
        // FixMBoosterCurveArraysSeventhsBug.
        public bool MBoosterCurveArraysFixedSeventhsBug { get; set; }

        // One-shot marker for moving the mBooster output curve from the
        // host-side CurveY/CurveX to the device curve (HardwareCurveY over
        // Min..Max). See AzomPlugin.MigrateMBoosterOutputCurveToDevice.
        public bool MBoosterOutputCurveMovedToDevice { get; set; }

        // Where wheelbase LFE effects come from. The plugin's own LFE tab and a
        // SimHub ShakeIt haptics device would sum on the wire, so exactly one owns
        // it. ShakeIt mode is what puts HapticsFeature in the base's device.json,
        // so switching redeploys the definition and asks for a SimHub restart.
        //
        // The initializer stays PluginTab deliberately: an existing settings file
        // has no such key, and flipping it here would silently hide a user's
        // configured LFE tab. New installs get ShakeIt via CreateForNewInstall, and
        // upgraders who were using the pre-1.6 haptics device get it via the
        // LegacyLfeDeviceMigrated one-shot below.
        public WheelbaseLfeSource WheelbaseLfeSource { get; set; } = WheelbaseLfeSource.PluginTab;

        // Hold wheelbase LFE and the gearshift bump off while a detected wheel is
        // removed; they resume when a wheel is detected again. Read every LFE tick.
        private volatile bool _pauseWheelbaseHapticsWhenWheelRemoved = true;
        public bool PauseWheelbaseHapticsWhenWheelRemoved
        {
            get => _pauseWheelbaseHapticsWhenWheelRemoved;
            set => _pauseWheelbaseHapticsWhenWheelRemoved = value;
        }

        // Wheelbase pages (device-profile store GUIDs) whose profiles hold the Base
        // tab's settings, moved there from the main profiles because the LFE source
        // is Device. Empty = they're on the main profiles. Replaced, never mutated:
        // device threads read it. See Settings/BaseSettingsHome.cs.
        public List<Guid> BaseTabDevicePages { get; set; } = new List<Guid>();

        // S12 pedal haptics as one SimHub device with a channel per pedal, instead
        // of one device per pedal. Both definitions are kept so effects can be
        // carried across; only the chosen one is driven. Initializer stays false
        // so upgraders keep their per-pedal devices; new installs get true via
        // CreateForNewInstall.
        public bool PedalHapticsCombinedDevice { get; set; }

        // What drives the S12: ShakeIt (layout above) or the plugin's S12 Haptics
        // tab. The two would fight over the same slots, so exactly one owns them.
        public PedalHapticsSource PedalHapticsSource { get; set; } = PedalHapticsSource.ShakeIt;

        // What drives the mBooster vibrations: the plugin's mBooster tab or ShakeIt.
        // G-Force and Brake Fade stay with the plugin either way. Initializer stays
        // PluginTab so upgraders keep their configured effects; new installs get
        // ShakeIt via CreateForNewInstall.
        public MBoosterHapticsSource MBoosterHapticsSource { get; set; } = MBoosterHapticsSource.PluginTab;

        // The per-unit mBooster settings live on the mBooster page's own profiles
        // (moved there from the main profiles because the source is Device). See
        // Settings/MBoosterSettingsHome.cs.
        public bool MBoosterSettingsOnDevicePage { get; set; }

        // Scale mBooster vibration amplitudes against each unit's travel span
        // (MBoosterEffectWorker.TravelGain). Initializer stays false so upgraders
        // keep the strength they tuned; new installs get true via CreateForNewInstall.
        public bool MBoosterRescaleEffects { get; set; }

        // One-shot marker for the migration off the pre-1.6 "Wheelbase LFE haptics"
        // device (DeviceTypeID F208F60B-…), which was code-registered and vanished
        // when v1.6 replaced it with the per-model wheelbase device's Haptics
        // section. See Devices/Extensions/LegacyBaseDeviceMigration.cs and
        // AzomPlugin.Init. Latched whether or not an orphan was found, so a user
        // who later picks the plugin LFE tab is never flipped back.
        public bool LegacyLfeDeviceMigrated { get; set; }

        // One-shot marker for the repair that nulls saved knob palettes that are
        // entirely black — laundered from an unseeded MozaData mirror by the old
        // device-JSON capture / whole-array persist paths, not chosen by anyone.
        // See ProfileCoordinator.RepairAllBlackKnobColorArrays.
        public bool KnobColorAllBlackRepaired { get; set; }

        // An orphaned pre-1.6 haptics device was found and its settings have not
        // been carried into a per-model wheelbase device yet. Drives the one-time
        // banner; cleared by the import or by the user dismissing it.
        public bool LegacyLfeMigrationPending { get; set; }

        // InstanceId of that orphaned device (its folder under
        // PluginsData/Common/Devices). Empty = nothing to import. The folder itself
        // is never deleted — consumption is recorded here, not on disk.
        public string LegacyLfeMigrationInstanceId { get; set; } = "";

        // ~1/min pull of the wheel display's own log via session FF kind=14,
        // acked with kind=15 (which clears those lines on the device). No UI —
        // flip to false in AzomPlugin.Settings.json to stop the pull entirely.
        public bool EnableDeviceLogPull { get; set; } = true;

        // Radar (patch/ri*, OpponentCount, PlayerIndex) + track-map
        // (patch/Location*) channels. Code-only toggle — not serialized, no UI.
        // Shipping enabled: the radar/track-map feature is staying on (no
        // tier-def enable-handshake change — that broke binding).
        [Newtonsoft.Json.JsonIgnore]
        public bool EnableRadarTrackMapChannels { get; set; } = true;

        [Newtonsoft.Json.JsonIgnore]
        public bool EnableAutoTestOnConnect { get; set; } = false;

        // Hot dashboard re-negotiation (on by default): SwitchToProfile emits FF
        // kind=4 and re-emits tier-def on the still-open sess=0x01/0x02 instead
        // of a Stop+11s-sleep+Start cycle. Sessions 0x01/0x02/0x03 stay open
        // across switches and tier-def is re-emitted without preamble (matches
        // PitHouse, verified in sim/logs/bridge-20260517-* captures). JSON-ignored
        // so the default here is the only switch — a stale persisted value can't
        // override it.
        [Newtonsoft.Json.JsonIgnore]
        public bool EnableHotRenegotiation { get; set; } = true;

        /// <summary>Wine/Proton only: when sysfs has identified the MOZA tty AND
        /// Wine's dosdevices mapping resolves its COM name, open through
        /// <c>SerialPortMozaPort</c> (64 KB receive buffer, reads not gated on
        /// ClearCommError) instead of the raw device path. sysfs still supplies the
        /// identity, so no blind COM probing happens either way.
        ///
        /// <para>Escape hatch, default on. .NET SerialPort.Open under Wine has a
        /// history of native SIGSEGV on freshly-powered CDC-ACM ports — the stty
        /// warm-up runs first to prevent that, but a segfault is not catchable, so
        /// set this false to force the raw device path if opens start crashing.</para></summary>
        public bool PreferComPortOnWine { get; set; } = true;

        // ===== Update notifier =====
        // In-plugin update check that hits the GitHub Releases API on plugin
        // load (and at most once per 24h thereafter), compares to the running
        // AssemblyInformationalVersion, and surfaces a banner in the About
        // tab when a newer release is available. Opt-out via UpdateCheckEnabled.
        // Network call is silent on failure for the automatic path; only the
        // manual "Check now" button surfaces errors inline. See
        // UI/UpdateCheck/UpdateCheckService.cs for the wire details.
        public bool UpdateCheckEnabled { get; set; } = true;

        // Legacy Stable/Dev enum, superseded by UpdateChannelId. Kept so an
        // older build reading a newer settings blob still gets a valid value;
        // always written as Stable (the dev channel no longer exists).
        public UpdateChannel UpdateChannel { get; set; } = UpdateChannel.Stable;

        // Release stream the checker follows: "stable", or "pr/<N>" to track
        // the newest per-commit build of an open pull request. Empty means
        // not migrated yet — AzomPlugin.Init resolves it to "stable".
        public string UpdateChannelId { get; set; } = "";

        // Display label of the selected PR channel (e.g. "PR #42: Fix …") so
        // the channel picker can render the selection before the release list
        // has been fetched this session. Empty for the stable channel.
        public string UpdateChannelLabel { get; set; } = "";

        // Auto-select the newest open PR channel titled "beta" on every check
        // (stable while none is open) instead of dropping to stable for good
        // when the tracked PR closes. See UpdateCheckService.ResolveBetaChannelId.
        public bool FollowBetaChannel { get; set; } = false;

        // Version the user skipped or dismissed — the banner stays hidden as
        // long as the latest published version still equals this string. When
        // a newer version appears the banner re-shows.
        public string LastSkippedVersion { get; set; } = "";

        // Prerelease build the user was running when they explicitly picked
        // the stable channel. Only that build is offered the (older) stable
        // release; any other prerelease build on stable only moves forward.
        public string StableDowngradeFromVersion { get; set; } = "";

        // UTC timestamp of the last successful (or failed) check; the
        // automatic check skips while less than 24h has passed. DateTime.MinValue
        // means "never checked" → check immediately on next Init.
        public DateTime LastUpdateCheckUtc { get; set; } = DateTime.MinValue;

        // Cached version string from the last successful check. Lets the About
        // tab paint the banner immediately on open without waiting for a fresh
        // network round-trip. Empty = no successful check yet (or 404 on dev-latest).
        public string LastSeenLatestVersion { get; set; } = "";

        // html_url from the last successful check — wired to the "Open release
        // notes" banner button. Empty when LastSeenLatestVersion is empty.
        public string LastSeenReleaseUrl { get; set; } = "";

        // browser_download_url of the first AzomPlugin*.zip asset on the
        // latest release. Used by the in-app installer to fetch the new DLL
        // without re-hitting the GitHub API. Empty if the latest release has
        // no matching asset (manual hand-cut tags, or 404 on dev-latest) —
        // in which case the banner falls back to the release-notes link only.
        public string LastSeenAssetUrl { get; set; } = "";

        // AZOM 1.x version these settings were imported from on the first 2.0
        // start (Settings/LegacySettingsMigration.cs); "unknown" when the 1.x
        // DLL was already gone. Empty when 2.0 started without 1.x settings.
        public string MigratedFromVersion { get; set; } = "";

        // ===== Third-party SDK emulation =====
        // Master toggle for the in-plugin CoAP/UDP server that mimics MOZA's
        // PitHouse "partner SDK" surface (iRacing in particular). When false
        // (default) the plugin makes no attempt to bind a port — third-party
        // apps that depend on PitHouse continue to talk to PitHouse, not us.
        // Plugin-global (not per-game / per-wheel). Takes effect on next
        // plugin restart — Stream 7 wires the actual server lifecycle.
        public bool SdkEmulationEnabled { get; set; } = false;

        // One-time UI nudge: when the CoAP SDK server is disabled, the plugin
        // pane shows a banner suggesting the user enable it (prevents MOZA Pit
        // House from being launched by SDK apps). Set true once the user
        // dismisses the banner or clicks Configure SDK — persisted so it never
        // reappears.
        public bool SdkPromptDismissed { get; set; } = false;

        // Generated dashboard name → version the user chose not to install over
        // their own copy (see DashTemplateInstaller). Absent = not dismissed.
        public Dictionary<string, string> DashTemplateDismissedVersions { get; set; }
            = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // NOTE: ports for both UDP surfaces are NOT settings — they are
        // protocol-mandated and not actually configurable in practice.
        //   * CoAP SDK port 40266 is hardcoded as `mov dx, 0x9D4A` in
        //     MOZA_SDK.dll (both the official 1.0.1.8 build and iRacing's
        //     customized variant); the SDK does not discover the port.
        //   * UDP control port 40288 is the value third-party wheel-config
        //     tools assume by default; clients also accept an override
        //     from a settings.ini, but letting a SimHub user pick a port
        //     just guarantees the SDK / clients can't reach them.
        // The constants live with the server classes
        // (MozaSdkCoapServer + MozaControlUdpServer). If MOZA ever changes
        // the literals in a firmware/SDK update, change them there.

        // Independent enable for the plain-UDP-CBOR control surface
        // (MozaControlUdpServer on port 40288). Separate from
        // SdkEmulationEnabled so a user can run the CoAP server without the
        // UDP server or vice-versa. Default true so existing users with
        // SdkEmulationEnabled=true keep the previous combined behaviour
        // without a migration; users who want CoAP-only can flip this off
        // explicitly. When false, no UDP listener binds and clients on
        // 40288 silently fail to connect.
        public bool UdpControlEnabled { get; set; } = true;

        // Custom path for the PitHouse Presets folder used by the
        // "Import Profile" feature. Empty = auto-discover from
        // %USERPROFILE%\Documents\MOZA Pit House\Presets. Surface for Wine /
        // multi-drive setups where PitHouse's preset folder lives outside
        // the SimHub user's Documents (e.g. mounted Windows partition).
        public string PitHousePresetsPathOverride { get; set; } = "";

        // ===== Profile system (SimHub native) =====
        public MozaProfileStore ProfileStore { get; set; } = new MozaProfileStore();

        // Explicit plugin-pane language override picked from the Options tab.
        // null/empty/"auto" = auto-detect (LanguageResolver walks SimHub culture
        // → OS culture → en). A BCP-47 tag like "es" / "fr" / "ru" pins the
        // plugin to that language regardless of what SimHub or the OS reports.
        public string? PreferredLanguage { get; set; }

        // Marks the wheel device extension as already drained into the per-page
        // bundle + overlay. MozaWheelExtensionSettings.ApplyTo gates on this:
        // once true, subsequent SetSettings calls (which fire every restart and
        // every profile switch) skip the merge entirely, so a stale device JSON
        // cannot clobber the user's saved values. Lives on AzomPluginSettings
        // (which the plugin reliably flushes via the debounce timer + End())
        // rather than on the DTO (which SimHub doesn't reliably re-serialize
        // before shutdown).
        public bool WheelExtensionDrained { get; set; } = false;

        // Dash, base and FCS device pages whose SimHub device JSON has been drained
        // into their profiles (HardwareApplier.DrainExtensionOnce) — the same rule as
        // WheelExtensionDrained, kept per page. Copy-on-write: replaced, never
        // mutated, as the save debounce serializes it concurrently.
        public HashSet<Guid> DrainedExtensionPages { get; set; } = new HashSet<Guid>();

        internal bool IsExtensionDrained(Guid page) => DrainedExtensionPages?.Contains(page) == true;

        internal void MarkExtensionDrained(Guid page)
        {
            var next = DrainedExtensionPages == null ? new HashSet<Guid>() : new HashSet<Guid>(DrainedExtensionPages);
            if (next.Add(page)) DrainedExtensionPages = next;
        }

        // Per-wheel-page mzdash folder library. Keyed by SimHub page DescriptorUniqueId
        // GUID. Shared across all profiles — every game using the same wheel sees
        // the same folder. Set per-wheel-page, not per-game, so the user maintains
        // one folder per physical wheel.
        public Dictionary<Guid, string> WheelMzdashFolderByPageGuid { get; set; }
            = new Dictionary<Guid, string>();

        // Per-wheel-page "is telemetry on for this wheel". Keyed by SimHub page GUID,
        // shared across profiles. Whether telemetry runs for a wheel is a wheel-level
        // decision; the per-game decision (which dashboard, which mzdash) stays on
        // the profile's WheelOverride.
        public Dictionary<Guid, bool> WheelTelemetryEnabledByPageGuid { get; set; }
            = new Dictionary<Guid, bool>();

        // Wheelbase-LFE presets (named snapshots of the 3 slots). Global library,
        // applied to the active profile's BaseLfe on load. The factory presets are
        // seeded in here once (BaseLfePresetsSeeded) and are thereafter ordinary
        // editable/deletable entries; import/export round-trips this list.
        public List<BaseLfePreset> BaseLfePresets { get; set; } = new List<BaseLfePreset>();
        // Factory-preset seed version applied to this library (0 = never). Bumped
        // when the factory presets change so existing users get the updated set
        // (factory-named presets are refreshed; user-named presets are untouched).
        public int BaseLfePresetsSeedVersion { get; set; } = 0;

        // Default telemetry-enable state for a wheel page that has no explicit entry
        // in WheelTelemetryEnabledByPageGuid yet (dict-missing = "no opinion"). Fresh
        // installs set this true via the ReadCommonSettings create-if-not-found factory
        // so new users get dashboard telemetry on out of the box; existing users'
        // on-disk JSON lacks the field, so it deserializes to false.
        //
        // Only consulted for SCREENLESS and unknown-model wheels now — a wheel that
        // has a display defaults to on regardless of this flag. Being install-scoped,
        // it left every pre-existing install's newly-attached display wheel dark
        // (see ProfileCoordinator.ActiveTelemetryEnabled).
        public bool TelemetryEnabledDefaultForNewWheels { get; set; } = false;

        // Per-wheel-page sleep-light settings (firmware preference, not per-game).
        // Schema v8 moved these off WheelOverride / MozaProfile baseline. Each
        // entry holds mode / timeout (minutes) / speed (ms) / packed RGB color.
        // Absence = wheel keeps its currently-stored value.
        public Dictionary<Guid, WheelSleepSettings> WheelSleepByPageGuid { get; set; }
            = new Dictionary<Guid, WheelSleepSettings>();

        // Per-wheel-page idle-effect/speed settings (telemetry-area RPM LEDs,
        // buttons, knob). Schema v9 moved these off WheelOverride / MozaProfile
        // baseline because the idle animation is a property of the wheel, not
        // the game — same as the sleep-light bundle above. Each entry holds the
        // three effect IDs (cmd 0x1D [group]) and the three per-group speeds
        // (cmd 0x1E [group] [BE u16 ms]).
        public Dictionary<Guid, WheelIdleSettings> WheelIdleByPageGuid { get; set; }
            = new Dictionary<Guid, WheelIdleSettings>();

        // Per-wheel-page multi-mode thumb dial (wheel cmd 0x28 + session FF kind=18
        // labels). A property of the rim, shared across profiles.
        public Dictionary<Guid, WheelMultiDialSettings> WheelMultiDialByPageGuid { get; set; }
            = new Dictionary<Guid, WheelMultiDialSettings>();

        // Per-wheel-page Steering Wheel Inertia (hands-off protection, base cmd 0x13,
        // raw 100..4000). It describes the rim, so it follows the attached wheel and
        // is shared across profiles; the Hands-off Protection toggle stays on the
        // profile. Absence = base keeps its stored value (seeded from it on first apply).
        public Dictionary<Guid, int> WheelNaturalInertiaByPageGuid { get; set; }
            = new Dictionary<Guid, int>();

        // ===== Dashboard Telemetry =====
        public bool TelemetryEnabled { get; set; } = false;

        /// <summary>
        /// LEGACY drain source only — the master channel mapper's defaults now live on
        /// their own profile store, <see cref="ChannelDefaultsStore"/>. Nothing reads
        /// this at runtime; <c>ProfileCoordinator.MigrateMasterDefaultsToProfiles</c>
        /// copies it into that store's first profile once, guarded by
        /// <see cref="MasterDefaultsMigratedToProfiles"/>, then clears it.
        /// </summary>
        public Dictionary<string, string> TelemetryDefaultMappings { get; set; }
            = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>One-shot sentinel for the master-defaults drain above. Set the
        /// first time the profile system initialises on this build, so a user who
        /// afterwards clears the migrated profile's mappings doesn't get them
        /// re-seeded.</summary>
        public bool MasterDefaultsMigratedToProfiles { get; set; } = false;

        /// <summary>
        /// The master channel mapper's own profile list — independent of
        /// <see cref="ProfileStore"/> above, with its own selector in that dialog and
        /// its own per-game switching. Serialized in this same blob, so both stores
        /// persist through one SaveCommonSettings.
        /// </summary>
        public MozaChannelDefaultsStore ChannelDefaultsStore { get; set; }
            = new MozaChannelDefaultsStore();

        /// <summary>Each device page's own profile store (wheel / wheelbase / dash).
        /// The device-page settings live here, not on <see cref="ProfileStore"/>.</summary>
        public DeviceProfileRegistry DeviceProfiles { get; set; } = new DeviceProfileRegistry();

        /// <summary>Per-wheel-page LED settings shared by every profile, for the RPM /
        /// Buttons / Knobs tabs whose "Global settings" toggle is on (the toggles live
        /// here too). Absent = every tab uses the active device profile.</summary>
        public Dictionary<Guid, WheelGlobalLedSettings> WheelGlobalLedByPageGuid { get; set; }
            = new Dictionary<Guid, WheelGlobalLedSettings>();

        /// <summary>One-shot sentinel for <c>DeviceProfileMigration.Run</c>. True on new
        /// installs (nothing to split); the initializer stays false for upgrades.</summary>
        public bool DeviceProfilesSplit { get; set; } = false;

        /// <summary>The device-scoped half of the main profile store at split time
        /// (game-link state + per-profile identity and device fields). Seeds a device
        /// first seen after the split. Null when there was nothing to split.</summary>
        public Newtonsoft.Json.Linq.JObject? LegacyDeviceProfileSnapshot { get; set; }

        // Name of the active dashboard profile (empty = use first available)
        public string TelemetryProfileName { get; set; } = "";

        // User-loaded .mzdash file path (empty = use builtin profile)
        public string TelemetryMzdashPath { get; set; } = "";

        // Files tab -> DASHBOARD UPLOAD -> Source radio. Plugin-global on
        // purpose: it is a preference about how the user likes to PICK a
        // dashboard, not a property of a wheel — so the wheel page and the CM2
        // dash page (which share one DashboardFilesControl instance type) share
        // it. LocalFile preserves the previously hardcoded XAML IsChecked.
        // Serializes as an int — there is no StringEnumConverter anywhere in
        // this project — so LocalFile must stay pinned at 0.
        public DashboardUploadSource DashboardUploadSourceMode { get; set; }
            = DashboardUploadSource.LocalFile;

        // Last dashboard name picked in the Files-tab library combo. A stale
        // name simply misses the combo's Items.Contains test and falls through
        // to index 0 — no failure mode.
        public string LastUploadLibraryName { get; set; } = "";

        // Directory the .mzdash OpenFileDialog opens in. Convenience only; the
        // file itself is deliberately NOT restored, so the Upload button stays
        // correctly disabled until the user actually picks one.
        public string LastUploadFileDirectory { get; set; } = "";

        // Upload the .mzdash dashboard to the wheel on every telemetry start.
        // PitHouse does this on every connection — the wheel may require it.
        public bool TelemetryUploadDashboard { get; set; } = false;

        // Download dashboards from the wheel when it reports them.
        public bool TelemetryDownloadDashboard { get; set; } = false;

        // Node ceiling for the SimHub .djson importer's sub-dashboard page expansion.
        // 0 = the converter's proven default. An oversized dashboard locks the wheel's
        // firmware, so this is the knob for bisecting the real limit against hardware.
        public int DjsonImportMaxNodes { get; set; } = 0;

        // Dashboard sharing (Files tab Export…): the author name the export dialog
        // pre-fills, and where its Save dialog opens. Convenience only.
        public string ShareAuthorName { get; set; } = "";
        public string LastShareDirectory { get; set; } = "";

        /// <summary>
        /// FSR V1 active built-in dashboard/page index (0..18), keyed by wheel-page
        /// GUID. The plugin selects it by sending the group-0x32 cmd-0x81 index write
        /// (<see cref="Azom.Telemetry.Display.Fsr1DisplayEmitter.BuildSelect"/>); the
        /// wheel also changes it via its HID button combo and reports it back. Absent
        /// = default 0. Per-wheel (not per-game) — the wheel shows one dashboard.
        /// </summary>
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore,
            DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
        public Dictionary<Guid, int> Fsr1ActiveDashboardByWheelGuid { get; set; }
            = new Dictionary<Guid, int>();

        // NOTE: the CM1-vs-CM2 verdict is intentionally NOT persisted. It's a
        // statement about what's physically on the bus right now and is re-derived
        // each boot by the discriminator (see Fsr1Cm1MappingCoordinator.DashIsCm1).
        // A prior persisted form (DashIsCm1ByGuid, keyed by the constant CM1 GUID)
        // made a single mis-latch permanent and global; it has been removed. Any
        // stale value left in an existing settings file is ignored and dropped on
        // the next save.

        /// <summary>CM1 selected dashboard page index (1-based), per dash GUID. Set via the
        /// 0x32/0x81 select command and reported back by the dash's Param-6 log. Absent = 1.</summary>
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore,
            DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
        public Dictionary<Guid, int> Cm1ActiveDashboardByGuid { get; set; }
            = new Dictionary<Guid, int>();

        /// <summary>Dashboard shown while no game runs, per device page (wheel page GUID,
        /// <c>Cm2PageGuid</c>): a dashboard name from that device's list. Per device, not
        /// per profile. Absent = off. See <c>IdleDashboardCoordinator</c>.</summary>
        public Dictionary<Guid, string> IdleDashboardByPageGuid { get; set; }
            = new Dictionary<Guid, string>();

        /// <summary>Index form of <see cref="IdleDashboardByPageGuid"/> for the fixed-page
        /// screens: FSR V1 (wheel page GUID, 0..18) and CM1 (<c>Cm1PageGuid</c>, 1-based).</summary>
        public Dictionary<Guid, int> IdleDashboardIndexByPageGuid { get; set; }
            = new Dictionary<Guid, int>();

        /// <summary>Pages whose idle dashboard also shows in game while not driving
        /// (paused, menus, replay, spectating). Absent = only when no game runs.</summary>
        public Dictionary<Guid, bool> IdleDashboardWhenNotDrivingByPageGuid { get; set; }
            = new Dictionary<Guid, bool>();

        // --- MOZA Multi-Function Stalks: truck-sim keyboard emulation ---

        /// <summary>Stalks operating mode for profiles without their own
        /// (<see cref="MozaProfile.StalksMode"/>). <see cref="StalkMode.ButtonBox"/> = the
        /// plugin does nothing (raw HID buttons). <see cref="StalkMode.TruckSim"/> enables
        /// ETS2/ATS keyboard emulation from the button map below; new installs start
        /// in TruckSim (<see cref="CreateForNewInstall"/>).</summary>
        public StalkMode StalksMode { get; set; } = StalkMode.ButtonBox;

        /// <summary>Per-button map + wiper/light stage config used in
        /// <see cref="StalkMode.TruckSim"/>, for profiles without their own
        /// (<see cref="MozaProfile.StalksTruckSim"/>).</summary>
        public StalkTruckSimSettings StalksTruckSim { get; set; } = new StalkTruckSimSettings();

    }

    /// <summary>
    /// Per-wheel-page sleep-light bundle stored on
    /// <see cref="AzomPluginSettings.WheelSleepByPageGuid"/>. Wraps the
    /// four wheel sleep-light fields into one dict-value so the JSON shape
    /// stays compact and adding a future field doesn't require a new dict.
    /// All fields use -1 (or null for the color array) as the "not set"
    /// sentinel, matching <see cref="WheelOverride"/> convention.
    /// </summary>
    public sealed class WheelSleepSettings
    {
        // cmd 0x20: 0 = Off, 1 = Breathing. Older builds stored 2-6, which the
        // wheel never keeps (reads back 1), so those load as Breathing.
        private int _mode = -1;
        public int Mode { get => _mode; set => _mode = value > 1 ? 1 : value; }
        public int TimeoutMin { get; set; } = -1;    // cmd 0x21 BE u16 minutes
        public int SpeedMs { get; set; } = -1;       // cmd 0x22 BE u16 ms
        public int[]? Color { get; set; }            // packed R<<16|G<<8|B (single)

        public WheelSleepSettings Clone()
        {
            return new WheelSleepSettings
            {
                Mode = Mode,
                TimeoutMin = TimeoutMin,
                SpeedMs = SpeedMs,
                Color = Color != null ? (int[])Color.Clone() : null,
            };
        }
    }

    /// <summary>
    /// Per-wheel-page idle-effect + idle-speed bundle stored on
    /// <see cref="AzomPluginSettings.WheelIdleByPageGuid"/>. Wraps the
    /// three telemetry/buttons/knob effect IDs and the three matching
    /// per-group speed values (ms) into one dict-value, mirroring the
    /// per-page sleep bundle (<see cref="WheelSleepSettings"/>).
    /// All fields use -1 as the "not set" sentinel.
    /// </summary>
    public sealed class WheelIdleSettings
    {
        public int TelemetryEffect { get; set; } = -1;   // cmd 0x1D [0]
        public int ButtonsEffect { get; set; } = -1;     // cmd 0x1D [1]
        public int KnobEffect { get; set; } = -1;        // cmd 0x1D [3]
        public int TelemetrySpeedMs { get; set; } = -1;  // cmd 0x1E [0] [BE u16]
        public int ButtonsSpeedMs { get; set; } = -1;    // cmd 0x1E [1] [BE u16]
        public int KnobSpeedMs { get; set; } = -1;       // cmd 0x1E [3] [BE u16]
        // Per-knob breathing colour, packed 0xRRGGBB, visual knob order (cmd 0x1F 03 02 [k]).
        // Null = none saved; a slot of -1 = leave that knob's colour alone.
        public int[]? KnobBreathColors { get; set; }

        public WheelIdleSettings Clone()
        {
            return new WheelIdleSettings
            {
                TelemetryEffect = TelemetryEffect,
                ButtonsEffect = ButtonsEffect,
                KnobEffect = KnobEffect,
                TelemetrySpeedMs = TelemetrySpeedMs,
                ButtonsSpeedMs = ButtonsSpeedMs,
                KnobSpeedMs = KnobSpeedMs,
                KnobBreathColors = KnobBreathColors != null ? (int[])KnobBreathColors.Clone() : null,
            };
        }

        /// <summary>Set one knob's saved breathing colour, growing the array
        /// (unset slots -1) without mutating one a reader may hold.</summary>
        public void SetKnobBreathColor(int knob, int packedRgb)
        {
            if (knob < 0 || knob >= MozaData.WheelKnobMax) return;
            var next = new int[MozaData.WheelKnobMax];
            for (int i = 0; i < next.Length; i++)
                next[i] = KnobBreathColors != null && i < KnobBreathColors.Length ? KnobBreathColors[i] : -1;
            next[knob] = packedRgb;
            KnobBreathColors = next;
        }
    }

    /// <summary>One dial position's left/right control labels.</summary>
    public sealed class MultiDialLabel
    {
        public string Left { get; set; } = "";
        public string Right { get; set; } = "";
    }

    /// <summary>
    /// Per-wheel-page multi-mode thumb dial stored on
    /// <see cref="AzomPluginSettings.WheelMultiDialByPageGuid"/>. -1 / null = no
    /// opinion (the wheel keeps its own value). Replace <see cref="Labels"/> with a
    /// new list rather than editing it — readers may hold the old one.
    /// </summary>
    public sealed class WheelMultiDialSettings
    {
        public int Enabled { get; set; } = -1;   // cmd 0x28 00
        public int Knob { get; set; } = -1;      // logical knob; wire index via WheelModelInfo.MultiDialKnobOrder
        public int Left { get; set; } = -1;      // cmd 0x28 02 00, 1 = included
        public int Right { get; set; } = -1;     // cmd 0x28 02 01, 1 = included
        // Wheels with a thumb-wheel choice (WheelModelInfo.MultiDialThumbWheels): the
        // bound wheel's index, 0xFF = none. Unset falls back to Left/Right.
        public int LeftWheel { get; set; } = -1;
        public int RightWheel { get; set; } = -1;
        public List<MultiDialLabel>? Labels { get; set; }   // FF kind=18, by position

        public WheelMultiDialSettings Clone()
        {
            List<MultiDialLabel>? labels = null;
            if (Labels != null)
            {
                labels = new List<MultiDialLabel>(Labels.Count);
                foreach (var l in Labels)
                    labels.Add(new MultiDialLabel { Left = l?.Left ?? "", Right = l?.Right ?? "" });
            }
            return new WheelMultiDialSettings
            {
                Enabled = Enabled, Knob = Knob, Left = Left, Right = Right,
                LeftWheel = LeftWheel, RightWheel = RightWheel, Labels = labels,
            };
        }
    }

    /// <summary>
    /// Truck-sim keyboard-mapping config for the MOZA Multi-Function Stalks. Stored
    /// on <see cref="MozaProfile.StalksTruckSim"/>, with
    /// <see cref="AzomPluginSettings.StalksTruckSim"/> as the fallback. New installs start from
    /// <see cref="CreateEts2Defaults"/>; the field initializers keep the button map
    /// empty so an existing settings file's map is never merged with defaults.
    /// </summary>
    public sealed class StalkTruckSimSettings
    {
        /// <summary>0-based stalk button index → action. Absent = unmapped.</summary>
        public Dictionary<int, StalkAction> ButtonActions { get; set; }
            = new Dictionary<int, StalkAction>();

        // Cycle keys for the stage-cycle controls (game keybinds; ETS2 defaults).
        public string WiperForwardKey { get; set; } = "P";     // ETS2 wipers forward
        public string WiperBackKey { get; set; } = "Minus";    // ETS2 "wipers back"
        public string LightCycleKey { get; set; } = "L";       // ETS2 light-mode cycle

        // Turn-signal keys (toggle in-game). The neutral position re-taps whichever
        // side is active to cancel it.
        public string IndicatorLeftKey { get; set; } = "[";
        public string IndicatorRightKey { get; set; } = "]";

        /// <summary>How long the blinker stays lit after it is switched on, in seconds.
        /// A neutral-position cancel that lands sooner is deferred until the time is up,
        /// so a quick flick of the lever still signals. 0 = cancel immediately.</summary>
        public int IndicatorMinBlinkSeconds { get; set; } = 3;

        // Stage models.
        public int WiperStageCount { get; set; } = 4;
        public bool WiperForwardWraps { get; set; } = false;   // ETS2 wiper key does not wrap
        public int LightStageCount { get; set; } = 3;          // lights: forward-only wrap (L)

        // Key output timing (ms).
        public int KeyHoldMs { get; set; } = 30;
        public int KeyGapMs { get; set; } = 40;

        /// <summary>Per-button press lockout (ms): after a press, that button's edges are
        /// ignored for this long so contact chatter can't re-fire the action. 0 = off.</summary>
        public int DebounceMs { get; set; } = 20;

        public StalkTruckSimSettings Clone()
        {
            var c = new StalkTruckSimSettings
            {
                WiperForwardKey = WiperForwardKey,
                WiperBackKey = WiperBackKey,
                LightCycleKey = LightCycleKey,
                IndicatorLeftKey = IndicatorLeftKey,
                IndicatorRightKey = IndicatorRightKey,
                IndicatorMinBlinkSeconds = IndicatorMinBlinkSeconds,
                WiperStageCount = WiperStageCount,
                WiperForwardWraps = WiperForwardWraps,
                LightStageCount = LightStageCount,
                KeyHoldMs = KeyHoldMs,
                KeyGapMs = KeyGapMs,
                DebounceMs = DebounceMs,
                ButtonActions = new Dictionary<int, StalkAction>(),
            };
            if (ButtonActions != null)
                foreach (var kv in ButtonActions)
                    c.ButtonActions[kv.Key] = kv.Value?.Clone() ?? new StalkAction();
            return c;
        }

        /// <summary>Populate the ETS2/ATS default button map (0-based button indices,
        /// i.e. HID button number − 1): light knob 1–3, high beam 4/5, turn signals
        /// 8/9/10, wipers single-swipe 20 and stages 21–24.</summary>
        public static StalkTruckSimSettings CreateEts2Defaults()
        {
            var s = new StalkTruckSimSettings();
            s.ApplyEts2Defaults();
            return s;
        }

        /// <summary>Reset to the ETS2/ATS defaults; see <see cref="CreateEts2Defaults"/>.</summary>
        public void ApplyEts2Defaults()
        {
            WiperForwardKey = "P";
            WiperBackKey = "Minus";
            LightCycleKey = "L";
            IndicatorLeftKey = "[";
            IndicatorRightKey = "]";
            IndicatorMinBlinkSeconds = 3;
            WiperStageCount = 4;
            WiperForwardWraps = false;
            LightStageCount = 3;

            ButtonActions = new Dictionary<int, StalkAction>
            {
                { 0, new StalkAction { Kind = StalkActionKind.LightStage, Stage = 0 } }, // btn1 lights off
                { 1, new StalkAction { Kind = StalkActionKind.LightStage, Stage = 1 } }, // btn2 accessory
                { 2, new StalkAction { Kind = StalkActionKind.LightStage, Stage = 2 } }, // btn3 headlights
                { 3, new StalkAction { Kind = StalkActionKind.Momentary, Key = "K" } },  // btn4 high beam toggle
                { 4, new StalkAction { Kind = StalkActionKind.ReleaseHeld } },           // btn5 neutral: releases the flash
                { 5, new StalkAction { Kind = StalkActionKind.LatchKey, Key = "J" } },   // btn6 flash: latch J until neutral (btn5)
                { 7, new StalkAction { Kind = StalkActionKind.IndicatorRight } },        // btn8 right
                { 8, new StalkAction { Kind = StalkActionKind.IndicatorCancel } },       // btn9 neutral/cancel
                { 9, new StalkAction { Kind = StalkActionKind.IndicatorLeft } },         // btn10 left
                { 19, new StalkAction { Kind = StalkActionKind.WiperSingleSwipe } },     // btn20 single swipe
                { 20, new StalkAction { Kind = StalkActionKind.WiperStage, Stage = 0 } },// btn21 off
                { 21, new StalkAction { Kind = StalkActionKind.WiperStage, Stage = 1 } },// btn22 intermittent
                { 22, new StalkAction { Kind = StalkActionKind.WiperStage, Stage = 2 } },// btn23 low
                { 23, new StalkAction { Kind = StalkActionKind.WiperStage, Stage = 3 } },// btn24 hi
            };
        }
    }
}
