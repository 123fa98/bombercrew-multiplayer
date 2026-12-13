# 开始任务后卡死 / 未响应 — 双端日志排查报告

> 分析对象：`D:/Downloads/LogOutput (2).log`（客户端，48 行）、`D:/Downloads/LogOutput (3).log`（主机，34 行）
> 分析基线：仓库 `52d522c`（v1.0.0），并回查日志实际运行版本 `ee45e05`（v0.9.1）与 `gamedlls/Assembly-CSharp.dll` 反编译源码
> 结论性质：**静态可验证结论**（源码 + 日志证据），尚未做实机复现验证；文末列出需要补充的日志
>
> **后续状态（v1.0.1）**：用户澄清「ESC 不可暂停」= *菜单弹出但游戏不冻结*，据此补查
> `GameFlow.LoadLevelBase:681` 的 `SetPaused(false)` 与 `PauseFix` 的误判，确认与卡死**同源**。
> 本报告第七节 P0 + 部分 P1 已在 **v1.0.1** 实施（编译 0 错误、静态校验 83/0），
> 修复清单见 `docs/release-notes/v1.0.1.md`；实机回归仍待用户完成。

---

## 一、结论摘要

**卡死不是崩溃，也不是网络断线，而是「会话快照把客机反复拉回机库并重进任务」造成的场景加载活锁 + 输入锁残留。**

具体触发点：主机点击「开始任务」进入 `Mission_Main` 后广播 `phase=2` 会话快照；客机 `SessionSync.Apply` 收到该快照后，在**同一帧内**依次调用 `LoadGame(slot)`（加载机库）和 `GoToMission(mission)`（加载任务）。两次 `DoLoadLevel` 背靠背启动，而游戏的 `LoadLevel` 协程用 `m_isLoadingLevel` 串行化、每次加载都要跑 `RepoolingScene` → `AsyncLoadGameConstants` → 两次 `GC.Collect()` → fade 等待。客机因此长时间停留在中转场景，无法稳定到 `Mission_Main`；加载期间 `MainActionButtonMonitor.AddListener(BlockButtons)` 吞掉全部输入，表现为窗口「未响应」。

随后主机 8 秒心跳超时判客机掉线（`Guest disconnected`），用户手动重连 → 主机把「新连接」当成需要补发全量快照 → 又一份 `phase=2` → 再次双加载 → **可重复的死循环**。

**⚠️ 两个必须注意的版本事实：**

1. 两份日志里的插件版本都是 **v0.9.1**（`Loading [Bomber Crew Co-op (Independent Views) 0.9.1]`），不是刚发布的 v1.0.0。
2. **升级到 v1.0.0 不会修复这个卡死**：v1.0.0 改动集中在多客户端 / 协议 v2 / ESC PauseFix / 新客机定向快照，**没有动会话跟随逻辑**。当前 `Sync/SessionSync.cs:155-170` 与 v0.9.1 `git show ee45e05:.../SessionSync.cs:137-152` 的 `PHASE_MISSION` 分支逐行相同（先 `ApplyAirbase` 再 `ApplyMission`）。

---

## 二、日志对齐的前提问题（先看这个）

用户要求「按时间线对齐两端日志」，但这两份文件**无法严格逐行对齐**，原因有三：

| 项 | 客户端 `(2).log` | 主机 `(3).log` | 判定 |
|---|---|---|---|
| BepInEx 头部时间戳 | `8/13/2026 10:02:59 PM` | `11/28/2026 8:49:55 PM` | **相差 3 个多月**，不是同一场对局 |
| 主机侧看到的客机 | — | `Guest connected from 10.187.120.2:53188` | 主机只见过 `.2` |
| 客户端连接的对端 | `10.187.120.1`（第 29、35 行）、`10.187.120.3`（第 42 行） | — | 客户端连的是 `.1` 和 `.3`，**与 `.2` 不配对** |
| 插件版本 | 0.9.1 | 0.9.1 | 一致 |
| 文件 mtime | 12/13 10:33 | 12/13 10:34 | 只是复制到 Downloads 的时间 |

客户端单文件内还包含 **3 次独立连接**（.1、.1、.3），并非一次连续会话。因此下文做的是**事件序列 / 阶段级对齐**（语义对齐），不是时间戳级对齐。要严格对齐必须补日志（见第九节）。

---

## 三、事件序列对齐表

