using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Azom.Devices;
using Azom.Devices.MBooster;
using Azom.Devices.Extensions;
using Azom.Protocol;
using Azom.Resources;
using Azom.Settings;
using Azom.Settings.Catalog;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;
using SimHub.Plugins.ProfilesCommon;

namespace Azom.UI
{
    /// <summary>A line of the Profiles tab's tree.</summary>
    internal sealed class ProfileNavRow
    {
        /// <summary>Stable across rebuilds: what is open and picked is kept by it.</summary>
        public string Key = "";
        public int Level;
        public DeviceProfileKind Kind;
        public Guid Page;
        /// <summary>The mBooster's settings key: each unit has a line of its own.</summary>
        public string? Unit;
        public string DeviceKey => $"{Kind}:{Page}{(Unit == null ? "" : ":" + Unit)}";
        /// <summary>Null on a game's own line.</summary>
        public IDeviceProfileStore? Store;
        /// <summary>The profile the line leads to.</summary>
        public Guid Profile;
        public string? Section;
        /// <summary>The device's name.</summary>
        public string Device = "";

        public string Title { get; set; } = "";
        public string Detail { get; set; } = "";
        public ImageSource? Art { get; set; }
        public bool InUse { get; set; }
        public bool Expandable { get; set; }
        public bool Expanded;
        public bool HasDetail => Detail.Length > 0;
        /// <summary>Above the first connected device and the first that isn't.</summary>
        public string Heading { get; set; } = "";
        public bool HasHeading => Heading.Length > 0;
        /// <summary>A device's line keeps the room without a picture, so names line up.</summary>
        public bool ShowsArt => Store != null && Title == Device;
        public double ChevronAngle => Expanded ? 90 : 0;
        public Thickness Indent => new Thickness(Level * 16, 0, 0, 0);
        public FontWeight Weight => Level == 0 ? FontWeights.SemiBold : FontWeights.Normal;
    }

    /// <summary>
    /// The Profiles tab: every device's profiles with their stored values, connected or
    /// not, per device or per game, two of them compared, a section copied to others, and
    /// whole profiles copied or deleted.
    /// Values come from <see cref="SettingsCatalog"/>'s view mode. Refreshes itself while shown.
    /// </summary>
    public partial class ProfilesPanel : UserControl
    {
        private readonly AzomPlugin _plugin;
        private readonly Action _save;
        private readonly ProfileValueView _values;
        private readonly DispatcherTimer _timer;
        private readonly EventSuppressor _suppressor = new EventSuppressor();
        private readonly HashSet<string> _open = new HashSet<string>();
        private readonly SettingsChangeLog _log = new SettingsChangeLog();

        private List<ProfileNavRow> _rows = new List<ProfileNavRow>();
        private string _navState = "", _shownState = "";
        private ProfileNavRow? _picked;
        private Guid _compareWith;
        // The last change made here, and taking it back.
        private (string Device, string Text, Action Undo)? _done;
        private List<CatalogSetting>? _copySettings;

        /// <summary>Whether a device has a page of its own to open, and opening it.</summary>
        internal Func<DeviceProfileKind, Guid, Action?>? OpenDevice;
        /// <summary>SimHub's own name and game dialog; true to keep what was entered.</summary>
        internal Func<IProfile, Task<bool>> AskProperties;
        internal Func<string, bool> Confirm;
        /// <summary>The game selected in SimHub, running or not.</summary>
        internal Func<string?> SelectedGame;

        internal ProfilesPanel(AzomPlugin plugin, Action? save = null)
        {
            _plugin = plugin;
            _save = save ?? plugin.SaveSettings;
            SelectedGame = () => _plugin.CurrentGameName;
            InitializeComponent();
            AskProperties = async p => await new ProfileProperties(p).ShowPropertiesWindow(this) == System.Windows.Forms.DialogResult.OK;
            Confirm = text => MessageBox.Show(Window.GetWindow(this), text, Strings.TabHeader_Profiles, MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK;
            _values = new ProfileValueView(this);
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, __) => Refresh(false);
            Loaded += (_, __) => { Refresh(true); _timer.Start(); };
            Unloaded += (_, __) =>
            {
                _timer.Stop();
                if (DeletedDevice) _done = null;
            };
            UserActivity.Track(this, () => _plugin);
        }

        private bool ByGame => ViewBy.SelectedIndex == 1;

        private void Refresh(bool force)
        {
            try
            {
                string state = NavState();
                if (force || state != _navState)
                {
                    _navState = state;
                    BuildNav();
                }
                ShowPicked(force);
            }
            catch (Exception ex) { MozaLog.DebugIfChanged("ui-tick-profiles", $"[AZOM] Profiles tab refresh failed: {ex}"); }
        }

        // ===== Tree =====

        private string NavState() => string.Join("\n", Lists().Select(l => $"{l.Kind}{l.Guid}{l.Store.Current?.ProfileId}:"
            + string.Join("|", l.Store.All.Select(p => $"{p.ProfileId}{p.Name}{p.GameCode}{Cars(p)}")))) + SelectedGame() + _plugin.Settings?.LastPedalsModel + IsAb6
            + string.Join("", Lists().Select(l => _plugin.DeviceProfiles?.IsAttached(l.Kind, l.Guid) == true ? '1' : '0'))
            // Which pedals an mBooster has, and on which axes, is the unit's to say.
            + string.Join("", Units().Select(u => $"{u.Key}{u.Connected?.DeviceRolesKnown}{u.Connected?.RoleMapVersion}{u.Connected?.AxisTypesComplete}{string.Join("", u.Connected?.ConnectedAxes ?? Array.Empty<bool>())}"));

