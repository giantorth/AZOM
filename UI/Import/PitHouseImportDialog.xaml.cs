using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Azom.Devices;
using Azom.Resources;
using Azom.Devices.MBooster;

namespace Azom.UI.Import
{
    /// <summary>
    /// The preset kinds an import button offers — those whose settings live in the
    /// profile list beside it.
    /// </summary>
    [Flags]
    public enum PresetImportKinds
    {
        None = 0,
        /// <summary>Motor presets → the profile holding the Base tab's settings.</summary>
        Motor = 1,
        /// <summary>Pedals presets → the mBooster settings.</summary>
        MBooster = 2,
        /// <summary>Pedals presets → the CRP/CRP2/SRP calibration on the main profile.</summary>
        CrpPedals = 4,
        /// <summary>Motion Manager presets → the main profile's Motion Effects.</summary>
        Motion = 8,
    }

    /// <summary>
    /// The PitHouse / Motion Manager preset import wizard: a picker → confirm state
    /// machine, opened by the import button beside a profile selector (the plugin
    /// pane's, or the wheelbase / mBooster device page's) with the kinds that
    /// selector's profiles hold. Apply writes the plan into the current profile,
    /// pushes it to hardware and returns to the picker, so several presets (one per
    /// pedal) can be imported in one go.
    /// </summary>
    public partial class PitHouseImportDialog : Window
    {
        private readonly PresetImportKinds _kinds;
        private string? _customPathOverride;

        // How the loaded preset maps; picks the confirm header's profile.
        private enum Route { Motor, MBooster, CrpPedals, Motion }
        private Route _route;

        // The plugin instance the plan was built against and the file it came from.
        // A game switch replaces the plugin, leaving the plan's diffs pointing at the
        // old instance's profiles, so Apply rebuilds from the file instead.
        private AzomPlugin? _planPlugin;
        private string? _presetPath;

        // Pedals path only: the attached pedals the preset can be applied to,
        // snapshotted when the preset is loaded so a device arriving mid-confirm
        // can't shift the combo out from under the user's selection.
        private IReadOnlyList<MBoosterDeviceController> _pedalControllers = Array.Empty<MBoosterDeviceController>();
        private bool _suppressTargetChange;

        // Selected preset + built plan, populated when Next is clicked.
        private PitHousePreset? SelectedPreset { get; set; }
        private ImportPlan? Plan { get; set; }

