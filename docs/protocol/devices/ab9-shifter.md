## AB9 active shifter (2026-04-24)

**Status (2026-10-29, `0x0B` value is an RPM-driven damper coefficient, not a phase counter)**: bundle `JCB5WQ8K` (plugin 1.7.1, Assetto Corsa) reported the lever "possessed" for ~15 s out of every ~40 s while engine vibration ran. The plugin drove `0x0B` payload 5-8 from a free-running 16-bit accumulator (`+39`/pair at idle, 48 Hz), which wrapped every **35.0 s** in the bundle's capture and sat at ≥ `0x8000` for 17.5 s of each cycle. `0x0B` is Set Condition on the two **Damper** effects (indices 2, 3 — see the next status block), so that field is the damper coefficient; a value ≥ `0x8000` is negative damping when read as signed. Re-decoding `usb-capture/AB9/ab9-pithouse-engine-vibration-intensity-2.pcapng` against its own RPM telemetry: PitHouse's value is **bounded 42..7722, moves both directions, and tracks `≈ 9800 × (1 − rpm/maxRpm)`** (7722 at the steady idle fraction 0.212 = 9800 × 0.788; ~50 at redline; ratio 9670–9920 through the sweeps). Never ≥ `0x8000`; fastest change ~11,400/s. One car only (redline 18,800), so `(1 − fraction)` vs an absolute-RPM law is not separable from this capture. Plugin now sends `EnginePulseCoefficientFullScale (9800) × (1 − RedlineFraction)`, slew-limited at 12,000/s and clamped to `0..9800` in `SendEnginePulsePair`. The "monotonic phase counter" wording elsewhere on this page is retracted.

**Status (2026-08-06, group-0x20 second byte resolved = effect index; shift-force ramp corrected)**: a user diagnostics bundle (CS V2.1 + AB9, plugin `1.5.2-dev.924121d`, report "AB9 gear shifts get a bit violent after playing for a while") carried the AB9's own **group-0x0E firmware log** across the FFB init handshake, which settles the open question below:

```
h2b 7e 02 20 12 07 03  →  b2h a0 21 07 01  +  [INFO]ffb.c:682 New Effect Index:1, Type:3.
h2b 7e 02 20 12 07 09  →  b2h a0 21 07 02  +  New Effect Index:2, Type:9.
h2b 7e 02 20 12 07 09  →  b2h a0 21 07 03  +  New Effect Index:3, Type:9.
h2b 7e 02 20 12 07 01  →  b2h a0 21 07 04  +  New Effect Index:4, Type:1.
h2b 7e 02 20 12 07 04  →  b2h a0 21 07 05  +  New Effect Index:5, Type:4.
h2b 7e 02 20 12 07 01  →  b2h a0 21 07 06  +  New Effect Index:6, Type:1.
```

> 1. **The AB9 runs a HID-PID effect table, and the second byte of every `0x0A` / `0x0B` / `0x08` / `0x0D` frame is the device-assigned effect index** — not a fixed sub-command. The alloc-type bytes are HID-PID effect types (`1` Constant Force, `3` Square, `4` Sine, `9` Damper), and each set-parameter report id the host uses matches the type allocated at the index in its second byte:
>
>    | report | second byte → index | alloc type | report meaning |
>    |---|---|---|---|
>    | `0x0A` | 1, 5 | Square, Sine | Set Periodic (magnitude16 + period24) |
>    | `0x0B` | 2, 3 | Damper, Damper | Set Condition |
>    | `0x08` | 4, 6 | Constant, Constant | Set Constant Force (magnitude16) |
>    | `0x0D` | 1..6 | — | Effect Operation → start effect |
>
>    A fresh device hands out `1..6` in alloc order, but the assignment is per-session — which is exactly why the 2026-05-31 capture showed `0a04`, `0b01`/`0b02` instead of `0a05`, `0b02`/`0b03`. Hardcoding the indices is therefore wrong; `MozaAb9DeviceManager` now latches them from the `a0 21 07 <idx>` ACK stream (`Ab9Effect` enum = alloc slot, wire byte resolved through it), defaulting to `1..6` if an ACK is missed.
> 2. **`0x08` sets the magnitude of the two constant-force effects that the shift triggers start** — it is the gear-shift kick amplitude, not an engine-cycle phase signal. `EngageForce` (alloc slot 3) takes the negative half, `NeutralForce` (slot 5) the positive one; PitHouse emits a short ascending burst (`24, 295, 419, 517` over 63 ms) immediately before the `0x0D` start.
> 3. **Root cause of the "violent shifts" report.** `Ab9EngineVibrationWorker` drove `0x08` from a monotonic phase accumulator (`+100` every 260 ticks ≈ 2.86 s of streaming, clamped at ±32000, reset only on plugin reload) per the since-retracted "magnitude = current phase position" replication rule below. Because `0x0D` engage/disengage starts those same effects, every gear engagement fired at whatever the accumulator had reached — saturating after ~15 min of driving, cycling through zero every ~30 min. The bundle caught it at `08 04 58 ac` / `08 06 a7 54` = **±22700, 44× PitHouse's observed peak** and 1.7× the shift square wave's own full scale (`0x332C`). The user's intensity slider only scaled the `0x0A` square wave; the constant force was unscaled. Fixed by removing the accumulator emission from the worker and emitting the intensity-scaled ramp from `SendGearShiftTrigger` instead.
> 4. **This firmware rejects the `0x13` commit frame**: `7e 03 20 12 13 00 00` → `[ERRO]serial_cmd_pull_main.c:699 Main_ctrl, unexpect sub_cmd : 19` (19 = 0x13). Harmless — the six allocations are already live when it is sent — but it is not a real commit on this firmware revision.

**Status (2026-05-31, engine-vib intensity + K corrected against ground-truth RPM)**: a direct USB capture recorded the AB9 stream *and* the wheel-dashboard telemetry (real Rpm/MaxRpm/Gear) simultaneously — `usb-capture/AB9/ab9-pithouse-engine-vibration-intensity-2.pcapng`, freq slider held at 100 Hz, intensity stepped 100→60→40 % with idle↔redline revs at each level (car redline 18800 RPM). Decoded via `tools/ab9-rpm-correlate`. Three corrections to the 2026-05-24 model:
> 1. **Intensity is the 16-bit `0x0A 0x05` "slot" field, encoded linearly** `field = round(intensity% × 65.5)` (100 %→`0x1996`=6550, 60 %→`0x0F5A`=3930, 40 %→`0x0A3C`=2620; slider-drag intermediates land on intensity×65.5 too). It is **not** the pulse-pair rate, and the field is **not** a DirectInput effect handle — the "binary `0x1996`↔`0x0000`" reading was an artefact of only ever observing 0 % and 100 %.
> 2. **Pulse-pair (`0x0B`) emission rate is CONSTANT ~48 Hz** (median inter-pair 20.8 ms), flat across rpm-fraction 0.2..1.0 and across intensity 100/60/40 %. amp16 stays `0x2328`. The "1.7→34 Hz, intensity-attenuated" model was wrong.
> 3. **Pitch: the freq slider is the buzz frequency AT REDLINE**, scaled by RPM fraction below it — `audible = freqSlider × (rpm/maxRpm)`, so `period = FreqTickHz × maxRpm / (rpm × freqSlider)` with `FreqTickHz = median(period × rpm/maxRpm × freq) = 636,553 × 100 ≈ 6.366e7`. The capture (one car, redline 18,800) gives an *effective* `K = period×rpm×freq = 1.197e12`, but a fixed K can't also explain the earlier Cayman GT4 phone-mic (~100 Hz at its 7,700 redline, slider 100); `K = FreqTickHz × maxRpm` reconciles both, so the period scales with the car's redline rather than using a fixed K. (maxRpm-scaling is inferred from reconciling the two cars + the intended slider semantics, not provable within a single-car capture.) Sub-command bytes differed in this capture (`0a04`, `0b01`/`0b02` vs the prior `0a05`, `0b02`/`0b03`) — **resolved 2026-08-06: the 2nd byte is a session-allocated effect index**, see the status block above. Implemented in `Devices/Haptics/Ab9EngineVibrationWorker.cs` + `MozaAb9DeviceManager.cs`, which **floors the rendered frequency at 20 Hz** (`MinAudibleHz`, itself capped by the slider value so a low setting still moves the pitch): the redline-referenced model drives `audible` → 0 with RPM, and bundle `CZBQDYW6` (slider 40, 8,500-rpm redline, sat at 1,500 rpm) spent 65 % of its active frames below 10 Hz — median 7.1 Hz, 74 % at periods longer than any emitted in this capture — and was reported as engine vibration not working. 20 Hz is the bottom of this capture's own measured range (rpm-fraction 0.2 at slider 100 → period 3.18M). Sections below retain the 2026-05-24 wording inline; the points above supersede the intensity/slot/pitch claims.

