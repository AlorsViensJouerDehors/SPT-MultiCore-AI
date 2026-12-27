# SPT-MultiCore-AI (`v2.6.1`)

面向 **Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP）+ SPT `5.0.0`** 的纯运行时 BepInEx 6 IL2CPP (`.NET 10`) + **零依赖 Rust 原生伴生 DLL (`SPTMultiCoreAI_Native.dll`)** 多核与单线程帧时间深度优化插件。

- **零游戏核心文件修改**：全部 **39 项**原生 Inline Hook / Mid-Stub / 原子字节补丁均带启动字节签名校验，支持局内无损热切回原版，退出自动完整复原。
- **100% 免疫 Windows ASLR / `.NET 10` 虚拟内存挤压**：`v2.6.1` 新增双区分离中继回退（当 `GameAssembly.dll` 被重定位到低地址堆区且周围 `largest free block = 0 KB` 时，自动验证并使用 `GameAssembly.dll` 自身可执行段尾部的全零页对齐余量存放 16B `FF 25` 中继，彻底杜绝偶发漏钩）。
- **100% 满血高灵动 AI 大脑**：零大脑降频、零视觉射线延迟、零友伤/行为阉割，完整兼容 SAIN。
- **零每帧 Harmony 过桥税**：日常生产态（`HookTier=Off` + `HudMode=Hidden`）全 Mod 仅挂 **2 个极罕见事件 Harmony 钩子**（`ApplyShot` 受击唤醒、`OnDead` 死亡还原）+ 亲和性/战利品生成守卫；`VisualPass` / `PropUpdate` 及全部物理/AI/渲染/引擎热路径均由零桥接 Rust 原生接管。

---

## `v2.6.1` 更新亮点（对比 `v2.2.0`）

### 1. 引擎底层与架构加固（`v2.5` → `v2.6.1`）
- **ASLR 免疫双区分离中继（`v2.6.1`）**：彻底解决 Windows 11 + BepInEx 6 `.NET 10` 进程虚拟内存扩张（>100 GB）导致 `GameAssembly.dll` 周围无空闲页、`GA_SLAB` 分配失败的问题，实测在 `largest free block = 0 KB` 环境下稳稳点亮 **`39/39 hooks verified`**。
- **JobQueue 双层自旋实证拆测与默认关闭（V26-P0-1）**：将 Unity `JobQueue::Steal`（`0x0A -> 0x7F`）拆为独立 bit 38，WPR + F8 v3 实测证实原 `60 us` 自旋与 `0x7F` 补丁白烧 **~1.77 核**且无可见帧数收益；`v2.6.1` 默认改为 **`V25JobQueueSpinUs = 0` + `V26JobQueueStealSpinPatch = false`**（`0 us` 时直接卸载补丁零开销，主线程 `ReadyDelay P99 = 0.02 ms`，大幅降低笔记本发热与功耗）。
- **交火/全程敌对重算优化（`v2.6.1`）**：为 `ApplyShot` 命中标脏增加 100 ms 连射防抖（首枪仍 0 帧刷新，连射不再击穿全图缓存），并将稳态兜底间隔从 250 ms（4 Hz）调至 **1000 ms（1 Hz）**，大幅削减 `BotGroupHostility` 在主线程的 `1.8%~2.3%` 常驻开销。
- **户外图与中远距动画减负（`v2.5.1` + `v2.6.1`）**：
  - `V25M4U1ThrottleT2Parallel`：远距可见 T2 AI 躯干动画纳入 Rust M4-U1 8 核并行步长；
  - `V25P302ThrottleT3ArmsAnim` + `V26ThrottleT1ArmsAnim`：将 AI 永远不会向玩家渲染的第一人称 `ArmsAnimator` 纳入 M4-U1 并行过滤（T1 步长 2、T2/T3 步长 4，第三人称可见躯干动画 T0/T1 保持 100% 满帧丝滑，近距/开镜/受击 0 帧唤醒）；
  - `V25LodSmartCombatCull`：修复远距屏外/墙后 AI 互殴时误升 T0/T1 导致的户外图 LOD 坍塌；
  - **bit 37 原生 `VisualPass` / `PropUpdate`**：彻底迁移至零桥接 Rust，消除最后两个每帧 Harmony 钩子。
- **渲染、灯光、开镜与声学（`v2.5`）**：
  - **bit 33 `MetaXRAcousticGeometry.LateUpdate` 4 Hz 静态建筑节流**：消除街区等大地图上千栋静态墙体每帧空查 `transform.hasChanged`；
  - **bit 34 `SceneIk` 原生原地写回（P4-01b）**：可见角色 ≤48 时跳过每帧多次 `TransformAccessArray` 重建与微任务 Job 往返；
  - **bit 35 `LightManager::CullLights` 加速**：内联过滤 + 两级软件预取 + 同帧活跃灯紧凑缓存供 PiP 副相机秒扫；
  - **bit 36 PiP 高倍镜 `OpticCamera` LOD 20 Hz 缓存**：变倍或移动 ≥0.5 m 时 0 帧刷新，跳过 70%~75% 副相机重复全图 LODGroup 计算；
  - **可选画质取舍开关（默认全 `Vanilla` 零画质改动）**：`V25OpticShadowMode`、`V25GlobalShadowMode`、`V25ShadowCascadeMode`、`V25LootShadowMode`（`P3-08` 地面小件关阴影，排除尸体）。

