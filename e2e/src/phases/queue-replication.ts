import { execFileSync, spawn, type ChildProcess } from "node:child_process";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { PLATFORM_OWNER_EMAIL, reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { createTenant } from "../tenant.ts";

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function waitFor<T>(label: string, timeoutMs: number, probe: () => Promise<T>, intervalMs = 150): Promise<T> {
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

export async function startNatsCluster(root: string, ports: readonly number[]): Promise<ChildProcess[]> {
  const specs = [
    { name: "n1", client: ports[0]!, route: ports[1]!, http: ports[2]! },
    { name: "n2", client: ports[3]!, route: ports[4]!, http: ports[5]! },
    { name: "n3", client: ports[6]!, route: ports[7]!, http: ports[8]! },
  ];
  const children: ChildProcess[] = [];
  try {
    for (const s of specs) {
      const dir = path.join(root, `nats-${s.name}`);
      fs.mkdirSync(dir, { recursive: true });
      const conf = path.join(root, `nats-${s.name}.conf`);
      const routes = specs.filter((o) => o.route !== s.route).map((o) => `    "nats-route://127.0.0.1:${o.route}"`).join("\n");
      fs.writeFileSync(conf, [
        `server_name: ${s.name}`,
        `host: 127.0.0.1`,
        `port: ${s.client}`,
        `http: 127.0.0.1:${s.http}`,
        `jetstream { store_dir: "${dir}" }`,
        `cluster {`,
        `  name: ts_qrepl`,
        `  listen: 127.0.0.1:${s.route}`,
        `  no_advertise: true`,
        `  routes [`,
        routes,
        `  ]`,
        `}`,
      ].join("\n"));
      children.push(spawn(process.env["TS_NATS_BIN"] ?? "/usr/sbin/nats-server", ["-c", conf], { stdio: "ignore" }));
    }
    await waitFor("nats 3-node quorum", 15_000, async () => {
      for (const s of specs) {
        const res = await fetch(`http://127.0.0.1:${s.http}/jsz`, { signal: AbortSignal.timeout(500) });
        if (res.status !== 200) throw new Error(`${s.name} jsz ${res.status}`);
        const meta = obj(obj(await res.json(), "jsz")["meta_cluster"], "meta_cluster");
        if (typeof meta["leader"] !== "string" || meta["leader"].length === 0 || meta["cluster_size"] !== 3) {
          throw new Error(`${s.name} not ready`);
        }
      }
    }, 100);
    return children;
  } catch (error) {
    for (const child of children) {
      if (child.pid !== undefined && child.exitCode === null && child.signalCode === null) child.kill("SIGKILL");
    }
    throw error;
  }
}

export async function queueReplicationPhase(_ctx: Context, step: Step): Promise<void> {
  await step("queue replication: every change kind replicates identically with zero dead letters", async () => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-qrepl-"));
    const reservation = await reservePorts(15);
    const p = reservation.ports;
    const nodes: ClusterNode[] = [];
    let brokers: ChildProcess[] = [];
    try {
      brokers = await startNatsCluster(root, p.slice(0, 9));
      const nodeSpecs = [
        { name: "gru-1", region: "gru", port: p[9]!, internalPort: p[10]! },
        { name: "fra-1", region: "fra", port: p[11]!, internalPort: p[12]! },
        { name: "sjc-1", region: "sjc", port: p[13]!, internalPort: p[14]! },
      ];
      const secretsDir = path.join(root, "secrets");
      fs.mkdirSync(secretsDir, { recursive: true });
      const writeSecret = (name: string, value: string): string => {
        const file = path.join(secretsDir, name);
        fs.writeFileSync(file, `${value}\n`, { mode: 0o600 });
        return file;
      };
      const peersFile = path.join(root, "peers.json");
      fs.writeFileSync(peersFile, JSON.stringify(nodeSpecs.map((s) => ({
        nodeId: s.name,
        region: s.region,
        host: "127.0.0.1",
        internalHttpPort: s.internalPort,
      }))));
      const mailDir = path.join(root, "mail");
      fs.mkdirSync(mailDir, { recursive: true });
      const sharedEnv = {
        TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
        TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
        TS_MASTER_KEY_FILE: writeSecret("master_key", `qrepl-master-${randomBytes(24).toString("hex")}`),
        TS_PEER_SECRET_FILE: writeSecret("peer_secret", `qrepl-peer-${randomBytes(24).toString("hex")}`),
        TS_REPLICATION_INTERVAL_MS: "100",
        TS_REGION_PROXY_READ_LIMIT_MS: "4000",
        TS_INTERNAL_BIND: "127.0.0.1",
        TS_PEERS_FILE: peersFile,
        TS_OIDC_ISSUER: "http://qrepl-cluster.test",
        TS_PLATFORM_OWNER_EMAIL: PLATFORM_OWNER_EMAIL,
        TS_SMTP_CAPTURE_DIR: mailDir,
        TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
        TS_NATS_REPLICAS: "3",
        TS_PLATFORM_SPLIT: "true",
        TS_TENANCY_AUTHORITY_NODE: "gru-1",
      };
      const natsMap = JSON.stringify({
        gru: `nats://127.0.0.1:${p[0]}`,
        fra: `nats://127.0.0.1:${p[3]}`,
        sjc: `nats://127.0.0.1:${p[6]}`,
      });
      for (const spec of nodeSpecs) {
        const dataDir = path.join(root, `${spec.name}-data`);
        fs.mkdirSync(dataDir, { recursive: true });
        const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), {
          name: spec.name,
          region: spec.region,
          port: spec.port,
          internalPort: spec.internalPort,
          dataDir,
          env: {
            ...sharedEnv,
            TS_INTERNAL_PORT: String(spec.internalPort),
            TS_NATS_URL: natsMap,
          },
        });
        nodes.push(node);
        node.start();
      }
      await Promise.all(nodes.map((n) => n.waitReady(startLimitMs)));
      const c0 = new HttpClient(nodes[0]!.url);
      const tenant = await createTenant(c0, "qrepl", "qrdb", true);
      const token = tenant.key;
      const base = "/databases/qrdb";
      const post = (u: string, b: unknown) => c0.post(`${base}${u}`, b, { token });
      const patch = (u: string, b: unknown) => c0.send("PATCH", `${base}${u}`, { token, json: b });

      expectJson(await patch("/queues/allops", { maxAttempts: 2, visibilitySeconds: 60 }), 200, "configure allops");
      expectJson(await post("/queues/allops/send", { body: { n: 0 } }), 200, "simple send 0");
      expectJson(await post("/queues/allops/send", { body: { n: 1, text: "quote \" \\ \n\t üñîçødé 🚀" } }), 200, "special chars send");
      expectJson(await post("/queues/allops/send", { body: { n: 2 }, group: "g-1", delayMs: 25, deduplicationId: "dedup-1" }), 200, "group+delay+dedup");
      equal(expectJson(await post("/queues/allops/send", { body: { n: 2 }, deduplicationId: "dedup-1" }), 200, "dedup resend")["duplicate"], true, "dedup flag");
      expectJson(await post("/queues/allops/send", { body: { big: "x".repeat(200_000) } }), 200, "large body");
      expectJson(await post("/queues/allops/batch", { messages: Array.from({ length: 250 }, (_, i) => ({ body: { b: i } })) }), 200, "batch 250");
      expectJson(await post("/queues/allops/batch", { messages: Array.from({ length: 12 }, (_, i) => ({ body: { g: i }, group: i % 2 === 0 ? "even" : "odd", delayMs: i < 3 ? 20 : undefined, deduplicationId: `b-${i}` })) }), 200, "batch mixed");
      expectJson(await post("/collections", { name: "orders", mode: "Schemaless" }), 201, "create orders");
      expectJson(await post("/transactions", {
        operations: [
          { op: "Create", collection: "orders", id: "o1", data: { v: 1 } },
          { op: "Enqueue", collection: "allops", data: { body: { tx: "ok" } } },
        ],
      }), 200, "tx enqueue");
      equal((await post("/transactions", {
        operations: [
          { op: "Create", collection: "orders", id: "o2", data: { v: 2 } },
          { op: "Enqueue", collection: "allops", data: { body: { tx: "rollback" } } },
          { op: "Create", collection: "orders", id: "o1", data: { v: 99 } },
        ],
      })).status, 409, "tx rollback");

      const rec1 = expectJson(await post("/queues/allops/receive", { limit: 4, visibilitySeconds: 60 }), 200, "receive 4");
      const m1 = arr(rec1["messages"], "rec1.messages").map((x, i) => obj(x, `m[${i}]`));
      ok(m1.length === 4, `expected 4 received, got ${m1.length}`);
      expectJson(await post("/queues/allops/extend", { id: str(m1[0]!["id"], "id0"), lease: str(m1[0]!["lease"], "l0"), visibilitySeconds: 90 }), 200, "extend");
      expectJson(await post("/queues/allops/retry", { id: str(m1[0]!["id"], "id0"), lease: str(m1[0]!["lease"], "l0"), delayMs: 0 }), 200, "retry no error");
      expectJson(await post("/queues/allops/ack", { id: str(m1[1]!["id"], "id1"), lease: str(m1[1]!["lease"], "l1") }), 200, "ack 1");
      expectJson(await post("/queues/allops/ack", { id: str(m1[2]!["id"], "id2"), lease: str(m1[2]!["lease"], "l2") }), 200, "ack 2");
      expectJson(await post("/queues/allops/retry", { id: str(m1[3]!["id"], "id3"), lease: str(m1[3]!["lease"], "l3"), delayMs: 0, error: "err \"q\" \\ \n" }), 200, "retry with error");

      const rec2 = expectJson(await post("/queues/allops/receive", { limit: 1, visibilitySeconds: 60 }), 200, "receive attempt 2");
      const m2 = obj(arr(rec2["messages"], "rec2.messages")[0], "m2");
      expectJson(await post("/queues/allops/retry", { id: str(m2["id"], "id"), lease: str(m2["lease"], "l"), error: "final boom" }), 200, "dead letter");
      expectJson(await post("/queues/allops/replay", { id: str(m2["id"], "id") }), 200, "replay");

      expectJson(await post("/queues/emptyq/send", { body: { e: 1 } }), 200, "emptyq send");
      const emptyRec = obj(arr(expectJson(await post("/queues/emptyq/receive", { limit: 1 }), 200, "emptyq receive")["messages"], "emptyq msgs")[0], "emptyq msg");
      expectJson(await post("/queues/emptyq/ack", { id: str(emptyRec["id"], "id"), lease: str(emptyRec["lease"], "l") }), 200, "emptyq ack");
      expectJson(await c0.delete(`${base}/queues/emptyq`, { token }), 200, "emptyq delete");

      expectJson(await post("/queues/purgeq/batch", { messages: [{ body: { p: 1 } }, { body: { p: 2 } }, { body: { p: 3 } }] }), 200, "purgeq batch");
      expectJson(await post("/queues/purgeq/purge", { state: "ready" }), 200, "purgeq purge");
      expectJson(await post("/queues/purgeq/send", { body: { p: 4 } }), 200, "purgeq send");
      expectJson(await c0.delete(`${base}/queues/purgeq?force=true`, { token }), 200, "purgeq force delete");
      expectJson(await post("/queues/purgeq/send", { body: { p: 5 } }), 200, "purgeq recreate");

      expectJson(await post("/queues/handback/batch", { messages: [
        { body: 1, group: "ordered", expiresInMs: 60000 },
        { body: 2, group: "ordered" },
        { body: 3, priority: 9, expiresInMs: 60000 },
      ] }), 200, "send grouped and priority messages");
      const leased = expectJson(await post("/queues/handback/receive", { limit: 3 }), 200, "lease the group head and priority message");
      const refs = arr(leased["messages"], "leased").map((raw) => {
        const message = obj(raw, "delivery");
        return { id: message["id"], lease: message["lease"] };
      });
      equal(expectJson(await post("/queues/handback/release", { messages: refs }), 200, "release both")["released"], 2, "released");

      const labels = { tenant: "customer-1", attempt_limit: 9, traceparent: "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01", guest_key: "order-1" };
      const importedAt = new Date().toISOString();
      const imported = [
        { id: "0199e0a0b7c070008000000000000001", state: "waiting", attempts: 0, group: `${"customer-1".padEnd(128, " ")}|${"g".repeat(128)}` },
        { id: "0199e0a0b7c070008000000000000002", state: "dead", attempts: 9, deadReason: "max_attempts" },
      ].map((m) => JSON.stringify({ type: "queueMessage", queue: "importq", body: { i: m.id }, enqueuedAt: importedAt, dueAt: importedAt, extra: labels, ...m })).join("\n");
      const importAnswer = await fetch(`${nodes[0]!.url}${base}/queues/import`, { method: "POST", headers: { authorization: `Bearer ${token}`, "content-type": "application/x-ndjson" }, body: imported });
      const importText = await importAnswer.text();
      equal(importAnswer.status, 200, `import with labels: ${importText}`);
      equal(sqliteQuery(findDatabaseFile(nodes[0]!.spec.dataDir, "qrdb.db"), "SELECT COUNT(*) FROM _ts_jobs WHERE queue='importq' AND tenant='customer-1' AND attempt_limit=9 AND guest_key='order-1' AND traceparent IS NOT NULL;"), "2", "imported labels are stored");

      await waitFor("the second server knows the database", 20_000, async () => {
        equal((await new HttpClient(nodes[1]!.url).get(`${base}/channels`, { token })).status, 200, "channels on fra-1");
      });
      const openWithTicket = (ticket: string): Promise<string> => new Promise((resolve) => {
        const socket = new WebSocket(`${nodes[1]!.url.replace("http", "ws")}${base}/channels/socket`, ["terrascale.v1", `terrascale.ticket.${ticket}`]);
        socket.onopen = () => { resolve(`open ${socket.protocol}`); socket.close(); };
        socket.onerror = () => resolve("refused");
      });
      const channelTicket = str(expectJson(await post("/channels/ticket", {}), 200, "channel ticket")["ticket"], "ticket");
      equal(await openWithTicket(`${channelTicket.slice(0, -8)}AAAAAAAA`), "refused", "a changed channel ticket");
      equal(await openWithTicket(channelTicket), "open terrascale.v1", "a channel ticket of gru-1 on fra-1");
      equal(await openWithTicket(channelTicket), "refused", "a used channel ticket");

      await waitFor("all 3 servers converge with zero dead letters", 20_000, async () => {
        const snapshots: { name: string; queues: string; jobs: string; deadLetters: number }[] = [];
        for (const n of nodes) {
          const dbFile = findDatabaseFile(n.spec.dataDir, "qrdb.db");
          equal(sqliteQuery(dbFile, "SELECT body,attempt,lease IS NULL,priority,expires IS NOT NULL FROM _ts_jobs WHERE queue='handback' ORDER BY seq;"), "1|0|1|0|1\n2|0|1|0|0\n3|0|1|9|1", "release keeps group order, priority and expiry on " + n.spec.name);
          const hasDl = sqliteQuery(dbFile, "SELECT 1 FROM sqlite_schema WHERE type='table' AND name='_ts_dead_letters';") === "1";
          const dl = hasDl ? Number(sqliteQuery(dbFile, "SELECT COUNT(*) FROM _ts_dead_letters;")) : 0;
          const queues = sqliteQuery(dbFile, "SELECT name, version, attempts, visibility, enqueued, acknowledged, deleted FROM _ts_queues ORDER BY name;");
          const jobs = sqliteQuery(dbFile, "SELECT queue, id, body, COALESCE(lane,''), attempt, dead, COALESCE(last_error,''), COALESCE(dead_reason,''), tenant, COALESCE(attempt_limit,''), COALESCE(traceparent,''), COALESCE(guest_key,''), (SELECT COUNT(*) FROM sqlite_schema WHERE name='_ts_jobs_tenant') FROM _ts_jobs ORDER BY queue, id;");
          snapshots.push({ name: n.spec.name, queues, jobs, deadLetters: dl });
        }
        for (const s of snapshots) {
          if (s.deadLetters !== 0) {
            const dbFile = findDatabaseFile(nodes.find((n) => n.spec.name === s.name)!.spec.dataDir, "qrdb.db");
            const sample = sqliteQuery(dbFile, "SELECT kind, reason, substr(payload, 1, 200) FROM _ts_dead_letters LIMIT 3;");
            throw new Error(`${s.name} has ${s.deadLetters} dead letters: ${sample}`);
          }
        }
        for (const n of nodes) {
          const drift = sqliteQuery(findDatabaseFile(n.spec.dataDir, "qrdb.db"), "SELECT q.name, q.jobs, q.dead, q.leased, COUNT(j.seq), COALESCE(SUM(j.dead),0), COALESCE(SUM(j.dead=0 AND j.lease IS NOT NULL),0) FROM _ts_queues q LEFT JOIN _ts_jobs j ON j.queue=q.name GROUP BY q.name HAVING q.jobs<>COUNT(j.seq) OR q.dead<>COALESCE(SUM(j.dead),0) OR q.leased<>COALESCE(SUM(j.dead=0 AND j.lease IS NOT NULL),0);");
          if (drift !== "") throw new Error(`${n.spec.name} keeps counts that differ from its messages (name|jobs|dead|leased|real jobs|real dead|real leased): ${drift}`);
        }
        const ref = snapshots[0]!;
        for (const s of snapshots.slice(1)) {
          if (s.queues !== ref.queues) throw new Error(`${s.name} queues differ:\n${s.queues}\nvs\n${ref.queues}`);
          if (s.jobs !== ref.jobs) throw new Error(`${s.name} jobs differ (len ${s.jobs.length} vs ${ref.jobs.length})`);
        }
      }, 250);
    } finally {
      await Promise.all(nodes.map((n) => n.stop()));
      for (const b of brokers) b.kill("SIGKILL");
      await reservation.release();
      fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
  });
}
