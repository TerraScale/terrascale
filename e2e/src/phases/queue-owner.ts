import { execFileSync, spawn, type ChildProcess } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import fs from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { arr, equal, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { signInByMail } from "../functions.ts";
import { expectJson, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { containerAllowlistFile, containerLedgerFile, PLATFORM_OWNER_EMAIL, reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { createTenant } from "../tenant.ts";

export const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function waitFor<T>(label: string, timeoutMs: number, probe: () => Promise<T>, intervalMs = 120): Promise<T> {
  const deadline = Date.now() + timeoutMs;
  let last = "no attempt";
  while (Date.now() < deadline) {
    try {
      return await probe();
    } catch (error) {
      last = error instanceof Error ? error.message : String(error);
    }
    await delay(intervalMs);
  }
  throw new Error(`${label}: timed out after ${timeoutMs}ms (${last})`);
}

export function findDatabaseFile(dataDir: string, suffix: string): string {
  const hits: string[] = [];
  const walk = (dir: string): void => {
    for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, entry.name);
      if (entry.isDirectory()) walk(full);
      else if (entry.name.endsWith(suffix)) hits.push(full);
    }
  };
  walk(dataDir);
  if (hits.length === 0) throw new Error(`no database file ending with ${suffix} in ${dataDir}`);
  return hits[0]!;
}

export function sqliteQuery(dbPath: string, sql: string): string {
  return execFileSync("sqlite3", [dbPath, sql], { encoding: "utf8" }).trim();
}

function sqliteExec(dbPath: string, sql: string): void {
  execFileSync("sqlite3", [dbPath, sql], { encoding: "utf8" });
}

export class TcpForwarder {
  readonly listenPort: number;
  readonly targetPort: number;
  #server: net.Server;
  #blocked = false;
  #sockets = new Set<net.Socket>();
  #dropAfterSubstring: string | null = null;
  #onDropFire: (() => void) | null = null;
  droppedCount = 0;

  constructor(listenPort: number, targetPort: number) {
    this.listenPort = listenPort;
    this.targetPort = targetPort;
    this.#server = net.createServer((client) => {
      if (this.#blocked) {
        client.destroy();
        return;
      }
      const upstream = net.connect(this.targetPort, "127.0.0.1");
      this.#sockets.add(client);
      this.#sockets.add(upstream);
      let droppedForRule = false;
      let recent = "";
      const drop = (): void => {
        this.#sockets.delete(client);
        this.#sockets.delete(upstream);
        client.destroy();
        upstream.destroy();
      };
      client.on("error", drop);
      upstream.on("error", drop);
      client.on("close", drop);
      upstream.on("close", drop);
      client.on("data", (chunk: Buffer) => {
        if (this.#blocked) {
          drop();
          return;
        }
        upstream.write(chunk);
        recent = (recent + chunk.toString("utf8")).slice(-2048);
        if (!droppedForRule && this.#dropAfterSubstring !== null && recent.includes(this.#dropAfterSubstring)) {
          droppedForRule = true;
          this.#dropAfterSubstring = null;
          const cb = this.#onDropFire;
          this.#onDropFire = null;
          this.droppedCount++;
          cb?.();
          setTimeout(() => drop(), 20);
        }
      });
      upstream.on("data", (chunk: Buffer) => {
        if (this.#blocked || droppedForRule) {
          return;
        }
        client.write(chunk);
      });
    });
  }

  armDropReplyOnce(substring: string, onFire?: () => void): void {
    this.#dropAfterSubstring = substring;
    this.#onDropFire = onFire ?? null;
  }

  clearDrop(): void {
    this.#dropAfterSubstring = null;
    this.#onDropFire = null;
  }

  async start(): Promise<void> {
    await new Promise<void>((resolve, reject) => {
      this.#server.once("error", reject);
      this.#server.listen(this.listenPort, "127.0.0.1", () => resolve());
    });
  }

  setBlocked(blocked: boolean): void {
    this.#blocked = blocked;
    if (blocked) {
      for (const s of [...this.#sockets]) s.destroy();
      this.#sockets.clear();
    }
  }

  async stop(): Promise<void> {
    this.setBlocked(true);
    await new Promise<void>((resolve) => this.#server.close(() => resolve()));
  }
}

export type BrokerSpec = {
  readonly name: string;
  readonly client: number;
  readonly proxy: number;
  readonly route: number;
  readonly http: number;
  readonly conf: string;
};

export function spawnBroker(spec: BrokerSpec): ChildProcess {
  return spawn("/usr/sbin/nats-server", ["-c", spec.conf], { stdio: "ignore" });
}

export async function waitNatsQuorum(specs: readonly BrokerSpec[]): Promise<void> {
  await waitFor("nats 3-node quorum", 30_000, async () => {
    for (const s of specs) {
      const res = await fetch(`http://127.0.0.1:${s.http}/jsz`, { signal: AbortSignal.timeout(500) });
      if (res.status !== 200) throw new Error(`${s.name} jsz ${res.status}`);
      const meta = obj(obj(await res.json(), "jsz")["meta_cluster"], "meta_cluster");
      if (typeof meta["leader"] !== "string" || meta["leader"].length === 0 || meta["cluster_size"] !== 3) {
        throw new Error(`${s.name} not ready`);
      }
    }
  }, 100);
}

export async function stopProcess(child: ChildProcess, signal: NodeJS.Signals = "SIGTERM"): Promise<void> {
  if (child.exitCode !== null || child.signalCode !== null) return;
  await new Promise<void>((resolve) => {
    const force = setTimeout(() => child.kill("SIGKILL"), 2_000);
    force.unref();
    child.once("exit", () => { clearTimeout(force); resolve(); });
    child.kill(signal);
  });
}

async function natsRequest(port: number, subject: string, body = ""): Promise<Record<string, unknown>> {
  const inbox = `_INBOX.${randomBytes(6).toString("hex")}`;
  return await new Promise<Record<string, unknown>>((resolve, reject) => {
    const socket = net.connect(port, "127.0.0.1");
    let buf = Buffer.alloc(0);
    let sent = false;
    const timer = setTimeout(() => {
      socket.destroy();
      reject(new Error(`nats request ${subject} timed out`));
    }, 5_000);
    socket.on("error", (err) => {
      clearTimeout(timer);
      reject(err);
    });
    socket.on("data", (chunk: Buffer) => {
      buf = Buffer.concat([buf, chunk]);
      const text = buf.toString("utf8");
      if (!sent && text.includes("INFO ") && text.includes("\r\n")) {
        sent = true;
        const payload = Buffer.from(body, "utf8");
        socket.write(`CONNECT {"verbose":false,"pedantic":false}\r\nSUB ${inbox} 1\r\nPUB ${subject} ${inbox} ${payload.length}\r\n${body}\r\n`);
        return;
      }
      const marker = `MSG ${inbox} 1 `;
      const idx = text.indexOf(marker);
      if (idx === -1) return;
      const lineEnd = text.indexOf("\r\n", idx);
      if (lineEnd === -1) return;
      const header = text.slice(idx + marker.length, lineEnd).trim().split(" ");
      const len = Number(header[header.length - 1]);
      const payloadStart = Buffer.byteLength(text.slice(0, lineEnd + 2), "utf8");
      if (buf.length < payloadStart + len + 2) return;
      clearTimeout(timer);
      socket.destroy();
      resolve(obj(JSON.parse(buf.subarray(payloadStart, payloadStart + len).toString("utf8")), subject));
    });
  });
}

async function readKvEntry(port: number, key: string): Promise<{ data: Record<string, unknown>; seq: number } | null> {
  const res = await natsRequest(port, "$JS.API.STREAM.MSG.GET.KV_TS_QUEUE_OWNERS", JSON.stringify({ last_by_subj: `$KV.TS_QUEUE_OWNERS.${key}` }));
  if (res["error"] && typeof res["error"] === "object") return null;
  const msg = res["message"];
  if (!msg || typeof msg !== "object") return null;
  const m = msg as Record<string, unknown>;
  if (typeof m["data"] !== "string" || m["data"].length === 0) return null;
  return {
    data: obj(JSON.parse(Buffer.from(m["data"], "base64").toString("utf8")), key),
    seq: Number(m["seq"]),
  };
}

async function putKvRaw(port: number, key: string, payload: Record<string, unknown>): Promise<void> {
  const inbox = `_INBOX.${randomBytes(6).toString("hex")}`;
  const raw = JSON.stringify(payload);
  await new Promise<void>((resolve, reject) => {
    const socket = net.connect(port, "127.0.0.1");
    let buf = Buffer.alloc(0);
    let sent = false;
    const timer = setTimeout(() => {
      socket.destroy();
      reject(new Error(`nats put ${key} timed out`));
    }, 5_000);
    socket.on("error", (err) => { clearTimeout(timer); reject(err); });
    socket.on("data", (chunk: Buffer) => {
      buf = Buffer.concat([buf, chunk]);
      const text = buf.toString("utf8");
      if (!sent && text.includes("INFO ") && text.includes("\r\n")) {
        sent = true;
        socket.write(`CONNECT {"verbose":false,"pedantic":false}\r\nSUB ${inbox} 1\r\nPUB $KV.TS_QUEUE_OWNERS.${key} ${inbox} ${Buffer.byteLength(raw)}\r\n${raw}\r\n`);
        return;
      }
      if (text.includes(`MSG ${inbox} 1 `)) {
        clearTimeout(timer);
        socket.destroy();
        resolve();
      }
    });
  });
}

async function deleteOwnerBucket(port: number): Promise<void> {
  const res = await natsRequest(port, "$JS.API.STREAM.DELETE.KV_TS_QUEUE_OWNERS", "");
  if (res["success"] !== true) throw new Error(`bucket delete failed: ${JSON.stringify(res)}`);
}

function ownerKeyHash(projectId: string, dbId: string): string {
  return createHash("sha256").update(`${projectId}:${dbId}`).digest("hex");
}

async function assertSingleOwner(nodes: readonly ClusterNode[], base: string, queue: string, token: string): Promise<string> {
  return await waitFor(`single owner for ${queue}`, 10_000, async () => {
    const results = await Promise.all(nodes.map(async (n) => {
      if (n.exited !== undefined) return { node: n.spec.name, status: -1 };
      try {
        const res = await fetch(`${n.url}${base}/queues/${queue}`, {
          headers: { authorization: `Bearer ${token}`, "x-terrascale-queue-hop": "1" },
          signal: AbortSignal.timeout(1_500),
        });
        return { node: n.spec.name, status: res.status };
      } catch {
        return { node: n.spec.name, status: -1 };
      }
    }));
    const winners = results.filter((r) => r.status === 200);
    if (winners.length !== 1) throw new Error(`expected 1 direct owner, got ${JSON.stringify(results)}`);
    return winners[0]!.node;
  }, 150);
}

async function drainQueue(client: HttpClient, base: string, queue: string, token: string): Promise<Set<string>> {
  const seen = new Set<string>();
  let empty = 0;
  for (let i = 0; i < 40; i++) {
    const msgs = arr(expectJson(await client.post(`${base}/queues/${queue}/receive`, { limit: 100, visibilitySeconds: 30 }, { token }), 200, "drain")["messages"], "messages").map((x, idx) => obj(x, `m[${idx}]`));
    if (msgs.length === 0) {
      if (++empty >= 2) break;
      await delay(80);
      continue;
    }
    empty = 0;
    for (const m of msgs) {
      const body = obj(m["body"], "body");
      if (typeof body["seq"] === "string") seen.add(body["seq"]);
      expectJson(await client.post(`${base}/queues/${queue}/ack`, { id: str(m["id"], "id"), lease: str(m["lease"], "lease") }, { token }), 200, "drain ack");
    }
  }
  return seen;
}

export async function queueOwnerPhase(_ctx: Context, step: Step): Promise<void> {
  await step("queue owner: state machine moves, lost swap replies, kills, wipe with mixed terms, region move, delete/recreate", async () => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-qowner-"));
    const reservation = await reservePorts(21);
    const p = reservation.ports;
    const brokerSpecs: BrokerSpec[] = [
      { name: "n1", client: p[0]!, proxy: p[1]!, route: p[2]!, http: p[3]!, conf: path.join(root, "nats-n1.conf") },
      { name: "n2", client: p[4]!, proxy: p[5]!, route: p[6]!, http: p[7]!, conf: path.join(root, "nats-n2.conf") },
      { name: "n3", client: p[8]!, proxy: p[9]!, route: p[10]!, http: p[11]!, conf: path.join(root, "nats-n3.conf") },
    ];
    for (const s of brokerSpecs) {
      const dir = path.join(root, `nats-${s.name}`);
      fs.mkdirSync(dir, { recursive: true });
      const routes = brokerSpecs.filter((o) => o.route !== s.route).map((o) => `    "nats-route://127.0.0.1:${o.route}"`).join("\n");
      fs.writeFileSync(s.conf, [
        `server_name: ${s.name}`, `host: 127.0.0.1`, `port: ${s.client}`, `http: 127.0.0.1:${s.http}`,
        `jetstream { store_dir: "${dir}" }`,
        `cluster { name: ts_qowner, listen: 127.0.0.1:${s.route}, no_advertise: true, routes [`, routes, `] }`,
      ].join("\n"));
    }

    const nodeSpecs = [
      { name: "gru-1", region: "gru", port: p[12]!, internalPort: p[13]!, peerProxyPort: p[14]! },
      { name: "fra-1", region: "fra", port: p[15]!, internalPort: p[16]!, peerProxyPort: p[17]! },
      { name: "sjc-1", region: "sjc", port: p[18]!, internalPort: p[19]!, peerProxyPort: p[20]! },
    ];
    const natsForwarders = brokerSpecs.map((s) => new TcpForwarder(s.proxy, s.client));
    const peerForwarders = nodeSpecs.map((s) => new TcpForwarder(s.peerProxyPort, s.internalPort));
    const brokers: ChildProcess[] = [];
    const nodes: ClusterNode[] = [];
    try {
      for (const f of natsForwarders) await f.start();
      for (const f of peerForwarders) await f.start();
      for (const s of brokerSpecs) brokers.push(spawnBroker(s));
      await waitNatsQuorum(brokerSpecs);

      const secretsDir = path.join(root, "secrets");
      fs.mkdirSync(secretsDir, { recursive: true });
      const peerSecret = `qowner-peer-${randomBytes(24).toString("hex")}`;
      const writeSecret = (name: string, value: string): string => {
        const file = path.join(secretsDir, name);
        fs.writeFileSync(file, `${value}\n`, { mode: 0o600 });
        return file;
      };
      const peersFile = path.join(root, "peers.json");
      fs.writeFileSync(peersFile, JSON.stringify(nodeSpecs.map((s) => ({
        nodeId: s.name, region: s.region, host: "127.0.0.1", internalHttpPort: s.peerProxyPort,
      }))));
      const mailDir = path.join(root, "mail");
      fs.mkdirSync(mailDir, { recursive: true });
      const sharedEnv = {
        TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
        TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
        TS_MASTER_KEY_FILE: writeSecret("master_key", `qowner-master-${randomBytes(24).toString("hex")}`),
        TS_PEER_SECRET_FILE: writeSecret("peer_secret", peerSecret),
        TS_REPLICATION_INTERVAL_MS: "100",
        TS_REGION_PROXY_READ_LIMIT_MS: "4000",
        TS_INTERNAL_BIND: "127.0.0.1",
        TS_PEERS_FILE: peersFile,
        TS_OIDC_ISSUER: "http://qowner-cluster.test",
        TS_PLATFORM_OWNER_EMAIL: PLATFORM_OWNER_EMAIL,
        TS_SMTP_CAPTURE_DIR: mailDir,
        TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
        TS_NATS_REPLICAS: "3",
        TS_PLATFORM_SPLIT: "true",
        TS_TENANCY_AUTHORITY_NODE: "gru-1",
        TS_CONTAINERS_AUTHORITY_NODE: "gru-1",
      };
      const natsMap = JSON.stringify({
        gru: `nats://127.0.0.1:${brokerSpecs[0]!.proxy}`,
        fra: `nats://127.0.0.1:${brokerSpecs[1]!.proxy}`,
        sjc: `nats://127.0.0.1:${brokerSpecs[2]!.proxy}`,
      });
      for (const spec of nodeSpecs) {
        const dataDir = path.join(root, `${spec.name}-data`);
        fs.mkdirSync(dataDir, { recursive: true });
        const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), {
          name: spec.name, region: spec.region, port: spec.port, internalPort: spec.internalPort, dataDir,
          env: {
            ...sharedEnv,
            TS_INTERNAL_PORT: String(spec.internalPort),
            TS_NATS_URL: natsMap,
            TS_CONTAINERS_ALLOWLIST: containerAllowlistFile(dataDir),
            TS_CONTAINERS_LEDGER: containerLedgerFile(dataDir),
          },
        });
        nodes.push(node);
        node.start();
      }
      await Promise.all(nodes.map((n) => n.waitReady(startLimitMs)));
      const clients = nodes.map((n) => new HttpClient(n.url));
      const tenant = await createTenant(clients[0]!, "qowner", "qodb", true);
      const token = tenant.key;
      const base = "/databases/qodb";
      const platform = await signInByMail(clients[0]!, mailDir, PLATFORM_OWNER_EMAIL);
      const sysDb0 = findDatabaseFile(nodes[0]!.spec.dataDir, "_system.db");
      const [dbId, projectId] = sqliteQuery(sysDb0, "SELECT id, f_project_id FROM col_databases WHERE f_name = 'qodb' LIMIT 1;").split("|");
      ok(Boolean(dbId) && Boolean(projectId), "missing qodb row");
      const dbHash = ownerKeyHash(projectId!, dbId!);

      const mark = (label: string): void => console.log(`[qowner +${((Date.now() - t0) / 1000).toFixed(1)}s] ${label}`);
      const t0 = Date.now();
      for (let i = 0; i < clients.length; i++) {
        expectJson(await clients[i]!.post(`${base}/queues/q1/send`, { body: { seq: `w-${i}` } }, { token }), 200, `warmup ${i}`);
      }
      equal(await assertSingleOwner(nodes, base, "q1", token), "gru-1", "initial single owner");
      mark("warmup ok");

      const bogusPeer = await fetch(`http://127.0.0.1:${nodeSpecs[0]!.internalPort}/internal/queues/ping`, {
        headers: { "x-terrascale-peer-secret": peerSecret, "x-terrascale-peer-node": "not-a-peer" },
      });
      equal(bogusPeer.status, 403, "unknown peer refused");
      const missingPeer = await fetch(`http://127.0.0.1:${nodeSpecs[0]!.internalPort}/internal/queues/ping`, {
        headers: { "x-terrascale-peer-secret": peerSecret },
      });
      equal(missingPeer.status, 403, "missing peer header refused");
      equal((await clients[0]!.post("/platform/queue-owners/move", { projectId, database: "qodb", toNode: "fra-1" }, { token })).status, 403, "non-owner rejected");
      equal((await clients[0]!.post("/platform/queue-owners/move", { fromNode: "gru-1", limit: 17 }, { token: platform.token })).status, 400, "limit > 16 rejected");
      mark("auth/validation ok");

      const loadAccepted = new Set<string>();
      let stopLoad = false;
      let loadSeq = 0;
      const loadTask = (async () => {
        while (!stopLoad) {
          const seq = `mv-${loadSeq++}`;
          const res = await clients[loadSeq % clients.length]!.post(`${base}/queues/mv/send`, { body: { seq } }, { token }).catch(() => null);
          if (res?.status === 200) loadAccepted.add(seq);
          await delay(40);
        }
      })();
      try {
        await delay(120);
        const moved1 = expectJson(await clients[0]!.post("/platform/queue-owners/move", { projectId, database: "qodb", toNode: "fra-1" }, { token: platform.token }), 200, "move gru->fra");
        equal(obj(arr(moved1["moves"], "moves")[0], "m0")["status"], "moved", "gru->fra moved");
        await delay(120);
      } finally {
        stopLoad = true;
        await loadTask;
      }
      const delivered = await drainQueue(clients[1]!, base, "mv", token);
      for (const id of loadAccepted) ok(delivered.has(id), `move under load lost ${id}`);
      equal(await assertSingleOwner(nodes, base, "q1", token), "fra-1", "single owner fra-1");
      ok(Number(sqliteQuery(sysDb0, "SELECT COUNT(*) FROM col_audit_logs WHERE f_action = 'queue.owner_move';")) >= 1, "audit log recorded");
      mark(`move under load ok (accepted=${loadAccepted.size}, delivered=${delivered.size})`);

      const armDropAll = (substring: string): void => {
        for (const f of natsForwarders) {
          f.armDropReplyOnce(substring, () => { for (const o of natsForwarders) o.clearDrop(); });
        }
      };
      const totalDrops = (): number => natsForwarders.reduce((sum, f) => sum + f.droppedCount, 0);

      const termBeforeLost = Number((await readKvEntry(brokerSpecs[0]!.client, dbHash))!.data["term"]);
      armDropAll('"state":"moving"');
      const lost1 = await clients[2]!.post("/platform/queue-owners/move", { projectId, database: "qodb", toNode: "gru-1" }, { token: platform.token });
      equal(lost1.status, 200, "lost moving reply http 200");
      const lost1Status = str(obj(arr(expectJson(lost1, 200, "lost1")["moves"], "l1.moves")[0], "l1m0")["status"], "l1 status");
      ok(lost1Status === "moved" || lost1Status === "conflict", `lost moving status: ${lost1Status}`);
      equal(totalDrops(), 1, "moving reply actually dropped");
      equal(await assertSingleOwner(nodes, base, "q1", token), "gru-1", "single owner after lost moving reply");
      equal(Number((await readKvEntry(brokerSpecs[0]!.client, dbHash))!.data["term"]), termBeforeLost + 1, "term +1 after lost moving");

      armDropAll('"state":"released"');
      const lost2 = expectJson(await clients[2]!.post("/platform/queue-owners/move", { projectId, database: "qodb", toNode: "fra-1" }, { token: platform.token }), 200, "lost released reply");
      equal(obj(arr(lost2["moves"], "l2.moves")[0], "l2m0")["status"], "moved", "lost released converged");
      equal(totalDrops(), 2, "released reply actually dropped");
      equal(await assertSingleOwner(nodes, base, "q1", token), "fra-1", "single owner after lost released reply");
      equal(Number((await readKvEntry(brokerSpecs[0]!.client, dbHash))!.data["term"]), termBeforeLost + 2, "term +2 after lost released");

      armDropAll('"state":"serving"');
      const lost3 = expectJson(await clients[2]!.post("/platform/queue-owners/move", { projectId, database: "qodb", toNode: "gru-1" }, { token: platform.token }), 200, "lost serving reply");
      const lost3Status = str(obj(arr(lost3["moves"], "l3.moves")[0], "l3m0")["status"], "l3 status");
      ok(lost3Status === "moved" || lost3Status === "conflict", `lost serving status: ${lost3Status}`);
      equal(totalDrops(), 3, "serving reply actually dropped");
      equal(await assertSingleOwner(nodes, base, "q1", token), "gru-1", "single owner after lost serving reply");
      equal(Number((await readKvEntry(brokerSpecs[0]!.client, dbHash))!.data["term"]), termBeforeLost + 3, "term +3 after lost serving");
      mark(`lost replies ok (drops=${natsForwarders.map((f) => f.droppedCount).join(",")})`);

      const kvNow = (await readKvEntry(brokerSpecs[0]!.client, dbHash))!;
      await nodes[0]!.kill();
      await putKvRaw(brokerSpecs[0]!.client, dbHash, { ...kvNow.data, state: "moving", toNode: "fra-1", toRegion: "fra", moveId: "dead-old" });
      await delay(300);
      const deadMoving = await Promise.all(nodes.slice(1).map((n) => fetch(`${n.url}${base}/queues/q1`, { headers: { authorization: `Bearer ${token}`, "x-terrascale-queue-hop": "1" } }).then((r) => r.status)));
      ok(deadMoving.every((s) => s === 503), `expected all 503 while O killed in moving, got ${JSON.stringify(deadMoving)}`);
      nodes[0]!.start();
      await nodes[0]!.waitReady(startLimitMs);
      const afterOldRestart = await assertSingleOwner(nodes, base, "q1", token);
      ok(afterOldRestart === "fra-1" || afterOldRestart === "gru-1", `resolved after old owner restart: ${afterOldRestart}`);
      mark(`old killed in moving ok (${afterOldRestart})`);

      const kv2 = (await readKvEntry(brokerSpecs[0]!.client, dbHash))!;
      const curOwner = str(kv2.data["owner"], "curOwner");
      const otherIdx = curOwner === "gru-1" ? 1 : 0;
      const otherName = nodeSpecs[otherIdx]!.name;
      const thirdIdx = 2;
      await nodes[thirdIdx]!.kill();
      await putKvRaw(brokerSpecs[0]!.client, dbHash, { ...kv2.data, state: "released", toNode: "sjc-1", toRegion: "sjc", moveId: "dead-new", lastSeq: 0, restoreEpoch: 0 });
      const redirect = expectJson(await clients[otherIdx]!.post("/platform/queue-owners/move", { projectId, database: "qodb", toNode: otherName }, { token: platform.token }), 200, "redirect released when new owner dead");
      equal(obj(arr(redirect["moves"], "redir.moves")[0], "rm0")["status"], "moved", "redirected released move finished");
      equal(await assertSingleOwner(nodes, base, "q1", token), otherName, "single owner after released redirect");
      nodes[thirdIdx]!.start();
      await nodes[thirdIdx]!.waitReady(startLimitMs);
      mark("new killed in released ok");

      const cur2 = await assertSingleOwner(nodes, base, "q1", token);
      const cur2Idx = nodeSpecs.findIndex((s) => s.name === cur2);
      const nextIdx = cur2Idx === 0 ? 1 : 0;
      const nextName = nodeSpecs[nextIdx]!.name;
      const coordIdx = 2;
      const kv3 = (await readKvEntry(brokerSpecs[0]!.client, dbHash))!;
      await putKvRaw(brokerSpecs[0]!.client, dbHash, { ...kv3.data, state: "released", toNode: nextName, toRegion: nodeSpecs[nextIdx]!.region, moveId: "dead-old-rel", lastSeq: 0, restoreEpoch: 0 });
      await nodes[cur2Idx]!.kill();
      equal(await assertSingleOwner(nodes, base, "q1", token), nextName, "new owner finishes released even when old owner killed");
      nodes[cur2Idx]!.start();
      await nodes[cur2Idx]!.waitReady(startLimitMs);
      mark("old killed in released ok");

      const coordMove = clients[coordIdx]!.post("/platform/queue-owners/move", { projectId, database: "qodb", toNode: cur2 }, { token: platform.token }).catch(() => null);
      await delay(50);
      await nodes[coordIdx]!.kill();
      await coordMove;
      const postCoord = await assertSingleOwner(nodes, base, "q1", token);
      ok(postCoord === cur2 || postCoord === nextName, `single owner after coordinator killed: ${postCoord}`);
      nodes[coordIdx]!.start();
      await nodes[coordIdx]!.waitReady(startLimitMs);
      mark("coordinator killed ok");

      const wipeOwner = await assertSingleOwner(nodes, base, "q1", token);
      const wipeOwnerIdx = nodeSpecs.findIndex((s) => s.name === wipeOwner);
      const staleIdx = wipeOwnerIdx === 0 ? 1 : 0;
      const staleName = nodeSpecs[staleIdx]!.name;
      await clients[staleIdx]!.post("/platform/queue-owners/move", { projectId, database: "qodb", toNode: staleName }, { token: platform.token });
      equal(await assertSingleOwner(nodes, base, "q1", token), staleName, "stale baseline owner");
      natsForwarders[staleIdx]!.setBlocked(true);
      await clients[wipeOwnerIdx]!.post("/platform/queue-owners/move", { projectId, database: "qodb", toNode: wipeOwner }, { token: platform.token });
      const realEntry = (await readKvEntry(brokerSpecs[0]!.client, dbHash))!;
      equal(str(realEntry.data["owner"], "realOwner"), wipeOwner, "real owner moved while stale blocked");
      const realTerm = Number(realEntry.data["term"]);
      await deleteOwnerBucket(brokerSpecs[0]!.client);
      await waitFor("bucket recreated", 10_000, async () => {
        if (!(await readKvEntry(brokerSpecs[0]!.client, "meta.bucket"))) throw new Error("meta.bucket missing");
      });
      const newMeta = (await readKvEntry(brokerSpecs[0]!.client, "meta.bucket"))!;
      natsForwarders[staleIdx]!.setBlocked(false);
      await putKvRaw(brokerSpecs[0]!.client, dbHash, { state: "serving", owner: staleName, region: nodeSpecs[staleIdx]!.region, term: realTerm - 1, bucketId: str(newMeta.data["bucketId"], "bid"), projectId, databaseId: dbId, databaseName: "qodb" });
      await waitFor("higher term wins after wipe", 10_000, async () => {
        const cur = await readKvEntry(brokerSpecs[0]!.client, dbHash);
        if (!cur || cur.data["owner"] !== wipeOwner || Number(cur.data["term"]) !== realTerm) throw new Error(`got ${JSON.stringify(cur?.data)}`);
      });
      equal(await assertSingleOwner(nodes, base, "q1", token), wipeOwner, "single owner after wipe with mixed terms");
      mark("wipe mixed terms ok");

      await nodes[wipeOwnerIdx]!.kill();
      await deleteOwnerBucket(brokerSpecs[0]!.client);
      nodes[wipeOwnerIdx]!.start();
      await nodes[wipeOwnerIdx]!.waitReady(startLimitMs);
      equal(await assertSingleOwner(nodes, base, "q1", token), wipeOwner, "owner restored from what the other servers remember");
      equal(Number((await readKvEntry(brokerSpecs[0]!.client, dbHash))!.data["term"]), realTerm, "restored with its term");
      mark("wipe with owner restart ok");

      await Promise.all(nodes.map((n) => n.stop()));
      for (const n of nodes) n.start();
      await Promise.all(nodes.map((n) => n.waitReady(startLimitMs)));
      equal(await assertSingleOwner(nodes, base, "q1", token), wipeOwner, "single owner after full restart");
      mark("full restart ok");

      await clients[0]!.post("/platform/queue-owners/move", { projectId, database: "qodb", toNode: "fra-1" }, { token: platform.token });
      equal(await assertSingleOwner(nodes, base, "q1", token), "fra-1", "on fra-1 before region removal");
      await Promise.all(nodes.map((n) => n.stop()));
      for (const n of nodes) sqliteExec(findDatabaseFile(n.spec.dataDir, "_system.db"), "UPDATE col_databases SET f_regions = '[\"gru\",\"sjc\"]' WHERE f_name = 'qodb';");
      for (const n of nodes) n.start();
      await Promise.all(nodes.map((n) => n.waitReady(startLimitMs)));
      expectJson(await clients[0]!.post(`${base}/queues/q1/send`, { body: { seq: "after-region" } }, { token }), 200, "trigger region move");
      const postRegion = await assertSingleOwner(nodes, base, "q1", token);
      ok(postRegion === "gru-1" || postRegion === "sjc-1", `moved off excluded fra-1 to ${postRegion}`);
      mark(`region move ok (${postRegion})`);

      expectJson(await clients[0]!.delete(`/projects/${projectId}/databases/qodb`, { token }), 200, "delete qodb");
      expectJson(await clients[0]!.post(`/projects/${projectId}/databases`, { name: "qodb", regions: ["gru", "fra", "sjc"] }, { token }), 201, "recreate qodb");
      const newDbId = sqliteQuery(sysDb0, "SELECT id FROM col_databases WHERE f_name = 'qodb' LIMIT 1;");
      ok(newDbId !== dbId && newDbId.length > 0, "recreated qodb has new id");
      expectJson(await clients[0]!.post(`${base}/queues/q1/send`, { body: { seq: "recreated" } }, { token }), 200, "send to recreated qodb");
      await assertSingleOwner(nodes, base, "q1", token);
      await waitFor("old db key purged", 8_000, async () => {
        if (await readKvEntry(brokerSpecs[0]!.client, dbHash)) throw new Error("old entry still present");
      });
      ok((await readKvEntry(brokerSpecs[0]!.client, ownerKeyHash(projectId!, newDbId))) !== null, "new db entry intact");
      mark("delete/recreate ok");

      expectJson(await clients[0]!.send("PATCH", `${base}/queues/m_exp`, { token, json: { maxAttempts: 7, visibilitySeconds: 1 } }), 200, "configure m_exp");
      expectJson(await clients[0]!.post(`${base}/queues/m_exp/send`, { body: { e: 1 } }, { token }), 200, "send m_exp");
      expectJson(await clients[0]!.post(`${base}/queues/m_exp/receive`, { limit: 1 }, { token }), 200, "receive m_exp");
      const qm = expectJson(await clients[0]!.get(`${base}/queues/m_exp/metrics?range=1h`, { token }), 200, "m_exp metrics 1h");
      const series = arr(qm["series"], "m_exp.series");
      equal(series.length, 60, "gap-preserving 1h series length");
      const emptyPoint = series.map((x, i) => obj(x, `series[${i}]`)).find((pt) => pt["sent"] === 0);
      ok(emptyPoint !== undefined && emptyPoint["hasGauge"] === false && emptyPoint["ready"] === undefined, "empty bucket has zero counts and unknown gauge");
      await delay(1_500);
      expectJson(await clients[0]!.get(`${base}/queues/m_exp`, { token }), 200, "refresh m_exp stats");
      const listed = arr(expectJson(await clients[0]!.get(`/projects/${projectId}/queues`, { token }), 200, "list project queues")["queues"], "queues");
      const mExpRow = listed.map((x, i) => obj(x, `queues[${i}]`)).find((row) => row["name"] === "m_exp");
      ok(mExpRow !== undefined && mExpRow["maxAttempts"] === 7 && mExpRow["visibilitySeconds"] === 1 && Number(mExpRow["expiredLeases"]) >= 1 && typeof mExpRow["oldestExpiredLeaseAt"] === "string", "project list includes expired lease and config fields");
      expectJson(await clients[0]!.post(`${base}/queues/m_del/send`, { body: { d: 1 } }, { token }), 200, "send m_del");
      expectJson(await clients[0]!.get(`${base}/queues/m_del`, { token }), 200, "stats m_del");
      const sentBeforeDel = Number(obj(expectJson(await clients[0]!.get(`/projects/${projectId}/queue-metrics?range=24h`, { token }), 200, "project metrics before delete")["totals"], "totals")["sent"]);
      expectJson(await clients[0]!.delete(`${base}/queues/m_del?force=true`, { token }), 200, "delete m_del");
      for (let i = 0; i < clients.length; i++) {
        const nodeQueues = arr(expectJson(await clients[i]!.get(`/projects/${projectId}/queues`, { token }), 200, `node ${i} queues after delete`)["queues"], "queues");
        ok(!nodeQueues.map((x, j) => obj(x, `q[${j}]`)).some((row) => row["name"] === "m_del"), `m_del hidden immediately on ${nodeSpecs[i]!.name}`);
      }
      const sentAfterDel = Number(obj(expectJson(await clients[0]!.get(`/projects/${projectId}/queue-metrics?range=24h`, { token }), 200, "project metrics after delete")["totals"], "totals")["sent"]);
      ok(sentAfterDel >= sentBeforeDel, `project totals preserved after delete (${sentAfterDel} < ${sentBeforeDel})`);
      expectJson(await clients[0]!.post(`${base}/queues/m_del/send`, { body: { d: 2 } }, { token }), 200, "recreate m_del");
      for (let i = 0; i < clients.length; i++) {
        const nodeQueues = arr(expectJson(await clients[i]!.get(`/projects/${projectId}/queues`, { token }), 200, `node ${i} queues after recreate`)["queues"], "queues");
        ok(nodeQueues.map((x, j) => obj(x, `q[${j}]`)).some((row) => row["name"] === "m_del"), `m_del visible after recreate on ${nodeSpecs[i]!.name}`);
      }
      mark("metrics series/tombstones/leases ok");
    } finally {
      await Promise.all(nodes.map((n) => n.stop()));
      await Promise.all(brokers.map((b) => stopProcess(b, "SIGTERM")));
      await Promise.all(natsForwarders.map((f) => f.stop()));
      await Promise.all(peerForwarders.map((f) => f.stop()));
      fs.rmSync(root, { recursive: true, force: true });
    }
  });
}
