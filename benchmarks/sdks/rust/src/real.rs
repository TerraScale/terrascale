use futures_util::StreamExt;
use serde_json::json;
use std::collections::HashMap;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, PoisonError};
use std::time::{Duration, Instant};
use terrascale_sdk::live::LiveQueryOptions;
use terrascale_sdk::{
    Collection, Database, Filter, LiveQuery, LiveSessionOptions, LiveSnapshot, LiveStatus,
    SortDirection, UpdateOptions,
};

use crate::items::{Item, Must};
use crate::report::{
    check, failed_result, latency_result, log, ms_between, ms_since, BenchEnv, BenchResult,
    BenchRow, Extra, Latency,
};

pub struct Ctx {
    env: BenchEnv,
    db: Database,
    col: Collection<Item>,
    ids: Vec<String>,
}

impl Ctx {
    fn real(&self, bench: &str, key: &str) -> i64 {
        self.env.workload.real(bench, key)
    }

    fn id(&self, index: usize) -> String {
        self.ids
            .get(index % self.ids.len().max(1))
            .cloned()
            .unwrap_or_default()
    }
}

fn row(
    name: &str,
    samples: Vec<f64>,
    total_ms: f64,
    ops: u64,
    unit: &str,
    extra: Extra,
) -> BenchRow {
    latency_result(Latency {
        name,
        kind: "real",
        samples,
        total_ms,
        ops,
        unit,
        extra,
        bytes: None,
    })
}

async fn seq_insert(ctx: &mut Ctx) -> BenchResult<BenchRow> {
    let count = ctx.real("crud_seq_insert", "count");
    let mut samples = Vec::with_capacity(count as usize);
    let started = Instant::now();
    for i in 0..count {
        let item = Item::of(i, ctx.env.categories(), None);
        let t0 = Instant::now();
        let created = ctx
            .col
            .insert(&item, None)
            .await
            .must(&format!("insert {i}"))?;
        samples.push(ms_since(t0));
        ctx.ids.push(created.id);
    }
    Ok(row(
        "crud_seq_insert",
        samples,
        ms_since(started),
        count as u64,
        "docs",
        Extra::new(),
    ))
}

async fn seq_get(ctx: &mut Ctx) -> BenchResult<BenchRow> {
    let count = ctx.real("crud_seq_get", "count");
    let mut samples = Vec::with_capacity(count as usize);
    let started = Instant::now();
    for i in 0..count {
        let id = ctx.id(i as usize);
        let t0 = Instant::now();
        let doc = ctx.col.get(&id, None).await.must(&format!("get {id}"))?;
        samples.push(ms_since(t0));
        check(doc.id == id, || format!("get returned {} for {id}", doc.id))?;
    }
    Ok(row(
        "crud_seq_get",
        samples,
        ms_since(started),
        count as u64,
        "reads",
        Extra::new(),
    ))
}

async fn seq_update(ctx: &mut Ctx) -> BenchResult<BenchRow> {
    let count = ctx.real("crud_seq_update", "count");
    let mut samples = Vec::with_capacity(count as usize);
    let options = UpdateOptions {
        unset: vec!["tags".to_string()],
        ..UpdateOptions::default()
    };
    let started = Instant::now();
    for i in 0..count {
        let id = ctx.id(i as usize);
        let t0 = Instant::now();
        let doc = ctx
            .col
            .update(&id, &json!({ "views": 1000 + i }), Some(&options))
            .await
            .must(&format!("update {id}"))?;
        samples.push(ms_since(t0));
        check(
            doc.data.views == Some(1000 + i) && doc.data.tags.is_none(),
            || format!("update {id} did not apply views/$unset"),
        )?;
    }
    Ok(row(
        "crud_seq_update",
        samples,
        ms_since(started),
        count as u64,
        "updates",
        Extra::new(),
    ))
}

