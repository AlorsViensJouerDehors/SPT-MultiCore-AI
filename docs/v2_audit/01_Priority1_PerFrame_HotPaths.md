# 阶段报告 1：第一优先级——每帧高频路径（Update / LateUpdate / FixedUpdate）排查

- **基线版本**: `SPT-MultiCore-AI v1.0.0`（`M1c + M3 + M4` 全开，Interchange 商场 27–30 全活跃 AI，均帧 `10.40 ~ 11.89 ms`）
- **实测数据底座**: `logs/eft_m4_v051_mall_cpu.etlx`（WPR #4，纯净主线程基准 `9,382` 采样；`1.00% ≈ 0.119 ms/帧`）+ 全量 `GameAssembly.dll`（205,482 方法 / 151,797 唯一 RVA / 354,811 `.pdata` 边界 / 74,219 组直接调用 xref）+ `UnityPlayer.dll`（112,756 `.pdata` 函数）静态反汇编与异味扫描。

---

## 0. 已接管模块确认清单（绝不重复申报）

### A. `v1.0.0` Rust 原生伴生 DLL (`SPTMultiCoreAI_Native.dll`) 已接管的 7 段函数
1. **`M4-U1`**: `UP!0x08EFD20`（`Animator::UpdateAvatars`）+ `UP!0x10CEAD0`（`PlayableGraph::PrepareFrameJob`）—— 双缓冲无锁 T3 动画 8 核并行批次节流
2. **`M4-U2`**: `UP!0x14DC704` & `UP!0x14DC901`（`JobQueue::Steal`）—— x86-64 TSO 两处冗余 Load-Load `lock or [rsp], 0` NOP 化
3. **`M4-U3`**: `UP!0x143AEA3`（`Camera.Cull` 灯光计数链表循环）—— 运行时自校验后替换为 `O(1)` 紧致数组计数 `*(u32*)(LightManager+0x1C)`
4. **`M4-U4`**: `UP!0x12E9340`（`LODGroupManager::CalculateLODsJob`）—— Rust AVX2+FMA 8 路向量化 + 免开方平方距离预剔除快路径
5. **`M4-G1a`**: `GA!0x0888A90`（`EFT.MovementContext.GroundCollisionRaycast`, `ICF=1`）—— AI 平地 48B `RaycastHit` 空间缓存
6. **`M4-G1b`**: `GA!0x1AC4C90`（`BotMover.ManualUpdate`, `ICF=1`）—— 姿态指数渐近尾流一步收敛 + 顶头退避 + 18Hz 合并步进
7. **`M4-G1c`**: `GA!0x1BA5A40`（`BotGroupHostility.UpdateHostilityStatusForAllPlayers`, `ICF=1`）—— 零桥接 10Hz 错峰刷新 + 0 帧事件标脏

### B. 现有 C# Harmony / 引擎层已接管项（仅在“下沉 Rust 消除跨桥开销”或“发现新根因”时才单独提及）
- `M1a`: `CpuAffinityHelper.SetAffinityToLogicalCoresEnabled` (`GA!0xE4AA30`) + 16 核解锁
- `M1b/M1c`: `Player.VisualPass` (`GA!0x25B6BF0`)、`Player.PropUpdate` (`GA!0x25B9490`)、`Player.ApplyShot` (`GA!0x25F89F0`)、`LocalPlayer.OnDead` (`GA!0xBA5D90`)、`OfflinePlayerCulling`、`ToggleTriggerColliderSearcher`
- `M3b`: `JobsUtility.JobWorkerCount = 8`
- `M3c/M3f`（仍在 C# Harmony 层）: `SimpleCharacterController.UpdateNeighboursColliders` (`GA!0x1D0CB80`)、`ColliderExtrusion.RefreshNeighbours` (`GA!0x1CF6EE0`)、`Player+FirearmController.WeaponOverlapping` (`GA!0x77BB50`)

---

## 1. 第一优先级候选清单（按估算收益排序）

---

### 候选 P1-01（核弹级真屎山）：`PhysicsManager::SyncTransformsIfAutoSyncEnabled` 高频连环触发全场景物理同步风暴
- **分类**: **「真屎山」**（95% 为每帧重复同步同一批未消费脏 Transform 与重复唤醒 8 个 JobWorker）
- **方法全名 + RVA**:
  - `UnityPlayer.dll`: `PhysicsManager::SyncTransformsIfAutoSyncEnabled` — **`UP!0x0CE6ED0`**（14B 叶子函数，Prologue: `80 B9 06 01 00 00 00 0F 85 73 C7 00 00 C3`，`ICF=1`）
  - 下游目标: `PhysicsManager::SyncTransforms` — **`UP!0x0CF3650`**（201B，Prologue: `4C 8B DC 48 81 EC A8 00 00 00`，`ICF=1`）→ `UP!0x0CD9AB0`（803B）
  - 关键直接调用点（全部走 `UP!0xCE6ED0`）: `UP!0xCFB600`（`PhysicsScene.Raycast` bool 重载）、`UP!0x140E30`（`Raycast` out Hit）、`UP!0xCFB010`（`OverlapSphereNonAlloc`）、`UP!0xCFB4A0`（`RaycastNonAlloc`）、`UP!0xCF8720`（`ComputePenetration`）、`UP!0xD02E90`（`Collider.get_bounds`）、`UP!0x419C76`（`ParticleSystemBeginUpdateAll`）
