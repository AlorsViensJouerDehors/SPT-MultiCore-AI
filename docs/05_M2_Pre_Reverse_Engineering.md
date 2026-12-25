# M2-Pre 离线逆向拆解报告：AI 残余 5.0 ms 热点与异步射线管线

> **分析对象**：`GameAssembly.dll` + `global-metadata.dat`（Escape from Tarkov `1.3.5.1.48982` / Unity `6000.5.7f1` / IL2CPP）  
> **基准账本**：`v0.2.0-m1` 立交桥 30 AI 实测（`M1c_FullM1`：`13.56 ms` / `73.8 FPS`，`T0/1/2/3 = 0/4/0/26`）  
> **目的**：在编写任何 M2 代码前，通过原生反汇编与 ICF 核验，精确定位 M1 之后残留的约 `~5.0 ms` AI 托管与黑盒开销，确立 **M2a（大脑错峰）→ M2b（同相累时躯体/延迟位移错峰）→ M2c（Probe-A 异步视觉射线管线）** 的安全实现边界。

---

## 1. M1c 残余 AI 账本拆解与核心发现

在 `M1c_FullM1`（`13.56 ms`）完整 120 帧账本中，即使 26~27 名 AI 已进入 T3 休眠，剩余 AI 开销仍集中于四大明确源头：

| 排名 | 热点 / 子系统 | M1c 实测耗时 | 实测调用频次 | 原生反汇编揭示的根因 |
| :---: | :--- | :---: | :---: | :--- |
| **#1** | **`EFT.BotOwner.UpdateManual()`** | `0.986 ~ 1.016 ms` | `30.0 / 帧` | 26 名 T3 远距非交战 AI 仍在 75+ FPS 下逐帧执行完整大脑更新、路径检查与 `BotMover.MovePlayer()`。 |
| **#2** | **`EFT.LocalPlayer.ManualUpdate(dt, ...)`**（含 `ArmsUpdate` `0.12 ms`、`HealthControllerUpdate` `0.06 ms`） | `0.694 ~ 0.731 ms` | `30.0 / 帧` | 透传 `EFT.Player.ManualUpdate(dt)` → `MovementContext.ManualUpdate(dt)` → `ImpostorCharacterController.Move(motion, dt)`，每帧为 26 名 T3 AI 计算移动并排入延迟移动校验任务。 |
| **#3** | **`EFT.Player.LateUpdate()` 残余**（`0.654 - 0.091 VisualPass`） | `0.40 ~ 0.56 ms` | `30.0 / 帧` | 头部 `+0x00B3..+0x00F9` 消费 `MovementContext (+0x360/+0x374)` 延迟位移标志，调用 `ExecuteDelayedMovementLogic()` → `ImpostorCharacterController.UpdateDelayedMoveLogic()` → `BifacialTransform.set_position()`。 |
| **#4** | **`Brain.Unattributed`**（实为 **`AICoreController.Update()`**） | **`0.429 ms`** | `30.0 / 帧` | `BotsController.UpdateByUnity()` 在 `+0x30` 调用 `AICoreController.Update()`，每帧对全部 30 名 AI 遍历执行 `AICoreAgent<BotLogicDecision>.Update()` 决策树层（M0/M1 未挂钩而落入未归因）。 |
| **#5** | **估算原生 C++ 黑盒** | **`2.88 ~ 3.54 ms`** | 每帧 | 即使 `27/29` 名 AI 在 T3 巡逻，黑盒仍约 `3.08 ms`——关键连锁机理：26 名 T3 AI 每帧执行 `ManualUpdate` + `LateUpdate` 延迟位移调用 `BifacialTransform.set_position()`，**每帧把约 `26 × 39 = 1,014` 个子碰撞体在 PhysX 中标脏**，叠加未统计的 `SpatialAudioSystem` / `BetterAudio` / `ObservedCullingManager` / `PlayerSpiritBase`。 |
| **#6** | **`LookSensor` / `EnemyPartVision`** | `0.16 ~ 0.19 ms`（交战尖刺更高） | `1.3~3.2 / 帧` | 稳态均摊较低（`DoCastAndCacheObstacles` 仅 `0.052~0.083 ms`），但在多人突发交战帧会集中触发数十次同步 `Physics.Linecast`，拖累 P95 / P99 与 1% Low。 |

