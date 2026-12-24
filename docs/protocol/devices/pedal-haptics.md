# S12 pedal vibration (group `0x4D`)

A three-port pedal vibration module. Each port drives one pedal's motor, and each
pedal owns **nine concurrent effect slots** — independent oscillators the host
feeds a duration, frequency and strength. The plugin decides when and how
strongly to vibrate; the module only produces it.

USB: VID `0x346E`, PID `0x002F`, CDC (a virtual serial port), 115200 8N1.

Plugin implementation: `Protocol/PedalHaptics/MozaPedalHapticsProtocol.cs`,
`Devices/PedalHaptics/`, `Integration/ShakeIt/MozaPedalHapticsChannelsProvider.cs`,
`Devices/Haptics/MozaPedalHapticsBridge.cs`, `UI/Pane/SettingsControl.PedalHaptics.cs`
(S12 Haptics tab). Frame-level regression check:
`tools/pedal-haptics-frame-check` (no capture, hardware or build needed).

## Two envelopes

The same 11-byte vibration payload is carried two ways, and which one to use
depends on how the unit is attached:

| | USB CDC | Extended (routed) |
|---|---|---|
| Length byte | `0x0B` = 11 | `0x0C` = 12 |
| Command | `0x4D` / reply `0xCD` | `0x4D` / reply `0xCD` |
| Address | `0x12` / reply `0x21` | `0x1F` / reply `0xF1` |
| Extended id | none | `0x1E` (30), one byte before the payload |
| Frame size | 16 bytes | 17 bytes |

`0x1F` is not a bus device id — it is the extended-addressing form, meaning "host
1 is talking to an extended device", and the real destination is the `0x1E` that
follows. That extended id **counts toward both the length and the checksum**, so
every payload byte shifts one place right. Everything after it is byte-identical
between the two envelopes.

The same vibration, both ways:

```
USB   7e 0b 4d 12    01 01 02 00 01 01 f4 00 32 80 00 cd → (cks a1)
Ext   7e 0c 4d 1f 1e 01 01 02 00 01 01 f4 00 32 80 00 cd
```

## Payload

```
7e  LEN  4d  ADDR  [1e]   01  SC  PD  SL  EN   DH DL   FH FL   SH SL   CK
                          │   │   │   │   │    └dur┘   └freq┘  └─str┘
                          │   │   │   │   └ enable 1 / disable 0
                          │   │   │   └ effect slot 0..8
                          │   │   └ pedal 1 throttle, 2 brake, 3 clutch
                          │   └ 01 set / 02 query
                          └ vibration command
```

| Payload byte | Field | Notes |
|---|---|---|
| 0 | command | always `0x01` |
| 1 | sub-command | `0x01` set (also stops), `0x02` query |
| 2 | pedal | 1 throttle, 2 brake, 3 clutch |
| 3 | effect slot | 0..8, see below |
| 4 | enable | 1 on, 0 off |
| 5–6 | duration | u16 BE, milliseconds, 1..60000 |
| 7–8 | frequency | u16 BE, plain Hz, 10..100 (slot 8: suspension position 0..100) |
| 9–10 | strength | u16 BE, full scale 65535 |

Every 16-bit value is big-endian. Strength is a fraction of 65535 — `0x3333` =
13107 is exactly 20 %. Perceived vibration is not necessarily linear in it.

Checksum and `0x7E` stuffing are the standard wire rules
(`MozaProtocol.CalculateWireChecksum`); the extended id participates in both.

## Pedal numbering

**1 = throttle, 2 = brake, 3 = clutch.**

Worth stating loudly, because the control box's ports are silkscreened
**CLUTCH / BRAKE / THROTTLE** left to right — the reverse of the id order.
Counting ports left to right and using the position as the pedal id gets throttle
and clutch backwards. Brake is the middle port either way, which is the one a
brake-only install uses and the easiest to verify by ear.

## Effect slots

