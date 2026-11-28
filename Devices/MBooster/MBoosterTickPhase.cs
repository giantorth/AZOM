using System.Diagnostics;
using MozaPlugin.Devices.Haptics;

namespace MozaPlugin.Devices.MBooster
{
    /// <summary>
    /// A plugin-tab waveform's phase for its ShakeIt port: advanced in the
    /// worker's 20 ms steps from the activation edge, one step before each
    /// sample as MBoosterEffectWorker.ProcessEffect does, so the port plays the
    /// tab's per-tick samples whatever ShakeIt's frame rate.
    /// </summary>
    internal struct MBoosterTickPhase
    {
        private static readonly long StepTicks =
            (long)(MBoosterEffectWorker.TickPeriodSec * Stopwatch.Frequency);

        private bool _running;
        private double _phaseRad;
        private long _startTicks;
        private long _steps;

        /// <param name="rateHz">Oscillator rate.</param>
        /// <param name="nowTicks"><see cref="Stopwatch.GetTimestamp"/>.</param>
        /// <returns>Phase for this sample, radians.</returns>
        public double Advance(double rateHz, long nowTicks)
        {
            if (!_running)
            {
                _running = true;
                _phaseRad = 0;
                _startTicks = nowTicks;
                _steps = 0;
            }
            long due = (nowTicks - _startTicks) / StepTicks + 1;
            if (due > _steps)
            {
                _phaseRad = EngineVibrationMath.AdvancePhase(_phaseRad, rateHz,
                    MBoosterEffectWorker.TickPeriodSec * (due - _steps));
                _steps = due;
            }
            return _phaseRad;
        }

        /// <summary>The next <see cref="Advance"/> starts a new activation at phase 0.</summary>
        public void Reset() => _running = false;
    }
}
