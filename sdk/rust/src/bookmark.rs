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

fn number(text: &str) -> Option<u64> {
    if text.is_empty() || !text.bytes().all(|byte| byte.is_ascii_digit()) {
        return None;
    }
    text.parse().ok()
}

impl<'a> BookmarkRef<'a> {
    pub fn parse(raw: &'a str) -> Option<Self> {
        let text = raw.trim();
        let hlc_sep = text.rfind(':').filter(|&at| at > 0)?;
        let head = text.get(..hlc_sep)?;
        let seq_sep = head.rfind(':').filter(|&at| at > 0)?;
        let origin = head.get(..seq_sep)?;
        if origin.trim().is_empty() {
            return None;
        }
        let seq = number(head.get(seq_sep + 1..)?)?;
        let hlc = number(text.get(hlc_sep + 1..)?)?;
        Some(Self { origin_node: origin, seq, hlc })
    }

    pub fn is_newer_than(&self, other: Option<&BookmarkRef<'_>>) -> bool {
        match other {
            None => true,
            Some(current) => self.hlc > current.hlc || (self.hlc == current.hlc && self.seq > current.seq),
        }
    }

    pub fn to_owned_bookmark(&self) -> CausalBookmark {
        CausalBookmark { origin_node: self.origin_node.to_owned(), seq: self.seq, hlc: self.hlc }
    }
}

impl CausalBookmark {
    pub fn parse(raw: &str) -> Option<Self> {
        BookmarkRef::parse(raw).map(|parsed| parsed.to_owned_bookmark())
    }

    pub fn borrowed(&self) -> BookmarkRef<'_> {
        BookmarkRef { origin_node: &self.origin_node, seq: self.seq, hlc: self.hlc }
    }

    pub fn is_newer_than(&self, other: Option<&CausalBookmark>) -> bool {
        self.borrowed().is_newer_than(other.map(CausalBookmark::borrowed).as_ref())
    }
}

pub fn parse_bookmark(raw: Option<&str>) -> Option<CausalBookmark> {
    raw.and_then(CausalBookmark::parse)
}

pub fn affinity_expiry(raw: &str) -> Option<u64> {
    let (region, expiry) = raw.trim().rsplit_once('.')?;
    if region.is_empty() {
        return None;
    }
    number(expiry)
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
    has_state: Arc<AtomicBool>,
}

impl BookmarkTracker {
    pub fn new(initial: Option<&str>) -> Self {
        let tracker = Self::default();
        tracker.set(initial);
        tracker
    }

    pub fn detached(&self) -> Self {
        let snapshot = self.state.read().unwrap_or_else(PoisonError::into_inner).clone();
        let has = snapshot.raw.is_some()
            || snapshot.pinned.is_some()
            || !snapshot.scoped.is_empty()
            || snapshot.affinity.is_some();
        Self { state: Arc::new(RwLock::new(snapshot)), has_state: Arc::new(AtomicBool::new(has)) }
    }

    pub fn get(&self) -> Option<Arc<str>> {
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
        if !self.has_state.load(Ordering::Acquire) {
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
        let parsed = parse_bookmark(raw);
        let stored = match (&parsed, raw) {
            (Some(_), Some(text)) => Some(Arc::<str>::from(text.trim())),
            _ => None,
        };
        let mut guard = self.state.write().unwrap_or_else(PoisonError::into_inner);
        guard.pinned = stored.clone().zip(parsed.clone());
        guard.raw = stored;
        guard.parsed = parsed;
        guard.observed_expires_at = None;
        if guard.pinned.is_none() {
            guard.scoped.clear();
        }
        let has = guard.pinned.is_some() || guard.affinity.is_some();
        self.has_state.store(has, Ordering::Release);
    }

    pub fn observe(&self, raw: &str) -> bool {
        self.observe_for(None, raw)
    }

    pub fn observe_for(&self, scope: Option<&str>, raw: &str) -> bool {
        let Some(candidate) = BookmarkRef::parse(raw) else {
            return false;
        };
        let now = Instant::now();
        let expires_at = now + DEFAULT_BOOKMARK_TTL;
        let trimmed = raw.trim();
        let key = scope.unwrap_or("");
        let mut guard = self.state.write().unwrap_or_else(PoisonError::into_inner);
        let mut updated = false;

        let scoped_active = guard.scoped.get(key).filter(|entry| now < entry.expires_at);
        if let Some(existing) = scoped_active {
            if existing.raw.as_ref() == trimmed {
                if let Some(entry) = guard.scoped.get_mut(key) {
                    entry.expires_at = expires_at;
                }
            } else if candidate.is_newer_than(Some(&existing.parsed.borrowed())) {
                guard.scoped.insert(
                    key.to_owned(),
                    ScopedBookmark { raw: Arc::from(trimmed), parsed: candidate.to_owned_bookmark(), expires_at },
                );
                updated = true;
            }
        } else {
            if guard.scoped.len() >= MAX_SCOPED_BOOKMARKS {
                guard.scoped.retain(|_, entry| now < entry.expires_at);
                if guard.scoped.len() >= MAX_SCOPED_BOOKMARKS {
                    guard.scoped.clear();
                }
            }
            guard.scoped.insert(
                key.to_owned(),
                ScopedBookmark { raw: Arc::from(trimmed), parsed: candidate.to_owned_bookmark(), expires_at },
            );
            updated = true;
        }

        let latest_active = guard.observed_expires_at.is_none_or(|exp| now < exp);
        let latest_parsed = if latest_active { guard.parsed.as_ref() } else { None };
        if !latest_active || candidate.is_newer_than(latest_parsed.map(CausalBookmark::borrowed).as_ref()) {
            guard.raw = Some(Arc::from(trimmed));
            guard.parsed = Some(candidate.to_owned_bookmark());
            guard.observed_expires_at = Some(expires_at);
            updated = true;
        } else if guard.raw.as_deref() == Some(trimmed) && guard.observed_expires_at.is_some() {
            guard.observed_expires_at = Some(expires_at);
        }
        self.has_state.store(true, Ordering::Release);

        updated
    }

    pub fn affinity(&self) -> Option<Arc<str>> {
        if !self.has_state.load(Ordering::Acquire) {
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
        }
        guard.affinity.as_ref().map(|current| current.raw.clone())
    }

    pub fn observe_affinity(&self, raw: &str) -> bool {
        let Some(expires) = affinity_expiry(raw) else {
            return false;
        };
        let text = raw.trim();
        let now = unix_now();
        let mut guard = self.state.write().unwrap_or_else(PoisonError::into_inner);
        if guard.affinity.as_ref().is_some_and(|current| current.expires <= now) {
            guard.affinity = None;
        }
        if expires <= now || guard.affinity.as_ref().is_some_and(|current| current.expires > expires || &*current.raw == text) {
            return false;
        }
        guard.affinity = Some(Affinity { raw: Arc::from(text), expires });
        self.has_state.store(true, Ordering::Release);
        true
    }
}
