# 自上次实机测试（v1.0.7）以来改了什么（v1.0.8 → v1.6.0）

> 依据：`BepInEx/LogOutput.log` 最后一次写入是 **2026-12-19 01:07:48**，日志里加载的是 **v1.0.7**
> （那次会话验证了：加载/补丁/9 部位钩子/技能钩子、握手连接、`Session received: phase=1`、
> `Mission mismatch` 忽略）。
> **2026-12-19 10:20 起首次双开实机验证（本机两个 v1.3.20 实例，127.0.0.1）**：
> 连接、会话跟随（主菜单→机库→任务 C02_M03）、任务内状态/点击/技能同步、暂停 view-only 已实测通过。
> 其余逐项仍需按 `docs/SMOKE-TEST.md` 继续实测。

---

## v1.6.0（本次）：敌机镜像同步（修「投弹时双方视角敌机不同」）+ DLC 支持（USAAF / Secret Weapons）

| 方面 | 改了什么 |
|---|---|
| 敌机名单 | 房主每个状态包末尾追加完整敌机名单块（`[0x52][1][count]{uint id, str 机型ID, float lx ly lz, float qx qy qz qw, byte flags}`）；稳定编号按实例分配；机型 ID 取自 `FighterCoordinator.m_fighterTypePrefabsTotal`（含 DLC 追加机型）。`StateSync.VERSION` 仍 5、协议仍 2；旧版客机忽略尾部，新版客机连旧房主自动退回旧软匹配 |
| 客机镜像 | 新增 `Sync/FighterSync.cs`：按名单用 `GetFighterForId(机型ID)` 实例化同型号傀儡机；关闭 `FighterAI`、自走动力学子类（`FighterDynamicsV2Rocket`）、`FighterRocketLauncher`、`AceFighterInMission`；状态标为 KeepingRange；`LateUpdate` 用帧间速度外推 + 指数平滑写位置/朝向；名单消失的傀儡机播爆炸特效后移除；本地非傀儡敌机 `SetActive(false)` 隐藏并清理本地误登记的王牌目标 |
| 客机本地刷新压制 | 5 个 Harmony 前缀（仅 `FighterSync.SuppressLocalSpawns`：新版房主名单生效中且客机在线）：`FightersHazardArea.Spawn`、`OutOfBoundsTrigger.Update`、`LauncherSite.Update`、`AceFighterSpawner.Init`、`AceFighterSpawner.DoSpawn` → 客机本地不再生成 / 发射 / 随机王牌 |
| DLC 战役跟随 | `SessionSync.FindMission` 在 `GameFlow.GetCampaign()` 找不到时，再按 `SaveData.GetLastDLCCampaignSelected()` 对应扩展 → 所有已安装 DLC 的 `GetCampaign()` / `GetGameMode().GetCampaign()` / `GetEndlessGameMode().GetCampaign()` 查找并跟随；命中日志 `DLC mission resolved: ref=… from DLC '…' (add-on campaign)` |
| 诊断 | F8 客机详细计数新增 `敌机 名单 N · 镜像 N · 新建 N · 移除 N · 本地隐藏 N`（中/英）；`CoopDiag.txt` fighters 行追加名单计数、新增 `dlc` 行（installed / mode / prefix / endless / lastDlcCampaignSelected）；日志打印 `DLC installed: …`、`GameMode: …` |
| 工程 | `tools/action-audit-inputs.json` +5 补丁目标 +5 反射字段；`tools/VerifyPatches` 字段表 +5；门禁：ActionAudit 192、patch classes 90、CheckPatchParams 90 verified、patch safety 92 methods、field coverage clean |
| 未实机验证 | 本次未启动游戏；请按 `docs/SMOKE-TEST.md` §0c 实测（敌机镜像 / DLC / 旧房主兼容） |

## v1.5.0：Steam 联机健壮性（参考 BomberCrewMP 的 SteamFlight / Refresh）

