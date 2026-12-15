import type { SampleResolveMeta } from "./seeder.ts";
import type { DatabaseCapacitySnapshot, JsonObject } from "./types.ts";

const VALID_STORAGE_STATES = new Set(["measured", "remote", "unavailable", "empty"]);
const VALID_TENANT_TYPES = new Set(["org", "person"]);

export type CrossTenantFilterExpectation = {
  readonly environment?: string;
  readonly service?: string;
  readonly template?: string;
  readonly version?: number;
  readonly state?: string;
  readonly namePrefix?: string;
};

export type ResolveCheckInput = {
  readonly items: readonly JsonObject[];
  readonly expectedCount: number;
  readonly hotDbA: string;
  readonly coldDbEvicted: string;
  readonly rolloutPendingDb: string;
  readonly sampleColdDbHandle: string;
  readonly ordinaryDbName: string;
  readonly sampleResolveMap: Readonly<Record<string, SampleResolveMeta>>;
};

export function asNullableNumber(value: unknown): number | null {
  return typeof value === "number" && Number.isFinite(value) ? value : null;
}

export function asNullableString(value: unknown): string | null {
  return typeof value === "string" && value.length > 0 ? value : null;
}

export function asObject(value: unknown): JsonObject | null {
  return typeof value === "object" && value !== null && !Array.isArray(value) ? (value as JsonObject) : null;
}

export function asObjectArray(value: unknown): readonly JsonObject[] {
  if (!Array.isArray(value)) {
    return [];
  }
  const result: JsonObject[] = [];
  for (const item of value) {
    const obj = asObject(item);
    if (obj !== null) {
      result.push(obj);
    }
  }
  return result;
}

export function readCapacity(json: JsonObject): DatabaseCapacitySnapshot {
  return {
    used: asNullableNumber(json["used"]),
    limit: asNullableNumber(json["limit"]),
    standard: asNullableNumber(json["standard"]),
    tenant: asNullableNumber(json["tenant"]),
    people: asNullableNumber(json["people"]),
    personal: asNullableNumber(json["personal"]),
  };
}

export function validateTenantItems(
  items: readonly JsonObject[],
  expectedDbCount: number,
  expectedType?: string,
): boolean {
  for (const item of items) {
    const id = asNullableString(item["id"]);
    const displayName = asNullableString(item["displayName"]);
    const externalId = asNullableString(item["externalId"]);
    const type = asNullableString(item["type"]);
    const dbCount = asNullableNumber(item["databaseCount"]);
    if (
      id === null ||
      displayName === null ||
      displayName === id ||
      displayName === externalId ||
      type === null ||
      !VALID_TENANT_TYPES.has(type) ||
      dbCount !== expectedDbCount
    ) {
      return false;
    }
    if (expectedType !== undefined && type !== expectedType) {
      return false;
    }
  }
  return true;
}

export function validateEntrySummary(entry: JsonObject, requireStorageState: boolean): boolean {
  const storageBytes = asNullableNumber(entry["storageBytes"]);
  const storageState = asNullableString(entry["storageState"]);
  const requests = asNullableNumber(entry["requests"]);
  const errors = asNullableNumber(entry["errors"]);

  if (requireStorageState && (storageState === null || !VALID_STORAGE_STATES.has(storageState))) {
    return false;
  }
  if (storageState !== null && !VALID_STORAGE_STATES.has(storageState)) {
    return false;
  }
  if (storageState === "unavailable" && storageBytes !== null) {
    return false;
  }
  if (storageState === "remote" && storageBytes === 0) {
    return false;
  }
  if (storageBytes === 0 && storageState !== "empty" && storageState !== "measured") {
    return false;
  }
  if (storageBytes !== null && storageBytes < 0) {
    return false;
  }
  if (requests !== null && requests < 0) {
    return false;
  }
  if (errors !== null && errors < 0) {
    return false;
  }
  return true;
}

export function validateCrossTenantEntries(
  items: readonly JsonObject[],
  filters: CrossTenantFilterExpectation,
): { readonly filtersOk: boolean; readonly namesOk: boolean; readonly summariesOk: boolean } {
  let filtersOk = true;
  let namesOk = true;
  let summariesOk = true;

  for (const entry of items) {
    const db = asObject(entry["database"]);
    const tenant = db !== null ? asObject(db["tenant"]) : null;
    const dbName = db !== null ? asNullableString(db["name"]) : null;
    const tenantId = tenant !== null ? asNullableString(tenant["tenantId"]) : null;
    if (db === null || tenant === null || dbName === null || tenantId === null) {
      filtersOk = false;
      namesOk = false;
      continue;
    }

    const displayName = asNullableString(entry["tenantDisplayName"]);
    const tenantType = asNullableString(entry["tenantType"]);
    if (
      displayName === null ||
      displayName === tenantId ||
      displayName === dbName ||
      tenantType === null ||
      !VALID_TENANT_TYPES.has(tenantType)
    ) {
      namesOk = false;
    }

    if (!validateEntrySummary(entry, true)) {
      summariesOk = false;
    }

    if (filters.environment !== undefined && asNullableString(tenant["environment"]) !== filters.environment) {
      filtersOk = false;
    }
    if (filters.service !== undefined && asNullableString(tenant["service"]) !== filters.service) {
      filtersOk = false;
    }
    if (filters.template !== undefined && asNullableString(tenant["template"]) !== filters.template) {
      filtersOk = false;
    }
    if (filters.version !== undefined && asNullableNumber(tenant["version"]) !== filters.version) {
      filtersOk = false;
    }
    if (filters.state !== undefined && asNullableString(tenant["state"]) !== filters.state) {
      filtersOk = false;
    }
    if (filters.namePrefix !== undefined) {
      const logicalName = asNullableString(tenant["name"]);
      if (logicalName === null || !logicalName.startsWith(filters.namePrefix)) {
        filtersOk = false;
      }
    }
  }

  return { filtersOk, namesOk, summariesOk };
}

