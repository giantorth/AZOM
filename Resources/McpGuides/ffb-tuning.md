# Tuning force feedback

Settings are in the `base` area. Work in this order: overall strength first, then stability, then detail.

## Before you start

- Ask for the game, the car type and what bothers the user. "Too heavy" and "too vague" need opposite changes.
- The game has its own force feedback settings. A game that sends too strong a signal clips before it reaches the base, and nothing here can bring that detail back. Ask the user to check the game's gain or clipping meter.
- `get_status` gives the base's peak torque in Nm. The most the wheel can do is that times `base.torque_limit`.

## Strength

- `base.torque_limit` is the ceiling, `base.ffb_strength` how fast forces rise towards it.
- Strong corners feel flat, all the same: clipping. Lower `ffb_strength` or the game's gain, or raise `torque_limit` if the user wants more force.
- Too heavy everywhere: lower `ffb_strength` first. Lower `torque_limit` when peaks and crashes are the problem.
- Too light everywhere: raise the game's gain up to where it starts to clip, then `ffb_strength`.

## Symptom to setting

| The user says | Try |
|---|---|
| Wheel oscillates on straights with hands off | `damper` up by 5-10, or `speed_damping` if only at high speed; check that `inertia` isn't high |
| Feels sluggish, slow in corrections | `damper`, `friction`, `inertia` down; `max_wheel_speed` up |
| Catches slides too late, drifting is hard | `max_wheel_speed` up, `damper` down |
| Loose or dead around the centre | raise the first point or two of `ffb_curve_output`; `friction` up slightly for weight |
| Grainy, notchy, rattling | `interpolation` up one or two steps, or cut the 60-100 Hz bands of `equalizer` |
| Numb, no road feel | `interpolation` down, `road_sensitivity` up, `damper` and `friction` down |
| Kerbs hit too hard | cut the 25-50 Hz bands of `equalizer` |
| Pulls away from the centre by itself | `reverse_ffb` is wrong for this game |
| Goes weak while driving | `hands_off_protection` cuts in: raise `steering_wheel_inertia`; or the motor is hot, see troubleshooting |
| No centring in a game without force feedback | `spring` up |
| Bangs at the end of the rotation | `soft_limit_stiffness` down |

## Rotation

`base.rotation` should match the game or the car. If the car's wheel on screen turns more or less than the real one, the two don't match.

## A calm starting point

When nothing fits, start here and adjust: `ffb_strength` 100, a linear curve, a flat equalizer (all 100), `damper` 10-20, `friction` 5-10, `inertia` as it is, `spring` 0. Copy the profile first so the user keeps the old one.
