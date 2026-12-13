//! Host textures for the textures the title places, cut from heaps that
//! stay.
//!
//! A committed texture is an allocation of the graphics kernel's on
//! Microsoft's runtime, and the title places textures by the thousand a
//! second while it streams: a capture of a drive had 171,774 of them in
//! 150 s at 0.31 ms each on the title's render thread, 72% of the time of
//! its long frames. A texture placed in a heap that
//! is there already asks the kernel for nothing.
//!
//! The heaps and their pieces are D3D12 Memory Allocator's (`d3d12ma/`,
//! built by `build.rs`), behind the functions here: heaps of [`block`]
//! bytes ([`Policy`]: 16 MiB on a card of 6.5 GiB or less, else 64 MiB) in
//! pools of the layer's, by what they may hold
//! (`d3d12ma/shim.cpp` has why the pools are the layer's and their heaps of
//! one size), and a piece taken back when the host destroys the texture
//! placed in it (the piece is the texture's private data).
//!
//! Whether a heap may be made for a texture is the budget's word
//! (`crate::cardmem::may_grow`): while the card's use with one more heap is
//! at or under the target, it may; from there a texture takes free space of
//! the heaps there are, which `crate::mips` holds free by dropping kept
//! textures. A texture that finds no room there has a heap made all the
//! same, counted: it is one the title shows. A texture larger than a heap
//! has a heap of its own, counted.
//!
//! A heap that empties is kept, up to a count (`keep_spares`, which
//! `crate::cardmem` sets by the card's room, `crate::cardmem::spare_blocks`),
//! and goes back to the driver only past it; the heap that goes then is
//! the one empty the longest, never the one that just emptied while any
//! count is kept (`d3d12ma/D3D12MemAlloc.cpp`, `OldestEmptyBlock`). A heap given back the moment
//! its last texture went was followed, seconds later, by a read of the
//! title's inside the range given back and a device removal; the title on
//! the console cuts its textures from ranges it owns, where a late read of
//! a texture gone finds old data and never faults. Kept heaps are counted
//! with the budget's line.
//!
//! A texture that takes 128 KiB or less at the default 64 KiB is placed
//! on 4 KiB instead where the host allows it and it then takes less
//! (`d3d12ma/shim.cpp` `on_4k`): the title streams tens of thousands of
//! textures smaller than 64 KiB, and at the default each takes that. They
//! have heaps of their own, so that their coming and going leaves the
//! larger textures' heaps whole spaces.
//! Counted with the budget's line (`crate::cardmem`).
//!
//! The layer lets a texture go only once the submissions that name
//! it have finished, so a piece is not taken again while the card may use
//! it. A piece holds what the texture before it held: the levels a
//! placement shows are uploaded before they are read
//! (`crate::texevents`).
//!
//! **Packing.** Where no heap may be made for a texture (the use near the
//! target), it is placed best fit (D3D12 Memory Allocator's
//! `STRATEGY_MIN_MEMORY`) in the heaps looked at fullest first
//! ([`sort_blocks`]): the free space of nearly empty heaps is taken last,
//! so those heaps can empty. A heap one shown texture holds keeps its whole
//! size from the card (Test #6: 691 MB of the heaps' free space at the 3 fps
//! wall, in heaps of 16 MiB held by a few shown textures each); with the
//! allocator's default strategy and its one-swap ordering a new texture went
//! as often into those heaps as into full ones.
//!
//! **Moving out.** A texture `crate::mips` moves out of a nearly empty heap
//! ([`evacuating`], [`Policy::compact`]) is placed only in a heap there is
//! with more bytes taken than the heap it leaves, never in a heap made for
//! it: else none is made, and the texture stays where it is.

use std::ffi::c_void;
use std::sync::OnceLock;
use std::sync::atomic::{AtomicU64, Ordering};

use windows::Win32::Graphics::Direct3D12::{D3D12_RESOURCE_DESC, D3D12_RESOURCE_STATES, ID3D12Resource};
use windows::Win32::Graphics::Dxgi::{CreateDXGIFactory2, DXGI_CREATE_FACTORY_FLAGS, IDXGIAdapter, IDXGIFactory4};
use windows::core::{HRESULT, Interface};

