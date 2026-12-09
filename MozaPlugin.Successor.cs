using System;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;

namespace MozaPlugin
{
    /// <summary>
    /// Dormant mode: AZOM 2.0 (AzomPlugin.dll) is enabled this session, so this
    /// plugin registers nothing, deploys nothing, opens no ports and saves no
    /// settings. See Integration/SuccessorPlugin.cs.
    /// </summary>
    public partial class MozaPlugin
    {
        private bool _dormant;
        private string? _dormantLanguage;

        internal bool IsDormant => _dormant;

        private void InitDormant(PluginManager pluginManager)
        {
            _dormant = true;
            _pluginManager = pluginManager;
            // Lets any callback from an earlier active instance in this process bail.
            IsShuttingDown = true;
            MozaLog.Info("[AZOM] Dormant: AZOM 2.0 owns the hardware this session");

            // An earlier plugin reload in this process may have been active and kept
            // the wire, motion lane and SDK stub alive for reuse. Hand them over.
            ReleasePersistentHardware();

            // Read-only, for the panel's language.
            try
            {
                var raw = this.ReadCommonSettings<JObject?>("MozaPluginSettings", () => null);
                _dormantLanguage = (string?)raw?["PreferredLanguage"];
            }
            catch { }
        }

        private System.Windows.Controls.Control CreateDormantControl()
        {
            var c = Resources.LanguageResolver.Resolve(_dormantLanguage);
            if (!System.Threading.Thread.CurrentThread.CurrentUICulture.Equals(c))
                System.Threading.Thread.CurrentThread.CurrentUICulture = c;
            return new UI.SuccessorDormantPanel(this);
        }
    }
}
