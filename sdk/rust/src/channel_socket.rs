use futures_util::future::{select, Either};
use serde::Serialize;
use serde_json::Value;
use std::collections::HashMap;
use std::pin::pin;
use std::sync::{Arc, Mutex, PoisonError};
use std::time::Duration;
use tokio::sync::{mpsc, oneshot, watch};
use tokio::time::Instant;

use crate::channels::{to_data, ChannelEvent, ChannelEventOp, ChannelFrame, PresenceMember};
use crate::database::Database;
use crate::error::{SdkError, SdkResult};
use crate::queue::check_resource_name;
use crate::transport::Transport;
use crate::websocket::{dial, WsReader, WsWriter, OP_PING, OP_TEXT};

pub const DEFAULT_CHANNEL_PING_INTERVAL: Duration = Duration::from_secs(25);
pub const DEFAULT_CHANNEL_BUFFER: usize = 256;
const MAX_RECONNECT_DELAY: Duration = Duration::from_secs(30);

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum ChannelSocketStatus {
    Connecting,
    Open,
    Closed,
}

#[derive(Debug, Clone)]
pub struct ChannelSocketOptions {
    pub reconnect: bool,
    pub reconnect_delay: Duration,
    pub ping_interval: Duration,
    pub buffer: usize,
    pub join_timeout: Duration,
}

impl Default for ChannelSocketOptions {
    fn default() -> Self {
        Self {
            reconnect: true,
            reconnect_delay: Duration::from_millis(500),
            ping_interval: DEFAULT_CHANNEL_PING_INTERVAL,
            buffer: DEFAULT_CHANNEL_BUFFER,
            join_timeout: Duration::from_secs(30),
        }
    }
}

struct Entry {
    tx: mpsc::Sender<ChannelEvent>,
    joined: Option<oneshot::Sender<SdkResult<()>>>,
    tracked: Option<Value>,
    members: Vec<PresenceMember>,
    generation: u64,
}

#[derive(Default)]
struct State {
    channels: HashMap<String, Entry>,
    writer: Option<Arc<WsWriter>>,
    error: Option<SdkError>,
    retry_after_ms: Option<u64>,
    closed: bool,
    generation: u64,
}

struct Inner {
    transport: Transport,
    path: String,
    options: ChannelSocketOptions,
    state: Mutex<State>,
    status: watch::Sender<ChannelSocketStatus>,
    shutdown: watch::Sender<bool>,
}

impl Inner {
    fn lock(&self) -> std::sync::MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn closed_error(&self) -> SdkError {
        self.lock().error.clone().unwrap_or_else(|| SdkError::aborted("The channel socket is closed."))
    }

    async fn write(&self, frame: &ChannelFrame<'_>) -> SdkResult<()> {
        let bytes = frame.encode()?;
        let writer = {
            let state = self.lock();
            if state.closed {
                return Err(state.error.clone().unwrap_or_else(|| SdkError::aborted("The channel socket is closed.")));
            }
            state.writer.clone()
        };
        match writer {
            Some(writer) => writer.send(OP_TEXT, &bytes).await,
            None => Err(SdkError::network("the channel socket is reconnecting")),
        }
    }

    fn dispatch(&self, event: ChannelEvent) {
        let mut state = self.lock();
        let Some(entry) = state.channels.get_mut(&event.channel) else {
            return;
        };
        match event.op {
            ChannelEventOp::Subscribed => {
                if let Some(joined) = entry.joined.take() {
                    let _ = joined.send(Ok(()));
                }
            }
            ChannelEventOp::Error => {
                if let Some(joined) = entry.joined.take() {
                    let error = event.error().unwrap_or_else(|| SdkError::aborted("Channel join failed."));
                    let _ = joined.send(Err(error));
                    return;
                }
            }
            ChannelEventOp::Presence => {
                if let Ok(members) = event.presence() {
                    entry.members = members;
                }
            }
            ChannelEventOp::Unsubscribed | ChannelEventOp::Broadcast | ChannelEventOp::Unknown => {}
        }
        let _ = entry.tx.try_send(event);
    }

