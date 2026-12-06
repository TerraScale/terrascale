import fs from "node:fs";
import { createClient, isNewerBookmark, parseBookmark, type ParsedBookmark } from "@terrascale/sdk";
import { itemsCollection } from "./bench-real.ts";
import { check, failedResult, latencyResult, log, now, readManifest, sleep, type BenchResult, type Env, type FixtureManifest } from "./common.ts";

type Route = (url: string, init: RequestInit | undefined) => Uint8Array | null;

function streamOf(bytes: Uint8Array, chunk: number, signal: AbortSignal | null | undefined): ReadableStream<Uint8Array> {
  let offset = 0;
  return new ReadableStream<Uint8Array>({
    pull(controller) {
      if (signal?.aborted === true || offset >= bytes.byteLength) {
        controller.close();
        return;
      }
      const end = Math.min(offset + chunk, bytes.byteLength);
      controller.enqueue(bytes.subarray(offset, end));
      offset = end;
    },
  });
}

function pendingStream(signal: AbortSignal | null | undefined): ReadableStream<Uint8Array> {
  return new ReadableStream<Uint8Array>({
    start(controller) {
      signal?.addEventListener("abort", () => controller.close(), { once: true });
    },
  });
}

function fakeClient(route: Route, chunk: number) {
  let served = 0;
  const fakeFetch = async (input: string | URL | Request, init?: RequestInit): Promise<Response> => {
    const url = typeof input === "string" ? input : input instanceof URL ? input.href : input.url;
    const bytes = route(url, init);
    const headers = { "content-type": "text/event-stream", "cache-control": "no-store" };
    if (bytes === null) {
      return new Response(JSON.stringify({ code: "not_found", message: url }), { status: 404, headers: { "content-type": "application/json" } });
    }
    served++;
    const body = served === 1 ? streamOf(bytes, chunk, init?.signal) : pendingStream(init?.signal);
    return new Response(body, { status: 200, headers });
  };
  return createClient({ url: "http://bench.invalid", apiKey: "tsk_bench", fetch: fakeFetch, timeoutMs: null }).db("proj_bench", "benchdb");
}

async function sseParseOnce(manifest: FixtureManifest, bytes: Uint8Array, chunk: number): Promise<{ events: number; ms: number; documents: number }> {
  const db = fakeClient((url) => (url.includes("/events") ? bytes : null), chunk);
  const started = now();
  const subscription = db.collection(manifest.sse.collection).subscribe({ reconnect: false, idleTimeoutMs: null });
  let events = 0;
  let documents = 0;
  for await (const event of subscription) {
    events++;
    if (event.document !== undefined && event.document !== null) {
      documents++;
    }
  }
  return { events, ms: now() - started, documents };
}

async function microSseParse(env: Env, manifest: FixtureManifest): Promise<BenchResult> {
  const chunk = env.workload.micro.micro_sse_parse.chunkBytes;
  const bytes = new Uint8Array(fs.readFileSync(manifest.sse.file));
  await sseParseOnce(manifest, bytes, chunk);
  const run = await sseParseOnce(manifest, bytes, chunk);
  check(run.events === manifest.sse.frames, `sse parse produced ${run.events} events, expected ${manifest.sse.frames}`);
  return latencyResult("micro_sse_parse", "micro", [], run.ms, run.events, "frames", { bytes: bytes.byteLength, chunkBytes: chunk, documents: run.documents }, bytes.byteLength);
}

async function livePatchOnce(manifest: FixtureManifest, bytes: Uint8Array): Promise<{ ms: number; reads: number; rows: number }> {
  const db = fakeClient((url, init) => (url.includes("/live") && init?.method === "POST" ? bytes : null), 16_384);
  const session = db.live({ debounceMs: 0, verifyDigests: false, idleTimeoutMs: null, autoResync: false, maxReconnectAttempts: 0 });
  const started = now();
  const handle = session.query(itemsCollection(manifest.live.collection), { name: manifest.live.query });
  let reads = 0;
  let done = -1;
  let rows = 0;
  const unsubscribe = handle.subscribe(() => {
    const snapshot = handle.get();
    reads++;
    if (done < 0 && snapshot.byId.has("__end__")) {
      done = now();
      rows = snapshot.items.length;
    }
  });
  try {
    const deadline = now() + 120_000;
    while (done < 0) {
      check(now() < deadline, "live patch stream never delivered the end marker");
      check(handle.get().status !== "error", `live patch errored: ${handle.get().error?.message ?? ""}`);
      await sleep(1);
    }
  } finally {
    unsubscribe();
    session.close();
  }
  return { ms: done - started, reads, rows };
}

async function microLivePatch(manifest: FixtureManifest): Promise<BenchResult> {
  const bytes = new Uint8Array(fs.readFileSync(manifest.live.file));
  await livePatchOnce(manifest, bytes);
  const run = await livePatchOnce(manifest, bytes);
  check(run.rows === manifest.live.finalRows, `live patch ended with ${run.rows} rows, expected ${manifest.live.finalRows}`);
  return latencyResult("micro_live_patch", "micro", [], run.ms, manifest.live.deltas, "deltas", {
    rows: manifest.live.rows,
    finalRows: run.rows,
    snapshotReads: run.reads,
    bytes: bytes.byteLength,
  }, bytes.byteLength);
}

