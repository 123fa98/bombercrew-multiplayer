# 用 Nexus Mods 官方 Upload API（v3）上传安装包

> 结论：**可以走 API**。Nexus Mods 在 2026 年上线了官方 **Upload API（v3，Open Beta）**，能直接
> 创建上传会话、把 zip 传到存储、在已有 mod 页面下新建文件 / 给已有文件加新版本、追加 changelog。
> 本仓库自带一个零依赖（只用 Python 标准库）的上传工具：`tools/nexus_upload.py`。

参考：
- 官方 OpenAPI：<https://api.nexusmods.com/openapi.yaml>（本工具按它实现；API 根地址 `https://api.nexusmods.com/v3`）
- 官方 GitHub Action：<https://github.com/Nexus-Mods/upload-action>（同一套流程，适合 CI；本工具的流程与它一致）
- 公告：*Upload API Open Beta Now Live!*（Nexus 站内新闻 / news/15454）

## 1. 认证

- 请求头：`apikey: <个人 API Key>`（不是 OAuth）。
- API Key 在 <https://www.nexusmods.com/settings/api-keys> 生成 / 撤销，等同于账号写权限，**只放本机**。
- `tools/nexus_upload.py` 的读取顺序（不会打印、不会写进日志）：
  1. `--api-key-file <路径>`
  2. 环境变量 `NEXUS_API_KEY` / `NEXUSMODS_API_KEY`
  3. `%USERPROFILE%\.nexus-apikey`
  4. `D:\bc\WorkSpace\_secrets\nexus_api_key.txt`（仓库上一级的 `_secrets`，不在仓库里）
  5. 仓库根目录 `.nexus-apikey`（已在 `.gitignore` 忽略）
- 文件内容就一行 Key；`.gitignore` 已忽略 `.nexus-apikey`，不要把 Key 提交到仓库或发到聊天里。

## 2. API 流程（本工具做的事）

| 步骤 | 请求 | 说明 |
|---|---|---|
| 1 | `POST /uploads` `{size_bytes, filename, md5}` | 返回 `data.id`（upload_id）和 `data.presigned_url`。**`md5`（32 位 hex）自 2026-12-01 起必填**；大于 100 MiB 要改用 `POST /uploads/multipart` |
| 2 | `PUT <presigned_url>`（文件原始字节） | 必须带 `Content-Disposition: attachment; filename="<filename>"`（与第 1 步的 filename 完全一致）和 `Content-MD5: base64(md5)`；这两个头参与签名，缺/错会被存储拒绝。**这一步不带 apikey** |
| 3 | `POST /uploads/{id}/finalise` | 通知 Nexus 收完了 |
| 4 | `GET /uploads/{id}` 轮询到 `state == "available"` | Nexus 校验文件（秒级） |
| 5a | `POST /mod-files/{file_id}/versions` `{upload_id, name, description?, version, file_category, archive_existing_file, update_mod_version, …}` | 给**已有文件**加新版本（官方 Action 走的就是这条） |
| 5b | `POST /mod-files` `{upload_id, mod_id(游戏内数字 ID), name, version, description?, file_category, primary_mod_manager_download, allow_mod_manager_download, show_requirements_pop_up, update_mod_version}` | 在**已有 mod 页面**下新建一个文件（该 mod 还一个文件都没有时用） |
| 6（可选） | `POST /mods/{id}/changelogs` `{version, changelog}` | 给该版本追加 changelog（只追加，不覆盖；要 mod 的 UUID） |

其他：
- 读取类（只读，不需要上传权限）：`GET /team-mods`（你名下的 mod）、`GET /mods/{id}/files`（文件列表）、`GET /games/{domain}/mods/{数字 ID}`、`GET /mods/{id}`。
- `description` 最长 255 字符。
- `PUT /mod-files/{id}` 只能改文件名；mod 简介 / 图片 / 权限等页面内容 API 不改，仍走网页编辑。

## 3. 用法

```powershell
cd D:\bc\WorkSpace\bombercrew-multiplayer

# 只读：确认 Key 可用，列出你名下的 mod（拿 uuid / 数字 ID）
python tools/nexus_upload.py mods

# 只读：看这个 mod 已有的文件（拿 file uuid）
python tools/nexus_upload.py files --mod "Bomber Crew Co-op"

# 给已有文件加新版本（先不加 --yes：只打印计划 + 本地文件 MD5/SHA-256，不会上传）
python tools/nexus_upload.py upload --mod "Bomber Crew Co-op" --file-id "<文件 uuid 或名字>" `
    --file "dist/BomberCrew_multiplayer_Mod V1.5.0.zip" --version 1.5.0 `
    --update-mod-version --yes

# 该 mod 还没有任何文件：新建第一个文件
python tools/nexus_upload.py upload-new --mod "Bomber Crew Co-op" `
    --file "dist/BomberCrew_multiplayer_Mod V1.5.0.zip" --version 1.5.0 `
    --description "..." --update-mod-version --yes
```

常用参数：`--name`（文件列表显示名，默认 `BomberCrew_multiplayer_Mod V<version>`）、`--description`（≤255）、
`--category main|optional|miscellaneous`、`--archive-existing`（归档旧版本）、`--update-mod-version`（把 mod 页面
版本号改为 `--version`）、`--changelog-file <文件>` / `--changelog "文本"`、`--wait-seconds`（等待校验超时）。

