# 阶段报告 #3 — 优先级 3：渲染、剔除、动画图、粒子与 6,700+ 物品/阴影审计

> **审计基准**：EFT `1.3.5.1.48982`（Unity `6000.5.7f1` IL2CPP）+ SPT `5.0.0` + v1.0.0 插件（7 个原生 Hook 全开）  
> **WPR #4 基线**：`eft_m4_v051_mall_cpu.etlx`（立交桥商场，~30 AI，`9,382` 纯主线程游戏采样，`1.00% ≈ 0.119 ms/帧`）  
> **渲染与视觉子系统主线程开销概览（v1.0.0 之后）**：
> - `RenderStack` 托管渲染管线总计：`710 / 9,382` = **`7.57%`**（`~0.90 ms/帧`）
>   - `RenderStack.LateUpdate`：`310` 采样 = **`3.30%`**（其中 `Clouds.LateUpdate` 独占 **`203` 采样 = `2.16%`**！）
>   - `CameraRenderer.Render`：`322` 采样 = **`3.43%`**（其中 `ScopeOverlayRenderer` 独占 **`97` 采样 = `1.03%`**！）
> - `PlayableGraph::PrepareFrameJob` + `Animator`（残余）：主线程 **`4.34%`** 自执行 + **`9.94%`** `WaitForJobGroup` 同步等待 + Job Workers **`16.91%`**（`3,225` 采样）
> - `PreLateUpdate.ParticleSystemBeginUpdateAll`（`UP!0x414850`）：**`2.23%`**（`209` 采样）
> - `UnityPlayer` 原生渲染/网格/Transform 管线：`UP!0x14166D0 -> 0x12DE0BE`（`MeshRenderer` 节点提取 **`2.26%`**）、`UP!0x1470370`（**`0.96%`**）、`UP!0x12E07B2`（**`0.96%`**）、`UP!0x117BFE2`（**`0.92%`**）
> - 战局内 UI `Canvas`（无打开背包）：**`89 / 9,382 = 0.95%`**

---

## 0. v1.0.0 已接管渲染/动画 Hook 排除确认（严禁重复）

| 编号 | 函数 | RVA | v1.0.0 状态 | 本次审计说明 |
|---|---|---|---|---|
| `M4-U1a/b` | `Animator::UpdateAvatars` + `PlayableGraph::PrepareFrameJob` | `UP!0x08EFD20` / `UP!0x10CEAD0` | 已接管（但仅喂入 T3 `BodyAnimator`） | **不新建重复 Hook**；但发现严重漏网之鱼（未喂入 T2/T3 `ArmsAnimator`，见 P3-02），建议作为 **v2.0 扩展现有 `M4-U1` 输入表** |
| `M4-U3` | `LightManager` 链表长度 O(1) 补丁 | `UP!0x143AEA3` | 已接管 | 不重复 |
| `M4-U4` | `LODGroupManager::CalculateLODsJob` AVX2 | `UP!0x12E9340` | 已接管 | 不重复 |

---

## 1. 高价值候选清单（按收益与证据排序）

---

### P3-01【核弹级真屎山】`Clouds.LateUpdate` 每帧 85 Hz 在 `LateUpdate` 中调用 `Graphics.ExecuteCommandBuffer()`，强行触发全场景 `RenderNodeQueue` 同步阻塞（室内立交桥独占 `2.16%`！）

#### (1) 函数名、RVA 与反汇编元数据
| 目标函数 | RVA | 大小 | ICF | Xrefs | Prologue (20B) |
|---|---|---|---|---|---|
| `RenderStackStructure.CloudsStructure.Clouds.LateUpdate()` | `GA!0x4A4D790` | `864B` | `1`（唯一） | `0`（RenderStack 虚表） | `40 53 48 83 EC 60 80 3D E7 B8 BA 02 00 48 8B D9 75 5C 48 8D` |
| `CloudsResources.Prepare(CloudLayer, ISky, Gradient, Single)` | `GA!0x4A53140` | `576B` | `1`（唯一） | `1` | `48 89 5C 24 08 48 89 6C 24 10 56 57 41 56 48 81 EC D0 00 00` |
| `CloudsResources.PrepareFrame(...)` | `GA!0x4A53380` | `1696B` | `1`（唯一） | `1` | `48 8B C4 48 89 58 18 55 56 57 41 54 41 56 48 8D 68 98 48 81` |
| `AmbientBuffer.TryUpdate(ISky, Gradient)` | `GA!0x4A518C0` | `1120B` | `1`（唯一） | `1` | `48 89 5C 24 08 48 89 74 24 10 48 89 7C 24 18 55 48 8D AC 24` |
| `UnityPlayer!Graphics::ExecuteCommandBuffer` | `UP!0x136DD43` | `167B` | — | — | `48 89 9C 24 E0 08 01 00 E8 A0 8B EE FF 48 85 C0 74 0E E8 96` |

#### (2) 屎山逻辑描述与反编译伪代码
玩家在**全封闭的立交桥商场室内**根本看不见天空云层，但 `Clouds.LateUpdate` 竟吞噬了 **`2.16%`** 的整个主线程！反汇编揭示了极其荒谬的缓存失效与管线同步链：