**Status (2026-05-24, engine-vib intensity correction)**: engine-pulse-pair frame layout was off-by-one against PitHouse (`BuildEnginePulseFrame` wrote 4 zero pad bytes before the phase counter; PitHouse uses 3), so amp16 landed in the device firmware's trailing-zero slot and the firmware was reading our protocol tag byte `0x04` as the amp16 high-byte. Effective device-side amp16 only varied in `0x0400..0x0423` regardless of slider position — root cause of the user-reported binary engine-vib intensity. Frame layout now matches PitHouse byte-for-byte (verified against 17,603 capture frames). Intensity slider now modulates pulse-pair *emission rate* (not amplitude) — amp16 is held at the constant `0x2328` PitHouse uses. See "Engine vibration is host-rendered" and `0x0B 0x02 / 0x0B 0x03` sections below for the corrected protocol facts.

**Status (2026-05-24)**: full PitHouse-replicating implementation in `Devices/Ab9/MozaAb9DeviceManager.cs` — FFB init handshake, multi-stream worker (engine-vib `0x0A 0x05`, pulse pair `0x0B 0x02/03`, triggers `0x0D 0x01..0x06`, low-rate signed pair `0x08 0x04/06`), corrected `0x1E` read group, bus-hint detection, **event-driven per-shift triggers** (`0x0D 0x01` + `0x0D 0x04`/`0x0D 0x06` fired from `AzomPlugin.CheckAb9GearshiftEvent` on each SimHub gear-string transition). Verified on real AB9 hardware: detection latches to "AB9 connected" within ~1 s, engine rumble fires with intensity/frequency sliders driving amplitude and oscillator period, H-pattern + slider config + gear-shift vibration all working.

**Status (2026-05-15)**: prior PitHouse-replication landed without per-shift triggers, on the (later-disproved) hypothesis that gear-shift feedback was firmware-driven without host involvement. Engine-vib worked but gear-shift rumble was silent — corrected in 2026-05-24.

Captures: `usb-capture/AB9/{Shifter mode change,PitHouse settings change,Launch and H-pattern gear engage,SQ gear change}.pcapng` plus event-time spreadsheet `Moza AB9.xlsx`. Captured on Windows host with PitHouse driving the shifter while wheelbase was also attached. Engine-vibration streams decoded against `sim/logs/ab9-game-20260513.jsonl` (PitHouse + Assetto Corsa, 942,634 frames, 40.9 min) — see `tools/ab9-decode-session` for the analysis pipeline.

### USB enumeration

AB9 enumerates as its **own** Moza composite USB device (VID `0x346E` PID `0x1000`), parallel to the wheelbase (PID `0x0006`). Same 3-interface layout: CDC ACM (EP 0x02 OUT / 0x82 IN, the Moza protocol bus) + HID (EP 0x03 OUT / 0x83 IN). Host writes to the AB9 use the AB9's own CDC pipe — they do **not** route through the wheelbase. HID-OUT (0x03) was never used in any capture; all configuration travels on CDC.

### HID input report — gear buttons (2026-10-24)

HID-IN (EP 0x83) carries the gear as a held button; the buttons name the **logical gear**, so the selected `D3` layout only decides where each gear sits in the gate. Map verified by users on live AB9s; the AB6 is the same. Buttons as SimHub joystick buttons (0-based `_Bnn`):

| Button | Meaning |
|---|---|
| `B00` | R |
| `B01`..`B08` | gears 1..8 |
| `B12` | sequential push (gear down) |
| `B13` | sequential pull (gear up) |

No gear button held = neutral. Read by `MozaHidReader` (`MozaHidClass.Ab9`) into `MozaData.Ab9ButtonStates`, decoded by `Devices/Ab9/Ab9Gear.cs`, drawn by `UI/Controls/Ab9GateView.cs`.

Address-disambiguation (only Moza devs in capture): wheelbase OUTs target dev IDs 0x13/0x14/0x15/0x17/0x19/0x1A/0x1B/0x1E (full sub-bus). AB9 OUTs target only `Main/Hub (0x12)` — confirms AB9 has its own internal "Main" with no sub-devices.

### AB6 sibling — PID `0x1002` (2026-08-03; wire captures 2026-09-13 / 2026-09-25)

A user diagnostics bundle (`2026-08-03_CS-Pro_1.5.3_HBNKHSF5`) enumerated a second active shifter alongside an R21 (`0x0000`). The device identifies itself in its HID product string, so the PID↔model mapping is confirmed:

```
COM6  VID 0x346E  PID 0x1002   HID product string: "MOZA AB6 FFB Base"
```

HID descriptor: 8 GenericDesktop axes (`0x30`..`0x37`) + 128 buttons — the same generic MOZA composite descriptor the wheelbases report, so it carries no model information.

That bundle had no AB6 wire traffic (the since-retired `DisableAb9Detection` was on). Two later bundles do, both native Windows with the link alive through submit:

- `5KHRJ6NF` — plugin 1.6.0, AB6 on `COM6` alongside an R21 (`0x0000`), ~104k `ab9`-lane frames.
- `NFZZA32E` — plugin 1.6.2, AB6 as the **only** MOZA device (no wheelbase), ~23k `ab9`-lane frames.

**Settled by these captures** (values from `NFZZA32E` unless noted; identity strings identical in both):

- **The identity cascade answers the AB9 probe set unchanged.** `7e 00 09 12` → `89 21 00 ff`; groups `0x02/0x04/0x05/0x06/0x07/0x08/0x0F/0x10/0x11` all answer on dev `0x21`. Model strings:

  ```
  87 21 01  "BA2 # MOT-1-V01"
  88 21 01  "AS23-BA2-HW BM-C"
  8f 21 01  "AS23-BA2-MC BA2"
  ```

- **Group `0x1E` reads answer for every AB9 cmd id**: `D3`=`06`, `D6`/`AF`/`B0`/`B2`/`A9`=`0x32` (50), `D4`=`00`, `5D`=`00`, `D7`/`D8`=`0x7FFD`. Group `0x2B` reads `01`/`02`/`04` answer (`04` = `0x0DAC` = 3500).
- **FFB alloc is identical.** The six `20 12 07 <type>` allocs ACK as `a0 21 07 01..06`, and the device's own log confirms the same HID-PID table (`[INFO]ffb.c:707 New Effect Index:1, Type:3.` … `Index:6, Type:1.` — AB9 logs the same from `ffb.c:682`).
- **The `0x13` commit is not rejected with the AB9's `unexpect sub_cmd : 19`.** The only warning in the window is `[WARN]steer_serial_cmd.c:58 unexpected parameter at line:2662`, logged *before* the `0x13` frame was sent; its trigger isn't identifiable from the capture.
- **Layout write on connect**: 1.6.2 (`NFZZA32E`) sent no `1F 12 D3` write (stored `0x06` = profile default), only `1F 12 5D 00` (acked `9f 21`). 1.6.0 (`5KHRJ6NF`) wrote `5D`, `D3` and all five sliders back at connect, each equal to the value just read; all acked `9f 21`, no firmware complaint.

**Hardware (per device owner):** AB9 and AB6 are both FFB bases that take an optional flight stick; the AB6 base additionally carries its own buttons, which the AB9 lacks. The plugin surfaces none of the AB6 base buttons.

