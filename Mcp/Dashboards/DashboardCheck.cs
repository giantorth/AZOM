using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Azom.Mcp
{
    /// <summary>What is allowed in a dashboard but looks wrong on the screen. Host-free.</summary>
    internal static class DashboardCheck
    {
        private const int MaxWarnings = 25;

        /// <summary>Warnings about the elements in <paramref name="ids"/>, or about all of them.</summary>
        internal static List<string> Run(DashboardDocument doc, ICollection<int>? ids, bool round)
        {
            var found = new List<string>();
            foreach (var page in doc.Pages)
                foreach (var node in DashboardDocument.Tree(page).Skip(1))
                {
                    int id = DashboardDocument.Id(node);
                    if (ids == null || ids.Contains(id)) found.AddRange(One(doc, node, round).Select(w => $"[{id}] \"{(string?)node["name"]}\": {w}"));
                }
            if (found.Count <= MaxWarnings) return found;
            int more = found.Count - MaxWarnings;
            found.RemoveRange(MaxWarnings, more);
            found.Add($"{more} more");
            return found;
        }

        private static IEnumerable<string> One(DashboardDocument doc, JObject node, bool round)
        {
            string type = DashboardElements.TypeOf(node);
            // Studio draws the children of a hidden Layer, and no known dashboard hides, fades or blinks one.
            if (type == "Layer" && (node["binding"] is JObject { Count: > 0 } || (bool?)(node["general"]?["visible"] as JValue) == false
                || (bool?)(node["effect"]?["blinkEnabled"] as JValue) == true || Number(node["effect"]?["opacity"]) < 100))
                yield return "is a Layer, which may not pass this on to what is in it: set it on each element instead";
            if (!(node["general"] is JObject g) || !(Number(g["width"]) is double w) || !(Number(g["height"]) is double h)) yield break;
            double x = Number(g["x"]) ?? 0, y = Number(g["y"]) ?? 0;
            var bound = node["binding"] as JObject;
            bool moves = bound?["general.x"] != null || bound?["general.y"] != null;
            if (!moves && (x >= doc.Width || y >= doc.Height || x + w <= 0 || y + h <= 0)) yield return "is outside the screen";
            else if (!moves && (x < -1 || y < -1 || x + w > doc.Width + 1 || y + h > doc.Height + 1)) yield return "is partly outside the screen";
            if (bound?["general.visible"] == null && (bool?)(g["visible"] as JValue) == false) yield return "is hidden and nothing shows it";
            if (type == "Image" && string.IsNullOrEmpty((string?)node["image"]?["src"]) && bound?["image.src"] == null) yield return "has no image";
            if (type == "LinearGauge" && bound?["linearGauge.maximum"] == null && Number(node["linearGauge"]?["maximum"]) <= Number(node["linearGauge"]?["minimum"]))
                yield return "has a max that isn't above its min";
            if (type != "Text" || !(node["text"] is JObject t) || !(Number(t["fontSize"]) is double size)) yield break;

            string text = (string?)t["text"] ?? "", font = (string?)t["fontFamily"] ?? "";
            if (!DashboardElements.Fonts.Available.Contains(font, StringComparer.OrdinalIgnoreCase)) yield return $"uses the font '{font}', which the screen may not have";
            if (bound?["text.fontSize"] != null || (bool?)(t["wrapText"] as JValue) == true || text.Length == 0) yield break;
            double room = w - (Number(t["paddingLeft"]) ?? 0) - (Number(t["paddingRight"]) ?? 0);
            double need = text.Split('\n').Max(line => DashboardElements.Fonts.TextWidth(font, (int)(Number(t["fontWeight"]) ?? 400), size, line) ?? 0);
            if (need > room * 1.08) yield return $"'{text}' needs about {Pixels(need)} px but has {Pixels(room)}: it is cut off";
            else if (size > h * 1.25) yield return $"has a font of {Pixels(size)} px in a box {Pixels(h)} px high: it is cut off";
            if (!round) yield break;
            string side = (string?)t["horizontalAlignment"] ?? "";
            double left = side == "AlignLeft" ? x : side == "AlignRight" ? x + w - need : x + (w - need) / 2;
            double middle = (string?)t["verticalAlignment"] is var v && v == "AlignTop" ? y + size / 2 : v == "AlignBottom" ? y + h - size / 2 : y + h / 2;
            double rx = doc.Width / 2.0, far = Math.Max(Math.Abs(left - rx), Math.Abs(left + need - rx)), off = Math.Abs(middle - doc.Height / 2.0) + size * 0.35;
            if (!moves && Math.Sqrt(far * far + off * off) > rx) yield return "reaches past the edge of the round screen";
        }

        private static double? Number(JToken? t) => t?.Type == JTokenType.Integer || t?.Type == JTokenType.Float ? (double)t : (double?)null;
        private static string Pixels(double v) => Math.Round(v).ToString(CultureInfo.InvariantCulture);
    }
}
