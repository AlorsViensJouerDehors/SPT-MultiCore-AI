//! Zero-dependency, lock-free / wait-free concurrent primitives for `SPT-MultiCore-AI`.
//!
//! All `unsafe` interior mutability and memory-ordering invariants are encapsulated here so
//! higher-level engine modules can operate with zero `static mut` and compiler-enforced safety.

#![allow(dead_code)]

use core::cell::UnsafeCell;
use core::mem::MaybeUninit;
use core::ops::{Deref, DerefMut};
use core::sync::atomic::{AtomicU8, AtomicU32, AtomicUsize, Ordering};

/// Cache-line padded wrapper (64 bytes on x86-64) to eliminate cross-core false sharing
/// between producer/consumer atomic indices and hot counters.
#[repr(align(64))]
pub struct CachePadded<T> {
    value: T,
}

impl<T> CachePadded<T> {
    #[inline(always)]
    pub const fn new(value: T) -> Self {
        Self { value }
    }
}

impl<T> Deref for CachePadded<T> {
    type Target = T;
    #[inline(always)]
    fn deref(&self) -> &Self::Target {
        &self.value
    }
}

impl<T> DerefMut for CachePadded<T> {
    #[inline(always)]
    fn deref_mut(&mut self) -> &mut Self::Target {
        &mut self.value
    }
}

// ============================================================================
// 1. DoubleBuffer<T, N>: Single-Writer / Lock-Free Multi-Reader Snapshot Table
// ============================================================================

/// Fixed-capacity double-buffered table for per-frame Main-Thread-published snapshots
/// (e.g., human exemption table, T2/T3 LOD entity tables, Visual/Prop skip tables).
///
/// # Concurrency Contract
/// - Writes (`publish`, `clear`, `mutate_active_in_place`) MUST be serialized on a single
///   writer thread (Unity Main Thread).
/// - Reads (`read`) are completely lock-free via `Acquire`/`Release` buffer flipping.
pub struct DoubleBuffer<T: Copy, const N: usize> {
    bufs: [UnsafeCell<[T; N]>; 2],
    counts: [UnsafeCell<usize>; 2],
    active: CachePadded<AtomicUsize>,
}

// SAFETY: Single writer publishes to inactive buffer before Release-storing `active`;
// readers Acquire-load `active` and only read immutable slices of Copy elements.
unsafe impl<T: Copy + Send, const N: usize> Sync for DoubleBuffer<T, N> {}

impl<T: Copy, const N: usize> DoubleBuffer<T, N> {
    pub const fn new(empty: T) -> Self {
        Self {
            bufs: [UnsafeCell::new([empty; N]), UnsafeCell::new([empty; N])],
            counts: [UnsafeCell::new(0), UnsafeCell::new(0)],
            active: CachePadded::new(AtomicUsize::new(0)),
        }
    }

    /// Publishes a new snapshot from an iterator into the inactive buffer, then flips atomically.
    #[inline]
    pub fn publish<I>(&self, iter: I)
    where
        I: IntoIterator<Item = T>,
    {
        let next = self.active.load(Ordering::Acquire) ^ 1;
        // SAFETY: Single writer owns the inactive buffer (`next`).
        unsafe {
            let dst = &mut *self.bufs[next].get();
            let mut n = 0usize;
            for item in iter {
                if n >= N {
                    break;
                }
                dst[n] = item;
                n += 1;
            }
            *self.counts[next].get() = n;
        }
        self.active.store(next, Ordering::Release);
    }

    /// Clears the active snapshot by publishing an empty buffer.
    #[inline]
    pub fn clear(&self) {
        self.publish(core::iter::empty());
    }

    /// Lock-free read of the currently active snapshot slice.
    #[inline(always)]
    pub fn read<R>(&self, f: impl FnOnce(&[T]) -> R) -> R {
        let idx = self.active.load(Ordering::Acquire);
        // SAFETY: `active` points to a fully published immutable snapshot for this frame.
        let slice = unsafe {
            let count = *self.counts[idx].get();
            &(&*self.bufs[idx].get())[..count]
        };
        f(slice)
    }

