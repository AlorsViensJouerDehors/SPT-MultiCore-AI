# SPT 5.0 / EFT 1.3.5.1 v2.0 性能屎山自主审计总报告与 Rust 接管候选清单

> **目标版本**：Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` IL2CPP：`GameAssembly.dll` 124 MB + `UnityPlayer.dll`）+ SPT `5.0.0`
> **审计起点**：`SPT-MultiCore-AI v1.0.0`（已接管 7 段原生函数，均帧已缩短 46%，立交桥商场 27–30 全活跃 AI 均帧 `10.40 ~ 11.89 ms`）
> **数据底座**：
> 1. **实测 WPR #4**（`logs/eft_m4_v051_mall_cpu.etlx`，Interchange 商场 ~30 AI，约 `10.3 s` / ~85 FPS）：主线程纯用户态采样基数 **`9,382`**（`1.00% ≈ 0.119 ms/帧`），含内核态 futex 系统调用总采样 **`10,278`**，Job.Worker 总采样 **`19,076`**，UnityGfxDeviceWorker 总采样 **`3,210`**。
> 2. **静态全量索引与反汇编**：自建 `ForensicSuite` 覆盖 `GameAssembly.dll` 全量 **`205,482`** 个方法（`151,797` 唯一 RVA、`354,811` `.pdata` 边界、`74,219` 直接调用 xref）及 `UnityPlayer.dll` **`112,756`** 个原生函数。
> **关联阶段报告**：
> - [01_Priority1_PerFrame_HotPaths.md](file:///d:/TKF/Client.1.3.5.1.48982/SPT-MultiCore-AI/docs/v2_audit/01_Priority1_PerFrame_HotPaths.md)（第一优先级：每帧高频路径）
> - [02_Priority2_AI_Systems.md](file:///d:/TKF/Client.1.3.5.1.48982/SPT-MultiCore-AI/docs/v2_audit/02_Priority2_AI_Systems.md)（第二优先级：AI 系统）
> - [03_Priority3_Rendering_And_Items.md](file:///d:/TKF/Client.1.3.5.1.48982/SPT-MultiCore-AI/docs/v2_audit/03_Priority3_Rendering_And_Items.md)（第三优先级：渲染、动画与 6,700+ 物品）
> - [04_Priority4_MainThread_SyncWaits.md](file:///d:/TKF/Client.1.3.5.1.48982/SPT-MultiCore-AI/docs/v2_audit/04_Priority4_MainThread_SyncWaits.md)（第四优先级：主线程同步等待与锁竞争）

---

## 0. 已接管模块确认清单（v1.0.0 既有 7 段原生函数，严禁重复申报）

在开始 v2.0 排查前，已逐行核查 `native/spt_multicore_native/src/{unity_hooks.rs, bsg_hooks.rs}` 及 `src/SPTMultiCoreAI/{BodyLod, Surgical}/`，确认以下 **7 段已接管函数** 绝不重复申报为新目标（仅对 `M4-U1` 与 `M4-G1b` 标注“既有 Hook 内部升级建议”）：

| 编号 | 模块与方法 | 已挂钩 RVA | v1.0.0 实现功能 | v2.0 审计处置 |
|---|---|---|---|---|
| **1. `M4-U1a/b`** | `UnityPlayer!Animator::UpdateAvatars` + `PlayableGraph::PrepareFrameJob` | `UP!0x08EFD20` / `UP!0x10CEAD0` | 双缓冲无锁 T3 `BodyAnimator` 8 核并行节流 | **不新建 Hook**；在 `P3-02` 建议扩展既有输入表纳管漏网的 T3 `ArmsAnimator` |
| **2. `M4-U2`** | `UnityPlayer!JobQueue::Steal` | `UP!0x14DC704` & `UP!0x14DC901` | x86-64 TSO 冗余 Load-Load `lock or [rsp], 0` NOP 化 | 已完结，排除 |
| **3. `M4-U3`** | `UnityPlayer!Camera.Cull` 灯光计数链表循环 | `UP!0x143AEA3` | 运行时自校验替换为 O(1) `*(u32*)(LightManager+0x1C)` | 已完结，排除 |
| **4. `M4-U4`** | `UnityPlayer!LODGroupManager::CalculateLODsJob` | `UP!0x12E9340` | AVX2+FMA 8 路向量化 + 免开方距离预剔除 | 已完结，排除 |
| **5. `M4-G1a`** | `EFT.MovementContext.GroundCollisionRaycast` | `GA!0x0888A90` (`ICF=1`) | AI 平地 48B `RaycastHit` 空间缓存 | 已完结，排除 |
| **6. `M4-G1b`** | `BotMover.ManualUpdate` | `GA!0x1AC4C90` (`ICF=1`) | 远距 LOD 合并步进与姿态尾流优化 | **不新建重复 Hook**；在 `P2-01` 定位出近中距 `float.Epsilon` 死循环并提出升级方案 |
| **7. `M4-G1c`** | `BotGroupHostility.UpdateHostilityStatusForAllPlayers` | `GA!0x1BA5A40` (`ICF=1`) | 零桥接 10Hz 错峰刷新 + 0 帧事件标脏 | WPR #4 已归零（`0` 采样），排除 |

> **注**：当前仍在 C# Harmony 层的 `M3c/M3f`（`ColliderExtrusion.RefreshNeighbours` `GA!0x1CF6EE0`、`SimpleCharacterController.UpdateNeighboursColliders` `GA!0x1D0CB80`、`FirearmController.WeaponOverlapping` `GA!0x077BB50`）在 `P1-05` 中作为“下沉 Rust 消除 `.NET ↔ IL2CPP` 跨桥损耗”单列。

---

## 1. 收益总览与严格去重核算（30 项候选全排序表）

### 1.1 关键重叠扣除说明（严禁重复计提收益）
跨四个优先级的 WPR #4 采样存在两处主要父子重叠，本表已做**严格扣除**：
1. **`P1-01`（`PhysicsManager::SyncTransforms`, `8.80%`）的下游重叠**：
   - `P1-02`（`SimpleCC.Move` 末尾 Raycast）：独立实测 `2.30%`，其中 `~2.05%` 为 `SyncTransforms`；若先落地 `P1-01`，`P1-02` 的**新增去重净收益**为 `0.20%–0.30%`（但若单独先打 `P1-02` 零风险补丁，可独立立刻拿满 **`2.00%–2.30%`**！）。
   - `P1-06`（`ResolveUnityDepenetrationBug`）：实测本体 `0.58%`（已扣除 `0.79% SyncTransforms`）。
   - `P2-01`（`CanStandAt`）：实测 `1.48%` 中仅 `0.09%`（`8` 采样）为 `SyncTransforms`，**94% 为独立纯 PhysX 盒体检测**。
   - `P2-05`（`ShootData.GetHittedPlayer`）：实测 `0.52%` 扣除 `0.17% SyncTransforms` 后独立净开销 `0.35%`。
   - `P3-04`（`ParticleSystemBeginUpdateAll`）：实测 `2.23%` 扣除 `1.00% SyncTransforms` 后独立净开销 `1.23%`。
   - `P3-07`（`LaserBeam.LateUpdate`）：实测 `0.52%` 扣除 `0.17% SyncTransforms` 后独立净开销 `0.35%`。
2. **`P3-01`（`Clouds.LateUpdate`）的下游重叠**：
   - 同步覆盖了 `P4-04` 中 `AmbientBuffer.Upload -> UP!0x152FBFD`（`0.19%`）的 D3D11 命令缓冲等待，故 `P4-04` 不重复计入总收益。

### 1.2 全量 30 项候选排序总表（按「去重净收益」降序）

| 排名 | 编号 | 核心目标（方法 / 引擎点） | RVA | ICF / Xref | 分类 | WPR #4 实测占比 | 去重净收益（主线程） | 折合帧时间 |
|---:|---|---|---|---|---|---:|---:|---:|
| **1** | **P1-01** | `PhysicsManager::SyncTransformsIfAutoSyncEnabled` 隐式自动同步合并 | `UP!0x0CE6ED0` / `0x0CF3650` | `1` / 7+ | **「真屎山」** | `8.80%` (+`4.67ms`毛刺) | **`4.50%–6.50%`** | **`0.54–0.77 ms`** |
| **2** | **P3-02** | 扩展 `M4-U1` 纳管 T3 `ArmsAnimator`（+ 可选 T2 错峰） | `UP!0x08EFD20` / `0x10CEAD0` | 既有升级 | **真屎山+取舍** | `4.34%`自+`9.94%`等 | **`1.50%–2.50%`** | **`0.18–0.30 ms`** |
| **3** | **P3-01** | `Clouds.LateUpdate` 85Hz→10Hz 烘焙节流（消除帧中 `ExecuteCommandBuffer`） | `GA!0x4A4D790` | `1` / `0`(虚表) | **「真屎山」** | `1.72%`用户/`1.98%`总 | **`1.50%–1.80%`** | **`0.18–0.21 ms`** |
| **4** | **P2-01** | `CanStandAt` + `BotMover` `float.Epsilon` 吸附 + `Foliage` 量化 | `GA!0x088ED00` / `0x1AC4C90` / `0x24EE880` | `1` / `0`(虚表) | **「真屎山」** | `1.48%` (`1.39%`独立) | **`1.15%–1.35%`** | **`0.14–0.16 ms`** |
| **5** | **P1-03** | `AudioSourceCullingHandler.GetPosition` Transform JobFence 感知缓存 | `GA!0x22328D0` | `1` / `0`(接口) | **「真屎山」** | `1.18%` (+`3.46ms`毛刺) | **`0.90%–1.10%`** | **`0.11–0.13 ms`** |
| **6** | **P3-03** | `ScopeOverlayRenderer` 6m 距离裁剪 + 消除双趟全表扫描 | `GA!0x4AF91C0` / `0x4AF7B70` | `1` / `2`,`1` | **「真屎山」** | `1.03%` | **`0.80%–0.95%`** | **`0.10–0.11 ms`** |
| **7** | **P2-03** | `AICoreAgent` 绕过 `MeasureStep`（`0.30%`）+ 战斗豁免型决策错峰（`0.65%`） | `GA!0x317FAB0` / `0x1709B00` | `1` / 虚表 | **混合** | `3.60%`总(`1.87%`目标) | **`0.70%–1.20%`** | **`0.08–0.14 ms`** |
| **8** | **P4-01** | `EndLocalSceneIkLateUpdate` 消除 5 道串行栅栏、6×`TransformAccessArray` 重建与 `>15m` 0 迭代注册 | `GA!0x25C3B60` / `0x0F85F20` / `0x0FE0970` | `1` / `1`~`2` | **「真屎山」** | `0.86%`用户/`1.22%`总 | **`0.55%–0.85%`** | **`0.07–0.10 ms`** |
| **9** | **P1-08** | `BetterSource.ManualUpdate` + `SpringMagazineVisual`(**ICF=2**) + `Hideout` 局内 1Hz | `GA!0x1E390A0` / `0x08659C0` / `0x0D12110` | `1` / **`2`** / `1` | **「真屎山」** | `1.31%` | **`0.60%–0.85%`** | **`0.07–0.10 ms`** |
| **10** | **P1-05** | `M3c/M3f` 剩余 3 个 C# Harmony 物理补丁下沉 Rust 零桥接 + 饱和保护 | `GA!0x1CF6EE0` / `0x1D0CB80` / `0x077BB50` | `1` / `6`,`1` | **「真屎山」** | `~0.80%`纯跨桥 | **`0.50%–0.80%`** | **`0.06–0.10 ms`** |
| **11** | **P4-03** | `PostLateUpdate.UpdateAudio` / `FMOD::SystemI::update` 42.5Hz 降频缓解 `TID_20844` 锁争用 | `UP!0xA3B930` / `0x18447A0` / `0xF9BE0` | — | **「代价取舍」** | `1.93%` (+`1.99ms`毛刺) | **`0.55%–0.85%`** | **`0.07–0.10 ms`** |
| **12** | **P2-02** | `HealNode` / `BotSurgicalKit` / `BotFirstAid` / `AbstractLogger` 消除 85Hz 日志格式化与 LINQ | `GA!0x1291400` / `0x1ABC6C0` / `0x286A710` | `1` (注意`0x2D621F0` **ICF=2**) | **「真屎山」** | `0.68%` (团战`1.5%+`) | **`0.55%–0.65%`** | **`0.07–0.08 ms`** |
| **13** | **P1-04** | `MuzzleManager.UpdateMuzzleEffectsValues` 冷却枪械 3s 后跳过 `Transform.position` | `GA!0x1FD8570` / `0x1FDB260` | `1` / `2`,`0` | **「真屎山」** | `0.61%` | **`0.45%–0.55%`** | **`0.05–0.07 ms`** |
| **14** | **P2-04** | `AIRegularTaskGroup.UpdateGroup` 零分配重写 + `LookSensor` 缓存天气与 Transform | `GA!0x1B97740` / `0x1AB50C0` / `0x1A9F820` | `1` / `1` | **混合** | `1.07%` | **`0.35%–0.55%`** | **`0.04–0.07 ms`** |
| **15** | **P1-06** | `SimpleCC.ResolveUnityDepenetrationBug` 移除正式版 `Debug.DrawRay` + AI 平地缓存 | `GA!0x1D0E8F0` | `1` / `1` | **真屎山+取舍** | `0.58%`独立 | **`0.35%–0.50%`** | **`0.04–0.06 ms`** |
| **16** | **P3-04** | `ParticleSystemBeginUpdateAll` 远距/离屏粒子物理碰撞降频（扣除 P1-01 后） | `UP!0x414850` / `0x419C76` | — | **「代价取舍」** | `1.23%`独立 | **`0.30%–0.50%`** | **`0.04–0.06 ms`** |
| **17** | **P1-07** | `WeaponOverHeatSystem.LateUpdateComponent` 前置扫描 `isHot (+0x5C)` 跳过冷枪 icall | `GA!0x1D4FF30` | `1` / `0`(虚表) | **「真屎山」** | `0.36%` | **`0.30%–0.34%`** | **`0.04 ms`** |
| **18** | **P1-02** | `SimpleCharacterController.Move` `_isGrounded (+0xD8)` 布尔短路（**单打收益 `2.0–2.3%`**！） | `GA!0x1D0AE90` | `1` / `1` | **「真屎山」** | `2.30%` (独立`0.25%`) | **`0.20%–0.30%`** *(单打 `2.0–2.3%`)* | **`0.03 ms`** *(单打 `0.26 ms`)* |
| **19** | **P1-09** | `InputNodeAbstract.TranslateChildrenInput` 消除每帧 `Array.Clear` 与倒序拷贝 | `GA!0x0C76D20` | `1` / `4` | **「真屎山」** | `0.70%` | **`0.25%–0.35%`** | **`0.03–0.04 ms`** |
| **20** | **P3-05** | `UnsafeUtility.IsArrayBlittable` 64 槽原子类型缓存（20 行 Rust 秒杀） | `GA!0x548FF50` | `1` / `6` | **「真屎山」** | `0.27%` | **`0.23%–0.26%`** | **`0.03 ms`** |
| **21** | **P2-05** | `ShootData.CheckFriendlyFire` 独狼 Bot 零开销短路 + 消除 `new RaycastHit[1]` | `GA!0x1B90380` / `0x1B910B0` | `1` / `2`,`1` | **混合** | `0.35%`独立 | **`0.22%–0.28%`** | **`0.03 ms`** |
| **22** | **P3-07** | `LaserBeam.LateUpdate` 消除 3×`get_transform` + 远距/离屏 Bot 激光 15Hz 错峰 | `GA!0x1FC98F0` | `1` / `0`(Unity) | **「代价取舍」** | `0.35%`独立 | **`0.20%–0.30%`** | **`0.03 ms`** |
| **23** | **P3-06a** | `Coffee.UISoftMask.CheckViewProjectionMatrix` 85Hz `QueryDisplayConfig` 降至 5Hz | `GA!0x26E2EA0` | `1` / `0`(委托) | **「真屎山」** | `0.22%` | **`0.20%`** | **`0.024 ms`** |
| **24** | **P3-09** | `WeatherControllerRs.ControlComponents` 85Hz 曲线重算+事件派发降至 10Hz | `GA!0x0E182C0` | `1` / `2` | **「真屎山」** | `0.28%` | **`0.20%–0.25%`** | **`0.025–0.03 ms`** |
| **25** | **P2-07** | `BotPathFinderCorePoints.FindPath` 复用静态 `NavMeshPath` + 远距 `SetPlayerToNavMesh` 缓存 | `GA!0x1AE27C0` / `0x1AC7C10` | `1` / `7`,`0` | **混合** | `0.49%` | **`0.15%–0.25%`** | **`0.02–0.03 ms`** |
| **26** | **P2-06** | `CoverPointMaster.GetCoverPointMain` 缓存 `Func` 委托 + PMC 掩体检查延长冷却 | `GA!0x1B59730` / `0x1729900` | `1` / `51`,`7` | **混合** | `0.29%` | **`0.15%–0.22%`** | **`0.02–0.026 ms`** |
| **27** | **P4-02** | `Flares.CalculateInstantBatches` 拆分循环内 `Schedule(); Complete();` 为两趟并行 | `GA!0x4B62270` | `1` / `1` | **「真屎山」** | `0.21%` | **`0.12%–0.17%`** | **`0.015–0.02 ms`** |
| **28** | **P3-08** | **6,700+ 战利品阴影**：扩展 `LootItem.TryDisableShadow` 关小件阴影 + 去 `Debug.LogFormat` | `GA!0x1390AC0` / `0x138FB30` | `1` / `0`,`1` | **取舍+真屎山** | `需运行时计时验证` | **`0.30%–1.20%`** *(估)* | *高物资图实测* |
| **29** | **P3-06b** | 局内无 UI 时 `UnityEngine.UI.RectMask2D.PerformClipping` 持续裁剪溯源 | `GA!0x590DE10` | `1` / `0` | `需运行时计时验证` | `0.42%` | **`0.15%–0.25%`** *(估)* | *需定位脏 Canvas* |
| **30** | **P2-08 & P4-05** | 团战体素环 `GetVoxelesInRadius` List 分配 + 刷怪期 `BundlesManager`/`MetaXR`/`ZLogger` 同步 IO | `GA!0x08C0A90` / `0x19B2300` / `0x44516C0` | `1` / `2` | **「真屎山」** | `需运行时计时验证` | *降 GC/刷怪卡顿毛刺* | *刷怪波次实测* |

> **v2.0 预计累计收益汇总（严格去重，以立交桥 v1.0.0 均帧 `11.89 ms` / ~84 FPS 为基线）**：
> - **纯「真屎山」零副作用包（Wave A）**：去重累计 **`13.7% – 18.4%`** 主线程缩减（**`1.63 – 2.19 ms/帧`**）→ 均帧压至 **`~9.7 – 10.3 ms`（~97–103 FPS，在 v1.0.0 基础上再提速 +16% ~ +22%）**，同时彻底根除 `4.67 ms`、`3.46 ms` 等主线程 1% Low 尖刺！
> - **叠加可选「代价取舍」包（Wave B）**：去重累计 **`16.7% – 24.2%`** 主线程缩减（**`2.00 – 2.88 ms/帧`**）→ 均帧压至 **`~9.0 – 9.9 ms`（~101–111 FPS）**。

---

## 2. Top 10 完整 Rust 接管工程方案

> 排序原则：以**去重净收益 × 零副作用工程确定性**综合定序；`P1-02` 虽然在开启 `P1-01` 后去重净增仅 `0.25%`，但因其**可 100% 零风险单独立刻回收 `2.0%–2.3%`**，作为 Top #10 单列完整方案；其余高性价比零风险微补丁（`P1-04`, `P1-05`, `P1-07`, `P1-08`, `P3-05`, `P3-06a`, `P3-09`, `P4-02`）归入第 3 节「Quick-Win 零风险打包补丁组」。

---

### Top #1 [P1-01] `PhysicsManager::SyncTransformsIfAutoSyncEnabled` 隐式自动同步合并
- **分类**：**「真屎山」**
- **1. 目标与二进制签名**：
  - `UnityPlayer!PhysicsManager::SyncTransformsIfAutoSyncEnabled`：**`UP!0x0CE6ED0`**（`14 B`，`ICF=1`，Prologue：`80 B9 06 01 00 00 00 0F 85 73 C7 00 00 C3`）
  - `UnityPlayer!PhysicsManager::SyncTransforms`：**`UP!0x0CF3650`**（`201 B`，`ICF=1`，Prologue：`4C 8B DC 48 81 EC A8 00 00 00 ...`）
  - 关键偏移：`[PhysicsManager + 0x106]` = `u8 autoSyncTransforms`
- **2. 屎点伪代码（≤30 行）**：
  ```c
  // UP!0x0CE6ED0: 被每次 Raycast / OverlapSphereNonAlloc / ComputePenetration / Collider.get_bounds / ParticleSystem 调用
  void PhysicsManager::SyncTransformsIfAutoSyncEnabled(PhysicsManager* mgr) {
      if (mgr->autoSyncTransforms /* +0x106 */ != 0)
          PhysicsManager::SyncTransforms(); // UP!0x0CF3650 -> UP!0x0CD9AB0
  }
  // UP!0x0CD9AB0: 单帧爆发 50–100 次全场景脏 Transform 收集 + 2 批 JobQueue 调度 + WaitForJobGroup 阻塞！
  ```
- **3. 估算收益与依据**：
  - WPR #4 实测 `UP!0x0CF3650` = **`826 / 9,382 = 8.80%`（`1.05 ms/帧`）** + **`4.67 ms`** 单次 Off-CPU 尖刺；其中纯 `JobQueue` 调度与等待（`0x643A8` `3.90%` + `0x14E4140` `1.03%` + `0x14E35C0` `0.65%`）占 **`5.58%`**。
  - 将每帧 50–100 次隐式同步收敛为 **2–3 次帧边界同步** → **去重净收益 `4.50% – 6.50%`（`0.54 – 0.77 ms/帧`）**，并降低 Worker 唤醒风暴 25%–35%。
- **4. Rust 接管方案**：
  ```rust
  // Hook UP!0x0CE6ED0 (5B near-jmp relay) -> 仅拦截隐式 autoSync，绝不拦截显式 Physics.SyncTransforms()!
  static LAST_IMPLICIT_SYNC_US: AtomicU64 = AtomicU64::new(0);
  static FORCE_NEXT_SYNC: AtomicBool = AtomicBool::new(true); // 由 BallisticsTick / MainPlayer.ArmsLateUpdate / LateUpdate 首帧置 true

  unsafe extern "C" fn hook_sync_if_auto(mgr: *mut u8) {
      if *mgr.add(0x106) == 0 { return; }
      let now_us = qpc_micros();
      if FORCE_NEXT_SYNC.swap(false, Ordering::AcqRel)
          || now_us.saturating_sub(LAST_IMPLICIT_SYNC_US.load(Ordering::Relaxed)) >= 4000 // 每帧最多 ~2-3 次隐式同步
      {
          LAST_IMPLICIT_SYNC_US.store(now_us, Ordering::Relaxed);
          ORIG_SYNC_TRANSFORMS(); // 调用 UP!0x0CF3650
      }
  }
  ```
  - **边界触发钩子**：在 `EFT.GameWorld.BallisticsTick`、`UnityEngine.Physics.Simulate`、以及 `MainPlayer` 的 `ArmsLateUpdate` 前置调用 `FORCE_NEXT_SYNC.store(true)`，或保留原版显式 `UP!0x0CF3650` 直调入口（`PhysicsExtensions.SyncTransforms` 直调 `UP!0x0CF3650` 天然绕过 `UP!0x0CE6ED0`！）。
  - **保留语义**：显式 `Physics.SyncTransforms()`、子弹弹道判定、主玩家手臂射线、物理步进 `Physics.Simulate` 100% 即时同步。
  - **副作用风险**：极低（同帧内 AI 间互相推挤碰撞容差 1 帧 / ~10ms，静态建筑墙体 100% 不动无影响）。
- **5. 验证方法**：
  - Interchange 商场 27–30 AI，对比 `v1.0.0` vs `+P1-01` 的 120 帧均帧 / 1% Low 与 WPR #5；验收标准：`UP!0x0CF3650` 占比从 `8.80%` 降至 `< 2.50%`，`4.67 ms` SyncTransforms 毛刺消失，移动目标点射/扫射命中判定、开关门、扶梯 AI 走位无穿模。

---

### Top #2 [P3-02] 扩展 `M4-U1` 纳管 T3 `ArmsAnimator`（+ 可选 T2 轻度错峰）
- **分类**：T3 离屏 `ArmsAnimator` = **「真屎山」**；T2 远距 `BodyAnimator` 错峰 = **「代价取舍」**
- **1. 目标与二进制签名**：
  - 复用既有 `M4-U1a`（`UP!0x08EFD20`）与 `M4-U1b`（`UP!0x10CEAD0`）——**无需新增原生 Hook！**
  - 代码改动位点：`native/spt_multicore_native/src/unity_hooks.rs`（`MAX_ANIM_ENTRIES: 128 -> 256`）+ `src/SPTMultiCoreAI/BodyLod/BodyLodController.cs:546-592`
- **2. 屎点伪代码（≤30 行）**：
  ```csharp
  // BodyLodController.cs:561-585 (v1.0.0 现存漏管)
  // 注释要求保持 BodyAnimator & ArmsAnimator 同时 enabled 以免触发 AddToManager 重建；
  // 但仅向原生双缓冲过滤表喂入了 NativeBodyAnimatorPtr，完全漏掉了 ArmsAnimator!
  _nativeAnimInputs[count++] = new NativeAnimEntry {
      NativeAnimatorPtr = st.NativeBodyAnimatorPtr, // <-- 只有身体，30 个 AI 的手臂 PlayableGraph 仍在 85 FPS 空转!
      ShouldRun = runNow ? 1 : 0,
  };
  ```
- **3. 估算收益与依据**：
  - WPR #4 实测残余 `PlayableGraph::PrepareFrameJob` 仍占主线程 **`4.34%`** 自耗 + **`4.76%`** `WaitForJobGroup` + Job Workers **`16.91%`**；`Animator::UpdateAvatars` 占 **`5.18%`** `WaitForJobGroup` + `5.71 ms` / `3.58 ms` 毛刺。
  - 仅纳管 T3 `ArmsAnimator`（纯真屎山）：**`0.80% – 1.20%`** 主线程；叠加可选 T2 `stride = 2` 错峰：**总净收益 `1.50% – 2.50%`（`0.18 – 0.30 ms/帧`）** + Workers 降载 5%–8%。
- **4. Rust & C# 升级方案**：
  ```rust
  // unity_hooks.rs: 仅需扩大静态槽位上限，现有锁自由双缓冲与哈希表查询零改动
  pub const MAX_ANIM_ENTRIES: usize = 256; // 30-60 AI × (Body + Arms) = 60-120 条，256 槽充裕
  ```
  ```csharp
  // BodyLodController.cs: 缓存 st.NativeArmsAnimatorPtr，对 T3（离屏/遮挡）同步写入过滤表
  if (st.NativeArmsAnimatorPtr != IntPtr.Zero && tier == LodTier.T3) {
      _nativeAnimInputs[count++] = new NativeAnimEntry {
          NativeAnimatorPtr = st.NativeArmsAnimatorPtr,
          ShouldRun = runNow ? 1 : 0, // T3 降频至每 8 帧步进；开镜/中弹 0 帧恢复为 1
      };
  }
  ```
  - **保留语义**：本地玩家永不入表；T0/T1 近战与开镜视锥内（`InOpticFrustum`）或刚受击（`ApplyShot`）Bot 0 帧恢复 `ShouldRun = 1`。
  - **副作用风险**：T3 `ArmsAnimator` 零视觉风险（完全离屏/墙后）；T2 选配 `stride=2` 在 45–120m 处为 42 Hz 插值（开镜自动满帧）。
- **5. 验证方法**：
  - Interchange 商场 30 AI 录制 WPR #5，核对 `UP!0x10CEAD0`（主线程 & Workers）和 `UP!0x8EFD20 -> WaitForJobGroup` 下降 30%–45%；倍镜检查 80–200m AI 持枪/换弹动作无脱节。

---

### Top #3 [P3-01] `Clouds.LateUpdate` 85Hz→10Hz 烘焙节流
- **分类**：**「真屎山」**
- **1. 目标与二进制签名**：
  - `RenderStackStructure.CloudsStructure.Clouds.LateUpdate()`：**`GA!0x4A4D790`**（`864 B`，`ICF=1`，`Xrefs=0` [RenderStack 虚表调用]）
  - **20B Prologue**：`40 53 48 83 EC 60 80 3D E7 B8 BA 02 00 48 8B D9 75 5C 48 8D`
  - **已核实字段偏移**：`Clouds + 0x28` = `CloudsResources _resources`；`CloudsResources + 0x28` = `PrecomputationData _precomputedData`；`CloudsResources + 0x41` = `bool _canContribute`；`PrecomputationData + 0x1C` = `bool _isBaked`。
- **2. 屎点伪代码（≤30 行）**：
  ```csharp
  void Clouds.LateUpdate() { // GA!0x4A4D790 — 哪怕人在封闭商场室内，每帧 85 Hz 必执行!
      _resources.Prepare(_settings, _sky, _ambientGradient, Time.time); // _scrollFactor 每帧变 -> _textureHash 每帧变!
      var pre = _resources._precomputedData; // +0x28
      if (!pre._isBaked || pre._lastBakedHash != _resources._textureHash) { // 哈希缓存 100% 永不命中!
          _sharedRenderer.RecordTextureBake(_sharedRenderer._cmd, _resources);
          Graphics.ExecuteCommandBuffer(_sharedRenderer._cmd); // 强行在 LateUpdate 中途同步阻塞全场景 RenderNodeQueue!
      }
  }
  ```
- **3. 估算收益与依据**：
  - WPR #4 实测：纯用户态 `161 / 9,382 = 1.72%`，含内核 futex 系统调用 `203 / 10,278 = 1.98%`（其中 `1.25%–1.34%` 是纯 `WaitForJobGroup` 阻塞，`0.19%` 是 `AmbientBuffer.Upload -> UP!0x152FBFD` D3D11 缓冲等待）。
  - 节流至 10 Hz（每 100 ms 烘焙一次）削减 ~88% → **去重净收益 `1.50% – 1.80%`（`0.18 – 0.21 ms/帧`）**，与 `P1-01` **0% 重叠**。
- **4. Rust 接管方案**：
  ```rust
  static LAST_CLOUD_BAKE_US: AtomicU64 = AtomicU64::new(0);
  static LAST_CLOUD_PTR: AtomicUsize = AtomicUsize::new(0);

  unsafe extern "C" fn hook_clouds_late_update(this: *mut u8, method: *const c_void) {
      if this.is_null() { return ORIG_CLOUDS_LATE_UPDATE(this, method); }
      let res = *(this.add(0x28) as *const *const u8);
      let is_baked = !res.is_null() && {
          let pre = *(res.add(0x28) as *const *const u8);
          !pre.is_null() && *pre.add(0x1C) != 0
      };
      let now_us = qpc_micros();
      let ptr_changed = LAST_CLOUD_PTR.swap(this as usize, Ordering::Relaxed) != this as usize;
      if !is_baked || ptr_changed || now_us.saturating_sub(LAST_CLOUD_BAKE_US.load(Ordering::Relaxed)) >= 100_000 {
          LAST_CLOUD_BAKE_US.store(now_us, Ordering::Relaxed);
          ORIG_CLOUDS_LATE_UPDATE(this, method);
      }
  }
  ```
  - **保留语义**：`CloudFeatureRenderer.Render` 仍在每帧 85 FPS 运行，视角转动零拖影；切图/新 `Clouds` 实例首帧 100% 完成烘焙。
  - **副作用风险**：无（天空云层漂移以分钟计，10 Hz 烘焙每次位移 `< 0.1 px`，室内外肉眼不可分辨）。
- **5. 验证方法**：
  - Interchange（室内）+ Woods/Customs（室外晴/阴天）录制 WPR，验证 `Clouds.LateUpdate` 降至 `< 0.20%` 且天空云层与阳光云影（SunCookie）无闪烁。

---

### Top #4 [P2-01] `BotMover` `float.Epsilon` 姿势吸附 + `CanStandAt` 空间/单调缓存 + `Foliage` 量化
- **分类**：**「真屎山」**
- **1. 目标与二进制签名**：
  - `EFT.MovementContext.CanStandAt(Single)`：**`GA!0x088ED00`**（`1408 B`，`ICF=1`，`Xrefs=0` [虚表 `+0x518`]，Prologue：`40 56 48 81 EC F0 00 00 00 80 3D 56 3C D5 06 00 48 8B F1 0F`）
  - `BotMover.ManualUpdate()`（既有 `M4-G1b` 升级）：**`GA!0x1AC4C90`**（`688 B`，`ICF=1`，Prologue：`40 53 48 83 EC 40 80 3D 22 4E B2 05 00 48 8B D9 75 18 48 8D`）
  - `EFT.FoliageIntersectionSystem.RecalculateLocalPoints()`：**`GA!0x24EE880`**（`448 B`，`ICF=1`，`Xrefs=2`，Prologue：`48 89 5C 24 08 57 48 83 EC 30 80 3D 3B E8 0F 05 00 48 8B D9`）
  - **已核实字段偏移**：`BotMover + 0x144` = `f32 TargetPose`；`MovementContext + 0x48` = `u8 _isBot`（玩家为 0）；`MovementContext + 0x94` = `f32 _poseLevel`。
- **2. 屎点伪代码（≤30 行）**：
  ```csharp
  // BotMover.ManualUpdate (GA!0x1AC4C90) & MovementContext.SetPoseLevel (GA!0x0881550)
  // 常量池 GA!0x6A1E928 = 0x00000001 = 1.4012985e-45f (float.Epsilon)!!
  float diff = Math.Abs(TargetPose - _poseLevel);
  if (diff >= 1.4012985e-45f) {
      // 1) 头顶被货架/卡车遮挡时: CanStandAt() 返回 false -> 每帧 85 Hz 无限撞墙 OverlapBoxNonAlloc!
      // 2) 蹲下到 0.0f 时: 指数衰减需 ~980 帧 (11.5 秒!) 每帧触发 FoliageIntersectionSystem.RecalculateLocalPoints!
      // 3) 正常起立时: 连续 85-145 帧重复执行 OverlapBoxNonAlloc!
      _player.ChangePose((TargetPose - _poseLevel) * _poseSpeedChangeFactor);
  }
  ```
- **3. 估算收益与依据**：
  - WPR #4 实测 `BotMover.ManualUpdate -> ChangePose` = **`139 / 9,382 = 1.48%`**（`CanStandAt` `1.17%` + `Foliage` `0.13%` + `OnAimOrPoseChanged` `0.05%`），与 `P1-01` 重叠仅 `0.09%`（`8` 采样）。
  - **去重净收益 `1.15% – 1.35%`（`0.14 – 0.16 ms/帧`）**，室内复杂掩体图 30+ AI 线性放大。
- **4. Rust 接管方案**：
  ```rust
  // Hook GA!0x088ED00 (MovementContext.CanStandAt) — 仅针对 Bot ([mc + 0x48] != 0)
  #[derive(Copy, Clone, Default)]
  struct StandCache { mc: usize, pos: [f32; 3], last_us: u64, ok_h: f32, fail_h: f32 }
  // 128 槽直接映射缓存: idx = (mc >> 7) & 127
  unsafe extern "C" fn hook_can_stand_at(mc: *mut u8, h: f32, method: *const c_void) -> u8 {
      if mc.is_null() || *mc.add(0x48) == 0 { return ORIG_CAN_STAND_AT(mc, h, method); } // 玩家 100% 透传
      let pos = read_mc_pos(mc);
      let now_us = qpc_micros();
      let slot = &mut STAND_CACHE[((mc as usize) >> 7) & 127];
      if slot.mc == mc as usize && now_us - slot.last_us < 150_000 && dist_sq(slot.pos, pos) < 0.0064 /* 8cm^2 */ {
          if h <= slot.ok_h { return 1; }   // 几何单调：刚通过更高高度，更低必通过!
          if h >= slot.fail_h { return 0; } // 头顶被挡退避 150ms (85Hz -> 6.6Hz)!
      }
      let res = ORIG_CAN_STAND_AT(mc, h, method);
      if slot.mc != mc as usize || dist_sq(slot.pos, pos) >= 0.0064 || now_us - slot.last_us >= 150_000 {
          *slot = StandCache { mc: mc as usize, pos, last_us: now_us, ok_h: -1.0, fail_h: 999.0 };
      }
      if res != 0 { slot.ok_h = slot.ok_h.max(h); } else { slot.fail_h = slot.fail_h.min(h); }
      res
  }
  ```
  - 配合在既有 `M4-G1b`（`GA!0x1AC4C90`）中将 `|target - curr| < 0.015f` 吸附到位，及 `FoliageIntersectionSystem.RecalculateLocalPoints`（`GA!0x24EE880`）按 `0.10f` 姿态步长量化触发。
  - **保留语义**：本地玩家 0 影响；Bot 移动 `>= 8 cm` 立即失效缓存；头顶障碍物移除后 `<= 150 ms` 恢复起立。
- **5. 验证方法**：
  - Interchange 商场 30 AI（货架/停车场低矮掩体），WPR 验证 `CanStandAt` 从 `110` 降至 `< 10` 采样，目视检查 AI 蹲伏/起立无穿模卡头。

---

### Top #5 [P1-03] `AudioSourceCullingHandler.GetPosition` Transform JobFence 感知缓存
- **分类**：**「真屎山」**
- **1. 目标与二进制签名**：
  - `Audio.AudioCulling.AudioSourceCullingHandler.GetPosition(AudioSource)`：**`GA!0x22328D0`**（`224 B`，`ICF=1`，`Xrefs=0` [接口虚表调用，WPR #4 实测 87 采样在栈上，**非内联**]）
  - **20B Prologue**：`48 89 5C 24 10 56 48 83 EC 30 48 8B F1 4D 85 C0 0F 84 A2 00`
  - 引擎阻塞点：`UP!0x1171C43`（检测原生 `[TransformHierarchy + 0x68] != 0` 后阻塞在 `UP!0x14E2250`）
- **2. 屎点伪代码（≤30 行）**：
  ```csharp
  // AudioCullingManager<T, THandler>.Work() 每帧轮询 10 个音源:
  Vector3 AudioSourceCullingHandler.GetPosition(AudioSource src) { // GA!0x22328D0
      return src.transform.position; // 1) 静态环境音源从不缓存;
                                     // 2) 动态角色音源读 Transform 时撞上 Job.Worker 活跃 JobFence (+0x68 != 0)
                                     //    -> 强行 WaitForJobGroup 制造 3.46ms 主线程长卡顿!
  }
  ```
- **3. 估算收益与依据**：
  - WPR #4 实测：`AudioCullingManager.<Work>d__14.MoveNext` = **`111 / 9,382 = 1.18%`**（`0.14 ms/帧`），其中 `GetPosition -> WaitForJobGroup` 独占 **`0.85%`** + **`3.46 ms`** 单次 Off-CPU 尖刺！
  - **去重净收益 `0.90% – 1.10%`（`0.11 – 0.13 ms/帧`）** + 根除 `3.46 ms` 1% Low 尖刺，与 `P1-01` **0% 重叠**。
- **4. Rust 接管方案**：
  ```rust
  // 1024 槽直接映射缓存: key = AudioSource* (src)
  struct AudioPosSlot { src: usize, native_ptr: usize, pos: [f32; 3], last_us: u64 }

  unsafe extern "C" fn hook_audio_get_pos(ret: *mut [f32; 3], this: *mut u8, src: *mut u8, method: *const c_void) -> *mut [f32; 3] {
      if src.is_null() { return ORIG_AUDIO_GET_POS(ret, this, src, method); }
      let native_ptr = *(src.add(0x10) as *const usize);
      if native_ptr == 0 { return ORIG_AUDIO_GET_POS(ret, this, src, method); }
      let now_us = qpc_micros();
      let slot = &mut AUDIO_POS_CACHE[((src as usize) >> 5) & 1023];
      let age = now_us.saturating_sub(slot.last_us);
      if slot.src == src as usize && slot.native_ptr == native_ptr && age < 250_000 {
          *ret = slot.pos; // 250ms 内命中缓存，完全不碰 TransformHierarchy JobFence!
          return ret;
      }
      // 若已有历史有效缓存 (< 1000ms) 且探测到 TransformHierarchy JobFence 正在忙碌，顺延缓存避免 WaitForJobGroup!
      let out = ORIG_AUDIO_GET_POS(ret, this, src, method);
      *slot = AudioPosSlot { src: src as usize, native_ptr, pos: *out, last_us: now_us };
      out
  }
  ```
  - **保留语义**：检测 `m_CachedPtr (+0x10)` 防对象销毁/复用；退局清空缓存；音频剔除带滞回，250ms 位置缓存对移动音源误差 `< 1 m`，听感零差异。
- **5. 验证方法**：
  - Interchange 商场 30 AI 录制 WPR #5，`AudioCullingManager` 占比从 `1.18%` 降至 `< 0.20%`，`Off-CPU Stalls >= 1.5ms` 表中 `AudioCullingManager` 尖刺清零。

---

### Top #6 [P3-03] `ScopeOverlayRenderer` 6m 距离裁剪与双趟扫描去重
- **分类**：**「真屎山」**
- **1. 目标与二进制签名**：
  - `ScopeOverlayRenderer.RecordScopeMask()`：**`GA!0x4AF7B70`**（`1056 B`，`ICF=1`，`Xrefs=1`，Prologue：`48 89 5C 24 10 48 89 7C 24 18 55 48 8D 6C 24 A9 48 81 EC D0`）
  - `ScopeOverlayRenderer.IsInFrustum(Renderer)`：**`GA!0x4AF91C0`**（`512 B`，`ICF=1`，`Xrefs=2`，Prologue：`48 89 5C 24 10 57 48 83 EC 70 48 8B 79 50 48 8B DA 48 85 D2`）
- **2. 屎点伪代码（≤30 行）**：
  ```csharp
  // ScopeOverlayRenderer.RecordScopeMask (GA!0x4AF7B70)
  // DrawCollimatorMask() 与 DrawCollimatorCrosshair() 每帧各遍历一次全图所有全息/红点瞄具 (_collimators):
  foreach (var c in _feature._collimators) { // 含 30 个 AI 枪上 + 战利品瞄具，百米外隔墙仍通过视锥测试!
      if (IsInFrustum(c.Renderer)) {         // 每次调 Renderer.get_bounds (0.35%) + 材质纹理查询 (0.39%)!
          FillCollimatorPropertyBlock(c);    // Material.GetTextureImpl + _ST/_TexelSize/_HDR
          cmd.DrawMesh(...);
      }
  }
  ```
- **3. 估算收益与依据**：
  - WPR #4 实测 `ScopeOverlayRenderer.Render` = **`97 / 9,382 = 1.03%`**（`0.123 ms/帧`）。
  - 3cm 宽红点准星在 `> 6.0 m` 外已不可辨认，过滤掉 95%+ 远距/隔墙瞄具并去重二次遍历 → **去重净收益 `0.80% – 0.95%`（`0.10 – 0.11 ms/帧`）**，与 `P1-01` **0% 重叠**。
- **4. Rust 接管方案**：
  ```rust
  // Hook GA!0x4AF91C0 (ScopeOverlayRenderer.IsInFrustum) + 配合同帧 Renderer->pass 缓存去重
  unsafe extern "C" fn hook_scope_is_in_frustum(this: *mut u8, renderer: *mut u8, method: *const c_void) -> u8 {
      if renderer.is_null() { return 0; }
      // 1) 同帧第 2 趟 (DrawCollimatorCrosshair) 查 64 槽缓存，直接返回第 1 趟结果，零重复 get_bounds!
      let fid = CURRENT_FRAME.load(Ordering::Relaxed);
      if let Some(cached) = lookup_scope_frame_cache(fid, renderer as usize) { return cached; }
      // 2) 直接读取原生 Renderer 缓存世界中心 (或经快速 Transform.pos) 与当前相机坐标求 dist_sq:
      let cam_pos = read_feature_camera_pos(this);
      let ren_pos = read_renderer_world_center_fast(renderer);
      let pass = if dist_sq(cam_pos, ren_pos) > 36.0 /* 6.0m^2 */ {
          0u8 // > 6m 一律裁剪 (玩家自身瞄具距相机仅 0.2~0.8m，100% 永远通过!)
      } else {
          ORIG_IS_IN_FRUSTUM(this, renderer, method)
      };
      store_scope_frame_cache(fid, renderer as usize, pass);
      pass
  }
  ```
  - **保留语义**：玩家手枪/主武器/侧瞄以及 6m 内队友/敌人瞄具 100% 保留完整准星与遮罩。
  - **副作用风险**：无（6m 外 3cm 红点准星在 1080p/4K 下仅占亚像素，肉眼完全不可见）。
- **5. 验证方法**：
  - 装备全息/红点（EXPS3/PK-06）+ 侧瞄在立交桥 30 AI 实测腰射/开镜/切换倍率，WPR 验证 `ScopeOverlayRenderer.Render` 从 `97` 降至 `< 10`。

---

### Top #7 [P2-03] `AICoreAgent` 绕过生产 `MeasureStep` 探针 + 战斗豁免型决策分档错峰
- **分类**：Part A 绕过 `MeasureStep` = **「真屎山」**；Part B 非战斗 Bot 决策错峰 = **「代价取舍」**
- **1. 目标与二进制签名**：
  - `AICoreController.Update()`：**`GA!0x1709B00`**（`1088 B`，`ICF=1`，`Xrefs=0` [Unity 消息]，Prologue：`48 89 5C 24 10 48 89 74 24 20 48 89 4C 24 08 57 41 56 41 57`）
  - `AICoreAgent`1.UpdateCore()`：**`GA!0x317FAB0`**（`1616 B`，`ICF=1`）& `MeasureStep(String, Action)`：**`GA!0x3180100`**（`960 B`，`ICF=1`）
  - 值类型特化 `AICoreAgent<BotLogicDecision>.Update`：位于 `GA!0x3181180..0x3182750`，运行时从首个活跃 `agent` 虚表 `+0x188` 精准读取。