    fn finish(&self, error: Option<SdkError>) {
        {
            let mut state = self.lock();
            state.closed = true;
            state.writer = None;
            state.error = error.clone();
            for (_, mut entry) in state.channels.drain() {
                if let Some(joined) = entry.joined.take() {
                    let _ = joined.send(Err(error.clone().unwrap_or_else(|| SdkError::aborted("The channel socket is closed."))));
                }
            }
        }
        self.status.send_replace(ChannelSocketStatus::Closed);
    }
}

#[derive(Debug)]
pub struct ChannelSocket {
    inner: Arc<Inner>,
}

impl std::fmt::Debug for Inner {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("ChannelSocket").field("path", &self.path).field("status", &*self.status.borrow()).finish_non_exhaustive()
    }
}

impl Database {
    pub async fn connect_channels(&self, options: ChannelSocketOptions) -> SdkResult<ChannelSocket> {
        let path = self.path(&["channels", "socket"])?;
        let runtime = tokio::runtime::Handle::try_current()
            .map_err(|_| SdkError::invalid_request("Channel sockets require a Tokio runtime."))?;
        let (reader, writer) = dial(self.transport(), path.clone()).await?;
        let (status, _) = watch::channel(ChannelSocketStatus::Open);
        let (shutdown, stop) = watch::channel(false);
        let inner = Arc::new(Inner {
            transport: self.transport().clone(),
            path,
            options,
            state: Mutex::new(State { writer: Some(writer), ..State::default() }),
            status,
            shutdown,
        });
        runtime.spawn(run(inner.clone(), reader, stop));
        Ok(ChannelSocket { inner })
    }
}

impl ChannelSocket {
    pub fn status(&self) -> ChannelSocketStatus {
        *self.inner.status.borrow()
    }

    pub fn status_receiver(&self) -> watch::Receiver<ChannelSocketStatus> {
        self.inner.status.subscribe()
    }

    pub fn error(&self) -> Option<SdkError> {
        self.inner.lock().error.clone()
    }

    pub fn close(&self) {
        self.inner.shutdown.send_replace(true);
    }

    pub async fn closed(&self) {
        let mut status = self.inner.status.subscribe();
        let _ = status.wait_for(|s| *s == ChannelSocketStatus::Closed).await;
    }

    pub async fn join(&self, name: &str) -> SdkResult<Channel> {
        check_resource_name("Channel", name)?;
        let (tx, rx) = mpsc::channel(self.inner.options.buffer.max(1));
        let (joined_tx, joined_rx) = oneshot::channel();
        let (generation, writer) = {
            let mut state = self.inner.lock();
            if state.closed {
                return Err(state.error.clone().unwrap_or_else(|| SdkError::aborted("The channel socket is closed.")));
            }
            if state.channels.contains_key(name) {
                return Err(SdkError::new(
                    crate::error::ErrorKind::Invalid,
                    "conflict",
                    format!("Channel {name} is already joined on this socket."),
                    None,
                ));
            }
            state.generation = state.generation.wrapping_add(1);
            let generation = state.generation;
            state.channels.insert(
                name.to_owned(),
                Entry { tx, joined: Some(joined_tx), tracked: None, members: Vec::new(), generation },
            );
            (generation, state.writer.clone())
        };
        let channel = Channel { inner: self.inner.clone(), name: name.to_owned(), rx, generation, left: false };
        if let Some(writer) = writer {
            let frame = ChannelFrame { op: "subscribe", channel: name, event: None, data: None }.encode()?;
            let _ = writer.send(OP_TEXT, &frame).await;
        }
        let timeout = self.inner.options.join_timeout;
        match tokio::time::timeout(timeout, joined_rx).await {
            Ok(Ok(Ok(()))) => Ok(channel),
            Ok(Ok(Err(error))) => Err(error),
            Ok(Err(_)) => Err(self.inner.closed_error()),
            Err(_) => Err(SdkError::timeout(u64::try_from(timeout.as_millis()).unwrap_or(u64::MAX))),
        }
    }
}

impl Drop for ChannelSocket {
    fn drop(&mut self) {
        self.close();
    }
}

