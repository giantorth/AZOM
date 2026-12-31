#!/usr/bin/env python3
"""Save the SimHub properties a dashboard reads, for `djson-convert --properties`.

    simhub-properties.py <dashboard folder> <out.json> [--host 127.0.0.1:8888]

SimHub has to run. Looks for names in the folder's .djson files and JavascriptExtensions and
asks SimHub's web API for each. Names a dashboard puts together at run time aren't found; add
them to the file by hand.
"""
import argparse
import glob
import json
import os
import re
import urllib.parse
import urllib.request
from concurrent.futures import ThreadPoolExecutor

NAME = re.compile(r"(?:prop|Prop)\(\s*['\"]([\w.\-]+)['\"]|\[([A-Za-z]\w*(?:\.[\w\-]+)+)\]")


def names_in(folder):
    names = {"DataCorePlugin.CurrentGame", "DataCorePlugin.GameData.OpponentsCount"}
    files = glob.glob(os.path.join(glob.escape(folder), "*.djson"))
    files += glob.glob(os.path.join(glob.escape(folder), "JavascriptExtensions", "*.js"))
    for path in files:
        with open(path, encoding="utf-8-sig", errors="replace") as f:
            for m in NAME.finditer(f.read()):
                names.add(m[1] or m[2])
    return sorted(n for n in names if "." in n and not n.lower().startswith(("variable.", "settings.")))


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("folder")
    p.add_argument("out")
    p.add_argument("--host", default="127.0.0.1:8888")
    a = p.parse_args()

    def value(name):
        url = f"http://{a.host}/api/GetProperty/{urllib.parse.quote(name)}"
        with urllib.request.urlopen(url, timeout=5) as r:
            return name, r.read().decode()

    names = names_in(a.folder)
    if not names:
        p.error("no property names found there")
    with ThreadPoolExecutor(4) as pool:
        found = dict(pool.map(value, names))
    with open(a.out, "w", encoding="utf-8") as f:
        json.dump(found, f, indent=1, ensure_ascii=False)
    print(f"{len(found)} properties, {sum(1 for v in found.values() if v not in ('', 'null'))} with a value")


if __name__ == "__main__":
    main()