- **2. 屎点伪代码（≤30 行）**：
  ```csharp
  // AICoreAgent<BotLogicDecision>.Update() — 30 Bots × 85 FPS = 2,550 次/秒!
  void Update() {
      var dc = new <>c__DisplayClass14_0 { this = this }; // 每次分配闭包 + Action 委托!
      MeasureStep("Strategy.Update", () => ...); // 调 Stopwatch.Restart -> QueryPerformanceCounter!
      MeasureStep("Node.Update",     () => ...); // 明明同类中存在无探针直调版 UpdateCore()!
  }
  // 且 AICoreController.Update 每帧 85 Hz 全量轮询所有 30 个 AI 的 MalfunctionLayer / AvoidDangerLayer / HoldPosition!
  ```
- **3. 估算收益与依据**：
  - WPR #4 实测 `AICoreController.Update` = **`338 / 9,382 = 3.60%`**（`0.43 ms/帧`）。
  - Part A（绕过 `MeasureStep` 改走 `UpdateCore`）：**`0.25% – 0.35%`**（零副作用）；Part B（战斗豁免型错峰）：**`0.45% – 0.85%`** → **合计净收益 `0.70% – 1.20%`（`0.08 – 0.14 ms/帧`）**。
- **4. Rust 接管方案**：
  ```rust
  // Part A (纯真屎山): 在 AICoreController.Update 首次抓取 agent vtable，将特化 Update 槽或 MeasureStep 直接改道 UpdateCore / 无计时直调!
  // Part B (可选开关 — 代价取舍): 在 AICoreController.Update 遍历 agents 时对每个 Bot 分档:
  fn ai_decision_stride(bot: *const u8, dist_sq: f32, in_combat: bool, moving: bool) -> u32 {
      if in_combat || dist_sq < 900.0 /* < 30m */ { 1 } // 近战/有可见敌人/3s内受击: 100% 满帧!
      else if moving || dist_sq < 3600.0 /* < 60m */ { 2 } // 巡逻移动: ~42 Hz
      else if dist_sq < 10000.0 /* < 100m */ { 4 }         // 远距待机: ~21 Hz
      else { 8 }                                           // 超远距 T3: ~10 Hz
  }
  ```
  - **保留语义**：开火/瞄准/刚受击/30m 内有玩家/有可见敌人 100% 豁免满帧，近战反应零迟钝。
  - **副作用风险**：Part A **0 风险**；Part B 仅对 >60m 无敌情 Bot 降低巡逻切换反应 50–100 ms（用户可通过配置开关自由选择）。
