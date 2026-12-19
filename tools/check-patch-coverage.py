#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""Static coverage check: every [HarmonyPatch(...)] class in the plugin source must
have an entry in tools/action-audit-inputs.json (targets), so the ActionAudit
tool actually verifies it against the real game assemblies.

Run from the repo root:  python tools/check-patch-coverage.py
Exit code 0 = every patch class covered; 1 = something is missing.
"""
import json
import os
import re
import sys

SRC_DIR = 'BomberCrewMultiplayer'
JSON_PATH = 'tools/action-audit-inputs.json'

# Match an attribute block, allowing nested [] / () / {} (e.g. new[] { typeof(X) }).
ATTR = re.compile(r'\[HarmonyPatch\((?P<attr>(?:[^\[\]()]|\((?:[^()]|\([^()]*\))*\)|\[(?:[^\[\]]|\[[^\[\]]*\])*\]|\{(?:[^{}]|\{[^{}]*\})*\})*)\)\]\s*'
                  r'(?:\[[^\]]*\]\s*)*'
                  r'(?:internal|public|private)?\s*(?:static\s+)?class\s+(?P<cls>\w+)', re.S)


def main():
    if not os.path.isdir(SRC_DIR):
        print('run from the repository root (no %s/)' % SRC_DIR)
        return 2
    found = {}
    for root, dirs, files in os.walk(SRC_DIR):
        parts = set(root.replace('\\', '/').split('/'))
        if 'obj' in parts or 'bin' in parts:
            continue
        for f in files:
            if not f.endswith('.cs'):
                continue
            path = os.path.join(root, f)
            txt = open(path, encoding='utf-8').read()
            for m in ATTR.finditer(txt):
                attr = m.group('attr')
                cls = m.group('cls')
                types = re.findall(r'typeof\(([^)]+)\)', attr)
                strs = re.findall(r'"([^"]*)"', attr)
                found[cls] = (os.path.basename(path), types, strs)

    d = json.load(open(JSON_PATH, encoding='utf-8'))
    have = {t['patchClass']: t for t in d['targets']}

    missing = sorted(c for c in found if c not in have)
    extra = sorted(c for c in have if c not in found)
    print('source patch classes: %d ; audit targets: %d' % (len(found), len(d['targets'])))
    if missing:
        print('MISSING from action-audit-inputs.json:')
        for c in missing:
            f, types, strs = found[c]
            print('  %-42s %s  types=%s  attr=%s' % (c, f, types, strs))
    if extra:
        print('in JSON but not found in source (check manually; may be a parsing miss):')
        for c in extra:
            print('  ' + c)
    ok = not missing
    print('RESULT:', 'ALL PATCH CLASSES COVERED' if ok else '%d MISSING' % len(missing))
    return 0 if ok else 1


if __name__ == '__main__':
    sys.exit(main())
