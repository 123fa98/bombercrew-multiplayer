# 老审计（v0.9.1 · `docs/ACTION-AUDIT.md`）12 项缺口关闭对照

> `docs/ACTION-AUDIT.md` 是 v0.9.1 时期的动作审计，末尾列了 **7 项「部分可用」+ 5 类「不可用」**。
> 这份表逐项对到当前代码（v1.3.20），说明每一项在哪一版关掉、现在由哪条通道/哪个门禁守着。
> 逐版本细节见 `docs/release-notes/`；当前覆盖表见 `docs/SYNC-COVERAGE.md`。

| # | v0.9.1 审计结论 | 现在（v1.3.20） | 实现位置 / 验证 |
|---|---|---|---|
| 1 | 中止任务/返航：纯事件、无快照兜底 | **已同步 + 对账**（v1.0.9） | `KIND_ABORT(13)` 事件 + `KIND_OBJ(44)` 尾部 `aborted` 位随 2Hz 清单下发，`CombatSync.ApplyObjectives` 发现分歧调 `SetAbort`（日志 `Abort state reconciled to host: …`）；`ForceSync` 也带 abort |
| 2 | 站台锁定/解锁：不可用（仅点击重放） | **已同步**（v1.0.9） | 语义补丁 `Station.SetLockedInStation` → `KIND_STATION_LOCK(37)`；另入 1Hz `KIND_AIRCRAFT(38)` 的 `lockMask` 对账（`PeriodicSync.BuildStationLockMask/ApplyStationLockMask`），`ForceSync` 也带 |
| 3 | 键盘 3× 倍速：不可用（只挂 `ToggleFFwd`） | **已同步**（v1.0.9） | `MissionSpeedControls.Update` 轮询 + 语义补丁 → `KIND_SPEED(14)`；`ActionSync.OnSpeedControlsUpdate` 处理按钮/键盘两条路径 |
| 4 | 发射导弹：重放"调用"会被守卫拦住 | **已同步**（v1.0.9；v1.1.1 加对账） | `ActionSync.ReplayMissile`（直接复刻发射与 `m_fireMissileTimer`，绕开对端 `CanStart` 守卫）；1Hz `KIND_AIRCRAFT` 下发 `missileNum/missileIndex` 对账；`ForceSync` 也带 |
| 5 | 发动机灭火器：次数未同步 + 索引越界 | **已同步**（v1.0.6 / v1.0.9） | `KIND_EXTINGUISHER(10)` 重放 `SetEnabled(true)` 并调 `UseExtinguish()` 扣次数；`ForceSync` 带剩余数量与启用位；`EngineExtinguisher.SetEnabled` 有验证 |
| 6 | 燃油左右转移：不可用 | **已同步**（v1.0.9） | 语义补丁 `EngineerStationPanel.Update` 捕获 `m_transferLtoR/m_transferRtoL` → `KIND_FUEL_TRANSFER(36)`；对端 `OnEngineerPanelUpdate` 复刻面板方向 + `TickFuelTransfer` 按同一 rate 复刻消耗；`ForceSync` 带方向；1Hz 油量对账兜底 |
| 7 | 灭火/修理/急救等恢复类乘员交互：不可用 | **已同步**（v1.0.9） | `InteractionSync`（`KIND_INTERACT(35)`）：`ContextControl.DoInteraction` 捕获（组员索引 + 交互物路径 + 交互描述）→ 对端 `crew`/`item`/`GetInteractionOptionsPublic` 描述匹配后 `ca.QueueAction`；未就绪入队每帧重试 8s，超时告警 `Remote interaction not resolved: crew=… item=… action=…` |
| 8 | 投弹：重放侧"自动装满弹"导致多投/反向污染 | **已同步**（v1.0.9；v1.1.6 去双倍伤害） | `KIND_DROP_BOMBS(8)` 载荷带发送方当时的全部挂架状态（≤60）；对端先写挂架状态再 `DropBombs`（老的"0 挂架武装就全部武装"只留给旧版发送端）；`OrdnanceSync.MarkRemoteDrop` 标记远端炸弹不结算伤害 |
| 9 | 乘员装备：捕获/重放索引可能不一致 | **核对：一致，无需修改** | `CrewContainer.GetCrewman(i)` → `SaveData.GetCrewmanByIndex(i)` → `m_activeCrewmen[i]`，与捕获用的 `SaveData.GetActiveCrewmen()` 是同一列表同一顺序 |
| 10 | 站台面板按钮（无语义补丁的那些） | **已覆盖**（v1.0.9 起） | 有实际效果的面板按钮都有语义补丁：弹舱"全选炸弹"→逐挂架 `BombLoad.ToggleArm`、舱门选择条→`BombBayDoors.Open/Close`、导航方向/清除→`KIND_NAV_MARK/KIND_NAV_CLEAR`、炮手/无线电/工程师各按钮→各自方法；剩余纯本地表现（地图缩放/悬停）不需要同步 |
| 11 | 乘员交互菜单/泪滴点击：不可用 | **已同步**（v1.0.9） | 同 #7：点击最终都走 `ContextControl.DoInteraction`，由 `InteractionSync` 语义重放（不依赖对端 UI 面板/泪滴存在）；语义发出后丢弃对应的点击候选（`ClickCapture.SemanticSent`） |
| 12 | 动作菜单选项（`ActionMenu.DoAction`）：不可用 | **已同步**（v1.0.9） | 同上：`ActionMenu` 选项最终调用 `DoInteraction`，走语义通道；不依赖对端弹出同样的菜单层级 |

## 现在守这些缺口的东西

- `docs/SYNC-COVERAGE.md`：逐动作/通道覆盖表（当前 v1.3.20）。
- `python tools/verify-all.py`（16 步）：补丁目标（ActionAudit 182）、补丁类覆盖 85/85、参数注入（85 verified/0 bad）、
  异常安全（PATCH SAFETY CLEAN）、KIND 空间、跟随门禁、字段覆盖、文档一致、交付物/安装布局一致、传输层 84 断言。
- 实机对应步骤见 `docs/SMOKE-TEST.md` 第 3 段（基础操作）与第 5 段（任务清单 / 中止 / 返航）。
