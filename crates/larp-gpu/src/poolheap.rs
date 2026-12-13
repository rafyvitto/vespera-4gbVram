//! The title's alias pool on the host: its resources' host copies share
//! memory where the title has them share physical pages.
//!
//! The title's render targets, the other textures its passes write and its
//! pass-lifetime buffers lie in one reservation, the alias pool, whose
//! address pages show few physical pages: resources whose passes do not
//! overlap are given the same pages.
//! A drive as a Series S had 1,739 MiB of addresses over 360 MiB of pages.
//! A host copy of memory of its own for each resource holds what the
//! addresses come to, not what the pages do: 1,072 MiB for the 530
//! resources used in one run, 1,645 for all 644.
//!
//! Here the pool's resources are placed in one heap, and two of them
//! overlap in it only if the title has them share a physical page. That
//! restriction is what makes the title's own records enough: the title
//! takes a resource into use by a barrier from the undefined layout, with
//! the discard flag or a clear behind it for a texture, and at that barrier
//! puts every resource that shares a page with it back to undefined
//! (`crate::barriers` passes them unchanged), which is what D3D12 asks of
//! resources that share memory. Two resources the title does not have
//! share get no such barriers between them, however far apart their passes
//! are, so they never overlap here. The title's pages cannot be followed
//! page by page: it gives a resource pages that are not next to each
//! other, and a placed resource is one range of its heap. So the layer
//! packs them itself under the restriction, which came to 387 MiB for
//! those 530 resources and 476 for the 644.
//!
//! **The members** are the title's objects at addresses in the pool
//! ([`member`], at `crate::resource` `create_at_address`; [`gone`] at their
//! end). The title places the pool and creates every object of it before
//! any is used, at start-up and again at a frame reset, where it frees the
//! reservation and takes a new one.
//!
//! **The layout** of a reservation is made at the first host copy asked
//! for in it ([`texture`], [`buffer`]): each member's size and alignment
//! from the device, the physical pages under it from `larp_hle`
//! (`crate::regions::pool_pages`), the members packed largest first at the
//! lowest offset where everything they would overlap shares a page with
//! them, and a heap of what that comes to. A host whose heaps hold one kind
//! of resource gets a heap for targets, one for other textures and one for
//! buffers. A member made after the layout, or whose description is not
//! the one laid out, gets memory of its own as before (counted).
//!
//! A placed resource holds its heap (private data), so a layout whose
//! reservation the title freed is dropped here and its heap goes with the
//! last resource in it.
//!
//! Sharing is for a card that has no room for a host copy each
//! (`crate::cardmem::share_pool`); with room, nothing here is used.
//!
//! Lock order: [`STATE`] is taken under a texture's own lock
//! (`crate::resource` `hosted`); a buffer's copy asks for its place with no
//! lock of `crate::shadow`'s held. Under it only the reservations' lock
//! (`crate::regions`) is taken, and `larp_hle`'s table of pages is
//! asked without waiting for it. A place is fixed per member and nothing
//! is reserved by asking: a copy made and let go unused (another thread's
//! was stored first) leaves nothing behind.

use std::collections::{BTreeMap, HashMap};
use std::sync::Mutex;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};

use windows::Win32::Graphics::Direct3D12::{
    D3D12_FEATURE_D3D12_OPTIONS, D3D12_FEATURE_DATA_D3D12_OPTIONS, D3D12_HEAP_DESC, D3D12_HEAP_FLAG_ALLOW_ONLY_BUFFERS,
    D3D12_HEAP_FLAG_ALLOW_ONLY_NON_RT_DS_TEXTURES, D3D12_HEAP_FLAG_ALLOW_ONLY_RT_DS_TEXTURES, D3D12_HEAP_FLAG_NONE,
    D3D12_CPU_PAGE_PROPERTY_NOT_AVAILABLE, D3D12_HEAP_FLAGS, D3D12_HEAP_PROPERTIES, D3D12_HEAP_TYPE_CUSTOM, D3D12_HEAP_TYPE_DEFAULT, D3D12_MEMORY_POOL_L0, D3D12_RESOURCE_DESC, D3D12_RESOURCE_DIMENSION_BUFFER,
    D3D12_RESOURCE_FLAG_ALLOW_DEPTH_STENCIL, D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET, D3D12_RESOURCE_HEAP_TIER_2, ID3D12Heap,
    ID3D12Resource,
};

