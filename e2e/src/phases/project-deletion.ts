import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { arr, equal, num, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { upgradeToPro } from "./files-billing.ts";

const places = [["gru-1", "gru"], ["gru-2", "gru"], ["fra-1", "fra"]] as const;
const historyRows = 12_000;
const databaseNames = ["orders", "events", "people"];
const scopes = ["db:read", "db:write", "db:admin", "files:read", "files:write", "files:admin"];

type Answer = { readonly status: number; readonly text: string };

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

const decode = (value: string): string =>
  value
    .replace(/&#x([0-9a-f]+);/gi, (_, hex: string) => String.fromCodePoint(Number.parseInt(hex, 16)))
    .replace(/&#([0-9]+);/g, (_, dec: string) => String.fromCodePoint(Number.parseInt(dec, 10)))
    .replaceAll("&quot;", "\"").replaceAll("&lt;", "<").replaceAll("&gt;", ">").replaceAll("&amp;", "&");

async function consoleDelete(node: ClusterNode, session: string, projectId: string, confirmName: string): Promise<Answer> {
  const response = await fetch(`${node.url}/app/_/projects/delete?projectId=${projectId}`, {
    method: "POST",
    headers: { cookie: `ts_session=${session}`, origin: node.url, "datastar-request": "true", "content-type": "application/x-www-form-urlencoded" },
    body: new URLSearchParams({ target: projectId, confirmName }).toString(),
    signal: AbortSignal.timeout(40_000),
  });
  return { status: response.status, text: decode(await response.text()) };
}

const filesOf = (node: ClusterNode, part: string): string[] =>
  fs.readdirSync(path.join(node.spec.dataDir, "dbs"), { recursive: true, encoding: "utf8" })
    .filter((file) => path.basename(file).toLowerCase().includes(part.toLowerCase()));

function withSystem<T>(node: ClusterNode, readOnly: boolean, use: (db: DatabaseSync) => T): T {
  const db = new DatabaseSync(path.join(node.spec.dataDir, "dbs", "_system.db"), { readOnly });
  try {
    db.exec("PRAGMA busy_timeout = 5000");
    return use(db);
  } finally {
    db.close();
  }
}

const holdKeyPurge = (node: ClusterNode): void => withSystem(node, false, (db) => {
  db.exec("CREATE TRIGGER e2e_hold_key_purge BEFORE DELETE ON col_api_keys BEGIN SELECT RAISE(ABORT, 'key purge held'); END");
});

const releaseKeyPurge = (node: ClusterNode): void => withSystem(node, false, (db) => {
  db.exec("DROP TRIGGER e2e_hold_key_purge");
});

const holdDeletionMark = (node: ClusterNode): void => withSystem(node, false, (db) => {
  db.exec("CREATE TRIGGER e2e_hold_mark_insert BEFORE INSERT ON col_projects WHEN NEW.f_deleting_at IS NOT NULL BEGIN SELECT RAISE(IGNORE); END");
  db.exec("CREATE TRIGGER e2e_hold_mark_update BEFORE UPDATE ON col_projects WHEN NEW.f_deleting_at IS NOT NULL BEGIN SELECT RAISE(IGNORE); END");
});

const releaseDeletionMark = (node: ClusterNode): void => withSystem(node, false, (db) => {
  db.exec("DROP TRIGGER e2e_hold_mark_insert");
  db.exec("DROP TRIGGER e2e_hold_mark_update");
});

const keyRowsOf = (node: ClusterNode, projectId: string): number => withSystem(node, true, (db) =>
  num(db.prepare("SELECT COUNT(*) AS n FROM col_api_keys WHERE f_project_id = ?").get(projectId)?.["n"], "key rows"));

async function keyStatus(client: HttpClient, projectId: string, token: string): Promise<number> {
  return (await client.get(`/projects/${projectId}/databases`, { token })).status;
}

async function keyWorks(client: HttpClient, projectId: string, token: string, label: string): Promise<void> {
  equal(await keyStatus(client, projectId, token), 200, `${label} on ${client.baseUrl}`);
}

async function keyRefused(client: HttpClient, projectId: string, token: string, label: string): Promise<void> {
  equal(await keyStatus(client, projectId, token), 401, `${label} on ${client.baseUrl}`);
}

const historyOf = (db: DatabaseSync, projectId: string): number =>
  num(db.prepare("SELECT COUNT(*) AS n FROM col_analytics_rollups WHERE f_project_id = ?").get(projectId)?.["n"], "history rows");

function fillHistory(node: ClusterNode, projectId: string, at: { readonly created: string; readonly updated: string; readonly hour: number }): void {
  withSystem(node, false, (db) => {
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

function remainsOf(node: ClusterNode, projectId: string): string | undefined {
  const rows = withSystem(node, true, (db) => {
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
  const files = filesOf(node, projectId);
  return Object.values(rows).every((count) => count === 0) && files.length === 0 ? undefined : JSON.stringify({ ...rows, files });
}

export async function projectDeletionPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-project-deletion-"));
  const nodes: ClusterNode[] = [];
  try {
    await runProjectDeletion(root, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runProjectDeletion(root: string, nodes: ClusterNode[], step: Step): Promise<void> {
  const { ports } = await reservePorts(places.length * 2);
  const port = (index: number): number => {
    const found = ports[index];
    ok(found !== undefined, `reserved port ${index}`);
    return found;
  };
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify(places.map(([nodeId, region], i) => ({ nodeId, region, host: "127.0.0.1", internalHttpPort: port(i * 2 + 1) }))));
  const s3Dir = path.join(root, "s3");
  fs.mkdirSync(s3Dir);
  const shared = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: randomBytes(24).toString("hex"),
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_S3_LOCAL_DIR: s3Dir,
    TS_OIDC_ISSUER: "http://project-deletion.test",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
  };
  places.forEach(([name, region], i) => {
    const dataDir = path.join(root, name);
    fs.mkdirSync(dataDir, { recursive: true });
    nodes.push(new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region, port: port(i * 2), internalPort: port(i * 2 + 1), dataDir, env: { ...shared, TS_INTERNAL_PORT: String(port(i * 2 + 1)) } }));
  });
  const [gru1, gru2, fra1] = nodes;
  ok(gru1 !== undefined && gru2 !== undefined && fra1 !== undefined, "three servers");
  const authority = new HttpClient(gru1.url);
  const neighbor = new HttpClient(gru2.url);
  const europe = new HttpClient(fra1.url);
  const clients = nodes.map((node) => new HttpClient(node.url));
  const startAll = async (): Promise<void> => {
    nodes.forEach((each) => each.start());
    await Promise.all(nodes.map((each) => each.waitReady(startLimitMs)));
  };

  const register = async (name: string): Promise<{ readonly session: string; readonly userId: string }> => {
    const registered = expectJson(await authority.post("/auth/register", { email: `${name}-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name }), 201, `register ${name}`);
    return { session: str(registered["token"], "session"), userId: str(obj(registered["user"], "user")["id"], "user id") };
  };

  let session = "";
  let project = "";
  let key = "";
  let coldKey = "";
  let personal = "";
  let personalKey = "";
  const createKey = async (projectId: string, name: string): Promise<string> =>
    str(expectJson(await authority.post(`/projects/${projectId}/keys`, { name, scopes }, { token: session }), 201, `create key ${name}`)["secret"], `api key ${name}`);
  const keyReaches = async (projectId: string, token: string, label: string): Promise<void> => {
    for (const each of clients) {
      await eventually(`${label} reaches ${each.baseUrl}`, 60_000, async () => {
        const seen = await keyStatus(each, projectId, token);
        return seen === 200 ? undefined : `${seen}`;
      });
    }
  };
  const createProject = async (name: string): Promise<string> => {
    const deadline = Date.now() + 60_000;
    let answer = await authority.post("/projects", { name }, { token: session });
    while (answer.status === 503 && Date.now() < deadline) {
      await delay(200);
      answer = await authority.post("/projects", { name }, { token: session });
    }
    return str(expectJson(answer, 201, `create project ${name}`)["id"], `project ${name} id`);
  };
  const lookup = async (client: HttpClient, projectId: string): Promise<number> =>
    (await client.get(`/projects/${projectId}`, { token: session })).status;
  const answersEverywhere = async (projectId: string, status: number, label: string): Promise<void> => {
    for (const each of clients) {
      await eventually(`${label} on ${each.baseUrl}`, 60_000, async () => {
        const seen = await lookup(each, projectId);
        return seen === status ? undefined : `GET /projects/${projectId} answers ${seen}`;
      });
    }
  };

  await step("boot three servers and fill a project with databases, an API key and a file", async () => {
    await startAll();
    const owner = await register("owner");
    session = owner.session;
    personal = await createProject("personal");
    await upgradeToPro(authority, owner.userId);
    project = await createProject("history");
    key = await createKey(project, "history");
    coldKey = await createKey(project, "cold");
    personalKey = await createKey(personal, "personal");
    const base = `/projects/${project}/databases`;
    for (const name of databaseNames) {
      expectJson(await authority.post(base, { name, regions: ["gru", "fra"] }, { token: session }), 201, `create ${name}`);
      expectJson(await authority.post(`${base}/${name}/collections`, { name: "c", mode: "Schemaless" }, { token: session }), 201, `create ${name}.c`);
      expectJson(await authority.post(`${base}/${name}/collections/c/documents`, { name }, { token: session }), 201, `insert into ${name}.c`);
    }
    expectJson(await authority.post(`/projects/${project}/buckets`, { name: "b" }, { token: key }), 201, "create bucket");
    expectStatus(await authority.send("PUT", `/projects/${project}/buckets/b/objects/x.txt`, { token: key, body: "x" }), 200, "put object");
    for (const each of clients) {
      await eventually(`project and key reach ${each.baseUrl}`, 60_000, async () => {
        const seen = await each.get(base, { token: key });
        return seen.status === 200 && arr(obj(seen.body, "databases body")["items"], "databases").length === databaseNames.length
          ? undefined
          : `${seen.status} ${seen.text}`;
      });
    }
    await keyReaches(project, coldKey, "the second key");
    await keyReaches(personal, personalKey, "the unrelated key");
  });

  await step("give the project a history longer than one delete can cascade", async () => {
    for (const each of nodes) {
      await eventually(`the history table reaches ${each.spec.name}`, 60_000, async () =>
        withSystem(each, true, (db) => db.prepare("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'col_analytics_rollups'").get()) === undefined ? "no table yet" : undefined);
    }
    await Promise.all(nodes.map((each) => each.stop()));
    const stamps = withSystem(gru1, true, (db) => db.prepare("SELECT _created_at, _updated_at FROM col_projects WHERE id = ?").get(project));
    const at = {
      created: str(stamps?.["_created_at"], "created stamp"),
      updated: str(stamps?.["_updated_at"], "updated stamp"),
      hour: Math.floor(Date.now() / 3_600_000) * 3_600,
    };
    nodes.forEach((each) => fillHistory(each, project, at));
    holdKeyPurge(gru1);
    await startAll();
    await answersEverywhere(project, 200, "the project is back");
    await createProject("synced");
    for (const each of clients) {
      await keyWorks(each, project, key, "the warmed key works before the deletion");
      await keyWorks(each, personal, personalKey, "the unrelated key works before the deletion");
    }
  });

  await step("a wrong typed name, another user and an API key delete nothing", async () => {
    const mistyped = await consoleDelete(gru1, session, project, "wrong");
    equal(mistyped.status, 200, "console delete with a wrong typed name");
    ok(mistyped.text.includes("does not match"), `a wrong typed name is refused with the reason: ${mistyped.text.slice(0, 600)}`);
    equal(await lookup(authority, project), 200, "the project survives a wrong typed name");
    const stranger = await register("stranger");
    const foreign = await authority.delete(`/projects/${project}`, { token: stranger.session });
    ok(foreign.status === 403 || foreign.status === 404, `another user cannot delete: ${foreign.status} ${foreign.text}`);
    expectStatus(await authority.delete(`/projects/${project}`, { token: key }), 403, "an API key cannot delete the project");
    equal(await lookup(authority, project), 200, "the project survives the refused deletes");
    await keyWorks(authority, project, key, "a key survives the refused deletes");
  });

  let replacement = "";
  await step("the console deletes the large project quickly, hides it at once and frees its name", async () => {
    const started = performance.now();
    const answer = await consoleDelete(gru1, session, project, "history");
    const took = performance.now() - started;
    console.log(`    project with ${historyRows} history rows deleted in ${took.toFixed(0)} ms`);
    equal(answer.status, 200, "console delete");
    ok(answer.text.includes("/app/projects") && answer.text.includes("was deleted"), `the console confirms and returns to the projects: ${answer.text.slice(0, 600)}`);
    ok(took < 2_000, `the answer took ${took.toFixed(0)} ms`);
    await keyRefused(authority, project, key, "the warm key is refused right after the answer");
    await keyRefused(authority, project, coldKey, "the cold key is refused right after the answer");
    equal(keyRowsOf(gru1, project), 2, "both key rows are still stored while the purge is held");
    await keyWorks(authority, personal, personalKey, "the unrelated key still works");
    for (const each of [neighbor, europe]) {
      await eventually(`the deletion mark reaches ${each.baseUrl}`, 60_000, async () => {
        const seen = await lookup(each, project);
        return seen === 404 ? undefined : `${seen}`;
      });
      await keyRefused(each, project, key, "the warm key is refused once the mark is there");
      await keyRefused(each, project, coldKey, "the cold key is refused once the mark is there");
      await keyWorks(each, personal, personalKey, "the unrelated key still works");
    }
    equal(await lookup(authority, project), 404, "the project is gone right after the answer");
    const listed = arr(expectJson(await authority.get("/projects", { token: session }), 200, "list projects")["items"], "projects").map((item) => obj(item, "project")["id"]);
    ok(!listed.includes(project), "the deleted project is not listed");
    replacement = await createProject("history");
  });

  await step("a server killed right after the answer finishes the cleanup on all three servers", async () => {
    await gru1.kill();
    releaseKeyPurge(gru1);
    gru1.start();
    await gru1.waitReady(startLimitMs);
    for (const each of nodes) {
      await eventually(`leftovers on ${each.spec.name}`, 60_000, async () => remainsOf(each, project));
    }
    await answersEverywhere(project, 404, "the deleted project stays gone");
    await answersEverywhere(replacement, 200, "the new project of the same name works");
  });

  await step("without the deciding server the console says why, and deletes once it is back", async () => {
    const small = await createProject("small");
    await eventually("fra-1 knows the small project", 60_000, async () => {
      const seen = await lookup(europe, small);
      return seen === 200 ? undefined : `${seen}`;
    });
    const smallKey = await createKey(small, "small");
    await keyReaches(small, smallKey, "the small key");
    await gru1.kill();
    const refused = await consoleDelete(fra1, session, small, "small");
    ok(refused.text.includes("was not deleted") || refused.text.includes("could not confirm the deletion"), `the refusal is clear: ${refused.status} ${refused.text.slice(0, 600)}`);
    ok(!refused.text.includes("window.location"), "a refused delete does not navigate away");
    equal(await lookup(europe, small), 200, "the project survives the refused delete");
    await keyWorks(europe, small, smallKey, "a key survives the delete without a deciding server");
    gru1.start();
    await gru1.waitReady(startLimitMs);
    holdKeyPurge(gru1);
    holdDeletionMark(fra1);
    await eventually("delete through fra-1 once gru-1 is back", 60_000, async () => {
      const answer = await consoleDelete(fra1, session, small, "small");
      return answer.text.includes("was deleted") ? undefined : `${answer.status} ${answer.text.slice(0, 600)}`;
    });
    await keyRefused(europe, small, smallKey, "the forwarding server refuses the key right after the answer");
    equal(await lookup(europe, small), 200, "the forwarding server has not applied the deletion mark");
    await eventually("the deletion mark reaches gru-2", 60_000, async () => {
      const seen = await lookup(neighbor, small);
      return seen === 404 ? undefined : `${seen}`;
    });
    await keyRefused(neighbor, small, smallKey, "the key is refused once the mark is there");
    await keyWorks(europe, personal, personalKey, "the unrelated key still works");
    releaseDeletionMark(fra1);
    releaseKeyPurge(gru1);
    await answersEverywhere(small, 404, "the small project is gone");
  });
}
