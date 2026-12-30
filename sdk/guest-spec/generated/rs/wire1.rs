use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FilesGetInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "bucket")] pub bucket: String,
    #[serde(rename = "key")] pub key: String,
    #[serde(rename = "offset", skip_serializing_if = "Option::is_none")] pub offset: Option<i64>,
    #[serde(rename = "length", skip_serializing_if = "Option::is_none")] pub length: Option<i64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FilesGetOutput {
    #[serde(rename = "key")] pub key: String,
    #[serde(rename = "sizeBytes")] pub size_bytes: i64,
    #[serde(rename = "sha256")] pub sha256: String,
    #[serde(rename = "contentType")] pub content_type: String,
    #[serde(rename = "etag")] pub etag: String,
    #[serde(rename = "updatedAt")] pub updated_at: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FilesHeadInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "bucket")] pub bucket: String,
    #[serde(rename = "key")] pub key: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FilesHeadOutputValue {
    #[serde(rename = "key")] pub key: String,
    #[serde(rename = "sizeBytes")] pub size_bytes: i64,
    #[serde(rename = "sha256")] pub sha256: String,
    #[serde(rename = "contentType")] pub content_type: String,
    #[serde(rename = "etag")] pub etag: String,
    #[serde(rename = "updatedAt")] pub updated_at: String,
}

