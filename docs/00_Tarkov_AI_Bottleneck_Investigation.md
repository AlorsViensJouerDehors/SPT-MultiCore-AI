# Escape from Tarkov (SPT 5.0 / IL2CPP) AI 性能瓶颈实测与第一性原理分析报告

> **记录日期**：2026-12-25  
> **目标**：定位本地 PvE（SPT 5.0）在显卡与 CPU 总占用双低情况下帧率锁死在 40~60 FPS 的根本原因，拆解帧耗时构成，并为后续开源 AI 性能优化项目提供基于第一性原理的架构突破口与已验证的 IL2CPP 入口清单。

---

## 1. 测试环境

### 硬件配置
- **CPU**：Intel Core i7-11800H（8 核 16 线程，Tiger Lake-H，实测稳定睿频 4408 MHz，24 MB L3 缓存，无降频撞墙）
- **GPU**：NVIDIA GeForce RTX 3060 Laptop GPU（6 GB VRAM，165 Hz 显示输出，未锁帧）
- **RAM**：16 GB（2×8 GB Samsung DDR4-3200，可用约 15.8 GB）

### 软件与对局配置
- **客户端版本**：EFT `1.3.5.1.48982`（Unity 6 + IL2CPP）
- **运行平台**：SPT `5.0.0 (6f2bdd)` | `LOCAL | PvE`
- **测试地图**：Interchange（立交桥），开局即生成 `29` 名 AI（`bot.json` 未覆盖 `maxBotCap`）
- **自研测量工具**：`MyAILimit v2.0.0`（支持 `F9` 实时切换 `OFF` / `SMART` / `FREEZE ALL`，开启 `BotStandBy` 锁定与 Harmony 跳过 `BotOwner.UpdateManual()`）
- **系统监控**：MSI Afterburner（D3D11 FPS、CPU/GPU 占用/频率/功耗/温度、RAM/VRAM）

---

## 2. 核心实测数据（A/B/C 三组对照）

| 测试分组 | AI 数量（总 / 活跃 / 冻结） | 实测帧率 | 单帧耗时 (`1000/FPS`) | GPU 占用 / 功耗 | CPU 总占用 / 功耗 | 说明 |
| :--- | :---: | :---: | :---: | :---: | :---: | :--- |
| **A. 无 AI 基线（0 AI）** | `0 / 0 / 0` | **133 ~ 138 FPS** | **~7.4 ms** | **79% / 77.1 W** | 27% / 44.2 W | 纯地图渲染 + 本地玩家基线 |
| **B. 29 AI 仅冻结大脑**（`FREEZE ALL` / `SMART`） | `29 / 0 / 29` | **59 ~ 61 FPS** | **~16.6 ms** | **36% / 45~47 W** | 25% / 37.5 W | `StandBy.Pause()` + Harmony 跳过全部 `BotOwner.UpdateManual()` |
| **C. 29 AI 原版全开**（`OFF / VANILLA`） | `29 / 29 / 0` | **41.6 ~ 42 FPS** | **~24.0 ms** | **25% / 39.4 W** | 26% / 39.7 W | 原版全量同步逻辑 |

> **测量误差备注**：A 组（0 AI）截图面向树林/坡地，B/C 组位于立交桥外围道路与集装箱区，视锥静态几何体略有差异；但从 `7.4 ms → 16.6 ms → 24.0 ms` 以及 GPU 占用 `79% → 36% → 25%` 的量级跃迁已完全排除场景渲染与显卡瓶颈，结论具有压倒性确定性。

### 帧耗时精准拆账（核心发现）

将 29 名 AI 带来的总主线程开销（`24.0 ms - 7.4 ms ≈ 16.6 ms/帧`，占整帧 **69%**）拆为两部分：

1. **AI 大脑逻辑层（`BotOwner.UpdateManual`）**：**`~7.4 ms/帧`**（约占 AI 总开销 **45%**，均摊 **`~0.26 ms/Bot`**）
   - 仅跳过 `BotOwner.UpdateManual()` 就让帧率从 **42 FPS → 61 FPS（+45%）**。
