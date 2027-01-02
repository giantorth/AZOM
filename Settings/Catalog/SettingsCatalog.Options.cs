using System;
using Azom.Devices.MBooster;
using Azom.Resources;
using Azom.Settings;

namespace Azom.Settings.Catalog
{
    internal sealed partial class SettingsCatalog
    {
        private void AddOptions()
        {
            CatalogSetting O(string id, Func<string> label, string meaning, Func<AzomPluginSettings, bool> get, Action<AzomPluginSettings, bool> set, Action<bool>? live = null)
                => Flag("options." + id, () => Shared, label, meaning, get, set, live);

            O("apply_profile_on_launch", () => Strings.SliderLabel_ApplyProfileOnLaunch,
                "Send the profile's settings to the devices when SimHub starts. Off, they keep what they hold until a profile is switched to.",
                s => s.AutoApplyProfileOnLaunch, (s, v) => s.AutoApplyProfileOnLaunch = v);
            O("streamer_mode", () => Strings.SliderLabel_StreamerMode, "Hide serial numbers and hardware ids in AZOM's window.",
                s => s.StreamerMode, (s, v) => s.StreamerMode = v);
            O("pause_haptics_without_wheel", () => Strings.SliderLabel_PauseHapticsWithoutWheel, "Stop the wheelbase's vibration while no steering wheel is attached.",
                s => s.PauseWheelbaseHapticsWhenWheelRemoved, (s, v) => s.PauseWheelbaseHapticsWhenWheelRemoved = v);
            O("detect_ab9", () => Strings.SliderLabel_Ab9Detection, "Look for an AB9 or AB6 shifter.",
                s => s.Ab9DetectionEnabled, (s, v) => _plugin.SetAb9DetectionEnabled(v));
            O("show_all_tabs", () => Strings.SliderLabel_ShowAllTabs, "Show every tab, also those of devices that aren't connected.",
                s => s.ShowAllTabs, (s, v) => s.ShowAllTabs = v);
            Stored<AzomPluginSettings>("options.led_keepalive", () => Shared, () => Strings.SliderLabel_KeepaliveTimeout,
                "How long after the last activity AZOM keeps the wheel and dash awake before they may go to sleep.", new NumberValue(0, 300, " s", 5),
                s => s.WheelKeepaliveTimeoutSec, (s, v) => s.WheelKeepaliveTimeoutSec = v);
            Stored<AzomPluginSettings>("options.live_torque_interval", () => Shared, () => Strings.SliderLabel_LiveTorqueInterval,
                "How often the wheelbase's live torque is read.", new NumberValue(20, 1000, " ms", 10),
                s => s.LiveTorquePollIntervalMs, (s, v) => s.LiveTorquePollIntervalMs = v);

            int clutch = _all.Count;
            Stored<AzomPluginSettings>("options.clutch_source", () => Shared, () => Strings.Label_ClutchSource,
                "Where the clutch position comes from for the bite point and its effects in SimHub's ShakeIt: the mBooster clutch pedal, the game, a formula, or another controller's axis.",
                new ChoiceValue(("mbooster", (int)MBoosterBitePointSource.MBoosterPedal), ("game", (int)MBoosterBitePointSource.Game),
                    ("formula", (int)MBoosterBitePointSource.Formula), ("controller axis", (int)MBoosterBitePointSource.HidAxis)),
                s => (int)s.MBoosterBitePointSource, (s, v) => _plugin.ChosenBitePointSource = (MBoosterBitePointSource)v)
                .Conflict = (shown, _) => (string?)shown("options.clutch_source") == "controller axis" && _plugin.BitePointHidAxis == null
                    ? "options.clutch_source: the user has to pick the controller axis in AZOM's ShakeIt bite point effect first." : null;
            Formula<AzomPluginSettings>("options.clutch_source_formula", () => Shared, () => $"{Strings.Label_ClutchSource}: {Strings.SliderLabel_Formula}",
                "The clutch position with options.clutch_source on formula: 0 released, 100 pressed.",
                s => s.MBoosterBitePointSourceFormula, (s, v) => _plugin.BitePointSourceFormula = v).Related = new[] { "options.clutch_source" };
            Each(clutch, s => s.Unavailable = () => _plugin.BitePointSourceIsMBoosterClutch
                ? "the mBooster clutch pedal is always the source while AZOM drives its effects." : null);
        }
    }
}
