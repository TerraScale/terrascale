import { spawn, type ChildProcess } from "node:child_process";
import { randomBytes } from "node:crypto";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { HttpClient } from "../../e2e/src/http.ts";
import { reservePorts, resolveServerBinary, ServerProcess } from "../../e2e/src/server.ts";
import { createTenant } from "../../e2e/src/tenant.ts";

const args = process.argv.slice(2);
const reserved = /^--?(?:target|verify-dispatch|nats-(?:url|replicas|sync-always|server-bin|store-dir)|ts-(?:base-url|api-key))(?:=|$)/;
if (args.some((arg) => reserved.test(arg))) {
  console.error("The local cluster owns both targets, their endpoints, storage and replication. Set NATS_SERVER_BIN to choose the broker binary.");
  process.exit(2);
}

const brokerBinary = process.env.NATS_SERVER_BIN || "nats-server";
const serverBinary = resolveServerBinary();
for (const key of Object.keys(process.env)) {
  if (/^(?:TS_|NATS_|SENTRY_)/.test(key)) {
    delete process.env[key];
  }
}
Object.assign(process.env, {
  NO_PROXY: "127.0.0.1,localhost",
  no_proxy: "127.0.0.1,localhost",
  TS_NATS_REPLICAS: "3",
  TS_CHANNELS_INBOUND_RATE: "1000000",
  TS_CHANNELS_INBOUND_BURST: "1000000",
  TS_CHANNELS_SEND_QUEUE: "65536",
});

const loopback = "127.0.0.1";
const abort = new AbortController();
const children = new Set<ChildProcess>();
const secret = () => randomBytes(24).toString("hex");
const cluster = "bench_" + secret();
const clientPassword = secret();
const routePassword = secret();
const stop = () => abort.abort();
process.once("SIGINT", stop);
process.once("SIGTERM", stop);

function launch(binary: string, argv: string[], env: NodeJS.ProcessEnv, benchmark = false): Promise<number> {
  abort.signal.throwIfAborted();
  const child = spawn(binary, argv, { env, stdio: benchmark ? "inherit" : "ignore" });
  children.add(child);
  return new Promise<number>((resolve) => {
    child.once("error", (error) => {
      console.error(`Could not run ${binary} (${error.message})`);
      children.delete(child);
      stop();
      resolve(1);
    });
    child.once("exit", (code) => {
      children.delete(child);
      if (!benchmark && !abort.signal.aborted) {
        console.error("A local broker exited unexpectedly.");
        stop();
      }
      resolve(code ?? 1);
    });
  });
}

async function waitForCluster(monitors: number[]): Promise<void> {
  const deadline = Date.now() + 30_000;
  while (Date.now() < deadline) {
    abort.signal.throwIfAborted();
    const leaders = await Promise.all(monitors.map(async (port) => {
      try {
        const response = await fetch(`http://${loopback}:${port}/jsz`, { signal: AbortSignal.timeout(1000) });
        const { meta_cluster: meta } = await response.json() as { meta_cluster?: { leader?: string; cluster_size?: number } };
        return meta?.cluster_size === 3 ? meta.leader : undefined;
      } catch {
        return undefined;
      }
    }));
    if (leaders[0] && new Set(leaders).size === 1) {
      return;
    }
    await delay(100, undefined, { signal: abort.signal });
  }
  throw new Error("The three JetStream nodes did not elect a common leader in 30 seconds.");
}

async function run(): Promise<number> {
  const root = mkdtempSync(join(tmpdir(), "terrascale-messaging-"));
  const exits: Promise<number>[] = [];
  let ports: Awaited<ReturnType<typeof reservePorts>> | undefined;
  let server: ServerProcess | undefined;
  const terminate = () => {
    for (const child of children) {
      child.kill("SIGTERM");
    }
  };
  abort.signal.addEventListener("abort", terminate, { once: true });
  try {
    ports = await reservePorts(9);
    const clients = ports.ports.slice(0, 3);
    const routers = ports.ports.slice(3, 6);
    const monitors = ports.ports.slice(6);
    const routes = routers.map((port) => `nats-route://route:${routePassword}@${loopback}:${port}`);
    for (const [index, port] of clients.entries()) {
      const config = join(root, `node-${index}.conf`);
      writeFileSync(config, JSON.stringify({
        server_name: `${cluster}_${index}`,
        listen: `${loopback}:${port}`,
        http: `${loopback}:${monitors[index]}`,
        authorization: { user: "bench", password: clientPassword },
        jetstream: { store_dir: join(root, `store-${index}`) },
        cluster: {
          name: cluster,
          listen: `${loopback}:${routers[index]}`,
          authorization: { user: "route", password: routePassword },
          routes: routes.filter((_, i) => i !== index),
        },
      }), { mode: 0o600 });
      exits.push(launch(brokerBinary, ["-c", config], process.env));
    }
    await waitForCluster(monitors);
    const url = `nats://bench:${clientPassword}@${loopback}:${clients[0]}`;
    process.env.TS_NATS_URL = url;
    server = await ServerProcess.create(serverBinary);
    server.start();
    await server.waitUntilReady(30_000);
    const tenant = await createTenant(new HttpClient(server.baseUrl), "messaging", "qdb", true);
    console.log("Local R3 cluster ready. Both targets share three loopback brokers. WebSocket rate and burst are 1M, with a 65,536-frame send queue.");
    const finished = launch(join(import.meta.dirname, "messaging-bench"), ["--target=both", "--nats-replicas=3", "--verify-dispatch", ...args], {
      ...process.env,
      NATS_URL: url,
      TS_DB_BASE_URL: server.baseUrl + "/databases/qdb",
      TS_API_KEY: tenant.key,
    }, true);
    exits.push(finished);
    const result = await finished;
    return abort.signal.aborted ? 1 : result;
  } finally {
    try {
      await server?.stop();
    } finally {
      stop();
      terminate();
      const timeout = setTimeout(() => {
        for (const child of children) {
          child.kill("SIGKILL");
        }
      }, 5000);
      await Promise.all(exits);
      clearTimeout(timeout);
      await ports?.release();
      rmSync(root, { recursive: true, force: true });
    }
  }
}

try {
  process.exitCode = await run();
} catch (error) {
  if (!abort.signal.aborted || !(error instanceof Error) || error.name !== "AbortError") {
    console.error(error instanceof Error ? error.message : "Local benchmark failed.");
  }
  process.exitCode = 1;
}
