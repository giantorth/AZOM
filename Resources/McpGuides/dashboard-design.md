# Making a dashboard

A dashboard is a picture of a fixed size with elements on it. Each element has a place, a look, and can be driven by channels: values AZOM sends to the screen.

## The way to work

1. `list_dashboards`: which screen is connected, its size and outline, what is on it and in the library.
2. Know what the user wants: what they drive, which values matter, the style. Ask if they haven't said. "Like X, but ..." is a copy of X; anything else starts empty.
3. `create_dashboard`. Dashboards from Dashboard Studio, Pit House or the catalog are never changed: `copy_of` makes a copy to edit.
4. `find_channels` for every value you plan to show. Don't guess channel names.
5. `edit_dashboard`, block by block: background and boxes, then values, then bars and warnings. Artwork is one Image, not many shapes (see Images, not piles of shapes). Read `dashboard-elements` first for the properties.
6. Read the warnings in the answer, and look at `preview_dashboard`. Fix what is cut off, crowded or misaligned, and look again. Then `test_dashboard` with values: ordinary ones, the widest ones, and each warning on. `failing` in its answer has to be empty.
7. Tell the user what is on it. When they agree, `upload_dashboard`: it sends it and shows it. A few seconds later call `read_screen_log`: it has what the screen itself complains about. If there is something, say so and fix it.

To change an existing one, read it first (`read_dashboard`, then again with ids for the elements in question) and change only what was asked. After an edit the screen still shows the old version until the next upload. `restore_dashboard` goes back a version.

If something goes wrong on the screen, `wheel_screen.dashboard` or `dash.dashboard` picks another dashboard. Showing one is in `list_changes` and can be undone.

## Screens

Font sizes are pixels. The sizes are the usual ones (smallest to largest) in MOZA's own and community dashboards.

| Screen | Size | Gear | Speed | Lap times, delta | Small values | Labels |
|---|---|---|---|---|---|---|
| CS Pro, KS Pro, Mustang GTD | 780x248 | 120 (50-204) | 55 | 36-45 | 35 | 25 |
| FSR V2, ESSENZA SCV12 | 847x480 | 160 (50-200) | 55 | 45 | 45-50 | 20 |
| CM2 | 1280x720 | 250 (73-450) | 50-250 | 50 | 50 | 20 |
| VGS | 480x480, round | 50-200 | 100 | 36-52 | 36 | 16 |
| Porsche Mission R | 1417x700 | 250 | 70 | 60 | 60 | 35 |
| W22 | 340x340 | no examples: scale from the VGS | | | | |

- A round screen shows only the circle: at height y there is room for 2 * sqrt(240^2 - (y - 240)^2) pixels. The ESSENZA's corners are cut off too.
- The screen is small and an arm's length away. Nothing a driver needs should be under 20 pixels.

## Layout

- One thing dominates: usually the gear in the middle, with speed near it. Then what is watched every lap: delta, lap times. Settings (TC, ABS, brake bias, map) and tyres are small and at the sides.
- On 780x248 three columns work well: left lap times or tyres, middle gear, right delta, fuel and settings. Put the RPM bar across the whole top, 15 to 30 high.
- Use a grid: the same gaps (4 to 10) and box sizes, edges in line. Work out the numbers before adding.
- Use as few elements as the job needs; every one takes memory on the screen, on all pages together. 40 to 120 are normal, on one or two pages. A typical second page has tyres, fuel or lap details.
- 817 elements is where the upload is refused, because more can lock a wheel up. It is not a target: a dashboard below it can still be too much for the screen.
- Each value gets a short label (GEAR, LAST, TC) in a smaller, dimmer font than the value.

## Images, not piles of shapes

Never build a picture out of many elements: that is how a dashboard gets over the screen's memory limit. Anything that is drawn and doesn't change is one Image: textures, rust, scratches, bolts, hazard stripes, logos, icons, car outlines, gauge faces with their ticks, decorated frames.

