# How profiles work

AZOM uses SimHub's profiles. Every device has its own list. SimHub switches them on its own when a game or a car is loaded, following the game and cars each profile is linked to. The user can also switch by hand.

## There are several lists

- `wheelbase`: one list per wheelbase model: force feedback and its LFE vibration.
- `pedals`, `mbooster`, `pedal_haptics` (S12), `handbrake`, `hgp`, `sgp`, `ab9`, `stalks`, `motion` (HMA150): one list each.
- `wheel`: one list per steering wheel: LEDs, paddles, knobs, its screen.
- `dash`: the CM1 / CM2 dash.
- `fcs`: the FCS panel's lights.
- `channel_defaults`: which SimHub value feeds each dashboard field by default.

A list with one profile applies to every game: right for a device that should always behave the same, like the pedals. Each list has its own profile in use. `list_profiles` shows them all; `describe_settings` says which list a setting is in.

## A profile for a game

1. Load the game, or ask the user which game it is for.
2. `create_profile` copies an existing profile. Pick the one that feels best to the user as the source. With `for_current_game` the copy is linked to the game SimHub has now.
3. `switch_profile` to it, then change it.

A new profile isn't linked to cars. The user can link cars in SimHub's profile window.

Do this only in the lists of the devices that should differ in that game.

If a profile for the game exists already, change that one instead of adding another: two profiles for one game make SimHub's choice hard to follow.

## Comparing

`compare_profiles` lists only what differs. It is the quickest answer to "why does this game feel different?". The user can see the same on AZOM's Profiles tab, for devices that aren't connected too, and copy a section from one profile to others there.

## Pit House presets

Presets from MOZA Pit House can be imported by the user with the import icon beside the profile selector. It shows a diff first.
