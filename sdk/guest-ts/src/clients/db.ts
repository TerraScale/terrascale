import { callHost, compactObject } from "../host.ts";
import type { HostError, Result } from "../result.ts";
import type { Doc, JsonObject } from "../types.ts";

export interface SortSpec {
  readonly field: string;
  readonly direction: "asc" | "desc";
}

export interface IncludeSpec {
  readonly relation: string;
  readonly as?: string;
  readonly where?: JsonObject;
  readonly sort?: readonly SortSpec[];
  readonly limit?: number;
  readonly include?: readonly (IncludeSpec | string)[];
  readonly select?: readonly string[];
}

export interface ReadOptions {
  readonly select?: readonly string[];
  readonly include?: readonly IncludeSpec[];
}

export interface QueryOptions extends ReadOptions {
  readonly where?: JsonObject;
  readonly sort?: readonly SortSpec[];
  readonly limit?: number;
  readonly offset?: number;
  readonly cursor?: string;
  readonly total?: boolean;
  readonly includeTotal?: boolean;
}

export interface QueryPage<T = JsonObject> {
  readonly items: readonly Doc<T>[];
  readonly limit: number;
  readonly offset: number;
  readonly nextCursor?: string;
  readonly total?: number;
}

export interface InsertOptions {
  readonly id?: string;
}

export interface UpdateOptions {
  readonly replace?: boolean;
  readonly expectedUpdatedAt?: string;
}

export interface UpsertOptions {
  readonly expectedUpdatedAt?: string;
}

export interface DeleteOptions {
  readonly expectedUpdatedAt?: string;
}

export interface DeletedResult {
  readonly deleted: boolean;
}

export interface BulkInsertResult {
  readonly count: number;
  readonly ids: readonly string[];
}

export interface BulkCountResult {
  readonly count: number;
}

export type TransactionOperation =
  | {
      readonly op: "insert" | "create";
      readonly collection: string;
      readonly id?: string;
      readonly data: JsonObject;
    }
  | {
      readonly op: "update" | "upsert";
      readonly collection: string;
      readonly id: string;
      readonly data: JsonObject;
      readonly expectedUpdatedAt?: string;
    }
  | {
      readonly op: "delete";
      readonly collection: string;
      readonly id: string;
      readonly ifExists?: boolean;
      readonly expectedUpdatedAt?: string;
    };

export interface TransactionResultItem<T = JsonObject> {
  readonly collection: string;
  readonly id: string;
  readonly missing?: boolean;
  readonly updatedAt?: string;
  readonly document?: Doc<T> | null;
}

export interface TransactionResponse<T = JsonObject> {
  readonly results: readonly TransactionResultItem<T>[];
}

export interface TenantResolution {
  readonly tenantId: string;
  readonly externalId: string;
  readonly database: string;
}

export interface AggregateRequest {
  readonly where?: JsonObject;
  readonly groupBy?: readonly string[];
  readonly metrics?: readonly JsonObject[];
  readonly explain?: boolean;
  readonly numbers?: "json" | "text";
  readonly having?: JsonObject;
  readonly sort?: readonly SortSpec[];
  readonly limit?: number;
  readonly cursor?: string;
}

export interface SearchRequest extends QueryOptions {
  readonly query?: string;
  readonly q?: string;
  readonly text?: string;
  readonly fields?: readonly string[];
}

export interface VectorSearchRequest {
  readonly field: string;
  readonly vector: readonly number[];
  readonly where?: JsonObject;
  readonly limit?: number;
}

export interface VectorSearchHit {
  readonly id: string;
  readonly score: number;
}

export interface VectorSearchResponse {
  readonly items: readonly VectorSearchHit[];
}

export interface CollectionClient<T extends JsonObject = JsonObject> {
  get(id: string, options?: ReadOptions): Result<Doc<T> | null, HostError>;
  getMany(ids: readonly string[], options?: ReadOptions): Result<readonly (Doc<T> | null)[], HostError>;
  query(options?: QueryOptions): Result<QueryPage<T>, HostError>;
  insert(data: T, options?: InsertOptions): Result<Doc<T>, HostError>;
  update(id: string, data: Partial<T>, options?: UpdateOptions): Result<Doc<T>, HostError>;
  upsert(id: string, data: T, options?: UpsertOptions): Result<Doc<T>, HostError>;
  delete(id: string, options?: DeleteOptions): Result<DeletedResult, HostError>;
  bulkInsert(items: readonly T[]): Result<BulkInsertResult, HostError>;
  bulkUpdate(where: JsonObject, data: Partial<T>): Result<BulkCountResult, HostError>;
  bulkDelete(where: JsonObject): Result<BulkCountResult, HostError>;
  aggregate<R = JsonObject>(request: AggregateRequest): Result<R, HostError>;
  search(request: SearchRequest): Result<QueryPage<T>, HostError>;
  vectorSearch(request: VectorSearchRequest): Result<VectorSearchResponse, HostError>;
}

