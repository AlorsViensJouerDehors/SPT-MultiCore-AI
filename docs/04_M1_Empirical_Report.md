# M1 实机实证报告与 M2 / M3 路线图重校准（Interchange 30 AI）

> **采集日期**：2026-12-25  
> **版本标签**：`v0.2.0-m1`  
> **测试环境**：Escape from Tarkov `1.3.5.1.48982` (Unity `6000.5.7f1` / IL2CPP) + SPT `5.0.0` + i7-11800H (8C/16T) / RTX 3060 Laptop 6GB / 16 GB RAM  
> **测试条件**：Interchange（`Shopping_Mall_Scripts`），29–30 名全活跃 AI（`MyAILimit = OFF`，零大脑冻结），**所有数据均在 `HookTier = Detailed`（33 个 Profiler 钩子全开）下测得**。

---

## 1. M1 单变量闭环实测总账（完整 120 帧窗口，同机位对照）

| 阶段 | 采样帧 | 活跃 AI (`Combat`) | LOD 分布 (`T0/1/2/3`) | 平均 FPS / 1% Low | 整帧耗时 / P95 | `Brain` | `Body` (`Late` / `Vis` / `Trig`) | **估算原生 C++ 黑盒** | 较基线变化 |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| **`M1_OFF` 原版基线** | `120f` | `30.0` (`4.0`) | `0/0/0/0` | **`41.4` / `28.3`** | `24.13` / `28.78 ms` | `2.02 ms` | `5.50` (`3.93` / `0.41` / `0.47`) | **`9.21 ms`** | 基线 |
| **`M1a`（核亲和性与 Worker）** | `120f` | `29.4~30.0` (`4~4.8`) | `0/0/0/0` | `43.5 ~ 51.1` / `28.3 ~ 46.0` | `19.58 ~ 22.99 ms` | `1.85 ~ 1.92` | `3.67 ~ 3.89` (`2.38~2.54` / `0.36` / `0.29`) | `6.67 ~ 9.79 ms` | 本局原版已为 `0xFFFF`（16 核全开），自动保留 `15W` 零回退并成功拦截 EFT 重锁 |
| **`M1b`（双视锥并行 LOD + 动画/触发器/剔除）** | `120f` | `29.0` (`4.0`) | `0/4/0/25` | **`70.5` / `55.5`** | **`14.18`** / `16.29 ms` | `1.56 ms` | **`1.82`** (`0.83` / `0.37` / **`0.004`**) | **`3.40 ms`** | **`-9.95 ms`（`+70.3%` FPS）** |
| **`M1c`（+ `VisualPass` / `PropUpdate` 错峰）** | `120f` | `30.0` (`4.0`) | `0/4/0/26` | **`73.8` / `53.1`** | **`13.56`** / `14.92 ms` | `1.64 ms` | **`1.64`** (`0.65` / **`0.091`** (`7.2/f`) / **`0.004`**) | **`2.88 ms`** | **`-10.57 ms`（`+78.3%` FPS，1% Low `+87.6%`）** |
| **`M1c` 稳态巡逻窗口（参考）** | `120f` | `29.0` (`0.0`) | `1/1/0/27` | **`78.7` / `65.3`** | **`12.71`** / `14.14 ms` | `0.69 ms` | `1.54` (`0.51` / `0.07` / `0.04`) | `3.08 ms` | 切 `HookTier=Off` 预计再省 `0.8~1.2 ms`（奔 `80~88 FPS`） |

### 关键收益拆解（`-10.57 ms` 占 30-AI 总增耗 `16.73 ms` 的 **63.2%**）
1. **原生 C++ 黑盒**：`9.21 ms → 2.88 ms`（**`-6.33 ms`, `-68.7%`**）—— 切断 26+ 名远距/不可见 AI 的 `UnityEngine.Animator` 满帧求值后，同步瓦解了骨骼 `Transform` 高频标脏引发的 `Physics.autoSyncTransforms` 连锁同步风暴。
2. **`Player(AI).LateUpdate`**：`3.928 ms → 0.654 ms`（**`-3.274 ms`, `-83.4%`**）—— `VisualPass` 降至 `0.091 ms`（调用 `30/f → 7.2/f`），同时 `LateUpdate` 内部延迟移动触发的 PhysX 同步开销暴降。
3. **`UpdateTriggerColliderSearcher`**：`0.468 ms → 0.004 ms`（**`-0.464 ms`, `-99.1%`**）。
4. **`LocalPlayer(AI).ManualUpdate`**：`1.221 ms → 0.694 ms`（**`-0.527 ms`, `-43.2%`**）。

---

## 2. M1 实机踩坑与迭代实录（为什么第二轮立涨 `+27 FPS`）

1. **`Animator.cullingMode` 反复翻转抖动（M1.0 自伤 `+2.4 ms`）**：
   - 首轮 M1b 测试中，`VisualPass` 反而从 `0.48 ms` 飙升至 **`2.85 ms`**。定位根因：`VisualPass()` 每帧写回 `CullUpdateTransforms (1)`，而我们的 `VisualPass_Postfix` 又反手改成 `CullCompletely (2)`，导致每帧触发数十次 Unity C++ `Animator::OnCullingModeChanged()` 重建。
   - **修复**：在 `ManualThrottle`（`enabled = false` + 错峰手动 `Update(accumDt)`）模式下**完全不改写 `cullingMode`**（已禁用 `Animator` 不会进入 C++ Director，无需修改 `cullingMode`），修复后 `M1b` 立刻由 `45.4 FPS` 跃升至 **`70.5 FPS`**。
