# SPT 5.0 多核优化插件开发目标与实施路线图（M0 – M3）

> **制定日期**：2026-12-25  
> **目标平台**：Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP）+ SPT `5.0.0` + BepInEx `6.0.0-be.94` (`.NET 10.0.16`, CoreCLR)  
> **工程形态**：100% 纯 BepInEx 运行时插件（零修改游戏源文件、零修改 SPT 核心文件、16 GB RAM 友好、不粗暴冻死 AI 生态）

---

## 1. 四路前期调研横向结论汇总

| 路线 | 实证评级 | 核心结论 | 预期收益 | 最终决策 |
| :--- | :---: | :--- | :---: | :---: |
| **路线 A**：Unity Job 异步批量射线 | API 🟢 / ROI 🟡 | `RaycastCommand.ScheduleBatch` 与 `NativeArray<T>` 原生编译未裁剪；`LookSensor` 经 `AITaskManager` 分帧驱动，核心热点集中在 `EnemyPartVision` 两处 `Linecast` | `1.5 ~ 4.5 ms/帧` | **纳入 M2**（并作为 M3 掩体终验射线底座） |
| **路线 B**：DOD 快照 + 多核算力 / 寻路 | 纯 C# 🟡 / 外部 Detour 🔴 / 原生 `NavWorld` 🟡→🟢 | 托管环境为 **`.NET 10.0.16`**（AVX2 + Dynamic PGO），纯 C# 优于 Rust FFI；`NavMesh.CalculateTriangulation` 已裁剪，外部 Detour 死路；**发现 Unity 6 原生 `NavWorld` / `NavQueryBuffer`** | `1.5 ~ 3.0 ms/帧` | **纳入 M3**（砍掉外部 Detour，验证原生 `NavWorld`） |
| **路线 C**：Unity 6 并行 + `EFT.Player` 肉体层瘦身 | 🟢/🟡（最高优先级） | `boot.config` 未锁 Job 核数，但需排查 OS 亲和掩码；`LocalPlayer` 内置 4 套原生裁剪/休眠入口（含自带弹道唤醒的 `OfflinePlayerCulling`） | **`4.5 ~ 7.0 ms/帧`** | **纳入 M1（主战场优先落地）** |
| **路线 D**：双进程核拆分（Headless / 自研 Worker） | D1(16GB) 🔴 / D1(32GB+) 🟢 / D2 🔴 | 主场景 `30.7 GB` 烘焙在内置资产中，16GB 必爆；32GB+ 社区已有 Fika 3.0 + Headless 2.0；客户端无服务端代码，D2 自研 ROI 极低 | 32GB+ 可冲 `95~120+ FPS` | **明确剔除**（不重复造轮子） |

---

## 2. 必须遵守的 IL2CPP / Unity 6 架构红线

1. **严禁手写自定义托管 `IJob` / `IJobParallelForTransform`**：在 BepInEx IL2CPP 下跨越 Il2CppInterop 注册自定义 Job 反射（`CreateJobReflectionData`）极易触发原生崩溃。多线程只走两条合法高速通道：
   - **Unity 原生 C++ 批处理 API**：`RaycastCommand.ScheduleBatch`、`SpherecastCommand.ScheduleBatch`、`CullingGroup`、`NavWorld`/`NavQueryBuffer`；
   - **`.NET 10` 纯数据后台线程**：主线程拍 blittable `struct[]` 快照 → `ThreadPool`/`Parallel`（AVX2 SIMD，严禁访问任何 `Il2CppObjectBase` 或 Unity API）→ 主线程消费回写。
2. **绕过 `NativeArray<T>` 索引器 invoke 陷阱**：`NativeArray<T>` 在 Il2CppInterop 中为托管包装类，必须使用 `unsafe` 指针直接读写 `m_Buffer`。
3. **对齐 Unity 6 `RaycastHit` 48 字节内存布局**：`m_Collider` 在偏移 `+40` 处为 8 字节 `EntityId (UInt64 m_rawData)`，无侵入判空用 `m_rawData != 0`。
4. **双视锥与受击红线**：开镜狙击会启用独立 `OpticCamera`（`IOpticCameraManager`），任何肉体剔除/LOD 都必须同时检测主相机与开镜视锥，且**严禁禁用受击碰撞体**（`_hitColliders` / `_armorPlateColliders`）。

---

## 3. 分阶段开发目标与里程碑（M0 – M3）

坚持 **“单变量上机验证 + 每里程碑 Git 提交”** 原则，禁止一口气堆叠全部补丁再联调。

