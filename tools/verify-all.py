#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""Run every static gate + automated transport test in one go.

    python tools/verify-all.py        (from the repository root)

Steps:
  1. build tools (VerifyPatches, ActionAudit) + the plugin (Release, no install)
  2. tools/ActionAudit      -> 182 verified / 0 warnings / 0 failures
  3. tools/VerifyPatches    -> ALL PATCH TARGETS VERIFIED
  4. tools/check-patch-coverage.py -> ALL PATCH CLASSES COVERED
  5. tools/check-kinds.py   -> KIND SPACE CLEAN
  6. test/NetTest           -> 84 passed / 0 failed   (~17 s, uses real loopback TCP)
Exit code 0 only if every step passes.
"""
import os
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def run(title, args, expect=None, tail=3):
    cmd = args if isinstance(args, list) else [args]
    print('\n== %s ==' % title)
    try:
        p = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True,
                           encoding='utf-8', errors='replace')
    except Exception as e:
        print('  ERROR launching: %s' % e)
        return False
    out = (p.stdout or '') + (p.stderr or '')
    lines = [l for l in out.splitlines() if l.strip()]
    for l in lines[-tail:]:
        print('  | ' + l)
    ok = (p.returncode == 0)
    if expect and expect not in out:
        ok = False
        print('  ! expected marker not found: %s' % expect)
    print('  => ' + ('PASS' if ok else 'FAIL (exit %d)' % p.returncode))
    return ok


def main():
    ok = True
    ok &= run('build plugin', ['dotnet', 'build',
                               'BomberCrewMultiplayer/BomberCrewMultiplayer.csproj',
                               '-c', 'Release', '-p:InstallOnBuild=false', '-v', 'q', '--nologo'],
              expect=None, tail=3)
    ok &= run('build VerifyPatches', ['dotnet', 'build', 'tools/VerifyPatches/VerifyPatches.csproj',
                                      '-c', 'Release', '-v', 'q', '--nologo'], tail=2)
    ok &= run('build ActionAudit', ['dotnet', 'build', 'tools/ActionAudit/ActionAudit.csproj',
                                    '-c', 'Release', '-v', 'q', '--nologo'], tail=2)
    ok &= run('build CheckPatchParams', ['dotnet', 'build', 'tools/CheckPatchParams/CheckPatchParams.csproj',
                                         '-c', 'Release', '-v', 'q', '--nologo'], tail=2)
    ok &= run('ActionAudit', ['dotnet', 'tools/ActionAudit/bin/Release/net8.0/ActionAudit.dll', '.'],
              expect='0 failures', tail=2)
    ok &= run('VerifyPatches', ['dotnet', 'tools/VerifyPatches/bin/Release/net8.0/VerifyPatches.dll',
                                'gamedlls/Assembly-CSharp.dll'],
              expect='ALL PATCH TARGETS VERIFIED', tail=2)
    ok &= run('patch coverage', [sys.executable, 'tools/check-patch-coverage.py'],
              expect='ALL PATCH CLASSES COVERED', tail=2)
    ok &= run('patch params', ['dotnet', 'tools/CheckPatchParams/bin/Release/net8.0/CheckPatchParams.dll', '.'],
              expect='0 bad', tail=1)
    ok &= run('patch safety', [sys.executable, 'tools/check-patch-safety.py'],
              expect='PATCH SAFETY CLEAN', tail=2)
    ok &= run('kind space', [sys.executable, 'tools/check-kinds.py'],
              expect='KIND SPACE CLEAN', tail=2)
    ok &= run('follow guard', [sys.executable, 'tools/check-following.py'],
              expect='FOLLOW GUARD CLEAN', tail=2)
    ok &= run('field coverage', [sys.executable, 'tools/check-fields.py'],
              expect='FIELD COVERAGE CLEAN', tail=2)
    ok &= run('docs consistency', [sys.executable, 'tools/check-docs.py'],
              expect='DOCS CONSISTENT', tail=2)
    # artifact consistency only makes sense once the current version has been
    # installed + packaged (dist zip exists); skip cleanly before that.
    ver = ''
    try:
        import re
        src = open(os.path.join(ROOT, 'BomberCrewMultiplayer', 'CoopPlugin.cs'), encoding='utf-8').read()
        m = re.search(r'PluginVersion\s*=\s*"([^"]+)"', src)
        if m:
            ver = m.group(1)
    except Exception:
        pass
    zip_path = os.path.join(ROOT, 'dist', 'BomberCrew_multiplayer_Mod V%s.zip' % ver)
    if ver and os.path.isfile(zip_path):
        ok &= run('artifact consistency', [sys.executable, 'tools/check-artifacts.py'],
                  expect='ARTIFACTS CONSISTENT', tail=2)
    else:
        print('\n== artifact consistency ==')
        print('  => SKIP (no dist package for v%s yet)' % (ver or '?'))
    ok &= run('transport tests', ['dotnet', 'run', '--project', 'test/NetTest.csproj', '-c', 'Release', '--quiet'],
              expect='0 failed', tail=2)
    print('\n============================================')
    print('ALL GATES PASSED' if ok else 'SOME GATES FAILED')
    return 0 if ok else 1


if __name__ == '__main__':
    sys.exit(main())
