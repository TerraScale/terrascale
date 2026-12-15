use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use serde_json::value::RawValue;
use serde_json::Value;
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
pub const MAX_QUEUE_ATTEMPTS: u32 = 100;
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
    pub oldest_at: Option<String>,
    pub max_attempts: u32,
    pub visibility_seconds: u32,
    pub enqueued: u64,
    pub acknowledged: u64,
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
pub struct DeadMessage<T = Value> {
    pub id: String,
    pub body: T,
    #[serde(default)]
    pub group: Option<String>,
    #[serde(default)]
    pub attempt: u32,
    #[serde(default)]
    pub enqueued_at: String,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct LeaseResult {
    pub id: String,
    pub expires_at: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ReplayResult {
    pub id: String,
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

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ConfigWire {
    #[serde(skip_serializing_if = "Option::is_none")]
    max_attempts: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    visibility_seconds: Option<u64>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ReceiveWire {
    #[serde(skip_serializing_if = "Option::is_none")]
    limit: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    wait_ms: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    visibility_seconds: Option<u64>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct LeaseWire<'a> {
    id: &'a str,
    lease: &'a str,
    #[serde(skip_serializing_if = "Option::is_none")]
    delay_ms: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    visibility_seconds: Option<u64>,
}

#[derive(Deserialize)]
struct QueueList {
    #[serde(default)]
    queues: Vec<QueueStats>,
}

#[derive(Deserialize)]
#[serde(bound = "T: DeserializeOwned")]
struct MessageList<T> {
    #[serde(default = "Vec::new")]
    messages: Vec<T>,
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

pub(crate) fn encode_message<B: Serialize + ?Sized>(body: &B, options: &SendOptions) -> SdkResult<SendWire> {
    let raw = serde_json::value::to_raw_value(body)
        .map_err(|e| SdkError::invalid_document(format!("Queue message body could not be encoded as JSON: {e}")))?;
    if raw.get().len() > MAX_QUEUE_BODY_BYTES {
        return Err(SdkError::validation_error("Queue message bodies must be at most 256 KiB."));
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
            let millis = i64::try_from(millis).ok().filter(|&ms| ms <= 253_402_300_799_999)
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

#[derive(Debug, Clone)]
pub struct Queue {
    database: Database,
    name: String,
    error: Option<SdkError>,
}

impl Database {
    pub fn queue(&self, name: &str) -> Queue {
        Queue { database: self.clone(), name: name.to_owned(), error: check_resource_name("Queue", name).err() }
    }

    pub async fn list_queues(&self, options: Option<&RequestOptions>) -> SdkResult<Vec<QueueStats>> {
        let list: QueueList = self.transport().json(Call::get(self.path(&["queues"])?, options)).await?;
        Ok(list.queues)
    }
}

impl Queue {
    pub fn name(&self) -> &str {
        &self.name
    }

    pub fn database(&self) -> &Database {
        &self.database
    }

    fn path(&self, action: &str) -> SdkResult<String> {
        if let Some(error) = &self.error {
            return Err(error.clone());
        }
        self.database.path(&["queues", &self.name, action])
    }

    pub async fn configure(&self, config: &QueueConfig, options: Option<&RequestOptions>) -> SdkResult<QueueStats> {
        let path = self.path("configure")?;
        if let Some(attempts) = config.max_attempts {
            if !(1..=MAX_QUEUE_ATTEMPTS).contains(&attempts) {
                return Err(SdkError::validation_error(format!("maxAttempts must be between 1 and {MAX_QUEUE_ATTEMPTS}.")));
            }
        }
        let visibility_seconds = config.visibility.map(visibility_seconds).transpose()?;
        let body = ConfigWire { max_attempts: config.max_attempts, visibility_seconds };
        self.database.transport().json(Call::post(path, options).json(&body)?).await
    }

    pub async fn send<B: Serialize + ?Sized>(&self, body: &B, send: Option<&SendOptions>, options: Option<&RequestOptions>) -> SdkResult<SentMessage> {
        let path = self.path("send")?;
        let wire = encode_message(body, send.unwrap_or(&SendOptions::default()))?;
        self.database.transport().json(Call::post(path, options).json(&wire)?).await
    }

    pub async fn send_batch<B: Serialize>(&self, messages: &[QueueMessage<B>], options: Option<&RequestOptions>) -> SdkResult<Vec<SentMessage>> {
        let path = self.path("batch")?;
        if messages.is_empty() || messages.len() > MAX_QUEUE_BATCH_MESSAGES {
            return Err(SdkError::validation_error(format!(
                "A queue batch must contain 1 to {MAX_QUEUE_BATCH_MESSAGES} messages."
            )));
        }
        let wires = messages.iter().map(|m| encode_message(&m.body, &m.options)).collect::<SdkResult<Vec<_>>>()?;
        let body = serde_json::json!({ "messages": wires });
        let list: MessageList<SentMessage> = self.database.transport().json(Call::post(path, options).json(&body)?).await?;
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
        let body = ReceiveWire {
            limit: receive.limit,
            wait_ms: (!wait.is_zero()).then(|| ceil_millis(wait)),
            visibility_seconds: receive.visibility.map(visibility_seconds).transpose()?,
        };
        let list: MessageList<QueueDelivery<T>> =
            self.database.transport().json(Call::post(path, options).json(&body)?.grace(wait)).await?;
        Ok(list.messages)
    }

    pub async fn ack(&self, id: &str, lease: &str, options: Option<&RequestOptions>) -> SdkResult<LeaseResult> {
        self.lease("ack", LeaseWire { id, lease, delay_ms: None, visibility_seconds: None }, options).await
    }

    pub async fn retry(&self, id: &str, lease: &str, delay: Option<Duration>, options: Option<&RequestOptions>) -> SdkResult<LeaseResult> {
        let delay_ms = delay.filter(|d| !d.is_zero()).map(ceil_millis);
        self.lease("retry", LeaseWire { id, lease, delay_ms, visibility_seconds: None }, options).await
    }

    pub async fn extend(&self, id: &str, lease: &str, visibility: Option<Duration>, options: Option<&RequestOptions>) -> SdkResult<LeaseResult> {
        let visibility_seconds = visibility.map(visibility_seconds).transpose()?;
        self.lease("extend", LeaseWire { id, lease, delay_ms: None, visibility_seconds }, options).await
    }

    pub async fn dead<T: DeserializeOwned>(&self, options: Option<&RequestOptions>) -> SdkResult<Vec<DeadMessage<T>>> {
        let list: MessageList<DeadMessage<T>> = self.database.transport().json(Call::get(self.path("dead")?, options)).await?;
        Ok(list.messages)
    }

    pub async fn replay(&self, id: &str, options: Option<&RequestOptions>) -> SdkResult<ReplayResult> {
        let path = self.path("replay")?;
        if id.is_empty() {
            return Err(SdkError::validation_error("Message id is required."));
        }
        let body = serde_json::json!({ "id": id });
        self.database.transport().json(Call::post(path, options).json(&body)?).await
    }

    async fn lease(&self, action: &str, wire: LeaseWire<'_>, options: Option<&RequestOptions>) -> SdkResult<LeaseResult> {
        let path = self.path(action)?;
        if wire.id.is_empty() || wire.lease.is_empty() {
            return Err(SdkError::validation_error("Message id and lease are required."));
        }
        self.database.transport().json(Call::post(path, options).json(&wire)?).await
    }
}
