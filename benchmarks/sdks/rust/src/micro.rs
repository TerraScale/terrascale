use std::sync::Arc;
use std::time::{Duration, Instant};
use terrascale_sdk::live::{LiveAggregateOptions, LiveQueryOptions};
use terrascale_sdk::{
    AggregateFunction, AggregateMetric, AggregateRequest, BookmarkRef, ClientOptions, Database,
    LiveQuery, LiveSessionOptions, LiveSnapshot, LiveStatus, SortDirection, SubscribeOptions, SubscriptionEvent,
    TerraScaleClient,
};

use crate::fake::{handler, FixtureHandler, Route};
use terrascale_sdk::handler::Bytes;
use crate::items::{Item, Must};
use crate::report::{
    check, failed_result, latency_result, log, ms_between, ms_since, BenchEnv, BenchResult,
    BenchRow, Extra, Latency, Manifest,
};

const LIVE_TIMEOUT: Duration = Duration::from_secs(120);
const LIVE_CHUNK: usize = 16_384;
const TRANSPORT: &str = "in-process-handler";

fn micro_row(
    name: &str,
    total_ms: f64,
    ops: u64,
    unit: &str,
    extra: Extra,
    bytes: Option<u64>,
) -> BenchRow {
    latency_result(Latency {
        name,
        kind: "micro",
        samples: Vec::new(),
        total_ms,
        ops,
        unit,
        extra,
        bytes,
    })
}

fn read_file(path: &str) -> BenchResult<Vec<u8>> {
    std::fs::read(path).map_err(|e| format!("read {path}: {e}"))
}

fn fake_db(fixture: Arc<FixtureHandler>) -> BenchResult<Database> {
    let options = ClientOptions::new("http://bench.invalid")
        .api_key("tsk_bench")
        .timeout(None)
        .handler(handler(fixture));
    let client = TerraScaleClient::new(options).must("fake client")?;
    Ok(client.db_for_project("proj_bench", "benchdb"))
}

fn is_events(_method: &str, path: &str) -> bool {
    path.ends_with("/events")
}

fn is_live(method: &str, path: &str) -> bool {
    method == "POST" && path.ends_with("/live")
}

fn fake(route: Route, body: &Bytes, chunk: usize) -> BenchResult<Database> {
    fake_db(FixtureHandler::new(route, body.clone(), chunk))
}

async fn sse_once(
    manifest: &Manifest,
    body: &Bytes,
    chunk: usize,
) -> BenchResult<(u64, u64, f64)> {
    let db = fake(is_events, body, chunk)?;
    let started = Instant::now();
    let options = SubscribeOptions {
        reconnect: false,
        idle_timeout: None,
        ..SubscribeOptions::default()
    };
    let mut subscription = db
        .collection::<Item>(&manifest.sse.collection)
        .subscribe(options)
        .must("subscribe")?;
    let mut events = 0u64;
    let mut documents = 0u64;
    while let Some(event) = subscription.next().await {
        events += 1;
        if matches!(&event, SubscriptionEvent::Change(change) if change.document.is_some()) {
            documents += 1;
        }
    }
    let ms = ms_since(started);
    if let Some(error) = subscription.error().filter(|e| e.code != "stream_ended") {
        log(&format!(
            "  sse subscription ended with {} {}",
            error.code, error.message
        ));
    }
    Ok((events, documents, ms))
}

async fn sse_parse(env: &BenchEnv, manifest: &Manifest) -> BenchResult<BenchRow> {
    let chunk = env.workload.micro("micro_sse_parse", "chunkBytes") as usize;
    let bytes = read_file(&manifest.sse.file)?;
    let body = Bytes::from(bytes);
    sse_once(manifest, &body, chunk).await?;
    let (events, documents, ms) = sse_once(manifest, &body, chunk).await?;
    check(events == manifest.sse.frames, || {
        format!(
            "sse parse produced {events} events, expected {}",
            manifest.sse.frames
        )
    })?;
    let extra = Extra::new()
        .with("bytes", body.len())
        .with("chunkBytes", chunk)
        .with("documents", documents)
        .with("transport", TRANSPORT);
    Ok(micro_row(
        "micro_sse_parse",
        ms,
        events,
        "frames",
        extra,
        Some(body.len() as u64),
    ))
}

fn fast_session() -> LiveSessionOptions {
    LiveSessionOptions {
        debounce: Duration::ZERO,
        verify_digests: false,
        idle_timeout: None,
        max_reconnect_attempts: Some(0),
        ..LiveSessionOptions::default()
    }
}

