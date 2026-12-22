import fs from "node:fs";
import path from "node:path";
import { parseArgs } from "node:util";
import { runReplicationScaleCheck } from "./src/replication.ts";
import { runScaleTier } from "./src/scenarios.ts";
import { DB_SPECS } from "./src/seeder.ts";
import type { BenchConfig, FullBenchReport, ScaleTierReport } from "./src/types.ts";

const toolRoot = path.resolve(import.meta.dirname);
const repoRoot = path.resolve(toolRoot, "..", "..");
const defaultServerDll = path.join(repoRoot, "src", "TerraScale.Server", "bin", "Release", "net11.0", "TerraScale.Server.dll");

function parseIntArg(raw: string | undefined, fallback: number, name: string, min: number, max?: number): number {
  if (raw === undefined) {
    return fallback;
  }
  const value = Number.parseInt(raw, 10);
  if (!Number.isFinite(value) || value < min || (max !== undefined && value > max)) {
    const range = max !== undefined ? `${min}..${max}` : `>= ${min}`;
    throw new Error(`Invalid --${name}: expected integer ${range}, got '${raw}'`);
  }
  return value;
}

function parseConfig(): BenchConfig {
  const { values } = parseArgs({
    options: {
      "server-dll": { type: "string" },
      small: { type: "string" },
      large: { type: "string" },
      "dbs-per-tenant": { type: "string" },
      "ordinary-dbs": { type: "string" },
      samples: { type: "string" },
      warmup: { type: "string" },
      burst: { type: "string" },
      "burst-concurrency": { type: "string" },
      "analytics-dbs": { type: "string" },
      "skip-replication": { type: "boolean" },
      "json-out": { type: "string" },
    },
    strict: true,
  });

  const serverDll = path.resolve(values["server-dll"] ?? process.env["TS_BENCH_SERVER_DLL"] ?? defaultServerDll);
  if (!fs.existsSync(serverDll)) {
    throw new Error(`Server DLL not found: ${serverDll}`);
  }

  return {
    serverDll,
    smallTenants: parseIntArg(values.small, 1_000, "small", 10),
    largeTenants: parseIntArg(values.large, 100_000, "large", 100),
    dbsPerTenant: parseIntArg(values["dbs-per-tenant"], 2, "dbs-per-tenant", 1, DB_SPECS.length),
    ordinaryDbs: parseIntArg(values["ordinary-dbs"], 60, "ordinary-dbs", 1),
    samples: parseIntArg(values.samples, 25, "samples", 1),
    warmup: parseIntArg(values.warmup, 3, "warmup", 0),
    burstCount: parseIntArg(values.burst, 40, "burst", 1),
    burstConcurrency: parseIntArg(values["burst-concurrency"], 8, "burst-concurrency", 1),
    analyticsDbs: parseIntArg(values["analytics-dbs"], 10_000, "analytics-dbs", 50),
    runReplication: !(values["skip-replication"] ?? false),
    jsonOut: values["json-out"],
  };
}

function formatMiB(bytes: number): string {
  return `${(bytes / (1024 * 1024)).toFixed(1)} MiB`;
}

