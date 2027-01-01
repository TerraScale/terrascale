import { createClient } from "../../../sdk/ts/dist/index.js";
import { createJobQueue } from "../../../sdk/ts/dist/jobs.js";
import { arr, equal, field, num, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, type HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { schemaEditorJourney } from "../schema-editor.ts";

type Doc = {
  readonly id: string;
  readonly data: JsonObject;
};

const toDoc = (value: unknown, label: string): Doc => {
  const doc = obj(value, label);
  return { id: str(doc["id"], `${label}.id`), data: obj(doc["data"], `${label}.data`) };
};

const toItems = (body: JsonObject, label: string): Doc[] =>
  arr(body["items"], `${label}.items`).map((item, i) => toDoc(item, `${label}.items[${i}]`));

const textField = (name: string, extra: JsonObject = {}): JsonObject => ({ name, type: "Text", required: true, ...extra });

export async function enginePhase(ctx: Context, step: Step): Promise<void> {
  let token = "";
  let base = "";
  const http: HttpClient = ctx.http;
  const post = (path: string, json: unknown) => http.post(`${base}${path}`, json, { token });
  const get = (path: string) => http.get(`${base}${path}`, { token });
  const del = (path: string) => http.delete(`${base}${path}`, { token });

  await step("create database, schema collections (UNIQUE + FK) and schemaless collection", async () => {
    const setup = await ctx.ensureDatabase();
    token = setup.key.secret;
    base = setup.base;
    equal(expectJson(await post("/collections", { name: "notes", mode: "Schemaless" }), 201, "POST notes")["mode"], "Schemaless", "notes.mode");
    equal(
      expectJson(
        await post("/collections", {
          name: "users",
          mode: "Schema",
          fields: [textField("email", { unique: true }), textField("name", { searchable: true })],
        }),
        201,
        "POST users",
      )["mode"],
      "Schema",
      "users.mode",
    );
    expectJson(
      await post("/collections", {
        name: "posts",
        mode: "Schema",
        fields: [
          { name: "author_id", type: "Ref", refCollection: "users", required: true, onDelete: "Restrict" },
          textField("title", { searchable: true }),
          { name: "views", type: "Whole", required: true },
        ],
      }),
      201,
      "POST posts",
    );
    expectJson(
      await post("/collections", {
        name: "comments",
        mode: "Schema",
        fields: [{ name: "post_id", type: "Ref", refCollection: "posts", required: true, onDelete: "Cascade" }, textField("body")],
      }),
      201,
      "POST comments",
    );
  });

  await step("CRUD, UNIQUE 409, strict schema 400 and FK Restrict/Cascade", async () => {
    expectJson(await post("/collections/users/documents", { id: "u1", email: "alice@example.com", name: "Alice" }), 201, "insert u1");
    expectJson(await post("/collections/posts/documents", { id: "p1", author_id: "u1", title: "Scaling SQLite", views: 100 }), 201, "insert p1");
    expectJson(await post("/collections/posts/documents", { id: "p2", author_id: "u1", title: "Hybrid Storage", views: 50 }), 201, "insert p2");
    expectJson(await post("/collections/comments/documents", { id: "c1", post_id: "p2", body: "Cascade me" }), 201, "insert c1");
    const patched = toDoc(
      expectJson(await http.send("PATCH", `${base}/collections/posts/documents/p1`, { token, json: { views: 150 } }), 200, "PATCH p1"),
      "PATCH p1",
    );
    equal(patched.data["views"], 150, "p1.views");
    for (const fields of ["title", "views", "title,views", "views,title", "title", "views"]) {
      const projected = toDoc(expectJson(await get(`/collections/posts/documents/p1?select=${fields}`), 200, "read selected fields"), "projected");
      equal(Object.keys(projected.data).sort(), fields.split(",").sort(), "alternating projections keep their own fields");
      for (const name of fields.split(",")) equal(projected.data[name], patched.data[name], "projected value");
    }
    await post("/collections/notes/documents", { id: "n_cap", a: "数".repeat(600_000) });
    equal(
      expectJson(await http.send("PATCH", `${base}/collections/notes/documents/n_cap`, { token, json: { b: "x".repeat(400_000) } }), 400, "PATCH n_cap past the document size cap")["code"],
      "validation_error",
      "document size cap code",
    );
    await del("/collections/notes/documents/n_cap");
    equal(
      expectJson(await post("/collections/users/documents", { id: "u_dup", email: "alice@example.com", name: "Dup" }), 409, "dup email")["code"],
      "unique_violation",
      "unique code",
    );
    equal(
      expectJson(await post("/collections/users/documents", { id: "u_bad", email: "b@example.com", name: "B", extra: 1 }), 400, "unknown field")["code"],
      "validation_error",
      "strict schema code",
    );
    equal(
      expectJson(await post("/collections/posts/documents", { id: "p_bad", author_id: "missing", title: "Orphan", views: 1 }), 409, "dangling ref")["code"],
      "foreign_key_violation",
      "dangling fk code",
    );
    equal(expectJson(await del("/collections/users/documents/u1"), 409, "restrict delete u1")["code"], "foreign_key_violation", "restrict code");
    const searchIds = async (query: string) => toItems(expectJson(await post("/collections/posts/search", { query }), 200, "search posts"), "posts").map((doc) => doc.id);
    equal(await searchIds("Hybrid"), ["p2"], "original title is searchable");
    expectJson(await http.send("PATCH", `${base}/collections/posts/documents/p2`, { token, json: { title: "Replaced title" } }), 200, "rename p2");
    equal(await searchIds("Hybrid"), [], "replaced terms are gone");
    equal(await searchIds("Replaced"), ["p2"], "replacement is searchable");
    expectJson(await del("/collections/posts/documents/p2"), 200, "cascade delete p2");
    equal(await searchIds("Replaced"), [], "deleted terms are gone");
    equal(expectJson(await get("/collections/comments/documents/c1"), 404, "c1 cascaded")["code"], "document_not_found", "c1 cascaded");
  });

  await step("schemaless JSON query, relation include and FTS5 search", async () => {
    expectJson(await post("/collections/notes/documents", { id: "n1", title: "Architecture", meta: { tag: "core" } }), 201, "insert n1");
    expectJson(await post("/collections/notes/documents", { id: "n2", title: "Other", meta: { tag: "misc" } }), 201, "insert n2");
    const jsonQuery = expectJson(await post("/collections/notes/query", { where: { op: "Eq", field: "meta.tag", value: "core" } }), 200, "JSON query");
    equal(toItems(jsonQuery, "notes query").map((d) => d.id), ["n1"], "JSON path filter");
    const withAuthor = expectJson(
      await post("/collections/posts/query", { where: { op: "Eq", field: "id", value: "p1" }, include: [{ relation: "author" }] }),
      200,
      "include author",
    );
    const hit = toItems(withAuthor, "posts include")[0];
    ok(hit !== undefined, "p1 returned");
    equal(field(hit.data, "author.email", "p1.author"), "alice@example.com", "included author email");
    const search = expectJson(await post("/collections/posts/search", { query: "Scaling SQLite" }), 200, "FTS5 search");
    equal(toItems(search, "posts search").map((d) => d.id), ["p1"], "FTS5 search hit");
  });

  await step("shorthand query, GET /documents, filtered search and project-inferred short routes", async () => {
    const dbName = base.split("/").at(-1) ?? "";
    const short = `/databases/${dbName}`;
    const shortList = expectJson(
      await http.get(`${short}/collections/posts/documents?where=${encodeURIComponent(JSON.stringify({ views: { gte: 100 } }))}&sort=-views&include=author&select=title,views`, { token }),
      200,
      "GET short /documents",
    );
    const shortItems = toItems(shortList, "short list");
    equal(shortItems.map((d) => d.id), ["p1"], "short GET /documents filter+sort");
    equal(field(shortItems[0]?.data, "author.email", "short include"), "alice@example.com", "short GET include");
    equal(Object.keys(shortItems[0]?.data ?? {}).sort(), ["author", "title", "views"], "short GET select");
    const shortSearch = expectJson(
      await http.get(`${short}/collections/posts/search?q=Scaling&where=${encodeURIComponent(JSON.stringify({ views: { gte: 100 } }))}&include=author&includeTotal=false`, { token }),
      200,
      "GET short /search",
    );
    equal(toItems(shortSearch, "short search").map((d) => d.id), ["p1"], "GET filtered search hit");
    equal(shortSearch["total"], -1, "search includeTotal=false");
    const nullCheck = expectJson(await post("/collections/notes/query", { where: { op: "Eq", field: "missing_field", value: null } }), 200, "canonical Eq null");
    equal(toItems(nullCheck, "canonical Eq null").length, 2, "canonical Eq null matches IS NULL");
  });

  await step("exact cosine vector search ranks, filters, skips invalid vectors and enforces read scope", async () => {
    expectJson(await post("/collections", { name: "vectors", mode: "Schemaless" }), 201, "POST vectors");
    const documents = [
      { id: "v1", kind: "a", code: "1", emb: [1, 0, 0] },
      { id: "v2", kind: "a", emb: [0.6, 0.8, 0] },
      { id: "v3", kind: "b", tag: "a", code: 1, emb: [3, 0, 0] },
      { id: "v4", kind: "a", emb: [-1, 0, 0] },
      { id: "v5", kind: "a", emb: [0, 0, 0] },
      { id: "v6", kind: "a", emb: [1, 0] },
      { id: "v7", kind: "a", emb: [1, "x", 0] },
      { id: "v8", kind: "a", emb: "[1,0,0]" },
      { id: "v9", kind: "a", emb: [[1], 0, 0] },
      { id: "v10", kind: "a" },
    ];
    expectJson(await post("/collections/vectors/bulk/insert", { documents }), 201, "bulk insert vectors");
    const ranked = (body: JsonObject, label: string): [string, number][] =>
      arr(body["items"], `${label}.items`).map((item, i) => {
        const hit = obj(item, `${label}.items[${i}]`);
        return [str(hit["id"], `${label}.items[${i}].id`), Math.round(num(hit["score"], `${label}.items[${i}].score`) * 1e6) / 1e6];
      });
    const all = expectJson(await post("/collections/vectors/vector-search", { field: "emb", vector: [2, 0, 0] }), 200, "vector search");
    equal(ranked(all, "vector search"), [["v1", 1], ["v3", 1], ["v2", 0.6], ["v4", -1]], "cosine order, id tie-break and skipped invalid vectors");
    const filtered = expectJson(await post("/collections/vectors/vector-search", { field: "emb", vector: [1, 1, 0], where: { kind: "a" }, limit: 2 }), 200, "filtered vector search");
    equal(ranked(filtered, "filtered vector search"), [["v2", 0.989949], ["v1", 0.707107]], "where filter and limit");
    const firstMatch = async (where: JsonObject, vector: number[]) => {
      const response = await post("/collections/vectors/vector-search", { field: "emb", vector, where, limit: 1 });
      return ranked(expectJson(response, 200, "filtered nearest"), "filtered nearest")[0]?.[0];
    };
    equal(await firstMatch({ kind: "a" }, [-1, 0, 0]), "v4", "same filter, new direction");
    equal(await firstMatch({ kind: "a" }, [0, 1, 0]), "v2", "rerank the entire matching set");
    equal(await firstMatch({ kind: "a" }, [1, 0]), "v6", "same filter, new dimensions");
    equal(await firstMatch({ tag: "a" }, [1, 0, 0]), "v3", "different filter field");
    equal(await firstMatch({ code: "1" }, [1, 0, 0]), "v1", "text filter");
    equal(await firstMatch({ code: "1" }, [2, 0, 0]), "v1", "repeated text filter");
    equal(await firstMatch({ code: 1 }, [1, 0, 0]), "v3", "numeric filter stays separate");
    const invalid: [JsonObject, string][] = [
      [{ field: "emb", vector: [] }, "empty vector"],
      [{ field: "emb", vector: [0, 0, 0] }, "zero vector"],
      [{ field: "emb", vector: Array.from({ length: 4097 }, () => 1) }, "4097 dimensions"],
      [{ field: "emb", vector: [1, 0, 0], limit: 1001 }, "limit 1001"],
      [{ field: "id", vector: [1, 0, 0] }, "system field"],
      [{ field: "emb", vector: [1, 0, 0], where: { op: "Eq", field: "bad field!", value: 1 } }, "bad filter"],
    ];
    for (const [body, label] of invalid) {
      equal(expectJson(await post("/collections/vectors/vector-search", body), 400, label)["code"], "validation_error", `${label} code`);
    }
    equal(expectJson(await post("/collections/posts/vector-search", { field: "title", vector: [1] }), 400, "Text field")["code"], "validation_error", "Text field code");
    equal(expectJson(await post("/collections/missing/vector-search", { field: "emb", vector: [1] }), 404, "missing collection")["code"], "collection_not_found", "missing collection code");

    const { a: project, b } = await ctx.ensureProjects();
    const session = await ctx.ensureSession();
    const readKey = str(expectJson(await http.post(`/projects/${project.id}/keys`, { name: "vector-read", scopes: ["read"] }, { token: session.token }), 201, "read key")["secret"], "read key secret");
    const dbName = base.split("/").at(-1) ?? "";
    const nearest = { field: "emb", vector: [0, 1, 0], limit: 1 };
    const vectorUrl = `${base}/collections/vectors/vector-search`;
    const short = expectJson(await http.post(`/databases/${dbName}/collections/vectors/vector-search`, nearest, { token: readKey }), 200, "read key short route");
    equal(ranked(short, "short route"), [["v2", 0.8]], "read-scoped short route");
    const optedIn = await http.post(vectorUrl, nearest, { token, headers: { "x-terrascale-read-cache": "private" } });
    equal(expectJson(optedIn, 200, "repeat vector search"), short, "vector result agrees across routes");
    equal(optedIn.headers.get("cache-control"), "private, max-age=30, must-revalidate", "private vector search");
    const repeated = await http.post(vectorUrl, nearest, { token: readKey });
    equal(expectJson(repeated, 200, "cached vector search"), short, "same result on repeat");
    equal(repeated.headers.get("cache-control"), "no-store", "vector cache policy belongs to the caller");
    const foreign = await ctx.createApiKey(b.id);
    const denied = await http.post(vectorUrl, nearest, { token: foreign.secret });
    ok(denied.status === 403 || denied.status === 404, `foreign project key must not read vectors (got ${denied.status})`);
    expectJson(await http.send("PATCH", `${base}/collections/vectors/documents/v1`, { token, json: { emb: [0, 1, 0], kind: "b" } }), 200, "change nearest vector");
    const updated = expectJson(await http.post(vectorUrl, nearest, { token: readKey }), 200, "vector search after write");
    equal(ranked(updated, "updated"), [["v1", 1]], "a cached result cannot survive a vector update");
    equal(await firstMatch({ kind: "a" }, [1, 0, 0]), "v2", "updated document left the matching set");
    equal(await firstMatch({ kind: "b" }, [0, 1, 0]), "v1", "updated document joined a different matching set");
  });

  await step("ACID transaction commits atomically and rolls back on FK failure", async () => {
    expectJson(
      await post("/transactions", {
        operations: [
          { op: "Create", collection: "users", id: "u_tx", data: { email: "tx@example.com", name: "Tx" } },
          { op: "Create", collection: "posts", id: "p_tx", data: { author_id: "u_tx", title: "Atomic", views: 1 } },
        ],
      }),
      200,
      "tx commit",
    );
    expectJson(await get("/collections/posts/documents/p_tx"), 200, "GET p_tx");
    const rollback = await post("/transactions", {
      operations: [
        { op: "Create", collection: "users", id: "u_rb", data: { email: "rb@example.com", name: "Rb" } },
        { op: "Create", collection: "posts", id: "p_rb", data: { author_id: "missing", title: "Bad", views: 1 } },
      ],
    });
    equal(expectJson(rollback, 409, "tx rollback")["code"], "foreign_key_violation", "tx rollback code");
    equal(expectJson(await get("/collections/users/documents/u_rb"), 404, "u_rb rolled back")["code"], "document_not_found", "u_rb absent");
  });

  await step("cursor pagination under concurrent inserts has no duplicate and no gap", async () => {
    const id = (n: number): string => `c${String(n).padStart(4, "0")}`;
    expectJson(await post("/collections", { name: "pages", mode: "Schemaless" }), 201, "POST pages");
    const original = Array.from({ length: 250 }, (_, i) => id(i * 2));
    expectJson(await post("/collections/pages/bulk/insert", { documents: original.map((doc, n) => ({ id: doc, n })) }), 201, "bulk insert 250 pages");
    const seen: string[] = [];
    let cursor: string | undefined;
    for (let page = 0; page < 20; page++) {
      const inserts = Array.from({ length: 10 }, (_, j) => ({ id: id((((page * 10 + j) * 7919) % 250) * 2 + 1), late: page }));
      const [res, inserted] = await Promise.all([
        post("/collections/pages/query", { limit: 50, includeTotal: false, ...(cursor === undefined ? {} : { cursor }) }),
        post("/collections/pages/bulk/insert", { documents: inserts }),
      ]);
      expectJson(inserted, 201, `concurrent insert on page ${page}`);
      const body = expectJson(res, 200, `page ${page}`);
      seen.push(...toItems(body, `page ${page}`).map((d) => d.id));
      const next = body["nextCursor"];
      if (typeof next !== "string" || next.length === 0) {
        break;
      }
      cursor = next;
    }
    equal(seen.filter((doc, i) => seen.indexOf(doc) !== i), [], "no document is returned twice");
    equal(original.filter((doc) => !seen.includes(doc)), [], "every document present when paging began is returned");
    equal(seen, [...seen].sort(), "pages follow the id order");

    const exact = (path: string, body: string) =>
      http.send("POST", `${base}/collections/posts/${path}`, { token, body, contentType: "application/json" });
    expectJson(await exact("bulk/insert", '{"documents":[{"id":"near","author_id":"u1","title":"Near","views":9007199254740992},{"id":"exact","author_id":"u1","title":"Exact","views":9007199254740993}]}'), 201, "adjacent Whole values");
    const sorted = { sort: [{ field: "views", direction: "Desc" }], limit: 1 };
    const first = expectJson(await post("/collections/posts/query", sorted), 200, "first Whole page");
    equal(toItems(first, "first Whole page")[0]?.id, "exact", "larger integer sorts first");
    const second = expectJson(await post("/collections/posts/query", { ...sorted, cursor: str(first["nextCursor"], "Whole cursor") }), 200, "second Whole page");
    equal(toItems(second, "second Whole page")[0]?.id, "near", "cursor preserves the adjacent integer");
    const deleted = expectJson(await exact("bulk/delete", '{"where":{"op":"Eq","field":"views","value":9007199254740993}}'), 200, "exact Whole delete");
    equal(deleted["ids"], ["exact"], "bulk delete never rounds the predicate to the adjacent document");
  });

  await step("index and UNIQUE field added to a populated collection serve queries and refuse duplicates", async () => {
    expectJson(await post("/collections", { name: "staff", mode: "Schema", fields: [textField("name"), textField("team")] }), 201, "POST staff");
    const teams = ["red", "green", "blue"];
    const rows = Array.from({ length: 30 }, (_, i) => ({ id: `s${String(i).padStart(2, "0")}`, name: `Staff ${i}`, team: teams[i % 3] ?? "red" }));
    expectJson(await post("/collections/staff/bulk/insert", { documents: rows }), 201, "bulk insert staff");
    const team = async (name: string): Promise<string[]> => {
      const where = { team: name };
      const first = expectJson(await post("/collections/staff/query", { where, limit: 5 }), 200, "first staff page");
      const cursor = str(first["nextCursor"], "staff cursor");
      const next = expectJson(await post("/collections/staff/query", { where, cursor, limit: 100 }), 200, "remaining staff");
      const items = [...toItems(first, "first page"), ...toItems(next, "remaining staff")];
      equal([first["total"], next["total"]], [items.length, items.length], "both pages report the full team size");
      return items.map((d) => d.id);
    };
    equal(expectJson(await post("/collections/staff/indexes", { name: "team_unique", fields: ["team"], unique: true }), 409, "unique index over duplicate teams")["code"], "unique_violation", "unique index over duplicates code");
    const indexed = expectJson(await post("/collections/staff/indexes", { name: "team_idx", fields: ["team"] }), 201, "POST team index");
    equal(arr(indexed["indexes"], "staff.indexes").map((index) => obj(index, "staff.index")["name"]), ["team_idx"], "only the non-unique team index exists");
    equal(await team("green"), rows.filter((row) => row.team === "green").map((row) => row.id), "indexed query returns every green row");
    expectJson(await post("/collections/staff/fields", { field: { name: "badge", type: "Text", unique: true } }), 200, "POST unique badge field");
    expectJson(await http.send("PATCH", `${base}/collections/staff/documents/s01`, { token, json: { badge: "B-1" } }), 200, "PATCH s01 badge");
    equal(expectJson(await http.send("PATCH", `${base}/collections/staff/documents/s04`, { token, json: { badge: "B-1" } }), 409, "PATCH s04 duplicate badge")["code"], "unique_violation", "duplicate badge code");
    equal(
      expectJson(await post("/collections/staff/documents", { id: "s99", name: "Late", team: "green", badge: "B-1" }), 409, "insert duplicate badge")["code"],
      "unique_violation",
      "insert duplicate badge code",
    );
    expectJson(await post("/collections/staff/documents", { id: "s30", name: "New", team: "green", badge: "B-2" }), 201, "insert s30");
    equal(await team("green"), [...rows.filter((row) => row.team === "green").map((row) => row.id), "s30"], "index covers rows written after it was added");
    const badge = toItems(expectJson(await post("/collections/staff/query", { where: { op: "Eq", field: "badge", value: "B-1" } }), 200, "query badge"), "badge");
    equal(badge.map((d) => [d.id, d.data["badge"]]), [["s01", "B-1"]], "badge query returns the one holder");
    equal(expectJson(await get("/collections/staff/documents/s04"), 200, "GET s04")["data"], { name: "Staff 4", team: "green", badge: null }, "refused PATCH left s04 unchanged");
  });

  await step("aggregate sums a list of composite groups, explains its index use and returns exact whole numbers as text on request", async () => {
    expectJson(await post("/collections", { name: "movements", mode: "Schema", fields: [textField("location"), textField("variant"), textField("period"), { name: "quantity", type: "Whole", required: true }] }), 201, "POST movements");
    const rows = Array.from({ length: 36 }, (_, i) => ({ id: `m${String(i).padStart(2, "0")}`, location: `L${i % 3}`, variant: `V${i % 4}`, period: i < 18 ? "2026-11" : "2026-12", quantity: (i % 5) - 1 }));
    expectJson(await post("/collections/movements/bulk/insert", { documents: rows }), 201, "bulk insert movements");
    const expected = (location: string, variant: string, from = ""): number =>
      rows.filter((r) => r.location === location && r.variant === variant && r.period >= from).reduce((sum, r) => sum + r.quantity, 0);
    const groups = [["L0", "V0"], ["L1", "V1"], ["L2", "V3"], ["L0", "V9"]];
    const listed = { op: "In", fields: ["location", "variant"], value: groups };
    const request = { where: listed, groupBy: ["location", "variant"], metrics: [{ as: "quantity", function: "Sum", field: "quantity" }, { as: "movements", function: "Count" }] };
    const sums = (body: JsonObject, label: string) =>
      arr(body["rows"], `${label}.rows`).map((row, i) => { const r = obj(row, `${label}.rows[${i}]`); return [r["location"], r["variant"], r["quantity"]]; });
    const plain = expectJson(await post("/collections/movements/aggregate", request), 200, "aggregate listed groups");
    equal(sums(plain, "listed"), [["L0", "V0", expected("L0", "V0")], ["L1", "V1", expected("L1", "V1")], ["L2", "V3", expected("L2", "V3")]], "only the listed groups, a group without movements absent");
    equal(Object.keys(plain), ["rows"], "the answer without explain is unchanged");
    const recent = expectJson(await post("/collections/movements/aggregate", { ...request, where: { op: "And", children: [listed, { op: "Gte", field: "period", value: "2026-12" }] } }), 200, "listed groups, last period");
    equal(sums(recent, "recent"), [["L0", "V0", expected("L0", "V0", "2026-12")], ["L1", "V1", expected("L1", "V1", "2026-12")], ["L2", "V3", expected("L2", "V3", "2026-12")]], "listed groups with a time range");
    const others = expectJson(await post("/collections/movements/aggregate", { where: { op: "NotIn", fields: ["location", "variant"], value: groups }, metrics: [{ as: "movements", function: "Count" }] }), 200, "NotIn listed groups");
    equal(field(arr(field(others, "rows", "NotIn"), "NotIn rows")[0], "movements", "NotIn"), rows.filter((r) => !groups.some(([l, v]) => l === r.location && v === r.variant)).length, "NotIn counts every other movement");
    const invalid: [JsonObject, string][] = [
      [{ op: "In", fields: ["location", "variant"], value: [["L0", null]] }, "null in a value array"],
      [{ op: "In", fields: ["location", "variant"], value: [["L0"]] }, "value array of the wrong length"],
      [{ op: "In", field: "location", fields: ["location"], value: [["L0"]] }, "field and fields together"],
      [{ op: "Eq", fields: ["location", "variant"], value: [["L0", "V0"]] }, "fields with Eq"],
      [{ op: "In", fields: ["location", "missing"], value: [["L0", "V0"]] }, "unknown field"],
    ];
    for (const [where, label] of invalid) {
      equal(expectJson(await post("/collections/movements/aggregate", { where, metrics: [{ as: "n", function: "Count" }] }), 400, label)["code"], "validation_error", `${label} code`);
    }
    const listedDocs = toItems(expectJson(await post("/collections/movements/query", { where: { op: "In", fields: ["location", "variant"], value: [["L1", "V1"]] }, limit: 100 }), 200, "query listed group"), "listed query");
    equal(listedDocs.map((d) => d.id), rows.filter((r) => r.location === "L1" && r.variant === "V1").map((r) => r.id), "query takes the same filter");

    const explained = async (label: string): Promise<JsonObject> => obj(expectJson(await post("/collections/movements/aggregate", { ...request, explain: true }), 200, label)["plan"], `${label}.plan`);
    expectJson(await post("/collections/movements/indexes", { name: "by_group_period", fields: ["location", "variant", "period"] }), 201, "index without the summed field");
    const reading = await explained("explain without a covering index");
    equal([reading["access"], reading["index"], reading["covering"], reading["warning"]], ["indexSearch", "by_group_period", false, "aggregate_reads_documents"], "explain names the index and warns that it reads documents");
    expectJson(await post("/collections/movements/indexes", { name: "by_group_period_quantity", fields: ["location", "variant", "period", "quantity"] }), 201, "covering index");
    const covering = await explained("explain with a covering index");
    equal([covering["access"], covering["index"], covering["covering"], covering["warning"]], ["indexSearch", "by_group_period_quantity", true, null], "explain shows the covering index and no warning");
    ok(typeof covering["sorted"] === "boolean" && typeof covering["summary"] === "string" && String(covering["summary"]).length > 0, "the plan says whether groups are sorted and sums it up in a sentence");
    equal(sums(expectJson(await post("/collections/movements/aggregate", request), 200, "aggregate through the covering index"), "covering"), sums(plain, "listed"), "the covering index gives the same sums");

    const exact = await http.send("POST", `${base}/collections/movements/bulk/insert`, { token, contentType: "application/json", body: '{"documents":[{"id":"big1","location":"LX","variant":"VX","period":"2026-12","quantity":9007199254740993},{"id":"big2","location":"LX","variant":"VX","period":"2026-12","quantity":2}]}' });
    expectJson(exact, 201, "insert values above 2^53");
    const text = expectJson(await post("/collections/movements/aggregate", { where: { op: "In", fields: ["location", "variant"], value: [["LX", "VX"]] }, groupBy: ["variant"], metrics: [{ as: "quantity", function: "Sum", field: "quantity" }, { as: "movements", function: "Count" }], numbers: "Text" }), 200, "numbers as text");
    equal(arr(text["rows"], "text.rows"), [{ variant: "VX", quantity: "9007199254740995", movements: "2" }], "whole numbers arrive as exact text");
    equal(text["numbers"], "Text", "the answer says that whole numbers are text");
    const sdkMovements = createClient({ url: http.baseUrl, apiKey: token }).db(base.split("/").at(-1) ?? "").collection("movements");
    const sdkText = await sdkMovements.aggregate({ where: (f) => f.inGroups(["location", "variant"], [["LX", "VX"]]), metrics: [{ as: "quantity", function: "sum", field: "quantity" }], numbers: "text", explain: true });
    ok(sdkText.ok && sdkText.data.rows[0]?.["quantity"] === "9007199254740995" && sdkText.data.plan?.access !== undefined, "the TypeScript SDK returns exact text and the plan");
    const keyed = expectJson(await post("/collections/movements/aggregate", { where: { op: "In", fields: ["location", "variant"], value: [["LX", "VX"]] }, groupBy: ["quantity"], metrics: [{ as: "n", function: "Count" }], numbers: "Text" }), 200, "whole group key with numbers as text");
    ok(arr(keyed["rows"], "keyed.rows").every((row) => typeof obj(row, "keyed row")["quantity"] === "number" && obj(row, "keyed row")["n"] === "1"), "group keys stay numbers, only metrics become text");
    equal(expectJson(await post("/collections/movements/aggregate", { metrics: [{ as: "n", function: "Count" }], numbers: "Decimal" }), 400, "unknown numbers value")["code"], "validation_error", "unknown numbers value code");
    const removed = expectJson(await post("/collections/movements/bulk/delete", { where: { op: "In", fields: ["location", "variant"], value: [["LX", "VX"]] } }), 200, "bulk delete listed group");
    equal([...arr(removed["ids"], "removed.ids")].sort(), ["big1", "big2"], "bulk delete with the same filter removes only that group");
    expectJson(await post("/collections", { name: "flags", mode: "Schemaless" }), 201, "POST flags");
    expectJson(await post("/collections/flags/bulk/insert", { documents: [{ id: "t", v: true }, { id: "one", v: 1 }, { id: "onef", v: 1.0 }, { id: "f", v: false }, { id: "zero", v: 0 }, { id: "s1", v: "1" }] }), 201, "insert flags");
    const flagIds = async (where: JsonObject): Promise<string[]> => arr(expectJson(await post("/collections/flags/query", { where, limit: 50 }), 200, "query flags")["items"], "flags.items").map((item) => str(obj(item, "flag")["id"], "flag.id")).sort();
    equal(await flagIds({ op: "In", fields: ["v"], value: [[true]] }), ["t"], "true over groups matches only true on an untyped field");
    equal(await flagIds({ op: "In", fields: ["v"], value: [[1]] }), ["one", "onef"], "1 over groups matches numbers, not true or text");
    equal(await flagIds({ op: "NotIn", fields: ["v"], value: [[false]] }), ["one", "onef", "s1", "t", "zero"], "NotIn false over groups keeps 0");
    equal(await flagIds({ op: "In", fields: ["v"], value: [["1"]] }), ["s1"], "text over groups matches only text");
    expectJson(await post("/collections", { name: "sx", mode: "Schemaless" }), 201, "POST sx");
    expectJson(await post("/collections/sx/bulk/insert", { documents: Array.from({ length: 60 }, (_, n) => ({ l: `L${n % 6}`, v: `V${n % 5}`, q: n })) }), 201, "insert sx");
    expectJson(await post("/collections/sx/indexes", { name: "by_lv", fields: ["l", "v"] }), 201, "index sx on l and v");
    const sxGroups = [["L1", "V1"], ["L2", "V2"]];
    const sxPlan = obj(expectJson(await post("/collections/sx/aggregate", { where: { op: "In", fields: ["l", "v"], value: sxGroups }, metrics: [{ as: "q", function: "Sum", field: "q" }], explain: true }), 200, "sx plan")["plan"], "sx.plan");
    equal([sxPlan["access"], sxPlan["index"]], ["indexSearch", "by_lv"], "a filter over groups on untyped fields uses their index");
    const sxSum = expectJson(await post("/collections/sx/aggregate", { where: { op: "In", fields: ["l", "v"], value: sxGroups }, metrics: [{ as: "q", function: "Sum", field: "q" }] }), 200, "sx sum");
    const sxExpected = Array.from({ length: 60 }, (_, n) => n).filter((n) => sxGroups.some(([l, v]) => l === `L${n % 6}` && v === `V${n % 5}`)).reduce((a, n) => a + n, 0);
    equal(field(arr(sxSum["rows"], "sx.rows")[0], "q", "sx sum"), sxExpected, "the indexed filter over groups sums the same documents");
  });

  await step("expressions compare fields, compute select and sort values, fail on whole overflow and group by month in a time zone", async () => {
    expectJson(await post("/collections", { name: "lines", mode: "Schema", fields: [textField("sku"), { name: "qty", type: "Whole", required: true }, { name: "cap", type: "Whole", required: true }, { name: "price", type: "Real", required: true }, { name: "sold_at", type: "DateTime", required: true }] }), 201, "POST lines");
    const lines = Array.from({ length: 12 }, (_, i) => ({ id: `l${String(i).padStart(2, "0")}`, sku: `S${i % 3}`, qty: i, cap: 6, price: 1.5 + (i % 4), sold_at: i < 6 ? "2026-01-01T02:00:00Z" : "2026-02-10T12:00:00Z" }));
    expectJson(await post("/collections/lines/bulk/insert", { documents: lines }), 201, "bulk insert lines");
    const ids = (body: JsonObject, label: string): string[] => toItems(body, label).map((d) => d.id);
    const over = { op: "Gt", args: [{ field: "qty" }, { field: "cap" }] };
    equal(ids(expectJson(await post("/collections/lines/query", { where: over, sort: ["id"], limit: 50 }), 200, "field against field"), "over").sort(), lines.filter((l) => l.qty > l.cap).map((l) => l.id), "qty above cap");
    const revenue = { op: "Mul", args: [{ field: "qty" }, { field: "price" }] };
    const page = { select: ["sku", { as: "revenue", expr: revenue }], sort: [{ expr: revenue, direction: "Desc" }], limit: 5 };
    const first = expectJson(await post("/collections/lines/query", page), 200, "computed select, sorted by expression");
    const second = expectJson(await post("/collections/lines/query", { ...page, cursor: str(first["nextCursor"], "expression cursor") }), 200, "second expression page");
    const byRevenue = [...lines].sort((a, b) => b.qty * b.price - a.qty * a.price || (a.id < b.id ? 1 : -1));
    const firstDocs = toItems(first, "first");
    equal([...firstDocs, ...toItems(second, "second")].map((d) => d.id), byRevenue.slice(0, 10).map((l) => l.id), "keyset pages follow the computed order");
    equal(firstDocs.map((d) => [d.data["sku"], d.data["revenue"], d.data["qty"]]), byRevenue.slice(0, 5).map((l) => [l.sku, l.qty * l.price, undefined]), "select keeps the named field and adds the computed one");
    const overflow = expectJson(await post("/collections/lines/query", { where: { op: "Gt", args: [{ op: "Mul", args: [{ field: "qty" }, { value: 4611686018427387904 }] }, { value: 0 }] } }), 422, "whole overflow");
    equal(overflow["code"], "expression_overflow", "overflow code");
    const half = 4611686018427387904;
    const untyped = { op: "Add", args: [{ op: "Mul", args: [{ field: "v" }, { value: half }] }, { value: half }] };
    equal(expectJson(await post("/collections/flags/query", { where: { op: "Eq", field: "id", value: "one" }, select: [{ as: "big", expr: untyped }] }), 422, "untyped overflow")["code"], "expression_overflow", "untyped whole overflow is not rounded");
    equal(expectJson(await post("/collections/lines/aggregate", { metrics: [{ as: "big", function: "Sum", expr: { op: "Mul", args: [{ field: "qty" }, { value: half }] } }] }), 422, "aggregate overflow")["code"], "expression_overflow", "aggregate expression overflow");
    equal(expectJson(await post("/collections/lines/query", { where: { op: "Eq", field: "qty", args: [{ field: "cap" }] } }), 400, "mixed forms")["code"], "validation_error", "mixed short form and args");
    equal(expectJson(await post("/collections/lines/query", { where: { op: "Eq", args: [{ field: "sku" }, { field: "qty" }] } }), 400, "text against whole")["code"], "validation_error", "type check names the mismatch");
    const month = { op: "Month", args: [{ field: "sold_at" }, { value: "America/Sao_Paulo" }] };
    const monthly = { groupBy: [{ as: "month", expr: month }, "sku"], metrics: [{ as: "revenue", function: "Sum", expr: revenue }, { as: "n", function: "Count" }], having: { op: "Gt", field: "n", value: 1 }, sort: [{ field: "revenue", direction: "Desc" }], limit: 2 };
    const months = expectJson(await post("/collections/lines/aggregate", monthly), 200, "group by month in a zone");
    const local = (l: (typeof lines)[number]): number => (l.sold_at.startsWith("2026-01-01T02") ? 12 : 2);
    const expectedGroups = new Map<string, { month: number; sku: string; revenue: number; n: number }>();
    for (const l of lines) {
      const key = `${local(l)}|${l.sku}`;
      const g = expectedGroups.get(key) ?? { month: local(l), sku: l.sku, revenue: 0, n: 0 };
      expectedGroups.set(key, { ...g, revenue: g.revenue + l.qty * l.price, n: g.n + 1 });
    }
    const ranked = [...expectedGroups.values()].filter((g) => g.n > 1).sort((a, b) => b.revenue - a.revenue || a.month - b.month || (a.sku < b.sku ? -1 : 1));
    const rest = expectJson(await post("/collections/lines/aggregate", { ...monthly, cursor: str(months["nextCursor"], "aggregate cursor"), limit: 100 }), 200, "aggregate next page");
    equal([...arr(months["rows"], "months.rows"), ...arr(rest["rows"], "rest.rows")], ranked, "having, sort, limit and cursor over output names");
    equal(rest["nextCursor"], undefined, "the last aggregate page has no cursor");
    const perId = { groupBy: ["id", "createdAt"], metrics: [{ as: "total", function: "Sum", field: "qty" }] };
    const oneId = expectJson(await post("/collections/lines/aggregate", { ...perId, having: { op: "And", children: [{ op: "Eq", field: "id", value: "l07" }, { op: "Exists", field: "createdAt" }] } }), 200, "having on system fields");
    equal(arr(oneId["rows"], "oneId.rows").map((row) => [field(row, "id", "one id"), field(row, "total", "one id")]), [["l07", 7]], "having filters groups by id");
    equal(expectJson(await post("/collections/lines/aggregate", { groupBy: ["sku"], having: { op: "Eq", field: "id", value: "l07" } }), 400, "having on a missing output")["code"], "validation_error", "having names only outputs");
    expectJson(await post("/collections/flags/bulk/insert", { documents: [{ id: "jn", v: null }, { id: "e1", v: [] }, { id: "e2", v: "" }, { id: "e3", v: {} }] }), 201, "insert empty flags");
    const flagIds = async (where: JsonObject): Promise<string[]> => arr(expectJson(await post("/collections/flags/query", { where, limit: 50 }), 200, "query flags")["items"], "flags.items").map((item) => str(obj(item, "flag")["id"], "flag.id")).sort();
    equal(await flagIds({ op: "IsEmpty", field: "v" }), ["e1", "e2", "e3"], "IsEmpty matches empty list, text and object only");
    equal(await flagIds({ op: "Eq", args: [{ op: "TypeOf", args: [{ field: "v" }] }, { value: "null" }] }), ["jn"], "TypeOf tells JSON null apart from missing");
    equal(await flagIds({ op: "Eq", args: [{ op: "TypeOf", args: [{ field: "w" }] }, { value: "missing" }] }).then((found) => found.length), 10, "TypeOf answers missing for an absent field");
  });

  await step("racing job workers on two clients claim and run a due job exactly once", async () => {
    const dbName = base.split("/").at(-1) ?? "";
    const queueFor = () => createJobQueue<{ race: { n: number } }>(createClient({ url: http.baseUrl, apiKey: token }).db(dbName), { collection: "race_jobs" });
    const [first, second] = [queueFor(), queueFor()];
    const setup = await first.setup();
    ok(setup.ok && setup.data.created, `jobs setup ${JSON.stringify(setup)}`);
    const scheduled = await first.schedule("race", { n: 7 }, { id: "race-1" });
    ok(scheduled.ok, `schedule ${JSON.stringify(scheduled)}`);
    const runs: string[] = [];
    const worker = (queue: typeof first, id: string) => queue.worker({ race: (payload) => void runs.push(`${id}:${payload.n}`) }, { workerId: id, concurrency: 1 });
    const reports = await Promise.all([worker(first, "w1").runOnce(), worker(second, "w2").runOnce()]);
    const claimed = reports.map((report) => (report.ok ? report.data.claimed : -1));
    equal(claimed.reduce((a, b) => a + b, 0), 1, `exactly one claim across workers ${JSON.stringify(reports)}`);
    equal(runs.length, 1, `handler ran once ${JSON.stringify(runs)}`);
    equal(reports.flatMap((report) => (report.ok ? report.data.results.map((r) => r.outcome) : [])), ["succeeded"], "single succeeded outcome");
    const stored = await second.get("race-1");
    ok(stored.ok && stored.data !== null, `reload job ${JSON.stringify(stored)}`);
    equal([stored.data?.status, stored.data?.runs, stored.data?.leaseUntil, stored.data?.workerId], ["succeeded", 1, null, runs[0]?.split(":")[0] ?? ""], "durable success seen by the second client");
  });

  await step("console schema editor reviews real data impact, needs typed confirmation for deletions and applies in order", async () => {
    await schemaEditorJourney(ctx);
  });
}
