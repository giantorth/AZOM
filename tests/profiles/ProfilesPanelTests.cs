using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Azom;
using Azom.Devices;
using Azom.Devices.MBooster;
using Azom.Resources;
using Azom.Settings;
using Azom.Settings.Catalog;
using Azom.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ProfileTests
{
    /// <summary>The Profiles tab: its words, and the whole tab on stored settings. Uses the file named in
    /// PROFILE_TESTS_SETTINGS, else a fixture; saves pictures to the folder in PROFILE_TESTS_PICTURES.</summary>
    public static class ProfilesPanelTests
    {
        private static AzomPluginSettings Load()
        {
            string file = Environment.GetEnvironmentVariable("PROFILE_TESTS_SETTINGS");
            if (string.IsNullOrEmpty(file))
                file = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\..\settings-roundtrip\fixtures\v2-all-page-settings.json"));
            var s = JsonConvert.DeserializeObject<AzomPluginSettings>(File.ReadAllText(file));
            DeviceProfileMigration.Run(s);
            DeviceProfileMigration.SplitMain(s);
            return s;
        }

        private static IEnumerable<CatalogValue> Parts(CatalogValue v)
        {
            yield return v;
            var inner = v is ListValue l ? new[] { l.Item } : v is TableValue t ? new[] { t.Item } : v is FieldsValue f ? f.Fields.Select(x => x.Value).ToArray() : new CatalogValue[0];
            foreach (var x in inner.SelectMany(Parts)) yield return x;
        }

        public static void TestEveryWordIsTranslated()
        {
            var plugin = CatalogViewTests.Plugin(Load());
            var missing = new SortedSet<string>();
            int sections = 0;
            foreach (var (kind, guid, store) in plugin.DeviceProfiles.AllStores())
                foreach (var p in store.All)
                {
                    var built = ProfileSection.Build(new SettingsCatalog(plugin, new CatalogView(kind, guid, p)).Settings);
                    sections += built.Count;
                    foreach (var row in built.SelectMany(s => s.Rows))
                    {
                        ProfileText.Of(row, row.Shared ? row.Settings[0].List.Profiles().First().Target : p);
                        foreach (var v in row.Settings.SelectMany(s => Parts(s.Value)))
                        {
                            if (v is ChoiceValue c) foreach (var n in c.Names.Where(n => ProfileText.Choice(n) == null)) missing.Add(row.Settings[0].Id + "=" + n);
                            if (v is FieldsValue f) foreach (var n in f.Fields.Where(n => ProfileText.Field(n.Name) == null)) missing.Add(row.Settings[0].Id + "." + n.Name);
                        }
                    }
                }
            Check.True(sections > 0, "sections were built");
            Check.Equal("", string.Join(", ", missing), "words without a translation");
        }

        private static void Settle() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

        private static void Picture(FrameworkElement root, string name)
        {
            string folder = Environment.GetEnvironmentVariable("PROFILE_TESTS_PICTURES");
            if (string.IsNullOrEmpty(folder)) return;
            var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(root);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bmp));
            using (var f = File.Create(Path.Combine(folder, name + ".png"))) png.Save(f);
        }

        private static IEnumerable<T> Inside<T>(DependencyObject root) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T t) yield return t;
                foreach (var x in Inside<T>(child)) yield return x;
            }
        }

        private static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

        public static void TestCopyAndUndoOnTheTab()
        {
            MozaPedalsProfile Pedals(string name, int max) => new MozaPedalsProfile { Name = name, PedalsThrottleMax = max, PedalsBrakeMax = max };
            MozaPedalsProfile a = Pedals("A", 80), b = Pedals("B", 90), c = Pedals("C", 95);
            var list = new MozaPedalsProfileStore();
            foreach (var p in new[] { a, b, c }) list.Profiles.Add(p);
            list.CurrentProfile = a;
            int saved = 0;
            if (Application.Current == null) new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var panel = new ProfilesPanel(CatalogViewTests.Plugin(CatalogViewTests.Settings(r => r.Pedals = list)), () => saved++);
            using (new HwndSource(new HwndSourceParameters("profiles", 1100, 900) { WindowStyle = 0 }) { RootVisual = new Border { Width = 1100, Height = 860, Child = panel } })
            {
                Settle();
                panel.Nav.SelectedItem = panel.Nav.Items.Cast<ProfileNavRow>().First(r => r.Level == 1 && r.Title == "A");
                Settle();
                // The first section is the throttle.
                Click(Inside<Button>(panel.Sections.Children[0]).First());
                Check.True(!panel.CopyButton.IsEnabled, "nothing to copy to yet");
                var boxes = panel.CopyTargets.Children.OfType<CheckBox>().ToList();
                Check.Equal("B,C", string.Join(",", boxes.Select(x => x.Content)), "the other profiles are offered");
                boxes[0].IsChecked = true;
                Click(panel.CopyButton);
                Settle();
                Check.Equal("80,90,95", $"{b.PedalsThrottleMax},{b.PedalsBrakeMax},{c.PedalsThrottleMax}", "only the section, only to the chosen profile");
                Check.True(panel.CopiedBar.Visibility == Visibility.Visible && saved == 1, "undo is offered and the copy saved");
                Click(panel.UndoButton);
                Settle();
                Check.Equal(90, b.PedalsThrottleMax, "undone");
                Check.True(panel.CopiedBar.Visibility == Visibility.Collapsed && saved == 2, "undo is gone and saved");

                Check.True(panel.CopyAllButton.Visibility == Visibility.Visible, "the whole profile can be copied");
                Click(panel.CopyAllButton);
                Picture((FrameworkElement)panel.Parent, "copy-all");
                boxes = panel.CopyTargets.Children.OfType<CheckBox>().ToList();
                Check.Equal(Strings.Button_NewProfile + ",B,C", string.Join(",", boxes.Select(x => x.Content)), "to a new one or the others");
                boxes[1].IsChecked = true;
                Click(panel.CopyButton);
                Settle();
                Check.Equal("80,80,95,95,3", $"{b.PedalsThrottleMax},{b.PedalsBrakeMax},{c.PedalsThrottleMax},{c.PedalsBrakeMax},{list.Profiles.Count}", "every section, only to the chosen profile");
                Click(panel.UndoButton);
                Settle();
                Check.Equal("90,90,B", $"{b.PedalsThrottleMax},{b.PedalsBrakeMax},{b.Name}", "one undo for all of it");

                panel.AskProperties = p => { p.Name = "D"; return System.Threading.Tasks.Task.FromResult(true); };
                Click(panel.CopyAllButton);
                foreach (var box in panel.CopyTargets.Children.OfType<CheckBox>().Where(x => !Equals(x.Content, "B"))) box.IsChecked = true;
                Click(panel.CopyButton);
                Settle();
                Check.Equal("A80,B90,C80,D80", string.Join(",", list.Profiles.Select(p => p.Name + p.PedalsThrottleMax)), "to a new one and another together");
                Check.True(ReferenceEquals(list.CurrentProfile, a), "the one in use stays");

                panel.Nav.SelectedItem = panel.Nav.Items.Cast<ProfileNavRow>().First(r => r.Level == 1 && r.Title == "B");
                Settle();
                Check.True(panel.DeleteButton.Visibility == Visibility.Visible, "and deleted");
                Click(panel.DeleteButton);
                Settle();
                Check.Equal("A,C,D", string.Join(",", list.Profiles.Select(p => p.Name)), "only the one shown");
                Check.Equal(0, ((ProfileNavRow)panel.Nav.SelectedItem).Level, "then the device's page");
                Check.True(panel.DeleteButton.Visibility == Visibility.Collapsed && panel.CopyAllButton.Visibility == Visibility.Collapsed, "which has both per line");
                Click(panel.UndoButton);
                Settle();
                Check.Equal("A,B,C,D", string.Join(",", list.Profiles.Select(p => p.Name)), "back in its place");
                Check.Equal("B", ((ProfileNavRow)panel.Nav.SelectedItem).Title, "and shown again");
            }
        }

        public static void TestWheelScrollsTheTree()
        {
            var list = new MozaPedalsProfileStore();
            for (int i = 0; i < 60; i++) list.Profiles.Add(new MozaPedalsProfile { Name = "P" + i.ToString("00"), PedalsThrottleMax = i });
            list.CurrentProfile = list.Profiles[0];
            if (Application.Current == null) new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var panel = new ProfilesPanel(CatalogViewTests.Plugin(CatalogViewTests.Settings(r => r.Pedals = list)), () => { });
            using (new HwndSource(new HwndSourceParameters("profiles", 1100, 500) { WindowStyle = 0 }) { RootVisual = new Border { Width = 1100, Height = 460, Child = panel } })
            {
                Settle();
                string Top() => Inside<ListBoxItem>(panel.Nav).Where(x => x.TranslatePoint(new Point(0, x.ActualHeight / 2), panel.Nav).Y > 0)
                    .OrderBy(x => x.TranslatePoint(new Point(), panel.Nav).Y).Select(x => ((ProfileNavRow)x.DataContext).Key).First();
                void Wheel(int delta)
                {
                    Inside<ListBoxItem>(panel.Nav).First().RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.MouseWheelEvent });
                    Settle();
                }
                var keys = panel.Nav.Items.Cast<ProfileNavRow>().Select(r => r.Key).ToList();
                Check.True(keys.Count > 60, "the device is open");
                Wheel(-120);
                Check.Equal(SystemParameters.WheelScrollLines, keys.IndexOf(Top()), "rows per notch");
                Wheel(-120);
                Check.Equal(2 * SystemParameters.WheelScrollLines, keys.IndexOf(Top()), "rows after two notches");
                Wheel(120);
                Wheel(120);
                Check.Equal(0, keys.IndexOf(Top()), "back at the top");
            }
        }

        public static void TestActiveShifterByItsLastId()
        {
            if (Application.Current == null) new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            foreach (var (id, name) in new[] { ("346E:1002:X", "AB6"), ("346E:1000:X", "AB9"), ("", "AB9") })
            {
                var list = new MozaAb9ProfileStore();
                foreach (var n in new[] { "A", "B" }) list.Profiles.Add(new MozaAb9Profile { Name = n });
                list.CurrentProfile = list.Profiles[0];
                var settings = CatalogViewTests.Settings(r => r.Ab9 = list);
                settings.LastAb9DeviceId = id;
                var panel = new ProfilesPanel(CatalogViewTests.Plugin(settings), () => { });
                using (new HwndSource(new HwndSourceParameters("profiles", 1100, 500) { WindowStyle = 0 }) { RootVisual = new Border { Width = 1100, Height = 460, Child = panel } })
                {
                    Settle();
                    var row = panel.Nav.Items.Cast<ProfileNavRow>().First();
                    Check.True(row.Title.Contains(name) && ReferenceEquals(row.Art, DeviceThumbnails.Get(name)) && row.Art != null, id + " is an " + name + ", not " + row.Title);
                }
            }
        }

        public static void TestWholeProfilesOnTheTab()
        {
            MozaHandbrakeProfile Of(string name, int mode, string game = null) => new MozaHandbrakeProfile { Name = name, HandbrakeMode = mode, GameCode = game };
            MozaHandbrakeProfile any = Of("Any", 1), ac = Of("AC", 0, "AssettoCorsa"), iracing = Of("iR", 0, "IRacing");
            var list = new MozaHandbrakeProfileStore { ProfileSwitchingMode = SimHub.Plugins.ProfilesCommon.ProfileSwitchingMode.BestMatch };
            foreach (var p in new[] { ac, any, iracing }) list.Profiles.Add(p);
            list.CurrentProfile = iracing;
            string Names() => string.Join(",", list.Profiles.Select(p => p.Name));
            int saved = 0;
            if (Application.Current == null) new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var panel = new ProfilesPanel(CatalogViewTests.Plugin(CatalogViewTests.Settings(r => r.Handbrake = list)), () => saved++);
            using (new HwndSource(new HwndSourceParameters("profiles", 1100, 900) { WindowStyle = 0 }) { RootVisual = new Border { Width = 1100, Height = 860, Child = panel } })
            {
                Settle();
                // Lines are sorted: the one for no game first. Buttons: delete, copy, edit, use.
                Button In(int line, int button) => Inside<Button>(panel.Sections.Children[line]).ElementAt(button);
                Check.Equal(3, panel.Sections.Children.Count, "a device lists its profiles");

                panel.AskProperties = p => System.Threading.Tasks.Task.FromResult(false);
                Click(In(0, 1));
                Settle();
                Check.Equal("AC,Any,iR", Names(), "a cancelled copy adds nothing");
                panel.AskProperties = p => System.Threading.Tasks.Task.FromResult(true);
                Click(In(0, 1));
                Settle();
                Check.Equal("AC,Any,iR,Any - copy", Names(), "copied");
                Check.True(list.Profiles[3].HandbrakeMode == 1 && list.Profiles[3].ProfileId != any.ProfileId && ReferenceEquals(list.CurrentProfile, iracing), "with its values and its own id, not in use");

                Click(In(3, 0));
                Settle();
                Check.Equal("AC,Any,Any - copy", Names(), "deleted");
                Check.True(ReferenceEquals(list.CurrentProfile, any), "the one for no game takes over, not the first");
                Click(panel.UndoButton);
                Settle();
                Check.Equal("AC,Any,iR,Any - copy", Names(), "back in its place");
                Check.True(ReferenceEquals(list.CurrentProfile, iracing), "and in use");

                panel.Confirm = _ => false;
                Click(panel.DeleteAllButton);
                Check.Equal(4, list.Profiles.Count, "nothing is deleted without a yes");
                panel.Confirm = _ => true;
                Click(panel.DeleteAllButton);
                Settle();
                Check.True(Names() == "Default" && list.CurrentProfile.HandbrakeMode == new MozaHandbrakeProfile().HandbrakeMode, "one blank profile is left");
                Check.True(panel.CopiedBar.Visibility == Visibility.Visible, "undo is offered");
                Check.True(panel.Nav.Items.Count == 0 && panel.Sections.Children.Count == 0, "the device is gone");
                Click(panel.UndoButton);
                Settle();
                Check.Equal("AC,Any,iR,Any - copy", Names(), "all back");
                Check.True(ReferenceEquals(list.CurrentProfile, iracing), "the same one in use");
                Check.True(panel.Sections.Children.Count == 4 && panel.CopiedBar.Visibility == Visibility.Collapsed, "the device is back");
                Check.Equal(5, saved, "every change is saved");
            }
        }

        public static void TestUseDoesNotMisfileAnotherGames()
        {
            MozaHandbrakeProfile Of(string name, string game = null) => new MozaHandbrakeProfile { Name = name, GameCode = game, HandbrakeMode = 1 };
            MozaHandbrakeProfile any = Of("Any"), ac = Of("AC", "AssettoCorsa"), iracing = Of("iR", "IRacing"), spare = Of("iR spare", "IRacing");
            var list = new MozaHandbrakeProfileStore();
            foreach (var p in new[] { any, ac, iracing, spare }) list.Profiles.Add(p);
            // The setter is private to SimHub's base class.
            typeof(MozaHandbrakeProfileStore).GetProperty("CurrentProfileGame", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .DeclaringType.GetProperty("CurrentProfileGame", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .SetValue(list, new SimHub.Plugins.ProfilesCommon.ActiveProfileGame { CurrentGame = "IRacing" });
            list.ProfileSwitchingMode = SimHub.Plugins.ProfilesCommon.ProfileSwitchingMode.LastPerGame;
            list.CurrentProfile = iracing;
            if (Application.Current == null) new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var panel = new ProfilesPanel(CatalogViewTests.Plugin(CatalogViewTests.Settings(r => r.Handbrake = list)), () => { });
            using (new HwndSource(new HwndSourceParameters("profiles", 1100, 900) { WindowStyle = 0 }) { RootVisual = new Border { Width = 1100, Height = 860, Child = panel } })
            {
                Settle();
                List<Button> Buttons(string name) => Inside<Button>(panel.Sections.Children.Cast<DependencyObject>()
                    .First(l => Inside<TextBlock>(l).Any(t => t.Text == name))).ToList();
                void Press(string name, string button) { Click(Buttons(name).First(b => (string)b.Content == button)); Settle(); }

                Check.Equal("Any,AC,iR spare", string.Join(",", list.Profiles.Where(p => Buttons(p.Name).Any(b => (string)b.Content == Strings.Button_UseProfile)).Select(p => p.Name)), "every profile but the one in use");
                string asked = null;
                panel.Confirm = text => { asked = text; return false; };
                Press("AC", Strings.Button_UseProfile);
                Check.True(asked != null && asked.Contains("AC") && ReferenceEquals(list.CurrentProfile, iracing), "another game's only after asking");
                list.ProfileSwitchingMode = SimHub.Plugins.ProfilesCommon.ProfileSwitchingMode.BestMatch;
                asked = null;
                Press("AC", Strings.Button_UseProfile);
                Check.True(asked != null, "whichever way SimHub picks");
                list.ProfileSwitchingMode = SimHub.Plugins.ProfilesCommon.ProfileSwitchingMode.Last;
                asked = null;
                Press("AC", Strings.Button_UseProfile);
                Check.True(asked == null && ReferenceEquals(list.CurrentProfile, ac), "not where SimHub never picks");
                Press("iR", Strings.Button_UseProfile);
                list.ProfileSwitchingMode = SimHub.Plugins.ProfilesCommon.ProfileSwitchingMode.LastPerGame;
                panel.Confirm = text => { asked = text; return true; };
                Press("AC", Strings.Button_UseProfile);
                Check.True(ReferenceEquals(list.CurrentProfile, ac), "in use");
                Check.Equal(iracing.ProfileId, list.LastGameProfiles["iracing"], "without being remembered for this one");
                Check.True(ReferenceEquals(((IDeviceProfileStore)list).ForGame("IRacing"), iracing), "so this game still gets its own");
                list.LastGameProfiles.Clear();
                Press("iR", Strings.Button_UseProfile);
                list.LastGameProfiles.Clear();
                Press("AC", Strings.Button_UseProfile);
                Check.Equal(0, list.LastGameProfiles.Count, "nor where nothing was remembered");
                asked = null;
                Press("iR spare", Strings.Button_UseProfile);
                Check.True(asked == null, "nothing to ask for this game's own");
                Check.True(ReferenceEquals(list.CurrentProfile, spare), "in use");
                Check.Equal(spare.ProfileId, list.LastGameProfiles["iracing"], "and remembered for its own game");

                var games = JsonConvert.SerializeObject(list.LastGameProfiles);
                panel.AskProperties = p => { p.Name = "Fresh"; p.GameCode = "AssettoCorsa"; return System.Threading.Tasks.Task.FromResult(true); };
                Click(panel.NewButton);
                Settle();
                Check.Equal("Fresh", list.Profiles.Last().Name, "added");
                Press("AC", Strings.Button_McpCopy);
                panel.AskProperties = p => { p.Name = "Any, renamed"; return System.Threading.Tasks.Task.FromResult(true); };
                var id = any.ProfileId;
                Press("Any", Strings.Button_EditProfile);
                Check.True(any.Name == "Any, renamed" && any.ProfileId == id && any.HandbrakeMode == 1, "edited in place, values kept");
                panel.AskProperties = p => { p.Name = "x"; return System.Threading.Tasks.Task.FromResult(false); };
                Press("AC", Strings.Button_EditProfile);
                Check.Equal("AC", ac.Name, "a cancelled edit changes nothing");
                Check.True(ReferenceEquals(list.CurrentProfile, spare) && games == JsonConvert.SerializeObject(list.LastGameProfiles), "none of these switch");
            }
        }

        public static void TestEachMBoosterHasItsLine() => CatalogViewTests.WithoutAGame(EachMBooster);

        private static void EachMBooster()
        {
            var (plugin, list, p) = CatalogViewTests.TwoMBoosters();
            CatalogViewTests.AttachMine(plugin);
            list.Profiles.Add(new MozaMBoosterDeviceProfile { Name = "Wet", MBoosterSettings = new Dictionary<string, MBoosterDeviceSettings> { ["a-other-1234"] = new MBoosterDeviceSettings { MaxForceKg = 50 } } });
            if (Application.Current == null) new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            string asked = "";
            var panel = new ProfilesPanel(plugin, () => { }) { Confirm = text => { asked = text; return true; } };
            using (new HwndSource(new HwndSourceParameters("profiles", 1100, 900) { WindowStyle = 0 }) { RootVisual = new Border { Width = 1100, Height = 860, Child = panel } })
            {
                Settle();
                List<ProfileNavRow> Devices() => panel.Nav.Items.Cast<ProfileNavRow>().Where(r => r.Level == 0).ToList();
                void Pick(Func<ProfileNavRow, bool> which) { panel.Nav.SelectedItem = panel.Nav.Items.Cast<ProfileNavRow>().First(which); Settle(); }
                int Buttons() => panel.Sections.Children.Cast<DependencyObject>().Sum(l => Inside<Button>(l).Count());
                string name = Strings.TabHeader_MBooster;
                Check.Equal($"{name} (…mine),{name} (…her-1234)", string.Join(",", Devices().Select(r => r.Title)), "a line each, the connected one first");
                Check.Equal($"{Strings.Status_Connected},{Strings.DeviceState_NotConnected}", string.Join(",", Devices().Select(r => r.Heading)), "under a heading each");
                Check.True(panel.Nav.Items.Cast<ProfileNavRow>().All(r => r.Level == 0 || !r.HasHeading), "profiles have none");
                Check.True(Buttons() > 0 && panel.NewButton.Visibility == Visibility.Visible && (string)panel.DeleteAllButton.Content == Strings.Button_DeleteAllProfiles, "the connected one manages the profiles");

                Pick(r => r.Level == 1 && r.Unit == "mine" && r.Title == "Default");
                Picture((FrameworkElement)panel.Parent, "units");
                string NotSet(string held) => $"{Strings.Label_ProfileNotSet} ({held})";
                var throttle = Inside<TextBlock>(panel.Sections.Children[0]).Select(x => x.Text).ToList();
                foreach (var held in new[] { Strings.Option_Off, "5% – 95%", "10%  20%  30%  40%  100%" })
                    Check.True(throttle.Contains(NotSet(held)), $"the passive pedal's own value, {held}, not {string.Join("|", throttle)}");
                Check.Equal(3, panel.Sections.Children.Count, "its throttle, its clutch and the clutch's effects");

                Pick(r => r.Level == 0 && r.Unit == "a-other-1234");
                Check.Equal(string.Join(",", Strings.Button_McpCopy, Strings.Button_McpCopy), string.Join(",", panel.Sections.Children.Cast<DependencyObject>().SelectMany(l => Inside<Button>(l)).Select(b => b.Content)), "the other one's profiles can be copied, not deleted, edited or put in use");
                Check.True(panel.NewButton.Visibility == Visibility.Visible && (string)panel.DeleteAllButton.Content == Strings.Button_DeleteDevice, "a new one added, and the device deleted");
                string before = JsonConvert.SerializeObject(new { list.Profiles, plugin.Settings.MBoosterSleepMinutes, Known = plugin.Settings.MBoosterKnownPedals.OrderBy(x => x.Key) });
                var mine = p.MBoosterSettings["mine"];
                Click(panel.DeleteAllButton);
                Settle();
                Check.True(asked.Contains("her-1234") && !asked.Contains("mine"), "asked about that one");
                Check.Equal(name, string.Join(",", Devices().Select(r => r.Title)), "gone, and the one left needs no number");
                Check.True(list.Profiles.Count == 2 && list.Profiles.All(x => !x.MBoosterSettings.ContainsKey("a-other-1234")) && ReferenceEquals(p.MBoosterSettings["mine"], mine), "from every profile, the other unit untouched");
                Check.Equal("mine|mine", string.Join(",", plugin.Settings.MBoosterSleepMinutes.Keys) + "|" + string.Join(",", plugin.Settings.MBoosterKnownPedals.Keys), "nothing else of it remembered");

                Click(panel.UndoButton);
                Settle();
                Check.Equal(2, Devices().Count, "back");
                Check.True(panel.GamePanel.Visibility == Visibility.Collapsed, "no game selected");
                panel.SelectedGame = () => "IRacing";
                panel.ViewBy.SelectedIndex = 1;
                Settle();
                panel.ViewBy.SelectedIndex = 0;
                Settle();
                Check.True(panel.GamePanel.IsVisible && panel.GameText.Text.Length > 0, "the selected game is named");
                Picture((FrameworkElement)panel.Parent, "game");
                JToken Sorted(string json) => new JArray(JToken.Parse(json).SelectTokens("$..*").OfType<JValue>().Select(v => v.Path + "=" + v).Where(x => !x.StartsWith("Known")).OrderBy(x => x, StringComparer.Ordinal));
                Check.Equal(Sorted(before).ToString(), Sorted(JsonConvert.SerializeObject(new { list.Profiles, plugin.Settings.MBoosterSleepMinutes, Known = plugin.Settings.MBoosterKnownPedals.OrderBy(x => x.Key) })).ToString(), "with all of it");
                Check.Equal(2, plugin.Settings.MBoosterKnownPedals.Count, "remembered again");

                Pick(r => r.Level == 0 && r.Unit == "mine");
                panel.Confirm = text => { asked = text; return false; };
                Click(panel.DeleteAllButton);
                Check.True(asked.Contains("mine") && asked.Contains("her-1234"), "all profiles are both units', and the question says so");

                // Unplugged while it is being looked at.
                typeof(AzomPlugin).GetField("_mboosterRegistry", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(plugin, null);
                panel.ViewBy.SelectedIndex = 1;
                Settle();
                Check.True(panel.Nav.Items.Cast<ProfileNavRow>().All(r => !r.HasHeading), "games have no such headings");
                panel.ViewBy.SelectedIndex = 0;
                Settle();
                Check.Equal(Strings.DeviceState_NotConnected + ",", string.Join(",", Devices().Select(r => r.Heading)), "one heading when none is there");
            }
        }

        public static void TestDeletedDevicesAreGone() => CatalogViewTests.WithoutAGame(DeleteOnTheTab);

        private static void DeleteOnTheTab()
        {
            var settings = Load();
            var plugin = CatalogViewTests.Plugin(settings);
            if (Application.Current == null) new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            ProfilesPanel Shown() => new ProfilesPanel(plugin, () => { }) { Confirm = _ => true };
            List<string> Devices(ProfilesPanel p) => p.Nav.Items.Cast<ProfileNavRow>().Where(r => r.Level == 0).Select(r => r.Key).ToList();
            var panel = Shown();
            using (new HwndSource(new HwndSourceParameters("profiles", 1100, 900) { WindowStyle = 0 }) { RootVisual = new Border { Width = 1100, Height = 860, Child = panel } })
            {
                Settle();
                foreach (var key in Devices(panel))
                {
                    panel.Nav.SelectedItem = panel.Nav.Items.Cast<ProfileNavRow>().First(r => r.Key == key);
                    Settle();
                    int before = Devices(panel).Count;
                    Click(panel.DeleteAllButton);
                    Settle();
                    Check.True(!Devices(panel).Contains(key) && Devices(panel).Count == before - 1, key + " is gone, the others stay");
                    Check.True(panel.CopiedBar.Visibility == Visibility.Visible, key + ": undo is offered");
                    Click(panel.UndoButton);
                    Settle();
                    Check.True(Devices(panel).Count == before && (panel.Nav.SelectedItem as ProfileNavRow)?.Key == key, key + " is back and picked");
                    Click(panel.DeleteAllButton);
                    Settle();
                }
            }
            // As after a restart.
            plugin = CatalogViewTests.Plugin(JsonConvert.DeserializeObject<AzomPluginSettings>(JsonConvert.SerializeObject(settings)));
            panel = Shown();
            using (new HwndSource(new HwndSourceParameters("profiles", 1100, 900) { WindowStyle = 0 }) { RootVisual = new Border { Width = 1100, Height = 860, Child = panel } })
            {
                Settle();
                Check.Equal("", string.Join(",", Devices(panel)), "still gone");
            }
        }

        public static void TestDeletingADeviceTakesEverything() => CatalogViewTests.WithoutAGame(DeleteEachDevice);

        private static void DeleteEachDevice()
        {
            var settings = Load();
            var plugin = CatalogViewTests.Plugin(settings);
            Guid PageOf(int number) => WheelDeviceRef.ForModel("W17", number).DefinitionGuid;
            foreach (int n in new[] { 1, 2 })
            {
                plugin.DeviceProfiles.WheelStore(PageOf(n), seed: true);
                settings.EditPage(PageOf(n), p => { p.ScreenBrightness = 40 + n; p.ExtensionDrained = true; });
            }
            settings.WheelDevices = new List<WheelDeviceBinding>
            {
                new WheelDeviceBinding { Prefix = "W17", Number = 1, IdentityKey = "a" },
                new WheelDeviceBinding { Prefix = "W17", Number = 2, IdentityKey = "b" },
                new WheelDeviceBinding { Prefix = "W13", Number = 1, IdentityKey = "c" },
            };
            settings.KnownWheelModels = new Dictionary<string, string> { ["u1"] = "W17", ["u2"] = "W17", ["u3"] = "W13" };
            settings.KnownWheelIdentities = new Dictionary<string, string> { ["u1"] = "a", ["u2"] = "b", ["u3"] = "c" };
            settings.LastPedalsModel = "CRP2";
            settings.Cm2SelectedDashboard = "Rally";
            settings.MBoosterKnownPedals = new Dictionary<string, bool[]> { ["unit"] = new[] { true, true, true } };
            settings.MBoosterSleepMinutes = new Dictionary<string, int> { ["unit"] = 5 };
            settings.MBoosterClutchBitePointCalibrations = new Dictionary<string, MBoosterBitePointCalibration> { ["RBR"] = new MBoosterBitePointCalibration() };

            var all = plugin.DeviceProfiles.AllStores().ToList();
            foreach (var (kind, page, _) in all)
            {
                string own = DeviceOwnValues.KeyOf(kind, page);
                settings.DeviceOwnValues = new Dictionary<string, Dictionary<string, int>>(settings.DeviceOwnValues) { [own] = new Dictionary<string, int> { ["x"] = 1 } };
                if (kind == DeviceProfileKind.Base)
                    settings.FfbStrengthBases = new Dictionary<Guid, FfbBaseReference>(settings.FfbStrengthBases) { [page] = new FfbBaseReference() };
            }
            JObject Json() => JObject.Parse(JsonConvert.SerializeObject(settings));
            foreach (var (kind, page, _) in all)
            {
                string name = kind + " " + page.ToString("N").Substring(0, 6), own = DeviceOwnValues.KeyOf(kind, page);
                string Others() => JsonConvert.SerializeObject(new
                {
                    Lists = plugin.DeviceProfiles.AllStores().Where(x => x.Item1 != kind || x.Item2 != page).Select(x => x.Item3.All).ToList(),
                    Pages = settings.DevicePages.Where(x => x.Key != page).OrderBy(x => x.Key).ToList(),
                    Own = settings.DeviceOwnValues.Where(x => x.Key != own).OrderBy(x => x.Key).ToList(),
                    Strength = settings.FfbStrengthBases.Where(x => x.Key != page).OrderBy(x => x.Key).ToList(),
                });
                var before = Json();
                string others = Others();
                var undo = plugin.DeviceProfiles.DeleteDevice(kind, page);

                Check.Equal(others, Others(), name + ": the other devices keep theirs");
                Check.True(!settings.DeviceOwnValues.ContainsKey(own), name + ": own values");
                if (page != Guid.Empty)
                {
                    Check.True(!settings.FfbStrengthBases.ContainsKey(page), name + ": strength reference");
                    var left = settings.Page(page);
                    Check.True(left == null || JsonConvert.SerializeObject(left) == JsonConvert.SerializeObject(new DevicePageSettings { ExtensionDrained = true }), name + ": page settings");
                }
                if (kind == DeviceProfileKind.Wheel && (page == PageOf(1) || page == PageOf(2)))
                {
                    string kept = page == PageOf(1) ? "b,c|u2,u3|u2,u3" : "a,c|u1,u3|u1,u3";
                    Check.Equal(kept, string.Join(",", settings.WheelDevices.Select(b => b.IdentityKey).OrderBy(k => k)) + "|" + string.Join(",", settings.KnownWheelModels.Keys.OrderBy(k => k))
                        + "|" + string.Join(",", settings.KnownWheelIdentities.Keys.OrderBy(k => k)), name + ": only its own rim is forgotten");
                    Check.Equal(page == PageOf(1), plugin.DeviceProfiles.WheelStore(page, seed: false) != null, name + ": an extra device leaves no list");
                }
                Check.Equal(kind == DeviceProfileKind.Pedals ? "" : "CRP2", settings.LastPedalsModel, name + ": pedals model");
                Check.Equal(kind == DeviceProfileKind.MBooster ? 0 : 1, settings.MBoosterSleepMinutes.Count, name + ": mBooster sleep");
                Check.Equal(kind == DeviceProfileKind.MBooster ? 0 : 1, settings.MBoosterKnownPedals.Count, name + ": mBooster units");
                Check.Equal(1, settings.MBoosterClutchBitePointCalibrations.Count, name + ": bite points stay");

                undo();
                var after = Json();
                // Rims come back at the end of the list.
                foreach (var j in new[] { before, after })
                    j["WheelDevices"] = new JArray(j["WheelDevices"].OrderBy(b => (string)b["IdentityKey"]));
                // SimHub's own "none chosen yet" may become the profile that was in use.
                bool Chosen(JValue v) => v.Path.Contains(".LastGameProfiles") || v.Path.EndsWith(".activeProfileId") || v.Path.EndsWith(".LastUsedProfile");
                var was = before.SelectTokens("$..*").OfType<JValue>().ToDictionary(v => v.Path, v => v.ToString());
                var unset = new HashSet<string>(after.SelectTokens("$..*").OfType<JValue>().Where(Chosen).Select(v => v.Path)
                    .Where(p => !was.TryGetValue(p, out var id) || id == Guid.Empty.ToString()));
                IEnumerable<string> Leaves(JToken j) => j.SelectTokens("$..*").OfType<JValue>().Where(v => !unset.Contains(v.Path)).Select(v => v.Path + "=" + v);
                var differs = Leaves(before).Except(Leaves(after)).Concat(Leaves(after).Except(Leaves(before)).Select(x => "+" + x));
                Check.Equal("", string.Join(",", differs), name + ": undo puts all of it back");
            }
        }

        public static void TestEveryListClearsAndComesBack()
        {
            var plugin = CatalogViewTests.Plugin(Load());
            foreach (var (kind, guid, store) in plugin.DeviceProfiles.AllStores())
            {
                string before = JsonConvert.SerializeObject(store.All);
                var inUse = store.Current;
                var undo = store.Clear();
                Check.Equal(1, store.All.Count, kind + ": one left");
                Check.True(ReferenceEquals(store.All[0], store.Current), kind + ": in use");
                undo();
                Check.Equal(before, JsonConvert.SerializeObject(store.All), kind + ": as before");
                Check.True(ReferenceEquals(inUse, store.Current), kind + ": the same one in use");
                var copy = store.Copy(inUse);
                store.Add(copy);
                store.Remove(copy, "");
                Check.Equal(before, JsonConvert.SerializeObject(store.All), kind + ": a copy leaves the rest alone");
            }
        }

        public static void TestTabShowsEverything()
        {
            var plugin = CatalogViewTests.Plugin(Load());
            if (Application.Current == null) new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var panel = new ProfilesPanel(plugin);
            var root = new Border { Width = 1100, Height = 860, Background = new SolidColorBrush(Color.FromRgb(0x12, 0x16, 0x1c)), Child = panel };
            // Never shown: a source without the visible style.
            using (var source = new HwndSource(new HwndSourceParameters("profiles", 1100, 900) { WindowStyle = 0 }) { RootVisual = root })
            {
                Settle();
                List<ProfileNavRow> Rows() => panel.Nav.Items.Cast<ProfileNavRow>().ToList();
                var devices = Rows().Where(r => r.Level == 0).ToList();
                Check.True(devices.Count > 0, "devices are listed");
                foreach (var d in devices.Where(d => d.Key.StartsWith("Pedals")))
                    Check.True(d.Art != null, "pedals have a picture before they are named");
                foreach (var d in devices)
                {
                    panel.Nav.SelectedItem = Rows().First(r => r.Key == d.Key);
                    Settle();
                    Check.Equal(d.Title, panel.TitleText.Text, d.Title + ": its own page");
                    Check.True(panel.Sections.Children.Count > 0, d.Title + ": values are shown");
                    Check.True(Rows().Any(r => r.Level == 1 && r.InUse && ReferenceEquals(r.Store, d.Store)), d.Title + ": the profile in use is marked");
                    panel.Sections.Background = root.Background;
                    Settle();
                    Picture(panel.Sections, "full-" + d.Kind + "-" + d.Page.ToString("N").Substring(0, 4));
                    Picture(root, "device-" + d.Kind + "-" + d.Page.ToString("N").Substring(0, 4));
                    var inUse = d.Store.Current;
                    foreach (var p in Rows().Where(r => r.Level == 1 && ReferenceEquals(r.Store, d.Store)).ToList())
                    {
                        panel.Nav.SelectedItem = Rows().First(r => r.Key == p.Key);
                        Settle();
                    }
                    Check.True(ReferenceEquals(inUse, d.Store.Current), d.Title + ": looking doesn't switch");
                    if (panel.CompareCombo.Items.Count > 1)
                    {
                        panel.CompareCombo.SelectedIndex = 1;
                        Settle();
                        Picture(root, "compare-" + d.Kind + "-" + d.Page.ToString("N").Substring(0, 4));
                    }
                }
                panel.ViewBy.SelectedIndex = 1;
                Settle();
                var game = Rows().First(r => r.Level == 0);
                panel.Nav.SelectedItem = game;
                Settle();
                Check.Equal(devices.Count, Rows().Count(r => r.Level == 1 && r.Key.StartsWith(game.Key + "/")), "a game lists every device");
                panel.Nav.SelectedItem = Rows().First(r => r.Level == 1);
                Settle();
                Picture(root, "games");
            }
        }
    }
}
