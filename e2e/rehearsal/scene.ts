import { createHash, randomBytes, randomUUID } from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { arr, field, obj, str, type JsonObject } from "../src/assert.ts";
import { signInByMail } from "../src/functions.ts";
import { expectJson, expectStatus, type HttpClient, type HttpResponse } from "../src/http.ts";
import { linkedCollections } from "../src/linked-schema.ts";
import { linkToken, waitForMail } from "../src/mail.ts";
import { upgradeToPro } from "../src/phases/files-billing.ts";
import { PLATFORM_OWNER_EMAIL, serverLimits, startLimitMs } from "../src/server.ts";
import { buildWasmFixture, deployWasmRelease } from "../src/wasm-fixtures.ts";
import { databaseFiles, openToRead } from "./compare.ts";
import { copyTree, delay, Fleet, snapshotDir, until, work } from "./fleet.ts";

export type Customer = { readonly name: string; readonly email: string; readonly userId: string; readonly token: string; readonly project: string; readonly key: string; readonly plan: string };
export type SceneState = {
  readonly owner: string;
  readonly customers: readonly Customer[];
  readonly databases: Record<string, { readonly project: string; readonly token: string; readonly regions: readonly string[]; readonly docs: number; readonly kind: string }>;
  readonly endedKey: string;
  readonly tenantKey: string;
  readonly tenantDatabases: readonly string[];
  readonly files: Record<string, string>;
  readonly systemRows: number;
};

export const webhookPort = 45871;
export const queueCounts = { waiting: 40, delayed: 15, leased: 10, finished: 25, dead: 3 } as const;
const everywhere = ["gru", "fra", "sjc"];
const systemRows = Number(process.env["TS_REHEARSAL_SYSTEM_ROWS"] ?? 225_000);
const bigMegabytes = Number(process.env["TS_REHEARSAL_BIG_MB"] ?? 300);

const patient = async (label: string, status: number, send: () => Promise<HttpResponse>): Promise<JsonObject> => {
  for (const end = Date.now() + 60_000; ; await delay(200)) {
    const answer = await send().catch((error: unknown) => String(error));
    const again = typeof answer === "string" || answer.status >= 500 || [401, 403, 404, 409, 429].includes(answer.status);
    if (typeof answer !== "string" && (!again || Date.now() > end)) return expectJson(answer, status, label);
    if (Date.now() > end) throw new Error(`${label}: ${String(answer)}`);
  }
};

const inBatches = async (count: number, size: number, each: (i: number) => Promise<unknown>): Promise<void> => {
  for (let i = 0; i < count; i += size) await Promise.all(Array.from({ length: Math.min(size, count - i) }, (_, j) => each(i + j)));
};

const log = (text: string): void => console.log(`${new Date().toISOString().slice(11, 19)}  ${text}`);

async function signUp(at: HttpClient, mail: string, name: string, plan: "pro" | "enterprise" | "free"): Promise<Customer> {
  const email = `${name}@example.com`;
  const registered = expectJson(await at.post("/auth/register", { email, password: "correct-horse-battery-staple", name }), 201, `register ${name}`);
  const token = str(registered["token"], "token");
  const userId = str(field(registered, "user.id", name), "user id");
  const letter = await waitForMail(mail, email, "Verify", new Set<string>(), 15_000);
  expectStatus(await at.post("/auth/verify-email", { token: linkToken(letter, "/verify-email") }, { token }), 200, "verify the address");
  expectJson(await at.post("/projects", { name: "personal" }, { token }), 201, "personal project");
  if (plan !== "free") await upgradeToPro(at, userId, plan === "pro" ? serverLimits.stripeProPriceId : serverLimits.stripeEnterprisePriceId);
  const project = plan === "free"
    ? str(obj(arr(expectJson(await at.get("/projects", { token }), 200, "projects")["items"], "items")[0], "project")["id"], "project id")
    : str((await patient(`project of ${name}`, 201, () => at.post("/projects", { name: `${name}_shop` }, { token })))["id"], "project id");
  const key = str(expectJson(await at.post(`/projects/${project}/keys`, { name: `${name}-key`, scopes: ["db:read", "db:write", "db:admin", "files:read", "files:write"] }, { token }), 201, "key")["secret"], "secret");
  return { name, email, userId, token, project, key, plan };
}

