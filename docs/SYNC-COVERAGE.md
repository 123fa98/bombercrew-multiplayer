# 同步覆盖对照表（当前版本 v1.6.0）

> 目标：「联机功能完全正常可用，任何操作都同步」。
> 老审计（v0.9.1）里 7 项「部分可用」+ 5 类「不可用」的逐项关闭对照见 [`docs/AUDIT-CLOSURE.md`](AUDIT-CLOSURE.md)。
>
> 本表是对 `docs/ACTION-AUDIT.md`（v0.9.1 审计）的更新版：把当时标「不可用 / 部分可用」
> 的项逐条对齐到当前版本（v1.6.0）。每条给出**触发点 → 通道 → 方向 → 现状**。
>
> 判定口径：
> - **已同步**：有捕获钩子 + 重放路径 + 静态校验通过；
> - **设计如此**：本地状态，按「各自视角 / 各自鼠标 / 各自选中组员」约定不跨网；
> - **待补**：仍是已知缺口（见文末）。

## 1. 驾驶台（PilotStationPanel）

| 动作 | 通道 | 现状 |
|---|---|---|
| 设定目标高度 `SetAltitudeTarget` | `KIND_ALTITUDE(2)` | 已同步（v0.9） |
| 放下 / 收起起落架 | `KIND_GEAR(3)` | 已同步；`MSG_STATE` gear 兜底 |
| 起飞 | `KIND_TAKEOFF(7)` + `MSG_STATE` flightState | 已同步（v1.0.7 前后修过起飞不同步） |
| 桶滚 / 紧急俯冲 / 规避高炮 | `KIND_CORKSCREW(30)` / `KIND_EMERGENCY_DIVE(31)` / `KIND_FLAK_EVADE(32)` + `KIND_ABILITY(48)` 计时器 | 已同步 |
| 紧急降落 开/关 | `KIND_EMERGENCY_LAND(12)` + `MSG_STATE` | 已同步 |
| 跳伞命令 开/关 | `KIND_BAILOUT(6)` + `MSG_STATE` | 已同步 |
| 中止任务/返航 | `KIND_ABORT(13)` 事件 + **`KIND_OBJ(44)` 末尾 `[byte aborted]` 对账（v1.0.9）** | **已同步** |
| **站台锁定/解锁** `SetLockedInStation` | **`KIND_STATION_LOCK(37)`（v1.0.9 新增）** | **已同步** |
| 3× 倍速（按钮） | `KIND_SPEED(14)`（`ToggleFFwd` 前缀） | 已同步 |
| **3× 倍速（键盘 Button 22）** | **`KIND_SPEED(14)`（`Update` 后缀检测 `m_targetSpeed`，v1.0.9）** | **已同步** |
| 慢动作（Ctrl） | `KIND_SLOWDOWN(34)` | 已同步（v0.9.x 后期新增） |
| ESC 暂停 | 本地（`PauseFix`） | 设计如此（view-only 菜单，不暂停仿真） |

## 2. 领航台

| 动作 | 通道 | 现状 |
|---|---|---|
| 设定/清除自定义航向标记 | `KIND_NAV_MARK(20)` / `KIND_NAV_CLEAR(21)` | 已同步 |
| 地图缩放 / 悬停高亮 | 本地 | 设计如此 |
| 航点确认 `SetNavigationPoint`（两个重载） | `KIND_NAV(43)` | 已同步 |

## 3. 无线电员

| 动作 | 通道 | 现状 |
|---|---|---|
| 获取情报 / 自动标记 / 喷火支援 | `KIND_RADIO_INTEL(27)` / `AUTOTAG(28)` / `SPITFIRES(29)` + `KIND_ABILITY(48)`（喷火副作用去重） | 已同步 |

## 4. 炮手台

