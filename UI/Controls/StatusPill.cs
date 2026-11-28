using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace MozaControls
{
    /// <summary>Dot colour of a <see cref="StatusPill"/>.</summary>
    public enum StatusTone { Muted, Green, Cyan, Amber, Red }

    /// <summary>
    /// Rounded status pill: a coloured dot and a short state text. Uses the
    /// theme's brushes where present (plugin tab), else the same colours
    /// (ShakeIt editor).
    /// </summary>
    public class StatusPill : Border
    {
        private static readonly Brush GreenFallback = Frozen(0x39, 0xFF, 0x88);
        private static readonly Brush CyanFallback = Frozen(0x00, 0xE5, 0xFF);
        private static readonly Brush AmberFallback = Frozen(0xFF, 0xB8, 0x4D);
        private static readonly Brush RedFallback = Frozen(0xFF, 0x55, 0x66);
        private static readonly Brush MutedFallback = Frozen(0x6A, 0x73, 0x7C);

        private readonly Ellipse _dot = new Ellipse
        {
            Width = 8,
            Height = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        private readonly TextBlock _text = new TextBlock { VerticalAlignment = VerticalAlignment.Center };

        public StatusPill()
        {
            CornerRadius = new CornerRadius(999);
            BorderThickness = new Thickness(1);
            Padding = new Thickness(10, 2, 10, 2);
            VerticalAlignment = VerticalAlignment.Center;
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(_dot);
            row.Children.Add(_text);
            Child = row;
        }

        public void Show(string text, StatusTone tone)
        {
            _text.Text = text;
            _dot.Fill = tone switch
            {
                StatusTone.Green => ThemeBrush("GreenBrush", GreenFallback),
                StatusTone.Cyan => ThemeBrush("CyanBrush", CyanFallback),
                StatusTone.Amber => ThemeBrush("AmberBrush", AmberFallback),
                StatusTone.Red => ThemeBrush("RedBrush", RedFallback),
                _ => ThemeBrush("TextMutedBrush", MutedFallback),
            };
        }

        private Brush ThemeBrush(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

        private static Brush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}