```csharp
// RenderStackStructure.CloudsStructure.Clouds.LateUpdate (GA!0x4A4D790 +0x01B7..+0x02FC)
void LateUpdate() {
    if (_renderers.Count == 0 || _sky == null) return;
    // 1) 把 Time.time 传入 Prepare -> PrepareFrame:
    //    _scrollFactor (+0x48) += dt * windSpeed * 0.27778f  --> 每帧改变!
    //    进而导致 _textureHash (+0x114) 每帧改变!!
    _resources.Prepare(_cloudLayerSettings, _sky, Profile.AmbientGradient, Time.time); // 0.27% (含 AmbientBuffer.Upload)
    _sunCookie.Apply(_resources);

    // 2) BSG 本来写了哈希缓存来避免重复烘焙云层贴图...
    if (_resources._canContribute /*+0x41*/) {
        var pre = _resources._precomputedData; // +0x28
        if (pre == null || !pre._isBaked /*+0x1C*/ || pre._lastBakedHash /*+0x14*/ != _resources._textureHash /*+0x114*/) {
            // 因为 _scrollFactor 每帧变，此缓存 100% 永不命中，每帧 85 Hz 必进!
            _sharedRenderer.RecordTextureBake(_sharedRenderer._cmd, _resources);
            // 核弹: 在 LateUpdate 中途调用独立 Graphics.ExecuteCommandBuffer()!!
            // Unity 内部 (UP!0x136DD43 -> UP!0x137F210 -> UP!0x12E13D0 -> UP!0x14E2250)
            // 被迫立刻同步等待全场景 RenderNodeQueue / UpdateAllRenderers JobGroup 完成!!
            Graphics.ExecuteCommandBuffer(_sharedRenderer._cmd); // 独占 1.89% 主线程 (1.34% 纯 WaitForJobGroup 阻塞)!
            pre._lastBakedHash = _resources._textureHash;
            pre._isBaked = true;
        }
    }
}
```

#### (3) WPR #4 实测成本与预期收益
- **WPR #4 实测（立交桥室内）**：`Clouds.LateUpdate` = **`203 / 9,382 = 2.16%`**（`~0.257 ms/帧`）：
  - `Graphics.ExecuteCommandBuffer`（`UP!0xE2BDE0 -> UP!0x136DD43`）：**`177` 采样 = `1.89%`**
    - 其中 `UP!0x137F210 -> UP!0x12E13D0 -> UP!0x14E2250`（`JobQueue::WaitForJobGroup` 主线程白白等工）：**`126` 采样 = `1.34%`**！
    - `UP!0x117744A -> UP!0x14E34A0`：**`21` 采样 = `0.22%`**！
    - `UP!0x12FA1F0 -> ComputeShader Dispatch`：**`20` 采样 = `0.21%`**！
  - `CloudsResources.Prepare -> AmbientBuffer.TryUpdate -> Upload`：**`25` 采样 = `0.27%`**！
- **预期净收益**：将云层贴图重烘焙节流至 **8–10 Hz**（每 `100–125ms` 执行一次 `Clouds.LateUpdate`），削减 **~88%–90%** 开销 → 净省 **`1.70% – 1.95%`** 主线程（**`0.20 – 0.23 ms/帧`**）！且 **0% 与 P1-01 重叠**！

#### (4) 接管方案、保留语义与风险评估（分类：**「真屎山」**）
- **Rust Hook `Clouds.LateUpdate`（`GA!0x4A4D790`, `ICF=1`）**：
  - 验证实例已完成首次烘焙：`res = *(usize*)(this + 0x28)`，检查 `res != 0 && *(u8*)(res + 0x41) != 0` 且 `pre = *(usize*)(res + 0x28)` 非空且 `*(u8*)(pre + 0x1C) != 0`（`_isBaked == true`）。
  - 首次或距上次烘焙 `>= 100ms`（10 Hz）时正常调用原函数；其余 9/10 帧直接 `return`。
  - **保留语义**：`CloudFeatureRenderer.Render`（相机视角渲染云层）仍 100% 在每帧 85 FPS 执行，**转动视角零拖影/零延迟**；仅仅是全局天空云图本身的漂移速度（原本以分钟计）从 85 Hz 烘焙改为 10 Hz 烘焙（每次漂移 `< 0.1` 像素），肉眼与室外仰望天空均 **100% 不可分辨**！
- **风险**：极低。若玩家快速切换天气调试命令，最多 100ms 后自动同步；室内外切换零闪烁。

#### (5) 验证方法
- 立交桥（室内）+ 森林/海关（室外晴天/阴天）双图录制 WPR，验证 `Clouds.LateUpdate` 采样从 `203` 降至 `< 22`，并目测室外天空云层移动与太阳云影（SunCookie）完全平滑无跳变。

---

### P3-02【核心漏网之鱼】`M4-U1` 未纳管 T2/T3 Bot 的 `ArmsAnimator`，导致 `PlayableGraph::PrepareFrameJob` 仍占主线程 `4.34%` + Worker `16.91%`

