using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Threading;
using Azom.Devices;

namespace Azom.Settings
{
    /// <summary>
    /// What the devices held before AZOM wrote to them (<see cref="DeviceOwnValues"/>),
    /// filling what their profiles leave unset, and the applies that wait for it.
    /// </summary>
    internal sealed partial class DeviceProfileCoordinator
    {
        private readonly DeviceOwnValues _own;

        // Marks a device whose settings were read before its first profile write.
        private const string FirstReadDone = "first-read";
        private static readonly TimeSpan FirstReadTimeout = TimeSpan.FromSeconds(15);
        // A pedal slot can turn out to hold an mBooster, which answers the same reads.
        private static readonly TimeSpan PedalSlotSettle = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan UnnamedBaseTimeout = TimeSpan.FromSeconds(10);

        // Readings that can't be filed yet: a base that hasn't named itself, and the
        // pedals / handbrake while their first read runs. Guarded by _lock.
        private readonly Dictionary<DeviceProfileKind, Dictionary<string, int>> _unfiled =
            new Dictionary<DeviceProfileKind, Dictionary<string, int>>();
        // Device → when its first read started. Guarded by _lock.
        private readonly Dictionary<DeviceProfileKind, DateTime> _firstReads = new Dictionary<DeviceProfileKind, DateTime>();
        private readonly HashSet<(DeviceProfileKind, Guid)> _pendingFills = new HashSet<(DeviceProfileKind, Guid)>();

        // The attached base's page once its connect apply ran, and whether the settings
        // that apply wrote are still to be read back.
        private Guid? _identifiedBasePage;
        private bool _baseVerifyDue;
        private DateTime? _unnamedBaseSince;

        // ===== Readings =====

        /// <summary>A device's reply to a settings read (not a write echo). Serial read threads.</summary>
        internal void NoteReading(string command, int value)
        {
            if (value < 0) return;
            if (BaseSettingTable.ByReply.TryGetValue(command, out var f))
            {
                if (f.Get == null) return;
                // The register holds more than the user's value while the speed-damping overlay runs.
                if (f == BaseSettingTable.Damper
                    && (_plugin.Data.DamperSpeedBoost > 0 || _plugin.Data.Damper != value)) return;
                NoteOwn(DeviceProfileKind.Base, f.Name, value);
            }
            else if (PeripheralSettingTable.ByReply.TryGetValue(command, out var p))
            {
                if (p.Field?.IsSet(value) != false) NoteOwn(p.Device.Kind, command, value);
            }
        }

        /// <summary>A reading by its own-value name; the first one of each is kept.</summary>
        internal void NoteOwn(DeviceProfileKind kind, string setting, int value)
        {
            Guid page = Guid.Empty;
            bool complete = false;
            lock (_lock)
            {
                var basePage = kind == DeviceProfileKind.Base && _plugin.DetectionState.BaseDetected ? CurrentBasePageGuid : null;
                if (kind == DeviceProfileKind.Base ? !basePage.HasValue : _firstReads.ContainsKey(kind))
                {
                    if (!_unfiled.TryGetValue(kind, out var held)) _unfiled[kind] = held = new Dictionary<string, int>();
                    if (!held.ContainsKey(setting)) held[setting] = value;
                    complete = kind == DeviceProfileKind.Handbrake
                               && held.Count >= PeripheralSettingTable.Handbrake.ReadCommands.Length;
                    if (!complete) return;
                }
                if (basePage.HasValue) page = basePage.Value;
            }
            if (complete) { FinishFirstRead(kind); return; }
            if (_own.Note(DeviceOwnValues.KeyOf(kind, page), setting, value)) QueueFill(kind, page);
        }

        private void FileReadings(DeviceProfileKind kind, Guid page)
        {
            Dictionary<string, int>? held;
            lock (_lock)
            {
                if (!_unfiled.TryGetValue(kind, out held)) return;
                _unfiled.Remove(kind);
            }
            bool any = false;
            foreach (var kv in held) any |= _own.Note(DeviceOwnValues.KeyOf(kind, page), kv.Key, kv.Value);
            if (any) QueueFill(kind, page);
        }

