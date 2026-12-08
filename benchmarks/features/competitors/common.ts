import fs from "node:fs";

export type CompBenchRow = {
  readonly feature: string;
  readonly name: string;
  readonly status: "ok" | "failed" | "skipped";
  readonly ops: number;
  readonly totalMs: number;
  readonly opsPerSec: number;
  readonly unit: string;
  readonly minMs: number | null;
  readonly meanMs: number | null;
  readonly p50Ms: number | null;
  readonly p95Ms: number | null;
  readonly p99Ms: number | null;
  readonly maxMs: number | null;
  readonly stddevMs: number | null;
  readonly mbPerSec: number | null;
  readonly extra: Record<string, number | string>;
  readonly error?: string;
};

export type CompRunnerReport = {
  readonly sdk: string;
  readonly runtime: { readonly name: string; readonly version: string; readonly platform?: string; readonly arch?: string };
  readonly startedAt: string;
  readonly finishedAt: string;
  readonly benchmarks: readonly CompBenchRow[];
};

export type CompWorkload = {
  readonly categories: number;
  readonly docs: {
    readonly insert: number;
    readonly getInclude: number;
    readonly updateCas: number;
    readonly upsertDelete: number;
    readonly concurrentWorkers: number;
    readonly concurrentTotal: number;
    readonly casContentionWorkers: number;
    readonly casContentionOps: number;
    readonly largeDocBytes: number;
    readonly largeDocRuns: number;
    readonly bulkBatches: number;
    readonly bulkBatchSize: number;
    readonly bulkUpdateDeleteCount: number;
    readonly exportLimit: number;
    readonly queryCount: number;
    readonly queryLimit: number;
    readonly cursorPageSize: number;
    readonly complexFilterCount: number;
    readonly searchCount: number;
    readonly aggregateCount: number;
    readonly txCount: number;
  };
  readonly realtime: {
    readonly liveInserts: number;
    readonly liveUpdates: number;
    readonly sseEvents: number;
    readonly timeoutMs: number;
  };
  readonly storage: {
    readonly backupDocs: number;
    readonly backupRuns: number;
    readonly filesSmallCount: number;
    readonly filesSmallBytes: number;
    readonly filesLargeCount: number;
    readonly filesLargeBytes: number;
  };
  readonly replication: {
    readonly causalReads: number;
    readonly bidirectional: number;
    readonly timeoutMs: number;
  };
  readonly platform: {
    readonly logins: number;
  };
};

export const TOPICS = [
  "distributed sqlite replication hybrid storage",
  "causal consistency multi region edge routing",
  "zstd cold tiering snapshot backup recovery",
  "reactive live queries optimistic ui mutations",
  "fulltext bm25 search indexing analytics",
  "atomic transactions relational foreign keys",
  "streaming cursor pagination ndjson export",
  "hmac webhook delivery cryptographic verification",
] as const;

export type ArticleSeed = {
  readonly title: string;
  readonly body: string;
  readonly category: string;
  readonly score: number;
  readonly views: number;
  readonly published: boolean;
  readonly rating: number;
  readonly author_id: string;
};

export function makeArticle(i: number, authorId: string, categories: number, categoryOverride?: string): ArticleSeed {
  const topic = TOPICS[i % TOPICS.length] ?? TOPICS[0];
  return {
    title: `Article ${i}: ${topic}`,
    body: `TerraScale benchmark document ${i} covering ${topic} across cloud regions with predictable latency.`,
    category: categoryOverride ?? `cat-${i % categories}`,
    score: (i * 37) % 1000,
    views: i % 50,
    published: i % 5 !== 0,
    rating: ((i % 50) + 1) / 10,
    author_id: authorId,
  };
}

export const now = (): number => performance.now();
export const sleep = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export function round(value: number, places = 3): number {
  const factor = 10 ** places;
  return Math.round(value * factor) / factor;
}