export function validateResolveBatch(
  input: ResolveCheckInput,
): { readonly matched: boolean; readonly namesOk: boolean; readonly summariesOk: boolean } {
  let matched = input.items.length === input.expectedCount;
  let namesOk = true;
  let summariesOk = true;

  const byName = new Map<string, JsonObject>();
  for (const entry of input.items) {
    const db = asObject(entry["database"]);
    const name = db !== null ? asNullableString(db["name"]) : null;
    if (name !== null) {
      byName.set(name, entry);
    }
    if (!validateEntrySummary(entry, true)) {
      summariesOk = false;
      matched = false;
    }
  }

  const hotEntry = byName.get(input.hotDbA);
  if (
    hotEntry === undefined ||
    hotEntry["tenantDisplayName"] !== "live_org_000" ||
    hotEntry["tenantType"] !== "org" ||
    hotEntry["tier"] !== "hot" ||
    hotEntry["storageState"] !== "measured" ||
    (asNullableNumber(hotEntry["storageBytes"]) ?? 0) <= 0 ||
    (asNullableNumber(hotEntry["requests"]) ?? 0) <= 0
  ) {
    matched = false;
    summariesOk = false;
  }

  const evictedEntry = byName.get(input.coldDbEvicted);
  const evictedState = evictedEntry !== undefined ? asNullableString(evictedEntry["storageState"]) : null;
  if (
    evictedEntry === undefined ||
    evictedEntry["tenantDisplayName"] !== "live_org_003" ||
    evictedEntry["tenantType"] !== "org" ||
    evictedEntry["tier"] !== "cold" ||
    (evictedState !== "measured" && evictedState !== "remote") ||
    (asNullableNumber(evictedEntry["storageBytes"]) ?? 0) <= 0 ||
    (asNullableNumber(evictedEntry["requests"]) ?? 0) <= 0
  ) {
    matched = false;
    summariesOk = false;
  }

  const pendingEntry = byName.get(input.rolloutPendingDb);
  const pendingState = pendingEntry !== undefined ? asNullableString(pendingEntry["storageState"]) : null;
  if (
    pendingEntry === undefined ||
    pendingEntry["tenantDisplayName"] !== "live_org_004" ||
    pendingEntry["tenantType"] !== "org" ||
    asNullableNumber(pendingEntry["storageBytes"]) !== null ||
    (pendingState !== "unavailable" && pendingState !== "empty")
  ) {
    matched = false;
    summariesOk = false;
  }

  const sampleColdEntry = byName.get(input.sampleColdDbHandle);
  const sampleColdMeta = input.sampleResolveMap[input.sampleColdDbHandle];
  const sampleColdState = sampleColdEntry !== undefined ? asNullableString(sampleColdEntry["storageState"]) : null;
  if (
    sampleColdEntry === undefined ||
    sampleColdMeta === undefined ||
    sampleColdEntry["tenantDisplayName"] !== sampleColdMeta.displayName ||
    sampleColdEntry["tenantType"] !== sampleColdMeta.tenantType ||
    sampleColdEntry["tier"] !== "cold" ||
    (sampleColdState !== "measured" && sampleColdState !== "remote") ||
    asNullableNumber(sampleColdEntry["storageBytes"]) !== 65536 ||
    (asNullableNumber(sampleColdEntry["requests"]) ?? 0) <= 0
  ) {
    matched = false;
    summariesOk = false;
  }

  const ordinaryEntry = byName.get(input.ordinaryDbName);
  if (
    ordinaryEntry === undefined ||
    asNullableString(ordinaryEntry["tenantDisplayName"]) !== null ||
    (asNullableNumber(ordinaryEntry["requests"]) ?? 0) <= 0
  ) {
    matched = false;
  }

  for (const [handle, meta] of Object.entries(input.sampleResolveMap)) {
    const entry = byName.get(handle);
    if (entry === undefined) {
      continue;
    }
    if (entry["tenantDisplayName"] !== meta.displayName || entry["tenantType"] !== meta.tenantType) {
      matched = false;
      namesOk = false;
    }
    if (!meta.hasColdResidency && asNullableNumber(entry["storageBytes"]) !== null) {
      matched = false;
      summariesOk = false;
    }
  }

  return { matched, namesOk, summariesOk };
}

export function entryDbNames(items: readonly JsonObject[]): string[] {
  const names: string[] = [];
  for (const item of items) {
    const db = asObject(item["database"]);
    const name = db !== null ? asNullableString(db["name"]) : null;
    if (name !== null) {
      names.push(name);
    }
  }
  return names;
}

export function hasOverlap(a: readonly string[], b: readonly string[]): boolean {
  const setA = new Set(a);
  return b.some((item) => setA.has(item));
}
