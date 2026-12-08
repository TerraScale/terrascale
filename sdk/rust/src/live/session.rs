use serde::de::DeserializeOwned;
use serde_json::{json, Value};
use std::collections::{HashMap, HashSet};
use std::fmt;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, MutexGuard, PoisonError, Weak};
use tokio::runtime::Handle;
use tokio::sync::watch;
use tokio::task::JoinHandle;

use super::optimistic::{
    rejected, Coverage, LiveMutation, LiveMutations, MutationState, NewMutation, Optimistic, PendingMutation, WriteRequest,
};
use super::store::StoreCore;
use super::view::{typed_sink, LiveQuery, QueryHandle, SnapshotReceiver};
use super::wire::LiveWatermark;
use super::{
    LiveAggregateOptions, LiveDocOptions, LiveQueryInput, LiveQueryKind, LiveQueryOptions, LiveSearchOptions,
    LiveSessionOptions, LiveStatus,
};
use crate::bookmark::{BOOKMARK_HEADER, LIVE_STREAM_HEADER};
use crate::database::Database;
use crate::error::{SdkError, SdkResult};
use crate::query::QueryBuilder;
use crate::transport::Call;

static NEXT_ID: AtomicU64 = AtomicU64::new(1);

pub(crate) fn next_id() -> u64 {
    NEXT_ID.fetch_add(1, Ordering::Relaxed)
}

pub(crate) struct Entry {
    pub store: StoreCore,
    pub input: Value,
    pub invalid: Option<SdkError>,
    pub resume: bool,
}

pub(crate) struct SessionInner {
    pub entries: HashMap<String, Entry>,
    pub counter: u64,
    pub closed: bool,
    pub scheduled: bool,
    pub debounce_task: Option<JoinHandle<()>>,
    pub loop_task: Option<JoinHandle<()>>,
    pub generation: u64,
    pub verify: bool,
    pub status: LiveStatus,
    pub error: Option<SdkError>,
    pub watermark: Option<Arc<LiveWatermark>>,
    pub owner: Option<u64>,
    pub layer: Optimistic,
    pub sid: Option<String>,
}

impl SessionInner {
    pub fn watches(&self, collection: &str) -> bool {
        self.entries.values().any(|entry| entry.store.collection == collection)
    }

    pub fn refresh_where<F: Fn(&StoreCore) -> bool>(&mut self, predicate: F) {
        let Self { entries, layer, .. } = self;
        for entry in entries.values_mut() {
            if predicate(&entry.store) {
                let overlay = layer.fold(&mut entry.store);
                entry.store.publish(overlay);
            }
        }
    }

    pub fn refresh_collection(&mut self, collection: &str) {
        self.refresh_where(|store| store.collection == collection);
    }

    pub fn coverage(&self) -> Coverage {
        let mut healthy = Vec::new();
        let mut waiting = false;
        for entry in self.entries.values().filter(|entry| entry.invalid.is_none()) {
            match entry.store.position().filter(|_| entry.store.is_healthy()) {
                Some(position) => healthy.push(position.clone()),
                None => waiting |= !matches!(entry.store.status(), LiveStatus::Error | LiveStatus::Closed),
            }
        }
        Coverage { healthy, waiting }
    }

    pub fn prune(&mut self) {
        let Self { entries, layer, .. } = self;
        layer.take_where(|m| {
            m.lingering()
                && entries
                    .values()
                    .filter(|entry| entry.invalid.is_none() && m.targets(&entry.store))
                    .all(|entry| m.cleared_by(entry.store.position().map(Arc::as_ref)))
        });
    }

    pub fn settle(&mut self) {
        let coverage = self.coverage();
        let settled = self.layer.observe(&coverage);
        if !settled.is_empty() {
            for entry in self.entries.values_mut() {
                if settled.contains(&entry.store.collection) {
                    entry.store.needs_publish = true;
                }
            }
        }
        self.prune();
    }
}

pub(crate) struct SessionShared {
    pub id: u64,
    pub inner: Mutex<SessionInner>,
    pub database: Database,
    pub options: LiveSessionOptions,
}

pub(crate) struct SessionGuard {
    shared: Weak<SessionShared>,
}

impl Drop for SessionGuard {
    fn drop(&mut self) {
        if let Some(shared) = self.shared.upgrade() {
            SessionShared::close(&shared);
        }
    }
}

