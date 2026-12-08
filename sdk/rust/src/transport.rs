use bytes::Bytes;
use futures_util::future::{select, Either};
use reqwest::header::{HeaderMap, HeaderName, HeaderValue, ACCEPT, AUTHORIZATION, CONTENT_TYPE};
use reqwest::Method;
use serde::de::DeserializeOwned;
use serde::Serialize;
use std::pin::pin;
use std::sync::{Arc, PoisonError, RwLock};
use std::time::Duration;
use tokio::time::Instant;

use crate::bookmark::{BookmarkTracker, AFFINITY_HEADER, BOOKMARK_HEADER};
use crate::error::{SdkError, SdkResult};
use crate::handler::{contained, Backend, HttpHandler, HttpRequest, HttpResponse, Reply};
use crate::http_error::{http_error, parse_json_body};
use crate::models::{Page, PageEnvelope};
use crate::pagination::PageOptions;
use crate::path::{append_query, trim_trailing_slashes};
use crate::progress::{guarded, millis, read_tracked, stalled, tracked_bytes, tracked_stream, Guard, Progress};
use crate::token::{TokenProvider, TokenSource};

pub const DEFAULT_TIMEOUT: Duration = Duration::from_secs(30);
pub const DEFAULT_MAX_ATTEMPTS: u32 = 3;
pub const CONNECT_TIMEOUT: Duration = Duration::from_secs(10);
pub const NO_PROGRESS_TIMEOUT: Duration = Duration::from_secs(60);
pub const MAX_RETRY_AFTER: Duration = Duration::from_secs(5);
const BACKOFF_BASE_MS: u64 = 100;
const BACKOFF_CAP_MS: u64 = 2_000;
pub const JSON_MEDIA_TYPE: &str = "application/json";
pub const EVENT_STREAM_MEDIA_TYPE: &str = "text/event-stream";
const ANY_MEDIA_TYPE: &str = "*/*";

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum TimeoutSetting {
    #[default]
    Default,
    Disabled,
    After(Duration),
}

#[derive(Clone, Default)]
pub struct RequestOptions {
    pub timeout: TimeoutSetting,
    pub headers: HeaderMap,
    pub max_attempts: Option<u32>,
}

impl std::fmt::Debug for RequestOptions {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("RequestOptions")
            .field("timeout", &self.timeout)
            .field("headers", &crate::redact::Headers(&self.headers))
            .field("max_attempts", &self.max_attempts)
            .finish()
    }
}

impl RequestOptions {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn timeout(mut self, timeout: Duration) -> Self {
        self.timeout = TimeoutSetting::After(timeout);
        self
    }

    pub fn no_timeout(mut self) -> Self {
        self.timeout = TimeoutSetting::Disabled;
        self
    }

    pub fn max_attempts(mut self, attempts: u32) -> Self {
        self.max_attempts = Some(attempts.max(1));
        self
    }

    pub fn header(mut self, name: &str, value: &str) -> SdkResult<Self> {
        let (name, value) = header_pair(name, value)?;
        self.headers.insert(name, value);
        Ok(self)
    }
}

pub(crate) fn header_pair(name: &str, value: &str) -> SdkResult<(HeaderName, HeaderValue)> {
    let name = HeaderName::from_bytes(name.as_bytes())
        .map_err(|e| SdkError::invalid_request(format!("Failed to prepare request: invalid header name {name:?}: {e}")))?;
    let value = HeaderValue::from_str(value)
        .map_err(|e| SdkError::invalid_request(format!("Failed to prepare request: invalid header value: {e}")))?;
    Ok((name, value))
}

pub(crate) enum Body {
    None,
    Json(Vec<u8>),
    Raw { data: reqwest::Body, content_type: String },
}

pub(crate) struct Call<'a> {
    pub method: Method,
    pub path: String,
    pub query: Vec<(&'static str, Option<String>)>,
    pub body: Body,
    pub accept: Option<&'static str>,
    pub allow_status: &'static [u16],
    pub headers: Vec<(HeaderName, HeaderValue)>,
    pub options: Option<&'a RequestOptions>,
    pub idempotent: bool,
    pub long_running: bool,
}

impl<'a> Call<'a> {
    pub fn new(method: Method, path: String, options: Option<&'a RequestOptions>) -> Self {
        let idempotent = method == Method::GET || method == Method::HEAD;
        Self {
            method,
            path,
            query: Vec::new(),
            body: Body::None,
            accept: None,
            allow_status: &[],
            headers: Vec::new(),
            options,
            idempotent,
            long_running: false,
        }
    }

