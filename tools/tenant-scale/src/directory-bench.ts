import {
  asNullableNumber,
  asNullableString,
  asObject,
  asObjectArray,
  entryDbNames,
  hasOverlap,
  readCapacity,
  validateCrossTenantEntries,
  validateEntrySummary,
  validateResolveBatch,
  validateTenantItems,
  type CrossTenantFilterExpectation,
} from "./directory-verify.ts";
import type { SeedTargets } from "./seeder.ts";
import { BenchHttp, computeLatencyStats, expectJson } from "./server.ts";
import type {
  BenchConfig,
  DatabaseCapacitySnapshot,
  DirectoryScaleVerification,
  JsonObject,
  LatencyStats,
} from "./types.ts";

export type DirectoryBenchInput = {
  readonly http: BenchHttp;
  readonly token: string;
  readonly label: string;
  readonly projectId: string;
  readonly config: BenchConfig;
  readonly tenantCount: number;
  readonly seedTargets: SeedTargets;
  readonly secondaryTemplateName: string;
  readonly secondaryTemplateVersion: number;
  readonly hotDbA: string;
  readonly coldDbEvicted: string;
  readonly rolloutPendingDb: string;
  readonly ordinaryDbName: string;
};

export type DirectoryBenchOutput = {
  readonly http: Readonly<Record<string, LatencyStats>>;
  readonly verification: DirectoryScaleVerification;
};

