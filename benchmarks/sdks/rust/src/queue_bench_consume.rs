use crate::queue_bench_plain::{PlainAckItem, PlainDelivery, PlainQueueClient};
use futures_util::future::{select, Either};
use std::pin::pin;
use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};
use terrascale_sdk::ConsumeOptions;
use tokio::sync::{mpsc, Mutex, Notify};

use crate::queue_bench::{
    prefill, take_snap, verify_payload,
    QueueBenchEnv, QueuePayload, Snap,
};

async fn run_plain_consume(
    plain: &PlainQueueClient,
    batch: u32,
    concurrency: usize,
    total: usize,
    tag: &str,
    pad: &str,
) -> Result<(i64, Vec<f64>), String> {
    let seen: Arc<Vec<AtomicBool>> = Arc::new((0..total).map(|_| AtomicBool::new(false)).collect());
    let handled = Arc::new(AtomicI64::new(0));
    let done = Arc::new(Notify::new());
    let finished = Arc::new(AtomicBool::new(false));
    let first_err = Arc::new(Mutex::new(None::<String>));
    let (job_tx, job_rx) = mpsc::channel::<PlainDelivery>(concurrency + batch as usize);
    let job_rx = Arc::new(Mutex::new(job_rx));
    let (ack_tx, mut ack_rx) = mpsc::channel::<PlainAckItem>(concurrency + batch as usize);
    let ack_client = plain.clone();
    let ack_err = first_err.clone();
    let ack_task = tokio::spawn(async move {
        let mut buf: Vec<PlainAckItem> = Vec::with_capacity(250);
        while let Some(item) = ack_rx.recv().await {
            buf.push(item);
            while buf.len() < 250 {
                match ack_rx.try_recv() {
                    Ok(next) => buf.push(next),
                    Err(_) => break,
                }
            }
            if buf.len() < 250 && concurrency > 1 {
                let sleep = tokio::time::sleep(Duration::from_millis(1));
                tokio::pin!(sleep);
                while buf.len() < 250 {
                    tokio::select! {
                        next = ack_rx.recv() => match next {
                            Some(n) => buf.push(n),
                            None => break,
                        },
                        _ = &mut sleep => break,
                    }
                }
            }
            match ack_client.ack_batch(&buf).await {
                Ok(res) if !res.lost.is_empty() => {
                    let mut g = ack_err.lock().await;
                    if g.is_none() {
                        *g = Some(format!("plain ack batch lost {}", res.lost.len()));
                    }
                }
                Err(e) => {
                    let mut g = ack_err.lock().await;
                    if g.is_none() {
                        *g = Some(e);
                    }
                }
                Ok(_) => {}
            }
            buf.clear();
        }
    });
    let mut workers = Vec::with_capacity(concurrency);
    for _ in 0..concurrency {
        let job_rx = job_rx.clone();
        let ack_tx = ack_tx.clone();
        let seen = seen.clone();
        let handled = handled.clone();
        let done = done.clone();
        let finished = finished.clone();
        let first_err = first_err.clone();
        let tag = tag.to_string();
        let pad = pad.to_string();
        workers.push(tokio::spawn(async move {
            loop {
                let msg = {
                    let mut rx = job_rx.lock().await;
                    rx.recv().await
                };
                let Some(d) = msg else { break };
                match verify_payload(&d.body, &tag, &pad) {
                    Ok(idx) if idx < total && !seen[idx].swap(true, Ordering::Relaxed) => {}
                    Ok(idx) => {
                        let mut g = first_err.lock().await;
                        if g.is_none() {
                            *g = Some(format!("dup or out-of-range seq {idx}"));
                        }
                        finished.store(true, Ordering::Release);
                        done.notify_waiters();
                        continue;
                    }
                    Err(e) => {
                        let mut g = first_err.lock().await;
                        if g.is_none() {
                            *g = Some(e);
                        }
                        finished.store(true, Ordering::Release);
                        done.notify_waiters();
                        continue;
                    }
                }
                let _ = ack_tx
                    .send(PlainAckItem {
                        id: d.id,
                        lease: d.lease,
                    })
                    .await;
                if handled.fetch_add(1, Ordering::AcqRel) + 1 >= total as i64 {
                    finished.store(true, Ordering::Release);
                    done.notify_waiters();
                }
            }
        }));
    }
    drop(ack_tx);
    while !finished.load(Ordering::Acquire) {
        let recv_fut = pin!(plain.receive(batch, 5000));
        let stop_fut = pin!(done.notified());
        match select(recv_fut, stop_fut).await {
            Either::Left((Ok(ds), _)) => {
                for d in ds {
                    if job_tx.send(d).await.is_err() {
                        break;
                    }
                }
            }
            Either::Left((Err(e), _)) => {
                let mut g = first_err.lock().await;
                if g.is_none() {
                    *g = Some(e);
                }
                break;
            }
            Either::Right(_) => break,
        }
    }
    drop(job_tx);
    for w in workers {
        let _ = w.await;
    }
    let _ = ack_task.await;
    if let Some(err) = first_err.lock().await.take() {
        return Err(err);
    }
    Ok((handled.load(Ordering::Relaxed), Vec::new()))
}

