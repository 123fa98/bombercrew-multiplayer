"""把 dist/BomberCrew_multiplayer_Mod V<版本>/ 重新打包成同名 zip。

版本号从 BomberCrewMultiplayer.csproj 的 <Version> 读，保证和插件一致。
用法： python tools/pack.py
"""
import os
import re
import sys
import zipfile

try:
    sys.stdout.reconfigure(errors="replace")
except Exception:
    pass

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CSPROJ = os.path.join(ROOT, "BomberCrewMultiplayer", "BomberCrewMultiplayer.csproj")


def read_version():
    with open(CSPROJ, "r", encoding="utf-8") as f:
        text = f.read()
    m = re.search(r"<Version>([^<]+)</Version>", text)
    if not m:
        raise SystemExit("csproj 里没有 <Version>")
    return m.group(1).strip()


def main():
    version = read_version()
    # v1.5.0: file naming format changed to "BomberCrew_multiplayer_Mod V<version>"
    name = "BomberCrew_multiplayer_Mod V" + version
    src = os.path.join(ROOT, "dist", name)
    out = os.path.join(ROOT, "dist", name + ".zip")

    if not os.path.isdir(src):
        raise SystemExit("打包目录不存在: " + src)

    if os.path.exists(out):
        os.remove(out)

    count = 0
    with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
        for root, dirs, files in os.walk(src):
            for fn in files:
                p = os.path.join(root, fn)
                z.write(p, os.path.relpath(p, src).replace("\\", "/"))
                count += 1

    size = os.path.getsize(out) / 1024.0 / 1024.0
    print("packed %d files -> %s (%.2f MB)" % (count, out, size))


if __name__ == "__main__":
    main()