2. **AI 实机动画器类型确认**：
   - 升级版 `EngineAudit` 证实立交桥全部抽样 AI 均为 **`AnimationSystem.UnityAnimatorWrapper`**，且 EFT 默认已置 `keepAnimatorControllerStateOnDisable = True`；全程零 Unity Animator 警告、零崩溃。
3. **`M1a` 锁核拦截钩子参数名 & 全 16 核 Worker 策略**：
   - 修正 `SetAffinityToLogicalCoresEnabled(bool enabled)` 参数名；实测全 16 核（`0xFFFF`）下 `JobWorkerCount = 15` 优于强降至 `12`，因此改为**仅在 OS 锁核（如 `0x5555`）时收紧 Worker，全核自动保留满额**。
4. **`F8` 120 帧窗口导出防偏**：
   - 改为优先导出当前阶段最近一个已完成的完整 `120f` 窗口（HUD 标注 `[120f READY]`），避免手动按 `F8` 落入刚清零的短窗口。

---

## 3. 基于 13.56 ms 现状的 M2 / M3 路线图重校准

在当前 `13.56 ms`（73.8 FPS）主线程账本中，为什么总 CPU 占用与 RTX 3060 GPU 占用尚未吃满？
- Unity 单主线程满载仅占 16 逻辑核总占用的 `6.25%`；只有把主线程从 `13.56 ms` 进一步压进 **`9 ~ 11 ms`（90 ~ 110+ FPS）**，主线程吐帧速度才能把 RTX 3060 喂到 `85% ~ 99%` 满载。
- 剩余耗时由两大部分构成：**AI 残余（约 `~5.0 ms`）** + **0-AI 场景基础开销（约 `~7.4 ms`）**。据此将后续里程碑重校准如下：

### Milestone 2（`M2`）：AI 残余 5 ms 深度收割 + 交战稳帧（目标再回收 `2.5 ~ 3.5 ms` → `90 ~ 105+ FPS`）
1. **M2-Pre（离线逆向剩余 `2.88 ms` 原生黑盒与 `0.56 ms` `LateUpdate` 残余）**：
   - 拆解 `Player.LateUpdate (+0x00F9)` 延迟移动 / `ImpostorCharacterController`、AI 空间音频（`BetterAudio` / `SpatialAudioSystem` / `AudioSource`）、以及 T3 状态下 `Physics.autoSyncTransforms` 与 1,170 碰撞体的残留触发源。
2. **M2a（远距非交战 AI 大脑与位移轻量化错峰）**：
   - 对 T3 远距非交战 AI 的 `BotOwner.UpdateManual`（`1.00 ms`）实施错峰降频（15–20 Hz，遇敌/受击/听觉事件 0 帧唤醒，保持完整巡逻与活世界生态）；
   - 评估并落地 T3 远距 AI `LocalPlayer.ManualUpdate`（`0.69 ms`）与 `ArmsUpdate`（`0.12 ms`）的安全累时错峰，以及 M2-Pre 定位出的原生黑盒残余切口（如远距 AI 音频降频）。
3. **M2b（复用 Probe-A `9.97x` `RaycastCommand.ScheduleBatch` 交战稳帧）**：
   - 将中远距（`>15m`）`LookSensor` / `EnemyPartVision` / 掩体探测射线卸载至 Unity C++ Worker 并行批处理，削平多人激战时的 P99 / 1% Low 尖刺。

### Milestone 3（`M3`）：0-AI 场景基础开销（`~7.40 ms`）与散落物资（Loose Loot）专题优化（目标再回收 `1.5 ~ 3.0 ms` → 喂饱 GPU 冲向 `100 ~ 120+ FPS`）
1. **M3-Pre（0-AI 基线剖面与散落物资审计）**：
   - 专门对立交桥 0-AI 场景做主线程账本剖析，量化 **`GameWorld` 散落物资（`LootItem` / `ObservedLootItem`）数量、碰撞体/刚体/阴影投射/Draw Call 占比**，以及 `WorldInteractiveObject`、`SpatialAudioSystem`、`TOD_Sky`/天气系统与原生剔除系统的真实主线程耗时。
2. **M3a（散落物资与静态容器分层瘦身）**：
   - 基于 M3-Pre 实证，对远距/双视锥外零碎散落物资执行渲染/阴影/非必要物理碰撞体与刚体休眠裁剪（近距拾取范围与高倍镜视锥 0 帧保护，绝不影响搜刮、任务物品与透视判定）。
3. **M3b（非 AI 场景热点精修）**：
   - 依据 M3-Pre 数据针对性裁剪经实证为 Top 瓶口的非 AI 主线程开销（音频传播/光照/环境更新频率），推动主线程下探 `9 ~ 10 ms` 以释放 RTX 3060 全部图形算力。
