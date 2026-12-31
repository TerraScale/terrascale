use reqwest::header::{HeaderMap, CONTENT_TYPE, RETRY_AFTER};
use reqwest::StatusCode;
use serde_json::{Map, Value};
use std::time::{SystemTime, UNIX_EPOCH};

use crate::bookmark::{FAILOVER_HEADER, REGION_HEADER, REQUEST_ID_HEADER};
use crate::error::{fallback_code, ErrorKind, ErrorOperation, SdkError, SdkResult};

const MAX_MESSAGE_LENGTH: usize = 500;

pub(crate) fn strip_bom(bytes: &[u8]) -> &[u8] {
    bytes.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(bytes)
}

pub(crate) fn is_blank(bytes: &[u8]) -> bool {
    let mut ascii_only = true;
    for &byte in bytes {
        if byte >= 0x80 {
            ascii_only = false;
            break;
        }
        if byte > 32 {
            return false;
        }
    }
    if ascii_only {
        return true;
    }
    match std::str::from_utf8(bytes) {
        Ok(text) => text.chars().all(|c| c.is_whitespace() || c == '\u{feff}'),
        Err(_) => false,
    }
}

pub(crate) fn parse_json_body<T: serde::de::DeserializeOwned>(bytes: &[u8], status: u16) -> SdkResult<T> {
    let body = strip_bom(bytes);
    if is_blank(body) {
        return Err(SdkError::empty_response(Some(status)));
    }
    let parsed = match std::str::from_utf8(body) {
        Ok(text) => serde_json::from_str::<T>(text),
        Err(_) => serde_json::from_slice::<T>(body),
    };
    parsed.map_err(|e| SdkError::invalid_json(e, Some(status)))
}

fn pick<'a>(body: Option<&'a Map<String, Value>>, keys: &[&str]) -> Option<&'a str> {
    let body = body?;
    keys.iter()
        .find_map(|key| body.get(*key).and_then(Value::as_str).filter(|v| !v.is_empty()))
}

fn header_str<'a>(headers: &'a HeaderMap, name: &str) -> Option<&'a str> {
    headers.get(name).and_then(|v| v.to_str().ok())
}

fn status_message(status: StatusCode) -> String {
    match status.canonical_reason() {
        Some(reason) => reason.to_owned(),
        None => format!("Request failed with status {}.", status.as_u16()),
    }
}

fn truncate_chars(text: &str, max: usize) -> String {
    text.chars().take(max).collect()
}

fn html_title(text: &str) -> Option<String> {
    let lower = text.to_ascii_lowercase();
    let open = lower.find("<title")?;
    let start = open + lower[open..].find('>')? + 1;
    let end = start + lower[start..].find('<')?;
    let title: Vec<&str> = text.get(start..end)?.split_whitespace().collect();
    let joined = title.join(" ");
    if joined.is_empty() {
        None
    } else {
        Some(joined)
    }
}

fn plain_message(status: StatusCode, headers: &HeaderMap, text: &str) -> Option<String> {
    let trimmed = text.trim();
    if trimmed.is_empty() {
        return None;
    }
    let content_type = header_str(headers, CONTENT_TYPE.as_str()).unwrap_or("").to_ascii_lowercase();
    if content_type.contains("html") || content_type.contains("xml") || trimmed.starts_with('<') {
        let summary = html_title(trimmed).unwrap_or_else(|| status_message(status));
        return Some(format!(
            "Upstream returned an HTML error page (HTTP {}): {}",
            status.as_u16(),
            truncate_chars(&summary, 200)
        ));
    }
    let cleaned: String = trimmed
        .chars()
        .filter(|&c| !matches!(c, '\u{0}'..='\u{8}' | '\u{b}' | '\u{c}' | '\u{e}'..='\u{1f}' | '\u{7f}'))
        .take(MAX_MESSAGE_LENGTH)
        .collect();
    Some(cleaned)
}

fn month_index(name: &str) -> Option<u32> {
    const MONTHS: [&str; 12] = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];
    let lower = name.to_ascii_lowercase();
    MONTHS.iter().position(|m| *m == lower).and_then(|i| u32::try_from(i + 1).ok())
}

