use futures_util::future::{select, Either};
use futures_util::stream::FuturesUnordered;
use futures_util::{FutureExt, StreamExt};
use serde::de::DeserializeOwned;
use serde_json::value::RawValue;
use serde_json::Value;
use std::collections::HashMap;
use std::fmt;
use std::future::Future;
use std::panic::AssertUnwindSafe;
use std::pin::pin;
use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};
use std::sync::{Arc, Mutex, PoisonError};
use std::time::{Duration, Instant};
use tokio::sync::{mpsc, oneshot, Notify};

use crate::error::{ErrorKind, SdkError, SdkResult};
use crate::queue::{
    visibility_seconds, AckMessage, Queue, QueueDelivery, ReceiveOptions, RetryOptions,
    DEFAULT_QUEUE_VISIBILITY, LEASE_LOST, MAX_QUEUE_BATCH_MESSAGES, MAX_QUEUE_ERROR_LENGTH,
    MAX_QUEUE_RECEIVE_LIMIT, MAX_QUEUE_WAIT,
};

pub const DEFAULT_CONSUME_BATCH: u32 = 10;
pub const DEFAULT_CONSUME_WAIT: Duration = Duration::from_secs(20);
pub const HANDLER_FAILED: &str = "handler_failed";
const MAX_ACK_IN_FLIGHT: usize = 4;

pub type ConsumeErrorHook = Arc<dyn Fn(&SdkError) + Send + Sync>;
pub type RetryDelayHook = Arc<dyn Fn(&QueueDelivery<Value>, &SdkError) -> Option<Duration> + Send + Sync>;

#[derive(Clone, Default)]
pub struct ConsumeOptions {
    pub batch: Option<u32>,
    pub concurrency: Option<usize>,
    pub wait: Option<Duration>,
    pub visibility: Option<Duration>,
    pub retry_delay: Option<RetryDelayHook>,
    pub on_error: Option<ConsumeErrorHook>,
    pub disable_lease_renewal: bool,
}

impl fmt::Debug for ConsumeOptions {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("ConsumeOptions")
            .field("batch", &self.batch)
            .field("concurrency", &self.concurrency)
            .field("wait", &self.wait)
            .field("visibility", &self.visibility)
            .field("disable_lease_renewal", &self.disable_lease_renewal)
            .finish_non_exhaustive()
    }
}

#[derive(Clone)]
struct Settings {
    batch: u32,
    concurrency: usize,
    wait: Duration,
    visibility: Option<Duration>,
    options: ConsumeOptions,
}

impl Settings {
    fn new(options: ConsumeOptions) -> SdkResult<Self> {
        let concurrency = options.concurrency.filter(|c| *c > 0).unwrap_or_else(|| options.batch.unwrap_or(DEFAULT_CONSUME_BATCH) as usize);
        let batch = options.batch.unwrap_or_else(|| u32::try_from(concurrency.clamp(1, MAX_QUEUE_RECEIVE_LIMIT as usize)).unwrap_or(DEFAULT_CONSUME_BATCH));
        if !(1..=MAX_QUEUE_RECEIVE_LIMIT).contains(&batch) {
            return Err(SdkError::validation_error(format!("batch must be between 1 and {MAX_QUEUE_RECEIVE_LIMIT}.")));
        }
        let wait = options.wait.unwrap_or(DEFAULT_CONSUME_WAIT);
        if wait > MAX_QUEUE_WAIT {
            return Err(SdkError::validation_error("wait must be between 0 and 30s."));
        }
        if let Some(visibility) = options.visibility {
            visibility_seconds(visibility)?;
        }
        Ok(Self { batch, concurrency, wait, visibility: options.visibility, options })
    }

    fn report(&self, error: &SdkError) {
        report_hook(self.options.on_error.as_ref(), error);
    }
}

fn report_hook(hook: Option<&ConsumeErrorHook>, error: &SdkError) {
    if let Some(hook) = hook {
        let _ = std::panic::catch_unwind(AssertUnwindSafe(|| hook(error)));
    }
}

