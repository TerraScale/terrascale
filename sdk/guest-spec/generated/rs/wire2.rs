use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct HttpFetchFetchInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "url")] pub url: String,
    #[serde(rename = "method", skip_serializing_if = "Option::is_none")] pub method: Option<String>,
    #[serde(rename = "headers", skip_serializing_if = "Option::is_none")] pub headers: Option<Vec<Vec<String>>>,
    #[serde(rename = "timeoutMs", skip_serializing_if = "Option::is_none")] pub timeout_ms: Option<i64>,
    #[serde(rename = "clientCertificate", skip_serializing_if = "Option::is_none")] pub client_certificate: Option<String>,
    #[serde(rename = "secretHeaders", skip_serializing_if = "Option::is_none")] pub secret_headers: Option<Vec<Vec<String>>>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct HttpFetchFetchOutput {
    #[serde(rename = "status")] pub status: i64,
    #[serde(rename = "headers")] pub headers: Vec<Vec<String>>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CryptoSignXmlInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "certificate")] pub certificate: String,
    #[serde(rename = "referenceId")] pub reference_id: String,
    #[serde(rename = "algorithm")] pub algorithm: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CryptoSignXmlOutput {
    #[serde(rename = "certificateNotAfter")] pub certificate_not_after: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CryptoSignInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "key")] pub key: String,
    #[serde(rename = "algorithm")] pub algorithm: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CryptoSignOutput {
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CryptoVerifyInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "key")] pub key: String,
    #[serde(rename = "algorithm")] pub algorithm: String,
    #[serde(rename = "signature")] pub signature: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CryptoVerifyOutput {
    #[serde(rename = "valid")] pub valid: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CryptoCertificateInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "certificate")] pub certificate: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CryptoCertificateOutput {
    #[serde(rename = "subject")] pub subject: String,
    #[serde(rename = "issuer")] pub issuer: String,
    #[serde(rename = "serialNumber")] pub serial_number: String,
    #[serde(rename = "notBefore")] pub not_before: String,
    #[serde(rename = "notAfter")] pub not_after: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CryptoHashInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "algorithm")] pub algorithm: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CryptoHashOutput {
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CryptoHmacInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "secret")] pub secret: String,
    #[serde(rename = "algorithm")] pub algorithm: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CryptoHmacOutput {
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CryptoRandomInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "bytes")] pub bytes: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CryptoRandomOutput {
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct RealtimePublishInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "room")] pub room: String,
    #[serde(rename = "event")] pub event: String,
    #[serde(rename = "data", skip_serializing_if = "Option::is_none")] pub data: Option<serde_json::Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct RealtimePublishOutput {
    #[serde(rename = "delivered")] pub delivered: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct RealtimePurgeCacheInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "tags", skip_serializing_if = "Option::is_none")] pub tags: Option<Vec<String>>,
    #[serde(rename = "paths", skip_serializing_if = "Option::is_none")] pub paths: Option<Vec<String>>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct RealtimePurgeCacheOutput {
    #[serde(rename = "delivered")] pub delivered: String,
    #[serde(rename = "purged")] pub purged: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct LogWriteInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "level")] pub level: String,
    #[serde(rename = "message")] pub message: String,
    #[serde(rename = "fields", skip_serializing_if = "Option::is_none")] pub fields: Option<serde_json::Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct LogWriteOutput {
    #[serde(rename = "accepted")] pub accepted: bool,
    #[serde(rename = "truncated")] pub truncated: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AppCallCallInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "app")] pub app: String,
    #[serde(rename = "export")] pub export: String,
    #[serde(rename = "payload", skip_serializing_if = "Option::is_none")] pub payload: Option<serde_json::Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AppCallCallOutput {
    #[serde(rename = "result")] pub result: serde_json::Value,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AppCallRegistryInput {
    #[serde(rename = "op")] pub op: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AppCallRegistryOutputAppsItem {
    #[serde(rename = "app")] pub app: String,
    #[serde(rename = "mount")] pub mount: String,
    #[serde(rename = "version")] pub version: String,
    #[serde(rename = "menu")] pub menu: Vec<serde_json::Value>,
    #[serde(rename = "permissions")] pub permissions: Vec<serde_json::Value>,
    #[serde(rename = "tools")] pub tools: Vec<serde_json::Value>,
    #[serde(rename = "untrusted")] pub untrusted: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AppCallRegistryOutput {
    #[serde(rename = "apps")] pub apps: Vec<AppCallRegistryOutputAppsItem>,
    #[serde(rename = "untrusted")] pub untrusted: bool,
    #[serde(rename = "permissionsNote")] pub permissions_note: String,
    #[serde(rename = "trustNote")] pub trust_note: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TelemetryCaptureErrorInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "message")] pub message: String,
    #[serde(rename = "type")] pub r#type: String,
    #[serde(rename = "level", skip_serializing_if = "Option::is_none")] pub level: Option<String>,
    #[serde(rename = "stack", skip_serializing_if = "Option::is_none")] pub stack: Option<String>,
    #[serde(rename = "fingerprint", skip_serializing_if = "Option::is_none")] pub fingerprint: Option<Vec<String>>,
    #[serde(rename = "tags", skip_serializing_if = "Option::is_none")] pub tags: Option<serde_json::Value>,
    #[serde(rename = "extra", skip_serializing_if = "Option::is_none")] pub extra: Option<serde_json::Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TelemetryCaptureErrorOutput {
    #[serde(rename = "id")] pub id: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TelemetryEventInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "name")] pub name: String,
    #[serde(rename = "properties", skip_serializing_if = "Option::is_none")] pub properties: Option<serde_json::Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TelemetryEventOutput {
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TelemetryMetricInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "name")] pub name: String,
    #[serde(rename = "kind")] pub kind: String,
    #[serde(rename = "value")] pub value: f64,
    #[serde(rename = "tags", skip_serializing_if = "Option::is_none")] pub tags: Option<serde_json::Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TelemetryMetricOutput {
}