| 阶段 | 主机 `(3).log` | 客户端 `(2).log` | 对齐判定与含义 |
|---|---|---|---|
| ① 引擎 / 插件加载 | 1–28 行 | 1–28 行 | 结构完全一致（BepInEx 5.4.23.2、Unity 5.6.5.2927702、补丁 64 个、3 条 `Patch check not found`）。**但头部时间不同，属不同次启动** |
| ② 建连 | 29 `Hosting on 0.0.0.0:27015`<br>30 `Guest connected from 10.187.120.2`<br>31 `Guest name: Administrator` | 29 / 35 `Connected to host 10.187.120.1`<br>42 `Connected to host 10.187.120.3` | 语义对齐但 IP 不配对；客户端 3 次连接说明对局中反复重连 |
| ③ 机库阶段 | 32 `Session published: phase=1 ... scene=Airbase` | 43 `Session received: phase=1 ... slot=1` | 语义对齐（不同会话）。注意客户端把 phase=1 放在第 43 行、晚于前面的 phase=2，进一步证明是多段会话拼接 |
| ④ **开始任务** | 33 `Session published: phase=2 ... scene=Mission_Main` | 30 / 36 / 47 `Session received: phase=2 ... slot=1`（**3 次**） | **主机只发布 1 次，客户端收到 3 次** → 快照被重复投递（重连 / `OnLevelWasLoaded` 强制广播） |
| ⑤ 客机跟随失败 | —（主机无对应输出） | 31 `ApplyAirbase failed: Object reference not set ...`<br>32 / 37 `ApplyMission failed: Object reference not set ...` | **仅客机侧**，且被 `catch` 成 Warning，无 Stack trace |
| ⑥ 场景追赶失败 | — | 33、34、38、39、40、44、45、46 **共 8 条** `Mission mismatch: host is in 'X', you are in 'Y'` | **仅客机侧**。客户端场景序列：`AsyncLoadGameConstants` → `Memorial` → `RepoolingScene` → `Airbase` → `Memorial` → `RepoolingScene` → `Airbase`，全部是**加载中转场景**，从未出现 `Mission_Main` |
| ⑦ 中转场景被当权威广播 | 33 之后无更多输出 | 46 `Mission mismatch: host is in 'RepoolingScene', you are in 'Airbase'` | 主机状态包（10 Hz）把中转场景名也发了出去 |
| ⑧ 断线 | 34 `Guest disconnected` | 41 `Disconnected from host` | 语义对齐。主机 8 秒心跳超时触发，不是 socket 错误 |
| ⑨ 冻结点 | **34 行之后无任何日志** | 48 `Remote target not found: .../PilotStationPanel(Clone)|0/.../LockCrewButton|3/Button(Toggle)|0` 后**无任何日志** | 两端日志都在「开始任务」后戛然而止 |

**卡死发生的具体阶段**：④ 之后、⑥ 未能收敛之前 —— 即「主机发布 `phase=2` 快照 → 客机 `SessionSync.Apply` 执行跟随」这一段。日志在 ⑨ 处停止输出，符合进程主线程被冻结（连 Warning 都打不出来）。

---

## 四、关键报错 / 异常模式逐条

| 模式 | 次数 | 位置 | 性质 |
|---|---|---|---|
| `ApplyAirbase failed: Object reference not set to an instance of an object` | 2 | (2):31、37 | 客机在场景切换中调用 `Singleton<GameFlow>.Instance.LoadGame(slot)`，依赖对象尚未就绪；被 `catch` 吞掉，导致「存档写了但场景没切」的半状态 |
| `ApplyMission failed: Object reference not set to an instance of an object` | 2 | (2):32、37 | 同上，`FindMission` / `GoToMission` 在加载中拿到 null |
| `Mission mismatch: host is in 'X', you are in 'Y'` | 8 | (2):33/34/38/39/40/44/45/46 | **纯相位差警告，不是异常**。`StateSync.Apply` 在场景名不等时直接 `return`（v0.9.1 `StateSync.cs:313`），客机在加载期间收不到任何姿态校准 |
| `Remote target not found: .../PilotStationPanel(Clone)/.../LockCrewButton/Button(Toggle)` | 1 | (2):48 | 任务开始瞬间的「锁定乘员」点击被捕获并广播给客机，客机面板还没实例化 → 路径解析失败。**说明动作捕获缺少「加载中」门控** |
| `Patch check: StationNavigator.SetCustomNavigationPoint / MissionTarget.DamageGetPassthrough / FighterPlane.Damage not found!` | 3 | 两端 :19–24 | **自检假警报**：`VerifyPatch` 未传参数类型，`AccessTools.Method` 用空参数查重载方法失败。对应补丁类实际存在（`CombatSync.cs:889/898/907`、`ActionSync.cs:815`），且 `Harmony patched 64 game methods`。危害是掩盖真实补丁缺失，非卡死主因 |
| `Guest disconnected` | 1 | (3):34 | 主机 `NetHost.TimeoutMs = 8000`，`_lastRecvTick` 只在收到数据时刷新 → 客机冻结 ≥8 s |
| **全程零 `Exception` / 零 Stack trace / 零 Unity Console Error** | — | 两份日志 | **决定性特征**：不是崩溃，是活锁 / 输入锁残留 / 主线程冻结 |

