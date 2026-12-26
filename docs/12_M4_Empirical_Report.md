# M4 / `v1.0.0` 终局实证验收报告（Rust 原生引擎直击：`UnityPlayer.dll` C++ + `GameAssembly.dll`）

- **归档版本**: **`v1.0.0`**（对应实机验证通过的 `v0.5.1` 二进制构建，零未测代码变动）
- **测试日期**: `2026-12-26`
- **目标环境**: Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP `unity-cheat-proof`）+ SPT `5.0.0` + BepInEx 6 IL2CPP (`.NET 10`)
- **测试硬件**: Intel Core i7-11800H (8C/16T, 4.6 GHz) + RTX 3060 Laptop 6GB + 16 GB DDR4-3200（32 GB 固定 `pagefile.sys`）+ Windows 11 24H2 (`26100`)
- **原生工具链**: `rustc 1.101.0` / `cargo 1.101.0` (`x86_64-pc-windows-msvc`)，零第三方依赖自研 `cdylib` (`SPTMultiCoreAI_Native.dll`, `168,960 B`)

---

## 1. 同机位四阶段闭环实测账本（Interchange 商场内部，`HookTier=Off`）

以下 5 份报告均采集自同一局 Interchange 商场内部（`Shopping_Mall_Scripts`），其中后 4 份为**完全相同站位、27 活跃 AI、`Combat=1.0`、`LOD=0/1/0/26`** 下的连续 `Insert` 热切往返实测：

| 阶段 | 采集时间 | 场景负载 | **Avg FPS** | **1% Low FPS** | **Avg 帧时间** | **P50 / P95 / P99** | 较原版 `Off` 提升 |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| **`Off`（原版）** | `10:22:58` | 28 AI, `W=15` | `56.5` | `47.9` | `17.69 ms` | `17.54 / 19.46 / 20.51 ms` | 基准 |
| **`M1c_FullM1`** | `10:23:06` | 27 AI, `W=15` | `79.1` | `68.3` | `12.63 ms` | `12.45 / 13.85 / 14.57 ms` | **`+22.6 FPS (+40.0%)` / `-5.06 ms`** |
| **`M3_FullM3`** | `10:23:13` | 27 AI, `W=8` | `86.0` | `70.6` | `11.62 ms` | `11.51 / 12.88 / 14.03 ms` | **`+29.5 FPS (+52.2%)` / `-6.07 ms`** |
| **`M4_FullM4` (`v0.5.0` 交火态)** | `10:22:39` | 28 AI, `Cbt=5` | **`90.8`** | **`75.7`** | **`11.02 ms`** | `10.90 / 12.28 / 12.65 ms` | **`+34.3 FPS`**（5 AI 实时交火） |
| **`M4_FullM4` (`v0.5.0` 往返)** | `10:23:22` | 27 AI, `W=8` | **`96.2`** | **`83.9`** | **`10.40 ms`** | **`10.29 / 11.54 / 11.90 ms`** | **`+39.7 FPS (+70.3%)` / `-7.29 ms (-41.2%)`** |
| **`M4_FullM4` (`v0.5.1` 新局满编)** | `10:42:43` | 30 AI, `W=8` | **`84.1`** | **`70.1`** | **`11.89 ms`** | `11.84 / 13.04 / 13.81 ms` | 30 满编新点位（同局 26 AI 交火窗达 **`92.6 FPS / 74.9 1% Low`**） |

### 关键结论
1. **较原版暴涨 `+70.3%` 平均帧与 `+75.2%` 1% Low**：同机位由 `56.5 FPS (17.69 ms)` 拉升至 **`96.2 FPS (10.40 ms)`**，1% Low 从 `47.9` 跃升至 **`83.9 FPS`**，P99 帧时间从 `20.51 ms` 暴降至 **`11.90 ms`**。
2. **仅 M4 (`M3 -> M4`) 单阶段净省 `-1.22 ms` (`+10.2 FPS / +11.9%`, 1% Low `+13.3 FPS / +18.8%`)**，并且这是在**全面加强 AI 灵动度**的前提下实现的：
   - 取消 M2 全部大脑/躯体降频（零 Harmony 挂钩）；
   - T3 门槛由 `30/40m` 放宽至 `45m` 遮挡 / `50m` 视锥外；
   - T3 动画步进由 `1/8` 串行翻倍至 **`1/4` 原生 8 核并行**，`ArmsAnimator` 100% 全频；
   - `BotGroupHostility` 刷新从 `250ms` 提速至 `100ms` (10Hz) + 受击/死亡/刷人 0 帧立刻标脏。
