# 阶段报告 #2 — 优先级 2：AI 系统全量审计（30 AI 扩展性、感知、决策、寻路与医疗）

> **审计基准**：EFT `1.3.5.1.48982`（Unity `6000.5.7f1` IL2CPP）+ SPT `5.0.0` + v1.0.0 插件（7 个原生 Hook 全开）  
> **WPR #4 基线**：`eft_m4_v051_mall_cpu.etlx`（立交桥商场，~30 AI，`9,382` 纯主线程游戏采样，`1.00% ≈ 0.119 ms/帧`）  
> **AI 主线程总开销（v1.0.0 之后剩余）**：`~747 / 9,382 ≈ 7.96%`（`~0.95 ms/帧`），分布如下：
> - `AICoreController.Update`（`AICoreAgent<BotLogicDecision>` 决策树）：`338` 采样 = **`3.60%`**（`0.43 ms`）
> - `BotsList.UpdateByUnity -> EFT.BotOwner.UpdateManual`（Bot 每帧主循环）：`229` 采样 = **`2.44%`**（`0.29 ms`）
> - `AITaskManager.Update`（`LookSensor` 视觉感知 + `SimpleTasks`）：`100` 采样 = **`1.07%`**（`0.13 ms`）
> - `Player.LateUpdate -> DirectApplyMotion -> BotMover.SetPlayerToNavMesh`：`37` 采样 = **`0.39%`**（`0.05 ms`）
> - 其余零散 AI 事件回调（`BotGrenade`/`BotMemory` 等）：`~43` 采样 = **`0.46%`**（`0.05 ms`）

---

## 0. v1.0.0 已接管 AI Hook 排除确认（严禁重复）

| 编号 | 函数 | RVA | v1.0.0 状态 | 本次审计说明 |
|---|---|---|---|---|
| `M4-G1b` | `BotMover.ManualUpdate` | `GA!0x1AC4C90` | 已接管（远距 T2/T3 LOD 降频） | **绝不重复注册新 Hook**；但对其放行的近中距 Bot 发现重大内部 Bug（P2-01），建议作为 **v2.0 升级现有 `M4-G1b`** 或单独接管下游 `CanStandAt`/`SetPoseLevel` |
| `M4-G1c` | `BotGroupHostility.UpdateHostilityStatusForAllPlayers` | `GA!0x1BA5A40` | 已接管 | WPR #4 中已降至 `0` 采样，确认已清零，不再审计 |
| `M1` | `BotOwner` 远距骨骼/视觉与死亡清理（C# Harmony） | — | 已接管 | 不重复 |

---

## 1. 高价值候选清单（按收益与证据排序）

---

### P2-01【核弹级真屎山】`BotMover.ManualUpdate` 使用 `float.Epsilon (1.4e-45)` 作为姿势收敛阈值，触发 85 Hz 芝诺衰减与头顶遮挡无限 `CanStandAt` 死循环

#### (1) 函数名、RVA 与反汇编元数据
| 目标函数 | RVA | 大小 | ICF | Xrefs | Prologue (20B) |
|---|---|---|---|---|---|
| `EFT.MovementContext.CanStandAt(Single h)` | `GA!0x088ED00` | `1408B` | `1`（唯一） | `0`（虚表调用 `+0x518`） | `40 56 48 81 EC F0 00 00 00 80 3D 56 3C D5 06 00 48 8B F1 0F` |
| `EFT.MovementContext.SetPoseLevel(Single, Boolean)` | `GA!0x0881550` | `1184B` | `1`（唯一） | `32` | `40 53 41 56 48 81 EC B8 00 00 00 80 3D C3 13 D6 06 00 45 0F` |
| `BotMover.ManualUpdate()` *(v1.0 `M4-G1b` 已挂钩)* | `GA!0x1AC4C90` | `688B` | `1`（唯一） | `0`（`BotOwner.UpdateManual` 虚/内联） | `40 53 48 83 EC 40 80 3D 22 4E B2 05 00 48 8B D9 75 18 48 8D` |
| `EFT.FoliageIntersectionSystem.RecalculateLocalPoints()` | `GA!0x24EE880` | `448B` | `1`（唯一） | `2` | `48 89 5C 24 08 57 48 83 EC 30 80 3D 3B E8 0F 05 00 48 8B D9` |

#### (2) 屎山逻辑描述与反编译伪代码
WPR #4 揭示了一个极其荒谬的事实：**`BotMover.ManualUpdate` 的 `142` 个采样中，竟然有 `138` 个采样（97.2%！占整个主线程的 `1.47%`）全耗在 `Player.ChangePose -> MovementContext.SetPoseLevel -> CanStandAt` 上**。

反汇编 `BotMover.ManualUpdate`（`GA!0x1AC4C90`）与 `MovementContext.SetPoseLevel`（`GA!0x0881550`），并读取常量池 **`GA!0x6A1E928` 的原始 IEEE-754 二进制值**，得到结果：`f32 = 1.4012985e-45`（即 C# `float.Epsilon` / `Mathf.Epsilon` = 最小非规格化浮点数 `0x00000001`）！

```csharp
// BotMover.ManualUpdate (GA!0x1AC4C90 +0x014E..+0x01FC)
float diff = Math.Abs(this.TargetPose /*+0x144*/ - player.MovementContext._poseLevel /*+0x94*/);
if (diff >= 1.4012985e-45f /* GA!0x6A1E928 = float.Epsilon!! */) {
    OnPoseChange?.Invoke(diff);
    float poseDelta = (this.TargetPose - _poseLevel) * this._poseSpeedChangeFactor /*+0xA4*/;
    this._player.ChangePose(poseDelta); // -> CurrentManagedState.ChangePose -> SetPoseLevel(_poseLevel + poseDelta)
}

// MovementContext.SetPoseLevel (GA!0x0881550 +0x00EB..+0x013F)
if (Math.Abs(this._poseLevel - poseLevel) < 1.4012985e-45f) return false;
if (!this.CanStandAt(poseLevel)) // GA!0x088ED00: 当 poseLevel > _poseLevel 时执行完整 PhysX OverlapBoxNonAlloc!
    return false;
// 成功则触发 OnPoseChanged -> FoliageIntersectionSystem.RecalculateLocalPoints (Collider.get_bounds -> SyncTransforms!)
//            + ProceduralWeaponAnimation.OnAimOrPoseChanged!
```

