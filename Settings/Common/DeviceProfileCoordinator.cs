using System;
using System.Collections.Generic;
using System.Windows;
using Azom.Devices;

namespace Azom.Settings
{
    /// <summary>
    /// Runtime side of the per-device profile stores (<see cref="DeviceProfileRegistry"/>):
    /// wires each store into SimHub's profile system, resolves the connected device's
    /// active profile, seeds a store the first time a device is seen, and applies a
    /// device's profile when its selection changes (manual pick or game switch).
    /// </summary>
    internal sealed class DeviceProfileCoordinator
    {
        private readonly AzomPlugin _plugin;
        private readonly ProfileCoordinator _profiles;
        private readonly object _lock = new object();

        // Store instance → its ActiveProfileChanged handler, for detach.
        private readonly Dictionary<object, Action> _detachers = new Dictionary<object, Action>();
        // Late seeds queued to the UI thread, so a burst of lookups queues one each.
        private readonly HashSet<(DeviceProfileKind, Guid)> _pendingSeeds = new HashSet<(DeviceProfileKind, Guid)>();

        // The base page the connected base resolved to last. BaseModelName is blanked
        // on every rim swap / transient reconnect while the base itself stays put.
        private Guid? _lastBasePageGuid;

        internal DeviceProfileCoordinator(AzomPlugin plugin, ProfileCoordinator profiles)
        {
            _plugin = plugin;
            _profiles = profiles;
        }

        private DeviceProfileRegistry Registry
        {
            get
            {
                var s = _plugin.Settings;
                return s.DeviceProfiles ??= new DeviceProfileRegistry();
            }
        }

        /// <summary>Raised (on the thread that changed it) when any device store's
        /// active profile changes, or a store is created. Pages re-render on it.</summary>
        internal event EventHandler? DeviceProfilesChanged;

        // ===== Lifecycle =====

        /// <summary>Wire every persisted store. Call from InitProfileSystem, before the
        /// initial apply, on the thread that deserialized the settings.</summary>
        internal void InitAll()
        {
            var reg = Registry;
            foreach (var kv in reg.Wheels) Wire(DeviceProfileKind.Wheel, kv.Key, kv.Value);
            foreach (var kv in reg.Bases) Wire(DeviceProfileKind.Base, kv.Key, kv.Value);
            foreach (var kv in reg.Dashes) Wire(DeviceProfileKind.Dash, kv.Key, kv.Value);
            if (reg.Fcs != null)
                foreach (var kv in reg.Fcs) Wire(DeviceProfileKind.Fcs, kv.Key, kv.Value);
            if (reg.MBoosters != null)
                foreach (var kv in reg.MBoosters) Wire(DeviceProfileKind.MBooster, kv.Key, kv.Value);
        }

        /// <summary>Detach every store subscription (teardown / ClearSettings).</summary>
        internal void DetachAll()
        {
            List<Action> detach;
            lock (_lock)
            {
                detach = new List<Action>(_detachers.Values);
                _detachers.Clear();
                _pendingSeeds.Clear();
                _lastBasePageGuid = null;
            }
            foreach (var d in detach) { try { d(); } catch { } }
        }

        private void Wire<TProfile, TStore>(DeviceProfileKind kind, Guid guid,
            ActiveProfileTrackingStore<TProfile, TStore> store, Func<TProfile> newDefault)
            where TProfile : class, SimHub.Plugins.ProfilesCommon.IProfile,
                SimHub.Plugins.ProfilesCommon.IProfile<TProfile, TStore>, new()
            where TStore : class, SimHub.Plugins.ProfilesCommon.IProfileSettings<TProfile>
        {
            if (store == null) return;
            lock (_lock) { if (_detachers.ContainsKey(store)) return; }

            if (store.Profiles.Count == 0)
                store.Profiles.Add(newDefault());
            store.Init();
            store.ResetActiveProfileBaseline();

            EventHandler handler = (s, e) => OnActiveProfileChanged(kind, guid);
            store.ActiveProfileChanged += handler;
            lock (_lock) { _detachers[store] = () => store.ActiveProfileChanged -= handler; }
        }

