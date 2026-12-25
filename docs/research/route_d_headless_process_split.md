# 路线 D 基础调研报告：双进程核拆分（D1 原生 Headless vs D2 自研仿真 Worker）

> **调研来源**：Swarm 代理 `route-d-headless`  
> **目标版本**：Escape from Tarkov `1.3.5.1.48982`（Unity `6000.5.7f1` / IL2CPP / SPT 5.0.0）  
> **记录日期**：2026-12-25

---

## 1. 可行性评级

- **D1（EFT 原生 `-batchmode -nographics` 本地 Headless + 渲染 Client）**：
  - **16 GB RAM 单机（本测试机）**：🔴 **红灯（不可行/物理内存必爆）**。技术链路可跑通，但单机双开两个 EFT 实例内存超标，且无法通过运行时 Mod 裁剪压到 2~4 GB。
  - **32 GB+ RAM（强依赖大虚拟内存）或 64 GB / 异机双开**：🟢 **绿灯（且无需重复造轮子）**。社区 **Fika 3.0.0 + Fika Headless 2.0.0** 已适配 SPT 5.0.0 / Unity 6 IL2CPP (`1.3.5.1.48982`)，可直接使用。
- **D2（自研极简无渲染仿真 Worker + 共享内存 IPC）**：
  - **完整替代 AI+物理权威仿真**：🔴 **红灯（工程量与维护成本失控）**。为了绕开双倍资源加载，等价于脱离 Unity 从零重写 EFT 弹道/碰撞/门/AI 行为树 + 完整同步桥，个人/小团队 ROI 极低。
  - **仅做轻量算子卸载（寻路/掩体/纯数学）**：🟡 **伪需求（不如同进程路线 A/B）**。同进程 C# ThreadPool / Rust DLL + `RaycastCommand` 无需跨进程 IPC 与状态同步，可直接获得同等算力红利。

---

## 2. 本地实证架构入口清单（EFT `1.3.5.1.48982` + SPT 5.0.0）