pub(crate) fn days_from_civil(year: i64, month: u32, day: u32) -> i64 {
    let y = if month <= 2 { year - 1 } else { year };
    let era = if y >= 0 { y } else { y - 399 } / 400;
    let yoe = y - era * 400;
    let m = i64::from(month);
    let mp = if m > 2 { m - 3 } else { m + 9 };
    let doy = (153 * mp + 2) / 5 + i64::from(day) - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    era * 146_097 + doe - 719_468
}

pub(crate) fn parse_http_date(text: &str) -> Option<i64> {
    let mut parts = text.split_whitespace();
    let _weekday = parts.next()?;
    let day: u32 = parts.next()?.parse().ok()?;
    let month = month_index(parts.next()?)?;
    let year: i64 = parts.next()?.parse().ok()?;
    let mut clock = parts.next()?.split(':');
    let hour: u32 = clock.next()?.parse().ok()?;
    let minute: u32 = clock.next()?.parse().ok()?;
    let second: u32 = clock.next()?.parse().ok()?;
    if !(1970..=9999).contains(&year) || !(1..=31).contains(&day) || hour > 23 || minute > 59 || second > 60 {
        return None;
    }
    days_from_civil(year, month, day)
        .checked_mul(86_400)?
        .checked_add(i64::from(hour) * 3600 + i64::from(minute) * 60 + i64::from(second))
}

pub(crate) fn retry_after_seconds(headers: &HeaderMap) -> Option<u64> {
    let raw = header_str(headers, RETRY_AFTER.as_str())?.trim();
    if raw.is_empty() {
        return None;
    }
    if raw.bytes().all(|b| b.is_ascii_digit()) {
        return raw.parse().ok();
    }
    let target = parse_http_date(raw)?;
    let now = i64::try_from(SystemTime::now().duration_since(UNIX_EPOCH).ok()?.as_secs()).ok()?;
    u64::try_from((target - now).max(0)).ok()
}

fn edge_headers(headers: &HeaderMap) -> (Option<String>, Option<Vec<String>>) {
    let region = header_str(headers, REGION_HEADER).map(str::trim).filter(|v| !v.is_empty()).map(str::to_owned);
    let failover = header_str(headers, FAILOVER_HEADER)
        .map(|raw| raw.split(',').map(str::trim).filter(|v| !v.is_empty()).map(str::to_owned).collect::<Vec<_>>())
        .filter(|regions| !regions.is_empty());
    (region, failover)
}

fn error_operation(body: Option<&Map<String, Value>>) -> Option<ErrorOperation> {
    let raw = body?.get("operation")?.as_object()?;
    Some(ErrorOperation {
        index: raw.get("index")?.as_u64()?,
        collection: pick(Some(raw), &["collection"]).map(str::to_owned),
        id: pick(Some(raw), &["id"]).map(str::to_owned),
    })
}

pub(crate) fn http_error(status: StatusCode, headers: &HeaderMap, bytes: &[u8]) -> SdkError {
    let text = String::from_utf8_lossy(strip_bom(bytes));
    let parsed: Option<Value> = if is_blank(text.as_bytes()) { None } else { serde_json::from_str(&text).ok() };
    let body = parsed.as_ref().and_then(Value::as_object);
    let nested = body.and_then(|map| map.get("error")).and_then(Value::as_object);
    let code = pick(body, &["code", "error"])
        .or_else(|| pick(nested, &["code"]))
        .map(str::to_owned)
        .unwrap_or_else(|| fallback_code(status.as_u16()).to_owned());
    let message = pick(body, &["message", "error_description", "detail", "title"])
        .or_else(|| pick(nested, &["message"]))
        .map(str::to_owned)
        .or_else(|| if body.is_none() { plain_message(status, headers, &text) } else { None })
        .unwrap_or_else(|| status_message(status));
    let request_id = pick(body, &["requestId"])
        .map(str::to_owned)
        .or_else(|| header_str(headers, REQUEST_ID_HEADER).map(str::to_owned));
    let (region, failover) = edge_headers(headers);
    SdkError::new(ErrorKind::Http, code, message, Some(status.as_u16()))
        .with_request_id(request_id)
        .with_retry_after(retry_after_seconds(headers))
        .with_edge(region, failover)
        .with_operation(error_operation(body))
}
