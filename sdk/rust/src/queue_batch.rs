use serde::Deserialize;
use sha2::{Digest, Sha256};
use std::collections::{HashMap, HashSet, VecDeque};
use std::sync::{Arc, Mutex, PoisonError};
use tokio::sync::oneshot;

use crate::error::{ErrorKind, SdkError, SdkResult};
use crate::queue::{AckBatchResult, LeaseResult, SentMessage, LEASE_LOST};
use crate::transport::{Call, Transport};

pub(crate) const MAX_AUTO_BATCH_IN_FLIGHT: usize = 16;
pub(crate) const MAX_AUTO_BATCH_MESSAGES: usize = 250;
pub(crate) const MAX_AUTO_BATCH_BYTES: usize = 1_900_000;

#[derive(Debug, Clone, PartialEq, Eq, Hash)]
struct BatchKey {
    path: String,
    auth_hash: [u8; 32],
    retryable: bool,
    is_ack: bool,
}

#[derive(Deserialize)]
struct BatchReceiptsWire {
    #[serde(default)]
    messages: Vec<SentMessage>,
}

struct PendingSend {
    json: Vec<u8>,
    tx: oneshot::Sender<SdkResult<SentMessage>>,
}

struct PendingAck {
    id: String,
    lease: String,
    tx: oneshot::Sender<SdkResult<LeaseResult>>,
}

struct QueueSendState {
    in_flight: usize,
    pending: VecDeque<PendingSend>,
}

struct QueueAckState {
    in_flight: usize,
    pending: VecDeque<PendingAck>,
}

struct SendBatcher {
    pool: Arc<QueueBatcherPool>,
    key: BatchKey,
    transport: Transport,
    send_path: String,
    batch_path: String,
    state: Mutex<QueueSendState>,
}

struct AckBatcher {
    pool: Arc<QueueBatcherPool>,
    key: BatchKey,
    transport: Transport,
    ack_path: String,
    ack_batch_path: String,
    state: Mutex<QueueAckState>,
}

struct PoolInner {
    closed: bool,
    senders: HashMap<BatchKey, Arc<SendBatcher>>,
    ackers: HashMap<BatchKey, Arc<AckBatcher>>,
}

#[derive(Default)]
pub(crate) struct QueueBatcherPool {
    inner: Mutex<Option<PoolInner>>,
}

impl std::fmt::Debug for QueueBatcherPool {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("QueueBatcherPool").finish_non_exhaustive()
    }
}

fn closed_error() -> SdkError {
    SdkError::aborted("The TerraScale client was closed before the request was sent.")
}

fn lease_lost_error() -> SdkError {
    SdkError::new(ErrorKind::Http, LEASE_LOST, "The message lease is no longer active.", Some(409))
}

fn should_split(error: &SdkError) -> bool {
    matches!(error.status, Some(400 | 413))
}

pub(crate) fn auth_hash_for(token: Option<&str>, api_key: Option<&[u8]>, headers: &reqwest::header::HeaderMap) -> [u8; 32] {
    let mut extra = Vec::new();
    for (name, value) in headers {
        if name == reqwest::header::AUTHORIZATION {
            continue;
        }
        if let Ok(text) = value.to_str() {
            extra.push((name.as_str().to_owned(), text.to_owned()));
        }
    }
    extra.sort();
    compute_auth_hash(token, api_key, &extra)
}

pub(crate) fn compute_auth_hash(token: Option<&str>, api_key: Option<&[u8]>, extra_headers: &[(String, String)]) -> [u8; 32] {
    let mut hasher = Sha256::new();
    if let Some(t) = token.filter(|v| !v.is_empty()) {
        hasher.update(b"t:");
        hasher.update(t.as_bytes());
        hasher.update(b"\n");
    } else if let Some(k) = api_key.filter(|v| !v.is_empty()) {
        hasher.update(b"k:");
        hasher.update(k);
        hasher.update(b"\n");
    }
    for (name, value) in extra_headers {
        hasher.update(b"h:");
        hasher.update(name.as_bytes());
        hasher.update(b"=");
        hasher.update(value.as_bytes());
        hasher.update(b"\n");
    }
    let out = hasher.finalize();
    let mut result = [0u8; 32];
    result.copy_from_slice(&out);
    result
}

struct SendSlotGuard {
    batcher: Arc<SendBatcher>,
}