1. **SPT 5.0 本地局接管机制（`BepInEx\plugins\sptushonka\`）**：
   - `SPTushonka.SinglePlayer.dll`：借助 BSG 原生官方 PvE 本地模式，极轻量接管。`ForceRaidModeToLocalPatches` Hook `EFT.TarkovApplication.LocalGameMatching` 与 `GamePrepare`，强制写入 `_raidSettings.RaidMode = ERaidMode.Local`、`IsPveOffline = true`；`DisableUseBSGServersCheckbox` 禁用在线选项；`SPTushonka.Core.dll` 重定向 `UnityWebRequest.SendWebRequest` 到本地 `SPT.Server.exe`。
   - 启动约束：`BepInEx\patchers\sptushonka-prepatch.dll` (`StartupChecks.Run`) 会校验是否经 Launcher 启动；`EscapeFromTarkov_Data\boot.config` 含 `single-instance=`。
2. **EFT 客户端联机与观测体系（`BepInEx\interop\Assembly-CSharp.dll` 等）**：
   - **完整保留客户端联机收发与观测玩家体系**：
     - 对局入口：`EFT.TarkovApplication`（`LocalGameCreate` / `NetworkGameCreate`）、`EFT.LocalGame : BaseLocalGame<EftGamePlayerOwner>`（`ClientLocalGameWorld` + `BotsController` + 重量级 `EFT.LocalPlayer : EFT.Player`） vs `EFT.EftNetworkGame : CommonNetworkGame<...> : NetworkGame<T>`（`ClientNetworkGameWorld` + `ClientPlayer` + `ObservedPlayerControllers`）。
     - 网络协议栈：`EFT.NetworkGameSession`、`EFT.ConnectionClient`、`EFT.Network.NetworkClient` / `NetworkServer`（底层传输）、`NetworkPackets.dll`、`NetworkPackets.Serialization.dll`、`Client2ServerPacket`、`GameWorldPacket`。
     - **关键发现（`EFT.NextObservedPlayer` 已深度多核 Burst/Job 化）**：`ObservedPlayerView` **直接继承 `MonoBehaviour, IPlayer` 而非重量级 `EFT.Player`**；自带 `ObservedPlayerMessageReceiver`（`JobHandle _processHandle`、`ObservedPlayerSnapshotMessagePrepareJob`、`ObservedPlayerCommandsProcessJob`、`ObservedPlayerInterpolationJob`）与 `IkBatchScheduler` / `SceneIkBurstPipeline`（`ObservedPlayerFullBodySolveJob`、`ObservedPlayerLimbSolveJob`、`ObservedPlayerIkProcessJob` + `UseSimplifiedSkeleton` + `ObserverPlayerCulling`）。这解释了为何联机/Fika 渲染端不仅免去大脑 7.4ms，连肉体层 9.2ms 也会断崖式下降。
   - **关键缺失**：全量扫描确认客户端二进制**不含 BSG 权威服务端对局类**（无 `ServerGame` / `ServerWorld` / `ServerPlayer`）。因此 D1 只能像 Fika 一样在 Headless 端魔改 `LocalGame`（`CoopGame`）跑 AI，再向渲染端推包驱动 `ObservedPlayerView`（或自定义远程实体）。
3. **本地硬盘资产分布实证（决定 D1 无法压到 2~4 GB 的根本原因）**：
   - 地图与核心主场景资产直接烘焙在 `EscapeFromTarkov_Data` 根目录（非外部 Bundle）：`level*`（774 个，**3.20 GB**）+ `sharedassets*.assets`（**4.27 GB**）+ `sharedassets*.assets.resS`（**17.79 GB**）+ `sharedassets*.resource`（**2.72 GB**）+ `resources*`（**2.72 GB**），合计 **30.70 GB**。
   - 外部 `StreamingAssets\Windows\assets`（**39.82 GB**，`Windows.json` 7059 个 Bundle，由 `Diz.Resources.EasyBundle` 加载）主要是动态物件：items 17.07 GB、weapons 8.81 GB、audio 4.39 GB、characters 3.09 GB、hands 2.45 GB、location_objects 1.79 GB。

---

## 3. 16 GB vs 32 GB 内存与维护成本实话实说

- **为何 D1 在 16 GB RAM 必爆且无法靠跳过贴图/Mesh/Audio 压到 2~4 GB**：
  1. `EscapeFromTarkov.exe` 是以 **Desktop Client**（而非 Unity Dedicated Server）目标构建，`-batchmode -nographics` 仅跳过 GPU 初始化与渲染，**不会**跳过 `SceneManager.LoadScene` 对内置 `sharedassets*.assets/.resS/.resource` 的反序列化加载。
  2. 运行时通过 Hook `Diz.Resources.EasyBundle.Load` 跳过部分音频/皮肤/装备外部 Bundle，以及借助 `SPT-EngineFixes` / `Yet Another Optimization Mod` 做主动 GC 与清理死 Mesh/池泄漏，最多把 Headless 从 12~16+ GB 压到 **~6~10 GB**，且加载峰值仍会瞬间打穿 16 GB，Unity Native Allocator 也不积极向 OS 归还页面。
  3. 加上渲染端（8~12 GB）+ `SPT.Server.exe`（2~4 GB）+ Windows（3~4 GB），同机双开总需求 **20~35+ GB**（Fika 官方对单机双开建议 64 GB，最低 32 GB 强配 NVMe 大分页文件）。16 GB 上强跑 D1 会触发高频 SSD 换页卡死或直接 OOM。
- **维护成本实话**：
  - **D1 自研**：重复实现 Fika 的网络同步状态机（门、战利品、弹道、手雷、AI 动画命令、撤离、过图）属于数月重工且每次 EFT 更新全量修 Patch；硬件达标直接装现成 Fika Headless 2.0 即可。
  - **D2 自研**：除了跨进程 IPC，还必须导出每张图的静态碰撞体（含材质穿透/玻璃/草丛）+ NavMesh + 掩体体素，并复刻 `BotOwner` 决策/物理/弹道，几乎不兼容现有 AI Mod（如 SAIN），工程量最大（6~12+ 人月）、维护灾难级。

---

## 4. 预期收益与最小验证思路

- **预期收益**：
  - D1（在 ≥32 GB / 异机硬件下）：将主线程 AI 16.6 ms 账（大脑 7.4 ms + 肉体 9.2 ms）拆走绝大部分，渲染端 Bot 走 `ObservedPlayerView`（Burst/Job IK），单机 29 AI 帧率有望从 42 FPS 逼近 0-AI 基线的 **95~120+ FPS**（11800H 8 核完全吃得消两个主线程）。
  - D2：受限于 16 GB 机型的本轮定位，投入产出比远不如单进程路线 A+B+C。
- **最小验证思路（仅作备选/未来硬件升级验证）**：
  1. **D1 内存底线实测（30 分钟零代码验证）**：复制/软链客户端并绕过单实例限制，仅以 `-batchmode -nographics` 裸启一次单图进局（不写同步协议，先测裸 Headless 进程 Working Set / Commit 峰值），直接实锤 16 GB 下 Interchange 的真实 Commit 占用（预计单进程即 8~12 GB）。
  2. **若未来升级至 32 GB+ RAM 或有闲置二奶机**：直接部署社区 **Fika 3.0.0 + Fika Headless 2.0.0** 做 A/B 帧率对照，作为单进程优化（路线 A+B+C）的理论天花板参照，不建议自研 D1/D2。
  3. **附带跨路线高价值线索（供路线 C 参考）**：已实证 EFT 1.3.5.1 的 `ObservedPlayerView` 已实现 `UseSimplifiedSkeleton`、`IkBatchScheduler`、`SceneIkBurstPipeline` 与 `ObserverPlayerCulling`——路线 C 可重点考察 `LocalPlayer` 是否能复用其简模/批处理 IK 或强剔除思路，而不必跨进程。