unsafe extern "C" {
    fn larp_d3d12ma_create(device: *mut c_void, adapter: *mut c_void, block: u64, spill_l0: i32, heaps: *mut *mut c_void) -> HRESULT;
    fn larp_d3d12ma_texture(
        heaps: *mut c_void,
        device: *mut c_void,
        desc: *const D3D12_RESOURCE_DESC,
        state: i32,
        grow: i32,
        mode: u32,
        avoid: u64,
        floor: u64,
        texture: *mut *mut c_void,
        bytes: *mut u64,
        how: *mut u32,
        saved: *mut u64,
    ) -> HRESULT;
    fn larp_d3d12ma_bytes(heaps: *mut c_void, all: *mut u64, taken: *mut u64);
    fn larp_d3d12ma_l0_bytes(heaps: *mut c_void, all: *mut u64, taken: *mut u64);
    fn larp_d3d12ma_is_l0(texture: *mut c_void) -> i32;
    fn larp_d3d12ma_blocks(heaps: *mut c_void, count: *mut u64, bytes: *mut u64, spare: *mut u64);
    fn larp_d3d12ma_spares(heaps: *mut c_void, count: u64);
    fn larp_d3d12ma_sort(heaps: *mut c_void);
    fn larp_d3d12ma_piece(texture: *mut c_void, unit: *mut u64, bytes: *mut u64, size: *mut u64) -> i32;
    fn larp_d3d12ma_live(units: *const u64, live: *mut u64, count: usize);
}

/// The size of a heap of the pools' on a card with room: textures of up to
/// this are cut from such heaps (the allocator's own default size for its
/// heaps).
pub(crate) const DEFAULT_BLOCK: u64 = 64 << 20;

/// The size of a heap of the pools' on a small card ([`SMALL_CARD`]).
///
/// A heap goes back to the system only when its last texture does, and the
/// title streams textures in and out of every heap. On a card of 6 GB, as a
/// Series S, heaps of 64 MiB held 0.7 to 1.2 GB that no texture took
/// (Test #3), and heaps of 32 MiB still 0.7 to 1.2 GB with one or two shown
/// textures in each (Test #4): what a heap one texture holds keeps from the
/// card is the heap's size. A texture larger than a heap has a heap of its
/// own, sized to it, as before.
pub(crate) const SMALL_CARD_BLOCK: u64 = 16 << 20;

/// The most dedicated memory a card has for the small card's policy to be
/// the default: 6.5 GiB, so 6 GB cards (5,920 to 6,141 MiB) and below.
pub(crate) const SMALL_CARD: u64 = 6656 << 20;

/// The most dedicated memory a card has for the 4 GB card policy to apply:
/// 4.5 GiB, covering 4 GB GPUs (e.g. RTX 3050 Ti Mobile at ~3,962 MiB).
pub(crate) const CARD_4GB: u64 = 4608 << 20;

/// The empty heaps a pool of a small card keeps while the use is at or under
/// the target, in bytes: [`crate::cardmem::SPARES_ROOM`] heaps of 64 MiB
/// would be 4 GiB a pool, more than such a card has.
pub(crate) const SMALL_CARD_ROOM_BYTES: u64 = 128 << 20;

/// The bytes a second of shown textures `crate::mips` moves out of nearly
/// empty heaps on a small card by default ([`Policy::compact`]): a heap of
/// 16 MiB a quarter or less taken holds 4 MiB at most, so this empties
/// several such heaps a second, as card copies of a few MB a frame.
pub(crate) const SMALL_CARD_COMPACT_MB: u64 = 96;

/// The most `LARP_TEXHEAP_COMPACT_MB` takes.
const COMPACT_MOST_MB: u64 = 1024;

/// [`PACK`] and [`EVACUATE`]: the shim's placement modes (`d3d12ma/shim.cpp`).
const PACK: u32 = 1;
const EVACUATE: u32 = 2;

