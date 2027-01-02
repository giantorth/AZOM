using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Azom.Diagnostics;
using Jint;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Interop;
using Newtonsoft.Json.Linq;

namespace Azom.UI.DjsonImport
{
    /// <summary>SimHub's properties as the converter sees them. In the plugin they come from
    /// the running SimHub; the command line tool reads them from a file.</summary>
    public interface IPropertySource
    {
        /// <summary>The value now, or null.</summary>
        object? Get(string name);
        /// <summary>Whether anything publishes properties under this first segment. False
        /// means the plugin isn't installed, so its properties stay null.</summary>
        bool HasPrefix(string prefix);
    }

    /// <summary>A dashboard variable as the formulas of one widget see it.</summary>
    public sealed class FormulaVariable
    {
        /// <summary>JavaScript, or empty when it has a fixed value.</summary>
        public string Body { get; set; } = "";
        public object? Value { get; set; }
        /// <summary>Where it was set, which its formula refers to.</summary>
        public FormulaContext Context { get; set; } = FormulaContext.None;
        /// <summary>Settings a fixed value depends on.</summary>
        public HashSet<string> Settings { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal bool Busy { get; set; }
        internal string Key => Body.Length == 0 ? "=" + Convert.ToString(Value, CultureInfo.InvariantCulture) : Body + "@" + Context.Key;
    }

    /// <summary>Where in the dashboard a formula sits: what <c>repeatindex()</c>,
    /// <c>activescreenname()</c> and the dashboard's variables are there.</summary>
    public sealed class FormulaContext
    {
        private static readonly IReadOnlyDictionary<string, FormulaVariable> s_none = new Dictionary<string, FormulaVariable>();
        public static readonly FormulaContext None = new FormulaContext(Array.Empty<int>(), "", s_none);

        /// <summary>1-based, outermost first.</summary>
        public IReadOnlyList<int> Repeat { get; }
        public string Screen { get; }
        /// <summary>By name, without <c>variable.</c></summary>
        public IReadOnlyDictionary<string, FormulaVariable> Variables { get; }

        public FormulaContext(IReadOnlyList<int> repeat, string screen, IReadOnlyDictionary<string, FormulaVariable> variables)
        {
            Repeat = repeat;
            Screen = screen;
            Variables = variables;
        }

        public FormulaContext InRepeat(int index) => new FormulaContext(Repeat.Concat(new[] { index }).ToArray(), Screen, Variables);
        public FormulaContext OnScreen(string name) => new FormulaContext(Repeat, name, Variables);

        private string? _key;
        public string Key => _key ??= Screen + "|" + string.Join(",", Repeat)
            + string.Concat(Variables.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase).Select(v => "|" + v.Key.ToLowerInvariant() + v.Value.Key));
    }

