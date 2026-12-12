# 全动作逐项核查报告（v0.9.1）

> 检查对象：当前工作区 `BomberCrewDualMouse/`（Mod 源码 + 已编译 DLL）与 `decompiled/`（游戏反编译源码）、
> `gamedlls/`（游戏真实程序集）。
> 检查目标：每个动作能否**触发 → 执行 → 完成**；配置、参数、触发条件、依赖资源是否缺失、引用失效或逻辑错误。
> 判定口径：**可用** = 触发钩子、目标方法签名、参数/载荷、回声抑制、依赖字段/资源全部静态验证通过；
> **部分可用** = 主流程通，但存在明确的边界条件或状态不一致；**不可用** = 没有覆盖或重放链条断裂。
> 静态验证不能替代实机联机，最后一节给出逐项实机验证方式。

## 一、核查方法与覆盖清单（确保无遗漏）

| 项目 | 数量 | 核查方式 |
|---|---|---|
| Harmony 补丁目标 | 53 | `tools/ActionAudit` 用 Mono.Cecil 读 5 个游戏 DLL，逐个核对类型、方法、重载签名、Prefix 参数名/类型 |
| 反射字段引用 | 18 | 同上，逐个核对 `AccessTools.Field` 的字段存在与类型 |
| 运行时自检 `VerifyPatch` | 10 | 同上，核对 `AccessTools.Method` 精确签名 |
| 语义动作指令字 | 27（KIND 2–14、20–33） | 逐个核对 Capture 发、Apply 收、写入/读出字段数与类型 |
| 机库配置指令字 | 5（KIND 15–19） | 同上 |
| 后台状态通道 | 11（STATE / 40–48 / SESSION） | 路由、方向、频率、权威方、断流行为 |
| 会话流钩子 | 5 | `SessionHooks.cs` 客机拦截 |
| UI 按钮绑定 | 36 | 从 7 个 `*StationPanel.cs` 提取全部 `OnClick/OnSelectIndex`，逐个追到游戏方法再对回 Mod 钩子 |
| 反射安装的钩子 | 9 机体部件 + 2 技能计时器 | 核对每个类型确实声明 `DamageGetPassthrough(float, DamageSource)` / `Start(float,float)`、`FinishEarly()` |
| 依赖资源 | 全部单例、目录、预制件 | 编译期引用 + 反编译源码核对；Mod 不直接加载任何外部资源文件 |

自动化结论（可复现）：
```
dotnet build BomberCrewDualMouse/BomberCrewDualMouse.csproj -c Release -p:InstallOnBuild=false
  → 已成功生成，0 错误（4 个无害未用字段警告）
dotnet tools/ActionAudit/bin/Release/net8.0/ActionAudit.dll <项目根>
  → Loaded 5 assemblies, 5018 types.
  → 81 verified, 0 warnings, 0 failures
```
指令字表无重复、无空洞冲突：1=点击、2–14/20–33=语义动作、15–19=机库配置、
40–44=战斗/任务、45–47=机体/弹仓/炮塔、48=技能计时；34–39 保留。
27 个语义动作全部具备 Capture 与 Apply，`Capture*` 写入与 `Apply` 读出的字段数/类型/顺序**逐一对称**。

---

## 二、驾驶台（PilotStationPanel，10 个按钮 + 键盘）

