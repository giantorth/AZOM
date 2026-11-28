using System.Windows;
using System.Windows.Media;

namespace MozaControls
{
    /// <summary>Header icon for an Expander styled by MozaExpander (Themes/MozaTheme.xaml).</summary>
    public static class ExpanderIcon
    {
        public static readonly DependencyProperty IconProperty =
            DependencyProperty.RegisterAttached("Icon", typeof(Geometry), typeof(ExpanderIcon),
                new PropertyMetadata(null));

        public static Geometry? GetIcon(DependencyObject obj) => (Geometry?)obj.GetValue(IconProperty);

        public static void SetIcon(DependencyObject obj, Geometry? value) => obj.SetValue(IconProperty, value);
    }
}
