#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""Static safety gate: every Harmony Prefix / Postfix / Finalizer in the plugin
must be exception-safe (a bare exception thrown from a patch propagates into the
game method it wraps and can break UI / mission flow).

A patch method passes if
  * its own body contains try/catch, OR
  * its body performs no calls at all (plain assignments / field reads, e.g.
    `__result = DispatchState.P2UnityPos;`), OR
  * every method it calls (same file, `Name(...)`) is itself guarded by try/catch
    (e.g. the PauseFix postfix calling PauseFix.OnFrame()).

Run from the repo root:  python tools/check-patch-safety.py   (exit 0 = clean)
"""
import os
import re
import sys

SRC = 'BomberCrewMultiplayer'
METHOD_RE = re.compile(
    r'(?:private|public|internal|protected)?\s*static\s+'
    r'(?:bool|void|System\.Collections\.Generic\.IEnumerable<[^>]+>|IEnumerable<[^>]+>|ref\s+\w+)\s+'
    r'(Prefix|Postfix|Finalizer)\s*\(([^)]*)\)\s*\{')
CALL_RE = re.compile(r'\b([A-Za-z_]\w*)\s*\(')


def body_of(s, open_brace):
    depth = 0
    j = open_brace
    while j < len(s):
        c = s[j]
        if c == '{':
            depth += 1
        elif c == '}':
            depth -= 1
            if depth == 0:
                return s[open_brace:j + 1], j
        j += 1
    return s[open_brace:], len(s)


def has_guarded_body(s, name):
    """Any method named `name` in this file whose body contains try/catch?"""
    for m in re.finditer(r'\b' + re.escape(name) + r'\s*\([^)]*\)\s*\{', s):
        b, _ = body_of(s, m.end() - 1)
        if 'try' in b:
            return True
    return False


def main():
    total = 0
    bad = []
    for root, dirs, files in os.walk(SRC):
        if 'obj' in root.replace('\\', '/').split('/') or 'bin' in root.replace('\\', '/').split('/'):
            continue
        for f in files:
            if not f.endswith('.cs'):
                continue
            p = os.path.join(root, f)
            s = open(p, encoding='utf-8').read()
            for m in METHOD_RE.finditer(s):
                total += 1
                body, _ = body_of(s, m.end() - 1)
                if 'try' in body:
                    continue
                calls = [c for c in CALL_RE.findall(body)
                         if c not in ('if', 'for', 'while', 'switch', 'catch', 'lock', 'return', 'new', 'typeof')]
                if not calls:
                    continue                      # pure assignment / field read
                unguarded = [c for c in calls if not has_guarded_body(s, c)]
                if unguarded:
                    line = s[:m.start()].count('\n') + 1
                    bad.append((f, line, m.group(1), unguarded))

    print('patch methods scanned: %d' % total)
    if bad:
        print('UNGUARDED patch methods (no try/catch and call unguarded helpers):')
        for f, line, kind, calls in bad:
            print('  %s:%d %s calls %s' % (f, line, kind, calls))
        print('RESULT: PATCH SAFETY ISSUES')
        return 1
    print('RESULT: PATCH SAFETY CLEAN')
    return 0


if __name__ == '__main__':
    sys.exit(main())
