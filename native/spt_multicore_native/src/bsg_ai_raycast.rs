use core::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::Mutex;

use crate::bsg_common::{FRAME_INDEX, IN_RAID, Ray, RaycastHit, Vec3};
use crate::hook::{AtomicCodePatch, RelaySlab, StubBuilder};
use crate::sync_primitives::MainThreadCell;

// ==================== Verified GameAssembly.dll AI Raycast Call-Sites (EFT 1.3.5.1.48982) ====================
// All 5 call sites are exact 5-byte `E8 rel32` direct calls verified byte-for-byte from GameAssembly.dll:
//   1) AIUtility.CanShootToTarget (GA!0x170ADC0) +0x239 -> call Physics.Raycast(4) (GA!0x55D0980)
//   2) AIUtility.CanShootToTarget (GA!0x170ADC0) +0x31D -> call Physics.Raycast(4) (GA!0x55D0980) [doubleSide]
//   3) CoverFindLibrary.CheckCanShotHide (GA!0x1B52740) +0x33E -> call Physics.Raycast(4) (GA!0x55D0980)
//   4) EnemyPartVision.DoCastAndCacheObstacles (GA!0x1AB2C50) +0x104 -> call Physics.Linecast(5) (GA!0x55D0E70)
//   5) EnemyPartVision.CheckCanShoot (GA!0x1AB4AC0) +0x4DA -> call Physics.Linecast(5) (GA!0x55D0E70)
//
// Because we redirect ONLY these 5 mid-function call sites (never method prologues and never global Physics.*),
// we have ZERO ReversePInvoke overhead, ZERO interference with SAIN/Fika prologue hooks, ZERO impact on
// non-AI raycasts, and 100% of EFT's downstream smoke/foliage/tag/obstacle logic runs untouched!

const RVA_PHYSICS_RAYCAST4: usize = 0x55D0980;
const RVA_PHYSICS_LINECAST5: usize = 0x55D0E70;
const RVA_RAYCAST_HIT_GET_COLLIDER: usize = 0x55DB3F0;

const RVA_SITE_CANSHOOT_FWD: usize = 0x170AFF9;
const RVA_SITE_CANSHOOT_REV: usize = 0x170B0DD;
const RVA_SITE_CHECKSHOT_HIDE: usize = 0x1B52A7E;
const RVA_SITE_VISION_DOCAST: usize = 0x1AB2D54;
const RVA_SITE_VISION_CANSHOOT: usize = 0x1AB4F9A;

const SIG_SITE_CANSHOOT_FWD: [u8; 5] = [0xE8, 0x82, 0x59, 0xEC, 0x03];
const SIG_SITE_CANSHOOT_REV: [u8; 5] = [0xE8, 0x9E, 0x58, 0xEC, 0x03];
const SIG_SITE_CHECKSHOT_HIDE: [u8; 5] = [0xE8, 0xFD, 0xDE, 0xA7, 0x03];
const SIG_SITE_VISION_DOCAST: [u8; 5] = [0xE8, 0x17, 0xE1, 0xB1, 0x03];
const SIG_SITE_VISION_CANSHOOT: [u8; 5] = [0xE8, 0xD1, 0xBE, 0xB1, 0x03];

// ==================== Feature Gate & Telemetry (ZERO static mut!) ====================
pub static ENABLE_V32_RAY_CACHE: AtomicBool = AtomicBool::new(false);
pub static STAT_V32_RAY_VISION_HITS: AtomicU64 = AtomicU64::new(0);
pub static STAT_V32_RAY_COVER_HITS: AtomicU64 = AtomicU64::new(0);
pub static STAT_V32_RAY_MISSES: AtomicU64 = AtomicU64::new(0);
pub static STAT_V32_RAY_BATCH_PUBLISHED: AtomicU64 = AtomicU64::new(0);

// ==================== ABI-Exact FFI Structs (1:1 with C# NativeBridge.cs) ====================