- 游戏 build 号写入大厅 `coop_build`，客机进房比对（版本同但 build 不同也拒绝）。
- 邀请前检查 `SteamUtils.IsOverlayEnabled()`；覆盖层未启用时提示按 Shift+Tab，不再假报已打开邀请窗口；F8 标签三态。
- `CreateLobby`/`JoinLobby` 20 秒超时并 `Cancel()`；大厅创建失败 5 秒后再重试。
- 每秒轮询大厅：房主大厅丢失自动重建；客机发现房主不再是房主 → 提示「房主已关闭 Steam 房间」。
- `+connect_lobby` 同时读进程命令行与 `SteamApps.GetLaunchCommandLine`。
- 导出诊断加 `steam` 行；修底部 toast 画在窗口外看不到的问题（改画在 F8 卡片正下方）。
- 传输/同步逻辑与协议不变。

## v1.4.1：F8 面板继续美化（纯 UI）

- 状态胶囊（绿/黄/灰圆角色块）、Steam 状态标签 + 场景标签 + 版本号小标签、`By 123fa98` 下 2px 琥珀强调线。
- 窗口自动贴合内容高度（修 v1.4.0 底部空白）、阴影、背景上下渐变；分区标题；IP 深色地址框 + 成员圆角条；房主操作两行布局。
- 无功能/协议变更。

## v1.4.0：F8 面板全新界面 + Steam 邀请联机（与局域网/IP 联机共存）

- **F8 面板新界面**：深色圆角卡片 + 琥珀主按钮 + 折叠式「详细计数」（默认收起，点开看全部计数行）；
  `×` 关闭；底部状态 toast。计数行文字与原来完全一致（导出诊断不变）。
- **Steam 邀请**：房主「邀请 Steam 好友」→ Steam 覆盖层邀请 → 好友接受后自动加入
  （`GameLobbyJoinRequested` 回调，或 Steam 用 `+connect_lobby <id>` 启动游戏）。
  传输走 **SteamNetworkingSockets P2P**（`CreateListenSocketP2P` / `ConnectP2P`，NAT 穿透 + 中继）；
  10 秒没连上自动回退房主 IP 的 TCP。**同一个房间同时接 TCP 客机 + Steam 客机**：
  新增 `CoopHost`/`CoopGuest` 门面合并两种传输（Steam 客机 id 从 1000 起，TCP 1..N）。
- 非 Steam 启动（Steam API 未初始化）时 Steam 功能自动禁用，不影响 IP/局域网联机。
- 新增真实 Steam P2P 回环测试 `test/SteamNetTest`（同账号自连，24 断言全过）。

---

## v1.3.23（本次）：工程与诊断修复（构建可复现 / F8 诊断日志尾 / 入房不阻塞）

- **构建不可复现**：SDK 默认把当前 git commit 嵌进 `AssemblyInformationalVersion`
  （如 `1.3.22+a533b80…`）。包总是在提交前构建 → 包内 DLL 内嵌的是**上一个** commit，
  提交后重建哈希就变 → `verify-all.py` 的 artifact consistency 必失败。修复：csproj 加
  `<Deterministic>true</Deterministic>` + `<IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion>`，
  DLL 只取决于源码，提交前后重建字节一致。
- **F8 导出诊断日志尾缺失**：`File.ReadAllLines(LogOutput.log)` 用 `FileShare.Read`，与
  BepInEx 的写句柄冲突 → 用户三份 `CoopDiag.txt` 末尾都是 `Sharing violation`。修复：改用
  `FileStream(..., FileShare.ReadWrite | FileShare.Delete)` + `StreamReader` 逐行读。
- **AcceptLoop 可能被慢链路客机阻塞**：WELCOME / 缓存会话快照从接受连接线程直接写 → 改走
  `_outbox`（OnlyId），由发送线程按 FIFO 发出；接受线程立即继续接受下一个连接。
- 无协议变更、无同步行为变更。已知未改：`NetHost` 单发送线程广播；v1.3.22 敌机 5Hz 的
  `count=0` 与「主机无敌机」同值（边缘情况）。

---

## v1.3.22（本次）：优化「联机卡顿：客机掉帧 + 飞机抖动」

- **现象**：客机（尤其 VPN）任务中「越打越卡、敌机一多就卡」，伴飞机抖动、整体掉帧。
- **根因**：① 状态包 10Hz 带全部敌机（最多 48 架 × 31 字节，敌机越多带宽/处理越大）；
  ② 每包 `new` 字典/数组/List，Mono GC 高频下掉帧。
