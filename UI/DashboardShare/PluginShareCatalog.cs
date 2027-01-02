using System.Collections.Generic;
using Azom.Settings;
using Azom.Telemetry.Dashboard;

namespace Azom.UI.DashboardShare
{
    /// <summary><see cref="IShareCatalog"/> over the plugin's own channel catalog and
    /// mzdash parsing, so a bundle is judged exactly as the plugin will use it.</summary>
    internal sealed class PluginShareCatalog : IShareCatalog
    {
        private readonly DashboardProfileStore _store;

        public PluginShareCatalog(DashboardProfileStore store) => _store = store;

        public ICollection<string> ReferencedChannels(string mzdashText)
            => DashboardProfileStore.ReferencedChannelUrls(mzdashText);

        public bool IsKnownChannel(string url)
            => _store.TryResolveDefaultBinding(url, out _, out _, includeProfileDefaults: false);

        public IReadOnlyList<(string Hex, string Ext)> ReferencedImages(string mzdashText)
            => DashboardImageResolver.References(mzdashText);

        public string NormalizePropertyNames(string text)
            => LegacySettingsMigration.RewriteLegacyNames(text);
    }
}
