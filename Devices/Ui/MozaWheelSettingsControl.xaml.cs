using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MozaControls;
using Azom.Devices.Ui;
using Azom.Resources;
using Azom.Telemetry;
using Azom.Telemetry.Dashboard;
using Azom.UI;
using static Azom.UI.UiHelpers;
using static Azom.Devices.Ui.WheelUiHelpers;
using Azom.Settings;
using Azom.Devices.Led;

namespace Azom.Devices.Ui
{
    public partial class MozaWheelSettingsControl : UserControl
    {
        private AzomPlugin? _plugin;
        private MozaDeviceManager? _device;
        private MozaData? _data;
        private AzomPluginSettings? _settings;
        private readonly EventSuppressor _suppressor = new EventSuppressor();
        private bool _suppressEvents => _suppressor.Suppressed;
        private bool _swatchesBuilt;

        private readonly DispatcherTimer _refreshTimer;

        /// <summary>
        /// Wheel device this control's device instance represents (resolved from the
        /// device-type GUID by the extension). Drives the device-aware connection check
        /// via <see cref="MozaLedDeviceManager.IsDeviceConnected"/> — detection-based,
        /// so the tab reflects detection regardless of whether the virtual LED driver
        /// has been injected yet. Null = unknown device.
        /// </summary>
        internal WheelDeviceRef? WheelDevice { get; set; }

        // Color swatch references
        private readonly Border[] _wheelFlagColorSwatches = new Border[6];
        private readonly Border[] _wheelButtonColorSwatches = new Border[MozaData.WheelButtonMax];
        private readonly CheckBox[] _wheelButtonDefaultTelemetryChecks = new CheckBox[MozaData.WheelButtonMax];
        private readonly FrameworkElement[] _wheelButtonSlotContainers = new FrameworkElement[MozaData.WheelButtonMax];
        private const int WheelRpmSwatchMax = 25;
        private readonly Border[] _wheelRpmColorSwatches = new Border[WheelRpmSwatchMax];
        private readonly TextBlock[] _wheelRpmIndexLabels = new TextBlock[WheelRpmSwatchMax];

        public MozaWheelSettingsControl()
        {
            using (_suppressor.Begin())
            {
                InitializeComponent();
                // Resolved per use: WheelDevice is assigned after construction.
                Func<Guid?> pageGuid = () => _plugin?.DeviceProfiles?.WheelPageGuidFor(WheelDevice);
                DashMgmtHost.Content = new DashboardManagementControl { WheelPageGuid = pageGuid };
                DashFilesHost.Content = new DashboardFilesControl { WheelPageGuid = pageGuid };

                if (ResolvePlugin())
                    BuildColorSwatches();
            }

            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _refreshTimer.Tick += OnRefreshTick;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            UserActivity.Track(this, () => _plugin);
        }

        private void OnRefreshTick(object? sender, EventArgs e)
        {
            try { RefreshWheel(); }
            catch (Exception ex) { MozaLog.DebugIfChanged("ui-tick-wheel", $"[AZOM] Wheel page tick failed: {ex}"); }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // ResolvePlugin (called from OnRefreshTick every 500ms) is where
            // DashboardSelectionChanged gets subscribed; do an initial attempt
            // here too so the first tick of the new control isn't responsible
            // for catching a same-instant profile-apply event.
            ResolvePlugin();
            if (!_refreshTimer.IsEnabled) _refreshTimer.Start();
            UpdateInputsLiveTimer();
        }

        /// <summary>
        /// Tab activation in the wheel-settings TabControl. Triggers a single
        /// on-demand read of the LED colors for the activated tab so the swatch
        /// row reflects the wheel's currently-stored static palette without
        /// requiring continuous background polling.
        ///
        /// Replaces the prior periodic TickEmitLedStatePolls + widget-poll
        /// color-read slots (removed 2026-05-27). Those scanned LED state at
        /// ~1 Hz forever and produced "Unexpected cmd: 31" firmware warnings
        /// on the Universal HUB path.
        ///
        /// Per-group SimHub-mode gating: each LED group (RPM / Buttons / Knobs)
        /// has its own mode field (0=Off, 1=SimHub/telemetry-driven, 2=Static).
        /// We fire the read when the activated tab's group is NOT in SimHub
        /// mode — Off and Static both allow reads (EEPROM holds the configured
        /// palette regardless of whether LEDs are physically rendering). Only
        /// SimHub mode blocks: the live pipeline owns the wheel's frame buffer
        /// and a static-color read during that may either return transient
        /// telemetry colors or briefly stall the live render. The check is
        /// intentionally per-group rather than the global
        /// MozaLedDeviceManager.IsLiveAnywhere() flag: knob ring telemetry
        /// being active shouldn't block reads on the RPM tab if the RPM
        /// group itself is in Static or Off mode.
        ///
        /// When the read is skipped due to mode, the swatches retain whatever
        /// the wheel-detect initial probe in DeviceProber populated plus any
        /// explicit UI-driven writes since.
        /// </summary>
        private void WheelTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Filter to the WheelTabs control's own selection event — child
            // ComboBoxes etc. also raise SelectionChanged and would otherwise
            // re-trigger this every dropdown interaction.
            if (!ReferenceEquals(e.OriginalSource, WheelTabs)) return;
            UpdateInputsLiveTimer();
            if (_device == null || _plugin == null || _data == null) return;

            var selected = WheelTabs.SelectedItem as TabItem;
            if (selected == null) return;

            var info = _plugin.WheelModelInfo;
            if (info == null) return;

            var cmds = new System.Collections.Generic.List<string>();
            string groupLabel;
            int groupMode;
            if (ReferenceEquals(selected, RpmTab))
            {
                groupLabel = "RPM";
                groupMode = _data.WheelTelemetryMode;
                if (groupMode == 1) goto skipReadByMode;
                for (int i = 1; i <= info.RpmLedCount; i++)
                    cmds.Add($"wheel-rpm-color{i}");
            }
            else if (ReferenceEquals(selected, ButtonsTab))
            {
                groupLabel = "Buttons";
                groupMode = _data.WheelButtonsLedMode;
                if (groupMode == 1) goto skipReadByMode;
                for (int i = 1; i <= info.ButtonLedCount; i++)
                    cmds.Add($"wheel-button-color{i}");
            }
            else if (ReferenceEquals(selected, KnobsTab))
            {
                // No SimHub-mode gate: these are the stored colours, not the live
                // frame buffer, and knobs outside the live mask render them.
                groupLabel = "Knobs";
                int knobs = Math.Min(info.KnobCount, 5);
                for (int k = 1; k <= knobs; k++)
                    cmds.Add($"wheel-knob{k}-active-color");
                int ringTotal = info.KnobRingLedTotal;
                for (int i = 1; i <= ringTotal; i++)
                    cmds.Add($"wheel-knob-bg-color{i}");
            }
            else
            {
                return;
            }

            if (cmds.Count == 0) return;
            MozaLog.Debug(
                $"[AZOM] Tab '{selected.Name}' activated: reading {cmds.Count} {groupLabel} LED color(s) on-demand");
            _device.ReadSettingsPaced(cmds.ToArray());
            return;

skipReadByMode:
            // Mode values: 0=Off, 1=SimHub, 2=Static. Block only on SimHub
            // (live pipeline owns the wheel's color registers for this group).
            // Off and Static both proceed — EEPROM holds the configured palette
            // and the read is safe regardless of whether LEDs are physically
            // rendering.
            MozaLog.Debug(
                $"[AZOM] Tab '{selected.Name}' activated: skipping {groupLabel} LED color read " +
                $"(group mode={groupMode} = SimHub; reads only gate-block on mode=1)");
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            StopInputsLiveTimer();
            _refreshTimer.Stop();
            // A mid-countdown paddle calibration timer would otherwise root the page.
            _paddleCalTimer?.Stop();
            _paddleCalTimer = null;
        }