Nine per pedal, all concurrent. The names are the game events each slot is meant
to represent; the firmware synthesizes nothing from them, so functionally a slot
is just one more independent oscillator on that pedal's motor.

| Slot | Name | Parameters | Stops when |
|---|---|---|---|
| `0x00` | Traction control | duration 1–60000 ms, frequency 10–100 Hz | duration elapses from the last enable frame |
| `0x01` | ABS | as above | as above |
| `0x02` | Lockup | as above | as above |
| `0x03` | Brake threshold | as above | as above |
| `0x04` | Engine vibration | frequency 10–100 Hz; duration must still be valid but is **not** the timeout | ~1 s without an update, or explicit disable |
| `0x05` | Clutch bite point | duration + frequency | duration elapses |
| `0x06` | Gear shift | duration + frequency | duration elapses |
| `0x07` | Wheel slip | duration + frequency | duration elapses |
| `0x08` | Road texture | frequency field carries an integer **suspension position 0–100**, not Hz; duration 0 | ~1 s without an update, or explicit disable |

Slot `0x04` maps engine RPM onto 10–100 Hz — raw RPM in the thousands is not a
valid frequency. Slot `0x08` wants a stream of *changing* positions: the firmware
generates texture from the movement, so a constant position settles to near
silence.

## Streaming and stopping

An effect is held on by streaming: send a short duration faster than it expires
and each frame refreshes the timer. Roughly a 100 ms duration updated every 20 ms
is a reasonable cadence. The upside of this design is that a host crash silences
the motors about one duration later rather than leaving them running.

Stopping is the same command with enable `0` and every parameter zeroed, and it
still carries the full payload:

```
7e 0b 4d 12 01 01 02 00 00 00 00 00 00 00 00 f9      stop brake slot 0
```

Two rules that are easy to get wrong:

- **Stopping one slot does not stop the others.** Disable each slot the plugin
  enabled, individually.
- **Strength 0 is not the same as disabled.** The slot stays enabled.

Disable on pause and exit — but not before every update, which would fight the
stream.

## Query

Sub-command `0x02` reads a slot back. The request must be padded to a full
payload; a truncated `01 02 PD SL` is not accepted.

```
→  7e 0b 4d 12 01 02 02 00 00 00 00 00 00 00 00 fa
←  7e 0b cd 21 01 02 02 00 00 00 00 00 00 00 00 89     disabled, parameters cleared
```

The reply carries `[enabled][remaining ms][frequency][strength]` in the trailing
2 + 2 + 2 bytes. Remaining time is approximate for the timed slots, and
meaningless for `0x04` / `0x08`, which do not expire on duration.

What a reply does **not** prove: a set/stop echo does not mean the parameters
were valid or that the motor moved, and a query reports software effect state,
not measured vibration.

## Reading replies

Replies may arrive in chunks, or several at once. Buffer the bytes, undo the
escaping, use the length to extract complete frames and verify checksums — one
read is not necessarily one frame. The plugin gets this from the shared read path
rather than reimplementing it.

## What the capture shows

`moza.pcap` (2026-09-11) is a mid-session Pit House effect test with the unit
routed behind an R16/R21 wheelbase, so every frame in it uses the extended
envelope. Four bursts, each a run of retriggers ended by one stop frame:

| t (s) | pedal | slot | duration | frequency | strength | resend |
|---|---|---|---|---|---|---|
| 2.57–4.16 | brake | `0x02` Lockup | 50 ms | 50 Hz | 32767 (50 %) | 32 ms |
| 5.88–7.40 | brake | `0x08` Road texture | 100 ms | position 100 → 37 → 100 | 32767 (50 %) | 32 ms |
| 9.73–11.13 | throttle | `0x00` TC | 200 ms | 81 Hz | 40631 (62 %) | 104 ms |
| 12.60–14.08 | throttle | `0x07` Wheel slip | 400 ms | 40 Hz | 20315 (31 %) | 234 ms |

