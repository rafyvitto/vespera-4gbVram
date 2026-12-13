//! The card's memory as one budget for the whole layer: what the system
//! allows, what the layer aims to stay under, and what each pool may be
//! asked to give up for it.
//!
//! The system accounts a budget of the card's own memory to the process and
//! does not refuse what goes past it: it moves the excess to the PC's
//! memory, the card then reads it from there, and frames take seconds until
//! the device is removed (two release runs on a card with a budget of
//! 7.1 GB, as a Series S: 11.8 and 13.6 GB in use at the removal). Nothing
//! of the title's sizes itself by the host's card (its budgets are constants
//! by console), so the bound is the layer's to keep. `crate::hostmem` is
//! the account of what each pool holds; this module is what is done with it.
//!
//! **The figures.** The system's budget and use ([`figures`]) are asked once
//! a frame and held: every reader in a frame goes by the same figures, and
//! a copy made on a title thread costs no call into the system. The launch
//! may name a lower budget (`larp run --card-budget`, [`ask`]): for a
//! card other programs share, and for a run on a large card that is to
//! behave as a small one.
//!
//! **The target** is the budget less a margin ([`Figures::target`]): the
//! system's budget moves by hundreds of MB while a title runs, and what no
//! pool names (the runtime's and the driver's own) grows with it. The layer
//! aims to keep the use at or under the target.
//!
//! **The classes.** A pool is of one class ([`Class`]), which says what is
//! done with it when the use nears the target, in this order:
//! - a cache is dropped (the kept mip textures, `crate::mips` `Store::trim`;
//!   free space of the layer's heaps);
//! - what can be placed in the PC's memory instead is placed there
//!   ([`may_place`], asked when a copy is made);
//! - the title's own demand is left to the title, which bounds it by its
//!   stream budget: that budget stepped down while the world ran had the
//!   title retry refused loads tens of thousands of times a frame and shed
//!   slowly, so nothing here moves it; the player can ask for coarser
//!   streamed textures (the texture detail, [`ask_texture_drop`]), which the
//!   title then streams by its own level choice;
//! - the rest is required and is never refused.
//!
//! What was given up is counted in every build and said with the account's
//! line ([`line`]).

use std::sync::Mutex;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
use std::time::{Duration, Instant};

use crate::hostmem::Pool;

/// What may be done with a pool's memory when the use nears the target
/// (module comment), in the order it is done.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(usize)]
pub(crate) enum Class {
    /// Held to save work, made again from what the title or the layer still
    /// has: dropped first.
    Cache = 0,
    /// On the card for speed, with a variant in the PC's memory.
    Placeable,
    /// What the title streams, bounded by its own stream budget.
    TitleDemand,
    /// What the title's frame cannot do without.
    Required,
}

/// Every class, in [`Class`]'s order, with its name in the line.
pub(crate) const CLASSES: [(Class, &str); 4] = [
    (Class::Cache, "cache"),
    (Class::Placeable, "placeable"),
    (Class::TitleDemand, "the title's streaming"),
    (Class::Required, "required"),
];

/// The class of `pool`'s memory on the card. The streamed textures are two
/// classes in one pool: the kept ones are a cache, counted apart by the
/// caller (`crate::mips::kept_bytes`).
pub(crate) fn class(pool: Pool) -> Class {
    match pool {
        Pool::Streamed | Pool::Geometry => Class::TitleDemand,
        Pool::Copies | Pool::Bind => Class::Placeable,
        Pool::Textures
        | Pool::FedHeap
        | Pool::RayTracing
        | Pool::FrameGen
        | Pool::Sharpen
        | Pool::Upload
        | Pool::ReadBack
        | Pool::Diagnostics
        | Pool::AliasPool => Class::Required,
    }
}

/// The budget the launch asked for, in bytes; 0: the system's.
static ASKED: AtomicU64 = AtomicU64::new(0);

/// The launch names a budget of the card's memory (`larp run
/// --card-budget`), in bytes: it takes the place of the system's where it
/// is lower. Call before the title runs.
pub fn ask(budget: Option<u64>) {
    ASKED.store(budget.unwrap_or(0), Relaxed);
    if let Some(b) = budget {
        tracing::info!("card memory: budget {} MB (--card-budget); the lower of it and the system's holds", b >> 20);
    }
}

/// The card's memory as the layer goes by it, in bytes.
#[derive(Debug, Clone, Copy)]
pub(crate) struct Figures {
    /// The budget: the system's, or the launch's where that is lower.
    pub(crate) budget: u64,
    /// The system's own budget.
    pub(crate) system: u64,
    /// The card's own memory in use, by the system's count.
    pub(crate) used: u64,
    /// The card's own memory, all of it (`Host::adapter_memory`); 0: not
    /// known.
    pub(crate) dedicated: u64,
}

