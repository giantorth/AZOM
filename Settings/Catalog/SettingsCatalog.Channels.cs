using System;
using System.Collections.Generic;
using Azom.Devices.Ui;
using Azom.Resources;
using Azom.Settings;
using Azom.Telemetry.Dashboard;
using Newtonsoft.Json.Linq;

namespace Azom.Settings.Catalog
{
    internal sealed partial class SettingsCatalog
    {
        private const string ChannelMeaning = "What this field of the dashboard on show gets, for that dashboard and the profile in use. Empty goes back to AZOM's own choice. find_properties finds SimHub's names.";

        private void AddChannels()
        {
            if (!_withChannels) return;
            var defaults = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (NoWheel() == null)
            {
                var page = _plugin.GetCurrentWheelPageGuid();
                var keys = _plugin.ChannelMapping.GetActiveDashboardKeyCandidates();
                string scope = $"{_plugin.ActiveWheelProfile?.ProfileId}/{(_plugin.IsFsr1DisplayWheel ? "" : keys.Count > 0 ? keys[0] : "none")}";
                foreach (var row in ChannelMappingRowFactory.Build(_plugin).Rows ?? new List<ChannelMappingRow>())
                {
                    if (row.IsFsr1) AddFsr1Field(row, InUse("wheel_in_use", page), scope);
                    else if (keys.Count > 0)
                        AddChannel("wheel", row, InUse("wheel_in_use", page), scope,
                            () => OwnMapping(_plugin.ChannelMapping.MappingsFor(null), keys, row.Url), v => _plugin.ChannelMapping.Set(row.Url, v), defaults);
                }
            }
            if (!_plugin.IsDashDetected) return;
            if (_plugin.DashIsCm1)
            {
                foreach (var row in ChannelMappingRowFactory.BuildForCm1(_plugin).Rows ?? new List<ChannelMappingRow>())
                    AddCm1Field(row, InUse("dash_in_use", AzomPlugin.Cm1PageGuid), $"{_plugin.ActiveDashProfile?.ProfileId}");
                return;
            }
            string key = _plugin.Cm2MappingDashKey;
            foreach (var row in ChannelMappingRowFactory.BuildForCm2(_plugin, _plugin.ActiveCm2Sender).Rows ?? new List<ChannelMappingRow>())
                AddChannel("dash", row, InUse("dash_in_use", AzomPlugin.Cm2PageGuid), $"{_plugin.ActiveDashProfile?.ProfileId}/{key}",
                    () => OwnMapping(_plugin.ChannelMapping.MappingsFor(AzomPlugin.Cm2PageGuid), new[] { key }, row.Url),
                    v => _plugin.ChannelMapping.Set(row.Url, v, AzomPlugin.Cm2PageGuid, key, _plugin.ActiveCm2Sender), defaults);
        }

        private static string? OwnMapping(Dictionary<string, Dictionary<string, string>>? all, IReadOnlyList<string> keys, string url)
        {
            foreach (var key in keys)
                if (all != null && all.TryGetValue(key, out var dash) && dash != null && dash.TryGetValue(url, out var own)) return own;
            return null;
        }

        /// <summary>Raw is [what applies, what the user set or ""]: an undo puts the user's part
        /// back, so a field that followed AZOM's choice follows it again.</summary>
        private void AddMapping(string id, ChannelMappingRow row, CatalogProfileList list, string scope, Func<string?> own, Action<string> set)
        {
            // Two fields of a dashboard can carry one name; the first keeps the plain id.
            if (_all.Exists(s => s.Id == id)) return;
            string shown = row.SimHubProperty ?? "";
            Add(new CatalogSetting
            {
                Id = id, HeldBy = () => list, Label = () => row.Name, Meaning = ChannelMeaning, Scope = scope,
                Value = new MappedValue(Formula("a SimHub property name, like DataCorePlugin.GameData.SpeedKmh, or an NCalc formula with names in brackets; empty for AZOM's own choice"),
                    both => (string)both[0]! + "", one => new JArray(one, one.DeepClone())),
                Get = _ => new JArray(shown, own() ?? ""),
                Set = (_, raw, __) => set((string?)raw[1] ?? ""),
            });
        }

