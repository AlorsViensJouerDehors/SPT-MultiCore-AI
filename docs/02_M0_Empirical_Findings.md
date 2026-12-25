# M0 实机实证报告与 M1 架构重校准（Interchange 30 AI）

> **采集日期**：2026-12-25  
> **目标平台**：Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP）+ SPT `5.0.0` + BepInEx `6.0.0-be.94` (`.NET 10.0.16`)  
> **测试硬件**：Intel Core i7-11800H (8C16T) / RTX 3060 Laptop 6GB / 16 GB RAM  
> **测试场景**：Interchange（`Shopping_Mall_Scripts`），30 名全活跃 AI（`MyAILimit = OFF`），`SPT-MultiCore-AI v0.1.0` (`HookTier = Detailed`, `29/29` hooks)

---

## 1. 闭环耗时总账（112 帧实测，30 AI 全活跃）

| 指标 | 实测值 | 占整帧 (`24.60 ms`) | 占 AI 总增耗 (`17.20 ms`) | 说明 |
| :--- | :---: | :---: | :---: | :--- |
| **平均帧率 / 1% Low FPS** | **`40.7` / `34.3 FPS`** | — | — | P50=`24.14ms`, P95=`27.20ms`, P99=`28.14ms` |
| **0-AI 基线耗时（参考）** | `7.40 ms` | 30.1% | — | 前置 0-AI 实测均值 |
| **30 AI 总主线程增耗** | **`17.20 ms`** | **69.9%** | **100.0%** | `AvgFrameMs - 7.40 ms` |
| **原生 C++ 引擎黑盒估算** | **`10.63 ms`** | **43.2%** | **61.8%** | Unity C++ `Animator` / PhysX (`autoSyncTransforms=True` + 1,170 碰撞体) / AI 子组件原生 Tick |
| **AI 肉体托管层（`BodyRoot` 非重叠）** | **`4.88 ms`** | **19.9%** | **28.4%** | 主热点集中于 `Player(AI).LateUpdate` 与 `UpdateTick` |
| **AI 大脑托管层（`BrainRoot` 非重叠）** | **`1.68 ms`** | **6.8%** | **9.8%** | 显著低于早先直观预期 |

> **关键跨状态对照（同局日志提取）**：
> - `AI=31, Culled=19, Brain=0.05ms`（冻结大脑）：`Frame = 18.35 ms (54.5 FPS)`，`Body = 1.82 ms`，`BlackBox = 9.09 ms`。
> - `AI=30, Culled=18, Brain=1.70ms`（全活）：`Frame = 24.76 ms (40.4 FPS)`，`Body = 4.94 ms`（`+3.12 ms`），`BlackBox = 10.72 ms`（`+1.63 ms`）。
> - `AI=27, Culled=26.4` vs `Culled=18.0`：帧时间由 `19.41 ms (51.5 FPS)` 涨至 `22.89 ms (43.7 FPS)`（`+3.48 ms`），其中 `BlackBox` 上涨 `+3.06 ms`（**每个未剔除远距 AI 仅原生层即约 `~0.36 ms`**）。

### 分层方法明细（Detailed，每帧总 Hook 调用 `485.1` 次）

| 层级 | 方法 / 槽位 | `ms/帧` | 占比 | `Calls/帧` | `µs/Call` |
| :--- | :--- | :---: | :---: | :---: | :---: |
| `BrainRoot` | `BotsController.UpdateByUnity` | **`1.682`** | 6.8% | `1.0` | `1682.5` |
| `BrainChild` | `-- BotOwner.UpdateManual` | `1.079` | 4.4% | `30.0` | `36.0` |
| `BrainChild` | `-- AITaskManager.Update` | `0.203` | 0.8% | `1.0` | `203.2` |
| `BrainChild` | `---- LookSensor.UpdateLook` | `0.153` | 0.6% | `2.3` | `65.9` |
| `BrainChild` | `------ EnemyPartVision.DoCastAndCacheObstacles` | `0.047` | 0.2% | `2.6` | `17.9` |
| `BrainChild` | `------ EnemyPartVision.CheckCanShoot` | `0.001` | 0.0% | `42.3` | `0.0` |
| `BrainChild` | `---- CoverPointMaster / PathFind / Connections / CalcGoal` | `< 0.01` | 0.0% | `< 0.5` | —（交战峰值 `Path ≤ 0.16ms`） |
| `BodyRoot` | **`Player(AI).LateUpdate`** | **`3.578`** | **14.5%** | `30.0` | **`119.3`** |
| `BodyRoot` | **`Player(AI).UpdateTick`** | **`1.221`** | **5.0%** | `30.0` | `40.7` |
| `BodyRoot` | `Player.LocalSceneIkBatch (static)` | `0.058` | 0.2% | `32.0` | `1.8` |
| `BodyRoot` | `Player(AI).FixedUpdate` + `FixedUpdateTick` | `0.028` | 0.1% | `44.5` | `0.6` |
| `BodyChild` | `-- LocalPlayer(AI).ManualUpdate` | `1.006` | 4.1% | `30.0` | `33.5` |
| `BodyChild` | `-- Player(AI).UpdateTriggerColliderSearcher` | `0.435` | 1.8% | `30.0` | `14.5` |
| `BodyChild` | `-- Player(AI).ArmsUpdate+Late` | `0.114` | 0.5% | `60.0` | `1.9` |
| `BodyChild` | `-- Player(AI).HealthControllerUpdate` | `0.049` | 0.2% | `30.0` | `1.6` |
| `BodyChild` | `-- Player(AI).FBBIKUpdate` / `BodyUpdate` / `Audio` | `0.003` | 0.0% | `30.0` | —（因 `BodyMode=Auto` 跑在 C++ 原生 `Animator` 内） |
| `Residual` | `Body.Unattributed (主要位于 Player.LateUpdate 内部)` | **`4.224`** | **17.2%** | — | **M1 首要拆解目标** |

