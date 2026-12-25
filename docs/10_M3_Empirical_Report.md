# M3 实机闭环验收报告（WPR 原生火焰图外科手术 · `v0.4.1-m3`）

- **归档日期**：`2026-12-26`
- **发布版本**：`SPT-MultiCore-AI v0.4.1`（Git Tag：`v0.4.1-m3`）
- **测试地图与环境**：立交桥（`Shopping_Mall_Scripts`），`28~30` 全活跃 AI，`HookTier = Off`（零探针开销），100% 满血原版 AI 大脑（`M2a/b/c = false`）
- **前置火焰图证据**：[09_M3_WPR_Flamegraph_Analysis.md](09_M3_WPR_Flamegraph_Analysis.md)（`logs/eft_m1c_mall_cpu.etl`，`697 MB`，`11,004` 主线程实机栈样本）

---

## 一、从 `v0.4.0` 到 `v0.4.1` 的实机排雷复盘（单变量证伪与修正）

### 1.1 `v0.4.0` 初测抓出的两个 M3a 反噬问题（`4.4 GHz` 基线）
在 `v0.4.0` 首次实机测试中，**M3c~M3f 四个 BSG 屎山补丁实现了零插件报错、极高命中率**（`Ext 61%`、`CC 43%`、`Pose 93%`、`Host 95%`、`Wpn 99%`），同时 `M3b` Worker 扫描实测证实了 **8C/16T 黄金甜点为 `W = 6 ~ 8`**（显著优于 `W = 15`）：

| `v0.4.0` 同点位 Worker 扫描（`AI=28, Cbt=1~2`） | Avg FPS (帧时间) | 1% Low FPS | 连续稳态窗口表现 |
| :--- | :---: | :---: | :--- |
| **`M3 W=6`** | **`83.6`** (`11.96 ms`) | **`72.6`** | 稳态 `81.8 ~ 83.6 FPS`，1% Low 比 `M1c (66.4)` 高 `+6.2 FPS` |
| **`M3 W=8`** | **`83.2`** (`12.01 ms`) | **`72.3`** | 连续 4 窗 `82.5 ~ 83.3 FPS`，**零掉帧抖动** |
| **`M3 W=11`** | `83.0` (`12.04 ms`) | `59.3` | 连续 4 窗 `82.0 ~ 83.0 FPS` |
| **`M3 W=15`** | **`79.3`** (`12.61 ms`) | `69.4` | 稳态下滑至 `74.6 ~ 76.3 FPS (13.11 ~ 13.49 ms)`，比 `W=6/8` 慢 **`+0.6 ~ +1.2 ms`** |

但 `v0.4.0` 稳态相比 `M1c` 平均帧未达到预期 `~1.0 ms` 降幅，排查 `BepInEx\LogOutput.log` 当场锁定两大反噬元凶：
1. **`M3aSkipT3ArmsAnimator = true` 引发真实游戏报错（19 次）**：
   - T3 远距霰弹枪 Scav（`mp155` / `saiga12k` / `mossberg_590a1`）在装弹/拉栓时等待 `ArmsAnimator` 触发 `UtilityOperationEvent`，超时后反复触发 `UnityEngine.Debug.LogError` + 完整栈追踪写盘。
2. **`M3aUseNativeBatchPulse = true` 引发 `Animator.enabled` 反复重绑税**：
   - 25 个 T3 AI 每 8 帧反复执行 `Behaviour.set_enabled(false <-> true)`，导致每帧约 6 次 `Animator::AddToManager / RemoveFromManager` 管线重绑，吃掉了 M3c~M3f 省出的绝大部分毫秒数（与 M1b 早期反复切换 `cullingMode` 触发 `OnCullingModeChanged` 属同类 Unity C++ 反模式）。

### 1.2 `v0.4.1` 精准修正清单
- **永久默认关闭 `M3aSkipT3ArmsAnimator = false`**（100% 根治霰弹枪 `UtilityOperationEvent` 报错）；
- **永久默认关闭 `M3aUseNativeBatchPulse = false`**（保留 M1b 低开销 `ManualThrottle`，仅启用 `M3aKeepT2NativeParallel = true` 让 T2 远距可见 AI 留在 Unity 原生并行管线）；
- **`M3bJobWorkerCount` 默认锁定 `8`**（8C/16T 零抖动甜点，`Affinity` 保持 `0xFFFF` 全 16 线程开放）；
- **`M3c` 物理邻居缓存调优**：安全余量 `0.35m -> 0.45m`、`MaxAge 0.07s -> 0.10s`，移除冗余 `count` 失效判定（命中时主动回写 `count` 与 `_castRadius`），将 `Ext / CC` 命中率从 `61% / 43%` 提升至 **`74% / 61%`**。

---

## 二、`v0.4.1` 同点位回程闭环实测成绩（`M3 -> Off -> M1c -> M3`，4.6 GHz，0 报错）

测试报告：`logs/profiler_*_20261226_035245 .. 035337.md` + `BepInEx\LogOutput.log` 连续 120 帧窗口全记录。

