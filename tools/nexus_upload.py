#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Nexus Mods Upload API (v3, open beta) 上传工具 —— Bomber Crew 联机 Mod 专用。

Nexus Mods 在 2026 年开放了官方 Upload API（v3，Open Beta），可以不用打开网页直接上传
新的 mod 文件 / 给已有文件加新版本 / 追加 changelog。

  API 文档（官方 OpenAPI）：https://api.nexusmods.com/openapi.yaml
  API 根地址             ：https://api.nexusmods.com/v3
  认证                   ：请求头 `apikey: <个人 API Key>`
  API Key 获取页面       ：https://www.nexusmods.com/settings/api-keys
  （官方 GitHub Action  ：https://github.com/Nexus-Mods/upload-action —— 本脚本的流程与它一致）

API Key 的读取顺序（不会打印、不会写进日志/仓库）：
  1. --api-key-file <路径>
  2. 环境变量 NEXUS_API_KEY / NEXUSMODS_API_KEY
  3. %USERPROFILE%\\.nexus-apikey
  4. <仓库上一级>\\_secrets\\nexus_api_key.txt   （即 D:\\bc\\WorkSpace\\_secrets\\nexus_api_key.txt）
  5. <仓库>\\.nexus-apikey                       （已在 .gitignore 里忽略）

子命令（前三个只读，不修改任何东西）：
  mods                     列出当前 API Key 所属账号名下的 mod（GET /team-mods）
  files --mod <mod>        列出某个 mod 的文件（GET /mods/{id}/files）
  inspect --mod <mod>      同时列出 mod 信息与文件（排错用）
  upload                   给【已有文件】上传一个新版本（POST /uploads → PUT → finalise → POST /mod-files/{file_id}/versions）
  upload-new               在【已有 mod 页面】下新建一个文件（POST /mod-files；用于该 mod 还没有任何文件时）
  rename-file              改【已有文件（文件组）】的名字（PUT /mod-files/{id} {name}；版本自己的 name 在上传时给 --name）

  <mod> 可以写 mod 的 UUID、游戏内数字 ID（game_scoped_id，网页 URL /bombercrew/mods/<数字> 里的数字），
  或者 mod 名字的一部分。

例子：
  python tools/nexus_upload.py mods
  python tools/nexus_upload.py files --mod "Bomber Crew Co-op"
  # 给已有的主文件加一个新版本（先不加 --yes 只打印计划，不会真的上传）：
  python tools/nexus_upload.py upload --mod "Bomber Crew Co-op" --file-id "BomberCrew_multiplayer_Mod" ^
      --file "dist/BomberCrew_multiplayer_Mod V1.5.0.zip" --version 1.5.0 --yes
  # 该 mod 还一个文件都没有时，新建第一个文件：
  python tools/nexus_upload.py upload-new --mod "Bomber Crew Co-op" ^
      --file "dist/BomberCrew_multiplayer_Mod V1.5.0.zip" --version 1.5.0 --yes