    pub fn get(path: String, options: Option<&'a RequestOptions>) -> Self {
        Self::new(Method::GET, path, options)
    }

    pub fn post(path: String, options: Option<&'a RequestOptions>) -> Self {
        Self::new(Method::POST, path, options)
    }

    pub fn delete(path: String, options: Option<&'a RequestOptions>) -> Self {
        Self::new(Method::DELETE, path, options).idempotent(true)
    }

    pub fn idempotent(mut self, idempotent: bool) -> Self {
        self.idempotent = idempotent;
        self
    }

    pub fn long_running(mut self) -> Self {
        self.long_running = true;
        self
    }

    pub fn query(mut self, key: &'static str, value: Option<String>) -> Self {
        if value.is_some() {
            self.query.push((key, value));
        }
        self
    }

    pub fn json<B: Serialize + ?Sized>(mut self, body: &B) -> SdkResult<Self> {
        let mut encoded = Vec::with_capacity(256);
        serde_json::to_writer(&mut encoded, body)
            .map_err(|e| SdkError::invalid_request(format!("Failed to serialize request body: {e}")))?;
        self.body = Body::Json(encoded);
        Ok(self)
    }

    pub fn json_bytes(mut self, encoded: Vec<u8>) -> Self {
        self.body = Body::Json(encoded);
        self
    }

    pub fn raw(mut self, data: impl Into<reqwest::Body>, content_type: impl Into<String>) -> Self {
        self.body = Body::Raw { data: data.into(), content_type: content_type.into() };
        self
    }

    pub fn page(self, page: Option<&PageOptions>) -> Self {
        let [limit, cursor] = page.map(PageOptions::query).unwrap_or_default();
        self.query(limit.0, limit.1).query(cursor.0, cursor.1)
    }

    pub fn accept(mut self, accept: &'static str) -> Self {
        self.accept = Some(accept);
        self
    }

    pub fn allow(mut self, statuses: &'static [u16]) -> Self {
        self.allow_status = statuses;
        self
    }

    pub fn header(mut self, name: HeaderName, value: Option<&str>) -> SdkResult<Self> {
        if let Some(value) = value {
            let value = HeaderValue::from_str(value)
                .map_err(|e| SdkError::invalid_request(format!("Failed to prepare request: invalid header value: {e}")))?;
            self.headers.push((name, value));
        }
        Ok(self)
    }
}

#[derive(Debug, Clone)]
pub struct JsonWithHeaders<T> {
    pub data: T,
    pub headers: HeaderMap,
}

struct Shared {
    backend: Backend,
    base_url: String,
    default_headers: HeaderMap,
    default_accept: bool,
    default_bookmark: bool,
    default_affinity: bool,
    timeout: Option<Duration>,
    max_attempts: u32,
    forward_bookmarks: bool,
    api_key: Option<HeaderValue>,
    default_auth: Option<HeaderValue>,
}

impl std::fmt::Debug for Shared {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Shared")
            .field("backend", &self.backend)
            .field("base_url", &self.base_url)
            .field("default_headers", &crate::redact::Headers(&self.default_headers))
            .field("timeout", &self.timeout)
            .field("max_attempts", &self.max_attempts)
            .field("forward_bookmarks", &self.forward_bookmarks)
            .field("api_key", &self.api_key.as_ref().map(|_| "<redacted>"))
            .finish_non_exhaustive()
    }
}

#[derive(Clone)]
struct TokenSlot {
    raw: Arc<str>,
    header: HeaderValue,
}

impl std::fmt::Debug for TokenSlot {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("TokenSlot").field("raw", &"<redacted>").finish()
    }
}

#[derive(Debug, Clone)]
pub struct Transport {
    shared: Arc<Shared>,
    token: Arc<RwLock<Option<TokenSlot>>>,
    source: Option<Arc<TokenSource>>,
    bookmarks: BookmarkTracker,
}

pub(crate) struct TransportConfig {
    pub client: Option<reqwest::Client>,
    pub handler: Option<Arc<dyn HttpHandler>>,
    pub base_url: String,
    pub headers: HeaderMap,
    pub timeout: Option<Duration>,
    pub max_attempts: u32,
    pub forward_bookmarks: bool,
    pub token: Option<String>,
    pub api_key: Option<String>,
    pub token_provider: Option<Arc<dyn TokenProvider>>,
    pub bookmark: Option<String>,
}

