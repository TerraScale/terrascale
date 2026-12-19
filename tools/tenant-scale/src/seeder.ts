import { createHash } from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { Database } from "bun:sqlite";
import { assertDisposableRoot, findDbFileByPrefix, roundMs } from "./server.ts";
import type { StoreSeparationCheck } from "./types.ts";

export type SampleResolveMeta = {
  readonly displayName: string;
  readonly tenantType: string;
  readonly hasColdResidency: boolean;
};

export type SeedTargets = {
  readonly deepNamePrefix: string;
  readonly deepExternalId: string;
  readonly deepTenantId: string;
  readonly deepDisplayName: string;
  readonly deepTenantType: string;
  readonly deepTenantDbHandle: string;
  readonly sampleHotTenantId: string;
  readonly sampleColdTenantId: string;
  readonly sampleColdDbHandle: string;
  readonly sampleResolveHandles: readonly string[];
  readonly sampleResolveMap: Readonly<Record<string, SampleResolveMeta>>;
  readonly seededTenantCount: number;
  readonly seededPersonTenantCount: number;
  readonly seededTenantDbCount: number;
  readonly seededPersonDbCount: number;
  readonly seededSecondaryTemplateDbCount: number;
  readonly seededCombinedFilterDbCount: number;
  readonly seededResidencyCount: number;
  readonly seededAnalyticsRows: number;
  readonly durationMs: number;
};

export type SeedSpec = {
  readonly dataDir: string;
  readonly nodeId: string;
  readonly region: string;
  readonly projectId: string;
  readonly targetTenants: number;
  readonly existingSeededTenants: number;
  readonly dbsPerTenant: number;
  readonly analyticsDbs: number;
  readonly ordinaryDbNames: readonly string[];
  readonly extraAnalyticsDbNames?: readonly string[];
  readonly templateName: string;
  readonly templateVersion: number;
  readonly secondaryTemplateName?: string;
  readonly secondaryTemplateVersion?: number;
};

export const DB_SPECS = [
  { name: "app", environment: "production", service: "core" },
  { name: "analytics", environment: "staging", service: "events" },
  { name: "billing", environment: "production", service: "ledger" },
] as const;

export function tenantIdFor(projectId: string, type: string, externalId: string): string {
  return digestHex(["tenant", projectId, type, externalId], 32);
}

export function tenantDbIdFor(
  projectId: string,
  tenantId: string,
  environment: string,
  service: string,
  name: string,
): string {
  return digestHex(["database", projectId, tenantId, environment, service, name], 32);
}

export function tenantDbHandleFor(dbId: string): string {
  return `tsdb_${dbId}`;
}

export function residencyDocIdFor(nodeId: string, databaseKey: string): string {
  return `r_${createHash("sha256").update(`${nodeId}:${databaseKey}`).digest("hex").slice(0, 40)}`;
}

function digestHex(fields: readonly string[], hexChars: number): string {
  return createHash("sha256").update(JSON.stringify(fields)).digest("hex").slice(0, hexChars);
}

function readTableColumns(db: Database, tableName: string): Set<string> {
  const rows = db.query(`PRAGMA table_info("${tableName}")`).all();
  const cols = new Set<string>();
  for (const row of rows) {
    if (typeof row["name"] === "string") {
      cols.add(row["name"]);
    }
  }
  return cols;
}