3. **零崩溃、零插件报错**：`v0.5.0` 与 `v0.5.1` 全部 8 个字节签名 `InstalledMask=0xFF` 一次命中，战局全程 `BepInEx\LogOutput.log` 零本插件异常（仅原版关进程销毁阶段自带的 `Player.OnDestroy` 日志）。

---

## 2. 四轮 WPR 火焰图全周期纵向演化（WPR #1 → #2 → #3 → #4）

全部 4 份 10 秒 Windows Performance Recorder 内核追踪均经离线 `EtlAnalyzer` 扣除 WPR ETW 栈回溯底噪并加载真实 OS PDB + `UnityPlayer.dll` `.pdata` + `GameAssembly.dll` IL2CPP 符号进行对齐分析：

| 核心瓶颈 / 指标（纯净游戏主线程占比） | WPR #1 (`M1c`, `W=15`) | WPR #2 (`M3 v0.4.1`, `W=8`) | WPR #3 (`M4 v0.5.0`, `W=8`) | **WPR #4 (`M4 v0.5.1`, `W=8`)** | 归属优化 |
| :--- | :---: | :---: | :---: | :---: | :--- |
| **追踪文件** | `eft_m1c_mall_cpu.etl` *(旧)* | `eft_m3_mall_cpu.etl` | `eft_m4_mall_cpu.etl` | **`eft_m4_v051_mall_cpu.etl`** | — |
| **纯净主线程采样基准** | — | `9,846` | `9,475` | **`9,382`** | 扣除 `7.7%~8.7%` ETW 噪声 |
| **`StepThrottledAnimators` (串行动画)** | `~8%` | `8.2%` | **`0.0%`** | **`0.0%`** | **`M4-U1` 彻底清零** |
| **动画总主线程 (`Step` + `DirectorUpdate`)** | `~15%` | `14.7%` | **`9.5%`** | `12.5%` *(含 T0=1 交火)* | **`M4-U1` 8 核并行（75% skip）** |
| **`UP!0x14DC540` `JobQueue::Steal` 主线程独占** | `~4%` | `3.5%` | **`2.1%`** | **`2.7%`** | **`M4-U2` TSO NOP 补丁** |
| **`UP!0x14DC540` `Job.Worker` 池独占** | — | `4.7%` | **`2.4%` (-49%)** | — | **`M4-U2` 8 核窃取开销腰斩** |
| **10s JobWorker 上下文切换** | `498,134` | `298,169` | **`216,024`** | `298,799` *(30 AI)* | `M3b (W=8)` + `M4-U2` |
| **`UP!0x143AE80` 灯光链表 `O(N)` 独占** | `~1.5%` | `1.5%` (`145`) | **`0.0%` (消失)** | **`0.0%` (消失)** | **`M4-U3` `O(1)` 精确替换** |
| **`Camera.Cull` 整块主线程占比** | `~8.5%` | `8.2%` | **`6.3%`** | **`5.8%` (-29%)** | **`M4-U3` + `M4-U4`** |
| **`GroundCollisionRaycast`** | `~3.7%` | `3.7%` | `3.1%` *(0/0 Bug)* | **`0.9%` (-71%, `77%` hit)** | **`M4-G1a` (`v0.5.1` 修复)** |
| **`GameWorld.DoWorldTick`** | — | `7.6%` | `7.2%` | **`4.8%` (-37%)** | **`M4-G1a` 带动整块暴降** |
| **`BotGroupHostility`** | `3.7%` | `0.3%` *(250ms)* | `2.0%` *(60ms)* | **`0.7%` *(100ms, 86% skip)*** | **`M4-G1c` 零桥接 + 0 帧标脏** |
| **`SetPoseLevel` / `CanStandAt`** | `~3.8%` | `2.8%` | `1.5%` *(70% blk)* | **`1.4%` *(76.4% skip)*** | **`M4-G1b` 零桥接收敛+防抖** |
| **`Update.ScriptRunBehaviourUpdate` 总计** | — | `~31%` | `30.5%` | **`25.1%` (-5.4pp)** | M4 整体组合拳净收益 |
| **`RuntimeBehaviour.Update()` 插件自耗** | — | — | `1.7%` (`157`) | **`1.2%` (`113`, -28%)** | `v0.5.1` 句柄缓存 + 内联评估 |

