using System;
using System.Windows;
using System.Windows.Controls;

namespace MozaControls
{
    /// <summary>
    /// Two independent stacks of equal width: visible children alternate left,
    /// right, so a taller child only pushes down its own column.
    /// </summary>
    public class TwoColumnStackPanel : Panel
    {
        public static readonly DependencyProperty ColumnGapProperty =
            DependencyProperty.Register(nameof(ColumnGap), typeof(double), typeof(TwoColumnStackPanel),
                new FrameworkPropertyMetadata(14.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

        public double ColumnGap
        {
            get => (double)GetValue(ColumnGapProperty);
            set => SetValue(ColumnGapProperty, value);
        }

        private double ColumnWidth(double width) => Math.Max(0, (width - ColumnGap) / 2);

        protected override Size MeasureOverride(Size availableSize)
        {
            double colWidth = double.IsInfinity(availableSize.Width)
                ? double.PositiveInfinity
                : ColumnWidth(availableSize.Width);
            double left = 0, right = 0, widest = 0;
            int index = 0;
            foreach (UIElement child in InternalChildren)
            {
                if (child.Visibility == Visibility.Collapsed) continue;
                child.Measure(new Size(colWidth, double.PositiveInfinity));
                if (index++ % 2 == 0) left += child.DesiredSize.Height;
                else right += child.DesiredSize.Height;
                widest = Math.Max(widest, child.DesiredSize.Width);
            }
            double width = widest * 2 + ColumnGap;
            if (!double.IsInfinity(availableSize.Width)) width = Math.Min(width, availableSize.Width);
            return new Size(width, Math.Max(left, right));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            double colWidth = ColumnWidth(finalSize.Width);
            double left = 0, right = 0;
            int index = 0;
            foreach (UIElement child in InternalChildren)
            {
                if (child.Visibility == Visibility.Collapsed) continue;
                double height = child.DesiredSize.Height;
                if (index++ % 2 == 0)
                {
                    child.Arrange(new Rect(0, left, colWidth, height));
                    left += height;
                }
                else
                {
                    child.Arrange(new Rect(colWidth + ColumnGap, right, colWidth, height));
                    right += height;
                }
            }
            return finalSize;
        }
    }
}