async fn concurrent(ctx: &mut Ctx) -> BenchResult<BenchRow> {
    let workers = ctx.real("crud_concurrent_32", "workers");
    let per_worker = ctx.real("crud_concurrent_32", "total") / workers.max(1);
    let samples = Arc::new(Mutex::new(Vec::with_capacity(
        (workers * per_worker) as usize,
    )));
    let reads = Arc::new(AtomicU64::new(0));
    let writes = Arc::new(AtomicU64::new(0));
    let ids = Arc::new(ctx.ids.clone());
    let started = Instant::now();
    let mut tasks = Vec::with_capacity(workers as usize);
    for w in 0..workers {
        let col = ctx.col.clone();
        let samples = samples.clone();
        let reads = reads.clone();
        let writes = writes.clone();
        let ids = ids.clone();
        tasks.push(tokio::spawn(async move {
            let mut local = Vec::with_capacity(per_worker as usize);
            for j in 0..per_worker {
                let index = ((w * per_worker + j) as usize) % ids.len().max(1);
                let id = ids.get(index).cloned().unwrap_or_default();
                let t0 = Instant::now();
                if j % 2 == 0 {
                    col.get(&id, None)
                        .await
                        .must(&format!("concurrent get {id}"))?;
                    reads.fetch_add(1, Ordering::Relaxed);
                } else {
                    let patch = json!({ "views": 5000 + w * per_worker + j });
                    col.update(&id, &patch, None)
                        .await
                        .must(&format!("concurrent update {id}"))?;
                    writes.fetch_add(1, Ordering::Relaxed);
                }
                local.push(ms_since(t0));
            }
            samples
                .lock()
                .unwrap_or_else(PoisonError::into_inner)
                .extend(local);
            Ok::<(), String>(())
        }));
    }
    for task in tasks {
        task.await.map_err(|e| format!("worker panicked: {e}"))??;
    }
    let total_ms = ms_since(started);
    let samples = std::mem::take(&mut *samples.lock().unwrap_or_else(PoisonError::into_inner));
    let extra = Extra::new()
        .with("workers", workers)
        .with("reads", reads.load(Ordering::Relaxed))
        .with("writes", writes.load(Ordering::Relaxed));
    Ok(row(
        "crud_concurrent_32",
        samples,
        total_ms,
        (workers * per_worker) as u64,
        "ops",
        extra,
    ))
}

async fn bulk_insert(ctx: &mut Ctx) -> BenchResult<BenchRow> {
    let batches = ctx.real("bulk_insert_250", "batches");
    let batch_size = ctx.real("bulk_insert_250", "batchSize");
    let mut samples = Vec::with_capacity(batches as usize);
    let started = Instant::now();
    for b in 0..batches {
        let docs: Vec<Item> = (0..batch_size)
            .map(|k| {
                Item::of(
                    10_000 + b * batch_size + k,
                    ctx.env.categories(),
                    Some("bulk"),
                )
            })
            .collect();
        let t0 = Instant::now();
        let inserted = ctx
            .col
            .bulk_insert(&docs, None)
            .await
            .must(&format!("bulkInsert batch {b}"))?;
        samples.push(ms_since(t0));
        check(inserted.items.len() as i64 == batch_size, || {
            format!("bulkInsert batch {b} returned {}", inserted.items.len())
        })?;
    }
    let total_ms = ms_since(started);
    let extra = Extra::new()
        .with("batches", batches)
        .with("batchSize", batch_size)
        .with(
            "msPerBatch",
            crate::report::round(total_ms / batches as f64, 3),
        )
        .with("method", "bulk_insert");
    Ok(row(
        "bulk_insert_250",
        samples,
        total_ms,
        (batches * batch_size) as u64,
        "docs",
        extra,
    ))
}

async fn query_filtered(ctx: &mut Ctx) -> BenchResult<BenchRow> {
    let count = ctx.real("query_filtered_sort", "count");
    let limit = ctx.real("query_filtered_sort", "limit") as u32;
    let mut samples = Vec::with_capacity(count as usize);
    let mut rows = 0usize;
    let started = Instant::now();
    for i in 0..count {
        let t0 = Instant::now();
        let page = ctx
            .col
            .query()
            .where_eq("category", format!("cat-{}", i % ctx.env.categories()))
            .where_gte("score", i % 50)
            .sort("score", SortDirection::Desc)
            .limit(limit)
            .run(None)
            .await
            .must(&format!("query {i}"))?;
        samples.push(ms_since(t0));
        rows += page.items.len();
        let sorted = page.items.windows(2).all(|pair| match pair {
            [a, b] => a.data.score >= b.data.score,
            _ => true,
        });
        check(sorted, || format!("query {i} not sorted desc"))?;
    }
    Ok(row(
        "query_filtered_sort",
        samples,
        ms_since(started),
        count as u64,
        "queries",
        Extra::new().with("rows", rows),
    ))
}

