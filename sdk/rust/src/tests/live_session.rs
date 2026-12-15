use serde::Deserialize;
use serde_json::{json, Value};
use std::collections::HashMap;
use std::time::Duration;
use tokio::time::timeout;

use super::server::{live_frame, start};
use crate::client::{ClientOptions, TerraScaleClient};
use crate::live::optimistic::{InsertPosition, LiveInsertOptions, LiveMutationStatus};
use crate::live::wire::live_digest;
use crate::live::{LiveQueryOptions, LiveSessionOptions, LiveStatus};

#[derive(Debug, Clone, Deserialize, PartialEq)]
struct Todo {
    title: String,
}

fn digest(rows: &[(&str, &str)]) -> String {
    let order: Vec<String> = rows.iter().map(|(id, _)| (*id).to_owned()).collect();
    let hashes: HashMap<String, String> = rows.iter().map(|(id, h)| ((*id).to_owned(), (*h).to_owned())).collect();
    live_digest(None, &order, &hashes)
}

fn row(id: &str, hash: &str, title: &str) -> Value {
    json!({"id": id, "h": hash, "createdAt": "c", "updatedAt": "u", "data": {"title": title}})
}

const WAIT: Duration = Duration::from_secs(5);

#[tokio::test]
async fn live_session_streams_mutates_settles_and_resyncs() {
    let server = start("n1:6:100").await;
    let client = TerraScaleClient::new(ClientOptions::new(server.url.clone())).unwrap();
    let session = client.db("main").live(LiveSessionOptions { debounce: Duration::ZERO, ..LiveSessionOptions::default() });
    let mut todos = session.query::<Todo>("todos", LiveQueryOptions::default());
    assert_eq!(todos.name(), "q1");
    server.send(live_frame(json!({
        "w": {"e": 1, "n": "n1", "s": 1, "vv": {"n1": 5}},
        "q": {"q1": {"reset": true, "total": null, "put": [row("a", "h1", "A")], "d": digest(&[("a", "h1")])}}
    })));
    let first = timeout(WAIT, todos.wait_for(|s| s.status == LiveStatus::Live && s.len() == 1)).await.unwrap().unwrap();
    assert_eq!(first.items()[0].data, Todo { title: "A".into() });
    let live = server.live_requests();
    let body: Value = serde_json::from_str(&live[0].body).unwrap();
    assert_eq!(body, json!({"queries": {"q1": {"collection": "todos", "total": false}}, "maxEventBytes": 8_388_608}));
    assert_eq!(live[0].path, "/databases/main/live");

    let options = LiveInsertOptions { id: Some("b".into()), into: vec![todos.target()], at: InsertPosition::End, request: None };
    let mutation = session.mutate().insert("todos", &json!({"title": "B"}), options);
    let written = timeout(WAIT, mutation.written()).await.unwrap().unwrap();
    assert_eq!(written.id, "b");
    assert_eq!(mutation.status(), LiveMutationStatus::Written);
    assert_eq!(mutation.bookmark().as_deref(), Some("n1:6:100"));
    let before = todos.get();
    assert!(before.shares_items_with(&first));
    assert!(!before.pending);
    assert_eq!(before.items().iter().map(|r| r.id.as_str()).collect::<Vec<_>>(), ["a"]);

    server.send(live_frame(json!({
        "w": {"e": 1, "n": "n1", "s": 2, "vv": {"n1": 6}},
        "q": {"q1": {"put": [row("b", "h2", "B")], "d": digest(&[("a", "h1"), ("b", "h2")])}}
    })));
    let settled = timeout(WAIT, mutation.settled()).await.unwrap().unwrap();
    assert_eq!(settled.data, json!({"title": "B"}));
    assert_eq!(mutation.status(), LiveMutationStatus::Settled);
    let confirmed = timeout(WAIT, todos.wait_for(|s| s.len() == 2)).await.unwrap().unwrap();
    assert!(!confirmed.pending && confirmed.items().iter().all(|r| !r.pending));
    assert_eq!(confirmed.items()[1].data, Todo { title: "B".into() });

    server.send(live_frame(json!({
        "w": {"e": 1, "n": "n1", "s": 3, "vv": {"n1": 6}},
        "q": {"q1": {"rm": ["a"], "d": "wrong-digest"}}
    })));
    timeout(WAIT, async {
        while server.live_requests().len() < 2 {
            tokio::time::sleep(Duration::from_millis(5)).await;
        }
    })
    .await
    .unwrap();
    let resynced: Value = serde_json::from_str(&server.live_requests()[1].body).unwrap();
    assert!(resynced.get("resume").is_none());

    session.close();
    let closed = timeout(WAIT, todos.wait_for(|s| s.status == LiveStatus::Closed)).await.unwrap();
    assert!(closed.is_some() || todos.is_closed());
    let late = session.mutate().delete("todos", "a", None);
    assert_eq!(late.written().await.unwrap_err().code, "aborted");
}

#[tokio::test]
async fn invalid_inputs_surface_as_errors_without_connecting() {
    let client = TerraScaleClient::new(ClientOptions::new("http://127.0.0.1:9")).unwrap();
    let session = client.db("main").live(LiveSessionOptions::default());
    let doc = session.doc::<Value>("todos", "", Default::default());
    assert_eq!(doc.status(), LiveStatus::Error);
    assert_eq!(doc.get().error.as_ref().map(|e| e.code.as_str()), Some("validation_error"));
    let builder = crate::query::QueryBuilder::<Value>::detached().offset(5);
    let paged = session.query_from::<Value, Value>("todos", &builder, None);
    assert_eq!(paged.status(), LiveStatus::Error);
    assert_eq!(session.size(), 2);
    paged.close();
    assert_eq!(session.size(), 1);
    drop(session);
    assert!(doc.is_closed());
}