fn handler_error(detail: impl fmt::Display) -> SdkError {
    SdkError::new(ErrorKind::Network, HANDLER_FAILED, format!("Queue handler failed: {detail}"), None)
}

fn truncate_error(message: &str) -> String {
    if message.len() <= MAX_QUEUE_ERROR_LENGTH {
        return message.to_owned();
    }
    let mut end = MAX_QUEUE_ERROR_LENGTH;
    while end > 0 && !message.is_char_boundary(end) {
        end -= 1;
    }
    message[..end].to_owned()
}

fn backoff(failures: u32, error: &SdkError) -> Duration {
    if let Some(seconds) = error.retry_after_seconds.filter(|s| *s > 0) {
        return Duration::from_secs(seconds.min(60));
    }
    Duration::from_millis(100u64 << failures.min(6)).min(Duration::from_secs(5))
}

struct TrackedEntry {
    id: String,
    lease: String,
    renew_at: Instant,
    lost: Arc<AtomicBool>,
    cancel: Option<oneshot::Sender<SdkError>>,
}

struct LeaseHandle {
    key: u64,
    lost: Arc<AtomicBool>,
    tracker: Arc<LeaseTracker>,
}

struct LeaseTracker {
    next_key: AtomicI64,
    entries: Mutex<HashMap<u64, TrackedEntry>>,
    wake: Notify,
    stop: AtomicBool,
    interval: Duration,
    visibility: Duration,
}

impl LeaseTracker {
    fn new(visibility: Option<Duration>) -> Arc<Self> {
        let vis = visibility.unwrap_or(DEFAULT_QUEUE_VISIBILITY);
        Arc::new(Self {
            next_key: AtomicI64::new(1),
            entries: Mutex::new(HashMap::new()),
            wake: Notify::new(),
            stop: AtomicBool::new(false),
            interval: vis / 2,
            visibility: vis,
        })
    }

    fn track(self: &Arc<Self>, id: &str, lease: &str) -> LeaseHandle {
        let key = u64::try_from(self.next_key.fetch_add(1, Ordering::Relaxed)).unwrap_or(0);
        let lost = Arc::new(AtomicBool::new(false));
        let entry = TrackedEntry {
            id: id.to_owned(),
            lease: lease.to_owned(),
            renew_at: Instant::now() + self.interval,
            lost: lost.clone(),
            cancel: None,
        };
        let was_empty = {
            let mut guard = self.entries.lock().unwrap_or_else(PoisonError::into_inner);
            let empty = guard.is_empty();
            guard.insert(key, entry);
            empty
        };
        if was_empty {
            self.wake.notify_one();
        }
        LeaseHandle { key, lost, tracker: self.clone() }
    }

    fn attach_cancel(&self, key: u64) -> Result<oneshot::Receiver<SdkError>, ()> {
        let mut guard = self.entries.lock().unwrap_or_else(PoisonError::into_inner);
        let Some(entry) = guard.get_mut(&key) else {
            return Err(());
        };
        if entry.lost.load(Ordering::Acquire) {
            return Err(());
        }
        let (tx, rx) = oneshot::channel();
        entry.cancel = Some(tx);
        Ok(rx)
    }

    fn untrack(&self, key: u64) -> bool {
        let mut guard = self.entries.lock().unwrap_or_else(PoisonError::into_inner);
        guard.remove(&key).is_some_and(|e| e.lost.load(Ordering::Acquire))
    }

    fn signal_stop(&self) {
        self.stop.store(true, Ordering::Release);
        self.wake.notify_waiters();
    }