| 动作 | 触发 / 指令 | 判定 | 具体问题原因 | 修复建议 |
|---|---|---|---|---|
| 设定目标高度 | `BomberState.SetAltitudeTarget` → `KIND_ALTITUDE(2)` | 可用 | 无 | — |
| 放下起落架 | `LandingGear.Lower` → `KIND_GEAR(3)` | 可用 | 无 | — |
| 收起起落架 | `LandingGear.Raise` → `KIND_GEAR(3)` | 可用 | 重放侧额外检查 `!IsOnGround() && !IsPreTakeOff()`，客机未离地时会忽略；但 `MSG_STATE` v5 每 100 ms 用 `gearState` 兜底（`StateSync.ApplyControlState`），随后自动补齐 | 保持现状；如需即时，可在 `KIND_GEAR` 重放失败时排队等姿态包 |
| 起飞 | `BomberState.TakeOff` → `KIND_TAKEOFF(7)` | 可用 | 无；另有 `StateSync.ApplyFlightState` 在客机落后一个阶段时补跑本地起飞 | — |
| 桶滚规避 | `BomberState.DoCorkscrew` → `KIND_CORKSCREW(30)` | 可用 | 计时器由 `KIND_ABILITY` 同步，绕过 `CanStart` 守卫 | — |
| 紧急俯冲 | `BomberState.EmergencyDive` → `KIND_EMERGENCY_DIVE(31)` | 可用 | 同上；`superEmergencyDive` 布尔随包发送 | — |
| 规避高炮 | `BomberState.DoEvadeFlak` → `KIND_FLAK_EVADE(32)` | 可用 | 同上；`duration`/`rechargeTime` 两个 float 对称 | — |
| 紧急降落 开/关 | `EmergencyLand`/`CancelEmergencyLand` → `KIND_EMERGENCY_LAND(12)` | 可用 | `MSG_STATE` 还会用 `emergencyLand` 位兜底 | — |
| 跳伞命令 开/关 | `SetBailOutOrderActive` → `KIND_BAILOUT(6)` | 可用 | 同上（状态包含 `bailOutOrder`） | — |
| 中止任务/返航 | `MissionCoordinator.SetAbort` → `KIND_ABORT(13)` | 部分可用 | 纯事件通道，丢包后没有权威快照拉回（`KIND_OBJ` 只同步清单，不含 abort） | 建议把 `IsOutwardJourney()` 并入 `MSG_STATE` 或 `KIND_OBJ` 做 2 Hz 对账 |
| 站台锁定/解锁 `ToggleLock` | 仅 `tk2dUIItem.Release` → `KIND_CLICK` | **不可用** | 调用 `Station.SetLockedInStation(bool)`，Mod 无语义补丁；面板是按需创建的单例 `ContextControl.m_currentUIPanel`，对端通常没开同一面板 → `ItemPath.Resolve` 失败；该布尔也不在 `MSG_STATE` 里 | 新增语义补丁 `Station.SetLockedInStation`，载荷 `(站台索引, bool)`；或把它并入 `MSG_STATE` 的站台位 |
| 3× 时间倍速（按钮） | `MissionSpeedControls.ToggleFFwd` → `KIND_SPEED(14)` | 可用 | Prefix 读私有 `m_targetSpeed` 反推目标值，字段已验证存在 | — |
| 3× 时间倍速（键盘 Button 22） | `MissionSpeedControls.Update` 直接 `SetSpeed(num)` | **不可用** | 只挂了 `ToggleFFwd`，键盘路径不经过它 | 在 `SetSpeed` 上加补丁，且仅当 `!ActionSync.Applying && 非 Update 内部调用` 时捕获；注意 `Update` 里 `SetSpeed` 被频繁调用，必须过滤（建议改为直接对 `GetButtonDown(22)` 做输入层补丁） |
| 慢动作（Button 36） | 本地 | 设计如此 | 注释明确 "slowdown stays local"，且会影响 `Time.timeScale` | 不修；若需同步，须同时同步 `m_slowdownAmountRemaining` |
| ESC 暂停 | `CoopPlugin.HandlePauseKey` | 可用 | 依赖 `ContextControl.m_inputLockedCounter`（已验证）、`GameFlow.IsPaused`、`UIPopupManager.IsCurrentlyShowingPopup`、`GetPauseMenuPrefab`、`TryPause`，均为真实 API；0.25 s 后清锁+兜底弹窗 | — |

## 三、领航台（NavigatorStationPanel，5 个绑定 + 1 个键盘）

