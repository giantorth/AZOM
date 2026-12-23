using System;
using System.Collections.Generic;
using Azom.Devices.MBooster;

namespace Azom
{
    public partial class AzomPlugin
    {
        private readonly object _loadCellLock = new object();

        // The active profile supplies a one-time migration seed. Old profiles
        // remain readable but can no longer replace the device's calibration.
        internal MBoosterLoadCellPreference LoadCellPreference(string serial, IMBoosterPedalConfig cfg)
        {
            var map = _settings.MBoosterLoadCells;
            if (map != null && map.TryGetValue(serial, out var saved) && saved != null) return saved;
            lock (_loadCellLock)
            {
                map = _settings.MBoosterLoadCells;
                if (map != null && map.TryGetValue(serial, out saved) && saved != null) return saved;
                var initial = MBoosterLoadCellPreference.FromProfile(cfg);
                SaveLoadCellPreference(serial, initial);
                return initial;
            }
        }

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
