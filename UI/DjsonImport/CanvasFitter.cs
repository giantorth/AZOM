using System;
using System.Collections.Generic;

namespace Azom.UI.DjsonImport
{
    /// <summary>
    /// Rescales a dashboard onto the wheel's canvas.
    ///
    /// <para>The transform is derived from the source's <b>declared</b> canvas
    /// (<c>BaseWidth</c>/<c>BaseHeight</c>) and applied <b>identically to every screen</b>.
    /// Both of those matter:</para>
    ///
    /// <list type="bullet">
    /// <item>The declared canvas is the frame the author composed against. Fitting each
    /// screen to its own content instead looks appealing — it fills more of the wheel —
    /// but it silently rescales and re-centres every page differently, so nothing lines
    /// up between pages, and it is wrecked by the off-canvas elements SimHub dashboards
    /// routinely park outside the frame (one stock dashboard reaches y=-91 and x=808 on
    /// an 800x268 canvas, dragging a faithful 0.93 fit down to 0.55).</item>
    /// <item>One shared transform keeps a multi-page dashboard coherent: a header drawn at
    /// the same coordinates on every page still lands in the same place.</item>
    /// </list>
    ///
    /// <para>Aspect ratio is preserved by default, so a source that does not match the
    /// wheel's ratio leaves gutters rather than distorting; stretching fills the canvas
    /// instead. Content outside the declared canvas stays
    /// outside it — that is where the author put it.</para>
    /// </summary>
    public static class CanvasFitter
    {
        /// <summary>The W17/W18/W20 dashboard canvas, and the value in all 24 factory
        /// dashboards examined. Passed through rather than hard-coded at the call sites so
        /// a different display family is a parameter change, not a code change.</summary>
        public const int WheelWidth = 780;
        public const int WheelHeight = 248;

        /// <summary>The part of its square the wheel's map fills with the track.</summary>
        private const double MapFill = 0.75;

        /// <summary>The wheel draws its map in the largest square in the middle of the box and
        /// keeps a margin. The box grows by that margin, so that the track fills the source's.</summary>
        internal static void FillWithMaps(IrDashboard dashboard)
        {
            foreach (var screen in dashboard.Screens)
                foreach (var node in screen.Children) Fill(node);

            static void Fill(IrNode node)
            {
                foreach (var child in node.Children) Fill(child);
                // A box that shows or moves stays as it is.
                if (node.Kind != IrKind.Map || IrFlattener.IsVisible(node.Background) || IrFlattener.HasBorder(node)
                    || node.Bindings.Exists(b => b.Target.StartsWith("general.", StringComparison.Ordinal) && b.Target != "general.visible")) return;
                double grow = Math.Min(node.Width, node.Height) * (1 / MapFill - 1);
                node.X -= grow / 2;
                node.Y -= grow / 2;
                node.Width += grow;
                node.Height += grow;
            }
        }

