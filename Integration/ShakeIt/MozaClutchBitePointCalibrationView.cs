using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Azom.Devices.MBooster;
using Azom.Resources;
using Azom.UI;
using SimHub.Plugins.Styles;
using SimHub.Plugins.UI;

namespace Azom.Integration
{
    /// <summary>A ShakeIt effect that works from the clutch bite point.</summary>
    internal interface IClutchBitePointSettings
    {
        /// <summary>Use the current game's calibrated bite point when one exists.</summary>
        bool UseCalibratedBitePoint { get; set; }

        /// <summary>Manual bite point, clutch position 0..100.</summary>
        int TriggerLevelPct { get; set; }
    }

    /// <summary>Titled sub-sections for the ShakeIt clutch effect editors, as SimHub's own output editors use.</summary>
    internal static class EditorSections
    {
        public static SHSubSection Section(string title, params UIElement[] children)
        {
            var panel = new StackPanel();
            foreach (var child in children) panel.Children.Add(child);
            return new SHSubSection { Title = title, Content = panel };
        }

        /// <summary>A labelled combo box; <paramref name="changed"/> gets the picked index.</summary>
        public static FrameworkElement Picker(string label, int selected, Action<int> changed, params string[] options)
        {
            var combo = new ComboBox { MinWidth = 160, Margin = new Thickness(8, 0, 0, 0) };
            foreach (var option in options) combo.Items.Add(option);
            combo.SelectedIndex = selected;
            combo.SelectionChanged += (s, e) =>
            {
                if (combo.SelectedIndex >= 0) changed(combo.SelectedIndex);
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(combo);
            return row;
        }
    }

    /// <summary>
    /// Clutch and Bite Point sections (clutch source, calibration status, Calibrated/Manual
    /// picker and Trigger Input Level) for the ShakeIt clutch effect editors — the same plugin state the
    /// mBooster tab's Pedal Feel card shows (Plugin/AzomPlugin.MBoosterBitePoint.cs). The source picker is
    /// locked to the mBooster pedal while the plugin tab drives an mBooster clutch. Trigger Input
    /// Level shows the Pedal Feel's Manual bite point while set, or the calibrated value while
    /// it is in use, both read-only, else the effect's editable fallback. Polls while on screen.
    /// </summary>
    internal sealed class MozaClutchBitePointCalibrationView : UserControl
    {
        private readonly Model _model = new Model();
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        private readonly TextBlock _status = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        private readonly MozaControls.BitePointCalIndicator _indicator = new MozaControls.BitePointCalIndicator();
        // An mBooster clutch only.
        private readonly Button _calibrate = new Button
        {
            Padding = new Thickness(10, 2, 10, 2),
            Margin = new Thickness(8, 0, 0, 0),
        };
        private readonly Button _reset = new Button
        {
            Content = Strings.Button_ResetCalibration,
            Padding = new Thickness(10, 2, 10, 2),
            Margin = new Thickness(8, 0, 0, 0),
        };
        private readonly ComboBox _source = new ComboBox { MinWidth = 140, Margin = new Thickness(8, 0, 0, 0) };
        private readonly Button _sourceFormula = new Button
        {
            Content = "𝑓(𝑥)",
            ToolTip = Strings.Tooltip_EditFormula,
            Padding = new Thickness(6, 0, 6, 0),
            Margin = new Thickness(6, 0, 0, 0),
        };
        private readonly TextBlock _sourceValue = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        private readonly HidAxisPicker _hidPicker = new HidAxisPicker { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 4) };
        private readonly TextBlock _sourceFormulaText = new TextBlock
        {
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 4),
            Opacity = 0.7,
        };
        private readonly ComboBox _useCalibrated = new ComboBox { MinWidth = 140, Margin = new Thickness(8, 0, 0, 0) };
        private readonly StackPanel _useCalibratedRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        private readonly TitledSlider _trigger;
        private readonly UIElement _bitePointSection;
        private readonly IClutchBitePointSettings _effect;
        private bool _refreshing;

