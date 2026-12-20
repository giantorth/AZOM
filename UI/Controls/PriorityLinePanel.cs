using System;
using System.Windows;
using System.Windows.Controls;

namespace MozaControls
{
    /// <summary>
    /// One line: the first child at the left, the rest right-aligned. Short of
    /// room, children with a <see cref="ShrinkWidthProperty"/> (graphs) give up
    /// width first, sharing what's left in proportion to their full widths and
    /// dropping out below <see cref="MinShrinkWidth"/>; then the other
    /// right-hand children drop from the left; only then is the first child
    /// squeezed.
    /// </summary>
    public class PriorityLinePanel : Panel
    {
        private const double Epsilon = 0.5;

        /// <summary>A child's full width, before margins; unset (0) = fixed at its desired width.</summary>
        public static readonly DependencyProperty ShrinkWidthProperty =
            DependencyProperty.RegisterAttached("ShrinkWidth", typeof(double), typeof(PriorityLinePanel),
                new FrameworkPropertyMetadata(0.0,
                    FrameworkPropertyMetadataOptions.AffectsParentMeasure | FrameworkPropertyMetadataOptions.AffectsParentArrange));

        public static double GetShrinkWidth(UIElement element) => (double)element.GetValue(ShrinkWidthProperty);
        public static void SetShrinkWidth(UIElement element, double value) => element.SetValue(ShrinkWidthProperty, value);

        public static readonly DependencyProperty MinShrinkWidthProperty =
            DependencyProperty.Register(nameof(MinShrinkWidth), typeof(double), typeof(PriorityLinePanel),
                new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsArrange));

        /// <summary>Narrowest a shrinking child is shown, before margins.</summary>
        public double MinShrinkWidth
        {
            get => (double)GetValue(MinShrinkWidthProperty);
            set => SetValue(MinShrinkWidthProperty, value);
        }

        private double[] _slots = new double[0];
        private bool[] _dropped = new bool[0];

        private static double Margins(UIElement child) =>
            child is FrameworkElement fe ? fe.Margin.Left + fe.Margin.Right : 0;

        // Full width with margins for a shrinking child; 0 for a fixed one.
        private static double FullWidth(UIElement child)
        {
            double w = GetShrinkWidth(child);
            return w > 0 ? w + Margins(child) : 0;
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var children = InternalChildren;
            double want = 0, height = 0;
            for (int i = 0; i < children.Count; i++)
            {
                var child = children[i];
                double full = FullWidth(child);
                child.Measure(new Size(full > 0 ? full : double.PositiveInfinity, availableSize.Height));
                if (child.Visibility == Visibility.Collapsed) continue;
                want += full > 0 ? full : child.DesiredSize.Width;
                height = Math.Max(height, child.DesiredSize.Height);
            }
            // Everything else is gone: the first child takes what there is.
            if (children.Count > 0 && children[0].DesiredSize.Width > availableSize.Width)
            {
                children[0].Measure(availableSize);
                height = Math.Max(height, children[0].DesiredSize.Height);
            }
            return new Size(Math.Min(want, availableSize.Width), height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var children = InternalChildren;
            int n = children.Count;
            if (n == 0) return finalSize;
            double width = finalSize.Width, height = finalSize.Height;

            var lead = children[0];
            double leadWidth = Math.Min(lead.DesiredSize.Width, width);
            lead.Arrange(new Rect(0, 0, leadWidth, height));
            double room = width - leadWidth;

            if (_slots.Length < n)
            {
                _slots = new double[n];
                _dropped = new bool[n];
            }
            Array.Clear(_slots, 0, n);
            Array.Clear(_dropped, 0, n);

            // Fixed children are kept from the right until one doesn't fit; it
            // and everything left of it drop.
            int cut = 0;
            double used = 0;
            for (int i = n - 1; i >= 1; i--)
            {
                var child = children[i];
                if (child.Visibility == Visibility.Collapsed || FullWidth(child) > 0) continue;
                double w = child.DesiredSize.Width;
                if (used + w > room + Epsilon)
                {
                    cut = i;
                    break;
                }
                _slots[i] = w;
                used += w;
            }
            ShareShrinkers(children, cut, Math.Max(0, room - used));

            double x = width;
            for (int i = n - 1; i >= 1; i--)
            {
                x -= _slots[i];
                // A zero slot clips the child away.
                children[i].Arrange(new Rect(x, 0, _slots[i], height));
            }
            return finalSize;
        }

        // Shrinking children right of the cut share the spare width in proportion
        // to their full widths; while one would fall below MinShrinkWidth the
        // narrowest drops and the rest share again.
        private void ShareShrinkers(UIElementCollection children, int cut, double spare)
        {
            double min = MinShrinkWidth;
            while (true)
            {
                double total = 0;
                for (int i = cut + 1; i < children.Count; i++)
                    if (IsSharing(children[i], i)) total += FullWidth(children[i]);
                if (total <= 0) return;

                double scale = Math.Min(1, spare / total);
                int narrowest = -1;
                for (int i = cut + 1; i < children.Count; i++)
                {
                    var child = children[i];
                    if (!IsSharing(child, i)) continue;
                    double share = FullWidth(child) * scale;
                    _slots[i] = share;
                    if (share - Margins(child) < min - Epsilon && (narrowest < 0 || share < _slots[narrowest]))
                        narrowest = i;
                }
                if (narrowest < 0) return;
                _slots[narrowest] = 0;
                _dropped[narrowest] = true;
            }
        }

        private bool IsSharing(UIElement child, int index) =>
            child.Visibility != Visibility.Collapsed && FullWidth(child) > 0 && !_dropped[index];
    }
}