---

## 3. M4 Rust 原生伴生引擎 (`SPTMultiCoreAI_Native.dll`) 七大模块竣工清单

所有原生钩子均位于 [native/spt_multicore_native/](file:///d:/TKF/Client.1.3.5.1.48982/SPT-MultiCore-AI/native/spt_multicore_native/)，采用自研 `±1.5 GB` 近址中继跳板（5B `E9 rel32`）与硬件原子 16 字节 `lock cmpxchg16b` 热补丁，支持 `Insert` 键无损热切与退出时 100% 字节还原：

| 模块 | 目标地址与字节签名 | 核心机制 | 实机遥测验证（`v0.5.1`） |
| :--- | :--- | :--- | :--- |
| **`M4-U1`** | `UP!0x08EFD20` (`Animator::UpdateAvatars`) + `UP!0x10CEAD0` (`PlayableGraph::PrepareFrameJob`) | 双缓冲无锁节流表过滤 T3，保持全部 `Animator` 常开（零图重建）；未节流元素置前确保 `filtered[0]` 永远提供 1x `dt`；步进帧临时缩放 `+0x4A8` 速度并事后无条件还原 | `U1AnimSkip=75%` (`150,586 / 50,208`), `U1GraphSkip=75%`, `StepThrottledAnimators=0.0%` |
| **`M4-U2`** | `UP!0x14DC704` & `UP!0x14DC901` (`JobQueue::Steal`) | 严格保留 `pop()` Store-Load 屏障（`0x14DC5A8`），仅将两处纯 Load-Load 的 `lock or dword [rsp], 0` 可逆替换为 5B NOP（x86-64 TSO 硬件保证 Load-Load 有序） | `U2TSO=ON`，Worker 池 `UP!0x14DC540` 独占耗时腰斩（`4.7% -> 2.4%`） |
| **`M4-U3`** | `UP!0x143AEA3` (`Camera.Cull` 灯光计数循环) | 入局自动探针校验双向链表长度与紧致数组计数 `*(u32*)(LightManager+0x1C)`；仅在精确安全上界通过后替换为 `mov esi, [rax+0x1C]` + NOP；退局自动还原 | 实测 `1478/1478`、`1468/1468`、`1435/1435` 精确一致；`UP!0x143AE80` 降至 `0.0%` |
| **`M4-U4`** | `UP!0x12E9340` (`LODGroupManager::CalculateLODsJob`) | Rust `AVX2 + FMA` 8 路向量化 + 平方距离预剔除免 `vsqrtps` 整块写零快路径 + `#[cold]` 隔离混合淡入回调，消除快路径寄存器栈溢写 | `103,168` 批次，`75.3%` 命中快路径（`292M fast / 96M fb`） |
| **`M4-G1a`** | `GA!0x0888A90` (`MovementContext.GroundCollisionRaycast`, `ICF=1`) | 三重校验（`_player != MainPlayerPtr && !IsYourPlayer(+0xCA1) && AIData(+0xAF0) != 0`）+ 48 字节 Unity 6000.5 `RaycastHit`（8B `EntityId`）平地 `80ms / 0.14m` 直接映射缓存，主角 100% 不碰 | `G1Gnd=77%` (`95,789 / 124,947`)，主线程占比 `3.1% -> 0.9% (-71%)` |
| **`M4-G1b`** | `GA!0x1AC4C90` (`BotMover.ManualUpdate`, `ICF=1`) | 尾流 `<0.03` 单帧一步收敛 + 低矮掩体顶头卡死 `150ms` 退避 + 正常起蹲 `55ms (18Hz)` 等速合并步进，保留 100% 满帧避障与碰撞检查 | `76.4%` 跳过（`63,377 / 82,950`），彻底取代 C# `CanStandAt` 钩子 |
| **`M4-G1c`** | `GA!0x1BA5A40` (`BotGroupHostility.UpdateHostilityStatusForAllPlayers`, `ICF=1`) | 零桥接 100ms (10Hz) 错峰刷新 + 枪声/受击/死亡/人数变化 0 帧立刻失效 | `Host=86%` (`66,603 / 77,359`)，主线程占比压至 `0.7%` |
| **`M4-G2`** | `Plugin.cs` | 默认关闭 M2 时跳过挂载 6 个空闲的 `AiSimPatches` Harmony/ReversePInvoke 桥接 | 0 闲置桥接开销 |

---

## 4. `v1.0.0` 已知边界、工程经验与残余观察（如实记录）

1. **为什么 RTX 3060 GPU 占用率依然无法拉满到 95%+？**
   - 经 WPR #4 证实，主线程剩余的 `10.4 ~ 11.9 ms` 已几乎没有可安全裁剪的 AI 屎山，大头全部是 Unity 引擎本身的单线程不可压缩底噪：
     - `Camera.Render` 渲染提交与 `RenderStack`：**`20.8% + 3.3% = 24.1%`**（立交桥 `180,352` 渲染器 / `90,983` 阴影投射体）；
     - `DirectorUpdateAnimation` 并行动画主线程同步与 `OnAnimatorMove`：**`12.5%`**；
     - 其他 Unity 引擎 PlayerLoop + 音频 + UI：**`16.2%`**；
     - 满血 AI 真实大脑（`AICoreController` + `LookSensor` + 物理移动 `SimpleCC.Move` / `ColliderExtrusion`）：已压至距 0-AI 空图底噪（`7.4 ms`）仅余 **`3.0 ~ 4.5 ms`**。
   - 因此当前在 i7-11800H 移动端 CPU 上已经逼近 Unity 6000.5 单线程渲染提交的物理上限，继续下探收益边际极低且风险陡增，**`v1.0.0` 在此画上圆满句号是最理性的工程收口**。
2. **已知细微残余项（已定位，无需大改，留作记录）**：
   - **`ProfilerHud` 在显示状态占 `~1.0%`（~0.1ms）**：`Repaint` 本身的 IMGUI 绘制开销不可完全归零；日常游玩按 **`F6`** 将 HUD 切换为 `Hidden` 即可直接归零（`0.0%`）。
   - **`RaidContext.RefreshAiSnapshot()` 占 `~0.8%`**：每帧遍历 `AllAlivePlayersList` 统计活跃/交火/剔除人数供 HUD 与报告展示；属于极轻诊断开销。
   - **`M4-U4` 内存带宽天花板**：立交桥 `59,542` 个 `LODGroup`（每个 104B = `6.19 MB` AoS 布局）每帧多相机遍历约 `18 MB`，L3/DDR4 带宽限制使 `sptmulticoreai_native` 自身仍占 `1.7%`（配合 `M4-U3` 共同将 `Camera.Cull` 压低 29%）。
   - **`M4-G1b` 残余 `1.4%`**：来自 `23.6%` 合法起身/顶头复检时 `CanStandAt` 内部的 PhysX 胶囊查询（`UP!0x16478E0`），为保证 AI 起蹲不穿头顶的合理底线。
3. **本周期排雷与反模式总结**：
   - **Unity 6000.5 `EntityId` = 8 字节**：`UnityEngine.RaycastHit` 实为 **48 字节**（`m_Collider` 在 `+0x28` 占 8B），不能按旧 Unity 44B 结构体拷贝。
   - **`MovementContext._isBot` (`+0x48`) 不可信**：SPT 机器人该字段恒为 `0`，必须通过 `MovementContext._player (+0x40)` 结合 `MainPlayerPtr` / `IsYourPlayer (+0xCA1)` / `AIData (+0xAF0)` 判定。
   - **严禁盲目裁剪散落物或降频中近距 AI 大脑**：M2 与 M3-Scene 已通过严格同点位对照证伪，均永久退役。
