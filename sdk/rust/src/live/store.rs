use serde_json::Value;
use std::collections::{HashMap, HashSet};
use std::sync::{Arc, OnceLock};

use super::wire::{apply_field_ops, digest_rows, digest_text, LiveWatermark, RowFields, WireChange, WireDelta, WireMove, WireRow};
use crate::text::Text;
use super::{LiveQueryKind, LiveStatus};
use crate::error::SdkError;

#[non_exhaustive]
#[derive(Debug, Clone, PartialEq)]
pub struct LiveRow<T> {
    pub id: String,
    pub created_at: String,
    pub updated_at: String,
    pub data: T,
    pub pending: bool,
}

pub(crate) type RawRow = LiveRow<Value>;
pub(crate) type RawItems = Arc<Vec<Arc<RawRow>>>;

#[derive(Debug)]
pub(crate) struct ItemsCell<T> {
    pub items: Arc<Vec<Arc<LiveRow<T>>>>,
    by_id: OnceLock<HashMap<String, Arc<LiveRow<T>>>>,
}

impl<T> ItemsCell<T> {
    pub fn new(items: Vec<Arc<LiveRow<T>>>) -> Self {
        Self::shared(Arc::new(items))
    }

    pub fn shared(items: Arc<Vec<Arc<LiveRow<T>>>>) -> Self {
        Self { items, by_id: OnceLock::new() }
    }

    fn index(&self) -> &HashMap<String, Arc<LiveRow<T>>> {
        self.by_id.get_or_init(|| {
            let mut map = HashMap::with_capacity(self.items.len());
            for row in self.items.iter() {
                map.insert(row.id.clone(), row.clone());
            }
            map
        })
    }

    pub fn index_built(&self) -> bool {
        self.by_id.get().is_some()
    }
}

#[non_exhaustive]
#[derive(Debug, Clone)]
pub struct LiveSnapshot<T> {
    pub(crate) cell: Arc<ItemsCell<T>>,
    pub total: Option<i64>,
    pub aggregate_rows: Option<Arc<Vec<Value>>>,
    pub status: LiveStatus,
    pub error: Option<SdkError>,
    pub at: Option<Arc<LiveWatermark>>,
    pub pending: bool,
}

impl<T> LiveSnapshot<T> {
    pub(crate) fn empty(status: LiveStatus) -> Self {
        Self {
            cell: Arc::new(ItemsCell::new(Vec::new())),
            total: None,
            aggregate_rows: None,
            status,
            error: None,
            at: None,
            pending: false,
        }
    }

    pub fn items(&self) -> &[Arc<LiveRow<T>>] {
        &self.cell.items
    }

    pub fn len(&self) -> usize {
        self.cell.items.len()
    }

    pub fn is_empty(&self) -> bool {
        self.cell.items.is_empty()
    }

    pub fn by_id(&self) -> &HashMap<String, Arc<LiveRow<T>>> {
        self.cell.index()
    }

    pub fn get(&self, id: &str) -> Option<&Arc<LiveRow<T>>> {
        self.cell.index().get(id)
    }

    pub fn by_id_built(&self) -> bool {
        self.cell.index_built()
    }

    pub fn shares_items_with(&self, other: &LiveSnapshot<T>) -> bool {
        Arc::ptr_eq(&self.cell, &other.cell)
    }
}

