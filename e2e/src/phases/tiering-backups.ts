import { createHash } from "node:crypto";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, type HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";

type Snapshot = ReadonlyArray<{ readonly id: string; readonly data: JsonObject }>;

const zstdMagic = Buffer.from([0x28, 0xb5, 0x2f, 0xfd]);

const sha256 = (bytes: Buffer): string => createHash("sha256").update(bytes).digest("hex");

const ledgerDocs = Array.from({ length: 40 }, (_, i) => ({
  id: `led_${String(i).padStart(3, "0")}`,
  account: `acct_${i % 4}`,
  memo: `Quarterly ledger entry ${i} for the tiered storage journey with repeating text that compresses well`,
  amount: (i + 1) * 12.5,
  tags: ["tiering", "backup", `bucket_${i % 3}`],
}));

export class DatabaseFixture {
  readonly #http: HttpClient;
  readonly token: string;
  readonly base: string;

  constructor(http: HttpClient, token: string, base: string) {
    this.#http = http;
    this.token = token;
    this.base = base;
  }

  static async create(ctx: Context, name: string): Promise<DatabaseFixture> {
    const key = await ctx.ensureApiKey();
    const { a } = await ctx.ensureProjects();
    const res = await ctx.http.post(`/projects/${a.id}/databases`, { name }, { token: key.secret });
    const body = expectJson(res, 201, `POST /projects/{projectA}/databases ${name}`);
    equal(body["name"], name, `${name}.name`);
    return new DatabaseFixture(ctx.http, key.secret, `/projects/${a.id}/databases/${name}`);
  }

  get(path: string): ReturnType<HttpClient["get"]> {
    return this.#http.get(`${this.base}${path}`, { token: this.token });
  }

  post(path: string, json: unknown): ReturnType<HttpClient["post"]> {
    return this.#http.post(`${this.base}${path}`, json, { token: this.token });
  }

  patch(path: string, json: unknown): ReturnType<HttpClient["send"]> {
    return this.#http.send("PATCH", `${this.base}${path}`, { token: this.token, json });
  }

  delete(path: string): ReturnType<HttpClient["delete"]> {
    return this.#http.delete(`${this.base}${path}`, { token: this.token });
  }

  binary(path: string): ReturnType<HttpClient["binary"]> {
    return this.#http.binary(`${this.base}${path}`, this.token);
  }

  async createCollection(name: string, mode: string): Promise<void> {
    const body = expectJson(await this.post("/collections", { name, mode }), 201, `POST collections ${name}`);
    equal(body["mode"], mode, `${name}.mode`);
  }

  async insert(collection: string, doc: JsonObject): Promise<JsonObject> {
    return expectJson(await this.post(`/collections/${collection}/documents`, doc), 201, `POST ${collection}/documents ${String(doc["id"])}`);
  }

  async snapshot(collection: string): Promise<Snapshot> {
    const body = expectJson(await this.post(`/collections/${collection}/query`, { limit: 500 }), 200, `POST ${collection}/query`);
    return arr(body["items"], `${collection}.items`)
      .map((item, i) => {
        const doc = obj(item, `${collection}.items[${i}]`);
        return { id: str(doc["id"], `${collection}.items[${i}].id`), data: obj(doc["data"], `${collection}.items[${i}].data`) };
      })
      .sort((x, y) => x.id.localeCompare(y.id));
  }

  async storage(label: string): Promise<JsonObject> {
    return expectJson(await this.get("/storage"), 200, label);
  }
}

