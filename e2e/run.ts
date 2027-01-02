import { parseArgs } from "node:util";
import { Context } from "./src/context.ts";
import { HttpClient } from "./src/http.ts";
import { apiSurfacePhase } from "./src/phases/api-surface.ts";
import { customHostnamesStep } from "./src/phases/custom-hostnames.ts";
import { appAuthPhase, appPaymentsPhase, appsPhase, prepareStarter } from "./src/phases/apps.ts";
import { authSecurityPhase } from "./src/phases/auth-security.ts";
import { authPhase } from "./src/phases/auth.ts";
import { backupCoveragePhase } from "./src/phases/backup-coverage.ts";
import { bookmarkRacePhase } from "./src/phases/bookmark-race.ts";
import { cleanStopPhase } from "./src/phases/clean-stop.ts";
import { busyServersPhase } from "./src/phases/busy-servers.ts";
import { cachePurgesPhase } from "./src/phases/cache-purges.ts";
import { consoleDataDialogsPhase } from "./src/phases/console-data-dialogs.ts";
import { databaseLifecyclePhase } from "./src/phases/database-lifecycle.ts";
import { enginePhase } from "./src/phases/engine.ts";
import { filesBillingPhase } from "./src/phases/files-billing.ts";
import { functionsCapacityPhase } from "./src/phases/functions-capacity.ts";
import { functionsApiPhase } from "./src/phases/functions-api.ts";
import { functionsJavaScriptPhase } from "./src/phases/functions-javascript.ts";
import { functionsRegionsPhase } from "./src/phases/functions-regions.ts";
import { functionsRuntimeCallsPhase, functionsRuntimePhase } from "./src/phases/functions-runtime.ts";
import { hotRowsPhase } from "./src/phases/hot-rows.ts";
import { livePhase } from "./src/phases/live.ts";
import { largeTransactionsPhase } from "./src/phases/large-transactions.ts";
import { localServerPhase } from "./src/phases/local-server.ts";
import { mcpPhase } from "./src/phases/mcp.ts";
import { memoryGuardPhase } from "./src/phases/memory-guard.ts";
import { platformDogfoodPhase } from "./src/phases/platform-dogfood.ts";
import { projectDeletionPhase } from "./src/phases/project-deletion.ts";
import { queuesRealtimePhase } from "./src/phases/queues-realtime.ts";
import { queueCatchUpPhase } from "./src/phases/queue-catch-up.ts";
import { queueFeaturesPhase } from "./src/phases/queue-features.ts";
import { queueFollowPhase } from "./src/phases/queue-follow.ts";
import { queueReplicationPhase } from "./src/phases/queue-replication.ts";
import { queueOwnerPhase } from "./src/phases/queue-owner.ts";
import { queueStopPhase } from "./src/phases/queue-stop.ts";
import { strongConsistencyPhase } from "./src/phases/strong-consistency.ts";
import { consistencyChangesPhase } from "./src/phases/consistency-changes.ts";
import { regionalConsistencyPhase } from "./src/phases/regional-consistency.ts";
import { consistencyModelPhase } from "./src/phases/consistency-model.ts";
import { userPoolsPhase } from "./src/phases/user-pools.ts";
import { readCdnPhase } from "./src/phases/read-cdn.ts";
import { replicationPhase } from "./src/phases/replication.ts";
import { responseSizesPhase } from "./src/phases/response-sizes.ts";
import { newServerPhase } from "./src/phases/new-server.ts";
import { quietDatabasesPhase } from "./src/phases/quiet-databases.ts";
import { retirementPhase } from "./src/phases/retirement.ts";
import { retiredBackupsPhase } from "./src/phases/retired-backups.ts";
import { givenUpChangesPhase } from "./src/phases/given-up-changes.ts";
import { givenUpByTheLiveServer, remadeDatabasesPhase, remadeQueues } from "./src/phases/remade-databases.ts";
import { restoredDeletionsPhase } from "./src/phases/restored-deletions.ts";
import { startAfterKillPhase } from "./src/phases/start-after-kill.ts";
import { ownershipTransferPhase } from "./src/phases/ownership-transfer.ts";
import { rollingUpgradePhase } from "./src/phases/rolling-upgrade.ts";
import { teamAuditPhase } from "./src/phases/team-audit.ts";
import { tenantDeleteServersPhase } from "./src/phases/tenant-delete-servers.ts";
import { tenantIsolationPhase } from "./src/phases/tenant-isolation.ts";
import { tieringBackupsPhase } from "./src/phases/tiering-backups.ts";
import { uploadBudgetPhase } from "./src/phases/upload-budget.ts";
import { usageAlertsPhase } from "./src/phases/usage-alerts.ts";
import { databasesOfAServerOffTheList } from "./src/phases/owners-off-the-list.ts";
import { signInBookmarksPhase } from "./src/phases/sign-in-bookmarks.ts";
import { restingBackupsPhase } from "./src/phases/resting-backups.ts";
import { keptChangesPhase } from "./src/phases/kept-changes.ts";
import { schemaExchangePhase } from "./src/phases/schema-exchange.ts";
import { slowUploadsPhase } from "./src/phases/slow-uploads.ts";
import { wasmAppsRealtimePhase } from "./src/phases/wasm-apps-realtime.ts";
import { wasmInstancesPhase } from "./src/phases/wasm-instances.ts";
import { wasmAppsPhase } from "./src/phases/wasm-apps.ts";
import { prepareVerticalFixtures } from "./src/phases/wasm-verticals-fixtures.ts";
import { wasmVerticalsPhase } from "./src/phases/wasm-verticals.ts";
import { Runner, type Step } from "./src/runner.ts";
import { resolveServerBinary, ServerProcess, startLimitMs } from "./src/server.ts";
import { prepareWasmFixtures } from "./src/wasm-fixtures.ts";

