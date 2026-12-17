using System.Collections.Generic;

namespace Azom.UI.DashboardShare
{
    /// <summary>
    /// What the bundle code needs from the plugin. <see cref="PluginShareCatalog"/> is the
    /// plugin's implementation and the only file here that touches plugin internals, so
    /// the bundle reader, writer and validator also run from a console host.
    /// </summary>
    internal interface IShareCatalog
    {
        /// <summary>Channel URLs an mzdash's text references.</summary>
        ICollection<string> ReferencedChannels(string mzdashText);

        /// <summary>True when Telemetry.json declares the channel, i.e. the plugin feeds it
        /// without a mapping.</summary>
        bool IsKnownChannel(string url);

        /// <summary>Images an mzdash's text references, lower-case (hex, extension).</summary>
        IReadOnlyList<(string Hex, string Ext)> ReferencedImages(string mzdashText);

        /// <summary><paramref name="text"/> with 1.x property names rewritten to 2.0 ones.</summary>
        string NormalizePropertyNames(string text);
    }
}