    async fn run(self: Arc<Self>, queue: Queue, on_error: Option<ConsumeErrorHook>) {
        let mut due: Vec<(u64, String, String)> = Vec::new();
        while !self.stop.load(Ordering::Acquire) {
            let now = Instant::now();
            let mut earliest: Option<Instant> = None;
            due.clear();
            {
                let guard = self.entries.lock().unwrap_or_else(PoisonError::into_inner);
                for (&key, entry) in guard.iter() {
                    if entry.lost.load(Ordering::Acquire) {
                        continue;
                    }
                    if entry.renew_at <= now {
                        due.push((key, entry.id.clone(), entry.lease.clone()));
                    } else if earliest.is_none_or(|e| entry.renew_at < e) {
                        earliest = Some(entry.renew_at);
                    }
                }
            }
            if !due.is_empty() {
                let mut futs = FuturesUnordered::new();
                for (key, id, lease) in due.drain(..) {
                    let q = queue.clone();
                    let vis = self.visibility;
                    futs.push(async move {
                        let res = q.extend(&id, &lease, Some(vis), None).await;
                        (key, res)
                    });
                }
                while let Some((key, res)) = futs.next().await {
                    if self.stop.load(Ordering::Acquire) {
                        return;
                    }
                    match res {
                        Ok(_) => {
                            let mut guard = self.entries.lock().unwrap_or_else(PoisonError::into_inner);
                            if let Some(entry) = guard.get_mut(&key) {
                                entry.renew_at = Instant::now() + self.interval;
                            }
                        }
                        Err(error) if error.code == LEASE_LOST => {
                            let cancel = {
                                let mut guard = self.entries.lock().unwrap_or_else(PoisonError::into_inner);
                                guard.remove(&key).and_then(|entry| {
                                    entry.lost.store(true, Ordering::Release);
                                    entry.cancel
                                })
                            };
                            if let Some(tx) = cancel {
                                let _ = tx.send(error.clone());
                            }
                            report_hook(on_error.as_ref(), &error);
                        }
                        Err(error) => {
                            let mut guard = self.entries.lock().unwrap_or_else(PoisonError::into_inner);
                            if let Some(entry) = guard.get_mut(&key) {
                                entry.renew_at = Instant::now() + (self.interval / 4).min(Duration::from_secs(1));
                            }
                            report_hook(on_error.as_ref(), &error);
                        }
                    }
                }
                continue;
            }
            let wait = earliest.map_or(self.interval, |at| at.saturating_duration_since(Instant::now()).max(Duration::from_millis(1)));
            let wake_fut = pin!(self.wake.notified());
            let sleep_fut = pin!(tokio::time::sleep(wait));
            let _ = select(wake_fut, sleep_fut).await;
        }
    }
}

struct QueuedItem {
    delivery: QueueDelivery<Box<RawValue>>,
    lease: Option<LeaseHandle>,
}

fn done_one(pending: &AtomicI64, wake_recv: &Notify) {
    pending.fetch_sub(1, Ordering::AcqRel);
    wake_recv.notify_one();
}

async fn run_acker(
    queue: Queue,
    mut ack_rx: mpsc::Receiver<AckMessage>,
    _pending: Arc<AtomicI64>,
    _concurrency: usize,
    on_error: Option<ConsumeErrorHook>,
) {
    let mut in_flight = FuturesUnordered::new();
    let mut closed = false;
    while !closed || !in_flight.is_empty() {
        let first = if in_flight.is_empty() {
            match ack_rx.recv().await {
                Some(msg) => Some(msg),
                None => {
                    closed = true;
                    None
                }
            }
        } else if closed || in_flight.len() >= MAX_ACK_IN_FLIGHT {
            let _ = in_flight.next().await;
            None
        } else {
            match select(pin!(ack_rx.recv()), pin!(in_flight.next())).await {
                Either::Left((Some(msg), _)) => Some(msg),
                Either::Left((None, _)) => {
                    closed = true;
                    None
                }
                Either::Right((_, _)) => None,
            }
        };
        let Some(first) = first else {
            continue;
        };
        let mut batch = Vec::with_capacity(MAX_QUEUE_BATCH_MESSAGES);
        batch.push(first);
        while batch.len() < MAX_QUEUE_BATCH_MESSAGES {
            match ack_rx.try_recv() {
                Ok(next) => batch.push(next),
                Err(mpsc::error::TryRecvError::Empty) => break,
                Err(mpsc::error::TryRecvError::Disconnected) => {
                    closed = true;
                    break;
                }
            }
        }
        let q = queue.clone();
        let err_hook = on_error.clone();
        in_flight.push(async move {
            flush_acks(&q, &mut batch, err_hook.as_ref()).await;
        });
    }
}

