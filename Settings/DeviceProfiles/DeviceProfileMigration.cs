using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Azom.Devices;
using Azom.Devices.Extensions;
using Azom.Devices.StalksTruckSim;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Azom.Settings
{
    /// <summary>
    /// Splits the device-page settings off the main <see cref="MozaProfile"/> store
    /// into one profile store per device page (<see cref="DeviceProfileRegistry"/>).
    ///
    /// <para>Every device store gets a copy of each legacy profile with the SAME
    /// ProfileId / Name / GameCode / CarChoice, and the main store's own game-link
    /// state (LastGameProfiles, activeProfileId, switching mode) verbatim — so the
    /// game that picked "X" on the main tab picks "X" on every device page.</para>
    ///
    /// <para>The legacy fields stay serialized on <see cref="MozaProfile"/> (a
    /// downgraded build still reads them) but nothing at runtime reads them again.
    /// A trimmed snapshot of them (<see cref="AzomPluginSettings.LegacyDeviceProfileSnapshot"/>)
    /// seeds any device first seen after the split, so it gets the profiles it would
    /// have had before.</para>
    /// </summary>
    internal static class DeviceProfileMigration
    {
        // Legacy MozaProfile fields that belong to a device page.
        private static readonly HashSet<string> DeviceFieldNames = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(MozaProfile.WheelTelemetryMode), nameof(MozaProfile.WheelKnobLedMode),
            nameof(MozaProfile.WheelButtonsLedMode), nameof(MozaProfile.WheelRpmBrightness),
            nameof(MozaProfile.WheelButtonsBrightness), nameof(MozaProfile.WheelFlagsBrightness),
            nameof(MozaProfile.WheelRpmIndicatorMode), nameof(MozaProfile.WheelRpmDisplayMode),
            nameof(MozaProfile.WheelESRpmBrightness),
            nameof(MozaProfile.WheelRpmColors), nameof(MozaProfile.WheelRpmBlinkColors),
            nameof(MozaProfile.WheelButtonColors), nameof(MozaProfile.WheelButtonDefaultDuringTelemetry),
            nameof(MozaProfile.WheelFlagColors), nameof(MozaProfile.WheelIdleColor),
            nameof(MozaProfile.WheelESRpmColors), nameof(MozaProfile.WheelKnobPrimaryColors),
            nameof(MozaProfile.WheelKnobRingColors), nameof(MozaProfile.WheelKnobRingBrightness),
            nameof(MozaProfile.WheelKnobDefaultDuringTelemetry), nameof(MozaProfile.WheelKnobStaticTimeoutMs),

            nameof(MozaProfile.DashRpmBrightness), nameof(MozaProfile.DashFlagsBrightness),
            nameof(MozaProfile.DashDisplayBrightness), nameof(MozaProfile.DashDisplayStandbyMin),
            nameof(MozaProfile.DashDisplayRotation), nameof(MozaProfile.DashRpmIndicatorMode),
            nameof(MozaProfile.DashRpmDisplayMode), nameof(MozaProfile.DashFlagsIndicatorMode),
            nameof(MozaProfile.DashRpmColors), nameof(MozaProfile.DashRpmBlinkColors),
            nameof(MozaProfile.DashFlagColors),

            nameof(MozaProfile.TelemetryDashboardKey), nameof(MozaProfile.WheelOverridesByPageGuid),
            nameof(MozaProfile.TelemetryChannelMappings), nameof(MozaProfile.Fsr1DashboardMappings),
            nameof(MozaProfile.Cm1FieldMappings),

            nameof(MozaProfile.BaseAmbientBrightness), nameof(MozaProfile.BaseAmbientStandbyMode),
            nameof(MozaProfile.BaseAmbientIndicatorState), nameof(MozaProfile.BaseAmbientSleepMode),
            nameof(MozaProfile.BaseAmbientSleepTimeout), nameof(MozaProfile.BaseAmbientStartupColor),
            nameof(MozaProfile.BaseAmbientShutdownColor), nameof(MozaProfile.BaseAmbientIdleColorsConstant),
            nameof(MozaProfile.BaseAmbientIdleColorsBreath), nameof(MozaProfile.BaseAmbientSleepColors),
            nameof(MozaProfile.BaseAmbientStandbyIntervals), nameof(MozaProfile.BaseAmbientSleepBreathInterval),
        };

        // MozaProfile's own properties. Any other key on a serialized profile is
        // SimHub's ProfileBase state (ProfileId, Name, GameCode, CarChoice, ...) and
        // is carried to the device profile verbatim.
        private static readonly HashSet<string> MozaProfileOwnNames = OwnPropertyNames(typeof(MozaProfile));

        private static HashSet<string> OwnPropertyNames(Type type) => new HashSet<string>(
            type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(p => p.Name),
            StringComparer.Ordinal);

        private static JsonSerializer Serializer => JsonSerializer.CreateDefault();

        /// <summary>
        /// One-shot split. Runs before the profile system initialises. Creates a store
        /// for every device the user's data or SimHub's device roster mentions; anything
        /// else is seeded from the snapshot when first seen.
        /// </summary>
        internal static void Run(AzomPluginSettings settings)
        {
            if (settings == null || settings.DeviceProfilesSplit) return;
            settings.DeviceProfilesSplit = true;

            var main = settings.ProfileStore;
            if (main == null || main.Profiles.Count == 0)
            {
                MozaLog.Info("[AZOM] Device profile split: no legacy profiles — nothing to migrate");
                return;
            }

            var snapshot = BuildSnapshot(main);
            settings.LegacyDeviceProfileSnapshot = snapshot;

            var legacy = ReadLegacyProfiles(snapshot);
            var registry = settings.DeviceProfiles ??= new DeviceProfileRegistry();

            var wheels = new Dictionary<Guid, MozaWheelProfileStore>(registry.Wheels ?? new Dictionary<Guid, MozaWheelProfileStore>());
            var bases = new Dictionary<Guid, MozaBaseDeviceProfileStore>(registry.Bases ?? new Dictionary<Guid, MozaBaseDeviceProfileStore>());
            var dashes = new Dictionary<Guid, MozaDashProfileStore>(registry.Dashes ?? new Dictionary<Guid, MozaDashProfileStore>());

            var found = Discover(settings, legacy);
            foreach (var g in found.Wheels)
                if (!wheels.ContainsKey(g)) wheels[g] = BuildWheelStore(snapshot, g);
            foreach (var g in found.Bases)
                if (!bases.ContainsKey(g)) bases[g] = BuildStore<MozaBaseDeviceProfileStore, MozaBaseDeviceProfile>(snapshot, ToAmbient);
            foreach (var g in found.Dashes)
                if (!dashes.ContainsKey(g)) dashes[g] = BuildDashStore(snapshot, g);

            registry.Wheels = wheels;
            registry.Bases = bases;
            registry.Dashes = dashes;

            MozaLog.Info($"[AZOM] Device profile split: {main.Profiles.Count} profile(s) cloned into "
                         + $"{wheels.Count} wheel, {bases.Count} wheelbase, {dashes.Count} dash store(s)");
        }

        /// <summary>
        /// One-shot: move what was still on the main profiles (pedals, handbrake, shifters,
        /// AB9, S12, motion, stalks, and the base / mBooster settings not yet on their own
        /// page) into one list per device. Each list gets the main list's profiles and game
        /// links, or a single Default when the device's settings never differed. Settings
        /// already on a wheelbase or mBooster page stay as they are. The main list is left
        /// untouched as the rollback copy, and seeds a base first seen later.
        /// </summary>
        internal static void SplitMain(AzomPluginSettings settings)
        {
            if (settings == null || settings.MainProfilesSplit) return;
            settings.MainProfilesSplit = true;

            var registry = settings.DeviceProfiles ??= new DeviceProfileRegistry();
            var main = MainJson(settings);

            registry.Pedals ??= BuildStore<MozaPedalsProfileStore, MozaPedalsProfile>(main, FromMain<MozaPedalsProfile>, reduce: true);
            registry.Handbrake ??= BuildStore<MozaHandbrakeProfileStore, MozaHandbrakeProfile>(main, FromMain<MozaHandbrakeProfile>, reduce: true);
            registry.Hgp ??= BuildStore<MozaHgpProfileStore, MozaHgpProfile>(main, FromMain<MozaHgpProfile>, reduce: true);
            registry.Sgp ??= BuildStore<MozaSgpProfileStore, MozaSgpProfile>(main, FromMain<MozaSgpProfile>, reduce: true);
            registry.Ab9 ??= BuildStore<MozaAb9ProfileStore, MozaAb9Profile>(main, FromMain<MozaAb9Profile>, reduce: true);
            registry.PedalHaptics ??= BuildStore<MozaPedalHapticsProfileStore, MozaPedalHapticsProfile>(main, FromMain<MozaPedalHapticsProfile>, reduce: true);
            registry.Motion ??= BuildStore<MozaMotionProfileStore, MozaMotionProfile>(main, FromMain<MozaMotionProfile>, reduce: true);
            // A main profile without its own took the plugin-wide ones.
            registry.Stalks ??= BuildStore<MozaStalksProfileStore, MozaStalksProfile>(main, l => new MozaStalksProfile
            {
                StalksMode = l.StalksMode ?? settings.StalksMode,
                StalksTruckSim = (l.StalksTruckSim ?? settings.StalksTruckSim)?.Clone() ?? new StalkTruckSimSettings(),
            }, reduce: true);

            var mBoosterPage = Guid.Parse(MozaDeviceConstants.MBoosterShakeItGuid);
            var mBoosters = new Dictionary<Guid, MozaMBoosterDeviceProfileStore>(
                registry.MBoosters ?? new Dictionary<Guid, MozaMBoosterDeviceProfileStore>());
            if (!settings.MBoosterSettingsOnDevicePage || !mBoosters.ContainsKey(mBoosterPage))
                mBoosters[mBoosterPage] = BuildStore<MozaMBoosterDeviceProfileStore, MozaMBoosterDeviceProfile>(main,
                    l => new MozaMBoosterDeviceProfile { MBoosterSettings = DeviceProfileCopy.MBooster(l.MBoosterSettings) },
                    reduce: true);
            registry.MBoosters = mBoosters;

            var bases = new Dictionary<Guid, MozaBaseDeviceProfileStore>(
                registry.Bases ?? new Dictionary<Guid, MozaBaseDeviceProfileStore>());
            var onPage = settings.BaseTabDevicePages ?? new List<Guid>();
            SplitFfbReferences(settings, bases.Keys, onPage);
            foreach (var page in bases.Keys.ToList())
            {
                if (onPage.Contains(page)) AddMainLfe(settings.ProfileStore, bases[page]);
                else
                {
                    // The list held ambient LED values only, and those are per page now.
                    if (bases[page].CurrentProfile is MozaBaseDeviceProfile held)
                        settings.EditPage(page, p => p.BaseAmbient ??= BaseAmbientSettings.FromProfile(held));
                    bases[page] = BuildBaseStore(settings, page);
                }
            }
            registry.Bases = bases;

            MozaLog.Info($"[AZOM] Main profile split ({settings.ProfileStore?.Profiles.Count ?? 0} profile(s)): "
                         + $"pedals {registry.Pedals.Profiles.Count}, handbrake {registry.Handbrake.Profiles.Count}, "
                         + $"HGP {registry.Hgp.Profiles.Count}, SGP {registry.Sgp.Profiles.Count}, AB9 {registry.Ab9.Profiles.Count}, "
                         + $"S12 {registry.PedalHaptics.Profiles.Count}, motion {registry.Motion.Profiles.Count}, "
                         + $"stalks {registry.Stalks.Profiles.Count}, mBooster {mBoosters[mBoosterPage].Profiles.Count}, "
                         + $"wheelbases {string.Join("/", bases.Values.Select(b => b.Profiles.Count))}");
        }

        private static JObject MainJson(AzomPluginSettings settings)
        {
            var main = settings.ProfileStore;
            if (main == null || main.Profiles.Count == 0)
            {
                main = new MozaProfileStore();
                main.Profiles.Add(new MozaProfile { Name = DefaultName, ProfileId = Guid.NewGuid() });
            }
            return JObject.FromObject(main, Serializer);
        }

        private const string DefaultName = "Default";

        private static TProfile FromMain<TProfile>(MozaProfile l) where TProfile : class, new()
        {
            var p = new TProfile();
            SettingsCopy.SameNamed(l, p, keepDefaults: true);
            return p;
        }

        // The LFE effects stayed on the main profiles while a page held the Base tab's settings.
        private static void AddMainLfe(MozaProfileStore? main, MozaBaseDeviceProfileStore store)
        {
            if (main == null) return;
            void Copy(MozaProfile from, MozaBaseDeviceProfile to)
            {
                to.BaseLfe = from.BaseLfe?.Clone() ?? new BaseLfeSettings();
                to.BaseLfePresetName = from.BaseLfePresetName ?? "";
            }
            // A base profile with no twin played whatever the main list had active.
            if (main.CurrentProfile is MozaProfile current)
                foreach (var p in store.Profiles) Copy(current, p);
            var targets = store.Profiles.ToList();
            foreach (var pair in ProfileTwins.Pair(main.Profiles, targets, _ => true, _ => new MozaBaseDeviceProfile(), out _))
                Copy(pair.Key, pair.Value);
        }

        // Each list's Game FFB Strength was set for a base: the main list's entry goes to
        // every list built from it, and stays for a base first seen later.
        private static void SplitFfbReferences(AzomPluginSettings settings, IEnumerable<Guid> bases, List<Guid> onPage)
        {
            var known = new Dictionary<Guid, FfbBaseReference>(settings.FfbStrengthBases ?? new Dictionary<Guid, FfbBaseReference>());
            if (!known.TryGetValue(Guid.Empty, out var main)
                && !(onPage.Count > 0 && known.TryGetValue(onPage[0], out main))) return;
            known[Guid.Empty] = main;
            foreach (var page in bases)
                if (!onPage.Contains(page)) known[page] = main;
            settings.FfbStrengthBases = known;
        }

        /// <summary>
        /// One-shot for installs split by a build that copied the wheel's dashboard key
        /// into the CM2 dash profiles: clear those keys so each CM2 profile takes the
        /// CM2's own pick instead. Nothing ever wrote a CM2 pick to a profile before
        /// this, so no user choice is lost.
        /// </summary>
        internal static void ResetCm2DashboardKeys(AzomPluginSettings settings)
        {
            if (settings == null || settings.Cm2DashboardKeysReset) return;
            settings.Cm2DashboardKeysReset = true;
            var dashes = settings.DeviceProfiles?.Dashes;
            if (dashes == null
                || !dashes.TryGetValue(global::Azom.AzomPlugin.Cm2PageGuid, out var store)
                || store == null) return;
            int cleared = 0;
            foreach (var p in store.Profiles)
            {
                if (p == null || string.IsNullOrEmpty(p.TelemetryDashboardKey)) continue;
                p.TelemetryDashboardKey = null;
                cleared++;
            }
            if (cleared > 0)
                MozaLog.Info($"[AZOM] Cleared {cleared} CM2 profile dashboard key(s) copied from the wheel");
        }

        /// <summary>
        /// Move each CM2 profile's legacy single mapping bucket
        /// (<see cref="global::Azom.AzomPlugin.Cm2LegacyDashKey"/>) under the dashboard
        /// that profile resolves to — its own pick, else the plugin-wide
        /// <see cref="AzomPluginSettings.Cm2SelectedDashboard"/>, the same fallback
        /// <c>AzomPlugin.Cm2MappingDashKey</c> reads with. Pickless profiles keep the bucket
        /// until a pick exists. Entries already under the dashboard key win. Idempotent;
        /// copy-on-write (the tick threads walk these dicts). Returns true when anything moved.
        /// </summary>
        internal static bool MigrateCm2MappingKeys(AzomPluginSettings settings)
        {
            var dashes = settings?.DeviceProfiles?.Dashes;
            if (dashes == null
                || !dashes.TryGetValue(global::Azom.AzomPlugin.Cm2PageGuid, out var store)
                || store == null) return false;
            string legacyKey = global::Azom.AzomPlugin.Cm2LegacyDashKey;
            string fallback = settings!.Cm2SelectedDashboard ?? "";
            int moved = 0;
            foreach (var p in store.Profiles)
            {
                var middle = p?.ChannelMappings;
                if (middle == null || !middle.ContainsKey(legacyKey)) continue;
                string? target = Telemetry.Dashboard.WheelDashboardKey.IsWheelKey(p!.TelemetryDashboardKey)
                    ? p.TelemetryDashboardKey
                    : fallback.Length > 0 ? Telemetry.Dashboard.WheelDashboardKey.Prefix + fallback : null;
                if (target == null) continue;
                p.ChannelMappings = Telemetry.ChannelMappingCoordinator.MoveBucket(middle, legacyKey, target);
                moved++;
            }
            if (moved > 0)
                MozaLog.Info($"[AZOM] Moved {moved} CM2 profile(s)' shared channel mappings under their selected dashboard");
            return moved > 0;
        }

        // ===== Store construction (also used for late devices) =====

        internal static MozaWheelProfileStore BuildWheelStore(JObject? snapshot, Guid pageGuid) =>
            BuildStore<MozaWheelProfileStore, MozaWheelProfile>(snapshot, l => ToWheel(l, pageGuid));

        /// <summary>A wheelbase list from the main profiles. Also takes the page's ambient
        /// LED settings over from them when it has none.</summary>
        internal static MozaBaseDeviceProfileStore BuildBaseStore(AzomPluginSettings settings, Guid page)
        {
            if (settings.ProfileStore?.CurrentProfile is MozaProfile current)
                settings.EditPage(page, p => p.BaseAmbient ??= BaseAmbientSettings.FromProfile(ToAmbient(current)));
            return BuildStore<MozaBaseDeviceProfileStore, MozaBaseDeviceProfile>(MainJson(settings), l =>
            {
                l.SeedBaselineFromFlatFields(settings);
                BaseTabFields.ResetIfZeroed(l);
                var p = new MozaBaseDeviceProfile
                {
                    BaseLfe = l.BaseLfe?.Clone() ?? new BaseLfeSettings(),
                    BaseLfePresetName = l.BaseLfePresetName ?? "",
                };
                BaseTabFields.Copy(l, p);
                return p;
            }, reduce: true);
        }

        internal static MozaDashProfileStore BuildDashStore(JObject? snapshot, Guid pageGuid) =>
            BuildStore<MozaDashProfileStore, MozaDashProfile>(snapshot, l => ToDash(l, pageGuid));

        /// <summary>A deep copy of a device store: same profiles, ids and game links.</summary>
        internal static TStore CloneStore<TStore>(TStore source) where TStore : class, new()
        {
            try
            {
                var ser = Serializer;
                var copy = JObject.FromObject(source, ser).ToObject<TStore>(ser);
                if (copy != null) return copy;
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Device profile copy failed for {typeof(TStore).Name} — starting from Default: {ex.Message}");
            }
            return new TStore();
        }

        private static TStore BuildStore<TStore, TProfile>(JObject? snapshot, Func<MozaProfile, TProfile> convert,
            bool reduce = false)
            where TStore : class, new()
            where TProfile : class, new()
        {
            if (snapshot?["Profiles"] is JArray profiles && profiles.Count > 0)
            {
                try
                {
                    var ser = Serializer;
                    var storeJ = new JObject();
                    foreach (var prop in snapshot.Properties())
                        if (prop.Name != "Profiles") storeJ[prop.Name] = prop.Value.DeepClone();

                    var arr = new JArray();
                    foreach (var token in profiles)
                    {
                        if (!(token is JObject pj)) continue;
                        var legacy = pj.ToObject<MozaProfile>(ser);
                        if (legacy == null) continue;
                        var dj = JObject.FromObject(convert(legacy)!, ser);
                        // Same identity + game binding as the legacy profile.
                        foreach (var prop in pj.Properties())
                            if (!MozaProfileOwnNames.Contains(prop.Name))
                                dj[prop.Name] = prop.Value.DeepClone();
                        arr.Add(dj);
                    }
                    if (reduce && arr.Count > 1 && MergeIdentical<TProfile>(arr) is JObject one)
                    {
                        arr = new JArray { one };
                        storeJ = new JObject
                        {
                            ["ProfileSwitchingMode"] = storeJ["ProfileSwitchingMode"],
                            ["activeProfileId"] = one["ProfileId"]!.DeepClone(),
                        };
                    }
                    storeJ["Profiles"] = arr;
                    var store = storeJ.ToObject<TStore>(ser);
                    if (store != null) return store;
                }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM] Device profile clone failed for {typeof(TStore).Name} — starting from Default: {ex.Message}");
                }
            }
            return new TStore();
        }

        /// <summary>
        /// One Default profile for every game when no setting holds two different values
        /// across <paramref name="profiles"/>; null when any does. An unset value (-1 /
        /// null) isn't a difference: it kept whatever the previous profile had applied.
        /// </summary>
        private static JObject? MergeIdentical<TProfile>(JArray profiles) where TProfile : class, new()
        {
            var merged = JObject.FromObject(new TProfile(), Serializer);
            foreach (var name in OwnPropertyNames(typeof(TProfile)))
            {
                var unset = merged[name];
                if (unset == null) continue;
                bool hasUnset = unset.Type == JTokenType.Null || (unset.Type == JTokenType.Integer && (long)unset < 0);
                JToken? held = null;
                foreach (var p in profiles)
                {
                    var v = p[name];
                    if (v == null || (hasUnset && JToken.DeepEquals(v, unset))) continue;
                    if (held != null && !JToken.DeepEquals(held, v)) return null;
                    held = v;
                }
                if (held != null) merged[name] = held.DeepClone();
            }
            merged["Name"] = DefaultName;
            merged["ProfileId"] = Guid.NewGuid();
            return merged;
        }

        // ===== Legacy → device field mapping =====

        private static int Eff(int overlay, int baseline) => overlay >= 0 ? overlay : baseline;

        /// <summary>A wheel's effective values, resolved exactly as the old
        /// overlay-over-baseline apply did (HardwareApplier.Eff / EffArr).</summary>
        internal static MozaWheelProfile ToWheel(MozaProfile l, Guid pageGuid)
        {
            WheelOverride? ov = null;
            l.WheelOverridesByPageGuid?.TryGetValue(pageGuid, out ov);

            var p = new MozaWheelProfile
            {
                WheelTelemetryMode     = Eff(ov?.WheelTelemetryMode ?? -1, l.WheelTelemetryMode),
                WheelKnobLedMode       = Eff(ov?.WheelKnobLedMode ?? -1, l.WheelKnobLedMode),
                WheelButtonsLedMode    = Eff(ov?.WheelButtonsLedMode ?? -1, l.WheelButtonsLedMode),
                WheelRpmIndicatorMode  = Eff(ov?.WheelRpmIndicatorMode ?? -1, l.WheelRpmIndicatorMode),
                WheelRpmDisplayMode    = Eff(ov?.WheelRpmDisplayMode ?? -1, l.WheelRpmDisplayMode),

                // Inputs were overlay-only.
                WheelPaddlesMode = ov?.WheelPaddlesMode ?? -1,
                WheelClutchPoint = ov?.WheelClutchPoint ?? -1,
                WheelKnobMode    = ov?.WheelKnobMode ?? -1,
                WheelStickMode   = ov?.WheelStickMode ?? -1,
                WheelKnobSignalModes = DeviceProfileCopy.Arr(ov?.WheelKnobSignalModes),

                WheelRpmColors         = DeviceProfileCopy.Arr(ov?.WheelRpmColors ?? l.WheelRpmColors),
                WheelRpmBlinkColors    = DeviceProfileCopy.Arr(ov?.WheelRpmBlinkColors ?? l.WheelRpmBlinkColors),
                WheelButtonColors      = DeviceProfileCopy.Arr(ov?.WheelButtonColors ?? l.WheelButtonColors),
                WheelFlagColors        = DeviceProfileCopy.Arr(ov?.WheelFlagColors ?? l.WheelFlagColors),
                WheelIdleColor         = DeviceProfileCopy.Arr(ov?.WheelIdleColor ?? l.WheelIdleColor),
                WheelESRpmColors       = DeviceProfileCopy.Arr(ov?.WheelESRpmColors ?? l.WheelESRpmColors),
                WheelKnobPrimaryColors = DeviceProfileCopy.Arr(ov?.WheelKnobPrimaryColors ?? l.WheelKnobPrimaryColors),
                WheelKnobRingColors    = DeviceProfileCopy.Arr(ov?.WheelKnobRingColors ?? l.WheelKnobRingColors),
                WheelKnobDefaultDuringTelemetry = ov?.WheelKnobDefaultDuringTelemetry ?? l.WheelKnobDefaultDuringTelemetry,
                WheelKnobStaticTimeoutMs = Eff(ov?.WheelKnobStaticTimeoutMs ?? -1, l.WheelKnobStaticTimeoutMs),

                DashDisplayBrightness = l.DashDisplayBrightness,
                DashDisplayStandbyMin = l.DashDisplayStandbyMin,
                DashDisplayRotation   = l.DashDisplayRotation,

                TelemetryProfileName  = ov?.TelemetryProfileName,
                TelemetryMzdashPath   = ov?.TelemetryMzdashPath,
                TelemetryDashboardKey = l.TelemetryDashboardKey,
            };
            var btnDefaults = ov?.WheelButtonDefaultDuringTelemetry ?? l.WheelButtonDefaultDuringTelemetry;
            p.WheelButtonDefaultDuringTelemetry = btnDefaults != null ? (bool[])btnDefaults.Clone() : null;

            if (l.TelemetryChannelMappings != null
                && l.TelemetryChannelMappings.TryGetValue(pageGuid, out var maps))
                p.ChannelMappings = DeviceProfileCopy.Mappings(maps);
            if (l.Fsr1DashboardMappings != null
                && l.Fsr1DashboardMappings.TryGetValue(pageGuid, out var fsr1))
                p.Fsr1Mappings = DeviceProfileCopy.Fsr1(fsr1);
            return p;
        }

        internal static MozaDashProfile ToDash(MozaProfile l, Guid pageGuid)
        {
            var p = new MozaDashProfile
            {
                DashRpmBrightness      = l.DashRpmBrightness,
                DashFlagsBrightness    = l.DashFlagsBrightness,
                DashDisplayBrightness  = l.DashDisplayBrightness,
                DashDisplayStandbyMin  = l.DashDisplayStandbyMin,
                DashRpmIndicatorMode   = l.DashRpmIndicatorMode,
                DashRpmDisplayMode     = l.DashRpmDisplayMode,
                DashFlagsIndicatorMode = l.DashFlagsIndicatorMode,
                DashRpmColors          = DeviceProfileCopy.Arr(l.DashRpmColors),
                DashRpmBlinkColors     = DeviceProfileCopy.Arr(l.DashRpmBlinkColors),
                DashFlagColors         = DeviceProfileCopy.Arr(l.DashFlagColors),
            };
            // TelemetryDashboardKey is deliberately NOT copied: the legacy key was
            // captured from the wheel's selection, never the CM2's. A CM2 profile with
            // no key takes the CM2's current pick (Cm2SelectedDashboard) on first apply.
            if (pageGuid == global::Azom.AzomPlugin.Cm2PageGuid)
            {
                if (l.TelemetryChannelMappings != null
                    && l.TelemetryChannelMappings.TryGetValue(pageGuid, out var maps))
                    p.ChannelMappings = DeviceProfileCopy.Mappings(maps);
            }
            if (l.Cm1FieldMappings != null && l.Cm1FieldMappings.TryGetValue(pageGuid, out var cm1))
                p.Cm1Mappings = DeviceProfileCopy.FieldMap(cm1);
            return p;
        }

        private static MozaBaseDeviceProfile ToAmbient(MozaProfile l) => new MozaBaseDeviceProfile
        {
            BaseAmbientStandbyMode         = l.BaseAmbientStandbyMode,
            BaseAmbientIndicatorState      = l.BaseAmbientIndicatorState,
            BaseAmbientSleepMode           = l.BaseAmbientSleepMode,
            BaseAmbientSleepTimeout        = l.BaseAmbientSleepTimeout,
            BaseAmbientStartupColor        = l.BaseAmbientStartupColor,
            BaseAmbientShutdownColor       = l.BaseAmbientShutdownColor,
            BaseAmbientIdleColorsConstant  = DeviceProfileCopy.Arr(l.BaseAmbientIdleColorsConstant),
            BaseAmbientIdleColorsBreath    = DeviceProfileCopy.Arr(l.BaseAmbientIdleColorsBreath),
            BaseAmbientSleepColors         = DeviceProfileCopy.Arr(l.BaseAmbientSleepColors),
            BaseAmbientStandbyIntervals    = DeviceProfileCopy.Arr(l.BaseAmbientStandbyIntervals),
            BaseAmbientSleepBreathInterval = l.BaseAmbientSleepBreathInterval,
        };

        // ===== Snapshot =====

        /// <summary>The main store's game-link state plus, per profile, its SimHub
        /// identity and only the device-scoped fields.</summary>
        private static JObject BuildSnapshot(MozaProfileStore main)
        {
            var full = JObject.FromObject(main, Serializer);
            var snap = new JObject();
            foreach (var prop in full.Properties())
            {
                if (prop.Name != "Profiles") { snap[prop.Name] = prop.Value; continue; }
                var arr = new JArray();
                if (prop.Value is JArray profiles)
                {
                    foreach (var token in profiles)
                    {
                        if (!(token is JObject pj)) continue;
                        var trimmed = new JObject();
                        foreach (var pp in pj.Properties())
                            if (!MozaProfileOwnNames.Contains(pp.Name) || DeviceFieldNames.Contains(pp.Name))
                                trimmed[pp.Name] = pp.Value;
                        arr.Add(trimmed);
                    }
                }
                snap["Profiles"] = arr;
            }
            return snap;
        }

        private static List<MozaProfile> ReadLegacyProfiles(JObject snapshot)
        {
            var list = new List<MozaProfile>();
            if (!(snapshot["Profiles"] is JArray arr)) return list;
            var ser = Serializer;
            foreach (var token in arr)
            {
                try
                {
                    var p = token.ToObject<MozaProfile>(ser);
                    if (p != null) list.Add(p);
                }
                catch (Exception ex) { MozaLog.Warn("[AZOM] Device profile split: unreadable legacy profile skipped: " + ex.Message); }
            }
            return list;
        }

        // ===== Discovery =====

        private sealed class Found
        {
            public readonly HashSet<Guid> Wheels = new HashSet<Guid>();
            public readonly HashSet<Guid> Bases = new HashSet<Guid>();
            public readonly HashSet<Guid> Dashes = new HashSet<Guid>();
        }

        private static Found Discover(AzomPluginSettings settings, List<MozaProfile> legacy)
        {
            var found = new Found();
            var cm2 = global::Azom.AzomPlugin.Cm2PageGuid;
            var cm1 = global::Azom.AzomPlugin.Cm1PageGuid;

            void AddWheel(Guid g)
            {
                if (g == Guid.Empty || g == cm2 || g == cm1) return;
                // The generic / old-protocol pages own no data — they resolve to the
                // connected wheel's own store at runtime.
                if (Matches(g, MozaDeviceConstants.WheelGenericGuid) || Matches(g, MozaDeviceConstants.WheelOldProtoGuid)) return;
                found.Wheels.Add(g);
            }
            void AddWheels<T>(IDictionary<Guid, T>? d) { if (d != null) foreach (var g in d.Keys) AddWheel(g); }

            foreach (var l in legacy)
            {
                AddWheels(l.WheelOverridesByPageGuid);
                AddWheels(l.Fsr1DashboardMappings);
                if (l.TelemetryChannelMappings != null)
                    foreach (var g in l.TelemetryChannelMappings.Keys)
                    {
                        if (g == cm2) found.Dashes.Add(cm2);
                        else AddWheel(g);
                    }
                if (l.Cm1FieldMappings != null && l.Cm1FieldMappings.ContainsKey(cm1))
                    found.Dashes.Add(cm1);
            }
            foreach (var kv in settings.DevicePages)
            {
                var page = kv.Value;
                if (page.Sleep != null || page.Idle != null || page.MzdashFolder != null || page.Fsr1ActiveDashboard != null)
                    AddWheel(kv.Key);
                if (page.TelemetryEnabled != null)
                {
                    if (kv.Key == cm2) found.Dashes.Add(cm2);
                    else AddWheel(kv.Key);
                }
            }

            // Devices added in SimHub but not necessarily connected now.
            try
            {
                foreach (var entry in SimHubDeviceRoster.Enumerate())
                {
                    var typeId = entry.DeviceTypeId;
                    var wheel = WheelDeviceRef.FromDeviceTypeId(typeId);
                    if (wheel != null && wheel.IsModelSpecific)
                    {
                        AddWheel(wheel.DefinitionGuid);
                        continue;
                    }
                    var basePrefix = MozaDeviceConstants.GetBaseModelPrefix(typeId);
                    if (!string.IsNullOrEmpty(basePrefix))
                    {
                        if (Guid.TryParse(MozaDeviceConstants.ResolveBaseGuid(basePrefix!), out var bg)) found.Bases.Add(bg);
                        continue;
                    }
                    if (Matches(typeId, MozaDeviceConstants.DashCm2Guid)) found.Dashes.Add(cm2);
                    else if (Matches(typeId, MozaDeviceConstants.DashCm1Guid)) found.Dashes.Add(cm1);
                }
            }
            catch (Exception ex)
            {
                MozaLog.Warn("[AZOM] Device profile split: SimHub device roster scan failed: " + ex.Message);
            }
            return found;
        }

        private static bool Matches(Guid g, string id) =>
            Guid.TryParse(id, out var parsed) && parsed == g;

        private static bool Matches(string deviceTypeId, string id) =>
            deviceTypeId.Equals(id, StringComparison.OrdinalIgnoreCase)
            || deviceTypeId.StartsWith(id + "_", StringComparison.OrdinalIgnoreCase);
    }
}
