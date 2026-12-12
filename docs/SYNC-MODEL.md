# 同步模型（v0.9.1）

两个游戏实例各跑一份完整模拟，没有任何一方拥有"服务器权威"的物理世界。
所以同步不是"传世界"，而是**把每类状态映射到它最合适的通道**。这份文档把
游戏里所有会漂移的机制列全，并规定每个机制的权威方、频率、失败时的行为。

## 判定规则（新增机制时按这个选通道）

| 判据 | 通道类型 |
|---|---|
| 事件型：按下即发生，不需要中间状态 | **事件通道**，一次一发，幂等重放 |
| 连续型：每帧都在变（位姿、瞄准角） | **采样通道**，固定 Hz 覆盖写 |
| 单调型：只增不减（伤害、摧毁、任务完成） | **事件 + 权威快照兜底**，快照只"往下拉"，绝不回血 |
| 离散状态机：几档离散值（弹仓未装/已装/已投） | **轮询 diff**，变了才发 |
| 有世界副作用的技能（喷火支援会生成飞机） | 事件通道负责**触发器**，状态通道负责**计时器**，副作用只执行一次 |

四条硬规则，所有模块都遵守：

1. **一次操作只发一次**：点击捕获先记候选，若处理函数内部调用了已挂补丁的语义方法，
   就只发语义指令，点击候选作废（`CommandSync.ClickCapture`）。
2. **重放不得回声**：任何 Apply 期间置 `Applying` / `_suppress` / `_applying`，
   所有 Capture 入口先检查它。
3. **权威单向**：需要"唯一真相"的状态（机体受伤、目标血量、技能计时对账）只由房主下发，
   另一侧只读。非权威侧禁止拿本地值反推。
4. **失败开放（fail-open）**：权威数据断流时自动退回本地结算，绝不把玩家冻成无敌。

## 全机制对照表

| 机制 | 通道 | 方向 | 频率 | 权威 | 断流行为 |
|---|---|---|---|---|---|
| 飞机位姿/速度/角速度 | `MSG_STATE` v5 | 房主→客机 | 10 Hz | 房主 | 客机 4 s 后停止拖拽，本地飞 |
| 起飞/降落/离地判定 | `KIND_TAKEOFF` 等 | 双向事件 | 事件 | 各自 | — |
| 站台按钮、点击 | `KIND_CLICK` / 语义 KIND 2–33 | 双向事件 | 事件 | 发起方 | 未就绪时排队重放 |
| 目标（工厂/船/水坝）伤害 | `KIND_DAMAGE` 40 | 双向 | 10 Hz 打包 | 双方都算 | 房主快照兜底 |
| 目标血量/摧毁/锁定 | `KIND_WORLD` 41 | 房主→客机 | 4 Hz | 房主 | 客机保持现值 |
| 雷达锁定（含战斗机/航点/拍照点） | `KIND_TAG` 42 | 双向事件 | 事件 | 发起方 | 丢失则等快照 |
| 航点（含降落链） | `KIND_NAV` 43 | 双向事件 | 事件 | 发起方 | 各自飞，姿态仍同步 |
| 任务清单 | `KIND_OBJ` 44 | 房主→客机 | 2 Hz | 房主 | 保持现值 |
| 机体受伤（机身/发动机/油/液压/电/起落架/机组） | `KIND_HULL` 45 | 房主→客机 | 10 Hz 打包 | 房主 | 客机 3 s 后恢复本地结算 |
| 弹仓 | `KIND_BOMB` 46 | 双向 | 10 Hz diff | 先投者 | 保持现值 |
| 炮塔朝向/开火 | `KIND_GUN` 47 | 双向 | 10 Hz | 有人坐的炮位 | 保持现值 |
| **支援技能计时（本版新增）** | `KIND_ABILITY` 48 | 双向 + 房主对账 | 事件 + 2 Hz | 发起方拥有该技能 | 房主对账覆盖 |
| 暂停 / 时间倍速 | 不跨网 | 本地 | — | 本地 | — |

## 支援技能为什么以前不同步

游戏里 **18 个**支援技能其实是同一个对象：`SkillRefreshTimer.SkillTimer`
（`m_inUseTimer` 剩余持续时间、`m_rechargingTimer` 冷却、`m_isActive`/`m_isDone`）。

| 归属 | 槽位 |
|---|---|
| `BomberState` | 桶滚 corkcrew、紧急俯冲 emergencyDive、规避高炮 evadeFlak |
| `StationGunner` | focus、defensiveFire、testFire、reload、incendiary、AP、HE、missile |
| `StationRadioOperator` | autoTag、getIntel、spitfire |
| `StationFlightEngineer` | leanBoost、richBoost |
| `StationBombAimer` | takePhoto |

