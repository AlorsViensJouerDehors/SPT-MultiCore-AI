# SPT-MultiCore-AI (`v3.1.1`)

[English](README.md) | [简体中文](README.zh-CN.md)

A pure-runtime multi-core and single-thread frame-time optimization plugin for **Escape from Tarkov `1.3.5.1.48982` (Unity `6000.5.7f1` / IL2CPP) + SPT `5.0.0`**, built on BepInEx 6 IL2CPP (`.NET 10`) with a **zero-dependency Rust native companion DLL (`SPTMultiCoreAI_Native.dll`)**.

- **Zero game-file modification**: all **43** native inline hooks / mid-stubs / atomic byte patches are guarded by startup byte-signature checks, support lossless in-raid hot-switching back to vanilla (`Off`) or pure `v2.6.3` (`V2_Full`), and are fully restored on exit.
- **100% immune to Windows ASLR / `.NET 10` virtual memory crowding (`v2.6.1`)**: features a split relay/trampoline fallback (`allocate_near_or_pe_cave`). Even when `.NET 10 CoreCLR` + `IL2CPP` reserve >100 GB around a relocated `GameAssembly.dll` leaving **`largest free block = 0 KB`**, it verifies and uses the all-zero page-alignment slack at the end of `GameAssembly.dll`'s executable section for 16B `FF 25` relays and places all trampolines/mid-stubs in regular 64-bit memory — guaranteeing **`43/43 hooks verified`**.
- **Full-strength, high-agility AI brains**: zero brain throttling, zero vision-raycast delay, zero friendly-fire/behavior castration, fully SAIN-compatible.
- **Zero per-frame Harmony bridge tax**: in daily production mode (`HookTier=Off` + `HudMode=Hidden`), `VisualPass` / `PropUpdate` and all physics/AI/render/engine hot paths run in zero-bridge Rust native code, leaving only **2 rare-event Harmony hooks** (`ApplyShot`, `OnDead`) plus affinity & loot-spawn guards.

---

## What's New in `v3.1.1` (Hotfix over `v3.1.0`)

- **Fixed P1-01 toggle silently disabling `bit 36` (`OpticLOD`) & `bit 42` (`MainLOD`)**: split `reset_p101_sync_state()` from camera pointer teardown so disabling `V2P101SyncCoalesce` never wipes `OPTIC_NATIVE_CAM_PTR` / `MAIN_NATIVE_CAM_PTR`, and invalidate cached C# camera pointers on `OnNativeConfigChanged`.
- **Hardened `P1-03` (`AudioSourceCullingHandler.GetPosition`)**: requires 3 consecutive stationary samples (`>= 750 ms`) before extending static TTL to `1000 ms`, re-resolves `native_tr` on every miss refresh, and verifies the full 6-byte `call Component.get_transform` signature (`33 D2 49 8B C8 E8`).
- **Hardened LOD snapshot key, animation buffer & CSR safety**: includes `lod_mgr` pointer in `CameraLodSnapshot`, switches `clear_player_anim_entry` to race-free back-buffer copy + `Release` flip, clamps CSR start index `s.min(covers.len())`, and logs upgrade hints for legacy `v2.x`/`v3.0-test` `.cfg` files.

---

## Highlights from `v3.1.0` (since `v2.6.3`)

- **New Default Stage `V3_Full` (`Off → M1c_FullM1 → M4_v1 → V2_Full → V3_Full`)**:
  - `V3_Full` is now the default optimization stage; pressing `Insert` hot-switches cleanly down to `V2_Full` (exact `v2.6.3` behavior) or `Off` (vanilla) at any time in-raid.
