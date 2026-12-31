# 快速验证清单（v1.6.0 · 两机/多机实测按这个顺序走一遍）

> 目的：用最短时间确认「联机功能完全正常可用，任何操作都同步」。
> 每步给出**怎么操作 / 应该看到什么 / 失败时先看哪**。完整逐项对照见 `docs/REGRESSION-PLAN.md`，
> 同步模型/权威口径见 `docs/SYNC-MODEL.md`，逐版本说明见 `docs/release-notes/`。
>
> 前置：**两端版本完全一致（v1.6.0）**；游戏目录 `BepInEx\plugins\BomberCrewMultiplayer.dll` 与本发布包一致。
> 出问题时请提供：**两端各一份 `BepInEx\CoopDiag.txt`**（游戏内按 F8 → 点「导出诊断」即可，内含版本/角色/会话键/全部 F8 计数 + 日志尾 120 行）+ 第几步 + 复现步骤（谁在哪一步做了什么）。
> 也可附两端 F8 截图。
> F8 面板 = 游戏内按 F8（v1.6.0 界面）：上半区是连接/成员/按钮，计数默认折叠 —— 点 **「▸ 展开详细计数」** 展开（见文末对照）；右上角 `×` 或再按 F8 关闭。

---

## 0. 启动与连接（约 1 分钟）

| 步骤 | 应该看到 |
|---|---|
| 两端都启动游戏，进主菜单 | 日志：`Bomber Crew Co-op (Independent Views) v1.6.0 loaded. Protocol v2, up to 4 players …`；无 `Patch check: … has NO patch` 告警 |
| 房主按 F8 → 点【创建房间（我当房主）】（端口默认 27015） | 日志：`Hosting on 0.0.0.0:27015 (max 4 players)`；F8 状态行显示「● 房主 · N/4」 |
| 客机按 F8 → 填房主 IP:端口 → 连接 | 连上后客机日志：`Connected to host …`；房主 F8：客机数 1，`指令 收到` 随客机动作增长 |
| 客机 F8 看版本行 | `v1.6.0 loaded. Protocol v2`（版本不一致会在握手明确拒绝并提示） |

**失败看**：日志 `Connection refused` / `Protocol mismatch` / 防火墙端口；满员（第 4 个客机）应看到明确拒绝提示（`Room full`）。

## 0b. Steam 邀请（v1.4.0 新增，v1.5.0 增强健壮性；需从 Steam 启动游戏 + 覆盖层）

| 步骤 | 应该看到 |
|---|---|
| 两端都从 Steam 库启动游戏（不要直接双击 exe），并启用 Steam 覆盖层（Shift+Tab） | 日志：`Steam ready: user <昵称> (<SteamID>) build=<build> overlay=on`、`Steam lobby callbacks registered.`；F8 右上角显示绿色 `Steam 已就绪`。若 `overlay=off`：F8 显示黄色 `Steam 覆盖层未启用`，点邀请只会提示按 Shift+Tab（日志 `Steam overlay is disabled — cannot open the invite dialog`），不会弹邀请窗口 |
| 房主按 F8 → 点【创建房间（我当房主）】 | 日志：`Hosting on 0.0.0.0:27015` + `Steam host started (SteamNetworkingSockets P2P, …)` + `Steam lobby created: <id> (friends-only, max 4) ips=… port=27015 ver=1.5.0 build=<build>`；成员区显示「Steam 房间已创建（好友可见）· 已加入 1 人 · 游戏 build <build>」 |
| 房主点【邀请 Steam 好友】 | 日志：`Steam invite dialog opened (lobby …)`；Steam 覆盖层弹出好友列表，选好友发送邀请 |
| 好友在 Steam 里接受邀请（游戏已开着 / 没开都行） | 好友端日志：`Steam invite accepted: GameLobbyJoinRequested lobby=…`（或 `Steam invite: +connect_lobby … on command line`）→ `Steam lobby entered: <id> ver=1.5.0 build=<build> host=… ips=… port=27015` → `Steam connect: ConnectP2P to SteamID …` → `Steam P2P connection established` → `Connected to host via Steam P2P (SteamID …, slot #1, host …)`；随后 `Session received: phase=…` 跟进机库/任务 |
| 房主 F8 看成员 | 出现 `#S1  昵称  ·  Steam`；`Steam 房间已创建（好友可见）· 已加入 N 人 · 游戏 build <build>` |
| 与 IP 联机共存 | 同一房间再让一个人用 IP 填房主地址点【连接】→ 成员里同时有 `#1`（TCP）和 `#S1`（Steam）；两边都能正常同步 |
| Steam P2P 不通时的回退 | 好友端日志：`Steam connect timed out (no WELCOME from …)` → `Steam P2P did not connect — falling back to TCP <ip>:27015` → `Connected to host <ip>:27015`（同一局域网/Radmin 时仍能进） |
| 非 Steam 启动（直接跑 exe） | 日志无 `Steam ready`；F8 显示「Steam 未就绪：从 Steam 启动游戏后即可用 Steam 邀请」；IP/局域网联机照常可用 |
| 多语言（v1.5.0） | 中文界面 F8 右上角显示 `EN` → 点一下整块面板/按钮/提示/计数行变英文，按钮变成 `中文` → 再点切回；`BepInEx/config/workbuddy.bombercrew.coop.cfg` 出现 `[UI]` `Language = en`（或 zh）；重启游戏后保持；启动日志有 `UI language: zh (pref=auto, steam=…, os=…)` |
| 英文界面抽查 | 状态胶囊 `● Offline` / `● Hosting · 1/4 online`；按钮 `Create room (I'm host)` / `Invite Steam friends` / `Force resync` / `Close room` / `Export diagnostics`；提示 `Steam not ready: …` / `Steam overlay is off: …`；计数行 `State packets in …` 等 |
| 游戏 build 不同（v1.5.0） | 好友端进房日志 `Steam invite: game build mismatch (host X, me Y)`，提示「房主的游戏版本（build X）与你的（build Y）不同…」并退出 Steam 大厅（不会连上） |


