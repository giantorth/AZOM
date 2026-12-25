# Making changes

1. Call `get_status` once: it says which devices are connected, which profile is in use and whether a game runs.
2. Call `describe_settings` for the area you are going to touch. It gives each setting's meaning, range, current value and what it interacts with. Ranges depend on the connected hardware, so read them rather than assume them.
3. Tell the user what you want to change and why, then call `change_settings`.
4. Ask how it feels, and go on from there or call `undo_change`.

## How to work

- Change one thing at a time, or a few that belong together. With ten changes at once nobody knows which one helped.
- Take steps the user can feel: about 10 % of the range for a first try, half that for fine tuning.
- Only the driver can judge a change. Ask what they feel ("does it still oscillate on the straight?") instead of declaring it better.
- Changes are allowed while a game is running and take effect at once. That is the best way to tune, but the wheel can get heavier in the user's hands: raise `base.torque_limit`, `base.ffb_strength` and `mbooster.*_max_force` in small steps, and say so before you do it.
- `preview: true` shows what a call would do and writes nothing. Use it when the user wants to see a plan first.
- Settings that already have the asked value are not written again. Many device settings live in flash memory, so don't change values back and forth in a loop.

## What a change applies to

- Without `profile`, the profile in use is changed and the devices follow at once.
- With `profile`, that profile is changed. If it isn't in use, the change is stored and applies when it is switched to.
- Some settings are shared by every profile; the result says `applies_to` for those.

## Undo

Every change returns an `undo_id`. `undo_change` puts back exactly what was there. `list_changes` shows earlier changes; they are kept until SimHub closes.

## What isn't available here

Firmware updates, calibration, deleting profiles, importing files and dashboard uploads are done by the user in AZOM. `get_guide` lists the online guides that show how; give the user the matching link.
