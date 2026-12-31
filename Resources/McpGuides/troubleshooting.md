# Troubleshooting

Start with `get_status`.

**A device is missing.** Ask the user to check its cable and power, and that MOZA Pit House is closed: only one of Pit House and AZOM can use the devices. AZOM's Status tab shows what each device still needs. If the connection was turned off in AZOM's Options, nothing is found.

**A setting says it isn't available.** The reason is in the answer: the device isn't connected, its firmware is too old, or SimHub's ShakeIt has taken over those effects.

**"Stored but not sent".** The option to apply profile settings on launch is off and no profile was applied yet. `switch_profile` to the profile in use sends it.

**A change has no effect in the game.** Check that the changed profile is the one in use. A SimHub profile for the car or game may have taken over. For force feedback, check the game's own settings too.

**The wheel gets weaker during a long session.** The base reduces its output when the motor is hot. `get_status` shows the motor temperature. Lower `base.torque_limit` or `base.ffb_strength`; `base.full_performance` decides how early it steps in.

**A wheel's LEDs don't follow the game.** Their mode has to be `simhub` in `wheel_leds`, and the wheel needs to be added as a device in SimHub with an LED profile.

**A dashboard shows no values.** See the `dashboards` guide.

**A dashboard lags, freezes or stays blank.** `read_screen_log` has the errors from the screen's own log and what they mean. `test_dashboard` finds bindings that fail.

**Everything else.** The user can send a report from AZOM's Help tab; the online guide "Diagnostics & Bug Reports" shows how. Never ask for the report's content or for serial numbers.
