use hmac::{Hmac, Mac};
use sha2::Sha256;
use std::time::{SystemTime, UNIX_EPOCH};
use subtle::ConstantTimeEq;

use crate::error::{ErrorKind, SdkError, SdkResult};

pub const WEBHOOK_SIGNATURE_HEADER: &str = "x-terrascale-signature";
pub const WEBHOOK_EVENT_HEADER: &str = "x-terrascale-event";
pub const WEBHOOK_DELIVERY_HEADER: &str = "x-terrascale-delivery";
pub const DEFAULT_WEBHOOK_TOLERANCE_SECONDS: u64 = 300;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct VerifyWebhookOptions {
    pub tolerance_seconds: Option<u64>,
    pub now_unix_seconds: Option<u64>,
}

impl Default for VerifyWebhookOptions {
    fn default() -> Self {
        Self { tolerance_seconds: Some(DEFAULT_WEBHOOK_TOLERANCE_SECONDS), now_unix_seconds: None }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct VerifiedWebhookSignature {
    pub timestamp: u64,
    pub signature_index: usize,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ParsedWebhookSignature {
    pub timestamp: u64,
    pub signatures: Vec<[u8; 32]>,
}

fn hex_value(byte: u8) -> Option<u8> {
    match byte {
        b'0'..=b'9' => Some(byte - b'0'),
        b'a'..=b'f' => Some(byte - b'a' + 10),
        b'A'..=b'F' => Some(byte - b'A' + 10),
        _ => None,
    }
}

fn decode_hex32(text: &str) -> Option<[u8; 32]> {
    let bytes = text.as_bytes();
    if bytes.len() != 64 {
        return None;
    }
    let mut out = [0u8; 32];
    for (slot, pair) in out.iter_mut().zip(bytes.chunks_exact(2)) {
        let (&high, &low) = (pair.first()?, pair.get(1)?);
        *slot = (hex_value(high)? << 4) | hex_value(low)?;
    }
    Some(out)
}

pub fn parse_webhook_signature(header: &str) -> Option<ParsedWebhookSignature> {
    if header.trim().is_empty() {
        return None;
    }
    let mut timestamp = None;
    let mut signatures = Vec::new();
    for part in header.split(',') {
        let Some(index) = part.find('=').filter(|i| *i > 0) else {
            continue;
        };
        let name = part[..index].trim();
        let value = part[index + 1..].trim();
        if name == "t" && timestamp.is_none() && (1..=15).contains(&value.len()) && value.bytes().all(|b| b.is_ascii_digit()) {
            timestamp = value.parse::<u64>().ok();
        } else if name == "v1" {
            if let Some(signature) = decode_hex32(value) {
                signatures.push(signature);
            }
        }
    }
    match timestamp {
        Some(timestamp) if !signatures.is_empty() => Some(ParsedWebhookSignature { timestamp, signatures }),
        _ => None,
    }
}

fn invalid(code: &str, message: impl Into<String>) -> SdkError {
    SdkError::new(ErrorKind::Invalid, code, message, None)
}

pub fn compute_webhook_signature(secret: &[u8], timestamp: u64, payload: &[u8]) -> SdkResult<[u8; 32]> {
    let mut mac = <Hmac<Sha256> as Mac>::new_from_slice(secret)
        .map_err(|_| invalid("crypto_unavailable", "Failed to compute the HMAC-SHA256 signature."))?;
    mac.update(timestamp.to_string().as_bytes());
    mac.update(b".");
    mac.update(payload);
    Ok(mac.finalize().into_bytes().into())
}

pub fn verify_webhook_signature(
    secret: &str,
    signature_header: Option<&str>,
    payload: &[u8],
    options: VerifyWebhookOptions,
) -> SdkResult<VerifiedWebhookSignature> {
    if secret.is_empty() {
        return Err(invalid("missing_secret", "A non-empty webhook signing secret is required."));
    }
    let header = signature_header
        .filter(|h| !h.trim().is_empty())
        .ok_or_else(|| invalid("signature_missing", "The X-TerraScale-Signature header is missing."))?;
    let parsed = parse_webhook_signature(header).ok_or_else(|| {
        invalid("signature_malformed", "The signature header must look like 't=<unix seconds>,v1=<hex sha256>'.")
    })?;
    if let Some(tolerance) = options.tolerance_seconds {
        let now = match options.now_unix_seconds {
            Some(now) => now,
            None => SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0),
        };
        if now.abs_diff(parsed.timestamp) > tolerance {
            return Err(invalid(
                "signature_expired",
                format!("The signature timestamp is outside the {tolerance}s tolerance window."),
            ));
        }
    }
    let expected = compute_webhook_signature(secret.as_bytes(), parsed.timestamp, payload)?;
    let mut matched: Option<usize> = None;
    for (index, signature) in parsed.signatures.iter().enumerate() {
        let equal: bool = expected.ct_eq(signature).into();
        if equal && matched.is_none() {
            matched = Some(index);
        }
    }
    match matched {
        Some(signature_index) => Ok(VerifiedWebhookSignature { timestamp: parsed.timestamp, signature_index }),
        None => Err(invalid("signature_mismatch", "No v1 signature matched the payload.")),
    }
}

pub fn to_hex(bytes: &[u8]) -> String {
    const HEX: &[u8; 16] = b"0123456789abcdef";
    let mut out = String::with_capacity(bytes.len() * 2);
    for byte in bytes {
        out.push(char::from(HEX[usize::from(byte >> 4)]));
        out.push(char::from(HEX[usize::from(byte & 0x0f)]));
    }
    out
}
