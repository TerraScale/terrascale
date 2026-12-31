use bytes::Bytes;
use futures_util::future::{select, Either};
use reqwest::header::{HeaderMap, HeaderName, HeaderValue, ACCEPT, AUTHORIZATION, CONTENT_TYPE};
use reqwest::Method;
use serde::de::DeserializeOwned;
use std::collections::HashMap;
use std::pin::pin;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, OnceLock, PoisonError, RwLock};
use std::time::Duration;
use tokio::time::Instant;

use crate::bookmark::{BookmarkTracker, AFFINITY_HEADER, BOOKMARK_HEADER, BOOKMARK_STATUS_HEADER};
use crate::error::{ErrorKind, SdkError, SdkResult, CONNECTION_FAILED};
use crate::handler::{contained, Backend, HttpHandler, HttpRequest, HttpResponse, Reply};
use crate::http_error::{http_error, parse_json_body};
use crate::models::{Page, PageEnvelope};
use crate::path::{append_query, trim_trailing_slashes};
use crate::progress::{guarded, millis, read_tracked, stalled, tracked_bytes, tracked_stream, Guard, Progress};
use crate::read_token::{is_inferred_project_path, resolve_files_url, CachedReadToken, ReadTokenCache, READ_TOKEN_HEADER};
use crate::redirect::{is_write, redirect_error, KEEP_ADDRESS};
use crate::region_hint::{database_route_key, is_pin_fallback_error, RegionHintCache, REGIONS_HEADER};
use crate::token::{TokenProvider, TokenSource};

use crate::transport_call::{bearer, content_header, retry_delay, unsafe_method, with_deadline};
pub(crate) use crate::transport_call::{header_pair, Body, Call, JsonWithHeaders};
pub use crate::transport_call::{RequestOptions, TimeoutSetting};

pub const DEFAULT_TIMEOUT: Duration = Duration::from_secs(30);
pub const DEFAULT_MAX_ATTEMPTS: u32 = 3;
pub const CONNECT_TIMEOUT: Duration = Duration::from_secs(10);
pub const NO_PROGRESS_TIMEOUT: Duration = Duration::from_secs(60);
pub const MAX_RETRY_AFTER: Duration = Duration::from_secs(5);
pub const JSON_MEDIA_TYPE: &str = "application/json";
pub const EVENT_STREAM_MEDIA_TYPE: &str = "text/event-stream";
const ANY_MEDIA_TYPE: &str = "*/*";

static BOOKMARK_NAME: HeaderName = HeaderName::from_static(BOOKMARK_HEADER);
static BOOKMARK_STATUS_NAME: HeaderName = HeaderName::from_static(BOOKMARK_STATUS_HEADER);
static AFFINITY_NAME: HeaderName = HeaderName::from_static(AFFINITY_HEADER);
static REGIONS_NAME: HeaderName = HeaderName::from_static(REGIONS_HEADER);
static READ_TOKEN_NAME: HeaderName = HeaderName::from_static(READ_TOKEN_HEADER);

struct Shared {
    backend: Backend,
    base_url: String,
    files_url: String,
    region_hints: RegionHintCache,
    has_region_hints: AtomicBool,
    default_headers: HeaderMap,
    base_headers: HeaderMap,
    base_json_headers: HeaderMap,
    base_api_headers: HeaderMap,
    base_api_json_headers: HeaderMap,
    default_accept: bool,
    default_bookmark: bool,
    default_affinity: bool,
    timeout: Option<Duration>,
    max_attempts: u32,
    forward_bookmarks: bool,
    api_key: Option<HeaderValue>,
    default_auth: Option<HeaderValue>,
    upgrade_client: OnceLock<reqwest::Client>,
    queue_batchers: Arc<crate::queue_batch::QueueBatcherPool>,
}