- **屎点描述（实证汇编与还原伪代码）**:
  BSG 保持 `Physics.autoSyncTransforms = true`（`[PhysicsManager + 0x106] == 1`）。一帧内 30 名 AI 在 `DirectorUpdateAnimation`（移动 ~1,000 个骨骼刚体/碰撞体）→ `OnAnimatorMove` → `Player.LateUpdate` 交替执行「改 Transform」与「查 PhysX」，导致每次 `Raycast` / `OverlapSphereNonAlloc` / `ComputePenetration` / `Collider.get_bounds()` / `ParticleSystem` 都重新触发完整的 `SyncTransforms()`（调度 **2 批** `JobQueue` 并 `WaitForJobGroup` 同步唤醒 8 个 Worker，再回主线程刷 `PxRigidDynamic::setGlobalPose` / `PxShape::setLocalPose`），单帧爆发 **50–100 次全场景同步**！
  ```c
  // UP!0x0CE6ED0 (14 bytes) — called on EVERY Raycast/Overlap/ComputePenetration/Collider.bounds!
  void PhysicsManager::SyncTransformsIfAutoSyncEnabled(PhysicsManager* mgr) {
      if (mgr->autoSyncTransforms /* +0x106 */ != 0)
          PhysicsManager::SyncTransforms(); // UP!0xCF3650 -> UP!0xCD9AB0
  }
  // UP!0x0CD9AB0:
  //   1. Collect dirty transforms from TransformHierarchy (0x642F0)
  //   2. Schedule JobQueue batch #1 (0x14E35C0) + batch #2 (0x14E35C0)
  //   3. JobQueue::WaitForJobGroup (0x14E4140)  <-- Main thread stall + 8x Worker wake!
  //   4. Loop: PxRigidDynamic::setGlobalPose (0x15F4040) & PxShape::setLocalPose (0x15FDB60)
  ```
- **估算收益**:
  - **WPR #4 实测总占用**: `UP!0xCF3650` 在纯净主线程占 **`826 / 9,382 = 8.80%`（约 `1.05 ms/帧`）**！其中各触发源分布：
    - `SimpleCharacterController.Move -> PhysicsScene.Raycast`: **`2.30%`**（`216` 采样，见 P1-02）
    - `ColliderExtrusion.RefreshNeighbours -> OverlapSphereNonAlloc`: **`1.91%`**（`179` 采样——占整个 `OverlapSphereNonAlloc` 耗时的 **77%**！）
    - `ParticleSystemBeginUpdateAll` (`UP!0x419C76`): **`1.10%`**（`103` 采样）
    - `SimpleCharacterController.ResolvePenetration -> ComputePenetration`: **`0.83%`**（`78` 采样）
    - `SimpleCharacterController.ResolveUnityDepenetrationBug -> RaycastNonAlloc`: **`0.79%`**（`74` 采样）
    - `Collider.get_bounds()`（含 `EnvironmentManagerBase`）: **`0.71%`**（`66` 采样）
    - `Player.ArmsLateUpdate` 显式同步: `0.33%`（`31` 采样）
    - `LaserBeam` + `ShootData`: `0.34%`（`32` 采样）
  - 其中纯 `JobQueue` 调度与等待开销（`UP!0x643A8` `3.90%` + `0x14E4140` `1.03%` + `0x14E35C0` `0.65%`）合计 **`5.58%`（~0.66 ms/帧）**，全是每帧重复呼叫 50–100 次造成的纯冗余！
  - **可安全回收估算**: 将每帧 50–100 次自动同步合并为 **每帧 2–3 次关键边界同步**（`DirectorUpdateAnimation` 后一次、`BallisticsTick`/`Physics.Simulate` 前一次、`ArmsLateUpdate` 显式同步保留），预计回收 **`4.5% ~ 6.5%` 帧时间（约 `0.55 ~ 0.78 ms/帧`）**，同时顺带把 `Job.Worker` 内核唤醒风暴再砍 **25%–35%**。
- **接管方案**:
  - **Rust 钩子策略**: Hook `UP!0x0CF3650`（或直接对 `UP!0x0CE6ED0` 在 14B 处使用近址 5B `E9` 跳板，或在关键调用链外围通过原子开关位 `[PhysicsManager + 0x106]` 做作用域合并）：
    - 方案 A（最稳健零副作用）：在 Rust 中维护 `TLS/MainThread` 阶段合并窗口——对 `UP!0x0CF3650` 的**隐式** `autoSyncTransforms` 调用（通过钩住 `UP!0x0CE6ED0` 区分隐式 vs 显式 `Physics.SyncTransforms()`），同一帧内引入最小冷却/阶段门控（例如在 `Player.LateUpdate` 遍历 30 个 AI 期间和 `ParticleSystemBeginUpdateAll` 期间关闭隐式同步，仅在 `LateUpdate` 首个玩家前、主玩家 `ArmsLateUpdate`、以及 `BallisticsTick` / `Physics.Simulate` 前强制放行 1 次同步）。
    - **必须保持的语义**:
      1. 显式调用 `PhysicsExtensions+Simulation.SyncTransforms()`（`GA!0x1D02F20`）和 `Physics.Simulate` 内部的同步 **100% 无条件放行**；
      2. 子弹弹道 `BallisticsTick`（`GA!0x...`）开始前保证已同步（0 延迟保证 100% 命中判定）；
      3. 主角 (`MainPlayer`) 的射线与 `ArmsLateUpdate` 保证即时可见最新碰撞体位置。
    - **副作用风险**: 低。AI 之间在同帧 `LateUpdate` 里互推碰撞（`SimpleCC` / `ColliderExtrusion`）可能读到上一帧（~10ms 前）其他 AI 胶囊体位置（静态墙体 100% 不动无影响）；粒子碰撞（弹壳/尘土）复用帧内已同步位置零可见差异。