    /// In-place mutation of the currently active buffer (e.g., 0-frame hit/death wakeup).
    ///
    /// # Safety
    /// Caller MUST be on the single writer thread (Unity Main Thread) with no concurrent
    /// `publish()` or cross-thread mutation of the active buffer.
    #[inline]
    pub unsafe fn mutate_active_in_place(&self, f: impl FnOnce(&mut [T])) {
        let idx = self.active.load(Ordering::Acquire);
        // SAFETY: Guaranteed by caller's Main-Thread-only contract.
        unsafe {
            let count = *self.counts[idx].get();
            let slice = &mut (&mut *self.bufs[idx].get())[..count];
            f(slice);
        }
    }
}

// ============================================================================
// 2. TripleBuffer<T>: Wait-Free SPSC Cross-Frame Snapshot Exchange
// ============================================================================

/// Wait-free triple buffer for asynchronous cross-thread snapshot exchange (e.g., Main Thread
/// publishing frame snapshots to Rust worker threads, or workers publishing completed intents
/// back to Main Thread without ever stalling or overwriting an in-use slot).
///
/// State byte bit-packing (`middle_state`):
/// - bits 0..2: index of the middle (staging) buffer (`0`, `1`, or `2`)
/// - bit  2:    `NEW_FLAG` (set when writer has published a fresh snapshot not yet claimed)
pub struct TripleBuffer<T> {
    slots: [UnsafeCell<T>; 3],
    // Producer-owned index (0..3), never touched by consumer.
    write_idx: CachePadded<UnsafeCell<u8>>,
    // Consumer-owned index (0..3), never touched by producer.
    read_idx: CachePadded<UnsafeCell<u8>>,
    // Shared atomic staging slot index + dirty bit.
    middle_state: CachePadded<AtomicU8>,
}

const TB_IDX_MASK: u8 = 0b11;
const TB_NEW_FLAG: u8 = 0b100;

// SAFETY: At any instant the three indices `{write_idx, middle_idx, read_idx}` are a permutation
// of `{0, 1, 2}`, so producer and consumer ALWAYS access disjoint slots.
unsafe impl<T: Send> Sync for TripleBuffer<T> {}

impl<T> TripleBuffer<T> {
    pub const fn new(slot0: T, slot1: T, slot2: T) -> Self {
        Self {
            slots: [
                UnsafeCell::new(slot0),
                UnsafeCell::new(slot1),
                UnsafeCell::new(slot2),
            ],
            write_idx: CachePadded::new(UnsafeCell::new(0)),
            read_idx: CachePadded::new(UnsafeCell::new(2)),
            middle_state: CachePadded::new(AtomicU8::new(1)), // middle=1, new=false
        }
    }

    /// Producer: mutates the private write buffer in-place, then atomically swaps it into
    /// the staging slot so the consumer will pick it up on its next `acquire_read()`.
    ///
    /// # Safety
    /// Must only be called by the single producer thread.
    #[inline]
    pub unsafe fn write_and_publish(&self, f: impl FnOnce(&mut T)) {
        // SAFETY: Producer exclusively owns `*self.write_idx.get()`.
        let w = unsafe { *self.write_idx.get() };
        unsafe { f(&mut *self.slots[w as usize].get()) };

        let new_middle = w | TB_NEW_FLAG;
        let prev = self.middle_state.swap(new_middle, Ordering::AcqRel);
        let next_w = prev & TB_IDX_MASK;
        unsafe { *self.write_idx.get() = next_w };
    }

