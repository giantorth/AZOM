using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using Azom.Devices;
using Azom.Protocol;
using Azom.Devices.MBooster;
using Azom.Devices.Motion;
using Azom.Devices.Led;

namespace Azom.UI
{
    /// <summary>Pure-function text builders for the Diagnostics tab panels.</summary>
    internal static class DiagnosticsTextBuilder
    {
        // ── Field formatters ────────────────────────────────────────────

        public static string Blank(string s) => string.IsNullOrEmpty(s) ? "—" : s;
        // maskIds (builder parameter): mask identifiers completely, for the on-screen
        // render under Streamer Mode. Bundles keep the tail-visible redaction.
        public static string Redact(string s, bool full = false) => MozaLog.RedactId(s, full);
        public static string RedactBytes(byte[] b, bool full = false) => MozaLog.RedactBytesHex(b, full);
        // Identifiers otherwise printed in full.
        private static string RawId(string s, bool maskIds) => maskIds ? Redact(s, full: true) : Blank(s);
        public static string Hex(byte[] b) => b == null || b.Length == 0 ? "—" : BitConverter.ToString(b);

        private static string TorqueBoostText(MozaData d)
        {
            if (!Devices.BaseModelInfo.HasTorqueBoost(d.BaseModelName,
                    Devices.BaseModelInfo.ExtractHardwareCode(d.BaseSwVersion, d.BaseHwVersion)))
                return "n/a (model)";
            if (!d.BaseSupportsTorqueBoost)
                return "n/a (needs >= 1.2.12.4)";
            switch (d.BaseTorqueBoost)
            {
                case MozaData.TorqueBoostUnread: return "unread";
                case 1: return "unlocked";
                case 0: return "stock";
                default: return $"raw {d.BaseTorqueBoost}";
            }
        }
        private static string FfbStyleText(MozaData d)
        {
            if (!d.BaseSupportsFfbStyle)
                return "n/a (needs >= 1.2.12.0)";
            switch (d.FfbStyle)
            {
                case -1: return "unread";
                case 0: return "soft";
                case 1: return "normal";
                case 2: return "strong";
                default: return $"raw {d.FfbStyle}";
            }
        }
        public static string JoinList(IReadOnlyList<string> l)
            => l == null || l.Count == 0 ? "(empty)" : string.Join(", ", l);
        public static string TruncateId(string id)
            => string.IsNullOrEmpty(id) ? "—" : (id.Length > 40 ? id.Substring(0, 40) + "…" : id);

        /// <summary>Plugin assembly version (AssemblyInformationalVersion, +sha stripped).</summary>
        public static string GetPluginVersion() => s_pluginVersion ??= ComputePluginVersion();

        // Fixed for the assembly's lifetime; the banner tick asked for it twice a
        // second and each call was an attribute reflection.
        private static string? s_pluginVersion;

