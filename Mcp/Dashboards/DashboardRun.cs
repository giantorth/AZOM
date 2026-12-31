using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Jint;
using Jint.Native;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Azom.Mcp
{
    /// <summary>
    /// Runs what drives a dashboard's elements on given channel values and puts the results in
    /// the elements, for a preview. With the JavaScript engine SimHub ships, so only call it
    /// where its absence is caught. Not every difference to the screen's engine shows here.
    /// </summary>
    internal static class DashboardRun
    {
        private const int MaxShown = 60;
        private static readonly TimeSpan s_each = TimeSpan.FromMilliseconds(250), s_all = TimeSpan.FromSeconds(5);

        private const string Telemetry = @"(function(values, asked) { return { get: function(name) {
            if (!Object.prototype.hasOwnProperty.call(values, name)) { asked[name] = 1; return { value: 0 }; }
            return { value: values[name] }; } }; })";

        internal sealed class Result
        {
            public readonly List<string> Failing = new List<string>();
            /// <summary>Channels that were read and had no value given.</summary>
            public readonly List<string> Empty = new List<string>();
            public readonly List<string> Shows = new List<string>();
        }

        /// <summary>Changes <paramref name="doc"/>.</summary>
        internal static Result Run(DashboardDocument doc, JObject given)
        {
            var values = Values(doc, given);
            var result = new Result();
            var engine = new Engine(o =>
            {
                o.TimeoutInterval(s_each).LimitRecursion(100).RegexTimeoutInterval(s_each);
                o.Constraints.MaxArraySize = 100_000;
            });
            var asked = engine.Evaluate("({})");
            // Channels without a value read as empty, by their type.
            var none = new JObject();
            foreach (var url in doc.Channels.Where(c => !values.ContainsKey(c)))
            {
                string type = DashboardChannels.Find(url)?.Type ?? "";
                none[url] = type == "string" ? "" : type == "bool" ? (JToken)false : 0;
                result.Empty.Add(url);
            }
            var both = new JObject(none.Properties().Concat(values.Properties()));
            var telemetry = engine.Invoke(engine.Evaluate(Telemetry), engine.Evaluate("(" + Literal(both) + ")"), asked);

            var clock = Stopwatch.StartNew();
            foreach (var node in DashboardDocument.Tree(doc.Root).ToList())
            {
                if (!(node["binding"] is JObject bindings)) continue;
                string type = DashboardElements.TypeOf(node);
                foreach (var b in bindings.Properties())
                {
                    var steps = DashboardBinding.Steps(b.Value).Where(s => s.Trim().Length > 0).ToList();
                    if (steps.Count == 0) continue;
                    string where = $"[{DashboardDocument.Id(node)}] \"{(string?)node["name"]}\" {DashboardDocument.NameOf(type, b.Name)}";
                    if (clock.Elapsed > s_all)
                    {
                        result.Failing.Add($"{where} and what comes after it wasn't run: the formulas before it took too long");
                        return result;
                    }
                    string? wrong = steps.Select(DashboardBinding.Problem).FirstOrDefault(p => p != null);
                    object? value = null;
                    if (wrong == null)
                        try { value = Evaluate(engine, telemetry, steps); }
                        catch (Exception ex) when (!(ex is TypeLoadException || ex is MissingMemberException)) { wrong = "fails: " + ex.Message; }
                    wrong ??= Put(node, type, b.Name, value);
                    if (wrong != null) result.Failing.Add($"{where} {wrong}");
                    else if (result.Shows.Count < MaxShown) result.Shows.Add($"{where}: {Short(value)}");
                }
            }
            foreach (var name in (JObject.Parse(Json(engine, asked))).Properties().Select(p => p.Name)) result.Empty.Add(name);
            return result;
        }

        private static JObject Values(DashboardDocument doc, JObject given)
        {
            var channels = doc.Channels.ToList();
            var values = new JObject();
            foreach (var p in given.Properties())
            {
                string? url = channels.FirstOrDefault(c => c == p.Name) ?? channels.FirstOrDefault(c => c == DashboardChannels.Game + p.Name)
                    ?? channels.FirstOrDefault(c => c.EndsWith("/" + p.Name, StringComparison.Ordinal));
                // One that is put together in a formula isn't in the list.
                if (url == null && DashboardChannels.Find(p.Name) != null) url = p.Name;
                if (url == null) throw new McpToolException($"The dashboard doesn't read '{p.Name}'. It reads: {string.Join(", ", channels)}.");
                if (p.Value.Type != JTokenType.Integer && p.Value.Type != JTokenType.Float && p.Value.Type != JTokenType.String && p.Value.Type != JTokenType.Boolean)
                    throw new McpToolException($"{p.Name} needs a number, a text, true or false.");
                values[url] = p.Value;
            }
            return values;
        }

        /// <summary>Twice: the first run of a formula often only fills its _data.</summary>
        private static object? Evaluate(Engine engine, JsValue telemetry, List<string> steps)
        {
            var run = steps.Select(s => engine.Evaluate("(function(Telemetry, _result, _data) { return " + s + "\n})")).ToList();
            var data = engine.Evaluate("({})");
            JsValue value = JsValue.Undefined;
            for (int i = 0; i < 2; i++)
            {
                value = JsValue.Undefined;
                foreach (var f in run) value = engine.Invoke(f, telemetry, value, data);
            }
            if (value.IsObject()) return JToken.Parse(Json(engine, value));
            return value.IsUndefined() ? null : value.ToObject();
        }

        private static string Json(Engine engine, JsValue value) => engine.Invoke(engine.Evaluate("(function(v) { return JSON.stringify(v) || 'null'; })"), value).ToString();

        // JSON is JavaScript except for these two in a text.
        private static string Literal(JObject o) => o.ToString(Formatting.None).Replace("\u2028", "\\u2028").Replace("\u2029", "\\u2029");

        /// <summary>Store a result where it belongs. Returns what is wrong with it.</summary>
        private static string? Put(JObject node, string type, string path, object? value)
        {
            if (value == null) return "gives nothing, so the fixed value stays";
            if (value is double n && (double.IsNaN(n) || double.IsInfinity(n))) return $"gives {Short(value)}";
            var like = DashboardElements.Default(type);
            var now = DashboardDocument.Leaf(node, like, path);
            // A property AZOM doesn't know: nothing to judge it by.
            if (now == null) return null;
            try
            {
                DashboardDocument.Put(node, like, path, Fitting(path, now, value));
                return null;
            }
            catch (McpToolException ex) { return $"gives {Short(value)}, but {ex.Message}"; }
        }

        private static JToken Fitting(string path, JToken now, object value)
        {
            if (DashboardElements.IsColor(now))
                // Names like red are colours to the screen too.
                return value is string s && s.Length > 0 && s != "transparent" && s.All(char.IsLetter) ? new JObject { ["color"] = s, ["type"] = "SOLID" }
                    : DashboardElements.Read(path, now, Token(value));
            switch (now.Type)
            {
                case JTokenType.Boolean:
                    return DashboardElements.Read(path, now, value is double d && (d == 0 || d == 1) ? d == 1 : Token(value));
                case JTokenType.Integer:
                case JTokenType.Float:
                    return DashboardElements.Read(path, now, value is bool b ? (b ? 1 : 0)
                        : value is string t && double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed : Token(value));
                default:
                    return DashboardElements.Read(path, now, value is JToken ? Token(value) : Text(value));
            }
        }

        private static JToken Token(object value) => value as JToken ?? JToken.FromObject(value);

        private static string Text(object value) => value is bool b ? (b ? "true" : "false") : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

        private static string Short(object? value)
        {
            string s = value is string t ? $"\"{t}\"" : value is JToken j ? j.ToString(Formatting.None) : value == null ? "nothing" : Text(value);
            return s.Length > 60 ? s.Substring(0, 60) + "…" : s;
        }
    }
}
