use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::{BTreeMap, BTreeSet};
use tear_host::{expect_eq, Choice, Failure, Host, HostCtx, Hosts, Sent, Test, TestInfo, World};

use crate::app::{App, HostAction, HostReply};

pub const BUG: &str = "stale-delta";

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub enum TestAction {
    Acquire { slot: u8 },
    Retain { slot: u8 },
    Release { slot: u8 },
    CloseQuery { slot: u8 },
    ServerPut,
    ServerRemove { id: String },
    MutateInsert,
    MutateReject,
    Confirm { id: String },
    Reconnect,
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize)]
pub struct ModelState {
    pub acquired: BTreeSet<u8>,
    pub closed: BTreeSet<u8>,
    pub guards: BTreeMap<u8, usize>,
    pub server_ids: BTreeSet<String>,
    pub pending: Vec<String>,
    pub next_put: u64,
    pub next_mut: u64,
    pub next_reject: u64,
    pub last_put: Option<String>,
    pub last_mut: Option<String>,
    pub last_reject: Option<String>,
}

impl ModelState {
    fn slot_open(&self, slot: u8) -> bool {
        self.acquired.contains(&slot) && !self.closed.contains(&slot)
    }

    fn guard_count(&self, slot: u8) -> usize {
        self.guards.get(&slot).copied().unwrap_or(0)
    }

    fn expected_ids(&self, slot: u8) -> Vec<String> {
        let mut ids: Vec<String> = self.server_ids.iter().cloned().collect();
        if slot == 0 {
            for id in &self.pending {
                if !ids.contains(id) {
                    ids.push(id.clone());
                }
            }
        }
        ids.sort();
        ids
    }
}

pub struct LiveHost;

impl Host for LiveHost {
    type App = App;
    type Action = HostAction;
    type Reply = HostReply;
    type Snap = BTreeMap<String, Value>;

    fn open(&self, ctx: &HostCtx) -> Result<App, Failure> {
        App::open(ctx.bug.as_deref() == Some(BUG)).map_err(|e| Failure::assert("open", e))
    }

    fn act(&self, app: &mut App, action: HostAction, _ctx: &HostCtx) -> Result<HostReply, Failure> {
        Ok(app.apply(action))
    }

    fn observe(&self, app: &App, _ctx: &HostCtx) -> Option<BTreeMap<String, Value>> {
        Some(app.snapshot())
    }

    fn close(&self, mut app: App, _ctx: &HostCtx) {
        app.close();
    }
}

pub struct LiveTest;

fn assert_true(name: &'static str, condition: bool, message: String) -> Result<(), Failure> {
    if condition {
        Ok(())
    } else {
        Err(Failure::assert(name, message))
    }
}

impl Test for LiveTest {
    type State = ModelState;
    type Action = TestAction;

    fn info(&self) -> TestInfo {
        TestInfo {
            id: "terrascale-rust-live".to_owned(),
            description: Some("LiveQueryCache and LiveSession against an in-process mock live server".to_owned()),
            max_steps: Some(16),
            bug: Some(BUG.to_owned()),
            services: None,
            hosts: vec!["live".to_owned()],
            concurrency: None,
            allow_pending: None,
            processes: None,
        }
    }

    fn hosts(&self) -> Hosts {
        Hosts::new().host("live", LiveHost)
    }

    fn state(&self) -> ModelState {
        ModelState::default()
    }

