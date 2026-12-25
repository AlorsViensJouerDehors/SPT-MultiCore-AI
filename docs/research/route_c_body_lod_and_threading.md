# 路线 C 基础调研报告：Unity 6 底层并行调优 + `EFT.Player` 肉体层多线程与原生休眠/剔除

> **调研来源**：Swarm 代理 `route-c-body`  
> **目标版本**：Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP / SPT 5.0.0）  
> **记录日期**：2026-12-25

---

## 1. 可行性评级：**黄绿灯（偏绿，高收益核心主战场）**

- **🟢 绿灯（立即可落地）**：Unity Job 线程与 OS 亲和性体检；`EFT.Player.EnabledAnimators` 位掩码分层裁剪（关远距 IK/Arms/Procedural）；跳过不可见 AI 的 `FBBIKUpdate`/`ArmsUpdate`/`UpdateTriggerColliderSearcher`；用 `CullingGroup` 或“主线程快照 + ThreadPool”并行计算主相机+开镜双视锥 LOD。
- **🟡 黄灯（高收益但须 PoC 验证副作用）**：接管原生 `LocalPlayer.botPlayerCulling`（`OfflinePlayerCulling`）与 `BotsCullingClientController`；`EFT.Player.Sleep(bool)` 与 `PlayerSpirit.Switch(bool)`；`BodyUpdate`/`HealthControllerUpdate` 累时降频；核查/调优 `Physics.autoSyncTransforms`。
- **🔴 红灯（不推荐）**：在 BepInEx IL2CPP 托管插件中强写自定义 Burst/`IJobParallelForTransform` 直接改骨骼 Transform（Il2CppInterop 跨边界注册 Job 反射极易崩溃，且 BSG 自身已实现 `LocalSceneIk` 批处理）；全局修改 `Physics.simulationMode`。

---

## 2. 引擎配置与已验证符号清单

### (A) 引擎版本与配置文件
- **Unity 版本**：`6000.5.7f1`（`UnityPlayer.dll` 实测）。
- **`EscapeFromTarkov_Data/boot.config`**：仅 7 行：`gfx-enable-gfx-jobs=1`、`gfx-threading-mode=6`、`gc-max-time-slice=3`、`wait-for-native-debugger=0`、`hdr-display-enabled=0`、`single-instance=`、`build-guid=...`。**未写死 `job-worker-count` 上限**。
- **隐性核数限制入口**：`GameSettingsGroup.SetAffinityToLogicalCores` → `GameSettingsController.ChangeProcessAffinity(bool)` → `EFT.Utilities.CpuAffinityHelper.SetAffinityToLogicalCoresEnabled(bool)`（Win32 `SetProcessAffinityMask`）。若开启“仅物理核心”，OS 亲和掩码会砍半逻辑核并挤压 Unity Job Worker 调度空间。

### (B) Unity 6 底层并行 / 动画 / 物理互操作 API（已验证全部存在）
- **`UnityEngine.CoreModule.dll`**：
  - `Unity.Jobs.LowLevel.Unsafe.JobsUtility`：`JobWorkerCount` (get/set)、`JobWorkerMaximumCount` (get)、`ResetJobWorkerCount()`、`SetJobQueueMaximumActiveThreadCount(int)`、`GetJobQueueWorkerThreadCount()`、`MaxJobThreadCount=128`。
  - `UnityEngine.Jobs.TransformAccessArray` / `TransformAccess` / `IJobParallelForTransform` / `IJobParallelForTransformExtensions`（含 `ScheduleReadOnly`）；`Unity.Jobs.IJobParallelFor` / `JobHandle`；`Unity.Collections.NativeArray<T>`。
  - `UnityEngine.CullingGroup`（原生 C++ 球体视锥+距离分级剔除：`SetBoundingSpheres`、`SetBoundingDistances`、`SetDistanceReferencePoint`、`IsVisible`、`GetDistance`、`QueryIndices`）、`LODGroup`、`SkinnedMeshRenderer.updateWhenOffscreen`。
- **`UnityEngine.AnimationModule.dll` & BSG 动画剔除**：
  - `Animator.cullingMode`（`AnimatorCullingMode`: `AlwaysAnimate=0, CullUpdateTransforms=1, CullCompletely=2`）、`Animator.updateMode`（`Normal=0, Fixed=1, UnscaledTime=2`）、`Animator.Update(float)`。
  - `FastAnimatorController.PlayableAnimator.dll`：`PlayableAnimator.Process(bool isVisible, float dt)`、`SetCuller(IPlayableAnimatorCuller)`；`Assembly-CSharp.dll` 实现类 `FastAnimatorSystem.PlayableAnimatorCuller`（原生按可见性与关键参数变化裁剪）。
