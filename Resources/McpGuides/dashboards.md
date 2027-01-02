# Dashboards and channels

## Which dashboard is on

`wheel_screen.dashboard` and `dash.dashboard` show and change it for the profile in use. Only dashboards that are on the device can be picked. `list_dashboards` also shows the ones in the PC's library, and `upload_dashboard` puts one of those on the device. For a new or changed dashboard see the guide `dashboard-design`.

`*.idle_dashboard` is shown while no game runs.

## Channels

A dashboard has fields (channels). Each gets a SimHub property or a formula. The `channels` area lists the fields of the dashboard on show with what feeds them now:

- `channels.wheel.…` and `channels.dash.…`: for that dashboard and the profile in use.
- `channels.default.…`: for every dashboard that has no mapping of its own for the field.

An empty value goes back to AZOM's own choice.

## Finding the right property

Use `find_properties` with a word such as "fuel" or "delta". It also gives the value each property has now, so do it while the game runs: many are empty without one.

A formula is NCalc with property names in brackets:

- `[DataCorePlugin.GameData.SpeedKmh] * 0.6214`
- `if([DataCorePlugin.GameData.Fuel] < 5, 1, 0)`

Functions that reach outside the formula, such as reading files, are refused.

A field shows nothing: check that `*.telemetry` is on, that the game is running, and that the property has a value.
