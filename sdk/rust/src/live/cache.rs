use serde::de::DeserializeOwned;
use serde::Serialize;
use serde_json::Value;
use std::any::{Any, TypeId};
use std::collections::{HashMap, HashSet};
use std::fmt;
use std::panic::AssertUnwindSafe;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError, Weak};
use std::time::Duration;
use tokio::runtime::Handle;
use tokio::task::JoinHandle;

use super::optimistic::{LiveInsertOptions, LiveMutation, LiveUpdateOptions};
use super::session::{next_id, LiveSession};
use super::view::LiveQuery;
use super::{LiveAggregateOptions, LiveDocOptions, LiveQueryOptions, LiveSearchOptions, LiveSessionOptions, LiveStatus};
use crate::database::Database;
use crate::models::{DeletedResponse, StoredDocument};
use crate::transport::RequestOptions;

pub const DEFAULT_LIVE_CACHE_GRACE: Duration = Duration::from_millis(300);
pub const DEFAULT_MAX_QUERIES_PER_SESSION: usize = 16;

#[derive(Debug, Clone)]
pub struct LiveCacheOptions {
    pub session: LiveSessionOptions,
    pub grace: Duration,
    pub max_queries_per_session: usize,
}

impl Default for LiveCacheOptions {
    fn default() -> Self {
        Self {
            session: LiveSessionOptions::default(),
            grace: DEFAULT_LIVE_CACHE_GRACE,
            max_queries_per_session: DEFAULT_MAX_QUERIES_PER_SESSION,
        }
    }
}

pub fn canonical_key<P: Serialize + ?Sized>(kind: &str, collection: &str, payload: Option<&P>) -> String {
    let quote = |text: &str| serde_json::to_string(text).unwrap_or_default();
    let head = format!("{}:{}", quote(kind), quote(collection));
    match payload.map(serde_json::to_value) {
        Some(Ok(value)) => format!("{head}:{}", serde_json::to_string(&value).unwrap_or_default()),
        _ => head,
    }
}

type Listener = Arc<dyn Fn() + Send + Sync>;

struct Pool {
    session: LiveSession,
    inflight: usize,
}

struct Entry {
    id: u64,
    collection: String,
    query: LiveQuery<Value>,
    views: HashMap<TypeId, Box<dyn Any + Send + Sync>>,
    pool: u64,
    refs: usize,
    timer: Option<JoinHandle<()>>,
}

#[derive(Default)]
struct CacheInner {
    entries: HashMap<String, Entry>,
    pools: Vec<Pool>,
    listeners: HashMap<String, Vec<(u64, Listener)>>,
    closed: bool,
}

struct CacheShared {
    inner: Mutex<CacheInner>,
    database: Database,
    options: LiveCacheOptions,
}

impl CacheShared {
    fn lock(&self) -> MutexGuard<'_, CacheInner> {
        self.inner.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn capacity(&self) -> usize {
        self.options.max_queries_per_session.min(self.options.session.max_queries).max(1)
    }

    fn pool(&self, inner: &mut CacheInner) -> u64 {
        inner.pools.retain(|pool| !pool.session.is_closed());
        let capacity = self.capacity();
        let mut best: Option<(u64, usize)> = None;
        for pool in &inner.pools {
            let size = pool.session.size();
            if size < capacity && best.is_none_or(|(_, current)| size > current) {
                best = Some((pool.session.id(), size));
            }
        }
        if let Some((id, _)) = best {
            return id;
        }
        let session = self.database.live(self.options.session.clone());
        let id = session.id();
        inner.pools.push(Pool { session, inflight: 0 });
        id
    }

    fn collect(inner: &mut CacheInner, pool_id: u64) {
        let Some(index) = inner.pools.iter().position(|pool| pool.session.id() == pool_id) else {
            return;
        };
        let remove = inner.pools.get(index).is_some_and(|pool| {
            pool.session.is_closed() || (pool.session.size() == 0 && pool.inflight == 0)
        });
        if remove {
            let pool = inner.pools.remove(index);
            pool.session.close();
        }
    }

