# MCP server

AZOM can run a small [MCP](https://modelcontextprotocol.io) server on the PC, so an AI app can explain the current settings, compare and edit profiles, undo what it changed, and make dashboards and upload them. It is off by default: Help › Local AI tool support › MCP server.

## Connecting an app

- **Claude Code** and **Codex:** run the command shown for it under the switch.
- **Claude Desktop:** click *Save extension*, then open the saved `azom.mcpb` with Claude Desktop. Claude's custom connectors don't work for this: they connect from Anthropic's servers, which can't reach `localhost`.
- **Other local coding apps:** use the address shown under the switch. The app must support Streamable HTTP.
- **AI chats on websites** (claude.ai, chatgpt.com) aren't supported yet.

Then ask the app something about AZOM. AZOM answers the first call with a six-digit code and what to do with it, and the app passes that on: enter the code under Help › Local AI tool support › Code and click *Connect*. The app is remembered until you click *Disconnect* there. Only one app can be connected at a time, and everything for setting one up is hidden meanwhile. A code is good for 10 minutes and works once.

No certificate is involved: the server speaks plain HTTP and is only reachable from the same PC.

## What it offers

| Kind | Names |
|---|---|
| Read | `get_status`, `get_guide`, `describe_settings`, `find_properties`, `list_profiles`, `get_profile`, `compare_profiles`, `list_changes`, `list_dashboards`, `read_dashboard`, `find_channels`, `preview_dashboard` |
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
- `upload_dashboard` refuses a dashboard for another size or outline and more than 817 elements. It waits up to 38 s, then answers with the progress; the next call follows the same upload. It shows the dashboard through the setting `wheel_screen.dashboard` or `dash.dashboard`, so that can be undone. If that dashboard is already showing, the switch is sent again, and the wheel draws the new version (checked on a CS Pro, 2026-12-29).
- What the AI knows about design and format is in `Resources/McpGuides/dashboard-design.md` and `dashboard-elements.md`. The sizes, fonts and idioms in them come from `tools/mzdash-survey.py` over Pit House's dashboards and the community ones.

Not available over MCP: deleting dashboards on the PC or the device, firmware updates, calibration, raw serial commands, settings that are file paths, bug reports, deleting profiles, saving or deleting LFE presets, picking the controller axis for the clutch source, switching the haptics source, and the plugin options for language, default tab, connection, updates, several wheels of one model, and the SDK, UDP and MCP servers.

## Security

- The listener is bound to loopback. Requests with a foreign `Host` or `Origin` are refused, so web pages can't use it.
- The address ends in a random key, and only the current one is accepted. An app that wasn't let in can list the tools and read the guides, but every tool call is answered with a code only the user can enter.
- After that the address is what identifies the connection: every app set up with it shares it, and it shouldn't be shown to others.
- *Disconnect* makes a new key, so the old address is dead for good and the app has to be set up again with the new one. An app that still uses an old address is told so.
- The Claude Desktop extension has a key of its own and reads it from AZOM's file, so after a disconnect it only needs a new code.
- Port, keys and connected app are in `%LOCALAPPDATA%\MozaSimHubPlugin\mcp.json`, not in the plugin settings, so they aren't in settings backups or bug-report bundles. The port is chosen once (40290, or the next free one) and kept.

## Code

| Path | Contents |
|---|---|
| `Mcp/McpLifecycleCoordinator.cs` | Start, stop, port choice, retry |
| `Mcp/McpContent.cs` | The tools, prompts and resources |
| `Mcp/McpDashboards.cs` | The dashboard tools |
| `Mcp/Dashboards/` | Reading, editing and checking an mzdash, and the channel list. Host-free |
| `Mcp/Protocol/` | HTTP server, sign-in by code (`McpSignIn`) and JSON-RPC, for protocol 2026-07-28 and the older versions with a handshake. Host-free |
| `Mcp/Settings/` | `McpSetting` (one setting: meaning, range, read, write), `McpChanger` (validate, apply, undo), `McpChangeLog`. Host-free |
| `Mcp/Catalog/` | Every setting that can be read or changed, by area |
| `Mcp/Guides/`, `Resources/McpGuides/` | The guide texts and the list of online guides |
| `Mcp/Extension/`, `Resources/McpExtension/` | The `.mcpb` for Claude Desktop, zipped when it is saved, and its Node script, which passes stdin messages on to the server |

A new plugin setting needs an entry in the matching `Mcp/Catalog` file to show up here. Setting meanings and guides are English only. A new online guide goes in both the README table and `McpGuides.Online`; a unit test compares the two.

The protocol, the sign-in, the change logic and the extension script are covered by `tests/unit` (`-- Mcp`); the script test needs Node.
