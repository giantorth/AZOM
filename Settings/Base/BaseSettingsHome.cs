using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace Azom.Settings
{
    /// <summary>
    /// Where the Base tab's settings (<see cref="IBaseTabFields"/>) live. Normally
    /// the main profiles; while the wheelbase LFE source is Device the Base tab
    /// sits on the wheelbase's device page, so its settings move into that base's
    /// own profiles and the page's one profile list drives both of its tabs.
    ///
    /// <see cref="Settle"/> moves them: into the attached base's profiles (each
    /// base model's list the first time it is the one attached with a live device
    /// page — without the page there is nowhere to pick them), and back into the
    /// main profiles when the source returns to the plugin tab. Profiles are
    /// matched by ProfileId, then by a unique name; an unmatched source profile is
    /// added to the other list.
    /// </summary>
    internal sealed class BaseSettingsHome
    {
        private readonly AzomPlugin _plugin;
        private readonly DeviceProfileCoordinator _devices;

        internal BaseSettingsHome(AzomPlugin plugin, DeviceProfileCoordinator devices)
        {
            _plugin = plugin;
            _devices = devices;
        }

        private IReadOnlyList<Guid> Pages =>
            _plugin.Settings?.BaseTabDevicePages ?? (IReadOnlyList<Guid>)Array.Empty<Guid>();

        /// <summary>The main profiles, as a <see cref="HoldingList"/>.</summary>
        internal static readonly Guid MainList = Guid.Empty;

        /// <summary>
        /// The profile list holding the Base tab's settings: a wheelbase page's store
        /// GUID, <see cref="MainList"/>, or null while unresolved (see
        /// <see cref="Profile"/>). Any thread.
        /// </summary>
        internal Guid? HoldingList
        {
            get
            {
                var settings = _plugin.Settings;
                if (settings == null) return null;
                var pages = settings.BaseTabDevicePages;
                if (!_plugin.WheelbaseLfeRoutedToShakeIt || pages == null || pages.Count == 0)
                    return MainList;
                var page = _devices.CurrentBasePageGuid;
                if (!page.HasValue) return null;
                // Not moved yet: the main profile is still the source, and Settle
                // moves it as soon as it runs for this base.
                return pages.Contains(page.Value) ? page : MainList;
            }
        }

        /// <summary>Every profile of a <see cref="HoldingList"/>. UI thread.</summary>
        internal IEnumerable<IBaseTabFields> ProfilesIn(Guid list)
        {
            IEnumerable<IBaseTabFields>? profiles = list == MainList
                ? _plugin.Settings?.ProfileStore?.Profiles
                : (IEnumerable<IBaseTabFields>?)_devices.BaseStore(list, seed: false)?.Profiles;
            return profiles ?? Enumerable.Empty<IBaseTabFields>();
        }

        /// <summary>
        /// The profile the Base tab's settings are read from and saved to: the
        /// attached base's device profile once its list holds them, else the main
        /// profile. Null while the source is Device, some base's list holds them,
        /// and the attached base isn't identified yet — applying or saving then
        /// could land on the wrong base's values. Any thread.
        /// </summary>
        internal IBaseTabFields? Profile
        {
            get
            {
                var list = HoldingList;
                if (!list.HasValue) return null;
                if (list.Value == MainList) return _plugin.Settings?.ProfileStore?.CurrentProfile;
                return _devices.BaseStore(list.Value, seed: false)?.CurrentProfile;
            }
        }

        /// <summary>Whether switching the LFE source moves profile data (asks first).</summary>
        internal bool WillMove(bool toDevice) => toDevice || Pages.Count > 0;

        /// <summary>
        /// Put the Base tab's settings where the LFE source says they belong, and
        /// apply them if anything moved. UI thread — the stores are WPF-bound —
        /// so a call from elsewhere is queued.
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
                if (_plugin.WheelbaseLfeRoutedToShakeIt)
                {
                    var page = _devices.CurrentBasePageGuid;
                    moved = page.HasValue && !Pages.Contains(page.Value)
                        && _plugin.AttachedBaseHasDevicePage && MoveToDevice(page.Value);
                }
                else
                {
                    moved = Pages.Count > 0 && MoveToMain();
                }
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Moving the Base tab's settings failed: {ex.Message}");
                return;
            }
            if (!moved) return;

            _plugin.PersistSettings();
            _plugin.HardwareApplier?.ApplyBaseToHardware();
        }

        private bool MoveToDevice(Guid page)
        {
            var main = _plugin.Settings.ProfileStore;
            // Null before the device-profile split has run; the next Settle retries.
            var store = _devices.BaseStore(page, seed: true);
            if (main == null || store == null) return false;

            var pairs = ProfileTwins.Pair(main.Profiles, store.Profiles, _ => true,
                m => DeviceProfileMigration.NewWithIdentityOf<MozaProfile, MozaBaseDeviceProfile>(m), out int added);
            foreach (var p in pairs) BaseTabFields.Copy(p.Key, p.Value);
            _plugin.BaseFfbRescale?.OnSettingsMoved(MainList, page);

            _plugin.Settings.BaseTabDevicePages = new List<Guid>(Pages) { page };
            MozaLog.Info($"[AZOM] Moved the Base tab's settings from {main.Profiles.Count} main profile(s) "
                         + $"into wheelbase page {page:N}" + (added > 0 ? $" ({added} profile(s) added)" : ""));
            return true;
        }

        private bool MoveToMain()
        {
            var pages = Pages;
            var main = _plugin.Settings.ProfileStore;
            if (main == null) return false;

            // The attached base's list, else the one moved most recently.
            var page = _devices.CurrentBasePageGuid;
            Guid source = page.HasValue && pages.Contains(page.Value) ? page.Value : pages[pages.Count - 1];

            var store = _devices.BaseStore(source, seed: false);
            int added = 0;
            if (store != null)
            {
                var pairs = ProfileTwins.Pair(store.Profiles, main.Profiles, d => BaseTabFields.HasAny(d),
                    d => DeviceProfileMigration.NewWithIdentityOf<MozaBaseDeviceProfile, MozaProfile>(d), out added);
                foreach (var p in pairs) BaseTabFields.Copy(p.Key, p.Value);
                _plugin.BaseFfbRescale?.OnSettingsMoved(source, MainList);
            }

            // Every moved list goes back to LEDs only.
            foreach (var g in pages)
            {
                var s = _devices.BaseStore(g, seed: false);
                if (s == null) continue;
                foreach (var d in s.Profiles)
                    if (d != null) BaseTabFields.Clear(d);
            }

            _plugin.Settings.BaseTabDevicePages = new List<Guid>();
            MozaLog.Info($"[AZOM] Moved the Base tab's settings from wheelbase page {source:N} back into the main profiles"
                         + (added > 0 ? $" ({added} profile(s) added)" : ""));
            return true;
        }

        /// <summary>One diagnostics line: where the Base tab's settings live.</summary>
        internal string Describe()
        {
            var pages = Pages;
            string moved = pages.Count == 0 ? "none" : string.Join(", ", pages.Select(g => g.ToString("N").Substring(0, 8)));
            string home = Profile switch
            {
                null => "unresolved",
                MozaBaseDeviceProfile d => $"wheelbase profile '{d.Name}'",
                var p => $"main profile '{p.Name}'",
            };
            return $"{home} (moved pages: {moved})";
        }
    }
}