const PAGE: usize = 64 << 10;

/// A title object at an address of the pool.
struct Member {
    /// The object (several may be made at one address; the last is the
    /// member).
    object: usize,
    /// The end of its title memory.
    end: usize,
    /// Its host copy's description (a buffer's: its bytes on 64 KiB), and
    /// the formats a texture's host copy is made castable to
    /// (`crate::formatviews::casts_for`).
    desc: D3D12_RESOURCE_DESC,
    casts: Box<[u32]>,
}

/// Where a member's host copy lies.
struct Place {
    heap: usize,
    offset: u64,
    desc: D3D12_RESOURCE_DESC,
}

/// A reservation's layout.
struct Layout {
    range: (usize, usize),
    /// Which placement of the pool it is of
    /// (`crate::regions::pool_placements`).
    placement: u64,
    heaps: Vec<ID3D12Heap>,
    places: HashMap<usize, Place>,
    /// Host copies placed in its heaps so far: textures, buffers.
    placed: [u64; 2],
}

#[derive(Default)]
struct State {
    /// By address.
    members: BTreeMap<usize, Member>,
    layouts: Vec<Layout>,
    /// Reservations (with their placement) no heap could be made for: not
    /// tried again.
    refused: Vec<(usize, usize, u64)>,
    /// The heaps of layouts dropped ([`place`]) that something placed in
    /// them still held at the last look ([`earlier`]).
    earlier: Vec<Earlier>,
}
// SAFETY: D3D12 objects are free-threaded.
unsafe impl Send for State {}

/// A heap of a dropped layout, watched until nothing but this holds it: a
/// heap of the pool goes with the last resource placed in it, so one held
/// past its placement is the card's memory of a frame reset ago. Seen: a 6
/// GB card's pool at 499, 1011 and 1545 MB after two resets (2026-12-10).
struct Earlier {
    heap: ID3D12Heap,
    placement: u64,
    bytes: u64,
    /// What its layout placed in it: textures, buffers.
    placed: [u64; 2],
}

static STATE: Mutex<Option<State>> = Mutex::new(None);

fn state() -> std::sync::MutexGuard<'static, Option<State>> {
    STATE.lock().unwrap_or_else(|e| e.into_inner())
}

// Since the start.
const LAID_OUT: usize = 0;
const PLACED_TEXTURES: usize = 1;
const PLACED_BUFFERS: usize = 2;
/// A host copy asked for at a pool address that the layout does not have
/// (made after it), and one whose description is not the one laid out.
const LATE: usize = 3;
const UNLIKE: usize = 4;
/// The pages could not be asked without waiting; a heap was refused; a
/// placement was refused (the caller then makes the copy on its own).
const BUSY: usize = 5;
const NO_HEAP: usize = 6;
const REFUSED: usize = 7;
const COUNTS: usize = 8;
static COUNT: [AtomicU64; COUNTS] = [const { AtomicU64::new(0) }; COUNTS];
/// Of the layout made last: members, the bytes of a host copy each, the
/// heaps' bytes.
static LAST: [AtomicU64; 3] = [const { AtomicU64::new(0) }; 3];

/// The title made `object`, of host description `desc`, at `[address,
/// end)` (a buffer's: its bytes on 64 KiB): a member, if the address is in
/// the pool.
/// `casts`: the formats a texture's host copy is made castable to.
pub(crate) fn member(object: usize, address: usize, end: usize, desc: D3D12_RESOURCE_DESC, casts: Box<[u32]>) {
    if crate::regions::pool_range_of(address).is_none() {
        return;
    }
    state().get_or_insert_with(State::default).members.insert(address, Member { object, end, desc, casts });
}

/// `object` at `address` ended.
pub(crate) fn gone(object: usize, address: usize) {
    let mut g = state();
    let Some(s) = g.as_mut() else { return };
    if s.members.get(&address).is_some_and(|m| m.object == object) {
        s.members.remove(&address);
    }
}

/// Where the host copy of the texture at `address`, of host description
/// `desc`, is placed: the heap and the offset. `None`: it is made with
/// memory of its own.
pub(crate) fn texture(address: usize, desc: &D3D12_RESOURCE_DESC) -> Option<(ID3D12Heap, u64)> {
    let found = place(address, desc, 0);
    if found.is_some() {
        COUNT[PLACED_TEXTURES].fetch_add(1, Relaxed);
    }
    found
}

