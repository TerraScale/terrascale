use serde::Deserialize;
use serde_json::{json, Map, Value};
use std::collections::{HashMap, HashSet};
use std::sync::Arc;
use tokio::sync::watch;

use crate::live::optimistic::{Coverage, InsertPosition, LiveMutationKind, LiveMutationStatus, MutationState, Optimistic, PendingMutation};
use crate::live::store::{DeltaOutcome, LiveRow, LiveSnapshot, StoreCore};
use crate::live::view::{typed_sink, SnapshotReceiver};
use crate::live::wire::{base64_url, digest_input, live_digest, parse_field_op, parse_wire_error, FieldOp, LiveWatermark, WireDelta};
use crate::live::{LiveQueryKind, LiveStatus};

fn delta(value: Value) -> Option<WireDelta<'static>> {
    let text: &'static str = Box::leak(value.to_string().into_boxed_str());
    Some(serde_json::from_str(text).unwrap())
}

fn mark() -> Arc<LiveWatermark> {
    Arc::new(LiveWatermark { e: 1, n: "n1".into(), s: 1, vv: HashMap::from([("n1".to_owned(), json!(5))]) })
}

fn row(id: &str, hash: &str, data: Value) -> Value {
    json!({"id": id, "h": hash, "createdAt": "c", "updatedAt": "u", "data": data})
}

fn store_with_sink(kind: LiveQueryKind) -> (StoreCore, SnapshotReceiver<Value>) {
    let mut store = StoreCore::new(1, "todos".into(), kind);
    let (sink, rx) = typed_sink::<Value>(LiveStatus::Connecting);
    store.attach(sink);
    (store, rx)
}

fn publish(store: &mut StoreCore, layer: &Optimistic) {
    let overlay = layer.fold(store);
    store.publish(overlay);
}

fn ids<T>(snapshot: &LiveSnapshot<T>) -> Vec<String> {
    snapshot.items().iter().map(|r| r.id.clone()).collect()
}

#[test]
fn reset_put_then_patch_move_remove() {
    let (mut store, rx) = store_with_sink(LiveQueryKind::Query);
    let layer = Optimistic::default();
    let w = mark();
    let reset = delta(json!({"reset": true, "total": 2, "put": [row("a", "h1", json!({"n": 1})), row("b", "h2", json!({"n": 2, "o": {"x": 1}}))]}));
    assert_eq!(store.apply_delta(reset, &w), DeltaOutcome::Applied);
    publish(&mut store, &layer);
    let first = rx.borrow().clone();
    assert_eq!(ids(&first), ["a", "b"]);
    assert_eq!(first.total, Some(2));
    let patch = delta(json!({"chg": [["b", "h3", [["=", ["data", "o", "y"], 2], ["-", ["data", "n"]], ["=", ["updatedAt"], "u2"]]]], "mv": [["b", null]]}));
    assert_eq!(store.apply_delta(patch, &w), DeltaOutcome::Applied);
    publish(&mut store, &layer);
    let second = rx.borrow().clone();
    assert_eq!(ids(&second), ["b", "a"]);
    assert_eq!(second.items()[0].data, json!({"o": {"x": 1, "y": 2}}));
    assert_eq!(second.items()[0].updated_at, "u2");
    assert!(Arc::ptr_eq(&first.items()[0], &second.items()[1]));
    let remove = delta(json!({"rm": ["a"], "total": 1}));
    store.apply_delta(remove, &w);
    publish(&mut store, &layer);
    assert_eq!(ids(&rx.borrow()), ["b"]);
    assert_eq!(rx.borrow().total, Some(1));
}

#[test]
fn invalid_operations_request_resync() {
    let (mut store, _rx) = store_with_sink(LiveQueryKind::Query);
    let w = mark();
    assert_eq!(store.apply_delta(delta(json!({"chg": [["missing", "h", []]]})), &w), DeltaOutcome::Resync);
    store.apply_delta(delta(json!({"reset": true, "put": [row("a", "h", json!({}))]})), &w);
    assert_eq!(store.apply_delta(delta(json!({"chg": [["a", "h2", [["=", ["other"], 1]]]]})), &w), DeltaOutcome::Resync);
    assert_eq!(store.apply_delta(delta(json!({"mv": [["a", "ghost"]]})), &w), DeltaOutcome::Resync);
    assert_eq!(store.apply_delta(None, &w), DeltaOutcome::Resync);
    assert!(store.resume_entry().is_none());
}

