# SPT-MultiCore-AI (`v3.1.1`)

[English](README.md) | [简体中文](README.zh-CN.md)

面向 **Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP）+ SPT `5.0.0`** 的纯运行时 BepInEx 6 IL2CPP (`.NET 10`) + **零依赖 Rust 原生伴生 DLL (`SPTMultiCoreAI_Native.dll`)** 多核与单线程帧时间深度优化插件。

- **零游戏核心文件修改**：全部 **43 项**原生 Inline Hook / Mid-Stub / 原子字节补丁均带启动字节签名校验，支持局内无损热切回原版（`Off`）或纯净 `v2.6.3`（`V2_Full`），退出自动完整复原。
- **100% 免疫 Windows ASLR / `.NET 10` 虚拟内存挤压（`v2.6.1`）**：新增双区分离中继回退（`allocate_near_or_pe_cave`）。即使在 `.NET 10 CoreCLR` + `IL2CPP` 预留超 100 GB、`GameAssembly.dll` 周围 **`largest free block = 0 KB`** 的极端环境下，也能自动校验并使用其可执行段尾部的全零页对齐余量存放 16B `FF 25` 中继，稳稳点亮 **`43/43 hooks verified`**。
- **100% 满血高灵动 AI 大脑**：零大脑降频、零视觉射线延迟、零友伤/行为阉割，完整兼容 SAIN。
- **零每帧 Harmony 过桥税**：日常生产态（`HookTier=Off` + `HudMode=Hidden`）下，`VisualPass` / `PropUpdate` 及全部物理/AI/渲染/引擎热路径均由零桥接 Rust 原生接管，全 Mod 仅保留 **2 个极罕见事件 Harmony 钩子**（`ApplyShot` 受击唤醒、`OnDead` 死亡还原）及亲和性/战利品生成守卫。

---

## `v3.1.1` 热修更新（基于 `v3.1.0`）

- **修复关闭 `V2P101SyncCoalesce` 时误清 `bit 36` / `bit 42` 相机指针**：将 `reset_p101_sync_state()` 与相机指针清理拆离，并在 `OnNativeConfigChanged` 同步失效 C# 相机指针缓存，杜绝 A/B 关 P1-01 后 `OpticLOD` 与 `MainLOD` 静默失效。
- **加固 `P1-03` 音频缓存与 JobFence 避让**：要求连续 3 次静止（`≥ 750 ms`）才升级 `1000 ms` 静态 TTL（防止短暂停步的 Bot 起步后音频滞后），每次 miss 刷新同步重取 `native_tr` 防双 ABA，且启动动态解析 `Component.get_transform` 校验完整 6 字节指令签名（`33 D2 49 8B C8 E8`）。
- **LOD 快照、双缓冲与老配置体验加固**：`CameraLodSnapshot` 键补入 `lod_mgr` 指针；`clear_player_anim_entry` 改为拷贝写入双缓冲备用页再 `Release` 翻转（彻底消除形式读写竞态）；CSR 网格切片增加下界钳制；启动时自动检测老版 `.cfg` 遗留的 `M1Stage = V2_Full` 或双池开启状态并输出明确升级提示。

---

## `v3.1.0` 核心特性回顾（对比 `v2.6.3`）

- **全新默认档位 `V3_Full`（`Off → M1c_FullM1 → M4_v1 → V2_Full → V3_Full`）**：
  - 默认启用 `V3_Full`（全量 v3.0 + v3.1 优化）；局内按 `Insert` 可随时无损切回 `V2_Full`（100% 等价 `v2.6.3`）或 `Off`（原版）做一键 A/B 对照。
