use std::sync::{Arc, PoisonError, RwLock};
use std::time::{SystemTime, UNIX_EPOCH};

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

#[derive(Debug, Default, Clone)]
pub struct BookmarkState {
    raw: Option<Arc<str>>,
    parsed: Option<CausalBookmark>,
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
}

impl BookmarkTracker {
    pub fn new(initial: Option<&str>) -> Self {
        let tracker = Self::default();
        tracker.set(initial);
        tracker
    }

    pub fn detached(&self) -> Self {
        let snapshot = self.state.read().unwrap_or_else(PoisonError::into_inner).clone();
        Self { state: Arc::new(RwLock::new(snapshot)) }
    }

    pub fn get(&self) -> Option<Arc<str>> {
        self.state.read().unwrap_or_else(PoisonError::into_inner).raw.clone()
    }

    pub fn parsed(&self) -> Option<CausalBookmark> {
        self.state.read().unwrap_or_else(PoisonError::into_inner).parsed.clone()
    }

    pub fn set(&self, raw: Option<&str>) {
        let parsed = parse_bookmark(raw);
        let stored = match (&parsed, raw) {
            (Some(_), Some(text)) => Some(Arc::<str>::from(text.trim())),
            _ => None,
        };
        let mut guard = self.state.write().unwrap_or_else(PoisonError::into_inner);
        guard.raw = stored;
        guard.parsed = parsed;
    }

    pub fn observe(&self, raw: &str) -> bool {
        let candidate = {
            let guard = self.state.read().unwrap_or_else(PoisonError::into_inner);
            if guard.raw.as_deref() == Some(raw) {
                return false;
            }
            match BookmarkRef::parse(raw) {
                Some(candidate) if candidate.is_newer_than(guard.parsed.as_ref().map(CausalBookmark::borrowed).as_ref()) => candidate,
                _ => return false,
            }
        };
        let mut guard = self.state.write().unwrap_or_else(PoisonError::into_inner);
        if !candidate.is_newer_than(guard.parsed.as_ref().map(CausalBookmark::borrowed).as_ref()) {
            return false;
        }
        guard.raw = Some(Arc::from(raw.trim()));
        guard.parsed = Some(candidate.to_owned_bookmark());
        true
    }

    pub fn affinity(&self) -> Option<Arc<str>> {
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
        true
    }
}