/// [`Figures::squeeze`] at the wall.
pub(crate) const SQUEEZE_FULL: u64 = 1024;
/// The wall ([`Figures::wall`]) lies this far under the card's own memory.
const WALL_MARGIN: u64 = 256 << 20;
/// On 4 GB cards (e.g. RTX 3050 Ti Mobile), keep a slightly wider margin
/// under dedicated VRAM so WDDM never evicts critical render targets.
const WALL_MARGIN_4GB: u64 = 384 << 20;
/// Headroom reserved under dedicated VRAM for Windows DWM, swapchain, and
/// driver overhead when computing the automatic budget cap on 4 GB cards.
const AUTO_CAP_HEADROOM_4GB: u64 = 768 << 20;
/// The wall past the budget where the card's own memory is not known, or
/// leaves no room past the budget.
const WALL_PAST_BUDGET: u64 = 512 << 20;

/// Whether a card with `dedicated` bytes of dedicated VRAM falls in the
/// 4 GB tier (4.5 GiB or less, non-zero).
#[inline]
pub(crate) const fn is_4gb(dedicated: u64) -> bool {
    dedicated != 0 && dedicated <= crate::texheap::CARD_4GB
}

impl Figures {
    /// Where the card's own memory runs out for this process: its whole
    /// memory less [`WALL_MARGIN`] (or [`WALL_MARGIN_4GB`] on 4 GB cards).
    /// Past the budget the system keeps what does not fit on the card; near
    /// the wall it moves what the frame needs to the PC's memory. Test #18 (a
    /// 6 GB card, 5,920 MB of its own, a budget of 5,152): the use at 5,810 to
    /// 5,922 MB, the frame at 280 to 335 ms on the card until the title paused.
    pub(crate) fn wall(&self) -> u64 {
        let margin = if is_4gb(self.dedicated) { WALL_MARGIN_4GB } else { WALL_MARGIN };
        let wall = self.dedicated.saturating_sub(margin);
        if wall > self.budget { wall } else { self.budget.saturating_add(WALL_PAST_BUDGET) }
    }

    /// How far the use is from the budget to the wall ([`Figures::wall`]),
    /// in [`SQUEEZE_FULL`]ths: 0 at or under the budget, [`SQUEEZE_FULL`]
    /// at the wall and past it. Caches shrink by it (`crate::mips`
    /// `Store::trim`) and the mover hurries sooner with it.
    pub(crate) fn squeeze(&self) -> u64 {
        let over = self.used.saturating_sub(self.budget);
        let span = self.wall().saturating_sub(self.budget).max(1);
        (over.saturating_mul(SQUEEZE_FULL) / span).min(SQUEEZE_FULL)
    }

    /// What the layer aims to stay under: the budget less a sixteenth of
    /// it, at least [`MARGIN_LEAST`].
    pub(crate) fn target(&self) -> u64 {
        self.budget.saturating_sub((self.budget / 16).max(MARGIN_LEAST))
    }

    /// The free space the streamed textures' heaps are held at while the
    /// use is near the target (`crate::mips` `Store::trim`): what the
    /// textures of the next frames take with no heap made ([`reserve_for`],
    /// by the card's policy, `crate::texheap::policy`).
    pub(crate) fn reserve(&self) -> u64 {
        reserve_for(self.budget, crate::texheap::policy().small)
    }
}

/// The reserve of a budget of `budget` bytes: a sixteenth of it, between
/// [`RESERVE_LEAST`] and [`RESERVE_MOST`]; on a small card
/// (`crate::texheap::SMALL_CARD`) a forty-eighth, from [`RESERVE_LEAST_SMALL`].
///
/// On a card of 6 GB (a budget of about 5,152 MB) a sixteenth was 322 MB
/// held free in the heaps past the target, which the use keeps; the least
/// alone lowered would change nothing there. A forty-eighth is 107 MB, six
/// or seven heaps of 16 MiB: heaps that small are made in no time when the
/// reserve runs out.
pub(crate) fn reserve_for(budget: u64, small: bool) -> u64 {
    if small {
        (budget / 48).clamp(RESERVE_LEAST_SMALL, RESERVE_MOST)
    } else {
        (budget / 16).clamp(RESERVE_LEAST, RESERVE_MOST)
    }
}

/// The least margin between the budget and the target.
const MARGIN_LEAST: u64 = 256 << 20;
/// The bounds of [`Figures::reserve`].
const RESERVE_LEAST: u64 = 256 << 20;
const RESERVE_MOST: u64 = 1 << 30;
/// The least reserve on a small card ([`reserve_for`]).
const RESERVE_LEAST_SMALL: u64 = 96 << 20;

/// How long figures are held when no frame begins (a load).
const HELD: Duration = Duration::from_millis(50);

/// The last look at the system: the frame and the time of it, what it
/// gave, and the bytes of the streamed textures' heaps then.
struct Look {
    frame: u64,
    at: Option<Instant>,
    figures: Option<Figures>,
    heaps: u64,
}

static LOOK: Mutex<Look> = Mutex::new(Look { frame: 0, at: None, figures: None, heaps: 0 });

/// Cached adapter dedicated VRAM size (`Host::adapter_memory`), queried once.
static DEDICATED: std::sync::OnceLock<u64> = std::sync::OnceLock::new();

/// Whether the active adapter is a 4 GB VRAM card (4.5 GiB or less).
pub(crate) fn is_4gb_card() -> bool {
    let mem = *DEDICATED.get_or_init(|| {
        crate::host::host_if_initialized().map_or(0, |h| h.adapter_memory())
    });
    is_4gb(mem)
}

