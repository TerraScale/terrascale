use serde_json::{json, Value};
use std::collections::HashMap;
use std::time::Duration;
use tokio::time::timeout;

use super::server::{live_frame, start};
use crate::client::{ClientOptions, TerraScaleClient};
use crate::error::EVENT_TOO_LARGE;
use crate::live::optimistic::{InsertPosition, LiveInsertOptions, LiveMutationStatus};
use crate::live::wire::{live_digest, parse_frame};
use crate::live::{LiveQueryOptions, LiveSessionOptions, LiveStatus};
use crate::realtime::to_change_event;
use crate::sse::ServerSentEvent;

const WAIT: Duration = Duration::from_secs(5);

fn digest(rows: &[(&str, &str)]) -> String {
    let order: Vec<String> = rows.iter().map(|(id, _)| (*id).to_owned()).collect();
    let hashes: HashMap<String, String> = rows.iter().map(|(id, h)| ((*id).to_owned(), (*h).to_owned())).collect();
    live_digest(None, &order, &hashes)
}

fn row(id: &str, hash: &str) -> Value {
    json!({"id": id, "h": hash, "createdAt": "c", "updatedAt": "u", "data": {"title": id}})
}

#[test]
fn cuts_decode_against_the_watermark_and_never_fail_the_frame() {
    let data = json!({
        "w": {"e": 3, "n": "n1", "s": 5, "vv": {"n1": 5, "n2": 7, "n3": 2}, "x": 1},
        "c": {"a": {"s": 9, "vv": {"n1": 4, "n2": 8, "n3": 0}, "later": true}, "b": {"s": 6, "e": 4}, "bad": {"s": "x"}, "odd": [1]},
        "sid": "S1",
        "future": {"anything": [1, 2]},
        "q": {}
    })
    .to_string();
    let frame = parse_frame(&data).unwrap();
    let a = frame.c.get("a").unwrap();
    assert_eq!((a.e, a.n.as_str(), a.s), (3, "n1", 9));
    assert_eq!(a.vv, HashMap::from([("n1".to_owned(), json!(9)), ("n2".to_owned(), json!(8))]));
    assert!(a.covers("n1", 9) && !frame.w.covers("n1", 9) && !a.covers("n3", 1));
    assert_eq!(frame.c.get("b").map(|b| (b.e, b.s)), Some((4, 6)));
    assert_eq!(frame.c.len(), 2);
    assert_eq!(frame.sid.as_deref(), Some("S1"));
    for odd in [json!([1]), json!("c"), json!(null)] {
        let data = json!({"w": {"e": 1, "n": "n1", "s": 1, "vv": {"n1": 1}}, "c": odd, "sid": 5, "q": {}}).to_string();
        let frame = parse_frame(&data).unwrap();
        assert!(frame.c.is_empty() && frame.sid.is_none());
    }
}