        public MozaClutchBitePointCalibrationView(IClutchBitePointSettings effect)
        {
            _effect = effect;
            var header = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_indicator, 1);
            Grid.SetColumn(_calibrate, 2);
            Grid.SetColumn(_reset, 3);
            header.Children.Add(_status);
            header.Children.Add(_indicator);
            header.Children.Add(_calibrate);
            header.Children.Add(_reset);

            _useCalibrated.Items.Add(Strings.Option_BitePointCalibrated);
            _useCalibrated.Items.Add(Strings.Option_BitePointManual);
            _useCalibratedRow.Children.Add(new TextBlock { Text = Strings.SliderLabel_Mode, VerticalAlignment = VerticalAlignment.Center });
            _useCalibratedRow.Children.Add(_useCalibrated);

            _trigger = new TitledSlider
            {
                Title = Strings.SliderLabel_TriggerLevel,
                Minimum = MBoosterUiConstants.BitePointTriggerMinPct,
                Maximum = MBoosterUiConstants.BitePointTriggerMaxPct,
                TickFrequency = 1,
                IsSnapToTickEnabled = true,
                DataContext = _model,
            };
            _trigger.SetBinding(TitledSlider.ValueProperty, new Binding(nameof(Model.Pct)) { Mode = BindingMode.TwoWay });

            _source.Items.Add(Strings.Option_ClutchSourceMBooster);
            _source.Items.Add(Strings.Motion_Source_GameTelemetry);
            _source.Items.Add(Strings.SliderLabel_Formula);
            _source.Items.Add(Strings.Option_ClutchSourceHid);
            var sourceRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            sourceRow.Children.Add(new TextBlock { Text = Strings.Label_ClutchSource, VerticalAlignment = VerticalAlignment.Center });
            sourceRow.Children.Add(_source);
            sourceRow.Children.Add(_sourceFormula);
            sourceRow.Children.Add(_sourceValue);

            var root = new StackPanel();
            root.Children.Add(EditorSections.Section(Strings.Section_ShakeItClutch,
                sourceRow, _sourceFormulaText, _hidPicker));
            _bitePointSection = EditorSections.Section(Strings.Section_BitePoint,
                header, _useCalibratedRow, _trigger);
            root.Children.Add(_bitePointSection);
            Content = root;

            _calibrate.Click += (s, e) =>
            {
                AzomPlugin.Instance?.ToggleClutchCalibration();
                Refresh();
            };
            _reset.Click += (s, e) =>
            {
                AzomPlugin.Instance?.ResetClutchBitePoint();
                Refresh();
            };
            _source.SelectionChanged += (s, e) =>
            {
                var plugin = AzomPlugin.Instance;
                if (plugin == null || _refreshing || _source.SelectedIndex < 0) return;
                plugin.ChosenBitePointSource = (MBoosterBitePointSource)_source.SelectedIndex;
                Refresh();
                if (plugin.BitePointSource == MBoosterBitePointSource.Formula && plugin.BitePointSourceFormula.Length == 0)
                    EditFormula();
            };
            _sourceFormula.Click += (s, e) => EditFormula();
            _useCalibrated.SelectionChanged += (s, e) =>
            {
                if (_refreshing || _useCalibrated.SelectedIndex < 0) return;
                _effect.UseCalibratedBitePoint = _useCalibrated.SelectedIndex == 0;
                Refresh();
            };
            _model.PctEdited += pct =>
            {
                var plugin = AzomPlugin.Instance;
                if (plugin == null || _refreshing) return;
                if (!UsesCalibration(plugin, plugin.ClutchBitePointInfo()) && double.IsNaN(plugin.ClutchBiteManualPct))
                    _effect.TriggerLevelPct = pct;
            };