这直接制造了 **三重并发数学灾难**：
1. **头顶遮挡 85 Hz 无限死循环**：当 Bot 蹲在货架/扶梯/卡车/低矮掩体下，AI 将 `TargetPose` 设为 `1.0f`，每帧 `CanStandAt` 执行完整 PhysX `OverlapBoxNonAlloc`（`UP!0xCBD3B0 -> 0x114F80 -> 0x498030 -> 0x16478E0`）返回 `false`，`_poseLevel` 不变，**11 ms 后下一帧继续撞墙，每帧 85 Hz 永不停止**。
2. **蹲下 980 帧芝诺衰减**：当 `TargetPose = 0.0f` 时，`d_n = d_0 * (1 - k)^n` 要衰减到非规格化下限 `1.4e-45f`，以 `k = 0.1` 计需 `ln(1.4e-45)/ln(0.9) ≈ 980` 帧（**连续 11.5 秒**每帧调用 `SetPoseLevel -> FoliageIntersectionSystem.RecalculateLocalPoints -> Collider.get_bounds -> SyncTransforms` + `OnAimOrPoseChanged`）！
3. **起立 85–145 帧重复盒体查询**：即使头顶无遮挡，每次 Bot 起立也会以 `0.001` 级别的微小步长连续几十帧调用 `CanStandAt(OverlapBoxNonAlloc)`，且在 `_poseLevel ≈ 0.9999997f` 时因为 IEEE-754 单精度舍入误差 `poseDelta < 0.5 ULP` 永远卡在 `TargetPose` 下方！

#### (3) WPR #4 实测成本与预期收益
- **WPR #4 实测（立交桥 ~30 AI）**：
  - `BotMover.ManualUpdate -> Player.ChangePose`：`139 / 9,382` = **`1.48%`**（`~0.176 ms/帧`）
    - `EFT.MovementContext.CanStandAt`：`110 / 9,382` = **`1.17%`**（`~0.139 ms/帧`，其中 `99` 采样为 `OverlapBoxNonAlloc`，含 `8` 采样 `SyncTransforms` + `91` 采样纯 PhysX 盒体碰撞）
    - `EFT.FoliageIntersectionSystem.RecalculateLocalPoints`：`12 / 9,382` = **`0.13%`**（`~0.015 ms/帧`）
    - `ProceduralWeaponAnimation.OnAimOrPoseChanged`：`5 / 9,382` = **`0.05%`**
- **30 AI 扩展性**：$O(N)$，在多层室内复杂障碍物地图（立交桥、储备站地堡、街区室内）随 AI 数量线性放大。
- **预期净收益**：**`1.15% – 1.35%`** 主线程（**`0.14 – 0.16 ms/帧`**），且与 P1-01（`SyncTransforms`）重叠仅 `0.09%`（`8/110` 采样），**`~1.15%` 为独立于 P1-01 的纯 PhysX + 植被计算净收益**！

#### (4) 接管方案、保留语义与风险评估（分类：**「真屎山」**）
- **方案 A（推荐，Rust 原生双点拦截）**：
  1. **升级现有 `M4-G1b`（`BotMover.ManualUpdate`, `GA!0x1AC4C90`）**：在放行原函数前，读取 `target = *(f32*)(mover+0x144)` 与 `curr = *(f32*)(mc+0x94)`：
     - 若 `|target - curr| < 0.015f`（正常人眼与碰撞盒不可察觉的 1.5% 姿态差）：直接将 `*(f32*)(mc+0x94)` 吸附到位（仅向下或上次 `CanStandAt` 已成功时）并跳过浮点芝诺拖尾。
  2. **新增 Hook `EFT.MovementContext.CanStandAt`（`GA!0x088ED00`）**：
     - 检查 `is_bot = *(u8*)(mc + 0x48)`（**本地玩家 `is_bot == 0` 100% 原样透传，零影响**）。
     - 按 `mc` 指针维护轻量每-Bot 缓存 `{ last_pos: [f32;3], last_t: f32, last_ok_h: f32, last_fail_h: f32, fail_until: f32 }`：
       - 若 Bot 位移 `< 0.08m` 且 `t - last_t < 0.15s`：
         - **正向单调保证**：若 `h <= last_ok_h`（目标高度低于 150ms 内同一位置刚通过的高度），直接返回 `true`（几何必然成立，起立过程 87 次查询直接变 1 次！）。
         - **失败退避**：若 `h >= last_fail_h` 且 `t < fail_until`（同一位置头顶被挡），直接返回 `false`（将 85 Hz 撞墙降至 6.6 Hz，仍能即时响应障碍物移开或 Bot 移出遮挡）。
  3. **新增 Hook `EFT.FoliageIntersectionSystem.RecalculateLocalPoints`（`GA!0x24EE880`）**：记录该实例上次重算时的量化姿势（步长 `0.10f`），若 Bot 姿势变化 `< 0.10f` 则跳过重建植被采样点。
- **保留语义**：玩家本人完全不受影响；Bot 位移超 `8cm` 立刻失效缓存重新检测；头顶障碍物移除后 `<= 150ms` 即恢复起立；姿势平滑动画视觉完全不变。
- **分类**：**100%「真屎山」**（经典 `float.Epsilon` 误用 + 无退避重试 Bug）。

#### (5) 验证方法
- 立交桥 30 AI 录制 60s WPR，对比 `BotMover.ManualUpdate -> CanStandAt` 采样数从 `110` 降至 `< 10`（降幅 > 90%），同时观察低矮货架/停车场下 AI 蹲伏与起立行为无穿模。

---

### P2-02【纯真屎山】`HealNode` 每帧 85 Hz 无条件日志格式化 + `Enum.ToString` + 4 次堆分配 LINQ

#### (1) 函数名、RVA 与反汇编元数据
| 目标函数 | RVA | 大小 | ICF | Xrefs | Prologue (20B) |
|---|---|---|---|---|---|
| `BotFirstAid.FindDamagedPart()` | `GA!0x1AB8690` | `1248B` | `1`（唯一） | `2` | `48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 30 80 3D 51 14 B3` |
| `BotSurgicalKit.ApplyToCurrentPart(Action<bool>)` | `GA!0x1ABC6C0` | `848B` | `1`（唯一） | `1` | `48 89 5C 24 10 48 89 74 24 18 57 48 83 EC 50 80 3D 79 D4 B2` |
| `AbstractLogger.Log(String, String, LogLevel, Object[])` | `GA!0x286A710` | `736B` | `1`（唯一） | `15` | `48 89 5C 24 10 4C 89 44 24 18 48 89 4C 24 08 56 57 41 56 48` |
| `BaseHealthController<T>.FindExistingEffects(EBodyPart)` | `GA!0x2D621F0` | `624B` | **`2`（共享！）** | `35` | `48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 48 83 EC 20` |

