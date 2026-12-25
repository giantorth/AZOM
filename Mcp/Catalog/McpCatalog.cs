using System;
using System.Collections.Generic;
using System.Linq;
using Azom.Hardware;
using Azom.Settings;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;
using SimHub.Plugins.ProfilesCommon;

namespace Azom.Mcp
{
    /// <summary>
    /// Every setting an MCP client can see, built for one call: what is connected decides
    /// the ranges, the wheel's LED counts and which pedals and channels exist. UI thread.
    /// Each area has its own file.
    /// </summary>
    internal sealed partial class McpCatalog
    {
        private readonly AzomPlugin _plugin;
        private readonly MozaData _data;
        private readonly HardwareApplier _hw;
        private readonly List<McpSetting> _all = new List<McpSetting>();

        internal static readonly (string Id, string Covers)[] Areas =
        {
            ("base", "Wheelbase force feedback: strength, rotation, damping, protection, equalizer and output curve"),
            ("base_options", "Wheelbase settings outside the profiles: standby, startup music, Bluetooth, Forza compatibility"),
            ("base_lights", "Wheelbase ambient lights"),
            ("lfe", "Wheelbase low-frequency effects: engine, ABS and gear shift vibration"),
            ("pedals", "Pedal ranges, directions and output curves (CRP, SRP and similar)"),
            ("pedal_haptics", "S12 pedal vibration effects"),
            ("mbooster", "mBooster pedals: feel, load cell and vibration effects, per pedal"),
            ("handbrake", "Handbrake mode, range and curve"),
            ("shifter", "HGP and SGP shifters"),
            ("stalks", "Multi-function stalks: button box or truck sim mode, keys and what each position does"),
            ("ab9", "AB9 / AB6 active shifter: layout, feel and vibration"),
            ("wheel", "Steering wheel inputs: paddles, clutch point, knobs and joystick"),
            ("wheel_leds", "Steering wheel LED modes, colours, idle and sleep effects"),
            ("wheel_screen", "The wheel's own screen: brightness, standby and which dashboard is on"),
            ("dash", "CM1 / CM2 dash: LEDs, screen and which dashboard is on"),
            ("fcs", "FCS panel: button lights, and whether its sticks are axes or buttons"),
            ("channels", "Which SimHub value or formula feeds each field of the dashboard on show, and its scale on a CM1 or FSR V1"),
            ("motion", "HMA150 motion effects"),
            ("options", "AZOM's own options"),
        };

        // Listing the channels reads every SimHub property name.
        private readonly bool _withChannels;
        private readonly Action _reResolve;

        internal McpCatalog(AzomPlugin plugin, bool withChannels)
        {
            _plugin = plugin;
            _withChannels = withChannels;
            _reResolve = () => plugin.ChannelMapping.ReResolveAll();
            _data = plugin.Data;
            _hw = plugin.HardwareApplier;
            Main = ListOf("main", "main", () => plugin.Settings?.ProfileStore);
            Shared = OneFor("shared", "every profile", () => plugin.Settings, Guid.Empty);
            WheelList = ListOf("wheel", "steering wheel", () => plugin.GetCurrentWheelPageGuid() is Guid g
                ? plugin.DeviceProfiles?.WheelStore(g, seed: true) : null);
            DashList = ListOf("dash", "dash", () => plugin.DeviceProfiles?.CurrentDashPageGuid is Guid g
                ? plugin.DeviceProfiles.DashStore(g, seed: true) : null);
            FcsList = ListOf("fcs", "FCS", () => plugin.IsFcsDetected ? plugin.DeviceProfiles?.FcsStore(DeviceProfileCoordinator.FcsPageGuid, seed: true) : null);
            BasePage = ListOf("wheelbase", "wheelbase", () => plugin.BaseSettingsHome?.HoldingList is Guid g && g != BaseSettingsHome.MainList
                ? plugin.DeviceProfiles?.BaseStore(g, seed: false) : null);
            MBoosterPage = ListOf("mbooster", "mBooster", () => plugin.MBoosterSettingsHome?.OnDevice == true
                ? plugin.DeviceProfiles?.MBoosterStore(seed: false) : null);
            ChannelDefaults = ListOf("channel_defaults", "channel defaults", () => plugin.Settings?.ChannelDefaultsStore);

            AddBase();
            AddBaseOptions();
            AddBaseLights();
            AddLfe();
            AddPedals();
            AddPedalHaptics();
            AddMBooster();
            AddHandbrake();
            AddShifters();
            AddStalks();
            AddAb9();
            AddWheel();
            AddWheelLeds();
            AddWheelScreen();
            AddDash();
            AddFcs();
            AddChannels();
            AddMotion();
            AddOptions();
        }