    fn dispose(inner: &mut CacheInner, key: &str) {
        let Some(mut entry) = inner.entries.remove(key) else {
            return;
        };
        if let Some(timer) = entry.timer.take() {
            timer.abort();
        }
        entry.refs = 0;
        entry.query.close();
        Self::collect(inner, entry.pool);
    }

    fn arm(self: &Arc<Self>, inner: &mut CacheInner, key: &str) {
        let grace = self.options.grace;
        let Some(entry) = inner.entries.get_mut(key) else {
            return;
        };
        if let Some(timer) = entry.timer.take() {
            timer.abort();
        }
        let Ok(handle) = Handle::try_current() else {
            return;
        };
        let weak = Arc::downgrade(self);
        let entry_id = entry.id;
        let key = key.to_owned();
        entry.timer = Some(handle.spawn(async move {
            tokio::time::sleep(grace).await;
            let Some(shared) = weak.upgrade() else {
                return;
            };
            let mut inner = shared.lock();
            let idle = inner.entries.get(&key).is_some_and(|entry| entry.id == entry_id && entry.refs == 0);
            if idle {
                if let Some(entry) = inner.entries.get_mut(&key) {
                    entry.timer = None;
                }
                Self::dispose(&mut inner, &key);
            }
        }));
    }

    fn release(self: &Arc<Self>, key: &str, entry_id: u64) {
        let mut inner = self.lock();
        let Some(entry) = inner.entries.get_mut(key).filter(|entry| entry.id == entry_id) else {
            return;
        };
        entry.refs = entry.refs.saturating_sub(1);
        if entry.refs > 0 {
            return;
        }
        if self.options.grace.is_zero() {
            Self::dispose(&mut inner, key);
        } else {
            self.arm(&mut inner, key);
        }
    }

    fn route(&self, inner: &mut CacheInner, collection: &str, into: &[super::LiveTarget]) -> Option<LiveSession> {
        if inner.closed {
            return None;
        }
        for target in into {
            if let Some(pool) = inner.pools.iter().find(|pool| pool.session.id() == target.session && !pool.session.is_closed()) {
                return Some(pool.session.clone());
            }
        }
        let mut counts: HashMap<u64, usize> = HashMap::new();
        let mut best: Option<(u64, usize)> = None;
        for entry in inner.entries.values().filter(|entry| entry.collection == collection) {
            let count = counts.entry(entry.pool).or_insert(0);
            *count += 1;
            if best.is_none_or(|(_, current)| *count > current) {
                best = Some((entry.pool, *count));
            }
        }
        let chosen = match best {
            Some((id, _)) => id,
            None => match inner.pools.iter().find(|pool| !pool.session.is_closed()) {
                Some(pool) => pool.session.id(),
                None => self.pool(inner),
            },
        };
        inner.pools.iter().find(|pool| pool.session.id() == chosen).map(|pool| pool.session.clone())
    }
}

pub struct RetainGuard {
    cache: Weak<CacheShared>,
    key: String,
    entry_id: u64,
    active: bool,
}

impl RetainGuard {
    fn inert(key: &str) -> Self {
        Self { cache: Weak::new(), key: key.to_owned(), entry_id: 0, active: false }
    }

    pub fn release(mut self) {
        self.release_once();
    }

    fn release_once(&mut self) {
        if !std::mem::replace(&mut self.active, false) {
            return;
        }
        if let Some(cache) = self.cache.upgrade() {
            cache.release(&self.key, self.entry_id);
        }
    }
}

impl Drop for RetainGuard {
    fn drop(&mut self) {
        self.release_once();
    }
}

impl fmt::Debug for RetainGuard {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("RetainGuard").field("key", &self.key).field("active", &self.active).finish()
    }
}

pub struct InvalidateGuard {
    cache: Weak<CacheShared>,
    collection: String,
    id: u64,
}

