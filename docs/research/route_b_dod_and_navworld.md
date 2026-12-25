# 路线 B 基础调研报告：DOD 快照 + 后台多线程算力引擎 & 独立寻路

> **调研来源**：Swarm 代理 `route-b-dod`  
> **目标版本**：Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / BepInEx 6 + `.NET 10.0.16` / SPT 5.0.0）  
> **记录日期**：2026-12-25

---

## 1. 可行性评级

- **DOD 静态/热态快照 + 纯 C# (`.NET 10`) 后台多线程（掩体粗筛/图遍历/距离矩阵/目标打分）**：🟡 **黄灯**  
  静态掩体/体素图常驻内存、运行时为 `.NET 10` 算力充沛，但掩体终验耦合 PhysX 射线且大脑层 `7.4ms` 中纯数学真实占比待 Profiler 量化。
- **独立 C++/Rust Recast/Detour 外部寻路**：🔴 **红灯（不推荐）**  
  `NavMesh.CalculateTriangulation` / `Triangulate` 已被 IL2CPP 裁剪，且 EFT 大量使用动态门/区域 `NavMeshObstacle` 实时切割，外部重烘焙 + 镜像 `dtTileCache` 维护代价极高且易与原版寻路错位导致卡死。
- **意外高价值替代方案（Unity 6 原生低层多线程寻路）**：🟡→🟢 **潜力项**  
  `UnityEngine.AIModule.dll` 保留了 `Unity.AI.Navigation.LowLevel.NavWorld` + `NavQueryBuffer` 及 `UnityEngine.Experimental.AI.NavMeshQuery`（且 `UnityPlayer.dll` 已验证存在 `NavMeshQuery`/`NavQueryBuffer` 符号），若运行时 `ResolveICall` 验证通过，可直接零导出、自动同步动态门切割地并行跑 Unity 内部 C++ Detour。

---

## 2. AI 大脑可并行子模块拆分与已验证符号（`Assembly-CSharp.dll`）

- **调度入口**：
  - `EFT.BotsController`（`UpdateByUnity`、`MeasureUpdateStep`、`Bots`、`AICoreController`、`AITaskManager`、`BotsConnections _connections`、`AICoversData _coversData`、`NavMeshCutController CutController`）
  - `EFT.BotOwner` → `StandartBotBrain` → `AICoreAgent<BotLogicDecision>` → `BaseBrain : AICoreStrategy<BotLogicDecision>` → `AICoreLayer<BotLogicDecision>`
- **✅ 纯内存/数学/图计算（可拍 blittable 快照放后台线程）**：
  1. **掩体图遍历与几何权重打分**：`AICoversData`（`Points: List<GroupPoint>`、`Voxels: AIVoxelesData`、`Pathes`/`Ways`）、`NavGraphVoxelSimple`、`GroupPoint`（静态字段占绝大部：`_position`/`FirePosition`/`AltPosition`/`WallDirection`/`CoverLevel`/`DefenceInfo`/`LeftBorderLight`/`RightBorderLight`/`ConnectionGroup`/`NeighbourhoodsWaysIds`/`PlaceId`/`CorePointId`；动态态仅 `GroupPointInaGame` 的 `OwnerId`/`IsSpotted`/`_block`）、`CoverSearchData`（`CalcPowerPoint`/`PowerDistToBot`/`CalcCoef`/`CalcDist`）、`CoverFindGraphSearchData`（图遍历）、`CoverFindLibrary.IsPointBehindEnemy` / `CheckCanOnlyHide(useRaycast=false)`。
  2. **层级粗图/中层图寻路**：`AStarCorePathFinder.FindPath(AICorePoint, AICorePoint)`、`BotPathFinderCorePoints.FindPathOfCores`（基于静态 `AICorePointHolder`）、`AIMiddleGraphContainer`（`MiddleGraphPoint`/`MiddleGraphWay`）+ `BotMoveByMiddleGraph`、`NavGraphContainer` / `NavGraphWayAstar`。
  3. **成对距离矩阵与目标/避障打分**：`BotsConnections` + `BotsPairData`（`UpdateDist`/`GetClosest`，$O(N^2)$）、`BotEnemyChooser`（`CalcWeight`/`BetterEnemy`）、`BotCalcGoal`（`CalculateCoef`/`FindMinIndex`/`CalcPosition2Search`）、`BotLocalAvoidance`、`BotFriendChecker`、`BotVoxelesPersonalData`（坐标→体素索引）。
- **❌ 强耦合 Unity 主线程 API（不可直接放 .NET 后台线程）**：
  1. **PhysX 射线**：`LookSensor`、`CustomNavigationPoint.CanIHide(..., useRaycast:true)`、`CanShootToTargetCast`、`CoverFindLibrary.CheckCanShotHide/CheckCanOnlyShoot`、`BotMover.PhysicsRaycast/CastFromPos`。
  2. **同步 NavMesh**：`BotPathFinderCorePoints.FindPath`、`BotPathController`（复用 5 个 `NavMeshPath`：`path1..path2_2`）、`BotMover.SetPlayerToNavMesh/FindSamplePoint/NavMeshLinker`。
  3. **Transform / 表现写入**：`BotMover.MovePlayer/Teleport`、`BotSteering.Steering`（操作 `BifacialTransform`/`Player`）、`BotDoorOpener`、`BotWeaponManager`/`ShootData`/`AimingManager`。

---

## 3. 掩体快照与 NavMesh 卸载深度核查

