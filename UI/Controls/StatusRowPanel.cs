using System;
using System.Windows;
using System.Windows.Controls;

namespace MozaControls
{
    /// <summary>Where a <see cref="StatusRowPanel"/> child goes.</summary>
    public enum StatusRowPlace
    {
        /// <summary>At the left; runs on to the next child that has content.</summary>
        Lead,
        /// <summary>Under the lead, or under everything where that leaves it too little width.</summary>
        Beneath,
        /// <summary>Against the next Right column, in the free space before it; shown only while that column is.</summary>
        BeforeNext,
        /// <summary>A column against the right edge.</summary>
        Right,
    }

    /// <summary>
    /// A Status-tab row. Its columns line up with the other rows' without the
    /// rows knowing of each other: their widths follow from the row's width
    /// alone, never its content. Once the lead is down to <see cref="LeadMin"/>,
    /// columns with a <see cref="MinColumnProperty"/> (graphs) shrink, then
    /// columns drop by <see cref="DropOrderProperty"/>.
    /// </summary>
    public class StatusRowPanel : Panel
    {
        public static readonly DependencyProperty PlaceProperty = Attached("Place", StatusRowPlace.Lead);
        public static StatusRowPlace GetPlace(UIElement element) => (StatusRowPlace)element.GetValue(PlaceProperty);
        public static void SetPlace(UIElement element, StatusRowPlace value) => element.SetValue(PlaceProperty, value);

        /// <summary>A column's full width, its gap included.</summary>
        public static readonly DependencyProperty ColumnProperty = Attached("Column", 0.0);
        public static double GetColumn(UIElement element) => (double)element.GetValue(ColumnProperty);
        public static void SetColumn(UIElement element, double value) => element.SetValue(ColumnProperty, value);

        /// <summary>Narrowest the column shrinks to; unset (0) = doesn't shrink.</summary>
        public static readonly DependencyProperty MinColumnProperty = Attached("MinColumn", 0.0);
        public static double GetMinColumn(UIElement element) => (double)element.GetValue(MinColumnProperty);
        public static void SetMinColumn(UIElement element, double value) => element.SetValue(MinColumnProperty, value);

        /// <summary>1 drops first; unset (0) = never drops.</summary>
        public static readonly DependencyProperty DropOrderProperty = Attached("DropOrder", 0);
        public static int GetDropOrder(UIElement element) => (int)element.GetValue(DropOrderProperty);
        public static void SetDropOrder(UIElement element, int value) => element.SetValue(DropOrderProperty, value);

        /// <summary>Room kept for the lead, a BeforeNext child's included.</summary>
        public static readonly DependencyProperty LeadMinProperty = Own(nameof(LeadMin));
        public double LeadMin
        {
            get => (double)GetValue(LeadMinProperty);
            set => SetValue(LeadMinProperty, value);
        }

        /// <summary>How much narrower this row is than the list's widest, e.g. for a tree indent.</summary>
        public static readonly DependencyProperty InsetProperty = Own(nameof(Inset));
        public double Inset
        {
            get => (double)GetValue(InsetProperty);
            set => SetValue(InsetProperty, value);
        }

