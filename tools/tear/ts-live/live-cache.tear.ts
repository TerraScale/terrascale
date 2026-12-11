import { assert, choice, expect, host, test, type Choice } from "@anomaly/tear/mbt";
import { closeLiveApp, openLiveApp, pumpUntilStable, type LiveApp } from "./live-app.ts";

type Act =
  | { op: "insert" }
  | { op: "update" }
  | { op: "delete" }
  | { op: "applyNext" }
  | { op: "ackNext" }
  | { op: "rejectNext" }
  | { op: "deliver" }
  | { op: "external" }
  | { op: "disconnect" }
  | { op: "reconnect" }
  | { op: "resync" }
  | { op: "retainExtra" }
  | { op: "releaseExtra" };

type Snap = ReturnType<typeof snapshotOf>;

interface State {
  wantResume: boolean;
}

function snapshotOf(app: LiveApp) {
  const snap = app.handle.get();
  const items = snap.items.map((row) => ({
    id: row.id,
    data: row.data,
    pending: row.pending === true,
  }));
  return {
    items,
    byIdKeys: [...snap.byId.keys()].sort(),
    pending: snap.pending,
    status: snap.status,
    atSeen: snap.at !== null,
    handleClosed: app.handle.closed,
    cacheSize: app.cache.size,
    extraRetains: app.extraReleases.length,
    lastExtraSame: app.lastExtraSame,
    notifications: app.notifications,
    mutations: app.mutations.map((m) => ({ id: m.id, kind: m.kind, status: m.status })),
    server: [...app.server.docs.values()]
      .sort((a, b) => a.id.localeCompare(b.id))
      .map((doc) => ({ id: doc.id, data: doc.data })),
    pendingWrites: app.server.writes.map((w) => ({
      kind: w.kind,
      id: w.id,
      applied: w.response !== null,
      doomed: w.response?.ok === false,
    })),
    outbox: app.server.outbox.length,
    connected: app.server.streamOpen,
    held: app.server.holdStreams,
    lastStreamHadResume: app.server.lastStream?.hadResume ?? false,
    streamsOpened: app.server.streamsOpened,
  };
}

function pickItemId(app: LiveApp, salt: number): string | null {
  const items = app.handle.get().items;
  if (items.length === 0) {
    return null;
  }
  const index = Math.abs(salt) % items.length;
  return (items[index] as (typeof items)[number]).id;
}

const liveHost = host<LiveApp, Act, Record<string, unknown>, Snap>({
  clock: "virtual",
  open: (ctx) => openLiveApp(ctx.bug === "ghost-on-reject"),
  act: (app, action) => {
    switch (action.op) {
      case "insert": {
        const id = `d${++app.nextId}`;
        const mutation = app.cache.mutate.insert("items", { n: app.nextId }, { id, into: [app.handle] });
        app.mutations.push(mutation);
        return { op: action.op, id, ok: true };
      }
      case "update": {
        const target = pickItemId(app, app.updateCount++);
        if (target === null) {
          return { op: action.op, ok: false };
        }
        const mutation = app.cache.mutate.update("items", target, { u: app.updateCount });
        app.mutations.push(mutation);
        return { op: action.op, id: target, ok: true };
      }
      case "delete": {
        const target = pickItemId(app, app.deleteCount++);
        if (target === null) {
          return { op: action.op, ok: false };
        }
        const mutation = app.cache.mutate.delete("items", target);
        app.mutations.push(mutation);
        return { op: action.op, id: target, ok: true };
      }
      case "applyNext":
        return { op: action.op, ok: app.server.applyOldest() };
      case "ackNext":
        return { op: action.op, ok: app.server.ackOldest() };
      case "rejectNext":
        return { op: action.op, ok: app.server.rejectOldest() };
      case "deliver":
        return { op: action.op, frames: app.server.deliver() };
      case "external":
        return { op: action.op, id: app.server.externalChange(), ok: true };
      case "disconnect":
        app.server.holdStreams = true;
        app.server.dropStream();
        return { op: action.op, ok: true };
      case "reconnect":
        app.server.releaseHeldStreams();
        app.handle.session.reconnect();
        return { op: action.op, ok: true };
      case "resync":
        app.handle.session.resync();
        return { op: action.op, ok: true };
      case "retainExtra": {
        const extra = app.cache.acquireQuery("items");
        app.lastExtraSame = extra.handle === app.handle;
        app.extraReleases.push(extra.retain());
        return { op: action.op, ok: true, same: app.lastExtraSame };
      }
      case "releaseExtra": {
        const release = app.extraReleases.pop();
        if (release !== undefined) {
          release();
        }
        return { op: action.op, ok: release !== undefined };
      }
    }
  },
  observe: (app) => snapshotOf(app),
  settle: (app) => pumpUntilStable(app),
  close: (app) => closeLiveApp(app),
});