- **验证方法**:
  - Interchange 商场 27–30 AI 同机位（`M4_FullM4` vs `M4 + SyncCoalesce`），分别测 120 帧均值/1% Low + 录 WPR 核对 `UP!0xCF3650` 占比（目标 `8.8% -> <2.5%`）与 `Main->JobWorker` 唤醒频次；实战验证射击移动目标命中判定、开关门碰撞、高楼/楼梯 AI 走位无穿模。

---

### 候选 P1-02（100% 零副作用纯真屎山）：`SimpleCharacterController.Move` 末尾未短路 `PhysicsScene.Raycast`
- **分类**: **「真屎山」**（经典逻辑 Bug：已着地仍无条件打射线并丢弃结果，且紧跟在 `transform.position = pos` 之后强制引爆 `SyncTransforms`）
- **方法全名 + RVA**:
  - `SimpleCharacterController.Move(Vector3 motion, Single deltaTime)` — **`GA!0x1D0AE90`**（1,450B，`ICF=1`，Xrefs=1 + 虚表/接口调用）
  - Prologue: `40 55 53 56 48 8D 6C 24 B9 48 81 EC C0 00 00 00`
  - 精准补丁/检查位点: `GA!0x1D0B389`（`+0x04F9` 处 `call UnityEngine.PhysicsScene.Raycast`）及 `+0x04FE` `or al, [rbx+0xD8]; setne al; mov [rbx+0xD9], al`
- **屎点描述（实证汇编与还原伪代码）**:
  ```csharp
  // SimpleCharacterController.Move (GA!0x1D0AE90 +0x032B..+0x0507)
  if ((_currentPosition - oldPos).sqrMagnitude > eps)
      _movementTransform.position = _currentPosition; // <-- +0x03A3: 立刻标脏角色全部 39 个子碰撞体!

  // BUG: 没有先判 if (_isGrounded)！直接先打 Raycast 再与 _isGrounded 做逻辑或！
  bool hit = PhysicsScene.Raycast(                    // <-- +0x04F9: 触发 UP!0xCFB600 -> SyncTransforms (2.30%)!
      _currentPosition + Vector3.up * 0.05f, Vector3.down, 0.2f, _collisionMask, Ignore);
  _isAbsoluteGrounded = _isGrounded /* +0xD8 */ || hit; // +0x04FE: or al, [rbx+0D8h]; mov [rbx+0D9h], al
  ```
  因为 `PhysicsScene.Raycast` 重载返回 `bool` 且**没有任何 `out RaycastHit` 副作用**，当 `_isGrounded (+0xD8) == 1`（步行/站立 AI 与玩家约 **95%–98%** 的帧！）时，该射线结果被 `1 | hit == 1` **完全丢弃**，却因为刚执行过 `_movementTransform.position = ...`，每帧为全部 30 名移动 AI 强行引爆 30 次 `SyncTransforms`！
- **估算收益**:
  - **WPR #4 实测**: `SimpleCharacterController.Move -> PhysicsScene.Raycast` 占纯净主线程 **`2.30%`（216 采样 `SyncTransforms` + 19 采样 PhysX Raycast ≈ `2.50%` 含自身开销，约 `0.26 ~ 0.30 ms/帧`）**。
  - 若单独落地本项（不依赖 P1-01），即可直接回收 **`2.0% ~ 2.3%`（约 `0.24 ~ 0.27 ms/帧`）**；若与 P1-01 叠加，仍可独立省去 95% 的纯 PhysX 射线与 `Raycast` 封送开销（`~0.25%`）。
- **接管方案**:
  - **Rust 极简原生热补丁（零副作用、100% 数学等价！）**:
    - 在 `GA!0x1D0AE90` 内 `+0x03A5` 处（`transform.position` 写完后、`Raycast` 参数准备前）或直接用 Inline Hook 包装 `GA!0x1D0B235` 分支：检测 `*(u8*)(rbx + 0xD8) != 0`（`_isGrounded == true`），若为真则直接写 `*(u8*)(rbx + 0xD9) = 1` 并跳过 `+0x03A5..+0x0507` 直达函数 epilogue `+0x050D`！
    - **需要保持的语义**: `_isGrounded == false`（跳跃、下楼梯腾空、斜坡离地）时 **100% 执行原版射线**；主角与 AI 均可安全启用，**绝对 0 物理差异**。
    - **副作用风险**: **无（0.00% 逻辑偏差，严格布尔短路等价）**。
- **验证方法**:
  - Interchange 商场 30 AI 对比 `Off/M4` vs `+P1-02`，在 Rust 侧统计 `skipped_grounded / total_moves` 命中率（预期 `>95%`）并对比 WPR 中 `SimpleCharacterController.Move -> UP!0xCFB600` 占比是否从 `2.30%` 断崖跌至 `<0.15%`。

---

