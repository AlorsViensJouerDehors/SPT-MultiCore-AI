use core::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::Mutex;

use crate::bsg_common::{
    IN_RAID, MAIN_PLAYER_PTR, SKIP_FLAG_PROP, SKIP_FLAG_VISUAL, get_player_visual_prop_skip_flags,
};
use crate::hook::{HookGroup, HookTransaction, RelaySlab};
use crate::il2cpp_ptr::PlayerPtr;

// ==================== Verified GameAssembly.dll BodyLOD Visual/Prop RVAs (ALL ICF=1!) ====================
// Dumped & instruction-boundary verified directly from EFT 1.3.5.1.48982 GameAssembly.dll:
//   GA!0x25B6BF0 EFT.Player.VisualPass():
//     40 55                   push rbp
//     57                      push rdi
//     48 8D AC 24 78 FF FF FF lea  rbp, [rsp - 0x88]   (11B, non-RIP-relative)
//   GA!0x25B9490 EFT.Player.PropUpdate():
//     40 55                   push rbp
//     53                      push rbx
//     48 8D 6C 24 B1          lea  rbp, [rsp - 0x4F]   (8B, non-RIP-relative)
const RVA_PLAYER_VISUAL_PASS: usize = 0x25B6BF0;
const RVA_PLAYER_PROP_UPDATE: usize = 0x25B9490;

const SIG_PLAYER_VISUAL_PASS: [u8; 11] = [
    0x40, 0x55, 0x57, 0x48, 0x8D, 0xAC, 0x24, 0x78, 0xFF, 0xFF, 0xFF,
];
const SIG_PLAYER_PROP_UPDATE: [u8; 8] = [
    0x40, 0x55, 0x53, 0x48, 0x8D, 0x6C, 0x24, 0xB1,
];

// ==================== Feature Gate & Telemetry (ZERO static mut!) ====================
pub static ENABLE_V25_NATIVE_VISUAL_PROP: AtomicBool = AtomicBool::new(false);
pub static STAT_V25_VISUAL_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_V25_PROP_SKIPPED: AtomicU64 = AtomicU64::new(0);

// Lock-free hot-path trampolines + RAII lifecycle guard
static TRAMP_VISUAL_PASS: AtomicUsize = AtomicUsize::new(0);
static TRAMP_PROP_UPDATE: AtomicUsize = AtomicUsize::new(0);
static HOOKS: Mutex<Option<HookGroup>> = Mutex::new(None);

type VoidPlayerFn = unsafe extern "C" fn(*mut u8, *const u8);

pub unsafe fn install_all(ga_base: usize, slab: &RelaySlab) -> u64 {
    // Transactional compound install: if either hook fails, HookTransaction rolls back cleanly.
    let result = (|| {
        let mut tx = HookTransaction::new();
        let tramp_visual = unsafe {
            tx.install_inline(
                slab,
                ga_base + RVA_PLAYER_VISUAL_PASS,
                detour_player_visual_pass as *const () as usize,
                &SIG_PLAYER_VISUAL_PASS,
            )?
        };
        TRAMP_VISUAL_PASS.store(tramp_visual, Ordering::Release);

        let tramp_prop = unsafe {
            tx.install_inline(
                slab,
                ga_base + RVA_PLAYER_PROP_UPDATE,
                detour_player_prop_update as *const () as usize,
                &SIG_PLAYER_PROP_UPDATE,
            )?
        };
        TRAMP_PROP_UPDATE.store(tramp_prop, Ordering::Release);

        Ok::<HookGroup, crate::hook::HookError>(tx.commit())
    })();

    match result {
        Ok(group) => {
            if let Ok(mut guard) = HOOKS.lock() {
                *guard = Some(group);
            }
            1u64 << 37
        }
        Err(_) => {
            TRAMP_VISUAL_PASS.store(0, Ordering::Release);
            TRAMP_PROP_UPDATE.store(0, Ordering::Release);
            0
        }
    }
}

