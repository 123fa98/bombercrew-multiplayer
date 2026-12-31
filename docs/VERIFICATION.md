# 验证快照（v1.5.0 · 离线门禁全过 + Steam P2P 回环测试 46/46）

> 快照时间：2026-12-31 19:10（Asia/Shanghai）
> 插件版本：**v1.5.0**（`CoopPlugin.PluginVersion`）· 网络协议 v2 · 构建 `0 错误 / 0 警告`
> 复现方式：在仓库根目录运行 `dotnet build BomberCrewMultiplayer/BomberCrewMultiplayer.csproj -c Release`
> （自动安装到游戏目录）→ `python tools/pack.py` → `python tools/verify-all.py`。

---

## 一、离线门禁（`python tools/verify-all.py`，15 步）

| 门禁 | 结果 | 覆盖内容 |
|---|---|---|
| build plugin | PASS（0 错误 / 0 警告） | 插件 Release 构建 |
| ActionAudit | **182 verified / 0 warnings / 0 failures** | 对真实 `gamedlls/Assembly-CSharp.dll` 校验：96 个 Harmony 补丁目标（类+方法+签名）、70 个反射字段、启动 `VerifyPatch` 查找、`HarmonyPatch` 类归属 |
| VerifyPatches | ALL PATCH TARGETS VERIFIED | 独立工具再校验 96 个目标（含嵌套类型/动态安装补丁：9 个机体部位 `DamageGetPassthrough`、`SkillRefreshTimer.SkillTimer` 2 方法与 75 字段/2 嵌套结果字段） |
| patch coverage | ALL PATCH CLASSES COVERED（85/85） | 源码中每个 `[HarmonyPatch]` 类都在审计清单里 |
| patch params | **85 verified / 0 bad / 0 skipped** | 用 Cecil 读构建出的插件 DLL + 游戏 DLL：每个补丁类（含 `tk2dUIItem_Release_Capture`、`UISelector_GetScreenPosition_Patch` 等非 `P_*` 命名）的 `Prefix`/`Postfix` 参数名与类型、`__instance` 类型、`__result` 类型必须与真实目标方法一致（Harmony 按参数名注入，名字错会让该类整个失效） |
| patch safety | **PATCH SAFETY CLEAN** | 扫描 87 个 `Prefix`/`Postfix`/`Finalizer`：每个都自带 `try/catch`，或只做纯赋值/字段读取，或只调用本身有 `try/catch` 的辅助方法（异常不会漏进被补丁的游戏方法） |
| kind space | KIND SPACE CLEAN | 53 个 `KIND_*` 常量：无冲突、每个都被恰好一个通道认领、每常量在源码中出现 ≥3 次（声明+认领+处理点） |
| follow guard | FOLLOW GUARD CLEAN | 客机跟随流程调用必包 `SessionFollow.Run`；7 个流程拦截前缀都带 `IsGuest() && !Following` 闸 |
| field coverage | FIELD COVERAGE CLEAN | 源码 `AccessTools.Field(typeof(X),"f")` 与动态安装补丁目标 ⊆ 审计/VerifyPatches 清单 |
| docs consistency | **DOCS CONSISTENT** | 文档引用的 24 个 F8 标签 + 24 个日志关键字仍在源码；`docs/SMOKE-TEST.md`、`README.md`、当前版本 `dist/.../使用说明.txt` 必含关键计数/日志行（如 `Hosting on 0.0.0.0:`、`Connected to host`、`Hull damage hooks installed on 9 bomber part types.`、`断流放行`） |
| artifact consistency | **ARTIFACTS CONSISTENT** | 构建 DLL = 已安装 DLL = dist 目录 DLL = zip 内 DLL（SHA-256）；csproj `<Version>`、DLL 内 UTF-16 版本串、`使用说明.txt` 文本与文件头、`docs/release-notes/v{ver}.md`、`README.md`「当前版本 v{ver}」全部一致；**安装布局**：`winhttp.dll`、`doorstop_config.ini`、`BepInEx/core/BepInEx.dll`、`0Harmony.dll` 在位、plugins 里无旧名 `BomberCrewDualMouse.dll` |
| transport tests | **84 passed / 0 failed**（约 17.5 s） | `test/NetTest`：真实 `NetIo/NetHost/NetGuest` + 回环 TCP，17 组 84 断言（握手/编号、中继排除发起者、STATE latest-wins、SESSION 广播/迟到回放/定向、300 指令顺序、断开、满员拒绝 BYE、协议不匹配、心跳超时、编解码+帧格式、3 客机中继、重连竞态、端口占用、拒绝连接、LockedQueue 并发、畸形负载） |
| steam p2p loopback | **46 passed / 0 failed**（约 40 s，需 Steam 客户端在运行） | `test/SteamNetTest`：真实 SteamNetworkingSockets P2P 回环（同一 Steam 账号）：HELLO/WELCOME 握手、槽位 id、`steam:<id>` 端点、TryTakeJoin、SESSION 定向快照、5 包 STATE、双向 CMD、135 KB 大快照、PING/PONG 保活、BYE 断开、重连新 id、8 秒超时踢出；**v1.5.0 新增**：`+connect_lobby` 解析 9 条 + 多语言 13 条（中英翻译、模板填充、缺省回退、auto 判定、显式 zh/en 覆盖） |

