use std::borrow::Cow;
use std::collections::{HashMap, VecDeque};
use std::net::IpAddr;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, PoisonError};
use std::time::{Duration, Instant};

use crate::error::{ErrorKind, SdkError};
use crate::path::trim_trailing_slashes;

pub const REGIONS_HEADER: &str = "x-terrascale-regions";

const REGION_HINT_TTL: Duration = Duration::from_secs(5 * 60);
const REGION_HINT_MAX_ENTRIES: usize = 1024;

#[derive(Clone)]
struct RegionHintEntry {
    origin: Arc<str>,
    expires_at: Instant,
}

#[derive(Default)]
struct RegionHintState {
    entries: HashMap<String, RegionHintEntry>,
    order: VecDeque<String>,
}

#[derive(Clone)]
pub(crate) struct RegionHintCache {
    base_url: String,
    region_urls: HashMap<String, Arc<str>>,
    state: Arc<Mutex<RegionHintState>>,
    has_entries: Arc<AtomicBool>,
}

impl std::fmt::Debug for RegionHintCache {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("RegionHintCache").finish_non_exhaustive()
    }
}

impl RegionHintCache {
    pub fn new(base_url: &str, region_urls: &HashMap<String, String>) -> Self {
        let mut normalized = HashMap::with_capacity(region_urls.len());
        for (region, url) in region_urls {
            if let Some(label) = normalize_region_label(region) {
                let trimmed = url.trim();
                if is_http_url(trimmed) {
                    normalized.insert(label, Arc::from(trim_trailing_slashes(trimmed)));
                }
            }
        }
        Self {
            base_url: trim_trailing_slashes(base_url).to_owned(),
            region_urls: normalized,
            state: Arc::new(Mutex::new(RegionHintState::default())),
            has_entries: Arc::new(AtomicBool::new(false)),
        }
    }

    pub fn get(&self, db_key: &str) -> Option<Arc<str>> {
        if !self.has_entries.load(Ordering::Acquire) {
            return None;
        }
        let now = Instant::now();
        let mut guard = self.state.lock().unwrap_or_else(PoisonError::into_inner);
        let expired = match guard.entries.get(db_key) {
            Some(entry) if entry.expires_at > now => return Some(entry.origin.clone()),
            Some(_) => true,
            None => false,
        };
        if expired {
            guard.entries.remove(db_key);
            guard.order.retain(|key| key != db_key);
            if guard.entries.is_empty() {
                self.has_entries.store(false, Ordering::Release);
            }
        }
        None
    }

    pub fn observe(&self, db_key: &str, raw_header: &str) {
        let Some(region) = parse_first_region(raw_header) else {
            return;
        };
        let Some(origin) = resolve_regional_origin(&self.base_url, &region, &self.region_urls) else {
            return;
        };
        if origin.as_ref() == self.base_url.as_str() {
            return;
        }
        let now = Instant::now();
        let Some(expires_at) = now.checked_add(REGION_HINT_TTL) else {
            return;
        };
        let mut guard = self.state.lock().unwrap_or_else(PoisonError::into_inner);
        if let Some(existing) = guard.entries.get_mut(db_key) {
            existing.origin = origin;
            existing.expires_at = expires_at;
            return;
        }
        if guard.entries.len() >= REGION_HINT_MAX_ENTRIES {
            prune_expired(&mut guard, now);
            while guard.entries.len() >= REGION_HINT_MAX_ENTRIES {
                let Some(oldest) = guard.order.pop_front() else {
                    break;
                };
                guard.entries.remove(&oldest);
            }
        }
        let owned = db_key.to_owned();
        guard.order.push_back(owned.clone());
        guard.entries.insert(owned, RegionHintEntry { origin, expires_at });
        self.has_entries.store(true, Ordering::Release);
    }

    pub fn evict(&self, db_key: &str, origin: &str) {
        if !self.has_entries.load(Ordering::Acquire) {
            return;
        }
        let mut guard = self.state.lock().unwrap_or_else(PoisonError::into_inner);
        if guard.entries.get(db_key).is_some_and(|entry| entry.origin.as_ref() == origin) {
            guard.entries.remove(db_key);
            guard.order.retain(|key| key != db_key);
            if guard.entries.is_empty() {
                self.has_entries.store(false, Ordering::Release);
            }
        }
    }
}

fn prune_expired(state: &mut RegionHintState, now: Instant) {
    state.entries.retain(|_, entry| entry.expires_at > now);
    state.order.retain(|key| state.entries.contains_key(key));
}

fn route_key(project: &str, database: &str) -> String {
    let mut key = String::with_capacity(project.len() + database.len() + 1);
    key.push_str(project);
    key.push('/');
    key.push_str(database);
    key
}

