## Other periodic commands

### Group 0x0E parameter table reader / debug console (host → devices 0x12/0x13/0x15/0x17, ~9 Hz)

Pithouse sends 158 per session. Host reads EEPROM parameters sequentially and receives firmware debug log output.

**Request format:** `7E 03 0E [device] 00 [table] [index] [checksum]`
- `table`: EEPROM table number (0x00 = base config, 0x01 = alt)
- `index`: parameter index, incremented sequentially (0x01, 0x03, 0x04, ...)

**Response format (group 0x8E):**
- **Parameter values** (cmd=00:00, n=7): `[index] 00 00 [value bytes]` — stored parameter at index
- **Debug log text** (cmd=05:xx, variable length): ASCII firmware log output, e.g.:
  - `"RFloss[avg:0.00000%] recvGap[avg:4.25699ms]"` — NRF radio stats
  - `"INFO]param_manage.c:340 Table 2, Param 43 Written: 0"` — EEPROM write confirmation

  A line longer than one frame is split across consecutive frames, about 60 bytes
  each from a `0x71` rim and 24 from the original CS behind the R21 V2's NRF quick
  release (`0x51`). Only the last chunk ends in `\n`. A lost last chunk shows up as
  the next `[INFO]`/`[ERRO]` line starting with no `\n` before it. The plugin joins
  chunks per source before matching anything (`FirmwareDebugLog.RecordFrame`).
  Sources by raw device byte: `0x21` main, `0x31` base/motor, `0x41` dash, `0x71` /
  `0x51` wheel, `0x91` pedals, `0xB1` handbrake.

Debug log entries confirm `0x40/1E` channel config commands write to EEPROM. Diagnostic only — **not required for telemetry**.

> The MOZA Motion Controller (motion platform, separate USB device PID `0x2000`) is the heaviest user of this group seen so far: it narrates every mode change, port map, error and fault dump as `cmd=05` ASCII lines from the controller *and* from each actuator, and Motion Manager sweeps `00 00 [idx]` registers on all of them at ~1 Hz. Same frame shapes as here; catalog in [`../motion/firmware-log-0x0E.md`](../motion/firmware-log-0x0E.md).

Starts ~1s after session opens. Per-device targeting is **setup-dependent**: on the R5 `extreme_dogging` capture Pithouse polls base (0x12), wheel (0x17, 68 frames) and pedals (0x13); on the R9 + bare-"CS" capture (`cs v2(1).pcapng`) it polls `0x0E` **only on the base** (`0e12`/`0e13`) and sends **zero** `0e17` to the wheel. On the R21 V2 + bare "CS" (herve069, CS at `0x15`) it does poll the wheel: two passes over `00 00 01`–`00 00 14`, `00 01 2c`–`00 01 40`, `00 01 90`–`00 01 91` and `00 0f a0`–`00 0f ba` (70 reads), all answered with no read failures logged. The values are not all unset: 19 `FFFFFFFF`, 26 `00008000`, zeros, and small numbers in the `00 0f ..` block, five of which changed between passes (`0f a1`, `0f a3`, `0f ab`, `0f ad`, `0f ae`).

**Wheel poll removed from the plugin (do not re-add to 0x17).** The plugin briefly sent a fixed wheel param poll `7E 03 0E 17 00 00 01` every ~5 s, added as a presumed keepalive. It was removed because:
- The response is always the unset sentinel — `8E 71 00 00 01 FF FF FF FF` (index 01 → value `0xFFFFFFFF`); the bare-"CS" rim has these param tables unprovisioned, so no useful data ever comes back. (Pithouse on R5 sweeps indices 01..06+, all `FF FF FF FF`.)
- Pithouse does **not** poll the wheel's param manager on the matching R9 rig, so it isn't load-bearing there. (On the R21 V2 rig it does, without failures; the plugin still doesn't.)
- Group `0x0E` is the param-manager channel (`param_manage.c`) — the same code that emits the legacy-"CS" `Table 8: Failed to Read Parameter` storm (see [`../devices/wheel-0x17.md`](../devices/wheel-0x17.md)); poking it on the wheel is at best pointless and at worst implicated in that storm.

**A second, accidental `0x0E` emitter also existed and is now gone.** Twelve slots of
the telemetry widget-poll cycle (`TelemetrySender.SendOneWidgetPoll`) were written to
probe `0x0E` on devs `0x12`/`0x13`/`0x17`/`0x19`, but never did: the slot's
`byte dev = (byte)(s / 3 switch { 0 => 0x12, … })` parses as `s / (3 switch { … })`,
i.e. `s / 25`, which is `0` for every slot — so all twelve addressed **device `0x00`**
and the `cmd` ternary chain fell through to its `0x13` default. An audit of 35
diagnostic bundles (`tools/poll-audit`) found exactly three distinct frames on the wire
— `0e 00 ǀ 00 00`, `0e 00 ǀ 00 01`, `0e 00 ǀ 00 13`, ~241 of each — and none of the
twelve intended ones. The block was **deleted rather than repaired**, for the same
reasons as the wheel poll above: repairing it would start sending `0e`→`0x17` traffic
this plugin has never actually emitted, on the channel implicated in the storm.

The base/pedal `0x0E` polls are unaffected; the plugin keeps the base alive via its group-`0x40` `StatusPollCommands`.

Short-form host poll also sent ~1 Hz to device 0x13: 3-byte payload `00 01 XX` with 16-bit BE countdown counter starting at 0x013A (314). Base echoes back + 4 unknown bytes.

### Unsolicited error-code reports (`0E [dev] 03 …`, device → host)

While a device has an active error it re-sends `0E [dev] 03 [code hi] [code lo] 00 01` every 1–2 s, unprompted (raw group `0x0E`, no reply bit), alongside the one-off `[ERRO]diag_svr_event.c:86 error_code N occurs` log line. Byte 3 was `00` in every capture, so whether the code is 16-bit or byte 4 alone is open; the trailing `00 01` is undecoded.

| Source | Code | Meaning | Evidence |
|---|---|---|---|
| wheel (`0x71` / `0x51`) | 30 (`1E`) | Table 8 param-store overwrite on the original CS | 1RHCD7NJ (`0x71`, R9), 81MY0VMA (`0x51`, R21 V2, every ~1.6 s for the whole capture); Pit House labels it an error unsupported in CS |
| wheel (`0x71`) | 51 (`33`) | paddle calibration rejected | 1TYJZ6T7 (W17) |
| main (`0x21`) | 40 / 41 / 42 (`28`–`2A`) | throttle / brake / clutch angle sensor not connected (the base's virtual pedal) | 81MY0VMA, all three every ~1.9 s; the same codes and meanings in Pit House's controller-error log for that R21. Benign |
| base (`0x31`) | 148 (`94`) | motor parameter-initialisation checksum error (Pit House's motor-error log, `DeviceId[3]`) | Re-sent alongside 40–42 on the R21 V2 in 81MY0VMA / ZKHHTA9M / V0SM548S and on the R9 in FJJK8BX7 / 1RHCD7NJ. That R21's Pit House motor log has it 27 times since 2026-05-30. No effect seen |

Plugin: `FirmwareDebugLog.RecordFrame` counts them per source and code for the Diagnostics "Error codes reported" list. A report from the locked wheel also counts as wheel liveness, and a live wheel error 30 holds persistent wheel writes (see [`../devices/wheel-0x17.md`](../devices/wheel-0x17.md) § Legacy "CS").