        /// <summary>
        /// Fit the dashboard onto <paramref name="canvasWidth"/> x
        /// <paramref name="canvasHeight"/>.
        /// </summary>
        /// <param name="sourceWidth">The source's declared canvas width. Zero or negative
        /// falls back to the union of every screen's content.</param>
        /// <param name="stretch">Scale each axis on its own to fill the canvas.</param>
        public static void Fit(IrDashboard dashboard, int canvasWidth, int canvasHeight,
                               double sourceWidth, double sourceHeight,
                               ConversionReport report, bool stretch = false)
        {
            double frameX = 0, frameY = 0;
            double frameW = sourceWidth, frameH = sourceHeight;

            if (frameW <= 0 || frameH <= 0)
            {
                var bounds = UnionContentBounds(dashboard);
                if (bounds == null)
                {
                    report.Notes.Add("nothing to lay out — no positioned elements");
                    return;
                }
                (frameX, frameY, double maxX, double maxY) = bounds.Value;
                frameW = maxX - frameX;
                frameH = maxY - frameY;
                report.Notes.Add(
                    "source declares no canvas size — fitted to the content bounds instead");
            }

            if (frameW <= 0 || frameH <= 0) return;

            double scaleX = canvasWidth / frameW, scaleY = canvasHeight / frameH;
            double scale = Math.Min(scaleX, scaleY);
            if (stretch)
                report.Notes.Add(System.FormattableString.Invariant(
                    $"stretched to fill the canvas: {scaleX:0.###} across, {scaleY:0.###} down"));
            else
                scaleX = scaleY = scale;
            double offsetX = (canvasWidth - frameW * scaleX) / 2.0;
            double offsetY = (canvasHeight - frameH * scaleY) / 2.0;

            foreach (var screen in dashboard.Screens)
            {
                foreach (var child in screen.Children)
                    Transform(child, scaleX, scaleY, frameX, frameY, offsetX, offsetY);

                screen.X = 0;
                screen.Y = 0;
                screen.Width = canvasWidth;
                screen.Height = canvasHeight;

                report.ScreenFitScales.Add(scale);
            }

            ReportOffCanvas(dashboard, canvasWidth, canvasHeight, report);
        }

        /// <summary>
        /// Scale and translate a subtree: <c>out = (in - origin) * scale + offset</c>.
        ///
        /// <para>With different scales per axis, text, borders and strokes take the smaller
        /// one. An element turned on its side swaps the axes, since its width runs down the
        /// screen, and one that must keep its shape (a circular gauge, or anything turning
        /// at runtime) scales uniformly about its centre.</para>
        ///
        /// <para>Also used for widget inlining, where a referenced dashboard is drawn into
        /// a host rectangle and so needs the same treatment one level down.</para>
        /// </summary>
        public static void Transform(IrNode node, double scaleX, double scaleY,
                                     double originX, double originY,
                                     double offsetX, double offsetY)
        {
            double scale = Math.Min(scaleX, scaleY);

            // A layer has no geometry of its own on the wheel, but its children do — and
            // Repetitions has already been expanded into their absolute coordinates.
            if (node.Kind != IrKind.Layer)
            {
                double kx = scaleX, ky = scaleY;
                double angle = Math.Abs(node.Effect.Rotation) % 180;
                if (node.Kind == IrKind.CircularGauge
                    || node.Bindings.Exists(b => b.Target == "effect.rotation"))
                    kx = ky = scale;
                else if (angle >= 45 && angle <= 135)
                    (kx, ky) = (scaleY, scaleX);

                // Keep the centre where the axis scales put it.
                double nodeOffsetX = offsetX + node.Width * (scaleX - kx) / 2;
                double nodeOffsetY = offsetY + node.Height * (scaleY - ky) / 2;

                node.X = (node.X - originX) * scaleX + nodeOffsetX;
                node.Y = (node.Y - originY) * scaleY + nodeOffsetY;
                node.Width *= kx;
                node.Height *= ky;

                node.BorderWidth *= scale;
                node.BorderRadius *= scale;
                ScaleBorder(node.Border, scale);
                ScaleEffect(node.Effect, scale);

                if (node.Text != null)
                {
                    node.Text.FontSize *= scale;
                    node.Text.PaddingTop *= ky;
                    node.Text.PaddingBottom *= ky;
                    node.Text.PaddingLeft *= kx;
                    node.Text.PaddingRight *= kx;
                }

                // Gauge min/max/value are data, not geometry — only the stroke scales.
                if (node.Gauge != null)
                    node.Gauge.StrokeThickness *= scale;

                if (node.Map != null)
                {
                    node.Map.TrackWidth *= scale;
                    node.Map.BorderWidth *= scale;
                    foreach (var dots in new[] { node.Map.Player, node.Map.Opponents }) { dots.Radius *= scale; dots.FontSize *= scale; }
                }

                foreach (var b in node.Bindings)
                {
                    switch (b.Target)
                    {
                        case "general.x": TransformBinding(b, scaleX, originX, nodeOffsetX); break;
                        case "general.y": TransformBinding(b, scaleY, originY, nodeOffsetY); break;
                        case "general.width": TransformBinding(b, kx, 0, 0); break;
                        case "general.height": TransformBinding(b, ky, 0, 0); break;
                        case "text.fontSize": TransformBinding(b, scale, 0, 0); break;
                    }
                }
            }

            foreach (var c in node.Children)
                Transform(c, scaleX, scaleY, originX, originY, offsetX, offsetY);
        }