    /// <summary>What a formula gave at convert time.</summary>
    public sealed class FormulaValue
    {
        /// <summary>It ran. The value can still be null.</summary>
        public bool Ok { get; set; }
        /// <summary>It can't give anything else later: it read only settings, and time
        /// doesn't change it.</summary>
        public bool Constant { get; set; }
        /// <summary>double, string, bool, TimeSpan, DateTime or null.</summary>
        public object? Value { get; set; }
        public string Error { get; set; } = "";
        /// <summary>The settings it read.</summary>
        public HashSet<string> Settings { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>The live properties it read.</summary>
        public HashSet<string> Live { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>What a formula gave on made-up values.</summary>
    public sealed class FormulaSamples
    {
        public int Runs { get; set; }
        /// <summary>Different results, without null.</summary>
        public HashSet<object> Values { get; } = new HashSet<object>();
        public bool Nothing { get; set; }
        /// <summary>The run that gave the last new one.</summary>
        public int LastNew { get; set; }
        public HashSet<string> Reads { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>No new result in the second half of the runs.</summary>
        public bool Settled => Runs > 30 && LastNew < 30;
    }

    /// <summary>
    /// Runs a dashboard's JavaScript formulas at convert time, with the dashboard's own helper
    /// scripts, to tell what is fixed by the user's settings from what changes while driving.
    /// A run is deterministic, so a formula whose executed path read only settings always gives
    /// that value. With the JavaScript engine SimHub ships: only create it where its absence is
    /// caught.
    /// </summary>
    public sealed class DashboardFormulas
    {
        private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(2);
        // Any two of these differ in every field a clock or a cache looks at.
        // Steps of the clock between runs. Only ever on, and by more than any helper caches for,
        // so a cache never answers in place of a property; uneven, so blinking is seen.
        private static readonly TimeSpan[] s_steps =
        {
            new TimeSpan(0, 7, 0, 1, 0), new TimeSpan(0, 5, 13, 0, 137), new TimeSpan(1, 3, 30, 1, 500), new TimeSpan(0, 9, 41, 2, 263),
        };

        private readonly Engine _engine;
        private readonly IPropertySource _properties;
        private readonly PluginSettings _settings;
        private readonly Dictionary<string, object?> _fixed = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, FormulaValue> _cache = new Dictionary<string, FormulaValue>(StringComparer.Ordinal);

        private FormulaValue _run = new FormulaValue();
        private FormulaContext _context = FormulaContext.None;
        private bool _volatile;
        private DateTime _now = new DateTime(2024, 3, 9, 14, 26, 11, DateTimeKind.Utc);
        private int _steps;

        private void Advance() => _now += s_steps[_steps++ % s_steps.Length];
        // Set while sampling: gives a live property's value instead of SimHub.
        private Func<string, object?>? _sample;
        private readonly Dictionary<string, (bool Repeat, bool Screen)> _asks = new Dictionary<string, (bool, bool)>(StringComparer.Ordinal);
        private readonly Dictionary<string, FormulaSamples> _samples = new Dictionary<string, FormulaSamples>(StringComparer.Ordinal);

        /// <summary>The helper scripts in load order: file name and text.</summary>
        public IReadOnlyList<(string Name, string Text)> Scripts { get; }
        public List<string> Problems { get; } = new List<string>();

        /// <summary><c>variable.*</c> and <c>Settings.*</c> values that don't change, for the
        /// engine that runs the formulas later.</summary>
        public IReadOnlyDictionary<string, object?> Fixed => _fixed;

        public DashboardFormulas(string sourceDir, string? simHubRoot, IPropertySource properties, JObject dashboard)
        {
            _properties = properties;
            _settings = new PluginSettings(simHubRoot);
            _engine = new Engine(o =>
            {
                o.TimeoutInterval(s_limit).LimitRecursion(200).RegexTimeoutInterval(s_limit);
                o.CatchClrExceptions();
            });
            DefineFunctions();

            if (simHubRoot != null) Run(Read(Path.Combine(simHubRoot, "JavascriptExtensions")));
            var scripts = Read(Path.Combine(sourceDir, "JavascriptExtensions"));
            foreach (var script in scripts) Index(script);
            Scripts = scripts.Select(script => (script.Name, FollowVariables(script, scripts))).ToList();
            Run(Scripts);

            ReadSettings(dashboard["SettingsBuilder"]?["Settings"], "");
            Root = Scope(dashboard, null, FormulaContext.None);
        }

        /// <summary>The context of the dashboard itself.</summary>
        public FormulaContext Root { get; }

        /// <summary>The variables inside a dashboard or widget file. The widget item's own go
        /// first, then the surrounding dashboard's where the file lets them, then the file's.</summary>
        public FormulaContext Scope(JObject dashboard, JObject? widget, FormulaContext outer)
        {
            var all = new Dictionary<string, FormulaVariable>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in outer.Variables) all[v.Key] = v.Value;
            var inside = new FormulaContext(outer.Repeat, outer.Screen, all);
            if (widget != null) ReadSettings(dashboard["SettingsBuilder"]?["Settings"], "");

            var own = Variables(widget, outer);
            foreach (var v in Variables(dashboard, inside))
                if (!own.ContainsKey(v.Key) && !(v.Value.FromParent && outer.Variables.ContainsKey(v.Key))) all[v.Key] = v.Value.Variable;
            foreach (var v in own) all[v.Key] = v.Value.Variable;

            foreach (var v in all.Values.Where(v => v.Body.Length > 0).ToList())
            {
                var now = Evaluate(v.Body, v.Context);
                if (!now.Ok || !now.Constant) continue;
                v.Body = "";
                v.Value = now.Value;
                v.Settings.UnionWith(now.Settings);
            }
            return inside;
        }

        private static Dictionary<string, (FormulaVariable Variable, bool FromParent)> Variables(JObject? holder, FormulaContext context)
        {
            var all = new Dictionary<string, (FormulaVariable, bool)>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in DjsonReader.Items(DjsonReader.Obj(holder, "Variables")?["DashboardVariables"]))
            {
                string name = DjsonReader.Str(v, "VariableName");
                var formula = DjsonReader.Obj(v, "ValueExpression");
                string body = Body(formula), text = DjsonReader.Str(formula, "Expression").Trim();
                object? value = null;
                if (body.Length == 0)
                {
                    var literal = s_literal.Match(text);
                    if (literal.Success) value = literal.Groups[1].Value;
                    else if (text == "true" || text == "false") value = text == "true";
                    else if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) value = d;
                    else if (text.Length > 0) continue;
                }
                if (name.Length > 0) all[name] = (new FormulaVariable { Body = body, Value = value, Context = context }, DjsonReader.Bool(v, "OverrideWithParentDashboardVariableWhenAvailable", true));
            }
            return all;
        }

        private List<(string Name, string Text)> Read(string directory)
        {
            var all = new List<(string, string)>();
            if (!Directory.Exists(directory)) return all;
            foreach (var file in Directory.GetFiles(directory, "*.js").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                try { all.Add((Path.GetFileName(file), File.ReadAllText(file))); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Problems.Add($"script '{Path.GetFileName(file)}': {ex.Message}"); }
            }
            return all;
        }

        private void Run(IEnumerable<(string Name, string Text)> scripts)
        {
            foreach (var (name, text) in scripts)
            {
                try
                {
                    Advance();
                    _engine.Execute(text);
                }
                catch (Exception ex) when (!(ex is TypeLoadException || ex is MissingMemberException))
                {
                    Problems.Add($"script '{name}': {ex.Message}");
                }
            }
        }

        /// <summary>SimHub loads the scripts anew for each widget, so a global set from a
        /// dashboard variable (<c>let wide = $prop('variable.wide')</c>) is the widget's own.
        /// Here one engine runs them all: such a global looks its variable up each time,
        /// unless it holds an object, which has a state to keep.</summary>
        private string FollowVariables((string Name, string Text) script, List<(string Name, string Text)> all)
        {
            string text = script.Text;
            if (!_parsed.TryGetValue(script.Name, out var body)) return text;
            var result = new StringBuilder();
            int from = 0;
            foreach (var statement in body)
            {
                if (!(statement is Acornima.Ast.VariableDeclaration v)) continue;
                var follows = v.Declarations.Select(d => Follows(d, text, all)).ToList();
                if (!follows.Contains(true)) continue;

                result.Append(text, from, v.Range.Start - from);
                for (int i = 0; i < follows.Count; i++)
                {
                    var d = v.Declarations[i];
                    if (!follows[i]) { result.Append(v.Kind.ToString().ToLowerInvariant()).Append(' ').Append(Text(text, d)).Append(';'); continue; }
                    string name = NCalcToJs.JsString(((Acornima.Ast.Identifier)d.Id).Name);
                    result.Append("(function (get) { var v = get(), fixed = v !== null && typeof v === 'object' || typeof v === 'function'; Object.defineProperty(globalThis, ")
                        .Append(name).Append(", fixed ? { value: v, writable: true, configurable: true } : { configurable: true, get: get, set: function (v) { Object.defineProperty(globalThis, ")
                        .Append(name).Append(", { value: v, writable: true }); } }); })(function () { return (").Append(Text(text, d.Init!)).Append("); });");
                }
                from = v.Range.End;
            }
            return result.Append(text, from, text.Length - from).ToString();
        }

        private bool Follows(Acornima.Ast.VariableDeclarator d, string text, List<(string Name, string Text)> all)
        {
            if (!(d.Id is Acornima.Ast.Identifier id) || d.Init == null) return false;
            if (Reachable(Text(text, d.Init)).IndexOf("variable.", StringComparison.OrdinalIgnoreCase) < 0) return false;
            string name = Regex.Escape(id.Name);
            var set = new Regex(@"(?<![\w$.])" + name + @"\s*(?:=(?![=>])|\+\+|--|(?:[-+*/%&|^?]|\*\*|&&|\|\||\?\?|<<|>>>?)=)|(?:\+\+|--)\s*" + name + @"(?![\w$])", RegexOptions.CultureInvariant);
            return all.Sum(s => set.Matches(s.Text).Count) == 1;
        }

        private static string Text(string script, Acornima.Ast.Node n) => script.Substring(n.Range.Start, n.Range.End - n.Range.Start);

        /// <summary>The dashboard's own options, <c>Settings.*</c>, at their defaults: SimHub
        /// keeps the user's choice per display it shows the dashboard on.</summary>
        private void ReadSettings(JToken? entries, string prefix)
        {
            foreach (var e in DjsonReader.Items(entries))
            {
                if (DjsonReader.Has(e, "Settings"))
                {
                    ReadSettings(e["Settings"], prefix + DjsonReader.Str(e, "ChildSettingsPrefix"));
                    continue;
                }
                string name = DjsonReader.Str(e, "PropertyName");
                if (name.Length == 0 || !((e["DefaultValue"] ?? e["Value"]) is JValue value)) continue;
                name = "Settings." + prefix + name;
                _fixed[name] = Plain(value);
                foreach (var option in DjsonReader.Items(e["Options"]))
                {
                    if (DjsonReader.Str(option, "Key") != (string?)value) continue;
                    _fixed[name + ".Key"] = (string?)value;
                    _fixed[name + ".Label"] = DjsonReader.Str(option, "Label");
                    for (int i = 1; i <= 3; i++)
                        if (option["Value" + i] is JValue linked) _fixed[name + ".LinkedValue" + i] = Plain(linked);
                }
            }
        }

        private static object? Plain(JValue v) => v.Type switch
        {
            JTokenType.Integer => (double)v,
            JTokenType.Float => (double)v,
            JTokenType.Boolean => (bool)v,
            JTokenType.Null => null,
            _ => (string?)v,
        };

        // ===== Running =====

        /// <summary>Run a <c>Formula</c> object. Not Ok for NCalc.</summary>
        public FormulaValue Evaluate(JObject? formula, FormulaContext context)
        {
            string body = Body(formula);
            return body.Length == 0 ? new FormulaValue { Error = "not JavaScript" } : Evaluate(body, context);
        }

        /// <summary>The JavaScript of a formula as one function body, or empty when it is NCalc.</summary>
        public static string Body(JObject? formula)
        {
            string text = DjsonReader.Str(formula, "Expression").Trim();
            if (text.Length == 0) return "";
            if (text.StartsWith("js:", StringComparison.OrdinalIgnoreCase)) text = text.Substring(3);
            else if (DjsonReader.Int(formula, "Interpreter") != 1) return "";
            string before = DjsonReader.Str(formula, "PreExpression").Trim();
            return before.Length == 0 ? text : before + "\n" + text;
        }

        public FormulaValue Evaluate(string body, FormulaContext context)
        {
            context = Needed(body, context);
            string key = context.Key + "\n" + body;
            if (_cache.TryGetValue(key, out var known)) return known;

            var result = new FormulaValue();
            var values = new object?[s_steps.Length];
            var outer = (_run, _context, _volatile);
            // A formula in a formula, as a variable is, adds what it read to the outer one below.
            _run = result;
            _context = context;
            _volatile = false;
            try
            {
                var f = _engine.Evaluate("(function(){\n" + body + "\n})");
                for (int i = 0; i < values.Length; i++)
                {
                    Advance();
                    _engine.SetValue("root", _engine.Evaluate("[]"));
                    values[i] = Clr(_engine.Invoke(f));
                }
                result.Ok = true;
                result.Value = values[values.Length - 1];
                result.Constant = !_volatile && result.Live.Count == 0 && values.All(v => Equals(v, values[0]));
            }
            catch (Exception ex) when (!(ex is TypeLoadException || ex is MissingMemberException))
            {
                result.Error = ex.Message;
            }
            finally
            {
                (_run, _context, _volatile) = outer;
            }
            _run.Live.UnionWith(result.Live);
            _run.Settings.UnionWith(result.Settings);
            _cache[key] = result;
            return result;
        }

        private static object? Clr(JsValue v)
        {
            if (v.IsNull() || v.IsUndefined()) return null;
            if (v.IsBoolean()) return v.AsBoolean();
            if (v.IsNumber()) { double d = v.AsNumber(); return double.IsNaN(d) || double.IsInfinity(d) ? null : (object)d; }
            if (v.IsString()) return v.AsString();
            object? o = v.ToObject();
            return o is TimeSpan || o is DateTime ? o : o is Enum e ? Convert.ToDouble(e, CultureInfo.InvariantCulture) : v.ToString();
        }

        private object? Property(string name)
        {
            if (_fixed.TryGetValue(name, out var value)) { _run.Settings.Add(name); return value; }
            if (name.StartsWith("variable.", StringComparison.OrdinalIgnoreCase))
            {
                if (_context.Variables.TryGetValue(name.Substring(9), out var v)) return Variable(v);
                return null;
            }
            if (name.StartsWith("Settings.", StringComparison.OrdinalIgnoreCase)) return null;

            int dot = name.IndexOf('.');
            if (dot > 0 && !_properties.HasPrefix(name.Substring(0, dot))) return null;
            if (_settings.Has(name, _properties.Get(name))) { _run.Settings.Add(name); return _properties.Get(name); }
            _run.Live.Add(name);
            return _sample != null ? _sample(name) : _properties.Get(name);
        }

        private object? Variable(FormulaVariable v)
        {
            _run.Settings.UnionWith(v.Settings);
            if (v.Body.Length == 0) return v.Value;
            if (v.Busy) return null;
            v.Busy = true;
            var (context, root) = (_context, _engine.GetValue("root"));
            try
            {
                if (_sample == null)
                {
                    var now = Evaluate(v.Body, v.Context);
                    _run.Live.UnionWith(now.Live);
                    _run.Settings.UnionWith(now.Settings);
                    if (!now.Constant) _volatile = true;
                    return now.Value;
                }
                _context = v.Context;
                return Clr(_engine.Invoke(_engine.Evaluate("(function(){\n" + v.Body + "\n})")));
            }
            catch (JavaScriptException) { return null; }
            finally
            {
                v.Busy = false;
                _context = context;
                _engine.SetValue("root", root);
            }
        }

        /// <summary>Whether a property is a text now.</summary>
        internal bool IsText(string property) => _properties.Get(property) is string s && s.Length > 0 && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

        /// <summary>The part of a place the formula can ask for.</summary>
        public FormulaContext Needed(string body, FormulaContext context)
        {
            if (!_asks.TryGetValue(body, out var asks))
            {
                string all = Reachable(body);
                _asks[body] = asks = (all.IndexOf("repeatindex", StringComparison.Ordinal) >= 0, all.IndexOf("activescreenname", StringComparison.Ordinal) >= 0);
            }
            if (_needed.TryGetValue((body, context), out var known)) return known;
            var variables = new Dictionary<string, FormulaVariable>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in s_variable.Matches(Reachable(body)))
            {
                if (!context.Variables.TryGetValue(m.Groups[1].Value, out var v) || v.Busy) continue;
                v.Busy = true;
                variables[m.Groups[1].Value] = v.Body.Length == 0 ? v : new FormulaVariable { Body = v.Body, Context = Needed(v.Body, v.Context) };
                v.Busy = false;
            }
            return _needed[(body, context)] = new FormulaContext(asks.Repeat ? context.Repeat : Array.Empty<int>(), asks.Screen ? context.Screen : "", variables);
        }

