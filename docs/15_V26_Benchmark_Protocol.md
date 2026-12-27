# V2.6 固定点位 A/B 基准规程与 WPR 录制手册（V26-P0-5 / T1 / T2）

> **目标**：消除“不同站位 / 不同可见 AI 数 / 断栈 WPR”导致的数据噪音，确保 V2.6 每一项开关与默认值调整都有可复现的同局 A/B 实测证据。

---

## 1. WPR 11s 断栈（S2）根因与新录制链路

### 根因确认（`EtlAnalyzer --diag-raw` 实证）
- 对 `logs/eft_m1c_mall_cpu.etl`（35 s）与 `logs/eft_v2_mall_cpu.etl`（55 s）直接扫描原始 ETW 事件发现：
  - 两者在停止录制时，内置 WPR `CPU` 档案均会先停掉 `CSwitch / ReadyThread / StackWalk`，然后执行长达 **~23 秒** 的 **`Microsoft-Windows-DotNETRuntimeRundown`（61 万+ 事件）+ `NGENPDB` 生成**；
  - 在这 23 秒收尾期间，`PerfInfoSample` 仍在无栈空录，导致整段 trace 的调用栈覆盖率被拉低到 31.7% / 57%。
- **修复方案（V26-T2）**：
  - 自定义档案 [tools/eft_cpu.wprp](../tools/eft_cpu.wprp)：仅保留 System Collector（FileMode，`1024 KB × 128 = 128 MB` 大缓冲），仅对 `SampledProfile` 采栈（体积缩小 ~10x、大幅降低录屏期 ETW 开销），彻底移除 `.NET Rundown`。
  - 标准脚本 [tools/record_wpr.ps1](../tools/record_wpr.ps1)：强制 `<= 20 s`、`-filemode`、`-skipPdbGen`，按 `wpr_<时间戳>_<地图>_<版本>_<标签>.etl` 命名防止互相覆盖，录完自动调用 `tools/EtlAnalyzer` 并强制校验 **栈覆盖率 ≥ 90%**（不足则报警并返回退出码 10）。

### WPR 标准命令（需管理员 PowerShell）
```powershell
# 常规 CPU + 调度分析（15 秒，推荐）
.\tools\record_wpr.ps1 -Map customs -Version v2.6.0 -Tag spin0_stl0A_allcores -DurationSec 15

# 带 FileIO / HardFault / ReadyThread 栈的深度取证（WPR-D / 卡顿唤醒源）
.\tools\record_wpr.ps1 -Map customs -Version v2.6.0 -Tag wave_io -DurationSec 15 -Profile SptCpuWaitIoProfile

# 单独离线分析已有 .etl / .etlx
.\tools\EtlAnalyzer\bin\Release\net10.0\EtlAnalyzer.exe .\logs\<trace>.etl --strict-coverage
```

---

## 2. 局内同点位 A/B 热键速查表

> 所有基准切测都在**同一局、同一固定点位、同一朝向**下进行；每次热键切换都会自动重置统计窗口与原生计数器，并在 HUD 显示 Toast 提示。

| 快捷键 | 作用 | 对应 V2.6 任务 |
| :--- | :--- | :--- |
| `F6` | 切换 HUD 模式（`Hidden / Compact / Detailed`） | 基准观测 |
| `F8` | 导出当前窗口报告 v3（`profiler_v3_*.md` + 追加 `profiler_history_v3.csv`） | **V26-P0-4** |
| `Insert` | 切换优化档位（`Off -> M1c_FullM1 -> M4_v1 -> V2_Full`） | 总收益对照 |
| `RightAlt + F8` | 切换采样窗口：**`120 帧 <-> 600 帧`**（约 10 s 基准窗口） | **V26-P0-4 / P0-5** |
| `RightAlt + F5` | 循环 Rust `WaitOnAddress` 自旋预算：**`0 -> 10 -> 20 -> 30 -> 60 us`**（`0` 会直接还原原版 `call`） | **V26-P0-1** |
| `RightAlt + F6` | 切换 Unity `JobQueue::Steal` 自旋上限：**`0x0A (原版) <-> 0x7F (补丁)`** | **V26-P0-1** |
| `RightAlt + F7` | 切换核调度策略：**`AllCores <-> CoreIsolated`** | **V26-P0-2** |
| `RightAlt + F9` | 切换 `V25M4U1ThrottleT2Parallel`（T2 躯干动画 8 核并行步长） | **V26-P0-3** |
| `RightAlt + F11` | 切换 `V25NativeVisualProp`（bit 37 原生 VisualPass/PropUpdate） | **V26-P0-3** |
| `RightAlt + F10` | 循环 `JobWorkerCount`（`7 -> 6 -> 8 -> 11 -> 15`） | 辅助复核 |

