import { canonicalJson, tryCountGetQuery, tryQueryGetQuery, trySearchGetQuery } from './canonical-query.js';
import { collectionModeToWire } from './enums.js';
import { resolveFilter, type FilterInput } from './filter.js';
import { toDownloadedObject, type DownloadedObject } from './files.js';
import { abortedError } from './http-errors.js';
import { appendQuery } from './http-path.js';
import {
  appendSegment,
  appendStatic,
  isRecord,
  isValidPath,
  scopedPath,
  unwrapItems,
  type CallSpec,
  type RequestOptions,
  type RequestPath,
  type Transport,
} from './http.js';
import { areBatchSimpleTokens, requestOptionsWithSignal } from './read-batch.js';
import type { ReadCacheEntryMeta } from './read-cache.js';
import { LiveSession, type LiveQueryArg, type LiveSessionOptions } from './live/session.js';
import type { LiveCacheDatabase } from './live/cache.js';
import { liveCacheIdentity } from './live/identity.js';
import type { LiveQueryHandle } from './live/store.js';
import { createWatchSource } from './live/watch.js';
import { toAggregateBody, toQueryBody } from './query-body.js';
import {
  QueryBuilder,
  checkAggregateAnswer,
  toAggregateRequest,
  toIncludeSpec,
  toSortShorthand,
  toSortSpecs,
  type AggregateInput,
  type IncludeInput,
  type QueryWatchSource,
  type SortInput,
} from './query.js';
import { subscribeTo, type CollectionSubscription, type SubscribeOptions } from './realtime.js';
import { createSdkError, fail, ok, type SdkError, type SdkResult } from './result.js';
import {
  toCreateRequest,
  toFieldDefinition,
  toRelationDefinition,
  type AnyCollectionDef,
  type CollectionShape,
  type FieldSpec,
  type RelationSpec,
} from './schema.js';
import type {
  AggregateRequest,
  AggregateResponse,
  BulkInsertResponse,
  CollectionDefinition,
  CountDocumentsResponse,
  CreateCollectionRequest,
  DeletedResponse,
  QueryRequest,
  QueryResponse,
  SearchHits,
  SearchLanguage,
  SearchMatch,
  SearchRequest,
  SearchVector,
  StoredDocument,
} from './types.js';
import type { BulkWriteResponse, IndexInfo } from './types-data.js';
import { runVectorSearch, type VectorSearchOptions, type VectorSearchResponse } from './vector-search.js';

export type { AggregateInput, AggregateMetricInput, AggregateSortInput } from './query.js';

export interface GetDocumentOptions<TRelation extends string = string, TField extends string = string> extends RequestOptions {
  readonly include?: readonly TRelation[];
  readonly select?: readonly TField[];
}

export interface SearchOptions<TField extends string = string, TRelation extends string = string> extends RequestOptions {
  readonly limit?: number;
  readonly offset?: number;
  readonly where?: FilterInput<TField, TRelation>;
  readonly include?: readonly IncludeInput[];
  readonly select?: readonly TField[];
  readonly includeTotal?: boolean;
  readonly match?: SearchMatch;
  readonly languages?: readonly SearchLanguage[];
  readonly scores?: boolean;
  readonly vector?: SearchVector;
}

export type SearchIdsOptions<TField extends string = string, TRelation extends string = string> = Omit<
  SearchOptions<TField, TRelation>,
  'include' | 'select' | 'scores'
>;

export interface ListDocumentsOptions<TField extends string = string, TRelation extends string = string> extends RequestOptions {
  readonly limit?: number;
  readonly offset?: number;
  readonly cursor?: string | null;
  readonly includeTotal?: boolean;
  readonly sort?: SortInput | readonly SortInput[];
  readonly include?: readonly TRelation[];
  readonly select?: readonly TField[];
  readonly where?: FilterInput<TField, TRelation>;
}

export type ExportFormat = 'ndjson' | 'json';

export const EXPORT_MAX_LIMIT = 50_000;

export const MAX_BULK_DOCUMENTS = 10_000;

export interface ExportOptions<TField extends string = string, TRelation extends string = string> extends RequestOptions {
  readonly format?: ExportFormat;
  readonly where?: FilterInput<TField, TRelation>;
  readonly sort?: SortInput | readonly SortInput[];
  readonly select?: readonly TField[];
  readonly limit?: number;
}