impl SessionShared {
    pub fn lock(&self) -> MutexGuard<'_, SessionInner> {
        self.inner.lock().unwrap_or_else(PoisonError::into_inner)
    }

    pub fn schedule(shared: &Arc<Self>, inner: &mut SessionInner) {
        if inner.closed || inner.scheduled {
            return;
        }
        inner.scheduled = true;
        let delay = shared.options.debounce;
        let handle = match Handle::try_current() {
            Ok(handle) if !delay.is_zero() => handle,
            _ => {
                Self::connect(shared, inner);
                return;
            }
        };
        let weak = Arc::downgrade(shared);
        inner.debounce_task = Some(handle.spawn(async move {
            tokio::time::sleep(delay).await;
            let Some(shared) = weak.upgrade() else {
                return;
            };
            let mut inner = shared.lock();
            if inner.closed || !inner.scheduled {
                return;
            }
            inner.debounce_task = None;
            Self::connect(&shared, &mut inner);
        }));
    }

    pub fn connect(shared: &Arc<Self>, inner: &mut SessionInner) {
        inner.scheduled = false;
        if let Some(task) = inner.debounce_task.take() {
            task.abort();
        }
        if let Some(task) = inner.loop_task.take() {
            task.abort();
        }
        inner.generation = inner.generation.wrapping_add(1);
        if inner.closed || !inner.entries.values().any(|entry| entry.invalid.is_none()) {
            return;
        }
        match Handle::try_current() {
            Ok(handle) => {
                let task = super::session_loop::run(shared.clone(), inner.generation);
                inner.loop_task = Some(handle.spawn(task));
            }
            Err(_) => {
                let error = SdkError::invalid_request("Live sessions require a running Tokio runtime.");
                inner.broadcast(LiveStatus::Error, Some(error));
            }
        }
    }

    pub fn close(shared: &Arc<Self>) {
        let mut inner = shared.lock();
        if inner.closed {
            return;
        }
        inner.closed = true;
        inner.status = LiveStatus::Closed;
        inner.scheduled = false;
        inner.generation = inner.generation.wrapping_add(1);
        if let Some(task) = inner.debounce_task.take() {
            task.abort();
        }
        if let Some(task) = inner.loop_task.take() {
            task.abort();
        }
        for (_, mut entry) in std::mem::take(&mut inner.entries) {
            entry.store.mark_closed(None);
        }
        inner.layer.close(&SdkError::aborted("The live session was closed before the write was confirmed."));
    }

    pub fn release(shared: &Arc<Self>, name: &str, store_id: u64) {
        let mut inner = shared.lock();
        if inner.owner == Some(store_id) {
            drop(inner);
            Self::close(shared);
            return;
        }
        let owned = inner.entries.get(name).is_some_and(|entry| entry.store.id == store_id);
        if !owned {
            return;
        }
        if let Some(mut entry) = inner.entries.remove(name) {
            entry.store.mark_closed(None);
            Self::schedule(shared, &mut inner);
            let watched = inner.watches(&entry.store.collection);
            inner.layer.release(&entry.store.collection, watched);
            inner.settle();
            inner.refresh_collection(&entry.store.collection);
        }
    }

    pub fn attach<U: DeserializeOwned + Send + Sync + 'static>(shared: &Arc<Self>, name: &str, store_id: u64) -> Option<SnapshotReceiver<U>> {
        let mut inner = shared.lock();
        let entry = inner.entries.get_mut(name).filter(|entry| entry.store.id == store_id)?;
        let (sink, rx) = typed_sink::<U>(entry.store.status());
        entry.store.attach(sink);
        Some(rx)
    }

    fn on_written(&self, seq: u64, result: SdkResult<Value>, bookmark: Option<String>) {
        let mut inner = self.lock();
        let coverage = inner.coverage();
        let SessionInner { layer, entries, .. } = &mut *inner;
        let watches = |collection: &str| entries.values().any(|entry| entry.store.collection == collection);
        if let Some(collection) = layer.written(seq, result, bookmark, &coverage, watches) {
            inner.prune();
            inner.refresh_collection(&collection);
        }
    }

    fn stream_header(&self) -> Option<reqwest::header::HeaderValue> {
        self.lock().sid.as_deref().and_then(|sid| reqwest::header::HeaderValue::from_str(sid).ok())
    }
}

#[derive(Clone)]
pub struct LiveSession {
    shared: Arc<SessionShared>,
    guard: Arc<SessionGuard>,
}

impl fmt::Debug for LiveSession {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let inner = self.shared.lock();
        f.debug_struct("LiveSession")
            .field("id", &self.shared.id)
            .field("database", &self.shared.database.name())
            .field("status", &inner.status)
            .field("queries", &inner.entries.len())
            .finish()
    }
}

fn invalid(message: &str) -> SdkError {
    SdkError::validation_error(message)
}

impl LiveSession {
    pub(crate) fn new(database: Database, options: LiveSessionOptions) -> Self {
        let inner = SessionInner {
            entries: HashMap::new(),
            counter: 0,
            closed: false,
            scheduled: false,
            debounce_task: None,
            loop_task: None,
            generation: 0,
            verify: options.verify_digests,
            status: LiveStatus::Connecting,
            error: None,
            watermark: None,
            owner: None,
            layer: Optimistic::default(),
            sid: None,
        };
        let shared = Arc::new(SessionShared { id: next_id(), inner: Mutex::new(inner), database, options });
        let guard = Arc::new(SessionGuard { shared: Arc::downgrade(&shared) });
        Self { shared, guard }
    }

