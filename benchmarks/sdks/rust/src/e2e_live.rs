use serde_json::json;
use std::collections::HashMap;
use std::sync::{Arc, Mutex, PoisonError};
use std::time::{Duration, Instant};
use terrascale_sdk::live::{LiveInsertOptions, LiveQueryOptions, LiveRow, LiveUpdateOptions};
use terrascale_sdk::{
    ClientOptions, Collection, Database, Filter, LiveQuery, LiveSessionOptions, LiveStatus,
    SortSpec, TerraScaleClient,
};

use crate::e2e::COLLECTION;
use crate::items::{describe, Item, Must};
use crate::report::{check, BenchEnv, BenchResult};

const LIVE_TIMEOUT: Duration = Duration::from_secs(20);

async fn wait_until<F: FnMut() -> bool>(mut predicate: F, label: &str) -> BenchResult<()> {
    let started = Instant::now();
    while !predicate() {
        if started.elapsed() > LIVE_TIMEOUT {
            return Err(format!("timed out waiting for {label}"));
        }
        tokio::time::sleep(Duration::from_millis(10)).await;
    }
    Ok(())
}

fn live_query(
    db: &Database,
    category: &str,
    limit: u32,
    sorted: bool,
) -> (terrascale_sdk::LiveSession, LiveQuery<Item>) {
    let session = db.live(LiveSessionOptions::default());
    let options = LiveQueryOptions {
        filter: Some(Filter::eq("category", category)),
        sort: if sorted {
            vec![SortSpec::asc("score")]
        } else {
            Vec::new()
        },
        limit: Some(limit),
        ..LiveQueryOptions::default()
    };
    let query = session.query::<Item>(COLLECTION, options);
    (session, query)
}

type Rows = HashMap<String, Arc<LiveRow<Item>>>;

fn diff(previous: &Rows, next: &Rows, kinds: &mut Vec<&'static str>) {
    for (id, row) in next {
        match previous.get(id) {
            None => kinds.push("put"),
            Some(old) if old.data != row.data => kinds.push("chg"),
            Some(_) => {}
        }
    }
    if previous.keys().any(|id| !next.contains_key(id)) {
        kinds.push("rm");
    }
}

fn spawn_collector(
    query: &LiveQuery<Item>,
    seen: Arc<Mutex<Vec<&'static str>>>,
) -> tokio::task::JoinHandle<()> {
    let mut rx = query.receiver();
    let mut previous: Rows = rx.borrow_and_update().by_id().clone();
    tokio::spawn(async move {
        while rx.changed().await.is_ok() {
            let snapshot = rx.borrow_and_update().clone();
            let next = snapshot.by_id().clone();
            diff(
                &previous,
                &next,
                &mut seen.lock().unwrap_or_else(PoisonError::into_inner),
            );
            previous = next;
        }
    })
}

pub async fn live_frames(env: BenchEnv, db: Database) -> BenchResult<String> {
    let writer_client = TerraScaleClient::new(ClientOptions::new(&env.url).api_key(&env.api_key))
        .must("writer client")?;
    let writer: Collection<Item> = writer_client
        .db_for_project(&env.project_id, &env.database)
        .collection(COLLECTION);
    let (session, query) = live_query(&db, "live-frames", 50, true);
    let seen = Arc::new(Mutex::new(Vec::new()));
    let result = async {
        wait_until(|| query.status() == LiveStatus::Live, "live status").await?;
        let collector = spawn_collector(&query, seen.clone());
        let outcome = async {
            let doc = writer
                .insert(&Item::new("frame doc", "live-frames", 5), None)
                .await
                .must("writer insert")?;
            wait_until(|| query.get().get(&doc.id).is_some(), "live put").await?;
            writer
                .update(&doc.id, &json!({ "views": 99 }), None)
                .await
                .must("writer update")?;
            wait_until(
                || {
                    query
                        .get()
                        .get(&doc.id)
                        .is_some_and(|row| row.data.views == Some(99))
                },
                "live chg",
            )
            .await?;
            writer.delete(&doc.id, None).await.must("writer delete")?;
            wait_until(|| query.get().get(&doc.id).is_none(), "live rm").await?;
            wait_until(
                || {
                    let kinds = seen.lock().unwrap_or_else(PoisonError::into_inner);
                    kinds.contains(&"put") && kinds.contains(&"chg") && kinds.contains(&"rm")
                },
                "put/chg/rm ops",
            )
            .await?;
            Ok::<(), String>(())
        }
        .await;
        collector.abort();
        outcome?;
        let kinds = seen
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .join(",");
        Ok(format!("snapshot-diff kinds {kinds}"))
    }
    .await;
    query.close();
    session.close();
    result
}

