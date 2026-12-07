use bytes::Bytes;
use reqwest::header::{HeaderMap, HeaderName, HeaderValue, ACCEPT, AUTHORIZATION, CONTENT_TYPE};
use reqwest::{Method, StatusCode};
use serde::de::DeserializeOwned;
use serde::Serialize;
use std::future::Future;
use std::sync::{Arc, PoisonError, RwLock};
use std::time::Duration;

use crate::bookmark::{BookmarkTracker, BOOKMARK_HEADER};
use crate::error::{SdkError, SdkResult};
use crate::handler::{Backend, HttpHandler, HttpRequest, Reply};
use crate::http_error::{http_error, parse_json_body};
use crate::path::{append_query, trim_trailing_slashes};

pub const DEFAULT_TIMEOUT: Duration = Duration::from_secs(30);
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

#[derive(Debug, Clone, Default)]
pub struct RequestOptions {
    pub timeout: TimeoutSetting,
    pub headers: HeaderMap,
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
}

impl<'a> Call<'a> {
    pub fn new(method: Method, path: String, options: Option<&'a RequestOptions>) -> Self {
        Self {
            method,
            path,
            query: Vec::new(),
            body: Body::None,
            accept: None,
            allow_status: &[],
            headers: Vec::new(),
            options,
        }
    }

    pub fn get(path: String, options: Option<&'a RequestOptions>) -> Self {
        Self::new(Method::GET, path, options)
    }

    pub fn post(path: String, options: Option<&'a RequestOptions>) -> Self {
        Self::new(Method::POST, path, options)
    }

