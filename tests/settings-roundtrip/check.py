#!/usr/bin/env python3
"""Check settings-roundtrip output (see Program.cs) against expected/.

For every <name>.saved.json in OUT:
  - the per-device-page settings, read from DevicePages when present and from the
    legacy per-page dicts (which a build after the merge still writes, for older
    builds) — each must equal expected/<name>.pages.txt;
  - <name>.resaved.json (the saved file loaded and saved again) must equal it.

  check.py OUT [--update]   --update rewrites expected/ from the saved page settings
"""
import json, os, sys

# Legacy AzomPluginSettings dict -> DevicePageSettings member.
LEGACY = {
    "WheelMzdashFolderByPageGuid": "MzdashFolder",
    "WheelTelemetryEnabledByPageGuid": "TelemetryEnabled",
    "WheelSleepByPageGuid": "Sleep",
    "WheelIdleByPageGuid": "Idle",
    "WheelMultiDialByPageGuid": "MultiDial",
    "WheelNaturalInertiaByPageGuid": "NaturalInertia",
    "WheelGlobalLedByPageGuid": "GlobalLed",
    "Fsr1ActiveDashboardByWheelGuid": "Fsr1ActiveDashboard",
    "Cm1ActiveDashboardByGuid": "Cm1ActiveDashboard",
    "IdleDashboardByPageGuid": "IdleDashboard",
    "IdleDashboardIndexByPageGuid": "IdleDashboardIndex",
    "IdleDashboardWhenNotDrivingByPageGuid": "IdleDashboardWhenNotDriving",
}

# DevicePageSettings members that never had a legacy dict.
PAGE_ONLY = ["SaveOnDeviceChanges", "ScreenBrightness", "ScreenStandbyMin"]

def line(page, member, value):
    return f"{page.lower()} {member} = {json.dumps(value, sort_keys=True)}"

def from_legacy(d):
    return sorted(line(p, m, v) for k, m in LEGACY.items() for p, v in (d.get(k) or {}).items())

def from_pages(d):
    return sorted(line(p, m, s[m]) for p, s in d["DevicePages"].items()
                  for m in [*LEGACY.values(), *PAGE_ONLY] if s.get(m) is not None)

def main():
    out, update = sys.argv[1], "--update" in sys.argv
    here = os.path.dirname(os.path.abspath(__file__))
    failures = 0
    names = sorted(f[:-len(".saved.json")] for f in os.listdir(out) if f.endswith(".saved.json"))
    if not names:
        print("no output in", out); return 2
    for name in names:
        saved_text = open(os.path.join(out, name + ".saved.json"), encoding="utf-8-sig").read()
        resaved_text = open(os.path.join(out, name + ".resaved.json"), encoding="utf-8-sig").read()
        saved = json.loads(saved_text)
        expected_path = os.path.join(here, "expected", name + ".pages.txt")
        legacy = from_legacy(saved)
        if update:
            os.makedirs(os.path.dirname(expected_path), exist_ok=True)
            open(expected_path, "w", encoding="utf-8").write("\n".join(from_pages(saved) if "DevicePages" in saved else legacy) + "\n")
        expected = open(expected_path, encoding="utf-8").read().splitlines()
        problems = []
        expected_legacy = [x for x in expected if x.split(" ", 2)[1] not in PAGE_ONLY]
        if legacy != expected_legacy:
            problems.append(diff("legacy per-page dicts", expected_legacy, legacy))
        if "DevicePages" in saved and from_pages(saved) != expected:
            problems.append(diff("DevicePages", expected, from_pages(saved)))
        if saved_text != resaved_text:
            problems.append("a second load and save changed the file")
        if problems:
            failures += 1
            print(f"FAIL  {name}")
            for p in problems: print("      " + p.replace("\n", "\n      "))
        else:
            print(f"ok    {name} ({len(expected)} page settings)")
    return 1 if failures else 0

def diff(what, expected, actual):
    e, a = set(expected), set(actual)
    lines = [f"{what} differ from expected:"]
    lines += ["  - " + x for x in sorted(e - a)[:10]]
    lines += ["  + " + x for x in sorted(a - e)[:10]]
    return "\n".join(lines)

if __name__ == "__main__":
    sys.exit(main())