pub(crate) async fn bench_consume(
    plain: &PlainQueueClient,
    q: &terrascale_sdk::Queue,
    use_plain: bool,
    concurrency: usize,
    total: usize,
    tag: &str,
    pad: &str,
) -> Result<(i64, f64, Vec<f64>, i64, bool, Snap, Snap), String> {
    prefill(plain, total, tag, pad).await?;
    let batch = concurrency.clamp(10, 100) as u32;
    let snap0 = take_snap();
    let t_start = Instant::now();
    let handled_count = if use_plain {
        let (n, _) = run_plain_consume(plain, batch, concurrency, total, tag, pad).await?;
        n
    } else {
        let seen: Arc<Vec<AtomicBool>> = Arc::new((0..total).map(|_| AtomicBool::new(false)).collect());
        let handled = Arc::new(AtomicI64::new(0));
        let done = Arc::new(Notify::new());
        let first_err = Arc::new(Mutex::new(None::<String>));
        let opts = ConsumeOptions {
            batch: Some(batch),
            concurrency: Some(concurrency),
            wait: Some(Duration::from_secs(5)),
            on_error: {
                let first_err = first_err.clone();
                Some(Arc::new(move |err| {
                    if let Ok(mut g) = first_err.try_lock() {
                        if g.is_none() {
                            *g = Some(format!("{} {}", err.code, err.message));
                        }
                    }
                }))
            },
            ..Default::default()
        };
        let tag_owned = tag.to_string();
        let pad_owned = pad.to_string();
        let q_clone = q.clone();
        let done_wait = done.clone();
        let seen_h = seen.clone();
        let handled_h = handled.clone();
        let err_h = first_err.clone();
        let consume_fut = pin!(q_clone.consume::<QueuePayload, _, _, String>(
            move |d| {
                let seen = seen_h.clone();
                let handled = handled_h.clone();
                let done = done.clone();
                let first_err = err_h.clone();
                let tag = tag_owned.clone();
                let pad = pad_owned.clone();
                async move {
                    match verify_payload(&d.body, &tag, &pad) {
                        Ok(idx) if idx < total && !seen[idx].swap(true, Ordering::Relaxed) => {
                            if handled.fetch_add(1, Ordering::AcqRel) + 1 >= total as i64 {
                                done.notify_one();
                            }
                            Ok(())
                        }
                        Ok(idx) => {
                            let msg = format!("dup or out-of-range seq {idx}");
                            let mut g = first_err.lock().await;
                            if g.is_none() {
                                *g = Some(msg.clone());
                            }
                            done.notify_one();
                            Err(msg)
                        }
                        Err(e) => {
                            let mut g = first_err.lock().await;
                            if g.is_none() {
                                *g = Some(e.clone());
                            }
                            done.notify_one();
                            Err(e)
                        }
                    }
                }
            },
            opts,
        ));
        let wait_fut = pin!(async {
            done_wait.notified().await;
            let wait_deadline = Instant::now() + Duration::from_secs(10);
            while Instant::now() < wait_deadline {
                if let Ok(st) = plain.stats().await {
                    if st.acknowledged >= total as i64 && st.in_flight == 0 && st.ready == 0 {
                        break;
                    }
                }
                tokio::time::sleep(Duration::from_millis(5)).await;
            }
        });
        if let Either::Left((Err(e), _)) = select(consume_fut, wait_fut).await {
            return Err(format!("{} {}", e.code, e.message));
        }
        if let Some(err) = first_err.lock().await.take() {
            return Err(err);
        }
        handled.load(Ordering::Relaxed)
    };
    let total_ms = t_start.elapsed().as_secs_f64() * 1000.0;
    let snap1 = take_snap();
    let st = plain.stats().await?;
    let verified = handled_count == total as i64
        && st.ready == 0
        && st.in_flight == 0
        && st.dead == 0
        && st.acknowledged == total as i64;
    Ok((handled_count, total_ms, Vec::new(), st.acknowledged, verified, snap0, snap1))
}

