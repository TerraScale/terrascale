use futures_core::Stream;
use futures_util::StreamExt;
use reqwest::header::{HeaderMap, HeaderName, HeaderValue};
use serde::de::DeserializeOwned;
use serde::Deserialize;
use serde_json::value::RawValue;
use std::collections::VecDeque;
use std::marker::PhantomData;
use std::sync::Arc;
use std::time::Duration;

use crate::enums::RealtimeDocumentEvent;
use crate::error::{ErrorKind, SdkError, SdkResult, EVENT_TOO_LARGE};
use crate::handler::ResponseBody;
use crate::redact::headers_debug;
use crate::transport::{Call, RequestOptions, Transport, EVENT_STREAM_MEDIA_TYPE};
use crate::sse::{ServerSentEvent, SseParser};
use crate::text::Loose;

pub const DEFAULT_IDLE_TIMEOUT: Duration = Duration::from_secs(60);
pub const DEFAULT_MAX_EVENT_BYTES: usize = 8 * 1024 * 1024;
pub const MIN_MAX_EVENT_BYTES: usize = 65_536;
pub const MAX_BACKOFF: Duration = Duration::from_secs(30);
pub const LAST_EVENT_ID_HEADER: &str = "last-event-id";

#[derive(Clone)]
pub struct SubscribeOptions {
    pub last_event_id: Option<String>,
    pub after_seq: Option<u64>,
    pub events: Vec<RealtimeDocumentEvent>,
    pub document_id: Option<String>,
    pub reconnect: bool,
    pub reconnect_delay: Duration,
    pub max_reconnect_attempts: u32,
    pub idle_timeout: Option<Duration>,
    pub max_event_bytes: usize,
    pub on_overflow: OverflowPolicy,
    pub headers: HeaderMap,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum OverflowPolicy {
    #[default]
    Resync,
    Stop,
}

#[allow(clippy::large_enum_variant)]
#[non_exhaustive]
#[derive(Debug, Clone, PartialEq)]
pub enum SubscriptionEvent<T> {
    Change(ChangeEvent<T>),
    Resync { reason: String },
    Overflow { reason: String },
}

headers_debug!(SubscribeOptions {
    last_event_id, after_seq, events, document_id, reconnect, reconnect_delay, max_reconnect_attempts, idle_timeout, max_event_bytes, on_overflow
} headers { headers });

impl Default for SubscribeOptions {
    fn default() -> Self {
        Self {
            last_event_id: None,
            after_seq: None,
            events: Vec::new(),
            document_id: None,
            reconnect: true,
            reconnect_delay: Duration::from_secs(1),
            max_reconnect_attempts: u32::MAX,
            idle_timeout: Some(DEFAULT_IDLE_TIMEOUT),
            max_event_bytes: DEFAULT_MAX_EVENT_BYTES,
            on_overflow: OverflowPolicy::Resync,
            headers: HeaderMap::new(),
        }
    }
}

#[non_exhaustive]
#[derive(Debug, Clone, PartialEq)]
pub struct ChangeEvent<T> {
    pub event_id: String,
    pub seq: u64,
    pub hlc: String,
    pub op_id: String,
    pub origin_node: String,
    pub event_type: String,
    pub database: String,
    pub collection: String,
    pub document_id: String,
    pub document: Option<T>,
    pub document_error: Option<String>,
    pub document_omitted: Option<String>,
    pub timestamp: String,
}

#[non_exhaustive]
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ParsedEventId {
    pub node_id: Option<String>,
    pub restore_epoch: Option<u64>,
    pub seq: String,
    pub hlc: Option<String>,
}

fn all_digits(text: &str) -> bool {
    !text.is_empty() && text.bytes().all(|b| b.is_ascii_digit())
}

struct EventIdParts<'a> {
    node: Option<&'a str>,
    epoch: Option<&'a str>,
    seq: &'a str,
    hlc: Option<&'a str>,
}