impl Drop for InvalidateGuard {
    fn drop(&mut self) {
        let Some(cache) = self.cache.upgrade() else {
            return;
        };
        let mut inner = cache.lock();
        if let Some(listeners) = inner.listeners.get_mut(&self.collection) {
            listeners.retain(|(id, _)| *id != self.id);
            if listeners.is_empty() {
                inner.listeners.remove(&self.collection);
            }
        }
    }
}

impl fmt::Debug for InvalidateGuard {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("InvalidateGuard").field("collection", &self.collection).finish()
    }
}

pub struct CachedLiveQuery<T> {
    key: String,
    entry_id: u64,
    query: LiveQuery<T>,
    cache: Weak<CacheShared>,
}

impl<T> Clone for CachedLiveQuery<T> {
    fn clone(&self) -> Self {
        Self { key: self.key.clone(), entry_id: self.entry_id, query: self.query.clone(), cache: self.cache.clone() }
    }
}

impl<T> fmt::Debug for CachedLiveQuery<T> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("CachedLiveQuery").field("key", &self.key).field("query", &self.query).finish()
    }
}

impl<T> CachedLiveQuery<T> {
    pub fn key(&self) -> &str {
        &self.key
    }

    pub fn query(&self) -> &LiveQuery<T> {
        &self.query
    }

    pub fn into_query(self) -> LiveQuery<T> {
        self.query
    }

    pub fn retain(&self) -> RetainGuard {
        let Some(cache) = self.cache.upgrade() else {
            return RetainGuard::inert(&self.key);
        };
        let mut inner = cache.lock();
        if inner.closed {
            return RetainGuard::inert(&self.key);
        }
        let Some(entry) = inner.entries.get_mut(&self.key).filter(|entry| entry.id == self.entry_id) else {
            return RetainGuard::inert(&self.key);
        };
        entry.refs += 1;
        if let Some(timer) = entry.timer.take() {
            timer.abort();
        }
        RetainGuard { cache: self.cache.clone(), key: self.key.clone(), entry_id: self.entry_id, active: true }
    }
}

#[derive(Clone)]
pub struct LiveQueryCache {
    shared: Arc<CacheShared>,
}

impl fmt::Debug for LiveQueryCache {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let inner = self.shared.lock();
        f.debug_struct("LiveQueryCache")
            .field("entries", &inner.entries.len())
            .field("pools", &inner.pools.len())
            .field("closed", &inner.closed)
            .finish()
    }
}

fn typed_view<T: DeserializeOwned + Send + Sync + 'static>(entry: &mut Entry) -> LiveQuery<T> {
    let type_id = TypeId::of::<T>();
    if let Some(view) = entry.views.get(&type_id).and_then(|view| view.downcast_ref::<LiveQuery<T>>()) {
        return view.clone();
    }
    let view = entry.query.view::<T>();
    entry.views.insert(type_id, Box::new(view.clone()));
    view
}

impl LiveQueryCache {
    pub fn new(database: Database, options: LiveCacheOptions) -> Self {
        let shared = CacheShared { inner: Mutex::new(CacheInner::default()), database, options };
        Self { shared: Arc::new(shared) }
    }

    pub fn size(&self) -> usize {
        self.shared.lock().entries.len()
    }

    pub fn pool_count(&self) -> usize {
        self.shared.lock().pools.len()
    }

    pub fn is_closed(&self) -> bool {
        self.shared.lock().closed
    }