#### (1) 函数名、RVA 与反汇编元数据
| 目标函数 | RVA | 状态 | 说明 |
|---|---|---|---|
| `UnityPlayer!Animator::UpdateAvatars` | `UP!0x08EFD20` | v1.0 `M4-U1a` 已挂钩 | 现有 `BodyLodController.cs:585` **仅喂入 `NativeBodyAnimatorPtr`** |
| `UnityPlayer!PlayableGraph::PrepareFrameJob` | `UP!0x10CEAD0` | v1.0 `M4-U1b` 已挂钩 | 子函数 `UP!0x10D47AB`（递归子节点遍历）+ `UP!0x10D2695` 仍吃大量采样 |

#### (2) 屎山逻辑描述与代码证据
排查 `src/SPTMultiCoreAI/BodyLod/BodyLodController.cs` 第 `546–592` 行，发现 v1.0.0 的 `M4-U1` 虽已成功将 T3 `BodyAnimator` 移入无锁并行过滤表，却存在两处明显覆盖缺口：
1. **T3 离屏/被遮挡 Bot 的 `ArmsAnimator` 100% 漏管（纯「真屎山」）**：
   - 第 `561` 行注释写着 `Keep BOTH BodyAnimator & ArmsAnimator permanently enabled`，以防禁用 Animator 触发 `AddToManager` 重建；但第 `585` 行仅把 `st.NativeBodyAnimatorPtr` 写入 `_nativeAnimInputs`，**完全没有把 `ArmsAnimator`（`st.ArmsWrapper` 的 native `Animator*`）写入过滤表**！
   - 结果：即使 `EnabledAnimators` 位掩码已在 C# 侧剥离了手臂，Unity 原生 C++ `DirectorUpdateAnimation` 仍然以 **85 FPS 全速评估全部 30 个 AI 的 `ArmsAnimator` PlayableGraph**！
2. **T2 远距可见 Bot 默认 `M3aKeepT2NativeParallel = true`（`allowT2Throttle = false`）**：所有 45–120m 远距可见 Bot 的全身 + 手臂两套复杂骨骼状态机均以 85 FPS 全速运行。

#### (3) WPR #4 实测成本与预期收益
- **WPR #4 实测**：
  - `PlayableGraph::PrepareFrameJob`（`UP!0x10CEAD0`）：主线程自耗 **`4.34%`**（`407 / 9,382`）+ 主线程 `WaitForJobGroup` 等待 **`4.76%`** + Job Workers **`16.91%`**（`3,225` 采样），且产生 `3.58ms` / `2.85ms` 1% Low 卡顿尖刺！
  - `Animator::UpdateAvatars`（`UP!0x08EFD20`）：主线程 `WaitForJobGroup` 等待 **`5.18%`**，且产生 `5.71ms` / `2.56ms` 1% Low 尖刺！
- **预期净收益**：将 T3 `ArmsAnimator`（**「真屎山」**，完全不可见）与 T2 轻度错峰（`stride=2`，**「代价取舍」**）纳入现有 `M4-U1` 表（扩展 `MAX_ANIM_ENTRIES` `128 -> 256`），预计削减剩余动画/PlayableGraph 负载 **30%–45%** → 主线程净省 **`1.50% – 2.50%`**（**`0.18 – 0.30 ms/帧`**）+ Job Workers 降载 `5%–8%`！

#### (4) 接管方案、保留语义与风险评估
- **零新 Hook 架构升级**：直接复用 v1.0.0 已验证的 `M4-U1a/b`（`UP!0x08EFD20` + `UP!0x10CEAD0`），将 `MAX_ANIM_ENTRIES` 扩至 `256`；在 `BodyLodController.cs` 缓存 `st.NativeArmsAnimatorPtr`（确认 `st.ArmsIsUnityWrapper` 为 true），在 T3（离屏/遮挡）时同步写入 `ShouldRun = runNow`（或跳过至每 8 帧步进），并在玩家开镜瞄准（`InOpticFrustum`）或中弹（`ApplyShot`）时 0 帧恢复 `ShouldRun = 1`。
- **分类**：T3 离屏 `ArmsAnimator` 属 **「真屎山」**；T2 远距 `BodyAnimator` 降频属 **「代价取舍」**（45–120m 处 42 Hz 动画插值，开镜自动升 T0 满帧）。

#### (5) 验证方法
- 立交桥 30 AI 录制 WPR，对比 `UP!0x10CEAD0`（主线程 + Workers）与 `UP!0x14E2250`（Animator/PlayableGraph 等待）采样下降幅度，并用倍镜观察 80m–200m AI 持枪与换弹动作无断帧错位。

---

### P3-03【纯真屎山】`ScopeOverlayRenderer` 每帧两次遍历全图所有 Bot 与战利品的全息/红点瞄具（零距离剔除、零遮挡剔除），独占 `1.03%`！

