using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using Azom.Settings;

namespace Azom.Devices
{
    /// <summary>
    /// Which device number each wheel identity uses while multiple wheels per model is
    /// on (docs/multi-wheel-same-model.md). The first rim of a model takes device 1 —
    /// the model's existing device — and each further rim the lowest free number,
    /// starting as a copy of device 1's page. Off, every rim is device 1. Bindings live
    /// in <see cref="AzomPluginSettings.WheelDevices"/>, read live and replaced on write.
    /// </summary>
    internal sealed class WheelDeviceBindings
    {
        private readonly AzomPlugin _plugin;
        private readonly MozaData _data;
        private readonly DeviceDetectionState _detection;
        // Serialises read-modify-write of the binding list (UI thread allocation,
        // last-seen stamps from the detection path) and the pending marker.
        private readonly object _lock = new object();
        // "prefix\nidentity" of the allocation queued to the UI thread.
        private string? _pending;
        // The last allocation that threw: that rim uses device 1 rather than being
        // re-queued on every LED frame.
        private volatile string? _failed;

        internal WheelDeviceBindings(AzomPlugin plugin, MozaData data, DeviceDetectionState detection)
        {
            _plugin = plugin;
            _data = data;
            _detection = detection;
        }

        /// <summary>
        /// The attached wheel's device number for model <paramref name="prefix"/>; null
        /// while it is pending (identity not settled, or its device being created).
        /// Called per LED frame, so a miss only queues the allocation once.
        /// </summary>
        internal int? AttachedNumber(string prefix)
        {
            var settings = _plugin.Settings;
            if (settings == null || !settings.MultipleWheelsPerModel) return WheelDeviceRef.ModelDevice;
            var identity = _detection.WheelIdentityKey;
            if (identity.Length == 0) return null;
            if (identity == WheelIdentity.None) return WheelDeviceRef.ModelDevice;
            var bound = Find(settings.WheelDevices, prefix, identity);
            if (bound != null) return bound.Number;
            if (_failed == Token(prefix, identity)) return WheelDeviceRef.ModelDevice;
            RequestAllocation(prefix, identity);
            return null;
        }

        private static string Token(string prefix, string identity) => prefix + "\n" + identity;

        /// <summary>Stamp the attached wheel's binding as seen now (once per detection).</summary>
        internal void NoteSeen(string prefix)
        {
            var settings = _plugin.Settings;
            if (settings == null || !settings.MultipleWheelsPerModel) return;
            var identity = _detection.WheelIdentityKey;
            lock (_lock)
            {
                var list = settings.WheelDevices;
                var bound = Find(list, prefix, identity);
                if (bound == null) return;
                settings.WheelDevices = Replace(list, bound, bound.With(bound.IdentityKey, bound.IdentityTail, DateTime.UtcNow));
            }
            _plugin.PersistSettings();
        }

        /// <summary>Diagnostics: one line per binding.</summary>
        internal IEnumerable<string> Describe()
        {
            var list = _plugin.Settings?.WheelDevices;
            if (list == null) yield break;
            foreach (var b in list)
                yield return $"{b.Prefix} #{b.Number}: {Kind(b.IdentityKey)} …{AzomPlugin.ScreenId(b.IdentityTail)}"
                             + $"  first {b.FirstSeenUtc:yyyy-MM-dd}  last {b.LastSeenUtc:yyyy-MM-dd HH:mm}Z";
        }

        private static string Kind(string key) =>
            WheelIdentity.IsSerial(key) ? "serial" : WheelIdentity.IsUid(key) ? "MCU UID" : key;

        private void RequestAllocation(string prefix, string identity)
        {
            var token = Token(prefix, identity);
            lock (_lock)
            {
                if (_pending == token) return;
                _pending = token;
            }
            // UI thread: the copy builds a profile store, which hooks WPF weak events.
            // Queued, never inline, when there is a dispatcher: callers are getters on hot paths.
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                Allocate(prefix, identity);
                return;
            }
            dispatcher.BeginInvoke(new Action(() => Allocate(prefix, identity)));
        }

        private void Allocate(string prefix, string identity)
        {
            bool resolved = false;
            try
            {
                resolved = AllocateCore(prefix, identity);
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Wheel device allocation failed for {prefix} — it uses device 1: {ex}");
                _failed = Token(prefix, identity);
                resolved = true;
            }
            finally
            {
                lock (_lock) { _pending = null; }
            }
            if (resolved)
                Reconcile();
        }