> **⚠️ ICF 警告**：`GA!0x2D621F0` 被 `FindExistingEffects` 与 `FindActiveEffects` 共享（`ICF=2`），切勿直接在该地址做区分两者的 Hook；应在唯一入口 `BotFirstAid.FindDamagedPart` / `BotSurgicalKit.ApplyToCurrentPart` / `HealNode.UpdateNodeByBrain`（`GA!0x1291400`, `ICF=1`）处理。

#### (2) 屎山逻辑描述与反编译伪代码
反汇编 `BotSurgicalKit.ApplyToCurrentPart`（`GA!0x1ABC6C0`）与 `BotFirstAid.FindDamagedPart`（`GA!0x1AB8690`）暴露出令人发指的三重浪费：

```csharp
// 1) BotSurgicalKit.ApplyToCurrentPart (GA!0x1ABC6C0 +0x00D1..+0x0293)
void ApplyToCurrentPart(Action<bool> callback) {
    var closure = new <>c__DisplayClass5_0 { this = this, callback = callback }; // 每帧堆分配!
    bool canApply = _health.CanApplyItem(med, _bodyPartToHeal.Value);            // +0x021A
    // 屎山炸弹: 无论 canApply 是 true 还是 false，都先装箱枚举 + String.Format + 写日志!
    string msg = string.Format("...{0}...", (object)_bodyPartToHeal.Value);      // +0x024F (Enum.ToString -> 0.13% 主线程!)
    AILogger.Instance.Log(LogLevel.Trace, msg, new object[0]);                   // +0x028D
    if (!canApply) return;                                                       // +0x0290: test bpl, bpl -> 失败才退出!!
    // ... 当 Bot 暂时无法打手术包时，HealNode 每帧 85 Hz 重复进入此函数疯狂格式化字符串!
}

// 2) BotFirstAid.FindDamagedPart (GA!0x1AB8690 +0x0230..+0x0388)
// 对每个部位循环调用 BaseHealthController.FindExistingEffect<T>(part) -> FindExistingEffects:
//   每次调用分配 4 个托管对象: closure + OfTypeIterator + Func 委托 + WhereEnumerableIterator!
// 找到受损部位后，不检查 AILogger.IsEnabled，直接:
object[] args = new object[3] { (object)_bodyPartToHeal, (object)_owner.Id, ... }; // 分配数组 + 2次装箱
AILogger.Instance.Log(LogLevel.Trace, fmt, args); // 在 SPT 中命中 AbstractLogger.Log 托管桥接 (Il2CppObjectPool.Get)!
```

#### (3) WPR #4 实测成本与预期收益
- **WPR #4 实测（立交桥 ~30 AI）**：`HealNode.UpdateNodeByBrain` 总计 **`64 / 9,382 = 0.68%`**（`~0.081 ms/帧`）：
  - `BotFirstAid.FindDamagedPart`：`39` 采样 = **`0.42%`**
    - 其中 `AbstractLogger.Log` 占 **`13` 采样 (`0.14%`)**，且 **`11` 采样耗在 SPT/Il2CppInterop 托管跳板 `Il2CppObjectPool.Get` 包装 `object[]` 上**！
    - `System.Linq.Enumerable` (`OfType` + `Where` + `FirstOrDefault` + `FindExistingEffects`) 占 **`9` 采样 (`0.10%`)**！
    - `BotFirstAid.CanHealDamageEffectType` 占 **`7` 采样 (`0.07%`)**！
  - `BotSurgicalKit.ApplyToCurrentPart`：`22` 采样 = **`0.23%`**
    - 其中 `String.Format -> Enum.ToString -> Enum.InternalFormat` 独占 **`12` 采样 (`0.13%`)**！
    - `BaseHealthController.CanApplyItem -> TryGetBodyPartToApply` 占 **`9` 采样 (`0.10%`)**！
- **团战扩展性**：WPR #4 录制期间只有少数受伤 Bot 处于 `HealNode` 就已占 `0.68%`；在 6–10 个 Bot 同时交火受伤的场景下将暴涨至 **`1.5% – 2.5%` + 严重 GC 压力**。
- **预期净收益**：**`0.55% – 0.65%`** 基线主线程（**`0.065 – 0.078 ms/帧`**），交火期最高 **`1.5%+`**，且 **0% 与 P1-01 重叠**！

#### (4) 接管方案、保留语义与风险评估（分类：**「真屎山」**）
1. **Rust Hook `HealNode.UpdateNodeByBrain`（`GA!0x1291400`, `ICF=1`）**：
   - `BotFirstAid` (`+0x28: _nextPosibleUseTime`, `+0x2C: _using`) 与 `BotSurgicalKit` (`+0x28: _nextPosibleUseTime`, `+0x2C: _using`) 均带冷却/使用状态。当 Bot 既未在使用医疗品、上次 `FindDamagedPart` / `ApplyToCurrentPart` 刚失败且未受伤（检查 `BotFirstAid._owner` 或 `0.15s` 节流窗口）时，直接短路返回，把 `HealNode` 失败重试从 **85 Hz 降至 10 Hz**（`100 ms` 间隔，对吃药/手术包完全无感知，因为医疗动作本身耗时 3–15 秒）。
2. **Rust Hook `BotSurgicalKit.ApplyToCurrentPart`（`GA!0x1ABC6C0`, `ICF=1`）**：
   - 若 `AILogger` 未启用 Trace 日志（读取静态 `AbstractLogger.<IsLogsEnabled>` 或 `AILogger._minLogLevel (+0x24) > 0`），直接把 `canApply` 失败路径提前返回，彻底消除无用的 `Enum.ToString()` + `String.Format` + 闭包分配。
