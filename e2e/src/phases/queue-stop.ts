import type { ChildProcess } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import fs from "node:fs";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { equal, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { delay, drainQueue, findDatabaseFile, readKvEntry, spawnBroker, stopProcess, waitFor } from "./queue-owner.ts";

type StopCluster = {
  readonly nodes: readonly ClusterNode[];
  readonly clients: readonly HttpClient[];
  readonly nats: number;
  readonly token: string;
  readonly databases: string;
  readonly replication: { push: boolean; pull: boolean; cutQueueAnswers: boolean; closeAfterCut: boolean };
  readonly peerSecret: string;
};

const leaseKey = (node: string): string => `lease.${createHash("sha256").update(node).digest("hex")}`;

export async function queueStopPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-queue-stop-"));
  const nodes: ClusterNode[] = [];
  const brokers: ChildProcess[] = [];
  const links: http.Server[] = [];
  try {
    const cluster = await startCluster(root, nodes, brokers, links);
    await step("a server that stops gives its queue lease back, so two servers can restart one after the other and the queues go on", () => restartInTurn(cluster));
    await step("a server that stops answers the new owner of a queue until that owner has every message", () => stopWhileBehind(cluster));
    await step("a slow call at a stop holds up neither the queues of other databases nor, for long, its own", () => stopWithSlowCall(cluster));
    await step("calls that wait longer than a stop allows are refused, and their queues still move before the server is gone", () => stopWithStuckCalls(cluster));
    await step("a queue call waits while its queue moves, also when another server passed it on, and only so many calls of a project wait", () => holdWhileMoving(cluster));
    await step("a server that retires gives its queues away at once, gets none, and can have queues again when the retirement is cancelled", () => retireAndReturn(cluster));
    await step("a call whose answer is lost on the way from the owner is not told that nothing was stored", () => loseAnswer(cluster));
    await step("a call that was carried out is not told that nothing was stored when its answer is lost and the owner can then not be reached, with a body or without", () => loseAnswerAndOwner(cluster, links));
    await step("a queue call does not wait for an owner that is dead", () => refuseAtOnceWithoutOwner(cluster));
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    await Promise.all(brokers.map((broker) => stopProcess(broker)));
    for (const link of links) { link.closeAllConnections(); link.close(); }
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function startCluster(root: string, nodes: ClusterNode[], brokers: ChildProcess[], links: http.Server[]): Promise<StopCluster> {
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

  const replication = { push: true, pull: true, cutQueueAnswers: false, closeAfterCut: false };
  for (const i of [0, 1]) links.push(await openLink(port(6 + i), port(3 + i * 2), replication));
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify([0, 1].map((i) => ({ nodeId: `gru-${i + 1}`, region: "gru", host: "127.0.0.1", internalHttpPort: port(6 + i) }))));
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
  for (const name of ["work", "calm"]) expectJson(await first.post(databases, { name }, { token: session }), 201, "database");
  return { nodes, clients, nats: port(0), token: session, databases, peerSecret: env.TS_PEER_SECRET, replication };
}

async function openLink(listen: number, target: number, replication: StopCluster["replication"]): Promise<http.Server> {
  const server = http.createServer((request, response) => {
    const url = request.url ?? "";
    if ((!replication.push && url.startsWith("/internal/replication/push")) || (!replication.pull && (url.startsWith("/internal/replication/pull") || url.startsWith("/internal/replication/snapshot")))) {
      request.resume();
      response.writeHead(429).end();
      return;
    }
    const upstream = http.request({ host: "127.0.0.1", port: target, path: url, method: request.method, headers: request.headers }, (reply) => {
      if (replication.cutQueueAnswers && url.includes("/queues/")) {
        reply.resume();
        reply.on("end", () => {
          if (replication.closeAfterCut) {
            server.close();
            server.closeIdleConnections();
          }
          setTimeout(() => request.socket.destroy(), replication.closeAfterCut ? 150 : 0);
        });
        return;
      }
      response.writeHead(reply.statusCode ?? 502, reply.headers);
      reply.pipe(response);
    });
    upstream.on("error", () => request.socket.destroy());
    request.pipe(upstream);
  });
  await new Promise<void>((resolve) => server.listen(listen, "127.0.0.1", resolve));
  return server;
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

async function sendResponse(cluster: StopCluster, server: number, body: unknown): Promise<readonly [number, unknown, string | null]> {
  const answer = await cluster.clients[server]!.post(`${cluster.databases}/work/queues/jobs/send`, { body }, { token: cluster.token });
  return [answer.status, obj(answer.body, "send response")["code"], answer.headers.get("retry-after")];
}

async function restartInTurn(cluster: StopCluster): Promise<void> {
  const [one, two] = cluster.nodes;
  ok(one !== undefined && two !== undefined, "two servers");
  await waitFor("the first send", 30_000, async () => { equal(await send(cluster, 0, "work", { seq: "turn-1" }), 200, "send"); });
  await delay(1_000);
  await gracefulStop(one);
  equal((await lease(cluster, one))["state"], "stopped", "the lease of the server that stopped");
  one.start();
  await one.waitReady(startLimitMs);
  await delay(1_500);
  equal((await lease(cluster, one))["state"], "active", "the lease after the restart");
  await waitFor("the queue on the second server", 5_000, async () => { equal(await send(cluster, 1, "work", { seq: "turn-2" }), 200, "send"); });
  await delay(1_000);
  const stopping = Date.now();
  const stopped = gracefulStop(two);
  await delay(50);
  await waitFor("the queue on the server that restarted", 5_000, async () => { equal(await send(cluster, 0, "work", { seq: "turn-3" }), 200, "send"); }, 50);
  const taken = Date.now() - stopping;
  await stopped;
  ok(taken < 5_000, `the queue went on after ${taken} ms`);
  two.start();
  await two.waitReady(startLimitMs);
}

async function queueOwner(cluster: StopCluster, database: string): Promise<number> {
  const direct = await Promise.all(cluster.nodes.map(async (node) => (await fetch(`${node.url}${cluster.databases}/${database}/queues/jobs`, { headers: { authorization: `Bearer ${cluster.token}`, "x-terrascale-queue-hop": "2" } })).status));
  ok(direct.filter((status) => status === 200).length === 1, `one owner of ${database}: ${direct.join(" ")}`);
  return direct.indexOf(200);
}

async function stopWhileBehind(cluster: StopCluster): Promise<void> {
  await delay(1_000);
  const from = await waitFor("one owner", 20_000, () => queueOwner(cluster, "work"));
  const to = 1 - from;
  const stopping = cluster.nodes[from];
  ok(stopping !== undefined, "the owner");
  cluster.replication.push = false;
  cluster.replication.pull = false;
  await delay(500);
  for (let i = 0; i < 5; i++) equal(await send(cluster, from, "work", { seq: `behind-${i}` }), 200, "a send that the other server does not have");
  const started = Date.now();
  const stopped = gracefulStop(stopping);
  await delay(300);
  equal(await sendResponse(cluster, to, { seq: "waited" }), [503, "queue_moving", "1"], "a call that waited for the move in vain is told that nothing was stored");
  cluster.replication.pull = true;
  try {
    await waitFor("the queue on the other server", 6_000, async () => { equal(await send(cluster, to, "work", { seq: "after" }), 200, "send"); }, 50);
  } finally {
    cluster.replication.push = true;
    await stopped;
  }
  ok(Date.now() - started < 18_000, "the stop keeps to its time");
  const client = cluster.clients[to];
  ok(client !== undefined, "the new owner");
  const seen = await drainQueue(client, `${cluster.databases}/work`, "jobs", cluster.token);
  for (const seq of ["behind-0", "behind-4", "after"]) ok(seen.has(seq), `the message ${seq} is on the new owner`);
  ok(!seen.has("waited"), "nothing of the refused call was stored");
  stopping.start();
  await stopping.waitReady(startLimitMs);
}

async function stopWithSlowCall(cluster: StopCluster): Promise<void> {
  await delay(1_500);
  const from = await waitFor("one owner", 20_000, () => queueOwner(cluster, "work"));
  const to = 1 - from;
  const stopping = cluster.nodes[from];
  ok(stopping !== undefined, "the owner");
  await waitFor("a send to the other database", 20_000, async () => { equal(await send(cluster, from, "calm", { seq: "calm" }), 200, "send"); });
  equal(await queueOwner(cluster, "calm"), from, "the owner of both databases");
  await delay(1_000);
  const file = new DatabaseSync(findDatabaseFile(stopping.spec.dataDir, "work.db"));
  let locked = true;
  const release = (): void => { if (locked) { locked = false; file.exec("ROLLBACK"); file.close(); } };
  file.exec("PRAGMA busy_timeout = 10000; BEGIN IMMEDIATE");
  try {
    const slow = send(cluster, from, "work", { seq: "slow" });
    await delay(200);
    const started = Date.now();
    const stopped = gracefulStop(stopping);
    await delay(50);
    const calm = waitFor("the other database on the new owner", 20_000, async () => { equal(await send(cluster, to, "calm", { seq: "moved" }), 200, "send"); return Date.now() - started; }, 50);
    await delay(2_500);
    release();
    equal(await slow, 200, "the slow call ends well");
    const own = await waitFor("the database of the slow call on the new owner", 20_000, async () => { equal(await send(cluster, to, "work", { seq: "moved" }), 200, "send"); return Date.now() - started; }, 50);
    const calmAfter = await calm;
    await stopped;
    ok(calmAfter < 2_500, `the other database did not wait for the slow call: ${calmAfter} ms`);
    ok(own < 9_000, `the database of the slow call went on after ${own} ms`);
  } finally {
    release();
  }
  const client = cluster.clients[to];
  ok(client !== undefined, "the new owner");
  const seen = await drainQueue(client, `${cluster.databases}/work`, "jobs", cluster.token);
  for (const seq of ["slow", "moved"]) ok(seen.has(seq), `the message ${seq} is on the new owner`);
  stopping.start();
  await stopping.waitReady(startLimitMs);
}

async function holdWhileMoving(cluster: StopCluster): Promise<void> {
  await delay(1_500);
  const from = await waitFor("one owner", 20_000, () => queueOwner(cluster, "work"));
  const to = 1 - from;
  const stopping = cluster.nodes[from];
  ok(stopping !== undefined, "the owner");
  cluster.replication.push = false;
  cluster.replication.pull = false;
  await delay(500);
  equal(await send(cluster, from, "work", { seq: "last" }), 200, "a send that the other server does not have");
  const stopped = gracefulStop(stopping);
  await delay(500);
  const passedOn = fetch(`${stopping.url}${cluster.databases}/work/queues/jobs/send`, {
    method: "POST",
    headers: { authorization: `Bearer ${cluster.token}`, "content-type": "application/json", "x-terrascale-queue-hop": "1" },
    body: JSON.stringify({ body: { seq: "passed-on" } }),
  });
  await delay(100);
  const answers: (readonly [number, unknown, string | null])[] = [];
  const calls = Array.from({ length: 220 }, async (_, i) => { answers.push(await sendResponse(cluster, to, { seq: `held-${i}` })); });
  try {
    await waitFor("calls over the project limit", 1_500, async () => { equal(answers.length, 20, "refused at once"); }, 20);
    for (const answer of answers) equal(answer, [503, "queue_moving", "2"], "a call over the limit is told that nothing was stored");
    await delay(900);
    equal(answers.length, 20, "the other calls still wait");
    cluster.replication.pull = true;
    await Promise.all(calls);
    equal((await passedOn).status, 200, "the call that another server had passed on");
  } finally {
    cluster.replication.pull = true;
    cluster.replication.push = true;
    await stopped;
  }
  equal(answers.filter(([status]) => status === 200).length, 200, "the waiting calls are saved");
  const client = cluster.clients[to];
  ok(client !== undefined, "the new owner");
  const seen = await drainQueue(client, `${cluster.databases}/work`, "jobs", cluster.token);
  equal([...seen].filter((seq) => seq.startsWith("held-")).length, 200, "every held call is saved once");
  ok(seen.has("last") && seen.has("passed-on"), "the messages from before and from the other server");
  stopping.start();
  await stopping.waitReady(startLimitMs);
}

async function refuseAtOnceWithoutOwner(cluster: StopCluster): Promise<void> {
  await delay(1_500);
  const from = await waitFor("one owner", 20_000, () => queueOwner(cluster, "work"));
  await cluster.nodes[from]?.kill();
  const started = Date.now();
  equal(await send(cluster, 1 - from, "work", { seq: "dead" }), 503, "a send without an owner");
  const took = Date.now() - started;
  ok(took < 1_500, `the answer came after ${took} ms`);
}

async function stopWithStuckCalls(cluster: StopCluster): Promise<void> {
  await delay(1_500);
  const from = await waitFor("one owner", 20_000, () => queueOwner(cluster, "work"));
  const to = 1 - from;
  const stopping = cluster.nodes[from];
  ok(stopping !== undefined, "the owner");
  const file = new DatabaseSync(findDatabaseFile(stopping.spec.dataDir, "work.db"));
  file.exec("PRAGMA busy_timeout = 10000; BEGIN IMMEDIATE");
  const answers: string[] = [];
  const queue = `${cluster.databases}/work/queues/jobs`;
  const calls: [string, string, unknown][] = [["POST", "/send", { body: { seq: "stuck" } }], ["POST", "/receive", { limit: 1 }], ["PATCH", "", { visibilitySeconds: 30 }]];
  let stuck: Promise<void>[] = [];
  const started = Date.now();
  let stopped = Promise.resolve();
  try {
    stuck = calls.map(async ([method, path, json], i) => {
      await delay(i * 100);
      const answer = await cluster.clients[from]!.send(method, `${queue}${path}`, { token: cluster.token, json });
      answers.push(`${method}${path} ${answer.status} after ${Date.now() - started} ms`);
    });
    await delay(400);
    stopped = gracefulStop(stopping);
    await delay(6_800);
  } finally {
    file.exec("ROLLBACK");
    file.close();
  }
  await Promise.all(stuck);
  const own = await waitFor("the queue on the new owner", 30_000, async () => { equal(await send(cluster, to, "work", { seq: "after-stuck" }), 200, "send"); return Date.now() - started; }, 50);
  await stopped;
  ok(own < 11_000, `the queue went on after ${own} ms: ${answers.join(", ")}`);
  const client = cluster.clients[to];
  ok(client !== undefined, "the new owner");
  const seen = await drainQueue(client, `${cluster.databases}/work`, "jobs", cluster.token);
  equal(seen.has("stuck"), answers.some((answer) => answer.startsWith("POST/send 200")), `the stuck message is saved only when its call was answered well: ${answers.join(", ")}`);
  stopping.start();
  await stopping.waitReady(startLimitMs);
}

async function retireAndReturn(cluster: StopCluster): Promise<void> {
  await delay(1_500);
  const from = await waitFor("one owner", 20_000, () => queueOwner(cluster, "work"));
  const to = 1 - from;
  const retiring = cluster.nodes[from];
  const other = cluster.nodes[to];
  ok(retiring !== undefined && other !== undefined, "two servers");
  const retire = async (method: "POST" | "DELETE"): Promise<void> => {
    const answer = await fetch(`${retiring.internalUrl}/internal/replication/retire`, { method, headers: { "x-terrascale-peer-secret": cluster.peerSecret, "x-terrascale-peer-node": other.spec.name } });
    equal(answer.status, 200, `${method} retire`);
  };
  const statuses = new Map<string, number>();
  const accepted: string[] = [];
  let sending = true;
  let count = 0;
  const senders = [from, to, to].map(async (server) => {
    while (sending) {
      const seq = `retire-${count++}`;
      const answer = await cluster.clients[server]!.post(`${cluster.databases}/work/queues/jobs/send`, { body: { seq } }, { token: cluster.token });
      const name = answer.status === 200 ? "200" : `${answer.status} ${String(obj(answer.body, "send response")["code"])}`;
      statuses.set(name, (statuses.get(name) ?? 0) + 1);
      if (answer.status === 200) accepted.push(seq);
      await delay(20);
    }
  });
  try {
    await delay(300);
    await retire("POST");
    await waitFor("the queue on the other server", 5_000, async () => { equal(await queueOwner(cluster, "work"), to, "owner"); }, 50);
    await delay(500);
  } finally {
    sending = false;
    await Promise.all(senders);
  }
  const refused = [...statuses].filter(([name]) => name !== "200").reduce((sum, [, times]) => sum + times, 0);
  ok(refused <= 3 && accepted.length > 20, `sends during the retirement: ${JSON.stringify(Object.fromEntries(statuses))}`);
  const seen = await drainQueue(cluster.clients[to]!, `${cluster.databases}/work`, "jobs", cluster.token);
  ok(accepted.every((seq) => seen.has(seq)), "every accepted message is on the new owner");

  expectJson(await cluster.clients[to]!.post(cluster.databases, { name: "later" }, { token: cluster.token }), 201, "a database made during the retirement");
  await waitFor("a send to it through the server that retires", 10_000, async () => { equal(await send(cluster, from, "later", { seq: "first" }), 200, "send"); });
  equal(await queueOwner(cluster, "later"), to, "the owner of the new queue");

  await retire("DELETE");
  const stopped = gracefulStop(other);
  await delay(50);
  await waitFor("the queue on the server that came back", 5_000, async () => { equal(await send(cluster, from, "work", { seq: "back" }), 200, "send"); }, 50);
  await stopped;
  other.start();
  await other.waitReady(startLimitMs);
}

async function loseAnswer(cluster: StopCluster): Promise<void> {
  await delay(1_500);
  const from = await waitFor("one owner", 20_000, () => queueOwner(cluster, "work"));
  cluster.replication.cutQueueAnswers = true;
  let answer: readonly [number, unknown, string | null];
  try {
    answer = await sendResponse(cluster, 1 - from, { seq: "stored" });
  } finally {
    cluster.replication.cutQueueAnswers = false;
  }
  equal(answer, [503, "queue_owner_unavailable", "2"], "the answer when the connection broke after the owner had the call");
  const seen = await drainQueue(cluster.clients[from]!, `${cluster.databases}/work`, "jobs", cluster.token);
  ok(seen.has("stored"), "the message is stored although the call failed");
}

async function loseAnswerAndOwner(cluster: StopCluster, links: readonly http.Server[]): Promise<void> {
  const from = await waitFor("one owner", 20_000, () => queueOwner(cluster, "work"));
  const link = links[from];
  const address = link?.address();
  ok(link !== undefined && typeof address === "object" && address !== null, "the link to the owner");
  const queue = `${cluster.databases}/work/queues/jobs`;
  const lose = async (method: string, target: string, json?: unknown): Promise<readonly [number, unknown]> => {
    for (let i = 0; i < 3; i++) equal(await send(cluster, 1 - from, "work", { seq: `before-${i}` }), 200, "a send that leaves the connection open");
    cluster.replication.cutQueueAnswers = true;
    cluster.replication.closeAfterCut = true;
    try {
      const answer = await cluster.clients[1 - from]!.send(method, target, { token: cluster.token, json });
      return [answer.status, obj(answer.body, "send response")["code"]];
    } finally {
      cluster.replication.cutQueueAnswers = false;
      cluster.replication.closeAfterCut = false;
      await new Promise<void>((resolve) => link.listen(address.port, "127.0.0.1", resolve));
    }
  };
  equal(await lose("DELETE", `${queue}?force=true`), [503, "queue_owner_unavailable"], "a delete that was carried out");
  equal((await cluster.clients[from]!.get(queue, { token: cluster.token })).status, 404, "the queue after the delete");
  equal(await lose("POST", `${queue}/send`, { body: { seq: "carried-out" } }), [503, "queue_owner_unavailable"], "a send that was carried out");
  const seen = await drainQueue(cluster.clients[from]!, `${cluster.databases}/work`, "jobs", cluster.token);
  ok(seen.has("carried-out"), "the message is stored although the call failed");
}