        private static string ComputePluginVersion()
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                var info = (AssemblyInformationalVersionAttribute?)Attribute
                    .GetCustomAttribute(asm, typeof(AssemblyInformationalVersionAttribute));
                var s = info?.InformationalVersion;
                if (!string.IsNullOrEmpty(s))
                {
                    int plus = s!.IndexOf('+');
                    return plus >= 0 ? s.Substring(0, plus) : s;
                }
                return asm.GetName().Version?.ToString() ?? "unknown";
            }
            catch { return "unknown"; }
        }

        /// <summary>Host SimHub version (SimHub.Plugins.Configuration.SimHubVersion); "—" when unavailable.</summary>
        public static string GetSimHubVersion()
        {
            if (s_simHubVersion != null) return s_simHubVersion;
            string v = ComputeSimHubVersion();
            if (v != "—") s_simHubVersion = v;
            return v;
        }

        private static string? s_simHubVersion;

        private static string ComputeSimHubVersion()
        {
            // SimHubWPF.exe's PE version resource is always 1.0.0.0; the real
            // release string is published by the host at startup.
            try
            {
                string? v = SimHub.Plugins.Configuration.SimHubVersion?.Version;
                return string.IsNullOrWhiteSpace(v) ? "—" : v!.Trim();
            }
            catch { return "—"; }
        }

        // ── Per-panel builders ──────────────────────────────────────────

        public static string BuildPluginInfo()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Version:        {GetPluginVersion()}");
            string? migrated = AzomPlugin.Instance?.Settings?.MigratedFromVersion;
            if (!string.IsNullOrEmpty(migrated))
                sb.AppendLine($"Migrated from:  {migrated}");
            sb.Append($"SimHub:         {GetSimHubVersion()}");
            return sb.ToString();
        }

        /// <summary>Main profile plus each device page's own store and its current pick.</summary>
        public static string BuildProfiles(AzomPlugin plugin)
        {
            var sb = new StringBuilder();
            var s = plugin?.Settings;
            sb.Append($"Main:           {s?.ProfileStore?.CurrentProfile?.Name ?? "<none>"} "
                      + $"({s?.ProfileStore?.Profiles.Count ?? 0} profiles)  split={s?.DeviceProfilesSplit}");
            var dp = plugin?.DeviceProfiles;
            if (dp != null)
                foreach (var line in dp.DescribeStores())
                    sb.Append(Environment.NewLine + "Device:         " + line);
            sb.Append(Environment.NewLine + "Wheels/model:   " + (s?.MultipleWheelsPerModel == true ? "multiple" : "one device per model"));
            var bindings = plugin?.WheelDeviceBindings;
            if (bindings != null)
                foreach (var line in bindings.Describe())
                    sb.Append(Environment.NewLine + "Wheel device:   " + line);
            var home = plugin?.BaseSettingsHome;
            if (home != null)
                sb.Append(Environment.NewLine + "Base tab:       " + home.Describe());
            var rescale = plugin?.BaseFfbRescale;
            if (rescale != null)
                sb.Append(Environment.NewLine + "FFB set for:    " + rescale.DescribeState());
            var mboosterHome = plugin?.MBoosterSettingsHome;
            if (mboosterHome != null)
                sb.Append(Environment.NewLine + "mBooster:       " + mboosterHome.Describe());
            return sb.ToString();
        }

        /// <summary>Control Mapper variant-bridge state; see ControlMapperBridge.BuildDiagnostics.</summary>
        public static string BuildControlMapper(AzomPlugin plugin)
        {
            var bridge = plugin?.ControlMapperBridge;
            if (bridge == null) return "(bridge disabled — EnableControlMapperVariants is false)";
            try { return bridge.BuildDiagnostics(); }
            catch (Exception ex) { return $"(failed: {ex.Message})"; }
        }

        public static string BuildUsbDetection(AzomPlugin plugin, bool maskIds = false)
        {
            var sb = new StringBuilder();
            var ports = MozaPortDiscovery.Instance.Enumerate();
            var source = MozaPortDiscovery.Instance.Source;
            string fallbackState;
            if (MozaPortDiscovery.Instance.TryGetProbeCandidates(out var probeCandidates))
            {
                var names = new List<string>(probeCandidates.Count);
                for (int i = 0; i < probeCandidates.Count; i++) names.Add(probeCandidates[i].PortName);
                fallbackState = names.Count == 0
                    ? "not used (registry is authoritative)"
                    : $"limited to MOZA ports on another driver: {string.Join(", ", names)}";
            }
            else
            {
                fallbackState = source == MozaDiscoverySource.Sysfs
                    ? "not used (enumeration is authoritative)"
                    : "armed (sweeps ports the registry can't classify)";
            }
            sb.AppendLine($"Source:         {source}  (probe fallback: {fallbackState})");
            sb.AppendLine($"Platform:       {Protocol.WineHost.Describe()}");
            if (Protocol.WineHost.IsWine)
                sb.AppendLine($"Native exec:    {(Protocol.WineNativeExec.Available ? "available" : "UNAVAILABLE (no cold-start warm-up)")}  last: {Protocol.WineNativeExec.LastRun}");
            var hid = Protocol.WineHidDiagnostics.Capture(plugin.HidReader);
            if (hid != null)
            {
                string Pids(IEnumerable<ushort> pids) => string.Join(",", pids.Select(p => $"0x{p:X4}"));
                sb.AppendLine($"Wine HID:       hidraw=[{Pids(hid.Hidraw.Keys)}] open=[{Pids(hid.OpenPids)}] dead=[{Pids(hid.DeadPids)}]");
                sb.AppendLine($"winebus:        {hid.Winebus}");
            }
            if (Protocol.WineHost.IsWine && Protocol.WineHost.UnixRoot != null)
                sb.AppendLine("Node access:    " + (Protocol.LinuxDeviceAccess.Supported
                    ? Protocol.LinuxDeviceAccess.Describe(Protocol.LinuxDeviceAccess.Current)
                    : "(unavailable: no native exec)"));

            if (ports.Count == 0)
            {
                sb.AppendLine($"Discovered:     (no MOZA devices — source {source})");
            }
            else
            {
                sb.AppendLine($"Discovered:     {ports.Count} device(s)");
                for (int i = 0; i < ports.Count; i++)
                {
                    var p = ports[i];
                    sb.AppendLine($"  {p.PortName,-8} VID 0x{p.Vid:X4}  PID 0x{p.Pid:X4}  {p.FriendlyName}");
                    // Second line only carries what the sysfs source adds; on
                    // Windows every field below is empty and the line is skipped.
                    if (p.DevicePath.Length > 0 || p.Serial.Length > 0)
                    {
                        string com = Protocol.WineComNameResolver.ResolveComName(p.PortName) ?? "(unresolved)";
                        sb.AppendLine($"           dev {p.DevicePath}  serial {Redact(p.Serial, maskIds)}  bus {p.InstanceId}  wine COM {com}");
                    }
                }
            }

            var osPorts = MozaPortDiscovery.LastLiveComPorts;
            sb.AppendLine($"OS COM ports:   {(osPorts.Count == 0 ? "(none)" : string.Join(", ", osPorts))}");
            var skipped = MozaPortDiscovery.LastSkippedMozaEntries;
            if (skipped.Count > 0)
            {
                sb.AppendLine($"Registry skips: {skipped.Count} MOZA entr{(skipped.Count == 1 ? "y" : "ies")} not listed as a port");
                for (int i = 0; i < skipped.Count; i++)
                    sb.AppendLine($"  {skipped[i]}");
            }

            // LastPortName is seeded from settings at startup and survives
            // Disconnect, so it is only the live port while connected.
            string wheelbasePort = plugin.Connection?.LastPortName ?? "";
            sb.Append("Assignments:    Wheelbase ");
            if (plugin.Connection?.IsConnected == true && wheelbasePort.Length > 0)
                sb.Append("→ " + wheelbasePort);
            else
                sb.Append(wheelbasePort.Length > 0 ? $"(disconnected; saved {wheelbasePort})" : "(disconnected)");
            // AB9/AB6 share one lane. LastPortName survives Disconnect, so gate on
            // IsConnected like the Hub / Base(aux) lines below — otherwise this
            // prints a port for a shifter that was unplugged.
            var ab9Conn = plugin.Ab9Manager?.Connection;
            bool ab9Connected = ab9Conn?.IsConnected == true;
            string ab9Port = ab9Connected ? ab9Conn!.LastPortName ?? "" : "";
            sb.Append("  |  ");
            sb.Append(ab9Connected
                ? Protocol.MozaUsbIds.ActiveShifterShortName(ab9Conn!.DiscoveredPid)
                : "AB9/AB6");
            sb.Append(' ');
            sb.Append(!string.IsNullOrEmpty(ab9Port) ? "→ " + ab9Port
                      : plugin.Settings?.Ab9DetectionEnabled == false ? "(detection disabled)"
                      : "(disconnected)");
            if (ab9Connected)
                sb.Append($" (FW {plugin.Data.Ab9FwVersionText})");
            string hubPort = plugin.HubConnection?.IsConnected == true
                ? plugin.HubConnection.LastPortName ?? "" : "";
            sb.Append("  |  Hub ");
            sb.Append(string.IsNullOrEmpty(hubPort) ? "(disconnected)" : "→ " + hubPort);
            sb.AppendLine();
            // Base-aux pipe only exists after a base→hub migration (broken base,
            // wheel on hub); omit the line entirely in the common case.
            string baseAuxPort = plugin.BaseAuxConnection?.IsConnected == true
                ? plugin.BaseAuxConnection.LastPortName ?? "" : "";
            if (!string.IsNullOrEmpty(baseAuxPort))
                sb.AppendLine($"                Base(aux) → {baseAuxPort}  (wheel driven via hub)");

            // Directly-USB-attached peripherals get their own lanes, which the three
            // fixed slots above don't cover — without this a pedals-only rig reads as
            // "everything disconnected" while its CRP2 is happily answering on COM7.
            var lanes = plugin.PeripheralRegistry?.Snapshot;
            if (lanes != null && lanes.Length > 0)
            {
                var live = new List<string>();
                for (int i = 0; i < lanes.Length; i++)
                {
                    var c = lanes[i];
                    if (!c.IsConnected) continue;
                    live.Add($"{LaneName(c)} → {c.Connection.LastPortName ?? c.PortName}");
                }
                if (live.Count > 0)
                    sb.AppendLine($"                Standalone: {string.Join("  |  ", live)}");
            }

            // Classified open-failure surface. AccessDenied here is the
            // "port held by another app" footgun (PitHouse etc.); a stuck
            // ConsecutiveOpenFails count with PortVanished points at hot-
            // unplug or Wine pty teardown rather than user misconfig.
            var conn = plugin.Connection;
            if (conn != null)
            {
                var f = conn.LastFailure;
                sb.AppendLine(
                    $"LastFailure:    kind={f.Kind} port={f.PortName ?? "-"} " +
                    $"consecutive={conn.ConsecutiveOpenFailures}" +
                    (f.FromProbe ? " (probe of saved port)" : "") +
                    (f.Kind != ConnectionFailureKind.None && !string.IsNullOrEmpty(f.Message) ? $"  \"{f.Message}\"" : ""));
            }

            // Device I/O gate (Connection toggle, firmware update mode).
            var inFlight = MozaSerialConnection.HandlesInFlight();
            var fw = plugin.FirmwareUpdate;
            sb.AppendLine(
                $"DeviceIo:       holds={DeviceIoGate.Holds} released={(plugin.DeviceIoReleased ? "yes" : "no")} " +
                $"firmware={fw?.Phase.ToString() ?? "-"} handles={(inFlight.Length == 0 ? "-" : string.Join(", ", inFlight))}" +
                (fw?.LastError is string fwErr ? $"  \"{fwErr}\"" : ""));
            return sb.ToString();
        }

        /// <summary>Display name for a standalone lane — the shifter lanes share a
        /// category, so the model (HGP / SGP) is what identifies them.</summary>
        private static string LaneName(StandalonePeripheralController c)
        {
            if (c.Category == MozaDeviceCategory.Shifter)
                return c.ShifterModel == ShifterModelKind.Sgp ? "SGP"
                     : c.ShifterModel == ShifterModelKind.Hgp ? "HGP"
                     : "Shifter";
            return c.Category.ToString();
        }

        /// <summary>
        /// The dedicated lanes for peripherals plugged straight into the PC (pedals /
        /// handbrake / HGP / SGP). Each is its own connection with its own detection
        /// ownership, so none of them appear in the wheelbase/AB9/hub assignment slots
        /// — a pedals-only rig otherwise reads as a total detection failure.
        ///
        /// <para><c>binary=</c> is the presence-probe latch that gates the settings
        /// reads, and <c>read=</c> whether those reads actually came back: a lane that
        /// is connected with <c>read=no</c> means the tab is showing MozaData defaults,
        /// not the device's stored calibration. <c>rx=</c> is the age of the lane's
        /// last inbound byte; the lane is polled every 5 s and the connection closes
        /// a port silent for 30 s, so a healthy lane never shows more than ~5 s.</para>
        /// </summary>
        public static string BuildStandalonePeripherals(AzomPlugin plugin, MozaData data)
        {
            var lanes = plugin.PeripheralRegistry?.Snapshot;
            if (lanes == null || lanes.Length == 0)
                return "(no directly-USB-attached peripherals — this lane claims the pedals / handbrake / " +
                       "HGP / SGP / FCS PIDs from the registry; a unit behind a wheelbase or hub is a relayed " +
                       "sub-device on that pipe instead)";

            var sb = new StringBuilder();
            sb.AppendLine($"Discovered:     {lanes.Length} dedicated lane(s)");
            for (int i = 0; i < lanes.Length; i++)
            {
                var c = lanes[i];
                string port = c.Connection.LastPortName ?? c.PortName;
                string state =
                    !c.IsConnected     ? "disconnected"
                    : c.BinaryConfirmed ? "connected"
                                        : "connected (probing)";
                sb.AppendLine(
                    $"  [{i}] {LaneName(c),-9} {port,-6}  state={state}  " +
                    $"pid={Blank(c.Connection.DiscoveredPid ?? "")}  binary={(c.BinaryConfirmed ? "yes" : "no")}");
                // SharedFlagSet drives the UI tab; OwnsPeripheral says writes route
                // here. They diverge when a base/hub pipe answered for the same
                // peripheral first, which is what makes a "my tab is empty" report
                // diagnosable from the bundle alone.
                string read = c.Category == MozaDeviceCategory.Pedals
                        ? (data.PedalsSettingsRead ? "yes" : "no")
                    : c.Category == MozaDeviceCategory.Handbrake
                        ? (data.HandbrakeSettingsRead ? "yes" : "no")
                    : c.Category == MozaDeviceCategory.Fcs
                        ? (data.Fcs.SettingsRead ? "yes" : "no")
                        : "n/a";
                // capture= is this lane's CaptureLabel, i.e. the exact "source" column
                // its frames carry in serial-capture-*.txt — ties a row to its traffic.
                var rxAge = c.Connection.InboundAge;
                string rx = rxAge.HasValue ? $"{(long)rxAge.Value.TotalMilliseconds} ms ago" : "—";
                sb.AppendLine(
                    $"        tabFlag={(c.SharedFlagSet ? "set" : "clear")}  " +
                    $"ownsWrites={(c.OwnsPeripheral ? "yes" : "no")}  settingsRead={read}  " +
                    $"pendingReads={c.Lane.PendingResponses.PendingCount}  rx={rx}  capture={c.Connection.CaptureLabel}");
                var f = c.Connection.LastFailure;
                if (f.Kind != ConnectionFailureKind.None)
                    sb.AppendLine($"        lastFailure={f.Kind} port={Blank(f.PortName ?? "")} '{f.Message}'");
            }
            return sb.ToString().TrimEnd();
        }

        public static string BuildMBoosterDevices(AzomPlugin plugin, MozaData data, bool maskIds = false)
        {
            var registry = plugin.MBoosterRegistry;
            if (registry == null || registry.Devices.Count == 0)
                return "(no mBooster pedals detected — USB discovery needs VID 0x346E PID 0x0008 in the Windows USB enum; " +
                       "a unit on a wheelbase/hub pedal port registers as a routed lane once dev 0x19 answers the model probe)";

            var sb = new StringBuilder();
            var devs = registry.Devices;
            sb.AppendLine($"Discovered:     {devs.Count} mBooster device(s)");
            var shakeItGains = plugin.MBoosterShakeItGains();
            sb.AppendLine(
                $"Vibration src:  {plugin.Settings?.MBoosterHapticsSource} " +
                $"(routed={(plugin.MBoosterRoutedToShakeIt ? "ShakeIt" : "plugin tab")}, " +
                $"ready={(plugin.IsMBoosterShakeItReady ? "yes" : "no")}, " +
                $"SimHub device added={(plugin.MBoosterDeviceExtensionActive ? "yes" : "no")}, " +
                $"gain T={shakeItGains[0]:0.###} B={shakeItGains[1]:0.###} C={shakeItGains[2]:0.###}, " +
                $"rescale={(plugin.MBoosterRescaleEffects ? "on" : "off")})");
            sb.AppendLine($"Wheel slip:     {plugin.WheelSlipDiagnostics}");
            // Merged (post role-merge) positions — what the trace graph and the
            // game-facing properties actually receive. "max seen" proves whether
            // pedal input ever flowed through the merge this session, settling
            // "the graph never moved" vs "nobody pressed during capture".
            var (maxT, maxB, maxC) = registry.MaxMergedPositionsSeen;
            sb.AppendLine(
                $"Merged pos:     T={data.ThrottlePosition} B={data.BrakePosition} C={data.ClutchPosition}" +
                $"  (max seen this session: T={maxT} B={maxB} C={maxC})");
            double biteOutput = plugin.ClutchBiteOutputPct;
            double biteTravel = plugin.ClutchBiteTravelPct();
            string BitePct(double v) => double.IsNaN(v) ? "—" : v.ToString("F1", CultureInfo.InvariantCulture) + "%";
            var biteSource = plugin.BitePointSource;
            var biteChosen = plugin.ChosenBitePointSource;
            sb.AppendLine(
                $"Bite point:     {(plugin.CurrentClutchBitePointPct < 0 ? "—" : plugin.CurrentClutchBitePointPct + "%")} " +
                $"({biteSource}{(biteChosen != biteSource ? ", chosen " + biteChosen : "")}) = " +
                $"{BitePct(biteOutput)} clutch pedal output = {BitePct(biteTravel)} travel; " +
                $"manual {BitePct(plugin.ClutchBiteManualPct)}; calibrating {plugin.ClutchCalibrationOn}");
            for (int i = 0; i < devs.Count; i++)
            {
                var d = devs[i];
                string id = MBoosterDeviceController.ShortIdentity(d.Identity);
                string state =
                    d.Detected      ? "detected"
                    : d.IsConnected ? "connected (probing)"
                                    : "disconnected";
                var s = d.CurrentSettings;
                string roleStr = s != null ? s.Role.ToString() : "(waiting for serial)";
                string livePort = d.Connection?.LastPortName ?? "";
                string port = string.IsNullOrEmpty(livePort) ? d.PortName : livePort;
                int sleepMinutes = plugin.MBoosterSleepMinutes(d.Identity);
                sb.AppendLine(
                    $"  [{i}] {port,-6}  role={roleStr,-8}  state={state}  " +
                    $"hidPos={d.LastHidPosition.ToString("F3", CultureInfo.InvariantCulture)}  " +
                    $"sleep={(sleepMinutes < 0 ? "—" : sleepMinutes.ToString())}  id={id}");
                // Device-reported identity (learned over the Moza wire) — confirms
                // the serial-interrogation path on real hardware + shows the chain size.
                string serialStr = string.IsNullOrEmpty(d.Serial) ? "—" : Redact(d.Serial!, maskIds);
                sb.AppendLine(
                    $"        serial={serialStr}  " +
                    $"model='{(string.IsNullOrEmpty(d.ModelName) ? "—" : d.ModelName)}'  " +
                    $"subDevs={d.SubDeviceCount}  container={RawId(d.ContainerId, maskIds)}");
                // Per-axis role resolution for a chained lane — the actual
                // routing (which HID axis drives throttle/brake/clutch), so a
                // mis-mapping is visible straight from the bundle.
                if (d.AxisSlotCount > 1)
                {
                    // ax<i>[+/-/?] = role — + connected, - not connected, ? unknown
                    // (device hasn't streamed a "PD Linked" diagnostic this session).
                    // axes= is the raw HID count: 0 means the HID never paired.
                    var connected = d.ConnectedAxes;
                    var roleParts = new System.Collections.Generic.List<string>();
                    for (int a = 0; a < d.AxisSlotCount; a++)
                    {
                        string flag = connected == null ? "?" : (a < connected.Length && connected[a] ? "+" : "-");
                        roleParts.Add($"ax{a}[{flag}]={d.AxisRole(a, s)}");
                    }
                    // Roles resolve against the CONNECTED count — the count the
                    // effect workers, calibration writes and position merge all
                    // use. Reporting the raw-count answer here (as this did)
                    // makes a bundle disagree with the pipeline it's meant to
                    // explain, which is how a role mix-up stays hidden.
                    sb.AppendLine($"        axes={d.AxisCount}  connected={d.ConnectedAxisCount}  roles({(d.DeviceRolesKnown ? "device" : "profile")})=[{string.Join(", ", roleParts)}]");
                }
                AppendMBoosterPedalConfig(sb, registry, d, s, maskIds);
                AppendMBoosterStatusRegisters(sb, d);
                // Routed chain: which chained ids announced themselves, and
                // whether they went on to ANSWER — the pair that decides
                // whether each pedal gets its own singleton registers or both
                // fall back to the host and share one set (bug 34JAASN5).
                if (d.IsRouted)
                {
                    var chain = d.RoutedChainIds;
                    if (chain.Length > 0)
                    {
                        var parts = new System.Collections.Generic.List<string>();
                        foreach (var dev in chain)
                            parts.Add($"0x{dev:x2}{(d.DeviceHasAnswered(dev) ? "(answers)" : "(silent)")}");
                        sb.AppendLine($"        routedChain=[{string.Join(", ", parts)}]  addressable=[{string.Join(", ", System.Array.ConvertAll(d.MotorIds, x => $"0x{x:x2}"))}]");
                    }
                    else
                    {
                        sb.AppendLine("        routedChain=[none announced]");
                    }
                }
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// The group-35 status registers real Pit House polls: 0xB4 (sleep
        /// minutes), 0x21-0x23 (channel role map), and 0x0D/0x24, which read as
        /// per-unit constants in every capture so far and are printed raw so a
        /// bundle from a different topology can settle what they mean. See
        /// docs/protocol/devices/mbooster.md.
        /// </summary>
        private static void AppendMBoosterStatusRegisters(StringBuilder sb, MBoosterDeviceController d)
        {
            var regs = d.StatusRegisters();
            if (regs.Count == 0) return;
            var parts = new System.Collections.Generic.List<string>();
            foreach (var kv in regs)
            {
                // Key is "<dev hex>:mbooster-<name>" — drop the shared prefix.
                int cut = kv.Key.IndexOf(":mbooster-", StringComparison.Ordinal);
                string label = cut >= 0
                    ? kv.Key.Substring(0, cut + 1) + kv.Key.Substring(cut + ":mbooster-".Length)
                    : kv.Key;
                parts.Add($"{label}={kv.Value}");
            }
            parts.Sort(StringComparer.Ordinal);
            sb.AppendLine($"        status=[{string.Join(", ", parts)}]");
        }

        /// <summary>
        /// Per-pedal type, resolved motor/config device id, and the calibration +
        /// Pedal Feel values for one lane.
        ///
        /// The type (active/passive) and the device id are the pair that decides
        /// whether config writes reach hardware at all: only ACTIVE pedals count
        /// toward chain-ness, and a lane with one active pedal must address the
        /// host for everything (bundle KY3HK4QP shipped a full capture of the
        /// plugin writing to a phantom 0x1d, and neither of these lines existed
        /// to show it). The settings values live in MozaProfile, NOT in
        /// AzomPluginSettings, so plugin-settings.json carries none of them —
        /// this is the only place a bundle records what the user configured.
        /// </summary>
        private static void AppendMBoosterPedalConfig(
            StringBuilder sb, MozaMBoosterRegistry registry, MBoosterDeviceController d, Devices.MBooster.MBoosterDeviceSettings? s,
            bool maskIds)
        {
            var types = d.AxisTypes;
            sb.AppendLine(
                $"        active pedals={(d.ActiveAxisCount < 0 ? "? (type diagnostic not streamed yet)" : d.ActiveAxisCount.ToString())}" +
                $"  deviceReportedMaxThreshold={FmtKg(d.DeviceReportedMaxThresholdKg)}");
            // Every unit on the lane with the identity it reported — host and
            // each chained id — so a genuine chain shows two distinct serials
            // and which chained ids ever answered. "—": a chained pedal the
            // heartbeat names that no answering unit holds yet.
            var units = new System.Collections.Generic.List<string>();
            foreach (var u in d.ChainUnits())
                units.Add($"{(u.dev == 0 ? "—" : $"0x{u.dev:x2}")} {(u.dev == d.HostDeviceId ? "host" : u.answered ? "chained(answers)" : "chained(silent)")}" +
                          $"{(u.axis >= 0 ? $" ax{u.axis}" : "")}" +
                          $" serial={(string.IsNullOrEmpty(u.serial) ? "—" : Redact(u.serial!, maskIds))} model={(string.IsNullOrEmpty(u.model) ? "—" : u.model)}");
            sb.AppendLine($"        units=[{string.Join(", ", units)}]");
            foreach (int a in d.ConnectedAxisIndices())
            {
                string type = types == null || a >= types.Length ? "?"
                            : types[a] == 1 ? "active"
                            : types[a] == 2 ? "passive" : "unknown";
                var role = d.AxisRole(a, s);
                // Resolve by ROLE, the way the effect worker and HardwareApplier
                // actually address this pedal — the axis-index resolver can
                // disagree with the role map, and then this line names a device
                // no frame is sent to.
                int roleIdx = MBoosterDeviceController.RoleIndexOf(role);
                byte dev = d.MotorDeviceForRole(roleIdx, a);
                // host/remote from the host heartbeat (RoleLocality); "(seed)"
                // while it still comes from the persisted cache.
                var loc = d.RoleLocality;
                string where = loc != null && roleIdx >= 0 && roleIdx < loc.Length
                    ? MBoosterDeviceController.LocalityLabel(loc[roleIdx]) + (d.RoleLocalityIsSeed ? "(seed)" : "")
                    : "?";
                string tab = registry.IsPedalsTabPassive(d, a) ? "  [Pedals tab]" : "";
                sb.AppendLine($"        ax{a} {role}/{type}/{where} → dev 0x{dev:x2}{tab}");
                var cfg = MozaMBoosterRegistry.PeekPedalConfig(s, a, d.SoleConnectedAxis());
                if (role == MBoosterRole.Brake && d.OwnsSingletonRegisters(a) &&
                    d.TryCalibDeviceForAxis(a, out byte brake))
                {
                    // A diagnostics export must neither create a preference nor expose its serial key.
                    string? serial = d.LoadCellSerial(brake);
                    var pref = serial == null ? null : d.LoadCellLookup?.Invoke(serial);
                    string state = serial == null ? "unknown" : pref?.Enabled == true ? "on" : "off";
                    string factor = pref == null ? "unset" :
                        (pref.Factor10000 / 10000m).ToString("F4", CultureInfo.InvariantCulture);
                    float effective = MBoosterLoadCell.DeviceKg(cfg, role, pref);
                    int raw = d.OutputRegisterValue(brake, "mbooster-brake-threshold");
                    float reported = raw < 0 ? -1 : (float)MozaMBoosterProtocol.DecodeThresholdKg(raw);
                    sb.AppendLine($"             loadCell: compensation={state} factor={factor} " +
                        $"effectiveThreshold={FmtKg(effective)} deviceThreshold={FmtKg(reported)}");
                }
                if (cfg == null) { sb.AppendLine("             (no config row)"); continue; }
                sb.AppendLine(
                    $"             simInput: ratio={FmtPct(cfg.SensorOutputRatioPct)} " +
                    $"maxThreshold={FmtKg(cfg.MaxThresholdKg)} " +
                    $"dir={(cfg.Direction < 0 ? "—" : cfg.Direction.ToString())} " +
                    $"min={(cfg.Min < 0 ? "—" : cfg.Min.ToString())}{(cfg.AutoDeadzone ? "(auto)" : "")} " +
                    $"max={(cfg.Max < 0 ? "—" : cfg.Max.ToString())} " +
                    $"curve={(cfg.HardwareCurveY != null ? string.Join("/", cfg.HardwareCurveY.Select(v => v.ToString("F0", CultureInfo.InvariantCulture))) : "—")}");
                sb.AppendLine(
                    $"             pedalFeel: deadzone={cfg.DeadzoneKg.ToString("0.0#", CultureInfo.InvariantCulture)}kg " +
                    $"maxForce={cfg.MaxForceKg.ToString("F0", CultureInfo.InvariantCulture)}kg" +
                    $"{(MBoosterCurveMath.IsMaxForceUncapped(cfg, d.AxisRole(a)) ? "(max)" : "")} " +
                    $"travel={FmtMm(cfg.TravelStartMm)}..{FmtMm(cfg.TravelEndMm)} " +
                    $"endstop={FmtRaw(cfg.EndstopFrontStiffness)}/{FmtRaw(cfg.EndstopEndStiffness)} " +
                    $"friction={FmtPct(cfg.NaturalFrictionPct)} " +
                    $"damping={FmtPct(cfg.DampingPressPct)}/{FmtPct(cfg.DampingReleasePct)} " +
                    $"inCurveY={(cfg.InputCurveY != null ? "set" : "—")} " +
                    $"inCurveX={(cfg.InputCurveX != null ? "set" : "—")} " +
                    $"inCurveEnd={FmtPct(cfg.InputCurveEndY)} " +
                    $"autoBite={(cfg.AutoBiteFeel is { } ab ? $"{(!ab.Enabled ? "off" : ab.Manual ? $"manual@{ab.ManualBitePct}" : "on")}(w{ab.WidthPct}/b{ab.BeforePct}/a{ab.AfterPct}/e{ab.EndPct})" : "—")}");
                if (cfg.SegmentEffects is { Count: > 0 } segments)
                    sb.AppendLine("             segmentEffects: " + string.Join(" ", segments.Where(e => e != null).Select(e =>
                        $"{e.Segment}/{e.Kind}={(e.Enabled ? "on" : "off")}(i{e.IntensityPct} b{e.BuildUpPct} " +
                        $"{(e.FrequencyMode == MBoosterBitePointFrequencyMode.EngineRpm ? $"rpm{e.RpmFractionPct}%" : $"{e.FrequencyHz}Hz")} " +
                        $"j{e.JudderRateHz}Hz/{e.JudderDepthPct} r{e.RoughnessPct} h{e.HoldPct} l{e.EngineLoadPct})")));
            }
        }

        // -1 is the shared "not set / no override" sentinel across every mBooster
        // calibration field — render it as such rather than as a real value.
        private static string FmtRaw(float v) =>
            v < 0 ? "—" : v.ToString("0.#", CultureInfo.InvariantCulture);
        private static string FmtKg(float v) => v < 0 ? "—" : FmtRaw(v) + "kg";
        private static string FmtMm(float v) => v < 0 ? "—" : FmtRaw(v) + "mm";
        private static string FmtPct(float v) => v < 0 ? "—" : FmtRaw(v) + "%";

        /// <summary>Multi-Function Stalks state + the truck-sim button map. The map is
        /// what turns a "stalk behaves wrong in ETS2" report into a diagnosis, and the
        /// seen-index list shows which physical lever positions the device reports.</summary>
        public static string BuildStalks(AzomPlugin plugin, MozaData d)
        {
            if (!d.IsStalksConnected && d.StalksButtonCount == 0)
                return "(no MOZA Stalks detected — HID-only device, VID 0x346E PID 0x0024)";

            var sb = new StringBuilder();
            sb.AppendLine($"Connected:      {d.IsStalksConnected}");
            sb.AppendLine($"Buttons seen:   {d.StalksButtonCount} (highest index reported + 1)");

            var pressed = new System.Collections.Generic.List<string>();
            var states = d.StalksButtonStates;
            for (int i = 0; i < states.Length; i++)
                if (states[i]) pressed.Add((i + 1).ToString());
            sb.AppendLine($"Pressed now:    {(pressed.Count == 0 ? "(none)" : string.Join(", ", pressed))}  (btn numbers)");

            var s = plugin?.Settings;
            if (plugin == null || s == null)
            {
                sb.AppendLine("Mode:           —");
                return sb.ToString().TrimEnd();
            }
            var profile = s.ProfileStore?.CurrentProfile;
            static string Source(bool own) => own ? "profile" : "plugin default";
            var mode = plugin.ActiveStalksMode;
            var cfg = plugin.ActiveStalksTruckSim;
            sb.AppendLine($"Mode:           {mode} ({Source(profile?.StalksMode != null)})");
            if (mode == Devices.StalksTruckSim.StalkMode.TruckSim && plugin.StalksController != null)
                sb.AppendLine($"Key gate:       {plugin.StalksController.DescribeGate()}");
            sb.AppendLine($"Config:         {Source(profile?.StalksTruckSim != null)}");

            sb.AppendLine(
                $"Keys:           wiperFwd='{cfg.WiperForwardKey}' wiperBack='{cfg.WiperBackKey}' " +
                $"lightCycle='{cfg.LightCycleKey}' indL='{cfg.IndicatorLeftKey}' indR='{cfg.IndicatorRightKey}'");
            sb.AppendLine(
                $"Stages:         wipers={cfg.WiperStageCount} (wrap={cfg.WiperForwardWraps}) " +
                $"lights={cfg.LightStageCount}  minBlink={cfg.IndicatorMinBlinkSeconds}s  " +
                $"keyHold={cfg.KeyHoldMs}ms gap={cfg.KeyGapMs}ms debounce={cfg.DebounceMs}ms");

            var map = cfg.ButtonActions;
            if (map == null || map.Count == 0)
            {
                sb.AppendLine("Map:            (no buttons mapped)");
                return sb.ToString().TrimEnd();
            }
            sb.AppendLine($"Map:            {map.Count} button(s)");
            var indices = new System.Collections.Generic.List<int>(map.Keys);
            indices.Sort();
            foreach (int i in indices)
            {
                var a = map[i];
                if (a == null) continue;
                string extra =
                    a.Kind == Devices.StalksTruckSim.StalkActionKind.WiperStage ||
                    a.Kind == Devices.StalksTruckSim.StalkActionKind.LightStage ? $" stage={a.Stage}"
                    : string.IsNullOrEmpty(a.Key) ? "" : $" key='{a.Key}'";
                sb.AppendLine($"  btn{i + 1,-3} (idx {i,2})  {a.Kind}{extra}");
            }
            return sb.ToString().TrimEnd();
        }

        // What WheelIdentityResolver settled for this detection.
        private static string WheelIdentityText(Devices.DeviceDetectionState detection, bool maskIds)
        {
            var key = detection.WheelIdentityKey;
            if (key.Length == 0)
                return detection.NewWheelDetected || detection.OldWheelDetected ? "pending" : "—";
            if (key == Devices.WheelIdentity.None) return "none";
            string kind = Devices.WheelIdentity.IsSerial(key) ? "serial" : "MCU UID";
            var tail = detection.WheelIdentityTail;
            if (tail.Length == 0) return kind + " (last seen with this MCU UID)";
            return kind + " …" + (maskIds ? new string('*', tail.Length) : tail);
        }

        public static string BuildWheelIdentity(MozaData d, Devices.DeviceDetectionState? detection = null, bool maskIds = false)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Model:          {Blank(d.WheelModelName)}" +
                (detection?.WheelModelFromUidCache == true ? "  (remembered for this MCU UID; model-name unanswered)" : ""));
            sb.AppendLine($"FW (sw):        {Blank(d.WheelSwVersion)}");
            sb.AppendLine($"FW (numeric):   {d.WheelFwVersionText}  ({d.WheelFwVersionProbeRetries} re-probe round(s))");
            sb.AppendLine($"HW version:     {Blank(d.WheelHwVersion)}");
            sb.AppendLine($"HW sub:         {Blank(d.WheelHwSubVersion)}");
            sb.AppendLine($"Serial:         {Redact(d.WheelSerialNumber, maskIds)}");
            sb.AppendLine($"Sub-devices:    {d.WheelSubDeviceCount}");
            sb.AppendLine($"Device presence:0x{d.WheelDevicePresence:X2}");
            sb.AppendLine($"Device type:    {Hex(d.WheelDeviceType)}");
            sb.AppendLine($"Capabilities:   {Hex(d.WheelCapabilities)}");
            sb.AppendLine($"MCU UID:        {RedactBytes(d.WheelMcuUid, maskIds)}");
            if (detection != null)
                sb.AppendLine($"Wheel identity: {WheelIdentityText(detection, maskIds)}");
            sb.Append    ($"Identity-11:    {Hex(d.WheelIdentity11)}");
            if (detection?.NewWheelActingOldProtocol == true)
            {
                sb.AppendLine();
                sb.Append("FW advisory:    new-protocol wheel answered as old-protocol — firmware update recommended");
            }
            return sb.ToString();
        }

        /// <summary>
        /// Wheel LED groups: firmware mode + brightness per zone, next to what SimHub's
        /// "Brightness limiter and balance" sliders asked for and what the change gate
        /// believes is on the wheel.
        ///
        /// Why this section exists: bundle GY9RWKMR ("button + knob brightness sliders do
        /// nothing" on a CS Pro) needed a hand-decode of the raw wire capture to find that
        /// the two zones were in Static mode with their registers at 5 % and 10 % while the
        /// plugin's cache said 100. Every number needed for that verdict is here.
        /// </summary>
        public static string BuildWheelLedZones(AzomPlugin plugin, MozaData d)
        {
            if (plugin == null || d == null) return "(no plugin instance)";

            var model = plugin.WheelModelInfo;
            if (model == null)
                return "(wheel model not resolved yet — LED zone layout unknown)";

            string Bri(int v) => v < 0 ? "—" : v.ToString(CultureInfo.InvariantCulture);
            string Cfg(string key)
            {
                var (cached, desired) = plugin.HardwareApplier?.WheelCfgDiag(key) ?? (null, null);
                string c = cached.HasValue ? cached.Value.ToString(CultureInfo.InvariantCulture) : "—";
                string w = desired.HasValue ? desired.Value.ToString(CultureInfo.InvariantCulture) : "—";
                return $"{c}/{w}";
            }
            // 0=Off, 1=SimHub, 2=Static; -1 = not read back from the wheel yet.
            string Mode(int v) => v switch
            {
                0 => "0 off",
                1 => "1 simhub",
                2 => "2 static",
                _ => "—",
            };

            var sb = new StringBuilder();
            sb.AppendLine($"Layout:         rpm={model.RpmLedCount} buttons={model.ButtonLedCount} "
                          + $"knobs={model.KnobCount} ring={model.KnobRingLedTotal} "
                          + $"flags={(model.HasFlagLeds ? "yes" : "no")}");
            // Rotary encoders are a separate capability from knob LEDs (knobs= above is
            // the LED-ring count and is 0 on most rims that do have encoders). Both
            // numbers are printed because they disagree by design: the catalogued count
            // is the truth, while the swept one over-reports — firmware answers every
            // wheel-knob-signal-mode index whether or not the encoder exists. A
            // "wrong number of BUTTON/KNOB selectors" report is triaged from this line:
            // catalog=— means the model still needs its real count recorded.
            int knobSigMask = d.WheelKnobSignalModeMask;
            int swept = 0;
            for (int k = 0; k < MozaData.WheelKnobMax; k++)
                if ((knobSigMask & (1 << k)) != 0) swept = k + 1;
            string catEnc = model.KnobEncoderCount >= 0
                ? model.KnobEncoderCount.ToString(CultureInfo.InvariantCulture) : "—";
            // per-knob = five selectors vs the legacy All-Rotaries one (0A, which only
            // flips Param 19 bit 6 on per-encoder firmware).
            string perKnob = d.WheelKnobSignalModeSupported ? "yes"
                           : model.PerEncoderSignalMode ? "catalog" : "no";
            sb.AppendLine($"Knob encoders:  catalog={catEnc} swept={swept} mask=0x{knobSigMask:X2} "
                          + $"per-knob={perKnob} knob-mode={(d.WheelKnobModeSupported ? "yes" : "no")}");
            int mask = plugin.DetectionState?.WheelLedGroupMask ?? 0;
            var present = new List<string>();
            for (int g = 2; g <= 4; g++) if ((mask & (1 << g)) != 0) present.Add(g.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine($"Extended groups:0x{mask:X2}  present={JoinList(present)}  (2 single, 3 rotary, 4 ambient)");
            sb.AppendLine($"ES rpm 14 00:   wheel={Bri(d.WheelESRpmBrightness)} "
                          + $"cache/want={Cfg("wheel-old-rpm-brightness")}");
            // The wheel page's own profile is where the LED modes actually live. If it
            // doesn't resolve, ApplyWheelToHardware sees -1 for all of them and writes
            // nothing — indistinguishable, without this line, from a wheel that simply
            // already matched.
            var pageGuid = plugin.GetCurrentWheelPageGuid();
            var stored = plugin.ActiveWheelProfile;
            var overlay = plugin.ActiveWheelLedProfile;   // global LED tabs laid over
            var glob = plugin.DeviceProfiles?.WheelGlobalLed(pageGuid);
            sb.AppendLine($"Wheel page:     {(pageGuid.HasValue ? pageGuid.Value.ToString().Substring(0, 8) : "unresolved")}"
                          + $"  device={plugin.GetCurrentWheelDevice()?.ToString() ?? "—"}"
                          + $"  profile={(stored != null ? stored.Name : "none")}"
                          + $"  global rpm={(glob?.RpmGlobal == true ? "on" : "off")} "
                          + $"btn={(glob?.ButtonsGlobal == true ? "on" : "off")} knob={(glob?.KnobsGlobal == true ? "on" : "off")}"
                          + (overlay != null
                             ? $"  want modes rpm={Bri(overlay.WheelTelemetryMode)} "
                               + $"btn={Bri(overlay.WheelButtonsLedMode)} knob={Bri(overlay.WheelKnobLedMode)}"
                             : ""));
            // Per-encoder BUTTON/KNOB signal mode (0=Buttons, 1=Knob). Four views, because
            // they are known to disagree: the profile's wish (overlay), the wheel's own
            // heartbeat RotaryMode report (data), and what the write cache thinks is in the register.
            // `fw` is the firmware index the write addresses — it is NOT the logical knob
            // on CS Pro / KS Pro (WheelModelInfo.KnobSignalModeOrder). The wheel stores all
            // of them in one bitmask it also logs as "Table 2, Param 19 Written: N" in the
            // Firmware debug section below, so the two can be compared directly.
            int encCount = model.KnobEncoderCount >= 0
                ? Math.Min(model.KnobEncoderCount, MozaData.WheelKnobMax) : swept;
            if (encCount > 0)
            {
                var sigOv = overlay?.WheelKnobSignalModes;
                sb.AppendLine("Knob signal:    knob   fw  overlay  data  mode c/w");
                for (int k = 0; k < encCount; k++)
                {
                    int fw = model.SignalModeFirmwareIndex(k);
                    string o = sigOv != null && k < sigOv.Length && sigOv[k] >= 0
                        ? sigOv[k].ToString(CultureInfo.InvariantCulture) : "—";
                    sb.AppendLine($"                {k + 1,4}  {fw,3}  {o,7}  {Bri(d.WheelKnobSignalModes[k]),4}"
                                  + $"  {Cfg($"wheel-knob-signal-mode{fw}")}");
                }
            }
            // Header and rows share one width table so the columns line up. mode next to
            // mode-cache/want is the load-bearing pair: a wheel reporting Static while the
            // plugin wants SimHub means the mode write never landed, and the firmware is
            // discarding that group's live colour stream.
            string Row(string zone, string mode, string modeCfg, string idle,
                       string wheelBri, string slider, string applied, string briCfg)
                => $"  {zone,-21}{mode,-10}{modeCfg,-12}{idle,5}{wheelBri,8}{slider,8}{applied,9}  {briCfg}";

            sb.AppendLine(Row("zone", "mode", "mode c/w", "idle", "wheel", "slider", "applied", "bri c/w"));
            sb.AppendLine(Row("0 rpm      1B 00 FF", Mode(d.WheelTelemetryMode),
                Cfg("wheel-telemetry-mode"), Bri(d.WheelTelemetryIdleEffect),
                Bri(d.WheelRpmBrightness), Bri(plugin.WheelLedBrightnessRpm),
                Bri(plugin.WheelLedAppliedBrightnessRpm), Cfg("wheel-rpm-brightness")));
            sb.AppendLine(Row("1 buttons  1B 01 FF", Mode(d.WheelButtonsLedMode),
                Cfg("wheel-buttons-led-mode"), Bri(d.WheelButtonsIdleEffect),
                Bri(d.WheelButtonsBrightness), Bri(plugin.WheelLedBrightnessButtons),
                Bri(plugin.WheelLedAppliedBrightnessButtons), Cfg("wheel-buttons-brightness")));
            sb.AppendLine(Row("3 knob     1B 03 FF", Mode(d.WheelKnobLedMode),
                Cfg("wheel-knob-led-mode"), Bri(d.WheelKnobIdleEffect),
                Bri(d.KnobRingBrightness), Bri(plugin.WheelLedBrightnessKnob),
                Bri(plugin.WheelLedAppliedBrightnessKnob), Cfg("wheel-knob-brightness")));
            sb.Append($"Flags (meter):  wheel={Bri(d.DashFlagsBrightness)} "
                      + $"cache/want={Cfg("dash-flags-brightness")}  (dev 0x14, not a wheel LED group)");

            // LED keepalive. srcQuiet is how long since SimHub's LED pipeline last
            // handed us a frame; the fed ages are how long since we last re-fed each
            // section. srcQuiet climbing while the fed ages stay under a second is the
            // keepalive doing its job through a stalled source.
            var ka = Devices.Led.MozaLedDeviceManager.LiveKeepaliveSnapshot();
            if (ka != null)
            {
                string Secs(double s) => s < 0 ? "never" : $"{s:F1}s";
                sb.AppendLine();
                sb.Append($"LED keepalive:  hold={ka.Value.HoldSec}s srcQuiet={Secs(ka.Value.SrcQuietSec)} "
                          + $"fed rpm={Secs(ka.Value.RpmFedSec)} btn={Secs(ka.Value.BtnFedSec)} "
                          + $"knob={Secs(ka.Value.KnobFedSec)} skips={ka.Value.Skips} "
                          + $"knobActive={(ka.Value.KnobActiveMask < 0 ? "—" : $"0x{ka.Value.KnobActiveMask:X2}")} "
                          + $"rpmOwned={(ka.Value.RpmOwned ? "yes" : "no")} "
                          + $"btnOwned={(ka.Value.BtnOwned ? "yes" : "no")} "
                          + $"hostClosed={(ka.Value.HostClosed ? "yes" : "no")} game={(plugin.IsGameActive ? "yes" : "no")}");
            }

            // LED lane: frames / colour entries / bitmasks written per zone, and how long
            // the zone's latest change waited for a write slot (last / max).
            var lane = plugin.DeviceManager?.Leds?.Snapshot();
            if (lane != null && lane.Count > 0)
            {
                sb.AppendLine();
                sb.Append("LED lane:      ");
                foreach (var z in lane)
                    sb.Append($" {z.Zone} f={z.Frames} c={z.ColorEntries} m={z.Masks} "
                              + $"wait={z.LastWaitMs:F0}/{z.MaxWaitMs:F0}ms");
            }
            return sb.ToString();
        }

        /// <summary>
        /// Base (wheelbase MCU) identity + the firmware-gated capability state.
        /// The numeric base firmware is the SOLE gate for the wheelbase LFE effects
        /// and the 10-band FFB equalizer (<see cref="MozaData.BaseSupportsLfe"/>),
        /// and nothing else in a bundle reports it — diagnosing bundle 65HZBQJT
        /// (an R12 that never answers the dev-0x12 group-0x04 probe) needed hex
        /// archaeology on the wire capture. <c>FW (numeric)</c> plus its source is
        /// what tells a SILENT base apart from a genuinely old one; both read
        /// "LFE: no", and only one of them is a bug.
        /// </summary>
        public static string BuildBaseIdentity(AzomPlugin plugin, MozaData d, bool maskIds = false)
        {
            // No base on the bus (standalone CM2 dash, hub-only rig, wheel-only
            // bench). Say so rather than printing a page of blanks — but keep the
            // stale numeric version visible, since it is static-backed and a
            // leftover value is itself worth seeing.
            if (plugin?.DetectionState?.BaseDetected != true
                && string.IsNullOrEmpty(d.BaseModelName) && string.IsNullOrEmpty(d.BaseSwVersion))
                return $"(no wheelbase detected)  FW (numeric): {d.BaseFwVersionText} via {d.BaseFwVersionSource}";

            var sb = new StringBuilder();
            sb.AppendLine($"Model:          {Blank(d.BaseModelName)}");
            sb.AppendLine($"FW (sw):        {Blank(d.BaseSwVersion)}");
            sb.AppendLine($"HW version:     {Blank(d.BaseHwVersion)}");
            sb.AppendLine($"HW sub:         {Blank(d.BaseHwSubVersion)}");
            sb.AppendLine($"MCU UID:        {RedactBytes(d.BaseMcuUid, maskIds)}");
            sb.AppendLine($"Identity-11:    {Hex(d.BaseIdentity11)}");
            sb.AppendLine($"FW (numeric):   {d.BaseFwVersionText}  via {d.BaseFwVersionSource}");

            var detection = plugin?.DetectionState;
            if (detection != null)
                sb.AppendLine($"FW re-probes:   {detection.BaseFwVersionProbeRetries} retry round(s) spent");

            sb.AppendLine($"LFE support:    {(d.BaseSupportsLfe ? "yes" : "no")}  (needs >= 1.2.10.10)");
            sb.AppendLine($"EQ bands:       {(d.BaseSupportsEq10 ? 10 : 6)}  (same firmware gate as LFE)");
            sb.AppendLine($"Torque boost:   {TorqueBoostText(d)}  rated {d.BaseRatedNm:0.#} Nm");
            sb.AppendLine($"FFB style:      {FfbStyleText(d)}");

            if (plugin != null)
            {
                var p = plugin.BaseLfeHapticsReadyParts;
                sb.AppendLine(
                    $"LFE haptics:    {(plugin.IsBaseLfeHapticsReady ? "ready" : "not ready")} " +
                    $"(worker={YesNo(p.Worker)} fw={YesNo(p.Firmware)} " +
                    $"baseDetected={YesNo(p.BaseDetected)} pipe={YesNo(p.PipeConnected)}) " +
                    $"routed={(plugin.WheelbaseLfeRoutedToShakeIt ? "device" : "plugin tab")}");
                sb.AppendLine(
                    $"Haptics pause:  {(plugin.WheelbaseHapticsPaused ? "paused" : "no")} " +
                    $"(option={(plugin.Settings?.PauseWheelbaseHapticsWhenWheelRemoved == true ? "on" : "off")} " +
                    $"wheelRemoved={YesNo(plugin.DetectionState.WheelRemoved)})");
                // Cached on the UI thread — the getter enumerates SimHub's device
                // collection and can't run from the bundle writer's thread.
                bool? deployed = plugin.ShakeItLfeDeviceDeployedCached;
                sb.Append($"ShakeIt device: {(deployed == null ? "unknown (settings pane never opened)" : deployed.Value ? "deployed" : "not deployed")}");
            }
            return sb.ToString();
        }

        private static string YesNo(bool v) => v ? "yes" : "no";

        /// <summary>The CRP/SRP pedal set's identity and live brake force
        /// (<see cref="MozaData.PedalsReportForce"/>).</summary>
        public static string BuildPedalsIdentity(AzomPlugin plugin, MozaData d)
        {
            if (plugin?.IsPedalsDetected != true) return "(no pedal set detected)";
            double n = d.PedalsForceN(TimeSpan.FromSeconds(5));
            var sb = new StringBuilder();
            sb.AppendLine($"HW version:     {Blank(d.PedalsHwVersion)}");
            sb.AppendLine($"FW (numeric):   {d.PedalsFwVersionText}");
            sb.Append($"Brake force:    {(d.PedalsReportForce ? "reported" : "not reported")} (CRP2/SRP2, needs >= 1.2.5.0)  " +
                      $"last {(double.IsNaN(n) ? "—" : n.ToString("F1", CultureInfo.InvariantCulture) + " N")}");
            return sb.ToString();
        }

        /// <summary>Diagnostics block for the CM2 dashboard. Reports the wheelbase PID,
        /// the standalone-USB dashboard connection, whether a CM2 is present (and its
        /// wire dev_id), the MAIN sender's target dev_id, and the dedicated _cm2Sender
        /// lane when one exists. Returns "(no MOZA serial connection)" when no Moza
        /// serial connection is open.</summary>
        public static string BuildStandaloneDashboardState(AzomPlugin plugin)
        {
            var conn = plugin?.Connection;
            if (conn == null) return "(no MOZA serial connection)";
            string pid = conn.DiscoveredPid ?? "(unknown)";
            string pidDesc = Protocol.MozaUsbIds.Describe(conn.DiscoveredPid);
            bool cm2Present = plugin?.IsCm2Present ?? false;
            byte target = plugin?.TelemetrySender?.TargetDeviceId ?? Protocol.MozaProtocol.DeviceWheel;
            string targetDesc = plugin?.TelemetrySender?.TargetDescription ?? $"0x{target:X2}";

            // Dedicated standalone-USB dashboard connection (CM2 0x0025 on its own port).
            var dashConn = plugin?.DashboardConnection;
            bool dashUsb = plugin?.DashboardUsbConnected ?? false;
            string dashLine = dashConn != null && dashConn.IsConnected
                ? $"{dashConn.LastPortName} {dashConn.DiscoveredPid} ({Protocol.MozaUsbIds.Describe(dashConn.DiscoveredPid)})"
                : "(not connected)";

            var sb = new StringBuilder();
            sb.AppendLine($"Wheelbase USB PID: {pid} ({pidDesc})");
            sb.AppendLine($"Dashboard conn:    {dashLine}");
            sb.AppendLine($"Dashboard USB:     {(dashUsb ? "yes" : "no")}");
            sb.AppendLine($"DashDetected:      {plugin?.IsDashDetected ?? false}");
            sb.AppendLine($"CM2 present:       {cm2Present}{(cm2Present ? $" (dev 0x{plugin!.Cm2TargetDeviceId:X2})" : "")}");
            sb.Append    ($"Main target dev:   {targetDesc}");

            // The dash pipeline's own enable gate + whether a wheel page backs it.
            // An unstarted lane below is almost always this line reading false.
            sb.AppendLine();
            sb.Append(
                $"Dash telem enable: {plugin?.ActiveDashTelemetryEnabled ?? false} " +
                $"(wheel page {(plugin?.GetCurrentWheelPageGuid().HasValue == true ? "resolved" : "unresolved")})");

            // CM1-vs-CM2 classification of a BRIDGED dash (a USB 0x0025 dash is always a
            // real CM2, so the line is omitted there). Reports the evidence, not a guess:
            // only a correlated 0x8E param-read answer latches CM1; CM2 evidence
            // (display identity / catalog) vetoes it and reverses a latch. A dash
            // showing neither stays undecided and is re-probed — "undecided" with
            // probes climbing and 0x8E=no is the steady state for a CM2 whose catalog
            // hasn't arrived yet.
            if (plugin != null && plugin.IsCm2Present && !dashUsb)
            {
                var dd = plugin.DualDisplay;
                int catalog = plugin._cm2Sender?.CatalogCount ?? 0;
                string cls;
                if (plugin.DashIsCm1)
                    cls = $"CM1 (latched, driver {(plugin.IsCm1DriverRunning ? "running" : "stopped")})";
                else if (catalog > 0)
                    cls = $"CM2 (catalog={catalog})";
                else if (dd == null)
                    cls = "undecided (coordinator not wired yet)";
                else
                    cls = "undecided (catalog=0)";
                if (dd != null) cls += $" {dd.DescribeDiscriminator()}";
                sb.AppendLine();
                sb.Append($"Dash class:        {cls}");
            }

            // Dedicated CM2 lane (the _cm2Sender). DECOUPLED: present whenever a CM2
            // is attached (bus or USB), regardless of the wheel — the CM2 is ALWAYS
            // driven by this dedicated sender now. The MAIN line above stays on the
            // wheel (0x17); this line drives the CM2 (0x12 USB / 0x14 bus). Omitted
            // when no CM2 is attached.
            var cm2 = plugin?._cm2Sender;
            if (cm2 != null)
            {
                sb.AppendLine();
                sb.Append(
                    $"CM2 dash lane:     {cm2.TargetDescription} on {cm2.ConnectionRef?.CaptureLabel} pipe " +
                    $"(frames={cm2.FramesSent}, {cm2.Phase})");

                // The CM2's OWN switch/binding state. Every other section of this
                // report (Session state, Dashboard state, the channel catalog, the
                // last subscription) reads the MAIN sender, so on a wheel+CM2 rig a
                // CM2-side fault was invisible here and only the raw log showed it.
                sb.AppendLine();
                sb.Append(
                    $"CM2 switch state:  slot={cm2.WheelReportedSlot} lastKind4={cm2.LastEmittedKind4Slot} " +
                    $"catalog={cm2.CatalogCount} hotReneg={YesNo(cm2.EnableHotRenegotiation)} " +
                    $"cooldown={YesNo(cm2.IsInSilenceCooldown)}");
                sb.AppendLine();
                sb.Append($"CM2 engaged:       {cm2.Watchdog?.DisplayEngagementText() ?? "(n/a)"}");

                // The CM2's dashboard list — the slot above indexes THIS list, not the
                // wheel's, so both are needed to tell a wrong-slot from a wrong-list.
                var cm2List = cm2.WheelState?.ConfigJsonList;
                sb.AppendLine();
                if (cm2List == null || cm2List.Count == 0)
                    sb.Append("CM2 dashboards:    (none advertised yet)");
                else
                    sb.Append($"CM2 dashboards ({cm2List.Count}): {string.Join(", ", cm2List)}");
                // The saved name the re-assert resolves to a slot; a value absent from
                // the list above is why a re-assert silently does nothing.
                sb.AppendLine();
                sb.Append($"CM2 saved dash:    {Blank(plugin!.SavedCm2DashboardName)}");
            }
            else if (cm2Present)
            {
                sb.AppendLine();
                sb.Append("CM2 dash lane:     (not started)");
            }

            // Out-of-game dashboards (per device) and which screens show one now.
            string? idleDash = plugin?.IdleDashboards?.DescribeState();
            if (idleDash != null)
            {
                sb.AppendLine();
                sb.Append($"Idle dashboards:   {idleDash}");
            }

            // Dash LED driver (SimHub effects → CM2 bitmask/colour bridge).
            // Separates "SimHub feeds black" (everLit=no, sends=0) from
            // "colors produced but writes dropped" (everLit=yes, sends>0).
            var led = MozaDashLedDeviceManager.Latest;
            if (led != null)
            {
                var snap = led.DiagSnapshot;
                long nowTicks = DateTime.UtcNow.Ticks;
                string Age(long ticks) => ticks == 0
                    ? "never"
                    : $"{TimeSpan.FromTicks(nowTicks - ticks).TotalSeconds:F1}s ago";
                string mask = snap.LastBitmask < 0 ? "(none)" : $"0x{snap.LastBitmask:X3}";
                string fw = (plugin?.Settings?.Cm2NewLedFirmware ?? false) ? "indicator" : "legacy";
                sb.AppendLine();
                sb.Append(
                    $"CM2 LED driver:    fw={fw} engaged={(snap.Engaged ? "yes" : "no")} everLit={(snap.EverLit ? "yes" : "no")} " +
                    $"lastNonBlack={Age(snap.LastNonBlackTicks)} lastBitmask={mask} sentAgo={Age(snap.LastBitmaskSendTicks)} " +
                    $"srcQuiet={Age(snap.LastDisplayTicks)} " +
                    $"sends: bitmask={snap.BitmaskSends} rpmColor={snap.RpmColorSends} flag={snap.FlagSends}");
            }
            return sb.ToString();
        }

        public static string BuildDisplayIdentity(DisplayIdentity d, bool maskIds = false)
        {
            if (!d.Answered)
                return "(display sub-device not probed or not present)";
            var sb = new StringBuilder();
            sb.AppendLine($"Model:          {Blank(d.ModelName)}");
            sb.AppendLine($"FW (sw):        {Blank(d.SwVersion)}");
            sb.AppendLine($"FW (numeric):   {MozaData.FormatFwVersion(d.DeviceType)}");
            sb.AppendLine($"HW version:     {Blank(d.HwVersion)}");
            sb.AppendLine($"Serial:         {Redact(d.SerialNumber, maskIds)}");
            sb.AppendLine($"Sub-devices:    {d.SubDeviceCount}");
            sb.AppendLine($"Device presence:0x{d.DevicePresence:X2}");
            sb.AppendLine($"Device type:    {Hex(d.DeviceType)}");
            sb.AppendLine($"Capabilities:   {Hex(d.Capabilities)}");
            sb.AppendLine($"MCU UID:        {RedactBytes(d.McuUid, maskIds)}");
            sb.Append    ($"Identity-11:    {Hex(d.Identity11)}");
            return sb.ToString();
        }

        public static string BuildDashboardState(AzomPlugin plugin)
        {
            var state = plugin.WheelStateForDiagnostics;
            if (state == null) return "(no configJson state received yet)";
            var sb = new StringBuilder();
            sb.AppendLine($"TitleId:        {state.TitleId}");
            sb.AppendLine($"displayVersion: {state.DisplayVersion}");
            sb.AppendLine($"resetVersion:   {state.ResetVersion}");
            sb.AppendLine($"sortTag:        {state.SortTag}");
            sb.AppendLine($"rootDirPath:    {Blank(state.RootDirPath)}");
            sb.AppendLine($"rootPath:       {Blank(state.RootPath)}");
            sb.AppendLine($"configJsonList ({state.ConfigJsonList.Count}): {JoinList(state.ConfigJsonList)}");
            sb.AppendLine($"imageRefMap:    {state.ImageRefMap.Count} entries");
            sb.AppendLine($"fontRefMap:     {state.FontRefMap.Count} entries");
            sb.AppendLine($"imagePath:      {state.ImagePath.Count} entries");
            sb.AppendLine($"captured at:    {state.CapturedAt:HH:mm:ss}");
            sb.AppendLine(Build28xRawLine(plugin));
            sb.AppendLine();
            sb.AppendLine($"-- Enabled dashboards ({state.EnabledDashboards.Count}) --");
            foreach (var d in state.EnabledDashboards)
            {
                sb.AppendLine($"  • {d.Title} / dirName={d.DirName} / id={TruncateId(d.Id)}");
                if (!string.IsNullOrEmpty(d.LastModified))
                    sb.AppendLine($"      lastModified: {d.LastModified}");
                if (d.IdealDeviceInfos.Count > 0)
                {
                    foreach (var info in d.IdealDeviceInfos)
                        sb.AppendLine($"      device: id={info.DeviceId} hw={info.HardwareVersion} product={info.ProductType}");
                }
            }
            sb.Append($"-- Disabled dashboards ({state.DisabledDashboards.Count}) --");
            foreach (var d in state.DisabledDashboards)
                sb.Append($"\n  • {d.Title} / {d.DirName}");
            return sb.ToString();
        }

        /// <summary>
        /// Wheel's most-recent 28:00 / 28:01 reply bytes raw, with age in ms.
        /// Semantics not decoded — captured for offline correlation.
        /// </summary>
        public static string Build28xRawLine(AzomPlugin plugin)
        {
            var d = plugin.Data;
            if (d == null) return "wheel 28:xx raw: (no data)";
            string b00 = d.Last28x00ByteValid
                ? $"0x{d.Last28x00Byte5:X2}" : "(none)";
            string b01 = d.Last28x01BytesValid
                ? $"0x{d.Last28x01Byte4:X2} 0x{d.Last28x01Byte5:X2}"
                : "(none)";
            string age;
            if (d.Last28xReplyTickMs == 0)
                age = "never";
            else
            {
                int dt = unchecked(Environment.TickCount - d.Last28xReplyTickMs);
                age = dt < 0 ? "?" : $"{dt} ms";
            }
            return $"wheel 28:xx raw: 28:00=[{b00}]  28:01=[{b01}]  age={age}";
        }

        public static string BuildTileServer(AzomPlugin plugin)
        {
            var tile = plugin.TileServerStateForDiagnostics;
            if (tile == null)
                return "(no inbound tile-server blob received — plugin PUSHES empty state on 0x03; wheel doesn't push back in current captures)";
            var sb = new StringBuilder();
            sb.AppendLine($"root:          {Blank(tile.Root)}");
            sb.AppendLine($"version:       {tile.Version}");
            sb.AppendLine($"any populated: {tile.AnyPopulated}");
            foreach (var kv in tile.Games)
            {
                var g = kv.Value;
                sb.Append($"\n[{kv.Key}] populated={g.Populated} map_version={g.MapVersion} " +
                          $"tile_size={g.TileSize} layers={g.LayersCount} name={Blank(g.Name)}");
            }
            return sb.ToString();
        }

        public static string BuildSessionState(AzomPlugin plugin)
        {
            var ts = plugin.TelemetrySender;
            if (ts == null && !plugin.TelemetryEnabledForDiagnostics)
                return "(telemetry not running)";
            var sb = new StringBuilder();
            sb.AppendLine($"Enabled:            {plugin.TelemetryEnabledForDiagnostics}");
            sb.AppendLine($"FramesSent:         {plugin.FramesSentForDiagnostics}");
            if (ts?.ScriptFrameBytesPerSecond is int frameBudget)
                sb.AppendLine($"ScriptFrameBudget:  {frameBudget} B/s");
            sb.AppendLine($"Phase:              {(ts?.Phase ?? global::Azom.Telemetry.PipelinePhase.Idle)}");
            var rec = ts?.Recovery;
            if (rec != null)
            {
                sb.AppendLine($"  IsParked:         {rec.IsParked}");
                sb.AppendLine($"  RecoveryInFlight: {rec.IsRecoveryInFlight}");
                if (rec.IsParked && !string.IsNullOrEmpty(rec.ParkReason))
                    sb.AppendLine($"  ParkReason:       {rec.ParkReason}");
            }
            var conn = plugin.Connection;
            if (conn != null)
            {
                var lf = conn.LastFailure;
                sb.AppendLine($"LastFailure:        {lf.Kind}"
                    + (lf.Kind == ConnectionFailureKind.None ? "" : $" — {lf.Message}"));
                sb.AppendLine($"ConsecOpenFails:    {conn.ConsecutiveOpenFailures}");
            }
            var budget = plugin.SerialBudgetForDiagnostics;
            var errs = plugin.SerialWireErrorsForDiagnostics;
            int budgetTargetBytes = WriteBudget.TargetBytesPerWindow;
            sb.AppendLine(
                $"Bandwidth:          out={budget.BytesLastSec,5} B/s ({budget.PercentBudget,3}% of {budgetTargetBytes}B target, peak={budget.PeakBurstBytes})");
            sb.AppendLine(
                $"WireErrors:         drops={errs.FramesDropped} cksumFail={errs.ChecksumFailures} frameErr={errs.FrameErrors} resync={errs.FrameStartScanResyncs}");
            sb.AppendLine(
                $"  FrameStartScan:   lenReject={errs.LengthRejects} stuffedPairSkip={errs.StuffedPairSkips}");
            sb.AppendLine(
                $"  ReadCadence:      maxReadBytes={errs.MaxBytesToRead} saturatedReads={errs.FullReads} "
                + $"maxReadGap={errs.MaxReadGapMs}ms dispatchQueuePeak={errs.RxQueueHighWater} "
                + $"dispatchDrops={errs.RxQueueDrops}");
            // Resync skip-size distribution. Helps tell single-byte stray
            // padding (USB / driver idle bytes — harmless) from multi-byte
            // gaps (wire corruption — worth investigating). drops=0
            // cksumFail=0 with a 1B-dominated histogram means the wire is
            // healthy and the resync count is just inter-frame noise.
            if (errs.FrameStartScanResyncs > 0 && errs.ResyncSkipHistogram != null)
            {
                var h = errs.ResyncSkipHistogram;
                string[] labels = { "1B", "2B", "3-4B", "5-8B", "9-16B", "17-32B", "33-64B", ">64B" };
                var hsb = new StringBuilder();
                bool first = true;
                for (int i = 0; i < h.Length; i++)
                {
                    if (h[i] == 0) continue;
                    if (!first) hsb.Append("  ");
                    hsb.Append(labels[i]).Append('=').Append(h[i]);
                    first = false;
                }
                sb.AppendLine($"  ResyncSkipDist:   {hsb}");
                if (errs.RecentResyncSamples != null && errs.RecentResyncSamples.Length > 0)
                {
                    sb.AppendLine($"  RecentResyncs:    (last {errs.RecentResyncSamples.Length}, newest first)");
                    for (int i = errs.RecentResyncSamples.Length - 1; i >= 0; i--)
                        sb.AppendLine($"    {errs.RecentResyncSamples[i]}");
                }
            }
            // Both, unmasked. The sender flag only latches on session traffic
            // (TelemetryInboundDispatcher), so a sender that never started prints
            // false and the old `??` hid the probe result behind it — a wheel whose
            // display had answered identity fine still read "DisplayDetected: False".
            sb.AppendLine($"DisplayDetected:    sender={ts?.DisplayDetected.ToString() ?? "n/a"}  probe={plugin.IsDisplayDetected}");
            sb.AppendLine($"DisplayModelName:   {Blank(ts?.DisplayModelName ?? plugin.DisplayModelName)}");
            if (ts != null)
            {
                sb.AppendLine($"WheelReportedSlot:  {ts.WheelReportedSlot}");
                sb.AppendLine($"LastEmittedKind4:   {ts.LastEmittedKind4Slot}");
                sb.AppendLine($"DisplayEngaged:     {ts.Watchdog?.DisplayEngagementText() ?? "(n/a)"}");
                var p = ts.Policy;
                sb.AppendLine($"PolicyEra:          {p.Era}{(p.IsAuto ? " (auto)" : "")}");
                sb.AppendLine($"ResolvedTierDefSes: 0x{ts.ResolveTierDefSession():X2}");
                sb.AppendLine($"Encoding:           {p.Encoding}");
                sb.AppendLine($"BlindRetransmit:    {p.BlindRetransmitTierDef}");
                sb.AppendLine($"UploadWireFormat:   {p.UploadWireFormat}");
                sb.AppendLine($"FlagByte:           0x{ts.FlagByte:X2}");
                sb.AppendLine($"UploadDashboard:    {ts.UploadDashboard}");
                sb.Append    ($"Profile:            {ts.Profile?.Name ?? "(none)"}");
            }

            var counts = plugin.SessionCountsForDiagnostics;
            if (counts != null && counts.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine();
                sb.AppendLine("Session traffic (in/out chunks):");
                var keys = new List<byte>(counts.Keys);
                keys.Sort();
                foreach (var k in keys)
                {
                    var v = counts[k];
                    sb.AppendLine($"  0x{k:X2}:  in={v.In,-5} out={v.Out}");
                }
            }
            return sb.ToString();
        }

        public static string BuildWheelCatalog(AzomPlugin plugin)
        {
            var sb = new StringBuilder();
            var pd = plugin.CatalogParserDiagnostics;
            string activity = pd.LastActivityMsAgo < 0
                ? "never"
                : $"{pd.LastActivityMsAgo} ms ago";
            sb.AppendLine(
                $"Parser: buf={pd.BufferBytes}B (last parsed {pd.LastParsedBufferBytes}B) " +
                $"crcRejects={pd.CrcRejects} lastActivity={activity}");
            // The list below is the CURRENT generation (LiveCatalog). Name the
            // union size too, so a shrinking catalog after a dash switch reads
            // as "new generation is smaller" rather than "we lost channels".
            if (pd.MergedCatalogCount > 0 && pd.MergedCatalogCount != pd.LiveCatalogCount)
            {
                sb.AppendLine(
                    $"  (showing current generation: {pd.LiveCatalogCount} of "
                    + $"{pd.MergedCatalogCount} URLs seen across all generations this connection)");
            }

            var catalog = plugin.WheelChannelCatalogForDiagnostics;
            if (catalog != null && catalog.Count > 0)
            {
                sb.AppendLine($"{catalog.Count} channels advertised by wheel:");
                for (int i = 0; i < catalog.Count; i++)
                {
                    string url = catalog[i] ?? "";
                    sb.AppendLine($"  [{i + 1,2}]  {url}");
                }
                return sb.ToString().TrimEnd();
            }

            // Fallback: derive from active subscription. The subscription was
            // built with the wheel's catalog, so URLs reflect what we sent.
            // Diag.Channels uses sequential idx (1..N across tiers/buckets) —
            // a URL appears multiple times when channels duplicate across
            // page-broadcast buckets. Dedup by URL preserving first-seen.
            var sub = plugin.SubscriptionForDiagnostics;
            if (sub != null && sub.Channels != null && sub.Channels.Count > 0)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var ordered = new List<string>();
                foreach (var ch in sub.Channels)
                {
                    if (string.IsNullOrEmpty(ch.Url)) continue;
                    if (seen.Add(ch.Url)) ordered.Add(ch.Url);
                }
                if (ordered.Count > 0)
                {
                    sb.AppendLine($"{ordered.Count} channels (from last subscription — catalog parser empty):");
                    for (int i = 0; i < ordered.Count; i++)
                        sb.AppendLine($"  [{i + 1,2}]  {ordered[i]}");
                    return sb.ToString().TrimEnd();
                }
            }

            return "(no channel catalog received from wheel yet)";
        }

        public static string BuildSubscription(AzomPlugin plugin)
        {
            var sub = plugin.SubscriptionForDiagnostics;
            if (sub == null) return "(no subscription sent yet)";
            var sb = new StringBuilder();
            sb.AppendLine($"Sent on session {sub.SessionByte} format={sub.Format}  at {sub.CapturedAt:HH:mm:ss}");
            if (sub.PreambleBytes.Length > 0)
                sb.AppendLine($"Preamble ({sub.PreambleBytes.Length}B): {BitConverter.ToString(sub.PreambleBytes).Replace('-', ' ')}");
            sb.AppendLine($"Body ({sub.BodyBytes.Length}B): {BitConverter.ToString(sub.BodyBytes).Replace('-', ' ')}");
            if (sub.Channels.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"Channels ({sub.Channels.Count}):");
                foreach (var ch in sub.Channels)
                    sb.AppendLine($"  idx={ch.Idx,2}  comp=0x{ch.Comp:X2}  width={ch.Width,3}  {ch.Url}");
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>Render the most recent unsolicited firmware-debug log lines
        /// (raw wire group 0x0E, subtype 0x05). These are ASCII log lines the
        /// wheel-bus firmware emits during normal operation — parameter
        /// writes, init traces, occasional warnings — captured by
        /// <see cref="FirmwareDebugLog"/> for visibility. Empty by default
        /// because nothing else in the plugin acts on these; when present
        /// they're useful for understanding what the firmware is doing
        /// across init / dashboard switches / setting writes. Error codes the
        /// devices keep reporting (subtype 0x03) are summarised above them.</summary>
        public static string BuildFirmwareDebug(AzomPlugin plugin)
        {
            var log = plugin.FirmwareDebugLogForDiagnostics;
            var entries = log.Snapshot();
            var errorCodes = log.ErrorCodeSnapshot();
            if (entries.Length == 0 && errorCodes.Length == 0)
                return $"(no firmware-debug lines captured; frames received={log.TotalReceived})";

            var sb = new StringBuilder();
            if (errorCodes.Length > 0)
            {
                sb.AppendLine("Error codes reported (subtype 0x03):");
                foreach (var ec in errorCodes)
                    sb.AppendLine(
                        $"  [{ec.SourceName,-9}] code {ec.Code,3}  x{ec.Count}  " +
                        $"{ec.FirstUtc.ToLocalTime():HH:mm:ss}–{ec.LastUtc.ToLocalTime():HH:mm:ss}");
            }
            sb.AppendLine($"Recent lines: {entries.Length} kept / {log.TotalReceived} frames received");
            // Param-store fault line: ≥5 failures = the wedge signature (a healthy
            // wheel logs none; one-off lines during init are below the threshold).
            var (wf, rf, firstUtc, lastUtc) = log.ParamFaultSnapshot();
            if (wf + rf >= 5)
                sb.AppendLine(
                    $"PARAM-STORE FAULT: {wf} failed writes / {rf} failed reads " +
                    $"({firstUtc.ToLocalTime():HH:mm:ss}–{lastUtc.ToLocalTime():HH:mm:ss}) — " +
                    "wheel parameter storage is wedged; power-cycle the wheel to recover the display");
            // Render newest first so the most recent activity is at the top
            // of the section (and the oldest, least relevant lines slide off
            // the visible area first on long scrolls). Limit to last 64 so a
            // burst doesn't dominate the diagnostics view.
            int limit = Math.Min(entries.Length, 64);
            for (int i = entries.Length - 1; i >= entries.Length - limit; i--)
            {
                var e = entries[i];
                // Local-time stamp keeps the format consistent with the rest
                // of the diagnostics tab (manifest already shows UTC).
                string ts = e.TimestampUtc.ToLocalTime().ToString("HH:mm:ss.fff");
                sb.AppendLine($"  {ts} [{e.SourceName,-9}] {e.Text}");
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>Render the wheel display's own application log, pulled over
        /// the session layer (FF kind=14 request / kind=15 receipt) and held in
        /// <see cref="Diagnostics.DeviceLogStore"/>. Distinct from
        /// <see cref="BuildFirmwareDebug"/>, which shows the base/wheel MCU
        /// group-0x0E chatter. Lines carry their own device-side timestamp, so
        /// the host receive time is only shown to order them.</summary>
        public static string BuildDeviceLog(AzomPlugin plugin, bool maskIds = false)
        {
            var log = plugin.DeviceLogForDiagnostics;
            var entries = log.Snapshot();
            bool enabled = plugin.Settings?.EnableDeviceLogPull ?? false;

            var sb = new StringBuilder();
            if (!enabled)
                return "(device log pull disabled via EnableDeviceLogPull)";

            // Pull counters first, so "no lines" is diagnosable without a wire
            // trace: requests=0 means we never asked, requests>0 payloads=0
            // means the display isn't answering.
            var pull = plugin.TelemetrySender?.DeviceLogPullStatus;
            if (pull != null) sb.AppendLine($"Pull: {pull}");
            var cm2 = plugin._cm2Sender?.DeviceLogPullStatus;
            if (cm2 != null) sb.AppendLine($"Pull: {cm2}");

            if (entries.Length == 0)
            {
                sb.Append("(no device log lines yet; the display is polled at connect and every 60 s)");
                return sb.ToString();
            }

            sb.AppendLine($"Lines: {entries.Length} shown / {log.TotalRecorded} recorded");
            // Newest first, matching the firmware-debug section.
            // Redacted here as well as in the bundle's own device-display-log.txt:
            // this text is written to the bundle as diagnostics.txt and uploaded
            // on the bug-report path, so masking only the dedicated entry would
            // leak the same identifiers out of the other one.
            var data = plugin.Data;
            int limit = Math.Min(entries.Length, 200);
            for (int i = entries.Length - 1; i >= entries.Length - limit; i--)
            {
                var e = entries[i];
                string ts = e.ReceivedUtc.ToLocalTime().ToString("HH:mm:ss");
                sb.AppendLine($"  {ts} [{e.Source,-5}] {Diagnostics.CaptureRedactor.RedactText(e.Text, data, full: maskIds)}");
            }
            return sb.ToString().TrimEnd();
        }

        public static string BuildSubscriptionResponse(AzomPlugin plugin)
        {
            var chunks = plugin.SubscriptionResponseForDiagnostics;
            string ses = $"0x{plugin.SubscriptionResponseSessionForDiagnostics:X2}";
            if (chunks == null || chunks.Count == 0)
                return $"(no inbound chunks captured on tier-def session {ses} in 5s window after subscription)";
            var sb = new StringBuilder();
            sb.AppendLine($"{chunks.Count} chunks captured on tier-def session {ses} after most-recent subscription:");
            int total = 0;
            for (int i = 0; i < chunks.Count; i++)
            {
                var c = chunks[i];
                total += c.Length;
                int show = Math.Min(c.Length, 80);
                string hex = BitConverter.ToString(c, 0, show).Replace('-', ' ');
                string ellip = c.Length > show ? " …" : "";
                sb.AppendLine($"  [{i,2}] {c.Length,3}B: {hex}{ellip}");
            }
            sb.AppendLine();
            sb.AppendLine($"Concat ({total}B): {BuildConcatHex(chunks, 200)}");
            return sb.ToString().TrimEnd();
        }

        public static string BuildConcatHex(IReadOnlyList<byte[]> chunks, int max)
        {
            var sb = new StringBuilder();
            int n = 0;
            foreach (var c in chunks)
            {
                foreach (var b in c)
                {
                    if (n++ >= max) { sb.Append(" …"); return sb.ToString(); }
                    sb.Append(b.ToString("X2"));
                    sb.Append(' ');
                }
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// S12 pedal vibration lanes, and for each USB unit whether a pedal set wired
        /// into it answered as dev 0x19 on its pipe and owns the pedal writes.
        /// </summary>
        public static string BuildPedalHaptics(AzomPlugin plugin, MozaData data)
        {
            var devices = plugin.PedalHapticsRegistry?.Devices;
            if (devices == null || devices.Count == 0)
                return "(no S12 pedal vibration unit — USB lanes claim PID 0x002F; a routed lane is added per wheelbase pipe)";

            var sb = new StringBuilder();
            sb.AppendLine(
                $"  source={plugin.Settings?.PedalHapticsSource}  combined={plugin.PedalHapticsCombined}  " +
                $"routed={(plugin.PedalHapticsRoutedToShakeIt ? "ShakeIt" : "plugin tab")}");
            sb.AppendLine($"  wheel slip: {plugin.WheelSlipDiagnostics}");
            for (int i = 0; i < devices.Count; i++)
            {
                var c = devices[i];
                sb.AppendLine(
                    $"  [{i}] {(c.IsRouted ? "routed" : "USB"),-6} {Blank(c.PortName),-8}  " +
                    $"connected={(c.IsConnected ? "yes" : "no")}  detected={(c.Detected ? "yes" : "no")}  " +
                    $"probes={c.ProbeAttempts}");
                var p = c.RelayedPedals;
                if (p != null)
                    sb.AppendLine(
                        $"        relayed pedals: answered={(p.Answered ? "yes" : "no")}  " +
                        $"ownsWrites={(p.OwnsPedals ? "yes" : "no")}  " +
                        $"settingsRead={(data.PedalsSettingsRead ? "yes" : "no")}  pendingReads={p.PendingReads}");
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// MOZA Motion Controller lane (HMA150 platform): lifecycle phase, controller mode
        /// and flags, port map, setup values and the tail of the controller's own log.
        /// </summary>
        public static string BuildMotionController(AzomPlugin plugin, bool maskIds = false)
        {
            var lane = plugin.MotionController;
            if (lane == null) return "(motion lane not created)";
            var s = lane.Snapshot();
            if (!s.Present)
                return "(no MOZA Motion Controller — this lane claims PID 0x2000 from the registry)";
            if (!s.Connected)
                return "(MOZA Motion Controller present, port released — opened only while SimHub Motion or its settings hold it)"
                    + (s.FaultReason != null ? $"  fault=\"{s.FaultReason}\"" : "");

            var sb = new StringBuilder();
            sb.AppendLine($"Port:           {s.PortName ?? "-"}  phase={s.Phase}"
                + (s.FaultReason != null ? $"  fault=\"{s.FaultReason}\"" : ""));
            sb.AppendLine($"Identity:       {s.ModelName}  hw {s.HardwareId} {s.HardwareRevision}  "
                + $"fw {s.FirmwareVersion}  hwver {s.HardwareVersion}  uid {RawId(s.Uid, maskIds)}");
            sb.AppendLine($"Mode:           target={s.ModeTarget} current={s.ModeCurrent} flags=0x{s.Flags:X2} "
                + $"runState={s.RunState} selfCheckPassed={s.SelfCheckPassed}");
            sb.AppendLine($"Actuators:      supported={s.SupportedActuators} ports={s.PortCount} "
                + $"present={s.ActuatorsPresent} enrolled={s.ActuatorsEnrolled}  "
                + $"errors={(s.ActiveErrorCodes.Count == 0 ? "none" : string.Join(",", s.ActiveErrorCodes))}");
            sb.AppendLine($"Setup:          maxStroke={Fmt(s.MaxStroke)} haptic={Fmt(s.HapticIntensity)} "
                + $"rig={Fmt(s.RigLengthMm)} x {Fmt(s.RigWidthMm)} mm  framesSent={s.FramesSent}");
            var effects = new List<string>();
            for (int i = 0; i < s.Effects.Length; i++)
                effects.Add($"{MozaMotionProtocol.EffectSlots[i]:X2}={FmtEffect(s.Effects[i])}");
            effects.Add($"road={FmtEffect(s.RoadDetail)}");
            sb.AppendLine("Effects:        " + string.Join(" ", effects));
            foreach (var p in s.Ports)
            {
                if (p.Present != true && p.Role is null or MotionCorner.None) continue;
                sb.AppendLine($"  port {p.Port} (Dev{MozaMotionProtocol.SocketNumber(p.Port)}): present={p.Present?.ToString() ?? "?"} slave={p.Slave} "
                    + $"role={p.Role?.ToString() ?? "?"} word=0x{p.StatusWord:X8}");
            }
            var errors = lane.GetConfigurationErrors();
            if (errors.Count > 0) sb.AppendLine("Config errors:  " + string.Join("; ", errors));
            int from = Math.Max(0, s.RecentLog.Count - 40);
            for (int i = from; i < s.RecentLog.Count; i++)
                sb.AppendLine("  " + s.RecentLog[i]);
            return sb.ToString();

            static string Fmt(float? v) => v.HasValue ? v.Value.ToString("0.###", CultureInfo.InvariantCulture) : "?";
            static string FmtEffect(MotionEffect? e) => e.HasValue ? $"{Fmt(e.Value.Intensity)}/{Fmt(e.Value.Smoothness)}" : "?";
        }
    }
}
