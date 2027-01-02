using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using Azom.Settings;
using Azom.Settings.Catalog;
using Azom.UI;
using Newtonsoft.Json.Linq;

namespace Azom.Mcp
{
    /// <summary>
    /// AZOM's tools, prompts and guides. Calls arrive on server threads; everything that
    /// touches the plugin runs on the UI thread, like the panes do (SimHub's profile
    /// stores are WPF-bound).
    /// </summary>
    internal sealed class McpContent : IMcpContent
    {
        private static readonly TimeSpan s_uiPatience = TimeSpan.FromSeconds(10);
        private const int MaxName = 80, MaxFound = 40, MaxDescribed = 150;

        private readonly AzomPlugin _plugin;
        private readonly SettingsChangeLog _log;

        internal McpContent(AzomPlugin plugin, SettingsChangeLog log)
        {
            _plugin = plugin;
            _log = log;
            Tools = BuildTools().Concat(new McpDashboards(plugin, this).Tools()).ToArray();
            Prompts = BuildPrompts();
            Resources = McpGuides.Topics.Select(t => new McpResource
            {
                Uri = "azom://guide/" + t.Topic, Name = t.Topic, Title = t.Title, Description = t.Covers, Text = () => McpGuides.Text(t.Topic),
            }).Concat(new[]
            {
                new McpResource
                {
                    Uri = "azom://online-guides", Name = "online-guides", Title = "Online guides",
                    Description = "Links to AZOM's step-by-step guides for the user", Text = () => "# AZOM's online guides\n\n" + McpGuides.Links(),
                },
            }).ToArray();
        }

        public string ServerVersion => DiagnosticsTextBuilder.GetPluginVersion();
        public IReadOnlyList<McpTool> Tools { get; }
        public IReadOnlyList<McpPrompt> Prompts { get; }
        public IReadOnlyList<McpResource> Resources { get; }

        private const string Finding = "When you tell the user where something is in AZOM, always begin with the first step: " + McpSignInTexts.OpenAzom
            + ". Only then name the tab and what is on it. Labels are in the language AZOM is set to; use them as they are.";

        public string Instructions =>
            "AZOM is a SimHub plugin that sets up MOZA sim racing hardware: wheelbase, steering wheel, pedals, dashboards. "
            + "Here you read and change its profiles and options for the user.\n\n"
            + "An app the user hasn't connected yet gets a six-digit code instead of an answer: show it to the user, say where to enter it as the answer describes, and call again when they are done. "
            + "Start with get_status. Before the first change read get_guide('making-changes'); for \"the wheel feels ...\" questions get_guide('ffb-tuning'). "
            + "describe_settings gives a setting's meaning, range and current value: look there instead of guessing. "
            + "change_settings takes effect on the hardware at once, also while driving, and every change can be undone with undo_change. "
            + "To make or change a dashboard for a screen, read get_guide('dashboard-design') first. "
            + Finding + "\n\n"
            + "For things only the user can do (installing, calibrating, importing presets) or when they want to read more, "
            + $"link the matching online guide from {McpGuides.OnlineIndex}:\n" + McpGuides.Links();

        // ===== UI thread =====

        internal T OnUi<T>(Func<T> work)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || AzomPlugin.IsShuttingDown) throw Closing();
            T result = default!;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo? error = null;
            var op = dispatcher.InvokeAsync(() =>
            {
                try
                {
                    if (AzomPlugin.IsShuttingDown) throw Closing();
                    result = work();
                }
                catch (Exception ex) { error = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
            }, DispatcherPriority.Normal);
            // Once it has begun it has to be waited for: the answer says what was changed.
            if (op.Wait(s_uiPatience) != DispatcherOperationStatus.Completed && (op.Abort() || op.Wait() != DispatcherOperationStatus.Completed))
                throw new McpToolException("SimHub is busy; nothing was done. Try again in a moment.");
            error?.Throw();
            return result;
        }

        private static McpToolException Closing() => new McpToolException("AZOM is restarting (SimHub reloads it when the game changes). Try again in a few seconds.");

        private SettingsCatalog Catalog(bool channels = false) => new SettingsCatalog(_plugin, channels);
        private SettingsChanger Changer(SettingsCatalog catalog) => new SettingsChanger(catalog.Settings, _log, _plugin.SaveSettings);