    /// Consumer: if a newer snapshot was published, atomically swaps it into the private read
    /// slot; returns `(snapshot_ref, is_fresh)`.
    ///
    /// # Safety
    /// Must only be called by the single consumer thread.
    #[inline]
    pub unsafe fn read_latest<R>(&self, f: impl FnOnce(&T, bool) -> R) -> R {
        let state = self.middle_state.load(Ordering::Relaxed);
        let mut fresh = false;
        let r = if (state & TB_NEW_FLAG) != 0 {
            let cur_r = unsafe { *self.read_idx.get() };
            let prev = self.middle_state.swap(cur_r, Ordering::AcqRel);
            let next_r = prev & TB_IDX_MASK;
            unsafe { *self.read_idx.get() = next_r };
            fresh = true;
            next_r
        } else {
            unsafe { *self.read_idx.get() }
        };
        // SAFETY: Consumer exclusively owns `slots[r]`.
        let val = unsafe { &*self.slots[r as usize].get() };
        f(val, fresh)
    }
}

// ============================================================================
// 3. SpscRing<T, N>: Wait-Free Cache-Line-Padded SPSC Ring Buffer
// ============================================================================

/// Lock-free, cache-line-isolated single-producer single-consumer ring buffer.
/// Capacity `N` MUST be a power of two >= 2 (usable capacity is `N - 1`).
///
/// Designed for `HEARING_RING`, pending async raycast queues, and cross-frame intent queues.
pub struct SpscRing<T, const N: usize> {
    head: CachePadded<AtomicUsize>,
    tail: CachePadded<AtomicUsize>,
    slots: [UnsafeCell<MaybeUninit<T>>; N],
}

// SAFETY: Producer only writes `slots[tail]` and updates `tail` with Release;
// consumer only reads `slots[head]` and updates `head` with Release.
unsafe impl<T: Send, const N: usize> Sync for SpscRing<T, N> {}

impl<T, const N: usize> SpscRing<T, N> {
    const MASK: usize = {
        assert!(N >= 2 && (N & (N - 1)) == 0, "SpscRing capacity N must be a power of two >= 2");
        N - 1
    };

    pub const fn new() -> Self {
        Self {
            head: CachePadded::new(AtomicUsize::new(0)),
            tail: CachePadded::new(AtomicUsize::new(0)),
            slots: [const { UnsafeCell::new(MaybeUninit::uninit()) }; N],
        }
    }

    #[inline(always)]
    pub const fn capacity(&self) -> usize {
        N - 1
    }

    #[inline(always)]
    pub fn len(&self) -> usize {
        let tail = self.tail.load(Ordering::Acquire);
        let head = self.head.load(Ordering::Acquire);
        tail.wrapping_sub(head) & Self::MASK
    }

    #[inline(always)]
    pub fn is_empty(&self) -> bool {
        self.tail.load(Ordering::Acquire) == self.head.load(Ordering::Acquire)
    }

    /// Producer: pushes an item without blocking. Returns `Err(val)` if the ring is full.
    #[inline]
    pub fn try_push(&self, val: T) -> Result<(), T> {
        let tail = self.tail.load(Ordering::Relaxed);
        let next = (tail + 1) & Self::MASK;
        if next == self.head.load(Ordering::Acquire) {
            return Err(val);
        }
        // SAFETY: Slot `tail` is outside `[head, tail)` so consumer cannot touch it.
        unsafe {
            (*self.slots[tail].get()).write(val);
        }
        self.tail.store(next, Ordering::Release);
        Ok(())
    }

    /// Consumer: pops one item without blocking. Returns `None` if empty.
    #[inline]
    pub fn try_pop(&self) -> Option<T> {
        let head = self.head.load(Ordering::Relaxed);
        if head == self.tail.load(Ordering::Acquire) {
            return None;
        }
        // SAFETY: Slot `head` was initialized before producer Release-stored `tail`.
        let val = unsafe { (*self.slots[head].get()).assume_init_read() };
        self.head.store((head + 1) & Self::MASK, Ordering::Release);
        Some(val)
    }

