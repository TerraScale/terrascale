import { createClient, defineCollection, field } from "@terrascale/sdk";
import { check, failedResult, itemData, latencyResult, log, must, now, sleep, type BenchResult, type Env } from "./common.ts";

export function itemsCollection(name: string) {
  return defineCollection({
    name,
    mode: "schema",
    fields: {
      title: field.text({ required: true, maxLength: 200, searchable: true }),
      category: field.text({ required: true }),
      score: field.whole({ required: true, min: 0 }),
      active: field.bool(),
      views: field.whole({ min: 0 }),
      tags: field.json(),
    },
    indexes: [
      { name: "by_category", fields: ["category"] },
      { name: "by_score", fields: ["score"] },
    ],
  });
}

type Items = ReturnType<typeof itemsCollection>;

type Ctx = {
  readonly env: Env;
  readonly col: ReturnType<typeof handleFor>;
  readonly ids: string[];
};

function handleFor(env: Env) {
  const client = createClient({ url: env.url, apiKey: env.apiKey });
  return client.db(env.projectId, env.database).collection(itemsCollection(env.collection) as Items);
}

async function crudSeqInsert(ctx: Ctx): Promise<BenchResult> {
  const count = ctx.env.workload.real.crud_seq_insert.count;
  const samples: number[] = [];
  const started = now();
  for (let i = 0; i < count; i++) {
    const t0 = now();
    const created = must(await ctx.col.insert(itemData(i, ctx.env.workload.categories)), `insert ${i}`);
    samples.push(now() - t0);
    ctx.ids.push(created.id);
  }
  return latencyResult("crud_seq_insert", "real", samples, now() - started, count, "docs");
}

async function crudSeqGet(ctx: Ctx): Promise<BenchResult> {
  const count = ctx.env.workload.real.crud_seq_get.count;
  const samples: number[] = [];
  const started = now();
  for (let i = 0; i < count; i++) {
    const id = ctx.ids[i % ctx.ids.length] ?? "";
    const t0 = now();
    const doc = must(await ctx.col.get(id), `get ${id}`);
    samples.push(now() - t0);
    check(doc.id === id, `get returned ${doc.id} for ${id}`);
  }
  return latencyResult("crud_seq_get", "real", samples, now() - started, count, "reads");
}

async function crudSeqUpdate(ctx: Ctx): Promise<BenchResult> {
  const count = ctx.env.workload.real.crud_seq_update.count;
  const samples: number[] = [];
  const started = now();
  for (let i = 0; i < count; i++) {
    const id = ctx.ids[i % ctx.ids.length] ?? "";
    const t0 = now();
    const doc = must(await ctx.col.update(id, { views: 1000 + i }, { unset: ["tags"] }), `update ${id}`);
    samples.push(now() - t0);
    check(doc.data.views === 1000 + i && (doc.data.tags ?? null) === null, `update ${id} did not apply views/$unset`);
  }
  return latencyResult("crud_seq_update", "real", samples, now() - started, count, "updates");
}

async function crudConcurrent(ctx: Ctx): Promise<BenchResult> {
  const { workers, total } = ctx.env.workload.real.crud_concurrent_32;
  const perWorker = Math.floor(total / workers);
  const samples: number[] = [];
  let reads = 0;
  let writes = 0;
  const started = now();
  await Promise.all(
    Array.from({ length: workers }, async (_, w) => {
      for (let j = 0; j < perWorker; j++) {
        const id = ctx.ids[(w * perWorker + j) % ctx.ids.length] ?? "";
        const t0 = now();
        if (j % 2 === 0) {
          must(await ctx.col.get(id), `concurrent get ${id}`);
          reads++;
        } else {
          must(await ctx.col.update(id, { views: 5000 + w * perWorker + j }), `concurrent update ${id}`);
          writes++;
        }
        samples.push(now() - t0);
      }
    }),
  );
  return latencyResult("crud_concurrent_32", "real", samples, now() - started, workers * perWorker, "ops", { workers, reads, writes });
}

async function bulkInsert(ctx: Ctx): Promise<BenchResult> {
  const { batches, batchSize } = ctx.env.workload.real.bulk_insert_250;
  const samples: number[] = [];
  const started = now();
  for (let b = 0; b < batches; b++) {
    const docs = Array.from({ length: batchSize }, (_, k) => itemData(10_000 + b * batchSize + k, ctx.env.workload.categories, "bulk"));
    const t0 = now();
    const inserted = must(await ctx.col.bulkInsert(docs), `bulkInsert batch ${b}`);
    samples.push(now() - t0);
    check(inserted.items.length === batchSize, `bulkInsert batch ${b} returned ${inserted.items.length}`);
  }
  const totalMs = now() - started;
  const result = latencyResult("bulk_insert_250", "real", samples, totalMs, batches * batchSize, "docs", {
    batches,
    batchSize,
    msPerBatch: Math.round((totalMs / batches) * 1000) / 1000,
    method: "bulkInsert",
  });
  return result;
}

async function queryFilteredSort(ctx: Ctx): Promise<BenchResult> {
  const { count, limit } = ctx.env.workload.real.query_filtered_sort;
  const samples: number[] = [];
  let rows = 0;
  const started = now();
  for (let i = 0; i < count; i++) {
    const t0 = now();
    const page = must(
      await ctx.col
        .query()
        .whereEq("category", `cat-${i % ctx.env.workload.categories}`)
        .whereGte("score", i % 50)
        .sort("score", "desc")
        .limit(limit)
        .run(),
      `query ${i}`,
    );
    samples.push(now() - t0);
    rows += page.items.length;
    const scores = page.items.map((item) => item.data.score);
    check(scores.every((s, k) => k === 0 || (scores[k - 1] ?? 0) >= s), `query ${i} not sorted desc`);
  }
  return latencyResult("query_filtered_sort", "real", samples, now() - started, count, "queries", { rows });
}

