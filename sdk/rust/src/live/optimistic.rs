use serde::de::DeserializeOwned;
use serde::Serialize;
use serde_json::{Map, Value};
use std::collections::{HashMap, HashSet};
use std::fmt;
use std::marker::PhantomData;
use std::sync::Arc;
use tokio::sync::watch;
use tokio::task::JoinHandle;

use super::session::LiveSession;
use super::store::{LiveRow, OverlayOutput, RawRow, StoreCore};
use super::wire::LiveWatermark;
use super::LiveQueryKind;
use crate::bookmark::{parse_bookmark, CausalBookmark};
use crate::error::{SdkError, SdkResult};
use crate::models::{DeletedResponse, StoredDocument};
use crate::transport::RequestOptions;
use crate::unset::{merge_unset_fields, to_object, UNSET_KEY};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum LiveMutationKind {
    Insert,
    Update,
    Delete,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum LiveMutationStatus {
    Pending,
    Written,
    Stale,
    Settled,
    Failed,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum InsertPosition {
    #[default]
    Start,
    End,
    At(usize),
}

impl InsertPosition {
    fn index(self, len: usize) -> usize {
        match self {
            Self::Start => 0,
            Self::End => len,
            Self::At(index) => index.min(len),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct LiveTarget {
    pub(crate) session: u64,
    pub(crate) store: u64,
}

#[derive(Debug, Clone, Default)]
pub struct LiveInsertOptions {
    pub id: Option<String>,
    pub into: Vec<LiveTarget>,
    pub at: InsertPosition,
    pub request: Option<RequestOptions>,
}

#[derive(Debug, Clone, Default)]
pub struct LiveUpdateOptions {
    pub unset: Vec<String>,
    pub request: Option<RequestOptions>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct MutationState {
    pub status: LiveMutationStatus,
    pub bookmark: Option<String>,
    pub written: Option<SdkResult<Value>>,
    pub settled: Option<SdkResult<Value>>,
}

impl MutationState {
    pub(crate) fn pending() -> Self {
        Self { status: LiveMutationStatus::Pending, bookmark: None, written: None, settled: None }
    }
}

pub struct LiveMutation<T> {
    id: String,
    kind: LiveMutationKind,
    collection: String,
    rx: watch::Receiver<MutationState>,
    _marker: PhantomData<fn() -> T>,
}

impl<T> Clone for LiveMutation<T> {
    fn clone(&self) -> Self {
        Self {
            id: self.id.clone(),
            kind: self.kind,
            collection: self.collection.clone(),
            rx: self.rx.clone(),
            _marker: PhantomData,
        }
    }
}

impl<T> fmt::Debug for LiveMutation<T> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("LiveMutation")
            .field("id", &self.id)
            .field("kind", &self.kind)
            .field("collection", &self.collection)
            .field("status", &self.rx.borrow().status)
            .finish()
    }
}

fn decode<T: DeserializeOwned>(value: Option<SdkResult<Value>>) -> SdkResult<T> {
    match value {
        Some(Ok(value)) => T::deserialize(&value).map_err(|e| SdkError::invalid_json(e, None)),
        Some(Err(error)) => Err(error),
        None => Err(SdkError::aborted("The live session was dropped before the write completed.")),
    }
}

impl<T> LiveMutation<T> {
    pub(crate) fn new(id: String, kind: LiveMutationKind, collection: String, rx: watch::Receiver<MutationState>) -> Self {
        Self { id, kind, collection, rx, _marker: PhantomData }
    }

    pub(crate) fn typed<U>(self) -> LiveMutation<U> {
        LiveMutation { id: self.id, kind: self.kind, collection: self.collection, rx: self.rx, _marker: PhantomData }
    }

    pub fn id(&self) -> &str {
        &self.id
    }

    pub fn kind(&self) -> LiveMutationKind {
        self.kind
    }

    pub fn collection(&self) -> &str {
        &self.collection
    }

    pub fn status(&self) -> LiveMutationStatus {
        self.rx.borrow().status
    }

    pub fn bookmark(&self) -> Option<String> {
        self.rx.borrow().bookmark.clone()
    }

    pub fn state(&self) -> MutationState {
        self.rx.borrow().clone()
    }

    pub async fn written_raw(&self) -> Option<SdkResult<Value>> {
        let mut rx = self.rx.clone();
        let outcome = rx.wait_for(|state| state.written.is_some() || state.settled.is_some()).await;
        outcome.ok().and_then(|state| state.written.clone().or_else(|| state.settled.clone()))
    }

    pub async fn settled_raw(&self) -> Option<SdkResult<Value>> {
        let mut rx = self.rx.clone();
        let outcome = rx.wait_for(|state| state.settled.is_some()).await;
        outcome.ok().and_then(|state| state.settled.clone())
    }
}

impl<T: DeserializeOwned> LiveMutation<T> {
    pub async fn written(&self) -> SdkResult<T> {
        decode(self.written_raw().await)
    }

    pub async fn settled(&self) -> SdkResult<T> {
        decode(self.settled_raw().await)
    }
}

pub(crate) fn rejected<T>(kind: LiveMutationKind, collection: &str, id: &str, error: SdkError) -> LiveMutation<T> {
    let failure = Err(error);
    let state = MutationState {
        status: LiveMutationStatus::Failed,
        bookmark: None,
        written: Some(failure.clone()),
        settled: Some(failure),
    };
    let (_, rx) = watch::channel(state);
    LiveMutation::new(id.to_owned(), kind, collection.to_owned(), rx)
}

pub(crate) struct PendingMutation {
    pub seq: u64,
    pub id: String,
    pub kind: LiveMutationKind,
    pub collection: String,
    pub patch: Map<String, Value>,
    pub unset: Vec<String>,
    pub row: Option<Arc<RawRow>>,
    pub into: HashSet<u64>,
    pub at: InsertPosition,
    pub status: LiveMutationStatus,
    pub parsed: Option<CausalBookmark>,
    pub result: Option<SdkResult<Value>>,
    pub tx: watch::Sender<MutationState>,
    pub timer: Option<JoinHandle<()>>,
    pub finished: bool,
}

pub(crate) struct Coverage {
    pub healthy: Vec<Arc<LiveWatermark>>,
    pub waiting: bool,
}

impl Coverage {
    fn covers(&self, parsed: Option<&CausalBookmark>) -> bool {
        if self.healthy.is_empty() && self.waiting {
            return false;
        }
        match parsed {
            None => true,
            Some(parsed) => self.healthy.iter().all(|position| position.covers(&parsed.origin_node, parsed.seq)),
        }
    }
}

impl PendingMutation {
    fn finish(&mut self, status: LiveMutationStatus, result: SdkResult<Value>) {
        if std::mem::replace(&mut self.finished, true) {
            return;
        }
        if let Some(timer) = self.timer.take() {
            timer.abort();
        }
        self.status = status;
        self.tx.send_modify(|state| {
            state.status = status;
            state.settled = Some(result);
        });
    }

    fn succeeded(&self) -> Option<SdkResult<Value>> {
        match &self.result {
            Some(Ok(value)) => Some(Ok(value.clone())),
            _ => None,
        }
    }

    pub fn targets(&self, store: &StoreCore) -> bool {
        self.collection == store.collection
            && store.kind != LiveQueryKind::Aggregate
            && (self.kind != LiveMutationKind::Insert || self.into.contains(&store.id))
    }

    pub fn cleared_by(&self, position: Option<&LiveWatermark>) -> bool {
        if self.succeeded().is_none() {
            return false;
        }
        match (&self.parsed, position) {
            (Some(parsed), Some(position)) => position.covers(&parsed.origin_node, parsed.seq),
            (Some(_), None) => false,
            (None, _) => self.finished && self.status == LiveMutationStatus::Settled,
        }
    }

    pub fn lingering(&self) -> bool {
        self.finished && self.status == LiveMutationStatus::Settled
    }
}

pub(crate) struct OverlayMemo {
    base: Option<Arc<RawRow>>,
    mutations: Vec<u64>,
    result: Option<Arc<RawRow>>,
}

fn same_base(left: Option<&Arc<RawRow>>, right: Option<&Arc<RawRow>>) -> bool {
    match (left, right) {
        (None, None) => true,
        (Some(a), Some(b)) => Arc::ptr_eq(a, b),
        _ => false,
    }
}

fn merge_data(data: &Value, patch: &Map<String, Value>, unset: &[String]) -> Value {
    let mut next = data.as_object().cloned().unwrap_or_default();
    for (key, value) in patch {
        next.insert(key.clone(), value.clone());
    }
    for key in unset {
        next.remove(key);
    }
    Value::Object(next)
}

fn patched(memo: &mut HashMap<String, OverlayMemo>, base: Option<&Arc<RawRow>>, mutations: &[&PendingMutation]) -> Option<Arc<RawRow>> {
    let key = mutations.first().map_or("", |m| m.id.as_str());
    let seqs: Vec<u64> = mutations.iter().map(|m| m.seq).collect();
    if let Some(entry) = memo.get(key) {
        if same_base(entry.base.as_ref(), base) && entry.mutations == seqs {
            return entry.result.clone();
        }
    }
    let mut row = base.cloned();
    for mutation in mutations {
        match mutation.kind {
            LiveMutationKind::Insert => {
                if row.is_none() {
                    row = mutation.row.clone();
                }
            }
            LiveMutationKind::Update => {
                row = row.map(|current| {
                    Arc::new(LiveRow {
                        id: current.id.clone(),
                        created_at: current.created_at.clone(),
                        updated_at: current.updated_at.clone(),
                        data: merge_data(&current.data, &mutation.patch, &mutation.unset),
                        pending: true,
                    })
                });
            }
            LiveMutationKind::Delete => row = None,
        }
    }
    memo.insert(key.to_owned(), OverlayMemo { base: base.cloned(), mutations: seqs, result: row.clone() });
    row
}

#[derive(Default)]
pub(crate) struct Optimistic {
    pub pending: Vec<PendingMutation>,
    pub next_seq: u64,
    pub closed: bool,
}

impl Optimistic {
    pub fn fold(&self, store: &mut StoreCore) -> OverlayOutput {
        let server = store.server_items();
        let position = store.position().map(Arc::as_ref);
        let relevant: Vec<&PendingMutation> = self.pending.iter().filter(|m| m.targets(store) && !m.cleared_by(position)).collect();
        if relevant.is_empty() || store.kind == LiveQueryKind::Aggregate {
            store.memo.clear();
            return OverlayOutput { items: None, pending: false };
        }
        let mut groups: Vec<(&str, Vec<&PendingMutation>)> = Vec::new();
        let mut index: HashMap<&str, usize> = HashMap::new();
        for mutation in relevant {
            match index.get(mutation.id.as_str()) {
                Some(&slot) => {
                    if let Some(group) = groups.get_mut(slot) {
                        group.1.push(mutation);
                    }
                }
                None => {
                    index.insert(mutation.id.as_str(), groups.len());
                    groups.push((mutation.id.as_str(), vec![mutation]));
                }
            }
        }
        let mut items = Vec::with_capacity(server.len() + groups.len());
        let mut used: HashSet<&str> = HashSet::new();
        let mut touched = false;
        for row in server.iter() {
            let Some(group) = index.get(row.id.as_str()).and_then(|slot| groups.get(*slot)) else {
                items.push(row.clone());
                continue;
            };
            used.insert(group.0);
            let next = patched(&mut store.memo, Some(row), &group.1);
            touched |= !next.as_ref().is_some_and(|n| Arc::ptr_eq(n, row));
            if let Some(next) = next {
                items.push(next);
            }
        }
        for (id, mutations) in &groups {
            let Some(first) = mutations.first() else {
                continue;
            };
            if used.contains(id) || first.kind != LiveMutationKind::Insert {
                continue;
            }
            used.insert(id);
            let Some(next) = patched(&mut store.memo, None, mutations) else {
                continue;
            };
            touched = true;
            let position = first.at.index(items.len());
            items.insert(position, next);
        }
        store.memo.retain(|id, _| used.contains(id.as_str()));
        OverlayOutput { items: if touched { Some(items) } else { None }, pending: touched }
    }

    pub fn touches(&self, collection: &str) -> bool {
        self.pending.iter().any(|m| m.collection == collection)
    }

    pub fn take_where<F: FnMut(&PendingMutation) -> bool>(&mut self, mut predicate: F) -> Vec<PendingMutation> {
        let mut taken = Vec::new();
        let mut index = 0;
        while index < self.pending.len() {
            if self.pending.get(index).is_some_and(&mut predicate) {
                taken.push(self.pending.remove(index));
            } else {
                index += 1;
            }
        }
        taken
    }

    pub fn observe(&mut self, coverage: &Coverage) -> HashSet<String> {
        let mut settled = HashSet::new();
        for mutation in &mut self.pending {
            if mutation.finished || mutation.status != LiveMutationStatus::Written || !coverage.covers(mutation.parsed.as_ref()) {
                continue;
            }
            if let Some(result) = mutation.succeeded() {
                settled.insert(mutation.collection.clone());
                mutation.finish(LiveMutationStatus::Settled, result);
            }
        }
        settled
    }

    pub fn release(&mut self, collection: &str, watched: bool) {
        if self.closed || watched {
            return;
        }
        for mut mutation in self.take_where(|m| m.collection == collection && m.succeeded().is_some()) {
            if let Some(result) = mutation.succeeded() {
                mutation.finish(LiveMutationStatus::Settled, result);
            }
        }
    }

    pub fn close(&mut self, error: &SdkError) {
        if self.closed {
            return;
        }
        self.closed = true;
        for mut mutation in std::mem::take(&mut self.pending) {
            mutation.finish(LiveMutationStatus::Failed, Err(error.clone()));
        }
    }

    pub fn mark_stale(&mut self, seq: u64) -> Option<String> {
        let position = self.pending.iter().position(|m| m.seq == seq && !m.finished)?;
        let mutation = self.pending.get_mut(position)?;
        match mutation.status {
            LiveMutationStatus::Pending => {
                mutation.status = LiveMutationStatus::Stale;
                mutation.tx.send_modify(|state| state.status = LiveMutationStatus::Stale);
                None
            }
            LiveMutationStatus::Written => {
                let result = mutation.succeeded()?;
                let mut mutation = self.pending.remove(position);
                mutation.finish(LiveMutationStatus::Stale, result);
                Some(mutation.collection)
            }
            LiveMutationStatus::Stale | LiveMutationStatus::Settled | LiveMutationStatus::Failed => None,
        }
    }

    pub fn written<W: Fn(&str) -> bool>(
        &mut self,
        seq: u64,
        result: SdkResult<Value>,
        bookmark: Option<String>,
        coverage: &Coverage,
        watches: W,
    ) -> Option<String> {
        let position = self.pending.iter().position(|m| m.seq == seq && !m.finished)?;
        let mutation = self.pending.get_mut(position)?;
        mutation.result = Some(result.clone());
        mutation.parsed = parse_bookmark(bookmark.as_deref());
        let advance = result.is_ok() && mutation.status == LiveMutationStatus::Pending;
        if advance {
            mutation.status = LiveMutationStatus::Written;
        }
        let status = mutation.status;
        mutation.tx.send_modify(|state| {
            state.written = Some(result.clone());
            state.bookmark = bookmark;
            if advance {
                state.status = status;
            }
        });
        let finish = match &result {
            Err(_) => Some(LiveMutationStatus::Failed),
            Ok(_) if status == LiveMutationStatus::Stale => Some(LiveMutationStatus::Stale),
            Ok(_) => {
                let covered = mutation.parsed.is_some() && coverage.covers(mutation.parsed.as_ref());
                (covered || !watches(&mutation.collection)).then_some(LiveMutationStatus::Settled)
            }
        };
        let status = finish?;
        if status == LiveMutationStatus::Settled {
            mutation.finish(status, result);
            return Some(mutation.collection.clone());
        }
        let mut mutation = self.pending.remove(position);
        mutation.finish(status, result);
        Some(mutation.collection)
    }
}

pub(crate) struct WriteRequest {
    pub method: reqwest::Method,
    pub path: String,
    pub body: Option<Vec<u8>>,
    pub request: Option<RequestOptions>,
}

pub(crate) struct NewMutation {
    pub id: String,
    pub kind: LiveMutationKind,
    pub collection: String,
    pub patch: Map<String, Value>,
    pub unset: Vec<String>,
    pub row: Option<Arc<RawRow>>,
    pub into: Vec<LiveTarget>,
    pub at: InsertPosition,
}

#[derive(Debug, Clone)]
pub struct LiveMutations {
    pub(crate) session: LiveSession,
}

impl LiveMutations {
    pub fn insert<T: Serialize>(&self, collection: &str, data: &T, options: LiveInsertOptions) -> LiveMutation<StoredDocument<T>> {
        let id = options.id.clone().filter(|id| !id.is_empty()).unwrap_or_else(crate::ulid::ulid);
        let mut body = match to_object(data, "data") {
            Ok(body) => body,
            Err(error) => return rejected(LiveMutationKind::Insert, collection, &id, error),
        };
        body.remove("id");
        let now = crate::ulid::iso_now();
        let row = Arc::new(LiveRow {
            id: id.clone(),
            created_at: now.clone(),
            updated_at: now,
            data: Value::Object(body.clone()),
            pending: true,
        });
        let mut payload = body;
        payload.insert(String::from("id"), Value::String(id.clone()));
        let path = self.session.collection_path(collection, None);
        let encoded = serde_json::to_vec(&payload).map_err(|e| SdkError::invalid_document(format!("data could not be encoded: {e}")));
        let (path, encoded) = match (path, encoded) {
            (Ok(path), Ok(encoded)) => (path, encoded),
            (Err(error), _) | (_, Err(error)) => return rejected(LiveMutationKind::Insert, collection, &id, error),
        };
        let mutation = NewMutation {
            id,
            kind: LiveMutationKind::Insert,
            collection: collection.to_owned(),
            patch: Map::new(),
            unset: Vec::new(),
            row: Some(row),
            into: options.into,
            at: options.at,
        };
        let request = WriteRequest { method: reqwest::Method::POST, path, body: Some(encoded), request: options.request };
        self.session.start_mutation(mutation, request).typed()
    }

    pub fn update<T: Serialize, R>(&self, collection: &str, id: &str, patch: &T, options: LiveUpdateOptions) -> LiveMutation<StoredDocument<R>> {
        let prepared = to_object(patch, "patch").and_then(|mut changes| {
            let existing = changes.remove(UNSET_KEY);
            let unset = merge_unset_fields(existing.as_ref(), &options.unset)?;
            Ok((changes, unset))
        });
        let (changes, unset) = match prepared {
            Ok(prepared) => prepared,
            Err(error) => return rejected(LiveMutationKind::Update, collection, id, error),
        };
        let mut payload = changes.clone();
        if !unset.is_empty() {
            payload.insert(String::from(UNSET_KEY), Value::Array(unset.iter().cloned().map(Value::String).collect()));
        }
        let path = self.session.collection_path(collection, Some(id));
        let encoded = serde_json::to_vec(&payload).map_err(|e| SdkError::invalid_document(format!("patch could not be encoded: {e}")));
        let (path, encoded) = match (path, encoded) {
            (Ok(path), Ok(encoded)) => (path, encoded),
            (Err(error), _) | (_, Err(error)) => return rejected(LiveMutationKind::Update, collection, id, error),
        };
        let mutation = NewMutation {
            id: id.to_owned(),
            kind: LiveMutationKind::Update,
            collection: collection.to_owned(),
            patch: changes,
            unset,
            row: None,
            into: Vec::new(),
            at: InsertPosition::Start,
        };
        let request = WriteRequest { method: reqwest::Method::PATCH, path, body: Some(encoded), request: options.request };
        self.session.start_mutation(mutation, request).typed()
    }

    pub fn delete(&self, collection: &str, id: &str, request: Option<RequestOptions>) -> LiveMutation<DeletedResponse> {
        let path = match self.session.collection_path(collection, Some(id)) {
            Ok(path) => path,
            Err(error) => return rejected(LiveMutationKind::Delete, collection, id, error),
        };
        let mutation = NewMutation {
            id: id.to_owned(),
            kind: LiveMutationKind::Delete,
            collection: collection.to_owned(),
            patch: Map::new(),
            unset: Vec::new(),
            row: None,
            into: Vec::new(),
            at: InsertPosition::Start,
        };
        let request = WriteRequest { method: reqwest::Method::DELETE, path, body: None, request };
        self.session.start_mutation(mutation, request).typed()
    }
}