---

## 2. `EngineAudit` 引擎多核体检 4 大关键实证

1. **严重线程超额订阅（锁核冲突）**：
   - `Win32 ProcessAffinityMask = 0x5555`（仅启用 **8 / 16 逻辑核**，因游戏设置“仅使用物理核心”生效）；
   - 同时 **`JobsUtility.JobWorkerCount = 15`**（`Max = 15`, `QueueWorkerThreadCount = 15`）—— 15 个 Job Worker + 主线程 + 渲染线程 + CoreCLR 线程全部挤在 8 个核心上争抢上下文切换。
2. **物理配置**：
   - **`Physics.autoSyncTransforms = True`**，`Physics.simulationMode = Script`，`Time.fixedDeltaTime = 0.0167s (60Hz)`，`vSyncCount = 0`，`targetFrameRate = 120`。
   - 每名 AI 携带 **`27` 个部位碰撞体 + `12` 块护甲板碰撞体**（30 人合计 **1,170 个活跃碰撞体**）。
3. **583 米外 AI 依然五件套动画全开**：
   - 抽样 `289m ~ 583.5m` 远距 AI 默认状态全部为：
     - `EnabledAnimators = Thirdperson, Arms, Procedural, FBBIK, IK`
     - `BodyUpdateMode = Auto`，`ArmsUpdateMode = Auto`，`UpdateQueue / PhysicalUpdateQueue = Update / Update`
     - `UsedSimplifiedSkeleton = False`，`AudioCullingMode = FullVirtualization`
   - 这直接解释了为何托管 `BodyUpdate = 0.001 ms` 而 C++ 原生黑盒高达 **`10.63 ms`**。
4. **相机与原生剔除实证**：
   - 本机运行时相机实现为 **`EFT.CameraControl.CameraManagerRs`**（`FPS Camera RS`）+ **`EFT.CameraControl.OpticCameraManagerRs`**（`GameplayCameraOptic(Clone)`），通过接口 `ICameraManager` / `IOpticCameraManager` 读取完全稳定。
   - 本地 PvE 模式下 `GameWorld.BotsCulling` 与 `BotsCullingClientController` 均为 `null`；实际起作用的是每名 AI 身上的 **`LocalPlayer.botPlayerCulling`（`OfflinePlayerCulling`，默认 `Mode = Auto`）**。

---

## 3. 双 API 冒烟探针实证结论

### Probe-A：`RaycastCommand.ScheduleBatch` + `unsafe m_Buffer` → **🟢 100% PASS（9.97x 加速）**
- **LayoutVerifier**：`PASS`（`RaycastCommand=52B`, `RaycastHit=48B`, `QueryParameters=16B`, `PhysicsScene=8B`, `EntityId=8B`, `NavNode=8B`；验证了 64 位 IL2CPP 值类型 `il2cpp_field_get_offset` 含 16B `Il2CppObject` 装箱头偏移）。
- **稳态实测（256 射线 × 5 轮，使用真实 EFT `LookMask = 0x84001800`）**：
  - 精度：**`1280 / 1280 (100.00%)`** 与同步 `Physics.Linecast` 完全一致，`RealMismatch = 0`，`Collider` 解封 `40/40` 有效；
  - 跨帧重叠：`5/5` 轮在 N+1 帧 `Complete()` 前已由后台 Worker 完成（`CompleteWait = 0.001 ms`）；
  - 主线程总开销：**`0.155 ms`**（`UnsafeWrite 0.091ms + Schedule 0.008ms + Complete 0.001ms + UnsafeRead 0.056ms`）vs 同步 `Physics.Linecast(256)` **`1.550 ms`** → **实测加速 `9.97x`**。

