use base64::engine::general_purpose::STANDARD as BASE64;
use base64::Engine;
use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::error::Result;
use crate::host::{call_required, call_unit, HostFn};
use crate::types::{TenantInfo, UserInfo};

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SessionInfo {
    #[serde(default)]
    pub user: Option<UserInfo>,
    #[serde(default)]
    pub tenant: Option<TenantInfo>,
}

#[derive(Debug, Clone, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FeatureDecision {
    pub enabled: bool,
    #[serde(default)]
    pub value: Option<Value>,
}

#[derive(Debug, Clone, Copy, Default)]
pub struct Auth;

impl Auth {
    pub fn session(&self) -> Result<SessionInfo> {
        #[derive(Serialize)]
        struct Req {
            op: &'static str,
        }
        let (res, _) = call_required(HostFn::Auth, &Req { op: "session" }, &[])?;
        Ok(res)
    }

    pub fn feature(&self, key: &str) -> Result<FeatureDecision> {
        #[derive(Serialize)]
        struct Req<'a> {
            op: &'static str,
            key: &'a str,
        }
        let req = Req { op: "feature", key };
        let (res, _) = call_required(HostFn::Auth, &req, &[])?;
        Ok(res)
    }
}

#[derive(Debug, Clone, Copy, Default)]
pub struct Secrets;

impl Secrets {
    pub fn get(&self, name: &str) -> Result<String> {
        #[derive(Serialize)]
        struct Req<'a> {
            op: &'static str,
            name: &'a str,
        }
        #[derive(Deserialize)]
        struct Res {
            value: String,
        }
        let req = Req { op: "get", name };
        let (res, _): (Res, _) = call_required(HostFn::Secrets, &req, &[])?;
        Ok(res.value)
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FetchRequest {
    pub url: String,
    pub method: Option<String>,
    pub headers: Vec<(String, String)>,
    pub secret_headers: Vec<(String, String)>,
    pub timeout_ms: Option<u64>,
    pub client_certificate: Option<String>,
    pub body: Vec<u8>,
}

impl FetchRequest {
    pub fn new(url: impl Into<String>) -> Self {
        Self {
            url: url.into(),
            method: None,
            headers: Vec::new(),
            secret_headers: Vec::new(),
            timeout_ms: None,
            client_certificate: None,
            body: Vec::new(),
        }
    }

    pub fn method(mut self, method: impl Into<String>) -> Self {
        self.method = Some(method.into());
        self
    }

    pub fn header(mut self, name: impl Into<String>, value: impl Into<String>) -> Self {
        self.headers.push((name.into(), value.into()));
        self
    }

    pub fn secret_header(mut self, name: impl Into<String>, template: impl Into<String>) -> Self {
        self.secret_headers.push((name.into(), template.into()));
        self
    }

    pub fn timeout_ms(mut self, timeout_ms: u64) -> Self {
        self.timeout_ms = Some(timeout_ms);
        self
    }

    pub fn client_certificate(mut self, secret_name: impl Into<String>) -> Self {
        self.client_certificate = Some(secret_name.into());
        self
    }

    pub fn body(mut self, body: impl Into<Vec<u8>>) -> Self {
        self.body = body.into();
        self
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FetchResponse {
    pub status: u16,
    pub headers: Vec<(String, String)>,
    pub body: Vec<u8>,
}

impl FetchResponse {
    pub fn header(&self, name: &str) -> Option<&str> {
        self.headers
            .iter()
            .find(|(k, _)| k.eq_ignore_ascii_case(name))
            .map(|(_, v)| v.as_str())
    }

    pub fn text(&self) -> Result<&str> {
        Ok(std::str::from_utf8(&self.body)?)
    }

    pub fn json<T: serde::de::DeserializeOwned>(&self) -> Result<T> {
        Ok(serde_json::from_slice(&self.body)?)
    }
}

#[derive(Debug, Clone, Copy, Default)]
pub struct HttpFetch;

impl HttpFetch {
    pub fn fetch(&self, request: &FetchRequest) -> Result<FetchResponse> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            url: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            method: Option<&'a str>,
            #[serde(skip_serializing_if = "Vec::is_empty")]
            headers: &'a Vec<(String, String)>,
            #[serde(skip_serializing_if = "Vec::is_empty")]
            secret_headers: &'a Vec<(String, String)>,
            #[serde(skip_serializing_if = "Option::is_none")]
            timeout_ms: Option<u64>,
            #[serde(skip_serializing_if = "Option::is_none")]
            client_certificate: Option<&'a str>,
        }
        #[derive(Deserialize)]
        struct Res {
            status: u16,
            #[serde(default)]
            headers: Vec<(String, String)>,
        }
        let req = Req {
            op: "fetch",
            url: &request.url,
            method: request.method.as_deref(),
            headers: &request.headers,
            secret_headers: &request.secret_headers,
            timeout_ms: request.timeout_ms,
            client_certificate: request.client_certificate.as_deref(),
        };
        let (meta, body): (Res, Vec<u8>) = call_required(HostFn::HttpFetch, &req, &request.body)?;
        Ok(FetchResponse {
            status: meta.status,
            headers: meta.headers,
            body,
        })
    }