/// How the heaps are cut, kept and given back, for the run.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Policy {
    /// The card is a small one ([`SMALL_CARD`]).
    pub(crate) small: bool,
    /// The size of a heap of the pools'.
    pub(crate) block: u64,
    /// Whether the kept mip textures that alone hold a heap are dropped
    /// first, to give that heap back, while the card's use is past the
    /// target, and those in heaps few bytes are taken of before the others
    /// (`crate::mips` `Store::trim`).
    pub(crate) release: bool,
    /// Empty heaps a pool keeps with the use past the target, and at or
    /// under it (`crate::cardmem::spare_blocks`).
    pub(crate) tight_spares: usize,
    pub(crate) room_spares: usize,
    /// Bytes a second of shown textures moved out of nearly empty heaps
    /// into fuller ones while the use is past the target (`crate::mips`
    /// `evacuate`); 0: none are moved.
    pub(crate) compact: u64,
    /// Whether read-only streamed textures spill into L0 system memory pools
    /// instead of growing L1 VRAM heaps past the card's target (enabled on
    /// 4 GB cards so full-resolution mip chains stay resident without WDDM
    /// eviction stalls).
    pub(crate) spill_l0: bool,
}

impl Default for Policy {
    /// As before the policy: a card with room.
    fn default() -> Self {
        Policy {
            small: false,
            block: DEFAULT_BLOCK,
            release: false,
            tight_spares: crate::cardmem::SPARES_TIGHT,
            room_spares: crate::cardmem::SPARES_ROOM,
            compact: 0,
            spill_l0: false,
        }
    }
}

/// The launch's word for the policy (`None`: unset or unreadable, and the
/// card decides).
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub(crate) struct Asked<'a> {
    /// `LARP_TEXHEAP_BLOCK_MB`: a power of two from 8 to 256.
    pub(crate) block_mb: Option<&'a str>,
    /// `LARP_TEXHEAP_RELEASE`: `1`/`on` or `0`/`off`.
    pub(crate) release: Option<&'a str>,
    /// `LARP_TEXHEAP_SPARES`: empty heaps a pool keeps past the target, 1 to
    /// 64 (never none: a heap given back the moment it empties may be read).
    pub(crate) spares: Option<&'a str>,
    /// `LARP_TEXHEAP_COMPACT_MB`: megabytes a second of shown textures moved
    /// out of nearly empty heaps past the target, 0 (none) to 1024.
    pub(crate) compact_mb: Option<&'a str>,
}

/// The policy for a card of `dedicated` bytes (0: not known) with what the
/// launch asked. A small card ([`SMALL_CARD`] or less) gets
/// [`SMALL_CARD_BLOCK`] heaps, the giving back, and its room's spares held
/// to [`SMALL_CARD_ROOM_BYTES`] a pool, and [`SMALL_CARD_COMPACT_MB`] a
/// second of shown textures moved out of nearly empty heaps; any other card
/// the defaults as before (nothing moved unless asked). Past the target a
/// pool keeps [`crate::cardmem::SPARES_TIGHT`] empty heaps either way.
pub(crate) fn policy_for(dedicated: u64, asked: Asked<'_>) -> Policy {
    let small = dedicated != 0 && dedicated <= SMALL_CARD;
    let is_4gb = dedicated != 0 && dedicated <= CARD_4GB;
    let default_block = if is_4gb { 8 << 20 } else if small { SMALL_CARD_BLOCK } else { DEFAULT_BLOCK };
    let block = asked
        .block_mb
        .map(str::trim)
        .and_then(|v| v.parse::<u64>().ok())
        .filter(|mb| mb.is_power_of_two() && (8..=256).contains(mb))
        .map_or(default_block, |mb| mb << 20);
    let release = match asked.release.map(str::trim) {
        Some(v) if v == "1" || v.eq_ignore_ascii_case("on") => true,
        Some(v) if v == "0" || v.eq_ignore_ascii_case("off") => false,
        _ => small,
    };
    let tight_spares = asked
        .spares
        .map(str::trim)
        .and_then(|v| v.parse::<usize>().ok())
        .filter(|n| (1..=crate::cardmem::SPARES_ROOM).contains(n))
        .unwrap_or(if is_4gb { 1 } else { crate::cardmem::SPARES_TIGHT });
    let room_budget = if is_4gb { 16 << 20 } else { SMALL_CARD_ROOM_BYTES };
    let room_spares = if small {
        ((room_budget / block) as usize).clamp(tight_spares, crate::cardmem::SPARES_ROOM)
    } else {
        crate::cardmem::SPARES_ROOM.max(tight_spares)
    };
    let default_compact = if is_4gb { 160 } else if small { SMALL_CARD_COMPACT_MB } else { 0 };
    let compact = asked
        .compact_mb
        .map(str::trim)
        .and_then(|v| v.parse::<u64>().ok())
        .filter(|mb| *mb <= COMPACT_MOST_MB)
        .unwrap_or(default_compact)
        << 20;
    Policy { small, block, release, tight_spares, room_spares, compact, spill_l0: is_4gb }
}