        private bool ResolvePlugin()
        {
            _plugin = AzomPlugin.Instance;
            if (_plugin == null) return false;
            _device = _plugin.DeviceManager;
            _data = _plugin.Data;
            _settings = _plugin.Settings;
            return true;
        }

        // ===== Color swatches =====

        private void BuildColorSwatches()
        {
            if (_swatchesBuilt || _data == null) return;
            // Flag LEDs live on the Meter sub-device (RS21 DB); swatch writes route via dash-flag-color*.
            BuildSwatchRow(WheelFlagColorPanel, _wheelFlagColorSwatches, 6, "dash-flag-color", _data.WheelFlagColors, SwatchSection.Flag);
            BuildButtonSwatchRow();
            BuildRpmSwatches();
            InitInlineColorEditors();
            // KnobRingViz panels for the Knobs tab. Wrapped: a failure here must
            // not take the whole device control down.
            try { BuildKnobRingVizPanels(); }
            catch (Exception ex) { MozaLog.Warn($"[AZOM] BuildKnobRingVizPanels failed: {ex.Message}"); }
            _swatchesBuilt = true;
        }

        private void BuildRpmSwatches()
        {
            if (_data == null) return;
            int count = Math.Min(WheelRpmSwatchMax, _data.WheelRpmColors.Length);
            var indexStyle = TryFindResource("LedIndex") as Style;
            for (int i = 0; i < count; i++)
            {
                var idxLabel = new TextBlock { Text = (i + 1).ToString(), Style = indexStyle };
                WheelRpmIndexPanel.Children.Add(idxLabel);
                _wheelRpmIndexLabels[i] = idxLabel;
            }
            BuildSwatchRow(WheelRpmColorPanel, _wheelRpmColorSwatches, count, "wheel-rpm-color", _data.WheelRpmColors, SwatchSection.Rpm);
        }

        // Overlay-wins helper: unpack the persisted overlay's packed int[] array
        // into a fresh byte[][] when present; fall back to _data's wheel-mirrored
        // bytes otherwise. Slots past the overlay's length, and unset (-1) slots
        // of a sparse knob palette, read from _data so a short overlay (e.g.
        // legacy 10-entry array) doesn't blank out the higher slots. Used to
        // render LED swatches without letting the wheel's transient response
        // state mask the user's saved choice.
        private static byte[][] MergeOverlayIntoData(int[]? packedOverlay, byte[][] data)
        {
            var result = new byte[data.Length][];
            for (int i = 0; i < data.Length; i++)
            {
                if (packedOverlay != null && i < packedOverlay.Length && packedOverlay[i] >= 0)
                {
                    var rgb = MozaProfile.UnpackColor(packedOverlay[i]);
                    result[i] = new[] { rgb[0], rgb[1], rgb[2] };
                }
                else
                {
                    result[i] = data[i];
                }
            }
            return result;
        }

        private void BuildSwatchRow(StackPanel panel, Border[] swatches, int count,
            string commandPrefix, byte[][] colorSource, SwatchSection section = SwatchSection.None)
        {
            // Inline-editor swatches (RPM/Flag/Button) render as circles per the
            // redesign; legacy (no section) stay rounded squares.
            double radius = section == SwatchSection.None ? 3 : 14;
            for (int i = 0; i < count; i++)
            {
                var border = new Border
                {
                    Width = 28, Height = 28,
                    BorderBrush = GetCachedBrush(85, 85, 85),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(radius),
                    Margin = new Thickness(2, 0, 2, 0),
                    Cursor = Cursors.Hand,
                    Background = Brushes.Black,
                    Tag = new ColorSwatchInfo
                    {
                        CommandPrefix = commandPrefix,
                        Index = i,
                        ColorSource = colorSource,
                        Section = section,
                    },
                };
                border.MouseLeftButtonUp += ColorSwatch_Click;
                panel.Children.Add(border);
                swatches[i] = border;
            }
        }

