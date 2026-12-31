using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Azom.Protocol;
using Azom.Telemetry;
using Azom.Telemetry.Dashboard;
using Azom.UI;
using Azom.UI.DashboardShare;
using Azom.UI.DjsonImport;
using Newtonsoft.Json.Linq;
using Outcome = Azom.Telemetry.Dashboard.WheelUploadCoordinator.UploadOutcome;

namespace Azom.Mcp
{
    /// <summary>
    /// The dashboard tools: library, editing, preview, upload. Dashboards made here are kept in
    /// the shared-dashboards folder with a marker; everything else in the library is only read
    /// and copied. Files are handled on the server's threads, the plugin on the UI thread.
    /// </summary>
    internal sealed class McpDashboards
    {
        private const string Marker = "azom-mcp.json";
        private const int MaxVersions = 30, MaxFound = 40, MaxFull = 60;
        // Below the 60 s after which the Claude Desktop extension gives up on an answer.
        private static readonly TimeSpan s_uploadPatience = TimeSpan.FromSeconds(38), s_showPatience = TimeSpan.FromSeconds(12), s_renderPatience = TimeSpan.FromSeconds(50);
        private static readonly TimeSpan s_logPatience = TimeSpan.FromSeconds(1.2), s_logRecent = TimeSpan.FromMinutes(15);
        // How long a finished upload nobody asked about again counts as the answer.
        private static readonly TimeSpan s_followed = TimeSpan.FromMinutes(10);

        private static readonly object s_files = new object();
        private static readonly Dictionary<string, (DateTime Time, long Length, Summary Is)> s_seen = new Dictionary<string, (DateTime, long, Summary)>(StringComparer.OrdinalIgnoreCase);
        // SimHub rebuilds the plugin on a game switch, so the last upload per screen is kept here.
        private static readonly Dictionary<string, (TelemetrySender Sender, string Name, string Hash, DateTime Started)> s_uploads = new Dictionary<string, (TelemetrySender, string, string, DateTime)>();
        // When an upload to a screen last began: what it logged before is about another dashboard.
        private static readonly Dictionary<string, DateTime> s_renewed = new Dictionary<string, DateTime>();

        private readonly AzomPlugin _plugin;
        private readonly McpContent _content;

        internal McpDashboards(AzomPlugin plugin, McpContent content)
        {
            _plugin = plugin;
            _content = content;
        }

        private sealed class Summary
        {
            public DashboardDisplayInfo Display = null!;
            public int Pages, Elements;
        }

        /// <summary>A connected screen that takes dashboards.</summary>
        private sealed class Screen
        {
            public string Id = "";
            public bool Cm2;
            public TelemetrySender Sender = null!;
            public string? Product;
            public WheelDashboardState? State;
            public string Showing = "";

            public string Name => Product == null ? "unknown" : DashboardDisplayInfo.DisplayName(Product);
        }

        private static readonly string[] s_screens = { "wheel", "dash" };
        private const string NameArg = "The dashboard's name, from list_dashboards.";