- Put all fixed artwork of a page in one background Image where you can, with the live elements on top.
- Elements are for what changes: values, bars, needles, warnings. A plain box or line is still one Rectangle.
- A picture with two states is two Images with visible bound, not a set of shapes that change colour.
- About to add more than three or four shapes for one object? Stop and use an Image.
- `add_dashboard_image` stores a PNG or JPEG with the dashboard and gives the src for the Image element. If you can run code, draw the picture with it, save it in one of the image_folders from `list_dashboards` (best in this dashboard's own folder, with a name like background.png) and give its path. Files anywhere else are refused. Images of dashboards in the library can be used too.
- Make an image exactly as large as its element: a larger one only takes memory. PNG when something has to show through, JPEG for a full background.
- Leave the places of the live values calm and dark in the picture, and keep text out of it, except for labels that never change. For those, `list_fonts` has the screens' fonts as files, so they match the live text.
- If you can't make an image, leave the decoration out or keep it to a few plain shapes, and ask the user to put a picture in one of the image_folders. Don't imitate it with shapes.

## Style

- Black background, white values, grey labels (#828282 to #C3C3C3), and one or two accent colours. Strong colours are for things that happen.
- Meanings drivers know: green faster or good, red slower or danger, yellow caution, purple best of all, blue pit limiter or blue flag.
- One or two fonts. Lato, Roboto and Alibaba PuHuiTi read well in small sizes; Furore, Big John and Genuine look like racing and suit large numbers. League Gothic is narrow, for tight boxes.
- Boxes: Rectangle with border 1 to 2 and radius 5 to 10, or a dark fill (#1A1A1A to #333333) with neither.

## Text has to fit

An element is cut off at its box. The warnings go by the text you give, so write the widest value: "00:00.000" for a lap time, "888" for a speed, "18888" for RPM, "-00.000" for a delta. The tool warns when that doesn't fit. The same goes for gauges and colours: give a value like 70 so the bar can be seen. To look at a hidden warning, use `test_dashboard` with the values that show it. Centre or right-align numbers so they don't jump.

## Usual parts

**RPM bar:** LinearGauge with max 100 on v1/gameData/CarSettings_CurrentDisplayedRPMPercent, which already accounts for the car's rev range. Colour bound to the same channel:

```
Telemetry.get("v1/gameData/CarSettings_CurrentDisplayedRPMPercent").value > 96 ? '#FF0000' : '#FFFFFF'
```

**Shift warning:** a Rectangle behind the gear (or its background), red above 97 percent.

**Delta:** v1/gameData/GAP with format +0.000, colour `Telemetry.get("v1/gameData/GAP").value > 0 ? '#E7000B' : '#00A63E'`.

**Pit limiter:** a full-width Rectangle and the text PIT LIMITER as the last things on the page, each with visible false and visible bound to v1/gameData/PitLimiter.

**Flag:** a coloured strip or frame, its background bound to a chain over the flag channels that ends in '#00000000', which is transparent:

```
Telemetry.get("v1/gameData/RedFlag").value == 1 ? '#FF0000' : Telemetry.get("v1/gameData/YellowFlag").value == 1 ? '#FDFF00' : Telemetry.get("v1/gameData/BlueFlag").value == 1 ? '#0000FF' : '#00000000'
```

**Tyres:** four boxes placed like on the car, with temperature and pressure; the background by temperature.

**Setting just changed:** elements that show for two seconds after a value changes: visible false, bound to this. `_data` keeps values between runs:

```
(() => { var v = Telemetry.get("v1/gameData/TCLevel").value, t = Telemetry.get("v1/preset/TimeStamp").value;
  if (_data.v === undefined) { _data.v = v; _data.t = -9999; }
  if (_data.v != v) { _data.v = v; _data.t = t; }
  return t - _data.t < 2000; })()
```

## Values without a channel

A channel whose source is "nothing" stays empty until it is mapped. The same way a dashboard can show any SimHub property: use a channel of type float that the dashboard doesn't need otherwise, such as one of the "&unit=F" ones, upload and show the dashboard, and then give that field the property with `change_settings`, as channels.wheel.<channel> or channels.dash.<channel> (see the guide `dashboards`). The mapping belongs to that dashboard only. Text can't be sent this way.

Units: `find_channels` and `find_properties` give the unit where it is known. Temperatures, pressures and fuel come in the unit the user chose in SimHub, so read it there instead of assuming one; where none is given, compare the value now with the game or ask. For speed there is v1/gameData/SpeedKmh or v1/gameData/SpeedMph. Many "&unit=F", "&kpa" and "&B" channels have no source; convert the plain one in an expression instead.
