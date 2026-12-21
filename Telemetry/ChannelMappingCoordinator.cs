using System;
using System.Collections.Generic;
using Azom.Settings;
using Azom.Telemetry.Dashboard;

namespace Azom.Telemetry
{
    /// <summary>
    /// Per-channel SimHub-property overrides and the master channel defaults.
    /// Extracted from AzomPlugin.
    ///
    /// <para>Resolution order, highest first: per-dashboard override (device profile ×
    /// page × dashboard × channel) → the active channel-defaults profile →
    /// <c>simhub_property</c> from
    /// Data/Telemetry.json. Either override level also forces the channel's scale to
    /// 1 — Telemetry.json's <c>simhub_scale</c> is calibrated for its own property, so
    /// inheriting it silently zeroed integer channels and saturated the percent ones
    /// (see <c>DashboardProfileStore.ResolveDefaultBinding</c>). A user whose source
    /// unit differs converts with a formula, e.g. <c>[MyPlugin.Boost0to1]*100</c>.</para>
    ///
    /// <para>All the dictionaries here are copy-on-write: the serial-read and
    /// tick threads walk them mid-apply (ApplyUserChannelMappings) and the save
    /// path serializes them, so every level is rebuilt and reference-swapped —
    /// never mutated in place.</para>
    /// </summary>
    internal sealed class ChannelMappingCoordinator
    {
        private readonly AzomPlugin _plugin;

        internal ChannelMappingCoordinator(AzomPlugin plugin)
        {
            _plugin = plugin;
        }

        /// <summary>
        /// Candidate dashboard keys (highest priority first):
        /// <c>wheel:&lt;name&gt;</c>, <c>file:&lt;filename&gt;:&lt;sha1-8&gt;</c>, <c>builtin:&lt;name&gt;</c>.
        /// The legacy <c>wheel:&lt;id&gt;</c> form trails the name key as a read fallback
        /// until <see cref="MigrateLegacyWheelKeys"/> rewrites stored mappings.
        /// Caller iterates; primary writer uses index 0.
        /// <paramref name="fallbackProfileName"/> stands in for the running profile's
        /// name when nothing is selected and no profile is live yet (the catalog synth
        /// resolves mappings on a profile it has not assigned).
        /// </summary>
        internal IReadOnlyList<string> GetActiveDashboardKeyCandidates(string? fallbackProfileName = null)
        {
            string profileName = _plugin.ActiveTelemetryProfileName;
            string mzdashPath = _plugin.ActiveTelemetryMzdashPath;

            // Cold launch before any selection → fall back to running profile name.
            if (string.IsNullOrEmpty(profileName) && string.IsNullOrEmpty(mzdashPath))
            {
                profileName = _plugin.TelemetrySender?.Profile?.Name ?? "";
                if (profileName.Length == 0) profileName = fallbackProfileName ?? "";
            }

            if (string.IsNullOrEmpty(profileName) && string.IsNullOrEmpty(mzdashPath))
                return Array.Empty<string>();

            var result = new List<string>(4);

            // 1) wheel:<name> — match selected name against configJson catalog
            if (!string.IsNullOrEmpty(profileName))
            {
                var state = _plugin.WheelStateForDiagnostics;
                if (state != null && state.EnabledDashboards != null)
                {
                    foreach (var entry in state.EnabledDashboards)
                    {
                        if (entry == null || entry.SlotName.Length == 0 || !entry.MatchesName(profileName)) continue;
                        result.Add(WheelDashboardKey.For(entry));
                        if (!string.IsNullOrEmpty(entry.Id))
                        {
                            string legacy = WheelDashboardKey.Prefix + entry.Id;
                            if (!result.Contains(legacy)) result.Add(legacy);
                        }
                        break;
                    }
                }
            }

            // 2) file:<filename>:<sha1>
            string? keyPath = mzdashPath;
            var dashCache = _plugin.DashCache;
            if (string.IsNullOrEmpty(keyPath) && dashCache != null && !string.IsNullOrEmpty(profileName))
                keyPath = dashCache.TryGetFolderFilePath(profileName);
            if (!string.IsNullOrEmpty(keyPath))
            {
                // keyPath is non-empty so profile.Name branch is unreachable.
                string fileKey = DashboardProfileStore.GetDashboardKey(keyPath, _plugin.TelemetrySender?.Profile!);
                if (!string.IsNullOrEmpty(fileKey) && !result.Contains(fileKey))
                    result.Add(fileKey);
            }

            // 3) builtin:<name>
            if (!string.IsNullOrEmpty(profileName))
            {
                string builtinKey = DashboardKey.Builtin(profileName);
                if (!result.Contains(builtinKey))
                    result.Add(builtinKey);
            }

            return result;
        }