| 动作 | 触发 / 指令 | 判定 | 具体问题原因 | 修复建议 |
|---|---|---|---|---|
| 设定自定义航向标记 | `StationNavigator.SetCustomNavigationPoint` → `KIND_NAV_MARK(20)` | 可用 | 面板按钮被 `IsNavigatorMarker` 排除点击重放，改发方向 `Vector3`（3×float）；`P_NavMark` 在 `ReplayingClick` 时返回 false，避免用对端鼠标位置算出垃圾方向 | — |
| 清除航向标记 | `ClearCustomNavigationPoint` → `KIND_NAV_CLEAR(21)` | 可用 | 同上 | — |
| 地图缩放按钮 | `MissionMapController.ToggleZoom` → 仅点击 | 设计如此 | 纯视图状态（`MissionMapController` 单例），按"独立视角"约定不跨网 | 不修 |
| 键盘 TopActionDown 缩放 | `ButtonListenerCallback` → `SetZoom(true)` | 设计如此 | 同上 | 不修 |
| 航向标记悬停高亮 | `OnHoverOver/OnHoverOut` | 设计如此 | 纯本地 UI 反馈，不产生模拟状态 | 不修 |
| 航点确认（非面板） | `BomberNavigation.SetNavigationPoint` 两个重载 → `KIND_NAV(43)` | 可用 | 两个补丁都显式给出精确签名，避免 0.9.0 的 "Ambiguous match"；`m_next` 链深度 ≤3 序列化 | — |

## 四、无线电员（RadioOpStationPanel，3 个按钮）

| 动作 | 触发 / 指令 | 判定 | 具体问题原因 | 修复建议 |
|---|---|---|---|---|
| 获取情报 | `StationRadioOperator.GetIntel` → `KIND_RADIO_INTEL(27)` | 可用 | 守卫是 `CanStart() && !m_electricalSystem.IsBroken()`；计时器由 `KIND_ABILITY` 强制对齐，电气系统状态由 `KIND_HULL`/`MSG_STATE` 受伤通道间接对齐 | — |
| 自动标记 | `AutoTag` → `KIND_RADIO_AUTOTAG(28)` | 可用 | 同上；自动标记产生的锁定还会由 `KIND_TAG` 双向补发 | — |
| 喷火支援 | `DoSpitfires` → `KIND_RADIO_SPITFIRES(29)` | 可用 | 唯一有世界副作用的槽位：`AbilitySync.RunEffectIfNeeded` 补跑 `DoSpitfiresNoTimer()`，`_effectDone` 1.5 s 去重，避免 3→6 架 | — |

## 五、炮手台（GunnerStationPanel，7 个按钮）

| 动作 | 触发 / 指令 | 判定 | 具体问题原因 | 修复建议 |
|---|---|---|---|---|
| 试射 | `RequestTestFire` → `KIND_GUNNER_TESTFIRE(24)` | 可用 | 内部 `m_reloadTimer.FinishEarly()` + `m_testFireTimer.Start()` 由技能计时器通道同步 | — |
| 集中火力 | `Focus` → `KIND_GUNNER_FOCUS(22)` | 可用 | 计时器通道绕过 `CanStart`/座位/解锁守卫 | — |
| 防御射击 | `DefensiveFire` → `KIND_GUNNER_DEFENSIVE(23)` | 可用 | 同上 | — |
| 燃烧弹 | `RequestIncendiaryAmmo` → `KIND_GUNNER_AMMO(25,0)` | 可用 | 同上 | — |
| 穿甲弹 | `RequestAPAmmo` → `KIND_GUNNER_AMMO(25,1)` | 可用 | 同上 | — |
| 高爆弹 | `RequestHEAmmo` → `KIND_GUNNER_AMMO(25,2)` | 可用 | 同上 | — |
| 发射导弹 | `FireMissile` → `KIND_GUNNER_MISSILE(26)` | 部分可用 | 重放的是"调用"，守卫 `m_fireMissileTimer.CanStart() && m_missileLauncher.FireMissile(...)` 会在对端重新判定；`BomberMissileLauncher.m_numMissiles`、`m_currentMissileIndex` 与 `StationGunner.m_previousTarget` 都是本地状态且无同步通道。若对端守卫失败，`KIND_ABILITY` 只会强开计时器（`RunEffectIfNeeded` 仅处理喷火），导弹数/目标仍漂移 | 把 `m_numMissiles`/`m_currentMissileIndex` 纳入 `KIND_GUN` 或 `MSG_STATE` 快照；或在 `RunEffectIfNeeded` 增加 `m_fireMissileTimer` 分支并用 `_effectDone` 与语义指令去重 |
| 自动换弹（内部） | `StationGunner.Update` → `RequestReload()` | 可用 | 不是玩家按钮，但会 `m_reloadTimer.Start(m_reloadDuration, 1f)`，被技能计时器补丁捕获 | — |
| 炮塔瞄准/开火 | `KIND_GUN(47)` 10 Hz | 可用 | `SetFireFake` 避免二次伤害；有人坐的炮位跳过覆盖；`m_rotationNodeY/X`、`m_raycastGuns`、`m_firing` 四个字段已验证 | — |

