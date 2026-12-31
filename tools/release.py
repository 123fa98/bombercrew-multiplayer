#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""发布到 GitHub Releases。

用法（在项目根目录）：
    set GITHUB_TOKEN=github_pat_xxx        # cmd
    export GITHUB_TOKEN=github_pat_xxx     # bash
    python tools/release.py [--notes-file NOTES.md] [--draft]

做的事情：
  1. 从 BomberCrewMultiplayer.csproj 读 <Version>
  2. 找到 dist/BomberCrew_multiplayer_Mod V<版本>.zip（没有就先跑 tools/pack.py）
  3. 建 tag + release（已存在则复用）
  4. 上传 zip 作为 Release 附件（已存在同名附件则先删后传）

Token 权限要求（fine-grained PAT）：
  Repository access: 选中本仓库
  Permissions -> Contents: Read and write     <-- Release 必须这一项
"""

import json
import os
import re
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OWNER_REPO = "123fa98/bombercrew-multiplayer"
API = "https://api.github.com"


def read_version():
    csproj = os.path.join(ROOT, "BomberCrewMultiplayer", "BomberCrewMultiplayer.csproj")
    text = open(csproj, encoding="utf-8").read()
    m = re.search(r"<Version>([^<]+)</Version>", text)
    if not m:
        raise SystemExit("csproj 里找不到 <Version>")
    return m.group(1).strip()


def call(method, path, token, data=None, raw=None, content_type="application/json"):
    url = API + path
    body = None
    if raw is not None:
        body = raw
    elif data is not None:
        body = json.dumps(data, ensure_ascii=False).encode("utf-8")
    req = urllib.request.Request(url, data=body, method=method)
    req.add_header("Authorization", "Bearer " + token)
    req.add_header("Accept", "application/vnd.github+json")
    req.add_header("User-Agent", "bombercrew-coop-release")
    if body is not None:
        req.add_header("Content-Type", content_type)
    try:
        with urllib.request.urlopen(req, timeout=90) as r:
            payload = r.read()
            return json.loads(payload) if payload else {}
    except urllib.error.HTTPError as e:
        detail = e.read().decode("utf-8", "replace")
        try:
            detail = json.loads(detail).get("message", detail)
        except Exception:
            pass
        if e.code == 403 and "not accessible" in str(detail):
            raise SystemExit(
                "403：Token 没有写权限。\n"
                "  GitHub -> Settings -> Developer settings -> Personal access tokens ->\n"
                "  Fine-grained tokens -> 该 Token -> Permissions -> Contents: Read and write"
            )
        raise SystemExit("HTTP %d %s %s\n%s" % (e.code, method, path, detail))


def main():
    token = os.environ.get("GITHUB_TOKEN") or os.environ.get("GH_TOKEN")
    if not token:
        raise SystemExit("请先设置环境变量 GITHUB_TOKEN")

    version = read_version()
    tag = "v" + version
    # v1.5.0: 本地包名与 Release 附件名统一为 "BomberCrew_multiplayer_Mod V<版本>.zip"
    # （ASCII + 空格；上传时 URL 编码。旧版的 BomberCrewCoop_v*.zip 由 release_all 改名）。
    name = "BomberCrew_multiplayer_Mod V%s.zip" % version
    asset_name = name
    asset_path = os.path.join(ROOT, "dist", name)
    if not os.path.exists(asset_path):
        print("dist/%s 不存在，先打包..." % name)
        subprocess.check_call([sys.executable, os.path.join(ROOT, "tools", "pack.py")])
    if not os.path.exists(asset_path):
        raise SystemExit("打包后仍然找不到 " + asset_path)

    notes = ""
    nf = None
    argv = sys.argv[1:]
    if "--notes-file" in argv:
        nf = argv[argv.index("--notes-file") + 1]
    if nf and os.path.exists(nf):
        notes = open(nf, encoding="utf-8").read()
    draft = "--draft" in argv

    # 1) release（幂等）
    try:
        rel = call("GET", "/repos/%s/releases/tags/%s" % (OWNER_REPO, tag), token)
        print("复用已有 release:", rel.get("html_url"))
    except SystemExit:
        rel = call("POST", "/repos/%s/releases" % OWNER_REPO, token, data={
            "tag_name": tag,
            "target_commitish": "main",
            "name": "%s — Bomber Crew 联机 Mod" % tag,
            "body": notes or ("Bomber Crew 双实例联机 Mod %s" % tag),
            "draft": draft,
            "prerelease": False,
        })
        print("已创建 release:", rel.get("html_url"))

    rel_id = rel["id"]
    upload_url = rel["upload_url"].split("{")[0]

    # 2) 清掉本 release 下所有 zip 附件（含历史上传时被 GitHub 规范化过的中文名）
    for a in call("GET", "/repos/%s/releases/%d/assets" % (OWNER_REPO, rel_id), token) or []:
        if (a.get("name") or "").lower().endswith(".zip"):
            call("DELETE", "/repos/%s/releases/assets/%d" % (OWNER_REPO, a["id"]), token)
            print("删除旧附件:", a["name"])

    # 3) 上传
    blob = open(asset_path, "rb").read()
    req = urllib.request.Request(
        upload_url + "?name=" + urllib.parse.quote(asset_name),
        data=blob, method="POST")
    req.add_header("Authorization", "Bearer " + token)
    req.add_header("Accept", "application/vnd.github+json")
    req.add_header("User-Agent", "bombercrew-coop-release")
    req.add_header("Content-Type", "application/zip")
    try:
        with urllib.request.urlopen(req, timeout=300) as r:
            asset = json.loads(r.read())
    except urllib.error.HTTPError as e:
        raise SystemExit("上传失败 HTTP %d: %s" % (e.code, e.read().decode("utf-8", "replace")[:300]))

    print("已上传 %s (%.0f KB)" % (asset["name"], asset["size"] / 1024.0))
    print("下载地址:", asset["browser_download_url"])
    print("Release 页面:", rel["html_url"])


if __name__ == "__main__":
    main()
