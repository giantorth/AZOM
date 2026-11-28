using System;
using System.Windows;
using System.Windows.Controls;

namespace MozaControls
{
    /// <summary>
    /// Asks for no width of its own, so wrapping content (a status line) wraps
    /// to the width its siblings set instead of widening an Auto column.
    /// </summary>
    public class ArrangedWidthDecorator : Decorator
    {
        private double _width;

        protected override Size MeasureOverride(Size constraint)
        {
            var child = Child;
            if (child == null) return new Size();
            // Unknown until the first arrange: measure unwrapped, then again at the real width.
            double width = _width > 0 ? Math.Min(_width, constraint.Width) : constraint.Width;
            child.Measure(new Size(width, constraint.Height));
            return new Size(0, child.DesiredSize.Height);
        }

        protected override Size ArrangeOverride(Size arrangeSize)
        {
            if (Math.Abs(arrangeSize.Width - _width) > 0.5)
            {
                _width = arrangeSize.Width;
                InvalidateMeasure();
            }
            Child?.Arrange(new Rect(arrangeSize));
            return arrangeSize;
        }
    }
}
