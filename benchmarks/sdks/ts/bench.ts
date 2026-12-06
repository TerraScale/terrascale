import { runMicro } from "./bench-micro.ts";
import { runReal } from "./bench-real.ts";
import { emit, log, readEnv, runtimeInfo, type BenchResult } from "./common.ts";

async function main(): Promise<number> {
  const env = readEnv();
  const runtime = runtimeInfo();
  const startedAt = new Date().toISOString();
  log(`[${env.sdk}] ${runtime.name} ${runtime.version} -> ${env.url} collection ${env.collection}`);
  const results: BenchResult[] = [];
  log(`[${env.sdk}] real-server benchmarks`);
  results.push(...(await runReal(env)));
  log(`[${env.sdk}] micro benchmarks`);
  results.push(...(await runMicro(env)));
  emit({ sdk: env.sdk, suite: "bench", runtime, startedAt, finishedAt: new Date().toISOString(), benchmarks: results, e2e: null });
  return results.some((r) => r.status === "failed") ? 1 : 0;
}

process.exitCode = await main().catch((error: unknown) => {
  log(error instanceof Error ? (error.stack ?? error.message) : String(error));
  return 1;
});
