# M4 前置 WPR #2 火焰图剖析与 `UnityPlayer.dll` / `GameAssembly.dll` Rust 原生钩子靶点清单

- **录制时间**: `2026-12-26 09:42`
- **原始追踪文件**: `logs/eft_m3_mall_cpu.etl`（`564 MB`，`2,212,298` 事件，活动窗口 `~11s`，`10,768` 主线程带栈采样，扣除 `8.6%` WPR 自身 ETW 栈回溯后 **纯净游戏主线程基准 = `9,846` 采样**）
- **实测场景**: Interchange 商场内部（`Shopping_Mall_Scripts`），**`28 AI` 交战态**（`Cbt=5.0~7.0`, `LOD=1/6~7/1~3/17~20`），`v0.4.1` `M3_FullM3` + `JobWorkerCount=8` + `HookTier=Off`
- **Rust 工具链就绪验证**: `rustc 1.101.0` / `cargo 1.101.0` / `x86_64-pc-windows-msvc` / `Visual Studio 2022 BuildTools` 全部就绪。

---

## 1. M3 (`v0.4.1`) 实战成效验证（WPR #2 vs WPR #1）

即便 WPR #2 处于更重负载的 **5~7 名 AI 实时交火态**，M3 的外科手术式优化与 `W=8` 线程调优仍被 WPR 内核采样彻底证实：

| 指标 | WPR #1 (`M1c`, `W=15`) | WPR #2 (`M3 v0.4.1`, `W=8`) | 变化幅度 |
|---|---|---|---|
| `BotGroupHostility.UpdateHostilityStatusForAllPlayers` | `3.7%` | **`0.3%`** | **-92%**（基本归零） |
| `SimpleCharacterController.UpdateNeighboursColliders` | `2.5%` | **`0.5%`** | **-80%** |
| `UnityEngine.Physics.OverlapBoxNonAlloc` (`CanStandAt`) | `~1.8%` | **`0.0%` (0 采样)** | **-100%** |
| `FirearmController.WeaponOverlapping` (`OverlapLn`) | `1.0%` | **`0.3%`** | **-70%** |
| 10 秒 JobWorker 上下文切换总数 | `498,134` | **`298,169`** | **-40.1%** |
| 10 秒 Main -> JobWorker 唤醒频次 | `15,406 /s` | **`11,354 /s`** | **-26.3%** |
| JobWorker OS `WaitOnAddress` / `WakeByAddress` 开销 | `33.8%` | **`22.5%`** | **-33.4%** |
| 活跃 `Job.Worker` 数量 | `15`（8..14 争抢） | **`8`（0..7 均衡 `18.5%~30.4%`）** | 消除超线程/过量竞争 |

---

## 2. 砍完 M3 后，纯净主线程 100% 帧时间构成（基准 = `9,846` 采样）

### 2.1 按模块独占自耗时（Exclusive CPU）
- **`UnityPlayer.dll` (C++ 引擎核心)**: **`69.6%`** (`6,857`)
- **`GameAssembly.dll` (BSG IL2CPP 业务代码)**: **`21.9%`** (`2,158`)
- **`ntoskrnl` + `ntdll` (纯游戏态内核同步/调度)**: **`4.2%`** (`407`)
- **托管桥接层 (`Il2CppInterop` `0.7%` + `SPTMultiCoreAI` `0.7%` + `coreclr` `0.4%` + `Assembly-CSharp` `0.4%` + `CoreLib` `0.3%` + `JIT` `0.2%`)**: **`2.7%`** (`263`)

