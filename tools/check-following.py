#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""Static guard for the guest's "host-only flow" intercepts.

The guest is blocked from calling GameFlow.LoadGame / GoToMission / GoToAirbaseBasic /
ReturnToMainMenu / ToDebrief unless SessionHooks.Following is true (the flags the
programmatic follow). So every place where SessionSync triggers one of those flow
calls must run inside SessionFollow.Run(...).

This script checks:
  1. SessionSync's four flow helpers (ApplyMenu, ApplyAirbase, ApplyMission,
     EnterEndlessAirbase) each contain a SessionFollow.Run(...) call;
  2. every non-comment call to one of the blocked flow methods in the plugin source
     sits on a line (or within the 2 lines before it) that opens SessionFollow.Run(
     (i.e. the call is wrapped in a follow lambda).

History: v1.0.8 ~ v1.1.9 shipped TickMissionFollow -> ApplyMission -> GoToMission
WITHOUT Following=true, so P_GameFlow_GoToMission blocked the guest's own follow
("Guest blocked from GoToMission (host-only)") and mission follow never took effect.
Fixed in v1.2.0; this gate keeps it fixed.

Run from the repo root:  python tools/check-following.py   (exit 0 = clean)
"""
import os
import re
import sys

SRC = 'BomberCrewMultiplayer'
SYNC = os.path.join(SRC, 'Sync', 'SessionSync.cs')
BLOCKED = re.compile(r'\.(GoToMission|LoadGame|GoToAirbaseBasic|ReturnToMainMenu|ToDebrief)\s*\(')
WRAP = 'SessionFollow.Run('
HELPERS = ['ApplyMenu', 'ApplyAirbase', 'ApplyMission', 'EnterEndlessAirbase']


def method_body(txt, name):
    m = re.search(r'(?:private|public|internal)\s+(?:static\s+)?[\w.]+\s+' + name + r'\s*\(', txt)
    if not m:
        return None
    i = txt.find('{', m.end())
    if i < 0:
        return None
    depth = 0
    for j in range(i, len(txt)):
        c = txt[j]
        if c == '{':
            depth += 1
        elif c == '}':
            depth -= 1
            if depth == 0:
                # strip // comments so gate checks look at code only
                body = txt[i:j + 1]
                return '\n'.join(l.split('//')[0] for l in body.splitlines())
    return None


def main():
    ok = True
    txt = open(SYNC, encoding='utf-8').read()

    print('== flow helpers are wrapped in SessionFollow.Run ==')
    for h in HELPERS:
        body = method_body(txt, h)
        wrapped = body is not None and WRAP in body
        print('  %-22s %s' % (h, 'OK' if wrapped else 'MISSING SessionFollow.Run(...)'))
        ok &= wrapped

    print('== menu follow covers the airbase too (scene-based, not m_isInMission) ==')
    m_body = method_body(txt, 'IsInMissionOrAirbase')
    m_ok = (m_body is not None and 'IsInMissionScene()' in m_body
            and 'IsInAirbaseScene()' in m_body and 'GetIsInMissionProbable' not in m_body)
    print('  %-22s %s' % ('IsInMissionOrAirbase',
                          'OK' if m_ok else 'must check IsInMissionScene()/IsInAirbaseScene() (v1.2.4)'))
    ok &= m_ok

    print('== tutorial mission path (v1.2.7): GoToMission 2-arg overload + BuildFirstMission ==')
    hooks_txt = open(os.path.join(SRC, 'Sync', 'SessionHooks.cs'), encoding='utf-8').read()
    g_ok = 'typeof(bool)' in hooks_txt and 'GoToMission' in hooks_txt
    print('  %-22s %s' % ('P_GameFlow_GoToMission', 'OK (2-arg overload)' if g_ok else 'MUST patch GoToMission(mission, bool)'))
    ok &= g_ok
    am_body = method_body(txt, 'ApplyMission')
    b_ok = am_body is not None and 'BuildFirstMission()' in am_body and method_body(txt, 'BuildFirstMission') is not None
    print('  %-22s %s' % ('ApplyMission', 'OK (handles FIRST_MISSION)' if b_ok else 'MUST call BuildFirstMission() for FIRST_MISSION'))
    ok &= b_ok

    print('== follow-time capture/send gates (a follow is not player input) ==')
    plugin_txt = open(os.path.join(SRC, 'CoopPlugin.cs'), encoding='utf-8').read()
    send_body = method_body(plugin_txt, 'SendCommand')
    g1 = send_body is not None and 'Following' in send_body
    print('  %-22s %s' % ('CoopPlugin.SendCommand', 'OK' if g1 else 'MISSING SessionHooks.Following gate'))
    ok &= g1
    cfg_txt = open(os.path.join(SRC, 'Sync', 'ConfigSync.cs'), encoding='utf-8').read()
    cfg_body = method_body(cfg_txt, 'AirbaseReady')
    g2 = cfg_body is not None and 'Following' in cfg_body
    print('  %-22s %s' % ('ConfigSync.AirbaseReady', 'OK' if g2 else 'MISSING SessionHooks.Following gate'))
    ok &= g2

    print('== every blocked flow call is inside a follow lambda ==')
    bad = []
    for root, dirs, files in os.walk(SRC):
        parts = set(root.replace('\\', '/').split('/'))
        if 'obj' in parts or 'bin' in parts:
            continue
        for f in files:
            if not f.endswith('.cs'):
                continue
            path = os.path.join(root, f)
            lines = open(path, encoding='utf-8').read().splitlines()
            for idx, raw in enumerate(lines):
                line = raw.split('//')[0]
                if re.match(r'\s*\[HarmonyPatch', line):
                    continue
                # skip declarations / log strings
                if 'LogInfo' in line or 'LogWarning' in line or 'void ' in line:
                    continue
                if BLOCKED.search(line):
                    window = ' '.join(lines[max(0, idx - 2):idx + 1])
                    if WRAP not in window:
                        bad.append('%s:%d: %s' % (f, idx + 1, raw.strip()))
    if bad:
        ok = False
        print('  UNWRAPPED flow calls:')
        for b in bad:
            print('    ' + b)
    else:
        print('  OK (all flow calls wrapped)')

    print('RESULT:', 'FOLLOW GUARD CLEAN' if ok else 'PROBLEMS FOUND')
    return 0 if ok else 1


if __name__ == '__main__':
    sys.exit(main())
