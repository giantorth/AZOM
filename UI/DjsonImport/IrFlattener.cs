using System;
using System.Collections.Generic;
using System.Linq;

namespace Azom.UI.DjsonImport
{
    /// <summary>
    /// Brings visibility and opacity from the containers to the elements, and takes out what can
    /// never show. A <c>Layer</c> isn't known to pass either on to its children: Dashboard Studio
    /// draws those of a hidden one. With the elements deciding for themselves the layers only
    /// group, so they go when the dashboard is large.
    /// </summary>
    internal static class IrFlattener
    {
        /// <summary>Push down conditions and opacity.</summary>
        internal static void Apply(IrDashboard dashboard, DashboardCarrier? carrier)
        {
            foreach (var screen in dashboard.Screens)
                screen.Children.RemoveAll(c => !Push(c, new List<IrCondition>(), 1, null, carrier));
        }

        private static bool Push(IrNode node, List<IrCondition> outer, double opacity, IrBinding? outerOpacity, DashboardCarrier? carrier)
        {
            if (!node.Visible) return false;

            var conditions = new List<IrCondition>(outer);
            conditions.AddRange(node.Conditions);
            node.Conditions.Clear();
            foreach (var b in node.Bindings.Where(b => b.Target == "general.visible").ToList())
            {
                conditions.Add(new IrCondition { Js = b.Format == JsFormatters.ChainIdentity ? b.Expression : $"(function(_result){{return {b.Format};}})({b.Expression})" });
                node.Bindings.Remove(b);
            }

            var bound = node.Bindings.Find(b => b.Target == "effect.opacity");
            if (node.Kind == IrKind.Layer)
            {
                if (bound != null) { outerOpacity = bound; node.Bindings.Remove(bound); }
                else opacity *= node.Effect.Opacity / 100;
                node.Effect.Opacity = 100;
                node.Children.RemoveAll(c => !Push(c, conditions, opacity, outerOpacity, carrier));
                return node.Children.Count > 0;
            }

            if (bound != null) bound.Scale *= opacity;
            else if (outerOpacity != null)
            {
                node.Bindings.Add(new IrBinding
                {
                    Target = "effect.opacity", Expression = outerOpacity.Expression, Format = outerOpacity.Format,
                    Scale = outerOpacity.Scale * opacity * node.Effect.Opacity / 100,
                });
            }
            else node.Effect.Opacity *= opacity;

            if (!CanShow(node)) return false;
            string visible = Visible(conditions, carrier);
            if (visible.Length > 0) node.Bindings.Insert(0, new IrBinding { Target = "general.visible", Expression = visible });
            node.Visible = conditions.TrueForAll(c => c.ShownAtRest);
            return true;
        }

        private static string Visible(List<IrCondition> conditions, DashboardCarrier? carrier)
        {
            var parts = conditions.Where(c => c.Formula == null && c.Js.Length > 0).Select(c => c.Js).Distinct(StringComparer.Ordinal).ToList();
            var formulas = conditions.Where(c => c.Formula != null).GroupBy(c => c.Formula!.Key).Select(g => g.First()).ToList();
            if (formulas.Count > 0 && carrier != null)
                parts.Add(carrier.Ask(CarryKind.Flag, formulas.Select(c => c.Formula!), "", null, null,
                    "visible: " + string.Join(" and ", formulas.Select(c => Short(c.Formula!.Body))), formulas.SelectMany(c => c.Reads)).Token);
            return parts.Count == 0 ? "" : parts.Count == 1 ? parts[0] : "(" + string.Join("&&", parts.Select(p => $"!!({p})")) + ")";
        }

        internal static string Short(string body)
        {
            string s = System.Text.RegularExpressions.Regex.Replace(body, @"\s+", " ").Trim();
            return s.Length <= 80 ? s : s.Substring(0, 77) + "...";
        }

        private static bool CanShow(IrNode node)
        {
            bool Bound(params string[] targets) => node.Bindings.Exists(b => Array.IndexOf(targets, b.Target) >= 0);
            if (node.Effect.Opacity <= 0 && !Bound("effect.opacity")) return false;
            if (node.Width <= 0 && !Bound("general.width") || node.Height <= 0 && !Bound("general.height")) return false;

            bool border = HasBorder(node) || Bound("borderStyle.borderColor", "ellipse.borderColor");
            bool fill = IsVisible(node.Background) || Bound("general.backgroundColor", "ellipse.backgroundColor");
            switch (node.Kind)
            {
                case IrKind.Rectangle:
                case IrKind.Ellipse: return fill || border;
                case IrKind.Text: return fill || border || Bound("text.text") || !string.IsNullOrWhiteSpace(node.Text?.Text);
                case IrKind.Image: return fill || border || !string.IsNullOrEmpty(node.ImageSrc) || Bound("image.src");
                default: return true;
            }
        }

        internal static bool HasBorder(IrNode node)
            => IsVisible(node.Border.Color) && (node.Border.Top > 0 || node.Border.Bottom > 0 || node.Border.Left > 0 || node.Border.Right > 0);

        internal static bool IsVisible(IrColor c) => c.IsGradient || !c.Hex.StartsWith("#00", StringComparison.Ordinal);

        /// <summary>Take out what lies outside the canvas for good. After the dashboard was fitted to it.</summary>
        internal static int RemoveOffCanvas(IrDashboard dashboard, double width, double height)
        {
            int removed = 0;
            bool Outside(IrNode n)
            {
                if (n.Kind == IrKind.Layer)
                {
                    n.Children.RemoveAll(Outside);
                    return n.Children.Count == 0;
                }
                // Turned, it reaches as far as its diagonal.
                double reach = n.Effect.Rotation != 0 || n.Bindings.Exists(b => b.Target == "effect.rotation")
                    ? (Math.Sqrt(n.Width * n.Width + n.Height * n.Height) - Math.Min(n.Width, n.Height)) / 2 : 0;
                bool x = !n.Bindings.Exists(b => b.Target == "general.x" || b.Target == "general.width") && (n.X + n.Width + reach <= 0 || n.X - reach >= width);
                bool y = !n.Bindings.Exists(b => b.Target == "general.y" || b.Target == "general.height") && (n.Y + n.Height + reach <= 0 || n.Y - reach >= height);
                if (x || y) removed++;
                return x || y;
            }
            foreach (var screen in dashboard.Screens) screen.Children.RemoveAll(Outside);
            return removed;
        }

        /// <summary>Put the elements into the page itself.</summary>
        internal static void RemoveLayers(IrDashboard dashboard)
        {
            IEnumerable<IrNode> Elements(IrNode n) => n.Kind == IrKind.Layer ? n.Children.SelectMany(Elements) : new[] { n };
            foreach (var screen in dashboard.Screens)
            {
                var all = screen.Children.SelectMany(Elements).ToList();
                screen.Children.Clear();
                screen.Children.AddRange(all);
            }
        }
    }
}