#[test]
fn change_events_expose_an_omitted_document() {
    let sse = ServerSentEvent {
        id: Some(String::from("n:0:7:9")),
        event: String::from("update"),
        data: String::from(r#"{"seq":7,"collection":"c","documentId":"x","documentOmitted":"event_too_large"}"#),
        retry: None,
    };
    let event = to_change_event::<Value>(&sse, None).unwrap();
    assert_eq!((event.document_id.as_str(), event.document, event.document_omitted.as_deref()), ("x", None, Some(EVENT_TOO_LARGE)));
}

#[tokio::test]
async fn per_query_positions_settle_while_a_query_is_in_error_without_local_rows() {
    let server = start("n1:6:100").await;
    let client = TerraScaleClient::new(ClientOptions::new(server.url.clone())).unwrap();
    let session = client.db("main").live(LiveSessionOptions { debounce: Duration::ZERO, ..LiveSessionOptions::default() });
    let mut a = session.query::<Value>("todos", LiveQueryOptions { name: Some("a".into()), ..LiveQueryOptions::default() });
    let mut b = session.query::<Value>("todos", LiveQueryOptions { name: Some("b".into()), limit: Some(1), ..LiveQueryOptions::default() });
    server.send(live_frame(json!({
        "w": {"e": 1, "n": "n1", "s": 5, "vv": {"n1": 5}},
        "sid": "S1",
        "q": {"a": {"reset": true, "put": [row("x", "h1")], "d": digest(&[("x", "h1")])},
              "b": {"reset": true, "put": [row("y", "h2")], "d": digest(&[("y", "h2")])}}
    })));
    timeout(WAIT, b.wait_for(|s| s.status == LiveStatus::Live && s.len() == 1)).await.unwrap().unwrap();
    server.send(String::from("event: error\ndata: {\"q\":\"b\",\"code\":\"event_too_large\",\"message\":\"too big\",\"retryable\":true}\n\n"));
    let failed = timeout(WAIT, b.wait_for(|s| s.status == LiveStatus::Error)).await.unwrap().unwrap();
    let error = failed.error.clone().unwrap();
    assert_eq!((error.code.as_str(), error.message.as_str(), error.is_retryable()), (EVENT_TOO_LARGE, "too big", true));
    assert_eq!(failed.items()[0].id, "y");
    assert_eq!((session.status(), a.status()), (LiveStatus::Live, LiveStatus::Live));

    let options = LiveInsertOptions { id: Some("z".into()), into: vec![a.target(), b.target()], at: InsertPosition::End, request: None };
    let mutation = session.mutate().insert("todos", &json!({"title": "z"}), options);
    timeout(WAIT, mutation.written()).await.unwrap().unwrap();
    let write = server.requests.lock().unwrap().iter().find(|r| r.path.ends_with("/documents")).cloned().unwrap();
    assert!(write.head.contains("x-terrascale-live-stream: s1"), "{}", write.head);
    let (before_a, before_b) = (a.get(), b.get());
    assert!(!before_a.pending && !before_b.pending);
    assert_eq!(before_a.items().iter().map(|r| r.id.as_str()).collect::<Vec<_>>(), ["x"]);
    assert_eq!(before_b.items().iter().map(|r| r.id.as_str()).collect::<Vec<_>>(), ["y"]);

    server.send(live_frame(json!({
        "w": {"e": 1, "n": "n1", "s": 5, "vv": {"n1": 5}},
        "c": {"a": {"s": 6}},
        "q": {"a": {"put": [row("z", "h3")], "d": digest(&[("x", "h1"), ("z", "h3")])}}
    })));
    timeout(WAIT, mutation.settled()).await.unwrap().unwrap();
    assert_eq!(mutation.status(), LiveMutationStatus::Settled);
    let confirmed = timeout(WAIT, a.wait_for(|s| s.len() == 2)).await.unwrap().unwrap();
    assert!(!confirmed.pending && confirmed.items().iter().all(|r| !r.pending));
    let held = b.get();
    assert!(!held.pending && held.status == LiveStatus::Error);
    assert_eq!(held.items().iter().map(|r| r.id.as_str()).collect::<Vec<_>>(), ["y"]);

    server.send(live_frame(json!({
        "w": {"e": 1, "n": "n1", "s": 6, "vv": {"n1": 6}},
        "q": {"b": {"reset": true, "put": [row("z", "h3")], "d": digest(&[("z", "h3")])}}
    })));
    let recovered = timeout(WAIT, b.wait_for(|s| s.status == LiveStatus::Live)).await.unwrap().unwrap();
    assert!(!recovered.pending);
    assert!(recovered.error.is_none());
    assert_eq!(recovered.items().iter().map(|r| r.id.as_str()).collect::<Vec<_>>(), ["z"]);
    assert_eq!(server.live_requests().len(), 1);
    session.close();
}

#[tokio::test]
async fn a_query_waiting_for_its_first_result_holds_settled_open() {
    let server = start("n1:6:100").await;
    let client = TerraScaleClient::new(ClientOptions::new(server.url.clone())).unwrap();
    let session = client.db("main").live(LiveSessionOptions { debounce: Duration::ZERO, ..LiveSessionOptions::default() });
    let mut a = session.query::<Value>("todos", LiveQueryOptions { name: Some("a".into()), ..LiveQueryOptions::default() });
    let mut b = session.query::<Value>("todos", LiveQueryOptions { name: Some("b".into()), limit: Some(1), ..LiveQueryOptions::default() });
    server.send(live_frame(json!({
        "w": {"e": 1, "n": "n1", "s": 5, "vv": {"n1": 5}},
        "q": {"a": {"reset": true, "put": [row("x", "h1")], "d": digest(&[("x", "h1")])}}
    })));
    timeout(WAIT, a.wait_for(|s| s.status == LiveStatus::Live && s.len() == 1)).await.unwrap().unwrap();
    let options = LiveInsertOptions { id: Some("z".into()), into: vec![a.target()], at: InsertPosition::End, request: None };
    let mutation = session.mutate().insert("todos", &json!({"title": "z"}), options);
    timeout(WAIT, mutation.written()).await.unwrap().unwrap();
    server.send(live_frame(json!({
        "w": {"e": 1, "n": "n1", "s": 6, "vv": {"n1": 6}},
        "q": {"a": {"put": [row("z", "h3")], "d": digest(&[("x", "h1"), ("z", "h3")])}}
    })));
    timeout(WAIT, a.wait_for(|s| s.len() == 2)).await.unwrap().unwrap();
    assert_eq!(mutation.status(), LiveMutationStatus::Written);
    server.send(live_frame(json!({
        "w": {"e": 1, "n": "n1", "s": 6, "vv": {"n1": 6}},
        "q": {"b": {"reset": true, "put": [row("z", "h3")], "d": digest(&[("z", "h3")])}}
    })));
    timeout(WAIT, mutation.settled()).await.unwrap().unwrap();
    timeout(WAIT, b.wait_for(|s| s.status == LiveStatus::Live && s.len() == 1)).await.unwrap().unwrap();
    session.close();
}