### 候选 P1-03（真屎山 + 消除 3.46ms 卡顿尖刺）：`AudioCullingManager` → `AudioSourceCullingHandler.GetPosition` 撞击 Transform JobFence
- **分类**: **「真屎山」**（未缓存静态音源位置 + 协程期间无保护读取动态 Transform 撞击多线程动画/Job 栅栏）
- **方法全名 + RVA**:
  - `Audio.AudioCulling.AudioSourceCullingHandler.GetPosition(AudioSource obj)` — **`GA!0x22328D0`**（224B，`ICF=1`，Xrefs=0 — 通过 `IAudioCullingHandler<T>` 接口虚表调用，**非内联**，WPR #4 实测 87 采样在栈上）
  - Prologue: `48 89 5C 24 10 56 48 83 EC 30 48 8B F1 4D 85 C0 0F 84 A2 00`
  - 入口协程: `Audio.AudioCulling.AudioCullingManager`2+<Work>d__14.MoveNext()` — **`GA!0x317A3C0`**（6,336B，`ICF=1`）
  - 引擎阻塞点: `UP!0x1171C43`（`Transform::GetPosition` 内部检测 `[TransformHierarchy + 0x68] != 0` 后同步调 `UP!0x14E2250` `JobQueue::WaitForJobGroup`！）
- **屎点描述（实证汇编与还原伪代码）**:
  ```csharp
  // AudioCullingManager<T, THandler>.Work() (GA!0x317A3C0) 每帧协程轮询 10 个音频源:
  for (int i = 0; i < Math.Min(count, 10); i++) {
      Vector3 pos = Handler.GetPosition(entry.obj); // GA!0x22328D0 -> obj.transform.position
      // UP!0x1171C43: if (hierarchy->jobFence != 0) WaitForJobGroup(hierarchy->jobFence); // 0.85% 主线程卡死!
      float sqrDist = (pos - listenerPos).sqrMagnitude;
      ...
  }
  ```
  1. `AudioSourceCullingHandler`（`+0x18` 自带 `_sourceDataCache`）却在 `GetPosition()` 里每次都裸调 `Component.get_transform()` + `Transform.get_position()`，完全不缓存静态环境音源位置；
  2. 更致命的是，当协程在帧中读到挂在活跃角色/动画骨架上的 `AudioSource` 时，`UP!0x1171C43` 发现其所属 `TransformHierarchy` 正被 `Job.Worker` 执行并行动画/Burst 任务（`[hierarchy+0x68] != 0`），直接把**主线程硬锁在 `JobQueue::WaitForJobGroup`**！WPR #4 实测不仅吃掉 **`1.18%` 平均主线程**，还直接制造了高达 **`3.46 ms`** 的单次主线程卡顿尖刺（直接拉垮 1% Low）！
- **估算收益**:
  - **WPR #4 实测**: `AudioCullingManager.<Work>d__14.MoveNext` 总占 **`1.18%`（111 采样，`~0.14 ms/帧`）**，其中 `AudioSourceCullingHandler.GetPosition -> UP!0x14E2250` 独占 **`0.85%`（80 采样）** + `BetterSourceCullingHandler.GetPosition` **`0.10%`** + 单次长达 **`3.46 ms`** 的 1% Low 卡顿毛刺。
  - **预计回收**: **`0.9% ~ 1.1%` 均帧（`~0.11 ~ 0.13 ms/帧`）+ 显著改善 1% Low 尖刺**。
- **接管方案**:
  - **Rust 钩子替换 `GA!0x22328D0`（`AudioSourceCullingHandler.GetPosition`）**:
    - 维护固定大小 1024 槽直接映射缓存表 `{ audioSourcePtr, transformNativePtr, lastPos(Vec3), lastQpc, isStaticHint }`；
    - 缓存命中（`< 250ms` 内，或检测目标原生 `TransformHierarchy+0x68` 的 `JobFence != 0` 且已有历史有效缓存 `< 1000ms` 时）直接返回缓存的 `Vec3`，**绝不在 `JobFence` 忙碌时触发 `WaitForJobGroup`！**
    - 首次查询或缓存过期且无活跃 `JobFence` 时才调原函数刷新坐标；同一策略可顺带覆盖 `BetterSourceCullingHandler.GetPosition`。
    - **需要保持的语义**: 销毁/空对象检查（`obj == null` 或 `m_CachedPtr == 0` 走原逻辑），退局重置缓存表。
    - **副作用风险**: **极低 / 零感知**（音频剔除距离阈值通常为 20–100m 且带滞回，200ms 坐标延迟对应移动物体误差 <1m，完全不可察觉）。
- **验证方法**:
  - Interchange 商场 30 AI 对比 WPR 中 `AudioCullingManager`（`1.18% -> <0.20%`）与 `Main Thread Off-CPU Stalls >= 1.5ms` 列表中 `AudioCullingManager` 尖刺归零；实听远近环境音与交火音频淡入淡出正常。

---

### 候选 P1-04（真屎山）：`MuzzleSystem.UpdateComponent` → `MuzzleManager.UpdateMuzzleEffectsValues` 对未开火枪械每帧扫膛读 Transform
- **分类**: **「真屎山」**（枪械从未开火或枪口焰已结束，依然每帧遍历 `_muzzleFumes` 调 `Transform.get_position()` 并撞击 Transform 栅栏）
- **方法全名 + RVA**:
  - `MuzzleSystem.UpdateComponent(MuzzleManager component)` — **`GA!0x1FDB260`**（224B，`ICF=1`，Xrefs=0 — 虚表由 `ComponentSystem<MuzzleManager, MuzzleSystem>.Update` 调用）
  - `MuzzleManager.UpdateMuzzleEffectsValues()` — **`GA!0x1FD8570`**（528B，`ICF=1`，Xrefs=2：`MuzzleManager.ManualUpdate`、`MuzzleSystem.UpdateComponent`）
  - Prologue (`GA!0x1FDB260`): `40 53 48 83 EC 40 48 8B DA 48 85 D2 0F 84 A8 00 00 00 80 BA`
- **屎点描述（实证汇编与还原伪代码）**:
  ```csharp
  // MuzzleSystem.UpdateComponent (GA!0x1FDB260) — 每帧对全图每把装配 MuzzleManager 的武器执行!
  void UpdateComponent(MuzzleManager m) {
      if (m == null || !m._isMuzzleActive /* +0xC6 */) return; // _isMuzzleActive 全程为 true!
      float t = 1f - (m._nextTime /* +0xA8 */ - Time.time) / m.ShotLength /* +0x40 */;
      if (t <= m._tMaxAllowedValue /* +0xBC */ || !m._tAfterEnd /* +0xC4 */) {
          m.SetT(t);
          m._tAfterEnd = (t > m._tMaxAllowedValue);
      }
      // BUG: 即使 _tAfterEnd == true（枪口早已冷却完毕、数分钟未开火），仍无条件调用下方循环！
      m.UpdateMuzzleEffectsValues(); // GA!0x1FD8570: 遍历 _muzzleFumes (+0x70) 逐个调用 Transform.position (UP!0x1171C43)!
  }
  ```
- **估算收益**:
  - **WPR #4 实测**: `MuzzleSystem.UpdateComponent` 占纯净主线程 **`0.61%`（57 采样，`~0.073 ms/帧`）**，其中 `UpdateMuzzleEffectsValues` 独占 **`0.54%`（51 采样，含 `0.35%` `Transform.get_position`）**。
  - 30 AI 场景下约 30–60 把枪每帧白跑；**预计回收 `0.45% ~ 0.55%`（`~0.055 ~ 0.065 ms/帧`）**（交火瞬间自动唤醒 100% 运行）。
- **接管方案**:
  - **Rust 钩子替换 `GA!0x1FDB260`（`MuzzleSystem.UpdateComponent`）或 `GA!0x1FD8570`（`UpdateMuzzleEffectsValues`）**:
    - 在 `MuzzleManager.UpdateMuzzleEffectsValues` 入口检查 `*(u8*)(rcx + 0xC4)`（`_tAfterEnd`）与 `Time.time - *(f32*)(rcx + 0xA8)`（距上次射击完成已超 `ShotLength + 3.0s` 冷却余烟期，确保枪口余烟粒子完全散尽！），满足则直接返回，**零开销**。
    - 开火时游戏原版会重置 `_nextTime (+0xA8)` 与 `_tAfterEnd (+0xC4) = 0`，因此首帧开火 0 延迟自动恢复余烟位置追踪。
    - **副作用风险**: **无**（保留 3 秒余烟拖尾窗口；静态冷却枪械无烟可追）。
- **验证方法**:
  - Interchange 商场 30 AI 对比 WPR 中 `MuzzleSystem.UpdateComponent` 占比（`0.61% -> <0.08%`）；第一人称连射/点射观察枪口焰与枪口余烟拖尾 100% 正常。

---

### 候选 P1-05（真屎山）：`M3c` C# Harmony 物理邻居缓存 + `WeaponOverlapping` 下沉 Rust 原生零桥接实现 + 修复饱和回退
- **分类**: **「真屎山」**（当前 `v1.0.0` 仍将 `RefreshNeighbours`、`UpdateNeighboursColliders`、`WeaponOverlapping` 留在 C# Harmony 桥接层，WPR #4 证实跨桥开销 + `Collider.get_bounds` 仍占主线程显著份额）
- **方法全名 + RVA**:
  - `ColliderExtrusion.RefreshNeighbours(Vector3 position, Vector3 motion)` — **`GA!0x1CF6EE0`**（479B，`ICF=1`，Xrefs=6）
    - Prologue: `48 89 5C 24 10 48 89 74 24 18 48 89 7C 24 20 41 56 48 81 EC`
  - `SimpleCharacterController.UpdateNeighboursColliders(Collider, CollidersArray, Vector3)` — **`GA!0x1D0CB80`**（`ICF=1`，Xrefs=1）
  - `EFT.Player+FirearmController.WeaponOverlapping()` — **`GA!0x077BB50`**（`ICF=1`）
- **屎点描述（WPR #4 实测证据）**:
  - `wpr4_xray.txt` [1.7] 实锤：当前 C# Harmony 层的 `RefreshNeighbours`（`2.2%` 含 `1.91%` `SyncTransforms` + `0.52%` PhysX + `~0.25%` 跨桥）、`UpdateNeighboursColliders`（`0.90%` 含 `0.21%` `get_bounds` + `0.14%` 跨桥）、`WeaponOverlapping`（`0.63%` 含 `0.06%` 跨桥）、`VisualPass`（`0.2%` 跨桥）以及 `Il2CppObjectPool.Get`（`0.8%` 总计）合计带来 **`~0.6% ~ 0.8%` 纯 C#↔IL2CPP 跨桥损耗**！
  - 此外，在商场密集货架区若增大 `margin = 0.35m` 导致 `count >= arr.Length`（数组打满），现有 C# 代码会执行**双倍** `OverlapSphereNonAlloc` 并置 `Valid = false` 彻底失去缓存（下次继续打满恶性循环）。
- **估算收益**:
  - 仅下沉这三个高频函数到 Rust 零桥接直接映射缓存（配合 P1-01 消除 `SyncTransforms`）+ 放宽临时查询/避免饱和死循环：净回收 **`0.5% ~ 0.8%`（约 `0.06 ~ 0.10 ms/帧`）** 纯桥接+`get_bounds` 开销，且可彻底消除 `SurgicalPatches.cs` 中全部 3 个 C# Harmony 补丁！
- **接管方案**:
  - 在 `native/spt_multicore_native/src/bsg_hooks.rs` 新增 `M5-G2a/b/c` 原生钩子，复用已验证的 `ColliderExtrusion`（`+0x20 _collider, +0x28 _castHalo, +0x2C _castMask, +0x30 _neighboursColliders, +0x38 _neighboursCount, +0x3C _castRadius`）与 `SimpleCharacterController` 字段偏移；饱和时自动记录 `margin_shrunk = 0.12m` 避免反复二次查询。
  - **副作用风险**: **无**（已在 M3 实机验证 100% 物理等价，下沉 Rust 仅去除了 `.NET ↔ IL2CPP` 封送层）。
- **验证方法**:
  - WPR #5 验证 `Il2CppObjectPool.Get` 下降及 `MonoMod` 桥接从 `SimpleCharacterController`/`ColliderExtrusion`/`WeaponOverlapping` 调用栈彻底消失。

---

### 候选 P1-06（真屎山）：`SimpleCharacterController.ResolveUnityDepenetrationBug` 正式版调用 `Debug.DrawRay` + 重复 `get_radius`/`get_bounds`
- **分类**: **「真屎山」**（正式发行版无条件调 `UnityEngine.Debug.DrawRay` + 2× `get_radius` + `get_bounds` + 对非近战/平地 AI 冗余向下 `RaycastNonAlloc`）
- **方法全名 + RVA**:
  - `SimpleCharacterController.ResolveUnityDepenetrationBug(Vector3 point)` — **`GA!0x1D0E8F0`**（1,008B，`ICF=1`，Xrefs=1：仅由 `SimpleCharacterController.Move` `+0x0243` 调用）
  - Prologue: `48 8B C4 48 89 58 10 48 89 70 18 55 57 41 57 48 8D 68 B8 48`
- **屎点描述（实证汇编与还原伪代码）**:
  ```csharp
  // SimpleCharacterController.ResolveUnityDepenetrationBug (GA!0x1D0E8F0)
  Vector3 ResolveUnityDepenetrationBug(Vector3 point) {
      float r = get_radius();                     // #1 调用 get_radius()
      Bounds b = _mainCollider.bounds;            // 触发 Collider.get_bounds() -> SyncTransforms!
      float h = get_height();
      float r2 = get_radius();                    // #2 重复调用 get_radius()!
      bool hit = Raycast(bottomSphereCenter, Vector3.down, r + _depenetrationBugRayAddition, ...); // 触发 SyncTransforms (0.79%)!
      Debug.DrawRay(bottomSphereCenter, Vector3.down * (r + add), color, 0f, true); // <-- +0x0352: 正式版每帧画调试线!
      return hit ? hitPoint : point;
  }
  ```
- **估算收益**:
  - **WPR #4 实测**: 占纯净主线程 **`0.58%`（54 采样，不含独立统计的 `0.79% SyncTransforms` 交叉部分；合计与 P1-01 去重后纯本体约 `0.35% ~ 0.58%`，即 `~0.04 ~ 0.07 ms/帧`）**。
  - 对平地正常行走且已着地的 AI（与 `M4-G1a` 相同条件：`_isGrounded == 1` 且水平位移正常、无垂直穿地突变），或直接对 `T3` 远距 AI 降频/缓存并砍掉 `Debug.DrawRay`，预计净省 **`0.35% ~ 0.50%`（`~0.04 ~ 0.06 ms/帧`）**。
- **接管方案**:
  - **Rust 钩子 `GA!0x1D0E8F0`**:
    - 主角 100% 跳过 `Debug.DrawRay`（或直接对 `+0x0352` 的 `call Debug.DrawRay` 5B NOP 化，零风险！）；
    - 对 AI Bot：若本帧 `SingleMove` 未触发 `feelingTight` 且 `_isGrounded == true`、垂直位移 `|dy| < 0.02m`，可每 4 帧执行一次该 Unity 历史兼容防穿地补丁射线，其余帧直接返回原 `point`（仍保留 100% `GroundCollisionRaycast` 与 `SimpleCC` 碰撞解算）。
    - **副作用风险**: 极低（仅影响 AI 极端斜坡/楼梯微小穿地修正频率，主角 100% 保留原版射线仅移除 `Debug.DrawRay`）。
- **验证方法**:
  - Interchange 商场扶梯/楼梯 30 AI 观察 AI 上下楼梯无卡死/陷地，对比 WPR 中 `ResolveUnityDepenetrationBug` 采样下降 75%+。

---

### 候选 P1-07（真屎山）：`WeaponOverHeatSystem.LateUpdateComponent` 在判空/判冷之前对全图每把枪执行两次原生 icall
- **分类**: **「真屎山」**（顺序写反：先做昂贵的 `get_transform()` + `Transform.get_position()` 撞击 Transform 栅栏，最后才看 `HotObject._isActive (+0x5C)` 是否为真！）
- **方法全名 + RVA**:
  - `WeaponOverHeatSystem.LateUpdateComponent(WeaponPrefab component)` — **`GA!0x1D4FF30`**（531B，`ICF=1`，Xrefs=0 — 由 `ComponentSystem<WeaponPrefab, WeaponOverHeatSystem>.LateUpdate` 虚表调用）
  - Prologue: `48 89 5C 24 20 57 48 83 EC 40 80 3D 0B AA 89 05 00 48 8B DA`
- **屎点描述（实证汇编与还原伪代码）**:
  ```csharp
  // WeaponOverHeatSystem.LateUpdateComponent (GA!0x1D4FF30)
  void LateUpdateComponent(WeaponPrefab wp) {
      var hotObjs = wp._hotObjects; // +0x1B8 (List<HotObject>)
      if (hotObjs.Count == 0) return;
      // BUG: 未先检查 hotObjs 中是否存在任意一个 active (+0x5C) == true 的热部件！
      // 直接对全图 30-60 把冷枪每帧调用两次昂贵 Unity 原生 icall（还可能撞 Transform JobFence）:
      Vector3 pos = wp.transform.position; // 0.17% get_transform + 0.10% get_position!
      if ((pos - _camPos).sqrMagnitude > 25f) return; // 5m 外直接 return!
      for (int i = 0; i < hotObjs.Count; i++)
          if (hotObjs[i]._isHot /* +0x5C */) { hotObjs[i].ManualSyncEffects(); hotObjs[i].SyncPosition(); }
  }
  ```
- **估算收益**:
  - **WPR #4 实测**: `WeaponOverHeatSystem.LateUpdate` 占纯净主线程 **`0.36%`（34 采样，`~0.043 ms/帧`）**，其中 `0.27%` 纯消耗在冷枪的 `get_transform()` + `Transform.get_position()`！
  - **预计回收**: **`0.30% ~ 0.34%`（`~0.036 ~ 0.040 ms/帧`）**（99% 枪械处于未过热冷态，单次纯内存读 `[obj+0x5C]` 耗时 <2ns）。
- **接管方案**:
  - **Rust 钩子 `GA!0x1D4FF30`**:
    - 在调用原函数前，直接遍历 C# `List<HotObject>`（`list = *(wp+0x1B8)`, `count = *(i32*)(list+0x18)`, `items = *(list+0x10)`），扫描所有元素的 `*(u8*)(elem + 0x5C)`；若**全为 0**（整把枪无任何过热部件），**0 纳秒直接返回**，跳过全部 Unity icall！只要有任意 1 个为非 0，则 100% 透传原函数。
    - **副作用风险**: **无（100% 语义等价，纯分支前置优化）**。
- **验证方法**:
  - 靶场/立交桥连射使枪管发红发热验证热浪特效 100% 正常；WPR 验证 `WeaponOverHeatSystem.LateUpdate` 由 `0.36%` 降至 `~0.01%`。

---

### 候选 P1-08（真屎山）：`BetterSource.ManualUpdate` 顺序颠倒 + `EFT.SpringMagazineVisual.Update` 轮询 + `HideoutRepresentation.Update` 局内空转
- **分类**: **「真屎山」**（三处经典中小型每帧低效逻辑，可打包成一个轻量 Rust 清理包）
- **方法全名 + RVA**:
  1. `BetterSource.ManualUpdate()` — **`GA!0x1E390A0`**（726B，`ICF=1`，Prologue: `48 89 5C 24 10 48 89 4C 24 08 57 48 83 EC 70`）
  2. `EFT.SpringMagazineVisual.Update()` — **`GA!0x08659C0`**（336B，**`ICF=2` 共享方法体！与 `EFT.SpringMagazineVisual.CheckDiff()` 共享，接管时必须注意两者同时受影响！** Prologue: `40 55 48 83 EC 30 48 83 79 10 00 48 8B E9`）
  3. `EFT.Hideout.HideoutRepresentation.Update(Single deltaTime)` — **`GA!0x0D12110`**（1,072B，`ICF=1`，Xrefs=1 仅由 `TarkovApplication.Update` 调用，Prologue: `48 89 5C 24 18 48 89 74 24 20 F3 0F 11 4C 24 10`）
- **屎点描述**:
  1. **`BetterSource.ManualUpdate`（WPR #4 实测 `0.84%`）**: 对所有已注册音源先调 `Component.get_gameObject()`（`0.22%`）+ `get_activeInHierarchy()` + `UpdateTrackedPosition()`，然后才检查 `IsCulled (+0x118)` 与 `_cullingMode (+0x11C)`！且 `BetterSourceUpdateSystem.Tick`（`GA!0x1E2E560`）在循环内每迭代一次重复调一次 `Time.deltaTime` icall。
  2. **`SpringMagazineVisual.Update`（WPR #4 实测 `0.27%`）**: 每 2 帧对全图所有透明/弹簧弹匣调用 `StackSlot.get_Count()`（`GA!0x108EC20`, `0.18%` 独占！）遍历弹药列表求和，即便角色在百米外/不可见/未开火。**注意 `ICF=2`**：因为与 `CheckDiff()` 共享地址，Hook 只能用低频门控（例如从每 2 帧改为每 16 帧，或检测 `StackSlot._items._version (+0x1C)` 未变化时直接跳过遍历），绝不能直接全禁，否则装填时 `CheckDiff()` 也会失效！
  3. **`HideoutRepresentation.Update`（WPR #4 实测 `0.20%`）**: 在立交桥战局内依然以 85–95 FPS 每帧驱动藏身处 `ProductionController.Update` 与各区域制作计时器！战局内降至 **1 Hz**（累记 `deltaTime`）或切回主菜单补齐，完全不影响后台造东西进度。
- **估算收益**:
  - 合计 WPR #4 实测占 **`1.31%`（`~0.16 ms/帧`）**，保守净回收 **`0.60% ~ 0.85%`（`~0.07 ~ 0.10 ms/帧`）**。
- **接管方案**:
  - `BetterSource.ManualUpdate`: 缓存 `activeInHierarchy`（每 100ms 复核一次或优先检查 `IsActive (+0x110)` + `IsCulled (+0x118) && _cullingMode (+0x11C) != 0` 短路跳过）；
  - `SpringMagazineVisual.Update`（考虑 `ICF=2`）: 在 `GA!0x08659C0` 缓存 `{ magPtr, lastItemCountOrVersion, lastQpc }`，若弹匣内 `_items._version` 未变或距上次刷新 `< 150ms` 则直接返回（装弹/射击导致 `_version` 递增时 0 帧立刻刷新！）；
  - `HideoutRepresentation.Update`: 仅在 `RaidContext.InRaid` 标志置位时按 `1.0s` 节流累记 `dt` 放行一次，离局立即恢复原频。
- **验证方法**:
  - WPR 对比三项合计占比（`1.31% -> <0.45%`）；检查战局内透明弹匣射击子弹数视觉递减、战局结束后藏身处制造倒计时精确无误、枪声/环境音无截断。

---

### 候选 P1-09（静态扫描发现·待特定场景验证）：`EFT.InputSystem.InputManager.Update`（树拷贝 + 接口表线性扫描）
- **分类**: **「真屎山」**（每帧对整棵 UI/输入树执行 `Array.Clear` + 倒序复制 + GC 写屏障 `lock cmpxchg`，并反复线性扫描 IL2CPP 接口偏移表）
- **方法全名 + RVA**:
  - `EFT.InputSystem.InputNodeAbstract.TranslateChildrenInput` — **`GA!0x0C76D20`**（1,020B，`ICF=1`，Xrefs=4）
  - `EFT.InputSystem.InputPreset.UpdateInput` — **`GA!0x0C795D0`**（900B，`ICF=1`，Xrefs=1）
- **估算收益**:
  - WPR #4 实测 `InputManager.Update` 占 **`0.70%`（66 采样，`~0.083 ms/帧`）**。
  - **接管复杂度评估**: 中高（输入树涉及 UI 焦点与按键灵敏度，极易引入按键延迟或卡键；仅推荐针对 `TranslateChildrenInput` 消除每帧 `Array.Clear`+冗余拷贝，不建议降频输入本身），预计净回收 `0.25% ~ 0.35%`，**排序靠后（非 Top 优先级）**。

---

## 2. 第一优先级「已排查无问题 / 误报排除」清单（证明覆盖面）

| 方法 / 符号 | RVA | 排查方式 | 排除理由 |
|---|---|---|---|
| `UnityEngine.UIElements.RepaintData.get_currentOffset` | `GA!0x2DEB200` (35B) | 反汇编 + WPR4 caller 追踪 | **符号溢出误报**：该方法仅 35B，其后 `0x2DEB223..0x2DEDB60` 为 IL2CPP 共享泛型实例化方法（`List/Dictionary Enumerator`），被邻近符号归并导致看似 `0.28%` 独占，实际无热点。 |
| `EFT.Player.MouseLook` / `MovementContext+<>c.<.cctor>b__824_0` | `GA!0x25C21F0` / `GA!0x08A5C50` | 反汇编 + WPR4 | 负责可见角色上身瞄准俯仰混合（`0.61%`），T3 远距 AI 已被 `M1c VisualPass` 跳过，仅在主角和近战可见 AI 上执行，砍掉会导致敌方枪口朝向错位，不值得动。 |
| `UP!0xE66B30` (`TransformAccess::GetPosition`) | `UP!0xE66B30` (49B) | 反汇编 + WPR4 | 由 `lib_burst_generated.dll` 并行 Job 调用，已在多核 Worker 执行，仅在主线程协同偷任务时出现 `0.56%`，本身已是 SIMD 紧循环。 |
| `BotWeaponManager.ManualUpdate` | `GA!0x0DA95C0` (151B) | 静态扫描 + 反汇编 | 静态扫描误报 `LINQ.OfType`（来自 1 跳外冷路径 `CheckGrenade`），主干仅做定时检查，WPR #4 为 `0.00%`。 |
| `BotGroupDangerAreas.ManualUpdate` | `GA!0x1B32460` (545B) | 静态扫描 + 反汇编 | 头部有 `+0x00A2` **2.0 秒硬冷却门控**（`f32=2`），实际每 2 秒最多运行一次，WPR #4 为 `0.00%`。 |
| `EFT.BotsSmokesVisionSystem.Update` | `GA!0x24E14C0` (2,554B) | 静态扫描 + 反汇编 | 头部有 `+0x0253` **~0.8–1.0 秒冷却门控**，且无烟雾弹时快速退出，WPR #4 为 `0.00%`。 |
| `EFT.UI.HealthTreatment.HealthEffectObserver.Update` | `GA!0x178EE00` (1,016B) | 静态扫描 + xref 核查 | 虽然叫 `Update()` 且含 LINQ，但 Xrefs 仅 2 处（`.ctor` 与 `OnEffectChanged`），**并非每帧 Unity 回调**，仅事件驱动。 |
| `EFT.Hideout.ProductionPanel.LateUpdate` | `GA!0x0D3FB10` (1,176B) | 静态扫描 + 反汇编 | 仅在打开藏身处 UI 界面时挂载运行，战局内不活跃（0 采样）。 |
| `WinterScript.Update` | `GA!0x2076AE0` (6,413B) | 静态扫描 + 反汇编 | 季节性冬季雪景脚本，仅在雪天室外图激活（需雪天场景运行时验证，非立交桥室内瓶颈）。 |
| `MetaXRAudioSource.ManualUpdate` | `GA!0x4480B20` (239B) | 静态扫描 + 反汇编 | 虽含 `get_gameObject` + `get_activeInHierarchy`，但在 WPR #4 中采样 < `0.05%`，主要音频瓶颈在 `AudioCullingManager` 与 `UP!0xA3B930`（将在 P4/P3 深入剖析）。 |
| `EFT.Airdrop.ClientAirDrop.ManualUpdate` / `BTRVehicle.Update` | `GA!0x0E6DCA0` / `GA!0x11ECE40` | 静态扫描 | 仅在空投降落或街区/森林 BTR 刷新期间单实例执行（1 次/帧），总帧占比可忽略（<`0.05%`）。 |