        private readonly Dictionary<(string, FormulaContext), FormulaContext> _needed = new Dictionary<(string, FormulaContext), FormulaContext>();
        private static readonly Regex s_variable = new Regex(@"variable\.([\w-]+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        // ===== Trying out =====

        private const int SampleRuns = 60;
        private static readonly object?[] s_numbers = { 0.0, 1.0, 2.0, 3.0, -1.0, 5.0, 17.3, 64.0, 100.0, 250.0, 5400.0 };
        private static readonly Regex s_compared = new Regex(@"(?:case\s*|[=!]==?\s*)(?:""([^""\\]{1,40})""|'([^'\\]{1,40})')", RegexOptions.CultureInvariant);

        /// <summary>
        /// Run a formula on made-up values for the live properties it reads, to see what it can
        /// give. The values are the same every time, and shaped like the current one where there
        /// is one.
        /// </summary>
        public FormulaSamples Sample(string body, FormulaContext context)
        {
            context = Needed(body, context);
            string key = context.Key + "\n" + body;
            if (_samples.TryGetValue(key, out var known)) return known;

            var result = new FormulaSamples();
            var random = new Random(1);
            var texts = s_compared.Matches(Reachable(body)).Cast<Match>().Select(m => m.Groups[1].Value + m.Groups[2].Value).Distinct().Take(40).ToArray();
            var outer = (_run, _context, _volatile, _sample);
            var run = new FormulaValue();
            try
            {
                var f = _engine.Evaluate("(function(){\n" + body + "\n})");
                for (int i = 0; i < SampleRuns; i++)
                {
                    var given = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    int turn = i;
                    _sample = name =>
                    {
                        if (given.TryGetValue(name, out var v)) return v;
                        // The first runs keep to the current values, so rare paths don't hide the usual one.
                        var now = _properties.Get(name);
                        return given[name] = turn == 0 || (turn < 10 && random.Next(2) == 0) ? now : MadeUp(now, texts, random);
                    };
                    _run = run;
                    _context = context;
                    Advance();
                    try
                    {
                        _engine.SetValue("root", _engine.Evaluate("[]"));
                        var value = Clr(_engine.Invoke(f));
                        result.Runs++;
                        if (value == null) result.Nothing = true;
                        else if (!result.Values.Contains(value))
                        {
                            result.Values.Add(value);
                            result.LastNew = i;
                        }
                    }
                    catch (Exception ex) when (ex is JintException || ex is TimeoutException || ex is InvalidCastException || ex is FormatException || ex is OverflowException) { }
                }
            }
            catch (Exception ex) when (ex is JintException) { }
            finally
            {
                (_run, _context, _volatile, _sample) = outer;
            }
            result.Reads.UnionWith(run.Live);
            return _samples[key] = result;
        }

        private object? MadeUp(object? now, string[] texts, Random random)
        {
            object? Number() => s_numbers[random.Next(s_numbers.Length)];
            string Word() => texts.Length > 0 && random.Next(4) != 0 ? texts[random.Next(texts.Length)] : "Abcdefghijkl";
            object? Text()
            {
                // Some hold a list, some their own quotes.
                string s = random.Next(3) == 0 ? string.Join(",", Enumerable.Range(0, 8).Select(_ => Word())) : Word();
                return now is string t && t.StartsWith("\"", StringComparison.Ordinal) ? "\"" + s + "\"" : s;
            }
            switch (now)
            {
                case bool _: return random.Next(2) == 0;
                case double _: return Number();
                case TimeSpan _: return TimeSpan.FromSeconds(random.Next(3) * 41.728);
                case DateTime d: return d.AddHours(random.Next(100));
                case string _: return Text();
            }
            object? one = random.Next(6) switch { 0 => null, 1 => true, 2 => Text(), 3 => TimeSpan.FromSeconds(83.456), _ => Number() };
            // Lists of opponents and the like come as arrays.
            return random.Next(4) == 0 ? Enumerable.Repeat(one, 64).ToArray() : one;
        }

        /// <summary>What the carrier makes of a text: whether 4 characters or a number hold it.</summary>
        public bool FitsShortText(string text)
        {
            if (!_carryLoaded) { _engine.Execute(DashboardCarrier.Script); _carryLoaded = true; }
            return text.Trim().Length <= 4 || _engine.Invoke(_engine.Evaluate("azom.encodeText"), text).AsNumber() > 0;
        }

        private bool _carryLoaded;

        /// <summary>The text of every function a formula can reach, to look for literals in.</summary>
        public string Reachable(string body)
        {
            if (_reachable.TryGetValue(body, out var known)) return known;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var all = new StringBuilder(body);
            var open = new Queue<string>();
            open.Enqueue(body);
            while (open.Count > 0 && all.Length < 2_000_000)
                foreach (Match m in s_name.Matches(open.Dequeue()))
                    if (_declared.TryGetValue(m.Value, out var text) && seen.Add(m.Value))
                    {
                        all.Append('\n').Append(text);
                        open.Enqueue(text);
                    }
            return _reachable[body] = all.ToString();
        }

        private readonly Dictionary<string, string> _reachable = new Dictionary<string, string>(StringComparer.Ordinal);
        /// <summary>The source of what the helper scripts declare, by name. The engine doesn't
        /// give a function's own text.</summary>
        private readonly Dictionary<string, string> _declared = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<Acornima.Ast.Statement>> _parsed = new Dictionary<string, List<Acornima.Ast.Statement>>(StringComparer.Ordinal);

        private void Index((string Name, string Text) script)
        {
            try
            {
                var body = new Acornima.Parser().ParseScript(script.Text).Body.ToList();
                _parsed[script.Name] = body;
                foreach (var statement in body)
                {
                    if (statement is Acornima.Ast.FunctionDeclaration f && f.Id != null) _declared[f.Id.Name] = Text(script.Text, f);
                    else if (statement is Acornima.Ast.VariableDeclaration v)
                        foreach (var d in v.Declarations)
                            if (d.Id is Acornima.Ast.Identifier id) _declared[id.Name] = Text(script.Text, d);
                }
            }
            catch (Acornima.ParseErrorException ex)
            {
                MozaLog.Debug($"[AZOM] DjsonImport: {script.Name} isn't searched for texts: {ex.Message}");
            }
        }

        private static readonly Regex s_literal = new Regex(@"^\s*'([^'\\]*)'\s*$", RegexOptions.CultureInvariant);
        private static readonly Regex s_name = new Regex(@"[A-Za-z_$][\w$]*", RegexOptions.CultureInvariant);

        // ===== What SimHub defines =====

        private void DefineFunctions()
        {
            var shared = new Dictionary<string, object?>(StringComparer.Ordinal);
            _engine.SetValue("$prop", new ClrFunction(_engine, "$prop", (_, a) =>
                JsValue.FromObject(_engine, Property(a.Length == 0 ? "undefined" : a[0].ToString())), 1));
            _engine.SetValue("azomNow", (Func<double>)(() => (_now - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds));
            _engine.SetValue("azomVolatile", (Action)(() => _volatile = true));
            _engine.SetValue("activescreenname", (Func<string>)(() => _context.Screen));
            _engine.SetValue("repeatindex", new ClrFunction(_engine, "repeatindex", (_, a) =>
            {
                int depth = a.Length > 0 && a[0].IsNumber() ? (int)a[0].AsNumber() : 0;
                int at = _context.Repeat.Count - 1 - depth;
                return at >= 0 && at < _context.Repeat.Count ? _context.Repeat[at] : 1;
            }, 0));

            _engine.SetValue("format", new ClrFunction(_engine, "format", (_, a) =>
                Format(a.Length > 0 ? Clr(a[0]) : null, a.Length > 1 ? a[1].ToString() : "", a.Length > 2 && TypeConverter.ToBoolean(a[2])), 3));
            _engine.SetValue("timespantoseconds", new ClrFunction(_engine, "timespantoseconds", (_, a) =>
                a.Length > 0 && a[0].ToObject() is TimeSpan t ? t.TotalSeconds
                : a.Length > 0 && a[0].ToObject() is DateTime d ? d.TimeOfDay.TotalSeconds : JsValue.Null, 1));
            _engine.SetValue("secondstotimespan", new ClrFunction(_engine, "secondstotimespan", (_, a) =>
            {
                double s = a.Length > 0 && a[0].IsNumber() ? a[0].AsNumber() : 0;
                return JsValue.FromObject(_engine, TimeSpan.FromSeconds(double.IsNaN(s) || Math.Abs(s) > 1e9 ? 0 : s));
            }, 1));
            _engine.SetValue("toshorttime", new ClrFunction(_engine, "toshorttime", (_, a) =>
                a.Length > 0 && a[0].ToObject() is TimeSpan t
                    ? ShortTime(t, a.Length > 1 && a[1].IsNumber() ? (int)a[1].AsNumber() : 3, a.Length > 2 && TypeConverter.ToBoolean(a[2]), a.Length > 3 && TypeConverter.ToBoolean(a[3]))
                    : "", 4));
            _engine.SetValue("azomMix", (Func<double, double, double, string, string, string>)Mix);
            _engine.SetValue("setsharedvalue", new ClrFunction(_engine, "setsharedvalue", (_, a) =>
            {
                if (a.Length > 2) shared[a[0] + "\n" + a[1]] = Clr(a[2]);
                return JsValue.Undefined;
            }, 3));
            _engine.SetValue("getsharedvalueordefault", new ClrFunction(_engine, "getsharedvalueordefault", (_, a) =>
                a.Length > 1 && shared.TryGetValue(a[0] + "\n" + a[1], out var v) ? JsValue.FromObject(_engine, v) : a.Length > 2 ? a[2] : JsValue.Null, 3));

            _engine.Execute(@"
                var root = [];
                Date = (function(D){
                    function At(){ return arguments.length ? new D(...arguments) : new D(azomNow()); }
                    At.now = function(){ return azomNow(); }; At.parse = D.parse; At.UTC = D.UTC; At.prototype = D.prototype;
                    return At; })(Date);
                Math.random = function(){ azomVolatile(); return 0.5; };
                var isnull = function(v, r){ return v == null ? (r == null ? true : r) : v; };
                var ucase = function(v){ return v == null ? null : String(v).toUpperCase(); };
                var lcase = function(v){ return v == null ? null : String(v).toLowerCase(); };
                var tcase = function(v){ return String(v).toLowerCase().replace(/(^|[^a-z])[a-z]/g, function(m){ return m.toUpperCase(); }); };
                var replace = function(v, a, b){ return String(v == null ? '' : v).split(String(a)).join(String(b)); };
                var padleft = function(v, n){ return String(v).padStart(n); };
                var left = function(v, a, n){ return String(v).substr(a, n); };
                var right = function(v, a, n){ v = String(v); return v.substring(Math.max(0, v.length - a - n), v.length - a); };
                var blink = function(n, d, on){ if (on) azomVolatile(); return !!on; };
                var rand = function(n){ azomVolatile(); return n / 2; };
                var timesincelastevent = function(){ azomVolatile(); return 1e6; };
                var maptwocolors = function(v, a, b, ca, cb){ return azomMix(v, a, b, ca, cb); };
                var mapthreecolors = function(v, a, m, b, ca, cm, cb){ return v <= a ? azomMix(0, 0, 1, ca, cb) : v >= b ? azomMix(1, 0, 1, ca, cb) : v <= m ? azomMix(v, a, m, ca, cm) : azomMix(v, m, b, cm, cb); };
                var createtwocolorsgradient = function(d, a, pa, b, pb){ return 'gradient|' + a + '@' + pa + '|' + b + '@' + pb; };
                var createthreecolorsgradient = function(d, a, pa, m, pm, b, pb){ return 'gradient|' + a + '@' + pa + '|' + m + '@' + pm + '|' + b + '@' + pb; };
                var getformulainstanceid = function(){ return 'azom'; };
                var getformulavalue = function(k, d){ return d; };
                var setformulavalue = function(k, v){ return v; };
                var triggeraction = function(){ return false; };
                var setcomponentproperty = function(){ return null; };
                var downloadstring = function(){ return null; };
                var downloadstringasync = downloadstring;
                var readtextfile = downloadstring;
                var compareversions = function(a, b){ var x = String(a).split('.'), y = String(b).split('.');
                    for (var i = 0; i < 4; i++) { var d = (+x[i] || 0) - (+y[i] || 0); if (d) return d < 0 ? -1 : 1; } return 0; };
            ");
        }

        /// <summary>The color at <paramref name="value"/> between two; SimHub mixes light, not sRGB.</summary>
        private static string Mix(double value, double from, double to, string start, string end)
        {
            double at = value <= from ? 0 : value >= to ? 1 : Math.Round((value - from) / (to - from), 3);
            var mixed = Light(start).Zip(Light(end), (a, b) => a + (b - a) * at).ToArray();
            var parts = mixed.Select((v, i) => i == 0 ? v : v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055)
                .Select(v => ((int)(v * 255 + 0.5)).ToString("X2", CultureInfo.InvariantCulture)).ToArray();
            return "#" + string.Concat(parts.Skip(parts[0] == "FF" ? 1 : 0));
        }

        private static double[] Light(string color)
        {
            string hex = (BindingTranslator.ColorFrom(color) ?? throw new JavaScriptException("no color: " + color)).Hex.TrimStart('#');
            return Enumerable.Range(0, 4).Select(i => int.Parse(hex.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0)
                .Select((v, i) => i == 0 ? v : v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4)).ToArray();
        }

        internal static string Format(object? value, string format, bool sign)
        {
            string text;
            try { text = string.Format(CultureInfo.InvariantCulture, "{0:" + format + "}", value); }
            catch (FormatException) { text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""; }
            if (!sign) return text;
            if (value is TimeSpan t) return (t < TimeSpan.Zero ? "-" : "+") + text;
            if (value is double d && !text.StartsWith("-", StringComparison.Ordinal) && !text.StartsWith("+", StringComparison.Ordinal))
                return (d >= 0 ? "+" : "-") + text;
            return text;
        }

        private static string ShortTime(TimeSpan t, int decimals, bool sign, bool minutes)
        {
            var a = t.Duration();
            string text = a.TotalHours >= 1 ? a.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
                : a.TotalMinutes >= 1 || minutes ? a.ToString(@"m\:ss", CultureInfo.InvariantCulture) : a.ToString("%s", CultureInfo.InvariantCulture);
            if (decimals > 0) text += "." + a.ToString(new string('f', Math.Min(decimals, 7)), CultureInfo.InvariantCulture);
            return (t < TimeSpan.Zero ? "-" : sign ? "+" : "") + text;
        }
    }

    /// <summary>
    /// Which properties are settings of a SimHub plugin: those named like a key in its settings
    /// files, <c>PluginsData/Common/&lt;plugin&gt;*.json</c>. They change when the user changes them,
    /// not while driving.
    /// </summary>
    internal sealed class PluginSettings
    {
        private readonly string? _directory;
        private readonly Dictionary<string, ILookup<string, string>> _values = new Dictionary<string, ILookup<string, string>>(StringComparer.OrdinalIgnoreCase);

        public PluginSettings(string? simHubRoot)
            => _directory = simHubRoot == null ? null : Path.Combine(simHubRoot, "PluginsData", "Common");

        /// <summary>Whether a property is an option the plugin has stored, and shows the stored
        /// value: one of the same name can also be the state in the car.</summary>
        public bool Has(string property, object? now)
        {
            // Plugin.Name only: deeper ones are data.
            var parts = property.Split('.');
            if (parts.Length != 2 || parts[0] == "DataCorePlugin") return false;
            var stored = Stored(parts[0]);
            int prefix = parts[1].IndexOf('_');
            string name = stored.Contains(parts[1]) || prefix <= 0 ? parts[1] : parts[1].Substring(prefix + 1);
            // An enum is stored as its number or its name.
            return stored[name].Contains(Comparable(now)) || now is Enum e && stored[name].Contains(Comparable(Convert.ToDouble(e, CultureInfo.InvariantCulture)));
        }

        private static string Comparable(object? value)
        {
            if (value is bool b) return b ? "1" : "0";
            string s = (Convert.ToString(value, CultureInfo.InvariantCulture) ?? "").Trim('"').ToLowerInvariant();
            return s == "true" ? "1" : s == "false" ? "0"
                : double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? Math.Round(d, 6).ToString("R", CultureInfo.InvariantCulture) : s;
        }

        private ILookup<string, string> Stored(string plugin)
        {
            if (_values.TryGetValue(plugin, out var known)) return known;
            var values = new List<KeyValuePair<string, string>>();
            try
            {
                if (_directory != null && Directory.Exists(_directory))
                {
                    foreach (var file in Directory.GetFiles(_directory, plugin + "*.json"))
                    {
                        string name = Path.GetFileNameWithoutExtension(file);
                        if (name.Length > plugin.Length && char.IsLetterOrDigit(name[plugin.Length])
                            && !name.Equals(plugin + "Settings", StringComparison.OrdinalIgnoreCase)) continue;
                        var (root, _) = DjsonReader.Load(file);
                        if (root == null) continue;
                        foreach (var p in root.Properties())
                            if (p.Value is JValue v) values.Add(new KeyValuePair<string, string>(p.Name, Comparable(v.Value)));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                MozaLog.Warn($"[AZOM] DjsonImport: settings of {plugin} can't be read: {ex.Message}");
            }
            return _values[plugin] = values.ToLookup(v => v.Key, v => v.Value, StringComparer.OrdinalIgnoreCase);
        }
    }
}
