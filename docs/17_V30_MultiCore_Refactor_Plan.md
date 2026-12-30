# SPT-MultiCore-AI `v3.0-test` 真多核重构架构与分阶段执行计划

> **分支**：`v3.0-test`（基于 `main` `cf75569` v2.6.3 切出；`main` 与 `fix/boss-animator-stall-guard` 保留为干净回退锚点）  
> **核心理念**：**大脑/空间并行、身体/位移解耦、零副作用熔断（关闭 V3 = 100% v2.6.3 行为）**  
> **融合来源**：`REDESIGN-multicore-ai.md`（大脑并行架构 + 原生直读快照 + 常驻线程池 + T 档拆表）+ `GameAssembly.dll`/`UnityPlayer.dll` 汇编实证 + WPR 热点拆账。

---

## 1. 为什么必须从“节流”升级为 `v3.0` 真多核重构

1. **原版位移与骨骼动画强耦合的死锁**：
   - `GameAssembly.dll` 反汇编实证 EFT 位移链为：
     `Player.Move(dir)` (`GA!0x25B1CB0`, 写 `_lastMovement +0xC4` / `InputDirection +0xA8`) → `Animator::UpdateAvatars` → `OnStateMove` (`GA!0x08A8FD0`, 传 `1x LastDeltaTime +0x258`) → `MovementState.ApplyMotion` → `MovementContext._scheduleDirectApplyMotion (+0x360) = 1` → `MovementContext.AnimatorStatesLateUpdate` (`GA!0x0880320`, `ICF=1`) → `DirectApplyMotion` → `SimpleCC.Move` → `BifacialTransform.set_position()`。
   - 单纯跳过 `BodyAnimator` 帧在原版下会被 `LimitMotion` 压低移速，在 SAIN 下会直接导致 Shturman / Boss / PMC 小队站桩不动；而用白名单豁免 15 名 PMC 又会立刻回吐 `+3.0 ms` 主线程开销。
2. **WPR 实测主线程大头（海关 `v2.6.1` 基线）**：
   - `Animation (10.69%)` + `WaitForJobGroup(UpdateAvatars 4.32% + PlayableGraph 3.44%)` + `ArmsLateUpdate (6.03%)` = **`24.48%` 主线程**；
   - `AI_Brain (原版 5.19% / SAIN 15~30%+)` + `Physics_Raycast (1.70%+)` 存在显著尖峰（1000 迭代掩体搜索、听觉扇出、远距同步射线）。

---

## 2. 已验证的原生 IL2CPP 精确偏移（EFT `1.3.5.1.48982`）

- **`EFT.Player`**：`+0x0060 MovementContext`, `+0x00A8 InputDirection (Vec2)`, `+0x00C4 _lastMovement (f32)`, `+0x0AF0 AIData`, `+0x0B30 _handsController`, `+0x0CA1 IsYourPlayer (u8)`
- **`EFT.MovementContext`**：`+0x0040 _player`, `+0x0088 FreefallTime (f32)`, `+0x0094 _poseLevel (f32)`, `+0x00B8 _movementDirection (Vec2)`, `+0x01B4 StateSpeedLimit (f32)`, `+0x01E0 _isInPronePose (u8)`, `+0x0258 LastDeltaTime (f32)`, `+0x0260 _inMountedState (u8)`, `+0x0360 _scheduleDirectApplyMotion (u8)`, `+0x0364 _scheduledMotion (Vec3)`, `+0x0370 _scheduledDeltaTime (f32)`, `+0x0378 PreviousPosition (Vec3)`, `+0x0384 MaxSpeed (f32)`, `+0x0388 SprintingSpeed (f32)`, `+0x03A8 CharacterMovementSpeed (f32)`, `+0x03E4 _playerRealForward (Vec3)`, `+0x03F1 _isGrounded (u8)`, `+0x0400 PlayerSurfaceUpAlignNormal (Vec3)`, `+0x0470 IsSprintButtonPressed (u8)`
- **`EFT.BotOwner`**：`+0x0060 Memory`, `+0x0080 Brain`, `+0x0280 ShootData`, `+0x03D0 Mover`, `+0x0408 Id (i32)`
- **`EFT.BotMemory`**：`+0x0058 _isInCover (u8)`, `+0x0060 _goalEnemy`, `+0x0090 _lastUnderFireTimeEnd (f32)`
- **`EnemyInfo`**：`+0x0095 IsVisible (u8)`, `+0x00A0 Person`, `+0x00C8 PersonalLastPos (Vec3)`
- **`ShootData`**：`+0x0064 Shooting (u8)`, `+0x0065 CanShootByState (u8)`
- **`GroupPoint`**：`+0x0024 _position (Vec3)`, `+0x0034 CoverLevel (i32)`, `+0x0038 Id (i32)`, `+0x0058 WallDirection (Vec3)`, `+0x0074 ConnectionGroup (i32)`, `+0x00C8 PlaceId (i32)`

---

## 3. 分阶段实施路线（Phase 1 → Phase 3）

