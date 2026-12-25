# SPT-MultiCore-AI

面向 **Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP）+ SPT `5.0.0`** 的纯运行时 BepInEx 6 IL2CPP 多核与帧率优化插件（`.NET 10` 单 DLL，零游戏核心文件修改、16 GB 内存友好、不粗暴冻结 AI 大脑）。

---

## 核心实测成果（Interchange 29–30 全活跃 AI，`MyAILimit = OFF`）

| 里程碑 | 状态 | 立交桥 30 AI 实测表现（`Detailed` Profiler 钩子全开） | 核心收益 |
| :--- | :---: | :--- | :--- |
| **M0 基线与双探针** | ✅ `v0.1.0-m0` | `40.7 ~ 41.4 FPS`（`24.13 ~ 24.60 ms`, 1% Low `28.3~34.3`） | 建立闭环分层 Profiler 账本；证实 90.2% AI 开销位于肉体与原生 C++ 黑盒；`Probe-A` 批处理射线实测 **`9.97x` 加速**（100% 精度） |
| **M1 双视锥并行 LOD + 动画瘦身** | ✅ `v0.2.0-m1` | **`73.8 FPS`**（稳态 `78.7~83.2 FPS`, 1% Low `53.1~65.3`, `13.56 ms`） | 净回收 `-10.57 ms`（`+78.3%` FPS）；原生黑盒 `9.21 → 2.88 ms`；`Player.LateUpdate` `3.93 → 0.65 ms` |
| **M2 同相大脑/位移错峰 + 异步视觉射线** | ✅ `v0.3.0-m2`（实验归档） | 峰值 `89.6 FPS`（`11.17 ms`），但 M3-Pre 实战复盘证实 `UpdateManual` 跳帧导致 `45m+` AI 1/4 速慢动作呆滞 | **已完成复盘纠偏**：默认关闭中近距大脑/躯体跳帧与低命中率 M2c，默认回退至零呆滞的 **`M1c_FullM1`**（100% 满帧大脑 + 无损 `-10.6 ms` 骨骼/动画 LOD），并移除 `MyAILimit` |
| **M3 0-AI 场景基础与散落物资优化** | 🚧 M3-Pre 已归档 | 0-AI 室外 `122~151 FPS`，但商场室内即使 0 活跃 AI 也跌至 `80 FPS (12 ms)`；目标通过 M3a/M3b 回收 `2.0 ~ 4.0 ms` | 已完成立交桥全量体检（`docs/07`），锁死四大场景屎山：相机 `1000m` 全层不剔除、`641/641` 未剔除散落物资、`5.3万~9万` 阴影投射体 + `1,468` 灯光 + `744` 体积光、`364` 未休眠刚体 |
| **M4 原生 C++/Rust 外科手术层（按需）** | 🗓️ 远期拓展 | 仅在原生 CPU 火焰图捕获每帧数千～上万次调用的超热原生函数时启用 | 通过 WPR/PerfView 或 VTune 动态采样精确定位 `GameAssembly.dll` / 引擎热点，按需挂载轻量级 Rust 原生 DLL（Inline Hook，零托管过桥开销）精准切除超热屎山 |

---

## 快速构建与部署

```powershell
dotnet build d:\TKF\Client.1.3.5.1.48982\SPT-MultiCore-AI\SPT-MultiCore-AI.sln -c Release
```

构建成功后将自动部署 `SPTMultiCoreAI.dll` 与 `.pdb` 至 `BepInEx\plugins\SPTMultiCoreAI\`。

---

## 局内热键与配置（`BepInEx\config\com.spt.multicoreai.cfg`）

- **`Insert`**：局内实时步进单变量阶段（`Off` → `M1c_FullM1` → `M2a_BrainThrottle` → `M2b_SimBodyThrottle` → `M2c_FullM2`），切回 `Off` 即时无损还原原版状态，并自动重置 120 帧采样窗口。
- **`F6`**：循环切换 HUD 显示模式（`Hidden` / `Compact` / `Detailed`）。
- **`F7`**：全局暂停/恢复插件与统计。
- **`F8`**：立即导出最近一个完整的 **120 帧**闭环 Markdown 报告与 CSV 至 `SPT-MultiCore-AI\logs\`（HUD 显示 `[120f READY]` 即可随时按）。
- **`RightAlt + F6 / F7 / F8 / F9`**：手动重跑 `EngineAudit` / `Probe-A` / `Probe-B1` / `Probe-B2`。
- **`HookTier`**（需重启生效）：日常游玩建议保持默认 **`Off`**（零 Profiler Harmony 钩子开销，HUD 仍实时显示精确 FPS 与 1% Low）；做细项拆账时可切回 `Detailed`。

---

## 工程文档索引

- [00_Tarkov_AI_Bottleneck_Investigation.md](docs/00_Tarkov_AI_Bottleneck_Investigation.md) — 初始瓶颈摸底调研
- [01_MultiCore_Roadmap_M0_to_M3.md](docs/01_MultiCore_Roadmap_M0_to_M3.md) — 原始 M0–M3 多核路线图
- [02_M0_Empirical_Findings.md](docs/02_M0_Empirical_Findings.md) — M0 实机实证账本与双探针结论
- [03_M1_Pre_Reverse_Engineering.md](docs/03_M1_Pre_Reverse_Engineering.md) — M1-Pre `GameAssembly.dll` 原生反汇编报告
- [04_M1_Empirical_Report.md](docs/04_M1_Empirical_Report.md) — M1 实机复盘（`41.4 → 73.8 FPS`）与重校准 M2 / M3 路线图
- [05_M2_Pre_Reverse_Engineering.md](docs/05_M2_Pre_Reverse_Engineering.md) — M2-Pre 原生反汇编与 `ICF = 1` 核验报告
- [06_M2_Empirical_Report.md](docs/06_M2_Empirical_Report.md) — M2 实机复盘（`41.4 → 89.6 FPS` / 1% Low `76.6 FPS`）与 M2.1 迭代实录
- [07_M3_Pre_World_And_Loot_Audit.md](docs/07_M3_Pre_World_And_Loot_Audit.md) — M3-Pre 立交桥 0-AI / 散落物资全量体检、AI 呆滞复盘与 M3a/M3b/M4 蓝图
