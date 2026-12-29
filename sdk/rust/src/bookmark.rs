use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, PoisonError, RwLock};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

pub const DEFAULT_BOOKMARK_TTL: Duration = Duration::from_secs(10);
const MAX_SCOPED_BOOKMARKS: usize = 1024;

pub const BOOKMARK_HEADER: &str = "x-terrascale-bookmark";
pub const BOOKMARK_STATUS_HEADER: &str = "x-terrascale-bookmark-status";
pub const REQUEST_ID_HEADER: &str = "x-request-id";
pub const AFFINITY_HEADER: &str = "x-terrascale-affinity";
pub const REGION_HEADER: &str = "x-terrascale-region";
pub const FAILOVER_HEADER: &str = "x-terrascale-failover";
pub const LIVE_STREAM_HEADER: &str = "x-terrascale-live-stream";

#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub struct CausalBookmark {
    pub origin_node: String,
    pub seq: u64,
    pub hlc: u64,
}

pub type ParsedBookmark = CausalBookmark;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct BookmarkRef<'a> {
    pub origin_node: &'a str,
    pub seq: u64,
    pub hlc: u64,
}

#[inline]
fn is_ascii_ws(b: u8) -> bool {
    b <= b' ' && matches!(b, b' ' | b'\t' | b'\r' | b'\n' | 0x0b | 0x0c)
}

#[inline]
fn trim_fast(raw: &str) -> &str {
    let bytes = raw.as_bytes();
    let Some(&first) = bytes.first() else {
        return raw;
    };
    let last = bytes.last().copied().unwrap_or(first);
    if first > b' ' && first < 0x80 && last > b' ' && last < 0x80 {
        return raw;
    }
    let mut start = 0usize;
    let mut rem = bytes;
    while let [b, rest @ ..] = rem {
        if !is_ascii_ws(*b) {
            break;
        }
        start += 1;
        rem = rest;
    }
    let mut end = bytes.len();
    while let [rest @ .., b] = rem {
        if !is_ascii_ws(*b) {
            break;
        }
        end -= 1;
        rem = rest;
    }
    let Some(trimmed) = raw.get(start..end) else {
        return raw.trim();
    };
    if rem.first().is_some_and(|&b| b >= 0x80) || rem.last().is_some_and(|&b| b >= 0x80) {
        trimmed.trim()
    } else {
        trimmed
    }
}

#[inline]
fn parse_u64_8_swar(bytes: [u8; 8]) -> Option<u64> {
    let v = u64::from_le_bytes(bytes);
    if ((v.wrapping_add(0x4646_4646_4646_4646) | v.wrapping_sub(0x3030_3030_3030_3030)) & 0x8080_8080_8080_8080) != 0 {
        return None;
    }
    let val = ((v & 0x0f0f_0f0f_0f0f_0f0f).wrapping_mul((10 << 8) + 1)) >> 8;
    let val = ((val & 0x00ff_00ff_00ff_00ff).wrapping_mul((100 << 16) + 1)) >> 16;
    Some(((val & 0x0000_ffff_0000_ffff).wrapping_mul((10_000 << 32) + 1)) >> 32)
}

#[inline]
fn parse_u64_4_swar(bytes: [u8; 4]) -> Option<u64> {
    let v = u32::from_le_bytes(bytes);
    if ((v.wrapping_add(0x4646_4646) | v.wrapping_sub(0x3030_3030)) & 0x8080_8080) != 0 {
        return None;
    }
    let val = ((v & 0x0f0f_0f0f).wrapping_mul((10 << 8) + 1)) >> 8;
    Some(u64::from(((val & 0x00ff_00ff).wrapping_mul((100 << 16) + 1)) >> 16))
}

