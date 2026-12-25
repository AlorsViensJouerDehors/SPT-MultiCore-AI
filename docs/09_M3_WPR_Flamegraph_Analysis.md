# M3 WPR 原生 CPU 火焰图 X 光诊断报告（Interchange Mall 实测）

- **采样时间**：`2026-12-26 03:08`
- **采样文件**：`logs/eft_m1c_mall_cpu.etl`（`697.00 MB`，`2,848,677` 条 ETW 事件，`1.000 ms` 采样周期）
- **有效实机堆栈窗口**：`t = 0s .. 11.26s`（`11,004` 个完整调用栈样本，主线程 On-CPU 活跃率 **97.5%**）
- **游戏环境**：EFT `1.3.5.1.48982`（BSG 自编译 Unity `6000.5.7f1` 反作弊分支 `unity-cheat-proof`）+ SPT `5.0.0` + `SPT-MultiCore-AI v0.3.0`（干净 `M1c_FullM1` + `HookTier = Off`）
- **硬件平台**：Intel Core i7-11800H (8C/16T) / RTX 3060 Laptop 6GB / 16GB RAM / Windows 11 24H2 (`26100`)
- **符号解析方案**：
  - `GameAssembly.dll`：`LibCpp2IL` 全量映射 `151,797` 个唯一 IL2CPP 方法 RVA；
  - `ntoskrnl.exe` / `ntdll.dll` / `kernelbase.dll` / `d3d11.dll` / `coreclr.dll`：微软官方公共符号服务器（PDB 全解析）；
  - `UnityPlayer.dll`：BSG 自编译无公共 PDB，改用 PE `.pdata`（`112,756` 个 x64 函数精确边界）+ `Iced` 汇编字符串/IAT/ProfilerMarker 反推。

---

## 一、全局线程与宏观结论：彻底排除 GPU 与渲染线程瓶颈

| 线程 | TID | 10s~35s 占单核 CPU | 模块特征 | 诊断结论 |
| :--- | :---: | :---: | :--- | :--- |
| **`Unity Main Thread`** | `19980` | **93.1%**（实机窗口 **97.5% On-CPU**，仅 2.5% Off-CPU 阻塞） | `UnityPlayer 61%` / `GameAssembly 21%` / `ntoskrnl 14%` | **100% 唯一绝对瓶颈** |
| **`UnityGfxDeviceWorker`** | `8524` | **30.3%** | `UnityPlayer 53%` / `d3d11 16%` / `nvwgf2umx 10%` | 充裕，非瓶颈 |
| **NVIDIA D3D11 驱动线程** | `21380` | **25.5%** | `nvwgf2umx 87%` | 充裕，非瓶颈 |
| **音频线程 (Meta XR Audio)** | `9720` | **13.2%** | `UnityPlayer 76%` / `metaxraudiounity 21%` | 正常 |
| **`Job.Worker 0..14`（15 个线程）** | — | 单线程 `7.5% ~ 24.5%` | `UnityPlayer 55~69%` + **`ntoskrnl+ntdll 30~44%`** | **严重过度分配与内核唤醒空转** |

> **关键排误**：`ntoskrnl` 在主线程占 `14.6%`，经微软 `ntkrnlmp.pdb` 解析后确认其中 **`~9.0%`** 为 WPR 自身 `ReadyThread`/`CSwitch` 采栈开销（`RtlpLookupFunctionEntryForStackWalks` + `RtlpUnwindPrologue` + `EtwpTraceStackWalk`），而触发这场采栈风暴的根源正是 **`JobQueue` 每秒 15,406 次 `WakeByAddress` 唤醒 15 个 Job Worker**！

---

## 二、Unity 主线程 100% 帧预算完整拆解（`11,004` 实机样本）

按主线程 `12.0 ms/帧` 换算（每 `1.0% ≈ 0.12 ms/帧`）：

