# Converting SimHub dashboards

`UI/DjsonImport` turns a SimHub `.djson`/`.simhubdash` into a `.mzdash`. `tools/djson-convert` runs
the same code from a console. The mzdash format is in [`dashboard-studio.md`](dashboard-studio.md).

## Steps

| Step | File | What it does |
|---|---|---|
| Read | `DjsonToIr` | Items to a format-neutral tree: widgets, layers, repetitions, overlays, SVG files |
| Pages of widgets | `PageMerger` | Lines up the pages of a paged widget, so they share elements |
| Bindings | `BindingTranslator`, `NCalcToJs` | NCalc to JavaScript for the wheel; JavaScript formulas are carried |
| Formulas | `DashboardFormulas` | Runs the dashboard's JavaScript at convert time (Jint, SimHub's copy) |
| Flatten | `IrFlattener` | Visibility of containers onto elements, drops what shows nothing |
| Fit | `CanvasFitter` | Scales to the display |
| Channels | `DashboardCarrier` | Hands out catalog channels, writes the script folder |
| Write | `MzdashWriter` | The `.mzdash` |

## What SimHub does, and the converter follows

- The background of an overlay or foreground page isn't painted; the one of a background layer
  replaces the page's. An overlay without a trigger always shows.
- Page numbers count only pages that aren't layers.
- `Repetitions` in the file is the number of copies after the first. `repeatindex()` counts only
  layers that repeat.
- A widget item's variables win over the surrounding dashboard's, and those over the widget file's
  own unless `OverrideWithParentDashboardVariableWhenAvailable` is off.
- Scripts are loaded anew for each widget, so `let wide = $prop('variable.wide')` differs between
  widgets. The converted dashboard has one engine: such a global becomes a getter
  (`DashboardFormulas.FollowVariables`).

## Maps

The wheel draws the track itself. In Studio's `Map.qml` it fills 75 % of the largest square that fits the
box; SimHub uses the whole box. `CanvasFitter.FillWithMaps` grows the box by that margin around its
centre, over the screen's edge if need be. A wide track still comes out smaller than in SimHub, as it
can't be wider than the box is high. Studio's preview always shows the same built-in track.

A `Map` works with a bound `general.visible`, also when it starts hidden, and on any page (tested on a
CS Pro).

## Formulas

A formula that only reads plugin settings, dashboard options and constants is evaluated once and
baked in; the report lists those settings. Everything else runs in SimHub, and the result goes to
the screen over a channel borrowed for this dashboard.

| Kind | Bits | |
|---|---|---|
| Flag | 1 | Visibility, blinking |
| Choice | 1-5 | One of up to 16 values (32 images or pages) the screen knows |
| Size | 11 | Position, size or font size in whole canvas units |
| Color, Number, Text | 24 | Text: numbers and times in any shape, or 4 characters |
| LongText | - | A string channel |

Numeric channels carry 24 bits exactly (raw float). When they run out, slow values share string
channels, separated by `|`: about 10 to each, at most 100 characters (`share()` in
`Data/DjsonCarry.js`). Values that still find no channel stay as they were at conversion, and the
report names them.

Both ends of an encoding have to agree: `Data/DjsonCarry.js` encodes, `DashboardCarrier.Read`
decodes. `DjsonImportTests` runs one against the other.

## Script folder

`%LOCALAPPDATA%\MozaSimHubPlugin\DashboardScripts\<hash>` has the dashboard's scripts and
`zz-azom.js`: the encoder, the formulas and which channel carries what. The mapping of a channel is
`js:/*azom:<hash>*/return azom.channel("<url>")`. `DashboardScriptHost` runs it with one engine per
folder, in the background: a round of a large dashboard takes longer than a telemetry tick, so a
read returns the last value and asks for the next.

SimHub's engine doesn't let a script catch an error in one of SimHub's own functions, and stops the
whole channel for 30 s. The encoder notes which formula was running (`recover()` in `DjsonCarry.js`),
leaves only that one out for 30 s, and the host asks again at once.

A formula that fails rests for 5 s (SimHub: 30 s). With SimHub's Advanced Logging on, each error is
logged with its stack, about 3 ms: enough of them made a round of Lovely Dashboard Nano take 510 ms
instead of 20.

## Bandwidth

Nano borrows 141 channels. At the rate each has in `Telemetry.json` they'd fill the serial link
(about 11520 B/s) alone, while values on 2000 ms channels would be seconds old. So for a dashboard
with script channels the sender ignores those rates:

- Value frames go out when they changed, at most every 55 ms, or after 1 s, within a budget; over
  that, the ones that waited longest first, with fast frames counting 8 times
  (`ChangedFrameSender`). A frame is fast when it carries a channel marked fast, so the converter
  puts at most 13 fast values on channels of one rate: they then share few frames.
- The budget is what the rest of the traffic (strings, LEDs, polls: about 3000 B/s) leaves of
  9800 B/s, measured each second, between 3000 and 8000 B/s. While the wheel takes over 700 ms to ack
  strings it drops by a quarter each second instead, and then climbs back by 1000 B/s each second.
- Strings: the wheel's own first (`patch/TrackName`), then the ones that waited longest, about 500 bytes per 250 ms poll, and only once the wheel
  acked the ones before (or after 3 s). Unacked chunks are sent again, so more would pile up.
- Frames with only map and radar channels (`/patch/`) go out no more often than their rate in
  `Telemetry.json`: positions change on every tick. The wheel asks for them only for a dashboard that
  has a map or radar.
- After switching away, the catalog can still hold all the borrowed channels. When the frames that
  the governor never sheds would alone exceed its 9000 B/s, the next dashboard's frames go out the
  same way, only when changed.
- Scripts: channels marked fast in their mapping (`azom.channel("<url>", true)`) are worked out
  first, the others at most every 150 ms (`DashboardScriptHost`).

## Node budget

817 nodes are proven to load (`DjsonConverter.DefaultMaxNodes`, adjustable in the dialog). Overlays
are left out largest first until the dashboard fits; then the pages of paged widgets are added,
fewest pages first, each measured. Whatever isn't added stays on its current page.

## Trying it

```
tools/simhub-properties.py <dashboard folder> props.json      # SimHub running
dotnet run --project tools/djson-convert -- <file> <out> --simhub <SimHub> --properties props.json --display W17
```

The result depends on the property values, as the settings of other plugins are baked in.
