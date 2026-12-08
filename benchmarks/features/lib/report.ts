export type FeatureBenchRow = {
  readonly feature: string;
  readonly name: string;
  readonly status: "ok" | "failed" | "skipped";
  readonly ops: number;
  readonly totalMs: number;
  readonly opsPerSec: number;
  readonly unit: string;
  readonly minMs: number | null;
  readonly meanMs: number | null;
  readonly maxMs: number | null;
  readonly stddevMs: number | null;
  readonly p50Ms: number | null;
  readonly p95Ms: number | null;
  readonly p99Ms: number | null;
  readonly mbPerSec: number | null;
  readonly extra: Record<string, number | string>;
  readonly error?: string;
};

export type FeatureRunnerReport = {
  readonly sdk: string;
  readonly runtime: { readonly name: string; readonly version: string; readonly platform?: string; readonly arch?: string };
  readonly startedAt: string;
  readonly finishedAt: string;
  readonly benchmarks: readonly FeatureBenchRow[];
};

export type RunnerOutcome = {
  readonly sdk: string;
  readonly status: "ok" | "failed" | "skipped";
  readonly reason?: string;
  readonly report: FeatureRunnerReport | null;
  readonly exitCode: number;
};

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

function cell(row: FeatureBenchRow | undefined): string {
  if (row === undefined) {
    return "-";
  }
  if (row.status !== "ok") {
    return row.status.toUpperCase();
  }
  const rate = row.mbPerSec !== null ? `${row.mbPerSec.toFixed(1)}MB/s` : `${fmtNum(row.opsPerSec)} ${row.unit}/s`;
  const tail = row.p95Ms !== null ? ` p95 ${fmtMs(row.p95Ms)}` : row.maxMs !== null ? ` max ${fmtMs(row.maxMs)}` : "";
  return `${rate} p50 ${fmtMs(row.p50Ms)}${tail}`;
}

function pad(text: string, width: number): string {
  return text.length >= width ? text : text + " ".repeat(width - text.length);
}

export function renderFeatureTable(outcomes: readonly RunnerOutcome[]): string {
  const active = outcomes.filter((o) => o.report !== null);
  if (active.length === 0) {
    return "No benchmark results.";
  }
  const seen: { feature: string; name: string }[] = [];
  const seenKeys = new Set<string>();
  for (const outcome of active) {
    for (const row of outcome.report?.benchmarks ?? []) {
      const key = `${row.feature}:${row.name}`;
      if (!seenKeys.has(key)) {
        seenKeys.add(key);
        seen.push({ feature: row.feature, name: row.name });
      }
    }
  }
  const headers = ["feature", "benchmark (ms)", ...active.map((o) => `${o.sdk} (${o.report?.runtime.name} ${o.report?.runtime.version})`)];
  const rows = seen.map(({ feature, name }) => [
    feature,
    name,
    ...active.map((o) => cell(o.report?.benchmarks.find((b) => b.feature === feature && b.name === name))),
  ]);
  const widths = headers.map((h, i) => Math.max(h.length, ...rows.map((r) => (r[i] ?? "").length)));
  const sep = widths.map((w) => "-".repeat(w)).join("-+-");
  const lines: string[] = [headers.map((h, i) => pad(h, widths[i] ?? 0)).join(" | "), sep];
  let prevFeature = "";
  for (const row of rows) {
    const feat = row[0] ?? "";
    if (prevFeature !== "" && feat !== prevFeature) {
      lines.push(sep);
    }
    prevFeature = feat;
    lines.push(row.map((c, i) => pad(c, widths[i] ?? 0)).join(" | "));
  }
  return lines.join("\n");
}
