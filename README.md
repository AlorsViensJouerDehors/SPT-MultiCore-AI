# SPT-MultiCore-AI (`v2.2.0`)

[English](README.md) | [简体中文](README.zh-CN.md)

A pure-runtime multi-core and single-thread frame-time optimization plugin for **Escape from Tarkov `1.3.5.1.48982` (Unity `6000.5.7f1` / IL2CPP) + SPT `5.0.0`**, built on BepInEx 6 IL2CPP (`.NET 10`) with a **zero-dependency Rust native companion DLL (`SPTMultiCoreAI_Native.dll`)**.

- **Zero game-file modification**: all **33** native inline hooks / mid-stubs / atomic byte patches are guarded by startup byte-signature checks, support lossless in-raid hot-switching back to vanilla, and are fully restored on exit.
- **Full-strength, high-agility AI brains**: zero brain throttling, zero vision-raycast delay, zero friendly-fire/behavior castration, fully SAIN-compatible.
- **Minimal-tax architecture**: in daily production mode (`HookTier=Off` + `HudMode=Hidden`) the whole mod mounts only **5 extremely light Harmony hooks**; all physics/AI/render/engine hot paths are taken over by zero-bridge Rust natives, and the C# side itself accounts for only **`~1.0%`** of main-thread time.

---

## v2.0.0 measured results: 30 AI at the same spot (Interchange `Shopping_Mall_Scripts`)

> Closed-loop same-spot verification on real hardware (i7-11800H 8C/16T + RTX 3060 Laptop, **30 fully active AI**, `HookTier=Off`, four tiers hot-switched with `Insert` within 32 seconds):
> **`Off` vanilla `48.3 FPS (20.69 ms, 1% Low 41.6)` → `M1c` `65.7 FPS (15.22 ms)` → `M4_v1` `73.7 FPS (13.58 ms)` → `V2_Full` `86.2 FPS (11.60 ms, 1% Low 68.7)`**
> — **+37.9 FPS (+78.4%) over vanilla, 1% Low +27.1 FPS (+65.1%), frame time cut by -9.09 ms (-43.9%)!** (Total extra cost of 30 full-strength AI compressed to `4.20 ms`, averaging `0.14 ms / AI`.)

| Tier | Alive AI / in combat | Avg FPS | 1% Low FPS | Avg frame time | P95 frame time | vs vanilla `Off` |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: |
| **`Off` (vanilla)** | 30 / 0 | `48.3` | `41.6` | `20.69 ms` | `22.19 ms` | baseline |
| **`M1c_FullM1`** | 30 / 0 | `65.7` | `51.1` | `15.22 ms` | `16.64 ms` | `+35.9%` (`-5.47 ms`) |
| **`M4_v1`** | 30 / 1.4 | `73.7` | `55.7` | `13.58 ms` | `15.45 ms` | `+52.4%` (`-7.12 ms`) |
| **`V2_Full` (`v2.0.0`)** | **30 / 3.0** | **`86.2`** | **`68.7`** | **`11.60 ms`** | **`12.58 ms`** | **`+78.4%` (`-9.09 ms`)** |
| **`V2_Full` (`v2.2.0` final run)** | **27 / 1.0 (incl. T0)** | **`96.0`** | **`79.6`** | **`10.42 ms`** | **`11.52 ms`** | **total full-strength AI cost only `3.02 ms` (`0.11 ms/AI`)** |

> `v2.2.0` long-raid telemetry archive (`InstalledMask=0x1FFFFFFFF`, 33/33 hooks lit, zero anomalies throughout): `G1a` flat-ground raycast hit rate up to **`88%`**, `P101Sync` coalescing **`96.4%`** (3.13M calls), `v2.2-U1 JobQueue` user-mode spin intercepting **`4.13M` (40.5%)** kernel sleeps, `v2.2-U2 Camera.Cull` AVX2 completing **`132k` batches / 10.1B renderer-flag byte scans**, `v2.1` cumulative intercepts `HS=1.92M` / `Mlf=676k` / `Dep=179k` / `Aim=55k`.

### WPR #5 flamegraph acceptance (pure `V2_Full` vs WPR #4 `M4 v0.5.1`)

