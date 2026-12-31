#![allow(non_snake_case, non_camel_case_types)]

use core::ffi::c_void;

pub const MEM_COMMIT: u32 = 0x1000;
pub const MEM_RESERVE: u32 = 0x2000;
pub const MEM_RELEASE: u32 = 0x8000;
pub const MEM_FREE: u32 = 0x10000;

pub const PAGE_EXECUTE_READWRITE: u32 = 0x40;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct MEMORY_BASIC_INFORMATION {
    pub BaseAddress: *mut c_void,
    pub AllocationBase: *mut c_void,
    pub AllocationProtect: u32,
    pub PartitionId: u16,
    pub _pad: u16,
    pub RegionSize: usize,
    pub State: u32,
    pub Protect: u32,
    pub Type: u32,
}

#[link(name = "kernel32")]
unsafe extern "system" {
    pub fn GetCurrentProcess() -> *mut c_void;
    pub fn GetModuleHandleW(lpModuleName: *const u16) -> *mut c_void;
    pub fn VirtualAlloc(
        lpAddress: *mut c_void,
        dwSize: usize,
        flAllocationType: u32,
        flProtect: u32,
    ) -> *mut c_void;
    pub fn VirtualFree(lpAddress: *mut c_void, dwSize: usize, dwFreeType: u32) -> i32;
    pub fn VirtualProtect(
        lpAddress: *mut c_void,
        dwSize: usize,
        flNewProtect: u32,
        lpflOldProtect: *mut u32,
    ) -> i32;
    pub fn VirtualQuery(
        lpAddress: *const c_void,
        lpBuffer: *mut MEMORY_BASIC_INFORMATION,
        dwLength: usize,
    ) -> usize;
    pub fn FlushInstructionCache(
        hProcess: *mut c_void,
        lpBaseAddress: *const c_void,
        dwSize: usize,
    ) -> i32;
    pub fn ReadProcessMemory(
        hProcess: *mut c_void,
        lpBaseAddress: *const c_void,
        lpBuffer: *mut c_void,
        nSize: usize,
        lpNumberOfBytesRead: *mut usize,
    ) -> i32;
    pub fn QueryPerformanceCounter(lpPerformanceCount: *mut i64) -> i32;
    pub fn QueryPerformanceFrequency(lpFrequency: *mut i64) -> i32;
}

/// Safely reads a Copy value from an untrusted virtual address in the current process
/// via kernel-SEH-backed `ReadProcessMemory(GetCurrentProcess(), ...)`.
/// Never raises 0xC0000005 even on freed, unmapped, guard, or non-canonical addresses.
#[inline]
pub fn safe_read_val<T: Copy>(addr: usize) -> Option<T> {
    let sz = core::mem::size_of::<T>();
    if addr < 0x10000 || addr > 0x0000_7FFF_FFFF_0000usize.saturating_sub(sz) {
        return None;
    }
    let mut val = core::mem::MaybeUninit::<T>::uninit();
    let mut bytes_read: usize = 0;
    let ok = unsafe {
        ReadProcessMemory(
            GetCurrentProcess(),
            addr as *const c_void,
            val.as_mut_ptr() as *mut c_void,
            sz,
            &mut bytes_read,
        )
    };
    if ok != 0 && bytes_read == sz {
        Some(unsafe { val.assume_init() })
    } else {
        None
    }
}

/// Reads PE OptionalHeader.SizeOfImage from a loaded module base, or returns 0 if invalid.
pub fn get_module_image_size(base: usize) -> usize {
    if base < 0x10000 {
        return 0;
    }
    let dos_sig: u16 = match safe_read_val(base) {
        Some(v) => v,
        None => return 0,
    };
    if dos_sig != 0x5A4D {
        return 0;
    }
    let e_lfanew = match safe_read_val::<u32>(base + 0x3C) {
        Some(v) if v > 0 && v <= 0x4000 => v as usize,
        _ => return 0,
    };
    let pe_sig: u32 = match safe_read_val(base + e_lfanew) {
        Some(v) => v,
        None => return 0,
    };
    if pe_sig != 0x0000_4550 {
        return 0;
    }
    // OptionalHeader begins at e_lfanew + 24; SizeOfImage is at offset +0x38 within OptionalHeader.
    safe_read_val::<u32>(base + e_lfanew + 24 + 0x38).unwrap_or(0) as usize
}

pub fn get_module_base(ascii_name: &str) -> usize {
    let mut wide: [u16; 128] = [0; 128];
    let bytes = ascii_name.as_bytes();
    if bytes.len() >= wide.len() {
        return 0;
    }
    for (i, &b) in bytes.iter().enumerate() {
        wide[i] = b as u16;
    }
    unsafe { GetModuleHandleW(wide.as_ptr()) as usize }
}

pub fn qpc_now() -> i64 {
    let mut v: i64 = 0;
    unsafe {
        QueryPerformanceCounter(&mut v);
    }
    v
}

pub fn qpc_freq() -> i64 {
    let mut f: i64 = 1;
    unsafe {
        QueryPerformanceFrequency(&mut f);
    }
    if f <= 0 { 1 } else { f }
}
