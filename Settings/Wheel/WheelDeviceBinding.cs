using System;

namespace Azom.Settings
{
    /// <summary>
    /// One wheel identity's device while multiple wheels per model is on
    /// (<see cref="AzomPluginSettings.WheelDevices"/>): rims of model
    /// <see cref="Prefix"/> whose <see cref="IdentityKey"/> settles use device
    /// <see cref="Number"/>. Several identities may share a number. Never mutated
    /// after it is in the list; a change replaces it.
    /// </summary>
    public sealed class WheelDeviceBinding
    {
        /// <summary>Wheel model prefix (e.g. "W17").</summary>
        public string Prefix { get; set; } = "";

        /// <summary>1 = the model's own device; 2+ = its extra devices.</summary>
        public int Number { get; set; } = 1;

        /// <summary>A <c>Devices.WheelIdentity</c> key: a hash, never the raw serial or UID.</summary>
        public string IdentityKey { get; set; } = "";

        /// <summary>Last characters of the serial / UID, for display.</summary>
        public string IdentityTail { get; set; } = "";

        public DateTime FirstSeenUtc { get; set; }

        public DateTime LastSeenUtc { get; set; }

        internal WheelDeviceBinding WithNumber(int number)
        {
            var b = With(IdentityKey, IdentityTail, LastSeenUtc);
            b.Number = number;
            return b;
        }

        internal WheelDeviceBinding With(string identityKey, string identityTail, DateTime lastSeenUtc) => new WheelDeviceBinding
        {
            Prefix = Prefix,
            Number = Number,
            IdentityKey = identityKey,
            IdentityTail = identityTail,
            FirstSeenUtc = FirstSeenUtc,
            LastSeenUtc = lastSeenUtc,
        };
    }
}
