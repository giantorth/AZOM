using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using Newtonsoft.Json;

namespace Azom.Settings
{
    public partial class AzomPluginSettings
    {
        private readonly object _pagesLock = new object();
        private Dictionary<Guid, DevicePageSettings> _devicePages = new Dictionary<Guid, DevicePageSettings>();

        /// <summary>
        /// Per-device-page settings shared by every profile, keyed by SimHub page GUID.
        /// Copy-on-write: replaced, never mutated, when a page is added or removed, as the
        /// save debounce serializes it off-thread; members are written in place. Read with
        /// <see cref="Page"/>, write with <see cref="EditPage(Guid, Action{DevicePageSettings})"/>.
        /// </summary>
        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        public Dictionary<Guid, DevicePageSettings> DevicePages
        {
            get => _devicePages;
            set => _devicePages = value ?? new Dictionary<Guid, DevicePageSettings>();
        }

        /// <summary>The page's settings; null when it has none.</summary>
        internal DevicePageSettings? Page(Guid page) => _devicePages.TryGetValue(page, out var s) ? s : null;

        /// <summary>Edit the page's settings, adding them when missing. Serialized against
        /// every other page edit, so a get-or-create inside it is atomic.</summary>
        internal void EditPage(Guid page, Action<DevicePageSettings> edit)
        {
            lock (_pagesLock) edit(PageLocked(page));
        }

        /// <inheritdoc cref="EditPage(Guid, Action{DevicePageSettings})"/>
        internal T EditPage<T>(Guid page, Func<DevicePageSettings, T> edit)
        {
            lock (_pagesLock) return edit(PageLocked(page));
        }

        /// <summary>Drop every setting of the page.</summary>
        internal void RemovePage(Guid page)
        {
            lock (_pagesLock)
            {
                if (!_devicePages.ContainsKey(page)) return;
                var next = new Dictionary<Guid, DevicePageSettings>(_devicePages);
                next.Remove(page);
                _devicePages = next;
            }
        }

        /// <summary>Put back a page <see cref="RemovePage"/> dropped.</summary>
        internal void PutPage(Guid page, DevicePageSettings held)
        {
            lock (_pagesLock)
                _devicePages = new Dictionary<Guid, DevicePageSettings>(_devicePages) { [page] = held };
        }

        private DevicePageSettings PageLocked(Guid page)
        {
            if (_devicePages.TryGetValue(page, out var s)) return s;
            s = new DevicePageSettings();
            _devicePages = new Dictionary<Guid, DevicePageSettings>(_devicePages) { [page] = s };
            return s;
        }

        internal bool IsExtensionDrained(Guid page) => Page(page)?.ExtensionDrained == true;

        internal void MarkExtensionDrained(Guid page) => EditPage(page, p => p.ExtensionDrained = true);

        // ── The per-page dictionaries DevicePages replaced ──
        // Still written, as projections of DevicePages, so a build from before the merge
        // (an older PR build, a downgrade) reads every page setting. Read back fill-only
        // (FoldLegacyPageDictionaries): a file such a build saved, or a 1.x import, carries
        // only these. Replace makes Newtonsoft call the setter; by default it would fill the
        // projection the getter returns.

        private List<Action>? _legacyPageDictionaries;

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        private Dictionary<Guid, string>? WheelMzdashFolderByPageGuid
        {
            get => ProjectRef(p => p.MzdashFolder);
            set => Stash(value, (p, v) => p.MzdashFolder ??= v);
        }

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        private Dictionary<Guid, bool>? WheelTelemetryEnabledByPageGuid
        {
            get => ProjectValue(p => p.TelemetryEnabled);
            set => Stash(value, (p, v) => p.TelemetryEnabled ??= v);
        }

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        private Dictionary<Guid, WheelSleepSettings>? WheelSleepByPageGuid
        {
            get => ProjectRef(p => p.Sleep);
            set => Stash(value, (p, v) => p.Sleep ??= v);
        }

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        private Dictionary<Guid, WheelIdleSettings>? WheelIdleByPageGuid
        {
            get => ProjectRef(p => p.Idle);
            set => Stash(value, (p, v) => p.Idle ??= v);
        }

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        private Dictionary<Guid, WheelMultiDialSettings>? WheelMultiDialByPageGuid
        {
            get => ProjectRef(p => p.MultiDial);
            set => Stash(value, (p, v) => p.MultiDial ??= v);
        }

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        private Dictionary<Guid, int>? WheelNaturalInertiaByPageGuid
        {
            get => ProjectValue(p => p.NaturalInertia);
            set => Stash(value, (p, v) => p.NaturalInertia ??= v);
        }

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        private Dictionary<Guid, WheelGlobalLedSettings>? WheelGlobalLedByPageGuid
        {
            get => ProjectRef(p => p.GlobalLed);
            set => Stash(value, (p, v) => p.GlobalLed ??= v);
        }

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        private Dictionary<Guid, int>? Fsr1ActiveDashboardByWheelGuid
        {
            get => ProjectValue(p => p.Fsr1ActiveDashboard);
            set => Stash(value, (p, v) => p.Fsr1ActiveDashboard ??= v);
        }

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        private Dictionary<Guid, int>? Cm1ActiveDashboardByGuid
        {
            get => ProjectValue(p => p.Cm1ActiveDashboard);
            set => Stash(value, (p, v) => p.Cm1ActiveDashboard ??= v);
        }

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        private Dictionary<Guid, string>? IdleDashboardByPageGuid
        {
            get => ProjectRef(p => p.IdleDashboard);
            set => Stash(value, (p, v) => p.IdleDashboard ??= v);
        }

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        private Dictionary<Guid, int>? IdleDashboardIndexByPageGuid
        {
            get => ProjectValue(p => p.IdleDashboardIndex);
            set => Stash(value, (p, v) => p.IdleDashboardIndex ??= v);
        }

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        private Dictionary<Guid, bool>? IdleDashboardWhenNotDrivingByPageGuid
        {
            get => ProjectValue(p => p.IdleDashboardWhenNotDriving);
            set => Stash(value, (p, v) => p.IdleDashboardWhenNotDriving ??= v);
        }

        private Dictionary<Guid, T> ProjectRef<T>(Func<DevicePageSettings, T?> get) where T : class
        {
            var d = new Dictionary<Guid, T>();
            foreach (var kv in _devicePages)
                if (get(kv.Value) is T v) d[kv.Key] = v;
            return d;
        }

        private Dictionary<Guid, T> ProjectValue<T>(Func<DevicePageSettings, T?> get) where T : struct
        {
            var d = new Dictionary<Guid, T>();
            foreach (var kv in _devicePages)
                if (get(kv.Value) is T v) d[kv.Key] = v;
            return d;
        }

        private void Stash<T>(Dictionary<Guid, T>? legacy, Action<DevicePageSettings, T> fill)
        {
            if (legacy == null || legacy.Count == 0) return;
            (_legacyPageDictionaries ??= new List<Action>()).Add(() =>
            {
                foreach (var kv in legacy)
                    if (kv.Value != null) fill(PageLocked(kv.Key), kv.Value);
            });
        }

        [OnDeserialized]
        private void FoldLegacyPageDictionaries(StreamingContext context)
        {
            var pending = _legacyPageDictionaries;
            _legacyPageDictionaries = null;
            if (pending == null) return;
            lock (_pagesLock)
                foreach (var fold in pending) fold();
        }
    }
}