/// As [`texture`], for the host copy of the buffer at `address` of `size`
/// bytes (on 64 KiB).
pub(crate) fn buffer(address: usize, size: u64) -> Option<(ID3D12Heap, u64)> {
    let found = place(address, &buffer_desc(size), 1);
    if found.is_some() {
        COUNT[PLACED_BUFFERS].fetch_add(1, Relaxed);
    }
    found
}

/// A placement the host refused: the caller made the copy on its own.
pub(crate) fn refused() {
    COUNT[REFUSED].fetch_add(1, Relaxed);
}

/// `resource`, placed in `heap`, holds it until the host destroys it.
/// `false` where it cannot be made to (said once): the caller lets the
/// resource go and makes the copy on its own.
/// The private data a placed resource holds its heap by ([`hold`]).
// {8E0B2F64-6C1D-4E57-9A33-51D0C7A4E2B9}
const KEY: windows::core::GUID = windows::core::GUID::from_u128(0x8e0b2f64_6c1d_4e57_9a33_51d0c7a4e2b9);

pub(crate) fn hold(resource: &ID3D12Resource, heap: &ID3D12Heap) -> bool {
    // SAFETY: a plain call on a live object; the host takes a reference of
    // its own to the heap and releases it when it destroys the resource.
    match unsafe { resource.SetPrivateDataInterface(&KEY, heap) } {
        Ok(()) => {
            note_held(resource, heap);
            true
        }
        Err(e) => {
            static SAID: std::sync::Once = std::sync::Once::new();
            SAID.call_once(|| tracing::warn!(error = %e, "alias pool: a resource placed in its heap could not be made to hold the heap: made on its own (said once)"));
            false
        }
    }
}

/// A host copy placed in a heap of the pool, alive on our side: its
/// texture (`crate::resource` `HostTexture`) or buffer copy
/// (`crate::shadow`) keeps one until it drops. With [`earlier`]: what still
/// holds a heap of a placement before this one is ours or a reference held
/// elsewhere (the memory line names both).
pub(crate) struct Holder {
    id: u64,
}

impl Drop for Holder {
    fn drop(&mut self) {
        HOLDERS.lock().unwrap_or_else(|e| e.into_inner()).remove(&self.id);
    }
}

/// The holders alive, by id: the placement of their heap, kind (0 a
/// texture, 1 a buffer) and what they are.
static HOLDERS: Mutex<BTreeMap<u64, (u64, usize, String)>> = Mutex::new(BTreeMap::new());

/// Resources [`hold`] made hold a heap of a layout, not yet taken by
/// [`holder`]: the resource (its address) and the layout's placement.
static JUST_HELD: Mutex<Vec<(usize, u64)>> = Mutex::new(Vec::new());

fn note_held(resource: &ID3D12Resource, heap: &ID3D12Heap) {
    use windows::core::Interface;
    let placement = state().as_ref().and_then(|s| {
        s.layouts.iter().find(|l| l.heaps.iter().any(|h| h.as_raw() == heap.as_raw())).map(|l| l.placement)
    });
    if let Some(placement) = placement {
        let mut just = JUST_HELD.lock().unwrap_or_else(|e| e.into_inner());
        just.retain(|j| j.0 != resource.as_raw() as usize);
        // (Bounded: one is taken right after it is noted.)
        if just.len() >= 64 {
            just.remove(0);
        }
        just.push((resource.as_raw() as usize, placement));
    }
}

/// The holder for `resource` if [`hold`] just made it hold a heap of the
/// pool's layouts (`None` for a heap of `crate::ownedslab`'s, or one made
/// on its own). `kind`: 0 a texture, 1 a buffer.
pub(crate) fn holder(resource: &ID3D12Resource, kind: usize, what: impl FnOnce() -> String) -> Option<Holder> {
    use windows::core::Interface;
    let placement = {
        let mut just = JUST_HELD.lock().unwrap_or_else(|e| e.into_inner());
        let at = just.iter().position(|j| j.0 == resource.as_raw() as usize)?;
        just.remove(at).1
    };
    Some(register(placement, kind, what()))
}

fn register(placement: u64, kind: usize, what: String) -> Holder {
    static NEXT: AtomicU64 = AtomicU64::new(1);
    let id = NEXT.fetch_add(1, Relaxed);
    HOLDERS.lock().unwrap_or_else(|e| e.into_inner()).insert(id, (placement, kind, what));
    Holder { id }
}