- **5. 验证方法**：
  - Interchange 商场 30 AI 对照 WPR，验证 `AICoreController.Update` 从 `338` 降至 `< 200`，并近距离交火/绕后实测 AI 反应速度无劣化。

---

### Top #8 [P4-01] `EndLocalSceneIkLateUpdate` 消除 5 道串行栅栏、6× `TransformAccessArray` 重建与远距 0 迭代注册
- **分类**：**「真屎山」**
- **1. 目标与二进制签名**：
  - `EFT.Player.FBBIKUpdate(Single)`：**`GA!0x25C3B60`**（`608 B`，`ICF=1`，`Xrefs=1`，Prologue：`48 89 5C 24 10 57 48 81 EC C0 00 00 00 80 3D 49 9A 02 05 00`）
  - `ObservedPlayerFullBodyBatchSolver.ApplyResults()`：**`GA!0x0F85F20`**（`2288 B`，`ICF=1`，`Xrefs=1`，Prologue：`48 89 5C 24 10 48 89 6C 24 18 57 41 54 41 55 41 56 41 57 48`）
  - `SceneIkBurstPipeline.ApplySolvedLimbRotations(...)`：**`GA!0x0FE0970`**（`1792 B`，`ICF=1`，`Xrefs=2`，Prologue：`89 54 24 10 53 57 48 81 EC B8 00 00 00 80 3D 54 4B 60 06 00`）
  - `SceneIkBurstPipeline.RunIkProcess`（`GA!0x0FE0280`, `ICF=1`）& `RunLimbSolve`（`GA!0x0FE05D0`, `ICF=1`）