/// The policy chosen at the allocator's making.
static POLICY: OnceLock<Policy> = OnceLock::new();

/// The policy of the run; [`Policy::default`] before the allocator is made.
pub(crate) fn policy() -> Policy {
    POLICY.get().copied().unwrap_or_default()
}

/// The size of a heap of the pools'.
pub(crate) fn block() -> u64 {
    policy().block
}

/// Whether heaps only droppable textures hold are given back
/// ([`Policy::release`]).
pub(crate) fn release_on() -> bool {
    policy().release
}

/// The allocator and its pools (the shim's `Heaps`), kept for the run.
struct Allocator(*mut c_void);
// SAFETY: D3D12 Memory Allocator's allocator is made for use from any
// thread (its own locks).
unsafe impl Send for Allocator {}
// SAFETY: as above.
unsafe impl Sync for Allocator {}

static ALLOCATOR: OnceLock<Option<Allocator>> = OnceLock::new();

/// How many empty heaps each pool keeps, as last said by [`keep_spares`];
/// the allocator takes it at its making, which may come after the first
/// word.
static SPARES: AtomicU64 = AtomicU64::new(crate::cardmem::SPARES_TIGHT as u64);

fn allocator(host: &crate::host::Host) -> Option<&'static Allocator> {
    ALLOCATOR
        .get_or_init(|| {
            // SAFETY: plain queries and object creation; the allocator
            // holds the device and the adapter it is given.
            let made = unsafe {
                (|| -> windows::core::Result<Allocator> {
                    let adapter: IDXGIAdapter = CreateDXGIFactory2::<IDXGIFactory4>(DXGI_CREATE_FACTORY_FLAGS(0))?
                        .EnumAdapterByLuid(host.device.GetAdapterLuid())?;
                    let dedicated = adapter.GetDesc().map_or(0, |d| d.DedicatedVideoMemory as u64);
                    let policy = *POLICY.get_or_init(|| {
                        let (block_mb, release, spares, compact_mb) = (
                            std::env::var("LARP_TEXHEAP_BLOCK_MB").ok(),
                            std::env::var("LARP_TEXHEAP_RELEASE").ok(),
                            std::env::var("LARP_TEXHEAP_SPARES").ok(),
                            std::env::var("LARP_TEXHEAP_COMPACT_MB").ok(),
                        );
                        policy_for(
                            dedicated,
                            Asked {
                                block_mb: block_mb.as_deref(),
                                release: release.as_deref(),
                                spares: spares.as_deref(),
                                compact_mb: compact_mb.as_deref(),
                            },
                        )
                    });
                    tracing::info!(
                        dedicated_mb = dedicated >> 20,
                        small = policy.small,
                        spill_l0 = policy.spill_l0,
                        block_mb = policy.block >> 20,
                        release = policy.release,
                        tight_spares = policy.tight_spares,
                        room_spares = policy.room_spares,
                        compact_mb_per_s = policy.compact >> 20,
                        "placed textures: heap policy (LARP_TEXHEAP_BLOCK_MB, LARP_TEXHEAP_RELEASE, LARP_TEXHEAP_SPARES, \
                         LARP_TEXHEAP_COMPACT_MB; a card of {} MB or less: {} MB heaps, giving back, {} MB of empty \
                         heaps a pool under the target, {} MB/s of shown textures moved out of nearly empty heaps past \
                         it; a card of {} MB or less: L0 spillover for read-only streamed textures past target)",
                        SMALL_CARD >> 20,
                        SMALL_CARD_BLOCK >> 20,
                        SMALL_CARD_ROOM_BYTES >> 20,
                        SMALL_CARD_COMPACT_MB,
                        CARD_4GB >> 20
                    );
                    let mut allocator = std::ptr::null_mut();
                    larp_d3d12ma_create(host.device.as_raw(), adapter.as_raw(), policy.block, i32::from(policy.spill_l0), &mut allocator).ok()?;
                    larp_d3d12ma_spares(allocator, SPARES.load(Ordering::Relaxed));
                    Ok(Allocator(allocator))
                })()
            };
            match made {
                Ok(allocator) => {
                    tracing::info!(
                        "placed textures: host textures cut from D3D12 Memory Allocator's heaps of {} MB in the \
                         layer's pools, a heap made while the card's budget allows",
                        block() >> 20
                    );
                    Some(allocator)
                }
                Err(e) => {
                    tracing::error!(error = %e, "placed textures: no allocator for their host textures: none is made");
                    None
                }
            }
        })
        .as_ref()
}