/// Of the holders alive whose heap is of `placement`: textures, buffers
/// and the first few named.
fn holders_of(placement: u64) -> ([u64; 2], Vec<String>) {
    let holders = HOLDERS.lock().unwrap_or_else(|e| e.into_inner());
    let mut n = [0u64; 2];
    let mut named = Vec::new();
    for (p, kind, what) in holders.values() {
        if *p == placement {
            n[*kind] += 1;
            if named.len() < 6 {
                named.push(what.clone());
            }
        }
    }
    (n, named)
}

/// The description of a host buffer of `size` bytes, as
/// `Host::uav_buffer_from` makes it.
pub(crate) fn buffer_desc(size: u64) -> D3D12_RESOURCE_DESC {
    use windows::Win32::Graphics::Direct3D12::{D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_TEXTURE_LAYOUT_ROW_MAJOR};
    use windows::Win32::Graphics::Dxgi::Common::DXGI_SAMPLE_DESC;
    D3D12_RESOURCE_DESC {
        Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
        Width: size.max(1),
        Height: 1,
        DepthOrArraySize: 1,
        MipLevels: 1,
        SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
        Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
        Flags: D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
        ..Default::default()
    }
}

fn same(a: &D3D12_RESOURCE_DESC, b: &D3D12_RESOURCE_DESC) -> bool {
    (a.Dimension, a.Width, a.Height, a.DepthOrArraySize, a.MipLevels, a.Format, a.SampleDesc.Count, a.SampleDesc.Quality, a.Flags)
        == (b.Dimension, b.Width, b.Height, b.DepthOrArraySize, b.MipLevels, b.Format, b.SampleDesc.Count, b.SampleDesc.Quality, b.Flags)
}

/// `kind`: 0 a texture, 1 a buffer (for [`Layout::placed`]).
fn place(address: usize, desc: &D3D12_RESOURCE_DESC, kind: usize) -> Option<(ID3D12Heap, u64)> {
    let range = crate::regions::pool_range_of(address)?;
    if !crate::cardmem::share_pool() {
        return None;
    }
    let placement = crate::regions::pool_placements();
    let mut g = state();
    let s = g.as_mut()?;
    if !s.layouts.iter().any(|l| l.range == range && l.placement == placement) {
        // The layouts of placements before this one go, and of reservations
        // the title freed: their heaps stay with what is still placed in
        // them (watched: [`earlier`]).
        let live = crate::regions::pool_ranges();
        let (kept, gone): (Vec<Layout>, Vec<Layout>) =
            std::mem::take(&mut s.layouts).into_iter().partition(|l| l.placement == placement && live.contains(&l.range));
        s.layouts = kept;
        for l in gone {
            for heap in l.heaps {
                // SAFETY: a plain query of a live heap.
                let bytes = unsafe { heap.GetDesc() }.SizeInBytes;
                s.earlier.push(Earlier { heap, placement: l.placement, bytes, placed: l.placed });
            }
        }
        s.refused.retain(|r| r.2 == placement && live.contains(&(r.0, r.1)));
        if s.refused.contains(&(range.0, range.1, placement)) {
            return None;
        }
        match lay_out(&s.members, range, placement) {
            Ok(layout) => s.layouts.push(layout),
            Err(Why::Busy) => {
                COUNT[BUSY].fetch_add(1, Relaxed);
                return None;
            }
            Err(Why::NoHeap) => {
                COUNT[NO_HEAP].fetch_add(1, Relaxed);
                s.refused.push((range.0, range.1, placement));
                return None;
            }
        }
    }
    let layout = s.layouts.iter_mut().find(|l| l.range == range && l.placement == placement)?;
    let Some(place) = layout.places.get(&address) else {
        COUNT[LATE].fetch_add(1, Relaxed);
        return None;
    };
    if !same(&place.desc, desc) {
        COUNT[UNLIKE].fetch_add(1, Relaxed);
        return None;
    }
    let found = (layout.heaps[place.heap].clone(), place.offset);
    layout.placed[kind] += 1;
    Some(found)
}

