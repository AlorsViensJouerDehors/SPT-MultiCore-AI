# SPT-MultiCore-AI 自动化性能审计方法论与 Agent 交接手册

> **目标客户端**：Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP）+ SPT `5.0.0`  
> **当前 Mod 基线**：`SPT-MultiCore-AI v2.6.2`（39/39 零依赖 Rust 原生钩子，ASLR 免疫，零每帧 Harmony 过桥，支持 Fika-Headless 与 SAIN 软依赖让渡）  
> **编制日期**：2026-12-28  
> **用途**：交给后台/外部 AI Agent（或人类逆向开发者）的完整工作指南、数据清单、去重红线与高 ROI 猎坑流水线。

---

## 0. 给接手 Agent 的第一句话（核心认知，必须先读）

**严禁对 `GameAssembly.dll`（124 MB / 205,482 个方法）做全量反编译然后“从头扫到尾找烂代码”！**

原因有三条铁证（来自最新 `2026-12-28 10:11` 海关 `v2.6.1` WPR 火焰图 `wpr_20261228_101110_customs_v2.6.1_baseline_report.md`）：
1. **战局已经转移到引擎层**：当前主线程独占采样（Exclusive）里，**`UnityPlayer.dll` 占 `70.00%`**，**`GameAssembly.dll` 仅剩 `20.02%`**（`AI_Brain` 整条子树只剩 `5.19%`）。
2. **全量反编译的信噪比低于 0.5%**：`GameAssembly.dll` 中 99.5% 的方法是 UI、菜单、藏身处、序列化和一次性初始化，局内耗时 `0.000 ms`。盲扫只会狂烧 Token 挖出“看着写得很丑但一局只执行一次”的假屎山。
3. **塔科夫真正致命的开销是运行时并发/引擎耦合**：此前收益最大的几刀（`SyncTransforms` 8.8%、`AudioSourceCulling -> Transform JobFence` 3.46 ms 毛刺、`Clouds ExecuteCommandBuffer`、`dxgmms2` 显存换页）都不是语法问题，而是**高频调用 × 引擎同步栅栏 / 锁竞争 / LLC Cache Miss**。

---

## 1. Google Drive 资料包目录索引

本目录已打包全部所需原料，接手 Agent 按需取用即可：

| 文件 / 目录 | 内容说明 | 用途 |
| :--- | :--- | :--- |
| `00_START_HERE_AGENT_METHODOLOGY.md` | 本手册（方法论 + 39 钩子去重表 + 现成靶点 + 现成 Prompt） | **首读入口** |
| `01_SPT-MultiCore-AI_Repo_Clean.zip` | 完整 Mod 源码（C# + Rust 原生钩子）、`docs/00..15`、`docs/v2_audit/`、`tools/EtlAnalyzer/`、全部 WPR/F8 Markdown 报告与 CSV | 核对已有实现、历史实测证据、已踩坑记录 |
| `02_Game_Binaries_EFT_1.3.5.1.48982/` | 游戏本体二进制与元数据（“尼基塔屎山”本体）：<br>• `GameAssembly.dll`（123.8 MB，IL2CPP 业务机器码）<br>• `UnityPlayer.dll`（33.1 MB，Unity 6 引擎核心，**当前 70% 主战场**）<br>• `global-metadata.dat`（25.6 MB，IL2CPP 完整元数据，供 Il2CppDumper / IDA / Ghidra 恢复符号与字段偏移）<br>• `Assembly-CSharp.dll`（65.2 MB，BepInEx Interop 存根，含全部类名/方法名/字段名，便于秒级白名单筛选） | 按需切片反汇编/反编译、验证 Prologue 字节签名、核查 ICF 与字段偏移 |
| `03_Latest_WPR_Reports/` | 最新可直读的 WPR 火焰图报告与 `profiler_history_v3.csv`（含最新 `v2.6.1` 海关原始 `.etl` 压缩包） | 直接定位当前 Top 未接管热点，无需猜测 |

---

## 2. 当前实测瓶颈版图（`v2.6.1` 海关 WPR 铁证）