| 阶段 | 导出窗口 Avg / 1% Low | 同站位连续稳态窗口均值 | 较原版 (`Off`) 净提速 | 较 `M1c_FullM1` 净提速 | 日志报错 |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **`Off`（原版）** | `63.7` / `45.7` (`15.70 ms`) | `62.4 ~ 63.9 FPS`（均值 **`15.85 ms`**） | 基线 | — | — |
| **`M1c_FullM1` (`W=15`)** | `83.1` / `71.5` (`12.03 ms`) | 稳态 `82.9 ~ 83.1 FPS`（**`12.05 ms`**） | **`-3.67 ms` (+30.5%)** | 基线 | `0` |
| **`M3_FullM3 v0.4.1` (`W=8`)** | **`88.6` / `74.1`** (`11.29 ms`) | `LOD 0/0/2/27`：`87.3 ~ 88.6 FPS`（**`11.38 ms`**）<br>`LOD 0/0/0/29`：**`89.3 ~ 93.4 FPS`**（**`10.71 ~ 11.20 ms`**）<br>同区 `28 AI`：**`95.9 ~ 99.3 FPS`**（**`10.07 ~ 10.45 ms`**，1% Low **`83.6`**） | **`-4.41 ~ -5.14 ms` (+39% ~ +46%)** | **`-0.74 ~ -1.32 ms` (+5.5 ~ +10.3 FPS)** | **`0` 错误 / `0` 警告** |

### M3c~M3f 实测缓存命中率与稳定性
- **`M3c-1` (`SimpleCharacterController.UpdateNeighboursColliders`)**：**`55% ~ 61%`** 命中（且 100% 调用均将 4 次 `Collider.get_bounds()` 压为 1 次；主玩家默认只合 `get_bounds()` 不缓存保原版手感）
- **`M3c-2` (`ColliderExtrusion.RefreshNeighbours`)**：**`73% ~ 74%`** 命中（严格满足球体包含三角不等式 + 满容自动回退原半径，零穿模）
- **`M3d` (`MovementContext.CanStandAt`, AI 专用)**：**`93%`** 命中（位置+高度单调缓存，主玩家 100% 不干预）
- **`M3e` (`BotGroupHostility.UpdateHostilityStatusForAllPlayers`)**：**`94% ~ 96%`** 跳过（4 Hz 错峰 + `ApplyShot` / `OnDead` / 存活人数变化 0 帧标脏）
- **`M3f` (`FirearmController.WeaponOverlapping`)**：**`97% ~ 100%`** 跳过（主玩家与 T0 近战/交战 AI 100% 满帧，仅跳过已展开枪管的远距 AI）

---

## 三、GPU 占用率上限解释与下一步 M4（Rust 原生 Inline Hook）规划

### 为什么 90~99 FPS 下 RTX 3060 Laptop 占用仍约 45%–55%？
- 1080p + DLSS 下 RTX 3060 单帧实际 GPU 渲染耗时仅 **`~4.5 ~ 5.5 ms`**（理论满载 180–220 FPS）；
- 当前 CPU 主线程总帧时间已从原版 `15.85 ms` 压至 `10.1 ~ 11.3 ms`（距离 0-AI 空立交桥底噪 `7.4 ms` 仅剩 **`2.7 ~ 3.9 ms`** AI 余量），因此 GPU 每帧工作 5 ms 后即等待下一帧提交，属正常 CPU 架构极限；关闭 DLSS 或提高原生画质/纹理/阴影可免费吃满闲置 GPU 算力而不掉帧。

### M4 里程碑：第二份 WPR 火焰图 + **直击 `UnityPlayer.dll` C++ 底层**的 Rust 原生 Inline Hook DLL（`SPTMultiCoreAI.Native.dll`）
M3 之所以优先用 C# Harmony 落地，是因为这 5 个 BSG 热点每帧合计仅调用约 55 次，C# 过桥税 `< 0.03 ms`，先用 C# 能 5 分钟内验证并排掉 `NativeBatchPulse`/`ArmsAnimator` 的坑。进入 **M4** 后（本机已安装 Rust 工具链），我们将正式构建 **`SPTMultiCoreAI.Native.dll`** 并**把直击 `UnityPlayer.dll` C++ 底层列为第一优先探索目标**：
1. **对当前 `v0.4.1` (`M3_FullM3`) 录制第二份 10 秒 WPR `.etl` 火焰图（`logs/eft_m3_mall_cpu.etl`）**，用 `EtlAnalyzer` 5 秒解析出砍完 M3 后剩下 `~10.5 ms` 里排前 20 的**新原生热点**——**重点深挖 `UnityPlayer.dll` 纯 C++ 底层热点**（Mecanim `Animator`/`PlayableGraph` 同步路径、`JobQueue`、`Camera.Cull` 光源/物体裁剪、PhysX 入口）以及 `GameAssembly.dll` 残余热点（`GroundCollisionRaycast`、`SimpleCharacterController.Move`、`LocalSceneIkBatch` 等）；
2. **搭建 `native/spt_multicore_native`（Rust `cdylib` + `minhook` / `retour-rs`）**，通过 `P/Invoke` 从 `SPTMultiCoreAI.dll` 加载并保留 `Insert` 键即时无损卸载/恢复；
3. **双线 Rust 原生 Inline Hook 替换屎山**：
   - **主攻线 A（直击 `UnityPlayer.dll` C++ 底层）**：这是 C# Harmony 根本无法触达的区域——对 WPR #2 锁定的 `UnityPlayer.dll` 内部 C++ 热函数做精准 x64 反汇编，验证安全边界后直接用 Rust 原生 Inline Hook 接管优化；
   - **主攻线 B（`GameAssembly.dll` 高频热路径下沉 Rust）**：将高频物理/射线/IK 热路径下沉到零 GC、零 `Il2CppInterop` 过桥、支持 `AVX2` SIMD 的纯 Rust 机器码。