#[test]
fn reset_reuses_rows_with_unchanged_hash() {
    let (mut store, rx) = store_with_sink(LiveQueryKind::Query);
    let layer = Optimistic::default();
    let w = mark();
    store.apply_delta(delta(json!({"reset": true, "put": [row("a", "h1", json!({"n": 1}))]})), &w);
    publish(&mut store, &layer);
    let before = rx.borrow().clone();
    store.apply_delta(delta(json!({"reset": true, "put": [row("a", "h1", json!({"n": 1})), row("b", "h2", json!({}))]})), &w);
    publish(&mut store, &layer);
    let after = rx.borrow().clone();
    assert!(Arc::ptr_eq(&before.items()[0], &after.items()[0]));
}

#[test]
fn unchanged_publish_shares_items_and_lazy_index() {
    let (mut store, rx) = store_with_sink(LiveQueryKind::Query);
    let layer = Optimistic::default();
    let w = mark();
    store.apply_delta(delta(json!({"reset": true, "put": [row("a", "h1", json!({"n": 1}))]})), &w);
    publish(&mut store, &layer);
    let first = rx.borrow().clone();
    assert!(!first.by_id_built());
    assert_eq!(first.get("a").map(|r| r.data.clone()), Some(json!({"n": 1})));
    assert!(first.by_id_built());
    store.set_status(LiveStatus::Live, None);
    publish(&mut store, &layer);
    let second = rx.borrow().clone();
    assert_eq!(second.status, LiveStatus::Live);
    assert!(second.shares_items_with(&first));
    assert!(second.by_id_built());
}

#[test]
fn aggregates_reuse_structurally_equal_rows() {
    let (mut store, rx) = store_with_sink(LiveQueryKind::Aggregate);
    let layer = Optimistic::default();
    let w = mark();
    store.apply_delta(delta(json!({"agg": [{"count": 2, "g": "x"}, 5]})), &w);
    publish(&mut store, &layer);
    let first = rx.borrow().aggregate_rows.clone().unwrap();
    assert_eq!(first.len(), 1);
    store.apply_delta(delta(json!({"agg": [{"g": "x", "count": 2}]})), &w);
    publish(&mut store, &layer);
    let second = rx.borrow().aggregate_rows.clone().unwrap();
    assert!(Arc::ptr_eq(&first, &second));
    store.apply_delta(delta(json!({"agg": [{"g": "x", "count": 3}]})), &w);
    publish(&mut store, &layer);
    assert!(!Arc::ptr_eq(&first, &rx.borrow().aggregate_rows.clone().unwrap()));
    #[derive(Deserialize)]
    struct Row {
        count: i64,
    }
    let rows: Vec<Row> = rx.borrow().aggregates().unwrap();
    assert_eq!(rows[0].count, 3);
}

#[test]
fn digest_layout_and_value() {
    let order = vec!["a".to_owned()];
    let hashes = HashMap::from([("a".to_owned(), "h".to_owned())]);
    let input = digest_input(Some(2), &order, &hashes);
    let mut expected = vec![0x71, 1];
    expected.extend_from_slice(&2i64.to_le_bytes());
    expected.extend_from_slice(&1i64.to_le_bytes());
    expected.push(1);
    expected.extend_from_slice(&1i64.to_le_bytes());
    expected.push(b'a');
    expected.push(1);
    expected.extend_from_slice(&1i64.to_le_bytes());
    expected.push(b'h');
    assert_eq!(input, expected);
    assert_eq!(digest_input(None, &[], &HashMap::new()), [&[0x71u8, 0][..], &0i64.to_le_bytes()].concat());
    let digest = live_digest(Some(2), &order, &hashes);
    assert_eq!(digest.len(), 11);
    assert!(!digest.contains('='));
    assert_eq!(base64_url(&[0xfb, 0xff]), "-_8");
    let (mut store, _rx) = store_with_sink(LiveQueryKind::Query);
    store.apply_delta(delta(json!({"reset": true, "total": 2, "put": [row("a", "h", json!({}))], "d": digest.clone()})), &mark());
    assert_eq!(store.compute_digest(), digest);
    assert_eq!(store.resume_entry().map(|(d, rows)| (d, rows.len())), Some((digest, 1)));
}