async fn await_marker<T, F>(
    query: &LiveQuery<T>,
    what: &str,
    mut done: F,
) -> BenchResult<(Instant, u64)>
where
    F: FnMut(&LiveSnapshot<T>) -> BenchResult<bool>,
{
    let mut rx = query.receiver();
    let deadline = Instant::now() + LIVE_TIMEOUT;
    let mut reads = 0u64;
    loop {
        {
            let snapshot = rx.borrow_and_update().clone();
            reads += 1;
            if done(&snapshot)? {
                return Ok((Instant::now(), reads));
            }
            check(snapshot.status != LiveStatus::Error, || {
                format!(
                    "{what} errored: {}",
                    snapshot
                        .error
                        .as_ref()
                        .map(|e| e.message.clone())
                        .unwrap_or_default()
                )
            })?;
            check(snapshot.status != LiveStatus::Closed, || {
                format!("{what} closed before the end marker")
            })?;
        }
        let remaining = deadline.saturating_duration_since(Instant::now());
        match tokio::time::timeout(remaining, rx.changed()).await {
            Ok(Ok(())) => {}
            Ok(Err(_)) => return Err(format!("{what} channel closed before the end marker")),
            Err(_) => return Err(format!("{what} stream never delivered the end marker")),
        }
    }
}

async fn live_patch_once(manifest: &Manifest, body: &Bytes) -> BenchResult<(f64, u64, usize)> {
    let db = fake(is_live, body, LIVE_CHUNK)?;
    let session = db.live(fast_session());
    let started = Instant::now();
    let options = LiveQueryOptions {
        name: Some(manifest.live.query.clone()),
        ..LiveQueryOptions::default()
    };
    let query = session.query::<Item>(&manifest.live.collection, options);
    let mut rows = 0usize;
    let outcome = await_marker(&query, "live patch", |snapshot| {
        if snapshot.items().iter().any(|row| row.id == "__end__") {
            rows = snapshot.len();
            return Ok(true);
        }
        Ok(false)
    })
    .await;
    query.close();
    session.close();
    let (at, reads) = outcome?;
    Ok((ms_between(started, at), reads, rows))
}

async fn live_patch(manifest: &Manifest) -> BenchResult<BenchRow> {
    let body = Bytes::from(read_file(&manifest.live.file)?);
    live_patch_once(manifest, &body).await?;
    let (ms, reads, rows) = live_patch_once(manifest, &body).await?;
    check(rows as u64 == manifest.live.final_rows, || {
        format!(
            "live patch ended with {rows} rows, expected {}",
            manifest.live.final_rows
        )
    })?;
    let extra = Extra::new()
        .with("rows", manifest.live.rows)
        .with("finalRows", rows)
        .with("coalescedReads", reads)
        .with("bytes", body.len())
        .with("transport", TRANSPORT);
    Ok(micro_row(
        "micro_live_patch",
        ms,
        manifest.live.deltas,
        "deltas",
        extra,
        Some(body.len() as u64),
    ))
}

async fn aggregate_once(manifest: &Manifest, body: &Bytes) -> BenchResult<(f64, u64)> {
    let db = fake(is_live, body, LIVE_CHUNK)?;
    let session = db.live(fast_session());
    let started = Instant::now();
    let options = LiveAggregateOptions {
        name: Some(manifest.aggregate.query.clone()),
        aggregate: AggregateRequest {
            filter: None,
            group_by: Some(vec!["category".to_string()]),
            metrics: Some(vec![
                AggregateMetric::new("n", AggregateFunction::Count, None),
                AggregateMetric::new("v", AggregateFunction::Sum, Some("views")),
            ]),
            ..Default::default()
        },
    };
    let query = session.aggregate(&manifest.aggregate.collection, options);
    let expected = manifest.aggregate.rows as usize;
    let outcome = await_marker(&query, "aggregate", |snapshot| {
        let Some(rows) = snapshot.aggregate_rows.as_ref() else {
            return Ok(false);
        };
        let first = rows
            .first()
            .and_then(|row| row.get("category"))
            .and_then(|v| v.as_str());
        if first != Some("__end__") {
            return Ok(false);
        }
        check(rows.len() == expected, || {
            format!("aggregate frame had {} rows", rows.len())
        })?;
        Ok(true)
    })
    .await;
    query.close();
    session.close();
    let (at, reads) = outcome?;
    Ok((ms_between(started, at), reads))
}

async fn aggregate_diff(manifest: &Manifest) -> BenchResult<BenchRow> {
    let body = Bytes::from(read_file(&manifest.aggregate.file)?);
    aggregate_once(manifest, &body).await?;
    let (ms, reads) = aggregate_once(manifest, &body).await?;
    let extra = Extra::new()
        .with("rowsPerFrame", manifest.aggregate.rows)
        .with("coalescedReads", reads)
        .with("bytes", body.len())
        .with("transport", TRANSPORT);
    Ok(micro_row(
        "micro_aggregate_diff",
        ms,
        manifest.aggregate.frames,
        "frames",
        extra,
        Some(body.len() as u64),
    ))
}

