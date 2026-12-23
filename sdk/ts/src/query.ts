import {
  aggregateFunctionToWire,
  sortDirectionToWire,
  type AggregateFunction,
  type ComparisonOperator,
  type SortDirection,
} from './enums.js';
import { combine, comparison, resolveFilter, toFilterValue, type FilterInput, type FilterValue } from './filter.js';
import type { RequestOptions } from './http.js';
import type { CachedLiveSubscription, LiveCacheDatabase, LiveQueryCache } from './live/cache.js';
import { watchSourceOf, type LiveCacheIdentity } from './live/identity.js';
import type { LiveSessionOptions } from './live/options.js';
import type { LiveSession } from './live/session.js';
import type { LiveQueryHandle, LiveSnapshot } from './live/store.js';
import { streamCursorPages } from './pagination.js';
import { createSdkError, fail, ok, type SdkResult } from './result.js';
import type { CollectionShape } from './schema.js';
import type {
  AggregateRequest,
  AggregateResponse,
  FilterNode,
  IncludeSpec,
  QueryRequest,
  QueryResponse,
  SortSpec,
  StoredDocument,
} from './types.js';
import type { AggregateGroupEntry, ComputedSelect, Expression } from './types-expression.js';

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
  readonly computed?: readonly ComputedSelect[] | undefined;
}

interface FilterLink {
  readonly node: FilterNode;
  readonly prev: FilterLink | undefined;
  readonly count: number;
}

interface SortLink {
  readonly spec: SortSpec;
  readonly prev: SortLink | undefined;
  readonly count: number;
}

interface IncludeLink {
  readonly spec: IncludeSpec;
  readonly prev: IncludeLink | undefined;
  readonly count: number;
}

const EMPTY_STATE: QueryState = {
  where: undefined,
  sort: [],
  include: [],
  select: undefined,
  limit: undefined,
  offset: undefined,
};

function materializeWhere(head: FilterLink): FilterNode {
  if (head.count === 1) {
    return head.node;
  }
  let root = head;
  while (root.prev !== undefined) {
    root = root.prev;
  }
  const rootChildren = root.node.op === 'And' ? root.node.children : undefined;
  if (rootChildren !== undefined) {
    const baseLen = rootChildren.length;
    const total = baseLen + head.count - 1;
    const children = new Array<FilterNode>(total);
    for (let index = 0; index < baseLen; index++) {
      children[index] = rootChildren[index] as FilterNode;
    }
    let cursor: FilterLink | undefined = head;
    for (let index = total - 1; index >= baseLen; index--) {
      children[index] = (cursor as FilterLink).node;
      cursor = (cursor as FilterLink).prev;
    }
    return { op: 'And', children };
  }
  const children = new Array<FilterNode>(head.count);
  let cursor: FilterLink | undefined = head;
  for (let index = head.count - 1; index >= 0; index--) {
    children[index] = (cursor as FilterLink).node;
    cursor = (cursor as FilterLink).prev;
  }
  return { op: 'And', children };
}

function materializeSort(head: SortLink): SortSpec[] {
  const result = new Array<SortSpec>(head.count);
  let cursor: SortLink | undefined = head;
  for (let index = head.count - 1; index >= 0; index--) {
    result[index] = (cursor as SortLink).spec;
    cursor = (cursor as SortLink).prev;
  }
  return result;
}

function materializeInclude(head: IncludeLink): IncludeSpec[] {
  const result = new Array<IncludeSpec>(head.count);
  let cursor: IncludeLink | undefined = head;
  for (let index = head.count - 1; index >= 0; index--) {
    result[index] = (cursor as IncludeLink).spec;
    cursor = (cursor as IncludeLink).prev;
  }
  return result;
}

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
  readonly expr?: Expression;
}

export type AggregateSortInput<TName extends string = string> =
  | TName
  | `-${TName}`
  | { readonly field: TName; readonly direction?: SortDirection };

export interface AggregateInput<TField extends string = string, TGroup extends string = string, TAs extends string = string> {
  readonly where?: FilterInput<TField>;
  readonly groupBy?: readonly (TGroup | ComputedSelect<TAs>)[];
  readonly metrics?: readonly AggregateMetricInput<TField, TAs>[];
  readonly explain?: boolean;
  readonly numbers?: 'json' | 'text';
  readonly having?: FilterInput<NoInfer<TGroup | TAs>>;
  readonly sort?: readonly AggregateSortInput<NoInfer<TGroup | TAs>>[];
  readonly limit?: number;
  readonly cursor?: string | null;
}