        /// <summary>Change settings of the profiles in use. UI thread.</summary>
        internal JObject Change(JObject changes) => Changer(Catalog()).Change(null, changes, false);

        /// <summary>Send a setting's value to the device although it is the one it has. UI thread.</summary>
        internal void Reapply(string id, JToken value)
        {
            var setting = Catalog().Settings.First(s => s.Id == id);
            setting.Set(SettingsChanger.FindProfile(setting.List, null).Target, setting.Value.Read(value), true);
        }

        // ===== Arguments =====

        internal static string? Text(JObject a, string name)
        {
            var t = a[name];
            if (t == null || t.Type == JTokenType.Null) return null;
            if (t.Type != JTokenType.String) throw new McpToolException($"{name} needs text.");
            string s = ((string)t!).Trim();
            return s.Length == 0 ? null : s;
        }

        internal static string Needed(JObject a, string name) => Text(a, name) ?? throw new McpToolException($"{name} is empty.");

        internal static bool Yes(JObject a, string name)
        {
            var t = a[name];
            if (t == null || t.Type == JTokenType.Null) return false;
            return t.Type == JTokenType.Boolean ? (bool)t : throw new McpToolException($"{name} needs true or false.");
        }

        internal static JObject Schema(params (string Name, string Type, string Description, bool Required)[] args)
        {
            var schema = new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject(args.Select(a => new JProperty(a.Name, new JObject { ["type"] = a.Type, ["description"] = a.Description }))),
                ["additionalProperties"] = false,
            };
            var required = args.Where(a => a.Required).Select(a => a.Name).ToArray();
            if (required.Length > 0) schema["required"] = new JArray(required);
            return schema;
        }

        internal static JObject WithEnum(JObject schema, string property, IEnumerable<string> values)
        {
            schema["properties"]![property]!["enum"] = new JArray(values);
            return schema;
        }

        private const string ProfileArg = "Profile name or id; the one in use when left out.";
        private const string ListArg = "Profile list: every device has its own; wheelbase when left out. See list_profiles.";
        private static readonly string[] s_lists =
        {
            "wheelbase", "wheel", "dash", "fcs", "pedals", "pedal_haptics", "mbooster", "handbrake", "hgp", "sgp", "ab9", "stalks", "motion",
            "channel_defaults",
        };

        private McpTool[] BuildTools() => new[]
        {
            new McpTool
            {
                Name = "get_status", Title = "Status",
                Description = "Connected MOZA devices with firmware and problems, the game, the profile in use per list. Call it first.",
                Run = _ => OnUi(Status),
            },
            new McpTool
            {
                Name = "get_guide", Title = "Guide",
                Description = "How to work with AZOM: " + string.Join("; ", McpGuides.Topics.Select(t => $"{t.Topic} ({t.Covers.TrimEnd('.')})"))
                    + ". Without a topic: the list, with links to the online guides for the user.",
                InputSchema = WithEnum(Schema(("topic", "string", "Which guide.", false)), "topic", McpGuides.Topics.Select(t => t.Topic)),
                Run = a => Text(a, "topic") is string t ? (JToken)McpGuides.Text(t) : McpGuides.List(),
            },
            new McpTool
            {
                Name = "describe_settings", Title = "Describe settings",
                Description = "What settings exist: meaning, range or choices, current value, related settings, whether this hardware has them, and the online guide. "
                    + "Give an area or search words; without either it lists the areas. The channels area is only searched when named.",
                InputSchema = WithEnum(Schema(
                    ("area", "string", "Settings area.", false),
                    ("search", "string", "Words to find in names, labels and meanings, or a setting's id.", false),
                    ("profile", "string", ProfileArg, false)), "area", SettingsCatalog.Areas.Select(x => x.Id)),
                Run = a => OnUi(() => Describe(Text(a, "area"), Text(a, "search"), Text(a, "profile"))),
            },
            new McpTool
            {
                Name = "find_properties", Title = "Find SimHub properties",
                Description = "Search the names of SimHub's properties, for dashboard channels and formulas. Gives each one's value now, and its unit where it is known; many are empty while no game runs.",
                InputSchema = Schema(("search", "string", "Words the name has to contain, like \"fuel remaining\".", true)),
                Run = a => OnUi(() => FindProperties(Needed(a, "search"))),
            },
            new McpTool
            {
                Name = "list_profiles", Title = "List profiles",
                Description = "Every profile list with its profiles: name, id, linked game and cars, and which one is in use.",
                Run = _ => OnUi(ListProfiles),
            },
            new McpTool
            {
                Name = "get_profile", Title = "Read a profile",
                Description = "All settings a profile holds with their values. Settings without a value of their own are listed as not_set.",
                InputSchema = WithEnum(WithEnum(Schema(
                    ("profile", "string", ProfileArg, false),
                    ("list", "string", ListArg, false),
                    ("area", "string", "Only this settings area.", false)), "list", s_lists), "area", SettingsCatalog.Areas.Select(x => x.Id)),
                Run = a => OnUi(() => GetProfile(Text(a, "list"), Text(a, "profile"), Text(a, "area"))),
            },
            new McpTool
            {
                Name = "compare_profiles", Title = "Compare profiles",
                Description = "The settings in which two profiles of a list differ.",
                InputSchema = WithEnum(Schema(
                    ("first", "string", "Profile name or id.", true),
                    ("second", "string", "Profile name or id; the one in use when left out.", false),
                    ("list", "string", ListArg, false)), "list", s_lists),
                Run = a => OnUi(() => Compare(Text(a, "list"), Needed(a, "first"), Text(a, "second"))),
            },
            new McpTool
            {
                Name = "create_profile", Title = "Create a profile", ReadOnly = false, Idempotent = false,
                Description = "Copy a profile under a new name. It isn't put in use: call switch_profile for that.",
                InputSchema = WithEnum(Schema(
                    ("name", "string", "The new profile's name.", true),
                    ("copy_of", "string", "The profile to copy; the one in use when left out.", false),
                    ("for_current_game", "boolean", "Link it to the game SimHub has now, instead of the copied profile's game.", false),
                    ("list", "string", ListArg, false)), "list", s_lists),
                Run = a => OnUi(() => CreateProfile(Text(a, "list"), Needed(a, "name"), Text(a, "copy_of"), Yes(a, "for_current_game"))),
            },
            new McpTool
            {
                Name = "rename_profile", Title = "Rename a profile", ReadOnly = false,
                Description = "Give a profile another name.",
                InputSchema = WithEnum(Schema(
                    ("profile", "string", "Profile name or id.", true),
                    ("name", "string", "The new name.", true),
                    ("list", "string", ListArg, false)), "list", s_lists),
                Run = a => OnUi(() => RenameProfile(Text(a, "list"), Needed(a, "profile"), Needed(a, "name"))),
            },
            new McpTool
            {
                Name = "switch_profile", Title = "Switch profile", ReadOnly = false,
                Description = "Put a profile in use and send its settings to the devices, also while driving. SimHub may switch again when another game or car is loaded.",
                InputSchema = WithEnum(Schema(
                    ("profile", "string", "Profile name or id.", true),
                    ("list", "string", ListArg, false)), "list", s_lists),
                Run = a => OnUi(() => SwitchProfile(Text(a, "list"), Needed(a, "profile"))),
            },
            new McpTool
            {
                Name = "change_settings", Title = "Change settings", ReadOnly = false,
                Description = "Change one or more settings in one call. On the profile in use the hardware follows at once. "
                    + "All values are checked first; if one doesn't fit, nothing is changed. Returns what changed and an undo_id. "
                    + "Values are the ones describe_settings shows, for example {\"base.damper\": 15, \"base.equalizer\": [100, 100, 90, 90, 100, 100]}.",
                InputSchema = Schema(
                    ("changes", "object", "Setting id to new value.", true),
                    ("profile", "string", ProfileArg, false),
                    ("preview", "boolean", "Only show what would change.", false)),
                Run = a =>
                {
                    if (!(a["changes"] is JObject changes)) throw new McpToolException("changes needs an object of setting ids and values.");
                    string? profile = Text(a, "profile");
                    bool preview = Yes(a, "preview");
                    return OnUi(() => Changer(Catalog(changes.Properties().Any(p => IsChannel(p.Name)))).Change(profile, changes, preview));
                },
            },
            new McpTool
            {
                Name = "undo_change", Title = "Undo a change", ReadOnly = false,
                Description = "Put back what a change replaced. The undo can itself be undone.",
                InputSchema = Schema(("id", "string", "The undo_id of the change.", true)),
                Run = a =>
                {
                    string id = Needed(a, "id");
                    bool channels = _log.Find(id)?.Values.Any(v => IsChannel(v.Setting)) == true;
                    return OnUi(() => Changer(Catalog(channels)).Undo(id));
                },
            },
            new McpTool
            {
                Name = "list_changes", Title = "List changes",
                Description = "The changes made through here since SimHub started, newest first, for undo_change.",
                Run = _ => OnUi(ListChanges),
            },
        };

        private static bool IsChannel(string id) => id.StartsWith("channels", StringComparison.Ordinal);

        // ===== Reading =====

        private JToken Status()
        {
            var now = DateTime.UtcNow;
            var data = _plugin.Data;
            var result = new JObject
            {
                ["azom_version"] = ServerVersion,
                ["game"] = _plugin.CurrentGameName ?? "",
                ["game_running"] = _plugin.IsGameRunning,
                ["finding_things"] = Finding,
            };
            if (_plugin.Settings?.ConnectionEnabled == false)
                result["connection"] = "turned off in AZOM's Options: no device is used until the user turns it on";
            result["devices"] = new JArray(DeviceStatusBuilder.Build(_plugin, now, StatusHintBuilder.Build(_plugin, now), includeSimHubDevices: true)
                .Devices.Select(r =>
                {
                    var o = new JObject { ["name"] = r.Name, ["state"] = r.StateText };
                    if (r.Detail.Length > 0) o["detail"] = r.Detail;
                    if (r.Messages.Count > 0) o["messages"] = new JArray(r.Messages);
                    return o;
                }));
            if (_plugin.IsBaseDetected)
            {
                var b = new JObject();
                if (data.BaseRatedNm > 0) b["peak_torque_nm"] = data.BaseRatedNm;
                if (data.MotorTemp > 0) b["motor_temperature_c"] = Math.Round(data.MotorTemp / 100.0, 1);
                b["haptic_effects_from"] = _plugin.WheelbaseLfeRoutedToShakeIt ? "SimHub ShakeIt" : "AZOM";
                result["wheelbase"] = b;
            }
            result["profiles_in_use"] = new JObject(Catalog().ProfileLists
                .Select(l => new JProperty(l.Id, l.Profiles().FirstOrDefault(p => p.Active)?.Name)).Where(p => p.Value.Type != JTokenType.Null));
            if (!_plugin.ProfileHardwareWritesAllowed)
                result["note"] = "\"Apply profile settings on launch\" is off and no profile was applied yet, so the devices may hold other values than the profile. switch_profile sends it.";
            return result;
        }

        private static JObject Profile(CatalogProfile p)
        {
            var o = new JObject { ["name"] = p.Name, ["id"] = p.Id.ToString(), ["in_use"] = p.Active };
            if (p.Game.Length > 0) o["game"] = p.Game;
            if (p.Cars.Length > 0) o["cars"] = p.Cars;
            return o;
        }

        private JToken ListProfiles()
        {
            var catalog = Catalog();
            var lists = new JArray();
            foreach (var list in catalog.ProfileLists)
            {
                var profiles = list.Profiles();
                if (profiles.Length == 0) continue;
                lists.Add(new JObject
                {
                    ["list"] = list.Id,
                    ["areas"] = new JArray(list == catalog.ChannelDefaults ? new[] { "channels" }
                        : catalog.Settings.Where(s => s.List == list).Select(s => s.Area).Distinct().ToArray()),
                    ["profiles"] = new JArray(profiles.Select(Profile)),
                });
            }
            return new JObject { ["game"] = _plugin.CurrentGameName ?? "", ["lists"] = lists };
        }

        private JToken Describe(string? area, string? search, string? profile)
        {
            if (area == null && search == null) return Areas();
            if (area != null && SettingsCatalog.Areas.All(x => x.Id != area))
                throw new McpToolException($"There is no area '{area}'. There are: {string.Join(", ", SettingsCatalog.Areas.Select(x => x.Id))}.");
            var words = (search ?? "").Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
            var found = Catalog(area == "channels" || (search != null && IsChannel(search))).Settings
                .Where(s => area == null || s.Area == area)
                .Where(s => words.All(w => Has(s.Id, w) || Has(s.Label(), w) || Has(s.Meaning, w))).ToList();
            var result = new JObject();
            if (area != null && McpGuides.ForArea(area) is string url) result["guide_for_the_user"] = url;
            if (found.Count == 0)
                result["note"] = area == "channels" ? "No dashboard with fields is on show, or nothing matches the search."
                    : area == "mbooster" && search == null ? "No mBooster pedal is connected."
                    : "Nothing matches. Try other words, or describe_settings without arguments for the areas.";
            // One reason for a whole area is said once.
            var reasons = found.Select(s => s.Unavailable()).ToList();
            string? shared = area != null && reasons.Count > 1 && reasons[0] != null && reasons.All(r => r == reasons[0]) ? reasons[0] : null;
            if (shared != null) result["unavailable"] = shared;
            var settings = new JArray();
            for (int i = 0; i < Math.Min(found.Count, MaxDescribed); i++)
                settings.Add(Described(found[i], profile, shared != null ? null : reasons[i], area == null));
            result["settings"] = settings;
            if (found.Count > MaxDescribed) result["more"] = $"{found.Count - MaxDescribed} more; narrow it down with search.";
            return result;
        }

        private static bool Has(string text, string word) => text.IndexOf(word, StringComparison.CurrentCultureIgnoreCase) >= 0;

        private JToken Areas()
        {
            var settings = Catalog().Settings;
            return new JObject
            {
                ["areas"] = new JArray(SettingsCatalog.Areas.Select(x =>
                {
                    var o = new JObject { ["area"] = x.Id, ["covers"] = x.Covers };
                    if (McpGuides.ForArea(x.Id) is string url) o["guide_for_the_user"] = url;
                    var own = settings.Where(s => s.Area == x.Id).ToList();
                    if (own.Count > 0 && own.All(s => s.Unavailable() != null)) o["unavailable"] = string.Join(" ", own.Select(s => s.Unavailable()).Distinct());
                    else if (own.Count == 0 && x.Id == "mbooster") o["unavailable"] = "no mBooster pedal is connected.";
                    return o;
                })),
            };
        }

        private static JObject Described(CatalogSetting s, string? profile, string? unavailable, bool withGuide)
        {
            var o = new JObject { ["setting"] = s.Id, ["label"] = s.Label(), ["meaning"] = s.Meaning, ["type"] = s.Value.Type };
            if (unavailable != null) o["unavailable"] = unavailable;
            s.Value.Describe(o);
            var list = s.List;
            if (list.IsProfiled) o["list"] = list.Id;
            else o["applies_to"] = list.Title;
            if (s.Related.Length > 0) o["related"] = new JArray(s.Related);
            if (withGuide && McpGuides.ForArea(s.Area) is string url) o["guide_for_the_user"] = url;
            if (list.Profiles().Length > 0)
            {
                // A name can be in one list and not in another: then there is nothing to show here.
                try { o["value"] = SettingsChanger.Shown(s, SettingsChanger.FindProfile(list, profile).Target); }
                catch (McpToolException ex) { o["value_unknown"] = ex.Message; }
            }
            return o;
        }

        private JToken FindProperties(string search)
        {
            var words = search.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var resolver = _plugin.PropertyResolver;
            var found = resolver.GetAllSimHubPropertyNames().Where(n => words.All(w => n.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
            var result = new JObject
            {
                ["properties"] = new JArray(found.OrderBy(n => n.Length).Take(MaxFound).Select(n =>
                {
                    var o = new JObject { ["name"] = n, ["value"] = resolver.ResolveAsString(n) };
                    if (PropertyUnits.Of(n, resolver.GetValueForDisplay) is string unit)
                        o["unit"] = unit == "s" && resolver.GetValueForDisplay(n) is TimeSpan ? "a time; a channel sends it in seconds" : unit;
                    return o;
                })),
            };
            if (found.Count > MaxFound) result["more"] = $"{found.Count - MaxFound} more; add a word.";
            return result;
        }

        private static CatalogProfileList List(SettingsCatalog catalog, string? id)
        {
            id ??= "wheelbase";
            var list = catalog.ProfileLists.FirstOrDefault(l => l.Id == id)
                ?? throw new McpToolException($"There is no list '{id}'. There are: {string.Join(", ", s_lists)}.");
            if (list.Profiles().Length == 0)
                throw new McpToolException($"There are no {list.Title} profiles: that device isn't there.");
            return list;
        }

        private JToken GetProfile(string? listId, string? profile, string? area)
        {
            var catalog = Catalog(area == "channels" || listId == "channel_defaults");
            var list = List(catalog, listId);
            var p = SettingsChanger.FindProfile(list, profile);
            var values = new JObject();
            var unset = new JArray();
            foreach (var s in catalog.Settings.Where(s => s.List == list && (area == null || s.Area == area)))
            {
                if (SettingsChanger.Shown(s, p.Target) is JToken v) values[s.Id] = v;
                else unset.Add(s.Id);
            }
            if (values.Count == 0 && unset.Count == 0)
                throw new McpToolException(area != null ? $"The {list.Id} list has no settings in the area '{area}'. describe_settings says which list a setting is in."
                    : "There is nothing to show: its device or dashboard isn't there.");
            var result = new JObject { ["list"] = list.Id, ["profile"] = Profile(p), ["values"] = values };
            if (unset.Count > 0) result["not_set"] = unset;
            return result;
        }

        private JToken Compare(string? listId, string first, string? second)
        {
            var catalog = Catalog(listId == "channel_defaults");
            var list = List(catalog, listId);
            var a = SettingsChanger.FindProfile(list, first);
            var b = SettingsChanger.FindProfile(list, second);
            if (a.Id == b.Id) throw new McpToolException("Both are the same profile.");
            var differences = new JArray();
            int same = 0;
            foreach (var s in catalog.Settings.Where(s => s.List == list))
            {
                var x = SettingsChanger.Shown(s, a.Target);
                var y = SettingsChanger.Shown(s, b.Target);
                if (JToken.DeepEquals(x, y)) { same++; continue; }
                differences.Add(new JObject { ["setting"] = s.Id, ["label"] = s.Label(), ["first"] = x, ["second"] = y });
            }
            return new JObject { ["first"] = Profile(a), ["second"] = Profile(b), ["differences"] = differences, ["same"] = same };
        }

        private JToken ListChanges()
        {
            return new JObject
            {
                ["changes"] = new JArray(_log.Recent(20).Select(c =>
                {
                    var o = new JObject
                    {
                        ["undo_id"] = c.Id,
                        ["time"] = c.TimeUtc.ToLocalTime().ToString("HH:mm:ss"),
                        ["settings"] = new JArray(c.Values.Select(v => v.Setting)),
                        ["profiles"] = new JArray(c.Values.Select(v => v.ProfileName).Distinct()),
                    };
                    if (c.Undoes != null) o["undid"] = c.Undoes;
                    return o;
                })),
            };
        }

        // ===== Profiles =====

        private static string FreeName(CatalogProfileList list, string name, CatalogProfile? self = null)
        {
            if (name.Length > MaxName || name.Any(char.IsControl)) throw new McpToolException($"A profile name is one line of at most {MaxName} characters.");
            if (list.Profiles().Any(p => p.Id != self?.Id && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new McpToolException($"The {list.Title} list already has a profile '{name}'.");
            return name;
        }

        private JToken CreateProfile(string? listId, string name, string? from, bool forGame)
        {
            var list = List(Catalog(), listId);
            var source = SettingsChanger.FindProfile(list, from);
            FreeName(list, name);
            string? game = null;
            if (forGame && string.IsNullOrEmpty(game = _plugin.CurrentGameName)) throw new McpToolException("SimHub has no game selected.");
            var made = list.Copy!(source, name, game);
            _plugin.PersistSettings();
            MozaLog.Info($"[AZOM/Mcp] Profile created in the {list.Id} list");
            return new JObject { ["created"] = Profile(made), ["list"] = list.Id, ["copy_of"] = source.Name };
        }

        private JToken RenameProfile(string? listId, string profile, string name)
        {
            var list = List(Catalog(), listId);
            var p = SettingsChanger.FindProfile(list, profile);
            FreeName(list, name, p);
            list.Rename!(p, name);
            _plugin.PersistSettings();
            return new JObject { ["renamed"] = p.Name, ["to"] = name, ["list"] = list.Id };
        }

        private JToken SwitchProfile(string? listId, string profile)
        {
            var list = List(Catalog(), listId);
            var p = SettingsChanger.FindProfile(list, profile);
            var was = list.Profiles().FirstOrDefault(x => x.Active);
            if (!p.Active)
            {
                list.Activate!(p);
                _plugin.PersistSettings();
                if (list.Profiles().FirstOrDefault(x => x.Active)?.Id != p.Id) throw new McpToolException($"SimHub didn't switch to '{p.Name}'.");
                return new JObject { ["in_use"] = p.Name, ["before"] = was?.Name, ["list"] = list.Id };
            }
            if (_plugin.ProfileHardwareWritesAllowed)
                return new JObject { ["in_use"] = p.Name, ["note"] = "It already was.", ["list"] = list.Id };
            _plugin.ApplyAllDevices();
            return new JObject { ["in_use"] = p.Name, ["note"] = "It already was; the profiles in use were sent to the devices.", ["list"] = list.Id };
        }

        // ===== Prompts =====

        private static McpPrompt[] BuildPrompts()
        {
            string Or(IReadOnlyDictionary<string, string> a, string name, string yes, string no) =>
                a.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? string.Format(yes, v.Trim()) : no;
            return new[]
            {
                new McpPrompt
                {
                    Name = "tune_ffb", Title = "Tune my FFB",
                    Description = "Find out what feels wrong at the wheel and fix it step by step",
                    Arguments = new[] { new McpPromptArgument { Name = "problem", Description = "What feels wrong, in your own words" } },
                    Text = a => "Help me tune my force feedback in AZOM. " + Or(a, "problem", "This is what bothers me: {0}\n\n", "\n\n")
                        + "Call get_status and read the guides making-changes and ffb-tuning. Look at my current wheelbase settings with describe_settings (area base). "
                        + "If you don't know my game, my car or what feels wrong, ask me. Then suggest one small change, tell me what I should feel, apply it when I agree, "
                        + "and ask how it was before the next one.",
                },
                new McpPrompt
                {
                    Name = "game_profile", Title = "Set up a profile for this game",
                    Description = "Copy a profile for the current game and adjust it",
                    Arguments = new[] { new McpPromptArgument { Name = "car", Description = "The kind of car, like GT3, rally or truck" } },
                    Text = a => "Set up an AZOM profile for the game SimHub has now. " + Or(a, "car", "I drive: {0}\n\n", "\n\n")
                        + "Call get_status and list_profiles and read the guide profiles. If a profile for this game exists, tell me and ask whether to use it. "
                        + "Otherwise propose which profile to copy and a name, create it for the current game, switch to it, "
                        + "and propose the settings that should differ (rotation first) before you change them.",
                },
                new McpPrompt
                {
                    Name = "make_dashboard", Title = "Make a dashboard",
                    Description = "Design a dashboard for the wheel's or dash's screen, or change one, and upload it",
                    Arguments = new[] { new McpPromptArgument { Name = "wish", Description = "What it should show and look like, or which dashboard to change" } },
                    Text = a => "Make a dashboard for my MOZA screen. " + Or(a, "wish", "This is what I want: {0}\n\n", "\n\n")
                        + "Call list_dashboards and read the guides dashboard-design and dashboard-elements. If you don't know what I drive, what I want to see or the style, ask me. "
                        + "Then create it, look at it with preview_dashboard, try it with test_dashboard, and fix what is wrong. Describe it to me, and upload it when I agree.",
                },
                new McpPrompt
                {
                    Name = "explain_settings", Title = "Explain my current settings",
                    Description = "What the current settings do and what stands out. Changes nothing.",
                    Arguments = new[] { new McpPromptArgument { Name = "area", Description = "One area, like base, pedals or wheel_leds" } },
                    Text = a => "Explain my current AZOM settings" + Or(a, "area", " in the area {0}", "") + " in plain words. Use get_status and describe_settings. "
                        + "Say what each important one does to the feel, and point out values that are unusual or work against each other. "
                        + "Don't change anything. Link the online guide that fits.",
                },
            };
        }
    }
}