**The firmware log reports the stick as a separate sub-device.** Two log sources: dev `0x21` (`[INFO]main_diag.c:131 Base heart beat log`, `device connected: stick_reg`, ~60 s cadence) and dev `0x31` (`[INFO]stick_diag.c:126 Stick heart beat log`, with `thumb_x` / `thumb_y` / `axis_z` hall-sensor calibration and `hall_button work_mode: [work_mode: 1]`, ~60 s cadence). Whether the AB9 tab's shifter settings (gate layouts, gear-shift vibration) do anything on an AB6 is unverified.

`5KHRJ6NF` caught the AB6 booting (`sys run_time` puts boot ~3 s before the plugin connected; the port was absent from the registry 5 s earlier). Its startup log (dev `0x21`):

```
[INFO]param_manage.c:1649 Param: 2 Init Successfully
[INFO]stick.c:1346 Stick compatible mode is changed to mode 0
[INFO]main_diag.c:90 Base Start up log
base:APP version: 1.1.5.2
base:usb_mode: 0
base:base_work_mode: 1
base:report_desc_mode: 0
base:yaw_connection_detect_threshold: 60.00000
base:stick_pov_hat_mode: 0
base:user_selected_stick_id: 0
base:yaw_calib_min: 120   yaw_calib_mid: 170   yaw_calib_max: 220
[INFO]steer_cali.c:368 axis1 estimate torque is 0.04999
[INFO]steer_ctrl.c:308 Axis0_angle_range = 3.89643.
[INFO]steer.c:1427 steer set mode: 1
```

In `5KHRJ6NF` the heartbeat never logs `device connected: stick_reg` and no dev-`0x31` stick log appears over ~40 min, unlike `NFZZA32E` — consistent with no stick fitted, so `stick_reg` / dev `0x31` presence is the stick-attached signal. Its stored reads also differ: `5D`=`01`, `D7`/`D8`=`0x0000` (vs `00` / `0x7FFD`), sliders at user values (`D6`=100, `AF`=75, `B0`=90, `B2`=60, `A9`=90).

**Still open:**

- Whether `D3` layout values, the group-`0x1F` sliders, or the group-`0x20` engine-vib/gear-shift streams have any effect on an AB6 — the device ACKs them (`a0 21`), which proves nothing about behaviour.
- Whether the AB9-calibrated magnitudes (`EngineVibIntensityFullScale` `0x1996`, `EnginePulseAmpFullScale` `0x2328`, `MaxGearShiftIntensityRaw` `0x332C`, `Ab9EngineVibrationWorker.FreqTickHz`) apply.
- What PitHouse sends to an AB6 — no PitHouse-side AB6 capture exists.

### Shifter mode set — `Group 0x1F → dev 0x12, cmd 0xD300`

Frame shape: `7E 03 1F 12 D3 00 <val> <chk>`, one 8-byte CDC OUT frame on the AB9.
Ten layouts, contiguous over `0x00..0x09`:

| Layout | `Config Data` byte | Source |
|---------------|--------------------|--------|
| 5+R Layout 1 | `0x00` | capture |
| 5+R Layout 2 | `0x01` | device owner |
| R+5 Layout   | `0x02` | device owner |
| R+6 Layout   | `0x03` | device owner |
| 6+R Layout 1 | `0x04` | capture |
| 6+R Layout 2 | `0x05` | capture |
| 7+R Layout 1 | `0x06` | capture |
| 7+R Layout 2 | `0x07` | capture |
| R+8 Layout   | `0x08` | device owner |
| Sequential   | `0x09` | capture |

The `R+n` layouts place reverse ahead of first rather than past top gear, which is
why they interleave with the `n+R` ones instead of forming their own block.

**Firmware 1.1.6.2 redrew `0x01` (5+R Layout 2)** (per device owner; bundle
`F0W2VVDJ` is an AB9 on 1.1.6.2 with `0x01` stored). Applies to AB9 and AB6:

| Firmware | Top row | Bottom row |
|---|---|---|
| < 1.1.6.2 | 1 / 3 / R | 2 / 4 / 5 |
| ≥ 1.1.6.2 | R / 2 / 4 | 1 / 3 / 5 |

The firmware version is the group-`0x04` identity reply (`7E 04 04 12 00 00 00 00`
→ `84 21 <4 bytes>`), wire order `[major, minor, build, patch]`, displayed
`major.minor.patch.build` like the wheelbase: `01 01 02 06` = 1.1.6.2. The HID gear
buttons still name the logical gear, so only the drawn gate changes
(`Devices/Ab9/Ab9GateLayouts.cs`).

Rows marked *capture* are the six mode-change events at 5/10/15/20/25/30 s in the
shifter-mode capture — PitHouse only ever exercised those, which is why `0x01..0x03`
and `0x08` were long recorded here as unexplained gaps. They are not gaps: all four
are real layouts (2026-09-01). Bundle `W603C6RV` independently shows the firmware
accepting and persisting `0x03` and `0x08` written from the plugin — `0x03` came back
at connect from a previous session, so the value round-trips through the AB9's own
storage rather than merely being echoed.

Read the stored layout back with `7E 01 1E 12 D3` → `9E 21 D3 00 <val>`. That is the
only way to confirm a write landed: the group-`0x1F` write ack is a bare zero-length
`7E 00 9F 21 4B` that carries no value echo.

### Stored-on-device settings — `Group 0x1F → dev 0x12`

PitHouse-settings capture wrote 6 of the 10 sliders as 8-byte `Group 0x1F` frames with single-byte payload (decimal value):

| PitHouse slider                 | Cmd ID  |
|---------------------------------|---------|
| Gear Shift Mechanical Resistance | `0xD600` |
| Spring                           | `0xAF00` |
| Natural Damping                  | `0xB000` |
| Natural Friction                 | `0xB200` |
| Maximum Output Torque Limit      | `0xA900` |

Plus one larger write for **Gear Shift Vibration** (slider event at t=25s/30s in capture): 24-byte CDC frame, `Group 0x20 cmd 0x0A01`, 17-byte payload (the dissector mislabels group 0x20 as "Base Ambient LED Write"). Payload encodes the trigger pattern; high-value byte differs between intensity 100 (`33 2c …`) and intensity 0 (`00 00 …`) at the same payload offset.

### Mode / online toggle write — `Group 0x1F → dev 0x12, cmd 0x5D` (2-byte payload) (2026-06-14)

PitHouse's shifter ↔ flight-sim mode toggle is a **2-byte-payload** write on `Group 0x1F`, distinct from both the 3-byte slider write (`<cmdId> 0x00 <value>`) and the 3-byte mode-layout write (`D3 00 <val>`):

```
Write: 7E 02 1F 12 5D <val> <chk>     (2-byte payload — <cmdId=0x5D> <value>)
Ack:   7E 00 9F 21 4B                 (bare group-0x1F write ack, no value echo)
```

| PitHouse toggle | `value` | Frame |
|---|---|---|
| Flight-sim mode | `0x00` | `7E 02 1F 12 5D 00 1B` |
| Shifter mode (default) | `0x01` | `7E 02 1F 12 5D 01 1C` |

> **Mode↔value mapping corrected 2026-06-17.** The 2026-06-14 table had the two
> values backwards (`0x00`=Shifter, `0x01`=Flight-sim). Verified against hardware:
> `0x00` puts the AB9 in **flight-sim** mode and `0x01` in **shifter** mode. The
> captured frames themselves are unchanged — only which PitHouse UI mode each
> corresponds to was mislabelled. Plugin `Ab9InputMode` enum, the input-mode
> combo Tags, and `MozaCommandDatabase` comment were swapped to match.

`0x5D` is the same cmd-id PitHouse reads on `Group 0x1E` as the device's online/ready flag (`7E 02 9E 21 5D 01 AA`, 1-byte value); here it is *written* on `0x1F` with a 2-byte payload to flip the mode.

The device replies with the bare ack `7E 00 9F 21 4B` (the standard group-0x1F write ack — zero-length payload, not a value echo) and updates state. PitHouse re-emits the toggle at ~3 Hz until it receives this ack, then latches and stops; a handler that drops the frame (e.g. expecting only the 3-byte slider form) makes PitHouse spam the write indefinitely.