async fn flush_acks(queue: &Queue, batch: &mut Vec<AckMessage>, on_error: Option<&ConsumeErrorHook>) {
    if batch.is_empty() {
        return;
    }
    match queue.ack_batch(batch, None).await {
        Ok(res) => {
            for id in res.lost {
                let err = SdkError::new(ErrorKind::Http, LEASE_LOST, format!("Lease lost for message {id}."), Some(409));
                report_hook(on_error, &err);
            }
        }
        Err(error) => report_hook(on_error, &error),
    }
    batch.clear();
}

fn is_transient_receive_error(error: &SdkError) -> bool {
    error.is_retryable()
        || matches!(error.status, Some(502..=504))
        || matches!(error.kind, ErrorKind::Network | ErrorKind::Timeout)
}

#[allow(clippy::too_many_arguments)]
async fn run_receiver(
    queue: Queue,
    settings: Settings,
    max_buffered: usize,
    pending: Arc<AtomicI64>,
    wake_recv: Arc<Notify>,
    job_tx: mpsc::Sender<QueuedItem>,
    stop: Arc<Notify>,
    stopped: Arc<AtomicBool>,
    tracker: Option<Arc<LeaseTracker>>,
) -> SdkResult<()> {
    let mut failures: u32 = 0;
    while !stopped.load(Ordering::Acquire) {
        let used = usize::try_from(pending.load(Ordering::Acquire).max(0)).unwrap_or(0);
        if used >= max_buffered {
            match select(pin!(stop.notified()), pin!(wake_recv.notified())).await {
                Either::Left(_) => return Ok(()),
                Either::Right(_) => continue,
            }
        }
        let free = max_buffered.saturating_sub(used);
        let limit = u32::try_from(free).unwrap_or(settings.batch).min(settings.batch);
        let request = ReceiveOptions { limit: Some(limit), wait: Some(settings.wait), visibility: settings.visibility };
        let received = match select(pin!(queue.receive::<Box<RawValue>>(&request, None)), pin!(stop.notified())).await {
            Either::Left((result, _)) => result,
            Either::Right(_) => return Ok(()),
        };
        let deliveries = match received {
            Ok(deliveries) => {
                failures = 0;
                deliveries
            }
            Err(error) if is_transient_receive_error(&error) => {
                settings.report(&error);
                failures = failures.saturating_add(1);
                let delay = backoff(failures, &error);
                match select(pin!(stop.notified()), pin!(tokio::time::sleep(delay))).await {
                    Either::Left(_) => return Ok(()),
                    Either::Right(_) => continue,
                }
            }
            Err(error) => return Err(error),
        };
        if deliveries.is_empty() {
            continue;
        }
        pending.fetch_add(i64::try_from(deliveries.len()).unwrap_or(0), Ordering::AcqRel);
        let mut iter = deliveries.into_iter();
        while let Some(delivery) = iter.next() {
            let lease = tracker.as_ref().map(|t| t.track(&delivery.id, &delivery.lease));
            let item = QueuedItem { delivery, lease };
            match select(pin!(job_tx.send(item)), pin!(stop.notified())).await {
                Either::Left((Ok(()), _)) => {}
                Either::Left((Err(_), _)) | Either::Right(_) => {
                    done_one(&pending, &wake_recv);
                    for _ in iter {
                        done_one(&pending, &wake_recv);
                    }
                    return Ok(());
                }
            }
        }
    }
    Ok(())
}

impl Queue {
    pub async fn consume<T, F, Fut, E>(&self, handler: F, options: ConsumeOptions) -> SdkResult<()>
    where
        T: DeserializeOwned,
        F: Fn(QueueDelivery<T>) -> Fut,
        Fut: Future<Output = Result<(), E>>,
        E: fmt::Display,
    {
        self.consume_until(handler, options, std::future::pending()).await
    }

