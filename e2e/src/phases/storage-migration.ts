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
const profileCount = 80;
const profileNoteCount = 10;
const jobCount = 80;
const postMigrationCount = 10;
const postProfileCount = 2;
const vectorDims = 256;
const profileVectorDims = 128;
const migrationTimeoutMs = 45_000;
const migrationPollMs = 500;
const profileCategories = ["enterprise", "growth", "starter", "internal"] as const;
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

const makeVectorOfDims = (index: number, dims: number): number[] =>
  Array.from({ length: dims }, (_, dim) => {
    const base = dim === index % dims ? 8 : Math.sin((index + 1) * 0.73 + dim * 0.19) * 0.5;
    const boost = dim === 0 ? Math.max(0, 12 - index * 0.5) : 0;
    const rounded = Math.round((base + boost) * 1024) / 1024;
    return rounded === 0 ? 0 : rounded;
  });

const unitQueryVector = (dims: number): number[] => Array.from({ length: dims }, (_, dim) => (dim === 0 ? 1 : 0));

const makeEmbeddingDoc = (index: number): JsonObject => ({
  title: index % 4 === 0
    ? `quantum_ledger checkpoint summary vector entry number ${index}`
    : `regional telemetry snapshot vector entry number ${index}`,
  vec: makeVectorOfDims(index, vectorDims),
});

const makeProfileDoc = (index: number): JsonObject => {
  const category = profileCategories[index % profileCategories.length] ?? "enterprise";
  return {
    title: index % 4 === 0
      ? `atlas_profile enterprise record number ${index}`
      : `regional account profile record number ${index}`,
    meta: {
      tier: category,
      cluster: "terrascale-primary-fleet",
      region: ["gru", "fra", "iad", "sjc"][index % 4] ?? "gru",
      plan: "multi-region-document-database",
      features: ["vector-search", "live-queries", "native-queues", "object-storage"],
      owner: "platform-storage-team",
      notes: "repetitive structured json metadata payload designed for zstd dictionary compression",
      seq: index,
    },
    embedding: makeVectorOfDims(index, profileVectorDims),
    category,
  };
};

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

const readSchemaSql = (db: DatabaseSync, type: "table" | "index", name: string): string => {
  const row = db.prepare("SELECT sql FROM sqlite_schema WHERE type = ? AND name = ? LIMIT 1;").get(type, name) as { sql?: string } | undefined;
  ok(typeof row?.sql === "string" && row.sql.length > 0, `sqlite_schema sql for ${type} ${name}`);
  return row.sql;
};

const fileBytes = (filePath: string): number => (fs.existsSync(filePath) ? fs.statSync(filePath).size : 0);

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

const queryIds = async (http: HttpClient, base: string, collection: string, where: JsonObject, token: string): Promise<string[]> => {
  const body = expectJson(await http.post(`${base}/collections/${collection}/query`, { where, limit: 200 }, { token }), 200, `query ${collection}`);
  return arr(body["items"], "items").map((item) => str(obj(item, "doc")["id"], "doc.id")).sort();
};

const searchIds = async (http: HttpClient, base: string, collection: string, query: string, token: string): Promise<string[]> => {
  const body = expectJson(await http.post(`${base}/collections/${collection}/search`, { query, idsOnly: true, limit: 200 }, { token }), 200, `search ${collection}`);
  return arr(body["items"], "items").map((item) => str(obj(item, "hit")["id"], "hit.id"));
};

