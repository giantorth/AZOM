using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;

namespace Azom.Devices
{
    internal static class MozaDeviceConstants
    {
        /// <summary>
        /// DescriptorUniqueId GUIDs for the MOZA device definitions.
        /// These are permanent — changing them orphans existing user device instances.
        /// Wheels (per model and device number) and wheelbases (per model) are keyed
        /// through the registry below; only the fixed-identity devices are constants here.
        /// </summary>
        public const string DashCm2Guid       = "6a2d9b0f-8b1e-4d32-9c18-1f5ec8a81025";
        // CM1 base-bridged dash (group-0x35, dev 0x14). Its own identity so it
        // never collides with the CM2 — a user may run a CM1 AND a CM2 at once,
        // so the two are independent, not mutually exclusive.
        public const string DashCm1Guid       = "86f772c3-0cab-4f1b-baa8-39eb178420f9";
        public const string WheelGenericGuid  = "ed153fcb-774d-4cea-97db-5f7096cd1099";
        public const string WheelOldProtoGuid = "5e70f006-ba71-4987-9e88-840d650b12ef";
        // LEGACY shared "MOZA Wheel Base" identity, from before wheelbases got
        // per-model definitions. Still matched by IsBaseDevice so an instance a
        // user added under the old definition keeps routing to the base extension
        // until they re-add the model-named device.
        public const string BaseAmbientGuid   = "b8361c60-1bbd-4497-8cb4-af5df7db7251";
        // S12 pedal vibration — one device per motor port, so each pedal keeps its
        // own ShakeIt profile and channel list. Permanent once shipped: changing
        // one orphans every effect a user assigned to that pedal.
        public const string PedalHapticsThrottleGuid = "554167b0-3c2f-41d8-8e8e-6c3716b9459f";
        public const string PedalHapticsBrakeGuid    = "5a050757-d2bb-498d-8077-22604ce8fff2";
        public const string PedalHapticsClutchGuid   = "779ea51c-b3b3-4977-a4c0-fd8df610cd41";
        // S12 pedal vibration as one device, one channel per pedal. Coexists with
        // the per-pedal devices; the PedalHapticsCombinedDevice setting picks which drives.
        public const string PedalHapticsCombinedGuid = "ceec288f-d739-4891-b0a3-aadc0dbd4ef1";
        // mBooster pedals ShakeIt device, one channel per pedal role. Permanent once
        // shipped: changing it orphans the user's ShakeIt profile.
        public const string MBoosterShakeItGuid = "5badc96c-de60-4fdf-8070-bba8088ff3dc";
        // FCS farming panel: six button LEDs. Also the FCS device-profile page GUID.
        public const string FcsGuid = "ef182ec0-0a1b-4435-a533-e4eadd7b323d";

        /// <summary>
        /// Registry key namespace for wheelbase models. Base tokens ("R16") and
        /// wheel model prefixes live in one GUID registry, so bases are stored
        /// under "base:R16" — otherwise a base could collide with a wheel prefix
        /// and GetWheelModelPrefix would hand a base GUID to the wheel extension.
        /// </summary>
        private const string BaseKeyPrefix = "base:";

        /// <summary>
        /// Registry key namespace for wheel device numbers ≥ 2: "wheel#2:W17" is the
        /// second W17 device. Its GUID is the UUID v5 of the key, so it is permanent
        /// once shipped. Device 1 is the model's own key.
        /// </summary>
        private const string WheelDeviceKeyPrefix = "wheel#";

        /// <summary>Marker prefix returned by GetWheelModelPrefix for old-protocol devices.</summary>
        public const string OldProtocolMarker = "__old__";

        /// <summary>
        /// Fallback RPM LED count used pre-detection (before the wheel model name
        /// is known). Known-model code paths should prefer <see cref="WheelModelInfo.RpmLedCount"/>.
        /// </summary>
        public const int RpmLedCount = 10;
        public const int ButtonLedCount = 14;
        public const int FlagLedCount = 6;