/// Lets go of the heaps of dropped layouts nothing placed in them holds any
/// more (once a second: `crate::host` `sweep`), so that watching them keeps
/// none much past its last resource.
pub(crate) fn let_go_earlier() {
    let away: Vec<usize> = {
        let mut g = state();
        let Some(s) = g.as_mut() else { return };
        s.earlier.retain(|e| crate::host::references(&e.heap) > 1);
        s.earlier.iter().filter_map(|e| identity(&e.heap)).collect()
    };
    if away.is_empty() {
        return;
    }
    // At most every 5 s while a heap of an earlier placement is held: the
    // look goes through every slot of the title's view heaps.
    static LAST: std::sync::Mutex<Option<std::time::Instant>> = std::sync::Mutex::new(None);
    {
        let mut last = LAST.lock().unwrap_or_else(|e| e.into_inner());
        if last.is_some_and(|t| t.elapsed() < std::time::Duration::from_secs(5)) {
            return;
        }
        *last = Some(std::time::Instant::now());
    }
    let (slots, resources) =
        crate::descriptor::host::let_go_stale(&|r: &ID3D12Resource| heap_of(r).is_some_and(|h| away.contains(&h)));
    if slots > 0 {
        STALE[0].fetch_add(slots, Relaxed);
        STALE[1].fetch_add(resources, Relaxed);
        tracing::info!(
            slots,
            resources,
            "alias pool: slots of the title's view heaps whose views had ended still showed copies in heaps of \
             earlier placements: made null, so those copies and their heaps can go"
        );
    }
}

/// Since the start: the title's view slots [`let_go_earlier`] made null,
/// and the resources they kept.
static STALE: [AtomicU64; 2] = [const { AtomicU64::new(0) }; 2];

/// `object`'s identity: its `IUnknown` (the same for every interface of
/// one object).
fn identity(object: &impl windows::core::Interface) -> Option<usize> {
    use windows::core::Interface;
    object.cast::<windows::core::IUnknown>().ok().map(|u| u.as_raw() as usize)
}

/// The identity of the heap a placed resource holds ([`hold`]), if any.
fn heap_of(resource: &ID3D12Resource) -> Option<usize> {
    use windows::core::Interface;
    let mut size = size_of::<*mut std::ffi::c_void>() as u32;
    let mut raw: *mut std::ffi::c_void = std::ptr::null_mut();
    // SAFETY: a pointer-sized buffer; data set as an interface comes back
    // as its pointer with a reference taken, released below.
    unsafe { resource.GetPrivateData(&KEY, &mut size, Some((&raw mut raw).cast())) }.ok()?;
    if raw.is_null() || size as usize != size_of::<*mut std::ffi::c_void>() {
        return None;
    }
    // SAFETY: the interface pointer just returned, with its reference.
    let unknown = unsafe { windows::core::IUnknown::from_raw(raw) };
    identity(&unknown)
}

/// The heaps of dropped layouts that something placed in them still holds:
/// those nothing else holds any more are let go here (each holder is one
/// reference: [`hold`]). Returns, for the memory line, how many are held,
/// their bytes and, for each, its placement, holders and what its layout
/// placed; nothing when none is.
pub(crate) fn earlier() -> Option<String> {
    let mut g = state();
    let s = g.as_mut()?;
    // The count less this table's own reference.
    s.earlier.retain(|e| crate::host::references(&e.heap) > 1);
    if s.earlier.is_empty() {
        return None;
    }
    let bytes: u64 = s.earlier.iter().map(|e| e.bytes).sum();
    let each: Vec<String> = s
        .earlier
        .iter()
        .map(|e| {
            let (ours, named) = holders_of(e.placement);
            format!(
                "placement {} {} MB held by {} (its layout placed {} textures, {} buffers; of the holders, our textures \
                 alive {} and buffer copies {}{})",
                e.placement,
                e.bytes >> 20,
                crate::host::references(&e.heap) - 1,
                e.placed[0],
                e.placed[1],
                ours[0],
                ours[1],
                if named.is_empty() { String::new() } else { format!(": {}", named.join(", ")) }
            )
        })
        .collect();
    Some(format!(
        "{} heap(s) of earlier placements still held, {} MB: {}; textures kept for the run at the pool's addresses \
         {} (with a host copy {}); view slots made null so far {} (keeping {} resources)",
        s.earlier.len(),
        bytes >> 20,
        each.join("; "),
        crate::resource::placed_in_pool()[0],
        crate::resource::placed_in_pool()[1],
        STALE[0].load(Relaxed),
        STALE[1].load(Relaxed),
    ))
}

enum Why {
    Busy,
    NoHeap,
}

