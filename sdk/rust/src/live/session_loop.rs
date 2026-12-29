use futures_util::{FutureExt, StreamExt};
use serde_json::{json, Map, Value};
use std::collections::{HashMap, HashSet};
use std::sync::Arc;
use std::time::Duration;

use super::session::{SessionInner, SessionShared};
use super::store::DeltaOutcome;
use super::wire::{cuts_of, parse_agg_fast, parse_raw_frame, parse_watermark, parse_wire_error, FastAggFrame, LiveWatermark, LiveWireError, OneOrMany, RawWireFrame, WireDelta};
use super::{LiveQueryKind, LiveStatus};
use crate::error::{ErrorKind, SdkError, DIGEST_MISMATCH, EVENT_TOO_LARGE};
use crate::handler::Reply;
use crate::realtime::{check_event_limit, reconnect_wait, stream_fatal, termination_ref, termination_error};
use crate::sse::{EventRef, SseParser};
use crate::transport::{Call, RequestOptions, TimeoutSetting, EVENT_STREAM_MEDIA_TYPE};

const SHUTDOWN_RETRY: Duration = Duration::from_secs(5);
const WHAT: &str = "live stream";

pub(crate) enum Outcome {
    Ended { error: SdkError, delivered: bool, retry: Option<Duration>, shutdown: bool },
    Resync { delivered: bool },
    Terminal { status: LiveStatus, error: SdkError },
    Stale,
}

pub(crate) struct Sent {
    pub body: Vec<u8>,
    pub resumed: HashSet<String>,
}

fn wire_status(code: &str, retryable: bool) -> Option<u16> {
    match code {
        "invalid_spec" | "invalid_query" | "validation_error" | "invalid_request" => Some(400),
        "unauthorized" | "token_revoked" => Some(401),
        "forbidden" => Some(403),
        "collection_not_found" | "not_found" => Some(404),
        "limit_exceeded" | "payload_too_large" => Some(413),
        "rate_limited" => Some(429),
        "storage_failure" | "service_unavailable" => Some(503),
        _ if retryable => Some(503),
        _ => None,
    }
}

pub(crate) fn wire_error(error: &LiveWireError) -> SdkError {
    SdkError::new(ErrorKind::Http, error.code.clone(), error.message.clone(), wire_status(&error.code, error.retryable))
        .with_retryable(error.retryable)
}


impl SessionInner {
    pub(crate) fn request(&self, max_event_bytes: usize) -> Option<Sent> {
        let mut queries = Map::new();
        let mut resume = Map::new();
        let mut resumed = HashSet::new();
        for (name, entry) in &self.entries {
            if entry.invalid.is_some() {
                continue;
            }
            queries.insert(name.clone(), entry.input.clone());
            if !entry.resume {
                continue;
            }
            if let Some((digest, rows)) = entry.store.resume_entry() {
                resume.insert(name.clone(), json!({ "d": digest, "rows": rows }));
                resumed.insert(name.clone());
            }
        }
        if queries.is_empty() {
            return None;
        }
        let mut body = Map::new();
        body.insert(String::from("queries"), Value::Object(queries));
        if !resume.is_empty() {
            body.insert(String::from("resume"), Value::Object(resume));
        }
        body.insert(String::from("maxEventBytes"), Value::from(max_event_bytes));
        serde_json::to_vec(&body).ok().map(|body| Sent { body, resumed })
    }

    pub(crate) fn opened(&mut self, resumed: &HashSet<String>, failing: Option<&SdkError>) {
        self.error = failing.cloned();
        self.sid = None;
        for (name, entry) in &mut self.entries {
            if entry.invalid.is_some() {
                continue;
            }
            if resumed.contains(name) {
                entry.store.set_status(LiveStatus::Live, None);
            } else if !entry.store.has_snapshot() {
                let status = if entry.store.status() == LiveStatus::Connecting { LiveStatus::Connecting } else { LiveStatus::Reconnecting };
                entry.store.set_status(status, failing.cloned());
            }
        }
        let valid: HashSet<u64> = self.entries.values().filter(|e| e.invalid.is_none()).map(|e| e.store.id).collect();
        self.refresh_where(|store| valid.contains(&store.id));
        if !resumed.is_empty() {
            self.status = LiveStatus::Live;
        }
    }

