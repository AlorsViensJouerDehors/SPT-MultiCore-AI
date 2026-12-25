# 路线 A 基础调研报告：Unity Job System 异步批量物理射线（`RaycastCommand.ScheduleBatch`）

> **调研来源**：Swarm 代理 `route-a-raycast`  
> **目标版本**：Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP Metadata v106 / SPT 5.0.0）  
> **记录日期**：2026-12-25

---

## 1. 可行性评级

- **底层 IL2CPP API 可用性**：🟢 **绿灯（完全原生可用，无泛型裁剪）**  
  EFT `1.3.5.1.48982`（Unity `6000.5.7f1`，IL2CPP Metadata v106）自身已在 `Assembly-CSharp.dll` 与 `PerfectCulling.Runtime.dll` 中编译并重度使用 `RaycastCommand.ScheduleBatch`、`SpherecastCommand.ScheduleBatch` 及对应的 `NativeArray<T>` 泛型实例。
- **路线 A 整体工程优先级 / ROI**：🟡 **黄灯（技术可行但须先经 Phase 0 Profiler 量化占比）**  
  实证发现 `LookSensor` **已被 BSG 通过 `AITaskManager.AIRegularTaskGroup` 分帧轮询**，且 `1.3.5.1` 的植被穿透与烟雾检测已改为解析几何（`SphereIntersectionLength` / `DoesSegmentIntersectSphere`）而非二次反向射线；核心感知射线高度集中在 `EnemyPartVision` 的两处 `Physics.Linecast`。因此必须先实测其在 29 AI 总账（`16.6ms`）中的真实毫秒占比，再决定是否优先全量改造。

---

## 2. 已验证的关键程序集与符号清单（`Mono.Cecil` + `LibCpp2IL` / `GameAssembly.dll` 实证）

### (A) Unity 6 + IL2CPP 批量射线与 Job API

1. **`UnityEngine.PhysicsModule.dll`**（`RaycastCommand` / `SpherecastCommand` 均为 `ExplicitLayout` Blittable 结构体，方法经 `GameAssembly.dll` 原生编译非裁剪）：
   - `UnityEngine.RaycastCommand`（**52 字节**：`Vector3 _from@0`, `Vector3 _direction@12`, `PhysicsScene _physicsScene@24`, `float _distance@32`, `QueryParameters queryParameters@36`）
     - `static JobHandle ScheduleBatch(NativeArray<RaycastCommand> commands, NativeArray<RaycastHit> results, int minCommandsPerJob, int maxHits, JobHandle dependsOn)`（`VA=0x1855DA790`）
     - `static JobHandle ScheduleBatch(NativeArray<RaycastCommand>, NativeArray<RaycastHit>, int minCommandsPerJob, JobHandle dependsOn)`（`VA=0x1855DAAE0`）
     - `ctor(Vector3 from, Vector3 direction, QueryParameters queryParameters, float distance)` 及带 `PhysicsScene` 重载
   - `UnityEngine.SpherecastCommand`（`ExplicitLayout` Blittable）：`ScheduleBatch(...)` 两重载均原生存在（`VA=0x1855DAE10`/`0x1855DB160`）。
   - `UnityEngine.QueryParameters`（**16 字节**：`int layerMask@0`, `bool hitMultipleFaces@4`, `QueryTriggerInteraction hitTriggers@8`, `bool hitBackfaces@12`；含 `get_Default()`）。
   - `UnityEngine.PhysicsScene`（**8 字节**：`int m_index@0`, `int m_version@4`；`Physics.defaultPhysicsScene` / `PhysicsScene.GetDefaultScene()`）。
   - `UnityEngine.RaycastHit`（**48 字节 — Unity 6 关键变更！**：`m_Point@0`, `m_Normal@12`, `m_FaceID@24`, `m_Distance@28`, `m_UV@32`, **`EntityId m_Collider@40`（8 字节 `UInt64 m_rawData`）**）。
   - *对比注记*：`BoxcastCommand` / `CapsulecastCommand` / `OverlapSphereCommand` / `OverlapBoxCommand` / `ClosestPointCommand` 在原包中被裁剪（`SequentialLayout` + Il2CppInterop 合成的 `ResolveICall` 委托），且 `NativeArray<ColliderHit>` 无具象编译实例，慎用。
2. **`UnityEngine.CoreModule.dll` & `GameAssembly.dll` 具象泛型实证**：
   - `Unity.Jobs.JobHandle`（Blittable `ExplicitLayout`：`Complete()`、`IsCompleted`、`ScheduleBatchedJobs()`、`CombineDependencies(...)`、`CompleteAll(...)`）。
   - `Unity.Collections.Allocator`（`Temp`/`TempJob`/`Persistent`）、`NativeArrayOptions`（`UninitializedMemory`/`ClearMemory`）。
   - `Unity.Collections.NativeArray<T>` & `BatchQueryJobStruct<T>`：**已实证 `GameAssembly.dll` 中存在完整具象编译方法**（`..ctor`/`Allocate`/`get_Item`/`set_Item`/`Dispose`/`GetSubArray`/`AsSpan`/`GetUnsafeBufferPointerWithoutChecks`），覆盖 `RaycastCommand`、`RaycastHit`、`SpherecastCommand`、`JobHandle`；且 `BatchQueryJobStruct<BatchQueryJob<RaycastCommand, RaycastHit>>.Initialize`（`VA=0x183E52180`）原生就绪。