thread_local! {
    /// While a texture is moved out of a heap on this thread
    /// ([`evacuating`]): that heap and the bytes taken in it.
    static EVACUATING: std::cell::Cell<Option<(u64, u64)>> = const { std::cell::Cell::new(None) };
}

/// Runs `f`, whose host textures placed on this thread (through
/// [`texture`]) are textures moved out of the heap `avoid`, which has
/// `floor` bytes taken: each is placed only in a heap there is with more
/// bytes taken, never in one made for it, else it is not made (module
/// comment, "Moving out").
pub(crate) fn evacuating<R>(avoid: u64, floor: u64, f: impl FnOnce() -> R) -> R {
    struct Reset(Option<(u64, u64)>);
    impl Drop for Reset {
        fn drop(&mut self) {
            EVACUATING.with(|e| e.set(self.0));
        }
    }
    let _reset = Reset(EVACUATING.with(|e| e.replace(Some((avoid, floor)))));
    f()
}

/// The shim's placement mode, `avoid` and `floor` for a texture placed now:
/// moved out of a heap ([`evacuating`]), or packed best fit where no heap
/// may be made for it (`grow` false: the use near the target).
fn placement(grow: bool, evacuating: Option<(u64, u64)>) -> (u32, u64, u64) {
    match evacuating {
        Some((avoid, floor)) => (EVACUATE, avoid, floor),
        None if !grow => (PACK, 0, 0),
        None => (0, 0, 0),
    }
}

/// A host texture of `desc` (the host's layout) in `state`, placed in a
/// piece of a heap of the allocator's (module comment: whether one may be
/// made for it). `None`, said once, if the allocator or the host refuses
/// it; a texture moved out of a heap ([`evacuating`]) that finds no room
/// is `None` with nothing said (counted by the mover).
#[track_caller]
pub(crate) fn texture(
    host: &crate::host::Host,
    desc: *const D3D12_RESOURCE_DESC,
    state: D3D12_RESOURCE_STATES,
) -> Option<ID3D12Resource> {
    let allocator = allocator(host)?;
    let mut texture = std::ptr::null_mut();
    let (mut bytes, mut how, mut saved) = (0u64, 0u32, 0u64);
    let moving = EVACUATING.with(std::cell::Cell::get);
    let grow = moving.is_none() && crate::cardmem::may_grow(block());
    let (mode, avoid, floor) = placement(grow, moving);
    if mode == PACK {
        crate::cardmem::add(crate::cardmem::PLACED_PACKED, 1);
    }
    // SAFETY: the allocator and the device are live; `desc` is a whole
    // description the caller holds; the out pointers are ours.
    let made = unsafe {
        larp_d3d12ma_texture(
            allocator.0,
            host.device.as_raw(),
            desc,
            state.0,
            grow.into(),
            mode,
            avoid,
            floor,
            &mut texture,
            &mut bytes,
            &mut how,
            &mut saved,
        )
    };
    if moving.is_some() && (made.is_err() || texture.is_null()) {
        return None;
    }
    if made.is_err() || texture.is_null() {
        static SAID: std::sync::Once = std::sync::Once::new();
        SAID.call_once(|| {
            tracing::error!(
                error = %windows::core::Error::from(made),
                bytes,
                "placed textures: a host texture could not be placed in a heap: none is made (said once)"
            );
        });
        return None;
    }
    if how & 8 != 0 {
        crate::cardmem::add(crate::cardmem::PLACED_L0, 1);
    } else {
        match how & 3 {
            1 => crate::cardmem::add(crate::cardmem::PAST_TARGET, 1),
            2 => crate::cardmem::add(crate::cardmem::OWN_HEAP, 1),
            _ => {}
        }
    }
    crate::cardmem::add(crate::cardmem::PLACED, 1);
    if how & 4 != 0 {
        crate::cardmem::add(crate::cardmem::PLACED_SMALL, 1);
        crate::cardmem::add(crate::cardmem::PLACED_SMALL_SAVED, saved);
    }
    crate::made::at("texture placed in a heap", bytes);
    // SAFETY: a reference the call gave us.
    Some(unsafe { ID3D12Resource::from_raw(texture) })
}