#[derive(Debug)]
pub struct Channel {
    inner: Arc<Inner>,
    name: String,
    rx: mpsc::Receiver<ChannelEvent>,
    generation: u64,
    left: bool,
}

impl Channel {
    pub fn name(&self) -> &str {
        &self.name
    }

    pub async fn recv(&mut self) -> Option<ChannelEvent> {
        self.rx.recv().await
    }

    pub fn try_recv(&mut self) -> Option<ChannelEvent> {
        self.rx.try_recv().ok()
    }

    pub fn presence(&self) -> Vec<PresenceMember> {
        self.inner.lock().channels.get(&self.name).filter(|e| e.generation == self.generation).map(|e| e.members.clone()).unwrap_or_default()
    }

    pub async fn broadcast<D: Serialize + ?Sized>(&self, event: &str, data: &D) -> SdkResult<()> {
        if event.is_empty() {
            return Err(SdkError::validation_error("Broadcast requires an event name."));
        }
        let data = to_data(data, "Broadcast data")?;
        self.inner.write(&ChannelFrame { op: "broadcast", channel: &self.name, event: Some(event), data: Some(&data) }).await
    }

    pub async fn track<D: Serialize + ?Sized>(&self, data: &D) -> SdkResult<()> {
        let data = to_data(data, "Presence data")?;
        let frame = ChannelFrame { op: "track", channel: &self.name, event: None, data: Some(&data) };
        frame.encode()?;
        if let Some(entry) = self.inner.lock().channels.get_mut(&self.name).filter(|e| e.generation == self.generation) {
            entry.tracked = Some(data.clone());
        }
        self.inner.write(&frame).await
    }

    pub async fn untrack(&self) -> SdkResult<()> {
        if let Some(entry) = self.inner.lock().channels.get_mut(&self.name).filter(|e| e.generation == self.generation) {
            entry.tracked = None;
        }
        self.inner.write(&ChannelFrame { op: "untrack", channel: &self.name, event: None, data: None }).await
    }

    pub async fn leave(mut self) -> SdkResult<()> {
        self.left = true;
        self.forget();
        self.inner.write(&ChannelFrame { op: "unsubscribe", channel: &self.name, event: None, data: None }).await
    }

    fn forget(&self) -> bool {
        let mut state = self.inner.lock();
        let owned = state.channels.get(&self.name).is_some_and(|e| e.generation == self.generation);
        if owned {
            state.channels.remove(&self.name);
        }
        owned && !state.closed
    }
}

impl Drop for Channel {
    fn drop(&mut self) {
        if self.left || !self.forget() {
            return;
        }
        let Ok(runtime) = tokio::runtime::Handle::try_current() else {
            return;
        };
        let inner = self.inner.clone();
        let name = std::mem::take(&mut self.name);
        runtime.spawn(async move {
            let _ = inner.write(&ChannelFrame { op: "unsubscribe", channel: &name, event: None, data: None }).await;
        });
    }
}

fn is_fatal_close_code(code: &str) -> bool {
    matches!(
        code,
        "api_key_revoked"
            | "session_revoked"
            | "unauthorized"
            | "forbidden"
            | "insufficient_scope"
            | "insufficient_role"
            | "project_deleted"
            | "database_deleted"
            | "quota_exceeded"
    )
}

fn jitter_delay(base: Duration, attempt: u32) -> Duration {
    let scaled = base.saturating_mul(1 << attempt.saturating_sub(1).min(6)).min(MAX_RECONNECT_DELAY);
    let nanos = u64::from(std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap_or_default().subsec_nanos());
    let half = scaled / 2;
    let half_ms = u64::try_from(half.as_millis()).unwrap_or(1).max(1);
    half + Duration::from_millis(nanos % half_ms)
}

enum Served {
    Shutdown,
    Fatal(SdkError),
    Failed(SdkError),
}