fn bookmark_pass(lines: &[&str], count: usize) -> (f64, u64, String) {
    let mut current: Option<BookmarkRef<'_>> = None;
    let mut updates = 0u64;
    let started = Instant::now();
    for i in 0..count {
        let Some(line) = lines.get(i % lines.len()) else {
            continue;
        };
        if let Some(candidate) = BookmarkRef::parse(line) {
            if candidate.is_newer_than(current.as_ref()) {
                current = Some(candidate);
                updates += 1;
            }
        }
    }
    let ms = ms_since(started);
    let last = current
        .map(|c| format!("{}:{}:{}", c.origin_node, c.seq, c.hlc))
        .unwrap_or_default();
    (ms, updates, last)
}

fn bookmark_observe(env: &BenchEnv, manifest: &Manifest) -> BenchResult<BenchRow> {
    let text = std::fs::read_to_string(&manifest.bookmarks.file)
        .map_err(|e| format!("read bookmarks: {e}"))?;
    let lines: Vec<&str> = text.split('\n').filter(|l| !l.is_empty()).collect();
    check(!lines.is_empty(), || {
        "bookmarks fixture is empty".to_string()
    })?;
    let count = env.workload.micro("micro_bookmark_observe", "count") as usize;
    bookmark_pass(&lines, count / 10);
    let (ms, updates, last) = bookmark_pass(&lines, count);
    let extra = Extra::new().with("updates", updates).with("final", last);
    Ok(micro_row(
        "micro_bookmark_observe",
        ms,
        count as u64,
        "observations",
        extra,
        None,
    ))
}

fn query_pass(env: &BenchEnv, count: usize) -> BenchResult<(f64, u64)> {
    let client =
        TerraScaleClient::new(ClientOptions::new("http://bench.invalid").api_key("tsk_bench"))
            .must("client")?;
    let col = client
        .db_for_project("proj_bench", "benchdb")
        .collection::<Item>(&env.collection);
    let categories: Vec<String> = (0..env.categories()).map(|i| format!("cat-{i}")).collect();
    let mut bytes = 0u64;
    let started = Instant::now();
    for i in 0..count {
        let category = categories
            .get(i % categories.len().max(1))
            .map_or("cat-0", String::as_str);
        let request = col
            .query()
            .where_eq("category", category)
            .where_gte("score", (i % 50) as i64)
            .where_lt("views", 900)
            .where_is_not_null("title")
            .sort("score", SortDirection::Desc)
            .sort("views", SortDirection::Asc)
            .limit(20)
            .offset((i % 3) as u32)
            .into_request();
        let encoded = request
            .encode()
            .map_err(|e| format!("encode query: {}", e.message))?;
        bytes += encoded.len() as u64;
    }
    Ok((ms_since(started), bytes))
}

fn query_build(env: &BenchEnv) -> BenchResult<BenchRow> {
    let count = env.workload.micro("micro_query_build", "count") as usize;
    query_pass(env, count / 10)?;
    let (ms, bytes) = query_pass(env, count)?;
    Ok(micro_row(
        "micro_query_build",
        ms,
        count as u64,
        "queries",
        Extra::new().with("jsonBytes", bytes),
        Some(bytes),
    ))
}

pub async fn run_micro(env: &BenchEnv) -> Vec<BenchRow> {
    let manifest = match env.manifest() {
        Ok(manifest) => Some(manifest),
        Err(error) => {
            log(&format!("  manifest unavailable: {error}"));
            None
        }
    };
    let names = [
        "micro_sse_parse",
        "micro_live_patch",
        "micro_aggregate_diff",
        "micro_bookmark_observe",
        "micro_query_build",
    ];
    let mut results = Vec::new();
    for name in names {
        if !env.wants(name) {
            continue;
        }
        let outcome = match (name, manifest.as_ref()) {
            ("micro_query_build", _) => query_build(env),
            (_, None) => Err("fixture manifest missing".to_string()),
            ("micro_sse_parse", Some(m)) => sse_parse(env, m).await,
            ("micro_live_patch", Some(m)) => live_patch(m).await,
            ("micro_aggregate_diff", Some(m)) => aggregate_diff(m).await,
            (_, Some(m)) => bookmark_observe(env, m),
        };
        match outcome {
            Ok(result) => {
                let mb = result
                    .mb_per_sec
                    .map(|m| format!("  {m} MB/s"))
                    .unwrap_or_default();
                log(&format!(
                    "  {name:<22} {:>12} {}/s{mb}",
                    result.ops_per_sec, result.unit
                ));
                results.push(result);
            }
            Err(error) => {
                log(&format!("  {name:<22} FAILED {error}"));
                results.push(failed_result(name, "micro", &error));
            }
        }
    }
    results
}