/// The bytes of the heaps on the card and, of them, those in pieces taken
/// (the allocator's own counts); `None` before the first texture. A piece
/// given back is free space of its heap, for the next texture: the heap
/// itself goes back to the system only when it is empty, so letting
/// textures go lowers the second figure and, as a rule, not the card's
/// memory in use.
pub(crate) fn bytes() -> Option<[u64; 2]> {
    let allocator = ALLOCATOR.get()?.as_ref()?;
    let (mut heaps, mut taken) = (0u64, 0u64);
    // SAFETY: the allocator is live for the run; the out pointers are ours.
    unsafe { larp_d3d12ma_bytes(allocator.0, &mut heaps, &mut taken) };
    Some([heaps, taken])
}

/// The bytes of the allocator's L0 spillover heaps (in system RAM) and, of
/// them, those in pieces taken; `None` before the first texture.
pub(crate) fn l0_bytes() -> Option<[u64; 2]> {
    let allocator = ALLOCATOR.get()?.as_ref()?;
    let (mut heaps, mut taken) = (0u64, 0u64);
    // SAFETY: the allocator is live for the run; the out pointers are ours.
    unsafe { larp_d3d12ma_l0_bytes(allocator.0, &mut heaps, &mut taken) };
    Some([heaps, taken])
}

/// Whether `texture` was placed in an L0 spillover heap (system RAM) rather
/// than L1 dedicated VRAM.
pub(crate) fn is_l0(texture: &ID3D12Resource) -> bool {
    if ALLOCATOR.get().and_then(Option::as_ref).is_none() {
        return false;
    }
    // SAFETY: a live resource; the shim reads the resource's private data only.
    unsafe { larp_d3d12ma_is_l0(texture.as_raw()) != 0 }
}

/// The pools' heaps, their count and bytes, the bytes of all the
/// allocator's heaps (the rest are heaps of one texture), and how many of
/// the pools' heaps are empty and kept; `None` before the first texture. A
/// pass over the heaps: for a line, not a frame.
pub(crate) fn blocks() -> Option<[u64; 4]> {
    let allocator = ALLOCATOR.get()?.as_ref()?;
    let (mut count, mut pooled, mut spare, mut all, mut taken) = (0u64, 0u64, 0u64, 0u64, 0u64);
    // SAFETY: the allocator is live for the run; the out pointers are ours.
    unsafe {
        larp_d3d12ma_blocks(allocator.0, &mut count, &mut pooled, &mut spare);
        larp_d3d12ma_bytes(allocator.0, &mut all, &mut taken);
    }
    Some([count, pooled, all, spare])
}

/// Says how many empty heaps each of the pools keeps; the empty ones past
/// it go back to the driver now, and the allocator gives back no heap of
/// the pools that empties while there are no more than that. The number is
/// `crate::cardmem::spare_blocks`'s. Said once a frame, and passed on to
/// the pools only when it changes: their locks are not taken every frame.
pub(crate) fn keep_spares(count: usize) {
    if SPARES.swap(count as u64, Ordering::Relaxed) == count as u64 {
        return;
    }
    let Some(allocator) = ALLOCATOR.get().and_then(Option::as_ref) else { return };
    // SAFETY: the allocator is live for the run.
    unsafe { larp_d3d12ma_spares(allocator.0, count as u64) };
}

/// The pools' heaps are looked at fullest first from now on (the shim's
/// `larp_d3d12ma_sort`): the order a new texture's best fit and a moved
/// texture go by. A pass over the heaps under the pools' locks: asked now
/// and then past the target (`crate::mips` `evacuate`), not per texture.
pub(crate) fn sort_blocks() {
    let Some(allocator) = ALLOCATOR.get().and_then(Option::as_ref) else { return };
    // SAFETY: the allocator is live for the run.
    unsafe { larp_d3d12ma_sort(allocator.0) };
}

