import type { ChildProcess } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { equal, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { delay, readKvEntry, spawnBroker, stopProcess, waitFor } from "./queue-owner.ts";

type StopCluster = {
  readonly nodes: readonly ClusterNode[];
  readonly clients: readonly HttpClient[];
  readonly nats: number;
  readonly token: string;
  readonly databases: string;
};

const leaseKey = (node: string): string => `lease.${createHash("sha256").update(node).digest("hex")}`;

export async function queueStopPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-queue-stop-"));
  const nodes: ClusterNode[] = [];
  const brokers: ChildProcess[] = [];
  try {
    const cluster = await startCluster(root, nodes, brokers);
    await step("a server that stops gives its queue lease back, so two servers can restart one after the other and the queues go on", () => restartInTurn(cluster));
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    await Promise.all(brokers.map((broker) => stopProcess(broker)));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function startCluster(root: string, nodes: ClusterNode[], brokers: ChildProcess[]): Promise<StopCluster> {
  const ports = (await reservePorts(8)).ports;
  const port = (index: number): number => {
    const value = ports[index];
    ok(value !== undefined, "a reserved port");
    return value;
  };
  const conf = path.join(root, "nats.conf");
  fs.writeFileSync(conf, [`server_name: n1`, `host: 127.0.0.1`, `port: ${port(0)}`, `http: 127.0.0.1:${port(1)}`, `jetstream { store_dir: "${path.join(root, "nats")}" }`].join("\n"));
  brokers.push(spawnBroker({ name: "n1", client: port(0), proxy: port(0), route: port(0), http: port(1), conf }));
  await waitFor("the broker", 10_000, async () => { ok((await fetch(`http://127.0.0.1:${port(1)}/healthz`)).ok, "healthy"); });

  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify([0, 1].map((i) => ({ nodeId: `gru-${i + 1}`, region: "gru", host: "127.0.0.1", internalHttpPort: port(3 + i * 2) }))));
  const env = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: randomBytes(24).toString("hex"),
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_OIDC_ISSUER: "http://queue-stop.test",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_REPLICATION_INTERVAL_MS: "100",
    TS_NATS_URL: `nats://127.0.0.1:${port(0)}`,
    TS_NATS_REPLICAS: "1",
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
  };
  for (const i of [0, 1]) {
    const name = `gru-${i + 1}`;
    const dataDir = path.join(root, name);
    fs.mkdirSync(dataDir);
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region: "gru", port: port(2 + i * 2), internalPort: port(3 + i * 2), dataDir, env: { ...env, TS_INTERNAL_PORT: String(port(3 + i * 2)) } });
    nodes.push(node);
    node.start();
  }
  await Promise.all(nodes.map((node) => node.waitReady(startLimitMs)));
  const clients = nodes.map((node) => new HttpClient(node.url));
  const first = clients[0];
  ok(first !== undefined, "a first server");
  const session = str(expectJson(await first.post("/auth/register", { email: `stop-${randomBytes(4).toString("hex")}@example.com`, password: "queue-stop-password-1234", name: "Queue Stop" }), 201, "sign up")["token"], "token");
  const project = str(expectJson(await first.post("/projects", { name: "queue_stop" }, { token: session }), 201, "project")["id"], "project id");
  const databases = `/projects/${project}/databases`;
  expectJson(await first.post(databases, { name: "work" }, { token: session }), 201, "database");
  return { nodes, clients, nats: port(0), token: session, databases };
}

async function gracefulStop(node: ClusterNode): Promise<void> {
  process.kill(node.pid ?? 0, "SIGTERM");
  equal((await node.waitExit(30_000))?.code, 0, `${node.spec.name} stops by itself within 30 s`);
}

async function lease(cluster: StopCluster, node: ClusterNode): Promise<Record<string, unknown>> {
  const entry = await readKvEntry(cluster.nats, leaseKey(node.spec.name));
  ok(entry !== null, `a lease of ${node.spec.name}`);
  return entry.data;
}

async function send(cluster: StopCluster, server: number, database: string, body: unknown): Promise<number> {
  return (await cluster.clients[server]!.post(`${cluster.databases}/${database}/queues/jobs/send`, { body }, { token: cluster.token })).status;
}

async function restartInTurn(cluster: StopCluster): Promise<void> {
  const [one, two] = cluster.nodes;
  ok(one !== undefined && two !== undefined, "two servers");
  await waitFor("the first send", 30_000, async () => { equal(await send(cluster, 0, "work", 1), 200, "send"); });
  await delay(1_000);
  await gracefulStop(one);
  equal((await lease(cluster, one))["state"], "stopped", "the lease of the server that stopped");
  one.start();
  await one.waitReady(startLimitMs);
  await delay(1_500);
  equal((await lease(cluster, one))["state"], "active", "the lease after the restart");
  await waitFor("the queue on the second server", 5_000, async () => { equal(await send(cluster, 1, "work", 2), 200, "send"); });
  await delay(1_000);
  const stopping = Date.now();
  const stopped = gracefulStop(two);
  await delay(50);
  await waitFor("the queue on the server that restarted", 5_000, async () => { equal(await send(cluster, 0, "work", 3), 200, "send"); }, 50);
  const taken = Date.now() - stopping;
  await stopped;
  ok(taken < 5_000, `the queue went on after ${taken} ms`);
  two.start();
  await two.waitReady(startLimitMs);
}
