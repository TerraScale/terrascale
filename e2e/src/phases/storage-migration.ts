import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { arr, equal, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";

const logCount = 400;
const embeddingCount = 60;
const jobCount = 80;
const postMigrationCount = 10;
const vectorDims = 256;
const migrationTimeoutMs = 45_000;
const migrationPollMs = 500;
const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

const makeLogDoc = (index: number): JsonObject => ({
  service: ["payments-api", "orders-worker", "ledger-sync", "auth-gateway"][index % 4] ?? "payments-api",
  env: index % 2 === 0 ? "production" : "staging",
  region: ["gru", "fra", "iad", "sjc"][index % 4] ?? "gru",
  level: index % 8 === 0 ? "error" : index % 3 === 0 ? "warn" : "info",
  host: `node-${(index % 12) + 1}.internal.terrascale.local`,
  component: "http.request.pipeline.executor",
  statusCode: index % 8 === 0 ? 504 : 200,
  latencyMs: 12 + (index % 97),
  seq: index,
  traceId: `tr_${String(index).padStart(6, "0")}_shared_trace_context_prefix`,
  requestId: `req_${String(index).padStart(6, "0")}_shared_request_context_prefix`,
  message: index % 8 === 0
    ? `timeout_cascade while waiting for upstream regional replica quorum during batch flush attempt ${index}`
    : `completed replicated document write batch and updated secondary indexes for shard group ${index % 16}`,
  tags: ["replication", "storage", "observability", "production-cluster", `shard-${index % 8}`],
  metadata: {
    attempt: (index % 3) + 1,
    cluster: "terrascale-primary-fleet",
    protocol: "http/2",
    compression: "auto",
    pipeline: "ingest-normalize-persist-acknowledge",
    owner: "platform-storage-team",
    notes: "structured diagnostic event payload with repeated field names and shared operational values",
  },
});

const makePostMigrationDoc = (index: number): JsonObject => ({
  ...makeLogDoc(logCount + index),
  afterMigration: true,
  postIndex: index,
});

const makeVector = (index: number): number[] =>
  Array.from({ length: vectorDims }, (_, dim) => {
    const base = dim === index % vectorDims ? 8 : Math.sin((index + 1) * 0.73 + dim * 0.19) * 0.5;
    const boost = dim === 0 ? Math.max(0, 12 - index * 0.5) : 0;
    const rounded = Math.round((base + boost) * 1024) / 1024;
    return rounded === 0 ? 0 : rounded;
  });

const queryVector = (): number[] => Array.from({ length: vectorDims }, (_, dim) => (dim === 0 ? 1 : 0));

const makeEmbeddingDoc = (index: number): JsonObject => ({
  title: index % 4 === 0
    ? `quantum_ledger checkpoint summary vector entry number ${index}`
    : `regional telemetry snapshot vector entry number ${index}`,
  vec: makeVector(index),
});

const makeJobBody = (index: number): JsonObject => ({
  jobIndex: index,
  type: ["reconcile-snapshot", "rebuild-summary", "dispatch-webhook", "archive-events"][index % 4] ?? "reconcile-snapshot",
  tenant: `tenant-${index % 10}`,
  region: ["gru", "fra", "iad", "sjc"][index % 4] ?? "gru",
  service: "background-storage-worker-pool",
  queueName: "jobs",
  priority: index % 5,
  payload: {
    sourceBucket: "terrascale-primary-archive-bucket",
    targetCollection: "logs",
    batchWindowSeconds: 60,
    checksumAlgorithm: "sha256",
    compressionProfile: "balanced-zstd",
    marker: `job-marker-${index}`,
  },
  options: {
    idempotent: true,
    notifyOnFailure: true,
    retentionHours: 168,
    maxRetries: 5,
  },
  tags: ["background", "durable", "native-queue", "storage-migration"],
});

const findDbFile = (dataDir: string, suffix: string): string => {
  const hits: string[] = [];
  const walk = (dir: string): void => {
    for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, entry.name);
      if (entry.isDirectory()) walk(full);
      else if (entry.name.endsWith(suffix)) hits.push(full);
    }
  };
  walk(dataDir);
  ok(hits[0] !== undefined, `database file ending with ${suffix} in ${dataDir}`);
  return hits[0];
};