- **解耦运动学位移代理（`bit 39: V3.0-KIN`）+ T3 错峰 3 帧精确累时器**：
  - 将 AI 位移与 `BodyAnimator` 彻底解耦：M4-U1 跳过躯干动画帧时，直接在 `detour_update_avatars` 同帧节点向 `MovementContext` 注入坡面投影运动学位移，使 T3 屏外 `BodyAnimator` 心跳步长可拉大至 **`16`**，同时保持 Boss/PMC/Scav 1.0x 真实移速。
  - 全量加固：带墓碑的开放寻址无碰撞表、同帧双调用去重（根治 Unity 单帧两次 `UpdateAvatars` 导致的 dt 双计）、按步长缩放的低帧率 dt 钳制、`is_finite()` NaN 守卫、`MC._player` 反向指针校验、空表必清与受击/死亡 0 帧清表（`m4_clear_player_anim_and_arms`），且严格绑定 M4-U1 已安装/开启。
  - 街区 WPR 实测将 `Physics_Raycast_Sync` 直接**腰斩**（`15.94% → 10.10%`，`-1.27 ms/帧`）、`SimpleCC.Move` 降耗 **62%**、`ArmsLateUpdate` 内部 `SyncTransforms` 等待降耗 **76%**。
- **T3 屏外非交战 `ArmsLateUpdate` 10 Hz 精确累时（`bit 40: V3.0-ARM`）**：
  - 仅对 T3 屏外非交战 AI 生效（主角、联机真人、T0–T2 可见与交战 AI 100% 原版直通），采用开放寻址无碰撞累时表与受击/进入视锥 0 帧冲刷；并将 T2/T3 `ArmsAnimator` 步长与 `V3T3BodyAnimStride` 彻底拆离，避免可见 AI 换弹/切枪慢放。
- **主相机 `LODGroupManager::CalculateLODs` 私有快照微移缓存（`bit 42: V3.1-MLD`，`V3_Full` 默认开启）**：
  - 零新增引擎 Hook，复用已验证的 `Camera::Cull`（`UP!0x144CAA0`）三态 TLS 守卫与 `CalculateLODs`（`UP!0x12E9490`），为主相机分配独立 `MAIN_LOD_SNAP` 私有快照（默认 `0.50 m` / `66 ms`，FOV 变化与交叉淡入 0 帧刷新，100% 隔离倍镜/检视相机/反射探针），将街区 6 万+ LODGroup 计算批次削减 **55%–80%**。
- **`P1-03` 音频位置缓存防撞 `Transform::SyncJobFence` 升级**：
  - 缓存扩至 2048 槽 + 静态环境音源 1000 ms 自适应 TTL + 过期前直读原生 `TransformHierarchy + 0x68` `JobFence`（遇 Worker 忙碌顺延至 1.5 s），消除街区 WPR 残余 `1.09%` 主线程栅栏等待。
- **40 m 2D CSR 掩体空间网格 + 未消费池默认关闭（`bit 41`）**：
  - 静态掩体 Top-4 评分升级为 40 m 2D CSR 3×3 邻格查询（实测 `330 µs → 27 µs`，**提速 >10 倍**）；`V3MultiCoreBrainPool` 与 `V3AsyncBatchRaycast` 默认关闭避免无消费空转（射线池同步修复为 `GetSubArray(0, count)` 子切片派发），待后续接入消费端后再开启。

### `v3.1.0` 实测参考（i7-11800H 8C/16T + RTX 3060 Laptop，`HookTier=Off`）
- **塔科夫街区（`City_Scripts`，`39` 全活跃 AI，`6,316` 盏灯）**：**`82.6 FPS` / `1% Low 68.1`**（`12.11 ms`，P99 `14.48 ms` —— 较早期 `v3.0.0-test` 35 AI `64.1 / 47.0` 提升 **`+18.5 FPS` / 1% Low `+44.9%`**）。
- **海关（`custom_Scripts`，`24–25` 全活跃 AI）**：**`88.4–92.9 FPS` / `1% Low 61.8`**（`10.77–11.31 ms`）。

---

## `v2.6.3` 核心特性回顾（已完整保留在 `V2_Full` 与 `V3_Full`）