| 顶层模块 | 主线程占比 | 估算耗时 | 可优化性评估 |
| :--- | :---: | :---: | :--- |
| **Unity 渲染：`Camera.Render` + `Camera.Cull` + `FinishFrameRendering`** | **28.0%** | ~3.36 ms | Unity 6 原生并行渲染，结构健康，**并非主要元凶** |
| **`EFT.Player.LateUpdate`**（其中 `DirectApplyMotion` 占 6.1%，`VisualPass` 占 2.3%，`LocalSceneIk` 占 1.0%） | **10.2%** | ~1.22 ms | **高价值**：`SimpleCharacterController.UpdateNeighboursColliders (2.5%)` + `WeaponOverlapping (1.0%)` |
| **`SPTMultiCoreAI: StepThrottledAnimators`（我们自己 M1b 的同步 `Animator.Update`！）** | **9.2%** | **~1.10 ms** | **极高价值（立刻可修！）** |
| **`EFT.BotsController.UpdateByUnity`**（其中 `BotMover.ManualUpdate -> ChangePose -> SetPoseLevel` 占 **3.8%**，AI 决策+视觉仅 **5.3%**） | **9.1%** | ~1.09 ms | **高价值**：`SetPoseLevel -> CanStandAt (3.8%)` 为纯屎山 |
| **Unity 原生多线程动画：`DirectorUpdateAnimation`** | **5.7%** | ~0.68 ms | 引擎并行管线 |
| **`EFT.GameWorld.DoWorldTick`**（`Player.UpdateTick` -> `ManualUpdate` 4.2% + `ArmsUpdate` 0.7%） | **5.6%** | ~0.67 ms | 含 `GroundCollisionRaycast (2.4%)` |
| **`BotGroupHostility.UpdateHostilityStatusForAllPlayers`** | **3.7%** | **~0.44 ms** | **极高价值（纯 BSG LINQ 屎山）** |
| **`EFT.MovementState.OnStateMove`**（`ColliderExtrusion.RefreshNeighbours`） | **3.1%（总计 4.7%）** | **~0.56 ms** | **极高价值（无缓存双倍 PhysX 盲扫）** |
| **`EFT RenderStack`**（`Clouds.LateUpdate` 1.5% 等） | **3.1%** | ~0.37 ms | 低优先级 |
| **Audio (`BetterAudio` / `SpatialAudio` / `UpdateAudio`)** | **3.0%** | ~0.36 ms | 正常 |
| **其他 Unity PlayerLoop / 杂项 MonoBehaviour / UI / 插件逻辑** | **19.3%** | ~2.32 ms | 分散长尾 |

---

## 三、五大已实锤的高价值“手术靶点”（合计可冲击 `~2.2 ~ 3.0 ms/帧`，零 AI 智商损失）

### 靶点 1（反噬修复）：`StepThrottledAnimators` 主线程同步阻塞（占主线程 `9.2%` / `~1.10 ms`）
- **X 光调用栈实锤**：
  - `9.1%` `UP!0x8F14B2`（`Animator::Update(float dt)`）
    - `3.0%` `UP!0x14E2250 -> UP!0x14DEF61`（`JobQueue::WaitForJobGroup` 主线程同步等 Job！）
    - `2.8%` `UP!0x10CE921`（`PlayableGraph.cpp` 同步图遍历 `UP!0x10D47AB`）
    - `2.2%` `UP!0x8E28B0 -> UP!0x8F428B`（`OnAnimatorMove` 触发 `MovementState.OnStateMove`）
    - `0.5%` `UP!0x14E34A0`（逐个派发 `JobQueue::Schedule`）
