import {
  aggregateFunctionToWire,
  sortDirectionToWire,
  type AggregateFunction,
  type ComparisonOperator,
  type SortDirection,
} from './enums.js';
import { combine, comparison, resolveFilter, type FilterInput, type FilterValue } from './filter.js';
import type { RequestOptions } from './http.js';
import type { CachedLiveSubscription, LiveCacheDatabase, LiveQueryCache } from './live/cache.js';
import { watchSourceOf, type LiveCacheIdentity } from './live/identity.js';
import type { LiveSessionOptions } from './live/options.js';
import type { LiveSession } from './live/session.js';
import type { LiveQueryHandle, LiveSnapshot } from './live/store.js';
import { streamCursorPages } from './pagination.js';
import { ok, type SdkResult } from './result.js';
import type { CollectionShape } from './schema.js';
import type {
  AggregateRequest,
  FilterNode,
  IncludeSpec,
  QueryRequest,
  QueryResponse,
  SortSpec,
  StoredDocument,
} from './types.js';

export type SortInput = string | { readonly field: string; readonly direction?: SortDirection };

export interface IncludeOptions<TAs extends string = string> {
  readonly as?: TAs;
  readonly where?: FilterInput;
  readonly sort?: readonly SortInput[];
  readonly limit?: number;
  readonly include?: readonly IncludeInput[];
}

export type IncludeInput = string | ({ readonly relation: string } & IncludeOptions);

type ScalarFilterValue<V> = V extends string
  ? string | Date
  : V extends number
    ? number
    : V extends boolean
      ? boolean
      : FilterValue;

export type FilterValueFor<TData, K> = K extends keyof TData
  ? unknown extends TData[K]
    ? FilterValue
    : ScalarFilterValue<NonNullable<TData[K]>>
  : FilterValue;

export type WhereValueArgs<TData, K, O extends ComparisonOperator> = O extends 'isNull'
  ? [isNull?: boolean]
  : O extends 'exists'
    ? [present?: boolean]
    : O extends 'in' | 'notIn'
      ? [values: readonly FilterValueFor<TData, K>[]]
      : O extends 'contains' | 'startsWith' | 'endsWith' | 'iContains'
        ? [value: string]
        : O extends 'arrayContains'
          ? [value: FilterValue]
          : O extends 'eq' | 'neq'
            ? [value: FilterValueFor<TData, K> | null]
            : [value: FilterValueFor<TData, K>];

export type QueryExecutor = (
  request: QueryRequest,
  options?: RequestOptions,
) => Promise<SdkResult<QueryResponse<unknown>>>;

export type IncludedRelation<TAs extends string> = { readonly [K in TAs]?: unknown };

export interface QueryState {
  readonly where: FilterNode | undefined;
  readonly sort: readonly SortSpec[];
  readonly include: readonly IncludeSpec[];
  readonly select: readonly string[] | undefined;
  readonly limit: number | undefined;
  readonly offset: number | undefined;
  readonly cursor?: string | undefined;
  readonly includeTotal?: boolean | undefined;
}

type Draft = { -readonly [K in keyof QueryState]: QueryState[K] };

const EMPTY_STATE: QueryState = {
  where: undefined,
  sort: [],
  include: [],
  select: undefined,
  limit: undefined,
  offset: undefined,
};

export function toSortSpec(input: SortInput): SortSpec {
  if (typeof input !== 'string') {
    return { field: input.field, direction: sortDirectionToWire[input.direction ?? 'asc'] };
  }
  const text = input.trim();
  if (text.startsWith('-')) {
    return { field: text.slice(1), direction: 'Desc' };
  }
  return { field: text.startsWith('+') ? text.slice(1) : text, direction: 'Asc' };
}

export function toSortSpecs(input: SortInput | readonly SortInput[] | undefined): SortSpec[] | undefined {
  if (input === undefined) {
    return undefined;
  }
  const list: readonly SortInput[] = typeof input === 'string' || !Array.isArray(input) ? [input as SortInput] : input;
  return list.map(toSortSpec);
}

