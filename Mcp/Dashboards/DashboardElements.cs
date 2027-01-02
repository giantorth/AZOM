using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Azom.UI.DjsonImport;
using Newtonsoft.Json.Linq;

namespace Azom.Mcp
{
    /// <summary>A short name for one property of an element, or for several that belong
    /// together. Choices: words instead of the file's values, one value per path.</summary>
    internal sealed class DashboardProperty
    {
        public string Name = "";
        public string[] Paths = Array.Empty<string>();
        public (string Word, string[] Values)[] Choices = Array.Empty<(string, string[])>();
        /// <summary>The path a binding drives. Null: a binding needs the full path.</summary>
        public string? Bound;
    }

    /// <summary>
    /// The element types of an mzdash: the default node of each and the short names of its
    /// properties. Everything without a short name goes by its dotted path in the file.
    /// Host-free.
    /// </summary>
    internal static class DashboardElements
    {
        private static readonly Regex s_hex = new Regex("^#([0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$", RegexOptions.CultureInvariant);
        internal static readonly Regex Image = new Regex(@"MD5/[0-9a-f]{32}\.(png|jpg|jpeg|bmp|gif)", RegexOptions.CultureInvariant);
        internal static readonly FontMap Fonts = new FontMap();

        private static readonly Lazy<Dictionary<string, JObject>> s_defaults = new Lazy<Dictionary<string, JObject>>(LoadDefaults);

        /// <summary>Types that can be added.</summary>
        internal static IEnumerable<string> Types => s_defaults.Value.Keys;

        /// <summary>"Text.qml" as "Text".</summary>
        internal static string TypeOf(JObject node)
        {
            string t = (string?)node["type"] ?? "";
            return t.EndsWith(".qml", StringComparison.Ordinal) ? t.Substring(0, t.Length - 4) : t;
        }

        /// <summary>The type's default node (not to be changed), or null for a type AZOM only passes on.</summary>
        internal static JObject? Default(string type) => s_defaults.Value.TryGetValue(type, out var d) ? d : null;

        private static Dictionary<string, JObject> LoadDefaults()
        {
            var result = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
            foreach (IrKind kind in Enum.GetValues(typeof(IrKind)))
            {
                var node = new IrNode { Kind = kind, Name = kind.ToString(), Width = 100, Height = 50 };
                if (kind == IrKind.Text)
                    node.Text = new IrText { Text = "0", FontSize = 30, FontWeight = 500, HorizontalAlignment = "AlignCenter" };
                if (kind == IrKind.Screen) node.Background = IrColor.Solid("#FF000000");
                if (kind == IrKind.CircularGauge)
                    node.Gauge = new IrGauge { StartAngle = 135, SweepAngle = 270, StrokeThickness = 10, BackgroundColor = IrColor.Solid("#FF333333") };
                result[kind.ToString()] = MzdashWriter.NewNode(node);
            }
            using var stream = typeof(DashboardElements).Assembly.GetManifestResourceStream("Azom.Data.MzdashElements.json")
                ?? throw new InvalidOperationException("MzdashElements.json isn't embedded");
            using var reader = new StreamReader(stream);
            foreach (var p in JObject.Parse(reader.ReadToEnd()).Properties())
                if (p.Value is JObject node) result[p.Name] = node;
            return result;
        }

        // ===== Short names =====

        private static DashboardProperty P(string name, params string[] paths) => new DashboardProperty { Name = name, Paths = paths, Bound = paths[0] };

        private static DashboardProperty Set(string name, params string[] paths) => new DashboardProperty { Name = name, Paths = paths };

        private static DashboardProperty Words(string name, string[] paths, params (string, string[])[] choices)
            => new DashboardProperty { Name = name, Paths = paths, Choices = choices };

        private static readonly DashboardProperty[] s_common =
        {
            P("x", "general.x"), P("y", "general.y"), P("w", "general.width"), P("h", "general.height"),
            P("visible", "general.visible"), P("background", "general.backgroundColor"),
            Set("border", "borderStyle.allBorders", "borderStyle.bordersTop", "borderStyle.bordersRight", "borderStyle.bordersBottom", "borderStyle.bordersLeft"),
            P("border_color", "borderStyle.borderColor"),
            Set("radius", "borderStyle.allCornerRadius", "borderStyle.radiusTopLeft", "borderStyle.radiusTopRight", "borderStyle.radiusBottomRight", "borderStyle.radiusBottomLeft"),
            P("opacity", "effect.opacity"), P("rotation", "effect.rotation"), P("blink", "effect.blinkEnabled"), P("blink_ms", "effect.blinkDelay"),
        };

