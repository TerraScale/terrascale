import { randomUUID } from "node:crypto";
import { readdir } from "node:fs/promises";
import { arr, equal, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, type HttpClient } from "../http.ts";
import { createKey } from "../tenant.ts";

const notes = { name: "notes", mode: "Schema", fields: [{ name: "title", type: "Text", required: true }] };

const template = (version: number, extra: readonly object[] = []) => ({
  name: "tasks",
  version,
  collections: [{ ...notes, fields: [...notes.fields, ...extra] }],
});

export const directoryOf = async (http: HttpClient, projectId: string, tenantId: string, token: string): Promise<JsonObject[]> =>
  arr(expectJson(await http.get(`/projects/${projectId}/database-directory${tenantId === "" ? "" : `?tenantId=${tenantId}`}`, { token }), 200, "directory")["items"], "directory.items")
    .map((item, i) => obj(obj(item, `directory[${i}]`)["database"], `directory[${i}].database`));

const binding = (database: JsonObject, label: string): JsonObject => obj(database["tenant"], `${label}.tenant`);

const names = (items: readonly JsonObject[], label: string): string[] => items.map((item, i) => str(item["name"], `${label}[${i}].name`)).sort();

export async function tenantLifecycle(ctx: Context): Promise<void> {
  const { http } = ctx;
  const registered = expectJson(
    await http.post("/auth/register", { email: `tenancy-${randomUUID().slice(0, 8)}@example.com`, password: "correct-horse-battery-staple", name: "tenancy" }),
    201,
    "register free tenancy owner",
  );
  const token = str(registered["token"], "tenancy owner token");
  const projectId = str(expectJson(await http.post("/projects", { name: "tenancy" }, { token }), 201, "POST tenancy project")["id"], "project.id");
  const base = `/projects/${projectId}`;
  expectJson(await http.post(`${base}/schema-templates`, template(1), { token }), 200, "publish tasks v1");
  const pinned = { name: "main", template: "tasks", version: 1 };
  expectJson(
    await http.send("PUT", `${base}/tenancy`, { token, json: { personalDatabases: false, types: [{ key: "organization", label: "Organization", databases: [pinned, { name: "files" }] }] } }),
    200,
    "PUT tenancy",
  );
  const plain = expectJson(await http.post(`${base}/databases`, { name: "plain" }, { token }), 201, "POST ordinary database");
  equal(plain["tenant"], undefined, "ordinary database has no tenant binding");

  const ensure = (externalId: string) => http.post(`${base}/tenants`, { type: "organization", externalId, displayName: externalId }, { token });
  const [club, clubRetry] = await Promise.all([ensure("club"), ensure("club")]);
  const clubId = str(expectJson(club, 200, "ensure club")["id"], "club.id");
  equal(expectJson(clubRetry, 200, "concurrent retry club")["id"], clubId, "concurrent retry returns the same tenant");
  const crewId = str(expectJson(await ensure("crew"), 200, "ensure crew")["id"], "crew.id");
  equal(expectJson(await ensure("crew"), 200, "retry crew at the database limit")["id"], crewId, "retry at the limit returns the same tenant");
  const refused = expectJson(await ensure("late"), 402, "ensure beyond the database limit");
  equal(refused["code"], "plan_limit_exceeded", "limit error code");

  const [listed, ordinary, extra, tenants, clubDir, crewDir] = await Promise.all([
    http.get(`${base}/databases`, { token }),
    directoryOf(http, projectId, "", token),
    http.post(`${base}/databases`, { name: "extra" }, { token }),
    http.get(`${base}/tenants?type=organization`, { token }),
    directoryOf(http, projectId, clubId, token),
    directoryOf(http, projectId, crewId, token),
  ]);
  equal(names(arr(expectJson(listed, 200, "list project databases")["items"], "databases.items").map((item, i) => obj(item, `databases[${i}]`)), "databases"), ["plain"], "database list keeps ordinary databases");
  equal(names(ordinary, "ordinary"), ["plain"], "unscoped directory keeps ordinary databases");
  equal(expectJson(extra, 402, "ordinary database beyond the limit")["code"], "plan_limit_exceeded", "tenant reservations fill the shared limit");
  equal(arr(expectJson(tenants, 200, "list tenants")["items"], "tenants.items").map((item, i) => obj(item, `tenants[${i}]`)["externalId"]).sort(), ["club", "crew"], "refused tenant was not created");
  for (const [dir, tenantId] of [[clubDir, clubId], [crewDir, crewId]] as const) {
    equal(dir.map((db, i) => binding(db, `directory ${i}`)["name"]).sort(), ["files", "main"], "scoped directory holds the tenant's two databases");
    ok(dir.every((db, i) => binding(db, `directory ${i}`)["tenantId"] === tenantId), "scoped directory holds only that tenant");
  }
  equal(new Set([...names(clubDir, "club"), ...names(crewDir, "crew")]).size, 4, "four distinct tenant databases fill the five slots with plain");
  const reader = await createKey(http, { userToken: token, projectId }, "tenancy-reader", ["read"]);
  equal(expectJson(await http.get(`${base}/database-directory?tenantId=${clubId}`, { token: reader.secret }), 403, "read key tenant scope")["code"], "insufficient_scope", "tenant scope needs admin");

  const capacity = expectJson(await http.get(`${base}/dashboard/database-capacity`, { token }), 200, "reserved slots");
  equal([capacity["used"], capacity["standard"], capacity["tenant"]], [5, 1, 4], "counts include every reservation once");
  const scoped = `${base}/database-directory?acrossTenants=true&environment=production&service=app&search=ma&template=tasks&version=1&limit=1`;
  expectJson(await http.get(scoped, { token: reader.secret }), 403, "cross-tenant directory requires admin");
  const first = expectJson(await http.get(scoped, { token }), 200, "matching databases");
  const cursor = encodeURIComponent(str(first["nextCursor"], "matching cursor"));
  const second = expectJson(await http.get(`${scoped}&cursor=${cursor}`, { token }), 200, "next matching database");
  equal([first, second].map((page) => obj(arr(page["items"], "matches")[0], "match")["tenantDisplayName"]).sort(), ["club", "crew"], "stable across tenants");
  expectJson(await http.get(`${scoped.replace("search=ma", "search=fi")}&cursor=${cursor}`, { token }), 400, "cannot reuse cursor across filters");

  const main = clubDir.find((db) => binding(db, "club")["name"] === "main");
  const files = clubDir.find((db) => binding(db, "club")["name"] === "files");
  ok(main !== undefined && files !== undefined, "club databases");
  equal(binding(files, "files")["state"], "ready", "unpinned tenant database starts ready");
  const name = str(main["name"], "main.name");
  const url = `${base}/databases/${name}`;
  const coll = `${url}/collections/notes`;
  const onDisk = async () => (await readdir(ctx.dataDir, { recursive: true })).some((entry) => entry.includes(name));
  const state = async () => binding(expectJson(await http.get(url, { token }), 200, "GET tenant database"), "main");
  equal({ ...(await state()) }, { tenantId: clubId, name: "main", environment: "production", service: "app", template: "tasks", version: 1, state: "pending" }, "pinned database starts pending");
  equal(arr(expectJson(await http.post(`${coll}/query`, {}, { token }), 200, "pending query")["items"], "pending.items").length, 0, "pending database reads empty");
  ok(!(await onDisk()), "pending database has no file");
  expectJson(await http.post(`${coll}/documents`, { missing: true }, { token }), 400, "template rules apply before activation");
  expectJson(await http.post(`${coll}/documents`, { id: "kept", title: "kept" }, { token }), 201, "first write");
  equal((await state())["state"], "ready", "first write activates the database");
  ok(await onDisk(), "activated database has a file");

  expectJson(await http.post(`${base}/schema-templates`, template(2, [{ name: "owner", type: "Text", required: true }]), { token }), 200, "publish tasks v2");
  const rollout = expectJson(await http.post(`${base}/schema-rollouts`, { template: "tasks", version: 2, databases: [name], preview: false }, { token }), 200, "roll out v2");
  equal(obj(arr(rollout["items"], "rollout.items")[0], "rollout[0]")["state"], "blocked", "required field without data is blocked");
  equal((await state())["version"], 1, "blocked rollout keeps version 1");
  expectJson(await http.post(`${coll}/documents`, { id: "after", title: "after" }, { token }), 201, "write after blocked rollout");
  const rows = arr(expectJson(await http.post(`${coll}/query`, {}, { token }), 200, "query after rollout")["items"], "rows.items");
  equal(rows.map((row, i) => obj(row, `row ${i}`)["id"]).sort(), ["after", "kept"], "blocked rollout preserved data");

  expectJson(await http.post(`${base}/schema-templates`, template(3, [{ name: "tag", type: "Text" }]), { token }), 200, "publish tasks v3");
  const jobs = `${base}/schema-rollout-jobs`;
  const selector = { template: "tasks", fromVersion: 1, version: 3, name: "main", environment: "production", service: "app" };
  expectJson(await http.post(jobs, selector, { token: reader.secret }), 403, "rollout requires admin");
  for (const preview of [true, false]) {
    const response = await http.post(jobs, { ...selector, preview }, { token });
    const job = expectJson(response, 200, "queue schema rollout");
    const deadline = Date.now() + 12_000;
    let latest = job;
    while (["queued", "running"].includes(str(latest["state"], "job state")) && Date.now() < deadline) {
      await new Promise((resolve) => setTimeout(resolve, 100));
      const history = expectJson(await http.get(jobs, { token }), 200, "job history");
      latest = obj(arr(history["items"], "history").find((item) => obj(item, "job")["id"] === job["id"]), "latest job");
    }
    equal([latest["state"], latest["processed"], latest["failed"]], ["completed", 2, 0], "job covers both tenant databases");
    equal((await state())["version"], preview ? 1 : 3, "only apply changes the active version");
  }
}