async fn cursor_stream(ctx: &mut Ctx) -> BenchResult<BenchRow> {
    let docs = ctx.real("cursor_stream_1000", "docs");
    let limit = ctx.real("cursor_stream_1000", "limit") as u32;
    let mut samples = Vec::new();
    let mut seen = 0usize;
    let mut pages = 0usize;
    let started = Instant::now();
    let mut t0 = Instant::now();
    let stream = ctx
        .col
        .query()
        .where_eq("category", "bulk")
        .limit(limit)
        .include_total(false)
        .stream_pages(None);
    let mut stream = std::pin::pin!(stream);
    while let Some(page) = stream.next().await {
        samples.push(ms_since(t0));
        seen += page.must(&format!("stream page {pages}"))?.items.len();
        pages += 1;
        t0 = Instant::now();
    }
    let total_ms = ms_since(started);
    check(seen as i64 == docs, || {
        format!("cursor stream saw {seen} docs, expected {docs}")
    })?;
    Ok(row(
        "cursor_stream_1000",
        samples,
        total_ms,
        seen as u64,
        "docs",
        Extra::new().with("pages", pages).with("limit", limit),
    ))
}

#[derive(Default)]
struct Delivery {
    insert_issued: HashMap<i64, Instant>,
    insert_seen: HashMap<i64, Instant>,
    update_issued: HashMap<i64, Instant>,
    update_seen: HashMap<i64, Instant>,
}

impl Delivery {
    fn observe(&mut self, snapshot: &LiveSnapshot<Item>) {
        let t = Instant::now();
        for row in snapshot.items() {
            let Some(index) = row
                .data
                .title
                .strip_prefix("live-")
                .and_then(|n| n.parse::<i64>().ok())
            else {
                continue;
            };
            if self.insert_issued.contains_key(&index) {
                self.insert_seen.entry(index).or_insert(t);
            }
            let marker = row.data.views.unwrap_or(0) - 50_000;
            if marker >= 0 && self.update_issued.contains_key(&marker) {
                self.update_seen.entry(marker).or_insert(t);
            }
        }
    }
}

fn spawn_observer(
    query: &LiveQuery<Item>,
    state: Arc<Mutex<Delivery>>,
) -> tokio::task::JoinHandle<()> {
    let mut rx = query.receiver();
    tokio::spawn(async move {
        while rx.changed().await.is_ok() {
            let snapshot = rx.borrow_and_update().clone();
            state
                .lock()
                .unwrap_or_else(PoisonError::into_inner)
                .observe(&snapshot);
        }
    })
}

async fn live_delivery(ctx: &mut Ctx) -> BenchResult<BenchRow> {
    let inserts = ctx.real("live_e2e_delivery", "inserts");
    let updates = ctx.real("live_e2e_delivery", "updates");
    let timeout = Duration::from_millis(ctx.real("live_e2e_delivery", "timeoutMs") as u64);
    let session = ctx.db.live(LiveSessionOptions::default());
    let options = LiveQueryOptions {
        filter: Some(Filter::eq("category", "live")),
        limit: Some(500),
        ..LiveQueryOptions::default()
    };
    let query = session.query::<Item>(&ctx.env.collection, options);
    let state = Arc::new(Mutex::new(Delivery::default()));
    let observer = spawn_observer(&query, state.clone());
    let result = async {
        let ready = Instant::now();
        while query.status() != LiveStatus::Live {
            check(ready.elapsed() < timeout, || {
                format!("live query never became live (status {:?})", query.status())
            })?;
            tokio::time::sleep(Duration::from_millis(5)).await;
        }
        let mut ids = Vec::with_capacity(inserts as usize);
        let started = Instant::now();
        for i in 0..inserts {
            state
                .lock()
                .unwrap_or_else(PoisonError::into_inner)
                .insert_issued
                .insert(i, Instant::now());
            let mut item = Item::of(i, ctx.env.categories(), Some("live"));
            item.title = format!("live-{i}");
            item.views = Some(0);
            ids.push(
                ctx.col
                    .insert(&item, None)
                    .await
                    .must(&format!("live insert {i}"))?
                    .id,
            );
        }
        for i in 0..updates {
            state
                .lock()
                .unwrap_or_else(PoisonError::into_inner)
                .update_issued
                .insert(i, Instant::now());
            let id = ids
                .get((i as usize) % ids.len().max(1))
                .cloned()
                .unwrap_or_default();
            ctx.col
                .update(&id, &json!({ "views": 50_000 + i }), None)
                .await
                .must(&format!("live update {i}"))?;
        }
        let deadline = Instant::now();
        loop {
            let (ins, upd) = {
                let mut guard = state.lock().unwrap_or_else(PoisonError::into_inner);
                guard.observe(&query.get());
                (
                    guard.insert_seen.len() as i64,
                    guard.update_seen.len() as i64,
                )
            };
            if ins >= inserts && upd >= updates {
                break;
            }
            check(deadline.elapsed() < timeout, || {
                format!("live delivery stalled: {ins}/{inserts} inserts, {upd}/{updates} updates")
            })?;
            tokio::time::sleep(Duration::from_millis(2)).await;
        }
        let guard = state.lock().unwrap_or_else(PoisonError::into_inner);
        let mut samples = Vec::with_capacity((inserts + updates) as usize);
        let mut last = started;
        for (issued, seen) in [
            (&guard.insert_issued, &guard.insert_seen),
            (&guard.update_issued, &guard.update_seen),
        ] {
            for (key, at) in seen {
                let from = issued.get(key).copied().unwrap_or(*at);
                samples.push(ms_between(from, *at));
                last = last.max(*at);
            }
        }
        let extra = Extra::new()
            .with("inserts", inserts)
            .with("updates", updates)
            .with("debounceMs", 16);
        Ok(row(
            "live_e2e_delivery",
            samples,
            ms_between(started, last),
            (inserts + updates) as u64,
            "events",
            extra,
        ))
    }
    .await;
    query.close();
    session.close();
    observer.abort();
    result
}

