# v3.3.1 里程碑验收 & v3.3.2+ 真正异步多核流水线开发计划

> **日期**：2027-01-03  
> **当前基线 Commit**：`8b2417b` (`refactor(native): v3.3.1 Rust foundation rewrite (107 -> 0 static mut)`)  
> **核心铁律**：零行为失真（拒绝用节流/缓存拐杖改变塔科夫 AI 本质），以硬件物理极限（8C/16T 带宽与周期）为尺子，只保留实测收益。

---

## 一、v3.3.1 已完成与实测验收

### 1. Rust 原生地基重构（Phase A / B1 / B2 / C 全部落地）
- **全局可变状态归零**：`static mut` **107 → 0**，已从 `lib.rs` 移除 `#![allow(static_mut_refs)]`，由 Rust 2024 编译器硬性约束。
- **类型与生命周期加固**：`enum` `0 → 14`、`impl Drop` `0 → 4`、`Result<...>` `14 → 25`，C# FFI ABI 100% 保持不变。
- **新增核心模块**：
  - `src/sync_primitives.rs`：`CachePadded`、`DoubleBuffer`、`TripleBuffer`、`SpscRing`、`EntityHandle`、`GenerationalTable`、`MainThreadCell`。
  - `src/il2cpp_ptr.rs`：`TypedPtr<Tag>`、`UntrustedNativePtr::verify_vtable -> Option<VerifiedNativePtr<Tag>>`。
  - `src/hook.rs`：RAII `ActiveHook` / `HookGroup` 与事务型 `HookTransaction`（任一复合钩子失败自动 LIFO 回滚）。
- **根治历史并发/内存隐患**：
  - `HEARING_RING` 数据竞争 → `SpscRing<HearingEvent, 64>` + 主线程快照窗口。
  - `McPool` worker 共享 `&mut` 别名 UB → `PoolBufferPair` 不相交裸指针写入。
  - `SyncAnimTable` 野指针 UAF → `DoubleBuffer` + `UntrustedNativePtr<AnimatorTag>::verify_vtable`。
  - 所有热点 detour 保证在调用 `orig(...)` 前释放 `MainThreadCell` 借用，杜绝重入 aliasing UB。

### 2. 海关整局实测与 3-Boss F8 基准数据（2027-01-03）
- **稳定性**：`InstalledMask=0xFFFFFFFFFFF`（44/44 钩子全部验证通过），整局跑完 `KinSteps=212,660`、`ArmsLateSkip=579,868`、`BatchRays8C=199,158`，零报错、零崩溃、退图清理干净。
- **4 份 F8 报告对照（`HookTier=Off`，存活 AI 25–27）**：

| 报告时间 | Avg / 1% Low FPS | 帧时间 Avg / P99 | PiP 开镜 | 交火 AI | ActiveNonT3 (T0/T1/T2/T3) | OpticWakes |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: |
| `01:20:45` | **90.6 / 56.2** | `11.03 / 13.78 ms` | OFF | 6.0 | `0.2` (0 / 0 / 0.2 / 26.8) | 2 |
| `01:23:01` | **92.2 / 40.2** | `10.85 / 16.16 ms` | OFF | 3.6 | `0.3` (0 / 0 / 0.3 / 25.7) | 16 |
| `01:23:55` | **77.8 / 50.9** | `12.86 / 18.99 ms` | OFF | 3.1 | `2.7` (0.2 / 0.2 / 2.4 / 22.3) | 20 |
| `01:24:14` | **41.2 / 21.9** | `24.28 / 39.81 ms` | ON (100%) | 8.3 | **`8.2` (1.0 / 6.7 / 0.5 / 16.9)** | **40** |

- **暴露的核心硬瓶颈（`01:23:55 → 01:24:14` 19 秒 3-Boss 团战窗口）**：
  1. **T0/T1 全速交火 AI 暴涨到 8.2 个**，所有 T3 节流失效，全部同步回压主线程。
  2. **视觉射线缓存 66% Miss**（`+3,823 Miss` vs `+1,944 VisHit`），大量回退到主线程同步 `Physics.Linecast`。
  3. **主线程同步寻路尖刺**：19 秒内 `+161` 次 `NavMesh.CalculatePath`（~8.5 次/秒），直接砸出 `P99 = 39.81 ms`。
  4. **`McPool` 未启用**（`Flags=0xDBFFFFFFFFF`，Bit 41 为 0，`McDispatches=0`）。
  5. **PiP 高倍镜双渲染 + `OpticWakes=40`** 与 Boss 团战叠加，帧时间翻倍（`+11.42 ms`）。