#### (1) 函数名、RVA 与反汇编元数据
| 目标函数 | RVA | 大小 | ICF | Xrefs | Prologue (20B) |
|---|---|---|---|---|---|
| `ScopeOverlayRenderer.Render()` | `GA!0x4AF7A50` | `272B` | `1`（唯一） | `0` | `48 89 5C 24 08 57 48 83 EC 20 48 8B D9 48 8B 49 20 48 85 C9` |
| `ScopeOverlayRenderer.RecordScopeMask()` | `GA!0x4AF7B70` | `1056B` | `1`（唯一） | `1` | `48 89 5C 24 10 48 89 7C 24 18 55 48 8D 6C 24 A9 48 81 EC D0` |
| `ScopeOverlayRenderer.DrawCollimatorMask()` | `GA!0x4AF8850` | `784B` | `1`（唯一） | `1` | `48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 70 48 8B F9 80 3D` |
| `ScopeOverlayRenderer.DrawCollimatorCrosshair()` | `GA!0x4AF8B60` | `1312B` | `1`（唯一） | `1` | `48 89 5C 24 08 48 89 74 24 10 48 89 7C 24 18 41 54 41 56 41` |
| `ScopeOverlayRenderer.IsInFrustum(Renderer)` | `GA!0x4AF91C0` | `512B` | `1`（唯一） | `2` | `48 89 5C 24 10 57 48 83 EC 70 48 8B 79 50 48 8B DA 48 85 D2` |

#### (2) 屎山逻辑描述与反编译伪代码
```csharp
// ScopeOverlayRenderer.RecordScopeMask (GA!0x4AF7B70) -> 每帧执行两次全集遍历:
void DrawCollimatorMask() {                        // 40 采样 = 0.43%
    foreach (ICollimator c in _feature._collimators) { // 包含全图 30 个 AI 枪上 + 地面战利品的全部全息/红点瞄具!
        if (c.Renderer != null && IsInFrustum(c.Renderer)) // UP!0xE55FC0 Renderer.get_bounds + TestPlanesAABB (无距离检查、无墙壁遮挡检查!)
            _cmdBeforeGBuffer.DrawRenderer(c.Renderer, _collimatorMaskMaterial, 0, 1);
    }
}
void DrawCollimatorCrosshair() {                   // 47 采样 = 0.50%
    foreach (ICollimator c in _feature._collimators) { // 第二次重复遍历完全相同的集合!
        if (c.Renderer != null && IsInFrustum(c.Renderer)) { // 第二次调用 Renderer.get_bounds!
            // FillCollimatorPropertyBlock (37 采样 = 0.39%):
            // 每次都调 Material.GetTextureImpl (20 采样) + SetTexture (_ST/_TexelSize/_HDR, 12 采样)!
            FillCollimatorPropertyBlock(c);
            _cmdBeforeGBuffer.DrawMesh(...);
        }
    }
}
```
一个 3 厘米宽的红点瞄具在 **5 米以外**在屏幕上仅占几个像素，**在 50 米外隔着三堵水泥墙的 Scav 枪上更是完全不可见**！但因为 `GeometryUtility.TestPlanesAABB` 只做视锥平面数学相交、**完全不检查距离也不检查遮挡**，玩家朝商场中心看一眼，就把前方扇区内十几个 AI 和地上几十个战利品瞄具的准星纹理全部查了一遍材质并录进 `CommandBuffer`！

#### (3) WPR #4 实测成本与预期收益
- **WPR #4 实测**：`ScopeOverlayRenderer.Render` = **`97 / 9,382 = 1.03%`**（`~0.123 ms/帧`），其中 `DrawCollimatorCrosshair` `0.50%`、`DrawCollimatorMask` `0.43%`、`IsInFrustum` `0.35%`。
- **预期净收益**：**`0.80% – 0.95%`** 主线程（**`0.10 – 0.11 ms/帧`**），且 **0% 与 P1-01 重叠**！

#### (4) 接管方案、保留语义与风险评估（分类：**「真屎山」**）
- **Rust Hook `ScopeOverlayRenderer.IsInFrustum`（`GA!0x4AF91C0`, `ICF=1`）**：
  - 先取 `renderer.bounds`（或更优：读取相机位置 `[FeatureContext+0x38]->Transform.pos` 与 `renderer` 的中心坐标，若已有缓存的 `bounds.center` 则直接算平方距离 `distSq`）。
  - **更优方案（同时省掉 `Renderer.get_bounds()` ICALL `0.35%`！）**：Hook `DrawCollimatorMask`（`GA!0x4AF8850`）和 `DrawCollimatorCrosshair`（`GA!0x4AF8B60`）外层的 `RecordScopeMask`（`GA!0x4AF7B70`），或直接在 `IsInFrustum` 中检查 `distSq > 36.0f`（6 米以外任何全息/红点准星肉眼不可见，直接返回 `false`！玩家自己手中武器的瞄具距相机仅 `0.2m – 0.8m`，100% 永远通过；近身看队友枪械 `< 6m` 也完全正常渲染！）。
  - 进一步消除 `DrawCollimatorMask` 与 `DrawCollimatorCrosshair` 的二次遍历：在同帧将通过 6m + 视锥测试的 0~2 个有效瞄具（通常只有玩家自己枪上的 1 个！）存入 8 元素栈缓存，跳过第二轮全表扫描！
- **分类**：**「真屎山」**（6m 外隔墙渲染 3cm 红点准星属于纯粹漏加距离裁剪）。

#### (5) 验证方法
- 立交桥 30 AI 装备全息/红点瞄具（如 EOTech EXPS3 / PK-06），测试腰射、开镜、切换侧瞄与观察 3m 内队友瞄具完全正常，WPR 核查 `ScopeOverlayRenderer.Render` 从 `97` 降至 `< 10` 采样。

