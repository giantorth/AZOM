using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Azom.UI.DjsonImport;
using Newtonsoft.Json.Linq;

namespace Azom.Mcp
{
    /// <summary>
    /// What drives a property: a channel or a JavaScript expression, then a format.
    /// Studio's evaluator puts each step behind "return " and swallows its errors, so a step
    /// that can't work shows nothing at all: it is refused here instead. Host-free.
    /// </summary>
    internal static class DashboardBinding
    {
        internal const string Raw = "raw";

        private const string Time = "((r=Math.abs(_result),f=(a,b)=>Math.floor(a).toString().padStart(b,'0'),m=-3.4028234e+38,s=_result<0?'-':'')=>isNaN(r)?undefined:_result>m?";

        private static string Cut(int decimals) => "((r=Number(_result),fc=((n,d)=>(([i,p=\"\"])=>`${i}${d?`.${(p+(\"0\".repeat(d))).slice(0,d)}`:\"\"}`)(n.toString().split(\".\"))))=>isNaN(r)?undefined:fc(r, "
            + decimals.ToString(System.Globalization.CultureInfo.InvariantCulture) + "))()";

        /// <summary>Names for the second step.</summary>
        internal static readonly (string Name, string Js)[] Formats =
        {
            (Raw, JsFormatters.ChainIdentity),
            ("0", JsFormatters.ChainDecimals(0)), ("0.0", JsFormatters.ChainDecimals(1)), ("0.00", JsFormatters.ChainDecimals(2)), ("0.000", JsFormatters.ChainDecimals(3)),
            // Studio's own list cuts off where ours rounds.
            ("0 cut", Cut(0)), ("0.0 cut", Cut(1)), ("0.00 cut", Cut(2)),
            ("gear", JsFormatters.ChainGear),
            ("mm:ss.fff", JsFormatters.ChainLapTime),
            ("hh:mm:ss.fff", Time + "`${s}${f(r/3600%12,2)}:${f(r/60%60,2)}:${f(r%60,2)}.${f(r%1*1000,3)}`:'--:--:--.---')()"),
            ("ss.fff", Time + "`${s}${f(parseInt(r),2)}.${f(r%1*1000,3)}`:'--.---')()"),
            ("+0.000", JsFormatters.ChainDelta),
        };

        private static readonly Regex s_get = new Regex(@"Telemetry\s*\.\s*get\s*\(\s*(['""`])(.*?)\1\s*\)", RegexOptions.CultureInvariant | RegexOptions.Singleline);
        private static readonly Regex s_only = new Regex(@"^Telemetry\.get\((['""])([^'""\\]+)\1\)\.value$", RegexOptions.CultureInvariant);
        private static readonly Regex s_statement = new Regex(@"^(var|let|const|if|for|while|switch|return|do|try|throw)\b|^function\s+\w", RegexOptions.CultureInvariant);
        // After the strings are blanked out, so a "?" in a text isn't one.
        private static readonly Regex s_newer = new Regex(@"\?\?|\?\.(?!\d)", RegexOptions.CultureInvariant);

        internal static IEnumerable<string> Channels(string js) => s_get.Matches(js).Cast<Match>().Select(m => m.Groups[2].Value).Distinct();

        internal static IEnumerable<string> Steps(JToken? binding)
            => binding is JObject o && o["methods"] is JArray m ? m.Where(x => x.Type == JTokenType.String).Select(x => (string)x!)
                : binding?.Type == JTokenType.String ? new[] { (string)binding! } : Enumerable.Empty<string>();

        /// <summary>The stored binding as the model writes it: just the channel, or value and format.</summary>
        internal static JToken Show(JToken binding)
        {
            var steps = Steps(binding).ToList();
            if (steps.Count == 0) return binding.DeepClone();
            var only = s_only.Match(steps[0].Trim());
            string value = only.Success ? only.Groups[2].Value : steps[0].Trim();
            if (steps.Count == 1 || steps[1] == JsFormatters.ChainIdentity) return value;
            string format = steps[1];
            foreach (var f in Formats) if (f.Js == format) format = f.Name;
            return new JObject { ["value"] = value, ["format"] = format };
        }