Two things to note. The road-texture burst's sweeping middle field is a
suspension position, not a frequency — which is why it moves smoothly while
strength holds still. And that burst carried a duration of 100 ms where the slot
takes 0; harmless, since the slot ignores duration as a timeout, but the plugin
follows the documented shape and sends 0.

The unit also narrates itself on the existing Param Reader / Debug Log channel
(group `0x0E`, cmd `1E 05`):

```
[INFO]pedal_vibration_ffb.c:602 FFB channel: 2 duration : 50
[INFO]daemon.c:56 Pedal vibration heartbeat log
device connected: pedal_uart
   MeanLossRate: 0.00002 %   MeanRecvGap: 4.83364 (ms)   MaxRecvGap: 83.00000 (ms)
```

`device connected: pedal_uart` is a hotplug announcement. The log repeats on a
throttled ring unrelated to command boundaries — it kept reporting `duration : 50`
through a burst whose duration field held 100 — so it is a rate-limited
last-message repeat, not a per-effect trace.

## Pedals wired into the unit

A pedal set can be wired into the S12 instead of a wheelbase or hub; Pit House
supports this hookup. The pedals then sit behind the S12's CDC port as bus device
`0x19`. In bundle `MYMT5BM1` (SRP2 into an S12 on USB, R9 base, no Universal Hub
enumerated) the S12 pipe carried the pedals' own `pedal_diagnostic.c` block on
group `0x0E` from `0x91` (`PD Linked:[T 1 B 1 C 1]`, per-pedal min/max/angle,
`Sensor Dir`, `P-Sens raw`), while the base pipe never answered the `0x19`
presence probe.

The USB lane therefore carries a `RelayedPedalsLane` (`Devices/Common/RelayedPedalsLane.cs`)
that probes `0x19` on the S12 pipe and, on the ACK, becomes `PedalsOwner` with its
own device manager, retransmit tracker and prober — the same handling the
Universal Hub pipe gets. The host→`0x19` direction through the S12 had not been
captured when this was added; the Diagnostics `S12 pedal vibration` section shows
whether the pedals answered (`answered=`) and own the writes (`ownsWrites=`).
Bundle `8EJTVB5M` confirmed it: the SRP2 ACKed on the S12 pipe, its settings read
back, and the routed mBooster model probe read `SRP2`.

Live positions come from the S12's HID, read as a pedal set (`MozaHidClass.Pedals`,
Rx/Ry/Rz → throttle/brake/clutch). Pedal axes are only taken from the HID device
whose pipe owns the pedals (`MozaHidReader.PedalAxesSource`): the R9's report keeps
its own pedal axes with nothing attached, and in `8EJTVB5M` its resting value held
the brake bar at 100 % while the S12's HID went unread.

## How the plugin uses this

**Options › Haptics › Pedal haptics** picks what drives the unit:
**Plugin S12 tab**, **ShakeIt per pedal** or **ShakeIt combined**
(`PedalHapticsSource` + `PedalHapticsCombinedDevice`). ShakeIt is the default. Both sources
write the same slots, so exactly one does: with the plugin tab chosen the
ShakeIt devices read as disconnected and their posts and clears are dropped
(`PedalHapticsRoutedToShakeIt`). On SimHub older than 9.12 ShakeIt can't host
the device, so the plugin tab takes over whatever is stored.

### Plugin S12 tab

`PedalHapticsEffectWorker` (20 ms tick) renders one card per firmware channel,
each sent to **its own named slot** on every pedal ticked on the card — the
slot numbering in the table above is used as named here, unlike the ShakeIt
path. Trigger, frequency and intensity are each a slider or a formula, as on
the wheelbase LFE tab; a frequency formula's 0..100 output is rescaled into the
card's band. Settings are per profile (`MozaProfile.PedalHaptics`).

