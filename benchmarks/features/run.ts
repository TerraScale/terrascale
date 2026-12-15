import { spawn, spawnSync, type ChildProcess } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { parseArgs } from "node:util";
import { atlasWorkloadOf, catchupWorkloadOf, runAtlasBenchmarks, runOfflineCatchup } from "./lib/atlas-bench.ts";
import { WorkerdAtlas } from "./lib/atlas-workerd.ts";
import { BenchCluster, REPLICATION_INTERVAL_MS } from "./lib/cluster.ts";
import { renderFeatureTable, type FeatureRunnerReport, type RunnerOutcome } from "./lib/report.ts";
import { apiCall, createFeatureTenant, eventDocumentId, expectApi, itemIds, openEventStream, type Tenant } from "./lib/setup.ts";

const ROOT = import.meta.dirname;
const REPO = path.resolve(ROOT, "..", "..");
const DEFAULT_WORKER_DIR = path.resolve(REPO, "..", "ts-orchestrator", "worker");
const ALL_SDKS = ["ts-bun", "ts-node", "csharp"] as const;
type SdkName = (typeof ALL_SDKS)[number];

type Options = {
  readonly sdks: readonly SdkName[];
  readonly competitors: string;
  readonly features: string;
  readonly quick: boolean;
  readonly workerDir: string;
  readonly out: string;
  readonly runs: number;
  readonly alternate: boolean;
};

function parseOptions(): Options {
  const { values } = parseArgs({
    options: {
      sdks: { type: "string", default: "ts-bun,csharp" },
      competitors: { type: "string", default: "" },
      features: { type: "string", default: "" },
      quick: { type: "boolean", default: false },
      "worker-dir": { type: "string", default: DEFAULT_WORKER_DIR },
      out: { type: "string", default: path.join(ROOT, "results.json") },
      runs: { type: "string", default: "1" },
      alternate: { type: "boolean", default: false },
    },
    strict: true,
  });
  const rawSdks = (values.sdks ?? "").trim();
  const sdks: SdkName[] =
    rawSdks === "none" || rawSdks === ""
      ? []
      : (rawSdks
          .split(",")
          .map((s) => s.trim())
          .filter((s) => s.length > 0) as SdkName[]);
  const unknown = sdks.filter((s) => !(ALL_SDKS as readonly string[]).includes(s));
  if (unknown.length > 0) {
    throw new Error(`--sdks accepts ${ALL_SDKS.join(",")}|none (unknown: ${unknown.join(",")})`);
  }
  const runs = Number(values.runs ?? "1");
  if (!Number.isSafeInteger(runs) || runs < 1 || runs > 50) {
    throw new Error(`--runs must be an integer between 1 and 50 (got ${values.runs ?? ""})`);
  }
  return {
    sdks,
    competitors: (values.competitors ?? "").trim(),
    runs,
    alternate: values.alternate ?? false,
    features: (values.features ?? "").trim(),
    quick: values.quick ?? false,
    workerDir: path.resolve(values["worker-dir"] ?? DEFAULT_WORKER_DIR),
    out: path.resolve(process.cwd(), values.out ?? path.join(ROOT, "results.json")),
  };
}

function dotnetEnv(): NodeJS.ProcessEnv {
  const env: NodeJS.ProcessEnv = { ...process.env, DOTNET_NOLOGO: "1", DOTNET_CLI_TELEMETRY_OPTOUT: "1" };
  const version = spawnSync("dotnet", ["--version"], { encoding: "utf8", env });
  const major = Number((version.stdout ?? "").trim().split(".")[0]);
  const fallback = path.join(os.homedir(), ".local", "share", "mise", "dotnet-root");
  if ((!(major >= 11) || version.status !== 0) && fs.existsSync(fallback)) {
    env["DOTNET_ROOT"] = fallback;
    env["PATH"] = `${fallback}${path.delimiter}${env["PATH"] ?? ""}`;
  }
  return env;
}

function versionOf(command: string, args: readonly string[], env?: NodeJS.ProcessEnv): string {
  const result = spawnSync(command, args, { encoding: "utf8", env: env ?? process.env });
  return result.status === 0 ? ((result.stdout ?? "").trim().split("\n")[0] ?? "") : "unavailable";
}