/// Computes the effective budget for `system` DXGI budget, optional launch
/// `asked` budget, and adapter `dedicated` memory.
fn effective_budget(system: u64, asked: u64, dedicated: u64) -> u64 {
    let auto_cap = if is_4gb(dedicated) {
        dedicated.saturating_sub(AUTO_CAP_HEADROOM_4GB)
    } else {
        system
    };
    let eff_system = system.min(auto_cap);
    if asked == 0 { eff_system } else { eff_system.min(asked) }
}

/// The figures of this frame and the streamed textures' heaps' bytes at the
/// look that gave them; the system is asked at the first call of a frame
/// (and after [`HELD`] where none begins). `None`: the system reports none,
/// or no host is made yet (the frame line's telemetry asks too, and must
/// not make one).
fn look() -> (Option<Figures>, u64) {
    // Before the look is kept: a later caller with a host gets its own.
    let Some(host) = crate::host::host_if_initialized() else {
        return (None, 0);
    };
    let frame = crate::frame::current();
    let mut l = LOOK.lock().unwrap_or_else(std::sync::PoisonError::into_inner);
    if l.at.is_some_and(|at| l.frame == frame && at.elapsed() < HELD) {
        return (l.figures, l.heaps);
    }
    let asked = ASKED.load(Relaxed);
    let dedicated = *DEDICATED.get_or_init(|| host.adapter_memory());
    l.figures = host.video_memory().map(|[system, used, ..]| Figures {
        budget: effective_budget(system, asked, dedicated),
        system,
        used,
        dedicated,
    });
    l.heaps = crate::texheap::bytes().map_or(0, |[heaps, _]| heaps);
    PLACED_SINCE.store(0, Relaxed);
    (l.frame, l.at) = (frame, Some(Instant::now()));
    add(LOOKS, 1);
    if l.figures.is_some_and(|f| f.used > f.target()) {
        add(LOOKS_OVER, 1);
    }
    let (figures, heaps) = (l.figures, l.heaps);
    drop(l);
    crate::texheap::keep_spares(spare_blocks(figures));
    if sorts_heaps(figures, frame, SORTED.load(Relaxed)) {
        SORTED.store(frame.wrapping_add(1), Relaxed);
        crate::texheap::sort_blocks();
    }
    (figures, heaps)
}

/// Every how many frames the streamed textures' heaps are put in order,
/// fullest first, while the use is past the target (`crate::texheap`,
/// "Packing").
const SORT_EVERY: u64 = 16;

/// The frame the heaps were last put in order at, plus one (0: never).
static SORTED: AtomicU64 = AtomicU64::new(0);

/// Whether the look of `frame` puts the heaps in order ([`SORT_EVERY`]),
/// `sorted` the frame they were last put in order at plus one: once that
/// frame, however many looks it has (a look is made again in a frame that
/// lasts past [`HELD`], and at 20 fps every frame does).
fn sorts_heaps(figures: Option<Figures>, frame: u64, sorted: u64) -> bool {
    figures.is_some_and(|f| f.used > f.target()) && frame.is_multiple_of(SORT_EVERY) && sorted != frame.wrapping_add(1)
}

/// Empty heaps each of the streamed textures' pools keeps while the use is
/// at or under the target: 64 of them, 4 GiB of a pool of 64 MiB heaps (a
/// small card holds it to `crate::texheap::SMALL_CARD_ROOM_BYTES`).
pub(crate) const SPARES_ROOM: usize = 64;
/// The same while the use is over the target, or the system reports no
/// figures (`LARP_TEXHEAP_SPARES` in its place, never fewer than one). Not
/// none: a heap given back the moment its last texture went had a late
/// read of the title's land in it, and the device was removed.
pub(crate) const SPARES_TIGHT: usize = 2;

/// How many empty heaps each of the streamed textures' pools keeps, by the
/// card's memory: the room's count of the run's policy with the use at or
/// under the target (the kept heaps are in the use, so they go as soon as
/// it passes), else its tight count ([`spare_blocks_for`]). Said to the
/// allocator at each look (`crate::texheap` `keep_spares`), the one place
/// the layer reads the use against the target once a frame.
pub(crate) fn spare_blocks(figures: Option<Figures>) -> usize {
    let p = crate::texheap::policy();
    spare_blocks_for(figures, p.room_spares, p.tight_spares)
}

/// [`spare_blocks`] with the counts `room` and `tight`.
pub(crate) fn spare_blocks_for(figures: Option<Figures>, room: usize, tight: usize) -> usize {
    match figures {
        Some(f) if f.used <= f.target() => room,
        _ => tight,
    }
}

/// The card's memory as the layer goes by it this frame; `None`: the
/// system reports no figures.
pub(crate) fn figures() -> Option<Figures> {
    look().0
}

/// The texture detail the player asked for (`larp_game` `settings.rs`
/// `Target::TextureDetail`): how many levels below the title's choice every
/// streamed texture is asked for, 0 to 2. The title's own band choice is
/// replaced whole by one that takes this many bands off its answer
/// (`apps/larp` `hooks.rs` `stream_band`); the title then drops the
/// levels through its own jobs and sets its own views. Textures loaded
/// whole with their resource have no bands and keep every level.
static TEXTURE_DROP: AtomicU64 = AtomicU64::new(0);