const vectorTopIds = async (http: HttpClient, base: string, collection: string, field: string, dims: number, token: string): Promise<string[]> => {
  const body = expectJson(await http.post(`${base}/collections/${collection}/vector-search`, { field, vector: unitQueryVector(dims), limit: 5 }, { token }), 200, `${collection} vector search`);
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
      expectJson(await http.post(`${base}/collections/logs/indexes`, { name: "by_service", fields: ["service"] }, { token }), 201, "logs by_service index");
      expectJson(await http.post(`${base}/collections`, { name: "embeddings", mode: "Schema", fields: [{ name: "title", type: "Text", searchable: true }, { name: "vec", type: "Json" }] }, { token }), 201, "embeddings collection");
      expectJson(await http.post(`${base}/collections`, {
        name: "profiles",
        mode: "Hybrid",
        fields: [
          { name: "title", type: "Text", searchable: true },
          { name: "meta", type: "Json" },
          { name: "embedding", type: "Json" },
        ],
      }, { token }), 201, "profiles collection");
      expectJson(await http.post(`${base}/collections/profiles/indexes`, { name: "by_category", fields: ["category"] }, { token }), 201, "profiles by_category index");
      expectJson(await http.post(`${base}/collections`, {
        name: "profile_notes",
        mode: "Schema",
        fields: [
          { name: "profile_id", type: "Ref", refCollection: "profiles", onDelete: "Cascade" },
          { name: "note", type: "Text" },
        ],
      }, { token }), 201, "profile_notes collection");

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

      const expectedProfiles = new Map<string, JsonObject>();
      const profileItems = Array.from({ length: profileCount }, (_, i) => {
        const id = `prof-${String(i).padStart(4, "0")}`;
        const data = makeProfileDoc(i);
        expectedProfiles.set(id, data);
        return { id, data };
      });
      await insertBatch(http, base, "profiles", profileItems, token);

      const expectedProfileNotes = new Map<string, JsonObject>();
      const profileNoteItems = Array.from({ length: profileNoteCount }, (_, i) => {
        const id = `pnote-${String(i).padStart(4, "0")}`;
        const data: JsonObject = {
          profile_id: `prof-${String(i).padStart(4, "0")}`,
          note: `linked note ${i} for profile`,
        };
        expectedProfileNotes.set(id, data);
        return { id, data };
      });
      await insertBatch(http, base, "profile_notes", profileNoteItems, token);

      const expectedJobs = new Map<number, JsonObject>();
      const messages = Array.from({ length: jobCount }, (_, i) => {
        const body = makeJobBody(i);
        expectedJobs.set(i, body);
        return { body };
      });
      expectStatus(await http.post(`${base}/queues/jobs/batch`, { messages }, { token }), 200, "enqueue jobs");

      const baselineLogs = await exportAll(http, base, "logs", token);
      const baselineEmbeddings = await exportAll(http, base, "embeddings", token);
      const baselineProfiles = await exportAll(http, base, "profiles", token);
      equal(baselineLogs.size, logCount, "legacy logs count");
      equal(baselineEmbeddings.size, embeddingCount, "legacy embeddings count");
      equal(baselineProfiles.size, profileCount, "legacy profiles count");
      const baselineLogSearch = await searchIds(http, base, "logs", "timeout_cascade", token);
      const baselineEmbeddingSearch = await searchIds(http, base, "embeddings", "quantum_ledger", token);
      const baselineProfileSearch = await searchIds(http, base, "profiles", "atlas_profile", token);
      const baselineVectorTop5 = await vectorTopIds(http, base, "embeddings", "vec", vectorDims, token);
      const baselineProfileVectorTop5 = await vectorTopIds(http, base, "profiles", "embedding", profileVectorDims, token);
      const baselinePaymentsLogs = await queryIds(http, base, "logs", { op: "Eq", field: "service", value: "payments-api" }, token);
      const baselineEnterpriseProfiles = await queryIds(http, base, "profiles", { op: "Eq", field: "category", value: "enterprise" }, token);
      ok(baselineLogSearch.length > 0, "baseline logs search has hits");
      ok(baselineEmbeddingSearch.length > 0, "baseline embeddings search has hits");
      ok(baselineProfileSearch.length > 0, "baseline profiles search has hits");
      equal(baselineVectorTop5.length, 5, "baseline vector search returns top 5");
      equal(baselineProfileVectorTop5.length, 5, "baseline profile vector search returns top 5");
      equal(baselinePaymentsLogs.length, logCount / 4, "baseline logs expression index query count");
      equal(baselineEnterpriseProfiles.length, profileCount / profileCategories.length, "baseline profiles expression index query count");

      await stopActive();

      const dbPath = findDbFile(dataDir, `p_${projectId}_main.db`);
      const dbBytesBefore = totalDbBytes(dbPath);
      const payloadBytesSql = "SELECT COALESCE((SELECT SUM(length(CAST(_data AS BLOB))) FROM col_logs), 0) + COALESCE((SELECT SUM(length(CAST(f_vec AS BLOB))) FROM col_embeddings), 0) + COALESCE((SELECT SUM(length(CAST(f_meta AS BLOB)) + length(CAST(f_embedding AS BLOB))) FROM col_profiles), 0) + COALESCE((SELECT SUM(length(CAST(body AS BLOB))) FROM _ts_jobs), 0) AS n;";
      let payloadBytesBefore = 0;
      const legacyDb = new DatabaseSync(dbPath, { readOnly: true });
      try {
        payloadBytesBefore = countScalar(legacyDb, payloadBytesSql);
        const version = readMeta(legacyDb, "storage_format_version");
        ok(version !== "3", `expected legacy database before upgrade, got storage_format_version=${String(version)}`);
        const legacyEmbeddingsTableSql = readSchemaSql(legacyDb, "table", "col_embeddings");
        ok(legacyEmbeddingsTableSql.includes('json_valid("f_vec")'), "legacy embeddings DDL checks json_valid(f_vec)");
        ok(!legacyEmbeddingsTableSql.includes('typeof("f_vec") = \'blob\''), "legacy embeddings DDL lacks blob check for f_vec");
        const legacyProfilesTableSql = readSchemaSql(legacyDb, "table", "col_profiles");
        ok(legacyProfilesTableSql.includes('json_valid("f_meta")'), "legacy profiles DDL checks json_valid(f_meta)");
        ok(!legacyProfilesTableSql.includes('typeof("f_meta") = \'blob\''), "legacy profiles DDL lacks blob check for f_meta");
        ok(legacyProfilesTableSql.includes('json_valid("f_embedding")'), "legacy profiles DDL checks json_valid(f_embedding)");
        ok(!legacyProfilesTableSql.includes('typeof("f_embedding") = \'blob\''), "legacy profiles DDL lacks blob check for f_embedding");
        const legacyLogsIndexSql = readSchemaSql(legacyDb, "index", "idx_logs.by_service");
        ok(legacyLogsIndexSql.includes("json_extract(_data, '$.service')"), "legacy logs index uses raw json_extract(_data)");
        ok(!legacyLogsIndexSql.includes("ts_json("), "legacy logs index lacks ts_json");
        const legacyProfilesIndexSql = readSchemaSql(legacyDb, "index", "idx_profiles.by_category");
        ok(legacyProfilesIndexSql.includes("json_extract(_extra, '$.category')"), "legacy profiles index uses raw json_extract(_extra)");
        ok(!legacyProfilesIndexSql.includes("ts_json("), "legacy profiles index lacks ts_json");
        equal(countScalar(legacyDb, "SELECT COUNT(*) AS n FROM col_logs WHERE typeof(_data) = 'text';"), logCount, "legacy logs stored as TEXT");
        equal(countScalar(legacyDb, "SELECT COUNT(*) AS n FROM col_embeddings WHERE typeof(f_vec) = 'text';"), embeddingCount, "legacy embeddings vectors stored as TEXT");
        equal(countScalar(legacyDb, "SELECT COUNT(*) AS n FROM col_profiles WHERE typeof(f_meta) = 'text';"), profileCount, "legacy profiles meta stored as TEXT");
        equal(countScalar(legacyDb, "SELECT COUNT(*) AS n FROM col_profiles WHERE typeof(f_embedding) = 'text';"), profileCount, "legacy profiles embeddings stored as TEXT");
        ok(countScalar(legacyDb, "SELECT COUNT(*) AS n FROM _ts_oplog WHERE kind IN ('doc_insert','doc_update','doc_upsert') AND typeof(payload) = 'text';") >= logCount + embeddingCount + profileCount, "legacy oplog payloads stored as TEXT");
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
            if (version === "3" && autoVacuum === 2) {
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

      const walBytesAfter = fileBytes(`${dbPath}-wal`);
      equal(walBytesAfter, 0, "wal file is empty or absent after migration");
      const dbBytesAfter = totalDbBytes(dbPath);
      const ratio = dbBytesBefore / Math.max(dbBytesAfter, 1);

      const afterDb = new DatabaseSync(dbPath, { readOnly: true });
      try {
        const payloadBytesAfter = countScalar(afterDb, payloadBytesSql);
        const payloadRatio = payloadBytesBefore / Math.max(payloadBytesAfter, 1);
        console.log(`  storage migration: db ${dbBytesBefore} -> ${dbBytesAfter} bytes (${ratio.toFixed(2)}x), payloads ${payloadBytesBefore} -> ${payloadBytesAfter} bytes (${payloadRatio.toFixed(2)}x)`);
        ok(dbBytesAfter < dbBytesBefore * 0.5, `expected at least 2.0x whole-db shrinkage, got ${dbBytesBefore} -> ${dbBytesAfter} (${ratio.toFixed(2)}x)`);
        ok(payloadBytesAfter < payloadBytesBefore * 0.25, `expected at least 4.0x payload shrinkage, got ${payloadBytesBefore} -> ${payloadBytesAfter} (${payloadRatio.toFixed(2)}x)`);
        equal(readMeta(afterDb, "storage_format_version"), "3", "migrated storage_format_version is 3");
        equal(readAutoVacuum(afterDb), 2, "migrated auto_vacuum is INCREMENTAL");
        const quickCheck = afterDb.prepare("PRAGMA quick_check;").all() as { quick_check?: string }[];
        equal(quickCheck.map((row) => row.quick_check), ["ok"], "migrated database passes PRAGMA quick_check");
        const upgradedEmbeddingsTableSql = readSchemaSql(afterDb, "table", "col_embeddings");
        ok(upgradedEmbeddingsTableSql.includes('typeof("f_vec") = \'blob\''), "upgraded embeddings DDL allows blob for f_vec");
        const upgradedProfilesTableSql = readSchemaSql(afterDb, "table", "col_profiles");
        ok(upgradedProfilesTableSql.includes('typeof("f_meta") = \'blob\''), "upgraded profiles DDL allows blob for f_meta");
        ok(upgradedProfilesTableSql.includes('typeof("f_embedding") = \'blob\''), "upgraded profiles DDL allows blob for f_embedding");
        ok(readSchemaSql(afterDb, "index", "idx_logs.by_service").includes("ts_json("), "upgraded logs expression index uses ts_json");
        ok(readSchemaSql(afterDb, "index", "idx_profiles.by_category").includes("ts_json("), "upgraded profiles expression index uses ts_json");
        equal(countScalar(afterDb, "SELECT COUNT(*) AS n FROM col_logs WHERE typeof(_data) = 'blob';"), logCount, "migrated logs stored as BLOB");
        ok(countScalar(afterDb, "SELECT COUNT(*) AS n FROM _ts_dicts WHERE collection = 'logs';") >= 1, "logs dictionary persisted");
        equal(countScalar(afterDb, "SELECT COUNT(*) AS n FROM col_embeddings WHERE typeof(f_vec) = 'blob';"), embeddingCount, "migrated embeddings vectors stored as BLOB");
        equal(countScalar(afterDb, "SELECT COUNT(*) AS n FROM col_profiles WHERE typeof(f_meta) = 'blob';"), profileCount, "migrated profiles meta stored as BLOB");
        equal(countScalar(afterDb, "SELECT COUNT(*) AS n FROM col_profiles WHERE typeof(f_embedding) = 'blob';"), profileCount, "migrated profiles embeddings stored as BLOB");
        equal(countScalar(afterDb, "SELECT COUNT(*) AS n FROM col_profile_notes;"), profileNoteCount, "migrated profile_notes preserved after profiles rebuild");
        equal(countScalar(afterDb, "SELECT COUNT(*) AS n FROM _ts_oplog WHERE kind IN ('doc_insert','doc_update','doc_upsert') AND typeof(payload) = 'text' AND length(CAST(payload AS BLOB)) >= 128;"), 0, "migrated oplog payloads compressed or compacted");
        equal(countScalar(afterDb, "SELECT COUNT(*) AS n FROM _ts_jobs WHERE typeof(body) = 'blob';"), jobCount, "migrated job bodies stored as BLOB");
      } finally {
        afterDb.close();
      }

      await boot({ TS_STORAGE_MIGRATION_DELAY_SECONDS: "1" });

      const afterLogs = await exportAll(http, base, "logs", token);
      const afterEmbeddings = await exportAll(http, base, "embeddings", token);
      const afterProfiles = await exportAll(http, base, "profiles", token);
      equal(afterLogs.size, logCount, "migrated logs count");
      equal(afterEmbeddings.size, embeddingCount, "migrated embeddings count");
      equal(afterProfiles.size, profileCount, "migrated profiles count");
      for (const [id, data] of expectedLogs) {
        equal(afterLogs.get(id), data, `migrated log ${id} matches`);
      }
      for (const [id, data] of expectedEmbeddings) {
        equal(afterEmbeddings.get(id), data, `migrated embedding ${id} matches`);
      }
      for (const [id, data] of expectedProfiles) {
        equal(afterProfiles.get(id), data, `migrated profile ${id} matches`);
      }

      equal(await searchIds(http, base, "logs", "timeout_cascade", token), baselineLogSearch, "migrated logs search matches baseline");
      equal(await searchIds(http, base, "embeddings", "quantum_ledger", token), baselineEmbeddingSearch, "migrated embeddings search matches baseline");
      equal(await searchIds(http, base, "profiles", "atlas_profile", token), baselineProfileSearch, "migrated profiles search matches baseline");
      equal(await vectorTopIds(http, base, "embeddings", "vec", vectorDims, token), baselineVectorTop5, "migrated vector search top 5 matches baseline");
      equal(await vectorTopIds(http, base, "profiles", "embedding", profileVectorDims, token), baselineProfileVectorTop5, "migrated profile vector search top 5 matches baseline");
      equal(await queryIds(http, base, "logs", { op: "Eq", field: "service", value: "payments-api" }, token), baselinePaymentsLogs, "upgraded logs expression index query matches baseline");
      equal(await queryIds(http, base, "profiles", { op: "Eq", field: "category", value: "enterprise" }, token), baselineEnterpriseProfiles, "upgraded profiles expression index query matches baseline");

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

      const postProfileItems = Array.from({ length: postProfileCount }, (_, i) => ({
        id: `prof-post-${String(i).padStart(4, "0")}`,
        data: { ...makeProfileDoc(profileCount + i * profileCategories.length), category: "enterprise" },
      }));
      await insertBatch(http, base, "profiles", postProfileItems, token);
      const updatedProfile: JsonObject = {
        ...makeProfileDoc(0),
        title: "atlas_profile updated enterprise record number 0",
        category: "enterprise",
        meta: {
          ...obj(makeProfileDoc(0)["meta"], "meta"),
          updatedAfterMigration: true,
          notes: "updated repetitive structured json metadata payload after release 3 migration",
        },
      };
      expectStatus(await http.post(`${base}/transactions`, {
        returnDocuments: false,
        operations: [{ op: "Update", collection: "profiles", id: "prof-0000", data: updatedProfile }],
      }, { token }), 200, "update migrated profile prof-0000");
      for (const item of postProfileItems) {
        const fetched = expectJson(await http.get(`${base}/collections/profiles/documents/${item.id}`, { token }), 200, `read ${item.id}`);
        equal(obj(fetched["data"], `${item.id}.data`), item.data, `post-migration profile ${item.id} matches`);
      }
      const fetchedUpdatedProfile = expectJson(await http.get(`${base}/collections/profiles/documents/prof-0000`, { token }), 200, "read updated profile prof-0000");
      equal(obj(fetchedUpdatedProfile["data"], "prof-0000.data"), updatedProfile, "updated migrated profile matches");
      equal(
        await queryIds(http, base, "profiles", { op: "Eq", field: "category", value: "enterprise" }, token),
        [...baselineEnterpriseProfiles, ...postProfileItems.map((item) => item.id)].sort(),
        "upgraded profiles expression index includes post-migration inserts",
      );
      equal(await vectorTopIds(http, base, "profiles", "embedding", profileVectorDims, token), baselineProfileVectorTop5, "profiles vector search remains accurate after post-migration writes");

      const afterProfileNotes = await exportAll(http, base, "profile_notes", token);
      equal(afterProfileNotes.size, profileNoteCount, "migrated profile_notes count");
      for (const [id, data] of expectedProfileNotes) {
        equal(afterProfileNotes.get(id), data, `migrated profile_note ${id} matches`);
      }
      equal(
        await queryIds(http, base, "profile_notes", { op: "Eq", field: "profile_id", value: "prof-0009" }, token),
        ["pnote-0009"],
        "migrated profile_notes query by foreign key works",
      );
      expectStatus(await http.delete(`${base}/collections/profiles/documents/prof-0009`, { token }), 200, "delete prof-0009 with cascade");
      expectStatus(await http.get(`${base}/collections/profile_notes/documents/pnote-0009`, { token }), 404, "cascaded profile_note removed after profile delete");
      equal((await exportAll(http, base, "profile_notes", token)).size, profileNoteCount - 1, "remaining profile_notes count after cascade delete");

      expectJson(await http.post(`${base}/collections`, { name: "embeddings_v2", mode: "Schema", fields: [{ name: "title", type: "Text", searchable: true }, { name: "vec", type: "Json" }] }, { token }), 201, "embeddings_v2 collection");
      const embeddingV2Items = Array.from({ length: postMigrationCount }, (_, i) => ({
        id: `emb2-${String(i).padStart(4, "0")}`,
        data: makeEmbeddingDoc(i),
      }));
      await insertBatch(http, base, "embeddings_v2", embeddingV2Items, token);
      const embeddingV2Top5 = await vectorTopIds(http, base, "embeddings_v2", "vec", vectorDims, token);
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