pub(crate) fn database_route_key(path: &str) -> Option<String> {
    let route = path.split('?').next().unwrap_or(path).trim_start_matches('/');
    if route.is_empty() {
        return None;
    }
    let mut parts = route.split('/');
    let first = parts.next()?;
    if first == "databases" {
        let db = parts.next().filter(|s| !s.is_empty())?;
        return Some(route_key("", &decode_percent(db)));
    }
    if first == "projects" {
        let project = parts.next().filter(|s| !s.is_empty())?;
        let second = parts.next()?;
        if second != "databases" {
            return None;
        }
        let db = parts.next().filter(|s| !s.is_empty())?;
        return Some(route_key(&decode_percent(project), &decode_percent(db)));
    }
    None
}

pub(crate) fn parse_first_region(raw: &str) -> Option<String> {
    for part in raw.split(',') {
        if let Some(region) = normalize_region_label(part) {
            return Some(region);
        }
    }
    None
}

pub(crate) fn resolve_regional_origin(
    base_url: &str,
    region: &str,
    region_urls: &HashMap<String, Arc<str>>,
) -> Option<Arc<str>> {
    let normalized = normalize_region_label(region)?;
    if let Some(override_url) = region_urls.get(&normalized) {
        return Some(override_url.clone());
    }
    let trimmed = base_url.trim();
    let (scheme, rest) = if let Some(r) = trimmed.get(..8).filter(|p| p.eq_ignore_ascii_case("https://")).and_then(|_| trimmed.get(8..)) {
        ("https://", r)
    } else {
        let r = trimmed.get(..7).filter(|p| p.eq_ignore_ascii_case("http://")).and_then(|_| trimmed.get(7..))?;
        ("http://", r)
    };
    let authority_end = rest.find(['/', '?', '#']).unwrap_or(rest.len());
    let authority = rest.get(..authority_end)?;
    let tail = rest.get(authority_end..).unwrap_or("");
    if authority.is_empty() || authority.contains('@') {
        return None;
    }
    if authority.starts_with('[') {
        return None;
    }
    let (raw_host, port_part) = match authority.find(':') {
        Some(idx) => (authority.get(..idx)?, authority.get(idx..).unwrap_or("")),
        None => (authority, ""),
    };
    let lower_host = raw_host.to_ascii_lowercase();
    if lower_host.is_empty()
        || lower_host == "localhost"
        || lower_host.ends_with(".localhost")
        || !lower_host.contains('.')
        || lower_host.parse::<IpAddr>().is_ok()
    {
        return None;
    }
    let host = lower_host
        .strip_prefix("www.")
        .filter(|without_www| without_www.contains('.'))
        .unwrap_or(lower_host.as_str());
    let prefix = format!("{normalized}.");
    if host.starts_with(&prefix) {
        return None;
    }
    let derived = format!("{scheme}{normalized}.{host}{port_part}{tail}");
    Some(Arc::from(trim_trailing_slashes(&derived)))
}

pub(crate) fn is_pin_fallback_error(error: &SdkError) -> bool {
    matches!(error.kind, ErrorKind::Network | ErrorKind::Timeout)
        || (error.kind == ErrorKind::Http && error.status.is_some_and(|code| code >= 500))
}

fn normalize_region_label(raw: &str) -> Option<String> {
    let trimmed = raw.trim().to_ascii_lowercase();
    let bytes = trimmed.as_bytes();
    if bytes.is_empty() || bytes.len() > 63 || bytes.first() == Some(&b'-') || bytes.last() == Some(&b'-') {
        return None;
    }
    if bytes.iter().all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || *b == b'-') {
        Some(trimmed)
    } else {
        None
    }
}

fn is_http_url(raw: &str) -> bool {
    let rest = if raw.get(..8).is_some_and(|p| p.eq_ignore_ascii_case("https://")) {
        raw.get(8..)
    } else if raw.get(..7).is_some_and(|p| p.eq_ignore_ascii_case("http://")) {
        raw.get(7..)
    } else {
        None
    };
    rest.and_then(|r| r.split(['/', '?', '#']).next()).is_some_and(|authority| !authority.is_empty())
}

fn decode_percent(input: &str) -> Cow<'_, str> {
    if !input.contains('%') {
        return Cow::Borrowed(input);
    }
    let bytes = input.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes.get(i) == Some(&b'%') {
            if let (Some(&hi), Some(&lo)) = (bytes.get(i + 1), bytes.get(i + 2)) {
                if let (Some(h), Some(l)) = (hex_val(hi), hex_val(lo)) {
                    out.push((h << 4) | l);
                    i += 3;
                    continue;
                }
            }
        }
        if let Some(&b) = bytes.get(i) {
            out.push(b);
        }
        i += 1;
    }
    String::from_utf8(out).map_or(Cow::Borrowed(input), Cow::Owned)
}

fn hex_val(byte: u8) -> Option<u8> {
    match byte {
        b'0'..=b'9' => Some(byte - b'0'),
        b'a'..=b'f' => Some(byte - b'a' + 10),
        b'A'..=b'F' => Some(byte - b'A' + 10),
        _ => None,
    }
}