        private void Wire(DeviceProfileKind kind, Guid guid, object store)
        {
            switch (store)
            {
                case MozaWheelProfileStore w:
                    Wire<MozaWheelProfile, MozaWheelProfileStore>(kind, guid, w,
                        () => new MozaWheelProfile { Name = "Default" });
                    break;
                case MozaBaseDeviceProfileStore b:
                    Wire<MozaBaseDeviceProfile, MozaBaseDeviceProfileStore>(kind, guid, b,
                        () => new MozaBaseDeviceProfile { Name = "Default" });
                    break;
                case MozaDashProfileStore d:
                    Wire<MozaDashProfile, MozaDashProfileStore>(kind, guid, d, () =>
                    {
                        var p = new MozaDashProfile { Name = "Default" };
                        p.SeedBaselineFromFlatFields(_plugin.Settings);
                        return p;
                    });
                    break;
                case MozaFcsDeviceProfileStore f:
                    Wire<MozaFcsDeviceProfile, MozaFcsDeviceProfileStore>(kind, guid, f,
                        () => new MozaFcsDeviceProfile { Name = "Default" });
                    break;
                case MozaMBoosterDeviceProfileStore m:
                    Wire<MozaMBoosterDeviceProfile, MozaMBoosterDeviceProfileStore>(kind, guid, m,
                        () => new MozaMBoosterDeviceProfile { Name = "Default" });
                    break;
            }
        }

        // ===== Store lookup / seeding =====

        internal MozaWheelProfileStore? WheelStore(Guid guid, bool seed) =>
            GetOrSeed(DeviceProfileKind.Wheel, guid, seed, r => r.Wheels, (r, d) => r.Wheels = d,
                () => DeviceProfileMigration.BuildWheelStore(_plugin.Settings.LegacyDeviceProfileSnapshot, guid));

        /// <summary>
        /// Create <paramref name="to"/>'s wheel store as a copy of <paramref name="from"/>'s:
        /// same profiles, ids and game links, so each game picks the same profile on both.
        /// Keeps a store <paramref name="to"/> already has. UI thread.
        /// </summary>
        internal MozaWheelProfileStore? CloneWheelStore(Guid from, Guid to)
        {
            var source = WheelStore(from, seed: true);
            if (source == null) return WheelStore(to, seed: true);
            return GetOrSeed(DeviceProfileKind.Wheel, to, true, r => r.Wheels, (r, d) => r.Wheels = d,
                () => DeviceProfileMigration.CloneStore(source), $"(copied from page {from:N})");
        }

        /// <summary>Drop a wheel page's store (a forgotten wheel device). UI thread.</summary>
        internal void RemoveWheelStore(Guid guid)
        {
            Action? detach = null;
            lock (_lock)
            {
                var reg = Registry;
                if (reg.Wheels == null || !reg.Wheels.TryGetValue(guid, out var store)) return;
                // COW: the save debounce serializes these dicts off-thread.
                var next = new Dictionary<Guid, MozaWheelProfileStore>(reg.Wheels);
                next.Remove(guid);
                reg.Wheels = next;
                if (store != null && _detachers.TryGetValue(store, out detach))
                    _detachers.Remove(store);
            }
            try { detach?.Invoke(); } catch { }
            MozaLog.Info($"[AZOM] Removed Wheel profile store for page {guid:N}");
            _plugin.PersistSettings();
            RaiseChanged();
        }

        internal MozaBaseDeviceProfileStore? BaseStore(Guid guid, bool seed) =>
            GetOrSeed(DeviceProfileKind.Base, guid, seed, r => r.Bases, (r, d) => r.Bases = d,
                () => DeviceProfileMigration.BuildBaseStore(_plugin.Settings.LegacyDeviceProfileSnapshot, guid));

        internal MozaFcsDeviceProfileStore? FcsStore(Guid guid, bool seed) =>
            GetOrSeed(DeviceProfileKind.Fcs, guid, seed, r => r.Fcs, (r, d) => r.Fcs = d,
                () => new MozaFcsDeviceProfileStore());