3. **Rust Hook `AbstractLogger.Log`（`GA!0x286A710`, `ICF=1`，额外全局红利）**：
   - 核查 `AbstractLogger.Log` 反汇编 `+0x009A..+0x00A6`：其本体在入口先检查 `IsLogsEnabled` 和 `logLevel < this._minLogLevel (+0x24)`，但 **SPT/BepInEx 的 C# Harmony 补丁在函数入口处拦截，导致每次哪怕是 `LogLevel.Trace` 被丢弃的日志，都要先跨 IL2CPP→Managed 桥并构造 `Il2CppReferenceArray<Object>`**！
   - 在 Rust 原生最外层做前置过滤（仅当 `logLevel < *(i32*)(this + 0x24)` 且不满足 SPT 日志级别时直接 `return`），需与 SPT 现有日志补丁确认是否依赖 `Trace` 级别（常规仅需 `Warn/Error`），可将全游戏无效日志桥接开销清零（`0.15%+`）。
- **分类**：**100%「真屎山」**（调试日志在条件判断前格式化 + 每帧无冷却重试医疗）。

#### (5) 验证方法
- 立交桥 30 AI 触发交火后录 WPR，`HealNode.UpdateNodeByBrain` 采样从 `64` 降至 `< 8`，同时确认受伤 Bot 仍正常打绷带、医疗包与手术包。

---

### P2-03【混合：真屎山 + 代价取舍】`AICoreAgent<T>` 生产环境残留 `Stopwatch` 探针与闭包分配 + 30 Bot 85 Hz 无错峰全层决策轮询

#### (1) 函数名、RVA 与反汇编元数据
| 目标函数 | RVA | 大小 | ICF | Xrefs | Prologue (20B) |
|---|---|---|---|---|---|
| `AICoreController.Update()` | `GA!0x1709B00` | `1088B` | `1`（唯一） | `0`（Unity 消息） | `48 89 5C 24 10 48 89 74 24 20 48 89 4C 24 08 57 41 56 41 57` |
| `AICoreAgent`1.Update()` *(共享泛型)* | `GA!0x317F9B0` | `256B` | `1`（唯一） | `0`（虚表调用） | `48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 20 48 8B 42 20 48` |
| `AICoreAgent`1.UpdateCore()` *(无探针直调版)* | `GA!0x317FAB0` | `1616B` | `1`（唯一） | `0` | `40 55 53 56 57 41 54 41 55 41 56 41 57 48 83 EC 68 48 8D 6C` |
| `AICoreAgent`1.MeasureStep(String, Action)` | `GA!0x3180100` | `960B` | `1`（唯一） | `0` | `48 8B C4 4C 89 48 20 48 89 50 10 48 89 48 08 53 57 41 54 41` |
| `AICoreAgent<BotLogicDecision>` 值类型特化区 | `GA!0x3181180..0x3182750` | `~5.6KB` | `1` | 虚表 | *(位于 `AICoreAgent`1..cctor` `0x31810A0` 之后，运行时通过 `agent` 虚表 `+0x188` 精确读取)* |
| `MalfunctionLayer.ShallUseNow()` | `GA!0x1577AD0` | `112B` | `1`（唯一） | `0`（虚表） | `48 83 EC 28 48 8B 41 28 48 85 C0 74 5B 48 8B 80 08 03 00 00` |
| `AvoidDangerLayer.ShallUseNow()` | `GA!0x0F32700` | `496B` | `1`（唯一） | `0`（虚表） | `48 89 5C 24 08 57 48 83 EC 20 48 8B 41 28 48 8B D9 48 85 C0` |

#### (2) 屎山逻辑描述与反编译伪代码
`AICoreController.Update()` 每帧遍历全部活跃 Bot 的 `AICoreAgent<BotLogicDecision>`（30 Bots × 85 FPS = 2,550 次/秒），调用 `agent.Update()`（虚表槽 `+0x188`）：

```csharp
// 1) 真屎山：AICoreAgent<T>.Update() (GA!0x317F9B0) 每帧每 Bot 分配闭包 + 调用 MeasureStep!
void Update() {
    var dc0 = new <>c__DisplayClass14_0 { this = this }; // 每帧每 Bot 堆分配!
    // 内含 b__0, b__1, b__2 三个闭包委托，逐步传入 MeasureStep:
    MeasureStep("Strategy.Update", () => { /*...*/ });
    MeasureStep("Node.Update",     () => { /*...*/ });
}

// MeasureStep (GA!0x3180100) — 生产包未关闭的慢帧探针!
void MeasureStep(string stepName, Action action) {
    _stopwatch.Restart();               // call 0x6661B0 (QueryPerformanceCounter 系统调用!)
    try { action(); }                   // 间接委托调用 + try/finally 展开表
    finally { /* stop */ }
    double ms = _stopwatch.Elapsed.Ticks * 0.0001; // GA!0x6A1EFD0
    if (ms > 50.0 /* GA!0x6A1F6F0 */) AILogger.Instance.Log(...);
}
```
> **重要取证发现**：源码中 BSG 甚至同时保留了无探针直调版本 **`AICoreAgent<T>.UpdateCore()`（`GA!0x317FAB0`）**，却在线上构建中默认走带闭包与 `Stopwatch` 计时的 `Update()`！WPR #4 中归属到相邻符号 `AICoreAgent`1..cctor` 的 **`35` 个自采样（`0.37%` 主线程）** 正是这套值类型特化 `AICoreAgent<BotLogicDecision>.Update + MeasureStep` 的纯框架开销！

2. **全帧率无错峰决策轮询（30 AI 扩展性瓶颈）**：
   - 所有 30 个 Bot（无论 10 米交火还是 250 米发呆）都在 **85 FPS** 下逐帧调用整棵行为树层栈：
     - `MalfunctionLayer.ShallUseNow()`：**`17 / 9,382 = 0.18%`**（每帧查 `BotWeaponManager.get_CurrentWeapon -> FirearmController.get_Item` 判断是否卡壳，实则只在开火时才可能卡壳！）
     - `AvoidDangerLayer.ShallUseNow()`：**`12 / 9,382 = 0.13%`**（每帧串行检查 8 个子系统：炮击/手雷/BTR/毒气/强光/闪光弹/烟雾弹/地雷！）
     - `HoldPosition.UpdateNodeByBrain()`：**`20 / 9,382 = 0.21%`**（静止架枪状态仍以 85 Hz 轮询）
     - `AICoreLayer.Activate -> BaseLogicLayerSimple.ShallEndCurrentDecision`：**`43 / 9,382 = 0.46%`**（含 P2-06 的 `PmcUsec/BearLayer.CheckEnemyStatus`）

