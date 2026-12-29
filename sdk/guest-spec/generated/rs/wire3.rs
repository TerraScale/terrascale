use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TelemetrySpanInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "name")] pub name: String,
    #[serde(rename = "startAgoUs")] pub start_ago_us: i64,
    #[serde(rename = "durationUs")] pub duration_us: i64,
    #[serde(rename = "parent", skip_serializing_if = "Option::is_none")] pub parent: Option<String>,
    #[serde(rename = "attributes", skip_serializing_if = "Option::is_none")] pub attributes: Option<serde_json::Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TelemetrySpanOutput {
    #[serde(rename = "accepted")] pub accepted: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportHandleInputUploadsItem {
    #[serde(rename = "field")] pub field: String,
    #[serde(rename = "fileName")] pub file_name: String,
    #[serde(rename = "key")] pub key: String,
    #[serde(rename = "bucket")] pub bucket: String,
    #[serde(rename = "sizeBytes")] pub size_bytes: i64,
    #[serde(rename = "sha256")] pub sha256: String,
    #[serde(rename = "contentType")] pub content_type: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportHandleInputUserValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "email", skip_serializing_if = "Option::is_none")] pub email: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportHandleInputTenantValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "externalId")] pub external_id: String,
    #[serde(rename = "slug", skip_serializing_if = "Option::is_none")] pub slug: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportHandleInputInstance {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "calls", skip_serializing_if = "Option::is_none")] pub calls: Option<i64>,
    #[serde(rename = "startedAt", skip_serializing_if = "Option::is_none")] pub started_at: Option<String>,
    #[serde(rename = "key", skip_serializing_if = "Option::is_none")] pub key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportHandleInput {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "method")] pub method: String,
    #[serde(rename = "path")] pub path: String,
    #[serde(rename = "query")] pub query: String,
    #[serde(rename = "headers")] pub headers: Vec<Vec<String>>,
    #[serde(rename = "cookies")] pub cookies: serde_json::Value,
    #[serde(rename = "host")] pub host: String,
    #[serde(rename = "scheme")] pub scheme: String,
    #[serde(rename = "mount")] pub mount: String,
    #[serde(rename = "ip")] pub ip: String,
    #[serde(rename = "app")] pub app: String,
    #[serde(rename = "version")] pub version: String,
    #[serde(rename = "uploads")] pub uploads: Vec<ExportHandleInputUploadsItem>,
    #[serde(rename = "fields")] pub fields: serde_json::Value,
    #[serde(rename = "time")] pub time: String,
    #[serde(rename = "sharedAssets")] pub shared_assets: serde_json::Value,
    #[serde(rename = "user", skip_serializing_if = "Option::is_none")] pub user: Option<ExportHandleInputUserValue>,
    #[serde(rename = "tenant", skip_serializing_if = "Option::is_none")] pub tenant: Option<ExportHandleInputTenantValue>,
    #[serde(rename = "instance", skip_serializing_if = "Option::is_none")] pub instance: Option<ExportHandleInputInstance>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportHandleOutputCookiesItem {
    #[serde(rename = "name")] pub name: String,
    #[serde(rename = "value")] pub value: String,
    #[serde(rename = "path", skip_serializing_if = "Option::is_none")] pub path: Option<String>,
    #[serde(rename = "domain", skip_serializing_if = "Option::is_none")] pub domain: Option<String>,
    #[serde(rename = "maxAge", skip_serializing_if = "Option::is_none")] pub max_age: Option<i64>,
    #[serde(rename = "httpOnly", skip_serializing_if = "Option::is_none")] pub http_only: Option<bool>,
    #[serde(rename = "secure", skip_serializing_if = "Option::is_none")] pub secure: Option<bool>,
    #[serde(rename = "sameSite", skip_serializing_if = "Option::is_none")] pub same_site: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportHandleOutput {
    #[serde(rename = "status")] pub status: i64,
    #[serde(rename = "headers", skip_serializing_if = "Option::is_none")] pub headers: Option<Vec<Vec<String>>>,
    #[serde(rename = "cookies", skip_serializing_if = "Option::is_none")] pub cookies: Option<Vec<ExportHandleOutputCookiesItem>>,
    #[serde(rename = "directive", skip_serializing_if = "Option::is_none")] pub directive: Option<serde_json::Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportBeforeUploadInputUploadsItem {
    #[serde(rename = "field")] pub field: String,
    #[serde(rename = "fileName")] pub file_name: String,
    #[serde(rename = "key")] pub key: String,
    #[serde(rename = "bucket")] pub bucket: String,
    #[serde(rename = "sizeBytes")] pub size_bytes: i64,
    #[serde(rename = "sha256")] pub sha256: String,
    #[serde(rename = "contentType")] pub content_type: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportBeforeUploadInputUserValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "email", skip_serializing_if = "Option::is_none")] pub email: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportBeforeUploadInputTenantValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "externalId")] pub external_id: String,
    #[serde(rename = "slug", skip_serializing_if = "Option::is_none")] pub slug: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportBeforeUploadInputInstance {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "calls", skip_serializing_if = "Option::is_none")] pub calls: Option<i64>,
    #[serde(rename = "startedAt", skip_serializing_if = "Option::is_none")] pub started_at: Option<String>,
    #[serde(rename = "key", skip_serializing_if = "Option::is_none")] pub key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportBeforeUploadInput {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "method")] pub method: String,
    #[serde(rename = "path")] pub path: String,
    #[serde(rename = "query")] pub query: String,
    #[serde(rename = "headers")] pub headers: Vec<Vec<String>>,
    #[serde(rename = "cookies")] pub cookies: serde_json::Value,
    #[serde(rename = "host")] pub host: String,
    #[serde(rename = "scheme")] pub scheme: String,
    #[serde(rename = "mount")] pub mount: String,
    #[serde(rename = "ip")] pub ip: String,
    #[serde(rename = "app")] pub app: String,
    #[serde(rename = "version")] pub version: String,
    #[serde(rename = "uploads")] pub uploads: Vec<ExportBeforeUploadInputUploadsItem>,
    #[serde(rename = "fields")] pub fields: serde_json::Value,
    #[serde(rename = "time")] pub time: String,
    #[serde(rename = "sharedAssets")] pub shared_assets: serde_json::Value,
    #[serde(rename = "user", skip_serializing_if = "Option::is_none")] pub user: Option<ExportBeforeUploadInputUserValue>,
    #[serde(rename = "tenant", skip_serializing_if = "Option::is_none")] pub tenant: Option<ExportBeforeUploadInputTenantValue>,
    #[serde(rename = "instance", skip_serializing_if = "Option::is_none")] pub instance: Option<ExportBeforeUploadInputInstance>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportBeforeUploadOutputCookiesItem {
    #[serde(rename = "name")] pub name: String,
    #[serde(rename = "value")] pub value: String,
    #[serde(rename = "path", skip_serializing_if = "Option::is_none")] pub path: Option<String>,
    #[serde(rename = "domain", skip_serializing_if = "Option::is_none")] pub domain: Option<String>,
    #[serde(rename = "maxAge", skip_serializing_if = "Option::is_none")] pub max_age: Option<i64>,
    #[serde(rename = "httpOnly", skip_serializing_if = "Option::is_none")] pub http_only: Option<bool>,
    #[serde(rename = "secure", skip_serializing_if = "Option::is_none")] pub secure: Option<bool>,
    #[serde(rename = "sameSite", skip_serializing_if = "Option::is_none")] pub same_site: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportBeforeUploadOutput {
    #[serde(rename = "status")] pub status: i64,
    #[serde(rename = "headers", skip_serializing_if = "Option::is_none")] pub headers: Option<Vec<Vec<String>>>,
    #[serde(rename = "cookies", skip_serializing_if = "Option::is_none")] pub cookies: Option<Vec<ExportBeforeUploadOutputCookiesItem>>,
    #[serde(rename = "directive", skip_serializing_if = "Option::is_none")] pub directive: Option<serde_json::Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnWsConnectInputUploadsItem {
    #[serde(rename = "field")] pub field: String,
    #[serde(rename = "fileName")] pub file_name: String,
    #[serde(rename = "key")] pub key: String,
    #[serde(rename = "bucket")] pub bucket: String,
    #[serde(rename = "sizeBytes")] pub size_bytes: i64,
    #[serde(rename = "sha256")] pub sha256: String,
    #[serde(rename = "contentType")] pub content_type: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnWsConnectInputUserValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "email", skip_serializing_if = "Option::is_none")] pub email: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnWsConnectInputTenantValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "externalId")] pub external_id: String,
    #[serde(rename = "slug", skip_serializing_if = "Option::is_none")] pub slug: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnWsConnectInputInstance {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "calls", skip_serializing_if = "Option::is_none")] pub calls: Option<i64>,
    #[serde(rename = "startedAt", skip_serializing_if = "Option::is_none")] pub started_at: Option<String>,
    #[serde(rename = "key", skip_serializing_if = "Option::is_none")] pub key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnWsConnectInput {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "method")] pub method: String,
    #[serde(rename = "path")] pub path: String,
    #[serde(rename = "query")] pub query: String,
    #[serde(rename = "headers")] pub headers: Vec<Vec<String>>,
    #[serde(rename = "cookies")] pub cookies: serde_json::Value,
    #[serde(rename = "host")] pub host: String,
    #[serde(rename = "scheme")] pub scheme: String,
    #[serde(rename = "mount")] pub mount: String,
    #[serde(rename = "ip")] pub ip: String,
    #[serde(rename = "app")] pub app: String,
    #[serde(rename = "version")] pub version: String,
    #[serde(rename = "uploads")] pub uploads: Vec<ExportOnWsConnectInputUploadsItem>,
    #[serde(rename = "fields")] pub fields: serde_json::Value,
    #[serde(rename = "time")] pub time: String,
    #[serde(rename = "sharedAssets")] pub shared_assets: serde_json::Value,
    #[serde(rename = "user", skip_serializing_if = "Option::is_none")] pub user: Option<ExportOnWsConnectInputUserValue>,
    #[serde(rename = "tenant", skip_serializing_if = "Option::is_none")] pub tenant: Option<ExportOnWsConnectInputTenantValue>,
    #[serde(rename = "instance", skip_serializing_if = "Option::is_none")] pub instance: Option<ExportOnWsConnectInputInstance>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnWsConnectOutputCookiesItem {
    #[serde(rename = "name")] pub name: String,
    #[serde(rename = "value")] pub value: String,
    #[serde(rename = "path", skip_serializing_if = "Option::is_none")] pub path: Option<String>,
    #[serde(rename = "domain", skip_serializing_if = "Option::is_none")] pub domain: Option<String>,
    #[serde(rename = "maxAge", skip_serializing_if = "Option::is_none")] pub max_age: Option<i64>,
    #[serde(rename = "httpOnly", skip_serializing_if = "Option::is_none")] pub http_only: Option<bool>,
    #[serde(rename = "secure", skip_serializing_if = "Option::is_none")] pub secure: Option<bool>,
    #[serde(rename = "sameSite", skip_serializing_if = "Option::is_none")] pub same_site: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnWsConnectOutput {
    #[serde(rename = "status")] pub status: i64,
    #[serde(rename = "headers", skip_serializing_if = "Option::is_none")] pub headers: Option<Vec<Vec<String>>>,
    #[serde(rename = "cookies", skip_serializing_if = "Option::is_none")] pub cookies: Option<Vec<ExportOnWsConnectOutputCookiesItem>>,
    #[serde(rename = "directive", skip_serializing_if = "Option::is_none")] pub directive: Option<serde_json::Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnWsMessageInputUserValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "email", skip_serializing_if = "Option::is_none")] pub email: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnWsMessageInputTenantValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "externalId")] pub external_id: String,
    #[serde(rename = "slug", skip_serializing_if = "Option::is_none")] pub slug: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnWsMessageInputInstance {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "calls", skip_serializing_if = "Option::is_none")] pub calls: Option<i64>,
    #[serde(rename = "startedAt", skip_serializing_if = "Option::is_none")] pub started_at: Option<String>,
    #[serde(rename = "key", skip_serializing_if = "Option::is_none")] pub key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnWsMessageInput {
    #[serde(rename = "connection")] pub connection: String,
    #[serde(rename = "rooms")] pub rooms: Vec<String>,
    #[serde(rename = "state", skip_serializing_if = "Option::is_none")] pub state: Option<serde_json::Value>,
    #[serde(rename = "binary")] pub binary: bool,
    #[serde(rename = "user", skip_serializing_if = "Option::is_none")] pub user: Option<ExportOnWsMessageInputUserValue>,
    #[serde(rename = "tenant", skip_serializing_if = "Option::is_none")] pub tenant: Option<ExportOnWsMessageInputTenantValue>,
    #[serde(rename = "instance", skip_serializing_if = "Option::is_none")] pub instance: Option<ExportOnWsMessageInputInstance>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnWsMessageOutput {
    #[serde(rename = "actions")] pub actions: Vec<serde_json::Value>,
    #[serde(rename = "state", skip_serializing_if = "Option::is_none")] pub state: Option<serde_json::Value>,
    #[serde(rename = "parts", skip_serializing_if = "Option::is_none")] pub parts: Option<Vec<i64>>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnWsCloseInputInstance {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "calls", skip_serializing_if = "Option::is_none")] pub calls: Option<i64>,
    #[serde(rename = "startedAt", skip_serializing_if = "Option::is_none")] pub started_at: Option<String>,
    #[serde(rename = "key", skip_serializing_if = "Option::is_none")] pub key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnWsCloseInput {
    #[serde(rename = "connection")] pub connection: String,
    #[serde(rename = "rooms")] pub rooms: Vec<String>,
    #[serde(rename = "state", skip_serializing_if = "Option::is_none")] pub state: Option<serde_json::Value>,
    #[serde(rename = "code")] pub code: i64,
    #[serde(rename = "instance", skip_serializing_if = "Option::is_none")] pub instance: Option<ExportOnWsCloseInputInstance>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnWsCloseOutput {
    #[serde(rename = "actions", skip_serializing_if = "Option::is_none")] pub actions: Option<Vec<serde_json::Value>>,
    #[serde(rename = "state", skip_serializing_if = "Option::is_none")] pub state: Option<serde_json::Value>,
    #[serde(rename = "parts", skip_serializing_if = "Option::is_none")] pub parts: Option<Vec<i64>>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportRenderInputChangesItem {
    #[serde(rename = "database")] pub database: String,
    #[serde(rename = "collection")] pub collection: String,
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "op")] pub op: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportRenderInputMessage {
    #[serde(rename = "event")] pub event: String,
    #[serde(rename = "data", skip_serializing_if = "Option::is_none")] pub data: Option<serde_json::Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportRenderInputUserValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "email", skip_serializing_if = "Option::is_none")] pub email: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportRenderInputTenantValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "externalId")] pub external_id: String,
    #[serde(rename = "slug", skip_serializing_if = "Option::is_none")] pub slug: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportRenderInputInstance {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "calls", skip_serializing_if = "Option::is_none")] pub calls: Option<i64>,
    #[serde(rename = "startedAt", skip_serializing_if = "Option::is_none")] pub started_at: Option<String>,
    #[serde(rename = "key", skip_serializing_if = "Option::is_none")] pub key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportRenderInput {
    #[serde(rename = "event")] pub event: String,
    #[serde(rename = "changes", skip_serializing_if = "Option::is_none")] pub changes: Option<Vec<ExportRenderInputChangesItem>>,
    #[serde(rename = "message", skip_serializing_if = "Option::is_none")] pub message: Option<ExportRenderInputMessage>,
    #[serde(rename = "state", skip_serializing_if = "Option::is_none")] pub state: Option<serde_json::Value>,
    #[serde(rename = "path")] pub path: String,
    #[serde(rename = "query")] pub query: String,
    #[serde(rename = "version")] pub version: String,
    #[serde(rename = "user", skip_serializing_if = "Option::is_none")] pub user: Option<ExportRenderInputUserValue>,
    #[serde(rename = "tenant", skip_serializing_if = "Option::is_none")] pub tenant: Option<ExportRenderInputTenantValue>,
    #[serde(rename = "instance", skip_serializing_if = "Option::is_none")] pub instance: Option<ExportRenderInputInstance>,
    #[serde(rename = "room", skip_serializing_if = "Option::is_none")] pub room: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportRenderOutput {
    #[serde(rename = "events")] pub events: Vec<serde_json::Value>,
    #[serde(rename = "state", skip_serializing_if = "Option::is_none")] pub state: Option<serde_json::Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportTransformInputInstance {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "calls", skip_serializing_if = "Option::is_none")] pub calls: Option<i64>,
    #[serde(rename = "startedAt", skip_serializing_if = "Option::is_none")] pub started_at: Option<String>,
    #[serde(rename = "key", skip_serializing_if = "Option::is_none")] pub key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportTransformInput {
    #[serde(rename = "event")] pub event: String,
    #[serde(rename = "data")] pub data: String,
    #[serde(rename = "index")] pub index: i64,
    #[serde(rename = "state", skip_serializing_if = "Option::is_none")] pub state: Option<serde_json::Value>,
    #[serde(rename = "instance", skip_serializing_if = "Option::is_none")] pub instance: Option<ExportTransformInputInstance>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportTransformOutput {
    #[serde(rename = "events")] pub events: Vec<serde_json::Value>,
    #[serde(rename = "state", skip_serializing_if = "Option::is_none")] pub state: Option<serde_json::Value>,
    #[serde(rename = "done", skip_serializing_if = "Option::is_none")] pub done: Option<bool>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnQueueMessageInputInstance {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "calls", skip_serializing_if = "Option::is_none")] pub calls: Option<i64>,
    #[serde(rename = "startedAt", skip_serializing_if = "Option::is_none")] pub started_at: Option<String>,
    #[serde(rename = "key", skip_serializing_if = "Option::is_none")] pub key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnQueueMessageInputTenantValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "externalId")] pub external_id: String,
    #[serde(rename = "slug", skip_serializing_if = "Option::is_none")] pub slug: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnQueueMessageInput {
    #[serde(rename = "queue")] pub queue: String,
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "attempt")] pub attempt: i64,
    #[serde(rename = "payload")] pub payload: serde_json::Value,
    #[serde(rename = "instance", skip_serializing_if = "Option::is_none")] pub instance: Option<ExportOnQueueMessageInputInstance>,
    #[serde(rename = "tenant", skip_serializing_if = "Option::is_none")] pub tenant: Option<ExportOnQueueMessageInputTenantValue>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnQueueMessageOutput {
    #[serde(rename = "ok", skip_serializing_if = "Option::is_none")] pub ok: Option<bool>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnJobInputInstance {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "calls", skip_serializing_if = "Option::is_none")] pub calls: Option<i64>,
    #[serde(rename = "startedAt", skip_serializing_if = "Option::is_none")] pub started_at: Option<String>,
    #[serde(rename = "key", skip_serializing_if = "Option::is_none")] pub key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnJobInputTenantValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "externalId")] pub external_id: String,
    #[serde(rename = "slug", skip_serializing_if = "Option::is_none")] pub slug: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnJobInput {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "export")] pub export: String,
    #[serde(rename = "attempt")] pub attempt: i64,
    #[serde(rename = "payload")] pub payload: serde_json::Value,
    #[serde(rename = "dueAt")] pub due_at: String,
    #[serde(rename = "instance", skip_serializing_if = "Option::is_none")] pub instance: Option<ExportOnJobInputInstance>,
    #[serde(rename = "tenant", skip_serializing_if = "Option::is_none")] pub tenant: Option<ExportOnJobInputTenantValue>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnJobOutput {
    #[serde(rename = "ok", skip_serializing_if = "Option::is_none")] pub ok: Option<bool>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnCronInputTenantValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "externalId")] pub external_id: String,
    #[serde(rename = "slug", skip_serializing_if = "Option::is_none")] pub slug: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnCronInputInstance {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "calls", skip_serializing_if = "Option::is_none")] pub calls: Option<i64>,
    #[serde(rename = "startedAt", skip_serializing_if = "Option::is_none")] pub started_at: Option<String>,
    #[serde(rename = "key", skip_serializing_if = "Option::is_none")] pub key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnCronInput {
    #[serde(rename = "name")] pub name: String,
    #[serde(rename = "scheduledAt")] pub scheduled_at: String,
    #[serde(rename = "attempt")] pub attempt: i64,
    #[serde(rename = "tenant", skip_serializing_if = "Option::is_none")] pub tenant: Option<ExportOnCronInputTenantValue>,
    #[serde(rename = "instance", skip_serializing_if = "Option::is_none")] pub instance: Option<ExportOnCronInputInstance>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnCronOutput {
    #[serde(rename = "ok", skip_serializing_if = "Option::is_none")] pub ok: Option<bool>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnStartInputTenantValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "externalId")] pub external_id: String,
    #[serde(rename = "slug", skip_serializing_if = "Option::is_none")] pub slug: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnStartInputInstance {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "calls", skip_serializing_if = "Option::is_none")] pub calls: Option<i64>,
    #[serde(rename = "startedAt", skip_serializing_if = "Option::is_none")] pub started_at: Option<String>,
    #[serde(rename = "key", skip_serializing_if = "Option::is_none")] pub key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnStartInput {
    #[serde(rename = "tenant", skip_serializing_if = "Option::is_none")] pub tenant: Option<ExportOnStartInputTenantValue>,
    #[serde(rename = "version")] pub version: String,
    #[serde(rename = "instance")] pub instance: ExportOnStartInputInstance,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnStartOutput {
    #[serde(rename = "ok", skip_serializing_if = "Option::is_none")] pub ok: Option<bool>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnStopInput {
    #[serde(rename = "reason")] pub reason: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportOnStopOutput {
    #[serde(rename = "ok", skip_serializing_if = "Option::is_none")] pub ok: Option<bool>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportPaymentQuoteInputUserValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "email", skip_serializing_if = "Option::is_none")] pub email: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportPaymentQuoteInputTenantValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "externalId")] pub external_id: String,
    #[serde(rename = "slug", skip_serializing_if = "Option::is_none")] pub slug: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportPaymentQuoteInputInstance {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "calls", skip_serializing_if = "Option::is_none")] pub calls: Option<i64>,
    #[serde(rename = "startedAt", skip_serializing_if = "Option::is_none")] pub started_at: Option<String>,
    #[serde(rename = "key", skip_serializing_if = "Option::is_none")] pub key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportPaymentQuoteInput {
    #[serde(rename = "reference")] pub reference: String,
    #[serde(rename = "page")] pub page: String,
    #[serde(rename = "user", skip_serializing_if = "Option::is_none")] pub user: Option<ExportPaymentQuoteInputUserValue>,
    #[serde(rename = "tenant", skip_serializing_if = "Option::is_none")] pub tenant: Option<ExportPaymentQuoteInputTenantValue>,
    #[serde(rename = "instance", skip_serializing_if = "Option::is_none")] pub instance: Option<ExportPaymentQuoteInputInstance>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportPaymentQuoteOutput {
    #[serde(rename = "reference")] pub reference: String,
    #[serde(rename = "amount")] pub amount: i64,
    #[serde(rename = "currency")] pub currency: String,
    #[serde(rename = "title")] pub title: String,
    #[serde(rename = "language", skip_serializing_if = "Option::is_none")] pub language: Option<String>,
    #[serde(rename = "status", skip_serializing_if = "Option::is_none")] pub status: Option<i64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportPaymentConfirmInputInstance {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "calls", skip_serializing_if = "Option::is_none")] pub calls: Option<i64>,
    #[serde(rename = "startedAt", skip_serializing_if = "Option::is_none")] pub started_at: Option<String>,
    #[serde(rename = "key", skip_serializing_if = "Option::is_none")] pub key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportPaymentConfirmInputTenantValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "externalId")] pub external_id: String,
    #[serde(rename = "slug", skip_serializing_if = "Option::is_none")] pub slug: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportPaymentConfirmInput {
    #[serde(rename = "reference")] pub reference: String,
    #[serde(rename = "receipt")] pub receipt: String,
    #[serde(rename = "amount")] pub amount: i64,
    #[serde(rename = "currency")] pub currency: String,
    #[serde(rename = "mode")] pub mode: String,
    #[serde(rename = "userId")] pub user_id: String,
    #[serde(rename = "page")] pub page: String,
    #[serde(rename = "invocationId")] pub invocation_id: String,
    #[serde(rename = "instance", skip_serializing_if = "Option::is_none")] pub instance: Option<ExportPaymentConfirmInputInstance>,
    #[serde(rename = "tenant", skip_serializing_if = "Option::is_none")] pub tenant: Option<ExportPaymentConfirmInputTenantValue>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportPaymentConfirmOutput {
    #[serde(rename = "status")] pub status: i64,
    #[serde(rename = "reference", skip_serializing_if = "Option::is_none")] pub reference: Option<String>,
    #[serde(rename = "receipt", skip_serializing_if = "Option::is_none")] pub receipt: Option<String>,
    #[serde(rename = "amount", skip_serializing_if = "Option::is_none")] pub amount: Option<i64>,
    #[serde(rename = "currency", skip_serializing_if = "Option::is_none")] pub currency: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportDescribeManifestInputInstance {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "calls", skip_serializing_if = "Option::is_none")] pub calls: Option<i64>,
    #[serde(rename = "startedAt", skip_serializing_if = "Option::is_none")] pub started_at: Option<String>,
    #[serde(rename = "key", skip_serializing_if = "Option::is_none")] pub key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportDescribeManifestInput {
    #[serde(rename = "instance", skip_serializing_if = "Option::is_none")] pub instance: Option<ExportDescribeManifestInputInstance>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportDescribeManifestOutput {
    #[serde(rename = "menu", skip_serializing_if = "Option::is_none")] pub menu: Option<Vec<serde_json::Value>>,
    #[serde(rename = "permissions", skip_serializing_if = "Option::is_none")] pub permissions: Option<Vec<serde_json::Value>>,
    #[serde(rename = "tools", skip_serializing_if = "Option::is_none")] pub tools: Option<Vec<serde_json::Value>>,
}