        /// <summary>
        /// Live-rewire a channel's <see cref="ChannelDefinition.SimHubProperty"/> and
        /// scale in place; new values apply on the next telemetry frame. Safe while
        /// running.
        ///
        /// <para>An override drops the Telemetry.json scale (it is calibrated for the
        /// JSON property — see <c>DashboardProfileStore.ResolveDefaultBinding</c>). An
        /// EMPTY <paramref name="propertyPath"/> means revert-to-default and restores
        /// the channel's default binding, property AND scale, instead of blanking the
        /// property, which would leave the channel reading 0 until the next profile
        /// build.</para>
        /// </summary>
        internal void UpdateActive(string channelUrl, string propertyPath, TelemetrySender? sender = null)
        {
            var profile = (sender ?? _plugin.TelemetrySender)?.Profile;
            if (profile == null || string.IsNullOrEmpty(channelUrl)) return;
            string trimmed = (propertyPath ?? "").Trim();
            double scale = 1.0;
            if (trimmed.Length == 0
                && _plugin.DashProfileStore.TryResolveDefaultBinding(
                    channelUrl, out var defaultProperty, out var defaultScale))
            {
                trimmed = defaultProperty;
                scale = defaultScale;
            }
            foreach (var tier in profile.Tiers)
            {
                foreach (var ch in tier.Channels)
                {
                    if (!string.Equals(ch.Url, channelUrl, StringComparison.OrdinalIgnoreCase))
                        continue;
                    // Scale first — see ChannelDefinition.SimHubPropertyScale.
                    ch.SimHubPropertyScale = scale;
                    ch.SimHubProperty = trimmed;
                }
            }
        }

        /// <summary>Set or clear a per-channel SimHub property override. Defaults to the
        /// current wheel + active dashboard; the CM2 page passes its own page GUID +
        /// dashboard key + sender so its config is independent of the wheel's.</summary>
        internal void Set(string channelUrl, string propertyPath,
            Guid? pageGuid = null, string? fixedDashKey = null, TelemetrySender? sender = null)
        {
            if (string.IsNullOrEmpty(channelUrl)) return;
            MigrateLegacyWheelKeys();
            string dashKey;
            if (!string.IsNullOrEmpty(fixedDashKey))
            {
                dashKey = fixedDashKey!;
            }
            else
            {
                var candidates = GetActiveDashboardKeyCandidates();
                if (candidates.Count == 0) return;
                dashKey = candidates[0]; // write to the highest-priority key
            }

            // Device profile × dashboard × channel → SimHub property path.
            var owner = MappingOwner(pageGuid);
            if (owner == null) return; // no profile/page resolvable yet

            var oldMiddle = owner.Get();
            var newMiddle = oldMiddle != null
                ? new Dictionary<string, Dictionary<string, string>>(oldMiddle, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            var newInner = (newMiddle.TryGetValue(dashKey, out var oldInner) && oldInner != null)
                ? new Dictionary<string, string>(oldInner, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            string trimmed = (propertyPath ?? "").Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                newInner.Remove(channelUrl);
                // Tidy: drop empty inner dict so the JSON doesn't accumulate
                // empty objects after every reset-to-default.
                if (newInner.Count == 0) newMiddle.Remove(dashKey);
                else newMiddle[dashKey] = newInner;
            }
            else
            {
                newInner[channelUrl] = trimmed;
                newMiddle[dashKey] = newInner;
            }

            owner.Set(newMiddle);

            // Live-rewire the matching channel on the target sender's profile so the
            // next frame uses the new property. No tier-def restart. A CM2 write for a
            // dashboard the CM2 isn't showing (DjsonImport) must not touch its live channels.
            if (pageGuid != AzomPlugin.Cm2PageGuid
                || string.Equals(dashKey, _plugin.Cm2MappingDashKey, StringComparison.OrdinalIgnoreCase))
                UpdateActive(channelUrl, trimmed, sender);

            _plugin.SaveSettings();
        }

        /// <summary>Copy of <paramref name="middle"/> with the <paramref name="from"/> bucket
        /// merged into <paramref name="to"/> (entries already under <paramref name="to"/> win)
        /// and removed. COW: <paramref name="middle"/> is never mutated.</summary>
        internal static Dictionary<string, Dictionary<string, string>> MoveBucket(
            Dictionary<string, Dictionary<string, string>> middle, string from, string to)
        {
            var next = new Dictionary<string, Dictionary<string, string>>(middle, StringComparer.OrdinalIgnoreCase);
            if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)
                || !next.TryGetValue(from, out var moving)) return next;
            next.Remove(from);
            var merged = next.TryGetValue(to, out var existing) && existing != null
                ? new Dictionary<string, string>(existing, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (moving != null)
                foreach (var ch in moving)
                    if (!merged.ContainsKey(ch.Key)) merged[ch.Key] = ch.Value;
            if (merged.Count > 0) next[to] = merged;
            else next.Remove(to);
            return next;
        }