- **根治局内检视防弹插板、弹匣及双开护甲窗口 3D 模型变黑（`bit 35` 重构）**：
  - `UnityPlayer.dll` 反汇编实锤：旧版同帧跨相机 `ACTIVE_LIGHT_SLOTS` 缓存仅凭 `(frame, end_r12, dense_cnt)` 判断失效，无法感知 `WeaponPreview` / `CullingLightObject` 在同帧修改灯光 `intensity`（`0 → >0`）或 ABA 开关灯（总数不变），导致预览光被漏掉、模型变纯黑。
  - **100% 无状态、线程安全的 `LightManager::CullLights`（`UP!0x1479670`）**：彻底移除跨相机缓存，重构为 **Cache-Line 0 优先淘汰**（在 `+0x30..+0x3F` 单缓存行内先淘汰 `intensity < 0.001f`、`cullingMask == 0`、`lightType == 4`，仅当 `+0x7C == 2` 时才触碰 Cache-Line 2 `+0x84 isBaked`）配合两级软件预取，海关 WPR 主线程独占仅 **`0.58%`**，对全部相机 100% 数学等价零副作用。
- **彻底加固 PiP 高倍镜 `OpticCamera` 20 Hz LOD 缓存（`bit 36` 重构）**：
  - 反汇编 `UP!0x144CC0D → 0x1452EF0 → 0x12E8AC0` 证实：Unity 6 按 `SceneHandle`（主场景恒为 `0`）索引 `out_masks`/`out_fades`，`MainCamera`、`OpticCamera` 与 `WeaponPreviewCamera` 共用并互相覆写同一块缓冲；且另一条调用链（`UP!0x1293488`）传入每帧新分配的临时缓冲。
  - 改用 **`UP!0x144CAA0`（`Camera::Cull`）原生 `Camera*`（`m_CachedPtr`）TLS 栈作用域守卫**（WPR 实测独占 **`0.00%`**，零 C# 角色栈泄漏、嵌套安全）+ **`OpticCamera` 专属私有快照缓冲**（`Vec<u8>` + `Vec<f32>`，命中时 ~10 μs `memcpy` 写回，彻底避免共享缓冲互踩），并在活跃交叉淡入（`orig_ret != 0`）、变倍或移动 `≥ 0.5 m` 时 0 帧刷新。

---

## `v2.6.2` 核心特性回顾

- **Fika-Headless 无头端与多真人联机深度适配（新增配置组 `13. Fika Headless`）**：
  - 自动检测无头端环境（`Application.isBatchMode`、`GraphicsDeviceType.Null`、`-batchmode`/`-nographics`、`com.fika.headless`），放通无 `GameWorld.MainPlayer` 的对局进退识别；无头端保持 `MAIN_PLAYER_PTR = 0`，避免远程真人误触发 `ArmsLateUpdate` 抑制 `P1-01 SyncTransforms`。
  - Rust 原生库新增最多 16 人的双缓冲无锁**多真人豁免表（`m4_sync_human_players`）**，在 Fika-Headless 与 Fika 联机客户端下彻底避免第 2+ 名真人因持有非空 `Player.AIData` 而被 AI 专属物理/动画钩子误伤。
  - 无头端自动屏蔽全部 19 项渲染/相机/灯光/阴影/音频/UI/IK/动画/`VisualPass` 钩子，仅保留纯 CPU/AI/物理/寻路/敌对优化；`UpdateHeadlessAiTables()` 单遍扫描 `AllAlivePlayersList` 并合并 `RegisteredPlayers` 存活真人锚点，带滞回带宽与受击 0 帧唤醒保护（`ForceWakeUntil`），并输出进局、周期与退局遥测日志。
- **双 CCD / 外部绑核保护（`RespectExternalCcdAffinity`，默认 `true`）**：
  - 保留外部启动脚本设定的 CCD 掩码（如 Ryzen 9 7950X 客户端 CCD0 `0x0000FFFF` / 无头端 CCD1 `0xFFFF0000`），仅在 EFT 奇偶锁物理核时于当前 CCD 内解锁超线程，`CoreIsolated` 与 `JobWorkerCount` 均严格约束在允许掩码内（感谢 `@misaka998235-bot` 在 Issue #2 中的贡献）。