| 动作 | 通道 | 现状 |
|---|---|---|
| 试射 / 集中火力 / 防御射击 | `KIND_GUNNER_TESTFIRE(24)` / `FOCUS(22)` / `DEFENSIVE(23)` + `KIND_ABILITY` | 已同步 |
| 燃烧弹 / 穿甲弹 / 高爆弹 | `KIND_GUNNER_AMMO(25,type)` + `KIND_ABILITY` | 已同步 |
| 发射导弹 | `KIND_GUNNER_MISSILE(26)`（v1.0.9 `ReplayMissile` 绕过对端冷却/目标守卫）+ `KIND_ABILITY` 计时器；对端重放的火箭只保留弹道/爆炸、不结算伤害（v1.1.6） | **已同步** |
| 自动换弹 | 技能计时器通道 `KIND_ABILITY(48)` | 已同步 |
| 炮塔瞄准 / 开火 | `KIND_GUN(47)` 10Hz | 已同步 |
| 更换弹链（乘员交互） | **`KIND_INTERACT(35)`（v1.0.9）** | **已同步** |

## 4.5 传输层（NetIo / NetHost / NetGuest）

自动化测试 `test/NetTest`（真实源码 + 回环 TCP，13 组 71 断言）：握手/编号、上传/广播/Relay 排除发起者（含 3 客机）、STATE 最新覆盖、SESSION 广播/迟到回放/定向、300 指令顺序、断开、满员拒收（BYE 可见，v1.1.8 修复）、协议不匹配拒收、心跳超时、负载编解码+帧格式（135 KB 串/1 MB 帧/非法长度拒绝）、**客机断开后立刻重连（v1.1.9 修复）**、无客机房主/端口占用/拒绝连接。

指令号空间：`tools/check-kinds.py` 静态检查 —— 52 个 `KIND_*` 常量、各 `IsKind` 谓词 + `CommandSync` 路由求值 0..255，无冲突、无未路由（KIND SPACE CLEAN）。

## 5. 飞行工程师台

| 动作 | 通道 | 现状 |
|---|---|---|
| 燃油混合比 正确/富油 | `KIND_FUELMIX(5)` | 已同步 |
| 稀薄加速 / 富油加速 | `KIND_BOOST(11)` + `KIND_ABILITY` | 已同步 |
| 发动机灭火器（含剩余次数） | `KIND_EXTINGUISHER(10)`（v1.0.7 补 `UseExtinguish`）+ `ForceSync` | 已同步 |
| **燃油 左→右 / 右→左 转移** | **`KIND_FUEL_TRANSFER(36)`（v1.0.9）** | **已同步**（状态化；无面板时用复刻公式代跑） |
| 修理 / 灭火 / 拾取等乘员交互 | **`KIND_INTERACT(35)`（v1.0.9）** | **已同步** |

## 6. 投弹手台

| 动作 | 通道 | 现状 |
|---|---|---|
| 弹舱门 开/关 | `KIND_DOORS(4)` + `MSG_STATE` door | 已同步 |
| 单个挂架装/卸弹 | `KIND_ARM_BOMB(9)` + `KIND_BOMB(46)` | 已同步 |
| 全选/全不选挂架 | 连发 `KIND_ARM_BOMB(9)` | 已同步 |
| 投弹 `DropBombs` | **`KIND_DROP_BOMBS(8)` 带挂架状态掩码（v1.0.9）**；对端重放的炸弹只保留爆炸表现、不结算伤害（v1.1.6 `OrdnanceSync`） | **已同步**（修复多投 + 反向污染；每次投弹只算一次伤害） |
| 拍照 `TakePhoto` | `KIND_PHOTO(33)` + 技能计时器 | 已同步（纯本地奖励，无世界对象） |
| 弹仓挂架状态 | `KIND_BOMB(46)` 10Hz diff | 已同步 |

## 7. 乘员交互（v1.0.9 全量补齐，`KIND_INTERACT(35)`）

唯一入口 `ContextControl.DoInteraction(interaction, item)`：

| 交互物类型 | 动作 |
|---|---|
| `RepairableInteractive` / `RepairableInteractiveClosePos` | 修理；灭火（`Fire`） |
| `FireInteractiveObject` | 扑灭火焰 |
| `CrewmanInteractive` | 急救/治疗（含不同技能变体） |
| `CarryableItem` / `GearRack` / `AmmoBeltBox` | 拾取 / 存放 / 弹链 |
| `ExitPoint` | 跳伞离机（需先拿到降落伞） |
| `Station` / `StationMedicalBed` / `StationGunner` | 入座 / 医疗床 / 炮位 |
| `BombBayDoorsManualWinch` / `LandingGearManualWinch` | 手动绞盘 |

