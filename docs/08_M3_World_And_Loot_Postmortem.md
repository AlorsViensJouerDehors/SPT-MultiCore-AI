# M3-Scene 实验复盘、经验沉淀与新 M3（WPR 火焰图 + Rust 外科手术层）工程计划

> **实验日期**：2026-12-26  
> **测试环境**：Interchange（`Shopping_Mall_Scripts`），Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP）+ SPT `5.0.0`，i7-11800H (8C/16T) + RTX 3060 Laptop 6GB + 16GB RAM  
> **原始实测档案**：  
> - `logs/world_audit_Shopping_Mall_Scripts_20261226_023331.md`（新增刚体归属 + 灯光/体积光普查）  
> - `logs/profiler_M1_OFF_Detailed_Shopping_Mall_Scripts_20261226_023759.md`（商场原版基准）  
> - `logs/profiler_M1c_FullM1_AnimManualThrottle_Cull1_Detailed_Shopping_Mall_Scripts_20261226_023813.md`（商场纯 M1c）  
> - `logs/profiler_M3a_LootAndLayerCull_Cam1_Loot1_Detailed_Shopping_Mall_Scripts_20261226_023823.md`（商场 +M3a）  
> - `logs/profiler_M3b_FullM3_LB1_25_Lt1_Vl1_Detailed_Shopping_Mall_Scripts_20261226_023830.md`（商场 +M3b）

---

## 1. 立交桥商场同点位 4 档闭环实测账本（27–28 AI，`Detailed` 55/55 钩子）

| 档位 | 平均 FPS | 1% Low FPS | 平均帧耗时 | P95 耗时 | Brain | Body | ManagedAI | `RS.RenderStack` | 全部 World 槽 | 估算原生黑盒 | 相对原版 | 相对 `M1c` 净变化 |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| **`Off`（原版）** | `62.7` | `54.3` | **`15.95 ms`** | `17.52 ms` | `1.31 ms` | `2.05 ms` | `3.36 ms` | `0.61 ms` | `1.27 ms` | `5.19 ms` | — | — |
| **`M1c_FullM1`**（16核 + 无损 AI 躯体/动画 LOD） | **`83.4`** | **`69.0`** | **`11.99 ms`** | **`13.29 ms`** | `1.12 ms` | `1.34 ms` | `2.46 ms` | `0.56 ms` | `1.09 ms` | **`2.13 ms`** | **`-3.96 ms` (+33.0%)** | **基准** |
| **`M3a`**（相机 6 层剔除 + 596 散落物/471 阴影 + 400 小容器 + 尸体分轨 + 远距弹壳） | `82.9` | `63.6` | `12.06 ms` | `13.69 ms` | `1.12 ms` | `1.37 ms` | `2.48 ms` | `0.57 ms` | `1.12 ms` | `2.18 ms` | `-3.89 ms` | **`+0.07 ms`（零收益）** |
| **`M3b`**（`lodBias=1.25` + 1,426 盏灯距收紧） | `82.4` | `66.2` | `12.14 ms` | `13.58 ms` | `1.16 ms` | `1.31 ms` | `2.47 ms` | `0.56 ms` | `1.25 ms` | `2.27 ms` | `-3.81 ms` | **`+0.15 ms`（零收益）** |

> **硬件占用快照（MSI Afterburner 同步实拍）**：  
> - `M3b` 室外 `72 FPS`：`CPU 27% (4408 MHz, 38.0 W)`、`GPU 43% (1597 MHz, 52.9 W)`、`RAM 13.6 GB`  
> - `Off` 商场 `46–62 FPS`：`CPU 34% (4408 MHz, 38.4 W)`、`GPU 33% (1597 MHz, 48.2 W)`、`RAM 13.8 GB`  
> **铁证**：整机处于极其纯粹的 **单线程 CPU 瓶颈**（既非多核满载，也远未触及 RTX 3060 GPU 瓶颈）。

---

## 2. M2 与 M3-Scene 实验的 6 条高价值工程结论（全部已证伪/已查明）

尽管 M2 与 M3-Scene 实验版代码最终均**弃用并回退**，但这几轮实测彻底排除了大量误区，沉淀了 6 条硬核事实：

