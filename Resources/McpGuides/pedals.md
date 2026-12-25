# Pedals

## Normal pedals (`pedals` area)

- `*_start` and `*_end` cut the ends of the travel off. Raise `start` when the game sees a pedal that nobody presses, lower `end` when the user can't reach 100 %.
- `*_curve` is five points at 20, 40, 60, 80 and 100 % travel. Lower early points give finer control at light pressure, for example 12, 28, 48, 72, 100.
- `pedals.brake_load_cell_share` blends travel (0) and pressure (100). Pressure is easier to repeat.
- If a pedal's range is wrong altogether, it needs calibration, which the user does in AZOM.

## mBooster (`mbooster` area)

Settings are per pedal, like `mbooster.brake_max_force`. There are two sides:

**What the foot feels:** `deadzone` (force before it moves, in kg), `max_force` (force at the end, in kg), `feel_curve` (how the force builds up between them), `travel_start` and `travel_end` (in mm), stops, friction and damping.

**What the game sees:** `load_cell_share`, `full_output_force` (the force that gives 100 %), `start`, `end`, `curve`.

- Too hard to reach full braking: lower `full_output_force`. That doesn't change how the pedal feels.
- Pedal feels too soft or stiff: `max_force`, then `feel_curve`.
- With `auto_deadzone` on, `start` follows the deadzone.
- A formula or GT brake: short travel, high `max_force`, a feel curve that rises early. A road car: long travel, less force, a curve that rises late.
- Raise `max_force` in steps of 5 kg or so and tell the user before: the pedal pushes back with it.

Effects such as `mbooster.brake_abs_enabled` can be tuned here too, unless they come from SimHub's ShakeIt on this rig.

**Clutch bite point:** `mbooster.clutch_auto_bite` puts a peak in the clutch's force where the car's clutch bites. On `on` it sits at the bite point the user calibrated in AZOM, on `manual` at `auto_bite_point`. `auto_bite_before` and `auto_bite_after` set how clear it is: the further both are below 100, the sharper the peak.

**Vibration along the clutch's travel:** the feel curve has lines, and each can vibrate while the pedal is pressed or released through it, like `clutch_segment_3_release`. A change gives only the fields to change, for example `{"enabled": true, "intensity": 50}`.

- `intensity`: how strong. `build_up`: how much of that only comes near the bite point.
- `frequency_from`: `engine` follows the revs at `engine_share` percent, `fixed` uses `frequency`.
- `judder_rate`, `judder_depth`: how often and how much it grabs and lets go. `roughness`: how uneven it is.
- `hold`: what is left while the pedal is held still. `engine_load`: how much less it is off the throttle.

**Damping** is per zone while `segmented_damping` is on: `segmented_press` and `segmented_release`. Off, `damping_press` and `damping_release` cover the whole travel.

## Vibration units (`pedal_haptics` area)

Each effect has a switch, the pedals it plays on, a strength and a frequency. Start with ABS or lockup on the brake and wheel slip on the throttle. More than two or three effects on one pedal are hard to tell apart.