- **`UnityEngine.PhysicsModule.dll`**：
  - `Physics.autoSyncTransforms` (get/set)、`Physics.simulationMode`（`FixedUpdate=0, Update=1, Script=2`）、`Physics.autoSimulation`、`Physics.Simulate(float)`、`Physics.SyncTransforms()`、`Physics.reuseCollisionCallbacks`。
  - 原生 C++ 异步批量查询：`RaycastCommand.ScheduleBatch(...)`、`OverlapSphereCommand.ScheduleBatch(...)`（注：经路线 A 深度验证 `OverlapSphereCommand` 为裁剪后合成 icall 委托，批处理应优先使用 `RaycastCommand`/`SpherecastCommand`）。
- **BSG 自身已用 Job 管线（`Assembly-CSharp.dll` 50+ Job）**：`ObservedCullingManager.ObservedCullingJob (IJob)`、`ObservedPlayerIkProcessJob (IJobParallelFor)`、`IkApplyWorldRotationPackedJob (IJobParallelForTransform)`、空间音频 `PropagationJob` 等。

### (C) `EFT.Player` 肉体生命周期与原生休眠/剔除符号（`Assembly-CSharp.dll`）
- **继承关系**：本地 PvE 中 Bot 为 **`EFT.LocalPlayer : EFT.Player`**（`LocalPlayer.Create(..., bool aiControl, EUpdateQueue, EUpdateMode arms, EUpdateMode body, ..., bool isBot)`）；联机远端为 `ClientPlayer : NetworkPlayer : Player`。
- **帧驱动链**：`GameWorldUnityTickListener` (`Update`/`FixedUpdate`/`LateUpdate`) → `GameWorld.DoWorldTick`/`PlayerTick`/`AfterPlayerTick`/`LateUpdateWorld`（`EPlayerTickOperation`: `MainQueue=0, OppositeQueue=1, AfterMainTick=2`）→ `EFT.Player`：
  - `UpdateTick()` / `FixedUpdate()` / `FixedUpdateTick()` / `AfterMainTick()` / `LateUpdate()`
  - `ComplexUpdate(EUpdateQueue queue, float deltaTime)` / `ComplexLateUpdate(EUpdateQueue queue, float deltaTime)`（`EUpdateQueue`: `Update=0, FixedUpdate=1, None=2`）
  - `ManualUpdate(float deltaTime, float? platformDeltaTime, int loop)`（`LocalPlayer` 覆写）
  - `BodyUpdate(float deltaTime, int loop)`（受 `BodyUpdateMode: EUpdateMode (Auto=0, Manual=1, None=2)` 控）
  - `ArmsUpdate(float deltaTime)` / `ArmsLateUpdate(float deltaTime)`（受 `ArmsUpdateMode` 控）
  - `FBBIKUpdate(float distance)`（受 `_fbbikCooldown`/`_turnOffFbbikAt` 控；且 1.3.5.1 新增静态批处理：`BeginLocalSceneIkBatchFrame` / `BeginLocalSceneIkLateUpdate` / `EnqueueLocalSceneIkPlayer(Player, float)` / `ExecuteLocalSceneIkBatch` / `ApplyLocalSceneIkPostBatch` / `EndLocalSceneIkLateUpdate`，使用 `NativeArray` 缓冲）
  - `MovementUpdate(float deltaTime)` / `HealthControllerUpdate(float deltaTime)` / `UpdateTriggerColliderSearcher(float deltaTime, bool isCloseToCamera)`（`LocalPlayer` 另有 `ToggleTriggerColliderSearcher(bool)`）
- **原生休眠 / 剔除 / 降级机制（4 套入口）**：
  1. `EFT.Player.Sleep(bool value)` + `PauseAllEffectsOnPlayer()` / `SwitchRenderer(bool)` + `AudioCullingMode` (`EAudioCullingMode`: `None=0, FullVirtualization=1`)。
  2. `EFT.Player.EnabledAnimators`（`EAnimatorMask`: `Thirdperson=1, Arms=2, Procedural=4, FBBIK=8, IK=16`）+ `UsedSimplifiedSkeleton` / `IsAiUseSimpleSkeleton()`。
  3. **`LocalPlayer.botPlayerCulling` (`OfflinePlayerCulling : BasePlayerCulling`)** + **`ObservedCullingManager`**（Job 视锥裁剪）+ **`BotsCulling`**（`SetForcedHidden(int, bool)`、`PlayerIdToForcedHidden`）& **`BotsCullingClientController`**（`Apply(int, bool)`、`Apply(HashSet<int>)`、`Reapply()`）+ `BotOwner.BotCullingState.ShouldBeInvisible`。其中 `BasePlayerCulling` 含 `EMode (Disabled=0, Hidden=1, Visible=2, Auto=3)`、`SetMode(EMode)`、`Hide()`、`Enable()`、`ManualUpdate(float)` 及 `CullingStateToggle`（内置 `TOGGLE_DEBOUNCE_TIME` 防抖与 `CheckBallistic(IBallisticsCalculator)` 弹道唤醒！）。
  4. **`EFT.PlayerSpirit`**（`Switch(bool toSpirit)`、`CanSwitchToSpirit()`、`BotOnlySetCollidersState(bool)`、`TranslateStateToPlayer()`）。

