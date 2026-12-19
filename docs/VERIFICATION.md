# 验证快照（v1.3.23 · 离线门禁全过）

> 快照时间：2026-12-19 18:20（Asia/Shanghai）
> 插件版本：**v1.3.23**（`CoopPlugin.PluginVersion`）· 网络协议 v2 · 构建 `0 错误 / 0 警告`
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

## 二、交付物（本版本）

| 项 | 值 |
|---|---|
| 已安装 DLL | `D:\steam\steamapps\common\BomberCrew\BepInEx\plugins\BomberCrewMultiplayer.dll`，**180224 字节** |
| 构建 DLL SHA-256 | `819AA208565BC0C9968519C3E9B5C5A8D231F644411DAFB235A10A1EFB3CA84A` |
| 已安装 DLL SHA-256 | 同构建（一致；双开测试的客机副本也一致） |
| 发布包 | `dist/BomberCrew联机Mod_v1.3.23.zip`，**676647 字节**，SHA-256 `1850AC6427BA07BB3B2DE6208EE7397FEC4DBF222B9ECA52B1385F04C5991ABD` |
| zip 内 DLL | 与已安装一致（SHA-256 相同）；zip 内 `使用说明.txt` 带 v1.3.23 与快速验证清单 |
| 文档 | `README.md`、`docs/SMOKE-TEST.md`、`docs/CHANGES-SINCE-v1.0.7.md`、`docs/REGRESSION-PLAN.md`、`docs/SYNC-MODEL.md`、`docs/SYNC-COVERAGE.md`、`docs/release-notes/v1.3.22.md`、`docs/release-notes/v1.3.23.md` 等 |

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

## 四、v1.3.23 变更（本次）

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

## 五、v1.3.22 变更

- **v1.3.22（本次）**：`Sync/StateSync.cs` 敌机位置同步 10Hz→5Hz（每 2 包发一次，非敌机包写 `count=0`
  客机跳过并保留上一次敌机位置/host-fighter 集合；飞机/操控/组员仍 10Hz）+ 热路径缓冲复用
  （`_byKeyScratch`/`_usedScratch`/`_crewScratch` 静态复用）。修「客机越打越卡、敌机一多就卡 + 掉帧 + 飞机抖动」。
- 无协议语义变更，仅发送节奏/内存优化。

## 六、v1.3.21 变更

- **v1.3.21（本次）**：`Net/NetHost.cs` 大帧分块发送（16KB 一块，逐块 `Write`，对协议透明）
  + 发送超时 `SendTimeout` 1000ms → 5000ms。修「跨网联机（Radmin/VPN 隧道）第二个人连不进来」：
  主机给新客机发 ~135KB 会话快照时一次 `Write` 整帧 + 1 秒超时，慢链路一次写超时就把客机踢掉
  （实机：`Guest #N connected → Sent session snapshot → Guest #N disconnected` 反复 8 次）。
- 无协议变更，仅发送侧更健壮；与 v1.3.20 的「任务内 OP_CANCEL 洪泛卡死」是两个独立问题。

## 七、v1.3.20 / v1.3.19 变更

- **v1.3.20（本次）**：`AbilitySync.CaptureCancel` 只在计时器真的「激活→结束」时广播 OP_CANCEL
  （`_activeCache` 去重）；`ApplyCancel` 对已不激活计时器直接返回不调 `FinishEarly`；
  房主/客机 inbox 循环每帧最多处理 200 条指令（防任何指令洪泛卡死主线程）；
  修 2 条启动自检假告警（`VerifyPatch` 补参数类型）。
- **v1.3.19**：主线程看门狗（`WATCHDOG: main thread stalled Ns at step [...]` / `resumed`）、
  更新/会话/状态各步 `MarkStep`、客机 `Session taken: phase=… len=…`、
  DBG 行加 `abStartOut/abCancelOut/abStartIn/abCancelIn/abStateIn/abFail`。

## 八、仍未实测 / 需继续实机确认

- 本机双开已确认：连接、会话跟随（menu→airbase→mission）、任务内状态同步、点击同步、暂停 view-only、
  技能计时器同步（开始/取消/对账）均正常；**其余逐项仍需按 [`docs/SMOKE-TEST.md`](SMOKE-TEST.md) 走**：
  炮手/无线电/工程师/投弹手各按钮、机体伤害与起火、系统故障、任务清单/船、无尽模式、结算重载、
  断线重连、3 客机满员、跨机器（非回环）网络。
- 离线门禁只证明补丁/协议/交付物一致，不替代逐项实机表现；目标保持 active 直到全部跑通。
- 出问题时在 F8 面板点 **「导出诊断」**，把**两端各一份 `BepInEx/CoopDiag.txt`** + 第几步 + 复现步骤发我；
  看门狗行 `WATCHDOG: … at step [...]` 会直接给出卡在哪一步。

## 九、此前复核记录（无改动）

- `StateSync` 的 `ApplyControlState` / `ApplyFlightState` / `ApplyCrew`；`InteractionSync` 捕获/重放/重试；
  `NetHost` 后台发送线程/超时；`UnitSync.PollBombs/ApplyBombs`；`SessionHooks` 流程拦截与结算后重载；
  `PauseFix` 的 co-op view-only 暂停/恢复；`CommandSync` 点击捕获/重放 —— 均与注释/设计一致，未发现新问题。