function printTier(tier: ScaleTierReport): void {
  const v = tier.directoryVerification;
  const cap = v.capacityObserved;
  console.log(
    `\n=== Tier: ${tier.label} (${tier.tenantCount} tenants [${tier.personTenants} people], ${tier.totalTenantDbs} tenant DBs [${tier.personalDbs} personal], ${tier.ordinaryDbs} ordinary DBs, ${tier.coldResidencyRows} cold residency, ${tier.analyticsHourRows} 24h metric rows) ===`,
  );
  console.log(
    `boot: fresh=${tier.freshBootMs}ms | seed=${tier.seedDurationMs}ms | seeded-startup=${tier.seededStartupMs}ms`,
  );
  console.log(
    `stores: split=${tier.stores.platformSplit} distinct=${tier.stores.distinctFiles} system=${tier.stores.systemDbPath} auth=${tier.stores.authDbPath} dashboard=${tier.stores.dashboardDbPath} metrics=${tier.stores.metricsDbPath}`,
  );
  console.log(
    `indexes: col_databases=${tier.systemIndexes["col_databases"]?.length ?? 0} col_tenants=${tier.systemIndexes["col_tenants"]?.length ?? 0}`,
  );
  console.log(
    `capacity: ok=${v.capacityCountsMatched} used=${String(cap.used)} limit=${String(cap.limit)} standard=${String(cap.standard)} tenant=${String(cap.tenant)} people=${String(cap.people)} personal=${String(cap.personal)}`,
  );
  console.log(
    `directory-verify: all=${v.allPassed} pagedTenants=${v.pagedTenantsHaveCountsAndNames}(n=${v.pagedTenantsChecked}) tenantIdSearch=${v.tenantIdSearchMatched} filters=${v.crossTenantFiltersMatched}(n=${v.crossTenantRowsChecked}) humanNames=${v.crossTenantEntriesHaveHumanNames} summaries=${v.summariesAndStorageStatesValid} resolve=${v.resolveBatchMatched}(n=${v.resolveBatchCount}) rejectCombined=${v.acrossTenantsWithTenantIdRejected}`,
  );
  console.log(
    `process: rss=${formatMiB(tier.processAfterQueries.rssBytes)} ws=${formatMiB(tier.processAfterQueries.workingSetBytes)} fds=${tier.processAfterQueries.fdCount} openDbFds=${tier.processAfterQueries.openDbFdCount} engineOpen=${tier.processAfterQueries.engineOpenDatabases} diskDbs=${tier.processAfterQueries.diskDbFileCount}`,
  );
  console.log(
    `cold-opens: detected=${tier.coldOpenAudit.coldOpensDetected} (engine ${tier.coldOpenAudit.beforeEngineOpen}->${tier.coldOpenAudit.afterEngineOpen}, openDbFds ${tier.coldOpenAudit.beforeOpenDbFds}->${tier.coldOpenAudit.afterOpenDbFds}, diskDbs ${tier.coldOpenAudit.beforeDiskDbFiles}->${tier.coldOpenAudit.afterDiskDbFiles})`,
  );
  console.log("http latencies (ms):");
  for (const [name, stat] of Object.entries(tier.http)) {
    console.log(
      `  ${name.padEnd(42)} n=${String(stat.samples).padEnd(3)} reqs=${stat.requestsPerOp} rows=${String(stat.rowsReturned).padEnd(3)} p50=${stat.p50Ms.toFixed(2).padStart(7)} p95=${stat.p95Ms.toFixed(2).padStart(7)} max=${stat.maxMs.toFixed(2).padStart(7)}`,
    );
  }
  console.log(
    `signup-burst: ${tier.signupBurst.succeeded}/${tier.signupBurst.requested} ok (c=${tier.signupBurst.concurrency}) total=${tier.signupBurst.totalMs}ms rate=${tier.signupBurst.throughputPerSec}/s p50=${tier.signupBurst.latency.p50Ms}ms p95=${tier.signupBurst.latency.p95Ms}ms`,
  );
  console.log(
    `schema-rollout: previewColdOpens=${tier.schemaRollout.previewColdOpens} states=${JSON.stringify(tier.schemaRollout.previewStates)} batch1=${tier.schemaRollout.batch1Applied}/2 (${tier.schemaRollout.batch1DurationMs}ms) retrySkipped=${tier.schemaRollout.retrySkippedAlreadyApplied} retryNew=${tier.schemaRollout.retryNewlyApplied} retryPending=${tier.schemaRollout.retryPendingCold} (${tier.schemaRollout.retryDurationMs}ms) clean=${tier.schemaRollout.interruptedResumedCleanly}`,
  );
  console.log(
    `single-db-restore: backup=${tier.singleDbRestore.backupDurationMs}ms restore=${tier.singleDbRestore.restoreDurationMs}ms epoch=${tier.singleDbRestore.restoreEpoch} rewound=${tier.singleDbRestore.targetRewound} siblingOk=${tier.singleDbRestore.siblingUntouched} siblingColdOpens=${tier.singleDbRestore.siblingColdOpens} postBackupWrites=${tier.singleDbRestore.postBackupWritesMs}ms`,
  );
}

