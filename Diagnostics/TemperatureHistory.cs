using System;

namespace Azom.UI
{
    /// <summary>
    /// Thread-safe rolling history of wheelbase temperatures (MCU / MOSFET /
    /// Motor), sampled by a plugin-lifetime background timer so the Base-tab
    /// graph shows the full recent window the instant the settings panel opens —
    /// instead of starting empty and only filling while the panel stays open.
    ///
    /// Stores RAW sensor values (100×°C ints, as <see cref="MozaData"/> exposes
    /// them) plus a per-sample "base connected" flag. Unit conversion (°C/°F)
    /// happens at render time so a live °C↔°F toggle reflows the whole window,
    /// not just samples taken after the toggle. A disconnected sample is stored
    /// as 0/false so the window trails off to baseline while the base is gone.
    /// </summary>
    public sealed class TemperatureHistory
    {
        private readonly object _gate = new object();
        private readonly Diagnostics.BoundedRing<(int Mcu, int Mosfet, int Motor, bool Connected)> _samples;

        // Session peaks (raw), -1 until the first live sample. Tracked here so
        // "max NN" in the legend reflects the whole plugin session regardless of
        // whether/when the settings panel was open.
        private int _mcuMaxRaw = -1;
        private int _mosfetMaxRaw = -1;
        private int _motorMaxRaw = -1;

        public TemperatureHistory(int capacity)
            => _samples = new Diagnostics.BoundedRing<(int Mcu, int Mosfet, int Motor, bool Connected)>(capacity);

        /// <summary>Append one sample. When <paramref name="connected"/> is false
        /// the raw values are ignored (stored as 0) so the window shows a gap.</summary>
        public void Record(int mcu, int mosfet, int motor, bool connected)
        {
            lock (_gate)
            {
                _samples.Add(connected ? (mcu, mosfet, motor, true) : (0, 0, 0, false));

                if (connected)
                {
                    if (mcu > _mcuMaxRaw) _mcuMaxRaw = mcu;
                    if (mosfet > _mosfetMaxRaw) _mosfetMaxRaw = mosfet;
                    if (motor > _motorMaxRaw) _motorMaxRaw = motor;
                }
            }
        }

        /// <summary>Chronologically-ordered snapshot of the current window plus
        /// the session peaks. Safe to call from any thread; returns fresh arrays
        /// the caller owns.</summary>
        public Snapshot Take()
        {
            lock (_gate)
            {
                var samples = _samples.ToArray();
                var mcu = new int[samples.Length];
                var mosfet = new int[samples.Length];
                var motor = new int[samples.Length];
                var connected = new bool[samples.Length];
                for (int i = 0; i < samples.Length; i++)
                {
                    mcu[i]       = samples[i].Mcu;
                    mosfet[i]    = samples[i].Mosfet;
                    motor[i]     = samples[i].Motor;
                    connected[i] = samples[i].Connected;
                }
                return new Snapshot(mcu, mosfet, motor, connected,
                    _mcuMaxRaw, _mosfetMaxRaw, _motorMaxRaw);
            }
        }

        /// <summary>The newest <paramref name="count"/> motor samples in °C, laid out
        /// as <see cref="TorqueHistory.Take(int)"/> (unfilled and disconnected slots
        /// read 0), and the raw session peak.</summary>
        public double[] TakeMotorC(int count, out int maxRaw)
        {
            lock (_gate)
            {
                maxRaw = _motorMaxRaw;
                return Array.ConvertAll(_samples.ToRightAligned(count), s => s.Motor / 100.0);
            }
        }

        public sealed class Snapshot
        {
            public Snapshot(int[] mcu, int[] mosfet, int[] motor, bool[] connected,
                int mcuMaxRaw, int mosfetMaxRaw, int motorMaxRaw)
            {
                Mcu = mcu; Mosfet = mosfet; Motor = motor; Connected = connected;
                McuMaxRaw = mcuMaxRaw; MosfetMaxRaw = mosfetMaxRaw; MotorMaxRaw = motorMaxRaw;
            }

            public int[] Mcu { get; }
            public int[] Mosfet { get; }
            public int[] Motor { get; }
            public bool[] Connected { get; }
            public int McuMaxRaw { get; }
            public int MosfetMaxRaw { get; }
            public int MotorMaxRaw { get; }
        }
    }
}
