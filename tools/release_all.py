#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把所有历史版本的安装包批量发布到 GitHub Releases。

用法（在项目根目录）：
    set GITHUB_TOKEN=github_pat_xxx        # cmd
    $env:GITHUB_TOKEN='github_pat_xxx'     # PowerShell
    python tools/release_all.py [--dry-run] [--only v1.3.20,v1.0.2] [--from v1.0.4] [--to v1.3.18]
    python tools/release_all.py --token-file path\\to\\token.txt

做的事情：
  1. 枚举 dist/BomberCrew_multiplayer_Mod V<版本>.zip（按版本号自然排序，从旧到新）
  2. 每个版本：读 docs/release-notes/v<版本>.md 作为 Release 正文（没有就用兜底文案），
     末尾追加「安装包文件名 / 大小 / SHA-256 / 安装方法 / 最新版链接」
  3. 建 release（tag 已存在则复用；不存在的 tag 由 GitHub 按 target_commitish 创建）
  4. 上传 zip 作为附件（同名 BomberCrew_multiplayer_Mod V<版本>.zip）；同名附件内容一致则跳过，
     不一致则删掉重传；正文/标题有变化则 PATCH 更新
  5. 按版本号从旧到新创建，最后创建的是当前最新版 → GitHub 自动标为 Latest

