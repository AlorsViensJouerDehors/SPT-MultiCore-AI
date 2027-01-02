//! Strongly-typed IL2CPP / Unity native pointer wrappers with compile-time type-state validation.
//!
//! Replaces raw `usize` / `*mut u8` arithmetic across the codebase so distinct engine objects
//! (`Player`, `MovementContext`, `BotOwner`, `Animator`, `SimpleCC`, `Collider`) cannot be
//! accidentally mixed, and untrusted heap pointers cannot be dereferenced without passing through
//! SEH-backed `safe_read_val` or vtable verification.

#![allow(dead_code)]

use core::marker::PhantomData;
use core::ptr::NonNull;

use crate::bsg_common::{
    MC_OFF_FREEFALL_TIME, MC_OFF_IS_PRONE, MC_OFF_PLAYER, MC_OFF_POSE_LEVEL,
    MC_OFF_PREV_GROUND_RES, MC_OFF_PREV_POS, PLAYER_OFF_AI_DATA, PLAYER_OFF_IS_YOUR_PLAYER,
    PLAYER_OFF_MC, Vec3,
};
use crate::win32::safe_read_val;

pub const MIN_USER_ADDR: usize = 0x10000;
pub const MAX_USER_ADDR: usize = 0x0000_7FFF_FFFF_0000;

#[inline(always)]
pub const fn is_plausible_user_addr(addr: usize) -> bool {
    addr >= MIN_USER_ADDR && addr < MAX_USER_ADDR
}

// ==================== Phantom Marker Tags ====================
#[derive(Clone, Copy, Debug)]
pub enum PlayerTag {}
#[derive(Clone, Copy, Debug)]
pub enum MovementContextTag {}
#[derive(Clone, Copy, Debug)]
pub enum BotOwnerTag {}
#[derive(Clone, Copy, Debug)]
pub enum SimpleCcTag {}
#[derive(Clone, Copy, Debug)]
pub enum PhysicalTag {}
#[derive(Clone, Copy, Debug)]
pub enum AnimatorTag {}
#[derive(Clone, Copy, Debug)]
pub enum ColliderTag {}

// ==================== Typed Non-Null Pointer ====================

/// Zero-cost typed non-null pointer to an IL2CPP / Unity native object.
/// Layout is identical to `usize` (`#[repr(transparent)]`).
#[repr(transparent)]
pub struct TypedPtr<Tag> {
    ptr: NonNull<u8>,
    _marker: PhantomData<Tag>,
}

impl<Tag> Clone for TypedPtr<Tag> {
    #[inline(always)]
    fn clone(&self) -> Self {
        *self
    }
}

impl<Tag> Copy for TypedPtr<Tag> {}

impl<Tag> PartialEq for TypedPtr<Tag> {
    #[inline(always)]
    fn eq(&self, other: &Self) -> bool {
        self.ptr == other.ptr
    }
}

impl<Tag> Eq for TypedPtr<Tag> {}

impl<Tag> TypedPtr<Tag> {
    /// Validates that `addr` lies in plausible canonical Win64 user-mode address space.
    #[inline(always)]
    pub fn from_addr(addr: usize) -> Option<Self> {
        if !is_plausible_user_addr(addr) {
            return None;
        }
        NonNull::new(addr as *mut u8).map(|ptr| Self {
            ptr,
            _marker: PhantomData,
        })
    }

    #[inline(always)]
    pub fn from_raw(ptr: *mut u8) -> Option<Self> {
        Self::from_addr(ptr as usize)
    }

    #[inline(always)]
    pub fn addr(self) -> usize {
        self.ptr.as_ptr() as usize
    }

    #[inline(always)]
    pub fn as_mut_ptr(self) -> *mut u8 {
        self.ptr.as_ptr()
    }

    #[inline(always)]
    pub fn as_const_ptr(self) -> *const u8 {
        self.ptr.as_ptr() as *const u8
    }

    /// Direct unchecked field read at byte `offset`.
    ///
    /// # Safety
    /// Caller must know the object is live and `addr + offset` is readable for `T`.
    #[inline(always)]
    pub unsafe fn read_field<T: Copy>(self, offset: usize) -> T {
        unsafe { core::ptr::read_unaligned(self.ptr.as_ptr().add(offset) as *const T) }
    }

    /// Direct unchecked field write at byte `offset`.
    ///
    /// # Safety
    /// Caller must know the object is live, uniquely writable, and `addr + offset` is valid for `T`.
    #[inline(always)]
    pub unsafe fn write_field<T: Copy>(self, offset: usize, value: T) {
        unsafe { core::ptr::write_unaligned(self.ptr.as_ptr().add(offset) as *mut T, value) }
    }

    /// Kernel-SEH-backed safe read (`ReadProcessMemory`) that never faults on freed/unmapped pages.
    #[inline]
    pub fn safe_read_field<T: Copy>(self, offset: usize) -> Option<T> {
        self.addr().checked_add(offset).and_then(safe_read_val::<T>)
    }
}

pub type PlayerPtr = TypedPtr<PlayerTag>;
pub type MovementContextPtr = TypedPtr<MovementContextTag>;
pub type BotOwnerPtr = TypedPtr<BotOwnerTag>;
pub type SimpleCcPtr = TypedPtr<SimpleCcTag>;
pub type PhysicalPtr = TypedPtr<PhysicalTag>;
pub type AnimatorPtr = TypedPtr<AnimatorTag>;
pub type ColliderPtr = TypedPtr<ColliderTag>;

// ==================== Domain Accessors ====================

impl PlayerPtr {
    #[inline(always)]
    pub unsafe fn is_your_player(self) -> bool {
        unsafe { self.read_field::<u8>(PLAYER_OFF_IS_YOUR_PLAYER) != 0 }
    }