impl std::fmt::Debug for Shared {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Shared")
            .field("backend", &self.backend)
            .field("base_url", &self.base_url)
            .field("files_url", &self.files_url)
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
struct TokenState {
    slot: Option<TokenSlot>,
    auth_hash: [u8; 32],
}

#[derive(Debug, Clone)]
pub struct Transport {
    shared: Arc<Shared>,
    token: Arc<RwLock<TokenState>>,
    has_token: Arc<AtomicBool>,
    source: Option<Arc<TokenSource>>,
    bookmarks: BookmarkTracker,
    read_tokens: ReadTokenCache,
}

pub(crate) struct TransportConfig {
    pub client: Option<reqwest::Client>,
    pub handler: Option<Arc<dyn HttpHandler>>,
    pub base_url: String,
    pub files_url: Option<String>,
    pub region_urls: HashMap<String, String>,
    pub headers: HeaderMap,
    pub timeout: Option<Duration>,
    pub max_attempts: u32,
    pub forward_bookmarks: bool,
    pub token: Option<String>,
    pub api_key: Option<String>,
    pub token_provider: Option<Arc<dyn TokenProvider>>,
    pub bookmark: Option<String>,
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
        .redirect(crate::redirect::policy())
        .build()
        .map_err(|e| SdkError::invalid_request(format!("Failed to build HTTP client: {e}")))
}

impl Transport {
    pub(crate) fn new(config: TransportConfig) -> SdkResult<Self> {
        let backend = match (config.handler, config.client) {
            (Some(handler), _) => Backend::Custom(handler),
            (None, Some(client)) => Backend::Reqwest(client),
            (None, None) => Backend::Reqwest(default_http_client()?),
        };
        let default_accept = config.headers.contains_key(ACCEPT);
        let default_bookmark = config.headers.contains_key(&BOOKMARK_NAME);
        let default_affinity = config.headers.contains_key(&AFFINITY_NAME);
        let default_auth = config.headers.get(AUTHORIZATION).cloned();
        let api_key = match config.api_key.as_deref().filter(|k| !k.is_empty()) {
            None => None,
            Some(key) => Some(bearer(key)?),
        };
        let files_url = resolve_files_url(&config.base_url, config.files_url.as_deref())?;
        let base_url = trim_trailing_slashes(&config.base_url).to_owned();
        let region_hints = RegionHintCache::new(&base_url, &config.region_urls);
        let mut base_headers = config.headers.clone();
        if !default_accept { base_headers.insert(ACCEPT, HeaderValue::from_static(JSON_MEDIA_TYPE)); }
        let mut base_json_headers = base_headers.clone();
        base_json_headers.insert(CONTENT_TYPE, HeaderValue::from_static(JSON_MEDIA_TYPE));
        let mut base_api_headers = base_headers.clone();
        if let Some(ref auth) = api_key { base_api_headers.insert(AUTHORIZATION, auth.clone()); }
        let mut base_api_json_headers = base_api_headers.clone();
        base_api_json_headers.insert(CONTENT_TYPE, HeaderValue::from_static(JSON_MEDIA_TYPE));
        let initial_token = token_slot(config.token.as_deref())?;
        let has_token = Arc::new(AtomicBool::new(initial_token.is_some()));
        let initial_hash = token_auth_hash(initial_token.as_ref(), api_key.as_ref(), default_auth.as_ref(), &config.headers);
        Ok(Self {
            shared: Arc::new(Shared {
                backend,
                base_url,
                files_url,
                region_hints,
                has_region_hints: AtomicBool::new(false),
                default_headers: config.headers,
                base_headers,
                base_json_headers,
                base_api_headers,
                base_api_json_headers,
                default_accept,
                default_bookmark,
                default_affinity,
                timeout: config.timeout,
                max_attempts: config.max_attempts.max(1),
                forward_bookmarks: config.forward_bookmarks,
                api_key,
                default_auth,
                upgrade_client: OnceLock::new(),
                queue_batchers: Arc::new(crate::queue_batch::QueueBatcherPool::new()),
            }),
            token: Arc::new(RwLock::new(TokenState { slot: initial_token, auth_hash: initial_hash })),
            has_token,
            source: config.token_provider.map(|provider| Arc::new(TokenSource::new(provider))),
            bookmarks: BookmarkTracker::new(config.bookmark.as_deref()),
            read_tokens: ReadTokenCache::new(),
        })
    }

