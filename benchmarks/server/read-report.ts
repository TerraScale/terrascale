import fs from "node:fs";
import { parseArgs } from "node:util";
import { median, type Result } from "./lib/measure.ts";

const { values, positionals } = parseArgs({
  allowPositionals: true,
  options: {
    before: { type: "string", default: "before" },
    after: { type: "string", default: "after" },
    "usd-per-gib": { type: "string", multiple: true, default: [] },
  },
});
if (positionals.length === 0 || values.before === values.after) {
  throw new Error("Use bun run read-report [--before label --after label] [--usd-per-gib rate] results.json [...]");
}
const rates = values["usd-per-gib"].map(rate => rate.trim() === "" ? NaN : Number(rate));
if (rates.some(rate => !Number.isFinite(rate) || rate < 0) || new Set(rates).size !== rates.length) {
  throw new Error("Use distinct nonnegative egress rates");
}

const fields = [
  ["responseBytes", "http_response_bytes"],
  ["allocated", "allocated_bytes"],
  ["cpuUs", "server_cpu_us"],
  ["p50Ms", "latency_p50_ms"],
  ["p99Ms", "latency_p99_ms"],
  ["snapshotOpens", "local_snapshot_opens_per_round"],
] as const;
const rows: (string | number)[][] = [[
  "test", "workload", "accept_encoding", "rounds_per_build", "reads_per_round", "concurrency",
  ...fields.flatMap(([, label]) => ["before", "after", "change_pct"].map(suffix => `${label}_${suffix}`)),
  "cpu_core_hours_saved_per_million", "gib_saved_per_million", ...rates.map(rate => `usd_saved_per_million_at_${rate}_per_billed_gib`),
]];
const roundTo = (value: number, digits: number): number => Number(value.toFixed(digits));
type Round = { server: string; nodes: number; results: Result[] };
const seen = new Set<string>();

for (const file of positionals) {
  const { rounds } = JSON.parse(fs.readFileSync(file, "utf8")) as { rounds: Round[] };
  const series = (label: string) => rounds.filter(sample => sample.server === label);
  const before = series(values.before);
  const after = series(values.after);
  const nodes = before[0]?.nodes;
  if (before.length === 0 || before.length !== after.length || nodes === undefined || !Number.isSafeInteger(nodes)
    || nodes < 1 || [...before, ...after].some(sample => sample.nodes !== nodes)) {
    throw new Error(`${file} needs paired rounds of both builds with the same node count`);
  }
  const workloads = new Set([...before, ...after].flatMap(sample => sample.results.map(result => result.name))
    .filter(name => /^(?:(?:(?:warm_|cold_)?read_cost_|cdn_fill_)[a-z_]+|(?:warm_)?search_vector(?:_repeated)?(?:_filtered)?)$/.test(name)));
  if (!workloads.size) throw new Error(`No read cost workloads in ${file}`);
  for (const name of workloads) {
    if (seen.has(name)) throw new Error(`Duplicate workload ${name}`);
    seen.add(name);
    const read = (sample: Round): Result => {
      const hits = sample.results.filter(result => result.name === name);
      if (hits.length !== 1) throw new Error(`Expected one ${name} result per round`);
      return hits[0]!;
    };
    const a = before.map(read);
    const b = after.map(read);
    const first = a[0]!;
    if (!Number.isSafeInteger(first.operations) || first.operations <= 0 || !Number.isSafeInteger(first.concurrency) || first.concurrency <= 0
      || a.some((item, i) => typeof item.digest !== "string" || !item.digest.trim() || item.digest !== b[i]!.digest)
      || [...a, ...b].some(item => item.operations !== first.operations || item.concurrency !== first.concurrency || item.p50Ms > item.p99Ms)) {
      throw new Error(`Response or workload mismatch for ${name}`);
    }
    const cold = name.startsWith("cold_");
    const vector = name.startsWith("search_vector") || name.startsWith("warm_search_vector");
    const test = cold ? "Cold snapshot" : name.startsWith("warm_search_vector") ? "Warm vector search"
      : vector ? "Vector search" : name.startsWith("cdn_") ? "Signed CDN fill"
      : name.startsWith("warm_") ? "Warm process, distinct API URLs" : "API key";
    const encoding = cold || vector ? "none" : name.endsWith("_identity") ? "identity" : name.endsWith("_gzip") ? "gzip" : "gzip, br";
    const row: (string | number)[] = [test, name, encoding, a.length, first.operations, first.concurrency];
    let saved = 0;
    let coreHours = 0;
    for (const [field] of fields) {
      if (field === "snapshotOpens" && !cold) {
        row.push("", "", "");
        continue;
      }
      const value = (item: Result) => {
        const measured = item[field];
        if (measured === undefined || !Number.isFinite(measured) || measured < 0 || (field === "snapshotOpens" && !Number.isSafeInteger(measured))) {
          throw new Error(`Invalid ${field} for ${name}`);
        }
        return measured;
      };
      const baseline = median(a.map(value));
      const current = median(b.map(value));
      row.push(roundTo(baseline, 3), roundTo(current, 3), baseline === 0 ? "" : roundTo((current / baseline - 1) * 100, 2));
      if (field === "responseBytes") saved = (baseline - current) * 1_000_000 / 2 ** 30;
      if (field === "cpuUs") coreHours = (baseline - current) / 3_600;
    }
    rows.push([...row, roundTo(coreHours, 6), roundTo(saved, 6), ...rates.map(rate => roundTo(saved * rate, 7))]);
  }
}
for (const row of rows) console.log(row.map(cell => typeof cell === "string" && cell.includes(",") ? `"${cell}"` : cell).join(","));