/// Where a placed texture's memory lies ([`piece_of`]).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Piece {
    /// Its heap (the heap's address): it goes back to the system with its
    /// last piece, past the spares.
    pub(crate) unit: u64,
    /// The piece's bytes, and the heap's.
    pub(crate) bytes: u64,
    pub(crate) size: u64,
}

/// A texture these heaps placed: where its memory lies. `None` for a
/// texture placed otherwise, or before the allocator is made.
pub(crate) fn piece_of(texture: &ID3D12Resource) -> Option<Piece> {
    ALLOCATOR.get()?.as_ref()?;
    let (mut unit, mut bytes, mut size) = (0u64, 0u64, 0u64);
    // SAFETY: a live resource; the out pointers are ours. The shim reads
    // the resource's private data only.
    let found = unsafe { larp_d3d12ma_piece(texture.as_raw(), &mut unit, &mut bytes, &mut size) };
    (found != 0 && unit != 0).then_some(Piece { unit, bytes, size })
}

/// The bytes taken now in each of `units` (0: none, the heap has gone or
/// goes), into `live`, which has their length.
pub(crate) fn live(units: &[u64], live: &mut [u64]) {
    assert_eq!(units.len(), live.len());
    if ALLOCATOR.get().and_then(Option::as_ref).is_none() {
        live.fill(0);
        return;
    }
    // SAFETY: both slices have `units.len()` elements.
    unsafe { larp_d3d12ma_live(units.as_ptr(), live.as_mut_ptr(), units.len()) };
}

#[cfg(test)]
mod policy_tests {
    use super::*;
    use crate::cardmem::{SPARES_ROOM, SPARES_TIGHT};

    const MIB: u64 = 1 << 20;
    /// The RTX 4050 Laptop's dedicated memory as DXGI reports it.
    const RTX_4050_LAPTOP: u64 = 5920 * MIB;

