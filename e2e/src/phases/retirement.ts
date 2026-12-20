import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import { linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary } from "../server.ts";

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
    TS_CONTAINERS_AUTHORITY_NODE: "gru-1",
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
    await Promise.all([keeper.waitReady(30_000), retiring.waitReady(30_000)]);
  });

  await step("a retired node refuses writes, hands every database off, and its data is served after it stops", async () => {
    const email = `retire-${randomBytes(4).toString("hex")}@example.com`;
    const token = str(expectJson(await leave.post("/auth/register", { email, password: "correct-horse-battery-staple", name: "Retire" }), 201, "register on gru-2")["token"], "token");
    const mail = await waitForMail(mailDir, email, "Verify", new Set<string>(), 15_000);
    expectStatus(await leave.post("/auth/verify-email", { token: linkToken(mail, "/verify-email") }, { token }), 200, "verify on gru-2");
    const projectId = str(expectJson(await leave.post("/projects", { name: "retire" }, { token }), 201, "project on gru-2")["id"], "project id");
    const dbBase = `/projects/${projectId}/databases/main`;
    equal(expectJson(await leave.post(`/projects/${projectId}/databases`, { name: "main" }, { token }), 201, "main on gru-2")["regions"], ["gru"], "main lives in gru");
    expectJson(await leave.post(`${dbBase}/collections`, { name: "orders", mode: "Schemaless" }, { token }), 201, "orders on gru-2");
    expectJson(await leave.post(`${dbBase}/collections/orders/documents`, { id: "kept", total: 42 }, { token }), 201, "write on gru-2");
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
}
