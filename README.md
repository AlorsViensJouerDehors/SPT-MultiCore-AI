# SPT-MultiCore-AI (`v1.0.0`)

面向 **Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP）+ SPT `5.0.0`** 的纯运行时 BepInEx 6 IL2CPP (`.NET 10`) + **零依赖 Rust 原生伴生 DLL (`SPTMultiCoreAI_Native.dll`)** 多核与单线程帧时间优化插件。

- **零游戏核心文件修改**（全部运行时挂钩与原子补丁均可无损热切回原版）
- **100% 满血高灵动 AI 大脑**（中近距 `<= 45m` AI 全频响应、零大脑降频、兼容 SAIN）
- **16 GB 内存友好**（零堆分配热路径、无后台大缓存）

---

## 全周期实测成果总账（Interchange 商场内部 27–30 全活跃 AI）

> 最终同机位闭环验证（i7-11800H 4.6 GHz + RTX 3060 Laptop, `27 AI`, `HookTier=Off`, 连续 `Insert` 往返热切）：
> **`Off` 原版 `56.5 FPS (17.69 ms, 1% Low 47.9)` → `M1c` `79.1 FPS (12.63 ms)` → `M3` `86.0 FPS (11.62 ms)` → `M4` `96.2 FPS (10.40 ms, 1% Low 83.9)`**
> — **较原版暴涨 `+39.7 FPS (+70.3%)`，1% Low 暴涨 `+36.0 FPS (+75.2%)`，帧时间暴砍 `-7.29 ms (-41.2%)`！**

| 里程碑 | 版本 / 状态 | 立交桥 27–30 AI 核心实测证据 | 核心技术与工程裁决 |
| :--- | :---: | :--- | :--- |
| **M0 基线与双探针** | ✅ `v0.1.0-m0` | 建立闭环分层 Profiler 账本；`Probe-A` 批处理射线实测 **`9.97x`** 加速 | 证实 90%+ AI 开销位于肉体与原生 C++ 黑盒，奠定数据驱动优化基座 |
| **M1 16 核解锁 + 双视锥躯体 LOD** | ✅ `v0.2.0-m1` | 同机位 `56.5 → 79.1 FPS`（`-5.06 ms`）；早期全图 `41.4 → 73.8 FPS` | 拦截 BSG 锁核、解锁全 16 逻辑核；无损双视锥（主相机+画中画瞄具）骨骼/剔除/`VisualPass` LOD |
| **M2 大脑错峰 + 异步视觉射线** | 🗄️ `v0.3.0-m2` *(已证伪退役)* | `UpdateManual` 跳帧仅省 `~0.6 ms` 却导致远距 AI 呆滞；严控探头后 M2c 命中率仅 `3.4%` | 永久默认关闭（`M2a/b/c = false`）；`M4-G2` 彻底跳过挂载其 6 个闲置 Harmony 桥接；删除半成品 `MyAILimit` |
| **M3-Scene 散落物/容器/灯光裁剪** | 🗄️ `docs/08` *(已证伪回退)* | 商场同机位净收益 **`0.00 ms`**（散落物阴影占比仅 0.5%） | 彻底回退，转向 WPR 内核采样火焰图精准打击 |
| **M3 WPR #1 + BSG 五大外科手术** | ✅ `v0.4.1-m3` | 同机位 `79.1 → 86.0 FPS`（`-1.01 ms`）；JobWorker 唤醒风暴 `-40%` | `M3b` 锁 `JobWorkerCount=8`；`M3c` 4合1 `get_bounds()` + 数学严格超集物理邻居缓存；`M3d` `CanStandAt` 缓存；`M3e` 敌对错峰；`M3f` 远距叠枪射线守卫 |
| **M4 Rust 原生引擎直击 (`UnityPlayer.dll` + `GameAssembly.dll`)** | ✅ **`v1.0.0` *(终局正式版)*** | 同机位再跳 **`86.0 → 96.2 FPS` (`-1.22 ms`, 1% Low `70.6 → 83.9`)**；WPR #3/#4 实锤 `StepThrottledAnimators` `8.2%→0%`、灯光链表 `1.5%→0%`、`JobQueue::Steal` Worker `-49%`、`GroundCollisionRaycast` `3.1%→0.9% (-71%)` | 自研零依赖 Rust `cdylib` (`SPTMultiCoreAI_Native.dll`)：`M4-U1` Mecanim 8 核并行批次原生节流、`M4-U2` `JobQueue::Steal` x86-64 TSO 冗余 `lock or` 原子热补丁、`M4-U3` `LightManager` `O(1)` 运行时自校验替换、`M4-U4` `LODGroupManager` AVX2 8 路向量化（免开方全剔除快路径）、`M4-G1a/b/c` 零桥接 `GameAssembly.dll` 热钩子 |