        internal McpTool[] Tools() => new[]
        {
            new McpTool
            {
                Name = "list_dashboards", Title = "List dashboards",
                Description = "The connected screens with their size and the dashboards on them, and the dashboards in the PC's library: size, which screen they fit, and whether they can be edited here.",
                Run = _ => List(),
            },
            new McpTool
            {
                Name = "read_dashboard", Title = "Read a dashboard",
                Description = "Without ids: every element in one line, with its id, place and the channels that drive it. With ids: those elements in full, in the form edit_dashboard takes.",
                InputSchema = McpContent.Schema(("name", "string", NameArg, true), ("page", "integer", "Only this page, counted from 1.", false),
                    ("ids", "array", "Element ids to read in full, with what is inside them.", false)),
                Run = a => Read(McpContent.Needed(a, "name"), Number(a, "page"), a["ids"]),
            },
            new McpTool
            {
                Name = "find_channels", Title = "Find dashboard channels",
                Description = "The values a dashboard can show, by words in the name or meaning, like \"tyre pressure\": range, how often each is sent, where it comes from, its value now and the unit where it is known.",
                InputSchema = McpContent.Schema(("search", "string", "Words that all have to match.", true)),
                Run = a => _content.OnUi(() => FindChannels(McpContent.Needed(a, "search"))),
            },
            new McpTool
            {
                Name = "create_dashboard", Title = "Create a dashboard", ReadOnly = false, Idempotent = false,
                Description = "A new dashboard in the library: one empty black page for a screen, or a copy of another dashboard. Nothing goes to the screen yet. Read get_guide('dashboard-design') first.",
                InputSchema = McpContent.WithEnum(McpContent.Schema(
                    ("name", "string", "The new name: letters, digits, spaces, - and _.", true),
                    ("screen", "string", "The connected screen it is for; not needed when there is only one.", false),
                    ("display", "string", "A display by name instead, when it isn't connected: " + string.Join(", ", DisplayNames()) + ".", false),
                    ("copy_of", "string", "The dashboard to start from. It keeps its size.", false)), "screen", s_screens),
                Run = a => Create(McpContent.Needed(a, "name"), McpContent.Text(a, "screen"), McpContent.Text(a, "display"), McpContent.Text(a, "copy_of")),
            },
            new McpTool
            {
                Name = "edit_dashboard", Title = "Edit a dashboard", ReadOnly = false, Idempotent = false,
                Description = "Change a dashboard that was created here. All changes of a call are checked first; if one doesn't fit, none is made. The version before is kept for restore_dashboard. "
                    + "Nothing goes to the screen until upload_dashboard. Properties and bindings are explained in get_guide('dashboard-elements'). Changes, done in order:\n"
                    + "{\"do\":\"add\",\"in\":1,\"elements\":[{\"type\":\"Text\",\"name\":\"Gear\",\"x\":300,\"y\":20,\"w\":180,\"h\":200,\"text\":\"N\",\"size\":160,\"bind\":{\"text\":{\"value\":\"v1/gameData/Gear\",\"format\":\"gear\"}}}]}\n"
                    + "{\"do\":\"set\",\"ids\":[4,5],\"to\":{\"color\":\"#FFE04C\"}}  {\"do\":\"remove\",\"ids\":[6]}  {\"do\":\"move\",\"ids\":[7],\"in\":1,\"before\":4}  "
                    + "{\"do\":\"copy\",\"ids\":[8],\"from\":\"Other dashboard\",\"in\":1,\"to\":{\"x\":10}}\n"
                    + "in is the id of a page or Layer (0 for a new page, type Screen). A later element covers an earlier one; before puts it under that one. "
                    + "Use one Image for artwork (add_dashboard_image), never many shapes: too many elements exceed the screen's memory.",
                InputSchema = McpContent.Schema(("name", "string", NameArg, true), ("changes", "array", "The changes, in order.", true)),
                Run = a => Edit(McpContent.Needed(a, "name"), a["changes"] as JArray ?? throw new McpToolException("changes needs a list.")),
            },
            new McpTool
            {
                Name = "add_dashboard_image", Title = "Add an image to a dashboard", ReadOnly = false,
                Description = "Store a PNG or JPEG with a dashboard that was created here, for Image elements. The answer has the src to give the element with edit_dashboard; nothing shows it until then. "
                    + "Make the image as large as its element, PNG when it needs transparency. Give file or data: file when you can save one to an image folder, data only for very small images.",
                InputSchema = McpContent.Schema(("name", "string", NameArg, true),
                    ("file", "string", "Full path of the image, in one of the image_folders of list_dashboards or a folder in them.", false),
                    ("data", "string", "The image itself, as base64.", false)),
                Run = a => AddImage(McpContent.Needed(a, "name"), McpContent.Text(a, "file"), McpContent.Text(a, "data")),
            },
            new McpTool
            {
                Name = "restore_dashboard", Title = "Restore a dashboard", ReadOnly = false, Idempotent = false,
                Description = "Put back an earlier version of a dashboard that was created here; the one before the last edit when version is left out. What it replaces is kept too.",
                InputSchema = McpContent.Schema(("name", "string", NameArg, true), ("version", "integer", "The previous_version an edit returned.", false)),
                Run = a => Restore(McpContent.Needed(a, "name"), Number(a, "version")),
            },
            new McpTool
            {
                Name = "preview_dashboard", Title = "Preview a dashboard", Blocks = true,
                Description = "A picture of each page, drawn by MOZA's Dashboard Studio. It shows the fixed text, values, colours and visibility of each element, not what drives them: test_dashboard does that. Look at it after every larger edit.",
                InputSchema = McpContent.Schema(("name", "string", NameArg, true), ("page", "integer", "Only this page, counted from 1.", false)),
                Run = a => Preview(McpContent.Needed(a, "name"), Number(a, "page")),
            },
            new McpTool
            {
                Name = "test_dashboard", Title = "Test a dashboard with values", Blocks = true,
                Description = "Run what drives the elements on values you give: lists the bindings that fail or give the wrong kind of value, what the others give, and a picture of each page with the outcome. "
                    + "Do it before uploading, with ordinary values, the widest ones, and each warning on. Nothing is changed or sent.",
                InputSchema = McpContent.Schema(("name", "string", NameArg, true),
                    ("values", "object", "Channel to test value, like {\"v1/gameData/SpeedKmh\": 88, \"Gear\": 4}. Channels left out are 0 or empty.", true),
                    ("page", "integer", "Only a picture of this page, counted from 1.", false)),
                Run = a => Test(McpContent.Needed(a, "name"), a["values"] as JObject ?? throw new McpToolException("values needs an object of channels and their values."), Number(a, "page")),
            },
            new McpTool
            {
                Name = "list_fonts", Title = "List the screens' fonts",
                Description = "The fonts a screen has, each with its files on the PC and their weights, to draw labels into an image that match the live text.",
                Run = _ => Fonts(),
            },
            new McpTool
            {
                Name = "upload_dashboard", Title = "Upload a dashboard", ReadOnly = false,
                Description = "Send a dashboard from the library to a connected screen, where it replaces one of the same name, and show it. Ask the user first. Call read_screen_log a few seconds later. "
                    + "It can take minutes: if the answer says it is still running, call it again the same way to follow it.",
                InputSchema = McpContent.WithEnum(McpContent.Schema(("name", "string", NameArg, true),
                    ("screen", "string", "Which screen; not needed when there is only one.", false),
                    ("show", "boolean", "Show it when it is there, for the profile in use. True when left out.", false)), "screen", s_screens),
                Run = a => Upload(McpContent.Needed(a, "name"), McpContent.Text(a, "screen"), a["show"] == null || a["show"]!.Type == JTokenType.Null || McpContent.Yes(a, "show")),
            },
            new McpTool
            {
                Name = "read_screen_log", Title = "Read a screen's log",
                Description = "The errors in the log of the screen's own program, with what they mean where that is known: values it refuses, too little memory, a crash. From the last 15 minutes, or since the last upload if that is shorter ago. "
                    + "For a dashboard that lags, freezes or stays blank, and after every upload.",
                InputSchema = McpContent.WithEnum(McpContent.Schema(("screen", "string", "Which screen; not needed when there is only one.", false),
                    ("lines", "integer", "Also give this many of the newest lines as they are, at most 100.", false)), "screen", s_screens),
                Run = a => ScreenLog(McpContent.Text(a, "screen"), Number(a, "lines")),
            },
        };