fn event_id_parts(event_id: &str) -> Option<EventIdParts<'_>> {
    let trimmed = event_id.trim();
    let Some(c3) = trimmed.rfind(':') else {
        return all_digits(trimmed).then_some(EventIdParts { node: None, epoch: None, seq: trimmed, hlc: None });
    };
    let last = trimmed.get(c3 + 1..)?;
    if !all_digits(last) {
        return None;
    }
    let prefix1 = trimmed.get(..c3)?;
    let Some(c2) = prefix1.rfind(':') else {
        return all_digits(prefix1).then_some(EventIdParts { node: None, epoch: None, seq: prefix1, hlc: Some(last) });
    };
    let seq = prefix1.get(c2 + 1..)?;
    if !all_digits(seq) {
        return None;
    }
    let prefix2 = prefix1.get(..c2)?;
    let c1 = prefix2.rfind(':')?;
    let epoch = prefix2.get(c1 + 1..)?;
    let node = prefix2.get(..c1)?;
    if node.is_empty() || !all_digits(epoch) {
        return None;
    }
    Some(EventIdParts { node: Some(node), epoch: Some(epoch), seq, hlc: Some(last) })
}

pub fn parse_event_id(event_id: &str) -> Option<ParsedEventId> {
    let parts = event_id_parts(event_id)?;
    Some(ParsedEventId {
        node_id: parts.node.map(str::to_owned),
        restore_epoch: parts.epoch.and_then(|e| e.parse().ok()),
        seq: parts.seq.to_owned(),
        hlc: parts.hlc.map(str::to_owned),
    })
}

#[derive(Default)]
struct OptSeq(Option<u64>);

impl<'de> Deserialize<'de> for OptSeq {
    fn deserialize<D: serde::Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct V;
        impl<'de> serde::de::Visitor<'de> for V {
            type Value = OptSeq;
            fn expecting(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
                f.write_str("an optional integer sequence")
            }
            fn visit_u64<E: serde::de::Error>(self, v: u64) -> Result<Self::Value, E> {
                Ok(OptSeq(Some(v)))
            }
            fn visit_i64<E: serde::de::Error>(self, v: i64) -> Result<Self::Value, E> {
                Ok(OptSeq(u64::try_from(v).ok()))
            }
            fn visit_f64<E: serde::de::Error>(self, _: f64) -> Result<Self::Value, E> {
                Ok(OptSeq(None))
            }
            fn visit_bool<E: serde::de::Error>(self, _: bool) -> Result<Self::Value, E> {
                Ok(OptSeq(None))
            }
            fn visit_str<E: serde::de::Error>(self, _: &str) -> Result<Self::Value, E> {
                Ok(OptSeq(None))
            }
            fn visit_unit<E: serde::de::Error>(self) -> Result<Self::Value, E> {
                Ok(OptSeq(None))
            }
            fn visit_none<E: serde::de::Error>(self) -> Result<Self::Value, E> {
                Ok(OptSeq(None))
            }
            fn visit_some<D: serde::Deserializer<'de>>(self, d: D) -> Result<Self::Value, D::Error> {
                d.deserialize_any(self)
            }
            fn visit_seq<A: serde::de::SeqAccess<'de>>(self, mut seq: A) -> Result<Self::Value, A::Error> {
                while seq.next_element::<serde::de::IgnoredAny>()?.is_some() {}
                Ok(OptSeq(None))
            }
            fn visit_map<A: serde::de::MapAccess<'de>>(self, mut map: A) -> Result<Self::Value, A::Error> {
                while map.next_entry::<serde::de::IgnoredAny, serde::de::IgnoredAny>()?.is_some() {}
                Ok(OptSeq(None))
            }
        }
        deserializer.deserialize_any(V)
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RawChange<'a, D> {
    #[serde(borrow, default)]
    event_type: Loose<'a>,
    #[serde(default)]
    seq: OptSeq,
    #[serde(borrow, default)]
    hlc: Option<&'a RawValue>,
    #[serde(borrow, default)]
    op_id: Loose<'a>,
    #[serde(borrow, default)]
    origin_node: Loose<'a>,
    #[serde(borrow, default)]
    database: Loose<'a>,
    #[serde(borrow, default)]
    collection: Loose<'a>,
    #[serde(borrow, default)]
    document_id: Loose<'a>,
    #[serde(default = "absent")]
    document: Option<D>,
    #[serde(borrow, default)]
    timestamp: Loose<'a>,
    #[serde(borrow, default)]
    document_omitted: Loose<'a>,
}

