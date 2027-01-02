import { closeSync, globSync, openSync, readSync, writeSync } from "node:fs";
import { join } from "node:path";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import type { Step } from "../runner.ts";

export async function tieringBackupsPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  let token = "";
  let base = "";

  const snapshot = async (): Promise<readonly JsonObject[]> => {
    const body = expectJson(await http.post(`${base}/collections/ledger/query`, { limit: 100 }, { token }), 200, "query ledger");
    const items = arr(body["items"], "ledger.items").map((item, i) => obj(item, `ledger[${i}]`));
    return items.map((item, i) => ({ id: str(item["id"], `ledger[${i}].id`), item })).sort((x, y) => (x.id < y.id ? -1 : 1)).map(({ item }) => item);
  };

  await step("tiering: read individual cold documents and hydrate for a query", async () => {
    const key = await ctx.ensureApiKey();
    const { a } = await ctx.ensureProjects();
    token = key.secret;
    base = `/projects/${a.id}/databases/tierdb`;
    expectJson(await http.post(`/projects/${a.id}/databases`, { name: "tierdb" }, { token }), 201, "POST tierdb");
    expectJson(await http.post(`${base}/collections`, { name: "ledger", mode: "Schemaless" }, { token }), 201, "POST ledger");
    const blockNoise = (seed: number, byteLength: number): string => {
      const bytes = new Uint8Array(byteLength);
      let state = (seed + 1) * 2654435761 >>> 0;
      for (let i = 0; i < byteLength; i++) {
        state ^= state << 13;
        state ^= state >>> 17;
        state ^= state << 5;
        bytes[i] = state & 0xff;
      }
      return Buffer.from(bytes).toString("base64");
    };
    const entries = Array.from({ length: 15 }, (_, n) => ({
      id: `led_${String(n).padStart(2, "0")}`, memo: `repeating tiering payload ${n} `.repeat(200) + blockNoise(n, 42 * 1024), n, embedding: [n, 1],
    }));
    expectJson(await http.post(`${base}/collections/ledger/bulk/insert`, { documents: entries }, { token }), 201, "insert ledger");
    expectJson(await http.post(`${base}/collections`, {
      name: "receipts", mode: "Schema", fields: [{ name: "title", type: "Text", searchable: true }, { name: "ledger_id", type: "Ref", refCollection: "ledger", onDelete: "Restrict" }],
    }, { token }), 201, "create receipts");
    expectJson(await http.post(`${base}/collections/receipts/documents`, { id: "r1", title: "invoice", ledger_id: "led_05" }, { token }), 201, "insert receipt");
    const receipt = `${base}/collections/receipts/documents/r1?include=ledger`;
    const expanded = expectJson(await http.get(receipt, { token }), 200, "read related ledger entry");
    const byIds = { where: { op: "In", field: "id", value: ["led_05", "led_14"] }, select: ["n"], limit: 1 };
    const page = expectJson(await http.post(`${base}/collections/ledger/query`, byIds, { token }), 200, "query IDs");
    const readSmall = async () => {
      const ledger = `${base}/collections/ledger`;
      const vector = await http.post(`${ledger}/vector-search`, { field: "embedding", vector: [1, 1] }, { token, headers: { "x-terrascale-read-cache": "private" } });
      equal(vector.headers.get("cache-control"), "private, max-age=30, must-revalidate", "vector cache is private");
      const ids = { where: { op: "In", field: "id", value: entries.map(e => e.id) }, select: ["n"], includeTotal: false };
      return [
        expectJson(await http.post(`${ledger}/query`, ids, { token }), 200, "batch IDs"),
        expectJson(await http.get(`${ledger}/count`, { token }), 200, "count"),
        expectJson(await http.post(`${ledger}/aggregate`, { metrics: [{ function: "Sum", field: "n", as: "total" }] }, { token }), 200, "aggregate"),
        expectJson(await http.get(`${base}/collections/receipts/search?q=invoice`, { token }), 200, "text search"),
        expectJson(vector, 200, "vector search"),
        expectJson(await http.get(`${ledger}/documents?limit=50&includeTotal=false&select=n`, { token }), 200, "cold page"),
      ];
    };
    const expectedSmall = await readSmall();
    const hot = await snapshot();
    equal(expectJson(await http.get(`${base}/storage`, { token }), 200, "storage hot")["tier"], "hot", "initial hot");
    const evicted = expectJson(await http.post(`${base}/evict`, {}, { token }), 200, "POST /evict");
    equal(evicted["tier"], "cold", "evict tier");
    ok(num(evicted["compressedBytes"], "compressedBytes") < num(evicted["rawBytes"], "rawBytes"), "Zstd must compress below rawBytes");
    equal(expectJson(await http.get(`${base}/storage`, { token }), 200, "storage cold")["tier"], "cold", "cold storage");
    const documents = `${base}/collections/ledger/documents`;
    ok(num(evicted["rawBytes"], "rawBytes") > 512 * 1024, "exercise a multi-block snapshot");
    const pattern = `**/${str(evicted["s3Key"], "snapshot key")}`;
    const [file] = globSync(pattern, { cwd: ctx.s3Dir });
    if (!file) throw new Error("cold snapshot missing");
    const fd = openSync(join(ctx.s3Dir, file), "r+");
    const first = Buffer.alloc(1);
    try {
      equal(readSync(fd, first, 0, 1, 0), 1, "read snapshot header");
      writeSync(fd, Buffer.from([first[0]! ^ 1]), 0, 1, 0);
      expectStatus(await http.get(`${documents}/missing`, { token }), 404, "resolve a missing ID without fetching the snapshot header");
    } finally {
      writeSync(fd, first, 0, 1, 0);
      closeSync(fd);
    }
    const read = await http.get(`${documents}/led_05`, { token });
    equal(expectJson(read, 200, "cold read"), hot[5], "cold document body");
    const readToken = str(read.headers.get("x-terrascale-read-token"), "cold read token");
    const projected = await http.get(`${documents}/led_14?select=n`, { token: readToken });
    equal(expectJson(projected, 200, "cold projection")["data"], { n: 14 }, "cold projected fields");
    ok(projected.headers.has("cache-tag"), "cold read supports edge invalidation");
    equal(expectJson(await http.get(receipt, { token }), 200, "cold include"), expanded, "cold related document");
    const selected = expectJson(await http.get(`${receipt}&select=title`, { token }), 200, "cold select and include");
    const relation = obj(expanded["data"], "expanded receipt")["ledger"];
    ok(relation !== undefined, "hot receipt contains the related ledger");
    equal(selected["data"], { title: "invoice", ledger: relation }, "cold projection keeps the relation and omits the join key");
    equal(expectJson(await http.get(`${documents}/led_05?select=id`, { token }), 200, "cold metadata")["data"], {}, "metadata skips the document body");
    equal(expectJson(await http.post(`${base}/collections/ledger/query`, byIds, { token }), 200, "cold IDs"), page, "cold IDs with cursor and total");
    const reverse = { limit: 2, includeTotal: false, sort: [{ field: "id", direction: "Desc" }] };
    const firstPage = expectJson(await http.post(`${base}/collections/ledger/query`, reverse, { token }), 200, "reverse cold page");
    const cursor = str(firstPage["nextCursor"], "cold cursor");
    const nextPage = expectJson(await http.get(`${documents}?limit=2&includeTotal=false&sort=-id&cursor=${encodeURIComponent(cursor)}`, { token }), 200, "continue cold page via GET");
    equal(nextPage["items"], hot.slice(-4, -2).reverse(), "descending cold cursor returns the next two entries");
    equal(await readSmall(), expectedSmall, "cold batches, counts, aggregates and searches match hot reads");
    const cold = expectJson(await http.get(`${base}/storage`, { token }), 200, "storage after point reads");
    equal(cold["tier"], "cold", "point reads keep the database cold");
    equal(cold["localBytes"], 0, "point reads leave no local database");
    equal(await snapshot(), hot, "every hydrated document body");
    equal(expectJson(await http.get(`${base}/storage`, { token }), 200, "storage after query")["tier"], "hot", "query rehydrates database");
  });

  await step("backups: create, mutate and restore exact pre-mutation state", async () => {
    const before = await snapshot();
    const backup = expectJson(await http.post(`${base}/backups`, { label: "critical-e2e" }, { token }), 201, "POST backup");
    const backupId = str(backup["id"], "backup.id");
    equal(backup["status"], "completed", "backup.status");
    const listed = expectJson(await http.get(`${base}/backups`, { token }), 200, "GET backups");
    ok(arr(listed["items"], "backups.items").some((item, i) => obj(item, `backups[${i}]`)["id"] === backupId), "backup list must include the new backup");
    const schedule = obj(listed["schedule"], "backups.schedule");
    ok(typeof schedule["enabled"] === "boolean", "schedule.enabled must be a boolean");
    ok(num(schedule["intervalHours"], "schedule.intervalHours") >= 1, "schedule.intervalHours >= 1");
    ok(num(schedule["retentionCount"], "schedule.retentionCount") >= 1, "schedule.retentionCount >= 1");
    ok(num(schedule["retentionDays"], "schedule.retentionDays") >= 0, "schedule.retentionDays >= 0");
    expectStatus(await http.delete(`${base}/collections/ledger/documents/led_00`, { token }), 200, "DELETE led_00");
    expectJson(await http.post(`${base}/collections/ledger/documents`, { id: "led_extra", memo: "after backup" }, { token }), 201, "insert led_extra");
    const child = expectJson(await http.post(`${base}/backups`, { label: "child" }, { token }), 201, "create incremental child");
    equal(child["parentBackupId"], backupId, "share parent blocks");
    const changed = await snapshot();
    const restored = expectJson(await http.post(`${base}/backups/${backupId}/restore`, {}, { token }), 200, "POST restore");
    ok(num(restored["restoreEpoch"], "restoreEpoch") >= 1, "restoreEpoch >= 1");
    equal(await snapshot(), before, "restored document bodies");
    expectStatus(await http.get(`${base}/collections/ledger/documents/led_extra`, { token }), 404, "led_extra gone after restore");
    expectStatus(await http.delete(`${base}/backups/${backupId}`, { token }), 200, "detach child before deleting parent");
    expectJson(await http.post(`${base}/backups/${child["id"]}/restore`, {}, { token }), 200, "restore detached child");
    equal(await snapshot(), changed, "detached backup preserves changed documents");
  });
}