来自 `wpr_20261228_101110_customs_v2.6.1_baseline_report.md`（19.43 s，有效栈覆盖 99.9%，`EventsLost=0`，EFT 均值 4.02 核，主线程忙碌 84.0% / Wait 17.9%）：

### 主线程子系统耗时（Inclusive）
| 子系统 | 占比 | 状态与判断 |
| :--- | :---: | :--- |
| **渲染 / 相机 / 阴影 / 灯光 (`Render_Camera_Shadow_Light`)** | **35.68%** | **头号大户**（`Camera::Render` 28.23%，`Camera::Cull_ShadowEntry` 10.44%，`BatchingWait` 3.88%） |
| **主线程等 Job (`Main_WaitForJobGroup`)** | **23.11%** | 等 `UpdateAvatars` 4.32%、`Render_BatchingWait` 3.88%、`PlayableGraph` 3.44%、`LODGroup` 2.73%、`ShadowCull` 1.74%、`Umbra` 1.29%、`RenderNodeQueue` 1.29% |
| **AI 肉体脚本 (`AI_Body_Script`)** | **17.27%** | `Player.LateUpdate` 11.65%（其中 **`ArmsLateUpdate` 独占 6.03%**）、`Player.UpdateTick` 4.03% |
| **动画 (`Animation`)** | **10.69%** | 剩余多为可见 AI / 本地玩家骨骼与 PlayableGraph |
| **物理 / 射线 / 同步 (`Physics_Raycast_Sync`)** | **9.55%** | `SimpleCC.Move` 1.88%、`Physics.Raycast` 1.70%、`ResolvePenetration` 1.47%、`ArmsLateUpdate -> SyncTransforms` 0.90% |
| **AI 大脑 (`AI_Brain`)** | **5.19%** | 已极度压缩（`AICoreController.Update` 2.61%、`BotOwner.UpdateManual` 1.57%） |
| **音频 (`Audio_FMOD_MetaXR`)** | **4.00%** | `FMOD::SystemI::update` 独占叶 0.73% |

### 现成高优先待查靶点（接手 Agent 可直接开挖！）
1. **`GA!0x25F13E0`（`EFT.Player.ArmsLateUpdate`，6.03% 主线程）**：39 个钩子后仍是 `GameAssembly` 单函数头号大户，且内部仍触发 `0.90%` `PhysicsManager::SyncTransforms` 等待。需拆其完整调用树，看是否能按 AI/本地玩家分流或跳过远距/非活跃 AI 无用手臂计算。
2. **`calc_lods_job_avx2`（主线程独占 #2 `2.31%` + Workers 独占 #1 `6.80%`）**：是我们自己的 AVX2 LOD 优化函数。反常排榜首说明 `LODGroupManager::CalculateLODs` 调用频次过高或主相机也在每帧全量扫数千 LODGroup，需查能否对主相机引入位移/朝向微小阈值缓存或分批脏更新。
3. **`UnityPlayer.dll` 未命名独占叶热点（70% 主战场）**：
   - `UP!0x12DE0BE`（`MeshRenderer::ExtractRenderNode`：主线程 `2.11%` + Workers `5.44%`）
   - `UP!0x163BE50`（主线程 `1.72%` + Workers `1.75%`）
   - `UP!0x1612D3E`（主线程 `1.59%`）
   - `UP!0x117BFE2`（主线程 `1.54%`）
   - `UP!0x179F85`（主线程 `1.35%`）
   - `UP!0x10D472F`（主线程 `1.28%`）
   - `UP!0x13E982E`（`0.81%`）、`UP!0x12E07B2`（`0.76%` + Workers `1.54%`）、`UP!0x13F67B4`（`0.69%`）
4. **渲染线程 `UnityGfxDeviceWorker`（忙碌 `53.5%`）**：热点集中在 `UP!0xD3F9D0`（4.43%）、`UP!0xF98440`（3.85%）、`UP!0xF8F130`（3.84%）、`UP!0x129F34B`（3.83%）。
5. **待补齐的工况盲区**：高烈度交火 `WPR-B`（查 `1% Low` 尖刺）、开镜差分复测 `WPR-C`、刷怪/开包 `WPR-D + FileIO`、街区回归，以及 `GlobalShadowOptimizer` / `LootShadowOptimizer` / `OpticShadowMode` 的实测甜点预设。

