use serde::{Deserialize, Serialize};
use serde_json::{json, Map, Value};
use std::collections::{BTreeMap, HashMap};
use std::time::Duration;
use terrascale_sdk::{
    CachedLiveQuery, ClientOptions, Filter, InsertPosition, LiveCacheOptions, LiveInsertOptions, LiveMutation,
    LiveQueryCache, LiveQueryOptions, LiveSessionOptions, LiveStatus, RetainGuard, StoredDocument, TerraScaleClient,
};
use tokio::net::TcpListener;
use tokio::runtime::Runtime;

use crate::mock::{self, Server};

pub const WAIT: Duration = Duration::from_millis(800);

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct HostReply {
    pub ok: bool,
    pub optimistic: bool,
    pub ack: bool,
    pub rejected: bool,
    pub settled: bool,
    pub closed: bool,
    pub live: bool,
    pub cache_size: usize,
    pub pool_count: usize,
    pub guard_count: usize,
    pub slot_ids: Vec<String>,
    pub pending_ids: Vec<String>,
    pub server_ids: Vec<String>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub enum HostAction {
    Acquire { slot: u8 },
    Retain { slot: u8 },
    Release { slot: u8 },
    CloseQuery { slot: u8 },
    ServerPut { id: String, title: String },
    ServerRemove { id: String },
    MutateInsert { id: String, title: String },
    MutateReject { id: String, title: String },
    Confirm { id: String },
    Reconnect,
}

pub type Mutation = LiveMutation<StoredDocument<Value>>;

pub struct App {
    pub runtime: Option<Runtime>,
    pub server: Server,
    pub cache: LiveQueryCache,
    pub handles: HashMap<u8, CachedLiveQuery<Value>>,
    pub guards: Vec<(u8, RetainGuard)>,
    pub mutations: HashMap<String, Mutation>,
    pub pending_order: Vec<String>,
}

pub fn slot_options(slot: u8) -> LiveQueryOptions {
    match slot {
        1 => LiveQueryOptions { limit: Some(2), ..LiveQueryOptions::default() },
        2 => LiveQueryOptions { filter: Some(Filter::eq("n", json!(1))), ..LiveQueryOptions::default() },
        _ => LiveQueryOptions::default(),
    }
}

impl App {
    pub fn open(bug: bool) -> Result<App, String> {
        let runtime = tokio::runtime::Builder::new_current_thread()
            .enable_all()
            .build()
            .map_err(|e| format!("runtime: {e}"))?;
        let (server, cache) = runtime.block_on(async move {
            let listener = TcpListener::bind("127.0.0.1:0").await.map_err(|e| format!("bind: {e}"))?;
            let addr = listener.local_addr().map_err(|e| format!("addr: {e}"))?;
            let server = mock::new_server(bug);
            tokio::spawn(mock::serve(listener, server.clone()));
            let url = format!("http://{addr}");
            let client = TerraScaleClient::new(ClientOptions::new(url)).map_err(|e| format!("client: {e}"))?;
            let session = LiveSessionOptions {
                debounce: Duration::ZERO,
                reconnect_delay: Duration::from_millis(10),
                max_reconnect_delay: Duration::from_millis(50),
                max_reconnect_attempts: None,
                idle_timeout: None,
                verify_digests: false,
                settle_timeout: Duration::from_secs(60),
                ..LiveSessionOptions::default()
            };
            let options = LiveCacheOptions {
                session,
                grace: Duration::from_secs(3600),
                max_queries_per_session: 16,
            };
            Ok::<(Server, LiveQueryCache), String>((server, LiveQueryCache::new(client.db("main"), options)))
        })?;
        Ok(App {
            runtime: Some(runtime),
            server,
            cache,
            handles: HashMap::new(),
            guards: Vec::new(),
            mutations: HashMap::new(),
            pending_order: Vec::new(),
        })
    }

    pub fn close(&mut self) {
        self.cache.close();
        if let Some(runtime) = self.runtime.take() {
            runtime.shutdown_background();
        }
    }

    fn runtime(&self) -> Result<&Runtime, String> {
        self.runtime.as_ref().ok_or_else(|| "runtime closed".to_owned())
    }

    pub fn guard_count(&self, slot: u8) -> usize {
        self.guards.iter().filter(|(s, _)| *s == slot).count()
    }

    pub fn slot_closed(&self, slot: u8) -> bool {
        self.handles.get(&slot).is_some_and(|cached| cached.query().is_closed())
    }

    pub fn slot_status(&self, slot: u8) -> Option<LiveStatus> {
        self.handles.get(&slot).map(|cached| cached.query().status())
    }

    pub fn slot_ids(&self, slot: u8) -> Vec<String> {
        let Some(cached) = self.handles.get(&slot) else {
            return Vec::new();
        };
        let mut ids: Vec<String> = cached.query().get().items().iter().map(|row| row.id.clone()).collect();
        ids.sort();
        ids
    }

    pub fn slot_pending_ids(&self, slot: u8) -> Vec<String> {
        let Some(cached) = self.handles.get(&slot) else {
            return Vec::new();
        };
        let mut ids: Vec<String> = cached
            .query()
            .get()
            .items()
            .iter()
            .filter(|row| row.pending)
            .map(|row| row.id.clone())
            .collect();
        ids.sort();
        ids
    }

    pub fn slot_pending(&self, slot: u8) -> bool {
        self.handles.get(&slot).is_some_and(|cached| cached.query().get().pending)
    }

    fn expected_ids(&self, slot: u8) -> Vec<String> {
        let mut ids = mock::server_ids(&self.server);
        if slot == 0 {
            for id in &self.pending_order {
                if !ids.contains(id) {
                    ids.push(id.clone());
                }
            }
        }
        ids.sort();
        ids
    }

    fn wait_views(&self, min_frame: i64) -> bool {
        let Ok(runtime) = self.runtime() else {
            return false;
        };
        runtime.block_on(async {
            tokio::time::timeout(WAIT, async {
                for (&slot, cached) in &self.handles {
                    let mut query = cached.query().clone();
                    if query.is_closed() {
                        continue;
                    }
                    let want = self.expected_ids(slot);
                    query.wait_for(|snap| {
                        if snap.status != LiveStatus::Live || snap.at.as_ref().is_none_or(|at| at.s < min_frame) {
                            return false;
                        }
                        let mut ids: Vec<_> = snap.items().iter().map(|row| &row.id).collect();
                        ids.sort();
                        ids.into_iter().eq(&want)
                    }).await?;
                }
                Some(())
            })
            .await
            .is_ok_and(|result| result.is_some())
        })
    }

    fn wait_not_contains(&self, slot: u8, id: &str) -> bool {
        let Ok(runtime) = self.runtime() else {
            return false;
        };
        let Some(cached) = self.handles.get(&slot) else {
            return false;
        };
        let mut query = cached.query().clone();
        let unwanted = id.to_owned();
        runtime
            .block_on(async move {
                tokio::time::timeout(WAIT, query.wait_for(|snap| {
                    snap.status == LiveStatus::Live && !snap.items().iter().any(|row| row.id == unwanted)
                }))
                .await
            })
            .is_ok_and(|result| result.is_some())
    }

    fn reply(&self, slot: Option<u8>) -> HostReply {
        HostReply {
            cache_size: self.cache.size(),
            pool_count: self.cache.pool_count(),
            guard_count: slot.map_or(0, |s| self.guard_count(s)),
            slot_ids: slot.map_or_else(Vec::new, |s| self.slot_ids(s)),
            pending_ids: slot.map_or_else(Vec::new, |s| self.slot_pending_ids(s)),
            server_ids: mock::server_ids(&self.server),
            ..HostReply::default()
        }
    }

    fn acquire(&mut self, slot: u8) -> HostReply {
        let cache = self.cache.clone();
        let options = slot_options(slot);
        let acquired = match self.runtime() {
            Ok(runtime) => runtime.block_on(async move { cache.acquire_query::<Value>("todos", &options) }),
            Err(_) => return self.reply(Some(slot)),
        };
        self.handles.insert(slot, acquired);
        let live = !self.slot_closed(slot) && self.wait_views(0);
        let mut reply = self.reply(Some(slot));
        reply.ok = live;
        reply.live = live;
        reply
    }

    fn retain(&mut self, slot: u8) -> HostReply {
        if let Some(cached) = self.handles.get(&slot).cloned() {
            let guard = match self.runtime() {
                Ok(runtime) => runtime.block_on(async move { cached.retain() }),
                Err(_) => cached.retain(),
            };
            self.guards.push((slot, guard));
        }
        let mut reply = self.reply(Some(slot));
        reply.ok = self.handles.contains_key(&slot);
        reply
    }

    fn release(&mut self, slot: u8) -> HostReply {
        let position = self.guards.iter().rposition(|(s, _)| *s == slot);
        if let Some(index) = position {
            let (_, guard) = self.guards.remove(index);
            match self.runtime() {
                Ok(runtime) => {
                    runtime.block_on(async move { guard.release() });
                }
                Err(_) => guard.release(),
            }
        }
        let mut reply = self.reply(Some(slot));
        reply.ok = true;
        reply
    }

    fn close_query(&mut self, slot: u8) -> HostReply {
        let next_frame = mock::lock(&self.server).frame_seq + 1;
        let closed = match (self.runtime(), self.handles.get(&slot).cloned()) {
            (Ok(runtime), Some(cached)) => runtime.block_on(async move {
                let query = cached.query().clone();
                query.close();
                query.is_closed()
            }),
            _ => false,
        };
        let mut reply = self.reply(Some(slot));
        reply.ok = closed && self.wait_views(next_frame);
        reply.closed = closed;
        reply
    }

    fn server_put(&mut self, id: &str, title: &str) -> HostReply {
        mock::put_doc(&self.server, id, json!({"title": title, "n": 1}));
        let frame = mock::lock(&self.server).frame_seq;
        let visible = self.wait_views(frame);
        let mut reply = self.reply(Some(0));
        reply.ok = visible;
        reply
    }

    fn server_remove(&mut self, id: &str) -> HostReply {
        mock::remove_doc(&self.server, id);
        let frame = mock::lock(&self.server).frame_seq;
        let gone = self.wait_views(frame);
        let mut reply = self.reply(Some(0));
        reply.ok = gone;
        reply
    }

    fn mutate_insert_track(&mut self, id: &str, title: &str) -> HostReply {
        let Some(cached) = self.handles.get(&0).cloned() else {
            return self.reply(Some(0));
        };
        let cache = self.cache.clone();
        let owned_id = id.to_owned();
        let owned_title = title.to_owned();
        let outcome = match self.runtime() {
            Ok(runtime) => runtime.block_on(async move {
                let target = cached.query().target();
                let mutation = cache.insert(
                    "todos",
                    &json!({"title": owned_title, "n": 7}),
                    LiveInsertOptions {
                        id: Some(owned_id.clone()),
                        into: vec![target],
                        at: InsertPosition::End,
                        request: None,
                    },
                );
                let optimistic =
                    cached.query().get().items().iter().any(|row| row.id == owned_id && row.pending);
                let ack = tokio::time::timeout(WAIT, mutation.written_raw())
                    .await
                    .ok()
                    .flatten()
                    .is_some_and(|r| r.is_ok());
                (mutation, optimistic, ack)
            }),
            Err(_) => return self.reply(Some(0)),
        };
        let (mutation, optimistic, ack) = outcome;
        if ack {
            self.mutations.insert(id.to_owned(), mutation);
            if !self.pending_order.contains(&id.to_owned()) {
                self.pending_order.push(id.to_owned());
            }
        }
        let mut refreshed = self.reply(Some(0));
        refreshed.optimistic = optimistic;
        refreshed.ack = ack;
        refreshed.ok = optimistic && ack;
        refreshed
    }

    fn mutate_reject(&mut self, id: &str, title: &str) -> HostReply {
        let Some(cached) = self.handles.get(&0).cloned() else {
            return self.reply(Some(0));
        };
        mock::set_reject_next(&self.server);
        let cache = self.cache.clone();
        let owned_id = id.to_owned();
        let owned_title = title.to_owned();
        let rejected = match self.runtime() {
            Ok(runtime) => runtime.block_on(async move {
                let target = cached.query().target();
                let mutation = cache.insert(
                    "todos",
                    &json!({"title": owned_title, "n": 9}),
                    LiveInsertOptions {
                        id: Some(owned_id),
                        into: vec![target],
                        at: InsertPosition::End,
                        request: None,
                    },
                );
                tokio::time::timeout(WAIT, mutation.written_raw())
                    .await
                    .ok()
                    .flatten()
                    .is_some_and(|r| r.is_err())
            }),
            Err(_) => false,
        };
        let rolled_back = self.wait_not_contains(0, id);
        let mut reply = self.reply(Some(0));
        reply.rejected = rejected;
        reply.ok = rejected && rolled_back;
        reply
    }

    fn confirm(&mut self, id: &str) -> HostReply {
        let confirmed = mock::confirm_doc(&self.server, id);
        let settled = match (self.runtime(), self.mutations.get(id)) {
            (Ok(runtime), Some(mutation)) => {
                let probe = mutation.clone();
                runtime.block_on(async move {
                    tokio::time::timeout(WAIT, probe.settled_raw()).await.ok().flatten().is_some_and(|r| r.is_ok())
                })
            }
            _ => false,
        };
        let frame = mock::lock(&self.server).frame_seq;
        let visible = self.wait_views(frame);
        let row_settled = visible && self.wait_row_settled(0, id);
        let mut reply = self.reply(Some(0));
        reply.ok = confirmed && visible;
        reply.settled = settled && row_settled;
        if confirmed {
            self.pending_order.retain(|pending| pending != id);
            self.mutations.remove(id);
        }
        reply
    }

    fn wait_reconnecting(&self, slot: u8, min_frame: i64) -> bool {
        let Ok(runtime) = self.runtime() else {
            return false;
        };
        let Some(cached) = self.handles.get(&slot) else {
            return false;
        };
        let mut query = cached.query().clone();
        runtime
            .block_on(async move {
                tokio::time::timeout(
                    WAIT,
                    query.wait_for(|snap| {
                        snap.status == LiveStatus::Reconnecting
                            || (snap.status == LiveStatus::Live
                                && snap.at.as_ref().is_some_and(|at| at.s >= min_frame))
                    }),
                )
                .await
            })
            .is_ok_and(|result| result.is_some())
    }

    fn wait_row_settled(&self, slot: u8, id: &str) -> bool {
        let Ok(runtime) = self.runtime() else {
            return false;
        };
        let Some(cached) = self.handles.get(&slot) else {
            return false;
        };
        let mut query = cached.query().clone();
        let wanted = id.to_owned();
        runtime
            .block_on(async move {
                tokio::time::timeout(WAIT, query.wait_for(|snap| {
                    snap.status == LiveStatus::Live
                        && snap.items().iter().any(|row| row.id == wanted && !row.pending)
                }))
                .await
            })
            .is_ok_and(|result| result.is_some())
    }

    fn reconnect(&mut self) -> HostReply {
        let primary = [0u8, 1, 2].into_iter().find(|slot| self.handles.contains_key(slot) && !self.slot_closed(*slot));
        let next_frame = mock::lock(&self.server).frame_seq + 1;
        mock::kick_all(&self.server);
        let mut reply = self.reply(primary);
        if let Some(slot) = primary {
            let dropped = self.wait_reconnecting(slot, next_frame);
            let live = dropped && self.wait_views(next_frame);
            reply.ok = live;
            reply.live = live;
            reply.slot_ids = self.slot_ids(slot);
            reply.pending_ids = self.slot_pending_ids(slot);
        }
        reply.server_ids = mock::server_ids(&self.server);
        reply
    }

    pub fn apply(&mut self, action: HostAction) -> HostReply {
        match action {
            HostAction::Acquire { slot } => self.acquire(slot),
            HostAction::Retain { slot } => self.retain(slot),
            HostAction::Release { slot } => self.release(slot),
            HostAction::CloseQuery { slot } => self.close_query(slot),
            HostAction::ServerPut { id, title } => self.server_put(&id, &title),
            HostAction::ServerRemove { id } => self.server_remove(&id),
            HostAction::MutateInsert { id, title } => self.mutate_insert_track(&id, &title),
            HostAction::MutateReject { id, title } => self.mutate_reject(&id, &title),
            HostAction::Confirm { id } => self.confirm(&id),
            HostAction::Reconnect => self.reconnect(),
        }
    }

    pub fn snapshot(&self) -> BTreeMap<String, Value> {
        let mut slots = Map::new();
        for slot in [0u8, 1, 2] {
            if self.handles.contains_key(&slot) {
                slots.insert(
                    slot.to_string(),
                    json!({
                        "closed": self.slot_closed(slot),
                        "ids": self.slot_ids(slot),
                        "pending": self.slot_pending(slot),
                        "pendingIds": self.slot_pending_ids(slot),
                        "status": format!("{:?}", self.slot_status(slot)),
                    }),
                );
            }
        }
        let mut guards = Map::new();
        for slot in [0u8, 1, 2] {
            guards.insert(slot.to_string(), json!(self.guard_count(slot)));
        }
        let mut out = BTreeMap::new();
        out.insert("cacheSize".to_owned(), json!(self.cache.size()));
        out.insert("poolCount".to_owned(), json!(self.cache.pool_count()));
        out.insert("serverIds".to_owned(), json!(mock::server_ids(&self.server)));
        out.insert("pendingIds".to_owned(), json!(self.pending_order));
        out.insert("slots".to_owned(), Value::Object(slots));
        out.insert("guards".to_owned(), Value::Object(guards));
        out
    }
}
