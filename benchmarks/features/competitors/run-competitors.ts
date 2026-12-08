import fs from "node:fs";
import path from "node:path";
import { parseArgs } from "node:util";
import { failedRow, latencyRow, logRow, now, skippedRow, type CompBenchRow, type CompRunnerReport, type CompWorkload } from "./common.ts";
import { docker, DockerStack } from "./docker.ts";

export type CompRunner = (workload: CompWorkload, cacheDir: string) => Promise<CompRunnerReport>;
export type Extra = Record<string, number | string>;

const ROOT = import.meta.dirname;
const FEATURES_ROOT = path.resolve(ROOT, "..");
export const WARMUP_RUNS = 3;
export const ALL_COMPETITORS = ["turso-libsql", "turso-sync", "pocketbase", "postgres", "mongo"] as const;
export type Competitor = (typeof ALL_COMPETITORS)[number];

export const sum = (xs: readonly number[]): number => xs.reduce((a, b) => a + b, 0);
export const mean = (xs: readonly number[]): number => (xs.length === 0 ? 0 : sum(xs) / xs.length);

export async function timed<T>(fn: () => Promise<T>): Promise<{ value: T; ms: number }> {
  const t0 = now();
  const value = await fn();
  return { value, ms: now() - t0 };
}

export async function warm(runs: number, fn: (k: number) => Promise<unknown>): Promise<void> {
  for (let k = 0; k < runs; k++) {
    await fn(k);
  }
}

export function splitEvenly(total: number, parts: number): number[] {
  const n = Math.max(1, Math.min(parts, total));
  const base = Math.floor(total / n);
  return Array.from({ length: n }, (_, i) => base + (i < total % n ? 1 : 0));
}

export function seqRow(feature: string, name: string, samples: readonly number[], ops: number, unit: string, extra: Extra = {}, bytes?: number): CompBenchRow {
  return latencyRow(feature, name, samples, sum(samples), ops, unit, extra, bytes);
}

export function wallRow(feature: string, name: string, samples: readonly number[], wallMs: number, ops: number, unit: string, extra: Extra = {}, bytes?: number): CompBenchRow {
  return latencyRow(feature, name, samples, wallMs, ops, unit, extra, bytes);
}

export function runtimeInfo(): CompRunnerReport["runtime"] {
  const bun = process.versions["bun"];
  return { name: bun !== undefined ? "bun" : "node", version: bun ?? process.versions.node, platform: process.platform, arch: process.arch };
}

export function makeLargeDoc(i: number, minBytes: number): Record<string, unknown> {
  const chunk = "x".repeat(1000);
  const count = Math.ceil(minBytes / 1000) + 1;
  return { kind: "large", owner: `owner-${i}`, chunks: Array.from({ length: count }, (_, k) => `${k}:${chunk}`) };
}

export class RowSink {
  readonly rows: CompBenchRow[] = [];
  readonly #base: Extra;

  constructor(base: Extra) {
    this.#base = base;
  }