---

## 3. 四级漏斗式自动化“猎屎”方法论

请严格按以下 4 级漏斗执行，**把搜索范围从 31.8 万个函数压到 100 个以内再深度反编译**：

### 第 1 级：动态火焰图定靶（80% 精力，最高 ROI）
1. 读取最新 WPR 报告（`wpr_*_report.md`）或用 `tools/EtlAnalyzer` 解析 `.etl`。
2. 过滤掉第 4 节清单中「已接管的 39 个钩子」。
3. 提取所有满足以下任一条件的未接管函数，构成 **Top 50 靶点清单**：
   - 主线程 Inclusive ≥ 1.0% 或 Exclusive ≥ 0.3%；
   - Job Workers / RenderThread Exclusive ≥ 1.5%；
   - Off-CPU 单次阻塞 ≥ 1.5 ms（杀 `1% Low` 毛刺）；
   - 差分工况突增（如开镜 − 关镜 ≥ 0.5%，交火 − 和平 ≥ 0.5%）。
4. **只对这 Top 50 的 RVA 做按需反编译**（用 IDA / Ghidra / Binary Ninja 无头脚本，或 Il2CppDumper + Capstone/反汇编导出单函数伪 C + 上下 2 层 Caller/Callee + 结构体偏移）。

### 第 2 级：高频入口白名单 + 0-Token 指纹初筛（20% 精力，补充静态盲区）
若需在无 WPR 的情况下静态巡检 `GameAssembly.dll`：
1. **白名单切片**：用脚本扫描 `BepInEx/interop/Assembly-CSharp.dll`（或 Il2CppDumper 产出的 `script.json`），**仅提取每帧/高频生命周期入口**（全库 205,482 方法 → 缩减至 ~2,500–4,000 个）：
   - `Update` / `LateUpdate` / `FixedUpdate` / `OnPreCull` / `OnWillRenderObject` / `OnRenderObject` / `OnPostRender`
   - `ManualUpdate` / `UpdateTick` / `UpdateManual` / `Tick` / `Work` / `Render` / `Record*` / 协程 `MoveNext`
2. **机器码指纹粗筛（纯脚本，零 LLM Token）**：按 `.pdata` 函数边界扫描上述 ~3,000 个入口的 1–2 层调用目标（xref）与常量池，仅保留命中以下「塔科夫经典屎山指纹」的函数：
   - **隐式物理/同步**：`Physics.Raycast*` / `Overlap*` / `Check*` / `SyncTransforms` / `Collider.get_bounds`
   - **循环内引擎跨边界调用**：`get_transform` / `get_position` / `GetComponent*` / `FindObject*`
   - **生产环境调试与 GC 垃圾**：`Debug.Log*` / `Debug.DrawRay` / `String.Format` / `String.Concat` / `Stopwatch` / `MeasureStep` / `System.Linq.Enumerable` / 每帧 `il2cpp_array_new`
   - **帧中同步阻塞与假并行**：同一函数内 `Schedule` 紧跟 `Complete`、`Graphics.ExecuteCommandBuffer`、`Material.GetTexture`、`File.Exists` / 同步磁盘 IO
   - **数值收敛与脏标记死循环**：常量池含 `0x00000001`（`float.Epsilon`）、哈希/脏标记每帧必失效（如 `Time.time` 参与哈希）
3. **精准精读**：粗筛后仅剩 ~50–100 个高危嫌疑函数，逐一导出单函数伪 C 与调用链给 Agent 精读。