function step(label: string, command: string, args: readonly string[], cwd: string, env?: NodeJS.ProcessEnv): void {
  console.log(`  $ ${label}`);
  const result = spawnSync(command, args, { cwd, env: env ?? process.env, stdio: ["ignore", "inherit", "inherit"] });
  if (result.status !== 0) {
    throw new Error(`${label} failed with exit code ${result.status ?? "null"}`);
  }
}

function prepareTs(): void {
  const sdk = path.join(REPO, "sdk", "ts");
  const target = path.join(ROOT, "ts", "node_modules", "@terrascale", "sdk");
  if (!fs.existsSync(path.join(sdk, "node_modules", "typescript", "bin", "tsc"))) {
    step("bun install (sdk/ts)", "bun", ["install"], sdk);
  }
  fs.rmSync(target, { recursive: true, force: true });
  fs.mkdirSync(target, { recursive: true });
  step(
    "tsc sdk/ts -> benchmarks/features/ts/node_modules/@terrascale/sdk",
    process.execPath.includes("bun") ? "bun" : "node",
    [path.join(sdk, "node_modules", "typescript", "bin", "tsc"), "-p", path.join(sdk, "tsconfig.json"), "--outDir", path.join(target, "dist")],
    ROOT,
  );
  fs.copyFileSync(path.join(sdk, "package.json"), path.join(target, "package.json"));
}

function prepareCsharp(env: NodeJS.ProcessEnv): string {
  const project = path.join(ROOT, "csharp", "FeatureBench.csproj");
  const artifacts = path.join(ROOT, ".cache", "artifacts");
  step(
    "dotnet build benchmarks/features/csharp (Release)",
    "dotnet",
    ["build", project, "-c", "Release", "--nologo", "-v", "quiet", "--artifacts-path", artifacts],
    ROOT,
    env,
  );
  const dll = path.join(artifacts, "bin", "FeatureBench", "release", "TerraScaleFeatureBench.dll");
  if (!fs.existsSync(dll)) {
    throw new Error(`build produced no ${dll}`);
  }
  return dll;
}

function scaledWorkload(base: Record<string, unknown>, quick: boolean): Record<string, unknown> {
  if (!quick) {
    return base;
  }
  return {
    ...base,
    docs: {
      insert: 30,
      getInclude: 40,
      updateCas: 25,
      upsertDelete: 15,
      concurrentWorkers: 16,
      concurrentTotal: 80,
      casContentionWorkers: 6,
      casContentionOps: 24,
      largeDocBytes: 32768,
      largeDocRuns: 10,
      bulkBatches: 2,
      bulkBatchSize: 100,
      bulkUpdateDeleteCount: 40,
      exportLimit: 200,
      queryCount: 30,
      queryLimit: 20,
      cursorPageSize: 50,
      complexFilterCount: 20,
      searchCount: 20,
      aggregateCount: 20,
      txCount: 15,
    },
    realtime: {
      liveInserts: 10,
      liveUpdates: 10,
      liveOptimistic: 8,
      liveFanoutSubs: 4,
      liveFanoutWrites: 10,
      sseEvents: 12,
      sseResumeEvents: 8,
      timeoutMs: 20_000,
    },
    storage: {
      backupDocs: 120,
      backupRuns: 2,
      tieringDocs: 100,
      tieringRuns: 2,
      filesSmallCount: 15,
      filesSmallBytes: 8192,
      filesLargeCount: 4,
      filesLargeBytes: 262144,
      filesParallelWorkers: 4,
      filesParallelUploads: 16,
    },
    webhooks: { deliveries: 8, timeoutMs: 15_000 },
    replication: { causalReads: 10, bidirectional: 8, crossNodeLive: 6, lwwConflicts: 6, offlineCatchupDocs: 12, timeoutMs: 15_000 },
    platform: { logins: 8, discoveryCount: 20, analyticsCount: 15 },
    atlas: {
      publishRuns: 15,
      discoveryRequests: 100,
      discoveryConcurrency: 8,
      resolveRequests: 80,
      resolveConcurrency: 8,
      geoSteerRequests: 30,
      edgeConcurrentWriters: 8,
      edgeConcurrentTotal: 48,
      edgeSdkReads: 30,
      edgeSdkWrites: 12,
      failoverProbes: 8,
    },
  };
}

const activeChildren = new Set<ChildProcess>();