        private static int? Number(JObject a, string name)
        {
            var t = a[name];
            if (t == null || t.Type == JTokenType.Null) return null;
            return t.Type == JTokenType.Integer && (long)t > 0 && (long)t < 100_000 ? (int)t : throw new McpToolException($"{name} needs a number from 1.");
        }

        // ===== Screens =====

        private static IEnumerable<string> DisplayNames() => DisplayCanvasMap.All().Select(d => d.Value.Note).Where(n => n.Length > 0);

        /// <summary>UI thread.</summary>
        private List<Screen> Screens()
        {
            var result = new List<Screen>();
            if (_plugin.TelemetrySender is TelemetrySender wheel && _plugin.IsDisplayDetected && !_plugin.IsFsr1DisplayWheel)
                result.Add(new Screen { Id = "wheel", Sender = wheel, Showing = _plugin.ActiveTelemetryProfileName ?? "" });
            if (_plugin.ActiveCm2Sender is TelemetrySender cm2 && _plugin.IsDashDetected && !_plugin.DashIsCm1)
                result.Add(new Screen { Id = "dash", Cm2 = true, Sender = cm2, Showing = _plugin.ActiveCm2DashboardName ?? "" });
            foreach (var s in result)
            {
                s.Product = ShareDevice.ConnectedProductType(_plugin, s.Cm2);
                s.State = s.Sender.WheelState;
            }
            return result;
        }

        private Screen TheScreen(string? id)
        {
            var all = _content.OnUi(Screens);
            if (all.Count == 0) throw new McpToolException("No screen that takes dashboards is connected. The FSR V1's and the CM1's screens only have built-in pages.");
            if (id != null) return all.FirstOrDefault(s => s.Id == id) ?? throw new McpToolException($"There is no '{id}' screen that takes dashboards. Connected: {string.Join(", ", all.Select(s => s.Id))}.");
            return all.Count == 1 ? all[0] : throw new McpToolException("There are two screens: say wheel or dash with screen.");
        }

        // ===== Library =====

        private static string FolderOf(string name) => Path.Combine(AzomPlugin.SharedDashboardsFolder, name);
        private static string FileOf(string name) => Path.Combine(FolderOf(name), name + ".mzdash");
        private static string VersionsOf(string name) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AzomPlugin.LocalDataFolder, "DashboardVersions", name);

        // The name goes into a path, so it is checked before the disk is asked.
        private static bool IsOurs(string name) => ShareBundleFormat.IsValidName(name) && File.Exists(Path.Combine(FolderOf(name), Marker)) && File.Exists(FileOf(name));

        /// <summary>The library is otherwise loaded when a wheel is found.</summary>
        private void Load()
        {
            if (_plugin.LoadedLibraryFolders == null) _plugin.ReloadDashboardLibrary();
        }

        private (byte[] Bytes, string Folder) Bytes(string name)
        {
            if (IsOurs(name)) return (File.ReadAllBytes(FileOf(name)), FolderOf(name));
            Load();
            var bytes = DashboardLibraryResolver.ResolveBytes(_plugin.DashCache, _plugin.DashProfileStore, name)
                ?? throw new McpToolException($"The library has no dashboard '{name}' that can be read. list_dashboards shows what there is.");
            return (bytes, DashboardLibraryResolver.ResolveDirectory(_plugin.DashCache, name));
        }

        private DashboardDocument Open(string name) => DashboardDocument.Parse(ShareBundleFormat.DecodeText(Bytes(name).Bytes));

        private Summary? Summarize(string name)
        {
            try
            {
                string? path = _plugin.DashCache?.TryGetFolderFilePath(name);
                var file = string.IsNullOrEmpty(path) ? null : new FileInfo(path!);
                if (file != null)
                    lock (s_files)
                        if (s_seen.TryGetValue(path!, out var seen) && seen.Time == file.LastWriteTimeUtc && seen.Length == file.Length) return seen.Is;
                var doc = Open(name);
                var made = new Summary { Display = DashboardDisplayInfo.FromMzdash(doc.Root), Pages = doc.Pages.Count(), Elements = doc.Count };
                if (file != null) lock (s_files) s_seen[path!] = (file.LastWriteTimeUtc, file.Length, made);
                return made;
            }
            catch (McpToolException) { return null; }
        }

