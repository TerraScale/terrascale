use serde::Serialize;
use serde_json::value::RawValue;
use std::io::Write;
use std::time::{Duration, UNIX_EPOCH};

use crate::error::{SdkError, SdkResult};
use crate::queue::{
    AckMessage, SendOptions, MAX_QUEUE_BODY_BYTES, MAX_QUEUE_DELAY, MAX_QUEUE_EXPIRY, MAX_QUEUE_PRIORITY, MAX_QUEUE_VISIBILITY, MAX_RESOURCE_NAME_LENGTH,
};

pub(crate) fn check_resource_name(kind: &str, name: &str) -> SdkResult<()> {
    if name.is_empty() || name.len() > MAX_RESOURCE_NAME_LENGTH {
        return Err(SdkError::validation_error(format!("{kind} names must be 1 to {MAX_RESOURCE_NAME_LENGTH} characters.")));
    }
    let valid = name.bytes().all(|c| c.is_ascii_alphanumeric() || matches!(c, b'_' | b':' | b'-'));
    if !valid {
        return Err(SdkError::validation_error(format!(
            "{kind} name {name:?} may only contain letters, digits, '_', ':' and '-'."
        )));
    }
    Ok(())
}

pub(crate) fn ceil_millis(duration: Duration) -> u64 {
    let millis = duration.as_millis();
    let rounded = if duration.subsec_nanos().is_multiple_of(1_000_000) { millis } else { millis.saturating_add(1) };
    u64::try_from(rounded).unwrap_or(u64::MAX)
}

pub(crate) fn visibility_seconds(duration: Duration) -> SdkResult<u64> {
    if duration < Duration::from_secs(1) || duration > MAX_QUEUE_VISIBILITY {
        return Err(SdkError::validation_error("Visibility must be between 1s and 1h."));
    }
    let seconds = duration.as_secs();
    Ok(if duration.subsec_nanos() == 0 { seconds } else { seconds.saturating_add(1) })
}

pub(crate) fn lease_remaining(expires_at: &str) -> Option<Duration> {
    let utc = expires_at.strip_suffix('Z').or_else(|| expires_at.strip_suffix("+00:00"))?;
    let year: i64 = utc.get(..4)?.parse().ok()?;
    let month: u32 = utc.get(5..7)?.parse().ok()?;
    let day: u32 = utc.get(8..10)?.parse().ok()?;
    let hour: u32 = utc.get(11..13)?.parse().ok()?;
    let minute: u32 = utc.get(14..16)?.parse().ok()?;
    let second: u32 = utc.get(17..19)?.parse().ok()?;
    if !(1970..=9999).contains(&year) || !(1..=12).contains(&month) || !(1..=31).contains(&day)
        || hour > 23 || minute > 59 || second > 59 {
        return None;
    }
    let days = u64::try_from(crate::http_error::days_from_civil(year, month, day)).ok()?;
    let seconds = days * 86400 + u64::from(hour * 3600 + minute * 60 + second);
    let mut ms = 0;
    if let Some(fraction) = utc.get(19..)?.strip_prefix('.') {
        for (digit, weight) in fraction.bytes().zip([100, 10, 1]) {
            if !digit.is_ascii_digit() { return None; }
            ms += u64::from(digit - b'0') * weight;
        }
    }
    let expiry = Duration::from_millis(seconds * 1000 + ms);
    Some(expiry.saturating_sub(UNIX_EPOCH.elapsed().ok()?))
}

fn civil_from_days(days: i64) -> (i64, u32, u32) {
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z.rem_euclid(146_097);
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = yoe + era * 400 + i64::from(month <= 2);
    (year, u32::try_from(month).unwrap_or(1), u32::try_from(day).unwrap_or(1))
}

