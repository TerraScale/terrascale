use futures_util::StreamExt;
use serde_json::{json, Value};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;
use tokio::time::{timeout, Instant};

use super::server::live_frame;
use crate::client::{ClientOptions, TerraScaleClient};
use crate::handler::{Bytes, HandlerFuture, HeaderMap, HeaderValue, HttpRequest, HttpResponse, StatusCode};
use crate::live::{LiveQueryOptions, LiveSessionOptions, LiveStatus};
use crate::collection::MAX_BULK_INSERT_DOCUMENTS;
use crate::error::{ErrorKind, EVENT_TOO_LARGE};
use crate::filter::Filter;
use crate::realtime::{SubscribeOptions, SubscriptionEvent, MAX_BACKOFF};

const LIMIT: usize = crate::realtime::MIN_MAX_EVENT_BYTES;
const BASE: Duration = Duration::from_millis(100);
const CAP: Duration = Duration::from_millis(3200);
const IDLE: Duration = Duration::from_secs(10);
const OVERSIZED_OPENS: usize = 14;
const CHANGE: &str = "event: create\nid: 7\ndata: {\"seq\":7,\"documentId\":\"a\",\"document\":{}}\n\n";

#[derive(Default)]
struct Feed {
    opens: Mutex<Vec<Instant>>,
    normal: AtomicBool,
}

impl Feed {
    fn opens(&self) -> Vec<Instant> {
        self.opens.lock().unwrap().clone()
    }

    fn set_normal(&self, normal: bool) {
        self.normal.store(normal, Ordering::SeqCst);
    }
}

fn client(feed: Arc<Feed>, prefix: &str, normal: String) -> TerraScaleClient {
    let prefix = prefix.to_owned();
    let handler = move |_: HttpRequest| -> HandlerFuture {
        feed.opens.lock().unwrap().push(Instant::now());
        let text = if feed.normal.load(Ordering::SeqCst) { normal.clone() } else { format!("{prefix}event: live\ndata: {}\n\n", "x".repeat(LIMIT * 4)) };
        let chunks: Vec<_> = text.into_bytes().chunks(8192).map(|c| Ok(Bytes::copy_from_slice(c))).collect();
        let mut headers = HeaderMap::new();
        headers.insert("content-type", HeaderValue::from_static("text/event-stream"));
        let body = futures_util::stream::iter(chunks).chain(futures_util::stream::pending());
        Box::pin(async move { Ok(HttpResponse::from_stream(StatusCode::OK, headers, body)) })
    };
    TerraScaleClient::new(ClientOptions::new("http://fixture.invalid").handler(handler)).unwrap()
}

fn gaps(opens: &[Instant]) -> Vec<Duration> {
    opens.windows(2).map(|w| w[1] - w[0]).collect()
}

fn cap(attempt: usize, max: Duration) -> Duration {
    BASE.saturating_mul(1 << attempt.min(16)).min(max)
}

fn assert_backoff_grows(opens: &[Instant], max: Duration) {
    let gaps = gaps(opens);
    for (attempt, gap) in gaps.iter().enumerate() {
        assert!(*gap <= cap(attempt, max), "gap {attempt} was {gap:?}, above its cap {:?}", cap(attempt, max));
    }
    assert!(gaps.iter().skip(6).any(|gap| *gap > BASE * 4), "backoff never grew past the base: {gaps:?}");
}

fn assert_counter_reset(opens: &[Instant], normal: usize) {
    let gaps = gaps(opens.get(normal..).unwrap());
    assert!(gaps[0] >= IDLE && gaps[0] <= IDLE + BASE, "idle end did not reset the counter: {gaps:?}");
    assert!(gaps[1] <= BASE * 2 && gaps[2] <= BASE * 4, "counter did not restart from the base: {gaps:?}");
}

async fn wait_until(mut done: impl FnMut() -> bool) {
    for _ in 0..100_000 {
        if done() {
            return;
        }
        tokio::time::sleep(Duration::from_millis(5)).await;
    }
    panic!("condition never held");
}