function runRunner(
  label: string,
  command: string,
  args: readonly string[],
  cwd: string,
  env: NodeJS.ProcessEnv,
  timeoutMs: number,
): Promise<{ code: number; report: FeatureRunnerReport | null; parseError: string | null }> {
  return new Promise((resolve) => {
    console.log(`\n▶ ${label}`);
    const child = spawn(command, args, { cwd, env, stdio: ["ignore", "pipe", "pipe"] });
    activeChildren.add(child);
    let report: FeatureRunnerReport | null = null;
    let parseError: string | null = null;
    let buffer = "";
    let settled = false;
    const absorb = (line: string): void => {
      if (line.startsWith("@@RESULT ")) {
        try {
          const parsed: unknown = JSON.parse(line.slice(9));
          if (typeof parsed !== "object" || parsed === null || !Array.isArray((parsed as { benchmarks?: unknown }).benchmarks)) {
            throw new Error("result is not a runner report object");
          }
          report = parsed as FeatureRunnerReport;
        } catch (error) {
          parseError = error instanceof Error ? error.message : String(error);
          console.log(`  ${label}: malformed @@RESULT line (${parseError})`);
        }
      } else if (line.trim().length > 0) {
        console.log(`  ${line}`);
      }
    };
    const finish = (code: number): void => {
      if (settled) {
        return;
      }
      settled = true;
      clearTimeout(timer);
      activeChildren.delete(child);
      if (buffer.length > 0) {
        absorb(buffer);
        buffer = "";
      }
      resolve({ code, report, parseError });
    };
    const timer = setTimeout(() => {
      console.log(`  ${label} timed out after ${timeoutMs}ms, killing`);
      child.kill("SIGKILL");
    }, timeoutMs);
    child.stdout.on("data", (chunk: Buffer) => {
      buffer += chunk.toString("utf8");
      let index = buffer.indexOf("\n");
      while (index >= 0) {
        const line = buffer.slice(0, index);
        buffer = buffer.slice(index + 1);
        absorb(line);
        index = buffer.indexOf("\n");
      }
    });
    child.stderr.on("data", (chunk: Buffer) => process.stdout.write(chunk.toString("utf8").replace(/^/gm, "  ")));
    child.on("error", (error) => {
      console.log(`  ${label} failed to spawn: ${error.message}`);
      finish(127);
    });
    child.on("close", (code) => finish(code ?? 1));
  });
}

function runnerEnv(
  base: NodeJS.ProcessEnv,
  tenant: Tenant,
  sdk: string,
  workloadPath: string,
  features: string,
): NodeJS.ProcessEnv {
  return {
    ...base,
    TS_URL: tenant.url,
    TS_PEER_URL: tenant.peerUrl,
    TS_EDGE_URL: tenant.edgeUrl,
    TS_ATLAS_URL: tenant.atlasUrl,
    TS_KEY: tenant.apiKey,
    TS_USER_TOKEN: tenant.userToken,
    TS_EMAIL: tenant.email,
    TS_PASSWORD: tenant.password,
    TS_PROJECT: tenant.projectId,
    TS_DB_MAIN: tenant.mainDb,
    TS_DB_BACKUP: tenant.backupDb,
    TS_DB_TIERING: tenant.tieringDb,
    TS_DB_REPL: tenant.replDb,
    TS_BENCH_SDK: sdk,
    TS_FEAT_WORKLOAD: workloadPath,
    TS_FEAT_FILTER: features,
  };
}