        /// <summary>True when a base setting's own value isn't known yet.</summary>
        internal bool OwnBaseValueMissing(BaseField field)
        {
            var page = CurrentBasePageGuid;
            return !page.HasValue || !_own.Get(DeviceOwnValues.KeyOf(DeviceProfileKind.Base, page.Value), field.Name).HasValue;
        }

        // ===== First read of the pedals / handbrake =====

        /// <summary>The device was just detected. The first time ever, its profile waits for
        /// its settings reads: writing first would lose the device's own values.</summary>
        internal void BeginFirstRead(DeviceProfileKind kind)
        {
            if (_own.Get(DeviceOwnValues.KeyOf(kind, Guid.Empty), FirstReadDone).HasValue) return;
            lock (_lock)
            {
                _firstReads[kind] = DateTime.UtcNow;
                _unfiled.Remove(kind);
            }
        }

        internal bool FirstReadPending(DeviceProfileKind kind)
        {
            lock (_lock) return _firstReads.ContainsKey(kind);
        }

        /// <summary>The pedal slot holds an mBooster: its replies aren't pedal settings.</summary>
        internal void CancelFirstRead(DeviceProfileKind kind)
        {
            lock (_lock)
            {
                _firstReads.Remove(kind);
                _unfiled.Remove(kind);
            }
        }

        private void FinishFirstRead(DeviceProfileKind kind)
        {
            lock (_lock) { if (!_firstReads.Remove(kind)) return; }
            FileReadings(kind, Guid.Empty);
            _own.Note(DeviceOwnValues.KeyOf(kind, Guid.Empty), FirstReadDone, 1);
            _plugin.PersistSettings();
            ApplyDevice(kind, Guid.Empty);
        }

        // ===== Base identity =====

        /// <summary>The attached base is detected or has named itself. Once its page is known:
        /// file what it reported so far, then apply its profile.</summary>
        internal void OnBaseIdentified()
        {
            if (!_plugin.DetectionState.BaseDetected) return;
            var page = CurrentBasePageGuid;
            if (!page.HasValue) return;
            lock (_lock)
            {
                if (_identifiedBasePage == page) return;
                _identifiedBasePage = page;
                _baseVerifyDue = true;
                _unnamedBaseSince = null;
            }
            FileReadings(DeviceProfileKind.Base, page.Value);
            // Creating the list off the UI thread is queued, and applies by itself.
            if (BaseStore(page.Value, seed: true) != null) ApplyDevice(DeviceProfileKind.Base, page.Value);
        }

        /// <summary>The base left its pipe: the next one may be another model.</summary>
        internal void OnBaseLost()
        {
            lock (_lock)
            {
                _lastBasePageGuid = null;
                _identifiedBasePage = null;
                _baseVerifyDue = false;
                _unnamedBaseSince = null;
                _unfiled.Remove(DeviceProfileKind.Base);
            }
        }

        private void AfterBaseApply(Guid page)
        {
            if (!_plugin.DetectionState.BaseDetected || CurrentBasePageGuid != page) return;
            var settings = _plugin.Settings;
            if (settings.LastBasePage != page)
            {
                settings.LastBasePage = page;
                _plugin.PersistSettings();
            }
            lock (_lock)
            {
                if (!_baseVerifyDue) return;
                _baseVerifyDue = false;
            }
            // Shows what the base made of the writes above (HardwareApplier.PrimeBaseCfgFromDevice).
            (_plugin.DetectionState.BaseOwner ?? _plugin.DeviceManager)?.ReadSettings(DeviceProber.BaseSettingsReadCommands);
        }