        /// <summary>
        /// After the option or a binding changes, or a device is created: finish a page
        /// that waited on the device, or re-detect the attached wheel when it now resolves
        /// to another device than its page work ran for — the tested hot-swap path then
        /// applies the new device's page from scratch.
        /// </summary>
        internal void Reconcile()
        {
            if (!_detection.NewWheelDetected && !_detection.OldWheelDetected) return;
            if (!_detection.WheelPageApplied)
            {
                _plugin.DeviceProber?.RequestWheelPage();
                return;
            }
            var device = _plugin.GetCurrentWheelDevice();
            int applied = _detection.WheelPageNumber;
            if (device == null || device.Number == applied) return;
            var reason = $"Wheel now uses device {device.Number} (its page ran for device {applied}) — re-detecting";
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try { _plugin.ResetWheelDetection(reason); }
                catch (Exception ex) { MozaLog.Warn($"[AZOM] Wheel re-detect after a device change failed: {ex.Message}"); }
            });
        }

        /// <summary>Every rim with a device of its own, for the Options list.</summary>
        internal IReadOnlyList<WheelDeviceBinding> Rows =>
            (IReadOnlyList<WheelDeviceBinding>?)_plugin.Settings?.WheelDevices ?? Array.Empty<WheelDeviceBinding>();

        /// <summary>
        /// The devices a rim of <paramref name="prefix"/> can use: device 1, every number a
        /// rim of it uses, and every number whose page still holds settings (a device left
        /// by a rim that moved elsewhere). Ascending.
        /// </summary>
        internal List<int> DeviceNumbersFor(string prefix)
        {
            var numbers = new SortedSet<int> { WheelDeviceRef.ModelDevice };
            var settings = _plugin.Settings;
            if (settings != null)
            {
                foreach (var b in Rows)
                    if (b != null && string.Equals(b.Prefix, prefix, StringComparison.OrdinalIgnoreCase))
                        numbers.Add(b.Number);
                numbers.UnionWith(NumbersWithData(settings, prefix));
            }
            return new List<int>(numbers);
        }

        /// <summary>
        /// Move a rim to device <paramref name="number"/> (0 = a new device, a copy of
        /// device 1). The device it leaves keeps its settings. UI thread.
        /// </summary>
        internal void Link(WheelDeviceBinding row, int number)
        {
            var settings = _plugin.Settings;
            if (settings == null || row == null) return;
            if (number == 0)
            {
                number = NumberForNewRim(settings, settings.WheelDevices, row.Prefix, forceNew: true);
                CopyModelPage(settings, row.Prefix, number);
            }
            if (number == row.Number) return;
            lock (_lock)
            {
                var list = settings.WheelDevices;
                var current = Find(list, row.Prefix, row.IdentityKey);
                if (current == null) return;
                settings.WheelDevices = Replace(list!, current, current.WithNumber(number));
            }
            MozaLog.Info($"[AZOM] Wheel {row.Prefix} (…{row.IdentityTail}) moved from device {row.Number} to device {number}");
            _plugin.PersistSettings();
            Reconcile();
        }

        /// <summary>
        /// Forget a rim. When no other rim uses its device 2+, that device's settings go
        /// too, and its definition unless SimHub still holds the device. Device 1 is the
        /// model's own and is never removed. Not for the attached rim — it would be given
        /// a new device at once. UI thread.
        /// </summary>
        internal void Forget(WheelDeviceBinding row)
        {
            var settings = _plugin.Settings;
            if (settings == null || row == null) return;
            bool lastOnDevice;
            lock (_lock)
            {
                var list = settings.WheelDevices;
                var current = Find(list, row.Prefix, row.IdentityKey);
                if (current == null) return;
                var next = new List<WheelDeviceBinding>(list!);
                next.Remove(current);
                settings.WheelDevices = next;
                lastOnDevice = true;
                foreach (var b in next)
                    if (b != null && b.Number == current.Number
                        && string.Equals(b.Prefix, current.Prefix, StringComparison.OrdinalIgnoreCase))
                        lastOnDevice = false;
            }
            MozaLog.Info($"[AZOM] Forgot wheel {row.Prefix} (…{row.IdentityTail}) on device {row.Number}");

            if (lastOnDevice && row.Number > WheelDeviceRef.ModelDevice
                && Guid.TryParse(MozaDeviceConstants.ResolveWheelGuid(row.Prefix, row.Number), out var page))
            {
                WheelPageData.Remove(settings, page);
                _plugin.DeviceProfiles?.RemoveWheelStore(page);
                if (Extensions.DeviceDefinitionDeployer.RemoveWheelDeviceDefinition(row.Prefix, row.Number))
                    _plugin.DeviceDefinitionDeployed = true;
            }
            _plugin.PersistSettings();
            Reconcile();
        }

        /// <summary>
        /// Forget every rim that uses <paramref name="device"/>, and the names and identities
        /// remembered for them. Its settings are the caller's. Returns the undo.
        /// </summary>
        internal Action Unbind(WheelDeviceRef device)
        {
            var settings = _plugin.Settings;
            if (settings == null) return () => { };
            bool SameModel(string? prefix) => string.Equals(prefix, device.Prefix, StringComparison.OrdinalIgnoreCase);
            lock (_lock)
            {
                var bound = Rows.Where(b => b != null && SameModel(b.Prefix)).ToList();
                var gone = bound.Where(b => b.Number == device.Number).ToList();
                settings.WheelDevices = Rows.Except(gone).ToList();

                // A rim without a binding uses the model's own device.
                var ids = settings.KnownWheelIdentities;
                int NumberOf(string uid) => ids.TryGetValue(uid, out var id) && bound.FirstOrDefault(b => b.IdentityKey == id) is WheelDeviceBinding b
                    ? b.Number : WheelDeviceRef.ModelDevice;
                var uids = settings.KnownWheelModels.Where(kv => SameModel(WheelModelInfo.ExtractPrefix(kv.Value)) && NumberOf(kv.Key) == device.Number)
                    .Select(kv => kv.Key).ToList();
                var models = Take(settings.KnownWheelModels, uids, d => settings.KnownWheelModels = d);
                var identities = Take(ids, uids, d => settings.KnownWheelIdentities = d);
                return () =>
                {
                    lock (_lock)
                    {
                        settings.WheelDevices = Rows.Concat(gone.Where(g => Find(settings.WheelDevices, g.Prefix, g.IdentityKey) == null)).ToList();
                        settings.KnownWheelModels = Merged(settings.KnownWheelModels, models);
                        settings.KnownWheelIdentities = Merged(settings.KnownWheelIdentities, identities);
                    }
                };
            }
        }

        private static List<KeyValuePair<string, string>> Take(Dictionary<string, string> from, List<string> keys, Action<Dictionary<string, string>> set)
        {
            var taken = from.Where(kv => keys.Contains(kv.Key)).ToList();
            var next = new Dictionary<string, string>(from, from.Comparer);
            foreach (var kv in taken) next.Remove(kv.Key);
            set(next);
            return taken;
        }

        private static Dictionary<string, string> Merged(Dictionary<string, string> into, List<KeyValuePair<string, string>> back)
        {
            var next = new Dictionary<string, string>(into, into.Comparer);
            foreach (var kv in back) if (!next.ContainsKey(kv.Key)) next[kv.Key] = kv.Value;
            return next;
        }

        /// <summary>True when <paramref name="row"/> is the attached wheel.</summary>
        internal bool IsAttached(WheelDeviceBinding row) =>
            row != null
            && string.Equals(_detection.WheelIdentityKey, row.IdentityKey, StringComparison.Ordinal)
            && string.Equals(WheelModelInfo.ExtractPrefix(_data.WheelModelName ?? ""), row.Prefix, StringComparison.OrdinalIgnoreCase);

        // True when the attached wheel's page now resolves. Runs on the UI thread only
        // (or inline with no dispatcher), so two allocations never interleave; NoteSeen
        // is the only concurrent writer, hence the re-read before publishing.
        private bool AllocateCore(string prefix, string identity)
        {
            var settings = _plugin.Settings;
            if (settings == null || !settings.MultipleWheelsPerModel) return false;
            // The rim may have gone, or another taken its place, while this was queued;
            // the next one queues its own.
            if (_detection.WheelIdentityKey != identity) return false;

            var now = DateTime.UtcNow;
            var tail = _detection.WheelIdentityTail;
            // A rim first told apart by its MCU UID (its serial answered too late)
            // whose serial has now answered: same rim, same device.
            var uidKey = WheelIdentity.IsSerial(identity) ? WheelIdentity.UidKey(_data.WheelMcuUid) : null;
            // The list is replaced, never mutated, so reading a snapshot needs no lock;
            // only the publish below does (and must not nest the registry's lock).
            var snapshot = settings.WheelDevices;
            if (Find(snapshot, prefix, identity) != null) return true;
            var uidBound0 = uidKey != null ? Find(snapshot, prefix, uidKey) : null;
            bool byUid = uidBound0 != null;
            int number = uidBound0?.Number ?? NumberForNewRim(settings, snapshot, prefix, forceNew: false);

            // Before the binding is published: once it is, the page resolves, and
            // nothing may read device n's page half-built.
            if (!byUid && number > WheelDeviceRef.ModelDevice)
                CopyModelPage(settings, prefix, number);

            lock (_lock)
            {
                var list = settings.WheelDevices ?? new List<WheelDeviceBinding>();
                var uidBound = uidKey != null ? Find(list, prefix, uidKey) : null;
                if (byUid && uidBound != null)
                {
                    settings.WheelDevices = Replace(list, uidBound, uidBound.With(identity, tail, now));
                }
                else
                {
                    settings.WheelDevices = new List<WheelDeviceBinding>(list)
                    {
                        new WheelDeviceBinding
                        {
                            Prefix = prefix, Number = number, IdentityKey = identity, IdentityTail = tail,
                            FirstSeenUtc = now, LastSeenUtc = now,
                        },
                    };
                }
            }

            MozaLog.Info($"[AZOM] Wheel {prefix} (…{tail}) uses device {number}: "
                         + (byUid ? "its MCU UID's device, now by serial"
                            : number == WheelDeviceRef.ModelDevice ? "the model's own device" : "a new device, copied from device 1"));
            _plugin.PersistSettings();
            return true;
        }

        // Device 1 for the first rim of a model (unless forceNew), else the lowest number
        // no rim uses and no page still holds settings for: a device a rim left keeps its
        // settings for that rim to move back to, until it is forgotten.
        private int NumberForNewRim(AzomPluginSettings settings, List<WheelDeviceBinding>? list, string prefix, bool forceNew)
        {
            var used = new HashSet<int>();
            if (list != null)
                foreach (var b in list)
                    if (b != null && SameDefinitionFolder(b.Prefix, prefix)) used.Add(b.Number);
            if (used.Count == 0 && !forceNew) return WheelDeviceRef.ModelDevice;
            used.UnionWith(NumbersWithData(settings, prefix));
            int n = WheelDeviceRef.ModelDevice + 1;
            while (used.Contains(n)) n++;
            return n;
        }

        // Device 2+ numbers of the model whose page holds settings: a profile store or
        // any per-page entry.
        private static HashSet<int> NumbersWithData(AzomPluginSettings settings, string prefix)
        {
            var pages = WheelPageData.Pages(settings);
            var stores = settings.DeviceProfiles?.Wheels;
            if (stores != null) pages.UnionWith(stores.Keys);
            var numbers = new HashSet<int>();
            foreach (var g in pages)
            {
                var d = WheelDeviceRef.FromDeviceTypeId(g.ToString());
                if (d != null && d.Number > WheelDeviceRef.ModelDevice
                    && string.Equals(d.Prefix, prefix, StringComparison.OrdinalIgnoreCase))
                    numbers.Add(d.Number);
            }
            return numbers;
        }

        /// <summary>Device <paramref name="number"/>'s page starts as a copy of device 1's.</summary>
        private void CopyModelPage(AzomPluginSettings settings, string prefix, int number)
        {
            if (!Guid.TryParse(MozaDeviceConstants.ResolveWheelGuid(prefix), out var from)
                || !Guid.TryParse(MozaDeviceConstants.ResolveWheelGuid(prefix, number), out var to))
                return;
            WheelPageData.CopyMissing(settings, from, to);
            _plugin.DeviceProfiles?.CloneWheelStore(from, to);
        }

        // Numbers are per definition folder: "GS V2P" and bare "GS" both write
        // "MOZA GS V2 Pro", so their device 2s would share a folder.
        private static bool SameDefinitionFolder(string a, string b) =>
            string.Equals(WheelModelInfo.GetFriendlyName(a), WheelModelInfo.GetFriendlyName(b), StringComparison.OrdinalIgnoreCase);

        private static WheelDeviceBinding? Find(List<WheelDeviceBinding>? list, string prefix, string identity)
        {
            if (list == null || identity.Length == 0) return null;
            foreach (var b in list)
                if (b != null
                    && string.Equals(b.IdentityKey, identity, StringComparison.Ordinal)
                    && string.Equals(b.Prefix, prefix, StringComparison.OrdinalIgnoreCase))
                    return b;
            return null;
        }

        private static List<WheelDeviceBinding> Replace(List<WheelDeviceBinding> list, WheelDeviceBinding old, WheelDeviceBinding with)
        {
            var next = new List<WheelDeviceBinding>(list.Count);
            foreach (var b in list)
                next.Add(ReferenceEquals(b, old) ? with : b);
            return next;
        }
    }
}
