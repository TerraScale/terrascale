use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Arc;
use terrascale_sdk::handler::{
    Bytes, HandlerFuture, HeaderMap, HeaderValue, HttpRequest, HttpResponse, StatusCode,
};
use terrascale_sdk::SdkResult;

pub type Route = fn(&str, &str) -> bool;

pub struct FixtureHandler {
    route: Route,
    body: Bytes,
    chunk: usize,
    served: AtomicUsize,
}

fn chunks(body: Bytes, size: usize) -> impl futures_util::Stream<Item = SdkResult<Bytes>> {
    let step = size.max(1);
    let total = body.len();
    futures_util::stream::iter((0..total).step_by(step).map(move |start| {
        let end = (start + step).min(total);
        Ok(body.slice(start..end))
    }))
}

impl FixtureHandler {
    pub fn new(route: Route, body: Bytes, chunk: usize) -> Arc<Self> {
        Arc::new(Self {
            route,
            body,
            chunk,
            served: AtomicUsize::new(0),
        })
    }

    pub fn respond(&self, request: &HttpRequest) -> HttpResponse {
        if !(self.route)(request.method.as_str(), request.path()) {
            let mut headers = HeaderMap::new();
            headers.insert("content-type", HeaderValue::from_static("application/json"));
            return HttpResponse::from_bytes(
                StatusCode::NOT_FOUND,
                headers,
                r#"{"code":"not_found","message":"fixture route"}"#,
            );
        }
        let mut headers = HeaderMap::new();
        headers.insert("content-type", HeaderValue::from_static("text/event-stream"));
        headers.insert("cache-control", HeaderValue::from_static("no-store"));
        if self.served.fetch_add(1, Ordering::SeqCst) == 0 {
            return HttpResponse::from_stream(
                StatusCode::OK,
                headers,
                chunks(self.body.clone(), self.chunk),
            );
        }
        HttpResponse::from_stream(StatusCode::OK, headers, futures_util::stream::pending())
    }
}

pub fn handler(fixture: Arc<FixtureHandler>) -> impl Fn(HttpRequest) -> HandlerFuture {
    move |request: HttpRequest| {
        let response = fixture.respond(&request);
        Box::pin(async move { Ok(response) }) as HandlerFuture
    }
}
