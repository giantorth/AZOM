using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace MozaControls
{
    /// <summary>A circled "?" after a setting; hovering it shows <see cref="Text"/>.</summary>
    public class HelpTip : Border
    {
        private const double Diameter = 16;
        private const double TipMaxWidth = 320;

        private readonly TextBlock _mark = new TextBlock
        {
            Text = "?",
            Style = null,
            FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        // No style of its own, so it takes the tooltip's colours.
        private readonly TextBlock _tip = new TextBlock { Style = null, TextWrapping = TextWrapping.Wrap, MaxWidth = TipMaxWidth };

        public HelpTip()
        {
            Width = Height = Diameter;
            CornerRadius = new CornerRadius(Diameter / 2);
            BorderThickness = new Thickness(1);
            VerticalAlignment = VerticalAlignment.Center;
            // Hoverable between the strokes too.
            Background = Brushes.Transparent;
            Child = _mark;
            ToolTip = new ToolTip { Content = _tip };
            ToolTipService.SetInitialShowDelay(this, 150);
            ToolTipService.SetShowDuration(this, 60000);
            SetTone("TextMutedBrush");
            MouseEnter += (_, __) => SetTone("CyanBrush");
            MouseLeave += (_, __) => SetTone("TextMutedBrush");
        }

        public static readonly DependencyProperty TextProperty =
            DependencyProperty.Register(nameof(Text), typeof(string), typeof(HelpTip),
                new PropertyMetadata("", (d, e) => ((HelpTip)d).OnTextChanged()));

        public string Text
        {
            get => (string)GetValue(TextProperty);
            set => SetValue(TextProperty, value);
        }

        private void OnTextChanged()
        {
            _tip.Text = Text;
            AutomationProperties.SetHelpText(this, Text ?? "");
        }

        private void SetTone(string brushKey)
        {
            SetResourceReference(BorderBrushProperty, brushKey);
            _mark.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        }
    }
}