        private static DependencyProperty Attached<T>(string name, T unset) =>
            DependencyProperty.RegisterAttached(name, typeof(T), typeof(StatusRowPanel),
                new FrameworkPropertyMetadata(unset, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

        private static DependencyProperty Own(string name) =>
            DependencyProperty.Register(name, typeof(double), typeof(StatusRowPanel),
                new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

        // Narrower than this, Beneath goes under the columns too.
        private const double MinBeneath = 320;

        private double[] _slots = new double[0];
        protected override Size MeasureOverride(Size availableSize)
        {
            var children = InternalChildren;
            double width = availableSize.Width;
            if (double.IsInfinity(width))
            {
                width = Math.Max(0, LeadMin - Inset);
                foreach (UIElement child in children) width += GetColumn(child);
            }
            SolveColumns(width);

            for (int i = 0; i < children.Count; i++)
            {
                var place = GetPlace(children[i]);
                if (place == StatusRowPlace.BeforeNext || place == StatusRowPlace.Right)
                    children[i].Measure(new Size(place == StatusRowPlace.Right ? _slots[i] : width, double.PositiveInfinity));
            }
            // The left side runs up to what those leave.
            double left = LeftWidth(width);
            foreach (UIElement child in children)
                if (GetPlace(child) == StatusRowPlace.Lead) child.Measure(new Size(left, double.PositiveInfinity));
            Heights(out double top, out double right);
            bool under = right <= top || left < MinBeneath;
            double beneath = 0;
            foreach (UIElement child in children)
            {
                if (GetPlace(child) != StatusRowPlace.Beneath) continue;
                child.Measure(new Size(under ? width : left, double.PositiveInfinity));
                beneath = Math.Max(beneath, child.DesiredSize.Height);
            }
            if (under && beneath > 0) top = Math.Max(top, right);
            return new Size(width, Math.Max(right, top + beneath));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var children = InternalChildren;
            double width = finalSize.Width, height = finalSize.Height;
            SolveColumns(width);
            double left = LeftWidth(width);
            Heights(out double top, out double right);
            bool under = right <= top || left < MinBeneath;
            double beneathTop = under ? Math.Max(top, right) : top;

            // Right to left, so a BeforeNext child comes after its column.
            double x = width;
            for (int i = children.Count - 1; i >= 0; i--)
            {
                var child = children[i];
                switch (GetPlace(child))
                {
                    case StatusRowPlace.Lead:
                        child.Arrange(new Rect(0, 0, left, top));
                        break;
                    case StatusRowPlace.Beneath:
                        child.Arrange(new Rect(0, beneathTop, under ? width : left, Math.Max(0, height - beneathTop)));
                        break;
                    case StatusRowPlace.BeforeNext:
                        double w = IsShown(i) ? child.DesiredSize.Width : 0;
                        child.Arrange(new Rect(x - w, 0, w, height));
                        break;
                    default:
                        // A zero slot clips the child away.
                        x -= _slots[i];
                        child.Arrange(new Rect(x, 0, _slots[i], height));
                        break;
                }
            }
            return finalSize;
        }

        // Of the lead, and of what's shown to its right.
        private void Heights(out double lead, out double right)
        {
            lead = right = 0;
            var children = InternalChildren;
            for (int i = 0; i < children.Count; i++)
            {
                var place = GetPlace(children[i]);
                double h = children[i].DesiredSize.Height;
                if (place == StatusRowPlace.Lead) lead = Math.Max(lead, h);
                else if (place != StatusRowPlace.Beneath && IsShown(i)) right = Math.Max(right, h);
            }
        }

        private void SolveColumns(double width)
        {
            var children = InternalChildren;
            int n = children.Count;
            if (_slots.Length != n) _slots = new double[n];

            int lastOrder = 0;
            foreach (UIElement child in children) lastOrder = Math.Max(lastOrder, GetDropOrder(child));

            double room = width + Inset - LeadMin;
            for (int dropped = 0; ; dropped++)
            {
                double full = 0, min = 0;
                foreach (UIElement child in children)
                {
                    if (IsDropped(child, dropped)) continue;
                    full += GetColumn(child);
                    min += Narrowest(child);
                }
                if (min > room && dropped < lastOrder) continue;

                double share = full > min ? Math.Max(0, Math.Min(1, (room - min) / (full - min))) : 0;
                for (int i = 0; i < n; i++)
                {
                    double narrowest = Narrowest(children[i]);
                    _slots[i] = IsDropped(children[i], dropped)
                        ? 0
                        : narrowest + (GetColumn(children[i]) - narrowest) * share;
                }
                return;
            }
        }

        private static bool IsDropped(UIElement child, int dropped)
        {
            int order = GetDropOrder(child);
            return order > 0 && order <= dropped;
        }

        private static double Narrowest(UIElement child)
        {
            double min = GetMinColumn(child);
            return min > 0 ? min : GetColumn(child);
        }

        // Has room and content.
        private bool IsShown(int i)
        {
            var children = InternalChildren;
            if (children[i].DesiredSize.Width <= 0) return false;
            if (GetPlace(children[i]) != StatusRowPlace.BeforeNext) return _slots[i] > 0;
            for (int j = i + 1; j < children.Count; j++)
                if (GetPlace(children[j]) == StatusRowPlace.Right) return _slots[j] > 0;
            return false;
        }

        // Up to the first thing shown on the right.
        private double LeftWidth(double width)
        {
            var children = InternalChildren;
            double x = width, left = width;
            for (int i = children.Count - 1; i >= 0; i--)
            {
                var place = GetPlace(children[i]);
                if (place == StatusRowPlace.Right) x -= _slots[i];
                else if (place != StatusRowPlace.BeforeNext) continue;
                if (IsShown(i)) left = place == StatusRowPlace.Right ? x : x - children[i].DesiredSize.Width;
            }
            return Math.Max(0, left);
        }
    }
}