/// Which heap a resource of `desc` goes in on a host whose heaps hold one
/// kind: targets, other textures, buffers.
fn kind(desc: &D3D12_RESOURCE_DESC) -> usize {
    if desc.Dimension == D3D12_RESOURCE_DIMENSION_BUFFER {
        2
    } else if (desc.Flags & (D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET | D3D12_RESOURCE_FLAG_ALLOW_DEPTH_STENCIL)).0 != 0 {
        0
    } else {
        1
    }
}

/// The layout of reservation `range`, the pool's `placement`th, for
/// `members` (module comment).
fn lay_out(members: &BTreeMap<usize, Member>, range: (usize, usize), placement: u64) -> Result<Layout, Why> {
    let host = crate::host::host().ok_or(Why::NoHeap)?;
    let pages = crate::regions::pool_pages(range.0, range.1).ok_or(Why::Busy)?;
    // (The pages come in address order.)
    let under = |from: usize, to: usize| {
        let first = pages.partition_point(|p| p.0 < from & !(PAGE - 1));
        pages[first..].iter().take_while(move |p| p.0 < to).map(|p| p.1)
    };
    struct One {
        address: usize,
        desc: D3D12_RESOURCE_DESC,
        size: u64,
        alignment: u64,
        heap: usize,
    }
    let mut options = D3D12_FEATURE_DATA_D3D12_OPTIONS::default();
    // Split Tier-2 alias pool heaps into RT/DS (VRAM) vs non-RT/DS (L0 RAM)
    // only on 4 GB cards or when LARP_VRAM_BUDGET_MB explicitly asks for <= 3500 MB.
    let split_for_4gb = match std::env::var("LARP_VRAM_BUDGET_MB")
        .ok()
        .and_then(|v| v.trim().parse::<u64>().ok())
    {
        Some(mb) => mb <= 3500,
        None => crate::cardmem::is_4gb_card(),
    };
    let one_heap = !split_for_4gb
        && unsafe {
            host.device.CheckFeatureSupport(
                D3D12_FEATURE_D3D12_OPTIONS,
                (&raw mut options).cast(),
                size_of::<D3D12_FEATURE_DATA_D3D12_OPTIONS>() as u32,
            )
        }
        .is_ok()
        && options.ResourceHeapTier.0 >= D3D12_RESOURCE_HEAP_TIER_2.0;
    let mut ones: Vec<One> = Vec::new();
    let mut by_page: HashMap<[usize; 2], Vec<usize>> = HashMap::new();
    for (&address, m) in members.range(range.0..range.1) {
        // One the title gave no pages has no memory of the pool's.
        let mut any = false;
        for page in under(address, m.end) {
            by_page.entry(page).or_default().push(ones.len());
            any = true;
        }
        if !any {
            continue;
        }
        let (size, alignment) = if m.desc.Dimension == D3D12_RESOURCE_DIMENSION_BUFFER {
            (m.desc.Width.next_multiple_of(PAGE as u64), PAGE as u64)
        } else {
            // SAFETY: a plain query on a live device.
            let info = unsafe { host.device.GetResourceAllocationInfo(0, &[m.desc]) };
            if info.SizeInBytes == u64::MAX || info.Alignment == 0 {
                by_page.values_mut().for_each(|v| v.retain(|&i| i != ones.len()));
                continue;
            }
            // What it takes made castable, where the host says: no less
            // than that.
            let castable = castable_info(host, &m.desc, &m.casts);
            (
                info.SizeInBytes.max(castable.map_or(0, |c| c.0)),
                info.Alignment.max(castable.map_or(0, |c| c.1)).max(PAGE as u64),
            )
        };
        ones.push(One { address, desc: m.desc, size, alignment, heap: if one_heap { 0 } else { kind(&m.desc) } });
    }
    let mut shares: Vec<Vec<bool>> = vec![vec![false; ones.len()]; ones.len()];
    for there in by_page.values() {
        for &i in there {
            for &j in there {
                shares[i][j] = i != j;
            }
        }
    }
    // Largest first, each at the lowest offset (0, or the end of one
    // placed) where everything placed that it would overlap shares a page
    // with it.
    let mut order: Vec<usize> = (0..ones.len()).collect();
    order.sort_by_key(|&i| (std::cmp::Reverse(ones[i].size), ones[i].address));
    let heaps_n = if one_heap { 1 } else { 3 };
    let mut placed: Vec<Vec<(u64, u64, usize)>> = vec![Vec::new(); heaps_n];
    let mut ends: Vec<Vec<u64>> = vec![vec![0]; heaps_n];
    let mut offsets = vec![0u64; ones.len()];
    for &i in &order {
        let one = &ones[i];
        let there = &mut placed[one.heap];
        let at = ends[one.heap]
            .iter()
            .map(|&end| end.next_multiple_of(one.alignment))
            .find(|&at| there.iter().all(|&(from, to, j)| to <= at || from >= at + one.size || shares[i][j]))
            .unwrap_or(0);
        offsets[i] = at;
        there.push((at, at + one.size, i));
        let end = at + one.size;
        let ends = &mut ends[one.heap];
        if let Err(spot) = ends.binary_search(&end) {
            ends.insert(spot, end);
        }
    }
    let flags: [D3D12_HEAP_FLAGS; 3] = if one_heap {
        [D3D12_HEAP_FLAG_NONE; 3]
    } else {
        [D3D12_HEAP_FLAG_ALLOW_ONLY_RT_DS_TEXTURES, D3D12_HEAP_FLAG_ALLOW_ONLY_NON_RT_DS_TEXTURES, D3D12_HEAP_FLAG_ALLOW_ONLY_BUFFERS]
    };
    let mut heaps: Vec<ID3D12Heap> = Vec::new();
    let mut held = 0u64;
    for (n, there) in placed.iter().enumerate() {
        let top = there.iter().map(|p| p.1).max().unwrap_or(0).max(PAGE as u64).next_multiple_of(PAGE as u64);
        let alignment = there.iter().map(|p| ones[p.2].alignment).max().unwrap_or(PAGE as u64);
        let sys_props = D3D12_HEAP_PROPERTIES {
            Type: D3D12_HEAP_TYPE_CUSTOM,
            CPUPageProperty: D3D12_CPU_PAGE_PROPERTY_NOT_AVAILABLE,
            MemoryPoolPreference: D3D12_MEMORY_POOL_L0,
            CreationNodeMask: 1,
            VisibleNodeMask: 1,
        };
        let is_rt_ds_heap = flags[n] == D3D12_HEAP_FLAG_ALLOW_ONLY_RT_DS_TEXTURES
            || flags[n] == D3D12_HEAP_FLAG_NONE;
        let use_vram = !split_for_4gb || is_rt_ds_heap;
        let mut desc = D3D12_HEAP_DESC {
            SizeInBytes: top.next_multiple_of(alignment),
            Properties: if use_vram {
                D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_DEFAULT, ..Default::default() }
            } else {
                sys_props
            },
            Alignment: alignment,
            Flags: flags[n],
        };
        let mut heap: Option<ID3D12Heap> = None;
        // SAFETY: plain creation.
        let mut made = unsafe { host.device.CreateHeap(&desc, &mut heap) };
        if made.is_err() && desc.Properties.Type == D3D12_HEAP_TYPE_DEFAULT {
            desc.Properties = sys_props;
            heap = None;
            made = unsafe { host.device.CreateHeap(&desc, &mut heap) };
        }
        let Some(heap) = made.as_ref().ok().and(heap) else {
            tracing::warn!(
                error = ?made.err(),
                bytes = desc.SizeInBytes,
                "alias pool: no heap for its host copies: each gets memory of its own"
            );
            return Err(Why::NoHeap);
        };
        crate::hostmem::heap(crate::hostmem::Pool::AliasPool, &heap);
        if desc.Properties.Type == D3D12_HEAP_TYPE_DEFAULT {
            if let Some(priority) = crate::residency::for_heap_pool(crate::hostmem::Pool::AliasPool) {
                crate::residency::set_heap(&host.device, &heap, priority);
            }
        } else {
            crate::residency::set_heap(&host.device, &heap, crate::residency::Priority::Low);
        }
        crate::host::name(&heap, || format!("the alias pool {:#x}+{:#x}, heap {n}", range.0, range.1 - range.0));
        held += desc.SizeInBytes;
        heaps.push(heap);
    }
    let own: u64 = ones.iter().map(|o| o.size).sum();
    COUNT[LAID_OUT].fetch_add(1, Relaxed);
    LAST[0].store(ones.len() as u64, Relaxed);
    LAST[1].store(own, Relaxed);
    LAST[2].store(held, Relaxed);
    tracing::debug!(
        "alias pool: {:#x}+{:#x} laid out on the host: {} members of {} with pages under them, {} MB with memory of its \
         own each, {} MB in {} heap(s), members overlapping only where the title has them share a page",
        range.0,
        range.1 - range.0,
        ones.len(),
        members.range(range.0..range.1).count(),
        own >> 20,
        held >> 20,
        heaps.len(),
    );
    let places = ones
        .iter()
        .enumerate()
        .map(|(i, o)| (o.address, Place { heap: o.heap, offset: offsets[i], desc: o.desc }))
        .collect();
    Ok(Layout { range, placement, heaps, places, placed: [0; 2] })
}

