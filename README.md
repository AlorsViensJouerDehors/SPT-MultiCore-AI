# SPT-MultiCore-AI

面向 **Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP）+ SPT `5.0.0`** 的纯运行时 BepInEx 6 IL2CPP 多核与帧率优化插件（`.NET 10` 单 DLL，零游戏核心文件修改、16 GB 内存友好、不粗暴冻结 AI 大脑）。

---

## 核心实测成果与里程碑状态（Interchange 27–30 全活跃 AI）

| 里程碑 | 状态 | 立交桥 27–30 AI 实测表现（`Detailed` 剖析模式） | 核心结论与工程决策 |
| :--- | :---: | :--- | :--- |
| **M0 基线与双探针** | ✅ `v0.1.0-m0` | 原版 `40.7 ~ 41.4 FPS`（`24.13 ~ 24.60 ms`, 1% Low `28.3~34.3`） | 建立闭环分层 Profiler 账本；证实 90.2% AI 开销位于肉体与原生 C++ 黑盒；`Probe-A` 批处理射线实测 **`9.97x` 加速**（100% 精度） |
| **M1 双视锥并行 LOD + 动画瘦身** | ✅ `v0.2.0-m1` *(当前生产主力)* | **`73.8 ~ 83.4 FPS`**（`11.99 ~ 13.56 ms`, 1% Low **`69.0`**；商场同点位相对原版 `62.7 → 83.4 FPS`） | **核心硬通货**：100% 满血原版 AI 大脑（零呆滞、兼容 SAIN）+ 无损 16 核解锁 + 无损双视锥骨骼/动画/`VisualPass` LOD，稳定回收 **`-4.0 ~ -10.6 ms`** |
| **M2 大脑错峰 + 异步视觉射线** | 🗄️ `v0.3.0-m2` *(已复盘弃用，默认 OFF)* | 峰值 `89.6 FPS`，但实测 `UpdateManual` 跳帧导致 `45m+` AI 1/4 速慢动作呆滞；严控探头后 M2c 命中率仅 `3.4%` | **证伪归档**：默认永久关闭（`M2a/M2b/M2c = false`），放弃任何损伤 AI 智商的大脑降频；移除半成品 `MyAILimit` |
| **M3-Scene 散落物/容器/灯光/相机层裁剪** | 🗄️ `docs/08` *(已实测证伪并回退)* | 商场同点位：`M1c = 83.4 FPS (11.99 ms)` vs `M3a = 82.9 FPS (12.06 ms)` vs `M3b = 82.4 FPS (12.14 ms)` | **净收益 `0.00 ms`**：已查明 `RS.RenderStack` 主线程仅 `0.56 ms`，364 醒着刚体实为活体 AI 骨骼 `Kinematic` 刚体；已彻底回退代码至纯净 **`M1c_FullM1`** |
| **新 M3：WPR 原生 CPU 火焰图 + Rust 外科手术层** | 🚧 下一步启动 | 当前 `M1c` 下已知全部 C# 脚本仅 `3.55 ms`，余下 **`~8.45 ms`** 单核黑盒导致 `CPU 27% / GPU 43%` | 用 Windows **WPR 录制 8–12 秒立交桥原生 CPU 火焰图**，直接照出 `UnityPlayer.dll` / `GameAssembly.dll` 排名前 15 的原生热点；仅对实测高占比高频原生热循环引入 **轻量级 Rust 原生 DLL（Inline Hook）** 精准切除 |

---

## 快速构建与部署

```powershell
dotnet build d:\TKF\Client.1.3.5.1.48982\SPT-MultiCore-AI\SPT-MultiCore-AI.sln -c Release
```

构建成功后将自动部署 `SPTMultiCoreAI.dll` 与 `.pdb` 至 `BepInEx\plugins\SPTMultiCoreAI\`。

---

## 局内热键与配置（`BepInEx\config\com.spt.multicoreai.cfg`）

- **`Insert`**：默认状态下干净切换 **`Off` ↔ `M1c_FullM1`**（切回 `Off` 即时无损还原原版状态并重置 120 帧窗口）。
- **`F6`**：循环切换 HUD 显示模式（`Hidden` / `Compact` / `Detailed`）。
- **`F7`**：全局暂停/恢复插件与统计。
- **`F8`**：立即导出最近一个完整的 **120 帧**闭环 Markdown 报告与 CSV 至 `SPT-MultiCore-AI\logs\`（HUD 显示 `[120f READY]` 即可随时按）。
- **`RightAlt + F6 / F7 / F8 / F9`**：手动重跑 `EngineAudit` + `WorldAudit` / `Probe-A` / `Probe-B1` / `Probe-B2`。
- **`HookTier`**（需重启生效）：生产与 WPR 火焰图录制一律保持默认 **`Off`**（零 Profiler Harmony 钩子开销，HUD 仍实时显示精确 FPS 与 1% Low）。

---

## 工程文档索引

- [00_Tarkov_AI_Bottleneck_Investigation.md](docs/00_Tarkov_AI_Bottleneck_Investigation.md) — 初始瓶颈摸底调研
- [01_MultiCore_Roadmap_M0_to_M3.md](docs/01_MultiCore_Roadmap_M0_to_M3.md) — 原始 M0–M3 多核路线图
- [02_M0_Empirical_Findings.md](docs/02_M0_Empirical_Findings.md) — M0 实机实证账本与双探针结论
- [03_M1_Pre_Reverse_Engineering.md](docs/03_M1_Pre_Reverse_Engineering.md) — M1-Pre `GameAssembly.dll` 原生反汇编报告
- [04_M1_Empirical_Report.md](docs/04_M1_Empirical_Report.md) — M1 实机复盘（`41.4 → 73.8 FPS`）与路线校准
- [05_M2_Pre_Reverse_Engineering.md](docs/05_M2_Pre_Reverse_Engineering.md) — M2-Pre 原生反汇编与 `ICF = 1` 核验报告
- [06_M2_Empirical_Report.md](docs/06_M2_Empirical_Report.md) — M2 实机复盘（`41.4 → 89.6 FPS`）
- [07_M3_Pre_World_And_Loot_Audit.md](docs/07_M3_Pre_World_And_Loot_Audit.md) — M3-Pre 立交桥 0-AI / 散落物资体检与 AI 呆滞复盘
- [08_M3_World_And_Loot_Postmortem.md](docs/08_M3_World_And_Loot_Postmortem.md) — M3-Scene 实测复盘（证伪零收益、破案刚体/RenderStack）与**新 M3（WPR 火焰图 + Rust 外科手术层）**执行计划