pub(crate) trait SnapshotSink: Send + Sync {
    fn publish(&self, raw: &Arc<LiveSnapshot<Value>>);
    fn is_detached(&self) -> bool;
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum DeltaOutcome {
    Applied,
    Resync,
}

pub(crate) fn same_items(left: &[Arc<RawRow>], right: &[Arc<RawRow>]) -> bool {
    left.len() == right.len() && left.iter().zip(right).all(|(a, b)| Arc::ptr_eq(a, b))
}

fn row_key<T>(row: &Arc<T>) -> usize {
    Arc::as_ptr(row) as usize
}

fn position(items: &[Arc<RawRow>], row: &Arc<RawRow>) -> Option<usize> {
    items.iter().position(|candidate| Arc::ptr_eq(candidate, row))
}

fn find_pos(items: &[Arc<RawRow>], row: &Arc<RawRow>, hint: usize) -> Option<usize> {
    if items.get(hint).is_some_and(|candidate| Arc::ptr_eq(candidate, row)) {
        return Some(hint);
    }
    if let Some(prev) = hint.checked_sub(1) {
        if items.get(prev).is_some_and(|candidate| Arc::ptr_eq(candidate, row)) {
            return Some(prev);
        }
    }
    if let Some(next) = hint.checked_add(1) {
        if items.get(next).is_some_and(|candidate| Arc::ptr_eq(candidate, row)) {
            return Some(next);
        }
    }
    position(items, row)
}

fn replace_in(items: &mut Arc<Vec<Arc<RawRow>>>, old: &Arc<RawRow>, next: Arc<RawRow>, hint: usize) -> Option<usize> {
    let index = find_pos(items, old, hint)?;
    let slot = Arc::make_mut(items).get_mut(index)?;
    *slot = next;
    Some(index)
}

struct Slot {
    row: Arc<RawRow>,
    hash: String,
    pos: usize,
}

pub(crate) struct StoreCore {
    pub id: u64,
    pub collection: String,
    pub kind: LiveQueryKind,
    pub needs_publish: bool,
    items: RawItems,
    slots: HashMap<String, Slot>,
    digest: Option<String>,
    torn: bool,
    total: Option<i64>,
    aggregates: Option<Arc<Vec<Value>>>,
    agg_pending: bool,
    agg_text: String,
    agg_seen: String,
    status: LiveStatus,
    error: Option<SdkError>,
    at: Option<Arc<LiveWatermark>>,
    position: Option<Arc<LiveWatermark>>,
    server_cell: Option<Arc<ItemsCell<Value>>>,
    closed: bool,
    snapshot: Arc<LiveSnapshot<Value>>,
    sinks: Vec<Box<dyn SnapshotSink>>,
}

impl StoreCore {
    pub fn new(id: u64, collection: String, kind: LiveQueryKind) -> Self {
        Self {
            id,
            collection,
            kind,
            needs_publish: false,
            items: Arc::new(Vec::new()),
            slots: HashMap::new(),
            digest: None,
            torn: false,
            total: None,
            aggregates: None,
            agg_pending: false,
            agg_text: String::new(),
            agg_seen: String::new(),
            status: LiveStatus::Connecting,
            error: None,
            at: None,
            position: None,
            server_cell: None,
            closed: false,
            snapshot: Arc::new(LiveSnapshot::empty(LiveStatus::Connecting)),
            sinks: Vec::new(),
        }
    }

    pub fn attach(&mut self, sink: Box<dyn SnapshotSink>) {
        sink.publish(&self.snapshot);
        self.sinks.retain(|s| !s.is_detached());
        self.sinks.push(sink);
    }

    pub fn status(&self) -> LiveStatus {
        self.status
    }

    pub fn has_snapshot(&self) -> bool {
        self.digest.is_some()
    }

    pub fn position(&self) -> Option<&Arc<LiveWatermark>> {
        self.position.as_ref()
    }

    pub fn is_healthy(&self) -> bool {
        self.status != LiveStatus::Error && !self.closed && self.digest.is_some() && self.position.is_some()
    }

    pub fn set_position(&mut self, position: &Arc<LiveWatermark>) -> bool {
        let changed = !self.position.as_ref().is_some_and(|current| Arc::ptr_eq(current, position) || **current == **position);
        self.position = Some(position.clone());
        changed
    }

    pub fn set_status(&mut self, status: LiveStatus, error: Option<SdkError>) {
        if !self.closed {
            self.status = status;
            self.error = error;
        }
    }