export interface CreateIndexOptions extends RequestOptions {
  readonly unique?: boolean;
}

export interface WriteConditionOptions extends RequestOptions {
  readonly expectedUpdatedAt?: string;
}

export interface UpdateDocumentOptions<TField extends string = string> extends WriteConditionOptions {
  readonly unset?: readonly TField[];
}

export function expectedVersion(value: string | Date | undefined): string | undefined {
  if (value === undefined) {
    return undefined;
  }
  return value instanceof Date ? value.toISOString() : value;
}

export function documentPayloadError(value: unknown, label: string): SdkError | undefined {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
    ? undefined
    : createSdkError('invalid', 'invalid_document', `${label} must be a JSON object.`);
}

function unsetError(message: string): SdkResult<never> {
  return fail(createSdkError('invalid', 'validation_error', message));
}

export function mergeUnsetPatch<T extends object>(patch: T, unset: readonly string[] | undefined): SdkResult<T> {
  const payloadError = documentPayloadError(patch, 'Update patch');
  if (payloadError !== undefined) {
    return fail(payloadError);
  }
  const existing: unknown = Object.hasOwn(patch, '$unset') ? (patch as Readonly<Record<string, unknown>>)['$unset'] : undefined;
  if (existing === undefined && unset === undefined) {
    return ok(patch);
  }
  if (existing !== undefined && !Array.isArray(existing)) {
    return unsetError('"$unset" must be an array of field names.');
  }
  if (unset !== undefined && !Array.isArray(unset)) {
    return unsetError('The "unset" option must be an array of field names.');
  }
  const current: readonly unknown[] = existing ?? [];
  const extra: readonly unknown[] = unset ?? [];
  if (current.length === 0 && extra.length === 0) return ok(patch);
  if (current.length === 0 && extra.length === 1) {
    const entry = extra[0];
    if (typeof entry !== 'string' || entry.trim().length === 0) return unsetError('"$unset" entries must be non-empty field name strings.');
    return ok({ ...patch, $unset: [entry] });
  }
  const merged = new Set<string>();
  for (let i = 0; i < current.length; i++) {
    const e = current[i];
    if (typeof e !== 'string' || e.trim().length === 0) return unsetError('"$unset" entries must be non-empty field name strings.');
    merged.add(e);
  }
  for (let i = 0; i < extra.length; i++) {
    const e = extra[i];
    if (typeof e !== 'string' || e.trim().length === 0) return unsetError('"$unset" entries must be non-empty field name strings.');
    merged.add(e);
  }
  return extra.length === 0 && merged.size === current.length ? ok(patch) : ok({ ...patch, $unset: [...merged] });
}

function joined(values: readonly string[] | undefined): string | undefined {
  return values === undefined || values.length === 0 ? undefined : values.join(',');
}

export interface CollectionContext {
  readonly transport: Transport;
  readonly projectId: string;
  readonly database: string;
  readonly owner?: LiveCacheDatabase;
}

export const sessionRevision = Symbol();

export class CollectionHandle<TShape extends CollectionShape = CollectionShape> {
  readonly name: string;
  readonly definition: AnyCollectionDef | undefined;
  readonly #ctx: CollectionContext;
  readonly #collectionsPath: RequestPath;
  readonly #basePath: RequestPath;
  readonly #documentsPath: RequestPath;
  readonly #queryPath: RequestPath;
  readonly #bulkInsertPath: RequestPath;
  readonly #bulkUpdatePath: RequestPath;
  readonly #bulkDeletePath: RequestPath;
  readonly #aggregatePath: RequestPath;
  readonly #searchPath: RequestPath;
  readonly #countPath: RequestPath;
  readonly #exportPath: RequestPath;
  readonly #eventsPath: RequestPath;
  readonly #fieldsPath: RequestPath;
  readonly #relationsPath: RequestPath;
  readonly #indexesPath: RequestPath;
  readonly #runQueryBound: (request: QueryRequest, options?: RequestOptions) => Promise<SdkResult<QueryResponse<unknown>>>;
  readonly #getWatch: () => QueryWatchSource<TShape>;
  #watchSource: QueryWatchSource<TShape> | undefined;