        /// <summary>The FCS page (one per rig). Null while no FCS is attached.</summary>
        internal static Guid FcsPageGuid => Guid.Parse(MozaDeviceConstants.FcsGuid);

        internal MozaFcsDeviceProfile? ActiveFcsProfile =>
            _plugin.DetectionState.FcsDetected ? FcsStore(FcsPageGuid, seed: true)?.CurrentProfile : null;

        /// <summary>The FCS page's profile whether or not the device is attached (UI).</summary>
        internal MozaFcsDeviceProfile? FcsProfile(bool seed = true) => FcsStore(FcsPageGuid, seed)?.CurrentProfile;

        /// <summary>The mBooster page (one for every unit).</summary>
        internal static Guid MBoosterPageGuid => Guid.Parse(MozaDeviceConstants.MBoosterShakeItGuid);

        internal MozaMBoosterDeviceProfileStore? MBoosterStore(bool seed) =>
            GetOrSeed(DeviceProfileKind.MBooster, MBoosterPageGuid, seed, r => r.MBoosters, (r, d) => r.MBoosters = d,
                () => DeviceProfileMigration.BuildMBoosterStore(_plugin.Settings.ProfileStore));

        internal MozaDashProfileStore? DashStore(Guid guid, bool seed) =>
            GetOrSeed(DeviceProfileKind.Dash, guid, seed, r => r.Dashes, (r, d) => r.Dashes = d,
                () => DeviceProfileMigration.BuildDashStore(_plugin.Settings.LegacyDeviceProfileSnapshot, guid));

        /// <summary>
        /// Return the store for <paramref name="guid"/>, creating it from the split
        /// snapshot (or a single Default) when <paramref name="seed"/> and it is missing.
        /// Stores are built on the UI thread — SimHub's profile store hooks WPF weak
        /// events in its constructor — so a miss off that thread queues the seed,
        /// returns null, and applies the device once the store exists.
        /// </summary>
        private TStore? GetOrSeed<TStore>(DeviceProfileKind kind, Guid guid, bool seed,
            Func<DeviceProfileRegistry, Dictionary<Guid, TStore>?> get,
            Action<DeviceProfileRegistry, Dictionary<Guid, TStore>> set,
            Func<TStore> build, string? origin = null) where TStore : class
        {
            var reg = Registry;
            var dict = get(reg);
            if (dict != null && dict.TryGetValue(guid, out var existing) && existing != null)
                return existing;
            // Never ahead of the split: it builds every store it can from the
            // legacy profiles, and a store seeded first would block that.
            if (!seed || guid == Guid.Empty || !_plugin.Settings.DeviceProfilesSplit) return null;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                lock (_lock)
                {
                    if (!_pendingSeeds.Add((kind, guid))) return null;
                }
                dispatcher.BeginInvoke(new Action(() =>
                {
                    lock (_lock) { _pendingSeeds.Remove((kind, guid)); }
                    if (GetOrSeed(kind, guid, true, get, set, build, origin) != null)
                        ApplyDevice(kind, guid);
                }));
                return null;
            }

            TStore store;
            lock (_lock)
            {
                dict = get(reg);
                if (dict != null && dict.TryGetValue(guid, out existing) && existing != null)
                    return existing;
                store = build();
                // COW: the save debounce serializes these dicts off-thread.
                var next = dict != null ? new Dictionary<Guid, TStore>(dict) : new Dictionary<Guid, TStore>();
                next[guid] = store;
                set(reg, next);
            }
            Wire(kind, guid, store);
            MozaLog.Info($"[AZOM] Created {kind} profile store for page {guid:N} "
                         + (origin ?? (kind == DeviceProfileKind.MBooster ? "(profiles cloned from the main list)"
                            : _plugin.Settings.LegacyDeviceProfileSnapshot != null ? "(cloned from the pre-split profiles)" : "(Default)")));
            _plugin.PersistSettings();
            RaiseChanged();
            return store;
        }

        // ===== Page → store resolution =====