fn bearer(value: &str) -> SdkResult<HeaderValue> {
    let mut header = HeaderValue::from_str(&format!("Bearer {value}"))
        .map_err(|e| SdkError::invalid_request(format!("Failed to prepare request: invalid credential: {e}")))?;
    header.set_sensitive(true);
    Ok(header)
}

fn token_slot(token: Option<&str>) -> SdkResult<Option<TokenSlot>> {
    match token.filter(|t| !t.is_empty()) {
        None => Ok(None),
        Some(raw) => Ok(Some(TokenSlot { raw: Arc::from(raw), header: bearer(raw)? })),
    }
}

pub fn default_http_client() -> SdkResult<reqwest::Client> {
    reqwest::Client::builder()
        .pool_max_idle_per_host(128)
        .pool_idle_timeout(Duration::from_secs(90))
        .tcp_nodelay(true)
        .connect_timeout(CONNECT_TIMEOUT)
        .http2_adaptive_window(true)
        .build()
        .map_err(|e| SdkError::invalid_request(format!("Failed to build HTTP client: {e}")))
}

fn content_header(content_type: &str) -> SdkResult<HeaderValue> {
    HeaderValue::from_str(content_type)
        .map_err(|e| SdkError::invalid_request(format!("Failed to prepare request: invalid content type: {e}")))
}

impl Transport {
    pub(crate) fn new(config: TransportConfig) -> SdkResult<Self> {
        let backend = match (config.handler, config.client) {
            (Some(handler), _) => Backend::Custom(handler),
            (None, Some(client)) => Backend::Reqwest(client),
            (None, None) => Backend::Reqwest(default_http_client()?),
        };
        let default_accept = config.headers.contains_key(ACCEPT);
        let default_bookmark = config.headers.contains_key(BOOKMARK_HEADER);
        let default_affinity = config.headers.contains_key(AFFINITY_HEADER);
        let default_auth = config.headers.get(AUTHORIZATION).cloned();
        let api_key = match config.api_key.as_deref().filter(|k| !k.is_empty()) {
            None => None,
            Some(key) => Some(bearer(key)?),
        };
        Ok(Self {
            shared: Arc::new(Shared {
                backend,
                base_url: trim_trailing_slashes(&config.base_url).to_owned(),
                default_headers: config.headers,
                default_accept,
                default_bookmark,
                default_affinity,
                timeout: config.timeout,
                max_attempts: config.max_attempts.max(1),
                forward_bookmarks: config.forward_bookmarks,
                api_key,
                default_auth,
            }),
            token: Arc::new(RwLock::new(token_slot(config.token.as_deref())?)),
            source: config.token_provider.map(|provider| Arc::new(TokenSource::new(provider))),
            bookmarks: BookmarkTracker::new(config.bookmark.as_deref()),
        })
    }

    pub fn base_url(&self) -> &str {
        &self.shared.base_url
    }

    pub fn bookmark(&self) -> Option<Arc<str>> {
        self.bookmarks.get()
    }

    pub fn set_bookmark(&self, bookmark: Option<&str>) {
        self.bookmarks.set(bookmark);
    }

    pub fn affinity(&self) -> Option<Arc<str>> {
        self.bookmarks.affinity()
    }

    pub fn token(&self) -> Option<Arc<str>> {
        self.token.read().unwrap_or_else(PoisonError::into_inner).as_ref().map(|slot| slot.raw.clone())
    }

    pub fn set_token(&self, token: Option<&str>) -> SdkResult<()> {
        let slot = token_slot(token)?;
        *self.token.write().unwrap_or_else(PoisonError::into_inner) = slot;
        Ok(())
    }

    pub fn with_token(&self, token: Option<&str>) -> SdkResult<Self> {
        Ok(Self {
            shared: self.shared.clone(),
            token: Arc::new(RwLock::new(token_slot(token)?)),
            source: None,
            bookmarks: self.bookmarks.detached(),
        })
    }

    pub(crate) fn credential(&self) -> Option<Arc<str>> {
        self.token().or_else(|| self.source.as_ref().and_then(|source| source.last()))
    }

    pub(crate) async fn renew_token(&self, rejected: Option<&str>) -> bool {
        match &self.source {
            Some(source) if self.token().is_none() => source.renewal(rejected).await.is_some(),
            _ => false,
        }
    }

