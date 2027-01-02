using System;
using Azom.Integration;
using Azom.Settings;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;

namespace Azom
{
    /// <summary>
    /// Coexistence with AZOM 1.x and the first-run import of its settings
    /// (Integration/Legacy/LegacyPlugin.cs, Settings/Common/LegacySettingsMigration.cs).
    /// Dormant mode: an AZOM 1.x that predates 1.7.8 is enabled this session, so
    /// this plugin registers nothing, deploys nothing, opens no ports and saves
    /// no settings. See docs/azom-2.0-migration.md.
    /// </summary>
    public partial class AzomPlugin
    {
        /// <summary>SimHub settings key: PluginsData\Common\AzomPlugin.Settings.json.</summary>
        internal const string SettingsKey = "Settings";

        private bool _dormant;
        private string? _dormantLanguage;

        internal bool IsDormant => _dormant;

        private void InitDormant(PluginManager pluginManager)
        {
            _dormant = true;
            _pluginManager = pluginManager;
            // Lets any callback from an earlier active instance in this process bail.
            IsShuttingDown = true;
            MozaLog.Info("[AZOM] Dormant: AZOM 1.x owns the hardware this session");

            // An earlier plugin reload in this process may have been active and kept
            // the wire, motion lane and SDK stub alive for reuse. Hand them over.
            ReleasePersistentHardware();

            // 1.x keeps running until the restart; it no longer loads after it.
            LegacyPlugin.RetireIfPresent();

            // Read-only, for the panel's language: our own settings, else 1.x's.
            try
            {
                var raw = this.ReadCommonSettings<JObject?>(SettingsKey, () => null)
                    ?? LegacySettingsMigration.ReadLegacyRaw(pluginManager);
                _dormantLanguage = (string?)raw?["PreferredLanguage"];
            }
            catch { }
        }

        // No 2.0 settings yet: import 1.x's, else a fresh install's defaults.
        private AzomPluginSettings LoadSettings(PluginManager pluginManager)
        {
            AzomPluginSettings? migrated = null;
            var settings = this.ReadCommonSettings(SettingsKey,
                () => (migrated = LegacySettingsMigration.TryMigrate(pluginManager))
                      ?? AzomPluginSettings.CreateForNewInstall());
            if (migrated != null)
            {
                // Saved now, so an import never runs twice.
                try { this.SaveCommonSettings(SettingsKey, settings); }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM] Could not save the imported settings: {ex.GetType().Name}: {ex.Message}");
                }
            }
            return settings;
        }

        private System.Windows.Controls.Control CreateDormantControl()
        {
            var c = Resources.LanguageResolver.Resolve(_dormantLanguage);
            if (!System.Threading.Thread.CurrentThread.CurrentUICulture.Equals(c))
                System.Threading.Thread.CurrentThread.CurrentUICulture = c;
            return new UI.LegacyDormantPanel(this);
        }
    }
}