    pub(crate) fn broadcast(&mut self, status: LiveStatus, error: Option<SdkError>) {
        if self.closed {
            return;
        }
        self.status = status;
        self.error.clone_from(&error);
        if status != LiveStatus::Live {
            self.sid = None;
        }
        for entry in self.entries.values_mut() {
            if entry.invalid.is_none() {
                entry.store.set_status(status, error.clone());
            }
        }
        let valid: HashSet<u64> = self.entries.values().filter(|e| e.invalid.is_none()).map(|e| e.store.id).collect();
        self.refresh_where(|store| valid.contains(&store.id));
    }

    pub(crate) fn materialize_watermark(&mut self) {
        if !self.watermark_dirty {
            return;
        }
        self.watermark_dirty = false;
        if let Some(parsed) = parse_watermark(&self.pending_w_raw) {
            let wm = Arc::new(parsed);
            self.watermark = Some(wm.clone());
            for entry in self.entries.values_mut() {
                if entry.store.at_dirty {
                    entry.store.set_at_and_position(&wm);
                }
            }
        }
    }

    pub(crate) fn event(&mut self, sse: EventRef<'_>, delivered: bool, retry: Option<Duration>) -> Option<Outcome> {
        match sse.event {
            "live" => {
                let resync = if let Some(fast) = parse_agg_fast(sse.data) {
                    self.apply_agg_fast(fast)
                } else if let Some(frame) = parse_raw_frame(sse.data) {
                    self.apply_raw(frame)
                } else {
                    self.entries.keys().cloned().collect()
                };
                if resync.is_empty() {
                    return None;
                }
                for name in resync {
                    if let Some(entry) = self.entries.get_mut(&name) {
                        entry.resume = false;
                        entry.store.invalidate();
                    }
                }
                Some(Outcome::Resync { delivered: true })
            }
            "error" => {
                let wire = parse_wire_error(sse.data);
                let error = wire_error(&wire);
                if let Some(name) = &wire.q {
                    if let Some(entry) = self.entries.get_mut(name) {
                        entry.store.set_status(LiveStatus::Error, Some(error));
                        let id = entry.store.id;
                        self.refresh_where(|store| store.id == id);
                        self.settle();
                    }
                    return None;
                }
                if wire.retryable {
                    Some(Outcome::Ended { error, delivered, retry, shutdown: false })
                } else {
                    Some(Outcome::Terminal { status: LiveStatus::Error, error })
                }
            }
            "revoked" | "closed" | "shutdown" => {
                let term = termination_ref(sse.event, sse.data)?;
                let error = termination_error(&term, WHAT);
                Some(match term.event.as_str() {
                    "revoked" => Outcome::Terminal { status: LiveStatus::Error, error },
                    "closed" => Outcome::Terminal { status: LiveStatus::Closed, error },
                    _ => Outcome::Ended { error, delivered, retry: Some(retry.unwrap_or(SHUTDOWN_RETRY)), shutdown: true },
                })
            }
            _ => None,
        }
    }

    fn apply_agg_fast(&mut self, fast: FastAggFrame<'_>) -> Vec<String> {
        let Some(entry) = self.entries.get_mut(fast.query) else {
            return Vec::new();
        };
        if entry.invalid.is_some() {
            return Vec::new();
        }
        let immediate = !self.writes.pending.is_empty();
        let watermark = if immediate {
            let Some(wm) = parse_watermark(fast.w_raw).map(Arc::new) else {
                return vec![fast.query.to_owned()];
            };
            self.watermark = Some(wm.clone());
            self.watermark_dirty = false;
            Some(wm)
        } else {
            self.pending_w_raw.clear();
            self.pending_w_raw.push_str(fast.w_raw);
            self.watermark_dirty = true;
            None
        };
        self.status = LiveStatus::Live;
        self.error = None;
        if entry.store.apply_agg_fast(fast.reset, fast.agg_raw, watermark.as_ref()) == DeltaOutcome::Resync {
            return vec![fast.query.to_owned()];
        }
        entry.resume = true;
        entry.store.set_status(LiveStatus::Live, None);
        entry.store.needs_publish = true;
        if let Some(wm) = watermark.as_ref() {
            entry.store.set_position(wm);
        }
        let applied_id = entry.store.id;
        if self.entries.len() > 1 {
            for entry in self.entries.values_mut() {
                if entry.invalid.is_some() || entry.store.id == applied_id || !entry.store.is_healthy() {
                    continue;
                }
                match watermark.as_ref() {
                    Some(wm) => {
                        entry.store.set_position(wm);
                    }
                    None => entry.store.at_dirty = true,
                }
            }
        }
        self.settle();
        Vec::new()
    }