export interface DbClient {
  collection<T extends JsonObject = JsonObject>(name: string, database?: string): CollectionClient<T>;
  use(database: string): DbClient;
  transaction<T = JsonObject>(
    operations: readonly TransactionOperation[],
    options?: { readonly database?: string; readonly returnDocuments?: boolean },
  ): Result<TransactionResponse<T>, HostError>;
  tenant(externalId?: string, database?: string): Result<TenantResolution, HostError>;
}

function createCollection<T extends JsonObject>(name: string, database?: string): CollectionClient<T> {
  const base = (): Record<string, unknown> =>
    database === undefined ? { collection: name } : { database, collection: name };

  return {
    get(id, options) {
      return callHost<Doc<T> | null>(
        "ts_db",
        compactObject({ ...base(), op: "get", id, select: options?.select, include: options?.include }),
      );
    },
    getMany(ids, options) {
      return callHost<readonly (Doc<T> | null)[]>(
        "ts_db",
        compactObject({ ...base(), op: "getMany", ids, select: options?.select, include: options?.include }),
      );
    },
    query(options) {
      return callHost<QueryPage<T>>(
        "ts_db",
        compactObject({
          ...base(),
          op: "query",
          where: options?.where,
          sort: options?.sort,
          limit: options?.limit,
          offset: options?.offset,
          cursor: options?.cursor,
          select: options?.select,
          include: options?.include,
          total: options?.total,
          includeTotal: options?.includeTotal,
        }),
      );
    },
    insert(data, options) {
      return callHost<Doc<T>>(
        "ts_db",
        compactObject({ ...base(), op: "insert", data, id: options?.id }),
      );
    },
    update(id, data, options) {
      return callHost<Doc<T>>(
        "ts_db",
        compactObject({
          ...base(),
          op: "update",
          id,
          data,
          replace: options?.replace,
          expectedUpdatedAt: options?.expectedUpdatedAt,
        }),
      );
    },
    upsert(id, data, options) {
      return callHost<Doc<T>>(
        "ts_db",
        compactObject({
          ...base(),
          op: "upsert",
          id,
          data,
          expectedUpdatedAt: options?.expectedUpdatedAt,
        }),
      );
    },
    delete(id, options) {
      return callHost<DeletedResult>(
        "ts_db",
        compactObject({ ...base(), op: "delete", id, expectedUpdatedAt: options?.expectedUpdatedAt }),
      );
    },
    bulkInsert(items) {
      return callHost<BulkInsertResult>(
        "ts_db",
        compactObject({ ...base(), op: "bulkInsert", items }),
      );
    },
    bulkUpdate(where, data) {
      return callHost<BulkCountResult>(
        "ts_db",
        compactObject({ ...base(), op: "bulkUpdate", where, data }),
      );
    },
    bulkDelete(where) {
      return callHost<BulkCountResult>(
        "ts_db",
        compactObject({ ...base(), op: "bulkDelete", where }),
      );
    },
    aggregate<R = JsonObject>(request: AggregateRequest) {
      return callHost<R>(
        "ts_db",
        compactObject({ ...base(), ...request, op: "aggregate" }),
      );
    },
    search(request) {
      return callHost<QueryPage<T>>(
        "ts_db",
        compactObject({ ...base(), ...request, query: request.query ?? request.q ?? request.text, op: "search" }),
      );
    },
    vectorSearch(request) {
      return callHost<VectorSearchResponse>(
        "ts_db",
        compactObject({ ...base(), ...request, op: "vectorSearch" }),
      );
    },
  };
}

export function createDbClient(defaultDatabase?: string): DbClient {
  return {
    collection<T extends JsonObject = JsonObject>(name: string, database?: string) {
      return createCollection<T>(name, database ?? defaultDatabase);
    },
    use(database: string) {
      return createDbClient(database);
    },
    transaction<T = JsonObject>(
      operations: readonly TransactionOperation[],
      options?: { readonly database?: string; readonly returnDocuments?: boolean },
    ) {
      return callHost<TransactionResponse<T>>(
        "ts_db",
        compactObject({
          op: "transaction",
          database: options?.database ?? defaultDatabase,
          operations,
          returnDocuments: options?.returnDocuments,
        }),
      );
    },
    tenant(externalId?: string, database?: string) {
      return callHost<TenantResolution>(
        "ts_db",
        compactObject({
          op: "tenant",
          database: database ?? defaultDatabase,
          externalId,
        }),
      );
    },
  };
}
