using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Azom.UI
{
    /// <summary>
    /// What every device page does around its content: a 500 ms refresh tick that runs
    /// only while the page is loaded (a failing tick is logged once per distinct error),
    /// and the activity hook that keeps auto-standby from firing while the user works
    /// on it. Extra Loaded/Unloaded steps stay on the page.
    /// </summary>
    internal sealed class DevicePageHost
    {
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        private readonly Action _refresh;
        private readonly string _label;

        /// <param name="refreshOnLoad">Refresh at once on Loaded, so the page settles
        /// before its first paint rather than a tick later.</param>
        public DevicePageHost(UserControl page, Func<AzomPlugin?> plugin, string label, Action refresh, bool refreshOnLoad = false)
        {
            _refresh = refresh;
            _label = label;
            _timer.Tick += (_, __) => RefreshNow();
            page.Loaded += (_, __) =>
            {
                if (_timer.IsEnabled) return;
                _timer.Start();
                if (refreshOnLoad) RefreshNow();
            };
            page.Unloaded += (_, __) => _timer.Stop();
            UserActivity.Track(page, plugin);
        }

        public void RefreshNow()
        {
            try { _refresh(); }
            catch (Exception ex) { MozaLog.DebugIfChanged("ui-tick-" + _label, $"[AZOM] {_label} page tick failed: {ex}"); }
        }
    }

    /// <summary>A SimHub device page that holds device tabs of the plugin pane.</summary>
    internal interface IDeviceTabPage
    {
        /// <summary>Land on that tab, now or once the page shows it.</summary>
        void ShowTab(DeviceStatusTab tab);
    }

    /// <summary>
    /// A page's TabControl that lands on the user's last pick whenever that tab is
    /// visible, else on the first visible default. A collapsed TabItem keeps showing its
    /// content while selected, so the page calls <see cref="EnsureVisibleSelected"/>
    /// whenever tab visibility may have changed.
    /// </summary>
    internal sealed class PreferredTab
    {
        private readonly TabControl _tabs;
        private readonly TabItem[] _defaults;
        private readonly TabItem? _lastResort;
        private TabItem? _preferred;
        private bool _autoSwitch;

        /// <param name="defaults">In order; the first is the tab to land on until the user picks one.</param>
        /// <param name="lastResort">Selected when no candidate is visible; null leaves the selection.</param>
        public PreferredTab(TabControl tabs, TabItem[] defaults, TabItem? lastResort = null)
        {
            _tabs = tabs;
            _defaults = defaults;
            _lastResort = lastResort;
        }

        /// <summary>From the TabControl's SelectionChanged: remembers a user pick. False for
        /// an inner selector's event that bubbled through it.</summary>
        public bool OnSelectionChanged(SelectionChangedEventArgs e, bool pageLoaded)
        {
            if (!ReferenceEquals(e.OriginalSource, _tabs)) return false;
            if (!_autoSwitch && pageLoaded && _tabs.SelectedItem is TabItem picked)
                _preferred = picked;
            return true;
        }

        /// <summary>Land on <paramref name="tab"/> as if the user had picked it.</summary>
        public void Prefer(TabItem tab)
        {
            _preferred = tab;
            EnsureVisibleSelected();
        }

        public void EnsureVisibleSelected()
        {
            TabItem? target = null;
            var first = _preferred ?? _defaults[0];
            if (first.Visibility == Visibility.Visible) target = first;
            else
                foreach (var t in _defaults)
                    if (t.Visibility == Visibility.Visible) { target = t; break; }
            target ??= _lastResort;
            if (target == null || ReferenceEquals(_tabs.SelectedItem, target)) return;

            _autoSwitch = true;
            try { _tabs.SelectedItem = target; }
            finally { _autoSwitch = false; }
        }
    }
}