/// Whether the title's band choice is the layer's (`stream_band` placed).
static TEXTURE_DROP_PLACED: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

/// The player's texture detail: `levels` below the title's choice.
pub fn ask_texture_drop(levels: u32) {
    let levels = levels.min(MOST_TEXTURE_DROP);
    if TEXTURE_DROP.swap(u64::from(levels), Relaxed) != u64::from(levels) {
        tracing::info!("card memory: streamed textures {levels} levels below the title's choice");
    }
}

/// The most levels [`ask_texture_drop`] takes: the bands are four, and the
/// coarsest stays.
const MOST_TEXTURE_DROP: u32 = 2;

/// The levels below the title's choice; read at every band the title
/// chooses.
pub fn texture_drop() -> u32 {
    TEXTURE_DROP.load(Relaxed) as u32
}

/// The title's band choice is the layer's: [`ask_texture_drop`] reaches it.
pub fn texture_drop_placed() {
    TEXTURE_DROP_PLACED.store(true, Relaxed);
}

/// The texture detail's line for the menu: empty when it takes effect.
pub fn texture_drop_status() -> String {
    if TEXTURE_DROP_PLACED.load(Relaxed) {
        String::new()
    } else {
        larp_core::i18n::text("status.texture_drop_inactive").to_owned()
    }
}

/// Whether the streamed textures' heaps may grow by `bytes`: the use, with
/// what those heaps grew by since the frame's look, stays at or under the
/// target. With no figures, they may.
pub(crate) fn may_grow(bytes: u64) -> bool {
    let (Some(f), at_look) = look() else { return true };
    let grown = crate::texheap::bytes().map_or(0, |[heaps, _]| heaps.saturating_sub(at_look));
    f.used + grown + bytes <= f.target()
}

/// Whether a copy of title memory of `bytes` may be made in the card's
/// memory instead of the PC's (`crate::shadow`): with it the use stays
/// under four fifths of the budget (70% on 4 GB cards so streamed textures
/// and render targets keep L1 headroom). Copies are made as the world loads,
/// before its textures and targets are on the card: the fifth is theirs.
/// With no figures, it may. What was allowed since the frame's look is
/// counted with the use: a load makes many copies between two looks.
pub(crate) fn may_place(bytes: u64) -> bool {
    let Some(f) = figures() else { return true };
    let pct = if is_4gb(f.dedicated) { 70 } else { 80 };
    let may = f.used + PLACED_SINCE.load(Relaxed) + bytes <= (f.budget / 100) * pct;
    if may {
        PLACED_SINCE.fetch_add(bytes, Relaxed);
    }
    may
}

/// How the card's memory presses on the copies of title memory held in it
/// for speed ([`Class::Placeable`]), by [`copies_pressure_for`].
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub(crate) enum CopiesPressure {
    /// Room: a copy stays while its object lives.
    None,
    /// The use at nine tenths of the target or more on a small card
    /// (`crate::texheap::SMALL_CARD`): idle copies go after
    /// [`COPIES_IDLE_NEAR`].
    Near,
    /// The use past the target, on any card: idle copies go after
    /// [`COPIES_IDLE_OVER`].
    Over,
}

/// How long (milliseconds, frames) a buffer object's copy in the card's
/// memory is asked for by nothing before it goes, near the target and past
/// it ([`copies_idle_limit`]). Both are seconds: what a frame binds is
/// asked for every frame, and a copy that goes is made again at its next
/// use with its object's bytes uploaded whole, so one taken and made again
/// every few seconds would cost more than it gives.
pub(crate) const COPIES_IDLE_NEAR: (u64, u64) = (4_000, 60);
pub(crate) const COPIES_IDLE_OVER: (u64, u64) = (2_000, 30);
/// The same for a copy made in the PC's memory as cold
/// ([`cold_copies_to_pc`]) once the pressure is gone: it goes so that its
/// next use makes it in the card's memory again.
pub(crate) const COPIES_IDLE_PC: (u64, u64) = (10_000, 120);

/// The pressure on the copies with `figures` on a card that is `small` or
/// not ([`CopiesPressure`]). Test #6 (84 minutes on a 6 GB card) held 712 MB
/// of copies (6,173 buffer objects' copies of 115 KB each on average) in
/// the card's memory at the 3 fps wall, a copy made on the card for each
/// object at its first use and kept while the title held the object.
pub(crate) fn copies_pressure_for(figures: Option<Figures>, small: bool) -> CopiesPressure {
    let Some(f) = figures else { return CopiesPressure::None };
    let target = f.target();
    if f.used > target {
        CopiesPressure::Over
    } else if small && f.used >= near_target(target) {
        CopiesPressure::Near
    } else {
        CopiesPressure::None
    }
}

/// Nine tenths of `target`: where the copies' pressure begins on a small
/// card, and from where a cold copy is made in the PC's memory.
fn near_target(target: u64) -> u64 {
    if crate::texheap::policy().block <= (8 << 20) {
        target / 10 * 8
    } else {
        target / 10 * 9
    }
}

/// The pressure on the copies now ([`copies_pressure_for`] with this
/// frame's figures and the run's card), or none with `LARP_COPIES_EVICT=0`.
pub(crate) fn copies_pressure() -> CopiesPressure {
    if !copies_evict_on() {
        return CopiesPressure::None;
    }
    copies_pressure_for(figures(), crate::texheap::policy().small)
}

