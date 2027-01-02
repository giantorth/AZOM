using System;
using Azom.Mcp;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Azom.Settings.Catalog
{
    /// <summary>
    /// Reads and changes settings through the catalog: everything a call asks for is
    /// checked before anything is written, unchanged values are left alone (most device
    /// writes land in flash), and what was replaced goes into the undo log.
    /// </summary>
    internal sealed class SettingsChanger
    {
        private readonly Dictionary<string, CatalogSetting> _settings;
        private readonly Dictionary<string, int> _order;
        private readonly SettingsChangeLog _log;
        private readonly Action _save;

        /// <summary>For one call: the catalog depends on what is connected.</summary>
        internal SettingsChanger(IEnumerable<CatalogSetting> settings, SettingsChangeLog log, Action save)
        {
            _save = save;
            Settings = settings.ToList();
            _settings = Settings.ToDictionary(s => s.Id, StringComparer.Ordinal);
            _order = Settings.Select((s, i) => (s.Id, i)).ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);
            _log = log;
        }

        internal IReadOnlyList<CatalogSetting> Settings { get; }

        private sealed class Planned
        {
            public CatalogSetting Setting = null!;
            public CatalogProfile Profile = null!;
            public JToken? Before;
            /// <summary>Null to put the profile back to having no value of its own.</summary>
            public JToken? After;
            public JToken? Shown(JToken? raw) => IsNull(raw) ? null : Setting.Value.Show(raw!);
        }

        private static bool IsNull(JToken? t) => t == null || t.Type == JTokenType.Null;

        internal CatalogSetting Find(string id)
        {
            if (_settings.TryGetValue(id, out var s)) return s;
            string tail = id.Substring(id.IndexOf('.') + 1);
            var near = Settings.Where(x => x.Id.IndexOf(tail, StringComparison.OrdinalIgnoreCase) >= 0 || x.Area == id)
                .Take(5).Select(x => x.Id).ToList();
            throw new McpToolException($"There is no setting '{id}'."
                + (near.Count > 0 ? $" Did you mean {string.Join(", ", near)}?" : " describe_settings lists them."));
        }

        /// <summary>The list's profile with that name or id; the one in use when none is given.</summary>
        internal static CatalogProfile FindProfile(CatalogProfileList list, string? nameOrId)
        {
            var all = list.Profiles();
            if (all.Length == 0)
                throw new McpToolException(list.IsProfiled ? $"The {list.Title} profiles aren't available: their device isn't connected." : "Its device isn't connected.");
            if (string.IsNullOrWhiteSpace(nameOrId) || !list.IsProfiled)
                return all.FirstOrDefault(p => p.Active)
                       ?? throw new McpToolException($"No profile is in use in the {list.Title} list.");
            if (Guid.TryParse(nameOrId, out var id) && all.FirstOrDefault(p => p.Id == id) is CatalogProfile byId) return byId;
            var named = all.Where(p => string.Equals(p.Name, nameOrId!.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            if (named.Count == 1) return named[0];
            if (named.Count > 1)
                throw new McpToolException($"The {list.Title} list has {named.Count} profiles named '{nameOrId}'. Use an id: "
                    + string.Join("; ", named.Select(p => $"{p.Id} ({(p.Game.Length > 0 ? p.Game : "any game")}{(p.Active ? ", in use" : "")})")));
            throw new McpToolException($"The {list.Title} list has no profile '{nameOrId}'. It has: "
                + string.Join(", ", all.Select(p => p.Name)) + ".");
        }

        /// <summary>The shown value, or null when the profile has none.</summary>
        internal static JToken? Shown(CatalogSetting s, object target)
        {
            var raw = s.Get(target);
            return IsNull(raw) ? null : s.Value.Show(raw!);
        }

        /// <summary>
        /// Change settings of one profile (the one in use when null). Returns the diff;
        /// with <paramref name="preview"/> nothing is written.
        /// </summary>
        internal JObject Change(string? profile, JObject changes, bool preview)
        {
            if (changes.Count == 0) throw new McpToolException("changes is empty.");
            var problems = new List<string>();
            var planned = new List<Planned>();
            foreach (var p in changes.Properties())
            {
                try
                {
                    var s = Find(p.Name);
                    if (s.Unavailable() is string why) throw new McpToolException($"{s.Id} can't be changed now: {why}");
                    var target = FindProfile(s.List, profile);
                    JToken after;
                    try { after = s.Value.Read(p.Value); }
                    catch (McpToolException ex) { throw new McpToolException($"{s.Id} {ex.Message}."); }
                    planned.Add(new Planned { Setting = s, Profile = target, Before = s.Get(target.Target), After = after });
                }
                catch (McpToolException ex) { problems.Add(ex.Message); }
            }
            if (problems.Count == 0) problems.AddRange(Conflicts(planned));
            if (problems.Count > 0)
                throw new McpToolException("Nothing was changed.\n" + string.Join("\n", problems.Distinct()));
            // In the catalog's order: a setting others depend on comes before them there.
            return Run(planned.OrderBy(p => _order[p.Setting.Id]).ToList(), preview, null);
        }

        private IEnumerable<string> Conflicts(List<Planned> planned)
        {
            foreach (var p in planned)
            {
                var problem = p.Setting.Conflict?.Invoke(id =>
                {
                    var own = planned.FirstOrDefault(x => x.Setting.Id == id);
                    return own != null ? own.Shown(own.After)
                        : _settings.TryGetValue(id, out var s) ? Shown(s, p.Profile.Target) : null;
                }, id => planned.Any(x => x.Setting.Id == id));
                if (problem != null) yield return problem;
            }
        }

        /// <summary>Put what <paramref name="from"/> holds for <paramref name="settings"/>, unset
        /// ones included, into other profiles of its list.</summary>
        internal JObject Copy(IEnumerable<CatalogSetting> settings, CatalogProfile from, IReadOnlyCollection<CatalogProfile> to) =>
            Run(settings.Where(s => s.List.IsProfiled).OrderBy(s => _order[s.Id])
                .SelectMany(s => to.Select(t => new Planned { Setting = s, Profile = t, Before = s.Get(t.Target), After = s.Get(from.Target) }))
                .Where(p => !IsNull(p.After) || p.Setting.Clear != null).ToList(), false, null, exact: true);

        /// <summary>Put back what a change replaced.</summary>
        internal JObject Undo(string id)
        {
            var change = _log.Find(id)
                ?? throw new McpToolException($"There is no change '{id}'. list_changes shows the ones that can be undone.");
            var planned = new List<Planned>();
            var skipped = new JArray();
            foreach (var v in change.Values)
            {
                _settings.TryGetValue(v.Setting, out var s);
                var profile = s?.List.Profiles().FirstOrDefault(p => p.Id == v.Profile);
                string? why = s == null ? "its device isn't connected or the setting is gone"
                    : profile == null ? $"its profile '{v.ProfileName}' isn't available"
                    : s.Scope != v.Scope ? "it belongs to another device or dashboard now"
                    : IsNull(v.Before) && s.Clear == null ? "there was no value before"
                    : s.Unavailable();
                if (why != null) skipped.Add(new JObject { ["setting"] = v.Setting, ["why"] = why });
                else planned.Add(new Planned { Setting = s!, Profile = profile!, Before = s!.Get(profile!.Target), After = v.Before });
            }
            // Last changed first, so settings that push each other around go back in order.
            planned.Reverse();
            var result = Run(planned, false, change.Id);
            if (skipped.Count > 0) result["not_undone"] = skipped;
            return result;
        }

        private JObject Run(List<Planned> planned, bool preview, string? undoes, bool exact = false)
        {
            var diff = new JArray();
            var same = new JArray();
            var notes = new List<string>();
            var log = new List<ChangedValue>();
            var write = new List<Planned>();
            foreach (var p in planned)
            {
                var from = p.Shown(p.Before);
                var to = p.Shown(p.After);
                // Equal as shown is equal: re-writing a rounding difference changes nothing the user can see.
                if (JToken.DeepEquals(p.Before, p.After) || (IsNull(p.Before) && IsNull(p.After))
                    || (undoes == null && !exact && from != null && JToken.DeepEquals(from, to)))
                {
                    same.Add(p.Setting.Id);
                    continue;
                }
                var line = new JObject { ["setting"] = p.Setting.Id, ["from"] = from, ["to"] = to };
                if (p.Setting.List.IsProfiled)
                {
                    line["profile"] = p.Profile.Name;
                    line["in_use"] = p.Profile.Active;
                }
                else line["applies_to"] = p.Setting.List.Title;
                diff.Add(line);
                write.Add(p);
                if (p.Profile.Active && p.Setting.OnlyStored?.Invoke() is string note) notes.Add(note);
                log.Add(new ChangedValue
                {
                    Setting = p.Setting.Id, Scope = p.Setting.Scope, Profile = p.Profile.Id, ProfileName = p.Profile.Name,
                    Before = p.Before?.DeepClone(), After = p.After?.DeepClone(),
                });
            }

            var result = new JObject { [preview ? "would_change" : "changed"] = diff };
            if (same.Count > 0) result["already_set"] = same;
            if (notes.Count > 0) result["notes"] = new JArray(notes.Distinct());
            if (preview || write.Count == 0) return result;

            result["undo_id"] = _log.Add(log, undoes).Id;
            var failed = new JArray();
            void Guarded(string what, Action act)
            {
                try { act(); }
                catch (Exception ex) { failed.Add(new JObject { ["setting"] = what, ["error"] = ex.Message }); }
            }
            foreach (var p in write)
                Guarded(p.Setting.Id, () =>
                {
                    if (IsNull(p.After)) p.Setting.Clear!(p.Profile.Target, p.Profile.Active);
                    else p.Setting.Set(p.Profile.Target, p.After!.DeepClone(), p.Profile.Active);
                });
            foreach (var group in write.Where(p => p.Profile.Active && p.Setting.Applied != null).GroupBy(p => p.Setting.Applied!))
                Guarded(string.Join(", ", group.Select(p => p.Setting.Id)), group.Key);
            _save();
            if (failed.Count > 0) result["failed"] = failed;
            return result;
        }
    }
}
