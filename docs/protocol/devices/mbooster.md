# Moza mBooster Pedals

Vibration-motor pedal product on USB-CDC PID `0x0008`. The mBooster is a
single analog pedal with a built-in vibration motor — the user picks
whether the pedal serves as throttle, brake, or clutch in the plugin
UI, and the motor is driven by host-rendered effects (ABS, Lockup,
Threshold, Engine) per the documented protocol.

**Multi-device:** the plugin supports more than one mBooster on the
same host concurrently (one each for throttle / brake / clutch is the
canonical layout). Each unit gets its own [`MozaSerialConnection`](../../../Protocol/Common/MozaSerialConnection.cs)
under [`MBoosterDeviceController`](../../../Devices/MBooster/MBoosterDeviceController.cs);
all controllers are owned by [`MozaMBoosterRegistry`](../../../Devices/MBooster/MozaMBoosterRegistry.cs).

## Reference protocol

The user-supplied protocol note (*MozamBooster — Protocol Note*, kept outside
the repo) is the authoritative wire-format reference. It includes verified
known-good frames against real hardware captures + the host-side
synthesizer formulas the plugin reproduces verbatim (see
[`MBoosterEffectSynthesizer.cs`](../../../Devices/MBooster/MBoosterEffectSynthesizer.cs)).

The plugin-side implementation diverges from the protocol note in only
two ways:

1. **No firmware-version handshake** — the note says there is none.
2. **No probe fallback** — the registry-driven discovery is the only
   path. The serial probe fallback under `MozaProbeTarget.MBooster`
   returns null because mBooster device id `0x12` collides with
   wheelbase Main + AB9 Main, so writing a discovery probe at every
   COM port is high-risk for non-mBooster peripherals.

## USB identification

| Field           | Value                                                                                                                                                               |
| --------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Vendor ID       | `0x346E` (Gudsen / Moza)                                                                                                                                            |
| Product ID      | `0x0008`                                                                                                                                                            |
| Category        | `MozaDeviceCategory.MBooster`                                                                                                                                       |
| HID match       | VID+PID (no name regex — see [`MozaHidReader.cs`](../../../Protocol/Hid/MozaHidReader.cs))                                                                              |
| Baud rate       | 115200                                                                                                                                                              |
| Stable identity | USB device instance segment from the registry walk; fallback to the device instance ID surfaced by `HidDevice.DevicePath` — see `MBoosterDeviceController.Identity` |

## Chain topology & connectivity diagnostics

A lane's motor/config device ids are per UNIT: `0x12` is the host, `0x1d`/`0x1e`
the chained units — and which ROLE sits on which unit is the chain's plug
order, learned from the host heartbeat (see "Which unit holds which role"
below), never assumed from the axis order. A **single unit's pedal
always lives at `0x12`** regardless of which HID axis it reports on
(confirmed on three units, support bundles 2026-07-30 and KY3HK4QP: every
response frame came from `0x12`; `0x1d`/`0x1e` never acked anything).

### A real two-unit chain — `0x1d` DOES answer (Pit House captures, 2026-09-08)

The 2026-09-08 calibration captures are the first observed **genuine chain**,
and the counter-example to the KY3HK4QP conclusion above that "`0x1d`/`0x1e`
never acked anything" — which was true of that unit, not of the id.

One CDC pipe (USBPcap device address 4, then 3 after the calibration's own
re-enumeration — the same physical device) carries traffic to **both `0x12`
and `0x1d`**, and both answer everything: identity
(`0x84`/`0x85`/`0x86`/`0x87`/`0x88`/`0x8F`/`0x90`/`0x91`), config
reads/write-echoes (`0xA3`/`0xA4`), position (`0xA5`), and the firmware log
(`0x0E`, `src=0x21` and `src=0xD1`). The two report **distinct serials** —
`Q419960` at `0x12`, `Q315674` at `0x1d` — so they are genuinely two units,
not one answering twice. `0x1e` was written 38–56 times across the captures
and **never** answered.

So a write-with-no-response tally still proves an id is absent (that logic is
sound), but the absence must be measured per unit — never generalised into
"`0x1d` is always phantom".

The host `0x12` aggregates: `PD Linked:[T 1 B 1 C 1]`, Throttle **active**,
Brake **active**, Clutch **passive**. Both calibration routines were addressed
to `0x12`, and `0x12`'s log is where every `B-PD…` line appears — i.e. Pit
House sent them to the unit that owns the brake's own registers, which is what
`MotorDeviceForRole` already resolves. **Not** to a role-derived id: the brake
here sits on the host while an active throttle sits at `0x1d`.

### A routed lane can carry a real chain too (bug reports GVT5H8B8 / 34JAASN5)

"An mBooster on a wheelbase's RJ45 pedal port is a single unit at `0x19`" was
half wrong. That W17 carries an mBooster at `0x19` hosting one active pedal
**and a second active unit chained behind it at `0x1d`**, which streams its own
group-`0x0E` diagnostics on the shared pipe (65 frames in one capture) with its
own MCU/MOS/MOT temps, `PD Linked: 1`, its own `Theta` and its own load cell —
the scalar dialect below. The device's own aggregate view at `0x19` agrees:
`PD Linked:[T 1 B 1 C 1]` with **both** throttle and brake
`connected, type: active pedal`.

With everything forced onto `0x19`, the two pedals shared one set of the
brake-named singleton registers. The read-backs show them overwriting each
other on every apply, 74 ms apart:

```text
19:12:29.054  travel-start = 4655   end = 43976   (3.8 / 35.9 mm — throttle's)
19:12:29.128  travel-start = 21560  end = 60881   (17.6 / 49.7 mm — brake's)
```

and the motor routine (group `0x2A`, which has **no** pedal selector) always
drove whichever motor `0x19` fronts, whatever pedal the user picked.

**Discovery is passive and evidence-gated.** On a shared base/hub pipe
`0x1d`/`0x1e` genuinely can belong to other peripherals (`0x1c` is the E-stop),
so a routed lane emits nothing to a chained id until that id has, unprompted,
logged the active-pedal wording itself
(`MBoosterDeviceController.DiscoverRoutedChainDevice`). Only then is it probed
— reads only — and only if it *answers* can the role map place a pedal on it.
A discovered-but-silent id is never written to, which is the
KY3HK4QP/A6N521CS failure mode. The diagnostics dump reports both halves as
`routedChain=[0x1d(answers), …] addressable=[0x19, 0x1d]`.

Two fallout fixes from the same reports:

- **`ConfigDeviceForRole` (now `TryConfigDeviceForRole`) had no routed guard.** Its fallbacks are
  `MotorDeviceForAxis(axis)` and `0x12`, on the reasoning that "`0x12` is the
  one id always present on the pipe" — true of a dedicated USB pipe, but on a
  shared pipe `0x12` is the **wheelbase main**, so an unresolved routed chain
  would have flash-committed pedal registers into the base. It now returns
  `HostDeviceId`, matching `MotorDeviceForCurrentAxis`.
