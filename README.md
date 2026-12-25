# SPT-MultiCore-AI

面向 **Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP）+ SPT `5.0.0`** 的纯运行时 BepInEx 6 IL2CPP 多核与帧率优化插件（`.NET 10`，零游戏核心文件修改、16 GB 内存友好、100% 满血 AI 大脑不降智）。

---

## 核心实测成果与里程碑状态（Interchange 27–30 全活跃 AI）

| 里程碑 | 状态 | 立交桥 27–30 AI 实测表现 | 核心结论与工程决策 |
| :--- | :---: | :--- | :--- |
| **M0 基线与双探针** | ✅ `v0.1.0-m0` | 原版 `40.7 ~ 41.4 FPS`（`24.13 ~ 24.60 ms`, 1% Low `28.3~34.3`） | 建立闭环分层 Profiler 账本；证实 90.2% AI 开销位于肉体与原生 C++ 黑盒；`Probe-A` 批处理射线实测 **`9.97x` 加速**（100% 精度） |
| **M1 双视锥并行 LOD + 动画瘦身** | ✅ `v0.2.0-m1` | 商场同点位 `62.7 → 83.4 FPS`（`-3.96 ms`，1% Low `69.0`）；全图高负载 `41.4 → 73.8 FPS`（`-10.57 ms`） | **核心基座**：100% 满血原版 AI 大脑（零呆滞、兼容 SAIN）+ 无损 16 核解锁 + 无损双视锥骨骼/动画/`VisualPass` LOD |
| **M2 大脑错峰 + 异步视觉射线** | 🗄️ `v0.3.0-m2` *(已证伪弃用，默认 OFF)* | `UpdateManual` 跳帧仅省 `~0.6 ms` 却导致 `45m+` AI 1/4 速呆滞；严控探头后 M2c 命中率仅 `3.4%` | 永久默认关闭（`M2a/M2b/M2c = false`）；删除半成品 `MyAILimit` |
| **M3-Scene 散落物/容器/灯光裁剪** | 🗄️ `docs/08` *(已证伪回退)* | `M1c 11.99 ms` vs `M3a 12.06 ms` vs `M3b 12.14 ms`（**净收益 `0.00 ms`**） | 破案 `RenderStack` 仅 `0.56 ms`、醒着刚体实为活体 AI 骨骼刚体；彻底删除并回退 |
| **M3 WPR 火焰图 + BSG 屎山外科手术** | ✅ **`v0.4.1-m3` *(当前生产主力)*** | 同点位（4.6 GHz, 29 AI, `Prof:Off`）：原版 `63.7 FPS (15.70 ms)` → `M1c` `83.1 FPS (12.03 ms)` → **`M3_FullM3` `88.6 ~ 93.4 FPS (10.71 ~ 11.29 ms)`**，同区 28 AI 达 **`95.9 ~ 99.3 FPS (10.07 ms, 1% Low 83.6)`**，**0 报错** | **WPR 实锤五大手术**：`M3b` 锁 `W=8` 消除每秒 1.54 万次内核唤醒风暴；`M3c` 修复 4x `get_bounds()` + 数学严格超集物理邻居缓存（`Ext 74% / CC 61%`）；`M3d` `CanStandAt` 高度单调缓存（`93%`）；`M3e` `BotGroupHostility` 4Hz 错峰 + 0 帧事件标脏（`96%`）；`M3f` 远距叠枪射线守卫（`100%`）；相比 `M1c` 再省 **`-0.74 ~ -1.32 ms`**，累计较原版提速 **`+39% ~ +46%`** |
| **M4：WPR #2 复查 + Rust 原生 Inline Hook DLL** | 🚧 下一阶段 | 当前距离 0-AI 空图底噪（`7.4 ms`）仅余 **`2.7 ~ 3.9 ms`** AI 余量 | 对 `v0.4.1` 录第二份 10s WPR 火焰图，搭建 `native/spt_multicore_native`（Rust `cdylib` + `minhook`/`retour-rs`），定向用零过桥 Rust 机器码替换高频 `GameAssembly.dll` 或 `UnityPlayer.dll` 原生热循环 |

---

## 快速构建与部署

```powershell
dotnet build d:\TKF\Client.1.3.5.1.48982\SPT-MultiCore-AI\SPT-MultiCore-AI.sln -c Release -p:DeployToGame=true
```

构建成功后将自动部署 `SPTMultiCoreAI.dll` 至 `BepInEx\plugins\SPTMultiCoreAI\`（注意：请确保 `EscapeFromTarkov.exe` 已退出再部署）。

---

## 局内热键与配置（`BepInEx\config\com.spt.multicoreai.cfg`）

- **`Insert`**：默认状态下在 **`Off` → `M1c_FullM1` → `M3_FullM3` → `Off`** 之间无损循环切换（切回 `Off` 即时还原原版状态并重置 120 帧窗口）。
- **`RightAlt + F10`**：局内实时循环切换 `M3b JobWorkerCount`（`7 -> 6 -> 8 -> 11 -> 15`）并重置窗口。
- **`F6`**：循环切换 HUD 显示模式（`Hidden` / `Compact` / `Detailed`）。
- **`F7`**：全局暂停/恢复插件与统计。
- **`F8`**：立即导出最近一个完整的 **120 帧**闭环 Markdown 报告与 CSV 至 `SPT-MultiCore-AI\logs\`（HUD 显示 `[120f READY]` 即可随时按）。
- **`RightAlt + F6 / F7 / F8 / F9`**：手动重跑 `EngineAudit` + `WorldAudit` / `Probe-A` / `Probe-B1` / `Probe-B2`。
- **`HookTier`**（需重启生效）：日常游玩与 WPR 录制一律保持默认 **`Off`**（零 Profiler Harmony 钩子开销）。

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
- [08_M3_World_And_Loot_Postmortem.md](docs/08_M3_World_And_Loot_Postmortem.md) — M3-Scene 实测复盘（证伪零收益）与 WPR 转型
- [09_M3_WPR_Flamegraph_Analysis.md](docs/09_M3_WPR_Flamegraph_Analysis.md) — M3 WPR 697 MB 原生火焰图全量符号解析与五大屎山实锤
- [10_M3_Empirical_Report.md](docs/10_M3_Empirical_Report.md) — M3 实机闭环验收报告（`v0.4.1-m3`，`63.7 → 88.6~99.3 FPS`，0 报错）与 M4 Rust 原生钩子规划