    pub async fn consume_until<T, F, Fut, E, S>(&self, handler: F, options: ConsumeOptions, stop_signal: S) -> SdkResult<()>
    where
        T: DeserializeOwned,
        F: Fn(QueueDelivery<T>) -> Fut,
        Fut: Future<Output = Result<(), E>>,
        E: fmt::Display,
        S: Future<Output = ()>,
    {
        let settings = Settings::new(options)?;
        let buf_cap = (settings.concurrency + settings.batch as usize).max(settings.batch as usize * 2);
        let pending = Arc::new(AtomicI64::new(0));
        let wake_recv = Arc::new(Notify::new());
        let stop_notify = Arc::new(Notify::new());
        let stopped = Arc::new(AtomicBool::new(false));
        let tracker = (!settings.options.disable_lease_renewal).then(|| LeaseTracker::new(settings.visibility));
        let renew_task = tracker.as_ref().map(|t| {
            tokio::spawn(t.clone().run(self.clone(), settings.options.on_error.clone()))
        });
        let (ack_tx, ack_rx) = mpsc::channel(buf_cap.saturating_mul(2).max(MAX_QUEUE_BATCH_MESSAGES));
        let ack_task = tokio::spawn(run_acker(
            self.clone(),
            ack_rx,
            pending.clone(),
            settings.concurrency,
            settings.options.on_error.clone(),
        ));
        let (job_tx, mut job_rx) = mpsc::channel::<QueuedItem>(buf_cap);
        let recv_task = tokio::spawn(run_receiver(
            self.clone(),
            settings.clone(),
            buf_cap,
            pending.clone(),
            wake_recv.clone(),
            job_tx,
            stop_notify.clone(),
            stopped.clone(),
            tracker.clone(),
        ));
        let mut in_flight = FuturesUnordered::new();
        let mut stop_fut = pin!(stop_signal);
        let mut stop_requested = false;
        let mut recv_closed = false;
        let mut recv_result: SdkResult<()> = Ok(());

        while !stop_requested && !recv_closed {
            if in_flight.len() >= settings.concurrency {
                match select(stop_fut.as_mut(), in_flight.next()).await {
                    Either::Left(_) => {
                        stop_requested = true;
                        stopped.store(true, Ordering::Release);
                        stop_notify.notify_waiters();
                    }
                    Either::Right(_) => {}
                }
                continue;
            }
            if in_flight.is_empty() {
                match select(stop_fut.as_mut(), pin!(job_rx.recv())).await {
                    Either::Left(_) => {
                        stop_requested = true;
                        stopped.store(true, Ordering::Release);
                        stop_notify.notify_waiters();
                    }
                    Either::Right((Some(item), _)) => {
                        in_flight.push(self.process_item(item, &handler, &settings, &ack_tx, &pending, &wake_recv));
                    }
                    Either::Right((None, _)) => recv_closed = true,
                }
            } else {
                let next_job = pin!(job_rx.recv());
                let step = select(next_job, in_flight.next());
                match select(stop_fut.as_mut(), step).await {
                    Either::Left(_) => {
                        stop_requested = true;
                        stopped.store(true, Ordering::Release);
                        stop_notify.notify_waiters();
                    }
                    Either::Right((Either::Left((Some(item), _)), _)) => {
                        in_flight.push(self.process_item(item, &handler, &settings, &ack_tx, &pending, &wake_recv));
                    }
                    Either::Right((Either::Left((None, _)), _)) => recv_closed = true,
                    Either::Right((Either::Right(_), _)) => {}
                }
            }
        }

        if let Ok(result) = recv_task.await {
            recv_result = result;
        }
        while let Ok(item) = job_rx.try_recv() {
            if let Some(l) = &item.lease {
                l.tracker.untrack(l.key);
            }
        }
        drop(job_rx);
        while in_flight.next().await.is_some() {}
        drop(in_flight);
        drop(ack_tx);
        let _ = ack_task.await;
        if let Some(t) = &tracker {
            t.signal_stop();
        }
        if let Some(task) = renew_task {
            let _ = task.await;
        }
        recv_result
    }