        private JToken List()
        {
            var screens = _content.OnUi(Screens);
            var library = new JArray();
            Load();
            foreach (var name in (_plugin.DashCache?.CachedNames ?? Array.Empty<string>()).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase))
            {
                if (!(Summarize(name) is Summary s)) continue;
                var o = new JObject { ["name"] = name, ["size"] = $"{s.Display.Width}x{s.Display.Height}", ["pages"] = s.Pages, ["elements"] = s.Elements };
                var fits = screens.Where(x => s.Display.FitFor(x.Product) is DisplayFit f && (f == DisplayFit.Exact || f == DisplayFit.Compatible)).Select(x => x.Id).ToArray();
                if (fits.Length > 0) o["fits"] = new JArray(fits);
                if (IsOurs(name)) o["editable"] = true;
                library.Add(o);
            }
            var result = new JObject
            {
                ["screens"] = new JArray(screens.Select(s =>
                {
                    var o = new JObject { ["screen"] = s.Id, ["display"] = s.Name };
                    var canvas = DisplayCanvasMap.Resolve(s.Product, out bool known);
                    if (known)
                    {
                        o["size"] = $"{canvas.Width}x{canvas.Height}";
                        o["outline"] = canvas.Shape;
                    }
                    o["showing"] = s.Showing;
                    o["dashboards"] = new JArray(s.State?.ConfigJsonList ?? Array.Empty<string>());
                    if (s.State?.DisabledDashboards.Count > 0) o["turned_off"] = new JArray(s.State.DisabledDashboards.Select(d => d.SlotName));
                    return o;
                })),
                ["library"] = library,
                ["note"] = "Only dashboards marked editable can be changed here; create_dashboard with copy_of makes an editable copy of another.",
            };
            result["image_folders"] = new JArray(ImageFolders());
            if (screens.Count == 0) result["no_screen"] = "No screen that takes dashboards is connected.";
            if (!DashboardPreviewRenderer.IsAvailable) result["no_preview"] = "preview_dashboard needs MOZA Pit House, which isn't installed.";
            return result;
        }

        // ===== Reading =====

        private JToken Read(string name, int? page, JToken? ids)
        {
            var doc = Open(name);
            if (ids is JArray { Count: > 0 } list)
            {
                if (list.Count > MaxFull || list.Any(i => i.Type != JTokenType.Integer)) throw new McpToolException($"ids needs a list of at most {MaxFull} element ids.");
                return new JArray(list.Select(i => DashboardDocument.Read(doc.Find((int)i), true)));
            }
            if (page > doc.Pages.Count()) throw new McpToolException($"It has {doc.Pages.Count()} page(s).");
            var display = DashboardDisplayInfo.FromMzdash(doc.Root);
            var head = new StringBuilder($"{name}: {doc.Width}x{doc.Height}");
            if (display.Targets.Count > 0) head.Append(" for ").Append(string.Join(", ", display.Targets.Select(DashboardDisplayInfo.DisplayName).Distinct()));
            head.Append($", {doc.Count} elements{(IsOurs(name) ? "" : ", not editable here")}. [id] type \"name\" x,y width x height, what drives it.\n\n");
            return head + doc.Overview(page);
        }

        /// <summary>What AZOM feeds a channel with, or "". UI thread.</summary>
        private string SourceOf(string url)
        {
            if (DashboardChannels.Find(url)?.FromScreen == true) return "the screen itself";
            if (DashboardProfileStore.IsRadarTrackMapChannel(url) || DashboardProfileStore.IsRadarRiChannel(url)) return "AZOM";
            if (_plugin.DashProfileStore.TryResolveDefaultBinding(url, out var property, out _) && property.Length > 0)
                return DashboardProfileStore.IsInternalChannel(property) ? "AZOM" : property;
            return StringChannelDefaults.ByUrl.TryGetValue(url, out var text) ? text : "";
        }

        private JToken FindChannels(string search)
        {
            var found = DashboardChannels.Search(search);
            var result = new JObject
            {
                ["channels"] = new JArray(found.Take(MaxFound).Select(c =>
                {
                    string source = SourceOf(c.Url);
                    var o = new JObject { ["channel"] = c.Url, ["meaning"] = c.Meaning, ["type"] = c.Type };
                    if (c.Range.Length > 0) o["range"] = c.Range;
                    if (c.EveryMs > 0) o["sent_every_ms"] = c.EveryMs;
                    o["source"] = source.Length > 0 ? source : "nothing: shows no value until the user or you map it";
                    if (source.IndexOf('.') > 0)
                    {
                        o["source_now"] = _plugin.PropertyResolver.ResolveAsString(source);
                        // With a factor the channel has another unit than its source.
                        if ((!_plugin.DashProfileStore.TryResolveDefaultBinding(c.Url, out _, out double scale) || scale == 1)
                            && PropertyUnits.Of(source, _plugin.PropertyResolver.GetValueForDisplay) is string unit) o["unit"] = unit;
                    }
                    return o;
                })),
            };
            if (found.Count == 0) result["note"] = "Nothing matches. Try one English word, like fuel, temp, sector or flag. find_properties searches SimHub's own values.";
            if (found.Count > MaxFound) result["more"] = $"{found.Count - MaxFound} more; add a word.";
            return result;
        }

        // ===== Editing =====

        private JToken Create(string name, string? screenId, string? display, string? copyOf)
        {
            if (!ShareBundleFormat.IsValidName(name))
                throw new McpToolException($"A dashboard's name has letters, digits, spaces, - and _, and at most {ShareBundleFormat.MaxNameLength} of them.");
            var screens = _content.OnUi(Screens);
            Load();
            foreach (var sender in screens.Select(s => (TelemetrySender?)s.Sender).DefaultIfEmpty(null))
                if (ShareImporter.CheckName(_plugin, sender, name, new ShareManifest(), out _) != ShareNameClash.None)
                    throw new McpToolException($"There already is a dashboard '{name}', in the library or on a screen. Take another name.");

            DashboardDocument doc;
            string from = "";
            if (copyOf != null)
            {
                doc = Open(copyOf);
                from = Bytes(copyOf).Folder;
                doc.Root["name"] = name;
                if (doc.Root["window"] is JObject w) w["GUID"] = Guid.NewGuid().ToString("B");
                if (display != null || screenId != null)
                {
                    string? product = display != null ? Product(display) : TheScreen(screenId).Product;
                    if (DashboardDisplayInfo.FromMzdash(doc.Root).FitFor(product) == DisplayFit.Incompatible)
                        throw new McpToolException($"'{copyOf}' is {doc.Width}x{doc.Height}, which doesn't fit that screen. Create an empty one for the screen and rebuild it there, with read_dashboard on '{copyOf}' as the model.");
                }
            }
            else
            {
                string? product = display == null ? TheScreen(screenId).Product : Product(display);
                var canvas = DisplayCanvasMap.Resolve(product, out bool known);
                if (!known) throw new McpToolException("AZOM doesn't know this screen's size. Use copy_of with a dashboard that is made for it.");
                doc = DashboardDocument.Create(name, canvas.Width, canvas.Height, DashboardDocument.Devices(product!, canvas.Hardware));
            }

            lock (s_files)
            {
                if (Directory.Exists(FolderOf(name))) throw new McpToolException($"There already is a dashboard '{name}'.");
                Directory.CreateDirectory(FolderOf(name));
                File.WriteAllText(Path.Combine(FolderOf(name), Marker), new JObject { ["created"] = DateTime.UtcNow, ["copy_of"] = copyOf }.ToString());
                Save(name, doc, new[] { from });
            }
            MozaLog.Info($"[AZOM/Mcp] Dashboard '{name}' created");
            var result = new JObject { ["created"] = name, ["size"] = $"{doc.Width}x{doc.Height}", ["elements"] = doc.Count, ["pages"] = new JArray(doc.Pages.Select(DashboardDocument.Id)) };
            if (DashboardDisplayInfo.FromMzdash(doc.Root).Shape is string shape && shape != "Rectangle" && shape.Length > 0) result["outline"] = shape + ": keep everything away from the corners";
            return Checked(result, name, doc, null);
        }

        private static string Product(string display) => DisplayCanvasMap.All().Where(d => string.Equals(d.Value.Note, display, StringComparison.OrdinalIgnoreCase)
                || string.Equals(d.Key, display, StringComparison.OrdinalIgnoreCase)).Select(d => d.Key).FirstOrDefault()
            ?? throw new McpToolException($"There is no display '{display}'. There are: {string.Join(", ", DisplayNames())}.");

        private static void NeedOurs(string name)
        {
            if (!IsOurs(name)) throw new McpToolException($"'{name}' wasn't created here, so it stays as it is. create_dashboard with copy_of makes a copy to edit.");
        }

        private JToken Edit(string name, JArray changes)
        {
            NeedOurs(name);
            var folders = new List<string>();
            lock (s_files)
            {
                var doc = Open(name);
                var (added, changed) = doc.Edit(changes, other =>
                {
                    folders.Add(Bytes(other).Folder);
                    return Open(other);
                });
                int? before = Save(name, doc, folders);
                var result = new JObject { ["saved"] = name, ["elements"] = doc.Count };
                if (added.Count > 0) result["added"] = new JArray(added);
                if (changed.Count > 0) result["changed"] = new JArray(changed);
                result["previous_version"] = before;
                return Checked(result, name, doc, new HashSet<int>(added.Concat(changed)));
            }
        }

        private JToken AddImage(string name, string? file, string? data)
        {
            NeedOurs(name);
            if ((file == null) == (data == null)) throw new McpToolException("Give either file or data.");
            var picture = data != null ? DashboardPicture.FromBase64(data) : DashboardPicture.Read(ImageFile(file!));
            lock (s_files)
            {
                var doc = Open(name);
                string? warning = picture.CheckSize(doc.Width, doc.Height);
                string to = ImagePath(name, picture.FileName);
                if (!File.Exists(to))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.WriteAllBytes(to, picture.Bytes);
                }
                MozaLog.Info($"[AZOM/Mcp] Image {picture.FileName} added to dashboard '{name}'");
                var result = new JObject { ["src"] = picture.Src, ["size"] = $"{picture.Width}x{picture.Height}", ["kilobytes"] = (picture.Bytes.Length + 1023) / 1024 };
                if (warning != null) result["warnings"] = new JArray(warning);
                result["next"] = "Give it to an element of type Image as src, with edit_dashboard.";
                return result;
            }
        }

        /// <summary>As the app writes files: under Wine it runs outside, so it needs the unix path.</summary>
        private string[] ImageFolders() => _plugin.DashboardLibraryFolders().Select(AppPath).ToArray();

        private static string AppPath(string path) => WineHost.IsWine ? WineHost.ToUnixPath(path) ?? path : path;


        /// <summary>Only from the dashboard library's folders. Everything else is refused before
        /// the disk is asked, so the answer doesn't tell whether a file exists. A network path
        /// isn't even resolved: that would send the user's Windows sign-in to its server.</summary>
        private byte[] ImageFile(string path)
        {
            path = DosPath(path);
            bool onDrive = path.Length > 3 && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/');
            try
            {
                if (!onDrive || !DashboardPicture.IsIn(path, _plugin.DashboardLibraryFolders()))
                    throw new McpToolException("Images are only read from the dashboard folders and what is in them. Save it in one of these: " + string.Join(", ", ImageFolders()));
                var info = new FileInfo(path);
                if (!info.Exists) throw new McpToolException("There is no such file.");
                if (info.Length > ShareBundleFormat.MaxImageBytes) throw new McpToolException($"The image is larger than {ShareBundleFormat.MaxImageBytes / 1024 / 1024} MB.");
                return File.ReadAllBytes(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                throw new McpToolException("The file can't be read: " + ex.Message);
            }
        }

        private static string DosPath(string path)
        {
            if (path[0] != '/' || path.StartsWith("//", StringComparison.Ordinal)) return path;
            if (WineHost.PrefixRoot is string prefix)
                foreach (var c in new[] { "/drive_c/", "/dosdevices/c:/" })
                    if (path.StartsWith(prefix + c, StringComparison.Ordinal)) return @"C:\" + path.Substring((prefix + c).Length).Replace('/', '\\');
            return WineHost.UnixPath(path) ?? path;
        }

        private static string ImagePath(string name, string fileName) => Path.Combine(FolderOf(name), "Resource", "MD5", fileName);

        private JToken Restore(string name, int? version)
        {
            NeedOurs(name);
            lock (s_files)
            {
                var kept = Versions(name);
                if (kept.Count == 0) throw new McpToolException($"There is no earlier version of '{name}'.");
                int take = version ?? kept.Keys.Max();
                if (!kept.TryGetValue(take, out var path)) throw new McpToolException($"There is no version {take}. Kept: {string.Join(", ", kept.Keys.OrderBy(x => x))}.");
                var doc = DashboardDocument.Parse(File.ReadAllText(path));
                int? before = Save(name, doc, Array.Empty<string>());
                return new JObject { ["restored"] = name, ["version"] = take, ["elements"] = doc.Count, ["previous_version"] = before };
            }
        }

        private static Dictionary<int, string> Versions(string name)
        {
            string dir = VersionsOf(name);
            return !Directory.Exists(dir) ? new Dictionary<int, string>()
                : Directory.GetFiles(dir, "*.json").Where(f => int.TryParse(Path.GetFileNameWithoutExtension(f), out _)).ToDictionary(f => int.Parse(Path.GetFileNameWithoutExtension(f)));
        }

        /// <summary>Write the file, keeping what it replaces, and bring the images it uses along
        /// from <paramref name="folders"/>. Returns the kept version.</summary>
        private int? Save(string name, DashboardDocument doc, IEnumerable<string> folders)
        {
            string file = FileOf(name), text = doc.Text(), fresh = file + ".new";
            foreach (var folder in folders.Distinct())
                foreach (var image in DashboardImageResolver.Resolve(text, folder))
                {
                    string to = ImagePath(name, image.FileName);
                    if (image.Path == null || File.Exists(to)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(image.Path, to);
                }
            int? version = null;
            MzdashWriter.Save(doc.Root, fresh);
            if (File.Exists(file))
            {
                var kept = Versions(name);
                version = kept.Count == 0 ? 1 : kept.Keys.Max() + 1;
                Directory.CreateDirectory(VersionsOf(name));
                File.Copy(file, Path.Combine(VersionsOf(name), version + ".json"), overwrite: true);
                foreach (var old in kept.OrderByDescending(k => k.Key).Skip(MaxVersions - 1)) File.Delete(old.Value);
                File.Delete(file);
            }
            File.Move(fresh, file);
            _plugin.ReloadDashboardLibrary();
            return version;
        }

        /// <summary>Add what looks wrong, and which fields will stay empty.</summary>
        private JToken Checked(JObject result, string name, DashboardDocument doc, ICollection<int>? ids)
        {
            var warnings = DashboardCheck.Run(doc, ids, DashboardDisplayInfo.FromMzdash(doc.Root).Shape == "Round");
            var missing = DashboardImageResolver.Resolve(doc.Text(), FolderOf(name)).Where(i => i.Path == null).Select(i => "MD5/" + i.FileName).ToArray();
            if (missing.Length > 0) warnings.Add("Images that weren't found: " + string.Join(", ", missing));
            if (warnings.Count > 0) result["warnings"] = new JArray(warnings);
            var empty = _content.OnUi(() => Unfed(doc, name, _plugin.GetCurrentWheelPageGuid(), AzomPlugin.Cm2PageGuid));
            if (empty.Length > 0) result["fields_without_source"] = new JArray(empty);
            return result;
        }

        /// <summary>Channels the dashboard reads that nothing feeds. UI thread.</summary>
        private string[] Unfed(DashboardDocument doc, string name, params Guid?[] pages)
        {
            var mapped = pages.Where(p => p != null).Select(p => _plugin.ChannelMapping.MappingsFor(p))
                .Select(m => m != null && m.TryGetValue(WheelDashboardKey.Prefix + name, out var own) ? own : null).Where(m => m != null).ToList();
            return doc.Channels.Where(c => SourceOf(c).Length == 0 && !mapped.Any(m => m!.TryGetValue(c, out var v) && v.Length > 0)).ToArray();
        }

        // ===== Preview =====

        private JToken Preview(string name, int? page)
        {
            if (!DashboardPreviewRenderer.IsAvailable) throw new McpToolException("The preview is drawn by MOZA's Dashboard Studio, which comes with Pit House. It isn't installed.");
            var (bytes, folder) = Bytes(name);
            return Pictures(name, bytes, folder, page);
        }

        private JToken Test(string name, JObject values, int? page)
        {
            var (bytes, folder) = Bytes(name);
            var doc = DashboardDocument.Parse(ShareBundleFormat.DecodeText(bytes));
            if (page > doc.Pages.Count()) throw new McpToolException($"It has {doc.Pages.Count()} page(s).");
            var run = RunFormulas(doc, values);
            var outcome = new JObject { ["failing"] = new JArray(run.Failing), ["gives"] = new JArray(run.Shows) };
            if (run.Empty.Count > 0) outcome["taken_as_empty"] = new JArray(run.Empty);
            JArray pictures;
            // The outcome counts without them too.
            try { pictures = DashboardPreviewRenderer.IsAvailable ? Pictures(name, Encoding.UTF8.GetBytes(doc.Text()), folder, page) : throw new McpToolException("They need MOZA Pit House, which isn't installed."); }
            catch (McpToolException ex)
            {
                outcome["no_pictures"] = ex.Message;
                pictures = new JArray();
            }
            pictures.AddFirst(Said(outcome.ToString()));
            return pictures;
        }

        private static JArray Pictures(string name, byte[] bytes, string folder, int? page)
        {
            var render = DashboardPreviewRenderer.GetOrRenderAsync(name, bytes, folder);
            if (!render.Wait(s_renderPatience)) throw new McpToolException("The preview is still being drawn. Call it again in a moment.");
            var files = render.Result;
            if (files.Count == 0) throw new McpToolException("Dashboard Studio drew nothing. A missing image can cause that.");
            if (page > files.Count) throw new McpToolException($"It has {files.Count} page(s).");
            var blocks = new JArray();
            for (int i = 0; i < files.Count; i++)
            {
                if (page != null && page != i + 1) continue;
                blocks.Add(Said($"Page {i + 1} of {files.Count}"));
                blocks.Add(new JObject { ["type"] = "image", ["data"] = Convert.ToBase64String(File.ReadAllBytes(files[i])), ["mimeType"] = "image/png" });
            }
            return blocks;
        }

        private static JObject Said(string text) => new JObject { ["type"] = "text", ["text"] = text };

        private static DashboardRun.Result RunFormulas(DashboardDocument doc, JObject values)
        {
            AppDomain.CurrentDomain.AssemblyResolve += SimHubsEngine;
            try { return Run(doc, values); }
            catch (Exception ex) when (ex is IOException || ex is BadImageFormatException || ex is TypeLoadException || ex is MissingMemberException)
            {
                MozaLog.Warn($"[AZOM/Mcp] SimHub's JavaScript engine can't be used: {ex.GetType().Name}: {ex.Message}");
                throw new McpToolException("This version of SimHub has no JavaScript engine AZOM can use, so values can't be tried. preview_dashboard works.");
            }
            finally { AppDomain.CurrentDomain.AssemblyResolve -= SimHubsEngine; }
        }

        // On its own, so the engine is only looked for once SimHubsEngine is in place.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static DashboardRun.Result Run(DashboardDocument doc, JObject values) => DashboardRun.Run(doc, values);

        /// <summary>Asked for when SimHub ships another version of the engine than AZOM was built with.</summary>
        private static Assembly? SimHubsEngine(object sender, ResolveEventArgs e)
        {
            var wanted = new AssemblyName(e.Name);
            return wanted.Name == "Jint" && wanted.Version != null ? Assembly.Load("Jint") : null;
        }

        // ===== Upload =====

        private JToken Upload(string name, string? screenId, bool show)
        {
            var screen = TheScreen(screenId);
            var (bytes, folder) = Bytes(name);
            var doc = DashboardDocument.Parse(ShareBundleFormat.DecodeText(bytes));
            var display = DashboardDisplayInfo.FromMzdash(doc.Root);
            var fit = display.FitFor(screen.Product);
            DisplayCanvasMap.Resolve(screen.Product, out bool known);
            if (fit == DisplayFit.Unknown && !known)
                throw new McpToolException("AZOM can't tell which screen this is, so it can't check that the dashboard fits. Nothing was sent. Try again in a few seconds; the user can also upload it on the Dashboard tab.");
            if (fit == DisplayFit.Incompatible)
                throw new McpToolException($"'{name}' is {display.Width}x{display.Height}{(display.Shape.Length > 0 ? " " + display.Shape : "")} and doesn't fit the {screen.Name}. Nothing was sent.");
            if (doc.Count > DashboardDocument.MaxElements)
                throw new McpToolException($"'{name}' has {doc.Count} elements. The most a wheel is known to run is {DashboardDocument.MaxElements}: more can lock it up. Nothing was sent.");

            var sender = screen.Sender;
            string hash = ShareBundleFormat.Md5Hex(bytes);
            bool following;
            lock (s_uploads)
            {
                // The answer to an earlier call that ran out of patience.
                following = s_uploads.TryGetValue(screen.Id, out var last) && last.Sender == sender && last.Name == name && last.Hash == hash && sender.MzdashName == name
                    && (sender.IsUploadAttemptActive || DateTime.UtcNow - last.Started < s_followed);
                if (!following)
                {
                    if (sender.IsUploadAttemptActive) throw new McpToolException($"'{sender.MzdashName}' is being uploaded to this screen ({Percent(sender)}). Wait for it.");
                    // So that what it logged before isn't taken for this dashboard's.
                    PullLog(sender, 2);
                    bool queued = _content.OnUi(() => sender.TriggerManualUpload(bytes, name, folder.Length > 0 ? folder : null));
                    if (!queued) throw new McpToolException("The screen isn't ready for an upload. Try again in a few seconds.");
                    s_uploads[screen.Id] = (sender, name, hash, DateTime.UtcNow);
                    lock (s_renewed) s_renewed[screen.Id] = DateTime.UtcNow;
                    MozaLog.Info($"[AZOM/Mcp] Upload of '{name}' started");
                }
            }

            if (!Until(s_uploadPatience, () => sender.UploadLastOutcome != null && !sender.IsUploadAttemptActive))
                return new JObject { ["uploading"] = name, ["done"] = Percent(sender), ["next"] = "Call upload_dashboard again the same way to follow it." };
            lock (s_uploads) s_uploads.Remove(screen.Id);
            var outcome = sender.UploadLastOutcome;
            if (outcome != Outcome.Succeeded && outcome != Outcome.SkippedHashMatch) throw new McpToolException(Failure(outcome));

            var result = new JObject { [outcome == Outcome.Succeeded ? "uploaded" : "already_there"] = name, ["screen"] = screen.Id };
            if (show) result["shown"] = Show(screen, name, outcome == Outcome.Succeeded);
            var empty = _content.OnUi(() => Unfed(doc, name, screen.Cm2 ? AzomPlugin.Cm2PageGuid : _plugin.GetCurrentWheelPageGuid()));
            if (empty.Length > 0)
            {
                result["fields_without_source"] = new JArray(empty);
                result["next"] = $"Feed them with change_settings, as channels.{screen.Id}.<channel>, while the dashboard is on show.";
            }
            return result;
        }

        /// <summary>Through the setting, so it is in the change log and can be undone.</summary>
        private JToken Show(Screen screen, string name, bool renewed)
        {
            string id = screen.Id == "dash" ? "dash.dashboard" : "wheel_screen.dashboard";
            bool ready = Until(s_showPatience, () => screen.Sender.CanSendDashboardSwitch
                && screen.Sender.WheelState?.ConfigJsonList.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) == true);
            if (!ready) return $"No: the screen doesn't offer it yet. Set {id} to it with change_settings in a moment.";
            try
            {
                return _content.OnUi(() =>
                {
                    var changes = _content.Change(new JObject { [id] = name });
                    // It was on show already: the screen has to load the new version.
                    if (renewed && changes["already_set"] != null) _content.Reapply(id, name);
                    return changes;
                });
            }
            catch (Exception ex) when (ex is McpToolException || ex is InvalidOperationException) { return $"No: {ex.Message}"; }
        }

        // ===== The screen's log =====

        private JToken ScreenLog(string? screenId, int? lines)
        {
            var screen = TheScreen(screenId);
            if (!TelemetrySender.DeviceLogPullEnabled) throw new McpToolException("Reading the screen's log is turned off in AZOM's settings.");
            PullLog(screen.Sender, 5);
            var since = DateTime.UtcNow - s_logRecent;
            lock (s_renewed) if (s_renewed.TryGetValue(screen.Id, out var upload) && upload > since) since = upload;
            var log = _plugin.DeviceLogForDiagnostics.Snapshot().Where(e => e.Source == screen.Sender.DeviceLogSourceName)
                .Select(e => (e.ReceivedUtc, Text: Azom.Diagnostics.CaptureRedactor.RedactText(e.Text, _plugin.Data, full: true))).ToList();
            var errors = DashboardScreenLog.Problems(log, since);
            var result = new JObject { ["screen"] = screen.Id, ["showing"] = screen.Showing, ["last_minutes"] = Math.Round((DateTime.UtcNow - since).TotalMinutes, 1), ["errors"] = errors };
            if (errors.Count == 0) result["note"] = "No errors. The screen can only complain about values while it gets some: with a game running, or in AZOM's test mode.";
            if (lines is int n) result["newest_lines"] = new JArray(log.Skip(Math.Max(0, log.Count - Math.Min(n, 100))).Select(l => l.Text));
            return result;
        }

        /// <summary>Fetch what the screen has logged. It answers only when there is something new, 100 lines at a time.</summary>
        private static void PullLog(TelemetrySender sender, int times)
        {
            if (!TelemetrySender.DeviceLogPullEnabled) return;
            for (int i = 0; i < times; i++)
            {
                int had = sender.DeviceLogPayloads;
                sender.PullDeviceLogNow();
                if (!Until(s_logPatience, () => sender.DeviceLogPayloads != had)) return;
                Thread.Sleep(100);   // counted before it is stored
            }
        }

        // ===== Fonts =====

        /// <summary>From Pit House's copies of the screens' fonts.</summary>
        private static JToken Fonts()
        {
            string? studio = DashboardStudioLauncher.FindStudioExe();
            string folder = studio == null ? "" : Path.Combine(Path.GetDirectoryName(studio) ?? "", "DashboardFonts");
            var files = new List<(string[] Families, string Style, string File)>();
            if (folder.Length > 0 && Directory.Exists(folder))
                foreach (var file in Directory.GetFiles(folder).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var (families, style) = FontNames.Read(File.ReadAllBytes(file));
                    files.Add((families, style, Path.GetFileName(file)));
                }
            var result = new JObject
            {
                ["fonts"] = new JArray(DashboardElements.Fonts.Available.Select(font =>
                {
                    var o = new JObject { ["font"] = font };
                    var own = files.Where(f => f.Families.Contains(font, StringComparer.OrdinalIgnoreCase)).ToList();
                    if (own.Count > 0) o["files"] = new JObject(own.Select(f => new JProperty(f.File, f.Style)));
                    return o;
                })),
            };
            if (files.Count > 0) result["folder"] = AppPath(folder);
            else result["no_files"] = "The files come with MOZA Pit House, which isn't installed.";
            return result;
        }

        private static bool Until(TimeSpan patience, Func<bool> done)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed > patience || AzomPlugin.IsShuttingDown) return false;
                Thread.Sleep(200);
            }
            return true;
        }

        private static string Percent(TelemetrySender sender) => $"{Math.Round(sender.UploadProgress * 100)}%";

        private static string Failure(Outcome? outcome) => outcome switch
        {
            Outcome.Cancelled => "The user cancelled the upload.",
            Outcome.Aborted => "The connection to the screen was lost during the upload. Try again when it is back.",
            Outcome.NoFtSession => "The screen didn't start the transfer. Try again in a minute; if it keeps failing, the user has to reconnect the device.",
            Outcome.SubMsg1AckTimeout => "The screen didn't answer the upload. Try again in a minute.",
            Outcome.SubMsg2AckTimeout => "The screen stopped answering during the upload. Try again in a minute.",
            _ => "The upload failed inside AZOM; the log has the reason.",
        };
    }
}