pub type FilesHeadOutput = Option<FilesHeadOutputValue>;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FilesListInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "bucket")] pub bucket: String,
    #[serde(rename = "prefix", skip_serializing_if = "Option::is_none")] pub prefix: Option<String>,
    #[serde(rename = "limit", skip_serializing_if = "Option::is_none")] pub limit: Option<i64>,
    #[serde(rename = "cursor", skip_serializing_if = "Option::is_none")] pub cursor: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FilesListOutputItemsItem {
    #[serde(rename = "key")] pub key: String,
    #[serde(rename = "sizeBytes")] pub size_bytes: i64,
    #[serde(rename = "sha256")] pub sha256: String,
    #[serde(rename = "contentType")] pub content_type: String,
    #[serde(rename = "etag")] pub etag: String,
    #[serde(rename = "updatedAt")] pub updated_at: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FilesListOutput {
    #[serde(rename = "items")] pub items: Vec<FilesListOutputItemsItem>,
    #[serde(rename = "nextCursor", skip_serializing_if = "Option::is_none")] pub next_cursor: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FilesDeleteInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "bucket")] pub bucket: String,
    #[serde(rename = "key")] pub key: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FilesDeleteOutput {
    #[serde(rename = "deleted")] pub deleted: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct QueuesSendInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "queue")] pub queue: String,
    #[serde(rename = "payload", skip_serializing_if = "Option::is_none")] pub payload: Option<serde_json::Value>,
    #[serde(rename = "delaySeconds", skip_serializing_if = "Option::is_none")] pub delay_seconds: Option<f64>,
    #[serde(rename = "dedupeKey", skip_serializing_if = "Option::is_none")] pub dedupe_key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct QueuesSendOutput {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "visibleAt", skip_serializing_if = "Option::is_none")] pub visible_at: Option<String>,
    #[serde(rename = "deduplicated")] pub deduplicated: bool,
    #[serde(rename = "state", skip_serializing_if = "Option::is_none")] pub state: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct QueuesReceiveInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "queue")] pub queue: String,
    #[serde(rename = "max", skip_serializing_if = "Option::is_none")] pub max: Option<i64>,
    #[serde(rename = "leaseSeconds", skip_serializing_if = "Option::is_none")] pub lease_seconds: Option<f64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct QueuesReceiveOutputMessagesItem {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "queue")] pub queue: String,
    #[serde(rename = "payload")] pub payload: serde_json::Value,
    #[serde(rename = "attempt")] pub attempt: i64,
    #[serde(rename = "maxAttempts")] pub max_attempts: i64,
    #[serde(rename = "enqueuedAt")] pub enqueued_at: String,
    #[serde(rename = "expiresAt")] pub expires_at: String,
    #[serde(rename = "lease")] pub lease: String,
    #[serde(rename = "key", skip_serializing_if = "Option::is_none")] pub key: Option<String>,
    #[serde(rename = "lastError", skip_serializing_if = "Option::is_none")] pub last_error: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct QueuesReceiveOutput {
    #[serde(rename = "messages")] pub messages: Vec<QueuesReceiveOutputMessagesItem>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct QueuesAckInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "queue")] pub queue: String,
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "lease")] pub lease: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct QueuesAckOutput {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "acked")] pub acked: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct QueuesRetryInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "queue")] pub queue: String,
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "lease")] pub lease: String,
    #[serde(rename = "delaySeconds", skip_serializing_if = "Option::is_none")] pub delay_seconds: Option<f64>,
    #[serde(rename = "error", skip_serializing_if = "Option::is_none")] pub error: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct QueuesRetryOutput {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "retried")] pub retried: bool,
    #[serde(rename = "attempt", skip_serializing_if = "Option::is_none")] pub attempt: Option<i64>,
    #[serde(rename = "visibleAt", skip_serializing_if = "Option::is_none")] pub visible_at: Option<String>,
    #[serde(rename = "deadLettered", skip_serializing_if = "Option::is_none")] pub dead_lettered: Option<bool>,
    #[serde(rename = "reason", skip_serializing_if = "Option::is_none")] pub reason: Option<String>,
    #[serde(rename = "attempts", skip_serializing_if = "Option::is_none")] pub attempts: Option<i64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct QueuesDeadLetterInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "queue")] pub queue: String,
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "lease")] pub lease: String,
    #[serde(rename = "reason", skip_serializing_if = "Option::is_none")] pub reason: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct QueuesDeadLetterOutput {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "deadLettered")] pub dead_lettered: bool,
    #[serde(rename = "reason")] pub reason: String,
    #[serde(rename = "attempts")] pub attempts: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct QueuesExtendInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "queue")] pub queue: String,
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "lease")] pub lease: String,
    #[serde(rename = "leaseSeconds")] pub lease_seconds: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct QueuesExtendOutput {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "lease")] pub lease: String,
    #[serde(rename = "expiresAt")] pub expires_at: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct JobsScheduleInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "export")] pub export: String,
    #[serde(rename = "payload", skip_serializing_if = "Option::is_none")] pub payload: Option<serde_json::Value>,
    #[serde(rename = "runAt", skip_serializing_if = "Option::is_none")] pub run_at: Option<serde_json::Value>,
    #[serde(rename = "delaySeconds", skip_serializing_if = "Option::is_none")] pub delay_seconds: Option<f64>,
    #[serde(rename = "maxAttempts", skip_serializing_if = "Option::is_none")] pub max_attempts: Option<i64>,
    #[serde(rename = "dedupeKey", skip_serializing_if = "Option::is_none")] pub dedupe_key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct JobsScheduleOutput {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "dueAt")] pub due_at: String,
    #[serde(rename = "deduplicated")] pub deduplicated: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct JobsCancelInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "id")] pub id: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct JobsCancelOutput {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "cancelled")] pub cancelled: bool,
    #[serde(rename = "alreadyCancelled")] pub already_cancelled: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct JobsGetInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "id")] pub id: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct JobsGetOutput {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "export")] pub export: String,
    #[serde(rename = "payload")] pub payload: serde_json::Value,
    #[serde(rename = "dueAt")] pub due_at: String,
    #[serde(rename = "state")] pub state: String,
    #[serde(rename = "attempts")] pub attempts: i64,
    #[serde(rename = "maxAttempts")] pub max_attempts: i64,
    #[serde(rename = "createdAt")] pub created_at: String,
    #[serde(rename = "updatedAt")] pub updated_at: String,
    #[serde(rename = "dedupeKey", skip_serializing_if = "Option::is_none")] pub dedupe_key: Option<String>,
    #[serde(rename = "lastError", skip_serializing_if = "Option::is_none")] pub last_error: Option<String>,
    #[serde(rename = "finishedAt", skip_serializing_if = "Option::is_none")] pub finished_at: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AuthSessionInput {
    #[serde(rename = "op")] pub op: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AuthSessionOutputUserValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "email", skip_serializing_if = "Option::is_none")] pub email: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AuthSessionOutputTenantValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "externalId")] pub external_id: String,
    #[serde(rename = "slug", skip_serializing_if = "Option::is_none")] pub slug: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AuthSessionOutput {
    #[serde(rename = "user", skip_serializing_if = "Option::is_none")] pub user: Option<AuthSessionOutputUserValue>,
    #[serde(rename = "tenant", skip_serializing_if = "Option::is_none")] pub tenant: Option<AuthSessionOutputTenantValue>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AuthFeatureInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "key")] pub key: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AuthFeatureOutput {
    #[serde(rename = "enabled")] pub enabled: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SecretsGetInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "name")] pub name: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SecretsGetOutput {
    #[serde(rename = "value")] pub value: String,
}
