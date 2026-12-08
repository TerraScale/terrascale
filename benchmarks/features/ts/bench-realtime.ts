import type { LiveQueryHandle } from "@terrascale/sdk";
import type { FeatureBenchRow } from "../lib/report.ts";
import {
  check,
  createRunner,
  ensureCollections,
  mean,
  must,
  now,
  percentile,
  round,
  seqRow,
  sleep,
  waitUntil,
  wallRow,
  warm,
  type BenchClients,
  type BenchEnv,
} from "./common.ts";
import { articlesDef, authorsDef, makeArticle } from "./schema.ts";

async function waitLive(handles: readonly LiveQueryHandle<unknown, string>[], timeoutMs: number, label: string): Promise<void> {
  await waitUntil(
    () => handles.every((h) => h.get().status === "live"),
    timeoutMs,
    () => `${label} did not become live (${handles.map((h) => h.get().status).join(",")})`,
    5,
  );
}

export async function runRealtimeBenchmarks(env: BenchEnv, clients: BenchClients): Promise<FeatureBenchRow[]> {
  const db = clients.main.db(env.projectId, env.mainDb);
  await ensureCollections(db, [authorsDef, articlesDef]);
  const authors = db.collection(authorsDef);
  const articles = db.collection(articlesDef);
  const rt = env.workload.realtime;
  const categories = env.workload.categories;
  const tag = env.runTag;
  const author = must(await authors.insert({ name: "Realtime Author", email: `rt-${env.sdk}-${tag}@example.com`, region: "gru" }), "seed realtime author");
  const article = (i: number, category: string, title: string) => ({ ...makeArticle(i, author.id, categories, category), title, views: 0 });

  const rows: FeatureBenchRow[] = [];
  const runOne = createRunner(rows);

  await runOne("realtime", "live_query_e2e", async () => {
    const category = `live_${tag}`;
    const session = db.live();
    const handle = session.query(articlesDef, { where: { category }, limit: 500 });
    const insertIssued = new Map<number, number>();
    const insertSeen = new Map<number, number>();
    const updateIssued = new Map<number, number>();
    const updateSeen = new Map<number, number>();
    const observe = (): void => {
      const t = now();
      for (const row of handle.get().items) {
        if (row.pending === true) {
          continue;
        }
        if (row.data.title.startsWith("rt-live-")) {
          const index = Number(row.data.title.slice(8));
          if (insertIssued.has(index) && !insertSeen.has(index)) {
            insertSeen.set(index, t);
          }
        }
        const marker = (row.data.views ?? 0) - 60_000;
        if (marker >= 0 && updateIssued.has(marker) && !updateSeen.has(marker)) {
          updateSeen.set(marker, t);
        }
      }
    };
    const unsubscribe = handle.subscribe(observe);
    try {
      await waitLive([handle], rt.timeoutMs, "live query");
      const ids: string[] = [];
      const started = now();
      for (let i = 0; i < rt.liveInserts; i++) {
        insertIssued.set(i, now());
        ids.push(must(await articles.insert(article(i, category, `rt-live-${i}`)), `live insert ${i}`).id);
      }
      for (let i = 0; i < rt.liveUpdates; i++) {
        updateIssued.set(i, now());
        must(await articles.update(ids[i % ids.length] ?? "", { views: 60_000 + i }), `live update ${i}`);
      }
      await waitUntil(
        () => {
          observe();
          return insertSeen.size >= rt.liveInserts && updateSeen.size >= rt.liveUpdates;
        },
        rt.timeoutMs,
        () => `live stalled ${insertSeen.size}/${rt.liveInserts} ins, ${updateSeen.size}/${rt.liveUpdates} upd`,
      );
      const samples = [
        ...[...insertSeen].map(([i, t]) => t - (insertIssued.get(i) ?? t)),
        ...[...updateSeen].map(([i, t]) => t - (updateIssued.get(i) ?? t)),
      ];
      const lastSeen = Math.max(...insertSeen.values(), ...updateSeen.values());
      return wallRow("realtime", "live_query_e2e", samples, lastSeen - started, rt.liveInserts + rt.liveUpdates, "events", {
        inserts: rt.liveInserts,
        updates: rt.liveUpdates,
      });
    } finally {
      unsubscribe();
      handle.close();
      session.close();
    }
  });

  await runOne("realtime", "live_optimistic_mutate", async () => {
    const category = `opt_${tag}`;
    const session = db.live();
    const handle = session.query(articlesDef, { where: { category }, limit: 500 });
    try {
      await waitLive([handle], rt.timeoutMs, "optimistic live");
      const mutate = async (i: number): Promise<number> => {
        const t0 = now();
        const mut = session.mutate.insert("articles", article(i, category, `opt-${i}`), { into: [handle], at: "start" });
        const settled = await mut.settled;
        const ms = now() - t0;
        check(settled.ok, `optimistic settle ${i} failed`);
        return ms;
      };
      await warm(2, (k) => mutate(rt.liveOptimistic + k));
      const samples: number[] = [];
      for (let i = 0; i < rt.liveOptimistic; i++) {
        samples.push(await mutate(i));
      }
      return seqRow("realtime", "live_optimistic_mutate", samples, rt.liveOptimistic, "muts");
    } finally {
      handle.close();
      session.close();
    }
  });

  await runOne("realtime", "live_fanout", async () => {
    const category = `fanout_${tag}`;
    const subs = Array.from({ length: rt.liveFanoutSubs }, () => {
      const session = db.live();
      const handle = session.query(articlesDef, { where: { category }, limit: 500 });
      const seen = new Map<string, number>();
      return { session, handle, seen };
    });
    const issued = new Map<string, number>();
    const observeAll = (): void => {
      const t = now();
      for (const sub of subs) {
        for (const row of sub.handle.get().items) {
          if (issued.has(row.data.title) && !sub.seen.has(row.data.title)) {
            sub.seen.set(row.data.title, t);
          }
        }
      }
    };
    const unsubscribers = subs.map((sub) => sub.handle.subscribe(observeAll));
    try {
      await waitLive(subs.map((s) => s.handle), rt.timeoutMs, "fanout subscribers");
      const started = now();
      for (let i = 0; i < rt.liveFanoutWrites; i++) {
        const title = `fan-${i}`;
        issued.set(title, now());
        must(await articles.insert(article(i, category, title)), `fanout insert ${i}`);
      }
      await waitUntil(
        () => {
          observeAll();
          return subs.every((s) => s.seen.size >= rt.liveFanoutWrites);
        },
        rt.timeoutMs,
        () => `fanout stalled: ${subs.map((s) => s.seen.size).join("/")} of ${rt.liveFanoutWrites}`,
      );
      const samples: number[] = [];
      let lastSeen = started;
      for (const sub of subs) {
        for (const [title, t] of sub.seen) {
          samples.push(t - (issued.get(title) ?? t));
          lastSeen = Math.max(lastSeen, t);
        }
      }
      const deliveries = rt.liveFanoutSubs * rt.liveFanoutWrites;
      check(samples.length === deliveries, `fanout deliveries ${samples.length}, expected ${deliveries}`);
      return wallRow("realtime", "live_fanout", samples, lastSeen - started, deliveries, "deliveries", {
        subscribers: rt.liveFanoutSubs,
        writes: rt.liveFanoutWrites,
      });
    } finally {
      for (const unsubscribe of unsubscribers) {
        unsubscribe();
      }
      for (const sub of subs) {
        sub.handle.close();
        sub.session.close();
      }
    }
  });

  await runOne("realtime", "live_agg_search", async () => {
    const category = `aggsearch_${tag}`;
    const token = `zq${tag}`;
    const session = db.live();
    const agg = session.aggregate(articlesDef, { where: { category }, groupBy: ["category"], metrics: [{ as: "docs", function: "count" }] });
    const search = session.search(articlesDef, token, { where: { category }, limit: 100 });
    const pending = { index: -1, title: "", aggAt: 0, searchAt: 0 };
    const observe = (): void => {
      if (pending.index < 0) {
        return;
      }
      const t = now();
      if (pending.aggAt === 0) {
        const docs = Number(agg.get().aggregateRows?.[0]?.["docs"] ?? 0);
        if (docs >= pending.index + 1) {
          pending.aggAt = t;
        }
      }
      if (pending.searchAt === 0 && search.get().items.some((r) => r.data.title === pending.title)) {
        pending.searchAt = t;
      }
    };
    const unsubAgg = agg.subscribe(observe);
    const unsubSearch = search.subscribe(observe);
    try {
      await waitLive([agg, search], rt.timeoutMs, "live aggregate/search");
      const samples: number[] = [];
      const aggSamples: number[] = [];
      const searchSamples: number[] = [];
      for (let i = 0; i < rt.liveInserts; i++) {
        const title = `aggsearch ${token} item ${i}`;
        pending.index = i;
        pending.title = title;
        pending.aggAt = 0;
        pending.searchAt = 0;
        const t0 = now();
        must(await articles.insert(article(i, category, title)), `agg/search insert ${i}`);
        await waitUntil(
          () => {
            observe();
            return pending.aggAt > 0 && pending.searchAt > 0;
          },
          rt.timeoutMs,
          () => `live agg/search stalled at write ${i} (agg ${pending.aggAt > 0}, search ${pending.searchAt > 0})`,
        );
        aggSamples.push(pending.aggAt - t0);
        searchSamples.push(pending.searchAt - t0);
        samples.push(Math.max(pending.aggAt, pending.searchAt) - t0);
      }
      const finalDocs = Number(agg.get().aggregateRows?.[0]?.["docs"] ?? 0);
      check(finalDocs === rt.liveInserts, `live aggregate count ${finalDocs}, expected ${rt.liveInserts}`);
      return seqRow("realtime", "live_agg_search", samples, rt.liveInserts, "writes", {
        aggP50Ms: round(percentile([...aggSamples].sort((a, b) => a - b), 50), 3),
        searchP50Ms: round(percentile([...searchSamples].sort((a, b) => a - b), 50), 3),
        aggMeanMs: round(mean(aggSamples), 3),
        searchMeanMs: round(mean(searchSamples), 3),
      });
    } finally {
      unsubAgg();
      unsubSearch();
      agg.close();
      search.close();
      session.close();
    }
  });

  const probeStream = async (probeId: string, category: string, isReady: () => boolean): Promise<void> => {
    const deadline = now() + rt.timeoutMs;
    let attempt = 0;
    while (!isReady()) {
      check(now() < deadline, `SSE stream probe ${probeId} timed out`);
      attempt++;
      must(await articles.upsert(probeId, article(attempt, category, `probe-${attempt}`)), "sse probe");
      for (let k = 0; k < 15 && !isReady(); k++) {
        await sleep(10);
      }
    }
  };

  await runOne("realtime", "sse_change_stream", async () => {
    const category = `sse_${tag}`;
    const controller = new AbortController();
    const issued = new Map<string, number>();
    const received = new Map<string, number>();
    const sub = articles.subscribe({ signal: controller.signal });
    let streamReady = false;
    const probeId = `sse_probe_${tag}`;
    const consumer = (async () => {
      for await (const change of sub) {
        if (change.documentId === probeId) {
          streamReady = true;
          continue;
        }
        if (issued.has(change.documentId) && !received.has(change.documentId)) {
          received.set(change.documentId, now());
          if (received.size >= rt.sseEvents) {
            break;
          }
        }
      }
    })();
    try {
      await probeStream(probeId, category, () => streamReady);
      const started = now();
      for (let i = 0; i < rt.sseEvents; i++) {
        const id = `sse_${tag}_${i}`;
        issued.set(id, now());
        must(await articles.upsert(id, article(i, category, `sse-${i}`)), `sse write ${i}`);
      }
      await waitUntil(() => received.size >= rt.sseEvents, rt.timeoutMs, () => `SSE stream stalled at ${received.size}/${rt.sseEvents}`);
      const samples = [...received].map(([id, t]) => t - (issued.get(id) ?? t));
      return wallRow("realtime", "sse_change_stream", samples, Math.max(...received.values()) - started, rt.sseEvents, "events");
    } finally {
      controller.abort();
      await consumer.catch(() => undefined);
    }
  });

  await runOne("realtime", "sse_resume", async () => {
    const category = `sse_resume_${tag}`;
    const probeId = `sse_resume_probe_${tag}`;
    const first = new AbortController();
    const firstSub = articles.subscribe({ signal: first.signal, reconnect: false });
    let anchored = false;
    const firstConsumer = (async () => {
      for await (const change of firstSub) {
        if (change.documentId === probeId) {
          anchored = true;
          break;
        }
      }
    })();
    let lastEventId: string | undefined;
    try {
      await probeStream(probeId, category, () => anchored);
      await firstConsumer;
      lastEventId = firstSub.lastEventId;
    } finally {
      first.abort();
      await firstConsumer.catch(() => undefined);
    }
    check(lastEventId !== undefined && lastEventId.length > 0, "subscription exposed no lastEventId after the anchor event");
    const issuedOrder: string[] = [];
    for (let i = 0; i < rt.sseResumeEvents; i++) {
      const id = `sse_resume_${tag}_${i}`;
      issuedOrder.push(id);
      must(await articles.upsert(id, article(i, category, `resume-${i}`)), `offline write ${i}`);
    }
    const pendingIds = new Set(issuedOrder);
    const replayOrder: string[] = [];
    const replayAt: number[] = [];
    const second = new AbortController();
    const started = now();
    const secondSub = articles.subscribe({ lastEventId: lastEventId ?? "", signal: second.signal });
    const secondConsumer = (async () => {
      for await (const change of secondSub) {
        if (pendingIds.delete(change.documentId)) {
          replayOrder.push(change.documentId);
          replayAt.push(now());
          if (pendingIds.size === 0) {
            break;
          }
        }
      }
    })();
    try {
      await waitUntil(() => pendingIds.size === 0, rt.timeoutMs, () => `resume replay stalled at ${replayOrder.length}/${rt.sseResumeEvents}`);
      await secondConsumer;
    } finally {
      second.abort();
      await secondConsumer.catch(() => undefined);
    }
    check(replayOrder.join(",") === issuedOrder.join(","), `resume replay out of order: ${replayOrder.join(",")}`);
    const samples = replayAt.map((t) => t - started);
    return wallRow("realtime", "sse_resume", samples, Math.max(...replayAt) - started, rt.sseResumeEvents, "events", {
      firstReplayMs: round(samples[0] ?? 0, 3),
    });
  });

  return rows;
}
