use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::sync::Arc;
use std::time::{Duration, SystemTime};

use crate::database::Database;
use crate::error::{SdkError, SdkResult};
pub(crate) use crate::queue_wire::{
    ceil_millis, check_resource_name, encode_ack_bytes, encode_lease, encode_message, encode_receive,
    visibility_seconds, write_ack_item, write_json_str, write_message_into,
};
use crate::transport::{Call, RequestOptions};

pub const LEASE_LOST: &str = "lease_lost";
pub const MAX_QUEUE_BATCH_MESSAGES: usize = 250;
pub const MAX_QUEUE_RECEIVE_LIMIT: u32 = 250;
pub const MAX_QUEUE_PRIORITY: u8 = 9;
pub const MAX_QUEUE_EXPIRY: Duration = Duration::from_secs(14 * 86_400);
pub const MAX_QUEUE_BODY_BYTES: usize = 256 * 1024;
pub const MAX_QUEUE_WAIT: Duration = Duration::from_secs(30);
pub const MAX_QUEUE_VISIBILITY: Duration = Duration::from_secs(3600);
pub const MAX_QUEUE_DELAY: Duration = Duration::from_secs(7 * 86_400);
pub const MAX_QUEUE_ATTEMPTS: u32 = 100;
pub const MAX_QUEUE_REPLAY_IDS: usize = 100;
pub const MAX_QUEUE_ERROR_LENGTH: usize = 2000;
pub const MAX_RESOURCE_NAME_LENGTH: usize = 96;
pub const DEFAULT_QUEUE_VISIBILITY: Duration = Duration::from_secs(30);

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct QueueStats {
    pub name: String,
    pub ready: u64,
    pub delayed: u64,
    pub in_flight: u64,
    pub dead: u64,
    pub expired_leases: u64,
    pub oldest_ready_at: Option<String>,
    pub oldest_expired_lease_at: Option<String>,
    pub last_received_at: Option<String>,
    pub max_attempts: u32,
    pub visibility_seconds: u32,
    pub enqueued: u64,
    pub acknowledged: u64,
    pub paused: bool,
    pub deduplication_seconds: u32,
    pub content_deduplication: bool,
    pub drop_expired: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub dead_reasons: Option<std::collections::BTreeMap<String, u64>>,
    pub max_in_flight: Option<u32>,
    pub rate_limit: Option<QueueRateLimit>,
    pub topics: Option<Vec<QueueSubscription>>,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct QueueRateLimit {
    pub messages: u32,
    pub seconds: u32,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct QueueSubscription {
    pub topic: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub filter: Option<Value>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct QueueListOptions {
    pub limit: Option<u32>,
    pub cursor: Option<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QueueImportResult {
    pub queues: u64,
    pub messages_imported: u64,
    pub messages_skipped: u64,
    pub dedup_keys_imported: u64,
    pub dedup_keys_skipped: u64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct QueueListPage {
    pub queues: Vec<QueueStats>,
    pub next_cursor: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct QueueConfig {
    pub max_attempts: Option<u32>,
    pub visibility: Option<Duration>,
    pub paused: Option<bool>,
    pub deduplication: Option<Duration>,
    pub content_deduplication: Option<bool>,
    pub drop_expired: Option<bool>,
    pub max_in_flight: Option<u32>,
    pub rate_limit: Option<QueueRateLimit>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct SendOptions {
    pub delay: Option<Duration>,
    pub deliver_at: Option<SystemTime>,
    pub deduplication_id: Option<String>,
    pub group: Option<String>,
    pub tenant: Option<String>,
    pub replace_duplicate: bool,
    pub priority: u8,
    pub expires_in: Option<Duration>,
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct QueueMessage<B = Value> {
    pub body: B,
    pub options: SendOptions,
}

impl<B> QueueMessage<B> {
    pub fn new(body: B) -> Self {
        Self { body, options: SendOptions::default() }
    }

    pub fn with_options(body: B, options: SendOptions) -> Self {
        Self { body, options }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct SentMessage {
    pub id: String,
    pub duplicate: bool,
    pub replaced: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Deserialize)]
#[serde(bound = "T: DeserializeOwned")]
pub struct QueueExchange<T = Value> {
    #[serde(default = "Vec::new")]
    pub messages: Vec<QueueDelivery<T>>,
    #[serde(default)]
    pub acknowledged: u64,
    #[serde(default)]
    pub lost: Vec<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ReceiveOptions {
    pub limit: Option<u32>,
    pub wait: Option<Duration>,
    pub visibility: Option<Duration>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct RetryOptions {
    pub delay: Option<Duration>,
    pub error: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QueueDelivery<T = Value> {
    pub id: String,
    pub body: T,
    #[serde(default)]
    pub group: Option<String>,
    #[serde(default)]
    pub tenant: Option<String>,
    #[serde(default)]
    pub attempt: u32,
    #[serde(default)]
    pub enqueued_at: String,
    pub lease: String,
    #[serde(default)]
    pub expires_at: String,
}

impl QueueDelivery<Value> {
    pub fn decode<T: DeserializeOwned>(self) -> SdkResult<QueueDelivery<T>> {
        let body = serde_json::from_value(self.body)
            .map_err(|e| SdkError::parse_error(format!("Failed to decode queue message body: {e}")))?;
        Ok(QueueDelivery {
            id: self.id,
            body,
            group: self.group,
            tenant: self.tenant,
            attempt: self.attempt,
            enqueued_at: self.enqueued_at,
            lease: self.lease,
            expires_at: self.expires_at,
        })
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QueueMessageInfo<T = Value> {
    pub id: String,
    pub body: T,
    pub state: String,
    #[serde(default)]
    pub group: Option<String>,
    #[serde(default)]
    pub tenant: Option<String>,
    #[serde(default)]
    pub attempt: u32,
    #[serde(default)]
    pub enqueued_at: String,
    #[serde(default)]
    pub due_at: Option<String>,
    #[serde(default)]
    pub expires_at: Option<String>,
    #[serde(default)]
    pub last_error: Option<String>,
    #[serde(default)]
    pub dead_reason: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct BrowseOptions {
    pub state: Option<String>,
    pub limit: Option<u32>,
    pub cursor: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", bound(deserialize = "T: DeserializeOwned", serialize = "T: Serialize"))]
pub struct QueueMessagesPage<T = Value> {
    #[serde(default = "Vec::new")]
    pub messages: Vec<QueueMessageInfo<T>>,
    #[serde(default)]
    pub next_cursor: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct LeaseResult {
    pub id: String,
    pub expires_at: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct AckMessage {
    pub id: String,
    pub lease: String,
}

impl AckMessage {
    pub fn new(id: impl Into<String>, lease: impl Into<String>) -> Self {
        Self { id: id.into(), lease: lease.into() }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AckBatchResult {
    pub acknowledged: u64,
    pub lost: Vec<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ReleaseResult {
    pub released: u64,
    pub lost: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ReplayRequest {
    Id(String),
    Ids(Vec<String>),
    All,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ReplayResult {
    pub replayed: u64,
    pub not_found: Vec<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct PurgeResult {
    pub purged: u64,
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub more: bool,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct DeleteQueueResult {
    pub name: String,
    pub deleted: bool,
    pub deleted_messages: u64,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ConfigWire {
    #[serde(skip_serializing_if = "Option::is_none")]
    max_attempts: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    visibility_seconds: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    paused: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    deduplication_seconds: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    content_deduplication: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    drop_expired: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    max_in_flight: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    rate_limit: Option<QueueRateLimit>,
}

#[derive(Deserialize)]
#[serde(bound = "T: DeserializeOwned")]
struct MessageList<T> {
    #[serde(default = "Vec::new")]
    messages: Vec<T>,
}

#[derive(Debug, Clone)]
struct QueuePaths {
    base: String,
    send: String,
    batch: String,
    receive: String,
    ack: String,
    ack_batch: String,
    retry: String,
    extend: String,
}

impl QueuePaths {
    fn build(database: &Database, name: &str) -> Option<Self> {
        let base = database.path(&["queues", name]).ok()?;
        let send = format!("{base}/send");
        let batch = format!("{base}/batch");
        let receive = format!("{base}/receive");
        let ack = format!("{base}/ack");
        let ack_batch = format!("{base}/ack/batch");
        let retry = format!("{base}/retry");
        let extend = format!("{base}/extend");
        Some(Self { base, send, batch, receive, ack, ack_batch, retry, extend })
    }
}

#[derive(Debug, Clone)]
pub struct Queue {
    database: Database,
    name: String,
    paths: Option<Arc<QueuePaths>>,
    error: Option<SdkError>,
    auto_batch: bool,
}

impl Database {
    pub fn queue(&self, name: &str) -> Queue {
        self.queue_with_auto_batch(name, true)
    }

    pub fn queue_with_auto_batch(&self, name: &str, auto_batch: bool) -> Queue {
        let error = check_resource_name("Queue", name).err();
        let paths = if error.is_none() { QueuePaths::build(self, name).map(Arc::new) } else { None };
        Queue { database: self.clone(), name: name.to_owned(), paths, error, auto_batch }
    }

    pub async fn import_queues(&self, ndjson: Vec<u8>, options: Option<&RequestOptions>) -> SdkResult<QueueImportResult> {
        let call = Call::post(self.path(&["queues", "import"])?, options).json_bytes(ndjson);
        self.transport().json(call).await
    }

    pub async fn list_queues(&self, list: Option<&QueueListOptions>, options: Option<&RequestOptions>) -> SdkResult<QueueListPage> {
        let mut call = Call::get(self.path(&["queues"])?, options);
        if let Some(list) = list {
            if let Some(limit) = list.limit {
                if !(1..=100).contains(&limit) {
                    return Err(SdkError::validation_error("limit must be between 1 and 100."));
                }
                call.query.push(("limit", Some(limit.to_string())));
            }
            if let Some(cursor) = list.cursor.as_deref().filter(|c| !c.is_empty()) {
                call.query.push(("cursor", Some(cursor.to_owned())));
            }
        }
        self.transport().json(call).await
    }
}

impl Queue {
    pub fn name(&self) -> &str {
        &self.name
    }

    pub fn database(&self) -> &Database {
        &self.database
    }

    pub fn auto_batch(&self) -> bool {
        self.auto_batch
    }

    pub fn with_auto_batch(&self, enabled: bool) -> Self {
        Self {
            database: self.database.clone(),
            name: self.name.clone(),
            paths: self.paths.clone(),
            error: self.error.clone(),
            auto_batch: enabled,
        }
    }

    pub(crate) fn action_path(&self, action: &str) -> SdkResult<String> {
        self.path(action)
    }

    fn base_path(&self) -> SdkResult<String> {
        if let Some(error) = &self.error {
            return Err(error.clone());
        }
        if let Some(paths) = &self.paths {
            return Ok(paths.base.clone());
        }
        self.database.path(&["queues", &self.name])
    }

    fn path(&self, action: &str) -> SdkResult<String> {
        if let Some(error) = &self.error {
            return Err(error.clone());
        }
        if let Some(paths) = &self.paths {
            let cached = match action {
                "send" => Some(&paths.send),
                "batch" => Some(&paths.batch),
                "receive" => Some(&paths.receive),
                "ack" => Some(&paths.ack),
                "ack/batch" => Some(&paths.ack_batch),
                "retry" => Some(&paths.retry),
                "extend" => Some(&paths.extend),
                _ => None,
            };
            if let Some(path) = cached {
                return Ok(path.clone());
            }
            return Ok(format!("{}/{action}", paths.base));
        }
        self.database.path(&["queues", &self.name, action])
    }

    pub async fn get(&self, options: Option<&RequestOptions>) -> SdkResult<QueueStats> {
        self.database.transport().json(Call::get(self.base_path()?, options)).await
    }

    pub async fn get_with_dead_reasons(&self, options: Option<&RequestOptions>) -> SdkResult<QueueStats> {
        let mut call = Call::get(self.base_path()?, options);
        call.query.push(("deadReasons", Some("true".to_owned())));
        self.database.transport().json(call).await
    }

    pub async fn configure(&self, config: &QueueConfig, options: Option<&RequestOptions>) -> SdkResult<QueueStats> {
        let path = self.base_path()?;
        if let Some(attempts) = config.max_attempts {
            if !(1..=MAX_QUEUE_ATTEMPTS).contains(&attempts) {
                return Err(SdkError::validation_error(format!("maxAttempts must be between 1 and {MAX_QUEUE_ATTEMPTS}.")));
            }
        }
        let visibility_seconds = config.visibility.map(visibility_seconds).transpose()?;
        let deduplication_seconds = config.deduplication.map(|window| ceil_millis(window).div_ceil(1_000));
        if deduplication_seconds.is_some_and(|seconds| !(1..=604_800).contains(&seconds)) {
            return Err(SdkError::validation_error("deduplication must be between 1s and 7 days."));
        }
        if config.rate_limit.is_some_and(|rate| !(1..=3_600).contains(&rate.seconds)) {
            return Err(SdkError::validation_error("rate_limit.seconds must be between 1 and 3600."));
        }
        let body = ConfigWire {
            max_attempts: config.max_attempts,
            visibility_seconds,
            paused: config.paused,
            deduplication_seconds,
            content_deduplication: config.content_deduplication,
            drop_expired: config.drop_expired,
            max_in_flight: config.max_in_flight,
            rate_limit: config.rate_limit,
        };
        self.database.transport().json(Call::patch(path, options).json(&body)?).await
    }

    pub async fn delete(&self, force: bool, options: Option<&RequestOptions>) -> SdkResult<DeleteQueueResult> {
        let mut call = Call::delete(self.base_path()?, options);
        if force {
            call.query.push(("force", Some("true".to_owned())));
        }
        self.database.transport().json(call).await
    }

    pub async fn send<B: Serialize + ?Sized>(&self, body: &B, send: Option<&SendOptions>, options: Option<&RequestOptions>) -> SdkResult<SentMessage> {
        let base_path = self.base_path()?;
        let path = self.path("send")?;
        let mut encoded = Vec::with_capacity(288);
        let default_opts = SendOptions::default();
        let send_opts = send.unwrap_or(&default_opts);
        write_message_into(&mut encoded, body, send_opts)?;
        if self.auto_batch && options.is_none() {
            let batch_path = self.path("batch")?;
            let auth_hash = self.database.transport().queue_auth_hash().await?;
            let retryable = send_opts.deduplication_id.is_some() && !send_opts.replace_duplicate;
            return self
                .database
                .transport()
                .queue_batchers()
                .enqueue_send(self.database.transport(), &base_path, &path, &batch_path, auth_hash, retryable, encoded)
                .await;
        }
        self.database.transport().json(Call::post(path, options).json_bytes(encoded)).await
    }

    pub async fn send_batch<B: Serialize>(&self, messages: &[QueueMessage<B>], options: Option<&RequestOptions>) -> SdkResult<Vec<SentMessage>> {
        let path = self.path("batch")?;
        if messages.is_empty() || messages.len() > MAX_QUEUE_BATCH_MESSAGES {
            return Err(SdkError::validation_error(format!(
                "A queue batch must contain 1 to {MAX_QUEUE_BATCH_MESSAGES} messages."
            )));
        }
        let mut encoded = Vec::with_capacity(messages.len().saturating_mul(288).saturating_add(16));
        encoded.extend_from_slice(br#"{"messages":["#);
        for (i, message) in messages.iter().enumerate() {
            if i > 0 {
                encoded.push(b',');
            }
            write_message_into(&mut encoded, &message.body, &message.options)?;
        }
        encoded.extend_from_slice(b"]}");
        let list: MessageList<SentMessage> =
            self.database.transport().json(Call::post(path, options).json_bytes(encoded)).await?;
        Ok(list.messages)
    }

    pub async fn receive<T: DeserializeOwned>(&self, receive: &ReceiveOptions, options: Option<&RequestOptions>) -> SdkResult<Vec<QueueDelivery<T>>> {
        Ok(self.ack_and_receive(&[], receive, options).await?.messages)
    }

    pub async fn ack_and_receive<T: DeserializeOwned>(
        &self,
        messages: &[AckMessage],
        receive: &ReceiveOptions,
        options: Option<&RequestOptions>,
    ) -> SdkResult<QueueExchange<T>> {
        let path = self.path("receive")?;
        if let Some(limit) = receive.limit {
            if !(1..=MAX_QUEUE_RECEIVE_LIMIT).contains(&limit) {
                return Err(SdkError::validation_error(format!("limit must be between 1 and {MAX_QUEUE_RECEIVE_LIMIT}.")));
            }
        }
        let wait = receive.wait.unwrap_or(Duration::ZERO);
        if wait > MAX_QUEUE_WAIT {
            return Err(SdkError::validation_error("wait must be between 0 and 30s."));
        }
        if messages.len() > MAX_QUEUE_BATCH_MESSAGES {
            return Err(SdkError::validation_error(format!("An ack batch must contain at most {MAX_QUEUE_BATCH_MESSAGES} messages.")));
        }
        if messages.iter().any(|message| message.id.is_empty() || message.lease.is_empty()) {
            return Err(SdkError::validation_error("Message id and lease are required."));
        }
        let vis = receive.visibility.map(visibility_seconds).transpose()?;
        let encoded = encode_receive(receive.limit, wait, vis, messages);
        self.database.transport().json(Call::post(path, options).json_bytes(encoded).grace(wait)).await
    }

    pub async fn cancel(&self, id: &str, options: Option<&RequestOptions>) -> SdkResult<LeaseResult> {
        if let Some(error) = &self.error {
            return Err(error.clone());
        }
        if id.is_empty() {
            return Err(SdkError::validation_error("Message id is required."));
        }
        let path = self.database.path(&["queues", &self.name, "messages", id])?;
        self.database.transport().json(Call::delete(path, options)).await
    }

    pub async fn pause(&self, options: Option<&RequestOptions>) -> SdkResult<QueueStats> {
        self.configure(&QueueConfig { paused: Some(true), ..QueueConfig::default() }, options).await
    }

    pub async fn resume(&self, options: Option<&RequestOptions>) -> SdkResult<QueueStats> {
        self.configure(&QueueConfig { paused: Some(false), ..QueueConfig::default() }, options).await
    }

    pub async fn ack(&self, id: &str, lease: &str, options: Option<&RequestOptions>) -> SdkResult<LeaseResult> {
        if self.auto_batch && options.is_none() {
            let base_path = self.base_path()?;
            let ack_path = self.path("ack")?;
            let ack_batch_path = self.path("ack/batch")?;
            if id.is_empty() || lease.is_empty() {
                return Err(SdkError::validation_error("Message id and lease are required."));
            }
            let auth_hash = self.database.transport().queue_auth_hash().await?;
            return self
                .database
                .transport()
                .queue_batchers()
                .enqueue_ack(
                    self.database.transport(),
                    &base_path,
                    &ack_path,
                    &ack_batch_path,
                    auth_hash,
                    id.to_owned(),
                    lease.to_owned(),
                )
                .await;
        }
        self.lease("ack", id, lease, None, None, None, options).await
    }

    pub async fn ack_batch(&self, messages: &[AckMessage], options: Option<&RequestOptions>) -> SdkResult<AckBatchResult> {
        self.settle_many("ack/batch", messages, options).await
    }

    pub async fn release(&self, messages: &[AckMessage], options: Option<&RequestOptions>) -> SdkResult<ReleaseResult> {
        self.settle_many("release", messages, options).await
    }

    async fn settle_many<R: DeserializeOwned>(&self, action: &str, messages: &[AckMessage], options: Option<&RequestOptions>) -> SdkResult<R> {
        let path = self.path(action)?;
        if messages.is_empty() || messages.len() > MAX_QUEUE_BATCH_MESSAGES {
            return Err(SdkError::validation_error(format!("One call takes 1 to {MAX_QUEUE_BATCH_MESSAGES} messages.")));
        }
        let mut encoded = Vec::with_capacity(messages.len().saturating_mul(84).saturating_add(16));
        encoded.extend_from_slice(br#"{"messages":["#);
        for (i, message) in messages.iter().enumerate() {
            if message.id.is_empty() || message.lease.is_empty() {
                return Err(SdkError::validation_error("Message id and lease are required."));
            }
            if i > 0 {
                encoded.push(b',');
            }
            encoded.extend_from_slice(br#"{"id":"#);
            write_json_str(&mut encoded, &message.id);
            encoded.extend_from_slice(br#","lease":"#);
            write_json_str(&mut encoded, &message.lease);
            encoded.push(b'}');
        }
        encoded.extend_from_slice(b"]}");
        self.database.transport().json(Call::post(path, options).json_bytes(encoded)).await
    }

    pub async fn retry(&self, id: &str, lease: &str, retry: Option<&RetryOptions>, options: Option<&RequestOptions>) -> SdkResult<LeaseResult> {
        if let Some(d) = retry.and_then(|r| r.delay) {
            if d > MAX_QUEUE_DELAY {
                return Err(SdkError::validation_error("Retry delay must be between 0 and 7 days."));
            }
        }
        let delay_ms = retry.and_then(|r| r.delay).filter(|d| !d.is_zero()).map(ceil_millis);
        let error = retry.and_then(|r| r.error.as_deref());
        self.lease("retry", id, lease, delay_ms, None, error, options).await
    }

    pub async fn extend(&self, id: &str, lease: &str, visibility: Option<Duration>, options: Option<&RequestOptions>) -> SdkResult<LeaseResult> {
        let vis = visibility.map(visibility_seconds).transpose()?;
        self.lease("extend", id, lease, None, vis, None, options).await
    }

    pub async fn list_messages<T: DeserializeOwned>(&self, browse: Option<&BrowseOptions>, options: Option<&RequestOptions>) -> SdkResult<QueueMessagesPage<T>> {
        let state = browse.and_then(|b| b.state.as_deref()).unwrap_or("ready");
        if !matches!(state, "ready" | "delayed" | "in_flight" | "dead") {
            return Err(SdkError::validation_error("state must be one of ready, delayed, in_flight or dead."));
        }
        let mut call = Call::get(self.path("messages")?, options);
        call.query.push(("state", Some(state.to_owned())));
        if let Some(browse) = browse {
            if let Some(limit) = browse.limit {
                if !(1..=100).contains(&limit) {
                    return Err(SdkError::validation_error("limit must be between 1 and 100."));
                }
                call.query.push(("limit", Some(limit.to_string())));
            }
            if let Some(cursor) = browse.cursor.as_deref().filter(|c| !c.is_empty()) {
                call.query.push(("cursor", Some(cursor.to_owned())));
            }
        }
        self.database.transport().json(call).await
    }

    pub async fn get_message<T: DeserializeOwned>(&self, id: &str, options: Option<&RequestOptions>) -> SdkResult<QueueMessageInfo<T>> {
        if let Some(error) = &self.error {
            return Err(error.clone());
        }
        if id.is_empty() {
            return Err(SdkError::validation_error("Message id is required."));
        }
        let path = self.database.path(&["queues", &self.name, "messages", id])?;
        self.database.transport().json(Call::get(path, options)).await
    }

    pub async fn replay(&self, request: ReplayRequest, options: Option<&RequestOptions>) -> SdkResult<ReplayResult> {
        let path = self.path("replay")?;
        let body = match request {
            ReplayRequest::Id(id) => {
                if id.is_empty() {
                    return Err(SdkError::validation_error("Message id is required."));
                }
                serde_json::json!({ "id": id })
            }
            ReplayRequest::Ids(ids) => {
                if ids.is_empty() || ids.len() > MAX_QUEUE_REPLAY_IDS {
                    return Err(SdkError::validation_error(format!("ids must contain 1 to {MAX_QUEUE_REPLAY_IDS} message IDs.")));
                }
                if ids.iter().any(String::is_empty) {
                    return Err(SdkError::validation_error("Message ids must not be empty."));
                }
                serde_json::json!({ "ids": ids })
            }
            ReplayRequest::All => serde_json::json!({ "all": true }),
        };
        self.database.transport().json(Call::post(path, options).json(&body)?).await
    }

    pub async fn purge(&self, state: &str, options: Option<&RequestOptions>) -> SdkResult<PurgeResult> {
        let path = self.path("purge")?;
        if !matches!(state, "ready" | "delayed" | "dead") {
            return Err(SdkError::validation_error("state must be one of ready, delayed or dead."));
        }
        let body = serde_json::json!({ "state": state });
        self.database.transport().json(Call::post(path, options).json(&body)?).await
    }

    pub async fn purge_dead(&self, older_than: Duration, limit: Option<u32>, options: Option<&RequestOptions>) -> SdkResult<PurgeResult> {
        let path = self.path("purge")?;
        let seconds = ceil_millis(older_than).div_ceil(1_000);
        if !(1..=366 * 86_400).contains(&seconds) {
            return Err(SdkError::validation_error("older_than must be between 1 second and 366 days."));
        }
        if limit.is_some_and(|limit| !(1..=100_000).contains(&limit)) {
            return Err(SdkError::validation_error("limit must be between 1 and 100000."));
        }
        let body = serde_json::json!({ "state": "dead", "olderThanSeconds": seconds, "limit": limit });
        self.database.transport().json(Call::post(path, options).json(&body)?).await
    }

    #[allow(clippy::too_many_arguments)]
    async fn lease(
        &self,
        action: &str,
        id: &str,
        lease: &str,
        delay_ms: Option<u64>,
        visibility_seconds: Option<u64>,
        error: Option<&str>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<LeaseResult> {
        let path = self.path(action)?;
        if id.is_empty() || lease.is_empty() {
            return Err(SdkError::validation_error("Message id and lease are required."));
        }
        let encoded = encode_lease(id, lease, delay_ms, visibility_seconds, error);
        self.database.transport().json(Call::post(path, options).json_bytes(encoded)).await
    }
}
