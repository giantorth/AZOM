using System;
using System.Reflection;
using SimHub.Plugins.OutputPlugins.GraphicalDash.LedModules;

namespace Azom.Devices.Led
{
    /// <summary>
    /// Reflection swap of SimHub's <c>LedModuleSettings.DeviceDriver</c> (the
    /// setter is protected). Captures the driver that was installed so the
    /// extension's End can put it back — otherwise SimHub keeps referencing
    /// (and Display()-calling) the plugin's closed driver after the extension
    /// is gone.
    /// </summary>
    internal static class LedDriverInjection
    {
        private static readonly PropertyInfo? Prop =
            typeof(LedModuleSettings).GetProperty(
                "DeviceDriver", BindingFlags.Public | BindingFlags.Instance);
        private static readonly MethodInfo? Setter = Prop?.GetSetMethod(nonPublic: true);

        public static bool CanInject => Setter != null;

        /// <summary>Install <paramref name="driver"/>; returns the driver that
        /// was installed before (for restore at End).</summary>
        public static object? Swap(LedModuleSettings settings, object driver)
        {
            var previous = Prop!.GetValue(settings);
            Setter!.Invoke(settings, new[] { driver });
            return previous;
        }

        /// <summary>Restore <paramref name="original"/>, but only if
        /// <paramref name="ours"/> is still the installed driver (a re-attach
        /// may already have swapped in a fresh one).</summary>
        public static void Restore(LedModuleSettings? settings, object? ours, object? original)
        {
            if (settings == null || Setter == null || ours == null) return;
            try
            {
                if (ReferenceEquals(Prop!.GetValue(settings), ours))
                    Setter.Invoke(settings, new[] { original });
            }
            catch (Exception ex) { MozaLog.Debug($"[AZOM] LED driver restore: {ex.Message}"); }
        }

        // StandardProtocolConnectionDevice.Manager is a getter-only auto-property,
        // so the swap goes through its compiler-generated backing field. Resolved
        // by name against the live instance's type: the declaring type only exists
        // on SimHub 9.12+, and this file must stay loadable on older builds.
        private const string ManagerBackingField = "<Manager>k__BackingField";

        /// <summary>
        /// Replace a StandardProtocolConnectionDevice's manager. Returns the manager
        /// that was installed (for restore at End), or null when the field could not
        /// be resolved.
        /// </summary>
        public static object? SwapConnectionManager(object connectionDevice, object manager)
        {
            var field = connectionDevice.GetType().GetField(
                ManagerBackingField, BindingFlags.NonPublic | BindingFlags.Instance);
            if (field == null)
            {
                MozaLog.Warn("[AZOM] Could not find the connection device's Manager backing field");
                return null;
            }

            var previous = field.GetValue(connectionDevice);
            field.SetValue(connectionDevice, manager);
            return previous;
        }

        /// <summary>True for SimHub's <c>StandardProtocolConnectionDevice</c> (by name: 9.12+ only).</summary>
        public static bool IsConnectionDevice(object? instance) =>
            string.Equals(instance?.GetType().FullName,
                "SimHub.Plugins.OutputPlugins.CommonDevices.Devices.StandardProtocolConnectionDevice",
                StringComparison.Ordinal);

        /// <summary>
        /// Take over a haptics composite's connection sub-device and drop it, tab
        /// and all. Its manager is swapped for <paramref name="manager"/> FIRST:
        /// the motors sub-device resolves its driver through the connection device
        /// object it captured at build time, not through the composite's list, so
        /// ShakeIt's output still reaches ours — but <c>GetInstances()</c> walks the
        /// list, so once it's dropped nothing can find it to swap. Dropping it
        /// leaves no primary, so <c>CompositeDeviceInstance.DataUpdate</c> takes its
        /// uniform path with no PrimaryDeviceMissing gating. Kept in place if the
        /// swap fails, so SimHub's own behaviour stands. A new list rather than an
        /// in-place edit: a data-thread enumeration may be running.
        /// </summary>
        /// <returns>The device and the manager it had (for <see cref="RestoreConnectionManager"/>), or nulls.</returns>
        public static (object? Device, object? Previous) TakeOverConnectionDevice(object? linkedDevice, object manager)
        {
            if (!(linkedDevice is SimHub.Plugins.Devices.CompositeDeviceInstance composite)) return (null, null);
            object? device = null;
            foreach (var d in composite.Devices)
                if (IsConnectionDevice(d)) { device = d; break; }
            if (device == null) return (null, null);

            var previous = SwapConnectionManager(device, manager);
            if (previous == null) return (null, null);
            var kept = new System.Collections.Generic.List<SimHub.Plugins.Devices.CompositableDeviceInstance>();
            foreach (var d in composite.Devices)
                if (!ReferenceEquals(d, device)) kept.Add(d);
            composite.Devices = kept;
            return (device, previous);
        }

        /// <summary>Restore a connection device's original manager, but only if ours is still installed.</summary>
        public static void RestoreConnectionManager(object? connectionDevice, object? ours, object? original)
        {
            if (connectionDevice == null || ours == null || original == null) return;
            try
            {
                var field = connectionDevice.GetType().GetField(
                    ManagerBackingField, BindingFlags.NonPublic | BindingFlags.Instance);
                if (field == null) return;
                if (ReferenceEquals(field.GetValue(connectionDevice), ours))
                    field.SetValue(connectionDevice, original);
            }
            catch (Exception ex) { MozaLog.Debug($"[AZOM] Connection manager restore: {ex.Message}"); }
        }
    }
}