            _timer.Tick += (s, e) => Refresh();
            Loaded += (s, e) => { Refresh(); _timer.Start(); };
            Unloaded += (s, e) => _timer.Stop();
        }

        /// <summary>Show the Bite Point section; the Clutch section always shows.</summary>
        public bool ShowsBitePoint
        {
            set => _bitePointSection.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void EditFormula()
        {
            var plugin = AzomPlugin.Instance;
            if (plugin == null) return;
            string? formula = await FormulaEditing.EditAsync(this, plugin.ChannelFormulaEngine,
                plugin.BitePointSourceFormula, Strings.Label_ClutchSource);
            if (formula == null) return;
            plugin.BitePointSourceFormula = formula;
            Refresh();
        }

        // Trigger Input Level shows the calibration while the effect is using it.
        private bool UsesCalibration(AzomPlugin plugin, in AzomPlugin.BitePointInfo info) =>
            _effect.UseCalibratedBitePoint && info.IsCalibrated && !string.IsNullOrEmpty(plugin.CurrentGameName);

        private void Refresh()
        {
            var plugin = AzomPlugin.Instance;
            if (plugin == null) return;
            var info = plugin.ClutchBitePointInfo();
            _refreshing = true;
            try
            {
                var source = plugin.BitePointSource;
                _source.SelectedIndex = (int)source;
                _source.IsEnabled = !plugin.BitePointSourceIsMBoosterClutch;
                bool formula = source == MBoosterBitePointSource.Formula;
                _sourceFormula.Visibility = formula ? Visibility.Visible : Visibility.Collapsed;
                string formulaText = plugin.BitePointSourceFormula;
                _sourceFormulaText.Text = formulaText;
                _sourceFormulaText.Visibility = formula && formulaText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                _hidPicker.Visibility = source == MBoosterBitePointSource.HidAxis ? Visibility.Visible : Visibility.Collapsed;
                _sourceValue.Text = plugin.TryGetBitePointClutchPosition(out double clutch01)
                    ? Math.Round(clutch01 * 100) + "%" : "—";

                _status.Text = AzomPlugin.BitePointValueText(info);
                _indicator.Show(info, plugin.BitePointCalibrationState, plugin.BitePointLastLaunch);
                _calibrate.Content = AzomPlugin.ClutchCalibrationButtonText(plugin.ClutchCalibrationOn);
                _calibrate.Visibility = plugin.ClutchCalibratesOnDemand ? Visibility.Visible : Visibility.Collapsed;
                _reset.IsEnabled = info.IsCalibrated && !info.Inherited;
                _useCalibratedRow.Visibility = info.IsCalibrated ? Visibility.Visible : Visibility.Collapsed;
                _useCalibrated.SelectedIndex = _effect.UseCalibratedBitePoint ? 0 : 1;
                // The Pedal Feel's Manual bite point overrides both.
                double manual = plugin.ClutchBiteManualPct;
                bool showsManual = !double.IsNaN(manual);
                _useCalibrated.IsEnabled = !showsManual;
                bool showsCalibration = UsesCalibration(plugin, info);
                // The calibrated value is read-only here; Manual makes it editable.
                _trigger.IsEnabled = !showsCalibration && !showsManual;
                if (!_trigger.IsMouseCaptureWithin)
                    _model.Pct = showsManual ? (int)Math.Round(manual, MidpointRounding.AwayFromZero)
                        : showsCalibration ? info.Pct : _effect.TriggerLevelPct;
            }
            finally
            {
                _refreshing = false;
            }
        }

        private sealed class Model : INotifyPropertyChanged
        {
            private int _pct;

            public event PropertyChangedEventHandler? PropertyChanged;
            public event Action<int>? PctEdited;

            public int Pct
            {
                get => _pct;
                set
                {
                    value = Math.Max(0, Math.Min(100, value));
                    if (_pct == value) return;
                    _pct = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Pct)));
                    PctEdited?.Invoke(value);
                }
            }
        }
    }
}