---

## 二、下一步开发计划（v3.3.2+ 真正异步多核流水线）

### Step 0：切开 `+11.42 ms` 的精确归因（半小时，先量后改）
- **动作**：在海关 3-Boss / 工厂高密交火 + PiP 开镜场景下抓 1 份 **WPR 火焰图**（或 `HookTier=Basic` F8），把第 4 份报告多出来的 `11.42 ms` 精确拆分到：
  - `Physics.Linecast` / `BotVision` 占几毫秒；
  - `NavMesh.CalculatePath` / `BotPathFinder` 占几毫秒；
  - `Animator::UpdateAvatars` / `FBBIK` 占几毫秒；
  - PiP 双相机渲染（`Camera.Cull` + Shadow + RenderThread）占几毫秒。
- **验收标准**：拿到精确毫秒账本，杜绝盲猜优化顺序。

### Milestone 1（`v3.3.2`）：同帧并行 `RaycastCommand` 视觉/掩体管线
- **目标**：干掉 Boss 团战时 66% 的视觉射线 Miss 和主线程同步 `Physics.Linecast`，且 **0 帧延迟、0 视觉失真**。
- **设计要点**：
  - 将“上一帧探测缓存（`V3.2-RAY`）”升级为**本帧两阶段批量管线**：
    - **Phase 1（帧初 / 决策前收集）**：对所有 T0/T1 交火 AI + Boss 的多部位（头/胸/四肢）视线与掩体检测，批量组装进双缓冲 `RaycastCommand` 池（52B 布局已由 `LayoutVerifier` 验证）。
    - **Phase 2（8-Core Unity JobWorker 并行）**：单次 `RaycastCommand.ScheduleBatch` 交给 8 个物理核同帧算完；在 `BotVision` 消费点直接读取本帧 `RaycastHit` 结果，彻底消除跨帧过期导致的 66% Miss。
  - **压测验收**：3-Boss 交火下视觉射线命中率 > 90%，主线程 `Physics.Linecast` 耗时下降 > 60%，AI 对楼梯/掩体/高低差敌我识别 100% 与原版一致。

### Milestone 2（`v3.3.3`）：Unity 6 异步 `NavWorld` / `NavQueryBuffer` 寻路
- **目标**：把主线程每秒 8–10 次的同步 `NavMesh.CalculatePath` 尖刺挪到工作线程，压平 `P99 = 39.81 ms` 卡顿。
- **设计要点**：
  - 基于 Unity 6 `UnityPlayer.dll` 逆向确认 `NavMeshQuery` / 并发只读 `NavMesh` 锁粒度，构建跨帧异步寻路请求队列（复用 `SpscRing` + `GenerationalTable` 代际句柄防 AI 死亡/销毁 UAF）。
  - 寻路请求在帧内入队，后台线程计算路径，完成后通过意图队列回写到 `BotPathFinderCorePoints`，支持紧急近身/受击路径抢占。
  - **压测验收**：Boss 战术绕后团战期间 `P99` 帧时间显著收敛，无寻路卡死、无穿墙、无野指针崩溃。

### Milestone 3（`v3.4.0`）：无损双缓冲快照驱动 `McPool`（淘汰有损节流拐杖）
- **目标**：正式激活并升级 Bit 41 `McPool`，把 AI 感知、敌我/仇恨评估、掩体评分与听觉事件彻底迁到 Rust 后台多核，逐步淘汰 `HostMs=250` 这类会改变 AI 反应速度的有损节流。
- **设计要点**：
  - 主线程帧末打包只读 `WorldSnapshot` 写入 `TripleBuffer`（实体通过 `EntityHandle` 代际索引，彻底隔离裸指针生命周期）。
  - Rust Worker 池无锁消费最新快照，并行计算所有 AI 的威胁度、听觉定向（`SpscRing<HearingEvent>`）、40m CSR 掩体评分与战术意图，结果写回跨帧意图队列。
  - 主线程只做极轻量的意图提交，彻底释放主线程。
  - **压测验收**：关闭 `HostMs=250` 节流后，3-Boss + 25+ AI 混战反应速度与原版完全一致，且 `Avg FPS` 与 `1% Low` 优于 v3.2.0。

---

## 三、明天新开对话框的快速启动口令

明天新开会话时，直接发：
> “读一下 `docs/19_V331_Complete_And_V332_Async_Plan.md`，我们接着推进 Step 0 / Milestone 1。”
