# MCP server

AZOM can run a small [MCP](https://modelcontextprotocol.io) server on the PC, so an AI app can explain the current settings, compare and edit profiles, undo what it changed, and make dashboards and upload them. It has two switches, both off by default: **Local apps**, for apps on the same PC, and **Web apps**, for AI chats on websites. One app of each kind can be connected at a time.

Both are in SimHub under AZOM in the left menu (the main AZOM tab, not the page of a device) › Help › AI tool support.

## Connecting a local app

1. In SimHub, click **AZOM** in the left menu, then go to Help › AI tool support and turn on **Local apps**.
2. Set the app up:
   - **Claude Code** and **Codex:** run the command shown for it in a terminal.
   - **Claude Desktop:** click *Save extension*, then open the saved `azom.mcpb` with Claude Desktop.
   - **Other local coding apps:** use the address shown there. The app must support Streamable HTTP.
3. Ask the app something about AZOM. It answers with a six-digit code.
4. Back in Help › AI tool support, enter the code under Local apps and click *Connect*.

No certificate is involved: this server speaks plain HTTP and is only reachable from the same PC.

## Connecting a web app

1. In SimHub, click **AZOM** in the left menu, then go to Help › AI tool support and turn on **Web apps**. Copy the address that appears.
2. Add it on the website:
   - **claude.ai:** under Connectors, add a custom connector, paste the address and choose *No sign-in*. Free accounts can have one custom connector.
   - **chatgpt.com:** add a custom MCP server with the address and *No authentication*. Not every plan offers this, and it works on the website only, not in the mobile app.
3. In a new chat, ask something about AZOM. It answers with a six-digit code.
4. Back in Help › AI tool support, enter the code under Web apps and click *Connect*.

SimHub has to be running on the PC whenever the chat uses AZOM.

## Codes

AZOM answers the first call of an app with the code and what to do with it, and the app passes that on. A code is good for 10 minutes and works once. The app is remembered until you click *Disconnect*, and what is needed for setting one up is hidden meanwhile.

## What it offers

| Kind | Names |
|---|---|
| Read | `get_status`, `get_guide`, `describe_settings`, `find_properties`, `list_profiles`, `get_profile`, `compare_profiles`, `list_changes`, `list_dashboards`, `read_dashboard`, `find_channels`, `preview_dashboard`, `test_dashboard`, `list_fonts`, `read_screen_log` |
| Change | `create_profile`, `rename_profile`, `switch_profile`, `change_settings`, `undo_change`, `create_dashboard`, `edit_dashboard`, `add_dashboard_image`, `restore_dashboard`, `upload_dashboard` |
| Prompts | `tune_ffb`, `game_profile`, `make_dashboard`, `explain_settings` |
| Resources | `azom://guide/<topic>`, `azom://online-guides` |

`describe_settings` gives each setting's meaning, range, unit, current value and, if it can't be changed now, the reason. Changes are allowed while a game is running. Changes to the active profile go to the device at once; changes to another profile are only stored.

### Dashboards

- `create_dashboard` makes an empty dashboard for a screen or copies one from the library into `%LOCALAPPDATA%\MozaSimHubPlugin\SharedDashboards\<name>`, with a marker file (`azom-mcp.json`). Only dashboards with the marker can be edited; all others are read and copied.
- `edit_dashboard` takes a list of changes (add, set, remove, move, copy) by element id. A call is all or nothing. It returns warnings, for example for text that doesn't fit its box, and channels that nothing feeds.
- `add_dashboard_image` takes a PNG or JPEG as a path on the PC or as base64 and stores it in the dashboard's `Resource/MD5`, named by its hash. A path has to be in one of the dashboard library's folders (`DashboardLibraryFolders`: Pit House's copy for the wheel, Studio's projects, the shared dashboards, the custom folder) or below; `list_dashboards` gives them as `image_folders`, under Wine as unix paths. Anything else is refused without looking whether it exists, and network paths always, since opening one sends the Windows sign-in to that server. It refuses incomplete files, more than 4 MB, and more than three times the dashboard's width or height (the largest image seen on a wheel is 2340x744 on 780x248). As base64 the 2 MB limit on a request comes first.
- The last 30 versions are in `%LOCALAPPDATA%\MozaSimHubPlugin\DashboardVersions\<name>`, for `restore_dashboard`.
- `preview_dashboard` returns the pages as PNG, rendered by Dashboard Studio ([dashboard-studio.md](dashboard-studio.md)); it needs Pit House.
- `test_dashboard` takes `values` (channel to value). Studio doesn't run bindings, so `DashboardRun` runs them first, puts the results in a copy and has that drawn. It lists bindings that fail, give nothing or give the wrong type, and works without Pit House, then without pictures. It uses SimHub's Jint with limits of its own (250 ms per binding, 5 s in all, recursion, array size): SimHub's `JsEngine` has none, and an endless recursion would end SimHub. The package is only compiled against; `SimHubsEngine` accepts another version of it in SimHub.
- `find_channels` and `find_properties` give a unit where it is certain (`PropertyUnits`): from SimHub's own unit properties, the property's name, or the truck games' SDK header. The unit belongs to the property that feeds a channel, not to the channel, since that can be mapped to something else.
- `list_fonts` matches the families a screen has with the files in Pit House's `DashboardFonts` folder, by the names in the files (`FontNames`): the file names differ. For labels drawn into an image.
- `read_screen_log` pulls the screen's log ([session 0x02](protocol/sessions/session-0x02-ff-init.md)) and gives the errors in it (`DashboardScreenLog`) from the last 15 minutes, or since the last upload if that is shorter ago. It follows the `EnableDeviceLogPull` setting. Serial numbers are masked.
- `upload_dashboard` refuses a dashboard for another size or outline and more than 817 elements. It waits up to 38 s, then answers with the progress; the next call follows the same upload. It shows the dashboard through the setting `wheel_screen.dashboard` or `dash.dashboard`, so that can be undone. If that dashboard is already showing, the switch is sent again, and the wheel draws the new version (checked on a CS Pro, 2026-12-29).
- What the AI knows about design and format is in `Resources/McpGuides/dashboard-design.md` and `dashboard-elements.md`. The sizes, fonts and idioms in them come from `tools/mzdash-survey.py` over Pit House's dashboards and the community ones.

Not available over MCP: deleting dashboards on the PC or the device, firmware updates, calibration, raw serial commands, settings that are file paths, bug reports, deleting profiles, saving or deleting LFE presets, picking the controller axis for the clutch source, switching the haptics source, and the plugin options for language, default tab, connection, updates, several wheels of one model, and the SDK, UDP and MCP servers.

## Security

- The local listener is bound to loopback. Requests with a foreign `Host` or `Origin` are refused, so web pages can't use it.
- The address ends in a random key, and only the current one is accepted. An app that wasn't let in can list the tools and read the guides, but every tool call is answered with a code only the user can enter.
- After that the address is what identifies the connection: every app set up with it shares it, and it shouldn't be shown to others.
- Web access opens no port. The plugin connects out to AZOM's relay, a Cloudflare Worker at `mcp.azom.app`, over TLS, and the relay passes requests to it. The relay stores and logs no requests, but it does see them unencrypted, as does Cloudflare. For its limits it keeps, for about two days, how many requests an address made and which addresses (the first 8 characters) connected from a network (a hash of its IP).
- The plugin makes the web address itself: it ends in the SHA-256 of a random 256-bit secret. The plugin shows the relay the secret, so the relay knows whose address it is without anyone registering, and someone who has the address can't pose as the PC.
- Everyone who has the web address of a connected app can use the tools, so it is to be treated like a password.
- To be of no use to other software, the relay passes on only AZOM's tools, 1000 requests a day per address, and 20 addresses a day per network. It can also refuse a plugin (too old, or blocked); the plugin shows why.
- *Disconnect* makes a new key, so the old address is dead for good and the app has to be set up again with the new one. An app that still uses an old address is told so.
- The Claude Desktop extension has a key of its own and reads it from AZOM's file, so after a disconnect it only needs a new code.
- Port, keys and connected app are in `%LOCALAPPDATA%\MozaSimHubPlugin\mcp.json`, not in the plugin settings, so they aren't in settings backups or bug-report bundles; those of web access are in `mcp-web.json` beside it. The port is chosen once (40290, or the next free one) and kept.

## Code

| Path | Contents |
|---|---|
| `Mcp/McpLifecycleCoordinator.cs` | Start, stop, port choice, retry, for local and web access |
| `Mcp/McpContent.cs` | The tools, prompts and resources |
| `Mcp/McpDashboards.cs` | The dashboard tools |
| `Mcp/Dashboards/` | Reading, editing, checking and trying out an mzdash, the channel list, units, and the screen's log. Host-free |
| `Mcp/Protocol/` | HTTP server, the connection to the relay (`McpWebLink`, `RelaySocket`), sign-in by code (`McpSignIn`) and JSON-RPC, for protocol 2026-07-28 and the older versions with a handshake. Host-free |
| `Settings/Catalog/` | Every setting that can be read or changed, by area (`SettingsCatalog`), shared with the Profiles tab: `CatalogSetting` (label, meaning, range, read, write), `SettingsChanger` (validate, apply, undo), `SettingsChangeLog` |
| `Mcp/Guides/`, `Resources/McpGuides/` | The guide texts and the list of online guides |
| `Mcp/Extension/`, `Resources/McpExtension/` | The `.mcpb` for Claude Desktop, zipped when it is saved, and its Node script, which passes stdin messages on to the server |

**A new tool** also has to be added to `src/tools.js` of the relay, and be live there before the plugin version that brings it: the relay refuses tools it doesn't know. `node worker/relay/tools/check-tools.mjs` compares the two.

A new plugin setting needs an entry in the matching `Settings/Catalog` file to show up here. Setting meanings and guides are English only. A new online guide goes in both the README table and `McpGuides.Online`; a unit test compares the two.

`RelaySocket` is a WebSocket client of our own because Wine doesn't implement what `ClientWebSocket` needs (checked with 11.18). It keeps the connection up with protocol pings, which Cloudflare doesn't bill. The relay's side is described at the top of its `src/index.js`, in the azom-workers repo.

The protocol, the sign-in, the web connection, the change logic and the extension script are covered by `tests/unit` (`-- Mcp`); the script test needs Node.