impl Drop for SendSlotGuard {
    fn drop(&mut self) {
        let next = self.batcher.next_work();
        match next {
            NextSend::Idle => self.batcher.pool.remove_sender_if_idle(&self.batcher.key, &self.batcher),
            other => {
                let batcher = self.batcher.clone();
                tokio::spawn(async move {
                    batcher.run_loop(other).await;
                });
            }
        }
    }
}

struct AckSlotGuard {
    batcher: Arc<AckBatcher>,
}

impl Drop for AckSlotGuard {
    fn drop(&mut self) {
        let next = self.batcher.next_work();
        match next {
            NextAck::Idle => self.batcher.pool.remove_acker_if_idle(&self.batcher.key, &self.batcher),
            other => {
                let batcher = self.batcher.clone();
                tokio::spawn(async move {
                    batcher.run_loop(other).await;
                });
            }
        }
    }
}

enum SendAcquire {
    Direct(SendSlotGuard, Vec<u8>),
    Queued(oneshot::Receiver<SdkResult<SentMessage>>),
}

enum AckAcquire {
    Direct(AckSlotGuard, String, String),
    Queued(oneshot::Receiver<SdkResult<LeaseResult>>),
}

impl QueueBatcherPool {
    pub(crate) fn new() -> Self {
        Self {
            inner: Mutex::new(Some(PoolInner {
                closed: false,
                senders: HashMap::new(),
                ackers: HashMap::new(),
            })),
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub(crate) async fn enqueue_send(
        self: &Arc<Self>,
        transport: &Transport,
        base_path: &str,
        send_path: &str,
        batch_path: &str,
        auth_hash: [u8; 32],
        retryable: bool,
        json: Vec<u8>,
    ) -> SdkResult<SentMessage> {
        let key = BatchKey { path: base_path.to_owned(), auth_hash, retryable, is_ack: false };
        let (acquired, spawn_work) = {
            let mut guard = self.inner.lock().unwrap_or_else(PoisonError::into_inner);
            let inner = guard.get_or_insert_with(|| PoolInner {
                closed: false,
                senders: HashMap::new(),
                ackers: HashMap::new(),
            });
            if inner.closed {
                return Err(closed_error());
            }
            let batcher = inner
                .senders
                .entry(key.clone())
                .or_insert_with(|| {
                    Arc::new(SendBatcher {
                        pool: self.clone(),
                        key,
                        transport: transport.clone(),
                        send_path: send_path.to_owned(),
                        batch_path: batch_path.to_owned(),
                        state: Mutex::new(QueueSendState { in_flight: 0, pending: VecDeque::new() }),
                    })
                })
                .clone();
            let mut st = batcher.state.lock().unwrap_or_else(PoisonError::into_inner);
            if st.in_flight == 0 && st.pending.is_empty() {
                st.in_flight = 1;
                drop(st);
                (SendAcquire::Direct(SendSlotGuard { batcher }, json), None)
            } else {
                let (tx, rx) = oneshot::channel();
                let entry = PendingSend { json, tx };
                if st.in_flight < MAX_AUTO_BATCH_IN_FLIGHT && st.pending.is_empty() {
                    st.in_flight = st.in_flight.saturating_add(1);
                    drop(st);
                    (SendAcquire::Queued(rx), Some((batcher, entry)))
                } else {
                    st.pending.push_back(entry);
                    (SendAcquire::Queued(rx), None)
                }
            }
        };
        if let Some((batcher, entry)) = spawn_work {
            tokio::spawn(async move {
                batcher.run_loop(NextSend::Single(entry)).await;
            });
        }
        match acquired {
            SendAcquire::Direct(guard, json) => {
                let res = transport.json(Call::post(send_path.to_owned(), None).json_bytes(json)).await;
                drop(guard);
                res
            }
            SendAcquire::Queued(rx) => rx.await.map_err(|_| closed_error())?,
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub(crate) async fn enqueue_ack(
        self: &Arc<Self>,
        transport: &Transport,
        base_path: &str,
        ack_path: &str,
        ack_batch_path: &str,
        auth_hash: [u8; 32],
        id: String,
        lease: String,
    ) -> SdkResult<LeaseResult> {
        let key = BatchKey { path: base_path.to_owned(), auth_hash, retryable: false, is_ack: true };
        let (acquired, spawn_work) = {
            let mut guard = self.inner.lock().unwrap_or_else(PoisonError::into_inner);
            let inner = guard.get_or_insert_with(|| PoolInner {
                closed: false,
                senders: HashMap::new(),
                ackers: HashMap::new(),
            });
            if inner.closed {
                return Err(closed_error());
            }
            let batcher = inner
                .ackers
                .entry(key.clone())
                .or_insert_with(|| {
                    Arc::new(AckBatcher {
                        pool: self.clone(),
                        key,
                        transport: transport.clone(),
                        ack_path: ack_path.to_owned(),
                        ack_batch_path: ack_batch_path.to_owned(),
                        state: Mutex::new(QueueAckState { in_flight: 0, pending: VecDeque::new() }),
                    })
                })
                .clone();
            let mut st = batcher.state.lock().unwrap_or_else(PoisonError::into_inner);
            if st.in_flight == 0 && st.pending.is_empty() {
                st.in_flight = 1;
                drop(st);
                (AckAcquire::Direct(AckSlotGuard { batcher }, id, lease), None)
            } else {
                let (tx, rx) = oneshot::channel();
                if st.in_flight < MAX_AUTO_BATCH_IN_FLIGHT && st.pending.is_empty() {
                    st.in_flight = st.in_flight.saturating_add(1);
                    drop(st);
                    (AckAcquire::Queued(rx), Some((batcher, PendingAck { id, lease, tx })))
                } else {
                    st.pending.push_back(PendingAck { id, lease, tx });
                    (AckAcquire::Queued(rx), None)
                }
            }
        };
        if let Some((batcher, entry)) = spawn_work {
            tokio::spawn(async move {
                batcher.run_loop(NextAck::Single(entry)).await;
            });
        }
        match acquired {
            AckAcquire::Direct(guard, id, lease) => {
                let encoded = crate::queue::encode_ack_bytes(&id, &lease);
                let res = transport.json(Call::post(ack_path.to_owned(), None).json_bytes(encoded)).await;
                drop(guard);
                res
            }
            AckAcquire::Queued(rx) => rx.await.map_err(|_| closed_error())?,
        }
    }

    pub(crate) fn close(&self) {
        let (senders, ackers) = {
            let mut guard = self.inner.lock().unwrap_or_else(PoisonError::into_inner);
            let Some(inner) = guard.as_mut() else {
                return;
            };
            if inner.closed {
                return;
            }
            inner.closed = true;
            let s: Vec<Arc<SendBatcher>> = inner.senders.drain().map(|(_, v)| v).collect();
            let a: Vec<Arc<AckBatcher>> = inner.ackers.drain().map(|(_, v)| v).collect();
            (s, a)
        };
        for batcher in senders {
            let mut st = batcher.state.lock().unwrap_or_else(PoisonError::into_inner);
            while let Some(entry) = st.pending.pop_front() {
                let _ = entry.tx.send(Err(closed_error()));
            }
        }
        for batcher in ackers {
            let mut st = batcher.state.lock().unwrap_or_else(PoisonError::into_inner);
            while let Some(entry) = st.pending.pop_front() {
                let _ = entry.tx.send(Err(closed_error()));
            }
        }
    }

    fn remove_sender_if_idle(&self, key: &BatchKey, batcher: &Arc<SendBatcher>) {
        let mut guard = self.inner.lock().unwrap_or_else(PoisonError::into_inner);
        let Some(inner) = guard.as_mut() else {
            return;
        };
        let idle = {
            let st = batcher.state.lock().unwrap_or_else(PoisonError::into_inner);
            st.in_flight == 0 && st.pending.is_empty()
        };
        if idle && inner.senders.get(key).is_some_and(|cur| Arc::ptr_eq(cur, batcher)) {
            inner.senders.remove(key);
        }
    }

    fn remove_acker_if_idle(&self, key: &BatchKey, batcher: &Arc<AckBatcher>) {
        let mut guard = self.inner.lock().unwrap_or_else(PoisonError::into_inner);
        let Some(inner) = guard.as_mut() else {
            return;
        };
        let idle = {
            let st = batcher.state.lock().unwrap_or_else(PoisonError::into_inner);
            st.in_flight == 0 && st.pending.is_empty()
        };
        if idle && inner.ackers.get(key).is_some_and(|cur| Arc::ptr_eq(cur, batcher)) {
            inner.ackers.remove(key);
        }
    }
}

impl SendBatcher {
    async fn run_loop(self: Arc<Self>, mut next: NextSend) {
        loop {
            match next {
                NextSend::Idle => {
                    self.pool.remove_sender_if_idle(&self.key, &self);
                    return;
                }
                NextSend::Single(current) => {
                    if !current.tx.is_closed() {
                        let res = self.transport.json(Call::post(self.send_path.clone(), None).json_bytes(current.json)).await;
                        let _ = current.tx.send(res);
                    }
                }
                NextSend::Batch(entries) => {
                    let mut total = 14usize.saturating_add(entries.len());
                    for entry in &entries {
                        total = total.saturating_add(entry.json.len());
                    }
                    let mut body = Vec::with_capacity(total);
                    body.extend_from_slice(br#"{"messages":["#);
                    for (i, entry) in entries.iter().enumerate() {
                        if i > 0 {
                            body.push(b',');
                        }
                        body.extend_from_slice(&entry.json);
                    }
                    body.extend_from_slice(b"]}");

                    let result: SdkResult<BatchReceiptsWire> =
                        self.transport.json(Call::post(self.batch_path.clone(), None).json_bytes(body)).await;

                    match result {
                        Ok(wire) if wire.messages.len() == entries.len() => {
                            for (entry, receipt) in entries.into_iter().zip(wire.messages) {
                                let _ = entry.tx.send(Ok(receipt));
                            }
                        }
                        Ok(_) => {
                            let err = SdkError::parse_error("Batch response count did not match request count.");
                            for entry in entries {
                                let _ = entry.tx.send(Err(err.clone()));
                            }
                        }
                        Err(ref err) if should_split(err) => {
                            let mut handles = Vec::with_capacity(entries.len());
                            for entry in entries {
                                if entry.tx.is_closed() {
                                    continue;
                                }
                                let transport = self.transport.clone();
                                let path = self.send_path.clone();
                                handles.push(tokio::spawn(async move {
                                    let res = transport.json(Call::post(path, None).json_bytes(entry.json)).await;
                                    let _ = entry.tx.send(res);
                                }));
                            }
                            for h in handles {
                                let _ = h.await;
                            }
                        }
                        Err(err) => {
                            for entry in entries {
                                let _ = entry.tx.send(Err(err.clone()));
                            }
                        }
                    }
                }
            }
            next = self.next_work();
        }
    }

    fn next_work(&self) -> NextSend {
        let mut st = self.state.lock().unwrap_or_else(PoisonError::into_inner);
        while let Some(front) = st.pending.front() {
            if front.tx.is_closed() {
                st.pending.pop_front();
                continue;
            }
            break;
        }
        let Some(first) = st.pending.pop_front() else {
            st.in_flight = st.in_flight.saturating_sub(1);
            return NextSend::Idle;
        };
        let mut bytes = first.json.len();
        if bytes >= MAX_AUTO_BATCH_BYTES || st.pending.is_empty() {
            return NextSend::Single(first);
        }
        let mut batch = Vec::with_capacity(st.pending.len().min(MAX_AUTO_BATCH_MESSAGES).saturating_add(1));
        batch.push(first);
        while batch.len() < MAX_AUTO_BATCH_MESSAGES {
            let Some(next) = st.pending.front() else {
                break;
            };
            if next.tx.is_closed() {
                st.pending.pop_front();
                continue;
            }
            let added = next.json.len().saturating_add(1);
            if bytes.saturating_add(added) > MAX_AUTO_BATCH_BYTES {
                break;
            }
            if let Some(item) = st.pending.pop_front() {
                bytes = bytes.saturating_add(added);
                batch.push(item);
            }
        }
        if batch.len() == 1 {
            match batch.pop() {
                Some(only) => NextSend::Single(only),
                None => NextSend::Idle,
            }
        } else {
            NextSend::Batch(batch)
        }
    }
}

enum NextSend {
    Idle,
    Single(PendingSend),
    Batch(Vec<PendingSend>),
}

impl AckBatcher {
    async fn run_loop(self: Arc<Self>, mut next: NextAck) {
        loop {
            match next {
                NextAck::Idle => {
                    self.pool.remove_acker_if_idle(&self.key, &self);
                    return;
                }
                NextAck::Single(current) => {
                    if !current.tx.is_closed() {
                        let encoded = crate::queue::encode_ack_bytes(&current.id, &current.lease);
                        let res = self.transport.json(Call::post(self.ack_path.clone(), None).json_bytes(encoded)).await;
                        let _ = current.tx.send(res);
                    }
                }
                NextAck::Batch(entries) => {
                    let mut body = Vec::with_capacity(entries.len().saturating_mul(84).saturating_add(16));
                    body.extend_from_slice(br#"{"messages":["#);
                    for (i, entry) in entries.iter().enumerate() {
                        if i > 0 {
                            body.push(b',');
                        }
                        crate::queue::write_ack_item(&mut body, &entry.id, &entry.lease);
                    }
                    body.extend_from_slice(b"]}");

                    let result: SdkResult<AckBatchResult> =
                        self.transport.json(Call::post(self.ack_batch_path.clone(), None).json_bytes(body)).await;

                    match result {
                        Ok(res) => {
                            if res.lost.is_empty() {
                                for entry in entries {
                                    let _ = entry.tx.send(Ok(LeaseResult { id: entry.id, expires_at: None }));
                                }
                            } else {
                                let lost: HashSet<String> = res.lost.into_iter().collect();
                                for entry in entries {
                                    if lost.contains(&entry.id) {
                                        let _ = entry.tx.send(Err(lease_lost_error()));
                                    } else {
                                        let _ = entry.tx.send(Ok(LeaseResult { id: entry.id, expires_at: None }));
                                    }
                                }
                            }
                        }
                        Err(ref err) if should_split(err) => {
                            let mut handles = Vec::with_capacity(entries.len());
                            for entry in entries {
                                if entry.tx.is_closed() {
                                    continue;
                                }
                                let transport = self.transport.clone();
                                let path = self.ack_path.clone();
                                handles.push(tokio::spawn(async move {
                                    let encoded = crate::queue::encode_ack_bytes(&entry.id, &entry.lease);
                                    let res = transport.json(Call::post(path, None).json_bytes(encoded)).await;
                                    let _ = entry.tx.send(res);
                                }));
                            }
                            for h in handles {
                                let _ = h.await;
                            }
                        }
                        Err(err) => {
                            for entry in entries {
                                let _ = entry.tx.send(Err(err.clone()));
                            }
                        }
                    }
                }
            }
            next = self.next_work();
        }
    }

    fn next_work(&self) -> NextAck {
        let mut st = self.state.lock().unwrap_or_else(PoisonError::into_inner);
        while let Some(front) = st.pending.front() {
            if front.tx.is_closed() {
                st.pending.pop_front();
                continue;
            }
            break;
        }
        let Some(first) = st.pending.pop_front() else {
            st.in_flight = st.in_flight.saturating_sub(1);
            return NextAck::Idle;
        };
        if st.pending.is_empty() {
            return NextAck::Single(first);
        }
        let mut batch = Vec::with_capacity(st.pending.len().min(MAX_AUTO_BATCH_MESSAGES).saturating_add(1));
        let mut seen: Option<HashSet<String>> = None;
        batch.push(first);
        while batch.len() < MAX_AUTO_BATCH_MESSAGES {
            let Some(next) = st.pending.front() else {
                break;
            };
            if next.tx.is_closed() {
                st.pending.pop_front();
                continue;
            }
            let duplicate = if batch.len() == 1 {
                if next.id == batch[0].id {
                    true
                } else {
                    let mut set = HashSet::with_capacity(st.pending.len().min(MAX_AUTO_BATCH_MESSAGES).saturating_add(1));
                    set.insert(batch[0].id.clone());
                    set.insert(next.id.clone());
                    seen = Some(set);
                    false
                }
            } else if let Some(ref mut set) = seen {
                !set.insert(next.id.clone())
            } else {
                false
            };
            if duplicate {
                break;
            }
            if let Some(item) = st.pending.pop_front() {
                batch.push(item);
            }
        }
        if batch.len() == 1 {
            match batch.pop() {
                Some(only) => NextAck::Single(only),
                None => NextAck::Idle,
            }
        } else {
            NextAck::Batch(batch)
        }
    }
}

enum NextAck {
    Idle,
    Single(PendingAck),
    Batch(Vec<PendingAck>),
}
