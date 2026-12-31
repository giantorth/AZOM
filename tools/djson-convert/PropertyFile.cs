using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Azom.UI.DjsonImport;
using Newtonsoft.Json.Linq;

/// <summary>SimHub's property values from a file that <c>tools/simhub-properties.py</c> wrote:
/// each name with the text SimHub's web API answered.</summary>
internal sealed class PropertyFile : IPropertySource
{
    private readonly Dictionary<string, object?> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _prefixes = new(StringComparer.OrdinalIgnoreCase);

    public PropertyFile(string? path)
    {
        if (path == null) return;
        foreach (var p in JObject.Parse(File.ReadAllText(path)).Properties())
        {
            string text = (string?)p.Value ?? "";
            _values[p.Name] = Value(text);
            if (text.Length > 0) _prefixes.Add(p.Name.Split('.')[0]);
        }
    }

    public object? Get(string name) => _values.TryGetValue(name, out var v) ? v : null;

    // Without a file nothing is known to be missing.
    public bool HasPrefix(string prefix) => _values.Count == 0 || _prefixes.Contains(prefix) || prefix == "DataCorePlugin";

    private static object? Value(string text)
    {
        if (text.Length == 0) return null;
        if (text == "true" || text == "false") return text == "true";
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return d;
        if (text.StartsWith('"') && text.EndsWith('"')) text = (string?)JToken.Parse(text) ?? "";
        if (text.Contains(':') && TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var t)) return t;
        if (text.Contains('T') && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) return at;
        return text;
    }
}