    /// Consumer: drains up to `out.len()` items into `out` and returns the count written.
    #[inline]
    pub fn drain_into(&self, out: &mut [T]) -> usize {
        let mut n = 0usize;
        while n < out.len() {
            match self.try_pop() {
                Some(v) => {
                    out[n] = v;
                    n += 1;
                }
                None => break,
            }
        }
        n
    }

    /// Consumer: drops all currently queued items.
    #[inline]
    pub fn clear(&self) {
        while self.try_pop().is_some() {}
    }
}

impl<T, const N: usize> Drop for SpscRing<T, N> {
    fn drop(&mut self) {
        self.clear();
    }
}

// ============================================================================
// 4. EntityHandle & GenerationalTable<T, N>: Zero-Allocation UAF-Proof Slots
// ============================================================================

/// 64-bit packed generational handle: `[tag: u16 | generation: u32 | index: u16]`.
///
/// Generation `0` is permanently reserved as invalid; every live allocation uses an odd
/// generation (`1, 3, 5, ...`), and removal bumps it to the next even number (`2, 4, ...`).
/// Any stale handle held across frames or by background workers immediately fails generation
/// validation instead of dereferencing a recycled or freed entity.
#[repr(transparent)]
#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug, Default)]
pub struct EntityHandle(u64);

impl EntityHandle {
    pub const INVALID: Self = Self(0);

    #[inline(always)]
    pub const fn new(index: u16, generation: u32, tag: u16) -> Self {
        let raw = (index as u64) | ((generation as u64) << 16) | ((tag as u64) << 48);
        Self(raw)
    }

    #[inline(always)]
    pub const fn from_raw(raw: u64) -> Self {
        Self(raw)
    }

    #[inline(always)]
    pub const fn to_raw(self) -> u64 {
        self.0
    }

    #[inline(always)]
    pub const fn is_valid(self) -> bool {
        self.generation() != 0
    }

    #[inline(always)]
    pub const fn index(self) -> u16 {
        (self.0 & 0xFFFF) as u16
    }

    #[inline(always)]
    pub const fn generation(self) -> u32 {
        ((self.0 >> 16) & 0xFFFF_FFFF) as u32
    }

    #[inline(always)]
    pub const fn tag(self) -> u16 {
        (self.0 >> 48) as u16
    }
}

struct GenSlot<T: Copy> {
    /// Even = vacant / being mutated; Odd = live & readable.
    gen_seq: AtomicU32,
    value: UnsafeCell<MaybeUninit<T>>,
}

impl<T: Copy> GenSlot<T> {
    const fn empty() -> Self {
        Self {
            gen_seq: AtomicU32::new(0),
            value: UnsafeCell::new(MaybeUninit::uninit()),
        }
    }
}

/// Fixed-capacity generational slot table with seqlock-style lock-free reads.
///
/// - Writer (Main Thread) inserts/updates/removes entities by bumping `gen_seq`.
/// - Any thread can call `get(handle)` lock-free and receive `None` if the entity was
///   destroyed, recycled, or is mid-mutation.
pub struct GenerationalTable<T: Copy, const N: usize> {
    slots: [GenSlot<T>; N],
    cursor: AtomicUsize,
}

unsafe impl<T: Copy + Send, const N: usize> Sync for GenerationalTable<T, N> {}

impl<T: Copy, const N: usize> GenerationalTable<T, N> {
    pub const fn new() -> Self {
        Self {
            slots: [const { GenSlot::empty() }; N],
            cursor: AtomicUsize::new(0),
        }
    }

    /// Single writer: allocates a vacant slot and returns a fresh `EntityHandle`.
    pub fn insert(&self, val: T, tag: u16) -> Option<EntityHandle> {
        let start = self.cursor.load(Ordering::Relaxed) % N;
        for step in 0..N {
            let idx = (start + step) % N;
            let slot = &self.slots[idx];
            let g = slot.gen_seq.load(Ordering::Relaxed);
            if (g & 1) == 0 {
                // Ensure live generation is odd and never wraps to 0.
                let next_gen = g.wrapping_add(1) | 1;
                // SAFETY: Slot is vacant (even `gen_seq`), single writer owns writes.
                unsafe {
                    (*slot.value.get()).write(val);
                }
                slot.gen_seq.store(next_gen, Ordering::Release);
                self.cursor.store((idx + 1) % N, Ordering::Relaxed);
                return Some(EntityHandle::new(idx as u16, next_gen, tag));
            }
        }
        None
    }