## 六、飞行工程师台（EngineerStationPanel，6 个按钮）

| 动作 | 触发 / 指令 | 判定 | 具体问题原因 | 修复建议 |
|---|---|---|---|---|
| 燃油混合比 正确 | `SetFuelMixCorrect` → `KIND_FUELMIX(5,1)` | 可用 | 无 | — |
| 燃油混合比 富油 | `SetFuelMixRich` → `KIND_FUELMIX(5,2)` | 可用 | 无 | — |
| 稀薄加速 | `DoLeanBoost` → `KIND_BOOST(11,0)` | 可用 | 计时器通道同步 `m_leanBoostTimer` | — |
| 富油加速 | `DoRichBoost` → `KIND_BOOST(11,1)` | 可用 | 计时器通道同步 `m_richBoostTimer` | — |
| 发动机灭火器 | `EngineExtinguisher.SetEnabled(true)` → `KIND_EXTINGUISHER(10)` | **部分可用** | ①面板实际动作是 `SetEnabled(true) + m_stationFlightEngineer.UseExtinguish()`，重放只做前者，对端 `m_numExtinguishesLeft` 不减，"剩余灭火器"数字与可用性永久分叉；②`P_Extinguisher` 用固定 `i<4` 找实例，`GetEngineExtinguisher(i)` 越界会被外层 catch 吞掉，导致整次捕获丢失；③重放侧 `GetEngineExtinguisher(idx)` 越界会抛异常 → `ActionSync.Failed++` | 重放时补 `((StationFlightEngineer)systems.GetStationFor(FlightEngineer)).UseExtinguish()`；循环改为 `systems.GetEngineCount()` 或逐个 try/catch；重放侧先校验索引 |
| 燃油左→右 / 右→左转移 | 仅 `tk2dUIItem.Release` → `KIND_CLICK` | **不可用** | 只改面板私有 `m_transferLtoR/m_transferRtoL`，`EngineerStationPanel.Update()` 才据此 `UseFuel/PumpFuelIn`；面板按需创建且对端通常未打开，重放路径解析失败。`FuelTank` 油量也不在 `MSG_STATE` 内 | ①语义补丁 `FuelTank.UseFuel/PumpFuelIn` 或新增 `KIND_FUEL_TRANSFER(34)` 携带 `(方向, 开/关)`；②更稳妥：把各油箱油量归一化值加入 `MSG_STATE` v6 由房主权威下发 |
| 灭火/修理等恢复类乘员交互 | 见第九节 | **不可用**（文档已列为已知取舍） | `docs/SYNC-MODEL.md` 明确"只同步受伤，不同步恢复" | 需新增 `InteractiveItem` 交互契约通道 |

## 七、投弹手台（BombAimerStationPanel，5 个绑定）