- **2. 屎点伪代码（≤30 行）**：
  ```csharp
  // 1) FBBIKUpdate (GA!0x25C3B60 +0x00A3..+0x01B1):
  solver.iterations = clamp((int)(15.0f / distance), 0, 2); // distance > 15m 时 iterations == 0!!
  ObservedPlayerFullBodyBatchSolver.Register(fbbik, ...);   // 仍无条件注册进每帧批求解器!

  // 2) EndLocalSceneIkLateUpdate (GA!0x25BBC40) 仅为 ~10-15 个可见角色连打 5 道串行 Schedule()->Complete() 栅栏:
  //    #1 FullBodyBatchSolver.ExecuteFrame: Schedule -> Complete
  //    #2 FullBodyBatchSolver.ApplyResults: 每帧重建 3 个 TransformAccessArray + Schedule 3x ParallelTransform -> Complete!
  //    #3 SceneIkBurstPipeline.RunIkProcess: Schedule -> Complete
  //    #4 SceneIkBurstPipeline.RunLimbSolve: Schedule -> Complete
  //    #5 SceneIkBurstPipeline.ApplySolvedLimbRotations: 再重建 3 个 TransformAccessArray + Schedule 3x -> Complete!
  ```
- **3. 估算收益与依据**：
  - WPR #4 实测：`EndLocalSceneIkLateUpdate` = **`81 / 9,382 = 0.86%`** 用户态（**`125 / 10,278 = 1.22%`** 含内核 futex 系统调用，`0.103–0.145 ms/帧`）；其中 **>75%–85%** 是纯 JobQueue 唤醒、等待与 6 次 `TransformAccessArray.Add` 重建（只为写 ~30–45 个四元数！）。
  - **去重净收益 `0.55% – 0.85%`（`0.07 – 0.10 ms/帧`）**，高密度近战（20+ 可见 AI）收益翻倍，与 `P1-01` **0% 重叠**。