#[tokio::test(start_paused = true)]
async fn live_connections_that_end_oversized_back_off_to_the_cap_even_after_applying_frames() {
    let feed = Arc::new(Feed::default());
    let frame = live_frame(json!({"w": {"e": 1, "n": "n1", "s": 1, "vv": {"n1": 1}}, "q": {"q1": {"reset": true, "total": null, "put": []}}}));
    let client = client(feed.clone(), &frame, frame.clone());
    let options = LiveSessionOptions {
        debounce: Duration::ZERO,
        reconnect_delay: BASE,
        max_reconnect_delay: CAP,
        idle_timeout: Some(IDLE),
        max_event_bytes: LIMIT,
        ..LiveSessionOptions::default()
    };
    let session = client.db("main").live(options);
    let todos = session.query::<Value>("todos", LiveQueryOptions::default());
    wait_until(|| feed.opens().len() >= OVERSIZED_OPENS).await;
    let error = session.error().unwrap();
    assert_eq!((session.status(), error.code.as_str()), (LiveStatus::Reconnecting, EVENT_TOO_LARGE));
    assert!(error.message.contains(&LIMIT.to_string()) && error.message.contains("max_event_bytes"));
    assert_backoff_grows(&feed.opens()[..OVERSIZED_OPENS], CAP);
    feed.set_normal(true);
    wait_until(|| todos.status() == LiveStatus::Live).await;
    assert!(session.error().is_none());
    let normal = feed.opens().len() - 1;
    feed.set_normal(false);
    wait_until(|| feed.opens().len() >= normal + 4).await;
    assert_counter_reset(&feed.opens(), normal);
    assert_eq!(session.error().unwrap().code, EVENT_TOO_LARGE);
}

#[tokio::test(start_paused = true)]
async fn oversized_change_events_back_off_and_an_applied_event_resets_the_counter() {
    let feed = Arc::new(Feed::default());
    let client = client(feed.clone(), "", String::from(CHANGE));
    let options = SubscribeOptions { reconnect_delay: BASE, idle_timeout: Some(IDLE), max_event_bytes: LIMIT, ..SubscribeOptions::default() };
    let mut subscription = client.db("main").subscribe::<Value>(options).unwrap();
    assert!(timeout(Duration::from_secs(600), subscription.next()).await.is_err());
    assert!(feed.opens().len() >= OVERSIZED_OPENS);
    assert_eq!(subscription.error().unwrap().code, EVENT_TOO_LARGE);
    assert!(!subscription.is_closed());
    assert_backoff_grows(&feed.opens(), MAX_BACKOFF);
    feed.set_normal(true);
    let event = subscription.next().await.unwrap();
    assert!(matches!(event, SubscriptionEvent::Change(change) if change.document_id == "a"));
    assert!(subscription.error().is_none());
    let normal = feed.opens().len() - 1;
    feed.set_normal(false);
    assert!(timeout(IDLE + Duration::from_secs(1), subscription.next()).await.is_err());
    assert_counter_reset(&feed.opens(), normal);
}

#[tokio::test(start_paused = true)]
async fn change_connections_that_apply_an_event_then_overflow_still_back_off() {
    let feed = Arc::new(Feed::default());
    let client = client(feed.clone(), CHANGE, String::from(CHANGE));
    let options = SubscribeOptions { reconnect_delay: BASE, idle_timeout: Some(IDLE), max_event_bytes: LIMIT, ..SubscribeOptions::default() };
    let mut subscription = client.db("main").subscribe::<Value>(options).unwrap();
    while feed.opens().len() < OVERSIZED_OPENS {
        assert!(matches!(subscription.next().await, Some(SubscriptionEvent::Change(_))));
        assert!(subscription.error().is_none());
    }
    assert_backoff_grows(&feed.opens(), MAX_BACKOFF);
    feed.set_normal(true);
    assert!(matches!(subscription.next().await, Some(SubscriptionEvent::Change(_))));
    let normal = feed.opens().len() - 1;
    feed.set_normal(false);
    while feed.opens().len() < normal + 4 {
        assert!(matches!(subscription.next().await, Some(SubscriptionEvent::Change(_))));
    }
    assert_counter_reset(&feed.opens(), normal);
}

