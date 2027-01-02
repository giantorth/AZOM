### Session 0x04 device → host root directory listing (2025-11 firmware)

> **2025-11 firmware.** 53-byte prefix + 176B trailing tail (not zlib). Capture: `automobilista2-wheel-connect-dash-change.pcapng`. See [`../FIRMWARE.md`](../FIRMWARE.md) for the firmware-era matrix.

Shortly after session 0x04 opens, device pushes filesystem root listing so host can see what's on wheel before choosing to re-upload. Envelope **differs from session 0x09** — a 53-byte prefix precedes the zlib stream (verified 2026-04-22 by decoding `automobilista2-wheel-connect-dash-change.pcapng`):

```
0a                          subtype tag
<size:u32 LE>               bytes after this field            d5 00 00 00 = 213
<pathlen:u32 BE>            path length in bytes              00 00 00 14 = 20
<path: UTF-16BE>            "/home/root"
ff ff ff ff ff ff ff ff
<request id: 8 B>           copied from the host's type=0x08 probe
<bloblen:u32 BE>            bytes after this field            00 00 00 a9 = 169
<uncompressed:u32 LE>       size of the JSON below            88 01 00 00 = 392
<zlib stream>               the JSON listing
```

Decoded JSON body:

```json
{"children":[{"children":[],"createTime":-28800000,"fileSize":0,"md5":"d41d8cd98f00b204e9800998ecf8427e","modifyTime":1755251038000,"name":"temp"}],"createTime":-28800000,"fileSize":0,"md5":"","modifyTime":1755251038000,"name":"root"}
```

Children nest recursively. `createTime` of `-28800000` (–8 h in ms) is UTC epoch offset marker wheel firmware ships with. The lengths check out on 12 captures. An earlier reading of `a9 88 01 00` as one number (100,521, guessed to be storage) straddled the two length fields; storage is [`kind=16`](../sessions/session-0x02-ff-init.md#kind16--display-storage-b2h-only).

After each upload (and on initial connection), wheel pushes the listing on session 0x04 using this wrapper. Plugin reassembles via second `SessionDataReassembler` instance (`_session04Inbox`), decompresses JSON, logs child count. `_session04DirListingRefreshed` flips true on each complete listing.

**Earlier doc incorrectly claimed "same 9-byte envelope as configJson" for this message.** That shape decoded to garbage for the plugin-side parser; decompression succeeded only when the 53-byte prefix was stripped first. Sim now builds this envelope correctly (see `build_session04_dir_listing` in `sim/wheel_sim.py`, 2026-04-22).