- **SAIN / Fika `SoftDependency` 与精确让渡钩子清单日志**：
  - 声明对 `me.sol.sain`、`com.dafeiyu.sain5.fairplayfix`、`com.fika.core`、`com.fika.headless` 的软依赖，让其 Harmony/Dobby 补丁先挂载，Rust 启动签名校验随后干净让渡冲突方法（如 `bit 5: M4-G1b BotMover.ManualUpdate`），并在日志中逐 bit 打印精确的让渡清单。
  - 若 `GameWorld.BallisticsTick` 被其他 Mod 先行挂载，自动启用轻量 C# Harmony 兜底，保证 `P1-01` 弹道 0 帧同步不退化。
- **IL2CPP `MonoBehaviour` 构造补全**：为 `RuntimeBehaviour` 补全 `public RuntimeBehaviour(IntPtr ptr) : base(ptr)`，消除 IL2CPP 注入告警。

---

## `v2.5` → `v2.6.1` 核心特性回顾

### 1. 引擎底层与交火/户外图优化（`v2.5` → `v2.6.1`）
- **ASLR 免疫双区分离中继（`v2.6.1`）**：彻底根治 Windows 11 + BepInEx 6 `.NET 10` 下 `GameAssembly.dll` 重定位至低地址堆区时无空闲页导致 `GA_SLAB` 分配失败、仅挂上 `10/39` 的偶发问题。
- **JobQueue 双层自旋实证拆测与默认关闭（V26-P0-1）**：将 Unity `JobQueue::Steal`（`0x0A -> 0x7F`）拆为独立 bit 38。WPR + F8 v3 实测证明原 `60 us` 自旋与 `0x7F` 补丁白烧 **~1.77 核**且无感知帧数收益；`v2.6.1` 默认锁定 **`V25JobQueueSpinUs = 0`**（自动卸载 `WaitOnAddress` 补丁零开销）+ **`V26JobQueueStealSpinPatch = false`**（原版 `0x0A`），主线程 `ReadyDelay P99 = 0.02 ms`，大幅降低发热功耗。
- **交火/全程敌对重算优化（`v2.6.1`）**：`ApplyShot` 标脏增加 100 ms 连射合并防抖（首枪仍 **0 帧**刷新），稳态兜底间隔从 `250 ms`（4 Hz）调至 **`1000 ms`（1 Hz）**，大幅削减 `BotGroupHostility` `1.8%~2.3%` 的主线程常驻开销。
- **户外图与中远距动画减负（`v2.5.1` + `v2.6.1`）**：
  - `V25M4U1ThrottleT2Parallel`：远距可见 T2 AI 躯干动画纳入 Rust M4-U1 8 核并行步长；
  - `V25P302ThrottleT3ArmsAnim` + `V26ThrottleT1ArmsAnim`：将 AI 永不向玩家渲染的第一人称 `ArmsAnimator` 纳入 M4-U1 并行过滤（T1 步长 2、T2/T3 步长 4，第三人称可见躯干 T0/T1 保持 100% 满帧丝滑，近距/开镜/受击 0 帧唤醒）；
  - `V25LodSmartCombatCull`：修复远距屏外/墙后 AI 互殴误升 T0/T1 导致的户外图 LOD 坍塌；
  - **bit 37 原生 `VisualPass` / `PropUpdate`**：迁移至零桥接 Rust，彻底消灭每帧 Harmony 钩子。
- **渲染、灯光、开镜与声学（`v2.5`）**：
  - **bit 33 `MetaXRAcousticGeometry.LateUpdate` 4 Hz 静态建筑节流**；
  - **bit 34 `SceneIk` 原生原地写回（P4-01b）**；
  - **bit 35 `LightManager::CullLights` 无状态 Cache-Line-0 快速过滤 + 两级软件预取**（100% 数学等价、彻底免疫 ABA 漏灯）；
  - **bit 36 PiP 高倍镜 `Camera::Cull` TLS 守卫 + 私有快照 20 Hz LOD 缓存**（变倍/移动 ≥0.5 m/交叉淡入 0 帧刷新）；
  - **可选画质取舍开关（默认全 `Vanilla` 零画质改动）**：`V25OpticShadowMode`、`V25GlobalShadowMode`、`V25ShadowCascadeMode`、`V25LootShadowMode`（`P3-08` 地面小件关阴影，排除尸体）。

