# M1-Pre 离线逆向拆解报告：`EFT.Player.LateUpdate` 与原生 C++ 黑盒

> **分析对象**：`GameAssembly.dll` + `global-metadata.dat`（Escape from Tarkov `1.3.5.1.48982` / Unity `6000.5.7f1` / IL2CPP）  
> **分析工具**：`LibCpp2IL` + `Iced` x64 原生反汇编 + `Mono.Cecil` Interop 签名核查  
> **目的**：在编写任何 M1 优化代码前，精确拆明 M0 实测的两大主热点——`Player(AI).LateUpdate (3.58 ms)` 与 `Native C++ Black-Box (10.63 ms)`——的真实原生控制流、门控标志与 ICF 安全性。

---

## 1. `EFT.Player.LateUpdate`（`3.578 ms / 30 AI`）原生控制流拆解

- **RVA**：`0x25B86E0`（`EstMaxBytes = 0xDB0`, `ICF = 1`）
- **内部执行顺序**：
  1. `MovementContext (+0x60)` 延迟位移标志 `+0x360` 消费（**玩法状态，绝不可跳过**）。
  2. `OcclusionDirty (+0x458) = true; DistanceDirty (+0x459) = true`。
  3. `HealthController.IsAlive` 检查（死亡时直接跳转至 `+0x0B00` 死亡持枪姿态路径，不执行 `VisualPass`）。
  4. `BeginLocalSceneIkBatchFrame()` 并递增静态 `_localSceneIkLateUpdateActiveCount`（与尾部 `EndLocalSceneIkLateUpdate` 严格配对，**绝不可直接跳过 `LateUpdate` 本身，否则会破坏主玩家 IK 批处理配对计数**）。
  5. `PhysicalBase.LateUpdate()`（体力/疲劳玩法逻辑，**保留**）。
  6. **`EFT.Player.VisualPass()`**（RVA `0x25B6BF0`, `EstMaxBytes = 0x1AF0` ≈ **6.9 KB**, `ICF = 1`）—— **托管肉体层头号热点**。
  7. 重置内部状态位：`_armsupdated = false`, `_bodyupdated = false`, `_nFixedFrames = 0`, `_fixedTime = 0`。
  8. **`EFT.Player.PropUpdate()`**（RVA `0x25B9490`, `EstMaxBytes = 0xC60` ≈ **3.1 KB**, `ICF = 1`）—— 拷贝挂件骨骼 `Transform.position/rotation`（受 `_propActive (+0x1B0)` 门控）。
  9. `EnqueueLocalSceneFovPlayer(this)`。
  10. **`EndLocalSceneIkLateUpdate(this)`**（RVA `0x25BBC40`, `ICF = 1`）：在帧内最后一个玩家完成 `LateUpdate` 时，集中触发：
      - `EFT.NextObservedPlayer.IkBatchScheduler.ExecuteFullBodyStage()`（RVA `0xF63EB0`, `ICF = 1` → `ObservedPlayerFullBodyBatchSolver.ExecuteFrame()`）
      - `EFT.Player.ExecuteLocalSceneIkBatch()`（M0 仅挂了此项，测得 `0.058 ms`）
      - `EFT.Player.ExecuteLocalSceneFovBatch()`（RVA `0x25BC760`, `ICF = 1`）

### `VisualPass()` 内部门控与关键发现

| 阶段 / 代码段 | 原生门控条件（汇编实证） | 实际行为与优化启示 |
| :--- | :--- | :--- |
| **A. 武器程序化特效** (`+0x02C2..0x045B`) | `(_armsupdated \|\| _armsUpdateMode == Auto) && (isCloseAndVisible \|\| IsStationary) && (EnabledAnimators & Procedural (4)) != 0` | 清除 `Procedural (4)` 即跳过 `ProceduralWeaponAnimation.ProcessEffectors` |
| **B. 全身 IK 与骨骼姿态** (`+0x04C1..0x0F1B`) | `_bodyupdated && (isCloseAndVisible \|\| IsStationary) && !UsedSimplifiedSkeleton`；其中 `FBBIKUpdate` 首行 `test [rbx+800h], 8` 查 **`FBBIK (8)`**；14 次 `GetCurveValue` + `SetShoulders` + `ShiftWeaponRoot` + `RotateHead` + `EnqueueLocalSceneIkPlayer` + `AdjustElbows` 全部受 `test [rdi+800h], 10h` (**`IK (16)`**) 门控 | 清除 `FBBIK (8)` 即停止注册进 `ObservedPlayerFullBodyBatchSolver`；清除 `IK (16)` 即一次性砍掉全部 14 次跨边界动画曲线读取与骨骼 Transform 写入 |
| **C. 原生动画剔除覆写** (`+0x1049..0x1724`) | **无条件执行**（即使 `isVisible == false` 或 `IK == 0` 仍执行！）比较 `distance > EFTHardSettings.AnimatorCullDistance (+0x488)` | 近距强制写回 `IAnimator.cullingMode = AlwaysAnimate (0)`；远距强制写回 **`CullUpdateTransforms (1)`**（**从未设置 `CullCompletely (2)`**）。外部修改 `cullingMode` 会被 `VisualPass` 每帧覆写，必须在 `VisualPass` 后置或跳过拦截中维持 |
| **D. 武器后置变换** (`+0x1729..0x186D`) | **无条件执行**（只要 `_armsupdated \|\| _armsUpdateMode == Auto`） | 每帧执行 `ProceduralWeaponAnimation.LateTransformations(dt)` 与 `HandsController` 晚更新 |