        private void BuildButtonSwatchRow()
        {
            if (_data == null) return;
            const int count = MozaData.WheelButtonMax;
            for (int i = 0; i < count; i++)
            {
                var col = new StackPanel
                {
                    Orientation = Orientation.Vertical,
                    Margin = new Thickness(2, 0, 2, 0),
                    HorizontalAlignment = HorizontalAlignment.Center,
                };

                var border = new Border
                {
                    Width = 28, Height = 28,
                    BorderBrush = GetCachedBrush(85, 85, 85),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(14),  // circle
                    Cursor = Cursors.Hand,
                    Background = Brushes.Black,
                    Tag = new ColorSwatchInfo
                    {
                        CommandPrefix = "wheel-button-color",
                        Index = i,
                        ColorSource = _data.WheelButtonColors,
                        Section = SwatchSection.Button,
                    },
                };
                border.MouseLeftButtonUp += ColorSwatch_Click;
                col.Children.Add(border);
                _wheelButtonColorSwatches[i] = border;

                var cb = new CheckBox
                {
                    Margin = new Thickness(0, 4, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    IsChecked = _data.WheelButtonDefaultDuringTelemetry[i],
                    ToolTip = "Default during telemetry: replace 'off' with this button's color whenever SimHub is sending telemetry.",
                    Tag = i,
                };
                cb.Checked += ButtonDefaultTelemetryCheck_Changed;
                cb.Unchecked += ButtonDefaultTelemetryCheck_Changed;
                col.Children.Add(cb);
                _wheelButtonDefaultTelemetryChecks[i] = cb;

                WheelButtonColorPanel.Children.Add(col);
                _wheelButtonSlotContainers[i] = col;
            }
        }

        private void ButtonDefaultTelemetryCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || _plugin == null || _data == null) return;
            var cb = (CheckBox)sender;
            int i = (int)cb.Tag;
            if (i < 0 || i >= _data.WheelButtonDefaultDuringTelemetry.Length) return;
            _data.WheelButtonDefaultDuringTelemetry[i] = cb.IsChecked == true;
            _plugin.UpdateWheelLed(WheelLedGroup.Buttons, o =>
                o.WheelButtonDefaultDuringTelemetry = (bool[])_data.WheelButtonDefaultDuringTelemetry.Clone());
            _plugin.SaveSettings();
        }

        // Routes a clicked swatch to the matching inline editor (PaletteStrip +
        // label panel) instead of opening a modal ColorPickerDialog.
        private enum SwatchSection { None, Rpm, Flag, Button }

        private class ColorSwatchInfo
        {
            public string CommandPrefix = "";
            public int Index;
            public byte[][] ColorSource = Array.Empty<byte[]>();
            // Identifies which inline editor panel owns this swatch.
            public SwatchSection Section = SwatchSection.None;
        }

        // Track the currently-selected swatch per inline editor so we can
        // (a) write palette picks into it and (b) restore the prior swatch's
        // default border when a different one is clicked.
        private Border? _rpmSelectedSwatch;
        private Border? _flagSelectedSwatch;
        private Border? _buttonSelectedSwatch;
        private bool _inlineEditorsBuilt;

        private void InitInlineColorEditors()
        {
            if (_inlineEditorsBuilt) return;
            _inlineEditorsBuilt = true;

            // CUSTOM chip on every PaletteStrip pops the legacy hue dialog as a
            // fallback. Set once globally (PaletteStrip.CustomPickerFactory is
            // static) so all palettes share it. The lambda MUST resolve the
            // owner window via Application.Current — capturing `this` via
            // Window.GetWindow(this) would root this MozaWheelSettingsControl
            // in a static field for the lifetime of the AppDomain.
            if (PaletteStrip.CustomPickerFactory == null)
            {
                PaletteStrip.CustomPickerFactory = (current) =>
                {
                    var dlg = new ColorPickerDialog(current.R, current.G, current.B);
                    dlg.Owner = System.Windows.Application.Current?.MainWindow;
                    if (dlg.ShowDialog() != true) return null;
                    return Color.FromRgb(dlg.SelectedR, dlg.SelectedG, dlg.SelectedB);
                };
            }

            WiRpmPalette.ColorChanged    += (_, c) => OnInlinePaletteCommit(SwatchSection.Rpm, c);
            WiFlagPalette.ColorChanged   += (_, c) => OnInlinePaletteCommit(SwatchSection.Flag, c);
            WiButtonPalette.ColorChanged += (_, c) => OnInlinePaletteCommit(SwatchSection.Button, c);
        }

        private Border? GetSelectedSwatch(SwatchSection s) => s switch
        {
            SwatchSection.Rpm    => _rpmSelectedSwatch,
            SwatchSection.Flag   => _flagSelectedSwatch,
            SwatchSection.Button => _buttonSelectedSwatch,
            _ => null,
        };

        private void SetSelectedSwatch(SwatchSection s, Border? b)
        {
            switch (s)
            {
                case SwatchSection.Rpm:    _rpmSelectedSwatch = b; break;
                case SwatchSection.Flag:   _flagSelectedSwatch = b; break;
                case SwatchSection.Button: _buttonSelectedSwatch = b; break;
            }
        }

        private (Border? editor, TextBlock? label, PaletteStrip? palette) GetEditorWidgets(SwatchSection s) => s switch
        {
            SwatchSection.Rpm    => (WiRpmEditorPanel, WiRpmEditorLabel, WiRpmPalette),
            SwatchSection.Flag   => (WiFlagEditorPanel, WiFlagEditorLabel, WiFlagPalette),
            SwatchSection.Button => (WiButtonEditorPanel, WiButtonEditorLabel, WiButtonPalette),
            _ => (null, null, null),
        };

        private static string FormatSwatchLabel(SwatchSection s, int idx) => s switch
        {
            SwatchSection.Rpm    => $"LED {idx + 1:D2}",
            SwatchSection.Flag   => $"FLAG {idx + 1}",
            SwatchSection.Button => $"BUTTON {idx + 1:D2}",
            _ => "",
        };

        private static void ResetSwatchBorder(Border swatch)
        {
            swatch.BorderBrush = GetCachedBrush(85, 85, 85);
            swatch.BorderThickness = new Thickness(1);
            swatch.Effect = null;
        }

        private void SelectSwatchForEditor(Border swatch, ColorSwatchInfo info)
        {
            var s = info.Section;
            if (s == SwatchSection.None) return;
            var (editor, label, palette) = GetEditorWidgets(s);
            if (editor == null || label == null || palette == null) return;

            // Same LED again while its editor is open: toggle it closed.
            var prev = GetSelectedSwatch(s);
            if (ReferenceEquals(prev, swatch) && editor.Visibility == Visibility.Visible)
            {
                ResetSwatchBorder(swatch);
                SetSelectedSwatch(s, null);
                editor.Visibility = Visibility.Collapsed;
                return;
            }

            if (prev != null) ResetSwatchBorder(prev);

            // Highlight the new selection with cyan + soft glow.
            swatch.BorderBrush = (Brush)(TryFindResource("CyanBrush") ?? Brushes.Cyan);
            swatch.BorderThickness = new Thickness(2);
            swatch.Effect = (System.Windows.Media.Effects.Effect?)TryFindResource("CyanGlowSoftEffect");
            SetSelectedSwatch(s, swatch);

            // Pre-seed palette with the swatch's current colour and reveal the
            // editor row + label.
            var current = info.ColorSource[info.Index];
            using (_suppressor.Begin())
            {
                palette.SelectedColor = Color.FromRgb(current[0], current[1], current[2]);
            }
            label.Text = FormatSwatchLabel(s, info.Index);
            editor.Visibility = Visibility.Visible;
        }

        private void OnInlinePaletteCommit(SwatchSection s, Color c)
        {
            if (_suppressEvents || _plugin == null) return;
            var swatch = GetSelectedSwatch(s);
            if (swatch == null) return;
            var info = (ColorSwatchInfo)swatch.Tag;
            CommitColorToSwatch(swatch, info, c.R, c.G, c.B);
        }

        private void CommitColorToSwatch(Border swatch, ColorSwatchInfo info, byte r, byte g, byte b)
        {
            if (_plugin == null || _data == null) return;
            string cmdName = !string.IsNullOrEmpty(info.CommandPrefix)
                ? $"{info.CommandPrefix}{info.Index + 1}"
                : "";
            if (!string.IsNullOrEmpty(cmdName))
            {
                // Route LED-colour writes through the LED helper so the live cache
                // for the matching kind is invalidated after the write — without that,
                // the live pipeline could dedup its next frame against a stale
                // _last* and leave the wheel showing the static value. Non-LED
                // commands fall through to the plain helper.
                LedKind kind = info.Section switch
                {
                    SwatchSection.Rpm    => LedKind.Rpm,
                    SwatchSection.Flag   => LedKind.Flag,
                    SwatchSection.Button => LedKind.Button,
                    _ => LedKind.None,
                };
                if (kind != LedKind.None)
                    _plugin.HardwareApplier.WriteLedColorIfWheelDetected(cmdName, r, g, b, kind);
                else
                    _plugin.HardwareApplier.WriteColorIfWheelDetected(cmdName, r, g, b);
            }
            // B4: atomic 3-byte write — Display() may read this slot's RGB triplet
            // concurrently for the "default during telemetry" override path
            // (WheelButtonColors specifically). Cheap in the no-contention case.
            _data.WriteLedColor(info.ColorSource[info.Index], r, g, b);
            swatch.Background = GetCachedBrush(r, g, b);

            // MozaProfile.CaptureFromCurrent explicitly skips wheel-LED fields
            // ("UI handlers must write the overlay directly"), so without an
            // explicit overlay update the next ApplyWheelToHardware tick
            // overwrites the user's pick with the stale overlay value. Pack
            // the full array of the matching section into the active wheel
            // overlay so the change actually survives a restart.
            switch (info.Section)
            {
                case SwatchSection.Rpm:
                    _plugin.UpdateWheelLed(WheelLedGroup.Rpm, o =>
                        o.WheelRpmColors = MozaProfile.PackColors(_data.WheelRpmColors));
                    break;
                case SwatchSection.Flag:
                    _plugin.UpdateWheelLed(WheelLedGroup.Rpm, o =>
                        o.WheelFlagColors = MozaProfile.PackColors(_data.WheelFlagColors));
                    break;
                case SwatchSection.Button:
                    _plugin.UpdateWheelLed(WheelLedGroup.Buttons, o =>
                        o.WheelButtonColors = MozaProfile.PackColors(_data.WheelButtonColors));
                    break;
            }

            _plugin.SaveSettings();
        }

        // ===== Global vs per-profile LED tabs =====

        private void SyncGlobalLedToggles(Guid? pageGuid)
        {
            var dp = _plugin?.DeviceProfiles;
            using (_suppressor.Begin())
            {
                foreach (var (toggle, group) in new[]
                {
                    (RpmGlobalLedToggle, WheelLedGroup.Rpm),
                    (ButtonsGlobalLedToggle, WheelLedGroup.Buttons),
                    (KnobsGlobalLedToggle, WheelLedGroup.Knobs),
                })
                {
                    var vis = pageGuid.HasValue ? Visibility.Visible : Visibility.Collapsed;
                    if (toggle.Visibility != vis) toggle.Visibility = vis;
                    bool on = dp?.IsWheelLedGlobal(pageGuid, group) == true;
                    if ((toggle.IsChecked == true) != on) toggle.IsChecked = on;
                }
            }
        }

        private void GlobalLedToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            if (!(sender is System.Windows.Controls.Primitives.ToggleButton toggle) || !(toggle.Tag is string tag)
                || !Enum.TryParse(tag, out WheelLedGroup group)) return;
            var dp = _plugin.DeviceProfiles;
            var pageGuid = dp?.WheelPageGuidFor(WheelDevice);
            if (dp == null || !pageGuid.HasValue) return;
            dp.SetWheelLedGlobal(pageGuid.Value, group, toggle.IsChecked == true);
        }

        // ===== Knob palette persistence =====
        // The saved knob arrays are sparse: a slot is -1 until the user sets it.
        // Edits start from the SAVED array and set only the touched slots — never
        // a repack of _data, whose not-yet-read slots hold the black default.

        private void PersistKnobRingSlots(System.Collections.Generic.IEnumerable<(int absIdx, int packed)> slots)
        {
            if (_plugin == null) return;
            _plugin.UpdateWheelLed(WheelLedGroup.Knobs, o =>
            {
                var arr = GrowUnset(o.WheelKnobRingColors, MozaData.KnobRingLedMax);
                foreach (var (absIdx, packed) in slots)
                    if (absIdx >= 0 && absIdx < arr.Length) arr[absIdx] = packed;
                o.WheelKnobRingColors = arr;
            });
        }

        private void PersistKnobActiveSlot(int knob, int packed)
        {
            if (_plugin == null || knob < 0 || knob >= MozaData.WheelKnobMax) return;
            _plugin.UpdateWheelLed(WheelLedGroup.Knobs, o =>
            {
                var arr = GrowUnset(o.WheelKnobPrimaryColors, MozaData.WheelKnobMax);
                arr[knob] = packed;
                o.WheelKnobPrimaryColors = arr;
            });
        }

        // Fresh copy of `src` padded to at least `length` slots with -1 (unset).
        private static int[] GrowUnset(int[]? src, int length)
        {
            var arr = MozaProfile.NewUnsetColorArray(Math.Max(length, src?.Length ?? 0));
            if (src != null) Array.Copy(src, arr, src.Length);
            return arr;
        }

        // Write one colour to every ring LED of a knob (wire + _data mirror) and
        // return the (ringIndex, packed) slots written so the caller can persist them.
        // slotFilter (0-based ring slot) narrows the write, e.g. to odd LEDs only.
        private System.Collections.Generic.List<(int absIdx, int packed)> BulkSetKnobRingColor(
            int knobIdx, byte r, byte g, byte b, Func<int, bool>? slotFilter = null)
        {
            var slots = new System.Collections.Generic.List<(int absIdx, int packed)>();
            if (_data == null || _plugin == null) return slots;
            var model = _plugin.WheelModelInfo;
            if (model?.KnobRingLeds == null || knobIdx < 0 || knobIdx >= model.KnobRingLeds.Length) return slots;
            if (!_plugin.IsWheelLedGroupPresent(3)) return slots;

            int startIdx = model.KnobRingStartIndex(knobIdx);
            int count = model.KnobRingLeds[knobIdx];
            int packed = MozaProfile.PackColor(new[] { r, g, b });
            for (int i = 0; i < count; i++)
            {
                if (slotFilter != null && !slotFilter(i)) continue;
                int ledIdx = startIdx + i;
                if (ledIdx >= MozaData.KnobRingLedMax) break;
                // Wheel-LED write + live-cache invalidation.
                _plugin.HardwareApplier.WriteLedColorIfWheelDetected($"wheel-knob-bg-color{ledIdx + 1}", r, g, b, LedKind.Knob);
                // B4: atomic 3-byte write.
                _data.WriteLedColor(_data.KnobRingColors[ledIdx], r, g, b);
                slots.Add((ledIdx, packed));
            }
            return slots;
        }

        private void ColorSwatch_Click(object sender, MouseButtonEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            var border = (Border)sender;
            var info = (ColorSwatchInfo)border.Tag;
            // RPM / Flag / Button swatches route to the inline editor (cyan
            // selection ring + PaletteStrip below).
            if (info.Section != SwatchSection.None)
                SelectSwatchForEditor(border, info);
        }

        // ===== Refresh =====

        private void RefreshWheel()
        {
            if (!ResolvePlugin())
            {
                WheelNotDetectedPanel.Visibility = Visibility.Visible;
                DashboardTab.Visibility = Visibility.Collapsed;
                FilesTab.Visibility = Visibility.Collapsed;
                RpmTab.Visibility = Visibility.Collapsed;
                ButtonsTab.Visibility = Visibility.Collapsed;
                KnobsTab.Visibility = Visibility.Collapsed;
                return;
            }

            if (!_swatchesBuilt)
                BuildColorSwatches();

            // This wheel page's own store; the generic / old-protocol pages follow
            // the attached wheel (null until one identifies).
            var dp = _plugin!.DeviceProfiles;
            var pageGuid = dp?.WheelPageGuidFor(WheelDevice);
            DeviceProfileSelector.Bind(DeviceProfileRow, DeviceProfileList,
                pageGuid.HasValue ? dp!.WheelStore(pageGuid.Value, seed: true) : null);
            SyncGlobalLedToggles(pageGuid);

            // Device-aware connection check sourced from plugin detection state
            // (not the lazily-injected LED driver) so the tab reflects detection
            // even at the desktop before any DataUpdate injects the driver.
            bool wheelConnected = MozaLedDeviceManager.IsDeviceConnected(_plugin, WheelDevice);

            bool isOldProtoDevice = WheelDevice?.Prefix == MozaDeviceConstants.OldProtocolMarker;
            // IsConnected() already matched this device to the connected wheel, so
            // the global flag tells us its protocol. Covers both the generic
            // old-proto marker device and a model-specific old wheel (ES @ 0x18).
            bool oldWheel = wheelConnected && _plugin!.IsOldWheelDetected;
            // Wait for wheel-model-name to arrive before declaring the panel
            // "ready": the per-page guid is keyed off the model prefix, and any
            // UI write into a per-page bundle/overlay before that resolves
            // silently drops on disk (no guid → no dict slot → no save).
            // Detection runs in two beats — wheel-telemetry-mode flips
            // NewWheelDetected, then wheel-model-name arrives a few hundred ms
            // later. Gating on IsWheelPageReady delays the tabs until the second
            // beat lands, so the user can't touch a dropdown / palette before
            // their choice can be persisted.
            bool newWheel = wheelConnected && !isOldProtoDevice
                            && _plugin!.IsNewWheelDetected
                            && _plugin!.IsWheelPageReady;

            using (_suppressor.Begin())
            {
                bool anyWheel = newWheel || oldWheel;
                WheelNotDetectedPanel.Visibility = anyWheel ? Visibility.Collapsed : Visibility.Visible;

                string identityLine = anyWheel && WheelDevice?.IsModelSpecific == true
                                      && _plugin!.Settings?.MultipleWheelsPerModel == true
                    ? Azom.UI.WheelDeviceText.Attached(_plugin)
                    : "";
                if (WheelIdentityLine.Text != identityLine)
                {
                    WheelIdentityLine.Text = identityLine;
                    WheelIdentityLine.Visibility = identityLine.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                }

                var modelInfoForTabs = newWheel ? _plugin?.WheelModelInfo : null;
                // Tri-state display gate: known-display wheels (HasDisplay==true) show the
                // dashboard tab immediately on connect; known-no-display wheels (false) never
                // show it; unknown models defer to the runtime IsDisplayDetected probe.
                // DECOUPLED: the WHEEL's dashboard tab is shown iff the WHEEL drives its
                // own screen — independent of any CM2. A CM2 has its OWN device page
                // (MozaDashSettingsControl) driven by the dedicated _cm2Sender, so a
                // display wheel + CM2 correctly shows BOTH tabs. FSR V1 (group-0x42
                // driver) always has its own screen. (ShouldDriveDashboard already
                // returns false for a screenless wheel + bus CM2.)
                bool showTelemetry = newWheel
                                     && ((_plugin?.IsFsr1DisplayWheel ?? false)
                                         || (_plugin?.ShouldDriveDashboard() ?? false));
                // FSR1's group-0x42 display has no tier-def upload path.
                bool showFilesTab = showTelemetry && !(_plugin?.IsFsr1DisplayWheel ?? false);
                bool showButtonsTab = newWheel && (modelInfoForTabs?.ButtonLedCount ?? 0) > 0;
                // Knobs tab covers two independent capabilities: knob LEDs
                // (KnobCount) and configurable rotary encoders (what the wheel
                // answered for wheel-knob-signal-mode / wheel-knob-mode). Either
                // one earns the tab — most rims have encoders and no knob LEDs.
                bool showKnobsTab = newWheel
                                    && ((modelInfoForTabs?.KnobCount ?? 0) > 0 || HasKnobEncoders());

                // Inputs is gated on THIS page's wheel being the attached one, like
                // every other tab. Its handlers (paddles mode / clutch point /
                // calibration / joystick) resolve their target from the CONNECTED
                // wheel — UpdateActiveWheelProfile keys on _data.WheelModelName and
                // WriteIfWheelDetected only checks "some wheel is detected" — so an
                // ungated Inputs tab let the CS Pro page rewrite the KS Pro's profile
                // slot and flash its firmware (and vice versa).
                InputsTab.Visibility = anyWheel ? Visibility.Visible : Visibility.Collapsed;
                DashboardTab.Visibility = showTelemetry ? Visibility.Visible : Visibility.Collapsed;
                FilesTab.Visibility = showFilesTab ? Visibility.Visible : Visibility.Collapsed;
                RpmTab.Visibility = newWheel ? Visibility.Visible : Visibility.Collapsed;
                ButtonsTab.Visibility = showButtonsTab ? Visibility.Visible : Visibility.Collapsed;
                KnobsTab.Visibility = showKnobsTab ? Visibility.Visible : Visibility.Collapsed;
                SleepTab.Visibility = newWheel ? Visibility.Visible : Visibility.Collapsed;

                RpmNewContent.Visibility = newWheel ? Visibility.Visible : Visibility.Collapsed;

                // The ES (old protocol) has only the Inputs page — no RPM/Buttons/
                // Knobs/Dashboard/Sleep tabs — so drop the tab strip entirely and
                // render its single page headerless.
                WheelTabs.Tag = oldWheel ? "headerless" : null;

                EnsureVisibleTabSelected();
                UpdateInputsLiveTimer();

                if (newWheel)
                {
                    SetComboSafe(WheelTelemetryModeCombo, _data!.WheelTelemetryMode);
                    SetComboSafe(WheelIdleEffectCombo, _data.WheelTelemetryIdleEffect);
                    SetComboSafe(WheelButtonIdleEffectCombo, _data.WheelButtonsIdleEffect);
                    SetComboSafe(WheelKnobIdleEffectCombo, _data.WheelKnobIdleEffect);
                    SetComboSafe(WheelKnobLedModeCombo, _data.WheelKnobLedMode);
                    SetComboSafe(WheelButtonLedModeCombo, _data.WheelButtonsLedMode);
                    if (WiKnobDefaultTelemetryToggle != null
                        && (WiKnobDefaultTelemetryToggle.IsChecked == true) != _data.WheelKnobDefaultDuringTelemetry)
                        WiKnobDefaultTelemetryToggle.IsChecked = _data.WheelKnobDefaultDuringTelemetry;
                    if (WiKnobStaticTimeoutSlider != null)
                    {
                        int staticMs = _data.WheelKnobStaticTimeoutMs;
                        if (staticMs < 0) staticMs = 0;
                        WiKnobStaticTimeoutSlider.Value = System.Math.Max(WiKnobStaticTimeoutSlider.Minimum,
                            System.Math.Min(WiKnobStaticTimeoutSlider.Maximum, staticMs));
                        if (WiKnobStaticTimeoutValue != null)
                            WiKnobStaticTimeoutValue.Text = staticMs == 0 ? Strings.Option_Off : $"{staticMs} ms";
                    }

                    // Idle-effect speed sliders. Read from _data (mirrored from
                    // the overlay by ApplyWheelToHardware on detection, and
                    // updated live by UI handlers).
                    int rpmSpeed = _data.WheelTelemetryIdleSpeedMs;
                    if (rpmSpeed < 0) rpmSpeed = 1000;
                    WheelIdleSpeedSlider.Value = System.Math.Max(WheelIdleSpeedSlider.Minimum, System.Math.Min(WheelIdleSpeedSlider.Maximum, rpmSpeed));
                    WheelIdleSpeedValue.Text = $"{rpmSpeed} ms";
                    int btnSpeed = _data.WheelButtonsIdleSpeedMs;
                    if (btnSpeed < 0) btnSpeed = 1000;
                    WheelButtonIdleSpeedSlider.Value = System.Math.Max(WheelButtonIdleSpeedSlider.Minimum, System.Math.Min(WheelButtonIdleSpeedSlider.Maximum, btnSpeed));
                    WheelButtonIdleSpeedValue.Text = $"{btnSpeed} ms";
                    int knbSpeed = _data.WheelKnobIdleSpeedMs;
                    if (knbSpeed < 0) knbSpeed = 1000;
                    WheelKnobIdleSpeedSlider.Value = System.Math.Max(WheelKnobIdleSpeedSlider.Minimum, System.Math.Min(WheelKnobIdleSpeedSlider.Maximum, knbSpeed));
                    WheelKnobIdleSpeedValue.Text = $"{knbSpeed} ms";
                    RefreshKnobBreathSwatches();
                    UpdateIdleSpeedRowVisibility();

                    // Sleep-light tab — drive the UI from the persisted per-page
                    // bundle (the user's saved choice), NOT from _data which
                    // mirrors the wheel's transient current state. The wheel
                    // returns wheel-idle-timeout=0 when sleep mode is Off,
                    // which doesn't map to any dropdown option → the dropdown
                    // would render empty and look like the value was wiped.
                    var sleepBundle = _plugin!.ActiveWheelSleep;
                    int sleepMode = System.Math.Min(sleepBundle?.Mode ?? _data.WheelIdleMode, 1);
                    int sleepTimeoutMin = sleepBundle?.TimeoutMin > 0
                        ? sleepBundle.TimeoutMin
                        : _data.WheelIdleTimeout;
                    int sleepSpeed = sleepBundle?.SpeedMs > 0
                        ? sleepBundle.SpeedMs
                        : (_data.WheelIdleSpeed > 0 ? _data.WheelIdleSpeed : 1000);
                    SetComboSafe(WheelSleepModeCombo, sleepMode);
                    SelectSleepTimeoutByMinutes(sleepTimeoutMin);
                    WheelSleepSpeedSlider.Value = System.Math.Max(WheelSleepSpeedSlider.Minimum, System.Math.Min(WheelSleepSpeedSlider.Maximum, sleepSpeed));
                    WheelSleepSpeedValue.Text = $"{sleepSpeed} ms";
                    UpdateSleepSpeedRowVisibility();
                    WheelSleepColorSwatch.Background = GetCachedBrush(_data.WheelIdleColor[0], _data.WheelIdleColor[1], _data.WheelIdleColor[2]);

                    // Show/hide flag and button LED sections based on wheel model
                    var modelInfo = _plugin!.WheelModelInfo;

                    WheelFlagSection.Visibility = (modelInfo?.HasFlagLeds ?? false)
                        ? Visibility.Visible : Visibility.Collapsed;

                    for (int i = 0; i < MozaData.WheelButtonMax; i++)
                    {
                        var vis = (modelInfo?.IsButtonActive(i) ?? true) ? Visibility.Visible : Visibility.Collapsed;
                        if (_wheelButtonSlotContainers[i] != null)
                            _wheelButtonSlotContainers[i].Visibility = vis;
                        else if (_wheelButtonColorSwatches[i] != null)
                            _wheelButtonColorSwatches[i].Visibility = vis;
                    }

                    int rpmCount = modelInfo?.RpmLedCount ?? 10;
                    for (int i = 0; i < WheelRpmSwatchMax; i++)
                    {
                        var vis = i < rpmCount ? Visibility.Visible : Visibility.Collapsed;
                        if (_wheelRpmColorSwatches[i] != null) _wheelRpmColorSwatches[i].Visibility = vis;
                        if (_wheelRpmIndexLabels[i] != null) _wheelRpmIndexLabels[i].Visibility = vis;
                    }

                    // Render LED swatches from the per-game overlay (the user's
                    // saved choice) when available, falling back to _data
                    // (wheel's transient current state) only when nothing has
                    // been saved. Otherwise the wheel's responses for slot N
                    // can mask the user's saved color — observed on the first
                    // RPM swatch where the wheel reports a stale value and the
                    // UI shows it instead of the just-saved user pick.
                    var wheelOv = _plugin.ActiveWheelLedProfile;
                    var rpmOverlay = MergeOverlayIntoData(wheelOv?.WheelRpmColors, _data.WheelRpmColors);
                    var flagOverlay = MergeOverlayIntoData(wheelOv?.WheelFlagColors, _data.WheelFlagColors);
                    var buttonOverlay = MergeOverlayIntoData(wheelOv?.WheelButtonColors, _data.WheelButtonColors);
                    UpdateSwatches(_wheelFlagColorSwatches, flagOverlay, 6);
                    UpdateSwatches(_wheelButtonColorSwatches, buttonOverlay, MozaData.WheelButtonMax);
                    for (int i = 0; i < MozaData.WheelButtonMax; i++)
                    {
                        var cb = _wheelButtonDefaultTelemetryChecks[i];
                        if (cb == null) continue;
                        bool want = _data.WheelButtonDefaultDuringTelemetry[i];
                        if ((cb.IsChecked == true) != want) cb.IsChecked = want;
                    }
                    UpdateSwatches(_wheelRpmColorSwatches, rpmOverlay, rpmCount);

                    int knobCount = modelInfo?.KnobCount ?? 0;
                    bool hasEncoders = HasKnobEncoders();
                    // WheelKnobSection holds the two knob-LED cards (LED mode +
                    // telemetry restore) — knob-LED capability only. The settings
                    // card below carries both subsections and shows for either.
                    var knobVis = knobCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                    WheelKnobSection.Visibility = knobVis;
                    WiKnobSettingsCard.Visibility = (knobCount > 0 || hasEncoders)
                        ? Visibility.Visible : Visibility.Collapsed;
                    WiKnobSignalModeSection.Visibility = hasEncoders ? Visibility.Visible : Visibility.Collapsed;
                    WiKnobColoursSection.Visibility = knobVis;

                    // Knob palettes render saved-first like the RPM/button swatches
                    // above: the saved (sparse) arrays win and _data fills the unset
                    // slots with the wheel's own values.
                    var knobActive = MergeOverlayIntoData(
                        wheelOv?.WheelKnobPrimaryColors, _data.WheelKnobPrimaryColors);
                    var knobRing = MergeOverlayIntoData(
                        wheelOv?.WheelKnobRingColors, _data.KnobRingColors);
                    RefreshKnobRingViz(knobActive, knobRing, knobCount, modelInfo?.KnobRingLeds);
                }

                if (oldWheel)
                {
                    SetComboSafe(EsRpmIndicatorCombo, (int)IndicatorMode.FromEsStored(_data!.WheelRpmIndicatorMode));
                }
            }

            // Phase 6: refresh Inputs sub-tab + Knobs sub-tab signal-mode rows
            // directly from _data. No dependency on the (now hidden) plugin-pane
            // WheelTab controls — handlers in MozaWheelSettingsControl.Inputs.cs
            // own the persistence path.
            RefreshInputsAndKnobsSignalMode(newWheel, oldWheel);
        }

        // Pick the first visible tab whenever the current selection has been
        // collapsed (e.g. user was on Dashboard, then unplugs the wheel and
        // reconnects an ES wheel which only exposes RPM).
        private void EnsureVisibleTabSelected()
        {
            var selected = WheelTabs.SelectedItem as TabItem;
            if (selected != null && selected.Visibility == Visibility.Visible)
                return;

            foreach (var item in WheelTabs.Items)
            {
                if (item is TabItem ti && ti.Visibility == Visibility.Visible)
                {
                    WheelTabs.SelectedItem = ti;
                    return;
                }
            }

            // No visible tabs (no wheel detected) — clear selection so a stale
            // header doesn't stay highlighted.
            WheelTabs.SelectedIndex = -1;
        }

        // Cache SolidColorBrush instances keyed by packed RGB. The 500ms refresh
        // timer touches ~30 swatches per tick — without the cache that's 60
        // SolidColorBrush allocations/sec doing nothing useful since most colors
        // don't change between ticks.
        // s_brushCache moved to Ui/WheelUiHelpers.

        // SetComboSafe, Clamp moved to UI/UiHelpers.

        // ===== New wheel handlers =====

        private void WheelTelemetryModeCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            int val = WheelTelemetryModeCombo.SelectedIndex;
            _data!.WheelTelemetryMode = val;
            _plugin.UpdateWheelLed(WheelLedGroup.Rpm, o => o.WheelTelemetryMode = val);
            _plugin.HardwareApplier.WriteIfWheelDetected("wheel-telemetry-mode", val);
            // Transition to Static: re-push stored palette so EEPROM picks up
            // edits the user made while the group was in SimHub mode (writes
            // were suppressed by the per-group gate in HardwareApplier).
            if (val == 2) _plugin.HardwareApplier.RepushStaticPalette(LedKind.Rpm);
            _plugin.SaveSettings();
        }

        // Idle-effect handlers commit to the per-wheel-page idle bundle on
        // AzomPluginSettings.WheelIdleByPageGuid (schema v9). Idle animation
        // is a property of the wheel, not the game — same reasoning as the
        // sleep-light bundle below.
        private void WheelIdleEffectCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            int val = WheelIdleEffectCombo.SelectedIndex;
            if (val < 0) return;
            _data!.WheelTelemetryIdleEffect = val;
            var idle = _plugin.GetOrCreateActiveWheelIdle();
            if (idle != null) idle.TelemetryEffect = val;
            _plugin.HardwareApplier.WriteIfWheelDetected("wheel-telemetry-idle-effect", val);
            UpdateIdleSpeedRowVisibility();
            _plugin.SaveSettings();
        }

        private void WheelButtonIdleEffectCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            int val = WheelButtonIdleEffectCombo.SelectedIndex;
            if (val < 0) return;
            _data!.WheelButtonsIdleEffect = val;
            var idle = _plugin.GetOrCreateActiveWheelIdle();
            if (idle != null) idle.ButtonsEffect = val;
            _plugin.HardwareApplier.WriteIfWheelDetected("wheel-buttons-idle-effect", val);
            UpdateIdleSpeedRowVisibility();
            _plugin.SaveSettings();
        }

        private void WheelKnobIdleEffectCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            int val = WheelKnobIdleEffectCombo.SelectedIndex;
            if (val < 0) return;
            _data!.WheelKnobIdleEffect = val;
            var idle = _plugin.GetOrCreateActiveWheelIdle();
            if (idle != null) idle.KnobEffect = val;
            _plugin.HardwareApplier.WriteIfWheelDetected("wheel-knob-idle-effect", val);
            UpdateIdleSpeedRowVisibility();
            _plugin.SaveSettings();
        }

        // Per-effect idle speed (cmd 0x1E [group] [effect_id] [BE u16 ms]).
        // The slider value is paired with the currently-selected idle effect at
        // write time; the wire payload is `[effect_id, ms_msb, ms_lsb]`. Stored
        // in the per-wheel-page idle bundle alongside the effect IDs.
        private void WheelIdleSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents || _plugin == null) return;
            int ms = (int)System.Math.Round(e.NewValue);
            WheelIdleSpeedValue.Text = $"{ms} ms";
            _data!.WheelTelemetryIdleSpeedMs = ms;
            var idle = _plugin.GetOrCreateActiveWheelIdle();
            if (idle != null) idle.TelemetrySpeedMs = ms;
            int effect = _data.WheelTelemetryIdleEffect;
            if (effect >= 2)
                _plugin.HardwareApplier.WriteArrayIfWheelDetected("wheel-telemetry-idle-interval", BuildIdleSpeedPayload(effect, ms));
            _plugin.SaveSettings();
        }

        private void WheelButtonIdleSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents || _plugin == null) return;
            int ms = (int)System.Math.Round(e.NewValue);
            WheelButtonIdleSpeedValue.Text = $"{ms} ms";
            _data!.WheelButtonsIdleSpeedMs = ms;
            var idle = _plugin.GetOrCreateActiveWheelIdle();
            if (idle != null) idle.ButtonsSpeedMs = ms;
            int effect = _data.WheelButtonsIdleEffect;
            if (effect >= 2)
                _plugin.HardwareApplier.WriteArrayIfWheelDetected("wheel-buttons-idle-interval", BuildIdleSpeedPayload(effect, ms));
            _plugin.SaveSettings();
        }

        private void WheelKnobIdleSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents || _plugin == null) return;
            int ms = (int)System.Math.Round(e.NewValue);
            WheelKnobIdleSpeedValue.Text = $"{ms} ms";
            _data!.WheelKnobIdleSpeedMs = ms;
            var idle = _plugin.GetOrCreateActiveWheelIdle();
            if (idle != null) idle.KnobSpeedMs = ms;
            int effect = _data.WheelKnobIdleEffect;
            if (effect >= 2)
                _plugin.HardwareApplier.WriteArrayIfWheelDetected("wheel-knob-idle-interval", BuildIdleSpeedPayload(effect, ms));
            _plugin.SaveSettings();
        }

        private void WheelKnobLedModeCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            int val = WheelKnobLedModeCombo.SelectedIndex;
            if (val < 0) return;
            _data!.WheelKnobLedMode = val;
            _plugin.UpdateWheelLed(WheelLedGroup.Knobs, o => o.WheelKnobLedMode = val);
            _plugin.HardwareApplier.WriteIfWheelDetected("wheel-knob-led-mode", val);
            if (val == 2) _plugin.HardwareApplier.RepushStaticPalette(LedKind.Knob);
            _plugin.SaveSettings();
        }

        // Single wheel-wide "default during telemetry" toggle for the knob ring LEDs:
        // when the live pipeline drives the knobs fully off, release telemetry ownership
        // so the wheel reverts to its stored knob colours (see the knob block in
        // MozaLedDeviceManager.Display + _data.WheelKnobDefaultDuringTelemetry).
        private void WiKnobDefaultTelemetryToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || _plugin == null || _data == null) return;
            bool on = WiKnobDefaultTelemetryToggle.IsChecked == true;
            _data.WheelKnobDefaultDuringTelemetry = on;
            _plugin.UpdateWheelLed(WheelLedGroup.Knobs, o => o.WheelKnobDefaultDuringTelemetry = on);
            _plugin.SaveSettings();
        }

        // Max time the live knob colour may be held unchanged before telemetry
        // ownership is released (knob reverts to native per-position colours).
        // 0 ms = off. Independent of the restore-when-off toggle above.
        private void WiKnobStaticTimeoutSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents || _plugin == null || _data == null) return;
            int ms = (int)System.Math.Round(e.NewValue);
            WiKnobStaticTimeoutValue.Text = ms == 0 ? Strings.Option_Off : $"{ms} ms";
            _data.WheelKnobStaticTimeoutMs = ms;
            _plugin.UpdateWheelLed(WheelLedGroup.Knobs, o => o.WheelKnobStaticTimeoutMs = ms);
            _plugin.SaveSettings();
        }

        private void WheelButtonLedModeCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            int val = WheelButtonLedModeCombo.SelectedIndex;
            if (val < 0) return;
            _data!.WheelButtonsLedMode = val;
            _plugin.UpdateWheelLed(WheelLedGroup.Buttons, o => o.WheelButtonsLedMode = val);
            _plugin.HardwareApplier.WriteIfWheelDetected("wheel-buttons-led-mode", val);
            if (val == 2) _plugin.HardwareApplier.RepushStaticPalette(LedKind.Button);
            _plugin.SaveSettings();
        }

        // Sleep-light tab handlers. Sleep settings are per-wheel-page (shared
        // across all profiles) — they're a firmware preference, not a per-game
        // decision. UI mutates the dict entry directly via GetOrCreateActiveWheelSleep().
        private void WheelSleepModeCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            int val = WheelSleepModeCombo.SelectedIndex;
            if (val < 0) return;
            _data!.WheelIdleMode = val;
            var sleep = _plugin.GetOrCreateActiveWheelSleep();
            if (sleep != null) sleep.Mode = val;
            _plugin.HardwareApplier.WriteIfWheelDetected("wheel-idle-mode", val);
            UpdateSleepSpeedRowVisibility();
            _plugin.SaveSettings();
        }

        private void WheelSleepTimeoutCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            var item = WheelSleepTimeoutCombo.SelectedItem as ComboBoxItem;
            if (item?.Tag == null) return;
            if (!int.TryParse(item.Tag.ToString(), out int minutes)) return;
            _data!.WheelIdleTimeout = minutes;
            // RefreshWheel only reveals the Sleep tab once IsWheelPageReady is
            // true, so GetOrCreateActiveWheelSleep is guaranteed to return a
            // valid bundle here (page guid is resolvable).
            var sleep = _plugin.GetOrCreateActiveWheelSleep();
            int prev = sleep?.TimeoutMin ?? -2;
            if (sleep != null) sleep.TimeoutMin = minutes;
            MozaLog.Info($"[AZOM] SLEEP-USER: bundle.TimeoutMin {prev} -> {minutes} (from dropdown handler, sleep={(sleep==null?"null":"ok")})");
            _plugin.HardwareApplier.WriteIfWheelDetected("wheel-idle-timeout", minutes);
            _plugin.SaveSettings();
        }

        private void WheelSleepSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents || _plugin == null) return;
            int ms = (int)System.Math.Round(e.NewValue);
            WheelSleepSpeedValue.Text = $"{ms} ms";
            _data!.WheelIdleSpeed = ms;
            var sleep = _plugin.GetOrCreateActiveWheelSleep();
            if (sleep != null) sleep.SpeedMs = ms;
            int mode = WheelSleepModeCombo.SelectedIndex;
            if (mode >= 1)
                _plugin.HardwareApplier.WriteArrayIfWheelDetected("wheel-idle-speed", BuildIdleSpeedPayload(mode, ms));
            _plugin.SaveSettings();
        }

        private void WheelSleepColorSwatch_Click(object sender, MouseButtonEventArgs e)
        {
            if (_suppressEvents || _plugin == null || _data == null) return;
            byte cR = _data.WheelIdleColor[0];
            byte cG = _data.WheelIdleColor[1];
            byte cB = _data.WheelIdleColor[2];
            var dialog = new ColorPickerDialog(cR, cG, cB);
            dialog.Owner = Window.GetWindow(this);
            if (dialog.ShowDialog() != true) return;
            byte r = dialog.SelectedR, g = dialog.SelectedG, b = dialog.SelectedB;
            _data.WheelIdleColor[0] = r;
            _data.WheelIdleColor[1] = g;
            _data.WheelIdleColor[2] = b;
            WheelSleepColorSwatch.Background = GetCachedBrush(r, g, b);
            int packed = (r << 16) | (g << 8) | b;
            var sleep = _plugin.GetOrCreateActiveWheelSleep();
            if (sleep != null) sleep.Color = new[] { packed };
            _plugin.HardwareApplier.WriteColorIfWheelDetected("wheel-idle-color", r, g, b);
            _plugin.SaveSettings();
        }

        // Visibility helpers — speed sliders only show when an animated effect is
        // selected (idx >= 2 means not Off/Constant).
        private void UpdateIdleSpeedRowVisibility()
        {
            if (_data == null) return;
            WheelIdleSpeedRow.Visibility = _data.WheelTelemetryIdleEffect >= 2
                ? Visibility.Visible : Visibility.Collapsed;
            WheelButtonIdleSpeedRow.Visibility = _data.WheelButtonsIdleEffect >= 2
                ? Visibility.Visible : Visibility.Collapsed;
            WheelKnobIdleSpeedRow.Visibility = _data.WheelKnobIdleEffect >= 2
                ? Visibility.Visible : Visibility.Collapsed;
            WheelKnobBreathColorRow.Visibility = _data.WheelKnobIdleEffect == 2
                                                 && WheelKnobBreathSwatches.Children.Count > 0
                ? Visibility.Visible : Visibility.Collapsed;
        }

        // One swatch per LED-ring knob on wheels with idle effects; rebuilt only
        // when the knob count changes.
        private void RefreshKnobBreathSwatches()
        {
            if (_data == null) return;
            var info = _plugin?.WheelModelInfo;
            int n = info != null && info.HasSleepLight
                ? System.Math.Min(info.KnobCount, MozaData.WheelKnobMax) : 0;
            var panel = WheelKnobBreathSwatches;
            if (panel.Children.Count != n)
            {
                panel.Children.Clear();
                var border = (Brush)(TryFindResource("BorderBrightBrush") ?? Brushes.Gray);
                for (int i = 0; i < n; i++)
                {
                    var sw = new Border
                    {
                        Width = 36, Height = 36, CornerRadius = new CornerRadius(18),
                        BorderBrush = border, BorderThickness = new Thickness(1),
                        Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand, Tag = i,
                    };
                    sw.MouseLeftButtonUp += KnobBreathSwatch_Click;
                    panel.Children.Add(sw);
                }
            }
            for (int i = 0; i < n; i++)
            {
                var c = _data.WheelKnobBreathColors[i];
                ((Border)panel.Children[i]).Background = GetCachedBrush(c[0], c[1], c[2]);
            }
        }

        private void KnobBreathSwatch_Click(object sender, MouseButtonEventArgs e)
        {
            if (_suppressEvents || _plugin == null || _data == null) return;
            if (!(sender is Border sw) || !(sw.Tag is int knob)) return;
            if (knob < 0 || knob >= MozaData.WheelKnobMax) return;
            var cur = _data.WheelKnobBreathColors[knob];
            var dialog = new ColorPickerDialog(cur[0], cur[1], cur[2]);
            dialog.Owner = Window.GetWindow(this);
            if (dialog.ShowDialog() != true) return;
            byte r = dialog.SelectedR, g = dialog.SelectedG, b = dialog.SelectedB;
            cur[0] = r;
            cur[1] = g;
            cur[2] = b;
            sw.Background = GetCachedBrush(r, g, b);
            _plugin.GetOrCreateActiveWheelIdle()?.SetKnobBreathColor(knob, (r << 16) | (g << 8) | b);
            _plugin.HardwareApplier.WriteColorIfWheelDetected($"wheel-knob-breath-color{knob + 1}", r, g, b);
            _plugin.SaveSettings();
        }

        private void UpdateSleepSpeedRowVisibility()
        {
            if (_data == null) return;
            WheelSleepSpeedRow.Visibility = WheelSleepModeCombo.SelectedIndex >= 1
                ? Visibility.Visible : Visibility.Collapsed;
        }

        // ===== ES Wheel handlers =====

        private void EsRpmIndicatorCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _plugin == null) return;
            int display = EsRpmIndicatorCombo.SelectedIndex;
            if (display < 0 || display > 2) return;
            int stored = IndicatorMode.ToEsStored((IndicatorDisplayMode)display);
            // ES wheel uses +1 expression: stored 0 -> raw 1, stored 1 -> raw 2, etc.
            int raw = stored + 1;
            _data!.WheelRpmIndicatorMode = stored;
            _plugin.UpdateActiveWheelProfile(o => o.WheelRpmIndicatorMode = stored);
            _plugin.HardwareApplier.WriteIfWheelDetected("wheel-rpm-indicator-mode", raw);
            _plugin.SaveSettings();
        }

        private void SelectSleepTimeoutByMinutes(int minutes)
        {
            for (int i = 0; i < WheelSleepTimeoutCombo.Items.Count; i++)
            {
                if (WheelSleepTimeoutCombo.Items[i] is ComboBoxItem cbi
                    && cbi.Tag is string tag
                    && int.TryParse(tag, out int m)
                    && m == minutes)
                {
                    WheelSleepTimeoutCombo.SelectedIndex = i;
                    return;
                }
            }
            WheelSleepTimeoutCombo.SelectedIndex = -1;
        }

    }
}
