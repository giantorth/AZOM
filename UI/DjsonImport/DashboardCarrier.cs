using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace Azom.UI.DjsonImport
{
    /// <summary>What a formula's result is used as, which decides how it is carried.</summary>
    public enum CarryKind
    {
        /// <summary>True or false: 1 bit.</summary>
        Flag,
        /// <summary>One of a few values the screen knows: 1 to 4 bits.</summary>
        Choice,
        Color,
        /// <summary>Numbers, times and up to 4 characters in one numeric channel.</summary>
        Text,
        /// <summary>Text of any length on a string channel.</summary>
        LongText,
        Number,
        /// <summary>A position or size in whole units: 11 bits.</summary>
        Size,
        /// <summary>A property path or NCalc formula, published as it is.</summary>
        Source,
    }

    /// <summary>A formula at its place in the dashboard.</summary>
    public sealed class PlacedFormula
    {
        public string Body { get; }
        public FormulaContext Context { get; }
        public string Key { get; }

        public PlacedFormula(string body, FormulaContext context)
        {
            // Only what the formula could ask for tells two places apart.
            Body = body;
            Context = context;
            Key = context.Key + "\n" + body;
        }
    }

    /// <summary>One value SimHub works out for the screen.</summary>
    public sealed class CarriedValue
    {
        public int Id { get; set; }
        public CarryKind Kind { get; set; }
        /// <summary>One formula; for a flag, all that have to be true.</summary>
        public List<PlacedFormula> Formulas { get; } = new List<PlacedFormula>();
        public string Source { get; set; } = "";
        public string Format { get; set; } = "";
        /// <summary>The design-time value, for a result that is none.</summary>
        public object? Otherwise { get; set; }
        public List<object> Choices { get; } = new List<object>();
        public string Label { get; set; } = "";
        /// <summary>Changes many times a second.</summary>
        public bool Fast { get; set; }

        /// <summary>A source that gives a text, which no numeric channel can bring over.</summary>
        internal bool IsText { get; set; }

        /// <summary>Whether the script folder gives the value, not a property of its own.</summary>
        internal bool Scripted { get; set; }

        internal double Weight { get; set; }
        internal string Url { get; set; } = "";
        internal int Shift { get; set; }
        internal bool OnStringChannel { get; set; }
        /// <summary>Its place among the values that share a string channel, or -1.</summary>
        internal int Part { get; set; } = -1;

        /// <summary>The property itself, for a source that is no more than one.</summary>
        internal string Property => Kind == CarryKind.Source && s_property.IsMatch(Source) ? Source : "";
        private static readonly Regex s_property = new Regex(@"^[A-Za-z_]\w*(\.[\w-]+)+$", RegexOptions.CultureInvariant);

        /// <summary>About how many characters it takes in a shared string, with the separator.</summary>
        internal int Characters => 1 + (Length > 0 ? Length : Kind == CarryKind.LongText ? 16 : Kind == CarryKind.Text ? 8 : 7);
        /// <summary>How long its texts were when tried out, or 0.</summary>
        internal int Length { get; set; }

        internal int Bits => Kind == CarryKind.Flag ? 1 : Kind == CarryKind.Size ? 11
            : Kind == CarryKind.Choice ? (int)Math.Ceiling(Math.Log(Choices.Count, 2) - 1e-9) : WholeChannel;
        internal const int WholeChannel = 24;

        /// <summary>Stands in a binding for the read, until the channel is known.</summary>
        internal string Token => "\u00ABcarry:" + Id.ToString(CultureInfo.InvariantCulture) + "\u00BB";
    }

    /// <summary>
    /// Brings values the wheel can't work out itself to the screen: SimHub runs the formula and
    /// the result goes over a catalog channel borrowed for this dashboard. Values are only asked
    /// for during conversion. Which get a channel is decided at the end, when it is known what is
    /// left of the dashboard and how much each value matters. When the numeric channels run out,
    /// values that change slowly share string channels.
    ///
    /// <para>The formulas, the dashboard's helper scripts and the packing go into a script folder
    /// named after its content. A channel's mapping only names the folder and the channel, so all
    /// formulas share one engine, as in SimHub's own dashboards.</para>
    /// </summary>
    public sealed class DashboardCarrier
    {
        /// <summary>Starts the mapping of a channel that a script folder feeds.</summary>
        public const string ScriptPrefix = "js:/*azom:";
        public const string ScriptFile = "zz-azom.js";
        /// <summary>In the mapping of a channel that changes all the time.</summary>
        internal const string FastMark = ", true";

        private static readonly Regex s_token = new Regex("\u00ABcarry:(\\d+)\u00BB", RegexOptions.CultureInvariant);
        private static readonly Regex s_read = new Regex(@"Telemetry\.get\(""([^""]+)""\)", RegexOptions.CultureInvariant);
        // By the last part of the name: Brakes.TempRR and WindSpeed don't change fast.
        private static readonly Regex s_fast = new Regex(
            @"(?:^|\.)(?:(?:Filtered|Current|Car|Smoothed)?(?:Rpms?|Speed(?:Kmh|Mph|Local)?|Gear|Throttle|Brake|Clutch|Steer\w*)"
            + @"|CarSettings_\w*RPM\w*|\w*Shift(?:Light|Now|Point)\w*|\w*RedLine\w*|\w*Delta|\w*Delta(?:Time|Seconds|Progress\w*|ToBest\w*|ToSession\w*)|CurrentLapTime|LapTime\.Current)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>What fits one value frame; with scripts no more than that is fast.</summary>
        private const int FastChannels = 13;

        private static readonly Lazy<string> s_script = new Lazy<string>(() =>
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Azom.Data.DjsonCarry.js")
                ?? throw new InvalidOperationException("DjsonCarry.js isn't embedded");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        });

        private readonly List<CarriedValue> _values = new List<CarriedValue>();
        private readonly Dictionary<string, CarriedValue> _byKey = new Dictionary<string, CarriedValue>(StringComparer.Ordinal);

        internal static string Script => s_script.Value;

        // ===== Asking =====

        public CarriedValue AskSource(string source, string key, bool text)
            => Ask(CarryKind.Source, "source\n" + key, v => { v.Source = source; v.IsText = text; v.Label = source; v.Fast = s_fast.IsMatch(source); });

        public CarriedValue Ask(CarryKind kind, IEnumerable<PlacedFormula> formulas, string format, object? otherwise,
                                IEnumerable<object>? choices, string label, IEnumerable<string> reads)
        {
            var all = formulas.ToList();
            var options = choices?.ToList();
            string key = kind + "\n" + format + "\n" + otherwise + "\n" + string.Join("\n&\n", all.Select(f => f.Key).OrderBy(k => k, StringComparer.Ordinal));
            var value = Ask(kind, key, v =>
            {
                v.Formulas.AddRange(all);
                v.Format = format;
                v.Otherwise = otherwise;
                if (options != null) v.Choices.AddRange(options);
                v.Label = label;
            });
            if (reads.Any(r => s_fast.IsMatch(r))) value.Fast = true;
            return value;
        }

        private CarriedValue Ask(CarryKind kind, string key, Action<CarriedValue> fill)
        {
            if (_byKey.TryGetValue(key, out var known)) return known;
            var value = new CarriedValue { Id = _values.Count, Kind = kind };
            fill(value);
            _values.Add(value);
            return _byKey[key] = value;
        }

        internal static bool IsCarried(string expression) => s_token.IsMatch(expression);

        /// <summary>Every channel the bindings read.</summary>
        internal static HashSet<string> ChannelsOf(IrDashboard dashboard)
        {
            var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var screen in dashboard.Screens)
                Each(screen, (_, b) => { foreach (Match m in s_read.Matches(b.Expression)) urls.Add(m.Groups[1].Value); });
            return urls;
        }

        // ===== Handing out channels =====

        /// <summary>Give the values the dashboard still uses a channel each, or a share of one,
        /// and put the reads into its bindings. A binding whose value gets none is removed and
        /// leaves its value as it is now.</summary>
        /// <returns>The values that got no channel.</returns>
        internal List<CarriedValue> Assign(IrDashboard dashboard, IReadOnlyList<ChannelRow> catalog, List<ChannelAllocation> allocations,
                                           string scriptFolder, bool scripts = true)
        {
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var used = new Dictionary<int, CarriedValue>();
            for (int s = 0; s < dashboard.Screens.Count; s++)
            {
                double page = s == dashboard.DefaultScreen ? 100 : dashboard.Screens[s].InGame ? 10 : 1;
                Each(dashboard.Screens[s], (node, b) =>
                {
                    foreach (Match m in s_read.Matches(b.Expression)) reserved.Add(m.Groups[1].Value);
                    foreach (Match m in s_token.Matches(b.Expression))
                    {
                        var v = _values[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)];
                        if (!used.ContainsKey(v.Id)) { used[v.Id] = v; v.Weight = 0; v.Url = ""; v.OnStringChannel = false; v.Part = -1; }
                        v.Weight += page * Weight(node, b);
                    }
                });
            }

            var free = catalog.Where(c => c.Url.IndexOf("/patch/", StringComparison.OrdinalIgnoreCase) < 0
                && !c.DefaultProperty.StartsWith("@internal/", StringComparison.Ordinal) && !reserved.Contains(c.Url)).ToList();
            // Unmapped channels first: lending those takes nothing away.
            List<ChannelRow> Pool(string codec) => free.Where(c => string.Equals(c.Compression, codec, StringComparison.OrdinalIgnoreCase))
                .OrderBy(c => string.IsNullOrWhiteSpace(c.DefaultProperty) ? 0 : 1).ThenBy(c => c.PackageLevel).ThenBy(c => c.Url, StringComparer.Ordinal).ToList();
            var numeric = Pool("float");
            var strings = Pool("string");

            var ordered = used.Values.OrderByDescending(v => v.Weight).ThenBy(v => v.Id).ToList();
            // The small ones together need few channels and decide what shows at all.
            var small = ordered.Where(v => v.Bits < CarriedValue.WholeChannel).ToList();
            var groups = new List<List<CarriedValue>>();
            foreach (var set in new[] { small.Where(v => v.Fast), small.Where(v => !v.Fast) })
            {
                int bits = CarriedValue.WholeChannel;
                foreach (var v in set)
                {
                    if (bits + v.Bits > CarriedValue.WholeChannel) { groups.Add(new List<CarriedValue>()); bits = 0; }
                    v.Shift = bits;
                    bits += v.Bits;
                    groups[groups.Count - 1].Add(v);
                }
            }
            groups = groups.Take(numeric.Count).ToList();
            // What changes fast can't share a string; then the ones that matter most.
            var whole = ordered.Where(v => v.Bits == CarriedValue.WholeChannel && v.Kind != CarryKind.LongText && !(v.IsText && scripts))
                .OrderBy(v => v.Fast || !scripts || v.Kind == CarryKind.Source && v.Property.Length == 0 ? 0 : 1).ToList();
            groups.AddRange(whole.Take(numeric.Count - groups.Count).Select(v => { v.Shift = 0; return new List<CarriedValue> { v }; }));
            Share(whole.Skip(groups.Count(g => g[0].Bits == CarriedValue.WholeChannel)).Concat(ordered.Where(v => v.IsText && scripts)).ToList());

            var fastGroups = new HashSet<List<CarriedValue>>(groups.Where(g => g.Any(v => v.Fast))
                .OrderByDescending(g => g.Where(v => v.Fast).Sum(v => v.Weight)).Take(scripts ? FastChannels : int.MaxValue));
            // Frames are made of channels with the same rate in Telemetry.json. With scripts the
            // sender picks its own (ChangedFrameSender), so the fast ones take the smallest set
            // that has room and share few frames; without, they take the fastest channels.
            int fastLevel = !scripts ? -1 : numeric.GroupBy(c => c.PackageLevel).Where(g => g.Count() >= fastGroups.Count)
                .OrderBy(g => g.Count()).Select(g => g.Key).DefaultIfEmpty(-1).First();
            if (!scripts) numeric = numeric.Take(groups.Count).ToList();
            foreach (var group in groups.OrderBy(g => fastGroups.Contains(g) ? 0 : 1))
            {
                bool fast = fastGroups.Contains(group);
                var row = !scripts ? fast ? numeric.OrderBy(c => c.PackageLevel).First() : numeric.OrderByDescending(c => c.PackageLevel).First()
                    : fast ? numeric.OrderBy(c => c.PackageLevel == fastLevel ? 0 : 1).First()
                    : numeric.OrderBy(c => c.PackageLevel == fastLevel ? 1 : 0).First();
                numeric.Remove(row);
                foreach (var v in group) Take(v, row, fast);
            }

            // Texts take a string channel each while there are enough of them; the rest shares.
            void Share(List<CarriedValue> left)
            {
                var texts = ordered.Where(v => v.Kind == CarryKind.LongText).ToList();
                if (!scripts) left.Clear();
                left.RemoveAll(v => v.Kind == CarryKind.Source && v.Property.Length == 0);
                int alone = texts.Count;
                while (alone > 0 && alone + Shares(texts.Skip(alone).Concat(left)).Count > strings.Count) alone--;
                foreach (var v in texts.Take(alone))
                {
                    v.OnStringChannel = true;
                    Take(v, strings[0]);
                    strings.RemoveAt(0);
                }
                var shares = Shares(texts.Skip(alone).Concat(left));
                if (shares.Count > strings.Count)
                {
                    // Not all fit: drop from the least important up.
                    int room = strings.Count * SharedCharacters;
                    shares = Shares(texts.Skip(alone).Concat(left).OrderByDescending(v => v.Weight).TakeWhile(v => (room -= v.Characters) >= 0)).Take(strings.Count).ToList();
                }
                foreach (var share in shares)
                {
                    for (int i = 0; i < share.Count; i++) { share[i].Part = i; Take(share[i], strings[0]); }
                    strings.RemoveAt(0);
                }
            }

            void Take(CarriedValue v, ChannelRow row, bool fast = false)
            {
                v.Url = row.Url;
                // A fast property goes through the script too, for the mark on its mapping.
                v.Scripted = v.Kind != CarryKind.Source || v.Part >= 0 || (fast && scripts && v.Property.Length > 0);
                var allocation = allocations.Find(a => a.Url == row.Url);
                if (allocation == null)
                {
                    allocations.Add(allocation = new ChannelAllocation { Url = row.Url, PackageLevel = row.PackageLevel });
                    allocation.Source = !v.Scripted ? v.Source
                        : $"{ScriptPrefix}{scriptFolder}*/return azom.channel({JsonConvert.ToString(row.Url)}{(fast ? FastMark : "")})";
                }
                allocation.Label += (allocation.Label.Length > 0 ? ", " : "") + v.Label;
            }

            foreach (var screen in dashboard.Screens) Resolve(screen);
            return ordered.Where(v => v.Url.Length == 0).ToList();
        }

        /// <summary>Of the 100 a string channel is declared for.</summary>
        private const int SharedCharacters = 92;

        /// <summary>Fill strings with values that stand near each other, as those change together.</summary>
        private static List<List<CarriedValue>> Shares(IEnumerable<CarriedValue> values)
        {
            var all = new List<List<CarriedValue>>();
            int left = 0;
            foreach (var v in values.OrderBy(v => v.Fast ? 1 : 0).ThenBy(v => v.Id))
            {
                if (v.Characters > left) { all.Add(new List<CarriedValue>()); left = SharedCharacters; }
                all[all.Count - 1].Add(v);
                left -= v.Characters;
            }
            return all;
        }

        private static double Weight(IrNode node, IrBinding b)
        {
            // What an element says matters more than its color, and a large one more than a small one.
            double kind = b.Target == "text.text" || b.Target.EndsWith(".value", StringComparison.Ordinal) || b.Target == "image.src" ? 3
                : b.Target == "general.visible" ? 5 : b.Target.EndsWith("Color", StringComparison.Ordinal) ? 1 : 1.5;
            return kind * (1 + Math.Min(1, Math.Sqrt(Math.Max(0, node.Width * node.Height)) / 100));
        }

        private static void Each(IrNode node, Action<IrNode, IrBinding> action)
        {
            foreach (var b in node.Bindings) action(node, b);
            foreach (var c in node.Children) Each(c, action);
        }

        private void Resolve(IrNode node)
        {
            for (int i = node.Bindings.Count - 1; i >= 0; i--)
            {
                var b = node.Bindings[i];
                bool missing = false;
                b.Expression = s_token.Replace(b.Expression, m =>
                {
                    var v = _values[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)];
                    if (v.Url.Length > 0) return Read(v);
                    missing = true;
                    return "0";
                });
                if (!missing) continue;
                node.Bindings.RemoveAt(i);
                b.Settle?.Invoke(node, b);
            }
            foreach (var c in node.Children) Resolve(c);
        }

        // ===== On the screen =====

        /// <summary>The JavaScript that gets the value back out of its channel.</summary>
        internal static string Read(CarriedValue v)
        {
            string raw = ChannelResolver.ChannelRead(v.Url);
            if (v.Part >= 0)
            {
                string part = $"(String({raw}||'').split('|')[{v.Part}]||'')";
                return v.Kind == CarryKind.Color ? $"('#'+({part}||'00000000'))"
                    : v.Kind == CarryKind.Text || v.Kind == CarryKind.LongText ? part
                    : v.Kind == CarryKind.Source ? $"(function(s){{return isNaN(s)?s:Number(s);}})({part})" : $"(Number({part})||0)";
            }
            switch (v.Kind)
            {
                case CarryKind.Flag: return $"((({raw}>>{v.Shift})&1)===1)";
                case CarryKind.Choice:
                    int mask = (1 << v.Bits) - 1;
                    return $"([{string.Join(",", v.Choices.Select(Literal))}][({raw}>>{v.Shift})&{mask}])";
                // From -512 up; 0 is for no value yet.
                case CarryKind.Size: return $"(function(n){{return n?n-512:{Literal(v.Otherwise ?? 0d)};}})(({raw}>>{v.Shift})&2047)";
                case CarryKind.Color: return DecodeColor(raw);
                case CarryKind.Text: return DecodeText(raw);
                case CarryKind.LongText: return v.OnStringChannel ? raw : DecodeText(raw);
                default: return raw;
            }
        }

        internal static string DecodeColor(string raw)
            => "((function(v){v=Math.round(Number(v));var h=function(n,l){return ('00000'+n.toString(16)).slice(-l);};"
             + "if(v>=0)return '#'+h(v,6);if(!(v<-1))return '#00000000';v=-2-v;"
             + "return '#'+[v>>18,v>>12,v>>6,v].map(function(n){return h(Math.round((n&63)*85/21),2);}).join('');})(" + raw + "))";

        private static readonly Lazy<string> s_shapes = new Lazy<string>(() =>
        {
            // [key, start] from the script, so both ends always agree.
            var m = Regex.Match(Script, @"var shapes = '([^']+)'\s*\+ '([^']+)'\s*\+ '([^']+)'");
            double start = 1;
            var list = new List<string>();
            foreach (var s in (m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value).Split(','))
            {
                var p = s.Split(':');
                list.Add($"['{p[0]}',{start.ToString(CultureInfo.InvariantCulture)}]");
                start += double.Parse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture);
            }
            return "[" + string.Join(",", list) + "]";
        });

        internal static string DecodeText(string raw)
            => "((function(v){v=Math.round(Number(v));if(!v)return '';var o='',i,k;"
             + "if(v<0){v=-v;var w=Math.floor(v/4477456);v%=4477456;"
             + "for(;v>0;v=Math.floor(v/46))o+=' 0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ.:-+/%\u00B0#'.charAt(v%46-1);"
             + "return w===0?o:w===1?o.toLowerCase():o.charAt(0)+o.slice(1).toLowerCase();}"
             + "var t=" + s_shapes.Value + ";for(i=t.length-1;t[i][1]>v;)i--;k=t[i][0];v-=t[i][1];"
             + "var d=+k[1],p=k.slice(-1)==='p',s=k[2]==='+'||k[2]==='-'?k[2]:'',u=Math.pow(10,d),f=d?'.'+String(v%u).padStart(d,'0'):'';v=Math.floor(v/u);"
             + "var z=function(n){return String(n).padStart(2,'0');};"
             + "if(k[0]==='t')o=[Math.floor(v/60),z(v%60)];else if(k[0]==='h')o=[Math.floor(v/3600),z(Math.floor(v/60)%60),z(v%60)];else o=[v];"
             + "if(p)o[0]=z(o[0]);return s+o.join(':')+f;})(" + raw + "))";

        internal static string Literal(object value)
            => value is double d ? d.ToString("R", CultureInfo.InvariantCulture) : value is bool b ? (b ? "true" : "false") : NCalcToJs.JsString((string)value);

        // ===== The script folder =====

        /// <summary>Write the folder the mappings of the assigned values refer to, and put its
        /// name, a hash of what is in it, into the mappings.</summary>
        /// <returns>The folder, or null when no value needs a script.</returns>
        internal string? WriteScripts(string root, string placeholder, DashboardFormulas formulas, List<ChannelAllocation> allocations, string name)
        {
            var carried = _values.Where(v => v.Url.Length > 0 && v.Scripted).ToList();
            if (carried.Count == 0) return null;

            var js = new StringBuilder();
            js.Append("// Formulas of the converted dashboard \"").Append(name.Replace("\n", " ")).AppendLine("\", for AZOM.").AppendLine();
            js.AppendLine(Script);
            foreach (var v in formulas.Fixed)
                js.Append("azom.variable(").Append(NCalcToJs.JsString(v.Key.ToLowerInvariant())).Append(", ").Append(v.Value == null ? "null" : Literal(v.Value)).AppendLine(");");
            foreach (var v in carried)
            {
                js.Append("// ").AppendLine(Regex.Replace(v.Label, @"\s+", " "));
                js.Append("azom.item(").Append(v.Id).Append(", { kind: '").Append(ScriptKind(v)).Append('\'');
                if (v.Format.Length > 0) js.Append(", format: ").Append(NCalcToJs.JsString(v.Format));
                if (v.Otherwise != null) js.Append(", otherwise: ").Append(Literal(v.Otherwise));
                if (v.Choices.Count > 0) js.Append(", choices: [").Append(string.Join(", ", v.Choices.Select(Literal))).Append(']');
                js.AppendLine(", all: [");
                if (v.Kind == CarryKind.Source) v.Formulas.Add(new PlacedFormula("return $prop(" + NCalcToJs.JsString(v.Property) + ");", FormulaContext.None));
                foreach (var f in v.Formulas)
                {
                    Append(js, f.Body, f.Context);
                    js.AppendLine(",");
                }
                js.AppendLine("] });");
            }
            foreach (var channel in carried.GroupBy(v => v.Url))
                js.Append(channel.First().Part >= 0 ? "azom.share(" : "azom.carry(").Append(JsonConvert.ToString(channel.Key)).Append(", [")
                  .Append(string.Join(", ", channel.OrderBy(v => v.Part).ThenBy(v => v.Shift).Select(v => v.Part >= 0 ? v.Id.ToString(CultureInfo.InvariantCulture) : $"[{v.Id}, {v.Bits}]"))).AppendLine("]);");

            string text = js.ToString();
            string hash = Hash(formulas.Scripts.Select(s => s.Name + "\n" + s.Text).Concat(new[] { text }));
            string folder = Path.Combine(root, hash);
            Directory.CreateDirectory(folder);
            foreach (var s in formulas.Scripts) File.WriteAllText(Path.Combine(folder, s.Name), s.Text, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(folder, ScriptFile), text, new UTF8Encoding(false));
            foreach (var a in allocations) a.Source = a.Source.Replace(ScriptPrefix + placeholder, ScriptPrefix + hash);
            return folder;
        }

        private static void Append(StringBuilder js, string body, FormulaContext context)
        {
            js.Append("{ screen: ").Append(NCalcToJs.JsString(context.Screen)).Append(", repeat: [").Append(string.Join(", ", context.Repeat)).Append("], vars: {");
            foreach (var v in context.Variables)
            {
                js.Append(NCalcToJs.JsString(v.Key.ToLowerInvariant())).Append(": ");
                if (v.Value.Body.Length > 0) Append(js, v.Value.Body, v.Value.Context);
                else js.Append(v.Value.Value == null ? "null" : v.Value.Value is string || v.Value.Value is double || v.Value.Value is bool ? Literal(v.Value.Value)
                    : NCalcToJs.JsString(Convert.ToString(v.Value.Value, CultureInfo.InvariantCulture) ?? ""));
                js.Append(", ");
            }
            js.Append("}, formula: function () {\n").Append(body).Append("\n} }");
        }

        private static string ScriptKind(CarriedValue v) => v.Kind switch
        {
            CarryKind.Flag => "flag",
            CarryKind.Choice => "choice",
            CarryKind.Color => "color",
            CarryKind.Text => "text",
            CarryKind.Size => "size",
            CarryKind.Source => "source",
            CarryKind.LongText => v.OnStringChannel || v.Part >= 0 ? "string" : "text",
            _ => "number",
        };

        private static string Hash(IEnumerable<string> texts)
        {
            using var sha = SHA256.Create();
            var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n\0\n", texts)));
            return string.Concat(bytes.Take(8).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }
    }
}
