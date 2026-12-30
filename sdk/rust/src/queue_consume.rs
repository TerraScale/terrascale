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
use tokio::sync::{mpsc, oneshot, watch, Notify};

use crate::error::{ErrorKind, SdkError, SdkResult};
use crate::queue::{
    visibility_seconds, AckMessage, Queue, QueueDelivery, ReceiveOptions, RetryOptions,
    DEFAULT_QUEUE_VISIBILITY, LEASE_LOST, MAX_QUEUE_BATCH_MESSAGES, MAX_QUEUE_ERROR_LENGTH,
    MAX_QUEUE_RECEIVE_LIMIT, MAX_QUEUE_WAIT,
};

pub const DEFAULT_CONSUME_BATCH: u32 = 10;
pub const DEFAULT_CONSUME_WAIT: Duration = Duration::from_secs(20);
pub const HANDLER_FAILED: &str = "handler_failed";
const MAX_ACK_IN_FLIGHT: usize = 10;
const MAX_CONSUME_RECEIVERS: usize = 12;
const MAX_CONSUME_AHEAD: usize = 4_000;
const CONSUME_AHEAD_TIME_NANOS: i64 = 500_000_000;
const CONSUME_ACK_BATCH_THRESHOLD: usize = 100;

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
        let fixed = options.batch.is_some();
        let batch = options.batch.unwrap_or(DEFAULT_CONSUME_BATCH);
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
        let concurrency = options.concurrency.filter(|c| *c > 0).unwrap_or(batch as usize);
        let batch = if fixed { batch } else { MAX_QUEUE_RECEIVE_LIMIT };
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

struct AdaptiveWindow {
    concurrency: i64,
    receive_limit: i64,
    base: i64,
    ceiling: i64,
    pending: AtomicI64,
    handler_nanos: AtomicI64,
    backlog: AtomicBool,
    wake_main: Notify,
    wake_extra: tokio::sync::Semaphore,
}

impl AdaptiveWindow {
    fn new(concurrency: usize, receive_limit: u32, fixed: bool) -> Arc<Self> {
        let c = i64::try_from(concurrency).unwrap_or(1).max(1);
        let r = i64::from(receive_limit).max(1);
        let (base, ceiling) = if fixed {
            let b = (c.saturating_add(r)).max(r.saturating_mul(2));
            (b, b)
        } else {
            let b = c.saturating_add(c.min(i64::from(MAX_QUEUE_RECEIVE_LIMIT)));
            let ceil = b.max(i64::try_from(MAX_CONSUME_AHEAD).unwrap_or(500));
            (b, ceil)
        };
        Arc::new(Self {
            concurrency: c,
            receive_limit: r,
            base,
            ceiling,
            pending: AtomicI64::new(0),
            handler_nanos: AtomicI64::new(0),
            backlog: AtomicBool::new(false),
            wake_main: Notify::new(),
            wake_extra: tokio::sync::Semaphore::new(0),
        })
    }

    fn ceiling(&self) -> usize {
        usize::try_from(self.ceiling).unwrap_or(1).max(1)
    }

    fn is_adaptive(&self) -> bool {
        self.ceiling > self.base
    }

    fn capacity(&self) -> i64 {
        let spent = self.handler_nanos.load(Ordering::Acquire);
        if spent <= 0 || self.ceiling == self.base {
            return self.base;
        }
        let ahead = self.concurrency.saturating_mul(CONSUME_AHEAD_TIME_NANOS) / spent;
        ahead.clamp(self.base, self.ceiling)
    }

    fn observe(&self, spent: Duration) {
        if !self.is_adaptive() {
            return;
        }
        let next_raw = i64::try_from(spent.as_nanos()).unwrap_or(i64::MAX).max(1);
        loop {
            let last = self.handler_nanos.load(Ordering::Acquire);
            let next = if last <= 0 {
                next_raw
            } else if next_raw < last {
                (last - (last - next_raw) / 8).max(1)
            } else {
                last.saturating_add((next_raw - last + 1) / 2)
            };
            if self
                .handler_nanos
                .compare_exchange_weak(last, next, Ordering::AcqRel, Ordering::Acquire)
                .is_ok()
            {
                return;
            }
        }
    }

    fn reserve_slots(&self) -> u32 {
        loop {
            let held = self.pending.load(Ordering::Acquire);
            let cap = self.capacity();
            let take = self.receive_limit.min(cap.saturating_sub(held));
            if take <= 0 || (held > 0 && take < self.receive_limit.min((cap + 1) / 2)) {
                return 0;
            }
            if self
                .pending
                .compare_exchange_weak(held, held.saturating_add(take), Ordering::AcqRel, Ordering::Acquire)
                .is_ok()
            {
                return u32::try_from(take).unwrap_or(0);
            }
        }
    }

