use core::arch::asm;
use core::ffi::c_void;
use core::ptr;
use core::sync::atomic::{AtomicUsize, Ordering};

use crate::win32::{
    FlushInstructionCache, GetCurrentProcess, MEMORY_BASIC_INFORMATION, MEM_COMMIT, MEM_FREE,
    MEM_RELEASE, MEM_RESERVE, PAGE_EXECUTE_READWRITE, VirtualAlloc, VirtualFree, VirtualProtect,
    VirtualQuery,
};

/// Executable relay/trampoline slab allocated within +/-1.5 GB of a target module so
/// every hooked target only needs a 5-byte `E9 rel32` jump.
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

        let live = unsafe { core::slice::from_raw_parts(target as *const u8, len) };
        if live != expected_prefix {
            return Err("prologue byte signature mismatch");
        }

        let chunk = slab.alloc_chunk(64)?;
        let relay_addr = chunk as usize;
        let tramp_addr = relay_addr + 16;

        let rel_delta = (relay_addr as isize) - ((target + 5) as isize);
        if rel_delta < i32::MIN as isize || rel_delta > i32::MAX as isize {
            return Err("relay slab out of rel32 range");
        }

        unsafe {
            write_abs_jmp(relay_addr as *mut u8, detour as u64);
            ptr::copy_nonoverlapping(expected_prefix.as_ptr(), tramp_addr as *mut u8, len);
            write_abs_jmp((tramp_addr + len) as *mut u8, (target + len) as u64);
            FlushInstructionCache(GetCurrentProcess(), relay_addr as *const c_void, 64);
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
    ) -> Result<Self, &'static str> {
        let len = expected_prefix.len();
        if !(5..=14).contains(&len) {
            return Err("invalid replace prefix length");
        }

        let live = unsafe { core::slice::from_raw_parts(target as *const u8, len) };
        if live != expected_prefix {
            return Err("replace byte signature mismatch");
        }

        let chunk = slab.alloc_chunk(32)?;
        let relay_addr = chunk as usize;
        let rel_delta = (relay_addr as isize) - ((target + 5) as isize);
        if rel_delta < i32::MIN as isize || rel_delta > i32::MAX as isize {
            return Err("relay slab out of rel32 range");
        }

        unsafe {
            write_abs_jmp(relay_addr as *mut u8, detour as u64);
            FlushInstructionCache(GetCurrentProcess(), relay_addr as *const c_void, 32);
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
    ) -> Result<Self, &'static str> {
        let len = expected_bytes.len();
        if !(5..=14).contains(&len) || stub_code.is_empty() || stub_code.len() > 128 {
            return Err("invalid mid-stub parameters");
        }

        let live = unsafe { core::slice::from_raw_parts(target as *const u8, len) };
        if live != expected_bytes {
            return Err("mid-stub byte signature mismatch");
        }

        let chunk_sz = (stub_code.len() + 15) & !15;
        let chunk = slab.alloc_chunk(chunk_sz)?;
        let stub_addr = chunk as usize;

        let rel_delta = (stub_addr as isize) - ((target + 5) as isize);
        if rel_delta < i32::MIN as isize || rel_delta > i32::MAX as isize {
            return Err("mid-stub out of rel32 range");
        }

        unsafe {
            ptr::copy_nonoverlapping(stub_code.as_ptr(), chunk, stub_code.len());
            FlushInstructionCache(GetCurrentProcess(), chunk as *const c_void, chunk_sz);
        }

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

    pub unsafe fn verify(target: usize, expected: &[u8], replacement: &[u8]) -> Result<Self, &'static str> {
        let len = expected.len();
        if len == 0 || len > 16 || replacement.len() != len {
            return Err("invalid atomic patch length");
        }
        let live = unsafe { core::slice::from_raw_parts(target as *const u8, len) };
        if live != expected {
            return Err("atomic patch signature mismatch");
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
        let expect = if enable { &self.orig_bytes[..self.len] } else { &self.patched_bytes[..self.len] };
        let desired = if enable { &self.patched_bytes[..self.len] } else { &self.orig_bytes[..self.len] };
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

/// Tiny stack-allocated x86-64 machine-code builder for zero-allocation mid-function stubs.
pub struct StubBuilder {
    buf: [u8; 128],
    len: usize,
}

impl StubBuilder {
    pub const fn new() -> Self {
        Self { buf: [0; 128], len: 0 }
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

    static mut SAMPLE_ORIG: usize = 0;

    extern "C" fn sample_detour(a: i32, b: i32) -> i32 {
        let orig: extern "C" fn(i32, i32) -> i32 = unsafe { core::mem::transmute(SAMPLE_ORIG) };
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
        unsafe { SAMPLE_ORIG = hook.trampoline };
        assert_eq!(fn_ptr(17, 25), 1042);

        unsafe { hook.uninstall() };
        assert_eq!(fn_ptr(17, 25), 42);
        assert_eq!(orig_val, sample_target(10, 20));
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
}