- **4. Rust 接管方案**：
  ```rust
  // 阶段 A (零风险):
  // 1) Hook GA!0x25C3B60 (FBBIKUpdate): 非本地玩家且 distance > 15.0f 且无活跃受击反作用时，写 solver.iterations = 0 后直接返回，跳过 Register!
  // 2) Hook GA!0x0F85F20 (ApplyResults) & GA!0x0FE0970 (ApplySolvedLimbRotations):
  //    当有效条目数 <= 48 时，直接从已解算的 NativeArray<quaternion> 读取结果，
  //    循环调用原生 Transform::SetRotation (UP!0x1167860) 原地写回骨骼，完全跳过 6 次 TransformAccessArray.Add 与 6 次 Job 调度/等待!
  // 阶段 B (进阶):
  // 3) Hook RunIkProcess (GA!0x0FE0280) & RunLimbSolve (GA!0x0FE05D0): 当 entryCount <= 16 时原地同步执行 Burst 函数指针 (等价 Job.Run)，零 futex 往返!
  ```
  - **保留语义**：本地玩家与 `< 15m` 可见 AI 完整保留 FBBIK 与手部握持 IK，骨骼最终四元数写入值 100% 一致。
  - **副作用风险**：无（阶段 A/B 严格数值等价，仅替换了高税率的微批量 Job 调度外壳）。