        /// <summary>A wheel device's store GUID: its own definition's. The generic and
        /// old-protocol pages own no store: they follow the attached wheel.</summary>
        internal Guid? WheelPageGuidFor(WheelDeviceRef? device)
        {
            if (device == null) return null;
            return device.IsModelSpecific ? device.DefinitionGuid : _plugin.GetCurrentWheelPageGuid();
        }

        /// <summary>A wheelbase page's store GUID from its model prefix; the legacy
        /// shared page ("") follows the attached base.</summary>
        internal Guid? BasePageGuidFor(string? modelPrefix)
        {
            if (string.IsNullOrEmpty(modelPrefix)) return CurrentBasePageGuid;
            return Guid.TryParse(MozaDeviceConstants.ResolveBaseGuid(modelPrefix!), out var g) ? g : (Guid?)null;
        }

        /// <summary>A dash device's store GUID from its SimHub DeviceTypeID.</summary>
        internal static Guid DashPageGuidFor(string? deviceTypeId) =>
            !string.IsNullOrEmpty(deviceTypeId)
            && (deviceTypeId!.Equals(MozaDeviceConstants.DashCm1Guid, StringComparison.OrdinalIgnoreCase)
                || deviceTypeId.StartsWith(MozaDeviceConstants.DashCm1Guid + "_", StringComparison.OrdinalIgnoreCase))
                ? AzomPlugin.Cm1PageGuid
                : AzomPlugin.Cm2PageGuid;

        // ===== Active device resolution =====

        internal Guid? CurrentBasePageGuid
        {
            get
            {
                var prefix = BaseModelInfo.ExtractPrefix(_plugin.Data?.BaseModelName);
                if (!string.IsNullOrEmpty(prefix)
                    && Guid.TryParse(MozaDeviceConstants.ResolveBaseGuid(prefix), out var g))
                {
                    _lastBasePageGuid = g;
                    return g;
                }
                return _plugin.DetectionState.BaseDetected ? _lastBasePageGuid : null;
            }
        }

        /// <summary>The dash page the attached dash belongs to (CM1 once the
        /// discriminator says so, else CM2). Null when no dash is present.</summary>
        internal Guid? CurrentDashPageGuid =>
            _plugin.IsDashDetected
                ? (_plugin.DashIsCm1 ? AzomPlugin.Cm1PageGuid : AzomPlugin.Cm2PageGuid)
                : (Guid?)null;

        internal MozaWheelProfile? ActiveWheelProfile
        {
            get
            {
                var g = _plugin.GetCurrentWheelPageGuid();
                return g.HasValue ? WheelStore(g.Value, seed: true)?.CurrentProfile : null;
            }
        }

        /// <summary>
        /// A wheelbase page's ambient LED settings, global to every profile. The first
        /// call takes over what the page's current profile holds, so the LEDs don't
        /// change. Null while the page's store is still being created (its creation
        /// re-applies the base).
        /// </summary>
        internal BaseAmbientSettings? BaseAmbient(Guid page)
        {
            var settings = _plugin.Settings;
            if (settings == null) return null;
            var ambient = settings.Page(page)?.BaseAmbient;
            if (ambient != null) return ambient;
            var profile = BaseStore(page, seed: true)?.CurrentProfile;
            if (profile == null) return null;
            ambient = settings.EditPage(page, p => p.BaseAmbient ??= BaseAmbientSettings.FromProfile(profile));
            MozaLog.Info($"[AZOM] Wheelbase ambient LEDs ({page:N}) now global, from profile '{profile.Name}'");
            _plugin.PersistSettings();
            return ambient;
        }

        /// <summary>The attached wheelbase's ambient LED settings.</summary>
        internal BaseAmbientSettings? ActiveBaseAmbient
        {
            get
            {
                var g = CurrentBasePageGuid;
                return g.HasValue ? BaseAmbient(g.Value) : null;
            }
        }

