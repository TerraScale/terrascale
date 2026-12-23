use reqwest::header::HeaderValue;
use serde::Deserialize;
use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex, PoisonError};
use std::time::{SystemTime, UNIX_EPOCH};

use crate::error::{SdkError, SdkResult};
use crate::path::trim_trailing_slashes;

pub const READ_TOKEN_HEADER: &str = "x-terrascale-read-token";

const DEFAULT_FILES_URL: &str = "https://files.terrascale.tech";
const READ_TOKEN_MARGIN_SECONDS: i64 = 30;
const MAX_READ_TOKEN_LENGTH: usize = 4096;

#[derive(Deserialize)]
struct ReadTokenClaims {
    p: String,
    s: String,
    exp: i64,
}

#[derive(Clone)]
pub(crate) struct CachedReadToken {
    pub project_id: Arc<str>,
    pub raw: Arc<str>,
    pub header: HeaderValue,
    exp: i64,
}

#[derive(Default)]
struct ReadTokenState {
    entries: HashMap<Arc<str>, CachedReadToken>,
    inferred_project: Option<Arc<str>>,
    owner: Option<Arc<str>>,
    epoch: u64,
}

#[derive(Clone, Default)]
pub(crate) struct ReadTokenCache {
    state: Arc<Mutex<ReadTokenState>>,
    epoch: Arc<AtomicU64>,
    has_entries: Arc<AtomicBool>,
}

impl std::fmt::Debug for ReadTokenCache {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("ReadTokenCache").finish_non_exhaustive()
    }
}

fn unix_now_seconds() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_or(0, |elapsed| i64::try_from(elapsed.as_secs()).unwrap_or(i64::MAX))
}

fn b64url_value(byte: u8) -> Option<u8> {
    match byte {
        b'A'..=b'Z' => Some(byte - b'A'),
        b'a'..=b'z' => Some(byte - b'a' + 26),
        b'0'..=b'9' => Some(byte - b'0' + 52),
        b'-' => Some(62),
        b'_' => Some(63),
        _ => None,
    }
}

fn decode_base64url(input: &str) -> Option<Vec<u8>> {
    let bytes = input.as_bytes();
    if bytes.is_empty() || bytes.len() % 4 == 1 {
        return None;
    }
    let mut out = Vec::with_capacity((bytes.len() / 4) * 3 + 2);
    let (chunks, rem) = bytes.as_chunks::<4>();
    for &[c0, c1, c2, c3] in chunks {
        let a = b64url_value(c0)?;
        let b = b64url_value(c1)?;
        let c = b64url_value(c2)?;
        let d = b64url_value(c3)?;
        out.push((a << 2) | (b >> 4));
        out.push((b << 4) | (c >> 2));
        out.push((c << 6) | d);
    }
    match rem {
        [] => {}
        &[r0, r1] => {
            let a = b64url_value(r0)?;
            let b = b64url_value(r1)?;
            out.push((a << 2) | (b >> 4));
        }
        &[r0, r1, r2] => {
            let a = b64url_value(r0)?;
            let b = b64url_value(r1)?;
            let c = b64url_value(r2)?;
            out.push((a << 2) | (b >> 4));
            out.push((b << 4) | (c >> 2));
        }
        _ => return None,
    }
    Some(out)
}

fn parse_read_token(raw: &str) -> Option<(&str, ReadTokenClaims, HeaderValue)> {
    let trimmed = raw.trim();
    if trimmed.is_empty() || trimmed.len() > MAX_READ_TOKEN_LENGTH {
        return None;
    }
    let mut parts = trimmed.split('.');
    let version = parts.next()?;
    let encoded_payload = parts.next()?;
    let signature = parts.next()?;
    if version != "v0" || encoded_payload.is_empty() || signature.is_empty() || parts.next().is_some() {
        return None;
    }
    let payload_bytes = decode_base64url(encoded_payload)?;
    let claims: ReadTokenClaims = serde_json::from_slice(&payload_bytes).ok()?;
    if claims.p.is_empty() || claims.s != "read" || claims.exp <= 0 {
        return None;
    }
    let mut header = HeaderValue::from_str(&format!("Bearer {trimmed}")).ok()?;
    header.set_sensitive(true);
    Some((trimmed, claims, header))
}

impl ReadTokenCache {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn epoch(&self) -> u64 {
        self.epoch.load(Ordering::Acquire)
    }