    fn wake(&self) {
        self.wake_main.notify_one();
        if self.backlog.load(Ordering::Acquire) && self.wake_extra.available_permits() < MAX_CONSUME_RECEIVERS - 1 {
            self.wake_extra.add_permits(1);
        }
    }

    fn release_slots(&self, n: i64) {
        if n <= 0 {
            return;
        }
        self.pending.fetch_sub(n, Ordering::AcqRel);
        self.wake();
    }

    fn done_one(&self) {
        self.release_slots(1);
    }

    fn set_backlog(&self, value: bool) {
        self.backlog.store(value, Ordering::Release);
        if value {
            self.wake();
        }
    }
}

async fn run_acker(
    queue: Queue,
    mut ack_rx: mpsc::Receiver<AckMessage>,
    on_error: Option<ConsumeErrorHook>,
) {
    let mut in_flight = FuturesUnordered::new();
    let mut batch: Vec<AckMessage> = Vec::with_capacity(MAX_QUEUE_BATCH_MESSAGES);
    let mut closed = false;
    while !closed || !batch.is_empty() || !in_flight.is_empty() {
        while !closed && batch.len() < MAX_QUEUE_BATCH_MESSAGES {
            match ack_rx.try_recv() {
                Ok(next) => batch.push(next),
                Err(mpsc::error::TryRecvError::Empty) => break,
                Err(mpsc::error::TryRecvError::Disconnected) => {
                    closed = true;
                    break;
                }
            }
        }
        let can_launch = !batch.is_empty()
            && (in_flight.is_empty()
                || (in_flight.len() < MAX_ACK_IN_FLIGHT && (batch.len() >= CONSUME_ACK_BATCH_THRESHOLD || closed)));
        if can_launch {
            let mut outgoing = std::mem::replace(&mut batch, Vec::with_capacity(MAX_QUEUE_BATCH_MESSAGES));
            let q = queue.clone();
            let err_hook = on_error.clone();
            in_flight.push(async move {
                flush_acks(&q, &mut outgoing, err_hook.as_ref()).await;
            });
            continue;
        }
        if in_flight.is_empty() {
            match ack_rx.recv().await {
                Some(msg) => batch.push(msg),
                None => closed = true,
            }
        } else if closed || batch.len() >= MAX_QUEUE_BATCH_MESSAGES {
            let _ = in_flight.next().await;
        } else {
            match select(pin!(ack_rx.recv()), pin!(in_flight.next())).await {
                Either::Left((Some(msg), _)) => batch.push(msg),
                Either::Left((None, _)) => closed = true,
                Either::Right((_, _)) => {}
            }
        }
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

async fn wait_stop(stop: &mut watch::Receiver<bool>) {
    while !*stop.borrow_and_update() {
        if stop.changed().await.is_err() {
            return;
        }
    }
}

#[allow(clippy::too_many_arguments)]
async fn run_receiver(
    queue: Queue,
    settings: Settings,
    extra: bool,
    window: Arc<AdaptiveWindow>,
    job_tx: mpsc::Sender<QueuedItem>,
    stop_tx: watch::Sender<bool>,
    mut stop_rx: watch::Receiver<bool>,
    tracker: Option<Arc<LeaseTracker>>,
) -> SdkResult<()> {
    let mut failures: u32 = 0;
    let wait = if extra { Duration::ZERO } else { settings.wait };
    while !*stop_rx.borrow() {
        let limit = if !extra || window.backlog.load(Ordering::Acquire) {
            window.reserve_slots()
        } else {
            0
        };
        if limit == 0 {
            if extra {
                match select(pin!(wait_stop(&mut stop_rx)), pin!(window.wake_extra.acquire())).await {
                    Either::Left(_) => return Ok(()),
                    Either::Right((Ok(permit), _)) => {
                        permit.forget();
                        continue;
                    }
                    Either::Right((Err(_), _)) => return Ok(()),
                }
            }
            match select(pin!(wait_stop(&mut stop_rx)), pin!(window.wake_main.notified())).await {
                Either::Left(_) => return Ok(()),
                Either::Right(_) => continue,
            }
        }
        let request = ReceiveOptions { limit: Some(limit), wait: Some(wait), visibility: settings.visibility };
        let received = match select(pin!(queue.receive::<Box<RawValue>>(&request, None)), pin!(wait_stop(&mut stop_rx))).await {
            Either::Left((result, _)) => result,
            Either::Right(_) => {
                window.release_slots(i64::from(limit));
                return Ok(());
            }
        };
        let deliveries = match received {
            Ok(deliveries) => {
                failures = 0;
                deliveries
            }
            Err(error) if is_transient_receive_error(&error) => {
                window.release_slots(i64::from(limit));
                settings.report(&error);
                failures = failures.saturating_add(1);
                let delay = backoff(failures, &error);
                match select(pin!(wait_stop(&mut stop_rx)), pin!(tokio::time::sleep(delay))).await {
                    Either::Left(_) => return Ok(()),
                    Either::Right(_) => continue,
                }
            }
            Err(error) => {
                window.release_slots(i64::from(limit));
                let _ = stop_tx.send(true);
                return Err(error);
            }
        };
        let got = i64::try_from(deliveries.len()).unwrap_or(0);
        window.set_backlog(got == i64::from(limit));
        if got < i64::from(limit) {
            window.release_slots(i64::from(limit) - got);
        }
        if deliveries.is_empty() {
            continue;
        }
        let mut iter = deliveries.into_iter();
        while let Some(delivery) = iter.next() {
            let lease = tracker.as_ref().map(|t| t.track(&delivery.id, &delivery.lease));
            let item = QueuedItem { delivery, lease };
            match select(pin!(job_tx.send(item)), pin!(wait_stop(&mut stop_rx))).await {
                Either::Left((Ok(()), _)) => {}
                Either::Left((Err(_), _)) | Either::Right(_) => {
                    window.done_one();
                    let rem = i64::try_from(iter.count()).unwrap_or(0);
                    window.release_slots(rem);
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
        let fixed = options.batch.is_some();
        let settings = Settings::new(options)?;
        let window = AdaptiveWindow::new(settings.concurrency, settings.batch, fixed);
        let buf_cap = window.ceiling();
        let (stop_tx, stop_rx) = watch::channel(false);
        let tracker = (!settings.options.disable_lease_renewal).then(|| LeaseTracker::new(settings.visibility));
        let renew_task = tracker.as_ref().map(|t| {
            tokio::spawn(t.clone().run(self.clone(), settings.options.on_error.clone()))
        });
        let (ack_tx, ack_rx) = mpsc::channel(buf_cap.saturating_mul(2).max(MAX_QUEUE_BATCH_MESSAGES));
        let ack_task = tokio::spawn(run_acker(self.clone(), ack_rx, settings.options.on_error.clone()));
        let (job_tx, mut job_rx) = mpsc::channel::<QueuedItem>(buf_cap);
        let mut recv_tasks = Vec::with_capacity(MAX_CONSUME_RECEIVERS);
        for i in 0..MAX_CONSUME_RECEIVERS {
            recv_tasks.push(tokio::spawn(run_receiver(
                self.clone(),
                settings.clone(),
                i > 0,
                window.clone(),
                job_tx.clone(),
                stop_tx.clone(),
                stop_rx.clone(),
                tracker.clone(),
            )));
        }
        drop(job_tx);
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
                        let _ = stop_tx.send(true);
                    }
                    Either::Right(_) => {}
                }
                continue;
            }
            if in_flight.is_empty() {
                match select(stop_fut.as_mut(), pin!(job_rx.recv())).await {
                    Either::Left(_) => {
                        stop_requested = true;
                        let _ = stop_tx.send(true);
                    }
                    Either::Right((Some(item), _)) => {
                        in_flight.push(self.process_item(item, &handler, &settings, &ack_tx, &window));
                    }
                    Either::Right((None, _)) => recv_closed = true,
                }
            } else {
                let next_job = pin!(job_rx.recv());
                let step = select(next_job, in_flight.next());
                match select(stop_fut.as_mut(), step).await {
                    Either::Left(_) => {
                        stop_requested = true;
                        let _ = stop_tx.send(true);
                    }
                    Either::Right((Either::Left((Some(item), _)), _)) => {
                        in_flight.push(self.process_item(item, &handler, &settings, &ack_tx, &window));
                    }
                    Either::Right((Either::Left((None, _)), _)) => recv_closed = true,
                    Either::Right((Either::Right(_), _)) => {}
                }
            }
        }

        let _ = stop_tx.send(true);
        for task in recv_tasks {
            if let Ok(Err(err)) = task.await {
                if recv_result.is_ok() {
                    recv_result = Err(err);
                }
            }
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
        window: &AdaptiveWindow,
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
            window.done_one();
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
                    window.done_one();
                    return;
                }
            },
            None => None,
        };
        let started = window.is_adaptive().then(Instant::now);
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
        if let Some(at) = started {
            window.observe(at.elapsed());
        }
        let lost_after = lease.as_ref().is_some_and(|l| l.tracker.untrack(l.key));
        if lost_after {
            window.done_one();
            return;
        }
        match outcome {
            None => {
                window.done_one();
            }
            Some(Ok(())) => {
                window.done_one();
                if ack_tx.send(AckMessage { id, lease: lease_token }).await.is_err() {
                    let err = SdkError::validation_error("Failed to enqueue acknowledgement.");
                    settings.report(&err);
                }
            }
            Some(Err(error)) => {
                window.done_one();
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
