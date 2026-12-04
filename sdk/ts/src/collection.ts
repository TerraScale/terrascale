import { aggregateFunctionToWire, collectionModeToWire, type AggregateFunction } from './enums.js';
import { resolveFilter, type FilterInput } from './filter.js';
import { pathOf, unwrapItems, type RequestOptions, type RequestPath, type Transport } from './http.js';
import { QueryBuilder } from './query.js';
import { subscribeTo, type CollectionSubscription, type SubscribeOptions } from './realtime.js';
import type { SdkResult } from './result.js';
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
  CollectionDefinition,
  CreateCollectionRequest,
  DeletedResponse,
  QueryRequest,
  QueryResponse,
  SearchRequest,
  StoredDocument,
} from './types.js';
import type { BulkWriteResponse, IndexInfo } from './types-data.js';

export interface GetDocumentOptions<TRelation extends string = string> extends RequestOptions {
  readonly include?: readonly TRelation[];
}

export interface SearchOptions extends RequestOptions {
  readonly limit?: number;
  readonly offset?: number;
}

export interface CreateIndexOptions extends RequestOptions {
  readonly unique?: boolean;
}

export interface WriteConditionOptions extends RequestOptions {
  readonly expectedUpdatedAt?: string | Date;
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

export interface AggregateMetricInput<TField extends string = string, TAs extends string = string> {
  readonly as: TAs;
  readonly function: AggregateFunction;
  readonly field?: TField;
}

export interface AggregateInput<TField extends string = string, TGroup extends string = string, TAs extends string = string> {
  readonly where?: FilterInput<TField>;
  readonly groupBy?: readonly TGroup[];
  readonly metrics?: readonly AggregateMetricInput<TField, TAs>[];
}

export interface CollectionContext {
  readonly transport: Transport;
  readonly projectId: string;
  readonly database: string;
}

export class CollectionHandle<TShape extends CollectionShape = CollectionShape> {
  readonly name: string;
  readonly definition: AnyCollectionDef | undefined;
  readonly #ctx: CollectionContext;

  constructor(ctx: CollectionContext, name: string, definition?: AnyCollectionDef) {
    this.#ctx = ctx;
    this.name = name;
    this.definition = definition;
  }

  get projectId(): string {
    return this.#ctx.projectId;
  }

  get database(): string {
    return this.#ctx.database;
  }

  toCreateRequest(): CreateCollectionRequest {
    return this.definition === undefined
      ? { name: this.name, mode: collectionModeToWire.schemaless }
      : toCreateRequest(this.definition);
  }