    pub(crate) fn apply_raw(&mut self, frame: RawWireFrame<'_>) -> Vec<String> {
        let RawWireFrame { w_raw, c, sid, q } = frame;
        let has_cuts = c.is_some_and(|raw| raw.get().starts_with('{'));
        let immediate = has_cuts || !self.writes.pending.is_empty();
        let (watermark, cuts) = if immediate {
            let Some(wm) = parse_watermark(w_raw) else {
                return self.entries.keys().cloned().collect();
            };
            let cuts: Option<HashMap<String, Arc<LiveWatermark>>> = if has_cuts {
                let map = cuts_of(&wm, c);
                if map.is_empty() { None } else { Some(map.into_iter().map(|(alias, cut)| (alias, Arc::new(cut))).collect()) }
            } else {
                None
            };
            let wm = Arc::new(wm);
            self.watermark = Some(wm.clone());
            self.watermark_dirty = false;
            (Some(wm), cuts)
        } else {
            self.pending_w_raw.clear();
            self.pending_w_raw.push_str(w_raw);
            self.watermark_dirty = true;
            (None, None)
        };
        if sid.is_some() {
            self.sid = sid;
        }
        self.status = LiveStatus::Live;
        self.error = None;
        let mut resync = Vec::new();
        let single = self.entries.len() <= 1;
        let mut applied_count = 0usize;
        let mut applied_inline = [0u64; 16];
        let mut applied_overflow: Option<HashSet<u64>> = None;
        let mut disable_verify = false;
        let mut apply_one = |name: crate::text::Text<'_>, delta: Option<WireDelta<'_>>| {
            let Some(entry) = self.entries.get_mut(name.as_str()) else {
                return;
            };
            if entry.invalid.is_some() {
                return;
            }
            let position = match (&cuts, &watermark) {
                (Some(map), Some(wm)) => Some(map.get(name.as_str()).unwrap_or(wm)),
                (None, Some(wm)) => Some(wm),
                _ => None,
            };
            let expected = delta.as_ref().and_then(WireDelta::digest);
            let reset = delta.as_ref().is_some_and(WireDelta::is_reset);
            if entry.store.apply_delta_opt(delta, position) == DeltaOutcome::Resync {
                resync.push(name.0.into_owned());
                return;
            }
            let unchecked = !self.verify || entry.store.kind == LiveQueryKind::Aggregate;
            let mismatch = !unchecked && expected.is_some_and(|expected| entry.store.compute_digest() != expected);
            if mismatch && !reset {
                entry.store.reject_delta();
                entry.store.needs_publish = false;
                let error = SdkError::new(ErrorKind::Parse, DIGEST_MISMATCH, "Live query digest mismatch. Resyncing.", None);
                entry.store.set_status(LiveStatus::Reconnecting, Some(error));
                resync.push(name.0.into_owned());
                return;
            }
            disable_verify |= mismatch;
            entry.resume = true;
            entry.store.set_status(LiveStatus::Live, None);
            entry.store.needs_publish = true;
            if let Some(position) = position {
                entry.store.set_position(position);
            }
            if single {
                applied_count = 1;
            } else if let Some(slot) = applied_inline.get_mut(applied_count) {
                *slot = entry.store.id;
                applied_count += 1;
            } else {
                applied_overflow.get_or_insert_default().insert(entry.store.id);
            }
        };
        if let Some(deltas) = q {
            match deltas {
                OneOrMany::One((name, delta)) => apply_one(name, delta),
                OneOrMany::Many(items) => {
                    for (name, delta) in items {
                        apply_one(name, delta);
                    }
                }
            }
        }
        if disable_verify {
            self.verify = false;
        }
        if !(single && applied_count > 0) {
            let applied_slice = applied_inline.get(..applied_count).unwrap_or_default();
            for (name, entry) in self.entries.iter_mut() {
                let id = entry.store.id;
                let seen = applied_slice.contains(&id)
                    || applied_overflow.as_ref().is_some_and(|set| set.contains(&id));
                if entry.invalid.is_some() || seen || !entry.store.is_healthy() {
                    continue;
                }
                match (&cuts, &watermark) {
                    (Some(map), Some(wm)) => {
                        entry.store.set_position(map.get(name).unwrap_or(wm));
                    }
                    (None, Some(wm)) => {
                        entry.store.set_position(wm);
                    }
                    _ => entry.store.at_dirty = true,
                }
            }
        }
        self.settle();
        resync
    }

