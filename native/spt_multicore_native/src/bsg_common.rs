use core::sync::atomic::{AtomicBool, AtomicI64, AtomicU32, AtomicU64, AtomicUsize, Ordering};

use crate::il2cpp_ptr::{MovementContextPtr, PlayerPtr, is_plausible_user_addr};
use crate::sync_primitives::DoubleBuffer;
use crate::win32::{qpc_freq, qpc_now};

// ==================== Verified Common IL2CPP Field Offsets (EFT 1.3.5.1.48982) ====================
pub const MC_OFF_PLAYER: usize = 0x40;           // EFT.Player _player
pub const MC_OFF_FREEFALL_TIME: usize = 0x88;    // float FreefallTime
pub const MC_OFF_POSE_LEVEL: usize = 0x94;       // float _poseLevel
pub const MC_OFF_IS_PRONE: usize = 0x1E0;        // bool _isInPronePose
pub const MC_OFF_PREV_POS: usize = 0x378;        // Vector3 PreviousPosition
pub const MC_OFF_PREV_GROUND_RES: usize = 0x3F0; // bool _previousGroundResult

pub const PLAYER_OFF_MC: usize = 0x60;             // EFT.MovementContext
pub const PLAYER_OFF_AI_DATA: usize = 0x0AF0;      // IAIData <AIData> (non-null on bots)
pub const PLAYER_OFF_IS_YOUR_PLAYER: usize = 0x0CA1; // bool <IsYourPlayer> (1 on MainPlayer, 0 on AI)

// ==================== Common Value Types ====================
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Vec3 {
    pub x: f32,
    pub y: f32,
    pub z: f32,
}

impl Vec3 {
    pub const ZERO: Self = Self { x: 0.0, y: 0.0, z: 0.0 };

