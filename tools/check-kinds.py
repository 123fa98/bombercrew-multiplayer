#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""Static check: the MSG_CMD 'kind' byte space must be conflict-free and every
KIND_* constant must actually be routed somewhere.

Parses:
  * every `const byte KIND_xxx = N;` in the plugin source
  * every `IsKind(byte kind)` predicate (ActionSync / CombatSync / UnitSync /
    AbilitySync / PeriodicSync / ConfigSync)
  * CommandSync.Apply's routing (KIND_CLICK special case + direct equalities like
    `kind == InteractionSync.KIND_INTERACT` / `kind == ForceSync.KIND_FULL`)

Then evaluates each predicate for kind 0..255 and reports:
  - any kind claimed by more than one channel (collision)
  - any KIND_* constant never claimed
  - the complete kind map

Run from the repo root:  python tools/check-kinds.py   (exit 0 = clean)
"""
import os
import re
import sys

SRC = 'BomberCrewMultiplayer'


def read_all():
    files = {}
    for root, dirs, fs in os.walk(SRC):
        parts = set(root.replace('\\', '/').split('/'))
        if 'obj' in parts or 'bin' in parts:
            continue
        for f in fs:
            if f.endswith('.cs'):
                files[os.path.join(root, f)] = open(os.path.join(root, f), encoding='utf-8').read()
    return files


def main():
    files = read_all()

    # 1. constants: name -> value (also track the file that declares it)
    consts = {}
    for path, txt in files.items():
        for name, val in re.findall(r'const\s+byte\s+(KIND_\w+)\s*=\s*(\d+)\s*;', txt):
            consts[name] = int(val)

    def resolve(expr):
        def sub(m):
            full = m.group(0)
            leaf = full.split('.')[-1]
            if leaf not in consts:
                raise KeyError('unknown constant ' + full)
            return str(consts[leaf])
        return re.sub(r'(?:[A-Za-z_]\w*\.)*KIND_\w+', sub, expr)

    # 2. IsKind predicates
    channels = {}  # channel -> set(kinds)
    iskind_re = re.compile(r'static\s+bool\s+IsKind\s*\(\s*byte\s+kind\s*\)\s*\{([^}]*)\}')
    for path, txt in files.items():
        for m in iskind_re.finditer(txt):
            body = m.group(1)
            body = re.sub(r'return\s+', '', body)
            body = body.replace(';', ' ').strip()
            expr = resolve(body).replace('&&', ' and ').replace('||', ' or ')
            expr = re.sub(r'\bkind\b', 'k', expr)
            expr = re.sub(r'\s+', ' ', expr).strip()
            channel = os.path.basename(path).replace('.cs', '')
            hits = set()
            for k in range(256):
                if eval(expr, {'__builtins__': {}}, {'k': k}):
                    hits.add(k)
            channels.setdefault(channel, set()).update(hits)

    # 3. CommandSync routing: KIND_CLICK + direct equalities
    cmd_src = files.get(os.path.join(SRC, 'Sync', 'CommandSync.cs'), '')
    click = consts.get('KIND_CLICK', 1)
    channels.setdefault('CommandSync(click)', set()).add(click)
    for m in re.finditer(r'kind\s*==\s*((?:[A-Za-z_]\w*\.)*KIND_\w+)', cmd_src):
        leaf = m.group(1).split('.')[-1]
        if leaf in consts:
            owner = m.group(1).split('.')[0] if '.' in m.group(1) else 'CommandSync'
            channels.setdefault(owner, set()).add(consts[leaf])
    # NAME() route for ForceSync: "kind == ForceSync.KIND_FULL" already handled above.

    # 4. report
    owner = {}
    collisions = []
    for ch, kinds in channels.items():
        for k in sorted(kinds):
            if k in owner and owner[k] != ch:
                collisions.append((k, owner[k], ch))
            owner.setdefault(k, ch)

    print('defined KIND_* constants: %d' % len(consts))
    print('channels:')
    for ch in sorted(channels):
        ks = sorted(channels[ch])
        # compress to ranges for display
        rng = []
        i = 0
        while i < len(ks):
            j = i
            while j + 1 < len(ks) and ks[j + 1] == ks[j] + 1:
                j += 1
            rng.append(str(ks[i]) if i == j else '%d-%d' % (ks[i], ks[j]))
            i = j + 1
        print('  %-22s %s' % (ch, ', '.join(rng)))

    unclaimed = sorted((n, v) for n, v in consts.items() if v not in owner)
    unnamed = sorted(k for k in owner if k not in consts.values())

    # 4b. every KIND constant must actually be USED beyond the declaration and
    #     the channel claim: declaration + claim + at least one capture/apply site.
    underused = []
    for n, v in sorted(consts.items(), key=lambda kv: kv[1]):
        total = sum(len(re.findall(r'\b' + n + r'\b', t)) for t in files.values())
        if total < 3:
            underused.append((n, v, total))

    ok = True
    if collisions:
        ok = False
        print('COLLISIONS (same kind byte claimed by two channels):')
        for k, a, b in collisions:
            print('  kind %d : %s  vs  %s' % (k, a, b))
    if unclaimed:
        ok = False
        print('UNCLAIMED constants (defined but no channel routes them):')
        for n, v in unclaimed:
            print('  %s = %d' % (n, v))
    if unnamed:
        print('note: kinds covered by a range without a named constant: %s' % unnamed)
    if underused:
        ok = False
        print('UNDER-USED constants (declared + routed but no capture/apply site):')
        for n, v, c in underused:
            print('  %s = %d (only %d reference(s))' % (n, v, c))

    print('RESULT:', 'KIND SPACE CLEAN' if ok else 'PROBLEMS FOUND')
    return 0 if ok else 1


if __name__ == '__main__':
    sys.exit(main())
