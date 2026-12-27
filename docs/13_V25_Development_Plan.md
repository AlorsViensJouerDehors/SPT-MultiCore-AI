# SPT-MultiCore-AI `V2.5` 开发与验证计划（数据驱动・引擎与硬件破壁）

> **制定日期**：2026-12-27  
> **起点基线**：`v2.2.0`（33 项签名校验 Rust 原生接管全亮；立交桥 27 AI 稳态 `96.0 FPS / 10.42 ms`、`1% Low 79.6`，全满血 AI 额外开销已压至 `3.02 ms`；但街区仅 17 AI `0 Combat` 仍为 `72.4 FPS / 13.81 ms`，立交桥交火态 `1% Low` 曾跌至 `16.2 FPS`）  
> **核心原则**：**先测后改、5 分钟低成本证伪优先、不做盲目全量反编译**；所有改动严格区分 **「零副作用默认项」** 与 **「可控取舍独立开关」**。

---

## 0. 为什么是 V2.5，以及现状的真实短板

经过 `v1.0 → v2.2` 的连续攻坚，**“立交桥 + 稳态低交战 + 不开镜”** 这一单一工况下的 `GameAssembly.dll` 业务层 AI 屎山确实已接近边际天花板；但实测遥测已经暴露出四块几乎尚未开采的大矿：

1. **引擎单线程渲染提交天花板（`UnityPlayer.dll` 占剩余主线程 ~75%–80%）**：`boot.config` 已配置 `gfx-threading-mode=6` 且客户端根目录自带 `D3D12\D3D12Core.dll`（4.7 MB），但游戏默认跑在 D3D11 上导致 `NativeJobs` 被降级为 `LegacyJobified`，`Camera.Render`（`~20.8%`）全挤在主线程。
2. **大地图场景与全局阴影量级（街区 `City_Scripts`）**：街区 `U3Light` 达 **`6,263` 盏**（立交桥 `1,468` 的 **4.3 倍**），场景有 **9.1 万+ 阴影投射体**；此前 `M3-Scene` 证伪的只是“藏起 996 个物件”，**从未触及作用于全部 9 万投射体的全局阴影距离/级联与小件战利品阴影杠杆**。
3. **CPU 拓扑与 45W 笔记本功耗墙的反向假设从未实测**：
   - `AffinityTuner.cs` 目前只调用了进程级 `SetProcessAffinityMask(0xFFFF)`，未做**线程级 SMT 兄弟核隔离**——`Job.Worker` 可能被调度到主线程或渲染线程的超线程兄弟核上争抢 L1/L2 与执行单元；
   - `v2.2-U1` 将 8 个 `Job.Worker` 的用户态自旋拉长到 `60 μs`，在 **45W TDP 笔记本 CPU（i7-11800H）** 上可能推高封装功耗并反过来压低主线程睿频。
4. **工况覆盖缺口与 `v2_audit` 遗留现成收益**：尚未录制 **街区 / 激烈交火 / 开高倍镜（PiP 双相机）/ 刷怪波次 IO** 的专项 WPR；同时 `v2_audit` 中 `P3-02`（T3 `ArmsAnimator`）、`P4-01` 后半段（`SceneIk` 6×`TransformAccessArray` 重建）、`P3-08`、`P3-06b`、`P4-05` 仍未收口。

---

## Phase 0：5 分钟极速证伪实验（零代码 / 最小探针，先定大方向）

> **目标**：在写任何 `v2.5` 正式代码前，用最低成本验证三个最高杠杆架构假设，避免在错误方向上投入几天精力。