---

## 3. 多核+LOD 边界与主要风险点

- **多线程预处理边界**：主线程每帧开头提取 ~30 名 AI 位置/速度/状态 + 主相机与 `OpticCamera` 视锥平面到紧凑值数组 → 交由 `CullingGroup` 或后台线程池并行计算距离平方、双视锥可见性、滞回 LOD 档位（T0 近距全速 / T1 中距 / T2 远距或开镜可见 / T3 不可见远距）与错峰更新掩码；主线程仅消费结果执行低开销开关/降频。
- **主线程原生裁剪分工**：T2 保留渲染与 `Thirdperson` 动画与受击箱，通过 `EnabledAnimators` 剥离 `FBBIK|IK|Arms|Procedural`，关闭 `TriggerColliderSearcher`；T3 进一步联动 `OfflinePlayerCulling`/`BotsCulling`、跳过 `FBBIKUpdate`/`ArmsUpdate` 并对 `BodyUpdate`/`HealthControllerUpdate`/音频做累时降频。
- **核心风险点（避坑红线）**：
  1. **远距开镜狙击（PiP Optic）误剔除**：开镜启用独立 `OpticCamera`（`IOpticCameraManager.OnOpticEnabled/Disabled`）。若仅按主相机距离/视锥剔除，200m 开镜会看到隐身或滑步 AI。必须接入双视锥检测，命中开镜锥立即强制升回 T1/T2。
  2. **受击碰撞体（`_hitColliders`/`_armorPlateColliders`）与骨骼脱节**：`BodyPartCollider` 绑在骨骼节点下；不可禁用碰撞体本身，且从 T3 唤醒（开镜、弹道逼近 `CheckBallistic`、或 `ApplyShot`）时须强制刷新骨骼并确保 PhysX Transform 同步（尤其在 `Physics.autoSyncTransforms == false` 时），防止空枪/穿模。
  3. **累时与状态机漂移**：直接跳过 `ManualUpdate`/`BodyUpdate`/`HealthControllerUpdate` 不补 `deltaTime` 会导致移速变慢、流血停滞、换弹/卧倒状态卡死；`Player.Sleep(true)` 与 `PlayerSpirit.Switch(true)` 内部副作用须运行时实测，不可盲目对活跃巡逻 Bot 开启。
  4. **IL2CPP 自定义 Job 崩溃风险**：严禁在托管插件手写 `IJobParallelForTransform` 调 `JobsUtility.CreateJobReflectionData`；多线程计算限制在原生 BatchCommand、`CullingGroup` 与托管纯数据线程池/Native DLL。

---

## 4. 预期收益与最小 PoC 验证思路

- **预期收益**：针对实测 **`~9.2 ms/帧`**（29 AI 肉体层，占 AI 总账 55%），预计可回收 **`4.5 ~ 7.0 ms/帧`**（降耗 **50%~75%**）；配合大脑层优化，Interchange 29 AI 有望从 `42 FPS (24ms)` 提升至 **`85 ~ 110+ FPS`**。
- **最小 PoC 三步验证**：
  1. **PoC-1（只读探针 + 方法级拆账）**：进局打印 `JobsUtility.JobWorkerCount`/`MaximumCount`、`Physics.autoSyncTransforms`/`simulationMode`、OS Affinity Mask 及 AI `LocalPlayer` 的 `EnabledAnimators`/`BodyUpdateMode`/`botPlayerCulling?.Mode`/`UsedSimplifiedSkeleton` 默认值；用低开销 Stopwatch 拆出 `9.2ms` 中 `FBBIKUpdate`/`LocalSceneIk`/`BodyUpdate`/`ArmsUpdate`/`UpdateTriggerColliderSearcher`/`LateUpdate`/`FixedUpdateTick`/音频的真实占比。
  2. **PoC-2（`FREEZE ALL` 基线下单变量开关 A/B）**：固定 29 AI 大脑冻结（`16.6ms` 基线），分别验证：① `EnabledAnimators` 剥离 `FBBIK|IK|Arms|Procedural` + 跳过 `FBBIKUpdate`/`UpdateTriggerColliderSearcher`；② 触发原生 `botPlayerCulling.SetMode(Auto/Hidden)` 与 `BotsCullingClientController.Apply(id, true)`；③ 实测 `Player.Sleep(true)` 副作用边界，记录每项真实毫秒收益。
  3. **PoC-3（双视锥并行 LOD + 累时降频闭环）**：接入 `CullingGroup`/线程池并行算主相机 + `OpticCamera` 双视锥分级，远距 `BodyUpdate`/`HealthControllerUpdate` 累时降至 5~10Hz，专项回归测试 150~300m 开镜爆头命中判定、AI 交火唤醒与尸体布娃娃切换。