**失败看**：`Steam lobby: creating …` 之后没有 `Steam lobby created`（看 `Steam CreateLobby failed: …`；20 秒没回调会 `Steam CreateLobby timed out after 20000 ms` 并提示重试）；`Steam lobby lost (members=… owner=…) — a new lobby will be created for this room`（房主大厅丢失，自动重建）；`Steam lobby: host is no longer in the lobby …`（客机发现房主离开，提示「房主已关闭 Steam 房间」）；`房主的游戏版本（build X）与你的（build Y）不同`（游戏 build 不一致，进房被拒）；`Steam connect timed out` 且没有回退（看 `Steam P2P connection closed: …` / `Steam send returned …`）；`Steam 邀请的房主版本是 vX，你是 vY`（两端版本不一致）。
说明：Steam 邀请的「两个 Steam 账号互连」本机无法自动化；传输层已用回环测试 `test/SteamNetTest` 覆盖（46 断言）。

## 0c. v1.6.0：敌机镜像（双方看到同一批敌机）+ DLC

> 重点回归用户报告：「投弹时双方视角敌机不同」。

| 步骤 | 预期（两端对照） |
|---|---|
| 房主开始任意有敌机的任务，进入投弹/轰炸阶段 | 两端同一时刻看到的敌机**数量、型号、位置、朝向一致**；客机 F8 详细计数出现 `敌机 名单 N · 镜像 N · 新建 … · 移除 … · 本地隐藏 …`，`镜像` = 房主当前敌机数；`CoopDiag.txt` 的 `fighters` 行有 `roster: last=… puppetsAlive=… created=… removed=… localRetired=… rosterPkts=… mirrorActive=True` |
| 房主炮手击落一架敌机 | 两端几乎同一时刻少同一架（客机端该傀儡机带爆炸特效消失）；客机 F8 `敌机 移除` 递增；客机不会继续看到幽灵机 |
| 新一波敌机（越界 / 后续 / 无尽 / DLC 王牌）出现 | 客机同样出现同型号敌机（`敌机 新建` 递增）；客机本地不再额外多出敌机（`本地隐藏` 只在任务开局 / 王牌随机时增加，之后不再持续增长）；客机日志无异常 |
| 客机炮手开火打敌机 | 客机有弹道/命中特效；`本机命中忽略` 增长；房主 `命中上报` 增长；敌机血量/击落由房主结算，两端一致 |
| DLC 战役（USAAF / Secret Weapons） | 房主在机库简报页切到 DLC 追加战役标签 → 选关开始 → 客机跟随进同一关（客机日志 `DLC mission resolved: ref=… from DLC '…' (add-on campaign)`、`MissionFollow: GoToMission returned ok=True`）；两端日志有 `DLC installed: dlcmissionpack01,dlcmissionpack02,…` 与 `GameMode: …` |
| DLC 王牌 / V1·V2 火箭 | 房主遇到 / 发射的 DLC 王牌、V1、V2 在客机同位置出现同型号傀儡机；房主击落 / V1 命中伦敦 / V2 逃脱后客机同步消失；客机本地不会另发一枚火箭，也不会本地触发 `V2_ESCAPED` |
| 兼容：新版客机连旧版房主（≤v1.5.0） | 不报错、不断线；客机退回旧软匹配（`CoopDiag.txt` `fighters` 行 `mirrorActive=False`、`rosterPkts=0`）；旧版客机连 v1.6.0 房主行为与 v1.5.0 相同 |