- **优化**（`Sync/StateSync.cs`）：敌机位置改为每 2 包发一次（~5Hz，飞机/操控/组员仍 10Hz）；
  热路径缓冲复用（字典/数组/组员 List 静态复用）。无协议语义变更。

---

## v1.3.21（本次）：修「跨网联机第二个人连不进来」

- **现象**：房主 + 两台客机走 Radmin/VPN 隧道时，第一个客机连上正常玩；第二个客机每次「连上 →
  主机刚发会话快照 → 立刻断开」，反复 8 次（主机日志 `Guest #N connected → Sent session snapshot →
  Guest #N disconnected`）。链路快的没事，链路慢的必现。
- **根因**：主机给新客机发 ~135KB 会话快照（含存档 JSON）时一次 `Write` 整帧，套接字
  `SendTimeout=1000ms`；链路一慢这次写超过 1 秒就被判超时 → 主机 `RemoveClient` 把客机踢掉。
- **修复**（`Net/NetHost.cs`）：大帧按 16KB 分块逐块发送（每块都远小于超时，对协议透明）+ 发送超时 1s→5s。
- 无协议变更；与 v1.3.20 的「任务内 OP_CANCEL 洪泛卡死」是两个独立问题。

---

## v1.3.20（本次重点）：「开始任务后客机卡死 / 未响应」的真正根因已找到并修复

- **根因**：任务开始时无人入座的炮塔，游戏 `StationGunner.Update` 的 else 分支**每帧**对 6 个技能计时器
  （focus / defensiveFire / incendiary / HE / AP / reload）调 `FinishEarly()`（无线电/工程师站同类）。
  `AbilitySync.CaptureCancel` 原来每次 `FinishEarly()` 都广播一条 `KIND_ABILITY(48)+OP_CANCEL`（5 字节）→
  房主进任务瞬间向客机灌 **~1500+ 条/秒** OP_CANCEL；客机收件循环 `while (取指令)` 永远取不完 → 主线程卡死、
  窗口「未响应」，而房主只发不收看起来正常。v1.0.7 那次「开始任务后没反应」也是同一原因。
  （实测特征：客机停在 Airbase，`WATCHDOG: main thread stalled … at step [cmdApply kind=48 len=5]`）
- **修复**：
  1. `CaptureCancel` 用已同步的激活状态缓存去重，只在计时器真的「激活→结束」时才广播 OP_CANCEL；
  2. `ApplyCancel` 对已不激活的计时器直接跳过（不调游戏 `FinishEarly`）；
  3. 房主/客机收件循环每帧最多处理 200 条指令（任何洪泛不再卡主线程）；
  4. 顺手修 2 条启动自检假告警（`Station.SetLockedInStation` / `BomberUpgradeConfig.SetName` 自检没带参数类型）。
- **诊断（v1.3.19 同版）**：主线程看门狗 `WATCHDOG: main thread stalled Ns at step [...]` / `resumed`；
  客机 `Session taken: phase=… len=…`；DBG 行加 `abStartOut/abCancelOut/abStartIn/abCancelIn/abStateIn/abFail`。
- **双开实测结果**：房主开始任务 C02_M03 后客机 ~2 秒跟进（`Session received: phase=2` →
  `MissionFollow: queued (ref=C02_M03)` → `GoToMission returned ok=True` → `Mission_Main`），
  之后任务内飞行/点击同步/暂停 view-only 均正常，连续 ~7 分钟 0 条 WATCHDOG、`abCancelOut=8`（仅真实结束）。
> 本文按「你会看到什么」分组汇总这段时间的修复；逐版本细节见 `docs/release-notes/`。

---

## 上次反馈的「开始任务后还是未响应」——已连修 6 处（重点先测这条）