#### (3) WPR #4 实测成本与预期收益
- **WPR #4 实测**：`AICoreController.Update` 总计 **`338 / 9,382 = 3.60%`**（`~0.429 ms/帧`）：
  - Part A（纯 `AICoreAgent` 闭包 + `MeasureStep` 框架自耗）：**`35 / 9,382 = 0.37%`**（`~0.044 ms/帧`）
  - Part B（去除 `HealNode 0.68%` + `Shoot 0.76%` + `CoverPointMaster 0.29%` 后的决策轮询层）：**`~1.50%`**（`~0.18 ms/帧`）
- **预期净收益**：
  - Part A（**「真屎山」**，无条件绕过 `MeasureStep` / 改调 `UpdateCore`）：**`0.25% – 0.35%`**（`0.03 – 0.04 ms/帧`，零副作用）
  - Part B（**「代价取舍」**，在 `AICoreController.Update` 按距离与战斗态对非交火 Bot 实施分档错峰：近距交火 T0 = 每帧、警戒 T1 = 1/2 帧、巡逻 T2 = 1/4 帧、远距 T3 = 1/8 帧）：**`0.45% – 0.85%`**（`0.05 – 0.10 ms/帧`）
  - **合计预期收益**：**`0.70% – 1.20%`**（`0.08 – 0.14 ms/帧`）

#### (4) 接管方案、保留语义与风险评估
- **Part A（「真屎山」）**：启动时从首个活跃 `AICoreAgent<BotLogicDecision>` 的 vtable 槽 `+0x188` 读取特化 `Update` RVA（及 `UpdateCore` RVA），在 Rust 中直接将 `Update` 重定向至 `UpdateCore`（或把 `MeasureStep` 替换为 3 指令直调 `action()`，彻底消除 `Stopwatch` 与 `QPC` 系统调用）。
- **Part B（「代价取舍」）**：Hook `AICoreController.Update`（`GA!0x1709B00`）或在循环内部按 `BotId % stride == frame_count % stride` 错峰：
  - **强制豁免（每帧更新）**：正在开火/瞄准（`Aiming`/`Shoot`）、30m 内有玩家、刚受击（`Time.time - LastGetHitTime < 3.0s`）或有可见敌人（`HaveEnemy && IsVisible`）的 Bot **100% 每帧更新**，确保近战反应零延迟。
  - **风险**：若对正在移动拐弯的 Bot 过度降频会导致走位转角略显生硬，故将巡逻移动状态上限设为 `stride = 2~3`（~30 Hz），仅对静止/远距（>100m）Bot 降至 `10–15 Hz`。

#### (5) 验证方法
- 立交桥 30 AI 对照 WPR，核查 `AICoreController.Update` 从 `338` 采样降至 `< 200`；实战近距离对枪与绕后交火测试确认 AI 反应无卡顿或延迟。

---

### P2-04【混合：真屎山 + 代价取舍】`AITaskManager` 任务循环每帧无条件分配闭包 + `LookSensor` 视觉感知冗余调用（$O(N \times E \times P)$）

#### (1) 函数名、RVA 与反汇编元数据
| 目标函数 | RVA | 大小 | ICF | Xrefs | Prologue (20B) |
|---|---|---|---|---|---|
| `AITaskManager+AIRegularTaskGroup.UpdateGroup(EAITaskGroupType)` | `GA!0x1B97740` | `704B` | `1`（唯一） | `1` | `40 53 48 83 EC 30 80 3D 82 27 A5 05 00 48 8B D9 75 6D 48 8D` |
| `LookSensor.CheckAllEnemies(LookAllData)` | `GA!0x1B9C8E0` | `1104B` | `1`（唯一） | `1` | `48 89 5C 24 08 48 89 74 24 10 57 41 56 41 57 48 83 EC 40 80` |
| `EnemyInfo.CheckLookEnemy(LookAllData, Single)` | `GA!0x1A9D210` | `4480B` | `1`（唯一） | `1` | `40 55 53 56 57 41 54 41 55 41 56 41 57 48 8D AC 24 58 FF FF` |
| `EnemyPartVision.GetPartRaycastTarget(EnemyPart, Boolean, Vector3)` | `GA!0x1AB50C0` | `752B` | `1`（唯一） | `1` | `48 89 5C 24 18 56 57 41 57 48 83 EC 70 80 3D 89 49 B3 05 00` |
| `EnemyInfo.GetVisibilityChangeSpeedK(...)` | `GA!0x1A9F820` | `3936B` | `1`（唯一） | `1` | `48 8B C4 48 89 58 18 48 89 68 20 56 48 81 EC 00 01 00 00 80` |

#### (2) 屎山逻辑描述与反编译伪代码
1. **`AITaskManager+AIRegularTaskGroup.UpdateGroup`（`GA!0x1B97740`）的离谱堆分配（纯「真屎山」）**：
   反汇编 `+0x0155..+0x01DD` 显示，循环体竟然在 **判断预算耗尽（`remaining <= 0`）和判断冷却未到（`elapsed < period`）之前**，就对队列中的每个任务执行 `il2cpp_object_new` 分配一个 `<>c__DisplayClass11_0` 闭包对象！
   ```csharp
   // AITaskManager+AIRegularTaskGroup.UpdateGroup (GA!0x1B97740 +0x0155..+0x0221)
   for (int i = 0; i < Datas.Count; i++) {
       var dc = new <>c__DisplayClass11_0();   // +0x0167: 无条件 GC 堆分配!!
       if (remainingTasksToRun <= 0) break;     // +0x016F: 哪怕立刻 break 也已经分配完了!
       dc.data = Datas[idx];
       if (!dc.data.IsRemoved) {
           float dt = Time.time - dc.data.LastUpdateTime;
           if (dt >= period) {                  // +0x01DD: 没到时间也白白分配了一个对象!
               remainingTasksToRun--;
               dc.data.Updatable.AIPeriodUpdate(dt); // 实际甚至没用到 dc 委托，直接接口调用 0xF9A0!!
               dc.data.LastUpdateTime = Time.time;
           }
       }
   }
   ```
   更绝的是，`+0x0203` 直接调用接口方法 `dc.data.Updatable.AIPeriodUpdate(dt)`，**根本没有创建委托**——这纯属 C# 编译器因为同方法内某条件分支（可能是 `#if DEBUG` 或已删掉的 profiler lambda `<UpdateGroup>b__0` `GA!0x1B97A90`）捕获了循环变量 `data` 与 `dt`，导致每帧白白产生几十次 GC 分配！

