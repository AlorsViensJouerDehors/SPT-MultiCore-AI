# SPT-MultiCore-AI `v3.3` 终局多核开发计划与跨对话交接文档

> **撰写日期**：2026-12-30  
> **目标版本**：Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` IL2CPP）+ SPT `5.0.0 (6f2bdd)`  
> **测试硬件**：Intel Core i7-11800H（8C / 16T）+ RTX 3060 Laptop 6GB + 16GB DDR4  
> **工具链**：`rustc 1.101.0` / `cargo 1.101.0` / `.NET 10.0.405`（BepInEx 6.0.0-be.94 + Il2CppInterop）  
> **交接宗旨**：供下一次对话直接零摸索开工。本文锁定了 `v3.2.0` 的全部代码状态、实测基线、已验证二进制 RVA/ABI、避坑清单与 `v3.3` 分阶段执行路线。

---

## 1. 当前工作区状态与一键构建（新对话必先核对）

### 1.1 Git 与产物状态
- **Git `HEAD`**：`5d20480`（`v3.1.1`）
- **当前工作区（未提交）**：已完成、全量测通并自动部署的 **`v3.2.0`**（含 `v3.1.2` 野指针根治修复 + `v3.2` 8 核射线消费端 `bit 43` + `V32RayOcclusionLod` 8 核实心墙遮挡 + `HostMs=250ms`）。
- **下一次对话第 0 步**：若用户确认以当前 `v3.2.0` 归档，请先整理 `dist/release_notes_v320.md`、打包 `dist/SPT-MultiCore-AI-v3.2.0-SPT5.0.0-EFT1.3.5.1.48982.zip` 并 `git commit` 锚定 `v3.2.0` 基线，再切入 `v3.3` 开发！
- **部署产物位置**：`d:\TKF\Client.1.3.5.1.48982\BepInEx\plugins\SPTMultiCoreAI\`（`dotnet build -c Release` 自动拷贝 4 个文件：`SPTMultiCoreAI.dll/.pdb` + `SPTMultiCoreAI_Native.dll/.pdb`）。
- **本地配置文件**：`d:\TKF\Client.1.3.5.1.48982\BepInEx\config\com.spt.multicoreai.cfg`（已同步为 `v3.2.0` 最新推荐配置：`M4G1cHostilityIntervalMs=250`, `V3AsyncBatchRaycast=true`, `V32RayCacheConsumer=true`, `V32RayOcclusionLod=true`, `V3MultiCoreBrainPool=false`, `V32CoverFastPath=false`）。

### 1.2 构建与验证命令（Windows PowerShell 5.1，禁用 `&&`）
```powershell
cargo test --manifest-path 'SPT-MultiCore-AI\native\spt_multicore_native\Cargo.toml'
cargo build --release --manifest-path 'SPT-MultiCore-AI\native\spt_multicore_native\Cargo.toml'
dotnet build 'SPT-MultiCore-AI\src\SPTMultiCoreAI\SPTMultiCoreAI.csproj' -c Release
```
- 当前验收基线：**Rust 21/21 单元测试 PASS（0.00s）**，`cargo build --release` 与 `dotnet build -c Release` 均 **0 警告 0 错误**。
- 局内启动验收标志：`[LayoutVerifier] PASS`（含 `PendingRay=32B, BatchRayResult=88B`）、**`44/44 hooks verified`**（`Mask=0xFFFFFFFFFFF`，装 SAIN 时 `43/44` 礼让 `bit 5`）、`SolidOccMask=0x40800`。

---

## 2. `v3.2.0` 已交付成果与实测基线

### 2.1 本轮已落地核心改动（无需重做）
1. **`v3.1.2` `SyncAnimTable` `0xC0000005` 野指针崩溃根治**（社区 P0 闪退）：
   - **C# 侧**（`BodyLodController.cs`、`BodyLodPatches.cs`）：废除永久缓存裸 `NativeBodyAnimatorPtr`/`NativeArmsAnimatorPtr`，改为入表前实时重读 `Player` / `UnityAnimatorWrapper._animator (+0x10)` / `Animator.m_CachedPtr (+0x10)`；补挂 `EFT.Player.OnDestroy()`（`GA!0x25EA920`, `ICF=1`）与 `EFT.Player.Dispose()`（`GA!0x26049F0`, `ICF=1`）零帧清表；补全 `CachedIsDead`、`Player.Destroyed`、`SimpleCcPtr`、`BotOwner` 存活拦截。
   - **Rust 侧**（`win32.rs`、`unity_hooks.rs`、`mc_engine.rs`）：新增 `safe_read_val<T>`（经 `ReadProcessMemory(GetCurrentProcess(), ...)` 走内核 SEH，永不触发 `0xC0000005`）、`get_module_image_size`、在 `detour_update_avatars` 动态学习 `UnityPlayer.dll` 映像内 `ANIMATOR_VTABLE` 校验防堆复用 UAF；`mc_engine` 同步补充 `Player`/`BotOwner` `+0x10` 存活守卫。
2. **`bit 43: V3.2-RAY` 零桥接 8 核异步射线消费端**（`bsg_ai_raycast.rs`、`AsyncBatchRaycastPool.cs`、`NativeBridge.cs`）：
   - 精确重定向 5 处 `E8 rel32` 调用点（不动序言、不拦全局 `Physics.*`、原版与 SAIN 均可生效、局外/关闭原子恢复原字节）；
   - 2048 槽 2 路组相联 L2 空间缓存（视觉 `<=15m`/掩体 `<=10m` 100% 同步直通；中远距视觉容差 `0.25m/0.30m`、TTL `2` 帧；掩体容差 `0.40m`、TTL `8` 帧；`DoCastAndCacheObstacles` 命中障碍时调 `GA!0x55DB3F0` 验证 `Collider` 非空防 NRE）；
   - 实测命中率 **`37.6% ~ 40.0%`**，海关单局零桥接免掉 `~25,000` 次主线程同步 PhysX 射线，全程零报错。
3. **`V32RayOcclusionLod` 8 核实心墙体遮挡 LOD**（`BodyLodController.cs`、`LodWorkerScheduler.cs`、`AsyncBatchRaycastPool.cs`）：
   - 复用 8 核 `RaycastCommand.ScheduleBatch`，使用 `LayersMaskController.TerrainLowPoly` 排除 `Transparent | Foliage | Player`（实测 `SolidOccMask = 0x40800`），对视锥内 `>30m` 非开镜 AI 每 3 帧错峰打胸（`+0.95m`）+ 头（`+1.75m`）双点射线（仅 ~10 条/帧），连续 2 轮确认双点都在 AI 身前 `1.5m` 以上撞墙即安全降入 T3（不隐藏视锥内模型、任一点通透 0 帧唤醒）。
4. **提纯与参数收紧**：
   - 移除了每帧制造 18 万+ 无用射线的投机性 `coverEye → threatEye` 批量入队（8 核池日均无效负载暴降 95%）；
   - 因 `CoverFastPath` 在原版海关实测仅 `0/473` 命中（详见第 4 节），默认关闭 `V3MultiCoreBrainPool` 与 `V32CoverFastPath`（保留 F12 开关与底座代码供 `v3.3` 改造为交战/事件驱动消费端）；
   - `M4G1cHostilityIntervalMs` 默认值由 `1000ms` 收紧至 **`250ms`**（4 Hz）。

### 2.2 `v3.2.0` 实测数据基线（海关 `custom_Scripts`，`HookTier=Off`）

| 报告 | 场景 / 朝向 | Alive / T3 / `ActiveNonT3` / `RayOcc` | Avg FPS / 1% Low | 均帧 / P99 | 关键说明 |
| :--- | :--- | :---: | :---: | :---: | :--- |
| `221418`（无 RayOcc） | 正对全城 `Yaw=248°` + 开镜 19% | `28.8 / 12.4 / 16.4 / -` | `50.6 / 27.7` | `19.75 / 30.82 ms` | 10+ 墙后 AI 误留 T1/T2 拖垮帧率 |
| `221448`（无 RayOcc） | 交战 3.0 + **开镜 41%** | `28.0 / 23.5 / 4.5 / -` | **`84.7 / 62.7`** | `11.80 / 13.82 ms` | `bit 43` 生效，交战+开镜极稳 |
| `224752`（含 RayOcc） | 背对城区 `Yaw=33.6°` | `30.0 / 30.0 / 0.0 / 0` | **`99.3 / 80.4`** | **`10.07 / 11.69 ms`** | 30 存活 AI 下近百帧 |
| `224759`（含 RayOcc） | **原地转身 180° 正对全城 `Yaw=246.9°`** | `29.0 / 26.0 / 3.0 / 15` | **`66.8 / 37.5`** | **`14.98 / 22.51 ms`** | **`RayOcc=15` 直接拉回 `+16.2 FPS (-4.77 ms)`** |

- **街区最新 WPR 线程忙碌率参考**（`logs/wpr_20261230_150829_streets_v3.0.0-test_baseline_report.md`，39 AI，82.6 FPS / 12.11 ms）：
  - **Unity 主线程**：**`95.4%`**（核心瓶颈仍在主线程单核）；
  - **8 个 `Job.Worker`**：仅 **`15.6% ~ 27.6%`** 忙碌（**>75% 闲置算力充裕**）；
  - **主线程子系统分布**：`Render_Camera_Shadow_Light 29.92%`、`AI_Body_Script 19.32%`、`Main_WaitForJobGroup 18.27%`、`Physics_Raycast_Sync 10.10%`、`Animation 7.75%`、`AI_Brain 7.03%`（交战/SAIN 下 15~30%+）、`Audio_FMOD_MetaXR 4.80%`；
  - **Native 自耗第一热点**：`light_cull_find_next` 占主线程 Leaf **`2.53%`**（街区 6,316 盏灯）。

---

## 3. 已验证二进制符号、RVA 与 ABI 速查表（免重复逆向）

> 注：下一次对话如需扫描任何新函数 callee/prologue，可直接复用 `tools/EtlAnalyzer/bin/Release/net10.0/LibCpp2IL.dll` + `BepInEx/core/Mono.Cecil.dll`，5 秒内出精确结果。

### 3.1 `v3.2` 已验证并接入的 `GameAssembly.dll` 射线与生命周期点
| 符号 | RVA | ICF / 说明 |
|---|---|---|
| `UnityEngine.Physics.Raycast(Ray, out RaycastHit, float, int)` | `GA!0x55D0980` | Win64 ABI: `rcx=&Ray, rdx=out_hit, xmm2=maxDist, r9d=mask, [rsp+0x20]=method -> u8` |
| `UnityEngine.Physics.Linecast(Vec3, Vec3, out RaycastHit, int, QTI)` | `GA!0x55D0E70` | Win64 ABI: `rcx=&start, rdx=&end, r8=out_hit, r9d=mask, [rsp+0x20]=qti, [rsp+0x28]=method -> u8` |
| `UnityEngine.RaycastHit.get_collider()` | `GA!0x55DB3F0` | Win64 ABI: `rcx=&RaycastHit, rdx=null -> Collider*`（已实证不读 `rdx`） |
| `AIUtility.CanShootToTarget`（fwd / rev 两处调用点） | `GA!0x170AFF9` / `0x170B0DD` | `E8 82 59 EC 03` / `E8 9E 58 EC 03` → `0x55D0980` |
| `CoverFindLibrary.CheckCanShotHide` 调用点 | `GA!0x1B52A7E` | `E8 FD DE A7 03` → `0x55D0980` |
| `EnemyPartVision.DoCastAndCacheObstacles` 调用点 | `GA!0x1AB2D54` | `E8 17 E1 B1 03` → `0x55D0E70`（后续必调 `get_collider`） |
| `EnemyPartVision.CheckCanShoot` 调用点 | `GA!0x1AB4F9A` | `E8 D1 BE B1 03` → `0x55D0E70`（不调 `get_collider`） |
| `EFT.Player.OnDestroy()` / `EFT.Player.Dispose()` | `GA!0x25EA920` / `0x26049F0` | 均 `ICF=1`，无重载 |

### 3.2 `v3.3` 待攻克核心目标 RVA 与 Unity 6 原生多线程 API（已核实存在）
| 目标模块 / 方法 | 地址 / 程序集 | 现状与价值 |
|---|---|---|
| `ShootData.CheckFriendlyFire(Vec3, Vec3)` | `GA!0x1B90380` (`ICF=1`) | 独狼 Bot (`MembersCount<=1`) 可 0 开销短路；小队可接入 8 核射线池 |
| `ShootData.GetHittedPlayer(Vec3, Vec3, float)` | `GA!0x1B910B0` (`ICF=1`) | 含 `new RaycastHit[1]` 堆分配与每帧友军射线（P2-05） |
| `CoverPointMaster.GetCoverPointMain` / `Main2` | `GA!0x1B59730` / `0x1B5A140` (`ICF=1`) | `GetCoverPointMain` 每次分配 `Func` 委托；交战搜索 93% 来自 PMC Layer |
| `PmcUsecLayer.CheckEnemyStatus` (+ Bear 对称方法) | `GA!0x1729900` (`ICF=1`) | 占全图掩体搜索 93% 射线（P2-06），可做目标未移动时的冷却自适应 |
| `BotCoversData.GetClosePoints` / `GetVoxelesInRadius` | `GA!0x08BFFD0` / `0x08C0A90` (`ICF=1`) | 团战单次搜索连续分配 6+ 个 `List<>`（P2-08） |
| `BotPathFinderCorePoints.FindPath` / `BotMover.SetPlayerToNavMesh` | `GA!0x1AE27C0` / `0x1AC7C10` (`ICF=1`) | `FindPath` 已复用 `NavMeshPath`；下一步可迁至 Unity 6 异步寻路 |
| **`Unity.AI.Navigation.LowLevel.NavWorld` & `NavQueryBuffer`** | `UnityEngine.AIModule.dll`（未裁剪！`UP!0x1D265C0/5D0`） | 原生多线程异步寻路：`GetDefaultWorld()`、`MapLocation()`、`BeginFindPath()`、`ContinueFindPath()`、`EndFindPath()`、`GetResultFromFindPath()`，自动同步动态门 `NavMeshObstacle` 切割！ |
| **`UnityEngine.Experimental.AI.NavMeshQuery`** | `UnityEngine.AIModule.dll`（未裁剪！） | 备选多线程寻路 API：`CreateExp` / `BeginFindPathExp` / `UpdateFindPathExp` / `EndFindPathExp` / `GetPathResultExp` / `MapLocationExp` |
| `UnityPlayer!LightManager::CullLights` (`light_cull_find_next`) | `UP!0x1479670`（既有 bit 35） | 街区 6,316 盏灯仍占主线程 Leaf **2.53%（第 1 名）** |
| `UnityPlayer!FMOD::SystemI::update` / `ParticleSystemBeginUpdateAll` | `UP!0xF9BE0` / `UP!0x414850` | 音频 `4.80%` / 远距粒子物理碰撞（P4-03 / P3-04） |

---

## 4. 核心架构认知与避坑清单（防止下一对话走弯路）

1. **为什么 8 个 Worker 很闲、却不能把主线程 12 ms 全搬过去？**
   - 制约项是 **Unity 单线程所有权墙**（渲染提交、D3D11、组件/Transform 写入、IL2CPP 零碎托管方法均不可跨线程，且强行封送同步税高于原地计算）。
   - **因此 `v3.3` 终局多核的正确打法不是硬拆渲染主线程，而是三条精准路线**：
     1. **用闲置 Worker 当“剪枝哨兵”**：花 Worker `~0.03 ms` 帮主线程砍掉几毫秒大头（已由 `V32RayOcclusionLod` 实证 `-4.77 ms`！）；
     2. **继续扩大 8 核异步 PhysX 射线覆盖面**：吃下交战/友军/SAIN 高频同步射线；
     3. **打通 Unity 6 原生 `NavWorld`/`NavQueryBuffer` 多线程异步寻路 + 事件驱动型交战大脑掩体卸载**。
2. **明确不要踩的坑（均已实证）**：
   - **严禁重走投机掩体射线老路**：`v3.2` 实测 `CoverFastPath=0/473`（因为非交战远距 AI 几乎不走 `GetCoverPointMain2`，93% 的掩体搜索发生在交战态且带 `shootAndHide`），盲目每帧给所有远距 AI 预打 `coverEye → threatEye` 只会白烧 18 万+ JobWorker 射线。
   - **严禁在单进程硬改 Unity 渲染提交管线或启用 `-force-gfx-jobs` D3D12**（E0-1 已证伪 `UP+0xF47626` 必崩）；若需真正拆开「渲染主线程」与「AI/物理主线程」，唯一成熟路线是继续打磨 `v2.6.2` 的 **Fika-Headless 双进程架构**。
   - **严禁永久缓存裸 `m_CachedPtr`**，严禁拿模块地址区间去校验堆对象指针（只有 C++ **vtable** 落在 `UnityPlayer.dll` 映像内）。
   - **严禁在没有最新 WPR 的情况下盲改**：改动前务必先用 `tools/record_wpr.ps1` 录一份 `v3.2` 下的最新 20s 街区/海关交战 WPR（注意确保栈覆盖率 >90%）。

---

## 5. `v3.3` 终局多核开发计划（分阶段执行路线）

### Phase 0：`v3.2.0` 归档发版 + 补录 `v3.2` 基准 WPR（先行前置）
- **0.1 锚定 `v3.2.0`**：撰写 `dist/release_notes_v320.md`，打包 `v3.2.0` zip，提交 git 并打 tag `v3.2.0`。
- **0.2 补录三份 `v3.2` 实机 WPR**（用 `tools/record_wpr.ps1` + `EtlAnalyzer`）：
  1. **海关正对城区点位**（`Yaw=246.9°`, `RayOccHidden=15`, `66.8 FPS`）——精确量化那 `+4.91 ms` 中「纯地图阴影渲染」vs「11 具未隐身墙后 AI `SkinnedMesh` 蒙皮/阴影」各占多少毫秒；
  2. **高烈度交火 WPR-B**（交战 AI ≥ 6 或街区交火）——量化 `v3.2` 后 `AI_Brain`、`NavMesh`、`Raycast`、`AI_Body_Script` 的真实残余比例；
  3. **（可选）SAIN 5.0 实机 WPR**——确认 SAIN 自身的射线与寻路调用点，验证 `v3.3` 能否直接加速 SAIN。

### Phase 1：Track A — “闲置 Worker 剪枝哨兵”深化 + 渲染输入源头减负（最高 ROI）
- **A1. 远距实心墙后 AI `SkinnedMesh` 裁剪（`V33RayOcclusionHideMesh`，可选/分距默认）**：
  - 基于 Phase 0 海关城区 WPR 数据决定是否默认开启：仅对 **`>60m` + 胸/头/脚三点连续 3 轮全被 `TerrainLowPoly`（余量 `2.0m`）挡住**的 AI 同步设 `botPlayerCulling.SetMode(Hidden)`（`<60m`、开镜、受击或任一点通透 0 帧回 `Auto`），回收这 ~11 具墙后 AI 的 `UpdateAllSkinnedMeshes` 与阴影投射开销（预估 `+0.8 ~ 1.5 ms`）。
- **A2. 街区 `light_cull_find_next`（主线程 Leaf 第 1 名 `2.53%`）深度优化**：
  - 街区 6,316 盏灯目前 `bit 35` 仍是每帧全量线性扫；结合 `Camera::Cull` TLS 守卫（严格隔离 `MainCamera` 与 `WeaponPreview` 检视灯光！），探索静态灯空间分桶或主相机微移缓存（仅缓存静态不可变烘焙/固定灯光索引，动态灯每帧直扫），目标再回收 **`1.2% ~ 1.8%` 主线程**。
- **A3. 既有阴影优化器 A/B 定型与一键推荐档**：
  - 给仓库里早已写好但未出数据的 `GlobalShadowOptimizer`（`Adaptive` / `TwoCascades`）与 `LootShadowOptimizer`（`SmallOnly`）在海关/街区正对城区点位跑出严谨 A/B 数据表，文档化“画质无感甜点预设”（保持默认 `Vanilla` 零画质争议）。

### Phase 2：Track B — 8 核 `bsg_ai_raycast`（`bit 43`）扩面（专打交战 1% Low 与 SAIN）
- **B1. `ShootData.CheckFriendlyFire` / `GetHittedPlayer`（`GA!0x1B90380` / `0x1B910B0`, P2-05）**：
  - 独狼 Bot（`owner.BotsGroup.MembersCount <= 1`）零开销直接返回 `false`（100% 等价，免除全部友军射线）；
  - 多人小队接入 `bsg_ai_raycast` 8 核缓存或静态复用 `RaycastHit[1]` 消除 `SphereCastNonAlloc` 堆分配。
- **B2. `LookSensor.CheckLookSimple` & `BotMover.SetPlayerToNavMesh`（`GA!0x1AC7C10`）**：
  - 扫描交火 WPR 中残余的 `Physics.Raycast` / `Linecast` 高频调用点，按 `bsg_ai_raycast` 的 5B `E8 rel32` 调用点重定向范式安全接入 8 核池（严守近距同步直通 + 碰撞体存活校验红线）。
- **B3. SAIN 射线/感知兼容增强**：
  - 如装有 SAIN，核查 SAIN 射线调用路径，在零冲突前提下让 SAIN 同样复用 8 核异步物理射线池。

### Phase 3：Track C — Unity 6 原生多线程异步寻路（`NavWorld` / `NavQueryBuffer`）
- **C1. 15 分钟实机冒烟 PoC（决定是否立项量产）**：
  - 进局调用 `NavWorld.GetDefaultWorld()` + `new NavQueryBuffer(world, Allocator.Persistent, 1024)` + `MapLocation` + `Begin/Continue/EndFindPath` + `GetResultFromFindPath`（并对照 `NavMeshQuery`）；
  - 验收 3 项硬指标：① 运行期 icall 解析全部非空零崩溃；② 路径结果与主线程 `NavMesh.CalculatePath` 一致且自动尊重开关门 `NavMeshObstacle` 切割；③ 能在 Unity JobWorker 或受控工作线程安全并发跑通且退局 `Dispose()` 零泄漏。
- **C2. 异步寻路队列接入（仅在 C1 全通过后推进）**：
  - 近距/交战 `<25m` 保持 0 帧同步直通；中远距巡逻/转移寻路（`BotPathFinderCorePoints.FindPath` / 远距 `SamplePosition`）通过持久化双缓冲异步寻路池在后台多核完成，主线程消费路径缓存（附起点/终点位移容差与 TTL），彻底削平大地图多波刷怪与团战重算路径的 1% Low 尖刺。

### Phase 4：Track D — 把 `mc_engine` 升级为「真正消费的交战 AI 大脑卸载引擎」
- **D1. `PmcUsec/BearLayer.CheckEnemyStatus`（`GA!0x1729900` + Bear 对称函数，P2-06）**：
  - 当现有掩体仍有效且目标位移 `<2.0m` 时，将检查间隔 `[this+0xC0]` 由 `1.0s` 自适应放宽至 `2.5s`（立省 60% 掩体搜索射线），并消除 `CoverPointMaster.GetCoverPointMain` 每次 `new Func` 委托分配。
- **D2. 事件驱动型 `mc_engine` 交战掩体卸载（盘活 40m CSR 网格）**：
  - 彻底放弃“每帧给所有远距 AI 盲目预算掩体”模式，改为**按需/事件驱动**：当 Bot 进入交战或即将触发掩体搜索前，将 `(botPos, threatPos, PlaceId, ConnGroup, SearchType)` 推入 Rust 常驻池用 40m CSR 网格秒出 Top-8 候选，再用 `bit 43` 8 核射线池并行验证 `CanShootToTarget`（支持 `shootAndHide`！），并在 `GetCoverPointMain2` 中以高命中率直接消费。
- **D3. 团战突发 GC 与长尾毛刺治理**：
  - 按 WPR-B 数据决定是否接管 `BotCoversData.GetClosePoints` / `GetVoxelesInRadius`（消除每次搜索 6 个 `List` 分配）及可选 `FMOD::SystemI::update`（`P4-03`）、`ParticleSystemBeginUpdateAll`（`P3-04`）。

---

## 6. 给下一对话的推荐开场指令

下次开启新对话时，直接发这一句即可秒速进入状态：
> 「请先阅读 `SPT-MultiCore-AI/docs/18_V33_Endgame_MultiCore_Plan_And_Handoff.md`，先帮我把当前工作区的 `v3.2.0` 打包提交归档，然后按 `v3.3` 计划从 Phase 0 / Phase 1 开始推进。」