#[repr(C)]
#[derive(Clone, Copy)]
pub struct PendingRay {
    pub from: Vec3,         // +0x00 (12B)
    pub to: Vec3,           // +0x0C (12B)
    pub layer_mask: i32,    // +0x18 (4B)
    pub query_trigger: i32, // +0x1C (4B)
}
const _: () = assert!(core::mem::size_of::<PendingRay>() == 32);

impl PendingRay {
    pub const EMPTY: Self = Self {
        from: Vec3::ZERO,
        to: Vec3::ZERO,
        layer_mask: 0,
        query_trigger: 0,
    };
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct BatchRayResult {
    pub from: Vec3,         // +0x00 (12B)
    pub to: Vec3,           // +0x0C (12B)
    pub layer_mask: i32,    // +0x18 (4B)
    pub query_trigger: i32, // +0x1C (4B)
    pub hit: RaycastHit,    // +0x20 (48B)
    pub has_hit: u8,        // +0x50 (1B)
    pub _pad: [u8; 7],      // +0x51 (7B)
}
const _: () = assert!(core::mem::size_of::<BatchRayResult>() == 88);

// ==================== Main-Thread-Owned Spatial Ray Cache & Pending Batch Queue ====================
// All 5 hooked call sites, `drain_pending_rays`, and `publish_batch_results` execute exclusively on
// the Unity Main Thread (JobWorkers only read/write Unity NativeArrays while jobs are in flight),
// so MainThreadCell gives zero-lock, zero-overhead access with zero `static mut`.

const RAY_CACHE_SLOTS: usize = 2048; // Power of 2; 2-way set-associative (~180 KB, L2-resident)
const RAY_CACHE_MASK: usize = RAY_CACHE_SLOTS - 1;
const MAX_PENDING_RAYS: usize = 256;

// Distance / age / tolerance thresholds (strictly keep CQB 100% vanilla sync!)
const VISION_MIN_DIST_SQ: f32 = 15.0 * 15.0; // <= 15m close-quarters vision: 0-frame vanilla sync
const COVER_MIN_DIST_SQ: f32 = 10.0 * 10.0;  // <= 10m close cover: 0-frame vanilla sync
const MAX_RAY_DIST_SQ: f32 = 500.0 * 500.0;
const VISION_MAX_AGE_FRAMES: u64 = 2;        // ~20-25ms max age for vision/shoot checks
const COVER_MAX_AGE_FRAMES: u64 = 8;         // ~80-100ms max age for static wall cover checks
const VISION_TOL_FROM_SQ: f32 = 0.25 * 0.25; // <= 25cm bot movement tolerance
const VISION_TOL_TO_SQ: f32 = 0.30 * 0.30;   // <= 30cm target movement tolerance
const COVER_TOL_SQ: f32 = 0.40 * 0.40;       // <= 40cm cover/threat tolerance

#[derive(Clone, Copy)]
struct RayCacheEntry {
    key_hash: u64,
    frame_id: u64,
    from: Vec3,
    to: Vec3,
    layer_mask: i32,
    query_trigger: i32,
    has_hit: u8,
    _pad: [u8; 3],
    hit: RaycastHit,
}

impl RayCacheEntry {
    const EMPTY: Self = Self {
        key_hash: 0,
        frame_id: 0,
        from: Vec3::ZERO,
        to: Vec3::ZERO,
        layer_mask: 0,
        query_trigger: 0,
        has_hit: 0,
        _pad: [0; 3],
        hit: RaycastHit {
            point: Vec3::ZERO,
            normal: Vec3::ZERO,
            face_id: 0,
            distance: 0.0,
            uv_x: 0.0,
            uv_y: 0.0,
            collider_id: 0,
        },
    };
}

struct RayCacheState {
    cache: [RayCacheEntry; RAY_CACHE_SLOTS],
    pending_rays: [PendingRay; MAX_PENDING_RAYS],
    pending_hashes: [u64; MAX_PENDING_RAYS],
    pending_count: usize,
}

impl RayCacheState {
    const fn new() -> Self {
        Self {
            cache: [RayCacheEntry::EMPTY; RAY_CACHE_SLOTS],
            pending_rays: [PendingRay::EMPTY; MAX_PENDING_RAYS],
            pending_hashes: [0u64; MAX_PENDING_RAYS],
            pending_count: 0,
        }
    }

