### Session open frames

> **Concurrent session map differs by firmware era** — 2025-11 (VGS, CSP, older displays) vs 2026-04+ (KS Pro). Both documented inline below. See [`../FIRMWARE.md`](../FIRMWARE.md) for the firmware-era matrix.

**Host-initiated (type=0x81, 4-byte payload):**
```
7E 0A 43 17 7C 00 [session] 81 [port_lo] [port_hi] [port_lo] [port_hi] FD 02 [checksum]
                   └─chunk ID   └─seq(LE)=port       └─session_id(LE)   └─window=765
```

Pithouse opens **two sessions simultaneously** (0x01 and 0x02) in same USB packet. Wheel responds with `fc:00` acks for both. The `fc:00` session bytes in steady state track **session ack protocol** (incrementing ack_seq for each 7c:00 data chunk received), NOT telemetry flag byte.

**A missing fc:00 on the 0x01 open does not mean 0x01 is closed (seen on a W13 display wheel, bundle `RRG9T829`; the session layer is common to dashboard wheels).** After the narrow 0x01–0x03 closes went unacked, both opens of 0x01 drew `c3 71 fc 23 xx 01 00` instead of `fc 00 01`. 0x02 acked normally. The wheel still used 0x01: it fc:00-acked host chunks there and pushed its catalog, kind=10/16 and the kind=14 log reply on it. Unacked wheel data is resent as the whole pending queue every ~1 s for 10 rounds, then dropped. Newly queued records stay in later rounds, so the batch grows (27→36 chunks seen). The host must ack every session it transmits on, whether or not the open was acked. The plugin keys inbound acks on `EffectiveMgmtPort` (0x01 fallback) for this.

**Device-initiated (type=0x81, 6-byte payload):**

Device opens sessions 0x04, 0x06, 0x08, 0x09, 0x0A with 6-byte form (not 4-byte host form):

```
7E 0A C3 71 7C 00 [session] 81 [port_lo] [port_hi] [port_lo] [port_hi] FD 02 [cksum]
```

Port field duplicated (observed every device-initiated open across 4 captures). `port` equals session byte for every device-opened session (0x04→4, 0x06→6, 0x08→8, 0x09→9, 0x0A→10). `FD 02` trailer constant.

### Session close frame

Type=0x00 end marker: **6-byte payload**: `7C 00 [session] 00 [ack_lo] [ack_hi]` (ack_seq may be zero when reclaiming stale session). Length byte must equal 6. A 4-byte payload advertised as length 6 causes wheel (and `sim/wheel_sim.py`) to over-read into next frame and de-sync.

### Host-side stale-session reclamation (cold start vs reload)

The host emits a burst of type=0x00 close frames at startup to reclaim
any sessions left open by a prior host process. Range depends on whether
this is a **cold start in a fresh OS process** or a **plugin reload
within the same SimHub process** (game-switch via the plugin's
persistent-wire pattern):

- **Cold start** → narrow close `0x01..0x03` first, PLUS a forced `0x09`
  close when the host has no cached configJson dashboard list (re-triggers
  the wheel's list push). The wide `0x04..0x0A` close is escalated only
  when both session opens stay silent through the 20 s bring-up wait: an
  ENGAGED wheel force-reloads its current dashboard on a wide close, and
  the large radar/track-map dash hard-faults the display firmware on that
  reload (full MOZA-logo reboot), so the destructive sweep is reserved for
  a wheel whose display demonstrably isn't up. (The plugin briefly shipped
  an unconditional wide close on cold start — see git history.) When a
  narrow close draws an ack, the host must additionally observe the
  silence interlock below before re-opening.

- **Plugin reload mid-SimHub** (persistent wire reuse) → close `0x01..0x03`
  only. Wheel-managed `0x04..0x0A` are intentionally left intact so the
  configJson handshake (sess=0x09 / 0x0a — see [`compressed-0x09-0x0a.md`](compressed-0x09-0x0a.md))
  stays bound; if the host closed those on every game switch the wheel
  would need to re-emit its full configJson burst and the dashboard
  would re-render. PitHouse matches this pattern — captures show no
  host close-burst on game switches.