### 第 3 级：反幻觉审计契约（每条候选必须过 6 道红线）
Agent 提交的任何一条新屎山候选，缺以下任一项一律判废：
1. **未重复**：不在第 4 节 39 个已接管钩子清单中（若是对已有钩子的升级，必须明确标出 bit 编号与增量差异）。
2. **明确 RVA 与签名**：给出精确模块 + RVA（`GA!0x...` 或 `UP!0x...`）、函数字节大小、前 16–20 字节 Prologue 十六进制签名。
3. **ICF 与内联校验**：核实 `ICF = 1`（未被编译器 ICF 折叠到多个无关方法；若 `ICF > 1` 必须列出所有共享方法并说明如何运行时区分）且未被调用者内联。
4. **调用频次铁证**：必须溯源到上层 `Update/LateUpdate/Render/Tick` 驱动入口，证明单帧实际执行次数（严禁只看函数内部写得丑就报喜）。
5. **收益诚实标注**：有 WPR 数据的写实测占比（并扣除与 `P1-01 SyncTransforms` 等已有钩子的重叠）；纯静态发现的**必须标为「待运行时打点验证」**，严禁凭空编造毫秒数。
6. **副作用分级**：严格区分 **「纯真屎山（数学/逻辑等价，零副作用）」** 与 **「代价取舍（需独立默认关闭开关）」**，并说明对本地玩家 / Fika 多真人 / SAIN 的豁免策略。

### 第 4 级：工程验证闭环
静态候选 → 查现有 WPR 或挂轻探针确认收益 ≥ 0.3% 主线程（或消除 ≥ 1.5 ms 尖刺） → Rust 原生实现 + 单元测试 → 同点位 600 帧 F8 v3 + WPR 前后 A/B 验收（负收益或零收益项坚决回退）。

---

## 4. 已接管 39 项原生钩子去重清单（严禁重复申报！）

源码真值来自 `native/spt_multicore_native/src/lib.rs`（`v2.6.2`）：