    pub(crate) fn queue_batchers(&self) -> &Arc<crate::queue_batch::QueueBatcherPool> {
        &self.shared.queue_batchers
    }

    pub(crate) fn close(&self) {
        self.shared.queue_batchers.close();
    }

    pub(crate) async fn queue_auth_hash(&self) -> SdkResult<[u8; 32]> {
        {
            let state = self.token.read().unwrap_or_else(PoisonError::into_inner);
            if self.source.is_none() || state.slot.is_some() {
                return Ok(state.auth_hash);
            }
        }
        let token = match &self.source { Some(source) => source.get().await?, None => None };
        let api_key = if token.is_none() { self.shared.api_key.as_ref().or(self.shared.default_auth.as_ref()).map(HeaderValue::as_bytes) } else { None };
        Ok(crate::queue_batch::auth_hash_for(token.as_deref(), api_key, &self.shared.default_headers))
    }

    pub fn base_url(&self) -> &str {
        &self.shared.base_url
    }

    pub fn files_url(&self) -> &str {
        &self.shared.files_url
    }

    pub fn bookmark(&self) -> Option<Arc<str>> {
        self.bookmarks.get()
    }

    pub fn last_bookmark_status(&self) -> Option<Arc<str>> {
        self.bookmarks.last_status()
    }

    pub fn set_bookmark(&self, bookmark: Option<&str>) {
        self.bookmarks.set(bookmark);
    }

    pub fn affinity(&self) -> Option<Arc<str>> {
        self.bookmarks.affinity()
    }

    pub fn token(&self) -> Option<Arc<str>> {
        if !self.has_token.load(Ordering::Acquire) { return None; }
        self.token.read().unwrap_or_else(PoisonError::into_inner).slot.as_ref().map(|slot| slot.raw.clone())
    }

    pub fn set_token(&self, token: Option<&str>) -> SdkResult<()> {
        let slot = token_slot(token)?;
        let present = slot.is_some();
        let auth_hash = token_auth_hash(slot.as_ref(), self.shared.api_key.as_ref(), self.shared.default_auth.as_ref(), &self.shared.default_headers);
        *self.token.write().unwrap_or_else(PoisonError::into_inner) = TokenState { slot, auth_hash };
        self.has_token.store(present, Ordering::Release);
        self.read_tokens.clear();
        Ok(())
    }