pub(crate) fn check_event_limit(max_event_bytes: usize) -> Result<(), SdkError> {
    if max_event_bytes < MIN_MAX_EVENT_BYTES {
        return Err(SdkError::validation_error(format!(
            "max_event_bytes must be at least {MIN_MAX_EVENT_BYTES}; got {max_event_bytes}. The server rejects a smaller maxEventBytes."
        )));
    }
    Ok(())
}

pub(crate) fn raw_text(raw: Option<&RawValue>) -> String {
    match raw {
        Some(value) if value.get().starts_with('"') => serde_json::from_str::<Loose<'_>>(value.get()).map(Loose::into_string).unwrap_or_default(),
        _ => String::new(),
    }
}

fn exact_hlc(raw: Option<&RawValue>) -> String {
    match raw {
        None => String::from("0"),
        Some(value) => {
            let text = value.get().trim();
            if text == "null" {
                return String::from("0");
            }
            if text.starts_with('"') {
                return serde_json::from_str::<Loose<'_>>(text).map(Loose::into_string).unwrap_or_else(|_| String::from("0"));
            }
            text.to_owned()
        }
    }
}

fn absent<D>() -> Option<D> {
    None
}

pub fn to_change_event<T: DeserializeOwned>(sse: &ServerSentEvent, fallback_id: Option<&str>) -> Option<ChangeEvent<T>> {
    decode_change(&sse.data, || (sse.event.clone(), sse.id.clone()), fallback_id)
}

fn decode_change<T: DeserializeOwned, F: FnOnce() -> (String, Option<String>)>(data: &str, names: F, fallback_id: Option<&str>) -> Option<ChangeEvent<T>> {
    if data.trim().is_empty() {
        return None;
    }
    if let Ok(mut raw) = serde_json::from_str::<RawChange<'_, T>>(data) {
        let document = raw.document.take();
        return Some(change_event(names(), fallback_id, raw, document, None));
    }
    let mut raw: RawChange<'_, &RawValue> = serde_json::from_str(data).ok()?;
    let (document, document_error) = match raw.document.take() {
        None => (None, None),
        Some(value) if value.get() == "null" => (None, None),
        Some(value) => match serde_json::from_str::<T>(value.get()) {
            Ok(doc) => (Some(doc), None),
            Err(e) => (None, Some(e.to_string())),
        },
    };
    Some(change_event(names(), fallback_id, raw, document, document_error))
}

fn parse_u64_ascii(s: &str) -> Option<u64> {
    if s.is_empty() {
        return None;
    }
    let mut acc = 0u64;
    for b in s.bytes() {
        if !b.is_ascii_digit() {
            return None;
        }
        acc = acc.checked_mul(10)?.checked_add(u64::from(b - b'0'))?;
    }
    Some(acc)
}