const totalDbBytes = (dbPath: string): number => {
  let total = 0;
  for (const suffix of ["", "-wal", "-shm"]) {
    const file = dbPath + suffix;
    if (fs.existsSync(file)) total += fs.statSync(file).size;
  }
  return total;
};

const countScalar = (db: DatabaseSync, sql: string): number => {
  const row = db.prepare(sql).get() as { n?: number | bigint } | undefined;
  return Number(row?.n ?? 0);
};

const readMeta = (db: DatabaseSync, key: string): string | undefined => {
  const row = db.prepare("SELECT value FROM _ts_meta WHERE key = ? LIMIT 1;").get(key) as { value?: string } | undefined;
  return row?.value;
};

const readAutoVacuum = (db: DatabaseSync): number => {
  const row = db.prepare("PRAGMA auto_vacuum;").get() as { auto_vacuum?: number | bigint } | undefined;
  return Number(row?.auto_vacuum ?? -1);
};

const exportAll = async (http: HttpClient, base: string, collection: string, token: string): Promise<Map<string, JsonObject>> => {
  const res = await http.get(`${base}/collections/${collection}/export?format=ndjson&limit=1000`, { token });
  expectStatus(res, 200, `export ${collection}`);
  const docs = new Map<string, JsonObject>();
  for (const line of res.text.trim().split("\n")) {
    if (line.length === 0) continue;
    const item = obj(JSON.parse(line) as unknown, `${collection} export row`);
    docs.set(str(item["id"], "id"), obj(item["data"], "data"));
  }
  return docs;
};

const searchIds = async (http: HttpClient, base: string, collection: string, query: string, token: string): Promise<string[]> => {
  const body = expectJson(await http.post(`${base}/collections/${collection}/search`, { query, idsOnly: true, limit: 200 }, { token }), 200, `search ${collection}`);
  return arr(body["items"], "items").map((item) => str(obj(item, "hit")["id"], "hit.id"));
};

const vectorTopIds = async (http: HttpClient, base: string, collection: string, token: string): Promise<string[]> => {
  const body = expectJson(await http.post(`${base}/collections/${collection}/vector-search`, { field: "vec", vector: queryVector(), limit: 5 }, { token }), 200, `${collection} vector search`);
  return arr(body["items"], "items").map((item) => str(obj(item, "hit")["id"], "hit.id"));
};

const insertBatch = async (http: HttpClient, base: string, collection: string, items: readonly { readonly id: string; readonly data: JsonObject }[], token: string): Promise<void> => {
  for (let offset = 0; offset < items.length; offset += 100) {
    const operations = items.slice(offset, offset + 100).map((item) => ({ op: "Create", collection, id: item.id, data: item.data }));
    expectStatus(await http.post(`${base}/transactions`, { returnDocuments: false, operations }, { token }), 200, `insert ${collection} batch ${offset}`);
  }
};