export async function measureRepeated(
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

export async function runDirectoryAndCountBenchmarks(input: DirectoryBenchInput): Promise<DirectoryBenchOutput> {
  const { http, token, label, projectId, config, tenantCount, seedTargets } = input;
  const httpStats: Record<string, LatencyStats> = {};

  const expectedStandard = config.ordinaryDbs;
  const expectedTenant = tenantCount * config.dbsPerTenant;
  const expectedPeople = seedTargets.seededPersonTenantCount;
  const expectedPersonal = seedTargets.seededPersonDbCount;
  const capacityExpected: DatabaseCapacitySnapshot = {
    used: expectedStandard + expectedTenant,
    limit: null,
    standard: expectedStandard,
    tenant: expectedTenant,
    people: expectedPeople,
    personal: expectedPersonal,
  };

  let capacityObserved: DatabaseCapacitySnapshot = {
    used: null,
    limit: null,
    standard: null,
    tenant: null,
    people: null,
    personal: null,
  };
  httpStats["dashboard_database_capacity"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
    const cap = expectJson(
      await http.get(`/projects/${projectId}/dashboard/database-capacity`, token),
      200,
      "dashboard database-capacity",
    );
    capacityObserved = readCapacity(cap);
    return 1;
  });
  console.error(
    `[${label}] dashboard_database_capacity: p50=${httpStats["dashboard_database_capacity"]?.p50Ms}ms p95=${httpStats["dashboard_database_capacity"]?.p95Ms}ms`,
  );

  const capacityCountsMatched =
    capacityObserved.used === capacityExpected.used &&
    capacityObserved.limit === capacityExpected.limit &&
    capacityObserved.standard === capacityExpected.standard &&
    capacityObserved.tenant === capacityExpected.tenant &&
    capacityObserved.people === capacityExpected.people &&
    capacityObserved.personal === capacityExpected.personal;

  let pagedTenantsChecked = 0;
  let pagedTenantsHaveCountsAndNames = true;
  let firstPageCursor = "";
  let firstTenantIds: string[] = [];

  httpStats["tenants_first_page"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
    const page = expectJson(await http.get(`/projects/${projectId}/tenants?limit=50`, token), 200, "tenants first page");
    const items = asObjectArray(page["items"]);
    if (typeof page["nextCursor"] === "string" && page["nextCursor"].length > 0) {
      firstPageCursor = page["nextCursor"];
    }
    firstTenantIds = items.map((item) => String(item["id"] ?? ""));
    if (!validateTenantItems(items, config.dbsPerTenant)) {
      pagedTenantsHaveCountsAndNames = false;
    }
    return items.length;
  });
  pagedTenantsChecked += firstTenantIds.length;
  console.error(
    `[${label}] tenants_first_page: p50=${httpStats["tenants_first_page"]?.p50Ms}ms p95=${httpStats["tenants_first_page"]?.p95Ms}ms`,
  );

  let deepCursor = firstPageCursor;
  let deepBenchCursor = firstPageCursor;
  let prevTenantIds = firstTenantIds;
  for (let step = 0; step < 5 && deepCursor.length > 0; step++) {
    const next = expectJson(
      await http.get(`/projects/${projectId}/tenants?limit=50&cursor=${encodeURIComponent(deepCursor)}`, token),
      200,
      "advance tenant cursor",
    );
    const items = asObjectArray(next["items"]);
    const ids = items.map((item) => String(item["id"] ?? ""));
    if (items.length === 0 || hasOverlap(prevTenantIds, ids) || !validateTenantItems(items, config.dbsPerTenant)) {
      pagedTenantsHaveCountsAndNames = false;
    }
    pagedTenantsChecked += items.length;
    prevTenantIds = ids;
    const nextCursor = typeof next["nextCursor"] === "string" && next["nextCursor"].length > 0 ? next["nextCursor"] : "";
    if (nextCursor.length === 0) {
      break;
    }
    deepCursor = nextCursor;
    deepBenchCursor = nextCursor;
  }

  if (deepBenchCursor.length > 0) {
    httpStats["tenants_deep_cursor"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
      const page = expectJson(
        await http.get(`/projects/${projectId}/tenants?limit=50&cursor=${encodeURIComponent(deepBenchCursor)}`, token),
        200,
        "tenants deep cursor",
      );
      const items = asObjectArray(page["items"]);
      if (!validateTenantItems(items, config.dbsPerTenant)) {
        pagedTenantsHaveCountsAndNames = false;
      }
      return items.length;
    });
  }

  const expectedPersonPageSize = Math.min(50, expectedPeople);
  let personRowsChecked = 0;
  httpStats["tenants_type_person_page"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
    const page = expectJson(
      await http.get(`/projects/${projectId}/tenants?type=person&limit=50`, token),
      200,
      "tenants type=person page",
    );
    const items = asObjectArray(page["items"]);
    if (items.length !== expectedPersonPageSize || !validateTenantItems(items, config.dbsPerTenant, "person")) {
      pagedTenantsHaveCountsAndNames = false;
    }
    personRowsChecked = items.length;
    return items.length;
  });
  pagedTenantsChecked += personRowsChecked;
  console.error(
    `[${label}] tenants_type_person_page: p50=${httpStats["tenants_type_person_page"]?.p50Ms}ms p95=${httpStats["tenants_type_person_page"]?.p95Ms}ms`,
  );

  httpStats["tenants_deep_name_search"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
    const page = expectJson(
      await http.get(
        `/projects/${projectId}/tenants?search=${encodeURIComponent(seedTargets.deepNamePrefix)}&limit=50`,
        token,
      ),
      200,
      "tenants deep name search",
    );
    const items = asObjectArray(page["items"]);
    if (items.length === 0 || !validateTenantItems(items, config.dbsPerTenant)) {
      pagedTenantsHaveCountsAndNames = false;
    }
    return items.length;
  });
  console.error(
    `[${label}] tenants_deep_name_search: p50=${httpStats["tenants_deep_name_search"]?.p50Ms}ms p95=${httpStats["tenants_deep_name_search"]?.p95Ms}ms`,
  );

  httpStats["tenants_deep_external_id_search"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
    const page = expectJson(
      await http.get(
        `/projects/${projectId}/tenants?search=${encodeURIComponent(seedTargets.deepExternalId)}&limit=50`,
        token,
      ),
      200,
      "tenants deep external_id search",
    );
    const items = asObjectArray(page["items"]);
    if (items.length === 0 || !validateTenantItems(items, config.dbsPerTenant)) {
      pagedTenantsHaveCountsAndNames = false;
    }
    return items.length;
  });
  console.error(
    `[${label}] tenants_deep_external_id_search: p50=${httpStats["tenants_deep_external_id_search"]?.p50Ms}ms p95=${httpStats["tenants_deep_external_id_search"]?.p95Ms}ms`,
  );

  let tenantIdSearchMatched = false;
  httpStats["tenants_deep_tenant_id_search"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
    const page = expectJson(
      await http.get(
        `/projects/${projectId}/tenants?search=${encodeURIComponent(seedTargets.deepTenantId)}&limit=50`,
        token,
      ),
      200,
      "tenants deep tenant_id search",
    );
    const items = asObjectArray(page["items"]);
    const hit = items.find((item) => item["id"] === seedTargets.deepTenantId);
    tenantIdSearchMatched =
      hit !== undefined &&
      hit["displayName"] === seedTargets.deepDisplayName &&
      asNullableNumber(hit["databaseCount"]) === config.dbsPerTenant;
    return items.length;
  });
  console.error(
    `[${label}] tenants_deep_tenant_id_search: p50=${httpStats["tenants_deep_tenant_id_search"]?.p50Ms}ms p95=${httpStats["tenants_deep_tenant_id_search"]?.p95Ms}ms`,
  );

  let summariesAndStorageStatesValid = true;
  let crossTenantRowsChecked = 0;
  let crossTenantFiltersMatched = true;
  let crossTenantEntriesHaveHumanNames = true;

  httpStats["directory_ordinary_first_page"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
    const page = expectJson(
      await http.get(`/projects/${projectId}/database-directory?limit=50`, token),
      200,
      "database-directory ordinary first page",
    );
    const items = asObjectArray(page["items"]);
    let withTraffic = 0;
    for (const entry of items) {
      const db = asObject(entry["database"]);
      if (db === null || db["tenant"] != null || !validateEntrySummary(entry, false)) {
        summariesAndStorageStatesValid = false;
      }
      if ((asNullableNumber(entry["requests"]) ?? 0) > 0) {
        withTraffic++;
      }
    }
    if (items.length > 0 && withTraffic === 0) {
      summariesAndStorageStatesValid = false;
    }
    return items.length;
  });
  console.error(
    `[${label}] directory_ordinary_first_page: p50=${httpStats["directory_ordinary_first_page"]?.p50Ms}ms p95=${httpStats["directory_ordinary_first_page"]?.p95Ms}ms`,
  );

  httpStats["directory_tenant_scoped"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
    const page = expectJson(
      await http.get(
        `/projects/${projectId}/database-directory?tenantId=${encodeURIComponent(seedTargets.deepTenantId)}&limit=50`,
        token,
      ),
      200,
      "database-directory tenant scoped",
    );
    const items = asObjectArray(page["items"]);
    for (const entry of items) {
      if (
        entry["tenantDisplayName"] !== seedTargets.deepDisplayName ||
        entry["tenantType"] !== seedTargets.deepTenantType
      ) {
        crossTenantEntriesHaveHumanNames = false;
      }
      if (!validateEntrySummary(entry, true)) {
        summariesAndStorageStatesValid = false;
      }
    }
    return items.length;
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
    const items = asObjectArray(page["items"]);
    const first = items[0];
    if (
      items.length !== 1 ||
      first === undefined ||
      first["tenantDisplayName"] !== seedTargets.deepDisplayName ||
      first["tenantType"] !== seedTargets.deepTenantType
    ) {
      crossTenantEntriesHaveHumanNames = false;
    }
    if (first !== undefined && (!validateEntrySummary(first, true) || (asNullableNumber(first["requests"]) ?? 0) <= 0)) {
      summariesAndStorageStatesValid = false;
    }
    return items.length;
  });

  let crossTenantFirstCursor = "";
  let crossTenantFirstNames: string[] = [];
  httpStats["directory_cross_tenant_first_page"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
    const page = expectJson(
      await http.get(`/projects/${projectId}/database-directory?acrossTenants=true&limit=50`, token),
      200,
      "database-directory cross-tenant first page",
    );
    const items = asObjectArray(page["items"]);
    if (typeof page["nextCursor"] === "string" && page["nextCursor"].length > 0) {
      crossTenantFirstCursor = page["nextCursor"];
    }
    crossTenantFirstNames = entryDbNames(items);
    const check = validateCrossTenantEntries(items, {});
    if (!check.filtersOk) {
      crossTenantFiltersMatched = false;
    }
    if (!check.namesOk) {
      crossTenantEntriesHaveHumanNames = false;
    }
    if (!check.summariesOk) {
      summariesAndStorageStatesValid = false;
    }
    return items.length;
  });
  crossTenantRowsChecked += crossTenantFirstNames.length;
  console.error(
    `[${label}] directory_cross_tenant_first_page: p50=${httpStats["directory_cross_tenant_first_page"]?.p50Ms}ms p95=${httpStats["directory_cross_tenant_first_page"]?.p95Ms}ms`,
  );

  let crossTenantDeepCursor = crossTenantFirstCursor;
  let crossTenantBenchCursor = crossTenantFirstCursor;
  let prevCrossNames = crossTenantFirstNames;
  for (let step = 0; step < 5 && crossTenantDeepCursor.length > 0; step++) {
    const next = expectJson(
      await http.get(
        `/projects/${projectId}/database-directory?acrossTenants=true&limit=50&cursor=${encodeURIComponent(crossTenantDeepCursor)}`,
        token,
      ),
      200,
      "advance cross-tenant directory cursor",
    );
    const items = asObjectArray(next["items"]);
    const names = entryDbNames(items);
    const check = validateCrossTenantEntries(items, {});
    if (items.length === 0 || hasOverlap(prevCrossNames, names) || !check.filtersOk) {
      crossTenantFiltersMatched = false;
    }
    if (!check.namesOk) {
      crossTenantEntriesHaveHumanNames = false;
    }
    if (!check.summariesOk) {
      summariesAndStorageStatesValid = false;
    }
    crossTenantRowsChecked += items.length;
    prevCrossNames = names;
    const nextCursor = typeof next["nextCursor"] === "string" && next["nextCursor"].length > 0 ? next["nextCursor"] : "";
    if (nextCursor.length === 0) {
      break;
    }
    crossTenantDeepCursor = nextCursor;
    crossTenantBenchCursor = nextCursor;
  }

  if (crossTenantBenchCursor.length > 0) {
    httpStats["directory_cross_tenant_deep_cursor"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
      const page = expectJson(
        await http.get(
          `/projects/${projectId}/database-directory?acrossTenants=true&limit=50&cursor=${encodeURIComponent(crossTenantBenchCursor)}`,
          token,
        ),
        200,
        "database-directory cross-tenant deep cursor",
      );
      const items = asObjectArray(page["items"]);
      const check = validateCrossTenantEntries(items, {});
      if (!check.filtersOk) {
        crossTenantFiltersMatched = false;
      }
      if (!check.namesOk) {
        crossTenantEntriesHaveHumanNames = false;
      }
      if (!check.summariesOk) {
        summariesAndStorageStatesValid = false;
      }
      return items.length;
    });
    console.error(
      `[${label}] directory_cross_tenant_deep_cursor: p50=${httpStats["directory_cross_tenant_deep_cursor"]?.p50Ms}ms p95=${httpStats["directory_cross_tenant_deep_cursor"]?.p95Ms}ms`,
    );
  }

  const runFilteredCrossTenant = async (
    key: string,
    queryString: string,
    expectedMinRows: number,
    filters: CrossTenantFilterExpectation,
    verifyNextPage = false,
  ): Promise<void> => {
    let lastPageItems: readonly JsonObject[] = [];
    let lastNextCursor: string | null = null;
    httpStats[key] = await measureRepeated(config.warmup, config.samples, 1, async () => {
      const page = expectJson(
        await http.get(`/projects/${projectId}/database-directory?${queryString}`, token),
        200,
        key,
      );
      const items = asObjectArray(page["items"]);
      lastPageItems = items;
      lastNextCursor = asNullableString(page["nextCursor"]);
      const check = validateCrossTenantEntries(items, filters);
      if (items.length < expectedMinRows || !check.filtersOk) {
        crossTenantFiltersMatched = false;
      }
      if (!check.namesOk) {
        crossTenantEntriesHaveHumanNames = false;
      }
      if (!check.summariesOk) {
        summariesAndStorageStatesValid = false;
      }
      return items.length;
    });
    crossTenantRowsChecked += lastPageItems.length;
    if (verifyNextPage && lastNextCursor !== null) {
      const page2 = expectJson(
        await http.get(
          `/projects/${projectId}/database-directory?${queryString}&cursor=${encodeURIComponent(lastNextCursor)}`,
          token,
        ),
        200,
        `${key} page 2`,
      );
      const items2 = asObjectArray(page2["items"]);
      const check2 = validateCrossTenantEntries(items2, filters);
      if (
        items2.length === 0 ||
        hasOverlap(entryDbNames(lastPageItems), entryDbNames(items2)) ||
        !check2.filtersOk
      ) {
        crossTenantFiltersMatched = false;
      }
      if (!check2.namesOk) {
        crossTenantEntriesHaveHumanNames = false;
      }
      if (!check2.summariesOk) {
        summariesAndStorageStatesValid = false;
      }
      crossTenantRowsChecked += items2.length;
    }
    console.error(`[${label}] ${key}: p50=${httpStats[key]?.p50Ms}ms p95=${httpStats[key]?.p95Ms}ms`);
  };

  await runFilteredCrossTenant(
    "directory_cross_tenant_env_service",
    "acrossTenants=true&environment=production&service=core&limit=50",
    Math.min(50, tenantCount),
    { environment: "production", service: "core" },
  );

  await runFilteredCrossTenant(
    "directory_cross_tenant_template_version",
    `acrossTenants=true&template=${encodeURIComponent(input.secondaryTemplateName)}&version=${input.secondaryTemplateVersion}&limit=50`,
    Math.min(50, seedTargets.seededSecondaryTemplateDbCount),
    { template: input.secondaryTemplateName, version: input.secondaryTemplateVersion },
  );

  await runFilteredCrossTenant(
    "directory_cross_tenant_state",
    "acrossTenants=true&state=ready&limit=50",
    Math.min(50, Math.floor(seedTargets.seededTenantCount / 3)),
    { state: "ready" },
  );

  const namePrefix = config.dbsPerTenant >= 2 ? "ana" : "ap";
  await runFilteredCrossTenant(
    "directory_cross_tenant_name_prefix",
    `acrossTenants=true&search=${encodeURIComponent(namePrefix)}&limit=50`,
    Math.min(50, tenantCount),
    { namePrefix },
  );

  await runFilteredCrossTenant(
    "directory_cross_tenant_combined_filters",
    `acrossTenants=true&environment=production&service=core&template=${encodeURIComponent(input.secondaryTemplateName)}&version=${input.secondaryTemplateVersion}&state=ready&search=ap&limit=50`,
    Math.min(50, seedTargets.seededCombinedFilterDbCount),
    {
      environment: "production",
      service: "core",
      template: input.secondaryTemplateName,
      version: input.secondaryTemplateVersion,
      state: "ready",
      namePrefix: "ap",
    },
    true,
  );

  const conflictReply = await http.get(
    `/projects/${projectId}/database-directory?acrossTenants=true&tenantId=${encodeURIComponent(seedTargets.deepTenantId)}&limit=50`,
    token,
  );
  const acrossTenantsWithTenantIdRejected = conflictReply.status === 400;

  const resolveSet = new Set<string>([
    input.hotDbA,
    input.coldDbEvicted,
    input.rolloutPendingDb,
    seedTargets.sampleColdDbHandle,
    seedTargets.deepTenantDbHandle,
    input.ordinaryDbName,
    ...seedTargets.sampleResolveHandles,
  ]);
  const resolveHandles = [...resolveSet].filter((name) => name.length > 0).slice(0, 32);

  let resolveBatchMatched = true;
  httpStats["directory_resolve_batch"] = await measureRepeated(config.warmup, config.samples, 1, async () => {
    const page = expectJson(
      await http.post(`/projects/${projectId}/database-directory/resolve`, { names: resolveHandles }, token),
      200,
      "database-directory resolve batch",
    );
    const items = asObjectArray(page["items"]);
    const checked = validateResolveBatch({
      items,
      expectedCount: resolveHandles.length,
      hotDbA: input.hotDbA,
      coldDbEvicted: input.coldDbEvicted,
      rolloutPendingDb: input.rolloutPendingDb,
      sampleColdDbHandle: seedTargets.sampleColdDbHandle,
      ordinaryDbName: input.ordinaryDbName,
      sampleResolveMap: seedTargets.sampleResolveMap,
    });
    if (!checked.matched) {
      resolveBatchMatched = false;
    }
    if (!checked.namesOk) {
      crossTenantEntriesHaveHumanNames = false;
    }
    if (!checked.summariesOk) {
      summariesAndStorageStatesValid = false;
    }
    return items.length;
  });
  console.error(
    `[${label}] directory_resolve_batch: p50=${httpStats["directory_resolve_batch"]?.p50Ms}ms p95=${httpStats["directory_resolve_batch"]?.p95Ms}ms`,
  );

  httpStats["selection_search_then_tenant_dbs"] = await measureRepeated(config.warmup, config.samples, 2, async () => {
    const tPage = expectJson(
      await http.get(
        `/projects/${projectId}/tenants?search=${encodeURIComponent(seedTargets.deepExternalId)}&limit=50`,
        token,
      ),
      200,
      "selection step 1 search tenant",
    );
    const tItems = asObjectArray(tPage["items"]);
    const chosenId = String(tItems[0]?.["id"] ?? seedTargets.deepTenantId);
    const dPage = expectJson(
      await http.get(
        `/projects/${projectId}/database-directory?tenantId=${encodeURIComponent(chosenId)}&limit=50`,
        token,
      ),
      200,
      "selection step 2 list tenant dbs",
    );
    return asObjectArray(dPage["items"]).length;
  });

  httpStats["selection_saved_views_and_prefs"] = await measureRepeated(config.warmup, config.samples, 2, async () => {
    const views = expectJson(await http.get(`/projects/${projectId}/dashboard/views`, token), 200, "list views");
    expectJson(await http.get(`/projects/${projectId}/dashboard/preferences`, token), 200, "get preferences");
    return asObjectArray(views["items"]).length;
  });

  const allPassed =
    capacityCountsMatched &&
    pagedTenantsHaveCountsAndNames &&
    tenantIdSearchMatched &&
    crossTenantFiltersMatched &&
    crossTenantEntriesHaveHumanNames &&
    summariesAndStorageStatesValid &&
    resolveBatchMatched &&
    acrossTenantsWithTenantIdRejected;

  return {
    http: httpStats,
    verification: {
      capacityExpected,
      capacityObserved,
      capacityCountsMatched,
      pagedTenantsChecked,
      pagedTenantsHaveCountsAndNames,
      tenantIdSearchMatched,
      crossTenantRowsChecked,
      crossTenantFiltersMatched,
      crossTenantEntriesHaveHumanNames,
      summariesAndStorageStatesValid,
      resolveBatchCount: resolveHandles.length,
      resolveBatchMatched,
      acrossTenantsWithTenantIdRejected,
      allPassed,
    },
  };
}