    #[inline(always)]
    pub unsafe fn ai_data_addr(self) -> usize {
        unsafe { self.read_field::<usize>(PLAYER_OFF_AI_DATA) }
    }

    #[inline(always)]
    pub unsafe fn movement_context(self) -> Option<MovementContextPtr> {
        let mc = unsafe { self.read_field::<usize>(PLAYER_OFF_MC) };
        MovementContextPtr::from_addr(mc)
    }
}

impl MovementContextPtr {
    #[inline(always)]
    pub unsafe fn player(self) -> Option<PlayerPtr> {
        let p = unsafe { self.read_field::<usize>(MC_OFF_PLAYER) };
        PlayerPtr::from_addr(p)
    }

    #[inline(always)]
    pub unsafe fn freefall_time(self) -> f32 {
        unsafe { self.read_field::<f32>(MC_OFF_FREEFALL_TIME) }
    }

    #[inline(always)]
    pub unsafe fn pose_level(self) -> f32 {
        unsafe { self.read_field::<f32>(MC_OFF_POSE_LEVEL) }
    }

    #[inline(always)]
    pub unsafe fn is_prone(self) -> bool {
        unsafe { self.read_field::<u8>(MC_OFF_IS_PRONE) != 0 }
    }

    #[inline(always)]
    pub unsafe fn prev_pos(self) -> Vec3 {
        unsafe { self.read_field::<Vec3>(MC_OFF_PREV_POS) }
    }

    #[inline(always)]
    pub unsafe fn prev_ground_result(self) -> bool {
        unsafe { self.read_field::<u8>(MC_OFF_PREV_GROUND_RES) != 0 }
    }
}

// ==================== Type-State Untrusted -> Verified Native Pointer ====================

/// An untrusted native C++ object pointer (e.g., cached `UnityEngine.Animator*` across frames)
/// that CANNOT be dereferenced directly until verified against a module vtable range.
#[repr(transparent)]
#[derive(Clone, Copy)]
pub struct UntrustedNativePtr<Tag> {
    addr: usize,
    _marker: PhantomData<Tag>,
}

/// Proof token that `UntrustedNativePtr<Tag>` passed SEH-safe vtable validation.
#[repr(transparent)]
#[derive(Clone, Copy)]
pub struct VerifiedNativePtr<Tag> {
    ptr: TypedPtr<Tag>,
}

impl<Tag> UntrustedNativePtr<Tag> {
    #[inline(always)]
    pub const fn new(addr: usize) -> Self {
        Self {
            addr,
            _marker: PhantomData,
        }
    }

    #[inline(always)]
    pub const fn raw_addr(self) -> usize {
        self.addr
    }

    /// Reads the C++ vtable pointer at `+0x00` via kernel-SEH `safe_read_val` and verifies it
    /// matches `expected_vtable` (or lies inside `[module_base, module_base + module_size)` when
    /// `expected_vtable == 0`).
    #[inline]
    pub fn verify_vtable(
        self,
        module_base: usize,
        module_size: usize,
        expected_vtable: usize,
    ) -> Option<VerifiedNativePtr<Tag>> {
        let ptr = TypedPtr::<Tag>::from_addr(self.addr)?;
        let vtable = ptr.safe_read_field::<usize>(0)?;
        let valid = if expected_vtable != 0 {
            vtable == expected_vtable
        } else {
            module_base != 0
                && module_size != 0
                && vtable >= module_base
                && vtable < module_base.saturating_add(module_size)
        };
        if valid {
            Some(VerifiedNativePtr { ptr })
        } else {
            None
        }
    }
}

impl<Tag> VerifiedNativePtr<Tag> {
    #[inline(always)]
    pub fn as_typed(self) -> TypedPtr<Tag> {
        self.ptr
    }

    #[inline(always)]
    pub fn addr(self) -> usize {
        self.ptr.addr()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_typed_ptr_rejects_null_and_low_addresses() {
        assert!(PlayerPtr::from_addr(0).is_none());
        assert!(PlayerPtr::from_addr(0x1234).is_none());
        assert!(PlayerPtr::from_addr(usize::MAX).is_none());
        assert!(PlayerPtr::from_addr(0x0000_0001_0000_0000).is_some());
    }

    #[test]
    fn test_untrusted_native_ptr_vtable_verification() {
        #[repr(C)]
        struct FakeNativeObj {
            vtable: usize,
            payload: u64,
        }

        let fake_module_base: usize = 0x7FF8_0000_0000;
        let fake_module_size: usize = 0x0200_0000;
        let fake_vtable: usize = fake_module_base + 0x1234;

        let obj = FakeNativeObj {
            vtable: fake_vtable,
            payload: 0xABCD_1234,
        };
        let untrusted = UntrustedNativePtr::<AnimatorTag>::new(&obj as *const _ as usize);

        // Wrong expected vtable -> rejected
        assert!(untrusted.verify_vtable(fake_module_base, fake_module_size, fake_vtable + 8).is_none());
        // Exact vtable match -> accepted
        let verified = untrusted
            .verify_vtable(fake_module_base, fake_module_size, fake_vtable)
            .expect("exact vtable match");
        assert_eq!(verified.as_typed().safe_read_field::<u64>(8), Some(0xABCD_1234));

        // Range match when expected_vtable == 0 -> accepted
        assert!(untrusted.verify_vtable(fake_module_base, fake_module_size, 0).is_some());
        // Null/unmapped address -> safely returns None without faulting
        assert!(UntrustedNativePtr::<AnimatorTag>::new(0).verify_vtable(fake_module_base, fake_module_size, 0).is_none());
    }
}