---

## 快速构建与部署

> 需本机已安装 `.NET 10 SDK` 与 `Rust (x86_64-pc-windows-msvc)`；部署前请确保 `EscapeFromTarkov.exe` 已退出。

```powershell
# 1. 编译零依赖 Rust 原生伴生 DLL (SPTMultiCoreAI_Native.dll)
cargo build --manifest-path d:\TKF\Client.1.3.5.1.48982\SPT-MultiCore-AI\native\spt_multicore_native\Cargo.toml --release

# 2. 编译 C# 插件并自动同步部署双 DLL 至 BepInEx\plugins\SPTMultiCoreAI\
dotnet build d:\TKF\Client.1.3.5.1.48982\SPT-MultiCore-AI\SPT-MultiCore-AI.sln -c Release -p:DeployToGame=true
```

---

## 局内热键与推荐配置（`BepInEx\config\com.spt.multicoreai.cfg`）

- **`Insert`**：在 **`Off` → `M1c_FullM1` → `M3_FullM3` → `M4_FullM4` → `Off`** 之间无损实时热切（切回 `Off` 立即完整还原所有原生字节补丁与动画状态）。
- **`F6`**：循环切换 HUD 显示模式（`Hidden` / `Compact` / `Detailed`）——**日常游玩推荐切到 `Hidden`，可再省 `~1%` IMGUI 渲染开销**。
- **`F7`**：全局暂停/恢复插件。
- **`F8`**：立即导出最近一个完整的 **120 帧**闭环 Markdown 报告与 CSV 至 `SPT-MultiCore-AI\logs\`。
- **`RightAlt + F10`**：局内实时循环测试 `M3b JobWorkerCount`（`7 -> 6 -> 8 -> 11 -> 15`，8C/16T 默认甜点为 `8`）。
- **`RightAlt + F6 / F7 / F8 / F9`**：手动重跑 `EngineAudit` + `WorldAudit` / `Probe-A` / `Probe-B1` / `Probe-B2`。
- **`HookTier`**（需重启生效）：日常游玩与基准测试一律保持默认 **`Off`**（零 Profiler Harmony 钩子开销）。

---

## 工程文档索引

- [00_Tarkov_AI_Bottleneck_Investigation.md](docs/00_Tarkov_AI_Bottleneck_Investigation.md) — 初始瓶颈摸底调研
- [01_MultiCore_Roadmap_M0_to_M3.md](docs/01_MultiCore_Roadmap_M0_to_M3.md) — 原始 M0–M3 多核路线图
- [02_M0_Empirical_Findings.md](docs/02_M0_Empirical_Findings.md) — M0 实机实证账本与双探针结论
- [03_M1_Pre_Reverse_Engineering.md](docs/03_M1_Pre_Reverse_Engineering.md) — M1-Pre `GameAssembly.dll` 原生反汇编报告
- [04_M1_Empirical_Report.md](docs/04_M1_Empirical_Report.md) — M1 实机复盘（`41.4 → 73.8 FPS`）与路线校准
- [05_M2_Pre_Reverse_Engineering.md](docs/05_M2_Pre_Reverse_Engineering.md) — M2-Pre 原生反汇编与 `ICF = 1` 核验报告
- [06_M2_Empirical_Report.md](docs/06_M2_Empirical_Report.md) — M2 实机复盘与退化分析
- [07_M3_Pre_World_And_Loot_Audit.md](docs/07_M3_Pre_World_And_Loot_Audit.md) — M3-Pre 立交桥 0-AI / 散落物资体检与 AI 呆滞复盘
- [08_M3_World_And_Loot_Postmortem.md](docs/08_M3_World_And_Loot_Postmortem.md) — M3-Scene 实测复盘（证伪零收益）与 WPR 转型
- [09_M3_WPR_Flamegraph_Analysis.md](docs/09_M3_WPR_Flamegraph_Analysis.md) — M3 WPR #1 火焰图全量符号解析与五大屎山实锤
- [10_M3_Empirical_Report.md](docs/10_M3_Empirical_Report.md) — M3 实机闭环验收报告（`v0.4.1-m3`）
- [11_M4_WPR2_And_UnityPlayer_Targets.md](docs/11_M4_WPR2_And_UnityPlayer_Targets.md) — M4 前置 WPR #2 剖析与 `UnityPlayer.dll` / `GameAssembly.dll` Rust 靶点清单
- [12_M4_Empirical_Report.md](docs/12_M4_Empirical_Report.md) — **M4 / `v1.0.0` 终局验收报告（四轮 WPR 对比、`56.5 → 96.2 FPS`、Rust 七大原生钩子与边界收口）**
