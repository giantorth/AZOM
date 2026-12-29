using System;
using System.Collections.Generic;
using Azom.Devices.MBooster;

namespace Azom
{
    public partial class AzomPlugin
    {
        private readonly object _loadCellLock = new object();
        private LoadCellRatioRecovery? _ratioRecovery;
        internal LoadCellRatioRecovery RatioRecovery
        {
            get
            {
                lock (_loadCellLock)
                    return _ratioRecovery ??= new LoadCellRatioRecovery(
                        () => _settings?.MBoosterSensorRatioRestore, StoreSensorRatioRestore);
            }
        }

        private void StoreSensorRatioRestore(Dictionary<string, int> values, bool now)
        {
            _settings.MBoosterSensorRatioRestore = values;
            if (now) _profileCoordinator.PersistSettingsNow();
            else PersistSettings();
        }

        // The global reconnect timer runs even after closing the settings window.
        private void ServiceMBoosterLoadCells()
        {
            if (_mboosterRegistry == null) return;
            bool restore = RatioRecovery.HasEntries;
            foreach (var c in _mboosterRegistry.Devices)
                for (int axis = 0; axis < c.AxisSlotCount && axis < MBoosterDeviceController.MaxAxes; axis++)
                {
                    if (restore) ServiceLoadCellRatio(c, axis);
                    AdoptUnitThreshold(c, axis);
                }
        }

        /// <summary>
        /// Give a profile without a Max Threshold the one the unit holds, in
        /// nominal kg, so the register stays as it is and a compensated value is
        /// never taken for a nominal one. Waits out the serial/chain re-keying:
        /// a value here makes a placeholder entry count as real.
        /// </summary>
        private void AdoptUnitThreshold(MBoosterDeviceController c, int axis)
        {
            if (!c.IsConnected || !c.SettingsReady || !c.IsAxisConnected(axis) || !c.OwnsSingletonRegisters(axis) ||
                !c.Detected || DateTime.UtcNow - c.DetectedAtUtc < MBoosterSerialWait ||
                c.BrakeFadeOverridesSnapshot() == null || !c.TryCalibDeviceForAxis(axis, out byte unit)) return;
            var cfg = MozaMBoosterRegistry.PeekPedalConfig(c.CurrentSettings, axis, c.SoleConnectedAxis());
            if (cfg == null || cfg.MaxThresholdKg >= 0) return;
            var role = c.AxisRole(axis);
            // Without the serial a brake's compensation is unknown.
            if (role == MBoosterRole.Brake && c.LoadCellSerial(unit) == null) return;
            float kg = c.NominalThresholdKg(role, unit);
            if (kg <= 0) return;
            cfg.MaxThresholdKg = kg;
            MozaLog.Info($"[AZOM/mBooster] {MBoosterDeviceController.ShortIdentity(c.Identity)} ax{axis}: " +
                $"profile had no Max Threshold, using the unit's ({kg:F1} kg)");
            PersistSettings();
        }

        internal void ServiceLoadCellRatio(MBoosterDeviceController c, int axis, string? finishingSerial = null)
        {
            if (!c.IsConnected || !c.SettingsReady || !c.IsAxisConnected(axis) ||
                !c.OwnsSingletonRegisters(axis) || c.AxisRole(axis) != MBoosterRole.Brake ||
                !c.TryCalibDeviceForAxis(axis, out byte unit)) return;
            string? serial = c.LoadCellSerial(unit);
            if (string.IsNullOrEmpty(serial) || (finishingSerial != null && serial != finishingSerial)) return;
            var cfg = MozaMBoosterRegistry.PeekPedalConfig(c.CurrentSettings, axis, c.SoleConnectedAxis());
            RatioRecovery.Service(serial!, cfg?.SensorOutputRatioPct ?? -1, finishingSerial != null,
                () => c.LastSensorRatio(unit),
                value => c.SendFloatWrite(LoadCellRatioRecovery.Register, value, unit, force: true),
                () => c.SendRead(LoadCellRatioRecovery.Register, unit));
        }

        // Readers include the effect worker. Only explicit UI edits replace the snapshot.
        internal MBoosterLoadCellPreference? LoadCellPreference(string serial) =>
            MBoosterLoadCell.Find(_settings.MBoosterLoadCells, serial);

        internal void SaveLoadCellPreference(string serial, MBoosterLoadCellPreference value)
        {
            if (string.IsNullOrWhiteSpace(serial) || !MBoosterLoadCell.ValidFactor(value.Factor10000))
                throw new ArgumentException("Invalid load cell calibration.");
            lock (_loadCellLock)
            {
                var old = _settings.MBoosterLoadCells;
                var copy = old == null ? new Dictionary<string, MBoosterLoadCellPreference>(StringComparer.Ordinal)
                    : new Dictionary<string, MBoosterLoadCellPreference>(old, StringComparer.Ordinal);
                copy[serial] = value;
                _settings.MBoosterLoadCells = copy;
            }
            PersistSettings();
        }
    }
}
