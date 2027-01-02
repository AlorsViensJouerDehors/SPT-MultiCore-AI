use core::arch::asm;
use core::ffi::c_void;
use core::fmt;
use core::ptr;
use core::sync::atomic::{AtomicUsize, Ordering};

use crate::win32::{
    FlushInstructionCache, GetCurrentProcess, MEMORY_BASIC_INFORMATION, MEM_COMMIT, MEM_FREE,
    MEM_RELEASE, MEM_RESERVE, PAGE_EXECUTE_READWRITE, VirtualAlloc, VirtualFree, VirtualProtect,
    VirtualQuery,
};

// ==================== Typed Hook Error ====================

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum HookError {
    NearAllocFailed,
    InvalidModuleBase,
    MissingMzHeader,
    InvalidPeHeaderOffset,
    MissingPeSignature,
    NoPeCaveFound,
    PeCaveProtectFailed,
    SplitTrampAllocFailed,
    RelaySlabExhausted,
    TrampSlabExhausted,
    InvalidStolenLength,
    SignatureMismatch,
    Rel32OutOfRange,
    InvalidMidStubParams,
    InvalidAtomicPatchLength,
    VirtualProtectFailed,
}

impl fmt::Display for HookError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let msg = match self {
            Self::NearAllocFailed => "failed to allocate executable relay page within +/-1.8GB of target",
            Self::InvalidModuleBase => "invalid module base for PE cave",
            Self::MissingMzHeader => "missing MZ header",
            Self::InvalidPeHeaderOffset => "invalid PE header offset",
            Self::MissingPeSignature => "missing PE signature",
            Self::NoPeCaveFound => "no verified executable PE slack cave found",
            Self::PeCaveProtectFailed => "VirtualProtect failed on PE slack cave",
            Self::SplitTrampAllocFailed => "VirtualAlloc failed for split trampoline slab",
            Self::RelaySlabExhausted => "relay slab exhausted",
            Self::TrampSlabExhausted => "trampoline slab exhausted",
            Self::InvalidStolenLength => "invalid stolen prologue length",
            Self::SignatureMismatch => "byte signature mismatch",
            Self::Rel32OutOfRange => "relay slab out of rel32 range",
            Self::InvalidMidStubParams => "invalid mid-stub parameters",
            Self::InvalidAtomicPatchLength => "invalid atomic patch length",
            Self::VirtualProtectFailed => "VirtualProtect(RWX) failed",
        };
        f.write_str(msg)
    }
}

impl std::error::Error for HookError {}

// ==================== Executable Relay / Trampoline Slab ====================

/// Executable relay/trampoline slab for hooking a target module via 5-byte `E9 rel32` jumps.
///
/// Normally both near relays and trampolines live in a single RWX page within +/-1.81 GB of the
/// target module. When `.NET 10` / `IL2CPP` virtual reservations completely surround a relocated
/// module (e.g. `GameAssembly.dll` at `0x255_xxxx_xxxx`), `allocate_near_or_pe_cave` transparently
/// falls back to split mode:
/// - `relay_*`: verified all-zero/0xCC page-alignment slack at the end of the module's own
///   executable section (only 16 bytes per hook, guaranteed <90 MB from every RVA!), and
/// - `tramp_*`: normal 64-bit `VirtualAlloc(NULL, slab_size)` holding all trampolines & mid-stubs.
pub struct RelaySlab {
    relay_base: usize,
    relay_size: usize,
    relay_cursor: AtomicUsize,
    #[allow(dead_code)]
    relay_owned: bool,
    tramp_base: usize,
    tramp_size: usize,
    tramp_cursor: AtomicUsize,
    #[allow(dead_code)]
    tramp_owned: bool,
}

impl RelaySlab {
    pub fn base(&self) -> usize {
        self.relay_base
    }

    pub fn allocate_near_or_pe_cave(
        module_base: usize,
        target_addr: usize,
        slab_size: usize,
    ) -> Result<Self, HookError> {
        if let Ok(near) = Self::allocate_near(target_addr, slab_size) {
            return Ok(near);
        }
        unsafe { Self::allocate_split_pe_cave(module_base, slab_size) }
    }