- **根因**：`BodyLodController.StepThrottledAnimators()` 在 `Update()` 里对 ~7 个步进 AI **逐个同步调用 `BodyAnimator.Update(dt)` + `ArmsAnimator.Update(dt)`**（每帧 ~14 次同步 `Animator.Update`），打断了 Unity 原本把所有 Animator 合并成一次并行 Job 派发给多核 Worker 的管线；同时对屏幕外不可见的 T3 AI 仍在白白步进 `ArmsAnimator`。
- **方案（M3a）**：
  1. T3 屏幕外/遮挡 AI **停止步进 `ArmsAnimator`**（切回 T0/T1/开镜/受击时由 `DisengageManualAnimatorThrottle` 即时 Flush）；
  2. 将手动步进从 `Update()` 里逐个 `Animator.Update(dt)` 实测对比改用 **Unity 原生并行帧脉冲（或批量 `enabled=true` 单帧释放进原生 `DirectorUpdateAnimation` 并行池 + 步进周期校准）**，彻底消除主线程 14 次/帧的串行 `JobQueue` 同步屏障。

### 靶点 2（多核调优）：`JobWorkerCount = 15` 引发每秒 1.54 万次内核唤醒风暴
- **ETW 硬件级统计实锤（10 秒实机窗口）**：
  - 主线程唤醒 Worker：`154,061 次`（**`15,406 次/秒`**，约 `185 次/帧`）
  - Worker 互相唤醒：`296,894 次`（**`29,689 次/秒`**）
  - 15 个 Job Worker 上下文切换：**`498,134 次`**（**`49,813 次/秒`**）
  - 15 个 Worker 总计 **`33.8%`** 的 CPU 耗在 `kernelbase!WaitOnAddress (26.2%)` + `ntdll!RtlpWakeByAddress (7.6%)`，而全部 Worker 的真实有效计算量合计仅约 **~1.8 核**。
- **方案（M3b）**：保持 `ProcessAffinity = 0xFFFF`（16 线程全开放，让主线程/渲染线程/驱动线程自由调度），在纯实机无 WPR 状态下对 **`JobWorkerCount = 6 / 7 / 8 / 11 / 15`** 做单变量 A/B 扫描，找出 8C/16T CPU 真实帧时间最低的黄金甜点值。

### 靶点 3（BSG 屎山 #1）：`SimpleCharacterController.UpdateNeighboursColliders` + `ColliderExtrusion.RefreshNeighbours`（合计 `7.2%` / `~0.85 ms`）
- **反汇编铁证（均为 `ICF = 1`）**：
  1. `SimpleCharacterController.UpdateNeighboursColliders`（`RVA=0x1D0CB80`, `2.5%`）：
     - 在 `+0x00ED`、`+0x021B`、`+0x0287`、`+0x02FD` **连续调用了 4 次 `Collider.get_bounds()`**（原生 `UP!0xCBB8D0`），仅这 4 次重复读包围盒就吃掉主线程 **`1.8%`**，比 `OverlapSphereNonAlloc (0.7%)` 本身还贵 2.5 倍！
  2. `ColliderExtrusion.RefreshNeighbours`（`RVA=0x1CF6EE0`, `4.7%`）：
     - 同样重复调用 2 次 `Collider.get_bounds()`，且**完全无位移缓存**；移动 AI 每帧被 `UpdatePosition (3.1%)` 与 `ProcessAnimatorMovement (1.6%)` **连续调用 2 次**，每次都硬扫全场景 PhysX `OverlapSphereNonAlloc`。
- **方案（M3c）**：
  - 用 **1 次 `collider.bounds` 读取**复用 `center` 与 `extents.x/y/z`；
  - 引入**数学保守超集缓存**：检索半径增加安全余量 `+0.35m`，当同一实例位移 `< 0.25m`、缓存年龄 `< 0.08s` 且上次未打满数组上限时直接复用现有 `_neighboursColliders`——几何上严格保证包含当前半径内全部碰撞体，**零穿模**，砍掉 80%~90% 重复 PhysX 扫描与 `get_bounds()`。