        private void AddChannel(string screen, ChannelMappingRow row, CatalogProfileList list, string scope, Func<string?> own, Action<string> set, HashSet<string> defaults)
        {
            AddMapping($"channels.{screen}.{row.Url}", row, list, scope, own, set);
            if (!defaults.Add(row.Url)) return;
            string url = row.Url;
            Add(new CatalogSetting
            {
                Id = "channels.default." + url, HeldBy = () => ChannelDefaults, Label = () => row.Name,
                Meaning = "What this field gets on every dashboard that has no mapping of its own for it. Empty goes back to AZOM's own choice.",
                Value = Formula("a SimHub property name or an NCalc formula; empty for AZOM's own choice"),
                Get = p => new JValue(((MozaChannelDefaultsProfile)p).Mappings is { } m && m.TryGetValue(url, out var v) ? v : ""),
                Set = (p, raw, live) =>
                {
                    string v = (string?)raw ?? "";
                    if (live)
                    {
                        _plugin.ChannelMapping.SetProfileDefault(url, v);
                        return;
                    }
                    var profile = (MozaChannelDefaultsProfile)p;
                    var next = new Dictionary<string, string>(profile.Mappings ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
                    if (v.Length == 0) next.Remove(url);
                    else next[url] = v;
                    profile.Mappings = next;
                },
                Applied = _reResolve,
            });
        }

        private void AddFsr1Field(ChannelMappingRow row, CatalogProfileList list, string scope)
        {
            Fsr1FieldMapping? Own() => _plugin.GetFsr1FieldMapping(row.RecordKey, row.FieldId);
            void Save(Fsr1FieldMapping? m) => _plugin.SetFsr1FieldMapping(row.RecordKey, row.FieldId, m);
            string id = "channels.wheel." + row.Url;
            AddMapping(id, row, list, scope, () => Own()?.Property, v => Save(v.Length == 0 ? null : With(Own() ?? new Fsr1FieldMapping { InMin = row.InMin, InMax = row.InMax }, v)));
            AddScaling(id, row, list, scope, Own, Save, new FieldsValue(("from", Any(3)), ("to", Any(3)), ("scale", Any(6)), ("offset", Any(3))),
                "How the value becomes what this field shows. It is multiplied by scale, then offset is added. "
                + (row.CapabilityText.StartsWith("0", StringComparison.Ordinal)
                    ? $"Then from and to are the values that give the field's lowest and highest output ({row.CapabilityText})." : "from and to aren't used by this field."));
        }

        private void AddCm1Field(ChannelMappingRow row, CatalogProfileList list, string scope)
        {
            Fsr1FieldMapping? Own() => _plugin.GetCm1FieldMapping(row.FieldId);
            void Save(Fsr1FieldMapping? m) => _plugin.SetCm1FieldMapping(row.FieldId, m?.Property ?? "", m?.Scale);
            string id = "channels.dash." + row.FieldId;
            AddMapping(id, row, list, scope, () => Own()?.Property, v => Save(v.Length == 0 ? null : With(Own() ?? new Fsr1FieldMapping(), v)));
            AddScaling(id, row, list, scope, Own, Save, new FieldsValue(("scale", Any(6))), "The value is multiplied by this before the field shows it.");
        }

        private static NumberValue Any(int decimals) => new NumberValue(-1e6, 1e6, "", Math.Pow(10, -decimals)) { WholeRaw = false };

        private static Fsr1FieldMapping With(Fsr1FieldMapping mapping, string property)
        {
            var next = mapping.Clone();
            next.Property = property;
            return next;
        }

        /// <summary>A field's scaling. The stored mapping holds source and scaling together, so
        /// raw also has the source a field without a mapping was on: an undo removes the mapping
        /// again, unless the source was changed since.</summary>
        private void AddScaling(string channelId, ChannelMappingRow row, CatalogProfileList list, string scope, Func<Fsr1FieldMapping?> own, Action<Fsr1FieldMapping?> save, FieldsValue value, string meaning)
        {
            string id = channelId + ".scaling";
            if (_all.Exists(s => s.Id == id)) return;
            string shown = row.SimHubProperty ?? "";
            var defaults = Telemetry.Display.Cm1DashboardCatalog.ByFieldId(row.FieldId);
            double defaultScale = row.IsCm1 ? defaults?.Scale ?? 1 : row.DefaultScale;
            Add(new CatalogSetting
            {
                Id = id, HeldBy = () => list, Label = () => $"{row.Name}: {Strings.Edit_Scale}", Meaning = meaning, Scope = scope, Related = new[] { channelId }, Value = value,
                Get = _ => new JObject
                {
                    ["from"] = row.InMin, ["to"] = row.InMax, ["scale"] = row.Scale, ["offset"] = row.Bias,
                    ["unmapped"] = own() == null ? shown : null,
                },
                Set = (_, raw, __) =>
                {
                    var now = own();
                    if ((string?)raw["unmapped"] is string source && (now == null || now.Property == source))
                    {
                        save(null);
                        return;
                    }
                    double scale = (double?)raw["scale"] ?? now?.Scale ?? defaultScale, offset = (double?)raw["offset"] ?? now?.Bias ?? row.DefaultBias;
                    save(new Fsr1FieldMapping
                    {
                        Property = now?.Property is { Length: > 0 } p ? p : shown,
                        InMin = (double?)raw["from"] ?? now?.InMin ?? row.InMin, InMax = (double?)raw["to"] ?? now?.InMax ?? row.InMax,
                        // The catalog's own numbers aren't an opinion.
                        Scale = scale != defaultScale ? scale : (double?)null, Bias = offset != row.DefaultBias ? offset : (double?)null,
                    });
                },
                Conflict = (now, _) => now(id) is JObject v && row.IsFsr1 && ((double?)v["from"] ?? row.InMin) >= ((double?)v["to"] ?? row.InMax)
                    ? $"{id}: from has to be below to." : null,
            });
        }
    }
}