export function seedDisposableScaleMetadata(spec: SeedSpec): SeedTargets {
  assertDisposableRoot(spec.dataDir);
  const startedAt = performance.now();
  const dbsDir = path.join(spec.dataDir, "dbs");
  const systemDbPath = findDbFileByPrefix(dbsDir, "_system");
  if (systemDbPath === undefined || !fs.existsSync(systemDbPath)) {
    throw new Error(`Bootstrapped _system.db not found under ${dbsDir}`);
  }
  const metricsDbPath = path.join(spec.dataDir, "_metrics.db");
  const nowIso = "2026-12-14T12:00:00.0000000Z";
  const regionsJson = JSON.stringify([spec.region]);
  const attrsJson = JSON.stringify({ tier: "synthetic" });
  const specs = DB_SPECS.slice(0, Math.max(1, Math.min(spec.dbsPerTenant, DB_SPECS.length)));
  const toInsert = Math.max(0, spec.targetTenants - spec.existingSeededTenants);
  const deepIndex = Math.max(0, toInsert - 25);

  let deepNamePrefix = "";
  let deepExternalId = "";
  let deepTenantId = "";
  let deepDisplayName = "";
  let deepTenantType = "";
  let deepTenantDbHandle = "";
  let sampleHotTenantId = "";
  let sampleColdTenantId = "";
  let sampleColdDbHandle = "";
  let seededPersonTenantCount = 0;
  let seededTenantDbCount = 0;
  let seededPersonDbCount = 0;
  let seededSecondaryTemplateDbCount = 0;
  let seededCombinedFilterDbCount = 0;
  let seededResidencyCount = 0;
  const sampleResolveHandles: string[] = [];
  const sampleResolveMap: Record<string, SampleResolveMeta> = {};
  const analyticsTargets: string[] = [...spec.ordinaryDbNames, ...(spec.extraAnalyticsDbNames ?? [])];
  const analyticsSeen = new Set<string>(analyticsTargets);
  const addAnalyticsTarget = (dbHandle: string, force = false): void => {
    if (!analyticsSeen.has(dbHandle) && (force || analyticsTargets.length < spec.analyticsDbs)) {
      analyticsSeen.add(dbHandle);
      analyticsTargets.push(dbHandle);
    }
  };

  const sysDb = new Database(systemDbPath, { readwrite: true });
  try {
    sysDb.exec("PRAGMA synchronous = OFF; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -64000;");
    const tenantCols = readTableColumns(sysDb, "col_tenants");
    const dbCols = readTableColumns(sysDb, "col_databases");
    const hasTenantDbCountCol = tenantCols.has("f_database_count");
    const hasDbTenantTypeCol = dbCols.has("f_tenant_type");
    const hasDbTenantDisplayNameCol = dbCols.has("f_tenant_display_name");

    const tenantInsertCols = [
      "id",
      "_created_at",
      "_updated_at",
      `"f_project_id"`,
      `"f_type"`,
      `"f_external_id"`,
      `"f_display_name"`,
      `"f_search_name"`,
      `"f_attributes"`,
      ...(hasTenantDbCountCol ? [`"f_database_count"`] : []),
    ];
    const insertTenant = sysDb.prepare(
      `INSERT OR IGNORE INTO "col_tenants" (${tenantInsertCols.join(", ")})
       VALUES (${tenantInsertCols.map(() => "?").join(", ")})`,
    );

    const dbInsertCols = [
      "id",
      "_created_at",
      "_updated_at",
      `"f_project_id"`,
      `"f_name"`,
      `"f_regions"`,
      `"f_tenant_id"`,
      `"f_tenant_name"`,
      `"f_tenant_environment"`,
      `"f_tenant_service"`,
      `"f_tenant_template"`,
      `"f_tenant_version"`,
      `"f_tenant_state"`,
      ...(hasDbTenantTypeCol ? [`"f_tenant_type"`] : []),
      ...(hasDbTenantDisplayNameCol ? [`"f_tenant_display_name"`] : []),
    ];
    const insertDb = sysDb.prepare(
      `INSERT OR IGNORE INTO "col_databases" (${dbInsertCols.join(", ")})
       VALUES (${dbInsertCols.map(() => "?").join(", ")})`,
    );
    const insertResidency = sysDb.prepare(
      `INSERT OR IGNORE INTO "col_db_storage_residency" (id, _created_at, _updated_at, "f_state_key", "f_node_id", "f_database_key", "f_project_id", "f_database_name", "f_tier", "f_last_seq", "f_max_hlc", "f_raw_bytes", "f_compressed_bytes", "f_raw_sha256", "f_s3_key", "f_manifest_key", "f_last_evicted_at", "f_last_evicted_node", "f_restore_epoch")
       VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`,
    );

    const fakeSha = "a".repeat(64);
    const batchSize = 5_000;
    const runBatch = sysDb.transaction((start: number, end: number) => {
      for (let i = start; i < end; i++) {
        const padded = String(i).padStart(6, "0");
        const bucket = i >= toInsert - 50 ? "zzz" : `t${String(i % 26).padStart(2, "0")}`;
        const tenantType = i % 5 === 0 ? "person" : "org";
        const externalId = `ext_${padded}`;
        const displayName = `${bucket}_tenant_${padded}`;
        const searchName = displayName.toLowerCase();
        const tid = tenantIdFor(spec.projectId, tenantType, externalId);
        const tenantParams: Array<string | number> = [
          tid,
          nowIso,
          nowIso,
          spec.projectId,
          tenantType,
          externalId,
          displayName,
          searchName,
          attrsJson,
        ];
        if (hasTenantDbCountCol) {
          tenantParams.push(specs.length);
        }
        insertTenant.run(...tenantParams);

        if (tenantType === "person") {
          seededPersonTenantCount++;
        }
        if (i === 0) {
          sampleHotTenantId = tid;
        }
        if (i === 1) {
          sampleColdTenantId = tid;
        }
        if (i === deepIndex) {
          deepNamePrefix = `${bucket}_tenant_${padded.slice(0, 4)}`;
          deepExternalId = externalId;
          deepTenantId = tid;
          deepDisplayName = displayName;
          deepTenantType = tenantType;
        }

        const useSecondaryTemplate = spec.secondaryTemplateName !== undefined && i % 4 === 0;
        const dbTemplate = useSecondaryTemplate ? spec.secondaryTemplateName : spec.templateName;
        const dbVersion = useSecondaryTemplate
          ? (spec.secondaryTemplateVersion ?? spec.templateVersion)
          : spec.templateVersion;
        const state = i % 3 === 0 ? "ready" : "pending";
        const hasColdResidency = i % 2 === 1;

        for (let d = 0; d < specs.length; d++) {
          const item = specs[d];
          if (item === undefined) {
            continue;
          }
          const dbId = tenantDbIdFor(spec.projectId, tid, item.environment, item.service, item.name);
          const dbHandle = tenantDbHandleFor(dbId);
          const dbParams: Array<string | number> = [
            dbId,
            nowIso,
            nowIso,
            spec.projectId,
            dbHandle,
            regionsJson,
            tid,
            item.name,
            item.environment,
            item.service,
            dbTemplate,
            dbVersion,
            state,
          ];
          if (hasDbTenantTypeCol) {
            dbParams.push(tenantType);
          }
          if (hasDbTenantDisplayNameCol) {
            dbParams.push(displayName);
          }
          insertDb.run(...dbParams);
          seededTenantDbCount++;
          if (tenantType === "person") {
            seededPersonDbCount++;
          }
          if (useSecondaryTemplate) {
            seededSecondaryTemplateDbCount++;
            if (state === "ready" && d === 0) {
              seededCombinedFilterDbCount++;
            }
          }

          if (i === deepIndex && d === 0) {
            deepTenantDbHandle = dbHandle;
            addAnalyticsTarget(dbHandle, true);
          }
          if (i === 1 && d === 0) {
            sampleColdDbHandle = dbHandle;
            addAnalyticsTarget(dbHandle, true);
          }
          if (i < 12 && d === 0) {
            sampleResolveHandles.push(dbHandle);
            sampleResolveMap[dbHandle] = { displayName, tenantType, hasColdResidency };
            addAnalyticsTarget(dbHandle, true);
          }
          addAnalyticsTarget(dbHandle);

          if (hasColdResidency) {
            const engineKey = `p_${spec.projectId}_${dbHandle}`;
            const resId = residencyDocIdFor(spec.nodeId, engineKey);
            const stateKey = `${spec.nodeId}:${engineKey}`;
            const s3Key = `dbs/${spec.nodeId}/${engineKey}/snapshots/0-1-seed.sqlite.zst`;
            const manifestKey = `dbs/${spec.nodeId}/${engineKey}/manifest.json`;
            insertResidency.run(
              resId,
              nowIso,
              nowIso,
              stateKey,
              spec.nodeId,
              engineKey,
              spec.projectId,
              dbHandle,
              "cold",
              10,
              1000,
              65536,
              16384,
              fakeSha,
              s3Key,
              manifestKey,
              nowIso,
              spec.nodeId,
              0,
            );
            seededResidencyCount++;
          }
        }
      }
    });

    for (let offset = 0; offset < toInsert; offset += batchSize) {
      runBatch(offset, Math.min(toInsert, offset + batchSize));
    }

    insertTenant.finalize();
    insertDb.finalize();
    insertResidency.finalize();
    sysDb.exec("PRAGMA wal_checkpoint(TRUNCATE);");
  } finally {
    sysDb.close();
  }

  let seededAnalyticsRows = 0;
  if (fs.existsSync(metricsDbPath)) {
    const metricsDb = new Database(metricsDbPath, { readwrite: true });
    try {
      metricsDb.exec("PRAGMA synchronous = OFF; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -64000;");
      const insertMetric = metricsDb.prepare(
        `INSERT OR IGNORE INTO metrics_1h (
           bucket_epoch, project_id, database_key, endpoint_group, region,
           requests, status_2xx, status_4xx, status_5xx, bytes_in, bytes_out, latency_sum_us,
           hist_b0, hist_b1, hist_b2, hist_b3, hist_b4, hist_b5, hist_b6, hist_b7,
           hist_b8, hist_b9, hist_b10, hist_b11, hist_b12, hist_b13, hist_b14, hist_b15,
           max_latency_us
         ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0, ?)`,
      );
      const nowHour = Math.floor(Date.now() / 1000 / 3600) * 3600;
      const runMetricsHour = metricsDb.transaction((hourOffset: number) => {
        const bucket = nowHour - hourOffset * 3600;
        for (let i = 0; i < analyticsTargets.length; i++) {
          const dbName = analyticsTargets[i];
          if (dbName === undefined) {
            continue;
          }
          const reqs = 50 + (i % 200);
          const err4 = i % 10 === 0 ? 2 : 0;
          insertMetric.run(bucket, spec.projectId, dbName, "documents", spec.region, reqs, reqs - err4, err4, 0, reqs * 128, reqs * 512, reqs * 800, 1200);
          seededAnalyticsRows++;
        }
      });
      for (let h = 0; h < 24; h++) {
        runMetricsHour(h);
      }
      insertMetric.finalize();
      metricsDb.exec("PRAGMA wal_checkpoint(TRUNCATE);");
    } finally {
      metricsDb.close();
    }
  }

  return {
    deepNamePrefix,
    deepExternalId,
    deepTenantId,
    deepDisplayName,
    deepTenantType,
    deepTenantDbHandle,
    sampleHotTenantId,
    sampleColdTenantId,
    sampleColdDbHandle,
    sampleResolveHandles,
    sampleResolveMap,
    seededTenantCount: toInsert,
    seededPersonTenantCount,
    seededTenantDbCount,
    seededPersonDbCount,
    seededSecondaryTemplateDbCount,
    seededCombinedFilterDbCount,
    seededResidencyCount,
    seededAnalyticsRows,
    durationMs: roundMs(performance.now() - startedAt),
  };
}