        internal IReadOnlyList<McpSetting> Settings => _all;

        // ===== Profile lists =====

        internal readonly McpProfileList Main, Shared, WheelList, DashList, FcsList, BasePage, MBoosterPage, ChannelDefaults;

        internal McpProfileList[] ProfileLists => new[] { Main, BasePage, WheelList, DashList, FcsList, MBoosterPage, ChannelDefaults };

        /// <summary>The Base tab's settings: the main profiles, or the wheelbase's own.</summary>
        private McpProfileList BaseList => _plugin.BaseSettingsHome?.HoldingList is Guid g && g == BaseSettingsHome.MainList ? Main : BasePage;
        private McpProfileList MBoosterList => _plugin.MBoosterSettingsHome?.OnDevice == true ? MBoosterPage : Main;

        private static McpProfileList ListOf<TProfile, TStore>(string id, string title, Func<ActiveProfileTrackingStore<TProfile, TStore>?> store)
            where TProfile : ProfileBase<TProfile, TStore>, IProfile, IProfile<TProfile, TStore>, new()
            where TStore : class, IProfileSettings<TProfile>
        {
            McpProfile Row(TProfile p, TProfile? current) => new McpProfile
            {
                Id = p.ProfileId, Name = p.Name ?? "", Game = p.GameCode ?? "",
                Cars = string.Join(", ", new[] { p.CarChoice }.Concat(p.CarChoices ?? Enumerable.Empty<CarChoice>())
                    .Select(c => string.IsNullOrEmpty(c?.CarModel) ? c?.CarId : c!.CarModel).Where(c => !string.IsNullOrEmpty(c)).Distinct()),
                Active = ReferenceEquals(p, current), Target = p,
            };
            return new McpProfileList
            {
                Id = id,
                Title = title,
                Profiles = () =>
                {
                    var s = store();
                    return s == null ? Array.Empty<McpProfile>()
                        : s.Profiles.Where(p => p != null).Select(p => Row(p, s.CurrentProfile)).ToArray();
                },
                Copy = (from, name, game) =>
                {
                    var copy = ((TProfile)from.Target).Clone();
                    copy.Name = name;
                    copy.CarChoice = null;
                    copy.CarChoices?.Clear();
                    if (game != null) copy.GameCode = game;
                    store()!.AddProfile(copy, false);
                    return Row(copy, store()!.CurrentProfile);
                },
                Rename = (p, name) => ((TProfile)p.Target).Name = name,
                Activate = p => store()!.CurrentProfile = (TProfile)p.Target,
            };
        }

        /// <summary>A list of one, for settings every profile shares.</summary>
        private static McpProfileList OneFor(string id, string title, Func<object?> target, Guid page) => new McpProfileList
        {
            Id = id, Title = title, IsProfiled = false,
            Profiles = () => target() is object t
                ? new[] { new McpProfile { Id = page, Name = title, Active = true, Target = t } } : Array.Empty<McpProfile>(),
        };

        // ===== Building blocks =====

        private McpSetting Add(McpSetting s)
        {
            _all.Add(s);
            return s;
        }

        private static JToken? Raw(int value, int unset = -1) => value == unset ? null : new JValue((long)value);