    #[inline]
    fn probe(
        &self,
        hash: u64,
        from: Vec3,
        to: Vec3,
        layer_mask: i32,
        query_trigger: i32,
        cur_frame: u64,
        max_age: u64,
        tol_from_sq: f32,
        tol_to_sq: f32,
    ) -> Option<(RayCacheEntry, u64)> {
        let s0 = (hash as usize) & RAY_CACHE_MASK;
        let s1 = s0 ^ 1;
        for &idx in &[s0, s1] {
            let e = self.cache[idx];
            if e.key_hash == hash
                && e.layer_mask == layer_mask
                && e.query_trigger == query_trigger
                && cur_frame >= e.frame_id
            {
                let age = cur_frame - e.frame_id;
                if age <= max_age
                    && from.dist_sq(e.from) <= tol_from_sq
                    && to.dist_sq(e.to) <= tol_to_sq
                {
                    return Some((e, age));
                }
            }
        }
        None
    }

    #[inline]
    fn insert(
        &mut self,
        hash: u64,
        from: Vec3,
        to: Vec3,
        layer_mask: i32,
        query_trigger: i32,
        cur_frame: u64,
        has_hit: u8,
        hit: RaycastHit,
    ) {
        let s0 = (hash as usize) & RAY_CACHE_MASK;
        let s1 = s0 ^ 1;
        let e0 = &self.cache[s0];
        let e1 = &self.cache[s1];
        let dst = if e0.key_hash == hash || e0.key_hash == 0 {
            s0
        } else if e1.key_hash == hash || e1.key_hash == 0 {
            s1
        } else if e0.frame_id <= e1.frame_id {
            s0
        } else {
            s1
        };

        self.cache[dst] = RayCacheEntry {
            key_hash: hash,
            frame_id: cur_frame,
            from,
            to,
            layer_mask,
            query_trigger,
            has_hit,
            _pad: [0; 3],
            hit,
        };
    }

    #[inline]
    fn enqueue_pending(&mut self, from: Vec3, to: Vec3, layer_mask: i32, query_trigger: i32, hash: u64) {
        let n = self.pending_count;
        if n >= MAX_PENDING_RAYS {
            return;
        }
        let scan_start = n.saturating_sub(32);
        for i in scan_start..n {
            if self.pending_hashes[i] == hash {
                return;
            }
        }
        self.pending_hashes[n] = hash;
        self.pending_rays[n] = PendingRay {
            from,
            to,
            layer_mask,
            query_trigger,
        };
        self.pending_count = n + 1;
    }