### M0：闭环 Profiler + 引擎多核体检 + 双 API 冒烟探针
**目标**：在写任何优化补丁之前，拿到 100% 闭环的实机耗时账本与底层多核 API 实证。
- **工程骨架**：
  - 独立 `.NET 10` (`net10.0`, `AllowUnsafeBlocks=true`) BepInEx 6 IL2CPP 插件工程，编译输出单 DLL 到 `BepInEx\plugins\SPTMultiCoreAI\`；
  - 支持热键实时开关各模块（保留与 `MyAILimit` 一致的实时 A/B 体验）。
- **闭环 Profiler**：
  - 低开销 `Stopwatch`（每 120 帧汇总日志 + 简明 HUD 覆层），精确拆账 `16.6 ms`：
    - 大脑与感知侧：`BotsController.UpdateByUnity`、`AITaskManager.Update`、`LookSensor.UpdateLook`、`EnemyPartVision.DoCastAndCacheObstacles`、`EnemyPartVision.CheckCanShoot`、`BotOwner.UpdateManual`、掩体搜索（`CoverPointMaster`）、寻路（`BotPathFinderCorePoints`）、`BotsConnections`；
    - 肉体侧：`FBBIKUpdate` / `LocalSceneIk`、`BodyUpdate`、`ArmsUpdate`、`MovementUpdate`、`HealthControllerUpdate`、`UpdateTriggerColliderSearcher`、`LateUpdate`、`FixedUpdateTick`；
    - **总账闭环**：计算 `原生 C++ 引擎黑盒耗时 = (当前帧耗时 - 无 AI 基线) - 已打点托管耗时之和`。
- **引擎多核体检**：
  - 进局自动打印：`JobsUtility.JobWorkerCount` / `JobWorkerMaximumCount`、当前进程 Win32 CPU 亲和掩码、`Physics.autoSyncTransforms` / `simulationMode`、以及 AI `LocalPlayer` 默认的 `EnabledAnimators` / `BodyUpdateMode` / `botPlayerCulling?.Mode` / `UsedSimplifiedSkeleton`。
- **双 API 运行时冒烟测试（热键手动触发）**：
  1. **Probe-A**：`Allocator.Persistent` 池分配 256 条 `RaycastCommand`，`unsafe` 读写 `m_Buffer` → `ScheduleBatch` + `ScheduleBatchedJobs()` → 校验 `RaycastHit.m_Collider.m_rawData` 与同步 `Physics.Linecast` 100% 一致且零内存泄漏；
  2. **Probe-B**：测试 `Unity.AI.Navigation.LowLevel.NavWorld.GetDefaultWorld()` + `NavQueryBuffer` icall 是否非空并跑通一次异步寻路查询。
- **M0 验收标准**：Interchange 29 AI 实机跑通无报错，输出完整毫秒占比饼图与 Probe-A/B 通过日志，正式确定 M1~M3 优先级权重。

---

### M1：路线 C 落地 — 肉体层双视锥并行 LOD + 原生裁剪（主战场，预期省 `4.5 ~ 7.0 ms`）
**目标**：直击占总 AI 开销约 55%（`~9.2 ms`）的 `EFT.LocalPlayer` 肉体层，同时保证开镜狙击、受击与交火唤醒零穿模、零空枪。
- **核心模块**：
  1. **核亲和性与 Job Worker 体检修正**（可选开关）：若检测到逻辑核亲和性被锁半核导致 Job Worker 饥饿，提供安全配置释放多核调度空间。
  2. **双视锥多线程 LOD 调度器**：
     - 主线程每帧开头提取全部活跃 AI 的 `(id, pos, vel, isInCombat, isVisible)` 与 **主相机 + `OpticCamera` 双视锥平面** 到紧凑值数组；
     - 交由 `.NET 10 ThreadPool`（或原生 `CullingGroup`）并行计算距离平方、双视锥可见性、带滞回防抖（Hysteresis）的四档 LOD（`T0/T1/T2/T3`）及错峰轮转掩码。
  3. **主线程分层原生执行**：
     - **`T0 / T1`（近中距或进入开镜视锥）**：全量原生更新；
     - **`T2`（远距可见）**：通过 `EnabledAnimators` 剥离 `FBBIK | IK | Arms | Procedural`（保留 `Thirdperson` 动画与全部受击箱），关闭 `TriggerColliderSearcher`；
     - **`T3`（远距不可见）**：联动原生 `LocalPlayer.botPlayerCulling`（`OfflinePlayerCulling`，保留其原生 `CheckBallistic` 弹道唤醒）/ `BotsCullingClientController` + 跳过 `FBBIKUpdate`/`ArmsUpdate` + 对 `BodyUpdate`/`HealthControllerUpdate`/音频做 **累时补偿降频（5~10Hz）**；一旦进入开镜视锥、靠近或受击，同帧立即升档并同步骨骼。
- **M1 验收标准**：
  - Interchange 29 AI（全活跃，不冻大脑）帧率显著跃升（目标由 `42 FPS → 60 ~ 75+ FPS`）；
  - 专项回归通过：150~300m 高倍镜狙击爆头/穿甲命中正常、AI 巡逻/开门/中弹布娃娃切换无异常、连玩完整一局无崩溃与内存泄漏。

---

### M2：路线 A 落地 — 原生 Unity Job System 异步批量物理射线管线（预期省 `1.5 ~ 4.5 ms`）
**目标**：根据 M0 实测热点，将 AI 视觉/射击/掩体同步射线卸载到 Unity 原生 C++ PhysX Worker Threads。
- **核心模块**：
  1. **零开销原生批处理池**：基于 `Allocator.Persistent` 双缓冲池管理 `NativeArray<RaycastCommand>` 与 `NativeArray<RaycastHit>`，全路径采用 `unsafe m_Buffer` 指针操作（零 Il2CppInterop 逐元素 invoke），场景卸载/撤离自动 `Complete()` + `Dispose()`。
  2. **安全对齐语义**：`Linecast` 转 `RaycastCommand` 时手动防零距归一化，严格使用 16B `QueryParameters` 对齐 `layerMask` / `QueryTriggerInteraction` / `hitBackfaces`。
  3. **分级异步接入**：
     - 近距（如 `<15m`）或强交战对象保持同步直通，确保贴脸对枪零滞后；
     - 中远距对象在 `UpdateByUnity` 前置批量收集 `(bot, enemy, part, origin, target, mask)`（缓存随机局部采样点，避免穿透几何错位）派发 `ScheduleBatch` + `ScheduleBatchedJobs()`，在同帧尾部或下一帧回填 `EnemyPartVision.DoCastAndCacheObstacles` / `CheckCanShoot` 缓存；
     - 跨帧遇到已销毁 Collider（`m_rawData != 0 && hit.collider == null`）自动安全回退同步射线。
- **M2 验收标准**：
  - M0 Profiler 中主线程物理射线耗时大幅下降（目标 `<0.3 ms/帧`）；
  - AI 索敌、隔烟/隔草视觉判定、穿墙防作弊表现与原版一致，无“变瞎”或“透视”回归。

---

### M3：路线 B 落地 — `.NET 10` 快照并行算力 + 原生 `NavWorld` 异步寻路（预期再省 `1.5 ~ 3.0 ms`）
**目标**：将 AI 大脑中纯数学/图搜索与非紧急寻路彻底搬离主线程，与 M1/M2 合流达成完整多核加速闭环。
- **核心模块**：
  1. **静态 + 热态双快照引擎**：
     - 进图一次性将 `AICoversData`（掩体点坐标/掩体等级/朝向/邻接边与体素网格）抽取为只读紧凑 blittable `struct[]` 静态快照；
     - 每帧主线程 `<0.05 ms` 同步 29 AI + 玩家位置/朝向/占用位图至后台缓冲区。
  2. **`.NET 10` 多核并行算子**：
     - 后台 `ThreadPool` + AVX2 SIMD 并行计算 `BotsConnections` $O(N^2)$ 成对距离矩阵、掩体几何 Top-K 粗筛（候选掩体终验射线交由 M2 异步射线池批算）、`BotCalcGoal` 目标权重评估，主线程消费结果。
  3. **原生 Unity 6 `NavWorld` 异步寻路（条件启用，取决于 M0 Probe-B 结果）**：
     - 若 Probe-B 验证 `NavWorld` / `NavQueryBuffer` icall 可用，将中远距非紧急巡逻/转移寻路改造为多核非阻塞 `Begin/Continue/EndFindPath`，自动同步 `NavMeshDoorLink` 动态门切割并抹平寻路帧时间尖刺。
- **M3 验收标准**：
  - Interchange 29 AI（完整活世界，全 AI 活跃）总 AI 主线程账单从 `16.6 ms` 压至 **`4 ~ 6 ms`**，实测帧率达到 **`80 ~ 105+ FPS`**；
  - 内存增量控制在 `<100 MB`，16 GB RAM 稳定流畅，与主流 SPT 5.0 生态兼容，支持独立开关各子系统便于排障。