const phases = {
  auth: authPhase,
  auth_security: authSecurityPhase,
  platform_dogfood: platformDogfoodPhase,
  engine: enginePhase,
  api_surface: apiSurfacePhase,
  response_sizes: responseSizesPhase,
  mcp: mcpPhase,
  read_cdn: readCdnPhase,
  live: livePhase,
  queues_realtime: queuesRealtimePhase,
  queue_replication: queueReplicationPhase,
  queue_catch_up: async (ctx, step) => {
    await queueCatchUpPhase(ctx, step);
    await remadeQueues(step);
  },
  queue_follow: queueFollowPhase,
  queue_features: queueFeaturesPhase,
  queue_owner: queueOwnerPhase,
  queue_stop: queueStopPhase,
  strong_consistency: strongConsistencyPhase,
  regional_consistency: regionalConsistencyPhase,
  consistency_changes: consistencyChangesPhase,
  consistency_model: async (ctx, step) => {
    await consistencyModelPhase(ctx, step);
    await databasesOfAServerOffTheList(step);
  },
  user_pools: userPoolsPhase,
  files_billing: filesBillingPhase,
  team_audit: teamAuditPhase,
  console_data_dialogs: consoleDataDialogsPhase,
  ownership_transfer: ownershipTransferPhase,
  tiering_backups: tieringBackupsPhase,
  tenant_isolation: tenantIsolationPhase,
  apps: appsPhase,
  app_auth: appAuthPhase,
  custom_hostnames: (_ctx: Context, step: Step) => customHostnamesStep(step),
  wasm_apps: wasmAppsPhase,
  wasm_instances: wasmInstancesPhase,
  wasm_apps_realtime: wasmAppsRealtimePhase,
  wasm_verticals: wasmVerticalsPhase,
  functions_runtime: functionsRuntimePhase,
  functions_runtime_calls: functionsRuntimeCallsPhase,
  functions_api: functionsApiPhase,
  functions_javascript: functionsJavaScriptPhase,
  functions_regions: functionsRegionsPhase,
  functions_capacity: functionsCapacityPhase,
  replication: replicationPhase,
  backup_coverage: backupCoveragePhase,
  bookmark_race: bookmarkRacePhase,
  sign_in_bookmarks: signInBookmarksPhase,
  cache_purges: cachePurgesPhase,
  clean_stop: cleanStopPhase,
  busy_servers: busyServersPhase,
  database_lifecycle: databaseLifecyclePhase,
  new_server: newServerPhase,
  project_deletion: projectDeletionPhase,
  tenant_delete: tenantDeleteServersPhase,
  retirement: async (ctx, step) => {
    await retirementPhase(ctx, step);
    await remadeDatabasesPhase(ctx, step);
  },
  retired_backups: retiredBackupsPhase,
  resting_backups: restingBackupsPhase,
  kept_changes: keptChangesPhase,
  given_up_changes: givenUpChangesPhase,
  restored_deletions: restoredDeletionsPhase,
  start_after_kill: startAfterKillPhase,
  hot_rows: hotRowsPhase,
  upload_budget: uploadBudgetPhase,
  slow_uploads: slowUploadsPhase,
  app_payments: appPaymentsPhase,
  usage_alerts: usageAlertsPhase,
  rolling_upgrade: async (ctx, step) => {
    await rollingUpgradePhase(ctx, step);
    await givenUpByTheLiveServer(step);
  },
  local_server: localServerPhase,
  large_transactions: largeTransactionsPhase,
  schema_exchange: schemaExchangePhase,
  memory_guard: memoryGuardPhase,
  quiet_databases: quietDatabasesPhase,
} as const satisfies Record<string, (ctx: Context, step: Step) => Promise<void>>;

