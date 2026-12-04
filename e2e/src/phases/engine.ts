import { arr, close, equal, field, isObject, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, type HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";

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

class Db {
  readonly #http: HttpClient;
  readonly #token: string;
  readonly #base: string;

  constructor(http: HttpClient, token: string, base: string) {
    this.#http = http;
    this.#token = token;
    this.#base = base;
  }

  async createCollection(definition: JsonObject, expectedMode: string): Promise<JsonObject> {
    const name = str(definition["name"], "collection name");
    const body = expectJson(
      await this.#http.post(`${this.#base}/collections`, definition, { token: this.#token }),
      201,
      `POST collections ${name}`,
    );
    equal(body["name"], name, `${name}.name`);
    equal(body["mode"], expectedMode, `${name}.mode`);
    return body;
  }

  insertRaw(collection: string, data: JsonObject): ReturnType<HttpClient["post"]> {
    return this.#http.post(`${this.#base}/collections/${collection}/documents`, data, { token: this.#token });
  }

  async insert(collection: string, data: JsonObject): Promise<Doc> {
    const res = await this.insertRaw(collection, data);
    const doc = toDoc(expectJson(res, 201, `POST ${collection}/documents ${String(data["id"] ?? "")}`), `${collection} insert`);
    if (typeof data["id"] === "string") {
      equal(doc.id, data["id"], `${collection} insert id`);
    }
    return doc;
  }

  get(collection: string, id: string): ReturnType<HttpClient["get"]> {
    return this.#http.get(`${this.#base}/collections/${collection}/documents/${id}`, { token: this.#token });
  }

  delete(collection: string, id: string): ReturnType<HttpClient["delete"]> {
    return this.#http.delete(`${this.#base}/collections/${collection}/documents/${id}`, { token: this.#token });
  }

  async query(collection: string, request: JsonObject): Promise<{ items: Doc[]; total: number }> {
    const body = expectJson(
      await this.#http.post(`${this.#base}/collections/${collection}/query`, request, { token: this.#token }),
      200,
      `POST ${collection}/query`,
    );
    return { items: toItems(body, `${collection} query`), total: Number(body["total"]) };
  }

  post(path: string, json: unknown): ReturnType<HttpClient["post"]> {
    return this.#http.post(`${this.#base}${path}`, json, { token: this.#token });
  }
}

const eq = (fieldName: string, value: unknown): JsonObject => ({ op: "Eq", field: fieldName, value });

const sortedIds = (docs: readonly Doc[]): string[] => docs.map((d) => d.id).sort();

const textField = (name: string, extra: JsonObject = {}): JsonObject => ({ name, type: "Text", required: true, ...extra });

export async function enginePhase(ctx: Context, step: Step): Promise<void> {
  let db: Db | undefined;
  const use = (): Db => {
    ok(db !== undefined, "database bootstrap did not complete");
    return db;
  };

  await step("bootstrap project A, API key and database appdb", async () => {
    const setup = await ctx.ensureDatabase();
    db = new Db(ctx.http, setup.key.secret, setup.base);
  });

  await step("schemaless: create notes collection", async () => {
    await use().createCollection({ name: "notes", mode: "Schemaless" }, "Schemaless");
  });

  await step("schemaless: insert nested JSON notes", async () => {
    const d = use();
    const n1 = await d.insert("notes", {
      id: "note_arch",
      title: "Architecture overview",
      body: "Architecture of the hybrid engine: architecture decisions for document relational storage",
      meta: { tag: "architecture", priority: 1 },
    });
    equal(field(n1.data, "meta.tag", "note_arch"), "architecture", "note_arch meta.tag");
    equal(field(n1.data, "meta.priority", "note_arch"), 1, "note_arch meta.priority");
    await d.insert("notes", {
      id: "note_ops",
      title: "Release checklist",
      body: "Ship the server binary and run the journey suite",
      meta: { tag: "ops", priority: 2 },
    });
    await d.insert("notes", {
      id: "note_storage",
      title: "Storage layout",
      body: "Notes about architecture of buckets and object keys",
      meta: { tag: "architecture", priority: 3 },
    });
  });

  const architectureQuery = {
    where: eq("meta.tag", "architecture"),
    sort: [{ field: "meta.priority", direction: "Asc" }],
  };

  await step("schemaless: JSON-path filter meta.tag == architecture", async () => {
    const result = await use().query("notes", architectureQuery);
    equal(result.total, 2, "notes total");
    equal(result.items.map((d) => d.id), ["note_arch", "note_storage"], "notes ids by priority");
  });

  await step("schemaless: create JSON index idx_meta_tag on meta.tag", async () => {
    const body = expectJson(
      await use().post("/collections/notes/indexes", { name: "idx_meta_tag", fields: ["meta.tag"] }),
      201,
      "POST notes/indexes",
    );
    const indexes = arr(body["indexes"], "notes.indexes");
    const idx = indexes.find((i) => isObject(i) && i["name"] === "idx_meta_tag");
    ok(idx !== undefined, "idx_meta_tag must be listed on the collection");
    equal(obj(idx, "idx_meta_tag")["fields"], ["meta.tag"], "idx_meta_tag.fields");
  });

  await step("schemaless: indexed JSON filter returns the same rows", async () => {
    const result = await use().query("notes", architectureQuery);
    equal(result.total, 2, "indexed notes total");
    equal(result.items.map((d) => d.id), ["note_arch", "note_storage"], "indexed notes ids");
  });

  await step("schemaless: FTS5 search ranks the best match first", async () => {
    const body = expectJson(await use().post("/collections/notes/search", { query: "architecture" }), 200, "POST notes/search");
    const items = toItems(body, "notes search");
    equal(sortedIds(items), ["note_arch", "note_storage"], "search hit ids");
    equal(items[0]?.id, "note_arch", "top ranked search hit");
    const narrow = toItems(expectJson(await use().post("/collections/notes/search", { query: "hybrid relational" }), 200, "POST notes/search narrow"), "narrow search");
    equal(narrow.map((d) => d.id), ["note_arch"], "multi-term search hits");
  });

  await step("schema: create users, posts and comments collections", async () => {
    const d = use();
    await d.createCollection(
      {
        name: "users",
        mode: "Schema",
        fields: [textField("email", { unique: true }), textField("name", { searchable: true }), textField("role")],
      },
      "Schema",
    );
    await d.createCollection(
      {
        name: "posts",
        mode: "Schema",
        fields: [
          { name: "author_id", type: "Ref", refCollection: "users", required: true, onDelete: "Restrict" },
          textField("title", { searchable: true }),
          { name: "views", type: "Whole", required: true },
          textField("category"),
        ],
      },
      "Schema",
    );
    const comments = await d.createCollection(
      {
        name: "comments",
        mode: "Schema",
        fields: [{ name: "post_id", type: "Ref", refCollection: "posts", required: true, onDelete: "Cascade" }, textField("body")],
      },
      "Schema",
    );
    const postId = arr(comments["fields"], "comments.fields").find((f) => isObject(f) && f["name"] === "post_id");
    equal(obj(postId, "comments.post_id")["onDelete"], "Cascade", "comments.post_id.onDelete");
  });

  await step("schema: insert users, posts and comments", async () => {
    const d = use();
    await d.insert("users", { id: "usr_alice", email: "alice@example.com", name: "Alice", role: "admin" });
    await d.insert("users", { id: "usr_bob", email: "bob@example.com", name: "Bob", role: "member" });
    await d.insert("users", { id: "usr_carol", email: "carol@example.com", name: "Carol", role: "member" });
    const post = await d.insert("posts", { id: "pst_a1", author_id: "usr_alice", title: "Scaling SQLite", views: 150, category: "engineering" });
    equal(post.data["views"], 150, "pst_a1.views");
    await d.insert("posts", { id: "pst_a2", author_id: "usr_alice", title: "Hybrid collections", views: 50, category: "engineering" });
    await d.insert("posts", { id: "pst_b1", author_id: "usr_bob", title: "Roadmap", views: 30, category: "product" });
    await d.insert("posts", { id: "pst_b2", author_id: "usr_bob", title: "Pricing draft", views: 20, category: "product" });
    await d.insert("posts", { id: "pst_b3", author_id: "usr_bob", title: "Launch plan", views: 70, category: "product" });
    await d.insert("comments", { id: "cmt_1", post_id: "pst_a1", body: "Great write-up" });
    await d.insert("comments", { id: "cmt_2", post_id: "pst_a1", body: "Benchmarks please" });
    await d.insert("comments", { id: "cmt_3", post_id: "pst_b2", body: "Too expensive" });
    await d.insert("comments", { id: "cmt_4", post_id: "pst_b2", body: "Looks fine" });
  });

  await step("schema: UNIQUE email rejects duplicates (409)", async () => {
    const res = await use().insertRaw("users", { id: "usr_dup", email: "alice@example.com", name: "Impostor", role: "member" });
    equal(expectJson(res, 409, "duplicate email insert")["code"], "unique_violation", "duplicate email error code");
    await expectMissing(use(), "users", "usr_dup");
  });

  await step("schema: strict collection rejects unknown fields (400)", async () => {
    const res = await use().insertRaw("users", { id: "usr_extra", email: "extra@example.com", name: "Extra", role: "member", nickname: "x" });
    equal(expectJson(res, 400, "unknown field insert")["code"], "validation_error", "unknown field error code");
  });

  await step("schema: FOREIGN KEY rejects a dangling author_id (409)", async () => {
    const res = await use().insertRaw("posts", { id: "pst_orphan", author_id: "usr_missing", title: "Orphan", views: 1, category: "none" });
    equal(expectJson(res, 409, "dangling ref insert")["code"], "foreign_key_violation", "dangling ref error code");
    await expectMissing(use(), "posts", "pst_orphan");
  });

  await step("schema: FOREIGN KEY RESTRICT blocks deleting a user with posts (409)", async () => {
    equal(expectJson(await use().delete("users", "usr_bob"), 409, "DELETE usr_bob")["code"], "foreign_key_violation", "restrict error code");
    expectJson(await use().get("users", "usr_bob"), 200, "GET usr_bob after restricted delete");
  });

  await step("schema: FOREIGN KEY CASCADE deletes a post's comments", async () => {
    const d = use();
    const body = expectJson(await d.delete("posts", "pst_b2"), 200, "DELETE pst_b2");
    equal(body["id"], "pst_b2", "deleted post id");
    equal(body["deleted"], true, "deleted post flag");
    await expectMissing(d, "posts", "pst_b2");
    await expectMissing(d, "comments", "cmt_3");
    await expectMissing(d, "comments", "cmt_4");
    const remaining = await d.query("comments", { where: eq("post_id", "pst_b2") });
    equal(remaining.total, 0, "comments of deleted post");
    const survivors = await d.query("comments", { where: eq("post_id", "pst_a1") });
    equal(survivors.total, 2, "comments of untouched post");
  });

  await step("hybrid: create events with typed columns plus JSON extras", async () => {
    await use().createCollection(
      {
        name: "events",
        mode: "Hybrid",
        fields: [textField("kind"), { name: "amount", type: "Real", required: true }],
      },
      "Hybrid",
    );
    const d = use();
    const first = await d.insert("events", { id: "evt_1", kind: "purchase", amount: 19.99, region: "eu", metadata: { source: "web" } });
    equal(first.data["region"], "eu", "evt_1 extra region");
    equal(field(first.data, "metadata.source", "evt_1"), "web", "evt_1 extra metadata.source");
    await d.insert("events", { id: "evt_2", kind: "purchase", amount: 5.5, region: "us", metadata: { source: "mobile" } });
    await d.insert("events", { id: "evt_3", kind: "refund", amount: 19.99, region: "eu", metadata: { source: "web" } });
  });

  await step("hybrid: And(typed kind, JSON metadata.source) filter", async () => {
    const result = await use().query("events", {
      where: { op: "And", children: [eq("kind", "purchase"), eq("metadata.source", "web")] },
    });
    equal(result.total, 1, "hybrid match total");
    const hit = result.items[0];
    ok(hit !== undefined, "hybrid query must return evt_1");
    equal(hit.id, "evt_1", "hybrid match id");
    close(hit.data["amount"], 19.99, "evt_1.amount");
    equal(hit.data["kind"], "purchase", "evt_1.kind");
    equal(hit.data["region"], "eu", "evt_1.region");
    equal(field(hit.data, "metadata.source", "evt_1"), "web", "evt_1.metadata.source");
  });

  await step("relations: belongsTo include author on posts", async () => {
    const result = await use().query("posts", { where: eq("id", "pst_a1"), include: [{ relation: "author" }] });
    equal(result.items.length, 1, "posts with author");
    const author = obj(result.items[0]?.data["author"], "pst_a1.author");
    equal(author["id"], "usr_alice", "author.id");
    equal(author["email"], "alice@example.com", "author.email");
  });

  await step("relations: hasMany include posts on users", async () => {
    const result = await use().query("users", {
      where: { op: "In", field: "id", value: ["usr_alice", "usr_bob", "usr_carol"] },
      sort: [{ field: "email", direction: "Asc" }],
      include: [{ relation: "posts" }],
    });
    equal(result.items.map((d) => d.id), ["usr_alice", "usr_bob", "usr_carol"], "users order");
    const postsOf = (i: number): string[] =>
      arr(result.items[i]?.data["posts"], `users[${i}].posts`).map((p, j) => str(obj(p, `post ${j}`)["id"], `post ${j}.id`)).sort();
    equal(postsOf(0), ["pst_a1", "pst_a2"], "alice posts");
    equal(postsOf(1), ["pst_b1", "pst_b3"], "bob posts");
    equal(postsOf(2), [], "carol posts");
  });

  await step("relations: nested include users -> posts -> comments", async () => {
    const result = await use().query("users", {
      where: eq("id", "usr_alice"),
      include: [{ relation: "posts", include: [{ relation: "comments" }] }],
    });
    const posts = arr(result.items[0]?.data["posts"], "alice.posts");
    const scaling = posts.find((p) => isObject(p) && p["id"] === "pst_a1");
    const hybrid = posts.find((p) => isObject(p) && p["id"] === "pst_a2");
    const commentIds = arr(obj(scaling, "pst_a1")["comments"], "pst_a1.comments")
      .map((c, i) => str(obj(c, `comment ${i}`)["id"], `comment ${i}.id`))
      .sort();
    equal(commentIds, ["cmt_1", "cmt_2"], "pst_a1 nested comments");
    equal(arr(obj(hybrid, "pst_a2")["comments"], "pst_a2.comments").length, 0, "pst_a2 nested comments");
  });

  await step("relations: EXISTS filter users with posts.views >= 100", async () => {
    const result = await use().query("users", {
      where: { op: "Relation", relationName: "posts", relationFilter: { op: "Gte", field: "views", value: 100 } },
    });
    equal(result.total, 1, "EXISTS match total");
    equal(result.items.map((d) => d.id), ["usr_alice"], "EXISTS match ids");
  });

  await step("aggregate: group posts by category with Count/Sum/Avg/Min/Max", async () => {
    const body = expectJson(
      await use().post("/collections/posts/aggregate", {
        groupBy: ["category"],
        metrics: [
          { as: "posts", function: "Count" },
          { as: "total_views", function: "Sum", field: "views" },
          { as: "avg_views", function: "Avg", field: "views" },
          { as: "min_views", function: "Min", field: "views" },
          { as: "max_views", function: "Max", field: "views" },
        ],
      }),
      200,
      "POST posts/aggregate",
    );
    const rows = arr(body["rows"], "aggregate.rows").map((r, i) => obj(r, `aggregate.rows[${i}]`));
    equal(rows.length, 2, "aggregate group count");
    const expected: Record<string, readonly [number, number, number, number, number]> = {
      engineering: [2, 200, 100, 50, 150],
      product: [2, 100, 50, 30, 70],
    };
    for (const [category, [count, sum, avg, min, max]] of Object.entries(expected)) {
      const row = rows.find((r) => r["category"] === category);
      ok(row !== undefined, `aggregate row for ${category}`);
      equal(row["posts"], count, `${category}.posts`);
      equal(row["total_views"], sum, `${category}.total_views`);
      close(row["avg_views"], avg, `${category}.avg_views`);
      equal(row["min_views"], min, `${category}.min_views`);
      equal(row["max_views"], max, `${category}.max_views`);
    }
  });

  await step("transaction: atomic multi-collection commit", async () => {
    const d = use();
    const body = expectJson(
      await d.post("/transactions", {
        operations: [
          { op: "Create", collection: "users", id: "usr_tx_commit", data: { email: "tx-commit@example.com", name: "Tx Commit", role: "member" } },
          { op: "Create", collection: "posts", id: "pst_tx_commit", data: { author_id: "usr_tx_commit", title: "Committed together", views: 1, category: "tx" } },
        ],
      }),
      200,
      "POST transactions commit",
    );
    const results = arr(body["results"], "transaction.results").map((r, i) => obj(r, `results[${i}]`));
    equal(results.map((r) => [r["op"], r["collection"], r["id"]]), [
      ["Create", "users", "usr_tx_commit"],
      ["Create", "posts", "pst_tx_commit"],
    ], "transaction results");
    expectJson(await d.get("users", "usr_tx_commit"), 200, "GET usr_tx_commit");
    const post = toDoc(expectJson(await d.get("posts", "pst_tx_commit"), 200, "GET pst_tx_commit"), "pst_tx_commit");
    equal(post.data["author_id"], "usr_tx_commit", "pst_tx_commit.author_id");
  });

  await step("transaction: FK violation rolls back every operation (409)", async () => {
    const d = use();
    const res = await d.post("/transactions", {
      operations: [
        { op: "Create", collection: "users", id: "usr_tx_fk_rollback", data: { email: "tx-fk@example.com", name: "Tx Fk", role: "member" } },
        { op: "Create", collection: "posts", id: "pst_tx_fk_rollback", data: { author_id: "usr_does_not_exist", title: "Dangling", views: 1, category: "tx" } },
      ],
    });
    equal(expectJson(res, 409, "POST transactions fk rollback")["code"], "foreign_key_violation", "fk rollback error code");
    await expectMissing(d, "users", "usr_tx_fk_rollback");
    await expectMissing(d, "posts", "pst_tx_fk_rollback");
  });

  await step("transaction: UNIQUE violation rolls back every operation (409)", async () => {
    const d = use();
    const res = await d.post("/transactions", {
      operations: [
        { op: "Create", collection: "users", id: "usr_tx_uniq_rollback", data: { email: "tx-uniq@example.com", name: "Tx Uniq", role: "member" } },
        { op: "Create", collection: "users", id: "usr_tx_uniq_dup", data: { email: "alice@example.com", name: "Tx Dup", role: "member" } },
      ],
    });
    equal(expectJson(res, 409, "POST transactions unique rollback")["code"], "unique_violation", "unique rollback error code");
    await expectMissing(d, "users", "usr_tx_uniq_rollback");
    await expectMissing(d, "users", "usr_tx_uniq_dup");
  });
}

async function expectMissing(d: Db, collection: string, id: string): Promise<void> {
  const res = await d.get(collection, id);
  equal(expectJson(res, 404, `GET ${collection}/${id}`)["code"], "document_not_found", `${collection}/${id} not found code`);
}
