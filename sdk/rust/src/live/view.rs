use serde::de::DeserializeOwned;
use serde::Deserialize;
use serde_json::Value;
use std::any::Any;
use std::collections::HashMap;
use std::fmt;
use std::hash::{BuildHasherDefault, Hasher};
use std::sync::{Arc, Mutex, PoisonError};
use tokio::sync::watch;

use super::optimistic::LiveTarget;
use super::session::{SessionGuard, SessionShared};
use super::store::{ItemsCell, LiveRow, LiveSnapshot, RawRow, SnapshotSink};
use super::{LiveQueryKind, LiveStatus};
use crate::error::SdkError;

pub(crate) type SnapshotReceiver<T> = watch::Receiver<Arc<LiveSnapshot<T>>>;

#[derive(Default)]
struct PtrHasher(u64);

impl Hasher for PtrHasher {
    fn finish(&self) -> u64 {
        self.0
    }

    fn write(&mut self, bytes: &[u8]) {
        for byte in bytes {
            self.0 = (self.0.rotate_left(8) ^ u64::from(*byte)).wrapping_mul(0x9E37_79B9_7F4A_7C15);
        }
    }

    fn write_usize(&mut self, value: usize) {
        let mixed = (value as u64).wrapping_mul(0x9E37_79B9_7F4A_7C15);
        self.0 = mixed ^ (mixed >> 29);
    }
}

type RowMap<V> = HashMap<usize, V, BuildHasherDefault<PtrHasher>>;

struct TypedState<T> {
    raw_cell: Option<Arc<ItemsCell<Value>>>,
    typed_cell: Option<Arc<ItemsCell<T>>>,
    rows: RowMap<(Arc<RawRow>, Arc<LiveRow<T>>)>,
    failure: Option<SdkError>,
}

struct TypedSink<T> {
    tx: watch::Sender<Arc<LiveSnapshot<T>>>,
    state: Mutex<TypedState<T>>,
}

fn decode_row<T: DeserializeOwned>(row: &RawRow) -> Result<LiveRow<T>, SdkError> {
    T::deserialize(&row.data)
        .map(|data| LiveRow {
            id: row.id.clone(),
            created_at: row.created_at.clone(),
            updated_at: row.updated_at.clone(),
            data,
            pending: row.pending,
        })
        .map_err(|e| SdkError::invalid_document(format!("Live row {:?} could not be decoded: {e}", row.id)))
}

fn aligned<T>(old_raw: &[Arc<RawRow>], old_typed: &[Arc<LiveRow<T>>], cursor: &mut usize, row: &Arc<RawRow>) -> Option<Arc<LiveRow<T>>> {
    for skip in 0..2 {
        let index = *cursor + skip;
        if old_raw.get(index).is_some_and(|candidate| Arc::ptr_eq(candidate, row)) {
            *cursor = index + 1;
            return old_typed.get(index).cloned();
        }
    }
    None
}

impl<T: DeserializeOwned + Send + Sync + 'static> TypedSink<T> {
    fn convert(&self, raw: &LiveSnapshot<Value>) -> LiveSnapshot<T> {
        let shared: Arc<dyn Any + Send + Sync> = raw.cell.clone();
        if let Ok(cell) = shared.downcast::<ItemsCell<T>>() {
            return LiveSnapshot {
                cell,
                total: raw.total,
                aggregate_rows: raw.aggregate_rows.clone(),
                status: raw.status,
                error: raw.error.clone(),
                at: raw.at.clone(),
                pending: raw.pending,
            };
        }
        let mut state = self.state.lock().unwrap_or_else(PoisonError::into_inner);
        let reusable = match (&state.raw_cell, &state.typed_cell) {
            (Some(previous), Some(typed)) if Arc::ptr_eq(previous, &raw.cell) => Some(typed.clone()),
            _ => None,
        };
        let cell = match reusable {
            Some(cell) => cell,
            None => {
                let mut items = Vec::with_capacity(raw.len());
                let mut failure = None;
                let previous = state.raw_cell.clone().zip(state.typed_cell.clone());
                let (old_raw, old_typed): (&[Arc<RawRow>], &[Arc<LiveRow<T>>]) = match &previous {
                    Some((raw_cell, typed_cell)) if raw_cell.items.len() == typed_cell.items.len() => (&raw_cell.items, &typed_cell.items),
                    _ => (&[], &[]),
                };
                let mut cursor = 0usize;
                for row in raw.items() {
                    if let Some(typed) = aligned(old_raw, old_typed, &mut cursor, row) {
                        items.push(typed);
                        continue;
                    }
                    let key = Arc::as_ptr(row) as usize;
                    if let Some((_, typed)) = state.rows.get(&key) {
                        items.push(typed.clone());
                        continue;
                    }
                    match decode_row::<T>(row) {
                        Ok(decoded) => {
                            let typed = Arc::new(decoded);
                            state.rows.insert(key, (row.clone(), typed.clone()));
                            items.push(typed);
                        }
                        Err(error) => {
                            failure.get_or_insert(error);
                        }
                    }
                }
                if state.rows.len() > items.len().saturating_mul(2).saturating_add(32) {
                    let mut kept = RowMap::with_capacity_and_hasher(raw.len(), BuildHasherDefault::default());
                    for row in raw.items() {
                        let key = Arc::as_ptr(row) as usize;
                        if let Some(entry) = state.rows.remove(&key) {
                            kept.insert(key, entry);
                        }
                    }
                    state.rows = kept;
                }
                let cell = Arc::new(ItemsCell::new(items));
                state.raw_cell = Some(raw.cell.clone());
                state.typed_cell = Some(cell.clone());
                state.failure = failure;
                cell
            }
        };
        LiveSnapshot {
            cell,
            total: raw.total,
            aggregate_rows: raw.aggregate_rows.clone(),
            status: raw.status,
            error: raw.error.clone().or_else(|| state.failure.clone()),
            at: raw.at.clone(),
            pending: raw.pending,
        }
    }
}