| Bit | 代号 | 模块与目标 | RVA | 现状说明 |
|---:|---|---|---|---|
| 0 | `M4-U1` | `UnityPlayer!Animator::UpdateAvatars` + `PlayableGraph::PrepareFrameJob` | `UP!0x08EFD20` / `UP!0x10CEAD0` | 8 核并行骨骼节流（已纳管 T3 Body+Arms、T2 Body+Arms、T1 Arms） |
| 1 | `M4-U2` | `UnityPlayer!JobQueue::Steal` | `UP!0x14DC704` / `UP!0x14DC901` | x86-64 TSO 冗余屏障 NOP 化 |
| 2 | `M4-U3` | `UnityPlayer!Camera.Cull` 灯光计数 | `UP!0x143AEA3` | O(1) 读取 `LightManager+0x1C` |
| 3 | `M4-U4` | `UnityPlayer!LODGroupManager::CalculateLODsJob` | `UP!0x12E9340` | AVX2 8 路向量化（可升级，勿重复新建） |
| 4 | `M4-G1a` | `EFT.MovementContext.GroundCollisionRaycast` | `GA!0x0888A90` | AI 平地 48B 缓存 |
| 5 | `M4-G1b` | `BotMover.ManualUpdate` | `GA!0x1AC4C90` | 姿态收敛 `<0.002` + 远距合并（SAIN 冲突时自动让渡） |
| 6 | `M4-G1c` | `BotGroupHostility.UpdateHostilityStatusForAllPlayers` | `GA!0x1BA5A40` | 1 Hz + 100 ms 受击防抖 |
| 7 | `V2-P102` | `SimpleCharacterController.Move` | `GA!0x1D0B235` | `_isGrounded` 中段短路 |
| 8 | `V2-P301` | `Clouds.LateUpdate` | `GA!0x4A4D790` | 10 Hz 云层烘焙节流 |
| 9 | `V2-P103` | `AudioSourceCullingHandler.GetPosition` | `GA!0x22328D0` | 250 ms Transform 缓存避 JobFence |
| 10 | `V2-P303` | `ScopeOverlayRenderer` | `GA!0x4AF7B70` / `GA!0x4AF91C0` | 6.5 m 裁剪 + 双趟去重 |
| 11 | `V2-P105` | `ColliderExtrusion` / `SimpleCC.UpdateNeighbours` / `WeaponOverlapping` | `GA!0x1CF6EE0` / `0x1D0CB80` / `0x077BB50` | 零桥接 Rust 物理 |
| 12 | `V2-P201` | `MovementContext.CanStandAt` + `FoliageIntersectionSystem` | `GA!0x088ED00` / `GA!0x24EE880` | 几何单调缓存 + 植被量化 |
| 13 | `V2-P101` | `UnityPlayer!PhysicsManager::SyncTransformsIfAutoSyncEnabled` | `UP!0x0CE6ED0` (+ `BallisticsTick`) | 隐式同步合并（33 ms 兜底 + 弹道/手臂边界即刻同步） |
| 14 | `V2-P401` | `Player.FBBIKUpdate` | `GA!0x25C3B60` | AI > 15 m 跳过全身 IK 注册 |
| 15 | `V2-P202` | `HealNode` + `BotSurgicalKit` | `GA!0x1291400` / `0x1ABC6C0` | 100 ms 退避 + 跳过日志 |
| 16 | `V2-P104` | `MuzzleManager.UpdateMuzzleEffectsValues` | `GA!0x1FD8570` | 冷枪 3 s 跳过 |
| 17 | `V2-P107` | `WeaponOverHeatSystem.LateUpdateComponent` | `GA!0x1D4FF30` | 冷枪预扫描跳过 icall |
| 18 | `V2-P305` | `UnsafeUtility.IsArrayBlittable` | `GA!0x548FF50` | 64 槽无锁类型缓存 |
| 19 | `V2-P309` | `WeatherControllerRs.ControlComponents` | `GA!0x0E182C0` | 10 Hz 节流 |
| 20 | `V2-P306a` | `CanvasViewChangeTrigger` (`UISoftMask`) | `GA!0x26E2EA0` | 局内 5 Hz |
| 21 | `V2-P108` | `Hideout` / `BetterSource` / `SpringMagazineVisual` | `GA!0x0D12110` / `0x1E390A0` / `0x08659C0` | 局内 1 Hz / 20 Hz / 8 Hz |
| 22 | `V2-P402` | `Flares.CalculateInstantBatches` | `GA!0x4B62270` | 两趟并行 Schedule/Complete |
| 23 | `V2-P203a` | `AICoreAgent.MeasureStep` | `GA!0x3180100` (+ 特化虚表) | 绕过生产 Stopwatch 探针 |
| 24 | `V2-P204a` | `AIRegularTaskGroup.UpdateGroup` | `GA!0x1B97740` | 零闭包重写 |
| 25 | `V2-P207a` | `BotPathFinderCorePoints.FindPath` | `GA!0x1AE27C0` | 复用静态 `NavMeshPath` |
| 26 | `V2-NOP` | `Debug.DrawRay` + `LootItem.RegisterInCullingObject` | NOP / Log skip | 移除正式版调试绘制与日志 |
| 27 | `V2.1-AIM` | `FirearmController.SetAim(false)` | `GA!0x0782010` | AI 冲刺重复去重 |
| 28 | `V2.1-DEP` | `SimpleCC.ResolveUnityDepenetrationBug` | `GA!0x1D0E8F0` | 远距 T2/T3 AI 跳过 |
| 29 | `V2.1-HS` | `HealthControllerUpdate` + `Physical.Update` | — | T2/T3 非交战 4 Hz 累计 delta |
| 30 | `V2.1-MLF` | `MalfunctionLayer.ShallUseNow` | `GA!0x1577AD0` | 150 ms 无卡壳缓存 |
| 31 | `V2.2-U1` | `UnityPlayer!JobQueue WaitOnAddress` | `UP!0x14DCB36` | 自旋改默认 0 us（已证伪白烧 1.77 核） |
| 32 | `V2.2-U2` | `UnityPlayer!Camera.Cull` 9 万渲染器标志扫描 | `UP!0x1470390` | 32 路 AVX2 扫描 |
| 33 | `V2.5-MXR` | `MetaXRAcousticGeometry.LateUpdate` | `GA!0x4447EA0` | 4 Hz 静态建筑节流 |
| 34 | `V2.5-IK` | `SceneIk` 批量解算结果写回 | `GA!0x0F85F20` / `GA!0x0FE0970` | 原生 Transform 原地写回 |
| 35 | `V2.5-LTC` | `UnityPlayer!LightManager::CullLights` | `UP!0x1479670` | 内联预检 + 两级预取 + 同帧活跃灯缓存 |
| 36 | `V2.5-OLD` | `UnityPlayer!LODGroupManager::CalculateLODs` | `UP!0x12E9490` | PiP `OpticCamera` 20 Hz 缓存 |
| 37 | `V2.5-VP` | `Player.VisualPass` + `Player.PropUpdate` | `GA!0x25B6BF0` / `GA!0x25B9490` | 零桥接 Rust 接管 |
| 38 | `V2.6-STL` | `UnityPlayer!JobQueue::Steal` 自旋上限 | `UP!0x14DCAB2` | 默认关闭（保持原版 `0x0A`） |

