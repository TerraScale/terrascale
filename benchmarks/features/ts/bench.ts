import type { FeatureBenchRow } from "../lib/report.ts";
import { runClusterBenchmarks } from "./bench-cluster.ts";
import { runDocBenchmarks } from "./bench-docs.ts";
import { runRealtimeBenchmarks } from "./bench-realtime.ts";
import { runStorageBenchmarks } from "./bench-storage.ts";
import { createBenchClients, emitReport, failedRow, loadEnv, log, runtimeInfo, wantsFeature } from "./common.ts";

async function guarded(feature: string, rows: FeatureBenchRow[], run: () => Promise<FeatureBenchRow[]>): Promise<void> {
  try {
    rows.push(...(await run()));
  } catch (error) {
    log(`  ${feature.padEnd(12)} setup FAILED ${error instanceof Error ? error.message : String(error)}`);
    rows.push(failedRow(feature, "setup", error));
  }
}

async function main(): Promise<void> {
  const env = loadEnv();
  const clients = createBenchClients(env);
  const startedAt = new Date().toISOString();
  const runtime = runtimeInfo();
  log(`${env.sdk} (${runtime.name} ${runtime.version}) feature benchmarks`);
  const benchmarks: FeatureBenchRow[] = [];

  const wantDocs = wantsFeature(env, "doc_api");
  const wantQuery = wantsFeature(env, "query_search");
  const wantTx = wantsFeature(env, "transactions");
  if (wantDocs || wantQuery || wantTx) {
    await guarded("doc_api", benchmarks, () => runDocBenchmarks(env, clients, { docs: wantDocs, query: wantQuery, tx: wantTx }));
  }
  if (wantsFeature(env, "realtime")) {
    await guarded("realtime", benchmarks, () => runRealtimeBenchmarks(env, clients));
  }
  const storage = { backups: wantsFeature(env, "backups"), tiering: wantsFeature(env, "tiering"), files: wantsFeature(env, "files") };
  if (storage.backups || storage.tiering || storage.files) {
    await guarded("storage", benchmarks, () => runStorageBenchmarks(env, clients, storage));
  }
  const cluster = {
    webhooks: wantsFeature(env, "webhooks"),
    replication: wantsFeature(env, "replication"),
    platform: wantsFeature(env, "platform"),
    edge: wantsFeature(env, "atlas") || wantsFeature(env, "atlas_edge"),
  };
  if (cluster.webhooks || cluster.replication || cluster.platform || cluster.edge) {
    await guarded("cluster", benchmarks, () => runClusterBenchmarks(env, clients, cluster));
  }

  emitReport({ sdk: env.sdk, runtime, startedAt, finishedAt: new Date().toISOString(), benchmarks });
  if (benchmarks.some((row) => row.status === "failed")) {
    process.exitCode = 1;
  }
}

await main();