async function aggregateOnce(manifest: FixtureManifest, bytes: Uint8Array): Promise<{ ms: number; reads: number }> {
  const db = fakeClient((url, init) => (url.includes("/live") && init?.method === "POST" ? bytes : null), 16_384);
  const session = db.live({ debounceMs: 0, verifyDigests: false, idleTimeoutMs: null, autoResync: false, maxReconnectAttempts: 0 });
  const started = now();
  const handle = session.aggregate(manifest.aggregate.collection, {
    name: manifest.aggregate.query,
    groupBy: ["category"],
    metrics: [
      { as: "n", function: "count" },
      { as: "v", function: "sum", field: "views" },
    ],
  });
  let reads = 0;
  let done = -1;
  const unsubscribe = handle.subscribe(() => {
    const rows = handle.get().aggregateRows;
    reads++;
    if (done < 0 && rows !== null && rows[0]?.["category"] === "__end__") {
      check(rows.length === manifest.aggregate.rows, `aggregate frame had ${rows.length} rows`);
      done = now();
    }
  });
  try {
    const deadline = now() + 120_000;
    while (done < 0) {
      check(now() < deadline, "aggregate stream never delivered the end marker");
      check(handle.get().status !== "error", `aggregate errored: ${handle.get().error?.message ?? ""}`);
      await sleep(1);
    }
  } finally {
    unsubscribe();
    session.close();
  }
  return { ms: done - started, reads };
}

async function microAggregateDiff(manifest: FixtureManifest): Promise<BenchResult> {
  const bytes = new Uint8Array(fs.readFileSync(manifest.aggregate.file));
  await aggregateOnce(manifest, bytes);
  const run = await aggregateOnce(manifest, bytes);
  return latencyResult("micro_aggregate_diff", "micro", [], run.ms, manifest.aggregate.frames, "frames", {
    rowsPerFrame: manifest.aggregate.rows,
    snapshotReads: run.reads,
    bytes: bytes.byteLength,
  }, bytes.byteLength);
}

function bookmarkPass(lines: readonly string[], count: number): { ms: number; updates: number; final: string } {
  let current: ParsedBookmark | null = null;
  let updates = 0;
  const mask = lines.length;
  const started = now();
  for (let i = 0; i < count; i++) {
    const candidate = parseBookmark(lines[i % mask]);
    if (candidate !== null && isNewerBookmark(candidate, current)) {
      current = candidate;
      updates++;
    }
  }
  const ms = now() - started;
  return { ms, updates, final: current === null ? "" : `${current.originNode}:${current.seq}:${current.hlc}` };
}

function microBookmark(env: Env, manifest: FixtureManifest): BenchResult {
  const lines = fs.readFileSync(manifest.bookmarks.file, "utf8").split("\n").filter((line) => line.length > 0);
  const count = env.workload.micro.micro_bookmark_observe.count;
  bookmarkPass(lines, Math.floor(count / 10));
  const run = bookmarkPass(lines, count);
  return latencyResult("micro_bookmark_observe", "micro", [], run.ms, count, "observations", { updates: run.updates, final: run.final });
}

function queryPass(env: Env, count: number): { ms: number; bytes: number } {
  const col = createClient({ url: "http://bench.invalid", apiKey: "tsk_bench" }).db("proj_bench", "benchdb").collection(itemsCollection(env.collection));
  const categories = Array.from({ length: env.workload.categories }, (_, i) => `cat-${i}`);
  let bytes = 0;
  const started = now();
  for (let i = 0; i < count; i++) {
    const request = col
      .query()
      .whereEq("category", categories[i % categories.length] ?? "cat-0")
      .whereGte("score", i % 50)
      .whereLt("views", 900)
      .whereIsNotNull("title")
      .sort("score", "desc")
      .sort("views", "asc")
      .limit(20)
      .offset(i % 3)
      .toRequest();
    bytes += JSON.stringify(request).length;
  }
  return { ms: now() - started, bytes };
}

function microQueryBuild(env: Env): BenchResult {
  const count = env.workload.micro.micro_query_build.count;
  queryPass(env, Math.floor(count / 10));
  const run = queryPass(env, count);
  return latencyResult("micro_query_build", "micro", [], run.ms, count, "queries", { jsonBytes: run.bytes }, run.bytes);
}

export async function runMicro(env: Env): Promise<BenchResult[]> {
  const manifest = readManifest(env.fixtures);
  const plan: readonly [string, () => Promise<BenchResult> | BenchResult][] = [
    ["micro_sse_parse", () => microSseParse(env, manifest)],
    ["micro_live_patch", () => microLivePatch(manifest)],
    ["micro_aggregate_diff", () => microAggregateDiff(manifest)],
    ["micro_bookmark_observe", () => microBookmark(env, manifest)],
    ["micro_query_build", () => microQueryBuild(env)],
  ];
  const results: BenchResult[] = [];
  for (const [name, run] of plan) {
    if (env.only !== null && !env.only.has(name)) {
      continue;
    }
    try {
      const result = await run();
      log(`  ${name.padEnd(22)} ${String(result.opsPerSec).padStart(12)} ${result.unit}/s${result.mbPerSec === null ? "" : `  ${result.mbPerSec} MB/s`}`);
      results.push(result);
    } catch (error) {
      log(`  ${name.padEnd(22)} FAILED ${error instanceof Error ? error.message : String(error)}`);
      results.push(failedResult(name, "micro", error));
    }
  }
  return results;
}