**Sim/plugin note:** group-0x1F write handlers must accept a 2-byte `<cmd> <value>` payload, not only the 3-byte `<cmd_hi> <cmd_lo> <value>` slider form. `sim/ab9_sim.py` `_h_write` guarded on `len(payload) < 3` and dropped this frame as `drop:write_short`; corrected 2026-06-14 to handle the 2-byte form (update state, return the bare ack).

### Sliders that produced **no** USB write

Four PitHouse-settings events generated **zero** host→device packets on either USB device:

- **Gear Damping** (events at 15s, 20s)
- **Gear Notchiness** (35s, 40s)
- **Engine vibration intensity** (45s, 50s)
- **Engine vibration frequency** (55s, 60s)

Verified across both EP 0x02 OUT (CDC) and EP 0x03 OUT (HID, never used) on the AB9, and across all OUT pipes on the wheelbase. The slider moves were real (different from/to values per spreadsheet), so PitHouse either: (a) batches these to an "Apply" / save action that wasn't pressed during this capture, (b) renders engine vibration host-side and streams it as continuous output (not configuration), or (c) caches them locally until the next session/connect. Not yet disambiguated — needs a capture with the Apply button pressed, or a SimHub-driven RPM telemetry stream while engine-vib intensity is non-zero.

### Shift-trigger feedback — corrected 2026-05-24

The 2026-04-24 capture pair (H-pattern 1st→7th + reverse over 30 s, SQ gear up/down over 14 s) appeared to contain **no host→device FFB writes** during shifts, leading us to conclude shift feedback was firmware-driven via the AB9's mechanical engagement sensor with the host playing no real-time role.

**That conclusion was wrong.** Two follow-up captures in 2026-05-24 (`usb-capture/AB9/all_gears.pcapng` cycling every gear, `usb-capture/AB9/1-N.pcapng` cycling 1↔N) with PitHouse + Assetto Corsa show PitHouse fires **per-shift host→device triggers on Group 0x20**:

- **`0x0D 0x04`** (3-byte frame `7e 03 20 12 0d 04 01 <chk>`, never observed at idle in the 40-min 2026-05-13 reference) — fires when entering any non-neutral gear. Device ACKs with the standard `0xA0` generic FFB response.
- **`0x0D 0x06`** (3-byte frame `7e 03 20 12 0d 06 01 <chk>`, also unseen at idle) — fires when entering neutral.
- **`0x0D 0x01`** (Sparse) — rate jumps from ~0.10 Hz at idle to ~1.2 Hz during gear cycling, accompanying each `0x0D 0x04` / `0x0D 0x06`. The same trigger family was tagged "phantom-shift-causing" in the 2026-05-15 doc — that was correct observation, wrong diagnosis: the rumble we labelled "phantom" *was* the gear-shift firmware response, just fired at the wrong cadence by a periodic timer instead of on real events.

Why the 2026-04-24 captures looked clean: they were recorded while PitHouse was running but, per the new evidence, those captures evidently didn't include real shift events on the wire — possibly an artefact of the capture wiring, or the user not actually moving the lever between recordings, or PitHouse-version differences. Either way, the empirical truth is the AB9 needs host triggers to fire shift haptics; the firmware does NOT autonomously rumble on the mechanical-sensor signal alone.

**Implementation:** `AzomPlugin.CheckAb9GearshiftEvent` watches `data.NewData.Gear`, debounces against `GearshiftDebounceMs`, honours `GearshiftVibrateOnNeutral` (sharing both knobs with the wheelbase gear-shift detector at `CheckGearshiftEvent`), and calls `_ab9Manager.SendGearShiftTrigger(engageNotDisengage: !isNeutral, intensity0to100: …)`. The manager emits the intensity-scaled `0x08` constant-force ramp followed by the `0x0D` ShiftRumble + EngageForce/NeutralForce starts, all via the one-shot FIFO so they can't drop, reorder or coalesce against the engine-vib streams.

For *engine vibration* (intensity + frequency sliders) and any other RPM- or speed-modulated effect: **host-rendered streaming on `Group 0x20` — see next section.**

### Engine vibration is host-rendered via `Group 0x20 → dev 0x12` (2026-05-13)

Captured live against an Assetto Corsa session through the `sim/ab9_sim.py` simulator with **PitHouse alone driving the AB9** — no SimHub plugin attached at any point in this session (`sim/logs/ab9-game-20260513.jsonl`, ~36 minutes including idle + redline holds and slider sweeps). PitHouse reads AC telemetry directly and renders the engine-vibration envelope host-side. This resolves option (b) from the previous section: **engine-vib slider movements produce no stored-setting write because PitHouse renders the rumble envelope host-side and streams it continuously as group `0x20` (FFB) param pushes to the AB9's own CDC pipe.** The path is `Group 0x43 / HID-OUT / wheelbase-relay`-free — none of the three speculative routes were used.

Concurrent sub-streams on `Group 0x20 → dev 0x12` during steady-state driving:

| Sub-cmd | Frame len | Rate at idle | Rate at redline | Role |
|---|---|---|---|---|
| `0x0A 0x05` | 19 B | ~85-90 Hz | ~87 Hz | Primary oscillator-period push, one frame per allocated effect slot. See "0x0A 05 payload schema" below — 24-bit BE period field, inversely proportional to vibration frequency (verified 2×). |
| `0x0B 0x02` + `0x0B 0x03` | 22 B each | 1.7 Hz each | 34.6 Hz each | **Engine-cycle pulse train.** `02` is the on-half (amp16 `0x2328` at offsets 18-19), `03` is the off-half (amp16 `0x0000`). 16-bit damper coefficient at offsets 5-6 (duplicated at 7-8), `≈ 9800 × (1 − rpm/maxRpm)` — corrected 2026-10-29, the earlier "monotonic phase counter, step scales with RPM" reading was wrong. **Rate scales linearly with engine speed at slider=100 %, multiplicatively attenuated by the intensity slider** — drops to zero pulses for 40+ consecutive seconds at stable cruise (load-gated). Best RPM proxy in the stream when emitting. See `0x0B` schema below. |
| `0x0D 0x02` + `0x0D 0x03` | 3 B (payload `01 D0` / `01 D1`) | 9.1 Hz each | 9.2 Hz each | **Heartbeat-rate trigger** — flat regardless of RPM. Purpose unclear; possibly slot-keepalive. |
| `0x0D 0x04` | 3 B (payload `01`) | not observed at idle | not observed at idle | **Per-shift "engage" trigger** — fires on transition to any non-neutral gear. Resolved 2026-05-24 via `usb-capture/AB9/all_gears.pcapng`. |
| `0x0D 0x05` | 3 B (payload `01 D3`) | 2.0 Hz | 19.1 Hz | RPM-tracking trigger (≈10× scaling from idle to redline). |
| `0x0D 0x06` | 3 B (payload `01`) | not observed at idle | not observed at idle | **Per-shift "disengage" trigger** — fires on transition into neutral. Resolved 2026-05-24 via `usb-capture/AB9/{all_gears,1-N}.pcapng`. |
| `0x08 0x04` + `0x08 0x06` | 11 B each | <0.1 Hz (1 frame each in 40 s) | not observed at redline | Low-rate update (~3.9 Hz each averaged across whole 190 s session — fired in bursts around state changes, not steady-state). Purpose unknown. |
| `0x0A 0x01`, `0x07 0x01/03/04/09`, `0x0E 0x01/02`, `0x13 0x00` | 2-19 B | 1-2 frames per session each | — | One-shot init / config (the `0x0A 0x01` 24-byte form matches `Gear Shift Vibration` config from the 2026-04-24 capture analysis above; the streaming `0x0A 0x05` form is distinct). |

Effects: PitHouse allocates **6 FFB effect slots** at session start via group `0x20` init (`ffb_init`/`ffb_alloc` in the sim counters); the streams above re-parameterize those slots continuously — no per-frame re-allocation. Slot IDs observed in the session: `1 → 3, 2 → 9, 3 → 9, 4 → 1, 5 → 4, 6 → 1`.