2. **`LookSensor -> EnemyInfo -> EnemyPartVision` 视觉链中的四重冗余（`0.92%` 主线程）**：
   - `LookSensor.CheckAllEnemies`（`GA!0x1B9C8E0`）每次检查前 `Array.Clear` 临时列表，再用 `Dictionary.get_Values` + `List.AddRange` 带 GC 写屏障复制全部敌人列表。
   - `EnemyPartVision.GetPartRaycastTarget`（`GA!0x1AB50C0 +0x01C7`）：每次射线检测都调用 **`UnityEngine.Component.get_transform()`（`UP!0xE46EF0`, `8` 采样 = `0.09%`）** + `Transform.TransformDirection` ICALL，而非缓存 `BodyPartCollider` 的 `Transform` 指针。
   - `EnemyInfo.GetVisibilityChangeSpeedK`（`GA!0x1A9F820`, `10` 采样 = `0.11%`）：每 Bot × 每敌人 × 每次视觉 Tick 都调用 `GetWeatherK -> LookSensor.GetRainIntensity -> WeatherControllerRs.get_WeatherCurve`（`6` 采样 = `0.06%`），尽管天气/雨量全图每帧是同一个全局标量！
   - `EnemyInfo.CheckLookEnemy`（`GA!0x1A9D210`）：在比较距离与 `VisibleDist` 前就执行两次 `BifacialTransform.get_position` 和 `BotEnemiesController.UpdateFor`，在 30 AI 混战地图呈 $O(N \times E)$ 增长。

#### (3) WPR #4 实测成本与预期收益
- **WPR #4 实测**：
  - `AITaskManager` 总计 **`100 / 9,382 = 1.07%`**（`~0.127 ms/帧`），其中 `LookSensor.UpdateLook` 占 **`86 / 9,382 = 0.92%`**（`DoCastAndCacheObstacles` `0.37%`、`EnemyPart.get_Position` `0.14%`、`GetVisibilityChangeSpeedK` `0.11%`、`GetPartRaycastTarget` `0.09%`、`CheckCanShoot` `0.04%`）。
- **预期净收益**：
  - 纯「真屎山」修复（零分配重写 `UpdateGroup` + 缓存天气系数 + 缓存 `BodyPartCollider` Transform + 距离前置剪枝）：**`0.20% – 0.30%`**（`0.025 – 0.036 ms/帧`）
  - 叠加「代价取舍」（动态放大远距/非交火 Bot 在 `AIRegularTaskGroup` 中的 `DefaultUpdatePeriod (+0x10)`，如远距 Bot 视觉周期 ×1.5–2.0）：额外 **`0.20% – 0.30%`**
  - **合计**：**`0.35% – 0.55%`**（`0.04 – 0.065 ms/帧`）

#### (4) 接管方案、保留语义与风险评估
- **零分配重写 `AIRegularTaskGroup.UpdateGroup`（`GA!0x1B97740`）**：完全在 Rust 中以零堆分配实现该环形时间片调度器（结构体字段全部已反汇编确认：`+0x10 DefaultUpdatePeriod`, `+0x14 AverageTaskCount`, `+0x18 MaxUpdatePeriod`, `+0x20 Datas`, `+0x28 DataById`, `+0x34 _lastHandledIndex`），直接调用 `IAITaskUpdatable` 接口槽，消除 100% 闭包堆分配。
- **缓存全局天气参数**：Hook `LookSensor.GetRainIntensity`（或 `EnemyInfo.GetWeatherK`），每 2 秒刷新一次全局浮点缓存。
- **风险**：视觉周期放大仅适用于 >80m 且无活跃目标的 Bot，避免影响近距遇敌索敌速度（明确标记为「代价取舍」）。

#### (5) 验证方法
- 立交桥 30 AI 录制 WPR 对比 `AITaskManager` 采样数与 Managed Heap 分配速率，同时在开放长通道（立交桥主廊）验证 Bot 发现玩家距离与反应时间。

---

### P2-05【混合：去分配真屎山 + 缓存取舍】`ShootData.CheckFriendlyFire -> GetHittedPlayer` 85 Hz 无缓存友军射线与 `new RaycastHit[1]` 堆分配

#### (1) 函数名、RVA 与反汇编元数据
| 目标函数 | RVA | 大小 | ICF | Xrefs | Prologue (20B) |
|---|---|---|---|---|---|
| `ShootData.CheckFriendlyFire(Vector3, Vector3)` | `GA!0x1B90380` | `720B` | `1`（唯一） | `2` | `48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 50 80 3D 6B 9A A5` |
| `ShootData.GetHittedPlayer(Vector3, Vector3, Single)` | `GA!0x1B910B0` | `1024B` | `1`（唯一） | `1` | `48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 60 80 3D A6 8D A5` |

#### (2) 屎山逻辑描述与反编译伪代码
```csharp
// ShootData.GetHittedPlayer (GA!0x1B910B0) — 每帧由 Shoot.UpdateNodeByBrain -> CheckFriendlyFire 调用 (85 Hz!)
Player GetHittedPlayer(Vector3 from, Vector3 to, float sphereRadius) {
    if (sphereRadius > 0f) {
        RaycastHit[] buf = new RaycastHit[1]; // +0x039B call 0x660E50: 每次调用在 GC 堆分配长度为 1 的数组!!
        if (Physics.SphereCastNonAlloc(from, sphereRadius, dir, buf, dist, mask) > 0)
            return _gameWorld.GetPlayerByCollider(buf[0].collider);
    } else {
        if (Physics.Linecast(from, to, out RaycastHit hit, mask)) // 每帧触发 SyncTransforms + PhysX Linecast!
            return _gameWorld.GetPlayerByCollider(hit.collider);
    }
    return null;
}
```
- **真屎山部分**：`sphereRadius > 0` 分支竟为了调用 `SphereCastNonAlloc`（本意就是避免分配！）而在函数内 **`new RaycastHit[1]`**，完全违背 `NonAlloc` API 设计初衷；且当 Bot 所在的 `BotsGroup` 只有 1 名成员（独狼 Scav/PMC，根本不存在任何队友！）时，仍旧每帧发射完整友军检测射线！
- **代价取舍部分**：多人群组交火时，每帧（85 Hz）以完全相同的枪口/目标线段发射 `Linecast` 与 `GameWorld.GetPlayerByCollider`。