**失败看**：客机 `fighters` 行 `rosterPkts=0` 或 `mirrorActive=False`（没收到名单块 / 退回旧逻辑）→ 看是否与旧版房主混连、或 `Mission mismatch`；`created` 增长但 `puppetsAlive` 一直 0 → `GetFighterForId` 取不到 prefab（对照两端 `DLC installed` 是否一致）；客机 `本地隐藏` 持续增长 → 客机本地还在生成敌机（看 `Harmony patched NN game methods` 是否含新前缀、`CheckPatchParams` 是否 90 verified）；DLC 任务客机不跟随 → 看客机日志有无 `DLC mission resolved`，或 `GameMode for save prefix '…' not found on guest`。

## 1. 房主选存档 → 客机跟随进机库（原始投诉线，重点）

| 步骤 | 应该看到 |
|---|---|
| 房主读档（或新游戏）进机库 | 客机自动跟到**同一个机库**：日志 `Session received: phase=1 mode=… slot=…`；若客机原本在别处，先 `LoadGame` 再跟入 |
| 房主在机库换升级/装备/改名/涂装/招人/训练/改外观/资金/情报 | 客机机库**立刻同步**（两端同屏变化）；F8 `机库/组员 收到` 增长 |
| 房主切存档槽 / 切无尽包 / 切 DLC 战役 | 客机重载到对应机库（日志 `Airbase reload requested by host` 或会话快照变化） |
| 房主回主菜单 | 客机（即使在机库）也回主菜单；日志无 `Guest blocked from …` 报错持续刷屏 |

**失败看**：`MissionFollow: timed out` / `GoToMission did not take` / `ApplyAirbase: save file missing` / `Session ignored (duplicate …)` 是否异常多。

## 2. 房主开始任务 → 客机跟入（重点）

| 步骤 | 应该看到 |
|---|---|
| 房主选任务/出击 | 客机自动跟进任务：日志 `Session received: phase=2 …`、`MissionFollow: queued (ref=…)`、`MissionFollow: calling GoToMission …`、`MissionFollow: GoToMission returned ok=True`；**教程关**应有 `MissionFollow: built tutorial mission 'FIRST_MISSION' for guest` |
| 进任务后（机库/任务切换时）| 客机不会卡在机库/菜单；不会出现「开始任务后没反应 / 窗口未响应」（v1.3.20 双开实测已修：无人炮塔每帧 `FinishEarly()` 曾触发 OP_CANCEL 洪泛卡死客机）。两端日志 **不应出现** `WATCHDOG: main thread stalled …` |
| 客机中途加入（房主已在任务中） | 客机先进入任务、按房主 `missionRef` 跟入（`ApplyAirbase` → `GoToMission`）；进任务后敌机/目标/状态与房主一致 |

**失败看**：`MissionFollow: …` 行停在 `queued` / `waiting for level load` / `GoToMission returned ok=False`；`Session phase=2 skipped`；或出现 `WATCHDOG: main thread stalled Ns at step [...]`（直接指出卡在哪一步，v1.3.19 起）。
**注意**：**关闭游戏窗口/退出游戏**时主线程停止跑 `Update`，日志末尾出现 1~3 条 `WATCHDOG: main thread stalled … at step [...]` 属正常（那时正在卸载 BepInEx/销毁场景，几秒后进程退出）；只有**游戏仍在进行中**（窗口还在、其他玩家能看到你还在线）出现持续 WATCHDOG 才是卡死。

## 3. 任务内基础操作（任意一项不同步都算 bug）

