use bytes::Bytes;
use futures_util::StreamExt;
use serde_json::Value;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use crate::client::{ClientOptions, TerraScaleClient};
use crate::error::TOKEN_UNAVAILABLE;
use crate::handler::{HandlerFuture, HeaderMap, HttpRequest, HttpResponse, StatusCode};
use crate::live::{LiveCacheOptions, LiveQueryCache, LiveSessionOptions};
use crate::realtime::SubscribeOptions;
use crate::token::{TokenFuture, TokenRequest};

const DOC: &str = r#"{"id":"x","createdAt":"c","updatedAt":"u","data":{"a":1}}"#;

fn client(options: ClientOptions) -> TerraScaleClient {
    TerraScaleClient::new(ClientOptions { max_attempts: 1, ..options }).unwrap()
}

#[tokio::test]
async fn panicking_token_provider_fails_one_call_and_recovers() {
    let calls = Arc::new(AtomicUsize::new(0));
    let counter = Arc::clone(&calls);
    let provider = move |_: TokenRequest| -> TokenFuture {
        let call = counter.fetch_add(1, Ordering::SeqCst);
        Box::pin(async move {
            assert!(call > 0, "provider failure");
            Ok(Some(String::from("tok")))
        })
    };
    let seen = Arc::new(Mutex::new(Vec::new()));
    let log = Arc::clone(&seen);
    let handler = move |request: HttpRequest| -> HandlerFuture {
        log.lock().unwrap().push(request.headers.get("authorization").and_then(|v| v.to_str().ok()).map(str::to_owned));
        Box::pin(async move { Ok(HttpResponse::from_bytes(StatusCode::OK, HeaderMap::new(), DOC)) })
    };
    let client = client(ClientOptions::new("http://fixture.invalid").token_provider(provider).handler(handler));
    let todos = client.db("main").collection::<Value>("todos");

    let error = todos.get("x", None).await.unwrap_err();
    assert_eq!(error.code, TOKEN_UNAVAILABLE);
    assert!(error.is_retryable());
    assert!(seen.lock().unwrap().is_empty());

    assert_eq!(todos.get("x", None).await.unwrap().id, "x");
    assert_eq!(todos.get("x", None).await.unwrap().id, "x");
    assert_eq!(calls.load(Ordering::SeqCst), 3);
    assert_eq!(seen.lock().unwrap().first().cloned().flatten().as_deref(), Some("Bearer tok"));
}

#[tokio::test]
async fn panicking_handler_and_response_body_become_errors() {
    let calls = Arc::new(AtomicUsize::new(0));
    let counter = Arc::clone(&calls);
    let handler = move |_: HttpRequest| -> HandlerFuture {
        let call = counter.fetch_add(1, Ordering::SeqCst);
        assert!(call != 0 && call != 2, "handler failure");
        Box::pin(async move {
            if call == 1 {
                let body = futures_util::stream::iter([false, true]).map(|fail| {
                    assert!(!fail, "body failure");
                    Ok(Bytes::from_static(b"{"))
                });
                return Ok(HttpResponse::from_stream(StatusCode::OK, HeaderMap::new(), body));
            }
            Ok(HttpResponse::from_bytes(StatusCode::OK, HeaderMap::new(), DOC))
        })
    };
    let client = client(ClientOptions::new("http://fixture.invalid").api_key("k").handler(handler));
    let todos = client.db("main").collection::<Value>("todos");

    for _ in 0..2 {
        let error = todos.get("x", None).await.unwrap_err();
        assert_eq!(error.code, "callback_panicked");
        assert!(error.is_retryable());
        assert!(!error.is_outcome_unknown());
    }
    let error = todos.insert(&serde_json::json!({ "a": 1 }), None).await.unwrap_err();
    assert_eq!(error.code, "callback_panicked");
    assert!(!error.is_retryable());
    assert!(error.is_outcome_unknown());
    assert_eq!(todos.get("x", None).await.unwrap().id, "x");
}

#[tokio::test(start_paused = true)]
async fn panicking_invalidate_listener_does_not_stop_the_others() {
    let client = TerraScaleClient::new(ClientOptions::new("http://127.0.0.1:9")).unwrap();
    let session = LiveSessionOptions { debounce: Duration::from_secs(3600), ..LiveSessionOptions::default() };
    let cache = LiveQueryCache::new(client.db("main"), LiveCacheOptions { session, ..LiveCacheOptions::default() });
    let heard = Arc::new(AtomicUsize::new(0));
    let count = Arc::clone(&heard);
    let _failing = cache.on_invalidate("todos", || panic!("listener failure"));
    let _counting = cache.on_invalidate("todos", move || {
        count.fetch_add(1, Ordering::SeqCst);
    });
    cache.invalidate_collection("todos");
    cache.invalidate_collection("todos");
    assert_eq!(heard.load(Ordering::SeqCst), 2);
}

#[test]
fn debug_never_prints_header_values_or_request_bodies() {
    let secret = "ts_sess_SUPERSECRET_TOKEN_987654";
    let mut headers = HeaderMap::new();
    headers.insert("authorization", format!("Bearer {secret}").parse().unwrap());
    headers.insert("set-cookie", format!("ts_session={secret}").parse().unwrap());
    let request = HttpRequest {
        method: reqwest::Method::POST,
        url: String::from("http://fixture.invalid/auth/login"),
        headers: headers.clone(),
        body: Bytes::from(format!(r#"{{"password":"{secret}"}}"#)),
    };
    let response = HttpResponse::from_bytes(StatusCode::OK, headers.clone(), "");
    let subscribe = SubscribeOptions { headers: headers.clone(), ..SubscribeOptions::default() };
    let live = LiveSessionOptions { headers: headers.clone(), ..LiveSessionOptions::default() };
    let cache = LiveCacheOptions { session: live.clone(), ..LiveCacheOptions::default() };
    for formatted in [format!("{request:?}"), format!("{response:?}"), format!("{subscribe:?}"), format!("{live:?}"), format!("{cache:?}")] {
        assert!(!formatted.contains(secret), "credential leaked in Debug: {formatted}");
        assert!(formatted.contains("authorization"), "header names stay visible: {formatted}");
    }
}