| 动作 | 触发 / 指令 | 判定 | 具体问题原因 | 修复建议 |
|---|---|---|---|---|
| 弹舱门 开/关 | `BombBayDoors.Open/Close` → `KIND_DOORS(4)` | 可用 | `MSG_STATE` 的 `doorState` 兜底（只吸附开/关/移除终态） | — |
| 单个挂架装/卸弹 | `BombLoad.ToggleArm` → `KIND_ARM_BOMB(9)` | 可用 | 与 `KIND_BOMB` 弹仓状态轮询一致 | — |
| 全选/全不选挂架 | 连发多次 `ToggleArm` → 多条 `KIND_ARM_BOMB` | 可用 | 点击候选因 `ClickCapture.SemanticSent>0` 被丢弃，改为纯语义指令，不依赖对端面板 | — |
| 投弹 | `BombLoad.DropBombs` → `KIND_DROP_BOMBS(8)` | **部分可用** | `ActionSync.cs:478-493`：重放侧若 `GetNumBombsRacksArmed()==0` 就 `ArmEnoughFor(999999)` 把**所有**未投挂架装上弹。`BombReleaseSequence` 会在协程开头缓存已装弹挂架并逐颗生成炸弹，因此当主机只装了部分挂架、而客机尚未收到 `KIND_BOMB` 状态时，客机会**多投**；随后客机 `UnitSync.PollBombs` 把这份 rack 状态 diff 发回主机，`ApplyBombs` 又会把主机挂架也改成"已装弹"，形成双向放大 | 删除 `ArmEnoughFor` 兜底；`CaptureDropBombs()` 改为携带发起方的挂架状态掩码（count + 每 rack 一字节），重放侧先把 `GetBombRackStates()` 写为该掩码再 `DropBombs()`，与 `KIND_BOMB` 共用同一真相 |
| 拍照 | `PhotoCamera.TakePhoto` → `KIND_PHOTO(33)` | 可用 | 重放从 `GetStationFor(BombAimer).GetCurrentCrewman()` 取拍摄者，`m_photoTimer` 由技能计时器通道同步；`docs/SYNC-MODEL.md` 已注明纯本地奖励、不制造世界对象 | — |
| 弹仓挂架状态 | `KIND_BOMB(46)` 10 Hz diff | 可用 | `GetBombRackStates()` 返回的是内部 `List` 引用，写入生效；`_bombCache` 防止回弹回声 | — |

## 八、机库配置与会话流

| 动作 | 触发 / 指令 | 判定 | 具体问题原因 | 修复建议 |
|---|---|---|---|---|
| 装备槽升级 | `BomberUpgradeConfig.SetUpgrade` → `KIND_UPGRADE(15)` | 可用 | `typeName=""` 正确映射为 `null`（`SetUpgrade` 会 Remove 该槽）；目录 `GetByName` 用 `name` 做键，与捕获一致 | — |
| 装备细节/涂装 | `SetUpgradeDetail` → `KIND_UPGRADE_DETAIL(16)` | 可用 | 3×string 对称 | — |
| 乘员装备 | `Crewman.SetEquippedFor` → `KIND_CREW_EQUIP(17)` | 部分可用 | 捕获索引取 `SaveData.GetActiveCrewmen()`，重放用 `CrewContainer.GetCrewman(idx)` → 内部同为 `GetCrewmanByIndex` 索引同一列表，一致；但 `equipName=""`（卸下装备）重放侧 `GetByName("")` 返回 null 后直接跳过，而游戏 `SetEquippedFor` 本身会 `equipment.name` 解引用、不支持 null，因此"卸下"不是合法游戏动作 | 无需改动；若要支持，需游戏侧允许 null 或改用 `SetUpgradeDebug` 式接口 |
| 资金/情报变动 | `SaveData.AddBalance/AddIntel` → `KIND_BALANCE(18)/KIND_INTEL(19)` | 可用 | `delta==0` 不发；重放期间 `Applying` 抑制回声 | — |
| 读档 / 新游戏 / 跳教学 / 回机库 / 进任务 | `GameFlow.LoadGame/StartNewGame/StartNewGameSkip/GoToAirbaseBasic/GoToMission` 前缀 | 可用（按设计） | 客机侧主动流被拦截（日志 `Guest blocked from ...`），由 `SessionSync` 跟随房主；这不是"不可用"，是权威约定 | — |

## 九、点击类动作（`KIND_CLICK(1)`，逐个入口核查）

`tk2dUIItem.Release` 前缀 → `BeginClickCapture` → `EndClickCapture` → `ClickRouter.Dispatch`，
辅以 `UISelector.GetScreenPosition` 后缀补丁把光标位置换成远端坐标。