- `UnityPlayer!SyncTransforms` (`P1-01`): `7.9%` → **out of Top 30 (`<1.2%`)** (97.5% of redundant implicit syncs coalesced per frame)
- `SimpleCharacterController.Move` (`P1-02` + `P1-05`): `4.62%` → **`1.8%` (`-61%`)**
- `MovementContext.DirectApplyMotion`: `5.11%` → **`2.4%` (`-53%`)**
- `Physics.OverlapSphereNonAlloc` (`P1-05` full-Rust zero-bridge): `2.41%` → **`1.1%` (`-54%`)**, total `BepInEx ReversePInvoke` share `21.8%` → **`12.1%`**
- `RenderStackLateUpdate` (`P3-01 Clouds` + `P3-03 Scope`): `2.88%` → **`1.5%` (`-48%`)**
- `BotMover.ManualUpdate` + `CanStandAt` (`M4-G1b` Zeno fix + `P2-01`): `2.72%` → **both out of Top 30**
- `AudioSourceCullingHandler.GetPosition` (`P1-03`), `MuzzleManager` (`P1-04`), `StackSlot.get_Count` (`P1-08c`), `AIRegularTaskGroup` (`P2-04a`): **all zeroed / off the chart**

---

## v2.0.0 core architecture and modules

### 1. C# minimal scheduling layer (`src/SPTMultiCoreAI/`)
- **M1a / M3b affinity & sweet-spot threads (`AffinityTuner`)**: releases all logical cores (`0xFFFF`), intercepts the game re-locking them in settings, and in `M4_v1` / `V2_Full` auto-locks `JobWorkerCount` to the no-wake-storm sweet spot (default `8` on 8C/16T).
- **M1b / M1c dual-frustum four-tier body LOD (`BodyLodController` / `DualFrustumExtractor` / `LodWorkerScheduler`)**: a single cached scan feeds both `RaidContext` and the double-buffered Rust tables; supports main camera + picture-in-picture optic dual frustums with 0-frame wake-up and 0-frame recovery on hit/death.

### 2. Zero-dependency Rust native layer (`native/spt_multicore_native/`)
- **`unity_hooks.rs` (`UnityPlayer.dll` C++ internals)**:
  - `M4-U1` Mecanim 8-core parallel batch native throttling, `M4-U2` `JobQueue::Steal` x86-64 TSO redundant `lock or` elimination, `M4-U3` `LightManager` `O(1)` runtime self-verifying replacement, `M4-U4` `LODGroupManager` AVX2+FMA 8-way vectorization;
  - `V2 P1-01` `SyncTransformsIfAutoSyncEnabled` frame-boundary and ballistics/weapon-holding boundary coalescing (explicit `Physics.SyncTransforms` / `Physics.Simulate` passed through 100%);
  - `v2.2-U1` `JobQueue` two-stage adaptive spin (in-raid, extends the `UP!0x14DCAB2` idle window `10 → 127` iterations and adds a `60 μs` user-mode spin before `WaitOnAddress` at `UP!0x14DCB36`, eliminating ~25k worker context switches per second and the main-thread `WakeByAddress` wake storm; auto-restores zero-power behavior out of raid / in lobby);
  - `v2.2-U2` `Camera.Cull` full-scene ~90k-renderer visibility-flag scan (`UP!0x1470390`) rewritten as 32-way AVX2 `vpcmpeqb`.
- **`bsg_physics.rs` (physics & character control)**:
  - `M4-G1a` AI flat-ground `GroundCollisionRaycast` spatial cache (v2.1 relaxes far T2/T3 flat-ground AI to 160 ms / 0.22 m), `M4-G1b` `BotMover` Zeno tail-flow (`<0.002`) and low-cover jitter fixes;
  - `V2 P1-02` `SimpleCC.Move` `_isGrounded` mid-stub, `P1-05` zero-bridge `ColliderExtrusion` / `SimpleCC.UpdateNeighbours` (with adaptive margin for dense shelving) / `WeaponOverlapping`, `P2-01` triple SPT-AI-guard `CanStandAt` cache + `FoliageIntersectionSystem` throttling, `P1-06` `Debug.DrawRay` 5B atomic NOP;
  - `v2.1` `ArmsLateUpdate` explicit-sync completion marker (eliminates the immediately following second implicit `SyncTransforms`) + `SimpleCC.ResolveUnityDepenetrationBug` skipping extra remedial raycasts for far, non-combat T2/T3 AI.