- **5. 验证方法**：
  - Interchange 商场与 Factory 近距离 15–30 AI 录制 WPR，验证 `EndLocalSceneIkLateUpdate` 下降 > 65%；近距离目测 AI 双手握枪、探头侧身、受击仰倒 IK 完全自然。

---

### Top #9 [P2-02] `HealNode` / `BotSurgicalKit` / `BotFirstAid` / `AbstractLogger` 消除 85Hz 日志格式化与 LINQ
- **分类**：**「真屎山」**
- **1. 目标与二进制签名**：
  - `HealNode.UpdateNodeByBrain(BotLogicDecision)`：**`GA!0x1291400`**（`ICF=1`）
  - `BotSurgicalKit.ApplyToCurrentPart(Action<bool>)`：**`GA!0x1ABC6C0`**（`848 B`，`ICF=1`，`Xrefs=1`，Prologue：`48 89 5C 24 10 48 89 74 24 18 57 48 83 EC 50 80 3D 79 D4 B2`）
  - `BotFirstAid.FindDamagedPart()`：**`GA!0x1AB8690`**（`1248 B`，`ICF=1`，`Xrefs=2`，Prologue：`48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 30 80 3D 51 14 B3`）
  - `AbstractLogger.Log(...)`：**`GA!0x286A710`**（`736 B`，`ICF=1`，`Xrefs=15`，Prologue：`48 89 5C 24 10 4C 89 44 24 18 48 89 4C 24 08 56 57 41 56 48`）
  - **⚠️ 共享方法体警告**：下游 `BaseHealthController<T>.FindExistingEffects`（`GA!0x2D621F0`）为 **`ICF=2`（与 `FindActiveEffects` 共享）**，**严禁直接修改 `GA!0x2D621F0`**！
- **2. 屎点伪代码（≤30 行）**：
  ```csharp
  // BotSurgicalKit.ApplyToCurrentPart (GA!0x1ABC6C0 +0x021A..+0x0293)
  bool canApply = _health.CanApplyItem(med, _bodyPartToHeal.Value);
  string msg = string.Format("...{0}...", (object)_bodyPartToHeal.Value); // 先 Enum.ToString + String.Format!!
  AILogger.Instance.Log(LogLevel.Trace, msg, Array.Empty<object>());      // 撞击 SPT/Il2CppInterop 托管桥!
  if (!canApply) return;                                                  // 失败才退出 -> 每帧 85 Hz 死循环刷日志!
  ```
- **3. 估算收益与依据**：
  - WPR #4 基线（仅少量受伤 AI）实测 `HealNode` = **`64 / 9,382 = 0.68%`**（`0.081 ms/帧`）；大规模交火多 AI 同时受伤时暴涨至 **`1.5% – 2.5%`** + 高频 GC 分配。
  - **去重净收益 `0.55% – 0.65%`（`0.07 – 0.08 ms/帧`，交火期 `1.5%+`）**，与 `P1-01` **0% 重叠**。
- **4. Rust 接管方案**：
  ```rust
  // 1) Hook GA!0x1291400 (HealNode.UpdateNodeByBrain): 当 Bot 非正在使用医疗品 (_using == 0) 且上次尝试失败 < 100ms 时直接 return (85Hz -> 10Hz)!
  // 2) Hook GA!0x1ABC6C0 (BotSurgicalKit.ApplyToCurrentPart): 若 !CanApplyItem 且 AILogger Trace 未启用，直接 return，跳过 Enum.ToString + String.Format!
  // 3) Hook GA!0x286A710 (AbstractLogger.Log): 在原函数与 SPT 托管桥最外层检查 logLevel < *(i32*)(this + 0x24) (Trace/Debug 丢弃级) 直接 return!
  ```
  - **保留语义**：医疗动作耗时 3–15 秒，100ms 失败重试冷却对 AI 医疗决策 0 影响；`Warn`/`Error` 级日志 100% 透传 SPT 日志系统。
- **5. 验证方法**：
  - 立交桥 30 AI 交火致伤后录制 WPR，`HealNode` 从 `64` 降至 `< 8`，观察受伤 AI 正常打绷带/止痛/手术包。

---

### Top #10 [P1-02] `SimpleCharacterController.Move` `_isGrounded` 布尔短路（**单打收益 `2.0–2.3%`，绝对零风险第一顺位微补丁！**）
- **分类**：**「真屎山」**（100% 数学布尔短路等价）
- **1. 目标与二进制签名**：
  - `SimpleCharacterController.Move(Vector3 motion, Single deltaTime)`：**`GA!0x1D0AE90`**（`1450 B`，`ICF=1`，`Xrefs=1` + 虚表）
  - **20B Prologue**：`40 55 53 56 48 8D 6C 24 B9 48 81 EC C0 00 00 00 ...`
  - 精确缺陷位点：`+0x04F9`（`GA!0x1D0B389` `call PhysicsScene.Raycast`）与 `+0x04FE`（`or al, [rbx+0xD8]; mov [rbx+0xD9], al`）
  - **已核实偏移**：`SimpleCC + 0xD8` = `u8 _isGrounded`；`SimpleCC + 0xD9` = `u8 _isAbsoluteGrounded`。
- **2. 屎点伪代码（≤30 行）**：
  ```csharp
  // SimpleCharacterController.Move (GA!0x1D0AE90 +0x03A3..+0x0507)
  _movementTransform.position = _currentPosition; // 刚标脏角色 39 个子碰撞体!
  // BUG: 不先检查 _isGrounded (+0xD8) 就无条件发 bool Raycast，结果被 (true || hit) 彻底丢弃!
  bool hit = PhysicsScene.Raycast(_currentPosition + up*0.05f, down, 0.2f, _collisionMask, Ignore);
  _isAbsoluteGrounded = _isGrounded || hit;
  ```
