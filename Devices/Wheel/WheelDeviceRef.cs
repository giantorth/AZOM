using System;

namespace Azom.Devices
{
    /// <summary>
    /// One wheel device definition: the model it serves and its device number.
    /// Device 1 is the model's own definition; further wheels of the same model get
    /// 2, 3, … (docs/multi-wheel-same-model.md). The generic and old-protocol
    /// definitions are device 1 and follow the attached wheel.
    /// </summary>
    internal sealed class WheelDeviceRef : IEquatable<WheelDeviceRef>
    {
        public const int ModelDevice = 1;

        /// <summary>Model prefix; "" = generic, <see cref="MozaDeviceConstants.OldProtocolMarker"/> = old protocol.</summary>
        public string Prefix { get; }

        public int Number { get; }

        /// <summary>The definition's current DescriptorUniqueId; also its wheel page GUID.</summary>
        public Guid DefinitionGuid { get; }

        /// <summary>A model's own definition, which owns a wheel page; the generic and
        /// old-protocol ones follow the attached wheel.</summary>
        public bool IsModelSpecific => Prefix.Length != 0 && Prefix != MozaDeviceConstants.OldProtocolMarker;

        private WheelDeviceRef(string prefix, int number, Guid definitionGuid)
        {
            Prefix = prefix;
            Number = number;
            DefinitionGuid = definitionGuid;
        }

        /// <summary>The wheel device a SimHub DeviceTypeID belongs to; null when it isn't one.</summary>
        public static WheelDeviceRef? FromDeviceTypeId(string? deviceTypeId) =>
            MozaDeviceConstants.TryResolveWheelDevice(deviceTypeId, out var prefix, out var number, out var guid)
            && Guid.TryParse(guid, out var g)
                ? new WheelDeviceRef(prefix, number, g)
                : null;

        /// <summary>Device <paramref name="number"/> of a model; null for an empty prefix.</summary>
        public static WheelDeviceRef? ForModel(string? modelPrefix, int number)
        {
            if (string.IsNullOrEmpty(modelPrefix) || modelPrefix == MozaDeviceConstants.OldProtocolMarker)
                return null;
            return Guid.TryParse(MozaDeviceConstants.ResolveWheelGuid(modelPrefix!, number), out var g)
                ? new WheelDeviceRef(modelPrefix!, Math.Max(number, ModelDevice), g)
                : null;
        }

        public bool Equals(WheelDeviceRef? other) =>
            other is not null
            && Number == other.Number
            && string.Equals(Prefix, other.Prefix, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is WheelDeviceRef d && Equals(d);

        public override int GetHashCode()
        {
            unchecked
            {
                return (StringComparer.OrdinalIgnoreCase.GetHashCode(Prefix) * 397) ^ Number;
            }
        }

        /// <summary>For logs and diagnostics: "W17", "W17 #2", "(generic)".</summary>
        public override string ToString()
        {
            if (Prefix.Length == 0) return "(generic)";
            return Number > ModelDevice ? Prefix + " #" + Number : Prefix;
        }
    }
}