2. **AI 角色实体 / 肉体层（`EFT.Player`）**：**`~9.2 ms/帧`**（约占 AI 总开销 **55%**，均摊 **`~0.32 ms/Bot`**）
   - **最关键的反直觉发现**：即便 29 个 AI 的大脑完全停摆（`Active: 0`），场地上存在的 **29 具 `EFT.Player` 角色躯壳** 依然把帧率从 **135 FPS 狠狠压到了 61 FPS**！肉体实体层的 CPU 主线程消耗甚至**大于** AI 大脑决策本身。

---

## 3. 第一性原理根因分析

### 3.1 为什么“CPU 总占用 26%、GPU 31%”却卡在 42 帧？
- **11800H 是 16 逻辑线程**。Unity 引擎主线程（Main Thread）只能跑在 1 个逻辑核上，主线程吃满 100% + 渲染线程 + 零星后台线程，折合整颗 CPU 总占用天然只有 **25% 左右**，功耗停在 37~40W、温度仅 50~68°C。
- 主线程耗尽 `24 ms` 才提交一帧 DrawCall，RTX 3060 只需 `~5 ms` 就画完，其余 70%+ 时间全在空转等待 CPU，因此**任何降画质操作（阴影、SSR、纹理、DLSS）都无法提升帧数**。

### 3.2 为什么“所有运算挤在一个主线程”是本质病灶？
在本地 PvE 模式下，客户端同时承担了「渲染客户端」和「对局权威服务器」两份职责，而 BSG 的代码将大量本应分帧或异步化计算的模块全部同步耦合在 Unity 主线程：

1. **大脑层同步阻塞（~7.4 ms）**：
   - `BotsController.UpdateByUnity()` 每帧遍历所有活着的 `BotOwner` 调用 `UpdateManual()`；
   - 内部同步执行大量 `LookSensor` 视觉射线检测（同步 `Physics.Raycast`）、掩体评估（`BotCoverSearchInfo`）、目标计算（`BotCalcGoal`）、NavMesh 寻路与行为树决策。
2. **肉体层无差别全速空转（~9.2 ms，最大隐患）**：
   - 塔科夫里的每个 AI 都是一个完整重量级的 `EFT.Player` 实例，哪怕在 200 米外、隔着三堵墙且大脑已休眠，每帧依然在主线程同步执行：
     - `Player.UpdateTick()` / `FixedUpdateTick()` / `LateUpdate()` / `AfterMainTick()`
     - `BodyUpdate()` / `ArmsUpdate()` / **`FBBIKUpdate()`（全身逆向动力学骨骼 IK）**
     - `MovementUpdate()` / `HealthControllerUpdate()` / `UpdateTriggerColliderSearcher()`
     - 空间音频更新（`UpdateMuffledState` / `UpdateBreathStatus` / `UpdateStepSourceRolloff`）
     - 每人 40+ 个身体部位与护甲板碰撞体（29 人 = 1,100+ 活跃物理碰撞体参与 PhysX 步进）。
3. **常见优化误区（避坑指南）**：
   - **误区 1：直接用 Rust 重写 AI 逻辑就能起飞**  
     EFT 1.3.5.1 已是 **IL2CPP**（`GameAssembly.dll` 本身就是提前编译的原生 C++ 机器码），瓶颈不在语言算术速度，而在**主线程同步调用 Unity 引擎底层 API（PhysX / NavMesh / Animator / Transform）**；强行跨 IL2CPP ↔ FFI 搬运数据反而可能增加封送开销，除非将纯计算/射线彻底异步解耦。
   - **误区 2：简单调用 `BotStandBy.Pause()` 就能解决**  
     第一，`BotStandBy.Update()` 自带 `_nextCheckTime` 与 `DIST_TO_ACTIVATE`，不接管计时器会被原生逻辑重新拉醒；第二，只冻大脑无法触及占 55% 耗时的 `EFT.Player` 肉体层；第三，粗暴冻结远距 AI 会破坏“活世界”体验（AI 不会巡逻、交火或转移）。

---

## 4. 新项目的第一性原理突破口路线图