- **Register `0xB4` is not a calibration-mode gate** — it is the auto-sleep
  timeout (see [Auto-sleep](#auto-sleep--0xb4)). It read 2 → 0 → 2 across a
  travel calibration on the USB unit, but a constant **15** on this routed
  lane through an entire run. Gating on it failed every travel calibration
  there. The firmware's own `Pedal Calib …` lines are the real progress
  signal, and their **absence** across the whole 20 s window is how "the
  device acked the start frame and did nothing" is detected (which is what
  `0x19` does for the throttle pair).

### Which unit holds which role — the host heartbeat says (bug report KG143GNC, 2026-09-15)

Same rig as GVT5H8B8 / 34JAASN5, now on USB: host `0x12` + chained `0x1d`, both
active. The plugin placed throttle on `0x12` and brake on `0x1d` by axis order;
the reporter: "all pedal adjustments go to the opposite pedal", both calibration
routines "go to the opposite pedal and often just fail". The host is the brake.

**The calibration fingerprint (`RecomputeChainRoleMap`'s "exactly one non-default
min/max pair") cannot decide this chain.** Its premise — a unit reads `0/100` for
the roles it doesn't own — held on the 2026-09-08 units and fails on these: host
T `0/95` B `13/100`, chained `0x1d` T `3/97` B `1/97` C `0/97`. Both skipped, map
empty, every config write and both routines fell through to `MotorDeviceForAxis`.
It is a tie-breaker behind the heartbeat now (`FingerprintRoleMap`).

**The host's own heartbeat block carries the answer, twice over.** Host `0x12`
(`src=21`), one block:

```text
Active pedal heartbeat log
Throttle pedal is connected, type: active pedal
Throttle Mean Loss Rate : 0.00008 (%)               ← link statistics: reached OVER THE CHAIN
Brake pedal is connected, type: active pedal        ← no Loss Rate lines: on this unit
Clutch pedal is not connected !
PD Linked:[T 1 B 1 C 0]
B-PD:[min 0.00000 max 24.30175 angle 8.09692]       ← real angles: the host's own pedal
T-PD:[min 65535.00000 max 15.00000 angle -0.01098]  ← 65535 = no local pedal in that role
C-PD:[min 65535.00000 max 25.19165 angle -171.06811]
Sensor Dir:[T 1 B -1 C -1]
…
Log the end
```

The chained unit (`src=d1`) prints its own scalar block (`Theta:[min -0.01098 max
24.44458 angle 8.21777]`, `P-Sens raw …`) with no role in it.

Checked across every local mBooster bundle:

| bundle | topology | host block: `Loss Rate` for | host `X-PD` with real min | verdict |
|---|---|---|---|---|
| KG143GNC | USB, 2 active | Throttle | B | brake = host `0x12`, throttle = `0x1d` |
| 34JAASN5, GVT5H8B8 | routed `0x19`, 2 active | Throttle | B | brake = host `0x19`, throttle = `0x1d` |
| C3SFMXWB | routed `0x19`, 2 active | Throttle | B | same |
| ARE6993X, J5PSSQG8, NWS6EY7X | routed, 1 active + passive T/C | none | T, B, C | single unit |
| A6N521CS | USB, 1 active + passive C | none | B, C | single unit |
| F2S8CJPE | USB, 1 active | none | B | single unit |
| W0BCF2XF | USB, 1 active + passive T | none | B (passive T at 65535) | single unit |
| VFS6EMWG, Z75GQA4C | USB, 1 active + passive T/C | none | T, B (passive C at 65535) | single unit |
| H76V650Z, VB97GN5B | routed, 1 active + passive T/C | none | T, B, C in some blocks, passive C at 65535 in others | single unit |

A passive pedal wired to the host gets **no** link statistics, and its `X-PD`
min is real or the 65535 sentinel — the same pedal flips between the two across
blocks (H76V650Z, VB97GN5B). So: `Loss Rate` lines = that role is a chained
unit; for an **active** pedal, sentinel min = absent or chained, real min = on
this unit; a **passive** pedal without `Loss Rate` lines is on the host whatever
its min. Every chained pedal in the table carries `Loss Rate` lines; none is
placed by the sentinel alone. Reading the sentinel as "chained" for a passive
pedal (W0BCF2XF) listed a chained unit that never answered and held the passive
pedal's direction / range / curve writes as "unit unplaced".

`MBoosterDeviceController.ParseHostHeartbeatLine` accumulates both per block
(host source only — `data[1]` is the swapped host id; a chained unit's block and,
on a shared pipe, other peripherals' lines never count) and
`CommitHeartbeatBlock` folds them into `RoleLocality` at `Log the end` (or the
next header). `ApplyLocalityEvidence` places the one host-local active role on the
host, the remote active roles on the chained ids that answered the probe (two
remotes: the fingerprint if it names both on distinct ids, else role order,
logged as unverified), and the last open role by elimination — every active pedal
is one unit. The routing verdict (`LogRoutingDecision` → `RoutingResolved`
re-apply) fires at the block end and whenever the map changes, not on the type
lines: a role's `Loss Rate` lines FOLLOW its type line, so a verdict on the types
alone can still mis-place the last one.

Locality is persisted per lane (`AzomPluginSettings.MBoosterKnownChainRoles`,
host/remote per role — not device ids, the same unit is `0x12` on USB and `0x19`
routed) and seeded into the next controller like `MBoosterKnownPedals`, so the
connect-time apply and the effect workers address the right unit before the first
heartbeat. A role known to be on a chained unit that has not answered yet
resolves to **nothing** (`TryConfigDeviceForRole` returns false): the apply skips
it and the re-apply picks it up, the UI push waits, the calibration runner refuses
to start — never the host (34JAASN5), never a guess (this report).

Fixed from the same capture: a chained unit's write-echoes (`a4 d1 …`) were kept
out of the chain branch and fell into the host arm, so both units' Travel /
feel-curve read-backs appeared 74 ms apart under the host's name (and would have
fed the host's fingerprint); and the chained unit's `model-name` / `serial-a` /
`serial-b` answers were logged as hex and discarded. Both are booked per unit
now; the diagnostics dump prints `units=[0x12 host ax1 serial=…, 0x1d
chained(answers) ax0 serial=…]` (`axN`: the pedal the unit holds; `—`: a
chained pedal the heartbeat names that no answering unit holds yet) and each
pedal's `host`/`remote` locality. The Status tab lists the same units
(`ChainUnits`), each chained one under its host's row beside the host's
passive pedals.

**Follow-up, same rig on that build (01MCT5T0, 2026-09-16).** Routing held
(`ax0 Throttle/active/remote → 0x1d`, `ax1 Brake/active/host → 0x12`; the
chained unit's status block reads `0x21=2 0x22=1 0x23=3`, the host's `1/2/3`
— the second data point for the pedal↔slot-map reading) and both routines
ran on the brake unit: rotor locate to `compen_theta_e`, travel sweep
`Pedal Calib Start → Backward → Forward → pressure Calculating → B-PD Angle
Excess → End`. What broke was the aftermath. The soft reboot re-enumerates
the USB device; the registry recreates the controller, but `MozaHidReader`'s
loop had already re-enumerated once (~1 s after the drop, when only the base
was back) and then parked on the base's live thread — nothing ever reopened
the mBooster's HID. So the new controller had `AxisCount 0`: no positions,
`ConnectedAxisIndices` listed axis 0 only ("the brake disappeared"), the
connect-time apply skipped axis 1, and `AxisTypesComplete` — sized by the
HID count — was satisfied by the first type line of the next heartbeat,
which declared "1 active → single unit" and flashed the throttle's Pedal Feel
into the brake unit (`maxforce = 8192` = 25kg) 40 ms before the block
corrected it. Fixes: the HID reader now polls the present Moza HID paths
(`MozaHidPaths`, a cheap path-only enumeration) every 2 s while its wait runs
and opens new ones alongside the live devices — devices that refused to open
are retried directly, and interfaces skipped by design (PID not read, no
tracked usage) are remembered and never descriptor-walked again while they
stay plugged in; `AxisTypesComplete` always requires the three T/B/C
lines; `AxisSlotCount` (max of HID axes and connectivity slots) replaces the
raw HID count as the loop bound in the row list, the apply, the merge and
the role resolvers. The host also logged `diag_svr_event.c:86 error_code 50
occurs` 15 s after that reboot — meaning unknown, both pedals worked after.

### A third diagnostic dialect — the chained unit's own scalar form

The chained unit at `0x1d` reports only its own single pedal, in a form that
is neither of the two dialects tabulated below — scalar, not per-pedal:

```text
PD Linked: 1
Theta:[min 0.00000.. max 24.11499 angle 16.28173..]
Sensor Dir: -1
OP Dir: 0
```

`LogPedalDiagnosticIfRelevant`'s `PD Linked` matcher fires on this, but
`FlagAfter(ascii, 'T')` finds no `T`/`B`/`C` markers, so the parse fails its
`t >= 0 && b >= 0 && c >= 0` guard and `ConnectedAxes` is left alone. That is
the correct outcome — a chained unit's own view is not the lane's
connectivity — but it is accidental rather than intended, so don't "fix" the
parser to accept it.

### Active vs passive is the chain discriminator — not the pedal count

One mBooster commonly hosts **passive** pedals (a CRP2 throttle/clutch) on
the same lane. The connectivity diagnostic reports those exactly like
chained units, so counting *connected* pedals mistakes one unit hosting
two passive pedals for a three-unit chain. Only the per-pedal **type**
line separates them.

Support bundle KY3HK4QP (W17, 1.5.5) is the full failure. The device
reported:

```text
Throttle pedal is connected, type: passive pedal
Brake    pedal is connected, type: active pedal
Clutch   pedal is connected, type: passive pedal
PD Linked:[T 1 B 1 C 1]
```

i.e. one active brake plus two passive pedals, everything at `0x12`. The
plugin read `PD Linked`'s count of 3 as a chain and addressed the brake at
`0x1d`. The capture's response tally is unambiguous:

| Target | Writes sent | Responses / write-echoes (`a4 21`) |
| ------ | ----------- | ---------------------------------- |
| `0x12` | 16          | **16**                             |
| `0x1d` | 1212        | **0**                              |

Reads: 52 to `0x12` all answered; 16 to `0x1d`/`0x1e` answered **none**.
Every RX frame in both capture files carries source byte `21` (= `0x12`
nibble-swapped) — nothing else ever speaks. The firmware's own
`param_manage.c … Param NN Written` commit lines appear only for `0x12`
writes; the 140 `0xB3` Max Threshold writes to `0x1d` (correctly encoded,
decoding 184→50→140 kg) drew no commit at all.

Two user-visible symptoms followed, both reported as bugs: Max Threshold
read as **inverted** (with the hardware write discarded, its only surviving
effect was as a host-side `fullScaleKg` denominator AZOM has since
removed), and every vibration effect on the
brake was silently dead.

`MBoosterDeviceController.ActiveAxisCount` is therefore the authority:
`<= 1` active pedals ⇒ single unit ⇒ everything addresses `0x12`. The
calibration fingerprint (`RecomputeChainRoleMap`) short-circuits on the
same signal — with one motor there is nothing to disambiguate, and a host
aggregating several pedals' calibration cannot pass its "exactly one
non-default register" test anyway (KY3HK4QP: throttle `0/95` **and** brake
`3/99` both non-default, so the map stayed null and routing fell through to
the phantom `0x1d`).

A passive pedal also has no motor, so its effect worker must not tick —
otherwise, once every axis resolves to the one real device id, the passive
axes' workers all stream at the active pedal's motor and race the genuine
worker for it (`MBoosterEffectWorker.IsPedalAxisConnected`).

### Config writes and effect frames route differently on purpose

Until `ActiveAxisCount` is known there is no sound chain signal, so
`MBoosterDeviceController.TryConfigDeviceForRole` — used by the connect-time
apply (`HardwareApplier.MBooster`), `TryCalibDeviceForAxis`, the UI sliders and
`MBoosterCalibrationRunner` — resolves the role map when it exists, then the
heartbeat locality (host-local role → host; chained role whose unit hasn't
answered yet → **false**, and the write is skipped), and otherwise falls back
to the **host** `0x12`, never to `MotorDeviceForAxis`. Effects keep using
`MotorDeviceForRole`/`MotorDeviceForCurrentAxis` with its count-based guess,
locality permitting.

The asymmetry is about durability. A motor frame is transient; a config write
is flash-committed by whichever unit receives it, and `RoutingResolved`'s
re-apply only writes the *corrected* id, so a wrong one is never undone.
Bundle A6N521CS is the failure: the connectivity cache seed
(`MBoosterKnownPedals`, `T=False B=True C=True`) made `connectedCount > 1`
read as a chain 9 s before the type lines landed, so all 28 group-`0x24`
feel-curve writes of the connect-time apply went to `0x1d` — which does not
exist on that unit and answered nothing — and the real device got its first
write 6.2 s later, from the post-verdict re-apply. Note the count-based guess
is wrong on its own terms here: this is one unit hosting a passive clutch,
exactly the topology the section above says pedal count cannot distinguish
from a chain.

Collapsing effects onto `0x12` in that same window is *not* the fix — it would
put several axes' workers on the host's motor at once, the race
`IsPedalAxisConnected` guards, whose own `IsAxisMotorized` gate is fail-open
while the types are unknown.

**The verdict arrives long after the detection edge.** The type lines ride
the once-a-minute heartbeat block, so the connect-time apply
(`AzomPlugin.ApplyMBoosterToHardware`, fired from the detection rising
edge) runs before routing is known — ~37 s before, in KY3HK4QP — and
addresses whatever the coarser fallback guessed. `MBoosterDeviceController`
therefore raises `RoutingResolved` once the verdict settles and the plugin
re-runs the same detection-edge path against the correct device id. The
re-apply is the same sentinel-guarded method, so a lane with no overrides
still produces zero traffic. Announcing the verdict waits for the WHOLE
block: the three type lines land ~10 ms apart, and acting on the first
would re-apply against a half-read "0 active pedals" (tracked by
`_axisTypeSeen`, since a pedal reported `not connected !` is type 0 and the
types array alone can't distinguish "absent" from "not reported yet").

The **brake-named singleton** commands — Travel (`0x84`/`0x85`), End Stop
(`0xB2`), Natural Friction (`0xAE`), Segmented Damping (`0xB7`), Max
Threshold (`0xB3`), Sensor Ratio (`26`) — carry no per-pedal selector at
all, so they can only ever configure the pedal that owns that hardware.
Editing them from a passive pedal's page overwrites the ACTIVE pedal's
registers instead: in KY3HK4QP the passive throttle page's 3.8/35.9 mm
travel is exactly what the brake unit committed as Params 48/49. The UI
hides them for a passive pedal, and `ApplyMBoosterToHardware` skips them
for a non-motorized axis so values saved before that gate existed aren't
still replayed on every connect. Max Threshold and Sensor Ratio are gated
on load-cell ownership alone, in the apply, the UI write path and
`MBoosterLoadCellPanel`'s visibility. Every active pedal has a load cell
whatever its role, and Pit House exports `<role>_press_combine` for each
role. They used to also require the Brake role, which hid them on an
active Throttle/Clutch pedal while AZOM's host-side Max Threshold rescale
(since removed) still applied the stored value (VYNRCAZ1: a hidden 50 kg threshold over a
21 kg Max Force capped clutch output at 42%).

Ownership (`OwnsSingletonRegisters`) follows Pit House's model rather than
the once-a-minute type diagnostic: a unit's motor pedal is always its local
channel B and `0x22` holds that pedal's role (a role change pushes the new
role's feel config with the `0x22` write — see the role-change captures
below), so the owner is the axis whose role equals the `0x22` of the unit it
addresses. A passive pedal (channel T/C) never matches, and two axes falling
back to one id (34JAASN5's unresolved routed chain) can't both own it. Until
a unit's `0x22` is read nobody owns its singletons; the first `0x22`
read-back re-applies the lane. The per-role output curve
(`mbooster-{throttle,brake,clutch}-y1..y5`) and raw Direction/Min/Max are
NOT affected — those genuinely are per-pedal registers that the host
aggregates, and a passive pedal has them.

**Inferred from the wire shape, partly observed.** Pit House 1.4.2.7 editing a
passive pedal's output curve and range from its Mechanical Pedals page
(moza-simulator, 2026-11-26) sent only the role-keyed registers to the host —
`throttle-y1..y5` (`0x0E`–`0x11`, `0x1B`) and `throttle-max` (`0x03`) for a
passive pedal holding Throttle — and no singleton. Whether that page offers the
singletons at all was not checked.

### Channel connect state — group `0x25` cmd `0x80` (Pit House only)

Pit House polls `25 12 80 00 00` on the host about once a second (twice per
round — one read per parameter) and lists passive pedals from the answer, not
from the heartbeat text. The reply is `a5 21 80 <T> <C>`: Pit House's
`throttleChannel_connectState` (high byte, host channel T) and
`clutchChannel_connectState` (low byte, channel C). Channel B is the unit's
own motor pedal and has no byte.

| value | Pit House log (`MBoost通道管理`) | meaning |
|---|---|---|
| `0` | `<ch>通道无连接！` | nothing on the channel |
| `1` | `<ch>通道连接上机械踏板！` | mechanical (passive) pedal — listed under **Mechanical Pedals** |
| `2` | `<ch>通道连接上电动踏板！` | electric pedal — a chained mBooster |

Established against the moza-simulator (Pit House 1.4.2.7, 2026-11-26) by
changing only the simulator's answer while Pit House ran: `0000` → no
passive pedal shown and "throttle channel not connected"; `0101` → both
channels mechanical (`[P01机械通道变化] … connectState= 1`); `0001` → only T
flipped back to 0, which fixes the byte order; `0201` → T electric. The
meaning of `2` comes from Pit House's message table and its log line, not
from hardware. **No real-hardware capture of this register yet** — the
simulator answered `0000` in every earlier session, which is why Pit House
never showed a passive pedal against it. AZOM never reads it; its passive
detection is the heartbeat's `type: passive pedal`.

The same poll also reads `25 12 10/11/12 00 00` (Pit House's
`throttle/brake/clutch_senstate`: whether that channel is connected — its
debug page prints `status.<role>_senstate.value === true` as connected /
not connected) and cmds `1..3` (`<role>_theta`; see
[Live load-cell force](#live-load-cell-force--0x24-pressure_weight)).

### Passive pedals are configured from the Pedals tab (bug report RCPWVWQ5)

What a passive pedal does have — Direction, Range Start/End, the 5-point
output curve and the pot calibration — is exactly the CRP pedal surface, so
once the type verdict lands (`AxisTypesComplete`) a passive pedal with a
role leaves the mBooster tab and appears as its role's column on the
**Pedals** tab (`MozaMBoosterRegistry.IsPedalsTabPassive`; first passive
pedal per role wins; never while plain CRP/SRP pedals hold the pedal slot),
which the mBooster device page shows too. The active pedal stays on the
mBooster tab. A passive pedal set to Disabled has no Pedals-tab column, so
it stays on the mBooster tab to be reassigned —
routed lanes only: on a USB lane a passive pedal's role is the host's channel
register, never Disabled (see "On a USB lane the roles are the hardware's").
Its column carries a **Role** picker (Throttle/Brake/Clutch;
`PassivePedalRole_SelectionChanged`) — the mBooster tab doesn't list a
Pedals-tab passive pedal, so without it the role could only move by swapping
from the motor pedal's row. Same path as that row's combo: a hardware swap on
a USB lane, the profile's role on a routed one; the pedal moves to the new
role's column once the host's map reads back. Pit House puts the same switch
on the mechanical pedal's own page.

Storage stays the pedal's mBooster config (`Direction`/`Min`/`Max` plus
`HardwareCurveY`), so the connect-time apply replays it and both USB and
routed lanes work. Writes go through the controller to
`TryCalibDeviceForAxis`, parked like every other calibration write:

| Pedals-tab control | Wire |
| ------------------ | ---- |
| Reverse direction  | `mbooster-{role}-dir` |
| Range start / end  | `mbooster-{role}-min` / `-max` (0–100 %, as `pedals-*`) |
| Output curve       | `mbooster-{role}-y1..y5` (float, write group 36) |
| Start calibration  | `mbooster-{role}-cal-start`, then `-cal-stop` after the countdown, **param 1** (every start is paired with its stop: each pedal's countdown runs on its own timer, survives the panel unloading, and a second click while one runs is ignored) |

The calibration uses the CRP pedals-bus param 1, not the `0x0000` Pit House
sends for the motor sweep; no capture of a passive-pedal calibration on an
mBooster exists. Sensor Ratio is hidden (brake-named singleton). The
output curve and range are the same fields and registers the active
pedal's curve uses (see [Sim Input Mapping](#sim-input-mapping)).

**The presence read (`mbooster-presence`) carries no chain information.**
Three distinct topologies all returned raw `[00 02]`: a confirmed
standalone 3-axis unit, a standalone 4-axis unit, and the 2-pedal-chain
capture that originally suggested the last byte was a sub-device count.
The only reliable connectivity source is the group-`0x0E` firmware
diagnostic stream, which the device re-emits about once a minute in one
of two dialects:

|                | Short form (device-type `01-02-00-08`, 3 HID axes)                                   | Long form (device-type `01-02-07-05`, 4 HID axes)       |
| -------------- | ------------------------------------------------------------------------------------ | ------------------------------------------------------- |
| Connectivity   | `PD Linked:[T 0 B 1 C 0]`                                                            | `Pedals connected state: [throttle 0 brake 1 clutch 0]` |
| Per-pedal type | `Brake pedal is connected, type: active pedal` / `Throttle pedal is not connected !` | same                                                    |
| Sensor dir     | `Sensor Dir:[T 1 B -1 C -1]`                                                         | `Sensor direction: [throttle 1 brake -1 clutch -1]`     |
| Output dir     | `OP Dir:[T 0 B 0 C 0]`                                                               | `Output direction: [throttle 0 brake 0 clutch 0]`       |
| Pot angles     | `T-PD:[min … max … angle …]`                                                         | `Throttle calibrate theta:[min … max … angle …]`        |

`MBoosterDeviceController.LogPedalDiagnosticIfRelevant` parses both
connectivity forms into `ConnectedAxes` (which pedal slots exist — drives
role resolution and the position merge) and the per-pedal type lines into
`AxisTypes` (active = has a motor, passive = no motor). **`AxisTypes` is
what decides chain-ness**; `ConnectedAxes` and the presence read only
bridge the window before the type lines land, since both over-count (see
above).

The broadcast is only emitted about once a minute, so a freshly created
controller (cold start, SimHub plugin restart) would otherwise run
unprotected for up to that long. The plugin therefore persists each
lane's last-known connectivity (`AzomPluginSettings.MBoosterKnownPedals`,
keyed like the per-device settings) and seeds new controllers from it —
the live diagnostic still overrides on arrival. When live connectivity
proves a role is assigned to an axis with no pedal while a wired axis
holds the same role, that provably-stale assignment is cleared across
all profiles (logged one-time heal).

The active/passive type lines are persisted the same way
(`MBoosterKnownPedalTypes`, written when a complete block is read) and
seed `MBoosterDeviceController.TabAxisTypes` — **tab placement only**
(which pedals the Pedals tab lists vs the mBooster tab). Routing, chain
detection and effects still wait for the live block (`AxisTypes` /
`AxisTypesComplete`), since a stale seed there would flash config into
the wrong unit. Without the seed the mBooster tab showed a passive
pedal for ~30 s after connect, then switched pedals under the user.

Both tabs are also read-only until the lane's settings entry is final:
its serial has resolved (re-keying the transport-keyed placeholder), or
10 s have passed since detection without one
(`AzomPlugin.IsMBoosterSettingsResolved`). An edit on the placeholder
only survives the re-key as a merge conflict.

Role resolution, the position merge, the effect workers and the
connect/profile-switch apply wait for the same gate
(`MBoosterDeviceController.SettingsReady`; `CurrentSettings` is null until
then, and an axis whose role isn't the hardware's yet resolves Disabled). The instance id changes with the
USB port, so on a new port the placeholder's axis-order defaults
(Throttle, Brake, …) used to stand in for the chain's saved roles until
the serial arrived. A lane that never answers at all is released 10 s
after controller creation so its HID input still merges.

The HID interface exposes 3–4 axes regardless of how many pedals are
wired, and a sole pedal reports on its **role's** axis (brake → Ry =
axis 1), not axis 0. The host `0x12` retains calibration registers for
detached pedals (a standalone brake read back a non-default throttle
register), so the calibration fingerprint that maps roles to chained
motor ids must only consider roles the connectivity diagnostic reports
as wired — see `MBoosterDeviceController.RecomputeChainRoleMap`.

## Routed via wheelbase/hub (RJ45 pedal port, dev 0x19)

An mBooster on a wheelbase's (or hub's) RJ45 pedal port never
enumerates on USB — the base tunnels it as its standard **pedals
sub-device `0x19`**, exactly like any other relayed peripheral, and Pit
House drives it that way too. Same relayed-id pattern as the shifter
(`0x12` on its own USB pipe, `0x1A` relayed). Confirmed on hardware
(support bundle 2026-08-06, W17 base): every pedal read to `0x19`
answers as `a3 91 …`, the ~1 Hz group-`0x25` per-pedal position polls
flow, and the device's full diagnostic stream (PD Linked, per-pedal
type, heartbeat) arrives on the base's `0x0E` channel with source byte
`0x91` (= `0x19` nibble-swapped).

The plugin registers a ROUTED mBooster lane for this hookup: when the
pedal sub-device is detected on a base/hub pipe, its identity is probed
at `0x19` and — model-name `mBooster` being the discriminator against
plain CRP/SRP pedals, which answer the same identity groups — an
`MBoosterDeviceController` is registered over the shared pipe. All
mbooster-* traffic (identity, calibration, `0xb1` motor frames,
keepalive) addresses `0x19`; `0x1d`/`0x1e` are never used on a shared
bus (they belong to other peripherals — `0x1c` is the E-stop). Pedal
positions in this topology arrive via the base HID / merged MozaData —
the routed lane never participates in the position merge and mirrors
the merged values back for its UI bars and effect workers.

An mBooster can also be wired behind an **SRP control box** (plugged in
as the box's brake pedal, box on USB PID `0x0003`). The box relays the
same `src=0x91` diagnostics, but its CDC surface has no routed mBooster
support here yet — captures show only the box answering. For full
features use USB (PID `0x0008`) or the wheelbase pedal port.

## Frame shapes

mBooster uses the same Moza wire framing as the wheelbase
(`7E LEN GRP DEV PAYLOAD CHK` with `data_len` excluding group + device
and the wire-aware checksum that compensates for `0x7E` byte stuffing).
[`MozaProtocol`](../../../Protocol/Common/MozaProtocol.cs)'s checksum +
stuffing routines handle all framing.

### Motor write — cmd `0xb1`

Built inline by [`MozaMBoosterProtocol.BuildMotorFrame`](../../../Protocol/MBooster/MozaMBoosterProtocol.cs).
14 bytes pre-stuffing.

```text
7e  09  24  12   b1  EF  EN  00   P1  FH  FL  AH  AL   CK
                 │   │   │   │    │   └─┴─freq u16 BE
                 │   │   │   │    └ param1 (1..255)
                 │   │   │   └ pad (0x00)
                 │   │   └ enable (0 = off, 1 = on)
                 │   └ effect type (1..4)
                 └ cmd id (0xb1)
```

**Effect IDs** (enum [`MBoosterEffectId`](../../../Protocol/MBooster/MozaMBoosterProtocol.cs)):

| ID  | Name      | ParamK | Trigger condition (host-side, doc § 4)                                                                   |
| --- | --------- | ------ | -------------------------------------------------------------------------------------------------------- |
| `1` | ABS       | 2000   | `absActive > 0.1` from SimHub                                                                            |
| `2` | Lockup    | 2640   | Brake > 20 % + a wheel locking per the game's lock source (see "Wheel lock / spin source")               |
| `3` | Threshold | 3080   | Rising edge on brake > 0.6; release at < 0.3 (hysteresis)                                                |
| `4` | Engine    | 1000   | `rpm > 0.8 × idleRpm` — runs continuously                                                                |

**Known-good frames** (verified against the protocol note's hardware
captures — diff against these in a `SerialTrafficCapture` export to
confirm wire correctness):

```text
ABS on, 22Hz, amp=0x08e8:  7e 09 24 12 b1 01 01 00 5a 1c 28 08 e8 0b
ABS off:                   7e 09 24 12 b1 01 00 00 00 00 00 00 00 7c
Lockup on, 55Hz, ramp 0:   7e 09 24 12 b1 02 01 00 30 46 66 00 00 5a
Lockup off:                7e 09 24 12 b1 02 00 00 00 00 00 00 00 7d
Engine on, 10Hz, amp=0x020c: 7e 09 24 12 b1 04 01 00 64 0c cc 02 0c ca
Engine off:                7e 09 24 12 b1 04 00 00 00 00 00 00 00 7f
```

### Keepalive

Degenerate 0-payload frame — `7e 00 00 12 9d` for the host.
Built by [`MozaMBoosterProtocol.BuildKeepalive`](../../../Protocol/MBooster/MozaMBoosterProtocol.cs).
Emitted every ~500 ms from `MBoosterEffectWorker` regardless of
effect state. Stops being sent → motor eventually drops connection
state and may stop responding to writes.

Sent to **every** id in `MotorIds`, not just `0x12`: on a USB lane that is
`0x12` + `0x1d` + `0x1e` every 500 ms for the life of the connection
(matching Pit House — a chained active mBooster's motor drops its connection
state if its own id isn't kept alive, and the writes are harmless on an
empty or passive port). A routed lane keeps only the tunneled sub-device,
since `0x1d`/`0x1e` belong to other peripherals on a shared base/hub pipe.
So a capture showing a steady 2 Hz triplet to all three ids on a
single-pedal unit is correct and expected — do not read it as the phantom
routing described above, which is group-`0x24` **config** traffic.

**Detection note:** the keepalive and motor frames are write-only —
the device never replies to either. With all effects disabled (the
default for a freshly-detected device) the worker sends nothing else,
so nothing would ever elicit a parseable response for
`MBoosterDeviceController.MarkDetected` to latch onto. `TryConnect`
fires `RequestCalibrationReads()` immediately after the port opens for
exactly this reason — without it the UI sits at "Probing…"
indefinitely.

### Disable

Same opcode with `enable = 0` and all params zeroed.
[`MozaMBoosterProtocol.BuildDisableFrame(effect)`](../../../Protocol/MBooster/MozaMBoosterProtocol.cs).
Sent at every effect deactivation edge AND for all four effect IDs on
controller dispose, otherwise the last-active waveform can latch on
the motor after the port closes.

### Soft reboot — group `0x01` cmd `0x02`

`7e 01 01 12 02` — byte-identical to the wheelbase's own
[`main-soft-reboot`](main-hub-0x12.md), on the mBooster's own pipe.
Registered as `mbooster-soft-reboot`. The firmware answers with
`serial_cmd_com.c:262 Software reset.` and the CDC pipe drops for **~4.6 s**,
after which the host re-runs the whole identity handshake and re-pushes the
entire config block.

Not optional decoration: **both** calibration routines below need it, and
[`MozaMBoosterRegistry.Refresh`](../../../Devices/MBooster/MozaMBoosterRegistry.cs)
disposes and removes a controller whose port disappears during the outage.
That is why
[`MBoosterCalibrationRunner`](../../../Devices/MBooster/MBoosterCalibrationRunner.cs)
lives on the registry, keyed by USB device-instance identity (which survives
the re-enumeration), rather than on the controller.

### Travel calibration — group `0x26` (38) cmd `0x0D` / `0x11`

The same cmd ids the wheelbase pedals bus uses
(`pedals-brake-cal-start`/`-stop`) — but **Pit House sends param `0x0000`** on
this bus where the plugin's pedals-bus call sites pass `1`.

```text
h2b  7e 03 26 12 0d 00 00 d3      start          (cmd 13, param 0x0000)
b2h  7e 03 a6 21 0d 00 00 62      echo
        … firmware self-drives, ~10-13 s, zero host frames …
h2b  7e 03 26 12 11 00 00 d7      stop / commit  (cmd 17, param 0x0000)
b2h  7e 03 a6 21 11 00 00 66      echo
```

Firmware log on start:

```text
pedal_cmd.c:781     B-PD-C-S
model_app.c:65      pedal_active_mode changed: 4
motor_mode.c:28     Set MotorMode to:12
pedal_active.c:387  Foot on, motor enabled
common_wrapper.c:57 Pedal Calib Start
```

then, with no further host frames: `Pedal Calib Backward` (+2.5 s),
`Pedal Calib Forward` (+6.1 s), `Pedal Calib pressure Calculating....`
(+9.7 s / +13.4 s across the two runs).

**The motor sweeps the pedal itself — the user must keep their foot off it.**
The two captured runs agree to 0.01° and to five decimals on sweep speed
(`Min -0.02197, Max 22.93945, Speed 32.95898, B-L 50394` vs
`Min 0.00000, Max 22.95043, Speed 32.95898, B-L 50385`), which a human press
cannot reproduce. Confirmed independently from the `0xA5` position stream:
brake output went 0 → 19660 → 0 between t=16.7 and t=18.6, exactly across
`Pedal Calib Forward`, and sat flat at 0 either side.

On stop: `Pedal Calib End`, then commits of Table 6 params 29 (max angle
22.96), 31, 42, 48, 54 (load-cell raw max 50394) and Table 2 param 23. Both
runs also logged `B-PD Angle Excess`. Note it does **not** touch the
`0x84`/`0x85` travel registers, so the post-reboot config re-push doesn't
fight it.

Pit House waits **exactly 20.0 s** between start and stop (11.557→31.556 and
101.835→121.831) and sends no status read of any kind in between — its routine
read loop just continues.

**Pit House soft-reboots the pedal ~2 s after the stop frame**, in both
captures; the plugin does the same. `0xB4` (auto-sleep minutes, `2` on that
unit) read `0` from ~0.3 s after the start frame until the reboot, then `2`
again.

Only the BRAKE pair is capture-confirmed, and the firmware's `B-PD-C-S`
("brake pedal, calibration, start") is brake-specific wording. Throttle
(`12`/`16`) and clutch (`14`/`18`) are registered by symmetry with the
pedals bus and selected by the axis's resolved role.

KG143GNC shows the throttle pair on the WRONG unit: cmd `12` to the brake
unit (`0x12`) was acked and logged `pedal_cmd.c:768 T-PD-C-S`, no `Pedal
Calib` line followed in 20 s, and the stop (`16`) drew `pedal_cmd.c:818
T-PD-C Err:3` plus a `Table Id 6, ParamAddr 28: Failed to Write`. The routine
is dispatched by role inside each unit — the cmd id names the pedal, the
device id must be the unit that owns it (see "Which unit holds which role").
That is the runner's "acked the start frame but never reported a sweep".

**The cmd id names the pedal's ROLE, sent to the unit that owns it.** Pit
House 1.4.1.13, calibrating a chained throttle (against the moza-simulator
chain, 2026-09-29): `26 1d 0c 00 00` (cmd 12), 20 s later `26 1d 10 00 00`
(cmd 16), then the soft reboot `01 1d 02` — the same frames
`MBoosterCalibrationRunner` sends. The unit resolves the role through its own
pedal-role map (`0x21`–`0x23`, Pit House's `<role>_channlRoleType`): a role on
its motor channel sweeps; a role mapped to a channel with no motor behind it
fails. That accounts for both captured failures without any fault in the
command: JCJ5AEA2's chained unit already read `1/2/3` at session start, so
"throttle" pointed at its channel T (`T-PD-C Err:2`); KG143GNC sent `12` to the
host, whose throttle channel is the chain link (`Err:3`). A wrong role map
makes calibration fail; it is not shown to be caused by it (the
`Table 6, Param 44/45/46 Written` lines at that boot print the values it
already had).

After the reboot Pit House re-reads each unit's map and follows it
(`MBoost通道管理 - 角色一致性检查` / `updateMainDeviceChannelRole`): with the
chained unit reporting Brake it wrote the host's `0x21`
(`throttle_channlRoleType`) = 2 to match.

### Motor rotor-locate calibration — group `0x2A` (42) cmd `0x14` / `0x15`

The firmware's `serial_reply_motor.c` calls this group **MotorCtrl** and echoes
every frame as `MotorCtrl Cmd: <decimal cmd>, param_high: <b0>,
param_low: <b1>`, which pins the 2-byte param layout exactly.

```text
h2b  7e 01 01 12 02 a1        soft reboot    → "Software reset."      t=16.83
                              … ~4.6 s outage; host re-probes identity
                                and re-pushes the whole config block …
h2b  7e 03 2a 12 14 00 01 df  enter debug    → debug_mode enable,
                                                MotorMode 0→9          t=36.83
h2b  7e 03 2a 12 15 01 03 e3  start locate   → MotorMode 9→8,
                                                "Motor Locate Start",
                                                "Phase Sequence Ok"    t=41.83
h2b  7e 03 2a 12 15 00 00 df  poll           → 7e 03 aa 21 15 00 01 (running)
                                      …      → 7e 03 aa 21 15 00 03 (complete)
```

Completion at t=101.32, **59.5 s** after the locate frame:

```text
motor_wrapper.c:58   max_err: 0.00464 compen_theta_e:4.01480
motor_wrapper.c:58   MotorMode From 8 to 0
diag_svr_event.c:108 error_code 159 clear          ← "Rotor Not Located" cleared
param_manage.c:340   Table 3, Param 5, 7…17 Written  ← compensation coefficients
```

and only on the `03` poll: `debug_mode disable`, `Set MotorMode to:12`. No
reboot follows a successful locate — Pit House sends none.

Cadence: first poll **+45.0 s** after the locate frame, then every 5 s.

**cmd `0x15` carries three meanings in one cmd id**, distinguished by its
param, and so does its echo — `param_high = 1` is the start command echoed
back verbatim, and only a `param_high = 0` reply reports a state in its low
byte. Reading the low byte unconditionally makes the start echo (`01 03`) look
like "complete".

**The pre-reboot is part of the routine.** It lands exactly **20.0 s** before
the enter-debug frame — the same 20.0 s Pit House uses for the travel
routine, i.e. a scripted sequence rather than a leftover from whatever
preceded the recording. It also matters mechanically: enter-debug is logged as
`MotorMode 0→9`, and MotorMode is 0 only because the post-reboot startup check
ended in `error_code 159 / Rotor Not Located`. In normal operation the motor
sits at MotorMode **12** (`Foot on, motor enabled`), and entering debug from
12 is not observed.

**No failure state was ever captured** — only `01` (running) and `03`
(complete) — so wall clock is the only failure signal. The runner allows 180 s
from the locate frame, then reports failure and soft-reboots, since the
completing poll is the firmware's only exit from debug mode / MotorMode 8.

## Stream lane

Motor frames go through two coalescing lanes per pedal axis, both owned by
that axis's effect worker: one for vibrations, one for G-Force.

```text
StreamKind.MBoosterEffect      = 17   axis 0 vibrations
StreamKind.MBoosterEffectAxis1 = 44   axis 1 vibrations
StreamKind.MBoosterEffectAxis2 = 45   axis 2 vibrations
StreamKind.MBoosterGForce      = 46   axis 0 G-Force
StreamKind.MBoosterGForceAxis1 = 47   axis 1 G-Force
StreamKind.MBoosterGForceAxis2 = 48   axis 2 G-Force
```

Per protocol note § 4 the worker emits at most one vibration frame per tick
(~50 Hz), so one latest-wins lane per axis is sufficient — the same
property the doc relies on when it says "the motor plays the instantaneous
amplitude you send". It also means that when several vibration effects are
active in one tick, only the last frame emitted reaches the wire; the
worker's emission order is the priority ladder.

**G-Force has its own lane.** G-Force (id 6) is a travel offset, refreshed
every tick while it is enabled and a game runs, or while its Test toggle is on.
It used to share the vibration lane ahead of the cues, so any vibration frame
in the same tick overwrote it. Bug report 3ZBP67T1 (ABS and G-Force Test
toggles both on): 213 ABS frames went out from 19:53:28.848 to 19:53:33.087
and no G-Force frame, although the G-Force test flipped direction during that
gap. Now both frames go out every tick. The unit echoes two `24/b1` frames
for different ids in one tick (same capture, 19:53:25.709: ABS disable +
G-Force enable). Not verified: whether the motor plays a vibration on top of
a held G-Force offset.

Keepalives go via the one-shot FIFO (`MozaSerialConnection.Send`) so
they aren't coalesced.

Settings reads and writes — including the calibration start/stop and
soft-reboot frames the calibration runner sends through the controller's
`SendIntWrite` — go through `MBoosterDeviceController.SendSettingsFrame`
onto the device-command lane (`MozaSerialConnection.SendDeviceCommand`):
the same paced FIFO, but kept by `FlushPendingWrites`, so a telemetry Stop
on a shared base/hub pipe can't drop a routed lane's config or calibration
frame. Motor, keepalive and disable frames stay on the flushable lanes so a
Stop still silences them.

While a calibration routine owns the pedal, `SetEffectsSuspended` parks
every worker on the lane. `MBoosterEffectWorker.SetSuspended` runs under the
same output lock as the tick's output pass: it restores any Brake Fade
override, queues a disable for every effect id to the pedal's current unit
(plus the playing effects' unit if that differs), and resets every effect
state, so no tick frame can follow the disables and effects restart from
their activation edge after the routine. The 500 ms keepalive keeps
flowing throughout, as Pit House's does.

## ShakeIt output

Options › Haptics › mBooster picks the source: the plugin's mBooster tab or
SimHub ShakeIt (`AzomPluginSettings.MBoosterHapticsSource`, global, not per
profile). Exactly one drives the vibrations; G-Force and Brake Fade stay
plugin-driven in both modes because ShakeIt has no equivalent for a travel
offset or a calibration override, and so do the clutch's
[segment effects](#segment-effects--a-clutch-on-the-pedal-feel-graph), which
belong to the Pedal Feel graph.

**Device.** One haptics-only definition, `MOZA mBooster Pedals`
(`DeviceDefinitionDeployer.MBooster.cs`), deployed once a unit answers and
only while ShakeIt is selected. `HapticsFeature` declares 3 motors,
5–200 Hz; the detection PID is the unit's own on USB (`0x0008`) and the host
base's on a routed lane, the same anchor rule as the S12. The extension
(`MozaMBoosterDeviceExtension`) swaps in `MozaHapticsConnectionManager` and
keeps `MozaMBoosterChannelsProvider` installed.

**Channels.** `Throttle`, `Brake`, `Clutch`, one oscillator each, addressed
by pedal **role**: each worker plays the channel of its own role
(`MBoosterDeviceController.AxisRole`), routed to its unit through
`MotorDeviceForRole` like every other effect. The tone mixer sums an effect
set into one tone per channel; one oscillator per pedal because the axis's
vibration lane carries one frame per tick and whether the firmware sums
concurrent effect ids is unverified.

**Wire.** ShakeIt has already mixed the effects, so there is no host-side
waveform: each tick sends a constant `24/b1` frame on effect id 4 (Engine's
slot, like every effect without a verified id of its own) with
`amp = clamp(gain, 0, 1) × 0.10` — gain 1.0 lands on the plugin's own
100 % ceiling — times the [travel span gain](#travel-span-scaling), `freq` clamped to 5–200 Hz and
`param1 = ComputeParam1(ParamKEngine, freq)`. A disable frame goes out on the
deactivation edge (gain below `1e-4`, or no sample for 500 ms).

**G-Force.** G-Force (id 6) streams on the axis's G-Force lane (see
[Stream lane](#stream-lane)), so it and the ShakeIt tone both go out every
tick.

**Source switch.** Each worker sees the edge on its next tick and disables
whatever the old source left playing on its unit (`SilenceEffects(keepGForce:
true)`). Calibration suspend, unit changes and dispose silence the ShakeIt
state along with every other effect.

## Effect synthesis

[`MBoosterEffectSynthesizer.cs`](../../../Devices/MBooster/MBoosterEffectSynthesizer.cs)
reproduces protocol note § 4 verbatim:

| Effect    | Waveform                                                    |
| --------- | ----------------------------------------------------------- |
| ABS       | `wave = 0.9 + 0.1 * sin(phase); amp = wave * intensity`     |
| Lockup    | `ramp = clamp(elapsed / 0.5, 0, 1); amp = ramp * intensity` |
| Threshold | 5 Hz envelope: 20 ms full + 120 ms 80 % + 60 ms gap         |
| Engine    | `wave = 0.5 + 0.5 * sin(phase); amp = wave * intensity`     |

Engine intensity is clamped to 10 % at apply time (doc § 4 default
`engineScale = 0.01`, clamped to `[0, 0.1]`) — engine runs
continuously and would dominate the other effects without this cap.

Game-driven activation follows the AB9 / LFE / S12 workers: the snapshot's
`GameActive` is running and not paused or in a menu, and a feed older than
250 ms counts as no game (`MBoosterTelemetrySnapshot.WithoutGame`). Shifts
seen while inactive are consumed without a pulse; Test toggles and Brake Fade
are not gated.

### Travel span scaling

The firmware plays a vibration amplitude in proportion to the pedal's usable
travel (End − Start). Bug report JG4RRS37: the reporter ran the ABS test
(14 Hz, amplitude swinging 0–0.0999) while moving End of Travel through ten
values from 21.8 to 49.7 screw mm, with Start fixed at 14 mm. The `24/b1`
amplitude on the wire was identical for every value, but the felt strength
followed the span: a wide range was strong and a narrow one almost nothing.
The firmware stores each End write as a fraction of the 53.5 mm stroke
(`param_manage.c:340 Table 2, Param 49 Written`: 21.78 mm → 0.40711, 49.70 mm
→ 0.92898), so it works in travel-normalized units.

Not measured: whether the law is exactly linear, and whether Start counts
the same as End (only End moved in JG4RRS37). Road Texture is assumed to share
the vibration output stage; G-Force is not scaled, because Pit House edits its
Max Pedal Travel as absolute mm.

With **Rescale Effects** on, `MBoosterEffectWorker` multiplies every `24/b1`
amplitude (every effect on the Engine slot and the ShakeIt tone included) and
Road Texture's Intensity by `EffectReferenceTravelMm ÷ span`, once per tick
(`TravelGain`):

- **Setting:** one global switch below Start / End of Travel
  (`AzomPluginSettings.MBoosterRescaleEffects`), with the gain for the
  slider's span beside it (`TravelSpanGain`). New installs get it on;
  existing settings files keep it off, so effects tuned before it existed keep
  their strength. Off means a gain of 1.
- **Reference:** 45.9 screw mm, the pedal's full 3.8–49.7 mm travel. The
  effect ceilings hold there, so a shorter span only ever gains.
- **Span:** the travel registers (`0x84`/`0x85`) of the unit the frames go to,
  from its read-back or write echo, so a Brake Fade write counts at once. While
  the unit hasn't reported, the pedal's profile value is used. With either end
  unknown the gain is 1.
- **Floor:** a span below the 3.8 mm minimum gap counts as 3.8 mm (gain 12.1).
- `EncodeAmp` and `EncodeRoadTextureLevel` saturate at full scale, so on a very
  short span a high Intensity flattens at the top instead of growing further.

### Effects card UI

The Effects card was rebuilt one effect at a time — Engine first, then
ABS, Road Texture, Lockup, and finally Threshold. All five now have
their own expander with Enable + sustained Test toggles; the
fire-and-forget 1s `TestPulse` mechanism this replaced (originally used
by all four non-Engine effects) has been fully removed —
`MBoosterEffectWorker.FireTestPulse`/`TestPulse` and
`MBoosterDeviceController.FireEffectTest` no longer exist.

Above all five expanders, a **Pedal Trace (last 5s)** sparkline
(`MBoosterPedalTraceViz`, reusing `MozaControls.BandwidthSparkline`
single-series with `MaxValue=100` and `OutBrush=Transparent` — its
second series is unbound, and without that the control's tip-dot
Ellipse still renders at its (0,0) default) plots the currently
selected device's pedal position so the user has a visual reference for
when the effects below actually trigger. Fed from
`UpdateMBoosterCurveMarkers`, which already runs at 30Hz (same cadence
as the curve editors' live position dot) — 150 samples × 1/30s = 5
seconds, `_mboosterPedalTraceSamples` — and reset to a flat baseline on
device switch so it doesn't show a discontinuous mix of two different
pedals' history.

**Engine Vibration** was the first effect rebuilt: it originally had two
real sliders, Frequency (Hz) and Intensity, with Frequency replacing the
telemetry-derived mapping (`clamp(rpm / 20000 * 200, 10, 200)` per doc
§ 4) with a fixed, user-chosen value.

That fixed slider has since been reverted: Engine's frequency is once
again telemetry-derived, this time to match AB9's parametric
engine-vibration model exactly (see `Ab9EngineVibrationWorker.Tick` and
`docs/protocol/devices/ab9-shifter.md`) rather than the old doc § 4
formula — `frequency = EngineRedlineFreqHz × (rpm / redline)`, clamped
to `MBoosterUiConstants.EngineFreqMinHz`/`MaxHz` (60–200Hz), where
`EngineRedlineFreqHz` is the constant frequency reached exactly at
redline (`MBoosterEffectWorker.EngineRedlineFreqHz`, pinned to
`EngineFreqMaxHz`) and `redline` is the game's reported `MaxRpm`
(`MBoosterTelemetrySnapshot.MaxRpm`, threaded from `AzomPlugin
.DataUpdate`), falling back to `EngineDefaultRedlineRpm` (8000, same
convention as `Ab9EngineVibrationWorker.DefaultRedlineRpm` and
`HardwareApplier`'s CM2 RPM-ramp fallback) when a game doesn't report
one. There is no user-facing Frequency slider for Engine any more —
`MBoosterEffectSettings.FrequencyHz` is unused for Engine and kept only
so older saved profiles still deserialize; only Intensity remains
user-configurable. The `rpm > 0.8 × idleRpm` activation gate is
unchanged.

Engine's Test control is a **toggle**, not the "Test 1s" button Lockup/
Threshold still use — ABS used to fire the same kind of one-shot 1s
pulse (`MBoosterEffectWorker.FireTestPulse`, a `TestPulse` with a fixed
deadline) before its own rebuild below, but Engine has no brake
modulation to preview against a live pedal press, so a timed pulse
didn't fit it well. Instead, `Test` turns the `MBoosterTestEffect.Engine`
bit of the worker's `_testMask` on/off
(`MBoosterEffectWorker.SetTestSustained`, wired through
`MBoosterDeviceController.SetEngineTestActive` → `SetTestActive`). Every
built-in test is one bit of that mask, so `MBoosterDeviceController.StopAllTests`
(called by the UI before the selected pedal changes, before a reseed and on
unload) clears all of them, custom-effect tests included; while on, the effect
runs indefinitely at the fixed redline frequency (there's no guarantee
a game is running to supply RPM during a test) and live-reads Intensity
from settings every tick (not a snapshot) so slider drags are felt
immediately. This bypasses the `Enabled`/RPM-idle gates entirely, same
as the other effects' test pulses. Three places explicitly turn it back
off so a forgotten toggle can't leave the pedal buzzing: switching the
selected mBooster device in the dropdown, closing the settings panel
(`OnUnloadedStopTimers`), and — same as always — `SendAllDisableFrames`
on controller dispose sends the wire-level disable regardless of this
flag's state: one disable frame per effect wire id
(`MozaMBoosterProtocol.AllEffectIds` — ABS, Lockup, Threshold, Engine,
Road Texture and G-Force; the effects that share Engine's id are covered
by its frame) to every motor id, sent after the workers have stopped so
no tick can stream a motor frame behind it.

**ABS rebuild**: three sliders — **Frequency (Hz)** (5–30,
`MBoosterEffectSettings.FrequencyHz`, bounds in
`MBoosterUiConstants.AbsFreqMinHz`/`AbsFreqMaxHz`, default 22 — the
exact value from the "known-good" real Pit House capture above),
**Intensity** (0–100%, unchanged in role), and **Smoothness** (0–100%,
new — pulse modulation depth, `MBoosterEffectSettings.SmoothnessPct`).
Frequency replaces the old ABS-activation-depth mapping (doc § 4:
`18 + abs01*12`, 18–30Hz) — moot in practice since the plugin's
snapshot exposes `AbsActive` as a bool, not the `0..1` float the
pseudocode expects, which collapsed that formula to a constant 30Hz
anyway. Smoothness is a host-side extension to
`MBoosterEffectSynthesizer.SynthesizeAbs`, *not* from the protocol
note: the function now takes a `smoothness01` parameter that
generalizes the ripple depth of `wave = baseline + depth * sin(phase)`,
where `depth = 0.5 - 0.4 * smoothness01`. At `smoothness01 = 1` (100%,
the default — preserves behavior for profiles that predate this
slider) `depth = 0.1`, reducing to the *exact* original verified
formula (`0.9 + 0.1*sin`) that the file's header comment warns not to
modify without verification — untouched, just reachable at one specific
input now. At `smoothness01 = 0` (0%) `depth = 0.5`, matching
`SynthesizeEngine`'s full 0..1 swing for a sharper, choppier pulse.

ABS also gets Engine's sustained Test toggle pattern
(`MBoosterTestEffect.Abs`/`SetAbsTestActive`, replacing
the old 1s `FireTestPulse` path for this effect only) — since ABS has
no live "how hard is ABS engaging" signal to preview against outside a
real ABS event, the toggle substitutes live brake position for
`absActive`, just indefinite and live-tracking Frequency/Intensity/
Smoothness every tick instead of snapshotting them at toggle-on time.
Unlike the old 1s pulse (which fired on any nonzero press, `brakeT >
0.01`), the sustained test gates at 60% brake (`brakeT < 0.6` stays
silent) — the test should only fire once you're pressing hard enough
to plausibly trigger real ABS, not on a light tap. The same three
turn-it-back-off safety nets apply (switching devices, closing the
settings panel, and `SendAllDisableFrames` on dispose).

**Overlap bug found and fixed while rebuilding this card**: pairing a
second `OffOnToggle` (the new Test toggle) next to the existing Enable
toggle, both at the pre-existing `Width="120"`, wasn't enough room for
either toggle's own label text *and* its OFF/ON pill — verified with an
offscreen WPF render (`RenderTargetBitmap`) of the card in isolation,
which showed the pill visually overlapping its own label, and the two
toggles bleeding into each other. Fixed by dropping the fixed `Width`
entirely (letting each toggle size to its natural content — the
`OffOnToggle` base style already defaults to `HorizontalAlignment=
"Left"`, so nothing stretches or clips) and giving the Test toggle a
`24px` left margin instead of `6px`. Re-verified clean at both 860px
and 620px card widths, including after adding ABS's three-slider
expander and the pedal trace sparkline above Engine's. Note this
`Width="120"` pattern is used on `OffOnToggle` instances throughout the
rest of `SettingsControl.xaml` (Handbrake/Throttle/Brake/Clutch/etc.) —
those weren't touched (out of scope here, and each only has one toggle,
not two competing for the same box), but the same latent overlap could
in principle apply to any of them with a long enough label/translation.

A second, unrelated alignment bug turned up the same way while adding
the pedal trace label: `SliderLabel`'s `MaxWidth` combined with its
inherited `HorizontalAlignment="Stretch"` centers the text when the
style is used standalone in a vertical `StackPanel` (as opposed to its
normal home in a `Grid.Column="Auto"`, where the column already hugs
the content and masks the issue). Fixed by adding explicit
`HorizontalAlignment="Left"` to both standalone uses — the new Pedal
Trace label and the pre-existing Start/End of Travel (mm) label above
the `MozaRangeSlider` — while leaving the (unaffected) `Grid.Column`
uses alone.

### Road Texture (effect type 9) — a genuinely different wire shape

**Road Texture** is the third effect rebuilt, and the first entirely
new one (ABS/Engine already existed pre-rebuild; this one didn't).
Confirmed as a *real* Pit House effect via two USB captures (a first
pass isolating the effect generally, then a stepped 0/25/50/75/100%
pass per control) rather than invented — see the original request
context. Two sliders: **Intensity** and **Smoothness**, both 0–100%,
plus the same Enable + sustained Test toggle pattern as Engine/ABS.

Previously only effect types 1–4 were verified against real hardware
captures (the frame diagram literally said "effect type (1..4)"). The
capture confirmed **effect type 9** is real and accepted by the
firmware — sustained valid frames, not silently dropped.

**The wire payload shape is materially different from the other four**,
reverse-engineered from the stepped capture:

```text
7e  09  24  12   b1  09  EN   SH   SL   NH  NL   IH   IL   CK
                 │   │   │    └─┴─smoothness u16 BE  └─┴─intensity u16 BE
                 │   │   └ enable (0 = off, 1 = on)
                 │   └ effect type (9 = Road Texture)
                 └ cmd id (0xb1)
```

- For ABS/Lockup/Threshold/Engine, the pad byte is always `0x00` and
  param1 is a per-cycle scaling factor derived from `ParamK`/freq. Road
  Texture repurposes those exact two byte positions (`pad`, `param1`)
  as the high/low bytes of a 16-bit **Smoothness** value instead.
- The "freq" slot (bytes 9–10, `EncodeFreq`'s home for every other
  effect) instead carries a **live noise sample** — confirmed by the
  first capture, where this field oscillated continuously the entire
  time the effect was on, cycling through roughly ±32700 with a
  ~0.7s period, regardless of what Intensity/Smoothness were set to.
- The "amp" slot (bytes 11–12, `EncodeAmp`'s home for every other
  effect) carries **Intensity**.

**Intensity and Smoothness share one encoding**, verified exactly
against all 8 stepped-capture data points (4 per parameter — 25/50/75/
100% each): `raw = round(pct / 100 * 65536) - 1`, clamped to 0 at
`pct <= 0`. This is a different formula shape from every other
reverse-engineered mbooster value in this doc (which use `* 65535` or
`* 65536 / fullscale`) — a "count-1" full-scale pattern instead. See
`MozaMBoosterProtocol.EncodeRoadTextureLevel`.

**Key architectural finding**: comparing the noise field's amplitude
range and oscillation rate across the 4 different Intensity values (and
separately across the 4 Smoothness values) in the stepped capture shows
neither changed the noise signal at all — same ~63500-64000 range, same
~1.3-1.6 peaks/sec regardless of setting. This means **the firmware
applies Intensity and Smoothness to the noise signal internally**;
Pit House just streams a constant-character reference noise waveform
alongside the two percentage values. Practically: this plugin doesn't
need to reverse-engineer Pit House's exact noise algorithm to work
correctly — any reasonable road-like noise generator satisfies the wire
contract, since the actual shaping happens firmware-side. See
`MBoosterEffectSynthesizer.SynthesizeRoadTextureNoise` (a deterministic
value-noise generator, explicitly *not* a decoded replica of Pit House's
own algorithm, since that wasn't necessary or knowable from this
evidence).

**The ~1.3-1.6 peaks/sec rate above is NOT trusted as Pit House's real
oscillation rate.** It reads the frame-by-frame sample sequence *as* the
waveform, which only holds if the noise is band-limited well under the
frame rate — nothing here established that, and road chatter is exactly
the case where it wouldn't be. Near-full-range excursions (±32700) at
~1.4/sec is the signature of *undersampled* broadband noise. It is also
physically implausible on its face: an effect Pit House ships as "Road
Texture", through a vibration motor, making full-scale excursions ~1.4
times a second is a slow ram, not texture.

The generator originally targeted that rate and consequently felt like
"running over a speedbump every 2 seconds" on real hardware (bug report
`NWS6EY7X`: 13 zero crossings in 18.1 s of emitted samples, 0.72-2.12 s
apart — the plugin faithfully reproducing the suspect number). It is now
two octaves, grain-dominant, and no longer targets that rate.

Note this does **not** disturb the architectural finding in this section.
"Intensity/Smoothness don't shape the noise" is a *comparative* result
across 4 settings each — it holds whether or not the absolute rate was
aliased, since it would have been aliased identically at every setting.
Settling the true rate needs a fresh Pit House road-texture capture read
with frame timestamps, not sample indices.

Because the payload shape differs so much from the other four effects,
Road Texture doesn't go through the shared `ProcessEffect`/
`BuildMotorFrame`/`ComputeParam1`/`EncodeFreq`/`EncodeAmp` pipeline —
it has its own `MozaMBoosterProtocol.BuildRoadTextureFrame` and
`MBoosterEffectWorker.ProcessRoadTextureEffect`, mirroring only the
activation-edge/disable-frame handling from `ProcessEffect`.
`BuildDisableFrame` needed no changes — zeroing every field produces
byte-identical output under either payload shape, matching the real
capture's disable frame exactly.

**Update**: Intensity is no longer a constant level while driving — it's
now scaled live by a road-roughness proxy every tick. SimHub's
`StatusDataBase` has **no generic suspension telemetry at all** (no
`Suspension*`/`Damper*`/`RideHeight*` properties — confirmed by
reflecting on `GameReaderCommon.dll` and cross-checking a live catalogue
of ~7700 SimHub property names; zero matches). The only way to get
*real* suspension travel is per-game reflection into each title's own
raw telemetry struct via `StatusDataBase.GetRawDataObject()` (the same
escape hatch `Telemetry/Frames/GameDataSnapshot.cs`'s
`TryReadRawCarCoordinates` already uses for car coordinates) — accurate
but fragile, since it only works for games whose raw struct happens to
expose it and can silently break if a SimHub game-plugin update changes
that struct's shape.

Chose the generic option instead: `StatusDataBase.AccelerationHeave`
(nullable `double`, vertical chassis G-force) is a real, standard field
present across every SimHub-supported game, and bumps produce vertical
acceleration whether or not a game exposes true suspension data. Added
`MBoosterTelemetrySnapshot.SuspensionHeaveG` (sourced from
`nd?.AccelerationHeave ?? 0.0` in `Plugin/AzomPlugin.cs`'s `DataUpdate`, same
fail-soft null-coalescing style as every other field on that snapshot)
and a `RoadTextureHeaveScaleMaxG = 1.0` constant (1g vertical accel
saturates roughness at 100%) in `MBoosterEffectWorker`. The activation
gate itself is unchanged (`Enabled && GameActive && VehicleSpeedMs >
0.5`) — what changed is that the transmitted Intensity is now
`userIntensityPct * roughness01` every tick
(`EffectState.RoadTextureRoughness01`, computed in
`UpdateRoadTextureRequest`, applied in `ProcessRoadTextureEffect`)
instead of the raw user percentage. The effect deliberately stays
"active" (streaming frames) continuously while driving rather than
toggling enable/disable edges on every smooth patch — only the
amplitude drops to near-zero, not the frame stream itself, since
flickering the wire-level enable bit on every dip below some fixed
threshold would be indistinguishable from Threshold's already-solved
hysteresis-latch problem, just reintroduced here for no reason. The
sustained Test toggle previews at `RoadTextureRoughness01 = 1` (full
scale) — like Engine's and ABS's tests, there's no live signal to
preview against outside a real drive, so it just uses the raw
configured settings. A matching `AccelerationHeave` test-mode signal
(`Telemetry/TestMode/TestSignalOverrides.cs`, a fast ±0.6g 700ms
oscillation — deliberately much quicker than the other orientation
signals' multi-second sweeps, to actually look like bumps) lets this be
exercised without a live game.

Caveat worth remembering: this is chassis motion, not actual suspension
travel — a curb strike and a mid-corner weight-transfer G-spike look
similar to `AccelerationHeave`. Good enough for "does the road feel
bumpy right now", not a precise physics replica.

**Update**: reversed the "stay active continuously" call above —
feedback was that a continuously-streaming ambient effect whose
amplitude merely dips low on smooth track doesn't read as "the pedal
triggers when you hit a bump/kerb", it reads as background hum. Road
Texture is now a genuine bump/kerb *trigger*, same "silent unless
something is actually happening" contract Lockup/ABS/Threshold already
have. A single bump only spikes `AccelerationHeave` for one or two 20 ms
ticks — too brief to feel as a motor pulse on its own — so
`UpdateRoadTextureRequest` runs a peak-and-decay envelope instead of
using the instantaneous reading directly: fast attack once
`|SuspensionHeaveG|` clears `RoadTextureBumpTriggerG` (0.15g, a
heuristic like Lockup's brake/speed/wheel-slip thresholds — no
hardware capture backs this since it's a host-side telemetry gate, not
a wire value), then exponential release (`RoadTextureBumpDecayTau` =
0.15 s) back toward zero. `EffectState.IntensityRequest` (and so the
activation edge in `ProcessRoadTextureEffect`) now tracks that envelope
crossing ~0.01 instead of "is the car moving", so the effect goes fully
silent (disable frame sent) between bumps and only streams frames for
the duration of each decaying pulse. `RoadTextureRoughness01` is still
the transmitted-Intensity multiplier, just envelope-shaped now instead
of the raw `|heave| / 1g` ratio.

**Update**: added a directional attack transient so a bump/kerb strike
leads with a punchy "hit" rather than easing in from the ambient noise
baseline — a haptics technique (asymmetric onset transients bias
perceived direction more than steady-state amplitude does), not a
protocol-verified behavior. `MBoosterEffectSynthesizer
.SynthesizeRoadTextureNoise` now cross-fades from a fast-decaying
directional spike (`RoadTextureAttackSign`, exponential decay over
`RoadTextureAttackSec` = 80 ms) into the regular ambient noise for the
first 80 ms of `elapsedSec` (time since the activation edge — i.e. time
since *this* bump started, resetting each time the effect goes
silent-to-active, so a sustained kerb only gets one punch on first
contact, not one per ripple). **`RoadTextureAttackSign`'s polarity is an
unverified guess** at "pushes the pedal face toward the driver's foot"
— there's no capture evidence for which raw-sample sign the
firmware/motor treats as which physical direction (prior Road Texture
work only needed to match amplitude/oscillation character, never a
sign's physical meaning). If it feels backwards on real hardware,
negate that one constant.

### Lockup rebuild

Fourth effect rebuilt, and the most direct port of the Engine/ABS
pattern: two sliders, **Frequency (Hz)** (10–100,
`MBoosterEffectSettings.FrequencyHz`, bounds in
`MBoosterUiConstants.LockupFreqMinHz`/`LockupFreqMaxHz`, default 55 —
the exact value from the "known-good" real Pit House capture above,
"Lockup on, 55 Hz, start of ramp") and **Intensity** (0–100%, unchanged
in role), plus Enable + sustained Test toggle. Frequency replaces the
old brake-position mapping (doc § 4: `40 + brake*30`, 40–70Hz) with a
fixed user-set value — same transformation as Engine/ABS, no new wire
evidence needed since Lockup's wire command (effect type 2) was already
verified.

Unlike ABS/Engine/Road Texture, Lockup's *activation* comes from
wheel-lock detection, not a game flag (see "Wheel lock / spin source"
under Wheel Spin); its intensity is the lock amount (0–1) × the
Intensity ceiling. The sustained Test toggle bypasses detection entirely
(same substitution the old 1s pulse used — live brake position stands
in for "is the wheel locking", since there's no live wheel-slip signal
to preview against outside a real drive), live-tracking Frequency/
Intensity every tick like the other three sustained toggles.

### Threshold rebuild

Fifth and last of the original four effects to be rebuilt (Road
Texture, added between Engine and Lockup, was the only genuinely new
one). Four sliders — more than any other effect, since Threshold
already had more moving parts than a simple frequency+intensity pair:

- **Trigger Input Level** (50–100%, new — `MBoosterEffectSettings
  .TriggerLevelPct`, bounds in `MBoosterUiConstants.ThresholdTriggerMinPct`
  /`MaxPct`, default 60) — the brake position at which the effect's
  rising-edge hysteresis latch fires. Replaces the original fixed
  `brake > 0.6` threshold (doc § 4). The release/falling threshold is
  *not* independently configurable — it stays a fixed 30 points below
  the trigger level (`Math.Max(0, triggerLevel - 0.3)`), preserving the
  original hysteresis gap rather than exposing a second slider for it.
  Default 60 exactly reproduces the original threshold. Bounded at 50%
  minimum since a threshold-braking effect firing on a barely-pressed
  pedal defeats the point.
- **Frequency (Hz)** (5–100, `FrequencyHz`, bounds in
  `MBoosterUiConstants.ThresholdFreqMinHz`/`ThresholdFreqMaxHz`,
  default 70 — the exact value from the `ComputeParam1` "known-good"
  reference table above, "Threshold @ 70 Hz -> 44"). Replaces the old
  brake-position mapping (`60 + brake*30`, 60–90Hz) — same
  transformation as the other three fixed-frequency rebuilds.
- **Intensity** (0–100%, unchanged in role).
- **Vibration Decay** (0–100%, new — `DecayPct`, default 20) — how much
  the pulse fades after its initial burst. Generalizes
  `MBoosterEffectSynthesizer.SynthesizeThreshold`'s fixed "20ms full +
  120ms @ 80% + 60ms gap" envelope (protocol-note-verified, same
  "do not modify" caveat `SynthesizeAbs` carries) into `sustain =
  intensity * (1 - decay/100)`. At the default 20, `1 - 0.2 = 0.8`
  exactly reproduces the original verified 80% sustain — same
  "reduces to the exact reference at its default" pattern used for
  ABS's Smoothness. 0 barely decays (near-full strength for the whole
  120ms); 100 drops to silence immediately after the burst, for a
  short, sharp tick instead of a sustained buzz.

Real gameplay is gated on `GameActive` and a 1 m/s vehicle-speed
floor (`ThresholdMinSpeedMs`): LMU reports Brake = 1.0 while the car
sits in the garage, which latched the effect indefinitely (bundle
7A5GZQRD). The Test toggle skips both gates.

The sustained Test toggle shares the *same* rising-edge hysteresis as
real gameplay — `_thresholdLatched` and the trigger/release thresholds
are computed once per tick and used by both the test and real paths,
whichever is active — rather than bypassing it like ABS's/Lockup's
tests bypass their own detection logic. The effect deliberately
doesn't fire on a light tap during testing: it only latches once brake
position crosses the configured Trigger Input Level, same as it would
in real gameplay, so the Test toggle actually verifies whether the
chosen threshold feels right instead of firing on anything. Frequency/
Intensity/Decay are still live-tracked from settings every tick (not
snapshotted); Trigger Input Level's *effect* on the live substituted
"live brake position" is real, not bypassed. This was also the last
effect using the old fire-and-forget 1s `TestPulse` mechanism — with
Threshold's rebuild, that whole mechanism (the `TestPulse` class,
`_thresholdPulse` field, `MBoosterEffectWorker.FireTestPulse`, and
`MBoosterDeviceController.FireEffectTest`) has been deleted entirely,
since nothing constructs one anymore.

### Brake Fade — real Travel End + Max Threshold calibration override, not a vibration effect

Sixth effect added. The motivating request was literal: "make the
pedal feel like it goes long (more travel needed for the same brake
force) when the brakes overheat, and softer/needing more pressure to
reach 100%" — i.e. simulate brake fade as an actual change in pedal
feel, not a buzz representing one. First attempt was a haptic
warning-cue effect (a sustained buzz on a new, uncaptured wire effect
type) — rejected on a second pass in favor of what was actually asked
for: dynamically rewriting TWO real hardware calibrations in lockstep.

- `mbooster-brake-travel-end` (cmdId `0x85`, the same wire command
  `TravelEndMm`'s own Pedal Feel slider writes) — more physical travel
  needed to reach 100%.
- `mbooster-brake-threshold` (cmdId `0xB3`, the same wire command
  `MaxThresholdKg`'s own Sim Input Mapping slider writes) — more
  load-cell force needed to reach 100%. This is the "softer to press"
  half, and it specifically has to be `MaxThresholdKg`, not the
  similarly-named `MaxForceKg` (Pedal Feel) — `MaxForceKg` is
  host-side only with no wire command at all (see "Pedal Feel" below),
  so ramping it would only change what this plugin's own dashboard
  reads, not what the game actually receives. `MaxThresholdKg` is the
  real, hardware-level equivalent, same category of command as
  `TravelEndMm`.

Both restore to the user's configured base value as brake temperature
cools. No new/unverified wire ID involved for either — both reuse
commands already confirmed real via Pit House USB captures.

**These writes wear the pedal's EEPROM.** Every other calibration write
in this app — `TravelStartMm`/`TravelEndMm`, `EndstopFrontStiffness`/
`EndstopEndStiffness`, `CurveY`, `MaxThresholdKg` — only fires when a
user drags a slider thumb, i.e. rarely, by design. Brake Fade writes on
its own, for as long as the brakes are hot. The user reports (2026-11-27)
that the firmware stores both registers in EEPROM, so every write is a
wear cycle and an override survives a power cycle. `UpdateBrakeFade`
rations them on one shared schedule rather than writing on every 20ms
tick:

- **Update Rate** (`MBoosterEffectSettings.BrakeFadeUpdateSec`, 10–120 s,
  default 15, the card's slider beside Source) — at most one round per
  interval for both registers together. It was a fixed 10 s
  (`BrakeFadeWriteMinIntervalSec`; the user asked for 5–10 s or less often).
  Cooling back to the base value waits for its round too. It used to
  bypass the throttle as a "safety" restore, so brakes hovering at the
  onset temperature could write on every crossing.
- `BrakeFadeWriteMinDeltaMm = 0.2` / `BrakeFadeWriteMinDeltaKg = 1.0` —
  within a round, a register is written only if its target moved this far
  from what it holds, or is back at the base.
- **Written at once**: an Enable or Test toggle edge (the user expects to
  feel it), and `RestoreBrakeFade`'s lifecycle restores below. Both count
  as the round's write, so the next temperature-driven write waits an
  interval.

The cost is lag: the pedal follows brake temperature in Update Rate steps, and the
card's "now" values with it. Dragging Added Travel / Added Max Threshold
while Test is on shows on the pedal at the next round, not at once.

**Each calibration fades from the value the card shows as the pedal's,
and restores to it.** That's the profile's `TravelEndMm` /
`MaxThresholdKg`, else (`-1`, never set in this profile) the pedal's own:
`MBoosterDeviceController.UnfadedTravelEndMm` / `UnfadedThresholdKg` —
the value a live (or leftover) override on that unit replaced, else the
unit's read-back. The override comes first because the read-back cache
takes write echoes, so after a fade write it holds the faded value; the
worker keeps an applied override's replaced value itself
(`_brakeFadeFrom*`). The fallback applies only on the pedal that owns
the unit's singleton registers (`OwnsSingletonRegisters`, its calib
device = the one Brake Fade writes); a register with no value yet (no
read-back) stays inert until one arrives, the other can still ramp.

The card shows the same values: the Pedal Feel End of Travel and Sim
Input Mapping Max Threshold sliders seed an unset field from the
override-excluded read-back (`SettingsControl.MBoosterUnfadedReadback`,
re-checked on the per-tick refresh), so a fade never shows as the
pedal's value, nor gets saved as it by the next edit. Max Threshold
used to seed an unset field with a fixed 100 kg whatever the pedal held.

**Restores.** `MBoosterEffectWorker.RestoreBrakeFade` writes both
calibrations back on the unit that holds the override (the unit they were
written to, tracked separately from the pedal's current target), and runs
whenever the override would otherwise be orphaned: on `Stop()` (the common
clean-disconnect/plugin-shutdown path), on calibration suspension, when the
pedal's role moves off Brake or its axis gate closes, and before fading a
different unit after the pedal's target changes. It writes the configured
base, or — when the profile no longer sets one (a profile switch mid-fade) —
the value the override replaced, which the worker keeps beside each applied
value. An override is dropped once its restore is queued; one whose write
couldn't go out (disconnected) stays applied and is retried.

**Surviving a restart (unclean exit).** An override lives in EEPROM, so a
crash or force-quit mid-fade leaves the pedal faded across restarts and
power cycles, and a later session would read the faded End of Travel / Max
Threshold back as if it were the pedal's own setting. So every override is
persisted the moment it is written, in the global (not per-profile)
settings: `AzomPluginSettings.MBoosterBrakeFadeOverrides`, keyed like
`MBoosterKnownPedals` (serial key and transport identity), one
`MBoosterBrakeFadeOverride` per unit — the config device id, and for each
register the value written and the value it replaced (-1 pair = not
overridden). The record follows every write and restore
(`MBoosterDeviceController.SetBrakeFadeLive` → the plugin's
`OnMBoosterBrakeFadeOverridesChanged`, `PersistSettings`) and is removed once
nothing is overridden.

On the next connect, once the lane's settings are final (serial resolved —
no fade can run before then), the controller loads what was left and
resolves it on the primary worker's tick (`ServiceBrakeFadeLeftovers`),
comparing each register with the unit's own read-back (the connect read
burst fills the `OutputRegisterValue` cache):

- The unit still reports the exact value Brake Fade wrote: it is a leftover.
  AZOM writes back the profile's value if the pedal that owns the unit's
  Travel / Max Threshold registers sets one (what the connect apply writes;
  writing it also wins any race with that apply), else the value the
  override replaced.
- It reports anything else: a profile apply, Pit House or a clean restore
  already changed it. The record is dropped with no write.
- It never reports within 30s, or the record names a unit id the lane doesn't
  have (USB ↔ routed since; a routed chain finds its units after connect, so
  this waits too): dropped, logged at Warn, nothing written.

No worker fades on the lane while a leftover is pending, so a fresh fade
can't interleave with a restore. A restart while the brakes are hot
therefore costs a restore then a new fade write. A clean shutdown restores
but may not get to persist the cleared record (the handler skips once the
plugin is shutting down); the next connect then finds the unit at its base
and drops the record unwritten.

**Telemetry**: `MBoosterTelemetrySnapshot.BrakeTempC`, from SimHub's
`DataCorePlugin.GameData.BrakesTemperatureMax`
(`StatusDataBase.BrakesTemperatureMax`, `MBoosterBrakeFade.SourceProperty`)
in `AzomPlugin.DataUpdate`, unless the card's **Source** sets another
(`MBoosterEffectSettings.BrakeFadeSourceFormula`, lane-wide; empty or the
default property = the default). That's a SimHub property or formula
(bare path, NCalc or `js:`, edited with Custom Effects' pencil/ƒₓ field —
see "Custom Effects" below), evaluated by the worker each tick with the
custom effects' haptics evaluator (`MBoosterBrakeFade.SourceTempC`) and by
the card with `AzomPlugin.EvalHapticsFormula`. Its value is read in
SimHub's temperature unit, like the default property, and the label says
which; the snapshot's `BrakeTempUnit` falls back to the setting itself
(`AzomPlugin.SimHubTemperatureUnit`) without game data. A raw game
property in a fixed unit needs converting in the formula. Reflecting
`GameReaderCommon.dll`:

- `BrakesTemperatureMax` is a plain `double`, not nullable. SimHub sets it
  to the max of `BrakeTemperatureFrontLeft/FrontRight/RearLeft/RearRight`
  each frame, so it's the hottest corner — any one overheating wheel fades
  the pedal. A game that doesn't fill in the corners leaves it 0, and the
  fade never starts.
- `TemperatureUnit` is the user's SimHub unit setting
  (`GameUnitSettings.LocalTemperatureUnitString`, the name of enum
  `LocalTemperatureUnit`: `Celcius` (sic), `Fahrenheit`, `Kelvin`), not a
  per-game hint. `MBoosterBrakeFade.ToCelsius` converts from it ("F" →
  Fahrenheit, "K" → Kelvin, anything else Celsius) and passes the raw unit
  on as `BrakeTempUnit`. Kelvin used to be taken as Celsius, fading 273°
  early.
- The unit is per game: `GameManagerBase` converts every temperature with
  `ConvertDegreesCToUserUnit` → its `GameUnitSettings` (the game's display
  override, else SimHub's global units), and `StatusData` takes
  `TemperatureUnit` from the same object. The card reads it without a
  game running as `PluginManager.GameManager.GameUnitSettings`
  (`AzomPlugin.SimHubTemperatureUnit`), the path SimHub's own dash
  "Temperature Unit" text uses.

**Design**, in `MBoosterEffectWorker.UpdateBrakeFade` with the math in
`MBoosterBrakeFade` — called every tick on the worker whose pedal holds
the Brake role, it computes one fade fraction from brake temp (1.0 while
the sustained Test toggle is on, 0.0 while disabled) and passes each
calibration's target to `UpdateBrakeFadeTravelEnd`/
`UpdateBrakeFadeThreshold`, so both progress in lockstep. Neither touches
the motor-stream slot or vibration priority ladder at all (this is a
completely separate mechanism from the vibration effects). The settings
are lane-wide (`MBoosterDeviceSettings.BrakeFade`, one brake temperature
per unit); the bases are the Brake pedal's own. Four settings, all set
on the card's graph (below):

- **Onset Temperature** (230–1190°C,
  `MBoosterEffectSettings.BrakeFadeOnsetC`, default 550) — fade starts.
  The floor is ~450°F (230°C = 446°F, 503 K); it was 300°C (road pads
  fade from ~300°C) until 2026-11-28.
- **Maximum Fade Temperature** (240–1200°C, `BrakeFadeFullC`) — fade is
  full. The two stay `BrakeFadeTempMinGapC` (10°C) apart; dragging one
  past the other pushes it. Null (a profile from before this setting)
  means Onset + `BrakeFadeLegacySpanC` (200), the old fixed span; the
  first edit of either temperature stores it.
- **Added Travel** (0–51.6 mm, `BrakeFadeAddedTravelMm`, default 10) —
  pedal-face arc mm (see "Travel display: pedal-face arc mm"), the unit
  the End of Travel slider shows, added to the base End of Travel at full
  fade. The target is `ScrewMm(ArcMm(base) + fade × added)`. The range
  ends at the most the cap leaves room for: arc(47.9) − arc(7.6, the
  shortest End of Travel), floored to 0.1.
- **Added Max Threshold** (`BrakeFadeAddedThresholdPct`, default 50) —
  share of the base Max Threshold added at full fade:
  `base × (1 + fade × pct / 100)`, capped at 200 kg. Its range runs to
  the whole % that reaches 200 kg from the base
  (`MBoosterBrakeFade.AddedThresholdMaxPct`: +300 % from 50 kg, 0 at
  200), or 0–100 % while the base is unknown; it used to stop at +100 %.

Temperatures are stored in °C but shown and dragged in SimHub's unit, in
tens of it, so a °F pick stores a fractional °C; the °C bounds clamp after
conversion.

Fade is linear in temperature between Onset and Maximum Fade. Both
targets are capped (`MBoosterUiConstants.BrakeFadeMaxTravelEndMm` =
47.9 screw mm = 61.5 arc mm as the card shows it, explicitly below
`TravelMaxMm`'s 49.7 screw mm (63.9 arc) slider ceiling per direct
instruction, not derived from any spec; `BrakeFadeMaxThresholdKg` =
200kg, the full scale of `MaxThresholdKg`'s wire encoding) and never go
below the base. If a base value is already at or above its cap, that
calibration is a no-op. Everything the card shows for travel is arc mm
(`MBoosterTravelArc.ShownArcMm`); screw mm stays in the wire values, the
cap constant and the worker's 0.2mm write delta.

Before these settings, both calibrations ramped from the base straight to
the caps over a fixed 200°C span — at full fade every pedal went to
47.9 screw mm (61.5 arc) and 200kg, whatever its own setting.

**Card readout** (`SettingsControl.RefreshMBoosterBrakeFadeReadout`, on
the 500ms refresh and every Brake Fade edit), in SimHub's unit:

- `BrakeFadeGraph`, against a fixed 130–1200°C axis (from 100° below the
  Onset floor; ticks at round values of the shown unit; Onset / Maximum
  Fade labelled above): what
  the fade adds to End of Travel (cyan, arc mm, 0 to Added Travel's max
  at the top) and Max Threshold (amber, % up to its 200 kg top), each flat to Onset,
  ramping to Maximum Fade, flat after. The ramps are sampled through
  `MBoosterBrakeFade.TravelEndMm/ThresholdKg`, so a cap flattens its line
  early; the asked-for ramp then stays dashed up to its knee, which is
  labelled with its Added amount (+mm / +%).
  The left gutter has both values at no fade (the base), the right at full
  fade; "—" and a faint line = base not set, nothing to fade. The base is
  the Brake worker's (`MBoosterDeviceController.BrakeFadeStatus`) while it
  runs, else the pedal's config. A dashed line marks the live brake
  temperature (`MozaMBoosterRegistry.LatestTelemetry`) while a game runs;
  while the fade runs (Enabled with a game, or Test), dots on the lines
  carry what the pedal holds now — the last value written, so up to one
  write round (Update Rate) behind. Test pins them to the full-fade knee.
- The knees are the only editor (`BrakeFadeGraph.Dragged` →
  `SettingsControl.MBoosterBrakeFadeGraph_Dragged`, which clamps and
  stores; temperatures arrive in °C): Onset sideways; each full-fade knee
  sideways (Maximum Fade) and up/down (its Added amount). Temperatures
  snap to tens of the shown unit, Added Travel to 0.1 mm, Added Max
  Threshold to 1 %; an axis moves only after 3 px, so a vertical drag
  leaves the temperature alone.
- With no device selected (the no-hardware preview) the card edits a
  local copy (`_mboosterBrakeFadePreview`), never saved, so it still
  responds.
- A `StatusPill` beside Enable / Test: Off, Waiting for
  pedal (no Brake worker running it: disconnected, leftovers pending,
  calibration), Test, Waiting for game, Below onset, Fading n%, Full fade.
- The **Source** field (`FormulaFieldTemplate`), labelled with the unit
  its value is read in, under the graph.

The sustained Test toggle holds both calibrations at their full-fade
values for as long as it's on (same always-allow-off semantics as the
other effects' tests — see `MBoosterDeviceController.SetEngineTestActive`),
bypassing Enabled and the temperature gate — there's no live
brake-temperature signal to preview against outside a real drive with
genuinely hot brakes, and unlike those tests, this one produces a real,
physically verifiable change: the pedal should visibly/physically
require more travel and more force while the test is on, and snap back
the moment it's switched off.

### Custom Effects — user-defined NCalc/SimHub-driven vibration

Seventh addition to the Effects card, and the first that isn't a fixed,
pre-built effect: a user-addable list of custom effects
(`MBoosterDeviceSettings.CustomEffects`, `List<MBoosterCustomEffect>`),
each rendered as its own Expander in the "Custom Effects"
card below the five built-in effects. Each entry has Name, Enable, a
Formula field, an optional Threshold gate, and Frequency/Intensity
sliders. A "+ Add Custom Effect" button creates a new blank entry; each
entry's own "Delete Effect" button removes it.

**Formula editing reuses SimHub's own property-binding UI verbatim** —
the same dual-mode pencil/ƒₓ editor `docs/ncalc-channel-mapping.md`
already built for the telemetry channel-mapper, applied to
`MBoosterCustomEffect.Formula` instead of a channel's `SimHubProperty`.
`MBoosterCustomEffectRow` derives from `FormulaFieldBase`
(`UI/Common/FormulaField.cs`), drawn by `SettingsControl.xaml`'s
`FormulaFieldTemplate`; Brake Fade's source is the same field (a
delegate-backed `FormulaField`), so both get identical buttons:

- **Pencil** → the simple inline editor: a filterable, virtualized list
  of every live SimHub property name (`AzomPlugin.GetAllSimHubPropertyNames()`,
  re-read on each open, as the game's properties change with the game).
  Picking one commits a bare property path. One inline editor is open at
  a time across all fields (`SettingsControl.FormulaFields`).
- **ƒₓ** → SimHub's own `BindingEditor` dialog through
  `FormulaEditing.EditAsync`, opened against the shared `NCalcEngineBase`
  (`AzomPlugin.ChannelFormulaEngine`) on the shown formula — full NCalc
  `[prop]` expressions or a `js:` JavaScript escape, exactly as in the
  dashboard/channel-mapper formula dialog. OK stores the result (a sole
  `[property]` unwrapped to a bare path), cancel leaves it.

Formula stays a single persisted string (`MBoosterCustomEffect.Formula`)
exactly like `ChannelDefinition.SimHubProperty` — no schema/persistence
change from either editor path, both just write back through the row's
`Formula` setter.

**Two modes**, mirroring the built-ins' pulse-vs-continuous split:

- **Threshold off** (default) — the formula's value (clamped 0..1) scales
  Intensity every tick, continuously, like Engine. The user's formula is
  responsible for producing a sensible 0..1 range.
- **Threshold on** — a pulse trigger: the effect vibrates at the
  configured fixed Intensity whenever the formula's value is `>=`
  Threshold, like Lockup/Threshold. No release hysteresis (unlike the
  built-in Threshold effect's 30-point gap) — this is a v1 simplification.

**Wire transport — no new protocol ID.** There is no verified wire effect
type for arbitrary user content (only 1/2/3/4/9 are confirmed real — see
"Effect IDs" above), so every custom effect is transmitted using the
already-verified **Engine (effect type 4)** frame shape, `ParamKEngine`,
and Engine's own plain-sine waveform
(`MBoosterEffectSynthesizer.SynthesizeEngine`) —
`MBoosterEffectWorker.ProcessCustomEffect`. This means a custom effect
shares Engine's exact wire slot: if a custom effect and the real Engine
effect (or another custom effect) are active in the same tick, only the
last one processed reaches the motor (same latest-wins masking rule as
every other pair in the priority ladder — see "Stream lane" above).
Custom effects are emitted right after Engine/Road Texture and before
Abs/Lockup/Threshold in `Tick()`, so a real safety-relevant braking cue
always overrides a custom effect, but a custom effect can
override ambient Engine vibration.

Capped at `CustomEffectScaleMax = 0.10` (same ceiling as Engine) since a
continuous-mode custom effect can run indefinitely and would otherwise
dominate the other effects, same rationale as Engine's own cap.

**Per-effect state** lives in `MBoosterEffectWorker._customEffectStates`
(`Dictionary<string, EffectState>` keyed by `MBoosterCustomEffect.Id`, a
GUID stable across list edits/reorders). An effect deleted from the
settings list has its worker state pruned each tick
(`UpdateAndProcessCustomEffects`) — if it was still vibrating, a disable
frame is sent first so the last-active waveform can't latch, same rule
every other effect's deactivation edge follows.

**Formula evaluation** reuses `SimHubPropertyResolver.ResolveAsDouble`
(threaded into the worker via a `Func<string, double>` constructor
parameter — `MozaMBoosterRegistry` → `MBoosterDeviceController` →
`MBoosterEffectWorker`, mirroring the existing `settingsLookup`/
`isShuttingDown` injection pattern) rather than the fixed
`MBoosterTelemetrySnapshot` struct the built-in effects read — the whole
point of NCalc formulas is access to *any* SimHub property, not just the
9 fields the snapshot carries. Evaluated live every tick (not cached), so
editing the formula text is felt immediately; a bad/unresolvable formula
reads as `0` (fail-soft, matching every other NCalc consumer in this app)
rather than throwing.

Has the same sustained Test toggle pattern as the five built-ins
(`MBoosterEffectWorker.SetCustomEffectTestSustained`, keyed by effect id
in a `ConcurrentDictionary<string, bool>` rather than one bool field since
the count is unbounded): while on, the effect runs continuously at its
live Frequency/Intensity, bypassing Enabled/Formula/Threshold entirely —
there's no live signal to preview a user's arbitrary formula against
outside whatever it's actually wired to, same substitution Engine's own
test toggle uses. Never persisted (fresh row instances always start
unchecked); explicitly turned off when switching the selected mBooster
device or closing the settings panel
(`SettingsControl.StopAllCustomEffectTests`), same safety net the other
five effects' tests have.

## What Pit House reads (2026-09-08 captures)

### Connect handshake — twelve frames, in this order

Every one of these groups was already decoded on the `wheel`/`base` buses, so
the `mbooster-*` entries are plain twins. Re-runs verbatim on every reconnect,
which is what a calibration's soft reboot produces.

```text
7e 00 09 12            presence         → 89 21 00 02
7e 04 04 12 00000000   device-type      → 84 21 01 02 00 08
7e 00 06 12            mcu uid          → 86 21 2b 00 29 00 0f "Q419960"
7e 01 02 12 00         device-presence  → 82 21 02
7e 04 05 12 00000000   capabilities     → 85 21 01 02 53 00
7e 01 07 12 01         model name       → 87 21 01 "mBooster"
7e 01 0f 12 01         sw version       → 8f 21 01 "RS21-P01-MC PB"
7e 01 11 12 04         identity-11      → 91 21 04 01
7e 01 08 12 01         hw version      → 88 21 01 "RS21-P01-HW PM-C"
7e 01 10 12 00         serial a         → 90 21 00 "6d6Eai+WZC4CKKPy"
7e 01 08 12 02         hw sub           → 88 21 02 "U-V12"
7e 01 10 12 01         serial b         → 90 21 01 "EeW7Mh/ODpCPuVL1H"
```

`mbooster-device-type` needs `payloadBytes = 4`, not 0: `BuildReadMessage`
appends `PayloadBytes` zeros, and 0 emitted a shorter `7e 00 04 12` that the
capture never shows. Same as `base-fw-version`.

### Per-cycle config read set (~2 s, group 35 to `0x12`)

`0x01`–`0x09`, `0x0D`–`0x1D`, `0x21`–`0x24`, `0x84`, `0x85`, `0xAB`+sel `07`,
`0xAD`+sel `00`/`01`, `0xAE`+sel `00`/`01`, `0xB2`+sel `00`/`01`, `0xB3`,
`0xB4`. Plus `0x24` alone every 80 ms while the Pedal Feel page is open (see
[Live load-cell force](#live-load-cell-force--0x24-pressure_weight)). Pit House reads neither `0xB7` nor
anything the plugin reads that it doesn't.

Two things this exposed in `RequestCalibrationReads`:

- Travel, End Stop, Friction, Damping and Deadzone were **never read back**,
  only written — they were registered with read group 35 but absent from the
  burst, so the UI could not seed from the device.
- The fifteen `mbooster-{throttle,brake,clutch}-y1..y5` reads it *did* ask for
  were **silently dropped**: those commands lost their entries when the output
  curve moved host-side, and `SendRead` returns false for an unknown name. Pit
  House still reads all fifteen, so they are back — and written too, as the
  output curve of every pedal (see [Sim Input Mapping](#sim-input-mapping)).

### Auto-sleep — `0xB4`

Pit House's `enter_sleep_time`: the host unit's idle timeout in **minutes**,
`0` = off. Captured through the moza-simulator bridge (Pit House 1.4.1.13,
2026-09-29) — 5 h, 1 min, then Off:

```
24 12 b4 00 00 01 2c    300 min
24 12 b4 00 00 00 01    1 min
24 12 b4 00 00 00 00    off
```

Written to the host id only (never a chained unit), group 36; read
back on group 35 in Pit House's per-cycle set. Registered as
`mbooster-sleep-minutes` (width 4 — same wire bytes). The plugin exposes it as
a lane-wide 0–300 slider, saved globally per lane rather than per profile
(`AzomPluginSettings.MBoosterSleepMinutes`, keyed like the device settings;
absent = no override), and writes it in the connect-time apply. It reads `0` during a
travel calibration until the post-calibration reboot (see
[Travel calibration](#travel-calibration--group-0x26-38-cmd-0x0d--0x11)).

### Live load-cell force — `0x24` (`pressure_weight`)

The unit's live load-cell force, in N: what Pit House's Pedal Feel page
shows as "输出力" (output force), `pressure_weight.value / 9.8` kg next to the
pedal's position. From Pit House 1.4.2.7 itself, not yet a capture with a
foot on the pedal (every real capture so far is a calibration sweep, where
the motor moves the pedal and it read 0):

- **Wire definition.** Its parameter registration in `MOZA Pit House.exe`
  builds cmd `0x24`, 4 bytes, with the same type arguments as
  `brake_press_combine` (`0x1A`, the float AZOM reads as the sensor ratio)
  and a 0–200 range; the int registers either side (`0x21`–`0x23`) are
  2 bytes with different type arguments. Device-wide (no role prefix), so
  each unit reports its own motor pedal's load cell. The table registers it
  for hardware `P01|P02|P03`: the CRP2 and SRP2 pedal sets report their brake
  the same way (see [pedals-0x19.md](pedals-0x19.md)). An mBooster's passive
  pedals get no force readout in Pit House.
- **Polling.** The page's QML re-reads it with a `Timer` every 80 ms (250 ms
  while Pit House isn't the active window), only while the page is visible
  and the unit connected — the "~15 Hz `0x24`" in the 2026-09-08 captures.
  The frame is the per-cycle read, `7e 05 23 <dev> 24 00 00 00 00`.
- **Position beside it.** `currentPercent` is `<role>_theta` (group `0x25`
  cmds `1..3`), mirrored when the role's direction is reversed. Pit House's
  calibration page sets Range Start/End from `<role>_theta` and its Sim
  Input Mapping graph plots (`<role>_theta`, HID output). The 2026-09-08
  motor calibration sweep read 0 → 19660 → 0. That peak is not a full-scale
  reference. See the [pedal capture](#what-theta-reports) below.

AZOM registers it as `mbooster-pressure-weight` (float) and keeps it in the
status read set. While the Pedal Feel live readout is on screen,
the panel polls the selected active pedal's unit on Pit House's cadence and
converts N to kg by dividing by 9.8 (`MBoosterSettingsPanel.PollMBoosterLiveForceKg`). A
reading older than 1 s isn't shown. Passive pedals have no load-cell
reading and show no kg. The TARE button beside it sets Deadzone to that
reading, rounded to 0.01 kg (Deadzone's stored precision; its box shows
0.1) and clamped to the slider's range, as a slider edit would
(`MBoosterTare_Click`); it is disabled while there is no reading.

### What theta reports

On one USB pair of active pedals, the brake's group `0x25` command 2
changed with **Sensor Ratio and Max Threshold**. These samples are from
separate sweeps, with the same 25.6 mm usable span and 33 kg Max Force.
Force here is the plugin's load-cell reading, without an external scale.

| Load cell share | Max Threshold | Force | Raw theta | Raw / 65535 |
|---:|---:|---:|---:|---:|
| 100% | 30 kg | 9.901 kg | 21673 | 33.1% |
| 100% | 15 kg | 10.021 kg | 43817 | 66.9% |
| 100% | 15 kg | 16.885 kg | 65535 | 100% |
| 50% | 15 kg | 9.889 kg | 33119 | 50.5% |
| 0% | 15 kg | 9.997 kg | 23128 | 35.3% |
| 0% | 15 kg | 15.749 kg | 36634 | 55.9% |

With compensation enabled and 100% load cell, the normalized signal
tracked force divided by the nominal threshold and saturated during a
partial stroke. The 50% run gave an intermediate reading around 10 kg.
These separate passes do not establish an exact mixing law.

**Angle-only endpoint check.** Three further press–hold–release sweeps
used the same brake and 25.6 mm usable span, with a reported 0% load-cell
share, normal direction, 6.48 kg Deadzone, 15.28 kg Max Force and 15 kg
Max Threshold. All three reached 65535 and returned to zero.

| Sweep | Force at first theta = 65535 | Peak force | Peak HID |
|---:|---:|---:|---:|
| 1 | 14.924 kg | 16.598 kg | 100% |
| 2 | 15.856 kg | 17.483 kg | 100% |
| 3 | 15.545 kg | 19.886 kg | 100% |

On sweep 3, theta stayed at 65535 from 4.213 to 7.726 s across 38
distinct replies while the force rose and fell. This supports
`theta / 65535` for the angle-only signal on this brake. Travel in mm
uses that fraction of the configured usable arc. The captures have no
independent displacement reference to verify the physical stop or the
linearity of intermediate distances.

In this pair the brake was the USB host (`0x12`) and the throttle was on
`0x1e`. Command 1 **on the host** kept returning zero even with throttle
HID above 80%, at both 26.9 mm and 16 mm usable spans. AZOM now addresses
group `0x25` to the selected pedal's own unit, using the same role map as
the pressure read. Replies are keyed by both source unit and role. A
host reply (`0x21`) cannot overwrite a chained reply (`0xd1` or `0xe1`).
The tooltip includes the requested unit address and raw theta.

### Brake load-cell compensation

Open **Load Cell Settings** on the active brake's page. Compensation defaults to off. AZOM stores the accepted
factor and switch by the motor pedal's case-sensitive serial number in
`MBoosterLoadCells`. A profile stores its nominal Max Threshold. Reading
preferences leaves settings unchanged. There is no factor until the pedal
is calibrated or one is entered, and the switch stays disabled until then.
For an enabled brake the device
gets `nominal kg × factor` before wire encoding. For example, 30 kg and
0.9156 request 27.468 kg. Brake Fade is configured and shown in nominal kg;
only its register writes are compensated. The factor does not rescale
pressure readings, Max Force, or the HID axis.

A profile without a Max Threshold takes the unit's (Brake Fade's override
excluded), divided by the factor, once the lane's serials have settled
(`AzomPlugin.AdoptUnitThreshold`). The register keeps its value, and a
compensated read-back is never compensated again. Until the unit reports
one the slider shows 200 kg, unsaved.

The wizard isolates the load-cell channel while collecting a slow press
and release. Each direction needs at least 16 samples spanning 6 of 8
sections. Release tracking continues through the deadzone to rest. The
fit pairs pressure samples with interpolated brake output, reverses Sim
Input Mapping and excludes clipped output. It fits the slope of unmapped
output against force divided by the **device** threshold, balancing the
sections and rejecting outliers. Press and release must agree within
0.035. The accepted factor is their mean, rounded to four decimals.
Values from 0.995 through 1.01 give unity and disable compensation.
The fit aligns two device signals. Absolute force needs a reference scale.

Before temporarily setting Sensor Ratio to 100%, AZOM records the original
ratio in the plugin settings (`MBoosterSensorRatioRestore`, global, by pedal
serial) and saves them at once.
Closing the wizard restores the current profile's explicit ratio, including
zero, or the original reading if unset. After interruption the reconnect
timer checks the same brake serial and requests fresh readback before
restoring a remaining 100% override. Other values are left alone. Check
Sensor Ratio on the device if the recovery warning persists.

### Registers with no decoded meaning

| cmd | width | `0x12` | `0x1d` | reading |
|---|---|---|---|---|
| `0x0D` | 2 | `0000` | `0000` | constant |
| `0x21` | 2 | `0001` | `0002` | role of local channel T — see below |
| `0x22` | 2 | `0002` | `0001` | role of local channel B (the motor pedal) — see below |
| `0x23` | 2 | `0003` | `0003` | role of local channel C |
| `0xB4` | 4 | `2`→`0`→`2` | `2` | **auto-sleep minutes** — see [Auto-sleep](#auto-sleep--0xb4) |

**`0x21`/`0x22`/`0x23` are the unit's pedal-role map, and Pit House assigns
roles from it.** Identity on the host; throttle/brake swapped (`2/1/3`) on a
chained throttle unit in Pit House's own 2026-09-08 captures. Tested against
Pit House 1.4.1.13 with the moza-simulator mBooster chain: the same chain with
the chained unit at `2/1/3` is listed as `receiverId 13 role Throttle`; at
`1/2/3` it is `role Brake`, alongside the host's Brake — two brakes, no
throttle. JCJ5AEA2's chained unit reads `1/2/3` from the start of that
session, which is why its throttle calibration failed there (see Travel
calibration); what set it to `1/2/3` is not known. All six
registers are read, stored per device and printed in the diagnostics dump
(`status=[…]`); the chain probe reads the block from every chained id
(`ProbeChainDevice`).

Meaning, from Pit House assigning roles against the simulator (2026-09-29,
log `PedalRole::bindRole - writeRole Slot 写入 -> <role>`): `0x21`/`0x22`/`0x23`
hold the role (1 Throttle, 2 Brake, 3 Clutch) of the unit's local channels
T/B/C. The motor pedal is always local channel **B**, so `0x22` is that unit's
pedal role (and why every unit's firmware calls its own pedal "brake"). Pit
House assigns a role with a plain write, echoed:

```text
h2b  24 12 22 00 03      host's pedal -> Clutch
h2b  24 12 22 00 01      host's pedal -> Throttle
h2b  24 12 21 00 02      host channel T (where the chained unit hangs) -> Brake
h2b  24 1d 22 00 02      chained unit's pedal -> Brake
```

A role change also pushes the settings Pit House keeps for the NEW role.
Chained unit Throttle → Clutch (2026-09-29):

```text
h2b  24 12 21 00 03      host channel T -> Clutch   (first)
h2b  24 1d ...           the clutch role's config: 0x84/0x85 travel, 0xAB
                         feel curve 01-0E, 0xAD damping, 0xAE friction,
                         0xB2 end stops, 0xB7 segmented damping
h2b  24 1d 22 00 03      chained unit's pedal -> Clutch
h2b  24 1d 08 00 0d      clutch-min
h2b  24 1d 09 00 58      clutch-max
```

Travel, damping and clutch min/max differed from the unit's previous
read-backs, so these are stored per-role values, not a re-send. The plugin
stores config per pedal, not per role. After its own role write it holds any
config write whose target contradicts the write (the map is stale until the
next host heartbeat, ~1 min) and re-applies the lane once the heartbeat places
the role on the unit it was written to — which moves the role-keyed registers
(dir/min/max/y1-5, brake threshold/ratio) under the new role. Unconfirmed after
3 min, it falls back to the map as reported. Confirmation needs the live
heartbeat's host/remote locality to agree: the single-active-pedal map is built
from the plugin's own role setting and proves nothing.

A single unit does the same (moza-simulator `mbooster` bridge, active brake
with passive throttle and clutch, Pit House 1.4.1.13, 2026-10-10). Brake →
Throttle, one burst: the throttle role's stored feel config (`0x84`/`0x85`,
`0xAB` 01–0E, `0xAD`, `0xAE`, `0xB2`), the `b1` motor frames, `24 12 22 00 01`
part-way through, then `throttle-y1..y4`, `throttle-max`, `0xB7`,
`throttle-min`. Back to Brake mirrors it with the brake role's values and
`22 00 02`. `y5` was in neither (both roles held 100). The values restored
were the role's stored ones, not the curve edited moments before.

The plugin's re-apply after its own role write matches it on a single unit:
the `0x22` read-back already agrees with the heartbeat's host locality, so it
follows ~60 ms after the write (against the sim); a chain waits for the next
heartbeat. The role is also part of the profile while the unit holds one
register: the connect,
profile-switch and routing re-applies write the profile's role first when the
host's `0x22` reads otherwise — a role the profile sets, never the axis-order
default, so a role chosen in Pit House survives an untouched profile
(`MBoosterDeviceController.SyncPedalRole`;
bug report NPN9FR6W started in a profile with the brake set to Throttle while
the unit read Brake). Single-active-unit lanes only, and never while a role
write is waiting for the heartbeat. A passive pedal's role lives on the host's
channel register (`0x21`/`0x23`), and Pit House writes it with the same plain
echoed write (Pit House 1.4.2.7 against the moza-simulator `mbooster` chain —
active brake on the host, chained throttle on T, passive clutch on C —
2026-11-26, the passive pedal set to Throttle from its "Clutch Setting" page):

```text
h2b  24 12 23 00 01      host channel C (passive pedal) -> Throttle
```

That one frame is the whole change: no swap, and no stored config pushed (a
passive pedal has nothing on the unit to configure). Its curve and range then
go to the host under the new role (`throttle-y1..y5`, `throttle-max`). The
plugin writes it the same way when a role change swaps with a passive pedal —
see "the roles are the hardware's" below.

**Writing a chained pedal's role** (bug report 4J8FZ5AF). A role write goes to
the edited pedal's host channel register — `0x22` for the host's own motor
pedal; for a chained unit, the host register of the channel the heartbeat
marks **remote**, then the unit's `0x22` (`WriteChannelRoles`). 4J8FZ5AF's
chain hangs off host channel **C** (`Clutch=remote`, `PD Linked:[T 0 B 1 C 1]`),
not T as in every earlier capture; the plugin always wrote `0x21`, so the
chained pedal kept reporting as Clutch through the host's `0x23`. With one
remote channel and one answering chained unit the link is that unit; with
several, the unit whose own `0x22` matches the channel's role.

**On a USB lane the roles are the hardware's.** Once the host's map has been
read and every connected pedal is typed (active or passive), a USB lane takes
an axis's role from it — axis = role, see below — not from the per-axis
profile setting (`MBoosterDeviceController.DeviceRolesKnown` / `AxisRole`).
The per-axis `AxisRoles` went stale on every role write there, since the write
moves the pedal to another axis: 4J8FZ5AF's labels named the host's brake
"Clutch" and the chained clutch "Throttle", and the next edit started from
those. A role edit there (`AssignAxisRole`) swaps with the connected pedal
already holding the new role — a passive one included, through its host
channel register only (`TryChannelUnit`; no pending-role entry, the map
read-back confirms it) — and an unconnected channel is left holding a
duplicate, as Pit House leaves it. Disabled is not a hardware role, so a
connected passive pedal always holds one there.

Lanes with a passive pedal used to be excluded (profile roles, only the
motor pedal's role written) because no capture showed a passive channel
register being written. That broke role changes on the common rig with one:
a motor pedal's role write moved it to another axis under the profile's
per-axis roles, and the swapped passive pedal's new role stayed profile-only,
so the hardware kept a duplicate (moza-simulator, 2026-11-26: chained throttle
set to Clutch left the host at `3/2/3`). Since the move the profile's role is
re-applied on connect (`SyncPedalRole`) only for a lane's lone pedal there,
as on chains of active pedals. Routed lanes keep the profile's roles and
write each active pedal's role as before (`WriteAxisRoles`).

**Settings follow the chain.** A lane's settings are keyed by the serial of
the unit on USB. In 4J8FZ5AF the chain was re-cabled so the other unit is on
USB; the previous lane key is now the chained `0x1e`'s serial
(`chain-probe … mbooster-serial-a/-b`), so the lane started on a fresh entry.
When the USB unit's key holds no real values and exactly one chained unit's
serial keys a real entry, the plugin moves that entry to the lane
(`AzomPlugin.AdoptChainMBoosterSettings`), per profile.

**Duplicate roles are allowed.** Pit House, setting the host's Brake to
Throttle while the chained unit was Throttle (2026-09-29), wrote only the host
(`22 00 01` plus the throttle role's stored config and throttle min/max /
y1-y4) and logged both units as `role= "Throttle"`, no conflict. Pit House
1.4.2.7 (2026-11-26, same rig as above) never swaps either: chained Throttle →
Clutch wrote host `21 00 03` + `24 1d 22 00 03` and left the passive clutch on
`0x23` = 3 (two clutches); chained → Brake wrote `21 00 02` + `24 1d 22 00 02`
next to the host's Brake (two brakes). Its log names the step
(`updateMainDeviceChannelRole "throttle"` — the host's channel-T register
follows the chained unit's role) and flags the transient mismatch
(`角色一致性检查 … Inconsistency: true`), nothing more. The plugin
swaps with the connected pedal holding the new role (USB lanes, passive
included). Its role map is keyed by role, so for a shared role (one Pit House
left): a passive pedal's writes go to the host, a role's sole motor pedal
keeps the map's placement, and two motor pedals on one role get no config
writes (logged) — the map cannot tell them apart. While two connected
channels share a role the plugin's host map is incomplete
(`HostChannelRoles`), so it can't change roles on that lane until the
duplicate is resolved (in Pit House). The host heartbeat names channels, not
roles (GQ8HAWCV), so a duplicate doesn't change its pedal lines; the
simulator named them by role until 2026-11-26 and collapsed a duplicate into
one line.

After each, Pit House's topology lines follow the new values. For JCJ5AEA2's
chained unit (really the throttle, `0x22` = 2) the repair is Pit House's own
write `24 1d 22 00 01`.

**A channel reports on the HID axis of its role, not of its name** (bug report
GQ8HAWCV: three standalone units, one per USB). Every unit's heartbeat said
`Brake pedal is connected` / `PD Linked:[T 0 B 1 C 0]`; the HID moved:

| port | `0x21/0x22/0x23` | HID usage that moved |
|---|---|---|
| COM9 | `1/2/3` | `0x34` (Ry, axis 1) |
| COM3 | `3/2/1` | `0x34` (Ry, axis 1) |
| COM8 | `2/1/3` | `0x33` (Rx, axis 0) |

So channel X reports on axis `0x2X − 1`. The host's map is identity in every
chain capture so far (KG143GNC: the chained throttle on the host's channel T
moved Rx), which is why axis = channel held until now. The plugin keeps the
heartbeat state (connectivity, types, locality, and their persisted seeds)
indexed by channel and derives the axis-indexed views through the host's map
(`MBoosterDeviceController.RederiveAxisViews`), USB lanes only. It keeps the
last complete map across a port bounce, and when two connected channels would
land on one axis (logged) — seen between a role swap's two register
read-backs. A role write moves the pedal's axis with it; the read-back
re-routes the lane. Before this, COM8 read 0, and a role write on a standalone
unit would do the same.

### Firmware error reports — group `0x0E`, sub `03` / `04`

A unit reports an error unprompted on group `0x0E`; Pit House acks it and
the unit confirms (Pit House captures "Brake pedal travel calibration" and
"Brake motor calibration", 2026-09-08):

```text
b2h  7e 05 0e 21 03 00 28 00 01 eb    report  code 0x0028 (40)
h2b  7e 04 0e 12 04 00 28 01 dc       ack     04 <code> 01, to the unit's own id
b2h  7e 05 8e 21 04 00 28 00 01 6c    confirm
```

Unacked, the report repeats once a second: JCJ5AEA2's chained unit sent code
50 (`03 00 32 00 01`, after its `Brake Encoder Abnormal Reset` log line) all
session, because AZOM never acked. Pit House acks only 40 and 50 in the
captures: 42 (`0x2a`, reported alongside 40, never repeated) and `0x9f`
(repeated at 1 Hz for 78 s during the motor calibration, then stopped) go
unacked. The host raises 40 while a chained unit is offline (`error_code 40
occurs` / `T-PD Offline!`, then `clear`); 50 is the encoder error above. AZOM
acks exactly 40 and 50, the same way
(`MozaMBoosterProtocol.BuildErrorAckFrame`, from
`MBoosterDeviceController.OnFirmwareErrorReport`), and logs each (unit, code)
once.

### Parameter table — group `0x0E`, sub `00`

Pit House reads a per-unit parameter table on group `0x0E`: request
`00 <index:2 BE>`, reply on `0x8E` `00 <index:2 BE> <value:4 BE>`. Every index
answers; unset ones read `00 00 80 00`. The captures cover indexes
`0x0001`–`0x0014`, `0x012c`–`0x0140`, `0x0190`–`0x0191` and `0x1388`–`0x138a`
(46 set per unit). Meaning not decoded; AZOM does not read it. The simulator
seed `mbooster_chain_pithouse_0908.json` carries both units' values.

## Calibration surface (experimental)

The protocol note marks the pedal-config command surface (group 35
read, group 36 write) as "likely but unverified" on mBooster firmware.
The plugin ships the full surface in
[`MozaCommandDatabase.cs`](../../../Protocol/Common/MozaCommandDatabase.cs)
under the `mbooster-*` prefix anyway — the user opted in. A passive
pedal's Direction and output range are written from the Pedals tab
(`UI/Devices/Pedals/PedalsSettingsPanel` `WritePassivePedal`).

Every one of these registers is **flash-backed**, and each write
additionally drags the 6-frame [curve7 resync](#pedal-feel)
behind it, so the slider handlers must not write per tick. Bundle KY3HK4QP
(AZOM's own traffic, not a Pit House capture — the plugin unconditionally
tacked the resync onto every calibration write at the time) shows the cost
unthrottled: a ~2 s Max Threshold drag emitted 77 threshold and 462 curve7
frames — ~40 writes/second into flash. UI writes are therefore parked
latest-wins per (device, command) and flushed once the drag settles
(`MBoosterDeviceController.QueueCalibWrite`, ~400 ms quiet window — the
same shape `HardwareApplier.QueueWheelCfgWrite` uses for the wheel's own
flash-backed writes). The resync rides *inside* the parked action so it can
never be reordered ahead of the write it commits. The connect-time apply
(`AzomPlugin.ApplyMBoosterToHardware`) fires immediately and is not parked.
**Update (bug bundle 5VR5AQ8Y):** an isolated real Pit House capture of
Max Threshold alone (`max-threshold-4-41-105-153-200.pcapng`) shows zero
curve7 traffic — Pit House itself never sent the 462 frames the KY3HK4QP
number implied were needed. The resync is no longer sent for Max
Threshold (nor for Deadzone/Max Force — see below); this quiet-window
parking still applies to whichever calibrations still carry it.

## Sim Input Mapping

Three hardware calibrations on the pedal's own unit (`MotorDeviceForRole` —
see [Chain topology](#chain-topology--connectivity-diagnostics)), all
applied by the unit itself: the HID position is already the value the game
sees, and AZOM uses it as reported.

- **Sensor Output Ratio** (`SensorOutputRatioPct`, 0–100%) — blends the
  angle sensor (0%) against the load cell (100%). Wire command
  `mbooster-brake-angle-ratio` (cmdId `26`, 4-byte float), the same command
  the wheelbase's own Brake-tab "Sensor Ratio" slider drives via
  `pedals-brake-angle-ratio`.
- **Max Threshold** (`MaxThresholdKg`, 0–200 kg) — the load-cell force at
  which output reaches 100%. Wire command `mbooster-brake-threshold` (cmdId
  `0xB3`), a 4-byte **big-endian uint, not a float**:
  `raw = round(kg * 65536 / 200)`. Verified on two capture points (4 kg →
  1311 exactly; an unlabeled capture decoding to ~126 kg against an
  independently-reported real Pit House setting of ~125 kg). See
  `MozaMBoosterProtocol.EncodeThresholdKg`/`DecodeThresholdKg`.
  **The unit applies it** (confirmed on hardware, 2026-11-27): it picks
  where on the load cell's 0–200 kg reading 100% travel lands. It is
  independent of Max Force, which only bounds the Pedal Feel graph — a
  Threshold below Max Force is fully supported, and nothing stops a Pedal
  Feel curve asking for more force than Threshold. With a Sensor Output
  Ratio blend, Threshold scales only the load cell's share.
  **Retracted**: an earlier revision claimed the unit ignored this write
  and hit 100% at Max Force, and AZOM rescaled its HID reading by
  `MaxForceKg / ThresholdKg` on top — applying Threshold twice. That
  rescale is gone.
- **Output curve** (`HardwareCurveY` + `Min`/`Max`) — **device calibration,
  the same registers Pit House drives** (moza-simulator `mbooster` bridge
  with Pit House 1.4.1.13, 2026-10-10, every point dragged through its
  range):

  | Pit House curve point | Drag | Wire (group 36, role prefix) |
  |---|---|---|
  | start | X only — Y is fixed at 0 | `<role>-min` (2-byte int, %) |
  | 1–4 | Y only — X is never stored | `<role>-y1..y4` (float, 0–100) |
  | end | X and Y | `<role>-max`, `<role>-y5` (a diagonal drag sends both in one burst) |

  The four middle points stay **evenly spaced between start and end**
  ("squish" visually as the ends move): with range `min..max` they sit at
  `min + k·(max−min)/5`, `y5` at `max`. Output is 0 below `min` and
  plateaus at `y5` past `max`. With the default 0–100 range that is the
  fixed 20/40/60/80/100% the older notes describe. Pit House stopped the
  start at 90 against an end at 100, and the end at 10 against a start at
  0 (`MBoosterUiConstants.OutputCurveMinRangePct`). Its Linear preset is
  `y1..y4` = 20/40/60/80 in one burst, range untouched. AZOM's presets are
  the CRP pedals' (`UiHelpers.CurvePresets`); NPN9FR6W's unit
  read back exactly their Exponential shape (6/14/28/54/100).

  So "no output until 20% pedal" is `<role>-min` = 20 — a device setting,
  not a curve shape. AZOM's graph shades those two deadzones — left of the
  start, right of the end — each labelled with its width in %, and draws no
  line from 0,0 to the start (`MozaCurveEditor.UpdateRangeDeadzones`).

  **Automatic deadzone** (`AutoDeadzone`, AZOM-only, load-cell owners):
  while on, the UI sets the start to where the output leaves 0 as the pedal
  leaves the Pedal Feel Deadzone, and locks that point
  (`MozaCurveEditor.LockFirstNodeX`). Through the deadzone the pedal hasn't
  moved, so the angle sensor reads 0 and only the load cell's share of the
  blend rises: `start = ratio × Deadzone / Max Threshold`, capped at 100%
  and at the end minus `OutputCurveMinRangePct`, rounded to a whole % — angle
  only needs no offset (`MBoosterCurveMath.AutoDeadzoneStartPct`). It's
  recomputed from the sliders on each user edit of Deadzone, Sensor Output
  Ratio, Max Threshold or Automatic bite point, and stored and written as
  `Min` like a drag, so the apply path is unchanged. AZOM's editor is the same model
  (`MozaCurveEditor.EndpointRangeMode`: start X = Min, Y pinned at 0; end
  X = Max; middle points derived), stored in the fields the Pedals tab
  uses for a passive pedal, and written by the connect/profile apply and
  the UI. Curve and range are **one setting per profile**. The apply
  writes only the parts a profile stores, so a profile storing part of it
  ran the rest from whichever profile was applied before (bug report
  3RJGVGT5: one profile's 18–96 brake range stayed on the unit through
  switches to profiles that stored only a curve). So the parts are
  stored together (`MBoosterCurveMath.PinOutputMapping`: each part the
  profile's own, else the unit's read-back, else Linear 0–100):
  - by a UI edit to any part, from the values the editor shows;
  - by every apply, before it writes, for each profile's pedal holding a
    partial mapping, once the unit has reported all seven registers
    (`HardwareApplier.PinPartialOutputMappings`). Unset parts are not
    filled with 0/100: passive CRP2 pedals behind an mBooster read back
    ranges like 10–95 and 5–95 (3RJGVGT5, NPN9FR6W) that profiles storing
    only `Min` never held.

  A profile storing none of it leaves the unit alone. Pit House's connect
  push (moza-simulator, 2026-10-11, two runs) writes `<role>-max` before
  `<role>-min`, then `y1..y4` and the sensor ratio; the apply uses the same
  max-then-min order. Every config write to a unit — apply and UI alike,
  any role (`MBoosterDeviceController.SendIntWrite`/`SendFloatWrite`) —
  is skipped when the unit already reports that value by read-back or
  write echo: the per-role output registers, the sensor ratio, Max
  Threshold, the Pedal Feel registers (travel, end stops, friction,
  damping, deadzone / curve / max force) and the sleep timeout. Float
  registers (`y1..y5`, the sensor ratio) are compared against the
  unrounded float the unit reported, within 0.01; the rest against the
  integer value. A Segmented Damping frame (no named read-back) is skipped when identical
  to the last one sent since connect. So the launch, base-detect and
  wheel-detect applies (three in the first ~5 s) write each value once,
  and an unchanged profile switch writes nothing. A dropped write leaves
  the old value cached and is retried; the cache is cleared on
  disconnect. Each of these is a flash parameter write on the unit
  (firmware `param_manage.c ... Written`, AA3FY2YZ).
  The live input marker is hidden on this curve: it runs on the
  device, and AZOM has no reading of its input to place.

  **History.** From bug bundle 5VR5AQ8Y until bug report NPN9FR6W this
  curve was host-side only (`CurveY`/`CurveX`, 6 nodes at draggable X,
  evaluated in `OnHidAxisUpdate` by `EvaluateCurveArbitraryX`). It never
  reached the device or the game — only AZOM's `MozaData` positions — and
  on a routed lane (positions mirrored in from the base) it was not even
  applied there: NPN9FR6W's brake curve held output at 0 to 18% and the
  pedal still read 15% at 15%. `AzomPlugin.MigrateMBoosterOutputCurveToDevice`
  (one-shot, `MBoosterOutputCurveMovedToDevice`) moves every saved curve
  onto the device model (`MBoosterCurveMath.MigrateLegacyOutputCurve`):
  the host curve shaped the device's already range-mapped output, so a
  leading run of nodes at 0 becomes `Min`, the last node's X becomes
  `Max`, and `y1..y5` are the composed output at the five points (an
  unset `Min`/`Max` is taken as 0/100). A pedal that already had
  `HardwareCurveY` keeps it. The older 5→6-node and `100/7` curve
  migrations still run first.

Every calibration here uses the shared `-1`/`null` "not yet set / no
override" sentinel, so a fresh profile never overwrites what is already
on the device; the editor then shows the unit's own read-back. Pedal Feel
does the same (`SeedMBoosterPedalFeelRegisters`) for Travel, End Stop,
Friction, plain Damping (`0xAD`) and Deadzone, re-checked every tab tick
since the read-backs can land after the seed. It reads the cache of the
unit the selected pedal writes to, and only when that pedal owns the
singleton registers. Max Force, the feel-curve nodes and Segmented Damping
(`0xB7`) are not in the read set, so they still show defaults. The singleton
set and status block are read from every unit the roles map to
(`ReadUnitRegisters`), so a chained unit seeds from its own read-back.

## Pedal Feel

### Virtual Damping — cmdId `0xAD`, press/release selectors

A **separate register set** from Segmented Damping's per-segment fields
(`0xB7`), not a duplicate of them: the firmware log prints
`pedal_active_cmd.c:427 virtual_damping_press` / `:442
virtual_damping_release` for these and
`:770 virtual_damping_press1` … `:791 virtual_damping_release3` for `0xB7`'s,
out of the *same* Pit House write burst.

Same "fixed `0x00` + selector" shape as End Stop (`0xB2`) and Natural
Friction (`0xAE`) — selector `0x00` = press, `0x01` = release, arriving as the
firmware's `param_uint_high` — with a 2-byte value on the usual
`raw = round(pct × 65535 / 100)` scale:

```text
7e 05 24 12 ad 00 00 66 66 3f    press   0x6666 → virtual_damping_press 4.80000
7e 05 24 12 ad 00 01 40 00 b4    release 0x4000 → virtual_damping_release 2.50003
```

Those two decodes give the **physical full scales: 12.0 press, 10.0
release** (40 % of 12 = 4.8; 25 % of 10 = 2.5). Units unstated by the
firmware.

The two selectors are independent values, unlike Natural Friction's pair
which always carries the same number.

Pit House 1.4.1.13 has no control for `0xAD` (moza-simulator, 2026-10-17). It
writes a fixed default per role — Throttle 2/2, Brake 40/25, Clutch 13/4 —
on connect and on every role change, and reads both selectors back every
cycle. Segment edits send only `0xB7`; turning Segmented Damping off sends
an all-zero `0xB7`. On launch it sends the saved `0xB7`, then the `0xAD`
default, then `0xB7` again.

User testing found the two are **latest-wins**: whichever of `0xAD` / `0xB7`
was written last is the damping the pedal applies. So AZOM picks one by the
Segmented Damping toggle (`SegmentedDamping.DampingEnabled`):

- **On** — the plots show and only `0xB7` is written; the plain sliders are
  hidden and their saved values are not applied.
- **Off** — the plain sliders show. `0xB7` goes out all-zero, then `0xAD`
  (`DampingPressPct`/`DampingReleasePct`, an unset one taken from the unit's
  read-back) after it.

`MBoosterDeviceController` tracks which of the two went out last per unit
and forces the other through its skip-if-unchanged check when it has to
become the latest (`SendSegmentedDampingIfChanged` / `SendPlainDamping`).

### `0xB2` is `softlimit_hardness`, and the value is a 0–1 fraction

The firmware names End Stop's two selectors
`pedal_active_cmd.c:476 softlimit_hardness_release` (selector `0x00`) and
`:482 softlimit_hardness_press` (selector `0x01`), and decodes `0x4CCD` as
`0.30000` — i.e. `raw / 65535` is a plain 0–1 fraction, so the plugin's
percentage reading is right. (`tools/mbooster-config-writes` used to print
this `× 10` as "3.00/10"; fixed.)

### `0xB7` field order and scales, independently confirmed

The firmware echoes the whole `0xB7` write field by field, and the order
matches what the 11-capture cross-check already established. Wire
`3333 b333 3333 b333 | 6666 4000 6666 4000 6666 4000` logged as:

```text
damping_press_point1 0.20000    damping_press_point2 0.70000
damping_release_point1 0.20000  damping_release_point2 0.70000
virtual_damping_press1 4.80000  virtual_damping_release1 2.50003
virtual_damping_press2 4.80000  virtual_damping_release2 2.50003
virtual_damping_press3 4.80000  virtual_damping_release3 2.50003
```

So: the four dividers are 0–1 fractions of pedal travel, and the six segment
values share `0xAD`'s per-direction full scales (12.0 press / 10.0 release).
The plugin's `pct × 65535 / 100` encoding is correct as-is.

A card to the left of Sim Input Mapping holds `InputCurveY` on
`MBoosterDeviceSettings` — 6 nodes.
**FURTHER REVISED**: each node is also draggable horizontally via
`InputCurveX` — see [Node X position](#pedal-feel-node-x-position) below;
the "Y-only (no X-dragging)" claim that used to be here was wrong.
**REVISED, bug bundle 5VR5AQ8Y**: this is now confirmed **real hardware
calibration**, not host-side shaping. It directly populates the 6
interpolated selectors already reverse-engineered for Deadzone/Max Force
(`mbooster-brake-feelcurve-1..6`, cmdId `0xAB` selectors `0x08`-`0x0D` —
see [Deadzone / Max Force](#deadzone--max-force--revised-real-hardware-calibration-not-host-side-bug-bundle-5vr5aq8y)
below) — Deadzone (`0x07`) and Max Force (`0x0E`) stay their own separate
anchor sliders, untouched by the curve. Each node's UI value is a
percentage (0-100%) of the Deadzone→Max Force span; the wire value per
node is `kg = deadzoneKg + (nodePct/100) × (maxForceKg − deadzoneKg)`,
encoded via the same `MozaMBoosterProtocol.EncodeThresholdKg` every kg
field in this family uses. See `MBoosterCurveMath.ComputeFeelCurve`
and `MBoosterDeviceController.PushFeelCurveResync`.

Since the device now shapes this curve's effect into the raw HID axis
itself, the OLD host-side application (`MozaMBoosterRegistry
.EvaluateInputCurve`, applied to the raw HID position before it became
`c.LastHidPosition`/game telemetry) has been **removed** — keeping it
would have double-applied the curve on top of what the hardware already
did, the same class of bug the original Deadzone/Max Force host-side
implementation had. `CurveY` (Sim Input Mapping, above) is unaffected —
it's a completely separate, still-host-side remap that runs where
`EvaluateInputCurve` used to.

**Superseded by the two subsections below** (kept for the reasoning
trail): the breakpoints are `k/7`, not these, and X is on a fixed 0-200kg
scale, not the Deadzone→Max Force span. The curve's default (un-dragged) X
breakpoints — `{8.049, 19.495, 44.245,
72.433, 90.040, 97.910}%` of the Deadzone→Max Force span — are the SAME
constants documented under Deadzone/Max Force below
(`MBoosterCurveMath.FeelCurveFractions`), now reframed twice over: they
were originally measured as a fixed interpolation *formula*, then
recognized as Pit House's own un-dragged default SHAPE (Y=X trivially
holds for any untouched curve regardless of the real breakpoint spacing),
and — see [Node X position](#pedal-feel-node-x-position) immediately below —
now confirmed to be draggable on the wire too, not just visually. `null`
(the default, on either `InputCurveY` or `InputCurveX`) means "use this
Linear default" — existing profiles are unaffected until a user opens this
section. Same passive-pedal protection as Deadzone/Max Force
(`MBoosterDeadzoneMaxForcePanel` in `SettingsControl.xaml`) — this is a
brake-named singleton `0xAB` write with no per-pedal selector, so editing
it from a passive pedal's page would overwrite the active pedal's
registers instead.

### Graph shape — 8 points, 6 of them draggable

Pit House draws this curve as **8 points**, one per Y selector in the
`0x07`-`0x0E` family, and only the middle 6 can be dragged:

| Graph point | Selector | Draggable |
|---|---|---|
| `(0,0)` — start | `0x07` Deadzone | no — set by the Deadzone slider |
| 6 interior nodes | `0x08`-`0x0D` | yes, both axes (`InputCurveY`/`InputCurveX`) |
| last point, X=100 — terminates the line | `0x0E` | vertically only (`InputCurveEndY`) — X is pinned at full-scale input |

So "evenly spaced" for the interior nodes means **sevenths** — 7 equal
gaps across the 8 points — which is exactly the `k/7` spacing the sweep
captures below independently confirmed on the wire, and what the four
curve presets (`SettingsControl.MBoosterInputCurvePresets`) are sampled
at. Source for the layout and the drag affordances is the user's own
reading of Pit House's UI, not a capture; the selector mapping beside it
is capture-confirmed.

**The Max Force slider is the top of the graph, not the last point**
(user's reading of Pit House, 2026-11-24): it sets the force at 100% of
the Deadzone→Max Force span and rescales every point, the last one
included. Dragging the last point moves only that point and can put it
below the nodes; it never moves the slider. AZOM stores it as
`InputCurveEndY`, a percentage of the span like `InputCurveY` (unset =
100%), and writes `0x0E` as `deadzone + endPct/100 × (maxForce − deadzone)`
(`MBoosterCurveMath.ComputeFeelCurveEndY`). At the default 100% that is
Max Force itself, which is all the captures below cover — that `0x0E`
carries the lowered point is **inferred** from the graph having one point
per selector and from PitHouse presets keeping `forces_curve[6]`
separately from `forcelimit_max`, not captured.

AZOM plots this curve in absolute kg, `YMax` = Max Force (or Deadzone, if
higher) exactly (`SettingsControl.UpdateMBoosterFeelAxis`, rerun by both
sliders): moving Max Force changes the axis labels and the kg in the
points, not where the points sit (with Deadzone 0; a Deadzone above 0
lifts the start, so the points shift slightly). Labels can be fractional
kg. Tried and dropped: × 1.25 headroom rounded up to
4 × {1,2,5,10,20,25,50} jumped the whole curve each time Max Force crossed
a step (6.4, 16, 32, 64, 80 kg); a fixed axis at the Max Force ceiling
(200kg active / 20kg spring) moved the curve with the slider but squashed
a light setting low on the plot (bug report 6SWSMJX0). The start
point sits at `DeadzoneKg`; every other point is stored as a percentage
of the span and converted for display and drag only
(`MozaCurveEditor.SpanLow`/`SpanHigh`, both one-way from their sliders,
plus `EndY` for the last point). Those percentages are kept to two
decimals (`MBoosterUiConstants.PedalFeelYDecimals`): whole percents are
2kg steps on a 200kg span, so Shift's 5kg snap landed on 136/144 instead
of 135/145.

A consequence, and it matches the wire exactly: dragging Max Force down
rescales every point's kg while its stored percentage stays put, which is
precisely the `(value − deadzone) / (maxForce − deadzone)` invariance the
four sweep captures measured. Deadzone likewise lifts where the curve
starts — neither slider had any visible effect on the old span-normalized
plot.

AZOM draws the two end points via `MozaCurveEditor.ShowAnchorPoints`
(dimmed node circles on the `AnchorAtOrigin`/`AnchorAtTopRight` ends, the
last one grabbable when `AnchorEndDraggableInY` is set), and keeps a
1-unit X gap between the last draggable node and the last point — the
same gap every other neighbouring node pair keeps.

Point Y is **not** ordered: each interior node and the last point take
any 0–100% of the span regardless of their neighbours, so non-monotonic
("A"-shaped) curves are valid — the pedal handles them (user report,
2026-11-24). Only X is kept in order. The PitHouse preset importer keeps
`forces_curve` values as-is for the same reason.

### Automatic bite point — the curve drawn from the calibrated bite point

Plugin-side only: it writes the same `0xAB` family as a hand-drawn curve,
through `PushFeelCurveResync`. Shown for an active pedal with the Clutch role
(`MBoosterAutoBitePanel`); stored per pedal as `AutoBiteFeel` (null = never
set). Pit House has no equivalent.

**Modes** (`MBoosterAutoBiteMode`): Off, On, Manual, stored as `Enabled` +
`Manual`, so a profile from before Manual reads as On. On peaks at the
calibrated bite point, placed as below. Manual peaks at `ManualBitePct`, a
travel position set on the graph: no calibration, source or mapping is
involved in its curve. Picked the first time, it starts where On's peak is,
else at 50 %.

**Shape** (`MBoosterAutoBiteCurve`, Y in % of the Deadzone→Max Force span):
a ramp from the Deadzone start point up to *Before* at `bite − Width`, 100 %
(Max Force, so the slider sets the peak height) at the bite point, *After*
at `bite + Width`, then a straight line to *End* at the last point (100 %
travel). Defaults: Width ±8 % of travel, Before 50 %, After 40 %, End
100 % (the force at the floor sets how fast the pedal returns; user,
2026-12-23). Three nodes take `bite − Width`,
`bite`, `bite + Width` (clamped to 1..99 so the editor's 1-unit gaps to
the end points hold; the bite point is held to 5..95, as is every
measured, Manual or set one). The other three
split between the two sides in proportion to each side's length, evenly
spaced, X whole. Bite 35 → X `14 27 35 43 62 81`, Y `25.93 50 100 40 60 80`,
last point 100. The peak is a node, so it lands at the bite point whether the
unit interpolates between nodes linearly or by spline (which it does is
not known).

**Units.** The calibration (`MBoosterClutchBitePointCalibrations`) is in the
clutch source's units; the curve's X is the pedal's travel **before** the
unit's Sim Input Mapping (user, 2026-12-19: a game with its bite at 95 %
output gets it lower in travel by reshaping the mapping, and the peak has
to follow). The source
(`AzomPlugin.BitePointSource`) is the *mBooster pedal* while the plugin tab
drives the vibrations and a connected, motorized pedal holds the Clutch role
(the tab has no picker); otherwise it is the ShakeIt
editor's pick (`MBoosterBitePointSource`). AZOM places the bite point in two
steps.

First in the pedal's output — its HID reading (`AxisPedalPosition`), what
the game sees (`AzomPlugin.ClutchBiteOutputPct`):

- *mBooster pedal* source: the bite point is already in that reading.
- *Game / Formula / HID axis*: `MBoosterBitePointPedalMap`, one per game key
  (`MBoosterBitePointPedalMaps`, no vehicle keys — input processing is per
  game): source % (101 bins) → pedal output, learned on the data thread
  while the game runs, unpaused, whenever both positions stay within 2 %
  over 0.2 s (10 %/s, so telemetry lag costs well under 1 %). Each steady
  sample moves its bin 10 % toward the reading. A lookup takes the bite
  point's own bin, else interpolates between the nearest seen bins on both
  sides within 5 %; otherwise there is no bite point. One slow
  press of the clutch fills it; launches add samples around the bite point.
  Recording the pedal at the fitted bite moment instead would carry the
  game's speed-telemetry lag × release rate (the detector's own fit is
  self-consistent in the game's units, the HID reading is ahead of it).
  The map stays in output, so editing the mapping doesn't stale it; the
  lookup isn't rounded, since a flat stretch of the mapping turns a
  fraction of output into whole percents of travel.

Then in travel (`AzomPlugin.ClutchBiteTravelPct`): where the pedal's Sim
Input Mapping — Min, Max and y1..y5 as `ResolveOutputMapping` gives them
(the profile's, else the unit's read-back, else Linear 0–100) — first
reaches that output, on the curve its graph draws
(`MBoosterCurveMath.OutputMappingTravelAt`): 0 up to Min, the five
points evenly spaced on to Max, Catmull-Rom through them with (0,0) as the
first tangent helper, flat after Max. A mapping that never reaches the
output leaves the stored curve. Whether the unit interpolates its mapping
the way the graph draws it is **unverified**; at a node, and anywhere on a
linear mapping, the two agree. The *Bite point* readout beside the toggle
shows this travel value.

The graph's live dot goes back through the same mapping (see
[Live position indicator](#live-position-indicator-on-the-curves)), so with
the clutch held at the bite point it sits on the peak.

**Writes.** `AzomPlugin.ResolveMBoosterFeelCurve` picks the automatic curve
when it applies (On or Manual, active Clutch, bite point known in travel), else the
stored `InputCurveY/X/EndY`, which are never overwritten. Every feel push
goes through it: the UI's coalesced push, the Travel push, the connect and
profile apply, and the data thread. The data thread checks every 250 ms and
pushes when the resolved curve differs from the last one sent to that unit
(`IsFeelCurvePushed`) — game, vehicle, calibration, source or mapping
changes — only while the clutch's HID reading is under 5 %, from the first such
tick, and not while a UI push is still coalescing (that one resolves the same
curve). A Sim Input Mapping edit in
the UI (drag, preset, Automatic deadzone) redraws and pushes it at once. With
no bite point it puts the stored curve back,
and writes defaults only over a curve already sent this connection, never
over the unit's own values (`MBoosterFeelPushGuard`). Turning the option off
pushes the stored curve from the UI under the same rule.

**Calibration.** An active mBooster clutch is measured only while calibration is
switched on (`AzomPlugin.ClutchCalibrationOn`: the Calibrate button or the
`ClutchBitePointCalibrate*` actions; not saved): a launch over a force peak
measures the peak. While it is on, `ResolveMBoosterFeelCurve` gives the Linear
curve over the stored Deadzone and Max Force, whatever the profile holds, and
segment effects are silent. The data thread sends it, and the pedal's own curve
once calibration ends, at once wherever the clutch is; launches count only
once it has been sent. Other clutches calibrate all the time.

**Sensor Output Ratio** is held at angle only (0) while it applies
(`EffectiveSensorRatioPct`; set and written when it's turned on, the slider
locked): with load cell in the blend, output would dip after the force peak,
and the bite point placed by that output would move with the curve it drives.
Angle only also makes the output a function of travel alone, which is what
lets the mapping be inverted.

**Graph.** While the template is shown, the editor's `DragOwner`
(`ICurveDragOwner`, `UI/Devices/MBooster/MBoosterSettingsPanel.AutoBite.cs`) takes its drags,
by the point the drag started on (the nodes renumber as the peak or Width
moves): the node below the peak sets Width from its distance to the peak
(within the 1..99 the end gaps leave) and Before from its height, the node
above Width and After, the last point End, and on Manual the peak the bite
point (X only; it stays at 100 %). Nothing else sets these. The other three nodes
are held and dimmed, as is the whole stored curve while On has no bite point.

**Clutch effects on Manual.** ShakeIt's Clutch Bite Point and Clutch Engine Vibration trigger at Manual's bite point
instead of their own Calibrated/Manual pick
(`MBoosterBitePointTrigger.BitePoint01`); their Trigger Input Level shows it,
read-only. That takes it into the clutch source's units
(`AzomPlugin.ClutchBiteManualPct`, data thread): its travel through the Sim
Input Mapping (`OutputMappingOutputAt`, the inverse of
`OutputMappingTravelAt`) is the pedal's output, what the *mBooster pedal*
source reads; any other source goes back through the game's
`MBoosterBitePointPedalMap` (`TryUnmap`: the first crossing between
neighbouring seen bins that `TryMap` would interpolate across). Until the map
covers it, the effects keep their own pick.

### Segment effects — a clutch on the Pedal Feel graph

Plugin-side only: vibrations set on stretches of the Pedal Feel graph and played
as Engine-slot frames (effect id 4), like every effect without a verified id of
its own. The curve gives the pedal's static force; these give what moves on top
of it. Clutch role, active pedal, whichever source drives the other vibrations
(plugin tab or ShakeIt). Pit House has no equivalent.

#### How a clutch works, and what reaches the foot

*This describes a typical dry single-plate, diaphragm-spring car clutch. It is
general mechanics, not a measurement of a car or of the mBooster.*

**Parts.** The flywheel turns with the engine. The clutch disc sits between it
and the pressure plate, splined to the gearbox input shaft, with friction
facings on both sides, a wavy cushion spring between the facings, and torsion
springs in its hub. A diaphragm spring in the cover clamps the pressure plate
onto the disc. The pedal pushes a release bearing, by cable or hydraulics,
against the diaphragm's fingers, which pivots the spring and lifts the plate.
Pedal released = clamped, engine and gearbox locked together; pedal pressed =
free. The most torque the clutch can carry is clamp force × friction × facing
radius × 2 faces. It slips whenever the engine asks for more, or while the two
sides turn at different speeds.

**Pressing (disengaging):**

1. *Free play.* The first few percent only take up slack against the return
   spring. Light, and nothing vibrates.
2. *Loading the diaphragm.* The bearing meets the turning fingers and force
   climbs steeply. The clamp starts to fall, but still carries more than the
   engine makes, so nothing slips. A faint engine-speed vibration arrives
   through the bearing.
3. *Break-away, the bite point.* The clamp falls below the engine's torque and
   the facings begin to slip. The lock that joined engine and car opens: the
   firing pulses, until now carried into the car's mass, work against a rubbing
   joint and come back through plate, fingers and bearing. The engine is felt
   coming alive under the foot, with a dry rasp from the facings. The cushion
   spring lets go gradually, so this builds over a few percent of travel.
4. *Over the hump.* A diaphragm spring is non-linear: past its peak it takes
   less force to push further. The pedal gives way just as the disc comes free,
   and the rasp fades with the last contact.
5. *Clear.* The plate is off the disc; on to the stop there is spring force and
   bearing hum only.

**Releasing (engaging)** is not the same path backwards:

1. *Spring return.* The diaphragm pushes the foot back. Friction in the linkage
   and the fingers now works against the spring instead of with it, so the
   returning force is lower than the pressing force at the same travel
   (hysteresis).
2. *First touch.* The facings meet the flywheel at the full speed difference.
   Engine-speed vibration appears, light at first.
3. *The grab.* Each percent of travel clamps harder. The disc drags the
   gearbox, and the car, up to speed, and the engine is pulled down: its note
   drops, and the vibration drops with it. This is the strongest moment, and it
   is stronger the more torque the engine makes.
4. *Judder.* Dry facings grip better the slower they slip, so they stick, wind
   up the driveline, break loose and stick again — roughly 5–20 Hz, set by the
   driveline's torsional stiffness. The torque builds slowly and lets go
   suddenly. Hot, worn or oily facings do it more.
5. *Lock-up.* The speeds match and slip ends. Rasp and judder stop, and the
   pedal goes light through the last of its travel.

Held at the bite (creeping, a hill start) the slip, and so the vibration, goes
on without any pedal movement. In neutral the disc has nothing to pull but the
gearbox shaft, so there is hardly any grab. With the engine off nothing turns
and there is no vibration at all.

#### Model

| What happens | Property | Strength / signal |
|---|---|---|
| Clamp crossing the engine's torque near the bite | Build-up | `1 − b + b · smoothstep(near)` |
| Firing pulses through the slipping joint | Frequency: Engine RPM × RPM fraction | tone, live RPM, so the drag-down is heard in it |
| Stick-slip | Judder rate, Judder | grip rises over ¾ of a cycle, lets go in ¼; depth `j` |
| Uneven facings | Roughness | ~22 keyframes/s noise takes up to `r` off |
| Slip at a held pedal | Strength when still | `h + (1 − h) · moving` |
| Torque through the clutch | Throttle influence (`EngineLoadPct`) | `1 − l + l · torque`; torque = 0 in neutral, else `0.5 + 0.5 · throttle` |

They multiply with Intensity and the 0.10 amplitude ceiling of the other
effects. `near` is 1 at the segment's nearest travel to the bite point and 0 at
its farthest, so a segment before the bite rises toward its end and one after it
toward its start. With no bite point known, the end the pedal is moving to
stands in for it.

**Press** and **Release** are the same model with different defaults, set
separately on every segment. Each plays only on its own stroke:

| | Intensity | Build-up | Judder | Roughness | Still | Load |
|---|---|---|---|---|---|---|
| Press | 60 | 70 | 10 Hz, 30 % | 35 | 60 | 50 |
| Release | 80 | 85 | 8 Hz, 60 % | 15 | 100 | 70 |

The defaults are chosen from the description above, not tuned on hardware.

**Limits.** The hysteresis between the two directions is not modelled here: the
feel curve is a stored register family and isn't rewritten per stroke. Segmented
Damping has separate press and release values for that. Frames go out at 50 Hz,
so judder stops at 20 Hz.

#### Segments

`MBoosterSegmentFeel`. The stored curve has seven, the lines between its eight
points. So does the automatic bite point curve, but its nodes renumber as the
peak or Width moves, so its lines are counted outward from the peak: Before→peak,
peak→After, then up to four on each side (five in all). Moving the peak can take
a line from one side to the other; an effect on the outermost line of the side
that lost one is kept but doesn't play until the line is back. The two sets are
stored side by side in `SegmentEffects`, and only the shown curve's play. A click in the plot that
grabs no point selects the segment above or below it (white); a click on the
selected one deselects it. The effect controls show only while one is selected,
and deselecting ends a running Test. None is selected at first, or once the curve
shown no longer has the selected line. A segment with an
effect on is drawn as a wave, the stronger one's where both are on: its height is
the Intensity, shaped along the segment by Build-up as in the model, and it
tightens with the frequency (2..100 Hz, by ratio; Engine RPM as at 3000 rpm). An
arrow at its right end means Press is on, at its left end Release
(`MozaCurveEditor.ShowLines`). The settings the graph doesn't show have a
`HelpTip`.

#### Playback

`MBoosterEffectWorker.UpdateSegmentRequest`, every 20 ms:

- Travel is the HID reading taken back through the Sim Input Mapping, as for the
  graph's [live dot](#live-position-indicator-on-the-curves).
- The direction turns only once the travel, smoothed over 30 ms, is 2 % back from
  its farthest point (`MBoosterPedalMotion`): the motor shakes the pedal it reads,
  and a lower threshold let a Release effect start on a press and keep itself
  going. A held pedal keeps the way it last moved, and one at rest (below 1 %)
  counts as pressing. In Test too.
- It plays for the stretch from the last reading to one tick ahead of the pedal,
  so a stab through a narrow segment is felt, for at least 60 ms.
- One frame fits per tick, so of several matching effects the strongest plays. A
  Gear Shift pulse from the plugin tab overrides it. With
  ShakeIt as the source it plays over the ShakeIt tone, which returns once the
  segment effect ends.
- It needs a running game and an engine above 100 rpm. Test needs neither: it
  uses idle RPM without an engine, and full torque.

**Calibration.** The bite point's status and reset sit under *Automatic bite
point* on the Pedal Feel card. The plugin tab has no bite point pulse of its own;
ShakeIt's Clutch Bite Point has one (`MBoosterBitePointTrigger`), with prediction
as a toggle, since it can drive other hardware.

### Pedal Feel default curve shape and node X domain — REVISED (mBooster "Deadzone slider does nothing" report)

**REVISED**: the `{8.049, 19.495, 44.245, 72.433, 90.040, 97.910}%` default
shape claimed above is **wrong**, and the node X domain claim ("percentage
of the Deadzone→Max Force span, same as Y") is wrong for X specifically.
A report that the Deadzone slider had no perceptible effect on
Throttle/Clutch mBoosters prompted four fresh isolated sweeps —
`clutch-0-8kg-deadzone-sweep.pcapng`, `clutch-4-20kg-maxforce-sweep.pcapng`,
`throttle-0-6kg-deadzone-sweep.pcapng`, `throttle-4-20kg-maxforce-sweep
.pcapng` — each holding the curve at its un-dragged default and sweeping
only Deadzone or only Max Force:

- **Y nodes** (`0x08`-`0x0D`): `(value − deadzone) / (maxForce − deadzone)`
  landed within ~0.005 of **`k/7` for k=1..6** (evenly-spaced sevenths) at
  every sweep point, on both roles — not the asymmetric constants above.
  Those constants were measured off a single Brake unit's un-dragged curve
  in the original `max-force-24-75-128-166-200.pcapng` /
  `deadzone-0-5-11-14.pcapng` captures and assumed to be the factory
  Linear default; that unit had almost certainly already picked up a
  non-default curve from earlier testing in the same session. The
  `(value − deadzone) / (maxForce − deadzone)` RELATIONSHIP for Y itself
  still holds exactly — only the specific fraction constants were wrong.
- **X nodes** (`0x01`-`0x06`): stayed **bit-for-bit identical** across an
  entire Deadzone sweep AND an entire Max Force sweep, on both roles —
  proving X is NOT relative to this pedal's own Deadzone-Max Force span at
  all, contrary to the claim above. The constant values landed within
  ~0.15kg of `k/7 × 200` — i.e. evenly-spaced sevenths of the fixed
  0-200kg full scale every other Pedal Feel field shares (the original
  node-drag captures that established X as real, `pedal-feel-node{2,5}-
  {x,y}-adjust.pcapng`, happened to be taken at the degenerate 0kg/200kg
  anchors, so they couldn't distinguish "relative to Deadzone-Max Force"
  from "relative to the fixed 0-200kg scale" — both formulas coincide when
  deadzone=0 and maxForce=200).

Net effect of the bug: on every Deadzone or Max Force edit, AZOM was
recomputing BOTH the Y nodes (with the wrong shape) AND the X nodes
(rescaled to the wrong, pedal-specific span instead of the fixed 0-200kg
one) and pushing all 8 values together — likely handing the firmware a
badly warped curve on each edit, which could easily read as "the Deadzone
slider doesn't do anything" rather than a visibly wrong curve. Fixed in
`MBoosterCurveMath.FeelCurveFractions` (now `k/7`) and by splitting the
single `ComputeFeelCurve` into `ComputeFeelCurveY` (deadzone-relative,
unchanged) and `ComputeFeelCurveX` (fixed 0-200kg scale, independent of
Deadzone/Max Force) — see `MBoosterDeviceController.PushFeelCurveResync`.
The customized (non-null `InputCurveX`) case now also uses the fixed
0-200kg scale for consistency; this hasn't been independently re-verified
against a customized-curve capture on a non-degenerate Deadzone/Max Force
pair, so treat that specific case as inferred rather than confirmed.

### Pedal Feel node X position

**REVISED**: each of the 6 Pedal Feel nodes is draggable on BOTH axes —
`InputCurveX` on `MBoosterDeviceSettings`/`MBoosterPedalSettings`, a real
hardware write exactly like `InputCurveY`, not just a UI convenience.
Reverse-engineered from four isolated single-node-drag Pit House captures,
`pedal-feel-node{2,5}-{x,y}-adjust.pcapng` (one node dragged on one axis
only, per capture): every drag — on EITHER axis — wrote TWO `0xAB`
selectors together, X first: the node's own `feelcurve-N` Y selector
(`0x08`-`0x0D`, already known) AND a second, distinct selector equal to
the node's own 1-based index (`0x01`-`0x06`), using the identical
kg-relative-to-Deadzone/Max-Force-span encoding as Y. Node 2's low
selector read back `0x02` = 19.29% (user-reported drag target ≈20%); node
5's read back `0x05` ≈ 60% (user-reported drag target ≈64% — the
imprecision here is attributed to eyeballing an on-screen drag rather
than a scale mismatch, since kg-scale and percent-of-span encodings are
numerically identical at the default 0kg/200kg anchors these captures
were taken at).

This selector range (`0x01`-`0x06`) is the SAME one an earlier, less
rigorous investigation spotted exactly once — alongside an unrelated
Travel Start write, not an isolated node drag — and removed as an
unconfirmed guess wired to the wrong curve entirely (see
[Removed: `y1..y5` and `curve7`](#removed-y1y5-and-curve7-historical)
below); these new isolated single-axis captures are the missing evidence
that investigation lacked, and settle it: it's Pedal Feel's own node X,
not a Sim Input Mapping mechanism and not a universal per-write resync.
New wire command names (`mbooster-brake-feelcurve-x-1..6`) were added
rather than reusing the old removed `mbooster-brake-curve7-N` names, to
avoid conflating with that disproven theory. Pushed by the SAME
`MBoosterDeviceController.PushFeelCurveResync` atomic burst as Deadzone/
Max Force/`InputCurveY` — never attached to any other calibration write,
learning from the earlier mechanism's "resync everything" mistake.

The same card also has a **Start/End of Travel (mm)** control —
`TravelStartMm`/`TravelEndMm` on `MBoosterDeviceSettings`. Unlike every
other control in this section, this one is a **real hardware
calibration write, not host-side shaping** — it was originally built
host-side (see git history), but the user confirmed this exact control
exists in Pit House itself, and two real Pit House USB captures
(isolating a drag of just the Start thumb to 10/20/30mm, then just the
End thumb to 40/30mm) turned up two previously-undocumented wire
commands: `mbooster-brake-travel-start` (cmdId `0x84`) and
`mbooster-brake-travel-end` (cmdId `0x85`), group 35 read / 36 write,
2-byte ints — same shape as the raw Min/Max calibration commands.
The value is the **ball-screw position** in mm, on a fixed 0–53.5 mm scale
over the 0–65535 range. 53.5 mm is Pit House's `stoke_length`, the full
screw stroke. It also equals 3.8 + 49.7, but that is a coincidence.

Pit House 1.4.2.7 encodes `raw = round(mm × 65535 / 53.5)`. All six of its
writes logged against moza-simulator on 2026-11-27 match this exactly:
3.8 → `0x122f`, 49.7 → `0xedd0`, 7.736186… → `0x2504`, 42.373033… → `0xcac1`,
21.390046… → `0x665a` and 25.690046… → `0x7aed`. AZOM's
`MozaMBoosterProtocol.EncodeTravelMm`/`DecodeTravelMm` use `× 65536`, which
is 1 raw unit (~0.0008 mm) high on four of those six. The original
4-point capture is consistent with both divisors: 10, 20 and 30 mm encode
the same way under each (30 mm is `0x8f8d`, the shared target), and only
40 mm differs (`0xbf66` vs `0xbf67`), which is the "within 1 raw unit"
match.

The Pit House UI never shows this number. It shows pedal-face arc mm; see
[Travel display: pedal-face arc mm](#travel-display-pedal-face-arc-mm-pit-house-1427).

This is a genuine dual-thumb range slider (`MozaControls.MozaRangeSlider`,
`UI/Controls/MozaRangeSlider.cs`) — no dual-thumb control existed
anywhere in this app before; every other "linked min/max" pair
(Handbrake, Throttle, Brake, Clutch, mBooster's own raw Min/Max
calibration) is two separate `Slider` controls with mutual clamping
via the shared `OnMinMaxSliderChanged` helper. The two thumbs
(`LowValue`/`HighValue`) hold screw mm, and their labels show arc mm (see
[AZOM's arc display](#azoms-arc-display)). They are bounded to `[3.8mm, 49.7mm]`
(`MBoosterUiConstants.TravelMinMm`/`TravelMaxMm`) and clamped against
each other so their gap never drops below 3.8mm (`TravelMinGapMm`). There
is no maximum gap: an earlier 32.1mm cap is contradicted by Pit House
itself, which sent start 4.0mm / end 48.8mm (moza-simulator bridge,
2026-09-29). Pit House's own rules depend on the pedal's firmware: on
1.2.8.0 or later the minimum gap is 4.3 mm, not 3.8 mm. The 32.1 mm cap is
its brake rule for firmware below 1.2.8.0. See
[Pit House's travel bounds](#pit-houses-travel-bounds-screw-mm).
`TravelStartMm`/`TravelEndMm` default
to `-1` (same "not yet set / no override" sentinel as
Direction/Min/Max/`MaxThresholdKg`) so a fresh profile never overwrites
whatever calibration is already on the device; the UI seeds the
slider's displayed position at `[3.8, 35.9]` (`TravelDefaultEndMm`)
when the sentinel is unset, without writing anything until the
user actually drags a thumb.

Right below it are two more real hardware writes: **End Stop Stiffness**
(`EndstopFrontStiffness`/`EndstopEndStiffness`, 1–10 each, labeled "Front
Limit Stiffness"/"End Limit Stiffness" — how hard the pedal feels when it
hits the start/end of its physical travel). Reverse-engineered from two
real Pit House USB captures, each sweeping one slider through all 10
values. Unlike every other mbooster command (one cmdId per field), these
two **share a single cmdId (`0xB2`)** with a fixed `0x00` byte and a
selector byte (`0x00` = front, `0x01` = end) ahead of the 2-byte value —
`mbooster-brake-endstop-front`/`-end` in the command database encode this
as a 3-byte `CommandId` (`{0xB2, 0x00, 0x00}`/`{0xB2, 0x00, 0x01}`), the
same "prefix bytes then payload" shape `main-set-spring-gain` already
uses elsewhere. Fixed 1–10 scale over 0–65535: `raw = round(value * 65535
/ 10)`. All 18 capture points (9 per slider, values 2–10) matched exactly
— including two points that landed on an exact `.5` tie and rounded up,
which is why `EncodeEndstopStiffness` explicitly uses
`MidpointRounding.AwayFromZero` instead of the C# default (round-to-even)
that every other `Encode*` helper here implicitly relies on. Same `-1`
sentinel convention as `TravelStartMm`/`TravelEndMm`.

**Natural Friction** (`NaturalFrictionPct`, 0–100%, labeled "Natural
Friction" — simulates a frictional force independent of game output) is
another genuine hardware write, reverse-engineered from two real Pit
House USB captures: one toggling the setting off/on, and one dragging the
slider through 0/25/50/75/100%. Same "prefix bytes + selector" shape as
End Stop Stiffness above — ONE cmdId (`0xAE`) with a fixed `0x00` byte and
a selector byte (`0x00`/`0x01`) before the 2-byte value
(`mbooster-brake-friction-0`/`-1` in the command database) — but unlike
Endstop's independent front/end values, every capture write sent **both**
selectors with the identical value in the same burst, so the UI always
writes them together rather than exposing two sliders. Fixed 0–100% scale
over 0–65535: `raw = round(pct * 65535 / 100)` — the 0/25/50/75/100%
sweep matched exactly (`0x0000`/`0x4000`/`0x8000`/`0xbfff`/`0xffff`). The
toggle capture cross-checks this: the mBooster's own firmware debug log
(carried in the response stream as ASCII, `param_manage.c` write-confirm
lines) echoed the disabled write as `Table 2, Param 32 Written: 0
0.00000` and the enabled write (slider left at 100%) as `Param 32
Written: 1073741824` (`2^30`, i.e. fixed-point `1.0`) — confirming there
is **no separate wire enable bit**; Pit House's toggle just writes raw 0
when off and restores the last slider value when on. See
`MozaMBoosterProtocol.EncodeFrictionPct`/`DecodeFrictionPct`. Same `-1`
"not yet set / no override" sentinel convention as
`EndstopFrontStiffness`/`EndstopEndStiffness`.

AZOM's own UI (`MBoosterNaturalFrictionEnable`,
`NaturalFrictionEnabled` on both `MBoosterDeviceSettings` and
`MBoosterPedalSettings`, default `true`) reproduces that exact behavior
rather than inventing a new wire concept: switching it off pushes raw 0
immediately (`MBoosterNaturalFrictionEnable_Changed`) without touching
the stored `NaturalFrictionPct`, and disables the slider so a drag can't
implicitly re-enable it; switching back on restores whatever the slider
currently shows. `AzomPlugin.ApplyMBoosterToHardware` mirrors the same
zero-forcing on connect so a profile saved with friction switched off
reconnects silent rather than restoring its last on-wire value.

**Segmented Damping** (labeled "SEGMENTED DAMPING" with its own card, two
plots — "When Pressed" and "When Released") is Pit House's "simulate a
damping force independent of in-game output, dividing pedal travel into
multiple segments with adjustable range and its own natural damping": an
X/Y plot (`MozaControls.MozaSegmentedBarEditor`, a new control — no
bar-chart control existed anywhere in this app before) where the X axis
is 0-100% pedal travel and the Y axis is 0-100% damping. Two draggable
vertical dividers split the plot into 3 segments, each with its own
independently draggable damping bar. Reverse-engineered from 11 real
Pit House USB captures — 6 for "When Pressed" (2 isolating one divider
drag each, 3 isolating one segment's Y-drag each, 1 toggling the feature
off/on) and 5 for "When Released" (2 divider, 3 segment) — cross-checked
against each other to decode the wire shape (see below).

All 6 "When Pressed" captures write the **same single command** — cmdId
`0xB7`, group 36 (write, same `GroupMotorWrite` group the vibration
effects use)/35 (read, unused by any capture — this command isn't part
of `RequestCalibrationReads`' fixed read-burst list) — with a **fixed
21-byte payload**: the cmd byte followed by 10 big-endian `u16` fields,
each `raw = round(pct * 65535 / 100)` (`MozaMBoosterProtocol
.EncodeSegmentedDampingPct`). Cross-checking
the "When Pressed" captures against the "When Released" ones (which
exist on disk as `pedal-feel-damping-released-*.pcapng`) revealed the
full field order — critically, **every write resends all 10 fields**,
including ones unrelated to whatever the user was actually dragging in
that particular capture, proving this is always a whole-feature
snapshot, never a partial update:

```text
cmd=0xB7  Div1Pressed  Div2Pressed  Div1Released  Div2Released
          Seg1Pressed  Seg1Released  Seg2Pressed  Seg2Released  Seg3Pressed  Seg3Released
```

Each field's identity is proven by which one varies in lockstep with its
own isolated capture's filename sweep — e.g. `pedal-feel-damping-
pressed-segment2-0-22-57-100.pcapng` is the only capture where the
Seg2Pressed field moves, tracking 0/22/57/100% closely. The two DIVIDER
fields per pair land exactly on `round(pct*65535/100)` (typed/exact
values); the SEGMENT (Y-axis, mouse-dragged) fields are only ever within
about 1 raw unit of that formula — expected, since a drag lands on
whatever pixel row the mouse stopped at (e.g. ~57.002%, not a clean
57%), not the filename's rounded label. See
`MozaMBoosterProtocol.BuildSegmentedDampingFrame`.

This also confirms "When Pressed" and "When Released" are genuinely
**independent** — separate divider pairs, not a shared X axis with two
Y curves — since each side's divider/segment captures never moved the
other side's fields. A recurring, untouched baseline across 5+
independent capture sessions gives confident factory defaults: Divider1/
2 Pressed = 33%/67%, Divider1/2 Released = 20%/70%
(`MBoosterUiConstants.SegDampDivider*DefaultPct`); the very first
capture (the toggle test) shows all-zero segment values, so 0% (no
extra damping) is the default there too
(`MBoosterUiConstants.SegDampSegDefaultPct`).

Divider bounds are Pit House's own and asymmetric per divider — Divider1
∈ [10%, 80%], Divider2 ∈ [20%, 90%] — with a 10% minimum gap enforced
between them (`MBoosterUiConstants.SegDampDivider1MinPct`/`MaxPct`,
`SegDampDivider2MinPct`/`MaxPct`, `SegDampDividerMinGapPct`), confirmed
directly from the two divider-sweep captures' filenames (e.g.
`divider-one-10-34-60-80` sweeps from its 10% floor up to 80%, its
ceiling). Both "When Pressed" and "When Released" have their own plot
(`MBoosterSegmentedDampingSettings.Divider1Pressed`/`Divider2Pressed`/
`Seg1Pressed`/`Seg2Pressed`/`Seg3Pressed` wired to
`MBoosterSegDampPressedPlot_ValuesChanged`; the `*Released` counterparts
wired to `MBoosterSegDampReleasedPlot_ValuesChanged`). Since the wire
command has no partial-update form, both handlers funnel through one
shared `SettingsControl.PushSegmentedDamping` that always resends all 10
fields — editing a divider on the Released plot still re-sends whatever
the Pressed plot currently holds, and vice versa. `-1` = "not yet set /
no override", same sentinel convention as every other Pedal Feel
calibration; a fresh profile writes nothing until the user drags a
divider or a segment on EITHER plot, at which point any still-unset
field on the OTHER plot is filled from the factory defaults above rather
than left blank (the wire frame has no concept of "not sent" per field).

**Enable toggle** (`MBoosterSegDampEnable`,
`MBoosterSegmentedDampingSettings.DampingEnabled`, default `true`): not a
separate wire command — Pit House's own "toggle off/on" capture
(mentioned above) showed all-zero segment values on disable, so AZOM's
toggle reproduces that exactly in software: switching it off sends the
same `BuildSegmentedDampingFrame` with all six segment fields forced to
`0%` (dividers untouched, since they're inert once every segment damps
at 0%), both from the UI (`SettingsControl.PushSegmentedDamping`) and on
connect (`AzomPlugin.ApplyMBoosterToHardware`). Switching it back on
resumes whatever divider/segment values were last stored (or factory
defaults for a still-untouched profile).

### Travel display: pedal-face arc mm (Pit House 1.4.2.7)

`0x84`/`0x85` carry ball-screw mm, but Pit House 1.4.2.7 shows and accepts
travel as **arc length along the pedal face**, in mm. The conversion is in a
JS library in the exe's embedded Qt resources, which the Pedals QML imports
as `Travel` (`generation`, `arcMm`, `arcLengthMm`, `displayTick`, `_inverse`,
`screwMmForEdit`). Pit House logs every edit:

```
Pedals - travel 1 throttle_machinelimit_max_v128 arc mm: 63.8 inverse screw mm: 49.625432390617746
  adopted screw mm: 49.699999999999996 old screw mm: 42 bounds screw mm: 8.1 49.699999999999996
  adoption: upper-bound result: 0
```

The `1` after `travel` is the generation. The device only ever receives screw
mm, and the generation does not change the wire format.

#### Generation selection

```js
function generation(model, hardware) {
    if (!Family.isMember(model))          // "mBooster" or "mBooster Ultra"
        return 0
    if (hardware === "RS21-P01-HW PM-CU-V12")
        return 1
    if (hardware === "RS21-P01-HW PM-CU-V20")
        return 2
    return 0
}
```

`model` is the program's `productModelName` and `hardware` is
`controllerInfo.hardwareVersion`. Pit House's `MBoosterFamily.js` names the
two generations of the P01 family `mBooster` (V1) and `mBooster Ultra` (V2).
It shows the Ultra product image for hardware `RS21-P01-HW PM-CU-V20`. Either
model name is accepted with either hardware string, so the hardware string
alone selects the formula. At generation 0 (any other model or hardware
string), the travel range slider and the G-Force max pedal movement control
are disabled: both have `travelGeneration > 0` in their `enabled` condition.

#### Formula

x is the screw position in mm, 0 ≤ x ≤ 53.5. Outside that range `arcMm`
returns NaN.

```
arc(x) = R × (θ0 − acos((K − (D − x)²) / M))
x(arc) = D − sqrt(K − M × cos(θ0 − arc / R))
```

This is the law of cosines for a triangle with two fixed sides a and b
(K = a² + b², M = 2ab) and a third side c = D − x, which gets shorter as the
screw extends. At x = 0 the included angle is θ0, so arc(0) = 0. The arc is
the change in that angle times the radius R.

| | Generation 1 | Generation 2 |
|---|---|---|
| Hardware string | `RS21-P01-HW PM-CU-V12` | `RS21-P01-HW PM-CU-V20` |
| Product (per `MBoosterFamily.js`) | mBooster (V1) | mBooster Ultra (V2) |
| R (mm) | 163.293297 | 154.268313 |
| θ0 (rad) | 1.053970521 (60.388°) | 0.952645063464 (54.583°) |
| D (mm) | 162.210043 | 153.625703 |
| K (mm²) | 49241.8953 | 51646.3321 |
| M (mm²) | 46405.038043 | 48393.523641 |
| Fixed sides a / b (mm), derived | 181.265 / 128.003 | 186.662 / 129.629 |
| Side c from x = 0 to 53.5 (mm) | 162.210 → 108.710 | 153.626 → 100.126 |
| Rotation over the full stroke | 24.140° | 23.905° |
| Arc over the full stroke (x = 0–53.5) | 68.80 mm | 64.37 mm |
| Arc mm per screw mm | 1.313 at x = 0; minimum 1.276 at x ≈ 33.9; 1.294 at x = 53.5 | 1.202 at x = 0; minimum 1.190 at x ≈ 19.3; 1.251 at x = 53.5 |
| Screw 3.8 / 49.7 shown as | 4.9 / 63.8 | 4.5 / 59.6 |
| Travel shown at full range | 58.9 mm | 55.0 mm |
| G-Force max movement 15 shown as | 19.4 | 17.9 |

Generation 1 reproduces exactly every arc → screw conversion Pit House logged
against moza-simulator on 2026-11-27 (6 distinct values; the sim reports
`RS21-P01-HW PM-CU-V12` with firmware 1.2.8.0). The generation 2 constants
come from the code only. They have not been checked against a V20 unit.

#### Display and snapping

- `displayTick(a) = floor((a + 0.000001) × 10)`. Values are shown rounded
  down to 0.1 mm, so arc 63.896 shows as 63.8.
- The travel figure is `displayTick(arc(end) − arc(start)) / 10`. For
  example, 63.896 − 4.975 = 58.921, shown as 58.9 mm. It is not calculated
  from the two shown limits, so it can differ from their difference by 0.1.
- `screwMmForEdit(g, a, current, lo, hi)` converts a typed or dragged arc `a`
  into the screw value to send:
  1. If `current` is inside [lo, hi] and shows as the same 0.1 mm tick as
     `a`, it returns `current` unchanged.
  2. If `a` is at or below the shown value of `lo`, or in the same tick, it
     returns `lo`. The same rule applies at `hi`.
  3. Otherwise it returns the exact inverse, clamped to [lo, hi].

  So each slider end sends the exact bound. A typed 4.9 sends 3.8 (arc
  4.975), and a typed 63.8 sends 49.7 (arc 63.896), although the inverse of
  63.8 is 49.625. The log's `adoption:` field gives the branch:
  `lower-bound`, `upper-bound` or `interior`.

#### Pit House's travel bounds (screw mm)

These come from `travelBounds()` in the Pedals QML and do not depend on the
generation. The start thumb is limited to
[max(lower, end − maxGap), min(upper, end − minGap)]. The end thumb is
limited to [max(lower, start + minGap), min(upper, start + maxGap)].

| | App firmware ≥ 1.2.8.0 (`_v128`) | Below 1.2.8.0, brake | Below 1.2.8.0, throttle / clutch |
|---|---|---|---|
| lower | 3.8 | 3.8 | 3.8 |
| upper | 49.7 | 49.7 | 49.7 |
| min gap | 4.3 | 4.3 (53.5 × 0.08) | 10.7 (53.5 × 0.2) |
| max gap | 45.9 | 32.1 (53.5 × 0.6) | 53.5 (no limit) |

Below 1.2.8.0 the upper bound is `clutch_throttle_machinelimit_max_end`,
round(53.5 × 0.93, 1) − 0.1 = 49.7, for every role. The gaps are rounded to
0.1 mm.

The G-Force max pedal movement (`<p>_gforce_max_pedal_movement`) uses the
same conversion, with edit bounds of 0–15 screw mm (`defaultPedalTravelMm`).
Pit House logs those edits as `Pedals - G movement`.

#### AZOM's arc display

AZOM's Start / End of Travel slider shows arc mm with the generation 1
formula (`MBoosterTravelArc`, through `MBoosterTravelArcScale` on the
`MozaRangeSlider`). It does not read the hardware string, and it has no
generation 2 constants, because no V20 unit is known in the field.

- The thumbs, the end labels (4.9 / 63.8) and **Usable travel (mm)**
  (`displayTick(arc(end) − arc(start)) / 10`) use Pit House's floor to 0.1.
  The epsilon is 0.001, not 0.000001. Values stored as float, or read back
  from the wire (±0.0005 arc mm), otherwise show 0.1 low for about 13% of
  ticks.
- The track is linear in arc mm. A drag steps 0.1 arc mm and commits
  through `screwMmForEdit`, so each end commits the exact bound.
- `TravelStartMm`/`TravelEndMm`, the wire, diagnostics and the 3.8 mm minimum
  gap (`TravelMinGapMm`) stay in screw mm. The slider seeds from the stored
  value without rounding it to 0.1 screw mm.
- The Pit House import preview shows the travel pair in arc mm.
- G-Force's Max Pedal Travel slider shows arc mm too: 0–19.4 (the shown
  arc of the 15 screw mm cap, `GForceMaxTravelMaxArcMm`) in 0.1 steps, committed
  through `ScrewMmForEdit` with bounds 0–15. `MaxTravelMm`, the Pit House
  import and the wire's 15 mm full scale stay screw mm; the import preview
  shows arc.

### Deadzone / Max Force — REVISED: real hardware calibration, not host-side (bug bundle 5VR5AQ8Y)

The same card also has two force-based sliders, **Deadzone** (`DeadzoneKg`,
0–37kg) and **Max Force** (`MaxForceKg`, 0–200kg on an active pedal, 4–20kg on
a passive one — bounds follow the hardware, see `MBoosterUiConstants`). These were originally
implemented as a purely host-side kg-space remap
(`MozaMBoosterRegistry.ApplyDeadzoneAndMaxForce`, applied to the raw HID
axis position before `EvaluateInputCurve`, and clamped to whatever
`MaxThresholdKg` currently resolved to — see git history for that design
and the ceiling bug it needed, `SettingsControl.ApplyMBoosterMaxForceCeiling`).

Two more bug reports for "Max Force does nothing" (5VR5AQ8Y, following
KY3HK4QP) prompted two fresh Pit House USB captures made specifically to
settle the question: `max-force-24-75-128-166-200.pcapng` (Threshold held
fixed, Max Force dragged through 75/128/166kg) and
`deadzone-0-5-11-14.pcapng` (Max Force held fixed at 24kg, Deadzone
dragged through 5/11/14kg). Both confirm the user's own description of
Pit House's real behavior: Deadzone and Max Force **are** real hardware
calibration, not a host-side shim — the previous design's core assumption
was wrong.

Every drag stop in both captures wrote the same family: cmdId `0xAB`
(the same command `mbooster-brake-curve7-*` above uses, but a
**different, previously-undiscovered selector range**), fixed `0x00`
byte, one of 8 selectors, 2-byte big-endian value using the *identical*
kg encoding as `MaxThresholdKg` (`raw = round(kg * 65536 / 200)` — see
`MozaMBoosterProtocol.EncodeThresholdKg`, reused as-is):

- **selector `0x07` = Deadzone** (`mbooster-brake-deadzone`) — confirmed
  exact: 5/11/14kg encoded and decoded back to 5.0/11.0/14.0kg.
- **selector `0x0E` = Max Force** (`mbooster-brake-maxforce`) — confirmed
  exact: 75/128/166kg encoded and decoded back to 75.0/128.0/166.0kg.
- **selectors `0x08`–`0x0D`** = 6 interpolated points between the two
  anchors. Computing `(value - deadzone) / (maxForce - deadzone)` for
  each of the 6 across all 6 write bursts (3 per capture) landed on the
  same constant per selector every time (std-dev < 0.0001), confirming a
  fixed shape independent of which endpoint moved:
  `{0.08049, 0.19495, 0.44245, 0.72433, 0.90040, 0.97910}` for selectors
  `0x08`.. `0x0D` respectively — see
  `MBoosterCurveMath.ComputeFeelCurve`/`FeelCurveFractions` and
  `MBoosterDeviceController.PushFeelCurveResync`, which pushes all 8
  values as one burst (same "no partial update" shape as Segmented
  Damping — the device has no way to change one point in isolation).
  Why these specific fractions, rather than an evenly-spaced ramp: not
  determined — treated as an empirically-measured constant, same
  epistemic status as the Segmented Damping factory defaults above.

Selector `0x04` also rides along unchanged in every single burst across
both captures (raw `0x9126`, every time) — it doesn't correlate with
either Deadzone or Max Force, so it's presumably some other Pedal Feel
field Pit House's UI flushes as part of the same batch. Not needed for
Deadzone/Max Force to work and not written by AZOM's own push.

**Burst composition** (Pit House 1.4.1.13 through the moza-simulator bridge,
2026-09-29): Pit House's Deadzone is its `forcelimit_min`, and each change
sends exactly `07`, `08`–`0D`, `0E` (order varies) — no X selectors — once, on
release. A Max Force change (its "踏板力反馈曲线 - 最大力" slider, 24–200 kg)
sends `08`–`0D`, `0E` — no `07`. A node drag adds that node's X; the
connect-time push sends all fourteen. A Travel change sends only the end
that moved (`84` start or `85` end) plus `01`–`06`, `08`–`0D`, `0E` — every X,
no `07` (clutch-role chained unit, start 4.0→14.2→3.8 mm, end →37.2→49.7 mm;
the curve values were identical across all four). `PushFeelCurveResync` matches this:
Deadzone and each X only when they differ from the last value written to
that unit (all of them after a reconnect; every X on a Travel change), the Y
nodes and Max Force always. The two sweeps logged topped out at 14.0 kg with Max Force at 72 kg
— the plugin's `ActiveDeadzoneMaxKg` of 37 is from an earlier report of Pit
House's slider, so the top may depend on Max Force.

**Max Force is confirmed NOT clamped to Max Threshold on the wire** —
128kg and 166kg were sent as Max Force while Max Threshold read back as
125kg (`mbooster-brake-threshold` readback, same read-all poll that
confirmed selector `0x07`). This directly contradicts the original
design's ceiling logic (`ApplyMBoosterMaxForceCeiling`,
`ResolveFullScaleKg` — both removed): Max Force is an independent
parameter, not a rescale of Threshold's own span. Pit House's own UI bounds
(user-reported) are 24–200kg for Max Force and 0–37kg for Deadzone; the 24kg
floor also matches the low end of `max-force-24-75-128-166-200.pcapng`'s
sweep. The plugin mirrored that floor and it did real damage — every setting
below 24 was clamped back up on load (ARE6993X / QQS3MVDS "keeps reverting
to 24", 883ZQBFH "throttle should go 0 to 200") — so `MBoosterUiConstants
.ActiveMaxForceMinKg` is **0** since 2026-09-16: the wire scale is 0–200kg and
a UI limit is not a hardware one. Deadzone keeps 0–37kg. The slider itself
stops at 50kg until the pedal's **Max** box is ticked (`MaxForceUncapped`;
default on for brake, off for throttle and clutch). A stored force above 50kg
always shows uncapped, so the cap never changes a saved value
(`MBoosterCurveMath.IsMaxForceUncapped`).

Like every other real calibration field, both use the shared `-1` "not
yet set / no override" sentinel (previously 0/200 = "off"), so a fresh
profile never overwrites whatever the device already has; once either is
set, the missing one falls back to a sane "off" default (0kg deadzone,
200kg max force) so the write is always a complete, valid curve. Same
brake-named-singleton passive-pedal gating as Travel/End Stop/Friction/
Segmented Damping applies (`MBoosterDeadzoneMaxForcePanel` in
`SettingsControl.xaml`) — cmdId `0xAB`'s selectors carry no per-pedal
address either, so editing them from a passive pedal's page would
overwrite the active pedal's registers the same way KY3HK4QP found for
Travel.

**Further revision**: `InputCurveY`'s 6 nodes are what populate selectors
`0x08`-`0x0D` above — see [Pedal Feel](#pedal-feel). An earlier pass
through this doc (during the same investigation) described those 6
selectors as a fixed, non-adjustable interpolation formula and treated
`InputCurveY` as staying host-side; that turned out to be wrong once the
user clarified Pedal Feel is specifically the curve meant to change the
pedal's physical feel. `FeelCurveFractions` (the constant array measured
below) is kept, just reframed as the curve's default/Linear shape rather
than a hard rule.

### Removed: `y1..y5` and `curve7` (historical)

**`y1..y5` is back** as every pedal's output curve (bug report NPN9FR6W,
Pit House capture 2026-10-10 — see [Sim Input Mapping](#sim-input-mapping)):
removing it left the curve host-side, where it never reached the device or
the game.

Two mechanisms this investigation built, then removed once the Sim Input
Mapping / Pedal Feel split above was clarified — kept here for context,
matching this doc's convention of preserving past-bug/decision history
rather than deleting it:

- **`mbooster-{throttle,brake,clutch}-y1..y5`** (cmdIds 14-29,
  non-sequential per role, 4-byte float, group 35/36) — a genuinely
  confirmed-via-capture wire mechanism, believed to be the Sim Input
  Mapping output curve's real encoding (5 points at fixed 20/40/60/80/100%
  breakpoints). Removed once it became clear the output curve is purely
  host-side (see above) — the confirmed capture evidence for these 15
  commands existing is not in question, only whether AZOM's output curve
  should be sending them, and it turns out it shouldn't. The write side is
  back for one consumer: a passive pedal's Pedals-tab curve (see
  [Passive pedals are configured from the Pedals tab](#passive-pedals-are-configured-from-the-pedals-tab-bug-report-rcpwvwq5)).
- **`curve7`** (`0xAB` selectors `0x01`-`0x06`, cmdId shared with the
  entirely separate Deadzone/Max Force/Pedal-Feel-curve family at
  selectors `0x07`-`0x0E` above) — at the time, EXPERIMENTAL/unconfirmed:
  spotted exactly once, alongside a Travel Start write in
  `pedal_travel.pcapng`,
  and speculatively wired into `QueueMBoosterCalibPush` (`SettingsControl
  .xaml.cs`) as an automatic resync tacked onto EVERY other calibration
  write (Direction/Min/Max/CurveY/Travel/Endstop/Friction/SegmentedDamping/
  Ratio), on the theory the same firmware requirement applied broadly.
  This session's more rigorous, isolated captures directly disconfirmed it
  for Max Threshold and Deadzone/Max Force specifically (zero `0xAB`
  selector `0x01`-`0x06` traffic alongside their real writes) — and once
  neither redesigned curve needed it either, the whole mechanism (
  `ResampleCurveAtSevenths`, `EncodeCurve7Point`, `PushCurve7Resync`, the 6
  `AddCommand` entries, and every `needsCurve7Resync`/`includeCurve7Resync`
  call site) was removed rather than kept half-justified for Travel alone
  — Travel's own write already reads back correctly without it (per the
  original Travel writeup above); only the resync's *additional* benefit
  was ever unconfirmed, not the base write.
  **Later confirmed, not disproven**: this exact selector range turned out
  to be real after all — just not a universal resync, and not tied to
  Travel/Sim Input Mapping/`stroke_curve` (all speculated elsewhere in this
  doc). Four fresh isolated captures that actually dragged individual
  Pedal Feel nodes (rather than an unrelated control) showed `0x01`-`0x06`
  is that curve's own per-node X position — see
  [Pedal Feel node X position](#pedal-feel-node-x-position) above, added
  back under new command names (`mbooster-brake-feelcurve-x-1..6`) so as
  not to resurrect the old, wrong `curve7`/universal-resync theory.

Net effect: Direction/Min/Max/Travel/Endstop/Friction/SegmentedDamping/
Ratio/Threshold no longer drag any resync behind their writes — just the
one write each already documented above, with `QueueCalibWrite`'s 400ms
debounce still doing its job of collapsing a drag into one write set.

### Traction Control — new effect, no verified wire type

Sixth vibration effect (Brake Fade, added earlier, isn't one — see
above), added as a direct mirror of ABS: same oscillating-pulse
waveform (`MBoosterEffectSynthesizer.SynthesizeTractionControl`, an
exact copy of `SynthesizeAbs`'s formula in its own function), same
sustained Test toggle semantics, driven by SimHub's `TCActive`
telemetry (`MBoosterTelemetrySnapshot.TcActive`) the same way ABS is
driven by `AbsActive`. Two sliders (Frequency, Intensity) — no
Smoothness; a later pass (see "Frequency range + Smoothness removal"
below) widened Frequency to 10–100Hz and dropped the Smoothness slider
entirely (fixed internally at `smoothness01 = 1`), so it's no longer a
complete ABS mirror on the UI side either.

The one place it can't be a pure mirror: ABS has a real, capture-
verified wire effect type (1); Traction Control has never been seen in
a Pit House capture, so there's no confirmed protocol ID to send. It
reuses Engine's already-verified frame shape (effect type 4) instead —
the same reuse Custom Effects make (see `ProcessCustomEffect` above) —
via its own `ProcessTractionControlEffect`, rather than inventing an
unconfirmed ID and risking the firmware misinterpreting it. Practical
consequence: Traction Control competes with the real Engine effect and
any active Custom Effects for that one wire slot; it's placed last in
the `Tick()` priority ladder (same tier as ABS/Lockup/Threshold) so it
always wins over ambient vibration when active.

The sustained Test toggle substitutes the pedal's own press for
`tcActive`, gated at 60% (same as ABS's brake gate).
`MBoosterEffectWorker.EffectiveOwnPress` supplies it: the game's value
for whichever role the pedal holds, raised by its own HID position, so
the test works on any motorized pedal, not only the throttle.

**ShakeIt port.** `MozaTractionControlContainer` ("Traction Control" in
ShakeIt's AZOM group) plays the same formula: gated on `TCActive != 0`
alone, `SynthesizeTractionControl(1, phase, TractionControlSmoothness01)`
with the phase stepped at the tone frequency in the worker's 20 ms
ticks (`MBoosterTickPhase`), the effect gain as Intensity (default 50)
and the tone as Frequency (default `TractionControlFreqDefaultHz`, 22).
The mBooster worker's ShakeIt path scales gain by the same 0.10 ceiling,
so gain × ceiling × wave matches the tab's amplitude. On the mBooster
device it is seeded onto the Throttle channel only.

### Wheel Spin — Traction Control's physics-heuristic sibling

Seventh vibration effect, added with the exact same slider config as
Traction Control (Frequency 10–100Hz, Intensity, no Smoothness) and the
same Engine-wire-slot reuse (`ProcessWheelSpinEffect`,
`MBoosterEffectSynthesizer.SynthesizeWheelSpin` — another exact copy of
`SynthesizeAbs`'s formula), but a deliberately different trigger:
rather than reading SimHub's `TCActive` flag (which reflects whether
the *game's own* TC system chose to intervene), Wheel Spin fires on a
driven wheel overspeeding under throttle — the acceleration-side
counterpart to Lockup. Its intensity is the spin amount (0–1) × the
Intensity ceiling.

**Wheel lock / spin source.** `Devices/Haptics/HapticsTelemetrySignals.cs`
`WheelSlipDetector`, run once per `DataUpdate` frame, feeds Lockup, Wheel
Spin and the exported `AzomPlugin.WheelLockup` / `AzomPlugin.WheelSlip` (0/1). It picks
a source from the game manager's `FeedbackCapabilities` (cached per manager,
refreshed once a second), after SimHub's ShakeIt Wheels lock / slip effects
(`WheelSlipEffect`) at default sensitivity:

| Source        | Declared by (SimHub 9.13)                              | Lock (brake > 20 %)                                           | Spin (throttle > 10 %, ground < 144 km/h)          |
| ------------- | ------------------------------------------------------ | ------------------------------------------------------------- | -------------------------------------------------- |
| `DirectLock` / `DirectSlip` | External-sim manifests (`WheelsLockDirectMode`, 9.13+ / `WheelsSlipDirectMode`) | `FeedbackData.WheelLock`, max wheel | `FeedbackData.WheelSlip`, max wheel |
| `DummyRadius` | AC Rally (`DetectLockFromWheelsRPSAndDummyRadius`)      | `RPS × 2.05 m ÷ body speed`: 0 at 0.6, full at 0.05, smoothed | (spin uses `WheelRps`)                             |
| `WheelSpeed`  | F1, EA WRC, rF2 / LMU, RaceRoom, GT7, BeamNG, RBR, PMR, Rennsport, Wreckfest 2 | 40 % slower than ground → stopped wheel; PMR / Rennsport (`DetectLockFromWheelsSpeed`): `1 − 1.2 × wheel ÷ ground`, faded in to 30 km/h | overspeed 30 % → 60 %, and > 2 m/s |
| `WheelRps`    | AC, ACC, AC EVO, AMS1/2, PC2, Forza, rF1, NR2003, ETS2 / ATS | 50 % → 80 % below the learned ratio, faded in to 20 km/h      | as `WheelSpeed`, wheel speed = RPS ÷ learned ratio |
| `RpmVsSpeed`  | iRacing and any non-flight game with only Speed + RPM  | `Δ(ground ÷ RPM) per frame × 4000 × (brake 55 → 90 %)`        | same × (throttle 70 → 100 %), throttle > 40 %, brake ≤ 20 % |

- The learned ratio is each axle's mean `|RPS| ÷ ground km/h`, taken off the
  brake (< 5 %) above 50 km/h, per game and car (`CarId` / `CarModel`); usable
  after 60 samples, then a 3000-sample window. Lock and spin from it stay off
  until then (the diagnostics line shows `rps ratio F=…/60`).
- `RpmVsSpeed` only sees the driven wheels with the clutch engaged: it is
  muted for 500 ms after a gear change, in neutral, and with the clutch
  > 5 % (ShakeIt has no clutch check on the brake side).
- Wheel speed outranks the learned ratio when a reader has both (ShakeIt
  takes RPS first); it needs no learning.
- ShakeIt's brake pedal × speed path (`WheelSlipUseSimpleBraking`: ETS2 /
  ATS, Bus Bound) is never used: firing from pedal position alone buzzed on
  every launch and hard stop (ticket BRE60X3R). ETS2 / ATS take `WheelRps`
  (the reader's `WheelRPS` is the SCS wheel velocity, first four truck
  wheels; its `WheelSpeed` is that × 10, not km/h, so `WheelsSpeed` is
  undeclared); Bus Bound takes `RpmVsSpeed`.
- ShakeIt's percentile-calibrated `FeedbackData.WheelSlip` path is not ported;
  its scale differs per reader. Games with only that fall to `RpmVsSpeed`.
- The brake gate applies to every lock source (ShakeIt skips it for
  `DummyRadius`), and nothing fires while `FeedbackData.IsFlying`.
- On/off has hysteresis on the 0–1 amount: on at 0.10, off below 0.05.
  `GroundSpeed` is the reference speed where the reader reports it, else
  `SpeedKmh`.

The sustained Test toggle substitutes the pedal's own press (via the same
`EffectiveOwnPress` helper Traction Control uses), gated at 60%.

This makes ABS/Traction Control (simple game-flag effects) and
Lockup/Wheel Spin (raw physics-heuristic effects) a deliberate
symmetric pair — one braking-side, one acceleration-side, in each
category.

### Frequency range + Smoothness removal (Traction Control)

Shortly after Traction Control was added, its Frequency range was
widened from 5–30Hz (ABS's range) to 10–100Hz, and its Smoothness
slider was removed entirely — `UpdateTractionControlRequest` now fixes
`smoothness01 = 1` internally instead of reading a (now nonexistent)
`SmoothnessPct` slider value. Wheel Spin was built to this same,
already-updated slider config from the start (see above) rather than
the original ABS-mirrored one.

### Gear Shift — the first genuine one-shot pulse effect

Eighth vibration effect, and the first one in this pipeline that
doesn't fit the "level-triggered continuous, re-evaluated every tick"
model every other effect (built-in or Custom) uses. It's a pulse: fire
briefly on a detected gear change, then self-terminate, even though the
underlying telemetry signal that triggered it is itself only true for
one tick.

**Detection** mirrors the wheelbase's own gear-shift feature
(`AzomPlugin.CheckGearshiftEvent`, see "Effects card UI" above) almost
exactly: a string-latch edge detector on SimHub's `Gear` telemetry
(`string`, values `"R"`/`"N"`/`"1"`–`"N"`), with a warm-up guard (the
first observed value is just recorded, never fires) so plugin/session
startup doesn't produce a false shift event. Computed once, globally,
in `AzomPlugin.DataUpdate` with its own independent latch
(`_lastMBoosterGearString` — separate from the wheelbase's
`_lastGearString` and the AB9 shifter's `_lastAb9GearString`, so none
of the three interfere with each other), producing two new
`MBoosterTelemetrySnapshot` fields: `GearChanged` (true for exactly the
one tick the gear string differed from the previous tick) and
`GearIsNeutral` (whether the *new* gear is "N"/"0"). Unlike the
wheelbase's version, no debounce or neutral-suppression decision is
made at this global layer — those are per-mBooster-device settings
(`VibrateOnNeutral`, `DebounceMs`), applied independently by each
device's own `UpdateGearShiftRequest`, same as every other Gear Shift
setting.

**The pulse mechanic itself** (`MBoosterEffectWorker
.UpdateGearShiftRequest`/`GearShiftPulseDurationSec` = 150ms) is new
machinery, not a reuse of anything Lockup/Threshold already had —
investigation confirmed neither of those is a true one-shot despite
having "pulse" or "burst" in their envelope descriptions: both stay
`Active` and keep re-evaluating for as long as their gate condition
holds, only deactivating when the gate goes false again. Gear Shift
can't work that way since `GearChanged` reverts to false on the very
next tick regardless of anything. Instead, `UpdateGearShiftRequest`
reads back `EffectState.Active`/`ElapsedSec` (already tracked by
`ProcessGearShiftEffect`, mirroring `ProcessTractionControlEffect`) to
know "am I already mid-pulse, and for how long" — if so, it keeps
requesting nonzero intensity until `GearShiftPulseDurationSec` elapses,
independent of the raw edge; only once that latch clears does it look
for a *new* `GearChanged` edge to start another pulse. The Debounce
window is tracked separately, in a plain `_gearShiftDebounceRemainingSec`
field decremented each tick — it has to live outside `EffectState`
since it must survive across the pulse's own on/off cycle (`ElapsedSec`
resets to 0 every time the pulse (re)activates).

Same Engine-wire-slot reuse as Traction Control/Wheel Spin (no
verified wire effect type of its own), and a new waveform,
`MBoosterEffectSynthesizer.SynthesizeGearShift` — a short oscillating
burst (`0.7 + 0.3*sin(phase)`, so it never crosses zero mid-burst)
multiplied by a linear decay envelope over the pulse duration, rather
than the plain continuous wave every other effect in this file uses.

Slider config, at the user's explicit request, mirrors the wheelbase's
own gear-shift feature in full rather than staying minimal like
Traction Control/Wheel Spin: Enable, Test, Frequency (10-100Hz),
Intensity, **and** a Vibrate on Neutral toggle + Debounce (ms) slider
(0-1000ms, 50ms steps — same bounds/step as
`GearshiftDebounceSlider`). The Test toggle bypasses the pulse/debounce/
neutral machinery entirely, same substitution every other effect's
test makes — there's no live "gear just changed" signal to press
against outside a real shift.

### Live position indicator on the curves

The **Pedal Feel** dot and vertical guide follow Travel at 30 Hz.
`MBoosterSettingsPanel.UpdateMBoosterCurveMarkers` sets
`MozaCurveEditor.LiveX` in percent and uses NaN to hide a missing
position. The live dot on **Sim Input Mapping** stays hidden.

Active brakes and throttles show three separate readings.

- **Pressure** shows the live load-cell kg, uncapped. Its percent is the
  fraction from Deadzone to the nominal Max Threshold, clamped to 0–100%.
  The tooltip includes raw theta.
- **Travel** follows [theta](#what-theta-reports) at 0% load cell, with
  direction applied. The displayed distance is the fraction of the
  configured usable pedal-face arc from Start. On a pedal that returns no
  or zero theta with a moving HID axis, AZOM estimates the position by
  reversing Sim Input Mapping. If output saturates early, this supplies
  only a lower bound. For example, with a linear 5% end deadzone, 100%
  output corresponds to 95–100% travel. Without a usable angle, AZOM
  shows ≥95% and hides the dot. With an angle, both the dot and distance
  continue to follow the pedal after output saturates.
- **Output** repeats the HID sample used for the selected role's trace.

When the device includes a load-cell share, theta already depends on
force. AZOM marks Travel **≈** and estimates it by intersecting the
**uncapped** force with the drawn Pedal Feel spline. It uses the actual
node positions, Deadzone, Max Force and final point, independently of
Max Threshold. Below Deadzone it shows the start. At a plateau, multiple
intersections or no match, the estimate and dot disappear. The tooltip
explains each estimate. Friction, effects and a moving foot can change
force at a given position. This is a static estimate of pedal travel.

For other roles the existing indicator still reads the HID axis through
`MBoosterCurveMath.PedalTravelPct` when possible and falls back to the
axis value otherwise.

The Pedal Feel curve also carries a yellow **Max Threshold** dot
(`MozaCurveEditor.ThresholdY`, set by
`SettingsControl.UpdateMBoosterThresholdMarker` straight from the two
sliders) where the drawn curve first reaches Max Threshold's kg — the
first intersection when several exist, or the
curve's start if it already begins above. Shown while Threshold is below Max
Force and the curve actually reaches it; editing the curve moves it.

The same graph's weight follows three more sliders
(`SettingsControl.UpdateMBoosterFeelCurveWeight`): the first and last points'
outlines scale with Front / End Limit stiffness (1 = 2 px, 10 = 3×), the
curve line with Natural Friction as the pedal gets it (0 = 2.5 px, 100 = 3×;
switched off counts as 0).

A separate card (Pit House calls this class of setting "input
mapping") holds the Pit House-parity controls, all still under
`MBoosterDeviceSettings`:

- **Sensor Output Ratio** (`SensorOutputRatioPct`, 0–100%) — blend
  between the mBooster's angle sensor (0%) and its load cell (100%).
  Wired to `mbooster-brake-angle-ratio` (cmdId 26) — the mBooster-side
  twin of the wheelbase Brake tab's own "Sensor Ratio" slider
  (`pedals-brake-angle-ratio`). Live-pushes on every drag.
- **Max Threshold (kg)** (`MaxThresholdKg`) — Pit House's "load cell
  force at which output reaches 100%" setting. **Reverse-engineered
  from two real Pit House USB captures** (not in any protocol note —
  see below). Wire command `mbooster-brake-threshold`, cmdId `0xB3`,
  group 35 read / 36 write, 4 bytes — but unlike every other 4-byte
  mbooster command, this one is a **big-endian unsigned int, not an
  IEEE-754 float**. It encodes kg on a fixed 0–200kg scale over the
  same 0–65535 range used elsewhere, mirroring the exact
  `EncodeFreq`/`ComputeParam1` "value × 65536 / 200" pattern already
  used for the motor effects in this same file:
  `raw = round(kg × 65536 / 200)`. See
  `MozaMBoosterProtocol.EncodeThresholdKg`/`DecodeThresholdKg`.

  **Evidence**: a capture isolating a drag to exactly 4kg produced
  `7e 05 24 12 b3 00 00 05 1f 61` → raw `1311`, and
  `round(4 × 65536 / 200) = 1311` exactly. A second, earlier capture
  (target value not recorded) produced raw `41287`, which decodes to
  `125.9998kg` — matching an independently-reported real Pit House
  setting of ~125kg to within rounding error. Two independent
  confirmations is about as solid as unofficial reverse-engineering
  gets, but it's still unconfirmed by Moza — the in-UI warning says so.
- **Output curve** (`CurveY`, 5-point; superseded — now the device curve,
  see [Sim Input Mapping](#sim-input-mapping)) — moved here from Calibration.
  `MozaCurveEditor`-driven, mirrors the wheelbase pedal Y curves.
  Like Direction/Min/Max, always writes through the
  `mbooster-throttle-y1..y5` slot regardless of the device's assigned
  role — the mBooster is a single physical axis, so role-specific
  slots are reserved for symmetry with the wheelbase's three-pedal
  command surface but unlikely to matter on real hardware (see
  `SetMBoosterCurveY` in `SettingsControl.xaml.cs`).

  Unlike every other curve in the app, this one's nodes are also
  **draggable horizontally** (`MozaCurveEditor.AllowHorizontalDrag`,
  set only on this instance), so a node can be moved to a lower X and
  "100% output" reached before "100% input" — the same idea as Pedal
  Feel's Max Force slider, applied to the output side instead. The
  wheelbase's own FFB curve has real `base-ffb-curve-x1..x4` write
  commands for this; **no equivalent exists for the mbooster y-curve**
  (nothing found in captures or the command table), so this is
  implemented purely host-side: `MBoosterDeviceSettings.CurveX` stores
  each node's dragged X (null = untouched, fixed 20/40/60/80/100), and
  `MozaMBoosterRegistry.ResampleCurveAtFixedBreakpoints` — via the new
  `EvaluateCurveArbitraryX`, the same Catmull-Rom/bisection approach as
  `EvaluateInputCurve` but generalized to non-fixed node X — resamples
  the whole (CurveX, CurveY) shape at the wire protocol's actual fixed
  breakpoints before every push (`PushResampledMBoosterCurve` in
  `SettingsControl.xaml.cs`, called on every X or Y change, plus
  `ApplyMBoosterToHardware` on detect). Beyond the last dragged node,
  the resample returns that node's Y (flat plateau) — verified
  numerically: with `CurveX` untouched, resampling is the exact
  identity; dragging the last node from X=100 to X=60 (Y unchanged)
  makes breakpoints 60/80/100 all resample to that node's Y.

| Command                                   | Group (R/W) | CmdId | Bytes | Type  |
| ----------------------------------------- | ----------- | ----- | ----- | ----- |
| `mbooster-throttle-dir/min/max`           | 35 / 36     | 1/2/3 | 2     | int   |
| `mbooster-brake-dir/min/max`              | 35 / 36     | 4/5/6 | 2     | int   |
| `mbooster-clutch-dir/min/max`             | 35 / 36     | 7/8/9 | 2     | int   |
| `mbooster-{throttle,brake,clutch}-y1..y5` | 35 / 36     | 14-29 | 4     | float |
| `mbooster-{throttle,brake,clutch}-output` | 37 / —      | 1/2/3 | 2     | int   |
| `mbooster-brake-angle-ratio`              | 35 / 36     | 26    | 4     | float |

All targeted at device id `0x12` on the mBooster's own CDC port. The
plugin's [`MozaResponseParser`](../../../Protocol/Common/MozaResponseParser.cs)
disambiguates from wheelbase Main / AB9 Main via the
`busHint: "mbooster"` argument set in `MBoosterDeviceController.OnConnectionMessage`.

## HID identity reconciliation

The registry walk in [`MozaPortDiscovery`](../../../Protocol/Common/MozaPortDiscovery.cs)
surfaces an `InstanceId` per CDC composite (e.g. `a&399b951f&0&0000`).
HidSharp's `HidDevice.DevicePath` contains a similar parent-USB
instance segment between the second and third `#` separators (e.g.
`\\?\HID#VID_346E&PID_0008&MI_02#a&399b951f&0&0002#{4d1e55b2-...}`).
The plugin's `MozaHidReader.ExtractUsbParentInstance` extracts that
segment as the HID-side identity.

**Resolved by real-hardware logs** (a support bundle showing the
position bar stuck at 0 despite the device showing "Connected"): the
"shared prefix, differing only in trailing interface index" theory
above is **wrong**. A real capture showed:

```text
HID: 9&1bd82a3a&0&0000
CDC: 8&1709245b&0&0000
```

No shared segment at all — Windows assigned the HID and CDC
interfaces of the same physical device completely unrelated instance
IDs (different hash, not just a different trailing index). An
exact-match lookup in `MozaMBoosterRegistry.OnHidAxisUpdate` never
pairs these, so the position bar never updates even though the CDC
side detects fine, and no amount of prefix-stripping can fix it for
this device.

`MozaMBoosterRegistry.OnHidAxisUpdate` tries three things in order:

1. **Exact match** — works if Windows ever does assign the same
   instance ID to both interfaces (kept for hardware/driver versions
   where it might).
2. **`FindByInstancePrefixLocked`** — strips the trailing `&NNNN`
   segment from both sides and matches on the remainder. Kept as a
   fallback for the case the original theory *did* describe, even
   though it's now known not to be the common case.
3. **Single-device fallback** — if neither match and exactly one
   mBooster is registered, pair the HID identity to it unconditionally;
   there's no ambiguity with only one device. This is what actually
   fixes the common single-mBooster case given the finding above.

Each path logs once per HID identity at Info level so a support-bundle
log confirms which one resolved the device (`"...via instance-prefix
fallback..."` / `"...via single-device fallback..."`). With two or
more mBoosters that never exact- or prefix-match, there is currently
no way to disambiguate which HID stream belongs to which CDC device —
`LogUnmatchedHidIdentityOnceLocked` logs a Warn (visible in SimHub's
regular log, not just the bundle) so that gap is at least visible
rather than silent.

### Pedal Trace — all-pedals overlay, not just the selected mBooster

The Effects card's **Pedal Trace** sparkline (`MBoosterPedalTraceViz`)
originally plotted only the currently selected device's own HID
position, single-series, reset to a flat baseline on device switch (see
above). It's now a fixed three-series overlay — Brake (red), Throttle
(green), Clutch (blue) — showing every connected pedal's live position
at once, independent of which device's tab is open, and no longer
cleared on device switch since the history is no longer tied to a
single device.

`MozaControls.BandwidthSparkline` gained a third series
(`ThirdSamples`/`ThirdBrush`/`ThirdFillBrush`, same shape as the
existing `In`/`Out` pair) to make this possible with two series
reserved for it already. `SettingsControl` feeds it from
`_data.BrakePosition`/`ThrottlePosition`/`ClutchPosition` — the same
merged 0-100 values the Inputs tab's pedal bars already use — rather
than from the mBooster registry, so pedals that aren't mBoosters at all
(e.g. a dedicated load-cell brake) still show up on the graph. The
curve editors' own live-position markers (`MBoosterInputCurveEditor`/
`MBoosterCurveEditor`) are unaffected — those stay tied to the
currently selected device, matching what its own curve sliders shape.

`RedBrush`/`McuFillBrush` and `GreenBrush`/`MotorFillBrush` reuse the
existing theme pairs (same red/green the temperature graph's MCU/Motor
series use). `BlueBrush`/`BwThirdFillBrush` are new — no prior accent
color in the theme was a true blue distinct from Cyan.

## PitHouse Pedals preset format

A PitHouse preset is a JSON object (or a `.mzpreset` zip holding `preset.json`
— see `UI/Import/PitHousePresetArchive.cs`) whose `deviceParams` object holds
every setting as a flat key. mBooster presets carry `"deviceType": "Pedals"`
and `"devices": ["mBooster"]`.

Sample files these notes were derived from: two real user presets, `Brake`
(100 `deviceParams` keys, saved 2026-07-14) and `Throttle` (88 keys,
2026-07-18), from the same rig.

### Per-role prefixes, and the subject role

Every key except a handful of device-wide ones is prefixed `throttle_`,
`brake_` or `clutch_`. **A preset written for one pedal still carries all
three sections** — but only its own role gets the extended block (effects,
travel limits, damping/friction, force curves). The other two hold just the
device-wide snapshot:

```text
channlRoleType, outdir, min, max, nonlinear1..5, press_combine
```

So the section carrying **any key outside that generic set** identifies the
role the preset is really for — its *subject role*. In `Brake.json` only
`brake_*` qualifies; in `Throttle.json` only `throttle_*` does.

This matters because the other sections are *not* settings for those pedals in
any meaningful sense — they are whatever the device happened to report when
the preset was saved. `PitHousePedalsMapper` therefore imports only the subject
section, into one pedal (`ImportPlan.ResolvedTarget`, retargetable in the
wizard). Importing all three overwrote the untouched pedals' calibration.

A preset with no extended block in any section has no discernible subject; the
mapper treats it as a plain calibration snapshot and matches each populated
section to the pedal carrying that role (`ImportPlan.IsCalibrationOnlyPreset`).

### Key → plugin field

Prefixed `<p>` = `throttle` / `brake` / `clutch`. Every effect field is
host-rendered (see [Effect synthesis](#effect-synthesis)); the calibration
rows reach the device through `AzomPlugin.ApplyMBoosterToHardware`.

| PitHouse key                                     | Plugin field                                            | Notes                                                                                  |
| ------------------------------------------------ | ------------------------------------------------------- | -------------------------------------------------------------------------------------- |
| `<p>_outdir`                                     | `Direction`                                             | `mbooster-<p>-dir`                                                                     |
| `<p>_min` / `<p>_max`                            | *(not imported)*                                        | **unit mismatch**, see below                                                           |
| `<p>_nonlinear1..5`                              | `HardwareCurveY[0..4]`                                  | output curve, `mbooster-<p>-y1..y5`; all five required, as for CRP                     |
| `<p>_abs_switch/_amp/_freq/_smoothness`          | `Abs.Enabled/.IntensityPct/.FrequencyHz/.SmoothnessPct` | brake-only in PitHouse                                                                 |
| `<p>_lockup_switch/_amp/_freq`                   | `Lockup.*`                                              | brake-only                                                                             |
| `<p>_brakethreshold_switch/_amp/_freq`           | `Threshold.Enabled/.IntensityPct/.FrequencyHz`          | brake-only                                                                             |
| `<p>_brakethreshold_trigger_input`               | `Threshold.TriggerLevelPct`                             | same 50–100 range                                                                      |
| `<p>_brakethreshold_fade_amount`                 | `Threshold.DecayPct`                                    | UI label "Vibration Decay"                                                             |
| `<p>_tc_switch/_amp/_freq`                       | `TractionControl.*`                                     |                                                                                        |
| `<p>_wheel_slip_switch/_amp/_freq`               | `WheelSpin.*`                                           | plugin's range (30–80 Hz) is narrower than PitHouse's                                  |
| `<p>_gear_shift_vibration_switch/_amp/_freq`     | `GearShift.*`                                           | plugin's `VibrateOnNeutral`/`DebounceMs` have no PitHouse counterpart                  |
| `<p>_road_texture_switch/_intensity/_smoothness` | `RoadTexture.*`                                         |                                                                                        |
| `<p>_machinelimit_min` / `_max` (`_v128` first)  | `TravelStartMm` / `TravelEndMm`                         | mm, same 0–53.5 scale as `0x84`/`0x85`; see "`_v128` keys" below                       |
| `<p>_softlimit_hardness_press` / `_release`      | `EndstopFrontStiffness` / `EndstopEndStiffness`         | **inferred**, see below                                                                |
| `brake_press_combine`                            | `SensorOutputRatioPct`                                  | **inferred**; brake role only (`mbooster-brake-angle-ratio` is written only for Brake) |
| `<p>_forcelimit_min` / `_max` (`_v128` first)    | `DeadzoneKg` / `MaxForceKg`                             | kg; see "Pedal Feel keys" below                                                        |
| `<p>_forces_curve[0..6]` (or `_forces_curve_cache_v128`) | `InputCurveY` + `InputCurveEndY` (% of Deadzone→Max Force) | 7 kg values; `[6]` is the last point                                                   |
| `<p>_stroke_curve[0..5]` (or `_stroke_curve_cache_v128`) | `InputCurveX` (% of travel)                     | mm inside `machinelimit_min..max`                                                      |
| `<p>_damping_press` / `_release` (+ `_switch`)   | `DampingPressPct` / `DampingReleasePct`                 | **inferred**; switched off → 0%                                                        |
| `<p>_damping_[release_]segment{1,2}_position`    | `SegmentedDamping.Divider{1,2}{Pressed,Released}`       | **inferred**; un-prefixed-direction pair = Pressed                                     |
| `<p>_damping_{press,release}_segment{1..3}_value`| `SegmentedDamping.Seg{1..3}{Pressed,Released}`          | **inferred**                                                                           |
| `<p>_damping_switch`                             | `SegmentedDamping.DampingEnabled`                       | **inferred**                                                                           |
| `<p>_friction_press` (+ `_switch`)               | `NaturalFrictionPct` / `NaturalFrictionEnabled`         | **inferred**; one value drives both `0xAE` selectors — a differing `_release` is noted |
| `<p>_gforce_switch/_max_pedal_movement/_response_speed` | `GForce.Enabled/.MaxTravelMm/.ResponseSpeedPct`  | same controls as Pit House's UI                                                        |

The motor-only rows (Pedal Feel, damping, friction, G-Force) are skipped for a
passive target — the hardware apply never writes them from a passive pedal.

### Pedal Feel keys

The sample Brake preset holds `brake_forcelimit_min: 11`,
`brake_forcelimit_max: 47`, `brake_forces_curve` =
`[16.14, 21.28, 26.43, 31.57, 36.71, 41.86, 47.00]` — exactly
`11 + k/7 × 36` for k = 1..7 — and `brake_stroke_curve` =
`[36.40 … 43.57]`, exactly `k/7` of its `machinelimit` range
(34.97–45.0 mm) for k = 1..6. The same k/7 is the Pedal Feel wire default
on both axes (see [Pedal Feel default curve shape](#pedal-feel-default-curve-shape-and-node-x-domain--revised-mbooster-deadzone-slider-does-nothing-report)),
so these are Deadzone, Max Force and the 6 node Y (kg) / X (mm) positions,
with `forces_curve[6]` the last point (equal to `forcelimit_max` here, i.e.
100%). The Y values are converted to % of the preset's own Deadzone→Max
Force span (`[6]` into `InputCurveEndY`), X to % of its own travel range —
the fractions the wire carries.

Values are clamped to the plugin's own slider bounds (`MBoosterUiConstants`)
on import, and the travel pair additionally honours `TravelMinGapMm` so an
imported range can't land somewhere the UI could not produce.

### `<p>_min` / `<p>_max` — percent vs raw counts

PitHouse states these as **percentages**: every observed value across both
sample presets is in 0–100 (`clutch_min: 0` / `clutch_max: 100` is the
full-range default; `brake_min: 16`, `brake_max: 99`, `throttle_min: 3`), and
they sit alongside `nonlinear1..5`, which are unambiguously percentages.

`MBoosterDeviceSettings.Min`/`Max` are the device's own **raw counts** —
0–65535 (the 2-byte field's range), seeded from the device read-back, unlike
every min/max slider in the app, which clamps 0–100.

The importer therefore does **not** map them. Writing PitHouse's `max: 99`
straight into the raw field caps the pedal's output at ~0.15 % of full scale.
The percent→raw factor is not established by any capture (the raw full-scale a
given unit actually reports is not necessarily 65535), so the values are listed
under "Not imported" with their reason rather than guessed at. A capture of
PitHouse writing `mbooster-<p>-min`/`-max` after a known slider value would
settle it.

### `_v128` keys

Pit House 1.4.1.13 presets carry a second copy of the travel / force / curve
family: `<p>_machinelimit_{min,max}_v128`, `<p>_forcelimit_{min,max}_v128`,
`<p>_stroke_curve_cache_v128`, `<p>_forces_curve_cache_v128` (the exe also
names `*_curve_v128_cache`). Pit House's own preset import validates and
applies these (log strings `MBoost - 导入预设 - v128…`: out-of-range clamped,
force start/end reversed or too close corrected, travel too short / out of
range corrected). The two copies can disagree: a user's GT3 profile showed
3.8–28.3 mm (the `_v128` pair) while the plain keys held 3.8–19.82, and force
6–45 kg vs 7–72. The importer takes `_v128` when present and lists the plain key
as superseded; older presets without it fall back to the plain keys.

Travel values are **mm**: Pit House's `LocalParameters/MBoost/<uid>.json`
stores the pedal's `0x84`/`0x85` read-back under `brake_machinelimit_*`, e.g.
19.81994382022472 next to raw `0x5ed7` (24279). That is close to raw `0x5ed7`
under either divisor but matches neither: × 53.5 / 65536 = 19.82005 and
× 53.5 / 65535 = 19.82035. How Pit House got the stored value is not known.
Pit House uses the `_v128` key family when the pedal's app firmware is
1.2.8.0 or later (`isV128RangeSupported` in the Pedals QML). The curve caches fit
their own `_v128` ranges at k/7 (stroke 7.3…24.8 in 3.8–28.3; forces
11.57…45.0 in 6–45).

### The inferred mappings

These are read from value range, **not** from a wire capture, and are marked
with `*` in the import wizard's change list:

- `softlimit_hardness_press/release` → End Stop Stiffness. Samples are `3`,
  inside the confirmed 1–10 range; press↔front / release↔end is the natural
  pairing.
- `press_combine` → sensor blend ratio. Present only under `brake_` (70 in the
  Brake preset, 0 in the Throttle preset's brake snapshot), matching
  `SensorOutputRatioPct`'s own brake-only scope. Weakest of the three.

### Not imported — no plugin surface

`<p>_motor_vibration_*` (PitHouse's own motor test; `_balance` has no
counterpart at all), and the device-wide `force_max_coef`, `pressure_weight`,
`enter_sleep_time`, `game_mode`. The un-prefixed `machinelimit_*`,
`softlimit_hardness_*`, `damping_*`, `friction_*`, `forcelimit_min` are
device-wide copies of the per-pedal keys — the importer reads the prefixed ones
because those say which pedal they belong to.

Every one of these is listed with its value and a reason in the wizard's "Not
imported" card; `PitHouseMotorMapper.SweepUnhandled` is the backstop, so a key
PitHouse adds later still surfaces rather than vanishing.

### CRP / CRP2 / SRP presets — the passive-pedal route

`deviceType: "Pedals"` covers the passive pedal sets too, not just the mBooster.
Those have no motor, so their presets are the **calibration-only** shape: just
the generic per-role block (`channlRoleType`, `outdir`, `min`, `max`,
`nonlinear1..5`, `press_combine`) for all three roles, with none of the effect /
travel / force families above. A real CRP2 preset observed in a user bundle
carries 31 `deviceParams` keys against the mBooster samples' 88–100.

The subject-role rule does **not** apply to them. It exists because an mBooster
is one pedal per device, so a preset's other two sections are filler; a CRP is
one device carrying all three pedals, so every populated section is that
device's own throttle / brake / clutch. `PitHouseCrpPedalsMapper` therefore
imports all three, and there is no target to pick.

`devices` is the family discriminator the wizard routes on (mBooster presets
name `"mBooster"` — see the top of this section). A Pedals preset that does not
name the mBooster goes to the CRP surface whenever CRP-family pedals are
detected; with none detected it stays on the mBooster path so the "no mBooster
pedal attached" note is what the user sees.

| PitHouse key          | Plugin field                    | Wire command               |
| --------------------- | ------------------------------- | -------------------------- |
| `<p>_outdir`          | `MozaPedalsProfile.Pedals<P>Dir` | `pedals-<p>-dir`           |
| `<p>_min` / `<p>_max` | `Pedals<P>Min` / `Pedals<P>Max` | `pedals-<p>-min` / `-max`  |
| `<p>_nonlinear1..5`   | `Pedals<P>Curve[0..4]`          | `pedals-<p>-y1..y5`        |
| `brake_press_combine` | `PedalsBrakeAngleRatio`         | `pedals-brake-angle-ratio` |
| `<p>_channlRoleType`  | *(not imported)*                | — (CRP roles are fixed)    |

`min`/`max` **are** imported here, unlike on the mBooster path: the CRP fields
are percent on both sides (`MozaPedalsProfile.PedalsThrottleMin` is documented 0-100,
the sliders are `Minimum=0 Maximum=100`, and the wire value is a percent — a
capture of the plugin writing `pedals-throttle-max` shows `24 12 03 00 63` for
99 %). The mBooster's raw-count mismatch is a property of *its* plugin fields,
not of PitHouse's units. The pair is emitted as one row clamped to `min ≤ max`,
mirroring `OnMinMaxSliderChanged`; a `max` of 0 is dropped with a note, because
`ApplyPedalsToHardware` treats 0 as the "unset" sentinel and would skip the
write while the profile and tab moved.

Imported values land on the profile and reach the device through the normal
`ApplyProfile` → `ApplyPedalsToHardware` push, so the CRP path needs no
equivalent of `ImportPlan.TouchedMBoosters`.

### Open questions

- **`<prefix>_channlRoleType` semantics are unresolved.** In both samples the
  *populated* section reads `2` (`brake_channlRoleType: 2` in `Brake.json`,
  `throttle_channlRoleType: 2` in `Throttle.json`) while the other two read 1
  and 3. That is inconsistent with the plugin's own `MBoosterRole` enum
  (1=Throttle, 2=Brake, 3=Clutch), so the field is *not* simply the section's
  role. Two files can't settle it — the importer marks the key considered and
  ignores it, using the extended-key test above instead. More samples (a clutch
  preset, or presets from a differently-wired rig) would resolve this.
- **`stroke_curve` (6 floats) + `forces_curve` (7 floats) look like one
  force-vs-travel curve.** `brake_stroke_curve` spans 36.4–43.6, the same range
  as `brake_machinelimit_min/max` (⇒ likely **mm**); `brake_forces_curve` spans
  16.1–47.0, the same range as `brake_forcelimit_min/max` (11/47, ⇒ likely
  **kg**). The throttle preset's equivalents are lighter throughout
  (4.3–12.0 kg vs the brake's 16–47), which is what a throttle-vs-brake pedal
  pair should look like. The old `mbooster-brake-curve7-1..6` family this
  paragraph originally pointed at (`0xAB`, 6 selectors, fed by
  `ResampleCurveAtSevenths`) was removed as an unconfirmed guess (see
  "Removed: y1..y5 and curve7") — but that exact `0xAB` `0x01`-`0x06`
  selector range was later confirmed real, as Pedal Feel's own per-node X
  position (`InputCurveX`, see [Pedal Feel node X position]
  (#pedal-feel-node-x-position)), which is a plausible match for
  `stroke_curve` on its face (position-along-travel, mm-scale) — still
  unconfirmed against this specific PitHouse-export field until a capture
  ties the two together.

## Source-of-truth files in this repo

- Protocol primitives — [`Protocol/MBooster/MozaMBoosterProtocol.cs`](../../../Protocol/MBooster/MozaMBoosterProtocol.cs)
- Effect synthesis — [`Devices/MBooster/MBoosterEffectSynthesizer.cs`](../../../Devices/MBooster/MBoosterEffectSynthesizer.cs)
- Settings types — [`Devices/MBooster/MBoosterTypes.cs`](../../../Devices/MBooster/MBoosterTypes.cs)
- Per-device controller — [`Devices/MBooster/MBoosterDeviceController.cs`](../../../Devices/MBooster/MBoosterDeviceController.cs)
- 50 Hz effect worker — [`Devices/MBooster/MBoosterEffectWorker.cs`](../../../Devices/MBooster/MBoosterEffectWorker.cs)
- Multi-device registry — [`Devices/MBooster/MozaMBoosterRegistry.cs`](../../../Devices/MBooster/MozaMBoosterRegistry.cs)
- Calibration routines — [`Devices/MBooster/MBoosterCalibrationRunner.cs`](../../../Devices/MBooster/MBoosterCalibrationRunner.cs), UI in [`UI/Devices/MBooster/MBoosterSettingsPanel.Cal.cs`](../../../UI/Devices/MBooster/MBoosterSettingsPanel.Cal.cs)
- Automatic bite point — [`Plugin/AzomPlugin.MBoosterAutoBiteFeel.cs`](../../../Plugin/AzomPlugin.MBoosterAutoBiteFeel.cs), template and settings in [`Devices/MBooster/MBoosterAutoBiteFeel.cs`](../../../Devices/MBooster/MBoosterAutoBiteFeel.cs), map in [`Devices/MBooster/MBoosterBitePointPedalMap.cs`](../../../Devices/MBooster/MBoosterBitePointPedalMap.cs), UI in [`UI/Devices/MBooster/MBoosterSettingsPanel.AutoBite.cs`](../../../UI/Devices/MBooster/MBoosterSettingsPanel.AutoBite.cs)
- Segment effects — model and settings in [`Devices/MBooster/MBoosterSegmentFeel.cs`](../../../Devices/MBooster/MBoosterSegmentFeel.cs), UI in [`UI/Devices/MBooster/MBoosterSettingsPanel.SegmentEffects.cs`](../../../UI/Devices/MBooster/MBoosterSettingsPanel.SegmentEffects.cs), tests in [`tests/unit/SegmentFeelTests.cs`](../../../tests/unit/SegmentFeelTests.cs)
- Byte-exact frame expectations — [`tools/cmd-frame-mbooster-cal.txt`](../../../tools/cmd-frame-mbooster-cal.txt), checked with [`tools/cmd-frame`](../../../tools/cmd-frame) (`tools/cmd-frame --check tools/cmd-frame-mbooster-cal.txt`)
- HID extension — [`Protocol/Hid/MozaHidReader.cs`](../../../Protocol/Hid/MozaHidReader.cs) (`MozaHidClass.MBooster` path)
- Profile storage — [`Settings/DeviceProfiles/MozaMBoosterDeviceProfile.cs`](../../../Settings/DeviceProfiles/MozaMBoosterDeviceProfile.cs) (`MBoosterSettings` dict)
- UI tab — [`UI/Pane/SettingsControl.xaml`](../../../UI/Pane/SettingsControl.xaml) (`MBoosterTab`) + handlers in `SettingsControl.xaml.cs` under "mBooster tab — multi-device"
- PitHouse preset import — [`UI/Import/PitHousePedalsMapper.cs`](../../../UI/Import/PitHousePedalsMapper.cs) (mBooster) + [`UI/Import/PitHouseCrpPedalsMapper.cs`](../../../UI/Import/PitHouseCrpPedalsMapper.cs) (CRP/SRP) + wizard [`UI/Import/PitHouseImportDialog.xaml.cs`](../../../UI/Import/PitHouseImportDialog.xaml.cs)