impl<T: DeserializeOwned + Send + Sync + 'static> SnapshotSink for TypedSink<T> {
    fn publish(&self, raw: &Arc<LiveSnapshot<Value>>) {
        let next = self.convert(raw);
        self.tx.send_replace(Arc::new(next));
    }

    fn is_detached(&self) -> bool {
        self.tx.is_closed()
    }
}

pub(crate) fn typed_sink<T: DeserializeOwned + Send + Sync + 'static>(
    status: LiveStatus,
) -> (Box<dyn SnapshotSink>, SnapshotReceiver<T>) {
    let (tx, rx) = watch::channel(Arc::new(LiveSnapshot::empty(status)));
    let state = TypedState { raw_cell: None, typed_cell: None, rows: RowMap::default(), failure: None };
    (Box::new(TypedSink { tx, state: Mutex::new(state) }), rx)
}

pub(crate) fn closed_receiver<T>() -> SnapshotReceiver<T> {
    let (_, rx) = watch::channel(Arc::new(LiveSnapshot::empty(LiveStatus::Closed)));
    rx
}

pub(crate) struct QueryHandle {
    session: Arc<SessionShared>,
    name: Arc<str>,
    store_id: u64,
}

impl QueryHandle {
    pub(crate) fn new(session: Arc<SessionShared>, name: Arc<str>, store_id: u64) -> Arc<Self> {
        Arc::new(Self { session, name, store_id })
    }
}

impl Drop for QueryHandle {
    fn drop(&mut self) {
        SessionShared::release(&self.session, &self.name, self.store_id);
    }
}

pub struct LiveQuery<T> {
    pub(crate) handle: Arc<QueryHandle>,
    pub(crate) session: Arc<SessionShared>,
    pub(crate) guard: Option<Arc<SessionGuard>>,
    pub(crate) name: Arc<str>,
    pub(crate) collection: Arc<str>,
    pub(crate) kind: LiveQueryKind,
    pub(crate) store_id: u64,
    pub(crate) rx: SnapshotReceiver<T>,
}

impl<T> Clone for LiveQuery<T> {
    fn clone(&self) -> Self {
        Self {
            handle: self.handle.clone(),
            session: self.session.clone(),
            guard: self.guard.clone(),
            name: self.name.clone(),
            collection: self.collection.clone(),
            kind: self.kind,
            store_id: self.store_id,
            rx: self.rx.clone(),
        }
    }
}

impl<T> fmt::Debug for LiveQuery<T> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("LiveQuery")
            .field("name", &self.name)
            .field("collection", &self.collection)
            .field("kind", &self.kind)
            .field("status", &self.rx.borrow().status)
            .finish()
    }
}

impl<T> LiveQuery<T> {
    pub fn name(&self) -> &str {
        &self.name
    }

    pub fn collection(&self) -> &str {
        &self.collection
    }

    pub fn kind(&self) -> LiveQueryKind {
        self.kind
    }

    pub fn target(&self) -> LiveTarget {
        LiveTarget { session: self.session.id, store: self.store_id }
    }

    pub fn get(&self) -> Arc<LiveSnapshot<T>> {
        self.rx.borrow().clone()
    }

    pub fn status(&self) -> LiveStatus {
        self.rx.borrow().status
    }

    pub fn is_closed(&self) -> bool {
        self.status() == LiveStatus::Closed
    }

    pub fn receiver(&self) -> watch::Receiver<Arc<LiveSnapshot<T>>> {
        self.rx.clone()
    }

    pub async fn changed(&mut self) -> Option<Arc<LiveSnapshot<T>>> {
        self.rx.changed().await.ok()?;
        Some(self.rx.borrow_and_update().clone())
    }

    pub async fn wait_for<F>(&mut self, mut predicate: F) -> Option<Arc<LiveSnapshot<T>>>
    where
        F: FnMut(&LiveSnapshot<T>) -> bool,
    {
        self.rx.wait_for(|snapshot| predicate(snapshot)).await.ok().map(|snapshot| snapshot.clone())
    }

    pub fn close(&self) {
        SessionShared::release(&self.session, &self.name, self.store_id);
    }

    pub fn view<U: DeserializeOwned + Send + Sync + 'static>(&self) -> LiveQuery<U> {
        let rx = SessionShared::attach::<U>(&self.session, &self.name, self.store_id).unwrap_or_else(closed_receiver::<U>);
        LiveQuery {
            handle: self.handle.clone(),
            session: self.session.clone(),
            guard: self.guard.clone(),
            name: self.name.clone(),
            collection: self.collection.clone(),
            kind: self.kind,
            store_id: self.store_id,
            rx,
        }
    }
}

impl<T> LiveSnapshot<T> {
    pub fn aggregates<'a, R: Deserialize<'a>>(&'a self) -> Result<Vec<R>, SdkError> {
        let Some(rows) = &self.aggregate_rows else {
            return Ok(Vec::new());
        };
        rows.iter()
            .map(|row| R::deserialize(row).map_err(|e| SdkError::invalid_document(format!("Aggregate row could not be decoded: {e}"))))
            .collect()
    }
}