---

### P3-04【真屎山 + 取舍】`ParticleSystemBeginUpdateAll`（`UP!0x414850`）占 `2.23%`，其中 `1.00%` 为隐式 `SyncTransforms`

#### (1) 函数名、RVA 与反汇编元数据
| 目标函数 | RVA | 大小 | 说明 |
|---|---|---|---|
| `UnityPlayer!PreLateUpdate.ParticleSystemBeginUpdateAll` | `UP!0x414850` | `105B` | Unity 原生粒子系统主更新入口 |
| `UnityPlayer!ParticleSystemManager::UpdateAll` *(粒子同步/碰撞准备)* | `UP!0x419C76` | `1709B` | 含 `UP!0x416E10` 触发 `SyncTransforms` |

#### (2) 屎山逻辑描述
- WPR #4 显示 `ParticleSystemBeginUpdateAll` 总计 **`209 / 9,382 = 2.23%`**（`~0.265 ms/帧`）：
  - `UP!0x419C76`：**`1.00%`**（`~94` 采样）——在每帧更新带物理碰撞的粒子（弹壳/火星/烟雾/雨滴）前反复触发 `PhysicsManager::SyncTransformsIfAutoSyncEnabled`。
  - `UP!0x422520 -> UP!0x14E2250`（`WaitForJobGroup`）：**`0.90%`**（`~84` 采样）——主线程同步等待粒子仿真 Job 结束。
  - `UP!0x40EF30`：**`0.33%`**（`~31` 采样）。

#### (3) WPR #4 实测成本与预期收益
- **与 P1-01 的重叠核算**：启用 P1-01（`SyncTransforms` 合并）后，将直接切掉 `UP!0x419C76` 中的绝大部分 `SyncTransforms` 开销（`~0.6%–0.8%`，计入 P1-01，**绝不重复计算**）。
- **独立残余空间**：若进一步对远距（>40m）/ 离屏环境粒子发射器降频或关闭物理碰撞（**「代价取舍」**），可额外回收 **`0.30% – 0.50%`**，但优先级低于 P1-01/P3-01/P3-02/P3-03，建议先验证 P1-01 落地后 `UP!0x419C76` 的残余占比再决定是否介入粒子层。

---

### P3-05【纯真屎山】`UnsafeUtility.IsArrayBlittable` 每次 `GraphicsBuffer.SetData` 触发反射 + `Il2CppInterop` 钩子（`0.27%` 零风险秒杀！）

#### (1) 函数名、RVA 与反汇编元数据
| 目标函数 | RVA | 大小 | ICF | Xrefs | Prologue (20B) |
|---|---|---|---|---|---|
| `Unity.Collections.LowLevel.Unsafe.UnsafeUtility.IsArrayBlittable(Array)` | `GA!0x548FF50` | `176B` | `1`（唯一） | `6` | `40 53 48 83 EC 20 48 85 C9 0F 84 80 00 00 00 48 8B 09 48 83` |

#### (2) 屎山逻辑描述与反编译伪代码
```csharp
// UnsafeUtility.IsArrayBlittable (GA!0x548FF50) — 每次 GraphicsBuffer/ComputeBuffer.SetData 必调!
static bool IsArrayBlittable(Array arr) {
    if (arr == null) return false;
    Type t = arr.GetType();           // +0x0016: 从 arr->klass 获取托管 RuntimeType
    Type elem = t.GetElementType();   // +0x0034: 反射调用 -> 命中 Il2CppInterop.Class_FromIl2CppType_Hook!!
    if (!elem.IsValueType) return false; // +0x0053: 再次反射 -> 再次命中 Class_FromIl2CppType_Hook!!
    return IsBlittable(elem);         // +0x008C: 原生 ICALL
}
```
在 `CameraRenderer.Render`（`28` 采样）与 `DetailsResources.UpdateWind`（`17` 采样）中，**超过 55%（`25 / 45` 采样 = `0.27%` 主线程）的 `GraphicsBuffer.SetData` 耗时全花在每帧重复用反射验证同一个不可变数组类型（如 `WindData[]`）是不是 Blittable 上**！

#### (3) WPR #4 实测成本与预期收益
- **WPR #4 实测**：`UnsafeUtility.IsArrayBlittable` = **`25 / 9,382 = 0.27%`**（`~0.032 ms/帧`）。
- **预期净收益**：**`0.23% – 0.26%`**（`~0.03 ms/帧`），实现成本极低（20 行 Rust），**0% 与其他项重叠**。

#### (4) 接管方案、保留语义与风险评估（分类：**「真屎山」**）
- **Rust Hook `UnsafeUtility.IsArrayBlittable`（`GA!0x548FF50`, `ICF=1`）**：
  - `arr` 为空返回 `false`；读取不可变类指针 `klass = *(usize*)arr`。
  - 查 64 槽直接映射无锁缓存（`idx = (klass >> 6) & 63`，以 `AtomicU64` 打包 `(klass & ~3) | (valid<<1) | result`，注：64位对齐类指针低 3 位恒为 0！）；命中直接返回 `result`（耗时 ~2 ns）；未命中调原函数并写入缓存。