    fn plan(&self, call: &Call<'_>) -> Plan {
        let setting = call.options.map(|o| o.timeout).unwrap_or_default();
        let limit = match setting {
            TimeoutSetting::Default if call.long_running => None,
            TimeoutSetting::Default => self.shared.timeout,
            TimeoutSetting::Disabled => None,
            TimeoutSetting::After(limit) if limit.is_zero() => None,
            TimeoutSetting::After(limit) => Some(limit),
        };
        let attempts = call.options.and_then(|o| o.max_attempts).unwrap_or(self.shared.max_attempts).max(1);
        Plan {
            idempotent: call.idempotent,
            attempts,
            limit,
            deadline: limit.and_then(|limit| Instant::now().checked_add(limit)),
            idle: call.long_running.then_some(NO_PROGRESS_TIMEOUT),
        }
    }

    fn headers_for(&self, call: &Call<'_>, accept: &'static str) -> (HeaderMap, Option<Arc<TokenSource>>) {
        let shared = &*self.shared;
        let mut headers = shared.default_headers.clone();
        if !shared.default_accept {
            headers.insert(ACCEPT, HeaderValue::from_static(accept));
        }
        let token = self.token.read().unwrap_or_else(PoisonError::into_inner).as_ref().map(|s| s.header.clone());
        let mut source = None;
        match (token, &self.source) {
            (Some(auth), _) => {
                headers.insert(AUTHORIZATION, auth);
            }
            (None, Some(provided)) => source = Some(provided.clone()),
            (None, None) => {
                if let Some(auth) = shared.api_key.clone() {
                    headers.insert(AUTHORIZATION, auth);
                }
            }
        }
        let overridden = call.options.is_some_and(|o| o.headers.contains_key(AUTHORIZATION))
            || call.headers.iter().any(|(name, _)| name == AUTHORIZATION);
        if overridden {
            source = None;
        }
        if shared.forward_bookmarks && !shared.default_bookmark {
            if let Some(raw) = self.bookmarks.get() {
                if let Ok(value) = HeaderValue::from_str(&raw) {
                    headers.insert(BOOKMARK_HEADER, value);
                }
            }
        }
        if !shared.default_affinity {
            if let Some(value) = self.bookmarks.affinity().and_then(|raw| HeaderValue::from_str(&raw).ok()) {
                headers.insert(AFFINITY_HEADER, value);
            }
        }
        if let Some(options) = call.options {
            for (name, value) in &options.headers {
                headers.insert(name.clone(), value.clone());
            }
        }
        for (name, value) in &call.headers {
            headers.insert(name.clone(), value.clone());
        }
        if let Some(explicit) = call.accept {
            headers.insert(ACCEPT, HeaderValue::from_static(explicit));
        }
        (headers, source)
    }

    fn prepare(&self, call: Call<'_>, accept: &'static str) -> SdkResult<Prepared> {
        let (mut headers, source) = self.headers_for(&call, accept);
        let mut url = String::with_capacity(self.shared.base_url.len() + call.path.len() + 16);
        url.push_str(&self.shared.base_url);
        url.push_str(&call.path);
        append_query(&mut url, &call.query);
        let payload = match call.body {
            Body::None => Payload::Empty,
            Body::Json(bytes) => {
                headers.insert(CONTENT_TYPE, HeaderValue::from_static(JSON_MEDIA_TYPE));
                Payload::Bytes(Bytes::from(bytes))
            }
            Body::Raw { data, content_type } => {
                headers.insert(CONTENT_TYPE, content_header(&content_type)?);
                match data.as_bytes() {
                    Some(bytes) => Payload::Bytes(Bytes::copy_from_slice(bytes)),
                    None => Payload::Stream(Some(data)),
                }
            }
        };
        Ok(Prepared { method: call.method, url, headers, payload, allow: call.allow_status, source })
    }