  create(options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#ctx.transport.json<CollectionDefinition>({
      method: 'POST',
      path: this.#databasePath('collections'),
      json: this.toCreateRequest(),
      options,
    });
  }

  describe(options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#ctx.transport.json<CollectionDefinition>({ method: 'GET', path: this.#path(), options });
  }

  drop(options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#ctx.transport.json<DeletedResponse>({ method: 'DELETE', path: this.#path(), options });
  }

  addField(name: string, spec: FieldSpec, options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#ctx.transport.json<CollectionDefinition>({
      method: 'POST',
      path: this.#path('fields'),
      json: { field: toFieldDefinition(name, spec) },
      options,
    });
  }

  addRelation(name: string, spec: RelationSpec, options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#ctx.transport.json<CollectionDefinition>({
      method: 'POST',
      path: this.#path('relations'),
      json: { relation: toRelationDefinition(name, spec) },
      options,
    });
  }

  dropField(field: TShape['field'], options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#ctx.transport.json<CollectionDefinition>({ method: 'DELETE', path: this.#path('fields', field), options });
  }

  dropRelation(relation: TShape['relation'], options?: RequestOptions): Promise<SdkResult<CollectionDefinition>> {
    return this.#ctx.transport.json<CollectionDefinition>({ method: 'DELETE', path: this.#path('relations', relation), options });
  }

  listIndexes(options?: RequestOptions): Promise<SdkResult<IndexInfo[]>> {
    return this.#ctx.transport
      .json<unknown>({ method: 'GET', path: this.#path('indexes'), options })
      .then((result) => unwrapItems<IndexInfo>(result));
  }

  subscribe(options: SubscribeOptions = {}): CollectionSubscription<TShape['data']> {
    return subscribeTo<TShape['data']>(this.#ctx.transport, this.#path('events'), options, true);
  }

  createIndex(
    name: string,
    fields: readonly TShape['field'][],
    options?: CreateIndexOptions,
  ): Promise<SdkResult<CollectionDefinition>> {
    return this.#ctx.transport.json<CollectionDefinition>({
      method: 'POST',
      path: this.#path('indexes'),
      json: { name, fields: [...fields], unique: options?.unique ?? false },
      options,
    });
  }

  dropIndex(name: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#ctx.transport.json<DeletedResponse>({ method: 'DELETE', path: this.#path('indexes', name), options });
  }

  insert(data: TShape['insert'], options?: RequestOptions): Promise<SdkResult<StoredDocument<TShape['data']>>> {
    return this.#ctx.transport.json<StoredDocument<TShape['data']>>({
      method: 'POST',
      path: this.#path('documents'),
      json: data,
      options,
    });
  }

  get(id: string, options?: GetDocumentOptions<TShape['relation']>): Promise<SdkResult<StoredDocument<TShape['data']>>> {
    const include = options?.include;
    return this.#ctx.transport.json<StoredDocument<TShape['data']>>({
      method: 'GET',
      path: this.#path('documents', id),
      query: { include: include === undefined || include.length === 0 ? undefined : include.join(',') },
      options,
    });
  }

  update(
    id: string,
    patch: TShape['update'],
    options?: UpdateDocumentOptions<TShape['field']>,
  ): Promise<SdkResult<StoredDocument<TShape['data']>>> {
    const unset = options?.unset;
    return this.#ctx.transport.json<StoredDocument<TShape['data']>>({
      method: 'PATCH',
      path: this.#path('documents', id),
      query: { expectedUpdatedAt: expectedVersion(options?.expectedUpdatedAt) },
      json: unset === undefined || unset.length === 0 ? patch : { ...(patch as object), $unset: [...unset] },
      options,
    });
  }

  bulkUpdate(
    where: FilterInput<TShape['field'], TShape['relation']>,
    set: TShape['update'],
    options?: RequestOptions,
  ): Promise<SdkResult<BulkWriteResponse>> {
    return this.#ctx.transport.json<BulkWriteResponse>({
      method: 'POST',
      path: this.#path('bulk', 'update'),
      json: { where: resolveFilter(where), set },
      options,
    });
  }

  bulkDelete(where: FilterInput<TShape['field'], TShape['relation']>, options?: RequestOptions): Promise<SdkResult<BulkWriteResponse>> {
    return this.#ctx.transport.json<BulkWriteResponse>({
      method: 'POST',
      path: this.#path('bulk', 'delete'),
      json: { where: resolveFilter(where) },
      options,
    });
  }

  upsert(id: string, data: TShape['insert'], options?: RequestOptions): Promise<SdkResult<StoredDocument<TShape['data']>>> {
    return this.#ctx.transport.json<StoredDocument<TShape['data']>>({
      method: 'PUT',
      path: this.#path('documents', id),
      json: data,
      options,
    });
  }

  delete(id: string, options?: WriteConditionOptions): Promise<SdkResult<DeletedResponse>> {
    return this.#ctx.transport.json<DeletedResponse>({
      method: 'DELETE',
      path: this.#path('documents', id),
      query: { expectedUpdatedAt: expectedVersion(options?.expectedUpdatedAt) },
      options,
    });
  }

  query(): QueryBuilder<TShape> {
    return new QueryBuilder<TShape>((request, options) => this.runQuery(request, options));
  }

  runQuery(request: QueryRequest, options?: RequestOptions): Promise<SdkResult<QueryResponse<TShape['data']>>> {
    return this.#ctx.transport.json<QueryResponse<TShape['data']>>({
      method: 'POST',
      path: this.#path('query'),
      json: request,
      options,
    });
  }

  toAggregateRequest<const TGroup extends TShape['field'] = never, const TAs extends string = never>(
    input: AggregateInput<TShape['field'], TGroup, TAs>,
  ): AggregateRequest {
    return {
      ...(input.where === undefined ? {} : { where: resolveFilter(input.where) }),
      ...(input.groupBy === undefined ? {} : { groupBy: [...input.groupBy] }),
      ...(input.metrics === undefined
        ? {}
        : {
          metrics: input.metrics.map((metric) => ({
            as: metric.as,
            function: aggregateFunctionToWire[metric.function],
            ...(metric.field === undefined ? {} : { field: metric.field }),
          })),
        }),
    };
  }

  aggregate<const TGroup extends TShape['field'] = never, const TAs extends string = never>(
    input: AggregateInput<TShape['field'], TGroup, TAs>,
    options?: RequestOptions,
  ): Promise<SdkResult<AggregateResponse<TGroup | TAs>>> {
    return this.#ctx.transport.json<AggregateResponse<TGroup | TAs>>({
      method: 'POST',
      path: this.#path('aggregate'),
      json: this.toAggregateRequest(input),
      options,
    });
  }

  search(query: string, options?: SearchOptions): Promise<SdkResult<QueryResponse<TShape['data']>>> {
    const request: SearchRequest = {
      query,
      ...(options?.limit === undefined ? {} : { limit: options.limit }),
      ...(options?.offset === undefined ? {} : { offset: options.offset }),
    };
    return this.#ctx.transport.json<QueryResponse<TShape['data']>>({
      method: 'POST',
      path: this.#path('search'),
      json: request,
      options,
    });
  }

  #databasePath(...rest: readonly string[]): RequestPath {
    return pathOf('projects', this.#ctx.projectId, 'databases', this.#ctx.database, ...rest);
  }

  #path(...rest: readonly string[]): RequestPath {
    return this.#databasePath('collections', this.name, ...rest);
  }
}
