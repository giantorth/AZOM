using System;
using System.IO;
using System.Text.RegularExpressions;
using SkiaSharp;
using Svg.Skia;

namespace Azom.UI.DjsonImport
{
    /// <summary>
    /// Draws an SVG as a PNG, which is what the wheel can show. With the libraries SimHub ships
    /// for its own SVG items: only call it where their absence is caught.
    /// </summary>
    internal static class SvgPicture
    {
        private const int MaxSide = 1024;
        // The library would fetch what an SVG refers to. Nothing here has to.
        private static readonly Regex s_outside = new Regex(
            @"<!ENTITY|<\?xml-stylesheet|@import|(?:href|src)\s*=\s*[""'](?!#|data:)|url\(\s*[""']?(?!#|data:|[""']?#)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <param name="tint">A color for everything drawn, as #AARRGGBB, or null.</param>
        /// <returns>Null when there is nothing to draw.</returns>
        internal static byte[]? Draw(string svg, double width, double height, string? tint)
        {
            if (s_outside.IsMatch(svg)) return null;
            using var source = new SKSvg();
            var picture = source.FromSvg(svg);
            if (picture == null || picture.CullRect.Width <= 0 || picture.CullRect.Height <= 0) return null;

            double shrink = Math.Min(1, MaxSide / Math.Max(1, Math.Max(width, height)));
            int w = Math.Max(1, (int)Math.Ceiling(width * shrink)), h = Math.Max(1, (int)Math.Ceiling(height * shrink));
            using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(bitmap))
            {
                canvas.Clear(SKColors.Transparent);
                float scale = Math.Min(w / picture.CullRect.Width, h / picture.CullRect.Height);
                canvas.Translate((w - picture.CullRect.Width * scale) / 2, (h - picture.CullRect.Height * scale) / 2);
                canvas.Scale(scale);
                canvas.Translate(-picture.CullRect.Left, -picture.CullRect.Top);
                using var paint = new SKPaint();
                if (tint != null) paint.ColorFilter = SKColorFilter.CreateBlendMode(SKColor.Parse(tint), SKBlendMode.SrcIn);
                canvas.SaveLayer(paint);
                canvas.DrawPicture(picture);
                canvas.Restore();
            }
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            using var into = new MemoryStream();
            data.SaveTo(into);
            return into.ToArray();
        }
    }
}