补充：`upload` 请求里的 `name` 只作用于**新版本自己的名字**，不会改「文件组」的名字；文件组要改名用
`python tools/nexus_upload.py rename-file --mod "<mod>" --file-id "<文件 uuid|名字>" --name "BomberCrew_multiplayer_Mod V1.5.0" --yes`
（对应 `PUT /mod-files/{id}`，只允许字母数字 空格 `_ ' ( ) . -`，≤255）。

> 说明：`file_id` / `mod_id` 指 Nexus v3 里的 UUID（`GET /team-mods`、`GET /mods/{id}/files` 可查）。
> 官方 Action 文档里提到的「Files 页 Advanced 里的数字 ID」是旧式数字 ID；本工具支持用 `--mod` 自动把名字解析成 UUID。

## 4. 给 CI 用（备选）

如果以后想让 GitHub Actions 在发 Release 时自动同步到 Nexus，可直接用官方 Action：

```yaml
- uses: Nexus-Mods/upload-action@<tag>
  with:
    api_key: ${{ secrets.NEXUSMODS_API_KEY }}
    file_id: <已有文件的 uuid>
    filename: BomberCrew_multiplayer_Mod V1.5.0.zip
    version: 1.5.0
    category: main
    update_mod_version: true
```

## 5. 排错

| 现象 | 原因 |
|---|---|
| `401 Unauthorized` `Please provide a valid API Key` | Key 抄错 / 已撤销 / 多带了空格或引号（本工具会自动去引号与空白） |
| `403 Forbidden` | Key 有效但该账号不是这个 mod 的拥有者 / 团队成员 |
| `PUT` 返回 403 `SignatureDoesNotMatch` | `Content-Disposition` 的 filename 与 `POST /uploads` 里的 `filename` 不一致，或 `Content-MD5` 不是同一文件的 base64 MD5（本工具自动按同一份字节计算） |
| `PUT` 返回 400 `BadDigest` | 上传的字节与声明的 md5 不符（文件在计算后被改过） |
| `422` | 字段不合规，例如 `description` 超过 255 字符、`primary_mod_manager_download=true` 但分类不是 `main`；响应体会写明具体字段 |
| 上传会话一直不是 `available` | Nexus 处理慢或文件有问题；稍后重试，或到网页 Manage Files 查看 |

## 6. 本仓库上传记录（Nexus 页面：<https://www.nexusmods.com/bombercrew/mods/8>）

| 时间（UTC） | 动作 | 结果 |
|---|---|---|
| 2026-12-31T11:33:28Z | 用 `tools/nexus_upload.py upload` 上传 `dist/BomberCrew_multiplayer_Mod V1.5.0.zip`（697865 字节，MD5 `567fea93f4c265b26569b9fd16db0d9e`，SHA-256 `1F7C26F4…5E56F610`） | `upload_id=d2a51562-8c41-4851-a44b-7462c5e855ba`；`POST /uploads` 201 → 存储 PUT 200（ETag=MD5）→ finalise 200 → `state=available` → `POST /mod-files/8772750/versions` 201：新版本 `id=17373142712332`（页面内 game_scoped_id 12），名称 `BomberCrew_multiplayer_Mod V1.5.0`，version `1.5.0`，分类 main，`is_primary=true`，mod 页面版本号更新为 `1.5.0`；旧版本 1.4.1 已归档（文件组 `versions_count=2, archived_count=1`）；changelog 已写入 1.5.0（英文，来源 `docs/NEXUS-CHANGELOG-v1.5.0-en.txt`） |
| 2026-12-31T11:35Z | `rename-file`：`PUT /mod-files/8772750 {"name":"BomberCrew_multiplayer_Mod V1.5.0"}` → 204 | 文件组名字由 `…V1.4.1` 改为 `BomberCrew_multiplayer_Mod V1.5.0`（上传接口的 `name` 只改新版本自己的名字，不改文件组） |
| 2026-12-31T19:50:50Z | 用 `tools/nexus_upload.py upload` 上传 `dist/BomberCrew_multiplayer_Mod V1.6.0.zip`（704827 字节，MD5 `d8baa4340e3d073eb67f65b13904b32c`，SHA-256 `7A07FAAB…D9A3FFEA`） | `upload_id=28026a6a-9b2e-4b19-9c83-6fa6e0936cfc`；`POST /uploads` 201 → 存储 PUT 200（ETag=MD5）→ finalise 200 → `state=available` → `POST /mod-files/8772750/versions` 201：新版本 `id=17373142712333`（页面内 game_scoped_id 13，position 3.0），名称 `BomberCrew_multiplayer_Mod V1.6.0`，version `1.6.0`，分类 main，`is_primary=true`，大小 704827，mod 页面版本号更新为 `1.6.0`；v1.5.0 归档（文件组 `versions_count=3, archived_count=2`）；英文 changelog 已写入 1.6.0（来源 `docs/NEXUS-CHANGELOG-v1.6.0-en.txt`，3226 字符） |
| 2026-12-31T19:51Z | `rename-file`：`PUT /mod-files/8772750 {"name":"BomberCrew_multiplayer_Mod V1.6.0"}` → 204 | 文件组名字改为 `BomberCrew_multiplayer_Mod V1.6.0` |

未做：mod 简介 / 摘要（仍是 v1.4.1 的英文说明，需用 `PATCH /mods/{id}` 的 `editMod` 或网页编辑）；
图片仍是最初的 1 张。`security_scan_status` 上传后为 `unverified`（Nexus 异步扫描）。
