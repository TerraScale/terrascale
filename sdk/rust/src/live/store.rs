use serde_json::Value;
use std::collections::{HashMap, HashSet};
use std::sync::{Arc, OnceLock};

use super::wire::{apply_wire_ops, digest_rows, digest_text, LiveWatermark, OneOrMany, RowFields, WireChange, WireDelta, WireMove, WireRow};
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
    pub at_dirty: bool,
    slots: Vec<Slot>,
    free: Vec<usize>,
    order: Vec<usize>,
    by_id: HashMap<String, usize>,
    items_dirty: bool,
    digest: Option<String>,
    torn: bool,
    total: Option<i64>,
    aggregates: Option<Arc<Vec<Value>>>,
    agg_pending: bool,
    agg_raw: Vec<u8>,
    agg_seen: Vec<u8>,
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
            at_dirty: false,
            slots: Vec::new(),
            free: Vec::new(),
            order: Vec::new(),
            by_id: HashMap::new(),
            items_dirty: false,
            digest: None,
            torn: false,
            total: None,
            aggregates: None,
            agg_pending: false,
            agg_raw: Vec::new(),
            agg_seen: Vec::new(),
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
        self.status != LiveStatus::Error && !self.closed && self.digest.is_some() && (self.position.is_some() || self.at_dirty)
    }

    pub fn set_position(&mut self, position: &Arc<LiveWatermark>) -> bool {
        self.at_dirty = false;
        let changed = !self.position.as_ref().is_some_and(|current| Arc::ptr_eq(current, position) || **current == **position);
        self.position = Some(position.clone());
        changed
    }

    pub fn set_at_and_position(&mut self, watermark: &Arc<LiveWatermark>) {
        if self.at_dirty {
            self.at = Some(watermark.clone());
            self.position = Some(watermark.clone());
            self.at_dirty = false;
        }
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
        self.free.clear();
        self.order.clear();
        self.by_id.clear();
        self.items_dirty = false;
        self.at_dirty = false;
        self.total = self.snapshot.total;
        self.at.clone_from(&self.snapshot.at);
        self.agg_pending = false;
    }

    pub fn resume_entry(&self) -> Option<(String, HashMap<String, String>)> {
        let digest = self.digest.clone()?;
        let mut rows = HashMap::with_capacity(self.order.len());
        for &slot_idx in &self.order {
            if let Some(slot) = self.slots.get(slot_idx) {
                rows.insert(slot.row.id.clone(), slot.hash.clone());
            }
        }
        Some((digest, rows))
    }

    pub fn compute_digest(&self) -> String {
        let rows = self.order.iter().filter_map(|&slot_idx| self.slots.get(slot_idx).map(|slot| (slot.row.id.as_str(), slot.hash.as_str())));
        digest_text(&digest_rows(self.total, self.order.len(), rows))
    }

    fn resync(&mut self) -> DeltaOutcome {
        self.digest = None;
        DeltaOutcome::Resync
    }

    pub fn apply_agg_fast(&mut self, reset: bool, agg_raw: &str, at: Option<&Arc<LiveWatermark>>) -> DeltaOutcome {
        if self.closed {
            return DeltaOutcome::Applied;
        }
        if reset {
            self.slots.clear();
            self.free.clear();
            self.order.clear();
            self.by_id.clear();
            self.total = None;
            self.items_dirty = true;
        }
        self.torn = false;
        self.agg_raw.clear();
        self.agg_raw.extend_from_slice(agg_raw.as_bytes());
        self.agg_pending = true;
        if self.digest.is_none() {
            self.digest = Some(String::new());
        }
        match at {
            Some(wm) => {
                self.at = Some(wm.clone());
                self.at_dirty = false;
            }
            None => self.at_dirty = true,
        }
        DeltaOutcome::Applied
    }

    #[cfg(test)]
    pub fn apply_delta(&mut self, delta: Option<WireDelta<'_>>, at: &Arc<LiveWatermark>) -> DeltaOutcome {
        self.apply_delta_opt(delta, Some(at))
    }

    pub fn apply_delta_opt(&mut self, delta: Option<WireDelta<'_>>, at: Option<&Arc<LiveWatermark>>) -> DeltaOutcome {
        if self.closed {
            return DeltaOutcome::Applied;
        }
        let Some(delta) = delta else {
            return self.resync();
        };
        let mut prev_slots: Vec<Slot> = Vec::new();
        let mut prev_by_id: HashMap<String, usize> = HashMap::new();
        let is_reset = delta.is_reset();
        if is_reset {
            prev_slots = std::mem::take(&mut self.slots);
            prev_by_id = std::mem::take(&mut self.by_id);
            self.free.clear();
            self.order.clear();
            self.total = None;
            self.items_dirty = true;
        }
        let digest = delta.digest().map(std::borrow::Cow::into_owned);
        let total = delta.total();
        let WireDelta { rm, put, chg, mv, agg, .. } = delta;
        if !self.remove(rm) || !self.change(chg) || !self.put(put, &prev_slots, &prev_by_id) || !self.move_rows(mv) {
            self.torn = true;
            return self.resync();
        }
        self.torn = false;
        if let Some(total) = total {
            self.total = total;
        }
        if let Some(raw) = agg {
            self.agg_raw.clear();
            self.agg_raw.extend_from_slice(raw.as_bytes());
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
        match at {
            Some(wm) => {
                self.at = Some(wm.clone());
                self.at_dirty = false;
            }
            None => self.at_dirty = true,
        }
        DeltaOutcome::Applied
    }

    fn reindex_range(&mut self, start: usize, end: usize) {
        let slice = self.order.get(start..end.min(self.order.len())).unwrap_or_default();
        for (offset, &slot_idx) in slice.iter().enumerate() {
            if let Some(slot) = self.slots.get_mut(slot_idx) {
                slot.pos = start + offset;
            }
        }
    }

    fn remove_one(&mut self, id: &str) {
        let Some(slot_idx) = self.by_id.remove(id) else {
            return;
        };
        let Some(pos) = self.slots.get(slot_idx).map(|s| s.pos) else {
            return;
        };
        if pos < self.order.len() {
            self.order.remove(pos);
            self.reindex_range(pos, self.order.len());
        }
        if let Some(slot) = self.slots.get_mut(slot_idx) {
            slot.pos = usize::MAX;
            slot.hash.clear();
        }
        self.free.push(slot_idx);
        self.items_dirty = true;
    }

    fn remove(&mut self, ids: Option<OneOrMany<Text<'_>>>) -> bool {
        let Some(ids) = ids else {
            return true;
        };
        match ids {
            OneOrMany::One(id) => self.remove_one(id.as_str()),
            OneOrMany::Many(items) => {
                if let [only] = items.as_slice() {
                    self.remove_one(only.as_str());
                    return true;
                }
                let mut gone: HashSet<usize> = HashSet::with_capacity(items.len());
                let mut min_pos = usize::MAX;
                for id in &items {
                    if let Some(slot_idx) = self.by_id.remove(id.as_str()) {
                        if let Some(slot) = self.slots.get_mut(slot_idx) {
                            min_pos = min_pos.min(slot.pos);
                            slot.pos = usize::MAX;
                            slot.hash.clear();
                        }
                        self.free.push(slot_idx);
                        gone.insert(slot_idx);
                    }
                }
                if !gone.is_empty() {
                    self.order.retain(|slot_idx| !gone.contains(slot_idx));
                    let start = min_pos.min(self.order.len());
                    self.reindex_range(start, self.order.len());
                    self.items_dirty = true;
                }
            }
        }
        true
    }

    fn change_one(&mut self, chg: WireChange<'_>) -> bool {
        let WireChange(id, hash, ops) = chg;
        let Some(&slot_idx) = self.by_id.get(id.as_str()) else {
            return false;
        };
        let Some(slot) = self.slots.get_mut(slot_idx) else {
            return false;
        };
        let row = Arc::make_mut(&mut slot.row);
        let fields = RowFields { created_at: &mut row.created_at, updated_at: &mut row.updated_at, data: &mut row.data };
        if !apply_wire_ops(fields, ops) {
            return false;
        }
        slot.hash.clear();
        slot.hash.push_str(hash.as_str());
        self.items_dirty = true;
        true
    }

    fn change(&mut self, changes: Option<OneOrMany<WireChange<'_>>>) -> bool {
        let Some(changes) = changes else {
            return true;
        };
        match changes {
            OneOrMany::One(chg) => self.change_one(chg),
            OneOrMany::Many(items) => items.into_iter().all(|chg| self.change_one(chg)),
        }
    }

    fn put_one(&mut self, row: WireRow<'_>, prev_slots: &[Slot], prev_by_id: &HashMap<String, usize>) -> bool {
        let id = row.id.as_str();
        if id.is_empty() {
            return false;
        }
        let existing_idx = self.by_id.get(id).copied();
        let known = existing_idx
            .and_then(|idx| self.slots.get(idx))
            .or_else(|| prev_by_id.get(id).and_then(|&idx| prev_slots.get(idx)));
        let next = match known.filter(|slot| slot.hash == row.h.as_str()) {
            Some(slot) => slot.row.clone(),
            None => {
                let Some(data) = row.data() else {
                    return false;
                };
                Arc::new(LiveRow {
                    id: id.to_owned(),
                    created_at: row.created_at,
                    updated_at: row.updated_at,
                    data,
                    pending: false,
                })
            }
        };
        match existing_idx.and_then(|idx| self.slots.get_mut(idx)) {
            Some(slot) => {
                if !Arc::ptr_eq(&slot.row, &next) {
                    slot.row = next;
                    self.items_dirty = true;
                }
                slot.hash.clear();
                slot.hash.push_str(row.h.as_str());
            }
            None => {
                let pos = self.order.len();
                let new_slot = Slot { row: next, hash: row.h.0.into_owned(), pos };
                let slot_idx = match self.free.pop() {
                    Some(idx) => {
                        if let Some(slot) = self.slots.get_mut(idx) {
                            *slot = new_slot;
                        }
                        idx
                    }
                    None => {
                        let idx = self.slots.len();
                        self.slots.push(new_slot);
                        idx
                    }
                };
                self.order.push(slot_idx);
                self.by_id.insert(id.to_owned(), slot_idx);
                self.items_dirty = true;
            }
        }
        true
    }

    fn put(&mut self, rows: Option<OneOrMany<WireRow<'_>>>, prev_slots: &[Slot], prev_by_id: &HashMap<String, usize>) -> bool {
        let Some(rows) = rows else {
            return true;
        };
        match rows {
            OneOrMany::One(row) => self.put_one(row, prev_slots, prev_by_id),
            OneOrMany::Many(items) => items.into_iter().all(|row| self.put_one(row, prev_slots, prev_by_id)),
        }
    }

    fn move_one(&mut self, mv: WireMove<'_>) -> bool {
        let WireMove(id, after) = mv;
        let Some(&row_idx) = self.by_id.get(id.as_str()) else {
            return false;
        };
        let Some(from) = self.slots.get(row_idx).map(|s| s.pos) else {
            return false;
        };
        let target = match &after {
            None => 0,
            Some(after) => {
                let Some(&anchor_idx) = self.by_id.get(after.as_str()) else {
                    return false;
                };
                if anchor_idx == row_idx {
                    return false;
                }
                let Some(anchor_pos) = self.slots.get(anchor_idx).map(|s| s.pos) else {
                    return false;
                };
                if from < anchor_pos { anchor_pos } else { anchor_pos + 1 }
            }
        };
        if from != target {
            if from < target {
                if let Some(slice) = self.order.get_mut(from..=target) {
                    slice.rotate_left(1);
                }
                self.reindex_range(from, target + 1);
            } else {
                if let Some(slice) = self.order.get_mut(target..=from) {
                    slice.rotate_right(1);
                }
                self.reindex_range(target, from + 1);
            }
            self.items_dirty = true;
        }
        true
    }

    fn move_rows(&mut self, moves: Option<OneOrMany<WireMove<'_>>>) -> bool {
        let Some(moves) = moves else {
            return true;
        };
        match moves {
            OneOrMany::One(mv) => self.move_one(mv),
            OneOrMany::Many(items) => items.into_iter().all(|mv| self.move_one(mv)),
        }
    }

    fn materialize_aggregates(&mut self) {
        if !std::mem::take(&mut self.agg_pending) {
            return;
        }
        if self.aggregates.is_some() && self.agg_raw == self.agg_seen {
            return;
        }
        let rows: Vec<Value> = serde_json::from_slice::<Vec<Value>>(&self.agg_raw).unwrap_or_default().into_iter().filter(Value::is_object).collect();
        if !matches!(&self.aggregates, Some(previous) if previous.as_slice() == rows.as_slice()) {
            self.aggregates = Some(Arc::new(rows));
        }
        std::mem::swap(&mut self.agg_raw, &mut self.agg_seen);
    }

    fn server_cell(&mut self, previous: &Arc<ItemsCell<Value>>) -> Arc<ItemsCell<Value>> {
        if !self.items_dirty {
            return self.server_cell.clone().unwrap_or_else(|| previous.clone());
        }
        self.items_dirty = false;
        let mut items = Vec::with_capacity(self.order.len());
        for &slot_idx in &self.order {
            if let Some(slot) = self.slots.get(slot_idx) {
                items.push(slot.row.clone());
            }
        }
        if same_items(&items, &previous.items) {
            return previous.clone();
        }
        Arc::new(ItemsCell::new(items))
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
