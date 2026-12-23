use std::time::{SystemTime, UNIX_EPOCH};

use hmac::{Hmac, Mac};
use sha2::Sha256;

use crate::error::{ErrorKind, SdkError, SdkResult};

pub const TENANT_TOKEN_PREFIX: &str = "ts_tt_";
pub const TENANT_TOKEN_DEFAULT_SECONDS: u64 = 900;
pub const TENANT_TOKEN_MAX_SECONDS: u64 = 3600;

const LABEL: &[u8] = b"terrascale:tenant-token:v1";
const ALLOWED: [&str; 4] = ["db:read", "db:write", "db:admin", "live:subscribe"];

#[derive(Clone)]
pub struct TenantTokenMinter {
    key_id: String,
    project_id: String,
    default_scopes: Vec<String>,
    signing_key: [u8; 32],
}

impl std::fmt::Debug for TenantTokenMinter {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("TenantTokenMinter").field("key_id", &self.key_id).field("project_id", &self.project_id).finish_non_exhaustive()
    }
}

impl TenantTokenMinter {
    pub fn new(api_key_secret: &str, key_id: &str, project_id: &str, default_scopes: Option<Vec<String>>) -> SdkResult<Self> {
        if !api_key_secret.starts_with("ts_key_") || key_id.is_empty() || project_id.is_empty() {
            return Err(SdkError::validation_error("A tenant token minter needs the ts_key_ secret, its key id and its project id."));
        }
        let signing_key = hmac_sha256(api_key_secret.as_bytes(), LABEL)?;
        Ok(Self {
            key_id: key_id.to_owned(),
            project_id: project_id.to_owned(),
            default_scopes: default_scopes.unwrap_or_else(|| vec![String::from("db:read"), String::from("db:write")]),
            signing_key,
        })
    }

    pub fn mint(&self, tenant_id: &str, scopes: Option<&[String]>, lifetime_seconds: Option<u64>) -> SdkResult<String> {
        let now = SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0);
        self.mint_at(tenant_id, scopes, lifetime_seconds, now)
    }

    pub fn mint_at(&self, tenant_id: &str, scopes: Option<&[String]>, lifetime_seconds: Option<u64>, issued_at: u64) -> SdkResult<String> {
        if tenant_id.len() != 32 || !tenant_id.bytes().all(|c| c.is_ascii_digit() || (b'a'..=b'f').contains(&c)) {
            return Err(SdkError::validation_error("tenant_id must be a 32-character tenant id."));
        }
        let requested = scopes.unwrap_or(&self.default_scopes);
        let mut chosen: Vec<&str> = Vec::with_capacity(requested.len());
        for scope in requested {
            if !ALLOWED.contains(&scope.as_str()) {
                return Err(SdkError::validation_error("Tenant tokens carry only db:read, db:write, db:admin and live:subscribe."));
            }
            if !chosen.contains(&scope.as_str()) {
                chosen.push(scope.as_str());
            }
        }
        if chosen.is_empty() {
            return Err(SdkError::validation_error("Choose at least one tenant token scope."));
        }
        let lifetime = lifetime_seconds.unwrap_or(TENANT_TOKEN_DEFAULT_SECONDS);
        if lifetime == 0 || lifetime > TENANT_TOKEN_MAX_SECONDS {
            return Err(SdkError::validation_error("lifetime_seconds must be between 1 and 3600."));
        }
        let payload = serde_json::json!({
            "v": 1,
            "k": self.key_id,
            "p": self.project_id,
            "t": tenant_id,
            "s": chosen.join(","),
            "iat": issued_at,
            "exp": issued_at + lifetime,
        });
        let bytes = serde_json::to_vec(&payload).map_err(|_| SdkError::validation_error("Tenant token payload could not be encoded."))?;
        let signed = format!("{TENANT_TOKEN_PREFIX}{}", base64_url(&bytes));
        let signature = hmac_sha256(&self.signing_key, signed.as_bytes())?;
        Ok(format!("{signed}.{}", base64_url(&signature)))
    }
}

fn hmac_sha256(key: &[u8], data: &[u8]) -> SdkResult<[u8; 32]> {
    let mut mac = <Hmac<Sha256> as Mac>::new_from_slice(key)
        .map_err(|_| SdkError::new(ErrorKind::Invalid, "crypto_unavailable", "Failed to compute the HMAC-SHA256 signature.", None))?;
    mac.update(data);
    Ok(mac.finalize().into_bytes().into())
}

fn base64_url(bytes: &[u8]) -> String {
    const ALPHABET: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
    let mut out = String::with_capacity(bytes.len().div_ceil(3) * 4);
    for chunk in bytes.chunks(3) {
        let b = [chunk[0], chunk.get(1).copied().unwrap_or(0), chunk.get(2).copied().unwrap_or(0)];
        let n = (u32::from(b[0]) << 16) | (u32::from(b[1]) << 8) | u32::from(b[2]);
        let take = chunk.len() + 1;
        for i in 0..take {
            out.push(char::from(ALPHABET[((n >> (18 - 6 * i)) & 63) as usize]));
        }
    }
    out
}
