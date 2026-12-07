use bytes::BytesMut;
use futures_core::Stream;
use futures_util::{FutureExt, StreamExt};
use reqwest::Response;
use std::fmt;
use std::future::Future;
use std::panic::AssertUnwindSafe;
use std::pin::Pin;
use std::sync::Arc;

use crate::error::{SdkError, SdkResult};
use crate::redact::Headers;

pub use bytes::Bytes;
pub use reqwest::header::{HeaderMap, HeaderName, HeaderValue};
pub use reqwest::{Method, StatusCode};

pub type ResponseBody = Pin<Box<dyn Stream<Item = SdkResult<Bytes>> + Send>>;
pub type HandlerFuture = Pin<Box<dyn Future<Output = SdkResult<HttpResponse>> + Send>>;

#[derive(Clone)]
pub struct HttpRequest {
    pub method: Method,
    pub url: String,
    pub headers: HeaderMap,
    pub body: Bytes,
}

impl fmt::Debug for HttpRequest {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("HttpRequest")
            .field("method", &self.method)
            .field("url", &self.url)
            .field("headers", &Headers(&self.headers))
            .field("body_len", &self.body.len())
            .finish_non_exhaustive()
    }
}

impl HttpRequest {
    pub fn path(&self) -> &str {
        let after_scheme = self.url.find("://").map_or(0, |index| index + 3);
        let rest = self.url.get(after_scheme..).unwrap_or_default();
        let path = rest.find('/').and_then(|index| rest.get(index..)).unwrap_or("/");
        path.split(['?', '#']).next().unwrap_or(path)
    }
}

pub struct HttpResponse {
    pub status: StatusCode,
    pub headers: HeaderMap,
    pub body: ResponseBody,
}

impl fmt::Debug for HttpResponse {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("HttpResponse").field("status", &self.status).field("headers", &Headers(&self.headers)).finish_non_exhaustive()
    }
}

impl HttpResponse {
    pub fn from_stream<S>(status: StatusCode, headers: HeaderMap, body: S) -> Self
    where
        S: Stream<Item = SdkResult<Bytes>> + Send + 'static,
    {
        Self { status, headers, body: Box::pin(body) }
    }

    pub fn from_bytes(status: StatusCode, headers: HeaderMap, body: impl Into<Bytes>) -> Self {
        let bytes: Bytes = body.into();
        let chunks = if bytes.is_empty() { None } else { Some(Ok(bytes)) };
        Self::from_stream(status, headers, futures_util::stream::iter(chunks))
    }
}

pub trait HttpHandler: Send + Sync + 'static {
    fn send(&self, request: HttpRequest) -> HandlerFuture;
}

impl<F> HttpHandler for F
where
    F: Fn(HttpRequest) -> HandlerFuture + Send + Sync + 'static,
{
    fn send(&self, request: HttpRequest) -> HandlerFuture {
        self(request)
    }
}

pub(crate) async fn contained(handler: &Arc<dyn HttpHandler>, request: HttpRequest) -> SdkResult<HttpResponse> {
    let response = match AssertUnwindSafe(async { handler.send(request).await }).catch_unwind().await {
        Ok(response) => response?,
        Err(_) => return Err(SdkError::callback_panicked("custom HTTP handler")),
    };
    let body = AssertUnwindSafe(response.body).catch_unwind().map(|chunk| match chunk {
        Ok(chunk) => chunk,
        Err(_) => Err(SdkError::callback_panicked("custom HTTP handler response body")),
    });
    Ok(HttpResponse { status: response.status, headers: response.headers, body: Box::pin(body) })
}

#[derive(Clone)]
pub(crate) enum Backend {
    Reqwest(reqwest::Client),
    Custom(Arc<dyn HttpHandler>),
}

impl fmt::Debug for Backend {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Reqwest(client) => f.debug_tuple("Reqwest").field(client).finish(),
            Self::Custom(_) => f.write_str("Custom(HttpHandler)"),
        }
    }
}

pub(crate) enum Reply {
    Http(Response),
    Custom(HttpResponse),
}

impl fmt::Debug for Reply {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Reply").field("status", &self.status()).field("headers", &Headers(self.headers())).finish_non_exhaustive()
    }
}

impl Reply {
    pub fn status(&self) -> StatusCode {
        match self {
            Self::Http(response) => response.status(),
            Self::Custom(response) => response.status,
        }
    }

    pub fn headers(&self) -> &HeaderMap {
        match self {
            Self::Http(response) => response.headers(),
            Self::Custom(response) => &response.headers,
        }
    }

    pub async fn bytes(self) -> SdkResult<Bytes> {
        match self {
            Self::Http(response) => response.bytes().await.map_err(|e| SdkError::from_reqwest(&e)),
            Self::Custom(response) => collect(response.body).await,
        }
    }

    pub fn into_body(self) -> ResponseBody {
        match self {
            Self::Http(response) => Box::pin(response.bytes_stream().map(|chunk| chunk.map_err(|e| SdkError::from_reqwest(&e)))),
            Self::Custom(response) => response.body,
        }
    }
}

async fn collect(mut body: ResponseBody) -> SdkResult<Bytes> {
    let Some(first) = body.next().await.transpose()? else {
        return Ok(Bytes::new());
    };
    let Some(second) = body.next().await.transpose()? else {
        return Ok(first);
    };
    let mut buffer = BytesMut::with_capacity(first.len() + second.len());
    buffer.extend_from_slice(&first);
    buffer.extend_from_slice(&second);
    while let Some(chunk) = body.next().await.transpose()? {
        buffer.extend_from_slice(&chunk);
    }
    Ok(buffer.freeze())
}
