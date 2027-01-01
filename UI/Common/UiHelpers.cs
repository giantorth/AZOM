using System.Windows.Controls;
using System.Windows.Data;

namespace Azom.UI
{
    /// <summary>
    /// Shared static helpers used by the plugin-level <see cref="SettingsControl"/>
    /// and per-device settings codebehinds. Kept stateless so each can call them
    /// without holding back-references.
    /// </summary>
    internal static class UiHelpers
    {
        /// <summary>A load-cell reading in N as Pit House shows it in kg
        /// (it divides by 9.8).</summary>
        public static double PitHouseKg(double newtons) => newtons / 9.8;

        /// <summary>A size as B, KB, MB or GB.</summary>
        public static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("F0") + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024)).ToString("F1") + " MB";
            return (bytes / (1024.0 * 1024 * 1024)).ToString("F2") + " GB";
        }

        public static double Clamp(double value, double min, double max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        public static void SetComboSafe(ComboBox combo, int index)
        {
            if (index >= 0 && index < combo.Items.Count)
                combo.SelectedIndex = index;
        }

        /// <summary>Overload for any <see cref="Selector"/> (covers ListBox-derived
        /// SegmentedControl + ComboBox in one call site). Clamps to valid range,
        /// no-op outside bounds — matches the ComboBox overload's semantics.</summary>
        public static void SetComboSafe(System.Windows.Controls.Primitives.Selector selector, int index)
        {
            if (index >= 0 && index < selector.Items.Count)
                selector.SelectedIndex = index;
        }

        /// <summary>Write the canonical text into a slider's value box, but
        /// don't trample what the user is currently typing — focused boxes own
        /// their content until the user commits via Enter or LostFocus. The
        /// 500-ms refresh tick used to clobber keystrokes here without this
        /// guard.</summary>
        public static void SetValueText(TextBox box, string text)
        {
            if (box.IsKeyboardFocused) return;
            box.Text = text;
        }

        /// <summary>Set slider value (clamped) and paint a "%" label.</summary>
        public static void SetSliderPercent(Slider slider, TextBox label, double value, double min, double max)
        {
            double shown = Clamp(value, min, max);
            slider.Value = shown;
            SetValueText(label, $"{shown:F0}%");
        }

        /// <summary>Pit House's output-curve presets, [Y1..Y5] at X 20/40/60/80/100: Linear,
        /// S Curve, Exponential, Parabolic. Shared by the pedals, handbrake, FFB curve and
        /// mBooster output curve.</summary>
        public static readonly int[][] CurvePresets =
        {
            new[] { 20, 40,  60,  80, 100 }, // Linear
            new[] {  8, 24,  76,  92, 100 }, // S Curve
            new[] {  6, 14,  28,  54, 100 }, // Exponential
            new[] { 46, 72,  86,  94, 100 }, // Parabolic
        };

        /// <summary>Append one sample to a rolling trace buffer, trimming it to <paramref name="capacity"/>.</summary>
        public static void PushSample(System.Collections.ObjectModel.ObservableCollection<double> samples, double value, int capacity)
        {
            samples.Add(value);
            while (samples.Count > capacity)
                samples.RemoveAt(0);
        }

        /// <summary>Set a hidden data-store slider (the backing store of a curve/EQ editor), clamped.</summary>
        public static void SetDataSlider(Slider slider, int value, int min, int max)
            => slider.Value = (int)Clamp(value, min, max);

        // Two-way bind a MozaCurveEditor's YN dependency properties to the
        // corresponding slider's Value. Accepts 5 sliders (curve mode), 6
        // (legacy equalizer mode) or 10 (10-band equalizer).
        public static void BindEditorToSliders(MozaControls.MozaCurveEditor editor, Slider[] sliders)
        {
            if (editor == null || sliders == null || sliders.Length < 5) return;
            var ys = new[] {
                MozaControls.MozaCurveEditor.Y1Property, MozaControls.MozaCurveEditor.Y2Property,
                MozaControls.MozaCurveEditor.Y3Property, MozaControls.MozaCurveEditor.Y4Property,
                MozaControls.MozaCurveEditor.Y5Property, MozaControls.MozaCurveEditor.Y6Property,
                MozaControls.MozaCurveEditor.Y7Property, MozaControls.MozaCurveEditor.Y8Property,
                MozaControls.MozaCurveEditor.Y9Property, MozaControls.MozaCurveEditor.Y10Property };
            int n = System.Math.Min(sliders.Length, ys.Length);
            for (int i = 0; i < n; i++)
                BindingOperations.SetBinding(editor, ys[i], SliderValueBinding(sliders[i]));
        }

        // Two-way bind a MozaCurveEditor's X dependency properties to sliders —
        // only meaningful when the editor has AllowHorizontalDrag="True". Accepts
        // 6 sliders (mBooster Pedal Feel — all nodes draggable) or 4 (the
        // wheelbase FFB curve, whose last node is pinned
        // at input=100 via LockLastNodeX so X5 keeps its DP default).
        // Horizontal drag isn't offered on the 6-band EQ.
        public static void BindEditorXToSliders(MozaControls.MozaCurveEditor editor, Slider[] sliders)
        {
            if (editor == null || sliders == null || sliders.Length < 4) return;
            var xs = new[] {
                MozaControls.MozaCurveEditor.X1Property, MozaControls.MozaCurveEditor.X2Property,
                MozaControls.MozaCurveEditor.X3Property, MozaControls.MozaCurveEditor.X4Property,
                MozaControls.MozaCurveEditor.X5Property, MozaControls.MozaCurveEditor.X6Property };
            int n = System.Math.Min(sliders.Length, xs.Length);
            for (int i = 0; i < n; i++)
                BindingOperations.SetBinding(editor, xs[i], SliderValueBinding(sliders[i]));
        }

        // Two-way bind a 6-node EndpointRangeMode editor's first and last X.
        public static void BindEditorEndpointXToSliders(MozaControls.MozaCurveEditor editor, Slider start, Slider end)
        {
            if (editor == null || start == null || end == null) return;
            BindingOperations.SetBinding(editor, MozaControls.MozaCurveEditor.X1Property, SliderValueBinding(start));
            BindingOperations.SetBinding(editor, MozaControls.MozaCurveEditor.X6Property, SliderValueBinding(end));
        }

        private static Binding SliderValueBinding(Slider source) => new Binding(nameof(Slider.Value))
        {
            Source = source,
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        };

        /// <summary>
        /// True when <paramref name="text"/> begins with the literal prefix of a
        /// composite-format string (everything before its first <c>{</c>
        /// placeholder). Used by status-text state machines that previously did
        /// <c>Text.StartsWith("English literal")</c> — that broke once the status
        /// was localized, so we compare against the active culture's format prefix
        /// instead. Format strings with no placeholder compare against the whole
        /// string.
        /// </summary>
        public static bool StatusMatchesFormatPrefix(string text, string format)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(format)) return false;
            int brace = format.IndexOf('{');
            string prefix = brace >= 0 ? format.Substring(0, brace) : format;
            return prefix.Length > 0 && text.StartsWith(prefix, System.StringComparison.Ordinal);
        }

        /// <summary>
        /// Open a URL via the OS shell: the default browser on Windows; under
        /// Wine/Proton winebrowser forwards it to the host's xdg-open.
        /// </summary>
        public static void OpenExternalUrl(string url)
        {
            try
            {
                // The returned Process (when any) is an unmanaged handle — dispose it.
                using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true,
                })) { }
            }
            catch (System.Exception ex)
            {
                MozaLog.Warn($"[AZOM] failed to open {url}: {ex.Message}");
            }
        }

        /// <summary>Depth-first visual-tree search for the first <typeparamref name="T"/>
        /// under <paramref name="root"/>, matching <paramref name="name"/> when given.</summary>
        public static T? FindDescendant<T>(System.Windows.DependencyObject root, string? name = null)
            where T : System.Windows.FrameworkElement
        {
            int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
                if (child is T fe && (name == null || fe.Name == name)) return fe;
                var nested = FindDescendant<T>(child, name);
                if (nested != null) return nested;
            }
            return null;
        }

        /// <summary>
        /// Case-insensitive comparer that orders embedded digit runs by VALUE,
        /// so "Rally V2" sorts before "Rally V10" instead of after it. Dashboard
        /// names are overwhelmingly "&lt;car or series&gt; &lt;number&gt;", which
        /// plain string ordering shuffles in exactly the way people notice.
        /// Ties break on the ordinal comparison so the order is total and stable.
        /// </summary>
        public static readonly System.Collections.Generic.IComparer<string> NaturalNameComparer
            = new NaturalComparer();

        private sealed class NaturalComparer : System.Collections.Generic.IComparer<string>
        {
            public int Compare(string? a, string? b)
            {
                if (ReferenceEquals(a, b)) return 0;
                if (a == null) return -1;
                if (b == null) return 1;

                int i = 0, j = 0;
                while (i < a.Length && j < b.Length)
                {
                    bool da = char.IsDigit(a[i]), db = char.IsDigit(b[j]);
                    if (da && db)
                    {
                        // Compare the whole digit runs numerically. Leading zeros
                        // are skipped first so "007" and "7" compare equal here
                        // and fall through to the ordinal tiebreak below.
                        int si = i, sj = j;
                        while (si < a.Length && a[si] == '0') si++;
                        while (sj < b.Length && b[sj] == '0') sj++;
                        int ei = si; while (ei < a.Length && char.IsDigit(a[ei])) ei++;
                        int ej = sj; while (ej < b.Length && char.IsDigit(b[ej])) ej++;
                        int la = ei - si, lb = ej - sj;
                        if (la != lb) return la - lb;          // longer run = bigger number
                        for (int k = 0; k < la; k++)
                        {
                            int d = a[si + k] - b[sj + k];
                            if (d != 0) return d;
                        }
                        i = ei; j = ej;
                        continue;
                    }
                    if (da != db) return da ? -1 : 1;          // digits before letters
                    int c = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j]));
                    if (c != 0) return c;
                    i++; j++;
                }
                if (i < a.Length) return 1;
                if (j < b.Length) return -1;
                return string.CompareOrdinal(a, b);
            }
        }
    }
}
