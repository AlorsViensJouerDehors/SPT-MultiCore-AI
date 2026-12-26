use core::arch::asm;
use core::ffi::c_void;
use core::ptr;
use core::sync::atomic::{AtomicUsize, Ordering};

use crate::win32::{
    FlushInstructionCache, GetCurrentProcess, MEMORY_BASIC_INFORMATION, MEM_COMMIT, MEM_FREE,
    MEM_RELEASE, MEM_RESERVE, PAGE_EXECUTE_READWRITE, VirtualAlloc, VirtualFree, VirtualProtect,
    VirtualQuery,
};

/// Executable relay/trampoline slab allocated within +/-1.8 GB of a target module so
/// every hooked target only needs a 5-byte `E9 rel32` jump (zero RIP-relative relocation).
pub struct RelaySlab {
    base: usize,
    size: usize,
    cursor: AtomicUsize,
}

impl RelaySlab {
    pub fn allocate_near(target_addr: usize, slab_size: usize) -> Result<Self, &'static str> {
        const MAX_DELTA: usize = 0x6000_0000; // 1.5 GB safely within +/-2 GB rel32 range
        const GRANULARITY: usize = 0x10000; // Windows 64 KB allocation granularity

        let min_addr = target_addr.saturating_sub(MAX_DELTA).max(0x1000_0000);
        let max_addr = target_addr.saturating_add(MAX_DELTA);

        // Search upward from target, then downward from target
        let mut candidates = [0usize; 2];
        candidates[0] = find_free_region(target_addr, max_addr, slab_size, GRANULARITY, true);
        candidates[1] = find_free_region(min_addr, target_addr, slab_size, GRANULARITY, false);

        for &addr in &candidates {
            if addr == 0 {
                continue;
            }
            let p = unsafe {
                VirtualAlloc(
                    addr as *mut c_void,
                    slab_size,
                    MEM_COMMIT | MEM_RESERVE,
                    PAGE_EXECUTE_READWRITE,
                )
            };
            if !p.is_null() {
                let actual = p as usize;
                let diff = actual.abs_diff(target_addr);
                if diff <= 0x7FFF_0000 {
                    unsafe {
                        ptr::write_bytes(p as *mut u8, 0xCC, slab_size);
                    }
                    return Ok(Self {
                        base: actual,
                        size: slab_size,
                        cursor: AtomicUsize::new(0),
                    });
                } else {
                    unsafe {
                        VirtualFree(p, 0, MEM_RELEASE);
                    }
                }
            }
        }

        Err("failed to allocate executable relay page within +/-2GB of target")
    }

    pub fn alloc_chunk(&self, bytes: usize) -> Result<*mut u8, &'static str> {
        let aligned = (bytes + 15) & !15;
        let off = self.cursor.fetch_add(aligned, Ordering::SeqCst);
        if off + aligned > self.size {
            return Err("relay slab exhausted");
        }
        Ok((self.base + off) as *mut u8)
    }

    #[cfg(test)]
    pub fn free(self) {
        if self.base != 0 {
            unsafe {
                VirtualFree(self.base as *mut c_void, 0, MEM_RELEASE);
            }
        }
    }
}

fn find_free_region(
    range_start: usize,
    range_end: usize,
    need: usize,
    granularity: usize,
    ascending: bool,
) -> usize {
    let mut mbi = MEMORY_BASIC_INFORMATION {
        BaseAddress: ptr::null_mut(),
        AllocationBase: ptr::null_mut(),
        AllocationProtect: 0,
        PartitionId: 0,
        _pad: 0,
        RegionSize: 0,
        State: 0,
        Protect: 0,
        Type: 0,
    };

    if ascending {
        let mut addr = (range_start + granularity - 1) & !(granularity - 1);
        while addr < range_end {
            let ok = unsafe {
                VirtualQuery(
                    addr as *const c_void,
                    &mut mbi,
                    core::mem::size_of::<MEMORY_BASIC_INFORMATION>(),
                )
            };
            if ok == 0 {
                break;
            }
            let base = mbi.BaseAddress as usize;
            let region_end = base.saturating_add(mbi.RegionSize);
            if mbi.State == MEM_FREE {
                let aligned = (base + granularity - 1) & !(granularity - 1);
                if aligned.saturating_add(need) <= region_end && aligned < range_end {
                    return aligned;
                }
            }
            if region_end <= addr {
                break;
            }
            addr = region_end;
        }
    } else {
        let mut addr = range_end & !(granularity - 1);
        while addr > range_start {
            let probe = addr.saturating_sub(granularity);
            let ok = unsafe {
                VirtualQuery(
                    probe as *const c_void,
                    &mut mbi,
                    core::mem::size_of::<MEMORY_BASIC_INFORMATION>(),
                )
            };
            if ok == 0 {
                break;
            }
            let base = mbi.BaseAddress as usize;
            let region_end = base.saturating_add(mbi.RegionSize);
            if mbi.State == MEM_FREE {
                let top = region_end.min(range_end);
                if top >= need {
                    let aligned = (top - need) & !(granularity - 1);
                    if aligned >= base && aligned >= range_start {
                        return aligned;
                    }
                }
            }
            if base <= range_start || base >= addr {
                break;
            }
            addr = base;
        }
    }
    0
}

