use serde_json::{json, Value};
use std::time::Duration;

use crate::error::{ErrorKind, SdkError};
use crate::realtime::{backoff, overflow_reason, parse_event_id, termination, termination_error, to_change_event, SubscriptionEvent};
use crate::sse::ServerSentEvent;

fn sse(event: &str, id: Option<&str>, data: &str) -> ServerSentEvent {
    ServerSentEvent { id: id.map(str::to_owned), event: event.to_owned(), data: data.to_owned(), retry: None }
}

#[test]
fn change_event_keeps_exact_hlc_and_decodes_document() {
    let data = r#"{"seq":7,"hlc":18446744073709551615123,"opId":"o","originNode":"n","database":"d","collection":"c","documentId":"x","document":{"a":1},"timestamp":"t"}"#;
    let event = to_change_event::<Value>(&sse("create", Some("12"), data), None).unwrap();
    assert_eq!(event.hlc, "18446744073709551615123");
    assert_eq!(event.seq, 7);
    assert_eq!(event.event_type, "create");
    assert_eq!(event.document, Some(json!({"a": 1})));
    let fallback = to_change_event::<Value>(&sse("message", None, r#"{"eventType":"update","document":"bad"}"#), Some("9:44"));
    let fallback = fallback.unwrap();
    assert_eq!((fallback.event_type.as_str(), fallback.seq, fallback.hlc.as_str()), ("update", 9, "44"));
    #[derive(serde::Deserialize, Debug)]
    struct Strict {
        _a: i64,
    }
    let failed = to_change_event::<Strict>(&sse("create", None, r#"{"document":{"a":"x"}}"#), None).unwrap();
    assert!(failed.document.is_none());
    assert!(failed.document_error.is_some());
}

#[test]
fn overflow_carries_server_reason() {
    assert_eq!(overflow_reason(&sse("overflow", Some("1"), r#"{"lastEventId":"n:0:5:9","reason":"catchup_unavailable"}"#)).as_deref(), Some("catchup_unavailable"));
    assert_eq!(overflow_reason(&sse("overflow", None, "")).as_deref(), Some("overflow"));
    assert!(overflow_reason(&sse("insert", None, "{}")).is_none());
}

#[test]
fn event_ids_parse_node_epoch_seq_hlc() {
    let parsed = parse_event_id("node:a:2:15:99").unwrap();
    assert_eq!(parsed.node_id.as_deref(), Some("node:a"));
    assert_eq!(parsed.restore_epoch, Some(2));
    assert_eq!((parsed.seq.as_str(), parsed.hlc.as_deref()), ("15", Some("99")));
    assert!(parse_event_id("a:1:2").is_none());
    assert!(parse_event_id("x").is_none());
    assert_eq!(parse_event_id("5").unwrap().seq, "5");
}

#[test]
fn terminations_map_to_errors() {
    let revoked = termination(&sse("revoked", None, r#"{"reason":"token_revoked"}"#)).unwrap();
    let error = termination_error(&revoked, "subscription");
    assert_eq!((error.status, error.code.as_str()), (Some(401), "token_revoked"));
    let shutdown = termination(&sse("shutdown", None, "")).unwrap();
    let error = termination_error(&shutdown, "subscription");
    assert_eq!((error.kind, error.code.as_str()), (ErrorKind::Network, "server_shutting_down"));
    assert!(error.is_retryable());
    assert!(termination(&sse("live", None, "{}")).is_none());
}

#[test]
fn backoff_doubles_caps_and_honors_retry_after() {
    let base = Duration::from_millis(100);
    let max = Duration::from_secs(1);
    assert_eq!(backoff(None, 0, base, max), base);
    assert_eq!(backoff(None, 3, base, max), Duration::from_millis(800));
    assert_eq!(backoff(None, 40, base, max), max);
    let limited = SdkError::new(ErrorKind::Http, "rate_limited", "x", Some(429)).with_retry_after(Some(30));
    assert_eq!(backoff(Some(&limited), 0, base, Duration::from_secs(60)), Duration::from_secs(30));
}

#[tokio::test]
async fn custom_handler_serves_json_and_event_streams() {
    use crate::handler::{Bytes, HandlerFuture, HeaderMap, HttpRequest, HttpResponse, StatusCode};
    let handler = |request: HttpRequest| -> HandlerFuture {
        let path = request.path().to_owned();
        let auth = request.headers.get("authorization").and_then(|v| v.to_str().ok()).map(str::to_owned);
        Box::pin(async move {
            assert_eq!(auth.as_deref(), Some("Bearer k"));
            if path.ends_with("/events") {
                let chunks = [Ok(Bytes::from_static(b"id: 3:9\nevent: insert\nda")), Ok(Bytes::from_static(b"ta: {\"documentId\":\"x\",\"document\":{\"a\":1}}\n\n"))];
                return Ok(HttpResponse::from_stream(StatusCode::OK, HeaderMap::new(), futures_util::stream::iter(chunks)));
            }
            let mut headers = HeaderMap::new();
            headers.insert("x-terrascale-bookmark", "n:1:5".parse().unwrap());
            Ok(HttpResponse::from_bytes(StatusCode::OK, headers, r#"{"id":"x","createdAt":"c","updatedAt":"u","data":{"a":2}}"#))
        })
    };
    let client = crate::client::TerraScaleClient::new(crate::client::ClientOptions::new("http://fixture.invalid").api_key("k").handler(handler)).unwrap();
    let db = client.db_for_project("p", "d");
    let col = db.collection::<Value>("c");
    let doc = col.get("x", None).await.unwrap();
    assert_eq!(doc.data, json!({"a": 2}));
    assert_eq!(client.bookmark().as_deref(), Some("n:1:5"));
    let options = crate::realtime::SubscribeOptions { reconnect: false, idle_timeout: None, ..Default::default() };
    let mut subscription = col.subscribe(options).unwrap();
    let Some(SubscriptionEvent::Change(event)) = subscription.next().await else {
        panic!("expected a change event");
    };
    assert_eq!((event.event_type.as_str(), event.seq, event.hlc.as_str()), ("insert", 3, "9"));
    assert_eq!(event.document, Some(json!({"a": 1})));
    assert!(subscription.next().await.is_none());
    assert_eq!(subscription.error().map(|e| e.code.as_str()), Some("stream_ended"));
}