What changes when the user moves the PitHouse "Engine Vibration" intensity slider (**re-resolved 2026-05-31**): **the 16-bit intensity field at offset 6-7 of the `0x0A 0x05` frame**, linearly (`round(intensity% × 65.5)`). The 2026-05-24 wording in the rest of this paragraph — that intensity changed the `0x0B` pulse-pair emission rate — is wrong (rate is constant ~48 Hz). No stored-setting write is observed on `Group 0x1F` or anywhere else. No bit values inside any frame change with intensity — pulse-pair amp16 stays constant at `0x2328` across all 17,603 captured pulse-on frames, vib-stream period bytes stay byte-identical between intensity levels at the same `(freq, RPM)`, and the `0x0A 0x05` slot ID toggles binary (active value at slider > 0, `0x0000` at slider = 0). The slider purely modulates *how often* pulse pairs are emitted — see "Slider effects on the stream" below for the corrected detail. The prior version of this paragraph claimed "0x0A 0x05 values shift to new amplitude/period pairs" — that conflated multi-period interleaving (which does happen and is freq-slider-driven) with an intensity effect (which is rate-driven on `0x0B`, not bit-value-driven on `0x0A 0x05`). By extension, the four PitHouse sliders flagged in the previous section as producing zero USB write (`Gear Damping`, `Gear Notchiness`, `Engine vibration intensity`, `Engine vibration frequency`) are all host-applied modulators on the streaming-frame generator — they only become observable in the wire stream while a sim is running.

#### Engine-vib off → slot ID `0x0000` keepalive

Setting the PitHouse Engine Vibration intensity slider to 0 does **not** silence the `0x0A 0x05` stream. The stream stays at full 91 Hz with the period bytes unchanged from the active state, but the **slot ID flips to `0x0000`** — a silent placeholder that keeps the host→device keepalive alive while signalling "no effective effect". Sim implementation note: handlers should treat slot `0x0000` as a no-op refresh, not an unknown slot.

Sim coverage: the generic group-`0x20` handler in `sim/ab9_sim.py` ACKs every host frame in this session — **zero unhandled frames across 90,187 RX / 90,187 TX** (counters at uptime 458 s). PitHouse + Assetto Corsa drive the simulated AB9 byte-for-byte cleanly.

#### `0x0A 0x05` payload schema (resolved by idle + freq-slider 100→200 Hz test)

```
7E 13 20 12 0A 05 [SS SS] [00 00 00 00 00 00 00] [PP PP PP] 04 [00 00 00 00] [cksum]
                  └ slot   └ 7 zeros              └ 24-bit  └ type tag    └ 4 trailing zeros
                    ID                              period
                    BE                              BE (ticks)
```

- **Intensity field** (2 B BE at offset 6-7): **corrected 2026-05-31** — this is the engine-vibration INTENSITY (device-side amplitude), encoded linearly `field = round(intensity% × 65.5)` (100 %→`0x1996`, 60 %→`0x0F5A`, 40 %→`0x0A3C`, 0 %→`0x0000`). The earlier "DirectInput effect handle, runtime-allocated by Windows" reading was wrong: the values previously listed as session-varying handles (`0x1996`, `0x0CCB`, `0x0624`, `0x1478` = 100 %, 50 %, 24 %, 80 %) are just different intensity-slider positions across the capture, all = intensity×65.5. Verified directly against a 100/60/40 % intensity sweep with concurrent RPM telemetry (`tools/ab9-rpm-correlate`).
- **7 zeros** (offset 8-14): purpose unknown; constant across all observations. (Length byte `0x13 = 19 = cmdId(2) + slot(2) + 7 + period(3) + tag(1) + 4` — verified against captured frame `7e1320120a05 1996 00000000000000 4c0301 04 00000000 e2`.)
- **Period** (3 B BE at offset 16-18): oscillator period in device ticks, **inversely proportional to `engine_rpm × freq_slider`**.
- **Type tag** `0x04` (offset 19): constant.
- **4 trailing zeros** (offset 20-23): constant.

Each refresh cycle pushes a *pair* of consecutive frames per slot — typically two close-together period values dithered around a centre (jitter ≈ 0.6% at high freq, up to ~17% at the 50 Hz slider floor).

**Period verification matrix** — all four corners of the (RPM × freq) grid + the slot-ID assignments observed in this session:

| RPM band | Freq slider | Dominant slot(s) | Period (24-bit BE pair) | Avg ticks | Predicted ratio | Measured ratio |
|---|---|---|---|---|---|---|
| idle | 100 Hz | `0x1996` + `0x0CCB` | `0x4702CA / 0x4C0301` | 4.82 M | (reference at 100 Hz) | — |
| idle | 200 Hz | `0x1996` + `0x0624` | `0x250172 / 0x260180` | 2.46 M | 0.5× (freq ×2) | **0.51× = 1.96× shorter** ✓ |
| idle | 50 Hz | `0x1478` | `0xA60682 / 0x8E0594` | 10.1 M | 2.0× vs 100 Hz, 4.0× vs 200 Hz | **2.09× / 4.11×** ✓ |
| redline | 200 Hz | `0x1996` + `0x1478` (harmonics) | `0x050032 / 0x050033` | 327 K | 0.13× (RPM ×7.5) | **0.133×** ✓ |
| redline | 50 Hz | `0x1996` | `0x1400C8 / 0x1400CC` | 1.31 M | 4× vs redline+200Hz, 0.13× vs idle+50Hz | **4.0× / 0.130×** ✓ |

Both axes (freq slider and engine RPM) are independently confirmed: `period = K / (engine_rpm × freq_slider)`. The original K ≈ 3.95e11 was derived from this capture under an *assumed* idle RPM of ~800 — but the assumption turned out to be wrong by a factor of ~1.41.

**Pitch model corrected to maxRpm-scaling (2026-05-31).** The freq slider is the buzz frequency *at redline*; below redline it scales with the RPM fraction: `audible = freqSlider × (rpm/maxRpm)`, i.e. `period = FreqTickHz × maxRpm / (rpm × freqSlider)`, `FreqTickHz ≈ 6.366e7` = `median(period × rpm/maxRpm × freq) = 636,553 × 100`. The intensity-2 capture (freq 100 Hz, redline 18,800) gives an effective `K = period×rpm×freq = 1.197e12`, but K is **not** a fixed constant — it equals `FreqTickHz × maxRpm`, which is why the Cayman GT4 phone-mic (~100 Hz at its 7,700 redline, slider 100) and this capture both fit only when the period scales with the car's redline. A single fixed K (e.g. 1.197e12) would make a normal-redline car buzz far below the slider value. The freq-doubling / RPM-doubling ratios in the table above still hold. Earlier (superseded) absolute-K narratives retained for history:

> **K recalibrated to 5.56e11 (2026-05-24).** Direct phone-microphone measurement on real hardware: PitHouse driving a manual Cayman GT4 (~7700 RPM redline) at slider=100 Hz, the user measured ~103 Hz audible buzz at redline. The plugin with the old K produced ~145 Hz at the same operating point. Ratio 145/103 = 1.41 → corrected K = 3.95e11 × 1.41 ≈ 5.56e11. At (7700 RPM, slider=100 Hz) the new constant predicts 102.7 Hz output, matching the PitHouse measurement.

Slider effects on the stream (**intensity model corrected 2026-05-31** — see below):
- **Engine Vibration Frequency**: scales the period inversely; verified across 4× (50 → 200 Hz) at both idle and redline.
- **Engine Vibration Intensity**: the linear `0x0A 0x05` intensity field (offset 6-7) = `round(intensity% × 65.5)`. amp16 in the `0x0B` pulse pair stays constant `0x2328` (ON) / `0x0000` (OFF), and the `0x0B` emission rate is **constant ~48 Hz regardless of intensity** — so intensity is carried purely by the `0x0A 0x05` amplitude field. Plugin replication: `SendEngineVibrationStream(intensity, period)` sets the field; pulses fire at a fixed 48 Hz.

  **Superseded (2026-05-24 re-analysis, now known wrong):** the prior model claimed intensity was the `0x0B` pulse-pair emission rate (`= (slider/100) × (1.7 + 32.3 × rpm/maxRpm)`, 1.7 Hz idle → 34 Hz redline, load-gated to zero at cruise) with the `0x0A 0x05` slot toggling binary `0x1996`↔`0x0000`. The 100/60/40 % intensity-2 capture disproves this: at matched RPM the pulse rate is identical (~48 Hz) across all three intensity levels, while the `0x0A 0x05` field steps `0x1996`/`0x0F5A`/`0x0A3C` exactly. The "zero pulses for 40+ s at cruise" observation was a real load/dRPM gate on pulse *presence*, but it does not encode intensity. (amp16 constant `0x2328` / `0x0000` is still correct.)

