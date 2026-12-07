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

  await step("tiering: evict to cold Zstd and transparently hydrate back to hot", async () => {
    const key = await ctx.ensureApiKey();
    const { a } = await ctx.ensureProjects();
    token = key.secret;
    base = `/projects/${a.id}/databases/tierdb`;
    expectJson(await http.post(`/projects/${a.id}/databases`, { name: "tierdb" }, { token }), 201, "POST tierdb");
    expectJson(await http.post(`${base}/collections`, { name: "ledger", mode: "Schemaless" }, { token }), 201, "POST ledger");
    for (let i = 0; i < 15; i += 1) {
      expectJson(
        await http.post(`${base}/collections/ledger/documents`, { id: `led_${String(i).padStart(2, "0")}`, memo: `repeating tiering payload ${i} `.repeat(10), n: i }, { token }),
        201,
        `insert led_${i}`,
      );
    }
    const hot = await snapshot();
    equal(expectJson(await http.get(`${base}/storage`, { token }), 200, "storage hot")["tier"], "hot", "initial hot");
    const evicted = expectJson(await http.post(`${base}/evict`, {}, { token }), 200, "POST /evict");
    equal(evicted["tier"], "cold", "evict tier");
    ok(num(evicted["compressedBytes"], "compressedBytes") < num(evicted["rawBytes"], "rawBytes"), "Zstd must compress below rawBytes");
    equal(expectJson(await http.get(`${base}/storage`, { token }), 200, "storage cold")["tier"], "cold", "cold storage");
    const doc = expectJson(await http.get(`${base}/collections/ledger/documents/led_05`, { token }), 200, "hydrate read");
    equal(doc, hot[5], "hydrated led_05 body");
    equal(expectJson(await http.get(`${base}/storage`, { token }), 200, "storage after hydrate")["tier"], "hot", "rehydrated hot");
    equal(await snapshot(), hot, "every hydrated document body");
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
    const restored = expectJson(await http.post(`${base}/backups/${backupId}/restore`, {}, { token }), 200, "POST restore");
    ok(num(restored["restoreEpoch"], "restoreEpoch") >= 1, "restoreEpoch >= 1");
    equal(await snapshot(), before, "restored document bodies");
    expectStatus(await http.get(`${base}/collections/ledger/documents/led_extra`, { token }), 404, "led_extra gone after restore");
  });
}
