using System;
using System.Collections.Generic;
using System.Linq;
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
    internal sealed partial class DeviceProfileCoordinator
    {
        private readonly AzomPlugin _plugin;
        private readonly ProfileCoordinator _profiles;
        private readonly object _lock = new object();

        // Store instance → its ActiveProfileChanged handler, for detach.
        private readonly Dictionary<object, Action> _detachers = new Dictionary<object, Action>();
        // Late seeds queued to the UI thread, so a burst of lookups queues one each.
        private readonly HashSet<(DeviceProfileKind, Guid)> _pendingSeeds = new HashSet<(DeviceProfileKind, Guid)>();

        // The attached base's page when its name can't tell: the last one it resolved to,
        // or the unnamed-base page. Cleared when the base leaves (OnBaseLost).
        private Guid? _lastBasePageGuid;
        // Memo of the name → page lookup: BaseProfile is read at 50 Hz.
        private volatile Tuple<string, Guid>? _namedBasePage;

        internal DeviceProfileCoordinator(AzomPlugin plugin, ProfileCoordinator profiles)
        {
            _plugin = plugin;
            _profiles = profiles;
            _own = new DeviceOwnValues(() => plugin.Settings);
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

        /// <summary>Wire every persisted store. Call from InitProfileSystem, after the
        /// split and before the initial apply, on the thread that deserialized the settings.</summary>
        internal void InitAll()
        {
            foreach (var (kind, guid, store) in AllStores())
            {
                Wire(kind, guid, store);
                FillList(kind, guid);
            }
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
            }
            foreach (var d in detach) { try { d(); } catch { } }
        }

        private void Wire(DeviceProfileKind kind, Guid guid, IDeviceProfileStore store)
        {
            lock (_lock) { if (_detachers.ContainsKey(store)) return; }
            if (store is MozaDashProfileStore dash && dash.Profiles.Count == 0)
            {
                var p = new MozaDashProfile { Name = "Default" };
                p.SeedBaselineFromFlatFields(_plugin.Settings);
                dash.Profiles.Add(p);
            }
            var detach = store.Start(() => OnActiveProfileChanged(kind, guid));
            lock (_lock) { _detachers[store] = detach; }
        }

        // ===== Which list owns what =====

        /// <summary>The list of a device. <paramref name="guid"/> picks the model's page for
        /// a wheel, wheelbase or dash; the other kinds have one list per rig.</summary>
        internal IDeviceProfileStore? Store(DeviceProfileKind kind, Guid guid = default)
        {
            var r = Registry;
            switch (kind)
            {
                case DeviceProfileKind.Wheel: return Find(r.Wheels, guid);
                case DeviceProfileKind.Base: return Find(r.Bases, guid);
                case DeviceProfileKind.Dash: return Find(r.Dashes, guid);
                case DeviceProfileKind.Fcs: return Find(r.Fcs, FcsPageGuid);
                case DeviceProfileKind.MBooster: return Find(r.MBoosters, MBoosterPageGuid);
                case DeviceProfileKind.Pedals: return r.Pedals;
                case DeviceProfileKind.Handbrake: return r.Handbrake;
                case DeviceProfileKind.Hgp: return r.Hgp;
                case DeviceProfileKind.Sgp: return r.Sgp;
                case DeviceProfileKind.Ab9: return r.Ab9;
                case DeviceProfileKind.PedalHaptics: return r.PedalHaptics;
                case DeviceProfileKind.Motion: return r.Motion;
                case DeviceProfileKind.Stalks: return r.Stalks;
                default: return null;
            }
        }

        private static T? Find<T>(Dictionary<Guid, T>? stores, Guid guid) where T : class =>
            stores != null && stores.TryGetValue(guid, out var s) ? s : null;

        /// <summary>Every list on this rig.</summary>
        internal List<(DeviceProfileKind Kind, Guid Guid, IDeviceProfileStore Store)> AllStores()
        {
            var r = Registry;
            var all = new List<(DeviceProfileKind, Guid, IDeviceProfileStore)>();
            void AddPages<T>(DeviceProfileKind kind, Dictionary<Guid, T>? stores) where T : class, IDeviceProfileStore
            {
                if (stores == null) return;
                foreach (var kv in stores) if (kv.Value != null) all.Add((kind, kv.Key, kv.Value));
            }
            AddPages(DeviceProfileKind.Wheel, r.Wheels);
            AddPages(DeviceProfileKind.Base, r.Bases);
            AddPages(DeviceProfileKind.Dash, r.Dashes);
            AddPages(DeviceProfileKind.Fcs, r.Fcs);
            AddPages(DeviceProfileKind.MBooster, r.MBoosters);
            for (var kind = DeviceProfileKind.Pedals; kind <= DeviceProfileKind.Stalks; kind++)
                if (Store(kind) is IDeviceProfileStore s) all.Add((kind, Guid.Empty, s));
            return all;
        }

        // The profile in use per device. Null only before the split.
        internal MozaPedalsProfile? PedalsProfile => Registry.Pedals?.CurrentProfile;
        internal MozaHandbrakeProfile? HandbrakeProfile => Registry.Handbrake?.CurrentProfile;
        internal MozaHgpProfile? HgpProfile => Registry.Hgp?.CurrentProfile;
        internal MozaSgpProfile? SgpProfile => Registry.Sgp?.CurrentProfile;
        internal MozaAb9Profile? Ab9Profile => Registry.Ab9?.CurrentProfile;
        internal MozaPedalHapticsProfile? PedalHapticsProfile => Registry.PedalHaptics?.CurrentProfile;
        internal MozaMotionProfile? MotionProfile => Registry.Motion?.CurrentProfile;
        internal MozaStalksProfile? StalksProfile => Registry.Stalks?.CurrentProfile;
        internal MozaMBoosterDeviceProfile? MBoosterProfile => Find(Registry.MBoosters, MBoosterPageGuid)?.CurrentProfile;

        /// <summary>The wheelbase page whose profiles are in use: the attached base's, or the
        /// last one's while none is attached. Null while an attached base hasn't named
        /// itself: its settings can't be told from another base's yet.</summary>
        internal Guid? BasePage =>
            CurrentBasePageGuid ?? (_plugin.DetectionState.BaseDetected ? null : _plugin.Settings?.LastBasePage);

        /// <summary>The wheelbase profile in use (<see cref="BasePage"/>). Any thread; read
        /// every LFE tick.</summary>
        internal MozaBaseDeviceProfile? BaseProfile
        {
            get
            {
                var page = BasePage;
                return page.HasValue ? BaseStore(page.Value, seed: true)?.CurrentProfile : null;
            }
        }

        /// <summary>Whether a list's device is connected.</summary>
        internal bool IsAttached(DeviceProfileKind kind, Guid page)
        {
            var d = _plugin.DetectionState;
            switch (kind)
            {
                case DeviceProfileKind.Wheel: return _plugin.GetCurrentWheelPageGuid() == page;
                case DeviceProfileKind.Base: return d.BaseDetected && CurrentBasePageGuid == page;
                case DeviceProfileKind.Dash: return CurrentDashPageGuid == page;
                case DeviceProfileKind.Fcs: return d.FcsDetected;
                case DeviceProfileKind.MBooster: return _plugin.MBoosterRegistry?.Devices.Any(c => c.Detected) == true;
                case DeviceProfileKind.PedalHaptics: return _plugin.PedalHapticsRegistry?.Devices.Any(c => c.Detected) == true;
                case DeviceProfileKind.Pedals: return d.PedalsDetected;
                case DeviceProfileKind.Handbrake: return d.HandbrakeDetected;
                case DeviceProfileKind.Hgp: return d.HgpDetected;
                case DeviceProfileKind.Sgp: return d.SgpDetected;
                case DeviceProfileKind.Ab9: return d.Ab9Detected;
                case DeviceProfileKind.Motion: return _plugin.IsMotionPresent;
                case DeviceProfileKind.Stalks: return _plugin.Data?.IsStalksConnected == true;
                default: return false;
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

        /// <summary>A wheelbase page's list. A base first seen after the split starts as a
        /// copy of the last base's, else from the legacy main profiles.</summary>
        internal MozaBaseDeviceProfileStore? BaseStore(Guid guid, bool seed) =>
            GetOrSeed(DeviceProfileKind.Base, guid, seed, r => r.Bases, (r, d) => r.Bases = d, () =>
            {
                var settings = _plugin.Settings;
                var last = settings.LastBasePage;
                var source = last.HasValue && last != guid ? Find(Registry.Bases, last.Value) : null;
                _plugin.BaseFfbRescale?.OnListCopied(source != null ? last!.Value : Guid.Empty, guid);
                if (source == null) return DeviceProfileMigration.BuildBaseStore(settings, guid);
                var ambient = settings.Page(last!.Value)?.BaseAmbient;
                if (ambient != null) settings.EditPage(guid, p => p.BaseAmbient ??= ambient.Clone());
                return DeviceProfileMigration.CloneStore(source);
            });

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
            Func<TStore> build, string? origin = null) where TStore : class, IDeviceProfileStore
        {
            var reg = Registry;
            var dict = get(reg);
            if (dict != null && dict.TryGetValue(guid, out var existing) && existing != null)
                return existing;
            // Never ahead of the splits: they build every store they can from the
            // legacy profiles, and a store seeded first would block that.
            if (!seed || guid == Guid.Empty
                || !_plugin.Settings.DeviceProfilesSplit || !_plugin.Settings.MainProfilesSplit) return null;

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
            FillList(kind, guid);
            MozaLog.Info($"[AZOM] Created {kind} profile store for page {guid:N} "
                         + (origin ?? $"({store.All.Count} profile(s))"));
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
                var name = _plugin.Data?.BaseModelName;
                var memo = _namedBasePage;
                if (memo != null && ReferenceEquals(memo.Item1, name)) return memo.Item2;
                var prefix = BaseModelInfo.ExtractPrefix(name);
                if (!string.IsNullOrEmpty(prefix)
                    && Guid.TryParse(MozaDeviceConstants.ResolveBaseGuid(prefix), out var g))
                {
                    _lastBasePageGuid = g;
                    _namedBasePage = Tuple.Create(name!, g);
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
            MozaLog.Info($"[AZOM] {kind} profile changed"
                         + (guid != Guid.Empty ? $" (page {guid:N})" : "") + $": {Store(kind, guid)?.Current?.Name ?? "<none>"}");
            // A selection change is a deliberate apply.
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
                        if (BasePage != guid) return;
                        // Global, but a store created just now is what they are first read from.
                        _plugin.HardwareApplier.ApplyBaseAmbientToHardware();
                        _plugin.HardwareApplier.ApplyBaseToHardware();
                        AfterBaseApply(guid);
                        break;
                    case DeviceProfileKind.Fcs:
                        if (_plugin.DetectionState.FcsDetected) _plugin.HardwareApplier.ApplyFcsToHardware();
                        break;
                    case DeviceProfileKind.MBooster: _plugin.HardwareApplier.ApplyMBoosterToHardware(); break;
                    case DeviceProfileKind.Pedals: _plugin.HardwareApplier.ApplyPedalsToHardware(); break;
                    case DeviceProfileKind.Handbrake: _plugin.HardwareApplier.ApplyHandbrakeToHardware(); break;
                    case DeviceProfileKind.Hgp: _plugin.HardwareApplier.ApplyHgpToHardware(); break;
                    case DeviceProfileKind.Sgp: _plugin.HardwareApplier.ApplySgpToHardware(); break;
                    case DeviceProfileKind.Ab9: _plugin.HardwareApplier.ApplyAb9ToHardware(); break;
                    case DeviceProfileKind.Motion: _plugin.HardwareApplier.ApplyMotionToHardware(); break;
                    case DeviceProfileKind.Stalks: _plugin.ApplyStalksSettings(); break;
                    // The S12 worker reads its profile live.
                    case DeviceProfileKind.PedalHaptics: break;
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
            foreach (var (kind, guid, store) in AllStores())
                yield return $"{kind}{(guid != Guid.Empty ? " " + Describe(guid) : "")}: "
                             + $"{store.Current?.Name ?? "<none>"} ({store.All.Count} profiles)";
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