## 二、交付物（本版本）

| 项 | 值 |
|---|---|
| 已安装 DLL | `D:\steam\steamapps\common\BomberCrew\BepInEx\plugins\BomberCrewMultiplayer.dll`，**230912 字节** |
| 构建 DLL SHA-256 | `790DEAC362478E06CCF8EEE0F8445359773F242F2FC699F380AA56BE84CC8AD2` |
| 已安装 DLL SHA-256 | 同构建（一致；双开测试的客机副本也一致） |
| 发布包 | `dist/BomberCrew_multiplayer_Mod V1.5.0.zip`，**697865 字节**，SHA-256 `1F7C26F490BE3E5A8159FAE363600DE370324152C900B081EE1355175E56F610` |
| zip 内 DLL | 与已安装一致（SHA-256 相同）；zip 内 `使用说明.txt` 带 v1.5.0、`By 123fa98` 与快速验证清单 |
| 文档 | `README.md`、`docs/SMOKE-TEST.md`、`docs/CHANGES-SINCE-v1.0.7.md`、`docs/REGRESSION-PLAN.md`、`docs/SYNC-MODEL.md`、`docs/SYNC-COVERAGE.md`、`docs/release-notes/v1.5.0.md`、`docs/release-notes/v1.4.1.md`、`docs/release-notes/v1.4.0.md`、`docs/release-notes/v1.3.23.md` 等。**v1.5.0 起文件命名格式**：`BomberCrew_multiplayer_Mod V<版本>`（目录 / zip / GitHub 附件；历史版本同步重命名） |

## 三、实机验证（v1.3.20：2026-12-19 本机双开，127.0.0.1:27015）

方法：同一台机器两个实例（房主用游戏目录、客机用 `_dualtest/guest_game` 复制目录以分开 BepInEx 日志与配置），
`BCDM_AUTO=host` / `BCDM_AUTO=join:127.0.0.1` 自动建房/加入，`BCDM_DEBUG=1` 打 DBG 行 + 主线程看门狗；
用户点掉两个 Unity 配置对话框的 Play 后在房主窗口走：主菜单 → 战役 →（存档 1）机库 → 开始任务（C02_M03）。

- **连接**：房主 `Guest #1 connected from 127.0.0.1:49505/50702/55755`、`Hosting on 0.0.0.0:27015 (max 4 players)`；
  客机 `Connected to host 127.0.0.1:27015`、`Session received: phase=0`；进机库 `phase=1` 跟随成功。