> **另注（已证伪的死胡同，严禁再浪费时间）**：
> - `-force-d3d12`（无论 `native` 还是 `legacy` gfx jobs）均在 `UnityPlayer.dll+0xF47626` 必现崩溃；
> - 拉长 `JobQueue` 自旋（`60 us` + `0x7F`）白烧 ~1.77 核且零帧数收益；
> - 隐藏少量静态小物件（`M3-Scene` 藏 996 个）零帧数收益。

---

## 5. 可直接复制投喂给其他 Agent 的 Prompt 模板

```markdown
你是一名精通 Unity 6 (IL2CPP) + x86-64 逆向工程 + Windows 性能火焰图分析的底层性能审计工程师。
你的任务是基于 Google Drive 目录 `SPT-MultiCore-AI_Audit_Kit_EFT_1.3.5.1.48982` 中的资料，为 Escape from Tarkov `1.3.5.1.48982`（SPT 5.0.0）发掘**高收益、零副作用（或明确标注取舍）的未接管 CPU 性能瓶颈**。

【强制工作规范】
1. 先完整阅读 `00_START_HERE_AGENT_METHODOLOGY.md` 和 `03_Latest_WPR_Reports/wpr_20261228_101110_customs_v2.6.1_baseline_report.md`。
2. 严禁全量反编译 `GameAssembly.dll`！严格执行「四级漏斗」：
   - 优先路线（80%）：直接解剖最新 WPR 中排名前列且未在 39 钩子表中的热点，首轮必查：
     (a) `GA!0x25F13E0` (`EFT.Player.ArmsLateUpdate`, 6.03%) 的完整子树及为何仍触发 `SyncTransforms`；
     (b) `UnityPlayer.dll` 独占叶热点：`UP!0x12DE0BE`、`UP!0x163BE50`、`UP!0x1612D3E`、`UP!0x117BFE2`、`UP!0x179F85`、`UP!0x10D472F`、`UP!0x13E982E`、`UP!0x12E07B2`；
     (c) `calc_lods_job_avx2` (`UP!0x12E9490` / `0x12E9340`) 为何在主线程和 Workers 双榜居前，以及主相机是否可安全缓存/脏更新；
     (d) RenderThread 热点 `UP!0xD3F9D0`、`UP!0xF98440`、`UP!0xF8F130`、`UP!0x129F34B`。
   - 补充路线（20%）：仅从 `Assembly-CSharp.dll` / `global-metadata.dat` 筛选每帧高频入口（`Update`/`LateUpdate`/`FixedUpdate`/`ManualUpdate`/`UpdateTick`/`Tick`/`Render`/`MoveNext`），先用脚本扫机器码指纹（Raycast/SyncTransforms/LINQ/Debug.Log/ExecuteCommandBuffer/Schedule+Complete/float.Epsilon），再仅对高危 Top 50 做单函数反编译。
3. 严禁重复申报第 4 节已接管的 39 个钩子，严禁重踩已证伪死胡同（DX12、JobQueue 长自旋）。
4. 每条发现必须按以下结构输出，缺少关键证据直接丢弃：
   - 目标模块、符号名、精确 RVA、函数长度、ICF 计数、前 20B Prologue 十六进制签名；
   - 屎山根因伪代码（≤ 30 行）与调用链频次证明；
   - 实测 WPR 占比（若纯静态发现必须标「待运行时打点验证」，禁止编造毫秒数）；
   - 精确 Rust Inline Hook / Mid-Stub 方案（含主玩家 / Fika 多真人 / SAIN 兼容与豁免）；
   - 副作用分级（零副作用真屎山 vs 可选取舍）与 A/B 验收指标。
```