    pub fn acquire_query<T: DeserializeOwned + Send + Sync + 'static>(&self, collection: &str, options: &LiveQueryOptions) -> CachedLiveQuery<T> {
        let key = canonical_key("query", collection, Some(options));
        let config = LiveQueryOptions { name: None, ..options.clone() };
        self.acquire(key, collection, move |session| session.query::<Value>(collection, config))
    }

    pub fn acquire_doc<T: DeserializeOwned + Send + Sync + 'static>(&self, collection: &str, id: &str, options: &LiveDocOptions) -> CachedLiveQuery<T> {
        let payload = serde_json::json!({ "id": id, "options": options });
        let key = canonical_key("doc", collection, Some(&payload));
        let config = LiveDocOptions { name: None, ..options.clone() };
        self.acquire(key, collection, move |session| session.doc::<Value>(collection, id, config))
    }

    pub fn acquire_aggregate(&self, collection: &str, options: &LiveAggregateOptions) -> CachedLiveQuery<Value> {
        let key = canonical_key("aggregate", collection, Some(options));
        let config = LiveAggregateOptions { name: None, ..options.clone() };
        self.acquire(key, collection, move |session| session.aggregate(collection, config))
    }

    pub fn acquire_search<T: DeserializeOwned + Send + Sync + 'static>(&self, collection: &str, query: &str, options: &LiveSearchOptions) -> CachedLiveQuery<T> {
        let payload = serde_json::json!({ "query": query, "options": options });
        let key = canonical_key("search", collection, Some(&payload));
        let config = LiveSearchOptions { name: None, ..options.clone() };
        self.acquire(key, collection, move |session| session.search::<Value>(collection, query, config))
    }

    pub fn acquire_with_key<T, F>(&self, key: String, collection: &str, open: F) -> CachedLiveQuery<T>
    where
        T: DeserializeOwned + Send + Sync + 'static,
        F: FnOnce(&LiveSession) -> LiveQuery<Value>,
    {
        self.acquire(key, collection, open)
    }

    fn acquire<T, F>(&self, key: String, collection: &str, open: F) -> CachedLiveQuery<T>
    where
        T: DeserializeOwned + Send + Sync + 'static,
        F: FnOnce(&LiveSession) -> LiveQuery<Value>,
    {
        let shared = &self.shared;
        let mut inner = shared.lock();
        let reusable = inner
            .entries
            .get(&key)
            .map(|entry| !entry.query.is_closed() && inner.pools.iter().any(|p| p.session.id() == entry.pool && !p.session.is_closed()));
        match reusable {
            Some(true) => {
                if let Some(entry) = inner.entries.get_mut(&key) {
                    let id = entry.id;
                    let unretained = entry.refs == 0;
                    let query = typed_view::<T>(entry);
                    if unretained {
                        shared.arm(&mut inner, &key);
                    }
                    return CachedLiveQuery { key, entry_id: id, query, cache: Arc::downgrade(shared) };
                }
            }
            Some(false) => CacheShared::dispose(&mut inner, &key),
            None => {}
        }
        if inner.closed {
            let session = shared.database.live(shared.options.session.clone());
            session.close();
            let query = open(&session).view::<T>();
            return CachedLiveQuery { key, entry_id: 0, query, cache: Weak::new() };
        }
        let pool_id = shared.pool(&mut inner);
        let Some(session) = inner.pools.iter().find(|p| p.session.id() == pool_id).map(|p| p.session.clone()) else {
            let closed = shared.database.live(shared.options.session.clone());
            closed.close();
            let query = open(&closed).view::<T>();
            return CachedLiveQuery { key, entry_id: 0, query, cache: Weak::new() };
        };
        let base = open(&session);
        let mut entry = Entry {
            id: next_id(),
            collection: collection.to_owned(),
            query: base,
            views: HashMap::new(),
            pool: pool_id,
            refs: 0,
            timer: None,
        };
        let query = typed_view::<T>(&mut entry);
        let entry_id = entry.id;
        inner.entries.insert(key.clone(), entry);
        shared.arm(&mut inner, &key);
        CachedLiveQuery { key, entry_id, query, cache: Arc::downgrade(shared) }
    }

    pub fn invalidate_collection(&self, collection: &str) {
        let (stale, listeners) = {
            let inner = self.shared.lock();
            if inner.closed {
                return;
            }
            let mut pools = HashSet::new();
            for entry in inner.entries.values().filter(|entry| entry.collection == collection) {
                pools.insert(entry.pool);
            }
            let stale: Vec<LiveSession> = inner
                .pools
                .iter()
                .filter(|pool| pools.contains(&pool.session.id()))
                .filter(|pool| !pool.session.is_closed())
                .filter(|pool| matches!(pool.session.status(), LiveStatus::Reconnecting | LiveStatus::Error))
                .map(|pool| pool.session.clone())
                .collect();
            let listeners: Vec<Listener> =
                inner.listeners.get(collection).map(|list| list.iter().map(|(_, l)| l.clone()).collect()).unwrap_or_default();
            (stale, listeners)
        };
        for session in stale {
            session.resync();
        }
        for listener in listeners {
            let _ = std::panic::catch_unwind(AssertUnwindSafe(|| listener()));
        }
    }

    pub fn on_invalidate<F: Fn() + Send + Sync + 'static>(&self, collection: &str, listener: F) -> InvalidateGuard {
        let id = next_id();
        let mut inner = self.shared.lock();
        if inner.closed {
            return InvalidateGuard { cache: Weak::new(), collection: collection.to_owned(), id };
        }
        inner.listeners.entry(collection.to_owned()).or_default().push((id, Arc::new(listener)));
        InvalidateGuard { cache: Arc::downgrade(&self.shared), collection: collection.to_owned(), id }
    }

    pub fn resync_all(&self) {
        let sessions: Vec<LiveSession> = {
            let inner = self.shared.lock();
            if inner.closed {
                return;
            }
            inner.pools.iter().map(|pool| pool.session.clone()).collect()
        };
        for session in sessions {
            session.resync();
        }
    }

    pub fn close(&self) {
        let pools = {
            let mut inner = self.shared.lock();
            if inner.closed {
                return;
            }
            inner.closed = true;
            for entry in inner.entries.values_mut() {
                entry.refs = 0;
                if let Some(timer) = entry.timer.take() {
                    timer.abort();
                }
            }
            inner.entries.clear();
            inner.listeners.clear();
            std::mem::take(&mut inner.pools)
        };
        for pool in pools {
            pool.session.close();
        }
    }

    fn routed(&self, collection: &str, into: &[super::LiveTarget]) -> LiveSession {
        let mut inner = self.shared.lock();
        match self.shared.route(&mut inner, collection, into) {
            Some(session) => session,
            None => {
                let session = self.shared.database.live(self.shared.options.session.clone());
                session.close();
                session
            }
        }
    }

    fn track<T: Send + Sync + 'static>(&self, session: &LiveSession, mutation: &LiveMutation<T>) {
        let Ok(handle) = Handle::try_current() else {
            return;
        };
        let session_id = session.id();
        {
            let mut inner = self.shared.lock();
            match inner.pools.iter_mut().find(|pool| pool.session.id() == session_id) {
                Some(pool) => pool.inflight += 1,
                None => return,
            }
        }
        let cache = self.clone();
        let mutation = mutation.clone();
        handle.spawn(async move {
            if matches!(mutation.written_raw().await, Some(Ok(_))) {
                cache.invalidate_collection(mutation.collection());
            }
            mutation.settled_raw().await;
            let mut inner = cache.shared.lock();
            if let Some(pool) = inner.pools.iter_mut().find(|pool| pool.session.id() == session_id) {
                pool.inflight = pool.inflight.saturating_sub(1);
            }
            if !inner.closed {
                CacheShared::collect(&mut inner, session_id);
            }
        });
    }

    pub fn insert<T: Serialize + Send + Sync + 'static>(&self, collection: &str, data: &T, options: LiveInsertOptions) -> LiveMutation<StoredDocument<T>> {
        let session = self.routed(collection, &options.into);
        let mutation = session.mutate().insert(collection, data, options);
        self.track(&session, &mutation);
        mutation
    }

    pub fn update<T: Serialize, R: Send + Sync + 'static>(&self, collection: &str, id: &str, patch: &T, options: LiveUpdateOptions) -> LiveMutation<StoredDocument<R>> {
        let session = self.routed(collection, &[]);
        let mutation = session.mutate().update::<T, R>(collection, id, patch, options);
        self.track(&session, &mutation);
        mutation
    }

    pub fn delete(&self, collection: &str, id: &str, request: Option<RequestOptions>) -> LiveMutation<DeletedResponse> {
        let session = self.routed(collection, &[]);
        let mutation = session.mutate().delete(collection, id, request);
        self.track(&session, &mutation);
        mutation
    }
}