- **保留语义**：**100% 数学等价，零副作用，零风险**（IL2CPP 中 `Il2CppClass*` 生命周期与进程一致且类型 Blittable 属性永不改变）。

#### (5) 验证方法
- WPR 确认 `UnsafeUtility.IsArrayBlittable` 从 `25` 采样降至 `0`。

---

### P3-06【纯真屎山】`Coffee.UISoftMask` 每帧 85 Hz 调用 Windows `USER32!QueryDisplayConfig` 内核系统调用（`0.22%`）+ 战局内 `RectMask2D` 空转（`0.42%`）

#### (1) 函数名、RVA 与反汇编元数据
| 目标函数 | RVA | 大小 | ICF | Xrefs | Prologue (20B) |
|---|---|---|---|---|---|
| `Coffee.UISoftMask.CanvasViewChangeTrigger.CheckViewProjectionMatrix()` | `GA!0x26E2EA0` | `480B` | `1`（唯一） | `0`（委托回调） | `48 89 5C 24 18 57 48 83 EC 70 80 3D 74 AC F0 04 00 48 8B D9` |
| `UnityEngine.UI.RectMask2D.PerformClipping()` | `GA!0x590DE10` | `3584B` | `1`（唯一） | `0`（Canvas 回调） | `48 8B C4 48 89 48 08 53 56 57 41 56 41 57 48 81 EC 50 01 00` |

#### (2) 屎山逻辑描述与反编译伪代码
```csharp
// Coffee.UISoftMask.CanvasViewChangeTrigger.CheckViewProjectionMatrix (GA!0x26E2EA0 +0x00FA..+0x01A7)
// 在 Canvas.willRenderCanvases 每帧 85 Hz 触发（即使战局中未打开任何背包/菜单界面!）
void CheckViewProjectionMatrix() {
    Matrix4x4 vp = CanvasExtensions.GetViewProjectionMatrix(_canvas, ...); // 0.08%
    int hash1 = vp.GetHashCode();
    // +0x0144 ICALL [75FEA70h] -> UP!0xC8CB0 -> UP!0x102E3F0 -> UP!0xD3C170:
    // 调用 Windows USER32!GetDisplayConfigBufferSizes + QueryDisplayConfig + MonitorFromRect + GetMonitorInfoW!!
    Vector2Int winPos = Screen.mainWindowPosition;                         // 0.14% 纯 Win32 内核系统调用!
    int hash2 = (winPos.y * 0x4F9FFB7) ^ (winPos.x * 0x466F45D);
    if (hash1 != _prevHash1 || hash2 != _prevHash2) _onChanged?.Invoke();
}
```
同时，在没有任何 UI 界面打开的纯战斗期间，`UnityEngine.UI.RectMask2D.PerformClipping` 依然每帧消耗 **`39 / 9,382 = 0.42%`**（调用 `Clipping.FindCullAndClipWorldRect -> RectangularVertexClipper.GetCanvasRect -> Component.GetComponent`），存在隐藏/静态 HUD 面板被持续标记脏并反复裁剪的浪费（需运行时 Harmony 采样确认具体哪个 HUD Canvas 触发）。

#### (3) WPR #4 实测成本与预期收益
- **WPR #4 实测**：
  - `CanvasViewChangeTrigger.CheckViewProjectionMatrix` = **`21 / 9,382 = 0.22%`**（`~0.026 ms/帧` + 消除每帧 85 次 Win32 显示驱动内核态切换）。
  - `RectMask2D.PerformClipping` = **`39 / 9,382 = 0.42%`**（`~0.050 ms/帧`）。
- **预期净收益**：`CheckViewProjectionMatrix` 节流至 4 Hz 立即净省 **`~0.20%`**（零副作用）；`RectMask2D` 需运行时计时定位脏源，预期可再省 `0.15%–0.25%`（`需运行时计时验证`）。

#### (4) 接管方案、保留语义与风险评估（分类：**「真屎山」**）
- **Rust Hook `CanvasViewChangeTrigger.CheckViewProjectionMatrix`（`GA!0x26E2EA0`, `ICF=1`）**：每个实例每 16 帧（~5 Hz）执行一次原函数，其余帧直接返回。战局中极少拖动窗口换显示器，即使拖动也在 200ms 内同步 UI 遮罩。

#### (5) 验证方法
- WPR 确认 `UP!0xD3C170`（`QueryDisplayConfig`）采样从 `12` 降至 `0`；切换全屏/窗口化与打开背包/商人界面验证 SoftMask 裁剪正常。

---

### P3-07【真屎山 + 取舍】`LaserBeam.LateUpdate` 3 次重复 `get_transform()` + 全图 Bot 激光 85 Hz 射线（`0.52%`）

#### (1) 函数名、RVA 与反汇编元数据
| 目标函数 | RVA | 大小 | ICF | Xrefs | Prologue (20B) |
|---|---|---|---|---|---|
| `LaserBeam.LateUpdate()` | `GA!0x1FC98F0` | `4112B` | `1`（唯一） | `0`（Unity 消息） | `40 55 53 41 57 48 8D AC 24 30 FF FF FF 48 81 EC D0 01 00 00` |