#### (3) WPR #4 实测成本与预期收益
- **WPR #4 实测**：`ShootData.GetHittedPlayer` 占 **`49 / 9,382 = 0.52%`**（`~0.062 ms/帧`），其中 `16` 采样（`0.17%`）为 `SyncTransforms`（与 P1-01 重叠），**`33` 采样（`0.35%`）为纯 PhysX Raycast + 碰撞体反查**。
- **预期净收益**：**`0.25% – 0.40%`**（去除与 P1-01 重叠后独立净收益约 **`0.22% – 0.28%`**，大规模混战期更高）。

#### (4) 接管方案、保留语义与风险评估
- **Rust Hook `ShootData.CheckFriendlyFire`（`GA!0x1B90380`）**：
  1. **零副作用短路（真屎山）**：检查 `owner.BotsGroup.MembersCount <= 1`（或群组内无其他存活友军在射界 20° 锥形内）时，直接返回 `false`（无队友可误伤，直接省掉 100% 射线！）。
  2. **有队友时短窗口缓存（代价取舍）**：按 `ShootData*` 缓存 45ms（~22 Hz），当瞄准方向偏转 `> 3°` 或有队友距射线 `< 1.5m` 时立即失效重测。
- **保留语义**：单人 Bot 行为 100% 等价；小队 Bot 仍正常规避友军火力（误伤防线不破）。

#### (5) 验证方法
- 立交桥 30 AI（含 Boss 卫队或 PMC 小队）交火测试，对比 `ShootData.GetHittedPlayer` 采样下降 > 70%，观察小队 AI 是否出现友军误伤。

---

### P2-06【混合】`CoverPointMaster.GetCoverPointMain` 每次分配 `Func` 委托 + `PmcUsec/BearLayer.CheckEnemyStatus` 占全游戏 93% 掩体射线

#### (1) 函数名、RVA 与反汇编元数据
| 目标函数 | RVA | 大小 | ICF | Xrefs | Prologue (20B) |
|---|---|---|---|---|---|
| `CoverPointMaster.GetCoverPointMain(CoverSearchData, Boolean)` | `GA!0x1B59730` | `496B` | `1`（唯一） | `51` | `48 89 5C 24 18 48 89 6C 24 20 57 48 83 EC 40 80 3D 37 06 A9` |
| `PmcUsecLayer.CheckEnemyStatus()` | `GA!0x1729900` | `1104B` | `1`（唯一） | `7` | `40 53 48 83 EC 50 80 3D 84 EB EB 05 00 48 8B D9 0F 29 74 24` |
| `CoverFindLibrary.CheckCanShotHide(...)` | `GA!0x1B52740` | `1264B` | `1`（唯一） | `1` | `48 89 5C 24 18 48 89 74 24 20 55 57 41 57 48 8D 6C 24 E1 48` |

#### (2) 屎山逻辑描述与反编译伪代码
- WPR #4 `CoverPointMaster` 总计 `27` 采样（`0.29%`），其中 **`25 / 27`（93%！）全部来自 SPT PMC AI 的 `PmcUsecLayer.CheckEnemyStatus`（13）和 `PmcBearLayer.CheckEnemyStatus`（12）**。
- `CheckEnemyStatus`（`GA!0x1729900 +0x0099`）虽有 `1.0s` 冷却，但每次触发都会穿透 `CoverPointMaster.GetCoverPointMain -> CoverFindGraphSearchData.GetCover -> CoverFindLibrary.CheckCanShotHide -> AIUtility.CanShootToTarget -> Physics.Raycast` 连续扫描大量候选掩体点（每个掩体发射一条射线判断能否打到敌人）。
- 同时，`CoverPointMaster.GetCoverPointMain`（`GA!0x1B59730 +0x00C5`）每次调用都在堆上分配一个新的 `Func<CoverSearchData, CustomNavigationPoint>` 委托实例包装 `this.GetCoverPointMain2`，51 个调用点全部中招！

#### (3) WPR #4 实测成本与预期收益
- **WPR #4 实测**：`CoverPointMaster` = **`27 / 9,382 = 0.29%`**（`~0.034 ms/帧`），其中 `AIUtility.CanShootToTarget -> Physics.Raycast` 占 **`20` 采样（`0.21%`）**。
- **预期净收益**：**`0.15% – 0.22%`**（`0.018 – 0.026 ms/帧`）。

#### (4) 接管方案、保留语义与风险评估（分类：去委托分配为**「真屎山」**，延长冷却为**「代价取舍」**）
- 在 Rust 中 Hook `PmcUsecLayer.CheckEnemyStatus`（`GA!0x1729900`）及其 Bear 对称方法：当当前掩体未失效且敌人距上次位置位移 `< 2.0m` 时，将检查间隔 `[this+0xC0]` 从 `1.0s` 放宽至 `2.5s`（在 `HoldPosition` 架枪状态减少 60% 掩体图搜索射线）；并缓存 `CoverPointMaster` 的单实例 `GetCoverPointMain2` 委托。

#### (5) 验证方法
- 立交桥 30 AI（高 PMC 比例）录制 WPR，验证 `CoverPointMaster` 采样下降 > 50% 且 PMC 仍正常换掩体推进。

---

### P2-07【真屎山 + 取舍】`BotPathFinderCorePoints.FindPath` 每次寻路新建带 C++ Finalizer 的 `NavMeshPath` + `BotMover.SetPlayerToNavMesh` 频繁贴地射线

#### (1) 函数名、RVA 与反汇编元数据
| 目标函数 | RVA | 大小 | ICF | Xrefs | Prologue (20B) |
|---|---|---|---|---|---|
| `BotPathFinderCorePoints.FindPath(Vector3, Vector3, out Vector3[])` | `GA!0x1AE27C0` | `592B` | `1`（唯一） | `7` | `48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 48 83 EC 40` |
| `BotMover.SetPlayerToNavMesh(Vector3, Vector3, Boolean)` | `GA!0x1AC7C10` | `8352B` | `1`（唯一） | `0`（`DirectApplyMotion`） | `40 55 53 56 41 56 48 8D 6C 24 B8 48 81 EC 48 01 00 00 80 3D` |