        private List<(string Key, MBoosterDeviceController? Connected)> Units() =>
            _plugin.DeviceProfiles?.MBoosterUnits() ?? new List<(string, MBoosterDeviceController?)>();

        private List<(DeviceProfileKind Kind, Guid Guid, IDeviceProfileStore Store)> Lists() =>
            _plugin.DeviceProfiles?.AllStores() ?? new List<(DeviceProfileKind, Guid, IDeviceProfileStore)>();

        private static readonly DeviceProfileKind[] s_order =
        {
            DeviceProfileKind.Base, DeviceProfileKind.Wheel, DeviceProfileKind.Dash, DeviceProfileKind.Pedals, DeviceProfileKind.MBooster, DeviceProfileKind.PedalHaptics,
            DeviceProfileKind.Handbrake, DeviceProfileKind.Hgp, DeviceProfileKind.Sgp, DeviceProfileKind.Ab9, DeviceProfileKind.Stalks, DeviceProfileKind.Fcs, DeviceProfileKind.Motion,
        };

        /// <summary>A list with nothing stored in it, of a device that isn't connected.</summary>
        private bool IsBlank(DeviceProfileKind kind, Guid page, IDeviceProfileStore store)
        {
            var all = store.All;
            if (all.Count != 1) return all.Count == 0;
            if (_plugin.DeviceProfiles?.IsAttached(kind, page) == true) return false;
            var type = all[0].GetType();
            bool Holds(object? blank) => type.GetProperties().Where(p => p.DeclaringType == type && p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
                .All(p => JToken.DeepEquals(Json(p.GetValue(all[0])), Json(p.GetValue(blank))));
            if (Holds(Activator.CreateInstance(type))) return true;
            var filled = Activator.CreateInstance(type);
            _plugin.DeviceProfiles?.FillBlank(kind, page, filled);
            return Holds(filled);
            static JToken Json(object? v) => v == null ? JValue.CreateNull() : JToken.FromObject(v);
        }

        private void BuildNav()
        {
            GameText.Text = GameName(SelectedGame() ?? "");
            GamePanel.Visibility = GameText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            var names = WheelDeviceText.SimHubNames(_plugin);
            var units = Units();
            var devices = Lists().Where(l => !IsBlank(l.Kind, l.Guid, l.Store)).OrderBy(l => Array.IndexOf(s_order, l.Kind))
                .SelectMany(l => (l.Kind == DeviceProfileKind.MBooster && units.Count > 0 ? units.Select(u => (string?)u.Key) : new string?[] { null }).Select(unit =>
                {
                    string title = DeviceTitle(l.Kind, l.Guid, names) + (unit != null && units.Count > 1 ? $" (…{MBoosterDeviceController.ShortIdentity(unit)})" : "");
                    var row = new ProfileNavRow
                    {
                        Kind = l.Kind, Page = l.Guid, Unit = unit, Store = l.Store, Profile = l.Store.Current?.ProfileId ?? Guid.Empty,
                        Title = title, Device = title, Detail = NameOf(l.Store.Current), Art = DeviceThumbnails.Get(ArtKey(l.Kind, l.Guid)),
                    };
                    row.Key = row.DeviceKey;
                    return row;
                })).ToList();

            if (!ByGame)
            {
                var there = devices.ToLookup(IsAttached);
                if (there[true].FirstOrDefault() is ProfileNavRow on) on.Heading = Strings.Status_Connected;
                if (there[false].FirstOrDefault() is ProfileNavRow off) off.Heading = Strings.DeviceState_NotConnected;
                devices = there[true].Concat(there[false]).ToList();
            }
            if (_picked == null && !ByGame && devices.Count > 0) _open.Add(devices[0].Key);
            var rows = new List<ProfileNavRow>();
            if (ByGame) AddGames(rows, devices);
            else AddDevices(rows, devices);

            _rows = rows;
            using (_suppressor.Begin())
            {
                Nav.ItemsSource = rows;
                // The same line, else its parent, else the first device's profile in use.
                var pick = _picked == null ? null : rows.FirstOrDefault(r => r.Key == _picked.Key)
                    ?? rows.Where(r => r.Store != null).OrderByDescending(r => r.Key.Length).FirstOrDefault(r => _picked.Key.StartsWith(r.Key, StringComparison.Ordinal));
                pick ??= rows.FirstOrDefault(r => r.Store != null);
                Nav.SelectedItem = pick;
                Pick(pick);
            }
        }

        private void AddDevices(List<ProfileNavRow> rows, List<ProfileNavRow> devices)
        {
            foreach (var d in devices)
            {
                d.Expandable = true;
                d.Expanded = _open.Contains(d.Key);
                rows.Add(d);
                if (!d.Expanded) continue;
                var store = d.Store!;
                foreach (var p in Sorted(store))
                {
                    var row = new ProfileNavRow
                    {
                        Key = $"{d.Key}/{p.ProfileId}", Level = 1, Kind = d.Kind, Page = d.Page, Unit = d.Unit, Store = d.Store, Device = d.Title, Profile = p.ProfileId,
                        Title = NameOf(p), Detail = GameOf(p, store), InUse = ReferenceEquals(p, store.Current), Expandable = true,
                    };
                    row.Expanded = _open.Contains(row.Key);
                    rows.Add(row);
                    if (!row.Expanded) continue;
                    foreach (var s in ProfileSection.Build(Catalog(row, p).Settings))
                        rows.Add(new ProfileNavRow
                        {
                            Key = $"{row.Key}/{s.Key}", Level = 2, Kind = d.Kind, Page = d.Page, Unit = d.Unit, Store = d.Store, Device = d.Title, Profile = p.ProfileId, Section = s.Key, Title = s.Title,
                        });
                }
            }
        }

        private void AddGames(List<ProfileNavRow> rows, List<ProfileNavRow> devices)
        {
            string? running = SelectedGame();
            var games = devices.SelectMany(d => d.Store!.All).Select(p => p.GameCode).Concat(new[] { running }).Where(g => !string.IsNullOrEmpty(g))
                .Select(g => g!).Distinct(StringComparer.OrdinalIgnoreCase).Select(g => (Code: g, Name: GameName(g))).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            // A game no profile is for.
            games.Add(("", Strings.Label_OtherGames));
            foreach (var (code, name) in games)
            {
                var row = new ProfileNavRow { Key = "game:" + code, Title = name, Expandable = true };
                row.Expanded = _open.Contains(row.Key);
                rows.Add(row);
                if (!row.Expanded) continue;
                foreach (var d in devices)
                {
                    var p = d.Store!.ForGame(code);
                    rows.Add(new ProfileNavRow
                    {
                        Key = $"{row.Key}/{d.Key}", Level = 1, Kind = d.Kind, Page = d.Page, Unit = d.Unit, Store = d.Store, Device = d.Title, Profile = p?.ProfileId ?? Guid.Empty,
                        Title = d.Title, Detail = NameOf(p), Art = d.Art, InUse = p != null && ReferenceEquals(p, d.Store.Current),
                    });
                }
            }
        }

        private static string NameOf(IProfile? p) => string.IsNullOrEmpty(p?.Name) ? p?.DisplayName ?? "" : p!.Name;

        private static string Cars(IProfile p) => string.Join(", ", (p.CarChoices?.AsEnumerable() ?? Enumerable.Empty<CarChoice>())
            .Select(c => string.IsNullOrEmpty(c?.CarModel) ? c?.CarId : c!.CarModel).Where(c => !string.IsNullOrEmpty(c)).Distinct());

        /// <summary>What a profile is used for; empty for one only picked by hand.</summary>
        private static string GameOf(IProfile p, IDeviceProfileStore store)
        {
            string game = !string.IsNullOrEmpty(p.GameCode) ? p.SupportedGameManager?.Name ?? p.GameCode
                : store.All.Count == 1 ? Strings.Label_AllGames : ReferenceEquals(store.ForGame(""), p) ? Strings.Label_OtherGames : "";
            return string.Join(" · ", new[] { game, Cars(p) }.Where(t => t.Length > 0));
        }

        private static string GameName(string code)
        {
            try { return Configuration.Games.FirstOrDefault(g => string.Equals(g.Code, code, StringComparison.OrdinalIgnoreCase))?.Name ?? code; }
            catch { return code; }
        }

        /// <summary>The AB9's list is an AB6's while that was the last one connected (its id starts with the USB ids).</summary>
        private bool IsAb6 => _plugin.Settings?.LastAb9DeviceId?.Split(':') is { Length: > 1 } id && MozaUsbIds.IsAb6Pid("0x" + id[1]);

        private string DeviceTitle(DeviceProfileKind kind, Guid page, Dictionary<WheelDeviceRef, string> names)
        {
            switch (kind)
            {
                case DeviceProfileKind.Wheel:
                    var wheel = WheelDeviceRef.FromDeviceTypeId(page.ToString());
                    return wheel == null ? Strings.DeviceName_Wheel : DeviceStatusBuilder.WithoutBrand(WheelDeviceText.DeviceName(names, wheel.Prefix, wheel.Number));
                case DeviceProfileKind.Base:
                    return MozaDeviceConstants.GetBaseModelPrefix(page.ToString()) is { Length: > 0 } prefix ? BaseModelInfo.GetFriendlyName(prefix) : Strings.DeviceName_Wheelbase;
                case DeviceProfileKind.Dash:
                    return DeviceStatusBuilder.WithoutBrand(page == AzomPlugin.Cm1PageGuid ? DeviceDefinitionDeployer.DashCm1DeviceName : DeviceDefinitionDeployer.DashCm2DeviceName);
                case DeviceProfileKind.Fcs: return DeviceStatusBuilder.WithoutBrand(DeviceDefinitionDeployer.FcsDeviceName);
                case DeviceProfileKind.MBooster: return Strings.TabHeader_MBooster;
                case DeviceProfileKind.Pedals: return Strings.TabHeader_Pedals;
                case DeviceProfileKind.Handbrake: return Strings.TabHeader_Handbrake;
                case DeviceProfileKind.Hgp: return Strings.TabHeader_ShifterHgp;
                case DeviceProfileKind.Sgp: return Strings.TabHeader_ShifterSgp;
                case DeviceProfileKind.Ab9: return IsAb6 ? DeviceThumbnails.Ab6 : Strings.TabHeader_Ab9Shifter;
                case DeviceProfileKind.PedalHaptics: return Strings.TabHeader_PedalHaptics;
                case DeviceProfileKind.Stalks: return Strings.TabHeader_Stalks;
                case DeviceProfileKind.Motion: return "HMA150";
                default: return kind.ToString();
            }
        }

        private string ArtKey(DeviceProfileKind kind, Guid page) => kind switch
        {
            DeviceProfileKind.Wheel => WheelDeviceRef.FromDeviceTypeId(page.ToString())?.Prefix ?? "",
            DeviceProfileKind.Base => MozaDeviceConstants.GetBaseModelPrefix(page.ToString()) is { Length: > 0 } p ? DeviceDefinitionDeployer.BaseThumbnailKey(p) : "",
            DeviceProfileKind.Dash => page == AzomPlugin.Cm1PageGuid ? DeviceDefinitionDeployer.DashCm1ThumbnailKey : DeviceDefinitionDeployer.DashCm2ThumbnailKey,
            DeviceProfileKind.Fcs => DeviceDefinitionDeployer.FcsThumbnailKey,
            DeviceProfileKind.MBooster => DeviceDefinitionDeployer.MBoosterThumbnailKey,
            DeviceProfileKind.PedalHaptics => DeviceDefinitionDeployer.PedalHapticsThumbnailKey,
            // Any pedals' picture until theirs is known; passive ones on an mBooster never say.
            DeviceProfileKind.Pedals => DeviceThumbnails.KeyForPedals(_plugin.Settings?.LastPedalsModel) is var key && DeviceThumbnails.Get(key) != null
                ? key : DeviceThumbnails.PassivePedal,
            DeviceProfileKind.Handbrake => DeviceThumbnails.Handbrake,
            DeviceProfileKind.Hgp => DeviceThumbnails.ShifterHgp,
            DeviceProfileKind.Sgp => DeviceThumbnails.ShifterSgp,
            DeviceProfileKind.Ab9 => IsAb6 ? DeviceThumbnails.Ab6 : DeviceThumbnails.Ab9,
            DeviceProfileKind.Stalks => DeviceThumbnails.Stalks,
            DeviceProfileKind.Motion => DeviceThumbnails.Motion,
            _ => "",
        };

        private void ViewBy_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_plugin == null || !IsLoaded) return;
            _picked = null;
            if (ByGame && !_open.Any(k => k.StartsWith("game:", StringComparison.Ordinal))) _open.Add("game:" + SelectedGame());
            Refresh(true);
        }

