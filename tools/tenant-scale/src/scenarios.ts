import { randomBytes } from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { inspectSeededQueryPlans, seedDisposableScaleMetadata, verifyStoreSeparation } from "./seeder.ts";
import {
  BenchServer,
  computeLatencyStats,
  createDisposableRoot,
  delay,
  expectJson,
  reservePorts,
  roundMs,
  upgradeUserToPro,
  waitForVerificationToken,
  writeSecretFile,
} from "./server.ts";
import type {
  BenchConfig,
  ColdOpenAudit,
  JsonObject,
  LatencyStats,
  ScaleTierReport,
  SchemaRolloutReport,
  SignupBurstReport,
  SingleDbRestoreReport,
} from "./types.ts";

async function measureRepeated(
  warmup: number,
  samples: number,
  requestsPerOp: number,
  op: () => Promise<number>,
): Promise<LatencyStats> {
  let rows = 0;
  for (let i = 0; i < warmup; i++) {
    rows = await op();
  }
  const times: number[] = [];
  for (let i = 0; i < samples; i++) {
    const t0 = performance.now();
    rows = await op();
    times.push(performance.now() - t0);
  }
  return computeLatencyStats(times, requestsPerOp, rows);
}

export async function runScaleTier(
  config: BenchConfig,
  label: string,
  tenantCount: number,
): Promise<ScaleTierReport> {
  const rootDir = createDisposableRoot(`ts-bench-${label}-`);
  const dataDir = path.join(rootDir, "data");
  const s3Dir = path.join(rootDir, "s3");
  const mailDir = path.join(rootDir, "mail");
  const secretsDir = path.join(rootDir, "secrets");
  fs.mkdirSync(dataDir, { recursive: true });
  fs.mkdirSync(s3Dir, { recursive: true });
  fs.mkdirSync(mailDir, { recursive: true });
  fs.mkdirSync(secretsDir, { recursive: true });

  const master = writeSecretFile(secretsDir, "master_key");
  const peer = writeSecretFile(secretsDir, "peer_secret");
  const [port, internalPort] = await reservePorts(2);
  if (port === undefined || internalPort === undefined) {
    throw new Error("Could not reserve ports for scale tier");
  }

  const nodeId = `bench-${label}`;
  const region = "local";
  const server = new BenchServer({
    serverDll: config.serverDll,
    rootDir,
    name: nodeId,
    region,
    port,
    internalPort,
    dataDir,
    s3Dir,
    mailDir,
    peerSecret: peer.value,
    masterKeyFile: master.path,
    peerSecretFile: peer.path,
  });

  try {
    const freshBootMs = await server.startAndWaitReady();
    const { http } = server;
    const email = `owner-${label}-${randomBytes(4).toString("hex")}@example.com`;
    const registered = expectJson(
      await http.post("/auth/register", { email, password: "correct-horse-battery-staple", name: `Owner ${label}` }),
      201,
      "register owner",
    );
    const token = String(registered["token"] ?? "");
    const userId = String((registered["user"] as JsonObject)["id"] ?? "");
    const verifyToken = await waitForVerificationToken(mailDir, email);
    expectJson(await http.post("/auth/verify-email", { token: verifyToken }, token), 200, "verify email");
    await upgradeUserToPro(http, userId);

    const project = expectJson(await http.post("/projects", { name: `scale_${label}` }, token), 201, "create project");
    const projectId = String(project["id"] ?? "");

    const templateName = "tenant_app";
    expectJson(
      await http.post(
        `/projects/${projectId}/schema-templates`,
        {
          name: templateName,
          version: 1,
          collections: [
            {
              name: "items",
              mode: "Schema",
              fields: [
                { name: "title", type: "Text", required: true },
                { name: "seq", type: "Whole", required: true },
              ],
            },
          ],
        },
        token,
      ),
      200,
      "publish schema template v1",
    );

    const defaultDbSpecs = [
      { name: "app", environment: "production", service: "core", template: templateName, version: 1 },
      { name: "analytics", environment: "staging", service: "events", template: templateName, version: 1 },
    ].slice(0, config.dbsPerTenant);

    expectJson(
      await http.put(
        `/projects/${projectId}/tenancy`,
        {
          personalDatabases: false,
          types: [
            {
              key: "org",
              label: "Organization",
              fields: [{ name: "tier", type: "text", required: false }],
              databases: defaultDbSpecs,
            },
            {
              key: "person",
              label: "Person",
              fields: [{ name: "tier", type: "text", required: false }],
              databases: defaultDbSpecs,
            },
          ],
        },
        token,
      ),
      200,
      "configure tenancy",
    );

    const ordinaryDbNames: string[] = [];
    for (let i = 0; i < config.ordinaryDbs; i++) {
      const name = `ord_${String(i).padStart(3, "0")}`;
      expectJson(await http.post(`/projects/${projectId}/databases`, { name }, token), 201, `create ordinary db ${name}`);
      ordinaryDbNames.push(name);
    }

    const liveTenants: Array<{ readonly id: string; readonly primaryDb: string; readonly secondaryDb: string }> = [];
    for (let i = 0; i < 6; i++) {
      const created = expectJson(
        await http.post(
          `/projects/${projectId}/tenants`,
          {
            type: "org",
            externalId: `live_ext_${String(i).padStart(3, "0")}`,
            displayName: `live_org_${String(i).padStart(3, "0")}`,
            attributes: { tier: "live" },
          },
          token,
        ),
        200,
        `ensure live tenant ${i}`,
      );
      const tid = String(created["id"] ?? "");
      const dir = expectJson(
        await http.get(`/projects/${projectId}/database-directory?tenantId=${encodeURIComponent(tid)}&limit=50`, token),
        200,
        `list live tenant ${i} dbs`,
      );
      const entries = (dir["items"] as JsonObject[]) ?? [];
      const handles = entries.map((e) => String((e["database"] as JsonObject)["name"] ?? ""));
      liveTenants.push({ id: tid, primaryDb: handles[0] ?? "", secondaryDb: handles[1] ?? handles[0] ?? "" });
    }

    const hotDbA = liveTenants[0]?.primaryDb ?? "";
    const hotDbB = liveTenants[1]?.primaryDb ?? "";
    const hotDbC = liveTenants[2]?.primaryDb ?? "";
    const coldDbEvicted = liveTenants[3]?.primaryDb ?? "";
    const rolloutPendingDb = liveTenants[4]?.primaryDb ?? "";
    const siblingColdDb = liveTenants[5]?.primaryDb ?? "";

    for (const dbName of [hotDbA, hotDbB, hotDbC, coldDbEvicted]) {
      expectJson(
        await http.post(
          `/projects/${projectId}/databases/${dbName}/collections/items/documents`,
          { id: "doc_initial", title: `initial_${dbName}`, seq: 1 },
          token,
        ),
        201,
        `seed doc in ${dbName}`,
      );
    }

    expectJson(
      await http.post(`/projects/${projectId}/databases/${coldDbEvicted}/evict`, {}, token),
      200,
      `evict ${coldDbEvicted}`,
    );

    const viewCreated = expectJson(
      await http.post(
        `/projects/${projectId}/dashboard/views`,
        { name: "Production apps", filter: { tenantId: liveTenants[0]?.id, environment: "production", service: "core" } },
        token,
      ),
      201,
      "create saved directory view",
    );
    const viewId = String(viewCreated["id"] ?? "");
    expectJson(await http.put(`/projects/${projectId}/dashboard/default-view`, { viewId }, token), 200, "set default view");

    await delay(1200);
    await server.stop();

    const seedTargets = seedDisposableScaleMetadata({
      dataDir,
      nodeId,
      region,
      projectId,
      targetTenants: tenantCount,
      existingSeededTenants: liveTenants.length,
      dbsPerTenant: config.dbsPerTenant,
      analyticsDbs: config.analyticsDbs,
      ordinaryDbNames,
      templateName,
      templateVersion: 1,
    });
    console.error(`[${label}] seeded ${seedTargets.seededTenantCount} tenants (${seedTargets.seededTenantDbCount} dbs, ${seedTargets.seededAnalyticsRows} metrics) in ${seedTargets.durationMs}ms`);

    const queryPlans = inspectSeededQueryPlans(dataDir, projectId, seedTargets);
    const stores = verifyStoreSeparation(dataDir, `p_${projectId}_${hotDbA}`);

    const seededStartupMs = await server.startAndWaitReady();
    console.error(`[${label}] seeded server ready in ${seededStartupMs}ms`);

    expectJson(
      await http.get(`/projects/${projectId}/databases/${hotDbA}/collections/items/documents/doc_initial`, token),
      200,
      "warm hotDbA",
    );
    expectJson(await http.get(`/projects/${projectId}/dashboard/views`, token), 200, "warm dashboard views");
    expectJson(await http.get(`/projects/${projectId}/dashboard/preferences`, token), 200, "warm dashboard prefs");
    const processBeforeQueries = await server.captureSnapshot();

    const httpStats: Record<string, LatencyStats> = {};

    let firstPageCursor = "";
    for (const [key, fn] of [
      ["tenants_first_page", async () => {
        const page = expectJson(await http.get(`/projects/${projectId}/tenants?limit=50`, token), 200, "tenants first page");
        const items = (page["items"] as unknown[]) ?? [];
        if (typeof page["nextCursor"] === "string" && page["nextCursor"].length > 0) {
          firstPageCursor = page["nextCursor"];
        }
        return items.length;
      }],
    ] as const) {
      httpStats[key] = await measureRepeated(config.warmup, config.samples, 1, fn);
      console.error(`[${label}] ${key}: p50=${httpStats[key]?.p50Ms}ms p95=${httpStats[key]?.p95Ms}ms`);
    }

    let deepCursor = firstPageCursor;
    for (let step = 0; step < 5 && deepCursor.length > 0; step++) {
      const next = expectJson(
        await http.get(`/projects/${projectId}/tenants?limit=50&cursor=${encodeURIComponent(deepCursor)}`, token),
        200,
        "advance cursor",
      );
      deepCursor = typeof next["nextCursor"] === "string" ? next["nextCursor"] : deepCursor;
    }

    httpStats["tenants_deep_cursor"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
      const page = expectJson(
        await http.get(`/projects/${projectId}/tenants?limit=50&cursor=${encodeURIComponent(deepCursor)}`, token),
        200,
        "tenants deep cursor",
      );
      return ((page["items"] as unknown[]) ?? []).length;
    });

    httpStats["tenants_deep_name_search"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
      const page = expectJson(
        await http.get(
          `/projects/${projectId}/tenants?search=${encodeURIComponent(seedTargets.deepNamePrefix)}&limit=50`,
          token,
        ),
        200,
        "tenants deep name search",
      );
      return ((page["items"] as unknown[]) ?? []).length;
    });
    console.error(`[${label}] tenants_deep_name_search: p50=${httpStats["tenants_deep_name_search"]?.p50Ms}ms p95=${httpStats["tenants_deep_name_search"]?.p95Ms}ms`);

    httpStats["tenants_deep_external_id_search"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
      const page = expectJson(
        await http.get(
          `/projects/${projectId}/tenants?search=${encodeURIComponent(seedTargets.deepExternalId)}&limit=50`,
          token,
        ),
        200,
        "tenants deep external_id search",
      );
      return ((page["items"] as unknown[]) ?? []).length;
    });
    console.error(`[${label}] tenants_deep_external_id_search: p50=${httpStats["tenants_deep_external_id_search"]?.p50Ms}ms p95=${httpStats["tenants_deep_external_id_search"]?.p95Ms}ms`);

    httpStats["directory_ordinary_first_page"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
      const page = expectJson(
        await http.get(`/projects/${projectId}/database-directory?limit=50`, token),
        200,
        "database-directory ordinary first page",
      );
      return ((page["items"] as unknown[]) ?? []).length;
    });
    console.error(`[${label}] directory_ordinary_first_page: p50=${httpStats["directory_ordinary_first_page"]?.p50Ms}ms p95=${httpStats["directory_ordinary_first_page"]?.p95Ms}ms`);

    httpStats["directory_tenant_scoped"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
      const page = expectJson(
        await http.get(
          `/projects/${projectId}/database-directory?tenantId=${encodeURIComponent(seedTargets.deepTenantId)}&limit=50`,
          token,
        ),
        200,
        "database-directory tenant scoped",
      );
      return ((page["items"] as unknown[]) ?? []).length;
    });

    httpStats["directory_exact_handle_selection"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
      const page = expectJson(
        await http.get(
          `/projects/${projectId}/database-directory?search=${encodeURIComponent(seedTargets.deepTenantDbHandle)}&limit=50`,
          token,
        ),
        200,
        "database-directory exact handle selection",
      );
      return ((page["items"] as unknown[]) ?? []).length;
    });

    httpStats["selection_search_then_tenant_dbs"] = await measureRepeated(config.warmup, config.samples, 2, async () => {
      const tPage = expectJson(
        await http.get(
          `/projects/${projectId}/tenants?search=${encodeURIComponent(seedTargets.deepExternalId)}&limit=50`,
          token,
        ),
        200,
        "selection step 1 search tenant",
      );
      const tItems = (tPage["items"] as JsonObject[]) ?? [];
      const chosenId = String(tItems[0]?.["id"] ?? seedTargets.deepTenantId);
      const dPage = expectJson(
        await http.get(
          `/projects/${projectId}/database-directory?tenantId=${encodeURIComponent(chosenId)}&limit=50`,
          token,
        ),
        200,
        "selection step 2 list tenant dbs",
      );
      return ((dPage["items"] as unknown[]) ?? []).length;
    });

    httpStats["selection_saved_views_and_prefs"] = await measureRepeated(config.warmup, config.samples, 2, async () => {
      const views = expectJson(await http.get(`/projects/${projectId}/dashboard/views`, token), 200, "list views");
      expectJson(await http.get(`/projects/${projectId}/dashboard/preferences`, token), 200, "get preferences");
      return ((views["items"] as unknown[]) ?? []).length;
    });

    const processAfterQueries = await server.captureSnapshot();
    const beforeSet = new Set(processBeforeQueries.openDbFiles);
    const newlyOpenedFiles = processAfterQueries.openDbFiles.filter((file) => !beforeSet.has(file));
    const coldOpensDetected = Math.max(
      0,
      processAfterQueries.engineOpenDatabases - processBeforeQueries.engineOpenDatabases,
      processAfterQueries.diskDbFileCount - processBeforeQueries.diskDbFileCount,
      newlyOpenedFiles.length,
    );
    const coldOpenAudit: ColdOpenAudit = {
      beforeEngineOpen: processBeforeQueries.engineOpenDatabases,
      afterEngineOpen: processAfterQueries.engineOpenDatabases,
      beforeOpenDbFds: processBeforeQueries.openDbFdCount,
      afterOpenDbFds: processAfterQueries.openDbFdCount,
      beforeDiskDbFiles: processBeforeQueries.diskDbFileCount,
      afterDiskDbFiles: processAfterQueries.diskDbFileCount,
      coldOpensDetected,
      newlyOpenedFiles,
    };

    const signupBurst = await runSignupBurst(server, projectId, token, config.burstCount, config.burstConcurrency);
    console.error(`[${label}] signup-burst: ${signupBurst.succeeded}/${signupBurst.requested} total=${signupBurst.totalMs}ms p95=${signupBurst.latency.p95Ms}ms`);
    const schemaRollout = await runInterruptedSchemaRollout(
      server,
      projectId,
      token,
      templateName,
      [hotDbA, hotDbB, hotDbC, rolloutPendingDb],
      [coldDbEvicted, rolloutPendingDb],
    );
    console.error(`[${label}] schema-rollout: previewColdOpens=${schemaRollout.previewColdOpens} clean=${schemaRollout.interruptedResumedCleanly}`);
    const singleDbRestore = await runSingleDbRestore(server, projectId, token, hotDbA, hotDbB, siblingColdDb);
    console.error(`[${label}] single-db-restore: restore=${singleDbRestore.restoreDurationMs}ms rewound=${singleDbRestore.targetRewound}`);

    return {
      label,
      tenantCount,
      dbsPerTenant: config.dbsPerTenant,
      totalTenantDbs: tenantCount * config.dbsPerTenant,
      ordinaryDbs: config.ordinaryDbs,
      coldResidencyRows: seedTargets.seededResidencyCount,
      analyticsHourRows: seedTargets.seededAnalyticsRows,
      seedDurationMs: seedTargets.durationMs,
      freshBootMs,
      seededStartupMs,
      stores,
      processBeforeQueries,
      processAfterQueries,
      coldOpenAudit,
      http: httpStats,
      signupBurst,
      schemaRollout,
      singleDbRestore,
      queryPlans,
    };
  } finally {
    await server.stop();
    fs.rmSync(rootDir, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runSignupBurst(
  server: BenchServer,
  projectId: string,
  token: string,
  burstCount: number,
  concurrency: number,
): Promise<SignupBurstReport> {
  const times: number[] = [];
  let succeeded = 0;
  let failed = 0;
  let nextIdx = 0;
  const startedAt = performance.now();

  const worker = async (): Promise<void> => {
    while (true) {
      const idx = nextIdx++;
      if (idx >= burstCount) {
        return;
      }
      const t0 = performance.now();
      const reply = await server.http.post(
        `/projects/${projectId}/tenants`,
        {
          type: "org",
          externalId: `burst_${String(idx).padStart(5, "0")}_${randomBytes(3).toString("hex")}`,
          displayName: `Burst Tenant ${idx}`,
          attributes: { tier: "burst" },
        },
        token,
      );
      times.push(performance.now() - t0);
      if (reply.status === 200) {
        succeeded++;
      } else {
        failed++;
      }
    }
  };

  await Promise.all(Array.from({ length: Math.min(concurrency, burstCount) }, () => worker()));
  const totalMs = roundMs(performance.now() - startedAt);
  const throughputPerSec = totalMs > 0 ? roundMs((succeeded / totalMs) * 1000) : 0;
  return {
    requested: burstCount,
    concurrency,
    succeeded,
    failed,
    totalMs,
    throughputPerSec,
    latency: computeLatencyStats(times, 1, 1),
  };
}

async function runInterruptedSchemaRollout(
  server: BenchServer,
  projectId: string,
  token: string,
  templateName: string,
  targets: readonly string[],
  coldOrPendingDbs: readonly string[],
): Promise<SchemaRolloutReport> {
  expectJson(
    await server.http.post(
      `/projects/${projectId}/schema-templates`,
      {
        name: templateName,
        version: 2,
        collections: [
          {
            name: "items",
            mode: "Schema",
            fields: [
              { name: "title", type: "Text", required: true },
              { name: "seq", type: "Whole", required: true },
              { name: "tag", type: "Text", required: false },
            ],
            indexes: [{ name: "items_tag", fields: ["tag"] }],
          },
        ],
      },
      token,
    ),
    200,
    "publish schema template v2",
  );

  const beforePreview = await server.captureSnapshot();
  const preview = expectJson(
    await server.http.post(
      `/projects/${projectId}/schema-rollouts`,
      { template: templateName, version: 2, databases: targets, preview: true },
      token,
    ),
    200,
    "schema rollout preview",
  );
  const afterPreview = await server.captureSnapshot();
  const coldOpenedDuringPreview = coldOrPendingDbs.filter((db) =>
    afterPreview.openDbFiles.some((file) => file.includes(db)),
  );
  const previewColdOpens = Math.max(
    coldOpenedDuringPreview.length,
    afterPreview.diskDbFileCount - beforePreview.diskDbFileCount,
  );
  const previewStates: Record<string, number> = {};
  for (const item of (preview["items"] as JsonObject[]) ?? []) {
    const state = String(item["state"] ?? "unknown");
    previewStates[state] = (previewStates[state] ?? 0) + 1;
  }

  const partialBatch = targets.slice(0, 2);
  const t1 = performance.now();
  const batch1 = expectJson(
    await server.http.post(
      `/projects/${projectId}/schema-rollouts`,
      { template: templateName, version: 2, databases: partialBatch, preview: false },
      token,
    ),
    200,
    "schema rollout partial batch 1",
  );
  const batch1DurationMs = roundMs(performance.now() - t1);
  const batch1Applied = ((batch1["items"] as JsonObject[]) ?? []).filter(
    (item) => item["state"] === "applied" || item["state"] === "current",
  ).length;

  await server.stop();
  await server.startAndWaitReady();

  const t2 = performance.now();
  const retry = expectJson(
    await server.http.post(
      `/projects/${projectId}/schema-rollouts`,
      { template: templateName, version: 2, databases: targets, preview: false },
      token,
    ),
    200,
    "schema rollout retry after interruption",
  );
  const retryDurationMs = roundMs(performance.now() - t2);
  const retryItems = (retry["items"] as JsonObject[]) ?? [];
  const retrySkippedAlreadyApplied = retryItems
    .slice(0, 2)
    .filter((item) => item["state"] === "applied" || item["state"] === "current").length;
  const retryNewlyApplied = retryItems
    .slice(2, 3)
    .filter((item) => item["state"] === "applied" || item["state"] === "current").length;
  const retryPendingCold = retryItems.slice(3).filter((item) => item["state"] === "pending").length;

  return {
    previewColdOpens,
    previewStates,
    batch1Applied,
    batch1DurationMs,
    retrySkippedAlreadyApplied,
    retryNewlyApplied,
    retryPendingCold,
    retryDurationMs,
    interruptedResumedCleanly: retrySkippedAlreadyApplied === 2 && retryNewlyApplied === 1 && retryPendingCold === 1,
  };
}

async function runSingleDbRestore(
  server: BenchServer,
  projectId: string,
  token: string,
  targetDb: string,
  siblingHotDb: string,
  siblingColdDb: string,
): Promise<SingleDbRestoreReport> {
  const tBackup = performance.now();
  const backup = expectJson(
    await server.http.post(`/projects/${projectId}/databases/${targetDb}/backups`, { label: "scale-single-restore" }, token),
    201,
    "create backup",
  );
  const backupDurationMs = roundMs(performance.now() - tBackup);
  const backupId = String(backup["id"] ?? "");

  const writeStarted = performance.now();
  expectJson(
    await server.http.post(
      `/projects/${projectId}/databases/${targetDb}/collections/items/documents`,
      { id: "doc_after_backup", title: "should_rewind", seq: 99 },
      token,
      undefined,
      10_000,
    ),
    201,
    "mutate targetDb after backup",
  );
  expectJson(
    await server.http.post(
      `/projects/${projectId}/databases/${siblingHotDb}/collections/items/documents`,
      { id: "doc_sibling_keep", title: "must_stay", seq: 42 },
      token,
      undefined,
      10_000,
    ),
    201,
    "mutate siblingHotDb",
  );
  const postBackupWritesMs = roundMs(performance.now() - writeStarted);

  const tRestore = performance.now();
  const restored = expectJson(
    await server.http.post(`/projects/${projectId}/databases/${targetDb}/backups/${backupId}/restore`, {}, token),
    200,
    "restore targetDb",
  );
  const restoreDurationMs = roundMs(performance.now() - tRestore);
  const restoreEpoch = Number(restored["restoreEpoch"] ?? 0);

  const rewoundProbe = await server.http.get(
    `/projects/${projectId}/databases/${targetDb}/collections/items/documents/doc_after_backup`,
    token,
  );
  const siblingProbe = await server.http.get(
    `/projects/${projectId}/databases/${siblingHotDb}/collections/items/documents/doc_sibling_keep`,
    token,
  );
  const afterSnap = await server.captureSnapshot();
  const coldSiblingFile = afterSnap.openDbFiles.some((file) => file.includes(siblingColdDb));

  return {
    backupId,
    backupDurationMs,
    restoreDurationMs,
    restoreEpoch,
    targetRewound: rewoundProbe.status === 404,
    siblingUntouched: siblingProbe.status === 200,
    siblingColdOpens: coldSiblingFile ? 1 : 0,
    postBackupWritesMs,
  };
}