#### (2) 屎山逻辑描述
反汇编 `+0x00D5`, `+0x0105`, `+0x0183` 显示：单个 `LaserBeam.LateUpdate()` 开头连续调用 **3 次 `Component.get_transform()`**（分别取 `forward`, `position`, `rotation`），随后无视激光所属 Bot 是否被剔除或距离超过 60m，每帧 85 Hz 发射 `PhysicsScene.Raycast`（`37 / 9,382 = 0.39%`，含 `16` 采样 `SyncTransforms` + `21` 采样纯 PhysX 射线）。

#### (3) WPR #4 实测成本与预期收益
- **WPR #4 实测**：`LaserBeam` = **`49 / 9,382 = 0.52%`**（`~0.062 ms/帧`），去除与 P1-01 重叠的 `16` 采样 `SyncTransforms`（`0.17%`）后，独立净开销 **`0.35%`**。
- **预期净收益**：独立净省 **`0.20% – 0.30%`**（本地玩家武器激光 100% 满帧保留；远距/不可见 Bot 激光节流至 15 Hz 或在 T3 离屏时跳过）。

#### (4) 接管方案与分类
- 归属 **「代价取舍」**（仅对距主相机 `> 25m` 或所属 `Renderer.isVisible == false` 的 AI 激光做 4 帧错峰，**玩家自己枪上的激光永远满帧更新**，零手感影响）。

#### (5) 验证方法
- 立交桥夜战/激光场景对枪验证主玩家与近距敌人激光光斑无延迟，WPR 核查 `LaserBeam.LateUpdate` 采样下降 > 60%。

---

### P3-08【专项核查：6,700+ 战利品与阴影投射】`LootItem.TryDisableShadow` 仅对 2 类物品关阴影 + `RegisterInCullingObject` 生产包调 `Debug.LogFormat`

#### (1) 函数名、RVA 与反汇编元数据
| 目标函数 | RVA | 大小 | ICF | Xrefs | Prologue (20B) |
|---|---|---|---|---|---|
| `EFT.Interactive.LootItem.Init(...)` | `GA!0x138BCE0` | `2704B` | `1`（唯一） | `2` | `48 89 5C 24 18 48 89 4C 24 08 56 57 41 54 41 56 41 57 48 83` |
| `EFT.Interactive.LootItem.TryDisableShadow()` | `GA!0x1390AC0` | `208B` | `1`（唯一） | `0` | `48 89 5C 24 08 57 48 83 EC 20 80 3D AE 63 25 06 00 48 8B D9` |
| `EFT.Interactive.LootItem.DisableShadow(IEnumerable<Renderer>)` | `GA!0x1390C60` | `640B` | `1`（唯一） | `3` | `48 89 5C 24 08 48 89 74 24 18 48 89 7C 24 20 41 56 48 83 EC` |
| `EFT.Interactive.LootItem.RegisterInCullingObject(IEnumerable<Renderer>, ...)` | `GA!0x138FB30` | `640B` | `1`（唯一） | `1` | `48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 48 83 EC 20` |

#### (2) 实证调查结果（正面回答任务书关于 6,700+ 物品阴影的排查要求）
1. **为什么 WPR #4 托管栈里 `LootItem` 为 `0.00%`？**
   - `LootItem` 没有逐帧 C# `Update()`！其物理落地后通过 `StopPhysics()` 关闭 `Rigidbody`，并通过 `RegisterInCullingObject()` 注册进场景 `DisablerCullingObject`。因此托管层在稳态下几乎零开销。
2. **那 3,000–6,700+ 散落战利品的开销藏在哪里？——藏在 Unity 原生阴影剔除与 `RenderNodeQueue`（`UP!0x14166D0 -> UP!0x12DE0BE` = `2.26%` + `Camera.Cull` + 4 级阴影级联）！**
   - 反汇编 `LootItem.TryDisableShadow()`（`GA!0x1390AC0`）证实：BSG **仅对 2 个特定物品子类**（`[730CDB0h]` 与 `[730F638h]`，通过 `IsInstanceOf` 判断）调用 `DisableShadow` 关闭阴影投射（`Renderer.set_shadowCastingMode(ShadowCastingMode.Off)`）。
   - **其余数千件小型散落物资**（杂物/螺丝/食物/医疗品/弹匣/配件等，尺寸多为 5–25cm）全部维持 **`ShadowCastingMode.On`**，且每一件武器/配件往往由多个子 `MeshRenderer` 组成！在立交桥/街区/灯塔等高物资密度地图中，一旦所在室内区域处于主相机视锥内，这些数千个厘米级 `MeshRenderer` 全都会进入 Unity 原生阴影剔除循环与 `MeshRenderer::ExtractRenderNode`（`UP!0x14166D0 -> 0x12DE0BE`）！
3. **附带发现的纯真屎山**：`LootItem.RegisterInCullingObject`（`GA!0x138FB30 +0x0173..+0x023F`）在每次物品注册剔除体时，分配 `new object[2]`、调 `get_gameObject() -> GetName()` 并调用 **`UnityEngine.Debug.LogFormat`（`GA!0x54A2640`）**（影响开局生成与丢弃物品瞬间卡顿）。