    pub fn id(&self) -> u64 {
        self.shared.id
    }

    pub fn database(&self) -> &Database {
        &self.shared.database
    }

    pub fn status(&self) -> LiveStatus {
        self.shared.lock().status
    }

    pub fn error(&self) -> Option<SdkError> {
        self.shared.lock().error.clone()
    }

    pub fn watermark(&self) -> Option<Arc<LiveWatermark>> {
        self.shared.lock().watermark.clone()
    }

    pub fn is_closed(&self) -> bool {
        self.shared.lock().closed
    }

    pub fn size(&self) -> usize {
        self.shared.lock().entries.len()
    }

    pub fn mutate(&self) -> LiveMutations {
        LiveMutations { session: self.clone() }
    }

    pub fn query<T: DeserializeOwned + Send + Sync + 'static>(&self, collection: &str, options: LiveQueryOptions) -> LiveQuery<T> {
        let input = LiveQueryInput::query(collection, &options);
        self.add(options.name, LiveQueryKind::Query, collection, Ok(input))
    }

    pub fn query_from<T: DeserializeOwned + Send + Sync + 'static, B>(
        &self,
        collection: &str,
        builder: &QueryBuilder<B>,
        name: Option<String>,
    ) -> LiveQuery<T> {
        let request = builder.request();
        if request.offset.is_some_and(|offset| offset > 0) || request.cursor.is_some() {
            let error = invalid("Live queries do not support offset or cursor paging; use limit instead.");
            return self.add(name, LiveQueryKind::Query, collection, Err(error));
        }
        let options = LiveQueryOptions {
            name: None,
            filter: request.filter.clone(),
            sort: request.sort.clone(),
            include: request.include.clone(),
            select: request.select.clone().unwrap_or_default(),
            limit: request.limit,
            total: request.include_total == Some(true),
        };
        self.add(name, LiveQueryKind::Query, collection, Ok(LiveQueryInput::query(collection, &options)))
    }

    pub fn doc<T: DeserializeOwned + Send + Sync + 'static>(&self, collection: &str, id: &str, options: LiveDocOptions) -> LiveQuery<T> {
        let input = if id.is_empty() {
            Err(invalid("A live document id must not be empty."))
        } else {
            Ok(LiveQueryInput::doc(collection, id, &options))
        };
        self.add(options.name, LiveQueryKind::Doc, collection, input)
    }

    pub fn aggregate(&self, collection: &str, options: LiveAggregateOptions) -> LiveQuery<Value> {
        let input = LiveQueryInput::aggregate(collection, &options);
        self.add(options.name, LiveQueryKind::Aggregate, collection, Ok(input))
    }

    pub fn search<T: DeserializeOwned + Send + Sync + 'static>(&self, collection: &str, query: &str, options: LiveSearchOptions) -> LiveQuery<T> {
        let input = LiveQueryInput::search(collection, query, &options);
        self.add(options.name.clone(), LiveQueryKind::Search, collection, Ok(input))
    }

    pub fn own<T>(&self, mut query: LiveQuery<T>) -> LiveQuery<T> {
        let mut inner = self.shared.lock();
        let matches = Arc::ptr_eq(&query.session, &self.shared)
            && inner.entries.get(query.name()).is_some_and(|entry| entry.store.id == query.store_id);
        if matches {
            inner.owner = Some(query.store_id);
            query.guard = Some(self.guard.clone());
        }
        query
    }

    pub fn reconnect(&self) {
        let mut inner = self.shared.lock();
        if !inner.closed {
            SessionShared::connect(&self.shared, &mut inner);
        }
    }

    pub fn resync(&self) {
        let mut inner = self.shared.lock();
        if !inner.closed && !inner.entries.is_empty() {
            SessionShared::connect(&self.shared, &mut inner);
        }
    }

    pub fn close(&self) {
        SessionShared::close(&self.shared);
    }

    fn add<T: DeserializeOwned + Send + Sync + 'static>(
        &self,
        requested: Option<String>,
        kind: LiveQueryKind,
        collection: &str,
        input: Result<LiveQueryInput, SdkError>,
    ) -> LiveQuery<T> {
        let mut inner = self.shared.lock();
        let name = match requested.filter(|name| !name.is_empty()) {
            Some(name) => name,
            None => {
                inner.counter += 1;
                format!("q{}", inner.counter)
            }
        };
        if let Some(mut previous) = inner.entries.remove(&name) {
            previous.store.mark_closed(None);
            let watched = inner.watches(&previous.store.collection);
            inner.layer.release(&previous.store.collection, watched);
        }
        let limit = self.shared.options.max_queries.max(1);
        let active = inner.entries.values().filter(|entry| entry.invalid.is_none()).count();
        let input = match input {
            Ok(_) if active >= limit => Err(invalid(&format!(
                "A live session holds at most {limit} queries; close or drop a query, or use LiveQueryCache to spread queries over sessions."
            ))),
            other => other,
        };
        let mut store = StoreCore::new(next_id(), collection.to_owned(), kind);
        let (sink, rx) = typed_sink::<T>(LiveStatus::Connecting);
        store.attach(sink);
        let shared_name: Arc<str> = Arc::from(name.as_str());
        let query = LiveQuery {
            handle: QueryHandle::new(self.shared.clone(), shared_name.clone(), store.id),
            session: self.shared.clone(),
            guard: None,
            name: shared_name,
            collection: Arc::from(collection),
            kind,
            store_id: store.id,
            rx,
        };
        if inner.closed {
            store.mark_closed(None);
            return query;
        }
        match input {
            Err(error) => {
                store.set_status(LiveStatus::Error, Some(error.clone()));
                let overlay = inner.layer.fold(&mut store);
                store.publish(overlay);
                let entry = Entry { store, input: json!({ "collection": collection }), invalid: Some(error), resume: false };
                inner.entries.insert(name, entry);
            }
            Ok(input) => {
                let entry = Entry { store, input: input.to_value(), invalid: None, resume: false };
                inner.entries.insert(name, entry);
                SessionShared::schedule(&self.shared, &mut inner);
            }
        }
        query
    }

    pub(crate) fn collection_path(&self, collection: &str, id: Option<&str>) -> SdkResult<String> {
        match id {
            Some(id) => self.shared.database.path(&["collections", collection, "documents", id]),
            None => self.shared.database.path(&["collections", collection, "documents"]),
        }
    }

    pub(crate) fn start_mutation(&self, mutation: NewMutation, request: WriteRequest) -> LiveMutation<Value> {
        let Ok(handle) = Handle::try_current() else {
            let error = SdkError::invalid_request("Live mutations require a running Tokio runtime.");
            return rejected(mutation.kind, &mutation.collection, &mutation.id, error);
        };
        let mut inner = self.shared.lock();
        if inner.closed || inner.layer.closed {
            return rejected(mutation.kind, &mutation.collection, &mutation.id, SdkError::aborted("The live session is closed."));
        }
        let seq = inner.layer.next_seq;
        inner.layer.next_seq += 1;
        let into: HashSet<u64> = mutation.into.iter().filter(|t| t.session == self.shared.id).map(|t| t.store).collect();
        let (tx, rx) = watch::channel(MutationState::pending());
        let weak = Arc::downgrade(&self.shared);
        let settle = self.shared.options.settle_timeout;
        let timer = handle.spawn(async move {
            tokio::time::sleep(settle).await;
            if let Some(shared) = weak.upgrade() {
                let mut inner = shared.lock();
                if let Some(collection) = inner.layer.mark_stale(seq) {
                    inner.refresh_collection(&collection);
                }
            }
        });
        let result = LiveMutation::new(mutation.id.clone(), mutation.kind, mutation.collection.clone(), rx);
        let collection = mutation.collection.clone();
        inner.layer.pending.push(PendingMutation {
            seq,
            id: mutation.id,
            kind: mutation.kind,
            collection: mutation.collection,
            patch: mutation.patch,
            unset: mutation.unset,
            row: mutation.row,
            into,
            at: mutation.at,
            status: super::LiveMutationStatus::Pending,
            parsed: None,
            result: None,
            tx,
            timer: Some(timer),
            finished: false,
        });
        inner.refresh_collection(&collection);
        drop(inner);
        let shared = self.shared.clone();
        handle.spawn(async move {
            let WriteRequest { method, path, body, request } = request;
            let idempotent = method == reqwest::Method::DELETE;
            let mut call = Call::new(method, path, request.as_ref()).idempotent(idempotent);
            if let Some(body) = body {
                call = call.json_bytes(body);
            }
            if let Some(sid) = shared.stream_header() {
                call.headers.push((reqwest::header::HeaderName::from_static(LIVE_STREAM_HEADER), sid));
            }
            let outcome = shared.database.transport().json_with_headers::<Value>(call).await;
            let (result, bookmark) = match outcome {
                Ok(response) => {
                    let bookmark = response.headers.get(BOOKMARK_HEADER).and_then(|v| v.to_str().ok()).map(str::to_owned);
                    (Ok(response.data), bookmark)
                }
                Err(error) => (Err(error), None),
            };
            shared.on_written(seq, result, bookmark);
        });
        result
    }
}