    pub fn allocate_near(target_addr: usize, slab_size: usize) -> Result<Self, HookError> {
        // Keep every point in a <=180 MB module safely within +/-2 GB (0x7FFF_FFFF) signed rel32 range.
        const MAX_DELTA: usize = 0x7400_0000; // ~1.81 GB from anchor
        const MAX_VERIFY_DELTA: usize = 0x7600_0000;
        const GRANULARITY: usize = 0x10000; // Windows 64 KB allocation granularity

        let min_addr = target_addr.saturating_sub(MAX_DELTA).max(0x1000_0000);
        let max_addr = target_addr.saturating_add(MAX_DELTA);

        // Scan ALL MEM_FREE regions ascending then descending, attempting VirtualAlloc directly
        // inside the loop so a single TOCTOU race with IL2CPP/GC/Unity threads never aborts init.
        if let Some(base) = try_alloc_in_range(
            target_addr,
            max_addr,
            target_addr,
            slab_size,
            GRANULARITY,
            MAX_VERIFY_DELTA,
            true,
        ) {
            return Ok(Self {
                relay_base: base,
                relay_size: slab_size,
                relay_cursor: AtomicUsize::new(0),
                relay_owned: true,
                tramp_base: base,
                tramp_size: slab_size,
                tramp_cursor: AtomicUsize::new(0),
                tramp_owned: false, // shared with relay_base
            });
        }
        if let Some(base) = try_alloc_in_range(
            min_addr,
            target_addr,
            target_addr,
            slab_size,
            GRANULARITY,
            MAX_VERIFY_DELTA,
            false,
        ) {
            return Ok(Self {
                relay_base: base,
                relay_size: slab_size,
                relay_cursor: AtomicUsize::new(0),
                relay_owned: true,
                tramp_base: base,
                tramp_size: slab_size,
                tramp_cursor: AtomicUsize::new(0),
                tramp_owned: false,
            });
        }

        Err(HookError::NearAllocFailed)
    }

    /// Fallback allocator when +/-1.8 GB around `module_base` has no `MEM_FREE` holes:
    /// locates >=1024B of verified zero/0xCC page-alignment slack at the end of an executable PE
    /// section inside `module_base` for 16B `FF 25` relays, and allocates `tramp_size` anywhere in 64-bit RAM.
    unsafe fn allocate_split_pe_cave(module_base: usize, tramp_size: usize) -> Result<Self, HookError> {
        const IMAGE_SCN_MEM_EXECUTE: u32 = 0x2000_0000;
        const MIN_CAVE_BYTES: usize = 1024; // holds >= 64 x 16B relays

        if module_base < 0x10000 {
            return Err(HookError::InvalidModuleBase);
        }

        let (cave_addr, cave_len) = unsafe {
            let dos_sig = *(module_base as *const u16);
            if dos_sig != 0x5A4D {
                return Err(HookError::MissingMzHeader);
            }
            let pe_off = *((module_base + 0x3C) as *const u32) as usize;
            if pe_off == 0 || pe_off > 0x4000 {
                return Err(HookError::InvalidPeHeaderOffset);
            }
            let pe_sig = *((module_base + pe_off) as *const u32);
            if pe_sig != 0x0000_4550 {
                return Err(HookError::MissingPeSignature);
            }
            let num_sections = *((module_base + pe_off + 6) as *const u16) as usize;
            let opt_hdr_size = *((module_base + pe_off + 20) as *const u16) as usize;
            let sec_table = module_base + pe_off + 24 + opt_hdr_size;

            let mut best: Option<(usize, usize)> = None;
            for i in 0..num_sections.min(64) {
                let sh = sec_table + i * 40;
                let vsize = *((sh + 8) as *const u32) as usize;
                let vaddr = *((sh + 12) as *const u32) as usize;
                let chars = *((sh + 36) as *const u32);
                if (chars & IMAGE_SCN_MEM_EXECUTE) == 0 || vsize == 0 {
                    continue;
                }
                let raw_end = vaddr.saturating_add(vsize);
                let aligned_start = (raw_end + 15) & !15;
                let page_end = (raw_end + 0xFFF) & !0xFFF;
                if page_end <= aligned_start {
                    continue;
                }
                let slack = page_end - aligned_start;
                if slack < MIN_CAVE_BYTES {
                    continue;
                }
                let start_ptr = module_base + aligned_start;
                let bytes = core::slice::from_raw_parts(start_ptr as *const u8, slack);
                if bytes.iter().all(|&b| b == 0x00 || b == 0xCC) {
                    if best.map_or(true, |(_, blen)| slack > blen) {
                        best = Some((start_ptr, slack));
                    }
                }
            }
            best.ok_or(HookError::NoPeCaveFound)?
        };

        let mut old_prot: u32 = 0;
        let prot_ok = unsafe {
            VirtualProtect(
                cave_addr as *mut c_void,
                cave_len,
                PAGE_EXECUTE_READWRITE,
                &mut old_prot,
            )
        };
        if prot_ok == 0 {
            return Err(HookError::PeCaveProtectFailed);
        }
        unsafe {
            ptr::write_bytes(cave_addr as *mut u8, 0xCC, cave_len);
        }

        let tramp_ptr = unsafe {
            VirtualAlloc(
                ptr::null_mut(),
                tramp_size,
                MEM_COMMIT | MEM_RESERVE,
                PAGE_EXECUTE_READWRITE,
            )
        };
        if tramp_ptr.is_null() {
            return Err(HookError::SplitTrampAllocFailed);
        }
        unsafe {
            ptr::write_bytes(tramp_ptr as *mut u8, 0xCC, tramp_size);
        }

        Ok(Self {
            relay_base: cave_addr,
            relay_size: cave_len,
            relay_cursor: AtomicUsize::new(0),
            relay_owned: false,
            tramp_base: tramp_ptr as usize,
            tramp_size,
            tramp_cursor: AtomicUsize::new(0),
            tramp_owned: true,
        })
    }