### 2. 测量与诊断工具链（`v2.6`）
- **F8 报告 v3 + `profiler_history_v3.csv`**：`HookTier=Off` 自动省略全零表，移除误导性硬编码基线改为按地图 `MapBaselineNoAiMs`，支持 600 帧（~10 s）窗口，记录 `PluginVersion, ConfigHash, SpinUs, StealSpinPatch, IsoMode, VisibleAI, OpticActive, PlayerPos, PlayerYaw, P99Ms, SpinTotalUs`。
- **一键 WPR 抓包与分析工具**：双击 [WPR_Tool.bat](WPR_Tool.bat)（自动提权 + 开录/结束提示音 + 自定义 [tools/eft_cpu.wprp](tools/eft_cpu.wprp) 消除 23 秒 `.NET Rundown` 断栈尾巴 + [tools/EtlAnalyzer/](tools/EtlAnalyzer/) 自动生成 AI 直读 Markdown 报告，支持 Rust 原生 PDB 函数符号）。

---

## 安装方式（社区发布包）

1. 下载最新 Release 压缩包 `SPT-MultiCore-AI-v3.1.1-SPT5.0.0-EFT1.3.5.1.48982.zip`；
2. 将压缩包内的 `BepInEx` 文件夹直接解压覆盖到 **EscapeFromTarkov.exe 所在的游戏根目录**；
3. 确认以下文件就位：
   - `BepInEx\plugins\SPTMultiCoreAI\SPTMultiCoreAI.dll`
   - `BepInEx\plugins\SPTMultiCoreAI\SPTMultiCoreAI_Native.dll`
   - （可选 WPR 符号文件：`SPTMultiCoreAI.pdb`、`SPTMultiCoreAI_Native.pdb`）
4. 启动游戏即可生效，默认开启 `V3_Full` 全量零画质损失优化（日志显示 `43/43 hooks verified`）。

> **旧版本升级提示**：若此前使用过 `v2.x` 或 `v3.0.0-test`，建议删除旧 `BepInEx\config\com.spt.multicoreai.cfg` 重建，或在 `F12` 中将 `M1Stage` 改为 `V3_Full`、关闭 `V3MultiCoreBrainPool`/`V3AsyncBatchRaycast`、并将 `V31MainLodCache = true`（`0.50 m` / `66 ms`）。

---

## 历史实测基准（立交桥 `Shopping_Mall_Scripts` 30 AI 同机位四档热切）

> i7-11800H 8C/16T + RTX 3060 Laptop，**30 全活跃 AI**，`HookTier=Off`，32 秒内连续 `Insert` 热切四档：
> **`Off` 原版 `48.3 FPS (20.69 ms, 1% Low 41.6)` → `M1c` `65.7 FPS (15.22 ms)` → `M4_v1` `73.7 FPS (13.58 ms)` → `V2_Full` `86.2 FPS (11.60 ms, 1% Low 68.7)`**
> — 较原版提升 **`+78.4%`**，1% Low 提升 **`+65.1%`**，单帧耗时降低 **`-9.09 ms (-43.9%)`**；`v2.2.0` 长局达 **`96.0 FPS` / `1% Low 79.6`**。`v2.6.1` 在海关等重户外图上进一步释放主线程并消除 1.77 核空转，GPU 占用显著回升。

---

## 局内热键（`BepInEx\config\com.spt.multicoreai.cfg`）

| 快捷键 | 功能 |
| :--- | :--- |
| `Insert` | 在 `Off` → `M1c_FullM1` → `M4_v1` → `V2_Full` → `V3_Full` → `Off` 之间无损实时热切 |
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

## License

MIT + NO CLAUDE License (MITNC-1.0). 详见 [LICENSE](LICENSE)。