1. **为什么弃用 M2（大脑跳帧 + 异步视觉射线）**：
   - `BotOwner.UpdateManual` 跳帧导致 `45m+` AI 转身/警觉/开门按 `1/4` 速慢动作变呆滞，却仅省 `~0.6 ms`，完全得不偿失；
   - `M2c` 异步视觉射线在收紧防探头滞后阈值（`0.20s / 0.28m`）后命中率跌至 `3.4%`，收益归零。
2. **为什么弃用 M3-Scene（散落物/容器/相机层/灯光/`lodBias` 裁剪）**：
   - 隐藏 `596/622` 散落物（剥离 `471` 阴影）+ 隐藏 `400/615` 小容器 + 收紧主相机 6 层 `layerCullDistances` + `QualitySettings.lodBias = 1.25` + 收紧 `1,426/1,457` `CullingLightObject`，合计实测收益为 **`0.00 ms`**（`11.99 → 12.06 → 12.14 ms`）；
   - **根因**：立交桥场景活跃渲染器总量高达 `171,563` 个、阴影投射体 `91,030` 个（其中 `50,073` 为 `ShadowsOnly`），996 个散落物与小容器占比仅 **0.58%**，且立交桥 `615` 个 `LootableContainer` 本身 `TotalShadowCasters = 0`（原版就不投阴影）。
3. **EFT 1.3.5 `RenderStack` C# 脚本并非瓶颈**：
   - 替换旧版 0 调用死钩子后，实测全套 `RenderStack`（`EarlyUpdate + LateUpdate + OnCameraPreCull + OnCameraPreRender`）主线程总耗时仅 **`0.557 ms`**；其中 `VolumetricLighting + StencilShadows = 0.002 ms`、`Impostors + Details = 0.028 ms`、`Decals = 0.006 ms`。
4. **364 个醒着 `Rigidbody` 悬案彻底破案**：
   - 新增的刚体归属普查证实：`229 / 239` 个醒着刚体是活体 AI（`PlayerSuperior(Clone)`）骨骼上的 **`Kinematic` 刚体**（每人约 12 个），属于正常受击骨骼同步，非漏休眠垃圾。
5. **代码与玩法安全经验沉淀**：
   - `EFT.Interactive.Corpse` 继承自 `EFT.Interactive.LootItem`（同时出现在 `GameWorld.LootItems`），任何散落物处理都必须分轨排除尸体；
   - 实战中换装备/受击后出现第一人称第三人称装备穿模；由于 M3-Scene 已被证实零收益，已**彻底移除 `WorldLod/` 与 `RenderStack` 钩子**，代码与已部署 DLL 完全回退至零副作用的纯净 **`M1c_FullM1`（`HookTier = Off`）** 生产版本。
6. **核心瓶颈已 100% 锁定到 `~8.45 ms` 原生黑盒**：
   - 在 `M1c_FullM1` 下，全游戏所有已挂钩 C# 脚本（AI 大脑 `1.12 ms` + AI 躯体 `1.34 ms` + 主角/RenderStack/音频/相机/裁剪 `1.09 ms`）合计仅 **`3.55 ms`**；
   - **剩余整整 `8.45 ms`（占整帧 70.5%！）全部位于高层 C# Profiler 不可见的原生 C++ 执行栈内**（`UnityPlayer.dll` 渲染/裁剪/D3D11 提交/PhysX 或未挂钩的 `GameAssembly.dll` 高频热函数）。**靠猜高层对象裁剪的时代正式结束，下一步必须直接开原生 CPU 火焰图定位真凶。**

---

## 3. 更新后的工程路线图：纯净生产底座 + 新 M3（WPR 原生火焰图与外科手术层）

### 当前生产基线（已回退并部署就绪）
- **默认生产版本**：**`M1c_FullM1` + `HookTier = Off`**（零 Profiler Harmony 钩子开销、零 AI 大脑降频、零场景/相机副作用、`Insert` 键干净切换 `Off ↔ M1c_FullM1`）。
- **核心已兑现收益**：立交桥 27–30 全活跃 AI 下稳定砍掉 **`-4.0 ~ -10.6 ms`**（`41.4 → 73.8~83.4 FPS` 含 Detailed 钩子，零钩子纯净模式预期更高），1% Low 大幅抬升，AI 保持 100% 满血智商与反应速度，天然兼容未来 SAIN SPT 5.0。

