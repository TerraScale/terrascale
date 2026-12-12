import { createHash, randomBytes } from "node:crypto";
import fs from "node:fs";
import { request, type IncomingMessage } from "node:http";
import os from "node:os";
import path from "node:path";
import { text } from "node:stream/consumers";
import { createClient, type FetchLike } from "../../../sdk/ts/dist/index.js";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient, type HttpResponse } from "../http.ts";
import { follow, Mirror } from "../live-wire.ts";
import { linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { buildStarter } from "./apps.ts";
import { upgradeToPro } from "./files-billing.ts";
import { serverLimits, PLATFORM_OWNER_EMAIL, reservePorts, resolveDotnetRoot, resolveServerBinary } from "../server.ts";
import { SseStream } from "../sse.ts";

const peerHeader = "x-terrascale-peer-secret";
const bookmarkHeader = "x-terrascale-bookmark";
const regionsHeader = "x-terrascale-regions";

function findFilesContaining(dir: string, needle: string): string[] {
  const hits: string[] = [];
  const walk = (current: string): void => {
    for (const entry of fs.readdirSync(current, { withFileTypes: true })) {
      const full = path.join(current, entry.name);
      if (entry.isDirectory()) {
        walk(full);
      } else if (entry.name.includes(needle)) {
        hits.push(full);
      }
    }
  };
  walk(dir);
  return hits;
}

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

async function eventually<T>(label: string, timeoutMs: number, probe: () => Promise<T>, intervalMs = 150): Promise<T> {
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
  throw new Error(`${label}: did not converge within ${timeoutMs}ms (${last})`);
}

const docIds = async (http: HttpClient, base: string, token: string, bookmark: string): Promise<string[]> => {
  const body = expectJson(
    await http.post(`${base}/collections/orders/query`, { limit: 100 }, { token, headers: bookmark.length > 0 ? { [bookmarkHeader]: bookmark } : {} }),
    200,
    "query orders",
  );
  return arr(body["items"], "orders.items").map((item, i) => str(obj(item, `orders[${i}]`)["id"], `orders[${i}].id`)).sort();
};

export async function replicationPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-repl-e2e-"));
  const nodes: ClusterNode[] = [];
  try {
    await runReplication(root, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runReplication(root: string, nodes: ClusterNode[], step: Step): Promise<void> {
  const binary = resolveServerBinary();
  const dotnetRoot = resolveDotnetRoot();
  const secretsDir = path.join(root, "secrets");
  fs.mkdirSync(secretsDir, { recursive: true });
  const writeSecret = (name: string, value: string): string => {
    const file = path.join(secretsDir, name);
    fs.writeFileSync(file, `${value}\n`, { mode: 0o600 });
    return file;
  };
  const masterKey = `repl-master-${randomBytes(24).toString("hex")}`;
  const peerSecret = `repl-peer-${randomBytes(24).toString("hex")}`;
  const [p1, i1, p2, i2] = (await reservePorts(4)).ports;
  ok(p1 !== undefined && i1 !== undefined && p2 !== undefined && i2 !== undefined, "four reserved ports");
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify([
    { nodeId: "gru-1", region: "gru", host: "127.0.0.1", internalHttpPort: i1 },
    { nodeId: "fra-1", region: "fra", host: "127.0.0.1", internalHttpPort: i2 },
  ]));
  const platformProjectId = "00000000000000000000000001";
  const projectMailDir = path.join(root, "project-mail");
  fs.mkdirSync(projectMailDir);
  const projectMailFile = path.join(root, "project-mail.json");
  fs.writeFileSync(projectMailFile, JSON.stringify([
    { projectId: platformProjectId, from: "notify@terrascale.test", fromName: "TerraScale Notify", captureDirectory: projectMailDir },
  ]));
  const sharedEnv = {
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
    TS_MASTER_KEY_FILE: writeSecret("master_key", masterKey),
    TS_PEER_SECRET_FILE: writeSecret("peer_secret", peerSecret),
    TS_REPLICATION_INTERVAL_MS: "250",
    TS_APPS_DOMAIN: "localhost",
    TS_APPS_CATALOG_NODE: "gru-1",
    TS_QUEUE_WRITER_NODE: "gru-1",
    TS_PROJECT_MAIL_FILE: projectMailFile,
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_OIDC_ISSUER: "http://repl-cluster.test",
    TS_PLATFORM_OWNER_EMAIL: PLATFORM_OWNER_EMAIL,
    TS_SMTP_CAPTURE_DIR: path.join(root, "mail"),
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
  };
  fs.mkdirSync(sharedEnv.TS_SMTP_CAPTURE_DIR);
  const makeNode = (name: string, region: string, port: number, internalPort: number): ClusterNode => {
    const dataDir = path.join(root, `${name}-data`);
    fs.mkdirSync(dataDir, { recursive: true });
    const node = new ClusterNode(binary, dotnetRoot, { name, region, port, internalPort, dataDir, env: { ...sharedEnv, TS_INTERNAL_PORT: String(internalPort) } });
    nodes.push(node);
    return node;
  };
  const n1 = makeNode("gru-1", "gru", p1, i1);
  const n2 = makeNode("fra-1", "fra", p2, i2);
  const h1 = new HttpClient(n1.url);
  const h2 = new HttpClient(n2.url);
  const peerAuth = { [peerHeader]: peerSecret };

  await step("boot 2-node cluster and enforce internal port + peer secret isolation", async () => {
    n1.start();
    n2.start();
    await Promise.all([n1.waitReady(30_000), n2.waitReady(30_000)]);
    const i1Http = new HttpClient(str(n1.internalUrl, "gru-1 internal"));
    expectStatus(await h1.get("/internal/replication/status", { headers: peerAuth }), 404, "public port rejects internal route");
    expectStatus(await i1Http.get("/internal/replication/status"), 401, "internal port requires peer secret");
    expectJson(await i1Http.get("/internal/replication/status", { headers: peerAuth }), 200, "internal status with peer secret");
    expectStatus(await h1.get("/internal/metrics", { headers: peerAuth }), 404, "public port rejects internal metrics");
    const metrics = expectJson(await i1Http.get("/internal/metrics", { headers: peerAuth }), 200, "internal metrics with peer secret");
    const engine = obj(metrics["engine"], "metrics.engine");
    ok(num(engine["openDatabases"], "engine.openDatabases") >= 1, "engine reports open databases");
    ok(num(engine["totalDatabaseBytes"], "engine.totalDatabaseBytes") > 0, "engine reports database bytes");
    ok(num(obj(metrics["disk"], "metrics.disk")["availableBytes"], "disk.availableBytes") > 0, "disk reports free space");
  });

  const verifyAccount = async (email: string, session: string): Promise<void> => {
    const mail = await waitForMail(sharedEnv.TS_SMTP_CAPTURE_DIR, email, "Verify", new Set<string>());
    expectStatus(await h1.post("/auth/verify-email", { token: linkToken(mail, "/verify-email") }, { token: session }), 200, "verify account");
  };
  const accountEmail = `repl-${randomBytes(4).toString("hex")}@example.com`;
  let token = "";
  let platformOwnerToken = "";
  let bookmark = "";
  let dbBase = "";
  const remember = (res: HttpResponse): HttpResponse => {
    const next = res.headers.get(bookmarkHeader);
    if (next !== null && next.length > 0) {
      bookmark = next;
    }
    return res;
  };
  const write = async (http: HttpClient, doc: JsonObject): Promise<void> => {
    expectJson(
      remember(await http.post(`${dbBase}/collections/orders/documents`, doc, { token, headers: bookmark.length > 0 ? { [bookmarkHeader]: bookmark } : {} })),
      201,
      `insert ${String(doc["id"])}`,
    );
  };

  await step("bidirectional replication with causal bookmark (gru-1 <-> fra-1)", async () => {
    const reg = remember(await h1.post("/auth/register", { email: accountEmail, password: "correct-horse-battery-staple", name: "Repl" }));
    token = str(expectJson(reg, 201, "register on gru-1")["token"], "token");
    await verifyAccount(accountEmail, token);
    const personal = expectJson(await h1.post("/projects", { name: "personal" }, { token }), 201, "personal project");
    const databases = `/projects/${personal["id"]}/databases`;
    equal(expectJson(await h1.post(databases, { name: "local" }, { token }), 201, "Free default placement")["regions"], ["gru"], "Free defaults to one region");
    expectStatus(await h1.post(databases, { name: "multi", regions: ["gru", "fra"] }, { token }), 402, "Free multi-region limit");
    await upgradeToPro(h1, str(obj(expectJson(reg, 201, "registered")["user"], "user")["id"], "owner"));
    const projectId = str(expectJson(remember(await h1.post("/projects", { name: "repl" }, { token })), 201, "POST project")["id"], "project.id");
    dbBase = `/projects/${projectId}/databases/main`;
    expectJson(remember(await h1.post(`/projects/${projectId}/databases`, { name: "main" }, { token })), 201, "POST main");
    const origin = expectJson(await new HttpClient(str(n1.internalUrl, "gru-1 internal")).get(`/internal/replication/index?key=p_${projectId}_main`, { headers: peerAuth }), 200, "gru-1 holds main at creation");
    ok(origin["certain"] === true && arr(origin["rows"], "origin.rows").length === 1, "gru-1 holds an empty copy of main as soon as it is created");
    expectJson(remember(await h1.post(`${dbBase}/collections`, { name: "orders", mode: "Schemaless" }, { token })), 201, "POST orders");
    await write(h1, { id: "o_gru", from: "gru" });
    const seenOnFra = expectJson(await h2.get(`${dbBase}/collections/orders/documents/o_gru`, { token, headers: { [bookmarkHeader]: bookmark } }), 200, "causal read on fra-1");
    equal(obj(seenOnFra["data"], "o_gru.data")["from"], "gru", "o_gru on fra-1");
    await write(h2, { id: "o_fra", from: "fra" });
    const seenOnGru = expectJson(await h1.get(`${dbBase}/collections/orders/documents/o_fra`, { token, headers: { [bookmarkHeader]: bookmark } }), 200, "causal read on gru-1");
    equal(obj(seenOnGru["data"], "o_fra.data")["from"], "fra", "o_fra on gru-1");
  });

  await step("both regions share one durable job and only one worker can complete it", async () => {
    const projectBase = dbBase.slice(0, dbBase.lastIndexOf("/databases/"));
    const queue = projectBase + "/queues/orders";
    const job = { key: "receipt:42", payload: { order: 42, name: "Café" } };
    const create = expectJson(await h2.post(queue + "/jobs", job, { token }), 200, "enqueue on fra-1");
    const id = str(create["id"], "job.id");
    const replay = expectJson(await h1.post(queue + "/jobs", job, { token }), 200, "replay on gru-1");
    equal(replay["id"], id, "one job across regions");
    const responses = await Promise.all([h1, h2].map(http => http.post(queue + "/lease", {}, { token })));
    const leases = responses.map(response => expectJson(response, 200, "lease")).filter(lease => lease["job"]);
    equal(leases.length, 1, "one active lease");
    const lease = obj(leases[0], "lease");
    equal(lease["payload"], job.payload, "payload round trip");
    const resource = queue + "/jobs/" + id;
    expectStatus(await h2.post(resource + "/complete", { receipt: str(lease["receipt"], "receipt") }, { token }), 200, "ack on fra-1");
    const status = expectJson(await h1.get(resource, { token }), 200, "read on gru-1");
    equal(status["status"], "completed", "writer confirmed completion");
    const reused = expectJson(await h2.post(queue + "/jobs", { key: job.key, payload: { order: 43 } }, { token }), 409, "reused key with different payload");
    equal(reused["code"], "job_key_reused", "reused key error code");
    const retryId = str(expectJson(await h1.post(queue + "/jobs", { key: "receipt:43", payload: { order: 43 } }, { token }), 200, "enqueue retry job")["id"], "retry.id");
    const retryLease = expectJson(await h2.post(queue + "/lease", {}, { token }), 200, "lease retry job");
    const staleReceipt = str(retryLease["receipt"], "retry.receipt");
    equal(str(obj(retryLease["job"], "retry.job")["id"], "retry.job.id"), retryId, "leased retry job");
    const released = expectJson(await h1.post(`${queue}/jobs/${retryId}/release`, { receipt: staleReceipt, delaySeconds: 0 }, { token }), 200, "release retry job");
    equal(released["status"], "pending", "released job returns to pending");
    const stale = expectJson(await h2.post(`${queue}/jobs/${retryId}/complete`, { receipt: staleReceipt }, { token }), 409, "stale receipt rejected");
    equal(stale["code"], "job_conflict", "stale receipt error code");
    const cancelled = expectJson(await h2.send("POST", `${queue}/jobs/${retryId}/cancel`, { token }), 200, "cancel pending job");
    equal(cancelled["status"], "cancelled", "cancelled job status");
    const reserved = expectJson(await h2.post(`${projectBase}/queues/ts-email/jobs`, { key: "direct:1", payload: { ok: true } }, { token }), 400, "reserved ts-email queue rejected");
    equal(reserved["code"], "invalid_queue", "reserved queue error code");
  });

  await step("only authenticated peers can manage platform OAuth clients and see each new secret once", async () => {
    const internal = new HttpClient(str(n1.internalUrl, "gru-1 internal"));
    const projectId = platformProjectId;
    const clients = "/internal/projects/platform/oauth/clients";
    const canonical = `/internal/projects/${projectId}/oauth/clients`;
    const other = `/internal${dbBase.slice(0, dbBase.lastIndexOf("/databases/"))}/oauth/clients`;
    const headers = { ...peerAuth, "X-TerraScale-Operator": "deploy-01" };
    const request = { name: "peer-app", redirectUris: ["https://app.example.com/callback"], isPublic: false };
    expectStatus(await h1.get(clients, { headers }), 404, "public port hides OAuth clients");
    expectStatus(await internal.get(clients), 401, "list needs peer secret before project lookup");
    expectStatus(await internal.get(clients, { headers }), 404, "missing platform owner");
    const registered = expectJson(await h1.post("/auth/register", {
      email: PLATFORM_OWNER_EMAIL, name: "Platform Owner", password: "platform-owner-password-1234",
    }), 201, "register platform owner");
    const ownerToken = str(registered["token"], "platform owner token");
    platformOwnerToken = ownerToken;
    expectStatus(await internal.get(clients, { headers }), 404, "unverified platform owner");
    await verifyAccount(PLATFORM_OWNER_EMAIL, ownerToken);
    expectStatus(await internal.post(clients, request, { token: ownerToken }), 401, "owner session cannot replace peer secret");
    const creation = await internal.post(clients, request, { headers });
    equal(creation.headers.get("cache-control"), "no-store", "creation cache control");
    const created = expectJson(creation, 201, "create confidential client");
    const client = obj(created["client"], "created client");
    const clientId = str(client["clientId"], "client ID");
    const secret = str(created["clientSecret"], "initial secret");
    equal([client["projectId"], client["isPublic"]], [projectId, false], "platform alias resolves to canonical ID");
    const list = await internal.get(canonical, { headers });
    equal(list.headers.get("cache-control"), "no-store", "list cache control");
    ok(!list.text.includes(secret) && !list.text.includes("clientSecret"), "list omits secret and hash");
    equal(expectJson(list, 200, "list by canonical ID"), { items: [client] }, "listed client");
    const resource = `${clients}/${clientId}`;
    expectStatus(await internal.send("POST", `${resource}/rotate-secret`), 401, "rotation needs peer secret");
    expectStatus(await internal.delete(resource), 401, "deletion needs peer secret");
    expectStatus(await internal.delete(`${other}/${clientId}`, { headers }), 404, "another project cannot delete the client");
    const rotation = await internal.send("POST", `${resource}/rotate-secret`, { headers: peerAuth });
    equal(rotation.headers.get("cache-control"), "no-store", "rotation cache control");
    const rotated = expectJson(rotation, 200, "rotate confidential secret");
    equal(rotated["client"], client, "rotation preserves client");
    const newSecret = str(rotated["clientSecret"], "rotated secret");
    ok(newSecret !== secret, "rotation issues a different secret");
    const deletion = await internal.delete(resource, { headers: { ...peerAuth, "X-TerraScale-Operator": "x".repeat(300) } });
    equal(deletion.headers.get("cache-control"), "no-store", "delete cache control");
    equal(expectJson(deletion, 200, "delete client"), { deleted: true, clientId, projectId }, "deletion response");
    equal(expectJson(await internal.get(clients, { headers }), 200, "list after deletion")["items"], [], "deleted client gone");
    const audit = await h1.get(`/projects/${projectId}/audit`, { token: ownerToken });
    ok(!audit.text.includes(secret) && !audit.text.includes(newSecret), "audit excludes secrets");
    const events = arr(expectJson(audit, 200, "operator audit")["items"], "audit entries")
      .map((entry) => obj(entry, "audit entry")).filter((entry) => entry["targetId"] === clientId);
    equal(events.map((event) => [event["action"], event["actorType"], event["actorLabel"]]), [
      ["oauth_client.deleted", "system", "orchestrator"],
      ["oauth_client.secret_rotated", "system", "orchestrator"],
      ["oauth_client.created", "system", "deploy-01"],
    ], "bounded operator attribution");
  });

  await step("analytics answers the same numbers on gru-1 and fra-1 with every node covered", async () => {
    const projectBase = dbBase.slice(0, dbBase.lastIndexOf("/databases/"));
    const read = async (http: HttpClient, name: string): Promise<JsonObject> => {
      const body = expectJson(await http.get(`${projectBase}/analytics?range=24h&database=main`, { token }), 200, `analytics on ${name}`);
      const coverage = obj(body["coverage"], `${name} coverage`);
      equal(coverage["complete"], true, `${name} covers every node`);
      return { totals: body["totals"], series: body["series"], endpoints: body["endpoints"], nodes: coverage["nodes"] };
    };
    let onGru: JsonObject = {};
    let onFra: JsonObject = {};
    await eventually("gru-1 and fra-1 answer identical analytics", 5_000, async () => {
      onGru = await read(h1, "gru-1");
      onFra = await read(h2, "fra-1");
      equal(onFra, onGru, "fra-1 and gru-1 answer identical analytics");
    });
    equal(arr(onGru["nodes"], "coverage.nodes").map((node) => str(obj(node, "node")["node"], "node.node")), ["fra-1", "gru-1"], "both nodes contribute");
    const totals = obj(onGru["totals"], "analytics totals");
    for (const group of ["series", "endpoints"]) {
      const rows = arr(onGru[group], group).map((entry) => obj(entry, group));
      const sum = (field: string) => rows.reduce((value, row) => value + num(row[field], field), 0);
      equal(sum("requests"), totals["requests"], `${group} accounts for all requests`);
      equal(sum("errors"), num(totals["status4xx"], "4xx") + num(totals["status5xx"], "5xx"), `${group} accounts for all errors`);
      equal(sum("bytesOut"), totals["bytesOut"], `${group} accounts for all response bytes`);
    }
    const documents = arr(onGru["endpoints"], "endpoints").map((entry, i) => obj(entry, `endpoints[${i}]`)).find((entry) => entry["endpointGroup"] === "documents");
    equal(documents === undefined ? 0 : num(documents["requests"], "documents.requests"), 4, "document calls served by both nodes are all counted");
  });

  await step("concurrent PATCHes of one document on gru-1 and fra-1 converge to byte-identical bodies", async () => {
    expectJson(remember(await h1.post(`${dbBase}/collections`, { name: "lww", mode: "Schemaless" }, { token })), 201, "POST lww");
    expectJson(remember(await h1.post(`${dbBase}/collections/lww/documents`, { id: "contested", base: true }, { token })), 201, "insert contested");
    const doc = `${dbBase}/collections/lww/documents/contested`;
    expectJson(await h2.get(doc, { token, headers: { [bookmarkHeader]: bookmark } }), 200, "causal read contested on fra-1");
    for (let round = 0; round < 4; round++) {
      const [onGru, onFra] = await Promise.all([
        h1.send("PATCH", doc, { token, json: { same: `gru-${round}`, gru: round } }),
        h2.send("PATCH", doc, { token, json: { same: `fra-${round}`, fra: round } }),
      ]);
      expectJson(onGru, 200, `PATCH round ${round} on gru-1`);
      expectJson(onFra, 200, `PATCH round ${round} on fra-1`);
    }
    const bodies = async (): Promise<readonly [string, string]> => {
      const [onGru, onFra] = await Promise.all([h1.get(doc, { token }), h2.get(doc, { token })]);
      expectStatus(onGru, 200, "GET contested on gru-1");
      expectStatus(onFra, 200, "GET contested on fra-1");
      return [onGru.text, onFra.text];
    };
    const converged = await eventually("gru-1 and fra-1 agree on contested", 10_000, async () => {
      const [onGru, onFra] = await bodies();
      equal(onFra, onGru, "fra-1 body and updatedAt equal gru-1 byte for byte");
      return onGru;
    }, 50);
    equal(await bodies(), [converged, converged], "both nodes stay on the converged body");
  });

  await step("API key revoked on gru-1 is rejected by fra-1 once replicated, not after the cache age", async () => {
    const projectBase = dbBase.slice(0, dbBase.lastIndexOf("/databases/"));
    const created = expectJson(await h1.post(`${projectBase}/keys`, { name: "repl-key", scopes: ["read"] }, { token }), 201, "create key on gru-1");
    const keyId = str(obj(created["key"], "created.key")["id"], "key.id");
    const secret = str(created["secret"], "key secret");
    await eventually("fra-1 accepts the replicated key", 10_000, async () => {
      expectJson(await h2.get(`${projectBase}/databases`, { token: secret }), 200, "key reads on fra-1");
    });
    expectJson(await h2.get(`${projectBase}/databases`, { token: secret }), 200, "key served again on fra-1");
    expectJson(await h1.delete(`${projectBase}/keys/${keyId}`, { token }), 200, "revoke key on gru-1");
    await eventually("fra-1 rejects the revoked key", 5_000, async () => {
      expectStatus(await h2.get(`${projectBase}/databases`, { token: secret }), 401, "revoked key rejected on fra-1");
    });
  });

  await step("write-then-delete in one transaction stays deleted on every node and after unique release", async () => {
    const read = (http: HttpClient, id: string): Promise<HttpResponse> =>
      http.get(`${dbBase}/collections/par/documents/${id}`, { token, headers: { [bookmarkHeader]: bookmark } });
    const tx = async (operations: JsonObject[], label: string): Promise<void> => {
      expectJson(remember(await h1.post(`${dbBase}/transactions`, { operations }, { token })), 200, label);
    };
    expectJson(remember(await h1.post(`${dbBase}/collections`, { name: "par", mode: "Schemaless" }, { token })), 201, "POST par");
    expectJson(remember(await h1.post(`${dbBase}/collections/par/indexes`, { name: "u_unique", fields: ["u"], unique: true }, { token })), 201, "POST par unique index");
    await tx([{ op: "Upsert", collection: "par", id: "x_tx", data: { x: 1 } }, { op: "Delete", collection: "par", id: "x_tx" }], "tx upsert+delete x_tx");
    await tx([{ op: "Upsert", collection: "par", id: "x_u", data: { u: "k" } }, { op: "Delete", collection: "par", id: "x_u" }], "tx upsert+delete x_u");
    await tx([{ op: "Create", collection: "par", id: "y", data: { u: "k" } }], "tx create y with released u");
    await tx([{ op: "Upsert", collection: "par", id: "y", data: { u: "k2" } }], "tx move y off u");
    expectStatus(await read(h1, "x_u"), 404, "x_u stays deleted on gru-1 after its unique value is released");
    equal(obj(expectJson(await read(h2, "y"), 200, "causal read y on fra-1")["data"], "y.data")["u"], "k2", "y moved on fra-1");
    expectStatus(await read(h2, "x_tx"), 404, "x_tx deleted on fra-1");
    expectStatus(await read(h2, "x_u"), 404, "x_u deleted on fra-1");
  });

  const internal = [new HttpClient(str(n1.internalUrl, "gru-1 internal")), new HttpClient(str(n2.internalUrl, "fra-1 internal"))];
  const peerCount = async (http: HttpClient): Promise<number> =>
    arr(expectJson(await http.get("/internal/replication/status", { headers: peerAuth }), 200, "replication status")["peers"], "status.peers").length;
  const linked = fs.readFileSync(peersFile, "utf8");
  const linkedPeers = await peerCount(internal[0] as HttpClient);
  const setPeers = async (content: string, expected: number): Promise<void> => {
    fs.writeFileSync(peersFile, content);
    await eventually(`peers file applied (${expected} peers)`, 10_000, async () => {
      for (const http of internal) {
        equal(await peerCount(http), expected, "peer count");
      }
    }, 50);
  };

  await step("refresh token redeemed on gru-1 and fra-1 ends with its family revoked on both", async () => {
    const projectBase = dbBase.slice(0, dbBase.lastIndexOf("/databases/"));
    const redirectUri = "https://app.example.com/callback";
    const created = expectJson(await h1.post(`${projectBase}/oauth/clients`, { name: "repl-app", redirectUris: [redirectUri] }, { token }), 201, "create OAuth client on gru-1");
    const clientId = str(obj(created["client"], "created.client")["clientId"], "client.clientId");
    const session = { token, headers: { cookie: `ts_session=${token}` }, redirect: "manual" as const };
    const login = async (): Promise<string> => {
      const verifier = randomBytes(32).toString("base64url");
      const challenge = createHash("sha256").update(verifier).digest("base64url");
      const query = new URLSearchParams({ response_type: "code", client_id: clientId, redirect_uri: redirectUri, scope: "openid offline_access", state: "s", code_challenge: challenge, code_challenge_method: "S256" });
      const authorize = await h1.get(`/oauth/authorize?${query.toString()}`, session);
      equal(authorize.status, 302, "authorize redirects to consent");
      const consentPath = str(authorize.headers.get("location"), "consent location");
      const page = await h1.get(consentPath, session);
      const request = new URL(consentPath, n1.url).searchParams.get("request") ?? "";
      const csrf = /name="csrf_token" value="([^"]+)"/.exec(page.text)?.[1] ?? "";
      ok(request.length > 0 && csrf.length > 0, "consent page carries request and csrf token");
      const decided = await h1.form("/oauth/consent", { request, csrf_token: csrf, decision: "approve" }, session);
      equal(decided.status, 302, "consent approve redirects with code");
      const code = new URL(str(decided.headers.get("location"), "code location")).searchParams.get("code") ?? "";
      const issued = expectJson(await h1.form("/oauth/token", { grant_type: "authorization_code", code, redirect_uri: redirectUri, client_id: clientId, code_verifier: verifier }), 200, "exchange code on gru-1");
      return str(issued["refresh_token"], "refresh_token");
    };
    const refresh = (http: HttpClient, refreshToken: string, scope?: string): Promise<HttpResponse> =>
      http.form("/oauth/token", { grant_type: "refresh_token", refresh_token: refreshToken, client_id: clientId, ...(scope === undefined ? {} : { scope }) });
    const probe = async (http: HttpClient, refreshToken: string): Promise<string> => {
      const body = obj((await refresh(http, refreshToken, "unsupported_probe_scope")).body, "probe body");
      return body["error"] === "invalid_scope" ? "held" : String(body["error_description"]);
    };
    const held = (http: HttpClient, name: string, refreshToken: string): Promise<void> =>
      eventually(`${name} holds the refresh token`, 10_000, async () => equal(await probe(http, refreshToken), "held", `${name} holds the token unconsumed`), 50);
    const original = await login();
    await held(h2, "fra-1", original);
    await setPeers("[]", 0);
    let lineages: string[];
    try {
      const first = await refresh(h1, original);
      const second = await refresh(h2, original);
      equal([first.status, second.status], [200, 200], "both split nodes accept the same refresh token");
      lineages = [first, second].map((res) => str(obj(res.body, "refresh body")["refresh_token"], "rotated refresh_token"));
    } finally {
      await setPeers(linked, linkedPeers);
    }
    const surviving = str(lineages[1], "fra-1 lineage");
    for (const [name, http] of [["gru-1", h1], ["fra-1", h2]] as const) {
      await eventually(`${name} revokes the family`, 10_000, async () => {
        equal(await probe(http, surviving), "Refresh token was revoked.", `${name} denies the reused family`);
      }, 50);
    }
    for (const [name, http] of [["gru-1", h1], ["fra-1", h2]] as const) {
      for (const candidate of [...lineages, original]) {
        equal((await refresh(http, candidate)).status, 400, `${name} rejects a token from the reused family`);
      }
    }
    const fresh = await login();
    await held(h2, "fra-1", fresh);
    expectJson(await refresh(h2, fresh), 200, "a new sign-in refreshes on fra-1");
  });

  await step("an OAuth client secret rotated on gru-1 stays the only one accepted after a rename on fra-1", async () => {
    const projectBase = dbBase.slice(0, dbBase.lastIndexOf("/databases/"));
    const created = expectJson(await h1.post(`${projectBase}/oauth/clients`, { name: "rotating-app", redirectUris: ["https://app.example.com/callback"], isPublic: false }, { token }), 201, "create confidential OAuth client on gru-1");
    const clientId = str(obj(created["client"], "created.client")["clientId"], "client.clientId");
    const original = str(created["clientSecret"], "client secret");
    const accepted = async (http: HttpClient, secret: string): Promise<boolean> =>
      (await http.form("/oauth/token", { grant_type: "refresh_token", refresh_token: "unknown", client_id: clientId, client_secret: secret })).status === 400;
    await eventually("fra-1 accepts the original secret", 10_000, async () => ok(await accepted(h2, original), "fra-1 holds the client"), 50);
    await setPeers("[]", 0);
    let rotated: string;
    try {
      rotated = str(expectJson(await h1.post(`${projectBase}/oauth/clients/${clientId}/rotate-secret`, {}, { token }), 200, "rotate secret on gru-1")["clientSecret"], "rotated secret");
      expectJson(await h2.send("PATCH", `${projectBase}/oauth/clients/${clientId}`, { token, json: { name: "renamed-app" } }), 200, "rename client on fra-1 after the rotation");
    } finally {
      await setPeers(linked, linkedPeers);
    }
    for (const [name, http] of [["gru-1", h1], ["fra-1", h2]] as const) {
      await eventually(`${name} accepts only the rotated secret`, 10_000, async () => {
        equal([await accepted(http, rotated), await accepted(http, original)], [true, false], `${name} rotated and original secret`);
      }, 50);
    }
  });

  await step("a wrong password on fra-1 during a split cannot undo a password change made on gru-1", async () => {
    const login = (http: HttpClient, password: string): Promise<HttpResponse> => http.post("/auth/login", { email: accountEmail, password });
    const systemLog = async (http: HttpClient): Promise<{ last: number; pulled: number }> => {
      const databases = arr(expectJson(await http.get("/internal/replication/status", { headers: peerAuth }), 200, "replication status")["databases"], "status.databases");
      const system = obj(databases.find((db) => obj(db, "database")["databaseKey"] === "_system"), "_system status");
      const cursors = arr(system["peerCursors"], "_system.peerCursors");
      return { last: num(system["lastSeq"], "_system.lastSeq"), pulled: cursors.length === 1 ? num(obj(cursors[0], "cursor")["lastSeq"], "cursor.lastSeq") : -1 };
    };
    await setPeers("[]", 0);
    try {
      expectJson(await h1.post("/auth/password", { currentPassword: "correct-horse-battery-staple", newPassword: "replicated-password-2" }, { token }), 200, "change password on gru-1");
      expectStatus(await login(h2, "wrong-password"), 401, "wrong password on fra-1");
    } finally {
      await setPeers(linked, linkedPeers);
    }
    await eventually("both nodes hold each other's _system writes", 10_000, async () => {
      const [gru, fra] = await Promise.all(internal.map(systemLog));
      ok(gru !== undefined && fra !== undefined && gru.pulled >= fra.last && fra.pulled >= gru.last, "_system converged");
    }, 50);
    for (const [name, http] of [["gru-1", h1], ["fra-1", h2]] as const) {
      expectStatus(await login(http, "replicated-password-2"), 200, `new password on ${name}`);
    }
  });

  await step("file uploaded on gru-1 reads back byte-identical on fra-1 with causal bookmark", async () => {
    const bucket = `${dbBase.slice(0, dbBase.indexOf("/databases/"))}/buckets/replicated`;
    const payload = randomBytes(64 * 1024);
    const createdBucket = await h1.post(bucket.slice(0, bucket.lastIndexOf("/")), { name: "replicated" }, { token });
    expectJson(createdBucket, 201, "POST bucket on gru-1");
    const bucketBookmark = str(createdBucket.headers.get(bookmarkHeader), "POST bucket bookmark");
    const putFromFra = await h2.send("PUT", `${bucket}/objects/docs/from-fra.bin`, {
      token,
      body: payload,
      headers: { [bookmarkHeader]: bucketBookmark },
    });
    expectJson(putFromFra, 200, "immediate PUT object on fra-1 with bucket bookmark");
    equal(putFromFra.headers.get("x-terrascale-bookmark-status"), "reached", "bucket bookmark reached on fra-1");
    const putFromGru = await h1.send("PUT", `${bucket}/objects/docs/a.bin`, { token, body: payload });
    expectJson(putFromGru, 200, "PUT object on gru-1");
    const objectBookmark = str(putFromGru.headers.get(bookmarkHeader), "PUT object bookmark");
    const got = await h2.binary(`${bucket}/objects/docs/a.bin`, token, { [bookmarkHeader]: objectBookmark });
    equal(got.status, 200, "immediate GET object on fra-1 with object bookmark");
    equal(got.headers.get("x-terrascale-bookmark-status"), "reached", "object bookmark reached on fra-1");
    ok(got.bytes.equals(payload), "fra-1 bytes match the gru-1 upload");
  });

  await step("bucket deleted and recreated on fra-1 converges on gru-1 without old objects", async () => {
    const projectBase = dbBase.slice(0, dbBase.indexOf("/databases/"));
    const bucket = `${projectBase}/buckets/replicated`;
    const payload = randomBytes(4 * 1024);
    expectJson(await h2.delete(bucket, { token }), 200, "DELETE bucket on fra-1");
    expectJson(await h2.post(`${projectBase}/buckets`, { name: "replicated" }, { token }), 201, "recreate bucket on fra-1");
    expectJson(await h2.send("PUT", `${bucket}/objects/docs/b.bin`, { token, body: payload }), 200, "PUT object in recreated bucket on fra-1");
    await eventually("gru-1 converges on the recreated bucket", 3_000, async () => {
      const listed = expectJson(await h1.get(`${bucket}/objects`, { token }), 200, "list objects on gru-1");
      const keys = arr(listed["items"], "items").map((item, i) => str(obj(item, `items[${i}]`)["key"], `items[${i}].key`));
      equal(keys, ["docs/b.bin"], "gru-1 objects after delete and recreate");
      const got = await h1.binary(`${bucket}/objects/docs/b.bin`, token);
      equal(got.status, 200, "GET recreated object on gru-1");
      ok(got.bytes.equals(payload), "gru-1 bytes match the fra-1 upload");
    });
    equal((await h1.binary(`${bucket}/objects/docs/a.bin`, token)).status, 404, "deleted object stays gone on gru-1");
  });

  await step("an API key a removed member creates on fra-1 during a split stops working on both nodes after the heal", async () => {
    const projectBase = dbBase.slice(0, dbBase.lastIndexOf("/databases/"));
    const memberEmail = `repl-member-${randomBytes(4).toString("hex")}@example.com`;
    const member = expectJson(await h1.post("/auth/register", { email: memberEmail, password: "correct-horse-battery-staple", name: "Member" }), 201, "register member on gru-1");
    const memberToken = str(member["token"], "member token");
    await verifyAccount(memberEmail, memberToken);
    const memberId = str(obj(member["user"], "member.user")["id"], "member id");
    const invited = expectJson(await h1.post(`${projectBase}/members/invite`, { email: memberEmail, role: "admin" }, { token }), 201, "invite member");
    expectJson(await h1.post("/projects/invites/accept", { token: str(invited["token"], "invite token") }, { token: memberToken }), 200, "member accepts");
    await eventually("fra-1 sees the member", 10_000, async () => expectStatus(await h2.get(`${projectBase}/keys`, { token: memberToken }), 200, "member lists keys on fra-1"), 50);
    let secret = "";
    await setPeers("[]", 0);
    try {
      expectJson(await h1.delete(`${projectBase}/members/${memberId}`, { token }), 200, "owner removes member on gru-1");
      secret = str(expectJson(await h2.post(`${projectBase}/keys`, { name: "made-during-split" }, { token: memberToken }), 201, "member creates a key on fra-1")["secret"], "key secret");
      expectStatus(await h2.get(`${projectBase}/databases`, { token: secret }), 200, "the key works on fra-1 before the heal");
    } finally {
      await setPeers(linked, linkedPeers);
    }
    for (const [name, http] of [["gru-1", h1], ["fra-1", h2]] as const) {
      await eventually(`${name} refuses the key`, 10_000, async () => expectStatus(await http.get(`${projectBase}/databases`, { token: secret }), 401, `${name} refuses the removed member's key`), 50);
    }
  });

  await step("restarted peer serves writes it missed on its first read (change index walk + read gate)", async () => {
    await n2.stop();
    await write(h1, { id: "o_offline", from: "gru-while-fra-down" });
    const index = expectJson(await new HttpClient(str(n1.internalUrl, "gru-1 internal")).get("/internal/replication/index?since=0", { headers: peerAuth }), 200, "gru-1 change index");
    ok(arr(index["rows"], "index.rows").some((row) => num(obj(row, "index row")["lastSeq"], "row.lastSeq") > 0), "gru-1 change index lists the written database");
    n2.start();
    await n2.waitReady(30_000);
    equal(await docIds(h2, dbBase, token, ""), ["o_fra", "o_gru", "o_offline"], "fra-1 first read after restart");
    const status = expectJson(await new HttpClient(str(n2.internalUrl, "fra-1 internal")).get("/internal/replication/status", { headers: peerAuth }), 200, "fra-1 status");
    equal(obj(status["convergence"], "status.convergence")["initialSyncComplete"], true, "fra-1 reports initial sync complete");
  });

  await step("acknowledged write on gru-1 survives SIGKILL and reaches fra-1 after the restart", async () => {
    const internal = [n1, n2].map((node) => new HttpClient(str(node.internalUrl, `${node.spec.name} internal`)));
    const peersSeen = (expected: number): Promise<void> =>
      eventually(`every node sees ${expected} peers`, 10_000, async () => {
        for (const http of internal) {
          equal(arr(expectJson(await http.get("/internal/replication/status", { headers: peerAuth }), 200, "replication status")["peers"], "status.peers").length, expected, "peer count");
        }
      }, 50);
    const doc = `${dbBase}/collections/durable/documents/d_crash`;
    const created = await h1.post(`${dbBase}/collections`, { name: "durable", mode: "Schemaless" }, { token });
    expectJson(created, 201, "POST durable");
    const collectionBookmark = str(created.headers.get(bookmarkHeader), "durable collection bookmark");
    const baseline = await h2.post(`${dbBase}/collections/durable/query`, { limit: 1 }, { token, headers: { [bookmarkHeader]: collectionBookmark } });
    equal(expectJson(baseline, 200, "durable on fra-1 before partition")["items"], [], "fra-1 starts with an empty durable collection");
    const linked = fs.readFileSync(peersFile, "utf8");
    fs.writeFileSync(peersFile, "[]");
    let acked: JsonObject;
    try {
      await peersSeen(0);
      acked = expectJson(await h1.post(`${dbBase}/collections/durable/documents`, { id: "d_crash", from: "gru-before-kill", n: 1 }, { token }), 201, "insert d_crash on gru-1");
      equal((await n1.kill()).signal, "SIGKILL", "gru-1 ended by SIGKILL");
      n1.start();
      await n1.waitReady(30_000);
      equal(expectJson(await h1.get(doc, { token }), 200, "d_crash on restarted gru-1"), acked, "restarted gru-1 serves the acknowledged body");
      expectStatus(await h2.get(doc, { token }), 404, "fra-1 has not received d_crash while partitioned");
    } finally {
      fs.writeFileSync(peersFile, linked);
    }
    await peersSeen(1);
    await eventually("fra-1 pulls d_crash from the restarted gru-1", 15_000, async () => {
      equal(expectJson(await h2.get(doc, { token }), 200, "d_crash on fra-1"), acked, "fra-1 holds the acknowledged body");
    });
  });

  await step("fra-1 live stream follows gru-1 writes (vv) and backup restore epoch", async () => {
    const orders = new Mirror();
    const mirrors = { orders };
    const stream = await SseStream.open(n2.url, `${dbBase}/live`, { token, json: { queries: { orders: { collection: "orders", total: true } } } });
    try {
      const first = await follow(stream, "initial", mirrors, () => true);
      equal(orders.ids(), ["o_fra", "o_gru", "o_offline"], "fra-1 live initial rows");
      const liveMetrics = expectJson(await new HttpClient(str(n2.internalUrl, "fra-1 internal")).get("/internal/metrics", { headers: peerAuth }), 200, "fra-1 internal metrics");
      ok(num(obj(liveMetrics["streams"], "metrics.streams")["live"], "streams.live") >= 1, "fra-1 counts the open live stream");
      await write(h1, { id: "o_live", from: "gru-live" });
      const remote = await follow(stream, "gru-1 write", mirrors, (f) => f.q["orders"]?.put.some((row) => row.id === "o_live") === true, 5_000);
      ok((remote.vv["gru-1"] ?? 0) > (first.vv["gru-1"] ?? 0), `w.vv[gru-1] must advance (${JSON.stringify(first.vv)} -> ${JSON.stringify(remote.vv)})`);
      const backup = expectJson(await h2.post(`${dbBase}/backups`, { label: "live-restore" }, { token }), 201, "POST backup on fra-1");
      const snapshot = { ids: orders.ids(), digest: orders.digest };
      await write(h2, { id: "o_after_backup", from: "fra" });
      await follow(stream, "post-backup write", mirrors, (f) => f.q["orders"]?.put.some((row) => row.id === "o_after_backup") === true);
      const restored = expectJson(await h2.post(`${dbBase}/backups/${str(backup["id"], "backup.id")}/restore`, {}, { token }), 200, "POST restore on fra-1");
      const epoch = num(restored["restoreEpoch"], "restoreEpoch");
      ok(epoch > remote.e, `restore epoch must advance past ${remote.e}`);
      await follow(stream, "restore epoch frame", mirrors, (f) => f.e === epoch, 5_000);
      equal({ ids: orders.ids(), digest: orders.digest }, snapshot, "live state rewound to the backup with matching digest");
    } finally {
      stream.close();
    }
  });

  await step("backup restore on fra-1 converges gru-1 to the same documents and bodies", async () => {
    const names = arr(expectJson(await h2.get(`${dbBase}/collections`, { token }), 200, "collections on fra-1")["items"], "collections.items")
      .map((item, i) => str(obj(item, `collections[${i}]`)["name"], `collections[${i}].name`))
      .sort();
    const contents = async (http: HttpClient, node: string): Promise<Record<string, unknown>> => {
      const entries = await Promise.all(names.map(async (name) => {
        const body = expectJson(await http.post(`${dbBase}/collections/${name}/query`, { limit: 1000, includeTotal: false }, { token }), 200, `query ${name} on ${node}`);
        return [name, arr(body["items"], `${name}.items on ${node}`)] as const;
      }));
      return Object.fromEntries(entries);
    };
    const restored = await contents(h2, "fra-1");
    ok(names.includes("orders") && !JSON.stringify(restored["orders"]).includes("o_after_backup"), "fra-1 holds the restored orders without o_after_backup");
    await eventually("gru-1 reaches the restored state of fra-1", 10_000, async () => {
      equal(await contents(h1, "gru-1"), restored, "gru-1 documents and bodies equal fra-1 after the restore");
    }, 100);
  });

  await step("API key rotated on gru-1 ends fra-1 change streams opened with the old secret, not at the 60 s re-check", async () => {
    const projectBase = dbBase.slice(0, dbBase.lastIndexOf("/databases/"));
    const created = expectJson(await h1.post(`${projectBase}/keys`, { name: "rotated-key", scopes: ["read"] }, { token }), 201, "create key on gru-1");
    const keyId = str(obj(created["key"], "created.key")["id"], "key.id");
    const oldSecret = str(created["secret"], "key secret");
    await eventually("fra-1 accepts the replicated key", 10_000, async () => {
      expectJson(await h2.get(`${projectBase}/databases`, { token: oldSecret }), 200, "key reads on fra-1");
    }, 50);
    const stream = await SseStream.open(n2.url, `${dbBase}/events`, { token: oldSecret });
    try {
      const started = Date.now();
      expectJson(await h1.post(`${projectBase}/keys/${keyId}/rotate`, {}, { token }), 200, "rotate key on gru-1");
      const ended = await stream.json("old-secret stream revoked on fra-1", "revoked", () => true, 3_000);
      equal(ended["reason"], "credentials_revoked", "revocation reason");
      ok(await stream.closedByServer(1_000), "fra-1 closes the stream");
      ok(Date.now() - started < 3_000, "ended within a few replication rounds, far below the 60 s re-check");
    } finally {
      stream.close();
    }
  });

  await step("per-database selectable regions: proxy, header, zero opted-out storage, validation, and SDK pinning", async () => {
    const projectBase = dbBase.slice(0, dbBase.lastIndexOf("/databases/"));
    const projectId = projectBase.slice("/projects/".length);

    expectStatus(
      await h2.post(`${projectBase}/databases`, { name: "invalid_reg", regions: ["mars"] }, { token }),
      400,
      "unknown region returns 400",
    );

    const sdkCalls: string[] = [];
    const trackedFetch: FetchLike = (input, init) => {
      sdkCalls.push(input);
      return globalThis.fetch(input, init);
    };
    const sdk = createClient({
      url: n2.url,
      token,
      regionUrls: { gru: n1.url, fra: n2.url },
      fetch: trackedFetch,
    });

    const created = await sdk.projects.createDatabase(projectId, "gru_only", { regions: ["gru"] });
    ok(created.ok, `SDK createDatabase failed: ${created.ok ? "" : created.error.message}`);
    equal(created.data.regions, ["gru"], "SDK createDatabase returns regions: ['gru']");

    const listed = await sdk.projects.listDatabases(projectId);
    ok(listed.ok, `SDK listDatabases failed: ${listed.ok ? "" : listed.error.message}`);
    const gruOnlyMeta = listed.data.find((db) => db.name === "gru_only");
    const mainMeta = listed.data.find((db) => db.name === "main");
    equal(gruOnlyMeta?.regions, ["gru"], "listDatabases exposes gru_only regions");
    equal(mainMeta?.regions, ["fra", "gru"], "listDatabases exposes default global regions for main");

    const gruOnlyBase = `${projectBase}/databases/gru_only`;
    const colRes = await h2.post(`${gruOnlyBase}/collections`, { name: "records", mode: "Schemaless" }, { token });
    expectJson(colRes, 201, "create collection via wrong-region node fra-1");
    equal(colRes.headers.get(regionsHeader), "gru", "proxied collection create carries X-TerraScale-Regions: gru");

    const writeRes = await h2.post(`${gruOnlyBase}/collections/records/documents`, { id: "br_1", country: "BR" }, { token });
    expectJson(writeRes, 201, "write document via wrong-region node fra-1");
    equal(writeRes.headers.get(regionsHeader), "gru", "proxied write carries X-TerraScale-Regions: gru");

    const readRes = await h2.get(`${gruOnlyBase}/collections/records/documents/br_1`, { token });
    const readDoc = expectJson(readRes, 200, "read document via wrong-region node fra-1");
    equal(obj(readDoc["data"], "br_1.data")["country"], "BR", "proxied read returns document data");
    equal(readRes.headers.get(regionsHeader), "gru", "proxied read carries X-TerraScale-Regions: gru");
    ok((readRes.headers.get("cache-control") ?? "").includes("no-store"), "proxied wrong-region read sets no-store");

    const detailsRes = await h2.get(gruOnlyBase, { token });
    const details = expectJson(detailsRes, 200, "GET database via wrong-region node fra-1");
    equal(details["regions"], ["gru"], "GET database exposes regions");
    equal(detailsRes.headers.get(regionsHeader), "gru", "proxied GET database carries X-TerraScale-Regions: gru");

    sdkCalls.length = 0;
    const records = sdk.db(projectId, "gru_only").collection<{ country: string }>("records");
    const firstSdkRead = await records.get("br_1");
    ok(firstSdkRead.ok, `first SDK read failed: ${firstSdkRead.ok ? "" : firstSdkRead.error.message}`);
    equal(firstSdkRead.data.data.country, "BR", "first SDK read via fra-1 proxy returns BR");
    const secondSdkRead = await records.get("br_1");
    ok(secondSdkRead.ok, `second SDK read failed: ${secondSdkRead.ok ? "" : secondSdkRead.error.message}`);
    equal(secondSdkRead.data.data.country, "BR", "second SDK read pinned to gru-1 returns BR");
    ok(sdkCalls[0]?.startsWith(n2.url) === true, `first SDK read hits configured base url (${String(sdkCalls[0])})`);
    ok(sdkCalls[1]?.startsWith(n1.url) === true, `second SDK read pins directly to gru origin (${String(sdkCalls[1])})`);

    await delay(600);
    const dbKey = `p_${projectId}_gru_only`;
    equal(findFilesContaining(n2.spec.dataDir, dbKey), [], "opted-out region fra-1 stores zero SQLite files for gru_only");
    ok(findFilesContaining(n1.spec.dataDir, dbKey).length > 0, "owning region gru-1 holds SQLite file for gru_only");
    const fraStatus = expectJson(await new HttpClient(str(n2.internalUrl, "fra-1 internal")).get("/internal/replication/status", { headers: peerAuth }), 200, "fra-1 replication status");
    const fraKeys = arr(fraStatus["databases"], "fra status.databases").map((entry, i) => str(obj(entry, `db[${i}]`)["databaseKey"], "databaseKey"));
    ok(!fraKeys.includes(dbKey), "fra-1 replication status never includes gru_only");
  });

  await step("multi-region Wasm app: deploy via fra-1, reject placement change, cross-node read/invoke, delete via fra-1", async () => {
    const app = `${dbBase.slice(0, dbBase.lastIndexOf("/databases/"))}/apps/mesh`;
    const component = (await buildStarter()).toString("base64");
    const deployed = expectJson(await h2.post(`${app}/deploy`, { component, placement: { regions: ["gru", "fra"], primaryRegion: "gru" } }, { token }), 200, "deploy multi-region app via fra-1");
    let deleted = false;
    try {
      const version = str(deployed["version"], "mesh.version");
      const origin = new URL(str(deployed["url"], "mesh.url"));
      const changed = expectJson(await h2.post(`${app}/deploy`, { component, placement: { regions: ["gru"], primaryRegion: "gru" } }, { token }), 409, "reject placement change");
      equal(changed["code"], "app_placement_changed", "placement change error code");
      equal(expectJson(await h1.get(app, { token }), 200, "get app on gru-1")["version"], version, "gru-1 app version");
      equal(expectJson(await h2.get(app, { token }), 200, "get app on fra-1")["version"], version, "fra-1 app version");
      const invoked = expectJson(await h2.post(`${app}/invoke`, { path: "/api/results", body: "" }, { token }), 200, "invoke app via fra-1");
      equal([invoked["status"], invoked["body"], invoked["version"]], [404, "Not found", version], "cross-node invoke on primary");
      const response = await new Promise<IncomingMessage>((resolve, reject) => {
        request(`${n2.url}/api/results`, { method: "GET", headers: { Host: origin.host }, signal: AbortSignal.timeout(15_000) }, resolve).on("error", reject).end();
      });
      const body = await text(response);
      equal(response.statusCode, 200, `GET /api/results on fra-1: ${body.slice(0, 200)}`);
      equal([response.headers["x-app-version"], response.headers["x-app-region"], response.headers["x-app-primary-region"]], [version, "fra", "gru"], "fra-1 regional read headers");
      equal(JSON.parse(body), { coffee: 0, tea: 0, total: 0 }, "fra-1 read payload");
      expectJson(await h2.delete(app, { token }), 200, "delete app via fra-1");
      deleted = true;
      expectStatus(await h1.get(app, { token }), 404, "deleted app gone on gru-1");
      expectStatus(await h2.get(app, { token }), 404, "deleted app gone on fra-1");
    } finally {
      if (!deleted) {
        await h2.delete(app, { token });
      }
    }
  });

  await step("project email rejects unconfigured projects with 503 and delivers configured capture mail via queue", async () => {
    const projectBase = dbBase.slice(0, dbBase.lastIndexOf("/databases/"));
    const unavailable = expectJson(await h2.post(`${projectBase}/email`, { key: "unconfigured:1", to: "user@example.com", subject: "Hello", text: "Hi" }, { token }), 503, "unconfigured project email returns 503");
    equal(unavailable["code"], "project_email_unavailable", "unconfigured project email error code");
    const queued = expectJson(await h2.post(`/projects/${platformProjectId}/email`, { key: "welcome:1", to: "dest@example.com", subject: "Project mail", text: "Delivered via queue" }, { token: platformOwnerToken }), 200, "enqueue configured project email via fra-1");
    const mailId = str(queued["id"], "mail.id");
    await eventually("project email captured and completed", 5_000, async () => {
      const status = expectJson(await h1.get(`/projects/${platformProjectId}/queues/ts-email/jobs/${mailId}`, { token: platformOwnerToken }), 200, "read email job");
      equal(status["status"], "completed", "email job completed");
      const files = fs.readdirSync(projectMailDir).filter((file) => file.endsWith(".json")).sort();
      ok(files.length > 0, "captured project mail file exists");
      const captured = obj(JSON.parse(fs.readFileSync(path.join(projectMailDir, str(files[0], "captured file")), "utf8")), "captured project mail");
      equal([captured["to"], captured["subject"], captured["text"]], ["dest@example.com", "Project mail", "Delivered via queue"], "captured project mail contents");
    }, 100);
  });
}