幂等：可以反复跑，已发布且内容一致的 release/附件不会重复上传。
Token 权限要求（fine-grained PAT）：Repository access 选中本仓库，
Permissions -> Contents: Read and write。
"""

import argparse
import hashlib
import json
import os
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OWNER_REPO = "123fa98/bombercrew-multiplayer"
API = "https://api.github.com"
RELEASES_URL = "https://github.com/%s/releases" % OWNER_REPO
LATEST_VERSION = "1.6.0"

# 没有源码提交的版本：Release tag 指向的提交（GitHub 会按此创建 tag）。
#   - v0.8.0 / v0.9.0 / v1.0.2 有对应提交；
#   - v0.2 ~ v0.7.0 早于仓库首个提交，指向首个提交；
#   - v1.0.4 ~ v1.3.18 的源码随 v1.3.20 的提交一并入库，指向该提交。
FIRST_COMMIT = "24c8abf06b56cec9818979cdaee2677ed1815f76"
FINAL_COMMIT = "feff1bbb6ae09fe22223b842dd84ba669135c5e4"
TAG_COMMITS = {
    "0.8.0": "24c8abf06b56cec9818979cdaee2677ed1815f76",
    "0.9.0": "736b730ed99af9874719b8b9a20d5cb479760b58",
    "1.0.2": "c8b3a78b80a116f6491e14f39922ec38bbfd8a72",
    # 以下三个 tag 仓库里已存在，target_commitish 会被 GitHub 忽略
    "0.9.1": "dbb567ca76f6aed421d99611422e15937e1d51e1",
    "1.0.0": "ee45e05a83ba7dc9e8dfa7cd52309436f2375bfe",
    "1.0.1": "52d522cb07e954d03e7d1cdfa973d711fb35313d",
    # v1.3.21 ~ v1.4.1 都是独立提交（tag 已存在，target_commitish 会被 GitHub 忽略）
    "1.3.20": "feff1bbb6ae09fe22223b842dd84ba669135c5e4",
    "1.3.21": "9ea01a54a5dc3cf87f1cb99cbea3eb5c475439a1",
    "1.3.22": "a533b8056bcfd2352e9acf5649f6b0ea4a1229a9",
    "1.3.23": "0219f9ece1a13d8d9a99304a6c78883266e4d4f7",
    "1.4.0": "2f5db691cfaef843957cb5ce355d29523fe3d66a",
    "1.4.1": "2a758807bce725e8f654735a58befa9241032858",
    "1.5.0": "aab429bc618a174552ef708d57530035ec8b5138",
    "1.6.0": "e5e2ed647485a7b5bc0d05ef1534f9dbd6b68ef6",
}
PREHISTORY = ("0.2", "0.3", "0.4", "0.5.1", "0.6.0", "0.7.0")


def vkey(version):
    return tuple(int(x) for x in version.split("."))


def discover():
    """返回 [(version, zip_path)]，按版本号从旧到新。"""
    out = []
    dist = os.path.join(ROOT, "dist")
    for name in os.listdir(dist):
        m = re.match(r"^BomberCrew_multiplayer_Mod V([0-9][0-9.]*)\.zip$", name)
        if m:
            out.append((m.group(1), os.path.join(dist, name)))
    out.sort(key=lambda p: vkey(p[0]))
    return out


def notes_for(version):
    path = os.path.join(ROOT, "docs", "release-notes", "v%s.md" % version)
    if os.path.exists(path):
        return open(path, encoding="utf-8").read().strip()
    return "Bomber Crew 双实例联机 Mod v%s。" % version


def history_note(version):
    if version == LATEST_VERSION:
        return ""
    if version in PREHISTORY:
        return ("> 历史构建：早于本仓库首个提交（v0.8.0），源码未单独入库；"
                "本 Release 的 tag 指向首个提交 `%s`。" % FIRST_COMMIT[:7])
    if version in TAG_COMMITS:
        return ("> 历史构建：tag 指向该版本对应的提交 `%s`。"
                % TAG_COMMITS[version][:7])
    return ("> 历史构建：本版本源码随 v1.3.20 的提交 `%s` 一并入库（中间版本未逐版提交），"
            "tag 指向该提交。" % FINAL_COMMIT[:7])


def build_body(version, zip_path):
    blob = open(zip_path, "rb").read()
    digest = hashlib.sha256(blob).hexdigest()
    parts = [notes_for(version)]
    hn = history_note(version)
    if hn:
        parts.append("---\n\n" + hn)
    footer = [
        "---",
        "",
        "- **安装包**：`BomberCrew_multiplayer_Mod V%s.zip`（%d 字节，SHA-256 `%s`）" % (version, len(blob), digest),
        "- **安装**：完全退出游戏，把压缩包内容解压到游戏根目录（与 `BomberCrew.exe` 同级）",
        "- **全部版本**：[Releases 页面](%s)" % RELEASES_URL,
    ]
    if version == LATEST_VERSION:
        footer.append("- **这是当前最新版**")
    else:
        footer.append("- **最新版**：[v%s](%s/tag/v%s)" % (LATEST_VERSION, RELEASES_URL, LATEST_VERSION))
    parts.append("\n".join(footer))
    return "\n\n".join(parts) + "\n", digest, len(blob)


class ApiError(Exception):
    def __init__(self, status, message):
        Exception.__init__(self, "HTTP %d: %s" % (status, message))
        self.status = status
        self.message = message


def _request(req, timeout=120, retries=5):
    last = None
    for attempt in range(retries):
        try:
            with urllib.request.urlopen(req, timeout=timeout) as r:
                payload = r.read()
                return json.loads(payload) if payload else {}
        except urllib.error.HTTPError as e:
            detail = e.read().decode("utf-8", "replace")
            try:
                detail = json.loads(detail).get("message", detail)
            except Exception:
                pass
            last = ApiError(e.code, detail)
            retryable = e.code in (403, 429, 500, 502, 503, 504)
            if not retryable or attempt == retries - 1:
                raise last
            wait = e.headers.get("Retry-After")
            try:
                wait = float(wait)
            except Exception:
                wait = 2.0 * (attempt + 1)
            print("  ! HTTP %d (%s)，%.0fs 后重试..." % (e.code, str(detail)[:80], wait))
            time.sleep(wait)
        except (urllib.error.URLError, TimeoutError, OSError) as e:
            last = e
            if attempt == retries - 1:
                raise
            wait = 2.0 * (attempt + 1)
            print("  ! 网络错误 (%s)，%.0fs 后重试..." % (str(e)[:80], wait))
            time.sleep(wait)
    raise last


def api(method, path, token, data=None, allow_404=False):
    body = json.dumps(data, ensure_ascii=False).encode("utf-8") if data is not None else None
    req = urllib.request.Request(API + path, data=body, method=method)
    req.add_header("Authorization", "Bearer " + token)
    req.add_header("Accept", "application/vnd.github+json")
    req.add_header("User-Agent", "bombercrew-coop-release-all")
    if body is not None:
        req.add_header("Content-Type", "application/json")
    try:
        return _request(req)
    except ApiError as e:
        if allow_404 and e.status == 404:
            return None
        if e.status == 403 and "not accessible" in str(e.message):
            raise SystemExit(
                "403：Token 没有写权限。\n"
                "  GitHub -> Settings -> Developer settings -> Personal access tokens ->\n"
                "  Fine-grained tokens -> 该 Token -> Permissions -> Contents: Read and write"
            )
        raise


def upload_asset(upload_url, asset_name, blob, token):
    req = urllib.request.Request(
        upload_url + "?name=" + urllib.parse.quote(asset_name),
        data=blob, method="POST")
    req.add_header("Authorization", "Bearer " + token)
    req.add_header("Accept", "application/vnd.github+json")
    req.add_header("User-Agent", "bombercrew-coop-release-all")
    req.add_header("Content-Type", "application/zip")
    return _request(req, timeout=300)


def publish(version, zip_path, token, dry_run, delay):
    tag = "v" + version
    asset_name = "BomberCrew_multiplayer_Mod V%s.zip" % version
    body, digest, size = build_body(version, zip_path)
    name = "%s — Bomber Crew 联机 Mod" % tag
    blob = open(zip_path, "rb").read()
    target = TAG_COMMITS.get(version) or (FIRST_COMMIT if version in PREHISTORY else FINAL_COMMIT)

    if dry_run:
        print("[dry-run] %-7s asset=%s size=%d sha=%s tag->%s" % (tag, asset_name, size, digest[:16], target[:7]))
        return "dry-run"

    rel = api("GET", "/repos/%s/releases/tags/%s" % (OWNER_REPO, tag), token, allow_404=True)
    created = False
    if rel is None:
        rel = api("POST", "/repos/%s/releases" % OWNER_REPO, token, data={
            "tag_name": tag,
            "target_commitish": target,
            "name": name,
            "body": body,
            "draft": False,
            "prerelease": False,
        })
        created = True
    else:
        patch = {}
        if (rel.get("name") or "") != name:
            patch["name"] = name
        if (rel.get("body") or "").strip() != body.strip():
            patch["body"] = body
        if patch:
            rel = api("PATCH", "/repos/%s/releases/%d" % (OWNER_REPO, rel["id"]), token, data=patch)

    rel_id = rel["id"]
    upload_url = rel["upload_url"].split("{")[0]
    assets = api("GET", "/repos/%s/releases/%d/assets" % (OWNER_REPO, rel_id), token) or []
    same = None
    for a in assets:
        if a.get("name") == asset_name:
            same = a
        elif (a.get("name") or "").lower().endswith(".zip"):
            api("DELETE", "/repos/%s/releases/assets/%d" % (OWNER_REPO, a["id"]), token)
            print("  - 删除旧附件 %s" % a["name"])

    if same is not None:
        remote_digest = (same.get("digest") or "").lower()
        if remote_digest == "sha256:" + digest:
            print("  = 附件已是最新，跳过上传")
            return "reused" if not created else "created"
        if same.get("size") == size and not remote_digest:
            print("  = 附件大小一致（无 digest），跳过上传")
            return "reused" if not created else "created"
        api("DELETE", "/repos/%s/releases/assets/%d" % (OWNER_REPO, same["id"]), token)
        print("  - 删除内容不一致的旧附件 %s" % same["name"])

    asset = upload_asset(upload_url, asset_name, blob, token)
    print("  + 上传 %s (%.0f KB)" % (asset["name"], asset["size"] / 1024.0))
    return "created" if created else "updated"


def main():
    ap = argparse.ArgumentParser(description="批量发布所有历史版本到 GitHub Releases")
    ap.add_argument("--dry-run", action="store_true", help="只列出计划，不调用写 API")
    ap.add_argument("--only", default="", help="只处理这些版本，逗号分隔，如 v1.3.20,v1.0.2")
    ap.add_argument("--from", dest="from_v", default="", help="起始版本（含），如 v1.0.4")
    ap.add_argument("--to", dest="to_v", default="", help="结束版本（含），如 v1.3.18")
    ap.add_argument("--token-file", default="", help="从文件读 token（环境变量 GITHUB_TOKEN/GH_TOKEN 优先）")
    ap.add_argument("--delay", type=float, default=1.0, help="每发布一个版本后等待秒数（默认 1.0）")
    args = ap.parse_args()

    token = os.environ.get("GITHUB_TOKEN") or os.environ.get("GH_TOKEN") or ""
    if not token and args.token_file and os.path.exists(args.token_file):
        token = open(args.token_file, encoding="utf-8").read().strip()
    if not token and not args.dry_run:
        raise SystemExit("请先设置环境变量 GITHUB_TOKEN，或用 --token-file 指定文件")

    items = discover()
    if not items:
        raise SystemExit("dist/ 下没有找到 BomberCrew_multiplayer_Mod V*.zip")
    if args.only:
        want = set(x.strip().lstrip("v") for x in args.only.split(",") if x.strip())
        items = [it for it in items if it[0] in want]
    if args.from_v:
        items = [it for it in items if vkey(it[0]) >= vkey(args.from_v.lstrip("v"))]
    if args.to_v:
        items = [it for it in items if vkey(it[0]) <= vkey(args.to_v.lstrip("v"))]

    print("共 %d 个版本待发布：%s" % (len(items), ", ".join("v" + v for v, _ in items)))
    counts = {}
    failed = []
    for i, (version, zip_path) in enumerate(items, 1):
        print("[%d/%d] v%s" % (i, len(items), version))
        try:
            result = publish(version, zip_path, token, args.dry_run, args.delay)
            counts[result] = counts.get(result, 0) + 1
        except SystemExit:
            raise
        except Exception as e:
            failed.append((version, str(e)))
            print("  ! 失败：%s" % e)
        if args.delay and i < len(items) and not args.dry_run:
            time.sleep(args.delay)

    print("完成：%s" % ", ".join("%s=%d" % (k, v) for k, v in sorted(counts.items())))
    if failed:
        print("失败 %d 个：" % len(failed))
        for version, err in failed:
            print("  v%s: %s" % (version, err))
        sys.exit(1)
    if not args.dry_run:
        print("Releases 页面：%s" % RELEASES_URL)


if __name__ == "__main__":
    main()