export async function tieringBackupsPhase(ctx: Context, step: Step): Promise<void> {
  let fx: DatabaseFixture | undefined;
  const use = (): DatabaseFixture => {
    ok(fx !== undefined, "tiering database bootstrap did not complete");
    return fx;
  };
  let original: Snapshot = [];
  let rawBytes = 0;
  let backupId = "";
  let backup: JsonObject = {};

  await step("bootstrap database tierdb with 40 ledger documents", async () => {
    fx = await DatabaseFixture.create(ctx, "tierdb");
    await fx.createCollection("ledger", "Schemaless");
    for (const doc of ledgerDocs) {
      await fx.insert("ledger", doc);
    }
    original = await fx.snapshot("ledger");
    equal(original.length, ledgerDocs.length, "ledger document count");
  });

  await step("GET /storage reports tier hot with local bytes", async () => {
    const status = await use().storage("GET /storage hot");
    equal(status["tier"], "hot", "storage.tier");
    equal(status["tieringEnabled"], true, "storage.tieringEnabled");
    ok(num(status["localBytes"], "storage.localBytes") > 0, "hot database must report localBytes > 0");
    ok(num(status["lastSeq"], "storage.lastSeq") >= ledgerDocs.length, "storage.lastSeq must cover every insert");
  });

  await step("POST /evict moves the database to cold with Zstd-1 bytes smaller than raw", async () => {
    const evicted = expectJson(await use().post("/evict", {}), 200, "POST /evict");
    equal(evicted["tier"], "cold", "evict.tier");
    rawBytes = num(evicted["rawBytes"], "evict.rawBytes");
    const compressed = num(evicted["compressedBytes"], "evict.compressedBytes");
    ok(rawBytes > 0 && compressed > 0, `evict bytes must be positive (raw ${rawBytes}, compressed ${compressed})`);
    ok(compressed < rawBytes, `Zstd-1 compressed bytes ${compressed} must be < raw bytes ${rawBytes}`);
    ok(/^[0-9a-f]{64}$/i.test(str(evicted["rawSha256"], "evict.rawSha256")), "evict.rawSha256 must be a SHA-256 hex digest");
    str(evicted["s3Key"], "evict.s3Key");
    const status = await use().storage("GET /storage cold");
    equal(status["tier"], "cold", "storage.tier after evict");
    equal(status["compressedBytes"], compressed, "storage.compressedBytes after evict");
  });

  await step("reading a document transparently hydrates the database back to hot", async () => {
    const first = ledgerDocs[7];
    ok(first !== undefined, "ledger fixture");
    const doc = expectJson(await use().get(`/collections/ledger/documents/${first.id}`), 200, "GET cold document");
    equal(doc["id"], first.id, "hydrated document id");
    const { id: _id, ...expected } = first;
    equal(doc["data"], expected, "hydrated document data");
    const status = await use().storage("GET /storage after hydrate");
    equal(status["tier"], "hot", "storage.tier after hydrate");
    equal(await use().snapshot("ledger"), original, "hydrated ledger snapshot");
  });

  await step("POST /backups creates a completed Zstd backup", async () => {
    const res = await use().post("/backups", { label: "e2e-before-mutation" });
    backup = expectJson(res, 201, "POST /backups");
    backupId = str(backup["id"], "backup.id");
    equal(backup["status"], "completed", "backup.status");
    equal(backup["label"], "e2e-before-mutation", "backup.label");
    ok(num(backup["compressedBytes"], "backup.compressedBytes") < num(backup["rawBytes"], "backup.rawBytes"), "backup must be compressed");
  });

  await step("GET /backups lists the new backup", async () => {
    const body = expectJson(await use().get("/backups"), 200, "GET /backups");
    const ids = arr(body["items"], "backups.items").map((item, i) => str(obj(item, `backups[${i}]`)["id"], `backups[${i}].id`));
    ok(ids.includes(backupId), `GET /backups must list ${backupId}, got ${ids.join(", ")}`);
  });

  await step("GET /backups/{id}/download streams application/zstd with a verified X-TerraScale-Sha256", async () => {
    const res = await use().binary(`/backups/${backupId}/download`);
    equal(res.status, 200, "download status");
    equal(res.headers.get("content-type"), "application/zstd", "download content-type");
    const header = str(res.headers.get("x-terrascale-sha256"), "X-TerraScale-Sha256");
    equal(header.toLowerCase(), sha256(res.bytes), "X-TerraScale-Sha256 vs downloaded bytes");
    equal(res.bytes.length, backup["compressedBytes"], "download length vs backup.compressedBytes");
    ok(res.bytes.subarray(0, 4).equals(zstdMagic), "download must start with the Zstandard frame magic");
  });

  await step("mutate, delete and insert documents after the backup", async () => {
    const f = use();
    expectJson(await f.patch("/collections/ledger/documents/led_000", { memo: "mutated after backup", amount: -1 }), 200, "PATCH led_000");
    expectStatus(await f.delete("/collections/ledger/documents/led_001"), 200, "DELETE led_001");
    await f.insert("ledger", { id: "led_new", memo: "inserted after backup" });
    const changed = await f.snapshot("ledger");
    ok(JSON.stringify(changed) !== JSON.stringify(original), "ledger must differ from the backup before restore");
  });

  await step("POST /backups/{id}/restore restores the exact documents with restoreEpoch >= 1", async () => {
    const restored = expectJson(await use().post(`/backups/${backupId}/restore`, {}), 200, "POST restore");
    equal(restored["backupId"], backupId, "restore.backupId");
    ok(num(restored["restoreEpoch"], "restore.restoreEpoch") >= 1, `restoreEpoch must be >= 1, got ${String(restored["restoreEpoch"])}`);
    equal(restored["rawSha256"], backup["rawSha256"], "restore.rawSha256");
    equal(await use().snapshot("ledger"), original, "restored ledger snapshot");
    const gone = await use().get("/collections/ledger/documents/led_new");
    expectStatus(gone, 404, "GET led_new after restore");
  });

  await step("DELETE /backups/{id} removes the backup and its download", async () => {
    const deleted = expectJson(await use().delete(`/backups/${backupId}`), 200, "DELETE backup");
    equal(deleted["id"], backupId, "deleted.id");
    equal(deleted["deleted"], true, "deleted.deleted");
    const listed = expectJson(await use().get("/backups"), 200, "GET /backups after delete");
    equal(arr(listed["items"], "backups.items").length, 0, "backups after delete");
    expectStatus(await use().get(`/backups/${backupId}/download`), 404, "download after delete");
  });
}