async fn warmup(col: &Collection<Item>) -> BenchResult<()> {
    for _ in 0..20 {
        col.query()
            .where_eq("category", "warmup")
            .limit(1)
            .run(None)
            .await
            .must("warmup query")?;
    }
    Ok(())
}

async fn seed(ctx: &mut Ctx) -> BenchResult<()> {
    for i in 0..50 {
        let doc = ctx
            .col
            .insert(&Item::of(i, ctx.env.categories(), None), None)
            .await
            .must("seed insert")?;
        ctx.ids.push(doc.id);
    }
    Ok(())
}

fn abort_rest(results: &mut Vec<BenchRow>, rest: &[&str], error: &str) {
    for name in rest {
        log(&format!("  {name:<22} FAILED {error}"));
        results.push(failed_result(name, "real", error));
    }
}

fn fmt_ms(value: Option<f64>) -> String {
    value.map_or_else(|| "null".to_string(), |v| v.to_string())
}

pub async fn run_real(env: &BenchEnv, db: Database) -> Vec<BenchRow> {
    let col = db.collection::<Item>(&env.collection);
    let mut ctx = Ctx {
        env: env.clone(),
        db: db.clone(),
        col: col.clone(),
        ids: Vec::new(),
    };
    let names: Vec<&str> = [
        "crud_seq_insert",
        "crud_seq_get",
        "crud_seq_update",
        "crud_concurrent_32",
        "bulk_insert_250",
        "query_filtered_sort",
        "cursor_stream_1000",
        "live_e2e_delivery",
    ]
    .into_iter()
    .filter(|name| env.wants(name))
    .collect();
    let mut results = Vec::new();
    if let Err(error) = warmup(&col).await {
        abort_rest(&mut results, &names, &format!("real suite aborted: {error}"));
        return results;
    }
    for (index, name) in names.iter().copied().enumerate() {
        if ctx.ids.is_empty() && name != "crud_seq_insert" {
            if let Err(error) = seed(&mut ctx).await {
                let rest = names.get(index..).unwrap_or_default();
                abort_rest(&mut results, rest, &format!("real suite aborted: {error}"));
                return results;
            }
        }
        let outcome = match name {
            "crud_seq_insert" => seq_insert(&mut ctx).await,
            "crud_seq_get" => seq_get(&mut ctx).await,
            "crud_seq_update" => seq_update(&mut ctx).await,
            "crud_concurrent_32" => concurrent(&mut ctx).await,
            "bulk_insert_250" => bulk_insert(&mut ctx).await,
            "query_filtered_sort" => query_filtered(&mut ctx).await,
            "cursor_stream_1000" => cursor_stream(&mut ctx).await,
            _ => live_delivery(&mut ctx).await,
        };
        match outcome {
            Ok(result) => {
                log(&format!(
                    "  {name:<22} {:>10} {}/s  p50 {}ms  p95 {}ms",
                    result.ops_per_sec,
                    result.unit,
                    fmt_ms(result.p50_ms),
                    fmt_ms(result.p95_ms)
                ));
                results.push(result);
            }
            Err(error) => {
                log(&format!("  {name:<22} FAILED {error}"));
                results.push(failed_result(name, "real", &error));
            }
        }
    }
    results
}
