import type { ChildProcess } from "node:child_process";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, num, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { createTenant } from "../tenant.ts";
import { delay, spawnBroker, stopProcess, waitFor } from "./queue-owner.ts";

type Site = { readonly node: ClusterNode; readonly http: HttpClient; readonly internal: HttpClient };
export type Cluster = { readonly gru1: Site; readonly gru2: Site; readonly fra: Site; readonly token: string; readonly databases: string; readonly peer: Record<string, string> };

const windowSeconds = 3;

export async function queueFollowPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-queue-follow-"));
  const nodes: ClusterNode[] = [];
  const brokers: ChildProcess[] = [];
  try {
    const cluster = await start(root, nodes, brokers);
    await step("queues move to the region that uses them, while every message arrives once and no call fails for a client that comes again when asked", () => followUse(cluster));
    await step("queues that two regions use stay where they are", () => stayWhenShared(cluster));
    await step("at a planned stop the queues go to a server of the same region", () => stopNearby(cluster));
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    await Promise.all(brokers.map((broker) => stopProcess(broker)));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

export async function start(root: string, nodes: ClusterNode[], brokers: ChildProcess[]): Promise<Cluster> {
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
  const specs = [["gru-1", "gru"], ["gru-2", "gru"], ["fra-1", "fra"]] as const;
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify(specs.map(([nodeId, region], i) => ({ nodeId, region, host: "127.0.0.1", internalHttpPort: port(3 + i * 2) }))));
  const secret = randomBytes(24).toString("hex");
  const env = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: secret,
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_OIDC_ISSUER: "http://queue-follow.test",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_REPLICATION_INTERVAL_MS: "250",
    TS_NATS_URL: `nats://127.0.0.1:${port(0)}`,
    TS_NATS_REPLICAS: "1",
    TS_QUEUE_FOLLOW_SECONDS: String(windowSeconds),
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
  };
  const sites = specs.map(([name, region], i): Site => {
    const dataDir = path.join(root, name);
    fs.mkdirSync(dataDir);
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region, port: port(2 + i * 2), internalPort: port(3 + i * 2), dataDir, env: { ...env, TS_INTERNAL_PORT: String(port(3 + i * 2)) } });
    nodes.push(node);
    node.start();
    return { node, http: new HttpClient(node.url), internal: new HttpClient(str(node.internalUrl, "internal url")) };
  });
  await Promise.all(sites.map((site) => site.node.waitReady(startLimitMs)));
  const [gru1, gru2, fra] = sites;
  ok(gru1 !== undefined && gru2 !== undefined && fra !== undefined, "three servers");
  const tenant = await createTenant(gru1.http, "follow", "first", true);
  const token = tenant.key;
  const databases = `/projects/${tenant.projectId}/databases`;
  for (const name of ["work", "shared", "near1", "near2", "near3"]) expectJson(await gru1.http.post(databases, { name, regions: ["gru", "fra"] }, { token }), 201, `database ${name}`);
  await waitFor("fra knows the databases", 20_000, async () => { for (const name of ["work", "shared"]) equal((await fra.http.get(`${databases}/${name}`, { token })).status, 200, name); });
  return { gru1, gru2, fra, token, databases, peer: { "x-terrascale-peer-secret": secret } };
}

async function servedBy(cluster: Cluster, database: string): Promise<string> {
  for (const site of [cluster.gru1, cluster.gru2, cluster.fra]) {
    if (site.node.pid === undefined) continue;
    const direct = await site.http.send("GET", `${cluster.databases}/${database}/queues/jobs`, { token: cluster.token, headers: { "x-terrascale-queue-hop": "2" } });
    if (direct.status === 200) return site.node.spec.name;
  }
  throw new Error(`no server serves ${database}`);
}

const call = (cluster: Cluster, site: Site, database: string, action: string, json: object): Promise<HttpResponse> =>
  site.http.send("POST", `${cluster.databases}/${database}/queues/jobs/${action}`, { token: cluster.token, json, timeoutMs: 30_000 });