3. **EFT 内置现成异步射线参考实现（`Assembly-CSharp.dll`）**：
   - `AsyncRaycastsBatchManager`（`BatchData.ExecuteBatch` 调 `RaycastCommand.ScheduleBatch` + `CheckCompleteBatch`）、`RaycastJobs.RaycastAllCommand`（多命中迭代 Job 链）、`Audio.SpatialSystem.AsyncRaycaster`。

### (B) EFT 1.3.5.1 AI 感知与全量 AI 物理射线入口（反汇编 `GameAssembly.dll` 调用链实证）

- **核心视觉调度链（重要发现：`LookSensor` 不在 `BotOwner.UpdateManual` 内！）**：
  - `LookSensor.Activate()` → `AITaskManager.RegisterRegularTask(EAITaskGroupType.LookSensor, this)`
  - `BotsController.UpdateByUnity()` → `AITaskManager.Update()` → `AIRegularTaskGroup.UpdateGroup(LookSensor)`（带 `DefaultUpdatePeriod`/`AverageTaskCount`/`MaxUpdatePeriod`/`_lastHandledIndex` 轮转分帧）→ `LookSensor.IAITaskUpdatable.AIPeriodicUpdate(dt)` → `LookSensor.UpdateLook(dt)` → `LookSensor.CheckAllEnemies(LookAllData, dt)` → `EnemyInfo.CheckLookEnemy(LookAllData, dt)`。
  - **对前置 16.6ms 拆账的修正意义**：前置实测跳过 `BotOwner.UpdateManual()` 省下的 `~7.4ms` **并未跳过 `AITaskManager.Update()`**，`LookSensor` 射线耗时实际上落在了剩余的 `~9.2ms` 账单里（与 `EFT.Player` 肉体层混在一起）。
- **视觉多部位与障碍物逻辑**：
  - `EnemyInfo.CheckLookEnemy` 内置距离部位 LOD（`SetFarParts`/`SetMiddleParts`/`SetCloseParts`），先测主部位再遍历 `AllActiveParts`（`HashSet<BodyPartType>`），每部位顺序调 `EnemyPartVision.CalculatePartVisibility` + `EnemyPartVision.CheckCanShoot`；先过 `LookSensor.IsPointInVisibleSector` 视锥预筛。
  - **两处核心同步射线**：
    1. `EnemyPartVision.DoCastAndCacheObstacles`：**仅 1 次 `Physics.Linecast(origin, target, out RaycastHit, lookSensorMask, QueryTriggerInteraction)`**；烟雾走纯解析 `BotsSmokesVisionSystem.IsRayIntersectAnySmoke`（体素+球相交）；障碍分类缓存到 `BotsController.AILayerLookObstaclesCache`（`ELookObstacleType`: `None/Tree/Grass/Smoke`）；植被穿透 `CalculatePenetration` 直接取命中 `SphereCollider` 做解析 `SphereIntersectionLength`（无二次反向射线）。
    2. `EnemyPartVision.CheckCanShoot`：**1 次 `Physics.Linecast(shootStartPos, randomPartPoint, out RaycastHit, shootMask, QueryTriggerInteraction)`**（从枪口到 `BodyPartCollider.GetRandomPointToCastLocal` 采样点，受 `checkOnlyIfVisible` 门控）。
- **听觉与其他 AI 物理射线（全量扫描共 31 个 AI 方法直接调 `Physics.*`）**：
  - `BotHearingSensor.CheckSoundDirection`：事件驱动 `Physics.Raycast`（仅发声时触发，非每帧热点）。
  - `LookSensor.CheckLookSimple`（`Raycast`）、`ShootData.GetHittedPlayer`（`Linecast` + `SphereCastNonAlloc`）、`BotFriendChecker.ManualUpdate`（`Linecast`）、掩体射线 `CoverFindLibrary.CheckCanShotHide` / `CoverPointMasterHelper.CheckPointOnShootHide` / `AIUtility.*`（`Raycast`，可与路线 B 掩体粗筛合流批量化）、`BotMover.CastFromPos`（`Raycast`）。

---

## 3. 核心暗坑与限制