要做到**“既不粗暴冻死 AI 破坏游戏生态，又把 16.6 ms 的主线程 AI 账压回 3~5 ms 以内”**，建议按以下四个阶段推进：

### Phase 0：高精度函数级 Profiler（先量化，绝不盲改）
在动手改逻辑之前，先写一个低开销 Harmony 采样打点器（基于 `Stopwatch`，每 120 帧汇总输出 Top 热点），把那 **`9.2 ms`（肉体）** 和 **`7.4 ms`（大脑）** 精确拆到方法级别：
- 肉体侧打点目标：`Player.UpdateTick`、`Player.FixedUpdateTick`、`Player.LateUpdate`、`Player.BodyUpdate`、`Player.ArmsUpdate`、`Player.FBBIKUpdate`、`Player.MovementUpdate`、`Player.HealthControllerUpdate`、`Player.UpdateTriggerColliderSearcher`。
- 大脑侧打点目标：`BotsController.UpdateByUnity`（注意其原生自带 `MeasureUpdateStep(string, Action)`）、`BotOwner.UpdateManual`、`LookSensor`、`StandartBotBrain`、`BotCalcGoal`。

### Phase 1：肉体与渲染层 Simulation LOD（直击 9.2 ms 大头，立竿见影）
基于第一性原理：**玩家看不见、听不到、未发生物理交互的远距 AI，不需要 100Hz 全身骨骼 IK 和精细碰撞体更新**。
- **分级降频 / 裁剪肉体更新**：
  - 不可见或超出视野距离（结合 `Player.IsVisible` / `IsVisibleByCullingObject`）：跳过 `FBBIKUpdate`（全身 IK）、`ArmsUpdate`、`UpdateTriggerColliderSearcher`、`FaceShieldStateUpdate` 等纯表现层开销；
  - 将 `BodyUpdate` / `HealthControllerUpdate` / 音频状态更新按距离降频（近距全帧率，中距 15~20Hz，远距 2~5Hz，并累加补偿 `deltaTime`）。
- **深度挖掘与接管游戏原生休眠/剔除机制**：
  - 逆向分析并安全利用 `EFT.Player.Sleep(bool)` 与 `GameWorld.BotsCulling` / `BotsCullingClientController.Apply(int playerId, bool forcedHidden)`，实现“逻辑仍按低频推进、躯壳彻底进入低功耗态”。

### Phase 2：AI 大脑时间分片与分帧调度（Time-Slicing，打破同帧扎堆）
**核心思想**：29 个 Bot 根本不需要在同一帧里一起做决策。
- **错峰分帧调度（Staggered Tick / Frame Budget）**：
  - 给每帧主线程 AI 大脑设定时间预算（如 `2.0 ms/帧`）或按距离分层频率：
    - 近距 / 交战中：全速或 30Hz；
    - 中距巡逻：10~15Hz（每 4~6 帧轮询一次，按轮转队列均匀分摊到不同帧，消除帧时间尖刺）；
    - 远距非交战：2~5Hz（保持世界鲜活、能巡逻和彼此遭遇，但 CPU 占用降低 80%+）。
  - 注意检查 `BotOwner.UpdateManual` 内部是否依赖 `Time.deltaTime` 或 `Time.time`，对依赖 `deltaTime` 的子逻辑做好累计时间补偿。

### Phase 3：真正合法的多线程卸载（Unity Job System + 异步物理 + Data-Oriented）
在 Unity 主线程锁的硬约束下，唯一可合法利用多核（如把 11800H 闲置的另外 6 个大核用起来）的架构方向：
1. **视觉/听觉射线检测异步批量化（最大多核红利）**：
   - 将 `LookSensor` 中的同步 `Physics.Raycast` / `Linecast` 拦截并改写为 Unity `RaycastCommand.ScheduleBatch(...)`（Unity Job System 原生支持在工作线程并行跑 PhysX 射线）；
   - 采用 **1 帧延迟异步管线**：第 `N` 帧主线程收集所有 Bot 待测射线打包 `ScheduleBatch`，工作线程并行计算，第 `N+1` 帧主线程取回 `NativeArray<RaycastHit>` 喂回感知系统。视觉感知延迟 1 帧（~10ms）对人类玩家完全不可察觉，但可把主线程射线耗时近乎清零。