    fn ask<'a>(block_mb: Option<&'a str>, release: Option<&'a str>, spares: Option<&'a str>) -> Asked<'a> {
        Asked { block_mb, release, spares, compact_mb: None }
    }

    fn compact(dedicated: u64, value: Option<&str>) -> u64 {
        policy_for(dedicated, Asked { compact_mb: value, ..Asked::default() }).compact >> 20
    }

    #[test]
    fn a_6_gb_card_gets_16_mib_heaps_the_giving_back_and_bounded_spares() {
        for dedicated in [RTX_4050_LAPTOP, 6141 * MIB, SMALL_CARD] {
            let p = policy_for(dedicated, Asked::default());
            assert!(p.small, "{dedicated}");
            assert!(!p.spill_l0, "{dedicated}");
            assert_eq!(p.block, 16 * MIB);
            assert!(p.release);
            assert_eq!(p.tight_spares, SPARES_TIGHT);
            assert_eq!(p.tight_spares, 2);
            // 128 MiB of empty heaps a pool under the target: 8 of 16 MiB.
            assert_eq!(p.room_spares, 8);
            // Shown textures moved out of nearly empty heaps past the target.
            assert_eq!(p.compact, SMALL_CARD_COMPACT_MB << 20);
        }
    }

    #[test]
    fn a_4_gb_card_gets_8_mib_heaps_l0_spillover_and_tight_spares() {
        // RTX 3050 Ti Mobile (~3,962 MiB) and nominal 4 GiB / 4.5 GiB gate.
        for dedicated in [3962 * MIB, 4096 * MIB, CARD_4GB] {
            let p = policy_for(dedicated, Asked::default());
            assert!(p.small, "{dedicated}");
            assert!(p.spill_l0, "{dedicated}");
            assert_eq!(p.block, 8 * MIB);
            assert!(p.release);
            assert_eq!(p.tight_spares, 1);
            assert_eq!(p.room_spares, 2);
            assert_eq!(p.compact, 160 * MIB);
        }
    }

    #[test]
    fn moving_out_is_on_by_default_on_a_small_card_only_and_the_launch_says_its_rate() {
        assert_eq!(compact(RTX_4050_LAPTOP, None), 96);
        assert!((64..=128).contains(&SMALL_CARD_COMPACT_MB));
        assert_eq!(compact(8188 * MIB, None), 0);
        assert_eq!(compact(0, None), 0);
        assert_eq!(compact(RTX_4050_LAPTOP, Some("0")), 0, "LARP_TEXHEAP_COMPACT_MB=0 opts out");
        assert_eq!(compact(RTX_4050_LAPTOP, Some(" 128 ")), 128);
        assert_eq!(compact(8188 * MIB, Some("64")), 64, "a larger card moves only when asked");
        assert_eq!(compact(RTX_4050_LAPTOP, Some("1024")), 1024);
        for bad in ["1025", "fast", "-1", ""] {
            assert_eq!(compact(RTX_4050_LAPTOP, Some(bad)), 96, "{bad:?}");
        }
    }

    #[test]
    fn a_texture_is_packed_where_no_heap_may_be_made_and_a_moved_one_is_placed_uphill_only() {
        assert_eq!(placement(true, None), (0, 0, 0));
        assert_eq!(placement(false, None), (PACK, 0, 0));
        // Moving out wins over packing, with the heap it leaves and its bytes.
        assert_eq!(placement(false, Some((0xabc0, 3 * MIB))), (EVACUATE, 0xabc0, 3 * MIB));
        assert_eq!(placement(true, Some((0xabc0, 0))), (EVACUATE, 0xabc0, 0));
    }

    #[test]
    fn evacuating_is_scoped_to_the_call_and_nests() {
        assert_eq!(EVACUATING.with(std::cell::Cell::get), None);
        let seen = evacuating(1, 2, || {
            let outer = EVACUATING.with(std::cell::Cell::get);
            let inner = evacuating(3, 4, || EVACUATING.with(std::cell::Cell::get));
            (outer, inner, EVACUATING.with(std::cell::Cell::get))
        });
        assert_eq!(seen, (Some((1, 2)), Some((3, 4)), Some((1, 2))));
        assert_eq!(EVACUATING.with(std::cell::Cell::get), None);
        // Reset on unwinding too.
        let _ = std::panic::catch_unwind(|| evacuating(5, 6, || panic!("moved")));
        assert_eq!(EVACUATING.with(std::cell::Cell::get), None);
    }

    #[test]
    fn a_card_with_room_or_unknown_keeps_the_defaults() {
        for dedicated in [SMALL_CARD + 1, 8188 * MIB, 24 * 1024 * MIB, 0] {
            assert_eq!(policy_for(dedicated, Asked::default()), Policy::default(), "{dedicated}");
        }
        assert_eq!(Policy::default().block, 64 * MIB);
        assert_eq!(Policy::default().room_spares, SPARES_ROOM);
    }

    #[test]
    fn the_launch_overrides_each_part() {
        let p = policy_for(RTX_4050_LAPTOP, ask(Some(" 32 "), Some("off"), Some("4")));
        assert_eq!((p.block, p.release, p.tight_spares, p.room_spares), (32 * MIB, false, 4, 4));
        let p = policy_for(8188 * MIB, ask(Some("16"), Some("1"), None));
        assert_eq!((p.small, p.block, p.release, p.room_spares), (false, 16 * MIB, true, SPARES_ROOM));
        // Spares past the target are never fewer than one, nor room spares
        // fewer than those.
        let p = policy_for(RTX_4050_LAPTOP, ask(Some("64"), None, Some("6")));
        assert_eq!((p.tight_spares, p.room_spares), (6, 6));
    }

    #[test]
    fn unreadable_values_are_ignored() {
        for bad in ["", "48", "4", "512", "lots", "-16"] {
            assert_eq!(policy_for(RTX_4050_LAPTOP, ask(Some(bad), None, None)).block, 16 * MIB, "{bad:?}");
        }
        assert!(policy_for(RTX_4050_LAPTOP, ask(None, Some("maybe"), None)).release);
        for bad in ["0", "65", "none", "-1"] {
            assert_eq!(policy_for(RTX_4050_LAPTOP, ask(None, None, Some(bad))).tight_spares, SPARES_TIGHT, "{bad:?}");
        }
    }
}
