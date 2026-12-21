using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using GameReaderCommon;
using GameReaderCommon.Enums;
using GameReaderCommon.Feedback;
using Azom.Devices.MBooster;
using Azom.Resources;
using Newtonsoft.Json;
using SimHub.Plugins.DataPlugins.ShakeItV3.Calibration;
using SimHub.Plugins.DataPlugins.ShakeItV3.Effects;
using SimHub.Plugins.DataPlugins.ShakeItV3.EffectsContainers;
using SimHub.Plugins.DataPlugins.ShakeItV3.EffectsContainers.Attributes;
using SimHub.Plugins.DataPlugins.ShakeItV3.Filters;
using SimHub.Plugins.DataPlugins.ShakeItV3.Outputs.Audio;
using SimHub.Plugins.UI;

namespace Azom.Integration
{
    /// <summary>
    /// ShakeIt port of the mBooster tab's Bite Point
    /// (<c>MBoosterEffectWorker.UpdateBitePointRequest</c>): same trigger, waveform,
    /// tone and 20 ms phase steps. The effect gain is Intensity; the mBooster worker
    /// scales gain by the same 0.10 ceiling. The tone is Frequency, or with Engine
    /// RPM a fraction of the engine's revolutions per second (SimHub's tone
    /// renderer plays a CustomEffect's TargetFrequency). Also offered to bass shakers and plain
    /// motors (OutputMode.Any).
    ///
    /// Effects saved when the tone was the stock SingleToneOutput's are converted
    /// in <see cref="SetDefaults"/>, keeping that frequency and the output settings.
    ///
    /// SimHub finds it by assembly scan and saves its type name as
    /// ContainerType — renaming the class orphans saved effects.
    /// </summary>
    [ShakeItContainerMetadata(100, "Clutch Bite Point",
        "Pulses as the clutch passes its bite point",
        "AZOM", OutputMode.Any)]
    public class MozaClutchBitePointContainer : EffectsContainerBase<MozaFiringToneOutput>, IClutchBitePointSettings
    {
        private const int DefaultFrequencyHz = 40;
        private const int DefaultTriggerLevelPct = 50;
        private const int DefaultSmoothnessPct = 100;
        private const int DefaultIntensityPct = 50;

        // A gap this long means ShakeIt stopped evaluating us (profile switch).
        private static readonly long StaleTicks = Stopwatch.Frequency / 2;

        // SimHub data thread only.
        private MBoosterBitePointTrigger _trigger;
        private MBoosterTickPhase _pulse;
        private long _lastEvaluated;

        public MozaClutchBitePointContainer()
        {
            Gain = DefaultIntensityPct;
            Pulse.SetOwner(this);
        }

        /// <summary>Use the current game's calibrated bite point when one exists.</summary>
        public bool UseCalibratedBitePoint { get; set; } = true;

        /// <summary>Fallback bite point, clutch position 0..100; see
        /// MBoosterBitePointTrigger.BitePoint01 for what comes first.</summary>
        public int TriggerLevelPct { get; set; } = DefaultTriggerLevelPct;

        /// <summary>Clutch travel (%) either side of the bite point that triggers the pulse.</summary>
        public int WidthPct { get; set; } = MBoosterUiConstants.BitePointWidthDefaultPct;

        /// <summary>Shortest pulse, ms (see MBoosterBitePointTrigger).</summary>
        public int MinLengthMs { get; set; } = MBoosterUiConstants.BitePointMinLengthDefaultMs;

        /// <summary>Longest pulse, ms (see MBoosterBitePointTrigger).</summary>
        public int MaxLengthMs { get; set; } = MBoosterUiConstants.BitePointMaxLengthDefaultMs;

        /// <summary>Fire ahead of a fast clutch after a touch (see MBoosterBitePointTrigger).</summary>
        public bool Predict { get; set; }

        /// <summary>Ripple depth, 0..100 (see MBoosterEffectSynthesizer.SynthesizeBitePoint).</summary>
        public int SmoothnessPct { get; set; } = DefaultSmoothnessPct;

        /// <summary>
        /// Ripple rate, Hz. Before it existed the ripple played the tone's beat
        /// against 50 Hz; set it to that (MBoosterUiConstants.BitePointLegacyPulseRateHz,
        /// 10 for 40 Hz) for the old output.
        /// </summary>
        public int PulseRateHz { get; set; } = MBoosterUiConstants.BitePointPulseRateDefaultHz;

        /// <summary>Fire passing the bite point pressing, releasing or both.</summary>
        public MBoosterBitePointDirection Direction { get; set; } = MBoosterBitePointDirection.Both;

        public MBoosterBitePointFrequencyMode FrequencyMode { get; set; }

        /// <summary>Engine RPM only: share (%) of the engine's revolutions per second played.</summary>
        public int RpmFractionPct { get; set; } = MBoosterUiConstants.BitePointRpmFractionDefaultPct;