    async fn dispatch(&self, prepared: &mut Prepared, progress: Option<&Arc<Progress>>) -> SdkResult<Reply> {
        let headers = prepared.headers.clone();
        let response = match &self.shared.backend {
            Backend::Reqwest(client) => {
                let mut builder = client.request(prepared.method.clone(), prepared.url.as_str()).headers(headers);
                match (&mut prepared.payload, progress) {
                    (Payload::Empty, _) => {}
                    (Payload::Bytes(bytes), None) => builder = builder.body(bytes.clone()),
                    (Payload::Bytes(bytes), Some(progress)) => builder = builder.body(tracked_bytes(bytes.clone(), progress.clone())),
                    (Payload::Stream(slot), progress) => {
                        let data = slot.take().ok_or_else(|| SdkError::invalid_request("A streamed request body cannot be sent twice."))?;
                        builder = builder.body(match progress {
                            Some(progress) => tracked_stream(data, progress.clone()),
                            None => data,
                        });
                    }
                }
                Reply::Http(builder.send().await.map_err(|e| SdkError::from_reqwest(&e))?)
            }
            Backend::Custom(handler) => {
                let body = match &prepared.payload {
                    Payload::Empty => Bytes::new(),
                    Payload::Bytes(bytes) => bytes.clone(),
                    Payload::Stream(_) => return Err(SdkError::invalid_request("Custom HTTP handlers require buffered request bodies.")),
                };
                let request = HttpRequest { method: prepared.method.clone(), url: prepared.url.clone(), headers, body };
                Reply::Custom(contained(handler, request).await?)
            }
        };
        if let Some(progress) = progress {
            progress.touch();
        }
        if let Some(raw) = response.headers().get(BOOKMARK_HEADER).and_then(|v| v.to_str().ok()) {
            self.bookmarks.observe(raw);
        }
        if unsafe_method(&prepared.method) {
            if let Some(raw) = response.headers().get(AFFINITY_HEADER).and_then(|v| v.to_str().ok()) {
                self.bookmarks.observe_affinity(raw);
            }
        }
        Ok(response)
    }

    async fn attempt(&self, prepared: &mut Prepared, mode: Mode, progress: Option<&Arc<Progress>>) -> SdkResult<Finished> {
        let reply = self.dispatch(prepared, progress).await?;
        let status = reply.status();
        let accepted = status.is_success() || (mode == Mode::Stream && prepared.allow.contains(&status.as_u16()));
        if accepted && mode == Mode::Stream {
            return Ok(Finished::Reply(reply));
        }
        let headers = reply.headers().clone();
        let bytes = match progress {
            Some(progress) => read_tracked(reply, progress).await?,
            None => reply.bytes().await?,
        };
        if !accepted {
            return Err(http_error(status, &headers, &bytes));
        }
        Ok(Finished::Body { status: status.as_u16(), headers, bytes })
    }

    async fn bounded(&self, prepared: &mut Prepared, mode: Mode, plan: &Plan) -> SdkResult<Finished> {
        let progress = plan.idle.map(|_| Progress::new());
        let work = async {
            let attempt = self.attempt(prepared, mode, progress.as_ref());
            match (progress.as_deref(), plan.idle) {
                (Some(progress), Some(idle)) => {
                    match select(pin!(attempt), pin!(stalled(progress, idle))).await {
                        Either::Left((result, _)) => result,
                        Either::Right((error, _)) => Err(error),
                    }
                }
                _ => attempt.await,
            }
        };
        match plan.deadline {
            None => work.await,
            Some(deadline) => match tokio::time::timeout_at(deadline, work).await {
                Ok(result) => result,
                Err(_) => Err(SdkError::timeout(plan.limit.map_or(0, millis))),
            },
        }
    }

    async fn execute(&self, call: Call<'_>, accept: &'static str, mode: Mode) -> SdkResult<(Finished, Plan)> {
        let plan = self.plan(&call);
        let mut prepared = self.prepare(call, accept).map_err(|e| e.classify(plan.idempotent))?;
        let attempts = if prepared.replayable() { plan.attempts } else { 1 };
        let mut attempt: u32 = 1;
        let mut renewed: Option<Arc<str>> = None;
        let mut refreshed = false;
        loop {
            let used = match prepared.source.clone() {
                None => None,
                Some(source) => {
                    let token = match renewed.take() {
                        Some(token) => Some(token),
                        None => source.get().await?,
                    };
                    prepared.authorize(token.as_deref(), self.shared.default_auth.as_ref())?;
                    Some(token)
                }
            };
            let error = match self.bounded(&mut prepared, mode, &plan).await {
                Ok(finished) => return Ok((finished, plan)),
                Err(error) => error,
            };
            if let (Some(rejected), Some(source)) = (&used, &prepared.source) {
                if error.status == Some(401) && !refreshed && prepared.replayable() {
                    refreshed = true;
                    if let Some(next) = source.renewal(rejected.as_deref()).await {
                        renewed = Some(next);
                        continue;
                    }
                }
            }
            let error = error.classify(plan.idempotent);
            if attempt >= attempts || !error.is_retryable() {
                return Err(error);
            }
            let Some(delay) = retry_delay(attempt, &error) else {
                return Err(error);
            };
            let past_deadline = plan.deadline.is_some_and(|deadline| Instant::now().checked_add(delay).is_none_or(|at| at >= deadline));
            if past_deadline {
                return Err(error);
            }
            tokio::time::sleep(delay).await;
            attempt = attempt.saturating_add(1);
        }
    }

