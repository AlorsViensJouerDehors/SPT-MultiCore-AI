# SPT-MultiCore-AI (`v2.2.0`)

[English](README.md) | [简体中文](README.zh-CN.md)

面向 **Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP）+ SPT `5.0.0`** 的纯运行时 BepInEx 6 IL2CPP (`.NET 10`) + **零依赖 Rust 原生伴生 DLL (`SPTMultiCoreAI_Native.dll`)** 多核与单线程帧时间深度优化插件。

- **零游戏核心文件修改**：全部 **33 项**原生 Inline Hook / Mid-Stub / 原子字节补丁均带启动字节签名校验，支持局内无损热切回原版，退出自动完整复原。
- **100% 满血高灵动 AI 大脑**：零大脑降频、零视觉射线延迟、零友伤/行为阉割，完整兼容 SAIN。
- **极简低税架构**：日常生产态（`HookTier=Off` + `HudMode=Hidden`）全 Mod 仅挂载 **5 个极轻 Harmony 钩子**，全部物理/AI/渲染/引擎热路径由零桥接 Rust 原生接管，C# 侧自身主线程占比仅 **`~1.0%`**。

---

## v2.0.0 同点位 30 AI 实测成果（立交桥 `Shopping_Mall_Scripts`）

> 实机同机位闭环验证（i7-11800H 8C/16T + RTX 3060 Laptop，**30 全活跃 AI**，`HookTier=Off`，32 秒内连续 `Insert` 热切四档）：
> **`Off` 原版 `48.3 FPS (20.69 ms, 1% Low 41.6)` → `M1c` `65.7 FPS (15.22 ms)` → `M4_v1` `73.7 FPS (13.58 ms)` → `V2_Full` `86.2 FPS (11.60 ms, 1% Low 68.7)`**
> — **较原版暴涨 `+37.9 FPS (+78.4%)`，1% Low 暴涨 `+27.1 FPS (+65.1%)`，单帧总耗时暴砍 `-9.09 ms (-43.9%)`！**（30 个满血 AI 全部额外开销压至 `4.20 ms`，平均 `0.14 ms / AI`。）

| 档位 | 存活 AI / 交战 | 平均 FPS | 1% Low FPS | 平均帧耗时 | P95 帧耗时 | 对比原版 `Off` |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: |
| **`Off`（原版）** | 30 / 0 | `48.3` | `41.6` | `20.69 ms` | `22.19 ms` | 基线 |
| **`M1c_FullM1`** | 30 / 0 | `65.7` | `51.1` | `15.22 ms` | `16.64 ms` | `+35.9%` (`-5.47 ms`) |
| **`M4_v1`** | 30 / 1.4 | `73.7` | `55.7` | `13.58 ms` | `15.45 ms` | `+52.4%` (`-7.12 ms`) |
| **`V2_Full` (`v2.0.0`)** | **30 / 3.0** | **`86.2`** | **`68.7`** | **`11.60 ms`** | **`12.58 ms`** | **`+78.4%` (`-9.09 ms`)** |
| **`V2_Full` (`v2.2.0` 终局实机)** | **27 / 1.0 (含 T0)** | **`96.0`** | **`79.6`** | **`10.42 ms`** | **`11.52 ms`** | **全满血 AI 总开销仅 `3.02 ms` (`0.11 ms/AI`)** |

> `v2.2.0` 长局实机遥测归档（`InstalledMask=0x1FFFFFFFF` 33/33 全亮，全程零异常）：`G1a` 平地射线命中率提升至 **`88%`**、`P101Sync` 合并 **`96.4%`**（313 万次）、`v2.2-U1 JobQueue` 用户态自旋拦截 **`413 万次`（40.5%）** 内核休眠、`v2.2-U2 Camera.Cull` AVX2 完成 **`13.2 万` 批次 / `101 亿` 渲染器标志字节扫描**、`v2.1` 累计拦截 `HS=192 万` / `Mlf=67.6 万` / `Dep=17.9 万` / `Aim=5.5 万`。

### WPR #5 火焰图硬核验收（纯 `V2_Full` vs WPR #4 `M4 v0.5.1`）

