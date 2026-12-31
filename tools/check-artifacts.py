#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""Deliverable consistency gate: the built DLL, the installed DLL in the game
folder, the dist folder, the zip package, the usage text and the docs must all
describe the same version.

Checks:
  * CoopPlugin.PluginVersion -> V; csproj <Version> == V
  * bin/Release/BomberCrewMultiplayer.dll exists and contains the UTF-16 version string
  * installed plugin DLL (game folder) has the same SHA-256 as the built DLL
 * dist/BomberCrew_multiplayer_Mod VV/BepInEx/plugins/BomberCrewMultiplayer.dll same SHA-256
 * dist/BomberCrew_multiplayer_Mod VV.zip exists; its DLL entry has the same SHA-256;
    its 使用说明.txt mentions V and its header carries V
  * dist/.../使用说明.txt mentions V
  * docs/release-notes/vV.md exists; README.md carries "当前版本 vV"

Usage:  python tools/check-artifacts.py [path-to-installed-dll]
Exit 0 = ARTIFACTS CONSISTENT (or SKIPPED when the game folder is absent).
"""
import hashlib
import os
import re
import sys
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PLUGIN = os.path.join(ROOT, 'BomberCrewMultiplayer', 'CoopPlugin.cs')
CSPROJ = os.path.join(ROOT, 'BomberCrewMultiplayer', 'BomberCrewMultiplayer.csproj')
BIN_DLL = os.path.join(ROOT, 'BomberCrewMultiplayer', 'bin', 'Release', 'BomberCrewMultiplayer.dll')
DEFAULT_INSTALLED = r'D:\steam\steamapps\common\BomberCrew\BepInEx\plugins\BomberCrewMultiplayer.dll'


def sha256(path):
    h = hashlib.sha256()
    with open(path, 'rb') as f:
        for chunk in iter(lambda: f.read(1 << 20), b''):
            h.update(chunk)
    return h.hexdigest()


def main():
    installed = sys.argv[1] if len(sys.argv) > 1 else DEFAULT_INSTALLED
    src = open(PLUGIN, encoding='utf-8').read()
    m = re.search(r'PluginVersion\s*=\s*"([^"]+)"', src)
    if not m:
        print('RESULT: PROBLEMS FOUND (PluginVersion not found)')
        return 1
    ver = m.group(1)
    print('plugin version: %s' % ver)

    ok = True
    problems = []

    def bad(msg):
        nonlocal ok
        ok = False
        problems.append(msg)
        print('  [FAIL] ' + msg)

    def good(msg):
        print('  [OK]   ' + msg)

    # 1. csproj
    cs = open(CSPROJ, encoding='utf-8').read()
    cm = re.search(r'<Version>([^<]+)</Version>', cs)
    if cm and cm.group(1).strip() == ver:
        good('csproj <Version> == %s' % ver)
    else:
        bad('csproj <Version> is %r, expected %s' % (cm.group(1) if cm else None, ver))

    # 2. built DLL + version string
    if not os.path.isfile(BIN_DLL):
        bad('built DLL missing: ' + BIN_DLL)
        built_hash = None
    else:
        built_hash = sha256(BIN_DLL)
        data = open(BIN_DLL, 'rb').read()
        if ver.encode('utf-16-le') in data:
            good('built DLL contains UTF-16 version string %s (%d bytes)' % (ver, len(data)))
        else:
            bad('built DLL does NOT contain version string ' + ver)

    # 3. installed DLL
    if not os.path.isfile(installed):
        print('  [SKIP] installed DLL not found (%s) - artifact comparison skipped' % installed)
        installed_hash = None
    else:
        installed_hash = sha256(installed)
        if built_hash and installed_hash == built_hash:
            good('installed DLL == built DLL')
        else:
            bad('installed DLL is stale (hash differs from built DLL)')

    # 3b. installation layout (only when the game folder is present): doorstop +
    #     BepInEx core must sit next to the plugin; no stale old-name plugin.
    if os.path.isfile(installed):
        game_root = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(installed))))
        need = [
            ('winhttp.dll', os.path.join(game_root, 'winhttp.dll')),
            ('doorstop_config.ini', os.path.join(game_root, 'doorstop_config.ini')),
            ('BepInEx/core/BepInEx.dll', os.path.join(game_root, 'BepInEx', 'core', 'BepInEx.dll')),
            ('BepInEx/core/0Harmony.dll', os.path.join(game_root, 'BepInEx', 'core', '0Harmony.dll')),
        ]
        for label, path in need:
            if os.path.isfile(path):
                good('install: %s present' % label)
            else:
                bad('install: %s missing (BepInEx install incomplete)' % label)
        stale = os.path.join(os.path.dirname(os.path.abspath(installed)), 'BomberCrewDualMouse.dll')
        if os.path.isfile(stale):
            bad('install: stale BomberCrewDualMouse.dll present in plugins (should be removed)')
        else:
            good('install: no stale BomberCrewDualMouse.dll in plugins')

    # 4. dist folder + zip
    dist_name = 'BomberCrew_multiplayer_Mod V%s' % ver
    dist_dir = os.path.join(ROOT, 'dist', dist_name)
    dist_dll = os.path.join(dist_dir, 'BepInEx', 'plugins', 'BomberCrewMultiplayer.dll')
    usage = os.path.join(dist_dir, '使用说明.txt')
    zip_path = os.path.join(ROOT, 'dist', dist_name + '.zip')
    if os.path.isfile(dist_dll):
        if built_hash and sha256(dist_dll) == built_hash:
            good('dist folder DLL == built DLL')
        else:
            bad('dist folder DLL is stale')
    else:
        bad('dist folder DLL missing: ' + dist_dll)

    if os.path.isfile(usage):
        txt = open(usage, encoding='utf-8-sig').read()
        head = '\n'.join(txt.splitlines()[:12])
        if ('v' + ver) in txt:
            good('dist usage txt mentions v%s' % ver)
        else:
            bad('dist usage txt does not mention v%s' % ver)
        if ver in head:
            good('dist usage txt header carries %s' % ver)
        else:
            bad('dist usage txt header does not carry %s' % ver)
    else:
        bad('dist usage txt missing')

    if os.path.isfile(zip_path):
        try:
            with zipfile.ZipFile(zip_path) as z:
                names = z.namelist()
                dll_name = None
                for n in names:
                    if n.replace('\\', '/').endswith('BepInEx/plugins/BomberCrewMultiplayer.dll'):
                        dll_name = n
                        break
                if dll_name is None:
                    bad('zip has no plugin DLL entry')
                else:
                    h = hashlib.sha256(z.read(dll_name)).hexdigest()
                    if built_hash and h == built_hash:
                        good('zip DLL == built DLL (%d entries, %d bytes)' % (len(names), os.path.getsize(zip_path)))
                    else:
                        bad('zip DLL is stale')
                usage_name = None
                for n in names:
                    if n.replace('\\', '/').endswith('使用说明.txt') and n.count('/') <= 1:
                        usage_name = n
                        break
                if usage_name is None:
                    bad('zip has no top-level usage txt entry')
                else:
                    zt = z.read(usage_name).decode('utf-8-sig', errors='replace')
                    if ver in zt:
                        good('zip usage txt carries %s' % ver)
                    else:
                        bad('zip usage txt does not carry %s' % ver)
        except Exception as e:
            bad('zip unreadable: %s' % e)
    else:
        bad('zip package missing: ' + zip_path)

    # 5. docs
    rel = os.path.join(ROOT, 'docs', 'release-notes', 'v%s.md' % ver)
    if os.path.isfile(rel):
        good('docs/release-notes/v%s.md exists' % ver)
    else:
        bad('docs/release-notes/v%s.md missing' % ver)
    readme = os.path.join(ROOT, 'README.md')
    if os.path.isfile(readme):
        rt = open(readme, encoding='utf-8').read()
        if ('当前版本 v' + ver) in rt:
            good('README.md carries the current version marker v%s' % ver)
        else:
            bad('README.md does not carry the current version marker v%s' % ver)
    else:
        bad('README.md missing')

    print('RESULT:', 'ARTIFACTS CONSISTENT' if ok else 'ARTIFACTS INCONSISTENT')
    if problems:
        print('problems:')
        for p in problems:
            print('  - ' + p)
    return 0 if ok else 1


if __name__ == '__main__':
    sys.exit(main())
