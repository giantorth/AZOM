# Dashboard elements

Reference for `edit_dashboard`. `read_dashboard` with ids gives elements in the same form.

## Structure

The dashboard is element 0. In it are pages (type Screen), in those the elements. A Layer only groups elements, for order and overview: it has no place of its own and its children use the page's coordinates. To hide, fade or blink a group, set that on each of its elements, not on the Layer. Only pages and Layers contain elements. The first page is shown first.

x and y count from the top left corner. What comes later in the list covers what is before it, and boxes never grow with their content.

## Properties of every element

| Property | Meaning |
|---|---|
| name | For you and the user |
| x, y, w, h | Place and size in pixels. A page and a Layer have none |
| visible | true or false |
| background | Fill of the box. New elements have none |
| border, border_color, radius | Line width inside the box, its colour, rounding of the corners. The preview rounds only the border: a fill keeps square corners there |
| opacity | 0 to 100 |
| rotation | Degrees around the centre |
| blink, blink_ms | Blinking, and the time of each half |

One side or corner: borderStyle.bordersTop, bordersRight, bordersBottom, bordersLeft, and borderStyle.radiusTopLeft and so on.

Colours are "#RRGGBB" or "#AARRGGBB" (transparency first), or "transparent". A background, or the colour of a gauge, can be a gradient: {"type":"GRADIENT_LINEAR","gradientStops":[{"color":"#00FF00","position":0},{"color":"#FF0000","position":1}]} runs from left to right. gradientHandlePositions changes the direction: the first two points are start and end as shares of width and height, so [{"x":0,"y":0},{"x":0,"y":1},{"x":1,"y":0}] runs down. Text and borders have no gradients.

## Types

**Text**: text, font, size, weight (100 to 900), color, align (left, center, right), valign (top, middle, bottom), wrap. Fonts: Lato, Roboto, Montserrat, Aileron, League Gothic, Furore, Big John, FRIZON, Genuine, 0Arame, Manrope3, Alibaba PuHuiTi, Source Han Sans CN, Alimama ShuHeiTi, DOUYU Font, Fontquan-XinYilogoTi. There are no others. `list_fonts` has their files.

**Rectangle**: only the common properties. A line is a thin one.

**Ellipse**: background, border and border_color draw the ellipse itself.

**Image**: src, an image as "MD5/....png", stretched to the box. `add_dashboard_image` adds one and gives its src. For an image of another dashboard, copy the element from there with copy; after that its src can be used here too. Prefer one Image to an object made of many shapes: every element takes memory on the screen.

**LinearGauge**, a bar: value, min, max, color, grows (right, left, up, down, sideways, up_and_down). The background is the empty part. linearGauge.alternateStyle.useAlternateStyle switches to linearGauge.alternateStyle.gaugeColor.

**CircularGauge**, an arc: value, min, max, color, track (the empty part), thickness, start, sweep. Angles are degrees clockwise from 3 o'clock: start 135 with sweep 270 leaves a gap at the bottom. It is as large as the smaller side of the box.

**DialGauge**, a scale with a needle: value, min, max, start, sweep. The rest goes by full path. All radii are pixels from the centre, for a box of 200x200: dial.outerRadius 100 (half the box), majorTicks.valuePerMajorDivision, majorTickRadius, majorTickLength, majorTickThickness, majorTickColor; minorTicks.minorDivisionsCount; needle.needleLength, needle.capRadius; scaleLabels.positionRadius, fontSize, fontColor, labelsCustomText ("0;2;4;6"); optimalRange.startValue and endValue, with colours for below, inside and above. Change the radii when you change the size.

**Chart**, a line over time: value, min, max, color, thickness, and chart.pointsCount.

**Map** and **Radar**: the track with the cars on it, and the cars close by. They need no binding. map.trackColor, map.trackWidth, player.dotColor, opponents.dotColor; for Radar player.carColor, opponents.carColor.

Every property of an element, with its full path, is in a file somewhere: read an element that has it.

## Bindings

bind names what drives a property. It wins over the fixed value as soon as there is data:

```
"bind": {
  "text": {"value": "v1/gameData/SpeedKmh", "format": "0"},
  "color": "Telemetry.get(\"v1/gameData/ABSActive\").value == 1 ? '#000000' : '#FFFFFF'",
  "visible": "v1/gameData/PitLimiter"
}
```

- The value is a channel, or JavaScript with Telemetry.get("channel").value.
- null removes a binding.
- border and radius can only be bound one side at a time, by full path; align, valign and grows can't be bound.
- What an expression has to give: text or a number for text, a colour as '#RRGGBB' for colours, true or false (or 1 or 0) for visible and blink, a number for the rest.

### Formats

| Format | Gives |
|---|---|
| raw | The value as it is; the default |
| 0, 0.0, 0.00, 0.000 | Rounded to that many decimals |
| 0 cut, 0.0 cut, 0.00 cut | Cut off after that many decimals, as Dashboard Studio does |
| gear | R, N, 1, 2, ... |
| mm:ss.fff, hh:mm:ss.fff, ss.fff | A time in seconds |
| +0.000 | With its sign, for a delta |

A channel of type float needs one: raw shows all its decimals. Anything else goes in the expression, or as JavaScript that uses _result.

### JavaScript

- It is one expression. For more, use a function that runs at once: (() => { var a = ...; return a; })()
- Arrow functions, template strings and Math work. ?. and ?? don't.
- The screen doesn't report a mistake: the element just doesn't change. `test_dashboard` does: it runs every binding twice and lists those that fail or give the wrong kind of value. It runs them in SimHub's JavaScript engine, not the screen's own.
- _data is an object that keeps its values between runs, for each binding.
- v1/preset/TimeStamp is the screen's own clock in milliseconds, for "this long after that".
- A game that doesn't give a value usually leaves 0. Think about what the element shows then.

### Channels

`find_channels` has the range: Throttle and Brake are 0 to 1 (so max 1), FuelRemainder is percent and Fuel an amount, times are seconds. sent_every_ms says how fast it moves: 2000 for tyre temperatures and last lap, 30 for speed and gear.
