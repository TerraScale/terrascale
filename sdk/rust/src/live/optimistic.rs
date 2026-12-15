use serde::de::DeserializeOwned;
use serde::Serialize;
use serde_json::Value;
use std::fmt;
use std::marker::PhantomData;
use std::sync::Arc;
use tokio::sync::watch;
use tokio::task::JoinHandle;

use super::session::LiveSession;
use super::wire::LiveWatermark;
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

#[non_exhaustive]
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
    pub collection: String,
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
        if self.waiting {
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
}

#[derive(Default)]
pub(crate) struct Writes {
    pub pending: Vec<PendingMutation>,
    pub next_seq: u64,
    pub closed: bool,
}

impl Writes {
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

    pub fn observe(&mut self, coverage: &Coverage) {
        let covered = self.take_where(|m| {
            !m.finished && m.status == LiveMutationStatus::Written && m.succeeded().is_some() && coverage.covers(m.parsed.as_ref())
        });
        for mut mutation in covered {
            if let Some(result) = mutation.succeeded() {
                mutation.finish(LiveMutationStatus::Settled, result);
            }
        }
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

    pub fn mark_stale(&mut self, seq: u64) {
        let Some(position) = self.pending.iter().position(|m| m.seq == seq && !m.finished) else {
            return;
        };
        let Some(mutation) = self.pending.get_mut(position) else {
            return;
        };
        match mutation.status {
            LiveMutationStatus::Pending => {
                mutation.status = LiveMutationStatus::Stale;
                mutation.tx.send_modify(|state| state.status = LiveMutationStatus::Stale);
            }
            LiveMutationStatus::Written => {
                let Some(result) = mutation.succeeded() else {
                    return;
                };
                let mut mutation = self.pending.remove(position);
                mutation.finish(LiveMutationStatus::Stale, result);
            }
            LiveMutationStatus::Stale | LiveMutationStatus::Settled | LiveMutationStatus::Failed => {}
        }
    }

    pub fn written<W: Fn(&str) -> bool>(
        &mut self,
        seq: u64,
        result: SdkResult<Value>,
        bookmark: Option<String>,
        coverage: &Coverage,
        watches: W,
    ) {
        let Some(position) = self.pending.iter().position(|m| m.seq == seq && !m.finished) else {
            return;
        };
        let Some(mutation) = self.pending.get_mut(position) else {
            return;
        };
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
        let Some(status) = finish else {
            return;
        };
        let mut mutation = self.pending.remove(position);
        mutation.finish(status, result);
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
        let mut payload = changes;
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
        };
        let request = WriteRequest { method: reqwest::Method::DELETE, path, body: None, request };
        self.session.start_mutation(mutation, request).typed()
    }
}
