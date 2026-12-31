# 两机实机回归清单（当前插件 v1.6.0）

> 用途：两台电脑都装 **v1.5.0**（`BepInEx/plugins` 里只留 `BomberCrewMultiplayer.dll`），按下面顺序跑一遍。
> 每项都写清「怎么操作 → 看什么（画面 / F8 计数 / 日志）→ 期望结果」。发现问题时把
> **两端**的 `BepInEx/LogOutput.log`（必要时加 F8 面板截图）一起发来，日志里的关键字能直接定位到通道。
>
> F8 面板上的计数行（主机/客机各一套）：
> - `操作同步 收到/失败 · 点击 发出`
> - `乘员交互 发出/收到/待重试/失败`
> - `机库/组员 发出/收到/待处理/失败`
> - `周期对账 发出/收到/失败`
> - `远端弹药 炸弹 标记/抑制 · 火箭 抑制 · 待重放`
> - `战斗 伤害 发出/收到 · 血量 应用 · 标记 发出/收到 · 航向 发出/收到 · 目标`
> - `机体 受伤 发出/收到 · 弹仓 收到/收到 · 炮塔 收到/收到`
> - `技能 激活 发出/收到 · 对账`
> - `会话 主机 phase=… mode=… slot=… variant=… ref=…`（房主）/ `会话 已应用 phase=…`（客机，v1.2.8）
> - `会话 去重 · 任务跟随跳过 · 暂停守护`
>
> 日志（`LogOutput.log`）关键字速查：
> `Session received: phase=`、`MissionFollow: queued`、`MissionFollow: calling GoToMission`、
> `MissionFollow: GoToMission returned ok=`、`Guest blocked from …`、`Session published`、
> `Airbase reload requested by host`、`Abort state reconciled to host`、
> `Remote interaction not resolved`、`FuelTransfer: engineer panel closed`、
> `Deferred crew op expired`、`Periodic aircraft sync failed`、`Remote missile replay failed`、
> `Remote action failed`、`Remote dispatch failed`、`Patch check: … has NO patch`。

---

## 0. 连接前（每台）

- [ ] 启动后在 `LogOutput.log` 搜索 `Patch check:` → **不应出现** `has NO patch` / `not found`
      （`Harmony patched NN game methods.` 的 NN 应 ≥ 80）。
- [ ] 版本行：`Bomber Crew Co-op (Independent Views) v1.5.0 loaded. Protocol v2`。
- [ ] 旧名 DLL 清理：`plugins/` 里只有 `BomberCrewMultiplayer.dll`。

## 1. 连接 / 房间

| 操作 | 期望 |
|---|---|
| 房主 F8【创建房间】，客机填 IP 点【连接】 | 客机 `Connected to host …`；房主 `Guest #N connected`；双方 F8 显示成员列表 |
| （4 人时）第 4 个窗口再连 | 第 4 个窗口显示 **`连接失败: 房间已满（最多 4 人）`**（v1.1.8 修复）；房主 3 人不受影响 |
| 客机点【断开连接】，**不重启游戏**再点【连接】 | 重新握手成功、F8 新编号、能收状态（v1.1.9 修复；日志 `Session tracking reset (disconnected)` 后重新 `Session received`） |
| 房主**正在加载/转场**时客机连入（如房主刚点开始任务/刚切存档槽） | 房主场景稳定后客机收到会话快照（房主日志 `Sent session snapshot to new guest #N`；客机 `Session received: phase=…`）并跟随到房主当前状态（v1.2.5） |
| 客机在机库点「退出到主菜单」/ 暂停菜单→退出 | 被拦截（`Guest blocked from ReturnToMainMenu (host-only).`），仍留在机库 |
| 房主在机库点「退出到主菜单」 | 客机跟随回主菜单：日志 `Session received: phase=0 …`（v1.2.4 修复；以前客机会留在机库）；随后房主读同槽/新游戏/进无尽，客机正常跟随重载 |
| 断网/关闭房主进程 | 客机 `Disconnected from host`，F8 显示未连接；重新连接正常 |

## 2. 会话跟随（v1.0.8 / v1.1.3）