---

## 2. 关键方法原生反汇编与 ICF 安全核验

全部 M2 目标函数均已通过 `LibCpp2IL` + `Iced` 实证为 **`ICF = 1`**（唯一原生机器码地址，绝无空函数折叠误伤）：

| 目标方法 | RVA | 估算体积 | ICF | 关键原生语义与工程结论 |
| :--- | :---: | :---: | :---: | :--- |
| `EFT.BotsController.UpdateByUnity()` | `0x2551AA0` | `0x2C0` | **`1`** | 依次分派 `Bots(+0x18)`、`AICoreController(+0x30)`、`AiTaskManager(+0x38)`、`EventsController(+0x50)`、`_connections(+0x58)`、`BotSmokesVisionSystem(+0xD8)`。 |
| `AICoreController.Update()` | `0x1709B00` | `0x440` | **`1`** | 非泛型单点入口：先清理 `_listToDel`，再遍历 `_listAgents` 调用 `agent.Update()`。单 Hook（1 次/帧）即可按 `BotOwner.Brain.Agent` 指针精确跳过 T3 非交战 AI 决策树，避开泛型方法 Hook 风险。 |
| `EFT.BotOwner.UpdateManual()` | `0x817E40` | `0x1060` | **`1`** | 内部几乎全部定时器均读 `Time.time`（仅 `BotMemory.ManualUpdate` 读 `Time.deltaTime`）；其调用的 `BotMover.MovePlayer()` 仅计算 `TurnMove()` 输入向量并写入 `Player.Move(Vector2)`，**不直接按帧积分位移速度**。 |
| `EFT.BotOwner.FixedUpdate()` | `0x818F80` | `0x80` | **`1`** | 首行检查 `_updateQueue == FixedUpdate (1)`；立交桥 AI 均为 `Update (0)`，故直接返回，不消耗时间。 |
| `EFT.LocalPlayer.ManualUpdate(float deltaTime, float? platformDeltaTime, int loop)` | `0xBA5460` | `0xA0` | **`1`** | 仅调用 `Player.ManualUpdate(deltaTime, ...)` 与 `CullingStateToggle.ManualUpdate()`；显式接受 `float deltaTime` 并流入 `MovementContext.ManualUpdate(dt)` 与 `HealthControllerUpdate(dt)`。跳过帧不设延迟位移标志，且在步进帧传入 `accumulatedDt`（钳制 `<= 0.12s`）即可保持 100% 原始行进速度与零穿模。 |
| `EFT.Player.ArmsUpdate(float deltaTime)` | `0x25F0720` | `0x190` | **`1`** | 显式接受 `float deltaTime` 驱动 `HandsController.ManualUpdate(dt)`，可与 `ManualUpdate` 同相累时步进。 |
| `EFT.MovementContext.ExecuteDelayedMovementLogic()` | `0x880850` | `0xB0` | **`1`** | 受 `[MovementContext+0x374]` 门控，调用 `ImpostorCharacterController.UpdateDelayedMoveLogic()` 执行 `BifacialTransform.set_position()`；跳过 `ManualUpdate` 时原生零执行。 |
| `BotHearingSensor.SoundHeared(IPlayer, Vector3, float, bool wasHeard, AISoundType)` | `0x1B989A0` | `0xC40` | **`1`** | 精确听觉唤醒钩子：仅当 `wasHeard == true` 时 0 帧唤醒 T3 AI，绝不因 250m 外无关枪声误唤醒全图 AI。 |
| `EnemyPartVision.DoCastAndCacheObstacles(...)` | `0x1AB2C50` | `0x8D0` | **`1`** | 内部仅 1 次主 `Physics.Linecast(start, end, out BotToTargetHit, mask, QueryTriggerInteraction.UseGlobal)`；无烟雾弹时，未命中直接置 `HasLineOfSight=true` + `OwnerFullInFoliage`，命中非草木实体障碍直接复用原生静态方法 `GetLookObstacleTypeAndCacheIt` 分类，其余边界全部安全回退原版。 |
| `Audio.SpatialSystem.SpatialAudioSystem.Update/LateUpdate` | `0x2206220` / `0x2206470` | `0x1A0` / `0x3C0` | **`1`** | 此前未入账的音频空间传播循环，纳入 M2 `Detailed` Profiler 观测槽位以揭盲 `2.88 ms` 黑盒。 |
| `BetterAudio.Update/LateUpdate` | `0x1E1FBC0` / `0x1E1FDA0` | `0x1E0` / `0x1C0` | **`1`** | 纳入 `Detailed` Profiler 观测槽位。 |
| `ObservedCullingManager.Update()` | `0x208D070` | `0x160` | **`1`** | 调用 `ApplyCulling()` + 遍历 `ObservedCullingObject.CustomUpdate()` + `ScheduleCullingJob()`，纳入 `Detailed` Profiler 观测槽位（兼为 M3 铺路）。 |
| `EFT.PlayerSpiritBase.Update()` | `0x8DC840` | `0x240` | **`1`** | 每 AI 灵体边界同步，纳入 `Detailed` Profiler 观测槽位。 |