#[inline]
fn parse_u64_ascii(mut bytes: &[u8]) -> Option<u64> {
    if bytes.is_empty() {
        return None;
    }
    if bytes.len() <= 19 {
        let mut acc = 0u64;
        while let Some((chunk, rest)) = bytes.split_first_chunk::<8>() {
            acc = acc * 100_000_000 + parse_u64_8_swar(*chunk)?;
            bytes = rest;
        }
        if let Some((chunk, rest)) = bytes.split_first_chunk::<4>() {
            acc = acc * 10_000 + parse_u64_4_swar(*chunk)?;
            bytes = rest;
        }
        for &b in bytes {
            let d = b.wrapping_sub(b'0');
            if d > 9 {
                return None;
            }
            acc = acc * 10 + u64::from(d);
        }
        return Some(acc);
    }
    let mut acc = 0u64;
    for &b in bytes {
        let d = b.wrapping_sub(b'0');
        if d > 9 {
            return None;
        }
        acc = acc.checked_mul(10)?.checked_add(u64::from(d))?;
    }
    Some(acc)
}

#[inline]
fn rfind_colon(bytes: &[u8]) -> Option<usize> {
    let mut rem = bytes;
    while let [rest @ .., b] = rem {
        if *b == b':' {
            return Some(rest.len());
        }
        rem = rest;
    }
    None
}

#[inline]
fn parse_trimmed_bookmark(raw: &str) -> Option<(BookmarkRef<'_>, &str)> {
    let text = trim_fast(raw);
    let bytes = text.as_bytes();
    let hlc_sep = rfind_colon(bytes)?;
    if hlc_sep == 0 {
        return None;
    }
    let head = bytes.get(..hlc_sep)?;
    let seq_sep = rfind_colon(head)?;
    if seq_sep == 0 {
        return None;
    }
    let origin_bytes = head.get(..seq_sep)?;
    let hlc = parse_u64_ascii(bytes.get(hlc_sep + 1..)?)?;
    let seq = parse_u64_ascii(head.get(seq_sep + 1..)?)?;
    let origin = text.get(..origin_bytes.len())?;
    let non_empty = origin_bytes.first().is_some_and(|&b| b > b' ' && b < 0x80)
        || origin_bytes.iter().any(|&b| b > b' ' && b < 0x80)
        || !origin.trim().is_empty();
    if !non_empty {
        return None;
    }
    Some((BookmarkRef { origin_node: origin, seq, hlc }, text))
}

impl<'a> BookmarkRef<'a> {
    #[inline]
    pub fn parse(raw: &'a str) -> Option<Self> {
        parse_trimmed_bookmark(raw).map(|(parsed, _)| parsed)
    }

    #[inline]
    pub fn is_newer_than(&self, other: Option<&BookmarkRef<'_>>) -> bool {
        match other {
            None => true,
            Some(current) => self.hlc > current.hlc || (self.hlc == current.hlc && self.seq > current.seq),
        }
    }

    #[inline]
    pub fn to_owned_bookmark(&self) -> CausalBookmark {
        CausalBookmark { origin_node: self.origin_node.to_owned(), seq: self.seq, hlc: self.hlc }
    }
}

impl CausalBookmark {
    #[inline]
    pub fn parse(raw: &str) -> Option<Self> {
        BookmarkRef::parse(raw).map(|parsed| parsed.to_owned_bookmark())
    }

    #[inline]
    pub fn borrowed(&self) -> BookmarkRef<'_> {
        BookmarkRef { origin_node: &self.origin_node, seq: self.seq, hlc: self.hlc }
    }

    #[inline]
    pub fn is_newer_than(&self, other: Option<&CausalBookmark>) -> bool {
        self.borrowed().is_newer_than(other.map(CausalBookmark::borrowed).as_ref())
    }
}

#[inline]
pub fn parse_bookmark(raw: Option<&str>) -> Option<CausalBookmark> {
    raw.and_then(CausalBookmark::parse)
}