export function percentile(sorted: readonly number[], p: number): number {
  if (sorted.length === 0) {
    return 0;
  }
  const idx = Math.min(sorted.length - 1, Math.max(0, Math.ceil((p / 100) * sorted.length) - 1));
  return sorted[idx] ?? 0;
}

export function check(condition: boolean, message: string): void {
  if (!condition) {
    throw new Error(`assertion failed: ${message}`);
  }
}

export function loadWorkload(workloadPath: string): CompWorkload {
  return JSON.parse(fs.readFileSync(workloadPath, "utf8")) as CompWorkload;
}

export function latencyRow(
  feature: string,
  name: string,
  samples: readonly number[],
  totalMs: number,
  ops: number,
  unit: string,
  extra: Record<string, number | string> = {},
  bytes?: number,
): CompBenchRow {
  const sorted = [...samples].sort((a, b) => a - b);
  const seconds = Math.max(totalMs / 1000, 1e-6);
  const n = sorted.length;
  const mean = n > 0 ? sorted.reduce((a, b) => a + b, 0) / n : null;
  const variance = mean !== null && n > 1 ? sorted.reduce((acc, x) => acc + (x - mean) ** 2, 0) / n : 0;
  return {
    feature,
    name,
    status: "ok",
    ops,
    totalMs: round(totalMs, 2),
    opsPerSec: round(ops / seconds, 1),
    unit,
    minMs: n > 0 ? round(sorted[0] ?? 0, 3) : null,
    meanMs: mean !== null ? round(mean, 3) : null,
    p50Ms: n > 0 ? round(percentile(sorted, 50), 3) : null,
    p95Ms: n >= 20 ? round(percentile(sorted, 95), 3) : null,
    p99Ms: n >= 100 ? round(percentile(sorted, 99), 3) : null,
    maxMs: n > 0 ? round(sorted[n - 1] ?? 0, 3) : null,
    stddevMs: mean !== null ? round(Math.sqrt(variance), 3) : null,
    mbPerSec: bytes === undefined ? null : round(bytes / 1048576 / seconds, 2),
    extra,
  };
}

export function failedRow(feature: string, name: string, error: unknown): CompBenchRow {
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
    p50Ms: null,
    p95Ms: null,
    p99Ms: null,
    maxMs: null,
    stddevMs: null,
    mbPerSec: null,
    extra: {},
    error: error instanceof Error ? error.message : String(error),
  };
}

export function skippedRow(feature: string, name: string, reason: string): CompBenchRow {
  return {
    feature,
    name,
    status: "skipped",
    ops: 0,
    totalMs: 0,
    opsPerSec: 0,
    unit: "ops",
    minMs: null,
    meanMs: null,
    p50Ms: null,
    p95Ms: null,
    p99Ms: null,
    maxMs: null,
    stddevMs: null,
    mbPerSec: null,
    extra: { reason },
  };
}

export function logRow(row: CompBenchRow): void {
  if (row.status === "failed") {
    console.log(`  ${row.feature.padEnd(13)} ${row.name.padEnd(24)} FAILED ${row.error ?? ""}`);
    return;
  }
  if (row.status === "skipped") {
    console.log(`  ${row.feature.padEnd(13)} ${row.name.padEnd(24)} SKIPPED (${String(row.extra["reason"] ?? "")})`);
    return;
  }
  const extra = row.mbPerSec !== null ? `  ${row.mbPerSec}MB/s` : "";
  const p95 = row.p95Ms !== null ? `  p95 ${row.p95Ms}ms` : "";
  console.log(`  ${row.feature.padEnd(13)} ${row.name.padEnd(24)} ${String(row.opsPerSec).padStart(9)} ${row.unit}/s  p50 ${row.p50Ms}ms${p95}${extra}`);
}

export function emitReport(report: CompRunnerReport): void {
  process.stdout.write(`@@RESULT ${JSON.stringify(report)}\n`);
}
