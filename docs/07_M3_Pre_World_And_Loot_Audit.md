# M3-Pre 实测档案：立交桥 0-AI 底座、散落物资普查、AI 呆滞复盘与 M3/M4 蓝图

> **采集日期**：2026-12-26  
> **测试环境**：Interchange（`Shopping_Mall_Scripts`），Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP）+ SPT `5.0.0`，i7-11800H (8C/16T) + RTX 3060 Laptop 6GB + 16GB RAM  
> **原始采样档案**：  
> - 0-AI 室外世界体检：`logs/world_audit_Shopping_Mall_Scripts_20261226_013420.md`  
> - 0-AI 120 帧 Profiler 账本：`logs/profiler_M2c_FullM2_S4_BodyDt_AsyncVis_Detailed_Shopping_Mall_Scripts_20261226_013525.md`  
> - 27-AI 商场核心区世界体检：`logs/world_audit_Shopping_Mall_Scripts_20261226_014228.md`  
> - 27-AI 商场核心区 Profiler 账本：`logs/profiler_M2c_FullM2_S4_BodyDt_AsyncVis_Detailed_Shopping_Mall_Scripts_20261226_014214.md`、`..._014224.md`  
> - 同点位室内对比日志：`BepInEx/LogOutput.log`（第 9560–9710 行）

---

## 1. 实机闭环核心账本（0-AI vs 27–29 AI，室外 vs 商场室内）

| 场景 / 条件（`Detailed` 57 钩子全开） | 平均 FPS | 1% Low FPS | 平均帧耗时 | `ManagedAI` | `World(11槽)` | 估算原生黑盒 | 关键观察 |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :--- |
| **0-AI 室外/空旷位**（`01:35:25`） | **`151.1`** | `100.6` | **`6.62 ms`** | `0.07 ms` | `0.66 ms` | `-0.85 ms` | 跑动稳态 `122~138 FPS`（`7.24~8.19 ms`），`MainPlayer=0.49 ms` |
| **28-AI 室外边缘 + `FreezeAll`**（`Log:9561`） | `115.6~117.0` | `89~100` | `8.55~8.65 ms` | `0.65 ms` | `0.57 ms` | `0.50~0.60 ms` | 室外场景底噪极低 |
| **27-AI 商场偏静视角 + `M2c`**（`01:42:14`） | **`96.9`** | **`78.5`** | **`10.32 ms`** | `1.45 ms` | `0.64 ms` | `1.47 ms` | 27 AI 全活跃且 `Detailed` 57 钩子全开 |
| **27-AI 商场主视景 + `M2c`**（`01:42:24`） | **`86.0`** | **`70.8`** | **`11.63 ms`** | `1.53 ms` | `0.74 ms` | `2.70 ms` | 视角转向商场内景后，黑盒单方面上涨 `+1.23 ms` |
| **29-AI 商场核心交战区 + `M2c`（`MyAILimit=Off`）**（`Log:9661/9690`） | `71.5~73.6` | `60.3~61.1` | `13.58~13.98 ms` | `2.14~2.46 ms` | `0.70~0.76 ms` | `3.72~4.44 ms` | 原版基准此处为 `41.4 FPS (24.13 ms)` |
| **同点位 + `MyAILimit=Smart`**（`Log:9668`） | `77.8~79.8` | `58.4~68.2` | `12.53~12.85 ms` | `1.55~1.63 ms` | `0.66~0.72 ms` | `3.58~3.84 ms` | 仅比全活跃再省 `-1.1 ms` |
| **同点位 + `MyAILimit=FreezeAll`**（`Log:9682`） | `78.8~83.8` | `62.8~69.8` | `11.93~12.69 ms` | `1.32~1.35 ms` | `0.68~0.73 ms` | **`3.17~3.94 ms`** | **铁证：即使室内 29 AI 全冻死，帧耗时仍高达 `12 ms`，室内场景本身比室外多吃 `+3.5 ~ 4.5 ms`！** |

### 关键架构发现：EFT 1.3.5 (Unity 6) 已全面切换至 `RenderStackStructure` (`RS`)
- 本轮挂钩的旧时代渲染/天空/后处理槽位（`GPUCullingManager.LateUpdate`、`VolumetricLightRenderer`、`TOD_Sky`、`TODSkySimple`、`WeatherControllerMono`、`PrismEffects.OnRenderImage`）全部实测为 **`0.0 calls/frame`（`0.000 ms`）**。
- `Main Camera` 为 **`FPS Camera RS`**，由 **`RenderStackEarlyUpdate.Update()` → `RenderStackStructure.Core.RenderStack.EarlyUpdate()`** 与 `RenderStackStructure.*`（`VolumetricLight`、`Impostor`、`StaticDeferredDecal`、`AmbientLight`）驱动。
- 0-AI 状态下全部已挂钩托管脚本（`MainPlayer 0.49 ms` + `Camera 0.08 ms` + `Audio 0.07 ms`）总计仅 **`0.66 ms`**，其余 **`6.0 ~ 10.0 ms`**（室外 `6.0 ms`、商场中心 `9.5~10.5 ms`）几乎 100% 消耗在 **Unity C++ 场景裁剪、阴影投射、光照/体积光与 `RenderStackStructure` 渲染提交管线**。