  constructor(ctx: CollectionContext, name: string, definition?: AnyCollectionDef) {
    this.#ctx = ctx;
    this.name = name;
    this.definition = definition;
    this.#runQueryBound = (request, options) => this.runQuery(request, options);
    this.#getWatch = () => this.#watch();
    const databasePath = scopedPath(ctx.projectId, 'databases', ctx.database);
    const collectionsPath = appendStatic(databasePath, '/collections');
    const basePath = appendSegment(collectionsPath, name);
    this.#collectionsPath = collectionsPath;
    this.#basePath = basePath;
    this.#documentsPath = appendStatic(basePath, '/documents');
    this.#queryPath = appendStatic(basePath, '/query');
    this.#bulkInsertPath = appendStatic(basePath, '/bulk/insert');
    this.#bulkUpdatePath = appendStatic(basePath, '/bulk/update');
    this.#bulkDeletePath = appendStatic(basePath, '/bulk/delete');
    this.#aggregatePath = appendStatic(basePath, '/aggregate');
    this.#searchPath = appendStatic(basePath, '/search');
    this.#countPath = appendStatic(basePath, '/count');
    this.#exportPath = appendStatic(basePath, '/export');
    this.#eventsPath = appendStatic(basePath, '/events');
    this.#fieldsPath = appendStatic(basePath, '/fields');
    this.#relationsPath = appendStatic(basePath, '/relations');
    this.#indexesPath = appendStatic(basePath, '/indexes');
  }

