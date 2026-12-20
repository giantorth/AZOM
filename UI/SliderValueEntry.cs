using System;
using System.Globalization;
using System.Windows.Controls;
using System.Windows.Input;

namespace Azom.UI
{
    /// <summary>
    /// Keyed entry for a slider's value box: a <c>SliderValueEditBox</c> whose
    /// <c>Tag</c> is bound (ElementName) to its Slider, with GotFocus, KeyDown and
    /// LostFocus forwarded here. Focus strips the unit suffix; Enter or blur
    /// parses the number, snaps it to the slider's step and pushes it to the
    /// slider, whose ValueChanged handler repaints the canonical text and writes
    /// the device. One instance per settings surface, sharing that surface's
    /// suppressor.
    /// </summary>
    internal sealed class SliderValueEntry
    {
        private readonly EventSuppressor _suppressor;

        // Enter inside KeyDown also moves focus off the box, which then fires
        // LostFocus — we'd commit the same edit twice. Track the most-recent
        // KeyDown-commit so the immediately-following LostFocus is a no-op.
        private TextBox? _suppressLostFocusFor;

        // The focused box and its text on focus: committed unedited, it keeps
        // the slider's value, which may carry more decimals than it shows.
        private TextBox? _focusedBox;
        private string? _focusedText;

        public SliderValueEntry(EventSuppressor suppressor)
        {
            _suppressor = suppressor;
        }

        // Strips the unit suffix (e.g. "100%" → "100", "120 kph" → "120") and
        // selects the digits so the user can only edit the numeric portion. The
        // canonical "{value}{suffix}" form is restored by the slider's
        // ValueChanged handler on commit.
        public void GotFocus(object sender)
        {
            if (sender is not TextBox box) return;
            string raw = box.Text ?? string.Empty;
            string numeric = ExtractNumericPrefix(raw);
            if (numeric != raw) box.Text = numeric;
            box.SelectAll();
            _focusedBox = box;
            _focusedText = box.Text;
        }

        // Enter parses the input and pushes it back to the paired slider — which
        // then fires its existing ValueChanged → hardware-write pipeline.
        public void KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter && e.Key != Key.Return) return;
            var box = sender as TextBox;
            Apply(box);
            _suppressLostFocusFor = box;
            // Move focus off so the user sees the canonical re-formatted text.
            box?.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            e.Handled = true;
        }

        public void LostFocus(object sender)
        {
            var box = sender as TextBox;
            if (box != null && box == _suppressLostFocusFor)
            {
                _suppressLostFocusFor = null;
                return;
            }
            Apply(box);
        }

        private void Apply(TextBox? box)
        {
            if (box == null || box.Tag is not Slider slider) return;
            bool edited = box != _focusedBox || box.Text != _focusedText;
            _focusedBox = null;
            _focusedText = null;

            // The boxes render in the current culture, so accept ',' as well as '.'.
            string token = ExtractNumericPrefix(box.Text ?? string.Empty).Replace(',', '.');
            bool parsed = double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture,
                                          out double parsedValue);

            // Target slider value:
            //   • Valid input → parse result snapped to the slider's step, then
            //     clamped, so an off-step bound (Base Torque Output's 2.75 Nm on an
            //     R5) stays reachable. A TickFrequency below 1 marks a fractional
            //     slider (Deadzone 0.01 kg, G-force travel 0.5 mm); everything else
            //     snaps to whole numbers.
            //   • Unedited, empty or invalid input → keep the current slider
            //     value; the bump dance below still fires ValueChanged so the
            //     canonical text gets repainted.
            double step = slider.TickFrequency > 0 && slider.TickFrequency < 1 ? slider.TickFrequency : 1.0;
            double target = parsed && edited
                ? Math.Max(slider.Minimum, Math.Min(slider.Maximum, Math.Round(Math.Round(parsedValue / step) * step, 6)))
                : slider.Value;

            // ValueChanged is only raised when Value actually changes. If our
            // target matches the current value (same number re-typed or invalid
            // input), force a fire via a tiny bump-and-snap with the event
            // suppressor active for the bumped value — the snap-back assignment
            // then runs the handler and repaints the canonical text.
            if (slider.Value == target)
            {
                double offset = (target < slider.Maximum) ? target + 0.0001 : target - 0.0001;
                using (_suppressor.Begin()) slider.Value = offset;
            }
            slider.Value = target;
        }

        // Leading numeric token — accepts an optional sign and a single decimal
        // separator ('.' or the comma 8 of the shipped locales render), so
        // "120 kph", "100%", " -3.5°", "5,5 kg", "1100" all parse to the digit
        // portion. Empty string when no numeric prefix is present.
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
