import fs from "node:fs";
import path from "node:path";

export type BenchKind = "real" | "micro";

export type BenchResult = {
  readonly name: string;
  readonly kind: BenchKind;
  readonly status: "ok" | "failed" | "skipped";
  readonly ops: number;
  readonly totalMs: number;
  readonly opsPerSec: number;
  readonly unit: string;
  readonly p50Ms: number | null;
  readonly p95Ms: number | null;
  readonly p99Ms: number | null;
  readonly mbPerSec: number | null;
  readonly extra: Record<string, number | string>;
  readonly error?: string;
};

export type E2eStep = {
  readonly name: string;
  readonly ok: boolean;
  readonly ms: number;
  readonly detail?: string;
};

export type RunnerReport = {
  readonly sdk: string;
  readonly suite: "bench" | "e2e";
  readonly runtime: { readonly name: string; readonly version: string; readonly platform: string; readonly arch: string };
  readonly startedAt: string;
  readonly finishedAt: string;
  readonly benchmarks: readonly BenchResult[];
  readonly e2e: { readonly passed: number; readonly failed: number; readonly steps: readonly E2eStep[] } | null;
};

export type Env = {
  readonly url: string;
  readonly apiKey: string;
  readonly userToken: string;
  readonly projectId: string;
  readonly database: string;
  readonly collection: string;
  readonly fixtures: string;
  readonly workload: Workload;
  readonly sdk: string;
  readonly only: ReadonlySet<string> | null;
};

export type Workload = {
  readonly categories: number;
  readonly real: {
    readonly crud_seq_insert: { readonly count: number };
    readonly crud_seq_get: { readonly count: number };
    readonly crud_seq_update: { readonly count: number };
    readonly crud_concurrent_32: { readonly workers: number; readonly total: number };
    readonly bulk_insert_250: { readonly batches: number; readonly batchSize: number };
    readonly query_filtered_sort: { readonly count: number; readonly limit: number };
    readonly cursor_stream_1000: { readonly docs: number; readonly limit: number };
    readonly live_e2e_delivery: { readonly inserts: number; readonly updates: number; readonly timeoutMs: number };
  };
  readonly micro: {
    readonly micro_sse_parse: { readonly frames: number; readonly chunkBytes: number };
    readonly micro_live_patch: { readonly deltas: number; readonly rows: number };
    readonly micro_aggregate_diff: { readonly frames: number; readonly rows: number };
    readonly micro_bookmark_observe: { readonly count: number; readonly distinct: number };
    readonly micro_query_build: { readonly count: number };
  };
};

export type FixtureManifest = {
  readonly sse: { readonly file: string; readonly bytes: number; readonly frames: number; readonly collection: string };
  readonly live: { readonly file: string; readonly bytes: number; readonly deltas: number; readonly rows: number; readonly query: string; readonly collection: string; readonly finalRows: number };
  readonly aggregate: { readonly file: string; readonly bytes: number; readonly frames: number; readonly rows: number; readonly query: string; readonly collection: string };
  readonly bookmarks: { readonly file: string; readonly distinct: number };
};

const required = (name: string): string => {
  const value = process.env[name];
  if (value === undefined || value.length === 0) {
    throw new Error(`missing environment variable ${name}`);
  }
  return value;
};

export function readEnv(): Env {
  const workloadPath = required("TS_BENCH_WORKLOAD");
  const only = process.env["TS_BENCH_ONLY"];
  return {
    url: required("TS_URL"),
    apiKey: required("TS_KEY"),
    userToken: process.env["TS_USER_TOKEN"] ?? "",
    projectId: required("TS_PROJECT"),
    database: required("TS_DB"),
    collection: required("TS_COLLECTION"),
    fixtures: required("TS_BENCH_FIXTURES"),
    workload: JSON.parse(fs.readFileSync(workloadPath, "utf8")) as Workload,
    sdk: process.env["TS_BENCH_SDK"] ?? "ts",
    only: only === undefined || only.length === 0 ? null : new Set(only.split(",").map((s) => s.trim())),
  };
}