| 操作 | 期望 |
|---|---|
| 房主选存档进机库 | 客机跟到同一机库（`Session received: phase=1`）；同槽同模式重复快照被 **忽略**（`Session ignored (duplicate …)`） |
| 房主点「新游戏」（进教程关 `FIRST_MISSION`，v1.2.7） | 客机日志 `MissionFollow: built tutorial mission 'FIRST_MISSION' for guest` → `calling GoToMission` → `returned ok=True`；两边同为教程关、新兵/初始装备一致 |
| 房主点「开始任务」 | 客机日志依次：`MissionFollow: queued` → `calling GoToMission` → `GoToMission returned ok=True`；**不应出现** `Guest blocked from GoToMission (host-only).` 或 `MissionFollow: GoToMission did not take`（v1.2.0 修复）；**不再未响应**；两边进 `Mission_Main` |
| 房主在机库**切到另一个存档槽** | 客机载入同一个槽（v1.1.3） |
| 任务结束 → 房主在结算界面点继续/退出 | 房主 `Session published: scene=Airbase (reload airbase requested)`；客机 `Airbase reload requested by host (slot=…)` 并重载机库（v1.1.3）；两边组员（阵亡已移除）/XP/金钱/通关统计一致 |
| 无尽模式结算退出 | 同上（v1.1.5）；客机重载到结算后状态 |
| DLC 战役 / DLC 无尽（v1.2.3） | 房主选 DLC 扩展战役或 DLC 无尽包 → 客机日志 `GameMode synced: prefix=<DLC前缀> (<模式名>)`（无尽另有 `Endless variant synced`）；两边机库/战役界面属同一扩展、同一存档、同一关；客机没装该 DLC 时日志 `GameMode for save prefix … not found on guest` 且不崩 |
| 无尽模式选包（v1.2.2） | 房主选非默认包（DLC 扩展）→ 客机日志 `Session received: phase=1 mode=1 slot=0 variant=<包名>` → `Endless variant synced: <包名>`；两边预设配装一致、开始后进同一关；房主中途换包 → 客机 `Airbase reload requested by host (… variant=…)` 重载 |
| 客机任务结束 | 客机日志 `Guest blocked from ToDebrief (host-driven).`；不自己弹结算界面 |

| **敌机镜像（v1.6.0）** | 投弹 / 战斗全程：两端敌机数量 / 型号 / 位置 / 朝向一致；房主击落 → 客机同刻带爆炸移除同一架；客机 F8 `敌机 名单/镜像/新建/移除/本地隐藏` 与 `CoopDiag.txt fighters … roster:` 对照；客机无幽灵敌机；连旧版房主自动退回旧软匹配 |
| **DLC 追加战役（v1.6.0）** | 房主在简报页 DLC 标签（USAAF / Secret Weapons）选关开始 → 客机跟随进同一关（日志 `DLC mission resolved: … (add-on campaign)`）；DLC 王牌 / V1·V2 火箭两端同位置出现、同刻消失；客机本地不另发火箭 / 不本地触发 `V2_ESCAPED` |

## 3. 任务内：操作同步（v0.5~v1.0.9）

| 操作 | 期望 |
|---|---|
| 驾驶台：高度/起落架/起飞/桶滚/紧急俯冲/规避高炮/紧急降落/跳伞命令/返航/锁定 | 对端同时生效；F8「操作同步 收到」递增；锁定状态两边一致且 1 秒后不被对账改回 |
| 3× 倍速（按钮与键盘）与慢动作（Ctrl） | 两边同时加速/减速 |
| 领航/无线电/炮手/工程师/投弹手 各按钮 | 对端同样生效（F8「技能 激活/对账」递增） |
| 投弹（只装 2 挂架） | 两边只落这 2 架；**目标掉血量与单机一致**（v1.1.6）；对端仍有爆炸/弹坑/音效；F8 对端「远端弹药 炸弹 抑制」随爆炸增加、房主「标记」+2 |
| 多发导弹 | 两边余量一致；对端「火箭 抑制」+1（v1.1.6） |
| 无尽模式进入三连/大满贯波次（v1.3.12/v1.3.13） | 约 1 秒内客机弹舱装载（挂架/炸弹数）与房主一致；房主投弹/装弹客机表现一致；**同配置不会反复重置客机弹舱**（挂架状态不被冲掉） |
| 多计数目标（v1.3.17：「摧毁 N 个目标」「拍 N 张照」等） | 房主清单显示 1/3、2/3 时客机实时同步显示同样 n/N；完成瞬间两边都变完成（客机不卡未完成）；失败类计数同样跟房主 |
| 护航船任务（v1.3.11：BombBoat / FriendlyBoat） | 任一方炸到船 → 两边同一艘船掉血/爆炸一致；船被毁 → 两边都触发失败/完成表现（目标以房主为准） |
| F8「导出诊断」（v1.5.0） | 生成 `BepInEx/CoopDiag.txt`：version 1.5.0 / role / session / 各计数 / 日志尾 120 行 |
| 炮塔对敌机造成伤害（v1.3.10 / F8 v1.3.14） | 击落一架敌机的时间 ≈ 单机（不再约 2 倍快）；两边同一架敌机血量/死亡一致；客机炮塔仍有弹道/命中特效；**F8：房主「敌机 命中上报」增长、客机「本机命中忽略」增长、「断流放行」应保持 0** |
| 炮塔瞄准/开火 | 对端看到同一门炮开火（假开火不重复结算）；伤害只算一次；**连续开火时两边弹药/弹链读数与换链时机在 ~1 秒内一致**（v1.3.5） |
| 燃油混合 / 增压 | 两边一致 |
| 发动机灭火器 | 两边同一台发动机启动灭火；**剩余次数两边都 −1**（v1.0.7） |
| 燃油 左→右 / 右→左 转移 | 两边油量同方向变化；关面板后两边都停（F8 周期对账收敛） |

