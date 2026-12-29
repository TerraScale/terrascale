use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use serde_json::value::RawValue;
use serde_json::Value;
use std::io::Write;
use std::sync::Arc;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use crate::database::Database;
use crate::error::{SdkError, SdkResult};
use crate::transport::{Call, RequestOptions};

pub const LEASE_LOST: &str = "lease_lost";
pub const MAX_QUEUE_BATCH_MESSAGES: usize = 250;
pub const MAX_QUEUE_RECEIVE_LIMIT: u32 = 100;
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
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct QueueListOptions {
    pub limit: Option<u32>,
    pub cursor: Option<String>,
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
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct SendOptions {
    pub delay: Option<Duration>,
    pub deliver_at: Option<SystemTime>,
    pub deduplication_id: Option<String>,
    pub group: Option<String>,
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

fn ceil_millis(duration: Duration) -> u64 {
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
}

pub(crate) fn encode_message<B: Serialize + ?Sized>(body: &B, options: &SendOptions) -> SdkResult<SendWire> {
    let raw = serde_json::value::to_raw_value(body)
        .map_err(|e| SdkError::invalid_document(format!("Queue message body could not be encoded as JSON: {e}")))?;
    if raw.get().len() > MAX_QUEUE_BODY_BYTES {
        return Err(SdkError::validation_error("Queue message bodies must be at most 256 KiB."));
    }
    if let Some(d) = options.delay {
        if d > MAX_QUEUE_DELAY {
            return Err(SdkError::validation_error("Queue message delay must be between 0 and 7 days."));
        }
    }
    let delay = options.delay.filter(|delay| !delay.is_zero());
    if delay.is_some() && options.deliver_at.is_some() {
        return Err(SdkError::validation_error("Set either a delay or deliverAt, not both."));
    }
    let deliver_at = match options.deliver_at {
        None => None,
        Some(at) => {
            let millis = at
                .duration_since(UNIX_EPOCH)
                .map_err(|_| SdkError::validation_error("deliverAt must not be before 1970."))?
                .as_millis();
            let millis = i64::try_from(millis)
                .ok()
                .filter(|&ms| ms <= 253_402_300_799_999)
                .ok_or_else(|| SdkError::validation_error("deliverAt must be before year 10000."))?;
            Some(format_iso_millis(millis))
        }
    };
    Ok(SendWire {
        body: raw,
        delay_ms: delay.map(ceil_millis),
        deliver_at,
        deduplication_id: options.deduplication_id.clone().filter(|v| !v.is_empty()),
        group: options.group.clone().filter(|v| !v.is_empty()),
    })
}

fn write_json_str(out: &mut Vec<u8>, value: &str) {
    if serde_json::to_writer(&mut *out, value).is_err() {
        out.extend_from_slice(b"\"\"");
    }
}

fn push_u64(out: &mut Vec<u8>, value: u64) {
    let _ = write!(out, "{value}");
}

fn write_message_into<B: Serialize + ?Sized>(out: &mut Vec<u8>, body: &B, options: &SendOptions) -> SdkResult<()> {
    if let Some(d) = options.delay {
        if d > MAX_QUEUE_DELAY {
            return Err(SdkError::validation_error("Queue message delay must be between 0 and 7 days."));
        }
    }
    let delay = options.delay.filter(|delay| !delay.is_zero());
    if delay.is_some() && options.deliver_at.is_some() {
        return Err(SdkError::validation_error("Set either a delay or deliverAt, not both."));
    }
    let deliver_at = match options.deliver_at {
        None => None,
        Some(at) => {
            let millis = at
                .duration_since(UNIX_EPOCH)
                .map_err(|_| SdkError::validation_error("deliverAt must not be before 1970."))?
                .as_millis();
            let millis = i64::try_from(millis)
                .ok()
                .filter(|&ms| ms <= 253_402_300_799_999)
                .ok_or_else(|| SdkError::validation_error("deliverAt must be before year 10000."))?;
            Some(format_iso_millis(millis))
        }
    };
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
    if let Some(dedup) = options.deduplication_id.as_deref().filter(|v| !v.is_empty()) {
        out.extend_from_slice(br#","deduplicationId":"#);
        write_json_str(out, dedup);
    }
    if let Some(group) = options.group.as_deref().filter(|v| !v.is_empty()) {
        out.extend_from_slice(br#","group":"#);
        write_json_str(out, group);
    }
    out.push(b'}');
    Ok(())
}

fn encode_receive(limit: Option<u32>, wait: Duration, visibility_seconds: Option<u64>) -> Vec<u8> {
    let mut out = Vec::with_capacity(64);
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
    }
    out.push(b'}');
    out
}

fn encode_lease(id: &str, lease: &str, delay_ms: Option<u64>, visibility_seconds: Option<u64>, error: Option<&str>) -> Vec<u8> {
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

#[derive(Debug, Clone)]
pub struct Queue {
    database: Database,
    name: String,
    paths: Option<Arc<QueuePaths>>,
    error: Option<SdkError>,
}

impl Database {
    pub fn queue(&self, name: &str) -> Queue {
        let error = check_resource_name("Queue", name).err();
        let paths = if error.is_none() { QueuePaths::build(self, name).map(Arc::new) } else { None };
        Queue { database: self.clone(), name: name.to_owned(), paths, error }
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

    pub async fn configure(&self, config: &QueueConfig, options: Option<&RequestOptions>) -> SdkResult<QueueStats> {
        let path = self.base_path()?;
        if let Some(attempts) = config.max_attempts {
            if !(1..=MAX_QUEUE_ATTEMPTS).contains(&attempts) {
                return Err(SdkError::validation_error(format!("maxAttempts must be between 1 and {MAX_QUEUE_ATTEMPTS}.")));
            }
        }
        let visibility_seconds = config.visibility.map(visibility_seconds).transpose()?;
        let body = ConfigWire { max_attempts: config.max_attempts, visibility_seconds };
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
        let path = self.path("send")?;
        let mut encoded = Vec::with_capacity(288);
        let default_opts = SendOptions::default();
        write_message_into(&mut encoded, body, send.unwrap_or(&default_opts))?;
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
        let vis = receive.visibility.map(visibility_seconds).transpose()?;
        let encoded = encode_receive(receive.limit, wait, vis);
        let list: MessageList<QueueDelivery<T>> =
            self.database.transport().json(Call::post(path, options).json_bytes(encoded).grace(wait)).await?;
        Ok(list.messages)
    }

    pub async fn ack(&self, id: &str, lease: &str, options: Option<&RequestOptions>) -> SdkResult<LeaseResult> {
        self.lease("ack", id, lease, None, None, None, options).await
    }

    pub async fn ack_batch(&self, messages: &[AckMessage], options: Option<&RequestOptions>) -> SdkResult<AckBatchResult> {
        let path = self.path("ack/batch")?;
        if messages.is_empty() || messages.len() > MAX_QUEUE_BATCH_MESSAGES {
            return Err(SdkError::validation_error(format!(
                "An ack batch must contain 1 to {MAX_QUEUE_BATCH_MESSAGES} messages."
            )));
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