| 动作 | 判定 | 具体问题原因 | 修复建议 |
|---|---|---|---|
| 选择乘员（`ClickOnCrewman`） | 设计如此 | `FindCrewmanAvatar` 命中即跳过捕获，选择状态本就是双方独立的 | 不修 |
| 下达移动指令（`ClickOnWalkableArea`） | 可用 | 世界物体在机体层级内 → 捕获命中点局部坐标；重放时 `Dispatch` 临时替换 `m_currentlySelectedCrewman`，`WalkableArea.OnClickToWalk` 经 `UISelector.GetScreenPosition` 补丁拿到远端屏幕点做射线，路径一致 | — |
| 站台面板按钮（无语义补丁的那些） | 部分可用 | `CommandSync.cs:145-147` 只接受"机体子物体"或"在 `StationPanel` 之下"；`ContextControl.m_currentUIPanel` 是按需创建/销毁的**单一**面板实例，对端没开同一站台时 `ItemPath.Resolve` 返回 null → `Remote target not found` | 给所有剩余面板动作补语义通道，或让对端临时创建对应面板后再重放 |
| 乘员交互（修理/灭火/救护/装弹链/手动绞盘/离机点/入座/搬运） | **不可用** | ①点击泪滴/交互物会走 `UIInteractionMarker.MainAreaClick_OnClick → ContextControl.DoInteraction`，但 `ClickRouter.Dispatch` 只反射写 `m_currentlySelectedCrewman`，**不触发 `OnContextChange`**，对端 `UIInteractionMarker.m_crewman` 不会更新 → `GetInteractionOptionsPublic` 返回 null → 重放点击不产生契约；②`ActionMenu` 选项点击所在层级既非机体子物体也不在 `StationPanel` 下，`BeginClickCapture` 直接 return；③`MSG_STATE` 的乘员段只同步死亡/倒计时/跳伞，不含位置与交互契约 | 在 `ContextControl.DoInteraction(Interaction, InteractiveItem)` 上挂语义补丁，载荷 `(ItemPath.Of(item.transform), 选项序号, 乘员索引)`；重放侧先 `cc.ClickOnCrewman(spawner.Find(idx))` 触发 `OnContextChange` 刷新标记/菜单，再 `cc.DoInteraction(options[idx], item)`，最后恢复原选择。这是所有交互契约的唯一入口，能一次覆盖全部交互项 |
| 动作菜单选项（`ActionMenu.DoAction`） | **不可用** | 同上②，且 `ActionMenu` 是运行时弹出的 UI 层级，`ItemPath` 依赖对端也弹出同样菜单 | 同上，改走 `DoInteraction` 语义通道 |
| 悬停/高亮类 | 设计如此 | 不产生模拟状态 | 不修 |

## 十、后台状态通道（不是"动作"，但决定动作能否"完成"）

| 通道 | 判定 | 核查要点 |
|---|---|---|
| `MSG_STATE` v5 | 可用 | 位姿写 `m_landingMesh` 刚体（非 `transform`）；控制状态 `ApplyControlState` 在 `ActionSync.Applying=true` 下写，避免回声；`RecoverView` 修相机 |
| `MSG_SESSION` | 可用 | 场景/模式/存档槽变化由房主 0.5 s 轮询广播 |
| `KIND_DAMAGE(40)` / `KIND_WORLD(41)` | 可用 | 目标伤害用 FNV-1a 路径哈希标识；房主 4 Hz 权威血量快照只往下拉 |
| `KIND_TAG(42)` / `KIND_NAV(43)` / `KIND_OBJ(44)` | 可用 | 锁定以 `TaggableItem` 本身为键；航点连 `m_next` 链序列化；清单房主 2 Hz |
| `KIND_HULL(45)` | 可用 | 9 个部件类型的 `DamageGetPassthrough` 已逐个核实存在；客机 3 s 断流后 fail-open |
| `KIND_BOMB(46)` / `KIND_GUN(47)` | 可用 | 见第七/五节；`KIND_BOMB` 与 `ArmEnoughFor` 的组合存在放大风险 |
| `KIND_ABILITY(48)` | 可用 | `OP_START/OP_CANCEL/OP_STATE`；`SkillTimer` 6 个字段 + 3 个方法全部存在；18 个技能槽位身份由反射排序生成 |
| ESC 暂停修复 | 可用 | 见第二节 |