#[test]
fn wire_helpers() {
    assert_eq!(parse_field_op(&json!(["-", ["data", "x"]])), Some(FieldOp::Unset(vec!["data".into(), "x".into()])));
    assert_eq!(parse_field_op(&json!(["?", ["data"]])), None);
    assert_eq!(parse_field_op(&json!(["=", []])), None);
    let error = parse_wire_error("not json");
    assert_eq!((error.code.as_str(), error.retryable), ("live_error", false));
    let error = parse_wire_error(r#"{"q":"q1","code":"bad","message":"m","retryable":true}"#);
    assert_eq!(error.q.as_deref(), Some("q1"));
    assert!(error.retryable);
    let w = mark();
    assert!(w.covers("n1", 5));
    assert!(!w.covers("n1", 6));
    assert!(!w.covers("n2", 1));
}

#[test]
fn typed_views_decode_and_reuse_rows() {
    #[derive(Debug, Deserialize, PartialEq)]
    struct Todo {
        n: i64,
    }
    let mut store = StoreCore::new(1, "todos".into(), LiveQueryKind::Query);
    let (sink, rx) = typed_sink::<Todo>(LiveStatus::Connecting);
    store.attach(sink);
    let layer = Optimistic::default();
    let w = mark();
    store.apply_delta(delta(json!({"reset": true, "put": [row("a", "h1", json!({"n": 1})), row("b", "h2", json!({"n": "bad"}))]})), &w);
    publish(&mut store, &layer);
    let first = rx.borrow().clone();
    assert_eq!(first.len(), 1);
    assert_eq!(first.items()[0].data, Todo { n: 1 });
    assert_eq!(first.error.as_ref().map(|e| e.code.as_str()), Some("invalid_document"));
    store.apply_delta(delta(json!({"chg": [["b", "h3", [["=", ["data", "n"], 2]]]]})), &w);
    publish(&mut store, &layer);
    let second = rx.borrow().clone();
    assert_eq!(second.len(), 2);
    assert!(second.error.is_none());
    assert!(Arc::ptr_eq(&first.items()[0], &second.items()[0]));
}

fn pending(seq: u64, kind: LiveMutationKind, id: &str, patch: Value, into: &[u64], at: InsertPosition) -> PendingMutation {
    let (tx, _) = watch::channel(MutationState::pending());
    let row = (kind == LiveMutationKind::Insert).then(|| {
        Arc::new(LiveRow { id: id.into(), created_at: "c".into(), updated_at: "c".into(), data: patch.clone(), pending: true })
    });
    PendingMutation {
        seq,
        id: id.into(),
        kind,
        collection: "todos".into(),
        patch: patch.as_object().cloned().unwrap_or_else(Map::new),
        unset: Vec::new(),
        row,
        into: into.iter().copied().collect::<HashSet<u64>>(),
        at,
        status: LiveMutationStatus::Pending,
        parsed: None,
        result: None,
        tx,
        timer: None,
        finished: false,
    }
}

fn coverage(w: &Arc<LiveWatermark>) -> Coverage {
    Coverage { healthy: vec![w.clone()], waiting: false }
}

#[test]
fn optimistic_overlay_folds_and_settles() {
    let (mut store, rx) = store_with_sink(LiveQueryKind::Query);
    let mut layer = Optimistic::default();
    let w = mark();
    store.apply_delta(delta(json!({"reset": true, "put": [row("a", "h1", json!({"n": 1})), row("b", "h2", json!({"n": 2}))]})), &w);
    publish(&mut store, &layer);
    let server = rx.borrow().clone();
    layer.pending.push(pending(1, LiveMutationKind::Insert, "z", json!({"n": 9}), &[1], InsertPosition::End));
    layer.pending.push(pending(2, LiveMutationKind::Insert, "y", json!({"n": 8}), &[99], InsertPosition::Start));
    layer.pending.push(pending(3, LiveMutationKind::Update, "a", json!({"n": 10}), &[], InsertPosition::Start));
    layer.pending.push(pending(4, LiveMutationKind::Delete, "b", json!({}), &[], InsertPosition::Start));
    publish(&mut store, &layer);
    let overlay = rx.borrow().clone();
    assert_eq!(ids(&overlay), ["a", "z"]);
    assert!(overlay.pending);
    assert_eq!(overlay.items()[0].data, json!({"n": 10}));
    assert!(overlay.items()[0].pending);
    let again = layer.fold(&mut store);
    let items = again.items.unwrap();
    assert!(Arc::ptr_eq(&items[0], &overlay.items()[0]));
    for mutation in &mut layer.pending {
        mutation.result = Some(Ok(json!({})));
        mutation.status = LiveMutationStatus::Written;
    }
    let settled = layer.observe(&coverage(&w));
    assert!(settled.contains("todos"));
    assert!(layer.pending.iter().all(PendingMutation::lingering));
    publish(&mut store, &layer);
    let back = rx.borrow().clone();
    assert!(!back.pending);
    assert!(back.shares_items_with(&server));
}

#[test]
fn written_settles_when_unwatched_or_covered_and_fails_on_error() {
    let mut layer = Optimistic::default();
    layer.pending.push(pending(1, LiveMutationKind::Update, "a", json!({}), &[], InsertPosition::Start));
    layer.pending.push(pending(2, LiveMutationKind::Update, "b", json!({}), &[], InsertPosition::Start));
    layer.pending.push(pending(3, LiveMutationKind::Update, "c", json!({}), &[], InsertPosition::Start));
    let w = mark();
    assert_eq!(layer.written(1, Ok(json!({})), Some("n1:9:1".into()), &coverage(&w), |_| true), None);
    assert_eq!(layer.pending[0].status, LiveMutationStatus::Written);
    assert_eq!(layer.written(2, Ok(json!({})), Some("n1:4:1".into()), &coverage(&w), |_| true).as_deref(), Some("todos"));
    assert!(layer.pending[1].lingering());
    let failure = Err(crate::error::SdkError::validation_error("no"));
    assert_eq!(layer.written(3, failure, None, &coverage(&w), |_| true).as_deref(), Some("todos"));
    assert_eq!(layer.pending.len(), 2);
    assert_eq!(layer.mark_stale(1).as_deref(), Some("todos"));
    assert_eq!(layer.pending.len(), 1);
    assert_eq!(layer.mark_stale(2), None);
}

#[test]
fn deep_field_op_path_triggers_resync_without_stack_overflow() {
    let mut path = Vec::with_capacity(10_001);
    path.push(json!("data"));
    for _ in 0..10_000 {
        path.push(json!("p"));
    }
    let op = json!(["=", path, 1]);
    assert_eq!(parse_field_op(&op), None);
    let (mut store, _rx) = store_with_sink(LiveQueryKind::Query);
    let put = delta(json!({"reset": true, "put": [row("a", "h1", json!({}))]}));
    assert_eq!(store.apply_delta(put, &mark()), DeltaOutcome::Applied);
    let chg = delta(json!({"chg": [["a", "h2", [op]]]}));
    assert_eq!(store.apply_delta(chg, &mark()), DeltaOutcome::Resync);
}

#[test]
fn self_anchor_move_does_not_drop_row() {
    let (mut store, _rx) = store_with_sink(LiveQueryKind::Query);
    let put = delta(json!({"reset": true, "put": [row("a", "h1", json!({"n": 1}))]}));
    assert_eq!(store.apply_delta(put, &mark()), DeltaOutcome::Applied);
    let mv = delta(json!({"mv": [["a", "a"]]}));
    assert_eq!(store.apply_delta(mv, &mark()), DeltaOutcome::Resync);
    assert_eq!(store.server_items().len(), 1);
}