        /// <summary>The binding to store. <paramref name="known"/>: channels the dashboard already
        /// reads, besides AZOM's own. The exception's text follows "text ".</summary>
        internal static JObject Read(JToken given, ICollection<string> known)
        {
            string? value = null, format = null;
            if (given.Type == JTokenType.String) value = (string?)given;
            else if (given is JObject o)
            {
                foreach (var p in o.Properties())
                {
                    if (p.Value.Type != JTokenType.String || (p.Name != "value" && p.Name != "format"))
                        throw new McpToolException("takes value and format, both text");
                    if (p.Name == "value") value = (string?)p.Value;
                    else format = (string?)p.Value;
                }
            }
            value = (value ?? "").Trim();
            if (value.Length == 0) throw new McpToolException("needs a channel or an expression, or {\"value\": …, \"format\": …}");

            if (DashboardChannels.Find(value) != null || known.Contains(value) || Regex.IsMatch(value, @"^v1/[A-Za-z0-9_/&=.]+$"))
                value = $"Telemetry.get(\"{value}\").value";
            Check(value);
            foreach (var url in Channels(value))
            {
                if (DashboardChannels.Find(url) != null || known.Contains(url)) continue;
                var near = DashboardChannels.Near(url).ToList();
                throw new McpToolException($"reads '{url}', which isn't a channel" + (near.Count > 0 ? $"; there is {string.Join(", ", near)}" : "") + ". find_channels searches them");
            }

            string second = JsFormatters.ChainIdentity;
            if (!string.IsNullOrWhiteSpace(format))
            {
                second = Formats.FirstOrDefault(f => f.Name == format!.Trim()).Js ?? format!.Trim();
                if (second.IndexOf("_result", StringComparison.Ordinal) < 0)
                    throw new McpToolException($"has an unknown format '{format}'. There are: {string.Join(", ", Formats.Select(f => f.Name))}; or JavaScript that uses _result");
                Check(second);
            }
            return new JObject { ["methods"] = new JArray(value, second), ["type"] = "METHOD_CHAINING" };
        }

        /// <summary>Why a step can't work on the screen, or null.</summary>
        internal static string? Problem(string js)
        {
            try { Check(js.Trim()); }
            catch (McpToolException ex) { return ex.Message; }
            return null;
        }

        private static void Check(string js)
        {
            if (s_statement.IsMatch(js)) throw new McpToolException("needs an expression: wrap statements as (() => { … return x; })()");
            if (js.StartsWith("//", StringComparison.Ordinal) || js.StartsWith("/*", StringComparison.Ordinal))
                throw new McpToolException("can't begin with a comment: put it inside the function");
            string bare = Bare(js, out string? open);
            if (open != null) throw new McpToolException(open);
            if (s_newer.IsMatch(bare)) throw new McpToolException("uses ?. or ??, which the screen's JavaScript doesn't know: write a ? b : c");
        }

        /// <summary>The code with strings and comments blanked, and what is left open in it.
        /// A code with a regular expression in it isn't judged.</summary>
        private static string Bare(string js, out string? problem)
        {
            problem = null;
            var text = new System.Text.StringBuilder(js.Length);
            var open = new Stack<char>();
            bool regex = false;
            for (int i = 0; i < js.Length; i++)
            {
                char c = js[i];
                if (c == '/' && i + 1 < js.Length && (js[i + 1] == '/' || js[i + 1] == '*'))
                {
                    int end = js[i + 1] == '/' ? js.IndexOf('\n', i) : js.IndexOf("*/", i + 2, StringComparison.Ordinal) is int e && e >= 0 ? e + 1 : -1;
                    if (end < 0) break;
                    i = end;
                    text.Append(' ');
                }
                else if (c == '/' && text.ToString().TrimEnd() is var before && (before.Length == 0 || "(,=:[!&|?{};".IndexOf(before[before.Length - 1]) >= 0))
                {
                    regex = true;
                    break;
                }
                else if (c == '"' || c == '\'' || c == '`')
                {
                    int j = i + 1;
                    while (j < js.Length && js[j] != c) j += js[j] == '\\' ? 2 : 1;
                    if (j >= js.Length) { problem = $"has a text that isn't closed with {c}"; return text.ToString(); }
                    i = j;
                    text.Append("''");
                }
                else
                {
                    if (c == '(' || c == '[' || c == '{') open.Push(c == '(' ? ')' : c == '[' ? ']' : '}');
                    else if ((c == ')' || c == ']' || c == '}') && (open.Count == 0 || open.Pop() != c)) { problem = $"has a '{c}' too many"; return text.ToString(); }
                    text.Append(c);
                }
            }
            if (!regex && open.Count > 0) problem = $"has a missing '{open.Peek()}'";
            return text.ToString();
        }
    }
}
