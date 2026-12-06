using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Azom.UI;

namespace Azom.Devices.Ui
{
    /// <summary>
    /// Points a device page's SimHub <c>ProfileList</c> at that device's own profile
    /// store. Called from the page's refresh tick: the store can appear later (first
    /// seen device) or change (a generic wheel page following a hot-swap, Clear
    /// settings replacing the registry), and rebinding only on a reference change
    /// keeps the tick from churning the combo. Also lays out ProfileLists outside
    /// SimHub's own pages (the plugin pane's top bar too).
    /// </summary>
    internal static class DeviceProfileSelector
    {
        internal static void Bind(FrameworkElement row, FrameworkElement list, object? store)
        {
            FlattenMargin(list);

            if (!ReferenceEquals(list.DataContext, store))
            {
                // ProfileList wires its inner combobox on DataContext change; clear first
                // so a same-type store swap still rebinds (as SettingsControl does).
                list.DataContext = null;
                list.DataContext = store;
            }
            var vis = store != null ? Visibility.Visible : Visibility.Collapsed;
            if (row.Visibility != vis) row.Visibility = vis;
        }

        // ProfileList's root wrapper carries a 30,15,30,0 margin sized for SimHub's
        // own pages; drop it so the list sits flush beside our controls.
        internal static void FlattenMargin(FrameworkElement list)
        {
            if (list is ContentControl cc && cc.Content is FrameworkElement inner
                && inner.Margin != default)
                inner.Margin = default;
        }

        /// <summary>
        /// Keeps <paramref name="beside"/> (top-aligned, a sibling of
        /// <paramref name="list"/>) vertically centred on the list's dropdown
        /// rather than on the whole list, whose links row sits below it.
        /// </summary>
        internal static void CenterOnDropdown(FrameworkElement beside, FrameworkElement list)
        {
            void Align(object sender, SizeChangedEventArgs e)
            {
                if (beside.ActualHeight <= 0
                    || !(VisualTreeHelper.GetParent(beside) is UIElement row)) return;
                var combo = UiHelpers.FindDescendant<ComboBox>(list);
                if (combo == null || combo.ActualHeight <= 0) return;

                double center = combo.TranslatePoint(new Point(0, combo.ActualHeight / 2), row).Y;
                double top = Math.Max(0, Math.Round(center - beside.ActualHeight / 2));
                var m = beside.Margin;
                if (m.Top != top) beside.Margin = new Thickness(m.Left, top, m.Right, m.Bottom);
            }
            // The list resizes with its dropdown and when its margin is flattened.
            list.SizeChanged += Align;
            beside.SizeChanged += Align;
        }
    }
}