    pub fn invalidate(&mut self) {
        self.digest = None;
    }

    pub fn reject_delta(&mut self) {
        self.torn = true;
        self.invalidate();
        self.slots.clear();
        self.items = self.server_cell.as_ref().map(|cell| cell.items.clone()).unwrap_or_default();
        self.total = self.snapshot.total;
        self.at.clone_from(&self.snapshot.at);
        self.agg_pending = false;
    }

    fn hash_of(&self, id: &str) -> &str {
        self.slots.get(id).map_or("", |slot| slot.hash.as_str())
    }

    pub fn resume_entry(&self) -> Option<(String, HashMap<String, String>)> {
        let digest = self.digest.clone()?;
        let mut rows = HashMap::with_capacity(self.items.len());
        for row in self.items.iter() {
            if let Some(slot) = self.slots.get(&row.id) {
                rows.insert(row.id.clone(), slot.hash.clone());
            }
        }
        Some((digest, rows))
    }

    pub fn compute_digest(&self) -> String {
        let rows = self.items.iter().map(|row| (row.id.as_str(), self.hash_of(&row.id)));
        digest_text(&digest_rows(self.total, self.items.len(), rows))
    }

    fn resync(&mut self) -> DeltaOutcome {
        self.digest = None;
        DeltaOutcome::Resync
    }

    pub fn apply_delta(&mut self, delta: Option<WireDelta<'_>>, at: &Arc<LiveWatermark>) -> DeltaOutcome {
        if self.closed {
            return DeltaOutcome::Applied;
        }
        let Some(delta) = delta else {
            return self.resync();
        };
        let mut previous = HashMap::new();
        if delta.is_reset() {
            previous = std::mem::take(&mut self.slots);
            self.items = Arc::new(Vec::with_capacity(previous.len()));
            self.total = None;
        }
        let digest = delta.digest().map(std::borrow::Cow::into_owned);
        let total = delta.total();
        let WireDelta { rm, put, chg, mv, agg, .. } = delta;
        if !self.remove(rm) || !self.change(chg) || !self.put(put, &previous) || !self.move_rows(mv) {
            self.torn = true;
            return self.resync();
        }
        self.torn = false;
        if let Some(total) = total {
            self.total = total;
        }
        if let Some(raw) = agg {
            self.agg_text.clear();
            self.agg_text.push_str(raw);
            self.agg_pending = true;
        }
        match digest {
            Some(digest) => self.digest = Some(digest),
            None => {
                if self.digest.is_none() {
                    self.digest = Some(String::new());
                }
            }
        }
        self.at = Some(at.clone());
        DeltaOutcome::Applied
    }

    fn reindex_range(&mut self, start: usize, end: usize) {
        let slice = self.items.get(start..end.min(self.items.len())).unwrap_or_default();
        for (offset, row) in slice.iter().enumerate() {
            if let Some(slot) = self.slots.get_mut(&row.id) {
                slot.pos = start + offset;
            }
        }
    }

    fn remove(&mut self, ids: Option<Vec<Text<'_>>>) -> bool {
        let Some(ids) = ids else {
            return true;
        };
        if let [only] = ids.as_slice() {
            if let Some(slot) = self.slots.remove(only.as_str()) {
                if let Some(index) = find_pos(&self.items, &slot.row, slot.pos) {
                    Arc::make_mut(&mut self.items).remove(index);
                    if self.items.len().saturating_sub(index) <= 16 {
                        self.reindex_range(index, self.items.len());
                    }
                }
            }
            return true;
        }
        let mut gone: Vec<(usize, usize)> = Vec::with_capacity(ids.len());
        let mut min_pos = usize::MAX;
        for id in &ids {
            if let Some(slot) = self.slots.remove(id.as_str()) {
                min_pos = min_pos.min(slot.pos);
                gone.push((row_key(&slot.row), slot.pos));
            }
        }
        match gone.as_slice() {
            [] => {}
            &[(only, hint)] => {
                let index = if self.items.get(hint).is_some_and(|row| row_key(row) == only) {
                    Some(hint)
                } else {
                    self.items.iter().position(|row| row_key(row) == only)
                };
                if let Some(index) = index {
                    Arc::make_mut(&mut self.items).remove(index);
                    if self.items.len().saturating_sub(index) <= 16 {
                        self.reindex_range(index, self.items.len());
                    }
                }
            }
            _ => {
                let set: HashSet<usize> = gone.into_iter().map(|(key, _)| key).collect();
                Arc::make_mut(&mut self.items).retain(|row| !set.contains(&row_key(row)));
                let start = min_pos.min(self.items.len());
                if self.items.len().saturating_sub(start) <= 16 {
                    self.reindex_range(start, self.items.len());
                }
            }
        }
        true
    }

