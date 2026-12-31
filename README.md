# Bomber Crew 联机 Mod（当前版本 v1.6.0 · 最多 4 人 · 独立视角 · 各操作同步 · Steam 邀请 · 简中/English · 敌机镜像 + DLC）

> By 123fa98

给单机的《Bomber Crew》加真正的联机：**最多 4 人各跑一个游戏窗口，各有自己的视角、自己的鼠标、
自己的选中组员，共用同一架飞机同时操作。** 不是"共用一块画面"，也不是"轮流点"。

> 本文件只写"现在是什么样"。每个版本的根因/改动细节见 `docs/release-notes/`；
> **两机实测按 [`docs/SMOKE-TEST.md`](docs/SMOKE-TEST.md) 的顺序走一遍**（每步给出期望现象/F8 计数/日志关键字）；
> 自你上次实测（v1.0.7）以来的改动汇总见 [`docs/CHANGES-SINCE-v1.0.7.md`](docs/CHANGES-SINCE-v1.0.7.md)（含「先测这 6 条」）；
> 同步模型/权威口径见 [`docs/SYNC-MODEL.md`](docs/SYNC-MODEL.md)，
> 动作与通道的完整对照表见 [`docs/SYNC-COVERAGE.md`](docs/SYNC-COVERAGE.md)。
>
> **所有联机电脑必须用同一版本的插件**（当前 **1.6.0**，网络协议 v2，与 1.0.0 ~ 1.5.0 兼容；
> 与 v0.9.1 及更早版本不能混连，握手会提示"协议版本不一致"）。
>
> **全部历史版本（v0.2 ~ v1.6.0，共 65 个安装包）已发布到
> [GitHub Releases](https://github.com/123fa98/bombercrew-multiplayer/releases)**：
> 每个版本一个 tag + 一个 `BomberCrew_multiplayer_Mod V<版本>.zip` 附件，Release 正文即该版本的发布说明。

---

## 安装（每台电脑都要做）

1. 完全退出游戏；把 `dist/BomberCrew_multiplayer_Mod V1.6.0/BepInEx`、`winhttp.dll`、`doorstop_config.ini`
   解压到游戏根目录（与 `BomberCrew.exe` 同级），`BepInEx/plugins` 里**只留**
   `BomberCrewMultiplayer.dll`（同名旧名 `BomberCrewDualMouse.dll` 会被编译安装自动清理）。
2. 启动游戏，`BepInEx/LogOutput.log` 应出现 `Harmony patched NN game methods.`、
   `Hull damage hooks installed on 9 bomber part types.`，且没有 `Patch check: … has NO patch`。
3. 详细说明见 `dist/BomberCrew_multiplayer_Mod V1.6.0/使用说明.txt`。

## 快速开始

1. 所有人进游戏，按 **F8** 打开联机面板。
2. 一台点【创建房间（我当房主）】当房主（面板显示 IP）；其余最多 3 人填 IP 点【连接】。
   **或者用 Steam 邀请**（需从 Steam 启动游戏）：房主点【邀请 Steam 好友】→ 好友在 Steam 里接受邀请 →
   游戏自动启动/自动加入，走 Steam P2P 直连（不需要 VPN / 端口映射）。两种方式**可以混用**：
   同一个房间既能接 IP 客机也能接 Steam 客机；Steam P2P 10 秒没连上会自动回退到房主 IP（TCP）。
   邀请需要 **Steam 覆盖层**（Shift+Tab 可启用）；未启用时 F8 面板会显示「Steam 覆盖层未启用」并提示，不会假报已打开邀请窗口。
   双方游戏 build 不同也会在进房时被拒绝（v1.5.0）。
3. 房主选存档 → 所有人进同一个机库 → **只有房主能开始任务**。
4. 进任务后：各自看自己的视角、点自己的鼠标/组员；所有操作会同步到其他所有人。
5. 房主 F8【强制同步】：一键把权威状态打包推给所有客机（兜底）。任务中推全量任务状态；机库会让客机按房主存档重载机库；主菜单会让客机跟随回主菜单。
6. ESC = 本地查看界面（不暂停仿真）；再按 ESC 关闭，不影响别人。客机退出用 F8【断开连接】。
7. F8 面板：默认只显示连接/成员信息，**点「▸ 展开详细计数」**才展开全部计数行；
   「导出诊断」始终在折叠行右侧。右上角 `×` 或再按 F8 关闭面板。
8. **多语言**（v1.5.0）：F8 面板右上角点 `EN` / `中文` 一键切换界面语言（立即生效并保存）；默认 `auto` ——
   跟随 Steam 游戏语言（简中→中文，其它→English），Steam 未就绪时跟随 Windows 显示语言。
   想固定语言：改 `BepInEx/config/workbuddy.bombercrew.coop.cfg` 的 `[UI] Language = auto|zh|en`。

## 现在同步了什么（v1.6.0）

| 类别 | 说明 |
|---|---|
| 会话/流程 | 房主选存档、进机库、开始任务、任务结束/结算、切存档槽、回主菜单、无尽包选择、DLC 战役/无尽包（GameMode）；客机跟随（任务/机库加载分帧分步，不会双重加载卡死）；客机不能自行改流程 |
| 驾驶台 | 目标高度、起落架、起飞、桶滚、紧急俯冲、规避高炮、紧急降落、跳伞命令、返航/中止、3× 倍速（按钮+键盘）、慢动作（Ctrl）、站台锁定 |
| 领航/无线电/炮手/工程师/投弹手 | 所有站台按钮：航线标记、情报、自动标记、喷火支援、炮手技能与弹种、导弹、燃油混合/增压、发动机灭火器（含剩余数量）、燃油左右转移、投弹（挂架状态一致）、弹舱门、拍照、挂架装/卸弹 |
| 乘员交互（v1.0.9 起） | 修理、灭火、急救、拾取/存放物品、装弹链、手动绞盘、跳伞点、入座、医疗床 —— 按**语义**同步（不是转发点击），对端不依赖面板/选中态 |
| 机体与敌人 | **敌机：房主权威名单镜像（v1.6.0）**——房主每个状态包附带完整敌机名单（稳定编号 / 机型 ID / 相对轰炸机位置 / 朝向）；客机按同型号创建缺失的、带爆炸效果移除房主已击落的、隐藏本地任务脚本生成的幽灵敌机；傀儡机关闭本地 AI 与自走动力学，只跟房主数据走（帧间外推 + 平滑）。旧版房主退回 v1.3.6 键匹配 / 最近距离软同步。**DLC（v1.6.0）**：DLC 追加战役任务可跟随进入（`FindMission` 查 DLC 战役结构）；DLC 机型 / 王牌 / V1·V2 火箭同样走名单镜像；镜像生效时客机本地不再生成敌机（FightersHazardArea / OutOfBoundsTrigger / LauncherSite / AceFighterSpawner 前缀压住）。机体伤害**房主权威**（敌方火力/高炮/碰撞/火焰只算房主模拟那一份，v1.3.3；对敌机伤害同理只算房主那份，v1.3.10）+ 客机自己弹药的回显（v1.1.2）；引擎/油箱/液压/氧气/电路/起落架/组员损伤；发动机起火/舱内起火房主对账（v1.3.1/v1.3.2）；敌机伤害/血量/锁定按位置认机（v1.3.7，位置来自 v1.6.0 名单镜像；旧房主仍走 v1.3.6 键匹配/最近距离）；炮塔瞄准/开火（对端假开火不重复算伤害）；弹仓挂架；目标/敌机伤害双向上报结算；**炸弹/导弹（v1.1.6）只在发起方结算伤害**（对端爆炸/弹道照常显示，不再双倍） |
| 技能计时器（v0.9.1 起） | 18 个支援技能同步"计时器本身"（绕过冷却/座舱/解锁守卫），含剩余秒数对账、取消、喷火支援副作用去重 |
| 机库配置 | 升级/装备槽、装备细节/涂装、乘员装备、资金/情报、轰炸机改名；组员管理（v1.1.0）：雇佣、训练/改训第二技能、改名与外观（整只 `Crewman` 的 JSON 同步） |
| 连续量对账（v1.1.1） | 房主 1Hz 广播油量/泄漏、站台锁定位图、导弹余量/序号；客机拉回；**v1.3.1 追加发动机起火/火势**（客机确定性点火/熄灭）；**v1.3.2 追加火区（FireArea）**（客机镜像、关闭本地火逻辑）；**v1.3.4 追加液压/氧气/电路 不可靠+故障 flags**（随机可靠性计时，由房主权威）；**v1.3.5 追加炮塔弹药/弹链数**（1Hz 对齐 HUD 与换链时机）；**v1.3.8 追加无尽分数/波次结果**（HUD 分数以房主为准） |
| 强制同步 | 房主 F8【强制同步】：任务中 = 油量、挂架、弹药（当前弹链+备用弹链，v1.3.0 修复）、引擎、系统故障、灭火器、起落架/舱门、高度目标、任务目标、站台锁定、燃油转移方向、导弹余量、返航开关 + 一帧完整世界快照；**v1.2.6 机库 = 房主保存 + 客机重载机库；主菜单 = 重发会话** |
| 断线重连（v1.1.4） | 断线清空会话去重键/待重放队列；重连后重新评估主机当前状态 |

细节、判定口径与"哪些是设计如此"见 [`docs/SYNC-COVERAGE.md`](docs/SYNC-COVERAGE.md)。

## 版本历史（摘要；详见 `docs/release-notes/vX.md`）

| 版本 | 重点 |
|---|---|
| **v1.6.0** | **敌机镜像同步（修「投弹时双方视角敌机不同」）+ DLC 支持**：① 房主状态包尾部追加完整敌机名单（稳定编号 / 机型 ID / 局部位置 / 世界朝向；状态包 VERSION 仍 5、协议仍 v2，旧客机忽略尾部、新客机连旧房主自动退回软同步）；② 客机按名单创建同型号「傀儡机」（DLC 机型 / 王牌 / V1·V2 均可），关闭本地 AI / 自走动力学，`LateUpdate` 按房主数据外推 + 平滑驱动位置与朝向；③ 房主击落 / 离开的敌机客机同步移除（带爆炸特效）；④ 客机本地任务脚本生成的敌机隐藏，镜像生效时客机端 `FightersHazardArea.Spawn` / `OutOfBoundsTrigger.Update` / `LauncherSite.Update` / `AceFighterSpawner.Init/DoSpawn` 被压住（5 个 Harmony 前缀）；⑤ DLC 追加战役（USAAF / Secret Weapons 的 Add-on campaigns 关卡）可跟随：`SessionSync.FindMission` 查 `SaveData.GetLastDLCCampaignSelected()` 对应扩展 + 所有已安装 DLC 的战役结构；⑥ F8 客机新增「敌机 名单/镜像/新建/移除/本地隐藏」计数，`CoopDiag.txt` 增 `dlc` 行与 fighters 名单计数，日志打印 `DLC installed` / `GameMode` / `DLC mission resolved` |
| **v1.5.0** | **Steam 联机健壮性（参考 BomberCrewMP 的 SteamFlight 做法）+ 多语言界面（简体中文 / English）+ 新文件命名**：**多语言**：F8 右上角 EN/中文 一键切换（保存到 `[UI] Language`），默认 auto 跟随 Steam 游戏语言、其次 Windows 显示语言；F8 全部文字/提示/计数行/错误文案本地化（新增 `Localization.cs`）。**Steam 健壮性**（传输/同步逻辑不变）：① 游戏 build 号写入大厅 `coop_build`，客机进房比对（版本同但 build 不同也拒绝）；② 邀请前检查 `SteamUtils.IsOverlayEnabled()`，覆盖层未启用时提示按 Shift+Tab（F8 标签三态：已就绪 / 覆盖层未启用 / 未就绪）；③ `CreateLobby`/`JoinLobby` 20 秒超时并 `Cancel()`，失败 5 秒后再重试；④ 每秒轮询大厅：房主大厅丢失自动重建、客机发现房主不再是房主时提示「房主已关闭 Steam 房间」；⑤ `+connect_lobby` 同时读进程命令行与 `SteamApps.GetLaunchCommandLine`；⑥ 导出诊断加 `steam` 行；修底部 toast 一直画在窗口外看不到的问题（改画在 F8 卡片正下方）。**命名**：安装包/目录/GitHub 附件统一为 `BomberCrew_multiplayer_Mod V<版本>.zip`（历史附件同步重命名） |
| **v1.4.1** | **F8 面板继续美化**（纯 UI，不改同步/协议）：状态胶囊（绿/黄/灰圆角色块）、Steam 状态标签 + 场景标签 + 版本号小标签、`By 123fa98` 下加 2px 琥珀强调线、窗口自动贴合内容高度（修 v1.4.0 底部空白）+ 阴影 + 背景上下渐变、分区标题、IP 深色地址框 + 成员圆角条、房主操作改两行布局 |
| **v1.4.0** | **F8 面板全新界面 + Steam 邀请**：深色圆角主题 / 琥珀主按钮 / 折叠式详细计数；房主「邀请 Steam 好友」→ 好友接受邀请自动加入（SteamNetworkingSockets P2P 直连，NAT 穿透 + 中继；10 秒没连上自动回退房主 IP 的 TCP）；**与 IP/局域网联机共存**（同一房间可同时接 TCP 客机与 Steam 客机；非 Steam 启动时自动禁用 Steam 功能）。新增 `Steam/SteamLobby.cs`、`SteamHost.cs`、`SteamGuest.cs`、`Net/CoopHost.cs`、`CoopGuest.cs`；新增真实 Steam P2P 回环测试 `test/SteamNetTest`（24 断言全过） |
| **v1.3.23** | **工程/诊断修复**：① 构建可复现（不再把 git commit 嵌进 DLL 版本串 → 提交后重建字节一致，`verify-all` 的交付物一致性门禁不再漂）；② F8 导出诊断的日志尾改为 `FileShare.ReadWrite` 读取，修复 `Sharing violation`（以前导出的 CoopDiag 日志尾永远是空的）；③ `NetHost` 接受连接线程不再直接写会话快照（改走发送队列），慢链路入房不拖慢其他人连接 |
| **v1.3.22** | **优化联机卡顿**：敌机位置同步 10Hz→5Hz（飞机/操控/组员仍 10Hz，敌机带宽与客机处理量减半）；热路径缓冲复用（消除每包 `new` 字典/数组/List 的 GC 顿卡）。针对「客机越打越卡、敌机一多就卡 + 掉帧」 |
| **v1.3.21** | **修「跨网联机第二个人连不进来」**：主机给新客机发 ~135KB 会话快照时一次 `Write` 整帧 + `SendTimeout=1000ms`，链路一慢就超时把客机踢掉（实机：Radmin VPN 下第二个客机「连上→发快照→断开」反复 8 次）。现在大帧分块 16KB 逐块发送 + 发送超时 1s→5s |
| **v1.3.20** | **修「开始任务后客机卡死/未响应」**：无人炮塔每帧对 6 个技能计时器调 `FinishEarly()` → `CaptureCancel` 每条都广播 OP_CANCEL（~1500+/秒）灌满客机收件循环、主线程卡死。现在只在计时器真的激活→结束时广播（状态缓存去重），客机跳过已结束计时器的取消，两端收件循环每帧限 200 条；并修 2 条启动自检假告警。**首次双开实机验证通过**（房主开始任务 C02_M03 → 客机 ~2 秒跟进任务并正常飞行） |
| v1.3.19 | 卡死定位诊断：主线程看门狗（`WATCHDOG: main thread stalled Ns at step [...]`）、全步骤标记、`Session taken:` 行、DBG 行加 `abStartOut/abCancelOut/abStartIn/abCancelIn/abStateIn/abFail` |
| v1.3.18 | F8 新增**一键导出诊断**按钮：把版本/角色/会话键/所有 F8 计数 + `LogOutput.log` 尾 120 行写入 `BepInEx/CoopDiag.txt`（仅 UI，不改同步） |
| v1.3.17 | 任务清单**多计数目标进度同步**（「摧毁 N 个」「拍照 N 张」的 n/N 实时跟房主）；完成判定先把客机计数归一，修「本地计数不同步导致客机目标卡未完成」的隐患 |
| v1.3.16 | 清理 4 个未使用字段（构建 **0 错误 / 0 警告**）；复核 ActionSync 待重放队列（无行为变化） |
| v1.3.15 | 会话跟随健壮性：mission follow 去重键补上无尽变体与 GameMode 前缀；标准战役缺存档时明确告警（此前静默）；文档补「友军喷火各端本地模拟」取舍 |
| v1.3.14 | F8 面板补 v1.3.10~1.3.13 诊断计数（仅观测）：`敌机 命中上报/本机命中忽略/幽灵本地/断流放行`、`目标 列表`（含船）、`弹舱配置 发出/收到` |
| v1.3.13 | 弹舱配置同步加固：`SetBombLoadType` 同配置也会 `Reset()` 弹舱 → 同配置不广播/客机不重置；F8 强制同步末尾带上弹舱配置名；`check-kinds` 加「KIND 常量 ≥3 次引用」门禁 |
| v1.3.12 | 弹舱装载配置（`BombBay.SetBombLoadType`，标准/三连/大满贯）以房主为准同步（`KIND_BOMB_LOAD(54)`）；客机本地脚本切换被拦截 |
| v1.3.11 | 任务护航船（`BombBoat` / `FriendlyBoat`）纳入**目标**同步：伤害上报/应用、血量世界快照、摧毁与任务触发器两端一致；修好给船结算伤害时空 `DamageSource` 抛异常的问题 |
| v1.3.10 | 对敌机伤害只算**房主那份**：炮塔有组员时两边 AI 都自动开火 → 以前敌机吃双份机枪/喷火/撞击伤害；现客机本机命中不再结算也不上报（房主 `KIND_DAMAGE`/`KIND_WORLD` 为准），幽灵敌机仍可本地击落 |
| v1.3.9 | 无尽模式 **HUD 波次号也跟房主**：按房主 `m_waveReached` 调 `EndlessModeUI.SetWave`（v1.3.8 的补充，无协议变更） |
| v1.3.8 | 无尽模式**分数/波次结果 1Hz 以房主为准**：`KIND_AIRCRAFT(38)` 追加总分+到达/完成波次（`EndlessModeGameFlow.EndlessModeResult`），客机 HUD 分数与房主一致 |
| v1.3.7 | 敌机**伤害/血量/锁定**改按位置认机：`KIND_DAMAGE`/`KIND_WORLD`/`KIND_TAG` 附带敌机局部坐标，接收端找 35 单位内最近的敌机（找不到就跳过，不按键瞎猜）；旧发送端退回键 |
| v1.3.6 | 敌机位置同步匹配更稳健：`(翼序号,机序号)` 键匹配需在 120 单位内，否则改用最近距离（修中途加入/波次不一致时敌机被套到错误飞机上） |
| v1.3.5 | 炮塔**弹药/弹链 1Hz 对账**：房主广播每个供弹器的当前弹链剩余+备用弹链数（原始字段），客机对齐 → HUD 读数与换弹链时机一致（假开火消耗滞后导致的漂移被拉平） |
| v1.3.4 | 同步**液压/氧气/电路的「不可靠/故障」状态**（可靠性计时是随机的）：房主 1Hz 下发 flags，客机按房主状态 set unreliable/走故障路径/Repair；修好 F8 强制同步对这三套系统的恢复 |
| v1.3.3 | 机体伤害口径收敛为「房主权威」：客机只上传**自己炸弹/导弹**造成的机体伤害；敌方火力/高炮/碰撞/火焰不再由客机重复上传（以前敌方火力约 2 倍伤害） |
| v1.3.2 | 同步**舱内/电路起火（FireArea）**：房主 1Hz 广播每个火区（起火/火势/中心）；客机镜像点火/熄灭并关闭本地随机点火与蔓延；客机不再本地烧火（不再双倍火伤）；火焰伤害按部位在 0.1s 批次内合并 |
| v1.3.1 | 同步**发动机起火状态**：游戏里点火是随机判定、两边各自算 → 房主 1Hz 广播每台发动机起火/火势，客机确定性复刻点火（复刻 `DamageUpdate` 点火块）或熄灭（`PutOutFire`）；强制同步的点火也改为确定性 |
| v1.3.0 | 修「强制同步」的炮塔弹药恢复：旧代码用 `SetAmmoPerBelt(当前剩余, linked:true)` 把每链容量/链接弹链标志改坏 → 改为直接恢复 `AmmoFeed.m_currentAmmo/m_numBelts/m_isInfinite`；发送也改发原始值 |
| v1.2.9 | F8 面板改为 `GUILayout.Window` 自适应高度（修房主模式下底部计数/会话行被 540px 裁掉）+ 窗口夹回屏幕 |
| v1.2.8 | F8 新增「会话 主机/已应用 phase mode slot variant ref」状态行；跟随门禁补上 v1.2.7 教程关路径检查 |
| v1.2.7 | 修：新战役第一关（教程关 `FIRST_MISSION`）跟不进——`StartNewGame` 走的是 `GoToMission(mission, bool)` 2 参数重载，旧钩子只挂 1 参数；改挂 2 参数 + 客机按 `m_initialMission` 重建教程关 |
| v1.2.6 | F8「强制同步」在机库/主菜单也有用：机库 = 房主保存 + 广播 `reload=1` 会话快照（客机重载机库）；主菜单 = 重发会话（客机跟随回菜单）；任务中不变 |
| v1.2.5 | 修：房主正在加载/转场时连入的客机会丢掉迟到快照（`BuildFromScene` 返回 null 即丢弃）→ 入队每帧重试补发，直到房主场景稳定 |
| v1.2.4 | 修：客机在机库时房主退回主菜单客机不跟随（`IsInMissionOrAirbase` 误用 `m_isInMission`，机库恒为 false；连带房主同槽新游戏客机不重载）→ 改为场景判定；加门禁 |
| v1.2.3 | 同步「GameMode（战役 / DLC 扩展包 / 无尽包）」：客机按房主存档前缀解析并切到同一 GameMode（DLC 战役、DLC 无尽包才能读对存档/进同一关）；找不到时警告不崩 |
| v1.2.2 | 无尽模式「包（Endless pack/variant）」同步：会话快照追加包名；客机按名 `SetEndlessModeVariant` 再 `ResetEndlessMode`；换包会重载客机；进任务优先用房主的 missionRef |
| v1.2.1 | 跟随期间（`Following`）不再把游戏内部配置设置当玩家操作发出去：`SendCommand` 总闸 + `ConfigSync.AirbaseReady` 加 `Following` 闸（避免客机跟随无尽机库时把 `SetLoadout` 的改动反向发给房主） |
| v1.2.0 | **关键修复**：v1.0.8 的分帧跟随没设 `Following`，客机自己的「仅房主可操作」拦截把 `GoToMission/LoadGame/GoToAirbaseBasic/ReturnToMainMenu` 挡掉 → 客机跟不进任务；现 4 个流程帮助方法内包 `SessionFollow.Run`，并新增 `tools/check-following.py` 门禁 |
| v1.1.9 | 修「客机断开后立刻重连」竞态（旧接收线程收尾清掉新连接标志、ClientId 残留）；传输层测试扩到 17 组 **84 断言**；新增 KIND 号空间门禁 `tools/check-kinds.py` |
| v1.1.8 | 修满员拒绝 BYE 丢失（被拒客机现在能看到「房间已满」）；客机断开后释放连接；新增传输层自动化测试 `test/NetTest`（37 断言全过） |
| v1.1.7 | F8 新增「远端弹药 标记/抑制/火箭抑制/待重放」诊断行；新增补丁类覆盖率检查 `tools/check-patch-coverage.py`（80/80 全覆盖） |
| v1.1.6 | 修复炸弹/导弹伤害双倍：对端重放的炸弹/导弹只保留爆炸/弹道表现，不再结算伤害（每次投弹/导弹只算一次） |
| v1.1.5 | 无尽模式结算后也触发客机重载机库（与标准结算一致） |
| v1.1.4 | 客机不能自行退主菜单；断线重连重新评估会话 |
| v1.1.3 | 任务结束/结算归房主驱动 + 客机重载到结算后的机库；修切存档槽不同步；清空过期待重放动作 |
| v1.1.2 | 修：客机自己造成的机体伤害，客机自己看不到（KIND_HULL 回显给发起者） |
| v1.1.1 | 房主 1Hz 周期对账（油量/站台锁定/导弹）；轰炸机命名；强制同步扩展（含目标清单） |
| v1.1.0 | 机库组员管理同步：雇佣 / 训练 / 改名与外观 |
| v1.0.9 | 乘员交互整类同步；投弹挂架掩码修复；燃油转移；站台锁定；键盘倍速；导弹重放；返航对账 |
| v1.0.8 | 客机跟任务改分帧分步（修「开始任务后未响应」）；房主加载完再广播 |
| v1.0.7 | 强制同步补发世界快照；灭火器数量实时同步 |
| v1.0.6 | 缩进视角旋转修正；灭火器数量入强制同步 |
| v1.0.5 | 相机 yaw 跨 0°/360° 缝隙修正 |
| v1.0.4 | 房主 F8「强制同步」（KIND_FULL 49） |
| v1.0.3 | 会话去重改为「生效后才记录」；加载中收到任务快照改为延迟重试 |
| v1.0.2 | ESC 改 view-only 不暂停；机体伤害双向；旧名 DLL 清理 |
| v1.0.1 | 会话快照幂等；不再双重加载；ESC 守护；修「开始任务后客户端卡死」 |
| v1.0.0 | 2 人 → 最多 4 人；协议 v2；中途加入只给新人发快照；ESC 重做 |
| v0.9.x | 支援技能计时器同步；机体/发动机/油箱/组员伤害；弹仓挂架；炮塔假开火 |
| v0.8.0 | 战斗与任务同步：目标/敌机伤害、雷达锁定、航点、任务清单 |
| v0.5 ~ v0.7 | 指令/操作/世界状态/配置四条通道；会话同步骨架；抖动修到刚体 |

## 已知限制 / 取舍（不是 bug）

- **客机不显示结算界面**（v1.1.3 设计）：结算数字与写档以房主为准；房主结算保存后客机重载到结算后的机库。
- **目标/敌机伤害「两边都上报、双方都结算」**：两边各自模拟的命中都会上报并在双方结算；炮塔对端假开火、炸弹/导弹只由发起方结算伤害（v1.1.6），因此每次开火/投弹/导弹只算一次；两边结果一致。
- **机体伤害口径（v1.3.3）**：房主权威 —— 敌方火力/高炮/碰撞/火焰按房主的模拟结算一份；客机只上传自己炸弹/导弹造成的机体伤害（这些只在发起方结算）。只在客机模拟里发生的敌方攻击不再计入（敌机位置以房主为准）。
- **组员位置/携带物**仍是各自模拟（命令、交互、伤害已同步）；没有强制拉回（强拉会瞬移）。
- 敌机以房主名单精确镜像（v1.6.0；连旧版房主时退回按翼/序号/最近距离软匹配）；DLC 王牌在客机端只镜像飞机本身（不重复登记击败目标/播报）；DLC 无尽包沿用既有无尽同步；伤害不回滚；无语音；技能解锁状态不同步（计时器照样同步）。
- 暂停以本地 view-only 为准（`PauseFix` 守护，不会冻住没菜单的游戏）。
- 协议 v2：不能与 v0.9.1 及更早版本混连。

## 源码结构

```
BomberCrewMultiplayer/
  CoopPlugin.cs           入口、F8 面板、Update 驱动、启动自检
  Net/NetIo.cs            报文头/读写工具/PROTOCOL_VERSION
  Net/NetHost.cs          房主：3 客机连接、广播/定向/排除转发、心跳超时
  Net/NetGuest.cs         客机：连接、收发线程、最新状态/会话槽位
  Sync/SessionSync.cs     会话快照（phase/mode/slot/saveJson/missionRef + reload）与跟随状态机；v1.6.0 FindMission 含 DLC 追加战役
  Sync/SessionHooks.cs    客机流程拦截（LoadGame/GoToMission/StartNewGame/ToDebrief/ReturnToMainMenu…）+ 房主结算钩子
  Sync/ActionSync.cs      站台语义动作（KIND 2–14、20–34、36、37）
  Sync/InteractionSync.cs 乘员交互语义通道（KIND 35）+ 重试队列
  Sync/CombatSync.cs      目标/敌机伤害、雷达锁定、航点、任务清单（KIND 40–44）
  Sync/UnitSync.cs        机体伤害（KIND 45）、弹仓（46）、炮塔（47）
  Sync/AbilitySync.cs     支援技能计时器（KIND 48）
  Sync/ForceSync.cs       房主全量强制同步（KIND 49）
  Sync/ConfigSync.cs      机库配置（KIND 15–19）+ 组员管理（50–52）+ 命名（53）
  Sync/PeriodicSync.cs    房主 1Hz 对账（KIND 38：油量/站台锁定/导弹）
  Sync/OrdnanceSync.cs    对端重放的炸弹/导弹只保留表现、不重复结算伤害（v1.1.6）
  Sync/StateSync.cs       10Hz 世界状态（位姿/控制/组员/旧敌机段）+ 相机修正
  Sync/FighterSync.cs     v1.6.0 房主敌机名单块 / 客机镜像傀儡机 / 本地敌机刷新压制（5 个 Harmony 前缀）
  Sync/PauseFix.cs        ESC view-only 暂停菜单与守护
  Sync/CommandSync.cs     指令路由、点击捕获与重放
  ClickRouter.cs / DispatchState.cs / Patches.cs   点击路由与光标补丁
tools/
  ActionAudit/            静态校验：补丁目标/字段/注入参数（用 Cecil 读真实游戏 DLL）
  VerifyPatches/          静态校验：补丁目标签名与反射字段
  DllProbe/               Cecil 小工具（看类型/字段/IL）
  check-patch-coverage.py 补丁类 ↔ 审计清单覆盖率检查（85/85）
  check-kinds.py          MSG_CMD 指令号空间冲突/漏路由检查
  check-following.py      客机跟随流程调用必须包在 SessionFollow.Run（防被自身拦截挡住）
  check-fields.py         反射字段 + 动态安装补丁目标覆盖率检查：源码里 AccessTools.Field 与 harmony.Patch 用到的必须都在审计/VerifyPatches 清单里
  check-artifacts.py      交付物一致性：构建 DLL / 游戏目录已安装 DLL / dist 目录 / zip 包 / 使用说明 / 发布说明 / README 必须同一版本；并检查安装布局（winhttp.dll、doorstop_config.ini、BepInEx core、无旧名 DualMouse DLL）
  check-docs.py           文档↔代码一致性：文档引用的 F8 计数/日志关键字必须仍在源码里，关键文档必须提到关键计数与日志行
  CheckPatchParams/       补丁参数注入级校验：85 个补丁类的 Prefix/Postfix 参数名/类型/__instance/__result 必须与真实目标方法一致（Harmony 按名绑定，名字错会让整个补丁类失效）
  check-patch-safety.py   补丁异常安全：87 个 Prefix/Postfix/Finalizer 必须自带 try/catch（或其调用链有 try/catch / 纯赋值），异常不能漏进游戏方法
  verify-all.py           一键跑全部门禁（构建+审计+覆盖率+指令号+测试）
  NetTest/                传输层+编解码自动化测试（真实 NetIo/NetHost/NetGuest 源码，17 组 84 断言）
  pack.py / release.py    打包到 dist/BomberCrew_multiplayer_Mod V<版本>.zip / 发布当前版本到 GitHub Releases
  release_all.py          批量发布 dist 下全部历史版本到 GitHub Releases（幂等：已一致则跳过）
  nexus_upload.py         用 Nexus Mods 官方 Upload API v3 上传安装包 / 给已有文件加新版本 / 写 changelog（见 docs/NEXUS-UPLOAD.md）
docs/
  SYNC-COVERAGE.md        当前动作/通道覆盖表
  NEXUS-UPLOAD.md         Nexus Mods Upload API（v3）上传说明：认证、流程、工具用法、排错
  SYNC-MODEL.md           同步模型与判定规则
  SMOKE-TEST.md           快速验证清单（两机实测按顺序走一遍；含 F8 计数对照与已知限制）
  VERIFICATION.md         验证快照（当前版本：门禁结果、交付物哈希、未做的实机验证、复核记录）
  CHANGES-SINCE-v1.0.7.md 自上次实机测试(v1.0.7)以来的改动汇总（按影响分组 + 先测这 6 条）
  AUDIT-CLOSURE.md        老审计（v0.9.1）7 项部分可用 + 5 类不可用 的逐项关闭对照
  ACTION-AUDIT.md         v0.9.1 审计报告（历史）
  HANG-DIAGNOSIS.md       「开始任务后未响应」排查报告
  REGRESSION-PLAN.md      两机实机回归清单（按功能分区 + 期望日志/F8 计数）
  release-notes/          各版本根因/改动/回归清单
```

## 构建与校验

```
dotnet build BomberCrewMultiplayer/BomberCrewMultiplayer.csproj -c Release -p:InstallOnBuild=false
dotnet tools/ActionAudit/bin/Release/net8.0/ActionAudit.dll .
dotnet tools/VerifyPatches/bin/Release/net8.0/VerifyPatches.dll gamedlls/Assembly-CSharp.dll
python tools/verify-all.py                            # 一键跑全部门禁（推荐）
# 或分步：
#   python tools/check-patch-coverage.py / python tools/check-kinds.py
#   dotnet run --project test/NetTest.csproj -c Release   # 传输层自动化测试（约 17 s，84 断言）
python tools/pack.py
```

当前结果（v1.6.0）：构建 0 错误 / 0 警告；ActionAudit **192 verified / 0 failures**；
VerifyPatches **ALL PATCH TARGETS VERIFIED**；`check-patch-coverage.py` **ALL PATCH CLASSES COVERED（90 个补丁类全覆盖）**；
`check-kinds.py` **KIND SPACE CLEAN（53 常量无冲突/无未路由）**；`check-following.py` **FOLLOW GUARD CLEAN**；`check-fields.py` **FIELD COVERAGE CLEAN**；`check-patch-safety.py` **PATCH SAFETY CLEAN**；`CheckPatchParams` **90 verified / 0 bad / 0 skipped**；`check-docs.py` **DOCS CONSISTENT**；`check-artifacts.py` **ARTIFACTS CONSISTENT**；传输层自动化测试 `test/NetTest` **84 passed / 0 failed**。

## 发布到 GitHub Releases

- **当前版本**：`$env:GITHUB_TOKEN='github_pat_xxx'; python tools\release.py --notes-file docs\release-notes\v1.6.0.md`
- **全部历史版本**：`$env:GITHUB_TOKEN='github_pat_xxx'; python tools\release_all.py`
  （枚举 `dist/BomberCrew_multiplayer_Mod V*.zip`，按版本号从旧到新建 tag + Release + 附件 `BomberCrew_multiplayer_Mod V<版本>.zip`；
  Release 正文取 `docs/release-notes/v<版本>.md`，末尾自动附安装包大小/SHA-256；**幂等**，已一致则跳过；
  `--dry-run` 只列计划，`--only` / `--from` / `--to` 可筛选版本）
- **没有本地 token 时**：把 `dist/*.zip` 推到 `release-assets` 分支（= main + `dist/*.zip`），
  `.github/workflows/publish-all-releases.yml` 会用 Actions 自带的 `GITHUB_TOKEN`（`contents: write`）
  自动跑 `release_all.py` 发布全部版本；也可以在 Actions 页面手动 Run workflow。
  注意：token 需要 fine-grained PAT 且对本仓库有 **Contents: Read and write** 权限（classic PAT 需 `repo`）。

## 配置 / 网络

- 端口默认 UDP 不涉及：房主监听 **TCP 27015**（F8 面板可改，`BepInEx/config/...` 里也保存上次 IP）。
- 房主最多 3 客机（共 4 人）；满员新连接会被拒绝并提示。
- 需要 IP 互通（局域网 / 虚拟网卡如 Radmin VPN / Hamachi 均可）。
- 日志：`BepInEx/LogOutput.log`（插件日志，F8 有各通道计数）；`BomberCrew_Data/output_log.txt`（Unity 日志）。
