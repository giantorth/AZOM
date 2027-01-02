using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Azom.UI.DjsonImport;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Azom.Mcp
{
    /// <summary>
    /// An mzdash as the model reads and edits it. What a call doesn't name stays as it is in
    /// the file, so a dashboard made in Studio keeps everything AZOM has no word for. Host-free.
    /// </summary>
    internal sealed class DashboardDocument
    {
        internal const int MaxElements = DjsonConverter.DefaultMaxNodes;
        private const int MaxOverview = 60_000;

        // Not properties of the element, or never drawn where borderStyle is.
        private static readonly HashSet<string> s_skipped = new HashSet<string>(StringComparer.Ordinal)
        {
            "actions", "binding", "children", "guides", "id", "macros", "marcos", "name", "plugins", "type", "general.locked",
            "general.borderColor", "general.borderRadius", "general.borderWidth", "effect.gravitySensorEnabled",
        };

        public JObject Root { get; private set; }

        private DashboardDocument(JObject root) => Root = root;

        internal static DashboardDocument Parse(string text)
        {
            JObject root;
            try
            {
                using var reader = new JsonTextReader(new StringReader(text)) { MaxDepth = 256, DateParseHandling = DateParseHandling.None };
                root = JObject.Load(reader);
            }
            catch (JsonException ex) { throw new McpToolException("The dashboard's file is damaged: " + ex.Message); }
            var made = new DashboardDocument(root);
            if (DashboardElements.TypeOf(root) != "Window" || made.Width <= 0 || made.Height <= 0) throw new McpToolException("The file isn't a dashboard.");
            return made;
        }

        internal static DashboardDocument Create(string name, int width, int height, JArray? devices)
        {
            var ir = new IrDashboard { Name = name };
            ir.Screens.Add(new IrNode { Kind = IrKind.Screen, Name = "Page 1", Width = width, Height = height, Background = IrColor.Solid("#FF000000") });
            return new DashboardDocument(new MzdashWriter().Build(ir, width, height, devices));
        }

        /// <summary>What Studio declares in a new dashboard for a display. Without it, Studio draws
        /// the preview on a round screen.</summary>
        internal static JArray Devices(string productType, string hardware) => new JArray(new JObject
        {
            ["deviceId"] = 8, ["hardwareVersion"] = hardware, ["networkId"] = 1, ["productType"] = productType,
        });

        private int Size(string side) => (int?)Root["general"]?[side] is int own && own > 0 ? own : (int?)Pages.FirstOrDefault()?["general"]?[side] ?? 0;
        internal int Width => Size("width");
        internal int Height => Size("height");
        internal IEnumerable<JObject> Pages => Children(Root);
        internal string Text() => Root.ToString(Formatting.Indented);

        internal static IEnumerable<JObject> Children(JObject node) => (node["children"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>();

        internal static IEnumerable<JObject> Tree(JObject node) => new[] { node }.Concat(Children(node).SelectMany(Tree));

        internal int Count => Tree(Root).Count();

        internal static int Id(JObject node) => (int?)node["id"] ?? -1;

        internal JObject Find(int id) => Tree(Root).FirstOrDefault(n => Id(n) == id)
            ?? throw new McpToolException($"There is no element {id}. read_dashboard lists them.");

        internal IEnumerable<string> Channels => Tree(Root).SelectMany(n => (n["binding"] as JObject)?.Properties() ?? Enumerable.Empty<JProperty>())
            .SelectMany(b => DashboardBinding.Steps(b.Value)).SelectMany(DashboardBinding.Channels).Distinct();

        // ===== Reading =====

        /// <summary>One line per element: enough to find what to read or change.</summary>
        internal string Overview(int? page = null)
        {
            var sb = new StringBuilder();
            int number = 0;
            foreach (var p in Pages)
            {
                number++;
                if (page != null && Id(p) != page) continue;
                sb.Append("Page ").Append(number).Append(", ").AppendLine(Line(p));
                foreach (var c in Children(p)) Lines(sb, c, 1);
            }
            if (sb.Length <= MaxOverview) return sb.ToString();
            return sb.ToString(0, MaxOverview) + "\n(cut off: read one page with page)";
        }

        private static void Lines(StringBuilder sb, JObject node, int depth)
        {
            sb.Append(' ', depth * 2).AppendLine(Line(node));
            foreach (var c in Children(node)) Lines(sb, c, depth + 1);
        }

        private static string Line(JObject node)
        {
            string type = DashboardElements.TypeOf(node);
            var sb = new StringBuilder($"[{Id(node)}] {type} \"{(string?)node["name"]}\"");
            var g = node["general"];
            if (g?["x"] != null) sb.Append($" {Short(g["x"])},{Short(g["y"])} {Short(g["width"])}x{Short(g["height"])}");
            if (type == "Text") sb.Append($" size {Short(node["text"]?["fontSize"])} '{(string?)node["text"]?["text"]}'");
            if ((bool?)(g?["visible"] as JValue) == false) sb.Append(" hidden");
            var bindings = (node["binding"] as JObject)?.Properties().Select(b =>
            {
                var from = DashboardBinding.Steps(b.Value).SelectMany(DashboardBinding.Channels).Distinct().Select(u => DashboardChannels.Find(u)?.Short ?? u).ToList();
                return NameOf(type, b.Name) + ": " + (from.Count > 0 ? string.Join("+", from) : "expression");
            }).ToList();
            if (bindings?.Count > 0) sb.Append(" <- ").Append(string.Join("; ", bindings));
            return sb.ToString().Replace("\r", "").Replace("\n", "\\n");
        }

        private static string Short(JToken? t)
            => t is JValue v && (v.Type == JTokenType.Float || v.Type == JTokenType.Integer)
                ? Math.Round((double)v, 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : "?";

        internal static string NameOf(string type, string path) => DashboardElements.Properties(type).FirstOrDefault(p => p.Bound == path)?.Name ?? path;

        /// <summary>An element in the form edit_dashboard takes: only what differs from a new one.</summary>
        internal static JObject Read(JObject node, bool children)
        {
            string type = DashboardElements.TypeOf(node);
            var like = DashboardElements.Default(type);
            var o = new JObject { ["id"] = Id(node), ["type"] = type, ["name"] = node["name"]?.DeepClone() };
            var leaves = Leaves(node, "").ToDictionary(l => l.Path, l => l.Value);
            var done = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in DashboardElements.Properties(type))
            {
                var values = p.Paths.Select(x => leaves.TryGetValue(x, out var v) ? v : null).ToList();
                if (values.Any(v => v == null)) continue;
                JToken? shown = p.Choices.Length > 0
                    ? p.Choices.Where(c => c.Values.Zip(values, (a, b) => a == (string?)b).All(x => x)).Select(c => new JValue(c.Word)).FirstOrDefault()
                    : values.All(v => DashboardElements.Same(v, values[0])) ? DashboardElements.Show(values[0]!) : null;
                if (shown == null) continue;
                done.UnionWith(p.Paths);
                bool place = p.Name == "x" || p.Name == "y" || p.Name == "w" || p.Name == "h";
                if (place || like == null || p.Paths.Zip(values, (path, v) => !DashboardElements.Same(like.SelectToken(path), v)).Any(x => x)) o[p.Name] = shown;
            }
            foreach (var l in leaves)
                if (!done.Contains(l.Key) && !DashboardElements.Same(like?.SelectToken(l.Key), l.Value)) o[l.Key] = DashboardElements.Show(l.Value);
            if (node["binding"] is JObject { Count: > 0 } bound)
                o["bind"] = new JObject(bound.Properties().Select(b => new JProperty(NameOf(type, b.Name), DashboardBinding.Show(b.Value))));
            var below = Children(node).ToList();
            if (below.Count > 0) o["children"] = children ? new JArray(below.Select(c => Read(c, true))) : (JToken)new JArray(below.Select(Id));
            return o;
        }

        private static IEnumerable<(string Path, JToken Value)> Leaves(JObject node, string prefix)
        {
            foreach (var p in node.Properties())
            {
                string path = prefix + p.Name;
                if (s_skipped.Contains(path) || p.Value.Type == JTokenType.Null) continue;
                if (p.Value is JObject o && !DashboardElements.IsColor(o))
                    foreach (var l in Leaves(o, path + ".")) yield return l;
                else yield return (path, p.Value);
            }
        }

        // ===== Editing =====

        /// <summary>
        /// Do all changes or none: every problem of the call is in the exception. Returns the ids
        /// that were added and changed. <paramref name="open"/> opens another dashboard to copy from.
        /// </summary>
        internal (List<int> Added, List<int> Changed) Edit(JArray changes, Func<string, DashboardDocument> open)
        {
            if (changes.Count == 0) throw new McpToolException("changes is empty.");
            var before = Root;
            Root = (JObject)before.DeepClone();
            var problems = new List<string>();
            var added = new List<int>();
            var changed = new List<int>();
            var known = new HashSet<string>(Channels, StringComparer.Ordinal);
            for (int i = 0; i < changes.Count; i++)
            {
                try { One(changes[i] as JObject ?? throw new McpToolException("has to be an object with do"), open, known, added, changed, problems, $"Change {i + 1}"); }
                catch (McpToolException ex) { problems.Add($"Change {i + 1}: {ex.Message}"); }
            }
            int count = Count;
            if (problems.Count == 0 && count > MaxElements && count > Tree(before).Count())
                problems.Add($"The dashboard would have {count} elements. The most a wheel is known to run is {MaxElements}: more can lock it up.");
            if (problems.Count == 0 && !Pages.Any()) problems.Add("A dashboard needs a page.");
            if (problems.Count > 0)
            {
                Root = before;
                throw new McpToolException("Nothing was changed.\n" + string.Join("\n", problems.Distinct().Take(40)));
            }
            Root["imageResources"] = new JArray(DashboardElements.Image.Matches(new JArray(Pages.Select(p => p.DeepClone())).ToString(Formatting.None))
                .Cast<System.Text.RegularExpressions.Match>().Select(m => m.Value).Distinct());
            Root["lastModified"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var there = new HashSet<int>(Tree(Root).Select(Id));
            return (added.Where(there.Contains).ToList(), changed.Where(c => there.Contains(c) && !added.Contains(c)).Distinct().ToList());
        }

        private static readonly Dictionary<string, string[]> s_actions = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["add"] = new[] { "in", "before", "elements" },
            ["set"] = new[] { "ids", "to" },
            ["remove"] = new[] { "ids" },
            ["move"] = new[] { "ids", "in", "before" },
            ["copy"] = new[] { "ids", "from", "in", "before", "to" },
        };

        private void One(JObject c, Func<string, DashboardDocument> open, HashSet<string> known, List<int> added, List<int> changed, List<string> problems, string where)
        {
            string action = c["do"]?.Type == JTokenType.String ? (string)c["do"]! : "";
            if (!s_actions.TryGetValue(action, out var takes)) throw new McpToolException($"do is one of: {string.Join(", ", s_actions.Keys)}");
            foreach (var p in c.Properties())
                if (p.Name != "do" && !takes.Contains(p.Name)) throw new McpToolException($"{action} has no '{p.Name}'. It takes: {string.Join(", ", takes)}");

            if (action == "add")
            {
                if (!(c["elements"] is JArray { Count: > 0 } elements)) throw new McpToolException("add needs elements, a list");
                foreach (var e in elements)
                {
                    var node = New(e, known, problems, where);
                    Insert(node, c);
                    Number(node, added);
                }
                return;
            }

            var ids = c["ids"] is JArray { Count: > 0 } list && list.All(x => x.Type == JTokenType.Integer) ? list.Select(x => (int)x).ToList()
                : throw new McpToolException($"{action} needs ids, a list of element ids");
            var other = action == "copy" && c["from"] is JToken from && from.Type != JTokenType.Null
                ? open(from.Type == JTokenType.String ? (string)from! : throw new McpToolException("from needs a dashboard's name")) : null;
            var to = c["to"] as JObject;
            if (action == "set" && (to == null || to.Count == 0)) throw new McpToolException("set needs to, an object of properties");
            if (other != null) known.UnionWith(other.Channels);
            foreach (int id in ids)
            {
                var node = (other ?? this).Find(id);
                if (action != "copy" && node == Root) throw new McpToolException("0 is the dashboard itself");
                switch (action)
                {
                    case "set":
                        Apply(node, to!, known, problems, $"{where}, element {id}");
                        changed.Add(id);
                        break;
                    case "remove":
                        node.Remove();
                        break;
                    case "move":
                        if (Tree(node).Any(n => Id(n) == ((int?)(c["in"] as JValue) ?? -1) || Id(n) == ((int?)(c["before"] as JValue) ?? -1)))
                            throw new McpToolException($"{id} can't go inside or before itself");
                        var parent = (JObject)node.Parent!.Parent!.Parent!;
                        node.Remove();
                        Insert(node, c, parent);
                        changed.Add(id);
                        break;
                    case "copy":
                        if (DashboardElements.TypeOf(node) == "Window") throw new McpToolException("0 is the dashboard itself: copy its pages");
                        var copy = (JObject)node.DeepClone();
                        if (to != null) Apply(copy, to, known, problems, $"{where}, copy of {id}");
                        Insert(copy, c, other == null ? (JObject)node.Parent!.Parent!.Parent! : null);
                        Number(copy, added);
                        break;
                }
            }
        }

        /// <summary>Put it in "in" (or where it was), on top of what is there or under "before".</summary>
        private void Insert(JObject node, JObject c, JObject? was = null)
        {
            string type = DashboardElements.TypeOf(node);
            bool page = type == "Screen";
            JObject? under = c["before"] is JValue { Type: JTokenType.Integer } b ? Find((int)b) : null;
            var parent = c["in"] is JValue { Type: JTokenType.Integer } i ? Find((int)i) : under != null ? (JObject?)under.Parent?.Parent?.Parent : page ? Root : was;
            if (parent == null) throw new McpToolException("needs in: the id of the page or layer it goes in");
            string into = DashboardElements.TypeOf(parent);
            if (page ? into != "Window" : into != "Screen" && into != "Layer")
                throw new McpToolException(page ? "a Screen (page) goes in 0, the dashboard" : $"a {type} goes in a page or a Layer, not in a {into}");
            if (page && node["general"] is JObject g) { g["width"] = Width; g["height"] = Height; }
            var children = parent["children"] as JArray ?? (JArray)(parent["children"] = new JArray())!;
            if (under == null) children.Add(node);
            else
            {
                int at = children.IndexOf(under);
                if (at < 0) throw new McpToolException($"{Id(under)} isn't in {Id(parent)}");
                children.Insert(at, node);
            }
        }

        private void Number(JObject node, List<int> added)
        {
            foreach (var n in Tree(node)) n["id"] = -1;
            var used = new HashSet<int>(Tree(Root).Select(Id));
            int next = Math.Max(0, used.Max()) + 1;
            foreach (var n in Tree(node))
            {
                if (next > MzdashWriter.MaxElementId) next = 1;
                while (used.Contains(next) && next <= MzdashWriter.MaxElementId) next++;
                n["id"] = next;
                used.Add(next);
                added.Add(next++);
            }
        }

        private static JObject New(JToken spec, HashSet<string> known, List<string> problems, string where)
        {
            if (!(spec is JObject s)) throw new McpToolException("an element is an object with type");
            string type = s["type"]?.Type == JTokenType.String ? (string)s["type"]! : "";
            var like = DashboardElements.Default(type) ?? throw new McpToolException($"'{type}' can't be added. Types: {string.Join(", ", DashboardElements.Types)}");
            type = DashboardElements.TypeOf(like);
            var node = (JObject)like.DeepClone();
            if (type != "Layer" && type != "Screen")
                foreach (var side in new[] { "x", "y", "w", "h" })
                    if (s[side] == null) problems.Add($"{where}: a {type} needs {side}");
            var own = new JObject(s.Properties().Where(p => p.Name != "type" && p.Name != "children" && p.Name != "id"));
            Apply(node, own, known, problems, $"{where}, {type} '{(string?)node["name"]}'");
            if (s["children"] is JArray { Count: > 0 } children)
            {
                if (type != "Layer" && type != "Screen") throw new McpToolException($"a {type} has no children: only a Layer or a page does");
                var list = (JArray)node["children"]!;
                foreach (var c in children)
                {
                    var child = New(c, known, problems, where);
                    if (DashboardElements.TypeOf(child) == "Screen") throw new McpToolException("a Screen (page) goes in 0, the dashboard");
                    list.Add(child);
                }
            }
            return node;
        }

        private static void Apply(JObject node, JObject to, HashSet<string> known, List<string> problems, string where)
        {
            string type = DashboardElements.TypeOf(node);
            var like = DashboardElements.Default(type);
            foreach (var p in to.Properties())
            {
                try
                {
                    if (p.Name == "name")
                    {
                        if (p.Value.Type != JTokenType.String) throw new McpToolException("needs text");
                        node["name"] = p.Value.DeepClone();
                    }
                    else if (p.Name == "bind")
                    {
                        if (!(p.Value is JObject bind)) throw new McpToolException("needs an object of properties and what drives them");
                        foreach (var b in bind.Properties())
                        {
                            try { Bind(node, type, like, b, known); }
                            catch (McpToolException ex) { problems.Add($"{where}: bind {b.Name} {ex.Message}."); }
                        }
                    }
                    else SetOne(node, type, like, p.Name, p.Value);
                }
                catch (McpToolException ex) { problems.Add($"{where}: {p.Name} {ex.Message}."); }
            }
        }

        private static McpToolException Unknown(string type) => new McpToolException(
            $"isn't a property of {type}. It has: name, bind, {string.Join(", ", DashboardElements.Properties(type).Select(x => x.Name))}, or a full path like effect.opacity");

        private static void SetOne(JObject node, string type, JObject? like, string name, JToken given)
        {
            var p = DashboardElements.Property(type, name);
            if (p?.Choices.Length > 0)
            {
                var choice = p.Choices.FirstOrDefault(x => given.Type == JTokenType.String && x.Word == (string?)given);
                if (choice.Values == null) throw new McpToolException($"is one of: {string.Join(", ", p.Choices.Select(x => x.Word))}");
                for (int i = 0; i < p.Paths.Length; i++) Put(node, like, p.Paths[i], choice.Values[i]);
                return;
            }
            foreach (var path in p?.Paths ?? new[] { name })
            {
                var now = Leaf(node, like, path) ?? throw Unknown(type);
                Put(node, like, path, DashboardElements.Read(path, now, given));
            }
        }

        /// <summary>What is at a path that may be set, in the element or in a new one of its type.</summary>
        internal static JToken? Leaf(JObject node, JObject? like, string path)
        {
            if (path.IndexOf('.') < 0 || s_skipped.Contains(path.Split('.')[0]) || path.Any(ch => !char.IsLetterOrDigit(ch) && ch != '.' && ch != '_')) return null;
            var now = At(like, path) ?? At(node, path);
            return now is JObject o && !DashboardElements.IsColor(o) ? null : now;
        }

        private static JToken? At(JObject? node, string path)
        {
            JToken? t = node;
            foreach (var part in path.Split('.')) t = (t as JObject)?[part];
            return t;
        }

        internal static void Put(JObject node, JObject? like, string path, JToken value)
        {
            var parts = path.Split('.');
            var at = node;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                // A file from an older Studio can lack a whole block.
                if (!(at[parts[i]] is JObject next))
                    at[parts[i]] = next = At(like, string.Join(".", parts.Take(i + 1))) is JObject d ? (JObject)d.DeepClone() : new JObject();
                at = next;
            }
            at[parts[parts.Length - 1]] = value.DeepClone();
        }

        private static void Bind(JObject node, string type, JObject? like, JProperty b, HashSet<string> known)
        {
            var p = DashboardElements.Property(type, b.Name);
            if (p != null && p.Bound == null) throw new McpToolException($"can't be driven as one: name the path, like {p.Paths[0]}");
            string path = p?.Bound ?? b.Name;
            var binding = node["binding"] as JObject ?? (JObject)(node["binding"] = new JObject())!;
            if (b.Value.Type == JTokenType.Null)
            {
                binding.Remove(path);
                return;
            }
            if (Leaf(node, like, path) == null && binding[path] == null) throw Unknown(type);
            binding[path] = DashboardBinding.Read(b.Value, known);
        }
    }
}