- **v1.3.19 复现（修复前）**：房主进入 `Mission_Main` 后客机停在 Airbase，
  日志 `WATCHDOG: main thread stalled 4s/10s/16s/21s/27s at step [cmdApply kind=48 len=5]`（客户端主线程卡死），
  20+ 秒不再有 DBG 行；房主侧正常。定位：无人炮塔每帧 6×`FinishEarly()` → OP_CANCEL 洪泛（~1500+/s）。
- **v1.3.20 验证（修复后）**：客机日志依次
  `Session taken: phase=2 len=135390` → `Session received: phase=2 mode=0 slot=1` →
  `MissionFollow: queued (ref=C02_M03 scene=Airbase loading=False)` →
  `MissionFollow: calling GoToMission (attempt=1 ref=C02_M03 …)` →
  `MissionFollow: GoToMission returned ok=True loading=True` → `Mission_Main`；
  之后 `Host airborne, guest still grounded -> starting local take-off run.`、`Camera orbit re-centred onto the aircraft.`；
  房主点击同步正常（`Remote click applied: …SelectColliderLeftWall / EngineerStationPanel / Station_GunTail`）；
  房主 ESC（`PauseFix co-op view-only pause menu opened (game kept running)`）时客机继续飞。
- **稳定性**：双开连续在线 ~10 分钟（含任务中游玩 + 任务结束回到机库），**游戏进行中两端 0 条 WATCHDOG**；
  退出/关闭窗口时各出现 1~3 条（主线程停止 Update 后的卸载期，属正常，日志末：客机 `at step [guest:after]`、
  房主 `at step [cmdApply kind=48 len=5]`）；
  DBG 计数：客机 `scene=Mission_Main bomber=True stateApplied=866→2582`、`cmdApplied=5`、`actApplied=26`、
  `abStartIn=26 abCancelIn=0 abStateIn=443`；房主 `cmdOut=5 actApplied=8 abStartOut=26 abCancelOut=8`；
  修复前 `abCancelOut` 为每秒 1500+（本次 8 = 真实技能结束，无双计/洪泛）。
- **画面**：客机窗口截图确认任务中飞行（兰开斯特、组员列表 Barton/Bensley/Mackenzie/Gordon、速度控制可见）。
- **结论**：「开始任务后客机卡死/未响应」已修复并双开实测通过。

## 四、v1.5.0 变更（本次）

- **Steam 联机健壮性（参考 BomberCrewMP `src/SteamFlight.cs`；传输/同步逻辑不变）**：
  - `SteamLobby`：`SteamApps.GetAppBuildId()` → `GameBuildId`（本机 13221080）写入大厅 `coop_build`；
    客机进房 `HandleSteamLobbyEntered` 比对（插件版本之后新增 build 检查，不同则拒绝并提示）；
    `SteamUtils.IsOverlayEnabled()` → `OverlayEnabled`，`InviteFriends`/`OpenInviteDialog` 前 `CheckOverlay()`
    （未启用 → `LastError` + 日志 warning，不调用邀请窗口；对照其 `HostOrInvite`）；
    `CreateLobby`/`JoinLobby` 20 s 超时 → `CallResult.Cancel()` + 可读错误 + 5 s 重试退避（对照其 `Busy && now > timeout` + `Cancel`）；
    每秒 `PollLobbies()`：房主 `GetNumLobbyMembers==0 || GetLobbyOwner!=me` → `HostLobbyLost`（自动重建）；
    客机 `owner != 房主 SteamID` → `HostLeftLobby`（对照其 `Refresh()` / "Host left the campaign"）；
    `TryCommandLineJoin` 同时扫 `Environment.CommandLine` 与 `SteamApps.GetLaunchCommandLine()`（对照其 `CheckLaunchInvite`）。
  - `Steam/SteamLaunchArgs.cs`（新）：纯字符串 `+connect_lobby <id>` 解析（测试覆盖）。
  - `CoopPlugin`：`SteamTick` 处理 `HostLobbyLost`/`HostLeftLobby`；`DisconnectGuest` 清残留 LastError；
    通用「连接失败: …」不再覆盖更具体的新提示；导出诊断加 `steam` 行；toast 改画在 F8 卡片正下方。