- **Level** trigger: streamed while non-zero, through the scheduler below.
- **On-change** trigger: one burst of *Pulse length* per accepted edge
  (neutral suppression and debounce as on the LFE tab). On a timed slot that is
  **one enable frame carrying the pulse as its duration** — the unit stops it
  by itself, so no disable follows (`PostBurst`). Engine (4) and Road Texture (8)
  don't time out on duration, so those stream for the pulse length instead.
- **Road Texture** carries a position. Its default is `AzomPlugin.RoadPosition`:
  vertical acceleration, high-passed and centred on 50, since SimHub has no
  generic suspension-travel channel. The scale assumes m/s² and is unverified
  against a live replay.
- Default triggers use SimHub's `ABSActive` / `TCActive` / `Gear` / pedal
  positions and the plugin's `AzomPlugin.WheelLockup` / `AzomPlugin.WheelSlip` (0/1, the
  same detection as the mBooster Lockup / Wheel Spin — see "Wheel lock / spin
  source" in [mbooster.md](mbooster.md); 0 when the game gives no source).
  Every card starts disabled.

No SimHub device definition is deployed for the plugin tab; existing S12
devices are left in place.

### ShakeIt layouts

Two SimHub device layouts:

- **Per-pedal** — `MOZA S12 Throttle`, `MOZA S12 Brake`, `MOZA S12 Clutch`, each
  with its own ShakeIt profile and effect defaults. A user assigns an effect to
  the pedal they want it on, and that is the whole setup.