type PhaseName = keyof typeof phases;

const allPhases = Object.keys(phases) as PhaseName[];

const isPhase = (name: string): name is PhaseName => Object.hasOwn(phases, name);

const isolatedLanes: readonly (readonly PhaseName[])[] = [
  ["replication", "restored_deletions", "bookmark_race", "sign_in_bookmarks", "clean_stop", "busy_servers", "database_lifecycle", "new_server", "project_deletion", "usage_alerts", "rolling_upgrade", "cache_purges"],
  ["retirement", "retired_backups", "resting_backups", "kept_changes", "given_up_changes", "upload_budget", "slow_uploads", "backup_coverage", "app_payments", "hot_rows", "local_server", "large_transactions", "tenant_delete", "schema_exchange", "memory_guard", "custom_hostnames", "wasm_apps", "wasm_apps_realtime", "wasm_verticals", "start_after_kill", "quiet_databases"],
  ["queue_replication", "queue_catch_up", "queue_stop", "queue_follow", "queue_features"],
  ["queue_owner", "strong_consistency", "regional_consistency", "consistency_changes", "consistency_model", "user_pools"],
];

const phasesBesideTheLiveServer: readonly PhaseName[] = ["rolling_upgrade", "cache_purges"];

const isIsolated = (name: PhaseName): boolean => isolatedLanes.some((lane) => lane.includes(name));

function namedPhases(option: string, value: string): PhaseName[] {
  const requested = value.split(",").map((s) => s.trim()).filter((s) => s.length > 0).flatMap((s): readonly string[] => (s === "beside_live" ? phasesBesideTheLiveServer : [s]));
  if (requested.length === 0 || !requested.every(isPhase)) {
    throw new Error(`${option} accepts a comma-separated subset of: ${allPhases.join(", ")}, or beside_live for those that need the server that is live (got ${value})`);
  }
  return requested;
}

function selectPhases(): PhaseName[] {
  const { values } = parseArgs({ options: { filter: { type: "string" }, except: { type: "string" } }, strict: true });
  if (values.filter !== undefined && values.except !== undefined) {
    throw new Error("--filter and --except cannot be combined");
  }
  if (values.except !== undefined) {
    const excluded = namedPhases("--except", values.except);
    const remaining = allPhases.filter((name) => !excluded.includes(name));
    if (remaining.length === 0) {
      throw new Error("--except names every phase, so nothing would run");
    }
    return remaining;
  }
  if (values.filter === undefined) {
    return allPhases;
  }
  const requested = namedPhases("--filter", values.filter);
  return allPhases.filter((name) => requested.includes(name));
}

