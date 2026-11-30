#!/usr/bin/env python3
"""Check the FSR1 group-0x42 sub-header against the per-field invalid-mask model.

Model: payload[1:3] (b1:b2) is a big-endian u16; bit N set = the record's encoder
input N has no value and the wheel draws "-" for it. Inputs are numbered in wire
order, one per scalar field; a tyre pack and the light bundle are one input each,
GearDrsErs is three (gear, DRS, ERS), a Compact<4,4> nibble pair two. Mirrors
Fsr1DashboardCatalog's MaskBit numbering.

For every (record type, header) a PitHouse capture streams, prints each set bit's
input and the distinct values its bits carried. An invalid input should hold one
constant (0, or a fixed placeholder); VARIES marks a counterexample.

Usage: tools/fsr1-header-mask-check.py <capture.pcapng> [...]
"""
from __future__ import annotations
import collections, struct, sys
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO / "usb-capture"))
sys.path.insert(0, str(REPO / "tools"))
from extract_moza_frames import (  # noqa: E402
    PCAPNG_BLOCK_EPB, iter_pcapng_blocks, parse_usbpcap_payload,
)
from moza_wire import scan_moza_frames_checked  # noqa: E402

# Field widths in bytes; GDE / NIB expand to sub-byte inputs of one byte.
GDE, NIB = "gde", "nib"


def layout(*spec):
    """[(name, width)] → [(input name, absolute payload bit, bit count)] in mask order."""
    out, byte = [], 5
    for name, w in spec:
        b = byte * 8
        if w == GDE:
            out += [(name + ".gear", b, 4), (name + ".drs", b + 6, 1), (name + ".ers", b + 4, 2)]
            byte += 1
        elif w == NIB:
            a, c = name.split("/")
            out += [(a, b, 4), (c, b + 4, 4)]
            byte += 1
        else:
            out.append((name, b, w * 8))
            byte += w
    return out


INPUTS = {
    0x01: layout(("tti", 5), ("clt", 3), ("frl", 2), ("fsl", 2), ("spd", 2), ("pos", 1), ("lap", 1),
                 ("ersR", 1), ("ersD", 1), ("ersH", 1), ("gde", GDE)),
    0x02: layout(("btFL", 2), ("btFR", 2), ("btRL", 2), ("btRR", 2), ("spd", 2), ("fuel", 1), ("ersR", 1),
                 ("gde", GDE)),
    0x03: layout(("spd", 2), ("twFL", 1), ("twFR", 1), ("twRL", 1), ("twRR", 1), ("dmgFLwing", 1),
                 ("dmgFRwing", 1), ("dmgICE", 1), ("dmgGbx", 1), ("dmgRwing", 1), ("ersR", 1), ("fuel", 1),
                 ("gde", GDE)),
    0x04: layout(("clt", 3), ("llt", 3), ("blt", 3), ("spd", 2), ("rpm", 2), ("maxRpm", 2), ("ersR", 1),
                 ("fuel", 1), ("gde", GDE)),
    0x05: layout(("clt", 3), ("llt", 3), ("blt", 3), ("spd", 2), ("twFL", 1), ("twFR", 1), ("twRL", 1),
                 ("twRR", 1), ("pos", 1), ("cars", 1), ("lap", 1), ("laps", 1), ("gear", 1)),
    0x06: layout(("clt", 3), ("llt", 3), ("blt", 3), ("gap", 3), ("spd", 2), ("rpm", 2), ("pos", 1),
                 ("fuel", 1), ("ersR", 1), ("gde", GDE)),
    0x08: layout(("tti", 5), ("tto", 5), ("btFL", 2), ("btFR", 2), ("btRL", 2), ("btRR", 2)),
    0x09: layout(("clt", 3), ("llt", 3), ("blt", 3), ("gap", 3), ("spd", 2), ("pos", 1), ("ersR", 1),
                 ("tc", 1), ("abs", 1), ("gear", 1)),
    0x0b: layout(("llt", 3), ("blt", 3), ("fuelTemp", 2), ("bias", 2)),
    0x0c: layout(("clt", 3), ("gap", 3), ("spd", 2), ("rpm", 2), ("maxRpm", 2), ("gear", 1)),
    0x0d: layout(("tto", 5), ("tti", 5), ("cars", 1), ("lap", 1), ("laps", 1), ("tp", 5), ("trackT", 1),
                 ("airT", 1)),
    0x0e: layout(("gap", 3), ("frl", 2), ("spd", 2), ("rpm", 2), ("lap", 1), ("pos", 1), ("fuel", 1),
                 ("tc", 1), ("abs", 1), ("boost", 1), ("ecu", 1), ("tc2", 1), ("fuelMix", 1), ("gear", 1)),
    0x0f: layout(("tto", 5), ("btFL", 2), ("btFR", 2), ("btRL", 2), ("btRR", 2), ("tp", 5), ("lap", 1)),
    0x10: layout(("blt", 3), ("llt", 3), ("bias", 2), ("fuelRem", 2), ("fuelAvg", 2), ("cars", 1), ("tc", 1),
                 ("tcR", 1), ("ecu", 1), ("lights", 1), ("wiperCls", 1), ("redline", 1)),
    0x11: layout(("stl", 3), ("elt", 3), ("gap", 3), ("rpm", 2), ("spd", 2), ("frl", 2), ("gear/abs", NIB),
                 ("pos", 1), ("clutch", 1), ("brake", 1), ("throttle", 1)),
    0x12: layout(("tp", 5), ("fuelUsed", 2), ("fuelAvg", 2), ("fuelRem", 2), ("llt", 3), ("lap", 1),
                 ("tc/ecu", NIB), ("tcR", 1), ("lights", 1), ("sector", 1), ("redline", 1)),
}