| 操作（谁做都要两边一致） | 应该看到 |
|---|---|
| 选中组员 + 点击机舱移动/交互/站台按钮/机库面板按钮 | 对端同一组员做同样动作；F8 `操作 收到`/`点击 发出` 增长 |
| 高度 / 起落架 / 弹舱门 / 燃油混合 / 增压 / 紧急降落 / 返航中止 / 倍速 / 慢动作 | 两边仪表/按钮/动作一致；`操作` 计数增长 |
| 跳伞命令 / 起飞 / 投弹 / 装弹臂（逐个挂架）/ 灭火器 / 燃油左右转移 / 站台锁定 / 巡航标记与清除 / 组员入座/修理/灭火/急救/装弹链/绞盘/跳伞 | 两边同时生效 |
| 炮塔瞄准/开火/炮手技能（专注、防御射击、试射、弹种、导弹）/ 无线电（情报、自动标记、喷火支援）/ 桶滚 / 紧急俯冲 / 规避高炮 / 拍照 | 对端看到同一门炮开火、同一技能激活、同一冷却扫条；`技能 激活/收到/对账` 增长 |
| 炮塔连续打一整个弹链 | `弹舱/弹链`读数两边约 1 秒内一致、换链时机基本同时（v1.3.5） |
| 炮手打敌机 | 击落耗时≈单机（不再 2 倍快）；两边同一架掉血/死亡；房主 F8 `敌机 命中上报`↑、客机 `敌机 本机命中忽略`↑（正常）、`断流放行`=0 |
| 敌机靠近/被击落 | 两边同一架敌机位置/朝向/摧毁一致；**v1.6.0 起为房主名单镜像**：客机 F8 详细计数出现 `敌机 名单 N · 镜像 N · 新建 … · 移除 … · 本地隐藏 …`，`镜像` = 房主当前敌机数；房主击落一架 → 客机同刻带爆炸移除同一架；客机不再有幽灵敌机（连旧版房主才退回旧软匹配） |

## 4. 机体伤害与起火（房主权威）

| 场景 | 应该看到 |
|---|---|
| 敌方火力/高炮/撞击/火焰扫到机体 | 掉血速度≈单机（**1×**，v1.3.3）；两边同一部位血量一致；F8 `机体 受伤 发出/应用` 增长 |
| 发动机起火/熄灭 | 约 1 秒内两边同一台发动机同火势/同时熄灭（v1.3.1） |
| 电路不可靠 → 舱内起火（FireArea）火势/蔓延/熄灭 | 约 1 秒内两边同一火区一致、不掉双倍火伤；组员“身上着火/跑离火源”一致（v1.3.2） |
| 液压/氧气/电路的「不可靠/故障/修复」 | 约 1 秒内两边告警与状态一致；故障时行为一致（如液压坏 → 弹舱门/起落架同样受限）（v1.3.4） |
| 客机自己的炸弹/导弹近爆自伤 | 发起客机自己也能看到掉血（v1.1.2 回显、v1.3.3 只算一次） |
| 护航船任务（炸弹艇/友军船） | 任一方打到船 → 两边同一艘掉血/爆炸一致；被毁 → 两边都触发失败/完成表现（v1.3.11） |
| 目标（工厂/船/潜艇/水坝）与雷达标记/航点 | 两边同一目标掉血/摧毁/锁定状态一致 |

## 5. 任务清单（含多计数目标）

| 场景 | 应该看到 |
|---|---|
| 主/支线目标完成/失败 | 两边清单同时勾选/变红（v1.1.1+） |
| 多计数目标（「摧毁 3 个目标」/「拍 N 张照」等） | 房主显示 1/3、2/3 → 客机**实时**同样 n/N；完成瞬间两边都完成（v1.3.17） |
| 房主切换“返航/中止” | 两边一致（事件 + 随清单 2Hz 对账） |
| 拍照 | 两边都执行拍照动作；拍照类目标以房主结果为准并同步 |

## 6. 任务结束与结算

| 步骤 | 应该看到 |
|---|---|
| 房主打完/返航 → 结算界面 | 房主看到结算；客机**不显示**结算界面（设计如此）；日志 `Airbase reload requested by host`；客机自动重载到房主保存后的机库 |
| 客机在结算后的机库看机库 | 与房主一致（资金/经验/升级/死亡组员处理都按房主存档） |
| 无尽模式任务结束 | 同上；无尽分数/波次在任务内以房主为准（v1.3.8/v1.3.9） |

## 7. 无尽模式