- **Combined** — one `MOZA S12 Pedal Haptics` device with a channel per pedal.
  Each effect ticks the pedals it plays on (all three until the user changes
  it, as SimHub's stock providers default).

Only the selected layout's definition is deployed, and the other is never
deleted, so a user switching over keeps the old devices to copy effects from.
The unselected layout's devices read as disconnected and post nothing — their
`Stop`/`Clear` are gated too, or an idle device's teardown would silence the
active one's pedals. Switching clears every pedal's latest state, since the
scheduler would otherwise keep re-sending what the old layout left playing.

### Effects are assigned to oscillators automatically

The channel grid is **not shown in SimHub**. Only two things call
`IShakeItChannelsInfoProvider.GetChannels`, and they are separated by thread:
the tone mixer (data thread, every tick) and the per-effect checkbox list (WPF
thread, once when an effect's settings control is built). The 10 Hz preview timer
only calls `UpdateEffectsPreview` and never reaches the mixer, so no output is
ever driven from the UI thread. The provider therefore hands the mixer all eight
oscillators and the UI none — the routing still happens, the user just never sees
a grid to fill in. Internal code reads the real list directly; only SimHub's UI
query gets the empty one.

Each device exposes eight ShakeIt channels, one per interchangeable hardware
slot (0-7). Channel N drives slot N — that part is a plain address translation.

Assignment is what the user never sees, and it follows the effect's on/off
switch. SimHub has no hook for that — `LoadDefaultPlatformSettings` only runs on
Add effect / Reset effect, never for the stock 24-effect profile, and
`CreateDefaultActivationFor` has no channel index — so the device extension
sweeps the profile every 10 data ticks
(`MozaPedalHapticsBridge.SyncOscillatorAssignments`):

- A switched-on effect (its own `IsEnabled` and every enclosing group's, the same
  test `ProcessEffects` applies) that does not drive exactly one oscillator on
  every placement gets the **least-used** oscillator among switched-on effects.
- A switched-off effect has its oscillator released. Nothing is lost: SimHub's
  Test button does nothing on a switched-off effect either.
- Groups carry no tone and are never assigned.

So effects spread across the module's own mixer at their own frequencies instead
of collapsing into one tone, idle effects hold nothing, and nobody opens the
channel list to arrange it. Two notes:

- **Assignment is per effect, not per firing.** `UpdateOutput` only hands over
  one already-mixed value per channel, so individual effects are invisible at
  runtime; past eight switched-on effects, some share an oscillator.
- **Sharing is harmless.** ShakeIt sums the effects on a channel before the
  value arrives, and the slots are interchangeable.

#### Combined device

The same assignment, run once per pedal (`SyncCombinedOscillatorAssignments`).
One activation dictionary per effect carries both the user's ticks and the
hidden assignment, by channel id:

| Id | Meaning | Seen by |
|----|---------|---------|
| 0..2 | Pedal ticks (throttle, brake, clutch) | UI and mixer |
| 3 + pedal×8 + oscillator | Oscillator assignment | Mixer only |
| -1 | "Ticks seeded" marker, never enabled | Neither |

Both callers walk ids from 0, so the ticks must come first; the mixer's tones
for ids 0..2 are dropped in `UpdateOutput`. A placement gets an oscillator in a
pedal's block only while that pedal is ticked on it. Ticks are seeded all-on by
the sweep, not by `CreateDefaultActivationFor` — that has no channel index and
must return off for the oscillators, and the mixer creates the tick entries
first. The marker keeps a user who unticks every pedal from being re-seeded.

Road Texture (slot 8) is not one of the eight. It takes a suspension position
rather than a tone, so it cannot serve as a general output; only the plugin
tab drives it.

### Emission

Three pedals x nine slots is 27 addressable outputs (ShakeIt uses 24 of them),
but only live ones are sent. Effect output is latest-state, pulled by the
connection's write loop through the 4 ms paced gate
(`PedalHapticsEffectScheduler`, an `IPacedFrameSource` taking turns with the
LED lane and the one-shot FIFO). Each frame is built from the newest posted
value at the moment it can go out, so a busy link lowers the update rate rather
than delaying anything. Staleness is tracked per slot, so a slot its producer
stopped posting goes silent even while the same pedal's other slots stay fresh.

Service order: disables first (a missed one leaves a motor buzzing for the rest
of its duration), then live slots more than 250 ms unsent, then enables and
firmware-timed bursts, then the longest-unsent live slot. A live slot is re-sent when its strength or
frequency changes, at most every 20 ms, and otherwise every 100 ms against its
500 ms duration.

The gate carries at most ~250 frames/s, shared with everything else on the pipe.
An earlier build pushed up to 8 frames per 20 ms tick (400/s) into the FIFO;
past about five live slots the queue grew without bound and effects played
seconds late — bundles `QK7EC6FQ` and `Y2MYEM9E` measured 2–4 s against a
SimHub replay.

### Keepalive is mandatory on a dedicated lane

The module never speaks unprompted, and once detected the plugin has nothing to
say to it while no effect is running. On its own USB port that means the lane
goes completely silent — and `MozaSerialConnection`'s half-open watchdog closes
any port with no inbound for 30 s. Every other MOZA device is chatty enough that
this never fires; this one is the exception.

Left alone the failure is quiet and confusing: the port closes 30 s after
connecting, detection stays latched so nothing reopens it, and effects appear to
work only if you trigger them inside that first 30 s window. Reported as
`TWV94SPY` — "clicking Test makes it work, but once I exit the test and go back
in, it stops functioning".

So the registry sends a presence query on every connected lane each 5 s poll
tick. It costs one 16-byte frame, sits well inside the 30 s window, and doubles
as the liveness check. Readiness is gated on a lane being detected **and**
connected, so a dropped lane reports disconnected rather than silently
swallowing frames.

### Detection

Detection uses a query rather than a bus heartbeat: any well-formed answer proves
the device speaks the vibration protocol, where a heartbeat only proves something
is there. A USB unit is found by PID; a routed one has no port of its own, so a
lane is registered speculatively on each connected pipe and its query decides —
nothing reaches the wire until the unit answers.

Three definitions sharing one PID is fine — the wheel definition already binds
the base's PID the same way. Each pedal device resolves which motor port it
drives from its own DeviceTypeID.

## Note on group `0x4D`

[`open-questions.md`](../open-questions.md) records a lone `0x4D` frame in an AB9
capture as Razer noise on a multi-vendor bus. That remains true of that frame, but
`0x4D` is a real group: it is this command.
