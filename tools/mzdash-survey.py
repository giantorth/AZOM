#!/usr/bin/env python3
"""Survey what a set of .mzdash files actually contains.

The evidence behind Resources/McpGuides/dashboard-*.md: per element type its keys, usual
values and nesting; which properties are bound and with what formatter; channels, fonts,
canvases, pages.

  usage: mzdash-survey.py <folder> [<folder> ...] [--section NAME] [--top N]

Converted dashboards (a .conversion.txt beside them) are our own output and are skipped.
"""
import argparse
import collections
import json
import os
import re
import sys

GET_RE = re.compile(r'Telemetry\.get\(["\']([^"\']+)["\']\)(\.\w+)?')
IMAGE_RE = re.compile(r'MD5[/\\][0-9a-fA-F]{32}\.\w+')
SECTIONS = ('files', 'types', 'values', 'bindings', 'formatters', 'channels', 'extras')


def find(folders):
    seen = set()
    for folder in folders:
        for root, _, names in os.walk(folder):
            if any(n.endswith('.conversion.txt') for n in names):
                continue
            for name in sorted(names):
                if not name.endswith('.mzdash'):
                    continue
                path = os.path.join(root, name)
                with open(path, 'rb') as fh:
                    data = fh.read()
                if data in seen:
                    continue
                seen.add(data)
                yield path, data.decode('utf-8-sig')


def nodes(node, parents=()):
    yield node, parents
    for child in node.get('children') or []:
        if isinstance(child, dict):
            yield from nodes(child, parents + (node,))


def flat(value, prefix=''):
    """Dotted leaf paths; colours and lists stay whole."""
    for key, v in value.items():
        path = prefix + key
        if isinstance(v, dict) and v and not ('type' in v and 'color' in v):
            yield from flat(v, path + '.')
        else:
            yield path, v


def short(value, width=70):
    text = value if isinstance(value, str) else json.dumps(value, ensure_ascii=False)
    return text if len(text) <= width else text[:width - 3] + '...'


def methods_of(spec):
    if isinstance(spec, dict):
        return [m if isinstance(m, str) else json.dumps(m) for m in spec.get('methods') or []]
    return [str(spec)]


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('folders', nargs='+')
    parser.add_argument('--section', choices=SECTIONS, action='append')
    parser.add_argument('--top', type=int, default=25)
    args = parser.parse_args()
    wanted = args.section or SECTIONS

    types = collections.Counter()
    keys = collections.defaultdict(collections.Counter)
    parents_of = collections.defaultdict(collections.Counter)
    values = collections.defaultdict(lambda: collections.defaultdict(collections.Counter))
    bound = collections.defaultdict(collections.Counter)
    binding_shapes = collections.Counter()
    formatters = collections.Counter()
    examples = {}
    channels = collections.Counter()
    channel_files = collections.defaultdict(set)
    accessors = collections.Counter()
    extras = collections.defaultdict(collections.Counter)
    files = []

    for path, text in find(args.folders):
        try:
            doc = json.loads(text)
        except ValueError as exc:
            print(f'unreadable: {path}: {exc}', file=sys.stderr)
            continue
        name = os.path.splitext(os.path.basename(path))[0]
        count = depth = bindings = 0
        ids = collections.Counter()
        for node, parents in nodes(doc):
            kind = str(node.get('type'))
            count += 1
            depth = max(depth, len(parents))
            ids[node.get('id')] += 1
            types[kind] += 1
            keys[kind].update(node.keys())
            parents_of[kind][str(parents[-1].get('type')) if parents else '-'] += 1
            for leaf, v in flat({k: v for k, v in node.items() if k not in ('children', 'binding', 'id', 'name', 'type')}):
                values[kind][leaf][short(v)] += 1
            for block in ('actions', 'macros', 'plugins'):
                if node.get(block):
                    extras[block][f'{kind}: {short(node[block], 400)}'] += 1
            for target, spec in (node.get('binding') or {}).items():
                bindings += 1
                bound[target][kind] += 1
                steps = methods_of(spec)
                shape = spec.get('type') if isinstance(spec, dict) else type(spec).__name__
                binding_shapes[f'{shape} x{len(steps)}'] += 1
                if len(steps) > 1:
                    formatters[steps[-1]] += 1
                    examples.setdefault(steps[-1], (name, target, steps[0]))
                for step in steps:
                    for url, accessor in GET_RE.findall(step):
                        channels[url] += 1
                        channel_files[url].add(name)
                        accessors[accessor or '(none)'] += 1
        general = doc.get('general') or {}
        window = doc.get('window') or {}
        files.append((name, f"{general.get('width')}x{general.get('height')}", len(doc.get('children') or []), count, depth,
                      bindings, len(set(IMAGE_RE.findall(text))), sum(1 for n in ids.values() if n > 1), len(text) // 1024,
                      str(doc.get('version')), ','.join(str(i.get('productType')) for i in window.get('idealDeviceInfos') or [])))

    top = args.top
    if 'files' in wanted:
        print(f'== {len(files)} files\nname | canvas | pages | nodes | depth | bindings | images | duplicate ids | KB | version | for')
        for row in sorted(files, key=lambda r: (r[1], r[0])):
            print(' | '.join(str(c) for c in row))
    if 'types' in wanted:
        print('\n== element types')
        for kind, n in types.most_common():
            print(f'{kind} {n}  inside: {dict(parents_of[kind])}')
            always = sorted(k for k, c in keys[kind].items() if c == n)
            some = {k: c for k, c in sorted(keys[kind].items()) if c < n}
            print(f'   always: {always}\n   some: {some}')
    if 'values' in wanted:
        print('\n== values per type (count of nodes; most common first)')
        for kind, n in types.most_common():
            print(f'-- {kind} {n}')
            for leaf, seen in sorted(values[kind].items()):
                common = ', '.join(f'{v} x{c}' for v, c in seen.most_common(min(top, 7)))
                print(f'   {leaf} [{sum(seen.values())}, {len(seen)} distinct]: {common}')
    if 'bindings' in wanted:
        print('\n== bound properties')
        print('   shapes:', dict(binding_shapes))
        for target, kinds in sorted(bound.items(), key=lambda kv: -sum(kv[1].values())):
            print(f'   {target} {sum(kinds.values())}: {dict(kinds)}')
    if 'formatters' in wanted:
        print(f'\n== second steps, {len(formatters)} distinct')
        for step, n in formatters.most_common(top):
            name, target, first = examples[step]
            print(f'{n}x {step}\n      e.g. {name} {target}: {short(first, 300)}')
    if 'channels' in wanted:
        print(f'\n== {len(channels)} channels; accessors {dict(accessors)}')
        for url, n in channels.most_common(top * 4):
            print(f'   {url} {n} in {len(channel_files[url])} files')
    if 'extras' in wanted:
        print('\n== non-empty actions, macros, plugins')
        for block, seen in extras.items():
            print(f'-- {block}: {sum(seen.values())} nodes')
            for text, n in seen.most_common(top):
                print(f'   {n}x {text}')


if __name__ == '__main__':
    main()
