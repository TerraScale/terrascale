export type BenchRow = {
  readonly name: string;
  readonly kind: "real" | "micro";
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

export type E2eSummary = {
  readonly passed: number;
  readonly failed: number;
  readonly steps: readonly { readonly name: string; readonly ok: boolean; readonly ms: number; readonly detail?: string }[];
};

export type RunnerReport = {
  readonly sdk: string;
  readonly suite: "bench" | "e2e";
  readonly runtime: { readonly name: string; readonly version: string; readonly platform?: string; readonly arch?: string };
  readonly startedAt: string;
  readonly finishedAt: string;
  readonly benchmarks: readonly BenchRow[];
  readonly e2e: E2eSummary | null;
};

export type SdkOutcome = {
  readonly sdk: string;
  readonly status: "ok" | "failed" | "skipped";
  readonly reason?: string;
  readonly bench: RunnerReport | null;
  readonly e2e: RunnerReport | null;
  readonly exitCodes: Record<string, number>;
};

const BENCH_ORDER = [
  "crud_seq_insert",
  "crud_seq_get",
  "crud_seq_update",
  "crud_concurrent_32",
  "bulk_insert_250",
  "query_filtered_sort",
  "cursor_stream_1000",
  "live_e2e_delivery",
  "micro_sse_parse",
  "micro_live_patch",
  "micro_aggregate_diff",
  "micro_bookmark_observe",
  "micro_query_build",
] as const;

const fmtNum = (value: number): string => {
  if (value >= 1_000_000) {
    return `${(value / 1_000_000).toFixed(2)}M`;
  }
  if (value >= 10_000) {
    return `${(value / 1000).toFixed(1)}k`;
  }
  return value >= 100 ? value.toFixed(0) : value.toFixed(1);
};

const fmtMs = (value: number | null): string => (value === null ? "-" : value >= 100 ? value.toFixed(0) : value.toFixed(2));

function cell(row: BenchRow | undefined): string {
  if (row === undefined) {
    return "n/a";
  }
  if (row.status !== "ok") {
    return row.status.toUpperCase();
  }
  const rate = `${fmtNum(row.opsPerSec)}/s`;
  if (row.kind === "micro") {
    return row.mbPerSec !== null && row.name !== "micro_query_build" ? `${rate} ${row.mbPerSec.toFixed(1)}MB/s` : rate;
  }
  return `${rate} p50 ${fmtMs(row.p50Ms)} p95 ${fmtMs(row.p95Ms)} p99 ${fmtMs(row.p99Ms)}`;
}

function pad(text: string, width: number): string {
  return text.length >= width ? text : text + " ".repeat(width - text.length);
}

export function renderTable(outcomes: readonly SdkOutcome[]): string {
  const columns = outcomes.filter((o) => o.bench !== null);
  const lines: string[] = [];
  const e2eLines = outcomes
    .filter((o) => o.e2e !== null)
    .map((o) => `  ${pad(o.sdk, 10)} e2e ${o.e2e?.e2e?.failed === 0 ? "PASS" : "FAIL"}  ${o.e2e?.e2e?.passed ?? 0} passed, ${o.e2e?.e2e?.failed ?? 0} failed`);
  const skipped = outcomes.filter((o) => o.status === "skipped").map((o) => `  ${pad(o.sdk, 10)} skipped: ${o.reason ?? ""}`);
  if (e2eLines.length > 0) {
    lines.push("Real-server consumer E2E", ...e2eLines, "");
  }
  if (skipped.length > 0) {
    lines.push("Skipped SDKs", ...skipped, "");
  }
  if (columns.length === 0) {
    return lines.join("\n");
  }
  const headers = ["benchmark (ms latencies)", ...columns.map((o) => `${o.sdk} (${o.bench?.runtime.name} ${o.bench?.runtime.version})`)];
  const known = new Set<string>(BENCH_ORDER);
  const extraNames: string[] = [];
  for (const outcome of columns) {
    for (const row of outcome.bench?.benchmarks ?? []) {
      if (!known.has(row.name)) {
        known.add(row.name);
        extraNames.push(row.name);
      }
    }
  }
  const allNames = [...BENCH_ORDER, ...extraNames];
  const rows: string[][] = allNames.map((name) => [name, ...columns.map((o) => cell(o.bench?.benchmarks.find((b) => b.name === name)))]);
  const widths = headers.map((h, i) => Math.max(h.length, ...rows.map((r) => (r[i] ?? "").length)));
  const sep = widths.map((w) => "-".repeat(w)).join("-+-");
  lines.push(headers.map((h, i) => pad(h, widths[i] ?? 0)).join(" | "), sep);
  for (const [index, row] of rows.entries()) {
    if (index === 8 || (extraNames.length > 0 && index === BENCH_ORDER.length)) {
      lines.push(sep);
    }
    lines.push(row.map((c, i) => pad(c, widths[i] ?? 0)).join(" | "));
  }
  return lines.join("\n");
}
