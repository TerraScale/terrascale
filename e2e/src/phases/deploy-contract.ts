import { createHash, randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, isObject, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { freePort, resolveDotnetRoot, resolveServerBinary } from "../server.ts";
import { delay, expectError, sendOversized } from "./support.ts";

const peerHeader = "x-terrascale-peer-secret";
const bookmarkHeader = "x-terrascale-bookmark";

type Secrets = {
  readonly masterKey: string;
  readonly peerSecret: string;
  readonly accessKey: string;
  readonly secretKey: string;
};

type Session = {
  token: string;
  bookmark: string;
};

async function eventually<T>(label: string, timeoutMs: number, probe: () => Promise<T>): Promise<T> {
  const deadline = Date.now() + timeoutMs;
  let last = "no attempt";
  while (Date.now() < deadline) {
    try {
      return await probe();
    } catch (error) {
      last = error instanceof Error ? error.message : String(error);
    }
    await delay(200);
  }
  throw new Error(`${label}: did not converge within ${timeoutMs}ms (${last})`);
}

const ids = (body: JsonObject, label: string): string[] =>
  arr(body["items"], `${label}.items`).map((item, i) => str(obj(item, `${label}[${i}]`)["id"], `${label}[${i}].id`)).sort();

export async function deployContractPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-deploy-e2e-"));
  const nodes: ClusterNode[] = [];
  try {
    await deployContractSteps(root, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function deployContractSteps(root: string, nodes: ClusterNode[], step: Step): Promise<void> {
  const binary = resolveServerBinary();
  const dotnetRoot = resolveDotnetRoot();
  const secretsDir = path.join(root, "secrets");
  const s3Dir = path.join(root, "s3");
  fs.mkdirSync(secretsDir, { recursive: true });
  fs.mkdirSync(s3Dir, { recursive: true });
  const secrets: Secrets = {
    masterKey: `deploy-master-${randomBytes(24).toString("hex")}`,
    peerSecret: `deploy-peer-${randomBytes(24).toString("hex")}`,
    accessKey: `AKIA${randomBytes(8).toString("hex").toUpperCase()}`,
    secretKey: randomBytes(30).toString("base64url"),
  };
  const secretFile = (name: string, value: string): string => {
    const file = path.join(secretsDir, name);
    fs.writeFileSync(file, `${value}\n`, { mode: 0o600 });
    return file;
  };
  const fileEnv = {
    TS_MASTER_KEY_FILE: secretFile("master_key", secrets.masterKey),
    TS_PEER_SECRET_FILE: secretFile("peer_secret", secrets.peerSecret),
    AWS_ACCESS_KEY_ID_FILE: secretFile("aws_access_key_id", secrets.accessKey),
    AWS_SECRET_ACCESS_KEY_FILE: secretFile("aws_secret_access_key", secrets.secretKey),
  };
  const sharedEnv = {
    ...fileEnv,
    TS_S3_LOCAL_DIR: s3Dir,
    TS_TIERED_ENABLED: "true",
    TS_REPLICATION_INTERVAL_MS: "300",
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "1000",
  };
  const ports = new Set<number>();
  while (ports.size < 6) {
    ports.add(await freePort());
  }
  const [p1, i1, p2, i2, p3, i3] = [...ports];
  ok(p1 !== undefined && i1 !== undefined && p2 !== undefined && i2 !== undefined && p3 !== undefined && i3 !== undefined, "six distinct ports");
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify([
    { nodeId: "gru-1", region: "gru", host: "127.0.0.1", quicPort: 8443, internalHttpPort: i1 },
    { nodeId: "fra-1", region: "fra", host: "127.0.0.1", quicPort: 8443, internalHttpPort: i2 },
  ], null, 2));
  const makeNode = (name: string, region: string, port: number, internalPort: number | undefined, env: Readonly<Record<string, string>>): ClusterNode => {
    const dataDir = path.join(root, `${name}-data`);
    fs.mkdirSync(dataDir, { recursive: true });
    const node = new ClusterNode(binary, dotnetRoot, { name, region, port, internalPort, dataDir, env });
    nodes.push(node);
    return node;
  };

  await step("fail-fast: a missing TS_MASTER_KEY_FILE aborts startup with a non-zero exit", async () => {
    const node = makeNode("bad-master", "gru", p3, undefined, { ...fileEnv, TS_MASTER_KEY_FILE: path.join(secretsDir, "does-not-exist") });
    node.start();
    const exit = await node.waitExit(30_000);
    ok(exit !== undefined, `node with a missing TS_MASTER_KEY_FILE must exit, still running\n${node.logs.dump()}`);
    ok(exit.code !== 0, `missing TS_MASTER_KEY_FILE must exit non-zero, got ${String(exit.code)}`);
    ok(node.logs.dump().includes("TS_MASTER_KEY_FILE"), "startup failure must name TS_MASTER_KEY_FILE");
  });

  await step("fail-fast: missing AWS_ACCESS_KEY_ID_FILE and empty TS_PEER_SECRET_FILE also abort startup", async () => {
    const emptySecret = path.join(secretsDir, "empty_secret");
    fs.writeFileSync(emptySecret, "\n");
    for (const [label, env] of [
      ["AWS_ACCESS_KEY_ID_FILE", { ...sharedEnv, TS_INTERNAL_PORT: String(i3), AWS_ACCESS_KEY_ID_FILE: path.join(secretsDir, "missing-aws") }],
      ["TS_PEER_SECRET_FILE", { ...sharedEnv, TS_INTERNAL_PORT: String(i3), TS_PEER_SECRET_FILE: emptySecret }],
    ] as const) {
      const node = makeNode(`bad-${label.toLowerCase().replaceAll("_", "-")}`, "gru", p3, i3, env);
      node.start();
      const exit = await node.waitExit(30_000);
      ok(exit !== undefined, `node with a bad ${label} must exit\n${node.logs.dump()}`);
      ok(exit.code !== 0, `bad ${label} must exit non-zero, got ${String(exit.code)}`);
      ok(node.logs.dump().includes(label), `startup failure must name ${label}`);
    }
  });

  const n1 = makeNode("gru-1", "gru", p1, i1, { ...sharedEnv, TS_INTERNAL_PORT: String(i1), TS_PEERS_FILE: peersFile });
  const n2 = makeNode("fra-1", "fra", p2, i2, { ...sharedEnv, TS_INTERNAL_PORT: String(i2), TS_PEERS_FILE: peersFile });
  const h1 = new HttpClient(n1.url);
  const h2 = new HttpClient(n2.url);
  const peerAuth = { [peerHeader]: secrets.peerSecret };

  await step("boot gru-1 and fra-1 with *_FILE secrets, a dedicated internal port and an orchestrator peers file", async () => {
    n1.start();
    n2.start();
    await Promise.all([n1.waitReady(60_000), n2.waitReady(60_000)]);
    for (const [node, http] of [[n1, h1], [n2, h2]] as const) {
      const ready = expectJson(await http.get("/ready"), 200, `${node.spec.name} /ready`);
      equal(ready["node"], node.spec.name, `${node.spec.name} ready.node`);
      equal(ready["region"], node.spec.region, `${node.spec.name} ready.region`);
    }
  });

  await step("internal routes return 404 on the public port and are served only on TS_INTERNAL_PORT", async () => {
    for (const node of [n1, n2]) {
      const pub = new HttpClient(node.url);
      const internal = new HttpClient(str(node.internalUrl, "internal url"));
      expectError(await pub.get("/internal/replication/status", { headers: peerAuth }), 404, "not_found", `${node.spec.name} public status`);
      expectError(await pub.get("/internal/metrics", { headers: peerAuth }), 404, "not_found", `${node.spec.name} public metrics`);
      expectStatus(await internal.get("/internal/replication/status"), 401, `${node.spec.name} internal status without secret`);
      expectError(await internal.get("/internal/metrics"), 401, "unauthorized", `${node.spec.name} internal metrics without secret`);
      const status = expectJson(await internal.get("/internal/replication/status", { headers: peerAuth }), 200, `${node.spec.name} internal status`);
      equal(status["node"], node.spec.name, `${node.spec.name} status.node`);
      const metrics = expectJson(await internal.get("/internal/metrics", { headers: peerAuth }), 200, `${node.spec.name} internal metrics`);
      equal(metrics["node"], node.spec.name, `${node.spec.name} metrics.node`);
      equal(metrics["region"], node.spec.region, `${node.spec.name} metrics.region`);
      expectStatus(await pub.get("/health"), 200, `${node.spec.name} public health`);
    }
  });

  await step("orchestrator peers file: each node discovers the other via host + internalHttpPort and reaches it", async () => {
    for (const [node, other] of [[n1, n2], [n2, n1]] as const) {
      const internal = new HttpClient(str(node.internalUrl, "internal url"));
      await eventually(`${node.spec.name} sees ${other.spec.name}`, 20_000, async () => {
        const status = expectJson(await internal.get("/internal/replication/status", { headers: peerAuth }), 200, "status");
        const peers = arr(status["peers"], "peers").map((p, i) => obj(p, `peer ${i}`));
        equal(peers.map((p) => p["node"]), [other.spec.name], `${node.spec.name} peers`);
        equal(peers[0]?.["region"], other.spec.region, "peer region");
        equal(peers[0]?.["url"], other.internalUrl, "peer url derived from host + internalHttpPort");
        equal(peers[0]?.["reachable"], true, "peer reachable");
      });
    }
  });

  const session: Session = { token: "", bookmark: "" };
  let projectId = "";
  const db = (name: string): string => `/projects/${projectId}/databases/${name}`;
  const remember = (res: HttpResponse): HttpResponse => {
    const bookmark = res.headers.get(bookmarkHeader);
    if (bookmark !== null && bookmark.length > 0) {
      session.bookmark = bookmark;
    }
    return res;
  };
  const opts = (json?: unknown): { token: string; headers: Record<string, string>; json?: unknown } => ({
    token: session.token,
    headers: session.bookmark.length > 0 ? { [bookmarkHeader]: session.bookmark } : {},
    ...(json === undefined ? {} : { json }),
  });
  const insert = async (http: HttpClient, database: string, collection: string, doc: JsonObject): Promise<void> => {
    expectJson(remember(await http.send("POST", `${db(database)}/collections/${collection}/documents`, opts(doc))), 201, `insert ${String(doc["id"])}`);
  };
  const docIds = async (http: HttpClient, database: string, collection: string): Promise<string[]> =>
    ids(expectJson(await http.send("POST", `${db(database)}/collections/${collection}/query`, opts({ limit: 500 })), 200, `query ${database}/${collection}`), `${database}/${collection}`);
  const converge = (http: HttpClient, database: string, collection: string, expected: readonly string[], label: string): Promise<void> =>
    eventually(label, 20_000, async () => equal(await docIds(http, database, collection), [...expected].sort(), label));

  await step("multi-region: an account, project and writes on gru-1 replicate to fra-1 and back", async () => {
    const res = remember(await h1.post("/auth/register", { email: `deploy-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Deploy Runner" }));
    session.token = str(expectJson(res, 201, "register on gru-1")["token"], "token");
    projectId = str(expectJson(remember(await h1.send("POST", "/projects", opts({ name: "deploy" }))), 201, "POST project")["id"], "project id");
    expectJson(remember(await h1.send("POST", `/projects/${projectId}/databases`, opts({ name: "shared" }))), 201, "POST shared");
    expectJson(remember(await h1.send("POST", `${db("shared")}/collections`, opts({ name: "orders", mode: "Schemaless" }))), 201, "POST orders");
    await insert(h1, "shared", "orders", { id: "o_gru_1", region: "gru", total: 10 });
    await insert(h1, "shared", "orders", { id: "o_gru_2", region: "gru", total: 20 });
    await converge(h2, "shared", "orders", ["o_gru_1", "o_gru_2"], "fra-1 sees gru-1 orders");
    const me = expectJson(await h2.get("/auth/me", opts()), 200, "GET /auth/me on fra-1");
    equal(me["name"], "Deploy Runner", "replicated account on fra-1");
    await insert(h2, "shared", "orders", { id: "o_fra_1", region: "fra", total: 30 });
    await converge(h1, "shared", "orders", ["o_gru_1", "o_gru_2", "o_fra_1"], "gru-1 sees fra-1 order");
    const fromFra = expectJson(await h1.get(`${db("shared")}/collections/orders/documents/o_fra_1`, opts()), 200, "GET o_fra_1 on gru-1");
    equal(obj(fromFra["data"], "o_fra_1.data")["region"], "fra", "o_fra_1 data on gru-1");
  });

  await step("uploads larger than the 2 MiB JSON cap are accepted with the default object limit and replicate", async () => {
    expectJson(remember(await h1.send("POST", `/projects/${projectId}/buckets`, opts({ name: "assets" }))), 201, "POST assets bucket");
    const blob = randomBytes(3 * 1024 * 1024 + 123);
    const put = await sendOversized(n1.url, "PUT", `/projects/${projectId}/buckets/assets/objects/big/blob.bin`, { authorization: `Bearer ${session.token}`, "content-type": "application/octet-stream" }, blob);
    const info = expectJson(remember(put), 200, "PUT 3 MiB object");
    equal(info["sizeBytes"], blob.length, "3 MiB object size");
    const digest = createHash("sha256").update(blob).digest("hex");
    equal(info["sha256"], digest, "3 MiB object sha256");
    const local = await h1.binary(`/projects/${projectId}/buckets/assets/objects/big/blob.bin`, session.token);
    equal(local.status, 200, "GET 3 MiB object on gru-1");
    equal(createHash("sha256").update(local.bytes).digest("hex"), digest, "3 MiB object bytes on gru-1");
    await eventually("fra-1 serves the replicated 3 MiB object", 30_000, async () => {
      const remote = await h2.binary(`/projects/${projectId}/buckets/assets/objects/big/blob.bin`, session.token);
      equal(remote.status, 200, "GET 3 MiB object on fra-1");
      equal(createHash("sha256").update(remote.bytes).digest("hex"), digest, "3 MiB object bytes on fra-1");
    });
  });

  await step("backup restore on gru-1 clears peer cursors so fra-1's post-restore writes still replicate", async () => {
    expectJson(remember(await h1.send("POST", `/projects/${projectId}/databases`, opts({ name: "ledger" }))), 201, "POST ledger");
    expectJson(remember(await h1.send("POST", `${db("ledger")}/collections`, opts({ name: "entries", mode: "Schemaless" }))), 201, "POST entries");
    for (const id of ["e1", "e2", "e3"]) {
      await insert(h1, "ledger", "entries", { id, amount: 1 });
    }
    await converge(h2, "ledger", "entries", ["e1", "e2", "e3"], "fra-1 sees pre-backup entries");
    const backup = expectJson(remember(await h1.send("POST", `${db("ledger")}/backups`, opts({ label: "deploy-contract" }))), 201, "POST backup on gru-1");
    const backupId = str(backup["id"], "backup.id");
    equal(backup["status"], "completed", "backup.status");
    await insert(h1, "ledger", "entries", { id: "e4_after_backup", amount: 4 });
    await insert(h2, "ledger", "entries", { id: "f1_before_restore", amount: 5 });
    await converge(h1, "ledger", "entries", ["e1", "e2", "e3", "e4_after_backup", "f1_before_restore"], "gru-1 sees pre-restore writes");
    const restored = expectJson(remember(await h1.send("POST", `${db("ledger")}/backups/${backupId}/restore`, opts({}))), 200, "POST restore on gru-1");
    ok(num(restored["restoreEpoch"], "restoreEpoch") >= 1, "restoreEpoch must be >= 1");
    const afterRestore = await docIds(h1, "ledger", "entries");
    for (const id of ["e1", "e2", "e3"]) {
      ok(afterRestore.includes(id), `restored gru-1 must hold ${id}, got ${afterRestore.join(",")}`);
    }
    await insert(h2, "ledger", "entries", { id: "f2_after_restore", amount: 6 });
    await insert(h2, "ledger", "entries", { id: "f3_after_restore", amount: 7 });
    await eventually("gru-1 receives fra-1 post-restore writes", 30_000, async () => {
      const seen = await docIds(h1, "ledger", "entries");
      ok(seen.includes("f2_after_restore") && seen.includes("f3_after_restore"), `gru-1 entries ${seen.join(",")}`);
    });
    await insert(h1, "ledger", "entries", { id: "e5_after_restore", amount: 8 });
    await eventually("fra-1 receives gru-1 post-restore writes", 30_000, async () => {
      const seen = await docIds(h2, "ledger", "entries");
      ok(seen.includes("e5_after_restore"), `fra-1 entries ${seen.join(",")}`);
    });
    const status = expectJson(await new HttpClient(str(n1.internalUrl, "n1 internal")).get("/internal/replication/status", { headers: peerAuth }), 200, "gru-1 status after restore");
    ok(arr(status["peers"], "peers").every((p) => isObject(p) && p["reachable"] === true), "peers stay reachable after restore");
  });

  await step("per-node cold tiering: gru-1 evicts foo to shared S3, fra-1 keeps serving it and gru-1 rehydrates without an empty-DB wipe", async () => {
    expectJson(remember(await h1.send("POST", `/projects/${projectId}/databases`, opts({ name: "foo" }))), 201, "POST foo");
    expectJson(remember(await h1.send("POST", `${db("foo")}/collections`, opts({ name: "items", mode: "Schemaless" }))), 201, "POST items");
    const expected = Array.from({ length: 15 }, (_, i) => `it_${String(i).padStart(2, "0")}`);
    for (const id of expected) {
      await insert(h1, "foo", "items", { id, label: `item ${id}`, filler: "tier ".repeat(30) });
    }
    await converge(h2, "foo", "items", expected, "fra-1 sees every foo item");
    const evicted = expectJson(remember(await h1.send("POST", `${db("foo")}/evict`, opts({}))), 200, "POST evict foo on gru-1");
    equal(evicted["tier"], "cold", "gru-1 foo tier after evict");
    ok(fs.readdirSync(path.join(root, "s3"), { recursive: true, encoding: "utf8" }).length > 0, "eviction must write to the shared S3 directory");
    equal(expectJson(await h1.get(`${db("foo")}/storage`, opts()), 200, "gru-1 foo storage")["tier"], "cold", "gru-1 foo is cold");
    equal(expectJson(await h2.get(`${db("foo")}/storage`, opts()), 200, "fra-1 foo storage")["tier"], "hot", "fra-1 foo stays hot (per-node residency)");
    equal(await docIds(h2, "foo", "items"), expected, "fra-1 reads every foo item while gru-1 is cold");
    await insert(h2, "foo", "items", { id: "it_from_fra", label: "written on fra-1 while gru-1 is cold" });
    const all = [...expected, "it_from_fra"].sort();
    await converge(h1, "foo", "items", all, "gru-1 rehydrates foo and sees every item including fra-1's write");
    equal(expectJson(await h1.get(`${db("foo")}/storage`, opts()), 200, "gru-1 foo storage after read")["tier"], "hot", "gru-1 foo is hot again");
    await delay(1_000);
    await converge(h2, "foo", "items", all, "fra-1 still holds every foo item after gru-1 rehydration");
  });

  await step("graceful shutdown: both nodes exit cleanly on SIGTERM", async () => {
    await Promise.all([n1.stop(), n2.stop()]);
    for (const node of [n1, n2]) {
      const exit = node.exited;
      ok(exit !== undefined, `${node.spec.name} must have exited`);
      ok(exit.code === 0 || exit.signal === "SIGTERM", `${node.spec.name} must exit cleanly, got code ${String(exit.code)} signal ${String(exit.signal)}`);
    }
  });
}