pub async fn confirmed_insert(items: Collection<Item>, db: Database) -> BenchResult<String> {
    let (session, query) = live_query(&db, "confirmed", 50, false);
    let seen = Arc::new(Mutex::new((0usize, false)));
    let result = async {
        wait_until(|| query.status() == LiveStatus::Live, "live status").await?;
        let mut rx = query.receiver();
        let sink = seen.clone();
        let watcher = tokio::spawn(async move {
            while rx.changed().await.is_ok() {
                let snapshot = rx.borrow_and_update().clone();
                let rows = snapshot.items();
                let count = rows
                    .iter()
                    .filter(|row| row.data.title == "confirmed insert")
                    .count();
                let pending = rows.iter().any(|row| row.pending);
                let mut seen = sink.lock().unwrap_or_else(PoisonError::into_inner);
                seen.0 = seen.0.max(count);
                seen.1 |= pending;
            }
        });
        let outcome = async {
            let mutation = session.mutate().insert(
                COLLECTION,
                &Item::new("confirmed insert", "confirmed", 3),
                LiveInsertOptions::default(),
            );
            let outcome = match mutation.settled().await {
                Ok(doc) => format!("settled:{}", doc.id),
                Err(error) => return Err(format!("insert outcome rejected:{}", describe(&error))),
            };
            wait_until(
                || {
                    let snapshot = query.get();
                    let rows = snapshot.items();
                    rows.len() == 1 && rows.iter().all(|row| row.data.title == "confirmed insert")
                },
                "confirmed insert",
            )
            .await?;
            let server = items
                .query()
                .where_eq("category", "confirmed")
                .run(None)
                .await
                .must("server check")?;
            let snapshot = query.get();
            let live = snapshot.items().first().cloned();
            let live_id = live.as_ref().map(|row| row.id.clone()).unwrap_or_default();
            let server_id = server
                .items
                .first()
                .map(|d| d.id.clone())
                .unwrap_or_default();
            check(
                server.items.len() == 1 && server_id == live_id && live_id == mutation.id(),
                || {
                    format!(
                        "server state differs from live state ({} rows, {server_id} vs {live_id})",
                        server.items.len()
                    )
                },
            )?;
            check(live.is_some_and(|row| !row.pending), || {
                "confirmed row flagged pending".to_string()
            })?;
            Ok(outcome)
        }
        .await;
        tokio::time::sleep(Duration::from_millis(20)).await;
        watcher.abort();
        let outcome = outcome?;
        let (max_seen, pending_seen) = *seen.lock().unwrap_or_else(PoisonError::into_inner);
        check(max_seen <= 1, || {
            format!("insert appeared {max_seen} times")
        })?;
        check(!pending_seen, || {
            "tentative row surfaced in live results".to_string()
        })?;
        Ok(outcome)
    }
    .await;
    query.close();
    session.close();
    result
}

pub async fn rejected_update(items: Collection<Item>, db: Database) -> BenchResult<String> {
    let seeded = items
        .insert(&Item::new("rollback target", "rollback", 50), None)
        .await
        .must("seed")?;
    let (session, query) = live_query(&db, "rollback", 10, false);
    let scores = Arc::new(Mutex::new(Vec::new()));
    let result = async {
        wait_until(|| query.get().get(&seeded.id).is_some(), "seed visible").await?;
        let mut rx = query.receiver();
        let id = seeded.id.clone();
        let sink = scores.clone();
        let watcher = tokio::spawn(async move {
            while rx.changed().await.is_ok() {
                let snapshot = rx.borrow_and_update().clone();
                if let Some(row) = snapshot.get(&id) {
                    sink.lock()
                        .unwrap_or_else(PoisonError::into_inner)
                        .push(row.data.score);
                }
            }
        });
        let outcome = async {
            let mutation = session.mutate().update::<_, Item>(
                COLLECTION,
                &seeded.id,
                &json!({ "score": -5 }),
                LiveUpdateOptions::default(),
            );
            let outcome = match mutation.settled().await {
                Ok(doc) => {
                    return Err(format!(
                        "constraint violation not rejected (settled:{})",
                        doc.id
                    ))
                }
                Err(error) => format!("rejected:{}", error.code),
            };
            let score = query.get().get(&seeded.id).map(|row| row.data.score);
            check(score == Some(50), || {
                format!("live score {score:?} after rejection")
            })?;
            let server = items.get(&seeded.id, None).await.must("server check")?;
            check(server.data.score == 50, || {
                "server state changed despite rejection".to_string()
            })?;
            Ok(outcome)
        }
        .await;
        tokio::time::sleep(Duration::from_millis(20)).await;
        watcher.abort();
        let outcome = outcome?;
        let observed = scores
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .clone();
        let observed_all_original = observed.iter().all(|score| *score == 50);
        let observed = observed
            .iter()
            .map(i64::to_string)
            .collect::<Vec<_>>()
            .join(",");
        check(observed_all_original, || {
            format!("rejected score became visible: [{observed}]")
        })?;
        Ok(format!("{outcome}, observed scores [{observed}]"))
    }
    .await;
    query.close();
    session.close();
    result
}
