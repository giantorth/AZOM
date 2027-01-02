using System.Collections.Generic;
using System.Linq;
using Azom.Telemetry;
using Azom.Telemetry.Dashboard;

namespace Azom.UI.DjsonImport
{
    /// <summary>
    /// Adapts the plugin's channel catalog to the conversion pipeline.
    ///
    /// <para>This is the <b>only</b> file in <c>UI/DjsonImport</c> that touches plugin
    /// internals, which is what keeps everything else runnable from a plain console host
    /// over the whole SimHub template corpus.</para>
    /// </summary>
    public static class PluginChannelCatalog
    {
        /// <summary>Every channel Telemetry.json declares, with its pristine default
        /// binding (never a per-dashboard or master-mapper override — the converter must
        /// resolve against the shipped catalog, not one user's remapping).</summary>
        public static IEnumerable<ChannelRow> Rows(DashboardProfileStore store)
        {
            foreach (var entry in store.EnumerateTelemetryChannels())
                yield return new ChannelRow(entry.Url, entry.DefaultProperty,
                                            entry.Compression, entry.PackageLevel);
        }

        /// <summary>A converter wired to the plugin's catalog and SimHub's properties.</summary>
        internal static DjsonConverter CreateConverter(AzomPlugin plugin)
            => new DjsonConverter(new ChannelResolver(Rows(plugin.DashProfileStore)))
            {
                Properties = new SimHubProperties(plugin),
                ScriptRoot = DashboardScriptHost.Root,
            };

        /// <summary>SimHub's properties as they are now.</summary>
        private sealed class SimHubProperties : IPropertySource
        {
            private readonly AzomPlugin _plugin;
            private readonly HashSet<string> _prefixes;

            public SimHubProperties(AzomPlugin plugin)
            {
                _plugin = plugin;
                _prefixes = new HashSet<string>(plugin.GetAllSimHubPropertyNames().Select(n => n.Split('.')[0]), System.StringComparer.OrdinalIgnoreCase);
            }

            // A plain property only: "@internal/" and formulas are the mapper's own.
            public object? Get(string name)
                => name.StartsWith("@", System.StringComparison.Ordinal) || NCalcExpressionEvaluator.LooksLikeExpression(name) ? null : _plugin.GetPropertyValueForDisplay(name);

            public bool HasPrefix(string prefix) => _prefixes.Contains(prefix);
        }
    }
}
