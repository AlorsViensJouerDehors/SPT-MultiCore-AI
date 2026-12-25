# SPT-MultiCore-AI

面向 **Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP）+ SPT `5.0.0`** 的单进程多核 AI 性能优化插件（BepInEx 6 / `.NET 10`）。

> **核心定位**：不修改任何游戏源文件、不粗暴冻结 AI 生态、16 GB 内存友好，通过 **肉体层双视锥多线程 LOD + 原生裁剪（M1）**、**Unity Job System 异步批量物理射线（M2）** 与 **`.NET 10` 快照多核算力 + 原生异步寻路（M3）**，将 29 AI 场景的主线程开销从 `~16.6 ms` 压缩至 `4 ~ 6 ms`。

## 文档索引

- **前置实测报告**：[docs/00_Tarkov_AI_Bottleneck_Investigation.md](docs/00_Tarkov_AI_Bottleneck_Investigation.md)
- **开发目标与实施路线图（M0–M3）**：[docs/01_MultiCore_Roadmap_M0_to_M3.md](docs/01_MultiCore_Roadmap_M0_to_M3.md)
- **M0 实机实证与 M1 重校准报告**：[docs/02_M0_Empirical_Findings.md](docs/02_M0_Empirical_Findings.md)
- **四路技术调研原始报告**：
  - 路线 A（Unity Job 异步批量射线）：[docs/research/route_a_raycast_batch.md](docs/research/route_a_raycast_batch.md)
  - 路线 B（DOD 快照 + 多核算力 & 寻路）：[docs/research/route_b_dod_and_navworld.md](docs/research/route_b_dod_and_navworld.md)
  - 路线 C（Unity 6 并行 + `EFT.Player` 肉体层瘦身）：[docs/research/route_c_body_lod_and_threading.md](docs/research/route_c_body_lod_and_threading.md)
  - 路线 D（双进程核拆分 / Headless 评估）：[docs/research/route_d_headless_process_split.md](docs/research/route_d_headless_process_split.md)

## 当前状态

- [x] 前置瓶颈定位（A/B/C 实测拆账：大脑 `7.4ms` + 肉体 `9.2ms`）
- [x] 四条技术路线程序集与引擎级实证调研
- [x] M0–M3 实施路线图定稿与工程仓库初始化
- [x] **M0**：闭环 Profiler + 引擎多核体检 + 双 API 冒烟探针（`v0.1.0-m0`，实测定位 90% 开销在肉体托管 `4.88ms` + 原生 C++ 黑盒 `10.63ms`，Probe-A 获 `9.97x` 加速 & `100%` 精度）
- [ ] **M1**：肉体层双视锥并行 LOD + 原生 C++ 动画/剔除瘦身（主战场）
- [ ] **M2**：原生 `RaycastCommand.ScheduleBatch` 异步物理射线管线
- [ ] **M3**：`.NET 10` 快照并行算力 + 原生 `NavWorld` 异步寻路