安全：API Key 等同于账号写权限，只放在本机；不要提交到仓库、不要发到聊天里。泄露了就到
https://www.nexusmods.com/settings/api-keys 撤销（revoke）并重新生成。
"""
import argparse
import base64
import hashlib
import http.client
import json
import os
import ssl
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
API_BASE = (os.environ.get("NEXUS_API_BASE") or "https://api.nexusmods.com/v3").rstrip("/")
USER_AGENT = "bombercrew-coop-nexus-uploader/1.0 (+https://github.com/123fa98/bombercrew-multiplayer)"
DEFAULT_DOMAIN = "bombercrew"
MAX_DESCRIPTION = 255
KEY = ""          # filled in main(); never printed


# --------------------------------------------------------------------------
# API key
# --------------------------------------------------------------------------
def _read_key_file(path):
    try:
        raw = open(path, "rb").read().decode("utf-8-sig", "replace")
    except OSError:
        return ""
    for line in raw.splitlines():
        s = line.strip().strip('"').strip("'").strip()
        if not s or s.startswith("#"):
            continue
        if s.lower().startswith("nexus_api_key=") or s.lower().startswith("nexusmods_api_key="):
            s = s.split("=", 1)[1].strip().strip('"').strip("'")
        return s
    return ""


def load_api_key(api_key_file=None):
    if api_key_file:
        k = _read_key_file(api_key_file)
        if not k:
            raise SystemExit("读不到 --api-key-file 里的 key: %s" % api_key_file)
        return k
    env = (os.environ.get("NEXUS_API_KEY") or os.environ.get("NEXUSMODS_API_KEY") or "").strip()
    if env:
        return env.strip('"').strip("'")
    candidates = [
        os.path.join(os.path.expanduser("~"), ".nexus-apikey"),
        os.path.join(os.path.dirname(ROOT), "_secrets", "nexus_api_key.txt"),
        os.path.join(ROOT, ".nexus-apikey"),
    ]
    for c in candidates:
        if os.path.isfile(c):
            k = _read_key_file(c)
            if k:
                print("[key] 使用 %s 里的 API Key（不显示内容）" % c)
                return k
    raise SystemExit(
        "没有找到 Nexus API Key。\n"
        "  1) 打开 https://www.nexusmods.com/settings/api-keys 生成一个个人 API Key；\n"
        "  2) 把它单独一行保存到 %s\n"
        "     （或设置环境变量 NEXUS_API_KEY，或用 --api-key-file 指定文件）；\n"
        "  3) 重新运行本命令。" % os.path.join(os.path.dirname(ROOT), "_secrets", "nexus_api_key.txt"))


# --------------------------------------------------------------------------
# HTTP helpers
# --------------------------------------------------------------------------
def _decode(raw):
    try:
        return json.loads(raw.decode("utf-8"))
    except Exception:
        return None


def call(method, path, body=None, timeout=120, quiet=False):
    """Call the Nexus v3 API with the apikey header. Returns parsed JSON (or None for empty)."""
    url = path if path.startswith("http") else API_BASE + path
    headers = {"apikey": KEY, "User-Agent": USER_AGENT, "Accept": "application/json"}
    data = None
    if body is not None:
        data = json.dumps(body, ensure_ascii=False).encode("utf-8")
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            raw = resp.read()
            status = resp.status
    except urllib.error.HTTPError as e:
        raw = e.read()
        detail = raw.decode("utf-8", "replace")
        hint = ""
        if e.code in (401, 403):
            hint = "\n（401/403：API Key 无效、已撤销，或该账号没有这个 mod 的权限）"
        raise SystemExit("API 错误 HTTP %d: %s %s%s\n%s" % (e.code, method, url.split("?")[0], hint, detail[:4000]))
    except urllib.error.URLError as e:
        raise SystemExit("网络错误: %s %s -> %s" % (method, url.split("?")[0], e.reason))
    if not quiet:
        print("  [api] %s %s -> HTTP %d" % (method, path.split("?")[0], status))
    if not raw:
        return None
    return _decode(raw)


def put_presigned(url, data, filename, md5_b64, timeout=300):
    """PUT the archive bytes to the presigned storage URL (no API key sent to storage!).

    Nexus requires Content-Disposition (attachment; filename="...") and Content-MD5 (base64)
    to be present and to match what was signed. Content-Type is not mentioned as signed; we
    try application/octet-stream first and retry without it if storage complains about the signature.
    """
    u = urllib.parse.urlsplit(url)
    if u.scheme not in ("https", "http") or not u.hostname:
        raise SystemExit("presigned_url 不合法: %r" % url[:80])
    base_headers = [
        ("Host", u.netloc),
        ("Content-Length", str(len(data))),
        ("Content-Disposition", 'attachment; filename="%s"' % filename),
        ("Content-MD5", md5_b64),
        ("User-Agent", USER_AGENT),
    ]
    path = u.path + ("?" + u.query if u.query else "")
    attempts = [
        ("with Content-Type: application/octet-stream", [("Content-Type", "application/octet-stream")] + base_headers),
        ("without Content-Type", base_headers),
    ]
    last = (0, "")
    for label, headers in attempts:
        print("  [put] %s (%d bytes, %s)" % (u.hostname, len(data), label))
        if u.scheme == "https":
            conn = http.client.HTTPSConnection(u.hostname, u.port or 443, timeout=timeout, context=ssl.create_default_context())
        else:
            conn = http.client.HTTPConnection(u.hostname, u.port or 80, timeout=timeout)
        try:
            conn.putrequest("PUT", path, skip_host=True, skip_accept_encoding=True)
            for k, v in headers:
                conn.putheader(k, v)
            conn.endheaders()
            conn.send(data)
            resp = conn.getresponse()
            body = resp.read().decode("utf-8", "replace")
            status = resp.status
            etag = resp.getheader("ETag")
            resp_headers = dict(resp.getheaders())
            conn.close()
        except Exception as e:  # noqa: BLE001 - report any transport error cleanly
            raise SystemExit("上传到存储失败: %s: %s" % (type(e).__name__, e))
        print("  [put] -> HTTP %d%s" % (status, (" ETag " + etag) if etag else ""))
        if 200 <= status < 300:
            return status, body, resp_headers
        last = (status, body)
        low = body.lower()
        if status in (400, 403) and ("signature" in low or "content-type" in low or "signedheaders" in low) and label.startswith("with"):
            print("  [put] 存储端签名校验不接受这个 Content-Type，去掉后重试同一份字节…")
            continue
        break
    raise SystemExit("上传到存储失败 HTTP %d\n%s" % (last[0], last[1][:2000]))


# --------------------------------------------------------------------------
# Discovery helpers (read-only)
# --------------------------------------------------------------------------
def _as_list(payload):
    """API responses are wrapped as {data: ...}. Return the inner value (list or dict)."""
    if isinstance(payload, dict) and "data" in payload:
        return payload["data"]
    return payload


def _first_list(obj):
    if isinstance(obj, list):
        return obj
    if isinstance(obj, dict):
        for v in obj.values():
            if isinstance(v, list):
                return v
    return []


def _mod_fields(m):
    game = m.get("game") or {}
    return {
        "uuid": m.get("id"),
        "game_scoped_id": m.get("game_scoped_id"),
        "name": m.get("name"),
        "domain": game.get("domain_name") or game.get("domain") or game.get("slug") or game.get("name") or "",
        "status": m.get("status"),
    }


def list_team_mods():
    payload = call("GET", "/team-mods")
    items = _as_list(payload)
    out = []
    for it in _first_list(items):
        m = it.get("mod", it) if isinstance(it, dict) else None
        if isinstance(m, dict):
            out.append(_mod_fields(m))
    return out


def get_mod_by_uuid(uuid):
    payload = call("GET", "/mods/%s" % urllib.parse.quote(str(uuid), safe=""))
    d = _as_list(payload)
    if isinstance(d, dict):
        return _mod_fields(d)
    return None


def get_mod_by_scoped(domain, game_scoped_id):
    payload = call("GET", "/games/%s/mods/%s" % (urllib.parse.quote(domain, safe=""), urllib.parse.quote(str(game_scoped_id), safe="")))
    d = _as_list(payload)
    if isinstance(d, dict):
        return _mod_fields(d)
    return None


def resolve_mod(ref, domain=DEFAULT_DOMAIN, verbose=True):
    """Resolve a user supplied mod reference to {uuid, game_scoped_id, name, domain}."""
    ref = str(ref).strip()
    try:
        mods = list_team_mods()
    except SystemExit as e:
        if verbose:
            print(str(e))
        raise
    if verbose:
        print("[mods] 你的账号名下有 %d 个 mod" % len(mods))
        for m in mods:
            print("  - %s | uuid=%s | game_scoped_id=%s | domain=%s" % (m["name"], m["uuid"], m["game_scoped_id"], m["domain"]))
    for m in mods:
        if ref == m["uuid"] or ref == str(m["game_scoped_id"]) or ref.lower() == (m["name"] or "").lower():
            return m
    hits = [m for m in mods if ref.lower() in (m["name"] or "").lower()]
    if len(hits) == 1:
        return hits[0]
    if len(hits) > 1:
        raise SystemExit("--mod %r 匹配到多个 mod：%s" % (ref, ", ".join("%s (%s)" % (h["name"], h["uuid"]) for h in hits)))
    # not in team-mods: try numeric game-scoped id, then uuid
    if ref.isdigit():
        m = get_mod_by_scoped(domain, ref)
        if m:
            return m
    if len(ref) >= 32:
        m = get_mod_by_uuid(ref)
        if m:
            return m
    raise SystemExit("找不到 mod %r（看上面 mods 列表里的 uuid / game_scoped_id / 名字）" % ref)


def list_mod_files(mod_uuid):
    payload = call("GET", "/mods/%s/files" % urllib.parse.quote(str(mod_uuid), safe=""))
    d = _as_list(payload)
    return _first_list(d)


def print_files(mod, files):
    print("[files] mod %s (%s) 共 %d 个文件:" % (mod.get("name"), mod.get("uuid"), len(files)))
    for f in files:
        if not isinstance(f, dict):
            continue
        print("  - name=%r\n      id(uuid)=%s  active=%s  versions=%s  archived=%s  last_upload=%s" % (
            f.get("name"), f.get("id"), f.get("is_active"), f.get("versions_count"), f.get("archived_count"), f.get("last_file_uploaded_at")))


def resolve_file_id(mod, files, ref):
    ref = str(ref).strip()
    for f in files:
        if not isinstance(f, dict):
            continue
        if ref == f.get("id") or ref == str(f.get("game_scoped_id")) or ref.lower() == (f.get("name") or "").lower():
            return f
    hits = [f for f in files if isinstance(f, dict) and ref.lower() in (f.get("name") or "").lower()]
    if len(hits) == 1:
        return hits[0]
    if len(hits) > 1:
        raise SystemExit("--file-id %r 匹配到多个文件：%s" % (ref, ", ".join("%s (%s)" % (h.get("name"), h.get("id")) for h in hits)))
    raise SystemExit("在 mod %r 的文件里找不到 %r（先运行 files 子命令看列表）" % (mod.get("name"), ref))


# --------------------------------------------------------------------------
# Upload flow
# --------------------------------------------------------------------------
def file_facts(path):
    data = open(path, "rb").read()
    md5 = hashlib.md5(data).digest()
    return {
        "data": data,
        "size": len(data),
        "filename": os.path.basename(path),
        "md5_hex": md5.hex(),
        "md5_b64": base64.b64encode(md5).decode("ascii"),
        "sha256": hashlib.sha256(data).hexdigest(),
    }


def upload_session(facts, wait_seconds=240):
    """POST /uploads -> PUT presigned_url -> POST /uploads/{id}/finalise -> poll GET /uploads/{id}."""
    print("[1/4] 创建上传会话 POST /uploads (%s, %d bytes)" % (facts["filename"], facts["size"]))
    payload = call("POST", "/uploads", {"size_bytes": facts["size"], "filename": facts["filename"], "md5": facts["md5_hex"]})
    d = _as_list(payload) or {}
    upload_id = d.get("id")
    presigned = d.get("presigned_url")
    if not upload_id or not presigned:
        raise SystemExit("POST /uploads 返回里没有 id / presigned_url：%s" % json.dumps(payload, ensure_ascii=False)[:1500])
    print("      upload_id = %s  state = %s" % (upload_id, d.get("state")))

    print("[2/4] 上传文件字节到预签名地址（Content-Disposition + Content-MD5）")
    status, body, resp_headers = put_presigned(presigned, facts["data"], facts["filename"], facts["md5_b64"])
    print("      HTTP %d" % status)

    print("[3/4] 通知 Nexus 完成上传 POST /uploads/%s/finalise" % upload_id)
    fin = _as_list(call("POST", "/uploads/%s/finalise" % upload_id)) or {}
    print("      state = %s" % fin.get("state"))

    print("[4/4] 等待 Nexus 校验文件（GET /uploads/%s 直到 state=available，最多 %d 秒）" % (upload_id, wait_seconds))
    deadline = time.time() + wait_seconds
    delay = 1.5
    last_state = None
    while True:
        cur = _as_list(call("GET", "/uploads/%s" % upload_id, quiet=True)) or {}
        state = cur.get("state")
        if state != last_state:
            print("      %s -> state = %s" % (time.strftime("%H:%M:%S"), state))
            last_state = state
        if state == "available":
            return upload_id
        if time.time() > deadline:
            raise SystemExit("上传会话 %s 在 %d 秒内没有变成 available（最后状态 %r）。稍后可用 upload 重新上传，或到 Nexus 网页看处理结果。" % (upload_id, wait_seconds, state))
        time.sleep(delay)
        delay = min(delay * 1.5, 15)


def build_common_body(args, upload_id, facts, version, name, description, category):
    body = {
        "upload_id": upload_id,
        "name": name,
        "version": version,
        "file_category": category,
    }
    if description:
        body["description"] = description
    return body


def print_plan(kind, facts, args, version, name, description, category, mod=None, file_obj=None, changelog=None):
    print("=" * 70)
    print("计划（还没有真的上传；加 --yes 才会执行）")
    print("  动作        : %s" % kind)
    print("  本地文件    : %s" % os.path.abspath(args.file))
    print("  文件名      : %s  (%d 字节)" % (facts["filename"], facts["size"]))
    print("  MD5 (hex)   : %s" % facts["md5_hex"])
    print("  SHA-256     : %s" % facts["sha256"])
    print("  API         : %s" % API_BASE)
    if mod:
        print("  mod         : %s  uuid=%s  game_scoped_id=%s" % (mod.get("name"), mod.get("uuid"), mod.get("game_scoped_id")))
    if file_obj:
        print("  目标文件    : %r  id=%s" % (file_obj.get("name"), file_obj.get("id")))
    print("  版本号      : %s" % version)
    print("  显示名      : %s" % name)
    print("  分类        : %s" % category)
    print("  说明(≤%d)  : %s" % (MAX_DESCRIPTION, description if description else "(无)"))
    print("  changelog   : %s" % (("%d 字符" % len(changelog)) if changelog else "(无)"))
    print("=" * 70)


def cmd_upload(args):
    if not os.path.isfile(args.file):
        raise SystemExit("文件不存在: %s" % os.path.abspath(args.file))
    if args.description and len(args.description) > MAX_DESCRIPTION:
        raise SystemExit("--description 有 %d 个字符，超过 API 上限 %d" % (len(args.description), MAX_DESCRIPTION))
    version = args.version
    name = args.name or ("BomberCrew_multiplayer_Mod V" + version)
    description = args.description
    changelog = None
    if args.changelog_file:
        changelog = open(args.changelog_file, encoding="utf-8-sig").read().strip()
    elif args.changelog:
        changelog = args.changelog.strip()

    mod = None
    file_obj = None
    if args.mod:
        mod = resolve_mod(args.mod, domain=args.domain)
        files = list_mod_files(mod["uuid"])
        file_obj = resolve_file_id(mod, files, args.file_id)
        target_id = file_obj["id"]
    else:
        target_id = args.file_id
        if not target_id:
            raise SystemExit("需要 --mod <mod> --file-id <uuid|名字>，或直接给 --file-id <uuid>")
    if changelog and not mod:
        raise SystemExit("要加 changelog 需要同时提供 --mod（changelog 接口按 mod 走）")

    facts = file_facts(args.file)
    print_plan("给已有文件上传新版本 (POST /mod-files/{file_id}/versions)", facts, args, version, name, description, args.category, mod, file_obj, changelog)
    if not args.yes:
        print("未加 --yes，只打印计划，没有上传。")
        return 0

    upload_id = upload_session(facts, args.wait_seconds)

    print("[5/5] 创建新版本 POST /mod-files/%s/versions" % target_id)
    body = {
        "upload_id": upload_id,
        "name": name,
        "version": version,
        "file_category": args.category,
        "archive_existing_file": bool(args.archive_existing),
        "update_mod_version": bool(args.update_mod_version),
    }
    if description:
        body["description"] = description
    if args.primary_mod_manager_download is not None:
        body["primary_mod_manager_download"] = bool(args.primary_mod_manager_download)
    if args.allow_mod_manager_download is not None:
        body["allow_mod_manager_download"] = bool(args.allow_mod_manager_download)
    if args.show_requirements_pop_up is not None:
        body["show_requirements_pop_up"] = bool(args.show_requirements_pop_up)
    res = _as_list(call("POST", "/mod-files/%s/versions" % urllib.parse.quote(str(target_id), safe=""), body)) or {}
    ver = res.get("version") or {}
    version_id = ver.get("id") or (res.get("file") or {}).get("id") or res.get("id")
    print("      创建结果: %s" % json.dumps(res, ensure_ascii=False)[:600])
    print("      新版本 id = %s（文件组 id 仍是 %s）" % (version_id, target_id))

    if changelog:
        print("[+] 追加 changelog POST /mods/%s/changelogs (version=%s)" % (mod["uuid"], version))
        cl = _as_list(call("POST", "/mods/%s/changelogs" % urllib.parse.quote(str(mod["uuid"]), safe=""), {"version": version, "changelog": changelog})) or {}
        print("      changelog 已写入: version=%s (%d 字符)" % (cl.get("version", version), len(cl.get("changelog", changelog))))
    print("完成 ✔  upload_id=%s  version_id=%s" % (upload_id, version_id))
    return 0


def cmd_upload_new(args):
    if not os.path.isfile(args.file):
        raise SystemExit("文件不存在: %s" % os.path.abspath(args.file))
    if args.description and len(args.description) > MAX_DESCRIPTION:
        raise SystemExit("--description 有 %d 个字符，超过 API 上限 %d" % (len(args.description), MAX_DESCRIPTION))
    version = args.version
    name = args.name or ("BomberCrew_multiplayer_Mod V" + version)
    description = args.description
    changelog = None
    if args.changelog_file:
        changelog = open(args.changelog_file, encoding="utf-8-sig").read().strip()
    elif args.changelog:
        changelog = args.changelog.strip()
    mod = resolve_mod(args.mod, domain=args.domain)
    facts = file_facts(args.file)
    print_plan("在该 mod 下新建一个文件 (POST /mod-files)", facts, args, version, name, description, args.category, mod, None, changelog)
    if not args.yes:
        print("未加 --yes，只打印计划，没有上传。")
        return 0

    upload_id = upload_session(facts, args.wait_seconds)

    print("[5/5] 新建文件 POST /mod-files (mod_id=%s)" % mod["game_scoped_id"])
    body = {
        "upload_id": upload_id,
        "mod_id": str(mod["game_scoped_id"]),
        "name": name,
        "version": version,
        "file_category": args.category,
        "primary_mod_manager_download": bool(args.primary_mod_manager_download) if args.primary_mod_manager_download is not None else (args.category == "main"),
        "allow_mod_manager_download": bool(args.allow_mod_manager_download) if args.allow_mod_manager_download is not None else True,
        "show_requirements_pop_up": bool(args.show_requirements_pop_up) if args.show_requirements_pop_up is not None else False,
        "update_mod_version": bool(args.update_mod_version),
    }
    if description:
        body["description"] = description
    res = _as_list(call("POST", "/mod-files", body)) or {}
    print("      已创建文件: id=%s  game_scoped_id=%s  name=%s  category=%s" % (res.get("id"), res.get("game_scoped_id"), res.get("name"), res.get("file_category")))

    if changelog:
        print("[+] 追加 changelog POST /mods/%s/changelogs (version=%s)" % (mod["uuid"], version))
        cl = _as_list(call("POST", "/mods/%s/changelogs" % urllib.parse.quote(str(mod["uuid"]), safe=""), {"version": version, "changelog": changelog})) or {}
        print("      changelog 已写入: version=%s (%d 字符)" % (cl.get("version", version), len(cl.get("changelog", changelog))))
    print("完成 ✔  upload_id=%s  file_id=%s" % (upload_id, res.get("id")))
    return 0


def cmd_mods(args):
    mods = list_team_mods()
    print("你的账号名下有 %d 个 mod：" % len(mods))
    for m in mods:
        print("  - %s\n      uuid=%s  game_scoped_id=%s  domain=%s  status=%s" % (m["name"], m["uuid"], m["game_scoped_id"], m["domain"], m["status"]))
    return 0


def cmd_rename_file(args):
    mod = resolve_mod(args.mod, domain=args.domain, verbose=False)
    files = list_mod_files(mod["uuid"])
    f = resolve_file_id(mod, files, args.file_id)
    print("重命名文件组 id=%s：%r -> %r" % (f["id"], f.get("name"), args.name))
    if not args.yes:
        print("未加 --yes，只打印计划，没有修改。")
        return 0
    payload = call("PUT", "/mod-files/%s" % urllib.parse.quote(str(f["id"]), safe=""), {"name": args.name})
    print("已重命名：%s" % json.dumps(payload, ensure_ascii=False)[:800])
    return 0


def cmd_files(args):
    mod = resolve_mod(args.mod, domain=args.domain, verbose=False)
    print("[mod] %s  uuid=%s  game_scoped_id=%s  domain=%s  status=%s" % (mod["name"], mod["uuid"], mod["game_scoped_id"], mod["domain"], mod["status"]))
    files = list_mod_files(mod["uuid"])
    print_files(mod, files)
    if args.raw:
        print(json.dumps(files, ensure_ascii=False, indent=2))
    return 0


def cmd_inspect(args):
    print("[key] 已加载（不显示）")
    mod = resolve_mod(args.mod, domain=args.domain, verbose=False)
    print("[mod] %s" % json.dumps(mod, ensure_ascii=False))
    raw = call("GET", "/mods/%s" % urllib.parse.quote(str(mod["uuid"]), safe=""))
    print("[mod raw] %s" % json.dumps(raw, ensure_ascii=False)[:4000])
    files = list_mod_files(mod["uuid"])
    print_files(mod, files)
    print("[files raw] %s" % json.dumps(files, ensure_ascii=False)[:4000])
    return 0


def main(argv=None):
    global KEY
    ap = argparse.ArgumentParser(prog="nexus_upload.py", description="Nexus Mods Upload API v3 上传工具（Bomber Crew 联机 Mod）",
                                 formatter_class=argparse.RawDescriptionHelpFormatter, epilog=__doc__)
    ap.add_argument("--api-key-file", help="含个人 API Key 的文件（默认依次找环境变量 NEXUS_API_KEY、~/.nexus-apikey、..\\_secrets\\nexus_api_key.txt、.nexus-apikey）")
    ap.add_argument("--domain", default=DEFAULT_DOMAIN, help="Nexus 游戏域名（默认 bombercrew）")
    sub = ap.add_subparsers(dest="cmd")

    sub.add_parser("mods", help="列出你名下的 mod（只读）")

    p = sub.add_parser("files", help="列出某个 mod 的文件（只读）")
    p.add_argument("--mod", required=True, help="mod 的 uuid / 数字 ID / 名字的一部分")
    p.add_argument("--raw", action="store_true", help="同时打印原始 JSON")

    p = sub.add_parser("inspect", help="打印 mod 与文件的原始信息（排错用，只读）")
    p.add_argument("--mod", required=True)

    def add_common(p):
        p.add_argument("--file", required=True, help="要上传的 zip 路径")
        p.add_argument("--version", required=True, help="版本号字符串，例如 1.5.0")
        p.add_argument("--name", help="Nexus 文件列表里显示的名字（默认 BomberCrew_multiplayer_Mod V<version>）")
        p.add_argument("--description", help="文件说明（≤255 字符）")
        p.add_argument("--category", default="main", choices=["main", "optional", "miscellaneous"], help="文件分类（默认 main）")
        p.add_argument("--update-mod-version", action="store_true", help="把 mod 页面显示的版本号更新为 --version")
        p.add_argument("--changelog-file", help="changelog 文本文件（UTF-8）")
        p.add_argument("--changelog", help="直接给 changelog 文本")
        p.add_argument("--wait-seconds", type=int, default=240, help="等待 Nexus 校验文件的秒数（默认 240）")
        p.add_argument("--yes", action="store_true", help="真正执行上传（不加只打印计划）")

    p = sub.add_parser("upload", help="给【已有文件】上传一个新版本")
    p.add_argument("--mod", help="mod 的 uuid / 数字 ID / 名字（用于定位文件与写 changelog）")
    p.add_argument("--file-id", required=True, help="目标文件：uuid，或文件名字（可写一部分）")
    p.add_argument("--archive-existing", action="store_true", help="上传后把该文件里之前的版本归档（默认不归档）")
    p.add_argument("--primary-mod-manager-download", dest="primary_mod_manager_download", action="store_true", default=None, help="设为 mod 管理器默认下载（只对 main 有效）")
    p.add_argument("--no-primary-mod-manager-download", dest="primary_mod_manager_download", action="store_false", help="取消 mod 管理器默认下载")
    p.add_argument("--allow-mod-manager-download", dest="allow_mod_manager_download", action="store_true", default=None)
    p.add_argument("--no-allow-mod-manager-download", dest="allow_mod_manager_download", action="store_false")
    p.add_argument("--show-requirements-pop-up", dest="show_requirements_pop_up", action="store_true", default=None)
    p.add_argument("--no-show-requirements-pop-up", dest="show_requirements_pop_up", action="store_false")
    add_common(p)

    p = sub.add_parser("upload-new", help="在该 mod 下新建一个文件（mod 还没有任何文件时用）")
    p.add_argument("--mod", required=True)
    p.add_argument("--primary-mod-manager-download", dest="primary_mod_manager_download", action="store_true", default=None)
    p.add_argument("--no-primary-mod-manager-download", dest="primary_mod_manager_download", action="store_false")
    p.add_argument("--allow-mod-manager-download", dest="allow_mod_manager_download", action="store_true", default=None)
    p.add_argument("--no-allow-mod-manager-download", dest="allow_mod_manager_download", action="store_false")
    p.add_argument("--show-requirements-pop-up", dest="show_requirements_pop_up", action="store_true", default=None)
    p.add_argument("--no-show-requirements-pop-up", dest="show_requirements_pop_up", action="store_false")
    add_common(p)

    p = sub.add_parser("rename-file", help="改已有文件（文件组）的名字（PUT /mod-files/{id}）")
    p.add_argument("--mod", required=True, help="mod 的 uuid / 数字 ID / 名字")
    p.add_argument("--file-id", required=True, help="目标文件：uuid，或文件名字（可写一部分）")
    p.add_argument("--name", required=True, help="新的文件（文件组）名字（≤255；字母数字 空格 _ ' ( ) . -）")
    p.add_argument("--yes", action="store_true", help="真正执行修改（不加只打印计划）")

    args = ap.parse_args(argv)
    if not args.cmd:
        ap.print_help()
        return 0
    if args.cmd == "upload" and args.changelog_file and args.changelog:
        raise SystemExit("--changelog 与 --changelog-file 只能给一个")
    KEY = load_api_key(args.api_key_file)
    if args.cmd == "mods":
        return cmd_mods(args)
    if args.cmd == "files":
        return cmd_files(args)
    if args.cmd == "inspect":
        return cmd_inspect(args)
    if args.cmd == "upload":
        return cmd_upload(args)
    if args.cmd == "upload-new":
        return cmd_upload_new(args)
    if args.cmd == "rename-file":
        return cmd_rename_file(args)
    ap.print_help()
    return 0


if __name__ == "__main__":
    sys.exit(main())
