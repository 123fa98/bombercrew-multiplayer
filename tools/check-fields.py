#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""Static gate: every reflection FIELD the plugin touches must be listed in
tools/action-audit-inputs.json (and therefore checked by VerifyPatches/ActionAudit
against the real game assemblies).

Scans the plugin sources for
    AccessTools.Field(typeof(TypeName), "fieldName")
and compares (TypeName-last-segment, fieldName) with the audit field list.
Also cross-checks that VerifyPatches.cs's field table contains the same entries.

Run from the repo root:  python tools/check-fields.py   (exit 0 = covered)
"""
import json
import os
import re
import sys

SRC = 'BomberCrewMultiplayer'
AUDIT = 'tools/action-audit-inputs.json'
VP = 'tools/VerifyPatches/VerifyPatches.cs'

# AccessTools.Field(typeof(X), "f")   (also with spaces / nested types)
FIELD_RE = re.compile(r'AccessTools\.Field\(\s*typeof\(\s*([\w.]+)\s*\)\s*,\s*"(\w+)"\s*\)')


def walk_cs():
    for root, dirs, files in os.walk(SRC):
        parts = set(root.replace('\\', '/').split('/'))
        if 'obj' in parts or 'bin' in parts:
            continue
        for f in files:
            if f.endswith('.cs'):
                yield os.path.join(root, f)


def main():
    used = {}
    for path in walk_cs():
        txt = open(path, encoding='utf-8').read()
        # strip line comments to avoid comment-only mentions
        txt = '\n'.join(l.split('//')[0] for l in txt.splitlines())
        for m in FIELD_RE.finditer(txt):
            typ = m.group(1)
            field = m.group(2)
            key = (typ.split('.')[-1], field)
            used.setdefault(key, set()).add(os.path.basename(path))

    d = json.load(open(AUDIT, encoding='utf-8'))
    have = {(f['cls'].split('.')[-1], f['field']) for f in d['fields']}

    missing = sorted(k for k in used if k not in have)
    extra = sorted(k for k in have if k not in used)

    # VerifyPatches field table
    vp_txt = open(VP, encoding='utf-8').read()
    vp_have = set(re.findall(r'\("([\w.]+)"\s*,\s*"(\w+)"\)', vp_txt))
    vp_have = {(c.split('.')[-1], f) for c, f in vp_have}
    # nested-type fields (e.g. BombLoad.BombRack) cannot be checked by VerifyPatches'
    # top-level type lookup -> exclude them from the VerifyPatches comparison
    nested = {k for k in have if (k[0] in ('BombRack',))}
    vp_missing = sorted(k for k in have if k not in vp_have and k not in nested)
    vp_extra = sorted(k for k in vp_have if k not in have)

    print('reflection fields used in source: %d' % len(used))
    print('audit fields listed:              %d' % len(have))
    ok = True
    if missing:
        ok = False
        print('USED BUT NOT IN AUDIT (add them):')
        for typ, field in missing:
            print('  %-28s %-34s  %s' % (typ, field, ', '.join(sorted(used[(typ, field)]))))
    if extra:
        print('note: in audit but not found as AccessTools.Field(typeof(..)) in source (check manually):')
        for typ, field in extra:
            print('  %-28s %-34s' % (typ, field))
    if vp_missing:
        ok = False
        print('IN AUDIT BUT NOT IN VerifyPatches FIELD TABLE:')
        for typ, field in vp_missing:
            print('  %-28s %-34s' % (typ, field))
    if vp_extra:
        ok = False
        print('IN VerifyPatches FIELD TABLE BUT NOT IN AUDIT:')
        for typ, field in vp_extra:
            print('  %-28s %-34s' % (typ, field))
    # --- dynamically installed patches (harmony.Patch in code, not [HarmonyPatch]) ---
    dyn = []
    try:
        uni = open(os.path.join(SRC, 'Sync', 'UnitSync.cs'), encoding='utf-8').read()
        m = re.search(r'Type\[\]\s+types\s*=\s*\{(.*?)\};', uni, re.S)
        if m:
            for tname in re.findall(r'typeof\(([\w.]+)\)', m.group(1)):
                dyn.append((tname.split('.')[-1], 'DamageGetPassthrough'))
        abi = open(os.path.join(SRC, 'Sync', 'AbilitySync.cs'), encoding='utf-8').read()
        for meth in ('Start', 'FinishEarly'):
            if re.search(r'GetMethod\("' + meth + r'"', abi):
                dyn.append(('SkillTimer', meth))
    except Exception as e:
        print('could not scan dynamic patch sites:', e)
        ok = False

    audit_pairs = {(t['cls'].split('.')[-1], t['method']) for t in d['targets']}
    vp_pairs = {(c.split('.')[-1], mth) for c, mth in
                re.findall(r'\("([\w.]+)"\s*,\s*"(\w+)"\s*,', vp_txt)}
    dyn_missing = [k for k in dyn if k not in audit_pairs or k not in vp_pairs]
    print('dynamically installed patch targets: %d' % len(dyn))
    if dyn_missing:
        ok = False
        print('DYNAMIC PATCH TARGETS NOT COVERED (audit + VerifyPatches):')
        for typ, mth in sorted(set(dyn_missing)):
            print('  %-34s %-26s audit=%s vp=%s' % (typ, mth, (typ, mth) in audit_pairs, (typ, mth) in vp_pairs))
        print('DYNAMIC TARGETS MISSING')
    print('RESULT:', 'FIELD COVERAGE CLEAN' if ok else 'PROBLEMS FOUND')
    return 0 if ok else 1


if __name__ == '__main__':
    sys.exit(main())