        private static readonly Dictionary<string, DashboardProperty[]> s_own = new Dictionary<string, DashboardProperty[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Text"] = new[]
            {
                P("text", "text.text"), P("font", "text.fontFamily"), P("size", "text.fontSize"), P("weight", "text.fontWeight"), P("color", "text.fontColor"),
                Words("align", new[] { "text.horizontalAlignment" }, ("left", new[] { "AlignLeft" }), ("center", new[] { "AlignCenter" }), ("right", new[] { "AlignRight" })),
                Words("valign", new[] { "text.verticalAlignment" }, ("top", new[] { "AlignTop" }), ("middle", new[] { "AlignCenter" }), ("bottom", new[] { "AlignBottom" })),
                P("wrap", "text.wrapText"),
            },
            // An ellipse is drawn from its own block; the common one would fill its box.
            ["Ellipse"] = new[]
            {
                P("background", "ellipse.backgroundColor"), P("border", "ellipse.borderWidth"), P("border_color", "ellipse.borderColor"),
            },
            ["Image"] = new[] { P("src", "image.src") },
            ["Screen"] = new[] { P("src", "image.src") },
            ["LinearGauge"] = new[]
            {
                P("value", "linearGauge.value"), P("min", "linearGauge.minimum"), P("max", "linearGauge.maximum"), P("color", "linearGauge.gaugeColor"),
                Words("grows", new[] { "linearGauge.gaugeOrientation", "linearGauge.gaugeAlignment" },
                    ("right", new[] { "Horizontal", "AlignLeft" }), ("left", new[] { "Horizontal", "AlignRight" }), ("sideways", new[] { "Horizontal", "AlignHCenter" }),
                    ("up", new[] { "Vertical", "AlignLeft" }), ("down", new[] { "Vertical", "AlignRight" }), ("up_and_down", new[] { "Vertical", "AlignHCenter" })),
            },
            ["CircularGauge"] = new[]
            {
                P("value", "circularGauge.value"), P("min", "circularGauge.minimum"), P("max", "circularGauge.maximum"), P("color", "circularGauge.gaugeColor"),
                P("track", "circularGauge.backgroundColor"), P("thickness", "circularGauge.strokeThickness"),
                P("start", "circularGauge.startAngle"), P("sweep", "circularGauge.sweepAngle"),
            },
            ["DialGauge"] = new[]
            {
                P("value", "value.value"), P("min", "value.minimum"), P("max", "value.maximum"), P("start", "scale.startAngle"), P("sweep", "scale.sweepAngle"),
            },
            ["Chart"] = new[]
            {
                P("value", "chart.currentValue"), P("min", "chart.minimum"), P("max", "chart.maximum"), P("color", "chart.lineColor"), P("thickness", "chart.lineThickness"),
            },
        };

        /// <summary>The short names that work on a type.</summary>
        internal static IEnumerable<DashboardProperty> Properties(string type)
        {
            var own = s_own.TryGetValue(type, out var o) ? o : Array.Empty<DashboardProperty>();
            var node = Default(type);
            return own.Concat(s_common.Where(c => own.All(x => x.Name != c.Name) && (node == null || node.SelectToken(c.Paths[0]) != null)));
        }

        internal static DashboardProperty? Property(string type, string name) => Properties(type).FirstOrDefault(p => p.Name == name);

        // ===== Values =====

        /// <summary>The value to store at a path, judged by what is there (or in the default node).
        /// The exception's text follows "size ".</summary>
        internal static JToken Read(string path, JToken? like, JToken given)
        {
            if (IsColor(like)) return Colour(given);
            switch (like?.Type)
            {
                case JTokenType.Boolean:
                    return given.Type == JTokenType.Boolean ? given : throw new McpToolException("needs true or false");
                case JTokenType.Integer:
                case JTokenType.Float:
                    return Number(path, given);
                case JTokenType.String:
                    if (given.Type != JTokenType.String) throw new McpToolException("needs text");
                    string s = (string)given!;
                    if (path.EndsWith("fontFamily", StringComparison.Ordinal) && !Fonts.Available.Contains(s))
                        throw new McpToolException($"is one of: {string.Join(", ", Fonts.Available)}");
                    if ((path == "image.src" || path.EndsWith("Image", StringComparison.Ordinal)) && s.Length > 0 && Image.Match(s).Value != s)
                        throw new McpToolException("needs an image of this or another dashboard, as MD5/….png");
                    return given;
                default:
                    return given;
            }
        }

