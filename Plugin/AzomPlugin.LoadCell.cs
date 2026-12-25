using System;
using System.Collections.Generic;
using System.IO;
using Azom.Devices.MBooster;

namespace Azom
{
    public partial class AzomPlugin
    {
        private readonly object _loadCellLock = new object();
        internal readonly LoadCellRatioRecovery RatioRecovery = new LoadCellRatioRecovery(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            LocalDataFolder, "MBoosterRatioRecovery.json"));

        // The global reconnect timer runs even after closing the settings window.
        private void RecoverLoadCellRatios()
        {
            if (_mboosterRegistry == null || !RatioRecovery.HasEntries) return;
            foreach (var c in _mboosterRegistry.Devices)
                for (int axis = 0; axis < c.AxisSlotCount && axis < MBoosterDeviceController.MaxAxes; axis++)
                    ServiceLoadCellRatio(c, axis);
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
