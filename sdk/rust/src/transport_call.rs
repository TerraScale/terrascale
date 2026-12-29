use reqwest::header::{HeaderMap, HeaderName, HeaderValue};
use reqwest::Method;
use serde::Serialize;
use std::time::Duration;

use crate::error::{SdkError, SdkResult};
use crate::pagination::PageOptions;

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
    pub upgrade: bool,
    pub grace: Duration,
    pub use_files_url: bool,
    pub use_read_token: bool,
    pub project_id: Option<String>,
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
            upgrade: false,
            grace: Duration::ZERO,
            use_files_url: false,
            use_read_token: false,
            project_id: None,
        }
    }

    pub fn get(path: String, options: Option<&'a RequestOptions>) -> Self {
        Self::new(Method::GET, path, options)
    }

    pub fn post(path: String, options: Option<&'a RequestOptions>) -> Self {
        Self::new(Method::POST, path, options)
    }

    pub fn patch(path: String, options: Option<&'a RequestOptions>) -> Self {
        Self::new(Method::PATCH, path, options)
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

    pub fn upgrade(mut self) -> Self {
        self.upgrade = true;
        self
    }

    pub fn grace(mut self, grace: Duration) -> Self {
        self.grace = grace;
        self
    }

    pub fn files(mut self) -> Self {
        self.use_files_url = true;
        self
    }

    pub fn edge_read(mut self, project_id: Option<&str>) -> Self {
        self.use_read_token = true;
        self.project_id = project_id.filter(|p| !p.is_empty()).map(str::to_owned);
        self
    }

    pub fn query(mut self, key: &'static str, value: Option<String>) -> Self {
        if value.is_some() {
            self.query.push((key, value));
        }
        self
    }

    pub fn queries(mut self, pairs: Vec<(&'static str, Option<String>)>) -> Self {
        for (key, value) in pairs {
            if value.is_some() {
                self.query.push((key, value));
            }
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
