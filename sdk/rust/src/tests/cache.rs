use serde_json::{json, Value};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Arc;
use std::time::Duration;

use crate::client::{ClientOptions, TerraScaleClient};
use crate::filter::Filter;
use crate::live::{canonical_key, LiveCacheOptions, LiveQueryCache, LiveQueryOptions, LiveSessionOptions, LiveStatus};

fn cache(grace: Duration, capacity: usize) -> LiveQueryCache {
    let client = TerraScaleClient::new(ClientOptions::new("http://127.0.0.1:9")).unwrap();
    let session = LiveSessionOptions { debounce: Duration::from_secs(3600), ..LiveSessionOptions::default() };
    LiveQueryCache::new(client.db("main"), LiveCacheOptions { session, grace, max_queries_per_session: capacity })
}

fn options(limit: u32) -> LiveQueryOptions {
    LiveQueryOptions { filter: Some(Filter::eq("done", false)), limit: Some(limit), ..LiveQueryOptions::default() }
}

#[test]
fn canonical_key_is_order_independent_and_ignores_names() {
    let a = canonical_key("query", "todos", Some(&json!({"b": 1, "a": {"y": 2, "x": 1}})));
    let b = canonical_key("query", "todos", Some(&json!({"a": {"x": 1, "y": 2}, "b": 1})));
    assert_eq!(a, b);
    assert_eq!(canonical_key::<Value>("doc", "todos", None), "\"doc\":\"todos\"");
    let named = LiveQueryOptions { name: Some("x".into()), ..options(5) };
    assert_eq!(canonical_key("query", "todos", Some(&named)), canonical_key("query", "todos", Some(&options(5))));
}

#[tokio::test(start_paused = true)]
async fn dedupes_pools_and_expires_after_grace() {
    let cache = cache(Duration::from_millis(300), 2);
    let one = cache.acquire_query::<Value>("todos", &options(5));
    let same = cache.acquire_query::<Value>("todos", &LiveQueryOptions { name: Some("n".into()), ..options(5) });
    assert_eq!(one.key(), same.key());
    assert_eq!(cache.size(), 1);
    let guard = one.retain();
    let _two = cache.acquire_query::<Value>("todos", &options(6));
    let _three = cache.acquire_query::<Value>("todos", &options(7));
    assert_eq!(cache.size(), 3);
    assert_eq!(cache.pool_count(), 2);
    tokio::time::sleep(Duration::from_millis(350)).await;
    assert_eq!(cache.size(), 1);
    assert_eq!(cache.pool_count(), 1);
    drop(guard);
    tokio::time::sleep(Duration::from_millis(200)).await;
    assert_eq!(cache.size(), 1);
    let again = one.retain();
    tokio::time::sleep(Duration::from_millis(400)).await;
    assert_eq!(cache.size(), 1);
    again.release();
    tokio::time::sleep(Duration::from_millis(301)).await;
    assert_eq!(cache.size(), 0);
    assert_eq!(cache.pool_count(), 0);
    assert!(one.query().is_closed());
}

#[tokio::test(start_paused = true)]
async fn typed_views_share_one_entry() {
    #[derive(serde::Deserialize)]
    struct Todo {}
    let cache = cache(Duration::from_millis(300), 16);
    let raw = cache.acquire_query::<Value>("todos", &options(1));
    let typed = cache.acquire_query::<Todo>("todos", &options(1));
    assert_eq!(cache.size(), 1);
    assert_eq!(raw.query().target(), typed.query().target());
    assert_eq!(typed.query().status(), LiveStatus::Connecting);
}

#[tokio::test(start_paused = true)]
async fn invalidate_listeners_and_close() {
    let cache = cache(Duration::from_millis(300), 16);
    let hits = Arc::new(AtomicUsize::new(0));
    let counter = hits.clone();
    let guard = cache.on_invalidate("todos", move || {
        counter.fetch_add(1, Ordering::SeqCst);
    });
    cache.invalidate_collection("todos");
    cache.invalidate_collection("other");
    assert_eq!(hits.load(Ordering::SeqCst), 1);
    drop(guard);
    cache.invalidate_collection("todos");
    assert_eq!(hits.load(Ordering::SeqCst), 1);
    let held = cache.acquire_query::<Value>("todos", &options(1));
    cache.close();
    assert!(cache.is_closed());
    assert!(held.query().is_closed());
    let after = cache.acquire_query::<Value>("todos", &options(1));
    assert!(after.query().is_closed());
    assert_eq!(cache.size(), 0);
}
