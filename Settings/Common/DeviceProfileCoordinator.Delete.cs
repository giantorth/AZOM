using System;
using System.Collections.Generic;
using System.Linq;
using Azom.Devices;
using Azom.Devices.Extensions;
using Azom.Devices.MBooster;
using Azom.Protocol;

namespace Azom.Settings
{
    // Everything stored for a device the user no longer has.
    internal sealed partial class DeviceProfileCoordinator
    {
        /// <summary>
        /// Delete all settings of a device that isn't connected: its profiles, its page's
        /// settings, the values first read from it and what AZOM remembers of the units.
        /// Left: ports and USB ids, which the next device replaces; the clutch bite points,
        /// which are per game and car and also drive the S12 and ShakeIt; and mBooster
        /// registers still to be restored on a unit. Returns the undo. UI thread.
        /// </summary>
        internal Action DeleteDevice(DeviceProfileKind kind, Guid page)
        {
            var s = _plugin.Settings;
            var undo = new List<Action>();
            void Reset<T>(T old, T empty, Action<T> set)
            {
                set(empty);
                undo.Add(() => set(old));
            }

            var wheel = kind == DeviceProfileKind.Wheel ? WheelDeviceRef.FromDeviceTypeId(page.ToString()) : null;
            bool extra = wheel?.Number > WheelDeviceRef.ModelDevice;
            if (extra) undo.Add(TakeWheelStore(page));
            else if (Store(kind, page) is IDeviceProfileStore store) undo.Add(store.Clear());

            if (page != Guid.Empty && s.Page(page) is DevicePageSettings held)
            {
                s.RemovePage(page);
                // SimHub's copy of a 1.x device would otherwise be taken over again.
                if (held.ExtensionDrained == true && !extra) s.MarkExtensionDrained(page);
                undo.Add(() => s.PutPage(page, held));
            }
            undo.Add(_own.Forget(DeviceOwnValues.KeyOf(kind, page)));

            switch (kind)
            {
                case DeviceProfileKind.Wheel:
                    if (wheel == null) break;
                    if (_plugin.WheelDeviceBindings?.Unbind(wheel) is Action bind) undo.Add(bind);
                    if (extra && DeviceDefinitionDeployer.RemoveWheelDeviceDefinition(wheel.Prefix, wheel.Number))
                        _plugin.DeviceDefinitionDeployed = true;
                    break;
                case DeviceProfileKind.Base:
                    if (_plugin.BaseFfbRescale?.Forget(page) is Action reference) undo.Add(reference);
                    break;
                case DeviceProfileKind.Dash:
                    if (MozaDeviceConstants.IsDashCm2Device(page.ToString()))
                        Reset(s.Cm2SelectedDashboard, "", v => s.Cm2SelectedDashboard = v);
                    break;
                case DeviceProfileKind.Pedals:
                    Reset(s.LastPedalsModel, "", v => s.LastPedalsModel = v);
                    break;
                case DeviceProfileKind.MBooster:
                    Reset(s.MBoosterKnownPedals, new Dictionary<string, bool[]>(StringComparer.OrdinalIgnoreCase), v => s.MBoosterKnownPedals = v);
                    Reset(s.MBoosterKnownChainRoles, new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase), v => s.MBoosterKnownChainRoles = v);
                    Reset(s.MBoosterKnownPedalTypes, new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase), v => s.MBoosterKnownPedalTypes = v);
                    Reset(s.MBoosterKnownAxes, new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase), v => s.MBoosterKnownAxes = v);
                    Reset(s.MBoosterLoadCells, new Dictionary<string, MBoosterLoadCellPreference>(StringComparer.Ordinal), v => s.MBoosterLoadCells = v);
                    Reset(s.MBoosterSleepMinutes, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), v => s.MBoosterSleepMinutes = v);
                    Reset(s.MBoosterBitePointPedalMaps, new Dictionary<string, MBoosterBitePointPedalMap>(StringComparer.OrdinalIgnoreCase), v => s.MBoosterBitePointPedalMaps = v);
                    Reset(s.RoutedMBoosterPedalSlots, new List<string>(), v => s.RoutedMBoosterPedalSlots = v);
                    break;
            }
            MozaLog.Info($"[AZOM] Deleted every setting of {kind}" + (page != Guid.Empty ? $" (page {page:N})" : ""));
            return () =>
            {
                for (int i = undo.Count - 1; i >= 0; i--) undo[i]();
                RaiseChanged();
            };
        }

        // A model's extra wheel device is known by its list, so none may be left.
        private Action TakeWheelStore(Guid page)
        {
            var store = WheelStore(page, seed: false);
            if (store == null) return () => { };
            RemoveWheelStore(page);
            return () =>
            {
                lock (_lock)
                {
                    var reg = Registry;
                    reg.Wheels = new Dictionary<Guid, MozaWheelProfileStore>(reg.Wheels ?? new Dictionary<Guid, MozaWheelProfileStore>()) { [page] = store };
                }
                Wire(DeviceProfileKind.Wheel, page, store);
            };
        }
    }
}