async function main(): Promise<number> {
  const config = parseConfig();
  console.log(`server-dll: ${config.serverDll}`);
  console.log(
    `config: small=${config.smallTenants} large=${config.largeTenants} dbs/tenant=${config.dbsPerTenant} samples=${config.samples} warmup=${config.warmup} burst=${config.burstCount}@c${config.burstConcurrency} analyticsDbs=${config.analyticsDbs}`,
  );

  const small = await runScaleTier(config, "1k", config.smallTenants);
  printTier(small);

  const large = await runScaleTier(config, "100k", config.largeTenants);
  printTier(large);

  const replication = config.runReplication ? await runReplicationScaleCheck(config) : null;
  if (replication !== null) {
    console.log(
      `\n=== Replication (2-node gru-1 <-> fra-1, split=${replication.platformSplit}, ${replication.seededTenants} tenants / ${replication.seededDbs} DBs) ===`,
    );
    console.log(
      `startup: gru-1=${replication.node1StartupMs}ms fra-1=${replication.node2StartupMs}ms | active: gru-1=${replication.node1ActiveDatabases} fra-1=${replication.node2ActiveDatabases} | openDbs: gru-1=${replication.node1OpenDatabases} fra-1=${replication.node2OpenDatabases}`,
    );
    console.log(
      `lag: tenantCreate=${replication.tenantCreateLagMs}ms hotWrite=${replication.hotWriteLagMs}ms singleDbRestore=${replication.singleDbRestoreLagMs}ms | statusEndpoint p50=${replication.statusEndpointLatency.p50Ms}ms p95=${replication.statusEndpointLatency.p95Ms}ms`,
    );
    console.log(`rss: gru-1=${formatMiB(replication.node1RssBytes)} fra-1=${formatMiB(replication.node2RssBytes)}`);
  }

  const tiers = [small, large];
  const fiftyRowsInAtMostTwoRequests = tiers.every(
    (t) =>
      (t.http["tenants_first_page"]?.rowsReturned ?? 0) === 50 &&
      (t.http["tenants_first_page"]?.requestsPerOp ?? 99) <= 2 &&
      (t.http["directory_ordinary_first_page"]?.rowsReturned ?? 0) === 50 &&
      (t.http["directory_ordinary_first_page"]?.requestsPerOp ?? 99) <= 2 &&
      (t.http["directory_cross_tenant_first_page"]?.rowsReturned ?? 0) === 50 &&
      (t.http["directory_cross_tenant_first_page"]?.requestsPerOp ?? 99) <= 2 &&
      (t.tenantCount < 1000 ||
        ((t.http["tenants_type_person_page"]?.rowsReturned ?? 0) === 50 &&
          (t.http["tenants_type_person_page"]?.requestsPerOp ?? 99) <= 2 &&
          (t.http["directory_cross_tenant_combined_filters"]?.rowsReturned ?? 0) === 50 &&
          (t.http["directory_cross_tenant_combined_filters"]?.requestsPerOp ?? 99) <= 2)),
  );
  const crossTenantDirectoryAndCountsPassed = tiers.every((t) => t.directoryVerification.allPassed);
  const zeroColdOpens = tiers.every(
    (t) =>
      t.coldOpenAudit.coldOpensDetected === 0 &&
      t.schemaRollout.previewColdOpens === 0 &&
      t.singleDbRestore.siblingColdOpens === 0,
  );
  const regionalP95Under500Ms = tiers.every((t) =>
    Object.values(t.http).every((stat) => stat.p95Ms < 500),
  );

  const report: FullBenchReport = {
    serverDll: config.serverDll,
    timestamp: new Date().toISOString(),
    config,
    tiers,
    replication,
    goals: {
      restoreAndRolloutPassed: tiers.every((tier) => tier.singleDbRestore.targetRewound &&
        tier.singleDbRestore.siblingUntouched && tier.schemaRollout.interruptedResumedCleanly),
      fiftyRowsInAtMostTwoRequests,
      crossTenantDirectoryAndCountsPassed,
      zeroColdOpens,
      regionalP95Under500Ms,
    },
  };

  console.log(`\n=== Goals ===\n${JSON.stringify(report.goals, null, 2)}`);
  if (config.jsonOut !== undefined) {
    fs.writeFileSync(config.jsonOut, `${JSON.stringify(report, null, 2)}\n`);
    console.log(`json report written to ${config.jsonOut}`);
  }
  return Object.values(report.goals).every(Boolean) ? 0 : 1;
}

process.exitCode = await main().catch((error: unknown) => {
  console.error(error instanceof Error ? error.stack ?? error.message : String(error));
  return 1;
});