pub fn affinity_expiry(raw: &str) -> Option<u64> {
    let (region, expiry) = trim_fast(raw).rsplit_once('.')?;
    if region.is_empty() {
        return None;
    }
    parse_u64_ascii(expiry.as_bytes())
}

fn unix_now() -> u64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |elapsed| elapsed.as_secs())
}

#[derive(Debug, Clone)]
struct Affinity {
    raw: Arc<str>,
    expires: u64,
}

#[derive(Debug, Clone)]
struct ScopedBookmark {
    raw: Arc<str>,
    parsed: CausalBookmark,
    expires_at: Instant,
}

#[derive(Debug, Default, Clone)]
pub struct BookmarkState {
    raw: Option<Arc<str>>,
    parsed: Option<CausalBookmark>,
    observed_expires_at: Option<Instant>,
    pinned: Option<(Arc<str>, CausalBookmark)>,
    scoped: HashMap<String, ScopedBookmark>,
    affinity: Option<Affinity>,
    last_status: Option<Arc<str>>,
}

impl BookmarkState {
    pub fn raw(&self) -> Option<&str> {
        self.raw.as_deref()
    }

    pub fn parsed(&self) -> Option<&CausalBookmark> {
        self.parsed.as_ref()
    }
}

#[derive(Debug, Clone, Default)]
pub struct BookmarkTracker {
    state: Arc<RwLock<BookmarkState>>,
    has_bookmarks: Arc<AtomicBool>,
    has_affinity: Arc<AtomicBool>,
}

impl BookmarkTracker {
    pub fn new(initial: Option<&str>) -> Self {
        let tracker = Self::default();
        tracker.set(initial);
        tracker
    }

    #[inline]
    pub(crate) fn has_bookmarks(&self) -> bool {
        self.has_bookmarks.load(Ordering::Acquire)
    }

    #[inline]
    pub(crate) fn has_affinity(&self) -> bool {
        self.has_affinity.load(Ordering::Acquire)
    }

    pub fn detached(&self) -> Self {
        let snapshot = self.state.read().unwrap_or_else(PoisonError::into_inner).clone();
        let has_bookmarks = snapshot.raw.is_some() || snapshot.pinned.is_some() || !snapshot.scoped.is_empty();
        let has_affinity = snapshot.affinity.is_some();
        Self {
            state: Arc::new(RwLock::new(snapshot)),
            has_bookmarks: Arc::new(AtomicBool::new(has_bookmarks)),
            has_affinity: Arc::new(AtomicBool::new(has_affinity)),
        }
    }

    pub fn get(&self) -> Option<Arc<str>> {
        if !self.has_bookmarks() {
            return None;
        }
        let now = Instant::now();
        let guard = self.state.read().unwrap_or_else(PoisonError::into_inner);
        let active_raw = match (&guard.raw, guard.observed_expires_at) {
            (Some(raw), Some(expires_at)) if now < expires_at => Some(raw.clone()),
            (Some(raw), None) => Some(raw.clone()),
            _ => None,
        };
        active_raw.or_else(|| guard.pinned.as_ref().map(|(raw, _)| raw.clone()))
    }

