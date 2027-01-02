using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Azom.UI.DjsonImport
{
    /// <summary>
    /// Makes one list of items out of the pages a selector switches between. Such pages are
    /// mostly the same boxes with another label, color and value, so an item that several pages
    /// have in common becomes one: what differs and is fixed is looked up by the page number on
    /// the wheel, what differs and is live becomes one formula that picks by page.
    /// </summary>
    internal sealed class PageMerger
    {
        /// <summary>On a merged binding: the value per page, and the page number.</summary>
        internal const string Table = "PageTable", Selector = "PageSelector";
        /// <summary>On an item that only some pages have.</summary>
        internal const string Shown = "PageShown", AtRest = "PageAtRest";

        // What a binding can change, so what may differ between pages.
        private static readonly string[] s_free =
        {
            "Left", "Top", "Width", "Height", "Text", "TextColor", "BackgroundColor", "Opacity", "Visible", "FontSize", "BorderColor", "Value",
        };
        // The editor's own.
        private static readonly HashSet<string> s_ignored = new HashSet<string>(StringComparer.Ordinal)
        {
            "$id", "Name", "Bindings", "Childrens", "WidgetUniqueInstanceId", "NextScreenCommand", "PreviousScreenCommand", "TriggerAction", "IsFreezed", "RenderingSkip", "MinimumRefreshIntervalMS", "RenderImageHeight", "RenderImageWidth",
        };

        private sealed class Slot
        {
            public string Signature = "";
            public readonly SortedDictionary<int, JObject> On = new SortedDictionary<int, JObject>();
        }

        private readonly IReadOnlyList<int> _pages;
        private readonly int _pick;
        private readonly string _wheel, _simHub;
        private readonly DashboardFormulas? _formulas;
        private readonly FormulaContext _context;
        private readonly Func<JObject, JObject> _resolved;

        /// <param name="pages">The pages that can show, by index.</param>
        /// <param name="pick">The one that shows now.</param>
        /// <param name="wheel">The page number as an expression for the wheel.</param>
        /// <param name="simHub">The same as an expression for SimHub, or empty.</param>
        internal PageMerger(IReadOnlyList<int> pages, int pick, string wheel, string simHub, DashboardFormulas? formulas, FormulaContext context, Func<JObject, JObject> resolved)
        {
            _resolved = resolved;
            _pages = pages;
            _pick = pick;
            _wheel = wheel;
            _simHub = simHub;
            _formulas = formulas;
            _context = context;
        }

        /// <param name="items">The items of each page.</param>
        internal List<JObject> Merge(IReadOnlyDictionary<int, List<JObject>> items)
        {
            var slots = new List<Slot>();
            foreach (int page in _pages)
                if (items.TryGetValue(page, out var list)) Add(slots, page, list);
            return slots.Select(Build).ToList();
        }

        /// <summary>Line a page's items up with what is there, in order on both sides, so
        /// nothing changes what it lies on.</summary>
        private void Add(List<Slot> slots, int page, List<JObject> list)
        {
            list = list.Select(_resolved).ToList();
            var signatures = list.Select(Signature).ToList();
            int n = slots.Count, m = list.Count;
            var best = new int[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
                for (int j = m - 1; j >= 0; j--)
                    best[i, j] = slots[i].Signature == signatures[j] ? best[i + 1, j + 1] + 1 : Math.Max(best[i + 1, j], best[i, j + 1]);

            var result = new List<Slot>();
            for (int i = 0, j = 0; i < n || j < m;)
            {
                if (i < n && j < m && slots[i].Signature == signatures[j])
                {
                    slots[i].On[page] = list[j++];
                    result.Add(slots[i++]);
                }
                else if (j >= m || i < n && best[i + 1, j] >= best[i, j + 1]) result.Add(slots[i++]);
                else
                {
                    var slot = new Slot { Signature = signatures[j] };
                    slot.On[page] = list[j++];
                    result.Add(slot);
                }
            }
            slots.Clear();
            slots.AddRange(result);
        }

        /// <summary>Everything about an item that can't be made to differ by page.</summary>
        private string Signature(JObject item)
        {
            var s = new StringBuilder(DjsonReader.ShortTypeName(item));
            bool monospaced = DjsonReader.Bool(item, "UseMonospacedText"), paged = DjsonReader.Obj(DjsonReader.Obj(item, "Bindings"), "InitialScreenIndex") != null;
            foreach (var p in item.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (s_ignored.Contains(p.Name) || paged && p.Name == "InitialScreenIndex") continue;
                if (p.Name == "Variables" && VariableBodies(item) is Dictionary<string, string> names)
                {
                    s.Append('=').Append(string.Join(",", names.Keys));
                    continue;
                }
                if (!monospaced && (p.Name == "CharWidth" || p.Name == "SpecialCharsWidth" || p.Name == "SpecialChars")) continue;
                s.Append('\n').Append(p.Name);
                if (Array.IndexOf(s_free, p.Name) >= 0) continue;
                var value = p.Value;
                if (p.Name == "BorderStyle" && value is JObject border)
                {
                    value = border.DeepClone();
                    ((JObject)value).Remove("BorderColor");
                }
                s.Append('=').Append(value.ToString(Newtonsoft.Json.Formatting.None));
            }
            foreach (var b in (DjsonReader.Obj(item, "Bindings")?.Properties() ?? Enumerable.Empty<JProperty>()).OrderBy(b => b.Name, StringComparer.Ordinal))
                if (!(b.Value is JObject spec) || !Switchable(item, b.Name, spec)) s.Append("\n>").Append(b.Name).Append('=').Append(b.Value.ToString(Newtonsoft.Json.Formatting.None));
            return s.ToString();
        }

        private bool Switchable(JObject item, string target, JObject spec)
            => _simHub.Length > 0 && _formulas != null && Array.IndexOf(s_free, target) >= 0
               && DjsonReader.Str(spec, "TargetPropertyName", target) == target && DjsonReader.Int(spec, "Mode", 2) != 4
               && Static(item, target) != null && DashboardFormulas.Body(DjsonReader.Obj(spec, "Formula")).Length > 0;

        /// <summary>A widget's own variables as JavaScript, or null when they can't be switched.</summary>
        private Dictionary<string, string>? VariableBodies(JObject item)
        {
            if (_simHub.Length == 0 || _formulas == null) return null;
            var all = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var v in DjsonReader.Items(DjsonReader.Obj(item, "Variables")?["DashboardVariables"]))
            {
                string body = DashboardFormulas.Body(DjsonReader.Obj(v, "ValueExpression")), name = DjsonReader.Str(v, "VariableName");
                if (body.Length == 0 || all.ContainsKey(name)) return null;
                all[name] = body;
            }
            return all;
        }

        private static JToken? Static(JObject item, string target)
        {
            var v = target == "BorderColor" ? DjsonReader.Obj(item, "BorderStyle")?["BorderColor"] : item[target];
            if (v == null || v.Type == JTokenType.Null) return target == "Visible" ? true : target == "Opacity" ? 100 : (JToken?)null;
            return v;
        }

        private JObject Build(Slot slot)
        {
            // It looks the way it does on the current page.
            var first = slot.On.TryGetValue(_pick, out var current) ? current : slot.On.Values.First();
            var item = (JObject)first.DeepClone();
            if (slot.On.Count > 1 && first["Childrens"] != null)
            {
                item["Childrens"] = new JArray(Merge(slot.On.ToDictionary(o => o.Key, o => DjsonReader.Items(o.Value["Childrens"]).ToList())));
                // Those know by themselves where they show.
            }
            if (slot.On.Count < _pages.Count)
            {
                item[Shown] = $"([{string.Join(",", slot.On.Keys)}].indexOf({_wheel})>=0)";
                item[AtRest] = slot.On.ContainsKey(_pick);
            }
            if (slot.On.Count > 1)
            {
                foreach (var target in s_free) Switch(slot, item, target);
                foreach (var v in DjsonReader.Items(DjsonReader.Obj(item, "Variables")?["DashboardVariables"]))
                {
                    string name = DjsonReader.Str(v, "VariableName");
                    var bodies = new Dictionary<int, string>();
                    foreach (var on in slot.On)
                        if (VariableBodies(on.Value) is Dictionary<string, string> all && all.TryGetValue(name, out var body)) bodies[on.Key] = body;
                    if (bodies.Values.Distinct().Count() > 1) v["ValueExpression"] = Formula(ByPage(bodies.Keys, page => "f" + bodies[page]));
                }
            }
            return item;
        }

        private void Switch(Slot slot, JObject item, string target)
        {
            var specs = slot.On.ToDictionary(o => o.Key, o => DjsonReader.Obj(DjsonReader.Obj(o.Value, "Bindings"), target));
            var values = slot.On.ToDictionary(o => o.Key, o => Static(o.Value, target));
            // Bound the same way everywhere, or fixed the same way.
            string Whole(int page) => specs[page] is JObject s ? s.ToString(Newtonsoft.Json.Formatting.None) : values[page]?.ToString(Newtonsoft.Json.Formatting.None) ?? "";
            if (slot.On.Keys.Select(Whole).Distinct().Count() == 1) return;
            if (values.Values.Any(v => v == null)) return;

            var fixedValues = new Dictionary<int, JToken>();
            var formulas = new Dictionary<int, string>();
            string format = "";
            foreach (int page in slot.On.Keys)
            {
                if (!(specs[page] is JObject spec)) { fixedValues[page] = values[page]!; continue; }
                string body = DashboardFormulas.Body(DjsonReader.Obj(spec, "Formula"));
                string own = DjsonReader.Str(spec, "FormatString");
                if (own.Length > 0) format = own;
                var now = _formulas!.Evaluate(body, _context);
                if (now.Ok && now.Constant && (now.Value is string || now.Value is double || now.Value is bool) && own.Length == 0) fixedValues[page] = JToken.FromObject(now.Value);
                else formulas[page] = own.Length == 0 ? body : $"var value = (function () {{\n{body}\n}})();\nreturn typeof value === 'string' ? value : format(value, {NCalcToJs.JsString(own)});";
            }

            if (!(item["Bindings"] is JObject bindings)) item["Bindings"] = bindings = new JObject();
            if (formulas.Count == 0)
            {
                var other = fixedValues.TryGetValue(_pick, out var usual) ? usual : fixedValues.Values.First();
                if (fixedValues.Values.All(v => JToken.DeepEquals(v, other)))
                {
                    // Bound on some pages, to what it is on the others.
                    bindings.Remove(target);
                    if (target == "BorderColor") item["BorderStyle"]!["BorderColor"] = other; else item[target] = other;
                    return;
                }
                bindings[target] = new JObject
                {
                    ["TargetPropertyName"] = target,
                    [Selector] = _wheel,
                    [Table] = new JArray(Enumerable.Range(0, _pages.Max() + 1).Select(p => (fixedValues.TryGetValue(p, out var v) ? v : other).DeepClone())),
                };
                return;
            }

            bindings[target] = new JObject
            {
                ["TargetPropertyName"] = target, ["Mode"] = 2,
                ["Formula"] = Formula(ByPage(slot.On.Keys, p => formulas.TryGetValue(p, out var f) ? "f" + f : "v" + Literal(fixedValues[p]))),
            };
        }

        private static JObject Formula(string js) => new JObject { ["Interpreter"] = 1, ["JSExt"] = 1, ["Expression"] = js };

        /// <summary>A formula that is another one on each page: "f" and its body, or "v" and a value.</summary>
        private string ByPage(IEnumerable<int> pages, Func<int, string> what)
        {
            var js = new StringBuilder("switch (").Append(_simHub).AppendLine(") {");
            foreach (var same in pages.GroupBy(what))
            {
                foreach (int page in same) js.Append("case ").Append(page.ToString(CultureInfo.InvariantCulture)).Append(": ");
                js.Append("return ").Append(same.Key[0] == 'v' ? same.Key.Substring(1) : "(function () {\n" + same.Key.Substring(1) + "\n})()").AppendLine(";");
            }
            return js.Append("}").ToString();
        }

        private static string Literal(JToken v)
            => v.Type == JTokenType.String ? NCalcToJs.JsString((string)v!) : DashboardCarrier.Literal(v.Type == JTokenType.Boolean ? (object)(bool)v : (double)v);
    }
}
