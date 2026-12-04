#!/usr/bin/env python3
"""Timeline of mBooster motor-write (cmd 0xb1) frames in a bug-report serial capture.

Groups consecutive host->device frames into runs of the same (device, effect,
enable) and prints one line per run, so effect interleaving / masking is
visible at a glance.

usage: mbooster_effect_timeline.py <serial-capture.txt> [--device 12] [--min-run 1]
"""
import argparse
import re
import sys

EFFECTS = {1: "ABS", 2: "Lockup", 3: "Threshold", 4: "Engine", 6: "GForce", 9: "RoadTex"}
LINE = re.compile(r"^(\S+ \S+) T\s+mbooster-\S+\s+(.*)$")


def frames(path):
    with open(path, encoding="utf-8", errors="replace") as f:
        for line in f:
            m = LINE.match(line.rstrip("\n"))
            if not m:
                continue
            try:
                b = [int(x, 16) for x in m.group(2).split()]
            except ValueError:
                continue
            # Unstuff 0x7e 0x7e pairs after the start byte.
            out = [b[0]]
            i = 1
            while i < len(b):
                out.append(b[i])
                i += 2 if (b[i] == 0x7E and i + 1 < len(b) and b[i + 1] == 0x7E) else 1
            b = out
            if len(b) < 13 or b[0] != 0x7E or b[2] != 0x24 or b[4] != 0xB1:
                continue
            yield m.group(1), b[3], b[5], b[6], b[7:13]


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("path")
    ap.add_argument("--device", help="hex device id filter, e.g. 12")
    ap.add_argument("--min-run", type=int, default=1)
    a = ap.parse_args()
    dev_filter = int(a.device, 16) if a.device else None

    totals = {}
    run = None  # [first_ts, last_ts, key, count, first_payload, last_payload]

    def flush():
        if run and run[3] >= a.min_run:
            dev, eff, en = run[2]
            print("%s .. %s  dev=%02x %-9s en=%d  x%-5d first=[%s] last=[%s]" % (
                run[0][11:], run[1][11:], dev, EFFECTS.get(eff, "eff%d" % eff), en, run[3],
                " ".join("%02x" % x for x in run[4]), " ".join("%02x" % x for x in run[5])))

    for ts, dev, eff, en, payload in frames(a.path):
        if dev_filter is not None and dev != dev_filter:
            continue
        key = (dev, eff, en)
        totals[key] = totals.get(key, 0) + 1
        if run and run[2] == key:
            run[1] = ts
            run[3] += 1
            run[5] = payload
        else:
            flush()
            run = [ts, ts, key, 1, payload, payload]
    flush()

    print("\ntotals:", file=sys.stderr)
    for (dev, eff, en), n in sorted(totals.items()):
        print("  dev=%02x %-9s en=%d  %d" % (dev, EFFECTS.get(eff, "eff%d" % eff), en, n), file=sys.stderr)


if __name__ == "__main__":
    main()
