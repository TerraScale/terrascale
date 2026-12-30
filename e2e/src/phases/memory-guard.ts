import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient, type HttpResponse } from "../http.ts";
import { linkedCollections } from "../linked-schema.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { SseStream } from "../sse.ts";
import { upgradeToPro } from "./files-billing.ts";

const databases = 4;
const collectionsEach = 90;
const alwaysAboveRefuseMark = "40";
const plenty = "8192";
const fillers = 3;
const spares = 12;
const betweenCloseAndRefuse = 0.65;
const settleMs = 5_000;
const crowd = 36;
const smallDatabases = 120;
const liveLimit = "2048";

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

const limitBetweenMarks = (usedMegabytes: number): string => String(Math.round(usedMegabytes / betweenCloseAndRefuse));

const privateMegabytes = async (internal: HttpClient, peerSecret: string): Promise<number> => {
  const report = expectJson(await internal.get("/internal/metrics", { headers: { "x-terrascale-peer-secret": peerSecret } }), 200, "metrics");
  return num(obj(report["process"], "process")["anonymousBytes"], "anonymousBytes") / 1_048_576;
};

export async function memoryGuardPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-memory-guard-"));
  const nodes: ClusterNode[] = [];
  try {
    await run(root, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function run(root: string, nodes: ClusterNode[], step: Step): Promise<void> {
  const [p1, i1, p2, i2] = (await reservePorts(4)).ports;
  ok(p1 !== undefined && i1 !== undefined && p2 !== undefined && i2 !== undefined, "four reserved ports");
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify([i1, i2].map((port, i) => ({ nodeId: `gru-${i + 1}`, region: "gru", host: "127.0.0.1", internalHttpPort: port }))));
  const peerSecret = randomBytes(24).toString("hex");
  const shared = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: peerSecret,
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_OIDC_ISSUER: "http://memory-guard.test",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_REPLICATION_INTERVAL_MS: "250",
  };
  const start = async (name: string, port: number, internalPort: number, memoryLimit?: string): Promise<ClusterNode> => {
    const dataDir = path.join(root, `${name}-data`);
    fs.mkdirSync(dataDir, { recursive: true });
    const env = { ...shared, TS_INTERNAL_PORT: String(internalPort), ...(memoryLimit === undefined ? {} : { TS_MEMORY_LIMIT_MB: memoryLimit }) };
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region: "gru", port, internalPort, dataDir, env });
    nodes.push(node);
    node.start();
    await node.waitReady(startLimitMs);
    return node;
  };
  const [h1, h2] = [new HttpClient(`http://127.0.0.1:${p1}`), new HttpClient(`http://127.0.0.1:${p2}`)];
  const internal = new HttpClient(`http://127.0.0.1:${i2}`);
  const engine = async (): Promise<{ readonly open: number; readonly memory: JsonObject }> => {
    const report = expectJson(await internal.get("/internal/metrics", { headers: { "x-terrascale-peer-secret": peerSecret } }), 200, "internal metrics");
    const found = obj(report["engine"], "engine");
    return { open: num(found["openDatabases"], "openDatabases"), memory: obj(found["memory"], "engine.memory") };
  };
  const email = `memory-${randomBytes(4).toString("hex")}@example.com`;
  const password = "correct-horse-battery-staple";
  let token = "";
  let project = "";
  const url = (index: number): string => `${project}/databases/store${index}`;
  const documents = (index: number): string => `${url(index)}/collections/part_000/documents`;
  const reaches = async (label: string, holds: () => Promise<boolean>, limitMs = 30_000, everyMs = 100): Promise<void> => {
    const deadline = Date.now() + limitMs;
    while (!(await holds())) {
      ok(Date.now() < deadline, `${label} within ${limitMs} ms`);
      await delay(everyMs);
    }
  };
  let second: ClusterNode | undefined;
  type Delivery = { readonly id: string; readonly lease: string; readonly name: string };

  await step("two servers share databases with many collections", async () => {
    [, second] = await Promise.all([start("gru-1", p1, i1), start("gru-2", p2, i2)]);
    token = str(expectJson(await h1.post("/auth/register", { email, password, name: "Memory" }), 201, "register")["token"], "token");
    project = `/projects/${str(expectJson(await h1.post("/projects", { name: "memory" }, { token }), 201, "project")["id"], "project id")}`;
    for (let i = 0; i < databases; i++) {
      expectJson(await h1.post(`${project}/databases`, { name: `store${i}` }, { token }), 201, `store${i}`);
      expectJson(await h1.send("POST", `${url(i)}/collections/bulk/create`, { token, json: { collections: linkedCollections(collectionsEach) }, timeoutMs: 60_000 }), 201, `collections of store${i}`);
      expectJson(await h1.post(documents(i), { id: "first", title: `lantern ${i}` }, { token }), 201, `first document of store${i}`);
      await reaches(`store${i} on gru-2`, async () => (await h2.get(`${documents(i)}/first`, { token })).status === 200);
    }
  });

  await step("a server above its memory mark closes unused databases, still tells a watcher about changes, and loses no confirmed write", async () => {
    await second?.stop();
    second = await start("gru-2", p2, i2);
    for (let i = 0; i < databases; i++) {
      expectStatus(await h2.get(`${documents(i)}/first`, { token }), 200, `first document of store${i}`);
    }
    await delay(settleMs);
    const limit = limitBetweenMarks(await privateMegabytes(internal, peerSecret));
    await second.stop();
    second = await start("gru-2", p2, i2, limit);
    let opened: SseStream | undefined;
    await reaches("the watcher is let in", async () => {
      opened = await SseStream.open(`http://127.0.0.1:${p2}`, `${url(0)}/events`, { token }).catch((e: unknown) => {
        if (String(e).includes("server_memory_low")) return undefined;
        throw e;
      });
      return opened !== undefined;
    });
    ok(opened !== undefined, "a stream for the watcher");
    const watch = opened;
    try {
      const written: [number, string][] = [];
      const until = Date.now() + 9_000;
      for (let n = 0; Date.now() < until; n++) {
        const index = n % databases;
        const sent = await h2.send("POST", documents(index), { token, json: { id: `w${n}`, title: "kept" }, timeoutMs: 30_000 });
        if (sent.status === 201) {
          written.push([index, `w${n}`]);
        } else {
          equal(expectJson(sent, 503, "write while memory is short")["code"], "server_memory_low", "the only refusal");
        }
        if (n % 20 === 19) await delay(3_500);
      }
      await reaches("unused databases are closed", async () => num((await engine()).memory["closed"], "closed") > 0);
      ok(written.length >= 20, `writes were confirmed: ${written.length}`);
      const inserted = await h1.post(documents(0), { id: "seen", title: "seen by the watcher" }, { token });
      expectStatus(inserted, 201, "write for the watcher on the other server");
      await watch.next("event of the watched database", (event) => event.data.includes("seen"), 15_000);
      for (const [index, id] of written) {
        await reaches(`${id} of store${index} on gru-1`, async () => (await h1.get(`${documents(index)}/${id}`, { token })).status === 200);
      }
    } finally {
      watch.close();
    }
  });

  await step("a server that is short of memory refuses only closed databases of customers and still takes every change of its peer", async () => {
    await second?.stop();
    second = await start("gru-2", p2, i2, alwaysAboveRefuseMark);
    await reaches("the server is short of memory", async () => (await engine()).memory["refusing"] === true);
    await reaches("a closed database is refused", async () => (await h2.get(`${documents(1)}/first`, { token })).status === 503, 90_000, 12_000);
    const refused = await h2.get(`${documents(1)}/first`, { token });
    equal(expectJson(refused, 503, "closed database")["code"], "server_memory_low", "refusal code");
    ok(Number(refused.headers.get("retry-after")) > 0, "the refusal says when to retry");
    expectStatus(await h2.get("/ready"), 200, "ready while short of memory");
    expectJson(await h2.post("/auth/login", { email, password }), 200, "sign in while short of memory");
    expectJson(await h2.get("/projects", { token }), 200, "projects while short of memory");
    for (let i = 0; i < databases; i++) {
      expectJson(await h1.post(documents(i), { id: "late", title: "written while the peer is short of memory" }, { token }), 201, `late document of store${i}`);
    }
    await delay(6_000);
    await second.stop();
    second = await start("gru-2", p2, i2);
    for (let i = 0; i < databases; i++) {
      await reaches(`late document of store${i} on gru-2`, async () => (await h2.get(`${documents(i)}/late`, { token })).status === 200);
      equal(arr(expectJson(await h2.get(`${url(i)}/collections`, { token }), 200, "collections")["items"], "items").length, collectionsEach, `collections of store${i}`);
    }
  });

  await step("queues of closed databases deliver a delayed message once and in time, and a finished job is acknowledged even while memory is short", async () => {
    await Promise.all(nodes.map((node) => node.stop()));
    const [port] = (await reservePorts(1)).ports;
    ok(port !== undefined, "a port for one server alone");
    const dataDir = path.join(root, "alone-data");
    fs.mkdirSync(dataDir, { recursive: true });
    const metricsPort = (await reservePorts(1)).ports[0];
    ok(metricsPort !== undefined, "an internal port for one server alone");
    const { TS_PEERS_FILE: _peers, ...withoutPeers } = shared;
    const alone = async (memoryLimit: string): Promise<ClusterNode> => {
      const env = { ...withoutPeers, DOTNET_gcServer: "0", TS_INTERNAL_PORT: String(metricsPort), TS_MEMORY_LIMIT_MB: memoryLimit, TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret, TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId };
      const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name: "gru-1", region: "gru", port, internalPort: metricsPort, dataDir, env });
      nodes.push(node);
      node.start();
      await node.waitReady(startLimitMs);
      return node;
    };
    const http = new HttpClient(`http://127.0.0.1:${port}`);
    const peek = new HttpClient(`http://127.0.0.1:${metricsPort}`);
    const report = async (): Promise<{ readonly open: number; readonly memory: JsonObject }> => {
      const found = obj(expectJson(await peek.get("/internal/metrics", { headers: { "x-terrascale-peer-secret": peerSecret } }), 200, "metrics")["engine"], "engine");
      return { open: num(found["openDatabases"], "openDatabases"), memory: obj(found["memory"], "engine.memory") };
    };
    let server = await alone(plenty);
    const registered = expectJson(await http.post("/auth/register", { email: `queues-${randomBytes(4).toString("hex")}@example.com`, password, name: "Queues" }), 201, "register");
    const key = str(registered["token"], "token");
    const project = str(expectJson(await http.post("/projects", { name: "queues" }, { token: key }), 201, "project")["id"], "project id");
    await upgradeToPro(http, str(obj(registered["user"], "user")["id"], "user id"));
    const base = `/projects/${project}/databases`;
    const call = (index: number, action: string, json: object) => http.send("POST", `${base}/jobs${index}/queues/work/${action}`, { token: key, json, timeoutMs: 40_000 });
    const patient = async (index: number, action: string, json: object): Promise<{ readonly answer: HttpResponse; readonly sentAt: number }> => {
      for (const until = Date.now() + 30_000; ; ) {
        const sentAt = Date.now();
        const answer = await call(index, action, json);
        const refused = answer.status === 503 && obj(answer.body, "refusal")["code"] === "server_memory_low";
        if (!refused || Date.now() > until) return { answer, sentAt };
        await delay(1_000 * Math.max(1, Number(answer.headers.get("retry-after") ?? "1")));
      }
    };
    const receive = async (index: number, waitMs: number, visibilitySeconds: number): Promise<Delivery[]> =>
      arr(expectJson((await patient(index, "receive", { limit: 10, waitMs, visibilitySeconds })).answer, 200, `receive from jobs${index}`)["messages"], "messages").map((item) => {
        const message = obj(item, "message");
        return { id: str(message["id"], "message id"), lease: str(message["lease"], "lease"), name: str(obj(message["body"], "body")["name"], "name") };
      });
    for (let i = 0; i < 2 + fillers + spares; i++) {
      expectJson(await http.post(base, { name: `jobs${i}` }, { token: key }), 201, `jobs${i}`);
      expectJson(await http.send("POST", `${base}/jobs${i}/collections/bulk/create`, { token: key, json: { collections: linkedCollections(collectionsEach) }, timeoutMs: 60_000 }), 201, `collections of jobs${i}`);
    }
    await server.stop();
    server = await alone(plenty);
    for (let i = 0; i < 2 + fillers; i++) {
      expectJson(await call(i, "send", { body: { name: "warm up" } }), 200, `send to jobs${i}`);
      const [message] = await receive(i, 0, 600);
      ok(message !== undefined, `a message of jobs${i}`);
      expectJson(await call(i, "ack", { id: message.id, lease: message.lease }), 200, `acknowledge in jobs${i}`);
      expectStatus(await http.post(`${base}/jobs${i}/collections/part_000/query`, { limit: 1 }, { token: key }), 200, `query of jobs${i}`);
    }
    await delay(settleMs);
    const limit = limitBetweenMarks(await privateMegabytes(peek, peerSecret));
    await server.stop();
    server = await alone(limit);

    expectJson((await patient(1, "send", { body: { name: "long job" } })).answer, 200, "send a long job");
    const [job] = await receive(1, 0, 600);
    ok(job !== undefined, "the long job is leased");
    const closedBefore = num((await report()).memory["closed"], "closed");
    const delayMs = 20_000;
    const { answer: later, sentAt } = await patient(0, "send", { body: { name: "later" }, delayMs });
    expectJson(later, 200, "send a delayed message");
    const waiting = Promise.all([receive(0, 30_000, 600), receive(0, 30_000, 600)].map(async (pending) => ({ messages: await pending, at: Date.now() - sentAt })));
    await delay(4_000);
    let used = 2 + fillers;
    await reaches("the databases with a waiting worker and a running lease are closed", async () => {
      for (let i = 2; i < used; i++) {
        await http.post(`${base}/jobs${i}/collections/part_000/query`, { limit: 1 }, { token: key });
      }
      const [now, megabytes] = await Promise.all([report(), privateMegabytes(peek, peerSecret)]);
      if (megabytes * 1_048_576 < num(now.memory["closeAtBytes"], "closeAtBytes") && used < 2 + fillers + spares) used += 1;
      return num(now.memory["closed"], "closed") >= closedBefore + 2;
    }, 14_000);
    const answers = await waiting;
    equal(answers.flatMap(({ messages }) => messages.map(({ name }) => name)), ["later"], "two waiting workers get the delayed message once");
    const arrived = answers.find(({ messages }) => messages.length > 0)?.at ?? 0;
    ok(arrived >= delayMs - 50 && arrived < delayMs + 5_000, `the delayed message came after ${arrived} ms`);

    await Promise.all(Array.from({ length: spares }, async (_, i) => expectStatus(await http.send("DELETE", `${base}/jobs${2 + fillers + i}`, { token: key, timeoutMs: 60_000 }), 200, `delete jobs${2 + fillers + i}`)));
    await server.stop();
    server = await alone(alwaysAboveRefuseMark);
    await reaches("the server alone is short of memory", async () => (await report()).memory["refusing"] === true);
    await reaches("sending to a closed database is refused", async () => {
      const sent = await call(1, "send", { body: { name: "refused" } });
      return sent.status === 503 && obj(sent.body, "refusal")["code"] === "server_memory_low";
    }, 60_000, 12_000);
    const settledAt = Date.now();
    expectJson(await call(1, "extend", { id: job.id, lease: job.lease, visibilitySeconds: 600 }), 200, "extend while memory is short");
    expectJson(await call(1, "ack", { id: job.id, lease: job.lease }), 200, "acknowledge while memory is short");
    ok(Date.now() - settledAt < 10_000, `the job was settled after ${Date.now() - settledAt} ms`);
    await server.stop();
    server = await alone(plenty);
    const left = await receive(1, 0, 30);
    ok(!left.some(({ name }) => name === "long job"), "the acknowledged job is not delivered again");
  });

  let small: { readonly restart: () => Promise<void>; readonly http: HttpClient; readonly base: string; readonly key: string } | undefined;
  await step("databases opened faster than they can be closed never push a server to its limit, and a request without a login is not told about its memory", async () => {
    await Promise.all(nodes.map((node) => node.stop()));
    const [port, metricsPort] = (await reservePorts(2)).ports;
    ok(port !== undefined && metricsPort !== undefined, "two ports for one server alone");
    const dataDir = path.join(root, "crowd-data");
    fs.mkdirSync(dataDir, { recursive: true });
    const { TS_PEERS_FILE: _peers, ...withoutPeers } = shared;
    const mailDir = path.join(root, "crowd-mail");
    fs.mkdirSync(mailDir, { recursive: true });
    const alone = async (memoryLimit: string, more: Record<string, string> = {}): Promise<ClusterNode> => {
      const env = {
        ...more,
        ...withoutPeers,
        TS_INTERNAL_PORT: String(metricsPort),
        TS_MEMORY_LIMIT_MB: memoryLimit,
        TS_SMTP_CAPTURE_DIR: mailDir,
        DOTNET_gcServer: "0",
        TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
        TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
      };
      const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name: "gru-1", region: "gru", port, internalPort: metricsPort, dataDir, env });
      nodes.push(node);
      node.start();
      await node.waitReady(startLimitMs);
      return node;
    };
    const http = new HttpClient(`http://127.0.0.1:${port}`);
    const peek = new HttpClient(`http://127.0.0.1:${metricsPort}`);
    const usedMegabytes = async (): Promise<number> => {
      const report = expectJson(await peek.send("GET", "/internal/metrics", { headers: { "x-terrascale-peer-secret": peerSecret }, timeoutMs: 60_000 }), 200, "metrics");
      return num(obj(report["process"], "process")["anonymousBytes"], "anonymousBytes") / 1_048_576;
    };
    let server = await alone(plenty);
    const registered = expectJson(await http.post("/auth/register", { email: `crowd-${randomBytes(4).toString("hex")}@example.com`, password, name: "Crowd" }), 201, "register");
    const key = str(registered["token"], "token");
    expectJson(await http.post("/projects", { name: "first" }, { token: key }), 201, "first project");
    await upgradeToPro(http, str(obj(registered["user"], "user")["id"], "user id"));
    const base = `/projects/${str(expectJson(await http.post("/projects", { name: "crowd" }, { token: key }), 201, "project")["id"], "project id")}/databases`;
    const put = (url: string, json: object) => http.send("POST", url, { token: key, json, timeoutMs: 90_000 });
    const names = Array.from({ length: crowd }, (_, i) => `crowd${i}`);
    await Promise.all([0, 1, 2].map(async (lane) => {
      for (const name of names.filter((_, i) => i % 3 === lane)) {
        expectJson(await put(base, { name }), 201, name);
        expectJson(await put(`${base}/${name}/collections/bulk/create`, { collections: linkedCollections(collectionsEach) }), 201, `collections of ${name}`);
        expectJson(await put(`${base}/${name}/collections/part_000/documents`, { id: "first", title: "first" }), 201, `document of ${name}`);
      }
    }));
    await server.stop();
    server = await alone(plenty);
    const calm = await usedMegabytes();
    await server.stop();
    const limit = Math.round((calm + 25) / 0.55);
    server = await alone(String(limit));
    let most = 0;
    let flooding = true;
    const watching = (async () => {
      while (flooding) {
        most = Math.max(most, await usedMegabytes());
        await delay(40);
      }
    })();
    const answers = new Map<number, number>();
    const until = Date.now() + 12_000;
    await Promise.all(Array.from({ length: crowd * 2 }, async (_, client) => {
      for (let n = client; Date.now() < until; n += 1) {
        const { status } = await http.send("GET", `${base}/crowd${n % crowd}/collections/part_000/documents/first`, { token: key, timeoutMs: 60_000 });
        answers.set(status, (answers.get(status) ?? 0) + 1);
        if (status === 503) {
          const anonymous = await http.send("GET", `${base}/crowd${n % crowd}/collections/part_000/documents/first`, { timeoutMs: 60_000 });
          equal(anonymous.status, 401, "a request without a login while its database is refused");
          await delay(250);
        }
      }
    }));
    flooding = false;
    await watching;
    equal([...answers.keys()].filter((status) => status !== 200 && status !== 503), [], "only answers and refusals");
    ok((answers.get(200) ?? 0) > 0, "some requests are answered");
    ok(most < limit * 0.85, `private memory reached ${most.toFixed(0)} of ${limit} MB`);
    const restart = async (): Promise<void> => {
      await server.stop();
      server = await alone(liveLimit, { DOTNET_PROCESSOR_COUNT: "1" });
    };
    small = { restart, http, base, key };
  });

  await step("customers who ask for many small databases at the same moment right after a start are all answered", async () => {
    ok(small !== undefined, "a server with the plan for many databases");
    const { restart, http, base, key } = small;
    await restart();
    const names = Array.from({ length: smallDatabases }, (_, i) => `small${i}`);
    await Promise.all([0, 1, 2, 3].map(async (lane) => {
      for (const name of names.filter((_, i) => i % 4 === lane)) {
        expectJson(await http.post(base, { name }, { token: key }), 201, name);
        expectJson(await http.post(`${base}/${name}/collections`, { name: "notes", mode: "Schemaless" }, { token: key }), 201, `collection of ${name}`);
        expectJson(await http.post(`${base}/${name}/collections/notes/documents`, { id: "first" }, { token: key }), 201, `document of ${name}`);
      }
    }));
    await restart();
    const statuses = await Promise.all(names.map(async (name) =>
      (await http.send("GET", `${base}/${name}/collections/notes/documents/first`, { token: key, timeoutMs: 60_000 })).status));
    equal(statuses.filter((status) => status !== 200), [], "every customer is answered");
  });
}