export function verifyStoreSeparation(dataDir: string, sampleTenantEngineKey: string): StoreSeparationCheck {
  const dbsDir = path.join(dataDir, "dbs");
  const systemDbPath = findDbFileByPrefix(dbsDir, "_system") ?? "";
  const authDbPath = findDbFileByPrefix(dbsDir, "_auth") ?? "";
  const dashboardDbPath = findDbFileByPrefix(dbsDir, "_dashboard") ?? "";
  const metricsDbPath = path.join(dataDir, "_metrics.db");
  const sampleTenantDbPath = findDbFileByPrefix(dbsDir, sampleTenantEngineKey) ?? "";
  const requiredPaths = [systemDbPath, authDbPath, metricsDbPath, sampleTenantDbPath];
  const existingRequired = requiredPaths.filter((p) => p.length > 0 && fs.existsSync(p));
  const existingAll =
    dashboardDbPath.length > 0 && fs.existsSync(dashboardDbPath)
      ? [...existingRequired, dashboardDbPath]
      : existingRequired;
  const unique = new Set(existingAll.map((p) => path.resolve(p)));
  return {
    platformSplit: authDbPath.length > 0,
    systemDbPath: systemDbPath.length > 0 ? path.relative(dataDir, systemDbPath) : "missing",
    authDbPath: authDbPath.length > 0 ? path.relative(dataDir, authDbPath) : "missing",
    dashboardDbPath: dashboardDbPath.length > 0 ? path.relative(dataDir, dashboardDbPath) : "retired",
    metricsDbPath: fs.existsSync(metricsDbPath) ? path.relative(dataDir, metricsDbPath) : "missing",
    sampleTenantDbPath: sampleTenantDbPath.length > 0 ? path.relative(dataDir, sampleTenantDbPath) : "missing",
    distinctFiles: existingRequired.length === 4 && unique.size === existingAll.length,
  };
}