    /// Single writer: invalidates `handle` by advancing the slot's generation to even.
    /// Returns `true` if `handle` matched the live generation and was removed.
    pub fn remove(&self, handle: EntityHandle) -> bool {
        if !handle.is_valid() {
            return false;
        }
        let idx = handle.index() as usize;
        if idx >= N {
            return false;
        }
        let slot = &self.slots[idx];
        let expected = handle.generation();
        if slot.gen_seq.load(Ordering::Relaxed) != expected {
            return false;
        }
        // Bump odd -> even (vacant). Next insert will bump to next odd generation.
        let next_vacant = expected.wrapping_add(1);
        slot.gen_seq.store(next_vacant, Ordering::Release);
        true
    }

    /// Single writer: invalidates all live slots (e.g., on raid exit).
    pub fn clear(&self) {
        for slot in &self.slots {
            let g = slot.gen_seq.load(Ordering::Relaxed);
            if (g & 1) != 0 {
                slot.gen_seq.store(g.wrapping_add(1), Ordering::Release);
            }
        }
        self.cursor.store(0, Ordering::Relaxed);
    }

    /// Lock-free read from any thread. Returns `Some(T)` only if `handle` matches the live
    /// odd generation both before and after reading the payload.
    #[inline]
    pub fn get(&self, handle: EntityHandle) -> Option<T> {
        if !handle.is_valid() {
            return None;
        }
        let idx = handle.index() as usize;
        if idx >= N {
            return None;
        }
        let expected = handle.generation();
        let slot = &self.slots[idx];

        let g1 = slot.gen_seq.load(Ordering::Acquire);
        if g1 != expected || (g1 & 1) == 0 {
            return None;
        }
        // SAFETY: Slot was initialized before `gen_seq` became odd; seqlock fence verifies stability.
        let raw = unsafe { core::ptr::read_volatile(slot.value.get()) };
        core::sync::atomic::fence(Ordering::Acquire);
        let g2 = slot.gen_seq.load(Ordering::Relaxed);
        if g1 == g2 {
            Some(unsafe { raw.assume_init() })
        } else {
            None
        }
    }
}

/// Zero-overhead `Sync` wrapper for state strictly confined to the Unity Main Thread
/// (or synchronized externally via a barrier/epoch).
///
/// Replaces `static mut` with explicit `unsafe` accessors so Rust 2024 never forms
/// UB `static_mut_refs` and every mutable borrow's thread-confinement invariant is
/// auditable at the call site.
pub struct MainThreadCell<T> {
    inner: UnsafeCell<T>,
}

// SAFETY: Callers uphold single-threaded (Unity Main Thread) non-reentrant access
// at every `with_ref` / `with_mut` call site.
unsafe impl<T> Sync for MainThreadCell<T> {}

impl<T> MainThreadCell<T> {
    pub const fn new(value: T) -> Self {
        Self {
            inner: UnsafeCell::new(value),
        }
    }

    /// Borrows the inner value immutably.
    ///
    /// # Safety
    /// Caller must ensure no concurrent mutable access (`with_mut`) is active on any thread.
    #[inline(always)]
    pub unsafe fn with_ref<R>(&self, f: impl FnOnce(&T) -> R) -> R {
        let r = unsafe { &*self.inner.get() };
        f(r)
    }

