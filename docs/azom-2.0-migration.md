# AZOM 2.0 — `MozaPlugin.dll` → `AzomPlugin.dll`

Plan for the 2.0 rename and the 1.7.8 bridge release. SimHub behaviour below is from decompiling SimHub 9.13.9 (`SimHub.Plugins.dll`, `SimHub.Plugins.Motion.dll`, `WoteverCommon.dll`, `SimHubWPF.exe`).

## Decisions (2026-12-04)

- Assembly / DLL: `AzomPlugin` / `AzomPlugin.dll`.
- Plugin class `Azom.AzomPlugin`; namespace `MozaPlugin.*` → `Azom.*`, one mechanical commit at the start of the 2.0 branch.
- Published names `AzomPlugin.<Name>` (the `AZOM.` infix goes). Every 1.x name `MozaPlugin.AZOM.<Name>` stays registered as a hidden alias, permanently.
- No bridge asset on 2.x releases. 1.7.8 ships first and is left to spread; anyone still on ≤1.7.7 installs 2.0 by hand, and 2.0 handles finding the old DLL next to it.

## What SimHub keys on

| Identity | Where SimHub keys on it | If it changes / goes missing | Plan |
|---|---|---|---|
| Plugin class short name | Property/action names: `PluginManager.GetName` = `Type.Name + "." + name` | every published name changes | hidden aliases |
| Plugin class short name | Settings file `PluginsData/Common/<Type.Name>.<key>.json` (`IPluginExtensions.ReadCommonSettings`) | 2.0 starts on defaults | copy on first run |
| Plugin class full name, or its last segment | `PluginsData/PluginsActivation.json` (`MainWindow` startup) | new class = "New plugins" dialog, **not enabled** until ticked; left-menu pin lost | seed the entry (below) |
| `MozaClutchBitePointContainer`, `MozaClutchEngineContainer`, `MozaTractionControlContainer` | ShakeIt `ContainerType` → `EffectsContainerJsonConverter.ActionTypes[name]` | `KeyNotFoundException`. Bass Shakers / Motors: `FromJsonFileWithVersionning` falls through `_b1…_b5` to defaults, which SimHub then saves over the profiles. Device-hosted haptics: the whole device fails to load and is orphaned | **frozen** |
| `MozaFiringToneOutput` | ShakeIt `OutputType` → `OutputsJsonConverter` | same as above | **frozen** |
| `MozaHma150Output` | Motion `TypeName` → `AbstractConverter` (lower-cased short name) | controller can't load | **frozen** |
| `Moza{Wheel,Dash,Base,Fcs,MBooster,PedalHaptics}DeviceExtension` | device `ExtensionSettings` keys (`GetExtensionsSettings` uses `Dictionary.Add`); also prefix of the `<Ext>.<Device>_Moza*Active` properties | settings dropped; two same-named extensions on one device throw on **every** device save | **frozen** |
| `MozaWheelbaseLfe` (`DefaultSettingsKey`) | `ShakeIt/EffectsDefaults/<key>/` | defaults orphaned | **frozen** |
| DeviceTypeIDs, `DevicesDefinitions/User/<name>` | device instances | devices orphaned | **frozen** |
| `%LOCALAPPDATA%\SimHub\MozaPlugin\CoapStub\` | `registry-backup.path` marks a live PitHouse registry redirect | redirect never undone | **frozen** |
| `%LOCALAPPDATA%\MozaSimHubPlugin\` | dashboard cache / previews | cache miss + orphan folder | **frozen** |
| `.shmoza*` profile extensions | users' exported profiles | 1.x exports don't import | **frozen** |
| Assembly name | WPF pack URIs; `PluginsData/Common/ResolveCache.json` (rebuilt when the DLL set changes) | stale `/MozaPlugin;component/` URIs load the **old** assembly's resources when both are loaded | rename all |

`AssemblyHelper.GetDlls` only takes `*.dll`, so `MozaPlugin.dll.old` is never loaded. Nothing the plugin persists uses `TypeNameHandling`, so the namespace isn't persisted anywhere SimHub reads.

## One active plugin per session

When both DLLs load in the same session:

1. Both extension filters attach same-named extensions to one device, and every device save throws.
2. ShakeIt container/output maps: last one scanned wins (no crash). Motion: first one wins. Effects resolved to the dormant assembly do nothing for that session.
3. Two plugins on one serial port / HID / CoAP stub / UDP servers.
4. Both deploy device definitions, dash templates and ShakeIt defaults.

Rule: exactly one plugin is active per session. Having both DLLs is a transitional state, ended by retiring `MozaPlugin.dll` → `MozaPlugin.dll.old` and restarting.

`PluginManager.Instance.GetPlugins<IPlugin>()` lists every enabled plugin instance before any `Init` runs, so before `DevicesPlugin.Init` evaluates the extension filters. Both sides decide from it; if the list isn't built yet, they fall back to checking which DLL files exist.

| Enabled instances | Active | Dormant |
|---|---|---|
| MozaPlugin ≤1.7.7 + AzomPlugin | ≤1.7.7 (it doesn't know) | 2.0 |
| MozaPlugin ≥1.7.8 + AzomPlugin | 2.0 | 1.7.8 |
| either alone | it | — |

1.7.8 marks itself (e.g. `[assembly: AssemblyMetadata("AzomSuccessorAware", "1")]`) so 2.0 doesn't depend on parsing versions (dev builds are 0.0.0).

**Dormant** means:
- `Init` only shows the superseded panel.
- No properties or actions are registered.
- Nothing is deployed: device definitions, dash templates, ShakeIt defaults.
- The extension filter yields nothing.
- The variant provider and ControlMapper bridge aren't installed.
- `DataUpdate` does nothing.
- `End`/ProcessExit don't save settings or touch the wire.
- Containers, outputs and channel providers SimHub creates from the dormant assembly do nothing.

**Retiring:** 2.0 (active or dormant) renames a `MozaPlugin.dll` it finds next to itself to `.old` and shows a restart banner. Windows allows renaming a loaded DLL; the updater already relies on this.

**Activation seeding.** SimHubWPF's exit order is `SaveSettings()` (writes `PluginsActivation.json`) → `PluginManager.End`. A plugin's `End` can therefore edit the file after SimHub's last write. Whoever retires `MozaPlugin.dll` adds `{ClassName: "Azom.AzomPlugin", IsEnabled: true}` if it's missing, copying `ShowInMainMenu`/`ShowInMainMenuPosition` from the `MozaPlugin.MozaPlugin` entry. If `End` never runs (crash or kill), SimHub just shows its New plugins dialog.

## 1.7.8 (dev → main, ships first)

Implemented in `Integration/SuccessorPlugin.cs`, `MozaPlugin.Successor.cs`, the extension filter, `PluginBanners` and `UI/UpdateCheck/`.

1. **Successor detection and dormant mode**, per the table above. The decision is made per `PluginManager` (a new one comes with every plugin reload), from the assembly name `AzomPlugin` among `GetPlugins<IPlugin>()`. While dormant:
   - the plugin pane is a single "AZOM 2.0 is running / Restart SimHub to finish switching AZOM versions" panel, and the menu entry reads `AZOM 1.x`;
   - `Init` releases what an earlier, active reload in the same process kept alive (wire, motion lane, SDK stub). This is the usual path when 2.0 is ticked in SimHub's New plugins dialog, which reloads plugins in-process.
2. **`AzomPlugin.dll` present but not enabled** (the user declined SimHub's dialog): stay active, with a banner offering **Switch to 2.0** (seed the activation entry, then restart; 2.0 retires `MozaPlugin.dll` on that start) or **Remove 2.0** (rename `AzomPlugin.dll` → `.old`, then restart). Switching doesn't retire `MozaPlugin.dll` itself: if the seed were lost (`End` never ran), a declined entry plus a retired DLL would leave neither plugin running.
3. **Restart banner when the plugin set changed mid-process.** `DevicesPlugin` attaches extensions once per process, so if they were attached (or withheld) in the other mode, the banner asks for a restart.
4. **Cross-family install in the updater:**
   - `ExtractAssetUrl`: prefer `AzomPlugin*.zip`, otherwise `MozaPlugin*.zip`. Ignore `MozaPlugin*` assets on releases with major ≥ 2, or 1.7.8 would reinstall itself in a loop.
   - An `AzomPlugin.dll` entry is staged as `AzomPlugin.dll.new` and moved to `AzomPlugin.dll`, then `MozaPlugin.dll` is renamed to `.old`. If that rename fails, delete `AzomPlugin.dll`: back to 1.x only, never neither DLL.
   - Refuse when `AzomPlugin.dll` already exists (item 2's banner handles that case; the Install button is hidden for it).
   - Seed activation right away and again in `End`, then `RequestApplicationExit(true)` as today.
   - Covers PR channels too, so 2.0 betas install from 1.7.8. Beta followers (`FollowBetaChannel`) on a "v2.0.0 beta" PR migrate automatically.
5. Never modify or delete `MozaPlugin.MozaPluginSettings.json`; it is the rollback point. A dormant instance reads it only for the panel language and never saves.
6. Keep the container/output settings schemas identical to 2.0.0's, so a mixed session can't drop fields on save.
7. New strings in all 13 locales.

Known gap in a mixed session (both DLLs loaded, until the restart): ShakeIt's short-name maps may resolve the frozen container types to the dormant assembly, whose bite-point / engine containers then output nothing (they read plugin state through `Instance`, null while dormant); traction control has no plugin dependency and keeps working. Motion likewise may bind the dormant assembly's HMA150 output, which reports "plugin unavailable".

## 2.0 branch

Branch from dev **after** the 1.7.8 bridge lands; 2.0 mirrors its pieces. Implemented on branch `Azom2.0` in `Integration/Legacy/LegacyPlugin.cs`, `Plugin/AzomPlugin.Legacy.cs`, `Settings/Common/LegacySettingsMigration.cs`, `Integration/Common/SimHubRegistrar.cs` + `Integration/Legacy/LegacyMozaPlugin.cs`, the extension filter, `PluginBanners`, `UI/Pane/LegacyDormantPanel` and `UI/UpdateCheck/`. Merge dev into it regularly. After the rename, conflicts stay confined to `namespace`/`using` lines. Naming: `v2.0.0` follows the v1.6.0/v1.7.0 convention but collides with the tag, the same way `v1.7.0` already does (`refname is ambiguous`). The release PR title `v2.0.0 …` is what sets the PR build version.

1. **Mechanical rename (first commit):**
   - Namespace → `Azom`; `MozaPlugin` → `AzomPlugin`; `MozaPluginSettings` → `AzomPluginSettings`.
   - csproj `AssemblyName`/`RootNamespace`/`AssemblyTitle`, manifest resource names, XAML `x:Class`/`clr-namespace`, pack URIs → `/AzomPlugin;component/`, sln/csproj file names.
   - Frozen identifiers untouched. The source files named after the class are renamed too (`AzomPlugin.*.cs`, `Settings/Common/AzomPluginSettings.cs`).
2. **Updater:**
   - `AzomPlugin.dll`, `AzomPlugin.update.zip`, asset prefix `AzomPlugin`, User-Agents.
   - The leftover-artifact sweep also deletes `MozaPlugin.dll.old/.new` and `MozaPlugin.update.zip`.
   - `MozaPlugin*` assets are never offered (no in-app downgrade to 1.x). The 1.7.8 successor install path is gone.
3. **Coexistence:** dormant mode, retiring, activation seeding (mirrors 1.7.8).
   - Dormant while an enabled 1.x lacks the `AzomSuccessorAware` marker. The dormant pane reads "AZOM 1.x is running", the menu entry `AZOM 2.0`; the panel's language comes from our settings, else the 1.x file.
   - Every `Init`, active or dormant, retires `MozaPlugin.dll` and seeds activation (again from `End`). A failed rename shows "cannot write to plugin folder" under the restart banner.
   - The extension filter yields nothing while a 1.x filter attaches its same-named extensions: any loaded ≤1.7.7 (enabled or not; SimHub scans filters from every loaded DLL), or 1.7.8 while 2.0 isn't enabled.
   - The restart banner shows while any 1.x assembly is loaded in the process.
4. **First-run migration.** Runs when `AzomPlugin.Settings.json` and its backups are absent, the legacy file exists, and no legacy instance is active this session (an active ≤1.7.7 still saves at exit; migrating next start catches that):
   - Read `MozaPlugin.MozaPluginSettings.json`, falling back to `_Backups/MozaPlugin.MozaPluginSettings_b1…b5.json` the way SimHub's reader does.
   - Text-replace `MozaPlugin.AZOM.` → `AzomPlugin.`. Our own settings hold these names in channel mappings, pedal-haptics / LED / mBooster formulas, and `$prop('MozaPlugin.AZOM.' + n)`.
   - Clear the update cache: `LastSeen*`, `LastSkippedVersion`, `StableDowngradeFromVersion`, `LastUpdateCheckUtc`; a `pr/` channel resets to stable unless it is the PR this 2.0 build came from.
   - Record `MigratedFromVersion` (the loaded 1.x assembly's version, else `MozaPlugin.dll.old`'s, else `unknown`; shown in About › diagnostics), then save through `SaveCommonSettings`. The legacy file is left as it is.
5. **Aliases:**
   - Properties: `PluginManager.AttachDelegate(name, shortAlias: "MozaPlugin.AZOM." + name, typeof(AzomPlugin), …)`. This is SimHub's built-in alias; the alias key is registered hidden.
   - Actions: `PluginManager.AddAction("AZOM." + name, typeof(Azom.Legacy.MozaPlugin), start, end, hidden: true)`. The type is a non-`IPlugin` marker whose `Name` is `MozaPlugin`, carrying `[PluginName("AZOM")]`.
   - `TriggerAction` ignores `Hidden`; lookups are case-insensitive.
   - One registrar helper registers both. `SimHubRegistrar.FullName` → `"AzomPlugin." + name`.
   - Not rewritten (aliases cover them): SimHub input mappings, dashboards, device LED/haptics formulas, ShakeIt formulas, third-party plugin settings.
   - Regenerated with the new names: dash templates (silent replace when unedited, banner when edited), device-definition defaults, LED default profiles.
6. **Contract test:** `tests/simhub-interface` asserts the frozen identifiers, so a later rename fails CI. Besides the table above it pins the other ShakeIt `DefaultSettingsKey`s (`MozaMBooster`, `MozaPedalHaptics*`), the `<device>_Moza*Active` properties, the alias names and the settings file names. `CoapStubManager.StubFolder` and `AzomPlugin.LocalDataFolder` hold the two frozen paths for it.
7. **CI:**
   - Derive the DLL name from the csproj `AssemblyName`, so workflow files stay identical across main/dev/2.0 (PR runs read `build.yml` from the merge ref).
   - Files: `build.yml` (PR zip names), `release.yml` (`AzomPlugin_<tag>.zip`, Discord link, dev-latest mirror), `simhub-update.yml`, `sign-plugin` action. `.github/scripts/plugin-name.ps1` reads the name.
   - SignPath: the action picks the artifact configuration `<name lower-cased>-dll`, so 1.x keeps `mozaplugin-dll` and 2.0 uses `azomplugin-dll` (`.github/actions/sign-plugin/*.xml`, mirrors of SignPath's copies).
   - **Create the `azomplugin-dll` artifact configuration in SignPath and confirm the project/policy accepts it before the first 2.0 PR build.**
   - The `.github` changes are on the 2.0 branch only so far: land them on main and dev too.
8. **Tooling/docs:** `tools/deploy.ps1`, `~/.claude/commands/deploy.md`, README install steps, name references in `docs/simhub.md` / `DEVELOPMENT.md`, CHANGELOG.

## Release order

1. 1.7.8 stable, followed by an adoption window. The plugin versions in bug bundles show who is still on ≤1.7.7.
2. 2.0 betas as PR builds titled `v2.0.0 beta …`.
3. 2.0.0 stable. ≤1.7.7 clients see 2.0.0 with no installable asset (`ExtractAssetUrl` only takes `MozaPlugin*.zip`), so they get the manual link. A manual drop-in is handled by 2.0's coexistence logic.

## Test matrix

Run on a copy of the SimHub folder: migration writes `PluginsData`.

| Start | Action | Expect |
|---|---|---|
| 1.7.8 | in-app update to 2.0 | one restart, no New plugins dialog, menu pin kept; new settings file, legacy file untouched; old button mappings fire; old dashboard/LED formulas read; ShakeIt Bass/Motors and device-haptics profiles intact; ExtensionSettings intact; dash templates regenerated; `.old` gone after the next start |
| 1.7.7 + `AzomPlugin.dll` by hand | enable in the dialog | 1.7.7 runs, 2.0 dormant, `MozaPlugin.dll` retired, restart → migrated |
| 1.7.8 + `AzomPlugin.dll` by hand | start | 2.0 active, 1.7.8 dormant, device saves OK, retire + restart |
| 1.7.8 + 2.0 declined in the dialog | start | 1.7.8 active, Switch/Remove banner; Switch → 2.0 active + 1.7.8 dormant → retire → restart |
| 1.7.8 + `AzomPlugin.dll` by hand | tick 2.0 in the New plugins dialog (in-process reload) | 1.7.8 dormant, ports released to 2.0, both ask for a restart |
| 2.0 | roll back to 1.7.8 by hand | 1.7.8 runs on the untouched legacy settings |
| SDK emulation on | upgrade | `registry-backup.path` honoured |
| hub-only, screenless, mBooster, PHF, HMA150 | upgrade | Motion `TypeName`, haptics devices and extensions resolve |

## Verify during implementation

- Hidden alias properties resolve in NCalc `[...]`, JS `$prop()` and Dash Studio bindings. Expected, since `GetPropertyValue` ignores `IsHidden`.
- Existing mappings to alias actions render and fire in Controls & Events.
- ~~`DeviceDefinitionDeployer` re-deploys the changed formulas past SimHub's descriptor cache (`TemplateVersion`).~~ No device.json carries a plugin property; the only generated formula is the LED `defaults.json` wheel-lock effect, which `EnsureLedDefaults` rewrites whenever its content changes.
- SignPath artifact configuration (CI item 7).