## 4. 乘员交互（v1.0.9）

| 操作 | 期望 |
|---|---|
| 选组员 → 点损坏部件「Repair」 | 两边**同一个组员**走到同一部件读条；修好后两边该部件恢复 |
| 点火苗（带灭火器）/ 地面灭火器「Pick up」 | 两边同一人拾取；再点火焰两边一起扑灭（`Remote interaction` 无失败；F8「乘员交互 收到」递增） |
| 急救 / 入座 / 站台 / 弹链替换 / 手动绞盘 / 跳伞点 | 两边同一组员做同一动作 |
| 先「拾取灭火器」再「灭火」（快速连点） | 对端按序生效（`待重试` 短暂 >0 后归 0；无 `Remote interaction not resolved`） |

## 5. 机体与伤害（v1.1.2 / v1.1.6）

| 操作 | 期望 |
|---|---|
| 房主侧被打（防空炮/敌机/撞击） | 两边同一部位同样损伤；F8「机体 受伤 发出/应用」递增；**掉血速度≈单机（v1.3.3 起敌方火力只算房主那份，不再 2×）** |
| 客机自己的炸弹近爆自伤 / 自己投弹 | 发起客机自己的飞机也出现同样损伤（v1.1.2 回显）；只算一次（v1.3.3：客机只上传自己弹药的机体伤害） |
| 目标/敌机伤害 | 两边数值/摧毁一致；炮塔/炸弹/导弹每次攻击只算一次 |

## 6. 机库配置与组员（v1.1.0 / v1.1.1）

| 操作 | 期望 |
|---|---|
| 升级/装装备/涂装/资金/情报 / 轰炸机改名 | 两端一致（主菜单 New Game 初始化**不**广播） |
| 招人 / 训练第二技能 / 改训 / 改名 / 外观 | 对端出现**同一个人**（名字/技能/外观/装备一致）；F8「机库/组员 收到」递增；客机在加载时房主招人 → 等就绪后补上（`待处理` 归 0） |
| 房主 F8【强制同步】 | 任务中：油量/挂架/弹药（v1.3.0：当前弹链剩余 + 备用弹链数一致；换弹链后恢复完整每链容量、备用弹链正常递减）/引擎/故障/灭火器/起落架/舱门/高度/目标清单/站台锁定/燃油转移/导弹余量/返航 全部对齐；F8「周期对账 收到」也递增。机库（v1.2.6）：状态栏 `已发送全量同步（机库将重载）`，客机 `Airbase reload requested by host` 重载机库；主菜单：客机跟随回主菜单 |

## 7. 周期对账（v1.1.1）

| 操作 | 期望 |
|---|---|
| 进任务 30 秒 | 两边油量保持接近；F8「周期对账 收到」每 ~1 秒 +1；**发动机起火/熄灭两边在 ~1 秒内一致**（v1.3.1）；**舱内/电路起火（FireArea）位置、火势、蔓延/熄灭两边在 ~1 秒内一致且不双倍烧血**（v1.3.2）；**液压/氧气/电路的不可靠/故障/修复两边在 ~1 秒内一致**（v1.3.4） |
| 手动让油量不同（转移/燃烧） | 1 秒内被拉回房主值 |
| 停用/启用锁定、发射导弹后等 1~2 秒 | 与房主一致（对账不会翻回错误值） |

## 8. 断线重连（v1.1.4）

| 操作 | 期望 |
|---|---|
| 客机任务中断开 → 重连（房主仍在任务） | 客机重新对齐到任务状态（`Session received: phase=2`；已在任务则跳过或跟随），不卡死 |
| 客机在机库断开 → 房主进任务 → 客机重连 | 跟到任务（`MissionFollow`） |

## 9. 出问题时的取证

1. 两端 `BepInEx/LogOutput.log` 全文（保留时间戳/顺序；BepInEx 每 2 秒刷盘，异常退出可能丢最后几行）。
2. F8 面板截图（两端各一张）。
3. 复现步骤（谁点了什么、当时场景、大约时间）。
4. 若是卡死：记下窗口状态（黑屏/转圈/未响应）、什么场景、持续多久；进程还在的话不用急着杀，先看日志尾巴。