    async fn process_item<T, F, Fut, E>(
        &self,
        item: QueuedItem,
        handler: &F,
        settings: &Settings,
        ack_tx: &mpsc::Sender<AckMessage>,
        pending: &AtomicI64,
        wake_recv: &Notify,
    ) where
        T: DeserializeOwned,
        F: Fn(QueueDelivery<T>) -> Fut,
        Fut: Future<Output = Result<(), E>>,
        E: fmt::Display,
    {
        let QueuedItem { delivery, lease } = item;
        if lease.as_ref().is_some_and(|l| l.lost.load(Ordering::Acquire)) {
            if let Some(l) = &lease {
                l.tracker.untrack(l.key);
            }
            done_one(pending, wake_recv);
            return;
        }
        let QueueDelivery { id, body, group, attempt, enqueued_at, lease: lease_token, expires_at } = delivery;
        let raw_backup = settings.options.retry_delay.as_ref().map(|_| {
            (group.clone(), attempt, enqueued_at.clone(), expires_at.clone(), body.clone())
        });
        let cancel_rx = match &lease {
            Some(l) => match l.tracker.attach_cancel(l.key) {
                Ok(rx) => Some(rx),
                Err(()) => {
                    l.tracker.untrack(l.key);
                    done_one(pending, wake_recv);
                    return;
                }
            },
            None => None,
        };
        let typed_result = serde_json::from_str::<T>(body.get())
            .map_err(|e| SdkError::parse_error(format!("Failed to decode queue message body: {e}")))
            .map(|decoded| QueueDelivery {
                id: id.clone(),
                body: decoded,
                group,
                attempt,
                enqueued_at,
                lease: lease_token.clone(),
                expires_at,
            });
        let outcome = match typed_result {
            Err(error) => Some(Err(error)),
            Ok(typed) => {
                let work = AssertUnwindSafe(handler(typed)).catch_unwind().map(|result| match result {
                    Ok(Ok(())) => Ok(()),
                    Ok(Err(error)) => Err(handler_error(error)),
                    Err(_) => Err(SdkError::callback_panicked("queue handler")),
                });
                match cancel_rx {
                    None => Some(work.await),
                    Some(rx) => match select(pin!(work), pin!(rx)).await {
                        Either::Left((result, _)) => Some(result),
                        Either::Right((Ok(error), _)) => {
                            settings.report(&error);
                            None
                        }
                        Either::Right((Err(_), _)) => None,
                    },
                }
            }
        };
        let lost_after = lease.as_ref().is_some_and(|l| l.tracker.untrack(l.key));
        if lost_after {
            done_one(pending, wake_recv);
            return;
        }
        match outcome {
            None => {
                done_one(pending, wake_recv);
            }
            Some(Ok(())) => {
                done_one(pending, wake_recv);
                if ack_tx.send(AckMessage { id, lease: lease_token }).await.is_err() {
                    let err = SdkError::validation_error("Failed to enqueue acknowledgement.");
                    settings.report(&err);
                }
            }
            Some(Err(error)) => {
                done_one(pending, wake_recv);
                settings.report(&error);
                let delay = match (&settings.options.retry_delay, raw_backup) {
                    (Some(hook), Some((group, attempt, enqueued_at, expires_at, raw))) => {
                        let value = serde_json::from_str::<Value>(raw.get()).unwrap_or(Value::Null);
                        let snapshot = QueueDelivery {
                            id: id.clone(),
                            body: value,
                            group,
                            attempt,
                            enqueued_at,
                            lease: lease_token.clone(),
                            expires_at,
                        };
                        std::panic::catch_unwind(AssertUnwindSafe(|| hook(&snapshot, &error))).ok().flatten()
                    }
                    _ => None,
                };
                let retry_opts = RetryOptions { delay, error: Some(truncate_error(&error.message)) };
                if let Err(error) = self.retry(&id, &lease_token, Some(&retry_opts), None).await {
                    settings.report(&error);
                }
            }
        }
    }
}