    fn choices(&self, w: &World<'_, ModelState>) -> Vec<Choice<TestAction>> {
        let mut choices = Vec::new();
        for slot in [0u8, 1, 2] {
            let weight = if w.state.acquired.contains(&slot) { 1 } else if slot == 0 { 3 } else { 2 };
            choices.push(Choice::exact(TestAction::Acquire { slot }).weight(weight));
            if w.state.slot_open(slot) {
                choices.push(Choice::exact(TestAction::Retain { slot }));
                if w.state.guard_count(slot) > 0 {
                    choices.push(Choice::exact(TestAction::Release { slot }));
                }
                if slot != 0 || w.state.pending.is_empty() {
                    choices.push(Choice::exact(TestAction::CloseQuery { slot }));
                }
            }
        }
        if w.state.slot_open(0) {
            choices.push(Choice::exact(TestAction::ServerPut).weight(3));
            choices.push(Choice::exact(TestAction::MutateInsert).weight(2));
            choices.push(Choice::exact(TestAction::MutateReject));
            if let Some(id) = w.state.server_ids.iter().next() {
                choices.push(Choice::exact(TestAction::ServerRemove { id: id.clone() }));
            }
        }
        if w.state.slot_open(0) {
            if let Some(id) = w.state.pending.first() {
                choices.push(Choice::exact(TestAction::Confirm { id: id.clone() }).weight(3));
            }
        }
        if [0u8, 1, 2].iter().any(|slot| w.state.slot_open(*slot)) {
            choices.push(Choice::exact(TestAction::Reconnect));
        }
        choices
    }

    fn act(&self, w: &mut World<'_, ModelState>, action: TestAction) -> Result<(), Failure> {
        match &action {
            TestAction::Acquire { slot } => {
                w.state.acquired.insert(*slot);
                w.state.closed.remove(slot);
                w.send("live", HostAction::Acquire { slot: *slot });
            }
            TestAction::Retain { slot } => {
                *w.state.guards.entry(*slot).or_insert(0) += 1;
                w.send("live", HostAction::Retain { slot: *slot });
            }
            TestAction::Release { slot } => {
                let count = w.state.guards.entry(*slot).or_insert(0);
                *count = count.saturating_sub(1);
                w.send("live", HostAction::Release { slot: *slot });
            }
            TestAction::CloseQuery { slot } => {
                w.state.closed.insert(*slot);
                w.send("live", HostAction::CloseQuery { slot: *slot });
            }
            TestAction::ServerPut => {
                let id = format!("d{}", w.state.next_put);
                w.state.next_put += 1;
                w.state.server_ids.insert(id.clone());
                w.state.last_put = Some(id.clone());
                w.send("live", HostAction::ServerPut { id, title: "T".to_owned() });
            }
            TestAction::ServerRemove { id } => {
                w.state.server_ids.remove(id);
                w.send("live", HostAction::ServerRemove { id: id.clone() });
            }
            TestAction::MutateInsert => {
                let id = format!("m{}", w.state.next_mut);
                w.state.next_mut += 1;
                w.state.pending.push(id.clone());
                w.state.last_mut = Some(id.clone());
                w.send("live", HostAction::MutateInsert { id, title: "M".to_owned() });
            }
            TestAction::MutateReject => {
                let id = format!("r{}", w.state.next_reject);
                w.state.next_reject += 1;
                w.state.last_reject = Some(id.clone());
                w.send("live", HostAction::MutateReject { id, title: "R".to_owned() });
            }
            TestAction::Confirm { id } => {
                w.state.pending.retain(|pending| pending != id);
                w.state.server_ids.insert(id.clone());
                w.send("live", HostAction::Confirm { id: id.clone() });
            }
            TestAction::Reconnect => {
                w.send("live", HostAction::Reconnect);
            }
        }
        Ok(())
    }