    #[inline]
    pub fn is_split(&self) -> bool {
        self.relay_base != self.tramp_base
    }

    /// Allocates from the near relay slab (guaranteed within +/-2 GB of target module).
    pub fn alloc_chunk(&self, bytes: usize) -> Result<*mut u8, HookError> {
        let aligned = (bytes + 15) & !15;
        let off = self.relay_cursor.fetch_add(aligned, Ordering::SeqCst);
        if off + aligned > self.relay_size {
            return Err(HookError::RelaySlabExhausted);
        }
        Ok((self.relay_base + off) as *mut u8)
    }

    /// Allocates from the trampoline/mid-stub slab (shared with relay when near, or 64-bit heap when split).
    pub fn alloc_tramp(&self, bytes: usize) -> Result<*mut u8, HookError> {
        if !self.is_split() {
            return self.alloc_chunk(bytes);
        }
        let aligned = (bytes + 15) & !15;
        let off = self.tramp_cursor.fetch_add(aligned, Ordering::SeqCst);
        if off + aligned > self.tramp_size {
            return Err(HookError::TrampSlabExhausted);
        }
        Ok((self.tramp_base + off) as *mut u8)
    }

    #[cfg(test)]
    pub fn free(self) {
        if self.relay_owned && self.relay_base != 0 {
            unsafe {
                VirtualFree(self.relay_base as *mut c_void, 0, MEM_RELEASE);
            }
        }
        if self.tramp_owned && self.tramp_base != 0 {
            unsafe {
                VirtualFree(self.tramp_base as *mut c_void, 0, MEM_RELEASE);
            }
        }
    }
}

fn try_alloc_at(addr: usize, anchor: usize, slab_size: usize, max_delta: usize) -> Option<usize> {
    let p = unsafe {
        VirtualAlloc(
            addr as *mut c_void,
            slab_size,
            MEM_COMMIT | MEM_RESERVE,
            PAGE_EXECUTE_READWRITE,
        )
    };
    if p.is_null() {
        return None;
    }
    let actual = p as usize;
    if actual.abs_diff(anchor) <= max_delta {
        unsafe {
            ptr::write_bytes(p as *mut u8, 0xCC, slab_size);
        }
        Some(actual)
    } else {
        unsafe {
            VirtualFree(p, 0, MEM_RELEASE);
        }
        None
    }
}

fn try_alloc_in_range(
    range_start: usize,
    range_end: usize,
    anchor: usize,
    need: usize,
    granularity: usize,
    max_delta: usize,
    ascending: bool,
) -> Option<usize> {
    if range_end <= range_start.saturating_add(need) {
        return None;
    }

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
                let mut cand = base.max(range_start);
                cand = (cand + granularity - 1) & !(granularity - 1);
                let limit = region_end.min(range_end);
                // Try up to 4 slots within this free region in case of concurrent thread race
                let mut tries = 0;
                while cand.saturating_add(need) <= limit && tries < 4 {
                    if let Some(actual) = try_alloc_at(cand, anchor, need, max_delta) {
                        return Some(actual);
                    }
                    cand = cand.saturating_add(granularity);
                    tries += 1;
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
                let floor = base.max(range_start);
                if top >= floor.saturating_add(need) {
                    let mut cand = (top - need) & !(granularity - 1);
                    let mut tries = 0;
                    while cand >= floor && cand.saturating_add(need) <= top && tries < 4 {
                        if let Some(actual) = try_alloc_at(cand, anchor, need, max_delta) {
                            return Some(actual);
                        }
                        if cand < granularity {
                            break;
                        }
                        cand -= granularity;
                        tries += 1;
                    }
                }
            }
            if base <= range_start || base >= addr {
                break;
            }
            addr = base;
        }
    }
    None
}