const documents = (count: number, tag: string, size = 60): JsonObject[] =>
  Array.from({ length: count }, (_, i) => ({ id: `${tag}-${String(i).padStart(5, "0")}`, n: i, group: i % 7, text: `${tag} ${"lorem ipsum ".repeat(Math.ceil(size / 12))}` }));

export async function buildScene(): Promise<void> {
  fs.rmSync(path.join(work, "build"), { recursive: true, force: true });
  const fleet = new Fleet(path.join(work, "build"));
  const names = ["gru-1", "gru-2", "fra-1", "sjc-1"];
  try {
    await fleet.brokers();
    for (const name of names) await fleet.define(name);
    await fleet.list(names);
    for (const name of names) fleet.start(name);
    await Promise.all(names.map((name) => fleet.node(name).waitReady(startLimitMs * 2)));
    log("four servers are ready");
    const [gru, fra, sjc] = [fleet.http("gru-1"), fleet.http("fra-1"), fleet.http("sjc-1")];
    const owner = await signInByMail(gru, fleet.mail, PLATFORM_OWNER_EMAIL);
    const [pro, big, free] = [await signUp(gru, fleet.mail, "anna", "pro"), await signUp(gru, fleet.mail, "bruno", "enterprise"), await signUp(gru, fleet.mail, "carla", "free")];
    expectJson(await gru.send("PUT", `/billing/project-plans/${free.project}`, { token: owner.token, json: { planSlug: "pro", note: "by hand" } }), 200, "plan by hand");
    const databases: SceneState["databases"] = {};
    const create = async (at: HttpClient, customer: Customer, name: string, docs: number, regions?: readonly string[], consistency?: string, kind = consistency ?? "eventual"): Promise<string> => {
      const base = `/projects/${customer.project}/databases/${name}`;
      const options = { token: customer.token, timeoutMs: 60_000 };
      const made = await patient(`create ${name}`, 201, () => at.post(`/projects/${customer.project}/databases`, { name, ...(regions === undefined ? {} : { regions }), ...(consistency === undefined ? {} : { consistency }) }, options));
      const lives = arr(made["regions"], "regions").map(String);
      await patient(`collection of ${name}`, 201, () => at.post(`${base}/collections`, { name: "items", mode: "Schemaless", indexes: [] }, options));
      for (let i = 0; i < docs; i += 200) await patient(`documents of ${name}`, 201, () => at.post(`${base}/collections/items/bulk/insert`, { documents: documents(docs, name).slice(i, i + 200) }, options));
      databases[`p_${customer.project}_${name}`] = { project: customer.project, token: customer.token, regions: lives.length === 0 ? everywhere : lives, docs, kind };
      return base;
    };
    for (let i = 0; i < 8; i++) await create([gru, fra, sjc][i % 3] ?? gru, big, `all${i}`, [30, 700, 60, 1200, 90, 800, 10, 0][i] ?? 10, everywhere);
    for (const region of everywhere) await create(fleet.http(`${region}-1`), big, `only${region}`, 650, [region]);
    await create(gru, big, "grusjc", 300, ["gru", "sjc"]);
    await create(gru, big, "frasjc", 300, ["fra", "sjc"]);
    for (let i = 0; i < 6; i++) await create(gru, pro, `pro${i}`, i === 0 ? 900 : 40);
    for (let i = 0; i < 3; i++) await create(gru, free, `free${i}`, 40);
    await create(gru, big, "ledger", 200, ["gru", "sjc"], "strong");
    await create(gru, big, "stock", 200, ["gru"], "regional");
    log(`${Object.keys(databases).length} databases`);

    for (const name of ["again0", "again1", "old0", "old1", "old2"]) {
      await create(gru, big, name, 25, everywhere, undefined, "first life");
      const base = `/projects/${big.project}/databases/${name}`;
      expectStatus(await gru.post(`${base}/collections`, { name: "gone", mode: "Schemaless" }, { token: big.token }), 201, "collection of the first life");
      expectStatus(await gru.post(`${base}/collections/gone/documents`, { id: "first-life" }, { token: big.token }), 201, "document of the first life");
      await delay(1_500);
      await until(`delete ${name}`, 30_000, async () => expectStatus(await gru.delete(base, { token: big.token }), 200, `delete ${name}`));
    }
    await delay(3_000);
    for (const name of ["again0", "again1", "old0", "old1", "old2"]) await create(name.endsWith("1") ? fra : gru, big, name, name === "old1" ? 620 : 80, everywhere, undefined, name.startsWith("old") ? "made again, delete forgotten" : "made again");
    log("deleted and made again");

    const bigBase = await create(gru, big, "large", 0, everywhere, undefined, "large");
    const bodies = Math.ceil(bigMegabytes / 1.5);
    await inBatches(bodies, 3, async (i) => patient(`large ${i}`, 201, () => gru.post(`${bigBase}/collections/items/bulk/insert`, { documents: Array.from({ length: 6 }, (_, j) => ({ id: `large-${i}-${j}`, blob: randomBytes(187_000).toString("base64") })) }, { token: big.token, timeoutMs: 60_000 })));
    databases[`p_${big.project}_large`] = { ...databases[`p_${big.project}_large`]!, docs: bodies * 6 };
    log(`large database with ${bodies * 6} documents`);

    const endedKey = expectJson(await gru.post(`/projects/${big.project}/keys`, { name: "ended", scopes: ["db:read"] }, { token: big.token }), 201, "key that ends");
    expectStatus(await gru.delete(`/projects/${big.project}/keys/${str(field(endedKey, "key.id", "ended"), "id")}`, { token: big.token }), 200, "end a key");
    for (let i = 0; i < 30; i++) expectStatus(await gru.post(`/projects/${pro.project}/keys`, { name: `k${i}`, scopes: ["db:read"] }, { token: pro.token }), 201, "more keys");
    const template = linkedCollections(300);
    expectStatus(await gru.post(`/projects/${big.project}/schema-templates`, { name: "suite", version: 1, collections: template }, { token: big.token, timeoutMs: 60_000 }), 200, "template");
    expectStatus(await gru.send("PUT", `/projects/${big.project}/tenancy`, { token: big.token, json: { personalDatabases: false, types: [{ key: "organization", label: "Organization", databases: [{ name: "main", template: "suite", version: 1 }] }] } }), 200, "tenancy");
    const tenantDatabases: string[] = [];
    for (let i = 0; i < 6; i++) {
      const tenant = await patient("tenant", 200, () => gru.post(`/projects/${big.project}/tenants`, { type: "organization", externalId: `club-${i}`, displayName: `Club ${i}` }, { token: big.token }));
      const directory = await patient("directory", 200, () => gru.get(`/projects/${big.project}/database-directory?tenantId=${String(tenant["id"])}`, { token: big.token }));
      const name = str(field(obj(arr(directory["items"], "items")[0], "item"), "database.name", "directory"), "name");
      tenantDatabases.push(name);
      if (i === 5) continue;
      for (let j = 0; j < 4; j++) await patient("tenant document", 201, () => gru.post(`/projects/${big.project}/databases/${name}/collections/part_000/documents`, { id: `t${j}`, title: `club ${i} ${j}` }, { token: big.token, timeoutMs: 90_000 }));
      databases[`p_${big.project}_${name}`] = { project: big.project, token: big.token, regions: everywhere, docs: 4, kind: "tenant, 300 collections" };
    }
    const tenantKey = str(expectJson(await gru.post(`/projects/${big.project}/keys`, { name: "tenant-key", scopes: ["db:read", "db:write"], tenants: { mode: "selected", externalIdPrefixes: ["club-1"] }, projectDatabases: false }, { token: big.token }), 201, "key for tenants")["secret"], "secret");
    log("tenants with 300 collections each");

    for (const [name, regions] of [["all2", everywhere], ["all4", everywhere], ["onlyfra", ["fra"]]] as const) {
      const at = regions.length === 1 ? fra : gru;
      const base = `/projects/${big.project}/databases/${name}/queues/work`;
      const options = { token: big.token };
      const call = (route: string, body: unknown) => patient(`${route} on ${name}`, 200, () => at.post(`${base}/${route}`, body, options));
      await patient("queue settings", 200, () => at.send("PATCH", base, { token: big.token, json: { maxAttempts: 1, visibilitySeconds: 1 } }));
      for (let i = 0; i < queueCounts.dead; i++) await call("send", { body: { dead: i } });
      await call("receive", { limit: queueCounts.dead });
      await delay(1_600);
      await call("receive", { limit: 1 });
      await patient("queue settings", 200, () => at.send("PATCH", base, { token: big.token, json: { maxAttempts: 5, visibilitySeconds: 3_600 } }));
      for (let i = 0; i < queueCounts.finished + queueCounts.leased; i++) await call("send", { body: { early: i } });
      const taken = arr((await call("receive", { limit: queueCounts.finished + queueCounts.leased }))["messages"], "messages").map((message) => obj(message, "message"));
      for (const message of taken.slice(0, queueCounts.finished)) await call("ack", { id: message["id"], lease: message["lease"] });
      for (let i = 0; i < queueCounts.waiting; i++) await call("send", { body: { waiting: i } });
      for (let i = 0; i < queueCounts.delayed; i++) await call("send", { body: { delayed: i }, delayMs: 86_400_000 });
    }
    log("queues");

    const files: Record<string, string> = {};
    for (const [bucket, at] of [["photos", gru], ["papers", sjc]] as const) {
      await patient("bucket", 201, () => at.post(`/projects/${big.project}/buckets`, { name: bucket }, { token: big.token }));
      await delay(1_000);
      for (let i = 0; i < 20; i++) {
        const body = randomBytes([900, 40_000, 700_000][i % 3] ?? 900);
        await patient("file", 200, () => at.send("PUT", `/projects/${big.project}/buckets/${bucket}/objects/f${i}.bin`, { token: big.token, body }));
        files[`${bucket}/f${i}.bin`] = createHash("sha256").update(body).digest("hex");
      }
    }
    expectStatus(await gru.post(`/projects/${big.project}/webhooks`, { url: `http://127.0.0.1:${webhookPort}/hook`, events: ["document.created"] }, { token: big.token }), 201, "webhook");
    const app = await buildWasmFixture("ts");
    await deployWasmRelease(gru, big.token, big.project, "counter", app.bytes, { abi: 2, name: "counter", wire: "json", instances: "long-lived", databases: { main: { name: "all0", access: "write" } } });
    log("files, webhook and app");

    const system = "/projects/00000000000000000000000001/databases/system";
    expectStatus(await gru.post(`${system}/collections`, { name: "history", mode: "Schemaless" }, { token: owner.token }), 201, "collection for history");
    await inBatches(Math.ceil(systemRows / 1_000), 3, async (i) => patient("history", 201, () => gru.post(`${system}/collections/history/bulk/insert`, { documents: Array.from({ length: 1_000 }, (_, j) => ({ id: `h-${i}-${j}`, at: i * 1_000 + j, what: "log entry", who: randomUUID() })) }, { token: owner.token, timeoutMs: 60_000 })));
    log(`${systemRows} rows of history in the system database`);

    for (const name of ["all3", "pro3", "all6"]) {
      const customer = name.startsWith("pro") ? pro : big;
      await patient(`cold ${name}`, 200, () => gru.post(`/projects/${customer.project}/databases/${name}/evict`, {}, { token: customer.token }));
      const key = `p_${customer.project}_${name}`;
      databases[key] = { ...databases[key]!, kind: "cold on gru-1" };
    }
    const state: SceneState = { owner: owner.token, customers: [pro, big, free], databases, endedKey: str(endedKey["secret"], "ended"), tenantKey, tenantDatabases, files, systemRows };
    fs.writeFileSync(path.join(fleet.dir, "scene.json"), JSON.stringify(state, null, 1));
    await settled(fleet, names, 180_000);
    await delay(8_000);
    log("every server has everything");
    for (const name of names) await fleet.stopNode(name);
    await fleet.close();
    for (const name of names) forgetDeletes(fleet.data(name), big.project);
    fs.rmSync(snapshotDir, { recursive: true, force: true });
    await copyTree(fleet.dir, snapshotDir);
    log(`the scene is saved in ${snapshotDir}`);
  } finally {
    await fleet.close();
  }
}