/// Whether the card's memory presses now: [`copies_pressure_for`] says so
/// with this frame's figures, whatever `LARP_COPIES_EVICT` says (for what
/// else is kept by guess, `crate::pipeline` `make`).
pub(crate) fn card_pressed() -> bool {
    copies_pressure_for(figures(), crate::texheap::policy().small) != CopiesPressure::None
}

/// `LARP_COPIES_EVICT`: `0`/`off` keeps every buffer object's copy as
/// before; anything else, or unset, lets idle ones go under the card's
/// pressure ([`copies_pressure`]).
fn copies_evict_on() -> bool {
    static ON: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *ON.get_or_init(|| parse_copies_evict(std::env::var("LARP_COPIES_EVICT").ok().as_deref()))
}

fn parse_copies_evict(value: Option<&str>) -> bool {
    !value.is_some_and(|v| matches!(v.trim().to_ascii_lowercase().as_str(), "0" | "off" | "false" | "no"))
}

/// After how long idle (milliseconds, frames) a buffer object's copy goes
/// under `pressure`: one in the card's memory near or past the target; one
/// made in the PC's memory as cold (`in_pc`) only once the pressure is
/// gone. `None`: it stays.
pub(crate) fn copies_idle_limit(pressure: CopiesPressure, in_pc: bool) -> Option<(u64, u64)> {
    match (pressure, in_pc) {
        (CopiesPressure::None, true) => Some(COPIES_IDLE_PC),
        (_, true) | (CopiesPressure::None, false) => None,
        (CopiesPressure::Near, false) => Some(COPIES_IDLE_NEAR),
        (CopiesPressure::Over, false) => Some(COPIES_IDLE_OVER),
    }
}

/// Whether a copy known to be cold (its object's copy went idle before) is
/// made in the PC's memory instead of the card's: with the use at nine
/// tenths of the target or more, on any card (`LARP_COPIES_EVICT=0`: never).
pub(crate) fn cold_copies_to_pc() -> bool {
    copies_evict_on() && cold_to_pc_for(figures())
}

fn cold_to_pc_for(figures: Option<Figures>) -> bool {
    figures.is_some_and(|f| f.used >= near_target(f.target()))
}

/// Whether the host copies of the title's alias pool share memory as the
/// title's resources share pages (`crate::poolheap`): on a card whose
/// budget is under [`SHARE_UNDER`]. Sharing saves memory and nothing else,
/// so a card with room keeps a host copy of its own for each resource.
/// `LARP_ALIAS_SHARE=1` or `0` says it for the run, whatever the card.
pub(crate) fn share_pool() -> bool {
    static ASKED: std::sync::LazyLock<Option<bool>> =
        std::sync::LazyLock::new(|| match std::env::var("LARP_ALIAS_SHARE").as_deref() {
            Ok("1") => Some(true),
            Ok("0") => Some(false),
            _ => None,
        });
    // By the first figures there are, and then for the run: the budget
    // moves while the title runs, and a pool laid out is not taken apart.
    static BY_BUDGET: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    ASKED.unwrap_or_else(|| match BY_BUDGET.get() {
        Some(&share) => share,
        None => figures().is_some_and(|f| *BY_BUDGET.get_or_init(|| f.budget < SHARE_UNDER)),
    })
}

/// The budget under which the alias pool's host copies share memory
/// ([`share_pool`]): as a Series S, with a host copy each, the layer held
/// 9.4 to 9.7 GB on the card. (The system's budget is under the card's
/// size: a card of 10 GB has about 9.)
const SHARE_UNDER: u64 = 10 << 30;

/// The bytes [`may_place`] allowed since the last look at the system.
static PLACED_SINCE: AtomicU64 = AtomicU64::new(0);

// What was given up and what went past the target, since the last line.
const LOOKS: usize = 0;
const LOOKS_OVER: usize = 1;
/// Kept textures dropped for the target, and their bytes.
pub(crate) const KEPT_DROPPED: usize = 2;
pub(crate) const KEPT_DROPPED_BYTES: usize = 3;
/// Textures placed in a heap made past the target (no room in the heaps
/// there were), and textures larger than a heap, given one of their own.
pub(crate) const PAST_TARGET: usize = 4;
pub(crate) const OWN_HEAP: usize = 5;
/// Streamed textures placed; those of them placed on 4 KiB, and the bytes
/// that took less than the default alignment would have
/// (`crate::texheap`).
pub(crate) const PLACED: usize = 6;
pub(crate) const PLACED_SMALL: usize = 7;
pub(crate) const PLACED_SMALL_SAVED: usize = 8;
/// Heaps of the streamed textures' that kept textures alone held, given
/// back past the target (`crate::mips` `Store::give_back_heaps`), and their
/// bytes; kept textures dropped first as their heaps had few bytes taken.
pub(crate) const HEAPS_GIVEN_BACK: usize = 9;
pub(crate) const HEAPS_GIVEN_BACK_BYTES: usize = 10;
pub(crate) const SPARSE_DROPPED: usize = 11;
/// Streamed textures placed best fit in the fullest heaps, no heap being
/// allowed for them (`crate::texheap`, "Packing").
pub(crate) const PLACED_PACKED: usize = 12;
/// Nearly empty heaps chosen to be emptied past the target, shown textures
/// moved out of them into fuller heaps and their bytes, and moves with no
/// room uphill (`crate::mips` `evacuate`).
pub(crate) const EVACUATE_HEAPS: usize = 13;
pub(crate) const EVACUATED: usize = 14;
pub(crate) const EVACUATED_BYTES: usize = 15;
pub(crate) const EVACUATE_NO_ROOM: usize = 16;
/// Microseconds of the submitting thread those passes took, all of them
/// (one a frame past the target, each held to `crate::mips`
/// `PASS_BUDGET_US` of placing).
pub(crate) const EVACUATE_US: usize = 17;
/// Of those passes, the ones made in a hurry, the heaps' free space past
/// `crate::mips` `HURRY_FROM` (`crate::mips` `pace`).
pub(crate) const EVACUATE_HURRIED: usize = 18;
/// Read-only streamed textures spilled to L0 system memory pools past the
/// card's target (`crate::texheap`).
pub(crate) const PLACED_L0: usize = 19;
const COUNTS: usize = 20;