    fn change(&mut self, changes: Option<Vec<WireChange<'_>>>) -> bool {
        let Some(changes) = changes else {
            return true;
        };
        for WireChange(id, hash, ops) in changes {
            let Some(slot) = self.slots.get_mut(id.as_str()) else {
                return false;
            };
            let mut next = RawRow::clone(&slot.row);
            let fields = RowFields { created_at: &mut next.created_at, updated_at: &mut next.updated_at, data: &mut next.data };
            if !apply_field_ops(fields, ops) {
                return false;
            }
            let next = Arc::new(next);
            let old = std::mem::replace(&mut slot.row, next.clone());
            slot.hash.clear();
            slot.hash.push_str(hash.as_str());
            let Some(index) = replace_in(&mut self.items, &old, next, slot.pos) else {
                return false;
            };
            slot.pos = index;
        }
        true
    }

    fn put(&mut self, rows: Option<Vec<WireRow<'_>>>, previous: &HashMap<String, Slot>) -> bool {
        let Some(rows) = rows else {
            return true;
        };
        for row in rows {
            let id = row.id.as_str();
            if id.is_empty() {
                return false;
            }
            let known = self.slots.get(id).or_else(|| previous.get(id));
            let next = match known.filter(|slot| slot.hash == row.h.as_str()) {
                Some(slot) => slot.row.clone(),
                None => {
                    let Some(data) = row.data() else {
                        return false;
                    };
                    Arc::new(LiveRow {
                        id: id.to_owned(),
                        created_at: row.created_at.clone(),
                        updated_at: row.updated_at.clone(),
                        data,
                        pending: false,
                    })
                }
            };
            match self.slots.get_mut(id) {
                Some(slot) => {
                    let old = std::mem::replace(&mut slot.row, next.clone());
                    slot.hash.clear();
                    slot.hash.push_str(row.h.as_str());
                    if !Arc::ptr_eq(&old, &next) {
                        let Some(index) = replace_in(&mut self.items, &old, next, slot.pos) else {
                            return false;
                        };
                        slot.pos = index;
                    }
                }
                None => {
                    let items = Arc::make_mut(&mut self.items);
                    let pos = items.len();
                    items.push(next.clone());
                    self.slots.insert(id.to_owned(), Slot { row: next, hash: row.h.0.into_owned(), pos });
                }
            }
        }
        true
    }