    fn reply(&self, w: &mut World<'_, ModelState>, sent: &Sent, reply: Value) -> Result<(), Failure> {
        let action: HostAction = sent.decode()?;
        let reply: HostReply = serde_json::from_value(reply)
            .map_err(|e| Failure::assert("reply", format!("reply does not decode: {e}")))?;
        let expected_pool = if w.state.acquired.is_empty() { 0 } else { 1 };
        expect_eq!("reply-cache-size", reply.cache_size, w.state.acquired.len());
        expect_eq!("reply-pool-count", reply.pool_count, expected_pool);
        let sorted_server: Vec<String> = w.state.server_ids.iter().cloned().collect();
        match &action {
            HostAction::Acquire { slot } => {
                assert_true("acquire-live", reply.ok && reply.live, format!("acquire slot {slot} not live: {reply:?}"))?;
                expect_eq!("acquire-view", &reply.slot_ids, &w.state.expected_ids(*slot));
            }
            HostAction::Retain { slot } | HostAction::Release { slot } => {
                expect_eq!("guard-count", reply.guard_count, w.state.guard_count(*slot));
                assert_true("guard-slot-open", reply.ok, format!("guard op failed slot {slot}: {reply:?}"))?;
            }
            HostAction::CloseQuery { slot } => {
                assert_true("close-query", reply.closed && reply.ok, format!("close slot {slot} failed: {reply:?}"))?;
            }
            HostAction::ServerPut { id, .. } => {
                assert_true("server-put-visible", reply.ok && reply.slot_ids.contains(id), format!("put {id} not visible: {reply:?}"))?;
                expect_eq!("server-ids-after-put", &reply.server_ids, &sorted_server);
            }
            HostAction::ServerRemove { id } => {
                assert_true("server-remove-visible", reply.ok && !reply.slot_ids.contains(id), format!("remove {id} not visible: {reply:?}"))?;
                expect_eq!("server-ids-after-remove", &reply.server_ids, &sorted_server);
            }
            HostAction::MutateInsert { id, .. } => {
                assert_true("mutate-optimistic-visible", reply.optimistic, format!("optimistic row missing: {reply:?}"))?;
                assert_true("mutate-ack", reply.ack, format!("insert not acked: {reply:?}"))?;
                expect_eq!("server-ids-after-insert", &reply.server_ids, &sorted_server);
                assert_true("mutate-pending-row", reply.pending_ids.contains(id), format!("pending row {id} missing: {reply:?}"))?;
            }
            HostAction::MutateReject { .. } => {
                assert_true("mutate-reject", reply.rejected && reply.ok, format!("reject/rollback failed: {reply:?}"))?;
                expect_eq!("server-ids-after-reject", &reply.server_ids, &sorted_server);
            }
            HostAction::Confirm { id } => {
                assert_true("confirm-visible", reply.ok && reply.slot_ids.contains(id), format!("confirm {id} not visible: {reply:?}"))?;
                assert_true("confirm-settled", reply.settled, format!("confirm {id} not settled: {reply:?}"))?;
                expect_eq!("server-ids-after-confirm", &reply.server_ids, &sorted_server);
            }
            HostAction::Reconnect => {
                assert_true("reconnect-live", reply.live && reply.ok, format!("reconnect not live: {reply:?}"))?;
                expect_eq!("server-ids-after-reconnect", &reply.server_ids, &sorted_server);
            }
        }
        Ok(())
    }

    fn check(&self, w: &World<'_, ModelState>) -> Result<(), Failure> {
        let app = w.app::<App>("live");
        expect_eq!("check-cache-size", app.cache.size(), w.state.acquired.len());
        let expected_pool = if w.state.acquired.is_empty() { 0 } else { 1 };
        expect_eq!("check-pool-count", app.cache.pool_count(), expected_pool);
        expect_eq!("check-server-oracle", crate::mock::server_ids(&app.server), w.state.server_ids.iter().cloned().collect::<Vec<_>>());
        for slot in [0u8, 1, 2] {
            if !w.state.slot_open(slot) {
                continue;
            }
            let ids = app.slot_ids(slot);
            let unique: BTreeSet<&String> = ids.iter().collect();
            assert_true("check-view-unique", unique.len() == ids.len(), format!("slot {slot} duplicate ids: {ids:?}"))?;
            let status = app.slot_status(slot);
            assert_true("check-view-live", status == Some(terrascale_sdk::LiveStatus::Live), format!("slot {slot} status {status:?} ids {ids:?}"))?;
            expect_eq!("check-view-ids", &ids, &w.state.expected_ids(slot));
            if slot == 0 {
                let mut pending: Vec<String> = w.state.pending.clone();
                pending.sort();
                expect_eq!("check-pending-rows", &app.slot_pending_ids(0), &pending);
            }
        }
        Ok(())
    }
}