---

## 五、根因链条（源码级）

### 5.1 去重注释没有对应实现

`SessionSync.Apply`（v0.9.1 `:134`、v1.0.0 `:152`）写着：

```csharp
// Guard: only apply once per distinct state, to avoid reload loops.
```

但**函数体内没有任何去重**。每一份 `MSG_SESSION` 都会完整跑一次 `SessionFollow.Run(...)`。这个注释承诺的保护根本不存在。

### 5.2 PHASE_MISSION 无条件触发两次场景加载

`SessionSync.Apply` 的分支（v1.0.0 `SessionSync.cs:165-168`）：

```csharp
case PHASE_MISSION:
    ApplyAirbase(mode, slot, prefix, saveJson);   // -> LoadGame(slot)  加载机库
    ApplyMission(mode, missionRef);               // -> GoToMission(...) 加载任务
    break;
```

两个守卫都会失效：

- `ApplyAirbase` 的 `if (IsInAirbaseScene() && ModeMatches(mode)) return;` —— `IsInAirbaseScene()` 判断 `scene.Contains("Airbase")||Contains("Hangar")`，在 **`Mission_Main` 里返回 false**。所以**已经正常在任务中的客机，收到快照仍会被 `LoadGame(slot)` 拉回机库**。
- 紧接着 `ApplyMission` 的 `if (IsInMissionScene()) return;` —— 此刻刚执行过 `LoadGame`，场景不在 `Mission`，返回 false → 再 `GoToMission`。

结果：任何一份 `phase=2` 快照，都让客机做一次「任务 → 机库 → 任务」的完整往返。

### 5.3 游戏的加载协程把这次往返放大成冻结

`GameFlow.DoLoadLevel` → `StartCoroutine(LoadLevel(...))`，反编译 `GameFlow.cs`：

```csharp
691  private IEnumerator LoadLevel(string levelName, Action function, float preDelay)
693      while (m_isLoadingLevel) { yield return null; }   // 串行化：第二次加载必须排队
697      m_isLoadingLevel = true;
698      RegisterIsLoading();
711      MainActionButtonMonitor.Instance.AddListener(BlockButtons);  // BlockButtons 恒返回 true = 吞掉全部输入
713      while (!m_loadingTransform.IsFullyFaded()) { yield return null; }
718      yield return Resources.UnloadUnusedAssets();
720      GC.Collect();
723      yield return StartCoroutine(DoRepooling());       // -> RepoolingScene
727      yield return StartCoroutine(LoadLevelBase(...));  // -> AsyncLoadGameConstants / GC / 0.5s
730      function?.Invoke();
733      RemoveListener(BlockButtons, ...);
735      m_isLoadingLevel = false;
```

- 两次 `DoLoadLevel` 在同一帧启动 → 协程 B 卡在 `while (m_isLoadingLevel)` 等待协程 A；A 跑完整条链（含 `RepoolingScene`、`AsyncLoadGameConstants`、两次 `GC.Collect`、fade、0.25/0.5 s 等待）后 B 才开始。
- 这正好解释日志 ⑥ 的客机场景序列：`AsyncLoadGameConstants`、`Memorial`、`RepoolingScene`、`Airbase`。
- 加载期间 `BlockButtons` 监听器在链上，ESC / 所有输入被吞 → 用户看到「未响应」；这也正是 v0.9.1 旧 `HandlePauseKey` 注释里描述的「监听器残留吃掉 ESC」。
- `m_isLoadingLevel = false` 在 **735 行、位于 `function?.Invoke()` 之后**。若回调（如 `AirbaseNavigation.Instance.GoToNormal()`）因场景未就绪抛 NRE，标志永不复位 → 所有排队的 `LoadLevel` 协程永久 `yield return null` → **协程调度活锁**。