    #[inline(always)]
    pub fn dist_sq(self, other: Self) -> f32 {
        let dx = self.x - other.x;
        let dy = self.y - other.y;
        let dz = self.z - other.z;
        dx * dx + dy * dy + dz * dz
    }
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Ray {
    pub origin: Vec3,
    pub direction: Vec3,
}

/// Exact Unity 6000.5 `UnityEngine.RaycastHit` layout (48 bytes: EntityId m_Collider is 8 bytes at +0x28!).
#[repr(C)]
#[derive(Clone, Copy)]
pub struct RaycastHit {
    pub point: Vec3,      // +0x00 (12B)
    pub normal: Vec3,     // +0x0C (12B)
    pub face_id: u32,     // +0x18 (4B)
    pub distance: f32,    // +0x1C (4B)
    pub uv_x: f32,        // +0x20 (4B)
    pub uv_y: f32,        // +0x24 (4B)
    pub collider_id: u64, // +0x28 (8B Unity 6000.5 EntityId)
}

const _: () = assert!(core::mem::size_of::<RaycastHit>() == 48);

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Bounds {
    pub center: Vec3,
    pub extents: Vec3,
}

const _: () = assert!(core::mem::size_of::<Bounds>() == 24);

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Plane {
    pub normal: Vec3,
    pub distance: f32,
}

const _: () = assert!(core::mem::size_of::<Plane>() == 16);

// ==================== Shared Runtime Context (ZERO static mut!) ====================
pub static MAIN_PLAYER_PTR: AtomicUsize = AtomicUsize::new(0);
pub static MAIN_PLAYER_CC_PTR: AtomicUsize = AtomicUsize::new(0);
pub static IN_RAID: AtomicBool = AtomicBool::new(false);
pub static FRAME_INDEX: AtomicU64 = AtomicU64::new(0);
pub static QPC_TICKS_PER_MS: AtomicI64 = AtomicI64::new(10_000);
pub static QPC_TICKS_PER_US: AtomicI64 = AtomicI64::new(10);

// Non-T0 AI player pointer table synced once per frame from BodyLodController (for zero-bridge WeaponOverlapping!)
pub const MAX_NON_T0_PLAYERS: usize = 128;
static NON_T0_TABLE: DoubleBuffer<usize, MAX_NON_T0_PLAYERS> = DoubleBuffer::new(0);

// Multi-human player exemption table (for Fika-Headless & Fika Coop teammates, up to 16 humans).
// CRITICAL: Human players in EFT also have non-null `Player.AIData` (`IsAI == false`), so single-slot
// `MAIN_PLAYER_PTR` / `MAIN_PLAYER_CC_PTR` alone cannot exempt human #2+ in multiplayer/headless raids.
pub const MAX_HUMAN_PLAYERS: usize = 16;
#[repr(C)]
#[derive(Clone, Copy)]
pub struct HumanEntityInput {
    pub player_ptr: usize,
    pub cc_ptr: usize,
}
impl HumanEntityInput {
    pub const EMPTY: Self = Self { player_ptr: 0, cc_ptr: 0 };
}
static HUMAN_TABLE: DoubleBuffer<HumanEntityInput, MAX_HUMAN_PLAYERS> =
    DoubleBuffer::new(HumanEntityInput::EMPTY);

// v2.1: T2/T3 far/offscreen non-combat AI entity table (Player*, SimpleCC*, Physical*) synced once/frame
#[repr(C)]
#[derive(Clone, Copy)]
pub struct T23EntityInput {
    pub player_ptr: usize,
    pub cc_ptr: usize,
    pub physical_ptr: usize,
}
impl T23EntityInput {
    pub const EMPTY: Self = Self { player_ptr: 0, cc_ptr: 0, physical_ptr: 0 };
}
static T23_TABLE: DoubleBuffer<T23EntityInput, MAX_NON_T0_PLAYERS> =
    DoubleBuffer::new(T23EntityInput::EMPTY);

// v2.5.1: Zero-bridge per-frame VisualPass / PropUpdate skip table (eliminates C# Harmony ReversePInvoke!)
pub const SKIP_FLAG_VISUAL: u8 = 1 << 0;
pub const SKIP_FLAG_PROP: u8 = 1 << 1;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct VisualPropSkipInput {
    pub player_ptr: usize,
    pub skip_flags: u8,
    pub _pad: [u8; 7],
}
impl VisualPropSkipInput {
    pub const EMPTY: Self = Self { player_ptr: 0, skip_flags: 0, _pad: [0; 7] };
}
static VISUAL_PROP_TABLE: DoubleBuffer<VisualPropSkipInput, MAX_NON_T0_PLAYERS> =
    DoubleBuffer::new(VisualPropSkipInput::EMPTY);

// Persistent managed NavMeshPath* provided by C# (for zero-allocation BotPathFinderCorePoints.FindPath)
pub static SHARED_NAVMESH_PATH_PTR: AtomicUsize = AtomicUsize::new(0);

// Runtime-resolved GA base address
pub static GA_BASE: AtomicUsize = AtomicUsize::new(0);

// M3c/M4 configurable params
pub static HOSTILITY_INTERVAL_MS: AtomicU32 = AtomicU32::new(100);
pub static GROUND_CACHE_MAX_AGE_MS: AtomicU32 = AtomicU32::new(80);

pub fn init_timing() {
    let f = qpc_freq();
    QPC_TICKS_PER_MS.store((f / 1000).max(1), Ordering::Relaxed);
    QPC_TICKS_PER_US.store((f / 1_000_000).max(1), Ordering::Relaxed);
}

#[inline(always)]
pub fn qpc_ticks_per_ms() -> i64 {
    QPC_TICKS_PER_MS.load(Ordering::Relaxed)
}

#[inline(always)]
pub fn qpc_ticks_per_us() -> i64 {
    QPC_TICKS_PER_US.load(Ordering::Relaxed)
}

#[inline(always)]
pub fn now_qpc() -> i64 {
    qpc_now()
}

#[inline(always)]
pub fn ptr_slot(p: usize, mask: usize) -> usize {
    ((p >> 4) ^ (p >> 12)) & mask
}

/// Triple-verified SPT/Fika AI player guard.
/// CRITICAL: BSG's `MovementContext._isBot (+0x48)` stays 0 on SPT bots, while human players in EFT
/// ALSO carry a non-null `Player.AIData` (`IsAI == false`). We therefore exempt `MAIN_PLAYER_PTR`,
/// `IsYourPlayer`, AND the synced multi-human table before accepting `Player.AIData != null`.
#[inline(always)]
pub unsafe fn is_ai_player(player: usize) -> bool {
    let Some(p) = PlayerPtr::from_addr(player) else {
        return false;
    };
    if player == MAIN_PLAYER_PTR.load(Ordering::Relaxed) || is_human_player(player) {
        return false;
    }
    unsafe {
        if p.is_your_player() {
            return false;
        }
        is_plausible_user_addr(p.ai_data_addr())
    }
}

pub unsafe fn sync_human_players(entries: *const HumanEntityInput, count: usize) {
    if entries.is_null() || count == 0 {
        HUMAN_TABLE.clear();
        return;
    }
    let clamped = count.min(MAX_HUMAN_PLAYERS);
    let slice = unsafe { core::slice::from_raw_parts(entries, clamped) };
    HUMAN_TABLE.publish(
        slice
            .iter()
            .copied()
            .filter(|e| is_plausible_user_addr(e.player_ptr) || is_plausible_user_addr(e.cc_ptr)),
    );
}

pub fn clear_human_players() {
    HUMAN_TABLE.clear();
}

#[inline(always)]
pub fn is_human_player(player: usize) -> bool {
    if !is_plausible_user_addr(player) {
        return false;
    }
    HUMAN_TABLE.read(|slice| slice.iter().any(|e| e.player_ptr == player))
}

#[inline(always)]
pub fn is_human_cc(cc: usize) -> bool {
    if !is_plausible_user_addr(cc) {
        return false;
    }
    HUMAN_TABLE.read(|slice| slice.iter().any(|e| e.cc_ptr == cc))
}

/// Triple-verified SPT AI MovementContext guard.
#[inline(always)]
pub unsafe fn is_ai_mc(mc: *const u8) -> bool {
    let Some(mc_ptr) = MovementContextPtr::from_addr(mc as usize) else {
        return false;
    };
    unsafe {
        match mc_ptr.player() {
            Some(p) => is_ai_player(p.addr()),
            None => false,
        }
    }
}

pub unsafe fn sync_non_t0_players(ptrs: *const usize, count: usize) {
    if ptrs.is_null() || count == 0 {
        NON_T0_TABLE.clear();
        return;
    }
    let clamped = count.min(MAX_NON_T0_PLAYERS);
    let slice = unsafe { core::slice::from_raw_parts(ptrs, clamped) };
    NON_T0_TABLE.publish(slice.iter().copied().filter(|&p| is_plausible_user_addr(p)));
}

#[inline(always)]
pub fn is_player_non_t0(player: usize) -> bool {
    if !is_plausible_user_addr(player) || is_human_player(player) {
        return false;
    }
    NON_T0_TABLE.read(|slice| slice.iter().any(|&p| p == player))
}

pub fn clear_non_t0_players() {
    NON_T0_TABLE.clear();
}

pub unsafe fn sync_t23_entities(entries: *const T23EntityInput, count: usize) {
    if entries.is_null() || count == 0 {
        T23_TABLE.clear();
        return;
    }
    let clamped = count.min(MAX_NON_T0_PLAYERS);
    let slice = unsafe { core::slice::from_raw_parts(entries, clamped) };
    T23_TABLE.publish(
        slice
            .iter()
            .copied()
            .filter(|e| is_plausible_user_addr(e.player_ptr)),
    );
}

pub fn clear_t23_entities() {
    T23_TABLE.clear();
}

#[inline(always)]
pub fn is_player_t23(player: usize) -> bool {
    if !is_plausible_user_addr(player) || is_human_player(player) {
        return false;
    }
    T23_TABLE.read(|slice| slice.iter().any(|e| e.player_ptr == player))
}

#[inline(always)]
pub fn is_cc_t23(cc: usize) -> bool {
    if !is_plausible_user_addr(cc) || cc == MAIN_PLAYER_CC_PTR.load(Ordering::Relaxed) || is_human_cc(cc) {
        return false;
    }
    T23_TABLE.read(|slice| slice.iter().any(|e| e.cc_ptr == cc))
}

#[inline(always)]
pub fn is_physical_t23(phys: usize) -> bool {
    if !is_plausible_user_addr(phys) {
        return false;
    }
    T23_TABLE.read(|slice| slice.iter().any(|e| e.physical_ptr == phys))
}

pub unsafe fn sync_visual_prop_skips(entries: *const VisualPropSkipInput, count: usize) {
    if entries.is_null() || count == 0 {
        VISUAL_PROP_TABLE.clear();
        return;
    }
    let clamped = count.min(MAX_NON_T0_PLAYERS);
    let slice = unsafe { core::slice::from_raw_parts(entries, clamped) };
    VISUAL_PROP_TABLE.publish(
        slice
            .iter()
            .copied()
            .filter(|e| is_plausible_user_addr(e.player_ptr) && e.skip_flags != 0),
    );
}

pub fn clear_visual_prop_skips() {
    VISUAL_PROP_TABLE.clear();
}

/// 0-frame hit/death wakeup: clears a player's skip flags in-place on Main Thread before LateUpdate runs.
pub fn clear_player_visual_prop_skip(player: usize) {
    if !is_plausible_user_addr(player) {
        return;
    }
    // SAFETY: Called exclusively from Main Thread wakeup path.
    unsafe {
        VISUAL_PROP_TABLE.mutate_active_in_place(|slice| {
            for e in slice.iter_mut() {
                if e.player_ptr == player {
                    e.skip_flags = 0;
                    break;
                }
            }
        });
    }
}

#[inline(always)]
pub fn get_player_visual_prop_skip_flags(player: usize) -> u8 {
    if !is_plausible_user_addr(player) || is_human_player(player) {
        return 0;
    }
    VISUAL_PROP_TABLE.read(|slice| {
        for e in slice {
            if e.player_ptr == player {
                return e.skip_flags;
            }
        }
        0
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_multi_human_exemption_overrides_all_ai_tables() {
        let h1_p: usize = 0x2000_1000;
        let h1_cc: usize = 0x2000_1100;
        let h2_p: usize = 0x2000_2000;
        let h2_cc: usize = 0x2000_2100;
        let bot_p: usize = 0x3000_1000;
        let bot_cc: usize = 0x3000_1100;

        let humans = [
            HumanEntityInput { player_ptr: h1_p, cc_ptr: h1_cc },
            HumanEntityInput { player_ptr: h2_p, cc_ptr: h2_cc },
        ];
        unsafe { sync_human_players(humans.as_ptr(), humans.len()) };

        assert!(is_human_player(h1_p));
        assert!(is_human_player(h2_p));
        assert!(!is_human_player(bot_p));
        assert!(is_human_cc(h1_cc));
        assert!(is_human_cc(h2_cc));
        assert!(!is_human_cc(bot_cc));

        // Even if a human pointer accidentally appeared in non-T0 or T23 tables, exemption wins!
        let non_t0 = [h2_p, bot_p];
        let t23 = [
            T23EntityInput { player_ptr: h2_p, cc_ptr: h2_cc, physical_ptr: 0x2000_2200 },
            T23EntityInput { player_ptr: bot_p, cc_ptr: bot_cc, physical_ptr: 0x3000_1200 },
        ];
        unsafe {
            sync_non_t0_players(non_t0.as_ptr(), non_t0.len());
            sync_t23_entities(t23.as_ptr(), t23.len());
        }

        assert!(!is_player_non_t0(h2_p));
        assert!(is_player_non_t0(bot_p));
        assert!(!is_player_t23(h2_p));
        assert!(is_player_t23(bot_p));
        assert!(!is_cc_t23(h2_cc));
        assert!(is_cc_t23(bot_cc));

        clear_human_players();
        clear_non_t0_players();
        clear_t23_entities();
        assert!(!is_human_player(h1_p));
        assert!(!is_human_cc(h2_cc));
    }
}
