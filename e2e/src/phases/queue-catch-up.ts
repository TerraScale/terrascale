import type { ChildProcess } from "node:child_process";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, obj, ok, str } from "../assert.ts";
import { ClusterNode, type NodeSpec } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { PLATFORM_OWNER_EMAIL, reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { createTenant } from "../tenant.ts";
import { findDatabaseFile, sqliteQuery, startNatsCluster, waitFor } from "./queue-replication.ts";

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

const places = [["gru-1", "gru"], ["fra-1", "fra"], ["sjc-1", "sjc"]] as const;
const databases = ["qnear", "qaway"] as const;

const queueRows = "SELECT name, version, attempts, visibility, enqueued, acknowledged, deleted, jobs, dead, leased FROM _ts_queues ORDER BY name;";
const jobRows = "SELECT queue, id, body, created, due, COALESCE(lane,''), attempt, COALESCE(lease,''), dead, COALESCE(last_error,''), COALESCE(dead_reason,''), tenant, COALESCE(attempt_limit,'') FROM _ts_jobs ORDER BY queue, id;";
const keyRows = "SELECT queue, token, id, expires FROM _ts_job_keys ORDER BY queue, token;";
const documentRows = "SELECT id FROM col_o ORDER BY id;";

export async function queueCatchUpPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-queue-catch-up-"));
  const reservation = await reservePorts(15);
  const nodes: ClusterNode[] = [];
  let brokers: ChildProcess[] = [];
  try {
    brokers = await startNatsCluster(root, reservation.ports.slice(0, 9));
    await runQueueCatchUp(root, reservation.ports, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    for (const broker of brokers) broker.kill("SIGKILL");
    await reservation.release();
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runQueueCatchUp(root: string, ports: readonly number[], nodes: ClusterNode[], step: Step): Promise<void> {
  const port = (index: number): number => {
    const found = ports[index];
    ok(found !== undefined, `reserved port ${index}`);
    return found;
  };
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify(places.map(([nodeId, region], i) => ({ nodeId, region, host: "127.0.0.1", internalHttpPort: port(10 + i * 2) }))));
  const mailDir = path.join(root, "mail");
  fs.mkdirSync(mailDir);
  const shared = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: randomBytes(24).toString("hex"),
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_OIDC_ISSUER: "http://queue-catch-up.test",
    TS_PLATFORM_OWNER_EMAIL: PLATFORM_OWNER_EMAIL,
    TS_SMTP_CAPTURE_DIR: mailDir,
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_NATS_REPLICAS: "3",
    TS_NATS_URL: JSON.stringify({ gru: `nats://127.0.0.1:${port(0)}`, fra: `nats://127.0.0.1:${port(3)}`, sjc: `nats://127.0.0.1:${port(6)}` }),
    TS_PLATFORM_SPLIT: "true",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
    TS_OPLOG_RETENTION_SECONDS: "2",
    TS_OPLOG_PEER_HOLD_BOUND_SECONDS: "4",
    TS_OPLOG_COMPACTION_INTERVAL_SECONDS: "1",
    TS_REPLICATION_STALLED_AFTER_SECONDS: "3",
  };
  const specOf = (index: number, extra: Readonly<Record<string, string>> = {}): NodeSpec => {
    const place = places[index];
    ok(place !== undefined, `place ${index}`);
    const [name, region] = place;
    const dataDir = path.join(root, name);
    fs.mkdirSync(dataDir, { recursive: true });
    return {
      name,
      region,
      port: port(9 + index * 2),
      internalPort: port(10 + index * 2),
      dataDir,
      env: { ...shared, TS_INTERNAL_PORT: String(port(10 + index * 2)), ...extra },
    };
  };
  const make = (index: number, extra?: Readonly<Record<string, string>>): ClusterNode => {
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), specOf(index, extra));
    nodes[index] = node;
    return node;
  };
  const start = async (...indexes: readonly number[]): Promise<void> => {
    for (const index of indexes) node(index).start();
    await Promise.all(indexes.map((index) => node(index).waitReady(startLimitMs)));
  };
  const node = (index: number): ClusterNode => {
    const found = nodes[index];
    ok(found !== undefined, `server ${index}`);
    return found;
  };
  const rows = (index: number, database: string, sql: string): string => sqliteQuery(findDatabaseFile(node(index).spec.dataDir, `_${database}.db`), sql);
  const http = places.map((_, i) => new HttpClient(`http://127.0.0.1:${port(9 + i * 2)}`));
  const at = (index: number): HttpClient => {
    const found = http[index];
    ok(found !== undefined, `client ${index}`);
    return found;
  };

  let token = "";
  const oldChanges: Record<string, unknown>[] = [];
  const movedChanges: Record<string, unknown>[] = [];
  const keepChanges = (owner: number, database: string): void => {
    const kept = owner === 0 ? oldChanges : movedChanges;
    const found = JSON.parse(rows(owner, database, "SELECT json_group_array(json_object('seq', seq, 'opId', op_id, 'originNode', origin_node, 'hlc', hlc, 'kind', kind, 'collection', collection, 'docId', doc_id, 'payload', payload, 'createdAt', created_at)) FROM _ts_oplog WHERE kind = 'queue_change';")) as Record<string, unknown>[];
    kept.push(...found.filter((change) => !kept.some((known) => known["opId"] === change["opId"])));
  };
  const post = async (index: number, database: string, route: string, body: unknown, status = 200): Promise<Record<string, unknown>> => {
    let answer = await at(index).post(`/databases/${database}${route}`, body, { token });
    for (const deadline = Date.now() + 20_000; answer.status === 503 && Date.now() < deadline; answer = await at(index).post(`/databases/${database}${route}`, body, { token })) {
      await delay(150);
    }
    return expectJson(answer, status, `${route} of ${database} on ${node(index).spec.name}`);
  };
  const write = (index: number, database: string, id: string) => post(index, database, "/collections/o/documents", { id }, 201);
  const receive = async (index: number, database: string, queue: string, limit: number) =>
    arr((await post(index, database, `/queues/${queue}/receive`, { limit, visibilitySeconds: 600 }))["messages"], "messages").map((message, i) => obj(message, `message ${i}`));
  const same = async (label: string): Promise<void> => {
    await waitFor(label, 40_000, async () => {
      for (const database of databases) {
        for (const sql of [documentRows, queueRows, jobRows, keyRows]) {
          const wanted = rows(0, database, sql);
          for (const index of [1, 2]) {
            const found = rows(index, database, sql);
            if (found !== wanted) {
              throw new Error(`${database} differs on ${node(index).spec.name}: ${found.slice(0, 400)} instead of ${wanted.slice(0, 400)}`);
            }
          }
        }
        for (const index of [0, 1, 2]) {
          equal(rows(index, database, "SELECT (SELECT COUNT(*) FROM _ts_deferred_ops) + (SELECT COUNT(*) FROM _ts_dead_letters);"), "0", `changes of ${database} left aside on ${node(index).spec.name}`);
        }
      }
    });
  };
  const forgotten = (database: string, reader = 1): Promise<void> =>
    waitFor(`gru-1 no longer keeps the queue changes of ${database} for ${node(reader).spec.name}`, 40_000, async () => {
      const floor = Number(rows(0, database, "SELECT COALESCE((SELECT value FROM _ts_meta WHERE key = 'queue_oplog_compacted_through'), 0);"));
      const cursor = Number(rows(reader, database, "SELECT COALESCE((SELECT last_seq FROM _ts_peer_cursors WHERE peer_node = 'gru-1'), 0);"));
      ok(floor > cursor, `log kept from ${floor}, ${node(reader).spec.name} read up to ${cursor}`);
    });

  await step("queue catch-up: two databases, one queue served by gru-1 and one by fra-1", async () => {
    for (const index of [0, 1, 2]) make(index);
    await start(0, 1, 2);
    const tenant = await createTenant(at(0), "catchup", databases[0], true);
    token = tenant.key;
    expectJson(await at(0).post(`/projects/${tenant.projectId}/databases`, { name: databases[1], regions: ["gru", "fra", "sjc"] }, { token: tenant.userToken }), 201, "second database");
    for (const [owner, database] of databases.entries()) {
      await post(owner, database, "/collections", { name: "o", mode: "Schemaless" }, 201);
      await write(owner, database, "before");
      await post(owner, database, "/queues/q/send", { body: { n: "before-0" } });
      keepChanges(owner, database);
      await post(owner, database, "/queues/q/send", { body: { n: "before-1" }, group: "g", deduplicationId: "before" });
      keepChanges(owner, database);
      await post(owner, database, "/queues/q/send", { body: { n: "labeled" }, tenant: "tenant-1", delayMs: 3_600_000 });
      keepChanges(owner, database);
      await post(owner, database, "/queues/gone/send", { body: { n: "gone" } });
      keepChanges(owner, database);
      const direct = await at(owner).get(`/databases/${database}/queues/q`, { token, headers: { "x-terrascale-queue-hop": "1" } });
      expectStatus(direct, 200, `${node(owner).spec.name} serves the queue of ${database}`);
    }
    await same("all servers equal at the start");
    const key = path.basename(findDatabaseFile(node(0).spec.dataDir, `_${databases[0]}.db`), ".db");
    const snapshot = await fetch(`http://127.0.0.1:${port(10)}/internal/replication/snapshot/${key}?scope=queues`, {
      headers: { "x-terrascale-peer-secret": shared.TS_PEER_SECRET, "x-terrascale-peer-node": "fra-1", "x-terrascale-platform-layout": "split", "accept-encoding": "identity" },
    });
    if (snapshot.status !== 200) throw new Error(`queue snapshot returned ${snapshot.status} ${await snapshot.text()}`);
    const copy = path.join(root, "queues.snapshot");
    fs.writeFileSync(copy, new Uint8Array(await snapshot.arrayBuffer()));
    equal(sqliteQuery(copy, "SELECT COUNT(*) FROM sqlite_schema WHERE name='col_o';"), "0", "queue catch-up leaves documents out");
    equal(sqliteQuery(copy, jobRows), rows(0, databases[0], jobRows), "queue snapshot keeps the jobs");
    ok(oldChanges.length >= 4, "the first queue changes");
  });

  await step("queue catch-up: a server that was away longer than the change log is kept gets documents and queues, and keeps what only it had", async () => {
    await Promise.all([node(0).stop(), node(2).stop()]);
    for (const database of databases) {
      await write(1, database, "own");
    }
    await post(1, databases[1], "/queues/q/send", { body: { n: "own" } });
    const alone = rows(1, databases[1], "SELECT json_object('opId', op_id, 'originNode', origin_node, 'hlc', CAST(hlc AS TEXT), 'kind', kind, 'collection', collection, 'docId', doc_id, 'payload', payload, 'createdAt', created_at) FROM _ts_oplog WHERE origin_node = 'fra-1' AND doc_id = 'own';");
    const ownAt = rows(1, databases[1], "SELECT MAX(hlc) FROM _ts_oplog WHERE origin_node = 'fra-1' AND kind = 'queue_change';");
    await node(1).stop();
    await start(0, 2);
    for (const database of databases) {
      await write(0, database, "away-0");
    }
    const [near] = databases;
    const [first] = await receive(0, near, "q", 1);
    ok(first !== undefined, "a message to acknowledge");
    await post(0, near, "/queues/q/ack", { id: str(first["id"], "id"), lease: str(first["lease"], "lease") });
    await post(0, near, "/queues/q/send", { body: { n: "away-0" }, group: "g" });
    await post(0, near, "/queues/q/send", { body: { n: "away-1" }, delayMs: 3_600_000 });
    await post(0, near, "/queues/q/send", { body: { n: "away-2" }, deduplicationId: "away" });
    await receive(0, near, "q", 1);
    await post(0, near, "/queues/born/send", { body: { n: "born" } });
    expectStatus(await at(0).delete(`/databases/${near}/queues/gone?force=true`, { token }), 200, "delete a queue");
    for (let i = 0; i < 12; i++) {
      for (const database of databases) {
        await write(0, database, `later-${i}`);
      }
      await delay(500);
    }
    await forgotten(databases[0]);
    for (const n of ["other-0", "other-1"]) {
      await post(0, databases[1], "/queues/q/send", { body: { n } });
    }
    await waitFor("sjc-1 has both messages of the new owner", 20_000, async () => {
      equal(rows(2, databases[1], "SELECT version FROM _ts_queues WHERE name = 'q';"), rows(0, databases[1], "SELECT version FROM _ts_queues WHERE name = 'q';"), "version of the queue");
    });
    await node(2).stop();
    await post(0, databases[1], "/queues/q/send", { body: { n: "other-2" } });
    await node(0).stop();
    await start(0);
    let turn = 0;
    await waitFor("gru-1 has cleaned the records of the time when fra-1 was alone", 40_000, async () => {
      await write(0, databases[1], `clean-${turn}`);
      await at(0).send("PATCH", `/databases/${databases[1]}/collections/o/documents/clean-0`, { token, json: { turn: turn++ } });
      ok(BigInt(rows(0, databases[1], "SELECT COALESCE((SELECT value FROM _ts_meta WHERE key = 'bookmarks_pruned_below'), '0');")) > BigInt(ownAt), "records kept");
    });
    await forgotten(databases[1], 2);
    const newer = { ...(JSON.parse(alone) as Record<string, unknown>), seq: 1_000, opId: `newer-${randomBytes(12).toString("hex")}`, hlc: "#newer#" };
    const pushed = JSON.stringify({ sourceNode: "fra-1", databaseKey: path.basename(findDatabaseFile(node(0).spec.dataDir, `_${databases[1]}.db`), ".db"), entries: [newer], restoreEpoch: 0 }).replace('"#newer#"', String(BigInt(Date.now()) << 16n));
    const peer = { "x-terrascale-peer-secret": shared.TS_PEER_SECRET, "x-terrascale-peer-node": "fra-1" };
    equal(expectJson(await new HttpClient(`http://127.0.0.1:${port(10)}`).send("POST", "/internal/replication/push", { headers: peer, body: pushed, contentType: "application/json" }), 200, "a newer change of fra-1 arrives first")["applied"], 1, "the newer change is applied");
    await start(2);
    await waitFor("sjc-1 copied the queue from gru-1", 40_000, async () => {
      equal(rows(2, databases[1], "SELECT version FROM _ts_queues WHERE name = 'q';"), rows(0, databases[1], "SELECT version FROM _ts_queues WHERE name = 'q';"), "version of the queue");
      ok(rows(2, databases[1], "SELECT COUNT(*) FROM _ts_queue_copied WHERE queue = 'q';") !== "0", "the queue was copied, not read from the log");
    });
    await start(1);
    await same("all servers equal after the absence");
    equal(rows(1, databases[0], "SELECT json_extract(body, '$.n') FROM _ts_jobs WHERE tenant = 'tenant-1';"), "labeled", "a copied queue keeps the tenant of its messages");
    for (const database of databases) {
      const documents = rows(1, database, documentRows).split("\n");
      for (const id of ["before", "own", "away-0", "later-0", "later-11"]) {
        ok(documents.includes(id), `document ${id} of ${database} on fra-1`);
      }
      const answer = await at(1).get(`/databases/${database}/collections/o/documents`, { token });
      equal(answer.headers.get("x-terrascale-replication-status"), null, `fra-1 is no longer behind on ${database}`);
    }
    const file = path.basename(findDatabaseFile(node(0).spec.dataDir, `_${databases[0]}.db`), ".db");
    const known = [0, 1, 2].map((index) => rows(index, databases[0], jobRows) + rows(index, databases[0], queueRows));
    for (const index of [0, 1, 2]) {
      const source = places[(index + 1) % 3]?.[0];
      ok(source !== undefined, "a server that sends old changes again");
      const again = await fetch(`http://127.0.0.1:${port(10 + index * 2)}/internal/replication/push`, {
        method: "POST",
        headers: { "content-type": "application/json", "x-terrascale-peer-secret": shared.TS_PEER_SECRET, "x-terrascale-peer-node": source, "x-terrascale-platform-layout": "split" },
        body: JSON.stringify({ sourceNode: source, databaseKey: file, entries: oldChanges }),
      });
      equal(again.status, 200, `old changes sent again: ${await again.text()}`);
      equal(rows(index, databases[0], jobRows) + rows(index, databases[0], queueRows), known[index], `finished messages stay finished on ${node(index).spec.name}`);
    }
    const names = (messages: readonly Record<string, unknown>[]): string[] => messages.map((message) => str(obj(message["body"], "body")["n"], "n")).sort();
    const taken = await receive(2, databases[1], "q", 10);
    equal(names(taken), ["before-0", "before-1", "other-0", "other-1", "other-2", "own"], "every message of the queue of fra-1 once, also the one that only fra-1 had");
    equal(names(await receive(1, databases[1], "q", 10)), [], "no message of the queue of fra-1 twice");
    const done = taken.find((message) => str(obj(message["body"], "body")["n"], "n") === "before-0");
    ok(done !== undefined && movedChanges.length >= 1, "the first message of the queue that moved from fra-1");
    await post(2, databases[1], "/queues/q/ack", { id: str(done["id"], "id"), lease: str(done["lease"], "lease") });
    await same("all servers equal after the message is finished");
    const movedFile = path.basename(findDatabaseFile(node(0).spec.dataDir, `_${databases[1]}.db`), ".db");
    for (const index of [0, 1, 2]) {
      const from = str(places[(index + 1) % 3]?.[0], "a server that hands an old change back");
      const again = await new HttpClient(`http://127.0.0.1:${port(10 + index * 2)}`).send("POST", "/internal/replication/push", { headers: { "x-terrascale-peer-secret": shared.TS_PEER_SECRET, "x-terrascale-peer-node": from }, body: JSON.stringify({ sourceNode: from, databaseKey: movedFile, entries: movedChanges.slice(0, 1), restoreEpoch: 0 }), contentType: "application/json" });
      expectStatus(again, 200, "an old change of the first owner comes back");
      equal(rows(index, databases[1], `SELECT COUNT(*) FROM _ts_jobs WHERE id = '${str(done["id"], "id")}';`), "0", `a finished message stays finished on ${node(index).spec.name} after its queue moved`);
    }
    const rest = names(await receive(1, near, "q", 10));
    equal(new Set(rest).size, rest.length, "no message of the queue of gru-1 twice");
    ok(!rest.includes("away-1"), "a delayed message stays delayed");
    equal(names(await receive(1, near, "born", 10)), ["born"], "a queue that began during the absence");
    equal((await post(1, near, "/queues/q/send", { body: { n: "again" }, deduplicationId: "away" }))["duplicate"], true, "a message sent twice is still known");
    await post(1, databases[1], "/queues/q/send", { body: { n: "next" } });
    await write(1, near, "next");
    await same("all servers equal after new writes");
  });

  await step("queue catch-up: a server that cannot catch up says so and does it as soon as it can", async () => {
    await waitFor("fra-1 has read the change logs of the other servers to their end", 20_000, async () => {
      for (const database of databases) {
        for (const index of [0, 2]) {
          const end = Number(rows(index, database, "SELECT COALESCE((SELECT seq FROM sqlite_sequence WHERE name = '_ts_oplog'), 0);"));
          const read = Number(rows(1, database, `SELECT COALESCE((SELECT last_seq FROM _ts_peer_cursors WHERE peer_node = '${node(index).spec.name}'), 0);`));
          ok(read >= end, `${database}: read up to ${read} of ${end} on ${node(index).spec.name}`);
        }
      }
    });
    await node(1).stop();
    for (let i = 0; i < 4; i++) {
      await post(0, databases[0], "/queues/q/send", { body: { n: `late-${i}` } });
      await write(0, databases[0], `late-${i}`);
    }
    for (let i = 0; i < 12; i++) {
      await write(0, databases[0], `last-${i}`);
      await delay(500);
    }
    await forgotten(databases[0]);
    const small = make(1, { TS_REPLICATION_MAX_SNAPSHOT_BYTES: "4096" });
    await start(1);
    await waitFor("fra-1 counts the database that does not catch up", 60_000, async () => {
      equal(expectJson(await at(1).get("/ready"), 200, "ready")["stalledDatabases"], 1, "stalled databases");
    });
    const ready = await at(1).get("/ready");
    equal(expectJson(ready, 200, "ready")["limited"], false, "one database does not limit the server");
    ok(!ready.text.includes(databases[0]), "the public answer names no database");
    const said = small.logs.dump();
    ok(/"LogLevel":"Error"[^\n]*its queues could not be copied/.test(said), "the log says why");
    await waitFor("the log says that it lasts", 20_000, async () => {
      ok(/"LogLevel":"Error"[^\n]*has not caught up for more than/.test(small.logs.dump()), "not in the log yet");
    });
    await small.stop();
    make(1);
    await start(1);
    await same("all servers equal once the copy is possible");
    equal(expectJson(await at(1).get("/ready"), 200, "ready")["stalledDatabases"], 0, "no database is stalled any more");
  });

  await step("queue catch-up: an acknowledgement that arrives before its message, from another server, finishes the message", async () => {
    const [near] = databases;
    const databaseKey = path.basename(findDatabaseFile(node(0).spec.dataDir, `_${near}.db`), ".db");
    const now = Date.now();
    const change = (originNode: string, version: number, at: number, body: Record<string, unknown>): string =>
      JSON.stringify({
        seq: 1,
        opId: `early-${at}-${randomBytes(8).toString("hex")}`,
        originNode,
        hlc: `#${(BigInt(now) << 16n) + BigInt(at)}#`,
        kind: "queue_change",
        collection: "ts_queues",
        payload: JSON.stringify({ settings: { name: "early", version, attempts: 5, visibility: 30, enqueued: 0, acknowledged: 0 }, timestamp: Date.now(), changes: [{ due: 0, ...body }] }),
        createdAt: new Date().toISOString(),
      }).replace(/"#(\d+)#"/, "$1");
    const entries = [
      change("fra-1", 1, 2, { id: "stays", insert: true, body: { n: "stays" } }),
      change("fra-1", 2, 3, { id: "finished", remove: true, ack: true }),
      change("sjc-1", 1, 1, { id: "finished", insert: true, body: { n: "finished" } }),
      change("fra-1", 2, 4, { id: "same-version", insert: true, body: { n: "same-version" } }),
    ];
    for (const entry of entries) {
      const pushed = await new HttpClient(`http://127.0.0.1:${port(10)}`).send("POST", "/internal/replication/push", {
        headers: { "x-terrascale-peer-secret": shared.TS_PEER_SECRET, "x-terrascale-peer-node": "fra-1", "x-terrascale-platform-layout": "split" },
        body: `{"sourceNode":"fra-1","databaseKey":"${databaseKey}","entries":[${entry}]}`,
        contentType: "application/json",
      });
      equal(expectJson(pushed, 200, "a change of the queue")["applied"], 1, "the change is applied");
    }
    equal(rows(0, near, "SELECT id FROM _ts_jobs WHERE queue = 'early' ORDER BY id;"), "same-version\nstays", "messages of the queue on gru-1, also the second change that fra-1 made with the same version");
  });
}