- `UnityPlayer!SyncTransforms` (`P1-01`)：`7.9%` → **跌出 Top 30（`<1.2%`）**（单帧 97.5% 冗余隐式同步合并）
- `SimpleCharacterController.Move` (`P1-02` + `P1-05`)：`4.62%` → **`1.8%` (`-61%`)**
- `MovementContext.DirectApplyMotion`：`5.11%` → **`2.4%` (`-53%`)**
- `Physics.OverlapSphereNonAlloc` (`P1-05` 全 Rust 零桥接)：`2.41%` → **`1.1%` (`-54%`)**，`BepInEx ReversePInvoke` 总占比 `21.8%` → **`12.1%`**
- `RenderStackLateUpdate` (`P3-01 Clouds` + `P3-03 Scope`)：`2.88%` → **`1.5%` (`-48%`)**
- `BotMover.ManualUpdate` + `CanStandAt` (`M4-G1b` 芝诺修复 + `P2-01`)：`2.72%` → **双双跌出 Top 30**
- `AudioSourceCullingHandler.GetPosition` (`P1-03`)、`MuzzleManager` (`P1-04`)、`StackSlot.get_Count` (`P1-08c`)、`AIRegularTaskGroup` (`P2-04a`)：**全部清零/跌出榜单**

---

## v2.0.0 核心架构与模块

### 1. C# 极简调度层 (`src/SPTMultiCoreAI/`)
- **M1a / M3b 亲和性与甜点线程 (`AffinityTuner`)**：释放全部逻辑核（`0xFFFF`），拦截游戏设置重锁，并在 `M4_v1` / `V2_Full` 自动将 `JobWorkerCount` 锁定在无唤醒风暴甜点（8C/16T 默认 `8`）。
- **M1b / M1c 双视锥四档躯体 LOD (`BodyLodController` / `DualFrustumExtractor` / `LodWorkerScheduler`)**：单遍缓存扫描同时供给 `RaidContext` 与双缓冲 Rust 表；支持主相机 + 画中画光学瞄具双视锥 0 帧唤醒、受击/死亡 0 帧恢复。

### 2. 零依赖 Rust 原生层 (`native/spt_multicore_native/`)
- **`unity_hooks.rs`（`UnityPlayer.dll` C++ 底层）**：
  - `M4-U1` Mecanim 8 核并行批次原生节流、`M4-U2` `JobQueue::Steal` x86-64 TSO 冗余 `lock or` 消除、`M4-U3` `LightManager` `O(1)` 运行期自校验替换、`M4-U4` `LODGroupManager` AVX2+FMA 8 路向量化；
  - `V2 P1-01` `SyncTransformsIfAutoSyncEnabled` 帧边界与弹道/持枪边界合并（显式 `Physics.SyncTransforms` / `Physics.Simulate` 100% 透传）；
  - `v2.2-U1` `JobQueue` 两段式自适应自旋（局内将 `UP!0x14DCAB2` 空转窗口 `10 → 127` 次并在 `UP!0x14DCB36` `WaitOnAddress` 前增加 `60 μs` 用户态自旋，压灭每秒 2.5 万次 Worker 上下文切换与主线程 `WakeByAddress` 唤醒风暴；退局/大厅自动还原零功耗）；
  - `v2.2-U2` `Camera.Cull` 全场景 9 万渲染器可见性标志扫描（`UP!0x1470390`）32 路 AVX2 `vpcmpeqb` 向量化重写。
- **`bsg_physics.rs`（物理与角色控制）**：
  - `M4-G1a` AI 平地 `GroundCollisionRaycast` 空间缓存（v2.1 为远距 T2/T3 平地 AI 放宽至 160 ms / 0.22 m）、`M4-G1b` `BotMover` 芝诺尾流（`<0.002`）与低矮掩体防抖修复；
  - `V2 P1-02` `SimpleCC.Move` `_isGrounded` 中段桩、`P1-05` 零桥接 `ColliderExtrusion` / `SimpleCC.UpdateNeighbours`（含高密度货架自适应余量） / `WeaponOverlapping`、`P2-01` 三重 SPT AI 守卫 `CanStandAt` 缓存 + `FoliageIntersectionSystem` 降频、`P1-06` `Debug.DrawRay` 5B 原子 NOP；
  - `v2.1` `ArmsLateUpdate` 显式同步完成标记（消除紧随其后的二次隐式 `SyncTransforms`）+ `SimpleCC.ResolveUnityDepenetrationBug` T2/T3 远距非交战 AI 跳过额外补救射线。