// ==================== Low-Level Hook Primitives ====================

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
    ) -> Result<Self, HookError> {
        let len = expected_prefix.len();
        if !(5..=12).contains(&len) {
            return Err(HookError::InvalidStolenLength);
        }

        let live = unsafe { core::slice::from_raw_parts(target as *const u8, len) };
        if live != expected_prefix {
            return Err(HookError::SignatureMismatch);
        }

        let relay_ptr = slab.alloc_chunk(16)?;
        let tramp_ptr = slab.alloc_tramp(48)?;
        let relay_addr = relay_ptr as usize;
        let tramp_addr = tramp_ptr as usize;

        let rel_delta = (relay_addr as isize) - ((target + 5) as isize);
        if rel_delta < i32::MIN as isize || rel_delta > i32::MAX as isize {
            return Err(HookError::Rel32OutOfRange);
        }

        unsafe {
            write_abs_jmp(relay_ptr, detour as u64);
            ptr::copy_nonoverlapping(expected_prefix.as_ptr(), tramp_ptr, len);
            write_abs_jmp(tramp_ptr.add(len), (target + len) as u64);
            FlushInstructionCache(GetCurrentProcess(), relay_ptr as *const c_void, 16);
            FlushInstructionCache(GetCurrentProcess(), tramp_ptr as *const c_void, 48);
        }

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

    /// Installs a verified 5-byte near-relay inline hook WITHOUT emitting a prologue trampoline
    /// (for tiny leaf functions where the detour fully replaces the body and calls another target directly).
    pub unsafe fn install_replace(
        slab: &RelaySlab,
        target: usize,
        detour: usize,
        expected_prefix: &[u8],
    ) -> Result<Self, HookError> {
        let len = expected_prefix.len();
        if !(5..=14).contains(&len) {
            return Err(HookError::InvalidStolenLength);
        }

        let live = unsafe { core::slice::from_raw_parts(target as *const u8, len) };
        if live != expected_prefix {
            return Err(HookError::SignatureMismatch);
        }

        let chunk = slab.alloc_chunk(16)?;
        let relay_addr = chunk as usize;
        let rel_delta = (relay_addr as isize) - ((target + 5) as isize);
        if rel_delta < i32::MIN as isize || rel_delta > i32::MAX as isize {
            return Err(HookError::Rel32OutOfRange);
        }

        unsafe {
            write_abs_jmp(relay_addr as *mut u8, detour as u64);
            FlushInstructionCache(GetCurrentProcess(), relay_addr as *const c_void, 16);
        }

        let mut patch = [0x90u8; 16];
        patch[0] = 0xE9;
        patch[1..5].copy_from_slice(&(rel_delta as i32).to_le_bytes());

        unsafe {
            patch_code_bytes_atomic(target, &patch[..len])?;
        }

        let mut orig_bytes = [0u8; 16];
        orig_bytes[..len].copy_from_slice(expected_prefix);

        Ok(Self {
            target,
            trampoline: 0,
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

/// Reversible mid-function detour backed by a custom machine-code stub inside `RelaySlab`.
/// Verifies `expected_bytes` before installing a 5-byte `E9 rel32` + NOPs and restores exact
/// original bytes on `uninstall()`.
#[derive(Clone, Copy)]
pub struct MidStubHook {
    pub target: usize,
    #[allow(dead_code)]
    pub stub_addr: usize,
    pub stolen_len: usize,
    pub orig_bytes: [u8; 16],
    pub installed: bool,
}

impl MidStubHook {
    pub const fn empty() -> Self {
        Self {
            target: 0,
            stub_addr: 0,
            stolen_len: 0,
            orig_bytes: [0; 16],
            installed: false,
        }
    }

    pub unsafe fn install(
        slab: &RelaySlab,
        target: usize,
        expected_bytes: &[u8],
        stub_code: &[u8],
    ) -> Result<Self, HookError> {
        let len = expected_bytes.len();
        if !(5..=14).contains(&len) || stub_code.is_empty() || stub_code.len() > 256 {
            return Err(HookError::InvalidMidStubParams);
        }

        let live = unsafe { core::slice::from_raw_parts(target as *const u8, len) };
        if live != expected_bytes {
            return Err(HookError::SignatureMismatch);
        }

        let chunk_sz = (stub_code.len() + 15) & !15;
        let stub_ptr = slab.alloc_tramp(chunk_sz)?;
        let stub_addr = stub_ptr as usize;

        unsafe {
            ptr::copy_nonoverlapping(stub_code.as_ptr(), stub_ptr, stub_code.len());
            FlushInstructionCache(GetCurrentProcess(), stub_ptr as *const c_void, chunk_sz);
        }

        // If stub_ptr is already within +/-2 GB, jump directly to it; otherwise bounce through
        // a transparent 14B `FF 25` near relay (preserves all registers & RFLAGS).
        let direct_delta = (stub_addr as isize) - ((target + 5) as isize);
        let rel_delta = if !slab.is_split()
            && direct_delta >= i32::MIN as isize
            && direct_delta <= i32::MAX as isize
        {
            direct_delta
        } else {
            let relay_ptr = slab.alloc_chunk(16)?;
            let relay_addr = relay_ptr as usize;
            let rdelta = (relay_addr as isize) - ((target + 5) as isize);
            if rdelta < i32::MIN as isize || rdelta > i32::MAX as isize {
                return Err(HookError::Rel32OutOfRange);
            }
            unsafe {
                write_abs_jmp(relay_ptr, stub_addr as u64);
                FlushInstructionCache(GetCurrentProcess(), relay_ptr as *const c_void, 16);
            }
            rdelta
        };

        let mut patch = [0x90u8; 16];
        patch[0] = 0xE9;
        patch[1..5].copy_from_slice(&(rel_delta as i32).to_le_bytes());

        unsafe {
            patch_code_bytes_atomic(target, &patch[..len])?;
        }

        let mut orig_bytes = [0u8; 16];
        orig_bytes[..len].copy_from_slice(expected_bytes);

        Ok(Self {
            target,
            stub_addr,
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

/// Reversible verified code-byte patch (e.g. 5B NOP or 5B short/near skip) with runtime hot-toggle.
#[derive(Clone, Copy)]
pub struct AtomicCodePatch {
    pub target: usize,
    pub len: usize,
    pub orig_bytes: [u8; 16],
    pub patched_bytes: [u8; 16],
    pub verified: bool,
    pub active: bool,
}

impl AtomicCodePatch {
    pub const fn empty() -> Self {
        Self {
            target: 0,
            len: 0,
            orig_bytes: [0; 16],
            patched_bytes: [0; 16],
            verified: false,
            active: false,
        }
    }

    pub unsafe fn verify(
        target: usize,
        expected: &[u8],
        replacement: &[u8],
    ) -> Result<Self, HookError> {
        let len = expected.len();
        if len == 0 || len > 16 || replacement.len() != len {
            return Err(HookError::InvalidAtomicPatchLength);
        }
        let live = unsafe { core::slice::from_raw_parts(target as *const u8, len) };
        if live != expected {
            return Err(HookError::SignatureMismatch);
        }
        let mut orig = [0u8; 16];
        let mut repl = [0u8; 16];
        orig[..len].copy_from_slice(expected);
        repl[..len].copy_from_slice(replacement);
        Ok(Self {
            target,
            len,
            orig_bytes: orig,
            patched_bytes: repl,
            verified: true,
            active: false,
        })
    }

    pub unsafe fn set_active(&mut self, enable: bool) -> bool {
        if !self.verified || self.target == 0 {
            return false;
        }
        if enable == self.active {
            return true;
        }
        let expect = if enable {
            &self.orig_bytes[..self.len]
        } else {
            &self.patched_bytes[..self.len]
        };
        let desired = if enable {
            &self.patched_bytes[..self.len]
        } else {
            &self.orig_bytes[..self.len]
        };
        let live = unsafe { core::slice::from_raw_parts(self.target as *const u8, self.len) };
        if live != expect {
            return false;
        }
        if unsafe { patch_code_bytes_atomic(self.target, desired) }.is_err() {
            return false;
        }
        self.active = enable;
        true
    }
}

// ==================== RAII Hook Guards & Transactional Installer ====================

/// Owned RAII guard for any live code patch. Dropping an `ActiveHook` atomically restores
/// the exact original machine-code bytes so partial installations can never leak.
pub enum ActiveHook {
    Inline(InlineHook),
    MidStub(MidStubHook),
    AtomicPatch(AtomicCodePatch),
}

impl Drop for ActiveHook {
    fn drop(&mut self) {
        match self {
            Self::Inline(h) => unsafe { h.uninstall() },
            Self::MidStub(h) => unsafe { h.uninstall() },
            Self::AtomicPatch(p) => {
                let _ = unsafe { p.set_active(false) };
            }
        }
    }
}

/// Owned set of committed hooks. Dropping a `HookGroup` uninstalls every hook in reverse (LIFO)
/// order, restoring all patched sites cleanly.
pub struct HookGroup {
    hooks: Vec<ActiveHook>,
}

impl HookGroup {
    pub fn len(&self) -> usize {
        self.hooks.len()
    }

    pub fn is_empty(&self) -> bool {
        self.hooks.is_empty()
    }
}

impl Drop for HookGroup {
    fn drop(&mut self) {
        while let Some(hook) = self.hooks.pop() {
            drop(hook);
        }
    }
}

/// Transactional builder for compound hook installations.
///
/// If any step returns `Err(HookError)` and the caller propagates via `?`, `HookTransaction`
/// is dropped automatically and rolls back all previously installed hooks in LIFO order.
pub struct HookTransaction {
    hooks: Vec<ActiveHook>,
}

impl HookTransaction {
    pub fn new() -> Self {
        Self { hooks: Vec::new() }
    }

    /// Installs an `InlineHook`, records it in the transaction, and returns its trampoline address.
    pub unsafe fn install_inline(
        &mut self,
        slab: &RelaySlab,
        target: usize,
        detour: usize,
        expected_prefix: &[u8],
    ) -> Result<usize, HookError> {
        let h = unsafe { InlineHook::install(slab, target, detour, expected_prefix)? };
        let tramp = h.trampoline;
        self.hooks.push(ActiveHook::Inline(h));
        Ok(tramp)
    }

    /// Installs a trampoline-free replacement `InlineHook` and records it in the transaction.
    pub unsafe fn install_replace(
        &mut self,
        slab: &RelaySlab,
        target: usize,
        detour: usize,
        expected_prefix: &[u8],
    ) -> Result<(), HookError> {
        let h = unsafe { InlineHook::install_replace(slab, target, detour, expected_prefix)? };
        self.hooks.push(ActiveHook::Inline(h));
        Ok(())
    }

    /// Installs a `MidStubHook` and records it in the transaction.
    pub unsafe fn install_mid_stub(
        &mut self,
        slab: &RelaySlab,
        target: usize,
        expected_bytes: &[u8],
        stub_code: &[u8],
    ) -> Result<(), HookError> {
        let h = unsafe { MidStubHook::install(slab, target, expected_bytes, stub_code)? };
        self.hooks.push(ActiveHook::MidStub(h));
        Ok(())
    }

    /// Transfers ownership of all installed hooks into a committed `HookGroup` (preventing rollback).
    pub fn commit(mut self) -> HookGroup {
        HookGroup {
            hooks: core::mem::take(&mut self.hooks),
        }
    }
}

impl Drop for HookTransaction {
    fn drop(&mut self) {
        while let Some(hook) = self.hooks.pop() {
            drop(hook);
        }
    }
}

// ==================== Machine-Code Stub Builder & Atomic Patcher ====================

/// Tiny stack-allocated x86-64 machine-code builder for zero-allocation mid-function stubs.
pub struct StubBuilder {
    buf: [u8; 256],
    len: usize,
}

impl StubBuilder {
    pub const fn new() -> Self {
        Self { buf: [0; 256], len: 0 }
    }

    pub fn push(&mut self, bytes: &[u8]) {
        let n = bytes.len();
        debug_assert!(self.len + n <= self.buf.len());
        self.buf[self.len..self.len + n].copy_from_slice(bytes);
        self.len += n;
    }

    pub fn pos(&self) -> usize {
        self.len
    }

    pub fn patch_rel8(&mut self, disp_offset: usize, target_pos: usize) {
        let next_ip = disp_offset + 1;
        let delta = (target_pos as isize) - (next_ip as isize);
        debug_assert!(delta >= i8::MIN as isize && delta <= i8::MAX as isize);
        self.buf[disp_offset] = delta as i8 as u8;
    }

    /// Emits `mov rax, imm64` (`48 B8 <imm64>`).
    pub fn emit_mov_rax_u64(&mut self, val: u64) {
        self.push(&[0x48, 0xB8]);
        self.push(&val.to_le_bytes());
    }

    /// Emits `jmp qword ptr [rip+0]; dq target` (14 bytes, zero register clobber).
    pub fn emit_abs_jmp(&mut self, target: u64) {
        self.push(&[0xFF, 0x25, 0x00, 0x00, 0x00, 0x00]);
        self.push(&target.to_le_bytes());
    }

    pub fn as_slice(&self) -> &[u8] {
        &self.buf[..self.len]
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
/// Uses hardware-atomic `lock cmpxchg16b` whenever `new_bytes` falls within one 16-byte aligned block.
pub unsafe fn patch_code_bytes_atomic(addr: usize, new_bytes: &[u8]) -> Result<(), HookError> {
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
        return Err(HookError::VirtualProtectFailed);
    }

    if aligned_end - aligned_start == 16 {
        let offset = addr - aligned_start;
        unsafe {
            let mut cur = [0u8; 16];
            ptr::copy_nonoverlapping(aligned_start as *const u8, cur.as_mut_ptr(), 16);
            let mut desired = cur;
            desired[offset..offset + new_bytes.len()].copy_from_slice(new_bytes);
            atomic_store_16(aligned_start as *mut u8, cur, desired);
        }
    } else {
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

/// Atomic 16-byte compare-exchange using x86-64 `lock cmpxchg16b`.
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
    use core::sync::atomic::{AtomicBool, AtomicU64};

    #[inline(never)]
    extern "C" fn sample_target(a: i32, b: i32) -> i32 {
        let x = a.wrapping_mul(3).wrapping_add(b);
        let y = x ^ 0x5A5A;
        y.wrapping_add(7)
    }

    static SAMPLE_ORIG: AtomicUsize = AtomicUsize::new(0);

    extern "C" fn sample_detour(a: i32, b: i32) -> i32 {
        let orig: extern "C" fn(i32, i32) -> i32 =
            unsafe { core::mem::transmute(SAMPLE_ORIG.load(Ordering::Acquire)) };
        orig(a, b).wrapping_add(1000)
    }

    #[test]
    fn test_relay_trampoline_roundtrip() {
        let target = sample_target as *const () as usize;
        let orig_val = sample_target(10, 20);

        let slab = RelaySlab::allocate_near(target, 16384).expect("allocate_near");

        #[repr(align(16))]
        struct Aligned16([u8; 16]);
        let mut buf = Aligned16([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
        let expected = buf.0;
        let desired = [99; 16];
        unsafe { atomic_store_16(buf.0.as_mut_ptr(), expected, desired) };
        assert_eq!(buf.0, desired);

        // `mov [rsp+8], rbx; lea eax, [rcx+rdx]; ret`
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
        SAMPLE_ORIG.store(hook.trampoline, Ordering::Release);
        assert_eq!(fn_ptr(17, 25), 1042);

        unsafe { hook.uninstall() };
        assert_eq!(fn_ptr(17, 25), 42);
        assert_eq!(orig_val, sample_target(10, 20));
        slab.free();
    }

    #[test]
    fn test_hook_transaction_auto_rollback_on_failure() {
        let anchor = sample_target as *const () as usize;
        let slab = RelaySlab::allocate_near(anchor, 16384).expect("allocate_near");

        let code1 = slab.alloc_chunk(32).expect("alloc func1");
        let code2 = slab.alloc_chunk(32).expect("alloc func2");
        let func_bytes: [u8; 9] = [0x48, 0x89, 0x5C, 0x24, 0x08, 0x8D, 0x04, 0x11, 0xC3];
        unsafe {
            ptr::copy_nonoverlapping(func_bytes.as_ptr(), code1, func_bytes.len());
            ptr::copy_nonoverlapping(func_bytes.as_ptr(), code2, func_bytes.len());
            FlushInstructionCache(GetCurrentProcess(), code1 as *const c_void, 32);
            FlushInstructionCache(GetCurrentProcess(), code2 as *const c_void, 32);
        }
        let f1: extern "C" fn(i32, i32) -> i32 = unsafe { core::mem::transmute(code1) };
        assert_eq!(f1(10, 5), 15);

        // Compound install: hook #1 succeeds, hook #2 intentionally fails signature check ->
        // HookTransaction drops and MUST roll back hook #1 automatically!
        let bad_sig = [0x90u8, 0x90, 0x90, 0x90, 0x90];
        let install_res: Result<HookGroup, HookError> = (|| {
            let mut tx = HookTransaction::new();
            let tramp1 = unsafe {
                tx.install_inline(&slab, code1 as usize, sample_detour as *const () as usize, &func_bytes[..5])?
            };
            SAMPLE_ORIG.store(tramp1, Ordering::Release);
            assert_eq!(f1(10, 5), 1015); // live before rollback
            unsafe {
                tx.install_inline(&slab, code2 as usize, sample_detour as *const () as usize, &bad_sig)?;
            }
            Ok(tx.commit())
        })();

        assert_eq!(install_res.err(), Some(HookError::SignatureMismatch));
        // Hook #1 MUST have been rolled back to exact original bytes!
        assert_eq!(f1(10, 5), 15);
        let live1 = unsafe { core::slice::from_raw_parts(code1 as *const u8, func_bytes.len()) };
        assert_eq!(live1, &func_bytes);

        slab.free();
    }

    #[test]
    fn test_mid_stub_and_atomic_patch_roundtrip() {
        static TEST_ENABLE: AtomicBool = AtomicBool::new(false);
        static TEST_HITS: AtomicU64 = AtomicU64::new(0);

        let anchor = sample_target as *const () as usize;
        let slab = RelaySlab::allocate_near(anchor, 16384).expect("allocate_near");

        // Build a synthetic function:
        //   00: mov eax, ecx          (89 C8)
        //   02: add eax, 10           (83 C0 0A)
        //   05: add eax, 100          (05 64 00 00 00)  <-- MidStubHook target (5B)
        //   0A: ret                   (C3)              <-- epilogue
        let code = slab.alloc_chunk(32).expect("alloc func");
        let bytes: [u8; 11] = [0x89, 0xC8, 0x83, 0xC0, 0x0A, 0x05, 0x64, 0x00, 0x00, 0x00, 0xC3];
        unsafe {
            ptr::copy_nonoverlapping(bytes.as_ptr(), code, bytes.len());
            FlushInstructionCache(GetCurrentProcess(), code as *const c_void, 32);
        }
        let f: extern "C" fn(i32) -> i32 = unsafe { core::mem::transmute(code) };
        assert_eq!(f(5), 115);

        // Stub: if TEST_ENABLE != 0 && eax >= 20 -> inc TEST_HITS; jmp epilogue (+0x0A)
        //       else -> add eax, 100; jmp +0x0A
        let mut sb = StubBuilder::new();
        // mov r10, &TEST_ENABLE (don't clobber eax)
        sb.push(&[0x49, 0xBA]);
        sb.push(&(&TEST_ENABLE as *const AtomicBool as u64).to_le_bytes());
        // cmp byte ptr [r10], 0; je orig
        sb.push(&[0x41, 0x80, 0x3A, 0x00, 0x74, 0x00]);
        let je_orig = sb.pos() - 1;
        // cmp eax, 20; jl orig
        sb.push(&[0x83, 0xF8, 0x14, 0x7C, 0x00]);
        let jl_orig = sb.pos() - 1;
        // mov r10, &TEST_HITS; inc qword ptr [r10]; jmp epilogue
        sb.push(&[0x49, 0xBA]);
        sb.push(&(&TEST_HITS as *const AtomicU64 as u64).to_le_bytes());
        sb.push(&[0x49, 0xFF, 0x02]);
        sb.emit_abs_jmp((code as usize + 0x0A) as u64);
        let orig_lbl = sb.pos();
        sb.patch_rel8(je_orig, orig_lbl);
        sb.patch_rel8(jl_orig, orig_lbl);
        // original: add eax, 100; jmp epilogue
        sb.push(&[0x05, 0x64, 0x00, 0x00, 0x00]);
        sb.emit_abs_jmp((code as usize + 0x0A) as u64);

        let mut mid = unsafe {
            MidStubHook::install(&slab, code as usize + 5, &bytes[5..10], sb.as_slice())
                .expect("install mid stub")
        };

        // Disabled -> original behavior
        assert_eq!(f(15), 125);
        assert_eq!(TEST_HITS.load(Ordering::Relaxed), 0);

        // Enabled: 5 + 10 = 15 (<20) -> original; 15 + 10 = 25 (>=20) -> short-circuit!
        TEST_ENABLE.store(true, Ordering::SeqCst);
        assert_eq!(f(5), 115);
        assert_eq!(f(15), 25);
        assert_eq!(TEST_HITS.load(Ordering::Relaxed), 1);

        // Uninstall restores exact bytes
        unsafe { mid.uninstall() };
        assert_eq!(f(15), 125);

        // AtomicCodePatch roundtrip: replace `add eax, 100` (5B) with 5B NOP
        let nop5 = [0x0F, 0x1F, 0x44, 0x00, 0x00];
        let mut ap = unsafe {
            AtomicCodePatch::verify(code as usize + 5, &bytes[5..10], &nop5).expect("verify patch")
        };
        assert!(unsafe { ap.set_active(true) });
        assert_eq!(f(15), 25);
        assert!(unsafe { ap.set_active(false) });
        assert_eq!(f(15), 125);

        slab.free();
    }

    #[test]
    fn test_split_relay_and_tramp_roundtrip() {
        static SPLIT_TRAMP: AtomicUsize = AtomicUsize::new(0);
        static SPLIT_ENABLE: AtomicBool = AtomicBool::new(true);

        unsafe extern "C" fn split_detour(x: i32) -> i32 {
            let orig: extern "C" fn(i32) -> i32 =
                unsafe { core::mem::transmute(SPLIT_TRAMP.load(Ordering::Acquire)) };
            orig(x) + 1000
        }

        // Allocate two separate slabs to exercise the exact split-relay (PE cave + 64-bit tramp) path!
        let near_mem = unsafe {
            VirtualAlloc(ptr::null_mut(), 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE)
        } as usize;
        let far_mem = unsafe {
            VirtualAlloc(ptr::null_mut(), 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE)
        } as usize;
        assert_ne!(near_mem, 0);
        assert_ne!(far_mem, 0);

        let slab = RelaySlab {
            relay_base: near_mem + 256,
            relay_size: 2048,
            relay_cursor: AtomicUsize::new(0),
            relay_owned: false,
            tramp_base: far_mem,
            tramp_size: 4096,
            tramp_cursor: AtomicUsize::new(0),
            tramp_owned: true,
        };
        assert!(slab.is_split());

        // Place target function inside near_mem[0..32]
        let code = near_mem as *mut u8;
        let bytes: [u8; 11] = [
            0x89, 0xC8,                   // mov eax, ecx
            0x83, 0xC0, 0x05,             // add eax, 5
            0x05, 0x32, 0x00, 0x00, 0x00, // add eax, 50
            0xC3,                         // ret
        ];
        unsafe {
            ptr::copy_nonoverlapping(bytes.as_ptr(), code, bytes.len());
            FlushInstructionCache(GetCurrentProcess(), code as *const c_void, 32);
        }
        let f: extern "C" fn(i32) -> i32 = unsafe { core::mem::transmute(code) };
        assert_eq!(f(10), 65);

        // 1) Split InlineHook roundtrip
        let mut h = unsafe {
            InlineHook::install(&slab, code as usize, split_detour as *const () as usize, &bytes[..5])
                .expect("split inline hook")
        };
        SPLIT_TRAMP.store(h.trampoline, Ordering::Release);
        assert_eq!(f(10), 1065);
        unsafe { h.uninstall() };
        assert_eq!(f(10), 65);

        // 2) Split MidStubHook roundtrip (bounces through 14B FF 25 near relay -> far stub)
        let mut sb = StubBuilder::new();
        sb.emit_mov_rax_u64(&SPLIT_ENABLE as *const AtomicBool as u64);
        sb.push(&[0x80, 0x38, 0x00, 0x74, 0x00]); // cmp byte [rax], 0; je orig
        let je_orig = sb.pos() - 1;
        // enabled: add eax, 200; jmp ret
        sb.push(&[0x89, 0xC8, 0x83, 0xC0, 0x05]); // re-compute eax = ecx + 5 (since rax was clobbered)
        sb.push(&[0x05, 0xC8, 0x00, 0x00, 0x00]); // add eax, 200
        sb.emit_abs_jmp((code as usize + 10) as u64);
        let orig_lbl = sb.pos();
        sb.patch_rel8(je_orig, orig_lbl);
        sb.push(&[0x89, 0xC8, 0x83, 0xC0, 0x05, 0x05, 0x32, 0x00, 0x00, 0x00]);
        sb.emit_abs_jmp((code as usize + 10) as u64);

        let mut mid = unsafe {
            MidStubHook::install(&slab, code as usize + 5, &bytes[5..10], sb.as_slice())
                .expect("split mid stub")
        };
        assert_eq!(f(10), 215);
        unsafe { mid.uninstall() };
        assert_eq!(f(10), 65);

        slab.free();
        unsafe { VirtualFree(near_mem as *mut c_void, 0, MEM_RELEASE) };
    }
}