#### (3) 预期收益与运行时验证计划（`需运行时计时验证`）
- **预期收益**：`需运行时计时验证`（由于 Unity 原生阴影剔除把静态建筑、动态物品与 Bot 的 `MeshRenderer` 混在 `UP!0x14166D0` 与 `Camera.Cull` 中统一遍历，仅凭 WPR 无法静态剥离纯 `LootItem` 占比；经验估测在街区/立交桥等高物资图可省 **`0.3% – 1.2%`** 主线程 + 明显降低阴影 Pass DrawCall）。
- **Harmony / Native 验证方案**：
  - 在 `LootItem.TryDisableShadow()`（`GA!0x1390AC0`）做极简验证补丁：无条件对所有 `LootItem`（或所有 `Renderer.bounds.extents.magnitude < 0.35f` 的小件散落物品，保留大背包/枪械）调用 `DisableShadow(_renderers)`，同时统计受影响 `Renderer` 总数，对比立交桥与街区同一机位的 `Camera.Cull` + `UP!0x14166D0` + GPU Shadow Pass 耗时。
- **分类**：关闭小件散落物资动态阴影属 **「代价取舍」**（室内几乎零视觉差异，室外强阳光下地上螺丝/罐头少一道微弱投影）；移除 `RegisterInCullingObject` 中的 `Debug.LogFormat` 属 **「真屎山」**。

---

### P3-09【真屎山】`WeatherControllerRs.ControlComponents` 每帧 85 Hz 重算天气曲线并派发 `GlobalEvents`（`0.28%`）

#### (1) 函数名、RVA 与反汇编元数据
| 目标函数 | RVA | 大小 | ICF | Xrefs | Prologue (20B) |
|---|---|---|---|---|---|
| `EFT.Weather.WeatherControllerRs.ControlComponents()` | `GA!0x0E182C0` | `1536B` | `1`（唯一） | `2` | `40 53 48 81 EC 00 01 00 00 80 3D AE C7 7C 06 00 48 8B D9 75` |

#### (2) 屎山逻辑描述与收益
- WPR #4 实测 **`26 / 9,382 = 0.28%`**（`~0.033 ms/帧`），其中 `ControlRain -> PrecipitationController.ControlRain` 独占 `0.13%`（每帧构造并派发 `GlobalEventsController.CreateEvent -> BaseEvent.Invoke`！）、`TODSkyProvider.get_Hour -> FeatureSet.Get` 占 `0.04%`、`FogRemapDataV2.RemapFogValue -> Gradient.Evaluate` 占 `0.02%`。
- 天气参数以分钟为时间尺度缓慢变化，以 **10 Hz**（每 `100ms`）刷新 `ControlComponents()` 视觉上 100% 不可区分，可净省 **`0.20% – 0.25%`** 主线程（**「真屎山」**）。

---

## 2. 优先级 3「已排查无问题 / 误报排除」清单

| 函数 / 模块 | RVA | WPR #4 采样 | 排查结论 |
|---|---|---|---|
| `Koenigz.PerfectCulling` 静态扫描命中项（`CollectBakeGroups`/`GetBakeGroups`/`PrepareRuntimeContent` 等 20+ 方法） | `GA!0x49C6870` 等 | `0 (0.00%)` | **误报排除**：均为编辑器烘焙或进图初始化一次性调用；运行期 `PerfectCulling` 总计 `42` 采样（`0.45%`），核心已是 Burst 并行 Job，开销健康 |
| `EFT.Interactive.LampSystem.Update/LateUpdate` & `LampVisualScheduler` | `GA!0x1388CF0` | `30 (0.32%)` | **已良好优化**：反汇编 `+0x01E6..+0x0201` 证实内部已有 `frameCount % 30` 分帧错峰 + Burst Job 调度，无需干预 |
| `ObservedCullingManager` | — | `31 (0.33%)` | 已使用 Burst Job 并行剔除，主线程仅调度开销，健康 |
| `RenderStackStructure.DistantShadows` | — | `7 (0.07%)` | 开销极低，且已缓存，无需干预 |
| `RenderStackStructure.StencilShadows` | — | `19 (0.20%)` | 已使用 `lib_burst_generated` `FastFrustumSearch` 加速，健康 |
| `StaticDeferredDecalQuadrant` / `DeferredDecalRenderer` | `GA!0x1F66C00` 等 | `30 (0.32%)` | 静态扫描命中的 `ConstructSubtreeCommandBuffers`/`UpdateBuffers` 为进图构建路径；稳态运行时 `ManualUpdate` 仅 `6` 采样（`0.06%`） |
| `CullingLightObject` | — | `3 (0.03%)` | 开销可忽略 |
| `M4-U3`（`UP!0x143AEA3`）与 `M4-U4`（`UP!0x12E9340`） | — | 已接管 | v1.0.0 已覆盖 |
| `UP!0x12E07B2`（Transform SIMD 更新）与 `UP!0x117BFE2`（Transform 脏传播） | `UP!0x12E07B2` / `0x117BFE2` | `0.96%` / `0.92%` | 属于下游结果而非源头；实施 P1-01、P3-01、P3-02 后其输入负载将自动下降，不建议直接 Patch Unity 内部 Transform 脏传播 |
