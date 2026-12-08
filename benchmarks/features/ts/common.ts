import fs from "node:fs";
import { createClient, type AnyCollectionDef, type DatabaseClient, type SdkResult, type TerraScaleClient } from "@terrascale/sdk";
import type { FeatureBenchRow, FeatureRunnerReport } from "../lib/report.ts";

const WORKLOAD_SHAPE = {
  docs: [
    "insert",
    "getInclude",
    "updateCas",
    "upsertDelete",
    "concurrentWorkers",
    "concurrentTotal",
    "casContentionWorkers",
    "casContentionOps",
    "largeDocBytes",
    "largeDocRuns",
    "bulkBatches",
    "bulkBatchSize",
    "bulkUpdateDeleteCount",
    "exportLimit",
    "queryCount",
    "queryLimit",
    "cursorPageSize",
    "complexFilterCount",
    "searchCount",
    "aggregateCount",
    "txCount",
  ],
  realtime: ["liveInserts", "liveUpdates", "liveOptimistic", "liveFanoutSubs", "liveFanoutWrites", "sseEvents", "sseResumeEvents", "timeoutMs"],
  storage: [
    "backupDocs",
    "backupRuns",
    "tieringDocs",
    "tieringRuns",
    "filesSmallCount",
    "filesSmallBytes",
    "filesLargeCount",
    "filesLargeBytes",
    "filesParallelWorkers",
    "filesParallelUploads",
  ],
  webhooks: ["deliveries", "timeoutMs"],
  replication: ["causalReads", "bidirectional", "crossNodeLive", "lwwConflicts", "offlineCatchupDocs", "timeoutMs"],
  platform: ["logins", "discoveryCount", "analyticsCount"],
  atlas: [
    "publishRuns",
    "discoveryRequests",
    "discoveryConcurrency",
    "resolveRequests",
    "resolveConcurrency",
    "geoSteerRequests",
    "edgeConcurrentWriters",
    "edgeConcurrentTotal",
    "edgeSdkReads",
    "edgeSdkWrites",
    "failoverProbes",
  ],
} as const;

type WorkloadShape = typeof WORKLOAD_SHAPE;

export type Workload = { readonly version: number; readonly categories: number } & {
  readonly [S in keyof WorkloadShape]: { readonly [K in WorkloadShape[S][number]]: number };
};

export type RegionTally = {
  matched: number;
  mismatched: number;
  missing: number;
  readonly served: Map<string, number>;
};

export type BenchClients = {
  readonly main: TerraScaleClient;
  readonly peer: TerraScaleClient;
  readonly edge: TerraScaleClient;
  readonly anon: TerraScaleClient;
  readonly edgeRegions: RegionTally;
};

export type BenchEnv = {
  readonly url: string;
  readonly peerUrl: string;
  readonly edgeUrl: string;
  readonly atlasUrl: string;
  readonly apiKey: string;
  readonly userToken: string;
  readonly email: string;
  readonly password: string;
  readonly projectId: string;
  readonly mainDb: string;
  readonly backupDb: string;
  readonly tieringDb: string;
  readonly replDb: string;
  readonly sdk: string;
  readonly runTag: string;
  readonly workload: Workload;
  readonly features: ReadonlySet<string> | null;
};

export const WARMUP_RUNS = 3;

export const now = (): number => performance.now();
export const sleep = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));
export const log = (line: string): void => {
  console.log(line);
};

export function envVar(name: string, fallback?: string): string {
  const value = process.env[name];
  if (value !== undefined && value.length > 0) {
    return value;
  }
  if (fallback !== undefined) {
    return fallback;
  }
  throw new Error(`missing required environment variable ${name}`);
}

function validateWorkload(raw: unknown): Workload {
  const problems: string[] = [];
  const root = (typeof raw === "object" && raw !== null ? raw : {}) as Record<string, unknown>;
  const isCount = (value: unknown): boolean => typeof value === "number" && Number.isFinite(value) && value >= 0;
  for (const key of ["version", "categories"]) {
    if (!isCount(root[key])) {
      problems.push(key);
    }
  }
  for (const [section, keys] of Object.entries(WORKLOAD_SHAPE)) {
    const value = root[section];
    const block = (typeof value === "object" && value !== null ? value : {}) as Record<string, unknown>;
    for (const key of keys) {
      if (!isCount(block[key])) {
        problems.push(`${section}.${key}`);
      }
    }
  }
  if (problems.length > 0) {
    throw new Error(`workload is missing or has invalid numeric keys: ${problems.join(", ")}`);
  }
  return root as Workload;
}