#[test]
fn oversized_event_memory_stays_within_the_limit_plus_one_chunk() {
    let mut parser = crate::sse::SseParser::with_limit(LIMIT);
    let mut events = Vec::new();
    parser.push(b"data: ", &mut events);
    let chunk = [b'x'; 64];
    for _ in 0..=LIMIT / chunk.len() {
        parser.push(&chunk, &mut events);
        if parser.overflowed() {
            break;
        }
    }
    assert!(parser.overflowed() && events.is_empty());
}

#[tokio::test]
async fn event_limits_below_the_server_minimum_are_rejected_locally() {
    let feed = Arc::new(Feed::default());
    let client = client(feed.clone(), "", String::new());
    let options = SubscribeOptions { max_event_bytes: LIMIT - 1, ..SubscribeOptions::default() };
    let error = client.db("main").subscribe::<Value>(options).err().unwrap();
    assert_eq!((error.code.as_str(), error.kind), ("validation_error", ErrorKind::Invalid));
    assert!(error.message.contains("65536"));
    let session = client.db("main").live(LiveSessionOptions { debounce: Duration::ZERO, max_event_bytes: LIMIT - 1, ..LiveSessionOptions::default() });
    let todos = session.query::<Value>("todos", LiveQueryOptions::default());
    wait_until(|| todos.status() == LiveStatus::Error).await;
    assert_eq!(todos.get().error.as_ref().map(|e| e.code.as_str()), Some("validation_error"));
    assert!(feed.opens().is_empty());
}

#[tokio::test]
async fn bulk_writes_are_never_split() {
    let paths = Arc::new(Mutex::new(Vec::new()));
    let seen = paths.clone();
    let handler = move |request: HttpRequest| -> HandlerFuture {
        seen.lock().unwrap().push(request.path().to_owned());
        let body = r#"{"code":"validation_error","message":"The filter matches more than 1000 documents; narrow it and repeat."}"#;
        Box::pin(async move { Ok(HttpResponse::from_bytes(StatusCode::BAD_REQUEST, HeaderMap::new(), body)) })
    };
    let client = TerraScaleClient::new(ClientOptions::new("http://fixture.invalid").handler(handler)).unwrap();
    let todos = client.db("main").collection::<Value>("todos");
    let documents = vec![json!({"n": 1}); MAX_BULK_INSERT_DOCUMENTS + 1];
    let error = todos.bulk_insert(&documents, None).await.unwrap_err();
    assert_eq!((error.code.as_str(), error.kind), ("validation_error", ErrorKind::Invalid));
    assert!(error.message.contains("at most 10000") && error.message.contains("got 10001") && error.message.contains("each chunk's result"));
    assert!(paths.lock().unwrap().is_empty());
    let empty: Vec<Value> = Vec::new();
    let error = todos.bulk_insert(&empty, None).await.unwrap_err();
    assert_eq!((error.code.as_str(), error.message.as_str()), ("validation_error", "documents must contain between 1 and 10000 documents."));
    assert!(paths.lock().unwrap().is_empty());
    let filter = Filter::eq("done", true);
    for error in [todos.bulk_update(&filter, &json!({"done": false}), None).await.unwrap_err(), todos.bulk_delete(&filter, None).await.unwrap_err()] {
        assert_eq!((error.code.as_str(), error.status), ("validation_error", Some(400)));
        assert!(error.message.contains("more than 1000 documents"));
    }
    assert_eq!(paths.lock().unwrap().len(), 2);
}
