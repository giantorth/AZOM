using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MozaControls;
using Azom.Resources;
using Azom.Telemetry;
using Azom.Telemetry.Dashboard;
using Azom.UI;
using SimHub.Plugins.OutputPlugins.Dash.GLCDTemplating;
using SimHub.Plugins.OutputPlugins.EditorControls;
using SimHub.Plugins.OutputPlugins.GraphicalDash.Models;
using static Azom.UI.UiHelpers;
using static Azom.Devices.Ui.WheelUiHelpers;
using Azom.Settings;

namespace Azom.Devices.Ui
{
    /// <summary>
    /// Shared Dashboard tab (the dashboard list, options, channel mapping), hosted by the
    /// wheel device page and the CM2 device page. Self-contained: resolves the plugin and self-refreshes.
    /// </summary>
    public partial class DashboardManagementControl : UserControl
    {
        private AzomPlugin? _plugin;
        private MozaData? _data;
        private readonly EventSuppressor _suppressor = new EventSuppressor();
        private bool _suppressEvents => _suppressor.Suppressed;

        // Plugin instance we've attached DashboardSelectionChanged to. Tracked
        // separately from _plugin so re-resolving (after a plugin reload while
        // the control is reused, or when ResolvePlugin first sees a non-null
        // Instance) re-subscribes to the new instance and detaches the old.
        private AzomPlugin? _dashEventSubscribedPlugin;

        private readonly DispatcherTimer _refreshTimer;

        // Debounce: commit display brightness only after the slider settles,
        // so rapid drags don't flood the sess=0x02 retransmit queue.
        private readonly Debouncer _displayBrightnessDebounce;
        private static readonly TimeSpan DisplayBrightnessDebounce = TimeSpan.FromMilliseconds(500);

        public DashboardManagementControl()
        {
            _displayBrightnessDebounce = new Debouncer(DisplayBrightnessDebounce, PushDisplayBrightness);
            using (_suppressor.Begin())
            {
                InitializeComponent();
                DashList.DashboardSwitched += (_, _) => PopulateChannelMappingList();
                // Resolve only — the plugin-event subscriptions belong to Loaded/
                // Unloaded, or a page SimHub constructs but never shows stays rooted
                // by the plugin's event lists for the plugin's lifetime.
                ResolvePlugin(subscribe: false);
            }

            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _refreshTimer.Tick += OnRefreshTick;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnRefreshTick(object? sender, EventArgs e)
        {
            try
            {
                RefreshDashboardManagement();
                PopulateIdleDashboardCombo();
            }
            catch (Exception ex) { MozaLog.DebugIfChanged("ui-tick-dashmgmt", $"[AZOM] Dashboard tab tick failed: {ex}"); }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ResolvePlugin();
            UpdateSurfaceVisibility();
            if (!_refreshTimer.IsEnabled) _refreshTimer.Start();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            StopMappingValueTimer();
            try { _plugin?.Fsr1Probe.SetVizActive(false); } catch { }
            _refreshTimer.Stop();
            // InitTelemetryUI is one-shot (guarded by _telemetryUIInitialized) but the two
            // lifecycle bits above (value timer + viz publishing) are torn down on every
            // unload. Clear the guard so the next load re-runs InitTelemetryUI and re-arms
            // them — otherwise after one tab-switch the byte preview + value column stay dead.
            _telemetryUIInitialized = false;

            if (_dashEventSubscribedPlugin != null)
            {
                try { _dashEventSubscribedPlugin.DashboardSelectionChanged -= OnPluginDashboardSelectionChanged; }
                catch { }
                try { _dashEventSubscribedPlugin.Fsr1ActiveIndexChanged -= OnFsr1ActiveIndexChanged; }
                catch { }
                try { _dashEventSubscribedPlugin.Cm1ActiveIndexChanged -= OnCm1ActiveIndexChanged; }
                catch { }
                _dashEventSubscribedPlugin = null;
            }

            // Flush any pending brightness debounce so the user's latest
            // slider value reaches the wheel + persisted settings even if
            // they navigate away before the 1s debounce expires.
            _displayBrightnessDebounce.Flush();
        }

        private void OnPluginDashboardSelectionChanged(object? sender, EventArgs e)
        {
            // Profile load runs on SimHub's profile-event thread, not the UI thread.
            // Marshal to the dispatcher before touching ComboBox.Items / SelectedIndex.
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnPluginDashboardSelectionChanged(sender, e)));
                return;
            }

            if (_plugin == null)
            {
                MozaLog.Debug("[AZOM] UI: DashboardSelectionChanged handler — _plugin null, skipping");
                return;
            }