fn change_event<T, D>(names: (String, Option<String>), fallback_id: Option<&str>, raw: RawChange<'_, D>, document: Option<T>, document_error: Option<String>) -> ChangeEvent<T> {
    let (event, id) = names;
    let event_type = if !event.is_empty() && event != "message" { event } else { raw.event_type.into_string() };
    let event_id = match id {
        Some(id) => id,
        None => fallback_id.unwrap_or_default().to_owned(),
    };
    let parts = event_id_parts(&event_id);
    let seq = raw
        .seq
        .0
        .or_else(|| parts.as_ref().and_then(|p| parse_u64_ascii(p.seq)))
        .unwrap_or(0);
    let hlc = match parts.as_ref().and_then(|p| p.hlc) {
        Some(hlc) => hlc.to_owned(),
        None => exact_hlc(raw.hlc),
    };
    ChangeEvent {
        event_id,
        seq,
        hlc,
        op_id: raw.op_id.into_string(),
        origin_node: raw.origin_node.into_string(),
        event_type: if event_type.is_empty() { String::from("message") } else { event_type },
        database: raw.database.into_string(),
        collection: raw.collection.into_string(),
        document_id: raw.document_id.into_string(),
        document,
        document_error,
        document_omitted: Some(raw.document_omitted.into_string()).filter(|reason| !reason.is_empty()),
        timestamp: raw.timestamp.into_string(),
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct Termination {
    pub event: String,
    pub reason: String,
    pub last_event_id: Option<String>,
}

#[derive(Deserialize, Default)]
#[serde(rename_all = "camelCase")]
struct RawTermination<'a> {
    #[serde(borrow, default)]
    reason: Option<&'a RawValue>,
    #[serde(borrow, default)]
    last_event_id: Option<&'a RawValue>,
}

pub(crate) fn termination_ref(event: &str, data: &str) -> Option<Termination> {
    if !matches!(event, "shutdown" | "revoked" | "closed") {
        return None;
    }
    let raw: RawTermination<'_> = serde_json::from_str(data).unwrap_or_default();
    let reason = Some(raw_text(raw.reason)).filter(|r| !r.is_empty()).unwrap_or_else(|| event.to_owned());
    let last_event_id = Some(raw_text(raw.last_event_id)).filter(|r| !r.is_empty());
    Some(Termination { event: event.to_owned(), reason, last_event_id })
}

#[cfg(test)]
pub(crate) fn termination(sse: &ServerSentEvent) -> Option<Termination> {
    termination_ref(&sse.event, &sse.data)
}

pub(crate) fn overflow_reason_ref(event: &str, data: &str) -> Option<String> {
    if event != "overflow" {
        return None;
    }
    let raw: RawTermination<'_> = serde_json::from_str(data).unwrap_or_default();
    Some(Some(raw_text(raw.reason)).filter(|r| !r.is_empty()).unwrap_or_else(|| event.to_owned()))
}

#[cfg(test)]
pub(crate) fn overflow_reason(sse: &ServerSentEvent) -> Option<String> {
    overflow_reason_ref(&sse.event, &sse.data)
}

pub(crate) fn termination_error(term: &Termination, what: &str) -> SdkError {
    let error = match term.event.as_str() {
        "shutdown" => SdkError::new(
            ErrorKind::Network,
            "server_shutting_down",
            format!("The server is shutting down ({}).", term.reason),
            None,
        ),
        "revoked" => SdkError::new(
            ErrorKind::Http,
            term.reason.clone(),
            format!("The {what} was revoked ({}).", term.reason),
            Some(401),
        ),
        _ => SdkError::new(
            ErrorKind::Http,
            term.reason.clone(),
            format!("The {what} was closed ({}).", term.reason),
            Some(404),
        ),
    };
    error.classify(true)
}

pub(crate) fn backoff(error: Option<&SdkError>, attempts: u32, base: Duration, max: Duration) -> Duration {
    if let Some(seconds) = error.and_then(|e| e.retry_after_seconds).filter(|s| *s > 0) {
        return Duration::from_secs(seconds).min(max);
    }
    let factor = 1u32 << attempts.min(16);
    base.saturating_mul(factor).min(max)
}

pub(crate) fn full_jitter(cap: Duration) -> Duration {
    let millis = u64::try_from(cap.as_millis()).unwrap_or(u64::MAX);
    Duration::from_millis(crate::ulid::random_u64() % millis.saturating_add(1))
}

pub(crate) fn reconnect_wait(error: Option<&SdkError>, attempts: u32, base: Duration, max: Duration) -> Duration {
    let cap = backoff(error, attempts, base, max);
    if error.is_some_and(|e| e.retry_after_seconds.is_some_and(|s| s > 0)) {
        cap
    } else {
        full_jitter(cap)
    }
}

pub(crate) fn stream_fatal(error: &SdkError) -> bool {
    match error.kind {
        ErrorKind::Invalid => true,
        ErrorKind::Http => matches!(error.status, Some(400 | 401 | 403 | 404 | 409 | 422)),
        ErrorKind::Network | ErrorKind::Timeout | ErrorKind::Aborted | ErrorKind::Parse => false,
    }
}

fn remember(slot: &mut Option<String>, id: &str) {
    match slot {
        Some(current) if current == id => {}
        Some(current) => {
            current.clear();
            current.push_str(id);
        }
        None => *slot = Some(id.to_owned()),
    }
}

#[allow(clippy::large_enum_variant)]
enum QueuedEvent<T> {
    Change(ChangeEvent<T>, Option<u64>),
    RememberId(String, Option<u64>),
    Termination(Termination, Option<u64>),
    Overflow(String, Option<u64>),
}

pub struct ChangeSubscription<T> {
    transport: Transport,
    path: String,
    options: SubscribeOptions,
    resumable: bool,
    last_event_id: Option<String>,
    error: Option<SdkError>,
    closed: bool,
    body: Option<ResponseBody>,
    parser: SseParser,
    queue: VecDeque<QueuedEvent<T>>,
    pending_end: Option<SdkError>,
    attempts: u32,
    delay: Duration,
    credential: Option<Arc<str>>,
    reauthed: bool,
    resync: Option<String>,
    overflowed: bool,
    oversized: bool,
    applied: bool,
    _marker: PhantomData<fn() -> T>,
}

#[allow(clippy::large_enum_variant)]
enum Step<T> {
    Deliver(SubscriptionEvent<T>),
    Reopen,
    Stop,
}

impl<T: DeserializeOwned> ChangeSubscription<T> {
    pub(crate) fn new(transport: Transport, path: String, options: SubscribeOptions, resumable: bool) -> SdkResult<Self> {
        check_event_limit(options.max_event_bytes)?;
        let delay = options.reconnect_delay;
        let parser = SseParser::with_limit(options.max_event_bytes);
        Ok(Self {
            transport,
            path,
            last_event_id: options.last_event_id.clone(),
            options,
            resumable,
            error: None,
            closed: false,
            body: None,
            parser,
            queue: VecDeque::new(),
            pending_end: None,
            attempts: 0,
            delay,
            credential: None,
            reauthed: false,
            resync: None,
            overflowed: false,
            oversized: false,
            applied: false,
            _marker: PhantomData,
        })
    }

    pub fn last_event_id(&self) -> Option<&str> {
        self.last_event_id.as_deref()
    }

    pub fn error(&self) -> Option<&SdkError> {
        self.error.as_ref()
    }

    pub fn is_closed(&self) -> bool {
        self.closed
    }

    pub fn close(&mut self) {
        self.closed = true;
        self.body = None;
        self.queue.clear();
        self.pending_end = None;
        self.resync = None;
    }

    pub fn into_stream(self) -> impl Stream<Item = SubscriptionEvent<T>> {
        futures_util::stream::unfold(self, |mut sub| async move { sub.next().await.map(|event| (event, sub)) })
    }

    async fn wait_reconnect(&mut self, error: Option<&SdkError>) -> bool {
        if !self.options.reconnect || self.attempts >= self.options.max_reconnect_attempts {
            self.close();
            return false;
        }
        let wait = reconnect_wait(error, self.attempts, self.delay, MAX_BACKOFF);
        self.attempts = self.attempts.saturating_add(1);
        tokio::time::sleep(wait).await;
        true
    }

    fn request_options(&self) -> RequestOptions {
        let mut headers = self.options.headers.clone();
        if self.resumable {
            if let Some(id) = self.last_event_id.as_deref().filter(|id| !id.is_empty()) {
                if let Ok(value) = HeaderValue::from_str(id) {
                    headers.insert(HeaderName::from_static(LAST_EVENT_ID_HEADER), value);
                }
            }
        }
        RequestOptions { headers, max_attempts: Some(1), ..RequestOptions::default() }
    }

    async fn open(&mut self) -> Result<(), SdkError> {
        let resume = self.resumable && self.last_event_id.as_deref().is_some_and(|id| !id.is_empty());
        let after_seq = if self.resumable && !resume { self.options.after_seq.map(|s| s.to_string()) } else { None };
        let events: Vec<&str> = self.options.events.iter().map(|e| e.as_str()).collect();
        let options = self.request_options();
        let call = Call::get(self.path.clone(), Some(&options))
            .query("afterSeq", after_seq)
            .query("events", if events.is_empty() { None } else { Some(events.join(",")) })
            .query("documentId", self.options.document_id.clone().filter(|d| !d.is_empty()))
            .query("maxEventBytes", Some(self.options.max_event_bytes.to_string()))
            .accept(EVENT_STREAM_MEDIA_TYPE);
        let response = self.transport.stream(call).await?;
        self.credential = self.transport.credential();
        self.body = Some(response.into_body());
        self.parser = SseParser::with_limit(self.options.max_event_bytes);
        self.applied = false;
        if !self.oversized {
            self.error = None;
        }
        Ok(())
    }

    fn connection_ended(&mut self, too_large: bool) {
        if too_large {
            self.oversized = true;
        } else if self.applied {
            self.oversized = false;
            self.attempts = 0;
        }
        self.applied = false;
    }

    async fn terminated(&mut self, term: Termination) -> Step<T> {
        self.connection_ended(false);
        if let Some(id) = term.last_event_id.clone() {
            self.last_event_id = Some(id);
        }
        self.queue.clear();
        self.body = None;
        let error = termination_error(&term, "event stream");
        let fatal = term.event != "shutdown" && stream_fatal(&error);
        let renewed = fatal && error.status == Some(401) && !self.reauthed && self.transport.renew_token(self.credential.as_deref()).await;
        self.error = Some(error);
        if renewed {
            self.reauthed = true;
            return Step::Reopen;
        }
        if fatal {
            self.close();
            return Step::Stop;
        }
        if self.wait_reconnect(None).await {
            Step::Reopen
        } else {
            Step::Stop
        }
    }

    async fn overflow(&mut self, reason: String) -> Step<T> {
        self.connection_ended(false);
        self.queue.clear();
        self.body = None;
        if self.options.on_overflow == OverflowPolicy::Stop || !self.options.reconnect {
            self.close();
            return Step::Deliver(SubscriptionEvent::Overflow { reason });
        }
        self.last_event_id = None;
        self.options.after_seq = None;
        self.resync = Some(reason);
        let repeated = std::mem::replace(&mut self.overflowed, true);
        if repeated && !self.wait_reconnect(None).await {
            return Step::Stop;
        }
        Step::Reopen
    }

    pub async fn next(&mut self) -> Option<SubscriptionEvent<T>> {
        loop {
            while let Some(item) = self.queue.pop_front() {
                let step = match item {
                    QueuedEvent::Termination(term, retry) => {
                        if let Some(retry) = retry {
                            self.delay = Duration::from_millis(retry);
                        }
                        self.terminated(term).await
                    }
                    QueuedEvent::Overflow(reason, retry) => {
                        if let Some(retry) = retry {
                            self.delay = Duration::from_millis(retry);
                        }
                        self.overflow(reason).await
                    }
                    QueuedEvent::RememberId(id, retry) => {
                        if let Some(retry) = retry {
                            self.delay = Duration::from_millis(retry);
                        }
                        if !id.is_empty() {
                            remember(&mut self.last_event_id, &id);
                        }
                        continue;
                    }
                    QueuedEvent::Change(change, retry) => {
                        if let Some(retry) = retry {
                            self.delay = Duration::from_millis(retry);
                        }
                        if !change.event_id.is_empty() {
                            remember(&mut self.last_event_id, &change.event_id);
                        }
                        self.reauthed = false;
                        self.overflowed = false;
                        self.applied = true;
                        if self.oversized {
                            self.error = None;
                        }
                        Step::Deliver(SubscriptionEvent::Change(change))
                    }
                };
                match step {
                    Step::Deliver(event) => return Some(event),
                    Step::Reopen => break,
                    Step::Stop => return None,
                }
            }
            if self.closed {
                return None;
            }
            if let Some(error) = self.pending_end.take() {
                self.connection_ended(error.code == EVENT_TOO_LARGE);
                self.error = Some(error);
                if !self.wait_reconnect(None).await {
                    return None;
                }
                continue;
            }
            if self.body.is_none() {
                match self.open().await {
                    Ok(()) => {
                        if let Some(reason) = self.resync.take() {
                            return Some(SubscriptionEvent::Resync { reason });
                        }
                    }
                    Err(error) => {
                        let fatal = stream_fatal(&error);
                        self.error = Some(error.clone());
                        if fatal {
                            self.close();
                            return None;
                        }
                        if !self.wait_reconnect(Some(&error)).await {
                            return None;
                        }
                    }
                }
                continue;
            }
            self.read_chunk().await;
        }
    }

    async fn read_chunk(&mut self) {
        let Some(body) = self.body.as_mut() else {
            return;
        };
        let next = match self.options.idle_timeout.filter(|d| !d.is_zero()) {
            None => body.next().await,
            Some(limit) => match tokio::time::timeout(limit, body.next()).await {
                Ok(item) => item,
                Err(_) => {
                    self.body = None;
                    let ms = u64::try_from(limit.as_millis()).unwrap_or(u64::MAX);
                    self.pending_end = Some(SdkError::idle_timeout(ms, "event stream").classify(true));
                    return;
                }
            },
        };
        let queue = &mut self.queue;
        let fallback_id = self.last_event_id.as_deref();
        let push_event = |sse: crate::sse::EventRef<'_>| {
            if let Some(term) = termination_ref(sse.event, sse.data) {
                queue.push_back(QueuedEvent::Termination(term, sse.retry));
            } else if let Some(reason) = overflow_reason_ref(sse.event, sse.data) {
                queue.push_back(QueuedEvent::Overflow(reason, sse.retry));
            } else if let Some(change) = decode_change::<T, _>(sse.data, || (sse.event.to_owned(), sse.id.map(str::to_owned)), fallback_id) {
                queue.push_back(QueuedEvent::Change(change, sse.retry));
            } else if let Some(id) = sse.id.filter(|id| !id.is_empty()) {
                queue.push_back(QueuedEvent::RememberId(id.to_owned(), sse.retry));
            } else if sse.retry.is_some() {
                queue.push_back(QueuedEvent::RememberId(String::new(), sse.retry));
            }
        };
        match next {
            Some(Ok(chunk)) => {
                self.parser.push_each(&chunk, push_event);
                if self.parser.overflowed() {
                    self.body = None;
                    self.pending_end = Some(SdkError::event_too_large(self.parser.limit()));
                } else if !chunk.is_empty() && !self.oversized {
                    self.attempts = 0;
                }
            }
            Some(Err(error)) => {
                self.body = None;
                self.pending_end = Some(error);
            }
            None => {
                self.parser.flush_each(push_event);
                self.body = None;
                self.pending_end = Some(SdkError::stream_ended("event stream").classify(true));
            }
        }
    }
}