static COUNT: [AtomicU64; COUNTS] = [const { AtomicU64::new(0) }; COUNTS];

/// Counts `n` of `what` (one of the constants above).
pub(crate) fn add(what: usize, n: u64) {
    COUNT[what].fetch_add(n, Relaxed);
}

/// The budget's part of the account's line (`crate::hostmem` `line`), with
/// `kept` bytes of kept textures and the account `a`; the counts are since
/// the last call.
pub(crate) fn line(a: &crate::hostmem::Account, kept: u64) -> String {
    let c: [u64; COUNTS] = std::array::from_fn(|i| COUNT[i].swap(0, Relaxed));
    let mb = |b: u64| b >> 20;
    let Some(f) = figures() else {
        return "; the card's budget: the system reports no figures, so nothing is bounded".to_owned();
    };
    let mut by = [0u64; CLASSES.len()];
    for (pool, bytes) in a.largest(crate::hostmem::Place::Card) {
        by[class(pool) as usize] += bytes;
    }
    // The kept textures are the streamed pool's cache; the heaps' free
    // space is nobody's.
    let kept = kept.min(by[Class::TitleDemand as usize]);
    by[Class::TitleDemand as usize] -= kept;
    by[Class::Cache as usize] += kept + a.free[crate::hostmem::Place::Card as usize];
    let named: u64 = by.iter().sum();
    by[Class::Required as usize] += f.used.saturating_sub(named);
    let classes = CLASSES.iter().map(|&(class, name)| format!("{name} {}", mb(by[class as usize]))).collect::<Vec<_>>().join(", ");
    let heaps = crate::texheap::blocks().map_or(String::new(), |[blocks, pooled, all, spare]| {
        format!(
            "; the streamed textures' heaps: {blocks} of {} MB, {spare} of them empty and kept, {} MB in heaps of one \
             texture{}",
            mb(crate::texheap::block()),
            mb(all.saturating_sub(pooled)),
            if crate::texheap::release_on() {
                format!(
                    "; since the last line {} heaps given back as kept textures alone held them ({} MB), {} kept \
                     textures dropped first as their heaps were nearly empty; {} nearly empty heaps emptied by \
                     moving {} shown textures ({} MB) into fuller ones, {} with no room there, the passes {:.1} ms \
                     of the submitting thread, {} of them in a hurry as the heaps' free space was large",
                    c[HEAPS_GIVEN_BACK],
                    mb(c[HEAPS_GIVEN_BACK_BYTES]),
                    c[SPARSE_DROPPED],
                    c[EVACUATE_HEAPS],
                    c[EVACUATED],
                    mb(c[EVACUATED_BYTES]),
                    c[EVACUATE_NO_ROOM],
                    c[EVACUATE_US] as f64 / 1e3,
                    c[EVACUATE_HURRIED],
                )
            } else {
                String::new()
            }
        )
    });
    format!(
        "; the card's budget: target {} of a budget of {}{}, the use {} it by {}; by class: {classes} (what no pool names \
         is with the required){heaps}; since the last line: {} of {} looks over the target, {} kept textures dropped for \
         it ({} MB), {} textures placed in a heap made past it, {} given a heap of their own, {} spilled to L0; of {} \
         streamed textures placed {} on 4 KiB, {} MB less than at 64 KiB, {} best fit in the fullest heaps",
        mb(f.target()),
        mb(f.budget),
        if f.budget < f.system { " (--card-budget)" } else { "" },
        if f.used > f.target() { "over" } else { "under" },
        mb(f.used.abs_diff(f.target())),
        c[LOOKS_OVER],
        c[LOOKS],
        c[KEPT_DROPPED],
        mb(c[KEPT_DROPPED_BYTES]),
        c[PAST_TARGET],
        c[OWN_HEAP],
        c[PLACED_L0],
        c[PLACED],
        c[PLACED_SMALL],
        mb(c[PLACED_SMALL_SAVED]),
        c[PLACED_PACKED],
    )
}