#### (2) 屎山逻辑描述与反编译伪代码
```csharp
// BotPathFinderCorePoints.FindPath (GA!0x1AE27C0 +0x0045..+0x0134)
static bool FindPath(Vector3 f, Vector3 t, out Vector3[] corners) {
    NavMeshPath path = new NavMeshPath();   // +0x0045 il2cpp_object_new + +0x0075 C++ Native 分配 + 注册 Finalizer!!
    path.ClearCorners();                    // +0x0080 对刚 new 出来的空对象调 ClearCorners (纯多余 ICALL!)
    if (NavMesh.CalculatePath(f, t, -1, path) && path.status == NavMeshPathStatus.PathComplete) {
        corners = path.corners;             // 分配托管 Vector3[]
        return true;                        // path 直接丢弃，等 GC Finalizer 线程回收 C++ 内存!!
    }
    corners = null; return false;
}
```
- **真屎山**：`FindPath` 是单线程主线程同步方法，完全可以复用一个全局/静态 `NavMeshPath` 对象（`ClearCorners()` 本就是为复用而设计的！），BSG 却每次 `new NavMeshPath()` 触发 C++ `malloc` + GC Finalizer 队列登记，然后还脱裤子放屁调一次 `ClearCorners()`！
- **`BotMover.SetPlayerToNavMesh`（`GA!0x1AC7C10`）**：在 `Player.LateUpdate -> DirectApplyMotion` 中每帧对移动中的 Bot 调用 `FindSamplePoint`（`NavMesh.SamplePosition`, `14` 采样 = `0.15%`）+ `SetPosition -> CastFromPos`（`Physics.Raycast`, `17` 采样 = `0.18%`），合计 `33 / 9,382 = 0.35%`。当 Bot 在同一水平平面短距离匀速移动时（水平位移 `< 0.15m` 且上次命中静态地面），隔帧复用贴地高度可削减 40%–50% 射线（**「代价取舍」**）。

#### (3) WPR #4 实测成本与预期收益
- **WPR #4 实测**：`BotMover.SetPlayerToNavMesh` = **`33 / 9,382 = 0.35%`**，`BotPathFinderCorePoints.FindPath` = **`13 / 9,382 = 0.14%`**（合计 **`0.49%`**，`~0.058 ms/帧`）。
- **预期净收益**：**`0.15% – 0.25%`**（`0.018 – 0.030 ms/帧`）+ 显著降低 GC Finalizer 压力。

#### (4) 接管方案、保留语义与风险评估
- Hook `BotPathFinderCorePoints.FindPath`（`GA!0x1AE27C0`）：在 Rust 中复用单一持久化 `NavMeshPath` 实例（GCHandle 固定，调用 `ClearCorners` -> `CalculatePath` -> `get_corners`），**100% 语义等价（「真屎山」）**。
- `SetPlayerToNavMesh`（`GA!0x1AC7C10`）：对远距（>60m）匀速移动 Bot 按位移阈值（`0.15m`）复用上次地面高度 Y（**「代价取舍」**，斜坡/楼梯检测到 `|dy| > 0.05` 时立即回退逐帧采样）。

#### (5) 验证方法
- 立交桥/海关 30 AI 跑图验证无 AI 浮空或卡地，WPR 核查 `SetPlayerToNavMesh` 与 GC Finalizer 采样下降。

---

### P2-08【静态 GC / 突发卡顿隐患 — `需运行时计时验证`】掩体体素环与选敌高频集合分配

| 函数 | RVA | ICF | 屎山缺陷 | 分类 | 收益 |
|---|---|---|---|---|---|
| `BotCoversData.GetClosePoints` | `GA!0x08BFFD0` | `1` | 每次调用分配 `new List<CustomNavigationPoint>()`，并在 `step = 1..maxStep` 循环中调用 `GetVoxelesInRadius(step)` | 「真屎山」 | `需运行时计时验证`（团战突发 GC） |
| `BotCoversData.GetVoxelesInRadius` | `GA!0x08C0A90` | `1` | 每扩张 1 个体素环（10m）都 `new List<NavGraphVoxelSimple>()`，半径 50m 的一次 `GetClosePoints` 连续分配 6 个 List！ | 「真屎山」 | `需运行时计时验证` |
| `BotEnemyChooser.FindDangerEnemy` | `GA!0x1A992F0` | `1` | 每次调用连调 2 次 `AILogger.get_Instance()`，且无条件 `new List<EnemyInfo>()` | 「真屎山」 | `需运行时计时验证`（WPR #4 仅 `1` 采样） |

> **运行时计时验证方案（Harmony）**：挂钩 `BotCoversData.GetClosePoints` 与 `BotEnemyChooser.FindDangerEnemy` 统计每秒调用次数、平均返回点数与总耗时，仅当大地图（如街区 40+ AI 混战）调用频率 > 50 次/秒时纳入 Rust 池化接管。

---

## 2. 优先级 2「已排查无问题 / 误报排除」清单

| 函数 / 模块 | RVA | WPR #4 采样 | 排查结论 |
|---|---|---|---|
| `BotGroupHostility.UpdateHostilityStatusForAllPlayers` | `GA!0x1BA5A40` | `0 (0.00%)` | **已被 v1.0.0 `M4-G1c` 彻底解决**，无需改动 |
| `BotStandBy.Update` | `GA!0x0C1DB10` | `0 (0.00%)` | 内部已有 `10.0s` 冷却定时器（`[this+0x24]`），无每帧开销；但原版休眠触发距过大，室内图很少进入 Standby |
| `BotLocalAvoidance.ManualUpdate` | `GA!0x1ABEFE0` | `2 (0.02%)` | 仅遍历所在体素局部邻居列表，开销极低，无需干预 |
| `BotWeaponManager.ManualUpdate` | `GA!0x0DA95C0` | `4 (0.04%)` | `CheckGrenade`（虽含 `Inventory.GetPlayerItems -> Enumerable.OfType -> new List`）受脏标记 `[rcx+0x58]` 保护，仅投掷/拾取变化时执行，非每帧热路径 |
| `BotGroupWarnData.UpdateDistToScavsPlayersAndWarnIntruders` | `GA!0x0A5A330` | `0 (0.00%)` | 立交桥采样为 0（仅 Boss 警告逻辑触发），存在 `new List` 分配但调用频率极低 |
| `BotFriendChecker.ManualUpdate` | `GA!0x1B196C0` | `4 (0.04%)` | 轻量检查，不值得接管 |
| `EFT.BotMemory.ManualUpdate` | — | `6 (0.06%)` | 轻量状态维护，正常开销 |
| `BotSteering.Steering` | — | `18 (0.19%)` | 正常转向插值，动辄节流会造成 AI 转头鬼畜，不建议碰 |
| `BotGrenadeController` 回调链 | `GA!0x0A56190` | `6 (0.06%)` | 仅投雷动画事件触发切枪，非热点 |