### 2.2 按子系统总计（Inclusive 归桶）
1. **Unity 渲染提交与剔除**: `Camera.Render` (`22.0%`) + `Camera.Cull` (`8.2%`) + `FinishFrameRendering` (`1.6%`) + `RenderStack` (`1.7%`) = **`33.5%`**
2. **Unity Mecanim 动画总计**: `StepThrottledAnimators` (`8.2%`, 仅步进 ~3~4 个 T3 AI!) + `DirectorUpdateAnimation` (`6.5%`, 并行跑 10 个 T0/T1/T2 + 主角) = **`14.7%`**
3. **EFT 角色与物理移动 (`GameWorld.DoWorldTick` `7.6%` + `Player.LateUpdate` `6.1%` + `MovementState.OnStateMove` `0.4%`)**: 含 `GroundCollisionRaycast` (`3.7%`)、`SimpleCC.Move` (`3.2%`)、`ColliderExtrusion.RefreshNeighbours` (`2.5%`)、`VisualPass` (`1.6%`)
4. **EFT AI 完整大脑 (`BotsController.UpdateByUnity` `7.1%`)**: 其中 **`2.8%` 竟是 `BotMover.ManualUpdate -> ChangePose -> SetPoseLevel`**（含 `CanStandAt` `1.1%` + `FoliageIntersectionSystem` `0.9%` + `PWA` `0.3%`）！真正的 AI 决策（`AICoreController` `2.1%` + `LookSensor` `1.0%`）只占 `3.1%`！
5. **其余杂项**: `Other Unity PlayerLoop` (`10.1%`, 含 `ParticleSystemBeginUpdateAll` `2.7%`、`UpdateAllRenderers` `2.2%`)、`Misc MonoBehaviours Update/LateUpdate` (`7.4%`)、`Audio` (`3.4%`)、`UI/Canvas/OnGUI` (`2.1%`)。

---

## 3. M4 Rust 原生伴生 DLL（`SPTMultiCoreAI.Native.dll`）五大实锤靶点

> 下列所有地址均已在 `UnityPlayer.dll`（`PDB Key F4251B64C860449F81C850EDAF6036DC1`）与 `GameAssembly.dll`（`PDB Key 78A30ADD660D4C8CA0761C4FB8D092941`）中通过 x64 反汇编与字节特征核实，**全部具备明确可逆性**（支持热切 `Off` 零残留还原）。

### 轨道 A：直击 `UnityPlayer.dll` C++ 底层（最高优先级，C# Harmony 完全无法触及）

#### 靶点 `M4-U1`：`UnityPlayer.dll` Mecanim 并行批次原生节流（直击 `14.7%` 中的 `8.2%` `StepThrottledAnimators`！）
- **目标函数**:
  - `UP!0x8EFD20`（`Animator::UpdateAvatars`，prologue `48 8B C4 48 89 58 10 44 88 48 20 44 88 40 18`）
  - `UP!0x10CEAD0`（`PlayableGraph::PrepareFrameJob`，prologue `48 89 5C 24 10 57 48 83 EC 40 8B C2`）
- **汇编实锤**:
  - `StepThrottledAnimators` 每次调 C# `Animator.Update(dt)` 都会进 `UP!0x8F14B2`，先同步跑 `PlayableGraph::Evaluate`（`2.9%`），再构造 **长度为 1 的数组** 调 `UP!0x8EFD20` 触发 `JobQueue::WaitForJobGroupID`（`2.5%`）+ `OnAnimatorMove`（`2.2%`）——**串行跑 3~4 个 T3 AI 比原生并行跑 10 个 T0~T2 AI 还贵！**
  - 原生 `DirectorUpdateAnimation` 把全部已启用 `Animator` 装在一个 `dynamic_array<AnimatorPlayableOutput*>` 传给 `UP!0x8EFD20`（`data=[rcx+0]`, `size=[rcx+0x10]`），由 `UP!0x8B4660` 一行解引用 **`Animator* = *(elem + 0xC0)`**，其 `Animator.speed` 就在 **`[Animator* + 0x4A8]`**，其 `PlayableGraph*` 就在 **`[Animator* + 0x638] -> +0x28`**（对应 `UP!0x10CEAD0` 中的 `[rbx + 0x48]`）。
- **Rust 原生方案**:
  - 彻底取消禁用 T3 `Animator.enabled`（零 `AddToManager/RemoveFromManager` 图重建！）并删除串行 `StepThrottledAnimators`。
  - C# 每帧通过单次零 GC P/Invoke 把当前 T3 节流表（最多 64 项 `{ nativeAnimatorPtr, nativeGraphPtr, shouldRunThisFrame, speedScale }`）写入 Rust 共享表。
  - Rust Inline Hook `UP!0x8EFD20`：在栈上构造过滤后的 `dynamic_array`，跳过本帧不该步进的 T3 `Animator*`；对本帧该步进的 T3，临时按 `speedScale` 调整 `[Animator* + 0x4A8]` 并在调用原函数后立即恢复。同时 Hook `UP!0x10CEAD0` 跳过对应 T3 `PlayableGraph*` 的树遍历（`UP!0x10D47AB`）。
  - **预期收益**: `StepThrottledAnimators`（`8.2%`）归零，T3 动画全部并入 Unity 单波 8 核并行任务，净省 **`5.0%~7.0%`（约 `0.6~1.0 ms`）**，且杜绝 `UtilityOperationEvent` 报错！