async function warmupServer(cluster: BenchCluster, atlas: WorkerdAtlas | null): Promise<Record<string, number>> {
  const started = performance.now();
  const tenant = await createFeatureTenant(cluster.gruInfo.url, cluster.fraInfo.url, atlas?.edgeUrl ?? cluster.gruInfo.url, atlas?.atlasUrl ?? "", "warmup");
  const login = await apiCall(tenant.url, "POST", "/auth/login", null, { email: tenant.email, password: tenant.password });
  if (login.status >= 300) {
    throw new Error(`warmup login -> ${login.status}: ${login.text.slice(0, 200)}`);
  }
  const base = `/projects/${tenant.projectId}/databases/${tenant.mainDb}`;
  const col = `${base}/collections/warm`;
  const authorsCol = `${base}/collections/warm_authors`;
  const articlesCol = `${base}/collections/warm_articles`;
  await expectApi(tenant.url, "POST", `${base}/collections`, tenant.apiKey, 201, { name: "warm", mode: "Schemaless" });
  await expectApi(tenant.url, "POST", `${base}/collections`, tenant.apiKey, 201, {
    name: "warm_authors",
    mode: "Schema",
    fields: [
      { name: "name", type: "Text", required: true, minLength: 1, maxLength: 120 },
      { name: "email", type: "Text", required: true, unique: true },
      { name: "region", type: "Text", required: true },
    ],
  });
  await expectApi(tenant.url, "POST", `${base}/collections`, tenant.apiKey, 201, {
    name: "warm_articles",
    mode: "Hybrid",
    fields: [
      { name: "title", type: "Text", required: true, maxLength: 200, searchable: true },
      { name: "body", type: "Text", required: true, maxLength: 2000, searchable: true },
      { name: "category", type: "Text", required: true },
      { name: "score", type: "Whole", required: true, min: 0 },
      { name: "views", type: "Whole", min: 0, defaultValue: "0" },
      { name: "published", type: "Bool" },
      { name: "rating", type: "Real", min: 0, max: 5 },
      { name: "author_id", type: "Ref", required: true, refCollection: "warm_authors", onDelete: "Cascade" },
    ],
    indexes: [
      { name: "by_category_score", fields: ["category", "score"] },
      { name: "by_author", fields: ["author_id"] },
    ],
  });
  const live = await openEventStream(`${tenant.url}${base}/live`, tenant.apiKey, { json: { queries: { warm: { collection: "warm", total: true } } } });
  const events = await openEventStream(`${tenant.url}${col}/events`, tenant.apiKey);
  let peerLive: Awaited<ReturnType<typeof openEventStream>> | null = null;
  try {
    await live.until(() => live.events.length > 0, 10_000, "warmup live initial frame");
    for (let i = 0; i < 40; i++) {
      await expectApi(tenant.url, "POST", `${col}/documents`, tenant.apiKey, 201, { id: `w_${i}`, n: i, tag: i % 2 === 0 ? "even" : "odd" });
    }
    await Promise.all(
      Array.from({ length: 8 }, (_, w) =>
        (async () => {
          for (let i = 0; i < 10; i++) {
            await expectApi(tenant.url, "POST", `${col}/documents`, tenant.apiKey, 201, { id: `wc_${w}_${i}`, n: i });
          }
        })(),
      ),
    );
    for (let i = 0; i < 40; i++) {
      await expectApi(tenant.url, "GET", `${col}/documents/w_${i}`, tenant.apiKey, 200);
      await expectApi(tenant.url, "PATCH", `${col}/documents/w_${i}`, tenant.apiKey, 200, { n: i + 100 });
    }
    for (let i = 0; i < 20; i++) {
      await expectApi(tenant.url, "POST", `${col}/query`, tenant.apiKey, 200, { limit: 20 });
    }
    await expectApi(tenant.url, "POST", `${col}/bulk/insert`, tenant.apiKey, 201, {
      documents: Array.from({ length: 200 }, (_, i) => ({ id: `wb_${i}`, n: i, payload: "warmup bulk payload" })),
    });
    for (let i = 0; i < 5; i++) {
      await expectApi(tenant.url, "POST", `${base}/transactions`, tenant.apiKey, 200, {
        operations: [{ op: "Create", collection: "warm", id: `wt_${i}`, data: { n: i } }],
      });
    }
    const warmAuthorIds: string[] = [];
    for (let i = 0; i < 4; i++) {
      const author = await expectApi(tenant.url, "POST", `${authorsCol}/documents`, tenant.apiKey, 201, {
        name: `Warm Author ${i}`,
        email: `warm-author-${i}@example.com`,
        region: i % 2 === 0 ? "gru" : "fra",
      });
      const authorId = typeof author["id"] === "string" ? author["id"] : "";
      if (authorId.length === 0) {
        throw new Error(`warmup: author ${i} missing id`);
      }
      warmAuthorIds.push(authorId);
    }
    const dupAuthor = await apiCall(tenant.url, "POST", `${authorsCol}/documents`, tenant.apiKey, {
      name: "Warm Dup",
      email: "warm-author-0@example.com",
      region: "gru",
    });
    if (dupAuthor.status < 400 || dupAuthor.status >= 500) {
      throw new Error(`warmup unique check -> ${dupAuthor.status}`);
    }
    const makeWarmArticle = (i: number) => ({
      title: `Warmup Article ${i}: distributed sqlite causal consistency`,
      body: `Warmup body ${i} covering distributed sqlite fulltext bm25 search and relational include queries.`,
      category: `cat-${i % 4}`,
      score: (i * 37) % 1000,
      views: i % 50,
      published: i % 5 !== 0,
      rating: ((i % 50) + 1) / 10,
      author_id: warmAuthorIds[i % warmAuthorIds.length] ?? "",
    });
    const orphanArticle = await apiCall(tenant.url, "POST", `${articlesCol}/documents`, tenant.apiKey, {
      ...makeWarmArticle(0),
      author_id: "missing_warm_author",
    });
    if (orphanArticle.status < 400 || orphanArticle.status >= 500) {
      throw new Error(`warmup fk check -> ${orphanArticle.status}`);
    }
    const warmArticleIds: string[] = [];
    for (let i = 0; i < 40; i++) {
      const doc = await expectApi(tenant.url, "POST", `${articlesCol}/documents`, tenant.apiKey, 201, makeWarmArticle(i));
      const id = typeof doc["id"] === "string" ? doc["id"] : "";
      if (id.length === 0) {
        throw new Error(`warmup: article ${i} missing id`);
      }
      warmArticleIds.push(id);
    }
    await expectApi(tenant.url, "POST", `${articlesCol}/bulk/insert`, tenant.apiKey, 201, {
      documents: Array.from({ length: 100 }, (_, i) => makeWarmArticle(100 + i)),
    });
    for (let i = 0; i < 20; i++) {
      const id = warmArticleIds[i % warmArticleIds.length] ?? "";
      const doc = await expectApi(tenant.url, "GET", `${articlesCol}/documents/${id}?include=author`, tenant.apiKey, 200);
      const updatedAt = typeof doc["updatedAt"] === "string" ? doc["updatedAt"] : "";
      if (updatedAt.length === 0) {
        throw new Error(`warmup: article ${id} missing updatedAt`);
      }
      await expectApi(
        tenant.url,
        "PATCH",
        `${articlesCol}/documents/${id}?expectedUpdatedAt=${encodeURIComponent(updatedAt)}`,
        tenant.apiKey,
        200,
        { views: 1000 + i, $unset: ["rating"] },
      );
    }
    for (let i = 0; i < 15; i++) {
      await expectApi(tenant.url, "POST", `${articlesCol}/query`, tenant.apiKey, 200, {
        where: { op: "Eq", field: "category", value: `cat-${i % 4}` },
        include: [{ relation: "author" }],
        sort: [{ field: "score", direction: "Desc" }],
        limit: 20,
      });
      await expectApi(tenant.url, "POST", `${articlesCol}/search`, tenant.apiKey, 200, {
        query: "distributed sqlite",
        where: { op: "Eq", field: "published", value: true },
        limit: 15,
      });
      await expectApi(tenant.url, "POST", `${articlesCol}/aggregate`, tenant.apiKey, 200, {
        where: { op: "Eq", field: "published", value: true },
        groupBy: ["category"],
        metrics: [
          { as: "docs", function: "Count" },
          { as: "total_views", function: "Sum", field: "views" },
          { as: "avg_score", function: "Avg", field: "score" },
          { as: "max_score", function: "Max", field: "score" },
        ],
      });
    }
    await expectApi(tenant.url, "POST", `${col}/documents`, tenant.apiKey, 201, { id: "w_live_probe", n: -1 });
    await events.until(() => events.events.some((e) => eventDocumentId(e) === "w_live_probe"), 10_000, "warmup change event");
    await live.until(() => live.events.some((e) => e.data.includes("w_live_probe")), 10_000, "warmup live frame");
    const deadline = Date.now() + 15_000;
    let replicated = 0;
    while (Date.now() < deadline) {
      const res = await apiCall(tenant.peerUrl, "POST", `${col}/query`, tenant.apiKey, { limit: 20 });
      replicated = res.status === 200 ? itemIds(res.json).length : 0;
      if (replicated > 0) {
        break;
      }
      await new Promise((resolve) => setTimeout(resolve, 100));
    }
    if (replicated === 0) {
      throw new Error("warmup: fra-1 never served replicated warmup documents");
    }
    peerLive = await openEventStream(`${tenant.peerUrl}${base}/live`, tenant.apiKey, {
      json: { queries: { warm: { collection: "warm", total: true } } },
    });
    await peerLive.until(() => peerLive !== null && peerLive.events.length > 0, 10_000, "warmup peer live initial frame");
    await expectApi(tenant.url, "POST", `${col}/documents`, tenant.apiKey, 201, { id: "w_peer_live_probe", n: -2 });
    await peerLive.until(
      () => peerLive !== null && peerLive.events.some((e) => e.data.includes("w_peer_live_probe")),
      15_000,
      "warmup peer live replicated frame",
    );
    for (let i = 0; i < 10; i++) {
      await expectApi(tenant.peerUrl, "POST", `${col}/documents`, tenant.apiKey, 201, { id: `wf_${i}`, n: i });
      await expectApi(tenant.peerUrl, "GET", `${col}/documents/wf_${i}`, tenant.apiKey, 200);
    }
    if (atlas !== null) {
      for (let i = 0; i < 10; i++) {
        const res = await fetch(`${atlas.edgeUrl}/ready`, { headers: { "X-Debug-Cf-Colo": "GRU", "X-Debug-Cf-Lat": "-23.55", "X-Debug-Cf-Lon": "-46.63" }, signal: AbortSignal.timeout(5_000) });
        await res.arrayBuffer();
        if (res.status !== 200) {
          throw new Error(`warmup edge /ready -> ${res.status}`);
        }
      }
    }
  } finally {
    peerLive?.close();
    live.close();
    events.close();
  }
  return { warmupMs: Math.round(performance.now() - started) };
}

