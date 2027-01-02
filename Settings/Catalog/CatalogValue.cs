using System;
using Azom.Mcp;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Azom.Settings.Catalog
{
    /// <summary>
    /// How one setting's stored (raw) value is shown and read: units, range and the
    /// messages for a value that doesn't fit. Raw values travel as <see cref="JToken"/> so
    /// the undo log can hold any of them.
    /// </summary>
    internal abstract class CatalogValue
    {
        /// <summary>"number", "on/off", "choice", …</summary>
        public abstract string Type { get; }
        /// <summary>Raw to shown.</summary>
        public abstract JToken Show(JToken raw);
        /// <summary>Shown to raw; throws <see cref="McpToolException"/> saying what would fit.</summary>
        public abstract JToken Read(JToken given);
        /// <summary>Add the range or the choices to a setting's description.</summary>
        public virtual void Describe(JObject into) { }

        protected static string Text(JToken t) => t.ToString(Newtonsoft.Json.Formatting.None);
    }

    internal sealed class NumberValue : CatalogValue
    {
        public Func<double> Min = () => 0;
        public Func<double> Max = () => 100;
        public double Step = 1;
        public string Unit = "";
        /// <summary>Raw to shown and back; null keeps the number as it is.</summary>
        public Func<double, double>? ToShown;
        public Func<double, double>? ToRaw;
        /// <summary>The raw value is a whole number.</summary>
        public bool WholeRaw = true;

        public NumberValue() { }
        public NumberValue(double min, double max, string unit = "", double step = 1)
        {
            Min = () => min; Max = () => max; Unit = unit; Step = step;
        }

        public override string Type => "number";

        public override JToken Show(JToken raw)
        {
            double v = (double)raw;
            if (ToShown != null) v = ToShown(v);
            return Number(Math.Round(v, Decimals));
        }

        public override JToken Read(JToken given)
        {
            if (!(given is JValue { Type: JTokenType.Integer or JTokenType.Float } value))
                throw new McpToolException($"needs a number, not {Text(given)}");
            double v;
            try { v = (double)value; }
            catch (OverflowException) { throw new McpToolException(RangeText()); }
            if (double.IsNaN(v) || v < Min() || v > Max()) throw new McpToolException(RangeText() + $", not {Text(given)}");
            // On the control's own steps, counted from its minimum like a slider's.
            v = Math.Min(Max(), Min() + Math.Round((v - Min()) / Step, MidpointRounding.AwayFromZero) * Step);
            v = Math.Round(v, Decimals);
            double raw = ToRaw != null ? ToRaw(v) : v;
            return WholeRaw ? new JValue((long)Math.Round(raw)) : new JValue(raw);
        }

        private int Decimals => Step >= 1 ? 0 : (int)Math.Ceiling(-Math.Log10(Step) - 1e-9);

        private string RangeText() => $"goes from {Format(Min())} to {Format(Max())}{Unit}";

        private static string Format(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

        internal static JValue Number(double v) =>
            v == Math.Floor(v) && Math.Abs(v) < 1e15 ? new JValue((long)v) : new JValue(v);

        public override void Describe(JObject into)
        {
            into["min"] = Number(Min());
            into["max"] = Number(Max());
            if (Step != 1) into["step"] = Number(Step);
            if (Unit.Length > 0) into["unit"] = Unit.Trim();
        }
    }

    internal sealed class ToggleValue : CatalogValue
    {
        public JToken On = new JValue(1);
        public JToken Off = new JValue(0);

        public ToggleValue() { }
        public ToggleValue(int on, int off) { On = new JValue(on); Off = new JValue(off); }
        /// <summary>Stored as a bool.</summary>
        public static ToggleValue Bool() => new ToggleValue { On = new JValue(true), Off = new JValue(false) };

        public override string Type => "on/off";
        public override JToken Show(JToken raw) => new JValue(JToken.DeepEquals(raw, On));
        public override JToken Read(JToken given) => given is JValue { Type: JTokenType.Boolean } v
            ? (bool)v ? On : Off
            : throw new McpToolException($"needs true or false, not {Text(given)}");
    }

    /// <summary>One of a few named values.</summary>
    internal sealed class ChoiceValue : CatalogValue
    {
        private readonly (string Name, JToken Raw)[] _choices;

        public ChoiceValue(params (string Name, int Raw)[] choices)
        {
            _choices = choices.Select(c => (c.Name, (JToken)new JValue((long)c.Raw))).ToArray();
        }

        public IEnumerable<string> Names => _choices.Select(c => c.Name);

        public override string Type => "choice";

        public override JToken Show(JToken raw)
        {
            foreach (var c in _choices)
                if ((double)c.Raw == (double)raw) return c.Name;
            return $"unknown ({raw})";
        }

        public override JToken Read(JToken given)
        {
            string? name = given is JValue { Type: JTokenType.String } v ? (string?)v : null;
            foreach (var c in _choices)
                if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) return c.Raw;
            throw new McpToolException($"is one of {string.Join(", ", _choices.Select(c => $"\"{c.Name}\""))}, not {Text(given)}");
        }

        public override void Describe(JObject into) => into["choices"] = new JArray(_choices.Select(c => c.Name));
    }

    /// <summary>A fixed number of values of one kind. A stored list may be shorter, and an
    /// entry the user never set reads as null.</summary>
    internal sealed class ListValue : CatalogValue
    {
        public readonly CatalogValue Item;
        public readonly Func<int> Length;
        /// <summary>Set when an entry has limits of its own.</summary>
        public Func<int, CatalogValue>? ItemAt;
        /// <summary>What each entry stands for, when that isn't just its position.</summary>
        public string? Entries;
        /// <summary>Each value must be above the one before it.</summary>
        public bool Ascending;
        /// <summary>The raw number standing for "not set"; null when there is none.</summary>
        public int? Unset;

        public ListValue(CatalogValue item, Func<int> length) { Item = item; Length = length; }

        public override string Type => $"list of {Item.Type}";

        public override JToken Show(JToken raw)
        {
            int n = Length();
            var items = (raw as JArray)?.ToArray() ?? Array.Empty<JToken>();
            return new JArray(Enumerable.Range(0, n).Select(i =>
                i >= items.Length || IsUnset(items[i]) ? JValue.CreateNull() : Item.Show(items[i])));
        }

        private bool IsUnset(JToken t) => t.Type == JTokenType.Null || (Unset is int u && t.Type == JTokenType.Integer && (long)t == u);

        public override JToken Read(JToken given)
        {
            int n = Length();
            if (!(given is JArray items) || items.Count != n)
                throw new McpToolException($"needs a list of exactly {n} values"
                    + (given is JArray a ? $", not {a.Count}" : ""));
            var raw = new JArray();
            for (int i = 0; i < n; i++)
            {
                if (items[i].Type == JTokenType.Null && Unset is int u) { raw.Add(new JValue((long)u)); continue; }
                try { raw.Add((ItemAt?.Invoke(i) ?? Item).Read(items[i])); }
                catch (McpToolException ex) { throw new McpToolException($"entry {i + 1} {ex.Message}"); }
                if (Ascending && i > 0 && (double)raw[i] <= (double)raw[i - 1])
                    throw new McpToolException("values must rise from each entry to the next");
            }
            return raw;
        }

        public override void Describe(JObject into)
        {
            into["length"] = Length();
            if (Entries != null) into["entries"] = Entries;
            if (Ascending) into["ascending"] = true;
            Item.Describe(into);
        }
    }

    /// <summary>A value kept in several places at once: raw is all of them, so an undo puts
    /// each back, and one value stands for them.</summary>
    internal sealed class MappedValue : CatalogValue
    {
        private readonly CatalogValue _inner;
        private readonly Func<JToken, JToken> _one;
        private readonly Func<JToken, JToken> _all;

        /// <summary><paramref name="one"/> gives a string (shown as is) when they don't
        /// add up to one value, and null when there is none.</summary>
        public MappedValue(CatalogValue inner, Func<JToken, JToken> one, Func<JToken, JToken> all)
        {
            _inner = inner; _one = one; _all = all;
        }

        public override string Type => _inner.Type;
        /// <summary>The one value and its kind; null when they don't add up to one.</summary>
        public (CatalogValue Value, JToken Raw)? One(JToken raw)
        {
            var one = _one(raw);
            return one.Type is JTokenType.Null || (one.Type is JTokenType.String && !(_inner is TextValue)) ? null : (_inner, one);
        }
        public override JToken Show(JToken raw)
        {
            var one = _one(raw);
            return one.Type is JTokenType.String or JTokenType.Null ? one : _inner.Show(one);
        }
        public override JToken Read(JToken given) => _all(_inner.Read(given));
        public override void Describe(JObject into) => _inner.Describe(into);
    }

    /// <summary>A colour as "#RRGGBB", stored packed.</summary>
    internal sealed class ColorValue : CatalogValue
    {
        public override string Type => "colour";
        public override JToken Show(JToken raw) => "#" + ((long)raw & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture);
        public override JToken Read(JToken given)
        {
            string? s = given is JValue { Type: JTokenType.String } v ? (string?)v : null;
            if (s != null && s.Length == 7 && s[0] == '#'
                && int.TryParse(s.Substring(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rgb))
                return new JValue((long)rgb);
            throw new McpToolException($"needs a colour like \"#FF8000\", not {Text(given)}");
        }
        public override void Describe(JObject into) => into["format"] = "#RRGGBB";
    }

    internal sealed class TextValue : CatalogValue
    {
        public int MaxLength = 100;
        public string? Format;
        /// <summary>The problem with a text, or null.</summary>
        public Func<string, string?>? Check;

        public override string Type => "text";
        public override JToken Show(JToken raw) => raw;
        public override JToken Read(JToken given)
        {
            if (!(given is JValue { Type: JTokenType.String } v)) throw new McpToolException($"needs text, not {Text(given)}");
            string s = ((string)v!).Trim();
            if (s.Length > MaxLength) throw new McpToolException($"is at most {MaxLength} characters");
            if (s.Any(char.IsControl)) throw new McpToolException("can't hold control characters or line breaks");
            if (Check?.Invoke(s) is string problem) throw new McpToolException(problem);
            return s;
        }
        public override void Describe(JObject into)
        {
            if (Format != null) into["format"] = Format;
        }
    }

    /// <summary>Named rows whose number depends on the profile, like a dashboard's channel
    /// sources. Shown and copied as a whole.</summary>
    internal sealed class TableValue : CatalogValue
    {
        public readonly CatalogValue Item;
        public readonly Func<JToken, IEnumerable<(string Name, JToken Raw)>> Rows;
        public TableValue(CatalogValue item, Func<JToken, IEnumerable<(string Name, JToken Raw)>> rows) { Item = item; Rows = rows; }

        public override string Type => "table";
        public override JToken Show(JToken raw) => new JArray(Rows(raw).Select(r => new JObject { ["name"] = r.Name, ["value"] = Item.Show(r.Raw) }));
        public override JToken Read(JToken given) => throw new McpToolException("can only be copied");
    }

    /// <summary>Several named values that belong together. A change gives only the ones to
    /// change, so the raw value read from it has only those.</summary>
    internal sealed class FieldsValue : CatalogValue
    {
        private readonly (string Name, CatalogValue Value)[] _fields;
        public FieldsValue(params (string Name, CatalogValue Value)[] fields) { _fields = fields; }
        public IReadOnlyList<(string Name, CatalogValue Value)> Fields => _fields;

        public override string Type => "group";

        public override JToken Show(JToken raw) => new JObject(_fields
            .Where(f => raw[f.Name] is JToken v && v.Type != JTokenType.Null)
            .Select(f => new JProperty(f.Name, f.Value.Show(raw[f.Name]!))));

        public override JToken Read(JToken given)
        {
            if (!(given is JObject o) || o.Count == 0)
                throw new McpToolException($"needs an object with one or more of {Names}, not {Text(given)}");
            var raw = new JObject();
            foreach (var p in o.Properties())
            {
                var field = _fields.FirstOrDefault(f => f.Name == p.Name);
                if (field.Value == null) throw new McpToolException($"has no \"{p.Name}\"; it has {Names}");
                try { raw[p.Name] = field.Value.Read(p.Value); }
                catch (McpToolException ex) { throw new McpToolException($"\"{p.Name}\" {ex.Message}"); }
            }
            return raw;
        }

        private string Names => string.Join(", ", _fields.Select(f => f.Name));

        public override void Describe(JObject into) => into["fields"] = new JObject(_fields.Select(f =>
        {
            var o = new JObject { ["type"] = f.Value.Type };
            f.Value.Describe(o);
            return new JProperty(f.Name, o);
        }));
    }
}