---

## 2. AI 呆滞复盘与战略纠偏决定（已生效）

### 2.1 根因复盘
1. **M2a `BotOwner.UpdateManual()` 跳帧导致 1/4 速慢动作**：
   - `BotOwner.UpdateManual()` 内部包含 `BotMemory.ManualUpdate(Time.deltaTime)`、`BotHeadData.ManualUpdate()`、`BotMover.MovePlayer()`、`BotDoorOpener.ManualUpdate()` 与 `BotOwner.CalcGoal()`，均按真实 `Time.deltaTime` 积分。
   - 在 `>= 45m` 跳过 3/4 帧时，立交桥长走廊中大量 `45~100m` AI 的转身、警觉计时、开门与目标切换均降至 **1/4 速度**，造成明显“AI 呆滞”体感；而 M2a 实测仅节省约 `0.6 ms`，收益远不抵智商损伤。
2. **M2c 异步视觉射线在严格防呆阈值下失去性价比**：
   - 修正探头滞后（被遮挡缓存收窄至 `0.20s / 0.28m` + 驱逐单射线陈旧缓存 + CQB 同步圈扩至 `22m`）后，缓存命中率从 `96.0%` 跌至 **`3.4%`（`212 / 6,199`）**，批处理调度收益几乎归零。

### 2.2 最终决策（用户确认并已落地）
- **彻底取消默认的中近距 AI 大脑/躯体跳帧（`M2aEnable = false`、`M2bEnable = false`、`M2cEnable = false`）**，生产默认档位回归 **`M1c_FullM1`**（100% 满帧原版大脑、视野、听觉与移动 + 无损 16 核解锁 + 无损双视锥骨骼/动画/IK/`VisualPass` LOD，独砍 `-10.6 ms` 且零呆滞、天然兼容未来 SAIN SPT 5.0）；
- **不内置粗暴冻结 AI 的 StandBy 独立开关**，坚持不破坏活世界的核心原则；
- **已删除半成品 `MyAILimit` 插件及残留配置**（`BepInEx/plugins/MyAILimit`、`com.local.myailimit.cfg*`），现由 `SPT-MultiCore-AI` 独立负责全局优化。

---

## 3. 实测挖出的 4 座立交桥 0-AI 场景超级屎山

| 编号 | 瓶颈对象 | 实测数据（`world_audit`） | 性能杀伤机理 |
| :-: | :--- | :--- | :--- |
| **#1** | **主相机 `OcclusionCulling=False` + 32 图层全写死 `1000m` + `lodBias=2.00`** | `FPS Camera RS`: `OcclusionCulling=False`；`Loot=1000m`、`Shells=1000m`、`Interactive=1000m`、`Deadbody=1000m`、`Grass=1000m`、`Foliage=1000m`；`lodBias=2.00`、`ShadowDist=35.6~40.0m` | Unity C++ 视锥与阴影裁剪每帧被迫评估 **1 公里内**的螺丝、弹壳、草丛、容器与尸体；同时 `lodBias=2.00` 强迫全图 **`61,106` 个 `LODGroup`** 在 2 倍距离上死扛高模网格。 |
| **#2** | **全图 `641` 个散落物资 100% 未注册剔除 + `664` 个远距阴影投射器** | `GameWorld.LootItems = 641`（`1,635` 个活跃 Renderer、`642` 个 `LODGroup`、`638` 个活跃 `BoxCollider`）：**`CullingObject == null` 为 `641 / 641`（100% 未剔除！）**；`500/641` 在 `>150m` 外；**`671` 个阴影投射器中 `664` 个（99%）在 `>40m` 外** | 所有散落物资均自带原生 `_renderers`、`_renderersShadowCastingMode`、`TryDisableShadow()`、`RestoreShadows()`、`MakeVisible(bool)`，却未接入任何 `DisablerCullingObject`，远距持续提交渲染与动态阴影评估。 |
| **#3** | **海量阴影投射体 + 1,468 盏活跃灯光 + 744 体积光（`RenderStackStructure` 室内 `+3.5~4.5 ms` 大头）** | 全图 Renderer **`178,130 ~ 189,996`**（室外活跃 `171,008` / 室内活跃 `59,503`）；活跃阴影投射体 **`53,431 ~ 90,338`**（其中 **`~50,000` 为 `ShadowsOnly`**）；启用灯光 **`1,468`**（`Point=636, Spot=831`）+ **`1,456` 个 `CullingLightObject`** + **`744` 个 `VolumetricLight`** + **`1,503` 个 `StaticDeferredDecal`** + **`13,520` 个 `Impostor`** + **`39,338` 个 `TreeWind`** | 离线已查明 `CullingLightObject` 原生具备 `_fadeStartDistance` / `_fadeEndDistance` / `CacheLightSqrDistances()` / `_cullShadowsByDistance` / `_volumetricLight` / `SetVisibility(bool)`；室内走近商区时海量灯光、体积光与阴影体集中触发 `RenderStackStructure` 主线程与渲染线程高负载。 |
| **#4** | **364 个未休眠 `Rigidbody` + 3GB Boehm GC 周期顿卡** | 0-AI 仅 `23` 个未休眠刚体，27-AI 战斗后暴涨至 **`364 / 383` 个未休眠刚体**；`IL2CPP Boehm` 堆达 `2,803 / 2,999 MB`（`isIncremental=True, slice=3ms`），连 0-AI 都出现偶发 `1% Low 2.6 FPS` 顿卡 | 需在 M3b 中识别这 340+ 醒着刚体的来源（如 `PhysicsExtensions+ColliderSync` 819 实例或布娃娃/掉落物），并评估增量 GC 时间片调优。 |