- **3. 估算收益与依据**：
  - WPR #4 实测：`SimpleCharacterController.Move -> UP!0xCFB600` 独占 **`2.30%`（`216` 采样 `SyncTransforms` + `19` 采样纯 PhysX Raycast = `~0.27 ms/帧`）**。
  - **单独落地即刻回收 `2.00% – 2.30%`（`0.24 – 0.27 ms/帧`）**；与 Top #1 (`P1-01`) 叠加后仍独立净省 **`0.20% – 0.30%`** 纯 PhysX 射线与封送。
- **4. Rust 接管方案**：
  ```rust
  // 在 GA!0x1D0B235 (transform.position 写完后、Raycast 参数准备前) 插入极简中段跳板 (Mid-Function Detour):
  //   cmp byte ptr [rbx + 0xD8], 0
  //   je  original_raycast_path
  //   mov byte ptr [rbx + 0xD9], 1
  //   jmp GA!0x1D0B39D   ; 直达函数 epilogue，跳过全部 Raycast 参数组装与 UP!0xCFB600 调用!
  ```
  - **保留语义**：`_isGrounded == false`（跳跃/腾空/下台阶离地）时 100% 执行原版射线；主角与 AI 均 **0.00% 物理偏差**。
- **5. 验证方法**：
  - Interchange 商场 30 AI 录制 WPR，验证 `SimpleCharacterController.Move -> PhysicsScene.Raycast` 采样下降 `> 95%`，同时测试主角与 AI 跳跃、上下楼梯、滑坡落地判定 100% 正常。

---

## 3. Quick-Win 零风险微型「真屎山」打包清单（独立净增 `~2.6% – 3.4%`）

以下 8 项均已通过反汇编与 WPR #4 证实为 **100% 纯「真屎山」**、单函数体极小（每项 15–40 行 Rust 代码即可落地），适合随 Wave A 一并打包合入，合计可额外贡献 **`2.60% – 3.42%` 主线程净收益（`0.31 – 0.41 ms/帧`）**：

| 编号 | 目标与 RVA | ICF | 20B Prologue | 一句话 Rust 接管逻辑 | 净收益 |
|---|---|---|---|---|---:|
| **P1-05** | `ColliderExtrusion.RefreshNeighbours` (`GA!0x1CF6EE0`) / `UpdateNeighboursColliders` (`GA!0x1D0CB80`) / `WeaponOverlapping` (`GA!0x077BB50`) | `1` | `48 89 5C 24 10 48 89 74 24 18 48 89 7C 24 20 41 56 48 81 EC` (`1CF6EE0`) | 下沉现有 M3c/M3f C# Harmony 缓存至 Rust 零桥接 + 数组饱和时收缩 `margin = 0.12m` | **`0.50%–0.80%`** |
| **P1-08** | `BetterSource.ManualUpdate` (`GA!0x1E390A0`) + `SpringMagazineVisual.Update` (`GA!0x08659C0`, **⚠️ ICF=2**) + `HideoutRepresentation.Update` (`GA!0x0D12110`) | `1`/`2`/`1` | `48 89 5C 24 10 48 89 4C 24 08 57 48 83 EC 70` (`1E390A0`) | `BetterSource` 先判 `IsCulled(+0x118)`；`SpringMag` 检测 `_items._version(+0x1C)` 变化才刷（兼顾共享的 `CheckDiff`）；`Hideout` 局内 1Hz 累记 `dt` | **`0.60%–0.85%`** |
| **P1-04** | `MuzzleManager.UpdateMuzzleEffectsValues` (`GA!0x1FD8570`) | `1` | `40 53 48 83 EC 40 48 8B DA 48 85 D2 0F 84 A8 00 00 00 80 BA` (`1FDB260`) | 若 `_tAfterEnd(+0xC4) != 0` 且距上次开火 `> ShotLength(+0x40) + 3.0s`，直接返回跳过 `Transform.position` | **`0.45%–0.55%`** |
| **P1-07** | `WeaponOverHeatSystem.LateUpdateComponent` (`GA!0x1D4FF30`) | `1` | `48 89 5C 24 20 57 48 83 EC 40 80 3D 0B AA 89 05 00 48 8B DA` | 先扫 `_hotObjects(+0x1B8)` 中所有 `[elem+0x5C]`，全 0 则直接返回跳过冷枪 `get_transform`/`get_position` | **`0.30%–0.34%`** |
| **P3-05** | `UnsafeUtility.IsArrayBlittable` (`GA!0x548FF50`) | `1` | `40 53 48 83 EC 20 48 85 C9 0F 84 80 00 00 00 48 8B 09 48 83` | 按 `Il2CppClass*`（`*(usize*)arr`）做 64 槽无锁 `AtomicU64` 缓存，彻底消除反射与 `Il2CppInterop` 钩子 | **`0.23%–0.26%`** |
| **P3-09** | `WeatherControllerRs.ControlComponents` (`GA!0x0E182C0`) | `1` | `40 53 48 81 EC 00 01 00 00 80 3D AE C7 7C 06 00 48 8B D9 75` | 85Hz 节流至 10Hz（每 100ms 刷新一次天气曲线与全局雨量事件） | **`0.20%–0.25%`** |
| **P3-06a** | `Coffee.UISoftMask.CanvasViewChangeTrigger.CheckViewProjectionMatrix` (`GA!0x26E2EA0`) | `1` | `48 89 5C 24 18 57 48 83 EC 70 80 3D 74 AC F0 04 00 48 8B D9` | 每 16 帧（~5Hz）执行一次，消除每帧 85 次 Win32 `QueryDisplayConfig` 内核切换 | **`0.20%`** |
| **P4-02** | `Flares.CalculateInstantBatches` (`GA!0x4B62270`) | `1` | `40 56 48 83 EC 40 80 3D 10 75 A9 02 00 48 8B F1 75 29 48 8D` | 将单循环内的 `Schedule(); Complete();` 拆为 Pass 1 全部 `Schedule` + Pass 2 全部 `Complete` | **`0.12%–0.17%`** |

---

## 4. 「需运行时计时验证」专项 Harmony 探针模板（6,700+ 物品阴影 / 动态 IO / HUD 裁剪）

对于稳态 WPR #4 中无法静态剥离占比的 4 类目标（`P3-08` 战利品阴影、`P3-06b` `RectMask2D`、`P2-08` `BotCoversData.GetClosePoints`、`P4-05` 刷怪/流式加载同步 IO），可直接将下方轻量 Harmony 计时器挂入调试构建，在 **Streets of Tarkov（街区，物资与 AI 最密集）** 跑 1 局 5 分钟即可获得决定性实测数字：

```csharp
// V2AuditRuntimeProbes.cs — 仅在开启 V2ProbeMode 时挂载，绝不影响 v1.0.0 生产热路径
[HarmonyPatch]
internal static class V2AuditRuntimeProbes
{
    private static long _lootShadowDisabledCount;
    private static long _rectMaskCalls, _rectMaskTicks;
    private static long _getClosePointsCalls, _getClosePointsTicks;
    private static long _bundleSyncChecks, _bundleSyncTicks;

    // 1) P3-08: A/B 验证 6,700+ 小件散落战利品关阴影对 Camera.Cull + Shadow Pass 的真实收益
    //    在 Streets / Interchange 同机位对比开关该 Postfix 时的帧时间与 RenderStats!
    [HarmonyPatch(typeof(EFT.Interactive.LootItem), "TryDisableShadow")]
    [HarmonyPostfix]
    private static void Probe_LootShadow_A_B(EFT.Interactive.LootItem __instance)
    {
        if (!V2AuditConfig.ExperimentDisableSmallLootShadows.Value) return;
        foreach (var r in __instance.GetComponentsInChildren<UnityEngine.Renderer>(true))
        {
            if (r != null && r.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.Off
                && r.bounds.extents.sqrMagnitude < 0.1225f /* 半径 < 0.35m 的小件杂物/配件 */)
            {
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                System.Threading.Interlocked.Increment(ref _lootShadowDisabledCount);
            }
        }
    }

    // 2) P3-06b: 定位战局内无打开背包时，究竟是哪个 Canvas/RectMask2D 消耗了 0.42% 主线程
    [HarmonyPatch(typeof(UnityEngine.UI.RectMask2D), "PerformClipping")]
    [HarmonyPrefix]
    private static void Probe_RectMask_Pre(out long __state) => __state = System.Diagnostics.Stopwatch.GetTimestamp();
    [HarmonyPostfix]
    private static void Probe_RectMask_Post(UnityEngine.UI.RectMask2D __instance, long __state)
    {
        long dt = System.Diagnostics.Stopwatch.GetTimestamp() - __state;
        _rectMaskCalls++; _rectMaskTicks += dt;
        // 每 300 帧打印一次 Top 触发对象名 (__instance.gameObject.name)
    }

    // 3) P2-08 & P4-05: 统计交火期 BotCoversData.GetClosePoints (GA!0x08BFFD0) 与刷怪波次 BundleLoadOperation (GA!0x19B2300) 尖刺
    //    方法签名同上，记录单次 max_ms (> 2.0ms 时立即打 Warn 日志并带堆栈时间戳供 WPR 对齐)
}
```

---

## 5. 全量「已排查无问题 / 误报排除」总清单（38 项，证明覆盖面）

跨优先级 1–4 共完成 **38 项**热点嫌疑与静态扫描告警的逐一核验排除，防止后续开发误踩误报或破坏关键逻辑：