### 2. 测量与诊断工具链（`v2.6`）
- **F8 报告 v3 + `profiler_history_v3.csv`**：`HookTier=Off` 自动省略全零表，移除误导性硬编码基线改用按地图 `MapBaselineNoAiMs`，支持 600 帧（~10 s）窗口，新增 `PluginVersion, ConfigHash, SpinUs, StealSpinPatch, IsoMode, VisibleAI, OpticActive, PlayerPos, PlayerYaw, P99Ms, SpinTotalUs` 等全量 A/B 列。
- **开箱即用 WPR 性能抓包与分析器**：根目录提供 [WPR_Tool.bat](WPR_Tool.bat)（自动管理员提权 + 声音提示 + [tools/eft_cpu.wprp](tools/eft_cpu.wprp) 根治内置 WPR 23 秒 `.NET Rundown` 断栈尾巴 + [tools/EtlAnalyzer/](tools/EtlAnalyzer/) 自动输出 AI 友好 Markdown 报告），Native Release 开启 `debug = "line-tables-only"` + 自动随插件部署 `SPTMultiCoreAI_Native.pdb`。

---

## 历史实测基准（立交桥 `Shopping_Mall_Scripts` 30 AI 同机位四档热切）

> i7-11800H 8C/16T + RTX 3060 Laptop，**30 全活跃 AI**，`HookTier=Off`，32 秒内连续 `Insert` 热切四档：
> **`Off` 原版 `48.3 FPS (20.69 ms, 1% Low 41.6)` → `M1c` `65.7 FPS (15.22 ms)` → `M4_v1` `73.7 FPS (13.58 ms)` → `V2_Full` `86.2 FPS (11.60 ms, 1% Low 68.7)`**
> — 较原版提升 **`+78.4%`**，1% Low 提升 **`+65.1%`**，单帧耗时降低 **`-9.09 ms (-43.9%)`**；`v2.2.0` 长局达 **`96.0 FPS` / `1% Low 79.6`**。`v2.6.1` 在海关等重户外图上进一步释放主线程并消除 1.77 核空转，GPU 利用率显著回升。

---

## 安装方式（社区发布包）

1. 下载最新 Release 压缩包 `SPT-MultiCore-AI-v2.6.1-SPT5.0.0-EFT1.3.5.1.48982.zip`；
2. 将压缩包内的 `BepInEx` 文件夹直接解压覆盖到 **EscapeFromTarkov.exe 所在的游戏根目录**；
3. 确认存在以下文件：
   - `BepInEx\plugins\SPTMultiCoreAI\SPTMultiCoreAI.dll`
   - `BepInEx\plugins\SPTMultiCoreAI\SPTMultiCoreAI_Native.dll`
   - （可选调试符号：`SPTMultiCoreAI.pdb`、`SPTMultiCoreAI_Native.pdb`）
4. 启动游戏即可生效，默认即开启 `V2_Full` 全量零画质损失优化。

> **从旧版本升级注意**：若此前使用过 `v2.5.x`，建议在游戏内按 `F12`（或编辑 `BepInEx\config\com.spt.multicoreai.cfg`）确认 `V25JobQueueSpinUs = 0`、`V26JobQueueStealSpinPatch = false`、`M4G1cHostilityIntervalMs = 1000`，以享受到 `v2.6.1` 的零空转省电与交火减负优化。

---

## 局内热键（`BepInEx\config\com.spt.multicoreai.cfg`）

| 快捷键 | 功能 |
| :--- | :--- |
| `Insert` | 在 `Off` → `M1c_FullM1` → `M4_v1` → `V2_Full` → `Off` 之间无损实时热切 |
| `F6` | 循环切换 HUD 显示模式（默认 `Hidden` 零 IMGUI 开销；可切 `Compact` / `Detailed`） |
| `F7` | 全局暂停 / 恢复插件 |
| `F8` | 导出当前窗口性能报告 v3（Markdown + `profiler_history_v3.csv`）至 `SPT-MultiCore-AI\logs\` |
| `RightAlt + F8` | 局内切换 F8 采样窗口：`120 帧 <-> 600 帧`（约 10 s 固定点位基准） |
| `RightAlt + F5 / F6` | 局内独立热切两层自旋：`V25JobQueueSpinUs`（`0/10/20/30/60`）与 `StealSpin`（`0x0A/0x7F`） |
| `RightAlt + F7` | 局内热切核调度策略：`AllCores <-> CoreIsolated` |
| `RightAlt + F9 / F11` | 局内单开关 A/B：`T2Parallel` / `bit 37 NativeVP` |
| `RightAlt + F10` | 局内循环切换 `JobWorkerCount`（`7 -> 6 -> 8 -> 11 -> 15`） |
| `F12` | BepInEx ConfigurationManager，可单独调节任意开关与可选阴影/小件取舍项 |

---

## 从源码构建

> 需本机已安装 `.NET 10 SDK` 与 `Rust (x86_64-pc-windows-msvc)`；部署前请确保 `EscapeFromTarkov.exe` 已退出。

```powershell
# 1. 运行 Rust 单元测试并编译零依赖原生 DLL + 符号 PDB
cargo test --manifest-path native\spt_multicore_native\Cargo.toml
cargo build --manifest-path native\spt_multicore_native\Cargo.toml --release

# 2. 编译 C# 插件并自动部署至 BepInEx\plugins\SPTMultiCoreAI\
dotnet build SPT-MultiCore-AI.sln -c Release -p:DeployToGame=true
```

---

## 工程文档索引

- `docs/00` ~ `docs/12` — M0 ~ M4 全历程逆向调研、WPR #1~#4 火焰图剖析与实机验收报告
- `docs/v2_audit/00` ~ `04` — V2 全量代码审查与 Rust 零副作用接管靶点分析报告
- `docs/13_V25_Development_Plan.md` / `docs/14_V26_Development_Plan.md` / `docs/15_V26_Benchmark_Protocol.md` — V2.5 / V2.6 实证演进计划与固定点位基准规程