async function cursorStream(ctx: Ctx): Promise<BenchResult> {
  const { docs, limit } = ctx.env.workload.real.cursor_stream_1000;
  const samples: number[] = [];
  let seen = 0;
  let pages = 0;
  const started = now();
  let t0 = now();
  for await (const page of ctx.col.query().whereEq("category", "bulk").limit(limit).includeTotal(false).streamPages()) {
    samples.push(now() - t0);
    seen += must(page, `stream page ${pages}`).items.length;
    pages++;
    t0 = now();
  }
  const totalMs = now() - started;
  check(seen === docs, `cursor stream saw ${seen} docs, expected ${docs}`);
  return latencyResult("cursor_stream_1000", "real", samples, totalMs, seen, "docs", { pages, limit });
}

async function liveDelivery(ctx: Ctx): Promise<BenchResult> {
  const { inserts, updates, timeoutMs } = ctx.env.workload.real.live_e2e_delivery;
  const handle = ctx.col.live({ where: { category: "live" }, limit: 500 });
  const insertIssued = new Map<number, number>();
  const insertSeen = new Map<number, number>();
  const updateIssued = new Map<number, number>();
  const updateSeen = new Map<number, number>();
  const observe = (): void => {
    const t = now();
    for (const row of handle.get().items) {
      const title = row.data.title;
      if (!title.startsWith("live-")) {
        continue;
      }
      const index = Number(title.slice(5));
      if (insertIssued.has(index) && !insertSeen.has(index)) {
        insertSeen.set(index, t);
      }
      const marker = row.data.views ?? 0;
      if (marker >= 50_000 && updateIssued.has(marker - 50_000) && !updateSeen.has(marker - 50_000)) {
        updateSeen.set(marker - 50_000, t);
      }
    }
  };
  const unsubscribe = handle.subscribe(observe);
  try {
    const ready = now() + timeoutMs;
    while (handle.get().status !== "live") {
      check(now() < ready, `live query never became live (status ${handle.get().status})`);
      await sleep(5);
    }
    const ids: string[] = [];
    const started = now();
    for (let i = 0; i < inserts; i++) {
      insertIssued.set(i, now());
      const doc = must(await ctx.col.insert({ ...itemData(i, ctx.env.workload.categories, "live"), title: `live-${i}`, views: 0 }), `live insert ${i}`);
      ids.push(doc.id);
    }
    for (let i = 0; i < updates; i++) {
      updateIssued.set(i, now());
      must(await ctx.col.update(ids[i % ids.length] ?? "", { views: 50_000 + i }), `live update ${i}`);
    }
    const deadline = now() + timeoutMs;
    while (insertSeen.size < inserts || updateSeen.size < updates) {
      check(now() < deadline, `live delivery stalled: ${insertSeen.size}/${inserts} inserts, ${updateSeen.size}/${updates} updates`);
      await sleep(2);
      observe();
    }
    const samples = [
      ...[...insertSeen].map(([i, t]) => t - (insertIssued.get(i) ?? t)),
      ...[...updateSeen].map(([i, t]) => t - (updateIssued.get(i) ?? t)),
    ];
    const lastSeen = Math.max(...insertSeen.values(), ...updateSeen.values());
    return latencyResult("live_e2e_delivery", "real", samples, lastSeen - started, inserts + updates, "events", {
      inserts,
      updates,
      debounceMs: 16,
    });
  } finally {
    unsubscribe();
    handle.close();
  }
}

const REAL: readonly [string, (ctx: Ctx) => Promise<BenchResult>][] = [
  ["crud_seq_insert", crudSeqInsert],
  ["crud_seq_get", crudSeqGet],
  ["crud_seq_update", crudSeqUpdate],
  ["crud_concurrent_32", crudConcurrent],
  ["bulk_insert_250", bulkInsert],
  ["query_filtered_sort", queryFilteredSort],
  ["cursor_stream_1000", cursorStream],
  ["live_e2e_delivery", liveDelivery],
];

export async function runReal(env: Env): Promise<BenchResult[]> {
  const ctx: Ctx = { env, col: handleFor(env), ids: [] };
  const warm = handleFor(env);
  for (let i = 0; i < 20; i++) {
    must(await warm.query().whereEq("category", "warmup").limit(1).run(), "warmup query");
  }
  const results: BenchResult[] = [];
  for (const [name, run] of REAL) {
    if (env.only !== null && !env.only.has(name)) {
      continue;
    }
    if (ctx.ids.length === 0 && name !== "crud_seq_insert") {
      for (let i = 0; i < 50; i++) {
        ctx.ids.push(must(await ctx.col.insert(itemData(i, env.workload.categories)), "seed insert").id);
      }
    }
    try {
      const result = await run(ctx);
      log(`  ${name.padEnd(22)} ${String(result.opsPerSec).padStart(10)} ${result.unit}/s  p50 ${result.p50Ms}ms  p95 ${result.p95Ms}ms`);
      results.push(result);
    } catch (error) {
      log(`  ${name.padEnd(22)} FAILED ${error instanceof Error ? error.message : String(error)}`);
      results.push(failedResult(name, "real", error));
    }
  }
  return results;
}