    pub fn with_token(&self, token: Option<&str>) -> SdkResult<Self> {
        let slot = token_slot(token)?;
        let has_token = Arc::new(AtomicBool::new(slot.is_some()));
        let auth_hash = token_auth_hash(slot.as_ref(), self.shared.api_key.as_ref(), self.shared.default_auth.as_ref(), &self.shared.default_headers);
        Ok(Self {
            shared: self.shared.clone(),
            token: Arc::new(RwLock::new(TokenState { slot, auth_hash })),
            has_token,
            source: None,
            bookmarks: self.bookmarks.detached(),
            read_tokens: ReadTokenCache::new(),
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
        let limit = limit.map(|limit| limit.saturating_add(call.grace));
        let attempts = call.options.and_then(|o| o.max_attempts).unwrap_or(self.shared.max_attempts).max(1);
        Plan {
            idempotent: call.idempotent,
            attempts,
            limit,
            deadline: limit.and_then(|limit| Instant::now().checked_add(limit)),
            idle: call.long_running.then_some(NO_PROGRESS_TIMEOUT),
        }
    }

    fn headers_for(&self, call: &Call<'_>, accept: &'static str, db_key: Option<&str>, is_json_body: bool) -> (HeaderMap, Option<Arc<TokenSource>>, bool, bool) {
        let shared = &*self.shared;
        let has_token = self.has_token.load(Ordering::Acquire);
        let use_api_base = !has_token && self.source.is_none();
        let has_extra_headers = call.options.is_some_and(|o| !o.headers.is_empty()) || !call.headers.is_empty();
        let use_json_base = is_json_body && !has_extra_headers;
        let mut headers = match (use_api_base, use_json_base) {
            (true, true) => shared.base_api_json_headers.clone(),
            (true, false) => shared.base_api_headers.clone(),
            (false, true) => shared.base_json_headers.clone(),
            (false, false) => shared.base_headers.clone(),
        };
        if !shared.default_accept && accept != JSON_MEDIA_TYPE { headers.insert(ACCEPT, HeaderValue::from_static(accept)); }
        let mut source = None;
        if has_token {
            if let Some(auth) = self.token.read().unwrap_or_else(PoisonError::into_inner).slot.as_ref().map(|s| s.header.clone()) {
                headers.insert(AUTHORIZATION, auth);
            } else if let Some(provided) = &self.source {
                source = Some(provided.clone());
            } else if let Some(auth) = shared.api_key.clone() {
                headers.insert(AUTHORIZATION, auth);
            }
        } else if let Some(provided) = &self.source {
            source = Some(provided.clone());
        }
        let overridden = has_extra_headers
            && (call.options.is_some_and(|o| o.headers.contains_key(AUTHORIZATION)) || call.headers.iter().any(|(n, _)| n == AUTHORIZATION));
        if overridden { source = None; }
        if shared.forward_bookmarks && !shared.default_bookmark && self.bookmarks.has_bookmarks() {
            if let Some(value) = self.bookmarks.active_for(db_key).and_then(|raw| HeaderValue::from_str(&raw).ok()) {
                headers.insert(&BOOKMARK_NAME, value);
            }
        }
        if !shared.default_affinity && self.bookmarks.has_affinity() {
            if let Some(value) = self.bookmarks.affinity().and_then(|raw| HeaderValue::from_str(&raw).ok()) {
                headers.insert(&AFFINITY_NAME, value);
            }
        }
        if let Some(options) = call.options {
            for (name, value) in &options.headers { headers.insert(name.clone(), value.clone()); }
        }
        for (name, value) in &call.headers { headers.insert(name.clone(), value.clone()); }
        if let Some(explicit) = call.accept { headers.insert(ACCEPT, HeaderValue::from_static(explicit)); }
        (headers, source, overridden, use_json_base)
    }

    fn prepare<'a>(&self, call: Call<'a>, accept: &'static str) -> SdkResult<Prepared<'a>> {
        let is_json_body = matches!(call.body, Body::Json(_));
        let need_db_key = !call.use_files_url && (self.bookmarks.has_bookmarks() || self.shared.has_region_hints.load(Ordering::Acquire));
        let db_key = if need_db_key { database_route_key(&call.path) } else { None };
        let (mut headers, source, auth_overridden, content_type_set) = self.headers_for(&call, accept, db_key.as_deref(), is_json_body);
        let inferred_project = is_inferred_project_path(&call.path);
        let mut path_with_query = call.path;
        if !call.query.is_empty() { append_query(&mut path_with_query, &call.query); }
        let use_read_token = call.use_read_token && !path_with_query.contains("/databases/tsdb_") && !auth_overridden && !headers.contains_key(&BOOKMARK_NAME);
        let primary_auth = if use_read_token { headers.get(AUTHORIZATION).cloned() } else { None };
        let read_token_epoch = self.read_tokens.epoch();
        let payload = match call.body {
            Body::None => Payload::Empty,
            Body::Json(bytes) => {
                if !content_type_set { headers.insert(CONTENT_TYPE, HeaderValue::from_static(JSON_MEDIA_TYPE)); }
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
        Ok(Prepared {
            upgrade: call.upgrade, method: call.method, url: String::new(), use_files_url: call.use_files_url, path_with_query,
            db_key, headers, payload, allow: call.allow_status, source, primary_auth, auth_overridden,
            use_read_token, project_id: call.project_id, inferred_project, read_token_epoch, credential: None,
        })
    }

    async fn dispatch(&self, prepared: &mut Prepared<'_>, progress: Option<&Arc<Progress>>, take_headers: bool) -> SdkResult<Reply> {
        let headers = if take_headers {
            std::mem::take(&mut prepared.headers)
        } else {
            prepared.headers.clone()
        };
        let write = is_write(&prepared.method, &prepared.path_with_query);
        let upgrade_client = if prepared.upgrade { Some(self.upgrade_client()?) } else { None };
        let response = match &self.shared.backend {
            Backend::Custom(_) if prepared.upgrade => {
                return Err(SdkError::invalid_request("Custom HTTP handlers do not support WebSocket upgrades."));
            }
            Backend::Reqwest(default_client) => {
                let client = upgrade_client.as_ref().unwrap_or(default_client);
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
                let sent = KEEP_ADDRESS.scope(write, builder.send()).await;
                Reply::Http(sent.map_err(|e| SdkError::from_reqwest(&e))?)
            }
            Backend::Custom(handler) => {
                let body = match &prepared.payload {
                    Payload::Empty => Bytes::new(),
                    Payload::Bytes(bytes) => bytes.clone(),
                    Payload::Stream(_) => return Err(SdkError::invalid_request("Custom HTTP handlers require buffered request bodies.")),
                };
                let url = if take_headers { std::mem::take(&mut prepared.url) } else { prepared.url.clone() };
                let request = HttpRequest { method: prepared.method.clone(), url, headers, body };
                Reply::Custom(contained(handler, request).await?)
            }
        };
        if let Some(progress) = progress {
            progress.touch();
        }
        if write {
            if let Some(error) = redirect_error(&response, &prepared.url, &prepared.path_with_query) {
                return Err(error);
            }
        }
        self.bookmarks.note_status(response.headers().get(&BOOKMARK_STATUS_NAME).and_then(|v| v.to_str().ok()));
        if let Some(raw) = response.headers().get(&BOOKMARK_NAME).and_then(|v| v.to_str().ok()) {
            let key = prepared.ensure_db_key();
            self.bookmarks.observe_for(key, raw);
        }
        if unsafe_method(&prepared.method) {
            if let Some(raw) = response.headers().get(&AFFINITY_NAME).and_then(|v| v.to_str().ok()) {
                self.bookmarks.observe_affinity(raw);
            }
        }
        if !prepared.use_files_url {
            if let Some(raw) = response.headers().get(&REGIONS_NAME).and_then(|v| v.to_str().ok()) {
                if let Some(db_key) = prepared.ensure_db_key() {
                    self.shared.region_hints.observe(db_key, raw);
                    self.shared.has_region_hints.store(true, Ordering::Release);
                }
            }
        }
        let code = response.status().as_u16();
        if !prepared.auth_overridden && (200..400).contains(&code) {
            if let Some(raw) = response.headers().get(&READ_TOKEN_NAME).and_then(|v| v.to_str().ok()) {
                self.read_tokens.observe_for_epoch(raw, prepared.inferred_project, prepared.credential.as_ref(), prepared.read_token_epoch);
            }
        }
        Ok(response)
    }

    fn upgrade_client(&self) -> SdkResult<reqwest::Client> {
        if let Some(client) = self.shared.upgrade_client.get() {
            return Ok(client.clone());
        }
        let client = reqwest::Client::builder()
            .http1_only()
            .tcp_nodelay(true)
            .connect_timeout(CONNECT_TIMEOUT)
            .pool_max_idle_per_host(0)
            .build()
            .map_err(|e| SdkError::invalid_request(format!("Failed to build WebSocket client: {e}")))?;
        Ok(self.shared.upgrade_client.get_or_init(|| client).clone())
    }

    async fn attempt(
        &self,
        prepared: &mut Prepared<'_>,
        mode: Mode,
        progress: Option<&Arc<Progress>>,
        take_headers: bool,
    ) -> SdkResult<Finished> {
        let reply = self.dispatch(prepared, progress, take_headers).await?;
        let status = reply.status();
        let accepted = status.is_success() || (mode == Mode::Stream && prepared.allow.contains(&status.as_u16()));
        if accepted && mode == Mode::Stream {
            return Ok(Finished::Reply(reply));
        }
        let headers = if !accepted || mode == Mode::JsonWithHeaders {
            reply.headers().clone()
        } else {
            HeaderMap::new()
        };
        let bytes = match progress {
            Some(progress) => read_tracked(reply, progress).await?,
            None => reply.bytes().await?,
        };
        if !accepted {
            return Err(http_error(status, &headers, &bytes));
        }
        Ok(Finished::Body { status: status.as_u16(), headers, bytes })
    }

    async fn bounded(&self, prepared: &mut Prepared<'_>, mode: Mode, plan: &Plan, take_headers: bool) -> SdkResult<Finished> {
        let progress = plan.idle.map(|_| Progress::new());
        let work = async {
            let attempt = self.attempt(prepared, mode, progress.as_ref(), take_headers);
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
        let mut read_token_exhausted = false;
        let mut pin_fallback = false;
        let mut auth_replaced_by_read_token = false;
        loop {
            let pinned_origin = if !pin_fallback {
                prepared.db_key.as_deref().and_then(|key| self.shared.region_hints.get(key))
            } else {
                None
            };
            let mut token_error: Option<SdkError> = None;
            let mut provided: Option<Option<Arc<str>>> = None;
            if let Some(source) = prepared.source.clone() {
                match renewed.take() {
                    Some(token) => provided = Some(Some(token)),
                    None => match with_deadline(plan.deadline, plan.limit, source.get()).await {
                        Ok(Ok(token)) => provided = Some(token),
                        Ok(Err(error)) => token_error = Some(error.classify(plan.idempotent)),
                        Err(timeout) => return Err(timeout.classify(true)),
                    },
                }
            }
            prepared.credential = provided.clone().flatten();
            let used_read_token: Option<CachedReadToken> = if prepared.use_read_token && !read_token_exhausted && token_error.is_none() {
                self.read_tokens.get(prepared.project_id, prepared.credential.as_ref())
            } else {
                None
            };
            let default_base = if prepared.use_files_url { &self.shared.files_url } else { &self.shared.base_url };
            prepared.set_origin(default_base, pinned_origin.as_deref(), used_read_token.as_ref());
            let used = if let Some(ref entry) = used_read_token {
                prepared.headers.insert(AUTHORIZATION, entry.header.clone());
                auth_replaced_by_read_token = true;
                None
            } else if let Some(token) = provided {
                prepared.authorize(token.as_deref(), self.shared.default_auth.as_ref())?;
                Some(token)
            } else {
                if prepared.source.is_none() && auth_replaced_by_read_token && !prepared.auth_overridden {
                    prepared.restore_primary_auth();
                    auth_replaced_by_read_token = false;
                }
                None
            };
            let (error, dispatched) = match token_error {
                Some(error) => (error, false),
                None => {
                    if plan.deadline.is_some_and(|deadline| Instant::now() >= deadline) {
                        return Err(SdkError::timeout(plan.limit.map_or(0, millis)).classify(true));
                    }
                    let may_retry = prepared.replayable()
                        && (attempt < attempts
                            || (pinned_origin.is_some() && !pin_fallback)
                            || used_read_token.is_some()
                            || (used.is_some() && prepared.source.is_some() && !refreshed));
                    match self.bounded(&mut prepared, mode, &plan, !may_retry).await {
                        Ok(finished) => return Ok((finished, plan)),
                        Err(error) => (error.classify(plan.idempotent), true),
                    }
                }
            };
            if dispatched {
                if let (Some(origin), Some(db_key)) = (pinned_origin.as_deref(), prepared.db_key.as_deref()) {
                    if is_pin_fallback_error(&error) {
                        self.shared.region_hints.evict(db_key, origin);
                        let safe_fallback = plan.idempotent || error.code == CONNECTION_FAILED;
                        let within_deadline = plan.deadline.is_none_or(|deadline| Instant::now() < deadline);
                        if prepared.replayable() && !pin_fallback && safe_fallback && within_deadline {
                            pin_fallback = true;
                            continue;
                        }
                    }
                }
                if let Some(entry) = used_read_token {
                    if error.status == Some(401) && prepared.replayable() {
                        self.read_tokens.evict(&entry.project_id, &entry.raw);
                        read_token_exhausted = true;
                        continue;
                    }
                }
                if let (Some(rejected), Some(source)) = (&used, &prepared.source) {
                    if error.status == Some(401) && !refreshed && prepared.replayable() {
                        refreshed = true;
                        match with_deadline(plan.deadline, plan.limit, source.renewal(rejected.as_deref())).await {
                            Ok(Some(next)) => {
                                renewed = Some(next);
                                continue;
                            }
                            Ok(None) => {}
                            Err(timeout) => return Err(timeout.classify(true)),
                        }
                    }
                }
            }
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
            if !delay.is_zero() {
                tokio::time::sleep(delay).await;
            }
            attempt = attempt.saturating_add(1);
        }
    }

    pub(crate) async fn no_content(&self, call: Call<'_>) -> SdkResult<()> {
        match self.execute(call, JSON_MEDIA_TYPE, Mode::Json).await? {
            (Finished::Body { status: 204, .. }, _) => Ok(()),
            (Finished::Body { status, .. }, _) => Err(SdkError::new(ErrorKind::Parse, "parse_error", "Expected HTTP 204 No Content.", Some(status))),
            (Finished::Reply(_), _) => Err(SdkError::invalid_request("Expected a buffered response.")),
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
        match self.execute(call, JSON_MEDIA_TYPE, Mode::JsonWithHeaders).await? {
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
    JsonWithHeaders,
    Stream,
}

enum Payload {
    Empty,
    Bytes(Bytes),
    Stream(Option<reqwest::Body>),
}

struct Prepared<'a> {
    upgrade: bool,
    method: Method,
    url: String,
    use_files_url: bool,
    path_with_query: String,
    db_key: Option<String>,
    headers: HeaderMap,
    payload: Payload,
    allow: &'static [u16],
    source: Option<Arc<TokenSource>>,
    primary_auth: Option<HeaderValue>,
    auth_overridden: bool,
    use_read_token: bool,
    project_id: Option<&'a str>,
    inferred_project: bool,
    read_token_epoch: u64,
    credential: Option<Arc<str>>,
}

impl Prepared<'_> {
    fn ensure_db_key(&mut self) -> Option<&str> {
        if self.db_key.is_none() && !self.use_files_url {
            self.db_key = database_route_key(&self.path_with_query);
        }
        self.db_key.as_deref()
    }
    fn set_origin(&mut self, default_base: &str, origin: Option<&str>, token: Option<&CachedReadToken>) {
        let base = origin.unwrap_or(default_base);
        self.url.clear();
        self.url.reserve(base.len() + self.path_with_query.len());
        self.url.push_str(base);
        if self.inferred_project {
            if let Some(entry) = token {
                self.url.push_str("/projects/");
                crate::path::encode_component_into(&mut self.url, &entry.project_id);
            }
        }
        self.url.push_str(&self.path_with_query);
    }

    fn replayable(&self) -> bool {
        !matches!(self.payload, Payload::Stream(_))
    }

    fn restore_primary_auth(&mut self) {
        match &self.primary_auth {
            Some(value) => { self.headers.insert(AUTHORIZATION, value.clone()); }
            None => { self.headers.remove(AUTHORIZATION); }
        }
    }

    fn authorize(&mut self, token: Option<&str>, fallback: Option<&HeaderValue>) -> SdkResult<()> {
        match (token, fallback) {
            (Some(token), _) => { self.headers.insert(AUTHORIZATION, bearer(token)?); }
            (None, Some(value)) => { self.headers.insert(AUTHORIZATION, value.clone()); }
            (None, None) => { self.headers.remove(AUTHORIZATION); }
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

fn token_auth_hash(slot: Option<&TokenSlot>, api_key: Option<&HeaderValue>, default_auth: Option<&HeaderValue>, headers: &HeaderMap) -> [u8; 32] {
    let key = if slot.is_none() { api_key.or(default_auth).map(HeaderValue::as_bytes) } else { None };
    crate::queue_batch::auth_hash_for(slot.map(|s| s.raw.as_ref()), key, headers)
}