        /// <summary>Clear all per-channel overrides for a page + its dashboard key(s).
        /// Defaults to the current wheel page across all candidate keys.
        /// COW like <see cref="Set"/> — readers walk these dicts on the
        /// serial-read/tick threads.</summary>
        internal void ClearCurrentDashboard(Guid? pageGuid = null, string? fixedDashKey = null)
        {
            MigrateLegacyWheelKeys();
            var owner = MappingOwner(pageGuid);
            var middle = owner?.Get();
            if (owner == null || middle == null) return;

            var newMiddle = new Dictionary<string, Dictionary<string, string>>(middle, StringComparer.OrdinalIgnoreCase);
            bool changed = false;
            if (!string.IsNullOrEmpty(fixedDashKey))
            {
                if (newMiddle.Remove(fixedDashKey!)) changed = true;
            }
            else
            {
                foreach (var key in GetActiveDashboardKeyCandidates())
                    if (newMiddle.Remove(key)) changed = true;
            }
            if (!changed) return;

            owner.Set(newMiddle);
            _plugin.SaveSettings();
        }

        /// <summary>Accessor pair over the device profile that owns a page's mappings.</summary>
        private sealed class MappingStore
        {
            public readonly Func<Dictionary<string, Dictionary<string, string>>?> Get;
            public readonly Action<Dictionary<string, Dictionary<string, string>>> Set;
            public MappingStore(Func<Dictionary<string, Dictionary<string, string>>?> get,
                Action<Dictionary<string, Dictionary<string, string>>> set) { Get = get; Set = set; }
        }

        /// <summary>The CM2 dash store's current profile for <see cref="AzomPlugin.Cm2PageGuid"/>,
        /// else the wheel store's (the attached wheel when <paramref name="pageGuid"/> is null).</summary>
        private MappingStore? MappingOwner(Guid? pageGuid)
        {
            var dp = _plugin.DeviceProfiles;
            if (dp == null) return null;
            if (pageGuid == AzomPlugin.Cm2PageGuid)
            {
                var dash = dp.DashProfileFor(AzomPlugin.Cm2PageGuid);
                return dash == null ? null : new MappingStore(() => dash.ChannelMappings, d => dash.ChannelMappings = d);
            }
            var wheel = pageGuid.HasValue
                ? dp.WheelStore(pageGuid.Value, seed: true)?.CurrentProfile
                : dp.ActiveWheelProfile;
            return wheel == null ? null : new MappingStore(() => wheel.ChannelMappings, d => wheel.ChannelMappings = d);
        }

        /// <summary>Read-only view of a page's mappings (see <see cref="MappingOwner"/>).</summary>
        internal Dictionary<string, Dictionary<string, string>>? MappingsFor(Guid? pageGuid)
            => MappingOwner(pageGuid)?.Get();