async function main(): Promise<number> {
  const selected = selectPhases();
  const binary = resolveServerBinary();
  const server = await ServerProcess.create(binary);
  const starter = selected.includes("apps") || selected.includes("app_auth") || selected.includes("app_payments") ? prepareStarter() : undefined;
  const wasmFixtures = selected.includes("wasm_apps") || selected.includes("wasm_apps_realtime") ? prepareWasmFixtures() : undefined;
  const verticalFixtures = selected.includes("wasm_verticals") ? prepareVerticalFixtures() : undefined;
  const runPhase = (name: PhaseName, ctx: Context, step: Step): Promise<void> => {
    if (name === "wasm_apps") return wasmAppsPhase(ctx, step, wasmFixtures);
    if (name === "wasm_apps_realtime") return wasmAppsRealtimePhase(ctx, step, wasmFixtures);
    if (name === "wasm_verticals") return wasmVerticalsPhase(ctx, step, verticalFixtures);
    if (name === "app_auth") return appAuthPhase(ctx, step, starter);
    if (name === "apps") return appsPhase(ctx, step, starter);
    if (name === "app_payments") return appPaymentsPhase(ctx, step, starter);
    return phases[name](ctx, step);
  };
  let isolatedChecks: Promise<unknown> | undefined;
  const shutdown = (signal: NodeJS.Signals): void => {
    console.log(`\nreceived ${signal}, stopping server`);
    void server.stop().finally(async () => {
      try {
        await Promise.all([isolatedChecks, starter, wasmFixtures, verticalFixtures]);
      } finally {
        process.exit(130);
      }
    });
  };
  process.once("SIGINT", shutdown);
  process.once("SIGTERM", shutdown);
  console.log(`server  ${binary}\nruntime ${server.dotnetRoot ?? process.env["DOTNET_ROOT"] ?? "default"}\nurl     ${server.baseUrl}\ndata    ${server.dataDir}\ns3      ${server.s3Dir}\nmail    ${server.mailDir}\nphases  ${selected.join(", ")}`);
  const started = Date.now();
  const needsServer = !selected.every(isIsolated);
  try {
    if (needsServer) server.start();
    const ctx = new Context(new HttpClient(server.baseUrl), server.dataDir, server.mailDir, server.purgeCapture, server.s3Dir, server.paymentProviders);
    const runner = new Runner(server);
    const runLane = async (lane: readonly PhaseName[]) => {
      for (const name of lane) {
        if (selected.includes(name)) {
          await runner.phase(name, (step) => runPhase(name, ctx, step));
        }
      }
    };
    const serial = process.env["TS_E2E_SERIAL"] === "1";
    if (!serial) {
      const limit = Number(process.env["TS_E2E_LANES"] ?? isolatedLanes.length);
      if (!Number.isSafeInteger(limit) || limit < 1) throw new Error("TS_E2E_LANES must be a positive integer");
      const pending = isolatedLanes.filter(lane => lane.some(name => selected.includes(name)));
      const worker = async () => {
        for (let lane = pending.shift(); lane; lane = pending.shift()) await runLane(lane);
      };
      isolatedChecks = Promise.all(Array.from({ length: Math.min(limit, pending.length) }, worker));
    }
    try {
      if (needsServer) await server.waitUntilReady(startLimitMs);
    } catch (error) {
      console.error(`server failed to start: ${error instanceof Error ? error.message : String(error)}\n--- server log ---\n${server.logs.dump()}`);
      return 1;
    }
    for (const name of selected) {
      if (!isIsolated(name)) {
        await runner.phase(name, (step) => runPhase(name, ctx, step));
      }
    }
    if (serial) isolatedChecks = runLane(isolatedLanes.flat());
    await isolatedChecks;
    const seconds = ((Date.now() - started) / 1000).toFixed(1);
    if (runner.failures.length > 0) {
      console.log(`\n${runner.passed} steps passed, ${runner.failures.length} failed in ${seconds}s`);
      for (const failure of runner.failures) {
        console.log(`  ✗ [${failure.phase}] ${failure.step}: ${failure.message}`);
      }
      return 1;
    }
    console.log(`\nall ${runner.passed} steps passed across ${selected.length} phases in ${seconds}s`);
    return 0;
  } finally {
    await Promise.all([server.stop(), isolatedChecks, starter, wasmFixtures, verticalFixtures]);
    console.log(`server stopped, removed ${server.dataDir}, ${server.s3Dir} and ${server.mailDir}`);
  }
}

process.exitCode = await main().catch((error: unknown) => {
  console.error(error instanceof Error ? error.message : String(error));
  return 1;
});