    pub fn delete(path: String, options: Option<&'a RequestOptions>) -> Self {
        Self::new(Method::DELETE, path, options)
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
    pub status: u16,
}

#[derive(Debug)]
struct Shared {
    backend: Backend,
    base_url: String,
    default_headers: HeaderMap,
    default_accept: bool,
    default_bookmark: bool,
    timeout: Option<Duration>,
    forward_bookmarks: bool,
    api_key: Option<HeaderValue>,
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
    bookmarks: BookmarkTracker,
}

pub(crate) struct TransportConfig {
    pub client: Option<reqwest::Client>,
    pub handler: Option<Arc<dyn HttpHandler>>,
    pub base_url: String,
    pub headers: HeaderMap,
    pub timeout: Option<Duration>,
    pub forward_bookmarks: bool,
    pub token: Option<String>,
    pub api_key: Option<String>,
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
        .http2_adaptive_window(true)
        .build()
        .map_err(|e| SdkError::invalid_request(format!("Failed to build HTTP client: {e}")))
}

async fn with_timeout<T, F>(timeout: Option<Duration>, future: F) -> SdkResult<T>
where
    F: Future<Output = SdkResult<T>>,
{
    match timeout {
        None => future.await,
        Some(limit) => match tokio::time::timeout(limit, future).await {
            Ok(result) => result,
            Err(_) => Err(SdkError::timeout(u64::try_from(limit.as_millis()).unwrap_or(u64::MAX))),
        },
    }
}

async fn read_body(response: Reply) -> SdkResult<Bytes> {
    response.bytes().await
}

fn buffered(body: Body) -> SdkResult<(Bytes, Option<HeaderValue>)> {
    match body {
        Body::None => Ok((Bytes::new(), None)),
        Body::Json(bytes) => Ok((Bytes::from(bytes), Some(HeaderValue::from_static(JSON_MEDIA_TYPE)))),
        Body::Raw { data, content_type } => {
            let value = content_header(&content_type)?;
            let bytes = data
                .as_bytes()
                .map(Bytes::copy_from_slice)
                .ok_or_else(|| SdkError::invalid_request("Custom HTTP handlers require buffered request bodies."))?;
            Ok((bytes, Some(value)))
        }
    }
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
                timeout: config.timeout,
                forward_bookmarks: config.forward_bookmarks,
                api_key,
            }),
            token: Arc::new(RwLock::new(token_slot(config.token.as_deref())?)),
            bookmarks: BookmarkTracker::new(config.bookmark.as_deref()),
        })
    }

    pub fn base_url(&self) -> &str {
        &self.shared.base_url
    }

    pub fn bookmarks(&self) -> &BookmarkTracker {
        &self.bookmarks
    }

    pub fn bookmark(&self) -> Option<Arc<str>> {
        self.bookmarks.get()
    }

    pub fn set_bookmark(&self, bookmark: Option<&str>) {
        self.bookmarks.set(bookmark);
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
            bookmarks: self.bookmarks.detached(),
        })
    }

    fn resolve_timeout(&self, options: Option<&RequestOptions>) -> Option<Duration> {
        match options.map(|o| o.timeout).unwrap_or_default() {
            TimeoutSetting::Default => self.shared.timeout,
            TimeoutSetting::Disabled => None,
            TimeoutSetting::After(limit) if limit.is_zero() => None,
            TimeoutSetting::After(limit) => Some(limit),
        }
    }

    fn headers_for(&self, call: &Call<'_>, accept: &'static str) -> HeaderMap {
        let shared = &*self.shared;
        let mut headers = shared.default_headers.clone();
        if !shared.default_accept {
            headers.insert(ACCEPT, HeaderValue::from_static(accept));
        }
        let token = self.token.read().unwrap_or_else(PoisonError::into_inner).as_ref().map(|s| s.header.clone());
        if let Some(auth) = token.or_else(|| shared.api_key.clone()) {
            headers.insert(AUTHORIZATION, auth);
        }
        if shared.forward_bookmarks && !shared.default_bookmark {
            if let Some(raw) = self.bookmarks.get() {
                if let Ok(value) = HeaderValue::from_str(&raw) {
                    headers.insert(BOOKMARK_HEADER, value);
                }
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
        headers
    }

    async fn send(&self, call: Call<'_>, accept: &'static str) -> SdkResult<Reply> {
        let mut headers = self.headers_for(&call, accept);
        let mut url = String::with_capacity(self.shared.base_url.len() + call.path.len() + 16);
        url.push_str(&self.shared.base_url);
        url.push_str(&call.path);
        append_query(&mut url, &call.query);
        let response = match &self.shared.backend {
            Backend::Reqwest(client) => {
                let mut builder = client.request(call.method, url);
                match call.body {
                    Body::None => {}
                    Body::Json(bytes) => {
                        headers.insert(CONTENT_TYPE, HeaderValue::from_static(JSON_MEDIA_TYPE));
                        builder = builder.body(bytes);
                    }
                    Body::Raw { data, content_type } => {
                        headers.insert(CONTENT_TYPE, content_header(&content_type)?);
                        builder = builder.body(data);
                    }
                }
                Reply::Http(builder.headers(headers).send().await.map_err(|e| SdkError::from_reqwest(&e))?)
            }
            Backend::Custom(handler) => {
                let (body, content_type) = buffered(call.body)?;
                if let Some(value) = content_type {
                    headers.insert(CONTENT_TYPE, value);
                }
                Reply::Custom(handler.send(HttpRequest { method: call.method, url, headers, body }).await?)
            }
        };
        if let Some(raw) = response.headers().get(BOOKMARK_HEADER).and_then(|v| v.to_str().ok()) {
            self.bookmarks.observe(raw);
        }
        Ok(response)
    }

    pub(crate) async fn json<T: DeserializeOwned>(&self, call: Call<'_>) -> SdkResult<T> {
        let timeout = self.resolve_timeout(call.options);
        with_timeout(timeout, async move {
            let response = self.send(call, JSON_MEDIA_TYPE).await?;
            let status = response.status();
            let headers_on_error = if status.is_success() { None } else { Some(response.headers().clone()) };
            let bytes = read_body(response).await?;
            match headers_on_error {
                Some(headers) => Err(http_error(status, &headers, &bytes)),
                None => parse_json_body(&bytes, status.as_u16()),
            }
        })
        .await
    }

    pub(crate) async fn json_with_headers<T: DeserializeOwned>(&self, call: Call<'_>) -> SdkResult<JsonWithHeaders<T>> {
        let timeout = self.resolve_timeout(call.options);
        with_timeout(timeout, async move {
            let response = self.send(call, JSON_MEDIA_TYPE).await?;
            let status = response.status();
            let headers = response.headers().clone();
            let bytes = read_body(response).await?;
            if !status.is_success() {
                return Err(http_error(status, &headers, &bytes));
            }
            let data = parse_json_body(&bytes, status.as_u16())?;
            Ok(JsonWithHeaders { data, headers, status: status.as_u16() })
        })
        .await
    }

    pub(crate) async fn stream(&self, call: Call<'_>) -> SdkResult<Reply> {
        let timeout = self.resolve_timeout(call.options);
        let accept = call.accept.unwrap_or(ANY_MEDIA_TYPE);
        let allow = call.allow_status;
        let response = with_timeout(timeout, self.send(call, accept)).await?;
        let status = response.status();
        if status.is_success() || allow.contains(&status.as_u16()) {
            return Ok(response);
        }
        error_from_response(status, response, timeout).await
    }
}

async fn error_from_response<T>(status: StatusCode, response: Reply, timeout: Option<Duration>) -> SdkResult<T> {
    let headers = response.headers().clone();
    let bytes = with_timeout(timeout, read_body(response)).await?;
    Err(http_error(status, &headers, &bytes))
}