        /// <summary>An int member where <paramref name="unset"/> means "no value of its own".</summary>
        private McpSetting Int<T>(string id, Func<McpProfileList> list, Func<string> label, string meaning, McpValue value,
            Func<T, int> get, Action<T, int> set, Action<int>? live = null, int unset = -1) where T : class
            => Add(new McpSetting
            {
                Id = id, HeldBy = list, Label = label, Meaning = meaning, Value = value,
                Get = p => Raw(get((T)p), unset),
                Set = (p, raw, inUse) =>
                {
                    set((T)p, (int)raw);
                    if (inUse) live?.Invoke((int)raw);
                },
                Clear = (p, _) => set((T)p, unset),
            });

        private McpSetting Flag<T>(string id, Func<McpProfileList> list, Func<string> label, string meaning,
            Func<T, bool> get, Action<T, bool> set, Action<bool>? live = null) where T : class
            => Add(new McpSetting
            {
                Id = id, HeldBy = list, Label = label, Meaning = meaning, Value = McpToggle.Bool(),
                Get = p => new JValue(get((T)p)),
                Set = (p, raw, inUse) =>
                {
                    set((T)p, (bool)raw);
                    if (inUse) live?.Invoke((bool)raw);
                },
            });

        private McpSetting Real<T>(string id, Func<McpProfileList> list, Func<string> label, string meaning, McpNumber value,
            Func<T, double> get, Action<T, double> set) where T : class
        {
            value.WholeRaw = false;
            return Add(new McpSetting
            {
                Id = id, HeldBy = list, Label = label, Meaning = meaning, Value = value,
                Get = p => new JValue(get((T)p)),
                Set = (p, raw, _) => set((T)p, (double)raw),
            });
        }

        /// <summary>A list member, replaced as a whole: the settings writer reads it on another thread.</summary>
        private McpSetting Ints<T>(string id, Func<McpProfileList> list, Func<string> label, string meaning, McpList value,
            Func<T, int[]?> get, Action<T, int[]?> set, Action<int[]>? live = null) where T : class
            => Add(new McpSetting
            {
                Id = id, HeldBy = list, Label = label, Meaning = meaning, Value = value,
                Get = p => get((T)p) is int[] a ? new JArray(a.Select(v => (object)(long)v)) : null,
                Set = (p, raw, inUse) =>
                {
                    var next = raw.Select(v => (int)v).ToArray();
                    // Entries past the ones shown (another wheel's LEDs, say) stay as they are.
                    var old = get((T)p);
                    if (old != null && old.Length > next.Length) next = next.Concat(old.Skip(next.Length)).ToArray();
                    set((T)p, next);
                    if (inUse) live?.Invoke(next);
                },
                Clear = (p, _) => set((T)p, null),
            });

        private static McpText Formula(string format = "a SimHub property in brackets, like [DataCorePlugin.GameData.Rpms], or an NCalc formula; empty for none") => new McpText
        {
            MaxLength = UI.DashboardShare.ShareFormulaPolicy.MaxLength,
            Format = format,
            Check = f =>
            {
                if (f.Length == 0) return null;
                var check = UI.DashboardShare.ShareFormulaPolicy.Check(f);
                return check.Ok ? null : $"formula isn't allowed: {check.Verdict} {check.Detail}".TrimEnd();
            },
        };

        private McpSetting Formula<T>(string id, Func<McpProfileList> list, Func<string> label, string meaning,
            Func<T, string?> get, Action<T, string> set) where T : class
            => Add(new McpSetting
            {
                Id = id, HeldBy = list, Label = label, Meaning = meaning, Value = Formula(),
                Get = p => new JValue(get((T)p) ?? ""),
                Set = (p, raw, _) => set((T)p, (string)raw!),
            });

        /// <summary>Settings added since <paramref name="from"/>: apply what they share.</summary>
        private void Each(int from, Action<McpSetting> with)
        {
            for (int i = from; i < _all.Count; i++) with(_all[i]);
        }

        private string? NotApplied() => _plugin.ProfileHardwareWritesAllowed ? null
            : "Some values are stored but not sent to the device: \"Apply profile settings on launch\" is off and no profile was applied yet. switch_profile sends them.";

        private static Func<string?> Needs(bool present, string what) => () => present ? null : what + " isn't connected.";
    }
}