        /// <summary>
        /// The page's settings with its screen brightness and standby filled in, global to
        /// every profile. The first call takes them over from the page's current profile.
        /// Null while the page's store is still being created (its creation re-applies the
        /// device).
        /// </summary>
        internal DevicePageSettings? ScreenSettings(Guid? page)
        {
            var settings = _plugin.Settings;
            if (settings == null || !page.HasValue) return null;
            var g = page.Value;
            var held = settings.Page(g);
            if (held?.ScreenBrightness != null && held.ScreenStandbyMin != null) return held;
            int brightness, standby;
            string? from;
            if (g == AzomPlugin.Cm2PageGuid || g == AzomPlugin.Cm1PageGuid)
            {
                var p = DashStore(g, seed: true)?.CurrentProfile;
                if (p == null) return null;
                (brightness, standby, from) = (p.DashDisplayBrightness, p.DashDisplayStandbyMin, p.Name);
            }
            else
            {
                var p = WheelStore(g, seed: true)?.CurrentProfile;
                if (p == null) return null;
                (brightness, standby, from) = (p.DashDisplayBrightness, p.DashDisplayStandbyMin, p.Name);
            }
            if (standby < 0) standby = settings.DashDisplayStandbyMin;
            held = settings.EditPage(g, p =>
            {
                p.ScreenBrightness ??= brightness;
                p.ScreenStandbyMin ??= standby;
                return p;
            });
            MozaLog.Info($"[AZOM] Screen brightness and standby ({g:N}) now global, from profile '{from}'");
            _plugin.PersistSettings();
            return held;
        }

        /// <summary>Store a page's screen brightness. The caller sends it and saves.</summary>
        internal void SetScreenBrightness(Guid? page, int percent)
        {
            if (page.HasValue) _plugin.Settings?.EditPage(page.Value, p => p.ScreenBrightness = percent);
            if (_plugin.Data != null) _plugin.Data.DashDisplayBrightness = percent;
        }

        /// <summary>Store a page's screen standby time. The caller sends it and saves.</summary>
        internal void SetScreenStandby(Guid? page, int minutes)
        {
            if (page.HasValue) _plugin.Settings?.EditPage(page.Value, p => p.ScreenStandbyMin = minutes);
        }

        internal MozaDashProfile? ActiveDashProfile
        {
            get
            {
                var g = CurrentDashPageGuid;
                return g.HasValue ? DashStore(g.Value, seed: true)?.CurrentProfile : null;
            }
        }

        /// <summary>The dash's profile for an explicit dash page (CM2 / CM1 page UI),
        /// whether or not that dash is attached right now.</summary>
        internal MozaDashProfile? DashProfileFor(Guid pageGuid, bool seed = true) =>
            DashStore(pageGuid, seed)?.CurrentProfile;

        /// <summary>
        /// The wheel profile that owns the wheel screen's dashboard pick — null when the
        /// attached wheel can't show a dashboard. The CM2 keeps its own pick on its dash
        /// profile (<see cref="Cm2DashboardProfile"/>); the two lanes never share one.
        /// </summary>
        internal MozaWheelProfile? WheelDashboardKeyProfile =>
            _plugin.ShouldDriveDashboard() ? ActiveWheelProfile : null;

        /// <summary>The CM2 page's current profile, which owns the CM2's dashboard pick.</summary>
        internal MozaDashProfile? Cm2DashboardProfile => DashProfileFor(AzomPlugin.Cm2PageGuid);

        // ===== Wheel LED tabs: global vs per-profile =====

        /// <summary>A wheel page's global LED settings, or null when none of its tabs
        /// has ever gone global.</summary>
        internal WheelGlobalLedSettings? WheelGlobalLed(Guid? pageGuid)
        {
            return pageGuid.HasValue ? _plugin.Settings?.Page(pageGuid.Value)?.GlobalLed : null;
        }

        internal bool IsWheelLedGlobal(Guid? pageGuid, WheelLedGroup group) =>
            WheelGlobalLed(pageGuid)?.IsGlobal(group) == true;