---

## 3. 固定基准点位与采样步骤（V26-P0-5）

### 3.1 海关（`custom_Scripts`）两个固定点位
1. **点位 A（高视距 / 多可见 AI）**：三层宿舍楼顶（或二/三楼外廊视野开阔处），面向 **新加油站方向**（记录第一轮 F8 的 `PlayerPos` 与 `PlayerYaw`，后续每轮核对误差 ≤ 2 m / ≤ 5°）。
2. **点位 B（中近距交火 / 场景复杂度高）**：**旧加油站十字路口**高处/掩体后，面向主干道与仓库方向。

### 3.2 每轮测量标准操作
1. 进局前确认 `HookTier = Off`（零 Harmony 计时钩子干扰），AI 数量配置固定，关闭 `MyAILimit`（或保持一致）。
2. 到达固定点位后：
   - 按 `F6` 打开 `Compact` HUD，确认 `Pos` / `Yaw` 与当前 `Vis`（可见 AI 数 `T0+T1+T2`）。
   - 按 `RightAlt + F8` 将窗口切到 **`600f`**（约 10 s）。
3. 对每个待测配置：
   - 用热键切换到目标配置（HUD 会自动重置窗口并开始从 `0/600f` 计数）；
   - 等 HUD 显示 `600f READY` 后按 `F8` 记录第 1 组，再等下一个 `600f READY` 按 `F8` 记录第 2 组、第 3 组（**每个配置连续 3 次 × 600 帧，取中位数**）；
   - 核对 `profiler_history_v3.csv` 中同点位各组的 `VisibleAI` 与 `AliveAI` 是否处于同一档（若中途 AI 数量剧烈变化，标记剔除重采）。
4. 若需记录某张图的 0-AI 基线：在无 AI 局的同一固定点位采 3 × 600f，将中位数 `AvgFrameMs` 填入配置项 `MapBaselineNoAiMs`（例如 `custom_Scripts=9.50;Shopping_Scripts=7.40`）。

---

## 4. V2.6 P0 待测实验矩阵（按优先级）

1. **V26-P0-1 自旋阶梯 A/B**（固定 `AllCores`，分两组测）：
   - 组 A（`StealSpin = 0x0A 原版`）：`SpinUs = 0 / 10 / 20 / 30 / 60`
   - 组 B（`StealSpin = 0x7F 补丁`）：`SpinUs = 0 / 20 / 60`
   - 选出最有代表性的 2 组（如 `0 / 0x0A` vs `60 / 0x7F`）各录 1 份 15 s WPR，对照 `IdleCores`、主线程 `Wait%`、封装功耗与 FPS 1% Low。
2. **V26-P0-2 核隔离对照**：在 P0-1 胜出的自旋配置下，同点位 `RightAlt + F7` 对比 `AllCores` vs `CoreIsolated`，配合 WPR 检查 `Worker Samples on Main Hot Cores / SMT Siblings` 与 `Main ReadyDelay P99`。
3. **V26-P0-3 v2.5.1 新增项单开关补证**：同点位分别用 `RightAlt + F9`（`T2Parallel`）和 `RightAlt + F11`（`NativeVP bit 37`）做 ON/OFF 对照。