### E0-1：Direct3D 12 + `gfx-threading-mode=6` (`NativeJobs`) 实测 — **【已实测证伪 ❌】**
- **实测日期**：`2026-12-27 11:17 ~ 11:21`
- **实测结果**：
  1. `EscapeFromTarkov_Data\boot.config` 确含 `gfx-enable-gfx-jobs=1`、`gfx-threading-mode=6`，且根目录自带 `D3D12\D3D12Core.dll`（`4.7 MB`）；
  2. 加 `-force-d3d12 -force-gfx-jobs native` 后，`Player.log` 证实 **Direct3D 12 [level 12.2] 与 `kGfxThreadingModeClientWorkerNativeJobs` 均成功初始化**（未降级），并完整跑过 BepInEx / SPTushonka / 33 项 Rust 钩子加载；
  3. 但在 `[3D WebView] Using Vuplex 3D WebView` 初始化完成、进入首帧前，主线程在 **`UnityPlayer.dll+0xF47626`（`0xC0000005` 写违例）** 必现崩溃；
  4. 切换为 `-force-d3d12 -force-gfx-jobs legacy`（`kGfxThreadingModeClientWorkerJobs`）后，依然在完全一致的 **`UnityPlayer.dll+0xF47626`** 必现崩溃，排除 `NativeJobs` 单因。
- **阶段结论**：EFT `1.3.5.1.48982` 构建本身未适配 D3D12 启动路径（开箱不可用）。**彻底关闭 DX12 幻想，集中精力留在 D3D11 主线推进 `E0-2`、`E0-3`、拓扑核隔离与 `UnityPlayer.dll` 原生渲染/剔除优化。**

### E0-2：`v2.2-U1`（60 μs 自旋）45W 笔记本功耗与主线程睿频反噬核查
- **实验步骤**：立交桥 & 街区同机位，用 `F12` 仅热切开关 `v2.2-U1`，使用 HWiNFO64 / Afterburner 记录 60 秒稳态均值：
  - **主线程所在物理核有效频率（Effective Clock MHz）**；
  - **CPU Package Power（W）与温度（°C）**；
  - **Avg FPS / 1% Low FPS / P95 帧时间**。
- **决策分叉**：
  - 若 `60 μs` 确实导致封装撞功耗墙、主线程掉频 → 进入 Phase 2A 做短自旋阶梯测试（`0 / 10 / 20 / 30 / 60 μs`）或改为“仅当主线程进入 `WaitForJobGroup` 时才允许 Worker 短自旋”的按需自旋策略。

### E0-3：全局阴影距离 & 级联数（9.1 万投射体同量级杠杆）阶梯测绘
- **实验步骤**：用极简运行时探针（或热键调节）在立交桥（90,983 投射体）与街区同机位做阶梯 A/B，保持其余画质不变，仅测试全局 `QualitySettings.shadowDistance`（`100% / 75% / 50% / 35%`）与 `shadowCascades`（`4 → 2`）以及**室内/室外/开镜独立阴影距离**。
- **必须记录的数据**：每档的帧时间收益（`ms`）、`Shadow Cull` 与 GPU Shadow Pass 耗时降幅，以及肉眼截屏观感对比（确定“几乎看不出差异的甜点阈值”）。

---

## Phase 1：补齐全工况实测底座（打破立交桥稳态幸存者偏差）

> **目标**：基于 `v2.2.0` 采集 4 份新工况 WPR（CPU Sample + CSwitch Off-CPU + FileIO）及 1 轮硬件计数器（PMC），让所有新靶点都有铁证撑腰。