    pub(crate) async fn json<T: DeserializeOwned>(&self, call: Call<'_>) -> SdkResult<T> {
        match self.execute(call, JSON_MEDIA_TYPE, Mode::Json).await? {
            (Finished::Body { status, bytes, .. }, _) => parse_json_body(&bytes, status),
            (Finished::Reply(_), _) => Err(SdkError::invalid_request("Expected a buffered JSON response.")),
        }
    }

    pub(crate) async fn page<T: DeserializeOwned>(&self, call: Call<'_>) -> SdkResult<Page<T>> {
        let envelope: PageEnvelope<T> = self.json(call).await?;
        Ok(envelope.into())
    }

    pub(crate) async fn json_with_headers<T: DeserializeOwned>(&self, call: Call<'_>) -> SdkResult<JsonWithHeaders<T>> {
        match self.execute(call, JSON_MEDIA_TYPE, Mode::Json).await? {
            (Finished::Body { status, headers, bytes }, _) => {
                let data = parse_json_body(&bytes, status)?;
                Ok(JsonWithHeaders { data, headers })
            }
            (Finished::Reply(_), _) => Err(SdkError::invalid_request("Expected a buffered JSON response.")),
        }
    }

    pub(crate) async fn stream(&self, call: Call<'_>) -> SdkResult<Reply> {
        let accept = call.accept.unwrap_or(ANY_MEDIA_TYPE);
        let (finished, plan) = self.execute(call, accept, Mode::Stream).await?;
        let reply = match finished {
            Finished::Reply(reply) => reply,
            Finished::Body { .. } => return Err(SdkError::invalid_request("Expected a streamed response.")),
        };
        let Some(idle) = plan.idle else {
            return Ok(reply);
        };
        let status = reply.status();
        let headers = reply.headers().clone();
        let guard = Guard { idle, deadline: plan.deadline, limit: plan.limit, idempotent: plan.idempotent };
        Ok(Reply::Custom(HttpResponse { status, headers, body: guarded(reply.into_body(), guard) }))
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Mode {
    Json,
    Stream,
}

enum Payload {
    Empty,
    Bytes(Bytes),
    Stream(Option<reqwest::Body>),
}

struct Prepared {
    method: Method,
    url: String,
    headers: HeaderMap,
    payload: Payload,
    allow: &'static [u16],
    source: Option<Arc<TokenSource>>,
}

impl Prepared {
    fn replayable(&self) -> bool {
        !matches!(self.payload, Payload::Stream(_))
    }

    fn authorize(&mut self, token: Option<&str>, fallback: Option<&HeaderValue>) -> SdkResult<()> {
        match (token, fallback) {
            (Some(token), _) => {
                self.headers.insert(AUTHORIZATION, bearer(token)?);
            }
            (None, Some(value)) => {
                self.headers.insert(AUTHORIZATION, value.clone());
            }
            (None, None) => {
                self.headers.remove(AUTHORIZATION);
            }
        }
        Ok(())
    }
}

enum Finished {
    Body { status: u16, headers: HeaderMap, bytes: Bytes },
    Reply(Reply),
}

struct Plan {
    idempotent: bool,
    attempts: u32,
    limit: Option<Duration>,
    deadline: Option<Instant>,
    idle: Option<Duration>,
}

fn unsafe_method(method: &Method) -> bool {
    *method == Method::POST || *method == Method::PUT || *method == Method::PATCH || *method == Method::DELETE
}

fn retry_delay(attempt: u32, error: &SdkError) -> Option<Duration> {
    match error.retry_after_seconds {
        Some(seconds) if seconds > MAX_RETRY_AFTER.as_secs() => None,
        Some(seconds) if seconds > 0 => Some(Duration::from_secs(seconds)),
        _ => {
            let exponent = attempt.saturating_sub(1).min(16);
            let cap = BACKOFF_BASE_MS.saturating_mul(1u64 << exponent).min(BACKOFF_CAP_MS);
            Some(Duration::from_millis(crate::ulid::random_u64() % cap.saturating_add(1)))
        }
    }
}