function splitGroups(entries: readonly AggregateGroupEntry[]): Pick<AggregateRequest, 'groupBy' | 'groups'> {
  const first = entries.findIndex((entry) => typeof entry !== 'string');
  if (first < 0) {
    return { groupBy: [...entries] as string[] };
  }
  return { groupBy: entries.slice(0, first) as readonly string[], groups: entries.slice(first) };
}

export function toAggregateRequest<TField extends string, TGroup extends string, TAs extends string>(
  input: AggregateInput<TField, TGroup, TAs>,
): AggregateRequest {
  return {
    ...(input.where === undefined ? {} : { where: resolveFilter(input.where) }),
    ...(input.groupBy === undefined ? {} : splitGroups(input.groupBy)),
    ...(input.metrics === undefined
      ? {}
      : {
        metrics: input.metrics.map((metric) => ({
          as: metric.as,
          function: aggregateFunctionToWire[metric.function],
          ...(metric.field === undefined ? {} : { field: metric.field }),
          ...(metric.expr === undefined ? {} : { expr: metric.expr }),
        })),
      }),
    ...(input.explain === true ? { explain: true } : {}),
    ...(input.numbers === 'text' ? { numbers: 'Text' as const } : {}),
    ...(input.having === undefined ? {} : { having: resolveFilter(input.having as FilterInput) }),
    ...(input.sort === undefined ? {} : { sort: input.sort.map((entry) => toSortSpec(entry as SortInput)) }),
    ...(input.limit === undefined ? {} : { limit: input.limit }),
    ...(input.cursor === undefined || input.cursor === null || input.cursor === '' ? {} : { cursor: input.cursor }),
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

type WatchSourceInput<TShape extends CollectionShape> = QueryWatchSource<TShape> | (() => QueryWatchSource<TShape>);

let forkParent: QueryBuilder<CollectionShape, object> | null = null;

export class QueryBuilder<TShape extends CollectionShape, TIncluded extends object = {}> {
  readonly #execute: QueryExecutor;
  readonly #source: WatchSourceInput<TShape> | undefined;
  #where: FilterLink | undefined;
  #sort: SortLink | undefined;
  #include: IncludeLink | undefined;
  #select: readonly (string | ComputedSelect)[] | undefined;
  #limit: number | undefined;
  #offset: number | undefined;
  #cursor: string | undefined;
  #includeTotal: boolean | undefined;

  constructor(execute: QueryExecutor, state?: QueryState, source?: WatchSourceInput<TShape>) {
    if (forkParent !== null) {
      const parent = forkParent;
      forkParent = null;
      this.#execute = parent.#execute;
      this.#source = parent.#source as WatchSourceInput<TShape> | undefined;
      this.#where = parent.#where;
      this.#sort = parent.#sort;
      this.#include = parent.#include;
      this.#select = parent.#select;
      this.#limit = parent.#limit;
      this.#offset = parent.#offset;
      this.#cursor = parent.#cursor;
      this.#includeTotal = parent.#includeTotal;
      return;
    }
    this.#execute = execute;
    this.#source = source;
    if (state !== undefined && state !== EMPTY_STATE) {
      if (state.where !== undefined) {
        this.#where = { node: state.where, prev: undefined, count: 1 };
      }
      const sort = state.sort;
      if (sort.length > 0) {
        let head: SortLink | undefined;
        for (let index = 0; index < sort.length; index++) {
          head = { spec: sort[index] as SortSpec, prev: head, count: index + 1 };
        }
        this.#sort = head;
      }
      const include = state.include;
      if (include.length > 0) {
        let head: IncludeLink | undefined;
        for (let index = 0; index < include.length; index++) {
          head = { spec: include[index] as IncludeSpec, prev: head, count: index + 1 };
        }
        this.#include = head;
      }
      this.#select = state.computed === undefined ? state.select : [...(state.select ?? []), ...state.computed];
      this.#limit = state.limit;
      this.#offset = state.offset;
      this.#cursor = state.cursor;
      this.#includeTotal = state.includeTotal;
    }
  }

  get [watchSourceOf](): QueryWatchSource<TShape> | undefined {
    const source = this.#source;
    return typeof source === 'function' ? source() : source;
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
    const left = this.#where === undefined ? undefined : materializeWhere(this.#where);
    const next = this.#fork();
    next.#where = { node: combine('Or', left, toNode(args)), prev: undefined, count: 1 };
    return next;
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
    return this.#and({ op: 'Eq', field, value: toFilterValue(value) });
  }

  whereNeq<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K> | null): QueryBuilder<TShape, TIncluded> {
    return this.#and({ op: 'Neq', field, value: toFilterValue(value) });
  }

  whereGt<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K>): QueryBuilder<TShape, TIncluded> {
    return this.#and({ op: 'Gt', field, value: toFilterValue(value) });
  }

  whereGte<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K>): QueryBuilder<TShape, TIncluded> {
    return this.#and({ op: 'Gte', field, value: toFilterValue(value) });
  }

  whereLt<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K>): QueryBuilder<TShape, TIncluded> {
    return this.#and({ op: 'Lt', field, value: toFilterValue(value) });
  }

  whereLte<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K>): QueryBuilder<TShape, TIncluded> {
    return this.#and({ op: 'Lte', field, value: toFilterValue(value) });
  }

  whereIn<K extends TShape['field']>(field: K, values: readonly FilterValueFor<TShape['data'], K>[]): QueryBuilder<TShape, TIncluded> {
    return this.#and(comparison(field, 'in', values));
  }

  whereNotIn<K extends TShape['field']>(field: K, values: readonly FilterValueFor<TShape['data'], K>[]): QueryBuilder<TShape, TIncluded> {
    return this.#and(comparison(field, 'notIn', values));
  }

  whereContains<K extends TShape['field']>(field: K, value: string): QueryBuilder<TShape, TIncluded> {
    return this.#and({ op: 'Contains', field, value });
  }

  whereStartsWith<K extends TShape['field']>(field: K, value: string): QueryBuilder<TShape, TIncluded> {
    return this.#and({ op: 'StartsWith', field, value });
  }

  whereEndsWith<K extends TShape['field']>(field: K, value: string): QueryBuilder<TShape, TIncluded> {
    return this.#and({ op: 'EndsWith', field, value });
  }

  whereIsNull<K extends TShape['field']>(field: K): QueryBuilder<TShape, TIncluded> {
    return this.#and({ op: 'IsNull', field });
  }

  whereIsNotNull<K extends TShape['field']>(field: K): QueryBuilder<TShape, TIncluded> {
    return this.#and({ op: 'IsNull', field, value: false });
  }

  include<R extends TShape['relation'], A extends string = R>(
    relation: R,
    options?: IncludeOptions<A>,
  ): QueryBuilder<TShape, TIncluded & IncludedRelation<A>> {
    const next = this.#fork() as unknown as QueryBuilder<TShape, TIncluded & IncludedRelation<A>>;
    const prev = this.#include;
    next.#include = { spec: buildInclude(relation, options ?? {}), prev, count: prev === undefined ? 1 : prev.count + 1 };
    return next;
  }

  sort(field: TShape['field'] | Expression, direction: SortDirection = 'asc'): QueryBuilder<TShape, TIncluded> {
    const next = this.#fork();
    const prev = this.#sort;
    const wire = direction === 'desc' ? 'Desc' : direction === 'asc' ? 'Asc' : sortDirectionToWire[direction];
    const spec: SortSpec = typeof field === 'string' ? { field, direction: wire } : { field: '', direction: wire, expr: field };
    next.#sort = { spec, prev, count: prev === undefined ? 1 : prev.count + 1 };
    return next;
  }

  select(...fields: readonly (TShape['field'] | '*' | ComputedSelect)[]): QueryBuilder<TShape, TIncluded> {
    const next = this.#fork();
    next.#select = [...fields];
    return next;
  }

  limit(limit: number): QueryBuilder<TShape, TIncluded> {
    const next = this.#fork();
    next.#limit = limit;
    return next;
  }

  offset(offset: number): QueryBuilder<TShape, TIncluded> {
    const next = this.#fork();
    next.#offset = offset;
    return next;
  }

  cursor(cursor: string | null | undefined): QueryBuilder<TShape, TIncluded> {
    const next = this.#fork();
    next.#cursor = cursor === null || cursor === '' ? undefined : cursor;
    return next;
  }

  includeTotal(includeTotal: boolean = true): QueryBuilder<TShape, TIncluded> {
    const next = this.#fork();
    next.#includeTotal = includeTotal;
    return next;
  }

  toRequest(): QueryRequest {
    const request: MutableRequest = {};
    if (this.#where !== undefined) {
      request.where = materializeWhere(this.#where);
    }
    if (this.#sort !== undefined) {
      request.sort = materializeSort(this.#sort);
    }
    if (this.#include !== undefined) {
      request.include = materializeInclude(this.#include);
    }
    if (this.#select !== undefined) {
      const names = this.#select.filter((entry): entry is string => typeof entry === 'string');
      const computed = this.#select.filter((entry): entry is ComputedSelect => typeof entry !== 'string');
      if (names.length > 0 || computed.length === 0) {
        request.select = names;
      }
      if (computed.length > 0) {
        request.computed = computed;
      }
    }
    if (this.#limit !== undefined) {
      request.limit = this.#limit;
    }
    if (this.#offset !== undefined) {
      request.offset = this.#offset;
    }
    if (this.#cursor !== undefined) {
      request.cursor = this.#cursor;
    }
    if (this.#includeTotal !== undefined) {
      request.includeTotal = this.#includeTotal;
    }
    return request;
  }

  run(options?: RequestOptions): Promise<SdkResult<QueryResponse<TShape['data'] & TIncluded>>> {
    return this.#execute(this.toRequest(), options) as Promise<SdkResult<QueryResponse<TShape['data'] & TIncluded>>>;
  }

  async first(options?: RequestOptions): Promise<SdkResult<StoredDocument<TShape['data'] & TIncluded> | null>> {
    const next = this.#fork();
    next.#limit = 1;
    next.#includeTotal = false;
    const result = await next.run(options);
    return result.ok ? ok(result.data.items[0] ?? null) : result;
  }

  async *streamPages(options?: RequestOptions): AsyncGenerator<SdkResult<QueryResponse<TShape['data'] & TIncluded>>, void, void> {
    let first = true;
    yield* streamCursorPages<StoredDocument<TShape['data'] & TIncluded>, QueryResponse<TShape['data'] & TIncluded>>((cursor) => {
      if (first) {
        first = false;
        return this.run(options);
      }
      const next = this.#fork();
      next.#offset = undefined;
      next.#cursor = cursor;
      next.#includeTotal = false;
      return next.run(options);
    }, this.#cursor);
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
    const source = this[watchSourceOf];
    if (source === undefined) {
      throw missingWatchSource('watch()');
    }
    return source.watch(this, options);
  }

  subscribe(listener: QuerySnapshotListener<TShape['data'] & TIncluded>, options?: QuerySubscribeOptions): () => void {
    const source = this[watchSourceOf];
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
    const next = this.#fork();
    const prev = this.#where;
    next.#where = { node, prev, count: prev === undefined ? 1 : prev.count + 1 };
    return next;
  }

  #fork(): QueryBuilder<TShape, TIncluded> {
    forkParent = this as unknown as QueryBuilder<CollectionShape, object>;
    return new QueryBuilder<TShape, TIncluded>(this.#execute);
  }
}

const AGGREGATE_NUMBERS_IGNORED = 'The server ignored numbers: Text, so whole results could be rounded. Every server must run a version that supports it.';
const AGGREGATE_LIMIT_IGNORED = 'The server ignored limit and answered more rows. Every server must run a version that supports expressions.';
const AGGREGATE_EXPLAIN_IGNORED = 'The server ignored explain: true. Every server must run a version that supports it.';

export function checkAggregateAnswer<T extends AggregateResponse<string>>(request: AggregateRequest, answer: T): SdkResult<T> {
  if (request.numbers === 'Text' && answer.numbers !== 'Text') {
    return fail(createSdkError('parse', 'aggregate_option_ignored', AGGREGATE_NUMBERS_IGNORED, null, answer));
  }
  if (request.explain === true && answer.plan === undefined) {
    return fail(createSdkError('parse', 'aggregate_option_ignored', AGGREGATE_EXPLAIN_IGNORED, null, answer));
  }
  if (request.limit !== undefined && answer.rows.length > request.limit) {
    return fail(createSdkError('parse', 'aggregate_option_ignored', AGGREGATE_LIMIT_IGNORED, null, answer));
  }
  return ok(answer);
}