- **多语言界面（简体中文 / English）**：
  - `Localization.cs`（新，命名空间 `Coop`）：`Loc.T("中文")` / `Loc.F("中文 {0}", args)`；中文原文为 key，
    英文字典 105 条；缺翻译回退中文。`Loc.Resolve(pref, steamLang, osCulture)`：`auto` 先 Steam 游戏语言
    （schinese/tchinese→zh，其它→en），再 Windows UI 语言（zh*→zh，其它→en）；显式 `zh`/`en` 覆盖。
  - `CoopPlugin`：`[UI] Language = auto|zh|en`（默认 auto）；`ApplyLanguage()` 在 Awake 与 Steam 就绪时解析；
    F8 右上角 `EN` / `中文` 小按钮（`_sBtnSmall`）一键切换并 `Config.Save()`；DrawWindow 全部文字、toast、
    计数行改用 `Loc.T/Loc.F`；`SteamLobby`/`SteamGuest`/`NetGuest`/`NetHost`/`SteamHost` 的错误/默认名文案也走 `Loc`。
    日志与 `CoopDiag.txt` 字段保持原样。
- **文件命名格式**：`BomberCrew联机Mod_v<版本>` / `BomberCrewCoop_v<版本>` → **`BomberCrew_multiplayer_Mod V<版本>`**
  （dist 目录、zip、GitHub 附件、release_all 的 `LATEST_VERSION`/`TAG_COMMITS` 一并更新；历史 Release 附件与页脚重发）。
- **验证**：`verify-all` 15 步全过；`SteamNetTest` 46/46；实机（Steam 启动 v1.5.0）：
  `Steam ready: user kingfa98 (76561199497053243) build=13221080 overlay=off lang=…`、
  `Steam lobby created: 109775245169478137 (friends-only, max 4) ips=… port=27015 ver=1.5.0 build=13221080`、
  `Steam overlay is disabled — cannot open the invite dialog`（点邀请不再假成功）；
  F8 房主视图截图确认 `Steam 覆盖层未启用` 黄色标签 + 提示 + `游戏 build 13221080`。
  **未实测**：双账号邀请互连、覆盖层开启后的邀请窗口、20 s 超时、大厅丢失重建、房主离开提示、toast 新位置与英文界面实机观感（英文文案由单测覆盖）。

## 五、v1.4.1 变更

- **F8 面板继续美化（纯 UI，不改同步/协议）**：状态胶囊（`● 房主 · N/4 人在线` 等 → 绿/黄/灰圆角色块）、
  Steam 状态标签 + 场景标签 + 版本号小标签、`By 123fa98` 下 2px 琥珀强调线、窗口自动贴合内容高度
  （`OnGUI` 每帧 `r.height=1` → `GUILayout.Window` 自动定高，修 v1.4.0 底部空白）、阴影、
  背景上下渐变（`MakeRoundedGradTex`）、分区标题、IP 深色地址框（`_sAddr`）+ 成员圆角条（`_sRow`）、
  房主操作两行布局（大号「邀请 Steam 好友」+ 等宽「强制同步 / 关闭房间」）。
- 新增样式：`_sPillOk/_sPillWarn/_sPillDim/_sTag/_sTagOk/_sTagDim/_sRow/_sAddr/_sShadow/_sAccentBar`；
  新辅助 `MakeRoundedGradTex`、`MakePillStyle`、`Tag()`、`SectionHeader()`。
- 实机截图确认（v1.4.1 房主视图）：状态胶囊、Steam 标签、场景标签、版本标签、强调线、地址框、成员条、自动高度正常。
- 无协议变更。

## 六、v1.4.0 变更