        /// <summary>
        /// Switch one LED tab of a wheel page between global and per-profile storage.
        /// The first time a tab goes global it is seeded from that wheel's active
        /// profile, so the LEDs don't change; after that the global values persist
        /// across off/on. Re-applies the wheel when it is the attached one.
        /// </summary>
        internal void SetWheelLedGlobal(Guid pageGuid, WheelLedGroup group, bool on)
        {
            var settings = _plugin.Settings;
            if (settings == null) return;
            lock (_lock)
            {
                var g = settings.Page(pageGuid)?.GlobalLed;
                if (g == null)
                {
                    if (!on) return;
                    g = settings.EditPage(pageGuid, p => p.GlobalLed ??= new WheelGlobalLedSettings());
                }
                if (g.IsGlobal(group) == on) return;
                if (on && !g.IsSeeded(group))
                {
                    var source = WheelStore(pageGuid, seed: true)?.CurrentProfile;
                    if (source != null) WheelGlobalLedSettings.CopyGroup(source, g, group);
                    g.MarkSeeded(group);
                }
                g.SetGlobal(group, on);
            }
            MozaLog.Info($"[AZOM] Wheel {group} LEDs ({pageGuid:N}) now stored "
                         + (on ? "globally" : "in the device profile"));
            _plugin.PersistSettings();
            if (_plugin.GetCurrentWheelPageGuid() == pageGuid)
                _plugin.HardwareApplier.ApplyWheelToHardware();
            RaiseChanged();
        }

        /// <summary>Where the attached wheel's <paramref name="group"/> LED edits go:
        /// the wheel's global settings when that tab is global, else its current profile.</summary>
        internal IWheelLedFields? WheelLedTarget(WheelLedGroup group)
        {
            var page = _plugin.GetCurrentWheelPageGuid();
            var global = WheelGlobalLed(page);
            if (global != null && global.IsGlobal(group)) return global;
            return ActiveWheelProfile;
        }

        /// <summary>
        /// <paramref name="profile"/> with the page's global LED tabs laid over it — what
        /// the wheel actually shows. Returns the profile itself when no tab is global;
        /// otherwise a copy, so the stored profile is never touched.
        /// </summary>
        internal MozaWheelProfile? EffectiveWheelProfile(MozaWheelProfile? profile, Guid? pageGuid)
        {
            var global = WheelGlobalLed(pageGuid);
            if (global == null || !global.AnyGlobal) return profile;
            var merged = new MozaWheelProfile();
            if (profile != null) merged.CopyProfilePropertiesFrom(profile);
            foreach (WheelLedGroup g in Enum.GetValues(typeof(WheelLedGroup)))
                if (global.IsGlobal(g)) WheelGlobalLedSettings.CopyGroup(global, merged, g);
            return merged;
        }

        /// <summary>The attached wheel's effective LED settings (see <see cref="EffectiveWheelProfile"/>).</summary>
        internal MozaWheelProfile? ActiveWheelLedProfile =>
            EffectiveWheelProfile(ActiveWheelProfile, _plugin.GetCurrentWheelPageGuid());

        // ===== Apply on change =====

        private void OnActiveProfileChanged(DeviceProfileKind kind, Guid guid)
        {
            object? profile = kind switch
            {
                DeviceProfileKind.Wheel => WheelStore(guid, false)?.CurrentProfile,
                DeviceProfileKind.Base => BaseStore(guid, false)?.CurrentProfile,
                DeviceProfileKind.Fcs => FcsStore(guid, false)?.CurrentProfile,
                DeviceProfileKind.MBooster => MBoosterStore(false)?.CurrentProfile,
                _ => DashStore(guid, false)?.CurrentProfile,
            };
            MozaLog.Info($"[AZOM] {kind} profile changed (page {guid:N}): "
                         + ((profile as SimHub.Plugins.ProfilesCommon.IProfile)?.Name ?? "<none>"));
            // A selection change is a deliberate apply, same as the main selector.
            _profiles.MarkProfileApplied();
            ApplyDevice(kind, guid);
            _plugin.PersistSettings();
            RaiseChanged();
        }