1. **Il2CppInterop `NativeArray<T>` 包装器开销陷阱**：`NativeArray<T>` 在互操作层继承 `Il2CppSystem.ValueType`（`IsValueType=False`，托管引用类），直接循环读写 `arr[i]` 会逐元素触发 `il2cpp_runtime_invoke` + 装箱/拆箱。**正确做法**：利用 `RaycastCommand`(52B) / `RaycastHit`(48B) 是真 Blittable 结构体，直接读取 `commands.m_Buffer` / `results.m_Buffer` 原生指针（零 invoke），用 `unsafe` 指针整批写入/读取。
2. **Unity 6 `RaycastHit` 布局变更（48B + 8 字节 `EntityId`）**：切勿沿用 Unity 2022 的 44B / `int` 偏移假设；无侵入判断是否命中直接读 `hit.m_Collider.m_rawData != 0`（零 invoke），仅在真正命中障碍物分类时再调 `hit.collider` 解封。
3. **`Linecast` 转 `RaycastCommand` 的参数与语义对齐**：须手动归一化 `dir = (end - start) / dist`（防 `dist < 1e-5f` 除零），且必须用 `QueryParameters` 显式对齐 `QueryTriggerInteraction` 与 `hitBackfaces`（EFT 植被/树冠触发器敏感，旧 5 参构造会丢失 trigger 语义）。
4. **生命周期与安全红线**：跨帧管线必须使用 **`Allocator.Persistent` 双缓冲复用池**（严禁用 `TempJob` 防卡顿超 4 帧报错）；`ScheduleBatch` 后须调 `JobHandle.ScheduleBatchedJobs()` 立即唤醒 Worker；场景销毁/撤离前必须 `Complete()` 并 `Dispose()`；且不可在托管 Mod 中定义新的自定义 `IJob` struct（仅限使用 Unity 原生 C++ `ScheduleBatch`）。
5. **1 帧延迟改造的耦合边界风险**：
   - `LookSensor.UpdateLook` → `CheckLookEnemy` → `DoCastAndCacheObstacles` → `ProcessVisionObstacles` → `UpdateVisibility` → `CheckCanShoot` → `CalcGoal` 是强同步拉取链，不能只靠简单拦截 `DoCastAndCacheObstacles` 而不解耦上下文。
   - `GetPartRaycastTarget` 含随机局部采样（`GetRandomPointToCastLocal`），第 N 帧预采的 `(sensorOrigin, targetPos)` 必须缓存并在第 N+1 帧透传给 `ProcessVisionObstacles`/`CalculatePenetration`，否则球体穿透几何会错位。
   - 近距交战（如 `<15m` 探头对枪）1 帧延迟（~10~16ms）可能有轻微体感滞后，且跨帧可能遇到已销毁 Collider（需判 `m_rawData != 0 && hit.collider == null` 安全回退）；策略上可采用**近距/交战同步直通 + 中远距异步批处理**，或在**同帧 Early Update 派发、Late Update / UpdateByUnity 尾部回收**（0 帧延迟，与 `Player.UpdateTick` 并行重叠）。

---

## 4. 预期收益与最小 PoC 验证思路

- **预期收益**：  
  视 Phase 0 实测而定：若 29 AI 下 `EnemyPartVision.DoCastAndCacheObstacles` + `CheckCanShoot` + 掩体/友军射线合计达 `2 ~ 5 ms/帧`，批处理卸载至闲置核心可把主线程射线耗时压至 `<0.3 ms/帧`（主线程净赚 **`1.5 ~ 4.5 ms/帧`**），且可作为**路线 B 掩体搜索去耦 PhysX 的共同底座**；若实测 `AITaskManager` 已把 `LookSensor` 压在 `<1 ms/帧`，则单做路线 A 收益有限，应排在路线 C（肉体层 `9.2ms`）之后。
- **最小 PoC 三步验证**：
  1. **PoC-0（先打点定量，立决优先级）**：Stopwatch 统计每 120 帧下 `AITaskManager.Update`、`LookSensor.UpdateLook`、`EnemyPartVision.DoCastAndCacheObstacles`、`EnemyPartVision.CheckCanShoot` 及 `CoverFindLibrary.CheckCanShotHide` 的真实调用次数与主线程总耗时（ms/帧）。
  2. **PoC-1（15 分钟最小 API 冒烟测试）**：进局分配 `Persistent` 池 `NativeArray<RaycastCommand>(256)` + `NativeArray<RaycastHit>(256)`，用 `unsafe` 指针写入 256 条测试射线，`ScheduleBatch(..., minCommandsPerJob: 8)` + `ScheduleBatchedJobs()` → 下一帧 `Complete()` 校验 `m_Collider.m_rawData` 与同步 `Physics.Linecast` 结果 100% 一致、无内存泄漏与崩溃。
  3. **PoC-2（最小闭环预计算缓存）**：针对中远距（`>15m`）活跃 Bot，在 `UpdateByUnity` 前置收集下一批待检 `(bot, enemy, part, origin, target, mask)` 打包 `ScheduleBatch`，下一帧在 `DoCastAndCacheObstacles` 命中预计算缓存直接填充 `BotToTargetHit` 与 `_botToTargetLineOfSight`（未命中/近距回退原同步 `Linecast`），实测零 AI 失明/穿墙回归与帧时间降幅。