- **Decoupled Kinematic Locomotion Proxy (`bit 39: V3.0-KIN`) + T3 Staggered Stride-3 Accumulator**:
  - Decouples AI movement from throttled `BodyAnimator` frames by injecting slope-projected analytic `(motion, dt)` directly into `MovementContext` inside `detour_update_avatars`, allowing T3 offscreen `BodyAnimator` heartbeat stride to scale to **`16`** while keeping Bosses/PMCs/Scavs moving smoothly at 1.0x speed.
  - Uses tombstone open-addressing (0% hash collisions up to 256 bots), per-frame deduplication (eliminating Unity's 2x/frame `UpdateAvatars` double-counting), stride-scaled low-FPS `dt` caps, `is_finite()` NaN guards, `MC._player` back-pointer validation, and 0-frame hit/death table clearing (`m4_clear_player_anim_and_arms`).
  - Staggered stride-3 T3 motion slashes Streets `Physics_Raycast_Sync` by **~50%** (`15.94% → 10.10%`), `SimpleCC.Move` by **62%**, and `SyncTransforms` wait inside `ArmsLateUpdate` by **76%**.
- **T3 Offscreen Non-Combat `ArmsLateUpdate` 10 Hz Fast-Path (`bit 40: V3.0-ARM`)**:
  - Delta-accumulated 10 Hz stepping strictly for T3 offscreen non-combat AI with open-addressed collision-free accumulator and 0-frame wakeup flush; MainPlayer, remote humans, visible T0–T2, and combat AI stay 100% vanilla. T2/T3 `ArmsAnimator` stride is separated from `V3T3BodyAnimStride` so visible weapon/reload animations remain at full speed.
- **MainCamera `LODGroupManager::CalculateLODs` Private-Snapshot Micro-Move Cache (`bit 42: V3.1-MLD`, default ON in `V3_Full`)**:
  - Reuses the verified `Camera::Cull` (`UP!0x144CAA0`) TLS guard and `CalculateLODs` (`UP!0x12E9490`) hook with an independent `MAIN_LOD_SNAP` buffer (`0.50 m` move threshold, `66 ms` max age, 0-frame refresh on FOV/zoom changes or active cross-fades; zero impact on `OpticCamera`, `WeaponPreview`, or reflection probes), cutting Streets 60k+ LODGroup job batches by **55%–80%**.
- **`P1-03` `Transform::SyncJobFence` Avoidance (`bsg_ai_audio.rs`)**:
  - Dynamically resolves `Component.get_transform` and checks Unity's native `TransformHierarchy + 0x68` `JobFence` before refreshing expired `AudioSourceCullingHandler.GetPosition` cache entries (deferring up to 1.5 s while busy) plus adaptive 1.0 s TTL for static environmental audio sources (eliminating the residual `1.09%` main-thread `SyncJobFence` stall on Streets).
- **40m 2D CSR Spatial Grid + Clean Defaults for Brain/Raycast Pools (`bit 41`)**:
  - Static cover scoring upgraded from O(N) full scan to a 40 m 2D CSR 3×3 neighborhood grid (**>10× faster**: `330 µs → 27 µs`), with `V3MultiCoreBrainPool` and `V3AsyncBatchRaycast` defaulting to `false` until gameplay consumers are wired in v3.2 (and `AsyncBatchRaycastPool` fixed to schedule exact `GetSubArray(0, count)` slices).

### Measured `v3.1.0` Benchmarks (i7-11800H 8C/16T + RTX 3060 Laptop, `HookTier=Off`)
- **Streets of Tarkov (`City_Scripts`, `39` active AI, `6,316` Lights)**: **`82.6 FPS` / `1% Low 68.1`** (`12.11 ms`, P99 `14.48 ms` — up from `64.1 / 47.0` with 35 AI in early `v3.0.0-test`, **`+18.5 FPS` / `+44.9% 1% Low`**).
- **Customs (`custom_Scripts`, `24–25` active AI)**: **`88.4–92.9 FPS` / `1% Low 61.8`** (`10.77–11.31 ms`).

---

## Highlights from `v2.6.3` (still included in `V2_Full` & `V3_Full`)

- **Fixed black 3D preview models when inspecting armor plates, magazines, or multiple armor windows in-raid (`bit 35` rewrite)**:
  - Root cause verified in `UnityPlayer.dll`: the old same-frame `ACTIVE_LIGHT_SLOTS` cross-camera cache only invalidated on `(frame, end_r12, dense_cnt)`, missing same-frame `Light.intensity` (`0 -> >0`) ramps and ABA light toggles from `WeaponPreview` / `CullingLightObject`.
  - **100% stateless, thread-safe `LightManager::CullLights` (`UP!0x1479670`)**: removes cross-camera light caching completely and reorders filtering to **Cache-Line-0 early reject** (`+0x30 cullingMask`, `+0x38 lightType`, `+0x3C intensity` on 1 cache line before touching `+0x40/+0x7C` or Cache-Line-2 `+0x84 isBaked`) with 2-stage software prefetching (`0.58%` exclusive main-thread leaf in Customs WPR, 100% mathematically equivalent to vanilla across all cameras).
- **Hardened PiP `OpticCamera` 20 Hz LOD cache (`bit 36` rewrite)**:
  - Disassembly of `UP!0x144CC0D -> 0x1452EF0 -> 0x12E8AC0` proved Unity 6 keys `LODGroupManager`'s `out_masks`/`out_fades` buffer by `SceneHandle` (`0` for the main scene), so `MainCamera`, `OpticCamera`, and `WeaponPreviewCamera` share and overwrite the exact same buffer — and a second caller (`UP!0x1293488`) passes a fresh temporary buffer.
  - Replaces the old heuristic & buffer-sharing assumption with an exact native `Camera*` (`m_CachedPtr`) **TLS RAII scoped guard on `Camera::Cull` (`UP!0x144CAA0`, 0.00% exclusive overhead)** plus a **private `OpticLodSnapshot` buffer** (`Vec<u8>` + `Vec<f32>`) restored via ~10 μs `memcpy` on cache hit, and automatically yields whenever active LOD cross-fades (`orig_ret != 0`), zoom changes, or `>=0.5 m` movement occur.

---

## Highlights from `v2.6.2`

- **Fika-Headless & Multi-Human Coop Support (`13. Fika Headless`)**:
  - Automatically detects Fika-Headless processes (`Application.isBatchMode`, `GraphicsDeviceType.Null`, `-batchmode`/`-nographics`, `com.fika.headless`), recognizes headless raid enter/exit without `GameWorld.MainPlayer`, and keeps `MAIN_PLAYER_PTR = 0` so `P1-01 SyncTransforms` stays safely coalesced at 1x/frame + 0-frame `BallisticsTick`.
  - Adds a zero-lock double-buffered **multi-human exemption table (`m4_sync_human_players`, up to 16 humans)** in `SPTMultiCoreAI_Native.dll`, preventing remote human players in Fika-Headless or Fika Coop Client from being misclassified as AI (`Player.AIData != null`) by AI-only physics/animation hooks.
  - Disables all 19 render/camera/light/shadow/audio/UI/IK/animator/`VisualPass` hooks in headless mode while keeping all CPU/AI/physics/pathfinding/hostility takeovers active; single-pass `UpdateHeadlessAiTables()` merges `AllAlivePlayersList` + `RegisteredPlayers` human anchors with hysteresis and 0-frame hit-wakeup protection (`ForceWakeUntil`), plus periodic & raid-exit telemetry logs.
- **Dual-CCD / External CPU Affinity Protection (`RespectExternalCcdAffinity`, default `true`)**:
  - Preserves external process affinity masks (e.g., Ryzen 9 7950X Client CCD0 `0x0000FFFF` / Headless CCD1 `0xFFFF0000`), unlocking SMT only inside the active CCD when EFT applies alternating physical-core masks, and clamping `CoreIsolated` & `JobWorkerCount` strictly inside the allowed mask (thanks to `@misaka998235-bot` in Issue #2).
- **SAIN / Fika `SoftDependency` & Exact Yielded-Hook Diagnostics**:
  - Declares `SoftDependency` on `me.sol.sain`, `com.dafeiyu.sain5.fairplayfix`, `com.fika.core`, and `com.fika.headless` so their Harmony/Dobby patches load first and Rust's prologue signature verifier cleanly yields any conflicting method (e.g., `bit 5: M4-G1b BotMover.ManualUpdate`) with an explicit per-bit yielded-hook list in `LogOutput.log`.
  - Adds automatic C# Harmony fallback for `GameWorld.BallisticsTick` if another mod patches it first, preserving 0-frame `P1-01` bullet sync.
- **IL2CPP `MonoBehaviour` Constructor Fix**: adds `RuntimeBehaviour(IntPtr ptr) : base(ptr)` to eliminate IL2CPP injection warnings.

---

## Highlights from `v2.5` → `v2.6.1`

### 1. Engine, Combat & Outdoor Optimization (`v2.5` → `v2.6.1`)
- **ASLR-proof split PE-cave relay (`v2.6.1`)**: eliminates intermittent partial-hook startup (`10/39`) when `GameAssembly.dll` relocates into low 64-bit heap space (`0x1F1...` / `0x255...`) with zero nearby free pages.
- **Empirical JobQueue spin teardown & default OFF (`V26-P0-1`)**: splits Unity `JobQueue::Steal` (`0x0A -> 0x7F`) into independent bit 38. WPR + F8 v3 testing proved the old `60 us` spin + `0x7F` patch burned **~1.77 full logical cores** for zero perceptible FPS gain; `v2.6.1` sets **`V25JobQueueSpinUs = 0`** (auto-disables the `WaitOnAddress` patch with zero overhead) and **`V26JobQueueStealSpinPatch = false`** (vanilla `0x0A`), keeping main-thread `ReadyDelay P99 = 0.02 ms` while sharply cutting laptop heat and power draw.
- **Combat `BotGroupHostility` relief (`v2.6.1`)**: adds 100 ms full-auto burst coalescing to `ApplyShot` dirty triggers (first hit still refreshes in **0 frames**) and raises steady-state fallback interval from `250 ms` (4 Hz) to **`1000 ms` (1 Hz)**, slashing `BotGroupHostility`'s `1.8%~2.3%` main-thread cost by ~4x.
- **Outdoor & mid/far AI animation offload (`v2.5.1` + `v2.6.1`)**:
  - `V25M4U1ThrottleT2Parallel`: feeds far-visible T2 AI body animators into the Rust M4-U1 8-core parallel stride;
  - `V25P302ThrottleT3ArmsAnim` + `V26ThrottleT1ArmsAnim`: feeds invisible AI first-person `ArmsAnimator` into M4-U1 parallel throttling (T1 stride 2, T2/T3 stride 4) while keeping visible third-person T0/T1 body animation at 100% full frame rate with 0-frame wake on close range/optic/hit;
  - `V25LodSmartCombatCull`: prevents far offscreen/occluded AI fighting other bots from collapsing outdoor LOD tiers;
  - **bit 37 native `VisualPass` / `PropUpdate`**: moved into zero-bridge Rust (`0` per-frame Harmony hooks).
- **Rendering, lighting, PiP optics & acoustics (`v2.5`)**:
  - **bit 33 `MetaXRAcousticGeometry.LateUpdate` 4 Hz static building throttle**;
  - **bit 34 `SceneIk` direct native transform writeback (`P4-01b`)**;
  - **bit 35 `LightManager::CullLights` stateless Cache-Line-0 fast filter + 2-stage prefetch** (100% mathematically equivalent, ABA-immune);
  - **bit 36 PiP `OpticCamera` `Camera::Cull` TLS guard + private-snapshot 20 Hz LOD cache** (0-frame refresh on zoom, >=0.5 m move, or active cross-fade);
  - **Optional visual-tradeoff switches (all default `Vanilla` = zero visual change)**: `V25OpticShadowMode`, `V25GlobalShadowMode`, `V25ShadowCascadeMode`, `V25LootShadowMode` (`P3-08` small loot shadows off, corpses excluded).

### 2. Telemetry, WPR & Benchmark Toolchain (`v2.6`)
- **F8 Report v3 + `profiler_history_v3.csv`**: omits the 40-row all-zero table when `HookTier=Off`, replaces the misleading hardcoded baseline with per-scene `MapBaselineNoAiMs`, supports 600-frame (~10 s) windows, and logs `PluginVersion, ConfigHash, SpinUs, StealSpinPatch, IsoMode, VisibleAI, OpticActive, PlayerPos, PlayerYaw, P99Ms, SpinTotalUs`.
- **One-click WPR capture & analyzer**: double-click [WPR_Tool.bat](WPR_Tool.bat) (auto-UAC elevation + audio cues + custom [tools/eft_cpu.wprp](tools/eft_cpu.wprp) eliminating the 23 s `.NET Rundown` stack-loss tail + [tools/EtlAnalyzer/](tools/EtlAnalyzer/) producing AI-ready Markdown reports with full Rust PDB function symbols).

---

## Installation (Release Package)

1. Download `SPT-MultiCore-AI-v3.1.1-SPT5.0.0-EFT1.3.5.1.48982.zip` from Releases;
2. Extract the `BepInEx` folder directly into your **EFT root directory** (next to `EscapeFromTarkov.exe`);
3. Verify the files are in place:
   - `BepInEx\plugins\SPTMultiCoreAI\SPTMultiCoreAI.dll`
   - `BepInEx\plugins\SPTMultiCoreAI\SPTMultiCoreAI_Native.dll`
   - (Optional PDB symbols for WPR profiling: `SPTMultiCoreAI.pdb`, `SPTMultiCoreAI_Native.pdb`)
4. Launch the game — `V3_Full` zero-visual-loss optimization is active by default (`43/43 hooks verified`).

> **Upgrading from `v2.x` or `v3.0.0-test`**: open `F12` (ConfigurationManager) or edit `BepInEx\config\com.spt.multicoreai.cfg` to set `M1Stage = V3_Full`, `V3MultiCoreBrainPool = false`, `V3AsyncBatchRaycast = false`, `V31MainLodCache = true`, `V31MainLodMoveMeters = 0.5`, and `V31MainLodMaxAgeMs = 66` (or delete the old `.cfg` to regenerate fresh `v3.1.0` defaults).

---

## Historical Benchmark Reference (Interchange 30 AI, 4-tier hot-switch)

> i7-11800H 8C/16T + RTX 3060 Laptop, **30 active AI**, `HookTier=Off`, 4 tiers hot-switched via `Insert` at the exact same spot:
> **`Off` vanilla `48.3 FPS (20.69 ms, 1% Low 41.6)` → `M1c` `65.7 FPS` → `M4_v1` `73.7 FPS` → `V2_Full` `86.2 FPS (11.60 ms, 1% Low 68.7)`** (+78.4% FPS, +65.1% 1% Low; `v2.2.0` reached `96.0 FPS / 1% Low 79.6`). `v2.6.1` further lifts outdoor main-thread pressure and eliminates ~1.77 cores of idle spin waste, restoring full GPU utilization.

---

## In-Raid Hotkeys (`BepInEx\config\com.spt.multicoreai.cfg`)

| Hotkey | Action |
| :--- | :--- |
| `Insert` | Lossless cycle: `Off` → `M1c_FullM1` → `M4_v1` → `V2_Full` → `V3_Full` → `Off` |
| `F6` | Cycle HUD mode (`Hidden` default / `Compact` / `Detailed`) |
| `F7` | Pause / resume plugin |
| `F8` | Export Profiler Report v3 (Markdown + `profiler_history_v3.csv`) to `SPT-MultiCore-AI\logs\` |
| `RightAlt + F8` | Toggle F8 window size: `120f <-> 600f` (~10 s benchmark window) |
| `RightAlt + F5 / F6` | Hot-toggle `V25JobQueueSpinUs` (`0/10/20/30/60`) and `StealSpin` (`0x0A/0x7F`) |
| `RightAlt + F7` | Hot-toggle `AllCores <-> CoreIsolated` |
| `RightAlt + F9 / F11` | Single-switch A/B for `T2Parallel` / `bit 37 NativeVP` |
| `RightAlt + F10` | Cycle `JobWorkerCount` (`7 -> 6 -> 8 -> 11 -> 15`) |
| `F12` | BepInEx ConfigurationManager (individual toggles & optional shadow/loot tradeoffs) |

---

## Build from Source

> Requires `.NET 10 SDK` and `Rust (x86_64-pc-windows-msvc)`; exit `EscapeFromTarkov.exe` before deploying.

```powershell
# 1. Run Rust unit tests and build release DLL + PDB symbols
cargo test --manifest-path native\spt_multicore_native\Cargo.toml
cargo build --manifest-path native\spt_multicore_native\Cargo.toml --release

# 2. Build C# plugin and auto-deploy to BepInEx\plugins\SPTMultiCoreAI\
dotnet build SPT-MultiCore-AI.sln -c Release -p:DeployToGame=true
```

---

## Engineering Docs Index

- `docs/00` ~ `docs/12` — M0 ~ M4 reverse-engineering research, WPR #1~#4 flamegraphs & empirical reports
- `docs/v2_audit/00` ~ `04` — V2 full code audit & Rust takeover target analysis
- `docs/13_V25_Development_Plan.md` / `docs/14_V26_Development_Plan.md` / `docs/15_V26_Benchmark_Protocol.md` — V2.5 / V2.6 plans & fixed-point benchmark protocol

## License

MIT + NO CLAUDE License (MITNC-1.0). See [LICENSE](LICENSE).