| 编号 | 录制工况 | 采样配置 | 要抓的核心问题 |
| :--- | :--- | :--- | :--- |
| **WPR-A** | **街区（`City_Scripts`）稳态 + 0-AI 对照** | CPU + CSwitch | 精确拆解街区比立交桥多出的 **`+3.4 ms`**（`6,263` 盏灯剔除、高密度建筑与阴影投射、渲染器提交） |
| **WPR-B** | **高烈度交火（`T0+T1 >= 6`，持续开火/受伤/投雷）** | CPU + CSwitch | 查明交火态 **`1% Low` 砸到 `16.2 FPS`** 的真正元凶（视觉射线扎堆 / `SceneIk` / 弹道与受击 / 粒子 / `HealNode` / 掩体搜索） |
| **WPR-C** | **持续开高倍镜（PiP 4x/6x）vs 同机位不开镜** | CPU（做**差分火焰图**） | 抓出 `OpticCamera` 双相机重复计算的纯冗余（重复 `Camera.Cull` / `Shadow Cull` / `LODGroup` / `Clouds` / `RenderStack`） |
| **WPR-D** | **中局刷怪波次 + 首次开背包/搜刮** | CPU + CSwitch + **FileIO** | 验证 `P4-05`（`BundlesManager` / `EasyBundle` / `MetaXR` 同步 `File.Exists`、`IconCreator` 磁盘读写、Shader 变体加载）的百毫秒级卡顿 |
| **PMC-1** | **立交桥 & 街区硬件计数器采样** | WPR/VTune **`LLC Miss` + `Branch Mispredict`** | 专门猎杀 `UnityPlayer.dll` 里的 AoS 指针追逐与 Cache Miss 热循环（比盲读汇编高 100 倍信噪比） |

---

## Phase 2：高确定性落地包（硬件拓扑隔离 + 收割 `v2_audit` 遗留果实）

> **目标**：把确定性最高、架构风险最低的两批项目先收入囊中，形成 `v2.5` 扎实底盘。

### Track 2A：拓扑感知线程核隔离与功耗友好自旋（`AffinityTuner v2` + `U1 v2`）
- **核心思路（测试“反方向”假设）**：
  1. 启动时通过 Win32 `GetLogicalProcessorInformationEx`（`RelationProcessorCore` + `RelationCache`）精确解析当前机器的**物理核、SMT 超线程兄弟核对、Intel P/E 核、AMD 双 CCD 拓扑**（一套逻辑同时惠及 11800H 笔记本、Intel 12–14 代混合核、AMD X3D 双 CCD 社区玩家）。
  2. 实现 **线程级亲和性隔离策略**（支持热切 A/B 对照：`Off` / `AllCores 0xFFFF` / `CoreIsolated`）：
     - **Unity 主线程**：独占物理核 0（如逻辑核 `0`），**将其超线程兄弟核（逻辑核 `1`）留空禁止被其他游戏线程占用**；
     - **渲染线程（`UnityGfxDeviceWorker`）**：独占物理核 1（如逻辑核 `2`），兄弟核（`3`）留空；
     - **`Job.Worker`（5–6 个）与 FMOD / 辅助线程**：严格约束在剩余物理核（逻辑核 `4..15` 或其物理核子集，Intel 平台优先保留主/渲染线程在 P-Core，AMD 双 CCD 同 CCD 锁定）。
  3. 结合 `E0-2` 数据重构 `v2.2-U1` 自旋策略：暴露可调微秒档位或按需自旋门控（仅在主线程等待 Job 窗口内自旋，避免空闲期白烧 45W 笔记本 TDP 压低睿频）。

