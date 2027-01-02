# Equalizer and output curve

## Equalizer (`base.equalizer`)

Each entry is the strength of one frequency band, 100 = unchanged. `describe_settings` gives the bands: newer firmware has ten, older six, so the list's length differs between bases.

| Band | What is in it |
|---|---|
| 5-15 Hz | cornering weight, load changes, slides |
| 25-50 Hz | kerbs, bumps, suspension |
| 60-100 Hz | road texture, engine buzz, noise in the game's signal |

- Cut rather than boost. A boosted band runs into the torque limit sooner.
- Changes under about 15 are hard to feel.
- The 100 Hz band can't go above 100.
- `base.road_sensitivity` (0-10) writes a whole equalizer. Use it for a quick answer, the bands for a precise one, not both in one call. It reads "custom" once bands were changed by hand.

## Output curve (`base.ffb_curve_output`, `base.ffb_curve_input`)

The curve turns the game's force into the base's force. `ffb_curve_input` is where four of the five points sit (normally 20, 40, 60, 80), `ffb_curve_output` how strong the base plays them.

- Linear: 20, 40, 60, 80, 100.
- More feel for small forces: 28, 50, 68, 85, 100.
- Lighter around the centre: 12, 30, 52, 76, 100.
- Softer peaks: 20, 40, 58, 72, 82.

Keep the output rising. A flat stretch hides the difference between two forces.

## Which one?

Too strong or weak at a certain *force*: the curve. Too strong or weak at a certain *kind of vibration*: the equalizer. Too strong or weak always: `base.ffb_strength`.