#[cfg(test)]
mod tests {
    use super::{Figures, RESERVE_LEAST_SMALL, SPARES_ROOM, SPARES_TIGHT, reserve_for, spare_blocks, spare_blocks_for};

    const GB: u64 = 1 << 30;

    fn figures(budget: u64, used: u64) -> Option<Figures> {
        Some(Figures { budget, system: budget, used, dedicated: 0 })
    }

    const MB: u64 = 1 << 20;

    #[test]
    fn a_4_gb_card_reserves_headroom_and_wider_wall_margin_without_affecting_6_gb() {
        use super::{AUTO_CAP_HEADROOM_4GB, WALL_MARGIN_4GB, effective_budget, is_4gb};
        // RTX 3050 Ti Mobile (~3,962 MiB dedicated, ~3,350 MiB DXGI budget).
        let dedicated = 3962 * MB;
        assert!(is_4gb(dedicated));
        let budget = effective_budget(3350 * MB, 0, dedicated);
        assert_eq!(budget, dedicated - AUTO_CAP_HEADROOM_4GB);
        let f = Figures { budget, system: 3350 * MB, used: budget, dedicated };
        assert_eq!(f.wall(), dedicated - WALL_MARGIN_4GB);
        assert!(f.wall() > f.budget);
        assert!(f.target() > 2800 * MB, "target leaves ample L1 room for hot textures before L0 spill");
        // Larger cards are untouched.
        assert!(!is_4gb(5920 * MB));
        assert_eq!(effective_budget(5152 * MB, 0, 5920 * MB), 5152 * MB);
    }

    #[test]
    fn the_squeeze_runs_from_the_budget_to_the_wall_under_the_card_s_own_memory() {
        use super::SQUEEZE_FULL;
        // Test #18's card: 5,920 MB of its own, a budget of 5,152 MB.
        let at = |used: u64| Figures { budget: 5152 * MB, system: 5152 * MB, used, dedicated: 5920 * MB };
        assert_eq!(at(0).wall(), 5664 * MB);
        assert_eq!(at(4830 * MB).squeeze(), 0, "under the budget: none");
        assert_eq!(at(5152 * MB).squeeze(), 0);
        assert_eq!(at(5408 * MB).squeeze(), SQUEEZE_FULL / 2, "halfway to the wall");
        assert_eq!(at(5664 * MB).squeeze(), SQUEEZE_FULL);
        // The collapse's figures: full.
        assert_eq!(at(5810 * MB).squeeze(), SQUEEZE_FULL);
        assert_eq!(at(5922 * MB).squeeze(), SQUEEZE_FULL);
    }

    #[test]
    fn without_the_card_s_size_the_wall_is_past_the_budget() {
        let f = Figures { budget: 5152 * MB, system: 5152 * MB, used: 5408 * MB, dedicated: 0 };
        assert_eq!(f.wall(), 5664 * MB);
        assert_eq!(f.squeeze(), super::SQUEEZE_FULL / 2);
        // A launch budget far under a large card's memory: the wall is the
        // card's.
        let f = Figures { budget: 4 * GB, system: 7 * GB, used: 0, dedicated: 8 * GB };
        assert_eq!(f.wall(), 8 * GB - 256 * MB);
        // A card's memory no larger than its budget plus the margin.
        let f = Figures { budget: 8 * GB, system: 8 * GB, used: 0, dedicated: 8 * GB };
        assert_eq!(f.wall(), 8 * GB + 512 * MB);
    }

    #[test]
    fn heaps_are_kept_while_the_use_is_under_the_target() {
        let f = figures(16 * GB, 8 * GB);
        assert!(8 * GB < f.unwrap().target());
        assert_eq!(spare_blocks(f), SPARES_ROOM);
    }

    #[test]
    fn heaps_are_kept_with_the_use_at_the_target() {
        let target = figures(16 * GB, 0).unwrap().target();
        assert_eq!(spare_blocks(figures(16 * GB, target)), SPARES_ROOM);
    }

    #[test]
    fn few_heaps_are_kept_once_the_use_passes_the_target() {
        let target = figures(16 * GB, 0).unwrap().target();
        assert_eq!(spare_blocks(figures(16 * GB, target + 1)), SPARES_TIGHT);
        assert_eq!(spare_blocks(figures(16 * GB, 16 * GB)), SPARES_TIGHT);
    }

    #[test]
    fn the_count_drops_when_the_use_rises_and_returns_when_it_falls() {
        let counts = [8 * GB, 15 * GB + GB / 2, 9 * GB].map(|used| spare_blocks(figures(16 * GB, used)));
        assert_eq!(counts, [SPARES_ROOM, SPARES_TIGHT, SPARES_ROOM]);
    }

    #[test]
    fn few_heaps_are_kept_with_no_figures() {
        assert_eq!(spare_blocks(None), SPARES_TIGHT);
    }

    #[test]
    fn a_6_gb_cards_reserve_is_a_forty_eighth_of_its_budget_from_96_mib() {
        let budget = 5152 << 20;
        assert_eq!(reserve_for(budget, false), budget / 16);
        assert_eq!(reserve_for(budget, true) >> 20, 107);
        assert_eq!(reserve_for(3 * GB, true), RESERVE_LEAST_SMALL);
        assert_eq!(reserve_for(3 * GB, false), 256 << 20);
        assert!(reserve_for(budget, true) < reserve_for(budget, false));
    }