async fn serve(inner: &Inner, reader: &mut WsReader, writer: &WsWriter, stop: &mut watch::Receiver<bool>) -> Served {
    let ping = inner.options.ping_interval.max(Duration::from_secs(1));
    let mut last_read = Instant::now();
    loop {
        let mut read = pin!(reader.message());
        let message = loop {
            if *stop.borrow() {
                return Served::Shutdown;
            }
            let tick = pin!(tokio::time::sleep(ping));
            let halt = pin!(stop.changed());
            match select(read.as_mut(), select(tick, halt)).await {
                Either::Left((result, _)) => break result,
                Either::Right((Either::Left(_), _)) => {
                    if last_read.elapsed() > ping.saturating_mul(2) {
                        return Served::Failed(SdkError::network("the channel socket stopped responding"));
                    }
                    if let Err(error) = writer.send(OP_PING, &[]).await {
                        return Served::Failed(error);
                    }
                }
                Either::Right((Either::Right(_), _)) => return Served::Shutdown,
            }
        };
        match message {
            Ok(bytes) => {
                last_read = Instant::now();
                if let Ok(event) = serde_json::from_slice::<ChannelEvent>(&bytes) {
                    if event.op == ChannelEventOp::Error && event.channel.is_empty() {
                        if let Ok(meta) = serde_json::from_slice::<Value>(&bytes) {
                            if let Some(ms) = meta.get("retryAfterMs").and_then(Value::as_u64) {
                                if ms > 0 {
                                    inner.lock().retry_after_ms = Some(ms.min(60_000));
                                }
                            }
                        }
                        if let Some(code) = event.code.as_deref() {
                            if is_fatal_close_code(code) {
                                return Served::Fatal(event.error().unwrap_or_else(|| SdkError::aborted("The connection was closed.")));
                            }
                        }
                    }
                    inner.dispatch(event);
                }
            }
            Err(error) => return Served::Failed(error),
        }
    }
}

async fn pause(delay: Duration, stop: &mut watch::Receiver<bool>) -> bool {
    if *stop.borrow() {
        return false;
    }
    match select(pin!(tokio::time::sleep(delay)), pin!(stop.changed())).await {
        Either::Left(_) => true,
        Either::Right(_) => false,
    }
}

async fn run(inner: Arc<Inner>, mut reader: WsReader, mut stop: watch::Receiver<bool>) {
    loop {
        let writer = inner.lock().writer.clone();
        let served = match &writer {
            Some(writer) => serve(&inner, &mut reader, writer, &mut stop).await,
            None => Served::Failed(SdkError::network("the channel socket lost its writer")),
        };
        inner.lock().writer = None;
        if let Some(writer) = writer {
            writer.close().await;
        }
        let error = match served {
            Served::Shutdown => {
                inner.finish(None);
                return;
            }
            Served::Fatal(error) => {
                inner.finish(Some(error));
                return;
            }
            Served::Failed(error) => error,
        };
        if !inner.options.reconnect {
            inner.finish(Some(error));
            return;
        }
        inner.status.send_replace(ChannelSocketStatus::Connecting);
        let mut attempt: u32 = 0;
        let (next_reader, next_writer) = loop {
            attempt = attempt.saturating_add(1);
            let hinted = inner.lock().retry_after_ms.take();
            let delay = hinted
                .map_or_else(|| jitter_delay(inner.options.reconnect_delay, attempt), Duration::from_millis);
            if !pause(delay, &mut stop).await {
                inner.finish(None);
                return;
            }
            match dial(&inner.transport, inner.path.clone()).await {
                Ok(pair) => break pair,
                Err(error) if error.is_retryable() => continue,
                Err(error) => {
                    inner.finish(Some(error));
                    return;
                }
            }
        };
        reader = next_reader;
        let frames = {
            let mut state = inner.lock();
            state.writer = Some(next_writer.clone());
            let mut frames = Vec::with_capacity(state.channels.len() * 2);
            for (name, entry) in &state.channels {
                frames.push(ChannelFrame { op: "subscribe", channel: name, event: None, data: None }.encode());
                if let Some(tracked) = &entry.tracked {
                    frames.push(ChannelFrame { op: "track", channel: name, event: None, data: Some(tracked) }.encode());
                }
            }
            frames
        };
        inner.status.send_replace(ChannelSocketStatus::Open);
        for frame in frames.into_iter().flatten() {
            let _ = next_writer.send(OP_TEXT, &frame).await;
        }
    }
}