旧版只重放了"调用"（`KIND_GUNNER_FOCUS` 等），可这些调用全都在守卫后面：

```csharp
if (m_focusTimer.CanStart() && ...)              // 对方可能还在冷却
Crewman crewman = GetCurrentCrewman().GetCrewman();   // 对方那个座位可能是空的
if (IsUnlocked(skill, crewman)) ...                   // 生涯/等级可能不同
```

于是发起方拿到一个真的在跑的 buff，对端什么都没发生：没有冷却扫条、没有"已激活"高亮，
更关键的是——**增益本身是直接读计时器算的**（炮手瞄准读 `m_focusTimer.IsActive()`、
工程师增压读 `m_leanBoostTimer`、弹药类型读 `m_incendiaryTimer`），
所以两边的命中率、推力、弹种全都不一样。

## 本版做法

不再同步"按了什么"，改为**同步计时器本身**：

- **身份** = `(owner, slot)`。owner 0 是 `BomberState`，1..n 是机体根下按相对路径排序的站台；
  slot 是该 owner 的 `SkillTimer` 字段按名字排序后的序号。两边跑同一份构建，
  映射自然一致，不写死表（换版本不会烂）。
- **`OP_START`**：计时器开始，带 `useTime` / `rechargeTime`，对端直接 `Start()`，
  完全绕过 `CanStart` / 座舱 / 解锁三种守卫。
- **`OP_CANCEL`**：`FinishEarly()`（断电中断、提前收招）。
- **`OP_STATE`**：房主 2 Hz 下发剩余秒数，客机只在差值 > 0.5 s 时才写，避免每包重写。
- **归属**：谁发起谁拥有收尾权（`_ownedBySelf`），避免双方互相取消。
- **双保险捕获**：既挂 `SkillTimer.Start` / `FinishEarly` 补丁（精确），
  也做状态跃迁检测（Mono 可能把 4 行赋值的小方法内联掉，补丁就永不触发）。
  后者按 `inactive → active` 跳变补发 `OP_START`，幂等。
- **副作用单独处理**：计时器造不出飞机。"请求喷火支援"会 `Instantiate` 三架友军，
  所以这类槽位在收到 `OP_START` 时补跑 `DoSpitfiresNoTimer()`（同样绕过守卫）；
  若对端已经把重放的指令执行成功了，用一个 1.5 s 标记避免生成两批。

## 修改范围

| 文件 | 改动 |
|---|---|
| `Sync/AbilitySync.cs` | 新增。`KIND_ABILITY`（48）、槽位注册表、`OP_START/OP_CANCEL/OP_STATE`、两个 Harmony 补丁、跃迁检测 |
| `Sync/CommandSync.cs` | 路由新增 `AbilitySync.IsKind` |
| `CoopPlugin.cs` | 版本 0.9.1、`AbilitySync.Tick`、启动自检新增两个计时器补丁、F8 新增"技能"计数行 |

## 验证方式

1. **日志**：启动应出现
   ```
   Harmony patched NN game methods.
   Hull damage hooks installed on 9 bomber part types.
   ```
   且**没有** `Patch check: SkillRefreshTimer.SkillTimer.Start has NO patch`
   （如果有，说明补丁被内联，但跃迁检测仍会兜住，功能不受影响）。
2. **单侧观察**：A 按"集中火力"（Focus）。
   - A：炮塔进入精准模式，面板按钮开始扫条。
   - B：**同一门炮**同样进入精准模式；F8「技能 激活 收到」+1。
3. **冷却一致性**：等 buff 结束，两边冷却扫条应同步推进；
   若强制改时间（暂停 5 秒后继续）差异应 < 0.5 s（由 2 Hz 对账拉平）。
4. **副作用唯一性**：A 请求喷火支援 → B 屏幕上出现 **3 架**友军喷火（不是 6 架），
   且 B 的无线电"喷火支援"按钮同时进入冷却。
5. **断流**：断开连接后本地技能照常可用（不依赖对端）。

## 已知取舍

- 技能"能否按下"由各自生涯/解锁决定，本版不同步解锁状态：对端可能显示"未解锁"但仍能收到
  计时器（表现为按钮不可点但冷却条在走）。这是刻意的——宁可状态一致，不改玩家存档。
- `takePhoto` 依赖本机投弹手在场，未做强制补跑（拍照是纯本地奖励，不制造世界对象）。
- 修理/灭火等"恢复"类动作不同步，只同步"受伤"（与 v0.9.0 机体通道一致）。