pub unsafe fn uninstall_all() {
    ENABLE_V25_NATIVE_VISUAL_PROP.store(false, Ordering::SeqCst);
    if let Ok(mut guard) = HOOKS.lock() {
        // Dropping HookGroup uninstalls both hooks in LIFO order automatically.
        let _ = guard.take();
    }
}

unsafe extern "C" fn detour_player_visual_pass(player: *mut u8, method: *const u8) {
    if ENABLE_V25_NATIVE_VISUAL_PROP.load(Ordering::Relaxed) && IN_RAID.load(Ordering::Relaxed) {
        if let Some(p) = PlayerPtr::from_raw(player) {
            let addr = p.addr();
            if addr != MAIN_PLAYER_PTR.load(Ordering::Relaxed)
                && (get_player_visual_prop_skip_flags(addr) & SKIP_FLAG_VISUAL) != 0
            {
                STAT_V25_VISUAL_SKIPPED.fetch_add(1, Ordering::Relaxed);
                return;
            }
        }
    }
    let orig: VoidPlayerFn =
        unsafe { core::mem::transmute(TRAMP_VISUAL_PASS.load(Ordering::Acquire)) };
    unsafe { orig(player, method) };
}

unsafe extern "C" fn detour_player_prop_update(player: *mut u8, method: *const u8) {
    if ENABLE_V25_NATIVE_VISUAL_PROP.load(Ordering::Relaxed) && IN_RAID.load(Ordering::Relaxed) {
        if let Some(p) = PlayerPtr::from_raw(player) {
            let addr = p.addr();
            if addr != MAIN_PLAYER_PTR.load(Ordering::Relaxed)
                && (get_player_visual_prop_skip_flags(addr) & SKIP_FLAG_PROP) != 0
            {
                STAT_V25_PROP_SKIPPED.fetch_add(1, Ordering::Relaxed);
                return;
            }
        }
    }
    let orig: VoidPlayerFn =
        unsafe { core::mem::transmute(TRAMP_PROP_UPDATE.load(Ordering::Acquire)) };
    unsafe { orig(player, method) };
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::bsg_common::{
        VisualPropSkipInput, clear_player_visual_prop_skip, clear_visual_prop_skips,
        sync_visual_prop_skips,
    };

    #[test]
    fn test_visual_prop_skip_table_and_instant_wakeup() {
        let p_t2: usize = 0x1000_2000;
        let p_t3: usize = 0x1000_3000;
        let p_t0: usize = 0x1000_0000;

        let entries = [
            VisualPropSkipInput {
                player_ptr: p_t2,
                skip_flags: SKIP_FLAG_VISUAL,
                _pad: [0; 7],
            },
            VisualPropSkipInput {
                player_ptr: p_t3,
                skip_flags: SKIP_FLAG_VISUAL | SKIP_FLAG_PROP,
                _pad: [0; 7],
            },
        ];

        unsafe { sync_visual_prop_skips(entries.as_ptr(), entries.len()) };

        assert_eq!(get_player_visual_prop_skip_flags(p_t2), SKIP_FLAG_VISUAL);
        assert_eq!(get_player_visual_prop_skip_flags(p_t3), SKIP_FLAG_VISUAL | SKIP_FLAG_PROP);
        assert_eq!(get_player_visual_prop_skip_flags(p_t0), 0);

        // 0-frame hit/death wakeup clears p_t3 immediately without waiting for next frame's table sync!
        clear_player_visual_prop_skip(p_t3);
        assert_eq!(get_player_visual_prop_skip_flags(p_t3), 0);
        assert_eq!(get_player_visual_prop_skip_flags(p_t2), SKIP_FLAG_VISUAL);

        clear_visual_prop_skips();
        assert_eq!(get_player_visual_prop_skip_flags(p_t2), 0);
    }
}
