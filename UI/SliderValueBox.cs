using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Azom.UI
{
    // Turns a value TextBox into an editable, slider-bound entry box, with one
    // XAML attribute:
    //
    //   <TextBox Style="{StaticResource SliderValueEditBox}"
    //            ui:SliderValueBox.Slider="{Binding ElementName=FooSlider}"/>
    //
    // Focus strips the unit suffix ("1000 ms" -> "1000") and selects the digits.
    // Enter or blur parses the leading number, snaps it to the slider's step,
    // clamps it and pushes it to the slider — whose ValueChanged handler repaints
    // the canonical "{value}{suffix}" text and drives the hardware write. Unedited,
    // invalid or unchanged input restores the pre-edit text.
    public static class SliderValueBox
    {
        public static readonly DependencyProperty SliderProperty =
            DependencyProperty.RegisterAttached(
                "Slider", typeof(Slider), typeof(SliderValueBox),
                new PropertyMetadata(null, OnSliderChanged));

        public static void SetSlider(DependencyObject o, Slider value) => o.SetValue(SliderProperty, value);
        public static Slider GetSlider(DependencyObject o) => (Slider)o.GetValue(SliderProperty);

        // The canonical text on focus, restored when the entry changes nothing.
        private static readonly DependencyProperty OriginalTextProperty =
            DependencyProperty.RegisterAttached(
                "OriginalText", typeof(string), typeof(SliderValueBox), new PropertyMetadata(null));

        // The stripped text on focus: committed unedited, the box keeps the slider's
        // value, which may carry more decimals than it shows.
        private static readonly DependencyProperty FocusedTextProperty =
            DependencyProperty.RegisterAttached(
                "FocusedText", typeof(string), typeof(SliderValueBox), new PropertyMetadata(null));

        // Enter commits and moves focus off, which fires LostFocus: skip that one.
        private static readonly DependencyProperty SkipLostFocusProperty =
            DependencyProperty.RegisterAttached(
                "SkipLostFocus", typeof(bool), typeof(SliderValueBox), new PropertyMetadata(false));

        private static void OnSliderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not TextBox box) return;
            box.GotFocus -= OnGotFocus;
            box.KeyDown -= OnKeyDown;
            box.LostFocus -= OnLostFocus;
            if (e.NewValue is Slider)
            {
                box.GotFocus += OnGotFocus;
                box.KeyDown += OnKeyDown;
                box.LostFocus += OnLostFocus;
            }
        }

        private static void OnGotFocus(object sender, RoutedEventArgs e)
        {
            if (sender is not TextBox box) return;
            box.SetValue(SkipLostFocusProperty, false);
            string raw = box.Text ?? string.Empty;
            box.SetValue(OriginalTextProperty, raw);
            string numeric = ExtractNumericPrefix(raw);
            if (numeric != raw) box.Text = numeric;
            box.SetValue(FocusedTextProperty, box.Text);
            box.SelectAll();
        }

        private static void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter && e.Key != Key.Return) return;
            if (sender is TextBox box)
            {
                Apply(box);
                box.SetValue(SkipLostFocusProperty, true);
                // Off the box so the canonical re-formatted text shows.
                box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            }
            e.Handled = true;
        }

        private static void OnLostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is not TextBox box) return;
            if ((bool)box.GetValue(SkipLostFocusProperty))
            {
                box.SetValue(SkipLostFocusProperty, false);
                return;
            }
            Apply(box);
        }

        private static void Apply(TextBox box)
        {
            if (GetSlider(box) is not Slider slider) return;
            bool edited = box.Text != (string?)box.GetValue(FocusedTextProperty);
            box.SetValue(FocusedTextProperty, null);

            // The boxes render in the current culture, so accept ',' as well as '.'.
            string token = ExtractNumericPrefix(box.Text ?? string.Empty).Replace(',', '.');
            if (edited && double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                // Snap to the step, then clamp, so an off-step bound (Base Torque
                // Output's 2.75 Nm on an R5) stays reachable. A TickFrequency below 1
                // marks a fractional slider (Deadzone 0.01 kg, G-force travel 0.5 mm);
                // everything else snaps to whole numbers.
                double step = slider.TickFrequency > 0 && slider.TickFrequency < 1 ? slider.TickFrequency : 1.0;
                double target = Math.Max(slider.Minimum,
                    Math.Min(slider.Maximum, Math.Round(Math.Round(value / step) * step, 6)));
                if (slider.Value != target)
                {
                    // ValueChanged repaints the box with the canonical text.
                    slider.Value = target;
                    return;
                }
            }
            if (box.GetValue(OriginalTextProperty) is string orig) box.Text = orig;
        }

        // Leading numeric token — an optional sign and one decimal separator ('.' or
        // the ',' 8 of the shipped locales render), so "120 kph", "100%", " -3.5°",
        // "5,5 kg", "1100" all yield the digit portion. Empty when there is none.
        private static string ExtractNumericPrefix(string raw)
        {
            int i = 0, n = raw.Length;
            while (i < n && char.IsWhiteSpace(raw[i])) i++;
            int start = i;
            if (i < n && (raw[i] == '-' || raw[i] == '+')) i++;
            bool sawDot = false;
            while (i < n)
            {
                char c = raw[i];
                if (char.IsDigit(c)) { i++; continue; }
                if ((c == '.' || c == ',') && !sawDot) { sawDot = true; i++; continue; }
                break;
            }
            return (i > start) ? raw.Substring(start, i - start) : string.Empty;
        }
    }
}