        /// <summary>
        /// Open the wizard for <paramref name="kinds"/> over the window holding
        /// <paramref name="opener"/>. Modal; returns once the user closes it.
        /// </summary>
        public static void Open(FrameworkElement opener, PresetImportKinds kinds)
        {
            if (kinds == PresetImportKinds.None) return;
            var owner = Window.GetWindow(opener);
            try
            {
                var dialog = new PitHouseImportDialog(kinds) { Owner = owner };
                HostBackdrop.Attach(dialog, opener, "preset import");
                dialog.ShowDialog();
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM/Import] dialog: {ex.Message}");
                if (owner != null)
                    MessageBox.Show(owner, ex.Message, Strings.Import_DialogTitle,
                        MessageBoxButton.OK, MessageBoxImage.Error);
                else
                    MessageBox.Show(ex.Message, Strings.Import_DialogTitle,
                        MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private PitHouseImportDialog(PresetImportKinds kinds)
        {
            _kinds = kinds;
            InitializeComponent();
            _customPathOverride = AzomPlugin.Instance?.Settings?.PitHousePresetsPathOverride;
            ShowOfferedCategories();
            Loaded += (s, e) => RefreshLists();
        }

        private bool Offers(PresetImportKinds kind) => (_kinds & kind) != 0;
        private bool OffersMotor => Offers(PresetImportKinds.Motor);
        private bool OffersPedals => Offers(PresetImportKinds.MBooster | PresetImportKinds.CrpPedals);

        // Only the lists this button imports; Motion Manager presets aren't in the
        // PitHouse folder, so a Motion-only wizard is just Browse.
        private void ShowOfferedCategories()
        {
            MotorTab.Visibility = OffersMotor ? Visibility.Visible : Visibility.Collapsed;
            PedalsTab.Visibility = OffersPedals ? Visibility.Visible : Visibility.Collapsed;
            FolderStrip.Visibility = OffersMotor || OffersPedals ? Visibility.Visible : Visibility.Collapsed;
            // A collapsed TabItem still shows its content while selected.
            CategoryTabs.SelectedItem = OffersMotor ? MotorTab : OffersPedals ? PedalsTab : BrowseTab;
        }

        // ------------------------------------------------------------
        //  Picker phase
        // ------------------------------------------------------------

        // Bumped per refresh so a slow scan can't publish over a newer one.
        private int _refreshGeneration;

        private async void RefreshLists()
        {
            bool motor = OffersMotor, pedals = OffersPedals;
            if (!motor && !pedals) return;

            var root = PitHouseFolderScanner.ResolvePresetsRoot(_customPathOverride);
            if (root == null)
            {
                FolderHintText.Text = Strings.Import_NoFolderFound;
                MotorList.ItemsSource = null;
                PedalsList.ItemsSource = null;
                MotorEmptyText.Visibility = Visibility.Visible;
                PedalsEmptyText.Visibility = Visibility.Visible;
                return;
            }

            FolderHintText.Text = root;

            int gen = ++_refreshGeneration;
            List<PitHouseFolderScanner.PresetHeader> motors, pedalPresets;
            try
            {
                // File reads + JSON/zip parsing per preset — off the dispatcher.
                (motors, pedalPresets) = await System.Threading.Tasks.Task.Run(() =>
                    (motor ? PitHouseFolderScanner.ListCategory(root, PitHouseFolderScanner.Category.Motor)
                           : new List<PitHouseFolderScanner.PresetHeader>(),
                     pedals ? PitHouseFolderScanner.ListCategory(root, PitHouseFolderScanner.Category.Pedals)
                            : new List<PitHouseFolderScanner.PresetHeader>()));
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] PitHouse preset scan failed: {ex.Message}");
                return;
            }
            if (gen != _refreshGeneration) return;

            MotorList.ItemsSource = motors;
            PedalsList.ItemsSource = pedalPresets;
            MotorEmptyText.Visibility = motors.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            PedalsEmptyText.Visibility = pedalPresets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SetFolderButton_Click(object sender, RoutedEventArgs e)
        {
            // Use Windows Forms folder browser (System.Windows.Forms is already
            // referenced in AzomPlugin.csproj). WPF lacks a native folder picker
            // on net48 and pulling Microsoft.Win32.OpenFolderDialog requires .NET 8.
            using (var fbd = new System.Windows.Forms.FolderBrowserDialog())
            {
                fbd.Description = Strings.Import_SetCustomFolder;
                if (!string.IsNullOrEmpty(_customPathOverride))
                    fbd.SelectedPath = _customPathOverride;

                var result = fbd.ShowDialog();
                if (result != System.Windows.Forms.DialogResult.OK) return;

                string picked = fbd.SelectedPath ?? "";
                _customPathOverride = picked;
                var plugin = AzomPlugin.Instance;
                if (plugin?.Settings != null)
                {
                    plugin.Settings.PitHousePresetsPathOverride = picked;
                    try { plugin.SaveSettings(); } catch { /* persistence is best-effort */ }
                }
                RefreshLists();
            }
        }

        private void PresetList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // The TabControl bubbles its own SelectionChanged through this same
            // handler — guard against firing while the inner ListBox isn't the
            // event's source by always re-querying from the active tab.
            NextButton.IsEnabled = GetSelectedHeader() != null;
        }

        private void CategoryTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Tab switches don't fire ListBox.SelectionChanged on their own — keep
            // the Next button enabled state in sync with whichever tab is now
            // visible. The Browse tab has no selection, so Next stays disabled
            // there (user clicks the in-tab Browse button instead).
            if (e.OriginalSource is TabControl)
                NextButton.IsEnabled = GetSelectedHeader() != null;
        }

        private void PresetList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (GetSelectedHeader() != null) Next_Click(sender, e);
        }

        private PitHouseFolderScanner.PresetHeader? GetSelectedHeader()
        {
            // Whichever tab is active gives us the selection.
            if (CategoryTabs.SelectedItem == MotorTab)
                return MotorList.SelectedItem as PitHouseFolderScanner.PresetHeader;
            if (CategoryTabs.SelectedItem == PedalsTab)
                return PedalsList.SelectedItem as PitHouseFolderScanner.PresetHeader;
            return null;
        }

