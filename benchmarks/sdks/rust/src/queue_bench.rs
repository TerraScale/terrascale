use crate::queue_bench_plain::{PlainAckItem, PlainQueueClient};
use serde::{Deserialize, Serialize};
use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
use terrascale_sdk::{
    ClientOptions, Database, QueueMessage, ReceiveOptions, TerraScaleClient,
};
use tokio::sync::Mutex;

use crate::alloc_counter::alloc_snapshot;
use crate::queue_bench_consume::{bench_consume, bench_wakeup};
use crate::report::{percentile, round};

#[derive(Debug, Clone, Serialize, Deserialize)]
pub(crate) struct QueuePayload {
    pub(crate) seq: String,
    pub(crate) tag: String,
    pub(crate) pad: String,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct QueueBenchResult {
    sdk: &'static str,
    variant: String,
    run: i32,
    scenario: String,
    payload_bytes: usize,
    messages: i64,
    total_ms: f64,
    msgs_per_sec: f64,
    p50_ms: Option<f64>,
    p95_ms: Option<f64>,
    p99_ms: Option<f64>,
    cpu_ms: f64,
    cpu_us_per_msg: f64,
    allocs_per_msg: f64,
    alloc_bytes_per_msg: f64,
    verified: bool,
    acknowledged: i64,
    #[serde(skip_serializing_if = "Option::is_none")]
    error: Option<String>,
}

pub(crate) struct QueueBenchEnv {
    pub(crate) url: String,
    pub(crate) api_key: String,
    pub(crate) project_id: Option<String>,
    pub(crate) database: String,
    variant: String,
    label: String,
    run: i32,
    pub(crate) secs: f64,
    payloads: Vec<usize>,
    scenarios: Vec<String>,
}

#[derive(Clone, Copy)]
pub(crate) struct Snap {
    cpu_ms: f64,
    allocs: u64,
    bytes: u64,
}

pub(crate) fn read_cpu_ms() -> f64 {
    let Ok(stat) = std::fs::read_to_string("/proc/self/stat") else {
        return 0.0;
    };
    let Some(pos) = stat.rfind(')') else {
        return 0.0;
    };
    let fields: Vec<&str> = stat[pos + 1..].split_whitespace().collect();
    if fields.len() <= 13 {
        return 0.0;
    }
    let utime: f64 = fields[11].parse().unwrap_or(0.0);
    let stime: f64 = fields[12].parse().unwrap_or(0.0);
    (utime + stime) * 10.0
}

pub(crate) fn take_snap() -> Snap {
    let (allocs, bytes) = alloc_snapshot();
    Snap {
        cpu_ms: read_cpu_ms(),
        allocs,
        bytes,
    }
}

pub(crate) fn diff_snap(a: Snap, b: Snap, msgs: i64) -> (f64, f64, f64, f64) {
    let cpu_ms = (b.cpu_ms - a.cpu_ms).max(0.0);
    if msgs <= 0 {
        return (round(cpu_ms, 3), 0.0, 0.0, 0.0);
    }
    let denom = msgs as f64;
    (
        round(cpu_ms, 3),
        round(cpu_ms * 1000.0 / denom, 2),
        round(b.allocs.saturating_sub(a.allocs) as f64 / denom, 2),
        round(b.bytes.saturating_sub(a.bytes) as f64 / denom, 1),
    )
}

pub(crate) fn make_pad(tag: &str, target_bytes: usize) -> Result<String, String> {
    let base = QueuePayload {
        seq: "00000000".to_string(),
        tag: tag.to_string(),
        pad: String::new(),
    };
    let raw = serde_json::to_vec(&base).map_err(|e| e.to_string())?;
    let pad_len = target_bytes
        .checked_sub(raw.len())
        .ok_or_else(|| format!("target {target_bytes} < base {}", raw.len()))?;
    Ok("x".repeat(pad_len))
}

pub(crate) fn verify_payload(p: &QueuePayload, tag: &str, pad: &str) -> Result<usize, String> {
    if p.tag != tag {
        return Err(format!("tag mismatch: got {} want {tag}", p.tag));
    }
    if p.pad.len() != pad.len() || p.pad != pad {
        return Err(format!(
            "pad mismatch: got len {} want {}",
            p.pad.len(),
            pad.len()
        ));
    }
    p.seq
        .parse::<usize>()
        .map_err(|e| format!("bad seq {}: {e}", p.seq))
}

fn drain_count_for(env: &QueueBenchEnv, scenario: &str, size: usize) -> usize {
    let mut base = (env.secs * 400.0) as usize;
    match scenario {
        "recv_ack_1" => base = (env.secs * 250.0) as usize,
        "recv_ack_64" => base = (env.secs * 1500.0) as usize,
        "consume_1" => base = (env.secs * 300.0) as usize,
        "consume_16" => base = (env.secs * 1500.0) as usize,
        "consume_64" => base = (env.secs * 2500.0) as usize,
        _ => {}
    }
    if size >= 4096 {
        base = (base * 2 / 3).max(100);
    }
    base.clamp(100, 8000)
}

pub(crate) fn finish_samples(samples: &mut [f64]) -> (Option<f64>, Option<f64>, Option<f64>) {
    if samples.is_empty() {
        return (None, None, None);
    }
    samples.sort_by(f64::total_cmp);
    (
        Some(round(percentile(samples, 50.0), 4)),
        Some(round(percentile(samples, 95.0), 4)),
        Some(round(percentile(samples, 99.0), 4)),
    )
}

pub(crate) async fn prefill(plain: &PlainQueueClient, total: usize, tag: &str, pad: &str) -> Result<(), String> {
    let mut start = 0usize;
    while start < total {
        let n = (total - start).min(100);
        let batch: Vec<QueuePayload> = (0..n)
            .map(|i| QueuePayload {
                seq: format!("{:08}", start + i),
                tag: tag.to_string(),
                pad: pad.to_string(),
            })
            .collect();
        plain.send_batch(&batch).await?;
        start += n;
    }
    Ok(())
}

pub(crate) async fn bench_send(
    env: &QueueBenchEnv,
    plain: &PlainQueueClient,
    q: &terrascale_sdk::Queue,
    use_plain: bool,
    callers: usize,
    tag: &str,
    pad: &str,
) -> Result<(i64, f64, Vec<f64>, i64, bool, Snap, Snap), String> {
    let warm = QueuePayload {
        seq: "00000000".to_string(),
        tag: tag.to_string(),
        pad: pad.to_string(),
    };
    for _ in 0..callers.min(8) {
        if use_plain {
            plain.send(&warm).await?;
        } else {
            q.send(&warm, None, None)
                .await
                .map_err(|e| format!("{} {}", e.code, e.message))?;
        }
    }
    let deadline = Instant::now() + Duration::from_secs_f64(env.secs);
    let seq = Arc::new(AtomicI64::new(0));
    let samples = Arc::new(Mutex::new(Vec::<f64>::new()));
    let first_err = Arc::new(Mutex::new(None::<String>));
    let snap0 = take_snap();
    let t_start = Instant::now();
    let mut handles = Vec::with_capacity(callers);
    for _ in 0..callers {
        let plain = plain.clone();
        let q = q.clone();
        let seq = seq.clone();
        let samples = samples.clone();
        let first_err = first_err.clone();
        let tag = tag.to_string();
        let pad = pad.to_string();
        handles.push(tokio::spawn(async move {
            let mut local = Vec::with_capacity(256);
            while Instant::now() < deadline {
                if first_err.lock().await.is_some() {
                    break;
                }
                let n = seq.fetch_add(1, Ordering::Relaxed) + 1;
                let p = QueuePayload {
                    seq: format!("{n:08}"),
                    tag: tag.clone(),
                    pad: pad.clone(),
                };
                let t0 = Instant::now();
                let res = if use_plain {
                    plain.send(&p).await
                } else {
                    q.send(&p, None, None)
                        .await
                        .map(|_| ())
                        .map_err(|e| format!("{} {}", e.code, e.message))
                };
                if let Err(err) = res {
                    let mut guard = first_err.lock().await;
                    if guard.is_none() {
                        *guard = Some(err);
                    }
                    break;
                }
                local.push(t0.elapsed().as_secs_f64() * 1000.0);
            }
            samples.lock().await.extend(local);
        }));
    }
    for h in handles {
        let _ = h.await;
    }
    let total_ms = t_start.elapsed().as_secs_f64() * 1000.0;
    let snap1 = take_snap();
    if let Some(err) = first_err.lock().await.take() {
        return Err(err);
    }
    let sent = seq.load(Ordering::Relaxed);
    let check_count = sent.min(200) as usize;
    let mut checked = 0usize;
    let mut verified = true;
    while checked < check_count {
        let ds = plain.receive((check_count - checked).min(50) as u32, 0).await?;
        if ds.is_empty() {
            verified = false;
            break;
        }
        let mut items = Vec::with_capacity(ds.len());
        for d in ds {
            verify_payload(&d.body, tag, pad)?;
            items.push(PlainAckItem {
                id: d.id,
                lease: d.lease,
            });
        }
        plain.ack_batch(&items).await?;
        checked += items.len();
    }
    let all_samples = samples.lock().await.clone();
    Ok((sent, total_ms, all_samples, check_count as i64, verified, snap0, snap1))
}

pub(crate) async fn bench_send_batch(
    env: &QueueBenchEnv,
    plain: &PlainQueueClient,
    q: &terrascale_sdk::Queue,
    use_plain: bool,
    batch_size: usize,
    tag: &str,
    pad: &str,
) -> Result<(i64, f64, Vec<f64>, i64, bool, Snap, Snap), String> {
    let warm: Vec<QueuePayload> = (0..batch_size)
        .map(|i| QueuePayload {
            seq: format!("{i:08}"),
            tag: tag.to_string(),
            pad: pad.to_string(),
        })
        .collect();
    if use_plain {
        plain.send_batch(&warm).await?;
    } else {
        let msgs: Vec<QueueMessage<QueuePayload>> = warm.into_iter().map(QueueMessage::new).collect();
        q.send_batch(&msgs, None)
            .await
            .map_err(|e| format!("{} {}", e.code, e.message))?;
    }
    let deadline = Instant::now() + Duration::from_secs_f64(env.secs);
    let mut seq = 0i64;
    let mut samples = Vec::with_capacity(256);
    let snap0 = take_snap();
    let t_start = Instant::now();
    while Instant::now() < deadline {
        let mut payloads = Vec::with_capacity(batch_size);
        for _ in 0..batch_size {
            seq += 1;
            payloads.push(QueuePayload {
                seq: format!("{seq:08}"),
                tag: tag.to_string(),
                pad: pad.to_string(),
            });
        }
        let t0 = Instant::now();
        if use_plain {
            plain.send_batch(&payloads).await?;
        } else {
            let msgs: Vec<QueueMessage<QueuePayload>> =
                payloads.into_iter().map(QueueMessage::new).collect();
            let receipts = q
                .send_batch(&msgs, None)
                .await
                .map_err(|e| format!("{} {}", e.code, e.message))?;
            if receipts.len() != batch_size {
                return Err(format!(
                    "send_batch returned {} receipts, want {batch_size}",
                    receipts.len()
                ));
            }
        }
        samples.push(t0.elapsed().as_secs_f64() * 1000.0);
    }
    let total_ms = t_start.elapsed().as_secs_f64() * 1000.0;
    let snap1 = take_snap();
    let ds = plain.receive(batch_size as u32, 0).await?;
    let mut items = Vec::with_capacity(ds.len());
    for d in ds {
        verify_payload(&d.body, tag, pad)?;
        items.push(PlainAckItem {
            id: d.id,
            lease: d.lease,
        });
    }
    if !items.is_empty() {
        plain.ack_batch(&items).await?;
    }
    let verified = items.len() == batch_size;
    Ok((seq, total_ms, samples, items.len() as i64, verified, snap0, snap1))
}

pub(crate) async fn bench_recv_ack(
    plain: &PlainQueueClient,
    q: &terrascale_sdk::Queue,
    use_plain: bool,
    callers: usize,
    total: usize,
    tag: &str,
    pad: &str,
) -> Result<(i64, f64, Vec<f64>, i64, bool, Snap, Snap), String> {
    prefill(plain, total, tag, pad).await?;
    let seen: Arc<Vec<AtomicBool>> = Arc::new((0..total).map(|_| AtomicBool::new(false)).collect());
    let received = Arc::new(AtomicI64::new(0));
    let samples = Arc::new(Mutex::new(Vec::<f64>::new()));
    let first_err = Arc::new(Mutex::new(None::<String>));
    let snap0 = take_snap();
    let t_start = Instant::now();
    let mut handles = Vec::with_capacity(callers);
    for _ in 0..callers {
        let plain = plain.clone();
        let q = q.clone();
        let seen = seen.clone();
        let received = received.clone();
        let samples = samples.clone();
        let first_err = first_err.clone();
        let tag = tag.to_string();
        let pad = pad.to_string();
        handles.push(tokio::spawn(async move {
            let mut local = Vec::with_capacity((total / callers).max(16));
            while received.load(Ordering::Relaxed) < total as i64 {
                if first_err.lock().await.is_some() {
                    break;
                }
                let t0 = Instant::now();
                let body = if use_plain {
                    let mut ds = match plain.receive(1, 0).await {
                        Ok(ds) => ds,
                        Err(e) => {
                            let mut g = first_err.lock().await;
                            if g.is_none() {
                                *g = Some(e);
                            }
                            break;
                        }
                    };
                    let Some(d) = ds.pop() else {
                        break;
                    };
                    if let Err(e) = plain.ack(&d.id, &d.lease).await {
                        let mut g = first_err.lock().await;
                        if g.is_none() {
                            *g = Some(e);
                        }
                        break;
                    }
                    d.body
                } else {
                    let opts = ReceiveOptions {
                        limit: Some(1),
                        ..Default::default()
                    };
                    let mut ds = match q.receive::<QueuePayload>(&opts, None).await {
                        Ok(ds) => ds,
                        Err(e) => {
                            let mut g = first_err.lock().await;
                            if g.is_none() {
                                *g = Some(format!("{} {}", e.code, e.message));
                            }
                            break;
                        }
                    };
                    let Some(d) = ds.pop() else {
                        break;
                    };
                    if let Err(e) = q.ack(&d.id, &d.lease, None).await {
                        let mut g = first_err.lock().await;
                        if g.is_none() {
                            *g = Some(format!("{} {}", e.code, e.message));
                        }
                        break;
                    }
                    d.body
                };
                local.push(t0.elapsed().as_secs_f64() * 1000.0);
                match verify_payload(&body, &tag, &pad) {
                    Ok(idx) if idx < total && !seen[idx].swap(true, Ordering::Relaxed) => {
                        received.fetch_add(1, Ordering::Relaxed);
                    }
                    Ok(idx) => {
                        let mut g = first_err.lock().await;
                        if g.is_none() {
                            *g = Some(format!("dup or out-of-range seq {idx}"));
                        }
                        break;
                    }
                    Err(e) => {
                        let mut g = first_err.lock().await;
                        if g.is_none() {
                            *g = Some(e);
                        }
                        break;
                    }
                }
            }
            samples.lock().await.extend(local);
        }));
    }
    for h in handles {
        let _ = h.await;
    }
    let total_ms = t_start.elapsed().as_secs_f64() * 1000.0;
    let snap1 = take_snap();
    if let Some(err) = first_err.lock().await.take() {
        return Err(err);
    }
    let st = plain.stats().await?;
    let got = received.load(Ordering::Relaxed);
    let verified =
        got == total as i64 && st.ready == 0 && st.in_flight == 0 && st.dead == 0 && st.acknowledged == total as i64;
    let all_samples = samples.lock().await.clone();
    Ok((got, total_ms, all_samples, st.acknowledged, verified, snap0, snap1))
}


fn parse_env() -> Result<QueueBenchEnv, String> {
    let req = |k: &str| {
        std::env::var(k)
            .ok()
            .filter(|v| !v.is_empty())
            .ok_or_else(|| format!("missing {k}"))
    };
    let secs = std::env::var("TS_QUEUE_SECS")
        .ok()
        .and_then(|v| v.parse::<f64>().ok())
        .filter(|&v| v > 0.0)
        .unwrap_or(3.0);
    let run = std::env::var("TS_QUEUE_RUN")
        .ok()
        .and_then(|v| v.parse::<i32>().ok())
        .unwrap_or(1);
    let variant = std::env::var("TS_QUEUE_VARIANT")
        .ok()
        .filter(|v| !v.is_empty())
        .unwrap_or_else(|| "sdk".to_string());
    let label = std::env::var("TS_QUEUE_LABEL")
        .ok()
        .filter(|v| !v.is_empty())
        .unwrap_or_else(|| variant.clone());
    let payloads = match std::env::var("TS_QUEUE_PAYLOADS") {
        Ok(s) if !s.trim().is_empty() => s
            .split(',')
            .map(|p| p.trim().parse::<usize>().map_err(|e| e.to_string()))
            .collect::<Result<Vec<_>, _>>()?,
        _ => vec![256, 4096],
    };
    let scenarios = match std::env::var("TS_QUEUE_SCENARIOS") {
        Ok(s) if !s.trim().is_empty() => s
            .split(',')
            .map(|p| p.trim().to_string())
            .filter(|p| !p.is_empty())
            .collect(),
        _ => vec![
            "send_1", "send_64", "send_batch_100", "recv_ack_1", "recv_ack_64",
            "consume_1", "consume_16", "consume_64", "wakeup",
        ]
        .into_iter()
        .map(str::to_string)
        .collect(),
    };
    Ok(QueueBenchEnv {
        url: req("TS_URL")?,
        api_key: req("TS_KEY")?,
        project_id: std::env::var("TS_PROJECT").ok().filter(|v| !v.is_empty()),
        database: req("TS_DB")?,
        variant,
        label,
        run,
        secs,
        payloads,
        scenarios,
    })
}

async fn run_one(env: &QueueBenchEnv, db: &Database, scenario: &str, size: usize) -> QueueBenchResult {
    let mut res = QueueBenchResult {
        sdk: "rust",
        variant: env.label.clone(),
        run: env.run,
        scenario: scenario.to_string(),
        payload_bytes: size,
        messages: 0,
        total_ms: 0.0,
        msgs_per_sec: 0.0,
        p50_ms: None,
        p95_ms: None,
        p99_ms: None,
        cpu_ms: 0.0,
        cpu_us_per_msg: 0.0,
        allocs_per_msg: 0.0,
        alloc_bytes_per_msg: 0.0,
        verified: false,
        acknowledged: 0,
        error: None,
    };
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_nanos()
        % 1_000_000_000;
    let mut qname = format!("qb-{}-{}-{}-{}", env.label, env.run, size, nanos);
    qname.truncate(90);
    let plain = match PlainQueueClient::new(env, &qname) {
        Ok(c) => c,
        Err(e) => {
            res.error = Some(e);
            return res;
        }
    };
    let q = db.queue(&qname);
    let tag = format!("r{}-{size}", env.run);
    let pad = match make_pad(&tag, size) {
        Ok(p) => p,
        Err(e) => {
            res.error = Some(e);
            return res;
        }
    };
    let use_plain = env.variant == "plain";
    let outcome = match scenario {
        "send_1" => bench_send(env, &plain, &q, use_plain, 1, &tag, &pad).await,
        "send_64" => bench_send(env, &plain, &q, use_plain, 64, &tag, &pad).await,
        "send_batch_100" => bench_send_batch(env, &plain, &q, use_plain, 100, &tag, &pad).await,
        "recv_ack_1" => {
            bench_recv_ack(&plain, &q, use_plain, 1, drain_count_for(env, scenario, size), &tag, &pad).await
        }
        "recv_ack_64" => {
            bench_recv_ack(&plain, &q, use_plain, 64, drain_count_for(env, scenario, size), &tag, &pad).await
        }
        "consume_1" => {
            bench_consume(&plain, &q, use_plain, 1, drain_count_for(env, scenario, size), &tag, &pad).await
        }
        "consume_16" => {
            bench_consume(&plain, &q, use_plain, 16, drain_count_for(env, scenario, size), &tag, &pad).await
        }
        "consume_64" => {
            bench_consume(&plain, &q, use_plain, 64, drain_count_for(env, scenario, size), &tag, &pad).await
        }
        "wakeup" => bench_wakeup(env, &plain, &q, use_plain, &tag, &pad).await,
        other => Err(format!("unknown scenario {other}")),
    };
    let _ = q.delete(true, None).await;
    match outcome {
        Ok((msgs, total_ms, mut samples, acked, verified, snap0, snap1)) => {
            res.messages = msgs;
            res.total_ms = round(total_ms, 3);
            if total_ms > 0.0 {
                res.msgs_per_sec = round(msgs as f64 / (total_ms / 1000.0), 1);
            }
            let (p50, p95, p99) = finish_samples(&mut samples);
            res.p50_ms = p50;
            res.p95_ms = p95;
            res.p99_ms = p99;
            let (cpu_ms, cpu_us, allocs, bytes) = diff_snap(snap0, snap1, msgs);
            res.cpu_ms = cpu_ms;
            res.cpu_us_per_msg = cpu_us;
            res.allocs_per_msg = allocs;
            res.alloc_bytes_per_msg = bytes;
            res.verified = verified;
            res.acknowledged = acked;
        }
        Err(err) => {
            res.error = Some(err);
        }
    }
    res
}

pub async fn run_queue_main() -> i32 {
    let env = match parse_env() {
        Ok(env) => env,
        Err(e) => {
            eprintln!("{e}");
            return 2;
        }
    };
    let client = match TerraScaleClient::new(ClientOptions::new(&env.url).api_key(&env.api_key)) {
        Ok(c) => c,
        Err(e) => {
            eprintln!("client failed: {} {}", e.code, e.message);
            return 2;
        }
    };
    let db = match &env.project_id {
        Some(project) => client.db_for_project(project, &env.database),
        None => client.db(&env.database),
    };
    let mut failed = false;
    for &size in &env.payloads {
        for scenario in &env.scenarios {
            let res = run_one(&env, &db, scenario, size).await;
            if let Ok(line) = serde_json::to_string(&res) {
                println!("@@QUEUE {line}");
            }
            if let Some(err) = &res.error {
                eprintln!(
                    "[{} r{}] {} {}B ERROR: {err}",
                    res.variant, res.run, res.scenario, size
                );
                failed = true;
            } else {
                eprintln!(
                    "[{} r{}] {:<15} {:>4}B  {:>8.1} msg/s  cpu {:>6.1} us/msg  alloc {:>6.1} ({:>7.0} B/msg)  msgs={} verified={}",
                    res.variant,
                    res.run,
                    res.scenario,
                    size,
                    res.msgs_per_sec,
                    res.cpu_us_per_msg,
                    res.allocs_per_msg,
                    res.alloc_bytes_per_msg,
                    res.messages,
                    res.verified
                );
            }
        }
    }
    i32::from(failed)
}