export function toSortShorthand(spec: SortSpec): string {
  return spec.direction === 'Desc' ? `-${spec.field}` : spec.field;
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

export function toAggregateRequest<TField extends string, TGroup extends string, TAs extends string>(
  input: AggregateInput<TField, TGroup, TAs>,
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

export function toIncludeSpec(input: IncludeInput): IncludeSpec {
  if (typeof input === 'string') {
    return { relation: input };
  }
  const { relation, ...options } = input;
  return buildInclude(relation, options);
}

function buildInclude(relation: string, options: IncludeOptions): IncludeSpec {
  return {
    relation,
    ...(options.as === undefined ? {} : { as: options.as }),
    ...(options.where === undefined ? {} : { where: resolveFilter(options.where) }),
    ...(options.sort === undefined ? {} : { sort: options.sort.map(toSortSpec) }),
    ...(options.limit === undefined ? {} : { limit: options.limit }),
    ...(options.include === undefined ? {} : { include: options.include.map(toIncludeSpec) }),
  };
}

function toNode(args: readonly unknown[]): FilterNode {
  if (args.length === 1) {
    return resolveFilter(args[0] as FilterInput);
  }
  return comparison(args[0] as string, args[1] as ComparisonOperator, args[2] as FilterValue | readonly FilterValue[] | undefined);
}

export interface QueryWatchSource<TShape extends CollectionShape = CollectionShape> {
  readonly collection: string;
  readonly database: LiveCacheDatabase;
  readonly identity: LiveCacheIdentity;
  key(builder: QueryBuilder<TShape, object>): string;
  sharedCache(): LiveQueryCache;
  open<TIncluded extends object>(session: LiveSession, builder: QueryBuilder<TShape, TIncluded>): LiveQueryHandle<TShape['data'] & TIncluded>;
  watch<TIncluded extends object>(
    builder: QueryBuilder<TShape, TIncluded>,
    options: LiveSessionOptions | undefined,
  ): LiveQueryHandle<TShape['data'] & TIncluded>;
}

export interface QuerySubscribeOptions {
  readonly cache?: LiveQueryCache | undefined;
  readonly signal?: AbortSignal | undefined;
}

export type QuerySnapshotListener<T> = (snapshot: LiveSnapshot<T, string>) => void;

function missingWatchSource(method: string): Error {
  return new Error(`QueryBuilder.${method} needs a builder created by collection.query(); live query builder callbacks cannot watch.`);
}

function noopCleanup(): void {}

type MutableRequest = { -readonly [K in keyof QueryRequest]: QueryRequest[K] };

export class QueryBuilder<TShape extends CollectionShape, TIncluded extends object = {}> {
  readonly #execute: QueryExecutor;
  readonly #state: QueryState;
  readonly #source: QueryWatchSource<TShape> | undefined;

  constructor(execute: QueryExecutor, state: QueryState = EMPTY_STATE, source?: QueryWatchSource<TShape>) {
    this.#execute = execute;
    this.#state = state;
    this.#source = source;
  }

  get [watchSourceOf](): QueryWatchSource<TShape> | undefined {
    return this.#source;
  }

  where(filter: FilterInput<TShape['field'], TShape['relation']>): QueryBuilder<TShape, TIncluded>;
  where<K extends TShape['field'], O extends ComparisonOperator>(
    field: K,
    op: O,
    ...value: WhereValueArgs<TShape['data'], K, O>
  ): QueryBuilder<TShape, TIncluded>;
  where(...args: unknown[]): QueryBuilder<TShape, TIncluded> {
    return this.#and(toNode(args));
  }

  and(filter: FilterInput<TShape['field'], TShape['relation']>): QueryBuilder<TShape, TIncluded>;
  and<K extends TShape['field'], O extends ComparisonOperator>(
    field: K,
    op: O,
    ...value: WhereValueArgs<TShape['data'], K, O>
  ): QueryBuilder<TShape, TIncluded>;
  and(...args: unknown[]): QueryBuilder<TShape, TIncluded> {
    return this.#and(toNode(args));
  }

  or(filter: FilterInput<TShape['field'], TShape['relation']>): QueryBuilder<TShape, TIncluded>;
  or<K extends TShape['field'], O extends ComparisonOperator>(
    field: K,
    op: O,
    ...value: WhereValueArgs<TShape['data'], K, O>
  ): QueryBuilder<TShape, TIncluded>;
  or(...args: unknown[]): QueryBuilder<TShape, TIncluded> {
    return this.#with({ where: combine('Or', this.#state.where, toNode(args)) });
  }

  not(filter: FilterInput<TShape['field'], TShape['relation']>): QueryBuilder<TShape, TIncluded> {
    return this.#and({ op: 'Not', children: [resolveFilter(filter)] });
  }

  whereRelation(relation: TShape['relation'], where?: FilterInput): QueryBuilder<TShape, TIncluded> {
    const relationFilter = where === undefined ? undefined : resolveFilter(where);
    const node: FilterNode =
      relationFilter === undefined
        ? { op: 'Relation', relationName: relation }
        : { op: 'Relation', relationName: relation, relationFilter };
    return this.#and(node);
  }

  whereEq<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K> | null): QueryBuilder<TShape, TIncluded> {
    return this.#and(comparison(field, 'eq', value));
  }

  whereNeq<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K> | null): QueryBuilder<TShape, TIncluded> {
    return this.#and(comparison(field, 'neq', value));
  }

  whereGt<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K>): QueryBuilder<TShape, TIncluded> {
    return this.#and(comparison(field, 'gt', value));
  }

  whereGte<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K>): QueryBuilder<TShape, TIncluded> {
    return this.#and(comparison(field, 'gte', value));
  }

  whereLt<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K>): QueryBuilder<TShape, TIncluded> {
    return this.#and(comparison(field, 'lt', value));
  }

  whereLte<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K>): QueryBuilder<TShape, TIncluded> {
    return this.#and(comparison(field, 'lte', value));
  }

  whereIn<K extends TShape['field']>(field: K, values: readonly FilterValueFor<TShape['data'], K>[]): QueryBuilder<TShape, TIncluded> {
    return this.#and(comparison(field, 'in', values));
  }

  whereNotIn<K extends TShape['field']>(field: K, values: readonly FilterValueFor<TShape['data'], K>[]): QueryBuilder<TShape, TIncluded> {
    return this.#and(comparison(field, 'notIn', values));
  }

  whereContains<K extends TShape['field']>(field: K, value: string): QueryBuilder<TShape, TIncluded> {
    return this.#and(comparison(field, 'contains', value));
  }

  whereStartsWith<K extends TShape['field']>(field: K, value: string): QueryBuilder<TShape, TIncluded> {
    return this.#and(comparison(field, 'startsWith', value));
  }

  whereEndsWith<K extends TShape['field']>(field: K, value: string): QueryBuilder<TShape, TIncluded> {
    return this.#and(comparison(field, 'endsWith', value));
  }

  whereIsNull<K extends TShape['field']>(field: K): QueryBuilder<TShape, TIncluded> {
    return this.#and(comparison(field, 'isNull'));
  }

  whereIsNotNull<K extends TShape['field']>(field: K): QueryBuilder<TShape, TIncluded> {
    return this.#and(comparison(field, 'isNull', false));
  }

  include<R extends TShape['relation'], A extends string = R>(
    relation: R,
    options?: IncludeOptions<A>,
  ): QueryBuilder<TShape, TIncluded & IncludedRelation<A>> {
    const state: QueryState = { ...this.#state, include: [...this.#state.include, buildInclude(relation, options ?? {})] };
    return new QueryBuilder<TShape, TIncluded & IncludedRelation<A>>(this.#execute, state, this.#source);
  }

  sort(field: TShape['field'], direction: SortDirection = 'asc'): QueryBuilder<TShape, TIncluded> {
    return this.#with({ sort: [...this.#state.sort, { field, direction: sortDirectionToWire[direction] }] });
  }

  select(...fields: readonly TShape['field'][]): QueryBuilder<TShape, TIncluded> {
    return this.#with({ select: [...fields] });
  }

  limit(limit: number): QueryBuilder<TShape, TIncluded> {
    return this.#with({ limit });
  }

  offset(offset: number): QueryBuilder<TShape, TIncluded> {
    return this.#with({ offset });
  }

  cursor(cursor: string | null | undefined): QueryBuilder<TShape, TIncluded> {
    return this.#with({ cursor: cursor === null || cursor === '' ? undefined : cursor });
  }

  includeTotal(includeTotal: boolean = true): QueryBuilder<TShape, TIncluded> {
    return this.#with({ includeTotal });
  }

  toRequest(): QueryRequest {
    const state = this.#state;
    const request: MutableRequest = {};
    if (state.where !== undefined) {
      request.where = state.where;
    }
    if (state.sort.length > 0) {
      request.sort = state.sort.slice();
    }
    if (state.include.length > 0) {
      request.include = state.include.slice();
    }
    if (state.select !== undefined) {
      request.select = state.select.slice();
    }
    if (state.limit !== undefined) {
      request.limit = state.limit;
    }
    if (state.offset !== undefined) {
      request.offset = state.offset;
    }
    if (state.cursor !== undefined) {
      request.cursor = state.cursor;
    }
    if (state.includeTotal !== undefined) {
      request.includeTotal = state.includeTotal;
    }
    return request;
  }

  run(options?: RequestOptions): Promise<SdkResult<QueryResponse<TShape['data'] & TIncluded>>> {
    return this.#execute(this.toRequest(), options) as Promise<SdkResult<QueryResponse<TShape['data'] & TIncluded>>>;
  }

  async first(options?: RequestOptions): Promise<SdkResult<StoredDocument<TShape['data'] & TIncluded> | null>> {
    const result = await this.#with({ limit: 1, includeTotal: false }).run(options);
    return result.ok ? ok(result.data.items[0] ?? null) : result;
  }

  async *streamPages(options?: RequestOptions): AsyncGenerator<SdkResult<QueryResponse<TShape['data'] & TIncluded>>, void, void> {
    let first = true;
    yield* streamCursorPages<StoredDocument<TShape['data'] & TIncluded>, QueryResponse<TShape['data'] & TIncluded>>((cursor) => {
      const builder = first ? this : this.#with({ offset: undefined, cursor, includeTotal: false });
      first = false;
      return builder.run(options);
    }, this.#state.cursor);
  }

  async *streamItems(options?: RequestOptions): AsyncGenerator<SdkResult<StoredDocument<TShape['data'] & TIncluded>>, void, void> {
    for await (const page of this.includeTotal(false).streamPages(options)) {
      if (!page.ok) {
        yield page;
        return;
      }
      for (const item of page.data.items) {
        yield ok(item);
      }
    }
  }

  watch(options?: LiveSessionOptions): LiveQueryHandle<TShape['data'] & TIncluded> {
    const source = this.#source;
    if (source === undefined) {
      throw missingWatchSource('watch()');
    }
    return source.watch(this, options);
  }

  subscribe(listener: QuerySnapshotListener<TShape['data'] & TIncluded>, options?: QuerySubscribeOptions): () => void {
    const source = this.#source;
    if (source === undefined) {
      throw missingWatchSource('subscribe()');
    }
    const signal = options?.signal;
    if (signal?.aborted === true) {
      return noopCleanup;
    }
    const cache = options?.cache ?? source.sharedCache();
    const subscription: CachedLiveSubscription<TShape['data'] & TIncluded, string> = cache.acquireWatch(this);
    const release = subscription.retain();
    const handle = subscription.handle;
    let last = handle.get();
    let active = true;
    const unsubscribe = handle.subscribe(() => {
      const next = handle.get();
      if (active && next !== last) {
        last = next;
        listener(next);
      }
    });
    const onAbort = (): void => cleanup();
    const cleanup = (): void => {
      if (!active) {
        return;
      }
      active = false;
      signal?.removeEventListener('abort', onAbort);
      unsubscribe();
      release();
    };
    signal?.addEventListener('abort', onAbort, { once: true });
    try {
      listener(last);
    } catch (cause) {
      cleanup();
      throw cause;
    }
    return cleanup;
  }

  #and(node: FilterNode): QueryBuilder<TShape, TIncluded> {
    return this.#with({ where: combine('And', this.#state.where, node) });
  }

  #with(changes: Partial<Draft>): QueryBuilder<TShape, TIncluded> {
    return new QueryBuilder<TShape, TIncluded>(this.#execute, { ...this.#state, ...changes }, this.#source);
  }
}
