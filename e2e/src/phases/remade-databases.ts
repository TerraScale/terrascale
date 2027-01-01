import { spawnSync, type ChildProcess } from "node:child_process";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import http from "node:http";
import type { AddressInfo } from "node:net";
import os from "node:os";
import path from "node:path";
import { gunzipSync } from "node:zlib";
import { DatabaseSync } from "node:sqlite";
import { arr, equal, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient, type HttpResponse } from "../http.ts";
import { SseStream } from "../sse.ts";
import type { Step } from "../runner.ts";
import { resolvePreviousServerBinary, resolveRuntimeOf } from "../previous-server.ts";
import { reservePorts, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { upgradeToPro } from "./files-billing.ts";
import { startNatsCluster } from "./queue-replication.ts";
import type { Link } from "./retired-backups.ts";

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

async function until(label: string, limitMs: number, done: () => boolean | Promise<boolean>): Promise<void> {
  const deadline = Date.now() + limitMs;
  while (!(await done())) {
    if (Date.now() > deadline) throw new Error(`${label}: not within ${limitMs} ms`);
    await delay(100);
  }
}

const about = (request: http.IncomingMessage, body: Buffer): string => {
  const encoding = request.headers["content-encoding"] ?? "";
  return `${decodeURIComponent(request.url ?? "")} ${encoding === "gzip" ? gunzipSync(body).toString("utf8") : body.toString("utf8")}`;
};

async function openGate(target: number, closedFor: (text: string) => boolean): Promise<Link> {
  const server = http.createServer((request, response) => {
    const chunks: Buffer[] = [];
    request.on("data", (chunk: Buffer) => chunks.push(chunk));
    request.on("end", () => {
      const body = Buffer.concat(chunks);
      const replication = (request.url ?? "").startsWith("/internal/replication/");
      if (replication && request.headers["content-encoding"] === "zstd") {
        response.writeHead(415).end();
        return;
      }
      if (replication && closedFor(about(request, body))) {
        response.writeHead(503).end();
        return;
      }
      const forwarded = http.request({ host: "127.0.0.1", port: target, method: request.method, path: request.url, headers: request.headers }, (answer) => {
        response.writeHead(answer.statusCode ?? 502, answer.headers);
        answer.pipe(response);
      });
      forwarded.on("error", () => response.destroy());
      forwarded.end(body);
    });
  });
  await new Promise<void>((resolve) => { server.listen(0, "127.0.0.1", resolve); });
  return { port: (server.address() as AddressInfo).port, close: () => { server.closeAllConnections(); server.close(); } };
}

type Cluster = {
  readonly nodes: readonly ClusterNode[];
  readonly clients: readonly HttpClient[];
  readonly token: string;
  readonly base: string;
  hold(on: boolean): void;
  swap(server: number, binary: string): Promise<void>;
};

const allNames = ["gru-1", "gru-2", "gru-3"];
const old = ["old1", "old2", "old3"];

async function withCluster(extra: Readonly<Record<string, string>>, withBrokers: boolean, work: (cluster: Cluster) => Promise<void>, secondDir?: string, names: readonly string[] = allNames, binary = resolveServerBinary()): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-remade-"));
  const nodes: ClusterNode[] = [];
  const links: Link[] = [];
  let brokers: ChildProcess[] = [];
  let held = false;
  const brokerPorts = withBrokers ? names.length * 3 : 0;
  const reservation = await reservePorts(names.length * 2 + brokerPorts);
  const ports = reservation.ports.slice(brokerPorts);
  try {
    if (withBrokers) brokers = await startNatsCluster(root, reservation.ports.slice(0, brokerPorts));
    const port = (index: number): number => {
      const found = ports[index];
      ok(found !== undefined, `reserved port ${index}`);
      return found;
    };
    const closed = (text: string): boolean => held && /[=/"]_system["&/ ]/.test(text);
    for (let i = 0; i < names.length; i++) links.push(await openGate(port(i * 2 + 1), closed));
    const shared = {
      TS_MASTER_KEY: randomBytes(24).toString("hex"),
      TS_PEER_SECRET: randomBytes(24).toString("hex"),
      TS_INTERNAL_BIND: "127.0.0.1",
      TS_REPLICATION_INTERVAL_MS: "250",
      TS_OIDC_ISSUER: "http://remade.test",
      TS_TENANCY_AUTHORITY_NODE: "gru-1",
      ...(withBrokers ? { TS_NATS_REPLICAS: "3", TS_NATS_URL: JSON.stringify({ gru: `nats://127.0.0.1:${reservation.ports[0]!}` }) } : {}),
      TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
      TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
      TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
      ...extra,
    };
    names.forEach((name, i) => {
      const dataDir = secondDir !== undefined && i === 1 ? secondDir : path.join(root, name);
      fs.mkdirSync(dataDir, { recursive: true });
      const peersFile = path.join(root, `${name}-peers.json`);
      fs.writeFileSync(peersFile, JSON.stringify(names.map((nodeId, k) => ({ nodeId, region: "gru", host: "127.0.0.1", internalHttpPort: k === i ? port(k * 2 + 1) : links[k]!.port }))));
      nodes.push(new ClusterNode(binary, resolveRuntimeOf(binary), { name, region: "gru", port: port(i * 2), internalPort: port(i * 2 + 1), dataDir, env: { ...shared, TS_PEERS_FILE: peersFile, TS_INTERNAL_PORT: String(port(i * 2 + 1)) } }));
    });
    const clients = nodes.map((node) => new HttpClient(node.url));
    nodes.forEach((node) => node.start());
    await Promise.all(nodes.map((node) => node.waitReady(startLimitMs)));
    const registered = expectJson(await clients[0]!.post("/auth/register", { email: `remade-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Remade" }), 201, "register");
    const token = str(registered["token"], "token");
    await upgradeToPro(clients[0]!, str(obj(registered["user"], "user")["id"], "user id"));
    const project = str(expectJson(await clients[0]!.post("/projects", { name: "remade" }, { token }), 201, "project")["id"], "project id");
    await work({ nodes, clients, token, base: `/projects/${project}/databases`, hold: (on) => { held = on; }, swap: async (server, next) => {
      await nodes[server]!.stop();
      nodes[server] = new ClusterNode(next, resolveRuntimeOf(next), nodes[server]!.spec);
      nodes[server]!.start();
      await nodes[server]!.waitReady(startLimitMs);
    } });
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    for (const link of links) link.close();
    for (const broker of brokers) broker.kill("SIGKILL");
    await reservation.release();
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function accepted(call: () => Promise<HttpResponse>, status: number, label: string): Promise<void> {
  let answer = await call();
  const since = Date.now();
  for (const deadline = since + 30_000; answer.status === 503 && Date.now() < deadline; answer = await call()) await delay(200);
  if (Date.now() - since > 3_000) console.log(`      ${label}: 503 for ${Date.now() - since} ms`);
  expectStatus(answer, status, label);
}

async function load(cluster: Cluster, server: number, name: string, collection: string, ids: readonly string[]): Promise<void> {
  for (let at = 0; at < ids.length; at += 500) {
    const documents = ids.slice(at, at + 500).map((id) => ({ id, tag: `${collection}-${id}` }));
    await accepted(() => cluster.clients[server]!.post(`${cluster.base}/${name}/collections/${collection}/bulk/insert`, { documents }, { token: cluster.token }), 201, `documents in ${name}.${collection} at gru-${server + 1}`);
  }
}

async function fill(cluster: Cluster, server: number, name: string, collections: readonly string[], ids: readonly string[]): Promise<void> {
  const http = cluster.clients[server]!;
  const { token, base } = cluster;
  await accepted(() => http.post(base, { name }, { token }), 201, `create ${name}`);
  for (const collection of collections) {
    await accepted(() => http.post(`${base}/${name}/collections`, { name: collection, mode: "Schemaless" }, { token }), 201, `${name}.${collection}`);
    await load(cluster, server, name, collection, ids);
  }
}

async function put(cluster: Cluster, server: number, name: string, id: string, collection = "items"): Promise<number> {
  return (await cluster.clients[server]!.post(`${cluster.base}/${name}/collections/${collection}/documents`, { id, tag: `${collection}-${id}` }, { token: cluster.token })).status;
}

async function view(cluster: Cluster, server: number, name: string): Promise<string> {
  const http = cluster.clients[server]!;
  const { token, base } = cluster;
  const listed = await http.get(`${base}/${name}/collections`, { token });
  if (listed.status !== 200) return String(listed.status);
  const items = Array.isArray(listed.body) ? listed.body : arr(obj(listed.body, "collections")["items"] ?? obj(listed.body, "collections")["collections"], "collections");
  const shown: string[] = [];
  for (const collection of items.map((item) => obj(item, "collection")).sort((x, y) => String(x["name"]).localeCompare(String(y["name"])))) {
    const called = str(collection["name"], "name");
    const ids: string[] = [];
    const exported = await http.get(`${base}/${name}/collections/${called}/export?format=ndjson`, { token });
    if (exported.status !== 200) return `${called}: export ${exported.status}`;
    for (const line of exported.text.split("\n").filter((each) => each.trim().length > 0)) ids.push(String((JSON.parse(line) as JsonObject)["id"]));
    const count = await http.get(`${base}/${name}/collections/${called}/count`, { token });
    const indexes = arr(collection["indexes"] ?? [], "indexes").map((index) => String(obj(index, "index")["name"])).sort();
    shown.push(`${called} count=${String(obj(count.body, "count")["count"])} indexes=${indexes.join("+")} ids=${ids.sort().join(",")}`);
  }
  return shown.join(" | ");
}

async function queued(cluster: Cluster, server: number, name: string, call: string, body: unknown): Promise<JsonObject> {
  const send = (): Promise<HttpResponse> => cluster.clients[server]!.post(`${cluster.base}/${name}/queues/jobs/${call}`, body, { token: cluster.token });
  let answer = await send();
  for (const deadline = Date.now() + 30_000; answer.status === 503 && Date.now() < deadline; answer = await send()) await delay(200);
  return expectJson(answer, 200, `${call} in ${name} on gru-${server + 1}`);
}

async function allShow(cluster: Cluster, name: string, expected: string, limitMs = 40_000): Promise<void> {
  let last: string[] = [];
  const deadline = Date.now() + limitMs;
  do {
    last = await Promise.all(cluster.nodes.map((_, server) => view(cluster, server, name)));
    if (last.every((each) => each === expected)) return;
    await delay(250);
  } while (Date.now() < deadline);
  for (const [index, node] of cluster.nodes.entries()) {
    if (last[index] === expected) continue;
    const system = path.join(node.spec.dataDir, "dbs", "_system.db");
    const key = cluster.base.split("/")[2];
    const database = `p_${key}_${name}`;
    const db = new DatabaseSync(system, { readOnly: true });
    try {
      const pending = db.prepare("SELECT attempts,reason FROM _ts_pending_db_deletes WHERE database_key=?").get(database);
      const refused = db.prepare("SELECT attempts,reason FROM _ts_dead_letters WHERE letter_id=?").get("db_newer_ops:" + database);
      console.log(`      ${node.spec.name} ${name} pending=${JSON.stringify(pending)} refused=${JSON.stringify(refused)}`);
    } finally {
      db.close();
    }
  }
  equal(last, last.map(() => expected), `${name} on all servers`);
}

const only = (ids: readonly string[], collection = "items", indexes = ""): string => `${collection} count=${ids.length} indexes=${indexes} ids=${[...ids].sort().join(",")}`;
const fileOf = (node: ClusterNode, name: string): string | undefined =>
  fs.readdirSync(path.join(node.spec.dataDir, "dbs"), { recursive: true }).map(String).filter((file) => file.endsWith(`_${name}.db`)).map((file) => path.join(node.spec.dataDir, "dbs", file))[0];
const leftBeside = (node: ClusterNode): string[] =>
  fs.readdirSync(path.join(node.spec.dataDir, "dbs"), { recursive: true }).map(String).filter((file) => file.includes(".restore-"));
const lines = (node: ClusterNode, text: string): string[] => node.logs.dump().split("\n").filter((line) => line.includes(text));
const read = (file: string, sql: string): unknown => {
  const db = new DatabaseSync(file, { readOnly: true });
  try {
    return db.prepare(sql).get()?.["n"];
  } finally {
    db.close();
  }
};

export async function remadeDatabasesPhase(_ctx: Context, step: Step): Promise<void> {
  await withCluster({}, false, (cluster) => exchanges(cluster, step));
  const small = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-small-disk-"));
  const asRoot = process.getuid?.() === 0 ? [] : ["sudo", "-n"];
  const command = (...words: readonly string[]): boolean => {
    const [first, ...rest] = [...asRoot, ...words];
    return spawnSync(first ?? "", rest).status === 0;
  };
  const mounted = command("mount", "-t", "tmpfs", "-o", "size=900m,mode=777", "tmpfs", small);
  try {
    await withCluster({}, false, (cluster) => giveUps(cluster, step, mounted ? small : undefined), path.join(small, "gru-2"));
  } finally {
    if (mounted) command("umount", "-l", small);
    fs.rmSync(small, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

export async function givenUpByTheLiveServer(step: Step): Promise<void> {
  const previous = resolvePreviousServerBinary();
  if (previous === undefined) return;
  await withCluster({}, false, (cluster) => step("a deletion that the live server gave up is not tried again by this build: both servers stay equal, and deleting once more removes the database", async () => {
    const { nodes, clients, token, base } = cluster;
    const [a, b] = [clients[0]!, clients[1]!];
    const many = Array.from({ length: 700 }, (_, i) => `many${i}`);
    await fill(cluster, 0, "large", ["items"], many);
    await allShow(cluster, "large", only(many));
    cluster.hold(true);
    await accepted(() => a.delete(`${base}/large`, { token }), 200, "delete large");
    equal(await put(cluster, 1, "large", "late1"), 201, "a write at gru-2 that does not know the deletion");
    await accepted(() => a.post(base, { name: "large" }, { token }), 201, "create large again");
    await delay(6_000);
    cluster.hold(false);
    await delay(8_000);
    const system = path.join(nodes[1]!.spec.dataDir, "dbs", "_system.db");
    const givenUp = Number(read(system, "SELECT COUNT(*) AS n FROM _ts_dead_letters WHERE reason_code = 'db_newer_ops'"));
    const before = await Promise.all([0, 1].map((server) => view(cluster, server, "large")));
    console.log(`      on the live server: given up ${givenUp}, documents ${before.map((each) => /count=(\d+)/.exec(each)?.[1] ?? each).join(" and ")}`);
    await cluster.swap(0, resolveServerBinary());
    await cluster.swap(1, resolveServerBinary());
    await delay(5_000);
    if (!(await view(cluster, 0, "large")).startsWith("items ")) await accepted(() => a.post(`${base}/large/collections`, { name: "items", mode: "Schemaless" }, { token }), 201, "large.items");
    await accepted(() => a.post(`${base}/large/collections/items/documents`, { id: "k1" }, { token }), 201, "write at gru-1");
    await until("gru-2 has the collection", 40_000, async () => (await view(cluster, 1, "large")).startsWith("items "));
    await accepted(() => b.post(`${base}/large/collections/items/documents`, { id: "k2" }, { token }), 201, "write at gru-2");
    const shown = before[0]!.startsWith("items ") ? before[0]!.split("ids=")[1]!.split(",") : ["late1"];
    await allShow(cluster, "large", only([...new Set([...shown, "k1", "k2"])]));
    if (givenUp > 0) await until("the log names the deletion and what helps", 60_000, () => lines(nodes[1]!, "delete the database once more").some((line) => line.includes("_large ")));
    await accepted(() => a.delete(`${base}/large`, { token }), 200, "delete large once more");
    await allShow(cluster, "large", "404");
    await until("the entry is gone from the list", 60_000, () => Number(read(system, "SELECT COUNT(*) AS n FROM _ts_dead_letters WHERE reason_code = 'db_newer_ops'")) === 0);
  }), undefined, allNames.slice(0, 2), previous);
}

export async function remadeQueues(step: Step): Promise<void> {
  await withCluster({}, true, (cluster) => messages(cluster, step));
  await withCluster({ TS_OPLOG_RETENTION_SECONDS: "1", TS_OPLOG_PEER_HOLD_BOUND_SECONDS: "8", TS_OPLOG_COMPACTION_INTERVAL_SECONDS: "1" }, true, (cluster) => shortLists(cluster, step));
}

async function exchanges(cluster: Cluster, step: Step): Promise<void> {
  const { nodes, clients, token, base } = cluster;
  const [a, b] = [clients[0]!, clients[1]!];
  const second = nodes[1]!;
  const restart = async (): Promise<void> => {
    await second.stop();
    second.start();
    await second.waitReady(startLimitMs);
  };
  const kept = Array.from({ length: 40 }, (_, i) => `kept${i}`);

  await step("a deletion that meets newer writes elsewhere removes exactly what is older, on every server and after a restart", async () => {
    for (const name of ["write", "left", "kept"]) await fill(cluster, 0, name, ["items", "gone"], old);
    for (const name of ["write", "left", "kept"]) await allShow(cluster, name, `${only(old, "gone")} | ${only(old)}`);
    const watch = await SseStream.open(b.baseUrl, `${base}/write/live`, { token, json: { queries: { items: { collection: "items", limit: 100 } } } });
    try {
      await watch.next("first frame", () => true, 10_000);
      cluster.hold(true);
      for (const name of ["write", "left"]) await accepted(() => a.delete(`${base}/${name}`, { token }), 200, `delete ${name}`);
      await fill(cluster, 0, "write", ["items"], ["new1", "new2"]);
      expectStatus(await a.post(`${base}/write/collections/items/indexes`, { name: "by_tag", fields: ["tag"] }, { token }), 201, "an index in the new database");
      for (const name of ["write", "left", "kept"]) {
        equal(await put(cluster, 1, name, "late1"), 201, `a write at gru-2 into ${name}`);
        equal(await put(cluster, 2, name, "third1"), 201, `a write at gru-3 into ${name}`);
      }
      for (const id of kept) equal(await put(cluster, 1, "kept", id), 201, `${id} in a database that nobody deleted`);
      await until("the write of gru-3 at gru-2", 20_000, async () => (await view(cluster, 1, "write")).includes("third1"));
      cluster.hold(false);
      await allShow(cluster, "write", only(["new1", "new2", "late1", "third1"], "items", "by_tag"));
      await allShow(cluster, "left", "404");
      await allShow(cluster, "kept", `${only(old, "gone")} | ${only([...old, "late1", "third1", ...kept])}`);
      equal(await put(cluster, 1, "write", "after1"), 201, "a write after the exchange");
      const closed = watch.closedByServer(10_000);
      const heard = watch.next("the write after the exchange", (event) => JSON.stringify(event).includes("after1"), 10_000).then(() => true, () => false);
      ok(await Promise.race([closed.then((done) => done || heard), heard.then((done) => done || closed)]), "a live query from before the exchange hears of later writes or is closed");
    } finally {
      watch.close();
    }
    await restart();
    const all = only(["new1", "new2", "late1", "third1", "after1"], "items", "by_tag");
    await allShow(cluster, "write", all);
    const backup = str(expectJson(await b.post(`${base}/write/backups`, {}, { token }), 201, "a backup after the exchange")["id"], "backup id");
    expectStatus(await b.post(`${base}/write/backups/${backup}/restore`, {}, { token }), 200, "restore it");
    await allShow(cluster, "write", all);
    await allShow(cluster, "left", "404");
    await fill(cluster, 0, "left", ["items"], ["again1"]);
    await allShow(cluster, "left", only(["again1", "late1", "third1"]));
    for (const node of nodes) equal(lines(node, "gave up a change").length, 0, `${node.spec.name} gave nothing up`);
  });

  await step("ten databases are deleted and made again while customers write on every server: nothing confirmed is lost, nothing old stays", async () => {
    const many = Array.from({ length: 10 }, (_, i) => `many${i}`);
    for (const name of many) await fill(cluster, 0, name, ["items"], old);
    for (const name of many) await allShow(cluster, name, only(old));
    cluster.hold(true);
    for (const name of many) {
      await accepted(() => a.delete(`${base}/${name}`, { token }), 200, `delete ${name}`);
      await fill(cluster, 0, name, ["items"], ["new1"]);
    }
    let done = false;
    const confirmed = new Map(many.map((name) => [name, ["new1"]]));
    const refused = new Map<number, number>();
    const writers = [0, 1, 2].map(async (server) => {
      for (let n = 0; !done; n++) {
        const name = many[n % many.length]!;
        const id = `w${server}x${n}`;
        const status = await put(cluster, server, name, id);
        if (status === 201) confirmed.get(name)!.push(id);
        else refused.set(status, (refused.get(status) ?? 0) + 1);
      }
    });
    await delay(1_500);
    cluster.hold(false);
    await delay(6_000);
    done = true;
    await Promise.all(writers);
    console.log(`      confirmed ${[...confirmed.values()].reduce((sum, ids) => sum + ids.length, 0)}, refused ${JSON.stringify([...refused])}`);
    for (const status of refused.keys()) ok([429, 503].includes(status), `a refused write is one that the SDKs repeat: ${status}`);
    for (const name of many) await allShow(cluster, name, only(confirmed.get(name)!));
    await restart();
    for (const name of many) await allShow(cluster, name, only(confirmed.get(name)!));
  });

  await step("a server that is killed while it exchanges the files has either the old state with the deletion waiting or the finished one", async () => {
    const big = Array.from({ length: 3_000 }, (_, i) => `b${i}`);
    const seen: string[] = [];
    for (let round = 0; round < 6; round++) {
      const name = `kill${round}`;
      await fill(cluster, 0, name, ["items"], old);
      await allShow(cluster, name, only(old));
      cluster.hold(true);
      await accepted(() => a.delete(`${base}/${name}`, { token }), 200, `delete ${name}`);
      await fill(cluster, 0, name, ["items"], ["new1"]);
      await load(cluster, 1, name, "items", big);
      const file = fileOf(second, name);
      ok(file !== undefined, `the file of ${name} at gru-2`);
      const before = fs.statSync(file).ino;
      cluster.hold(false);
      const limit = Date.now() + 20_000;
      while (leftBeside(second).length === 0 && fs.statSync(file).ino === before && Date.now() < limit) await new Promise((resolve) => setImmediate(resolve));
      const started = Date.now();
      if (round < 4) {
        while (Date.now() - started < round * 60 && fs.statSync(file).ino === before) await new Promise((resolve) => setImmediate(resolve));
      } else {
        while (fs.statSync(file).ino === before && Date.now() < limit) await new Promise((resolve) => setImmediate(resolve));
      }
      await second.kill();
      const exchanged = fs.statSync(file).ino !== before;
      const beside = leftBeside(second).filter((each) => each.endsWith(".tmp")).length > 0;
      const waits = Number(read(path.join(second.spec.dataDir, "dbs", "_system.db"), `SELECT COUNT(*) AS n FROM _ts_pending_db_deletes WHERE database_key LIKE '%_${name}'`));
      seen.push(`${exchanged ? "after" : beside ? "building" : "before"}/${waits}`);
      ok(exchanged || waits === 1, `the old state has the deletion waiting: ${seen.at(-1)}`);
      second.start();
      await second.waitReady(startLimitMs);
      await allShow(cluster, name, only(["new1", ...big]));
      equal(leftBeside(second), [], "no half-made file stays");
    }
    console.log(`      killed (state/deletion waits): ${seen.join(", ")}`);
    ok(seen.some((each) => each.startsWith("building")) && seen.some((each) => each.startsWith("after")), `kills before and after the exchange: ${seen.join(", ")}`);
  });
}

async function giveUps(cluster: Cluster, step: Step, small: string | undefined): Promise<void> {
  const { nodes, clients, token, base } = cluster;
  const [a, b] = [clients[0]!, clients[1]!];
  const second = nodes[1]!;
  const newer = Array.from({ length: 3_000 }, (_, i) => `n${i}`);
  const ballast = path.join(small ?? "", "ballast");
  const leave = (bytes: number): void => {
    const free = (): number => { const state = fs.statfsSync(small!); return state.bavail * state.bsize; };
    const block = Buffer.alloc(1_000_000);
    for (let left = free() - bytes; left > 0; left -= block.length) fs.appendFileSync(ballast, block);
  };
  const givesUp = async (name: string, reason: string, before: () => void, whileFrozen?: () => Promise<void>): Promise<void> => {
    await fill(cluster, 0, name, ["items"], old);
    await allShow(cluster, name, only(old));
    cluster.hold(true);
    await accepted(() => a.delete(`${base}/${name}`, { token }), 200, `delete ${name}`);
    await fill(cluster, 0, name, ["items"], ["new1"]);
    await load(cluster, 1, name, "items", newer);
    before();
    cluster.hold(false);
    if (whileFrozen !== undefined) {
      const limit = Date.now() + 20_000;
      while (leftBeside(second).length === 0 && Date.now() < limit) await new Promise((resolve) => setImmediate(resolve));
      const pid = second.pid;
      ok(pid !== undefined && leftBeside(second).length > 0, "gru-2 builds the second file");
      process.kill(pid, "SIGSTOP");
      try {
        await whileFrozen();
      } finally {
        process.kill(pid, "SIGCONT");
      }
    }
    const confirmed: string[] = [];
    const since = Date.now();
    let lastRefused = since;
    while (Date.now() - since < 6_000) {
      const id = `during${confirmed.length}`;
      if (await put(cluster, 1, name, id) === 201) confirmed.push(id);
      else lastRefused = Date.now();
      await delay(50);
    }
    console.log(`      ${name}: writes refused for ${lastRefused - since} ms, then ${confirmed.length} accepted`);
    ok(confirmed.length > 20 && lastRefused - since < 3_000, "the database takes writes again at once");
    await until("the log names the reason", 60_000, () => lines(second, "delete the database once more").some((line) => line.includes(`_${name} `) && line.includes(reason)));
    equal(leftBeside(second), [], "no half-made file stays");
    const kept = await view(cluster, 1, name);
    ok(old.every((id) => kept.includes(id)), "the old state stays as it was");
    if (small !== undefined) fs.rmSync(ballast, { force: true });
    await second.stop();
    second.start();
    await second.waitReady(startLimitMs);
    await allShow(cluster, name, only(["new1", ...newer, ...confirmed]));
  };

  await step("a server that is not ready with the second file in time gives up, takes writes again, and is ready after the next start", async () => {
    await givesUp("slow", "took_too_long", () => undefined, () => delay(11_000));
  });

  if (small === undefined) {
    console.log("      no small disk could be made here, so the steps with a full disk are left out");
    return;
  }

  await step("a nearly full disk does not keep a database from taking writes, whether it fills up before or while the second file is made", async () => {
    await givesUp("short", "disk_nearly_full", () => leave(300_000_000));
    await givesUp("filled", "disk_nearly_full", () => undefined, () => Promise.resolve(leave(20_000_000)));
  });
}

async function messages(cluster: Cluster, step: Step): Promise<void> {
  const { nodes, clients, token, base } = cluster;
  const [a, b] = [clients[0]!, clients[1]!];
  const receive = async (server: number): Promise<JsonObject[]> =>
    arr((await queued(cluster, server, "jobs", "receive", { limit: 10, visibilitySeconds: 1 }))["messages"], "messages").map((each) => obj(each, "message"));
  await step("messages from before the deletion are gone everywhere, and one that was sent after it is delivered", async () => {
    await fill(cluster, 0, "jobs", ["items"], old);
    await allShow(cluster, "jobs", only(old));
    for (const n of ["old-taken", "old-waiting"]) await queued(cluster, 1, "jobs", "send", { body: { n } });
    const [taken] = arr((await queued(cluster, 1, "jobs", "receive", { limit: 1, visibilitySeconds: 600 }))["messages"], "messages").map((each) => obj(each, "message"));
    ok(taken !== undefined, "one old message is taken");
    await delay(1_000);
    cluster.hold(true);
    expectStatus(await a.delete(`${base}/jobs`, { token }), 200, "delete jobs");
    await fill(cluster, 0, "jobs", ["items"], ["new1"]);
    await queued(cluster, 1, "jobs", "send", { body: { n: "late" } });
    equal(await put(cluster, 1, "jobs", "late1"), 201, "a newer document");
    await delay(1_000);
    cluster.hold(false);
    await allShow(cluster, "jobs", only(["late1", "new1"]));
    expectStatus(await b.post(`${base}/jobs/queues/jobs/ack`, { id: taken["id"], lease: taken["lease"] }, { token }), 409, "a message that was taken before the exchange cannot be acknowledged any more");
    const seen = new Set<string>();
    for (let n = 0; n < 12 && !seen.has("late"); n++) {
      await queued(cluster, n % 3, "jobs", "send", { body: { n: `after${n}` } });
      for (const message of await receive(n % 3)) {
        seen.add(String(obj(message["body"], "body")["n"]));
        await queued(cluster, n % 3, "jobs", "ack", { id: message["id"], lease: message["lease"] });
      }
      await delay(300);
    }
    console.log(`      received ${[...seen].join(" ")}`);
    ok(!seen.has("old-taken") && !seen.has("old-waiting"), "no old message is delivered");
    ok(seen.has("late"), "the message that was sent after the deletion is delivered");
    await until("no change waits any more", 60_000, () => nodes.every((node) => Number(read(fileOf(node, "jobs")!, "SELECT COUNT(*) AS n FROM _ts_deferred_ops")) === 0));
  });
}

async function shortLists(cluster: Cluster, step: Step): Promise<void> {
  const { nodes, clients, token, base } = cluster;
  const [a, b] = [clients[0]!, clients[1]!];
  const second = nodes[1]!;
  await step("a shortened list of changes: the last state of each newer document is kept, and where newer queue changes are gone nothing is exchanged and the log says what helps", async () => {
    for (const name of ["edits", "queue"]) {
      await fill(cluster, 0, name, ["items"], old);
      await allShow(cluster, name, only(old));
    }
    cluster.hold(true);
    for (const name of ["edits", "queue"]) {
      await accepted(() => a.delete(`${base}/${name}`, { token }), 200, `delete ${name}`);
      await fill(cluster, 0, name, ["items"], ["new1"]);
    }
    equal(await put(cluster, 1, "edits", "late1"), 201, "a newer document");
    for (let n = 0; n < 30; n++) expectStatus(await b.send("PATCH", `${base}/edits/collections/items/documents/late1`, { token, json: { n } }), 200, `edit ${n}`);
    for (let n = 0; n < 30; n++) await queued(cluster, 1, "queue", "send", { body: { n } });
    const file = (name: string): string => {
      const found = fileOf(second, name);
      ok(found !== undefined, `the file of ${name}`);
      return found;
    };
    await until("old edits are tidied up at gru-2", 60_000, () => Number(read(file("edits"), "SELECT COUNT(*) AS n FROM _ts_oplog WHERE doc_id = 'late1'")) < 10);
    await until("old queue changes are tidied up at gru-2", 60_000, async () => {
      equal(await put(cluster, 1, "queue", `tick${Date.now()}`), 201, "a write that moves the list on");
      await delay(500);
      return Number(read(file("queue"), "SELECT COALESCE(MAX(CAST(value AS INTEGER)), 0) AS n FROM _ts_meta WHERE key = 'queue_oplog_compacted_through'")) > 0;
    });
    const held = await view(cluster, 1, "queue");
    cluster.hold(false);
    await allShow(cluster, "edits", only(["late1", "new1"]));
    for (const http of clients) equal(obj(expectJson(await http.get(`${base}/edits/collections/items/documents/late1`, { token }), 200, "late1")["data"], "data")["n"], 29, "the last edit");
    await until("the log names what helps", 60_000, () => lines(second, "delete the database once more").length > 0);
    ok(lines(second, "delete the database once more").some((line) => line.includes("_queue ") && line.includes("queue_changes_gone")), "the line names the database and the reason");
    const now = await view(cluster, 1, "queue");
    for (const id of held.split("ids=")[1]!.split(",")) ok(now.includes(id), `${id} is still there where nothing was exchanged`);
    expectStatus(await a.delete(`${base}/queue`, { token }), 200, "deleted once more");
    await allShow(cluster, "queue", "404");
    await until("the entry is gone from the list", 60_000, () => Number(read(path.join(second.spec.dataDir, "dbs", "_system.db"), "SELECT COUNT(*) AS n FROM _ts_dead_letters")) === 0);
    await fill(cluster, 0, "queue", ["items"], ["again1"]);
    await allShow(cluster, "queue", only(["again1"]));
  });
}