### Phase 1：常驻多核底座 + 解耦运动学位移代理 + `ArmsLateUpdate` 手术
- **1.1 Rust 常驻多核线程池（`mc_engine.rs`）**：零依赖 `std::thread` + `Condvar` 常驻工作池（大厅 0% CPU、零每帧 spawn 开销）、三层双缓冲 POD 快照与意图通道（带 `frame_id` + `epoch` 防 ABA 与 TTL 拒收）。
- **1.2 `bit 39: V3-KIN` 多核运动学位移代理（`GA!0x0880320`）**：
  - `detour_update_avatars` 跳过 AI 的 `BodyAnimator` 时无锁标记 `body_anim_skipped(player_ptr, frame)`；
  - `AnimatorStatesLateUpdate` 发现 `*(mc+0x360) == 0` 且本帧被跳过且存在有效移动输入（`game_time - _lastMovement <= 0.20s`）时，直接注入多核预计算的精确坡面运动学 `(motion, dt)` 触发原版 `DirectApplyMotion`；
  - **收益**：Boss、PMC 小队、Scav 在原版与 SAIN 下均实现 **100% 满帧真实移速、永不站桩**，同时 T3 不可见 `BodyAnimator` 步长可安全拉大至 `12~16`（仅保留低频心跳），进一步削减 `UpdateAvatars` / `PlayableGraph` / `WaitForJobGroup`。
- **1.3 `bit 40: V3-ARMS` 远距 T3 非交战 AI `ArmsLateUpdate` 10Hz 累时步进（复用 `GA!0x25F13E0`）**：主角、联机真人、T0/T1/T2 可见、交战或正在开火的 AI 100% 原版直通；仅对 T3 屏外非交战 AI 做 10Hz 精确累时步进（唤醒 0 帧冲刷 `accum_dt`）。

### Phase 2：大脑决策支持多核化 + 8 核异步批量射线池
- **2.1 原生零桥接快照打包器 + 静态掩体图上传 + T 档拆表**：
  - Rust 原生偏移直读打包全图 64 实体 + 64 Bot 状态（3–16 µs，零 `Transform.get_position` icall）；
  - 进局一次性上传 `AICoversData.Points` 静态掩体 SoA 表；
  - 严格拆分 `BodyLodTier`（表现/骨骼）与 `BotBrainTier`（`NearMain` / `FarMultiCore` / `ExemptBoss` / `ExemptSain`）。
- **2.2 `bit 41: V3-MCBRAIN` 常驻多核空间/掩体/听觉/避障引擎**：
  - 工作线程按 Bot 切片并行计算：64×64 距离/朝向矩阵、静态掩体两段式 Top-4 预评分、听觉事件环衰减归因、局部避障向量与运动学位移；
  - 主线程按 TTL 消费意图槽，SAIN bot 不注入决策意图、仅享受运动学/射线底层加速。
- **2.3 8 核异步批量物理射线池（`AsyncBatchRaycastPool.cs`）**：
  - 持久化双缓冲 `NativeArray<RaycastCommand>(256)` + `NativeArray<RaycastHit>(256)`（unsafe 零 invoke 指针直写），派发给 8 核 Unity JobWorker 并行执行中远距（`>15m`）视线与掩体 Top-4 验证。

### Phase 3：核预算统筹、可观测性与熔断验收
- 核预算协调（Unity JobWorkers 与 Rust Brain Workers 合理配额，零自旋偷核）；
- 新增 `14. V3.0 (True Multi-Core AI)` 独立熔断配置组（`V3Enable = false` 即 100% 回退 v2.6.3）；
- F6 HUD、F8 报告 v3、退局日志完整展示 `KinSteps`、`KinDeferred`、`ArmsSkip`、`McPackUs`、`McWorkUs`、`CoverTopK`、`BatchRays`，全量 `cargo test` + `dotnet build -c Release` 自动部署验收。

---

## 4. `v3.1` 后续路线图（明日再战）

基于 `v3.0.0-test` 街区 35 AI WPR（`wpr_20261230_114100_streets_v3.0.0-test_baseline_report.md`）与社区实测反馈，下一轮重点攻克：
1. **主相机 `LODGroupManager::CalculateLODs` 微移阈值缓存**：街区 10 万+ `LODGroup` 目前仍占主线程 `2.42%` + `WaitForJobGroup 3.08%` + Job Workers `11.40%`（Worker #1 热点），探索对主相机静止/微移帧做安全私有快照节流。
2. **决策与掩体/射线深度消费接入**：将 `V3-MCB` 已产出的 Top-4 掩体评分与 `AsyncBatchRaycastPool` 8 核射线结果进一步接入 `CoverPointMaster` / `LookSensor`（结合社区 SAIN 5.0 实机日志与反馈打磨边界）。
3. **Unity 6 原生 `NavWorld` / `NavQueryBuffer` 多核异步寻路 PoC**：验证运行期 icall 稳定性，将 `BotPathFinderCorePoints.FindPath` / `SamplePosition` 真正迁移至异步多线程寻路队列。
4. **社区 `v3.0.0-test` 缺陷收敛**：收集森林/海关/街区 + SAIN/Fika 联机实测反馈，验证 `V3-KIN` 在斜坡/楼梯/开门/SAIN 下的全部边界并准备 `v3.0.0` 正式版。
