# 优先级 4 深度审计报告：主线程同步等待、锁竞争与阻塞式同步调用

> **审计基准**：Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` IL2CPP）+ SPT `5.0.0` + `SPT-MultiCore-AI v1.0.0`（7 个已接管 Native Hook 生效基线）
> **实测数据**：WPR #4（`eft_m4_v051_mall_cpu.etlx`，Interchange 商场 ~30 AI，约 10.3s / ~85 FPS；主线程纯用户态采样基数 **`9,382`**，`1.00% ≈ 0.119 ms/frame`；含内核 futex 系统调用总采样 **`10,278`**；Job.Worker 总采样 **`19,076`**；UnityGfxDeviceWorker 总采样 **`3,210`**）
> **范围边界**：本阶段聚焦主线程 `JobQueue::WaitForJobGroup` 栅栏、FMOD/Win32 临界区与 SRWLock 锁竞争、D3D11/GfxWorker 环形缓冲区等待、主线程 Off-CPU 卡顿毛刺（`>= 1.5 ms`），以及静态扫描（`78,035` 个方法 → `238` 个告警）检出的动态加载/同步 IO 陷阱。

---

## 0. 执行摘要与 WPR #4 主线程同步等待全景

在 v1.0.0 基线下，主线程单靠 **`UP!0x14E2250`（`JobQueue::WaitForJobGroup`）就占据了 `2,141 / 9,382 = 22.82%`（`~2.72 ms/frame`）**，另有 **`270.0 ms`** 的主线程 Off-CPU 睡眠直接归因于等待 `Job.Worker 0..7` 唤醒，以及 **`0.83%`（`78` 采样）+ `1.99 ms` 单帧卡顿**来自 FMOD 音频临界区争用。

本阶段最关键的工程结论是**将所有主线程等待严格划分为两类**，绝不混为一谈或重复计提收益：

1. **「真屎山」—— 过早的帧中同步栅栏 / 串行 `Schedule->Complete` / 无意义每帧重建**（无需牺牲画质或物理精度即可消除）：
   - **`P4-01`（新发现，`0.86%` 用户态 / `1.22%` 含内核 futex，`0.103–0.145 ms/frame`）**：`EFT.Player.EndLocalSceneIkLateUpdate`（`GA!0x25BBC40`）为仅 ~10–15 个可见角色连续执行 **5 道背靠背同步 `Schedule() -> Complete()` 栅栏** + **每帧从零重建 6 个 `TransformAccessArray`** + 距离 `> 15m`（`solver.iterations == 0`）的 Bot 仍被注册进 `ObservedPlayerFullBodyBatchSolver`！超过 **75%–85%** 开销是纯 Job 调度与 Transform 数组重建浪费。
   - **`P4-02`（新发现，`0.20%–0.24%`，`0.025 ms/frame`）**：`RenderStackStructure.FlaresStructure.Flares.CalculateInstantBatches`（`GA!0x4B62270`）在同一 `for` 循环体内紧挨着调用 `FlareBatch.Schedule()`（`+0x01B2`）和 `FlareBatch.Complete()`（`+0x01BC`），人为制造 $N$ 次串行栅栏！拆成两趟循环（先全部 `Schedule`，再全部 `Complete`）100% 语义等价。
   - **已在 P1/P3 归口的前置帧中栅栏（此处仅做全景核账，总表中绝不重复计算）**：
     - `Clouds.LateUpdate -> ExecuteCommandBuffer -> UP!0x12E13D0 -> WaitForJobGroup`：**`1.25%`**（`117` 采样）+ `AmbientBuffer.Upload -> UP!0x152FBFD` D3D11 等待 **`0.19%`**（`18` 采样）→ 归口 **`P3-01`**。
     - `AudioSourceCullingHandler.GetPosition -> UP!0x1171C43 -> WaitForJobGroup`：**`0.85%`**（`80` 采样）+ **`3.46 ms`** 单帧卡顿 → 归口 **`P1-03`**。
     - `PhysicsManager::SyncTransforms` 隐式触发的 JobQueue 同步等待：**`0.82%+`** 直接等待（`77+` 采样，Top-5 调用点）+ **`4.67 ms`** 单帧卡顿 → 归口 **`P1-01`**。
2. **「工作量绑定型」并行栅栏与音频锁争用**（无法靠移除栅栏消除，只能缩减上游 Worker 工作量或做「代价取舍」）：
   - `Animator`（`5.18%` + `5.71 ms` 毛刺）与 `PlayableGraph`（`4.76%` + `3.58 ms` 毛刺）合计 **`9.94%`** → 通过 **`P3-02`** 扩展 v1.0.0 `M4-U1` 覆盖 `ArmsAnimator` 缩减。
   - **`P4-03`（新发现，`1.93%` `PostLateUpdate.UpdateAudio`，其中 `0.83%` `FMOD::SystemI::update` 持锁 + `0.35%–0.71%` `FMOD::ChannelGroupI::updateVolume` + `1.99 ms` `TID_20844` Off-CPU 阻塞）**：85+ Hz 主线程 `FMOD::SystemI::update` 与 46.8 Hz 音频 DSP 混音线程争抢 `[FMOD_System+0x20E8]` 临界区；降频至 42.5 Hz 属**「代价取舍」**。
   - `LODGroupManager`（`1.94%`）、`Camera.Cull/Render`（`~5.74%`，部分可由 **`P3-08`** 战利品关阴影缩减）、`ParticleSystem`（`0.90%`，归口 **`P3-04`**）、`Burst`（`0.87%` + `6.78 ms` 毛刺）。

---

## 1. `UP!0x14E2250`（`JobQueue::WaitForJobGroup`）全量核账表

下表将 WPR #4 `wpr4_deep.txt [E]` 中 **Top 20 主线程 `WaitForJobGroup` 调用点**（累计 `1,964 / 2,141 = 91.7%` 覆盖）全部归类定责，杜绝跨优先级重复统计：

| 排名 | WPR #4 样本 | 主线程占比 | 原生调用栈摘要 | 所属子系统 | 性质判定 | 归口候选 / 处置 |
|---:|---:|---:|---|---|---|---|
| 1 | 486 | **5.18%** | `UP!0x10CD1F1 -> sptmulticoreai_native!0x2047 -> UP!0x8EFD20 -> Wait` | Animator 骨骼评估 | 工作量绑定 | **`P3-02`**（扩展 M4-U1 至 `ArmsAnimator`） |
| 2 | 447 | **4.76%** | `UP!0x10CD10D -> UP!0x10CCD80 -> Wait` | PlayableGraph 动画图 | 工作量绑定 | **`P3-02`**（同上） |
| 3 | 182 | **1.94%** | `UP!0x14532B0 -> UP!0x12E8BE7 -> UP!0x12E9490 -> Wait` | `LODGroupManager::CalculateLODs` | 工作量绑定（512 组并行） | 已有 v1.0.0 `M4-U4`（`UP!0x12E9340`）；本点排除 |
| 4 | 117 | **1.25%** | `UP!0xE2BDE0 -> UP!0x136DD43 -> UP!0x137F210 -> UP!0x12E13D0 -> Wait` | **`Clouds.LateUpdate` 触发 `ExecuteCommandBuffer`** | **「真屎山」帧中强制同步** | 归口 **`P3-01`**（85Hz→10Hz） |
| 5 | 110 | **1.17%** | `UP!0x144D036 -> UP!0x142B995 -> UP!0x1416850 -> Wait` | Camera Render / Batching | 工作量绑定 | 部分受 **`P3-08`** 阴影物体数影响 |
| 6 | 99 | **1.06%** | `UP!0x13EBDC9 -> UP!0x13E4336 -> UP!0x146C360 -> UP!0x17CA00 -> Wait` | Camera Cull / Shadow Cull #1 | 工作量绑定 | 部分受 **`P3-08`** + 已有 `M4-U3` |
| 7 | 90 | **0.96%** | `UP!0x144CD49 -> UP!0x143B8A0 -> UP!0x143ECB0 -> Wait` | Camera Cull / Umbra Occlusion | 工作量绑定 | 已有 v1.0.0 `M4-U3`（`UP!0x143AEA3`） |
| 8 | 84 | **0.90%** | `UP!0x414850 -> UP!0x40F560 -> UP!0x40EF30 -> Wait` | `ParticleSystem` 并行更新 | 工作量绑定 | 归口 **`P3-04`**（独立于 `SyncTransforms`） |
| 9 | 80 | **0.85%** | `AudioSourceCullingHandler.GetPosition -> UP!0x1171C43 -> Wait` | **音频裁剪协程读取活跃 `TransformHierarchy` JobFence** | **「真屎山」帧中强制同步** | 归口 **`P1-03`**（Fence 感知位置缓存） |
| 10 | 74 | **0.79%** | `UP!0x13EBDC9 -> UP!0x13E4411 -> UP!0x146C360 -> UP!0x17CA00 -> Wait` | Camera Cull / Shadow Cull #2 | 工作量绑定 | 部分受 **`P3-08`** 影响 |
| 11 | 56 | **0.60%** | `UP!0x14532B0 -> UP!0x12EC370 -> UP!0x1170541 -> Wait` | Camera Prepare Transform 栅栏 | 工作量绑定 | 引擎渲染管线常规同步 |
| 12 | 46 | **0.49%** | `UP!0x120BBE0 -> UP!0x1419C20 -> UP!0x137F210 -> UP!0x12BC570 -> Wait` | `UpdateAllRenderers` 边界更新 #1 | 工作量绑定 | 引擎渲染管线常规同步 |
| 13 | 42 | **0.45%** | `UP!0x144D036 -> UP!0x1419C20 -> UP!0x137F210 -> UP!0x12BC570 -> Wait` | `UpdateAllRenderers` 边界更新 #2 | 工作量绑定 | 同上 |
| 14–16, 18–19 | 77 | **0.82%** | `UP!0xCFB010/0xCFB600/0x419C76/0xCFB4A0/0xCF8720 -> UP!0xCF3650 -> Wait` | **`PhysicsManager::SyncTransforms` 隐式触发** | **「真屎山」帧中反复同步** | 归口 **`P1-01`**（合计 `8.80%` `SyncTransforms`） |
| 17 | 11 | **0.12%** | `UP!0x120BBE0 -> UP!0x1419C20 -> UP!0x137F210 -> UP!0x12E13D0 -> Wait` | `UpdateAllRenderers` 辅助栅栏 | 工作量绑定 | 引擎常规同步 |
| 20 | 10 | **0.11%** | `UP!0x144D036 -> UP!0x1419C20 -> UP!0x11708B3 -> Wait` | Transform 同步栅栏 | 工作量绑定 | 引擎常规同步 |
| 其余（#21+） | 177 | **1.89%** | 含 **`EndLocalSceneIkLateUpdate`**（5 道栅栏）与 **`Flares.CalculateInstantBatches`**（循环内栅栏）等 | **`SceneIk` / `Flares` / 杂项 Job** | **「真屎山」串行微任务栅栏** | **本报告 `P4-01` & `P4-02`** |

### 主线程 Off-CPU 单次长停顿（`>= 1.5 ms`，Top 10）与唤醒源归因

| 时间点 | 停顿时长 | 唤醒线程（Waker） | 主线程附近调用栈 | 根因归属 |
|---:|---:|---|---|---|
| `7911.9 ms` | **7.27 ms** | `PID9436_TID9288`（外部进程） | `UP!0x10C3320 -> il2cpp_runtime` | 外部 Windows 进程抢占 CPU（非游戏代码） |
| `4537.1 ms` | **6.78 ms** | `Job.Worker 7 (12144)` | `UP!0x14DD599 -> UP!0x1252550 -> UP!0x1252330 -> UP!0xE66B30` | Burst 并行 Job 长尾（`lib_burst_generated!0x54F07`） |
| `4059.3 ms` | **5.71 ms** | `Job.Worker 5 (21868)` | `UP!0x10CD1F1 -> UP!0x8EFD20 -> UP!0x14E2250` | Animator Job 长尾 → **`P3-02`** 缓解 |
| `143.5 ms` | **4.67 ms** | `Job.Worker 3 (16996)` | `UP!0x14E4140 -> UP!0x14E2250` | **`SyncTransforms` 隐式栅栏毛刺** → **`P1-01`** 消除 |
| `10072.7 ms` | **3.58 ms** | `Job.Worker 1 (1264)` | `UP!0x10D3710 -> UP!0x10D47AB` | PlayableGraph 评估长尾 → **`P3-02`** 缓解 |
| `10267.9 ms` | **3.46 ms** | `Job.Worker 7 (12144)` | `AudioCullingManager.<Work>d__14.MoveNext` | **音频裁剪协程撞上 Transform JobFence** → **`P1-03`** 消除 |
| `7156.9 ms` | **2.85 ms** | `Job.Worker 4 (6812)` | `UP!0x10D2D68 -> UP!0x8B5220 -> UP!0x66B16` | PlayableGraph / Animator 混合器 → **`P3-02`** 缓解 |
| `7330.1 ms` | **2.56 ms** | `Job.Worker 6 (10608)` | `UP!0x8EFD20 -> UP!0x14E2250` | Animator 评估长尾 → **`P3-02`** 缓解 |
| `7341.3 ms` | **1.99 ms** | **`TID_20844`（FMOD 音频线程）** | `UP!0x16478E0 -> UP!0x163A600`（邻近 `UpdateAudio`） | **FMOD 临界区锁争用**（3 次共 `3.1 ms`，均 `1.045 ms`）→ **`P4-03`** |
| `7139.1 ms` | **1.97 ms** | `Job.Worker 6 (10608)` | `UP!0x8BA8D0 -> UP!0x8BCCF0 -> UP!0x8BBDDF` | Animator 蒙皮/骨骼求解 → **`P3-02`** 缓解 |

> **关键统计**：在约 `10.3 s` 的采集窗口内，主线程因等待 `Job.Worker 0..7` 总计发生 **3,191 次 Off-CPU 挂起，累计 `270.0 ms`**（约占帧总时间 `2.6%` 的纯等待阻塞）；单是 `P1-01`、`P1-03`、`P3-01`、`P3-02`、`P4-01`、`P4-02` 就能砍掉其中最尖锐的多处帧中毛刺（`4.67 ms`、`3.46 ms` 及高频微抖动）。

---

## 2. 优先级 4 候选项详细档案（`P4-01` ~ `P4-05`）

---

### [P4-01] `EndLocalSceneIkLateUpdate` 5 道串行 `Schedule->Complete` 栅栏 + 每帧 6 次 `TransformAccessArray` 重建 + 远距 0 迭代仍注册

- **定性**：**「真屎山」**（95% 确定性；局部 T2 降频为可选「代价取舍」）
- **实测热点（WPR #4）**：
  - 主线程纯用户态：`EFT.Player.EndLocalSceneIkLateUpdate` = **`81 / 9,382 = 0.86%`**（`0.103 ms/frame`）
  - 含内核 futex 系统调用（`NtWaitForAlertByThreadId` / `NtAlertThreadByThreadId`）：**`125 / 10,278 = 1.22%`**（`0.145 ms/frame`）
  - **与 `P1-01` 重叠率**：**0%**（纯 `LateUpdate` 末期 IK 批处理，不触发 `SyncTransforms`）
  - **与 v1.0.0 关系**：v1.0.0 `BodyLodPatches` 已跳过 T3 Bot 的 `VisualPass`，即这 `0.86%–1.22%` 仅是在 **~10–15 个 T0/T1/T2 玩家**上就烧出的纯调度税！若在多目标近战（如 Labs/Streets 20+ 可见 AI）下，该开销线性放大。
- **反汇编定位与二进制签名**：

| 方法 | RVA | 大小 | ICF | Xrefs | 20B Prologue |
|---|---|---:|---:|---:|---|
| `EFT.Player.EndLocalSceneIkLateUpdate(Player)` | `GA!0x25BBC40` | `496 B` | `1` | `2` | `40 53 48 83 EC 20 80 3D 58 19 03 05 00 48 8B D9 75 3A 48 8D` |
| `EFT.Player.ExecuteLocalSceneIkBatch()` | `GA!0x25BC370` | `464 B` | `1` | `1` | `48 89 5C 24 08 57 48 83 EC 40 80 3D 27 12 03 05 00 75 18 48` |
| `EFT.Player.ExecuteLocalSceneIkBatchInternal(int, int)` | `GA!0x25BE5F0` | `9776 B` | `1` | `1` | `89 4C 24 08 55 53 57 41 54 48 8D AC 24 98 FA FF FF 48 81 EC` |
| `EFT.Player.FBBIKUpdate(float)` | `GA!0x25C3B60` | `608 B` | `1` | `1` | `48 89 5C 24 10 57 48 81 EC C0 00 00 00 80 3D 49 9A 02 05 00` |
| `ObservedPlayerFullBodyBatchSolver.ExecuteFrame()` | `GA!0x0F84D20` | `1040 B` | `1` | `1` | `48 89 5C 24 10 55 48 8D AC 24 A0 FE FF FF 48 81 EC 60 02 00` |
| `ObservedPlayerFullBodyBatchSolver.ApplyResults()` | `GA!0x0F85F20` | `2288 B` | `1` | `1` | `48 89 5C 24 10 48 89 6C 24 18 57 41 54 41 55 41 56 41 57 48` |
| `SceneIkBurstPipeline.RunIkProcess(...)` | `GA!0x0FE0280` | `848 B` | `1` | `2` | `48 8B C4 48 89 58 08 48 89 78 10 55 48 8D A8 E8 FD FF FF 48` |
| `SceneIkBurstPipeline.RunLimbSolve(...)` | `GA!0x0FE05D0` | `928 B` | `1` | `2` | `48 89 5C 24 08 48 89 7C 24 10 55 48 8D AC 24 20 FD FF FF 48` |
| `SceneIkBurstPipeline.ApplySolvedLimbRotations(...)` | `GA!0x0FE0970` | `1792 B` | `1` | `2` | `89 54 24 10 53 57 48 81 EC B8 00 00 00 80 3D 54 4B 60 06 00` |

- **逐指令还原的三大核心问题**：
  1. **连续 5 道同步 `Schedule() -> Complete()` 串行栅栏**（`p4d_disasm.txt` 实证）：
     - 最后一个 `Player.LateUpdate()` 触发 `EndLocalSceneIkLateUpdate`（`[Player_Static+0x58] >= [Player_Static+0x54]`）：
     - **栅栏 #1**：`ObservedPlayerFullBodyBatchSolver.ExecuteFrame`（`+0x0339` Schedule Burst → `+0x037D` 立即 `Complete()`）
     - **栅栏 #2**：`ObservedPlayerFullBodyBatchSolver.ApplyResults`（`+0x05DC, +0x067C, +0x071C` 连续 Schedule **3 个 `IJobParallelForTransform`** → `+0x0858` 立即 `Complete()`）
     - **栅栏 #3**：`SceneIkBurstPipeline.RunIkProcess`（`+0x02B2` Schedule Burst → `+0x02F2` 立即 `Complete()`）
     - **栅栏 #4**：`SceneIkBurstPipeline.RunLimbSolve`（`+0x0312` Schedule Burst → `+0x0352` 立即 `Complete()`）
     - **栅栏 #5**：`SceneIkBurstPipeline.ApplySolvedLimbRotations`（`+0x0430, +0x04BF, +0x054E` 连续 Schedule **3 个 `IJobParallelForTransform`** → `+0x0656` 立即 `Complete()`）
     - **实测代价**：在 `wpr4_deep.txt`（`81` 样本）与 `p4_wpr_sub.txt`（`125` 含内核样本）中，`RunIkProcess`（`16/16`）、`RunLimbSolve`（`14/16`）、`ExecuteFrame` 非 Apply 部分（`17/19`）**近 90%–100% 样本全在 `UP!0xE57EF0 -> UP!0x14E2BC2 / UP!0x14E2250`（Job 调度入队 + 线程唤醒 + `WaitForJobGroup` 阻塞）**，几乎看不到任何 Burst 数学计算本身！
  2. **每帧重建 6 个 `TransformAccessArray` 只为写回 ~30–45 个四元数**：
     - `ObservedPlayerFullBodyBatchSolver.ApplyResults`（`+0x040A/+0x0427/+0x0444`）与 `SceneIkBurstPipeline.ApplySolvedLimbRotations`（`+0x0300/+0x030E/+0x031C`）每帧遍历所有条目调用 `EXT_0xFAF530`（`TransformAccessArray.Add` → `UP!0xE2ED10 -> UP!0x116B3B0 -> UP!0x116BD40`），重建 Unity 原生 `TransformHierarchy` 访问数组，再为此派发 **6 个 `IJobParallelForTransform`**！
     - 实测 `ApplyResults`（`19` 样本，`25` 含内核）+ `ApplySolvedLimbRotations`（`21` 样本，`26` 含内核）= **`40 / 81`（49% 用户态）**，其中 **`34` 样本（`0.36%` 主线程）** 纯粹花在 `TransformAccessArray.Add`（`11` 样本）+ `Schedule`（`13` 样本）+ `Complete`（`10` 样本）！在原生侧直接循环调用 `Transform::SetRotation` / `SetLocalRotation` 写入 ~30–45 个四元数耗时 `< 2 μs`（`< 0.02%`）。
  3. **`EFT.Player.FBBIKUpdate`（`GA!0x25C3B60`）对 `distance > 15m`（`iterations == 0`）的远距 Bot 仍强制注册**：
     - `+0x00A3..+0x00D3` 计算 `iters = clamp((int)(15.0f / distance), 0, 2)` 并写入 `[solver+0x58]`：只要距离 `> 15.0 m`，`iters` 即为 `0`！但 `+0x016C..+0x01B1` 仍无条件调用 `IkBatchScheduler.BeginFrame()` 并把该 Bot 注册进 `ObservedPlayerFullBodyBatchSolver`，白白拉大每帧 `ApplyResults` 的 `TransformAccessArray` 重建规模。
- **等价 Rust 接管方案（两阶段渐进）**：
  - **阶段 A（零风险、最直接）**：
    1. Hook `EFT.Player.FBBIKUpdate`（`GA!0x25C3B60`）：对非本地玩家且 `distance > 15.0f`（`iters == 0`）且无受击反作用（`reactionInput` 为空）的 Bot，直接写 `[solver+0x58] = 0` 后返回，不再注册进 `ObservedPlayerFullBodyBatchSolver`。
    2. Hook `ObservedPlayerFullBodyBatchSolver.ApplyResults`（`GA!0x0F85F20`）与 `SceneIkBurstPipeline.ApplySolvedLimbRotations`（`GA!0x0FE0970`）：当有效条目数 `<= 48` 时，直接从已完成的 Burst 输出 `NativeArray<quaternion>` 读取解算结果，通过 Unity 内部 `Transform::SetRotation` / `SetLocalRotation` 指针（跳过 `TransformAccessArray.Add` 与 6 次 `IJobParallelForTransform` 调度及 2 次 `WaitForJobGroup`）原地写回骨骼旋转！
  - **阶段 B（深度融合）**：
    - Hook `SceneIkBurstPipeline.RunIkProcess`（`GA!0x0FE0280`）与 `RunLimbSolve`（`GA!0x0FE05D0`）：当 `entryCount <= 16` 时，直接调用 Burst 编译出的函数指针原地串行执行（等价于 Unity `IJobParallelFor.Run(entryCount)`，零 JobQueue 唤醒、零 futex 等待）。
- **预估净收益**：**`0.55%–0.85%` 主线程**（`0.07–0.10 ms/frame`，含内核 futex 可达 `~0.11–0.13 ms/frame`），且在近距离高密度 AI 战斗时收益成倍增长。

---

### [P4-02] `Flares.CalculateInstantBatches` 循环内背靠背 `Schedule(); Complete();`

- **定性**：**「真屎山」**（100% 教科书级并发反模式）
- **实测热点（WPR #4）**：
  - `RenderStackStructure.FlaresStructure.Flares.CalculateInstantBatches` 下 `FlareBatch.Complete` = **`19–20 / 9,382 = 0.20%–0.21%`**（`0.025 ms/frame`），其中 **`13` 样本阻塞在 `UP!0x14E2250`（`WaitForJobGroup`）**、**`6` 样本在 `UP!0x14E2BC2`（`Schedule`）**。
  - **与 `P1-01` 重叠率**：**0%**。
- **反汇编铁证（`p4a_disasm.txt` & `p4c_disasm.txt`）**：
  - `RenderStackStructure.FlaresStructure.Flares.CalculateInstantBatches()`：`GA!0x4B62270 .. 0x4B62500`（`656 B`，`ICF=1`，`Xrefs=1`，调用方 `Flares.LateUpdate` `GA!0x4B61390`）
  - **20B Prologue**：`40 56 48 83 EC 40 80 3D 10 75 A9 02 00 48 8B F1 75 29 48 8D`
  - **已核实结构体字段**：
    - `Flares`：`+0x18 LightStorage _lightStorage`，`+0x20 BatchCollection _batches`
    - `BatchCollection`：`+0x20 IReadOnlyList<FlareBatch> _instantBatches`
    - `FlareBatch`：`+0x28 GraphicsBuffer _gpuBuffer`，`+0x30 NativeList<FlareData> _flares`，`+0x38 NativeList<FlareGpuData> _gpuData`，`+0x40 JobHandle _handle`
  - **反汇编伪代码（`+0x00B0..+0x01D2`）**：
    ```csharp
    JobHandle dep = HasFlares(_batches._instantBatches) ? _lightStorage.UpdatePositions() : default;
    int count = _batches._instantBatches.Count;
    for (int i = 0; i < count; i++) {
        FlareBatch batch = _batches._instantBatches[i]; // 每次循环还经 IReadOnlyList 接口查表！
        batch.Schedule(dep); // +0x01B2: GA!0x4B634E0 -> 把 JobHandle 存进 batch+0x40
        batch.Complete();    // +0x01BC: GA!0x4B635C0 -> 立刻阻塞主线程等 batch[i] 完再排 batch[i+1]!!
    }
    ```
    - 确认 `FlareBatch.Schedule`（`GA!0x4B634E0`）只写入 `this._gpuData`（`+0x38`）和 `this._handle`（`+0x40`），各 `FlareBatch` 之间**完全独立、无任何数据依赖**！
    - 在同一循环里 `Schedule` 后立即 `Complete`，把 $N$ 个可完全并行的光晕批次强行串行化，还重复执行了 $N$ 次 `JobQueue::Schedule` + `WaitForJobGroup` 往返和 $2N$ 次 IL2CPP 接口查表（`EXT_0x5F1AD0`）！
- **等价 Rust 接管方案**：
  - Hook `Flares.CalculateInstantBatches`（`GA!0x4B62270`）：
    1. 若 `!HasFlares(_batches._instantBatches)`，直接跳过（原逻辑甚至在 `HasFlares == false` 时还会遍历一遍空批次列表做接口虚调用！）。
    2. 调一次 `_lightStorage.UpdatePositions()` 获取 `dep`。
    3. **Pass 1**：直接从底层 `List<FlareBatch>`（`+0x10` 数组、`+0x18` `_size`）循环，为所有 `batch[i]` 调用 `FlareBatch.Schedule(batch[i], &dep)`（`GA!0x4B634E0`），并在最后触发一次 `JobHandle.ScheduleBatchedJobs()` 唤醒 Worker 并行消化全部批次。
    4. **Pass 2**：再循环调用 `FlareBatch.Complete(batch[i])`（`GA!0x4B635C0`）完成所有批次并上传 GPU 缓冲。
- **保留语义**：100% 字节级等价，所有 `FlareBatch` 在 `CalculateInstantBatches` 返回前均已 `Complete` 并完成 `GraphicsBuffer.SetData`。
- **预估净收益**：**`0.12%–0.17%` 主线程**（`0.015–0.020 ms/frame`，在光源密集的夜间图或 Interchange 室内灯阵场景收益更高）。

---

### [P4-03] `PostLateUpdate.UpdateAudio` FMOD 85Hz 临界区锁争用与无脏标记音量树全遍历

- **定性**：**「代价取舍」**（主路径降频）；其中 `UP!0x1856F30` 音量树全遍历存在「真屎山」迹象（需进一步反汇编 `UP!0x18613E0` 确认是否安全跳过）
- **实测热点（WPR #4）**：
  - `UP!0xA3B930`（`PostLateUpdate.UpdateAudio`）总计 **`181 / 9,382 = 1.93%`**（`0.230 ms/frame`）：
    - **`UP!0xF9BE0`（`FMOD::SystemI::update`）**：**`78 / 9,382 = 0.83%`**（Excl `63` = `0.67%`），在 `+0x0058`（`0xF9C38`）调用 `KERNEL32!EnterCriticalSection([r13+0x20E8])` 锁住 FMOD 整个 DSP 图后遍历所有节点！
    - **`TID_20844`（FMOD Mixer 线程）Off-CPU 争用**：WPR #4 中主线程被 `TID_20844` 阻塞 3 次共 **`3.1 ms`**，单次最长 **`1.99 ms`**（平均 `1.045 ms`）。
    - **`UP!0x1856F30`（`FMOD::ChannelGroupI::updateVolume`）**：在 `UpdateAudio` 内占 **`33 / 9,382 = 0.35%`**，全主线程合计 **Excl `57`（`0.61%`）/ Incl `67`（`0.71%`）**。
    - **`UP!0xA33AF0`（`AudioSource::Update`）**：**`47 / 9,382 = 0.50%`**。
- **反汇编定位与二进制签名（`p4a_disasm.txt`）**：
  - `UP!0xA3B930`（`PostLateUpdate.UpdateAudio`）：`114 B`，`Xrefs=0`（Unity PlayerLoop 回调），Prologue `48 83 EC 28 48 8B 05 15 0B 57 01 48 85 C0 75 1E B9 14 00 00`
  - `UP!0x18447A0`（`FMOD::System::update` wrapper）：`33 B`，`Xrefs=10`，Prologue `48 83 EC 28 48 8D 54 24 38 E8 72 18 01 00 85 C0 75 0A 48 8B`
  - `UP!0xF9BE0`（`FMOD::SystemI::update` 核心）：`601 B`，`Xrefs=1`（`<- UP!0x1855AAD`），Prologue `40 55 53 56 41 55 41 56 41 57 48 8D AC 24 E8 F9 FF FF 48 81`
  - `UP!0x1856F30`（`FMOD::ChannelGroupI::updateVolume`）：`226 B`，`Xrefs=2`，Prologue `48 89 5C 24 10 48 89 6C 24 18 48 89 74 24 20 57 48 83 EC 20`
- **根因剖析**：
  1. FMOD 后台混音线程（`TID_20844`）以固定 DSP 块节奏工作（Unity 默认 1024 samples @ 48 kHz ≈ **46.875 Hz**，每 `21.3 ms` 持锁 `[r13+0x20E8]` 混音一次）。当主线程跑在 85–120 FPS 时，每帧执行 `UP!0xF9BE0` 等于在 DSP 尚未消耗完上一帧缓冲时反复抢同一把 `CRITICAL_SECTION`，既空转遍历整棵 DSP 树，又放大与混音线程撞锁导致 `1.99 ms` 毛刺的概率。
  2. 在 `UP!0x1856F30` 中，`0x1856F6F: ucomiss xmm0, [rcx+84h]` 检测到 `newCombinedVol == oldCombinedVol`（`bpl = 0`）后，仍无条件递归遍历 `[rcx+0x50]` 全部子 `ChannelGroup` 以及 `[rbx+0x58]` 链表内所有活跃 `Channel` 并调用 `0x185DF30` + `0x18613E0(ch, vol, changed=0)`。
- **方案与代价评估（明确标注「代价取舍」）**：
  - **方案（可选开关项，默认关闭或仅高帧率启用）**：Hook `UP!0xA3B930`（或在 `UP!0xA212A0` 内仅节流 `UP!0x18447A0` + `UP!0xA211A1`）：当帧率 `> 60 FPS`（距上次音频更新 `< 16 ms`）时，每 2 帧执行一次 `FMOD::System::update`（保持 `>= 42.5 Hz`，与 DSP 46.8 Hz 对齐）。
  - **代价**：极端情况下新触发的枪声/脚步声/混音器参数变化会多延迟 **1 帧（~11 ms @ 85 FPS）**；若采用 `P1-08` 对 `BetterSource.ManualUpdate` 的优化，通常优先落地零代价项，再视需要通过 A/B 盲测验证玩家听感后决定是否开启本项。
- **预估净收益**：**`0.55%–0.85%` 主线程**（`0.07–0.10 ms/frame`）+ 显著降低 `TID_20844` `1–2 ms` 撞锁毛刺频率。

---

### [P4-04] `GraphicsBuffer.InternalSetData`（`UP!0x152FBFD`）D3D11 命令缓冲等待追踪

- **定性**：**依赖归口分析**（核心触发源已由 `P3-01` 根治）
- **实测热点（WPR #4）**：
  - `UP!0xE3BF80 -> UP!0xEC56C0 -> UP!0x152FBFD`（含 `WakeByAddressSingle/All`）：在 `p4_wpr_sub.txt` 中共捕获 **`20` 样本（`~0.20%`）**，其中 **`18` 样本（90%！）**来自 `RenderStackStructure.CloudsStructure.CloudSystem.AmbientBuffer.Upload`（每帧在 `Clouds.LateUpdate` 中同步向 GPU 环形命令队列推送环境光球谐系数），仅 `2` 样本来自 `FlareBatch.Complete` 与 `DetailsResources.UpdateWind`。
- **结论**：无需单独为 `UP!0x152FBFD` 新增原生 Hook——**`P3-01`（`Clouds.LateUpdate` 85Hz→10Hz）** 将自动消除 **~88%–90%** 的该项等待；`P3-05`（`UnsafeUtility.IsArrayBlittable` 缓存）则消除所有 `GraphicsBuffer.SetData` 调用前的托管反射开销（`0.27%`）。

---

### [P4-05] 静态扫描检出的动态刷怪 / 加载期同步 IO 与锁陷阱（`需运行时计时验证`）

`scan-p4` 对 `GameAssembly.dll` 全量 `78,035` 个方法进行扫描，共命中有同步 IO / 同步加载 / 显式锁信号的 `238` 个方法。在 **Interchange 稳态 10.3s WPR #4** 中以下方法均为 **`0` 采样**（因为测试窗口内未发生新波次刷怪、首次加载枪械 Bundle 或声学几何切换），但它们是 EFT 众所周知的 **中局动态刷怪/开箱/切换区域百毫秒级卡顿（Stutter/Hitch）** 的高嫌疑源，全部标记为 **`需运行时计时验证`**，建议在 v2.0 阶段用 Harmony 轻量计时器在刷怪波次与切图加载期间实测后再决定是否接管：

| 候选方法 | RVA | 大小 | Xrefs | 静态风险信号 | 潜在触发时机 |
|---|---|---:|---:|---|---|
| `EFT.AssetsManager.BundlesManager+BundleLoadOperation+<Coroutine>d__5.MoveNext()` | `GA!0x19B2300` | `5192 B` | `2` | 主线程协程先调用同步 **`System.IO.File.Exists`** 再调用 `AssetBundle.LoadFromFileAsync_Internal` | 中局刷出新波次 Bot/装备首次加载 Bundle |
| `Diz.Resources.EasyBundle+<LoadingCoroutine>d__34.MoveNext()` | `GA!0x2814070` | `5000 B` | `2` | 主线程协程连续执行 `LoadFromFileAsync_Internal` + `LoadAllAssetsAsync` | 动态资源加载波次 |
| `MetaXRAcousticGeometry+<ReadFileAsync>d__100.MoveNext()` & `MetaXRAcousticMap+<ReadFileAsync>d__39.MoveNext()` | `GA!0x44516C0` / `GA!0x4457570` | `1952 B` / `1879 B` | `2` / `2` | 名为 `ReadFileAsync`，实则在主线程协程中同步调用 `File.Exists` + `FileStream..ctor` | 进图或跨声学区流式切换 |
| `EFT.ClientBackendSession+<LoadTextureWithCache>d__237.MoveNext()` & `IconCreatorBase<,>+<Init/SaveIconAsync>` | `GA!0x0ABDB70` / `GA!0x2DC19F0` / `GA!0x2E4FAE0` | `2671 B` / `2111 B` / `1695 B` | `2` | 主线程协程执行 `Directory.Exists` + `File.Exists` + `File.WriteAllBytes` / `StreamReader` | 首次打开背包/搜刮生成大量未缓存物品图标 |
| `ZLogger.Providers.RollingFileStream.TryChangeNewRollingFile()` / `SharedFileStream..ctor` | `GA!0x5A2EE00` / `GA!0x5A30310` | `2266 B` / `309 B` | `3` / `2` | 同步 `FileStream..ctor` + 跨进程命名 `System.Threading.Mutex` | 日志文件滚动切分或报错刷屏期间 |

---

## 3. 优先级 4 「已排查无问题 / 误报排除」清单

以下项目均已完成静态反汇编 + WPR #4 采样核验，确认**不构成 SPT 稳态帧率瓶颈或已由既有架构覆盖**，明确排除出 v2.0 接管名单：

| 排除对象 | RVA | 排查证据与排除理由 |
|---|---|---|
| `BattlEye.BEClient.Update()` | `GA!0x06FA410`（`640 B`，`ICF=1`） | 虽静态检出每帧 `ReaderWriterLockSlim.TryEnterReadLockCore`（`+0x0076`），但仅由 `NetworkGameSession.Update` 与 `AnticheatValidationOperation` 调用；在离线 SPT 战局中 **WPR #4 为 `0` 采样（`0.00%`）**。 |
| `BoidController.Update()` | `GA!0x1DD4920`（`1568 B`，`ICF=1`） | 虽静态检出 `Update()` 内含 `Resources.Load`（`+0x0125`），但反汇编证实 `+0x0110: cmp qword ptr [rdi+10h], 0; jne` 为**一次性惰性初始化缓存**，非每帧加载，WPR #4 `0` 采样。 |
| `EFT.Test.CPUOverload.Update()` | `GA!0x0C2A800`（`76 B`） | 含 `Thread.Sleep`，但为 BSG 开发测试残留脚本，场景中未挂载，WPR #4 `0` 采样。 |
| `ScreenSpaceReflectionsRenderer.DrawGaussianMips()` | `GA!0x4AF1D40`（`2416 B`，`ICF=1`） | 静态检出 `ComputeShader.FindKernel`，但反汇编证实 `+0x00E7` 位于循环外部（每帧仅 1 次），且 `DrawGaussianMips` 全函数仅 **`3 / 9,382 = 0.03%`**，无需专门接管。 |
| `GC.Collect` / 托管堆停顿 | `il2cpp_runtime` | WPR #4 中与 GC / `Il2CppObjectPool` 相关的采样合计仅 **`3 / 9,382 = 0.03%`**，战局内无强制 `GC.Collect` 卡顿。 |
| `Dissonance.SamplePlaybackComponent.OnAudioFilterRead` | `GA!0x27F15B0`（`1266 B`） | 虽在音频 DSP 回调中使用 `ReaderWriterLockSlim`（极差实践），但为多人 VOIP 组件，离线 SPT 中不活跃（`0` 采样）。 |
| `MultiKeyDictionary<K,L,V>` 锁系列 | `GA!0x363AAB0` 等 | 全部带 `ReaderWriterLockSlim`，但在 WPR #4 稳态战局中 **0 采样**。 |
| `LODGroupManager::CalculateLODs` | `UP!0x12E9490`（`1036 B`） | 占 `1.94%`（`182` 样本），反汇编证实已按 512 组切分并行 Job（`0x12E9559: cmp r14, 200h`），且 v1.0.0 `M4-U4` 已接管 `UP!0x12E9340`（`UpdateLODGroups`），此处无冗余空转。 |
| `PID9436_TID9288` `7.27 ms` 单次毛刺 | 外部进程 | WPR CSwitch 证据表明唤醒源为非 EFT 进程，属 Windows 后台调度抢占，非游戏自身锁/等待。 |
