use futures_util::future::{select, Either};
use futures_util::stream::FuturesUnordered;
use futures_util::{FutureExt, StreamExt};
use serde::de::DeserializeOwned;
use serde_json::Value;
use std::fmt;
use std::future::Future;
use std::panic::AssertUnwindSafe;
use std::pin::pin;
use std::sync::Arc;
use std::time::Duration;

use crate::error::{ErrorKind, SdkError, SdkResult};
use crate::queue::{visibility_seconds, Queue, QueueDelivery, ReceiveOptions, DEFAULT_QUEUE_VISIBILITY, LEASE_LOST, MAX_QUEUE_RECEIVE_LIMIT, MAX_QUEUE_WAIT};

pub const DEFAULT_CONSUME_BATCH: u32 = 10;
pub const DEFAULT_CONSUME_WAIT: Duration = Duration::from_secs(20);
pub const HANDLER_FAILED: &str = "handler_failed";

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

struct Settings {
    batch: u32,
    concurrency: usize,
    wait: Duration,
    visibility: Option<Duration>,
    options: ConsumeOptions,
}

impl Settings {
    fn new(options: ConsumeOptions) -> SdkResult<Self> {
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
        Ok(Self { batch, concurrency, wait, visibility: options.visibility, options })
    }

    fn report(&self, error: &SdkError) {
        if let Some(hook) = &self.options.on_error {
            let _ = std::panic::catch_unwind(AssertUnwindSafe(|| hook(error)));
        }
    }
}

fn handler_error(detail: impl fmt::Display) -> SdkError {
    SdkError::new(ErrorKind::Network, HANDLER_FAILED, format!("Queue handler failed: {detail}"), None)
}

fn backoff(failures: u32, error: &SdkError) -> Duration {
    if let Some(seconds) = error.retry_after_seconds.filter(|s| *s > 0) {
        return Duration::from_secs(seconds.min(60));
    }
    Duration::from_millis(100u64 << failures.min(6)).min(Duration::from_secs(5))
}

impl Queue {
    pub async fn consume<T, F, Fut, E>(&self, handler: F, options: ConsumeOptions) -> SdkResult<()>
    where
        T: DeserializeOwned,
        F: Fn(QueueDelivery<T>) -> Fut,
        Fut: Future<Output = Result<(), E>>,
        E: fmt::Display,
    {
        let settings = Settings::new(options)?;
        let mut in_flight = FuturesUnordered::new();
        let mut failures: u32 = 0;
        loop {
            while in_flight.len() >= settings.concurrency {
                in_flight.next().await;
            }
            let free = settings.concurrency.saturating_sub(in_flight.len()).max(1);
            let limit = u32::try_from(free).unwrap_or(settings.batch).min(settings.batch);
            let request = ReceiveOptions { limit: Some(limit), wait: Some(settings.wait), visibility: settings.visibility };
            let received = {
                let mut receive = pin!(self.receive::<Value>(&request, None));
                loop {
                    if in_flight.is_empty() {
                        break receive.await;
                    }
                    match select(receive.as_mut(), in_flight.next()).await {
                        Either::Left((result, _)) => break result,
                        Either::Right(_) => continue,
                    }
                }
            };
            let deliveries = match received {
                Ok(deliveries) => {
                    failures = 0;
                    deliveries
                }
                Err(error) if error.is_retryable() => {
                    settings.report(&error);
                    failures = failures.saturating_add(1);
                    let delay = backoff(failures, &error);
                    let mut sleep = pin!(tokio::time::sleep(delay));
                    loop {
                        if in_flight.is_empty() {
                            sleep.as_mut().await;
                            break;
                        }
                        match select(sleep.as_mut(), in_flight.next()).await {
                            Either::Left(_) => break,
                            Either::Right(_) => continue,
                        }
                    }
                    continue;
                }
                Err(error) => {
                    while in_flight.next().await.is_some() {}
                    return Err(error);
                }
            };
            for delivery in deliveries {
                in_flight.push(self.process(delivery, &handler, &settings));
            }
        }
    }

    async fn process<T, F, Fut, E>(&self, delivery: QueueDelivery<Value>, handler: &F, settings: &Settings)
    where
        T: DeserializeOwned,
        F: Fn(QueueDelivery<T>) -> Fut,
        Fut: Future<Output = Result<(), E>>,
        E: fmt::Display,
    {
        let id = delivery.id.clone();
        let lease = delivery.lease.clone();
        let snapshot = settings.options.retry_delay.as_ref().map(|_| delivery.clone());
        let outcome = match delivery.decode::<T>() {
            Err(error) => Some(Err(error)),
            Ok(typed) => {
                let work = AssertUnwindSafe(handler(typed)).catch_unwind().map(|result| match result {
                    Ok(Ok(())) => Ok(()),
                    Ok(Err(error)) => Err(handler_error(error)),
                    Err(_) => Err(SdkError::callback_panicked("queue handler")),
                });
                if settings.options.disable_lease_renewal {
                    Some(work.await)
                } else {
                    let renew = self.renew(&id, &lease, settings);
                    match select(pin!(work), pin!(renew)).await {
                        Either::Left((result, _)) => Some(result),
                        Either::Right((error, _)) => {
                            settings.report(&error);
                            None
                        }
                    }
                }
            }
        };
        match outcome {
            None => {}
            Some(Ok(())) => {
                if let Err(error) = self.ack(&id, &lease, None).await {
                    settings.report(&error);
                }
            }
            Some(Err(error)) => {
                settings.report(&error);
                let delay = match (&settings.options.retry_delay, &snapshot) {
                    (Some(hook), Some(delivery)) => {
                        std::panic::catch_unwind(AssertUnwindSafe(|| hook(delivery, &error))).ok().flatten()
                    }
                    _ => None,
                };
                if let Err(error) = self.retry(&id, &lease, delay, None).await {
                    settings.report(&error);
                }
            }
        }
    }

    async fn renew(&self, id: &str, lease: &str, settings: &Settings) -> SdkError {
        let visibility = settings.visibility.unwrap_or(DEFAULT_QUEUE_VISIBILITY);
        let period = visibility / 2;
        loop {
            tokio::time::sleep(period).await;
            match self.extend(id, lease, Some(visibility), None).await {
                Ok(_) => {}
                Err(error) if error.code == LEASE_LOST => return error,
                Err(error) => settings.report(&error),
            }
        }
    }
}