### 靶点 4（BSG 屎山 #2）：`BotMover -> ChangePose -> SetPoseLevel -> CanStandAt`（占主线程 `3.8%` / `~0.46 ms`）
- **反汇编铁证（`ICF = 1`）**：
  - `BotMover.ManualUpdate`（`RVA=0x1AC4C90`, `+0x01DE..+0x01FC`）用指数渐近公式 `delta = (targetPose - currentPose) * _poseSpeed` 调整蹲起，只要 `abs(target - cur) >= eps` 就每帧调用 `Player.ChangePose(delta) -> MovementContext.SetPoseLevel -> CanStandAt`；
  - 当 AI 渐近趋近 `1.0` 或头顶有障碍物站不起来时，28 个 AI **每帧（83 Hz）都在原地对全场景跑 `Physics.OverlapBoxNonAlloc`**（`CanStandAt` 占 `3.1%`，连带 `FoliageIntersectionSystem` `0.3%` + `PWA.OnAimOrPoseChanged` `0.2%`）。
- **方案（M3d）**：
  - 对 `MovementContext.CanStandAt(float h)` 增加**位置+高度单调缓存**（同实例位移 `< 0.15m`、年龄 `< 0.15s` 内记录 `maxClearH` 和 `minBlockedH`：请求 `h <= maxClearH` 直接 `true`，`h >= minBlockedH` 直接 `false`）；
  - 100% 物理与玩法等价，零卡地形，预计削减 `CanStandAt` 开销 **90%+**。

### 靶点 5（BSG 屎山 #3）：`BotGroupHostility.UpdateHostilityStatusForAllPlayers`（占主线程 `3.7%` / `~0.44 ms`）
- **X 光 + 反汇编铁证（`RVA=0x1BA5A40`, `ICF = 1`）**：
  - 每帧对每个 AI 小队遍历 `GameWorld.AllAlivePlayersList` 跑 `EvaluateHostility`，内部调用 **`System.Linq.Enumerable.Contains`（`1.7%`）** 并反复撞击 `Il2CppInterop` 的 `Class_FromIl2CppType_Hook`（`0.7%`）！
  - 阵营敌对状态在绝大多数帧内完全静止，仅在出生、交火、击杀/叛变时变化。
- **方案（M3e）**：
  - 按 `BotGroupHostility` 实例错峰降频到 **4 Hz（每 0.25s 刷新一次）**，并在新玩家出现、AI 受击（`ApplyShot`）、死亡（`OnDead`）或 `Enemies`/`Neutrals` 变更时**立即标脏零延迟重算**，**100% 零 AI 智商损失**。

### 附赠轻靶点：`EFT.Player+FirearmController.WeaponOverlapping`（`1.0%` / `~0.12 ms`）
- `ICF = 1`；远距 T1/T2 AI 在 `VisualPass` 里仍每帧打 `OverlapLn` PhysX 射线算枪管收枪，可仅对主玩家 + T0 近战 AI 全频执行。

---

## 四、关于 Rust 原生 Inline Hook（M4）的实证结论

本次 WPR 实测给了一个非常清醒的工程答案：
- 当前抓出的 5 个大头（`StepThrottledAnimators`、`JobWorkerCount`、`UpdateNeighboursColliders`/`RefreshNeighbours`、`CanStandAt`、`UpdateHostilityStatusForAllPlayers`）**每帧调用次数仅约 10 ~ 150 次**，真正耗时的不是“跨 C# 桥接本身”，而是它们内部执行的 **PhysX 全场景遍历 / 同步 Animator Job / LINQ + `Class_FromIl2CppType`**。
- 因此 **M3 阶段优先用极简零分配 C# 代码/Harmony 拦截即可拿到绝大部分收益（预计 `-2.0 ~ -2.8 ms/帧`）**，开发成本低、可随时热切换 A/B、且无额外原生 DLL 维护风险。
- 待 M3 落地并复测第二份 WPR 火焰图后，若 `ColliderExtrusion` / `SimpleCharacterController` 的跨桥开销经实测 `> 0.15 ms`，或浮现出每帧调用数千次以上的纯原生热点，再精准启动 **M4 Rust Companion DLL（`retour-rs` / MinHook）** 下沉热路径。
