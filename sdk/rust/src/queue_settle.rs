use futures_util::future::{select, Either};
use futures_util::stream::FuturesUnordered;
use futures_util::StreamExt;
use std::pin::pin;
use std::time::Duration;
use tokio::sync::mpsc;

use crate::error::{ErrorKind, SdkError};
use crate::queue::{AckMessage, Queue, RetryOptions, LEASE_LOST, MAX_QUEUE_BATCH_MESSAGES};
use crate::queue_consume::{report_hook, ConsumeErrorHook};

const MAX_ACK_IN_FLIGHT: usize = 10;
const CONSUME_ACK_BATCH_THRESHOLD: usize = 100;

pub(crate) async fn run_acker(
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

impl Queue {
    pub(crate) async fn hand_back(&self, messages: &[AckMessage]) {
        let mut parts = FuturesUnordered::new();
        for part in messages.chunks(MAX_QUEUE_BATCH_MESSAGES) {
            if parts.len() >= 4 {
                let _ = parts.next().await;
            }
            parts.push(self.hand_back_part(part));
        }
        while parts.next().await.is_some() {}
    }

    async fn hand_back_part(&self, part: &[AckMessage]) {
        let Err(error) = self.release(part, None).await else { return };
        if !matches!(error.status, Some(404 | 405)) {
            return;
        }
        let retry = RetryOptions { delay: Some(Duration::ZERO), error: None };
        let mut retries = FuturesUnordered::new();
        for message in part {
            if retries.len() >= 16 {
                let _ = retries.next().await;
            }
            retries.push(self.retry(&message.id, &message.lease, Some(&retry), None));
        }
        while retries.next().await.is_some() {}
    }
}