/// The size and alignment of a texture of `desc` made castable to `casts`,
/// where there are any and the host has the call that says.
fn castable_info(host: &crate::host::Host, desc: &D3D12_RESOURCE_DESC, casts: &[u32]) -> Option<(u64, u64)> {
    use windows::Win32::Graphics::Direct3D12::{D3D12_MIP_REGION, D3D12_RESOURCE_DESC1, ID3D12Device12};
    use windows::Win32::Graphics::Dxgi::Common::DXGI_FORMAT;
    use windows::core::Interface;
    if casts.is_empty() {
        return None;
    }
    let device: ID3D12Device12 = host.device.cast().ok()?;
    let desc1 = D3D12_RESOURCE_DESC1 {
        Dimension: desc.Dimension,
        Alignment: desc.Alignment,
        Width: desc.Width,
        Height: desc.Height,
        DepthOrArraySize: desc.DepthOrArraySize,
        MipLevels: desc.MipLevels,
        Format: desc.Format,
        SampleDesc: desc.SampleDesc,
        Layout: desc.Layout,
        Flags: desc.Flags,
        SamplerFeedbackMipRegion: D3D12_MIP_REGION::default(),
    };
    let formats: Vec<DXGI_FORMAT> = casts.iter().map(|&f| DXGI_FORMAT(f as i32)).collect();
    let (count, list) = (formats.len() as u32, formats.as_ptr());
    // SAFETY: one description, its one list of `count` formats.
    let info = unsafe { device.GetResourceAllocationInfo3(0, 1, &desc1, Some(&count), Some(&list), None) };
    (info.SizeInBytes != u64::MAX && info.Alignment != 0).then_some((info.SizeInBytes, info.Alignment))
}