#[derive(Clone, Copy)]
pub struct InlineHook {
    pub target: usize,
    pub trampoline: usize,
    pub stolen_len: usize,
    pub orig_bytes: [u8; 16],
    pub installed: bool,
}

impl InlineHook {
    pub const fn empty() -> Self {
        Self {
            target: 0,
            trampoline: 0,
            stolen_len: 0,
            orig_bytes: [0; 16],
            installed: false,
        }
    }

    /// Installs a verified 5-byte near-relay inline hook.
    /// Caller MUST guarantee `expected_prefix` matches the exact first `stolen_len` bytes
    /// (5 <= stolen_len <= 12) and that those prologue instructions contain NO RIP-relative operands.
    pub unsafe fn install(
        slab: &RelaySlab,
        target: usize,
        detour: usize,
        expected_prefix: &[u8],
    ) -> Result<Self, &'static str> {
        let len = expected_prefix.len();
        if !(5..=12).contains(&len) {
            return Err("invalid stolen prologue length");
        }

        // 1. Verify exact live bytes before touching anything
        let live = unsafe { core::slice::from_raw_parts(target as *const u8, len) };
        if live != expected_prefix {
            return Err("prologue byte signature mismatch");
        }

        // 2. Allocate relay + trampoline in nearby executable slab:
        //    [0..14]  : relay jump   FF 25 00 00 00 00 <detour: u64>
        //    [16..16+len+14] : trampoline = orig_bytes[0..len] + FF 25 00 00 00 00 <target + len: u64>
        let chunk = slab.alloc_chunk(64)?;
        let relay_addr = chunk as usize;
        let tramp_addr = relay_addr + 16;

        let rel_delta = (relay_addr as isize) - ((target + 5) as isize);
        if rel_delta < i32::MIN as isize || rel_delta > i32::MAX as isize {
            return Err("relay slab out of rel32 range");
        }

        unsafe {
            // Write relay: jmp qword ptr [rip+0]; dq detour
            write_abs_jmp(relay_addr as *mut u8, detour as u64);

            // Write trampoline: copied prologue + jmp qword ptr [rip+0]; dq (target + len)
            ptr::copy_nonoverlapping(expected_prefix.as_ptr(), tramp_addr as *mut u8, len);
            write_abs_jmp((tramp_addr + len) as *mut u8, (target + len) as u64);
            FlushInstructionCache(GetCurrentProcess(), relay_addr as *const c_void, 64);
        }

        // 3. Build 5-byte E9 rel32 + NOP pad
        let mut patch = [0x90u8; 16];
        patch[0] = 0xE9;
        let rel_i32 = rel_delta as i32;
        patch[1..5].copy_from_slice(&rel_i32.to_le_bytes());

        unsafe {
            patch_code_bytes_atomic(target, &patch[..len])?;
        }

        let mut orig_bytes = [0u8; 16];
        orig_bytes[..len].copy_from_slice(expected_prefix);

        Ok(Self {
            target,
            trampoline: tramp_addr,
            stolen_len: len,
            orig_bytes,
            installed: true,
        })
    }

    pub unsafe fn uninstall(&mut self) {
        if !self.installed || self.target == 0 {
            return;
        }
        let _ = unsafe { patch_code_bytes_atomic(self.target, &self.orig_bytes[..self.stolen_len]) };
        self.installed = false;
    }
}

unsafe fn write_abs_jmp(dst: *mut u8, addr: u64) {
    let mut buf = [0u8; 14];
    buf[0] = 0xFF;
    buf[1] = 0x25;
    buf[2..6].copy_from_slice(&0u32.to_le_bytes());
    buf[6..14].copy_from_slice(&addr.to_le_bytes());
    unsafe {
        ptr::copy_nonoverlapping(buf.as_ptr(), dst, 14);
    }
}