def bits(pl: bytes, start: int, n: int) -> int:
    if start % 8 == 0 and n % 8 == 0:
        return int.from_bytes(pl[start // 8:(start + n) // 8], "big")
    v = 0
    for i in range(n):                       # LSB-first within each byte
        b = start + i
        if (pl[b >> 3] >> (b & 7)) & 1:
            v |= 1 << i
    return v


def main() -> int:
    if len(sys.argv) < 2:
        print(__doc__)
        return 2
    counter = 0
    for cap in sys.argv[1:]:
        acc = collections.defaultdict(lambda: [0, collections.defaultdict(set)])
        for btype, body in iter_pcapng_blocks(Path(cap).read_bytes()):
            if btype != PCAPNG_BLOCK_EPB:
                continue
            cap_len = struct.unpack_from("<I", body, 12)[0]
            transfer, endpoint, _, payload = parse_usbpcap_payload(body[20:20 + cap_len])
            if transfer != 0x03 or not payload or endpoint & 0x80:
                continue
            for fr in scan_moza_frames_checked(payload):
                if len(fr) < 9 or fr[0] != 0x7E or fr[2] != 0x42 or fr[3] != 0x17:
                    continue
                pl = bytes(fr[4:4 + fr[1]])
                ins = INPUTS.get(pl[0])
                if ins is None or len(pl) * 8 < ins[-1][1] + ins[-1][2]:
                    continue
                a = acc[(pl[0], (pl[1] << 8) | pl[2])]
                a[0] += 1
                for i, (_, start, n) in enumerate(ins):
                    if len(a[1][i]) < 8:
                        a[1][i].add(bits(pl, start, n))
        print(f"##### {Path(cap).name}")
        for (t, mask), (n, vals) in sorted(acc.items()):
            if n < 5:
                continue
            ins = INPUTS[t]
            parts = []
            for i in range(16):
                if not mask >> i & 1:
                    continue
                if i >= len(ins):
                    parts.append(f"{i}:<no input>")
                    counter += 1
                    continue
                v = vals[i]
                tag = " VARIES" if len(v) > 1 else ""
                counter += bool(tag)
                parts.append(f"{i}:{ins[i][0]}={{{','.join(hex(x) for x in sorted(v))}}}{tag}")
            print(f"  type {t:02x} hdr {mask:04x} n={n:6d}  invalid: {' '.join(parts) or '-'}")
    print(f"counterexamples: {counter}")
    return 1 if counter else 0


if __name__ == "__main__":
    raise SystemExit(main())
