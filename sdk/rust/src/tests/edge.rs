use futures_util::StreamExt;
use serde_json::Value;
use std::sync::{Arc, Mutex};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use crate::client::{ClientOptions, TerraScaleClient};
use crate::error::{UPSTREAM_TIMEOUT, UNKNOWN_REGION};
use crate::handler::{Bytes, HandlerFuture, HeaderMap, HeaderValue, HttpRequest, HttpResponse, Method, StatusCode};
use crate::http_error::http_error;
use crate::live::{LiveQueryOptions, LiveSessionOptions};
use crate::token::{TokenFuture, TokenRequest};

const DOC: &str = r#"{"id":"a","createdAt":"c","updatedAt":"u","data":{}}"#;

#[derive(Default)]
struct Edge {
    seen: Mutex<Vec<(Method, String, Option<String>)>>,
    reply: Mutex<Option<String>>,
}

impl Edge {
    fn reply(&self, value: &str) {
        *self.reply.lock().unwrap() = Some(value.to_owned());
    }

    fn last(&self) -> (Method, String, Option<String>) {
        self.seen.lock().unwrap().last().cloned().unwrap()
    }
}

fn now() -> u64 {
    SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_secs()
}

fn edge_client(edge: Arc<Edge>) -> TerraScaleClient {
    let handler = move |request: HttpRequest| -> HandlerFuture {
        let sent = request.headers.get("x-terrascale-affinity").map(|v| v.to_str().unwrap().to_owned());
        edge.seen.lock().unwrap().push((request.method.clone(), request.path().to_owned(), sent));
        let mut headers = HeaderMap::new();
        if let Some(value) = edge.reply.lock().unwrap().clone() {
            headers.insert("x-terrascale-affinity", HeaderValue::from_str(&value).unwrap());
        }
        if request.path().ends_with("/live") {
            headers.insert("content-type", HeaderValue::from_static("text/event-stream"));
            let body = futures_util::stream::pending::<crate::error::SdkResult<Bytes>>().boxed();
            return Box::pin(async move { Ok(HttpResponse::from_stream(StatusCode::OK, headers, body)) });
        }
        Box::pin(async move { Ok(HttpResponse::from_bytes(StatusCode::OK, headers, DOC)) })
    };
    TerraScaleClient::new(ClientOptions::new("http://edge.invalid").handler(handler)).unwrap()
}

#[tokio::test]
async fn affinity_is_kept_from_unsafe_responses_echoed_on_every_request_and_dropped_at_expiry() {
    let edge = Arc::new(Edge::default());
    let client = edge_client(edge.clone());
    let todos = client.db("main").collection::<Value>("todos");
    let value = format!("gru.{}", now() + 600);
    edge.reply(&value);
    todos.get("a", None).await.unwrap();
    assert_eq!(client.affinity(), None);
    todos.insert(&serde_json::json!({}), None).await.unwrap();
    assert_eq!(client.affinity().as_deref(), Some(value.as_str()));
    for malformed in ["gru", "gru.", "gru.12x", ".99999999999", "gru.-5"] {
        edge.reply(malformed);
        todos.insert(&serde_json::json!({}), None).await.unwrap();
        assert_eq!(client.affinity().as_deref(), Some(value.as_str()), "{malformed} replaced the stored value");
    }
    *edge.reply.lock().unwrap() = None;
    todos.get("a", None).await.unwrap();
    assert_eq!(edge.last(), (Method::GET, String::from("/databases/main/collections/todos/documents/a"), Some(value.clone())));
    let _ = todos.delete("a", None).await;
    assert_eq!(edge.last().2.as_deref(), Some(value.as_str()));
    let derived = client.with_token(Some("other")).unwrap();
    assert_eq!(derived.affinity().as_deref(), Some(value.as_str()));
    let session = client.db("main").live(LiveSessionOptions { debounce: Duration::ZERO, ..LiveSessionOptions::default() });
    let _query = session.query::<Value>("todos", LiveQueryOptions::default());
    tokio::time::timeout(Duration::from_secs(5), async {
        while !edge.seen.lock().unwrap().iter().any(|(_, path, _)| path.ends_with("/live")) {
            tokio::time::sleep(Duration::from_millis(5)).await;
        }
    })
    .await
    .unwrap();
    let live = edge.seen.lock().unwrap().iter().find(|(_, path, _)| path.ends_with("/live")).cloned().unwrap();
    assert_eq!((live.0, live.2), (Method::POST, Some(value.clone())));
    session.close();
    for older in [format!("fra.{}", now()), format!("fra.{}", now() - 10), format!("fra.{}", now() + 300)] {
        edge.reply(&older);
        todos.insert(&serde_json::json!({}), None).await.unwrap();
        assert_eq!(client.affinity().as_deref(), Some(value.as_str()), "{older} replaced a later expiry");
    }
    let later = format!("ams.{}", now() + 600);
    edge.reply(&later);
    todos.insert(&serde_json::json!({}), None).await.unwrap();
    assert_eq!(client.affinity().as_deref(), Some(later.as_str()));
    *edge.reply.lock().unwrap() = None;
    todos.get("a", None).await.unwrap();
    assert_eq!(edge.last().2.as_deref(), Some(later.as_str()));
}