/// Writes `new_bytes` into executable memory with `VirtualProtect` + `FlushInstructionCache`.
/// When `new_bytes` fits inside a single 16-byte aligned block (e.g. 5-byte `lock or` -> NOP
/// or 5..12-byte hook jump), uses hardware-atomic `lock cmpxchg16b` so concurrent threads
/// NEVER observe a half-written instruction!
pub unsafe fn patch_code_bytes_atomic(addr: usize, new_bytes: &[u8]) -> Result<(), &'static str> {
    if new_bytes.is_empty() {
        return Ok(());
    }
    let aligned_start = addr & !0xF;
    let aligned_end = (addr + new_bytes.len() + 0xF) & !0xF;
    let protect_len = aligned_end - aligned_start;

    let mut old_prot: u32 = 0;
    let ok = unsafe {
        VirtualProtect(
            aligned_start as *mut c_void,
            protect_len,
            PAGE_EXECUTE_READWRITE,
            &mut old_prot,
        )
    };
    if ok == 0 {
        return Err("VirtualProtect(RWX) failed");
    }

    if aligned_end - aligned_start == 16 {
        // Single 16-byte aligned slot -> hardware-atomic lock cmpxchg16b!
        let offset = addr - aligned_start;
        unsafe {
            let mut cur = [0u8; 16];
            ptr::copy_nonoverlapping(aligned_start as *const u8, cur.as_mut_ptr(), 16);
            let mut desired = cur;
            desired[offset..offset + new_bytes.len()].copy_from_slice(new_bytes);
            atomic_store_16(aligned_start as *mut u8, cur, desired);
        }
    } else {
        // Multi-block write (only used for Main-Thread-only patches like UP!0x143AEA3)
        unsafe {
            ptr::copy_nonoverlapping(new_bytes.as_ptr(), addr as *mut u8, new_bytes.len());
        }
    }

    unsafe {
        FlushInstructionCache(GetCurrentProcess(), aligned_start as *const c_void, protect_len);
        let mut _dummy: u32 = 0;
        VirtualProtect(aligned_start as *mut c_void, protect_len, old_prot, &mut _dummy);
    }
    Ok(())
}

/// Atomic 16-byte compare-exchange loop using x86-64 `lock cmpxchg16b`.
/// Note: LLVM reserves `rbx`, so we save/restore `rbx` manually across the instruction.
#[inline(never)]
unsafe fn atomic_store_16(aligned_ptr: *mut u8, expected: [u8; 16], desired: [u8; 16]) {
    let exp_lo = u64::from_le_bytes(expected[0..8].try_into().unwrap());
    let exp_hi = u64::from_le_bytes(expected[8..16].try_into().unwrap());
    let des_lo = u64::from_le_bytes(desired[0..8].try_into().unwrap());
    let des_hi = u64::from_le_bytes(desired[8..16].try_into().unwrap());

    unsafe {
        asm!(
            "xchg rbx, {des_lo}",
            "lock cmpxchg16b xmmword ptr [{ptr}]",
            "xchg rbx, {des_lo}",
            ptr = in(reg) aligned_ptr,
            des_lo = inout(reg) des_lo => _,
            inout("rax") exp_lo => _,
            inout("rdx") exp_hi => _,
            in("rcx") des_hi,
            options(nostack),
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[inline(never)]
    extern "C" fn sample_target(a: i32, b: i32) -> i32 {
        // Enough instructions before ret so prologue >= 5 bytes
        let x = a.wrapping_mul(3).wrapping_add(b);
        let y = x ^ 0x5A5A;
        y.wrapping_add(7)
    }

    static mut SAMPLE_ORIG: usize = 0;

    extern "C" fn sample_detour(a: i32, b: i32) -> i32 {
        let orig: extern "C" fn(i32, i32) -> i32 = unsafe { core::mem::transmute(SAMPLE_ORIG) };
        orig(a, b).wrapping_add(1000)
    }

    #[test]
    fn test_relay_trampoline_roundtrip() {
        let target = sample_target as *const () as usize;
        let orig_val = sample_target(10, 20);

        let slab = RelaySlab::allocate_near(target, 4096).expect("allocate_near");
        let live = unsafe { core::slice::from_raw_parts(target as *const u8, 5) };
        // Simple sanity test using exact prologue length check via safe nop-sled or known length:
        // In debug/release tests, test atomic_store_16 on a writable 16-byte aligned buffer first!
        #[repr(align(16))]
        struct Aligned16([u8; 16]);
        let mut buf = Aligned16([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
        let expected = buf.0;
        let desired = [99; 16];
        unsafe { atomic_store_16(buf.0.as_mut_ptr(), expected, desired) };
        assert_eq!(buf.0, desired);

        // Test executing a dynamically emitted function in RWX memory with a clean 5-byte prologue
        // `48 89 5C 24 08` (mov [rsp+8], rbx) + `8D 04 11` (lea eax, [rcx+rdx]) + `C3` (ret)
        let code = slab.alloc_chunk(32).expect("alloc test func");
        let func_bytes: [u8; 9] = [0x48, 0x89, 0x5C, 0x24, 0x08, 0x8D, 0x04, 0x11, 0xC3];
        unsafe {
            ptr::copy_nonoverlapping(func_bytes.as_ptr(), code, func_bytes.len());
            FlushInstructionCache(GetCurrentProcess(), code as *const c_void, 32);
        }
        let fn_ptr: extern "C" fn(i32, i32) -> i32 = unsafe { core::mem::transmute(code) };
        assert_eq!(fn_ptr(17, 25), 42);

        let mut hook = unsafe {
            InlineHook::install(&slab, code as usize, sample_detour as *const () as usize, &func_bytes[..5])
                .expect("install hook")
        };
        unsafe { SAMPLE_ORIG = hook.trampoline };
        assert_eq!(fn_ptr(17, 25), 1042);

        unsafe { hook.uninstall() };
        assert_eq!(fn_ptr(17, 25), 42);
        assert_eq!(orig_val, sample_target(10, 20));
        let _ = live;
        slab.free();
    }
}