- **掩体/体素快照**：`AICoversData` 在对局初始化（`RestoreData`/`InitForGamePoints`）后常驻内存。可**进图一次性构建只读紧凑静态图快照**，每帧主线程仅拷贝 29 Bot + 玩家状态及掩体占用/暴露位图（几 KB 级），快照同步成本极低（预计 `<0.05ms`）。
- **`UnityEngine.AIModule.dll` 实证**：
  - 原生未裁剪（`NativeMethodInfoPtr`）：`NavMesh.CalculatePath`、`NavMesh.SamplePosition`、`NavMeshPath.GetCornersNonAlloc`、`NavMeshObstacle`、`NavMeshBuilder`。
  - **已裁剪不可用**：`NavMesh.CalculateTriangulation()` 与 `NavMeshTriangulation` **完全不存在**；`NavMesh.Triangulate` 反编译 IL 直接抛 `NotSupportedException("... was stripped from this game")`（尽管 `UnityPlayer.dll` 残存 `AI::NavMeshTriangulationProxy` 字符串）。
  - **动态切割强依赖**：实证 `NavMeshDoorLink`（每扇门 3 个动态 `NavMeshObstacle`：`Carver_Opened/Breached/Closed`）、`NavMeshCutElement`、`TrainNavMeshCutter`、`BotZoneNavMeshCutter`，外部 Detour 必须同步 `dtTileCache`，复杂度失控。
  - **原生多线程替代**：`NavWorld` / `NavQueryBuffer` 与 `NavMeshWorld` / `NavMeshQuery` 完整存在（通过 Il2CppInterop unstripper 的 `ResolveICall` 委托绑定，`UnityPlayer.dll` 偏移 `0x1D265C0`/`0x1D265D0` 已检出对应原生符号），支持 `BeginFindPath`/`ContinueFindPath`/`EndFindPath`/`GetResultFromFindPath`/`Raycast`/`GetEdgesAndNeighbors`，需实机 PoC 确认 icall 解析非空。

---

## 4. 运行时与 FFI 边界实证（`dotnet` 目录）

- **托管运行时**：`BepInEx 6.0.0-be.94 (IL2CPP)` + `Il2CppInterop.Runtime 1.6.26` + **`.NET 10.0.16` (`net10.0`, CoreCLR)**，内置完整 `System.Runtime.Intrinsics`（AVX2 SIMD）、`System.Threading.Tasks.Parallel`、`ThreadPool`、`Channels`、`System.Runtime.InteropServices`。
- **纯 C# (`.NET 10`) vs Native Rust/C++ DLL (P/Invoke)**：
  - **首选纯 C# (`.NET 10`)**：Dynamic PGO + AVX2 SIMD 下 29 AI 的纯数学/图遍历算力仅 `~0.05~0.3ms`，与 Rust 差距可忽略；真正耗时在主线程跨 Il2CppInterop 读对象拍快照，Rust 无法绕过。纯 C# 零 P/Invoke 封送、零跨语言编译维护负担。
  - **仅在引入重型原生库**（如独立 C++ Detour/BVH）且单次批算 `≥0.2~0.5ms` 时才考虑 Rust/C++ FFI。
  - **硬安全边界**：未 attach 的 .NET 后台线程严禁访问任何 `Il2CppObjectBase` / Unity API，必须坚持 `主线程拍 blittable struct[] 快照 → 后台纯值类型计算 → 主线程回写消费`。

---

## 5. 最大耦合阻塞点

1. **纯数学耗时占比未量化**：大脑 `7.4ms` 混杂射线/寻路/掩体/行为树，且路线 B 完全不触及占 55% 的 `9.2ms` 肉体层。
2. **掩体搜索与 PhysX 紧耦合**：`CoverFindGraphSearchData` 中途同步调用 `CanIHide(useRaycast)` / `CanShootToTargetCast`，不联合路线 A（`RaycastCommand.ScheduleBatch`）只能把粗筛并行化，无法彻底移除掩体主线程射线。
3. **同步契约改异步管线的侵入性**：原版 `AICoreLayer` 同帧同步索取掩体与路径，改后台计算需改造为“1 帧异步预计算/请求-回写”模型并处理 `GroupPointInaGame` 抢占与状态过期。

---

## 6. 预期收益与最小 PoC 验证思路

- **预期收益**：单独落地路线 B（纯数学快照多线程 + 原生 `NavWorld` 异步寻路）预计回收 **`~1.5 ~ 3.0 ms/帧`**（视大脑细项 Profiler 而定）；与路线 A（异步射线）合流后，方有望将大脑层 `7.4ms` 压至 `~1~2ms`。
- **最小 PoC 三步走**：
  1. **PoC-0（先量化大脑分账）**：挂钩 `BotsController.MeasureUpdateStep`、`AICoreAgent.MeasureStep`、`CoverPointMaster.GetCoverPointMain`、`BotPathFinderCorePoints.CalculatePathFull`、`BotsConnections.ManualUpdate`、`BotCalcGoal.CalcGoalForBot`，拿到 29 AI 下纯数学/掩体/寻路的真实 ms 占比。
  2. **PoC-1（10 行测 Unity 6 `NavWorld` icall）**：进局测试 `NavWorld.GetDefaultWorld()` + `new NavQueryBuffer(world, Allocator.Persistent, 1024)` + `MapLocation` + `Begin/Continue/EndFindPath` 是否成功解析并跑通多线程寻路。
  3. **PoC-2（静态快照 + `.NET 10` 后台线程基准）**：进局提取 `AICoversData.Points` 为平坦 `struct[]` 静态快照，每帧主线程拷贝 29 Bot 坐标给 `ThreadPool` 并行算距离矩阵 + 掩体几何 Top-K，实测主线程快照开销（目标 `<0.05ms`）与稳定性。