pub(crate) async fn bench_wakeup(
    env: &QueueBenchEnv,
    plain: &PlainQueueClient,
    q: &terrascale_sdk::Queue,
    use_plain: bool,
    tag: &str,
    pad: &str,
) -> Result<(i64, f64, Vec<f64>, i64, bool, Snap, Snap), String> {
    let iters = ((env.secs * 40.0) as usize).clamp(40, 150);
    let (tx, mut rx) = mpsc::channel::<QueuePayload>(4);
    let stop = Arc::new(AtomicBool::new(false));
    let consumer_err = Arc::new(Mutex::new(None::<String>));
    let snap0 = take_snap();
    let t_start = Instant::now();
    let task = if use_plain {
        let plain = plain.clone();
        let stop = stop.clone();
        let consumer_err = consumer_err.clone();
        tokio::spawn(async move {
            let mut count = 0usize;
            while !stop.load(Ordering::Acquire) && count < iters {
                match plain.receive(1, 10_000).await {
                    Ok(ds) => {
                        for d in ds {
                            let _ = tx.send(d.body).await;
                            if let Err(e) = plain.ack(&d.id, &d.lease).await {
                                let mut g = consumer_err.lock().await;
                                if g.is_none() {
                                    *g = Some(e);
                                }
                                return;
                            }
                            count += 1;
                        }
                    }
                    Err(e) => {
                        if !stop.load(Ordering::Acquire) {
                            let mut g = consumer_err.lock().await;
                            if g.is_none() {
                                *g = Some(e);
                            }
                        }
                        return;
                    }
                }
            }
        })
    } else {
        let q = q.clone();
        let consumer_err = consumer_err.clone();
        tokio::spawn(async move {
            let opts = ConsumeOptions {
                batch: Some(1),
                concurrency: Some(1),
                wait: Some(Duration::from_secs(10)),
                ..Default::default()
            };
            if let Err(e) = q
                .consume::<QueuePayload, _, _, String>(
                    move |d| {
                        let tx = tx.clone();
                        async move {
                            let _ = tx.send(d.body).await;
                            Ok(())
                        }
                    },
                    opts,
                )
                .await
            {
                let mut g = consumer_err.lock().await;
                if g.is_none() {
                    *g = Some(format!("{} {}", e.code, e.message));
                }
            }
        })
    };
    tokio::time::sleep(Duration::from_millis(15)).await;
    let mut samples = Vec::with_capacity(iters);
    for i in 0..iters {
        let p = QueuePayload {
            seq: format!("{i:08}"),
            tag: tag.to_string(),
            pad: pad.to_string(),
        };
        let t0 = Instant::now();
        if use_plain {
            plain.send(&p).await?;
        } else {
            q.send(&p, None, None)
                .await
                .map_err(|e| format!("{} {}", e.code, e.message))?;
        }
        match tokio::time::timeout(Duration::from_secs(10), rx.recv()).await {
            Ok(Some(body)) => {
                let lat = t0.elapsed().as_secs_f64() * 1000.0;
                let idx = verify_payload(&body, tag, pad)?;
                if idx != i {
                    stop.store(true, Ordering::Release);
                    task.abort();
                    return Err(format!("wakeup seq mismatch: got {idx} want {i}"));
                }
                samples.push(lat);
            }
            _ => {
                stop.store(true, Ordering::Release);
                task.abort();
                return Err(format!("wakeup timeout on iter {i}"));
            }
        }
    }
    let wait_deadline = Instant::now() + Duration::from_secs(5);
    while Instant::now() < wait_deadline {
        if let Ok(st) = plain.stats().await {
            if st.acknowledged >= iters as i64 && st.in_flight == 0 && st.ready == 0 {
                break;
            }
        }
        tokio::time::sleep(Duration::from_millis(2)).await;
    }
    stop.store(true, Ordering::Release);
    task.abort();
    let total_ms = t_start.elapsed().as_secs_f64() * 1000.0;
    let snap1 = take_snap();
    if let Some(err) = consumer_err.lock().await.take() {
        return Err(err);
    }
    let st = plain.stats().await?;
    let verified = samples.len() == iters
        && st.ready == 0
        && st.in_flight == 0
        && st.dead == 0
        && st.acknowledged == iters as i64;
    Ok((iters as i64, total_ms, samples, st.acknowledged, verified, snap0, snap1))
}

