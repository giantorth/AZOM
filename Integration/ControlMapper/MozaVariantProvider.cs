using System;
using Azom.Devices;
using Azom.Protocol;
using SimHub.Plugins.OutputPlugins.ControlRemapper.Variants;

namespace Azom.Integration
{
    /// <summary>
    /// Reports the currently-attached MOZA wheel model as an
    /// <see cref="IVariantProvider"/> variant string, so SimHub's Control
    /// Mapper can key per-wheel button mappings off
    /// <c>(VID, PID, Variant)</c> instead of <c>(VID, PID)</c> alone.
    ///
    /// Every MOZA wheel connects through one wheelbase USB endpoint, so
    /// Windows / DirectInput see them all as the same controller — without
    /// this provider, swapping from (say) CS Pro to KS Pro would have the
    /// new wheel inherit the previous wheel's button mappings. This is the
    /// same problem Fanatec and Simucube solve via their own bundled
    /// providers in <c>SimHub.Plugins.dll</c>.
    ///
    /// Implements <see cref="IVariantProvider"/> (GetVariant + the
    /// <c>VariantChanged</c> event). SimHub's <c>VariantHelper</c> subscribes only
    /// to the providers it creates itself, so <see cref="ControlMapperBridge"/>
    /// listens to <see cref="VariantChanged"/> and requests the controller
    /// re-enumeration on wheel hot-swap.
    /// </summary>
    public class MozaVariantProvider : IVariantProvider
    {
        /// <summary>
        /// Fired by <see cref="Poll"/> when the resolved variant string
        /// changes (wheel attached, detached, or hot-swapped). Consumed by
        /// <see cref="ControlMapperBridge"/>; SimHub never subscribes to a
        /// provider it didn't create.
        /// </summary>
        public event EventHandler? VariantChanged;

        private string? _lastVariant;

        public string? GetVariant(int vendorid, int productid)
        {
            if (vendorid != MozaProtocol.VendorId) return null;
            ushort pid = unchecked((ushort)productid);
            if (!MozaUsbIds.IsWheelbasePid(pid) && !MozaUsbIds.IsHubPid(pid))
                return null;
            return ComputeCurrentVariant();
        }

        /// <summary>
        /// Canonical wheel-variant resolution from live plugin state, shared by
        /// <see cref="GetVariant"/>, <see cref="Poll"/>, and
        /// <see cref="ControlMapperBridge"/>'s auto-create / detach paths.
        /// </summary>
        internal static string? ComputeCurrentVariant()
        {
            var plugin = AzomPlugin.Instance;
            if (plugin == null) return null;
            // ES/ESX (old-protocol) wheels are base-proxied at dev 0x13 and report
            // the wheelbase's identity, not their own — no serial way to read the
            // wheel's model. Treat any old-protocol wheel as the "ES" variant
            // (a fixed identity key, not localized — same as the friendly names).
            string model = plugin.Data?.WheelModelName ?? string.Empty;
            if (plugin.IsOldWheelDetected) return WithDeviceNumber("ES", plugin, model);
            if (string.IsNullOrEmpty(model)) return null;
            string prefix = WheelModelInfo.ExtractPrefix(model);
            if (string.IsNullOrEmpty(prefix)) return null;
            return WithDeviceNumber(WheelModelInfo.GetFriendlyName(prefix), plugin, model);
        }

        // Device 2+ of a model (multiple wheels per model) is its own variant,
        // "CS Pro #2", so each rim keeps its own button mappings; device 1 keeps
        // the plain name and with it every existing mapping. Fixed, so a SimHub
        // device rename never orphans mappings. No variant while the rim's device
        // is pending, so it changes once, not via device 1's.
        private static string? WithDeviceNumber(string variant, AzomPlugin plugin, string model)
        {
            if (string.IsNullOrEmpty(model)) return variant;
            var device = plugin.GetCurrentWheelDevice();
            if (device == null) return null;
            return device.Number > WheelDeviceRef.ModelDevice
                ? variant + " #" + device.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : variant;
        }

        /// <summary>
        /// Compare the freshly-resolved variant against the cached value and
        /// fire <see cref="VariantChanged"/> when they differ. Called once
        /// per <see cref="AzomPlugin.DataUpdate"/> tick via
        /// <see cref="ControlMapperBridge.Poll"/>.
        /// </summary>
        internal void Poll()
        {
            string? current = ComputeCurrentVariant();
            if (current == _lastVariant) return;

            string before = _lastVariant ?? "<none>";
            string after = current ?? "<none>";
            _lastVariant = current;

            MozaLog.Debug(
                $"[AZOM] ControlMapper variant changed: '{before}' -> '{after}'");

            try { VariantChanged?.Invoke(this, EventArgs.Empty); }
            catch (Exception ex)
            {
                MozaLog.Warn(
                    $"[AZOM] ControlMapper VariantChanged subscriber threw: {ex.Message}");
            }
        }
    }
}