| 版本 | 修了什么 |
|---|---|
| v1.0.8 | 客机跟任务改为**分帧分步**（先确保在机库 → 下一帧 `GoToMission`），不再同一帧 `LoadGame`+`GoToMission` 双重加载卡死；房主加载完成前不发快照 |
| v1.2.0 | **关键**：分帧跟随没设 `Following`，客机自己的「仅房主」拦截把 `GoToMission` 拦掉了（日志 `Guest blocked from GoToMission` 还假装 `returned ok=True`）→ 现在所有程序化跟随调用都包在 `SessionFollow.Run` 里（有静态门禁） |
| v1.2.4 | 客机在**机库**时房主退回主菜单客机不跟（`IsInMissionOrAirbase` 误用 `m_isInMission`）→ 改按场景判定 |
| v1.2.5 | 房主加载/转场时连入的客机**迟到快照被丢** → 入队每帧重试 |
| v1.2.7 | 房主点「新游戏」进**教程关**（合成任务 `FIRST_MISSION`，不在战役任务表里）客机跟不进 → 挂 2 参数 `GoToMission` + 客机重建 `FIRST_MISSION` |
| v1.2.2 / v1.2.3 | **无尽包（variant）** 与 **GameMode（DLC 战役/无尽包）** 不同步 → 会话快照带包名、按存档前缀切 GameMode |

**验证**：房主开始任务 → 客机日志依次 `MissionFollow: queued` → `calling GoToMission` → `GoToMission returned ok=True`
（教程关多一行 `built tutorial mission 'FIRST_MISSION' for guest`），**不再出现** `Guest blocked from GoToMission` / `dropped` / `did not take`。

## 流程 / 会话 / 联机健壮性（v1.1.x ~ v1.2.x）

- **任务结束/结算归房主**（v1.1.3 / v1.1.5）：客机不显示结算界面；房主保存后发 `reload=1` 快照 → 客机重载到结算后的机库（标准 + 无尽）。
- **客机不能自行退主菜单**（v1.1.4）；断线重连重新评估会话；断线清待重放/交互队列。
- **客机跟随时不再把游戏内部配置设置当操作发出**（v1.2.1：`SendCommand` 总闸 + `ConfigSync` 跟随闸）。
- **切存档槽**会同步重载（v1.1.3）；**满员拒绝现在能看到「房间已满」**（v1.1.8）；**断开后立刻重连**竞态修复（v1.1.9）。
- F8「强制同步」在**机库 / 主菜单**也有用（v1.2.6）；F8 面板自适应高度（v1.2.9，不再被 540px 裁掉底部计数）；F8 新增「会话 主机/已应用」状态行（v1.2.8）。
- 传输层自动化测试扩到 **17 组 84 断言**（`test/NetTest`，含真实 NetIo/NetHost/NetGuest 源码）。

## 机库与组员（v1.0.9 ~ v1.1.1）

- **组员管理**：雇佣 / 训练与改训 / 改名 / 发型发色肤色 / 嘴眼胡须 / 体型（v1.1.0）；**轰炸机改名**（v1.1.1）。
- **乘员交互整类同步**（v1.0.9）：修理、灭火、急救、拾取/存放、装弹链、绞盘、跳伞点、入座、医疗床 —— 按语义重放。
- **投弹挂架掩码**修复（多投/反向污染）、**燃油左右转移**、**站台锁定**、**键盘倍速**、**导弹重放**、**返航对账**（v1.0.9）。

## 伤害与随机状态：统一收成「房主权威 1 份」（v1.1.2 ~ v1.3.10）

以前两台机器各自模拟、各自掷骰、各自结算，造成重复/分叉；现在按下表收敛：

