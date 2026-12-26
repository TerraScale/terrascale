import { createHash, randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { arr, equal, num, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";

const places = [["gru-1", "gru"], ["gru-2", "gru"], ["fra-1", "fra"]] as const;
const historyRows = 12_000;
const databaseName = "orders";
const scopes = ["db:read", "db:write", "db:admin", "files:read", "files:write", "files:admin"];
const password = "correct-horse-battery-staple";

type AuthDbFile = "_auth.db" | "_system.db";

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

async function eventually(label: string, timeoutMs: number, probe: () => Promise<string | undefined>): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  let last = await probe();
  while (last !== undefined) {
    ok(Date.now() < deadline, `${label}: ${last}`);
    await delay(200);
    last = await probe();
  }
}

const filesOf = (node: ClusterNode, part: string): string[] =>
  fs.readdirSync(path.join(node.spec.dataDir, "dbs"), { recursive: true, encoding: "utf8" })
    .filter((file) => path.basename(file).toLowerCase().includes(part.toLowerCase()));

const regularFilesIn = (dir: string, part: string): string[] =>
  fs.readdirSync(dir, { recursive: true, encoding: "utf8" })
    .map((entry) => path.join(dir, entry))
    .filter((full) => full.toLowerCase().includes(part.toLowerCase()) && fs.statSync(full).isFile());

function dbPathOf(node: ClusterNode, dbFile: AuthDbFile): string {
  const dbsDir = path.join(node.spec.dataDir, "dbs");
  const flat = path.join(dbsDir, dbFile);
  if (fs.existsSync(flat)) {
    return flat;
  }
  const key = dbFile.slice(0, -3);
  const hex = createHash("sha256").update(key, "utf8").digest("hex");
  return path.join(dbsDir, hex.slice(0, 2), hex.slice(2, 4), dbFile);
}

function withDb<T>(node: ClusterNode, dbFile: AuthDbFile, readOnly: boolean, use: (db: DatabaseSync) => T): T {
  const db = new DatabaseSync(dbPathOf(node, dbFile), { readOnly });
  try {
    db.exec("PRAGMA busy_timeout = 5000");
    return use(db);
  } finally {
    db.close();
  }
}

const historyOf = (db: DatabaseSync, projectId: string): number =>
  num(db.prepare("SELECT COUNT(*) AS n FROM col_analytics_rollups WHERE f_project_id = ?").get(projectId)?.["n"], "history rows");

function fillHistory(node: ClusterNode, projectId: string, at: { readonly created: string; readonly updated: string; readonly hour: number }): void {
  withDb(node, "_system.db", false, (db) => {
    db.exec("PRAGMA foreign_keys = OFF");
    const insert = db.prepare("INSERT INTO col_analytics_rollups (id, _created_at, _updated_at, f_project_id, f_node_id, f_region, f_step, f_bucket, f_cells) VALUES (?, ?, ?, ?, 'history', 'gru', 3600, ?, '[]')");
    db.exec("BEGIN IMMEDIATE");
    for (let i = 1; i <= historyRows; i++) {
      insert.run(`h${String(i).padStart(8, "0")}`, at.created, at.updated, projectId, at.hour);
    }
    db.exec("COMMIT");
    ok(historyOf(db, projectId) >= historyRows, `${node.spec.name} holds the long history`);
  });
}

const deletingAtOf = (node: ClusterNode, projectId: string): string | null | undefined =>
  withDb(node, "_system.db", true, (db) => {
    const row = db.prepare("SELECT f_deleting_at FROM col_projects WHERE id = ?").get(projectId);
    if (row === undefined) {
      return undefined;
    }
    const value = row["f_deleting_at"];
    return typeof value === "string" ? value : null;
  });

const projectRowsOf = (node: ClusterNode, projectId: string): {
  readonly projects: number;
  readonly databases: number;
  readonly keys: number;
  readonly history: number;
  readonly filePurges: number;
} =>
  withDb(node, "_system.db", true, (db) => {
    const count = (table: string, column: string): number =>
      num(db.prepare(`SELECT COUNT(*) AS n FROM ${table} WHERE ${column} = ?`).get(projectId)?.["n"], table);
    return {
      projects: count("col_projects", "id"),
      databases: count("col_databases", "f_project_id"),
      keys: count("col_api_keys", "f_project_id"),
      history: historyOf(db, projectId),
      filePurges: count("col_project_file_purges", "f_project_id"),
    };
  });

const userCountOn = (node: ClusterNode, authDbFile: AuthDbFile, userId: string): number =>
  withDb(node, authDbFile, true, (db) =>
    num(db.prepare("SELECT COUNT(*) AS n FROM col_users WHERE id = ?").get(userId)?.["n"], "users count"));

const ledgerDeletionCountOn = (node: ClusterNode, authDbFile: AuthDbFile, userId: string): number =>
  withDb(node, authDbFile, true, (db) =>
    num(db.prepare("SELECT COUNT(*) AS n FROM col_auth_ledger WHERE id = ?").get(`d_${userId}`)?.["n"], "ledger deletion count"));

function remainsOf(node: ClusterNode, authDbFile: AuthDbFile, userId: string, projectIds: readonly string[]): string | undefined {
  const users = userCountOn(node, authDbFile, userId);
  const leftovers: Record<string, unknown> = {};
  if (users > 0) {
    leftovers["users"] = users;
  }
  for (const projectId of projectIds) {
    const rows = projectRowsOf(node, projectId);
    const files = filesOf(node, projectId);
    if (!Object.values(rows).every((count) => count === 0) || files.length > 0) {
      leftovers[projectId] = { ...rows, files };
    }
  }
  return Object.keys(leftovers).length === 0 ? undefined : JSON.stringify(leftovers);
}

export async function accountProjectDeletionPhase(_ctx: Context, step: Step): Promise<void> {
  await runLayoutScenario("split", true, step);
  await runLayoutScenario("legacy", false, step);
}

async function runLayoutScenario(layout: "split" | "legacy", split: boolean, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), `terrascale-account-deletion-${layout}-`));
  const nodes: ClusterNode[] = [];
  const reservation = await reservePorts(places.length * 2);
  try {
    await executeLayoutScenario(layout, split, root, reservation.ports, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    await reservation.release();
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function executeLayoutScenario(
  layout: "split" | "legacy",
  split: boolean,
  root: string,
  ports: readonly number[],
  nodes: ClusterNode[],
  step: Step,
): Promise<void> {
  const authDbFile: AuthDbFile = split ? "_auth.db" : "_system.db";
  const port = (index: number): number => {
    const found = ports[index];
    ok(found !== undefined, `reserved port ${index}`);
    return found;
  };
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify(places.map(([nodeId, region], i) => ({ nodeId, region, host: "127.0.0.1", internalHttpPort: port(i * 2 + 1) }))));
  const s3Dir = path.join(root, "s3");
  fs.mkdirSync(s3Dir);
  const holdFile = path.join(root, "hold-project-deletion");
  const shared = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: randomBytes(24).toString("hex"),
    TS_REPLICATION_INTERVAL_MS: "250",
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_S3_LOCAL_DIR: s3Dir,
    TS_OIDC_ISSUER: `http://account-deletion-${layout}.test`,
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_PLATFORM_SPLIT: split ? "true" : "false",
    TS_PROJECT_DELETION_HOLD_FILE: holdFile,
  };
  places.forEach(([name, region], i) => {
    const dataDir = path.join(root, name);
    fs.mkdirSync(dataDir, { recursive: true });
    nodes.push(new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region, port: port(i * 2), internalPort: port(i * 2 + 1), dataDir, env: { ...shared, TS_INTERNAL_PORT: String(port(i * 2 + 1)) } }));
  });
  const [gru1] = nodes;
  ok(gru1 !== undefined && nodes.length === places.length, "three servers");
  const authority = new HttpClient(gru1.url);
  const clients = nodes.map((node) => new HttpClient(node.url));
  const startAll = async (): Promise<void> => {
    nodes.forEach((each) => each.start());
    await Promise.all(nodes.map((each) => each.waitReady(startLimitMs)));
  };

  const register = async (name: string): Promise<{ readonly email: string; readonly session: string; readonly userId: string }> => {
    const email = `${name}-${randomBytes(4).toString("hex")}@example.com`;
    const registered = expectJson(await authority.post("/auth/register", { email, password, name }), 201, `register ${name}`);
    return { email, session: str(registered["token"], "session"), userId: str(obj(registered["user"], "user")["id"], "user id") };
  };

  const createProject = async (token: string, name: string): Promise<string> => {
    const deadline = Date.now() + 60_000;
    let answer = await authority.post("/projects", { name }, { token });
    while (answer.status === 503 && Date.now() < deadline) {
      await delay(200);
      answer = await authority.post("/projects", { name }, { token });
    }
    return str(expectJson(answer, 201, `create project ${name}`)["id"], `project ${name} id`);
  };

  const deleteProject = async (token: string, projectId: string): Promise<void> => {
    const deadline = Date.now() + 60_000;
    let answer = await authority.delete(`/projects/${projectId}`, { token });
    while (answer.status === 503 && Date.now() < deadline) {
      await delay(200);
      answer = await authority.delete(`/projects/${projectId}`, { token });
    }
    expectStatus(answer, 200, `delete project ${projectId}`);
  };

  let email = "";
  let session = "";
  let userId = "";
  let prevMarked = "";
  let liveLarge = "";
  let key = "";
  let bystanderSession = "";
  let bystanderProject = "";

  await step(`[${layout}] boot cluster and prepare a previously marked project and a large live project`, async () => {
    await startAll();
    if (!split) {
      const schemaSql = withDb(gru1, "_system.db", true, (db) =>
        str(db.prepare("SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'col_projects'").get()?.["sql"], "col_projects schema"));
      ok(schemaSql.includes("col_users") && schemaSql.includes("ON DELETE CASCADE"), `legacy layout col_projects cascades from col_users: ${schemaSql}`);
    }
    const owner = await register(`owner-${layout}`);
    email = owner.email;
    session = owner.session;
    userId = owner.userId;

    prevMarked = await createProject(session, "previously_marked");
    fs.writeFileSync(holdFile, "hold");
    await deleteProject(session, prevMarked);
    ok(typeof deletingAtOf(gru1, prevMarked) === "string", `[${layout}] previously marked project retains deleting_at mark while held`);

    liveLarge = await createProject(session, "live_large");
    key = str(expectJson(await authority.post(`/projects/${liveLarge}/keys`, { name: "large-key", scopes }, { token: session }), 201, "create key")["secret"], "api key");
    const dbBase = `/projects/${liveLarge}/databases`;
    expectJson(await authority.post(dbBase, { name: databaseName, regions: ["gru"] }, { token: session }), 201, `create ${databaseName}`);
    expectJson(await authority.post(`${dbBase}/${databaseName}/collections`, { name: "c", mode: "Schemaless" }, { token: session }), 201, "create collection");
    expectJson(await authority.post(`${dbBase}/${databaseName}/collections/c/documents`, { name: databaseName }, { token: session }), 201, "insert document");
    expectJson(await authority.post(`/projects/${liveLarge}/buckets`, { name: "b" }, { token: key }), 201, "create bucket");
    expectStatus(await authority.send("PUT", `/projects/${liveLarge}/buckets/b/objects/x.txt`, { token: key, body: "account-deletion-payload" }), 200, "put object");
    ok(regularFilesIn(s3Dir, liveLarge).length > 0, `[${layout}] uploaded file exists in local object store`);

    for (const each of clients) {
      await eventually(`[${layout}] project and key reach ${each.baseUrl}`, 60_000, async () => {
        const seen = await each.get(dbBase, { token: key });
        return seen.status === 200 && arr(obj(seen.body, "databases body")["items"], "databases").length === 1
          ? undefined
          : `${seen.status} ${seen.text}`;
      });
    }

    for (const each of nodes) {
      await eventually(`[${layout}] history table reaches ${each.spec.name}`, 60_000, async () =>
        withDb(each, "_system.db", true, (db) => db.prepare("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'col_analytics_rollups'").get()) === undefined
          ? "no table yet"
          : undefined);
    }

    await Promise.all(nodes.map((each) => each.stop()));
    const stamps = withDb(gru1, "_system.db", true, (db) => db.prepare("SELECT _created_at, _updated_at FROM col_projects WHERE id = ?").get(liveLarge));
    const at = {
      created: str(stamps?.["_created_at"], "created stamp"),
      updated: str(stamps?.["_updated_at"], "updated stamp"),
      hour: Math.floor(Date.now() / 3_600_000) * 3_600,
    };
    nodes.forEach((each) => fillHistory(each, liveLarge, at));
    await startAll();

    for (const each of clients) {
      await eventually(`[${layout}] live project is readable on ${each.baseUrl}`, 60_000, async () => {
        const seen = await each.get(`/projects/${liveLarge}`, { token: session });
        return seen.status === 200 ? undefined : `${seen.status}`;
      });
    }

    const bystander = await register(`bystander-${layout}`);
    bystanderSession = bystander.session;
    bystanderProject = await createProject(bystanderSession, "sync_ready");
    ok(typeof deletingAtOf(gru1, prevMarked) === "string", `[${layout}] previously marked project stays marked while fixture holds cleanup`);
  });

  await step(`[${layout}] DELETE /auth/me answers promptly while cleanup is held, counts only new marks and revokes access`, async () => {
    expectStatus(await authority.send("DELETE", "/auth/me", { token: session, json: { password: "wrong-password-123" } }), 403, `[${layout}] wrong password refuses account deletion`);
    expectStatus(await authority.get("/auth/me", { token: session }), 200, `[${layout}] account stays active after wrong password`);

    const started = performance.now();
    const response = await authority.send("DELETE", "/auth/me", { token: session, json: { password } });
    const elapsedMs = performance.now() - started;
    console.log(`    [${layout}] DELETE /auth/me with ${historyRows} history rows answered in ${elapsedMs.toFixed(0)} ms`);
    const body = expectJson(response, 200, `[${layout}] DELETE /auth/me`);
    equal(body["id"], userId, `[${layout}] deleted account id`);
    equal(body["deleted"], true, `[${layout}] deleted flag`);
    equal(body["deletedProjects"], 1, `[${layout}] deletedProjects counts only newly marked live project`);
    ok(elapsedMs < 5_000, `[${layout}] DELETE /auth/me answered in ${elapsedMs.toFixed(0)} ms`);

    expectStatus(await authority.get("/auth/me", { token: session }), 401, `[${layout}] session revoked immediately`);
    expectStatus(await authority.post("/auth/login", { email, password }), 401, `[${layout}] login refused immediately`);
    const keyUse = await authority.get(`/projects/${liveLarge}/databases`, { token: key });
    ok([401, 403, 404].includes(keyUse.status), `[${layout}] project API key refused after account deletion: ${keyUse.status} ${keyUse.text}`);
    expectStatus(await authority.get(`/projects/${bystanderProject}`, { token: bystanderSession }), 200, `[${layout}] unrelated account unaffected`);

    equal(ledgerDeletionCountOn(gru1, authDbFile, userId), 1, `[${layout}] durable deletion tombstone recorded`);
    ok(typeof deletingAtOf(gru1, prevMarked) === "string", `[${layout}] previously marked project mark persisted before physical cleanup`);
    ok(typeof deletingAtOf(gru1, liveLarge) === "string", `[${layout}] live project mark persisted before physical cleanup`);
    const liveRows = projectRowsOf(gru1, liveLarge);
    equal(liveRows.projects, 1, `[${layout}] live project row still awaits worker`);
    equal(liveRows.databases, 1, `[${layout}] live project database row still awaits worker`);
    equal(liveRows.keys, 1, `[${layout}] live project key row still awaits worker`);
    ok(liveRows.history >= historyRows, `[${layout}] live project history rows still await worker (${liveRows.history})`);
    ok(filesOf(gru1, liveLarge).length > 0, `[${layout}] live project database files still await worker`);
    ok(regularFilesIn(s3Dir, liveLarge).length > 0, `[${layout}] live project blob still awaits worker`);

    if (split) {
      equal(userCountOn(gru1, authDbFile, userId), 0, "[split] user row removed immediately without cascading system projects");
    } else {
      equal(userCountOn(gru1, authDbFile, userId), 1, "[legacy] user row deferred while owned projects await ProjectDeletionWorker");
    }
  });

  await step(`[${layout}] interruption, fixture release and restart complete durable cleanup across all nodes`, async () => {
    if (!split) {
      await gru1.kill();
      gru1.start();
      await gru1.waitReady(startLimitMs);
      await delay(500);
      equal(userCountOn(gru1, authDbFile, userId), 1, "[legacy] restart while held keeps deferred user row until project worker runs");
      ok(typeof deletingAtOf(gru1, prevMarked) === "string", "[legacy] restart while held preserves previously marked project");
      ok(typeof deletingAtOf(gru1, liveLarge) === "string", "[legacy] restart while held preserves live project mark");
      expectStatus(await authority.get("/auth/me", { token: session }), 401, "[legacy] session stays revoked after restart while held");
    }

    await gru1.kill();
    fs.rmSync(holdFile, { force: true });
    gru1.start();
    await gru1.waitReady(startLimitMs);

    for (const each of nodes) {
      await eventually(`[${layout}] complete removal on ${each.spec.name}`, 60_000, async () =>
        remainsOf(each, authDbFile, userId, [prevMarked, liveLarge]));
    }

    for (const each of clients) {
      expectStatus(await each.get("/auth/me", { token: session }), 401, `[${layout}] session stays revoked on ${each.baseUrl}`);
      const refused = await each.get(`/projects/${liveLarge}/databases`, { token: key });
      ok([401, 403, 404].includes(refused.status), `[${layout}] key stays refused on ${each.baseUrl}: ${refused.status}`);
    }
    expectStatus(await authority.get(`/projects/${bystanderProject}`, { token: bystanderSession }), 200, `[${layout}] unrelated account still works after cleanup`);
  });
}
