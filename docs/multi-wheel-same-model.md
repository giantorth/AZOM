# Multiple wheels of the same model

Implemented behind `AzomPluginSettings.MultipleWheelsPerModel` (Options › Wheels, off by default). Two rims reporting the same model (two CS Pros, or custom wheels emulating one) each get their own SimHub device, LED effects, device profiles and Control Mapper mappings, told apart by the serial number the rim reports.

## Before

Everything per wheel is keyed by the **page GUID**, which is the model's definition GUID (`MozaDeviceConstants.ResolveWheelGuid(prefix)`). One model = one definition (`MOZA <friendly>`), one SimHub instance, one plugin page.

| Keyed by page GUID | Where |
|---|---|
| Device profile store | `AzomPluginSettings.DeviceProfiles.Wheels` |
| Per-wheel settings | `AzomPluginSettings.DevicePages[page]` (`DevicePageSettings`) |
| SimHub LED effects | the model definition's instance, `PluginsData/Common/Devices/<InstanceId>/settings.json` |
| Control Mapper variant | friendly name (`MozaVariantProvider.ComputeCurrentVariant`) |

Every path that went model → GUID now goes through `WheelDeviceRef`:

- Attached wheel: `AzomPlugin.GetCurrentWheelDevice` (number from `WheelDeviceBindings`); `GetCurrentWheelPageGuid` is its `DefinitionGuid`.
- Extension / device page: `WheelDeviceRef.FromDeviceTypeId` in `MozaWheelDeviceExtension`; `DeviceProfileCoordinator.WheelPageGuidFor(device)`, `MozaWheelExtensionSettings`, `HardwareApplier.ApplyWheelExtensionSettings`, `MozaWheelSettingsControl.WheelDevice`.
- LED gate: `MozaLedDeviceManager.IsDeviceConnected(device)` (model match + device number). Live extensions: `WheelDeviceExtensionStarted/Ended`, a set of devices; `IsWheelDeviceExtensionActive(model, number)`, null number = any (`IsModelSpecificExtensionActive`).
- Status: `DeviceIdentity.DeviceNumber` in `DeviceStatus.Matches` (Wheel). `StatusHintBuilder` rule 5 asks for the rim's own device.
- Deploy: `DeviceDefinitionDeployer.DeployForModel(…, n)`, `WheelDeviceName(friendly, n)`; `ResolveIdentityFor` honours an on-disk GUID only for the same model and number.
- Split migration roster scan, `DescribeStores` (`W17 #2`).
- Control Mapper: `MozaVariantProvider` (`"CS Pro #2"`).

## SimHub constraint

Verified in `SimHub.Plugins.dll` 9.13.11 (the Device Builder descriptor ctor): `MaximumInstances = HardwareInterface.CanHaveMultipleInstances() ? 99 : 1`, and for `LedsStandardHIDProtocol` that is `IsSerialNumberPickerEnabled`. Our wheel definitions set it false, so one instance each. Turning the picker on would list the HID matches for the definition's VID/PID, which is the **wheelbase's** HID, shared by every rim. So each wheel gets **its own definition** (own `DescriptorUniqueId`), not a second instance of the model's. Details: [`simhub.md`](simhub.md#instance-limit).

## Design

### Option

`AzomPluginSettings.MultipleWheelsPerModel`, default false, not set in `CreateForNewInstall`. Off = today's behaviour: every path resolves device number 1.

### Wheel identity

Resolved once per detection, after the model, in this order:

1. `sn:` + truncated SHA-256 of `WheelSerialNumber` (serial-a + serial-b), when non-empty and not one repeated character.
2. `uid:` + `DeviceProber.WheelUidKey(WheelMcuUid)`. ES (answers no serial), or a wheel whose serial read fails.
3. None: FSR V1 (answers neither), unprovisioned rims. They use device 1.

Only hashes go in the settings file (it ships in bug bundles), plus the `MozaLog.RedactId` tail for display.

- Settles once both serial halves have answered (either order), or at a 3 s deadline from the first 250 ms retry tick that sees the wheel: then the remembered serial for its UID, then UID, then none. A serial that answered unusable falls to the UID at once. FSR V1 settles to none at once, with no extra reads.
- `DeviceDetectionState.WheelIdentityKey` rides the persistent-wire bag (cleared in `ResetWheel`), so a game-switch reload resolves at once while `MozaData` is still blank.
- UID-cache path (`TryRestoreWheelModelFromUid`): remember the identity per UID hash beside `KnownWheelModels`, so a faulted wheel still lands on its own device.
- Same-model rim swap: the rim-detach log (`TryHandleWheelConnectionLog`) already resets detection. Backstop: while the option is on and the wheel answered serial in this detection, re-read `wheel-serial-b` on the model-name recheck cadence (`Plugin/AzomPlugin.Polling.cs`); a different serial → `ResetWheelDetection`. Never for wheels that didn't answer it: unanswered reads wedge FSR-class param stores.