type Position = { readonly last: number; readonly read: ReadonlyMap<string, number> };

function positions(dataDir: string): Map<string, Position> {
  const found = new Map<string, Position>();
  for (const [key, file] of databaseFiles(dataDir)) {
    const db = openToRead(file);
    try {
      const [log, cursors] = key === "files" ? ["file_oplog", "file_peer_cursors"] : ["_ts_oplog", "_ts_peer_cursors"];
      const columns = (db.prepare(`PRAGMA table_info(${cursors})`).all() as { name: string }[]).map((column) => column.name);
      if (columns.length === 0) continue;
      const position = columns.find((name) => name === "last_seq") ?? columns.find((name) => name.endsWith("seq")) ?? "last_seq";
      const last = Number((db.prepare(`SELECT COALESCE(MAX(seq), 0) AS last FROM ${log}`).get() as { last: number }).last);
      const read = new Map((db.prepare(`SELECT ${columns[0]} AS node, ${position} AS seq FROM ${cursors}`).all() as { node: string; seq: number }[]).map((row) => [row.node, Number(row.seq)]));
      found.set(key, { last, read });
    } catch (error) {
      if (!String(error).includes("locked")) throw error;
    } finally {
      db.close();
    }
  }
  return found;
}

export function unread(fleet: Fleet, names: readonly string[]): string[] {
  const all = new Map(names.map((name) => [name, positions(fleet.data(name))]));
  const open: string[] = [];
  for (const [reader, mine] of all) {
    for (const [source, theirs] of all) {
      if (reader === source) continue;
      for (const [key, { last }] of theirs) {
        const here = mine.get(key);
        if (here !== undefined && last > (here.read.get(source) ?? 0)) open.push(`${reader} has read ${here.read.get(source) ?? 0} of ${last} of ${key.replace(/^p_[0-9A-Z]{26}_/, "")} on ${source}`);
      }
    }
  }
  return open;
}