#### 靶点 `M4-U2`：`UnityPlayer.dll` `JobQueue::Steal` x86-64 冗余 `lock or` 内存屏障消除（直击 `3.5%` 主线程自耗时 + `4.7%` Worker 自耗时！）
- **目标位置**: `UP!0x14DC540` 内部两处 `steal()` 空队列扫描路径：
  - `UP!0x14DC704`（文件偏移 `0x14DBB04`，精确字节 `F0 83 0C 24 00` = `lock or dword [rsp], 0`，位于 `mov r11, [r13+80h]` 与 `mov rsi, [r13+0C0h]` 之间）
  - `UP!0x14DC901`（文件偏移 `0x14DBD01`，精确字节 `F0 83 0C 24 00` = `lock or dword [rsp], 0`，位于 `mov rsi, [rdx+80h]` 与 `mov r11, [rdx+0C0h]` 之间 — 紧随其后的 `0x14DC906` 单条指令独占 **`2.4%` 纯净主线程采样**！）
- **正确性证明（x86-64 TSO）**:
  - `pop()` 路径（`0x14DC5A8`）是 Store-Load（写 `bottom--` 后读 `top`），必须保留 `lock or`（绝对不动）。
  - `steal()` 路径这两处均为纯粹的 **Load-Load**（读 `top` 后读 `bottom`，中间无任何共享内存写操作）；Intel/AMD x86-64 TSO 硬件严格保证 Load-Load 顺序，且实际窃取前必然执行 `lock cmpxchg` 完整序列化原语。空队列轮询时每次执行 `lock or [rsp], 0` 等于每圈自旋白白刷空 CPU Store Buffer 15 次以上。
- **Rust 原生方案**: 精确字节签名校验后可逆热替换为 5 字节 NOP（`0F 1F 44 00 00`），阶段切 `Off` 或卸载时恢复原 5 字节。
- **预期收益**: 主线程净省 **`1.5%~2.5%`（约 `0.20~0.35 ms`）**，同时所有 8 个 JobWorker 窃取延迟同步下降。

#### 靶点 `M4-U3`：`UnityPlayer.dll` `Camera.Cull` 灯光链表 `O(N)` 指针追逐替换为 `O(1)` 计数（直击 `1.5%` 纯独占自耗时！）
- **目标函数**: `UP!0x143AE80`（106 字节，主循环 `0x143AEB0..0x143AEBA` 的 `inc rsi` 独占 `145` 采样 = `1.5%` 主线程！）
- **汇编实锤**:
  - `UP!0x143AE80` 调用 `UP!0x1417080` 获取全局 `LightManager*`（`*(void**)(UP + 0x20506D0)`），随后遍历 `[rax+8]` 双向循环链表追逐商场内 1,457+ 个零散堆上的 `Light` 对象，只为算出容量上限 `rsi`；
  - 而下游真正剔除灯光的 `UP!0x1479560` **完全不遍历这个链表**，而是直接读取紧致数组 `[rax+0x10]` 与现成的 `O(1)` 计数 `dword [rax+0x1C]`！
- **Rust 原生方案**: 先用 1 帧运行时探针校验 `list_count` 与 `*(u32*)(LightManager + 0x1C)` 的精确关系（`>=` 或 `==`）；确认一致后用 Rust Hook/热补丁把 `O(N)` 链表遍历替换为 `O(1)` 读取。
- **预期收益**: 净省 **`1.2%~1.5%`（约 `0.15~0.22 ms`）**，100% 无损且无缓存未命中转移。

---

### 轨道 B：`GameAssembly.dll` 残余屎山与零桥接 Rust 下沉