    pub fn observe_for_epoch(&self, raw: &str, inferred: bool, owner: Option<&Arc<str>>, expected_epoch: u64) -> bool {
        let Some((trimmed, claims, header)) = parse_read_token(raw) else {
            return false;
        };
        let now = unix_now_seconds();
        if claims.exp.saturating_sub(now) <= READ_TOKEN_MARGIN_SECONDS {
            return false;
        }
        let mut guard = self.state.lock().unwrap_or_else(PoisonError::into_inner);
        if guard.epoch != expected_epoch {
            return false;
        }
        if guard.owner.as_ref() != owner {
            guard.entries.clear();
            guard.inferred_project = None;
            guard.owner = owner.cloned();
        }
        if let Some(existing) = guard.entries.get(claims.p.as_str()) {
            if existing.exp > claims.exp && existing.exp.saturating_sub(now) > READ_TOKEN_MARGIN_SECONDS {
                if inferred {
                    guard.inferred_project = Some(existing.project_id.clone());
                }
                return false;
            }
        }
        let project_id: Arc<str> = Arc::from(claims.p.as_str());
        let entry = CachedReadToken {
            project_id: project_id.clone(),
            raw: Arc::from(trimmed),
            header,
            exp: claims.exp,
        };
        guard.entries.insert(project_id.clone(), entry);
        if inferred {
            guard.inferred_project = Some(project_id);
        }
        self.has_entries.store(true, Ordering::Release);
        true
    }

    pub fn get(&self, project_id: Option<&str>, owner: Option<&Arc<str>>) -> Option<CachedReadToken> {
        if !self.has_entries.load(Ordering::Acquire) {
            return None;
        }
        let mut guard = self.state.lock().unwrap_or_else(PoisonError::into_inner);
        if guard.owner.as_ref() != owner {
            return None;
        }
        let entry = {
            let key = match project_id.filter(|p| !p.is_empty()) {
                Some(id) => id,
                None => guard.inferred_project.as_deref()?,
            };
            guard.entries.get(key)?.clone()
        };
        if entry.exp.saturating_sub(unix_now_seconds()) <= READ_TOKEN_MARGIN_SECONDS {
            guard.entries.remove(entry.project_id.as_ref());
            if guard.inferred_project.as_deref() == Some(entry.project_id.as_ref()) {
                guard.inferred_project = None;
            }
            if guard.entries.is_empty() {
                self.has_entries.store(false, Ordering::Release);
            }
            return None;
        }
        Some(entry)
    }

    pub fn evict(&self, project_id: &str, raw: &str) {
        if !self.has_entries.load(Ordering::Acquire) {
            return;
        }
        let mut guard = self.state.lock().unwrap_or_else(PoisonError::into_inner);
        if guard.entries.get(project_id).is_some_and(|entry| entry.raw.as_ref() == raw) {
            guard.entries.remove(project_id);
            if guard.inferred_project.as_deref() == Some(project_id) {
                guard.inferred_project = None;
            }
            if guard.entries.is_empty() {
                self.has_entries.store(false, Ordering::Release);
            }
        }
    }

    pub fn clear(&self) {
        let mut guard = self.state.lock().unwrap_or_else(PoisonError::into_inner);
        guard.entries.clear();
        guard.inferred_project = None;
        guard.epoch = guard.epoch.wrapping_add(1);
        self.epoch.store(guard.epoch, Ordering::Release);
        self.has_entries.store(false, Ordering::Release);
    }
}

pub(crate) fn is_inferred_project_path(path: &str) -> bool {
    path.starts_with("/databases/") || path.starts_with("/buckets/")
}

fn http_host(raw: &str) -> Option<&str> {
    let rest = if raw.get(..8).is_some_and(|prefix| prefix.eq_ignore_ascii_case("https://")) {
        raw.get(8..)?
    } else if raw.get(..7).is_some_and(|prefix| prefix.eq_ignore_ascii_case("http://")) {
        raw.get(7..)?
    } else {
        return None;
    };
    let authority = rest.split(['/', '?', '#']).next()?;
    if authority.is_empty() {
        return None;
    }
    let host_port = authority.rsplit('@').next()?;
    let host = if host_port.starts_with('[') {
        let end = host_port.find(']')?;
        host_port.get(..=end)?
    } else {
        host_port.split(':').next()?
    };
    if host.is_empty() {
        return None;
    }
    Some(host)
}

pub(crate) fn resolve_files_url(base_url: &str, explicit: Option<&str>) -> SdkResult<String> {
    if let Some(raw) = explicit.map(str::trim).filter(|value| !value.is_empty()) {
        if http_host(raw).is_none() {
            return Err(SdkError::validation_error("ClientOptions.files_url must be an absolute http or https URL."));
        }
        return Ok(trim_trailing_slashes(raw).to_owned());
    }
    if let Some(host) = http_host(base_url.trim()) {
        if host.eq_ignore_ascii_case("terrascale.tech") || host.eq_ignore_ascii_case("www.terrascale.tech") {
            return Ok(String::from(DEFAULT_FILES_URL));
        }
    }
    Ok(trim_trailing_slashes(base_url).to_owned())
}