async function followUse(cluster: Cluster): Promise<void> {
  const failed: string[] = [];
  let again = 0;
  const seen = new Map<number, number>();
  const checked = async (site: Site, action: string, json: object): Promise<HttpResponse> => {
    let answer = await call(cluster, site, "work", action, json);
    for (let i = 0; i < 5 && answer.status === 503 && obj(answer.body, "refusal")["code"] === "queue_moving"; i++) {
      again++;
      await delay(Number(answer.headers.get("retry-after")) * 1_000);
      answer = await call(cluster, site, "work", action, json);
    }
    if (answer.status !== 200) failed.push(`${action} ${answer.status} ${answer.text.slice(0, 120)}`);
    return answer;
  };
  equal((await checked(cluster.gru1, "send", { body: { n: 0 } })).status, 200, "the first message in gru");
  ok((await servedBy(cluster, "work")).startsWith("gru"), "the queue starts where it was used first");
  let sent = 1;
  let running = true;
  const slowest = { send: 0 };
  const send = async (): Promise<void> => {
    while (running) {
      const n = sent++;
      const started = Date.now();
      await checked(cluster.fra, "send", { body: { n } });
      slowest.send = Math.max(slowest.send, Date.now() - started);
      await delay(10);
    }
  };
  const work = async (): Promise<void> => {
    while (running || seen.size < sent) {
      const answer = await checked(cluster.fra, "receive", { limit: 10, waitMs: 5_000, visibilitySeconds: 60 });
      if (answer.status !== 200) continue;
      for (const item of arr(obj(answer.body, "received")["messages"], "messages")) {
        const message = obj(item, "message");
        const n = num(obj(message["body"], "body")["n"], "n");
        seen.set(n, (seen.get(n) ?? 0) + 1);
        await checked(cluster.fra, "ack", { id: message["id"], lease: message["lease"] });
      }
    }
  };
  const workers = [...Array.from({ length: 20 }, () => send()), ...Array.from({ length: 4 }, () => work())];
  const began = Date.now();
  try {
    await waitFor("the queue moves to fra", 45_000, async () => { equal(await servedBy(cluster, "work"), "fra-1", "the server of the queue"); });
    console.log(`      the queue moved after ${Date.now() - began} ms`);
    await delay(2_000);
  } finally {
    running = false;
  }
  await Promise.race([Promise.all(workers), delay(30_000)]);
  console.log(`      ${sent} messages, the slowest send took ${slowest.send} ms, ${again} calls were asked to come again`);
  equal(failed, [], "no call failed");
  equal([seen.size, [...seen.values()].filter((times) => times !== 1).length], [sent, 0], "every message arrived once");

  const waiting = call(cluster, cluster.fra, "work", "receive", { limit: 1, waitMs: 20_000 });
  await delay(500);
  const started = Date.now();
  equal((await call(cluster, cluster.fra, "work", "send", { body: { n: -1 } })).status, 200, "a send after the move");
  equal(arr(obj((await waiting).body, "received")["messages"], "messages").length, 1, "a waiting worker is woken");
  ok(Date.now() - started < 2_000, "at once");
}

async function stayWhenShared(cluster: Cluster): Promise<void> {
  equal((await call(cluster, cluster.gru1, "shared", "send", { body: 1 })).status, 200, "the first message");
  const before = await servedBy(cluster, "shared");
  const until = Date.now() + windowSeconds * 3_500;
  while (Date.now() < until) {
    for (const site of [cluster.gru1, cluster.fra]) equal((await call(cluster, site, "shared", "send", { body: 1 })).status, 200, "a send");
    await delay(50);
  }
  equal(await servedBy(cluster, "shared"), before, "the queue stays");
}

async function stopNearby(cluster: Cluster): Promise<void> {
  const names = ["near1", "near2", "near3"];
  for (const name of names) equal((await call(cluster, cluster.gru1, name, "send", { body: 1 })).status, 200, `a message in ${name}`);
  for (const name of names) equal(await servedBy(cluster, name), "gru-1", `${name} is served where it was used`);
  await cluster.gru1.node.stop();
  await waitFor("gru-2 serves all of them", 30_000, async () => { for (const name of names) equal(await servedBy(cluster, name), "gru-2", name); });
  for (const name of names) equal((await call(cluster, cluster.gru2, name, "send", { body: 2 })).status, 200, `a message after the stop in ${name}`);
}