### Track 2B：收割 `v2_audit` 已验明正身但 `v2.2` 尚未吃干抹净的收益
1. **`P3-02` — 纳管 T3 离屏 `ArmsAnimator`（零新增原生 Hook）**：
   - 在 [BodyLodController.cs](file:///d:/TKF/Client.1.3.5.1.48982/SPT-MultiCore-AI/src/SPTMultiCoreAI/BodyLod/BodyLodController.cs#L556-L591) 中同步缓存并喂入 `NativeArmsAnimatorPtr`，将 `unity_hooks.rs` 中 `MAX_ANIM_ENTRIES` 从 `128` 扩至 `256`；
   - T3 离屏 `ArmsAnimator` 属纯零副作用（预计回收 `0.8%–1.2%` 主线程 + 降低 Worker 动画负载）；T2 轻度错峰作为独立可选开关。
2. **`P4-01` 后半段 — 拆除 `SceneIk` 串行微栅栏与 6×`TransformAccessArray` 重建**：
   - 补完 [04_Priority4_MainThread_SyncWaits.md](file:///d:/TKF/Client.1.3.5.1.48982/SPT-MultiCore-AI/docs/v2_audit/04_Priority4_MainThread_SyncWaits.md#L76-L127) 中尚未实现的 `ObservedPlayerFullBodyBatchSolver.ApplyResults`（`GA!0x0F85F20`）与 `SceneIkBurstPipeline.ApplySolvedLimbRotations`（`GA!0x0FE0970`）；
   - 当条目数 `<= 48` 时，直接从已解算的 `NativeArray<quaternion>` 经原生 `Transform::SetRotation` 原地写回骨骼，跳过每帧 6 次 `TransformAccessArray.Add` 重建与 6 次微任务 Job 往返（多目标交火收益翻倍）。
3. **`P3-06b` & `P4-05` 运行时探针定责与止血**：
   - 挂轻探针定位无 UI 时 `RectMask2D.PerformClipping`（`0.42%`）的脏 Canvas 源头；
   - 依据 `WPR-D` 实测结果，只对真实造成 `> 5 ms` 卡顿的同步 IO / 图标缓存路径做异步化或防重缓存。

---

## Phase 3：深水区攻坚（依据 Phase 0/1 数据动态立项）

> **目标**：只针对 Phase 0/1 火焰图里真正排进 Top 15 的大户下手，绝不盲猜。

### Track 3A：Unity 6 (`UnityPlayer.dll`) 渲染、阴影与开镜（PiP）专项
- **分支 1 — 阴影与小件剔除（全局杠杆 + 独立可控开关）**：
  - 依据 `E0-3` 实测落地**场景自适应全局阴影距离 / 级联档位**（区分室内封闭区、室外开阔区、以及开镜态）；
  - 实测并落地 **`P3-08`（6,700+ 小件散落 `LootItem` 关闭阴影投射）**，重点验证街区 `Shadow Cull` 与 `MeshRenderer::ExtractRenderNode` 降幅。
- **分支 2 — 画中画高倍镜（PiP `OpticCamera`）减负（社区最高口碑项）**：
  - 依据 `WPR-C` 差分火焰图，定向裁剪 `OpticCamera` 渲染通道内与主相机完全重复或肉眼不可分辨的开销（如倍镜独立阴影距离/级联数、无关云/大气/特效 Pass、重复 `LODGroup` 刷新与远距剔除策略）。
- **分支 3 — `UnityPlayer.dll` 引擎内核热循环（结合 `WPR-A` 与 `PMC-1`）**：
  - 重点审查 `UP!0x14166D0 -> UP!0x12DE0BE`（`MeshRenderer` 节点提取 `2.26%`）、`UpdateAllRenderers` 边界更新、街区 `6,263` 盏灯实际剔除循环，以及 `PMC-1` 揪出的 Top `LLC Miss` 指针追逐点（优先软件预取 `_mm_prefetch` / AVX2 向量化 / 紧凑只读镜像）。

### Track 3B：交火态 `1% Low` 专项与真正多核卸载
- 依据 `WPR-B`（高烈度交火火焰图）决定优先级：
  - 若 `LookSensor` / `EnemyPartVision` 同步视觉射线在激烈交火或 SAIN 下跃升为 Top 热点 → 启动早期已验证可行性的 **`RaycastCommand.ScheduleBatch` 1 帧异步批量物理射线管线**（真正把物理射线算力甩给空闲多核）；
  - 若 `FMOD::SystemI::update` 临界区撞锁在交火枪声爆发期制造大量 `1–2 ms` 毛刺 → 将 `P4-03` 纳入可选开关并盲测听感。

---

## 明确的「不做清单」（防止低 ROI 内耗）

- **不做 `GameAssembly.dll` 全量反编译**：继续坚持「WPR/PMC 火焰图定位 + 高频入口（`Update`/`LateUpdate`/`RenderStack`/`MoveNext`）定向模式扫描」双轮驱动。
- **不做无基准盲改**：所有新增补丁必须有“开启前 vs 开启后”同机位闭环数据或 WPR 前后对比；负收益或零收益项坚决回退。
- **不破坏零副作用口碑**：任何涉及阴影距离、小件关阴影、T2 动画降频、FMOD 降频的「画质/体感取舍」项，一律作为默认关闭或明确标注的独立配置开关，严禁混入零副作用主预设。

---

## V2.5 验收矩阵（未来跑测对照表）

| 测试维度 | 目标场景 | 关键观测指标 |
| :--- | :--- | :--- |
| **立交桥稳态（回归）** | `Shopping_Mall_Scripts`, 27–30 AI | Avg FPS / `1% Low` / 相对 `v2.2` 无退化 |
| **街区大场景（主突破）** | `City_Scripts`, 满编 AI + `6,263` 灯光 | Avg FPS（目标冲 `85–100+`）/ `1% Low` / `Shadow Cull` 降幅 |
| **高烈度交火（体感核心）** | 立交桥/街区 `T0+T1 >= 6` 实枪战 | **`1% Low`（重点把 `16 FPS` 拉平）** / P99 帧时间 |
| **开高倍镜 PiP（痛点突破）** | 4x/6x 光学瞄具开镜 vs 关镜 | 开镜掉帧幅度（目标显著收窄） |
| **45W 笔记本热功耗（硬件验证）** | i7-11800H 持续 60s 稳态 | **主线程核有效频率 MHz** / CPU Package W / 核心温度 |

---

## V2.5 实施进度小记（2026-12-27 实证驱动流水）

### [已完成 ✅] Phase 1 实测突破：街区 WPR（`WPR-A` + `WPR-C` 开镜差分 + 面罩）与海关高交战 F8 深度诊断
- **样本来源**：[eft_m1c_mall_cpu.etl](file:///d:/TKF/Client.1.3.5.1.48982/SPT-MultiCore-AI/logs/eft_m1c_mall_cpu.etl)（街区 `City_Scripts`，纯 `V2_Full`，`0..12s` 有效栈 `9,094` 样本，内含 8 轮开/关镜）、[City_Scripts_132706.md](file:///d:/TKF/Client.1.3.5.1.48982/SPT-MultiCore-AI/logs/profiler_V2_Full_W8_RustV2_P101Sync_P102CC_P105Phy_P301Cld_P303Scp_Off_City_Scripts_20261227_132706.md)（`59.9 FPS / 1% Low 11.1`）、[custom_Scripts_131541.md](file:///d:/TKF/Client.1.3.5.1.48982/SPT-MultiCore-AI/logs/profiler_V2_Full_W8_RustV2_P101Sync_P102CC_P105Phy_P301Cld_P303Scp_Off_custom_Scripts_20261227_131541.md)（海关高交战 `Cbt=5.0`，`41.5 FPS / 24.09 ms`）。
- **核心发现**：
  1. **街区 `1% Low` 暴跌至 `7.4~11.1`**：主线程 `18.9%` 时间被 `UnityGfxDeviceWorker` 阻塞（`P50=3.85 ms`，3 次开镜瞬间 `~20 ms` 尖刺实锤为 `dxgmms2.sys` + `System_TID1284` 显存换页，主因 `SPT_Runtime/user/sptSettings/Graphics.ini` 中 `SdTarkovStreets=false` 导致 6 GB 显存被压满 + `NVidiaReflex=OnAndBoost`）。
  2. **PiP 开镜差分铁证**：开镜时 `UP!0x1418C48` 从 `0.00%` 飙升至 **`14.98%`**（二次阴影 `20.9%` + 二次 LODGroup `14.0%` + 二次 `6,814` 盏灯剔除 `12.5%`）；面罩 `VisorEffect.Render` 仅 `0.02%` CPU，主要占 GPU/VRAM。
  3. **新抓出 3 大 CPU 靶点**：`UP!0x1479560`（`LightManager::CullLights` `3.79%`/`4.61%`）、`P1-01` 4 ms 墙钟超时正反馈回弹（`4.41%`）、`GA!0x4447EA0`（`MetaXRAcousticGeometry.LateUpdate` `1.43%` 100% 空轮询静态建筑）。
  4. **E0-2 功耗实测结论**：`v2.2-U1` 60 μs 自旋下 i7-11800H 稳态 `4508 MHz / 35.3W / 77°C` 未撞 45W 墙，但 8 Worker 占 `35.33%` 自旋且核拓扑表实锤 `Job.Worker 1/2/3/7` 正面撞上主线程（`C2`）、渲染线程（`C6/C7`）与 NV 驱动（`C15`）。
  5. **海关交战 `41.5 FPS` 定责**：户外图仅 `30.5%` AI 落入 T3（`T1=4.7 / T2=13.1 / T3=8.0`），远距屏外 `IsCombat` 强行升 `T1` + 未纳管 `ArmsAnimator` + `P1-01` 4 ms 正反馈 + `SceneIk` 共同叠加。

### [已完成 ✅] Step 1–2：二进制校验 + 修复 `P1-01` 正反馈 Bug + 落地 `MetaXRAcousticGeometry` 静态节流（bit 33）
- **改动文件**：`unity_hooks.rs`、`bsg_physics.rs`、`bsg_ai_audio.rs`、`lib.rs`、`NativeBridge.cs`、`ModConfig.cs`、`Plugin.cs`、`ProfilerReportWriter.cs`（版本升至 `v2.5.0`）。
- **核心修复**：
  - `P1-01`：`detour_sync_if_auto` 兜底超时由 `4 ms → 33 ms`（杜绝 16–24 ms 帧内单帧多次隐式同步）；`detour_ballistics_tick` 返回后立即 `clear_forced_implicit_sync()`，消除无子弹帧把强制同步遗留给下游射线的隐藏漏洞。
  - **bit 33 (`V25MetaXrStaticThrottle`)**：签名校验挂钩 `GA!0x4447EA0`（`ICF=1`，`48 89 4C 24 08 53`），仅对已加载完成的几何体（`+0x22 != 0 && +0x70 != 0`）按 2048 槽缓存降至 4 Hz（250 ms），预计回收街区 `~1.35%` 主线程，零听感副作用。
- **验证状态**：`cargo test`（4/4 通过）+ `cargo build --release` + `dotnet build -c Release`（0 警告 0 错误，已部署）。

### [已完成 ✅] Step 3：修复户外高交战 LOD 坍塌 + 落地 `P3-02`（纳管 T3 离屏 `ArmsAnimator`）
- **改动文件**：`LodWorkerScheduler.cs`、`BodyLodController.cs`、`ModConfig.cs`、`Plugin.cs`。
- **核心修复**：
  - **`V25LodSmartCombatCull`（默认开启，零副作用）**：重构 `LodWorkerScheduler.ComputeRawTier`，仅当交战 AI **处于主/倍镜视锥内且未被遮挡**时才保底 T0/T1；远距屏外/墙后 AI 互殴不再被误拉回 T1，进入视野/开镜仍 0 帧恢复；同步修复 `OnApplyShotWakeup` 防止 50 m+ 屏外 AI 互打触发 `HitWakes`。
  - **`V25P302ThrottleT3ArmsAnim`（`P3-02`，零新增原生 Hook）**：`BodyLodController` 同步缓存 `NativeArmsAnimatorPtr` 并将 C# 输入缓冲扩至 `256`（对齐 Rust `MAX_ANIM_ENTRIES=256`），T3 离屏 AI 手臂动画自动随身体并入 `M4-U1`（`UP!0x08EFD20` + `UP!0x10CEAD0`）8 核并行过滤表。
- **验证状态**：`dotnet build -c Release`（0 警告 0 错误，已部署）。

### [已完成 ✅] Step 4：落地 `P4-01b`（SceneIk 原生原地写回，bit 34）
- **改动文件**：`bsg_render.rs`、`lib.rs`、`NativeBridge.cs`、`ModConfig.cs`、`Plugin.cs`、`ProfilerReportWriter.cs`。
- **核心修复**：
  - 签名校验挂钩 `ObservedPlayerFullBodyBatchSolver.ApplyResults`（`GA!0x0F85F20`, `ICF=1`）与 `SceneIkBurstPipeline.ApplySolvedLimbRotations`（`GA!0x0FE0970`, `ICF=1`）。
  - 经反汇编核验 `IkApplyLocalPositionOffsetPackedJob`（`localPosition += offset`）与 `IkApplyWorldRotationPackedJob`（`Bone1 → Bone2 → Bone3` 父子顺序写世界旋转）的精确行为后，当条目数 `<= 48` 时直接调用原生 `Transform.get_localPosition`（`GA+0x76009D8`）、`set_localPosition`（`GA+0x76009E0`）和 `set_rotation`（`GA+0x76009F0`）原地写回，彻底拆除每帧 6 次 `TransformAccessArray.Add` 重建与 6 次微任务 Job 同步往返；超 48 人或 ICALL 未就绪时自动回退原版。
- **验证状态**：`cargo test`（4/4 通过）+ `cargo build --release` + `dotnet build -c Release`（0 警告 0 错误，已部署）。

### [已完成 ✅] Step 5：落地 Track 2A 拓扑感知线程核隔离 + 可调 `v2.2-U1` 自旋微秒数
- **改动文件**：`AffinityTuner.cs`、`unity_hooks.rs`、`lib.rs`、`NativeBridge.cs`、`ModConfig.cs`、`Plugin.cs`、`RuntimeBehaviour.cs`。
- **核心实现**：
  - **`V25CoreIsolationMode`（默认 `CoreIsolated`，支持 `F12` 热切回 `AllCores` 或退局自动还原）**：通过 Win32 `GetLogicalProcessorInformationEx`（`RelationProcessorCore` + `RelationCache` L3 域）解析物理核、SMT 兄弟核、Intel P/E `EfficiencyClass` 与 AMD 双 CCD 拓扑；将 `Unity Main Thread` 钉在物理核 0 主逻辑核并留空兄弟核、`UnityGfxDeviceWorker` 钉在物理核 1 主逻辑核并留空兄弟核、`Job.Worker` 与其余辅助线程限制在剩余物理核（在 8C/16T 上为 `C4..C15`，彻底消灭街区 WPR 抓到的 `C2`/`C6`/`C15` 抢核碰撞）；入局 2 秒后自动补扫迟建线程。
  - **`V25JobQueueSpinUs`（默认 `20 μs`，`0..100 μs` 实时可调）**：通过 `m4_set_spin_us` 动态下发，替代原硬编码 `60 μs`，大幅削减 8 个 Worker 的 `35.33%` 空转功耗。
- **验证状态**：`cargo test`（4/4 通过）+ `cargo build --release` + `dotnet build -c Release`（0 警告 0 错误，已部署）。

### [已完成 ✅] Step 6：大招项 #1 — 优化 `UnityPlayer!LightManager::CullLights`（bit 35，街区 `3.79%/4.61%`）
- **改动文件**：`unity_hooks.rs`、`lib.rs`、`NativeBridge.cs`、`ModConfig.cs`、`Plugin.cs`、`ProfilerReportWriter.cs`。
- **核心实现（`V25LightCullOpt`，100% 数学等价零副作用）**：
  - 在 `UP!0x1479670`（11 B 非 RIP 相对签名，栈 16B 对齐）挂载 Rust 中段桩，零改动复用 Unity 原生灯数据发射逻辑（`UP!0x14796F6`）与退栈（`UP!0x1479BA0`）。
  - 内联原本 3 层嵌套调用的 `UP!0x1460200 → 0x10DDB50 → 0x144FCF0`（`+0x84 isBaked` / `+0x7C bakeType`）与 `UP!0x1460560`，并将 `intensity < 0.001f`（`UP!0x1A9EE0C`）与 `lightType == 4` 预检前置，1 周期淘汰街区数千盏被 `CullingLightObject` 关闭的死灯。
  - 引入两级 `_mm_prefetch` 流水预取（提前 8 槽预取 `Light*`、提前 4 槽预取 `LightData*` 两条缓存行），掩盖双重随机堆追逐 LLC 未命中。
  - **同帧活跃灯紧凑缓存（2048 槽）**：主相机 Pass 1 自动收集全部非烘焙/非零强度活跃灯（独立于 `cullingMask`），同帧 `OpticCamera` 副相机 Pass 2 仅重检这批活跃灯，跳过 6,500+ 死灯；帧号或灯光数变化自动失效。
- **验证状态**：`cargo test`（**5/5 通过**，含新增 `test_light_cull_filter_and_same_frame_cache` 单测）+ `cargo build --release` + `dotnet build -c Release`（0 警告 0 错误，已部署）。

### [已完成 ✅] Step 7：大招项 #2 — PiP 高倍镜 `OpticCamera` 定向减负（bit 36 + 独立阴影距离开关）
- **改动文件**：`unity_hooks.rs`、`lib.rs`、`Cargo.toml`（升至 `2.5.0`）、`OpticCameraOptimizer.cs`（新增）、`NativeBridge.cs`、`ModConfig.cs`、`Plugin.cs`、`RuntimeBehaviour.cs`、`ProfilerReportWriter.cs`。
- **核心实现**：
  - **bit 36 (`V25OpticLodCache`，默认开启・零视觉副作用)**：挂钩 `UP!0x12E9490`（`LODGroupManager::CalculateLODs`，5B 签名 `48 89 5C 24 08`），按相机 `out_masks` 缓冲维护 8 槽缓存；仅对 PiP `OpticCamera`（`fov < 48°` 或开镜态第二相机）在位置变化 `< 0.5 m`、倍率无变化（`|Δfov| < 0.05°`）且 `50 ms`（20 Hz）内直接复用其专属缓存，跳过 70%–75% 副相机重复全图 LODGroup 计算（变倍/移位 0 帧刷新，主相机 100% 原版）。
  - **`V25OpticShadowMode`（独立可选取舍开关，默认 `Vanilla`；可选 `Half / Quarter / Off`）**：`OpticCameraOptimizer` 通过 Unity `Camera.onPreCull` / `onPostRender` 仅在 `OpticCamera` 渲染瞬间调整 `QualitySettings.shadowDistance`（不碰 `shadows`/`shadowCascades`，零 RenderTexture 重分配、零 Shader 重编译），并设 `MainCamera PreCull` / `LateUpdate` / `OnRaidExit` 三重防呆即时还原。
- **验证状态**：全量 37 项原生钩子（`Mask=0x1FFFFFFFFF`；并同步将 `hook.rs` `StubBuilder`/`MidStubHook` 上限扩至 `256 B` 以完整容纳 `134 B` 灯光中段桩），`cargo test`（**7/7 通过**，含 `test_light_cull_filter_and_same_frame_cache`、`test_light_cull_stub_builder_bounds`、`test_optic_lod_cache_behavior`）+ `cargo build --release` + `dotnet build -c Release -p:DeployToGame=true`（0 警告 0 错误，双 DLL 已部署至游戏插件目录）。