重放：`CrewmanAvatar.QueueAction(true, item, interaction)`，不触碰对端选中/鼠标/音效。
未就绪（物品状态未同步到）时每帧重试最多 8 秒（覆盖「拾取灭火器 → 灭火」等顺序依赖）。

## 8. 机库配置（ConfigSync，`KIND 15–19`）

| 动作 | 通道 | 现状 |
|---|---|---|
| 装备槽升级 `SetUpgrade` | `KIND_UPGRADE(15)` | 已同步 |
| 装备细节/涂装 `SetUpgradeDetail` | `KIND_UPGRADE_DETAIL(16)` | 已同步 |
| 乘员装备 `SetEquippedFor` | `KIND_CREW_EQUIP(17)` | 已同步（卸下装备非游戏合法动作） |
| 资金 / 情报 `AddBalance` / `AddIntel` | `KIND_BALANCE(18)` / `KIND_INTEL(19)` | 已同步 |
| 读档 / 新游戏 / 回机库 / 进任务 / 退主菜单 / 结算 | `SessionHooks` 拦截客机主动流程 + `SessionSync`（v1.0.8 分帧分步跟随；v1.1.3 任务结束归房主；v1.1.4 客机不能自行 `ReturnToMainMenu`；**v1.2.0 修复分帧跟随未设 `Following` 被自身拦截挡住**；v1.2.1 跟随期间不外发指令/不捕获配置；v1.2.2 无尽包 variant 进入快照/去重/变更检测；v1.2.3 GameMode（DLC 战役/无尽包）按存档前缀解析并同步；v1.2.4 回主菜单跟随对机库也生效；v1.2.5 转场期间连入的迟到快照改为入队重试补发；v1.2.7 GoToMission 钩子覆盖 2 参数重载 + 客机重建教程关 FIRST_MISSION） | 设计如此（客机跟随房主） |
| **任务结束 / 结算** | `P_GameFlow_ToDebrief`（客机拦截）+ `P_DebriefingScreen_OnExitClick` → `reload=1` 会话快照（v1.1.3）+ `P_EndlessDebriefingScreen_OnExitDebrief`（v1.1.5，房主先保存再广播） | **已同步**（标准/无尽）：任务结束归房主驱动；房主结算保存后客机重载到结算后的机库；客机不显示结算界面（以房主为准） |
| **切换存档槽** | `ApplyAirbase` 增加槽位比较（v1.1.3） | **已同步**：房主切槽 → 客机载入对应槽 |
| **雇佣组员** `SaveData.AddNewCrewman` | **`KIND_CREW_HIRE(50)`（v1.1.0）**：整只 `Crewman` 的 JSON | **已同步** |
| **训练第二技能 / 改训** | **`KIND_CREW_TRAIN(51)`（v1.1.0）** | **已同步** |
| **改名 / 外观编辑** | **`KIND_CREW_EDIT(52)`（v1.1.0）**（姓名、发型/发色/肤色/嘴/眼/胡须/性别） | **已同步** |
| **轰炸机命名** `BomberUpgradeConfig.SetName` | **`KIND_BOMBER_NAME(53)`（v1.1.1）** | **已同步** |

## 9. 后台通道