        /// <summary>Poll timer: first reads that are due, and a base that never names itself.</summary>
        internal void Tick()
        {
            var now = DateTime.UtcNow;
            var due = new List<DeviceProfileKind>();
            lock (_lock)
            {
                foreach (var kv in _firstReads)
                {
                    bool all = _unfiled.TryGetValue(kv.Key, out var held) && kv.Key == DeviceProfileKind.Pedals
                               && held.Count >= PeripheralSettingTable.Pedals.ReadCommands.Length;
                    if (now - kv.Value >= (all ? PedalSlotSettle : FirstReadTimeout)) due.Add(kv.Key);
                }
            }
            foreach (var kind in due)
            {
                if (kind == DeviceProfileKind.Pedals && _plugin.HardwareApplier.PedalSlotHoldsMBooster) CancelFirstRead(kind);
                else FinishFirstRead(kind);
            }

            if (!_plugin.DetectionState.BaseDetected || CurrentBasePageGuid.HasValue) return;
            lock (_lock)
            {
                _unnamedBaseSince ??= now;
                if (now - _unnamedBaseSince.Value < UnnamedBaseTimeout) return;
                _lastBasePageGuid = Guid.Parse(MozaDeviceConstants.BaseAmbientGuid);
            }
            MozaLog.Info("[AZOM] Wheelbase hasn't reported its model — using the profiles for an unnamed base");
            OnBaseIdentified();
        }

        // ===== Filling unset settings =====

        /// <summary>Give <paramref name="profile"/>'s unset settings the device's own values.
        /// What stays unset is logged: an apply skips it.</summary>
        internal void FillUnset(DeviceProfileKind kind, Guid page, SimHub.Plugins.ProfilesCommon.IProfile profile)
        {
            var left = new List<string>();
            int filled = Fill(kind, page, profile, left);
            if (filled > 0) _plugin.PersistSettings();
            if (left.Count > 0)
                MozaLog.DebugIfChanged($"unset-{kind}-{page:N}",
                    $"[AZOM] {kind} profile '{profile.Name}': not set and not known from the device, skipped: {string.Join(", ", left)}");
        }

        /// <summary>What a blank profile of this device becomes with its own values filled in.</summary>
        internal void FillBlank(DeviceProfileKind kind, Guid page, object blank) => Fill(kind, page, blank, new List<string>());

        private int Fill(DeviceProfileKind kind, Guid page, object profile, ICollection<string> left)
        {
            string device = DeviceOwnValues.KeyOf(kind, page);
            int? Own(string setting) => _own.Get(device, setting);
            switch (profile)
            {
                case MozaPedalsProfile p: return PeripheralSettingTable.Pedals.FillUnset(p, Own, left);
                case MozaHandbrakeProfile p: return PeripheralSettingTable.Handbrake.FillUnset(p, Own, left);
                case MozaHgpProfile p: return PeripheralSettingTable.Hgp.FillUnset(p, Own, left);
                case MozaSgpProfile p: return PeripheralSettingTable.Sgp.FillUnset(p, Own, left);
                case MozaFcsDeviceProfile p: return p.FillUnset(Own, left);
                case MozaBaseDeviceProfile p: return BaseTabFields.FillUnset(p, _plugin.Data, Own, left);
                default: return 0;
            }
        }

        // Every profile of a list. UI thread: the lists are WPF-bound.
        private void FillList(DeviceProfileKind kind, Guid page)
        {
            var store = Store(kind, page);
            if (store == null) return;
            int filled = 0;
            var left = new List<string>();
            foreach (var p in store.All) filled += Fill(kind, page, p, left);
            if (filled == 0) return;
            MozaLog.Info($"[AZOM] {kind} profiles: {filled} unset setting(s) took the device's own value");
            _plugin.PersistSettings();
        }

        // A burst of readings fills each list once.
        private void QueueFill(DeviceProfileKind kind, Guid page)
        {
            _plugin.PersistSettings();
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) { FillList(kind, page); return; }
            lock (_lock) { if (!_pendingFills.Add((kind, page))) return; }
            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                lock (_lock) { _pendingFills.Remove((kind, page)); }
                FillList(kind, page);
            }));
        }
    }
}