    pub fn active_for(&self, scope: Option<&str>) -> Option<Arc<str>> {
        if !self.has_bookmarks() {
            return None;
        }
        let now = Instant::now();
        let key = scope.unwrap_or("");
        let (expired_scoped, expired_global, result) = {
            let guard = self.state.read().unwrap_or_else(PoisonError::into_inner);
            let pinned = guard.pinned.as_ref();
            let scoped = guard.scoped.get(key);
            let global = if key.is_empty() { None } else { guard.scoped.get("") };
            let exp_scoped = scoped.is_some_and(|entry| now >= entry.expires_at);
            let exp_global = global.is_some_and(|entry| now >= entry.expires_at);
            let mut best: Option<(&Arc<str>, &CausalBookmark)> = None;
            for candidate in [
                scoped.filter(|entry| now < entry.expires_at).map(|entry| (&entry.raw, &entry.parsed)),
                global.filter(|entry| now < entry.expires_at).map(|entry| (&entry.raw, &entry.parsed)),
                pinned.map(|(raw, parsed)| (raw, parsed)),
            ]
            .into_iter()
            .flatten()
            {
                if best.is_none_or(|(_, cur)| candidate.1.is_newer_than(Some(cur))) {
                    best = Some(candidate);
                }
            }
            (exp_scoped, exp_global, best.map(|(raw, _)| raw.clone()))
        };
        if expired_scoped || expired_global {
            let mut guard = self.state.write().unwrap_or_else(PoisonError::into_inner);
            if expired_scoped && guard.scoped.get(key).is_some_and(|entry| now >= entry.expires_at) {
                guard.scoped.remove(key);
            }
            if expired_global && guard.scoped.get("").is_some_and(|entry| now >= entry.expires_at) {
                guard.scoped.remove("");
            }
        }
        result
    }

    pub fn parsed(&self) -> Option<CausalBookmark> {
        if !self.has_bookmarks() {
            return None;
        }
        let now = Instant::now();
        let guard = self.state.read().unwrap_or_else(PoisonError::into_inner);
        let active = match (&guard.parsed, guard.observed_expires_at) {
            (Some(parsed), Some(expires_at)) if now < expires_at => Some(parsed.clone()),
            (Some(parsed), None) => Some(parsed.clone()),
            _ => None,
        };
        active.or_else(|| guard.pinned.as_ref().map(|(_, parsed)| parsed.clone()))
    }

    pub fn set(&self, raw: Option<&str>) {
        let parsed = raw.and_then(parse_trimmed_bookmark);
        let (stored, owned) = match parsed {
            Some((bookmark, trimmed)) => (Some(Arc::<str>::from(trimmed)), Some(bookmark.to_owned_bookmark())),
            None => (None, None),
        };
        let has_value = stored.is_some();
        let mut guard = self.state.write().unwrap_or_else(PoisonError::into_inner);
        guard.pinned = stored.clone().zip(owned.clone());
        guard.raw = stored;
        guard.parsed = owned;
        guard.observed_expires_at = None;
        if guard.pinned.is_none() {
            guard.scoped.clear();
        }
        self.has_bookmarks.store(has_value, Ordering::Release);
    }

    pub fn last_status(&self) -> Option<Arc<str>> {
        self.state.read().ok().and_then(|state| state.last_status.clone())
    }

    pub(crate) fn note_status(&self, status: Option<&str>) {
        if let Ok(mut state) = self.state.write() {
            state.last_status = status.map(Arc::from);
        }
    }

    pub fn observe(&self, raw: &str) -> bool {
        self.observe_for(None, raw)
    }