### 5.4 快照被重复投递，把单次卡死变成循环

主机侧 v0.9.1 有三条独立发布路径：

1. `CoopPlugin.cs:268-272`：客机（重）连接时 `_wasHostConnected == false` → 强制 `_lastSessionScene = "\x00force\x00"` → 立即 `PollAndPublishSession()`。
2. `CoopPlugin.cs:757-772` `OnLevelWasLoaded`：每次场景加载完成都强制 `_lastSessionScene = "\x00force\x00"` 再发布。
3. `CoopPlugin.cs:284-289`：每 0.5 s 轮询，场景 / phase / mode / slot 任一变化即发布。

客机 `NetGuest` **没有自动重连**（`_running = false; // allow a clean reconnect via Connect()`），所以日志里 3 次 `Connected to host` 是人工重连。但每次人工重连都走路径 1 补发一份 `phase=2` → 回到 5.2。**用户「卡死 → 重连 → 又卡死」的体验因此可无限重复**，与 (2):29/35/42 三次连接、(2):30/36/43/47 四次 `Session received` 吻合。

主机 8 s 心跳超时（客机冻结期间连独立收线程都没能回 `PONG`）→ (3):34 `Guest disconnected` → 用户重连 → 循环闭合。

### 5.5 两个放大器

- **状态包无 transient 过滤**：`StateSync.Build()`（v1.0.0 `StateSync.cs:86-88`）无条件 `w.Str(SceneManager.GetActiveScene().name)`，`SessionSync.IsTransientScene` 只用于会话发布，没用在 10 Hz 状态包。所以主机自己处于 `RepoolingScene` 时把中转场景名广播出去 → (2):46。而 `StateSync.Apply` 在场景不一致时直接 `return`，客机在整段加载期**完全收不到姿态校准**。
- **加载中仍捕获 / 重放动作**：(2):48 `Remote target not found` 就是任务开始瞬间的按钮点击被广播，客机面板尚未实例化。`ClickRouter` / `CommandSync` / `CombatSync.SendObjectives` / `ActionSync.ReplayPending` 都没有「正在加载」门控。

---

## 六、可验证的结论

| # | 结论 | 验证方法 |
|---|---|---|
| 1 | 卡死发生在**客机侧**，主机未崩溃 | 主机日志以 `Guest disconnected` 结束、无任何异常；客机有 8 条 mismatch + 4 条 NRE 且日志在 48 行终止。下次两端同时跑，看哪一端窗口先「未响应」，以及主机 F8 是否仍可操作 |
| 2 | 触发条件是**收到 `phase=2` 会话快照**，不是「开始任务」本身 | 客机断线后在主机仍在任务中时重连、不做任何操作；若立刻重现加载链 / 卡死即证实 |
| 3 | 是**活锁 / 输入锁残留**，不是进程崩溃 | 两份日志全程零 Exception / 零 Stack trace；`Guest disconnected` 由 8 s 心跳超时触发。补 `Player.log` 可看协程异常 |
| 4 | **v1.0.0 未修复此根因** | `diff` 当前 `Sync/SessionSync.cs:155-170` 与 `git show ee45e05:BomberCrewDualMouse/Sync/SessionSync.cs:137-152`，`PHASE_MISSION` 分支逐行相同 |
| 5 | 三条 `Patch check not found` 是**自检假警报**，与卡死无关 | 给 `VerifyPatch` 传精确参数类型后警告应消失；`Harmony patched 64 game methods` 证明补丁已装 |
| 6 | 两份日志**不属于同一场对局** | 头部时间 8/13 vs 11/28；主机只见 `.2` 接入，客户端却连 `.1`/`.3` |

---

## 七、修复建议（按优先级）

### P0 — 直接消除卡死

