import { parseArgs } from "node:util";
import { Context } from "./src/context.ts";
import { HttpClient } from "./src/http.ts";
import { apiSurfacePhase } from "./src/phases/api-surface.ts";
import { appsPhase, prepareStarter } from "./src/phases/apps.ts";
import { authSecurityPhase } from "./src/phases/auth-security.ts";
import { authPhase } from "./src/phases/auth.ts";
import { containersPhase } from "./src/phases/containers.ts";
import { enginePhase } from "./src/phases/engine.ts";
import { filesBillingPhase } from "./src/phases/files-billing.ts";
import { livePhase } from "./src/phases/live.ts";
import { platformDogfoodPhase } from "./src/phases/platform-dogfood.ts";
import { queuesRealtimePhase } from "./src/phases/queues-realtime.ts";
import { readCdnPhase } from "./src/phases/read-cdn.ts";
import { replicationPhase } from "./src/phases/replication.ts";
import { teamAuditPhase } from "./src/phases/team-audit.ts";
import { tenantIsolationPhase } from "./src/phases/tenant-isolation.ts";
import { tieringBackupsPhase } from "./src/phases/tiering-backups.ts";
import { Runner, type Step } from "./src/runner.ts";
import { resolveServerBinary, ServerProcess } from "./src/server.ts";

const phases = {
  auth: authPhase,
  auth_security: authSecurityPhase,
  platform_dogfood: platformDogfoodPhase,
  engine: enginePhase,
  api_surface: apiSurfacePhase,
  read_cdn: readCdnPhase,
  live: livePhase,
  queues_realtime: queuesRealtimePhase,
  files_billing: filesBillingPhase,
  team_audit: teamAuditPhase,
  tiering_backups: tieringBackupsPhase,
  tenant_isolation: tenantIsolationPhase,
  apps: appsPhase,
  containers: containersPhase,
  replication: replicationPhase,
} as const satisfies Record<string, (ctx: Context, step: Step) => Promise<void>>;

type PhaseName = keyof typeof phases;

const allPhases = Object.keys(phases) as PhaseName[];

const isPhase = (name: string): name is PhaseName => Object.hasOwn(phases, name);

function selectPhases(): PhaseName[] {
  const { values } = parseArgs({ options: { filter: { type: "string" } }, strict: true });
  if (values.filter === undefined) {
    return allPhases;
  }
  const requested = values.filter.split(",").map((s) => s.trim()).filter((s) => s.length > 0);
  const unknown = requested.filter((name) => !isPhase(name));
  if (unknown.length > 0 || requested.length === 0) {
    throw new Error(`--filter accepts a comma-separated subset of: ${allPhases.join(", ")} (got ${values.filter})`);
  }
  return allPhases.filter((name) => requested.includes(name));
}

async function main(): Promise<number> {
  const selected = selectPhases();
  const binary = resolveServerBinary();
  const server = await ServerProcess.create(binary);
  const starter = selected.includes("apps") ? prepareStarter() : undefined;
  let replicationCheck: Promise<void> | undefined;
  const shutdown = (signal: NodeJS.Signals): void => {
    console.log(`\nreceived ${signal}, stopping server`);
    void server.stop().finally(async () => {
      try {
        await Promise.all([replicationCheck, starter]);
      } finally {
        process.exit(130);
      }
    });
  };
  process.once("SIGINT", shutdown);
  process.once("SIGTERM", shutdown);
  console.log(`server  ${binary}\nruntime ${server.dotnetRoot ?? process.env["DOTNET_ROOT"] ?? "default"}\nurl     ${server.baseUrl}\ndata    ${server.dataDir}\ns3      ${server.s3Dir}\nmail    ${server.mailDir}\nphases  ${selected.join(", ")}`);
  const started = Date.now();
  try {
    server.start();
    const ctx = new Context(new HttpClient(server.baseUrl), server.dataDir, server.mailDir, server.purgeCapture, server.s3Dir);
    const runner = new Runner(server);
    if (selected.includes("replication")) {
      replicationCheck = runner.phase("replication", (step) => phases.replication(ctx, step));
    }
    try {
      await server.waitUntilReady(20_000);
    } catch (error) {
      console.error(`server failed to start: ${error instanceof Error ? error.message : String(error)}\n--- server log ---\n${server.logs.dump()}`);
      return 1;
    }
    for (const name of selected) {
      if (name !== "replication") {
        await runner.phase(name, (step) => phases[name](ctx, step, starter));
      }
    }
    await replicationCheck;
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
    await Promise.all([server.stop(), replicationCheck, starter]);
    console.log(`server stopped, removed ${server.dataDir}, ${server.s3Dir} and ${server.mailDir}`);
  }
}

process.exitCode = await main().catch((error: unknown) => {
  console.error(error instanceof Error ? error.message : String(error));
  return 1;
});