        /// <summary>
        /// Backward-compatible GUIDs for wheel models that had static device templates.
        /// These must never change — existing users have device instances keyed by these GUIDs.
        /// </summary>
        private static readonly Dictionary<string, string> BackwardCompatGuids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "GS V2P",  "68b2eb89-043e-4e29-be9c-4045c9636124" },
            { "CS V2.1", "cd485bdb-934d-4d06-8224-d24fb1f82bd7" },
            { "W17",     "503269ba-fc50-44d4-9844-8800da5f9f10" },  // CS Pro (firmware reports "W17", was "CSP")
            { "W18",     "14c84064-a968-43b9-ab92-a02f512632ce" },  // KS Pro (firmware reports "W18")
            { "W13",     "c4f0cf35-e68c-4756-a04a-b2f8b5d6dbf3" },  // FSR V2 (firmware reports "W13", was "FSR2")
            // Lamborghini Revuelto (firmware "W11"). Pinned to the value the UUID-v5
            // prefix logic already produces for "W11", so the GUID stays fixed.
            { "W11",     "0a3da9a2-d091-5e2a-bc39-6b0915ad1f9b" },
            // ES entry wheel (firmware reports "ES", read from module id 0x18).
            // Pinned so the ES device GUID is stable regardless of the UUID-v5
            // prefix logic. ES wheels had no model-specific template before; this
            // is their first dedicated GUID (they previously used WheelOldProtoGuid).
            { "ES",      "4f76a688-a602-47d7-b629-881204a051be" },
        };

        /// <summary>
        /// Fixed namespace UUID for generating deterministic wheel device GUIDs via UUID v5.
        /// Arbitrary but permanent — changing it would orphan any devices generated with it.
        /// </summary>
        private static readonly Guid WheelGuidNamespace =
            new Guid("a1b2c3d4-e5f6-4789-abcd-ef0123456789");

        // UUID v5 namespace for default LED profile ids (stable, so defaults.json
        // only changes when its content does).
        private static readonly Guid LedDefaultsNamespace =
            new Guid("3f6c2a8e-9d41-4b7a-8e25-6a1d0c7f4b93");

        /// <summary>
        /// Runtime registry mapping GUID → key (wheel model prefix, numbered wheel
        /// device key, or base: key). Populated at startup from backward-compat map +
        /// UUID v5 generation for all known models + persistent file.
        /// </summary>
        private static readonly Dictionary<string, string> GuidToPrefix =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Reverse map: model prefix → GUID. Populated alongside GuidToPrefix.
        /// </summary>
        private static readonly Dictionary<string, string> PrefixToGuid =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static volatile bool _registryInitialized;
        private static readonly object _registryLock = new object();
        private static string? _registryPath;

        // Save serialization. The registry lock guards only the in-memory dicts;
        // file I/O is pushed outside that lock so LED writes and hot-swap detection
        // (which also take _registryLock indirectly via Resolve/Get calls) aren't
        // blocked behind a synchronous disk write. _pendingSaveSnapshot holds the
        // latest snapshot any caller wants persisted; _saveLock serializes the
        // actual writer so two threads never interleave temp-file+rename steps.
        private static readonly object _saveLock = new object();
        private static Dictionary<string, string>? _pendingSaveSnapshot;

        /// <summary>
        /// Initialize the GUID registry. Idempotent; every lookup below calls it, because
        /// SimHub can start its Devices plugin (extension filter + extension Init) before
        /// ours. Populates the lookup tables from backward-compat GUIDs,
        /// UUID v5 generation for all WheelModelInfo.KnownModels,
        /// and any previously saved dynamic mappings from disk.
        /// </summary>
        public static void InitializeRegistry()
        {
            lock (_registryLock)
            {
                if (_registryInitialized) return;
                _registryInitialized = true;

                _registryPath = Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory,
                    "DevicesDefinitions", "User", "moza-wheel-guids.json");

                // 1. Load persistent registry (may contain unknown-model GUIDs from prior runs)
                LoadRegistryFile();

                // 2. Register backward-compat GUIDs (overwrite any stale file entries)
                foreach (var kvp in BackwardCompatGuids)
                    Register(kvp.Key, kvp.Value);

                // 3. Register UUID v5 GUIDs for known models that don't have backward-compat GUIDs
                foreach (var (prefix, _, _) in WheelModelInfo.KnownModels)
                {
                    if (!PrefixToGuid.ContainsKey(prefix))
                        Register(prefix, GenerateUuidV5(prefix));
                }

                // 4. Same for wheelbase models, under the base: key namespace.
                foreach (var (prefix, _, _, _) in BaseModelInfo.KnownModels)
                {
                    var key = BaseKeyPrefix + prefix;
                    if (!PrefixToGuid.ContainsKey(key))
                        Register(key, GenerateUuidV5(key));
                }
            }
        }

        /// <summary>
        /// Get or create the device GUID for a wheel model prefix.
        /// For backward-compat models, returns the existing GUID.
        /// For new models, generates a deterministic UUID v5 and registers it.
        /// </summary>
        public static string ResolveWheelGuid(string modelPrefix)
        {
            EnsureRegistry();
            string guid;
            Dictionary<string, string> snapshot;
            lock (_registryLock)
            {
                if (PrefixToGuid.TryGetValue(modelPrefix, out var existing))
                    return existing;

                // New model — generate, register, and snapshot the current map
                // while still holding the lock so the snapshot is internally consistent.
                guid = GenerateUuidV5(modelPrefix);
                Register(modelPrefix, guid);
                snapshot = new Dictionary<string, string>(PrefixToGuid, StringComparer.OrdinalIgnoreCase);
            }

            // Disk write happens outside the registry lock to avoid blocking LED
            // writes / hot-swap detection behind a synchronous WriteAllText+Move.
            EnqueueRegistrySave(snapshot);
            return guid;
        }

        /// <summary>Device GUID for device <paramref name="deviceNumber"/> of a wheel model;
        /// device 1 is <see cref="ResolveWheelGuid(string)"/>.</summary>
        public static string ResolveWheelGuid(string modelPrefix, int deviceNumber) =>
            ResolveWheelGuid(deviceNumber > WheelDeviceRef.ModelDevice
                ? WheelDeviceKey(modelPrefix, deviceNumber)
                : modelPrefix);

        /// <summary>The GUID <see cref="ResolveWheelGuid(string, int)"/> registers for a
        /// device number ≥ 2, without touching the registry.</summary>
        internal static string NumberedWheelGuid(string modelPrefix, int deviceNumber) =>
            GenerateUuidV5(WheelDeviceKey(modelPrefix, deviceNumber));

        private static string WheelDeviceKey(string modelPrefix, int deviceNumber) =>
            WheelDeviceKeyPrefix + deviceNumber.ToString(CultureInfo.InvariantCulture) + ":" + modelPrefix;

        // A registry key's model prefix and device number. Anything that isn't a
        // well-formed numbered key is a model prefix as-is.
        private static void SplitWheelKey(string key, out string modelPrefix, out int deviceNumber)
        {
            modelPrefix = key;
            deviceNumber = WheelDeviceRef.ModelDevice;
            if (!key.StartsWith(WheelDeviceKeyPrefix, StringComparison.Ordinal)) return;
            int start = WheelDeviceKeyPrefix.Length;
            int colon = key.IndexOf(':', start);
            if (colon <= start || colon == key.Length - 1) return;
            var digits = key.Substring(start, colon - start);
            if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int n)
                || n <= WheelDeviceRef.ModelDevice
                || digits != n.ToString(CultureInfo.InvariantCulture))
                return;
            modelPrefix = key.Substring(colon + 1);
            deviceNumber = n;
        }

        /// <summary>
        /// Publish a snapshot to be persisted, then either run the writer (if no
        /// other thread is currently writing) or hand off to whoever holds the
        /// writer slot. The in-flight writer re-checks <see cref="_pendingSaveSnapshot"/>
        /// after each write, so a later, fresher snapshot always wins — and we
        /// never queue more than one follow-up write regardless of caller volume.
        /// </summary>
        private static void EnqueueRegistrySave(Dictionary<string, string> snapshot)
        {
            // Publish the latest snapshot first. Any in-flight writer will pick
            // this up on its post-write check; that's why we don't need to queue.
            Volatile.Write(ref _pendingSaveSnapshot, snapshot);

            // Try to become the writer. If another thread already holds the slot,
            // it will observe our published snapshot and write it for us.
            if (!Monitor.TryEnter(_saveLock))
                return;

            try
            {
                while (true)
                {
                    var pending = Interlocked.Exchange(ref _pendingSaveSnapshot, null);
                    if (pending == null) return;
                    WriteRegistrySnapshot(pending);
                }
            }
            finally
            {
                Monitor.Exit(_saveLock);
            }
        }

        /// <summary>
        /// Resolve the expected wheel model prefix from a SimHub DeviceTypeID, for
        /// every device number of the model.
        /// Returns null if the DeviceTypeID is not a known wheel device.
        /// Returns empty string for the generic new-protocol fallback.
        /// Returns a model prefix (e.g. "CSP") for model-specific devices.
        /// Returns <see cref="OldProtocolMarker"/> for old-protocol devices.
        /// </summary>
        public static string? GetWheelModelPrefix(string deviceTypeId) =>
            TryResolveWheelDevice(deviceTypeId, out var prefix, out _, out _) ? prefix : null;

        /// <summary>
        /// The wheel device a SimHub DeviceTypeID belongs to: its model prefix (as
        /// <see cref="GetWheelModelPrefix"/>), device number and current DescriptorUniqueId.
        /// </summary>
        internal static bool TryResolveWheelDevice(string? deviceTypeId,
            out string modelPrefix, out int deviceNumber, out string guid)
        {
            modelPrefix = "";
            deviceNumber = WheelDeviceRef.ModelDevice;
            guid = "";
            if (string.IsNullOrEmpty(deviceTypeId))
                return false;

            // Generic new-protocol fallback
            if (Matches(deviceTypeId!, WheelGenericGuid))
            {
                guid = WheelGenericGuid;
                return true;
            }

            // Old-protocol device
            if (Matches(deviceTypeId!, WheelOldProtoGuid))
            {
                modelPrefix = OldProtocolMarker;
                guid = WheelOldProtoGuid;
                return true;
            }

            EnsureRegistry();

            // Dynamic registry lookup (covers backward-compat + UUID v5 + unknown
            // models). Locked because ResolveWheelGuid can mutate GuidToPrefix
            // from another thread; _registryLock is reentrant-safe here.
            lock (_registryLock)
            {
                foreach (var kvp in GuidToPrefix)
                {
                    // Wheelbase entries share this registry; they are not wheels.
                    if (kvp.Value.StartsWith(BaseKeyPrefix, StringComparison.Ordinal))
                        continue;
                    if (Matches(deviceTypeId!, kvp.Key))
                    {
                        SplitWheelKey(kvp.Value, out modelPrefix, out deviceNumber);
                        // The key's current GUID, as ResolveWheelGuid returns it: a stale
                        // file entry can still map an older GUID to the same key.
                        guid = PrefixToGuid.TryGetValue(kvp.Value, out var current) ? current : kvp.Key;
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Get or create the device GUID for a wheelbase model token (e.g. "R16").
        /// </summary>
        public static string ResolveBaseGuid(string baseModelPrefix) =>
            ResolveWheelGuid(BaseKeyPrefix + baseModelPrefix);

        /// <summary>
        /// Resolve the wheelbase model token from a SimHub DeviceTypeID, or null
        /// when the id is not a per-model base device. The legacy shared identity
        /// resolves to an empty string — a base device, but of unknown model.
        /// </summary>
        public static string? GetBaseModelPrefix(string deviceTypeId)
        {
            if (string.IsNullOrEmpty(deviceTypeId))
                return null;

            if (Matches(deviceTypeId, BaseAmbientGuid))
                return "";

            EnsureRegistry();

            lock (_registryLock)
            {
                foreach (var kvp in GuidToPrefix)
                {
                    if (!kvp.Value.StartsWith(BaseKeyPrefix, StringComparison.Ordinal))
                        continue;
                    if (Matches(deviceTypeId, kvp.Key))
                        return kvp.Value.Substring(BaseKeyPrefix.Length);
                }
            }

            return null;
        }

        /// <summary>Display identities a bridged CM2 answers the group-0x43 model probe
        /// with (docs/protocol/devices/dash-0x14.md). Positive CM2 evidence for the
        /// CM1 discriminator.</summary>
        /// <summary>The CM2's display sub-device model name, which is also its
        /// dashboard <c>productType</c>.</summary>
        internal const string Cm2DisplayModel = "S09 Display";
        private static readonly string[] Cm2DisplayModels = { Cm2DisplayModel };

        public static bool IsCm2DisplayModel(string? displayModelName)
        {
            if (string.IsNullOrEmpty(displayModelName)) return false;
            string name = displayModelName!.Trim();
            foreach (var m in Cm2DisplayModels)
                if (string.Equals(name, m, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Returns true if the DeviceTypeID is a known dashboard device (standalone CM2 or base-bridged CM1).</summary>
        public static bool IsDashDevice(string deviceTypeId) =>
            IsDashCm2Device(deviceTypeId) || IsDashCm1Device(deviceTypeId);

        public static bool IsDashCm2Device(string deviceTypeId) =>
            !string.IsNullOrEmpty(deviceTypeId) && Matches(deviceTypeId, DashCm2Guid);

        public static bool IsDashCm1Device(string deviceTypeId) =>
            !string.IsNullOrEmpty(deviceTypeId) && Matches(deviceTypeId, DashCm1Guid);

        /// <summary>Returns true if the DeviceTypeID is a wheelbase device — either a
        /// per-model definition or the legacy shared "MOZA Wheel Base" identity.</summary>
        public static bool IsBaseDevice(string deviceTypeId) => GetBaseModelPrefix(deviceTypeId) != null;

        /// <summary>
        /// Pedal id for a pedal-haptics DeviceTypeID, or 0 when it is not one.
        /// The extension reads its pedal from here — the three devices are
        /// identical apart from which motor port they drive.
        /// </summary>
        public static byte PedalHapticsPedalFor(string deviceTypeId)
        {
            if (string.IsNullOrEmpty(deviceTypeId)) return 0;
            if (Matches(deviceTypeId, PedalHapticsThrottleGuid)) return 1;
            if (Matches(deviceTypeId, PedalHapticsBrakeGuid)) return 2;
            if (Matches(deviceTypeId, PedalHapticsClutchGuid)) return 3;
            return 0;
        }

        /// <summary>Returns true if the DeviceTypeID is the all-pedals pedal-haptics device.</summary>
        public static bool IsPedalHapticsCombinedDevice(string deviceTypeId) =>
            !string.IsNullOrEmpty(deviceTypeId) && Matches(deviceTypeId, PedalHapticsCombinedGuid);

        /// <summary>Returns true if the DeviceTypeID is one of the pedal-haptics devices, per-pedal or combined.</summary>
        public static bool IsPedalHapticsDevice(string deviceTypeId) =>
            PedalHapticsPedalFor(deviceTypeId) != 0 || IsPedalHapticsCombinedDevice(deviceTypeId);

        /// <summary>Returns true if the DeviceTypeID is the mBooster ShakeIt device.</summary>
        public static bool IsMBoosterShakeItDevice(string deviceTypeId) =>
            !string.IsNullOrEmpty(deviceTypeId) && Matches(deviceTypeId, MBoosterShakeItGuid);

        public static bool IsFcsDevice(string deviceTypeId) =>
            !string.IsNullOrEmpty(deviceTypeId) && Matches(deviceTypeId, FcsGuid);

        /// <summary>True for every DeviceTypeID the extension filter attaches an AZOM extension to.</summary>
        public static bool IsMozaDevice(string deviceTypeId) =>
            GetWheelModelPrefix(deviceTypeId) != null
            || IsDashDevice(deviceTypeId)
            || IsPedalHapticsDevice(deviceTypeId)
            || IsMBoosterShakeItDevice(deviceTypeId)
            || IsBaseDevice(deviceTypeId)
            || IsFcsDevice(deviceTypeId);

        /// <summary>Deterministic id of the default LED profile shipped for a device definition.</summary>
        public static Guid LedDefaultsProfileId(string descriptorId) =>
            new Guid(GenerateUuidV5(LedDefaultsNamespace, descriptorId.Trim().ToLowerInvariant()));

        /// <summary>Check if deviceTypeId matches an id exactly or as a prefix (for _UserProject/_Embedded suffixes).</summary>
        private static bool Matches(string deviceTypeId, string id) =>
            deviceTypeId.Equals(id, StringComparison.OrdinalIgnoreCase)
            || deviceTypeId.StartsWith(id + "_", StringComparison.OrdinalIgnoreCase);

        // Lookups read the dicts under _registryLock, which InitializeRegistry holds while
        // populating, so a reader that sees the flag early still waits for the fill.
        private static void EnsureRegistry()
        {
            if (!_registryInitialized)
                InitializeRegistry();
        }

        private static void Register(string prefix, string guid)
        {
            GuidToPrefix[guid] = prefix;
            PrefixToGuid[prefix] = guid;
        }

        /// <summary>
        /// Generate a deterministic UUID v5 from a model prefix string.
        /// </summary>
        private static string GenerateUuidV5(string modelPrefix) =>
            GenerateUuidV5(WheelGuidNamespace, modelPrefix);

        private static string GenerateUuidV5(Guid ns, string name)
        {
            byte[] namespaceBytes = ns.ToByteArray();
            // Convert .NET GUID (mixed-endian) to big-endian for RFC 4122 hashing
            SwapGuidEndian(namespaceBytes);

            byte[] nameBytes = Encoding.UTF8.GetBytes(name);

            byte[] hash;
            using (var sha1 = SHA1.Create())
            {
                sha1.TransformBlock(namespaceBytes, 0, namespaceBytes.Length, null, 0);
                sha1.TransformFinalBlock(nameBytes, 0, nameBytes.Length);
                hash = sha1.Hash;
            }

            // Take first 16 bytes, set version (5) and variant (RFC 4122)
            byte[] guidBytes = new byte[16];
            Array.Copy(hash, guidBytes, 16);
            guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x50); // Version 5
            guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80); // Variant 10xx

            // Convert back to .NET mixed-endian
            SwapGuidEndian(guidBytes);

            return new Guid(guidBytes).ToString();
        }

        /// <summary>
        /// Swap between .NET's mixed-endian GUID layout and big-endian RFC 4122 layout.
        /// .NET stores Data1 (4 bytes), Data2 (2 bytes), Data3 (2 bytes) as little-endian;
        /// RFC 4122 uses network byte order (big-endian) throughout.
        /// </summary>
        private static void SwapGuidEndian(byte[] bytes)
        {
            byte tmp;
            tmp = bytes[0]; bytes[0] = bytes[3]; bytes[3] = tmp;
            tmp = bytes[1]; bytes[1] = bytes[2]; bytes[2] = tmp;
            tmp = bytes[4]; bytes[4] = bytes[5]; bytes[5] = tmp;
            tmp = bytes[6]; bytes[6] = bytes[7]; bytes[7] = tmp;
        }

        private static void LoadRegistryFile()
        {
            try
            {
                if (_registryPath != null && File.Exists(_registryPath))
                {
                    var json = File.ReadAllText(_registryPath);
                    var map = JsonConvert.DeserializeObject<Dictionary<string, string>>(json);
                    if (map != null)
                    {
                        foreach (var kvp in map)
                            Register(kvp.Key, kvp.Value);
                    }
                }
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not load wheel GUID registry: {ex.Message}");
            }
        }

        /// <summary>
        /// Persist the given snapshot to disk. Caller must hold <see cref="_saveLock"/>
        /// (via <see cref="EnqueueRegistrySave"/>) to guarantee no other thread is
        /// running the temp-file+rename sequence concurrently.
        /// </summary>
        private static void WriteRegistrySnapshot(Dictionary<string, string> snapshot)
        {
            try
            {
                if (_registryPath == null) return;

                var dir = Path.GetDirectoryName(_registryPath);
                if (dir != null)
                    Directory.CreateDirectory(dir);

                var json = JsonConvert.SerializeObject(snapshot, Formatting.Indented);
                AtomicFile.WriteAllText(_registryPath, json);
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not save wheel GUID registry: {ex.Message}");
            }
        }
    }
}