            // Always re-populate: event can arrive long after the first refresh tick.
            // Wheel-initiated dashboard switches also fire this event (via
            // DashboardBindingCoordinator.RaiseDashboardSelectionChangedInternal),
            // so refreshing the channel-mapping grid here covers both UI- and
            // wheel-initiated switches.
            MozaLog.Debug(
                $"[AZOM] UI: DashboardSelectionChanged handler — selected='{_plugin.ActiveTelemetryProfileName}'");
            DashList.RefreshNow();
            PopulateIdleDashboardCombo();
            PopulateChannelMappingList();
        }

        // FSR V1: the wheel reported a dashboard switch (parsed from its Param-6 log,
        // or our own select was applied) — move the active mark to match.
        private void OnFsr1ActiveIndexChanged(object? sender, EventArgs e)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnFsr1ActiveIndexChanged(sender, e)));
                return;
            }
            if (_plugin == null || !_plugin.IsFsr1DisplayWheel) return;
            DashList.RefreshNow();
            // The channel-mapping list follows the active dashboard (CM2-like) — the
            // active page's record type(s) determine which fields are shown.
            PopulateChannelMappingList();
        }

        // CM1 base-bridged dash reported a page switch (Param-6 log) or our select was
        // applied — move the active mark on the CM2/CM1 page to match.
        private void OnCm1ActiveIndexChanged(object? sender, EventArgs e)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnCm1ActiveIndexChanged(sender, e)));
                return;
            }
            if (!IsCm1) return;
            DashList.RefreshNow();
        }

        private bool ResolvePlugin(bool subscribe = true)
        {
            _plugin = AzomPlugin.Instance;
            if (_plugin == null) return false;
            _data = _plugin.Data;

            // Re-subscribe to dashboard events when plugin instance changes (Refresh tick self-heals on reload).
            if (subscribe && !ReferenceEquals(_dashEventSubscribedPlugin, _plugin))
            {
                if (_dashEventSubscribedPlugin != null)
                {
                    try { _dashEventSubscribedPlugin.DashboardSelectionChanged -= OnPluginDashboardSelectionChanged; }
                    catch { }
                    try { _dashEventSubscribedPlugin.Fsr1ActiveIndexChanged -= OnFsr1ActiveIndexChanged; }
                    catch { }
                    try { _dashEventSubscribedPlugin.Cm1ActiveIndexChanged -= OnCm1ActiveIndexChanged; }
                    catch { }
                }
                _plugin.DashboardSelectionChanged += OnPluginDashboardSelectionChanged;
                _plugin.Fsr1ActiveIndexChanged += OnFsr1ActiveIndexChanged;
                _plugin.Cm1ActiveIndexChanged += OnCm1ActiveIndexChanged;
                _dashEventSubscribedPlugin = _plugin;
                MozaLog.Debug(
                    $"[AZOM] UI: subscribed to DashboardSelectionChanged (plugin hash={System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_plugin)})");
            }

            return true;
        }

        /// <summary>When true this control configures the CM2 dash pipeline
        /// (<see cref="AzomPlugin.Cm2Sender"/>, keyed under the CM2 device GUID),
        /// not the wheel. Set by the CM2 device page. Default false = wheel.</summary>
        internal bool IsCm2Target
        {
            get => _isCm2Target;
            set { _isCm2Target = value; DashList.IsCm2Target = value; }
        }
        private bool _isCm2Target;

        /// <summary>The telemetry sender this control configures (wheel or CM2).</summary>
        private global::Azom.Telemetry.TelemetrySender? ActiveSender =>
            _plugin == null ? null : (IsCm2Target ? _plugin.ActiveCm2Sender : _plugin.TelemetrySender);

        /// <inheritdoc cref="DashboardListControl.IsCm1"/>
        private bool IsCm1 => DashList.IsCm1;

        /// <summary>The hosting wheel page's own store, set by that page; null on the
        /// generic pages, which follow the attached wheel.</summary>
        internal Func<Guid?>? WheelPageGuid
        {
            get => DashList.WheelPageGuid;
            set => DashList.WheelPageGuid = value;
        }

        private void RefreshDashboardManagement()
        {
            if (!ResolvePlugin()) return;
            UpdateSurfaceVisibility();
            InitTelemetryUI();
            // CM2 page: skip the wheel-only sections.
            if (IsCm2Target)
            {
                RefreshScreenSettings();
                if (ComputeMappingDataSignature() != _lastMappingDataSignature) PopulateChannelMappingList();
                return;
            }
            RefreshTelemetryStatus();
            RefreshDisplaySection();
        }

        // Brightness + standby as saved for this page's screen.
        private void RefreshScreenSettings()
        {
            if (_plugin == null) return;
            using (_suppressor.Begin())
            {
                var screen = _plugin.DeviceProfiles?.ScreenSettings(ScreenPage);
                int b = Math.Max(0, Math.Min(100, screen?.ScreenBrightness ?? 100));
                WheelDisplayBrightnessSlider.Value = b;
                WheelDisplayBrightnessValue.Text = $"{b}";

                SelectWheelDisplayStandbyByMinutes(screen?.ScreenStandbyMin ?? -1);
            }
        }

        private void RefreshDisplaySection()
        {
            if (_plugin == null || _data == null) return;
            RefreshScreenSettings();
            using (_suppressor.Begin())
            {
                // VGS-only: the display-rotation row is shown only for wheels whose
                // model carries the rotation IMU. Non-VGS display wheels never see it.
                bool supportsRotation = _plugin.WheelModelInfo?.SupportsDisplayRotation == true;
                WheelDisplayRotationPanel.Visibility =
                    supportsRotation ? Visibility.Visible : Visibility.Collapsed;
                if (supportsRotation)
                {
                    int r = _data.DashDisplayRotation;
                    if (r < 0)
                    {
                        var profile = _plugin.ActiveWheelProfile;
                        r = profile?.DashDisplayRotation ?? -1;
                        if (r < 0) r = _plugin.Settings?.DashDisplayRotation ?? 0;
                    }
                    SelectWheelDisplayRotationByMode(r);
                }

                var s = _plugin.Settings;
                if (s != null)
                {
                    SyncStatusLedPanel.Visibility = Visibility.Visible;
                    SyncStatusLedToggle.IsChecked = s.NegotiationLedEnabled;
                    int c = s.NegotiationLedColor;
                    if (c != _shownSyncLedColor)
                    {
                        _shownSyncLedColor = c;
                        SyncStatusLedSwatch.Background = SyncStatusLedBrush(c);
                    }
                }
            }
        }

        private int _shownSyncLedColor = -1;

        private static SolidColorBrush SyncStatusLedBrush(int packed)
        {
            var rgb = MozaProfile.UnpackColor(packed);
            return new SolidColorBrush(Color.FromRgb(rgb[0], rgb[1], rgb[2]));
        }

        private void SyncStatusLedToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || _plugin?.Settings == null) return;
            _plugin.Settings.NegotiationLedEnabled = SyncStatusLedToggle.IsChecked == true;
            _plugin.SaveSettings();
        }

        private void SyncStatusLedSwatch_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_suppressEvents || _plugin?.Settings == null) return;
            var rgb = MozaProfile.UnpackColor(_plugin.Settings.NegotiationLedColor);
            var dialog = new ColorPickerDialog(rgb[0], rgb[1], rgb[2]) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() != true) return;
            int packed = (dialog.SelectedR << 16) | (dialog.SelectedG << 8) | dialog.SelectedB;
            _plugin.Settings.NegotiationLedColor = packed;
            _shownSyncLedColor = packed;
            SyncStatusLedSwatch.Background = SyncStatusLedBrush(packed);
            _plugin.SaveSettings();
        }

        // ===== Dashboard Telemetry =====

        private bool _telemetryUIInitialized;

        private void InitTelemetryUI()
        {
            if (_telemetryUIInitialized || _plugin == null) return;
            _telemetryUIInitialized = true;

            using (_suppressor.Begin())
            {
                var s = _plugin.Settings;
                TelemetryEnabledCheck.IsChecked = IsCm2Target
                    ? _plugin.ActiveDashTelemetryEnabled
                    : _plugin.ActiveTelemetryEnabled;

                PopulateIdleDashboardCombo();
                // Bind the ItemsControl to its ObservableCollection once, then seed
                // the list; the 2 Hz value poller runs only while the card is open.
                TelemetryChannelList.ItemsSource = _channelRows;
                Fsr1VizList.ItemsSource = _fsr1VizRows;
                PopulateChannelMappingList();
                DashboardOptionsCard.IsExpanded = s?.DashboardOptionsExpanded ?? false;
                ChannelMappingsCard.IsExpanded = s?.ChannelMappingsExpanded ?? false;
                ApplyMappingsExpanded();
            }
        }

        private void DashboardOptionsCard_ExpandedChanged(object? sender, EventArgs e)
        {
            if (_suppressEvents || _plugin?.Settings == null) return;
            _plugin.Settings.DashboardOptionsExpanded = DashboardOptionsCard.IsExpanded;
            _plugin.SaveSettings();
        }

        private void ChannelMappingsCard_ExpandedChanged(object? sender, EventArgs e)
        {
            if (_suppressEvents || _plugin?.Settings == null) return;
            _plugin.Settings.ChannelMappingsExpanded = ChannelMappingsCard.IsExpanded;
            _plugin.SaveSettings();
            ApplyMappingsExpanded();
        }

        /// <summary>Live values, the FSR1 byte strip and the FSR1 probes run only while
        /// the card showing them is open.</summary>
        private void ApplyMappingsExpanded()
        {
            if (_plugin == null) return;
            bool open = ChannelMappingsCard.IsExpanded;
            _plugin.Fsr1Probe.SetVizActive(open);
            if (open)
            {
                StartMappingValueTimer();
                return;
            }
            StopMappingValueTimer();
            foreach (var row in _channelRows)
                if (row.IsEditing) row.CancelEdit();
            if (!IsCm2Target && _plugin.IsFsr1DisplayWheel)
            {
                _plugin.Fsr1Probe.SetProbe(false);
                _plugin.Fsr1Probe.ClearFieldProbe();
            }
        }

        // Signature of the data feeding the channel-mapping list. Composed from
        // (profile-ref-hash, tier-count, total-channel-count, string-channel-count,
        // catalog-count) — any change means the wheel sent more data and we should
        // rebuild. -1 means "never populated".
        private long _lastMappingDataSignature = -1;

        // Observable backing for the CHANNEL MAPPINGS ItemsControl. Bound once
        // in InitTelemetryUI; PopulateChannelMappingList clears + repopulates
        // in place so the XAML never needs to rebind ItemsSource.
        private readonly ObservableCollection<ChannelMappingRow> _channelRows
            = new ObservableCollection<ChannelMappingRow>();

        // Observable backing for the FSR1 live byte-strip viz (Fsr1VizList). Bound once
        // in InitTelemetryUI; refreshed in place each value-timer tick from the driver's
        // published snapshot, rebuilt only when the field layout changes (split/merge/edit).
        private readonly ObservableCollection<Fsr1VizRowVm> _fsr1VizRows
            = new ObservableCollection<Fsr1VizRowVm>();

        private long ComputeMappingDataSignature()
        {
            if (_plugin == null) return -2;
            // CM1 rows come from the static flat catalog — fixed signature (populate once).
            if (IsCm1) return -4;
            // FSR V1 rows come from the static catalog but follow the ACTIVE dashboard,
            // so the signature varies with the active index (re-populate on switch; the
            // Fsr1ActiveIndexChanged event also drives this). Distinct from the other
            // negative sentinels (-2/-4) and from positive profile signatures.
            if (!IsCm2Target && _plugin.IsFsr1DisplayWheel) return -100L - _plugin.GetActiveFsr1Index();
            var profile = ActiveSender?.Profile;
            // CM2 has no wheel-catalog fallback — its list comes from its own profile.
            int catalogCount = IsCm2Target ? 0 : (_plugin.WheelChannelCatalogForDiagnostics?.Count ?? 0);
            if (profile == null) return ((long)catalogCount << 40);
            int tiers = profile.Tiers.Count;
            int channels = 0;
            for (int i = 0; i < tiers; i++) channels += profile.Tiers[i].Channels.Count;
            int strings = profile.StringChannels.Count;
            // Pack: profile identity (low bits of hashcode) + counts. Profile rebuilds
            // on dashboard switch get a new object reference → different hash → re-populate.
            long sig = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(profile) & 0xFFFFFFL;
            sig |= (long)(tiers      & 0xFF) << 24;
            sig |= (long)(channels   & 0xFFFF) << 32;
            sig |= (long)(strings    & 0xFF) << 48;
            sig |= (long)(catalogCount & 0xFF) << 56;
            return sig;
        }

        private void RefreshTelemetryStatus()
        {
            if (_plugin == null) return;

            // Re-seed CHANNEL MAPPINGS when the data source first appears AND
            // whenever it grows. The wheel streams the catalog/tier list in
            // chunks: a one-shot populate on first byte misses the rest. Re-poll
            // every tick using a cheap signature (profile-ref + tier/channel
            // counts + catalog count) and rebuild only when the signature
            // actually changes. PopulateChannelMappingList snapshots the
            // signature itself so other call sites also keep this in sync.
            long sig = ComputeMappingDataSignature();
            if (sig != _lastMappingDataSignature) PopulateChannelMappingList();
            ChannelMappingsCard.Subtitle = MappedDashboardTitle();

            // Dash page owns its own enable flag and its own sender: a dash-only
            // rig resolves no wheel page GUID, so ActiveTelemetryEnabled is pinned
            // false there and would label a live CM2 "Disabled" (bundle 8MNSN33G).
            bool enabled = IsCm2Target ? _plugin.ActiveDashTelemetryEnabled : _plugin.ActiveTelemetryEnabled;
            var active = ActiveSender;
            bool testMode = _plugin.DashboardTestPatternActive;

            // Sync checkbox to overlay each tick so game/profile switches reflect immediately.
            if (TelemetryEnabledCheck.IsChecked != enabled)
            {
                using (_suppressor.Begin())
                    TelemetryEnabledCheck.IsChecked = enabled;
            }

            bool inCooldown = active?.IsInSilenceCooldown ?? false;
            bool pendingApply = _plugin?.IsPendingDashboardApply(IsCm2Target) ?? false;
            // Pending stays true across the full switch transient.
            bool senderReady = active != null && active.IsActive && !inCooldown && !pendingApply;
            // FSR V1 renders via its standalone 0x42 driver, not the tier-def sender — that
            // sender never goes Active, so take the status from the driver instead.
            bool fsr1 = !IsCm2Target && (_plugin?.IsFsr1DisplayWheel ?? false);
            bool fsr1Running = fsr1 && (_plugin?.IsFsr1DriverRunning ?? false);
            // Surface the pipeline health model first so recovery/park states are
            // truthful instead of mislabeling a parked pipeline as "Connecting…" forever.
            var phase = active?.Phase ?? PipelinePhase.Idle;
            if (!enabled)
                DashboardTelemetryCard.Subtitle = "Disabled";
            else if (testMode)
                DashboardTelemetryCard.Subtitle = "Test pattern";
            else if (fsr1)
                DashboardTelemetryCard.Subtitle = fsr1Running ? "Connected" : "Connecting to wheel…";
            else if (phase == PipelinePhase.Parked)
                DashboardTelemetryCard.Subtitle = (active?.Recovery?.ParkIsDegraded ?? false)
                    ? global::Azom.Resources.Strings.Status_DegradedScreenless
                    : global::Azom.Resources.Strings.Status_TelemetryParked;
            else if (phase == PipelinePhase.Recovery)
                DashboardTelemetryCard.Subtitle = global::Azom.Resources.Strings.Status_Recovering;
            else if (active != null && !active.IsActive)
                DashboardTelemetryCard.Subtitle = inCooldown
                    ? "Switching dashboard… (post-emit silence)"
                    : "Connecting to wheel…";
            else if (pendingApply)
            {
                string? why = _plugin?.PendingDashboardApplyDescription(IsCm2Target);
                DashboardTelemetryCard.Subtitle = string.IsNullOrEmpty(why)
                    ? "Switching dashboard…"
                    : $"Switching dashboard… ({why})";
            }
            else if (inCooldown)
                DashboardTelemetryCard.Subtitle = "Switching dashboard…";
            else
                DashboardTelemetryCard.Subtitle = "Connected";

            // The standalone FSR1/CM1 drivers render the pattern without a tier-def
            // sender, so the button is live whenever any display pipeline is running.
            TelemetryTestBtn.IsEnabled = senderReady || (_plugin?.IsAnyDashboardDisplayRunning ?? false);
            if (testMode != _testIconShowsStop)
            {
                _testIconShowsStop = testMode;
                TelemetryTestIcon.Data = (Geometry)FindResource(testMode ? "IconStop" : "IconPlay");
                TelemetryTestText.Text = testMode
                    ? global::Azom.Resources.Strings.Button_StopTest
                    : global::Azom.Resources.Strings.Button_SendTestPattern;
            }

            // Single-byte probe diagnostic: FSR1-only, live whenever its driver runs.
            bool probeOn = _plugin?.Fsr1Probe.Active ?? false;
            var probeVis = fsr1 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            Fsr1ProbeBtn.Visibility = probeVis;
            Fsr1ProbeBtn.IsEnabled = fsr1Running;
            Fsr1ProbeBtn.Content = probeOn ? "Stop probe" : "Probe bytes";
            var stepVis = (fsr1 && probeOn) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            Fsr1ProbePrevBtn.Visibility = stepVis;
            Fsr1ProbeNextBtn.Visibility = stepVis;
            Fsr1ProbeLabel.Visibility = stepVis;
            if (probeOn)
                Fsr1ProbeLabel.Text = _plugin?.Fsr1Probe.TargetLabel() ?? "—";

            // Refresh profile info — auto-renegotiate may have swapped
            // the profile on a background thread after a dashboard switch.
        }

        private void TelemetryEnabledCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            bool on = TelemetryEnabledCheck.IsChecked == true;
            // The dash page owns its own flag — the wheel-page flag is unwritable
            // when no wheel is attached (hub-only / dash-only rig).
            if (IsCm2Target) _plugin.SetDashTelemetryEnabled(on);
            else _plugin.SetTelemetryEnabled(on);
        }

        // Device page holding this screen's brightness and standby.
        private Guid? ScreenPage => IdleTarget().Page;

        private void WheelDisplayBrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents || _plugin == null) return;
            int val = (int)Math.Round(e.NewValue);
            WheelDisplayBrightnessValue.Text = $"{val}";
            _plugin.DeviceProfiles?.SetScreenBrightness(ScreenPage, val);
            // Defer wire write + persist until slider settles — avoids flooding
            // the sess=0x02 retransmit queue with intermediate values.
            _displayBrightnessDebounce.Schedule();
        }

        private void PushDisplayBrightness()
        {
            if (_plugin == null) return;
            if (_plugin.DeviceProfiles?.ScreenSettings(ScreenPage)?.ScreenBrightness is not int val) return;
            // FSR1 wheel display: brightness is a group-0x32 EEPROM param write, not
            // a session property — route to the dedicated pair (debounced = committed).
            if (!IsCm2Target && _plugin.IsFsr1DisplayWheel)
                _plugin.SendFsr1DisplayBrightness(val);
            else
                // allowZero: true — slider-to-zero is deliberate user intent; other call sites suppress 0.
                // ActiveSender (not the hardcoded main sender): on the CM2 device page this
                // routes to the _cm2Sender that drives the CM2 screen (decoupled).
                ActiveSender?.SendDashDisplayBrightness(val, allowZero: true);
            _plugin.SaveSettings();
        }

        private void WheelDisplayStandbyCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            var item = WheelDisplayStandbyCombo.SelectedItem as ComboBoxItem;
            if (item?.Tag is not string tagStr) return;
            if (!int.TryParse(tagStr, out int minutes)) return;
            _plugin.DeviceProfiles?.SetScreenStandby(ScreenPage, minutes);
            // ActiveSender: on the CM2 device page this targets the _cm2Sender (decoupled).
            ActiveSender?.SendDashDisplayStandbyMinutes(minutes);
            _plugin.SaveSettings();
        }

        private void SelectWheelDisplayStandbyByMinutes(int minutes)
        {
            for (int i = 0; i < WheelDisplayStandbyCombo.Items.Count; i++)
            {
                if (WheelDisplayStandbyCombo.Items[i] is ComboBoxItem cbi
                    && cbi.Tag is string tag
                    && int.TryParse(tag, out int m)
                    && m == minutes)
                {
                    WheelDisplayStandbyCombo.SelectedIndex = i;
                    return;
                }
            }
            WheelDisplayStandbyCombo.SelectedIndex = -1;
        }

        // ===== Idle dashboard =====

        private string _idleComboSignature = "\0";

        /// <summary>Page the idle pick is saved under, and whether it is a fixed page
        /// index (FSR V1 / CM1) rather than a dashboard name. Null page = no device.</summary>
        private (Guid? Page, bool ByIndex) IdleTarget()
        {
            if (_plugin == null) return (null, false);
            if (IsCm1) return (AzomPlugin.Cm1PageGuid, true);
            if (IsCm2Target) return (AzomPlugin.Cm2PageGuid, false);
            return (_plugin.GetCurrentWheelPageGuid(), _plugin.IsFsr1DisplayWheel);
        }

        // The device's dashboards, plus Off; a saved name the device
        // doesn't list (yet) stays shown.
        private void PopulateIdleDashboardCombo()
        {
            var idle = _plugin?.IdleDashboards;
            if (_plugin == null || idle == null) return;
            var (page, byIndex) = IdleTarget();
            var items = new List<(object Tag, string Label)>();
            object? selectedTag = null;
            if (page.HasValue && byIndex)
            {
                bool cm1 = IsCm1;
                int min = cm1 ? global::Azom.Telemetry.Display.Cm1DisplayEmitter.MinDashboardIndex : 0;
                int max = cm1
                    ? global::Azom.Telemetry.Display.Cm1DisplayEmitter.MaxDashboardIndex
                    : global::Azom.Telemetry.Display.Fsr1DisplayEmitter.MaxDashboardIndex;
                for (int i = min; i <= max; i++)
                    items.Add((i, $"Dashboard {(cm1 ? i : i + 1)}"));
                int saved = idle.IdleIndex(page.Value);
                if (saved >= min && saved <= max) selectedTag = saved;
            }
            else if (page.HasValue)
            {
                var list = ActiveSender?.WheelState?.ConfigJsonList;
                if (list != null)
                    foreach (var n in list)
                        if (!string.IsNullOrEmpty(n)) items.Add((n, n));
                string? saved = idle.IdleName(page.Value);
                if (saved != null)
                {
                    selectedTag = items.Select(t => t.Tag).FirstOrDefault(t =>
                        string.Equals((string)t, saved, StringComparison.OrdinalIgnoreCase));
                    if (selectedTag == null)
                    {
                        items.Add((saved, saved));
                        selectedTag = saved;
                    }
                }
            }

            using (_suppressor.Begin())
            {
                IdleWhenNotDrivingToggle.IsChecked = page.HasValue && idle.WhenNotDriving(page.Value);
                IdleWhenNotDrivingToggle.IsEnabled = page.HasValue && selectedTag != null;
                SaveOnDeviceChangesPanel.Visibility = byIndex ? Visibility.Collapsed : Visibility.Visible;
                SaveOnDeviceChangesToggle.IsChecked = _plugin.DashboardBindingCoordinator.SavesOnDeviceChanges(page);
                SaveOnDeviceChangesToggle.IsEnabled = page.HasValue;
            }

            string sig = $"{page}|{byIndex}|{selectedTag}|" + string.Join("\n", items.Select(t => t.Tag));
            if (sig == _idleComboSignature) return;
            _idleComboSignature = sig;
            using (_suppressor.Begin())
            {
                IdleDashboardCombo.Items.Clear();
                IdleDashboardCombo.Items.Add(new ComboBoxItem { Tag = null, Content = Strings.Option_Off });
                int sel = 0;
                foreach (var (tag, label) in items)
                {
                    if (Equals(tag, selectedTag)) sel = IdleDashboardCombo.Items.Count;
                    IdleDashboardCombo.Items.Add(new ComboBoxItem { Tag = tag, Content = label });
                }
                IdleDashboardCombo.SelectedIndex = sel;
                IdleDashboardCombo.IsEnabled = page.HasValue;
            }
        }

        private void IdleDashboardCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            var idle = _plugin?.IdleDashboards;
            if (_suppressEvents || idle == null) return;
            var (page, byIndex) = IdleTarget();
            if (!page.HasValue) return;
            var tag = (IdleDashboardCombo.SelectedItem as ComboBoxItem)?.Tag;
            // Switches now only while idle; otherwise it waits for idle.
            if (byIndex) idle.SetIdleIndex(page.Value, tag is int i ? i : -1);
            else idle.SetIdleName(page.Value, tag as string);
            IdleWhenNotDrivingToggle.IsEnabled = tag != null;
        }

        private void IdleWhenNotDrivingToggle_Click(object sender, RoutedEventArgs e)
        {
            var idle = _plugin?.IdleDashboards;
            if (_suppressEvents || idle == null) return;
            var (page, _) = IdleTarget();
            if (!page.HasValue) return;
            idle.SetWhenNotDriving(page.Value, IdleWhenNotDrivingToggle.IsChecked == true);
        }

        private void SaveOnDeviceChangesToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            var (page, byIndex) = IdleTarget();
            if (!page.HasValue || byIndex) return;
            _plugin.DashboardBindingCoordinator.SetSaveOnDeviceChanges(page.Value, SaveOnDeviceChangesToggle.IsChecked == true);
        }

        // VGS display-rotation mode (0=off, 1=smooth, 2=immediate). Wheel-only
        // feature: always routes to the main TelemetrySender (never the CM2 sender)
        // and the row is only visible for VGS wheels on the wheel page.
        private void WheelDisplayRotationCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            var item = WheelDisplayRotationCombo.SelectedItem as ComboBoxItem;
            if (item?.Tag is not string tagStr) return;
            if (!int.TryParse(tagStr, out int mode)) return;
            _data!.DashDisplayRotation = mode;
            _plugin.UpdateActiveWheelProfile(p => p.DashDisplayRotation = mode);
            _plugin.TelemetrySender?.SendDashDisplayRotation(mode);
            _plugin.SaveSettings();
        }

        private void SelectWheelDisplayRotationByMode(int mode)
        {
            for (int i = 0; i < WheelDisplayRotationCombo.Items.Count; i++)
            {
                if (WheelDisplayRotationCombo.Items[i] is ComboBoxItem cbi
                    && cbi.Tag is string tag
                    && int.TryParse(tag, out int m)
                    && m == mode)
                {
                    WheelDisplayRotationCombo.SelectedIndex = i;
                    return;
                }
            }
            WheelDisplayRotationCombo.SelectedIndex = -1;
        }

        private bool _testIconShowsStop;

        // Single toggle: Send Test Pattern ⇄ Stop Test. Button content + enabled
        // state are kept in sync each tick by RefreshTelemetryStatus.
        private void TelemetryTestToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_plugin == null) return;
            _plugin.ToggleDashboardTestPattern();
            RefreshTelemetryStatus();
        }

        // FSR V1 single-byte probe diagnostic: streams an all-zero 0x42 record with one
        // data byte ramping 0..255, so exactly one box on the wheel animates. Step the
        // offset with ◀/▶ to map each box → payload byte(s). See Fsr1DisplayEmitter.BuildProbeRecord.
        private void Fsr1ProbeToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_plugin == null) return;
            _plugin.Fsr1Probe.SetProbe(!_plugin.Fsr1Probe.Active);
            RefreshTelemetryStatus();
        }

        private void Fsr1ProbePrev_Click(object sender, RoutedEventArgs e)
        {
            if (_plugin == null) return;
            _plugin.Fsr1Probe.Step(-1);
            RefreshTelemetryStatus();
        }

        private void Fsr1ProbeNext_Click(object sender, RoutedEventArgs e)
        {
            if (_plugin == null) return;
            _plugin.Fsr1Probe.Step(+1);
            RefreshTelemetryStatus();
        }

        // ===== Channel mappings =====

        // 2 Hz refresh of the "Current value" column, while the card is open.
        private DispatcherTimer? _mappingValueTimer;
        private static readonly TimeSpan MappingValueInterval = TimeSpan.FromMilliseconds(500);

        private void StartMappingValueTimer()
        {
            if (_mappingValueTimer != null) return;
            _mappingValueTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = MappingValueInterval,
            };
            _mappingValueTimer.Tick += MappingValueTimer_Tick;
            _mappingValueTimer.Start();
            // Push values immediately so the user doesn't see "—" for the first 500ms.
            MappingValueTimer_Tick(this, EventArgs.Empty);
        }

        private void StopMappingValueTimer()
        {
            if (_mappingValueTimer == null) return;
            _mappingValueTimer.Stop();
            _mappingValueTimer.Tick -= MappingValueTimer_Tick;
            _mappingValueTimer = null;
        }

        private void MappingValueTimer_Tick(object? sender, EventArgs e)
        {
            if (_plugin == null) return;
            foreach (var row in _channelRows)
            {
                if (string.IsNullOrEmpty(row.SimHubProperty))
                {
                    row.CurrentValueText = "";
                    continue;
                }
                var raw = _plugin.GetPropertyValueForDisplay(row.SimHubProperty);
                row.CurrentValueText = FormatPropertyValue(raw);
            }
            UpdateFsr1Viz();
        }

        // Refresh the FSR1 live byte-strip from the driver's latest published snapshot.
        // Rebuild the VM list only when the field layout changes (split/merge/edit shifts a
        // StructKey); otherwise update each box's hex + value in place to avoid flicker. The
        // whole strip is hidden when no snapshot is available (non-FSR1 wheel / driver idle).
        private void UpdateFsr1Viz()
        {
            if (_plugin == null || Fsr1VizPanel == null) return;
            var records = _plugin.Fsr1Probe.GetVizSnapshot()?.Records;
            if (records == null || records.Length == 0)
            {
                if (_fsr1VizRows.Count > 0) _fsr1VizRows.Clear();
                if (Fsr1VizPanel.Visibility != Visibility.Collapsed)
                    Fsr1VizPanel.Visibility = Visibility.Collapsed;
                return;
            }

            bool sameLayout = _fsr1VizRows.Count == records.Length;
            if (sameLayout)
            {
                for (int i = 0; i < records.Length; i++)
                {
                    if (_fsr1VizRows[i].StructKey != Fsr1VizRowVm.BuildKey(records[i]))
                    {
                        sameLayout = false;
                        break;
                    }
                }
            }

            if (sameLayout)
            {
                for (int i = 0; i < records.Length; i++)
                    _fsr1VizRows[i].Update(records[i]);
            }
            else
            {
                _fsr1VizRows.Clear();
                foreach (var rec in records)
                    _fsr1VizRows.Add(new Fsr1VizRowVm(rec));
            }

            if (Fsr1VizPanel.Visibility != Visibility.Visible)
                Fsr1VizPanel.Visibility = Visibility.Visible;
        }

        private void TelemetryResetMappings_Click(object sender, RoutedEventArgs e)
        {
            if (_plugin == null) return;

            // CM1 base-bridged dash: clear all flat field mappings.
            if (IsCm1)
            {
                _plugin.ClearCm1Mappings();
                PopulateChannelMappingList();
                TelemetryMappingStatus.Text = $"Reset to defaults at {DateTime.Now:HH:mm:ss}";
                return;
            }

            // FSR V1: per active record, drop every field override (channel/scale/bias)
            // so the record reverts to the catalog defaults.
            if (!IsCm2Target && _plugin.IsFsr1DisplayWheel)
            {
                var clearedRecords = new HashSet<string>();
                foreach (var row in _channelRows)
                    if (row.IsFsr1 && !string.IsNullOrEmpty(row.RecordKey) && clearedRecords.Add(row.RecordKey))
                        _plugin.ClearFsr1FieldOverrides(row.RecordKey);
                PopulateChannelMappingList();
                TelemetryMappingStatus.Text = $"Reset to defaults at {DateTime.Now:HH:mm:ss}";
                return;
            }

            // Restore each channel to its catalog default before clearing the
            // override dict — otherwise the live profile keeps the user's last typed
            // value until the next telemetry restart. CM2 targets its own sender/keys.
            var resetSender = IsCm2Target ? _plugin.ActiveCm2Sender : null;
            foreach (var row in _channelRows)
                _plugin.ChannelMapping.UpdateActive(row.Url, "", resetSender);
            if (IsCm2Target)
                _plugin.ChannelMapping.ClearCurrentDashboard(AzomPlugin.Cm2PageGuid, _plugin.Cm2MappingDashKey);
            else
                _plugin.ChannelMapping.ClearCurrentDashboard();
            PopulateChannelMappingList();
            TelemetryMappingStatus.Text = $"Reset to defaults at {DateTime.Now:HH:mm:ss}";
        }

        // ── Master channel mapper (Telemetry.json defaults) ─────────────
        // The card-header button opens the per-game default editor (the active SimHub
        // profile's set). Its edits sit BELOW the per-dashboard overrides this page
        // writes, so a channel customised here keeps its per-dashboard value;
        // everything else follows the new default.

        /// <summary>Hide the master-mapper button (it edits the Telemetry.json defaults) on
        /// FSR1 and CM1. Re-evaluated every refresh tick: the CM1 discriminator and the wheel
        /// model both resolve after the page has loaded.</summary>
        private void UpdateSurfaceVisibility()
        {
            var want = DashList.IsMzdashSurface ? Visibility.Visible : Visibility.Collapsed;
            if (MasterMapperButton.Visibility != want) MasterMapperButton.Visibility = want;
        }

        private void MasterChannelMapper_Click(object sender, RoutedEventArgs e)
        {
            if (_plugin == null) return;
            try
            {
                // Pass this control as the backdrop source: the dialog walks up from it
                // to find the opaque colour SimHub paints behind the plugin page, so it
                // matches the host instead of a hardcoded shade.
                var dlg = new MasterChannelMapperDialog(_plugin, this) { Owner = Window.GetWindow(this) };
                dlg.ShowDialog();
            }
            catch (Exception ex)
            {
                MozaLog.Warn("[AZOM] master channel mapper failed to open: " + ex.Message);
                TelemetryMappingStatus.Text = Strings.Status_MasterMapperUnavailable;
                return;
            }
            // Repaint against the new effective defaults (a channel with no per-dashboard
            // override now resolves through the global layer).
            PopulateChannelMappingList();
        }

        // ── Inline editor handlers ─────────────────────────────────────
        // Dual-mode: the pencil opens the simple inline editor (searchable property
        // list + FSR1/CM1 steppers); the ƒₓ button opens SimHub's formula dialog for
        // advanced [property] NCalc / js: editing. Each row's button passes the bound
        // ChannelMappingRow via Tag; the row model owns the simple-editor state.

        private void EditMapping_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not ChannelMappingRow row) return;
            // Only one inline editor expanded at a time to keep the list scannable.
            foreach (var r in _channelRows)
                if (!ReferenceEquals(r, row) && r.IsEditing) r.CancelEdit();
            row.BeginEdit();
            // FSR1: arm the field-probe on this field's current span so the wheel
            // lights exactly the box(es) it feeds — stepping the edges moves the lit
            // box live. Cleared on Commit/Cancel below.
            if (row.IsFsr1 && !string.IsNullOrEmpty(row.RecordKey) && !string.IsNullOrEmpty(row.FieldId))
                _plugin?.Fsr1Probe.SetFieldProbe(row.RecordKey, row.FieldId);
            // Focus the filter once the row's editor container is realized.
            Dispatcher.BeginInvoke(new Action(() => FocusInlineFilter(row)), DispatcherPriority.Render);
        }

        private void CommitMapping_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not ChannelMappingRow row) return;
            row.CommitEdit();
            if (row.IsFsr1) _plugin?.Fsr1Probe.ClearFieldProbe();
        }

        private void CancelMapping_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not ChannelMappingRow row) return;
            row.CancelEdit();
            if (row.IsFsr1) _plugin?.Fsr1Probe.ClearFieldProbe();
        }

        // Advanced edit: open SimHub's own formula editor (BindingEditor) against the
        // shared engine and a working copy of the row's formula. On OK, write the
        // result back through the row (which serializes it into SimHubProperty and
        // persists). Mirrors SimHub's FormulaPickerButton click logic, but with our
        // own compact ƒₓ button instead of the heavyweight templated control.
        private async void AdvancedEditMapping_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not ChannelMappingRow row) return;
            var engine = row.Engine;
            if (engine == null)
            {
                TelemetryMappingStatus.Text = "Formula editor unavailable (SimHub engine not loaded)";
                return;
            }

            string? formula = await FormulaEditing.EditAsync(this, engine, row.SimHubProperty, row.Name,
                onFailed: () => TelemetryMappingStatus.Text = "Formula editor failed (see log)");
            if (formula == null) return;
            row.ApplyEditedFormula(formula);
            TelemetryMappingStatus.Text = $"Saved at {DateTime.Now:HH:mm:ss}";
        }

        // Revert one field to its catalog default: clear the stored override and
        // re-seed the row's editor state from the catalog so the steppers reset.
        private void FieldReset_Click(object sender, RoutedEventArgs e)
        {
            if (_plugin == null) return;
            if ((sender as FrameworkElement)?.Tag is not ChannelMappingRow row) return;

            if (row.IsCm1)
            {
                if (string.IsNullOrEmpty(row.FieldId)) return;
                _plugin.SetCm1FieldMapping(row.FieldId, "", null);
            }
            else if (row.IsFsr1)
            {
                if (string.IsNullOrEmpty(row.RecordKey) || string.IsNullOrEmpty(row.FieldId)) return;
                _plugin.SetFsr1FieldMapping(row.RecordKey, row.FieldId, null);
            }
            else return;

            // Rebuild the list so the reset row re-seeds from catalog defaults; the
            // field-probe (if armed) is released by the repopulate's editor teardown.
            _plugin.Fsr1Probe.ClearFieldProbe();
            PopulateChannelMappingList();
            TelemetryMappingStatus.Text = $"Reset field at {DateTime.Now:HH:mm:ss}";
        }


        private void FocusInlineFilter(ChannelMappingRow row)
        {
            // Walk the ItemsControl's container for this row to find the
            // EditFilterBox TextBox and steal focus.
            if (TelemetryChannelList == null) return;
            var container = TelemetryChannelList.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement;
            if (container == null) return;
            var tb = FindDescendant<TextBox>(container, "EditFilterBox");
            tb?.Focus();
            tb?.SelectAll();
        }

        // Subscribed once per row by PopulateChannelMappingList. Auto-saves the
        // mapping (debounced 500ms inside SaveSettings) AND live-rewires the
        // active profile's channel — no telemetry restart needed because the
        // wire format (tier-def, channel indices, compression) is unchanged.
        private void OnMappingRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_plugin == null) return;
            if (sender is not ChannelMappingRow row) return;

            // FSR V1 dashboard fields persist to the dedicated per-field store
            // (property + input scale + gain overrides). Build a deviation-only
            // mapping (defaults stay unpersisted).
            if (row.IsFsr1)
            {
                if (e.PropertyName != nameof(ChannelMappingRow.SimHubProperty)
                    && e.PropertyName != nameof(ChannelMappingRow.InMin)
                    && e.PropertyName != nameof(ChannelMappingRow.InMax)
                    && e.PropertyName != nameof(ChannelMappingRow.Scale)
                    && e.PropertyName != nameof(ChannelMappingRow.Bias)) return;
                if (string.IsNullOrEmpty(row.RecordKey) || string.IsNullOrEmpty(row.FieldId)) return;
                _plugin.SetFsr1FieldMapping(row.RecordKey, row.FieldId, BuildFsr1MappingFromRow(row));
                TelemetryMappingStatus.Text = $"Saved at {DateTime.Now:HH:mm:ss}";
                return;
            }

            // CM1 base-bridged dash: flat field store keyed by field id (property + gain).
            if (row.IsCm1)
            {
                if (e.PropertyName != nameof(ChannelMappingRow.SimHubProperty)
                    && e.PropertyName != nameof(ChannelMappingRow.Scale)) return;
                if (string.IsNullOrEmpty(row.FieldId)) return;
                _plugin.SetCm1FieldMapping(row.FieldId, row.SimHubProperty, Cm1ScaleOverride(row));
                TelemetryMappingStatus.Text = $"Saved at {DateTime.Now:HH:mm:ss}";
                return;
            }

            if (e.PropertyName != nameof(ChannelMappingRow.SimHubProperty)) return;
            if (string.IsNullOrEmpty(row.Url)) return;
            if (IsCm2Target)
                _plugin.ChannelMapping.Set(row.Url, row.SimHubProperty,
                    AzomPlugin.Cm2PageGuid, _plugin.Cm2MappingDashKey, _plugin.ActiveCm2Sender);
            else
                _plugin.ChannelMapping.Set(row.Url, row.SimHubProperty);
            TelemetryMappingStatus.Text = $"Saved at {DateTime.Now:HH:mm:ss}";
        }

        // Build a deviation-only FSR1 field mapping from a UI row: the gain overrides
        // are set ONLY when they differ from the field's CATALOG gain, so an unedited
        // field prunes to nothing (dict-missing ≠ explicit-off) and a row left at the
        // catalog value can't persist a unity gain over a ×1000 / +300 default.
        // Geometry is catalog-fixed.
        private static Fsr1FieldMapping BuildFsr1MappingFromRow(ChannelMappingRow row)
        {
            return new Fsr1FieldMapping
            {
                Property = (row.SimHubProperty ?? "").Trim(),
                InMin = row.InMin,
                InMax = row.InMax,
                Scale = row.Scale != row.DefaultScale ? row.Scale : (double?)null,
                Bias = row.Bias != row.DefaultBias ? row.Bias : (double?)null,
            };
        }

        // CM1 carries only a per-field gain override; persist null (use catalog scale)
        // when the row sits at the field's catalog default so it prunes cleanly.
        private static double? Cm1ScaleOverride(ChannelMappingRow row)
        {
            var f = Telemetry.Display.Cm1DashboardCatalog.ByFieldId(row.FieldId);
            double defScale = f?.Scale ?? 1.0;
            return row.Scale != defScale ? row.Scale : (double?)null;
        }

        /// <summary>The dashboard the mappings are stored for: the one on the screen, not the
        /// one selected in the list. Empty for the CM1, whose mappings cover all its pages.</summary>
        private string MappedDashboardTitle()
        {
            if (_plugin == null || IsCm1) return "";
            if (!IsCm2Target && _plugin.IsFsr1DisplayWheel) return $"Dashboard {_plugin.GetActiveFsr1Index() + 1}";
            string name = IsCm2Target ? _plugin.ActiveCm2DashboardName : _plugin.ActiveTelemetryProfileName;
            var entry = ActiveSender?.WheelState?.EnabledDashboards.FirstOrDefault(d => d.MatchesName(name));
            if (entry != null) return entry.Title.Length > 0 ? entry.Title : entry.SlotName;
            string path = IsCm2Target ? "" : _plugin.ActiveTelemetryMzdashPath;
            return string.IsNullOrEmpty(path) ? name : System.IO.Path.GetFileNameWithoutExtension(path);
        }

        private void PopulateChannelMappingList()
        {
            // Snapshot the data signature so the RefreshTelemetryStatus growth
            // detector doesn't re-trigger every 500ms for already-current data.
            _lastMappingDataSignature = ComputeMappingDataSignature();

            // Unsubscribe from prior rows so stale rows can be GC'd and we
            // don't double-fire OnMappingRowPropertyChanged when re-populating
            // (dashboard switch, Reset, catalog growth).
            foreach (var r in _channelRows) r.PropertyChanged -= OnMappingRowPropertyChanged;
            _channelRows.Clear();

            if (_plugin == null)
            {
                SetMappingListLoading(true);
                return;
            }

            var result = IsCm1
                ? ChannelMappingRowFactory.BuildForCm1(_plugin)
                : IsCm2Target
                    ? ChannelMappingRowFactory.BuildForCm2(_plugin, _plugin.ActiveCm2Sender)
                    : ChannelMappingRowFactory.Build(_plugin);
            if (result.Rows == null)
            {
                // No profile + no catalog yet — show loading state, leave the
                // header hidden so we don't render a bare table.
                SetMappingListLoading(true);
                if (!string.IsNullOrEmpty(result.StatusText))
                    TelemetryMappingStatus.Text = result.StatusText;
                return;
            }

            SetMappingListLoading(false);
            foreach (var r in result.Rows)
            {
                r.PropertyChanged += OnMappingRowPropertyChanged;
                _channelRows.Add(r);
            }
            if (!string.IsNullOrEmpty(result.StatusText))
                TelemetryMappingStatus.Text = result.StatusText;
        }

        private void SetMappingListLoading(bool loading)
        {
            if (TelemetryChannelListLoading != null)
                TelemetryChannelListLoading.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
            if (TelemetryChannelListHeader != null)
                TelemetryChannelListHeader.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