        /// <summary>Write a device's current profile to hardware if that device is the
        /// one attached. Each Apply*ToHardware honours the launch-apply gate itself.</summary>
        internal void ApplyDevice(DeviceProfileKind kind, Guid guid)
        {
            try
            {
                switch (kind)
                {
                    case DeviceProfileKind.Wheel:
                        if (_plugin.GetCurrentWheelPageGuid() != guid) return;
                        _plugin.HardwareApplier.ApplyWheelToHardware();
                        if (_plugin.ShouldDriveDashboard())
                            _profiles.ApplySavedDashboardKey(WheelStore(guid, false)?.CurrentProfile);
                        _profiles.SyncTelemetryAfterApply();
                        break;
                    case DeviceProfileKind.Base:
                        if (CurrentBasePageGuid != guid) return;
                        // Global, but a store created just now is what they are first read from.
                        _plugin.HardwareApplier.ApplyBaseAmbientToHardware();
                        // The Base tab's settings ride this store too while they live here.
                        if (_plugin.BaseTabProfile is MozaBaseDeviceProfile)
                            _plugin.HardwareApplier.ApplyBaseToHardware();
                        break;
                    case DeviceProfileKind.Fcs:
                        if (!_plugin.DetectionState.FcsDetected) return;
                        _plugin.HardwareApplier.ApplyFcsToHardware();
                        break;
                    case DeviceProfileKind.MBooster:
                        // Only while the mBooster settings live here (MBoosterSettingsHome).
                        if (_plugin.MBoosterSettingsHome?.OnDevice == true)
                            _plugin.HardwareApplier.ApplyMBoosterToHardware();
                        break;
                    case DeviceProfileKind.Dash:
                        if (CurrentDashPageGuid != guid) return;
                        _plugin.HardwareApplier.ApplyDashToHardware();
                        if (guid == AzomPlugin.Cm2PageGuid)
                            _profiles.ApplyCm2SavedDashboard(DashStore(guid, false)?.CurrentProfile);
                        _profiles.SyncTelemetryAfterApply();
                        break;
                }
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] {kind} profile apply failed: {ex.Message}");
            }
        }

        private void RaiseChanged()
        {
            try { DeviceProfilesChanged?.Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { MozaLog.Warn("[AZOM] DeviceProfilesChanged subscriber threw: " + ex.Message); }
        }

        // ===== Diagnostics =====

        internal IEnumerable<string> DescribeStores()
        {
            var reg = Registry;
            foreach (var kv in reg.Wheels)
                yield return $"wheel {Describe(kv.Key)}: {kv.Value?.CurrentProfile?.Name ?? "<none>"} ({kv.Value?.Profiles.Count ?? 0} profiles)";
            foreach (var kv in reg.Bases)
                yield return $"base  {Describe(kv.Key)}: {kv.Value?.CurrentProfile?.Name ?? "<none>"} ({kv.Value?.Profiles.Count ?? 0} profiles)";
            foreach (var kv in reg.Dashes)
                yield return $"dash  {Describe(kv.Key)}: {kv.Value?.CurrentProfile?.Name ?? "<none>"} ({kv.Value?.Profiles.Count ?? 0} profiles)";
            if (reg.Fcs != null)
                foreach (var kv in reg.Fcs)
                    yield return $"fcs   FCS: {kv.Value?.CurrentProfile?.Name ?? "<none>"} ({kv.Value?.Profiles.Count ?? 0} profiles)";
            if (reg.MBoosters != null)
                foreach (var kv in reg.MBoosters)
                    yield return $"mboo  mBooster: {kv.Value?.CurrentProfile?.Name ?? "<none>"} ({kv.Value?.Profiles.Count ?? 0} profiles)";
        }

        private static string Describe(Guid g)
        {
            if (g == AzomPlugin.Cm2PageGuid) return "CM2";
            if (g == AzomPlugin.Cm1PageGuid) return "CM1";
            var s = g.ToString();
            var wheel = WheelDeviceRef.FromDeviceTypeId(s);
            if (wheel != null && wheel.Prefix.Length != 0) return wheel.ToString();
            var b = MozaDeviceConstants.GetBaseModelPrefix(s);
            if (!string.IsNullOrEmpty(b)) return b!;
            return g.ToString("N").Substring(0, 8);
        }
    }
}