    #[test]
    fn the_policys_counts_are_kept_under_and_past_the_target() {
        let target = figures(5152 << 20, 0).unwrap().target();
        assert_eq!(spare_blocks_for(figures(5152 << 20, target), 8, 2), 8);
        assert_eq!(spare_blocks_for(figures(5152 << 20, target + 1), 8, 2), 2);
        assert_eq!(spare_blocks_for(None, 8, 3), 3);
    }

    #[test]
    fn the_copies_pressure_begins_at_nine_tenths_of_the_target_on_a_small_card_and_past_it_on_any() {
        use super::{CopiesPressure as P, copies_pressure_for, near_target};
        // A 6 GB card's budget as Test #6 saw it.
        let budget = 5152 << 20;
        let target = figures(budget, 0).unwrap().target();
        let near = near_target(target);
        assert_eq!(copies_pressure_for(figures(budget, near - 1), true), P::None);
        assert_eq!(copies_pressure_for(figures(budget, near), true), P::Near);
        assert_eq!(copies_pressure_for(figures(budget, target), true), P::Near);
        assert_eq!(copies_pressure_for(figures(budget, target + 1), true), P::Over);
        // A card with room only past the target.
        assert_eq!(copies_pressure_for(figures(16 * GB, near_target(figures(16 * GB, 0).unwrap().target())), false), P::None);
        assert_eq!(copies_pressure_for(figures(16 * GB, 16 * GB), false), P::Over);
        assert_eq!(copies_pressure_for(None, true), P::None);
    }

    #[test]
    fn idle_copies_go_sooner_the_harder_the_card_is_pressed_and_pc_ones_go_back_to_the_card_after() {
        use super::{COPIES_IDLE_NEAR, COPIES_IDLE_OVER, COPIES_IDLE_PC, CopiesPressure as P, copies_idle_limit};
        assert_eq!(copies_idle_limit(P::None, false), None, "with room a copy stays as before");
        assert_eq!(copies_idle_limit(P::Near, false), Some(COPIES_IDLE_NEAR));
        assert_eq!(copies_idle_limit(P::Over, false), Some(COPIES_IDLE_OVER));
        assert!(COPIES_IDLE_OVER.0 < COPIES_IDLE_NEAR.0 && COPIES_IDLE_OVER.1 < COPIES_IDLE_NEAR.1);
        // Seconds, not frames alone: no copy is taken and made again within
        // a frame or two (no hitch from churn).
        assert!(COPIES_IDLE_OVER.0 >= 2_000 && COPIES_IDLE_OVER.1 >= 30);
        assert_eq!(copies_idle_limit(P::Near, true), None);
        assert_eq!(copies_idle_limit(P::Over, true), None);
        assert_eq!(copies_idle_limit(P::None, true), Some(COPIES_IDLE_PC));
    }

    #[test]
    fn cold_copies_go_to_the_pcs_memory_from_nine_tenths_of_the_target() {
        use super::{cold_to_pc_for, near_target, parse_copies_evict};
        let budget = 5152 << 20;
        let near = near_target(figures(budget, 0).unwrap().target());
        assert!(!cold_to_pc_for(figures(budget, near - 1)));
        assert!(cold_to_pc_for(figures(budget, near)));
        assert!(!cold_to_pc_for(None));
        for off in ["0", "off", " FALSE ", "no"] {
            assert!(!parse_copies_evict(Some(off)), "{off:?}");
        }
        assert!(parse_copies_evict(None));
        assert!(parse_copies_evict(Some("1")));
    }

    #[test]
    fn the_heaps_are_put_in_order_now_and_then_past_the_target_only() {
        use super::{SORT_EVERY, sorts_heaps};
        let target = figures(5152 << 20, 0).unwrap().target();
        assert!(sorts_heaps(figures(5152 << 20, target + 1), 0, 0));
        assert!(sorts_heaps(figures(5152 << 20, target + 1), SORT_EVERY * 7, 0));
        assert!(!sorts_heaps(figures(5152 << 20, target + 1), SORT_EVERY * 7 + 1, 0));
        assert!(!sorts_heaps(figures(5152 << 20, target), 0, 0));
        assert!(!sorts_heaps(None, 0, 0));
    }

    #[test]
    fn the_heaps_are_put_in_order_once_a_frame_however_many_looks_it_has() {
        use super::{SORT_EVERY, sorts_heaps};
        let over = figures(5152 << 20, 5152 << 20);
        let frame = SORT_EVERY * 3;
        assert!(sorts_heaps(over, frame, 0));
        assert!(!sorts_heaps(over, frame, frame + 1), "a second look of the same frame");
        assert!(sorts_heaps(over, frame + SORT_EVERY, frame + 1), "the next frame due");
    }

    #[test]
    fn a_small_card_follows_its_own_target() {
        let f = figures(4 * GB, 3 * GB);
        assert!(3 * GB < f.unwrap().target());
        assert_eq!(spare_blocks(f), SPARES_ROOM);
        assert_eq!(spare_blocks(figures(4 * GB, 4 * GB - (200 << 20))), SPARES_TIGHT);
    }
}