`TryCloseSession(session, 500ms)` waits up to 500 ms for the wheel's
fc:00 close-ack before moving on; an ack timeout is non-fatal and the
host proceeds to the open phase regardless. The window (and
`TryOpenSession`'s) starts when the frame is **written to the port**, not
when it is queued — see the queued-close evidence below. The wheel reliably acks
close frames for sessions it considers open and does not ack closes
for sessions it considers closed — which makes the close-ack a stale-state
detector: at a point where this host process has opened nothing yet, an
acked close proves the wheel still holds session state from a prior host
instance.

An unacked close is not silent on the display side: MOZADash logs each one as
a rejected connect request, followed by the frame header and the 3 payload bytes it read:

```
connect error: request_syn_t: invalid data size.
7c0001 000000
```

(`7c0002` / `7c0003` for the other sessions.) This is benign — in the bundles
it is followed, after the host's opens, by `SERVERCONNECTED true` and
`[TileMap] client created`. Across 35 bug bundles every such line maps to a
host close frame within ~4 s; none appeared without one.

### Close-ack ≠ teardown: the ~11 s silence interlock

An fc:00 close-ack means the wheel *accepted* the close for a session it
considers open — it does **not** mean the session was torn down. The wheel
retires the instance only after the host's **session layer goes quiet for
~11 s** (the same interlock as the sess=0x09 dashboard-binding state;
wire-verified 2026-05-08: reopen cycles failing at 8.4 s of silence,
working at 13.9 s). Host session-layer traffic during that window —
including the host **acking the stale instance's keepalives** — defers the
teardown.

Re-opening before teardown completes lands on the **stale instance**. It
acks the open (and later closes) normally, but never re-initializes: its
keepalive seq **continues the pre-close numbering**, and it never emits the
engagement stream — no device-init of 0x09/0x05, no configJson state, no
type-04 slot record on sess=0x02. Telemetry writes are accepted and acked
while the display never binds: a silent, indefinitely-stable wedge.

Evidence (CS-Pro diagnostics bundle 2026-07-21, W17 display): a cold start
shortly after an unclean SimHub exit found sess=0x02/0x05/0x09 still alive
from the dead process (0x02 keepalives at seq=68). The 0x02 close was acked
(`fc 00 02 07 00`) and the re-open ~500 ms later was acked too — yet the
0x02 keepalives continued seq=69, 70, … every ~3.6 s for 10.5 min with zero
data records; sess=0x09 never device-inited across 10 nudge rounds, no
configJson state, no slot report. The manual telemetry off/on (close →
10.4 s host silence → close, all silent now → open) then produced a fresh
sess=0x02 starting at seq=6 carrying the kind=7 identity blob, kind=5
handshake response and type-04 slot record within 2 s of the open.

Evidence (W18 bundle C2PFR74Y, SimHub start right after a plugin update) —
**partial** staleness, plus a host queue that hid it:

- Before the host sent any session frame the wheel was already pushing
  keepalives on 0x01 (seq 0x1d) and 0x09 (seq 0xa9).
- The host's closes sat 2.8–3.5 s in its paced send FIFO behind the
  connect-time settings/LED burst, so every 500 ms window expired before the
  frame was sent and the settle never ran. On the wire the wheel acked the
  0x01 close (`fc 00 01 0e 00`) and the 0x09 close (`fc 00 09 4c 00`) ~8 ms
  after each; 0x02/0x03 closes drew nothing.
- The 0x01 close-ack landed inside the 0x01 open's window and was taken as
  the open-ack. The real open-ack was the same `fc 00 01 0e 00`, and the
  0x01/0x09 keepalives carried on (0x1e…0x21, 0xaa…0xae): both stale.
- 0x02 opened **fresh** (`fc 00 02 02 00`, then seq 6 identity blob and
  type-04 slot record). The display never logged `SERVERCONNECTED true`
  and showed zeros for 90 min while the wheel acked every tier-def and
  value frame.

Wire tells for host implementations:

- **Close acked while this host has opened nothing yet** ⇒ stale wheel
  state. Hold ~11 s of session-layer silence (send nothing, ack nothing),
  then close again (expect silence) and open fresh.
- **Against a clean wheel every close times out** — the same bundle's
  post-silence close burst drew zero acks and engaged instantly.
- **Keepalive seq continuity across a close/open cycle** is the definitive
  stale-instance indicator on a capture.
- **Time close/open ack windows from the wire**, not from a host send
  queue: a queued close that "times out" reads as a clean wheel, and its
  late ack is indistinguishable from the next open-ack on that session.

The plugin implements this as the stale-session settle in
`SessionLifecycle.ProbeAndOpenSessions` (acked close → 11 s silent hold
with inbound-chunk acks suppressed → re-close → open), with the close/open
ack windows started at wire time (`SendAndAwaitWire` over
`MozaSerialConnection.SendTracked`, which keeps FIFO order), plus a
`DisplayWatchdog` verdict for the already-wedged signature (catalog
present; sess=0x09 never device-inited across the retry budget; no
configJson state; no slot ever reported) that escalates through the
Stop → silence → Start recovery cycle. The watchdog signature does not
cover partial staleness with a fresh 0x02 (a slot is reported), so the
close-ack settle is the only guard there.

### Plugin-side gating: don't emit close frames at all if the dashboard
pipeline never ran

`CloseHostSessions()` (called from the plugin's `TelemetrySender.Stop()`
to clean-close `0x01..0x03` on shutdown / reload) is additionally gated
on `AzomPlugin.ShouldDriveDashboard()`. When the wheel is known to have
no display (`WheelModelInfo.HasDisplay == false` — `CS V2.1`, `KS`,
`GS V2P`, `TSW`, `RS V2`, original `CS`), the host never opened sessions
`0x01..0x03` in the first place, and emitting closes for them just adds
noise on group `0x43 dev=0x17`. The screenless wheel's command parser
was observed to mis-handle the unexpected session-control frames and
park into a half-engaged state where settings reads timed out — see the
"Screenless wheel session traffic" note in
[`../devices/wheel-0x17.md`](../devices/wheel-0x17.md) if added (or
file under `findings/` per project convention).

### Port / session-byte allocation

**2026-04 firmware (old):** global monotonic counter shared between host and wheel. Host picks low numbers (1, 2, 3...), wheel picks its own (6, 8, 9...). Next host allocation accounts for wheel-allocated ports. Counter resets on wheel power cycle.

Observed session opens in `moza-startup.json` (2026-04-12):

| Time | Source | Session byte | Port (payload) | Notes |
|------|--------|-------------|----------------|-------|
| 8.756s | Host | 0x01 | 0x0001 | First host session (mgmt/upload) |
| 8.756s | Host | 0x02 | 0x0002 | Second host session (telemetry config) |
| 11.102s | Wheel | 0x08 | 0x0008 | Wheel-initiated keepalive |
| 11.102s | Wheel | 0x09 | 0x0009 | Wheel-initiated configJson RPC |
| 11.187s | Host | 0x03 | 0x000a | Third host session — port 10, not 3! |
| 11.894s | Wheel | 0x06 | 0x0006 | Wheel-initiated keepalive |

**Session byte** (chunk header) and **port number** (payload) different for session 0x03 — session byte is host-local identifier, port is globally allocated.

**2025-11 firmware:** global counter observation **no longer holds**. From `automobilista2-wheel-connect-dash-change.pcapng`: host opens session 0x03 with port 0x0003 (not 0x000a as in 2026-04). Session byte and port now match for every session, both sides. Device-opened sessions 0x04/0x06/0x08/0x09/0x0A all use `port == session`. Implementations should not assume wheel-side port allocation; use `port == session` for everything.

### Concurrent session map

Up to 11 concurrent sessions. Session role depends on firmware generation —
KS Pro (2026-04+) reshuffled the map. Confirmed across captures
(moza-startup, connect-wheel-start-game, moza-unplug-plug-wheel-to-base,
automobilista2-wheel-connect-dash-change, ksp/mozahubstartup,
ksp/putOnWheelAndOpenPitHouse):

#### 2025-11 firmware (VGS, CSP, older displays)

| Session | Opened by | Role | Description |
|---------|-----------|------|-------------|
| 0x01 | **host** | Management | Wheel identity / log push; `0xFF`-prefixed messages |
| 0x02 | **host** | Telemetry | Tier definition, FF-prefixed settings push |
| 0x03 | **host** | Aux config | Tile-server state push host → dev (12-byte envelope, zlib) |
| 0x04 | **device** | **File transfer** | Bidirectional: host uploads `.mzdash`; device sends root directory listing |
| 0x06 | device | Keepalive | Alternating directions, ~3.4s |
| 0x08 | device | Keepalive | Alternating directions, ~3.4s |
| 0x09 | device | **configJson Schema A** | Device pushes Schema A snapshot; host responds with canonical list |
| 0x0A | device | Keepalive + RPC + Schema B deltas + tile-server mirror | Multi-purpose; same envelope (9-byte) for state push delta + RPC; also dev→host tile-server mirror with 12-byte envelope |

#### 2026-04+ firmware (KS Pro)

| Session | Opened by | Role | Description |
|---------|-----------|------|-------------|
| 0x01 | host | **Channel catalog + tier-def + string values** | Typed sub-msg framing: wheel announces per-dashboard channel catalog (`type=0x04`, URL→idx), host sends tier-defs (`type=0x01`, idx → compression/width quads), host pushes string-channel values out-of-band (`type=0x05`, ASCII), mutual seq acks (`type=0x06`). Distinct protocol from sess=0x02 — see [`session-0x01-channel-protocol.md`](session-0x01-channel-protocol.md). Also carries the display's own application log dev→host as the zlib'd UTF-16BE kind=14 payload, pulled by the host's kind=14 request and acked with kind=15 — see [`session-0x02-ff-init.md`](session-0x02-ff-init.md) § Device log pull. |
| 0x02 | host | Telemetry handshake + master catalog | FF-record protocol: init nonce / FFB property catalog (kind=11), kind=8 master channel-name catalog (PitHouse-side full list). kind=14/15 (device log pull) appear here too, but the payloads come back on sess=0x01. **Does not duplicate** the sess=0x01 tier-def — that is exclusively on sess=0x01 in current firmware. |
| 0x03 | host | **UNUSED** | Open frames + 4-byte zero keepalives only — reserved but no payload (older firmware's tile-server channel) |
| 0x04 | host (also device on dir-listing) | **Tile-server push host→dev** + dir-listing reply dev→host | Multi-purpose by direction. Host→dev sends 12-byte envelope tile-server JSON (relocated from 0x03) — but KS Pro display does NOT render a map UI in PitHouse, so this push is a mozahub-side no-op. Dev→host serves 8-byte-header dir-listing replies for `/home/root` queries. |
| 0x05 | device (host on uploads) | **File transfer** | Host uploads `.mzdash` + content-addressed PNG dependencies via type=0x02/0x03 sub-msgs (multi-file bundle, not a single-file transfer — see [`../dashboard-upload/sess05-bundle-contents.md`](../dashboard-upload/sess05-bundle-contents.md)). Replaces 0x04 in the upload role on KS Pro. b2h on sess=0x05 is empty on current PitHouse — wheel acks land on linked sessions (not yet decoded). |
| 0x06, 0x07, 0x08 | both | Reserved keepalive | Open + 4-byte zero only — channels held but unused |
| 0x09 | device | **UNUSED** | Open frames + 4-byte zero keepalives only — used for state push in older firmware, now empty |
| 0x0A | device | **configJson Schema A snapshot + Schema B deltas + RPC** | All wheel-state traffic consolidated here. Same 9-byte envelope. Snapshot once at connect; deltas after FS mutations. Host RPC calls (`configJson()`, `completelyRemove()`, reset) on this session too. |
| 0x0B | device | **Tile-server mirror dev→host** | Wheel echoes its own tile-server state via 12-byte envelope (relocated from 0x0a in older firmware). `root: "/home/moza/resource/tile_map/"`. KS Pro emits the mirror even though the display lacks a map UI — sim/plugin can ignore. |

Verified 2026-04-26 in
[usb-capture/ksp-deep-investigation-plan.md § Findings](../../../usb-capture/ksp-deep-investigation-plan.md).
Plugin / sim must select session per detected firmware — sending state push
on 0x09 to a KS Pro wheel reaches a session that is reserved-but-unused, and
PitHouse never sees the push.

**Opening order** (cold-start captures):
1. Host opens 0x01, 0x02 (mgmt + telemetry) within ~1 ms of each other (t=0).
2. Host opens 0x03 ~150–450 ms later (port 0x03 new firmware; port 0x0a older).
3. Device opens 0x04, 0x06 ~40–400 ms after host 0x02.
4. Device opens 0x08, 0x09 ~1.5–2.5 s later (retransmitted every 1 s up to 3 tries until host ACKs).
5. Device opens 0x0A last, variably (t=38s or later).

**Sessions 0x08 and 0x09 are retransmitted** until host sends `fc:00` ack. Real wheel sends each up to 3 times at 1 s intervals. Sim implementations should do same if host doesn't ACK immediately.

### Hot-attach: wait for display before opening sessions

The opening order above assumes the wheel is already booted when the host opens its sessions. **Hot-attach (wheel clipped onto a running host)** has very different timing: the wheel MCU answers settings reads ~immediately but its **display sub-device takes ~20 s to boot**, and the wheel silently drops every `7c:00 type=0x81` open frame addressed to its display channel during that window. A host that opens 0x01/0x02 on first wheel-MCU response (e.g. a `wheel-telemetry-mode` read returning a valid frame) gets no fc:00 acks and no subsequent device-initiated open of 0x04/0x06/0x08/0x09/0x0a — the wheel never engaged from its own side, so the dashboard renders locally with zero channel data.

Hosts should defer the sess=0x01/0x02 open burst until the display sub-device identity probe completes (`87 "<display name>"` response on `0x43 dev=0x17`, or any of the parallel HW/FW/MCU-UID responses). See [`../identity/display-sub-device.md`](../identity/display-sub-device.md) and [`../startup-timeline.md`](../startup-timeline.md) for the full timing breakdown and the plugin's gating hook.

### Session roles are assigned per open — re-learn them every cycle

Which of the two host sessions carries the channel catalog + END (the
tier-def session) and which carries the identity blob / type-04 slot record /
FF records (the mirror) is decided by the wheel at each open, not by the
session number, and the **same wheel can swap them between cycles**.
Bundle `5NDCADWR` (W17 on CS-Pro, 2026-10-11, host opened 0x01 then 0x02
~10 ms apart both times):

| Cycle | sess 0x01 first chunks | sess 0x02 first chunks | Form |
|-------|------------------------|------------------------|------|
| 11:45 first start, display long booted | `07` identity blob, `01 51…`, `05 00`, `04` slot=12, `06 04` END stub | `ff 00 00 00 ff`, `03 04 … 01`, `04` URL records ×23, `06 04 … 17` END=23 | B (catalog on 0x02) |
| 12:35 after KS → W17 rim hot-swap (display booted 21 s earlier) | `ff 00 00 00 ff`, `03 04 … 01`, then URL records ×23 + END=23 at +2.9 s | `07` identity blob, `01 51…`, `05 00`, `04` slot=0, `06 04` END stub | A (catalog on 0x01) |

A host that reuses the previous cycle's roles sends the tier-def and FF-init
to the wrong sessions. In that bundle the wheel then (a) pushed its catalog
on 0x01, (b) sent one type-00 CLOSE for 0x02 1.8 s after the tier-def it had
received there, (c) re-sent `06 04 00 00 00 17 00 00 00` on 0x01 once per
second for the rest of the capture, and (d) never echoed the host's kind=4
nor sent the `03 04 00 00 00 02 00 00 00` record it had sent 14 ms after the
accepted tier-def in the 11:45 cycle. Transport-level fc:00 acks continued on
both sessions throughout, including on the closed 0x02, so acks prove
nothing about binding. The plugin clears its per-session catalog/END memory
in `ChannelCatalogParser.ClearBuffer` on every `StartInner` and waits for the
wheel's fresh advertisement before the FF-init, and `DisplayWatchdog` treats
a wheel-initiated CLOSE of the session the last tier-def rode (within 10 s of
it) as a reject and restarts.

### Host suspend/resume: the wheel drops every session

Bundle R692HKVC (W17 on CS-Pro, Linux/Wine host, 8.5 h suspend) has a rolling
capture starting at the resume:

- ~100 ms after resume the wheel sends a type=0x81 device-init on sess=0x05
  (`7c 00 05 81 05 00 05 00 fd 02`) with no host session frame before it,
  then pushes data on 0x05.
- From then on: no data chunk and no fc:00 ack on 0x01, 0x02 or 0x09. Host
  retransmits of the device-log request on 0x01 (every ~2 s) and of the
  configJson reply on 0x09 went unanswered for 90 s, until a manual telemetry
  toggle. Meanwhile the wheel kept answering group-0x40 polls and `7c:23`
  frames.
- Bundles 4REJAM5Y and TV3W1RJS show the same: a seq restart on sess=0x05
  after every resume (including a 47 s freeze), then silent core sessions
  (TV3W1RJS: 19.7 h). The toggle (Stop → ~11 s silence → fresh opens)
  always recovered it.
- The 0x05 device-init answers the host's periodic display-config pair
  `7C 27 0F 80 05 00 03 00 FE 01` + `7C 23 46 80 07 00 05 00 FE 01` — the
  same port-open + FT-activate pair `SendFileTransferActivate` uses. In
  these captures the wheel device-inited 0x05 once after each host session
  open, and once after each resume.

Plugin: the sender tick (`OnTimerElapsedInner`) compares wall-clock time with
the previous tick before emitting anything. A gap of at least
`SilenceGate.StopReopenSilenceMs` (11 s) with sessions open means the host
slept or froze, so `RestartAfterHostSleep` runs a warm `RestartForSwitch`
(Stop → Start, the telemetry toggle) and `StartInner` skips the silence wait:
the sleep already was that silence. If the wheel did keep a session, it acks
`ProbeAndOpenSessions`' close and the stale-session settle (above) holds the
11 s before the opens.