- **F8 面板全新界面**（`CoopPlugin.PrepareStyles` / `OnGUI` / `DrawWindow` 重写）：深色圆角 9-slice 卡片
  （运行时 `MakeRoundedTex` 生成贴图，无外部素材）+ 琥珀色主按钮 + 折叠式「详细计数」（`_showDiag` 默认 false）
  + 右上角 `×` 关闭 + 底部 toast；版本号下方署名 **`By 123fa98`**。
  计数行文字与原来逐字一致（docs 门禁的 24 个 F8 标签全部仍在源码中）。
- **Steam 邀请**（新增）：
  - `Steam/SteamLobby.cs`：Steam 就绪检测（`SteamAPI.IsSteamRunning()` + `SteamUser.GetSteamID()`，全 try/catch）、
    好友房间 `CreateLobby(FriendsOnly, 4)` → lobby data（`coop_ver/coop_host/coop_ips/coop_port`）、
    `ActivateGameOverlayInviteDialog` 邀请窗口、`GameLobbyJoinRequested` / `+connect_lobby <id>` 自动加入、
    `LobbyEntered` 校验版本 → `CoopGuest.ConnectSteam(hostSteamId)`。
  - `Steam/SteamHost.cs` / `SteamGuest.cs`：SteamNetworkingSockets P2P 传输（`CreateListenSocketP2P` +
    连接状态回调 `AcceptConnection`；`ConnectP2P` → `Connected` → HELLO/WELCOME）。帧格式与 TCP 完全一致
    （NetIo 帧）；Steam 客机 id = 1000..1002（显示 `#S1..#S3`）。
  - `Net/CoopHost.cs` / `CoopGuest.cs`：TCP + Steam 两种传输的门面，广播同时走两边；Steam 10 秒没连上
    自动回退 lobby data 的 IP:port 走 TCP（`TickSteamFallback`）。
  - 非 Steam 启动：Steam 未就绪 → Steam 调用全部跳过，F8 显示「Steam 未就绪」；IP/局域网联机照常。
- **验证**：
  - `test/SteamNetTest`（同一 Steam 账号 + 本机回环，真实 SteamNetworkingSockets）：**24 断言全过** ——
    HELLO/WELCOME、槽位 id 1、`steam:<id>` 端点、TryTakeJoin、SESSION 定向、5 包 STATE、双向 CMD、
    135 KB 大快照、PING/PONG 保活、BYE 断开、重连新 id、8 秒超时踢出。
  - 实机（从 Steam 启动）：`Steam ready: user kingfa98 (76561199497053243)` →
    `Steam host started (SteamNetworkingSockets P2P, listen socket 131073, max 4 players).` →
    `Steam lobby created: 109775243775300661 (friends-only, max 4) ips=26.173.17.98,… port=27015` →
    `Steam invite dialog opened (lobby …)`（Steam 覆盖层邀请窗口正常弹出）。
  - 新 F8 面板实机截图：未联机 / 房主（含折叠计数）；`_dualtest/ui_after2.png`、`_dualtest/ui_host.png`。
  - 说明：双 Steam 账号互连本机无法自动化；传输层已用回环测试覆盖。

## 七、v1.3.23 变更

- **构建可复现**：SDK 默认把当前 git commit 嵌进 `AssemblyInformationalVersion`
  （`1.3.22+a533b80…`），包在提交前构建 → 内嵌的是**上一个** commit，提交后重建哈希必变，
  `artifact consistency` 门禁在 clean checkout 后必失败（本次检查时实际复现：
  `dist folder DLL is stale` / `zip DLL is stale`）。修复：csproj 加
  `<Deterministic>true</Deterministic>` 与 `<IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion>`。
  实测：DLL 内不再有 40 位 commit 串；`-t:Rebuild` 两次与 verify-all 重新构建哈希一致。
- **F8 导出诊断日志尾**：`File.ReadAllLines(logPath)` 以 `FileShare.Read` 打开，与 BepInEx 的
  写句柄冲突 → 用户三份 `CoopDiag.txt` 末尾都是 `(log tail unavailable: Sharing violation …)`。
  修复：`FileStream(..., FileShare.ReadWrite | FileShare.Delete)` + `StreamReader` 逐行读取。