export async function settled(fleet: Fleet, names: readonly string[], limit: number): Promise<number> {
  const begun = performance.now();
  await until("every server is caught up", limit, async () => {
    for (const name of names) {
      const status = expectJson(await fleet.of(name).internal.get("/internal/replication/status", { headers: fleet.agent(name) }), 200, "status");
      const convergence = obj(status["convergence"], "convergence");
      const behind = ["behindDatabases", "failingDatabases", "unfinishedCopies", "stalledDatabases"].map((key) => Number(convergence[key] ?? 0));
      if (behind.some((count) => count > 0) || convergence["initialSyncComplete"] !== true) throw new Error(`${name} behind ${JSON.stringify(convergence).slice(0, 500)}`);
    }
    const open = unread(fleet, names);
    if (open.length > 0) throw new Error(`${open.length} logs not read to the end: ${open.slice(0, 6).join("; ")}`);
  }, 1_000);
  return performance.now() - begun;
}

function forgetDeletes(dataDir: string, project: string): void {
  const file = path.join(dataDir, "dbs", "_system.db");
  const db = new DatabaseSync(file);
  try {
    for (const name of ["old0", "old1", "old2"]) {
      const key = `p_${project}_${name}`;
      db.prepare("DELETE FROM _ts_oplog WHERE kind = 'db_delete' AND json_extract(payload, '$.databaseKey') = ?").run(key);
      db.prepare("DELETE FROM _ts_db_tombstones WHERE database_key = ?").run(key);
    }
  } finally {
    db.close();
  }
}

export const readScene = (dir: string): SceneState => JSON.parse(fs.readFileSync(path.join(dir, "scene.json"), "utf8")) as SceneState;