#### 靶点 `M4-G1a`：`EFT.MovementContext.GroundCollisionRaycast`（`GA!0x888A90`, `ICF=1`, `3.7%` 主线程！）
- **关键偏移**: `MovementContext._isBot` = `+0x48`、`FreefallTime` = `+0x88`、`_previousGroundResult` = `+0x3F0`；`UnityEngine.RaycastHit` = 44 字节（`m_Point` `+0x00`, `m_Normal` `+0x0C`, `m_Distance` `+0x1C`, `m_Collider` `+0x28`）。
- **Rust 原生方案**: 仅对 `_isBot == 1` 且已着地（`_previousGroundResult == 1`）、非下落（`FreefallTime <= 0.001`）、上次命中平整地面（`normal.y > 0.90`）的 AI 启用 5 纳秒空间缓存（水平位移 `< 0.12m`、垂直 `< 0.03m`、寿命 `< 80ms`），命中直接拷贝 44 字节 `RaycastHit` 并微调 `distance`；**主角 100% 不碰**。
- **预期收益**: 预计 70%~80% 命中率，净省 **`2.5%~3.0%`（约 `0.35~0.45 ms`）**。

#### 靶点 `M4-G1b`：`BotMover.ManualUpdate` 姿态渐近尾流 & `SetPoseLevel`（`GA!0x1AC4C90` / `GA!0x881550`, `ICF=1`, `2.8%` 主线程！）
- **根因实锤**: `BotMover.ManualUpdate`（`+0x01DE..+0x01FC`）用指数渐近 `delta = (_targetPose - _poseLevel) * _poseDelta` 逼近目标姿态，永远无法一次收敛，导致 AI 静止/微调期间每帧仍触发 `ChangePose -> SetPoseLevel -> CanStandAt (1.1%) + FoliageIntersectionSystem.RecalculateLocalPoints (0.9%, 商场室内白算灌木!) + PWA (0.3%)`！
- **Rust 原生方案**: Hook `BotMover.ManualUpdate` 或 `EFT.Player.ChangePose` / `SetPoseLevel`：当 `|target - cur| < 0.025` 直接一步收敛到精确目标（下一帧 `diff == 0` 永久零调用！），过渡期按 15 Hz 合并步进；同时彻底移除 C# `CanStandAt` Harmony 钩子。
- **预期收益**: 净省 **`2.0%~2.5%`（约 `0.25~0.35 ms`）**。

#### 靶点 `M4-G2`：拆除已退役 M2 的空转 Harmony 桥接（零成本白捡 `0.8%~1.5%`！）
- **根因实锤**: `Plugin.cs` 当前在 `M2=Off` 时依然无条件挂载了 `AiSimPatches`（覆盖 `BotOwner.UpdateManual`、`AICoreController.Update`、`LocalPlayer.ManualUpdate`、`Player.ArmsUpdate`、`BotHearingSensor.SoundHeared`），导致每帧仍产生大量 `MonoMod` + `IL_STUB_ReversePInvoke` + `Il2CppObjectPool.Get` 往返。
- **方案**: 仅当用户显式开启任意 M2 开关时才挂载 `AiSimPatches`（默认 `0` 挂载）。

---

## 4. M4 单变量分阶段落地顺序

1. **M4.1 基础框架**: 在 `native/spt_multicore_native/` 构建 Rust `cdylib` (`SPTMultiCoreAI.Native.dll`，基于 `retour` / `minhook-sys` + `windows-sys`)，并打通 C# `NativeBridge.cs` 生命周期、热开关、实时计数器与 `Insert` 阶段切换（新增 `M4_FullM4` 阶段，支持 `Off / M1c / M3 / M4` 同机位往返实测）。
2. **M4.2 先行落地低风险高确定性组合（`M4-G2` + `M4-U2` + `M4-U3` + `M4-G1a/b`）**: 同步运行 1 帧 `UP!0x143AE80` 探针验证 `LightManager+0x1C`，立刻拿实测数据。
3. **M4.3 攻克终极重头戏 `M4-U1`（`UnityPlayer.dll` Mecanim 并行批次原生节流）**: 消灭 `StepThrottledAnimators` `8.2%` 串行瓶颈，把全部 AI 动画送进 Unity 8 核并行管线，最后录 **WPR #3** 闭环验收！