---

## 4. 下一步工程蓝图（M3a → M3b → M4）

### M3a — 散落物资双视锥/距离 LOD + 主相机原生球形分图层剔除（零 AI 副作用、100% 拾取/狙击无损）
1. **主相机原生 C++ 球形分图层剔除（`FPS Camera RS` 专属，绝不动 `GameplayCameraOptic` 高倍镜相机）**：
   - 记录原版 `layerCullDistances` 与 `layerCullSpherical` 以便切 `Off` 瞬间无损还原；
   - 按图层收紧原生 `layerCullDistances` 并启用 `layerCullSpherical = true`：例如 `Loot = 55m`、`Shells = 25m`、`Interactive = 90m`、`Deadbody = 110m`、`Grass = 90m`（全部可配），以 **0.000 ms CPU 成本**在 Unity C++ 裁剪层直接拦截 1 公里外无效小物件。
2. **散落物资（`GameWorld.LootItems`）低频错峰距离与阴影裁剪（每 0.25~0.5s 分片扫描或 `.NET 10` 后台距离筛查）**：
   - **`> 18m` 剥离动态阴影**：调用原生 `TryDisableShadow()`（或保存原值置 `ShadowCastingMode.Off`），瞬间消灭 `664 / 671` 个远距散落物阴影投射器；走近 `< 18m` 原样 `RestoreShadows()`；
   - **`> 55m` 且不在高倍镜视锥内隐藏渲染**：对非任务关键散落物调用 `MakeVisible(false)`（或 `forceRenderingOff = true`），**绝不禁用 `BoundCollider` 于拾取范围内**，走近或开高倍镜 0 帧恢复可见；
   - **切 `Off` 或离局 100% 无损还原**全部散落物阴影与可见性。

### M3b — 室内 `RenderStackStructure` `+3.5 ~ 4.5 ms` 大头专项攻坚
1. **离线深挖 `RenderStackStructure` 所在程序集**（`RenderStack.EarlyUpdate`、`VolumetricLight`、`Impostor`、`StaticDeferredDecal`），并定位 27-AI 时暴涨的 **`364` 个未休眠 `Rigidbody`** 真身；
2. **`CullingLightObject`（1,456 盏）与 `VolumetricLight`（744 个）距离衰减收紧**：利用 `CullingLightObject` 原生 `_fadeStartDistance` / `_fadeEndDistance` / `CacheLightSqrDistances()` 与 `_volumetricLight` 控制远距非阴影装饰点光/体积光，在视觉保真的前提下压低商场室内 Deferred 光照与体积光主线程提交压力；
3. **动态/可配置 `QualitySettings.lodBias` 调优（针对 `61,106` 个 `LODGroup`）与远距非必要静态阴影裁剪**：A/B 实测 `lodBias`（如 `2.0 → 1.25 / 1.5`）及远距微小物/草木阴影投射对商场 `12 ms` 底座的净回收毫秒数，严格保留每一项的单变量对比与 `Off` 无损还原。

### M4 — 远期拓展：原生 CPU 火焰图定位 + 轻量级 Rust 原生 Inline Hook 外科手术层（按需）
- **定位方法**：绝不盲目全量静态反编译；在 M3 完成后，若仍存在无法靠高层剪枝消除的原生 C++ 热点，使用 **Windows WPR / PerfView** 或 **Intel VTune** 录制 5 秒局内原生 CPU 火焰图，精确锁定每帧调用数千～上万次的 `GameAssembly.dll` / 引擎底层热点函数；
- **实施形态**：仅对实测高收益的超热原生函数定向反编译（几秒即可看清），并构建轻量级 **Rust 原生伴侣 DLL（`SPTMultiCoreAI.Native.dll`，基于 MinHook/Detour Inline Hook）**，彻底消除 `C++ ↔ Il2CppInterop ↔ .NET` 托管过桥开销，实现零 GC、零封送的精准底层切除。