- **AcceptLoop 不再被慢链路客机阻塞**：WELCOME 与缓存会话快照从直接 `SendTo` 改为
  `_outbox.Enqueue(OutMsg{OnlyId=client.Id})`，由发送线程按 FIFO 发出；接受线程立即继续。
- 无协议变更、无同步行为变更。

## 八、v1.3.22 变更

- **v1.3.22（本次）**：`Sync/StateSync.cs` 敌机位置同步 10Hz→5Hz（每 2 包发一次，非敌机包写 `count=0`
  客机跳过并保留上一次敌机位置/host-fighter 集合；飞机/操控/组员仍 10Hz）+ 热路径缓冲复用
  （`_byKeyScratch`/`_usedScratch`/`_crewScratch` 静态复用）。修「客机越打越卡、敌机一多就卡 + 掉帧 + 飞机抖动」。
- 无协议语义变更，仅发送节奏/内存优化。

## 九、v1.3.21 变更

- **v1.3.21（本次）**：`Net/NetHost.cs` 大帧分块发送（16KB 一块，逐块 `Write`，对协议透明）
  + 发送超时 `SendTimeout` 1000ms → 5000ms。修「跨网联机（Radmin/VPN 隧道）第二个人连不进来」：
  主机给新客机发 ~135KB 会话快照时一次 `Write` 整帧 + 1 秒超时，慢链路一次写超时就把客机踢掉
  （实机：`Guest #N connected → Sent session snapshot → Guest #N disconnected` 反复 8 次）。
- 无协议变更，仅发送侧更健壮；与 v1.3.20 的「任务内 OP_CANCEL 洪泛卡死」是两个独立问题。

## 十、v1.3.20 / v1.3.19 变更

- **v1.3.20（本次）**：`AbilitySync.CaptureCancel` 只在计时器真的「激活→结束」时广播 OP_CANCEL
  （`_activeCache` 去重）；`ApplyCancel` 对已不激活计时器直接返回不调 `FinishEarly`；
  房主/客机 inbox 循环每帧最多处理 200 条指令（防任何指令洪泛卡死主线程）；
  修 2 条启动自检假告警（`VerifyPatch` 补参数类型）。
- **v1.3.19**：主线程看门狗（`WATCHDOG: main thread stalled Ns at step [...]` / `resumed`）、
  更新/会话/状态各步 `MarkStep`、客机 `Session taken: phase=… len=…`、
  DBG 行加 `abStartOut/abCancelOut/abStartIn/abCancelIn/abStateIn/abFail`。

## 十一、仍未实测 / 需继续实机确认

- 本机双开已确认：连接、会话跟随（menu→airbase→mission）、任务内状态同步、点击同步、暂停 view-only、
  技能计时器同步（开始/取消/对账）均正常；**其余逐项仍需按 [`docs/SMOKE-TEST.md`](SMOKE-TEST.md) 走**：
  炮手/无线电/工程师/投弹手各按钮、机体伤害与起火、系统故障、任务清单/船、无尽模式、结算重载、
  断线重连、3 客机满员、跨机器（非回环）网络。
- 离线门禁只证明补丁/协议/交付物一致，不替代逐项实机表现；目标保持 active 直到全部跑通。
- 出问题时在 F8 面板点 **「导出诊断」**，把**两端各一份 `BepInEx/CoopDiag.txt`** + 第几步 + 复现步骤发我；
  看门狗行 `WATCHDOG: … at step [...]` 会直接给出卡在哪一步。

## 十二、此前复核记录（无改动）

- `StateSync` 的 `ApplyControlState` / `ApplyFlightState` / `ApplyCrew`；`InteractionSync` 捕获/重放/重试；
  `NetHost` 后台发送线程/超时；`UnitSync.PollBombs/ApplyBombs`；`SessionHooks` 流程拦截与结算后重载；
  `PauseFix` 的 co-op view-only 暂停/恢复；`CommandSync` 点击捕获/重放 —— 均与注释/设计一致，未发现新问题。