export function inspectSystemIndexes(dataDir: string): Readonly<Record<string, readonly string[]>> {
  const dbsDir = path.join(dataDir, "dbs");
  const systemDbPath = findDbFileByPrefix(dbsDir, "_system");
  const result: Record<string, string[]> = {
    col_databases: [],
    col_tenants: [],
  };
  if (systemDbPath === undefined || !fs.existsSync(systemDbPath)) {
    return result;
  }
  const db = new Database(systemDbPath, { readonly: true });
  try {
    const rows = db
      .query(
        `SELECT tbl_name, name, sql FROM sqlite_schema WHERE type = 'index' AND tbl_name IN ('col_databases', 'col_tenants') ORDER BY tbl_name, name`,
      )
      .all();
    for (const row of rows) {
      const tbl = String(row["tbl_name"] ?? "");
      const name = String(row["name"] ?? "");
      const sql = typeof row["sql"] === "string" ? row["sql"] : "autoindex";
      const list = result[tbl];
      if (list !== undefined) {
        list.push(`${name}: ${sql}`);
      }
    }
  } finally {
    db.close();
  }
  return result;
}

export function inspectSeededQueryPlans(
  dataDir: string,
  projectId: string,
  targets: SeedTargets,
  secondaryTemplateName: string,
  secondaryTemplateVersion: number,
): Readonly<Record<string, readonly string[]>> {
  const dbsDir = path.join(dataDir, "dbs");
  const systemDbPath = findDbFileByPrefix(dbsDir, "_system");
  const metricsDbPath = path.join(dataDir, "_metrics.db");
  const plans: Record<string, readonly string[]> = {};
  if (systemDbPath !== undefined && fs.existsSync(systemDbPath)) {
    const db = new Database(systemDbPath, { readonly: true });
    try {
      const explain = (sql: string): readonly string[] =>
        db.query(`EXPLAIN QUERY PLAN ${sql}`).all().map((row) => String(row["detail"] ?? ""));
      plans["tenants_first_page"] = explain(
        `SELECT id FROM "col_tenants" t0 WHERE (t0."f_project_id" = '${projectId}') ORDER BY t0."f_search_name" ASC, t0.id ASC LIMIT 51`,
      );
      plans["tenants_by_type_person"] = explain(
        `SELECT id FROM "col_tenants" t0 WHERE (t0."f_project_id" = '${projectId}') AND (t0."f_type" = 'person') ORDER BY t0."f_search_name" ASC, t0.id ASC LIMIT 51`,
      );
      plans["tenants_or_search_legacy"] = explain(
        `SELECT id FROM "col_tenants" t0 WHERE (t0."f_project_id" = '${projectId}') AND (((t0."f_search_name" >= '${targets.deepNamePrefix}' AND t0."f_search_name" <= '${targets.deepNamePrefix}\u{10FFFF}') OR (t0."f_external_id" = '${targets.deepExternalId}'))) ORDER BY t0."f_search_name" ASC, t0.id ASC LIMIT 51`,
      );
      plans["tenants_prefix_indexed"] = explain(
        `SELECT id FROM "col_tenants" t0 WHERE (t0."f_project_id" = '${projectId}') AND (t0."f_search_name" >= '${targets.deepNamePrefix}' AND t0."f_search_name" <= '${targets.deepNamePrefix}\u{10FFFF}') ORDER BY t0."f_search_name" ASC, t0.id ASC LIMIT 51`,
      );
      plans["tenants_external_id_indexed"] = explain(
        `SELECT id FROM "col_tenants" t0 WHERE (t0."f_project_id" = '${projectId}') AND (t0."f_external_id" = '${targets.deepExternalId}') ORDER BY t0.id ASC LIMIT 51`,
      );
      plans["directory_ordinary"] = explain(
        `SELECT id FROM "col_databases" t0 WHERE (t0."f_project_id" = '${projectId}') AND (t0."f_tenant_id" IS NULL) ORDER BY t0."f_name" ASC, t0.id ASC LIMIT 51`,
      );
      plans["directory_tenant_scoped"] = explain(
        `SELECT id FROM "col_databases" t0 WHERE (t0."f_project_id" = '${projectId}') AND (t0."f_tenant_id" = '${targets.deepTenantId}') ORDER BY t0."f_tenant_environment" ASC, t0."f_tenant_service" ASC, t0."f_tenant_name" ASC, t0.id ASC LIMIT 51`,
      );
      plans["directory_cross_tenant_first_page"] = explain(
        `SELECT id FROM "col_databases" t0 WHERE (t0."f_project_id" = '${projectId}') AND (t0."f_tenant_id" IS NOT NULL) ORDER BY t0."f_tenant_environment" ASC, t0."f_tenant_service" ASC, t0."f_tenant_name" ASC, t0.id ASC LIMIT 51`,
      );
      plans["directory_cross_tenant_env_service"] = explain(
        `SELECT id FROM "col_databases" t0 WHERE (t0."f_project_id" = '${projectId}') AND (t0."f_tenant_id" IS NOT NULL) AND (t0."f_tenant_environment" = 'production') AND (t0."f_tenant_service" = 'core') ORDER BY t0."f_tenant_name" ASC, t0.id ASC LIMIT 51`,
      );
      plans["directory_cross_tenant_template_version"] = explain(
        `SELECT id FROM "col_databases" t0 WHERE (t0."f_project_id" = '${projectId}') AND (t0."f_tenant_id" IS NOT NULL) AND (t0."f_tenant_template" = '${secondaryTemplateName}') AND (t0."f_tenant_version" = ${secondaryTemplateVersion}) ORDER BY t0."f_tenant_name" ASC, t0.id ASC LIMIT 51`,
      );
      plans["directory_cross_tenant_state"] = explain(
        `SELECT id FROM "col_databases" t0 WHERE (t0."f_project_id" = '${projectId}') AND (t0."f_tenant_id" IS NOT NULL) AND (t0."f_tenant_state" = 'ready') ORDER BY t0."f_tenant_name" ASC, t0.id ASC LIMIT 51`,
      );
      plans["directory_cross_tenant_name_prefix"] = explain(
        `SELECT id FROM "col_databases" t0 WHERE (t0."f_project_id" = '${projectId}') AND (t0."f_tenant_id" IS NOT NULL) AND (t0."f_tenant_name" >= 'ap' AND t0."f_tenant_name" <= 'ap\u{10FFFF}') ORDER BY t0."f_tenant_name" ASC, t0.id ASC LIMIT 51`,
      );
      plans["capacity_standard_count"] = explain(
        `SELECT COUNT(*) FROM "col_databases" t0 WHERE (t0."f_project_id" = '${projectId}') AND (t0."f_tenant_id" IS NULL)`,
      );
      plans["capacity_tenant_count"] = explain(
        `SELECT COUNT(*) FROM "col_databases" t0 WHERE (t0."f_project_id" = '${projectId}') AND (t0."f_tenant_id" IS NOT NULL)`,
      );
      plans["capacity_people_count"] = explain(
        `SELECT COUNT(*) FROM "col_tenants" t0 WHERE (t0."f_project_id" = '${projectId}') AND (t0."f_type" = 'person')`,
      );
      plans["tenant_db_count_lookup"] = explain(
        `SELECT COUNT(*) FROM "col_databases" t0 WHERE (t0."f_project_id" = '${projectId}') AND (t0."f_tenant_id" = '${targets.deepTenantId}')`,
      );
    } finally {
      db.close();
    }
  }
  if (fs.existsSync(metricsDbPath)) {
    const db = new Database(metricsDbPath, { readonly: true });
    try {
      const nowHour = Math.floor(Date.now() / 1000 / 3600) * 3600;
      const buckets = Array.from({ length: 24 }, (_, i) => String(nowHour - i * 3600)).join(",");
      const sampleDbs = Array.from({ length: 50 }, (_, i) => `'ord_${String(i).padStart(3, "0")}'`).join(",");
      plans["analytics_directory_24h"] = db
        .query(
          `EXPLAIN QUERY PLAN SELECT database_key, SUM(requests), SUM(status_4xx + status_5xx) FROM metrics_1h WHERE project_id = '${projectId}' AND bucket_epoch IN (${buckets}) AND database_key IN (${sampleDbs}) GROUP BY database_key`,
        )
        .all()
        .map((row) => String(row["detail"] ?? ""));
    } finally {
      db.close();
    }
  }
  return plans;
}