| 优先级 | 排除对象（方法 / 引擎符号） | RVA | 排查证据与排除原因 |
|---|---|---|---|
| **P1** | `UnityEngine.UIElements.RepaintData.get_currentOffset` | `GA!0x2DEB200` (`35 B`) | **符号溢出误报**：紧邻 `0x2DEB223..0x2DEDB60` 为 IL2CPP 共享泛型 Enumerator，被错误归并看似 `0.28%` 独占。 |
| **P1** | `EFT.Player.MouseLook` / `MovementContext+<>c.<.cctor>b__824_0` | `GA!0x25C21F0` / `0x08A5C50` | 可见角色上身瞄准混合（`0.61%`），T3 已被 `M1c` 跳过，砍掉会导致敌方枪口朝向穿帮。 |
| **P1** | `UnityPlayer!TransformAccess::GetPosition` | `UP!0xE66B30` (`49 B`) | Burst 并行 Job 内紧循环，仅主线程偷任务时出现 `0.56%`，已是极致 SIMD。 |
| **P1** | `BotGroupDangerAreas.ManualUpdate` | `GA!0x1B32460` | 反汇编证实 `+0x00A2` 内置 **2.0 秒硬冷却**，WPR #4 `0.00%`。 |
| **P1** | `EFT.BotsSmokesVisionSystem.Update` | `GA!0x24E14C0` | 反汇编证实 `+0x0253` 内置 **0.8–1.0 秒冷却**，无烟雾弹秒退，WPR #4 `0.00%`。 |
| **P1** | `EFT.UI.HealthTreatment.HealthEffectObserver.Update` | `GA!0x178EE00` | `Xrefs=2`（仅 `.ctor` 与 `OnEffectChanged`），**非每帧回调**，纯事件驱动。 |
| **P1** | `EFT.Hideout.ProductionPanel.LateUpdate` | `GA!0x0D3FB10` | 仅在藏身处 UI 打开时挂载，战局内 `0` 采样。 |
| **P1** | `WinterScript.Update` | `GA!0x2076AE0` | 季节性雪景脚本，仅室外雪天图激活，非通用室内瓶颈。 |
| **P1** | `MetaXRAudioSource.ManualUpdate` | `GA!0x4480B20` | WPR #4 `< 0.05%`，非主要音频瓶颈。 |
| **P1** | `ClientAirDrop.ManualUpdate` / `BTRVehicle.Update` | `GA!0x0E6DCA0` / `0x11ECE40` | 地图单实例（1 次/帧），总帧占比 `< 0.05%`。 |
| **P2** | `BotGroupHostility.UpdateHostilityStatusForAllPlayers` | `GA!0x1BA5A40` | 已被 v1.0.0 `M4-G1c` 清零（WPR #4 `0` 采样）。 |
| **P2** | `BotStandBy.Update` | `GA!0x0C1DB10` | 内置 `10.0 s` 冷却定时器（`[this+0x24]`），WPR #4 `0.00%`。 |
| **P2** | `BotLocalAvoidance.ManualUpdate` | `GA!0x1ABEFE0` | 仅扫同体素局部邻居，WPR #4 仅 `2` 采样（`0.02%`）。 |
| **P2** | `BotWeaponManager.ManualUpdate` | `GA!0x0DA95C0` | `CheckGrenade` LINQ 受脏标记 `[rcx+0x58]` 保护，WPR #4 `0.04%`。 |
| **P2** | `BotGroupWarnData.UpdateDistToScavsPlayersAndWarnIntruders` | `GA!0x0A5A330` | 仅 Boss 警告触发，WPR #4 `0.00%`。 |
| **P2** | `BotFriendChecker.ManualUpdate` | `GA!0x1B196C0` | WPR #4 仅 `4` 采样（`0.04%`）。 |
| **P2** | `EFT.BotMemory.ManualUpdate` | — | WPR #4 仅 `6` 采样（`0.06%`）。 |
| **P2** | `BotSteering.Steering` | — | WPR #4 `0.19%`，节流会造成 AI 转头鬼畜，不建议修改。 |
| **P2** | `BotGrenadeController` 回调链 | `GA!0x0A56190` | 仅投雷事件触发，WPR #4 `0.06%`。 |
| **P3** | `Koenigz.PerfectCulling` 静态扫描 20+ 方法 | `GA!0x49C6870` 等 | 均为编辑器烘焙或进图初始化路径；运行期核心已 Burst 并行，仅 `0.45%` 健康开销。 |
| **P3** | `EFT.Interactive.LampSystem` / `LampVisualScheduler` | `GA!0x1388CF0` | 反汇编证实已自带 `frameCount % 30` 错峰 + Burst Job，仅 `0.32%`。 |
| **P3** | `ObservedCullingManager` | — | 已使用 Burst 并行剔除，主线程仅 `0.33%` 调度开销。 |
| **P3** | `RenderStackStructure.DistantShadows` | — | 已缓存，WPR #4 仅 `7` 采样（`0.07%`）。 |
| **P3** | `RenderStackStructure.StencilShadows` | — | 已使用 Burst `FastFrustumSearch`，仅 `0.20%`。 |
| **P3** | `StaticDeferredDecalQuadrant` / `DeferredDecalRenderer` | `GA!0x1F66C00` 等 | 静态命中项为进图构建路径；运行期 `ManualUpdate` 仅 `0.06%`。 |
| **P3** | `CullingLightObject` | — | WPR #4 仅 `3` 采样（`0.03%`）。 |
| **P3** | `UP!0x12E07B2` / `UP!0x117BFE2`（Transform 脏传播） | `UP!0x12E07B2` / `0x117BFE2` | 属下游联动结果，治理 `P1-01`/`P3-01`/`P3-02` 后自动缩减，不直接 Patch 引擎内核。 |
| **P4** | `BattlEye.BEClient.Update()` | `GA!0x06FA410` | 虽每帧获取 `ReaderWriterLockSlim`，但在离线 SPT 战局中 **WPR #4 `0` 采样**。 |
| **P4** | `BoidController.Update()` | `GA!0x1DD4920` | 反汇编 `+0x0110` 证实为一次性惰性 `Resources.Load` 缓存，WPR #4 `0` 采样。 |
| **P4** | `EFT.Test.CPUOverload.Update()` | `GA!0x0C2A800` | 开发测试残留 `Thread.Sleep` 脚本，场景未挂载，WPR #4 `0` 采样。 |
| **P4** | `ScreenSpaceReflectionsRenderer.DrawGaussianMips()` | `GA!0x4AF1D40` | `FindKernel` 在循环外（`+0x00E7`），全函数仅 `0.03%`。 |
| **P4** | `GC.Collect` / IL2CPP 托管堆停顿 | `il2cpp_runtime` | WPR #4 合计仅 `3` 采样（`0.03%`），稳态无 GC 尖刺。 |
| **P4** | `Dissonance.SamplePlaybackComponent.OnAudioFilterRead` | `GA!0x27F15B0` | 多人 VOIP 语音组件，离线 SPT 不活跃（`0` 采样）。 |
| **P4** | `MultiKeyDictionary<K,L,V>` 锁系列 | `GA!0x363AAB0` 等 | WPR #4 稳态战局 `0` 采样。 |
| **P4** | `LODGroupManager::CalculateLODs` | `UP!0x12E9490` | 占 `1.94%` 但已按 512 组并行切分，且 v1.0.0 `M4-U4` 已覆盖 `UP!0x12E9340`。 |
| **P4** | `PID9436_TID9288`（`7.27 ms` 单次 Off-CPU 停顿） | 外部进程 | WPR CSwitch 证据证实为外部 Windows 进程抢占，非 EFT 游戏代码。 |
| **P4** | `ntdll!RtlEnterCriticalSection` / `RtlAcquireSRWLockShared`（IL2CPP 内部） | `GA!0x67DC8B` / `0x64D456` | 合计仅 `10` 采样（`0.10%`），无明显锁热点。 |
| **P3/P4** | `AmbientBuffer.Upload -> UP!0x152FBFD` | `UP!0x152FBFD` | 90%（`18/20`）由 `Clouds.LateUpdate` 触发，已完全归口 `P3-01`，无需单独 Hook。 |

---

## 6. 推荐的 v2.0 分波次落地与 A/B 验收路线图

为了确保每一步都像 v1.0.0 一样具备“可量化、零回退、WPR 铁证”的工程品质，建议按以下 **3 个波次** 推进实现与回归测试：

1. **Wave 1 — 零风险纯「真屎山」高收益核弹包（预计单波回收 `~10%–13%` / `1.2–1.5 ms/帧`）**：
   - `P1-02`（`SimpleCC.Move` `_isGrounded` 短路）→ 独立即收 `2.0%–2.3%`，作为首个烟雾测试补丁。
   - `P3-01`（`Clouds.LateUpdate` 10Hz）+ `P2-01`（`CanStandAt` + `float.Epsilon`）+ `P1-03`（`AudioCulling` JobFence 缓存）+ `P3-03`（`ScopeOverlay` 6m 裁剪）+ `P3-02 (T3 ArmsAnimator)`。
   - **验收里程碑**：录 **WPR #5**（Interchange 30 AI 同机位），核对 `1% Low` 毛刺与均帧下降。
2. **Wave 2 — 引擎 `SyncTransforms` 合并 + `SceneIk` 栅栏重构 + Quick-Win 微补丁群（预计再收 `~4%–6%` / `0.5–0.7 ms/帧`）**：
   - `P1-01`（`UP!0x0CE6ED0` 隐式同步合并，严测弹道/门/楼梯回归）+ `P4-01`（`SceneIk` 阶段 A/B）+ `P2-02`（`HealNode`/`Logger`）+ `P2-03a`（`MeasureStep` 绕过）+ 第 3 节 8 项 Quick-Win 微补丁。
   - **验收里程碑**：录 **WPR #6**，验收 `UP!0x0CF3650 < 2.5%`、`EndLocalSceneIkLateUpdate < 0.30%`，验证纯零副作用形态目标（立交桥 30 AI `~9.7–10.3 ms`）。
3. **Wave 3 — 可选「代价取舍」开关项与高物资图实测（预计可再增 `~3%–5.5%` / `0.35–0.65 ms/帧`）**：
   - 挂载第 4 节 Harmony 探针，在 **Streets of Tarkov** 实测 `P3-08`（小件 `LootItem` 阴影）、`P3-06b`（`RectMask2D`）、`P4-05`（刷怪 IO 卡顿）。
   - 将 `P3-02 (T2 动画)`、`P2-03b`（战斗豁免 AI 错峰）、`P4-03`（FMOD 42.5Hz）、`P3-08`（小件物资关阴影）作为 BepInEx 独立可配开关暴露给玩家，兼顾硬核高帧与原味体验。
