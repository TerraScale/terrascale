import { arr, equal, isObject, num, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";
import { createKey, createProject, DbClient, expectClientError, expectError, freshUser, toDoc, type FreshUser } from "./support.ts";

const names = (value: unknown, label: string): string[] =>
  arr(value, label).map((item, i) => str(obj(item, `${label}[${i}]`)["name"], `${label}[${i}].name`));

const sorted = (values: readonly string[]): string[] => [...values].sort();

const at = (field: string, op: string, value: unknown): JsonObject => ({ op, field, value });

export async function engineAdvancedPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  let user: FreshUser | undefined;
  let projectId = "";
  let db: DbClient | undefined;
  const use = (): DbClient => {
    ok(db !== undefined, "engine_advanced bootstrap did not complete");
    return db;
  };
  const owner = (): string => {
    ok(user !== undefined, "engine_advanced user bootstrap did not complete");
    return user.token;
  };

  await step("bootstrap a dedicated account, project, API key and database advdb", async () => {
    user = await freshUser(http, "engine-adv");
    projectId = await createProject(http, user.token, "engine_advanced");
    const key = await createKey(http, user.token, projectId, "engine-adv-key");
    expectJson(await http.post(`/projects/${projectId}/databases`, { name: "advdb" }, { token: key.secret }), 201, "POST databases advdb");
    db = new DbClient(http, key.secret, `/projects/${projectId}/databases/advdb`);
  });

  await step("schema evolution: POST /fields adds a column and backfills its default on existing rows", async () => {
    const d = use();
    await d.collection({ name: "members", mode: "Schema", fields: [{ name: "email", type: "Text", required: true, unique: true }] });
    await d.insert("members", { id: "mem_1", email: "one@example.com" });
    await d.insert("members", { id: "mem_2", email: "two@example.com" });
    const def = expectJson(await d.post("/collections/members/fields", { field: { name: "tier", type: "Text", required: true, defaultValue: "basic" } }), 200, "POST members/fields tier");
    ok(names(def["fields"], "members.fields").includes("tier"), "tier must be listed after POST /fields");
    const backfilled = toDoc(expectJson(await d.get("/collections/members/documents/mem_1"), 200, "GET mem_1 after backfill"), "mem_1");
    equal(backfilled.data["tier"], "basic", "mem_1.tier backfilled");
    equal((await d.query("members", { where: at("tier", "Eq", "basic") })).total, 2, "backfilled rows queryable by tier");
    expectJson(await d.post("/collections/members/fields", { field: { name: "nickname", type: "Text" } }), 200, "POST members/fields nickname");
    await d.insert("members", { id: "mem_3", email: "three@example.com", tier: "pro", nickname: "trio" });
  });

  await step("schema evolution: DELETE /fields/{field} drops the column from schema and documents", async () => {
    const d = use();
    const def = expectJson(await d.delete("/collections/members/fields/nickname"), 200, "DELETE members/fields/nickname");
    ok(!names(def["fields"], "members.fields").includes("nickname"), "nickname must be gone from the schema");
    const doc = toDoc(expectJson(await d.get("/collections/members/documents/mem_3"), 200, "GET mem_3 after drop"), "mem_3");
    ok(!("nickname" in doc.data), `dropped field must not be returned, got ${JSON.stringify(doc.data)}`);
    const rejected = await d.post("/collections/members/documents", { id: "mem_4", email: "four@example.com", nickname: "x" });
    expectError(rejected, 400, "validation_error", "insert with dropped field");
  });

  await step("schema evolution: POST /relations adds an include-able relation and DELETE /relations/{relation} drops it", async () => {
    const d = use();
    await d.collection({ name: "badges", mode: "Schema", fields: [{ name: "member_id", type: "Ref", refCollection: "members", required: true }, { name: "label", type: "Text", required: true }] });
    await d.insert("badges", { id: "bdg_1", member_id: "mem_1", label: "early" });
    await d.insert("badges", { id: "bdg_2", member_id: "mem_1", label: "helpful" });
    const added = expectJson(
      await d.post("/collections/members/relations", { relation: { name: "awards", targetCollection: "badges", localField: "id", targetField: "member_id", many: true } }),
      200,
      "POST members/relations awards",
    );
    ok(names(added["relations"], "members.relations").includes("awards"), "awards relation must be listed");
    const withAwards = await d.query("members", { where: at("id", "Eq", "mem_1"), include: [{ relation: "awards" }] });
    equal(sorted(arr(withAwards.items[0]?.data["awards"], "mem_1.awards").map((b, i) => str(obj(b, `award ${i}`)["id"], `award ${i}.id`))), ["bdg_1", "bdg_2"], "awards include");
    const dropped = expectJson(await d.delete("/collections/members/relations/awards"), 200, "DELETE members/relations/awards");
    ok(!names(dropped["relations"], "members.relations").includes("awards"), "awards relation must be gone");
    expectClientError(await d.post("/collections/members/query", { include: [{ relation: "awards" }] }), "include of a dropped relation");
  });

  await step("schema evolution: GET /indexes lists indexes and DELETE /indexes/{index} drops them (404 index_not_found when missing)", async () => {
    const d = use();
    expectJson(await d.post("/collections/members/indexes", { name: "idx_members_tier", fields: ["tier"] }), 201, "POST members/indexes");
    const listed = expectJson(await d.get("/collections/members/indexes"), 200, "GET members/indexes");
    const idx = arr(listed["items"], "indexes.items").find((i) => isObject(i) && i["name"] === "idx_members_tier");
    ok(idx !== undefined, `GET /indexes must list idx_members_tier: ${JSON.stringify(listed)}`);
    const deleted = expectJson(await d.delete("/collections/members/indexes/idx_members_tier"), 200, "DELETE idx_members_tier");
    equal(deleted, { id: "idx_members_tier", deleted: true }, "index delete body");
    const after = expectJson(await d.get("/collections/members/indexes"), 200, "GET members/indexes after drop");
    ok(!arr(after["items"], "indexes.items").some((i) => isObject(i) && i["name"] === "idx_members_tier"), "dropped index must not be listed");
    expectError(await d.delete("/collections/members/indexes/idx_members_tier"), 404, "index_not_found", "DELETE missing index");
    expectError(await d.delete("/collections/members/indexes/idx_never_existed"), 404, "index_not_found", "DELETE never-created index");
  });

  await step("schema evolution: DELETE /collections/{c} drops a collection and its documents", async () => {
    const d = use();
    await d.collection({ name: "scratch", mode: "Schemaless" });
    await d.insert("scratch", { id: "s1", v: 1 });
    equal(expectJson(await d.delete("/collections/scratch"), 200, "DELETE collections/scratch"), { id: "scratch", deleted: true }, "drop collection body");
    expectError(await d.get("/collections/scratch"), 404, "collection_not_found", "GET dropped collection");
    expectError(await d.get("/collections/scratch/documents/s1"), 404, "collection_not_found", "GET document of dropped collection");
    await d.collection({ name: "scratch", mode: "Schemaless" });
    equal((await d.query("scratch", {})).total, 0, "recreated collection starts empty");
    expectJson(await d.delete("/collections/scratch"), 200, "DELETE recreated scratch");
  });

  await step("GET /databases/{db} reports database info with collection count, tier and seq", async () => {
    const info = expectJson(await use().get(""), 200, "GET databases/advdb");
    equal(info["name"], "advdb", "db.name");
    equal(info["projectId"], projectId, "db.projectId");
    str(info["id"], "db.id");
    equal(info["collectionCount"], 2, "db.collectionCount");
    equal(info["tier"], "hot", "db.tier");
    equal(info["hot"], true, "db.hot");
    ok(num(info["lastSeq"], "db.lastSeq") > 0, "db.lastSeq must be > 0");
    ok(num(info["localBytes"], "db.localBytes") > 0, "db.localBytes must be > 0");
  });

  await step("DELETE /databases/{db} removes it and recreating the same name starts clean", async () => {
    const token = owner();
    const base = `/projects/${projectId}/databases/dropme`;
    expectJson(await http.post(`/projects/${projectId}/databases`, { name: "dropme" }, { token }), 201, "POST databases dropme");
    expectJson(await http.post(`${base}/collections`, { name: "things", mode: "Schemaless" }, { token }), 201, "POST dropme collection");
    expectJson(await http.post(`${base}/collections/things/documents`, { id: "t1", v: 1 }, { token }), 201, "POST dropme doc");
    equal(expectJson(await http.delete(base, { token }), 200, "DELETE databases/dropme"), { id: "dropme", deleted: true }, "database delete body");
    expectError(await http.get(base, { token }), 404, "database_not_found", "GET deleted database");
    expectError(await http.delete(base, { token }), 404, "database_not_found", "DELETE deleted database again");
    expectJson(await http.post(`/projects/${projectId}/databases`, { name: "dropme" }, { token }), 201, "POST databases dropme again");
    const collections = expectJson(await http.get(`${base}/collections`, { token }), 200, "GET recreated collections");
    equal(arr(collections["items"], "recreated collections").length, 0, "recreated database has no collections");
    expectJson(await http.delete(base, { token }), 200, "DELETE recreated dropme");
  });

  await step("DateTime filters normalize Z, .000Z and +02:00 offsets for exact Eq, Gt and Lt", async () => {
    const d = use();
    await d.collection({ name: "meetings", mode: "Schema", fields: [{ name: "title", type: "Text", required: true }, { name: "at", type: "DateTime", required: true }] });
    await d.insert("meetings", { id: "m_morning", title: "standup", at: "2026-01-01T10:00:00Z" });
    await d.insert("meetings", { id: "m_noon", title: "lunch", at: "2026-01-01T12:00:00Z" });
    await d.insert("meetings", { id: "m_afternoon", title: "review", at: "2026-01-01T16:00:00+02:00" });
    const q = (where: JsonObject): Promise<string[]> => d.ids("meetings", { where, sort: [{ field: "at", direction: "Asc" }] });
    equal(await q(at("at", "Eq", "2026-01-01T12:00:00Z")), ["m_noon"], "Eq Z");
    equal(await q(at("at", "Eq", "2026-01-01T12:00:00.000Z")), ["m_noon"], "Eq .000Z");
    equal(await q(at("at", "Eq", "2026-01-01T14:00:00+02:00")), ["m_noon"], "Eq +02:00");
    equal(await q(at("at", "Eq", "2026-01-01T14:00:00Z")), ["m_afternoon"], "Eq stored +02:00 value via Z");
    equal(await q(at("at", "Gt", "2026-01-01T13:00:00+02:00")), ["m_noon", "m_afternoon"], "Gt +02:00");
    equal(await q(at("at", "Gt", "2026-01-01T12:00:00.000Z")), ["m_afternoon"], "Gt .000Z is strict");
    equal(await q(at("at", "Lt", "2026-01-01T12:00:00Z")), ["m_morning"], "Lt Z is strict");
    equal(await q(at("at", "Lt", "2026-01-01T14:00:00.000+02:00")), ["m_morning"], "Lt .000+02:00");
    expectError(await d.post("/collections/meetings/query", { where: at("at", "Eq", "not-a-date") }), 400, "validation_error", "non ISO-8601 DateTime filter");
  });

  await step("query operators: NotIn, IContains, ArrayContains and Exists", async () => {
    const d = use();
    await d.collection({ name: "items", mode: "Schemaless" });
    await d.insert("items", { id: "i1", name: "Red Apple", color: "red", tags: ["fruit", "sweet"], rank: 1, featured: true });
    await d.insert("items", { id: "i2", name: "green APPLE pie", color: "green", tags: ["dessert", "sweet"], rank: 2 });
    await d.insert("items", { id: "i3", name: "Blue Cheese", color: "blue", tags: ["dairy"], rank: 3, featured: false });
    await d.insert("items", { id: "i4", name: "Banana", color: "yellow", tags: [], rank: 4 });
    const q = (where: JsonObject): Promise<string[]> => d.ids("items", { where, sort: [{ field: "rank", direction: "Asc" }] });
    equal(await q(at("color", "NotIn", ["red", "blue"])), ["i2", "i4"], "NotIn");
    equal(await q(at("name", "IContains", "apple")), ["i1", "i2"], "IContains case-insensitive");
    equal(await q(at("name", "Contains", "Apple")), ["i1"], "Contains stays case-sensitive");
    equal(await q(at("tags", "ArrayContains", "sweet")), ["i1", "i2"], "ArrayContains sweet");
    equal(await q(at("tags", "ArrayContains", "dairy")), ["i3"], "ArrayContains dairy");
    equal(await q(at("featured", "Exists", true)), ["i1", "i3"], "Exists true");
    equal(await q(at("featured", "Exists", false)), ["i2", "i4"], "Exists false");
    equal(await q({ op: "Exists", field: "featured" }), ["i1", "i3"], "Exists without value");
  });

  await step("cursor pagination: nextCursor walks every row exactly once with includeTotal false", async () => {
    const d = use();
    const seen: string[] = [];
    let cursor: unknown = undefined;
    for (let page = 0; page < 10; page += 1) {
      const request: JsonObject = { limit: 2, includeTotal: false, sort: [{ field: "rank", direction: "Asc" }], ...(cursor === undefined ? {} : { cursor }) };
      const res = await d.query("items", request);
      equal(res.total, -1, `page ${page} total with includeTotal false`);
      seen.push(...res.items.map((x) => x.id));
      if (res.nextCursor === null || res.nextCursor === undefined) {
        break;
      }
      cursor = str(res.nextCursor, `page ${page} nextCursor`);
    }
    equal(seen, ["i1", "i2", "i3", "i4"], "cursor pages");
    const withTotal = await d.query("items", { limit: 2, sort: [{ field: "rank", direction: "Asc" }] });
    equal(withTotal.total, 4, "includeTotal default true");
    expectClientError(await d.post("/collections/items/query", { limit: 2, offset: 1, cursor: str(withTotal.nextCursor, "nextCursor") }), "cursor combined with offset");
  });

  await step("schemaless include matches numeric and boolean relation keys", async () => {
    const d = use();
    await d.collection({ name: "plans", mode: "Schemaless" });
    await d.insert("plans", { id: "p_42", code: 42, label: "answer" });
    await d.insert("plans", { id: "p_7", code: 7, label: "lucky" });
    await d.collection({ name: "flags", mode: "Schemaless" });
    await d.insert("flags", { id: "f_on", enabled: true, label: "on" });
    await d.insert("flags", { id: "f_off", enabled: false, label: "off" });
    await d.collection({
      name: "subs",
      mode: "Schemaless",
      relations: [
        { name: "plan", targetCollection: "plans", localField: "plan_code", targetField: "code" },
        { name: "flag", targetCollection: "flags", localField: "active", targetField: "enabled" },
      ],
    });
    await d.insert("subs", { id: "s_a", plan_code: 42, active: true });
    await d.insert("subs", { id: "s_b", plan_code: 7, active: false });
    const res = await d.query("subs", { sort: [{ field: "id", direction: "Asc" }], include: [{ relation: "plan" }, { relation: "flag" }] });
    equal(res.items.map((x) => x.id), ["s_a", "s_b"], "subs ids");
    equal(obj(res.items[0]?.data["plan"], "s_a.plan")["id"], "p_42", "numeric include s_a");
    equal(obj(res.items[1]?.data["plan"], "s_b.plan")["id"], "p_7", "numeric include s_b");
    equal(obj(res.items[0]?.data["flag"], "s_a.flag")["id"], "f_on", "boolean include true");
    equal(obj(res.items[1]?.data["flag"], "s_b.flag")["id"], "f_off", "boolean include false");
  });

  await step("optimistic concurrency: stale If-Match / expectedUpdatedAt returns 412, matching version returns 200", async () => {
    const d = use();
    await d.collection({ name: "docs", mode: "Schemaless" });
    const created = await d.insert("docs", { id: "d1", title: "v1", note: "keep", draft: true });
    const updated = toDoc(expectJson(await d.patch("/collections/docs/documents/d1", { title: "v2" }, { "if-match": created.updatedAt }), 200, "PATCH d1 If-Match current"), "d1 v2");
    equal(updated.data["title"], "v2", "d1.title after If-Match update");
    ok(updated.updatedAt !== created.updatedAt, "updatedAt must advance after an update");
    expectError(await d.patch("/collections/docs/documents/d1", { title: "stale" }, { "if-match": created.updatedAt }), 412, "precondition_failed", "PATCH d1 stale If-Match");
    expectError(await d.patch(`/collections/docs/documents/d1?expectedUpdatedAt=${encodeURIComponent(created.updatedAt)}`, { title: "stale" }), 412, "precondition_failed", "PATCH d1 stale expectedUpdatedAt");
    const v3 = toDoc(expectJson(await d.patch(`/collections/docs/documents/d1?expectedUpdatedAt=${encodeURIComponent(updated.updatedAt)}`, { title: "v3" }), 200, "PATCH d1 expectedUpdatedAt current"), "d1 v3");
    equal(v3.data["title"], "v3", "d1.title after expectedUpdatedAt update");
    expectError(await d.delete("/collections/docs/documents/d1", { "if-match": updated.updatedAt }), 412, "precondition_failed", "DELETE d1 stale If-Match");
    expectJson(await d.get("/collections/docs/documents/d1"), 200, "GET d1 after stale delete");
    equal(expectJson(await d.delete(`/collections/docs/documents/d1?expectedUpdatedAt=${encodeURIComponent(v3.updatedAt)}`), 200, "DELETE d1 matching")["deleted"], true, "conditional delete");
    expectError(await d.get("/collections/docs/documents/d1"), 404, "document_not_found", "GET d1 after delete");
  });

  await step("PATCH $unset removes keys and rejects system or required fields", async () => {
    const d = use();
    await d.insert("docs", { id: "d2", title: "t", note: "remove me", nested: { a: 1 }, keep: 1 });
    const patched = toDoc(expectJson(await d.patch("/collections/docs/documents/d2", { $unset: ["note", "nested"], keep: 2 }), 200, "PATCH d2 $unset"), "d2");
    equal(patched.data, { title: "t", keep: 2 }, "d2 data after $unset");
    const fetched = toDoc(expectJson(await d.get("/collections/docs/documents/d2"), 200, "GET d2"), "d2 get");
    equal(fetched.data, { title: "t", keep: 2 }, "d2 persisted after $unset");
    expectError(await d.patch("/collections/docs/documents/d2", { $unset: ["id"] }), 400, "validation_error", "$unset id");
    expectError(await d.patch("/collections/members/documents/mem_1", { $unset: ["email"] }), 400, "validation_error", "$unset required field");
    expectError(await d.patch("/collections/docs/documents/d2", { $unset: "title" }), 400, "validation_error", "$unset non-array");
  });

  await step("bulk: POST /bulk/update and /bulk/delete apply to every match", async () => {
    const d = use();
    await d.collection({ name: "tasks", mode: "Schemaless" });
    for (let i = 1; i <= 6; i += 1) {
      await d.insert("tasks", { id: `t${i}`, status: i <= 4 ? "open" : "done", n: i });
    }
    const upd = expectJson(await d.post("/collections/tasks/bulk/update", { where: at("status", "Eq", "open"), set: { status: "archived", flagged: true } }), 200, "POST bulk/update");
    equal(upd["matched"], 4, "bulk update matched");
    equal(upd["affected"], 4, "bulk update affected");
    equal(sorted(arr(upd["ids"], "bulk update ids").map((x) => str(x, "id"))), ["t1", "t2", "t3", "t4"], "bulk update ids");
    equal(await d.ids("tasks", { where: at("status", "Eq", "archived"), sort: [{ field: "n", direction: "Asc" }] }), ["t1", "t2", "t3", "t4"], "archived after bulk update");
    const del = expectJson(await d.post("/collections/tasks/bulk/delete", { where: at("flagged", "Eq", true) }), 200, "POST bulk/delete");
    equal(del["matched"], 4, "bulk delete matched");
    equal(del["affected"], 4, "bulk delete affected");
    equal(await d.ids("tasks", { sort: [{ field: "n", direction: "Asc" }] }), ["t5", "t6"], "tasks after bulk delete");
    expectError(await d.post("/collections/tasks/bulk/delete", {}), 400, "validation_error", "bulk delete without where");
    expectError(await d.post("/collections/tasks/bulk/update", { set: { x: 1 } }), 400, "validation_error", "bulk update without where");
  });

  await step("malformed payloads: integer enums mode 999 / op 999 return 400 envelopes, never 500", async () => {
    const d = use();
    expectClientError(await d.post("/collections", { name: "bad_mode", mode: 999 }), "collection mode 999");
    expectClientError(await d.post("/collections", { name: "bad_mode", mode: 1 }), "collection mode 1");
    expectClientError(await d.post("/collections", { name: "bad_type", mode: "Schema", fields: [{ name: "x", type: 999 }] }), "field type 999");
    expectClientError(await d.post("/collections/items/query", { where: { op: 999, field: "color", value: "red" } }), "filter op 999");
    expectClientError(await d.post("/collections/items/query", { sort: [{ field: "rank", direction: 5 }] }), "sort direction 5");
    expectClientError(await d.post("/transactions", { operations: [{ op: 999, collection: "items", id: "x", data: {} }] }), "transaction op 999");
    expectError(await d.get("/collections/bad_mode"), 404, "collection_not_found", "bad_mode never created");
  });

  await step("malformed payloads: null and missing JSON fields return 400 envelopes, never 500", async () => {
    const token = owner();
    const xff = { "x-forwarded-for": "203.0.113.251" };
    expectClientError(await http.post("/auth/register", {}, { headers: xff }), "POST /auth/register {}");
    expectClientError(await http.post("/auth/register", { email: null, password: null, name: null }, { headers: xff }), "POST /auth/register nulls");
    expectError(await http.post("/auth/login", {}, { headers: xff }), 401, "invalid_credentials", "POST /auth/login {}");
    expectClientError(await http.post("/projects", {}, { token }), "POST /projects {}");
    expectClientError(await http.post("/projects", { name: null }, { token }), "POST /projects name null");
    expectClientError(await http.post(`/projects/${projectId}/databases`, {}, { token }), "POST /databases {}");
    expectClientError(await http.post(`/projects/${projectId}/databases`, { name: null }, { token }), "POST /databases name null");
    expectClientError(await http.post(`/projects/${projectId}/buckets`, {}, { token }), "POST /buckets {}");
    expectClientError(await http.post(`/projects/${projectId}/keys`, {}, { token }), "POST /keys {}");
    expectClientError(await http.send("POST", "/projects", { token, body: "{not json", contentType: "application/json" }), "POST /projects broken JSON");
    expectClientError(await http.send("POST", "/projects", { token, body: "[1,2,3]", contentType: "application/json" }), "POST /projects JSON array");
    expectClientError(await use().post("/collections/items/documents", null), "POST document null body");
  });

  await step("malformed payloads: broken /oauth/token form bodies return 400, never 500", async () => {
    const xff = { "x-forwarded-for": "203.0.113.252" };
    const form = async (body: string, label: string): Promise<void> => {
      const res = await http.send("POST", "/oauth/token", { body, contentType: "application/x-www-form-urlencoded", headers: xff });
      ok(res.status === 400 || res.status === 401, `${label}: expected 400/401 but got ${res.status} ${res.text.slice(0, 300)}`);
      ok(res.status < 500, `${label} must never 500`);
      str(obj(res.body, `${label} body`)["error"], `${label} error`);
    };
    await form("%%%=&&=%zz", "percent-garbage form");
    await form("grant_type=authorization_code&grant_type=refresh_token", "duplicate grant_type");
    await form("", "empty form");
    await form(`grant_type=${"x".repeat(20_000)}`, "oversized form field");
    const json = await http.send("POST", "/oauth/token", { body: "{", contentType: "application/json", headers: xff });
    ok(json.status >= 400 && json.status < 500, `broken JSON /oauth/token must be 4xx, got ${json.status}`);
  });

  await step("database event counters stay consistent after all advanced writes", async () => {
    const info = expectJson(await use().get(""), 200, "GET advdb final");
    ok(num(info["collectionCount"], "collectionCount") >= 7, `advdb must have the advanced collections, got ${String(info["collectionCount"])}`);
    expectStatus(await http.get(`/projects/${projectId}/databases/advdb/collections`, { token: owner() }), 200, "GET collections with owner session");
  });
}