function wanted(features: string, name: string): boolean {
  return features.length === 0 || features.split(",").map((s) => s.trim()).includes(name);
}

async function main(): Promise<number> {
  const opts = parseOptions();
  const dotnet = dotnetEnv();
  const rawWorkload = JSON.parse(fs.readFileSync(path.join(ROOT, "workload.json"), "utf8")) as Record<string, unknown>;
  const workload = scaledWorkload(rawWorkload, opts.quick);
  const workloadTmpDir = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-feat-workload-"));

  let cluster: BenchCluster | null = null;
  let atlas: WorkerdAtlas | null = null;
  let stopping: Promise<void> | null = null;
  const stopAll = (): Promise<void> => {
    stopping ??= (async () => {
      for (const child of activeChildren) {
        child.kill("SIGKILL");
      }
      const results = await Promise.allSettled([atlas?.stop(), cluster?.stop()]);
      for (const result of results) {
        if (result.status === "rejected") {
          console.error(`  cleanup failed: ${result.reason instanceof Error ? result.reason.message : String(result.reason)}`);
        }
      }
      fs.rmSync(workloadTmpDir, { recursive: true, force: true });
    })();
    return stopping;
  };
  const onSignal = (signal: NodeJS.Signals): void => {
    console.log(`\nreceived ${signal}, stopping runners, cluster and workerd`);
    void stopAll().finally(() => process.exit(130));
  };
  process.once("SIGINT", onSignal);
  process.once("SIGTERM", onSignal);

  const startedAt = new Date().toISOString();
  const outcomes: (RunnerOutcome & { readonly run: number })[] = [];
  const orders: string[][] = [];
  let warmup: Record<string, number> = {};
  let workerdVersion = "unavailable";

  try {
    const workloadPath = path.join(workloadTmpDir, "workload.json");
    fs.writeFileSync(workloadPath, `${JSON.stringify(workload, null, 2)}\n`);
    console.log("TerraScale full-feature real-world benchmark suite");
    console.log(
      `  sdks ${opts.sdks.length > 0 ? opts.sdks.join(",") : "none"}  quick ${opts.quick}  runs ${opts.runs}  alternate ${opts.alternate}  features ${opts.features || "all"}`,
    );
    if (opts.sdks.some((s) => s.startsWith("ts-"))) {
      prepareTs();
    }
    const csharpDll = opts.sdks.includes("csharp") ? prepareCsharp(dotnet) : "";

    cluster = await BenchCluster.create();
    const hasWorker = fs.existsSync(path.join(opts.workerDir, "src", "index.ts"));
    atlas = hasWorker ? await WorkerdAtlas.create(opts.workerDir) : null;
    const c = cluster;
    const a = atlas;
    if (a !== null) {
      workerdVersion = a.workerdVersion;
      await Promise.all([c.start(30_000), a.start(20_000)]);
      console.log(`  cluster gru=${c.gruInfo.url} fra=${c.fraInfo.url}`);
      console.log(`  atlas   ${a.atlasUrl}  edge=${a.edgeUrl}  (${a.workerdVersion})`);
      await a.publish({ topology: a.buildTopology(c.gruInfo, c.fraInfo) });
    } else {
      await c.start(30_000);
      console.log(`  cluster gru=${c.gruInfo.url} fra=${c.fraInfo.url} (direct, no worker atlas)`);
    }

    console.log("\n▶ server warmup (throwaway tenant: inserts, gets, queries, bulk, tx, live + SSE, replication)");
    warmup = await warmupServer(c, a);
    console.log(`  warmup completed in ${warmup["warmupMs"] ?? 0}ms`);

    let lastTenant: Tenant | null = null;
    const effectiveFeatures = a === null && opts.features.length === 0
      ? "doc_api,query_search,transactions,realtime,backups,tiering,files,webhooks,replication,platform"
      : opts.features;
    for (let run = 1; run <= opts.runs; run++) {
      const order = opts.alternate && run % 2 === 0 ? [...opts.sdks].reverse() : [...opts.sdks];
      orders.push(order);
      if (opts.runs > 1) {
        console.log(`\n=== run ${run}/${opts.runs}: ${order.join(" -> ") || "no sdks"} ===`);
      }
      for (const sdk of order) {
        const tag = `${sdk.replace(/[^a-z0-9]/g, "_")}_r${run}`;
        const tenant = await createFeatureTenant(c.gruInfo.url, c.fraInfo.url, a?.edgeUrl ?? c.gruInfo.url, a?.atlasUrl ?? c.gruInfo.url, tag);
        lastTenant = tenant;
        if (a !== null) {
          const updated = Math.floor(Date.now() / 1000) + 1;
          await a.publish({
            placements: [tenant.mainDb, tenant.backupDb, tenant.tieringDb].map((database) => ({ project: tenant.projectId, database, region: "gru", updated })),
          });
        }
        const env = runnerEnv(sdk === "csharp" ? dotnet : process.env, tenant, sdk, workloadPath, effectiveFeatures);
        const label = opts.runs > 1 ? `${sdk}#${run}` : sdk;
        const res =
          sdk === "csharp"
            ? await runRunner(`${label}: .NET 11 SDK feature benchmarks`, "dotnet", [csharpDll], path.join(ROOT, "csharp"), env, 600_000)
            : await runRunner(
                `${label}: TypeScript SDK feature benchmarks`,
                sdk === "ts-bun" ? "bun" : "node",
                sdk === "ts-bun" ? ["run", "bench.ts"] : ["bench.ts"],
                path.join(ROOT, "ts"),
                env,
                600_000,
              );
        const failed = res.code !== 0 || res.report === null || res.report.benchmarks.some((b) => b.status === "failed");
        outcomes.push({
          sdk: label,
          run,
          status: failed ? "failed" : "ok",
          ...(res.parseError === null ? {} : { reason: `malformed @@RESULT: ${res.parseError}` }),
          report: res.report,
          exitCode: res.code,
        });
      }
    }

    const wantAtlas = a !== null && wanted(opts.features, "atlas");
    const wantCatchup = wanted(opts.features, "replication");
    if (wantAtlas || wantCatchup) {
      const harnessTenant = lastTenant ?? (await createFeatureTenant(c.gruInfo.url, c.fraInfo.url, a?.edgeUrl ?? c.gruInfo.url, a?.atlasUrl ?? c.gruInfo.url, "atlas"));
      if (wantAtlas && a !== null) {
        try {
          await a.publish({ topology: a.buildTopology(c.gruInfo, c.fraInfo) });
          const atlasReport = await runAtlasBenchmarks(a, c, harnessTenant, atlasWorkloadOf(workload["atlas"]));
          const failed = atlasReport.benchmarks.some((b) => b.status === "failed");
          outcomes.push({ sdk: "workerd-atlas", run: 0, status: failed ? "failed" : "ok", report: atlasReport, exitCode: failed ? 1 : 0 });
        } catch (error) {
          const reason = error instanceof Error ? error.message : String(error);
          console.log(`  workerd-atlas aborted: ${reason}`);
          outcomes.push({ sdk: "workerd-atlas", run: 0, status: "failed", reason, report: null, exitCode: 1 });
        }
      }
      if (wantCatchup) {
        const catchupStarted = new Date().toISOString();
        console.log("\n▶ cluster-harness: offline replica catch-up");
        const row = await runOfflineCatchup(c, harnessTenant, catchupWorkloadOf(workload["replication"]));
        outcomes.push({
          sdk: "cluster-harness",
          run: 0,
          status: row.status === "ok" ? "ok" : "failed",
          report: {
            sdk: "cluster-harness",
            runtime: { name: process.versions.bun === undefined ? "node" : "bun", version: process.versions.bun ?? process.versions.node },
            startedAt: catchupStarted,
            finishedAt: new Date().toISOString(),
            benchmarks: [row],
          },
          exitCode: row.status === "ok" ? 0 : 1,
        });
      }
    }
  } finally {
    await stopAll();
    process.off("SIGINT", onSignal);
    process.off("SIGTERM", onSignal);
  }

  if (opts.competitors.length > 0 && opts.competitors !== "none") {
    const compOutDir = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-comp-out-"));
    const compOut = path.join(compOutDir, "competitors.json");
    try {
      const compArgs = [
        "run",
        path.join(ROOT, "competitors", "run-competitors.ts"),
        "--competitors",
        opts.competitors,
        "--workload",
        path.join(ROOT, "workload.json"),
        "--out",
        compOut,
        ...(opts.quick ? ["--quick"] : []),
      ];
      const runtime = process.execPath.includes("bun") ? "bun" : "bun";
      const res = spawnSync(runtime, compArgs, { cwd: path.join(ROOT, "competitors"), stdio: "inherit" });
      if (fs.existsSync(compOut)) {
        const parsed = JSON.parse(fs.readFileSync(compOut, "utf8")) as { reports?: readonly FeatureRunnerReport[] };
        for (const report of parsed.reports ?? []) {
          const failed = report.benchmarks.some((b) => b.status === "failed");
          outcomes.push({ sdk: report.sdk, run: 0, status: failed ? "failed" : "ok", report, exitCode: failed ? 1 : 0 });
        }
      } else if (res.status !== 0) {
        outcomes.push({ sdk: "competitors", run: 0, status: "failed", reason: `exit ${res.status ?? "null"}`, report: null, exitCode: res.status ?? 1 });
      }
    } finally {
      fs.rmSync(compOutDir, { recursive: true, force: true });
    }
  }

  const finishedAt = new Date().toISOString();
  const document = {
    schemaVersion: 2,
    startedAt,
    finishedAt,
    quick: opts.quick,
    environment: {
      replicationIntervalMs: REPLICATION_INTERVAL_MS,
      sharedHost: true,
      warmupCompleted: warmup["warmupMs"] !== undefined,
      warmupMs: warmup["warmupMs"] ?? 0,
      runs: opts.runs,
      alternate: opts.alternate,
      sdkOrders: orders,
    },
    host: {
      platform: process.platform,
      arch: process.arch,
      cpus: os.cpus().length,
      cpuModel: os.cpus()[0]?.model ?? "unknown",
      memoryGb: Math.round(os.totalmem() / 1073741824),
    },
    toolchain: {
      bun: versionOf("bun", ["--version"]),
      node: versionOf("node", ["--version"]),
      dotnet: versionOf("dotnet", ["--version"], dotnet),
      workerd: workerdVersion,
    },
    topology:
      atlas !== null
        ? "2-node TerraScale cluster (gru-1 <-> fra-1 replication + S3 tiering/backups + webhooks) + workerd (celld) Worker Atlas & Edge router"
        : "2-node TerraScale cluster (gru-1 <-> fra-1 replication + S3 tiering/backups + webhooks)",
    workload,
    runners: outcomes,
  };

  fs.mkdirSync(path.dirname(opts.out), { recursive: true });
  fs.writeFileSync(opts.out, `${JSON.stringify(document, null, 2)}\n`);
  console.log(`\n${renderFeatureTable(outcomes)}\n\nwrote ${opts.out}`);
  return outcomes.some((o) => o.status === "failed") ? 1 : 0;
}

process.exitCode = await main().catch((error: unknown) => {
  console.error(error instanceof Error ? (error.stack ?? error.message) : String(error));
  return 1;
});
