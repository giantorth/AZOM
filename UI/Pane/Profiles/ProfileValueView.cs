using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Azom.Resources;
using Azom.Settings;
using Azom.Settings.Catalog;
using Newtonsoft.Json.Linq;

namespace Azom.UI
{
    /// <summary>Draws a row's stored value as what it is: a curve, bars, colours, a table or text.</summary>
    internal sealed class ProfileValueView
    {
        private const double GraphWidth = 260, GraphHeight = 120;
        private readonly FrameworkElement _owner;

        /// <param name="owner">Element whose resources supply the styles.</param>
        public ProfileValueView(FrameworkElement owner) { _owner = owner; }

        private Brush Themed(string key) => _owner.TryFindResource(key) as Brush ?? Brushes.Gray;

        private TextBlock Text(string text, string brush) => new TextBlock
        {
            Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Foreground = Themed(brush),
            FontFamily = _owner.TryFindResource("FontMono") as FontFamily ?? new FontFamily("Consolas"), FontSize = 13,
        };

        /// <param name="against">Compared with this: a table leaves out what both have alike.</param>
        public UIElement Build(ProfileRow row, object profile, object? against = null)
        {
            var s = row.Settings[0];
            var raw = s.Get(profile);
            if (raw != null && raw.Type != JTokenType.Null)
            {
                var (value, one) = (s.Value, raw);
                if (value is MappedValue m && m.One(raw) is (CatalogValue inner, JToken single)) (value, one) = (inner, single);
                if (value is ColorValue) return Swatches(new[] { Rgb(one) });
                if (value is ListValue { Item: ColorValue } lights) return Swatches(Colours(lights, one));
                if (value is TableValue table) return Table(table, one, against == null ? null : s.Get(against));
                if (value is ListValue { Item: NumberValue } numbers && one is JArray points)
                {
                    if (s.Id == "base.equalizer") return Bars(numbers, points);
                    if (Curve(s, raw, points, row, profile) is UIElement curve) return curve;
                }
                if (s.Id.StartsWith("shifter.sgp_light", StringComparison.Ordinal)) return Named(s, one);
            }
            return ProfileText.Of(row, profile) is string text ? Text(text, "CyanBrush")
                : Text(Strings.Label_ProfileNotSet + (ProfileText.OnDevice(row) is string held ? $" ({held})" : ""), "TextFaintBrush");
        }

        // ===== Colours =====

        private static Color? Rgb(JToken raw) => (long)raw is long v && v >= 0 ? Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v) : (Color?)null;

        private static IEnumerable<Color?> Colours(ListValue list, JToken raw)
        {
            var items = (raw as JArray) ?? new JArray();
            return Enumerable.Range(0, list.Length()).Select(i => i < items.Count ? Rgb(items[i]) : null);
        }