export function readManifest(dir: string): FixtureManifest {
  return JSON.parse(fs.readFileSync(path.join(dir, "manifest.json"), "utf8")) as FixtureManifest;
}

export function runtimeInfo(): RunnerReport["runtime"] {
  const bun = (globalThis as { Bun?: { version: string } }).Bun;
  return bun !== undefined
    ? { name: "bun", version: bun.version, platform: process.platform, arch: process.arch }
    : { name: "node", version: process.versions.node, platform: process.platform, arch: process.arch };
}

export const now = (): number => performance.now();

export function percentile(sorted: readonly number[], p: number): number {
  if (sorted.length === 0) {
    return 0;
  }
  const rank = Math.min(sorted.length - 1, Math.max(0, Math.ceil((p / 100) * sorted.length) - 1));
  return sorted[rank] ?? 0;
}

const round = (value: number, digits = 3): number => {
  const f = 10 ** digits;
  return Math.round(value * f) / f;
};

export function latencyResult(
  name: string,
  kind: BenchKind,
  samples: readonly number[],
  totalMs: number,
  ops: number,
  unit: string,
  extra: Record<string, number | string> = {},
  bytes: number | null = null,
): BenchResult {
  const sorted = [...samples].sort((a, b) => a - b);
  const has = sorted.length > 0;
  return {
    name,
    kind,
    status: "ok",
    ops,
    totalMs: round(totalMs),
    opsPerSec: round(ops / (totalMs / 1000), 1),
    unit,
    p50Ms: has ? round(percentile(sorted, 50), 4) : null,
    p95Ms: has ? round(percentile(sorted, 95), 4) : null,
    p99Ms: has ? round(percentile(sorted, 99), 4) : null,
    mbPerSec: bytes === null ? null : round(bytes / (1024 * 1024) / (totalMs / 1000), 2),
    extra,
  };
}

export function failedResult(name: string, kind: BenchKind, error: unknown): BenchResult {
  return {
    name,
    kind,
    status: "failed",
    ops: 0,
    totalMs: 0,
    opsPerSec: 0,
    unit: "ops",
    p50Ms: null,
    p95Ms: null,
    p99Ms: null,
    mbPerSec: null,
    extra: {},
    error: error instanceof Error ? error.message : String(error),
  };
}

export function check(condition: unknown, message: string): asserts condition {
  if (!condition) {
    throw new Error(message);
  }
}

export type Result<T> = { readonly ok: true; readonly data: T } | { readonly ok: false; readonly error: { readonly code: string; readonly message: string; readonly status?: number | null } };

export function must<T>(result: Result<T>, label: string): T {
  if (!result.ok) {
    throw new Error(`${label}: ${result.error.code} ${result.error.message}`);
  }
  return result.data;
}

export function itemData(n: number, categories: number, category?: string): {
  title: string;
  category: string;
  score: number;
  active: boolean;
  views: number;
  tags: string[];
} {
  return {
    title: `Item ${n} ${["alpha", "bravo", "charlie", "delta", "echo"][n % 5] ?? "alpha"} benchmark document`,
    category: category ?? `cat-${n % categories}`,
    score: n % 100,
    active: n % 2 === 0,
    views: (n * 7) % 1000,
    tags: [`t${n % 5}`, `t${n % 3}`],
  };
}

export const sleep = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function waitFor(predicate: () => boolean, timeoutMs: number, label: string): Promise<void> {
  const deadline = now() + timeoutMs;
  while (!predicate()) {
    if (now() > deadline) {
      throw new Error(`timed out after ${timeoutMs}ms waiting for ${label}`);
    }
    await sleep(5);
  }
}

export function emit(report: RunnerReport): void {
  process.stdout.write(`@@RESULT ${JSON.stringify(report)}\n`);
}

export function log(message: string): void {
  process.stderr.write(`${message}\n`);
}