fn format_iso_millis(total: i64) -> String {
    let days = total.div_euclid(86_400_000);
    let rest = total.rem_euclid(86_400_000);
    let (year, month, day) = civil_from_days(days);
    let hours = rest / 3_600_000;
    let minutes = rest / 60_000 % 60;
    let seconds = rest / 1000 % 60;
    let ms = rest % 1000;
    format!("{year:04}-{month:02}-{day:02}T{hours:02}:{minutes:02}:{seconds:02}.{ms:03}Z")
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct SendWire {
    body: Box<RawValue>,
    #[serde(skip_serializing_if = "Option::is_none")]
    delay_ms: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    deliver_at: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    deduplication_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    group: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    tenant: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    on_duplicate: Option<&'static str>,
    #[serde(skip_serializing_if = "Option::is_none")]
    priority: Option<u8>,
    #[serde(skip_serializing_if = "Option::is_none")]
    expires_in_ms: Option<u64>,
}

fn validate_send_options(options: &SendOptions) -> SdkResult<Option<String>> {
    if let Some(d) = options.delay {
        if d > MAX_QUEUE_DELAY {
            return Err(SdkError::validation_error("Queue message delay must be between 0 and 7 days."));
        }
    }
    if options.delay.is_some() && options.deliver_at.is_some() {
        return Err(SdkError::validation_error("Set either a delay or deliverAt, not both."));
    }
    if let Some(dedup) = options.deduplication_id.as_deref() {
        if dedup.is_empty() || dedup.chars().count() > 128 {
            return Err(SdkError::validation_error("deduplicationId must be 1 to 128 characters."));
        }
    }
    if let Some(group) = options.group.as_deref() {
        if group.is_empty() || group.chars().count() > 128 {
            return Err(SdkError::validation_error("group must be 1 to 128 characters."));
        }
    }
    if let Some(tenant) = options.tenant.as_deref() {
        if tenant.is_empty() || tenant.chars().count() > 128 {
            return Err(SdkError::validation_error("tenant must be 1 to 128 characters."));
        }
    }
    if options.priority > MAX_QUEUE_PRIORITY {
        return Err(SdkError::validation_error(format!("priority must be between 0 and {MAX_QUEUE_PRIORITY}.")));
    }
    if options.priority > 0 && (options.group.is_some() || options.tenant.is_some()) {
        return Err(SdkError::validation_error("A message with a group or tenant cannot have a priority."));
    }
    if options.replace_duplicate && options.deduplication_id.is_none() {
        return Err(SdkError::validation_error("Replacing a duplicate needs a deduplication_id."));
    }
    if options.expires_in.is_some_and(|lives| lives < Duration::from_secs(1) || lives > MAX_QUEUE_EXPIRY) {
        return Err(SdkError::validation_error("expires_in must be between 1s and 14 days."));
    }
    match options.deliver_at {
        None => Ok(None),
        Some(at) => {
            let millis = at
                .duration_since(UNIX_EPOCH)
                .map_err(|_| SdkError::validation_error("deliverAt must not be before 1970."))?
                .as_millis();
            let millis = i64::try_from(millis)
                .ok()
                .filter(|&ms| ms <= 253_402_300_799_999)
                .ok_or_else(|| SdkError::validation_error("deliverAt must be before year 10000."))?;
            Ok(Some(format_iso_millis(millis)))
        }
    }
}

pub(crate) fn encode_message<B: Serialize + ?Sized>(body: &B, options: &SendOptions) -> SdkResult<SendWire> {
    let raw = serde_json::value::to_raw_value(body)
        .map_err(|e| SdkError::invalid_document(format!("Queue message body could not be encoded as JSON: {e}")))?;
    if raw.get().len() > MAX_QUEUE_BODY_BYTES {
        return Err(SdkError::validation_error("Queue message bodies must be at most 256 KiB."));
    }
    let deliver_at = validate_send_options(options)?;
    let delay = options.delay.filter(|delay| !delay.is_zero());
    Ok(SendWire {
        body: raw,
        delay_ms: delay.map(ceil_millis),
        deliver_at,
        deduplication_id: options.deduplication_id.clone(),
        group: options.group.clone(),
        tenant: options.tenant.clone(),
        on_duplicate: options.replace_duplicate.then_some("replace"),
        priority: (options.priority > 0).then_some(options.priority),
        expires_in_ms: options.expires_in.map(ceil_millis),
    })
}

pub(crate) fn write_json_str(out: &mut Vec<u8>, value: &str) {
    if serde_json::to_writer(&mut *out, value).is_err() {
        out.extend_from_slice(b"\"\"");
    }
}

fn push_u64(out: &mut Vec<u8>, value: u64) {
    let _ = write!(out, "{value}");
}

pub(crate) fn write_message_into<B: Serialize + ?Sized>(out: &mut Vec<u8>, body: &B, options: &SendOptions) -> SdkResult<()> {
    let deliver_at = validate_send_options(options)?;
    let delay = options.delay.filter(|delay| !delay.is_zero());
    out.extend_from_slice(br#"{"body":"#);
    let body_start = out.len();
    serde_json::to_writer(&mut *out, body)
        .map_err(|e| SdkError::invalid_document(format!("Queue message body could not be encoded as JSON: {e}")))?;
    if out.len().saturating_sub(body_start) > MAX_QUEUE_BODY_BYTES {
        return Err(SdkError::validation_error("Queue message bodies must be at most 256 KiB."));
    }
    if let Some(d) = delay {
        out.extend_from_slice(br#","delayMs":"#);
        push_u64(out, ceil_millis(d));
    }
    if let Some(at) = deliver_at {
        out.extend_from_slice(br#","deliverAt":"#);
        write_json_str(out, &at);
    }
    if let Some(dedup) = options.deduplication_id.as_deref() {
        out.extend_from_slice(br#","deduplicationId":"#);
        write_json_str(out, dedup);
    }
    if let Some(group) = options.group.as_deref() {
        out.extend_from_slice(br#","group":"#);
        write_json_str(out, group);
    }
    if let Some(tenant) = options.tenant.as_deref() {
        out.extend_from_slice(br#","tenant":"#);
        write_json_str(out, tenant);
    }
    if options.replace_duplicate {
        out.extend_from_slice(br#","onDuplicate":"replace""#);
    }
    if options.priority > 0 {
        out.extend_from_slice(br#","priority":"#);
        push_u64(out, u64::from(options.priority));
    }
    if let Some(lives) = options.expires_in {
        out.extend_from_slice(br#","expiresInMs":"#);
        push_u64(out, ceil_millis(lives));
    }
    out.push(b'}');
    Ok(())
}

pub(crate) fn write_ack_item(out: &mut Vec<u8>, id: &str, lease: &str) {
    out.extend_from_slice(br#"{"id":"#);
    write_json_str(out, id);
    out.extend_from_slice(br#","lease":"#);
    write_json_str(out, lease);
    out.push(b'}');
}

pub(crate) fn encode_ack_bytes(id: &str, lease: &str) -> Vec<u8> {
    let mut out = Vec::with_capacity(id.len().saturating_add(lease.len()).saturating_add(24));
    write_ack_item(&mut out, id, lease);
    out
}

pub(crate) fn encode_receive(limit: Option<u32>, wait: Duration, visibility_seconds: Option<u64>, acks: &[AckMessage]) -> Vec<u8> {
    let mut out = Vec::with_capacity(acks.len().saturating_mul(84).saturating_add(64));
    out.push(b'{');
    let mut wrote = false;
    if let Some(limit) = limit {
        out.extend_from_slice(br#""limit":"#);
        push_u64(&mut out, u64::from(limit));
        wrote = true;
    }
    if !wait.is_zero() {
        if wrote {
            out.push(b',');
        }
        out.extend_from_slice(br#""waitMs":"#);
        push_u64(&mut out, ceil_millis(wait));
        wrote = true;
    }
    if let Some(vis) = visibility_seconds {
        if wrote {
            out.push(b',');
        }
        out.extend_from_slice(br#""visibilitySeconds":"#);
        push_u64(&mut out, vis);
        wrote = true;
    }
    for (index, message) in acks.iter().enumerate() {
        if index > 0 || wrote {
            out.push(b',');
        }
        if index == 0 {
            out.extend_from_slice(br#""ack":["#);
        }
        write_ack_item(&mut out, &message.id, &message.lease);
    }
    if !acks.is_empty() {
        out.push(b']');
    }
    out.push(b'}');
    out
}

pub(crate) fn encode_lease(id: &str, lease: &str, delay_ms: Option<u64>, visibility_seconds: Option<u64>, error: Option<&str>) -> Vec<u8> {
    let cap = id.len() + lease.len() + error.map_or(0, str::len) + 64;
    let mut out = Vec::with_capacity(cap);
    out.extend_from_slice(br#"{"id":"#);
    write_json_str(&mut out, id);
    out.extend_from_slice(br#","lease":"#);
    write_json_str(&mut out, lease);
    if let Some(ms) = delay_ms {
        out.extend_from_slice(br#","delayMs":"#);
        push_u64(&mut out, ms);
    }
    if let Some(vis) = visibility_seconds {
        out.extend_from_slice(br#","visibilitySeconds":"#);
        push_u64(&mut out, vis);
    }
    if let Some(err) = error {
        out.extend_from_slice(br#","error":"#);
        write_json_str(&mut out, err);
    }
    out.push(b'}');
    out
}