        private UIElement Swatches(IEnumerable<Color?> colours)
        {
            var panel = new WrapPanel();
            foreach (var c in colours)
                panel.Children.Add(new Border
                {
                    Width = 20, Height = 20, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 2, 4, 2),
                    BorderThickness = new Thickness(1), BorderBrush = Themed("BorderBrightBrush"),
                    Background = c is Color known ? new SolidColorBrush(known) : Brushes.Transparent,
                    ToolTip = c is Color shown ? $"#{shown.R:X2}{shown.G:X2}{shown.B:X2}" : Strings.Label_ProfileNotSet,
                });
            return panel;
        }

        private UIElement Named(CatalogSetting s, JToken raw)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            int i = (int)raw;
            if (i >= 0 && i < ShifterSettingsPanel.ShifterPaletteRgb.Length)
            {
                var (r, g, b) = ShifterSettingsPanel.ShifterPaletteRgb[i];
                panel.Children.Add(Swatches(new Color?[] { Color.FromRgb(r, g, b) }));
            }
            panel.Children.Add(Text(ProfileText.Of(s.Value, raw) ?? "", "CyanBrush"));
            return panel;
        }

        // ===== Graphs =====

        private UIElement? Curve(CatalogSetting s, JToken raw, JArray y, ProfileRow row, object profile)
        {
            double[] ys = y.Select(v => (double)v).ToArray();
            double[]? xs = null;
            double end = -1;
            bool fromZero = true;
            if (s.Id == "base.ffb_curve_output")
            {
                // Both ends of the axis come from the other setting.
                if (!(profile is IBaseTabFields b)) return null;
                xs = new double[] { b.FfbCurveX1, b.FfbCurveX2, b.FfbCurveX3, b.FfbCurveX4, 100 };
                if (xs.Any(x => x < 0)) xs = new double[] { 20, 40, 60, 80, 100 };
            }
            else if (s.Id.EndsWith("feel_curve", StringComparison.Ordinal) && raw is JObject feel)
            {
                int n = ys.Length;
                xs = (feel["x"] as JArray)?.Select(v => (double)v).ToArray();
                if (xs?.Length != n) xs = Enumerable.Range(1, n).Select(i => 100.0 * i / (n + 1)).ToArray();
                end = (double?)feel["end"] ?? -1;
                if (end < 0) end = 100;
            }
            else if (s.Id.EndsWith("curve", StringComparison.Ordinal) && ys.Length == 5) xs = new double[] { 20, 40, 60, 80, 100 };
            if (xs == null || ys.Any(v => v < 0)) return null;

            var points = xs.Zip(ys, (px, py) => new Point(px, py)).ToList();
            if (fromZero) points.Insert(0, new Point(0, 0));
            if (end >= 0) points.Add(new Point(100, end));
            var canvas = Graph();
            Point At(Point p) => new Point(p.X / 100 * GraphWidth, GraphHeight - Math.Max(0, Math.Min(100, p.Y)) / 100 * GraphHeight);
            canvas.Children.Add(new Polyline
            {
                Points = new PointCollection(points.Select(At)), Stroke = Themed("CyanBrush"), StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round,
            });
            foreach (var p in points.Skip(1))
            {
                var at = At(p);
                var dot = new Ellipse { Width = 7, Height = 7, Fill = Themed("CyanBrush"), ToolTip = $"{p.X:0.#} → {p.Y:0.#}" };
                Canvas.SetLeft(dot, at.X - 3.5);
                Canvas.SetTop(dot, at.Y - 3.5);
                canvas.Children.Add(dot);
            }
            return Framed(canvas, string.Join("  ", ys.Select(v => v.ToString("0.#", CultureInfo.CurrentCulture))));
        }

        private UIElement Bars(ListValue list, JArray raw)
        {
            var registers = raw.Count > 6 ? BaseSettingCatalog.Eq10FreqOrderRegisters : new[] { 0, 1, 2, 3, 4, 5 };
            var canvas = Graph();
            // Top of the graph: the most any band goes to.
            double max = Math.Max(100, Enumerable.Range(0, raw.Count).Max(i => ((list.ItemAt?.Invoke(i) ?? list.Item) as NumberValue)?.Max() ?? 100));
            double slot = GraphWidth / raw.Count;
            for (int i = 0; i < raw.Count; i++)
            {
                double v = (double)raw[i];
                string name = BaseSettingCatalog.EqRegisterFrequencies[registers[i]] + " Hz";
                if (v < 0) continue;
                double h = Math.Max(1, v / max * GraphHeight);
                var bar = new Rectangle { Width = slot * 0.6, Height = h, Fill = Themed("CyanBrush"), Opacity = 0.75, ToolTip = $"{name}: {v:0} %" };
                Canvas.SetLeft(bar, slot * (i + 0.2));
                Canvas.SetTop(bar, GraphHeight - h);
                canvas.Children.Add(bar);
            }
            // 100 % leaves the band as the game sends it.
            double even = GraphHeight - 100 / max * GraphHeight;
            canvas.Children.Add(new Line { X1 = 0, X2 = GraphWidth, Y1 = even, Y2 = even, Stroke = Themed("AmberBrush"), StrokeDashArray = new DoubleCollection { 4, 3 }, Opacity = 0.85 });

            var labels = new Grid { Width = GraphWidth };
            for (int i = 0; i < raw.Count; i++)
            {
                labels.ColumnDefinitions.Add(new ColumnDefinition());
                var cell = new StackPanel();
                var hz = Text(BaseSettingCatalog.EqRegisterFrequencies[registers[i]].ToString(), "TextFaintBrush");
                var pct = Text((double)raw[i] < 0 ? "–" : ((double)raw[i]).ToString("0"), "CyanBrush");
                foreach (var t in new[] { pct, hz })
                {
                    t.FontSize = 10.5;
                    t.TextAlignment = TextAlignment.Center;
                    cell.Children.Add(t);
                }
                Grid.SetColumn(cell, i);
                labels.Children.Add(cell);
            }
            return Framed(canvas, null, labels);
        }

        private Canvas Graph()
        {
            var canvas = new Canvas { Width = GraphWidth, Height = GraphHeight, Background = Brushes.Transparent };
            for (int i = 1; i < 5; i++)
            {
                double x = GraphWidth * i / 5, y = GraphHeight * i / 5;
                canvas.Children.Add(new Line { X1 = x, X2 = x, Y1 = 0, Y2 = GraphHeight, Stroke = Themed("BorderBrush"), StrokeThickness = 1 });
                canvas.Children.Add(new Line { X1 = 0, X2 = GraphWidth, Y1 = y, Y2 = y, Stroke = Themed("BorderBrush"), StrokeThickness = 1 });
            }
            return canvas;
        }

        private UIElement Framed(Canvas graph, string? caption, UIElement? below = null)
        {
            var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 4) };
            panel.Children.Add(new Border
            {
                Background = Themed("BgDeepBrush"), BorderBrush = Themed("BorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6), Child = graph,
            });
            if (below is FrameworkElement b)
            {
                b.Margin = new Thickness(7, 3, 7, 0);
                panel.Children.Add(b);
            }
            if (caption != null)
            {
                var t = Text(caption, "CyanBrush");
                t.Margin = new Thickness(7, 3, 0, 0);
                panel.Children.Add(t);
            }
            return panel;
        }

        // ===== Tables =====

        private UIElement Table(TableValue table, JToken raw, JToken? against)
        {
            var alike = against == null || against.Type == JTokenType.Null ? new List<(string Name, JToken Raw)>() : table.Rows(against).ToList();
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MaxWidth = 220 });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            int i = 0;
            foreach (var (name, value) in table.Rows(raw).Where(r => !alike.Any(a => a.Name == r.Name && JToken.DeepEquals(a.Raw, r.Raw))))
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var key = Text(name, "TextDimBrush");
                key.Margin = new Thickness(0, 1, 14, 1);
                var text = Text(ProfileText.Of(table.Item, value) ?? "–", "CyanBrush");
                text.Margin = new Thickness(0, 1, 0, 1);
                Grid.SetRow(key, i);
                Grid.SetRow(text, i++);
                Grid.SetColumn(text, 1);
                grid.Children.Add(key);
                grid.Children.Add(text);
            }
            return grid;
        }
    }
}