1. **实现注释里承诺的去重**（`Sync/SessionSync.cs` `Apply`）：缓存上次应用的 `(phase, mode, slot, missionRef)` 四元组；完全相同则 `return`。这是最小、最安全的改动。
2. **去掉 `PHASE_MISSION` 的强制前置 `ApplyAirbase`**。建议改成：

   ```csharp
   case PHASE_MISSION:
       if (IsInMissionScene() || IsLoading()) break;   // 已在任务 / 正在加载：什么都不做
       if (!IsInAirbaseScene())
           ApplyAirbase(mode, slot, prefix, saveJson);  // 仅当完全不在流程里才补存档
       ApplyMission(mode, missionRef);                 // 只做一次加载
       break;
   ```

   关键：客机**已经在 `Mission_Main` 时绝不 `LoadGame`**。`IsLoading()` 可用反射读 `GameFlow.m_isLoadingLevel`，或包装 `RegisterIsLoading` 计数。
3. **给 `ApplyMission` 加「加载中」保护**，避免 `GoToMission` 被重复调用；`SessionFollow.Run` 内加一个 `_followInProgress` 标志防重入。
4. **减少快照投递**：
   - 新连接补发快照前，先判断客机是否已在同一场景（可用一条轻量 `MSG_PING` 带场景名做握手，而不是直接推全量 `saveJson`）。
   - `OnLevelWasLoaded` 的强制广播加 debounce / 只在 phase 真正变化时发。
   - 会话快照里的 `saveJson`（完整存档）只在 phase 从 `menu` → `airbase/mission` 时携带，任务中重连只发 `phase + missionRef`。

### P1 — 消除放大与噪声

5. `StateSync.Build()` 复用 `SessionSync.IsTransientScene`：中转场景要么不发状态包，要么把 `scene` 字段写成上一稳定场景名；`StateSync.Apply` 在场景不一致时可缓存一份待场景稳定后应用，而不是直接丢弃。
6. **加载期间冻结同步**：`CommandSync` / `ClickRouter` / `CombatSync.SendObjectives()` / `ActionSync.ReplayPending()` 在 `GameFlow` 处于 loading 时跳过捕获与重放（可修掉 (2):48 的 `Remote target not found` 与同类路径解析失败）。
7. **心跳与重连**：客机侧在主线程卡顿期间仍应能回 `PONG`（把 PONG 应答移到收线程，或延长 `TimeoutMs` 到 20 s 并区分「进程冻结」与「网络丢包」）。

### P2 — 日志与自检质量

8. `VerifyPatch` 三处补精确参数类型（`StationNavigator.SetCustomNavigationPoint`、`MissionTarget.DamageGetPassthrough`、`FighterPlane.Damage`），消除假警报，避免掩盖真实补丁缺失。
9. 关键日志增强（下一版排障直接用）：
   - `SessionSync.Apply`：打印 `localScene / hostPhase / 去重键 / applied|skipped`；
   - `SessionSync.BuildFromScene` / `PublishFromScene`：打印触发原因（`new-join` / `scene-change` / `OnLevelWasLoaded` / `poll`）；
   - `StateSync.Build`：打印是否 transient；
   - `NetHost` 超时：打印最后收到的包类型与距今毫秒数；
   - `LoadGame` / `GoToMission` 的 `SessionFollow` 包裹：打印调用前后 `m_isLoadingLevel`。

---

## 八、修复后的验收用例

1. 主机在任务中，客机断线重连 → 客机**保留在 `Mission_Main`**，不出现 `LoadGame` / 机库画面，两端日志无 `ApplyAirbase failed`。
2. 主机在任务中，第 3、4 位玩家中途加入 → 只有新人收到定向快照，已在飞行的客机场景不变（v1.0.0 已实现定向发送，需确认它不带 `LoadGame`）。
3. 连续按 5 次「开始任务」后触发的场景变化，客机 `Mission mismatch` 计数 ≤ 1 且 2 s 内收敛到 0。
4. 加载过程中按 ESC / 点面板 → 无 `BlockButtons` 残留，加载结束后输入立即恢复。
5. 启动日志 `Patch check` 假警报归零，`Harmony patched 64 game methods` 不变。

---

## 九、需要补充的日志 / 信息