    /// Borrows the inner value mutably.
    ///
    /// # Safety
    /// Caller must ensure exclusive access (single-threaded / non-reentrant) for the duration of `f`.
    #[inline(always)]
    pub unsafe fn with_mut<R>(&self, f: impl FnOnce(&mut T) -> R) -> R {
        let r = unsafe { &mut *self.inner.get() };
        f(r)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Arc;
    use std::thread;

    #[test]
    fn test_double_buffer_publish_read_clear() {
        let db = DoubleBuffer::<u32, 8>::new(0);
        db.read(|s| assert!(s.is_empty()));

        db.publish([10, 20, 30]);
        db.read(|s| assert_eq!(s, &[10, 20, 30]));

        unsafe {
            db.mutate_active_in_place(|s| {
                s[1] = 99;
            });
        }
        db.read(|s| assert_eq!(s, &[10, 99, 30]));

        db.clear();
        db.read(|s| assert!(s.is_empty()));
    }

    #[test]
    fn test_triple_buffer_concurrent_monotonic() {
        let tb = Arc::new(TripleBuffer::new((0u64, 0u64), (0u64, 0u64), (0u64, 0u64)));
        let tb_prod = Arc::clone(&tb);
        let done = Arc::new(core::sync::atomic::AtomicBool::new(false));
        let done_prod = Arc::clone(&done);

        let producer = thread::spawn(move || {
            for i in 1..=100_000u64 {
                unsafe {
                    tb_prod.write_and_publish(|slot| {
                        slot.0 = i;
                        slot.1 = i.wrapping_mul(7);
                    });
                }
            }
            done_prod.store(true, Ordering::Release);
        });

        let mut last = 0u64;
        loop {
            unsafe {
                tb.read_latest(|&(a, b), _fresh| {
                    assert_eq!(b, a.wrapping_mul(7), "torn read detected in TripleBuffer!");
                    assert!(a >= last, "non-monotonic read in TripleBuffer!");
                    last = a;
                });
            }
            if done.load(Ordering::Acquire) && last == 100_000 {
                break;
            }
        }
        producer.join().unwrap();
        assert_eq!(last, 100_000);
    }

    #[test]
    fn test_spsc_ring_concurrent_fifo() {
        let ring = Arc::new(SpscRing::<u64, 64>::new());
        assert_eq!(ring.capacity(), 63);
        let prod_ring = Arc::clone(&ring);

        let producer = thread::spawn(move || {
            for i in 0..100_000u64 {
                while prod_ring.try_push(i).is_err() {
                    thread::yield_now();
                }
            }
        });

        let mut expected = 0u64;
        while expected < 100_000 {
            if let Some(v) = ring.try_pop() {
                assert_eq!(v, expected);
                expected += 1;
            } else {
                thread::yield_now();
            }
        }
        producer.join().unwrap();
        assert!(ring.is_empty());
    }

    #[test]
    fn test_generational_table_invalidates_stale_handles() {
        // Capacity 1 forces immediate reuse of physical slot 0 so we directly verify
        // generation bumping and stale-handle rejection on the exact same slot.
        let table = GenerationalTable::<u64, 1>::new();
        let h1 = table.insert(0xDEAD_BEEF, 1).expect("insert 1");
        assert!(h1.is_valid());
        assert_eq!(h1.index(), 0);
        assert_eq!(h1.tag(), 1);
        assert_eq!(table.get(h1), Some(0xDEAD_BEEF));
        assert!(table.insert(0x1111, 1).is_none()); // full

        assert!(table.remove(h1));
        assert_eq!(table.get(h1), None);
        assert!(!table.remove(h1)); // double-remove is a safe no-op

        // Re-inserting MUST reuse slot 0 with a strictly higher odd generation (1 -> 3).
        let h2 = table.insert(0xCAFE_BABE, 2).expect("insert 2");
        assert_eq!(h2.index(), h1.index());
        assert_eq!(h2.generation(), 3);
        assert_ne!(h1.generation(), h2.generation());
        assert_eq!(table.get(h1), None); // stale handle MUST stay invalid!
        assert_eq!(table.get(h2), Some(0xCAFE_BABE));

        table.clear();
        assert_eq!(table.get(h2), None);
    }
}
