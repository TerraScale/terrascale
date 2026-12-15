import { spawn } from "node:child_process";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { HttpClient } from "./http.ts";
import { resolveServerBinary, ServerProcess } from "./server.ts";
import { createTenant } from "./tenant.ts";

type Pair = {
  scenario: string;
  tsMsgsPerSec: number;
  natsMsgsPerSec: number;
  tsP50Ms?: number;
  natsP50Ms?: number;
  tsP99Ms?: number;
  natsP99Ms?: number;
};

type Report = {
  comparison: Pair[];
  results: { target: string; scenario: string; verified: boolean; messages: number }[];
};

function run(command: string, args: string[], env: NodeJS.ProcessEnv): Promise<void> {
  return new Promise((done, reject) => {
    const child = spawn(command, args, { cwd: resolve(import.meta.dirname, "../../benchmarks/messaging"), stdio: "inherit", env });
    child.once("error", reject);
    child.once("close", (code, signal) => {
      if (code === 0) { done(); }
      else { reject(new Error(`${command} failed (${signal ?? code})`)); }
    });
  });
}

async function measure(binary: string, serverBinary: string, bytes: number, batch: number, output: string) {
  const server = await ServerProcess.create(serverBinary);
  try {
    server.start();
    await server.waitUntilReady(60_000);
    const tenant = await createTenant(new HttpClient(server.baseUrl), "messaging", "qdb", true);
    await run(binary, ["--target=both", `--batch-size=${batch}`, `--payload-bytes=${bytes}`, `--json-out=${output}`], {
      ...process.env,
      TS_DB_BASE_URL: server.baseUrl + "/databases/qdb",
      TS_API_KEY: tenant.key,
    });
  } finally {
    await server.stop();
  }
  const report: Report = JSON.parse(await readFile(output, "utf8"));
  if (new Set(report.comparison.map(row => row.scenario)).size !== 7 || report.results.length !== 14) {
    throw new Error(`Incomplete comparison in ${output}`);
  }
  for (const pair of report.comparison) {
    const rows = report.results.filter(r => r.scenario === pair.scenario);
    const ts = rows.find(r => r.target === "terrascale");
    const nats = rows.find(r => r.target === "nats");
    if (!ts?.verified || !nats?.verified || !ts.messages || ts.messages !== nats.messages) {
      throw new Error(`Unverified or unequal workload for ${pair.scenario} in ${output}`);
    }
  }
  return report.comparison;
}

function median(values: number[]) {
  const sorted = values.sort((a, b) => a - b);
  return (sorted[Math.floor((sorted.length - 1) / 2)]! + sorted[Math.floor(sorted.length / 2)]!) / 2;
}

async function main() {
  const runs = Number(process.argv[2] ?? 3);
  const batch = Number(process.argv[3] ?? 100);
  if (!Number.isSafeInteger(runs) || runs < 1 || !Number.isInteger(batch) || batch < 1 || batch > 250 || process.argv.length > 4) {
    throw new Error("Usage: bun e2e/src/benchmark-messaging.ts [runs] [batch size 1–250]");
  }
  const serverBinary = resolveServerBinary();
  for (const key of ["TS_NATS_URL", "NATS_URL", "NATS_STORE_DIR", "TS_SENTRY_DSN", "SENTRY_DSN", "TS_API_KEY", "TS_DB_BASE_URL"]) {
    delete process.env[key];
  }
  const limits = { TS_CHANNELS_INBOUND_RATE: "1000000", TS_CHANNELS_INBOUND_BURST: "1000000", TS_CHANNELS_SEND_QUEUE: "65536" };
  Object.assign(process.env, limits, { NO_PROXY: "localhost,127.0.0.1", no_proxy: "localhost,127.0.0.1" });
  const output = await mkdtemp(join(tmpdir(), "terrascale-messaging-"));
  const binary = resolve(output, "bench");
  const groups = new Map<string, { bytes: number; pairs: Pair[] }>();
  console.log("Local benchmark reports", output, limits);
  try {
    await run("go", ["build", "-o", binary, "."], { ...process.env, CGO_ENABLED: "0" });
    for (let i = 1; i <= runs; i++) {
      for (const bytes of [256, 1024]) {
        const pairs = await measure(binary, serverBinary, bytes, batch, join(output, `run-${i}-${bytes}.json`));
        for (const pair of pairs) {
          const key = `${bytes}/${pair.scenario}`;
          const group = groups.get(key) ?? { bytes, pairs: [] };
          group.pairs.push(pair);
          groups.set(key, group);
        }
      }
    }
  } finally {
    await rm(binary, { force: true });
  }
  const medians = Array.from(groups.values(), ({ bytes, pairs }) => {
    const scenario = pairs[0]!.scenario;
    if (pairs.length !== runs) { throw new Error(`Missing runs for ${scenario}`); }
    const ts = median(pairs.map(p => p.tsMsgsPerSec));
    const nats = median(pairs.map(p => p.natsMsgsPerSec));
    const wins = pairs.filter(p => p.tsMsgsPerSec > p.natsMsgsPerSec).length;
    const latency = (key: "tsP50Ms" | "natsP50Ms" | "tsP99Ms" | "natsP99Ms") =>
      pairs.every(p => p[key] !== undefined) ? median(pairs.map(p => p[key]!)) : undefined;
    return { bytes, scenario, ts, nats, ratio: ts / nats, wins, runs, batch,
      tsP50ms: latency("tsP50Ms"), natsP50ms: latency("natsP50Ms"), tsP99ms: latency("tsP99Ms"), natsP99ms: latency("natsP99Ms") };
  });
  await writeFile(join(output, "summary.json"), JSON.stringify({ limits, medians }, null, 2));
  console.table(medians.map(({ bytes, scenario, ts, nats, ratio, wins }) =>
    ({ bytes, scenario, ts: Math.round(ts), nats: Math.round(nats), ratio: ratio.toFixed(2), wins, runs })));
  console.log("Saved paired reports and medians in", output);
}

await main();
