using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using Azom.Devices.Led;
using Azom.Protocol;
using Azom.Resources;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Azom.Devices.Extensions
{
    /// <summary>
    /// Writes SimHub device definitions (<c>device.json</c>) into
    /// <c>DevicesDefinitions/User/&lt;DeviceName&gt;/</c> at runtime when a
    /// MOZA device is detected. Two sources: embedded resources (dashboards,
    /// base ambient strip) and a generated JSON tree (new-protocol wheels,
    /// where the LED/button layout depends on the detected model).
    ///
    /// Each method returns <c>true</c> when a file was actually written
    /// (fresh deploy or stale-rewrite); the caller is expected to flip its
    /// "restart SimHub" flag on a true result.
    /// </summary>
    internal static partial class DeviceDefinitionDeployer
    {
        private const string DashCm2Resource = "Azom.Devices.DashCm2.device.json";
        private const string DashCm1Resource = "Azom.Devices.DashCm1.device.json";
        internal const string DashCm2DeviceName = "MOZA CM2 Racing Dash";
        private const string DashCm2ProductName = "CM2 Racing Dash";
        internal const string DashCm1DeviceName = "MOZA CM1 Racing Dash";
        private const string DashCm1ProductName = "CM1 Racing Dash";

        // The single shared wheelbase definition wheelbases used before they got
        // per-model ones. Deleted once a model-named definition lands, so SimHub
        // doesn't offer two devices for the same PID.
        private const string LegacyBaseDeviceName = "MOZA Wheel Base";

        // 0x0006 (R9 wheelbase) is the most common documented PID. The prior
        // 0x0004 placeholder doesn't match any known device. Used only when
        // registry discovery returns no PID (probe path under Wine).
        private const string FallbackPid = "0x0006";

        // SimHub renders a device profile's picture from a thumbnail.png sitting
        // next to device.json (PictureWrapper, [JsonIgnore] — not a device.json
        // field). Art is embedded keyed by firmware model prefix (generated wheels)
        // or by an explicit template key (dashes/base); see the csproj glob.
        private const string ThumbnailFileName = "thumbnail.png";
        private const string ThumbnailResourcePrefix = "Azom.Devices.Thumbnails.";

        // Template-based definitions (the CM1/CM2 dashes, base ambient, old-proto
        // wheel) deploy via DeployFromResource and have no firmware model prefix,
        // so their art is keyed by an explicit thumbnail name. Extend as art
        // arrives for the others.
        internal const string DashCm2ThumbnailKey = "CM2";
        internal const string DashCm1ThumbnailKey = "CM1";

        // Device name → thumbnail key for the template-based definitions that ship
        // art. Drives RefreshDeployedSidecars' startup top-up; the per-detection
        // DeployFromResource callers pass the key directly.
        private static readonly (string DeviceName, string ThumbnailKey)[] TemplateThumbnails =
        {
            (DashCm2DeviceName, DashCm2ThumbnailKey),
            (DashCm1DeviceName, DashCm1ThumbnailKey),
        };

        // Wheelbase model token → thumbnail resource key. Renders are named by the
        // product they depict, which is not always the bare firmware token. Checked
        // BEFORE the hardware-code map, so a token that names exactly one product
        // wins over a revision code shared by several (D11 is R21/R25/R27 alike).
        // PreUltraKey is set when the token also covers a pre-Ultra model; the
        // attached unit's code then picks (BaseModelInfo.IsUltra). Models absent
        // from both maps simply get no picture (same as most wheels).
        private static readonly (string Prefix, string UltraKey, string? PreUltraKey)[] BaseThumbnails =
        {
            ("R21", "R21U", "R21"),
            ("R25", "R25U", null),
        };

        // Wheelbase LFE haptics, as advertised to SimHub's ShakeIt motors editor.
        // Three oscillators: the base runs exactly effect ids 0/1/2 concurrently
        // and sums them in firmware (docs/protocol/devices/wheelbase-0x13.md).
        // 5..200 Hz is the capture-verified band — ABS runs down to 5 Hz and the
        // wire frequency field saturates at 200.
        private const int BaseLfeMotorCount = 3;
        private const int BaseLfeMinFrequency = 5;
        private const int BaseLfeMaxFrequency = 200;

        // HID report ids SimHub uses for the fans/motors channels of a
        // LedsStandardHIDProtocol interface. Only meaningful when HapticsFeature
        // is present; the plugin intercepts the values before they reach HID.
        private const string HidFansReportId = "0x69";
        private const string HidMotorsReportId = "0x6A";

        // Content version of the dynamically generated wheel device.json. Bump
        // when the generated body changes in a way that should re-deploy over an
        // already-written file whose LED/button/knob counts are unchanged — e.g.
        // localizing the knob-section TitleOverride. The staleness check in
        // DeployGeneratedWheelDefinition rewrites any file with an older
        // SchemaVersion. v2: localized "Knob Indicators" TitleOverride. v3:
        // RPM-only wheels (ES, bare CS) no longer emit a phantom button physical
        // LED (10 RPM was counted as 11) and disable the buttons-backlight section.
        private const int GeneratedWheelSchemaVersion = 3;

        // Content version of the generated wheelbase device.json. Bump when the
        // generated body changes in a way that must re-deploy over a file whose
        // LED/haptics parameters are otherwise unchanged.
        private const int GeneratedBaseSchemaVersion = 1;

        // DescriptorUniqueIds whose device.json was written or removed in this
        // process. SimHub reads definitions only at startup, so each one waits on a
        // restart. Static: a plugin reload doesn't restart SimHub. Copy-on-write.
        private static volatile HashSet<string> s_changedThisSession =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly object s_changedLock = new object();

        private static void NoteChanged(string? descriptorId)
        {
            if (string.IsNullOrEmpty(descriptorId)) return;
            lock (s_changedLock)
            {
                if (s_changedThisSession.Contains(descriptorId!)) return;
                s_changedThisSession = new HashSet<string>(s_changedThisSession, StringComparer.OrdinalIgnoreCase)
                    { descriptorId! };
            }
        }

        // Before deleting a definition: its identity, for NoteChanged.
        private static string? ReadDescriptorId(string deviceJsonPath)
        {
            try
            {
                return JObject.Parse(File.ReadAllText(deviceJsonPath)).SelectToken("DescriptorUniqueId")?.Value<string>();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>True when a definition matching <paramref name="matchesDeviceTypeId"/> changed since SimHub started.</summary>
        internal static bool ChangedThisSession(Func<string, bool> matchesDeviceTypeId)
        {
            foreach (var id in s_changedThisSession)
                if (matchesDeviceTypeId(id)) return true;
            return false;
        }

        /// <summary>
        /// Deploy a dynamically generated device definition for a new-protocol wheel,
        /// as device <paramref name="deviceNumber"/> of its model.
        /// Uses WheelModelInfo for button count (defaults for unknown models) and
        /// deterministic GUIDs for device identity. Device 2+ first gets a copy of
        /// device 1's LED effects (<see cref="CloneModelLedDefaults"/>).
        /// Called once per wheel detection, once its device is known.
        /// </summary>
        public static bool DeployForModel(string modelName, string? discoveredPid,
            int deviceNumber = WheelDeviceRef.ModelDevice)
        {
            var prefix = WheelModelInfo.ExtractPrefix(modelName);
            var friendlyName = WheelModelInfo.GetFriendlyName(prefix);
            var guid = MozaDeviceConstants.ResolveWheelGuid(prefix, deviceNumber);
            var modelInfo = WheelModelInfo.FromModelName(modelName);
            var deviceName = WheelDeviceName(friendlyName, deviceNumber);
            if (deviceNumber > WheelDeviceRef.ModelDevice)
                CloneModelLedDefaults(deviceName, prefix);

            return DeployGeneratedWheelDefinition(
                deviceName, guid, WheelProductName(friendlyName, deviceNumber),
                modelInfo.RpmLedCount, modelInfo.HasFlagLeds,
                modelInfo.ButtonLedCount, modelInfo.KnobCount,
                modelInfo.BrowSegmentSize,
                discoveredPid, prefix);
        }

        /// <summary>A wheel device's definition (and folder) name: "MOZA CS Pro" for
        /// device 1, "MOZA CS Pro #2" for device 2.</summary>
        internal static string WheelDeviceName(string friendlyName, int deviceNumber = WheelDeviceRef.ModelDevice) =>
            "MOZA " + WheelProductName(friendlyName, deviceNumber);

        private static string WheelProductName(string friendlyName, int deviceNumber) =>
            deviceNumber > WheelDeviceRef.ModelDevice
                ? friendlyName + " #" + deviceNumber.ToString(CultureInfo.InvariantCulture)
                : friendlyName;

        // Beside a defaults.json that CloneModelLedDefaults copied: EnsureLedDefaults
        // leaves that file alone. Holds the source SimHub instance id.
        private const string ClonedLedDefaultsMarker = "defaults.azom-copy";

        /// <summary>
        /// Device 2+ of a model starts with device 1's LED effects: copy device 1's saved
        /// SimHub LED settings into this definition's defaults.json, which SimHub applies
        /// when the user adds the device (docs/simhub.md § Default and built-in LED
        /// profiles). Done once. With no device 1 instance to copy, the definition gets the
        /// AZOM default effects like any other.
        /// </summary>
        private static void CloneModelLedDefaults(string deviceName, string prefix)
        {
            try
            {
                var deviceDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DevicesDefinitions", "User", deviceName);
                if (File.Exists(Path.Combine(deviceDir, ClonedLedDefaultsMarker)))
                    return;
                var leds = ReadModelDeviceLeds(prefix, out var sourceInstance);
                if (leds == null)
                    return;

                Directory.CreateDirectory(deviceDir);
                var defaults = new JObject { ["Settings"] = new JObject { ["LEDS"] = leds } };
                AtomicFile.WriteAllText(Path.Combine(deviceDir, LedDefaultProfiles.DefaultsFileName),
                    defaults.ToString(Formatting.Indented));
                AtomicFile.WriteAllText(Path.Combine(deviceDir, ClonedLedDefaultsMarker), sourceInstance);
                MozaLog.Info($"[AZOM] '{deviceName}' starts with the LED effects of SimHub device {sourceInstance}");
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not copy device 1's LED effects to '{deviceName}': {ex.Message}");
            }
        }

        // Device 1 of the model's saved LED settings (a copy), from SimHub's instance folder.
        private static JObject? ReadModelDeviceLeds(string prefix, out string instanceId)
        {
            instanceId = "";
            foreach (var entry in SimHubDeviceRoster.Enumerate())
            {
                var device = WheelDeviceRef.FromDeviceTypeId(entry.DeviceTypeId);
                if (device == null || !device.IsModelSpecific || device.Number != WheelDeviceRef.ModelDevice
                    || !string.Equals(device.Prefix, prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                // A composite device keys its children by CompositeCode ("LEDS"); a
                // device added standalone saves the LED module's settings directly.
                var settings = entry.Document["Settings"] as JObject;
                var leds = settings?["LEDS"] as JObject
                           ?? (settings?["ledModuleSettings"] != null ? settings : null);
                if (leds == null)
                    continue;
                instanceId = entry.InstanceId;
                return (JObject)leds.DeepClone();
            }
            return null;
        }

        /// <summary>
        /// Remove device <paramref name="deviceNumber"/>'s definition of a wheel model — a
        /// forgotten wheel device — unless SimHub holds an instance of it. SimHub keeps an
        /// instance whose definition is gone as a hidden orphan the user can't remove
        /// (DevicesPlugin.LoadDevices → OrphansIndexInstances), so the definition stays
        /// until they delete the device in SimHub. Returns true when it was removed.
        /// </summary>
        internal static bool RemoveWheelDeviceDefinition(string prefix, int deviceNumber)
        {
            if (deviceNumber <= WheelDeviceRef.ModelDevice) return false;
            try
            {
                var device = WheelDeviceRef.ForModel(prefix, deviceNumber);
                if (device == null) return false;
                foreach (var entry in SimHubDeviceRoster.Enumerate())
                    if (device.Equals(WheelDeviceRef.FromDeviceTypeId(entry.DeviceTypeId)))
                    {
                        MozaLog.Info($"[AZOM] Keeping the definition of wheel device {device}: SimHub still has it");
                        return false;
                    }

                var userDefsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DevicesDefinitions", "User");
                foreach (var (dir, found) in NumberedWheelDefinitions(userDefsDir))
                {
                    if (!device.Equals(found)) continue;
                    Directory.Delete(dir, recursive: true);
                    NoteChanged(device.DefinitionGuid.ToString());
                    MozaLog.Info($"[AZOM] Removed the definition of wheel device {device} ('{Path.GetFileName(dir)}')");
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not remove the definition of wheel device {prefix} #{deviceNumber}: {ex.Message}");
                return false;
            }
        }

        /// <summary>Device 2+ definitions on disk, by the identity in their device.json.</summary>
        private static List<(string Dir, WheelDeviceRef Device)> NumberedWheelDefinitions(string userDefsDir)
        {
            var found = new List<(string, WheelDeviceRef)>();
            if (!Directory.Exists(userDefsDir))
                return found;
            foreach (var dir in Directory.GetDirectories(userDefsDir))
            {
                var path = Path.Combine(dir, "device.json");
                if (!File.Exists(path))
                    continue;
                var device = WheelDeviceRef.FromDeviceTypeId(ReadDescriptorId(path));
                if (device != null && device.IsModelSpecific && device.Number > WheelDeviceRef.ModelDevice)
                    found.Add((dir, device));
            }
            return found;
        }

        /// <summary>Outcome of <see cref="DeployAllKnown"/>: files written vs attempted.</summary>
        internal readonly struct DeployAllResult
        {
            public readonly int Written;
            public readonly int Total;

            public DeployAllResult(int written, int total)
            {
                Written = written;
                Total = total;
            }
        }

        /// <summary>
        /// Force-rewrite every device definition the plugin knows how to emit:
        /// one generated wheel definition per <see cref="WheelModelInfo.KnownModels"/>
        /// entry (artwork included), plus the base ambient strip, the CM1/CM2
        /// dashes and the three S12 pedal-haptics devices. Unlike the lazy per-detection paths this
        /// ignores the staleness checks — the user asked for a redeploy, so an
        /// existing file that merely parses is still replaced (that is the repair
        /// case). Complements <see cref="RefreshDeployedSidecars"/>, which tops up
        /// art but only for definitions already on disk.
        ///
        /// Every definition is stamped with <paramref name="wheelbasePid"/>: a
        /// wheel/base LED device is reached over its host composite's HID
        /// interface, so SimHub matches it on the WHEELBASE's PID, not on
        /// anything the rim reports. Deploying for a wheel the user does not own
        /// is harmless — an unused entry in SimHub's device list.
        /// </summary>
        public static DeployAllResult DeployAllKnown(string wheelbasePid, string dashboardPid, bool wheelbaseWantsHaptics = false)
        {
            int written = 0;
            int total = 0;
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (prefix, friendlyName, info) in WheelModelInfo.KnownModels)
            {
                var deviceName = WheelDeviceName(friendlyName);

                // Distinct prefixes can share a friendly name, hence a device
                // directory ("GS V2P" and the bare "GS" are both "MOZA GS V2 Pro").
                // Write each directory once; ResolveIdentityFor settles which
                // prefix's GUID it carries.
                if (!seenNames.Add(deviceName))
                    continue;

                total++;
                if (DeployGeneratedWheelDefinition(
                        deviceName, ResolveIdentityFor(deviceName, prefix), friendlyName,
                        info.RpmLedCount, info.HasFlagLeds, info.ButtonLedCount, info.KnobCount,
                        info.BrowSegmentSize, wheelbasePid, prefix, force: true))
                    written++;
            }

            // Device 2+ of a model: only where one was created, keeping its identity.
            var userDefsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DevicesDefinitions", "User");
            foreach (var (_, device) in NumberedWheelDefinitions(userDefsDir))
            {
                var friendlyName = WheelModelInfo.GetFriendlyName(device.Prefix);
                var info = WheelModelInfo.FromModelName(device.Prefix);
                total++;
                if (DeployGeneratedWheelDefinition(
                        WheelDeviceName(friendlyName, device.Number), device.DefinitionGuid.ToString(),
                        WheelProductName(friendlyName, device.Number),
                        info.RpmLedCount, info.HasFlagLeds, info.ButtonLedCount, info.KnobCount,
                        info.BrowSegmentSize, wheelbasePid, device.Prefix, force: true))
                    written++;
            }

            // Wheelbase definitions, one per model that actually has an ambient
            // strip. LFE support is firmware-gated and unknowable with no base
            // attached, so the bulk path never invents a haptics-only definition
            // for a model the user may not own — the live base-fw-version trigger
            // writes those. The connected base still gets its real haptics and
            // strip state.
            var connectedBasePrefix = BaseModelInfo.ExtractPrefix(AzomPlugin.Instance?.Data?.BaseModelName);
            foreach (var (prefix, friendlyName, ledsPerStrip, _) in BaseModelInfo.KnownModels)
            {
                bool isConnected = string.Equals(prefix, connectedBasePrefix, StringComparison.OrdinalIgnoreCase);
                bool wantHaptics = isConnected && wheelbaseWantsHaptics;
                bool hasLeds = isConnected
                    ? ResolveBaseLeds(prefix, "MOZA " + friendlyName,
                        AzomPlugin.Instance?.IsBaseAmbientLedSupported ?? false)
                    : ledsPerStrip > 0;
                if (!hasLeds && !wantHaptics)
                    continue;

                total++;
                if (DeployBaseDefinition(prefix, wheelbasePid, hasLeds, wantHaptics, force: true))
                    written++;
            }

            var resources = new (string DeviceName, string Resource, string Guid, string Pid, string? ThumbnailKey)[]
            {
                (DashCm1DeviceName,     DashCm1Resource,     MozaDeviceConstants.DashCm1Guid,       wheelbasePid, DashCm1ThumbnailKey),
                (DashCm2DeviceName,     DashCm2Resource,     MozaDeviceConstants.DashCm2Guid,       dashboardPid, DashCm2ThumbnailKey),
            };

            foreach (var (deviceName, resource, guid, pid, thumbnailKey) in resources)
            {
                total++;
                if (DeployFromResource(deviceName, resource, pid, guid, force: true, thumbnailKey: thumbnailKey))
                    written++;
            }

            var pedalHaptics = RedeployAllPedalHaptics(wheelbasePid);
            written += pedalHaptics.Written;
            total += pedalHaptics.Total;

            var mbooster = RedeployAllMBooster(wheelbasePid);
            written += mbooster.Written;
            total += mbooster.Total;

            var fcs = RedeployAllFcs();
            written += fcs.Written;
            total += fcs.Total;

            MozaLog.Info(
                $"[AZOM] Redeployed all device definitions: {written}/{total} written " +
                $"(wheelbase pid={wheelbasePid}, dash pid={dashboardPid}; restart SimHub to pick them up)");
            return new DeployAllResult(written, total);
        }

        /// <summary>
        /// Identity to stamp into <paramref name="deviceName"/>'s definition during a
        /// bulk redeploy: the GUID already on disk when it belongs to a prefix sharing
        /// this device directory, otherwise <paramref name="prefix"/>'s own GUID.
        ///
        /// A redeploy must refresh a definition's BODY without re-keying its IDENTITY.
        /// Two firmware variants can share a directory under different GUIDs ("GS V2P"
        /// and the bare "GS" are both "MOZA GS V2 Pro"), and only the connected wheel
        /// says which is right — <see cref="MozaLedDeviceManager.IsDeviceConnected"/>
        /// matches the wheel's reported model against the prefix the DEFINITION's GUID
        /// resolves to, so stamping "GS V2P" over a bare-"GS" user's file would leave
        /// their wheel's LEDs dark and orphan the SimHub device instance keyed to the
        /// old GUID. Whatever the per-detection path wrote was chosen against the real
        /// wheel, so it wins over this path's first-wins guess.
        /// </summary>
        private static string ResolveIdentityFor(string deviceName, string prefix)
        {
            var fallback = MozaDeviceConstants.ResolveWheelGuid(prefix);
            try
            {
                var path = DeviceJsonPath(deviceName);
                if (!File.Exists(path))
                    return fallback;

                string? existingGuid = JObject.Parse(File.ReadAllText(path))
                    .SelectToken("DescriptorUniqueId")?.Value<string>();
                if (string.IsNullOrEmpty(existingGuid))
                    return fallback;

                // Only honour a GUID whose model AND device number land in THIS
                // directory; anything else (unregistered, generic, old-proto marker,
                // another device number) is not an identity for this device and must
                // not be carried forward.
                var mapped = WheelDeviceRef.FromDeviceTypeId(existingGuid);
                if (mapped == null || !mapped.IsModelSpecific)
                    return fallback;

                if (!string.Equals(WheelDeviceName(WheelModelInfo.GetFriendlyName(mapped.Prefix), mapped.Number),
                        deviceName, StringComparison.Ordinal))
                    return fallback;

                if (!string.Equals(existingGuid, fallback, StringComparison.OrdinalIgnoreCase))
                    MozaLog.Debug(
                        $"[AZOM] Redeploy: keeping existing identity {existingGuid} (device={mapped}) " +
                        $"for '{deviceName}' rather than re-keying to {fallback} (prefix={prefix})");
                return existingGuid!;
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not read existing identity for '{deviceName}': {ex.Message}");
                return fallback;
            }
        }

        private static string DeviceJsonPath(string deviceName) =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                "DevicesDefinitions", "User", deviceName, "device.json");

        /// <summary>
        /// The PID every definition should carry: the primary pipe's live PID —
        /// the wheelbase, or the hub when the wheel answers there — then a registry
        /// walk, then <see cref="FallbackPid"/>.
        ///
        /// Never null, deliberately. <c>DiscoveredPid</c> is only set when the port
        /// came from registry discovery; the serial-probe connect path (the norm
        /// under Wine, where the registry walk finds nothing) leaves it null on a
        /// perfectly live connection. The per-detection deploys stamp FallbackPid in
        /// exactly that case, so this must too — a redeploy has to reproduce what
        /// detection writes, not second-guess it.
        /// </summary>
        public static string ResolveWheelbasePid(MozaSerialConnection? primary)
        {
            // Prefer the live value verbatim — it is exactly what the lazy
            // per-detection deploys stamp, so a redeploy stays consistent with
            // them (including the hub-only topology, where the primary legitimately
            // sits on the hub's PID).
            var live = primary?.DiscoveredPid;
            if (!string.IsNullOrEmpty(live))
                return live!;

            var ports = MozaPortDiscovery.Instance.Enumerate();
            foreach (var port in ports)
                if (port.Category == MozaDeviceCategory.Wheelbase)
                    return FormatPid(port.Pid);

            // Hub second: it only owns the wheel's HID when there is no base.
            foreach (var port in ports)
                if (port.Category == MozaDeviceCategory.Hub)
                    return FormatPid(port.Pid);

            return FallbackPid;
        }

        /// <summary>
        /// The PID for the CM2 definition, which is topology-dependent: a
        /// standalone-USB CM2 enumerates on its own <c>0x0025</c>, while a
        /// bus-bridged one is reached through the base and carries the base's PID.
        /// Prefer a real 0x0025 port when one is present so a redeploy can't stamp
        /// the base's PID over a working standalone-CM2 definition.
        /// </summary>
        public static string ResolveDashboardPid(string wheelbasePid)
        {
            foreach (var port in MozaPortDiscovery.Instance.Enumerate())
                if (port.Category == MozaDeviceCategory.Dashboard)
                    return MozaUsbIds.PidDashboardCm2;

            return wheelbasePid;
        }

        private static string FormatPid(ushort pid) =>
            "0x" + pid.ToString("X4", CultureInfo.InvariantCulture);

        /// <summary>
        /// Deploy the embedded CM2 dashboard device definition. The only
        /// standalone dashboard PID is the CM2's 0x0025, and a bus-bridged dash
        /// is either a CM2 or a CM1 (the latter via <see cref="DeployCm1Dashboard"/>),
        /// so every <c>DeployDashboard</c> target is the CM2 template.
        /// </summary>
        public static bool DeployDashboard(string? discoveredPid)
            => DeployFromResource(DashCm2DeviceName, DashCm2Resource, discoveredPid, MozaDeviceConstants.DashCm2Guid,
                thumbnailKey: DashCm2ThumbnailKey);

        /// <summary>
        /// Deploy the CM1 base-bridged dash definition (its own GUID, distinct
        /// from CM2/legacy). Called once the CM1 discriminator confirms a
        /// bus-bridged dash speaks group-0x35 rather than tier-def. Returns true
        /// if a definition was written (SimHub restart required to pick it up).
        /// </summary>
        public static bool DeployCm1Dashboard(string? discoveredPid)
            => DeployFromResource(DashCm1DeviceName, DashCm1Resource, discoveredPid, MozaDeviceConstants.DashCm1Guid,
                thumbnailKey: DashCm1ThumbnailKey);

        /// <summary>
        /// Remove the CM2 dash definition that <see cref="DeployDashboard"/> wrote
        /// speculatively for a bus-bridged dash, once that dash turns out to be a
        /// CM1. Guarded so a REAL standalone-USB CM2 (PID 0x0025) is never removed
        /// — only the base-bridged speculative copy (whose PID is the base's) is
        /// deleted. This is the duplicate-entry fix; it does NOT make CM1/CM2
        /// mutually exclusive (both templates remain embedded and deployable).
        /// </summary>
        public static bool RemoveSpeculativeCm2Dashboard()
        {
            try
            {
                var simHubDir = AppDomain.CurrentDomain.BaseDirectory;
                var deviceDir = Path.Combine(simHubDir, "DevicesDefinitions", "User", DashCm2DeviceName);
                var deviceJsonPath = Path.Combine(deviceDir, "device.json");
                if (!File.Exists(deviceJsonPath)) return false;

                // Only remove the base-bridged speculative copy. A genuine USB CM2
                // carries PID 0x0025; leave that one alone.
                string? existingPid = JObject.Parse(File.ReadAllText(deviceJsonPath))
                    .SelectToken("HardwareInterface.HardwareInterface.DeviceDetection.Pid")
                    ?.Value<string>();
                if (string.Equals(existingPid, MozaUsbIds.PidDashboardCm2, StringComparison.OrdinalIgnoreCase))
                    return false;

                Directory.Delete(deviceDir, recursive: true);
                NoteChanged(MozaDeviceConstants.DashCm2Guid);
                MozaLog.Info($"[AZOM] Removed speculative CM2 dash definition (this dash is a CM1; restart SimHub to drop the stale entry)");
                return true;
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not remove speculative CM2 dash definition: {ex.Message}");
                return false;
            }
        }

        /// <summary>Remove the CM1 dash definition once the discriminator reverses a
        /// CM1 latch (the dash proved to be a CM2). No PID guard: a CM1 is bus-only.</summary>
        public static bool RemoveCm1Dashboard()
        {
            try
            {
                var deviceDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                    "DevicesDefinitions", "User", DashCm1DeviceName);
                if (!Directory.Exists(deviceDir)) return false;
                Directory.Delete(deviceDir, recursive: true);
                NoteChanged(MozaDeviceConstants.DashCm1Guid);
                MozaLog.Info("[AZOM] Removed CM1 dash definition (this dash is a CM2; restart SimHub to drop the stale entry)");
                return true;
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not remove CM1 dash definition: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Deploy the SimHub device definition for the connected wheelbase.
        /// <paramref name="baseModelName"/> is the firmware model string (group
        /// 0x07 @ dev 0x12); it names the device and selects the ambient strip
        /// length, since the base exposes no geometry register.
        ///
        /// Writes nothing when the model is unknown — the folder name IS the model
        /// name, so an unidentified base must not be guessed into existence — or
        /// when the base has neither an ambient strip nor enabled LFE, since a
        /// featureless descriptor builds an empty composite that sits in SimHub
        /// permanently "scanning". In the latter case a definition left over from
        /// when the base DID have a capability is deleted instead.
        /// </summary>
        /// <param name="ambientDetected">The base answered the base-ambient-brightness
        /// probe. ORed with the catalog so a strip the catalog doesn't know about
        /// still produces a LED section (see <see cref="ResolveBaseLeds"/>).</param>
        /// <param name="wantHaptics">Firmware supports LFE AND the user routed LFE
        /// to SimHub's ShakeIt haptics rather than the plugin's own LFE tab.
        /// <c>null</c> means the firmware version has not answered yet, so the
        /// answer is unknown — whatever the file already says is kept. Writing
        /// <c>false</c> there instead made every boot deploy twice (the ambient
        /// probe answers before the version does), which raised the "restart
        /// SimHub" banner on every single start.</param>
        public static bool DeployForBaseModel(string? baseModelName, string? discoveredPid,
            bool ambientDetected, bool? wantHaptics)
        {
            // Naming uses the raw token, so a base the catalog has never seen still
            // gets a device — a generically-named one beats none at all. Geometry
            // still comes from the catalog only, since strip length must never be
            // guessed; an unknown base gets LEDs solely on the capability probe.
            var token = BaseModelInfo.ExtractToken(baseModelName);
            if (token.Length == 0)
            {
                MozaLog.Debug(
                    "[AZOM] Base device definition deferred: model name not resolved yet " +
                    $"(raw='{baseModelName}')");
                return false;
            }

            var known = BaseModelInfo.ExtractPrefix(baseModelName);
            if (known.Length == 0)
                MozaLog.Info(
                    $"[AZOM] Wheelbase '{token}' is not in the model catalog — deploying a generic "
                    + $"definition (LEDs only if the ambient probe answers, no product art)");

            var deviceName = "MOZA " + BaseModelInfo.GetFriendlyName(token);
            bool hasLeds = ResolveBaseLeds(known, deviceName, ambientDetected);
            bool haptics = wantHaptics ?? ExistingFeatureState(deviceName, "HapticsFeature");

            return DeployBaseDefinition(token, discoveredPid, hasLeds, haptics);
        }

        /// <summary>
        /// Whether the attached base's definition gets a LED section: the ambient
        /// probe answering, else the catalog refined by the base's hardware code.
        /// While that code is unread for a model it decides (R16/R21 Ultra vs V1/V2),
        /// the deployed file's own answer is kept, as with haptics.
        /// </summary>
        private static bool ResolveBaseLeds(string catalogPrefix, string deviceName, bool ambientDetected)
        {
            if (ambientDetected)
                return true;
            return BaseModelInfo.HasAmbientLeds(catalogPrefix, AttachedBaseHardwareCode(catalogPrefix))
                ?? ExistingFeatureState(deviceName, "LedsFeature");
        }

        /// <summary>
        /// Whether the already-deployed definition for this device enables
        /// <paramref name="featureName"/>. False when there is no file yet — a
        /// first deploy with the answer still unknown leaves the feature out, and
        /// the reply that settles it re-deploys moments later.
        /// </summary>
        private static bool ExistingFeatureState(string deviceName, string featureName)
        {
            try
            {
                var path = DeviceJsonPath(deviceName);
                if (!File.Exists(path)) return false;
                return FeatureEnabled(JObject.Parse(File.ReadAllText(path)), featureName);
            }
            catch
            {
                return false;
            }
        }

        private static bool DeployBaseDefinition(string prefix, string? discoveredPid,
            bool hasAmbientLeds, bool wantHaptics, bool force = false)
        {
            var deviceName = "MOZA " + BaseModelInfo.GetFriendlyName(prefix);

            // Nothing for SimHub to drive — no LEDs, no motors. Emit no device,
            // and clear one a previous capability state left behind.
            if (!hasAmbientLeds && !wantHaptics)
                return RemoveBaseDefinition(deviceName, "base has no ambient strip and LFE is not routed to SimHub");

            int perStrip = BaseModelInfo.LedsPerStripForPrefix(prefix);
            if (perStrip <= 0)
                perStrip = BaseModelInfo.DefaultLedsPerStrip;
            int ledCount = hasAmbientLeds ? perStrip * 2 : 0;

            var guid = MozaDeviceConstants.ResolveBaseGuid(prefix);
            var pid = discoveredPid ?? FallbackPid;
            var thumbnailKey = BaseThumbnailKey(prefix);

            try
            {
                var deviceDir = Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory, "DevicesDefinitions", "User", deviceName);
                var deviceJsonPath = Path.Combine(deviceDir, "device.json");
                bool fileExists = File.Exists(deviceJsonPath);

                if (fileExists && !force && !IsBaseDefinitionStale(
                        deviceJsonPath, deviceName, guid, ledCount, wantHaptics, pid))
                {
                    // Current, but the artwork or default LED effects may still be missing.
                    EnsureThumbnail(deviceDir, thumbnailKey);
                    EnsureLedDefaults(deviceDir);
                    return false;
                }

                Directory.CreateDirectory(deviceDir);
                AtomicFile.WriteAllText(deviceJsonPath,
                    GenerateBaseDeviceJson(guid, BaseModelInfo.GetFriendlyName(prefix), ledCount, wantHaptics, pid));
                NoteChanged(guid);
                EnsureThumbnail(deviceDir, thumbnailKey);
                EnsureLedDefaults(deviceDir);

                MozaLog.Info(
                    $"[AZOM] {(fileExists ? "Refreshed" : "Deployed")} base device definition: {deviceName} " +
                    $"(guid={guid}, leds={ledCount}, haptics={(wantHaptics ? BaseLfeMotorCount + " motors" : "off")}, " +
                    $"pid={pid}; restart SimHub to pick it up)");

                RemoveLegacyBaseDefinition();
                return true;
            }
            catch (Exception ex)
            {
                MozaLog.Error($"[AZOM] Error deploying base device definition '{deviceName}': {ex.Message}");
                return false;
            }
        }

        // Rewrite when identity, content version, LED geometry, haptics parameters
        // or PID drift. The haptics comparison is what makes a firmware upgrade
        // that adds LFE (or a change of LFE routing) re-deploy the definition.
        private static bool IsBaseDefinitionStale(string deviceJsonPath, string deviceName,
            string guid, int ledCount, bool wantHaptics, string pid)
        {
            try
            {
                var existing = JObject.Parse(File.ReadAllText(deviceJsonPath));

                if (!string.Equals(existing.SelectToken("DescriptorUniqueId")?.Value<string>(), guid,
                        StringComparison.OrdinalIgnoreCase))
                    return true;

                if ((existing.SelectToken("SchemaVersion")?.Value<int>() ?? 0) < GeneratedBaseSchemaVersion)
                    return true;

                bool existingLeds = FeatureEnabled(existing, "LedsFeature");
                if (existingLeds != (ledCount > 0))
                    return true;
                if (ledCount > 0
                    && (existing.SelectToken("LedsFeature.LogicalTelemetryLeds.LedCount")?.Value<int>() ?? -1) != ledCount)
                    return true;

                if (FeatureEnabled(existing, "HapticsFeature") != wantHaptics)
                    return true;
                if (wantHaptics
                    && ((existing.SelectToken("HapticsFeature.MotorsCount")?.Value<int>() ?? -1) != BaseLfeMotorCount
                        || (existing.SelectToken("HapticsFeature.MinimumFrequency")?.Value<int>() ?? -1) != BaseLfeMinFrequency
                        || (existing.SelectToken("HapticsFeature.MaximumFrequency")?.Value<int>() ?? -1) != BaseLfeMaxFrequency))
                    return true;

                return !PidEquals(
                    existing.SelectToken("HardwareInterface.HardwareInterface.DeviceDetection.Pid")?.Value<string>(),
                    pid);
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not parse existing device.json for '{deviceName}', rewriting: {ex.Message}");
                return true;
            }
        }

        // SimHub omits a feature block entirely when it is disabled
        // (ShouldSerialize<Feature>), so absent == off. A present block defaults to
        // enabled when it carries no IsEnabled of its own.
        private static bool FeatureEnabled(JObject device, string featureName)
        {
            var feature = device.SelectToken(featureName);
            if (feature == null) return false;
            return device.SelectToken(featureName + ".IsEnabled")?.Value<bool>() ?? true;
        }

        /// <summary>
        /// Compare two device.json PID strings by value. SimHub normalises the hex
        /// on its own round-trip ("0x0000" becomes "0x00"), so a textual compare
        /// judges an untouched definition stale on every boot and leaves the
        /// "restart SimHub" banner up permanently.
        /// </summary>
        private static bool PidEquals(string? a, string? b)
        {
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                return true;
            return TryParsePid(a, out int pa) && TryParsePid(b, out int pb) && pa == pb;
        }

        private static bool TryParsePid(string? text, out int value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var t = text!.Trim();
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return int.TryParse(t.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
            return int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        /// <summary>
        /// Art key for a wheelbase: the token map where it has an entry, then the
        /// attached unit's hardware revision code, then the bare token.
        ///
        /// The token map goes first because a hardware code can be COARSER than the
        /// token, not just finer: D11 is the R21, R25 and R27 alike, so keying off it
        /// stamped the R21 render onto an R25 that has its own art. The code still
        /// resolves everything the token cannot — "R16" and "R21" cover V1, V2 and
        /// the Ultra, which look nothing alike, and only the code says which is
        /// plugged in. Empty (the current picture is kept) for such a token until
        /// that code has been read.
        ///
        /// That is also why the code is consulted only for <paramref name="prefix"/>
        /// equal to the ATTACHED base's model: it identifies the unit on the wire, so
        /// applying it to another model's definition would paint that folder with the
        /// connected base's picture.
        /// </summary>
        internal static string BaseThumbnailKey(string prefix)
        {
            foreach (var (p, ultraKey, preUltraKey) in BaseThumbnails)
            {
                if (!string.Equals(p, prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (preUltraKey == null)
                    return ultraKey;

                var code = AttachedBaseHardwareCode(prefix);
                if (code.Length == 0)
                    return "";
                return BaseModelInfo.IsUltra(p, code) ? ultraKey : preUltraKey;
            }

            var byHardware = BaseModelInfo.ThumbnailKeyForHardware(AttachedBaseHardwareCode(prefix));
            return byHardware.Length != 0 ? byHardware : prefix;
        }

        /// <summary>Hardware code of the attached base when <paramref name="prefix"/>
        /// names its model; empty otherwise or while the code is unread.</summary>
        private static string AttachedBaseHardwareCode(string prefix)
        {
            if (prefix.Length == 0)
                return "";

            // Either spelling of the attached base counts: callers name a definition
            // by the catalog prefix (DeployAllKnown) or by the raw firmware token
            // (DeployForBaseModel), and both address the same unit.
            var data = AzomPlugin.Instance?.Data;
            bool isAttached =
                string.Equals(BaseModelInfo.ExtractPrefix(data?.BaseModelName), prefix, StringComparison.OrdinalIgnoreCase)
                || string.Equals(BaseModelInfo.ExtractToken(data?.BaseModelName), prefix, StringComparison.OrdinalIgnoreCase);
            return isAttached
                ? BaseModelInfo.ExtractHardwareCode(data?.BaseSwVersion, data?.BaseHwVersion)
                : "";
        }

        /// <summary>Delete a base definition folder, e.g. when the base turns out to
        /// expose neither LEDs nor LFE. Returns true when something was removed, so
        /// the caller raises the restart banner.</summary>
        private static bool RemoveBaseDefinition(string deviceName, string reason)
        {
            try
            {
                var deviceDir = Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory, "DevicesDefinitions", "User", deviceName);
                var deviceJsonPath = Path.Combine(deviceDir, "device.json");
                if (!File.Exists(deviceJsonPath))
                    return false;

                var descriptorId = ReadDescriptorId(deviceJsonPath);
                Directory.Delete(deviceDir, recursive: true);
                NoteChanged(descriptorId);
                MozaLog.Info($"[AZOM] Removed base device definition '{deviceName}' ({reason}; restart SimHub to drop the entry)");
                return true;
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not remove base device definition '{deviceName}': {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Drop the pre-per-model shared "MOZA Wheel Base" definition once a
        /// model-named one exists, so SimHub doesn't offer two devices for the same
        /// wheelbase. A device instance the user added under the old identity is
        /// orphaned by this — they re-add the model-named device once.
        ///
        /// Callable at any time and safe to repeat: it re-checks the folder every
        /// call and returns false when there is nothing to do. That matters because
        /// the retry is the whole point — the delete can fail while SimHub holds
        /// <c>thumbnail.png</c> open for the device picture, and until v1.6 this ran
        /// only on the one boot that wrote the model-named definition, so a single
        /// failure left both devices in the Devices page permanently.
        ///
        /// Returns true when the definition is gone, so the caller can raise the
        /// restart hint.
        /// </summary>
        public static bool RemoveLegacyBaseDefinition()
        {
            var deviceDir = Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory, "DevicesDefinitions", "User", LegacyBaseDeviceName);
            var deviceJsonPath = Path.Combine(deviceDir, "device.json");

            try
            {
                if (!File.Exists(deviceJsonPath))
                    return false;

                // Only the legacy shared identity. Anything else living under that
                // folder name is not ours to delete.
                string? existingGuid = JObject.Parse(File.ReadAllText(deviceJsonPath))
                    .SelectToken("DescriptorUniqueId")?.Value<string>();
                if (!string.Equals(existingGuid, MozaDeviceConstants.BaseAmbientGuid, StringComparison.OrdinalIgnoreCase))
                    return false;

                // device.json first, on its own. It is the file SimHub resolves the
                // descriptor from, so once it is gone the duplicate entry is too —
                // and it is the one file SimHub never holds open, unlike the
                // thumbnail. A recursive delete that trips over a locked picture
                // used to abort before removing anything.
                File.Delete(deviceJsonPath);
                NoteChanged(MozaDeviceConstants.BaseAmbientGuid);
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not remove legacy base device definition: {ex.Message}");
                return false;
            }

            // Leftovers only. A failure here leaves an empty-ish folder SimHub
            // ignores, so it must not turn a successful removal into a failed one.
            try
            {
                Directory.Delete(deviceDir, recursive: true);
            }
            catch (Exception ex)
            {
                MozaLog.Debug(
                    $"[AZOM] Legacy 'MOZA Wheel Base' folder kept a file back ({ex.Message}) — "
                    + "the definition is gone, which is what drops the entry");
            }

            MozaLog.Info(
                "[AZOM] Removed the legacy shared 'MOZA Wheel Base' definition — this wheelbase now has a " +
                "model-named device; restart SimHub to drop the duplicate entry");
            return true;
        }

        private static bool DeployGeneratedWheelDefinition(string deviceName, string guid, string productName,
            int rpmCount, bool hasFlagLeds, int buttonCount, int knobCount, int browSegmentSize, string? discoveredPid,
            string modelPrefix, bool force = false)
        {
            try
            {
                var simHubDir = AppDomain.CurrentDomain.BaseDirectory;
                var userDefsDir = Path.Combine(simHubDir, "DevicesDefinitions", "User");
                var deviceDir = Path.Combine(userDefsDir, deviceName);
                var deviceJsonPath = Path.Combine(deviceDir, "device.json");

                int expectedTelemetryCount = rpmCount + (hasFlagLeds ? 6 : 0);
                bool fileExists = File.Exists(deviceJsonPath);

                // Registry-based discovery always populates DiscoveredPid when
                // we successfully connected. Fallback only matters if the file
                // is generated before the first connect.
                var pid = discoveredPid ?? FallbackPid;

                if (fileExists && !force)
                {
                    bool stale;

                    // Compare existing LogicalTelemetryLeds.LedCount + LogicalButtonsSection.Items
                    // against expected. Mismatch = layout changed in a plugin update; rewrite.
                    try
                    {
                        var existing = JObject.Parse(File.ReadAllText(deviceJsonPath));
                        int existingLed = existing.SelectToken("LedsFeature.LogicalTelemetryLeds.LedCount")?.Value<int>() ?? -1;
                        int existingButtons = (existing.SelectToken("LedsFeature.LogicalButtonsSection.Items") as JArray)?.Count ?? -1;
                        int existingExtra = existing.SelectToken("LedsFeature.LogicalExtraSection.LedCount")?.Value<int>() ?? 0;
                        int existingSchema = existing.SelectToken("SchemaVersion")?.Value<int>() ?? 0;
                        string? existingKnobTitle = existing
                            .SelectToken("LedsFeature.LogicalExtraSection.TitleOverride")?.Value<string>();
                        bool? existingIndividual = existing
                            .SelectToken("LedsFeature.IsIndividualLedsSectionEnabled")?.Value<bool>();
                        string? existingDescriptorId = existing
                            .SelectToken("DescriptorUniqueId")?.Value<string>();
                        string? existingPid = existing
                            .SelectToken("HardwareInterface.HardwareInterface.DeviceDetection.Pid")?.Value<string>();
                        bool expectedIndividual = buttonCount > 0 || knobCount > 0;
                        stale = existingLed != expectedTelemetryCount
                            || existingButtons != buttonCount
                            || existingExtra != knobCount
                            // Identity drifted from the one THIS wheel's model prefix
                            // resolves to. Two firmware variants can share a device
                            // directory under different GUIDs ("GS V2P" vs bare "GS"),
                            // and only the connected wheel settles which is correct —
                            // so the detected model re-keys a file that a guess (a bulk
                            // redeploy with no wheel attached) stamped with the other
                            // variant's GUID. Without this the layout fields match and
                            // the wrong identity would stick, leaving the wheel's LEDs
                            // dark (see MozaLedDeviceManager.IsDeviceConnected).
                            || !string.Equals(existingDescriptorId, guid, StringComparison.OrdinalIgnoreCase)
                            // Host composite (base/hub) PID drifted: the rim moved hosts.
                            || !PidEquals(existingPid, pid)
                            // Content-version bump (e.g. localized TitleOverride) forces a
                            // one-time rewrite for users whose file predates the change.
                            || existingSchema < GeneratedWheelSchemaVersion
                            // Individual-LEDs flag drifted (RPM-only wheels must have it
                            // off). Targeted: only files with the wrong value rewrite, so
                            // button/knob wheels aren't needlessly re-deployed.
                            || (existingIndividual.HasValue && existingIndividual.Value != expectedIndividual)
                            // Knob-section label drifted from the current UI culture's
                            // translation — re-deploy so it matches (handles a SimHub
                            // language change after the file was first written).
                            || (knobCount > 0 && !string.Equals(
                                    existingKnobTitle, Strings.DeviceDef_KnobIndicators, StringComparison.Ordinal));
                    }
                    catch (Exception parseEx)
                    {
                        MozaLog.Warn(
                            $"[AZOM] Could not parse existing device.json for '{deviceName}', rewriting: {parseEx.Message}");
                        stale = true;
                    }

                    if (!stale)
                    {
                        // Definition is current, but the artwork or default LED
                        // effects may still be missing (added by a plugin update,
                        // or user-deleted).
                        EnsureThumbnail(deviceDir, modelPrefix);
                        EnsureLedDefaults(deviceDir);
                        return RemoveShadowingWheelDefinitions(deviceName, guid);
                    }
                }

                Directory.CreateDirectory(deviceDir);

                var json = GenerateWheelDeviceJson(guid, productName, rpmCount, hasFlagLeds, buttonCount, knobCount, browSegmentSize, pid);
                AtomicFile.WriteAllText(deviceJsonPath, json);
                NoteChanged(guid);
                EnsureThumbnail(deviceDir, modelPrefix);
                EnsureLedDefaults(deviceDir);

                string action = fileExists ? "Refreshed" : "Deployed";
                MozaLog.Debug(
                    $"[AZOM] {action} device definition: {deviceName} " +
                    $"(guid={guid}, telemetryLeds={expectedTelemetryCount}, rpm={rpmCount}, flags={hasFlagLeds}, " +
                    $"buttons={buttonCount}, knobs={knobCount}, brow={browSegmentSize}, pid={pid}, restart SimHub to pick up changes)");
                RemoveShadowingWheelDefinitions(deviceName, guid);
                return true;
            }
            catch (Exception ex)
            {
                MozaLog.Error($"[AZOM] Error deploying device definition '{deviceName}': {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Delete other MOZA definition folders carrying <paramref name="guid"/>. A
        /// model whose friendly name changed keeps its GUID, so the folder written
        /// under the old name (e.g. "MOZA GS" before bare "GS" became "MOZA GS V2 Pro")
        /// lingers with the same identity. SimHub keeps only the first definition per
        /// DeviceTypeID, in directory order, so that stale folder hides the current one.
        /// Device instances bind by DeviceTypeID, so existing ones move over with their
        /// settings. Returns true when something was removed (restart needed).
        /// </summary>
        private static bool RemoveShadowingWheelDefinitions(string canonicalDeviceName, string guid)
        {
            bool removed = false;
            string userDefsDir;
            string[] dirs;
            try
            {
                userDefsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DevicesDefinitions", "User");
                if (!Directory.Exists(userDefsDir))
                    return false;
                dirs = Directory.GetDirectories(userDefsDir);
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not scan for duplicate definitions of '{canonicalDeviceName}': {ex.Message}");
                return false;
            }

            foreach (var dir in dirs)
            {
                var name = Path.GetFileName(dir);
                if (string.Equals(name, canonicalDeviceName, StringComparison.OrdinalIgnoreCase))
                    continue;

                var jsonPath = Path.Combine(dir, "device.json");
                try
                {
                    if (!File.Exists(jsonPath))
                        continue;

                    var existing = JObject.Parse(File.ReadAllText(jsonPath));
                    if (!string.Equals(existing.SelectToken("DescriptorUniqueId")?.Value<string>(), guid,
                            StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!string.Equals(existing.SelectToken("DeviceDescription.BrandName")?.Value<string>(), "MOZA",
                            StringComparison.OrdinalIgnoreCase))
                        continue;

                    // device.json alone drops the duplicate; SimHub may hold thumbnail.png open.
                    File.Delete(jsonPath);
                    NoteChanged(guid);
                }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM] Could not remove duplicate definition '{name}' of '{canonicalDeviceName}': {ex.Message}");
                    continue;
                }

                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex)
                {
                    MozaLog.Debug($"[AZOM] Duplicate definition folder '{name}' kept a file back ({ex.Message})");
                }

                MozaLog.Info(
                    $"[AZOM] Removed '{name}' — same identity ({guid}) as '{canonicalDeviceName}' and hid it from SimHub; " +
                    "existing devices carry over; restart SimHub to pick it up");
                removed = true;
            }

            return removed;
        }

        /// <summary>
        /// Top up the sidecars (artwork, default LED effects) of definitions that
        /// are already on disk. <see cref="DeployForModel"/> only ever reaches the
        /// wheel that is currently attached, so definitions left behind by other
        /// wheels the user has owned would stay without them until that wheel is
        /// plugged back in. Called once at Init.
        ///
        /// Only writes into directories that already exist — it never creates a
        /// definition for a wheel the user has not actually had connected, and
        /// never rewrites device.json. Neither sidecar needs a restart (SimHub reads
        /// both lazily), so it reports nothing.
        /// </summary>
        public static void RefreshDeployedSidecars()
        {
            try
            {
                var userDefsDir = Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory, "DevicesDefinitions", "User");
                if (!Directory.Exists(userDefsDir))
                    return;

                // EnsureLedDefaults ignores folders that aren't a MOZA LED definition.
                foreach (var deviceDir in Directory.GetDirectories(userDefsDir))
                    EnsureLedDefaults(deviceDir);

                foreach (var (prefix, friendlyName, _) in WheelModelInfo.KnownModels)
                {
                    var deviceDir = Path.Combine(userDefsDir, WheelDeviceName(friendlyName));
                    if (File.Exists(Path.Combine(deviceDir, "device.json")))
                        EnsureThumbnail(deviceDir, prefix);
                }

                foreach (var (deviceDir, device) in NumberedWheelDefinitions(userDefsDir))
                    EnsureThumbnail(deviceDir, device.Prefix);

                foreach (var (prefix, friendlyName, _, _) in BaseModelInfo.KnownModels)
                {
                    var deviceDir = Path.Combine(userDefsDir, "MOZA " + friendlyName);
                    if (File.Exists(Path.Combine(deviceDir, "device.json")))
                        EnsureThumbnail(deviceDir, BaseThumbnailKey(prefix));
                }

                // Template-based definitions (the dashes) that ship art — keyed by
                // device name, not a firmware prefix.
                foreach (var (deviceName, thumbnailKey) in TemplateThumbnails)
                {
                    var deviceDir = Path.Combine(userDefsDir, deviceName);
                    if (File.Exists(Path.Combine(deviceDir, "device.json")))
                        EnsureThumbnail(deviceDir, thumbnailKey);
                }
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not refresh deployed device sidecars: {ex.Message}");
            }
        }

        /// <summary>
        /// Write the default LED profile (<see cref="LedDefaultProfiles"/>) as
        /// <c>defaults.json</c> beside device.json, generated from that device.json's
        /// own telemetry layout. SimHub's Device Builder loader reads it live, and
        /// only when the user adds the device (DevicesPluginSettings.AddNewDevice);
        /// existing devices never see it. Idempotent, never needs a restart. A MOZA
        /// definition with no telemetry LEDs (haptics-only base) loses a stale file;
        /// any other folder is left alone.
        /// </summary>
        private static void EnsureLedDefaults(string deviceDir)
        {
            try
            {
                var deviceJsonPath = Path.Combine(deviceDir, "device.json");
                if (!File.Exists(deviceJsonPath))
                    return;
                // Device 1's effects, copied for a device 2+ (CloneModelLedDefaults).
                if (File.Exists(Path.Combine(deviceDir, ClonedLedDefaultsMarker)))
                    return;

                var deviceJson = JObject.Parse(File.ReadAllText(deviceJsonPath));
                var id = deviceJson.SelectToken("DescriptorUniqueId")?.Value<string>() ?? "";
                if (LedDefaultProfiles.KindFor(id) == null)
                    return;

                var defaultsPath = Path.Combine(deviceDir, LedDefaultProfiles.DefaultsFileName);
                var profile = LedDefaultProfiles.BuildProfile(deviceJson);
                if (profile == null)
                {
                    if (File.Exists(defaultsPath))
                    {
                        File.Delete(defaultsPath);
                        MozaLog.Debug($"[AZOM] Removed default LED effects (no telemetry LEDs): {defaultsPath}");
                    }
                    return;
                }

                var json = LedDefaultProfiles.BuildDefaults(profile).ToString(Formatting.Indented);
                if (File.Exists(defaultsPath) && string.Equals(File.ReadAllText(defaultsPath), json, StringComparison.Ordinal))
                    return;

                AtomicFile.WriteAllText(defaultsPath, json);
                MozaLog.Debug($"[AZOM] Wrote default LED effects: {defaultsPath}");
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not write default LED effects in '{deviceDir}': {ex.Message}");
            }
        }

        /// <summary>
        /// Write the model's product render to <c>thumbnail.png</c> beside its
        /// device.json — SimHub renders the device-profile picture from that
        /// sidecar. No-op when no art ships for the model (most of them), or
        /// when the file already matches. Cosmetic only: it never throws into
        /// the deploy path and never flips the caller's "restart SimHub" result,
        /// since the picture appears on the next SimHub start regardless.
        /// </summary>
        private static void EnsureThumbnail(string deviceDir, string thumbnailKey)
        {
            try
            {
                var bytes = ReadThumbnail(thumbnailKey);
                if (bytes == null)
                    return;

                var thumbnailPath = Path.Combine(deviceDir, ThumbnailFileName);
                if (File.Exists(thumbnailPath) && BytesEqual(File.ReadAllBytes(thumbnailPath), bytes))
                    return;

                Directory.CreateDirectory(deviceDir);
                AtomicFile.WriteAllBytes(thumbnailPath, bytes);
                MozaLog.Debug($"[AZOM] Wrote device thumbnail for {thumbnailKey}: {thumbnailPath}");
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not write device thumbnail for '{thumbnailKey}': {ex.Message}");
            }
        }

        /// <summary>The embedded product render for <paramref name="thumbnailKey"/>, or null when none ships.</summary>
        internal static byte[]? ReadThumbnail(string? thumbnailKey)
        {
            if (string.IsNullOrEmpty(thumbnailKey))
                return null;

            var assembly = Assembly.GetExecutingAssembly();
            using (var stream = assembly.GetManifestResourceStream(ThumbnailResourcePrefix + thumbnailKey + ".png"))
            {
                if (stream == null)
                    return null;

                var bytes = new byte[stream.Length];
                int read = 0;
                while (read < bytes.Length)
                {
                    int n = stream.Read(bytes, read, bytes.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                return bytes;
            }
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                    return false;
            }
            return true;
        }

        private static string GenerateWheelDeviceJson(string guid, string productName, int rpmCount, bool hasFlagLeds, int buttonCount, int knobCount, int browSegmentSize, string pid)
        {
            var physItems = new JArray();

            // Telemetry LEDs: single contiguous sequence. When the wheel has flag LEDs
            // they are 3-on-each-side of the RPM strip, so SimHub sees (rpmCount + 6)
            // LEDs as one logical run: [flag 1..3][rpm 1..N][flag 4..6]. Skipped
            // for a button-only wheel (0 RPM LEDs) — no phantom RepeatCount=0 item.
            int telemetryCount = rpmCount + (hasFlagLeds ? 6 : 0);
            if (telemetryCount > 0)
            {
                physItems.Add(new JObject
                {
                    ["SourceRole"] = 1,
                    ["SourceIndex"] = 0,
                    ["RepeatCount"] = telemetryCount,
                    ["RepeatMode"] = 1
                });
                for (int i = 1; i < telemetryCount; i++)
                    physItems.Add(new JObject());
            }

            // Button LEDs: buttonCount slots. Gated on buttonCount > 0 — an
            // RPM-only wheel (ES, bare CS) must NOT emit a button header item, or
            // SimHub counts a phantom physical LED (e.g. 10 RPM → 11 total).
            if (buttonCount > 0)
            {
                physItems.Add(new JObject
                {
                    ["SourceRole"] = 2,
                    ["SourceIndex"] = 0,
                    ["RepeatCount"] = buttonCount,
                    ["RepeatMode"] = 1
                });
                for (int i = 1; i < buttonCount; i++)
                    physItems.Add(new JObject());
            }

            // Knob indicator LEDs (Extra/encoders channel): one per rotary knob
            if (knobCount > 0)
            {
                physItems.Add(new JObject
                {
                    ["SourceRole"] = 3,
                    ["SourceIndex"] = 0,
                    ["RepeatCount"] = knobCount,
                    ["RepeatMode"] = 1
                });
                for (int i = 1; i < knobCount; i++)
                    physItems.Add(new JObject());
            }

            var buttonItems = new JArray();
            for (int i = 0; i < buttonCount; i++)
            {
                buttonItems.Add(new JObject
                {
                    ["Left"] = 20,
                    ["Top"] = 20,
                    ["Width"] = 40
                });
            }

            var device = new JObject
            {
                ["DescriptorUniqueId"] = guid,
                ["SchemaVersion"] = GeneratedWheelSchemaVersion,
                ["MinimumSimHubVersion"] = "9.11.8",
                ["DeviceDescription"] = new JObject
                {
                    ["BrandName"] = "MOZA",
                    ["ProductName"] = productName
                },
                ["LedsFeature"] = new JObject
                {
                    // Individual-LEDs section is only meaningful when the wheel has
                    // addressable button and/or knob LEDs beyond the RPM strip. For
                    // RPM-only wheels (e.g. ES, bare CS) it adds a useless editor
                    // section, so disable it — matching the hand-authored old-proto
                    // template.
                    ["IsIndividualLedsSectionEnabled"] = buttonCount > 0 || knobCount > 0,
                    ["PhysicalLedsMappings"] = new JObject { ["Items"] = physItems },
                    ["LogicalTelemetryLeds"] = new JObject
                    {
                        ["LedCount"] = telemetryCount,
                        ["Segments"] = BuildTelemetrySegments(hasFlagLeds, browSegmentSize),
                        // Off for button-only wheels (no RPM/flag LEDs).
                        ["IsEnabled"] = telemetryCount > 0
                    },
                    ["LogicalButtonsSection"] = new JObject
                    {
                        ["IsButtonEditorEnabled"] = false,
                        ["Items"] = buttonItems,
                        // Disabled for RPM-only wheels so the "enable buttons
                        // backlight" section doesn't show with zero buttons.
                        ["IsEnabled"] = buttonCount > 0
                    },
                    ["LogicalExtraSection"] = knobCount > 0
                        ? new JObject
                        {
                            ["LedCount"] = knobCount,
                            ["TitleOverride"] = Strings.DeviceDef_KnobIndicators,
                            ["IsEnabled"] = true
                        }
                        : new JObject { ["IsEnabled"] = false },
                    ["IsEnabled"] = true
                },
                ["HardwareInterface"] = new JObject
                {
                    ["HardwareInterface"] = new JObject
                    {
                        ["TypeName"] = "LedsStandardHIDProtocol",
                        ["IsSerialNumberPickerEnabled"] = false,
                        ["HIDUsagePage"] = "0xFF00",
                        ["HIDUsage"] = "0x77",
                        ["HIDReportId"] = "0x68",
                        ["HIDReportSize"] = 64,
                        ["DeviceDetection"] = new JObject
                        {
                            ["Vid"] = "0x346E",
                            ["Pid"] = pid
                        }
                    }
                },
                ["IsLocked"] = true
            };

            return device.ToString(Newtonsoft.Json.Formatting.Indented);
        }

        /// <summary>
        /// Build a wheelbase device.json. <paramref name="ledCount"/> of 0 omits
        /// <c>LedsFeature</c> entirely (a base with no ambient strip), and
        /// <paramref name="withHaptics"/> false omits <c>HapticsFeature</c> —
        /// SimHub's own serializer omits a disabled feature block the same way
        /// (ShouldSerialize&lt;Feature&gt;), so an omitted block round-trips cleanly.
        ///
        /// HapticsFeature needs SimHub 9.12, so the minimum version moves with it.
        /// The fans/motors HID report ids are required by the schema but never
        /// reach the wire: the plugin swaps the composite's connection manager for
        /// its own before any HID write happens (see MozaBaseHapticsBridge).
        /// </summary>
        private static string GenerateBaseDeviceJson(string guid, string productName, int ledCount, bool withHaptics, string pid)
        {
            var device = new JObject
            {
                ["DescriptorUniqueId"] = guid,
                ["SchemaVersion"] = GeneratedBaseSchemaVersion,
                ["MinimumSimHubVersion"] = withHaptics ? "9.12.0" : "9.11.8",
                ["DeviceDescription"] = new JObject
                {
                    ["BrandName"] = "MOZA",
                    ["ProductName"] = productName
                }
            };

            if (ledCount > 0)
            {
                // The two ambient strips are one contiguous logical run, so a single
                // physical mapping of RepeatCount = total, padded with one empty
                // placeholder per remaining LED.
                var physItems = new JArray
                {
                    new JObject
                    {
                        ["SourceRole"] = 1,
                        ["SourceIndex"] = 0,
                        ["RepeatCount"] = ledCount,
                        ["RepeatMode"] = 1
                    }
                };
                for (int i = 1; i < ledCount; i++)
                    physItems.Add(new JObject());

                device["LedsFeature"] = new JObject
                {
                    ["IsIndividualLedsSectionEnabled"] = false,
                    ["PhysicalLedsMappings"] = new JObject { ["Items"] = physItems },
                    ["LogicalTelemetryLeds"] = new JObject
                    {
                        ["LedCount"] = ledCount,
                        ["Segments"] = new JArray(),
                        ["IsEnabled"] = true
                    },
                    ["IsEnabled"] = true
                };
            }

            if (withHaptics)
            {
                device["HapticsFeature"] = new JObject
                {
                    ["MotorsCount"] = BaseLfeMotorCount,
                    ["HasFrequency"] = true,
                    ["MinimumFrequency"] = BaseLfeMinFrequency,
                    ["MaximumFrequency"] = BaseLfeMaxFrequency,
                    ["IsEnabled"] = true
                };
            }

            var hardware = new JObject
            {
                ["TypeName"] = "LedsStandardHIDProtocol",
                ["IsSerialNumberPickerEnabled"] = false,
                ["HIDUsagePage"] = "0xFF00",
                ["HIDUsage"] = "0x77",
                ["HIDReportId"] = "0x68",
                ["HIDReportSize"] = 64,
                ["DeviceDetection"] = new JObject
                {
                    ["Vid"] = "0x346E",
                    ["Pid"] = pid
                }
            };
            if (withHaptics)
            {
                hardware["HIDFansReportId"] = HidFansReportId;
                hardware["HIDMotorsReportId"] = HidMotorsReportId;
            }

            device["HardwareInterface"] = new JObject { ["HardwareInterface"] = hardware };
            device["IsLocked"] = true;

            return device.ToString(Newtonsoft.Json.Formatting.Indented);
        }

        // SimHub interprets a single Segments entry of Size N as a 3-LED brow
        // region carved from the LogicalTelemetryLeds strip. Both the legacy
        // hasFlagLeds path (extra 6 LEDs total, 3 per side) and the in-band
        // brow path (segment carved from the existing strip) use the same
        // single-entry representation; they only differ in whether the LED
        // count includes the segment. Brow size wins when both are present.
        private static JArray BuildTelemetrySegments(bool hasFlagLeds, int browSegmentSize)
        {
            int size = browSegmentSize > 0 ? browSegmentSize : (hasFlagLeds ? 3 : 0);
            if (size <= 0)
                return new JArray();
            return new JArray(new JObject { ["Size"] = size });
        }

        private static bool DeployFromResource(string deviceName, string resourceName, string? discoveredPid, string expectedDescriptorId,
            bool force = false, string? thumbnailKey = null)
        {
            try
            {
                var simHubDir = AppDomain.CurrentDomain.BaseDirectory;
                var userDefsDir = Path.Combine(simHubDir, "DevicesDefinitions", "User");
                var deviceDir = Path.Combine(userDefsDir, deviceName);
                var deviceJsonPath = Path.Combine(deviceDir, "device.json");

                bool fileExists = File.Exists(deviceJsonPath);

                if (fileExists && !force)
                {
                    bool stale;

                    // Template content version. A bump here forces a rewrite of an
                    // already-deployed definition whose GUID/PID/ProductName are
                    // unchanged but whose body changed (e.g. CM2 SchemaVersion 1→2
                    // dropping the individual-LEDs section and 10/6 LED layout).
                    int templateSchema = ReadResourceSchemaVersion(resourceName);

                    // Compare existing PID + DescriptorUniqueId against expected.
                    // PID mismatch covers user moving between hardware variants;
                    // DescriptorUniqueId mismatch covers the plugin shipping a new
                    // template for the same PID under a different GUID.
                    try
                    {
                        var existing = JObject.Parse(File.ReadAllText(deviceJsonPath));
                        string? existingPid = existing
                            .SelectToken("HardwareInterface.HardwareInterface.DeviceDetection.Pid")
                            ?.Value<string>();
                        string? existingDescriptorId = existing
                            .SelectToken("DescriptorUniqueId")
                            ?.Value<string>();
                        string expectedPid = discoveredPid ?? FallbackPid;
                        // PID compared by value: SimHub normalises the hex on its own
                        // round-trip ("0x0000" -> "0x00"), and a textual compare would
                        // judge an untouched file stale on every boot.
                        stale =
                            !PidEquals(existingPid, expectedPid)
                            || !string.Equals(existingDescriptorId, expectedDescriptorId, StringComparison.OrdinalIgnoreCase);

                        // CM-dash guard: a user-renamed JSON (ProductName changed
                        // from the shipped "CM2 Racing Dash" / "CM1 Racing Dash")
                        // signals manual intervention; rewrite to the shipped
                        // template.
                        string? expectedProduct =
                            string.Equals(deviceName, DashCm2DeviceName, StringComparison.Ordinal) ? DashCm2ProductName
                            : string.Equals(deviceName, DashCm1DeviceName, StringComparison.Ordinal) ? DashCm1ProductName
                            : null;
                        if (!stale && expectedProduct != null)
                        {
                            string? productName = existing
                                .SelectToken("DeviceDescription.ProductName")
                                ?.Value<string>();
                            if (!string.Equals(productName, expectedProduct, StringComparison.Ordinal))
                                stale = true;
                        }

                        // Content-version guard: a newer template SchemaVersion than
                        // the deployed file means the shipped definition body changed
                        // without a GUID/PID/ProductName change. Missing field = 0.
                        if (!stale)
                        {
                            int existingSchema = existing.SelectToken("SchemaVersion")?.Value<int>() ?? 0;
                            if (existingSchema < templateSchema)
                                stale = true;
                        }
                    }
                    catch (Exception parseEx)
                    {
                        MozaLog.Warn(
                            $"[AZOM] Could not parse existing device.json for '{deviceName}', rewriting: {parseEx.Message}");
                        stale = true;
                    }

                    if (!stale)
                    {
                        // Definition is current; the artwork or default LED
                        // effects may still be missing (added by a plugin update,
                        // or user-deleted).
                        if (thumbnailKey != null)
                            EnsureThumbnail(deviceDir, thumbnailKey);
                        EnsureLedDefaults(deviceDir);
                        return false;
                    }
                }

                var assembly = Assembly.GetExecutingAssembly();
                using (var stream = assembly.GetManifestResourceStream(resourceName))
                {
                    if (stream == null)
                    {
                        MozaLog.Warn($"[AZOM] Embedded resource not found: {resourceName}");
                        return false;
                    }

                    Directory.CreateDirectory(deviceDir);

                    // Read the template JSON and patch the PID if we discovered one
                    string json;
                    using (var reader = new StreamReader(stream))
                    {
                        json = reader.ReadToEnd();
                    }

                    if (discoveredPid != null)
                    {
                        json = json.Replace("__DETECT_PID__", discoveredPid);
                        MozaLog.Debug($"[AZOM] Patched device PID to {discoveredPid} for {deviceName}");
                    }
                    else
                    {
                        json = json.Replace("__DETECT_PID__", FallbackPid);
                        MozaLog.Debug($"[AZOM] No PID discovered, using fallback {FallbackPid} for {deviceName}");
                    }

                    AtomicFile.WriteAllText(deviceJsonPath, json);
                    NoteChanged(expectedDescriptorId);
                }

                if (thumbnailKey != null)
                    EnsureThumbnail(deviceDir, thumbnailKey);
                EnsureLedDefaults(deviceDir);

                string action = fileExists ? "Refreshed" : "Deployed";
                MozaLog.Info($"[AZOM] {action} device definition: {deviceName} (restart SimHub to add it)");
                return true;
            }
            catch (Exception ex)
            {
                MozaLog.Error($"[AZOM] Error deploying device definition '{deviceName}': {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Read the <c>SchemaVersion</c> of an embedded device-definition template.
        /// Defaults to 1 if the resource is missing/unparseable so a deployed file
        /// with no SchemaVersion (treated as 0) still refreshes once.
        /// </summary>
        private static int ReadResourceSchemaVersion(string resourceName)
        {
            try
            {
                var assembly = Assembly.GetExecutingAssembly();
                using (var stream = assembly.GetManifestResourceStream(resourceName))
                {
                    if (stream == null) return 1;
                    using (var reader = new StreamReader(stream))
                    {
                        var template = JObject.Parse(reader.ReadToEnd());
                        return template.SelectToken("SchemaVersion")?.Value<int>() ?? 1;
                    }
                }
            }
            catch
            {
                return 1;
            }
        }
    }
}