---

## 2. 原生 C++ 黑盒（`10.63 ms`）的 3 大实证来源

1. **锁核超额订阅（M1a）**：
   - `Win32 ProcessAffinityMask = 0x5555`（8/16 逻辑核）vs `JobsUtility.JobWorkerCount = 15`。
   - `EFT.Utilities.CpuAffinityHelper.SetAffinityToLogicalCoresEnabled(bool)`（RVA `0xE4AA30`, `ICF = 1`）是唯一内部锁核入口，拦截后可直接用 Win32 `SetProcessAffinityMask` 解锁全逻辑核并合理对齐 `JobWorkerCount`。
2. **`UnityEngine.Animator` 原生 C++ 全频求值（M1b 主战场）**：
   - `EFT.Player.BodyUpdate(2)`（RVA `0x25F0D60`）首行即检查 `cmp dword ptr [rdi+0AECh], 1`（`_bodyUpdateMode == Manual`）。由于 AI 默认 `BodyUpdateMode = Auto (0)`，托管 `BodyUpdate` 跳过循环（仅 `0.001 ms`），而底层 `IAnimator`（`AnimationSystem.UnityAnimatorWrapper` 包装的原生 `UnityEngine.Animator`）以 `enabled = true` 且 `cullingMode = AlwaysAnimate (0)` 或 `CullUpdateTransforms (1)` 在 Unity C++ Director 循环内全帧求值状态机与混合树。
   - `IAnimator`（位于 `AnimationSystem.Types.dll`）完整公开了 `enabled`、`cullingMode`、`keepAnimatorControllerStateOnDisable` 与 `Update(float)`。对 T3 远距/不可见 AI：
     - 模式 A（`CullCompletely`）：将 Body/Arms `cullingMode` 设为 `AnimatorCullingMode.CullCompletely (2)`；
     - 模式 B（`ManualThrottle`，默认）：设置 `keepAnimatorControllerStateOnDisable = true`、`enabled = false`、`cullingMode = CullCompletely (2)`，按错峰步长（如每 6 帧 ≈ 8–12 Hz）显式调用 `Update(accumulatedDt)`，跳过帧上 Unity C++ 零动画求值；唤醒/开镜/受击/死亡同帧恢复 `enabled = true` + `Update(0f)` 冲刷骨骼。
3. **`OfflinePlayerCulling` 仅做 `Renderer.forceRenderingOff`（M1b 协同增益）**：
   - 反汇编 `OfflinePlayerCulling.ApplyVisibleState()`（RVA `0x1EC0C40`, `ICF = 1`）证实其**唯一动作**是对 `PlayerBody.GetRenderersNonAlloc` 遍历调用 `Renderer.set_forceRenderingOff(!isVisible)`；
   - M0 跨状态实测已证明：每多隐藏 1 名未剔除远距 AI 即可省下 **`~0.36 ms`** 原生 C++ 渲染/蒙皮黑盒。配合我们的双视锥检测：对明确位于主相机与开镜相机双视锥外的 T3 AI 同步切 `SetMode(Hidden)`；对位于主视锥内但 EFT 原生遮挡剔除已判 `IsVisible == false` 的墙后 AI 保持 `SetMode(Auto)`（让原生遮挡系统在探头瞬间自动恢复渲染）同时将动画/VisualPass/TriggerSearcher 降入 T3；对进入开镜视锥的 AI 强制 `SetMode(Visible)` 确保 200–400m 狙击零隐身。

---

## 3. 避坑核验清单（反汇编排除的假热点与雷区）

- **`EFT.Player.Sleep(bool)`**：VA `0x1806C2000`（`ICF = 10,743`）—— **完全空函数**，绝不可调用期望生效，更绝不可 Hook。
- **`EFT.Player.ArmsLateUpdate(float)`**：其内 `PhysicsExtensions.Simulation.SyncTransforms()` 受 `cmp byte ptr [rbx+0CA1h], 0`（`IsYourPlayer`）门控，**仅主玩家触发**，不消耗 AI 物理时间。
- **`EFT.LocalPlayer.ToggleTriggerColliderSearcher(bool)`**：RVA `0xBA59F0`（8 条指令），直接写 `_triggerColliderSearcher.IsEnabled (+0x58)`；关闭后 `UpdateTriggerColliderSearcher` 在 `+0x00CA` 直接返回，无需 Harmony Hook 即可回收 `~0.435 ms/帧`。
- **所有 M1 目标 Hook 点 ICF 核验**：`CpuAffinityHelper.SetAffinityToLogicalCoresEnabled`、`Player.VisualPass`、`Player.PropUpdate`、`Player.ApplyShot`、`LocalPlayer.OnDead`、`IkBatchScheduler.ExecuteFullBodyStage`、`Player.ExecuteLocalSceneFovBatch` 均为 **`ICF = 1`**（唯一原生地址，安全可挂钩）。
