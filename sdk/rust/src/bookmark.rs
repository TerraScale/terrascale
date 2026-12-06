use std::sync::{Arc, PoisonError, RwLock};

pub const BOOKMARK_HEADER: &str = "x-terrascale-bookmark";
pub const BOOKMARK_STATUS_HEADER: &str = "x-terrascale-bookmark-status";
pub const REQUEST_ID_HEADER: &str = "x-request-id";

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

const SEVEN: u64 = 0x7F7F_7F7F_7F7F_7F7F;
const NIBBLE: u64 = 0x0F0F_0F0F_0F0F_0F0F;
const HIGH_NIBBLE: u64 = 0xF0F0_F0F0_F0F0_F0F0;
const ZEROS: u64 = 0x3030_3030_3030_3030;

fn word_at(bytes: &[u8], at: usize) -> Option<u64> {
    bytes.get(at..at.checked_add(8)?).and_then(|slice| <[u8; 8]>::try_from(slice).ok()).map(u64::from_le_bytes)
}

#[inline(always)]
fn convert(word: u64) -> u64 {
    let digits = word & NIBBLE;
    let pairs = (digits.wrapping_mul(10).wrapping_add(digits >> 8)) & 0x00FF_00FF_00FF_00FF;
    let quads = (pairs.wrapping_mul(100).wrapping_add(pairs >> 16)) & 0x0000_FFFF_0000_FFFF;
    (quads.wrapping_mul(10_000).wrapping_add(quads >> 32)) & 0xFFFF_FFFF
}

fn eight_digits(word: u64) -> Option<u64> {
    let digits = word & NIBBLE;
    if word & HIGH_NIBBLE != ZEROS || digits.wrapping_add(0x0606_0606_0606_0606) & HIGH_NIBBLE != 0 {
        return None;
    }
    Some(convert(word))
}

#[inline(always)]
fn non_digits(word: u64) -> u64 {
    let shifted = word ^ ZEROS;
    ((shifted & SEVEN).wrapping_add(0x7676_7676_7676_7676) | shifted) & !SEVEN
}

fn slow_tail(bytes: &[u8], end: usize) -> Option<(u64, usize)> {
    let head = bytes.get(..end)?;
    let sep = head.iter().rposition(|byte| !byte.is_ascii_digit())?;
    digits(head.get(sep + 1..)?).map(|value| (value, sep))
}

#[inline(always)]
fn tail_number(bytes: &[u8], end: usize) -> Option<(u64, usize)> {
    let mut at = end;
    let mut value = 0u64;
    let mut scale = 1u64;
    let mut count = 0usize;
    while at >= 8 {
        let word = word_at(bytes, at - 8)?;
        let stops = non_digits(word);
        if stops == 0 {
            if count + 8 > 19 {
                return slow_tail(bytes, end);
            }
            value += convert(word) * scale;
            scale *= 100_000_000;
            count += 8;
            at -= 8;
            continue;
        }
        let last = 7 - (stops.leading_zeros() / 8) as usize;
        let taken = 7 - last;
        if count + taken == 0 {
            return None;
        }
        if count + taken > 19 {
            return slow_tail(bytes, end);
        }
        if taken > 0 {
            let low = u64::MAX >> (8 * taken);
            value += convert((word & !low) | (ZEROS & low)) * scale;
        }
        return Some((value, at - 8 + last));
    }
    while let Some(&byte) = at.checked_sub(1).and_then(|prev| bytes.get(prev)) {
        if !byte.is_ascii_digit() {
            break;
        }
        if count == 19 {
            return slow_tail(bytes, end);
        }
        value += u64::from(byte - b'0') * scale;
        scale = scale.saturating_mul(10);
        count += 1;
        at -= 1;
    }
    (count > 0 && at > 0).then(|| (value, at - 1))
}

fn solid(byte: u8) -> bool {
    byte > b' ' && byte < 0x7F
}

fn solid_ends(bytes: &[u8]) -> bool {
    matches!((bytes.first(), bytes.last()), (Some(&first), Some(&last)) if solid(first) && solid(last))
}

fn digit(byte: u8) -> Option<u64> {
    let value = byte.wrapping_sub(b'0');
    (value <= 9).then_some(u64::from(value))
}

fn digits(bytes: &[u8]) -> Option<u64> {
    if bytes.is_empty() {
        return None;
    }
    if bytes.len() > 19 {
        return bytes.iter().try_fold(0u64, |value, &byte| value.checked_mul(10)?.checked_add(digit(byte)?));
    }
    let head = bytes.len() % 8;
    let mut value = 0u64;
    for &byte in bytes.get(..head)? {
        value = value * 10 + digit(byte)?;
    }
    let mut at = head;
    while at < bytes.len() {
        value = value * 100_000_000 + eight_digits(word_at(bytes, at)?)?;
        at += 8;
    }
    Some(value)
}

impl<'a> BookmarkRef<'a> {
    pub fn parse(raw: &'a str) -> Option<Self> {
        let text = if solid_ends(raw.as_bytes()) { raw } else { raw.trim() };
        let bytes = text.as_bytes();
        let (hlc, hlc_sep) = tail_number(bytes, bytes.len())?;
        if bytes.get(hlc_sep) != Some(&b':') {
            return None;
        }
        let (seq, seq_sep) = tail_number(bytes, hlc_sep)?;
        if bytes.get(seq_sep) != Some(&b':') {
            return None;
        }
        let origin = text.get(..seq_sep)?;
        if !origin.as_bytes().first().is_some_and(|&first| solid(first)) && origin.trim_start().is_empty() {
            return None;
        }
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

#[derive(Debug, Default, Clone)]
pub struct BookmarkState {
    raw: Option<Arc<str>>,
    parsed: Option<CausalBookmark>,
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
}