### Device numbers

- Device 1 = the model's existing definition, GUID, page and SimHub instance. **The first wheel of a model keeps everything**; nothing moves on enable.
- Device n ≥ 2: registry key `wheel#<n>:<prefix>` in `moza-wheel-guids.json` (a namespace like `base:`, so a firmware name containing `#` can't be misread); GUID = UUID v5(`WheelGuidNamespace`, key). Definition `MOZA <friendly> #n`: same generated layout, PID and thumbnail. Deterministic, so the registry file is only a cache; Init re-registers every bound number.
- `MozaDeviceConstants` (done): `TryResolveWheelDevice` / `WheelDeviceRef.FromDeviceTypeId` give prefix + number + the key's current GUID; `GetWheelModelPrefix` returns the prefix for every number; `ResolveWheelGuid(prefix, n)`; `NumberedWheelGuid` (pure).
- Numbers are allocated per definition folder, not per prefix: `GS V2P` and bare `GS` share `MOZA GS V2 Pro`.
- Rollback-safe: an older build reads `wheel#2:W17` as a model prefix no wheel matches, so the device never connects and nothing throws.
- Derivation pinned in `tests/simhub-interface` `Frozen()` (done): `NumberedWheelGuid("W17", 2)` = `ed8bcf2b-be66-5ccc-82c3-363e4b02326c`.

### Binding table

`AzomPluginSettings.WheelDevices`: `{ Prefix, Number, IdentityKey, IdentityTail, FirstSeenUtc, LastSeenUtc }`, copy-on-write. Several identities may share a number (linked wheels). Owned by a new collaborator `Devices/Wheel/WheelDeviceBindings.cs`, which reads `_plugin.Settings` live.

On a settled identity, option on:

- A `uid:` identity whose UID hash later settles as a serial is the same rim: when a `sn:` identity settles and `uid:<its UID hash>` is bound, move that binding to the `sn:` key instead of allocating. (A rim whose serial answered late the first time otherwise gets two devices.)
- Bound → its number.
- Unbound, and no wheel of this model bound yet → device 1.
- Unbound otherwise → lowest unused n ≥ 2. **Clone device 1's page** into it (see Migration), deploy its definition, then bind.

Allocation runs on the UI thread, because profile stores hook WPF weak events (same marshal as `DeviceProfileCoordinator.GetOrSeed`). The page stays pending until it completes.

### Page resolution

- `GetCurrentWheelPageGuid`, option on: null while the identity is pending (UI handlers already gate on `IsWheelPageReady`), else the bound number's GUID. Cache keyed by (model, identity).
- `DeviceProber.ResolveNewWheelModel` and the `es-wheel-model-name` case split in two. The model half runs as now. The page half (`DeployForModel`, `ApplyProfileOnConnect`, dashboard library, `ApplyTelemetrySettings`, `RequestSavedDashboardReapply`, `StartTelemetryIfReady`) runs once the page resolves. Option off: inline, unchanged.
- Extensions and device pages take a `WheelDeviceRef { Prefix, Number, DefinitionGuid }` resolved from their own DeviceTypeID, not a bare prefix: the prefix → GUID round trip would send device n's page to device 1 (done).
- Any change to the attached wheel's page outside detection (toggle, swap, link, forget) → `ResetWheelDetection("wheel device binding changed")`, the tested hot-swap path.

### LED and extension gating

- `IsWheelAttached(ref)` = model match ∧ (option off ? n = 1 : attached number = n). Drives the device page's connected state and `_MozaWheelActive`.
- LED driver: device 1 also drives an attached device-n wheel until device n's extension is live (not added yet, or restart pending). Same step-aside rule the generic device uses today; live extensions are tracked by `(prefix, n)` instead of prefix.
- Status rule 5 asks to add `MOZA CS Pro #2` for an attached device-2 wheel; `DeviceStatus.Matches(forAdd)` targets that definition.

### Names

Definitions keep fixed names (`MOZA CS Pro #2`). Users name a wheel with SimHub's own device **Rename**: `DeviceInstance.CustomName`, saved as `CustomName` in the instance's `settings.json`. `MainDisplayName` is `CustomName`, else `AutomaticName`, else the definition name (verified in 9.13.11). The plugin shows that name wherever it names a wheel device (`WheelDeviceText`), read live from `DevicesPluginSettings.Devices` on the UI thread, and falls back to the definition name for a device not added in SimHub. A device SimHub holds but hasn't loaded is an orphan, whose definition is gone, so it has no name worth reading. The plugin stores no name of its own.

### Control Mapper

Variant = friendly name for device 1, so existing mappings keep working; `"<friendly> #n"` for n ≥ 2, so each wheel gets its own button mappings (emulated rims can have different layouts). The variant never follows a SimHub rename: renaming must not orphan mappings. Linking two serials to one number shares them. Mappings aren't copied.

### Wheel cfg cache

`HardwareApplier.SyncWheelCfgCache` keys `s_wheelCfg` by the resolved identity (serial first) instead of the raw MCU UID, so two emulated rims sharing a UID don't share a write gate. Coordinate with the staged `DeviceCfgCache` work.

## Migration

| Case | Result |
|---|---|
| Upgrade, option off | No change, no settings schema bump |
| Enable with a wheel attached | It binds to device 1; page GUID unchanged, nothing re-applied |
| Enable, no wheel attached | First wheel of each model seen binds to device 1 |
| New serial of a bound model | Device n created as a copy of device 1 (below). Restart + Add banner; until added, device 1's LED effects drive it |
| Two wheels that shared one page before | Both start identical to the shared state, then diverge |
| Swap / link / forget (UI) | Rebinding only; data stays with its device number. Forget (n ≥ 2, confirmed) removes its binding, page data and definition; the SimHub instance stays until the user removes it. Device 1 can't be forgotten |
| Disable | Bindings and device-n data kept; everything resolves to device 1. Device-n definitions stay (not connected), so re-enabling needs no restart |
| Roll back to a pre-feature build | Its first save drops `WheelDevices` and the option; GUID-keyed page data and definitions survive. Re-enabling rebinds in the order wheels are seen; swap if needed |
| `ClearSettings` | Bindings cleared with everything else |

Copy of device 1 into device n:

- **Profile store**: cloned with the same ProfileIds and game links, so per-game switching picks the same profile on both (as the split's `NewWithIdentityOf` does).
- **Per-page settings** (`DevicePageSettings`, `Settings/Wheel/WheelPageData.cs`): copy only the members device 1 has; absent stays "no opinion", and a member device n already has is kept. One list in one place, with a reflection check (tests/simhub-interface) that every `DevicePageSettings` member is in it or explicitly excluded, and that `DevicePages` is the only `Dictionary<Guid, …>` on `AzomPluginSettings` besides those not keyed by device page (`NotPerPage` in `Contract.cs`):
  - `MzdashFolder`, `TelemetryEnabled`
  - `Sleep`, `Idle`, `MultiDial`, `NaturalInertia`, `GlobalLed`
  - `Fsr1ActiveDashboard`, `IdleDashboard`, `IdleDashboardIndex`, `IdleDashboardWhenNotDriving`, `SaveOnDeviceChanges`, `ScreenBrightness`, `ScreenStandbyMin`
  - Excluded: `Cm1ActiveDashboard` (dash), `ExtensionDrained` (per device instance). The legacy `MozaProfile.*ByPageGuid` fields are pre-split and only read by the split and the knob repair.
- **SimHub LED effects**: device n's `defaults.json` = device 1's saved `Settings.LEDS` (read via `SimHubDeviceRoster`; handle both saved shapes), else AZOM Default Effects. SimHub applies it when the user adds the device. `EnsureLedDefaults` must not regenerate a cloned file back to the defaults.

## UI

- Options: toggle "Support multiple wheels of the same model", confirm dialog on enable.
- Below it, while on: one row per bound identity, with model, serial tail (`ScreenId`, masked in Streamer Mode), device (its SimHub name, see Names) and last seen. The device column is the Link (a dropdown, shown only when there is another device to pick or the rim shares its device; `New device` only in the latter case); Swap is two picks; Forget.
- Status tab wheel row and wheel device page: identity line `#2 · serial …A1B2`.
- Status line for a wheel that reports no serial (it uses device 1).
- New strings in all 13 locales.

## Order

1. ~~Registry: device numbers, `WheelDeviceRef`. Route every model → GUID consumer through it (n = 1, no behaviour change).~~ Done.
2. ~~Identity settle, persistent-bag field, UID memory, serial recheck.~~ Done: `WheelIdentity` (hashing), `WheelIdentityResolver`, `DeviceDetectionState.WheelIdentityKey/Tail`, `MozaData.WheelSerialComplete`, settings `MultipleWheelsPerModel` + `KnownWheelIdentities`, diagnostics "Wheel identity" line. The serial-change reset only runs with the option on; off, the key is just corrected.
3. ~~Binding table, allocation, page clone, per-number definition + `defaults.json` clone.~~ Done: `WheelDeviceBinding` / `AzomPluginSettings.WheelDevices`, `WheelDeviceBindings` (allocation on the UI thread; a failed one leaves the rim on device 1), `WheelPageData` (per-page copy; interface test checks every GUID-keyed settings dict is listed), `DeviceProfileCoordinator.CloneWheelStore`, `DeviceProber.TryCompleteWheelPage` (page half deferred while pending), `DeployForModel(…, n)` + `CloneModelLedDefaults`. Diagnostics: `device=` on the wheel page line, `Wheel device:` binding rows.
4. ~~Gating (LED fallback, page connected, Status, Control Mapper variant), cfg-cache identity.~~ Done: `MozaLedDeviceManager.IsConnected` drives with device 1 standing in for a pending rim or one whose own device has no live extension; `IsAttached` (strict) backs `_MozaWheelActive` and the device page. Status rule 5 asks for the rim's own device (`MOZA CS Pro #2`). Control Mapper variant `"<friendly> #n"` for 2+, none while pending. The wheel cfg cache is keyed by the settled identity and awaits it (a readback before it settles can't re-assert the previous wheel's values).
5. ~~UI (incl. SimHub-name lookup), strings, diagnostics.~~ Done: Options › Wheels card (`SettingsControl.WheelDevices.cs`): the toggle (confirm on enable) and one row per rim — model, serial/UID tail, the device — a dropdown when there is a choice (device 1, every number a rim of the model uses or whose page still holds settings; `New device` only while the rim shares its device with another rim), else its name — last seen, a dot on the attached rim, Forget (not for the attached rim). A swap is two picks: a device a rim leaves keeps its settings and stays in the dropdown. Forget drops the rim; when it was the last on a device 2+, that page's settings go, and its definition unless SimHub still holds the device. Any change that moves the attached rim to another device re-detects it (`WheelDeviceBindings.Reconcile`). Status tab wheel row: `#n · serial …A1B2` detail, its SimHub name, and the no-serial line; wheel device page: the same identity line. 16 strings in all 13 locales.
6. ~~Docs: `DEVELOPMENT.md` (profile system, device extensions), `docs/simhub.md` (instance limit), CHANGELOG.~~ Done; `simhub.md` also has the orphan-instance and `CustomName` facts.

## Test

Simulator: two `wheel_sim` profiles of one model with different `serial0`/`serial1` (needs a serial override in the simulator repo), one with a blank serial, one with a uniform UID.

| Case | Expect |
|---|---|
| Option off, both rims | One device, today's behaviour |
| Enable with rim A | A = device 1, no re-apply |
| Swap to rim B | Device 2 created as a copy; restart + add banner; LEDs via device 1 until added |
| After restart + add | A and B keep separate LED effects, profiles, telemetry/dashboard picks, CM mappings |
| Game switch on B | Stays on device 2 with no pending window |
| Fast same-model swap | Re-detect lands on the right device |
| Swap A↔B in UI | Settings follow the device numbers; attached wheel re-applies |
| Disable / re-enable | Device 1 for all; re-enable restores with no restart |
| FSR V1 / ES / no-serial rim | Device 1 / UID identity / device 1 |
| Roll back to 2.0.x | Device-n devices inert, nothing throws |

## Decisions (2026-12-13)

1. The first wheel of a model keeps the model's existing device.
2. Control Mapper mappings are per wheel.
3. A new wheel starts as a copy of device 1.
4. Fixed `#n` definition names. Users name wheels with SimHub's device Rename, and the plugin shows that name.
5. The enable confirm dialog and the no-serial Status line are approved.

## Verify during implementation

- SimHub accepts `#` in definition folder names and in `<device>_MozaWheelActive` property names (NCalc `[...]`).
- Two device instances with the same LED `ProfileId`s (cloned via `defaults.json`) behave independently.
- ~~How SimHub lists an instance whose definition was removed (Forget).~~ Verified (9.13.11 `DevicesPlugin.LoadDevices`): it logs "Unknown device type", keeps the instance as a hidden orphan (re-saved in the index, not listed, so the user can't remove it). Forget therefore keeps a definition SimHub still has an instance of.
- Whether a base answers a stale serial for a swapped rim before the detach log arrives. The recheck covers either case.
