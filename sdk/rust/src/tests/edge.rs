use futures_util::StreamExt;
use serde_json::Value;
use std::sync::{Arc, Mutex};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use crate::client::{ClientOptions, TerraScaleClient};
use crate::error::{UPSTREAM_TIMEOUT, UNKNOWN_REGION};
use crate::handler::{Bytes, HandlerFuture, HeaderMap, HeaderValue, HttpRequest, HttpResponse, Method, StatusCode};
use crate::http_error::http_error;
use crate::live::{LiveQueryOptions, LiveSessionOptions};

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
