using System;
using System.Collections.Generic;
using Azom.Integration;
using SimHub.Plugins.Devices;
using SimHub.Plugins.Devices.DeviceExtensions;

namespace Azom.Devices.Extensions
{
    /// <summary>
    /// Tells SimHub to attach MozaWheelDeviceExtension to MOZA wheel devices.
    /// SimHub discovers this via assembly scanning for IDeviceExtensionFilter implementations.
    /// </summary>
    public class MozaDeviceExtensionFilter : IDeviceExtensionFilter
    {
        public IEnumerable<Type> GetExtensionsTypes(DeviceInstance device)
        {
            var typeId = device.DeviceDescriptor.DeviceTypeID ?? "";

            MozaLog.Debug($"[AZOM] ExtensionFilter checking DeviceTypeID: {typeId}");

            var types = new List<Type>();

            // Any known wheel device ID (old template, new generic, old-protocol) → wheel extension
            if (MozaDeviceConstants.GetWheelModelPrefix(typeId) != null)
                types.Add(typeof(MozaWheelDeviceExtension));

            if (MozaDeviceConstants.IsDashDevice(typeId))
                types.Add(typeof(MozaDashDeviceExtension));

            if (MozaDeviceConstants.IsPedalHapticsDevice(typeId))
                types.Add(typeof(MozaPedalHapticsDeviceExtension));

            if (MozaDeviceConstants.IsMBoosterShakeItDevice(typeId))
                types.Add(typeof(MozaMBoosterDeviceExtension));

            if (MozaDeviceConstants.IsBaseDevice(typeId))
                types.Add(typeof(MozaBaseDeviceExtension));

            if (MozaDeviceConstants.IsFcsDevice(typeId))
                types.Add(typeof(MozaFcsDeviceExtension));

            if (types.Count == 0) return types;

            // AZOM 1.x attaches extensions with these same names; two on one device
            // make every device save throw.
            if (LegacyPlugin.WithholdExtensions)
            {
                MozaLog.Debug($"[AZOM] ExtensionFilter: AZOM 1.x attaches its extensions, none for {typeId}");
                return Array.Empty<Type>();
            }
            return types;
        }
    }
}
