using System;
using System.Collections.Generic;
using Azom.Resources;

namespace Azom.Settings
{
    /// <summary>The factory wheelbase LFE presets. Seeded into the editable list
    /// (AzomPluginSettings.BaseLfePresets); from then on they are ordinary presets.</summary>
    internal static class BaseLfePresetLibrary
    {
        // Bump when Factory changes so existing libraries get refreshed.
        private const int CurrentSeedVersion = 2;

        private static List<BaseLfePreset> Factory() => new List<BaseLfePreset>
        {
            new BaseLfePreset { Name = Strings.Label_Defaults, Settings = new BaseLfeSettings() },
            new BaseLfePreset { Name = Strings.Preset_AdditiveEngine, Settings = BaseLfeSettings.AdditiveEngine() },
            new BaseLfePreset { Name = Strings.Preset_BigRig, Settings = BaseLfeSettings.BigRig() },
            new BaseLfePreset { Name = Strings.Preset_DetunedV8, Settings = BaseLfeSettings.DetunedV8() },
            new BaseLfePreset { Name = Strings.Preset_RoadRumble, Settings = BaseLfeSettings.RoadRumble() },
        };

        /// <summary>
        /// Bring the list up to the current seed version: adds missing factory presets and
        /// refreshes factory-NAMED ones to the latest definition; user-named presets are
        /// never touched. True when the settings changed and need saving.
        /// </summary>
        internal static bool Seed(AzomPluginSettings? settings)
        {
            if (settings == null || settings.BaseLfePresetsSeedVersion >= CurrentSeedVersion) return false;
            var list = settings.BaseLfePresets ??= new List<BaseLfePreset>();
            foreach (var f in Factory())
            {
                var existing = list.Find(u => string.Equals(u.Name, f.Name, StringComparison.OrdinalIgnoreCase));
                if (existing != null) existing.Settings = f.Settings;
                else list.Add(f);
            }
            settings.BaseLfePresetsSeedVersion = CurrentSeedVersion;
            return true;
        }
    }
}