1. **同一场对局、同一系统时钟**下，主机与每一位客机各自的完整 `LogOutput.log`（从启动到卡死后至少 30 秒），并注明每个文件对应哪台机器 / 哪个 IP / 哪个角色。当前两份日志时间与 IP 都不配对，无法严格时间线对齐。
2. **Unity 原生日志**：`%USERPROFILE%\AppData\LocalLow\Runner Duck\BomberCrew\Player.log`（或 `output_log.txt`）。BepInEx `LogOutput.log` **不含 Unity 协程内部异常与 Stack trace**，而本报告的 5.3 关键推论（`function?.Invoke()` 抛异常导致 `m_isLoadingLevel` 不复位）需要它来证实/证伪。
3. 卡死瞬间**哪一端**（主机 / 客机 / 两者）窗口显示「未响应」；另一端此时能否打开 F8、能否继续操作。
4. 卡死前最后的操作序列：谁点了「开始任务」、F8 里点了什么、是否有客机中途加入或重连、重连间隔大致多久。
5. **v1.0.0 两端日志**（当前全是 v0.9.1，协议与会话逻辑不同），并确认所有机器版本号一致（F8 面板 / 启动日志）。
6. 若可复现：任务管理器中卡死进程的 CPU 占用、内存、线程数 — 用于区分「死循环占满 CPU」与「协程等待活锁（CPU 接近 0）」。
7. 主机 F8 面板的 `N/4 人在线`、成员列表，以及卡死前后 `Session published` 的触发原因。
8. 客机的存档文件时间戳（`BC_SaveSlotV2_1.dat`）：若每次重连都被 `FileSystem.WriteAllText` 覆写，可直接佐证快照被重复应用。

---

## 十、排查与修复的落地情况

报告初版只做诊断，未改逻辑。用户补充「两端版本一致、卡死在客户端、ESC 是**菜单弹出但游戏不冻结**」后，
补查得到 §5.6（见下），并在 **v1.0.1** 实施了第七节的 P0 与部分 P1：

- P0-1 `SessionSync.Apply` 去重 ✔
- P0-2 `PHASE_MISSION` 不再强制 `LoadGame`、加 `IsLoading()` 保护 ✔
- P0-4 去掉 `OnLevelWasLoaded` 的强制广播 ✔
- P1-5 `StateSync.Build` 中转场景过滤 ✔
- P1-6 `CommandSync.BeginClickCapture` 加载期间跳过 ✔
- P2-8 / P2-9 修 3 条 VerifyPatch 假警报、F8 新增三个诊断计数 ✔
- 暂停守护（§5.6 新增根因）✔

未实施：快照按 phase 拆分 `saveJson`、心跳超时延长、协程异常兜底（需 `Player.log` 佐证）。
实机回归（第八节 5 条用例）仍待用户完成。

### 5.6 补查：「菜单弹出但游戏不冻结」与卡死同源

- `GameFlow.SetPaused(bool)`（`GameFlow.cs:168-189`）：`true` → `Time.timeScale = 0`；
  `false` → `Time.timeScale = 1`，并调用 `MissionSpeedControls.SetToCurrent()`。
- `InMissionPauseMenu.OnEnable:110` 调 `SetPaused(true)`，`OnDisable:117` 调 `SetPaused(false)`。
  菜单能弹出说明 `OnEnable` 执行过 —— 所以暂停**曾经生效**，之后被覆盖了。
- **`GameFlow.LoadLevelBase:681` 在每次场景加载末尾无条件 `SetPaused(false)`**，
  而该协程用 `WaitForSecondsRealtime`（`GameFlow.cs:673`）推进，**不受 `timeScale=0` 影响**。
  于是：玩家按 ESC → 菜单显示 + `timeScale=0` → 后台加载协程照常跑完 →
  `SetPaused(false)` 把 `timeScale` 拉回 1 → 菜单没被 dismiss，仍留在屏幕上 →
  用户看到「按 ESC 保持界面，但不会暂停游戏的运行」。
- **v1.0.0 的 `PauseFix` 主动放弃了这个场景**：`ForcePause()` 首行
  `if (IsPaused() || IsPauseMenuShown()) return;`、`VerifyPause()` 同样把菜单可见
  当成成功并打印 `ESC pause confirmed (GameFlow.IsPaused=False)`。
  即「菜单在但没暂停」被判定为已处理，不会补 `SetPaused(true)`。
- 因此两个症状是同一条根因链的两面：**会话快照 → 双加载协程 → 加载期输入被吞
  （卡死观感） + 加载末尾 `SetPaused(false)`（暂停失效）**。修掉双加载后两者同时消失，
  v1.0.1 另加每帧暂停守护作为兜底。