    fn reset(&mut self) {
        for e in &mut self.cache {
            e.key_hash = 0;
            e.frame_id = 0;
        }
        self.pending_count = 0;
    }
}

static RAY_STATE: MainThreadCell<RayCacheState> = MainThreadCell::new(RayCacheState::new());

// ==================== Hook State (ZERO static mut!) ====================
static FN_PHYSICS_RAYCAST4: AtomicUsize = AtomicUsize::new(0);
static FN_PHYSICS_LINECAST5: AtomicUsize = AtomicUsize::new(0);
static FN_RAYCAST_HIT_GET_COLLIDER: AtomicUsize = AtomicUsize::new(0);

static CALL_SITE_PATCHES: Mutex<[AtomicCodePatch; 5]> = Mutex::new([
    AtomicCodePatch::empty(),
    AtomicCodePatch::empty(),
    AtomicCodePatch::empty(),
    AtomicCodePatch::empty(),
    AtomicCodePatch::empty(),
]);

type PhysicsRaycast4Fn = unsafe extern "C" fn(
    ray: *const Ray,
    out_hit: *mut RaycastHit,
    max_distance: f32,
    layer_mask: i32,
    method: *const u8,
) -> u8;

type PhysicsLinecast5Fn = unsafe extern "C" fn(
    start: *const Vec3,
    end: *const Vec3,
    out_hit: *mut RaycastHit,
    layer_mask: i32,
    query_trigger: i32,
    method: *const u8,
) -> u8;

type RaycastHitGetColliderFn = unsafe extern "C" fn(hit: *const RaycastHit, method: *const u8) -> *mut u8;

// ==================== Spatial Hash ====================

#[inline(always)]
fn quantize_half_m(v: f32) -> i32 {
    // 0.50m grid cell: floor(v * 2.0) without calling libm floorf
    let s = v * 2.0;
    let i = s as i32;
    if s < (i as f32) { i - 1 } else { i }
}

#[inline(always)]
fn compute_segment_hash(from: Vec3, to: Vec3, layer_mask: i32, query_trigger: i32) -> u64 {
    let fx = quantize_half_m(from.x) as i64 as u64;
    let fy = quantize_half_m(from.y) as i64 as u64;
    let fz = quantize_half_m(from.z) as i64 as u64;
    let tx = quantize_half_m(to.x) as i64 as u64;
    let ty = quantize_half_m(to.y) as i64 as u64;
    let tz = quantize_half_m(to.z) as i64 as u64;
    let meta = ((layer_mask as u32 as u64) << 8) ^ (query_trigger as u32 as u64);

    let mut h = 0x9E37_79B9_7F4A_7C15u64;
    h = (h ^ fx).wrapping_mul(0xBF58_476D_1CE4_E5B9);
    h = (h ^ fy).wrapping_mul(0x94D0_49BB_1331_11EB);
    h = (h ^ fz).wrapping_mul(0xBF58_476D_1CE4_E5B9);
    h = (h ^ tx).wrapping_mul(0x94D0_49BB_1331_11EB);
    h = (h ^ ty).wrapping_mul(0xBF58_476D_1CE4_E5B9);
    h = (h ^ tz).wrapping_mul(0x94D0_49BB_1331_11EB);
    h = (h ^ meta).wrapping_mul(0x94D0_49BB_1331_11EB);
    h ^= h >> 31;
    if h == 0 { 1 } else { h }
}

// ==================== Public FFI Bridge for C# 8-Core AsyncBatchRaycastPool ====================

pub unsafe fn drain_pending_rays(out: *mut PendingRay, max_count: usize) -> usize {
    unsafe {
        RAY_STATE.with_mut(|st| {
            if out.is_null() || max_count == 0 {
                st.pending_count = 0;
                return 0;
            }
            let n = st.pending_count.min(max_count);
            if n > 0 {
                core::ptr::copy_nonoverlapping(st.pending_rays.as_ptr(), out, n);
            }
            st.pending_count = 0;
            n
        })
    }
}

pub unsafe fn publish_batch_results(results: *const BatchRayResult, count: usize) {
    if results.is_null() || count == 0 {
        return;
    }
    let cur_frame = FRAME_INDEX.load(Ordering::Relaxed);
    let clamped = count.min(MAX_PENDING_RAYS * 2);
    let slice = unsafe { core::slice::from_raw_parts(results, clamped) };
    let mut published = 0u64;
    unsafe {
        RAY_STATE.with_mut(|st| {
            for r in slice {
                if !r.from.x.is_finite()
                    || !r.from.y.is_finite()
                    || !r.from.z.is_finite()
                    || !r.to.x.is_finite()
                    || !r.to.y.is_finite()
                    || !r.to.z.is_finite()
                {
                    continue;
                }
                let hash = compute_segment_hash(r.from, r.to, r.layer_mask, r.query_trigger);
                st.insert(
                    hash,
                    r.from,
                    r.to,
                    r.layer_mask,
                    r.query_trigger,
                    cur_frame,
                    r.has_hit,
                    r.hit,
                );
                published += 1;
            }
        });
    }
    if published > 0 {
        STAT_V32_RAY_BATCH_PUBLISHED.fetch_add(published, Ordering::Relaxed);
    }
}

pub fn reset_caches() {
    unsafe {
        RAY_STATE.with_mut(|st| st.reset());
    }
}

// ==================== Call-Site Detours ====================

unsafe extern "C" fn detour_cover_raycast4(
    ray: *const Ray,
    out_hit: *mut RaycastHit,
    max_distance: f32,
    layer_mask: i32,
    method: *const u8,
) -> u8 {
    let orig: PhysicsRaycast4Fn =
        unsafe { core::mem::transmute(FN_PHYSICS_RAYCAST4.load(Ordering::Acquire)) };

    if !ENABLE_V32_RAY_CACHE.load(Ordering::Relaxed)
        || !IN_RAID.load(Ordering::Relaxed)
        || ray.is_null()
        || !max_distance.is_finite()
        || max_distance <= 10.0
        || max_distance > 500.0
    {
        return unsafe { orig(ray, out_hit, max_distance, layer_mask, method) };
    }

    let r = unsafe { *ray };
    let dlen_sq = r.direction.x * r.direction.x
        + r.direction.y * r.direction.y
        + r.direction.z * r.direction.z;
    if !r.origin.x.is_finite()
        || !r.origin.y.is_finite()
        || !r.origin.z.is_finite()
        || !dlen_sq.is_finite()
        || dlen_sq < 1e-6
    {
        return unsafe { orig(ray, out_hit, max_distance, layer_mask, method) };
    }

    let inv_len = max_distance / dlen_sq.sqrt();
    let from = r.origin;
    let to = Vec3 {
        x: from.x + r.direction.x * inv_len,
        y: from.y + r.direction.y * inv_len,
        z: from.z + r.direction.z * inv_len,
    };
    let dist_sq = from.dist_sq(to);
    if !dist_sq.is_finite() || dist_sq <= COVER_MIN_DIST_SQ || dist_sq > MAX_RAY_DIST_SQ {
        return unsafe { orig(ray, out_hit, max_distance, layer_mask, method) };
    }

    let cur_frame = FRAME_INDEX.load(Ordering::Relaxed);
    let hash = compute_segment_hash(from, to, layer_mask, 0);

    let hit_opt = unsafe {
        RAY_STATE.with_mut(|st| {
            if let Some((entry, age)) = st.probe(
                hash,
                from,
                to,
                layer_mask,
                0,
                cur_frame,
                COVER_MAX_AGE_FRAMES,
                COVER_TOL_SQ,
                COVER_TOL_SQ,
            ) {
                if age >= 2 {
                    st.enqueue_pending(from, to, layer_mask, 0, hash);
                }
                Some(entry)
            } else {
                st.enqueue_pending(from, to, layer_mask, 0, hash);
                None
            }
        })
    };

    if let Some(entry) = hit_opt {
        if !out_hit.is_null() {
            unsafe {
                *out_hit = if entry.has_hit != 0 {
                    entry.hit
                } else {
                    RayCacheEntry::EMPTY.hit
                };
            }
        }
        STAT_V32_RAY_COVER_HITS.fetch_add(1, Ordering::Relaxed);
        return entry.has_hit;
    }

    // Miss: run sync immediately for 0-frame accuracy, then seed cache
    STAT_V32_RAY_MISSES.fetch_add(1, Ordering::Relaxed);
    let res = unsafe { orig(ray, out_hit, max_distance, layer_mask, method) };
    let hit_val = if !out_hit.is_null() {
        unsafe { *out_hit }
    } else {
        RayCacheEntry::EMPTY.hit
    };
    unsafe {
        RAY_STATE.with_mut(|st| {
            st.insert(hash, from, to, layer_mask, 0, cur_frame, res, hit_val);
        });
    }
    res
}

#[inline]
unsafe fn handle_vision_linecast5(
    start: *const Vec3,
    end: *const Vec3,
    out_hit: *mut RaycastHit,
    layer_mask: i32,
    query_trigger: i32,
    method: *const u8,
    verify_collider_alive: bool,
) -> u8 {
    let orig: PhysicsLinecast5Fn =
        unsafe { core::mem::transmute(FN_PHYSICS_LINECAST5.load(Ordering::Acquire)) };

    if !ENABLE_V32_RAY_CACHE.load(Ordering::Relaxed)
        || !IN_RAID.load(Ordering::Relaxed)
        || start.is_null()
        || end.is_null()
    {
        return unsafe { orig(start, end, out_hit, layer_mask, query_trigger, method) };
    }

    let from = unsafe { *start };
    let to = unsafe { *end };
    let dist_sq = from.dist_sq(to);
    if !dist_sq.is_finite() || dist_sq <= VISION_MIN_DIST_SQ || dist_sq > MAX_RAY_DIST_SQ {
        return unsafe { orig(start, end, out_hit, layer_mask, query_trigger, method) };
    }

    let cur_frame = FRAME_INDEX.load(Ordering::Relaxed);
    let hash = compute_segment_hash(from, to, layer_mask, query_trigger);

    let cached = unsafe {
        RAY_STATE.with_ref(|st| {
            st.probe(
                hash,
                from,
                to,
                layer_mask,
                query_trigger,
                cur_frame,
                VISION_MAX_AGE_FRAMES,
                VISION_TOL_FROM_SQ,
                VISION_TOL_TO_SQ,
            )
        })
    };

    if let Some((entry, age)) = cached {
        let mut valid = true;
        if !out_hit.is_null() {
            if entry.has_hit != 0 {
                unsafe { *out_hit = entry.hit };
                // For DoCastAndCacheObstacles: verify cached hit Collider still exists (prevents NRE
                // if a destructible window/door disappeared during the 1-frame async window!).
                let get_col_addr = FN_RAYCAST_HIT_GET_COLLIDER.load(Ordering::Acquire);
                if verify_collider_alive && get_col_addr != 0 {
                    let get_col: RaycastHitGetColliderFn =
                        unsafe { core::mem::transmute(get_col_addr) };
                    if unsafe { get_col(out_hit, core::ptr::null()) }.is_null() {
                        valid = false;
                    }
                }
            } else {
                unsafe { *out_hit = RayCacheEntry::EMPTY.hit };
            }
        }

        if valid {
            if age >= 1 {
                unsafe {
                    RAY_STATE.with_mut(|st| {
                        st.enqueue_pending(from, to, layer_mask, query_trigger, hash);
                    });
                }
            }
            STAT_V32_RAY_VISION_HITS.fetch_add(1, Ordering::Relaxed);
            return entry.has_hit;
        }
    }

    // Miss (or stale destroyed collider): enqueue for 8-core async batch, run sync now, seed cache
    STAT_V32_RAY_MISSES.fetch_add(1, Ordering::Relaxed);
    unsafe {
        RAY_STATE.with_mut(|st| {
            st.enqueue_pending(from, to, layer_mask, query_trigger, hash);
        });
    }
    let res = unsafe { orig(start, end, out_hit, layer_mask, query_trigger, method) };
    let hit_val = if !out_hit.is_null() {
        unsafe { *out_hit }
    } else {
        RayCacheEntry::EMPTY.hit
    };
    unsafe {
        RAY_STATE.with_mut(|st| {
            st.insert(hash, from, to, layer_mask, query_trigger, cur_frame, res, hit_val);
        });
    }
    res
}

unsafe extern "C" fn detour_vision_linecast5(
    start: *const Vec3,
    end: *const Vec3,
    out_hit: *mut RaycastHit,
    layer_mask: i32,
    query_trigger: i32,
    method: *const u8,
) -> u8 {
    unsafe {
        handle_vision_linecast5(
            start,
            end,
            out_hit,
            layer_mask,
            query_trigger,
            method,
            true, // DoCastAndCacheObstacles calls hit.collider -> must verify collider alive!
        )
    }
}

unsafe extern "C" fn detour_shoot_linecast5(
    start: *const Vec3,
    end: *const Vec3,
    out_hit: *mut RaycastHit,
    layer_mask: i32,
    query_trigger: i32,
    method: *const u8,
) -> u8 {
    unsafe {
        handle_vision_linecast5(
            start,
            end,
            out_hit,
            layer_mask,
            query_trigger,
            method,
            false, // CheckCanShoot never calls hit.collider
        )
    }
}

// ==================== Call-Site Patch Installation & Live Toggle ====================

unsafe fn make_call_site_patch(
    site_addr: usize,
    expected_sig: &[u8; 5],
    relay_addr: usize,
) -> Option<AtomicCodePatch> {
    let rel = (relay_addr as isize) - ((site_addr + 5) as isize);
    if rel < i32::MIN as isize || rel > i32::MAX as isize {
        return None;
    }
    let mut call_bytes = [0u8; 5];
    call_bytes[0] = 0xE8;
    call_bytes[1..5].copy_from_slice(&(rel as i32).to_le_bytes());
    unsafe { AtomicCodePatch::verify(site_addr, expected_sig, &call_bytes).ok() }
}

unsafe fn alloc_relay_thunk(slab: &RelaySlab, detour_addr: usize) -> Option<usize> {
    let thunk = slab.alloc_chunk(16).ok()?;
    let mut sb = StubBuilder::new();
    sb.emit_abs_jmp(detour_addr as u64);
    unsafe {
        core::ptr::copy_nonoverlapping(sb.as_slice().as_ptr(), thunk, sb.as_slice().len());
    }
    Some(thunk as usize)
}

/// Installs signature-verified call-site patches for bit 43 (`V3.2-RAY`).
/// Patches start INACTIVE (vanilla bytes untouched) until `sync_ray_patches()` activates them in-raid.
pub unsafe fn install_all(ga_base: usize, slab: &RelaySlab) -> u64 {
    FN_PHYSICS_RAYCAST4.store(ga_base + RVA_PHYSICS_RAYCAST4, Ordering::Release);
    FN_PHYSICS_LINECAST5.store(ga_base + RVA_PHYSICS_LINECAST5, Ordering::Release);
    FN_RAYCAST_HIT_GET_COLLIDER.store(ga_base + RVA_RAYCAST_HIT_GET_COLLIDER, Ordering::Release);

    let Some(relay_cover) =
        (unsafe { alloc_relay_thunk(slab, detour_cover_raycast4 as *const () as usize) })
    else {
        return 0;
    };
    let Some(relay_vision) =
        (unsafe { alloc_relay_thunk(slab, detour_vision_linecast5 as *const () as usize) })
    else {
        return 0;
    };
    let Some(relay_shoot) =
        (unsafe { alloc_relay_thunk(slab, detour_shoot_linecast5 as *const () as usize) })
    else {
        return 0;
    };

    let sites: [(usize, &[u8; 5], usize); 5] = [
        (ga_base + RVA_SITE_CANSHOOT_FWD, &SIG_SITE_CANSHOOT_FWD, relay_cover),
        (ga_base + RVA_SITE_CANSHOOT_REV, &SIG_SITE_CANSHOOT_REV, relay_cover),
        (ga_base + RVA_SITE_CHECKSHOT_HIDE, &SIG_SITE_CHECKSHOT_HIDE, relay_cover),
        (ga_base + RVA_SITE_VISION_DOCAST, &SIG_SITE_VISION_DOCAST, relay_vision),
        (ga_base + RVA_SITE_VISION_CANSHOOT, &SIG_SITE_VISION_CANSHOOT, relay_shoot),
    ];

    let mut verified = [AtomicCodePatch::empty(); 5];
    for (i, &(addr, sig, relay)) in sites.iter().enumerate() {
        let Some(p) = (unsafe { make_call_site_patch(addr, sig, relay) }) else {
            return 0;
        };
        verified[i] = p;
    }

    if let Ok(mut guard) = CALL_SITE_PATCHES.lock() {
        *guard = verified;
        1u64 << 43
    } else {
        0
    }
}

/// Synchronizes all 5 call-site patches with `ENABLE_V32_RAY_CACHE && IN_RAID`.
/// Outside raid or when toggled off in F12, original `E8 rel32` bytes are cleanly restored.
pub unsafe fn sync_ray_patches() {
    let want = ENABLE_V32_RAY_CACHE.load(Ordering::SeqCst) && IN_RAID.load(Ordering::SeqCst);
    if let Ok(mut guard) = CALL_SITE_PATCHES.lock() {
        for p in guard.iter_mut() {
            let _ = unsafe { p.set_active(want) };
        }
    }
}

pub unsafe fn uninstall_all() {
    ENABLE_V32_RAY_CACHE.store(false, Ordering::SeqCst);
    unsafe {
        sync_ray_patches();
    }
    reset_caches();
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_ray_cache_2way_tolerance_ttl_and_batch_roundtrip() {
        reset_caches();
        FRAME_INDEX.store(100, Ordering::SeqCst);

        let from = Vec3 { x: 10.10, y: 1.60, z: 20.15 };
        let to = Vec3 { x: 45.20, y: 1.55, z: 20.10 };
        let mask = 0x1200;
        let trig = 1;

        let mut hit = RayCacheEntry::EMPTY.hit;
        hit.distance = 22.5;
        hit.collider_id = 0x1234_5678_9ABC;

        // 1) Publish batch result from 8-core JobWorker
        let batch_res = [BatchRayResult {
            from,
            to,
            layer_mask: mask,
            query_trigger: trig,
            hit,
            has_hit: 1,
            _pad: [0; 7],
        }];
        unsafe { publish_batch_results(batch_res.as_ptr(), batch_res.len()) };

        // 2) Nearby query (+0.15m from, +0.20m to, frame +1) MUST hit with exact RaycastHit!
        let from_near = Vec3 { x: 10.25, y: 1.60, z: 20.15 };
        let to_near = Vec3 { x: 45.40, y: 1.55, z: 20.10 };
        let h = compute_segment_hash(from_near, to_near, mask, trig);
        let found = unsafe {
            RAY_STATE.with_ref(|st| {
                st.probe(
                    h,
                    from_near,
                    to_near,
                    mask,
                    trig,
                    101,
                    VISION_MAX_AGE_FRAMES,
                    VISION_TOL_FROM_SQ,
                    VISION_TOL_TO_SQ,
                )
            })
        };
        assert!(found.is_some());
        let (entry, age) = found.unwrap();
        assert_eq!(age, 1);
        assert_eq!(entry.has_hit, 1);
        assert_eq!(entry.hit.collider_id, 0x1234_5678_9ABC);

        // 3) Movement > 0.30m on target MUST miss (no shooting through walls on peek!)
        let to_far = Vec3 { x: 45.49, y: 1.55, z: 20.45 };
        let h_far = compute_segment_hash(from, to_far, mask, trig);
        assert!(unsafe {
            RAY_STATE.with_ref(|st| {
                st.probe(
                    h_far,
                    from,
                    to_far,
                    mask,
                    trig,
                    101,
                    VISION_MAX_AGE_FRAMES,
                    VISION_TOL_FROM_SQ,
                    VISION_TOL_TO_SQ,
                )
            })
        }.is_none());

        // 4) Stale frame (+3 > VISION_MAX_AGE_FRAMES=2) MUST miss!
        assert!(unsafe {
            RAY_STATE.with_ref(|st| {
                st.probe(
                    h,
                    from,
                    to,
                    mask,
                    trig,
                    103,
                    VISION_MAX_AGE_FRAMES,
                    VISION_TOL_FROM_SQ,
                    VISION_TOL_TO_SQ,
                )
            })
        }.is_none());

        // 5) Pending queue dedup + drain roundtrip
        let hp = compute_segment_hash(from, to, mask, trig);
        unsafe {
            RAY_STATE.with_mut(|st| {
                st.enqueue_pending(from, to, mask, trig, hp);
                st.enqueue_pending(from, to, mask, trig, hp); // duplicate -> ignored
            });
            let mut drained = [PendingRay::EMPTY; 8];
            let n = drain_pending_rays(drained.as_mut_ptr(), 8);
            assert_eq!(n, 1);
            assert_eq!(drained[0].layer_mask, mask);
            assert_eq!(drained[0].query_trigger, trig);
            assert_eq!(drain_pending_rays(drained.as_mut_ptr(), 8), 0);
        }

        reset_caches();
    }
}