| 场景 | 应该看到 |
|---|---|
| 进入无尽模式、完成一波 | 两边 HUD **分数**约 1 秒内一致（v1.3.8）；「第 N 波」标签一致（v1.3.9） |
| 切「三连目标 / 大满贯」波次 | 客机弹舱装载跟房主一致且不反复重置（v1.3.12/v1.3.13） |
| （已知限制）波次目标/高炮 | 两端各自随机生成，**波次目标本身不同步**（见 `docs/SYNC-MODEL.md` 已知取舍） |

## 8. F8 强制同步（房主按钮）

| 场景 | 应该看到 |
|---|---|
| 任务中点「强制同步」 | 客机状态被拉齐到房主：油量/泄漏、挂架/弹药（原字段）、发动机火、系统故障/不可靠、灭火器、起落架、弹舱门、高度、目标、站台锁定、燃油转移、导弹计数、返航、弹舱配置（v1.3.13 起） |
| 机库中点「强制同步」 | 房主保存存档 + 让客机重载机库 |
| 主菜单中点「强制同步」 | 重发会话快照给客机 |

---

## F8 计数对照（判断「有没有在按预期走」）

**房主侧**：
- `状态包 发出` · `指令 收到 / 失败` · `操作同步 收到 / 失败` · `点击 发出`
- `乘员交互 发出 / 收到 / 待重试 / 失败` · `机库/组员 发出 / 收到 / 待处理 / 失败`
- `周期对账 发出 / 收到` · `远端弹药 炸弹 标记 / 抑制 · 火箭 抑制 · 待重放`
- `战斗 伤害 收到 · 结算 应用 · 标记 收到 · 航向 收到`
- `敌机 命中上报 · 目标 列表 · 弹舱配置 发出`（v1.3.14）
- `机体 受伤 发出 · 弹仓 收到 · 炮塔 收到` · `技能 激活 发出 / 收到 / 对账`
- `会话 主机 phase=… mode=… slot=… variant=… ref=…`

**客机侧**：
- `状态包 收到 / 应用` · `指令 发出 · 操作 发出 / 收到`
- `乘员交互 发出 / 收到 / 待重试 / 失败` · `机库/组员 发出 / 收到 / 待处理 / 失败`
- `周期对账 收到 / 失败` · `远端弹药 炸弹 标记 / 抑制 · 火箭 抑制 · 待重放`
- `战斗 伤害 发出 · 血量 应用 · 标记 发出 · 目标`
- `敌机 本机命中忽略 · 幽灵本地 · 断流放行 · 目标 列表 · 弹舱配置 收到`（v1.3.14）——注意：**`断流放行` 正常应为 0**（持续增长 = 房主状态包断流）
- `机体 受伤 应用 · 弹仓 应用 · 炮塔 应用` · `技能 激活 发出 / 收到 / 对账`
- `会话 主机 phase=…`（房主会话快照摘要，v1.2.8）

## 已知限制（不是 bug，见 `docs/SYNC-MODEL.md`）

- 客机不显示结算界面（结算/写档以房主为准，客机在房主保存后重载机库）。
- **无尽模式波次目标/高炮**：两端各自随机生成，波次目标不同步（HUD 分数/波次号/弹舱配置已同步）。
- **敌机波次/触发（v1.6.0）**：房主权威名单镜像——房主每包发完整名单（稳定编号/机型/位置/朝向），客机按同型号创建/移除/隐藏本地幽灵，傀儡机不跑本地 AI；镜像生效时客机本地 `FightersHazardArea` / `OutOfBoundsTrigger` / `LauncherSite` / `AceFighterSpawner` 不再生成敌机。连旧版房主（≤v1.5.0）时自动退回旧的软匹配（旧行为保留）。
- **DLC**：DLC 追加战役任务（USAAF / Secret Weapons 的 Add-on campaigns 关卡）可跟随；DLC 机型/王牌/V1·V2 火箭纳入镜像；DLC 王牌在客机端不重复登记击败目标/播报；DLC 无尽包沿用既有无尽同步。
- **友军喷火**：两端各自本地模拟飞行/索敌（位置不同步；伤害只算房主那份）。
- **组员位置/携带物**各自模拟（命令/交互/伤害/生死/跳伞标志已同步）。
- 伤害不回滚、无语音、技能解锁状态不同步；协议 v2 不能与 v0.9.1 及更早版本混连。
