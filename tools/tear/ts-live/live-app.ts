import { DatabaseClient } from "../../../sdk/ts/src/database.ts";
import { Transport } from "../../../sdk/ts/src/http.ts";
import { LiveQueryCache, type CachedLiveSubscription } from "../../../sdk/ts/src/live/cache.ts";
import type { LiveMutation } from "../../../sdk/ts/src/live/mutation.ts";
import type { LiveQueryHandle } from "../../../sdk/ts/src/live/store.ts";
import { FakeServer } from "./fake-server.ts";

export interface LiveApp {
  server: FakeServer;
  cache: LiveQueryCache;
  handle: LiveQueryHandle<Record<string, unknown>>;
  subscription: CachedLiveSubscription<Record<string, unknown>>;
  releaseMain: () => void;
  extraReleases: (() => void)[];
  mutations: LiveMutation<unknown>[];
  notifications: number;
  nextId: number;
  updateCount: number;
  deleteCount: number;
  lastExtraSame: boolean | null;
}

export function openLiveApp(bugGhost: boolean): LiveApp {
  const server = new FakeServer(bugGhost);
  const transport = new Transport(
    {
      baseUrl: "http://tear.invalid",
      filesBaseUrl: undefined,
      regionUrls: undefined,
      fetch: server.fetch,
      headers: undefined,
      credentials: undefined,
      timeoutMs: null,
      progressTimeoutMs: undefined,
      maxAttempts: 1,
      forwardBookmarks: undefined,
    },
    { token: null, apiKey: null, bookmark: null },
  );
  const database = new DatabaseClient(transport, "proj", "db");
  const cache = new LiveQueryCache(
    {
      live: (options) =>
        database.live({
          ...options,
          debounceMs: 0,
          idleTimeoutMs: null,
          verifyDigests: false,
          reconnectDelayMs: 0,
          maxReconnectDelayMs: 0,
          settleTimeoutMs: 60_000,
          autoResync: false,
        }),
    },
    { graceMs: 0 },
  );
  const subscription = cache.acquireQuery("items");
  const releaseMain = subscription.retain();
  const app: LiveApp = {
    server,
    cache,
    handle: subscription.handle,
    subscription,
    releaseMain,
    extraReleases: [],
    mutations: [],
    notifications: 0,
    nextId: 0,
    updateCount: 0,
    deleteCount: 0,
    lastExtraSame: null,
  };
  app.handle.subscribe(() => {
    app.notifications++;
  });
  return app;
}

export function closeLiveApp(app: LiveApp): void {
  app.cache.close();
  app.releaseMain();
  for (const release of app.extraReleases.splice(0, app.extraReleases.length)) {
    release();
  }
  app.server.shutdown();
}

function macrotask(): Promise<void> {
  return new Promise((resolve) => {
    setTimeout(resolve, 0);
  });
}

export function pumpSignature(app: LiveApp): string {
  const snap = app.handle.get();
  return JSON.stringify({
    items: snap.items.map((row) => [row.id, row.data, row.pending === true]),
    pending: snap.pending,
    status: snap.status,
    mutations: app.mutations.map((m) => [m.id, m.kind, m.status]),
    writes: app.server.writes.map((w) => [w.kind, w.id, w.applied, w.doomed]),
    outbox: app.server.outbox.length,
    connected: app.server.streamOpen,
    cacheSize: app.cache.size,
  });
}

export async function pumpUntilStable(app: LiveApp): Promise<void> {
  let previous = pumpSignature(app);
  let stable = 0;
  for (let round = 0; round < 48; round++) {
    await macrotask();
    const current = pumpSignature(app);
    if (current === previous) {
      stable++;
      if (stable >= 2 && round >= 2) {
        return;
      }
    } else {
      stable = 0;
      previous = current;
    }
  }
}