        private void BrowseButton_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = Strings.FileFilter_PitHousePreset,
                Title = Strings.Import_DialogTitle,
            };
            if (dlg.ShowDialog(this) != true) return;

            LoadPresetAndConfirm(dlg.FileName);
        }

        private void Next_Click(object sender, RoutedEventArgs e)
        {
            var header = GetSelectedHeader();
            if (header == null) return;
            LoadPresetAndConfirm(header.Path);
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        // ------------------------------------------------------------
        //  Confirm phase
        // ------------------------------------------------------------

        private void ShowError(string message)
            => MessageBox.Show(this, message, Strings.Import_DialogTitle,
                   MessageBoxButton.OK, MessageBoxImage.Error);

        /// <summary>Read the preset, build its plan and show the confirm phase.
        /// False (after telling the user why) when there is nothing to confirm.</summary>
        private bool LoadPresetAndConfirm(string path)
        {
            var (preset, error) = PitHousePresetReader.Read(path);
            if (preset == null)
            {
                ShowError(error);
                return false;
            }

            // Null only while a game switch reloads the plugin.
            var plugin = AzomPlugin.Instance;
            if (plugin == null)
            {
                ShowError(Strings.Import_NoActiveProfile);
                return false;
            }
            var profile = plugin.Settings?.ProfileStore?.CurrentProfile;

            if (string.Equals(preset.DeviceType, "Motor", StringComparison.OrdinalIgnoreCase))
            {
                if (!OffersMotor)
                {
                    ShowError(string.Format(Strings.Import_Error_NotHere, preset.DeviceType));
                    return false;
                }
                // Null while the Base tab's settings sit on a wheelbase that
                // hasn't identified yet.
                var baseTab = plugin.BaseTabProfile;
                if (profile == null || baseTab == null)
                {
                    ShowError(Strings.Import_NoActiveProfile);
                    return false;
                }
                _route = Route.Motor;
                _pedalControllers = Array.Empty<MBoosterDeviceController>();
                Plan = PitHouseMotorMapper.BuildPlan(preset,
                    plugin.WheelbaseLfeRoutedToShakeIt ? null : profile, baseTab, plugin.ActiveBaseProfile);
                PopulatePedalTargets(null);
            }
            else if (string.Equals(preset.DeviceType, "Pedals", StringComparison.OrdinalIgnoreCase))
            {
                bool toCrp = Offers(PresetImportKinds.CrpPedals) && RoutesToCrpPedals(plugin, preset);
                if (!toCrp && !Offers(PresetImportKinds.MBooster))
                {
                    ShowError(string.Format(Strings.Import_Error_NotHere,
                        NamesMBooster(preset) ? "mBooster" : preset.DeviceType));
                    return false;
                }
                if (toCrp)
                {
                    // CRP/CRP2/SRP: calibration lives on the profile, and the one
                    // device carries all three pedals — no target to pick.
                    if (profile == null)
                    {
                        ShowError(Strings.Import_NoActiveProfile);
                        return false;
                    }
                    _route = Route.CrpPedals;
                    _pedalControllers = Array.Empty<MBoosterDeviceController>();
                    Plan = PitHouseCrpPedalsMapper.BuildPlan(preset, profile);
                }
                else
                {
                    _route = Route.MBooster;
                    _pedalControllers = plugin.MBoosterRegistry?.Devices
                                        ?? (IReadOnlyList<MBoosterDeviceController>)Array.Empty<MBoosterDeviceController>();
                    // First build with no override so the mapper picks the pedal
                    // carrying the preset's subject role; the combo then preselects
                    // whatever it resolved to.
                    Plan = PitHousePedalsMapper.BuildPlan(preset, _pedalControllers);
                }
                PopulatePedalTargets(Plan);
            }
            else if (string.Equals(preset.DeviceType, PitHousePresetReader.MotionDeviceType, StringComparison.OrdinalIgnoreCase))
            {
                if (!Offers(PresetImportKinds.Motion))
                {
                    ShowError(string.Format(Strings.Import_Error_NotHere, "Motion Manager"));
                    return false;
                }
                if (profile == null)
                {
                    ShowError(Strings.Import_NoActiveProfile);
                    return false;
                }
                _route = Route.Motion;
                _pedalControllers = Array.Empty<MBoosterDeviceController>();
                Plan = PitHouseMotionMapper.BuildPlan(preset, profile);
                PopulatePedalTargets(null);
            }
            else
            {
                ShowError(string.Format(Strings.Import_Error_UnsupportedType, preset.DeviceType));
                return false;
            }

            SelectedPreset = preset;
            _planPlugin = plugin;
            _presetPath = path;
            LogPlan(preset, Plan);
            ShowConfirmPanel();
            return true;
        }

        /// <summary>
        /// Whether a Pedals preset should go to the CRP/CRP2/SRP surface rather than
        /// the mBooster one. Two gates, both conservative:
        ///
        /// <para>An attached mBooster always keeps the mBooster path — its plugin
        /// fields are raw sensor counts where the CRP's are percent, so mis-routing
        /// would write a 99 % range as ~0.15 % of full scale. A routed mBooster (RJ45
        /// into a base pedal port) also sets <c>PedalsDetected</c>, so the flag alone
        /// can't tell the families apart.</para>
        ///
        /// <para>With no mBooster attached, the preset's own <c>devices</c> list
        /// decides: mBooster presets name "mBooster" (docs/protocol/devices/
        /// mbooster.md § PitHouse Pedals preset format), so one that doesn't goes to
        /// the passive surface. No CRP-family pedals detected either → stay on the
        /// mBooster path so its "no mBooster pedal attached" note is what shows.</para>
        /// </summary>
        private static bool RoutesToCrpPedals(AzomPlugin plugin, PitHousePreset preset)
        {
            if (!plugin.IsPedalsDetected) return false;
            if (plugin.MBoosterRegistry?.Devices.Count > 0) return false;
            return !NamesMBooster(preset);
        }

        private static bool NamesMBooster(PitHousePreset preset)
        {
            var devs = preset.Devices;
            if (devs == null) return false;
            foreach (var d in devs)
                if (!string.IsNullOrEmpty(d)
                    && d.IndexOf("mBooster", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }

        private static void LogPlan(PitHousePreset preset, ImportPlan plan)
        {
            // Debug — surface what BuildPlan produced so we can diagnose the
            // "empty Changes container" case from logs. Logs to SimHub.txt.
            int changedCount = 0;
            foreach (var d in plan.Diffs) if (d.Changed) changedCount++;
            MozaLog.Info(
                $"[AZOM/Import] BuildPlan '{preset.Name}' type={preset.DeviceType}: " +
                $"dp.Count={preset.DeviceParams.Count} " +
                $"subject='{plan.SubjectRoleDisplay ?? "-"}' target='{plan.ResolvedTarget?.Label ?? "-"}' " +
                $"diffs={plan.Diffs.Count} changed={changedCount} " +
                $"notImported={plan.NotImported.Count} " +
                $"fatal='{plan.FatalError ?? ""}'");
            for (int i = 0; i < Math.Min(plan.Diffs.Count, 5); i++)
            {
                var d = plan.Diffs[i];
                MozaLog.Info($"[AZOM/Import]   diff[{i}] {d.Label}: '{d.OldDisplay}' -> '{d.NewDisplay}' changed={d.Changed}");
            }
        }

        /// <summary>
        /// Fill the "Apply to" combo with every attached pedal and preselect the
        /// one <paramref name="plan"/> resolved to. Passing null (Motor path)
        /// clears and hides the row. Runs under <see cref="_suppressTargetChange"/>
        /// so repopulating never re-enters the rebuild.
        /// </summary>
        private void PopulatePedalTargets(ImportPlan? plan)
        {
            _suppressTargetChange = true;
            try
            {
                if (plan == null)
                {
                    TargetPedalCombo.ItemsSource = null;
                    return;
                }

                var targets = PitHousePedalsMapper.EnumerateTargets(_pedalControllers);
                TargetPedalCombo.ItemsSource = targets;
                // BuildPlan enumerated its own targets, so the plan's instance
                // is never one of these — match on (controller, axis) instead.
                var resolved = plan.ResolvedTarget;
                if (resolved != null)
                {
                    TargetPedalCombo.SelectedItem = targets.FirstOrDefault(t =>
                        ReferenceEquals(t.Controller, resolved.Controller) && t.AxisIndex == resolved.AxisIndex);
                }
                // No resolved target (no attached pedal carries the subject
                // role) leaves the combo unselected so the user picks one.
            }
            finally { _suppressTargetChange = false; }
        }

        private void TargetPedalCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressTargetChange) return;
            if (SelectedPreset == null) return;
            if (!(TargetPedalCombo.SelectedItem is MBoosterImportTarget target)) return;

            Plan = PitHousePedalsMapper.BuildPlan(SelectedPreset, _pedalControllers, target);
            LogPlan(SelectedPreset, Plan);
            ShowConfirmPanel();
        }

        private void ShowConfirmPanel()
        {
            if (SelectedPreset == null || Plan == null) return;

            // The profile the plan writes: a Motor preset lands in the one holding
            // the Base tab's settings and an mBooster preset in the one holding the
            // mBooster settings — either may be a device page's rather than the main.
            var plugin = _planPlugin;
            string profileName = (_route switch
            {
                Route.Motor => plugin?.BaseTabProfile?.Name,
                Route.MBooster => plugin?.MBoosterSettingsHome?.Profile?.Name,
                _ => plugin?.Settings?.ProfileStore?.CurrentProfile?.Name,
            }) ?? "(unknown)";

            // Header card key/value rows.
            ConfirmPresetText.Text = SelectedPreset.Name;
            ConfirmProfileText.Text = profileName;

            // Pedals only: which role the preset configures, and where it lands.
            // A PitHouse preset carries all three role sections but fills in
            // only its own — the other two are the device-wide snapshot, so the
            // header has to say which one is actually being imported.
            bool hasSubject = !string.IsNullOrEmpty(Plan.SubjectRoleDisplay);
            SubjectRoleLabel.Visibility = hasSubject ? Visibility.Visible : Visibility.Collapsed;
            SubjectRoleText.Visibility = hasSubject ? Visibility.Visible : Visibility.Collapsed;
            SubjectRoleText.Text = Plan.SubjectRoleDisplay ?? "";

            // Retargeting only means something when one section drives one
            // pedal — a calibration-only preset already covers every role.
            bool canRetarget = hasSubject && !Plan.AutoMatchedPerRole
                               && TargetPedalCombo.Items.Count > 0;
            ApplyToLabel.Visibility = canRetarget ? Visibility.Visible : Visibility.Collapsed;
            TargetPedalCombo.Visibility = canRetarget ? Visibility.Visible : Visibility.Collapsed;

            // Show the full diff list (changed AND unchanged) so the user can
            // see the complete mapping. The DataTemplate dims unchanged rows
            // so the actual changes still stand out. Counts feed the footer
            // caption and the Apply-button enable below.
            DiffList.ItemsSource = Plan.Diffs;

            int changedCount = 0;
            foreach (var d in Plan.Diffs) if (d.Changed) changedCount++;

            // The "no-op" empty state only fires when the preset produced zero
            // mappable rows at all — e.g. a preset whose deviceParams had no
            // recognisable keys. With at least one row we always show the list.
            NoChangesText.Visibility = Plan.Diffs.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (Plan.NotImported.Count > 0)
            {
                NotImportedList.ItemsSource = Plan.NotImported;
                NotImportedCard.Visibility = Visibility.Visible;
            }
            else
            {
                NotImportedCard.Visibility = Visibility.Collapsed;
            }

            if (!string.IsNullOrEmpty(Plan.FatalError))
            {
                FatalErrorText.Text = Plan.FatalError;
                FatalErrorBanner.Visibility = Visibility.Visible;
                ApplyButton.IsEnabled = false;
            }
            else
            {
                FatalErrorBanner.Visibility = Visibility.Collapsed;
                ApplyButton.IsEnabled = changedCount > 0;
            }

            // Footer status caption summarises the diff count so the user
            // sees the impact without having to scan the list.
            int totalMapped = Plan.Diffs.Count;
            if (totalMapped == 0)
                FooterStatusText.Text = Strings.Import_Footer_NoMappable;
            else if (changedCount == 0)
                FooterStatusText.Text = string.Format(Strings.Import_Footer_AllMatch, totalMapped);
            else
                FooterStatusText.Text = string.Format(Strings.Import_Footer_WillChange, changedCount, totalMapped);

            PickerPanel.Visibility = Visibility.Collapsed;
            ConfirmPanel.Visibility = Visibility.Visible;

            // Swap footer button visibility: Next → Apply, show Back.
            NextButton.Visibility = Visibility.Collapsed;
            ApplyButton.Visibility = Visibility.Visible;
            BackButton.Visibility = Visibility.Visible;
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            SelectedPreset = null;
            Plan = null;
            _planPlugin = null;
            _presetPath = null;
            _pedalControllers = Array.Empty<MBoosterDeviceController>();
            PopulatePedalTargets(null);
            ConfirmPanel.Visibility = Visibility.Collapsed;
            PickerPanel.Visibility = Visibility.Visible;

            // Restore footer to picker phase.
            NextButton.Visibility = Visibility.Visible;
            ApplyButton.Visibility = Visibility.Collapsed;
            BackButton.Visibility = Visibility.Collapsed;
            FooterStatusText.Text = "";
        }

        private void Apply_Click(object sender, RoutedEventArgs e)
        {
            if (Plan == null || SelectedPreset == null) return;

            var plugin = AzomPlugin.Instance;
            if (plugin == null || !ReferenceEquals(plugin, _planPlugin))
            {
                // Rebuilt against the live instance and shown again, so the user
                // confirms the diff that will actually be written.
                string? path = _presetPath;
                if (path == null || !LoadPresetAndConfirm(path)) Back_Click(sender, e);
                return;
            }

            string applied = SelectedPreset.Name;
            ApplyPlan(plugin, Plan);

            // Return to the picker phase and surface a confirmation caption.
            // Back_Click clears SelectedPreset/Plan and resets the footer, so
            // capture the name first and set the caption afterwards.
            Back_Click(sender, e);
            RefreshLists();
            FooterStatusText.Text = string.Format(Strings.Import_Footer_Applied, applied);
        }

        /// <summary>
        /// Write <paramref name="plan"/> into the profiles its diffs point at, then
        /// push to live hardware and save.
        /// </summary>
        private static void ApplyPlan(AzomPlugin plugin, ImportPlan plan)
        {
            // 1) Mutate the profiles + mBooster settings via the per-diff closures.
            //    Apply errors on individual rows shouldn't abort the rest — log
            //    and continue.
            foreach (var diff in plan.Diffs)
            {
                if (!diff.Changed) continue;
                try { diff.Apply(); }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM/Import] apply '{diff.Label}': {ex.Message}");
                }
            }

            // 2) Push base / wheel / pedal / handbrake / dash / ambient / ab9 /
            //    motion settings to live hardware. ApplyProfile routes through
            //    HardwareApplier.ApplyProfileHardware (per-subsystem detection-gated
            //    writes, the Base tab's settings and mBooster from wherever they
            //    live) and then PersistSettings — so this single call handles both
            //    the hardware push and the save. It also counts as a deliberate
            //    apply, so the writes go out with "Apply profile settings on
            //    launch" off.
            var profile = plugin.Settings?.ProfileStore?.CurrentProfile;
            if (profile != null)
            {
                try { plugin.ApplyProfile(profile); }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM/Import] ApplyProfile: {ex.Message}");
                }
            }

            // 3) Push each touched mBooster explicitly as a user-requested write so
            //    newly-imported calibration reaches the device without waiting for
            //    a reconnect edge.
            foreach (var controller in plan.TouchedMBoosters)
            {
                if (controller == null) continue;
                try
                {
                    var settings = controller.CurrentSettings;
                    if (settings != null)
                        plugin.HardwareApplier.ApplyMBoosterToHardware(controller, settings, userRequested: true);
                }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM/Import] ApplyMBoosterToHardware: {ex.Message}");
                }
            }

            // 4) The mBooster panel seeds once per (profile, pedal, settings
            //    object); an import edits that same object in place, so drop the
            //    seed explicitly. Every other surface repaints on its own tick.
            if (plan.TouchedMBoosters.Count > 0) MBoosterSettingsPanel.InvalidateSeeds();
        }
    }
}
