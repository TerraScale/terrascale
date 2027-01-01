import { checkRegionalRelay } from "./regional-relay.ts";
import { checkFreshGrantElsewhere, checkOAuthRevocation, oauthLogin } from "./oauth.ts";
import { checkInternalProjects } from "../internal-projects.ts";
import { execFileSync } from "node:child_process";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { createClient, type FetchLike } from "../../../sdk/ts/dist/index.js";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { insertThroughConsole, slowWriteThroughOtherRegion } from "../dashboard-replication.ts";
import { expectJson, expectStatus, HttpClient, type HttpResponse } from "../http.ts";
import { follow, Mirror } from "../live-wire.ts";
import { linkToken, waitForMail } from "../mail.ts";
import type { Step } from "../runner.ts";
import { upgradeToPro } from "./files-billing.ts";
import { removedTenantCount, tenantsBadge } from "./tenant-count.ts";
import { renamedInEveryRegion } from "./tenant-rename.ts";
import { keyChangeAcrossNodes } from "./tenant-keys.ts";
import { serverFeatures, serverLimits, PLATFORM_OWNER_EMAIL, reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";
import { checkProxiedRead } from "./read-cdn.ts";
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
  const sharedEnv = {
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
    TS_MASTER_KEY_FILE: writeSecret("master_key", masterKey),
    TS_PEER_SECRET_FILE: writeSecret("peer_secret", peerSecret),
    TS_EDGE_READ_SIGNING_KEY: serverFeatures.edgeReadSigningKey,
    TS_OPLOG_COMPRESSION: "zstd",
    TS_REPLICATION_INTERVAL_MS: "250", TS_REGION_PROXY_READ_LIMIT_MS: "4000",
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_OIDC_ISSUER: "http://repl-cluster.test",
    TS_PLATFORM_OWNER_EMAIL: PLATFORM_OWNER_EMAIL,
    TS_SMTP_CAPTURE_DIR: path.join(root, "mail"),
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_PLATFORM_SPLIT: "true",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
  };
  fs.mkdirSync(sharedEnv.TS_SMTP_CAPTURE_DIR);
  const makeNode = (name: string, region: string, port: number, internalPort: number): ClusterNode => {
    const dataDir = path.join(root, `${name}-data`);
    fs.mkdirSync(dataDir, { recursive: true });
    const env = { ...sharedEnv, TS_INTERNAL_PORT: String(internalPort), };
    const node = new ClusterNode(binary, dotnetRoot, { name, region, port, internalPort, dataDir, env });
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
    await Promise.all([n1.waitReady(startLimitMs), n2.waitReady(startLimitMs)]);
    const i1Http = new HttpClient(str(n1.internalUrl, "gru-1 internal"));
    expectStatus(await h1.get("/internal/replication/status", { headers: peerAuth }), 404, "public port rejects internal route");
    expectStatus(await i1Http.get("/internal/replication/status"), 401, "internal port requires peer secret");
    expectJson(await i1Http.get("/internal/replication/status", { headers: peerAuth }), 200, "internal status with peer secret");
    expectStatus(await h1.get("/internal/metrics", { headers: peerAuth }), 404, "public port rejects internal metrics");
    const metrics = expectJson(await i1Http.get("/internal/metrics", { headers: peerAuth }), 200, "internal metrics with peer secret");
    expectStatus(await h1.get("/internal/errors", { headers: peerAuth }), 404, "public port rejects error reports");
    expectStatus(await i1Http.get("/internal/errors"), 401, "error reports require peer authentication");
    const errors = expectJson(await i1Http.get("/internal/errors", { headers: peerAuth }), 200, "orchestrator error report");
    equal(errors["service"], "terrascale", "report identifies the service");
    ok(str(errors["version"], "release").length > 0 && str(errors["bootId"], "boot id").length > 0, "report identifies the release and process");
    arr(errors["groups"], "error groups");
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
  let accountId = "";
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
    accountId = str(obj(expectJson(reg, 201, "registered")["user"], "user")["id"], "owner");
    await upgradeToPro(h1, accountId);
    const projectId = str(expectJson(remember(await h1.post("/projects", { name: "repl" }, { token })), 201, "POST project")["id"], "project.id");
    dbBase = `/projects/${projectId}/databases/main`;
    expectJson(remember(await h1.post(`/projects/${projectId}/databases`, { name: "main" }, { token })), 201, "POST main");
    const origin = expectJson(await new HttpClient(str(n1.internalUrl, "gru-1 internal")).get(`/internal/replication/index?key=p_${projectId}_main`, { headers: peerAuth }), 200, "gru-1 holds main at creation");
    ok(origin["certain"] === true && arr(origin["rows"], "origin.rows").length === 1, "gru-1 holds an empty copy of main as soon as it is created");
    expectJson(remember(await h1.post(`${dbBase}/collections`, { name: "orders", mode: "Schemaless", description: "Pending" }, { token })), 201, "POST orders");
    bookmark = await insertThroughConsole(h1, h2, token, projectId);
    const seenOnFra = expectJson(await h2.get(`${dbBase}/collections/orders/documents/o_gru`, { token, headers: { [bookmarkHeader]: bookmark } }), 200, "causal read on fra-1");
    equal(obj(seenOnFra["data"], "o_gru.data")["from"], "gru", "o_gru on fra-1");
    expectJson(remember(await h2.send("PUT", `${dbBase}/collections/orders/description`, { token, json: { description: "Shipped", expectedDescription: "Pending" } })), 200, "edit replicated description");
    await write(h2, { id: "o_fra", from: "fra" });
    const seenOnGru = expectJson(await h1.get(`${dbBase}/collections/orders/documents/o_fra`, { token, headers: { [bookmarkHeader]: bookmark } }), 200, "causal read on gru-1");
    equal(expectJson(await h1.get(`${dbBase}/collections/orders`, { token, headers: { [bookmarkHeader]: bookmark } }), 200, "orders on gru")["description"], "Shipped", "description replicated back to gru");
    equal(obj(seenOnGru["data"], "o_fra.data")["from"], "fra", "o_fra on gru-1");
  });

  await step("only authenticated peers can manage platform OAuth clients and see each new secret once", async () => {
    const internal = new HttpClient(str(n1.internalUrl, "gru-1 internal"));
    const projectId = "00000000000000000000000001";
    const clients = "/internal/projects/platform/oauth/clients";
    const canonical = `/internal/projects/${projectId}/oauth/clients`;
    const other = `/internal${dbBase.slice(0, dbBase.lastIndexOf("/databases/"))}/oauth/clients`;
    const headers = { ...peerAuth, "X-TerraScale-Operator": "deploy-01" };
    const request = { name: "peer-app", redirectUris: ["https://app.example.com/callback"], isPublic: false };
    expectStatus(await h1.get(clients, { headers }), 404, "public port hides OAuth clients");
    expectStatus(await internal.get(clients), 401, "list needs peer secret before project lookup");
    expectStatus(await internal.get(clients, { headers }), 200, "platform OAuth ready before first login");
    const email = PLATFORM_OWNER_EMAIL;
    expectStatus(await h1.post("/auth/login/code", { email }), 202, "request platform owner code");
    const mail = await waitForMail(sharedEnv.TS_SMTP_CAPTURE_DIR, email, "sign-in code", new Set<string>());
    const code = str(/Sign-in code:\s*([0-9]{6})/.exec(mail.text)?.[1], "owner sign-in code");
    const signedIn = expectJson(await h1.post("/auth/login/code/verify", { email, code }), 200, "owner code login");
    const ownerToken = str(signedIn["token"], "platform owner token");
    platformOwnerToken = ownerToken;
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
    equal(events.map((event) => [event["action"], event["actorType"], event["actorLabel"]]), [["oauth_client.deleted", "system", "orchestrator"], ["oauth_client.secret_rotated", "system", "orchestrator"], ["oauth_client.created", "system", "deploy-01"]], "bounded operator attribution");
    await checkInternalProjects(h1, internal, peerAuth, email, ownerToken);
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

  await step("API key narrowed or revoked on gru-1 is enforced by fra-1 once replicated, not after the cache age", async () => {
    const timing = await keyChangeAcrossNodes(h1, h2, dbBase.slice(0, dbBase.lastIndexOf("/databases/")), token);
    console.log(`key change reached fra-1: narrow ${timing.narrowMs.toFixed(0)} ms, revoke ${timing.revokeMs.toFixed(0)} ms`);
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

  const relink = (content: string): Promise<void> => setPeers("[]", 0).then(() => setPeers(content, linkedPeers));
  await step("a fresh code and access token of gru-1 work on fra-1 before gru-1 has pushed them", () => checkFreshGrantElsewhere({ issuer: h1, issuerUrl: n1.url, other: h2, token, clientsPath: `${dbBase.slice(0, dbBase.lastIndexOf("/databases/"))}/oauth/clients`, losePushes: () => relink(linked.replace(`:${i2}`, ":9")), restorePushes: () => relink(linked) }));
  await step("refresh token redeemed on gru-1 and fra-1 ends with its family revoked on both", async () => {
    const projectBase = dbBase.slice(0, dbBase.lastIndexOf("/databases/"));
    const redirectUri = "https://app.example.com/callback";
    const created = expectJson(await h1.post(`${projectBase}/oauth/clients`, { name: "repl-app", redirectUris: [redirectUri] }, { token }), 201, "create OAuth client on gru-1");
    const clientId = str(obj(created["client"], "created.client")["clientId"], "client.clientId");
    const login = oauthLogin(h1, n1.url, token, clientId, redirectUri);
    const refresh = (http: HttpClient, refreshToken: string, scope?: string): Promise<HttpResponse> =>
      http.form("/oauth/token", { grant_type: "refresh_token", refresh_token: refreshToken, client_id: clientId, ...(scope === undefined ? {} : { scope }) });
    const probe = async (http: HttpClient, refreshToken: string): Promise<string> => {
      const body = obj((await refresh(http, refreshToken, "email")).body, "probe body");
      return body["error_description"] === "The specified 'scope' is invalid." ? "held" : String(body["error_description"]);
    };
    const held = (http: HttpClient, name: string, refreshToken: string): Promise<void> =>
      eventually(`${name} holds the refresh token`, 10_000, async () => equal(await probe(http, refreshToken), "held", `${name} holds the token unconsumed`), 50);
    const { refresh: original } = await login();
    await held(h2, "fra-1", original);
    await setPeers("[]", 0);
    let lineages: string[];
    try {
      const isolated = await login();
      expectJson(await h2.get("/oauth/userinfo", { token: isolated.access }), 200, "userinfo before grant replication");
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
        equal(await probe(http, surviving), "The authorization associated with the refresh token is no longer valid.", `${name} denies the reused family`);
      }, 50);
    }
    for (const [name, http] of [["gru-1", h1], ["fra-1", h2]] as const) {
      for (const candidate of [...lineages, original]) {
        equal((await refresh(http, candidate)).status, 400, `${name} rejects a token from the reused family`);
      }
    }
    const { refresh: fresh } = await login();
    await held(h2, "fra-1", fresh);
    await checkOAuthRevocation(h2, clientId, fresh, h1, login);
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
    const platformLog = async (http: HttpClient, key: string): Promise<{ last: number; pulled: number }> => {
      const databases = arr(expectJson(await http.get("/internal/replication/status", { headers: peerAuth }), 200, "replication status")["databases"], "status.databases");
      const log = obj(databases.find((db) => obj(db, "database")["databaseKey"] === key), `${key} status`);
      const cursors = arr(log["peerCursors"], `${key}.peerCursors`);
      return { last: num(log["lastSeq"], `${key}.lastSeq`), pulled: cursors.length === 1 ? num(obj(cursors[0], "cursor")["lastSeq"], "cursor.lastSeq") : -1 };
    };
    await setPeers("[]", 0);
    try {
      expectJson(await h1.post("/auth/password", { currentPassword: "correct-horse-battery-staple", newPassword: "replicated-password-2" }, { token }), 200, "change password on gru-1");
      expectStatus(await login(h2, "wrong-password"), 401, "wrong password on fra-1");
    } finally {
      await setPeers(linked, linkedPeers);
    }
    await eventually("both nodes hold each other's _auth and _system writes", 10_000, async () => {
      for (const key of ["_auth", "_system"]) {
        const [gru, fra] = await Promise.all(internal.map((http) => platformLog(http, key)));
        ok(gru !== undefined && fra !== undefined && gru.pulled >= fra.last && fra.pulled >= gru.last, `${key} converged`);
      }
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
    await n2.waitReady(startLimitMs);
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
    const created = await h1.post(`${dbBase}/collections`, { name: "durable", mode: "Schemaless", searchUndeclared: false }, { token });
    expectJson(created, 201, "POST durable");
    const collectionBookmark = str(created.headers.get(bookmarkHeader), "durable collection bookmark");
    const baseline = await h2.post(`${dbBase}/collections/durable/query`, { limit: 1 }, { token, headers: { [bookmarkHeader]: collectionBookmark } });
    equal(expectJson(baseline, 200, "durable on fra-1 before partition")["items"], [], "fra-1 starts with an empty durable collection");
    equal(expectJson(await h2.get(`${dbBase}/collections/durable`, { token }), 200, "replicated search setting")["searchUndeclared"], false, "search opt-out persists on the peer");
    const linked = fs.readFileSync(peersFile, "utf8");
    fs.writeFileSync(peersFile, "[]");
    let acked: JsonObject;
    try {
      await peersSeen(0);
      acked = expectJson(await h1.post(`${dbBase}/collections/durable/documents`, { id: "d_crash", from: "gru-before-kill", n: 1, audit: "retainedevent ".repeat(200) }, { token }), 201, "insert d_crash on gru-1");
      equal((await n1.kill()).signal, "SIGKILL", "gru-1 ended by SIGKILL");
      n1.start();
      await n1.waitReady(startLimitMs);
      equal(expectJson(await h1.get(doc, { token }), 200, "d_crash on restarted gru-1"), acked, "restarted gru-1 serves the acknowledged body");
      const key = `p_${dbBase.split("/")[2]}_main.db`;
      const file = findFilesContaining(n1.spec.dataDir, key).find(name => path.basename(name) === key);
      ok(file !== undefined, "database found after recovery");
      const format = execFileSync("sqlite3", ["-readonly", file, "SELECT hex(substr(payload,1,4)) FROM _ts_oplog WHERE collection='durable' AND doc_id='d_crash' AND typeof(payload)='blob'"], { encoding: "utf8" });
      equal(format.trim(), "54535A31", "recovered operation is stored in TSZ1 format");
      expectStatus(await h2.get(doc, { token }), 404, "fra-1 has not received d_crash while partitioned");
    } finally {
      fs.writeFileSync(peersFile, linked);
    }
    await peersSeen(1);
    await eventually("fra-1 pulls d_crash from the restarted gru-1", 15_000, async () => {
      equal(expectJson(await h2.get(doc, { token }), 200, "d_crash on fra-1"), acked, "fra-1 holds the acknowledged body");
      equal(expectJson(await h2.post(`${dbBase}/collections/durable/search`, { query: "retainedevent" }, { token }), 200, "opt-out search")["items"], [], "replication respects search coverage");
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
    equal(listed.data.find(db => db.name === "gru_only")?.regions, ["gru"], "listDatabases exposes gru_only regions");
    equal(listed.data.find(db => db.name === "main")?.regions, ["fra", "gru"], "listDatabases exposes default global regions for main");

    const gruOnlyBase = `${projectBase}/databases/gru_only`;
    const colRes = await h2.post(`${gruOnlyBase}/collections`, { name: "records", mode: "Schemaless" }, { token });
    expectJson(colRes, 201, "create collection via wrong-region node fra-1");
    equal(colRes.headers.get(regionsHeader), "gru", "proxied collection create carries X-TerraScale-Regions: gru");

    const writeRes = await h2.post(`${gruOnlyBase}/collections/records/documents`, { id: "br_1", country: "BR", text: "shipping ".repeat(180) }, { token });
    expectJson(writeRes, 201, "write document via wrong-region node fra-1"); equal(writeRes.headers.get(regionsHeader), "gru", "proxied write carries X-TerraScale-Regions: gru");
    await slowWriteThroughOtherRegion(n2.url, gruOnlyBase, token, h1);

    const readRes = await h2.get(`${gruOnlyBase}/collections/records/documents/br_1`, { token });
    equal(obj(expectJson(readRes, 200, "read via fra-1")["data"], "br_1.data")["country"], "BR", "proxied read returns document data");
    equal(readRes.headers.get(regionsHeader), "gru", "proxied read carries X-TerraScale-Regions: gru");
    ok((readRes.headers.get("cache-control") ?? "").includes("no-store"), "proxied wrong-region read sets no-store");
    await checkProxiedRead(h2, projectId, `${gruOnlyBase}/collections/records`, token);

    const detailsRes = await h2.get(gruOnlyBase, { token });
    equal(expectJson(detailsRes, 200, "GET via fra-1")["regions"], ["gru"], "GET database exposes regions");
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

    for (const [writer, client, from, to] of [[h1, h2, "gru", "fra-1"], [h2, h1, "fra", "gru-1"]] as const) {
      expectJson(await writer.post(`${projectBase}/databases/main/collections/orders/documents`, { id: `lag_${from}`, region: from }, { token }), 201, `write on ${from} for lag`);
      const lag = await eventually(`${to} measures replication delay from ${from}`, 12_000, async () => {
        const listed = await client.get("/regions");
        expectStatus(listed, 200, `GET /regions on ${to}`);
        const replication = obj(arr(listed.body, `${to} regions`).map((entry, i) => obj(entry, `${to} region[${i}]`)).find((entry) => entry["region"] === from)?.["replication"], `${to} replication lag from ${from}`);
        ok(num(replication["samples"], "samples") >= 1, `${to} measured changes pushed from ${from}`);
        return replication;
      }, 250);
      ok(num(lag["p95Ms"], "p95Ms") >= num(lag["p50Ms"], "p50Ms") && num(lag["windowSeconds"], "windowSeconds") <= 300 && num(lag["behindMs"], "behindMs") >= 0 && num(obj(lag["transport"], "transport")["roundTripP50Ms"], "roundTripP50Ms") >= 0, `${to} reports delay over the covered window, backlog age, and transport to ${from} apart`);
    }
  });

  const nodesByName = [["gru-1", h1], ["fra-1", h2]] as const;
  const names = (body: JsonObject, label: string, pick: (item: JsonObject) => unknown): string[] =>
    arr(body["items"], `${label}.items`).map((item, i) => str(pick(obj(item, `${label}[${i}]`)), `${label}[${i}]`)).sort();
  const tab = async (http: HttpClient, session: string, query: string, label: string): Promise<string> => {
    const res = await http.get(`/app/_/tabs/databases?${query}`, { headers: { cookie: `ts_session=${session}`, "datastar-request": "true" } });
    expectStatus(res, 200, label);
    return res.text;
  };

  await step("split platform: the verified owner sees auth and system and new sessions work on either node", async () => {
    const email = PLATFORM_OWNER_EMAIL;
    const seen = new Set(fs.readdirSync(sharedEnv.TS_SMTP_CAPTURE_DIR));
    expectStatus(await h2.post("/auth/login/code", { email }), 202, "request owner code on fra-1");
    const mail = await waitForMail(sharedEnv.TS_SMTP_CAPTURE_DIR, email, "sign-in code", seen);
    const code = str(/Sign-in code:\s*([0-9]{6})/.exec(mail.text)?.[1], "owner sign-in code");
    const signedIn = remember(await h2.post("/auth/login/code/verify", { email, code }));
    const owner = expectJson(signedIn, 200, "owner code login on fra-1");
    const ownerToken = str(owner["token"], "owner token");
    const ownerId = str(obj(owner["user"], "owner user")["id"], "owner id");
    const platformId = "00000000000000000000000001";
    for (const [name, http] of nodesByName) {
      const opts = { token: ownerToken, headers: { [bookmarkHeader]: bookmark } };
      const projects = arr(expectJson(await http.get("/projects", opts), 200, `owner projects on ${name}`)["items"], "projects").map((p) => obj(p, "project"));
      const platform = obj(projects.find((p) => p["isPlatform"] === true), `platform project on ${name}`);
      equal([platform["id"], platform["name"], platform["ownerId"]], [platformId, "terrascale", ownerId], `one verified owner of terrascale on ${name}`);
      const directory = expectJson(await http.get(`/projects/${platformId}/database-directory`, opts), 200, `platform directory on ${name}`);
      equal(names(directory, "directory", (item) => obj(item["database"], "database")["name"]), ["auth", "system"], `split databases on ${name}`);
    }
    const ownerScope = `/projects/${platformId}`;
    const totals = expectJson(await h2.get(`${ownerScope}/dashboard/database-capacity`, { token: ownerToken }), 200, "platform capacity");
    equal(totals["standard"], 2, "owner sees all shared databases");
    ok(Number(totals["personal"]) > 0 && totals["used"] === 2 + Number(totals["tenant"]), "unlimited capacity includes personal reservations");
    const found = expectJson(await h2.get(`${ownerScope}/tenants?search=${encodeURIComponent(ownerId)}`, { token: ownerToken }), 200, "owner account lookup");
    equal(arr(found["items"], "owner results").length, 1, "find personal database by user id");
    const personal = expectJson(await h2.get(`${ownerScope}/apps/console/users/${ownerId}/database?name=preferences&service=dashboard`, { token: ownerToken }), 200, "resolve console preferences");
    equal(obj(personal["tenant"], "preferences binding")["name"], "preferences", "personal database for the signed-in owner");
    const collections = async (db: string): Promise<string[]> =>
      names(expectJson(await h2.get(`/projects/${platformId}/databases/${db}/collections`, { token: ownerToken }), 200, `${db} collections`), db, (item) => item["name"]);
    const [auth, system] = await Promise.all(["auth", "system"].map(collections));
    expectStatus(await h2.get(`${ownerScope}/databases/dashboard/collections`, { token: ownerToken }), 404, "legacy Dashboard is absent");
    ok(auth?.includes("users") === true && system?.includes("users") === false && system.includes("projects"), "users live in auth and projects in system");
    const html = await tab(h2, ownerToken, `projectId=${platformId}`, "owner databases tab on fra-1");
    for (const db of ["auth", "system"]) {
      ok(html.includes(`data-database="${db}"`), `fra-1 console lists ${db}`);
    }
    const saved = expectJson(await h2.post(`${ownerScope}/dashboard/views`, { name: "Platform only", filter: { search: "auth" } }, { token: ownerToken }), 201, "save project view");
    await eventually("views live in a project tenant", 10_000, async () => {
      const tenants = expectJson(await h2.get(`${ownerScope}/tenants?type=project`, { token: ownerToken }), 200, "project tenants");
      ok(names(tenants, "tenants", item => item["externalId"]).includes(platformId), "project Dashboard tenant");
      ok(names(expectJson(await h1.get(`${ownerScope}/dashboard/views`, { token: ownerToken }), 200, "project views"), "views", item => item["id"]).includes(str(saved["id"], "saved view id")), "same view on gru-1");
    }, 100);
    const fresh = remember(await h2.post("/auth/register", { email: `split-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Split" }));
    const freshToken = str(expectJson(fresh, 201, "register on fra-1")["token"], "fresh token");
    expectJson(await h1.get("/projects", { token: freshToken, headers: { [bookmarkHeader]: bookmark } }), 200, "fra-1 session on gru-1 with bookmark");
    await removedTenantCount([h2, h1], platformId, ownerToken);
  });

  await step("split platform: concurrent tenant reservations from both regions resolve to one tenant, view and console", async () => {
    const projectBase = dbBase.slice(0, dbBase.lastIndexOf("/databases/"));
    const projectId = projectBase.slice("/projects/".length);
    const call = async (http: HttpClient, method: string, path: string, expected: number, json?: JsonObject): Promise<JsonObject> =>
      expectJson(remember(await http.send(method, `${projectBase}${path}`, { token, json, headers: { [bookmarkHeader]: bookmark } })), expected, `${method} ${path}`);
    const ledger = { name: "ledger", mode: "Schema", fields: [{ name: "title", type: "Text", required: true }] };
    for (const version of [1, 2]) {
      await call(h2, "POST", "/schema-templates", 200, { name: "ledger", version, collections: [ledger] });
    }
    const binding = { name: "ledger", template: "ledger", version: 1, regions: ["fra"] };
    await call(h2, "PUT", "/tenancy", 200, { types: [{ key: "organization", label: "Organization", databases: [binding] }], personalDatabases: false });
    const counted = async (label: string): Promise<(string | undefined)[]> => Promise.all(nodesByName.map(async ([name, http]) => tenantsBadge(await tab(http, token, `projectId=${projectId}`, `${label} on ${name}`))));
    await eventually("both regions show no tenants", 10_000, async () => equal(await counted("no tenants"), ["0 tenants", "0 tenants"], "tenant count"), 100);
    const request = { type: "organization", externalId: "club", displayName: "Split Club" };
    const reserved = await Promise.all(Array.from({ length: 6 }, (_, i) => call(i % 2 === 0 ? h1 : h2, "POST", "/tenants", 200, request)));
    const ids = [...new Set(reserved.map((tenant) => str(tenant["id"], "tenant.id")))];
    equal(ids.length, 1, "every region reserves the same tenant");
    const tenantId = str(ids[0], "tenant id");
    await eventually("both regions count the new tenant", 10_000, async () => equal(await counted("one tenant"), ["1 tenant", "1 tenant"], "tenant count"), 100);
    await renamedInEveryRegion([h2, h1], projectBase, token, "club", tenantId);
    const [gru, fra] = await Promise.all(nodesByName.map(([, http]) => call(http, "GET", `/database-directory?tenantId=${tenantId}`, 200)));
    const databases = names(obj(gru, "gru directory"), "gru directory", (item) => obj(item["database"], "database")["name"]);
    equal(databases.length, 1, "one tenant database");
    equal(names(obj(fra, "fra directory"), "fra directory", (item) => obj(item["database"], "database")["name"]), databases, "fra-1 directory agrees");
    const job = await call(h2, "POST", "/schema-rollout-jobs", 200, { template: "ledger", version: 2, fromVersion: 1, preview: false });
    await eventually("gru-1 coordinates a rollout for a database hosted only on fra-1", 15_000, async () => {
      const history = await call(h2, "GET", "/schema-rollout-jobs", 200);
      const latest = obj(arr(history["items"], "jobs").find((item) => obj(item, "job")["id"] === job["id"]), "regional job");
      equal([latest["state"], latest["pending"], latest["failed"]], ["completed", 1, 0], "regional job");
      const directory = await call(h2, "GET", `/database-directory?tenantId=${tenantId}`, 200);
      const database = obj(obj(arr(directory["items"], "items")[0], "entry")["database"], "ledger");
      equal(obj(database["tenant"], "ledger binding")["version"], 2, "remote schema version");
    }, 150);
    await call(h1, "POST", "/dashboard/views", 201, { name: "Split Club view", filter: { tenantId } });
    await eventually("fra-1 sees the shared view", 5_000, async () => {
      ok(names(await call(h2, "GET", "/dashboard/views", 200), "views", (item) => item["name"]).includes("Split Club view"), "shared view on fra-1");
    }, 50);
    const html = await tab(h2, token, `projectId=${projectId}&view=tenants&tenant=${tenantId}`, "tenant databases tab on fra-1");
    ok(html.includes("Split Club") && html.includes(str(databases[0], "tenant database")), "fra-1 console navigates to the tenant and its database");
  });
  await step("one-hop relay confirms local delivery and rejects malformed binary deltas", () => checkRegionalRelay(makeNode, setPeers, linked, linkedPeers, peerSecret, n1, n2, dbBase, token));
}
