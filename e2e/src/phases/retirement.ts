import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function retirementPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-retire-e2e-"));
  const nodes: ClusterNode[] = [];
  try {
    await runRetirement(root, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runRetirement(root: string, nodes: ClusterNode[], step: Step): Promise<void> {
  const binary = resolveServerBinary();
  const dotnetRoot = resolveDotnetRoot();
  const mailDir = path.join(root, "mail");
  fs.mkdirSync(mailDir, { recursive: true });
  const writeSecret = (name: string, value: string): string => {
    const file = path.join(root, name);
    fs.writeFileSync(file, `${value}\n`, { mode: 0o600 });
    return file;
  };
  const peerSecret = `retire-peer-${randomBytes(24).toString("hex")}`;
  const [pKeep, iKeep, pRetire, iRetire] = (await reservePorts(4)).ports;
  ok(pKeep !== undefined && iKeep !== undefined && pRetire !== undefined && iRetire !== undefined, "four reserved ports");
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify([
    { nodeId: "gru-1", region: "gru", host: "127.0.0.1", internalHttpPort: iKeep },
    { nodeId: "gru-2", region: "gru", host: "127.0.0.1", internalHttpPort: iRetire },
  ]));
  const sharedEnv = {
    TS_MASTER_KEY_FILE: writeSecret("master_key", `retire-master-${randomBytes(24).toString("hex")}`),
    TS_PEER_SECRET_FILE: writeSecret("peer_secret", peerSecret),
    TS_REPLICATION_INTERVAL_MS: "250",
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_OIDC_ISSUER: "http://retire-cluster.test",
    TS_SMTP_CAPTURE_DIR: mailDir,
    TS_PLATFORM_SPLIT: "true",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_S3_LOCAL_DIR: path.join(root, "s3"),
    TS_TIERED_ENABLED: "true",
    TS_TIERED_SCAN_INTERVAL_SECONDS: "1",
    TS_TIERED_DEPARTED_GRACE_SECONDS: "1",
    TS_OPLOG_RETENTION_SECONDS: "1",
    TS_OPLOG_PEER_HOLD_BOUND_SECONDS: "1",
    TS_OPLOG_COMPACTION_INTERVAL_SECONDS: "1",
  };
  const makeNode = (name: string, port: number, internalPort: number): ClusterNode => {
    const dataDir = path.join(root, `${name}-data`);
    fs.mkdirSync(dataDir, { recursive: true });
    const node = new ClusterNode(binary, dotnetRoot, { name, region: "gru", port, internalPort, dataDir, env: { ...sharedEnv, TS_INTERNAL_PORT: String(internalPort) } });
    nodes.push(node);
    return node;
  };
  const keeper = makeNode("gru-1", pKeep, iKeep);
  const retiring = makeNode("gru-2", pRetire, iRetire);
  const keep = new HttpClient(keeper.url);
  const leave = new HttpClient(retiring.url);
  const leaveInternal = new HttpClient(str(retiring.internalUrl, "gru-2 internal"));
  const agent = { "x-terrascale-peer-secret": peerSecret, "x-terrascale-peer-node": "gru-2" };

  await step("boot two gru nodes that share every database", async () => {
    keeper.start();
    retiring.start();
    await Promise.all([keeper.waitReady(startLimitMs), retiring.waitReady(startLimitMs)]);
  });

  let token = "";
  let projectId = "";
  let dbBase = "";
  let coldPrefix = "";
  let archiveKey = "";

  await step("a deleted document leaves the change log of every node, and its deletion stays", async () => {
    const email = `retire-${randomBytes(4).toString("hex")}@example.com`;
    token = str(expectJson(await leave.post("/auth/register", { email, password: "correct-horse-battery-staple", name: "Retire" }), 201, "register on gru-2")["token"], "token");
    const mail = await waitForMail(mailDir, email, "Verify", new Set<string>(), 15_000);
    expectStatus(await leave.post("/auth/verify-email", { token: linkToken(mail, "/verify-email") }, { token }), 200, "verify on gru-2");
    projectId = str(expectJson(await leave.post("/projects", { name: "retire" }, { token }), 201, "project on gru-2")["id"], "project id");
    dbBase = `/projects/${projectId}/databases/main`;
    equal(expectJson(await leave.post(`/projects/${projectId}/databases`, { name: "main" }, { token }), 201, "main on gru-2")["regions"], ["gru"], "main lives in gru");
    expectJson(await leave.post(`${dbBase}/collections`, { name: "orders", mode: "Schemaless" }, { token }), 201, "orders on gru-2");
    const orders = `${dbBase}/collections/orders/documents`;
    expectJson(await leave.post(orders, { id: "gone", total: 7 }, { token }), 201, "short-lived write on gru-2");
    expectJson(await leave.delete(`${orders}/gone`, { token }), 200, "delete on gru-2");
    expectJson(await leave.post(orders, { id: "kept", total: 42 }, { token }), 201, "write on gru-2");
    const logged = (node: ClusterNode): string[] => {
      const [file] = fs.globSync(`**/p_${projectId}_main.*`, { cwd: node.spec.dataDir }).filter((name) => !/-(wal|shm)$/.test(name));
      if (file === undefined) return [];
      const db = new DatabaseSync(path.join(node.spec.dataDir, file), { readOnly: true });
      try {
        return db.prepare("SELECT doc_id || ':' || kind AS entry FROM _ts_oplog WHERE doc_id IS NOT NULL ORDER BY seq").all().map((row) => String(row["entry"]));
      } finally {
        db.close();
      }
    };
    const settled = ["gone:doc_delete", "kept:doc_insert"];
    for (const node of [retiring, keeper]) {
      await eventually(() => JSON.stringify(logged(node)) === JSON.stringify(settled), 20_000, () => `${node.spec.name} log is ${JSON.stringify(logged(node))}`);
    }
    for (const node of [leave, keep]) {
      expectStatus(await node.get(`${orders}/gone`, { token }), 404, "the deleted document stays deleted");
      expectJson(await node.get(`${orders}/kept`, { token }), 200, "the live document stays");
    }
  });

  await step("an insert that arrives again after its delete was cleaned up leaves the change log too", async () => {
    const orders = `${dbBase}/collections/orders/documents`;
    const databaseKey = `p_${projectId}_main`;
    const asKeeper = { ...agent, "x-terrascale-peer-node": "gru-1" };
    const logOf = (node: ClusterNode): { readonly docs: string[]; readonly last: number } => {
      const [file] = fs.globSync(`**/${databaseKey}.*`, { cwd: node.spec.dataDir }).filter((name) => !/-(wal|shm)$/.test(name));
      ok(file !== undefined, `the file of main on ${node.spec.name}`);
      const db = new DatabaseSync(path.join(node.spec.dataDir, file), { readOnly: true });
      try {
        const rows = db.prepare("SELECT seq, doc_id AS doc, kind FROM _ts_oplog ORDER BY seq").all();
        return { docs: rows.filter((row) => row["doc"] !== null).map((row) => `${String(row["doc"])}:${String(row["kind"])}`), last: Number(rows.at(-1)?.["seq"]) };
      } finally {
        db.close();
      }
    };
    expectJson(await leave.post(orders, { id: "late", total: 9 }, { token }), 201, "short-lived write on gru-2");
    const pulled = expectJson(await leaveInternal.get(`/internal/replication/pull?db=${databaseKey}&since=0`, { headers: asKeeper }), 200, "log of gru-2");
    const insert = arr(pulled["entries"], "entries").map((entry) => obj(entry, "entry")).find((entry) => entry["docId"] === "late");
    ok(insert !== undefined, "the insert in the log of gru-2");
    expectJson(await leave.delete(`${orders}/late`, { token }), 200, "delete on gru-2");
    expectJson(await leave.post(orders, { id: "stays", total: 43 }, { token }), 201, "write on gru-2");
    const settled = ["gone:doc_delete", "kept:doc_insert", "late:doc_delete", "stays:doc_insert"];
    const settles = async (label: string): Promise<void> => {
      for (const node of [retiring, keeper]) {
        await eventually(() => JSON.stringify(logOf(node).docs) === JSON.stringify(settled), 20_000, () => `${label}: ${node.spec.name} log is ${JSON.stringify(logOf(node).docs)}`);
      }
    };
    await settles("before the insert arrives again");
    const before = logOf(retiring).last;
    const pushed = await leaveInternal.post("/internal/replication/push", { sourceNode: "gru-1", databaseKey, entries: [insert], restoreEpoch: 0 }, { headers: asKeeper });
    equal(expectJson(pushed, 200, "the insert arrives again")["superseded"], 1, "the insert is older than the delete");
    await settles("after the insert arrived again");
    ok(logOf(retiring).last > before, "the numbering of the log never goes back");
    expectJson(await leave.post(orders, { id: "next", total: 44 }, { token }), 201, "the next write on gru-2");
    await eventually(async () => (await keep.get(`${orders}/next`, { token })).status === 200, 20_000, () => "gru-1 never received the next write");
    for (const node of [leave, keep]) {
      expectStatus(await node.get(`${orders}/late`, { token }), 404, "the deleted document stays deleted");
      expectJson(await node.get(`${orders}/stays`, { token }), 200, "the live document stays");
    }
  });

  await step("a retiring node that is killed before its handover is complete starts again, stays sealed and hands over what only it had", async () => {
    const orders = `${dbBase}/collections/orders/documents`;
    const only = `/projects/${projectId}/buckets/only`;
    expectJson(await leave.post(`/projects/${projectId}/buckets`, { name: "only" }, { token }), 201, "bucket on gru-2");
    await eventually(async () => (await keep.get(`${only}/objects`, { token })).status === 200, 20_000, () => "gru-1 never received the bucket");
    await keeper.stop();
    expectJson(await leave.post(orders, { id: "only-here", total: 45 }, { token }), 201, "a write that only gru-2 has");
    expectJson(await leave.send("PUT", `${only}/objects/here.txt`, { token, body: "only here" }), 200, "an upload that only gru-2 has");
    const complete = async (): Promise<boolean> => expectJson(await leaveInternal.get("/internal/replication/handoff", { headers: agent }), 200, "handoff")["complete"] === true;
    const sealed = expectJson(await leaveInternal.post("/internal/replication/retire", {}, { headers: agent }), 200, "retire gru-2")["sealedAt"];
    const staysSealed = async (label: string): Promise<void> => {
      let answer = "no answer";
      await eventually(async () => {
        if (retiring.exited !== undefined) throw new Error(`${label}: gru-2 ended with code ${retiring.exited.code}\n${retiring.logs.dump()}`);
        const ready = await leave.get("/ready").catch(() => undefined);
        answer = ready === undefined ? "no answer" : `${ready.status} ${ready.text}`;
        return ready?.status === 503 && obj(ready.body, "ready body")["code"] === "retiring";
      }, startLimitMs, () => `${label}: /ready of gru-2 is ${answer}`);
      const refused = await leave.post(orders, { id: "refused-after-start", total: 1 }, { token });
      equal([refused.status, obj(refused.body, "refused body")["code"]], [503, "node_retiring"], `${label}: gru-2 takes no writes`);
      expectJson(await leave.get(`${orders}/only-here`, { token }), 200, `${label}: gru-2 still answers reads`);
      equal(expectJson(await leaveInternal.post("/internal/replication/retire", {}, { headers: agent }), 200, "retire again")["sealedAt"], sealed, `${label}: the same retirement goes on`);
    };
    equal(await complete(), false, "nobody else has the data yet");
    await retiring.kill();
    retiring.start();
    await staysSealed("after a kill");
    equal(await complete(), false, "nobody else has the data after the start");
    await retiring.stop();
    retiring.start();
    await staysSealed("after a stop");
    keeper.start();
    await keeper.waitReady(startLimitMs);
    await eventually(complete, 45_000, () => `the handover never ends\n${retiring.logs.dump()}`);
    await retiring.stop();
    equal(obj(expectJson(await keep.get(`${orders}/only-here`, { token }), 200, "the write on gru-1")["data"], "data")["total"], 45, "the write that only gru-2 had is on gru-1");
    equal((await keep.get(`${only}/objects/here.txt`, { token })).text, "only here", "the upload that only gru-2 had is on gru-1");
    expectStatus(await keep.get(`${orders}/refused-after-start`, { token }), 404, "the refused write never happened");
    retiring.start();
    await staysSealed("after the handover");
    equal(expectJson(await leaveInternal.delete("/internal/replication/retire", { headers: agent }), 200, "cancel")["sealed"], false, "the retirement is cancelled");
    await retiring.waitReady(startLimitMs);
    expectJson(await leave.post(orders, { id: "open-again", total: 46 }, { token }), 201, "gru-2 takes writes after the cancellation");
    await eventually(async () => (await keep.get(`${orders}/open-again`, { token })).status === 200, 20_000, () => "gru-1 never received the write after the cancellation");
  });

  await step("a retired node refuses writes, hands every database off, and its data is served after it stops", async () => {
    expectJson(await leave.post(`/projects/${projectId}/databases`, { name: "archive" }, { token }), 201, "archive on gru-2");
    expectJson(await leave.post(`/projects/${projectId}/databases/archive/collections`, { name: "old", mode: "Schemaless" }, { token }), 201, "collection in archive");
    expectJson(await leave.post(`/projects/${projectId}/databases/archive/collections/old/documents`, { id: "a1", note: "cold" }, { token }), 201, "write in archive");
    await eventually(async () => (await keep.get(`/projects/${projectId}/databases/archive/collections/old/documents/a1`, { token })).status === 200, 20_000, () => "gru-1 never received archive");
    const evicted = await leave.post(`/projects/${projectId}/databases/archive/evict`, {}, { token });
    const coldKey = str(expectJson(evicted, 200, "evict archive on gru-2")["s3Key"], "cold key");
    archiveKey = `p_${projectId}_archive`;
    ok(coldKey.startsWith(`dbs/gru-2/${archiveKey}/`), "the cold copy belongs to gru-2");
    const [stored] = fs.globSync(`**/${coldKey}`, { cwd: path.join(root, "s3") });
    ok(stored !== undefined, "the cold copy is stored");
    coldPrefix = path.join(root, "s3", stored.slice(0, stored.length - coldKey.length), "dbs/gru-2");
    const bucket = `/projects/${projectId}/buckets/kept`;
    const payload = randomBytes(32 * 1024);
    expectJson(await leave.post(`/projects/${projectId}/buckets`, { name: "kept" }, { token }), 201, "bucket on gru-2");
    expectJson(await leave.send("PUT", `${bucket}/objects/a.bin`, { token, body: payload }), 200, "upload on gru-2");

    expectStatus(await leave.post("/internal/replication/retire", {}, { headers: agent }), 404, "public port hides retire");
    expectStatus(await leaveInternal.post("/internal/replication/retire", {}), 401, "retire needs the peer secret");
    const sealed = expectJson(await leaveInternal.post("/internal/replication/retire", {}, { headers: agent }), 200, "retire gru-2");
    ok(sealed["sealed"] === true && num(sealed["sealedAt"], "sealedAt") > 0, "gru-2 sealed its local writes");
    equal(expectJson(await leaveInternal.post("/internal/replication/retire", {}, { headers: agent }), 200, "retire again")["sealedAt"], sealed["sealedAt"], "retire is idempotent");
    ok(fs.existsSync(path.join(retiring.spec.dataDir, "local-writes.sealed")), "seal survives a restart");

    const refused = await leave.post(`${dbBase}/collections/orders/documents`, { id: "refused", total: 1 }, { token });
    expectStatus(refused, 503, "write on sealed gru-2");
    equal(obj(refused.body, "refused body")["code"], "node_retiring", "retryable node_retiring code");
    ok(Number(refused.headers.get("retry-after")) > 0, "Retry-After on node_retiring");
    const refusedUpload = await leave.send("PUT", `${bucket}/objects/refused.bin`, { token, body: payload });
    equal([refusedUpload.status, obj(refusedUpload.body, "refused upload")["code"]], [503, "node_retiring"], "uploads are refused too");
    equal(obj((await leave.get("/ready")).body, "ready body")["code"], "retiring", "gru-2 is not ready while retiring");
    expectJson(await leave.get(`${dbBase}/collections/orders/documents/kept`, { token }), 200, "reads keep working on gru-2");

    let report: JsonObject = {};
    const deadline = Date.now() + 45_000;
    while (Date.now() < deadline) {
      report = expectJson(await leaveInternal.get("/internal/replication/handoff", { headers: agent }), 200, "handoff");
      if (report["complete"] === true) {
        break;
      }
      await delay(250);
    }
    equal(report["complete"], true, `handoff completes (${JSON.stringify(report).slice(0, 600)})`);
    equal([report["sealed"], arr(report["soleHolders"], "soleHolders").length, arr(report["coldSoleHolders"], "coldSoleHolders").length], [true, 0, 0], "nothing is held only by gru-2");
    ok(num(report["databases"], "databases") >= 4 && num(obj(report["unacknowledged"], "unacknowledged")["count"], "count") === 0, "every database is acknowledged");
    const metrics = expectJson(await leaveInternal.get("/internal/metrics", { headers: agent }), 200, "metrics");
    equal(obj(metrics["replication"], "replication")["unacknowledgedDatabases"], 0, "metrics agree");

    await retiring.stop();
    const kept = expectJson(await keep.get(`${dbBase}/collections/orders/documents/kept`, { token }), 200, "read on gru-1 after gru-2 stopped");
    equal(obj(kept["data"], "kept.data")["total"], 42, "the write made on gru-2 survives on gru-1");
    expectStatus(await keep.get(`${dbBase}/collections/orders/documents/refused`, { token }), 404, "the refused write never happened");
    const file = await keep.binary(`${bucket}/objects/a.bin`, token);
    ok(file.status === 200 && file.bytes.equals(payload), `the upload made on gru-2 survives on gru-1 (${file.status})`);
  });

  await step("cold copies of a departed node are removed only when another node holds the same data", async () => {
    const soleKey = `p_${projectId}_unseen`;
    const manifest = fs.readFileSync(path.join(coldPrefix, archiveKey, "manifest.json"), "utf8");
    fs.mkdirSync(path.join(coldPrefix, soleKey));
    fs.writeFileSync(path.join(coldPrefix, soleKey, "manifest.json"), manifest.replaceAll(archiveKey, soleKey));
    fs.writeFileSync(peersFile, JSON.stringify([
      { nodeId: "gru-1", region: "gru", host: "127.0.0.1", internalHttpPort: iKeep },
      { nodeId: "gru-3", region: "gru", host: "127.0.0.1", internalHttpPort: iRetire },
    ]));
    await eventually(() => !fs.existsSync(path.join(coldPrefix, archiveKey, "manifest.json")), 30_000, () => `gru-2 copies remain\n${keeper.logs.dump()}`);
    ok(fs.existsSync(path.join(coldPrefix, soleKey, "manifest.json")), "a copy nobody else holds is kept");
    expectJson(await keep.get(`/projects/${projectId}/databases/archive/collections/old/documents/a1`, { token }), 200, "gru-1 still serves the archive");
  });
}

async function eventually(done: () => boolean | Promise<boolean>, timeoutMs: number, detail: () => string): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  while (!(await done())) {
    if (Date.now() > deadline) throw new Error(`timed out: ${detail()}`);
    await delay(250);
  }
}