        private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressor.Suppressed || !(Nav.SelectedItem is ProfileNavRow row)) return;
            // A game has nothing to show by itself.
            if (row.Store == null)
            {
                Toggle(row, true);
                return;
            }
            Pick(row);
            if (row.Level == 0) Toggle(row, true);
            else ShowPicked(true);
        }

        private void Chevron_Click(object sender, MouseButtonEventArgs e)
        {
            if (!((sender as FrameworkElement)?.DataContext is ProfileNavRow { Expandable: true } row)) return;
            e.Handled = true;
            Toggle(row, !row.Expanded);
        }

        // Picking a line opens it; one picked already opens here.
        private void Row_Click(object sender, MouseButtonEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is ProfileNavRow { Expandable: true, Expanded: false } row && ReferenceEquals(row, Nav.SelectedItem)) Toggle(row, true);
        }

        private void Nav_KeyDown(object sender, KeyEventArgs e)
        {
            if (!(Nav.SelectedItem is ProfileNavRow row) || !row.Expandable) return;
            if (e.Key != Key.Right && e.Key != Key.Left && e.Key != Key.Space) return;
            Toggle(row, e.Key == Key.Space ? !row.Expanded : e.Key == Key.Right);
            e.Handled = true;
            // The rebuilt line takes the focus back.
            Dispatcher.BeginInvoke(new Action(() => (Nav.ItemContainerGenerator.ContainerFromItem(Nav.SelectedItem) as ListBoxItem)?.Focus()), DispatcherPriority.Input);
        }

        private void Toggle(ProfileNavRow row, bool open)
        {
            if (open == row.Expanded)
            {
                ShowPicked(false);
                return;
            }
            if (open) _open.Add(row.Key);
            else _open.Remove(row.Key);
            Refresh(true);
        }

        private void Pick(ProfileNavRow? row)
        {
            if (!ReferenceEquals(row?.Store, _picked?.Store)) _compareWith = Guid.Empty;
            _picked = row;
        }

        // ===== Values =====

        private SettingsCatalog Catalog(ProfileNavRow row, object? profile) => new SettingsCatalog(_plugin, new CatalogView(row.Kind, row.Page, profile, row.Unit));

        private void ShowPicked(bool force)
        {
            var row = _picked;
            var store = row?.Store;
            var profile = store?.All.FirstOrDefault(p => p.ProfileId == row!.Profile) ?? store?.Current;
            var other = store?.All.FirstOrDefault(p => p.ProfileId == _compareWith && !ReferenceEquals(p, profile));
            Header.Visibility = profile != null ? Visibility.Visible : Visibility.Collapsed;
            if (row == null || profile == null)
            {
                Sections.Children.Clear();
                _shownState = "";
                ShowDone(row);
                return;
            }
            ShowOpenButton(row);
            NewButton.Visibility = DeleteAllButton.Visibility = row.Level == 0 ? Visibility.Visible : Visibility.Collapsed;
            DeleteButton.Visibility = row.Level > 0 && row.Section == null && OwnsProfiles(row) && store!.All.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            CopyAllButton.Visibility = row.Level > 0 && row.Section == null ? Visibility.Visible : Visibility.Collapsed;
            DeleteAllButton.Content = IsAttached(row) ? Strings.Button_DeleteAllProfiles : Strings.Button_DeleteDevice;
            if (row.Level == 0)
            {
                ShowProfiles(row, force);
                return;
            }

            var catalog = Catalog(row, profile);
            var sections = ProfileSection.Build(catalog.Settings.Where(s => s.Unused == null || Counts(s, profile) || (other != null && Counts(s, other)))).Where(s => row.Section == null || s.Key == row.Section).ToList();
            bool Counts(CatalogSetting s, object p) => !s.Unused!(id => catalog.Settings.FirstOrDefault(x => x.Id == id) is CatalogSetting x && x.Get(Target(x, p)) is JToken raw && raw.Type != JTokenType.Null ? x.Value.Show(raw) : null);
            // Everything drawn below, so a tick that changes nothing redraws nothing.
            _shown = (catalog, sections.SelectMany(s => s.Settings).ToList(), profile);
            string state = row.Key + profile.ProfileId + other?.ProfileId + string.Join("|", store!.All.Select(p => p.ProfileId + p.Name))
                + string.Join("\n", sections.SelectMany(s => s.Settings).Select(s => s.Id + s.Get(Target(s, profile)) + s.OnDevice?.Invoke() + (other == null ? null : s.Get(Target(s, other)))));
            if (!force && state == _shownState) return;
            bool sameView = _shownState.StartsWith(row.Key + profile.ProfileId, StringComparison.Ordinal);
            _shownState = state;

            TitleText.Text = NameOf(profile);
            SubtitleText.Text = string.Join(" · ", new[] { row.Device, GameOf(profile, store) }.Where(t => t.Length > 0));
            FillCompare(store, profile, other);
            ShowDone(row);

            double at = Scroll.VerticalOffset;
            Sections.Children.Clear();
            foreach (var s in sections)
                if (Card(s, catalog, profile, other) is UIElement card) Sections.Children.Add(card);
            if (Sections.Children.Count == 0)
                Sections.Children.Add(new TextBlock
                {
                    Text = other != null ? Strings.Status_ProfilesSame : Strings.Label_ProfileNotSet, Margin = new Thickness(4, 10, 0, 0), Style = TryFindResource("MutedHintText") as Style,
                });
            if (sameView) Scroll.ScrollToVerticalOffset(at);
            else Scroll.ScrollToTop();
        }

        /// <summary>A device's page: its profiles, each opened by a click.</summary>
        private void ShowProfiles(ProfileNavRow device, bool force)
        {
            var store = device.Store!;
            bool owns = OwnsProfiles(device);
            string state = device.Key + "|" + owns + store.Current?.ProfileId + string.Join("\n", store.All.Select(p => p.ProfileId + p.Name + GameOf(p, store)));
            if (!force && state == _shownState) return;
            bool sameView = _shownState.StartsWith(device.Key + "|", StringComparison.Ordinal);
            _shownState = state;

            TitleText.Text = device.Device;
            SubtitleText.Text = $"{Strings.TabHeader_Profiles}: {store.All.Count}";
            ComparePanel.Visibility = Visibility.Collapsed;
            ShowDone(device);

            double at = Scroll.VerticalOffset;
            Sections.Children.Clear();
            foreach (var p in Sorted(store)) Sections.Children.Add(ProfileLine(device, store, p));
            if (sameView) Scroll.ScrollToVerticalOffset(at);
            else Scroll.ScrollToTop();
        }

        private static IEnumerable<IProfile> Sorted(IDeviceProfileStore store) =>
            store.All.OrderBy(p => string.IsNullOrEmpty(p.GameCode) ? 0 : 1).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase);

        private UIElement ProfileLine(ProfileNavRow device, IDeviceProfileStore store, IProfile p)
        {
            Brush? Themed(string key) => TryFindResource(key) as Brush;
            var line = new DockPanel();
            void Put(UIElement element, Dock side)
            {
                DockPanel.SetDock(element, side);
                line.Children.Add(element);
            }
            void Action(string text, string? style, Action run)
            {
                var b = new Button { Content = text, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                if (style != null) b.Style = TryFindResource(style) as Style;
                System.Windows.Automation.AutomationProperties.SetName(b, $"{text}: {NameOf(p)}");
                b.Click += (_, __) => run();
                Put(b, Dock.Right);
            }
            bool owns = OwnsProfiles(device);
            if (owns && store.All.Count > 1) Action(Strings.Label_Delete, "MozaButtonDanger", () => DeleteProfile(device, store, p));
            Action(Strings.Button_McpCopy, null, () => _ = CopyProfile(device, store, p));
            if (owns) Action(Strings.Button_EditProfile, null, () => _ = EditProfile(device, store, p));
            if (ReferenceEquals(p, store.Current))
            {
                var inUse = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 8, 0) };
                inUse.Children.Add(new System.Windows.Shapes.Ellipse { Width = 7, Height = 7, Fill = Themed("GreenBrush"), Margin = new Thickness(0, 1, 5, 0) });
                inUse.Children.Add(new TextBlock { Text = Strings.Label_ProfileInUse, FontSize = 11, Foreground = Themed("TextDimBrush") });
                Put(inUse, Dock.Right);
            }
            else if (owns) Action(Strings.Button_UseProfile, null, () => UseProfile(device, store, p));
            var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            names.Children.Add(new TextBlock { Text = NameOf(p), FontWeight = FontWeights.SemiBold, Foreground = Themed("TextBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
            if (GameOf(p, store) is { Length: > 0 } game)
                names.Children.Add(new TextBlock { Text = game, FontSize = 11.5, Foreground = Themed("TextFaintBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
            line.Children.Add(names);

            var card = new Border
            {
                Background = Themed("BgCardBrush"), BorderBrush = Themed("BorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
                Padding = new Thickness(14, 8, 10, 8), MinHeight = 50, Margin = new Thickness(0, 0, 0, 6), Cursor = Cursors.Hand, Child = line,
            };
            card.MouseEnter += (_, __) => card.Background = Themed("BgCardHoverBrush");
            card.MouseLeave += (_, __) => card.Background = Themed("BgCardBrush");
            card.MouseLeftButtonUp += (_, __) => OpenProfile(device, p);
            return card;
        }

        private void OpenProfile(ProfileNavRow device, IProfile p)
        {
            if (_open.Add(device.Key)) Refresh(true);
            if (_rows.FirstOrDefault(r => r.Key == $"{device.Key}/{p.ProfileId}") is not ProfileNavRow row) return;
            Nav.SelectedItem = row;
            Nav.ScrollIntoView(row);
        }

        /// <summary>What a setting is read from: the profile, or what every profile shares.</summary>
        private static object Target(CatalogSetting s, object profile) => s.List.IsProfiled ? profile : s.List.Profiles().FirstOrDefault()?.Target ?? profile;

        private void FillCompare(IDeviceProfileStore store, IProfile profile, IProfile? other)
        {
            using (_suppressor.Begin())
            {
                CompareCombo.ItemsSource = new[] { new KeyValuePair<Guid, string>(Guid.Empty, Strings.Option_None) }
                    .Concat(store.All.Where(p => !ReferenceEquals(p, profile)).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
                        .Select(p => new KeyValuePair<Guid, string>(p.ProfileId, NameOf(p)))).ToList();
                CompareCombo.SelectedValue = other?.ProfileId ?? Guid.Empty;
            }
            ComparePanel.Visibility = store.All.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Compare_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressor.Suppressed || !(CompareCombo.SelectedValue is Guid id)) return;
            _compareWith = id;
            ShowPicked(true);
        }

        private UIElement? Card(ProfileSection section, SettingsCatalog catalog, IProfile profile, IProfile? other)
        {
            var rows = other == null ? section.Rows
                : section.Rows.Where(r => r.Settings.Any(s => !JToken.DeepEquals(Shown(s, profile), Shown(s, other)))).ToList();
            // Of many alike (a clutch's lines, every dashboard's channels) only the ones in use.
            bool IsSet(ProfileRow r) => new[] { profile, other }.Any(p => p != null && ProfileText.Of(r, Target(r.Settings[0], p)) != null);
            rows = rows.Where(r => !(r.Settings[0].Value is TableValue || r.Settings[0].Value is FieldsValue) || IsSet(r)).ToList();
            if (rows.Count == 0) return null;

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 300 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
            if (other != null) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
            int line = 0;
            void Put(UIElement element, int column, int span = 1)
            {
                Grid.SetRow(element, line);
                Grid.SetColumn(element, column);
                Grid.SetColumnSpan(element, span);
                grid.Children.Add(element);
            }
            void Next()
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                line = grid.RowDefinitions.Count - 1;
            }
            TextBlock Caption(string text, double top) => new TextBlock
            {
                Text = text, FontWeight = FontWeights.SemiBold, Foreground = TryFindResource("TextDimBrush") as Brush, Margin = new Thickness(0, top, 12, 4), TextTrimming = TextTrimming.CharacterEllipsis,
            };

            if (other != null)
            {
                Next();
                Put(Caption(NameOf(profile), 0), 1);
                Put(Caption(NameOf(other), 0), 2);
            }
            string group = "";
            foreach (var r in rows)
            {
                if (r.Group != group && r.Group.Length > 0)
                {
                    Next();
                    Put(Caption(r.Group, line == 0 ? 0 : 12), 0, grid.ColumnDefinitions.Count);
                }
                group = r.Group;
                Next();
                bool wide = other == null && r.Settings[0].Value is TableValue;
                var label = new TextBlock
                {
                    Text = r.Shared ? $"{r.Label} ({Strings.Label_GlobalSettings})" : r.Label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top,
                    Foreground = TryFindResource("TextBrush") as Brush, Margin = new Thickness(0, 4, 16, 4),
                };
                Put(label, 0, wide ? 2 : 1);
                if (wide)
                {
                    Next();
                    AddValue(r, profile, 0, 2);
                    continue;
                }
                AddValue(r, profile, 1);
                if (other != null) AddValue(r, other, 2);
            }

            void AddValue(ProfileRow r, object from, int column, int span = 1)
            {
                var value = (FrameworkElement)_values.Build(r, Target(r.Settings[0], from), other == null ? null : Target(r.Settings[0], ReferenceEquals(from, profile) ? other : profile));
                value.Margin = new Thickness(span > 1 ? 16 : 0, 4, 16, 4);
                // Nothing of a switched-off effect plays.
                if (r.Switch != null && r.Switch.Get(Target(r.Switch, from)) is JValue { Value: false }) value.Opacity = 0.5;
                Put(value, column, span);
            }

            var card = new MozaControls.SectionCard { Title = section.Title.ToUpper(System.Globalization.CultureInfo.CurrentUICulture), Icon = TryFindResource(section.Icon) as Geometry, Content = grid, Padding = new Thickness(18, 12, 18, 12) };
            // Long, and the same story for every dashboard.
            if (rows.Any(r => r.Settings[0].Value is TableValue))
            {
                card.IsCollapsible = true;
                card.IsExpanded = _picked?.Section != null || other != null;
            }
            var others = catalog.Viewed.Profiles().Where(p => p.Id != profile.ProfileId).ToList();
            if (others.Count > 0 && section.Settings.Any(s => s.List.IsProfiled))
            {
                var copy = new Button { Content = Strings.Button_McpCopy, ToolTip = Strings.Button_CopyToProfiles, VerticalAlignment = VerticalAlignment.Center };
                System.Windows.Automation.AutomationProperties.SetName(copy, $"{Strings.Button_CopyToProfiles}: {section.Title}");
                copy.Click += (_, __) => AskCopy(copy, section.Settings, section.Title, profile, others, false);
                card.Header = copy;
            }
            return card;
        }

        private static JToken? Shown(CatalogSetting s, object profile) => SettingsChanger.Shown(s, Target(s, profile));

        // ===== Copy to other profiles =====

        private string _copyTitle = "";
        private (SettingsCatalog Catalog, List<CatalogSetting> Settings, IProfile Profile)? _shown;

        /// <summary>The whole profile, to others or to a new one.</summary>
        private void CopyAll_Click(object sender, RoutedEventArgs e)
        {
            if (!(_picked is { Store: IDeviceProfileStore store } row) || !(_shown is var (catalog, settings, profile))) return;
            var others = catalog.Viewed.Profiles().Where(p => p.Id != profile.ProfileId).ToList();
            if (others.Count > 0) AskCopy(CopyAllButton, settings, NameOf(profile), profile, others, true);
            else _ = CopyProfile(row, store, profile);
        }

        private void AskCopy(Button button, IEnumerable<CatalogSetting> settings, string title, IProfile from, List<CatalogProfile> others, bool orNew)
        {
            // A dashboard without channels here keeps the ones it has there.
            _copySettings = settings.Where(s => !(s.Value is TableValue) || s.Get(from) is JToken raw && raw.Type != JTokenType.Null).ToList();
            _copyTitle = title;
            CopyTargets.Children.Clear();
            if (orNew) Offer(Strings.Button_NewProfile, null);
            foreach (var p in others.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)) Offer(p.Game.Length > 0 ? $"{p.Name} · {GameName(p.Game)}" : p.Name, p);
            void Offer(string text, CatalogProfile? to)
            {
                var box = new CheckBox { Content = text, Tag = to, Margin = new Thickness(0, 3, 0, 3) };
                box.Checked += (_, __) => UpdateCopyButton();
                box.Unchecked += (_, __) => UpdateCopyButton();
                CopyTargets.Children.Add(box);
            }
            UpdateCopyButton();
            CopyPopup.PlacementTarget = button;
            CopyPopup.IsOpen = true;
        }

        /// <summary>The ticked profiles; null stands for a new one.</summary>
        private List<CatalogProfile?> CopyTo => CopyTargets.Children.OfType<CheckBox>().Where(b => b.IsChecked == true).Select(b => (CatalogProfile?)b.Tag).ToList();
        private void UpdateCopyButton() => CopyButton.IsEnabled = CopyTo.Count > 0;

        private void Copy_Click(object sender, RoutedEventArgs e)
        {
            CopyPopup.IsOpen = false;
            var row = _picked;
            var ticked = CopyTo;
            var to = ticked.OfType<CatalogProfile>().ToList();
            if (row?.Store == null || _copySettings == null || ticked.Count == 0) return;
            var source = row.Store.All.FirstOrDefault(p => p.ProfileId == row.Profile) ?? row.Store.Current;
            if (source == null) return;
            if (to.Count < ticked.Count) _ = CopyProfile(row, row.Store, source);
            if (to.Count == 0) return;
            var result = Changer(row, source).Copy(_copySettings, new CatalogProfile { Id = source.ProfileId, Target = source }, to);
            string text = $"{_copyTitle} → {string.Join(", ", to.Select(p => p.Name))}";
            if (result["undo_id"] is JValue id) _done = (row.DeviceKey, text, () => Report(Changer(row, source).Undo((string)id!)));
            MozaLog.Info($"[AZOM] Profiles tab: copied {row.Kind} '{NameOf(source)}' {text}");
            Report(result);
        }

        private void Undo_Click(object sender, RoutedEventArgs e)
        {
            if (!(_done is var (device, text, undo))) return;
            _done = null;
            MozaLog.Info($"[AZOM] Profiles tab: undoing {device.Split(':')[0]} {text}");
            undo();
        }

        // ===== Whole profiles =====

        private Task CopyProfile(ProfileNavRow device, IDeviceProfileStore store, IProfile p) =>
            Ask(device, store.Copy(p), copy =>
            {
                store.Add(copy);
                return $"copied '{NameOf(p)}' to '{NameOf(copy)}'";
            });

        private void New_Click(object sender, RoutedEventArgs e)
        {
            if (!(_picked is { Level: 0, Store: IDeviceProfileStore store } device)) return;
            _ = Ask(device, store.New(Strings.Button_NewProfile), p =>
            {
                store.Add(p);
                return $"added '{NameOf(p)}'";
            });
        }

        private Task EditProfile(ProfileNavRow device, IDeviceProfileStore store, IProfile p)
        {
            var edited = store.Copy(p);
            edited.Name = p.Name;
            return Ask(device, edited, _ =>
            {
                string was = NameOf(p);
                store.Edit(p, edited);
                return $"edited '{was}', now '{NameOf(p)}' for '{p.GameCode}'";
            });
        }

        // Name, game and cars in SimHub's dialog, then keep the result.
        private async Task Ask(ProfileNavRow device, IProfile p, Func<IProfile, string> keep)
        {
            try
            {
                if (!await AskProperties(p)) return;
                MozaLog.Info($"[AZOM] Profiles tab: {device.Kind}: {keep(p)}");
                _save();
                Refresh(true);
            }
            catch (Exception ex) { MozaLog.Warn($"[AZOM] Profiles tab: {device.Kind} profile not changed: {ex}"); }
        }

        private void UseProfile(ProfileNavRow device, IDeviceProfileStore store, IProfile p)
        {
            if (store.PicksAgainFor(p) is string game && !Confirm(string.Format(Strings.Dialog_UseOtherGame, NameOf(p), GameName(p.GameCode), GameName(game)))) return;
            MozaLog.Info($"[AZOM] Profiles tab: using {device.Kind} profile '{NameOf(p)}'");
            store.Use(p);
            _save();
            Refresh(true);
        }

        private void DeleteProfile(ProfileNavRow device, IDeviceProfileStore store, IProfile p)
        {
            MozaLog.Info($"[AZOM] Profiles tab: deleting {device.Kind} profile '{NameOf(p)}'");
            Deleted(device, NameOf(p), store.Remove(p, SelectedGame() ?? ""));
        }

        private void Delete_Click(object sender, RoutedEventArgs e)
        {
            if (_picked is { Store: IDeviceProfileStore store } row && _shown is var (_, _, profile)) DeleteProfile(row, store, profile);
        }

        private bool IsAttached(ProfileNavRow device) => device.Unit == null ? _plugin.DeviceProfiles?.IsAttached(device.Kind, device.Page) == true
            : Units().Any(u => u.Key == device.Unit && u.Connected != null);

        /// <summary>False for an mBooster that isn't there while another one is: the profiles are
        /// both units', so one is deleted, edited or put in use from the connected one. Adding one is harmless.</summary>
        private bool OwnsProfiles(ProfileNavRow device) => device.Unit == null || IsAttached(device) || Units().All(u => u.Connected == null);

        private void DeleteAll_Click(object sender, RoutedEventArgs e)
        {
            if (!(_picked is { Level: 0, Store: IDeviceProfileStore store } device)) return;
            // One that is connected needs a list and keeps its other settings.
            if (!IsAttached(device))
            {
                if (!Confirm(string.Format(Strings.Dialog_DeleteDevice, device.Device))) return;
                Deleted(device, device.Device, device.Unit != null && Units().Count > 1
                    ? _plugin.DeviceProfiles!.DeleteMBooster(device.Unit) : _plugin.DeviceProfiles!.DeleteDevice(device.Kind, device.Page));
                return;
            }
            if (!Confirm(string.Format(Strings.Dialog_DeleteAllProfiles,
                    string.Join(", ", _rows.Where(r => r.Level == 0 && ReferenceEquals(r.Store, store)).Select(r => r.Device)), store.All.Count))) return;
            MozaLog.Info($"[AZOM] Profiles tab: deleting all {store.All.Count} {device.Kind} profiles (page {device.Page:N})");
            Deleted(device, $"{device.Device} ({store.All.Count})", store.Clear());
        }

        private void Deleted(ProfileNavRow device, string what, Action undo)
        {
            _done = (device.DeviceKey, string.Format(Strings.Status_ProfilesDeletedFmt, what), () =>
            {
                undo();
                _save();
                _picked = device;
                Refresh(true);
            });
            _save();
            Refresh(true);
        }

        private SettingsChanger Changer(ProfileNavRow row, object source) =>
            new SettingsChanger(Catalog(row, source).Settings, _log, _save);

        private void Report(JObject result)
        {
            foreach (var part in new[] { "failed", "not_undone" })
                if (result[part] is JToken problem) MozaLog.Warn($"[AZOM] Profiles tab: {part}: {problem.ToString(Newtonsoft.Json.Formatting.None)}");
            ShowPicked(true);
            if (result["failed"] == null && result["not_undone"] == null) return;
            CopiedText.Text = $"{Strings.DeviceState_Error}: {string.Join("; ", new[] { result["failed"], result["not_undone"] }.Where(p => p != null).SelectMany(p => p!).Select(p => (string?)(p["error"] ?? p["why"])).Distinct())}";
            CopiedBar.Visibility = Visibility.Visible;
        }

        /// <summary>The last change removed a whole device from the tree.</summary>
        private bool DeletedDevice => _done is var (device, _, _) && !_rows.Any(r => r.Store != null && r.DeviceKey == device);

        private void ShowDone(ProfileNavRow? row)
        {
            bool here = DeletedDevice || _done is var (device, _, _) && device == row?.DeviceKey;
            CopiedBar.Visibility = here ? Visibility.Visible : Visibility.Collapsed;
            UndoButton.Visibility = here ? Visibility.Visible : Visibility.Collapsed;
            if (here) CopiedText.Text = _done!.Value.Text;
        }

        // ===== Open =====

        private void ShowOpenButton(ProfileNavRow row)
        {
            var vis = OwnsProfiles(row) && OpenDevice?.Invoke(row.Kind, row.Page) != null ? Visibility.Visible : Visibility.Collapsed;
            if (OpenButton.Visibility != vis) OpenButton.Visibility = vis;
        }

        private void Open_Click(object sender, RoutedEventArgs e)
        {
            if (_picked != null) OpenDevice?.Invoke(_picked.Kind, _picked.Page)?.Invoke();
        }
    }
}