    fn move_rows(&mut self, moves: Option<Vec<WireMove<'_>>>) -> bool {
        let Some(moves) = moves else {
            return true;
        };
        for WireMove(id, after) in moves {
            let Some((row, row_hint)) = self.slots.get(id.as_str()).map(|slot| (slot.row.clone(), slot.pos)) else {
                return false;
            };
            let anchor = match &after {
                None => None,
                Some(after) => match self.slots.get(after.as_str()) {
                    Some(slot) => Some((slot.row.clone(), slot.pos)),
                    None => return false,
                },
            };
            let Some(from) = find_pos(&self.items, &row, row_hint) else {
                return false;
            };
            let target = match &anchor {
                None => 0,
                Some((anchor_row, anchor_hint)) => {
                    if Arc::ptr_eq(&row, anchor_row) {
                        return false;
                    }
                    let Some(anchor_pos) = find_pos(&self.items, anchor_row, *anchor_hint) else {
                        return false;
                    };
                    if from < anchor_pos { anchor_pos } else { anchor_pos + 1 }
                }
            };
            if from != target {
                let items = Arc::make_mut(&mut self.items);
                if from < target {
                    if let Some(slice) = items.get_mut(from..=target) {
                        slice.rotate_left(1);
                    }
                } else if let Some(slice) = items.get_mut(target..=from) {
                    slice.rotate_right(1);
                }
                let (lo, hi) = if from < target { (from, target) } else { (target, from) };
                if hi - lo <= 16 {
                    self.reindex_range(lo, hi + 1);
                } else if let Some(slot) = self.slots.get_mut(id.as_str()) {
                    slot.pos = target;
                }
            } else if let Some(slot) = self.slots.get_mut(id.as_str()) {
                slot.pos = from;
            }
        }
        true
    }

    fn materialize_aggregates(&mut self) {
        if !std::mem::take(&mut self.agg_pending) {
            return;
        }
        if self.aggregates.is_some() && self.agg_text == self.agg_seen {
            return;
        }
        let rows: Vec<Value> = serde_json::from_str::<Vec<Value>>(&self.agg_text).unwrap_or_default().into_iter().filter(Value::is_object).collect();
        if !matches!(&self.aggregates, Some(previous) if previous.as_slice() == rows.as_slice()) {
            self.aggregates = Some(Arc::new(rows));
        }
        std::mem::swap(&mut self.agg_text, &mut self.agg_seen);
    }

    fn server_cell(&self, previous: &Arc<ItemsCell<Value>>) -> Arc<ItemsCell<Value>> {
        if Arc::ptr_eq(&self.items, &previous.items) {
            return previous.clone();
        }
        if let Some(cell) = &self.server_cell {
            if Arc::ptr_eq(&self.items, &cell.items) {
                return cell.clone();
            }
        }
        if same_items(&self.items, &previous.items) {
            return previous.clone();
        }
        Arc::new(ItemsCell::shared(self.items.clone()))
    }

    pub fn publish(&mut self) {
        if self.closed {
            return;
        }
        self.needs_publish = false;
        self.materialize_aggregates();
        let previous = self.snapshot.clone();
        let cell = if self.torn {
            previous.cell.clone()
        } else {
            let server = self.server_cell(&previous.cell);
            self.server_cell = Some(server.clone());
            server
        };
        let total = if self.torn { previous.total } else { self.total };
        let unchanged = Arc::ptr_eq(&cell, &previous.cell)
            && total == previous.total
            && opt_ptr_eq(&self.aggregates, &previous.aggregate_rows)
            && self.status == previous.status
            && self.error == previous.error
            && opt_ptr_eq(&self.at, &previous.at);
        if unchanged {
            return;
        }
        self.snapshot = Arc::new(LiveSnapshot {
            cell,
            total,
            aggregate_rows: self.aggregates.clone(),
            status: self.status,
            error: self.error.clone(),
            at: self.at.clone(),
            pending: false,
        });
        self.sinks.retain(|sink| !sink.is_detached());
        for sink in &self.sinks {
            sink.publish(&self.snapshot);
        }
    }

    pub fn mark_closed(&mut self, error: Option<SdkError>) {
        if self.closed {
            return;
        }
        self.set_status(LiveStatus::Closed, error);
        self.publish();
        self.closed = true;
        self.sinks.clear();
    }
}

fn opt_ptr_eq<T>(left: &Option<Arc<T>>, right: &Option<Arc<T>>) -> bool {
    match (left, right) {
        (None, None) => true,
        (Some(a), Some(b)) => Arc::ptr_eq(a, b),
        _ => false,
    }
}
