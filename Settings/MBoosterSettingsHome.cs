using System;
using System.Collections.Generic;
using System.Windows;
using Azom.Devices.MBooster;

namespace Azom.Settings
{
    /// <summary>
    /// Where the per-unit mBooster settings live. Normally the main profiles; while
    /// the mBooster vibration source is Device the mBooster tab sits on the
    /// mBooster device page, so the settings move into that page's own profiles
    /// and its one profile list drives them.
    ///
    /// <see cref="Settle"/> moves them both ways — onto the page once it is live,
    /// back when the source returns to the plugin tab — matching profiles by
    /// ProfileId, then a unique name, adding a twin where neither matches. Entries
    /// move as the same objects (the source list is left empty), so a worker or
    /// control holding one keeps editing the live entry.
    /// </summary>
    internal sealed class MBoosterSettingsHome
    {
        private readonly AzomPlugin _plugin;
        private readonly DeviceProfileCoordinator _devices;

        internal MBoosterSettingsHome(AzomPlugin plugin, DeviceProfileCoordinator devices)
        {
            _plugin = plugin;
            _devices = devices;
        }

        /// <summary>True while the settings live on the mBooster page's profiles.</summary>
        internal bool OnDevice => _plugin.Settings?.MBoosterSettingsOnDevicePage == true;

        /// <summary>The profile holding the current settings. Any thread.</summary>
        internal IMBoosterSettingsHolder? Profile => OnDevice
            ? _devices.MBoosterStore(seed: false)?.CurrentProfile
            : _plugin.Settings?.ProfileStore?.CurrentProfile;

        /// <summary>Every profile on both lists; only one list holds settings at a time.</summary>
        internal IEnumerable<IMBoosterSettingsHolder> AllProfiles
        {
            get
            {
                var main = _plugin.Settings?.ProfileStore?.Profiles;
                if (main != null)
                    foreach (var p in main)
                        if (p != null) yield return p;
                var device = _devices.MBoosterStore(seed: false)?.Profiles;
                if (device != null)
                    foreach (var p in device)
                        if (p != null) yield return p;
            }
        }

        /// <summary>Whether switching the source moves profile data (asks first).</summary>
        internal bool WillMove(bool toDevice) => toDevice || OnDevice;

        /// <summary>
        /// Put the settings where the source says they belong, and re-apply them if
        /// anything moved. UI thread — the stores are WPF-bound — so a call from
        /// elsewhere is queued.
        /// </summary>
        internal void Settle()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(new Action(Settle));
                return;
            }

            bool moved;
            try
            {
                if (_plugin.MBoosterRoutedToShakeIt)
                    // Without the page there is nowhere to pick them.
                    moved = !OnDevice && _plugin.MBoosterDeviceExtensionActive && MoveToDevice();
                else
                    moved = OnDevice && MoveToMain();
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Moving the mBooster settings failed: {ex.Message}");
                return;
            }
            if (!moved) return;

            _plugin.PersistSettings();
            _plugin.HardwareApplier?.ApplyMBoosterToHardware();
        }

        private bool MoveToDevice()
        {
            var main = _plugin.Settings.ProfileStore;
            // Null before the device-profile split has run; the next Settle retries.
            var store = _devices.MBoosterStore(seed: true);
            if (main == null || store == null) return false;

            int added, moved;
            lock (_plugin.MBoosterSettingsLock)
            {
                var pairs = ProfileTwins.Pair(main.Profiles, store.Profiles, _ => true,
                    m => DeviceProfileMigration.NewWithIdentityOf<MozaProfile, MozaMBoosterDeviceProfile>(m), out added);
                moved = MoveEntries(pairs);
                _plugin.Settings.MBoosterSettingsOnDevicePage = true;
            }
            MozaLog.Info($"[AZOM] Moved {moved} mBooster settings entr(y/ies) from the main profiles onto the mBooster page"
                         + (added > 0 ? $" ({added} profile(s) added)" : ""));
            return true;
        }

        private bool MoveToMain()
        {
            var main = _plugin.Settings.ProfileStore;
            if (main == null) return false;
            var store = _devices.MBoosterStore(seed: false);

            int added = 0, moved = 0;
            lock (_plugin.MBoosterSettingsLock)
            {
                if (store != null)
                {
                    var pairs = ProfileTwins.Pair(store.Profiles, main.Profiles, d => d.MBoosterSettings?.Count > 0,
                        d => DeviceProfileMigration.NewWithIdentityOf<MozaMBoosterDeviceProfile, MozaProfile>(d), out added);
                    moved = MoveEntries(pairs);
                }
                _plugin.Settings.MBoosterSettingsOnDevicePage = false;
            }
            MozaLog.Info($"[AZOM] Moved {moved} mBooster settings entr(y/ies) from the mBooster page back into the main profiles"
                         + (added > 0 ? $" ({added} profile(s) added)" : ""));
            return true;
        }

        // Each pair's entries onto the target (same key: the source's wins), the
        // source left empty. New dicts, never mutated in place: the save debounce
        // serializes them off-thread. Caller holds the mBooster settings lock.
        private static int MoveEntries<TFrom, TTo>(List<KeyValuePair<TFrom, TTo>> pairs)
            where TFrom : IMBoosterSettingsHolder
            where TTo : IMBoosterSettingsHolder
        {
            int moved = 0;
            foreach (var p in pairs)
            {
                var from = p.Key.MBoosterSettings;
                if (from == null || from.Count == 0) continue;
                var merged = new Dictionary<string, MBoosterDeviceSettings>(
                    p.Value.MBoosterSettings ?? new Dictionary<string, MBoosterDeviceSettings>(), StringComparer.OrdinalIgnoreCase);
                foreach (var kv in from)
                    if (kv.Value != null) { merged[kv.Key] = kv.Value; moved++; }
                p.Value.MBoosterSettings = merged;
                p.Key.MBoosterSettings = new Dictionary<string, MBoosterDeviceSettings>(StringComparer.OrdinalIgnoreCase);
            }
            return moved;
        }

        /// <summary>One diagnostics line: where the mBooster settings live.</summary>
        internal string Describe()
        {
            var p = Profile;
            string where = OnDevice ? "mBooster page profile" : "main profile";
            return p == null ? $"{where} (none)" : $"{where} '{p.Name}' ({p.MBoosterSettings?.Count ?? 0} unit(s))";
        }
    }
}