| 机制 | 版本 | 现在谁说了算 |
|---|---|---|
| 客机自己造成的机体伤害自己看不到 | v1.1.2 | 房主回显 `KIND_HULL` 给发起者 |
| 炸弹 / 导弹伤害双倍（对端重放也真实结算） | v1.1.6 | 只在发起方结算；对端重放只保留表现（`OrdnanceSync`） |
| **敌方火力/高炮/碰撞/火焰打轰炸机 ≈ 2 倍** | v1.3.3 | **只算房主模拟 1 份**；客机只上传「自己炸弹/导弹」造成的机体伤害 |
| **炮塔/喷火/撞击打敌机 ≈ 2 倍** | v1.3.10 | **只算房主模拟 1 份**；客机本机命中不再结算/上报（幽灵敌机仍可本地击落） |
| 油量/泄漏、站台锁定、导弹计数 | v1.1.1 | 房主 1Hz 周期对账（`KIND_AIRCRAFT 38`） |
| 发动机起火（点火是随机掷骰） | v1.3.1 | 房主 1Hz 广播火势，客机确定性复刻点火块/`PutOutFire` |
| 舱内/电路起火 FireArea（随机点火/蔓延/烧血） | v1.3.2 | 房主 1Hz 广播火区；客机关闭本地火逻辑、只镜像；火伤按部位合并防挤爆 |
| 液压/氧气/电路的「不可靠/故障」（随机计时） | v1.3.4 | 房主 1Hz flags；客机按房主走故障路径/冻结计时/`Repair` |
| 炮塔弹药 / 弹链数（假开火消耗滞后） | v1.3.5 | 房主 1Hz 广播原始字段，客机对齐 |
| 强制同步的弹药恢复（旧代码改坏每链容量） | v1.3.0 | 改回写原始字段 `m_currentAmmo/m_numBelts/m_isInfinite` |

## 目标 / 船 / 清单（v1.3.11 / v1.3.17）

- **任务护航船**（`BombBoat` / `FriendlyBoat`）纳入目标同步（v1.3.11）：伤害上报/应用、血量世界快照、摧毁与任务触发器两端一致；
  顺带修好「给船结算伤害传空 `DamageSource` 抛 NRE」的隐患。
- **多计数目标进度**（v1.3.17）：「摧毁 N 个目标」「拍 N 张照」的 **n/N** 实时跟房主；完成判定先归一客机计数
  （修「本地计数不同步 → 客机目标卡未完成」的隐患）。

## 敌机身份：键 → 位置（v1.3.6 / v1.3.7）

敌机是运行时生成的，原来用「翼序号+机序号」键认机；**中途加入正在飞的任务**或波次不一致时键会指到别的飞机：

- v1.3.6：位置同步的键匹配需在 120 单位内，否则按最近距离；
- v1.3.7：**伤害 / 血量 / 雷达锁定**也按位置认机（局部坐标 → 35 单位内最近；找不到就跳过，不按键瞎猜）。

## 无尽模式（v1.3.8 / v1.3.9 / v1.3.12 / v1.3.13）

- HUD **分数 / 波次结果** 1Hz 以房主为准（v1.3.8）；HUD **「第 N 波」标签**跟房主（v1.3.9）；
- **弹舱装载配置**（标准/三连/大满贯 `SetBombLoadType`）以房主为准（v1.3.12），同配置不广播、客机不重置（v1.3.13）；F8 强制同步也带配置名。

## 诊断 / 工具（v1.2.8 ~ v1.3.16）

- F8 新增：会话状态行（v1.2.8）、敌机命中上报/本机命中忽略/幽灵本地/断流放行/目标列表/弹舱配置（v1.3.14）。
- 构建 **0 错误 / 0 警告**（v1.3.16 清掉 4 个未使用字段）。
- 门禁（`tools/verify-all.py`，12 步）：ActionAudit 182 verified、补丁类 85/85、KIND 空间、跟随门禁、反射字段覆盖、
  动态安装补丁覆盖、文档↔代码一致、交付物一致（含安装布局）、传输层 84 断言。

---

## 先测这 6 条（有问题按此反馈）

1. **开始任务（含教程关/新游戏/中途加入）** → 客机能进任务（见上面日志）。
2. **炮手打敌机 / 敌方打轰炸机** → 击落与掉血速度≈单机（不是 2 倍）；两边同一目标数值一致。
3. **起火与系统故障**（发动机火、舱内火、液压/氧/电 不可靠）→ 约 1 秒内两边一致。
4. **任务清单**（含多计数 n/N）与**护航船**任务 → 两边一致。
5. **无尽模式** HUD（分数/波次号）与弹舱切换 → 跟房主。
6. **F8 强制同步**（任务/机库/主菜单三种场景）→ 客机状态对齐；F8 `断流放行` 保持 0。

完整步骤与期望日志/F8 计数见 [`docs/SMOKE-TEST.md`](SMOKE-TEST.md)（或解压包 `使用说明.txt` 末尾的「实机验证顺序」）。
