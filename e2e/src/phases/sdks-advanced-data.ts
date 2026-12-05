import { createHash, randomBytes } from "node:crypto";
import { equal, ok } from "../assert.ts";
import type { Step } from "../runner.ts";
import { delay, EventTap, expectError, must, sortedIds, type AdvancedEnv } from "./sdks-advanced-support.ts";

type Product = {
  readonly name?: string;
  readonly price?: number;
  readonly tags?: readonly string[];
  readonly category?: string;
  readonly discontinued?: boolean;
  readonly onSale?: boolean;
};

const products: readonly (Product & { readonly id: string })[] = [
  { id: "p1", name: "Blue Widget", price: 10, tags: ["sale", "blue"], category: "tools" },
  { id: "p2", name: "widget pro", price: 25, tags: ["new"], category: "tools", discontinued: true },
  { id: "p3", name: "Gadget", price: 5, tags: ["sale"], category: "toys" },
  { id: "p4", name: "Gizmo", price: 40, tags: [], category: "toys", discontinued: false },
  { id: "p5", name: "Doohickey", price: 15, tags: ["blue"], category: "misc" },
];

export async function sdksAdvancedDataSteps(env: () => AdvancedEnv, step: Step): Promise<void> {
  const db = () => env().client.db(env().projectId, env().database);
  const catalog = () => db().collection<Product>("products");

  await step("schema evolution: listIndexes, dropIndex, dropRelation and dropField reshape a schema-full collection", async () => {
    const { sdk } = env();
    const categories = sdk.defineCollection({ name: "categories", mode: "schema", fields: { label: sdk.field.text({ required: true }) } });
    const items = sdk.defineCollection({
      name: "items",
      mode: "schema",
      fields: {
        name: sdk.field.text({ required: true }),
        price: sdk.field.real(),
        legacy: sdk.field.text(),
        category_id: sdk.field.ref("categories"),
      },
    });
    must(await db().createCollection(categories), "create categories");
    must(await db().createCollection(items), "create items");
    must(await db().collection(categories).insert({ id: "cat_tools", label: "Tools" }), "insert category");
    must(await db().collection(items).insert({ id: "item_1", name: "Hammer", price: 12.5, legacy: "old", category_id: "cat_tools" }), "insert item");
    const related = must(await db().addRelation("items", "category", { targetCollection: "categories", localField: "category_id" }), "addRelation");
    ok(related.relations.some((r) => r.name === "category"), "items must expose the category relation");
    must(await db().createIndex("items", "items_by_price", ["price"]), "createIndex items_by_price");
    const indexes = must(await db().listIndexes("items"), "db.listIndexes");
    const byPrice = indexes.find((index) => index.name === "items_by_price");
    equal(byPrice === undefined ? undefined : { fields: byPrice.fields, unique: byPrice.unique, implicit: byPrice.implicit }, { fields: ["price"], unique: false, implicit: false }, "items_by_price index");
    equal(sortedIds(must(await db().collection("items").listIndexes(), "collection.listIndexes").map((i) => ({ id: i.name }))), sortedIds(indexes.map((i) => ({ id: i.name }))), "collection.listIndexes matches db.listIndexes");
    must(await db().dropIndex("items", "items_by_price"), "dropIndex");
    ok(!must(await db().listIndexes("items"), "listIndexes after drop").some((i) => i.name === "items_by_price"), "dropped index must disappear");
    const unrelated = must(await db().dropRelation("items", "category"), "db.dropRelation");
    ok(!unrelated.relations.some((r) => r.name === "category"), "dropRelation must remove the relation");
    const trimmed = must(await db().collection("items").dropField("legacy"), "collection.dropField");
    ok(!trimmed.fields.some((f) => f.name === "legacy"), "dropField must remove the field");
    const described = must(await db().collection("items").describe(), "describe items");
    equal(described.fields.map((f) => f.name).sort(), ["category_id", "name", "price"], "items fields after evolution");
    equal(described.relations.length, 0, "items relations after evolution");
    const item = must(await db().collection("items").get("item_1"), "get item after dropField");
    equal(item.data["name"], "Hammer", "item survives schema evolution");
  });

  await step("query filters: notIn, iContains, arrayContains, exists and nextCursor pagination", async () => {
    const { sdk } = env();
    must(await db().createCollection(sdk.defineCollection({ name: "products", mode: "schemaless" })), "create products");
    for (const product of products) {
      must(await catalog().insert(product), `insert ${product.id}`);
    }
    const ids = async (label: string, build: (q: ReturnType<typeof catalog>) => ReturnType<ReturnType<typeof catalog>["query"]>): Promise<string[]> =>
      sortedIds(must(await build(catalog()).run(), label).items);
    equal(await ids("notIn", (c) => c.query().where("category", "notIn", ["tools", "toys"])), ["p5"], "notIn category");
    equal(await ids("iContains", (c) => c.query().where("name", "iContains", "WIDGET")), ["p1", "p2"], "iContains name");
    equal(await ids("arrayContains", (c) => c.query().where("tags", "arrayContains", "sale")), ["p1", "p3"], "arrayContains tags");
    equal(await ids("exists", (c) => c.query().where("discontinued", "exists")), ["p2", "p4"], "exists discontinued");
    equal(await ids("exists false", (c) => c.query().where((f) => f.exists("discontinued", false))), ["p1", "p3", "p5"], "exists(false) discontinued");
    const pages: string[][] = [];
    let cursor: string | undefined;
    do {
      const page = must(await catalog().query().sort("price").limit(2).cursor(cursor).run(), `cursor page ${pages.length}`);
      pages.push(page.items.map((item) => item.id));
      cursor = page.nextCursor;
      ok(pages.length <= 5, `cursor pagination must terminate, pages so far ${JSON.stringify(pages)}`);
    } while (cursor !== undefined);
    equal(pages.flat(), ["p3", "p1", "p5", "p2", "p4"], "cursor pagination visits every row once in price order");
    equal(pages[0]?.length, 2, "first cursor page size");
  });

  await step("writes: $unset, expectedUpdatedAt -> 412 precondition_failed, bulkUpdate and bulkDelete", async () => {
    const before = must(await catalog().get("p2"), "get p2");
    await delay(20);
    const updated = must(await catalog().update("p2", { price: 30 }, { unset: ["discontinued"], expectedUpdatedAt: before.updatedAt }), "update with $unset");
    equal(updated.data.price, 30, "updated price");
    ok(!("discontinued" in updated.data), `$unset must remove discontinued: ${JSON.stringify(updated.data)}`);
    ok(updated.updatedAt !== before.updatedAt, "updatedAt must advance");
    expectError(await catalog().update("p2", { price: 31 }, { expectedUpdatedAt: before.updatedAt }), "precondition_failed", 412, "stale update");
    expectError(await catalog().delete("p2", { expectedUpdatedAt: new Date(before.updatedAt) }), "precondition_failed", 412, "stale delete");
    equal(must(await catalog().get("p2"), "get p2 after stale writes").data.price, 30, "stale writes must not apply");
    const bulkUpdated = must(await catalog().bulkUpdate((f) => f.eq("category", "toys"), { onSale: true }), "bulkUpdate");
    equal({ matched: bulkUpdated.matched, affected: bulkUpdated.affected, ids: [...bulkUpdated.ids].sort() }, { matched: 2, affected: 2, ids: ["p3", "p4"] }, "bulkUpdate result");
    equal(sortedIds(must(await catalog().query().where("onSale", "eq", true).run(), "query onSale").items), ["p3", "p4"], "bulkUpdate persisted");
    const bulkDeleted = must(await catalog().bulkDelete((f) => f.lt("price", 12)), "bulkDelete");
    equal({ matched: bulkDeleted.matched, affected: bulkDeleted.affected, ids: [...bulkDeleted.ids].sort() }, { matched: 2, affected: 2, ids: ["p1", "p3"] }, "bulkDelete result");
    expectError(await catalog().get("p1"), "document_not_found", 404, "p1 after bulkDelete");
    equal(sortedIds(must(await catalog().query().run(), "remaining products").items), ["p2", "p4", "p5"], "remaining products");
  });

  await step("tiering: evict then db.hydrate() brings the database back hot without a data read", async () => {
    const evicted = must(await db().evict(), "evict");
    equal(evicted.tier, "cold", "evict.tier");
    equal(must(await db().getStorage(), "getStorage after evict").tier, "cold", "tier after evict");
    const hydrated = must(await db().hydrate(), "db.hydrate");
    equal({ tier: hydrated.tier, hydrated: hydrated.hydrated }, { tier: "hot", hydrated: true }, "hydrate result");
    ok(hydrated.rawBytes > 0, `hydrate rawBytes must be > 0, got ${hydrated.rawBytes}`);
    equal(must(await db().getStorage(), "getStorage after hydrate").tier, "hot", "tier after hydrate");
    equal(must(await catalog().get("p5"), "read after hydrate").data.name, "Doohickey", "data after hydrate");
  });

  await step("files: headObject etag, ifNoneMatch -> 304, range -> 206, disposition inline and download.close()", async () => {
    const { client, projectId } = env();
    const files = client.files(projectId);
    const bucket = files.bucket("advfiles");
    const payload = "0123456789abcdefghijklmnopqrstuvwxyz";
    const sha = createHash("sha256").update(payload).digest("hex");
    must(await bucket.put("docs/alphabet.txt", payload, { contentType: "text/plain" }), "put alphabet");
    const head = must(await files.headObject("advfiles", "docs/alphabet.txt"), "headObject");
    equal({ status: head.status, notModified: head.notModified, etag: head.etag, sha256: head.sha256, contentLength: head.contentLength }, { status: 200, notModified: false, etag: `"${sha}"`, sha256: sha, contentLength: payload.length }, "headObject metadata");
    const etag = head.etag ?? "";
    const headCached = must(await bucket.head("docs/alphabet.txt", { ifNoneMatch: etag }), "headObject ifNoneMatch");
    equal({ status: headCached.status, notModified: headCached.notModified }, { status: 304, notModified: true }, "headObject 304");
    const cached = must(await bucket.get("docs/alphabet.txt", { ifNoneMatch: etag }), "getObject ifNoneMatch");
    equal({ status: cached.status, notModified: cached.notModified, body: cached.body, etag: cached.etag }, { status: 304, notModified: true, body: null, etag }, "getObject 304");
    await cached.close();
    const stale = must(await bucket.get("docs/alphabet.txt", { ifNoneMatch: '"0000"' }), "getObject stale etag");
    equal({ status: stale.status, text: must(await stale.text(), "stale text") }, { status: 200, text: payload }, "stale etag returns the body");
    const ranged = must(await bucket.get("docs/alphabet.txt", { range: { start: 2, end: 5 } }), "getObject range");
    equal({ status: ranged.status, partial: ranged.partial, contentRange: ranged.contentRange }, { status: 206, partial: true, contentRange: `bytes 2-5/${payload.length}` }, "range response");
    equal(must(await ranged.text(), "range text"), payload.slice(2, 6), "range bytes");
    const suffix = must(await bucket.get("docs/alphabet.txt", { range: { suffix: 4 } }), "getObject suffix range");
    equal({ status: suffix.status, text: must(await suffix.text(), "suffix text") }, { status: 206, text: payload.slice(-4) }, "suffix range");
    const png = Buffer.concat([Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), randomBytes(64)]);
    must(await bucket.put("img/pixel.png", new Uint8Array(png), { contentType: "image/png" }), "put png");
    const inline = must(await bucket.get("img/pixel.png", { disposition: "inline" }), "getObject inline");
    ok((inline.headers.get("content-disposition") ?? "").startsWith("inline;"), `png inline disposition: ${inline.headers.get("content-disposition")}`);
    equal(Buffer.from(must(await inline.bytes(), "inline bytes")).equals(png), true, "inline png bytes");
    const forced = must(await bucket.get("docs/alphabet.txt", { disposition: "inline" }), "getObject inline text");
    ok((forced.headers.get("content-disposition") ?? "").startsWith("attachment;"), `text/plain must stay attachment: ${forced.headers.get("content-disposition")}`);
    await forced.close();
    const large = randomBytes(600 * 1024);
    must(await bucket.put("blobs/large.bin", new Uint8Array(large)), "put large");
    const download = must(await bucket.get("blobs/large.bin"), "getObject large");
    equal(download.contentLength, large.length, "large contentLength");
    await download.close();
    await download.close();
    equal(download.bodyUsed, false, "closed download is not consumed");
    const again = must(await bucket.get("blobs/large.bin"), "getObject after close");
    equal(Buffer.from(must(await again.bytes(), "large bytes")).equals(large), true, "large bytes after close");
  });

  await step("realtime: db.subscribe({ events: ['insert'] }) skips updates and deletes", async () => {
    const { sdk } = env();
    must(await db().createCollection(sdk.defineCollection({ name: "feed", mode: "schemaless" })), "create feed");
    const feed = db().collection("feed");
    const cursor = must(await db().getStorage(), "getStorage cursor").lastSeq;
    const tap = new EventTap(db().subscribe({ afterSeq: cursor, events: ["insert"], reconnect: false }));
    try {
      must(await feed.insert({ id: "f_a", step: 1 }), "insert f_a");
      must(await feed.update("f_a", { step: 2 }), "update f_a");
      must(await feed.delete("f_a"), "delete f_a");
      must(await feed.insert({ id: "f_b", step: 3 }), "insert f_b");
      await tap.until((events) => events.some((e) => e.documentId === "f_b"), 10_000, "db insert-only stream");
      await delay(300);
      equal(tap.events.map((e) => `${e.eventType}:${e.collection}:${e.documentId}`), ["insert:feed:f_a", "insert:feed:f_b"], "db stream must only carry inserts");
    } finally {
      tap.close();
    }
  });

  await step("realtime: projects.subscribe({ events: ['delete'] }) skips inserts and updates", async () => {
    const { client, projectId } = env();
    const feed = db().collection("feed");
    const tap = new EventTap(client.projects.subscribe(projectId, { events: ["delete"], reconnect: false }));
    try {
      let warm = 0;
      while (!tap.events.some((e) => e.documentId.startsWith("warm_"))) {
        ok(warm < 20, `project stream never delivered a warm-up delete: ${tap.summary()}`);
        const id = `warm_${warm}`;
        warm += 1;
        must(await feed.insert({ id }), `insert ${id}`);
        must(await feed.delete(id), `delete ${id}`);
        await delay(250);
      }
      const baseline = tap.events.length;
      must(await feed.insert({ id: "p_a", step: 1 }), "insert p_a");
      must(await feed.update("p_a", { step: 2 }), "update p_a");
      must(await feed.delete("p_a"), "delete p_a");
      must(await feed.insert({ id: "p_b", step: 3 }), "insert p_b");
      must(await feed.delete("p_b"), "delete p_b");
      await tap.until((events) => events.some((e) => e.documentId === "p_b"), 10_000, "project delete-only stream");
      await delay(300);
      ok(tap.events.every((e) => e.eventType === "delete"), `project stream must only carry deletes: ${tap.summary()}`);
      equal(tap.events.slice(baseline).filter((e) => !e.documentId.startsWith("warm_")).map((e) => `${e.eventType}:${e.database}:${e.documentId}`), [`delete:${env().database}:p_a`, `delete:${env().database}:p_b`], "project stream deletes after warm-up");
    } finally {
      tap.close();
    }
  });
}