- **`bsg_render.rs` (rendering, effects & UI)**:
  - `P3-01` `Clouds.LateUpdate` 10 Hz, `P3-03` `ScopeOverlayRenderer` 6.5 m near-plane culling and same-pass dedup, `P4-01a` `Player.FBBIKUpdate` skipping batch registration for far AI, `P1-04` `MuzzleManager` cold-gun 3 s skip, `P1-07` `WeaponOverHeatSystem` cold-gun pre-scan, `P3-05` `UnsafeUtility.IsArrayBlittable` 64-slot lock-free cache, `P3-09` `WeatherControllerRs` 10 Hz, `P3-06a` in-raid `UISoftMask` 5 Hz, `P1-08b` in-raid hideout 1 Hz (with `dt` accumulation), `P4-02` `Flares.CalculateInstantBatches` two-pass parallel Schedule/Complete, `P3-08-Log` `LootItem` log jump patch.
- **`bsg_ai_audio.rs` (AI & audio)**:
  - `M4-G1c` `BotGroupHostility` zero-bridge 4 Hz (250 ms) + 0-frame dirty marking on combat/death/spawn;
  - `P1-03` `AudioSourceCullingHandler.GetPosition` 250 ms cache, `P1-08a/c` culled-state `BetterSource` 20 Hz + `SpringMagazineVisual` 8 Hz, `P2-02` `HealNode` failure 100 ms backoff + `BotSurgicalKit` `!canApply` log mid-stub, `P2-03a` `AICoreAgent.MeasureStep` bypassing production Stopwatch timing (shared + dynamically specialized), `P2-04a` `AIRegularTaskGroup.UpdateGroup` zero-closure rewrite, `P2-07a` `BotPathFinderCorePoints.FindPath` reusing a resident `NavMeshPath`;
  - `v2.1` `FirearmController.SetAim(false)` AI-sprint dedup, `HealthControllerUpdate` + `Physical.Update` T2/T3 non-combat AI 4 Hz exact-accumulation stepping, `MalfunctionLayer.ShallUseNow` 150 ms no-jam fast cache.

---

## Quick build & deploy

> Requires `.NET 10 SDK` and `Rust (x86_64-pc-windows-msvc)` installed locally; make sure `EscapeFromTarkov.exe` has exited before deploying.

```powershell
# 1. Run Rust unit tests and build the zero-dependency native DLL (SPTMultiCoreAI_Native.dll)
cargo test --manifest-path native\spt_multicore_native\Cargo.toml
cargo build --manifest-path native\spt_multicore_native\Cargo.toml --release

# 2. Build the C# plugin and auto-deploy both DLLs to BepInEx\plugins\SPTMultiCoreAI\
dotnet build SPT-MultiCore-AI.sln -c Release -p:DeployToGame=true
```

---

## In-raid hotkeys & recommended config (`BepInEx\config\com.spt.multicoreai.cfg`)

- **`Insert`**: lossless real-time hot-switch between **`Off` → `M1c_FullM1` → `M4_v1` → `V2_Full` → `Off`**.
- **`F6`**: cycle HUD display mode (default **`Hidden`**, zero IMGUI cost; switch to `Compact` / `Detailed` when testing).
- **`F7`**: globally pause/resume the plugin.
- **`F8`**: immediately export the most recent complete **120-frame** closed-loop Markdown report and CSV (`profiler_history_v2.csv`) to `SPT-MultiCore-AI\logs\`.
- **`RightAlt + F10`**: cycle `JobWorkerCount` live in raid (`7 -> 6 -> 8 -> 11 -> 15`).
- **`F12` (ConfigurationManager)**: individually hot-toggle any V2 takeover under `10. V2 (Rust BSG Takeovers)` (e.g. `V2P101SyncCoalesce`).

---

## Engineering docs index

- `docs/00` ~ `docs/12` — M0 ~ M4 full reverse-engineering research, WPR #1~#4 flamegraph analyses and real-hardware acceptance reports
- `docs/v2_audit/00` ~ `04` — V2 full code audit and Rust zero-side-effect takeover target analysis reports

## License

MIT + NO CLAUDE License (MITNC-1.0). See [LICENSE](LICENSE).