#[test]
fn an_expired_affinity_is_dropped_and_never_stored() {
    let tracker = crate::bookmark::BookmarkTracker::default();
    assert!(!tracker.observe_affinity(&format!("gru.{}", now())));
    assert_eq!(tracker.affinity(), None);
    let soon = now() + 1;
    assert!(tracker.observe_affinity(&format!("gru.{soon}")));
    while now() < soon {
        std::thread::sleep(Duration::from_millis(20));
    }
    assert_eq!(tracker.affinity(), None);
    assert!(tracker.observe_affinity(&format!("fra.{}", now() + 60)));
}

#[test]
fn edge_errors_expose_code_region_and_failover() {
    let mut headers = HeaderMap::new();
    headers.insert("retry-after", HeaderValue::from_static("2"));
    headers.insert("x-terrascale-failover", HeaderValue::from_static("gru, fra"));
    headers.insert("x-terrascale-region", HeaderValue::from_static("sjc"));
    let body = br#"{"error":{"code":"upstream_timeout","message":"The write may or may not have been applied.","fix":"Read back."}}"#;
    let error = http_error(StatusCode::GATEWAY_TIMEOUT, &headers, body).classify(false);
    assert_eq!((error.code.as_str(), error.message.as_str()), (UPSTREAM_TIMEOUT, "The write may or may not have been applied."));
    assert_eq!((error.region(), error.failover()), (Some("sjc"), Some(&[String::from("gru"), String::from("fra")][..])));
    assert_eq!(error.retry_after_seconds, Some(2));
    assert!(error.is_outcome_unknown() && !error.is_retryable());
    assert!(http_error(StatusCode::GATEWAY_TIMEOUT, &headers, body).classify(true).is_retryable());
    let unknown = http_error(StatusCode::BAD_REQUEST, &HeaderMap::new(), br#"{"error":{"code":"unknown_region","message":"no"}}"#).classify(true);
    assert_eq!((unknown.code.as_str(), unknown.region(), unknown.failover(), unknown.is_retryable()), (UNKNOWN_REGION, None, None, false));
}

#[tokio::test]
async fn pin_fallback_retries_idempotent_and_connect_failed_but_not_non_idempotent_500() {
    use std::collections::HashMap;
    use std::sync::atomic::{AtomicUsize, Ordering};
    use crate::error::SdkError;

    let urls: Arc<Mutex<Vec<(Method, String)>>> = Arc::new(Mutex::new(Vec::new()));
    let mode = Arc::new(AtomicUsize::new(0));
    let urls_cb = urls.clone();
    let mode_cb = mode.clone();
    let handler = move |request: HttpRequest| -> HandlerFuture {
        urls_cb.lock().unwrap().push((request.method.clone(), request.url.clone()));
        let current_mode = mode_cb.load(Ordering::SeqCst);
        Box::pin(async move {
            let mut headers = HeaderMap::new();
            headers.insert("x-terrascale-regions", HeaderValue::from_static("gru"));
            if request.url.starts_with("https://gru.terrascale.tech") {
                match current_mode {
                    1 => return Ok(HttpResponse::from_bytes(StatusCode::INTERNAL_SERVER_ERROR, HeaderMap::new(), r#"{"code":"server_error","message":"boom"}"#)),
                    2 => return Err(SdkError::connection_failed("refused")),
                    _ => {}
                }
            }
            Ok(HttpResponse::from_bytes(StatusCode::OK, headers, DOC))
        })
    };
    let mut region_urls = HashMap::new();
    region_urls.insert(String::from("gru"), String::from("https://gru.terrascale.tech"));
    let client = TerraScaleClient::new(
        ClientOptions::new("https://terrascale.tech")
            .region_urls(region_urls)
            .max_attempts(1)
            .handler(handler),
    )
    .unwrap();
    let todos = client.db("main").collection::<Value>("todos");

    todos.get("a", None).await.unwrap();
    mode.store(1, Ordering::SeqCst);
    let err = todos.insert(&serde_json::json!({}), None).await.unwrap_err();
    assert_eq!(err.status, Some(500));
    let seen = urls.lock().unwrap().clone();
    assert_eq!(seen.len(), 2);
    assert_eq!(seen[1].0, Method::POST);
    assert!(seen[1].1.starts_with("https://gru.terrascale.tech"));

    todos.get("a", None).await.unwrap();
    mode.store(2, Ordering::SeqCst);
    todos.insert(&serde_json::json!({}), None).await.unwrap();
    let seen = urls.lock().unwrap().clone();
    assert_eq!(seen.len(), 5);
    assert!(seen[3].1.starts_with("https://gru.terrascale.tech"));
    assert!(seen[4].1.starts_with("https://terrascale.tech"));

    mode.store(1, Ordering::SeqCst);
    todos.get("a", None).await.unwrap();
    let seen = urls.lock().unwrap().clone();
    assert_eq!(seen.len(), 7);
    assert!(seen[5].1.starts_with("https://gru.terrascale.tech"));
    assert!(seen[6].1.starts_with("https://terrascale.tech"));
}

#[test]
fn region_hint_cache_eviction_does_not_evict_fresh_entries() {
    use std::collections::HashMap;
    use crate::region_hint::RegionHintCache;

    let mut urls = HashMap::new();
    urls.insert(String::from("gru"), String::from("https://gru.example.com"));
    let cache = RegionHintCache::new("https://example.com", &urls);
    for _ in 0..2000 {
        cache.observe("/hot", "gru");
        cache.evict("/hot", "https://gru.example.com");
    }
    cache.observe("/hot", "gru");
    for i in 0..1023 {
        cache.observe(&format!("/db-{i}"), "gru");
    }
    assert_eq!(cache.get("/hot").as_deref(), Some("https://gru.example.com"));
    cache.observe("/db-overflow", "gru");
    assert_eq!(cache.get("/hot"), None);
    cache.observe("/hot", "gru");
    cache.observe("/db-overflow-2", "gru");
    assert_eq!(cache.get("/hot").as_deref(), Some("https://gru.example.com"));
}

#[tokio::test]
async fn in_flight_read_token_does_not_repopulate_cache_after_set_token() {
    use tokio::sync::Notify;

    let started = Arc::new(Notify::new());
    let release = Arc::new(Notify::new());
    let auths: Arc<Mutex<Vec<Option<String>>>> = Arc::new(Mutex::new(Vec::new()));
    let payload = format!(r#"{{"p":"proj1","s":"read","exp":{}}}"#, now() + 3600);
    let read_token = format!("v0.{}.sig", crate::live::wire::base64_url(payload.as_bytes()));

    let started_cb = started.clone();
    let release_cb = release.clone();
    let auths_cb = auths.clone();
    let read_token_cb = read_token.clone();
    let handler = move |request: HttpRequest| -> HandlerFuture {
        let auth = request.headers.get("authorization").and_then(|v| v.to_str().ok()).map(str::to_owned);
        let first = {
            let mut guard = auths_cb.lock().unwrap();
            guard.push(auth);
            guard.len() == 1
        };
        let started_cb = started_cb.clone();
        let release_cb = release_cb.clone();
        let read_token_cb = read_token_cb.clone();
        Box::pin(async move {
            let mut headers = HeaderMap::new();
            if first {
                started_cb.notify_one();
                release_cb.notified().await;
                headers.insert("x-terrascale-read-token", HeaderValue::from_str(&read_token_cb).unwrap());
            }
            Ok(HttpResponse::from_bytes(StatusCode::OK, headers, DOC))
        })
    };
    let client = TerraScaleClient::new(ClientOptions::new("http://edge.invalid").token("tok-1").handler(handler)).unwrap();
    let todos = client.db("main").collection::<Value>("todos");
    let inflight = tokio::spawn({
        let todos = todos.clone();
        async move { todos.get("a", None).await.unwrap() }
    });
    started.notified().await;
    client.set_token(Some("tok-2")).unwrap();
    release.notify_one();
    inflight.await.unwrap();
    todos.get("a", None).await.unwrap();
    let seen = auths.lock().unwrap().clone();
    assert_eq!(seen, vec![Some(String::from("Bearer tok-1")), Some(String::from("Bearer tok-2"))]);
}

#[tokio::test]
async fn a_read_token_is_used_only_for_the_user_it_was_issued_to() {
    let prefix = format!("v0.{}.", base64url(&format!(r#"{{"p":"p","s":"read","exp":{}}}"#, now() + 3600)));
    let user = Arc::new(Mutex::new(None::<String>));
    let sent = Arc::new(Mutex::new(Vec::<String>::new()));
    let current = user.clone();
    let provider = move |_: TokenRequest| -> TokenFuture {
        let token = current.lock().unwrap().clone();
        Box::pin(async move { Ok(token) })
    };
    let (seen, issued) = (sent.clone(), prefix.clone());
    let handler = move |request: HttpRequest| -> HandlerFuture {
        let auth = request.headers.get("authorization").map_or("", |v| v.to_str().unwrap()).replace("Bearer ", "");
        let mut headers = HeaderMap::new();
        if !auth.is_empty() && !auth.starts_with("v0.") {
            headers.insert("x-terrascale-read-token", HeaderValue::from_str(&format!("{issued}{auth}")).unwrap());
        }
        seen.lock().unwrap().push(auth.replace(&issued, "read:"));
        Box::pin(async move { Ok(HttpResponse::from_bytes(StatusCode::OK, headers, DOC)) })
    };
    let client = TerraScaleClient::new(ClientOptions::new("http://edge.invalid").token_provider(provider).handler(handler)).unwrap();
    let todos = client.db("main").collection::<Value>("todos");
    for next in [Some("ana"), Some("ana"), Some("bob"), Some("bob"), None] {
        *user.lock().unwrap() = next.map(str::to_owned);
        todos.get("a", None).await.unwrap();
    }
    assert_eq!(*sent.lock().unwrap(), ["ana", "read:ana", "bob", "read:bob", ""]);
}

fn base64url(text: &str) -> String {
    const ALPHABET: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
    let mut out = String::new();
    for chunk in text.as_bytes().chunks(3) {
        let bits = chunk.iter().fold(0_u32, |all, byte| (all << 8) | u32::from(*byte)) << (8 * (3 - chunk.len()));
        for index in 0..=chunk.len() {
            out.push(char::from(ALPHABET[(bits >> (18 - 6 * index)) as usize & 63]));
        }
    }
    out
}