        /// <summary>A bound position or size yields source-canvas units at runtime, so it
        /// needs the same transform as the static value it replaces.</summary>
        private static void TransformBinding(IrBinding b, double scale, double origin, double offset)
        {
            b.Scale *= scale;
            b.Offset = (b.Offset - origin) * scale + offset;
        }

        /// <summary>Scale a subtree in place about its own origin, for widget inlining.</summary>
        public static void ScaleAndOffset(IrNode node, double scale, double offsetX, double offsetY)
            => Transform(node, scale, scale, 0, 0, offsetX, offsetY);

        /// <summary>The bounding box of everything that will actually render, across every
        /// screen. Layers are skipped: they carry no geometry in mzdash.</summary>
        private static (double minX, double minY, double maxX, double maxY)? UnionContentBounds(
            IrDashboard dashboard)
        {
            double minX = double.MaxValue, minY = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue;
            bool any = false;

            void Walk(IrNode node, bool visible)
            {
                bool v = visible && node.Visible;
                if (v && node.Kind != IrKind.Layer && node.Kind != IrKind.Screen
                    && node.Width > 0 && node.Height > 0)
                {
                    any = true;
                    if (node.X < minX) minX = node.X;
                    if (node.Y < minY) minY = node.Y;
                    if (node.X + node.Width > maxX) maxX = node.X + node.Width;
                    if (node.Y + node.Height > maxY) maxY = node.Y + node.Height;
                }
                foreach (var c in node.Children) Walk(c, v);
            }

            foreach (var screen in dashboard.Screens) Walk(screen, true);
            return any ? (minX, minY, maxX, maxY) : ((double, double, double, double)?)null;
        }

        /// <summary>Count what ends up outside the visible canvas. Some of it is deliberate
        /// — SimHub dashboards park alternates off-frame — but a large number usually means
        /// the source was authored for a taller screen.</summary>
        private static void ReportOffCanvas(IrDashboard dashboard, int width, int height,
                                            ConversionReport report)
        {
            int outside = 0, total = 0;

            void Walk(IrNode node, bool visible)
            {
                bool v = visible && node.Visible;
                if (v && node.Kind != IrKind.Layer && node.Kind != IrKind.Screen
                    && node.Width > 0 && node.Height > 0)
                {
                    total++;
                    if (node.X + node.Width <= 0 || node.Y + node.Height <= 0
                        || node.X >= width || node.Y >= height)
                        outside++;
                }
                foreach (var c in node.Children) Walk(c, v);
            }

            foreach (var screen in dashboard.Screens) Walk(screen, true);

            if (outside > 0)
            {
                report.Notes.Add($"{outside} of {total} visible elements sit outside the "
                               + "canvas — they were off-frame in the source too");
            }
        }

        private static void ScaleBorder(IrBorder b, double s)
        {
            b.Top *= s; b.Bottom *= s; b.Left *= s; b.Right *= s;
            b.RadiusTopLeft *= s; b.RadiusTopRight *= s;
            b.RadiusBottomLeft *= s; b.RadiusBottomRight *= s;
        }

        private static void ScaleEffect(IrEffect e, double s)
        {
            e.BlurRadius *= s;
            e.ShadowBlur *= s;
            e.ShadowDepth *= s;
            // Opacity, rotation, shadow direction and blink timing are all scale-invariant.
        }
    }
}