| 通道 | 现状 |
|---|---|
| `MSG_SESSION` 会话快照 + 分帧分步跟随（v1.0.8）；**v1.1.3 末尾附加 `[byte reload]`**：房主结算保存后要求客机重载机库 | 已同步 |
| 断线重连（v1.1.4） | 连接断开时 `SessionSync.ResetApplied()` 清空会话去重键 + 待重放/交互重试队列；重连后第一份快照重新评估 | 已同步 |
| `MSG_STATE` 10Hz（位姿/速度/飞行阶段/控制/组员生死/旧敌机段）+ **v1.6.0 敌机名单块**（稳定编号/机型ID/局部位置/朝向，追加在末尾；旧版忽略） | 已同步 |
| **敌机镜像（v1.6.0）**：房主名单 → 客机按同型号创建傀儡机 / 移除已击落 / 隐藏本地幽灵；客机端 `FightersHazardArea` / `OutOfBoundsTrigger` / `LauncherSite` / `AceFighterSpawner` 前缀压住本地生成 | 已同步（房主权威） |
| **DLC 追加战役任务跟随（v1.6.0）**：`SessionSync.FindMission` 查 `LastDLCCampaignSelected` 对应扩展 + 所有已安装 DLC 战役结构；DLC 机型 / 王牌 / V1·V2 走敌机名单镜像 | 已同步 |
| `KIND_DAMAGE(40)` / `KIND_WORLD(41)` / `KIND_TAG(42)` / `KIND_NAV(43)` / `KIND_OBJ(44)` | 已同步 |
| `KIND_HULL(45)` / `KIND_BOMB(46)` / `KIND_GUN(47)` / `KIND_ABILITY(48)` | 已同步；**v1.1.2**：房主把客机上行的 `KIND_HULL` 回显给发起者；**v1.3.3**：客机只上传自己炸弹/导弹造成的机体伤害（敌方火力/高炮/碰撞/火焰 = 房主模拟一份，不再 2×） |
| `KIND_FULL(49)` 房主 F8 强制同步（v1.0.4/1.0.7；**v1.1.1 扩展**：+目标清单应用、站台锁定位图、燃油转移方向、导弹余量/序号、返航对账；**v1.3.0**：炮塔弹药改为原始字段恢复——当前弹链剩余 + 备用弹链数，不再改坏每链容量/链接弹链标志） | 已同步（手动兜底） |
| F8 强制同步（v1.2.6） | 机库：`SaveDataContainer.Save()` + `PublishFromScene(true)` → 客机重载机库；主菜单：`PublishFromScene()` → 客机跟随回菜单；任务中：KIND_FULL + 状态（不变） | 已同步（手动兜底） |
| 对端重放弹药表现（v1.1.6 `OrdnanceSync`） | 重放的炸弹（`ExternalDamageExplicit.DoDamage(float)`）与玩家火箭（`DoDamage()`）跳过伤害 blob，保留爆炸/弹道/坑/音效；本地弹药从不被标记 | 已同步 |
| **`KIND_AIRCRAFT(38)` 房主 1Hz 对账（v1.1.1）**：油量/泄漏、站台锁定位图、导弹余量/序号 | 已同步 |
| `KIND_INTERACT(35)` / `KIND_FUEL_TRANSFER(36)` / `KIND_STATION_LOCK(37)` | **v1.0.9 新增** |
| 指令域：`KIND_CLICK(1)`、语义 `2–14, 20–34`、机库 15–19、战斗 40–44、机体 45–47、技能 48、全量 49、**交互 35**、**燃油 36**、**锁定 37**、**周期对账 38**、**组员管理 50–52**、**轰炸机命名 53** | 无冲突：39 保留，54+ 空闲 |

## 10. 仍待补（下一步，按优先级）

1. **实机回归**：v1.0.8（客机跟任务分帧分步）、v1.0.9（乘员交互/投弹/燃油转移/站台锁定/
   键盘倍速/导弹/返航对账）、v1.1.0（机库组员管理）、v1.1.1（周期对账/命名/强制同步扩展）
   均只做了静态校验，需两台机器按各自发布说明的回归清单实测确认。
2. **组员位置/携带物强制对账**：按约定仍是各自模拟（命令与交互同步、伤害由房主权威）；
   如实测发现有明显分叉，可考虑「仅在同位组员分叉超过阈值时拉回」的温和方式。
3. 若实测发现新的"操作不同步"，按本表定位通道后补事件/状态。

## 验证命令（每次改完都要跑）

```
dotnet build BomberCrewMultiplayer/BomberCrewMultiplayer.csproj -c Release -p:InstallOnBuild=false
dotnet tools/ActionAudit/bin/Release/net8.0/ActionAudit.dll .
dotnet tools/VerifyPatches/bin/Release/net8.0/VerifyPatches.dll gamedlls/Assembly-CSharp.dll
```

当前结果（v1.1.9）：构建 0 错误；ActionAudit 130 verified / 0 failures；check-patch-coverage ALL PATCH CLASSES COVERED (80/80)；check-kinds KIND SPACE CLEAN；传输层自动化测试 test/NetTest 71 passed / 0 failed；
VerifyPatches ALL PATCH TARGETS VERIFIED。

> 历史版本覆盖表：`SYNC-COVERAGE-v1.0.9.md`、`SYNC-COVERAGE-v1.1.0.md`、`SYNC-COVERAGE-v1.1.1.md`（本文件为当前版）。
