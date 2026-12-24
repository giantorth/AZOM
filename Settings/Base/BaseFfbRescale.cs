using System;
using System.Collections.Generic;
using System.Linq;
using Azom.Devices;

namespace Azom.Settings
{
    /// <summary>
    /// Offers to rescale Game FFB Strength when a wheelbase of another torque is
    /// attached, so every profile keeps the Nm it had on the previous base. The
    /// base the values were set for is remembered per profile list
    /// (<see cref="AzomPluginSettings.FfbStrengthBases"/>), because each base model
    /// has its own list while the Base tab's settings live on the device page
    /// (<see cref="BaseSettingsHome"/>).
    /// </summary>
    internal sealed class BaseFfbRescale
    {
        internal sealed class Offer
        {
            public readonly Guid List;
            public readonly FfbBaseReference From;
            public readonly FfbBaseReference To;
            public double Multiplier => From.MultiplierTo(To);

            public Offer(Guid list, FfbBaseReference from, FfbBaseReference to)
            {
                List = list;
                From = from;
                To = to;
            }
        }

        private readonly AzomPlugin _plugin;
        private readonly object _lock = new object();

        internal BaseFfbRescale(AzomPlugin plugin) => _plugin = plugin;

        /// <summary>The attached base, or null until every reply its rating depends on is in.</summary>
        private FfbBaseReference? Attached
        {
            get
            {
                var data = _plugin.Data;
                if (data == null || !_plugin.DetectionState.BaseDetected) return null;
                string model = BaseModelInfo.ExtractPrefix(data.BaseModelName);
                if (model.Length == 0) return null;
                if (string.IsNullOrEmpty(data.BaseSwVersion) && string.IsNullOrEmpty(data.BaseHwVersion)) return null;
                string code = BaseModelInfo.ExtractHardwareCode(data.BaseSwVersion, data.BaseHwVersion);
                if (BaseModelInfo.HasTorqueBoost(model, code)
                    && (data.BaseFwVersion == 0
                        || (data.BaseSupportsTorqueBoost && data.BaseTorqueBoost == MozaData.TorqueBoostUnread)))
                    return null;
                double rated = data.BaseRatedNm;
                return rated > 0 ? new FfbBaseReference { Model = model, HardwareCode = code, RatedNm = rated } : null;
            }
        }

        private FfbBaseReference? Reference(Guid list)
        {
            var settings = _plugin.Settings;
            var known = settings?.FfbStrengthBases;
            if (known == null) return null;
            if (known.TryGetValue(list, out var r) && r != null) return r;
            // The main profiles seeded the first list the settings moved to.
            var pages = settings!.BaseTabDevicePages;
            return list == BaseSettingsHome.MainList && pages != null && pages.Count > 0
                   && known.TryGetValue(pages[0], out r) ? r : null;
        }

        private void Remember(Guid list, FfbBaseReference? reference)
        {
            lock (_lock)
            {
                // COW: the save debounce serializes this off-thread.
                var next = new Dictionary<Guid, FfbBaseReference>(_plugin.Settings.FfbStrengthBases);
                if (reference != null) next[list] = reference;
                else next.Remove(list);
                _plugin.Settings.FfbStrengthBases = next;
            }
            _plugin.PersistSettings();
        }

        /// <summary>The rescale to offer now, or null. Any thread.</summary>
        internal Offer? Pending
        {
            get
            {
                var list = _plugin.BaseSettingsHome?.HoldingList;
                var attached = Attached;
                if (!list.HasValue || attached == null) return null;
                var reference = Reference(list.Value);
                return reference != null && reference.NeedsRescaleFor(attached)
                    ? new Offer(list.Value, reference, attached) : null;
            }
        }

        /// <summary>Remember the attached base when there is nothing to ask. Poll timer.</summary>
        internal void Tick()
        {
            var list = _plugin.BaseSettingsHome?.HoldingList;
            var attached = Attached;
            if (!list.HasValue || attached == null) return;
            var reference = Reference(list.Value);
            if (reference != null && !reference.ShouldFollow(attached)) return;
            Remember(list.Value, attached);
            MozaLog.Info($"[AZOM] Game FFB Strength reference: {Describe(attached)}");
        }

        /// <summary>The Base tab's settings were copied from one list to another.</summary>
        internal void OnSettingsMoved(Guid from, Guid to) => Remember(to, Reference(from));

        /// <summary>Rescale every profile of the list and write the active one's value. UI thread.</summary>
        internal void Accept()
        {
            var offer = Pending;
            var home = _plugin.BaseSettingsHome;
            if (offer == null || home == null) return;

            var row = BaseSettingCatalog.NumericNamed("FfbStrength");
            int Rescaled(int raw) => row.ToRaw(
                FfbBaseReference.Rescale(row.ToDisplay(raw), offer.Multiplier, row.Min, row.Max));

            // MozaData first: SaveSettings captures it into the active profile.
            var active = home.Profile;
            int activeRaw = active != null && active.FfbStrength >= 0 ? Rescaled(active.FfbStrength) : -1;
            if (activeRaw >= 0) row.SetRaw(_plugin.Data, activeRaw);

            int count = 0;
            foreach (var p in home.ProfilesIn(offer.List).ToList())
            {
                if (p == null || p.FfbStrength < 0) continue;
                int raw = Rescaled(p.FfbStrength);
                MozaLog.Debug($"[AZOM] Game FFB Strength '{p.Name}': {row.ToDisplay(p.FfbStrength)}% → {row.ToDisplay(raw)}%");
                p.FfbStrength = raw;
                count++;
            }
            if (activeRaw >= 0)
                foreach (var command in row.Commands)
                    _plugin.HardwareApplier?.WriteIfBaseConnected(command, activeRaw);

            Remember(offer.List, offer.To);
            MozaLog.Info($"[AZOM] Game FFB Strength rescaled ×{offer.Multiplier:0.###} in {count} profile(s): "
                         + $"{Describe(offer.From)} → {Describe(offer.To)}");
        }

        /// <summary>Keep the values as they are for the attached base. UI thread.</summary>
        internal void Decline()
        {
            var offer = Pending;
            if (offer == null) return;
            Remember(offer.List, offer.To);
            MozaLog.Info($"[AZOM] Game FFB Strength rescale declined: {Describe(offer.From)} → {Describe(offer.To)}");
        }

        /// <summary>One diagnostics line.</summary>
        internal string DescribeState()
        {
            var list = _plugin.BaseSettingsHome?.HoldingList;
            var reference = list.HasValue ? Reference(list.Value) : null;
            var offer = Pending;
            return (reference == null ? "none" : Describe(reference))
                   + (offer == null ? "" : $"  (rescale ×{offer.Multiplier:0.###} offered for {Describe(offer.To)})");
        }

        private static string Describe(FfbBaseReference r)
            => $"{r.Model}{(r.HardwareCode.Length != 0 ? "/" + r.HardwareCode : "")} {r.RatedNm:0.#} Nm";
    }
}