function byIdObject(rows: readonly { id: string; data: Record<string, unknown> }[]): Record<string, Record<string, unknown>> {
  const out: Record<string, Record<string, unknown>> = {};
  for (const row of [...rows].sort((a, b) => a.id.localeCompare(b.id))) {
    out[row.id] = row.data;
  }
  return out;
}

export default test<Act, State, { live: typeof liveHost }>({
  id: "ts-live-cache",
  bug: "ghost-on-reject",
  maxSteps: 14,
  concurrency: 2,
  hosts: { live: liveHost },
  state: () => ({ wantResume: false }),
  choices(w): Choice<Act>[] {
    const snap = w.snapshots.live;
    const list: Choice<Act>[] = [
      choice<Act>({ op: "insert" }, 3),
      choice<Act>({ op: "external" }, 1),
      choice<Act>({ op: "resync" }, 1),
    ];
    if (snap.items.length > 0) {
      list.push(choice<Act>({ op: "update" }, 2));
      list.push(choice<Act>({ op: "delete" }, 2));
    }
    if (snap.pendingWrites.length > 0) {
      list.push(choice<Act>({ op: "ackNext" }, 3));
      if (snap.pendingWrites.some((write) => !write.applied)) {
        list.push(choice<Act>({ op: "applyNext" }, 2));
        list.push(choice<Act>({ op: "rejectNext" }, 2));
      }
    }
    if (snap.outbox > 0) {
      list.push(choice<Act>({ op: "deliver" }, 3));
    }
    if (snap.connected && !snap.held) {
      list.push(choice<Act>({ op: "disconnect" }, 1));
    }
    if (!snap.connected || snap.held) {
      list.push(choice<Act>({ op: "reconnect" }, 3));
    }
    if (snap.extraRetains < 2) {
      list.push(choice<Act>({ op: "retainExtra" }, 1));
    }
    if (snap.extraRetains > 0) {
      list.push(choice<Act>({ op: "releaseExtra" }, 1));
    }
    return list;
  },
  act(w, action) {
    if ((action.op === "reconnect" || action.op === "resync") && w.snapshots.live.atSeen) {
      w.state.wantResume = true;
    }
    w.hosts.live.send(action);
  },
  reply(w, sent, reply) {
    const action = sent.action as Act;
    const result = reply as { op: string; ok?: boolean; id?: string };
    assert(result.op === action.op, "reply-matches-action", `reply op ${result.op} for ${action.op}`);
    if ((action.op === "reconnect" || action.op === "resync") && w.state.wantResume) {
      assert(
        w.snapshots.live.lastStreamHadResume,
        "reconnect-sends-resume",
        "stream request after reconnect carried no resume entry",
      );
      w.state.wantResume = false;
    }
  },
  check(w) {
    const snap = w.snapshots.live;
    const ids = snap.items.map((row) => row.id);
    expect(new Set(ids).size, "no-duplicate-ids").toEqual(ids.length);
    expect([...ids].sort(), "byid-matches-items").toEqual(snap.byIdKeys);
    const serverIds = new Set(snap.server.map((row) => row.id));
    const activeById = new Map<string, number>();
    for (const mutation of snap.mutations) {
      if (mutation.status === "pending" || mutation.status === "written") {
        activeById.set(mutation.id, (activeById.get(mutation.id) ?? 0) + 1);
      }
    }
    for (const mutation of snap.mutations) {
      if (mutation.status !== "failed") {
        continue;
      }
      if (mutation.kind === "insert" && !serverIds.has(mutation.id) && !activeById.has(mutation.id)) {
        assert(
          !ids.includes(mutation.id),
          "no-ghost-after-reject",
          `rejected insert ${mutation.id} still visible`,
        );
      }
      if (
        mutation.kind !== "insert" &&
        serverIds.has(mutation.id) &&
        !activeById.has(mutation.id) &&
        snap.outbox === 0 &&
        snap.connected &&
        !snap.held
      ) {
        const item = snap.items.find((row) => row.id === mutation.id);
        const server = snap.server.find((row) => row.id === mutation.id);
        expect(item?.data, "rejected-mutation-reverts").toEqual(server?.data);
      }
    }
    if (activeById.size === 0) {
      expect(snap.pending, "no-pending-flag-when-settled").toEqual(false);
    }
    if (!snap.held) {
      assert(snap.connected && snap.status === "live", "stream-connected", `stream open=${snap.connected}, status=${snap.status}`);
    }
    if (!snap.held && snap.pendingWrites.length === 0 && snap.outbox === 0) {
      expect(activeById.size, "all-delivered-writes-settle").toEqual(0);
      expect(byIdObject(snap.items), "settled-view-matches-server").toEqual(byIdObject(snap.server));
    }
    expect(snap.cacheSize, "cache-keeps-retained-entry").toEqual(1);
    assert(!snap.handleClosed, "cache-never-drops-retained-handle", "retained handle was closed");
    if (snap.lastExtraSame !== null) {
      assert(snap.lastExtraSame, "cache-acquire-dedupes", "second acquire returned a different handle");
    }
  },
});