        /// <summary>The tone, Hz; with Engine RPM only while the engine is off.</summary>
        public int FrequencyHz { get; set; } = DefaultFrequencyHz;

        [JsonIgnore]
        public MozaClutchBitePointEffect Pulse { get; } = new MozaClutchBitePointEffect();

        protected override IEnumerable<EffectBase> AvailableEffects
        {
            get { yield return Pulse; }
        }

        // No response curve: the waveform level passes straight through.
        public override FilterBase Filter => null!;

        // Motors: the plugin tab's gate, GameRunning alone (Evaluate applies it).
        // Shakers: ShakeIt's in-game gate, as its own Custom Effect does there.
        [JsonIgnore]
        public override bool IsAllowedOutOfGame => ParentProfile?.OutputMode != OutputMode.Shakers;

        public override void SetAudioDefaults(MozaFiringToneOutput output)
        {
            output.Frequency = DefaultFrequencyHz;
            output.UseHighFrequency = false;
            output.UseWhiteNoise = false;
            output.UsePrehemptiveMode = false;
        }

        // SimHub calls this on every load and replaces an output that isn't exactly
        // MozaFiringToneOutput, so an older SingleToneOutput is converted first.
        public override void SetDefaults(OutputMode mode)
        {
            if (Output != null && Output.GetType() == typeof(SingleToneOutput))
            {
                var old = (SingleToneOutput)Output;
                FrequencyHz = old.Frequency;
                var tone = new MozaFiringToneOutput
                {
                    Frequency = old.Frequency,
                    Delay = old.Delay,
                    DelayEnabled = old.DelayEnabled,
                    UsePrehemptiveMode = old.UsePrehemptiveMode,
                    AssignToChannelGroup = old.AssignToChannelGroup,
                    ChannelGroupName = old.ChannelGroupName,
                    PropertyName = old.PropertyName,
                    ExportProperty = old.ExportProperty,
                    DisableOutput = old.DisableOutput,
                };
                Output = tone;
            }
            base.SetDefaults(mode);
        }

        public override void ProcessEffects(GameData data, CalibratedFeedbackData calibratedFeedback, bool parentEnabled)
        {
            if (!IsEnabled || !parentEnabled) ResetState();
            base.ProcessEffects(data, calibratedFeedback, parentEnabled);
        }

        /// <param name="frequencyHz">Tone to play.</param>
        /// <returns>Waveform level 0..1 for this ShakeIt frame.</returns>
        internal double Evaluate(GameData data, out double frequencyHz)
        {
            frequencyHz = MozaFiringToneOutput.ClampFrequency(
                MBoosterUiConstants.BitePointToneHz(FrequencyMode, FrequencyHz, data.NewData?.Rpms ?? 0, RpmFractionPct));
            long now = Stopwatch.GetTimestamp();
            if (_lastEvaluated != 0 && now - _lastEvaluated > StaleTicks) ResetState();
            _lastEvaluated = now;

            var plugin = AzomPlugin.Instance;
            if (!data.GameRunning || plugin == null || !plugin.TryGetBitePointClutchPosition(out double pos))
            {
                ResetState();
                return 0;
            }

            double bite01 = MBoosterBitePointTrigger.BitePoint01(plugin.ClutchBiteManualPct,
                plugin.CurrentClutchBitePointPct, UseCalibratedBitePoint, TriggerLevelPct);
            int widthPct = Math.Max(MBoosterUiConstants.BitePointWidthMinPct,
                Math.Min(MBoosterUiConstants.BitePointWidthMaxPct, WidthPct));
            int minMs = Math.Max(MBoosterUiConstants.BitePointMinLengthMinMs,
                Math.Min(MBoosterUiConstants.BitePointMinLengthMaxMs, MinLengthMs));
            int maxMs = Math.Max(MBoosterUiConstants.BitePointMaxLengthMinMs,
                Math.Min(MBoosterUiConstants.BitePointMaxLengthMaxMs, MaxLengthMs));
            if (!_trigger.Update(Clamp01(pos), bite01, widthPct / 100.0,
                    minMs / 1000.0, maxMs / 1000.0, Direction, Predict, now))
            {
                _pulse.Reset();
                return 0;
            }

            int rateHz = Math.Max(MBoosterUiConstants.BitePointPulseRateMinHz,
                Math.Min(MBoosterUiConstants.BitePointPulseRateMaxHz, PulseRateHz));
            return MBoosterEffectSynthesizer.SynthesizeBitePoint(1.0, _pulse.Advance(rateHz, now),
                Clamp01(SmoothnessPct / 100.0));
        }

        // ShakeIt stopped evaluating the effect (out of game on shakers).
        internal void OnIdle() => ResetState();

        private void ResetState()
        {
            _trigger.Reset();
            _pulse.Reset();
        }