- **The prior "slot allocation" intensity model in this doc was largely wrong.** A 500 ms-window sweep across the 40-min session found only **10 of 4,754 windows (0.21 %)** with two slot IDs sustained ≥ 5 frames each — and inspection at 50 ms resolution shows those are DirectInput effect-handle rollovers (slot ID advances by `0x0106 = 262` per Windows-side reallocation), not concurrent multi-slot streaming. Periods are byte-identical across the rollover, confirming a single effect being re-handled rather than parallel slots. The four "Idle / Redline × 25 % / 100 %" example cells in the prior version of this section were one-off observations at slot-rollover transitions, not a general pattern. They are removed because the slot-count model does not generalize to the rest of the session.

- **Multi-period interleaving observed at redline+200 Hz+int=100%**: slot `0x1996` streams two distinct periods in alternation — the 200 Hz fundamental (`0x050032`, ×1731) and a 1/4-frequency overtone (`0x1400C8`, ×617 + `0x1400CC`, ×594) corresponding to 50 Hz. When the freq slider is dropped to 50 Hz the fundamental disappears and only the overtone remains, suggesting the overtone is a fixed engine-model contribution that isn't freq-slider-driven. This is multi-period within one slot, not multi-slot — distinct from the (incorrect) slot-allocation intensity model above.

#### `0x0A 0x01` payload schema — Gear Shift Vibration intensity (resolved 2026-05-13)

Two `0x0A 0x01` frames observed in the entire session, both at session connect (snapshot push) and at one user-driven slider move:

```
7E 13 20 12 0A 01 [II II] [00 00 00 00 00 00 00 0E 00 64 04 00 00 00 00] [cksum]
                  └ 16-bit BE intensity (range 0 .. 0x332C for 0% .. 100%)
                  └ rest of payload appears static across observations
```

Verification:

| Event | Bytes 0-1 | Decimal | Decoded |
|---|---|---|---|
| Session connect at t=0.11 (PitHouse snapshot push) | `0F 5A` | 3930 | 30.0% |
| User-driven slider move to 100% | `33 2C` | 13100 | 100.0% |