---

## 3. M2 单变量分层工程设计（`Insert` 键局内步进对照）

延续 M1 严格的“单变量可回退”原则，将 M2 拆为三个可逐级验证的档位（沿用 `Insert` 键循环：`Off → M1c_FullM1 → M2a_BrainThrottle → M2b_SimBodyThrottle → M2c_FullM2`）：

### 3.1 同相错峰准入条件（由 `.NET 10` 后台 LOD 线程并行判定）
仅当 AI **同时满足** 以下全部条件时才允许进入 M2 错峰降频（默认步长 `M2SimStride = 3`，即 75–90 FPS 下仍维持 **25–30 Hz** 完整活世界巡逻）：
1. 处于 `T3_OffscreenOrOccluded`（近距 `<=30m`、主视锥可见、或开镜视锥内 AI **永不降频**）；
2. 距离主玩家 `>= 45 m`（防止墙后近距突脸 AI 反应迟滞）；
3. 非交战态（`!HaveEnemy && !IsUnderFire`）、非固定武器、存活；
4. 不在受击唤醒期（`ApplyShot` 3.5s）且不在听觉唤醒期（`SoundHeared(wasHeard=true)` 3.0s）。

### 3.2 三级单变量档位
1. **`M2a_BrainThrottle`**：
   - 在非步进帧跳过 T3 远距非交战 AI 的 `BotOwner.UpdateManual()` 与 `AICoreController.Update()` 对应 `AICoreAgent`；
   - 遇敌/受击/听到声音/进入视锥或近距时 **0 帧同帧唤醒**。
2. **`M2b_SimBodyThrottle`**（叠加在 M2a 之上，**同相位**）：
   - 在**与 M2a 完全相同的跳过帧**跳过 `LocalPlayer.ManualUpdate(ref float deltaTime, ...)` 与 `Player.ArmsUpdate(ref float deltaTime)`，累记 `PendingMoveDt` / `PendingArmsDt`；
   - 在步进帧或唤醒帧将累记 `dt`（安全钳制 `<= 0.12s`）一次灌回 `deltaTime`，保证真实步行速度、换弹时长、流血/体力结算 100% 不失真；
   - 跳过帧同步消除 `LateUpdate` 内 `ImpostorCharacterController.UpdateDelayedMoveLogic()` 与 `BifacialTransform.set_position()`，直接切断每帧千余个 AI 碰撞体标脏引发的 PhysX 连锁风暴。
3. **`M2c_FullM2`**（叠加在 M2b 之上）：
   - 落地基于 M0 Probe-A（已实证 `9.97x` 加速、`100%` 命中一致）的 **`AsyncVisionBatcher`**（`Allocator.Persistent` + `unsafe m_Buffer` + `NativeArray.GetSubArray` + `RaycastCommand.ScheduleBatch`）；
   - `RuntimeBehaviour.LateUpdate()` 在渲染并行窗口提交本帧 `>= 15m` 视觉射线批次，`Update()` 帧首回收结果（0 射线帧零开销）；
   - `< 15m` 近战交火、烟雾弹生效、草木穿透、目标位移 `> 1.2m`、首次发现或销毁的 `EntityId` 一律无条件回退原版同步 `Physics.Linecast`，确保交战判定零误差且削平多人混战 P99 / 1% Low 尖刺。