        /// <summary>Every profile in a page's store: the CM2 dash store for
        /// <see cref="AzomPlugin.Cm2PageGuid"/>, else that wheel page's store. Empty when
        /// the store can't be built (off the UI thread before it exists).</summary>
        private IEnumerable<MappingStore> AllMappingOwners(Guid pageGuid)
        {
            var dp = _plugin.DeviceProfiles;
            if (dp == null) yield break;
            if (pageGuid == AzomPlugin.Cm2PageGuid)
            {
                var store = dp.DashStore(pageGuid, seed: true);
                if (store == null) yield break;
                foreach (var p in store.Profiles)
                    if (p != null)
                        yield return new MappingStore(() => p.ChannelMappings, d => p.ChannelMappings = d);
                yield break;
            }
            var wheels = dp.WheelStore(pageGuid, seed: true);
            if (wheels == null) yield break;
            foreach (var p in wheels.Profiles)
                if (p != null)
                    yield return new MappingStore(() => p.ChannelMappings, d => p.ChannelMappings = d);
        }

        /// <summary>
        /// Install one dashboard's channel mappings under <paramref name="dashKey"/> in
        /// EVERY profile of a page's store — the dashboard on the device is the same
        /// for every game, so its mappings must be too.
        ///
        /// <para><paramref name="previous"/> null: a fresh install, and whatever the
        /// bucket held belonged to a different dashboard of the same name, so it is
        /// replaced outright. Non-null: what an earlier import of this dashboard wrote,
        /// for a 3-way merge — a channel whose value still equals the earlier import
        /// takes the new value (or goes, if the new bundle dropped it); one the user
        /// edited or added since keeps the user's value.</para>
        ///
        /// <para>COW like <see cref="Set"/>. Returns the number of profiles written.</para>
        /// </summary>
        internal int ImportDashboardMappings(Guid pageGuid, string dashKey,
            IReadOnlyDictionary<string, string> mappings, IReadOnlyDictionary<string, string>? previous)
        {
            if (string.IsNullOrEmpty(dashKey) || mappings == null) return 0;
            int written = 0;
            foreach (var owner in AllMappingOwners(pageGuid))
            {
                var oldMiddle = owner.Get();
                var newMiddle = oldMiddle != null
                    ? new Dictionary<string, Dictionary<string, string>>(oldMiddle, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                newMiddle.TryGetValue(dashKey, out var oldInner);
                var inner = MergeImported(oldInner, mappings, previous);
                if (inner.Count > 0) newMiddle[dashKey] = inner;
                else newMiddle.Remove(dashKey);
                owner.Set(newMiddle);
                written++;
            }
            if (written == 0) return 0;
            ReResolveAll();
            _plugin.SaveSettings();
            return written;
        }

        private static Dictionary<string, string> MergeImported(Dictionary<string, string>? current,
            IReadOnlyDictionary<string, string> incoming, IReadOnlyDictionary<string, string>? previous)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (previous == null || current == null)
            {
                foreach (var kv in incoming)
                    if (!string.IsNullOrWhiteSpace(kv.Value)) result[kv.Key] = kv.Value.Trim();
                return result;
            }
            var prev = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in previous) prev[kv.Key] = kv.Value;
            // Keep what the user owns: entries they added, and entries they changed
            // away from what was imported.
            foreach (var kv in current)
            {
                bool untouched = prev.TryGetValue(kv.Key, out var was)
                    && string.Equals(was?.Trim(), kv.Value?.Trim(), StringComparison.Ordinal);
                if (!untouched) result[kv.Key] = kv.Value!;
            }
            foreach (var kv in incoming)
            {
                if (string.IsNullOrWhiteSpace(kv.Value) || result.ContainsKey(kv.Key)) continue;
                // Imported before and reset to default since: the user's choice stands.
                if (prev.ContainsKey(kv.Key) && !current.ContainsKey(kv.Key)) continue;
                result[kv.Key] = kv.Value.Trim();
            }
            return result;
        }