  get [sessionRevision](): number { return this.#ctx.transport.sessionRevision; }
  get projectId(): string { return this.#ctx.projectId; }
  get database(): string { return this.#ctx.database; }

  toCreateRequest(): CreateCollectionRequest {
    return this.definition === undefined
      ? { name: this.name, mode: collectionModeToWire.schemaless }
      : toCreateRequest(this.definition);
  }

  create(options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#ctx.transport.json<CollectionDefinition>({
      method: 'POST',
      path: this.#collectionsPath,
      json: this.toCreateRequest(),
      options,
    });
  }

  describe(options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#ctx.transport.json<CollectionDefinition>({ method: 'GET', path: this.#basePath, options });
  }

  drop(options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#ctx.transport.json<DeletedResponse>({ method: 'DELETE', idempotent: true, path: this.#basePath, options });
  }

  addField(name: string, spec: FieldSpec, options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#ctx.transport.json<CollectionDefinition>({
      method: 'POST',
      path: this.#fieldsPath,
      json: { field: toFieldDefinition(name, spec) },
      options,
    });
  }

  addRelation(name: string, spec: RelationSpec, options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#ctx.transport.json<CollectionDefinition>({
      method: 'POST',
      path: this.#relationsPath,
      json: { relation: toRelationDefinition(name, spec) },
      options,
    });
  }

  dropField(field: TShape['field'], options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#ctx.transport.json<CollectionDefinition>({
      method: 'DELETE',
      idempotent: true,
      path: appendSegment(this.#fieldsPath, field),
      options,
    });
  }

  dropRelation(relation: TShape['relation'], options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#ctx.transport.json<CollectionDefinition>({
      method: 'DELETE',
      idempotent: true,
      path: appendSegment(this.#relationsPath, relation),
      options,
    });
  }

  listIndexes(options?: RequestOptions): Promise<SdkResult<IndexInfo[]>> {
    return this.#ctx.transport
      .json<unknown>({ method: 'GET', path: this.#indexesPath, options })
      .then((result) => unwrapItems<IndexInfo>(result));
  }

  subscribe(options: SubscribeOptions = {}): CollectionSubscription<TShape['data']> {
    return subscribeTo<TShape['data']>(this.#ctx.transport, this.#eventsPath, options, true);
  }

  createIndex(
    name: string,
    fields: readonly TShape['field'][],
    options?: CreateIndexOptions,
  ): Promise<SdkResult<CollectionDefinition>> {
    return this.#ctx.transport.json<CollectionDefinition>({
      method: 'POST',
      path: this.#indexesPath,
      json: { name, fields: [...fields], unique: options?.unique ?? false },
      options,
    });
  }

  dropIndex(name: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#ctx.transport.json<DeletedResponse>({
      method: 'DELETE',
      idempotent: true,
      path: appendSegment(this.#indexesPath, name),
      options,
    });
  }

  insert(data: TShape['insert'], options?: RequestOptions): Promise<SdkResult<StoredDocument<TShape['data']>>> {
    const payloadError = documentPayloadError(data, 'Document');
    if (payloadError !== undefined) {
      return Promise.resolve(fail(payloadError));
    }
    return this.#ctx.transport.json<StoredDocument<TShape['data']>>({
      method: 'POST',
      path: this.#documentsPath,
      json: data,
      options,
    });
  }

  get(
    id: string,
    options?: GetDocumentOptions<TShape['relation'], TShape['field']>,
  ): Promise<SdkResult<StoredDocument<TShape['data']>>> {
    const docPath = appendSegment(this.#documentsPath, id);
    if (!isValidPath(docPath)) {
      return Promise.resolve(fail(docPath.invalid));
    }
    if (options?.signal?.aborted === true) {
      return Promise.resolve(fail(abortedError(options.signal.reason)));
    }
    const include = options === undefined ? undefined : joined(options.include);
    const select = options === undefined ? undefined : joined(options.select);
    const query = include === undefined && select === undefined ? undefined : { include, select };
    const transport = this.#ctx.transport;
    const batcher = transport.readBatcher;
    if (
      batcher !== null &&
      isValidPath(this.#documentsPath) &&
      options?.headers === undefined &&
      options?.progressTimeoutMs === undefined &&
      areBatchSimpleTokens(options?.include) &&
      areBatchSimpleTokens(options?.select)
    ) {
      const cacheMode = options?.cache ?? 'default';
      const routeKey = appendQuery(docPath, query);
      const bookmarkRaw = transport.activeBookmarkFor(docPath);
      const includeList = options?.include === undefined || options.include.length === 0 ? undefined : [...options.include];
      const selectList = options?.select === undefined || options.select.length === 0 ? undefined : [...options.select];
      return batcher.enqueue<TShape['data']>({
        collectionName: this.name,
        documentsPath: this.#documentsPath,
        id,
        docPath,
        include: includeList,
        select: selectList,
        includeKey: include ?? '',
        selectKey: select ?? '',
        timeoutMs: options?.timeoutMs,
        maxAttempts: options?.maxAttempts,
        cacheMode,
        signal: options?.signal,
        bookmarkRaw,
        sessionRevision: transport.sessionRevision,
        authEpoch: transport.authEpoch,
        executeSingle: (signal) =>
          transport.json<StoredDocument<unknown>>({
            method: 'GET',
            path: docPath,
            query,
            options: requestOptionsWithSignal(options, signal),
            batchInternal: true,
          }),
        executeMany: (ids, signal) => this.#runBatchedGetMany(ids, options, signal, include, select),
        lookupCached: transport.hasReadCache
          ? () => transport.tryLookupCachedRead<StoredDocument<unknown>>(routeKey, docPath, cacheMode)
          : null,
      });
    }
    return transport.json<StoredDocument<TShape['data']>>({
      method: 'GET',
      path: docPath,
      query,
      options,
    });
  }

  async getMany(
    ids: readonly string[],
    options?: GetDocumentOptions<TShape['relation'], TShape['field']>,
  ): Promise<SdkResult<readonly (StoredDocument<TShape['data']> | null)[]>> {
    if (!Array.isArray(ids) || ids.length > 500 || ids.some(id => typeof id !== 'string' || id.length === 0)) {
      return fail(createSdkError('invalid', 'validation_error', 'getMany accepts up to 500 non-empty document IDs.'));
    }
    if (ids.length === 0) return ok([]);
    const requested = ids.slice();
    const keys = Array.from(new Set(requested)).sort();
    let cacheMeta: ReadCacheEntryMeta | null = null;
    const result = await this.#runQueryInternal({
      where: { op: 'In', field: 'id', value: keys },
      limit: keys.length,
      includeTotal: false,
      ...(options?.include?.length ? { include: options.include.map(toIncludeSpec) } : {}),
      ...(options?.select?.length ? { select: [...options.select] } : {}),
    }, options, false, this.#ctx.transport.hasReadCache ? (meta) => { cacheMeta = meta; } : undefined);
    if (!result.ok) return result;
    const byId = new Map<string, StoredDocument<TShape['data']>>();
    for (const item of result.data.items) byId.set(item.id, item);
    if (cacheMeta !== null) {
      const include = options === undefined ? undefined : joined(options.include);
      const select = options === undefined ? undefined : joined(options.select);
      await this.#decomposeCachedDocs(result.data.items, include, select, cacheMeta);
    }
    return ok(requested.map(id => byId.get(id) ?? null));
  }

  list(
    options?: ListDocumentsOptions<TShape['field'], TShape['relation']>,
  ): Promise<SdkResult<QueryResponse<TShape['data']>>> {
    const cursor = options?.cursor;
    const sort = toSortSpecs(options?.sort);
    const request: QueryRequest = {
      ...(options?.where === undefined ? {} : { where: resolveFilter(options.where) }),
      ...(sort === undefined || sort.length === 0 ? {} : { sort }),
      ...(options?.include === undefined || options.include.length === 0 ? {} : { include: options.include.map(toIncludeSpec) }),
      ...(options?.select === undefined || options.select.length === 0 ? {} : { select: [...options.select] }),
      ...(options?.limit === undefined ? {} : { limit: options.limit }),
      ...(options?.offset === undefined ? {} : { offset: options.offset }),
      ...(cursor === undefined || cursor === null || cursor === '' ? {} : { cursor }),
      ...(options?.includeTotal === undefined ? {} : { includeTotal: options.includeTotal }),
    };
    return this.runQuery(request, options);
  }

  export(options?: ExportOptions<TShape['field'], TShape['relation']>): Promise<SdkResult<string>> {
    const spec = this.#exportSpec(options);
    return spec.ok ? this.#ctx.transport.text(spec.data) : Promise.resolve(spec);
  }

  async exportStream(options?: ExportOptions<TShape['field'], TShape['relation']>): Promise<SdkResult<DownloadedObject>> {
    const spec = this.#exportSpec(options);
    if (!spec.ok) {
      return spec;
    }
    const opened = await this.#ctx.transport.stream(spec.data);
    return opened.ok ? ok(toDownloadedObject(`${this.name}.${options?.format ?? 'ndjson'}`, opened.data)) : opened;
  }

  async count(where?: FilterInput<TShape['field'], TShape['relation']>, options?: RequestOptions): Promise<SdkResult<number>> {
    const resolved = where === undefined ? undefined : resolveFilter(where);
    const encodedQuery = tryCountGetQuery(resolved);
    const result =
      encodedQuery !== null
        ? await this.#ctx.transport.json<CountDocumentsResponse>({
            method: 'GET',
            path: this.#countPath,
            ...(encodedQuery === '' ? {} : { encodedQuery }),
            options,
          })
        : await this.#ctx.transport
            .json<AggregateResponse>({
              method: 'POST',
              path: this.#aggregatePath,
              idempotent: true,
              json: { where: resolved },
              options,
            })
            .then((aggregate) => (aggregate.ok ? ok(aggregate.data.rows[0] ?? { count: 0 }) : aggregate));
    if (!result.ok) {
      return result;
    }
    const value: unknown = isRecord(result.data) ? result.data['count'] : undefined;
    return typeof value === 'number' && Number.isFinite(value)
      ? ok(value)
      : fail(createSdkError('parse', 'parse_error', 'Expected a numeric "count" in the count response.', null, result.data));
  }

  live<TIncluded extends object = {}>(
    query?: LiveQueryArg<TShape, TIncluded>,
    options?: LiveSessionOptions,
  ): LiveQueryHandle<TShape['data'] & TIncluded> {
    const ctx = this.#ctx;
    const session = new LiveSession(ctx.transport, (...rest) => scopedPath(ctx.projectId, 'databases', ctx.database, ...rest), options);
    return session.own(session.query<TShape, TIncluded>(this, query));
  }

  update(
    id: string,
    patch: TShape['update'],
    options?: UpdateDocumentOptions<TShape['field']>,
  ): Promise<SdkResult<StoredDocument<TShape['data']>>> {
    const body = mergeUnsetPatch(patch, options?.unset);
    if (!body.ok) {
      return Promise.resolve(body);
    }
    const expected = options === undefined ? undefined : expectedVersion(options.expectedUpdatedAt);
    return this.#ctx.transport.json<StoredDocument<TShape['data']>>({
      method: 'PATCH',
      atomicWrite: true,
      path: appendSegment(this.#documentsPath, id),
      query: expected === undefined ? undefined : { expectedUpdatedAt: expected },
      json: body.data,
      options,
    });
  }

  bulkInsert(
    documents: readonly TShape['insert'][],
    options?: RequestOptions,
  ): Promise<SdkResult<BulkInsertResponse<TShape['data']>>> {
    if (!Array.isArray(documents)) {
      return Promise.resolve(fail(createSdkError('invalid', 'validation_error', 'Bulk insert documents must be an array.')));
    }
    if (documents.length === 0) {
      return Promise.resolve(fail(createSdkError('invalid', 'validation_error', `documents must contain between 1 and ${MAX_BULK_DOCUMENTS} documents.`)));
    }
    if (documents.length > MAX_BULK_DOCUMENTS) {
      const message = `bulkInsert accepts at most ${MAX_BULK_DOCUMENTS} documents per call; got ${documents.length}. Nothing was sent. Insert in chunks of at most ${MAX_BULK_DOCUMENTS} and handle each chunk's result.`;
      return Promise.resolve(fail(createSdkError('invalid', 'validation_error', message)));
    }
    for (const document of documents) {
      const payloadError = documentPayloadError(document, 'Each bulk insert document');
      if (payloadError !== undefined) {
        return Promise.resolve(fail(payloadError));
      }
    }
    return this.#ctx.transport.json<BulkInsertResponse<TShape['data']>>({
      method: 'POST',
      path: this.#bulkInsertPath,
      json: { documents },
      options,
    });
  }

  bulkUpdate(
    where: FilterInput<TShape['field'], TShape['relation']>,
    set: TShape['update'],
    options?: RequestOptions,
  ): Promise<SdkResult<BulkWriteResponse>> {
    const payloadError = documentPayloadError(set, 'Bulk update patch');
    if (payloadError !== undefined) {
      return Promise.resolve(fail(payloadError));
    }
    return this.#ctx.transport.json<BulkWriteResponse>({
      method: 'POST',
      path: this.#bulkUpdatePath,
      json: { where: resolveFilter(where), set },
      options,
    });
  }

  bulkDelete(where: FilterInput<TShape['field'], TShape['relation']>, options?: RequestOptions): Promise<SdkResult<BulkWriteResponse>> {
    return this.#ctx.transport.json<BulkWriteResponse>({
      method: 'POST',
      path: this.#bulkDeletePath,
      json: { where: resolveFilter(where) },
      options,
    });
  }

  upsert(id: string, data: TShape['insert'], options?: WriteConditionOptions): Promise<SdkResult<StoredDocument<TShape['data']>>> {
    const payloadError = documentPayloadError(data, 'Document');
    if (payloadError !== undefined) {
      return Promise.resolve(fail(payloadError));
    }
    const expected = options === undefined ? undefined : expectedVersion(options.expectedUpdatedAt);
    return this.#ctx.transport.json<StoredDocument<TShape['data']>>({
      method: 'PUT',
      idempotent: expected === undefined, atomicWrite: expected !== undefined,
      path: appendSegment(this.#documentsPath, id),
      query: expected === undefined ? undefined : { expectedUpdatedAt: expected },
      json: data,
      options,
    });
  }

  delete(id: string, options?: WriteConditionOptions): Promise<SdkResult<DeletedResponse>> {
    const expected = options === undefined ? undefined : expectedVersion(options.expectedUpdatedAt);
    return this.#ctx.transport.json<DeletedResponse>({
      method: 'DELETE',
      idempotent: expected === undefined, atomicWrite: expected !== undefined,
      path: appendSegment(this.#documentsPath, id),
      query: expected === undefined ? undefined : { expectedUpdatedAt: expected },
      options,
    });
  }

  query(): QueryBuilder<TShape> {
    return new QueryBuilder<TShape>(this.#runQueryBound, undefined, this.#watchSource ?? this.#getWatch);
  }

  #watch(): QueryWatchSource<TShape> {
    const ctx = this.#ctx;
    return (this.#watchSource ??= createWatchSource(
      this,
      ctx.owner ?? { live: (options) => new LiveSession(ctx.transport, (...rest) => scopedPath(ctx.projectId, 'databases', ctx.database, ...rest), options) },
      liveCacheIdentity(ctx.transport, ctx.projectId, ctx.database),
    ));
  }

  runQuery(request: QueryRequest, options?: RequestOptions): Promise<SdkResult<QueryResponse<TShape['data']>>> {
    return this.#runQueryInternal(request, options, false, undefined);
  }

  #runQueryInternal(
    request: QueryRequest,
    options: RequestOptions | undefined,
    batchInternal: boolean,
    onCacheMeta: ((meta: ReadCacheEntryMeta | null) => void) | undefined,
  ): Promise<SdkResult<QueryResponse<TShape['data']>>> {
    const encodedQuery = tryQueryGetQuery(request);
    if (encodedQuery !== null) {
      return this.#ctx.transport.json<QueryResponse<TShape['data']>>({
        method: 'GET',
        path: this.#documentsPath,
        encodedQuery,
        options,
        ...(batchInternal ? { batchInternal: true } : {}),
        ...(onCacheMeta === undefined ? {} : { onCacheMeta }),
      });
    }
    return this.#ctx.transport.json<QueryResponse<TShape['data']>>({
      method: 'POST',
      path: this.#queryPath,
      idempotent: true,
      json: toQueryBody(request),
      options,
      ...(batchInternal ? { batchInternal: true } : {}),
    });
  }

  async #runBatchedGetMany(
    ids: readonly string[],
    options: GetDocumentOptions<TShape['relation'], TShape['field']> | undefined,
    signal: AbortSignal | undefined,
    include: string | undefined,
    select: string | undefined,
  ): Promise<{ readonly result: SdkResult<QueryResponse<unknown>>; readonly onMissingId?: ((id: string) => void) | undefined }> {
    const transport = this.#ctx.transport;
    let cacheMeta: ReadCacheEntryMeta | null = null;
    const result = await this.#runQueryInternal(
      {
        where: { op: 'In', field: 'id', value: [...ids] },
        limit: ids.length,
        includeTotal: false,
        ...(options?.include?.length ? { include: options.include.map(toIncludeSpec) } : {}),
        ...(options?.select?.length ? { select: [...options.select] } : {}),
      },
      requestOptionsWithSignal(options, signal),
      true,
      transport.hasReadCache ? (meta) => { cacheMeta = meta; } : undefined,
    );
    if (result.ok && cacheMeta !== null) {
      await this.#decomposeCachedDocs(result.data.items, include, select, cacheMeta);
    }
    const query = include === undefined && select === undefined ? undefined : { include, select };
    return {
      result: result as SdkResult<QueryResponse<unknown>>,
      ...(transport.hasReadCache
        ? {
            onMissingId: (missingId: string) => {
              const docPath = appendSegment(this.#documentsPath, missingId);
              if (isValidPath(docPath)) {
                void transport.deleteCachedRoute(appendQuery(docPath, query));
              }
            },
          }
        : {}),
    };
  }

  #decomposeCachedDocs(
    items: readonly StoredDocument<TShape['data']>[],
    include: string | undefined,
    select: string | undefined,
    meta: ReadCacheEntryMeta,
  ): Promise<void> {
    const query = include === undefined && select === undefined ? undefined : { include, select };
    const entries: { readonly routeKey: string; readonly data: unknown }[] = [];
    for (let i = 0; i < items.length; i++) {
      const item = items[i] as StoredDocument<TShape['data']>;
      const docPath = appendSegment(this.#documentsPath, item.id);
      if (isValidPath(docPath)) {
        entries.push({ routeKey: appendQuery(docPath, query), data: item });
      }
    }
    return entries.length > 0 ? this.#ctx.transport.storeDecomposedDocuments(entries, meta) : Promise.resolve();
  }

  toAggregateRequest<const TGroup extends TShape['field'] = never, const TAs extends string = never>(input: AggregateInput<TShape['field'], TGroup, TAs>): AggregateRequest {
    return toAggregateRequest(input);
  }

  aggregate<const TGroup extends TShape['field'] = never, const TAs extends string = never>(
    input: AggregateInput<TShape['field'], TGroup, TAs>,
    options?: RequestOptions,
  ): Promise<SdkResult<AggregateResponse<TGroup | TAs>>> {
    const request = this.toAggregateRequest(input);
    return this.#ctx.transport
      .json<AggregateResponse<TGroup | TAs>>({
        method: 'POST',
        path: this.#aggregatePath,
        idempotent: true,
        json: toAggregateBody(request),
        options,
      })
      .then((result) => (result.ok ? checkAggregateAnswer(request, result.data) : result));
  }

  search(
    query: string,
    options?: SearchOptions<TShape['field'], TShape['relation']>,
  ): Promise<SdkResult<QueryResponse<TShape['data']>>> {
    return this.#search<QueryResponse<TShape['data']>>(query, options, false);
  }

  searchIds(query: string, options?: SearchIdsOptions<TShape['field'], TShape['relation']>): Promise<SdkResult<SearchHits>> {
    return this.#search<SearchHits>(query, options, true);
  }

  #search<TAnswer>(
    query: string,
    options: SearchOptions<TShape['field'], TShape['relation']> | undefined,
    idsOnly: boolean,
  ): Promise<SdkResult<TAnswer>> {
    const request: SearchRequest = {
      query,
      ...(idsOnly ? { idsOnly } : {}),
      ...(options?.match === undefined ? {} : { match: options.match }),
      ...(options?.languages === undefined || options.languages.length === 0 ? {} : { languages: [...options.languages] }),
      ...(options?.scores === undefined || idsOnly ? {} : { scores: options.scores }),
      ...(options?.vector === undefined ? {} : { vector: options.vector }),
      ...(options?.limit === undefined ? {} : { limit: options.limit }),
      ...(options?.offset === undefined ? {} : { offset: options.offset }),
      ...(options?.where === undefined ? {} : { where: resolveFilter(options.where) }),
      ...(options?.include === undefined || options.include.length === 0 ? {} : { include: options.include.map(toIncludeSpec) }),
      ...(options?.select === undefined || options.select.length === 0 ? {} : { select: [...options.select] }),
      ...(options?.includeTotal === undefined ? {} : { includeTotal: options.includeTotal }),
    };
    const encodedQuery = trySearchGetQuery(request);
    if (encodedQuery !== null) {
      return this.#ctx.transport.json<TAnswer>({
        method: 'GET',
        path: this.#searchPath,
        encodedQuery,
        options,
      });
    }
    return this.#ctx.transport.json<TAnswer>({
      method: 'POST',
      path: this.#searchPath,
      idempotent: true,
      json: request,
      options,
    });
  }

  vectorSearch(
    field: TShape['field'],
    vector: readonly number[],
    options?: VectorSearchOptions<TShape['field'], TShape['relation']>,
  ): Promise<SdkResult<VectorSearchResponse>> {
    return runVectorSearch(this.#ctx.transport, appendStatic(this.#basePath, '/vector-search'), field, vector, options);
  }

  #exportSpec(options: ExportOptions<TShape['field'], TShape['relation']> | undefined): SdkResult<CallSpec> {
    const format = options?.format ?? 'ndjson';
    const limit = options?.limit;
    if (limit !== undefined && (!Number.isInteger(limit) || limit < 1 || limit > EXPORT_MAX_LIMIT)) {
      return fail(createSdkError('invalid', 'validation_error', `limit must be an integer between 1 and ${EXPORT_MAX_LIMIT}.`, null));
    }
    const sort = toSortSpecs(options?.sort);
    const resolvedWhere = options?.where === undefined ? undefined : resolveFilter(options.where);
    return ok({
      method: 'GET',
      path: this.#exportPath,
      transfer: true,
      accept: format === 'json' ? 'application/json' : 'application/x-ndjson',
      query: {
        format,
        where: resolvedWhere === undefined ? undefined : (canonicalJson(resolvedWhere) ?? JSON.stringify(resolvedWhere)),
        sort: sort === undefined ? undefined : joined(sort.map(toSortShorthand)),
        select: joined(options?.select),
        limit: limit === undefined ? undefined : String(limit),
      },
      options,
    });
  }
}