### Probe-B1 / B2：`NavWorld` + `NavQueryBuffer` → **🟡 icall 可用但非当前瓶颈**
- `NavWorld.GetDefaultWorld()`（`IsValid=True`, `navMeshPtr=0x14076BD4610`）与 `new NavQueryBuffer(1024)`（`isNull=False`）均解析成功，且 Probe-B2 在 `.NET 10` 后台线程（`WorkerTID=5` vs `MainTID=2`）调用未崩溃；
- 仅 `MapLocation(..., agentTypeID: 0, areaMask: -1)` 返回空 `NavNode`（EFT 地图烘焙使用了非 0 的 `agentTypeID`）；
- 但实测 `BotPathFinderCorePoints.CalculatePathFull` 均值仅 **`0.001 ms`**（激战峰值 `0.15 ms`），暂不作为优先投入方向。

---

## 4. M0 踩坑记录（IL2CPP Harmony 红线补充）

1. **严禁 Hook 空虚函数（ICF 折叠雷区）**：`EFT.Player.AfterMainTick()` 为空方法，被链接器与 **9,921 个无关空方法** 折叠到同一地址，挂钩后会导致非 `Player` 指针进入前缀引发 `0xC0000005` 闪退。
2. **避免 Hook 已内联小方法**：`EFT.Player.MovementUpdate` 与 `EFT.Player.ComplexUpdate`（在 `Player.UpdateTick` 中）已被 IL2CPP 内联，统计与拦截应选非内联上层入口（如 `LocalPlayer.ManualUpdate` / `Player.LateUpdate` / `Player.UpdateTick`）。
3. **Harmony 前缀零原生解引用原则**：`RaidContext.IsAiPlayerFast` 坚持纯托管 `_aiPlayerPtrs[]` 指针表比对，绝不在 Harmony Detour 中对未验指针直接调用原生 `player.IsAI`。

---

## 5. 路线图数据驱动重校准 & M1 启动交接清单

基于 M0 实测，**90.2% 的 AI 主线程开销（`15.51 / 17.20 ms`）全部集中在肉体层托管（`4.88 ms`）与原生 C++ 黑盒（`10.63 ms`）**，因此正式锁定后续优先级：

1. **M1（绝对主战场，目标回收 `8 ~ 12 ms`，将 30 AI 从 `40.7 FPS` 推向 `65 ~ 90+ FPS`）**：
   - **M1-Pre（先逆向拆解，绝不盲改）**：反汇编/分析 `GameAssembly.dll` 中的 `EFT.Player.LateUpdate()`（查明 `3.58 ms` 究竟消耗在哪些子调用）、`OfflinePlayerCulling.ApplyVisibleState()`、AI `Animator.cullingMode` / `PlayableAnimator` 与 `Physics.autoSyncTransforms` 的触发源。
   - **M1a（核亲和性与 JobWorker 对齐）**：单变量验证释放 `0x5555 → 0xFFFF`（16 逻辑核）或合理对齐 `JobWorkerCount` 对帧率与 1% Low 的真实收益。
   - **M1b（双视锥并行 LOD + 原生动画/碰撞体瘦身）**：
     - 经 `CameraManager.Instance`（`CameraManagerRs` + `OpticCameraManagerRs`）在 `.NET 10` 后台线程计算主相机 + 开镜双视锥四档 LOD（带滞回防抖）；
     - 针对中远距/不可见 AI：按档剥离 `EnabledAnimators`（`Arms | Procedural | FBBIK | IK`）、关闭 `TriggerColliderSearcher`（立省 `0.43 ms`）、收敛 C++ `Animator`（`AnimatorCullingMode` / `BodyUpdateMode=Manual` 累时降频 5–10Hz），直击 `10.63 ms` 原生黑盒。
   - **M1c（`Player.LateUpdate` `3.58 ms` + `LocalPlayer.ManualUpdate` `1.01 ms` 分层裁剪 + `OfflinePlayerCulling` 深化）**：
     - 结合 M1-Pre 逆向结果精准裁剪远距不可见 AI 的 `LateUpdate` 非必要表现逻辑，收紧 `OfflinePlayerCulling`；
     - 严格守住 **开镜唤醒 / `ApplyShot` 受击同帧升 T0 / 死亡布娃娃即时还原 / 绝不禁用 `_hitColliders` 与 `_armorPlateColliders`** 四大红线。
2. **M2（按需/激战稳帧，次优先级）**：复用 Probe-A 已跑通的 `9.97x` `RaycastCommand.ScheduleBatch` 底座，用于交战高峰期射线平滑及后续掩体终验。
3. **M3（轻量错峰分帧，次优先级）**：针对 `BotOwner.UpdateManual`（`1.08 ms`）做远距非交战 AI 错峰降频（保持活世界巡逻，不做过度重型重写）。