export function loadEnv(): BenchEnv {
  const workload = validateWorkload(JSON.parse(fs.readFileSync(envVar("TS_FEAT_WORKLOAD"), "utf8")));
  const rawFeatures = (process.env["TS_FEAT_FILTER"] ?? "").trim();
  const features = rawFeatures.length === 0 ? null : new Set(rawFeatures.split(",").map((s) => s.trim()).filter(Boolean));
  return {
    url: envVar("TS_URL"),
    peerUrl: envVar("TS_PEER_URL"),
    edgeUrl: envVar("TS_EDGE_URL"),
    atlasUrl: envVar("TS_ATLAS_URL"),
    apiKey: envVar("TS_KEY"),
    userToken: envVar("TS_USER_TOKEN"),
    email: envVar("TS_EMAIL"),
    password: envVar("TS_PASSWORD"),
    projectId: envVar("TS_PROJECT"),
    mainDb: envVar("TS_DB_MAIN"),
    backupDb: envVar("TS_DB_BACKUP"),
    tieringDb: envVar("TS_DB_TIERING"),
    replDb: envVar("TS_DB_REPL"),
    sdk: envVar("TS_BENCH_SDK", "ts-bun"),
    runTag: Date.now().toString(36),
    workload,
    features,
  };
}

export function createBenchClients(env: BenchEnv): BenchClients {
  const edgeRegions: RegionTally = { matched: 0, mismatched: 0, missing: 0, served: new Map() };
  const edgeFetch = async (input: string, init?: RequestInit): Promise<Response> => {
    const response = await globalThis.fetch(input, init);
    const colo = new Headers(init?.headers).get("x-debug-cf-colo");
    const served = response.headers.get("x-terrascale-region");
    if (served === null) {
      edgeRegions.missing++;
    } else {
      edgeRegions.served.set(served, (edgeRegions.served.get(served) ?? 0) + 1);
      if (colo === null || colo.toLowerCase() === served.toLowerCase()) {
        edgeRegions.matched++;
      } else {
        edgeRegions.mismatched++;
      }
    }
    return response;
  };
  return {
    main: createClient({ url: env.url, apiKey: env.apiKey, forwardBookmarks: true }),
    peer: createClient({ url: env.peerUrl, apiKey: env.apiKey, forwardBookmarks: true }),
    edge: createClient({ url: env.edgeUrl, apiKey: env.apiKey, fetch: edgeFetch }),
    anon: createClient({ url: env.url }),
    edgeRegions,
  };
}

export function resetRegions(tally: RegionTally): void {
  tally.matched = 0;
  tally.mismatched = 0;
  tally.missing = 0;
  tally.served.clear();
}

export function wantsFeature(env: BenchEnv, feature: string): boolean {
  return env.features === null || env.features.has(feature);
}

export function must<T>(result: SdkResult<T>, label: string): T {
  if (!result.ok) {
    throw new Error(`${label}: ${result.error.code} (${result.error.status ?? "n/a"}): ${result.error.message}`);
  }
  return result.data;
}

export function check(condition: boolean, message: string): void {
  if (!condition) {
    throw new Error(`assertion failed: ${message}`);
  }
}

export async function ensureCollections(db: DatabaseClient, defs: readonly AnyCollectionDef[]): Promise<void> {
  for (const def of defs) {
    const created = await db.createCollection(def);
    if (!created.ok && created.error.code !== "collection_exists") {
      throw new Error(`createCollection ${def.name}: ${created.error.code}: ${created.error.message}`);
    }
  }
}

export async function warm(runs: number, fn: (k: number) => Promise<unknown>): Promise<void> {
  for (let k = 0; k < runs; k++) {
    await fn(k);
  }
}

export async function timed<T>(fn: () => Promise<T>): Promise<{ readonly value: T; readonly ms: number }> {
  const t0 = now();
  const value = await fn();
  return { value, ms: now() - t0 };
}

export function splitEvenly(total: number, workers: number): number[] {
  const safeWorkers = Math.max(1, workers);
  const base = Math.floor(total / safeWorkers);
  const remainder = total % safeWorkers;
  return Array.from({ length: safeWorkers }, (_, w) => base + (w < remainder ? 1 : 0));
}

export async function waitUntil(condition: () => boolean, timeoutMs: number, describe: () => string, pollMs = 2): Promise<void> {
  const deadline = now() + timeoutMs;
  while (!condition()) {
    check(now() < deadline, describe());
    await sleep(pollMs);
  }
}

export function round(value: number, places = 3): number {
  const factor = 10 ** places;
  return Math.round(value * factor) / factor;
}