    pub fn observe_for(&self, scope: Option<&str>, raw: &str) -> bool {
        let Some((candidate, trimmed)) = parse_trimmed_bookmark(raw) else {
            return false;
        };
        let now = Instant::now();
        let expires_at = now + DEFAULT_BOOKMARK_TTL;
        let key = scope.unwrap_or("");
        let mut guard = self.state.write().unwrap_or_else(PoisonError::into_inner);
        let mut updated = false;
        let mut shared_raw: Option<Arc<str>> = None;

        if let Some(existing) = guard.scoped.get_mut(key) {
            if now < existing.expires_at {
                if existing.raw.as_ref() == trimmed {
                    existing.expires_at = expires_at;
                } else if candidate.is_newer_than(Some(&existing.parsed.borrowed())) {
                    let raw_arc = shared_raw.get_or_insert_with(|| Arc::from(trimmed)).clone();
                    existing.raw = raw_arc;
                    if existing.parsed.origin_node != candidate.origin_node {
                        existing.parsed.origin_node.clear();
                        existing.parsed.origin_node.push_str(candidate.origin_node);
                    }
                    existing.parsed.seq = candidate.seq;
                    existing.parsed.hlc = candidate.hlc;
                    existing.expires_at = expires_at;
                    updated = true;
                }
            } else {
                let raw_arc = shared_raw.get_or_insert_with(|| Arc::from(trimmed)).clone();
                existing.raw = raw_arc;
                if existing.parsed.origin_node != candidate.origin_node {
                    existing.parsed.origin_node.clear();
                    existing.parsed.origin_node.push_str(candidate.origin_node);
                }
                existing.parsed.seq = candidate.seq;
                existing.parsed.hlc = candidate.hlc;
                existing.expires_at = expires_at;
                updated = true;
            }
        } else {
            if guard.scoped.len() >= MAX_SCOPED_BOOKMARKS {
                guard.scoped.retain(|_, entry| now < entry.expires_at);
                if guard.scoped.len() >= MAX_SCOPED_BOOKMARKS {
                    guard.scoped.clear();
                }
            }
            let raw_arc = shared_raw.get_or_insert_with(|| Arc::from(trimmed)).clone();
            guard.scoped.insert(
                key.to_owned(),
                ScopedBookmark { raw: raw_arc, parsed: candidate.to_owned_bookmark(), expires_at },
            );
            updated = true;
        }

        let latest_active = guard.observed_expires_at.is_none_or(|exp| now < exp);
        let latest_parsed = if latest_active { guard.parsed.as_ref() } else { None };
        if !latest_active || candidate.is_newer_than(latest_parsed.map(CausalBookmark::borrowed).as_ref()) {
            let raw_arc = shared_raw.unwrap_or_else(|| Arc::from(trimmed));
            guard.raw = Some(raw_arc);
            match guard.parsed.as_mut() {
                Some(existing) => {
                    if existing.origin_node != candidate.origin_node {
                        existing.origin_node.clear();
                        existing.origin_node.push_str(candidate.origin_node);
                    }
                    existing.seq = candidate.seq;
                    existing.hlc = candidate.hlc;
                }
                None => guard.parsed = Some(candidate.to_owned_bookmark()),
            }
            guard.observed_expires_at = Some(expires_at);
            updated = true;
        } else if guard.raw.as_deref() == Some(trimmed) && guard.observed_expires_at.is_some() {
            guard.observed_expires_at = Some(expires_at);
        }
        if updated {
            self.has_bookmarks.store(true, Ordering::Release);
        }
        updated
    }

    pub fn affinity(&self) -> Option<Arc<str>> {
        if !self.has_affinity() {
            return None;
        }
        let now = unix_now();
        {
            let guard = self.state.read().unwrap_or_else(PoisonError::into_inner);
            match &guard.affinity {
                None => return None,
                Some(current) if current.expires > now => return Some(current.raw.clone()),
                Some(_) => {}
            }
        }
        let mut guard = self.state.write().unwrap_or_else(PoisonError::into_inner);
        if guard.affinity.as_ref().is_some_and(|current| current.expires <= now) {
            guard.affinity = None;
            self.has_affinity.store(false, Ordering::Release);
        }
        guard.affinity.as_ref().map(|current| current.raw.clone())
    }

    pub fn observe_affinity(&self, raw: &str) -> bool {
        let Some(expires) = affinity_expiry(raw) else {
            return false;
        };
        let text = trim_fast(raw);
        let now = unix_now();
        let mut guard = self.state.write().unwrap_or_else(PoisonError::into_inner);
        if guard.affinity.as_ref().is_some_and(|current| current.expires <= now) {
            guard.affinity = None;
            self.has_affinity.store(false, Ordering::Release);
        }
        if expires <= now || guard.affinity.as_ref().is_some_and(|current| current.expires > expires || &*current.raw == text) {
            return false;
        }
        guard.affinity = Some(Affinity { raw: Arc::from(text), expires });
        self.has_affinity.store(true, Ordering::Release);
        true
    }
}