        /// <summary>
        /// Rewrite legacy <c>wheel:&lt;id&gt;</c> mapping keys on the attached wheel's
        /// current profile to <c>wheel:&lt;name&gt;</c> (see <see cref="WheelDashboardKey"/>).
        /// Needs the wheel's configJson state to map id → name; a no-op until it arrives,
        /// and idempotent after. Entries already under the name key win over legacy ones.
        /// COW like <see cref="Set"/>. Returns true when anything changed.
        /// </summary>
        internal bool MigrateLegacyWheelKeys()
        {
            var state = _plugin.WheelStateForDiagnostics;
            var profile = _plugin.DeviceProfiles?.ActiveWheelProfile;
            var middle = profile?.ChannelMappings;
            if (state == null || profile == null || middle == null || middle.Count == 0) return false;

            Dictionary<string, Dictionary<string, string>>? newMiddle = null;
            int migrated = 0;
            foreach (var kv in middle)
            {
                var match = WheelDashboardKey.Resolve(state, kv.Key, includeDisabled: true);
                if (match == null || match.SlotName.Length == 0) continue;
                string canonical = WheelDashboardKey.For(match);
                if (string.Equals(canonical, kv.Key, StringComparison.OrdinalIgnoreCase)) continue;

                newMiddle ??= new Dictionary<string, Dictionary<string, string>>(middle, StringComparer.OrdinalIgnoreCase);
                var merged = newMiddle.TryGetValue(canonical, out var existing) && existing != null
                    ? new Dictionary<string, string>(existing, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (kv.Value != null)
                    foreach (var ch in kv.Value)
                        if (!merged.ContainsKey(ch.Key)) merged[ch.Key] = ch.Value;
                newMiddle.Remove(kv.Key);
                newMiddle[canonical] = merged;
                migrated++;
            }
            if (newMiddle == null) return false;

            profile.ChannelMappings = newMiddle;
            MozaLog.Info($"[AZOM] Migrated {migrated} legacy wheel:<id> channel-mapping key(s) to wheel:<name>");
            _plugin.PersistSettings();
            return true;
        }

        // ===== Master channel mapper: the channel-defaults profile =====
        // Layer 2 of the mapping resolution — per-dashboard overrides above still
        // win, Telemetry.json's simhub_property is below. Stored on the active
        // MozaChannelDefaultsProfile, a store of its own that is independent of the
        // device profiles; DashboardProfileStore holds the live snapshot the profile
        // builders read. That snapshot is a single static, so every push republishes
        // the CURRENT set — see PushProfileDefaults' call sites in ProfileCoordinator.

        /// <summary>The channel-defaults profile in force. Null before the store has
        /// initialised.</summary>
        private MozaChannelDefaultsProfile? ActiveProfile
            => _plugin.Settings?.ChannelDefaultsStore?.CurrentProfile;

        /// <summary>Publish the active channel-defaults profile into the dashboard
        /// profile store so subsequent profile builds resolve against it. Must run on
        /// every switch — the published snapshot is global, the source is not.</summary>
        internal void PushProfileDefaults()
            => DashboardProfileStore.SetDefaultOverrides(ActiveProfile?.Mappings);

        /// <summary>Set or clear one channel's default mapping on the active
        /// channel-defaults profile. An empty property removes the entry (revert to the
        /// Telemetry.json default) — same semantics as <see cref="Set"/>. COW like the
        /// per-dashboard map: the tick and serial-read threads read the store's
        /// snapshot, so build fresh and swap.</summary>
        internal void SetProfileDefault(string channelUrl, string propertyPath)
        {
            if (string.IsNullOrEmpty(channelUrl)) return;
            var profile = ActiveProfile;
            if (profile == null) return;

            var old = profile.Mappings;
            var next = old != null
                ? new Dictionary<string, string>(old, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            string trimmed = (propertyPath ?? "").Trim();
            if (trimmed.Length == 0) next.Remove(channelUrl);
            else next[channelUrl] = trimmed;

            profile.Mappings = next;
            PushProfileDefaults();
            _plugin.SaveSettings();
        }

        /// <summary>Drop every default override on the active channel-defaults profile —
        /// all its channels revert to their Telemetry.json values. Other profiles in the
        /// store are untouched.</summary>
        internal void ClearProfileDefaults()
        {
            var profile = ActiveProfile;
            if (profile == null) return;
            if (profile.Mappings == null || profile.Mappings.Count == 0)
                return;
            profile.Mappings =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            PushProfileDefaults();
            _plugin.SaveSettings();
        }

        /// <summary>Rebind both display pipelines' live channels to the current
        /// default + per-dashboard resolution. Wire-neutral (only each channel's
        /// SimHubProperty changes; the frame builder reads it live per frame), so a
        /// changed global default reaches the screen without a telemetry restart.
        /// No-ops on a sender whose wheel hasn't committed a catalog generation —
        /// there the change lands on the next profile build.</summary>
        internal void ReResolveAll()
        {
            try { _plugin.TelemetrySender?.ReResolveActiveDashboardMappings(); } catch { }
            try { _plugin.Cm2Sender?.ReResolveActiveDashboardMappings(); } catch { }
        }
    }
}