    pub fn get(&self, url: impl Into<String>) -> Result<FetchResponse> {
        self.fetch(&FetchRequest::new(url).method("GET"))
    }

    pub fn post(&self, url: impl Into<String>, body: impl Into<Vec<u8>>) -> Result<FetchResponse> {
        self.fetch(&FetchRequest::new(url).method("POST").body(body))
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum XmlSignAlg {
    RsaSha1,
    RsaSha256,
}

impl XmlSignAlg {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::RsaSha1 => "rsa-sha1",
            Self::RsaSha256 => "rsa-sha256",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SignAlg {
    RsaPkcs1Sha256,
    RsaPssSha256,
    EcdsaP256Sha256,
    Ed25519,
}

impl SignAlg {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::RsaPkcs1Sha256 => "rsa-pkcs1-sha256",
            Self::RsaPssSha256 => "rsa-pss-sha256",
            Self::EcdsaP256Sha256 => "ecdsa-p256-sha256",
            Self::Ed25519 => "ed25519",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum HashAlg {
    Sha256,
    Sha384,
    Sha512,
    Sha1,
    Md5,
}

impl HashAlg {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Sha256 => "sha256",
            Self::Sha384 => "sha384",
            Self::Sha512 => "sha512",
            Self::Sha1 => "sha1",
            Self::Md5 => "md5",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum HmacAlg {
    Sha1,
    Sha256,
    Sha512,
}

impl HmacAlg {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Sha1 => "sha1",
            Self::Sha256 => "sha256",
            Self::Sha512 => "sha512",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SignedXml {
    pub certificate_not_after: String,
    pub xml: Vec<u8>,
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CertificateInfo {
    pub subject: String,
    pub issuer: String,
    pub serial_number: String,
    pub not_before: String,
    pub not_after: String,
}

#[derive(Debug, Clone, Copy, Default)]
pub struct Crypto;

impl Crypto {
    pub fn sign_xml(
        &self,
        certificate: &str,
        reference_id: &str,
        algorithm: XmlSignAlg,
        xml: &[u8],
    ) -> Result<SignedXml> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            certificate: &'a str,
            reference_id: &'a str,
            algorithm: &'static str,
        }
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct Res {
            certificate_not_after: String,
        }
        let req = Req {
            op: "signXml",
            certificate,
            reference_id,
            algorithm: algorithm.as_str(),
        };
        let (meta, signed): (Res, Vec<u8>) = call_required(HostFn::Crypto, &req, xml)?;
        Ok(SignedXml {
            certificate_not_after: meta.certificate_not_after,
            xml: signed,
        })
    }

    pub fn sign(&self, key: &str, algorithm: SignAlg, data: &[u8]) -> Result<Vec<u8>> {
        #[derive(Serialize)]
        struct Req<'a> {
            op: &'static str,
            key: &'a str,
            algorithm: &'static str,
        }
        let req = Req {
            op: "sign",
            key,
            algorithm: algorithm.as_str(),
        };
        let (_, signature): (Value, Vec<u8>) = call_required(HostFn::Crypto, &req, data)?;
        Ok(signature)
    }

    pub fn verify(
        &self,
        key: &str,
        algorithm: SignAlg,
        data: &[u8],
        signature: &[u8],
    ) -> Result<bool> {
        #[derive(Serialize)]
        struct Req<'a> {
            op: &'static str,
            key: &'a str,
            algorithm: &'static str,
            signature: String,
        }
        #[derive(Deserialize)]
        struct Res {
            valid: bool,
        }
        let req = Req {
            op: "verify",
            key,
            algorithm: algorithm.as_str(),
            signature: BASE64.encode(signature),
        };
        let (res, _): (Res, _) = call_required(HostFn::Crypto, &req, data)?;
        Ok(res.valid)
    }

    pub fn certificate(&self, certificate: &str) -> Result<CertificateInfo> {
        #[derive(Serialize)]
        struct Req<'a> {
            op: &'static str,
            certificate: &'a str,
        }
        let req = Req {
            op: "certificate",
            certificate,
        };
        let (res, _) = call_required(HostFn::Crypto, &req, &[])?;
        Ok(res)
    }

    pub fn hash(&self, algorithm: HashAlg, data: &[u8]) -> Result<Vec<u8>> {
        #[derive(Serialize)]
        struct Req {
            op: &'static str,
            algorithm: &'static str,
        }
        let req = Req {
            op: "hash",
            algorithm: algorithm.as_str(),
        };
        let (_, digest): (Value, Vec<u8>) = call_required(HostFn::Crypto, &req, data)?;
        Ok(digest)
    }

    pub fn hmac(&self, secret: &str, algorithm: HmacAlg, data: &[u8]) -> Result<Vec<u8>> {
        #[derive(Serialize)]
        struct Req<'a> {
            op: &'static str,
            secret: &'a str,
            algorithm: &'static str,
        }
        let req = Req {
            op: "hmac",
            secret,
            algorithm: algorithm.as_str(),
        };
        let (_, mac): (Value, Vec<u8>) = call_required(HostFn::Crypto, &req, data)?;
        Ok(mac)
    }

    pub fn random(&self, bytes: usize) -> Result<Vec<u8>> {
        #[derive(Serialize)]
        struct Req {
            op: &'static str,
            bytes: usize,
        }
        let req = Req {
            op: "random",
            bytes,
        };
        let (_, data): (Value, Vec<u8>) = call_required(HostFn::Crypto, &req, &[])?;
        Ok(data)
    }
}

#[derive(Debug, Clone, Copy, Default)]
pub struct Realtime;

impl Realtime {
    pub fn publish<T: Serialize>(
        &self,
        room: &str,
        event: &str,
        data: Option<&T>,
        body: &[u8],
    ) -> Result<()> {
        #[derive(Serialize)]
        struct Req<'a, D> {
            op: &'static str,
            room: &'a str,
            event: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            data: Option<&'a D>,
        }
        let req = Req {
            op: "publish",
            room,
            event,
            data,
        };
        call_unit(HostFn::Realtime, &req, body)
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LogLevel {
    Debug,
    Info,
    Warn,
    Error,
}

impl LogLevel {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Debug => "debug",
            Self::Info => "info",
            Self::Warn => "warn",
            Self::Error => "error",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LogResult {
    pub accepted: bool,
    #[serde(default)]
    pub truncated: bool,
}

#[derive(Debug, Clone, Copy, Default)]
pub struct Log;

impl Log {
    pub fn write(
        &self,
        level: LogLevel,
        message: &str,
        fields: Option<&Value>,
    ) -> Result<LogResult> {
        #[derive(Serialize)]
        struct Req<'a> {
            op: &'static str,
            level: &'static str,
            message: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            fields: Option<&'a Value>,
        }
        let req = Req {
            op: "write",
            level: level.as_str(),
            message,
            fields,
        };
        let (res, _) = call_required(HostFn::Log, &req, &[])?;
        Ok(res)
    }