export async function storageMigrationStep(step: Step): Promise<void> {
  await step("automatic live migration shrinks an existing legacy database in place and keeps documents, search, vectors and queues intact", async () => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-storage-migration-e2e-"));
    const dataDir = path.join(root, "data");
    fs.mkdirSync(dataDir, { recursive: true });
    const reservation = await reservePorts(1);
    const port = reservation.ports[0];
    ok(port !== undefined, "reserved port");
    const http = new HttpClient(`http://127.0.0.1:${port}`);
    const baseEnv: Record<string, string> = {
      TS_MASTER_KEY: randomBytes(24).toString("hex"),
      TS_PEER_SECRET: randomBytes(24).toString("hex"),
      TS_OIDC_ISSUER: "http://storage-migration.test",
      TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    };
    let active: ClusterNode | undefined;
    const boot = async (extraEnv: Record<string, string>): Promise<ClusterNode> => {
      const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), {
        name: "node-1",
        region: "gru",
        port,
        internalPort: undefined,
        dataDir,
        env: { ...baseEnv, ...extraEnv },
      });
      active = node;
      node.start();
      await node.waitReady(startLimitMs);
      return node;
    };
    const stopActive = async (): Promise<void> => {
      const running = active;
      active = undefined;
      await running?.stop();
    };
    try {
      await boot({
        TS_COMPACT_STORAGE: "false",
        TS_OPLOG_COMPRESSION: "none",
        TS_OPLOG_COMPACTION: "off",
        TS_STORAGE_MIGRATION_DELAY_SECONDS: "9999",
      });

      const session = expectJson(await http.post("/auth/register", { email: `migrate-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Migrate" }), 201, "register");
      const token = str(session["token"], "token");
      const projectId = str(expectJson(await http.post("/projects", { name: "migrate" }, { token }), 201, "project")["id"], "project id");
      expectJson(await http.post(`/projects/${projectId}/databases`, { name: "main" }, { token }), 201, "database");
      const base = `/projects/${projectId}/databases/main`;
      expectJson(await http.post(`${base}/collections`, { name: "logs", mode: "Schemaless" }, { token }), 201, "logs collection");
      expectJson(await http.post(`${base}/collections`, { name: "embeddings", mode: "Schema", fields: [{ name: "title", type: "Text", searchable: true }, { name: "vec", type: "Json" }] }, { token }), 201, "embeddings collection");

      const expectedLogs = new Map<string, JsonObject>();
      const logItems = Array.from({ length: logCount }, (_, i) => {
        const id = `log-${String(i).padStart(4, "0")}`;
        const data = makeLogDoc(i);
        expectedLogs.set(id, data);
        return { id, data };
      });
      await insertBatch(http, base, "logs", logItems, token);

      const expectedEmbeddings = new Map<string, JsonObject>();
      const embeddingItems = Array.from({ length: embeddingCount }, (_, i) => {
        const id = `emb-${String(i).padStart(4, "0")}`;
        const data = makeEmbeddingDoc(i);
        expectedEmbeddings.set(id, data);
        return { id, data };
      });
      await insertBatch(http, base, "embeddings", embeddingItems, token);

      const expectedJobs = new Map<number, JsonObject>();
      const messages = Array.from({ length: jobCount }, (_, i) => {
        const body = makeJobBody(i);
        expectedJobs.set(i, body);
        return { body };
      });
      expectStatus(await http.post(`${base}/queues/jobs/batch`, { messages }, { token }), 200, "enqueue jobs");

      const baselineLogs = await exportAll(http, base, "logs", token);
      const baselineEmbeddings = await exportAll(http, base, "embeddings", token);
      equal(baselineLogs.size, logCount, "legacy logs count");
      equal(baselineEmbeddings.size, embeddingCount, "legacy embeddings count");
      const baselineLogSearch = await searchIds(http, base, "logs", "timeout_cascade", token);
      const baselineEmbeddingSearch = await searchIds(http, base, "embeddings", "quantum_ledger", token);
      const baselineVectorTop5 = await vectorTopIds(http, base, "embeddings", token);
      ok(baselineLogSearch.length > 0, "baseline logs search has hits");
      ok(baselineEmbeddingSearch.length > 0, "baseline embeddings search has hits");
      equal(baselineVectorTop5.length, 5, "baseline vector search returns top 5");

      await stopActive();

      const dbPath = findDbFile(dataDir, `p_${projectId}_main.db`);
      const dbBytesBefore = totalDbBytes(dbPath);
      const legacyDb = new DatabaseSync(dbPath, { readOnly: true });
      try {
        const version = readMeta(legacyDb, "storage_format_version");
        ok(version !== "2", `expected legacy database before upgrade, got storage_format_version=${String(version)}`);
        equal(countScalar(legacyDb, "SELECT COUNT(*) AS n FROM col_logs WHERE typeof(_data) = 'text';"), logCount, "legacy logs stored as TEXT");
        equal(countScalar(legacyDb, "SELECT COUNT(*) AS n FROM col_embeddings WHERE typeof(f_vec) = 'text';"), embeddingCount, "legacy embeddings vectors stored as TEXT");
        ok(countScalar(legacyDb, "SELECT COUNT(*) AS n FROM _ts_oplog WHERE kind IN ('doc_insert','doc_update','doc_upsert') AND typeof(payload) = 'text';") >= logCount + embeddingCount, "legacy oplog payloads stored as TEXT");
        equal(countScalar(legacyDb, "SELECT COUNT(*) AS n FROM _ts_jobs WHERE typeof(body) = 'text';"), jobCount, "legacy job bodies stored as TEXT");
      } finally {
        legacyDb.close();
      }

      await boot({ TS_STORAGE_MIGRATION_DELAY_SECONDS: "1" });
      const deadline = Date.now() + migrationTimeoutMs;
      let migrated = false;
      let lastState = "unreadable";
      while (Date.now() < deadline) {
        try {
          const db = new DatabaseSync(dbPath, { readOnly: true });
          try {
            const version = readMeta(db, "storage_format_version");
            const autoVacuum = readAutoVacuum(db);
            lastState = `storage_format_version=${String(version)}, auto_vacuum=${autoVacuum}`;
            if (version === "2" && autoVacuum === 2) {
              migrated = true;
              break;
            }
          } finally {
            db.close();
          }
        } catch (error) {
          lastState = error instanceof Error ? error.message : String(error);
        }
        await delay(migrationPollMs);
      }
      ok(migrated, `automatic live migration did not finish within ${migrationTimeoutMs}ms (${lastState})\n${active?.logs.dump() ?? ""}`);

      await stopActive();

      const dbBytesAfter = totalDbBytes(dbPath);
      const ratio = dbBytesBefore / Math.max(dbBytesAfter, 1);
      console.log(`  storage migration: ${dbBytesBefore} -> ${dbBytesAfter} bytes (${ratio.toFixed(2)}x smaller)`);
      ok(dbBytesAfter < dbBytesBefore * 0.4, `expected at least 2.5x shrinkage, got ${dbBytesBefore} -> ${dbBytesAfter} (${ratio.toFixed(2)}x)`);

      const afterDb = new DatabaseSync(dbPath, { readOnly: true });
      try {
        equal(countScalar(afterDb, "SELECT COUNT(*) AS n FROM col_logs WHERE typeof(_data) = 'blob';"), logCount, "migrated logs stored as BLOB");
        ok(countScalar(afterDb, "SELECT COUNT(*) AS n FROM _ts_dicts WHERE collection = 'logs';") >= 1, "logs dictionary persisted");
        equal(countScalar(afterDb, "SELECT COUNT(*) AS n FROM _ts_oplog WHERE kind IN ('doc_insert','doc_update','doc_upsert') AND typeof(payload) = 'text' AND length(CAST(payload AS BLOB)) >= 128;"), 0, "migrated oplog payloads compressed or compacted");
        equal(countScalar(afterDb, "SELECT COUNT(*) AS n FROM _ts_jobs WHERE typeof(body) = 'blob';"), jobCount, "migrated job bodies stored as BLOB");
        equal(countScalar(afterDb, "SELECT COUNT(*) AS n FROM col_embeddings;"), embeddingCount, "legacy embeddings preserved intact");
      } finally {
        afterDb.close();
      }

      await boot({ TS_STORAGE_MIGRATION_DELAY_SECONDS: "1" });

      const afterLogs = await exportAll(http, base, "logs", token);
      const afterEmbeddings = await exportAll(http, base, "embeddings", token);
      equal(afterLogs.size, logCount, "migrated logs count");
      equal(afterEmbeddings.size, embeddingCount, "migrated embeddings count");
      for (const [id, data] of expectedLogs) {
        equal(afterLogs.get(id), data, `migrated log ${id} matches`);
      }
      for (const [id, data] of expectedEmbeddings) {
        equal(afterEmbeddings.get(id), data, `migrated embedding ${id} matches`);
      }

      equal(await searchIds(http, base, "logs", "timeout_cascade", token), baselineLogSearch, "migrated logs search matches baseline");
      equal(await searchIds(http, base, "embeddings", "quantum_ledger", token), baselineEmbeddingSearch, "migrated embeddings search matches baseline");
      equal(await vectorTopIds(http, base, "embeddings", token), baselineVectorTop5, "migrated vector search top 5 matches baseline");

      const receivedJobs = new Map<number, JsonObject>();
      const receiveDeadline = Date.now() + 15_000;
      while (receivedJobs.size < jobCount && Date.now() < receiveDeadline) {
        const answer = expectJson(await http.post(`${base}/queues/jobs/receive`, { limit: 100 }, { token }), 200, "receive jobs");
        const batch = arr(answer["messages"], "messages");
        if (batch.length === 0) {
          await delay(100);
          continue;
        }
        for (const item of batch) {
          const message = obj(item, "job message");
          const body = obj(message["body"], "job body");
          const jobIndex = body["jobIndex"];
          ok(typeof jobIndex === "number", "jobIndex is a number");
          receivedJobs.set(jobIndex, body);
          expectStatus(await http.post(`${base}/queues/jobs/ack`, { id: str(message["id"], "job id"), lease: str(message["lease"], "job lease") }, { token }), 200, `ack job ${jobIndex}`);
        }
      }
      equal(receivedJobs.size, jobCount, "all migrated jobs received and acked");
      for (const [index, body] of expectedJobs) {
        equal(receivedJobs.get(index), body, `migrated job ${index} payload matches`);
      }

      const postItems = Array.from({ length: postMigrationCount }, (_, i) => ({
        id: `post-${String(i).padStart(4, "0")}`,
        data: makePostMigrationDoc(i),
      }));
      await insertBatch(http, base, "logs", postItems, token);
      for (const item of postItems) {
        const fetched = expectJson(await http.get(`${base}/collections/logs/documents/${item.id}`, { token }), 200, `read ${item.id}`);
        equal(obj(fetched["data"], `${item.id}.data`), item.data, `post-migration doc ${item.id} matches`);
      }

      expectJson(await http.post(`${base}/collections`, { name: "embeddings_v2", mode: "Schema", fields: [{ name: "title", type: "Text", searchable: true }, { name: "vec", type: "Json" }] }, { token }), 201, "embeddings_v2 collection");
      const embeddingV2Items = Array.from({ length: postMigrationCount }, (_, i) => ({
        id: `emb2-${String(i).padStart(4, "0")}`,
        data: makeEmbeddingDoc(i),
      }));
      await insertBatch(http, base, "embeddings_v2", embeddingV2Items, token);
      const embeddingV2Top5 = await vectorTopIds(http, base, "embeddings_v2", token);
      equal(embeddingV2Top5.length, 5, "embeddings_v2 vector search returns top 5");

      await stopActive();

      const finalDb = new DatabaseSync(dbPath, { readOnly: true });
      try {
        equal(countScalar(finalDb, "SELECT COUNT(*) AS n FROM col_embeddings_v2 WHERE typeof(f_vec) = 'blob';"), postMigrationCount, "embeddings_v2 vectors stored as BLOB");
      } finally {
        finalDb.close();
      }
    } finally {
      await active?.stop();
      await reservation.release();
      fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
  });
}
