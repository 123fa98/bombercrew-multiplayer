#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""Docs <-> code consistency gate.

The docs (README / 使用说明.txt / SMOKE-TEST.md / REGRESSION-PLAN.md) tell the
tester which F8 counters and which log lines to look for. If a UI label or a
log message is renamed in the plugin, those instructions silently go stale.

This gate checks two directions:
  1. every F8 label / log keyword the docs rely on still exists in the plugin
     source (curated list below);
  2. the key tester-facing docs actually mention the strings they are supposed
     to (e.g. the smoke test mentions the F8 counters and the real host-start
     log line).

Run from the repo root:  python tools/check-docs.py    (exit 0 = DOCS CONSISTENT)
"""
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC = os.path.join(ROOT, 'BomberCrewMultiplayer')

# F8 panel labels / counter phrases that the docs quote.
SOURCE_UI = [
    '创建房间（我当房主）', '断开连接', '取消连接', '关闭房间', '强制同步', '复制',
    '状态包 收到', '指令 发出', '乘员交互 发出', '机库/组员 发出', '周期对账 收到',
    '远端弹药 炸弹 标记', '战斗 伤害 发出', '血量 应用', '机体 受伤 应用',
    '技能 激活', '会话 主机', '敌机 命中上报', '目标 列表', '弹舱配置 发出',
    '敌机 本机命中忽略', '幽灵本地', '断流放行', '弹舱配置 收到',
]

# log lines / fragments the docs quote.
SOURCE_LOG = [
    'MissionFollow: queued', 'MissionFollow: calling GoToMission',
    'GoToMission returned ok=', 'MissionFollow: built tutorial mission',
    'Airbase reload requested by host', 'Guest blocked from',
    'Remote target not found', 'Periodic aircraft sync failed',
    'ForceSync apply:', 'MissionFollow: timed out', 'GoToMission did not take',
    'ApplyAirbase: save file missing', 'Abort state reconciled to host',
    'Remote interaction not resolved', 'Session received: phase=',
    'Connected to host', 'Hosting on 0.0.0.0:', 'Endless variant synced',
    'GameMode synced', 'Session ignored (duplicate',
    'Host airborne, guest still grounded', 'Camera orbit re-centred',
    'Hull damage hooks installed on ', 'Harmony patched ',
]

# docs that must carry certain strings (tester-facing).
def current_version():
    try:
        s = open(os.path.join(SRC, 'CoopPlugin.cs'), encoding='utf-8').read()
        m = re.search(r'PluginVersion\s*=\s*"([^"]+)"', s)
        return m.group(1) if m else ''
    except Exception:
        return ''


def doc_requirements():
    ver = current_version()
    req = [
        ('docs/SMOKE-TEST.md', 'docs/SMOKE-TEST.md', [
            '断流放行', '敌机 命中上报', '敌机 本机命中忽略',
            'Hosting on 0.0.0.0:', 'Connected to host',
            'MissionFollow: calling GoToMission', 'Airbase reload requested by host',
            '弹舱配置 收到', '目标 列表',
        ]),
        ('README.md', 'README.md', [
            'check-artifacts.py', 'check-docs.py', 'SMOKE-TEST.md',
            'VERIFICATION.md', '当前版本 v' + ver,
            'Hull damage hooks installed on 9 bomber part types.',
            'Harmony patched NN game methods.',
        ]),
    ]
    usage_dir = os.path.join(ROOT, 'dist', 'BomberCrew_multiplayer_Mod V%s' % ver)
    usage = os.path.join(usage_dir, '使用说明.txt')
    if os.path.isfile(usage):
        req.append(('dist usage txt (v%s)' % ver, usage, [
            '实机验证顺序', 'Hosting on 0.0.0.0:', 'Connected to host',
            '断流放行', '敌机 命中上报', '弹舱配置 收到',
            'Hull damage hooks installed on 9 bomber part types.',
            'Harmony patched NN game methods.',
        ]))
    return req


def main():
    src_text = []
    for root, dirs, files in os.walk(SRC):
        parts = set(root.replace('\\', '/').split('/'))
        if 'obj' in parts or 'bin' in parts:
            continue
        for f in files:
            if f.endswith('.cs'):
                src_text.append(open(os.path.join(root, f), encoding='utf-8').read())
    blob = '\n'.join(src_text)

    ok = True
    missing = [k for k in SOURCE_UI if k not in blob]
    print('F8 label keywords checked: %d, missing: %d' % (len(SOURCE_UI), len(missing)))
    for k in missing:
        ok = False
        print('  MISSING IN SOURCE (F8 label): %s' % k)
    missing = [k for k in SOURCE_LOG if k not in blob]
    print('log keywords checked: %d, missing: %d' % (len(SOURCE_LOG), len(missing)))
    for k in missing:
        ok = False
        print('  MISSING IN SOURCE (log line): %s' % k)

    for label, path, keys in doc_requirements():
        if not os.path.isfile(path):
            print('  NOTE: doc not present, skipped: %s' % label)
            continue
        raw = open(path, 'rb').read()
        txt = raw.decode('utf-8-sig', errors='replace')
        miss = [k for k in keys if k not in txt]
        print('doc %-34s required %2d, missing %d' % (label, len(keys), len(miss)))
        for k in miss:
            ok = False
            print('  MISSING IN DOC (%s): key not found' % label)

    print('RESULT:', 'DOCS CONSISTENT' if ok else 'DOCS OUT OF SYNC')
    return 0 if ok else 1


if __name__ == '__main__':
    sys.exit(main())