export function percentile(sorted: readonly number[], p: number): number {
  if (sorted.length === 0) {
    return 0;
  }
  const index = Math.min(sorted.length - 1, Math.max(0, Math.ceil((p / 100) * sorted.length) - 1));
  return sorted[index] ?? 0;
}

export function sum(values: readonly number[]): number {
  return values.reduce((acc, value) => acc + value, 0);
}

export function mean(values: readonly number[]): number {
  return values.length === 0 ? 0 : sum(values) / values.length;
}

type Extra = Record<string, number | string>;

function buildRow(
  feature: string,
  name: string,
  samples: readonly number[],
  totalMs: number,
  ops: number,
  unit: string,
  extra: Extra,
  bytes: number | undefined,
): FeatureBenchRow {
  check(ops > 0, `${name} recorded no operations`);
  const sorted = [...samples].sort((a, b) => a - b);
  const count = sorted.length;
  const avg = mean(sorted);
  const variance = count > 1 ? sorted.reduce((acc, v) => acc + (v - avg) ** 2, 0) / (count - 1) : 0;
  const seconds = Math.max(totalMs / 1000, 1e-6);
  const stat = (value: number): number | null => (count > 0 ? round(value, 3) : null);
  return {
    feature,
    name,
    status: "ok",
    ops,
    totalMs: round(totalMs, 2),
    opsPerSec: round(ops / seconds, 1),
    unit,
    minMs: stat(sorted[0] ?? 0),
    meanMs: stat(avg),
    maxMs: stat(sorted[count - 1] ?? 0),
    stddevMs: stat(Math.sqrt(variance)),
    p50Ms: stat(percentile(sorted, 50)),
    p95Ms: count >= 20 ? round(percentile(sorted, 95), 3) : null,
    p99Ms: count >= 100 ? round(percentile(sorted, 99), 3) : null,
    mbPerSec: bytes === undefined ? null : round(bytes / 1048576 / seconds, 2),
    extra: { samples: count, ...extra },
  };
}

export function seqRow(
  feature: string,
  name: string,
  samples: readonly number[],
  ops: number,
  unit: string,
  extra: Extra = {},
  bytes?: number,
): FeatureBenchRow {
  return buildRow(feature, name, samples, sum(samples), ops, unit, extra, bytes);
}

export function wallRow(
  feature: string,
  name: string,
  samples: readonly number[],
  wallMs: number,
  ops: number,
  unit: string,
  extra: Extra = {},
  bytes?: number,
): FeatureBenchRow {
  return buildRow(feature, name, samples, wallMs, ops, unit, extra, bytes);
}

export function failedRow(feature: string, name: string, error: unknown): FeatureBenchRow {
  return {
    feature,
    name,
    status: "failed",
    ops: 0,
    totalMs: 0,
    opsPerSec: 0,
    unit: "ops",
    minMs: null,
    meanMs: null,
    maxMs: null,
    stddevMs: null,
    p50Ms: null,
    p95Ms: null,
    p99Ms: null,
    mbPerSec: null,
    extra: {},
    error: error instanceof Error ? error.message : String(error),
  };
}

const fmt = (value: number | null): string => (value === null ? "-" : `${value}ms`);

export type Runner = (feature: string, name: string, fn: () => Promise<FeatureBenchRow>) => Promise<FeatureBenchRow | null>;

export function createRunner(rows: FeatureBenchRow[]): Runner {
  return async (feature, name, fn) => {
    try {
      const row = await fn();
      const rate = row.mbPerSec !== null ? `  ${row.mbPerSec}MB/s` : "";
      log(
        `  ${feature.padEnd(12)} ${name.padEnd(28)} ${String(row.opsPerSec).padStart(9)} ${row.unit}/s  p50 ${fmt(row.p50Ms)}  mean ${fmt(row.meanMs)}  p95 ${fmt(row.p95Ms)}${rate}`,
      );
      rows.push(row);
      return row;
    } catch (error) {
      log(`  ${feature.padEnd(12)} ${name.padEnd(28)} FAILED ${error instanceof Error ? error.message : String(error)}`);
      rows.push(failedRow(feature, name, error));
      return null;
    }
  };
}

export function runtimeInfo(): FeatureRunnerReport["runtime"] {
  const bun = (globalThis as { Bun?: { version?: string } }).Bun;
  if (bun?.version !== undefined) {
    return { name: "bun", version: bun.version, platform: process.platform, arch: process.arch };
  }
  return { name: "node", version: process.version.replace(/^v/, ""), platform: process.platform, arch: process.arch };
}

export function emitReport(report: FeatureRunnerReport): void {
  process.stdout.write(`@@RESULT ${JSON.stringify(report)}\n`);
}