/// The diagnostics report's line.
#[cfg(feature = "diagnostics")]
pub(crate) fn report() {
    let c: [u64; COUNTS] = std::array::from_fn(|i| COUNT[i].load(Relaxed));
    let members = state().as_ref().map_or(0, |s| s.members.len());
    tracing::debug!(
        "memory of the alias pool, shared on the host (on: {}): {members} title objects in it now; layouts made {}, the last \
         of {} members, {} MB with memory of its own each, {} MB in its heaps; host copies placed in a heap since the start: \
         {} textures, {} buffers; made with memory of their own: {} not in the layout (made after it), {} of another \
         description than laid out, {} whose placement the host refused (each expected 0); layouts put off because the \
         pages' table was busy {}, heaps refused {}",
        u8::from(crate::cardmem::share_pool()),
        c[LAID_OUT],
        LAST[0].load(Relaxed),
        LAST[1].load(Relaxed) >> 20,
        LAST[2].load(Relaxed) >> 20,
        c[PLACED_TEXTURES],
        c[PLACED_BUFFERS],
        c[LATE],
        c[UNLIKE],
        c[REFUSED],
        c[BUSY],
        c[NO_HEAP],
    );
}

#[cfg(test)]
mod holder_tests {
    use super::*;

    /// A heap of an earlier placement names the holders still alive of that
    /// placement only, and a holder that drops leaves the count (the 6 GB
    /// card's first placement stayed held by 37 after three frame resets,
    /// Test #21, 2026-12-10).
    #[test]
    fn holders_count_by_placement_and_leave_when_dropped() {
        let (a, b) = (u64::MAX - 11, u64::MAX - 12);
        let t = register(a, 0, "texture 1920x1080".into());
        let u = register(a, 1, "buffer 0x10+0x20".into());
        let _other = register(b, 0, "texture of another".into());
        let (n, named) = holders_of(a);
        assert_eq!(n, [1, 1]);
        assert_eq!(named.len(), 2);
        drop(t);
        assert_eq!(holders_of(a).0, [0, 1]);
        drop(u);
        assert_eq!(holders_of(a).0, [0, 0]);
        assert_eq!(holders_of(b).0, [1, 0]);
    }
}