### 新 M3（原 M4 前置）：WPR 5 秒原生 CPU 火焰图 → 定向反编译 → 轻量 Rust 原生 Inline Hook 外科手术层

```mermaid
flowchart LR
    A["Phase 3.1: 立交桥商场 5 秒 WPR 采样<br/>(M1c_FullM1 + HookTier=Off 纯净环境)"] --> B["Phase 3.2: 离线解析 .etl 火焰图<br/>锁定主线程 & 渲染线程 Top 15 原生热点"]
    B --> C{"热点归属判决"}
    C -- "GameAssembly.dll 高频热函数<br/>(每帧数千~上万次调用)" --> D["Phase 3.3A: 定向 3 秒反汇编/反编译<br/>→ 轻量级 Rust 原生 DLL Inline Hook 替换"]
    C -- "UnityPlayer.dll 引擎热路径<br/>(Cull/Shadow/Animator/PhysX/D3D11)" --> E["Phase 3.3B: 查明喂给引擎的真实源头<br/>→ 精准剪枝输入源或多线程/批处理绕行"]
    C -- "纯 DX11/渲染线程硬天花板<br/>(无可切冗余)" --> F["Phase 3.3C: 诚实量化理论极限<br/>封版 v1.0 稳定版并归档"]
```

#### Phase 3.1：WPR 录制规范（确保 `.etl` 带完整调用栈与可解析符号）
在立交桥商场中心（`M1c_FullM1` + `HookTier = Off`，25–30 活跃 AI，站在高负载视景稳定 5–10 秒）使用 Windows Performance Recorder (`wpr.exe` / WPR UI) 录制：
1. **必选 Profile**：勾选 **`CPU usage`（CPU 使用率，包含 Sampled Profile + Stack Walk）**，即可捕获 1 kHz 原生调用栈采样（无需勾选海量磁盘/网络/堆分配，避免 16 GB 内存下 `.etl` 体积暴涨）；
2. **录制时长**：进入稳定高负载视景后仅录 **`8 ~ 12 秒`** 即停（覆盖 ~700–1,000 帧，样本量极充足且 `.etl` 体积控制在 `100 ~ 300 MB` 内，解析极快）；
3. **保存路径**：保存至 `d:\TKF\Client.1.3.5.1.48982\SPT-MultiCore-AI\logs\`（例如 `interchange_mall_m1c.etl`，已被 `.gitignore` 忽略，不会污染 Git 仓库）；
4. **切忌事项**：录制期间保持 `HookTier = Off`（排除 Harmony trampoline 干扰），不要切屏或开关菜单，尽量记录当时的 FPS、CPU% 与 GPU%。

#### Phase 3.2：火焰图解析与热点拆解
拿到 `.etl` 后：
- 按线程拆分 `EscapeFromTarkov.exe` 的 **Unity Main Thread** 与 **UnityGfxDeviceWorker (RenderThread)** 与 **Job Workers**；
- 将 `GameAssembly.dll+0xRVA` 地址直接通过我们的 `SymbolInspector` + `global-metadata.dat` 还原为**精确到类与方法名的真实函数排行榜**；
- 对 `UnityPlayer.dll` 地址结合 Unity `6000.5.7f1` 公开符号服务器还原原生引擎函数名（精确分辨是 `CullScene`、`ShadowCull`、`PrepareShadows`、`GfxDeviceD3D11`、`PhysX` 还是 `Boehm GC`）。

#### Phase 3.3：按证据精准动刀（Rust 原生伴侣 DLL 准入标准）
- **仅当**火焰图证实存在 **单个或少数几个高占比原生热函数（主线程耗时 `≥ 1.5 ms` 且每帧调用数百～上万次）** 时，才引入轻量级 **Rust 原生伴侣 DLL（`SPTMultiCoreAI.Native.dll`，基于 MinHook / `retour-rs` Inline Hook + SIMD / `rayon`）**，消除 `C++ ↔ Il2CppInterop ↔ .NET` 托管过桥开销；
- 若瓶颈实为低频高层输入源问题，继续在 C# `.NET 10` 插件内轻量切除；
- 若实测已抵近 Unity 6 + D3D11 单线程提交硬上限，则直接给出诚实的上限报告并封版 `v1.0.0`。