  async run(feature: string, name: string, fn: () => Promise<CompBenchRow>): Promise<void> {
    let row: CompBenchRow;
    try {
      const produced = await fn();
      row = { ...produced, extra: { ...this.#base, ...produced.extra } };
    } catch (error) {
      row = failedRow(feature, name, error);
    }
    this.rows.push(row);
    logRow(row);
  }

  skip(feature: string, name: string, reason: string): void {
    const row = skippedRow(feature, name, reason);
    this.rows.push(row);
    logRow(row);
  }
}

function removeDir(dir: string): void {
  try {
    fs.rmSync(dir, { recursive: true, force: true });
  } catch {
    docker(["run", "--rm", "-v", `${dir}:/d`, "alpine:3.22", "sh", "-c", "rm -rf /d/* /d/.[!.]* 2>/dev/null; true"], true);
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

export async function withStack<T>(prefix: string, fn: (stack: DockerStack, trackDir: (dir: string) => string) => Promise<T>): Promise<T> {
  const stack = DockerStack.create(prefix);
  const dirs: string[] = [];
  let cleaned = false;
  const cleanup = (): void => {
    if (cleaned) {
      return;
    }
    cleaned = true;
    stack.cleanup();
    for (const dir of dirs) {
      removeDir(dir);
    }
  };
  const onSignal = (signal: NodeJS.Signals): void => {
    cleanup();
    process.exit(signal === "SIGINT" ? 130 : 143);
  };
  process.on("SIGINT", onSignal);
  process.on("SIGTERM", onSignal);
  try {
    return await fn(stack, (dir) => {
      dirs.push(dir);
      return dir;
    });
  } finally {
    process.off("SIGINT", onSignal);
    process.off("SIGTERM", onSignal);
    cleanup();
  }
}

export function quickWorkload(base: CompWorkload): CompWorkload {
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
    realtime: { liveInserts: 10, liveUpdates: 10, sseEvents: 12, timeoutMs: 20_000 },
    storage: { backupDocs: 120, backupRuns: 2, filesSmallCount: 15, filesSmallBytes: 8192, filesLargeCount: 4, filesLargeBytes: 262144 },
    replication: { causalReads: 10, bidirectional: 8, timeoutMs: 15_000 },
    platform: { logins: 8 },
  };
}

async function loadRunner(name: Competitor, preloaded: Partial<Record<Competitor, CompRunner>>): Promise<CompRunner> {
  const given = preloaded[name];
  if (given !== undefined) {
    return given;
  }
  const spec: Record<Competitor, { file: string; exportName: string }> = {
    "turso-libsql": { file: "./bench-turso-libsql.ts", exportName: "runTursoLibsql" },
    "turso-sync": { file: "./bench-turso-sync.ts", exportName: "runTursoSync" },
    pocketbase: { file: "./bench-pocketbase.ts", exportName: "runPocketBase" },
    postgres: { file: "./bench-postgres.ts", exportName: "runPostgres" },
    mongo: { file: "./bench-mongo.ts", exportName: "runMongo" },
  };
  const { file, exportName } = spec[name];
  const mod = (await import(file)) as Record<string, unknown>;
  const direct = mod[exportName];
  if (typeof direct === "function") {
    return direct as CompRunner;
  }
  const fallback = Object.entries(mod).find(([key, value]) => key.startsWith("run") && typeof value === "function");
  if (fallback === undefined) {
    throw new Error(`${file} exports no ${exportName}()`);
  }
  return fallback[1] as CompRunner;
}

type Outcome = { readonly competitor: Competitor; readonly report: CompRunnerReport | null; readonly error: string | null; readonly wallMs: number };

function cell(row: CompBenchRow | undefined): string {
  if (row === undefined) {
    return "-";
  }
  if (row.status === "failed") {
    return "FAILED";
  }
  if (row.status === "skipped") {
    return "skip";
  }
  const p50 = row.p50Ms === null ? "" : ` p50 ${row.p50Ms}`;
  return `${row.opsPerSec}/s${p50}`;
}

function renderSummary(outcomes: readonly Outcome[]): string {
  const ok = outcomes.filter((o) => o.report !== null);
  const keys: string[] = [];
  for (const o of ok) {
    for (const row of o.report?.benchmarks ?? []) {
      const key = `${row.feature}/${row.name}`;
      if (!keys.includes(key)) {
        keys.push(key);
      }
    }
  }
  const header = ["benchmark", ...ok.map((o) => o.competitor)];
  const body = keys.map((key) => [key, ...ok.map((o) => cell(o.report?.benchmarks.find((r) => `${r.feature}/${r.name}` === key)))]);
  const widths = header.map((h, i) => Math.max(h.length, ...body.map((r) => (r[i] ?? "").length)));
  const fmt = (cols: readonly string[]): string => cols.map((c, i) => c.padEnd(widths[i] ?? 0)).join("  ");
  const lines = [fmt(header), widths.map((w) => "-".repeat(w)).join("  "), ...body.map(fmt)];
  const tally = ok.map((o) => {
    const rows = o.report?.benchmarks ?? [];
    const count = (s: CompBenchRow["status"]): number => rows.filter((r) => r.status === s).length;
    return `${o.competitor}: ${count("ok")} ok, ${count("failed")} failed, ${count("skipped")} skipped, ${(o.wallMs / 1000).toFixed(1)}s`;
  });
  const broken = outcomes.filter((o) => o.report === null).map((o) => `${o.competitor}: RUNNER FAILED ${o.error ?? ""}`);
  return [...lines, "", ...tally, ...broken].join("\n");
}

export async function main(argv: readonly string[], preloaded: Partial<Record<Competitor, CompRunner>> = {}): Promise<number> {
  const { values } = parseArgs({
    args: [...argv],
    options: {
      competitors: { type: "string", default: "pocketbase,postgres,mongo" },
      workload: { type: "string", default: path.join(FEATURES_ROOT, "workload.json") },
      quick: { type: "boolean", default: false },
      out: { type: "string", default: path.join(FEATURES_ROOT, "results-competitors.json") },
      "cache-dir": { type: "string", default: path.join(FEATURES_ROOT, ".cache", "competitors") },
    },
    strict: true,
  });
  const selected = (values.competitors ?? "")
    .split(",")
    .map((s) => s.trim())
    .filter((s) => s.length > 0);
  const unknown = selected.filter((s) => !(ALL_COMPETITORS as readonly string[]).includes(s));
  if (unknown.length > 0 || selected.length === 0) {
    throw new Error(`--competitors accepts ${ALL_COMPETITORS.join(",")} (unknown: ${unknown.join(",") || "none given"})`);
  }
  const workloadPath = path.resolve(process.cwd(), values.workload ?? "");
  const raw = JSON.parse(fs.readFileSync(workloadPath, "utf8")) as CompWorkload;
  const quick = values.quick ?? false;
  const workload = quick ? quickWorkload(raw) : raw;
  const cacheDir = path.resolve(process.cwd(), values["cache-dir"] ?? "");
  fs.mkdirSync(cacheDir, { recursive: true });
  const out = path.resolve(process.cwd(), values.out ?? "");
  const startedAt = new Date().toISOString();
  console.log(`competitor benchmarks  competitors ${selected.join(",")}  quick ${quick}  workload ${workloadPath}`);
  const outcomes: Outcome[] = [];
  for (const competitor of selected as Competitor[]) {
    console.log(`\n== ${competitor}`);
    const t0 = now();
    try {
      const runner = await loadRunner(competitor, preloaded);
      const report = await runner(workload, cacheDir);
      outcomes.push({ competitor, report, error: null, wallMs: now() - t0 });
    } catch (error) {
      const message = error instanceof Error ? error.message : String(error);
      console.log(`  ${competitor} RUNNER FAILED ${message}`);
      outcomes.push({ competitor, report: null, error: message, wallMs: now() - t0 });
    }
  }
  const result = {
    startedAt,
    finishedAt: new Date().toISOString(),
    quick,
    workloadPath,
    workload,
    runs: outcomes.map((o) => ({ competitor: o.competitor, wallMs: Math.round(o.wallMs), error: o.error })),
    reports: outcomes.flatMap((o) => (o.report === null ? [] : [o.report])),
  };
  fs.mkdirSync(path.dirname(out), { recursive: true });
  fs.writeFileSync(out, `${JSON.stringify(result, null, 2)}\n`);
  console.log(`\n${renderSummary(outcomes)}\n\nwrote ${out}`);
  const failed = outcomes.some((o) => o.report === null || o.report.benchmarks.some((r) => r.status === "failed"));
  return failed ? 1 : 0;
}

export function runCli(argv: readonly string[], preloaded: Partial<Record<Competitor, CompRunner>> = {}): void {
  main(argv, preloaded).then(
    (code) => process.exit(code),
    (error: unknown) => {
      console.error(error instanceof Error ? error.message : String(error));
      process.exit(2);
    },
  );
}

if (import.meta.main) {
  runCli(process.argv.slice(2));
}