    pub(crate) fn flush(&mut self) {
        self.materialize_watermark();
        for entry in self.entries.values_mut() {
            if entry.store.needs_publish {
                entry.store.publish();
            }
        }
    }
}

fn announce(shared: &SessionShared, generation: u64, status: LiveStatus, error: Option<SdkError>) -> bool {
    let mut inner = shared.lock();
    if inner.closed || inner.generation != generation {
        return false;
    }
    inner.broadcast(status, error);
    true
}

fn reconnect_delay(error: Option<&SdkError>, attempts: u32, shared: &SessionShared) -> Duration {
    let options = &shared.options;
    reconnect_wait(error, attempts, options.reconnect_delay, options.max_reconnect_delay)
}

pub(crate) async fn run(shared: Arc<SessionShared>, generation: u64) {
    let max_attempts = shared.options.max_reconnect_attempts;
    let exhausted = |attempts: u32| max_attempts.is_some_and(|max| attempts >= max);
    let mut attempts: u32 = 0;
    let mut resyncs: u32 = 0;
    let mut reauthed = false;
    let mut oversized: Option<SdkError> = None;
    if let Err(error) = check_event_limit(shared.options.max_event_bytes) {
        announce(&shared, generation, LiveStatus::Error, Some(error));
        return;
    }
    loop {
        let sent = {
            let inner = shared.lock();
            if inner.closed || inner.generation != generation {
                return;
            }
            match inner.request(shared.options.max_event_bytes) {
                Some(sent) => sent,
                None => return,
            }
        };
        let path = match shared.database.path(&["live"]) {
            Ok(path) => path,
            Err(error) => {
                announce(&shared, generation, LiveStatus::Error, Some(error));
                return;
            }
        };
        let request = RequestOptions { timeout: TimeoutSetting::Default, headers: shared.options.headers.clone(), max_attempts: Some(1) };
        let call = Call::post(path, Some(&request)).idempotent(true).json_bytes(sent.body).accept(EVENT_STREAM_MEDIA_TYPE);
        let transport = shared.database.transport();
        let response = match transport.stream(call).await {
            Ok(response) => response,
            Err(error) => {
                if stream_fatal(&error) || exhausted(attempts) {
                    announce(&shared, generation, LiveStatus::Error, Some(error));
                    return;
                }
                let delay = reconnect_delay(Some(&error), attempts, &shared);
                attempts = attempts.saturating_add(1);
                if !announce(&shared, generation, LiveStatus::Reconnecting, Some(error)) {
                    return;
                }
                tokio::time::sleep(delay).await;
                continue;
            }
        };
        {
            let mut inner = shared.lock();
            if inner.closed || inner.generation != generation {
                return;
            }
            inner.opened(&sent.resumed, oversized.as_ref());
        }
        let credential = transport.credential();
        let mut framed = false;
        let outcome = consume(&shared, generation, response, &mut framed).await;
        reauthed &= !framed;
        if framed {
            oversized = None;
        }
        match outcome {
            Outcome::Stale => return,
            Outcome::Terminal { status, error } => {
                let renewed = error.status == Some(401) && !reauthed && transport.renew_token(credential.as_deref()).await;
                if !renewed {
                    announce(&shared, generation, status, Some(error));
                    return;
                }
                reauthed = true;
                if !announce(&shared, generation, LiveStatus::Reconnecting, Some(error)) {
                    return;
                }
            }
            Outcome::Resync { delivered } => {
                if delivered && oversized.is_none() {
                    attempts = 0;
                }
                resyncs = resyncs.saturating_add(1);
                if resyncs > 2 {
                    tokio::time::sleep(reconnect_delay(None, (resyncs - 3).min(16), &shared)).await;
                }
            }
            Outcome::Ended { error, delivered, retry, shutdown } => {
                if delivered && oversized.is_none() {
                    attempts = 0;
                }
                if error.code == EVENT_TOO_LARGE {
                    oversized = Some(error.clone());
                }
                resyncs = 0;
                if exhausted(attempts) {
                    announce(&shared, generation, LiveStatus::Error, Some(error));
                    return;
                }
                if !announce(&shared, generation, LiveStatus::Reconnecting, Some(error)) {
                    return;
                }
                let delay = if shutdown {
                    retry.unwrap_or(shared.options.reconnect_delay)
                } else {
                    let delay = reconnect_delay(None, attempts, &shared);
                    attempts = attempts.saturating_add(1);
                    delay
                };
                tokio::time::sleep(delay).await;
            }
        }
    }
}

