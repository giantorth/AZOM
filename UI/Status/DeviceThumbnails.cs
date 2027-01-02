using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Azom.Devices;
using Azom.Devices.Extensions;

namespace Azom.UI
{
    /// <summary>
    /// The embedded product renders (DeviceTemplates/Thumbnails) for Status tab
    /// rows: the same art keys the device definitions' thumbnail.png sidecars use,
    /// decoded once at row size and frozen.
    /// </summary>
    internal static class DeviceThumbnails
    {
        // Twice DeviceStatusRowTemplate's 36 px picture height, for high-DPI screens.
        private const int DecodeHeight = 72;

        // Peripherals with no SimHub definition, keyed by product; pedals are keyed
        // by the model name they report instead (KeyForPedals).
        public const string Handbrake = "HBP";
        public const string ShifterHgp = "HGP";
        public const string ShifterSgp = "SGP";
        // A passive pedal wired into an mBooster.
        public const string PassivePedal = "CRP2";
        public const string Motion = "HMA150";
        // AB9 and AB6 by MozaUsbIds.ActiveShifterShortName; none while it can't tell them apart.
        public const string Ab9 = "AB9";
        public const string Ab6 = "AB6";
        public const string Stalks = "Stalks";

        private static readonly Dictionary<string, ImageSource?> Cache =
            new Dictionary<string, ImageSource?>(StringComparer.Ordinal);

        /// <summary>Art key for a detected device, or empty when it has none.</summary>
        public static string KeyFor(DeviceIdentity identity)
        {
            switch (identity.Kind)
            {
                case DeviceIdentityKind.Base:
                    return identity.Model.Length != 0 ? DeviceDefinitionDeployer.BaseThumbnailKey(identity.Model) : "";
                case DeviceIdentityKind.Wheel:
                    return identity.Model.Length != 0 ? WheelModelInfo.ExtractPrefix(identity.Model) : "";
                case DeviceIdentityKind.DashCm1: return DeviceDefinitionDeployer.DashCm1ThumbnailKey;
                case DeviceIdentityKind.DashCm2: return DeviceDefinitionDeployer.DashCm2ThumbnailKey;
                case DeviceIdentityKind.PedalHaptics: return DeviceDefinitionDeployer.PedalHapticsThumbnailKey;
                case DeviceIdentityKind.MBooster: return DeviceDefinitionDeployer.MBoosterThumbnailKey;
                case DeviceIdentityKind.Fcs: return DeviceDefinitionDeployer.FcsThumbnailKey;
                default: return "";
            }
        }

        /// <summary>
        /// Art key for a pedal set: the model name it reports, as the wheels' art is
        /// keyed by theirs. Only "SRP" has been seen on the wire (bundle 65HZBQJT);
        /// another set gets its picture once its name is known and its render is
        /// filed under that name.
        /// </summary>
        public static string KeyForPedals(string? modelName) => modelName?.Trim() ?? "";

        /// <summary>Art key for a SimHub device definition, or empty when it has none.</summary>
        public static string KeyForTypeId(string typeId)
        {
            var wheel = MozaDeviceConstants.GetWheelModelPrefix(typeId);
            if (wheel != null)
                return wheel == MozaDeviceConstants.OldProtocolMarker ? "" : wheel;
            var baseModel = MozaDeviceConstants.GetBaseModelPrefix(typeId);
            if (baseModel != null)
                return baseModel.Length != 0 ? DeviceDefinitionDeployer.BaseThumbnailKey(baseModel) : "";
            if (MozaDeviceConstants.IsDashCm1Device(typeId)) return DeviceDefinitionDeployer.DashCm1ThumbnailKey;
            if (MozaDeviceConstants.IsDashCm2Device(typeId)) return DeviceDefinitionDeployer.DashCm2ThumbnailKey;
            if (MozaDeviceConstants.IsPedalHapticsDevice(typeId)) return DeviceDefinitionDeployer.PedalHapticsThumbnailKey;
            if (MozaDeviceConstants.IsMBoosterShakeItDevice(typeId)) return DeviceDefinitionDeployer.MBoosterThumbnailKey;
            if (MozaDeviceConstants.IsFcsDevice(typeId)) return DeviceDefinitionDeployer.FcsThumbnailKey;
            return "";
        }

        /// <summary>The render for <paramref name="key"/>, or null when none ships.</summary>
        public static ImageSource? Get(string? key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            lock (Cache)
            {
                if (Cache.TryGetValue(key!, out var cached)) return cached;
                ImageSource? image = null;
                try
                {
                    var bytes = DeviceDefinitionDeployer.ReadThumbnail(key);
                    if (bytes != null)
                    {
                        var bitmap = new BitmapImage();
                        bitmap.BeginInit();
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.DecodePixelHeight = DecodeHeight;
                        bitmap.StreamSource = new MemoryStream(bytes);
                        bitmap.EndInit();
                        bitmap.Freeze();
                        image = bitmap;
                    }
                }
                catch (Exception ex)
                {
                    MozaLog.DebugIfChanged("status-thumbnail-" + key, $"[AZOM] Status tab: could not load the '{key}' render: {ex.Message}");
                }
                Cache[key!] = image;
                return image;
            }
        }
    }
}