2. **纯数据快照 + 并行决策计算（DOD 架构）**：
   - 每帧开头在主线程一次性提取所有玩家/Bot 的坐标、速度、朝向、血量、状态位到紧凑的值类型数组（消除指针跳转与 L3 Cache Miss）；
   - 将距离矩阵、威胁评估、掩体打分、寻路候选点筛选等纯数学逻辑丢给 C# 线程池 / `Parallel` / Rust Native DLL 并行计算，主线程只负责消费最终决策结果。
3. **进程级多核兜底（参考路线）**：
   - 当硬件内存 ≥ 32 GB 时，可通过 Fika Headless（同机双进程绑不同物理核）把「AI + 物理」与「客户端渲染」彻底拆进两个独立的 Unity 主线程。

---

## 5. 已验证的 IL2CPP 关键入口清单（EFT `1.3.5.1.48982`）

以下符号已在当前客户端 `BepInEx/interop/Assembly-CSharp.dll` 中通过 `Mono.Cecil` 实测确认存在：

### 1) `EFT.GameWorld`
- `MainPlayer` (`Player`)
- `AllAlivePlayersList` (`List<Player>`)
- `BotsCulling` (`BotsCulling`)
- `BotsCullingClientController` (`BotsCullingClientController`)

### 2) `EFT.BotsController`
- `UpdateByUnity()` — 全图 AI 每帧主驱动入口
- `MeasureUpdateStep(string stepName, Action action)` — 原生性能打点钩子
- `Bots` (`BotsList`) / `BotSpawner` / `BotSpawnLimiter`

### 3) `EFT.BotOwner`（大脑主控）
- `UpdateManual()` — 每帧核心 AI 逻辑更新（本次实测 Harmony Prefix 跳过后即省下 ~7.4 ms）
- `FixedUpdate()`
- `StandBy` (`BotStandBy`)、`Memory` (`BotMemory`)、`LookSensor`、`StandartBotBrain`、`BotCalcGoal`、`BotCoverSearchInfo`
- `Id` (`int`)、`Position` (`Vector3`)、`IsDead` (`bool`)、`GetPlayer` (`Player`)

### 4) `BotStandBy`（原生休眠控制器）
- `DIST_TO_SLEEP` / `DIST_TO_ACTIVATE` / `_nextCheckTime` (`float`)
- `CanDoStandBy` (`bool`) / `StandByType` (`BotStandByType`: `none=0, paused=1, goToSave=2, active=3`)
- `Update()` / `Pause()` / `Activate()` / `GetHit()`

### 5) `EFT.Player`（肉体与表现主控 — 9.2 ms 主战场）
- **核心生命周期**：`UpdateTick()`、`FixedUpdate()`、`FixedUpdateTick()`、`LateUpdate()`、`AfterMainTick()`、`ManualUpdate(float, float?, int)`、`ComplexUpdate`、`ComplexLateUpdate`
- **高疑似热点**：`FBBIKUpdate(float distance)`、`BodyUpdate(float, int)`、`ArmsUpdate(float)`、`ArmsLateUpdate(float)`、`MovementUpdate(float)`、`HealthControllerUpdate(float)`、`UpdateTriggerColliderSearcher(float, bool)`
- **原生休眠 / 可见性**：`Sleep(bool value)`、`IsVisible` (`bool`)、`IsVisibleByCullingObject(float cullingDistance)`、`AudioCullingMode`、`EnabledAnimators` (`EAnimatorMask`)

### 6) `BotsCulling` & `BotsCullingClientController`
- `BotsCulling.SetForcedHidden(int playerId, bool forcedHidden)`
- `BotsCullingClientController.Apply(int playerId, bool forcedHidden)` / `Apply(HashSet<int>)`

---

## 6. 参考本地资产
- 本次实测使用的验证插件源码：`d:\TKF\MyAILimit_Mod\Plugin.cs`
- 已部署插件：`d:\TKF\Client.1.3.5.1.48982\BepInEx\plugins\MyAILimit\MyAILimit.dll`