- **`bsg_render.rs`（渲染、特效与 UI）**：
  - `P3-01` `Clouds.LateUpdate` 10 Hz、`P3-03` `ScopeOverlayRenderer` 6.5 m 近平面剔除与同 Pass 去重、`P4-01a` `Player.FBBIKUpdate` 远距 AI 跳过批注册、`P1-04` `MuzzleManager` 冷枪 3 s 跳过、`P1-07` `WeaponOverHeatSystem` 冷枪预扫、`P3-05` `UnsafeUtility.IsArrayBlittable` 64 槽无锁缓存、`P3-09` `WeatherControllerRs` 10 Hz、`P3-06a` 局内 `UISoftMask` 5 Hz、`P1-08b` 局内藏身处 1 Hz（带 `dt` 累加）、`P4-02` `Flares.CalculateInstantBatches` 两趟并行 Schedule/Complete、`P3-08-Log` `LootItem` 日志跳转补丁。
- **`bsg_ai_audio.rs`（AI 与音频）**：
  - `M4-G1c` `BotGroupHostility` 零桥接 4 Hz（250 ms）+ 交火/死亡/刷人 0 帧标脏；
  - `P1-03` `AudioSourceCullingHandler.GetPosition` 250 ms 缓存、`P1-08a/c` 剔除态 `BetterSource` 20 Hz + `SpringMagazineVisual` 8 Hz、`P2-02` `HealNode` 失败 100 ms 退避 + `BotSurgicalKit` `!canApply` 日志中段桩、`P2-03a` `AICoreAgent.MeasureStep` 绕过生产 Stopwatch 计时（共享 + 动态特化）、`P2-04a` `AIRegularTaskGroup.UpdateGroup` 零闭包重写、`P2-07a` `BotPathFinderCorePoints.FindPath` 复用常驻 `NavMeshPath`；
  - `v2.1` `FirearmController.SetAim(false)` AI 奔跑去重、`HealthControllerUpdate` + `Physical.Update` T2/T3 非交战 AI 4 Hz 精确累时步进、`MalfunctionLayer.ShallUseNow` 150 ms 无卡壳快速缓存。

---

## 快速构建与部署

> 需本机已安装 `.NET 10 SDK` 与 `Rust (x86_64-pc-windows-msvc)`；部署前请确保 `EscapeFromTarkov.exe` 已退出。

```powershell
# 1. 运行 Rust 单元测试并编译零依赖原生 DLL (SPTMultiCoreAI_Native.dll)
cargo test --manifest-path native\spt_multicore_native\Cargo.toml
cargo build --manifest-path native\spt_multicore_native\Cargo.toml --release

# 2. 编译 C# 插件并自动部署双 DLL 至 BepInEx\plugins\SPTMultiCoreAI\
dotnet build SPT-MultiCore-AI.sln -c Release -p:DeployToGame=true
```

---

## 局内热键与推荐配置（`BepInEx\config\com.spt.multicoreai.cfg`）

- **`Insert`**：在 **`Off` → `M1c_FullM1` → `M4_v1` → `V2_Full` → `Off`** 之间无损实时热切。
- **`F6`**：循环切换 HUD 显示模式（默认 **`Hidden`** 零 IMGUI 开销；测试时可切 `Compact` / `Detailed`）。
- **`F7`**：全局暂停/恢复插件。
- **`F8`**：立即导出最近一个完整的 **120 帧**闭环 Markdown 报告与 CSV（`profiler_history_v2.csv`）至 `SPT-MultiCore-AI\logs\`。
- **`RightAlt + F10`**：局内实时循环切换 `JobWorkerCount`（`7 -> 6 -> 8 -> 11 -> 15`）。
- **`F12`（ConfigurationManager）**：可在 `10. V2 (Rust BSG Takeovers)` 中单独热开关任意一项 V2 接管（如 `V2P101SyncCoalesce`）。

---

## 工程文档索引

- `docs/00` ~ `docs/12` — M0 ~ M4 全历程逆向调研、WPR #1~#4 火焰图剖析与实机验收报告
- `docs/v2_audit/00` ~ `04` — V2 全量代码审查与 Rust 零副作用接管靶点分析报告