---

## 十一、汇总

- **可用**：27 个语义动作中的 22 个、5 个机库动作中的 4 个、5 个会话流钩子、11 个后台通道、移动指令、全部补丁/字段引用、全部载荷对称性、编译。
- **部分可用（7 项）**：`KIND_DROP_BOMBS`（挂架掩码放大）、`KIND_EXTINGUISHER`（灭火次数未同步 + 索引越界）、`KIND_GUNNER_MISSILE`（弹数/目标本地）、`KIND_ABORT`（无快照兜底）、`KIND_SPEED`（键盘路径未挂）、`KIND_CREW_EQUIP`（空装备名无法回放）、站台面板无语义补丁的动作（面板依赖）。
- **不可用（5 类）**：燃油左右转移（2 个按钮）、站台锁定/解锁、乘员交互菜单/泪滴交互、动作菜单选项、键盘 3× 倍速。
- **设计如此（不算缺陷）**：乘员选择、地图缩放、悬停高亮、慢动作、暂停本地化、技能解锁状态不同步。

### 优先修复顺序
1. `KIND_DROP_BOMBS` 改传挂架掩码（影响最严重，会反向污染主机弹仓）。
2. `KIND_EXTINGUISHER` 补 `UseExtinguish()` + 索引保护。
3. `ContextControl.DoInteraction` 语义通道（补齐乘员交互这一整类动作）。
4. 燃油转移 + 站台锁定 + 键盘倍速补语义/状态通道。
5. `KIND_GUNNER_MISSILE` 弹数对账、`KIND_ABORT` 状态对账。

## 十二、验证方式

**静态（本报告已执行）**
```
dotnet build BomberCrewDualMouse/BomberCrewDualMouse.csproj -c Release -p:InstallOnBuild=false
dotnet tools/ActionAudit/bin/Release/net8.0/ActionAudit.dll "D:/2026-12-05-21-16-22/bombercrew-dualmouse"
# 期望：81 verified, 0 warnings, 0 failures
```
`tools/action-audit-inputs.json` 是由源码自动抽取的 53 补丁 / 18 字段 / 10 自检清单，
`tools/ActionAudit/Program.cs` 读真实 `gamedlls/*.dll` 逐项比对，改代码后重跑即可回归。

**启动日志（实机）**
```
Harmony patched NN game methods.
Hull damage hooks installed on 9 bomber part types.
Ability timer hooks installed on 2/2 methods.
```
不得出现 `Patch check: ... has NO patch`、`Harmony PatchAll failed`、`[MISSING ...]`。

**逐项实机验证（两台都更新 DLL 后）**
| 动作组 | 观察点 |
|---|---|
| 驾驶台 | A 设定高度/收放起落架 → B 面板选中项与 `MSG_STATE` 计数同步；A 起飞 → B 自动进入起飞跑（日志 `Host airborne, guest still grounded`） |
| 领航/无线电/炮手/工程师/投弹手 | 每次按下后 F8「操作同步 收到」+1、「技能 激活/对账」递增且无「失败」 |
| 投弹 | A 只装 2 个挂架投弹 → B 应只落 2 架的弹，F8「弹仓 应用」+2 左右，双方剩余弹药数字一致（若 B 多了 → 命中本报告第七节问题） |
| 灭火器 | A 用一次 → 双方「剩余灭火器」都 -1（当前 B 不减，即为缺陷复现） |
| 喷火支援 | B 出现 3 架而非 6 架 |
| 乘员交互 | A 下令修理 → B 应有乘员走向同一部件（当前不触发，即为缺陷复现） |
| 燃油转移 / 站台锁定 | A 操作 → B 油量条 / 锁定灯不变（当前即为缺陷复现） |
| 断流 | 断开连接后所有本地动作照常可用（fail-open） |

**注意**：报告中的"可用"是静态全链路验证结论；`docs/SYNC-MODEL.md` 已列出的已知取舍
（技能解锁状态不同步、修理/灭火恢复类不同步、敌机按距离软匹配、伤害不回滚、
房主必须开任务）不在本次修复建议范围内，仍按原约定执行。
