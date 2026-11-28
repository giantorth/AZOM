using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Controls;
using GameReaderCommon;
using GameReaderCommon.Enums;
using GameReaderCommon.Feedback;
using MozaPlugin.Devices.MBooster;
using MozaPlugin.Resources;
using Newtonsoft.Json;
using SimHub.Plugins.DataPlugins.ShakeItV3.Calibration;
using SimHub.Plugins.DataPlugins.ShakeItV3.Effects;
using SimHub.Plugins.DataPlugins.ShakeItV3.EffectsContainers;
using SimHub.Plugins.DataPlugins.ShakeItV3.EffectsContainers.Attributes;
using SimHub.Plugins.DataPlugins.ShakeItV3.Filters;
using SimHub.Plugins.DataPlugins.ShakeItV3.Outputs.Audio;

namespace MozaPlugin.Integration
{
    /// <summary>
    /// ShakeIt port of the mBooster tab's Traction Control
    /// (<c>MBoosterEffectWorker.UpdateTractionControlRequest</c>): plays while the
    /// game reports TCActive, with the same waveform rippling at the tone
    /// frequency in 20 ms steps. The effect gain is Intensity and the effect tone
    /// is Frequency; the mBooster worker scales gain by the same 0.10 ceiling.
    /// Plain motors have no tone, so their ripple runs at the tab's default
    /// frequency. Also offered to bass shakers and plain motors (OutputMode.Any).
    ///
    /// SimHub saves the class name as ContainerType — renaming it orphans
    /// saved effects.
    /// </summary>
    [ShakeItContainerMetadata(102, "Traction Control",
        "Pulses while traction control is active",
        "AZOM", OutputMode.Any)]
    public class MozaTractionControlContainer : EffectsContainerBase<SingleToneOutput>
    {
        private const int DefaultIntensityPct = 50;

        // A gap this long means ShakeIt stopped evaluating us (profile switch).
        private static readonly long StaleTicks = Stopwatch.Frequency / 2;

        // SimHub data thread only.
        private MBoosterTickPhase _ripple;
        private long _lastEvaluated;

        public MozaTractionControlContainer()
        {
            Gain = DefaultIntensityPct;
            ((MozaTractionControlEffect)Pulse).SetOwner(this);
        }

        [JsonIgnore]
        public EffectBase Pulse { get; } = new MozaTractionControlEffect();

        protected override IEnumerable<EffectBase> AvailableEffects
        {
            get { yield return Pulse; }
        }

        // No response curve: the waveform level passes straight through.
        public override FilterBase Filter => null!;

        // Motors: the plugin tab's gate, TCActive alone (Evaluate applies it).
        // Shakers: ShakeIt's in-game gate.
        [JsonIgnore]
        public override bool IsAllowedOutOfGame => ParentProfile?.OutputMode != OutputMode.Shakers;

        public override void SetAudioDefaults(SingleToneOutput output)
        {
            output.Frequency = MBoosterUiConstants.TractionControlFreqDefaultHz;
            output.UsePrehemptiveMode = false;
        }

        public override void ProcessEffects(GameData data, CalibratedFeedbackData calibratedFeedback, bool parentEnabled)
        {
            if (!IsEnabled || !parentEnabled) _ripple.Reset();
            base.ProcessEffects(data, calibratedFeedback, parentEnabled);
        }

        /// <returns>Waveform level 0..1 for this ShakeIt frame.</returns>
        internal double Evaluate(GameData data)
        {
            long now = Stopwatch.GetTimestamp();
            if (_lastEvaluated != 0 && now - _lastEvaluated > StaleTicks) _ripple.Reset();
            _lastEvaluated = now;

            var nd = data?.NewData;
            if (nd == null || nd.TCActive == 0)
            {
                _ripple.Reset();
                return 0;
            }

            double toneHz = Output is SingleToneOutput tone
                ? tone.Frequency
                : MBoosterUiConstants.TractionControlFreqDefaultHz;
            return MBoosterEffectSynthesizer.SynthesizeTractionControl(1.0, _ripple.Advance(toneHz, now),
                MBoosterUiConstants.TractionControlSmoothness01);
        }

        // ShakeIt stopped evaluating the effect (out of game on shakers).
        internal void OnIdle() => _ripple.Reset();

        // Intensity and Frequency are the stock gain and tone.
        protected override UserControl GetEditControl() => null!;
    }

    /// <summary>The single (mono) effect of <see cref="MozaTractionControlContainer"/>.</summary>
    public sealed class MozaTractionControlEffect : EffectBase
    {
        public MozaTractionControlEffect() : base(Strings.Section_TractionControl, FFBPlacement.All) { }

        // TCActive alone decides, as on the plugin tab.
        public override bool GetIsSupportedOnCurrentGame(FeedbackCapabilities caps) => true;

        public override void Idle()
        {
            base.Idle();
            _owner?.OnIdle();
        }

        private MozaTractionControlContainer? _owner;

        internal void SetOwner(MozaTractionControlContainer owner) => _owner = owner;

        public override double GetEffectValue(GameData data, CalibratedFeedbackData calibratedFeedback, EffectsContainerBase effectsContainer)
            => (effectsContainer as MozaTractionControlContainer)?.Evaluate(data) ?? 0;
    }
}
