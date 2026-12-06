using System;
using System.Collections.Generic;
using System.Linq;
using Azom.UI.DjsonImport;
using Newtonsoft.Json.Linq;

namespace Azom.UI.DashboardShare
{
    internal enum DisplayFit
    {
        /// <summary>The device isn't known (not connected, or a display the table lacks).</summary>
        Unknown,
        /// <summary>The dashboard names this display as a target.</summary>
        Exact,
        /// <summary>Not a named target, but the same canvas and outline.</summary>
        Compatible,
        Incompatible,
    }

    /// <summary>
    /// Which displays a dashboard is for, read from the mzdash itself.
    ///
    /// <para>The canvas is the Window's own <c>general.width/height</c>. Targets are the
    /// <c>productType</c>s in <c>window.idealDeviceInfos</c>, which Studio lets an author set
    /// to several displays at once; a target whose known canvas differs from the file's is
    /// dropped as stale. <c>hardwareVersion</c> is ignored: Studio stamps whatever it last
    /// used, so it often disagrees with <c>productType</c>.</para>
    ///
    /// <para>A display fits when it is a target, or when its canvas and outline match —
    /// size alone is not enough, FSR V2 and ESSENZA SCV12 are both 847x480.</para>
    /// </summary>
    internal sealed class DashboardDisplayInfo
    {
        private DashboardDisplayInfo(int width, int height, IReadOnlyList<string> targets, string shape)
        {
            Width = width;
            Height = height;
            Targets = targets;
            Shape = shape;
        }

        public int Width { get; }
        public int Height { get; }
        /// <summary>Declared target <c>productType</c>s, known or not; may be empty.</summary>
        public IReadOnlyList<string> Targets { get; }
        /// <summary>The outline every target (or, with none, every display of this canvas)
        /// shares; "" when unknown or mixed.</summary>
        public string Shape { get; }
        public bool HasCanvas => Width > 0 && Height > 0;

        /// <summary>Known displays that aren't targets but take this dashboard as-is.</summary>
        public IReadOnlyList<string> AlsoFits =>
            DisplayCanvasMap.All()
                .Where(kv => FitFor(kv.Key) == DisplayFit.Compatible)
                .Select(kv => kv.Key)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();

        public static DashboardDisplayInfo FromMzdash(JObject root)
        {
            int w = (int?)root["general"]?["width"] ?? 0;
            int h = (int?)root["general"]?["height"] ?? 0;
            if ((w <= 0 || h <= 0) && root["children"] is JArray children)
            {
                foreach (var c in children.OfType<JObject>())
                {
                    w = (int?)c["general"]?["width"] ?? 0;
                    h = (int?)c["general"]?["height"] ?? 0;
                    if (w > 0 && h > 0) break;
                }
            }
            if (w <= 0 || h <= 0) { w = 0; h = 0; }

            var targets = new List<string>();
            if (root["window"]?["idealDeviceInfos"] is JArray infos)
            {
                foreach (var info in infos.OfType<JObject>())
                {
                    string type = ((string?)info["productType"] ?? "").Trim();
                    if (type.Length == 0 || targets.Contains(type, StringComparer.OrdinalIgnoreCase)) continue;
                    var canvas = DisplayCanvasMap.Resolve(type, out bool known);
                    if (known && (canvas.Width != w || canvas.Height != h)) continue;
                    targets.Add(type);
                }
            }

            // The outline: from the known targets, else from every known display of
            // this canvas. Unanimous or nothing.
            var shapes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in targets)
            {
                var canvas = DisplayCanvasMap.Resolve(t, out bool known);
                if (known) shapes.Add(canvas.Shape);
            }
            if (shapes.Count == 0)
                foreach (var kv in DisplayCanvasMap.All())
                    if (kv.Value.Width == w && kv.Value.Height == h) shapes.Add(kv.Value.Shape);
            string shape = shapes.Count == 1 ? shapes.First() : "";

            return new DashboardDisplayInfo(w, h, targets, shape);
        }

        public DisplayFit FitFor(string? productType)
        {
            if (string.IsNullOrWhiteSpace(productType)) return DisplayFit.Unknown;
            string type = productType!.Trim();
            if (Targets.Contains(type, StringComparer.OrdinalIgnoreCase)) return DisplayFit.Exact;
            var canvas = DisplayCanvasMap.Resolve(type, out bool known);
            if (!known || !HasCanvas) return DisplayFit.Unknown;
            if (canvas.Width != Width || canvas.Height != Height) return DisplayFit.Incompatible;
            return Shape.Length == 0 || string.Equals(canvas.Shape, Shape, StringComparison.OrdinalIgnoreCase)
                ? DisplayFit.Compatible
                : DisplayFit.Incompatible;
        }

        /// <summary>A display's human name ("CS Pro"), or the productType when the table
        /// doesn't know it.</summary>
        public static string DisplayName(string productType)
        {
            var canvas = DisplayCanvasMap.Resolve(productType, out bool known);
            return known && canvas.Note.Length > 0 ? canvas.Note : productType;
        }

        /// <summary>Canvas as "780×248", or "" when the file has none.</summary>
        public string CanvasText => HasCanvas ? $"{Width}×{Height}" : "";
    }
}