        private static JToken Number(string path, JToken given)
        {
            if (given.Type != JTokenType.Integer && given.Type != JTokenType.Float) throw new McpToolException("needs a number");
            double v = (double)given;
            if (double.IsNaN(v) || double.IsInfinity(v) || Math.Abs(v) > 1e9) throw new McpToolException("is out of range");
            if (path.EndsWith("fontSize", StringComparison.Ordinal))
                return v >= 1 && v <= 2000 ? new JValue((long)Math.Round(v)) : throw new McpToolException("is 1 or more, in pixels");
            if (path.EndsWith("fontWeight", StringComparison.Ordinal) && (v < 100 || v > 900)) throw new McpToolException("is 100 to 900");
            if (path == "effect.opacity" && (v < 0 || v > 100)) throw new McpToolException("is 0 to 100");
            if ((path == "general.width" || path == "general.height") && v <= 0) throw new McpToolException("is above 0");
            return given;
        }

        internal static bool IsColor(JToken? t) => t is JObject o && o["color"] != null && o["type"] != null;

        private static JToken Colour(JToken given)
        {
            if (given.Type == JTokenType.String)
            {
                string s = (string)given!;
                if (s == "transparent") s = "#00000000";
                if (!s_hex.IsMatch(s)) throw new McpToolException("needs a colour like #FF8800, #80FF8800 (alpha first) or transparent");
                return new JObject { ["color"] = s, ["type"] = "SOLID" };
            }
            const string how = "needs a colour, or a gradient like {\"type\":\"GRADIENT_LINEAR\",\"gradientStops\":[{\"color\":\"#FF0000\",\"position\":0},{\"color\":\"#00FF00\",\"position\":1}]}";
            if (!(given is JObject o) || !(o["gradientStops"] is JArray stops) || stops.Count < 2
                || !((string?)o["type"] is string type) || (type != "GRADIENT_LINEAR" && type != "GRADIENT_RADIAL"))
                throw new McpToolException(how);
            foreach (var stop in stops)
                if (!(stop is JObject st) || st["color"]?.Type != JTokenType.String || !s_hex.IsMatch((string)st["color"]!)
                    || (st["position"]?.Type != JTokenType.Integer && st["position"]?.Type != JTokenType.Float))
                    throw new McpToolException(how);
            var made = new JObject { ["color"] = stops[0]["color"]!.DeepClone() };
            made["gradientHandlePositions"] = o["gradientHandlePositions"] is JArray { Count: 3 } h ? h.DeepClone() : MzdashWriter.DefaultGradientHandles();
            made["gradientStops"] = stops.DeepClone();
            made["type"] = type;
            return made;
        }

        /// <summary>As the model sees it: a plain colour as its text.</summary>
        internal static JToken Show(JToken value)
            => IsColor(value) && (string?)value["type"] == "SOLID" ? value["color"]!.DeepClone() : value.DeepClone();

        internal static bool Same(JToken? a, JToken? b)
        {
            if (JToken.DeepEquals(a, b)) return true;
            if (a == null || b == null) return false;
            if (IsColor(a) && IsColor(b) && (string?)a["type"] == "SOLID" && (string?)b["type"] == "SOLID")
                return Argb((string?)a["color"]) == Argb((string?)b["color"]);
            bool n1 = a.Type == JTokenType.Integer || a.Type == JTokenType.Float, n2 = b.Type == JTokenType.Integer || b.Type == JTokenType.Float;
            return n1 && n2 && (double)a == (double)b;
        }

        private static string Argb(string? hex)
        {
            string s = (hex ?? "").ToUpperInvariant();
            if (s.Length == 7) s = "#FF" + s.Substring(1);
            return s.StartsWith("#00", StringComparison.Ordinal) && s.Length == 9 ? "" : s;
        }
    }
}