3930 / 13100 = 30.00% exact, confirming **linear 16-bit BE encoding with max value `0x332C`** (i.e. ~40% of `0xFFFF`'s range). The 2026-04-24 doc's "intensity 100 = `33 2c`, intensity 0 = `00 00`" anchors are fully consistent with this scaling. PitHouse pushes a `0x0A 0x01` snapshot on connect and an immediate write on each slider drag — no caching, no Apply button needed for this slider.

#### Gear-shift feedback — corrected 2026-05-24

The 2026-05-13 test ("4 gear shifts then many shifts with engine vibration silenced; in both tests gear shifts produce zero host→device CDC traffic") was wrong. Either the lever didn't actually engage during that test session, or the capture window missed the events, but the conclusion that the AB9 fires shift haptics autonomously from its mechanical sensor was definitively disproved by the 2026-05-24 captures in `usb-capture/AB9/all_gears.pcapng` and `1-N.pcapng`.

What actually happens: PitHouse watches game gear state and fires a 3-frame burst on each transition:
- `0x0D 0x01` (Sparse) — fires within ~50 ms of the engage/disengage trigger
- `0x0D 0x04` (Engage) — when entering any non-neutral gear
- `0x0D 0x06` (Disengage) — when entering neutral

The AB9 firmware ACKs each via the standard `0xA0` generic FFB response and starts the addressed effect: the Square wave whose magnitude the `0x0A` snapshot set, plus the Constant Force whose magnitude the preceding `0x08` ramp set (added 2026-08-06 — the engage/neutral kick has its own magnitude and is not covered by the `0x0A` snapshot). Without the host triggers, the firmware does **not** rumble on the mechanical-engagement event alone — verified empirically by the user 2026-05-24, who reported "Gear shift doesn't work at all" against the plugin build that omitted all three triggers.

##### Plugin parity with wheelbase shift-trigger pattern

The wheelbase has a two-command pattern: `cmd 0x2E` (Group 0x29) is the stored intensity, and `cmd 0x76` (Group 0x2D, `76 00 01`) is the per-shift trigger the SimHub plugin fires from game telemetry. **The AB9 follows the same pattern**: `0x0A 0x01` is the stored intensity (set once on connect / slider drag), and the `0x0D 0x01`/`0x04`/`0x06` triplet is the per-shift trigger fired by `AzomPlugin.CheckAb9GearshiftEvent` on every SimHub gear-string transition. Both detectors share the `GearshiftDebounceMs` and `GearshiftVibrateOnNeutral` profile knobs so the user gets consistent behaviour across devices.

### FFB session-init handshake decoded (2026-05-15, full-session pass)

Full-session decode against `sim/logs/ab9-game-20260513.jsonl` (942,634 frames, 40.9 min) via `tools/ab9-decode-session`. The session-connect FFB handshake before any streaming is **exactly**:

```
t_rel   dir  payload (hex)                        meaning
0.0822  h2b  20 12 0e 02                          ffb-init type 2
0.0823  h2b  20 12 0e 01                          ffb-init type 1
0.0823  h2b  20 12 07 03                          alloc effect type 0x03  → b2h 07 01  (slot idx 0x01)
0.0881  h2b  20 12 07 09                          alloc effect type 0x09  → b2h 07 02  (slot idx 0x02)
0.0948  h2b  20 12 07 09                          alloc effect type 0x09  → b2h 07 03  (slot idx 0x03)
0.0989  h2b  20 12 07 01                          alloc effect type 0x01  → b2h 07 04  (slot idx 0x04)
0.1029  h2b  20 12 07 04                          alloc effect type 0x04  → b2h 07 05  (slot idx 0x05)
0.1106  h2b  20 12 07 01                          alloc effect type 0x01  → b2h 07 06  (slot idx 0x06)
0.1147  h2b  20 12 13 00 00                       commit (mask = 0x0000)
0.1147  h2b  20 12 0a 01 0f 5a … 0e 00 64 04 …    vib-config snapshot (intensity = 0x0f5a / 30 %)
```

The b2h ACK from the 0x07 alloc requests returns a **1-byte index** (0x01..0x06 sequential) — the effect handle on the device side. **Corrected 2026-08-06: that index IS the second byte of every later `0x0A`/`0x0B`/`0x08`/`0x0D` frame** and must be threaded through, not discarded — see the status block at the top. (The retracted reading held it "completely separate from the 16-bit slot ID used in `0x0A 0x05`"; that 16-bit field turned out to be the engine-vib intensity, not a handle, so there was never a second handle space to reconcile.)

Effect-type bytes in the six 0x07 allocations: `03, 09, 09, 01, 04, 01` — HID-PID effect types Square, Damper, Damper, Constant, Sine, Constant. The repeated types are two independent instances each: the two dampers are the engine-pulse ON/OFF halves, the two constants are the shift engage/neutral kicks. No new alloc frames appeared anywhere later in the session — effects are allocated once at connect and reused for the entire session.

#### The effect table is per device boot, and stale handles fail silently (2026-08-14)

The handshake is **per port session, not per host process**. Bundle `38FCDFDW` (CS V2.1 + AB9, plugin 1.5.5-pr.128) caught the AB9 dropping off USB mid-session and re-enumerating ~11 s later — the device's own `0x0E` heartbeat proves the reboot, `sys run_time: 689171s` before the drop and `sys run_time: 122s` after it. The plugin reconnected but did not re-run the alloc burst (no `New Effect Index` lines in the post-reconnect capture), and from then on:

- every `0x0A` / `0x0B` / `0x0D` / `0x08` frame addressing handles `0x01..0x06` was answered with the ordinary generic `a0 21` ACK — **an unallocated handle is not rejected and produces no error frame**, so there is no wire-visible signal that the effect is dead;
- all six effects (engine vibration, engine-pulse pair, shift rumble, engage/neutral kicks) stayed silent, while ordinary `0x1F` config writes (layout, resistance, sliders) kept working normally — those don't go through the effect table.

The user-visible signature is therefore "settings apply but nothing vibrates". Any code path that reopens the port must re-send `0e02 / 0e01 / 07×6 / 13` and re-latch the returned indices; `MozaAb9DeviceManager` keys that on `MozaSerialConnection.IoGeneration`.

The capture also begins with the PitHouse-style identity probe cascade (groups `0x09`, `0x04`, `0x06`, `0x02`, `0x05`, `0x07`, `0x0f`, `0x11`, `0x08`, `0x10` — identical to the current plugin's probe except the plugin's order is `09 → 02 → 06 → 08 → 11` only, missing 04/05/07/0f/10) followed by **stored-setting reads on `Group 0x1E` with single-byte cmd payload**, then the FFB handshake.

### Read group is `0x1E` (single-byte cmd), not `0x1F` (2026-05-15)

The 2026-04-24 USB capture analysis above mapped slider WRITES on `Group 0x1F` with payload `<cmdId> 0x00 <value>` (3-byte). The 2026-05-13 session capture proves READS use a **different group with a different payload shape**:

```
Write:  7E 03 1F 12 <cmdId> 00 <val>          (3-byte payload)
Read:   7E 01 1E 12 <cmdId>                    (1-byte payload — JUST the cmd-id)
Resp:   7E 03 9E 21 <cmdId> <val_hi> <val_lo>  (3-byte payload — cmd + BE 16-bit value)
```

Read group `0x1E` toggles to `0x9E` for the response (response bit set). Sliders return **2-byte BE values** (e.g. `00 64` = 100, `00 23` = 35). Analog axis cmds (`0xD7`, `0xD8`) use the full 16-bit range (`66 e7`, `80 01`).

Frequencies during a 40-min session: PitHouse polls 0x1E at **66 Hz** continuously — far more than just a one-shot read on connect. The plugin's current `MozaCommandDatabase` registers `ab9-*` commands with `ReadGroup = WriteGroup = 0x1F` and 1-byte payload, so its read frames have the wrong group AND wrong shape; the real device will not respond to them, which is why the "Probing → AB9 connected" status latch never flips on the AB9 panel.

### Status registers — `Group 0x2B → dev 0x12` (2026-09-01)

The AB9's main answers the **wheelbase's** read-only status group on its own dev
`0x12` — the group is not `0x13`-only. Same frame shape as `base-mcu-temp`, device
byte swapped:

```
7E 03 2B 12 <cmd> 00 00 <chk>   →   AB 21 <cmd> <hi> <lo>
```

Measured in bundle `W603C6RV` (AB9 on its own pipe, R21-class base on another,
~80 s of 1 Hz polling, 234 probes / 234 replies — every register answers):

| Cmd | Register | AB9 value | Verdict |
|---|---|---|---|
| `01` | state | `00 08` (one `00 02` at connect) | real; the base reads `00 02` |
| `02` | state-err | `00 00` | zero = no fault |
| `04` | mcu-temp | `0C 1C` → `0E D8` → `0F 3C` | **real**, 31.0 → 38.0 → 39.0 °C as it warms |
| `05` | mosfet-temp | `00 00` | unimplemented |
| `06` | motor-temp | `00 00` | unimplemented |
| `07` | live-torque | `00 00` | unimplemented |

MCU temperature is the AB9's **own** sensor: it read 38.0 °C at timestamps where the
base read 39.0 °C on the other pipe, and it tracks a warm-up curve. Scaling is
raw ÷ 100 → °C, same as the wheelbase — see
[`../periodic/group-0x2B.md`](../periodic/group-0x2B.md), which also carries the
correction of that page's old ×0.1 claim.

`05`/`06`/`07` are unimplemented rather than reading zero. The tell is torque: a
populated torque register idles **at** the `+500` bias (`0x01F4`), the way the base's
does at `01 F2`/`01 F3` in the same capture. A flat `0x0000` is not 0 Nm, it is −50 Nm
under that bias — i.e. no value at all. The two dead temperatures never move off zero
either, where the base's dither by a few counts.

**Group `0x1E` carries none of these.** Cmd ids `04`–`07` were asked 39× each on the
AB9's own read group and answered **zero** times. Ids `01` and `02` do answer there,
but they are unrelated registers with their own payload shapes — 1 byte and 5 bytes,
not the 2-byte BE the `0x2B` side uses — and both read all-zero; purpose unknown.

Plugin: `MozaAb9DeviceManager.RequestStatusProbe()` asks `01`/`02`/`04` plus the
`0x1E D3` layout read-back, once per connect and on demand from the AB9 tab's status
card. The unimplemented registers are deliberately not polled.

### Streaming sub-stream schemas (2026-05-15)

Full-session decode resolves the doc's previous "open schema questions" below:

#### `0x0B 0x02 / 0x0B 0x03` engine-pulse pair — 22 byte payload

```
0B XX [00 00 00] [cc cc] [cc cc] [00 00 00 00 00 00] [FF FA] 04 [aa aa] [00 00]
   sub  3 zero pad ╰─ damper coeff (16-bit BE, duplicated) ─╯   const   tag amp16  2-zero pad
```

Offsets are 0-indexed payload positions (the wire frame's `frame[4]` is `payload[0]`). Verified byte-for-byte against the 2026-05-13 capture across 17,603 pulse-on and 17,603 pulse-off frames (2026-05-24 re-decode):

- `XX = 0x02` (pulse-on) or `0x03` (pulse-off). Pulses come in tightly-spaced ON/OFF pairs (sub-ms apart) that share the same coefficient value.
- **3 zero pad at offsets 2-4** (the prior version of this doc said "4 zero pad" — that was wrong and was the source of the engine-pulse-pair off-by-one bug in the plugin's `BuildEnginePulseFrame` pre-2026-05-24).
- **Damper coefficient at offsets 5-6 = offsets 7-8 (duplicated within frame)**, 16-bit BE, signed. **Corrected 2026-10-29: not a monotonic phase counter.** PitHouse drives it from RPM, `≈ 9800 × (1 − rpm/maxRpm)` — 7722 at idle, ~50 at redline, rising again as revs drop; never ≥ `0x8000`. The duplicate is likely the positive/negative coefficient pair of a Set Condition report. A free-running wrapping counter here drives the lever into negative damping for half of every wrap (bundle `JCB5WQ8K`).
- **6 zero pad at offsets 9-14**.
- `FF FA` at offsets 15-16: constant. Unchanged across all observations.
- Tag byte `0x04` at offset 17: matches the same tag used in `0x0A 0x05`. Constant.
- **Amplitude16 (offsets 18-19)**: `23 28` = 9000 in `0x0B 0x02`, `00 00` in `0x0B 0x03`. So 0x0B 0x03 is literally "this pulse with amplitude = 0" — encoding the OFF half of a square-wave pulse as a separate frame rather than a single-frame on/off envelope. **Constant across the full session in both directions** — PitHouse never modulates this with slider, RPM, or freq.
- **2 zero trailing pad at offsets 20-21** (the prior version of this doc said "duty byte 0x28 at offset 21" — that was wrong; offset 20 was misread as a duty field because of the earlier off-by-one, and the "0x28 = 40" value was the low half of amp16 (`0x2328`)).

Implementation rule (**corrected 2026-05-31**): emit pulse pairs at a **constant ~48 Hz** (not RPM- or intensity-driven — the rate is flat across rpm-fraction 0.2..1.0 and across intensity 100/60/40 %); amp16 = `0x2328` constant for ON, `0x0000` for OFF; coefficient = `9800 × (1 − rpm/maxRpm)` (**corrected 2026-10-29**), never a wrapping counter. **Intensity is NOT encoded here** — it is the linear `0x0A 0x05` amplitude field (offset 6-7); see "Slider effects on the stream" above.

Plugin transport: the ON and OFF halves ride adjacent latest-wins stream slots (`StreamKind.Ab9EnginePulse` / `Ab9EnginePulseOff`, ON first). The write loop drains slots in index order, so a pair queued together goes out ON then OFF back-to-back in one pass. The damper-start pair (`0x0D` for the ON and OFF dampers, `MozaAb9DeviceManager.SendKeepalivePair`) is carried the same way on `Ab9TriggerA` / `Ab9TriggerB`.

#### `0x08 <idx>` shift constant-force pair — 11 byte payload

```
08 XX [mm mm] [00 64] 04 [00 00 00 00 00]
   idx  ╰ 16-bit signed BE  const tag  trailing zeros
```

**Corrected 2026-08-06:** this is Set Constant Force for the two alloc-type-`0x01`
effects — the shift **engage** (negative half) and **neutral** (positive half)
kicks that `0x0D` starts. It is *not* an engine-cycle phase signal; see the status
block at the top for the firmware-log evidence and for the regression the old
reading caused.

Decoded from a typical frame sequence (timestamps in seconds):

| t_rel  | 0x08 0x04 (mm) | 0x08 0x06 (mm) | magnitude |
|---|---|---|---|
| 53.6041 | `ff e8` (-24)  | `00 18` (+24)  | 24  |
| 53.6266 | `fe d9` (-295) | `01 27` (+295) | 295 |
| 53.6353 | `fe 5d` (-419) | `01 a3` (+419) | 419 |
| 53.6672 | `fd fb` (-517) | `02 05` (+517) | 517 |

The two frames are a **signed bipolar pair** — equal magnitude, opposite sign, paired sub-ms apart. The four rows above are one ascending burst inside 63 ms, peaking at 517; that is the engagement ramp, and the "monotonically advancing" wording in the pre-2026-08-06 version of this section described the ramp, not a session-long accumulator.

The `00 64 04` at offset 4-6 of the args is constant: `0x0064 = 100` (likely an envelope amplitude/scale), `0x04` is the tag matching `0x0A` and `0x0B`.

Frequency: ~0.35 Hz across the session — sparse because it fires in a burst per shift, not per engine cycle.

Implementation rule (**corrected 2026-08-06**): emit the ramp from the gear-shift event, immediately before the `0x0D` start, scaled by the user's gear-shift vibration intensity — `magnitude = ramp_step × intensity/100` over `{24, 295, 419, 517}`, both halves on the one-shot FIFO so the steps can't coalesce. **Never drive this from a periodic accumulator**; the retracted "magnitude = current phase position" rule is what made shift kicks ramp to full scale over ~15 min of streaming.

#### `0x0D <idx>` — per-shift effect starts (resolved 2026-05-24; indices resolved 2026-08-06)

```
0D 01 [01]   — start ShiftRumble  (alloc type 3, Square)   — magnitude via 0x0A
0D 04 [01]   — start EngageForce  (alloc type 1, Constant) — magnitude via 0x08
0D 06 [01]   — start NeutralForce (alloc type 1, Constant) — magnitude via 0x08
```

`0x0D` is the Effect Operation report and the `0x01` payload byte is the operation
(start) — the only value observed. The second byte is the device-assigned effect
index, so the `01`/`04`/`06` above are this session's handles, not fixed opcodes.
All three are 3-byte fixed-payload frames, same shape as the `0x0D` starts for the
dampers and the engine sine. Rates:

| Trigger | Idle (2026-05-13 reference, 40 min, no shifts) | Gear cycling (2026-05-24 captures, ~10 s, active shifts) |
|---|---|---|
| `0x0D 0x01` | 0.10 Hz | **1.17–1.50 Hz** |
| `0x0D 0x04` | 0 occurrences | 0.33 Hz |
| `0x0D 0x06` | 0 occurrences | 0.17 Hz |

The 2026-05-13 doc tagged `0x0D 0x01` as "purpose unresolved" and the prior plugin implementation periodically emitted it at ~0.1 Hz, then disabled it after that produced "phantom gear-shift-like vibrations every ~10 s". The phantom vibrations were the gear-shift firmware response, just fired at the wrong cadence (timer-driven instead of event-driven). 0x0D 0x01 is fired by PitHouse alongside every 0x0D 0x04 / 0x0D 0x06 trigger (often within 50 ms) and is part of the per-shift triplet, not a free-standing keepalive. Plugin replication: emit all three only on real SimHub gear-string transitions, debounced via `GearshiftDebounceMs`.

#### Slot-ID table observed (2026-05-15 update — superseded)

> Retained for the raw census only. Its premise is retracted twice over: the
> 16-bit field is the engine-vib **intensity** (2026-05-31, `intensity% × 65.5`),
> and the effect handles are the `0x07` alloc indices carried in the second byte
> (2026-08-06). Do not build a "fixed slot table" from this.

```
slot      count     first  last   period range
0x1996    80,286    112.27 1363.76  0x050032 .. 0x6f0457
0x1478    63,467    158.51 2050.01  0x1200b9 .. 0xc807d0
0x0000    46,584     26.65 2453.56  0x00008a .. 0xa60682     (silent keepalive)
0x0624    15,204   1096.26 2050.16  0x050032 .. 0x8e0594
0x0ccb     6,613     48.82  878.13  0x1300c4 .. 0xa60682
0x0c48       360    862.68 2050.10  0x1100b2 .. 0x8e0594
… 33 more transient slots, each <100 frames, with `0x0106` stride increments
```

The 33 transient slots with `0x0106` (262) stride strongly suggest **Windows DirectInput allocates effect handles in 262-byte increments** — these are PitHouse's session-internal handle churn as it reconfigures effects during slider drags, **not protocol-meaningful slot indexes from the device side**.

For plugin replication, a **fixed slot table** is sufficient: `0x1996` for primary engine-vib, `0x1478` for secondary harmonic, `0x0000` for silent keepalive. The sim ACKs every slot ID generically and PitHouse's slot choices are random session-to-session anyway — the device firmware ultimately routes through its own 0x07-allocated effect indices, not the streaming-frame slot IDs.

### Remaining open schema questions (post-2026-05-15)

These survive the full-session decode and are likely not blockers for plugin replication:

- The `0x0D 0x05` rate model — varies roughly with `(freq × RPM)` but the per-second rate also shows windows of the same period band with different rates, suggesting a load-gate similar to `0x0B 0x02/03`. The 2026-05-15 "intensity-sign flip" wording in the prior version was speculative — the trigger frame's 3-byte payload doesn't contain a sign. For replication, drive it from an RPM-scaled tick interval; the rate will fall out of the cadence naturally without needing a closed-form rate model. (`0x0B 0x02/03` carries an RPM-driven damper coefficient, not a phase accumulator — see the 2026-10-29 status block.) (The pre-2026-08-06 version of this bullet also named `0x08 0x04/06` here — do **not** accumulator-drive that one, it is the shift-kick magnitude.)
- The eight zero bytes between slot ID and period in `0x0A 0x05`, and the four trailing zeros — static across all observations; treat as fixed protocol padding.
- The `FF FA` constant in `0x0B 0x02/03` and the `0E 00 64 04` tail in `0x0A 0x01` vib-config — neither varies across intensity/RPM sweeps; treat as fixed protocol padding for replication.
- The pulse-pair load-gate — `0x0B 0x02/03` stops entirely during long stable-RPM cruise (period stable at e.g. `0x250172` for 40+ seconds at 0 pulses/sec, then resumes when RPM starts changing). The trigger is presumably engine load / dRPM-dt, but the 2026-05-13 capture doesn't include game-side telemetry to confirm. Plugin replication: `(slider/100) × rpm_relative_linear_rate` is a workable approximation without throttle telemetry; a future capture with synchronized AC telemetry could resolve the exact gate predicate.