const BURST_BYTES: usize = 256 * 1024;

fn publish(shared: &SessionShared, generation: u64) {
    let mut inner = shared.lock();
    if !inner.closed && inner.generation == generation {
        inner.flush();
    }
}

struct ChunkCtx<'a, 'b> {
    shared: &'a SessionShared,
    generation: u64,
    delivered: bool,
    framed: &'b mut bool,
    retry: &'b mut Option<Duration>,
    guard: Option<std::sync::MutexGuard<'a, SessionInner>>,
    early: Option<Outcome>,
}

impl ChunkCtx<'_, '_> {
    fn on_event(&mut self, sse: EventRef<'_>) {
        if self.early.is_some() {
            return;
        }
        *self.framed |= sse.event == "live";
        if let Some(ms) = sse.retry {
            *self.retry = Some(Duration::from_millis(ms));
        }
        let shared = self.shared;
        let inner = self.guard.get_or_insert_with(|| shared.lock());
        if inner.closed || inner.generation != self.generation {
            self.early = Some(Outcome::Stale);
            return;
        }
        if let Some(outcome) = inner.event(sse, self.delivered, *self.retry) {
            inner.flush();
            self.early = Some(outcome);
        }
    }
}

async fn consume(shared: &SessionShared, generation: u64, response: Reply, framed: &mut bool) -> Outcome {
    let mut body = response.into_body();
    let mut parser = SseParser::with_limit(shared.options.max_event_bytes);
    let mut delivered = false;
    let mut retry: Option<Duration> = None;
    let idle = shared.options.idle_timeout.filter(|limit| !limit.is_zero());
    loop {
        let first = match idle {
            Some(limit) => match tokio::time::timeout(limit, body.next()).await {
                Ok(next) => next,
                Err(_) => {
                    let millis = u64::try_from(limit.as_millis()).unwrap_or(u64::MAX);
                    return Outcome::Ended { error: SdkError::idle_timeout(millis, WHAT).classify(true), delivered, retry, shutdown: false };
                }
            },
            None => body.next().await,
        };
        let mut step = Some(first);
        let mut drained = 0usize;
        let mut oversized = false;
        while let Some(next) = step.take() {
            let (done, early) = match next {
                None => {
                    let mut ctx = ChunkCtx {
                        shared,
                        generation,
                        delivered,
                        framed,
                        retry: &mut retry,
                        guard: None,
                        early: None,
                    };
                    parser.flush_each(|sse| ctx.on_event(sse));
                    (true, ctx.early)
                }
                Some(Err(error)) => {
                    publish(shared, generation);
                    return Outcome::Ended { error: error.classify(true), delivered, retry, shutdown: false };
                }
                Some(Ok(chunk)) => {
                    drained = drained.saturating_add(chunk.len());
                    delivered |= !chunk.is_empty();
                    let mut ctx = ChunkCtx {
                        shared,
                        generation,
                        delivered,
                        framed,
                        retry: &mut retry,
                        guard: None,
                        early: None,
                    };
                    parser.push_each(&chunk, |sse| ctx.on_event(sse));
                    oversized = parser.overflowed();
                    (false, ctx.early)
                }
            };
            if let Some(outcome) = early {
                return outcome;
            }
            if oversized {
                publish(shared, generation);
                return Outcome::Ended { error: SdkError::event_too_large(parser.limit()), delivered: false, retry, shutdown: false };
            }
            if done {
                publish(shared, generation);
                return Outcome::Ended { error: SdkError::stream_ended(WHAT).classify(true), delivered, retry, shutdown: false };
            }
            if drained < BURST_BYTES {
                step = body.next().now_or_never();
            }
        }
        publish(shared, generation);
    }
}