        protected override UserControl GetEditControl()
        {
            var predict = new CheckBox { Content = Strings.Label_BitePrediction, Margin = new Thickness(0, 0, 0, 6) };
            predict.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(Predict)) { Mode = BindingMode.TwoWay });

            var rpmFraction = Slider(Strings.SliderLabel_RpmFraction, nameof(RpmFractionPct),
                MBoosterUiConstants.BitePointRpmFractionMinPct, MBoosterUiConstants.BitePointRpmFractionMaxPct);
            void ShowForFrequency() => rpmFraction.Visibility =
                FrequencyMode == MBoosterBitePointFrequencyMode.EngineRpm ? Visibility.Visible : Visibility.Collapsed;
            ShowForFrequency();

            var panel = new StackPanel();
            panel.Children.Add(new MozaClutchBitePointCalibrationView(this));
            panel.Children.Add(EditorSections.Section(Strings.Section_ShakeItTrigger,
                EditorSections.Picker(Strings.Label_BiteTriggerOn, (int)Direction, i => Direction = (MBoosterBitePointDirection)i,
                    Strings.Option_BiteTriggerBoth, Strings.Option_BiteTriggerPress, Strings.Option_BiteTriggerRelease),
                Slider(Strings.SliderLabel_BiteWidth, nameof(WidthPct),
                    MBoosterUiConstants.BitePointWidthMinPct, MBoosterUiConstants.BitePointWidthMaxPct),
                predict));
            panel.Children.Add(EditorSections.Section(Strings.Section_ShakeItPulse,
                EditorSections.Picker(Strings.SliderLabel_Frequency, (int)FrequencyMode, i =>
                    {
                        FrequencyMode = (MBoosterBitePointFrequencyMode)i;
                        ShowForFrequency();
                    },
                    Strings.Option_FrequencyFixed, Strings.Option_EngineFrequencyRpm),
                rpmFraction,
                Slider(Strings.SliderLabel_FrequencyHz, nameof(FrequencyHz),
                    MozaFiringToneOutput.FrequencyMinHz, MozaFiringToneOutput.FrequencyMaxHz),
                Slider(Strings.SliderLabel_BiteMinLength, nameof(MinLengthMs),
                    MBoosterUiConstants.BitePointMinLengthMinMs, MBoosterUiConstants.BitePointMinLengthMaxMs, 10),
                Slider(Strings.SliderLabel_BiteMaxLength, nameof(MaxLengthMs),
                    MBoosterUiConstants.BitePointMaxLengthMinMs, MBoosterUiConstants.BitePointMaxLengthMaxMs, 50),
                Slider(Strings.SliderLabel_PulseRateHz, nameof(PulseRateHz),
                    MBoosterUiConstants.BitePointPulseRateMinHz, MBoosterUiConstants.BitePointPulseRateMaxHz),
                Slider(Strings.SliderLabel_Smoothness, nameof(SmoothnessPct), 0, 100)));
            return new UserControl { Content = panel, DataContext = this };
        }

        private static TitledSlider Slider(string title, string path, double min, double max, double step = 1)
        {
            var slider = new TitledSlider
            {
                Title = title,
                Minimum = min,
                Maximum = max,
                TickFrequency = step,
                IsSnapToTickEnabled = true,
            };
            slider.SetBinding(TitledSlider.ValueProperty, new Binding(path) { Mode = BindingMode.TwoWay });
            return slider;
        }

        private static double Clamp01(double v)
        {
            if (double.IsNaN(v) || v < 0) return 0;
            return v > 1 ? 1 : v;
        }
    }

    /// <summary>
    /// The single (mono) effect of <see cref="MozaClutchBitePointContainer"/>. A
    /// CustomEffect only so SimHub's ToneRenderer plays its TargetFrequency; the
    /// formula members are unused.
    /// </summary>
    public sealed class MozaClutchBitePointEffect : CustomEffect
    {
        public MozaClutchBitePointEffect() : base(null!, Strings.Section_ClutchBitePoint, FFBPlacement.All, null!, null!) { }

        // Needs no game data: the trigger is the pedal's own position.
        public override bool GetIsSupportedOnCurrentGame(FeedbackCapabilities caps) => true;

        public override void Idle()
        {
            base.Idle();
            _owner?.OnIdle();
        }

        private MozaClutchBitePointContainer? _owner;

        internal void SetOwner(MozaClutchBitePointContainer owner) => _owner = owner;

        public override double GetEffectValue(GameData data, CalibratedFeedbackData calibratedFeedback, EffectsContainerBase effectsContainer)
        {
            if (!(effectsContainer is MozaClutchBitePointContainer owner))
            {
                TargetFrequency = null;
                return 0;
            }
            double value = owner.Evaluate(data, out double frequencyHz);
            TargetFrequency = frequencyHz;
            return value;
        }
    }
}