    pub fn debug(&self, message: &str) -> Result<LogResult> {
        self.write(LogLevel::Debug, message, None)
    }

    pub fn info(&self, message: &str) -> Result<LogResult> {
        self.write(LogLevel::Info, message, None)
    }

    pub fn warn(&self, message: &str) -> Result<LogResult> {
        self.write(LogLevel::Warn, message, None)
    }

    pub fn error(&self, message: &str) -> Result<LogResult> {
        self.write(LogLevel::Error, message, None)
    }
}

#[derive(Debug, Clone, Deserialize)]
pub struct PurgeResult {
    pub delivered: String,
    pub purged: u64,
}

impl Realtime {
    pub fn purge_cache(&self, tags: &[&str], paths: &[&str]) -> Result<PurgeResult> {
        let request = serde_json::json!({"op":"purgeCache","tags":tags,"paths":paths});
        call_required(HostFn::Realtime, &request, &[]).map(|(result, _)| result)
    }
}

fn account_url(action: &str, page: &str) -> String {
    let mut url = format!("/_auth/{action}?page=");
    for byte in page.bytes() {
        if byte.is_ascii_alphanumeric() || b"-._~".contains(&byte) {
            url.push(char::from(byte));
        } else {
            url.push_str(&format!("%{byte:02X}"));
        }
    }
    url
}

pub fn sign_in_url(page: &str) -> String {
    account_url("login", page)
}

pub fn sign_out_url(page: &str) -> String {
    account_url("logout", page)
}
