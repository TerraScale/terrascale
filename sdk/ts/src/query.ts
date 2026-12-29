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
  JsonValue,
  QueryRequest,
  QueryResponse,
  SortSpec,
  StoredDocument,
  WireSortDirection,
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

type ScalarFilterValue<V> = V extends string ? string | Date : V extends number ? number : V extends boolean ? boolean : FilterValue;

export type FilterValueFor<TData, K> = K extends keyof TData
  ? unknown extends TData[K] ? FilterValue : ScalarFilterValue<NonNullable<TData[K]>>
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

export type QueryExecutor = (request: QueryRequest, options?: RequestOptions) => Promise<SdkResult<QueryResponse<unknown>>>;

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

export function toSortSpec(input: SortInput): SortSpec {
  if (typeof input !== 'string') {
    return { field: input.field, direction: sortDirectionToWire[input.direction ?? 'asc'] };
  }
  const text = input.trim();
  if (text.startsWith('-')) return { field: text.slice(1), direction: 'Desc' };
  return { field: text.startsWith('+') ? text.slice(1) : text, direction: 'Asc' };
}

export function toSortSpecs(input: SortInput | readonly SortInput[] | undefined): SortSpec[] | undefined {
  if (input === undefined) return undefined;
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

export type AggregateSortInput<TName extends string = string> = TName | `-${TName}` | { readonly field: TName; readonly direction?: SortDirection };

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
  return first < 0 ? { groupBy: [...entries] as string[] } : { groupBy: entries.slice(0, first) as readonly string[], groups: entries.slice(first) };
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
  if (typeof input === 'string') return { relation: input };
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
  return args.length === 1
    ? resolveFilter(args[0] as FilterInput)
    : comparison(args[0] as string, args[1] as ComparisonOperator, args[2] as FilterValue | readonly FilterValue[] | undefined);
}

export interface QueryWatchSource<TShape extends CollectionShape = CollectionShape> {
  readonly collection: string;
  readonly database: LiveCacheDatabase;
  readonly identity: LiveCacheIdentity;
  key(builder: QueryBuilder<TShape, object>): string;
  sharedCache(): LiveQueryCache;
  open<TIncluded extends object>(session: LiveSession, builder: QueryBuilder<TShape, TIncluded>): LiveQueryHandle<TShape['data'] & TIncluded>;
  watch<TIncluded extends object>(builder: QueryBuilder<TShape, TIncluded>, options: LiveSessionOptions | undefined): LiveQueryHandle<TShape['data'] & TIncluded>;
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
type AnyBuilder = QueryBuilder<CollectionShape, object>;

interface QueryRoot {
  readonly execute: QueryExecutor;
  readonly source: WatchSourceInput<CollectionShape> | undefined;
}

const TAG_ROOT = 0;
const TAG_WHERE_SIMPLE = 1;
const TAG_WHERE_NODE = 2;
const TAG_WHERE_ROOT_AND = 3;
const TAG_WHERE_OR_ROOT = 4;
const TAG_WHERE_IS_NULL = 5;
const TAG_SORT = 6;
const TAG_SORT_SPEC = 7;
const TAG_INCLUDE = 8;
const TAG_SELECT = 9;
const TAG_LIMIT = 10;
const TAG_OFFSET = 11;
const TAG_CURSOR = 12;
const TAG_INCLUDE_TOTAL = 13;

const FLAG_INCLUDE = 16;
const FLAG_SELECT = 32;
const FLAG_CURSOR = 64;
const FLAG_TOTAL = 128;
const FLAG_COMPLEX_WHERE = 256;
const FLAG_LIMIT = 512;
const FLAG_OFFSET = 1024;
const FLAGS_MASK = 2032;
const FAST_BLOCK_MASK = 496;
const LIMIT_OFFSET_MASK = 1536;

let stepPrev: AnyBuilder | undefined;
let stepRoot: QueryRoot | undefined;
let stepTag = 0;
let stepOp = '';
let stepField = '';
let stepVal: unknown;
let stepWc = 0;
let stepSc = 0;

function spawn<TShape extends CollectionShape, TIncluded extends object>(
  prev: QueryBuilder<TShape, object>,
  tag: number,
  op: string,
  field: string,
  val: unknown,
  wc: number,
  sc: number,
): QueryBuilder<TShape, TIncluded> {
  stepPrev = prev as unknown as AnyBuilder;
  stepRoot = prev._root;
  stepTag = tag;
  stepOp = op;
  stepField = field;
  stepVal = val;
  stepWc = wc;
  stepSc = sc;
  return new QueryBuilder<TShape, TIncluded>(prev._root.execute);
}

function normVal(value: FilterValue | undefined): FilterValue | null {
  if (value === undefined) return null;
  return typeof value === 'object' && value !== null ? toFilterValue(value) : value;
}

function nodeOf(cur: AnyBuilder, kind: number): FilterNode {
  if (kind === TAG_WHERE_SIMPLE) {
    return { op: cur._op as FilterNode['op'], field: cur._field, value: cur._val as JsonValue };
  }
  if (kind === TAG_WHERE_IS_NULL) {
    return cur._val === false ? { op: 'IsNull', field: cur._field, value: false } : { op: 'IsNull', field: cur._field };
  }
  return cur._val as FilterNode;
}

function materializeWhereFrom(head: AnyBuilder): FilterNode | undefined {
  const wc = head._wc;
  if (wc === 0) return undefined;
  const wArr = wc > 1 ? new Array<FilterNode>(wc) : undefined;
  let single: FilterNode | undefined;
  let wi = wc - 1;
  let cur: AnyBuilder | undefined = head;
  while (cur !== undefined) {
    const kind = cur._tag & 15;
    if (kind === TAG_WHERE_SIMPLE || kind === TAG_WHERE_IS_NULL || kind === TAG_WHERE_NODE) {
      const node = nodeOf(cur, kind);
      if (wArr !== undefined) wArr[wi--] = node;
      else { single = node; break; }
    } else if (kind === TAG_WHERE_OR_ROOT) {
      if (wArr !== undefined) wArr[wi] = cur._val as FilterNode;
      else single = cur._val as FilterNode;
      break;
    } else if (kind === TAG_WHERE_ROOT_AND) {
      const base = cur._val as readonly FilterNode[];
      if (wArr !== undefined) {
        for (let i = base.length - 1; i >= 0; i--) wArr[wi--] = base[i] as FilterNode;
      }
      break;
    }
    cur = cur._prev;
  }
  return wArr !== undefined ? { op: 'And', children: wArr } : single;
}

function seedTail(start: AnyBuilder, state: QueryState): AnyBuilder {
  let cur = start;
  if (state.where !== undefined) {
    const node = state.where;
    cur = node.op === 'And' && node.children !== undefined && node.children.length > 0
      ? spawn(cur, TAG_WHERE_ROOT_AND | FLAG_COMPLEX_WHERE, '', '', node.children, node.children.length, 0)
      : spawn(cur, TAG_WHERE_NODE, '', '', node, 1, 0);
  }
  for (let i = 0; i < state.sort.length; i++) {
    const spec = state.sort[i] as SortSpec;
    cur = spec.expr === undefined
      ? spawn(cur, TAG_SORT | (cur._tag & FLAGS_MASK), spec.direction ?? 'Asc', spec.field, undefined, cur._wc, cur._sc + 1)
      : spawn(cur, TAG_SORT_SPEC | (cur._tag & FLAGS_MASK), '', '', spec, cur._wc, cur._sc + 1);
  }
  for (let i = 0; i < state.include.length; i++) {
    cur = spawn(cur, TAG_INCLUDE | (cur._tag & FLAGS_MASK) | FLAG_INCLUDE, '', '', state.include[i], cur._wc, cur._sc);
  }
  const select = state.computed === undefined ? state.select : [...(state.select ?? []), ...state.computed];
  if (select !== undefined) cur = spawn(cur, TAG_SELECT | (cur._tag & FLAGS_MASK) | FLAG_SELECT, '', '', select, cur._wc, cur._sc);
  if (state.limit !== undefined) cur = spawn(cur, TAG_LIMIT | (cur._tag & FLAGS_MASK) | FLAG_LIMIT, '', '', state.limit, cur._wc, cur._sc);
  if (state.offset !== undefined) cur = spawn(cur, TAG_OFFSET | (cur._tag & FLAGS_MASK) | FLAG_OFFSET, '', '', state.offset, cur._wc, cur._sc);
  if (state.cursor !== undefined) cur = spawn(cur, TAG_CURSOR | (cur._tag & FLAGS_MASK) | FLAG_CURSOR, '', '', state.cursor, cur._wc, cur._sc);
  if (state.includeTotal !== undefined) cur = spawn(cur, TAG_INCLUDE_TOTAL | (cur._tag & FLAGS_MASK) | FLAG_TOTAL, '', '', state.includeTotal, cur._wc, cur._sc);
  return cur;
}

function toRequestSlow(head: AnyBuilder): QueryRequest {
  const tag = head._tag;
  const wc = head._wc;
  const sc = head._sc;
  const wArr = wc > 1 ? new Array<FilterNode>(wc) : undefined;
  const sArr = sc > 0 ? new Array<SortSpec>(sc) : undefined;
  let singleWhere: FilterNode | undefined;
  let whereDone = wc === 0;
  let includes: IncludeSpec[] | undefined;
  let incCount = 0;
  if ((tag & FLAG_INCLUDE) !== 0) {
    for (let p: AnyBuilder | undefined = head; p !== undefined; p = p._prev) {
      if ((p._tag & 15) === TAG_INCLUDE) incCount++;
    }
    if (incCount > 0) includes = new Array<IncludeSpec>(incCount);
  }
  let select: readonly (string | ComputedSelect)[] | undefined;
  let selectSeen = false;
  let limit: number | undefined;
  let limitSeen = false;
  let offset: number | undefined;
  let offsetSeen = false;
  let cursor: string | undefined;
  let cursorSeen = false;
  let includeTotal: boolean | undefined;
  let totalSeen = false;
  let wi = wc - 1;
  let si = sc - 1;
  let ii = incCount - 1;
  for (let cur: AnyBuilder | undefined = head; cur !== undefined; cur = cur._prev) {
    const kind = cur._tag & 15;
    if (!whereDone && kind >= TAG_WHERE_SIMPLE && kind <= TAG_WHERE_IS_NULL) {
      if (kind === TAG_WHERE_OR_ROOT) {
        if (wArr !== undefined) wArr[wi] = cur._val as FilterNode;
        else singleWhere = cur._val as FilterNode;
        whereDone = true;
      } else if (kind === TAG_WHERE_ROOT_AND) {
        const base = cur._val as readonly FilterNode[];
        if (wArr !== undefined) {
          for (let i = base.length - 1; i >= 0; i--) wArr[wi--] = base[i] as FilterNode;
        }
        whereDone = true;
      } else {
        const node = nodeOf(cur, kind);
        if (wArr !== undefined) wArr[wi--] = node;
        else { singleWhere = node; whereDone = true; }
      }
      continue;
    }
    if (kind === TAG_SORT) (sArr as SortSpec[])[si--] = { field: cur._field, direction: cur._op as WireSortDirection };
    else if (kind === TAG_SORT_SPEC) (sArr as SortSpec[])[si--] = cur._val as SortSpec;
    else if (kind === TAG_INCLUDE) (includes as IncludeSpec[])[ii--] = cur._val as IncludeSpec;
    else if (kind === TAG_SELECT && !selectSeen) { selectSeen = true; select = cur._val as readonly (string | ComputedSelect)[]; }
    else if (kind === TAG_LIMIT && !limitSeen) { limitSeen = true; limit = cur._val as number; }
    else if (kind === TAG_OFFSET && !offsetSeen) { offsetSeen = true; offset = cur._val as number | undefined; }
    else if (kind === TAG_CURSOR && !cursorSeen) { cursorSeen = true; cursor = cur._val as string | undefined; }
    else if (kind === TAG_INCLUDE_TOTAL && !totalSeen) { totalSeen = true; includeTotal = cur._val as boolean; }
  }
  const request: MutableRequest = {};
  if (wc > 0) request.where = wArr !== undefined ? { op: 'And', children: wArr } : (singleWhere as FilterNode);
  if (sArr !== undefined) request.sort = sArr;
  if (includes !== undefined) request.include = includes;
  if (select !== undefined) {
    const names = select.filter((entry): entry is string => typeof entry === 'string');
    const computed = select.filter((entry): entry is ComputedSelect => typeof entry !== 'string');
    if (names.length > 0 || computed.length === 0) request.select = names;
    if (computed.length > 0) request.computed = computed;
  }
  if (limit !== undefined) request.limit = limit;
  if (offset !== undefined) request.offset = offset;
  if (cursor !== undefined) request.cursor = cursor;
  if (includeTotal !== undefined) request.includeTotal = includeTotal;
  return request;
}

export class QueryBuilder<TShape extends CollectionShape, TIncluded extends object = {}> {
  readonly _prev: AnyBuilder | undefined;
  readonly _root: QueryRoot;
  readonly _tag: number;
  readonly _op: string;
  readonly _field: string;
  readonly _val: unknown;
  readonly _wc: number;
  readonly _sc: number;

  constructor(execute: QueryExecutor, state?: QueryState, source?: WatchSourceInput<TShape>) {
    if (stepRoot !== undefined) {
      this._prev = stepPrev;
      this._root = stepRoot;
      this._tag = stepTag;
      this._op = stepOp;
      this._field = stepField;
      this._val = stepVal;
      this._wc = stepWc;
      this._sc = stepSc;
      stepRoot = undefined;
      stepPrev = undefined;
      stepVal = undefined;
      return;
    }
    this._root = { execute, source: source as WatchSourceInput<CollectionShape> | undefined };
    this._prev = undefined;
    this._tag = TAG_ROOT;
    this._op = '';
    this._field = '';
    this._val = undefined;
    this._wc = 0;
    this._sc = 0;
    if (state !== undefined) {
      const base = new QueryBuilder<TShape, TIncluded>(execute, undefined, source) as unknown as AnyBuilder;
      const cur = seedTail(base, state);
      if (cur !== base) {
        this._prev = cur._prev;
        this._tag = cur._tag;
        this._op = cur._op;
        this._field = cur._field;
        this._val = cur._val;
        this._wc = cur._wc;
        this._sc = cur._sc;
      }
    }
  }

  get [watchSourceOf](): QueryWatchSource<TShape> | undefined {
    const source = this._root.source as WatchSourceInput<TShape> | undefined;
    return typeof source === 'function' ? source() : source;
  }

  where(filter: FilterInput<TShape['field'], TShape['relation']>): QueryBuilder<TShape, TIncluded>;
  where<K extends TShape['field'], O extends ComparisonOperator>(field: K, op: O, ...value: WhereValueArgs<TShape['data'], K, O>): QueryBuilder<TShape, TIncluded>;
  where(...args: unknown[]): QueryBuilder<TShape, TIncluded> { return this.#andNode(toNode(args)); }

  and(filter: FilterInput<TShape['field'], TShape['relation']>): QueryBuilder<TShape, TIncluded>;
  and<K extends TShape['field'], O extends ComparisonOperator>(field: K, op: O, ...value: WhereValueArgs<TShape['data'], K, O>): QueryBuilder<TShape, TIncluded>;
  and(...args: unknown[]): QueryBuilder<TShape, TIncluded> { return this.#andNode(toNode(args)); }

  or(filter: FilterInput<TShape['field'], TShape['relation']>): QueryBuilder<TShape, TIncluded>;
  or<K extends TShape['field'], O extends ComparisonOperator>(field: K, op: O, ...value: WhereValueArgs<TShape['data'], K, O>): QueryBuilder<TShape, TIncluded>;
  or(...args: unknown[]): QueryBuilder<TShape, TIncluded> {
    const combined = combine('Or', materializeWhereFrom(this as unknown as AnyBuilder), toNode(args));
    return spawn(this, TAG_WHERE_OR_ROOT | (this._tag & FLAGS_MASK) | FLAG_COMPLEX_WHERE, '', '', combined, 1, this._sc);
  }

  not(filter: FilterInput<TShape['field'], TShape['relation']>): QueryBuilder<TShape, TIncluded> {
    return this.#andNode({ op: 'Not', children: [resolveFilter(filter)] });
  }

  whereRelation(relation: TShape['relation'], where?: FilterInput): QueryBuilder<TShape, TIncluded> {
    const rf = where === undefined ? undefined : resolveFilter(where);
    return this.#andNode(rf === undefined ? { op: 'Relation', relationName: relation } : { op: 'Relation', relationName: relation, relationFilter: rf });
  }

  whereEq<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K> | null): QueryBuilder<TShape, TIncluded> {
    return spawn(this, TAG_WHERE_SIMPLE | (this._tag & FLAGS_MASK), 'Eq', field, normVal(value), this._wc + 1, this._sc);
  }

  whereNeq<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K> | null): QueryBuilder<TShape, TIncluded> {
    return spawn(this, TAG_WHERE_SIMPLE | (this._tag & FLAGS_MASK), 'Neq', field, normVal(value), this._wc + 1, this._sc);
  }

  whereGt<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K>): QueryBuilder<TShape, TIncluded> {
    return spawn(this, TAG_WHERE_SIMPLE | (this._tag & FLAGS_MASK), 'Gt', field, normVal(value), this._wc + 1, this._sc);
  }

  whereGte<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K>): QueryBuilder<TShape, TIncluded> {
    return spawn(this, TAG_WHERE_SIMPLE | (this._tag & FLAGS_MASK), 'Gte', field, normVal(value), this._wc + 1, this._sc);
  }

  whereLt<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K>): QueryBuilder<TShape, TIncluded> {
    return spawn(this, TAG_WHERE_SIMPLE | (this._tag & FLAGS_MASK), 'Lt', field, normVal(value), this._wc + 1, this._sc);
  }

  whereLte<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K>): QueryBuilder<TShape, TIncluded> {
    return spawn(this, TAG_WHERE_SIMPLE | (this._tag & FLAGS_MASK), 'Lte', field, normVal(value), this._wc + 1, this._sc);
  }

  whereIn<K extends TShape['field']>(field: K, values: readonly FilterValueFor<TShape['data'], K>[]): QueryBuilder<TShape, TIncluded> {
    return this.#andNode(comparison(field, 'in', values));
  }

  whereNotIn<K extends TShape['field']>(field: K, values: readonly FilterValueFor<TShape['data'], K>[]): QueryBuilder<TShape, TIncluded> {
    return this.#andNode(comparison(field, 'notIn', values));
  }

  whereContains<K extends TShape['field']>(field: K, value: string): QueryBuilder<TShape, TIncluded> {
    return spawn(this, TAG_WHERE_SIMPLE | (this._tag & FLAGS_MASK), 'Contains', field, value, this._wc + 1, this._sc);
  }

  whereStartsWith<K extends TShape['field']>(field: K, value: string): QueryBuilder<TShape, TIncluded> {
    return spawn(this, TAG_WHERE_SIMPLE | (this._tag & FLAGS_MASK), 'StartsWith', field, value, this._wc + 1, this._sc);
  }

  whereEndsWith<K extends TShape['field']>(field: K, value: string): QueryBuilder<TShape, TIncluded> {
    return spawn(this, TAG_WHERE_SIMPLE | (this._tag & FLAGS_MASK), 'EndsWith', field, value, this._wc + 1, this._sc);
  }

  whereIsNull<K extends TShape['field']>(field: K): QueryBuilder<TShape, TIncluded> {
    return spawn(this, TAG_WHERE_IS_NULL | (this._tag & FLAGS_MASK), '', field, undefined, this._wc + 1, this._sc);
  }

  whereIsNotNull<K extends TShape['field']>(field: K): QueryBuilder<TShape, TIncluded> {
    return spawn(this, TAG_WHERE_IS_NULL | (this._tag & FLAGS_MASK), '', field, false, this._wc + 1, this._sc);
  }

  include<R extends TShape['relation'], A extends string = R>(
    relation: R,
    options?: IncludeOptions<A>,
  ): QueryBuilder<TShape, TIncluded & IncludedRelation<A>> {
    return spawn<TShape, TIncluded & IncludedRelation<A>>(this, TAG_INCLUDE | (this._tag & FLAGS_MASK) | FLAG_INCLUDE, '', '', buildInclude(relation, options ?? {}), this._wc, this._sc);
  }

  sort(field: TShape['field'] | Expression, direction: SortDirection = 'asc'): QueryBuilder<TShape, TIncluded> {
    const wire: WireSortDirection = direction === 'desc' ? 'Desc' : direction === 'asc' ? 'Asc' : sortDirectionToWire[direction];
    return typeof field === 'string'
      ? spawn(this, TAG_SORT | (this._tag & FLAGS_MASK), wire, field, undefined, this._wc, this._sc + 1)
      : spawn(this, TAG_SORT_SPEC | (this._tag & FLAGS_MASK), '', '', { field: '', direction: wire, expr: field }, this._wc, this._sc + 1);
  }

  select(...fields: readonly (TShape['field'] | '*' | ComputedSelect)[]): QueryBuilder<TShape, TIncluded> {
    return spawn(this, TAG_SELECT | (this._tag & FLAGS_MASK) | FLAG_SELECT, '', '', [...fields], this._wc, this._sc);
  }

  limit(limit: number): QueryBuilder<TShape, TIncluded> {
    return spawn(this, TAG_LIMIT | (this._tag & FLAGS_MASK) | FLAG_LIMIT, '', '', limit, this._wc, this._sc);
  }

  offset(offset: number): QueryBuilder<TShape, TIncluded> {
    return spawn(this, TAG_OFFSET | (this._tag & FLAGS_MASK) | FLAG_OFFSET, '', '', offset, this._wc, this._sc);
  }

  cursor(cursor: string | null | undefined): QueryBuilder<TShape, TIncluded> {
    return spawn(this, TAG_CURSOR | (this._tag & FLAGS_MASK) | FLAG_CURSOR, '', '', cursor === null || cursor === '' ? undefined : cursor, this._wc, this._sc);
  }

  includeTotal(includeTotal: boolean = true): QueryBuilder<TShape, TIncluded> {
    return spawn(this, TAG_INCLUDE_TOTAL | (this._tag & FLAGS_MASK) | FLAG_TOTAL, '', '', includeTotal, this._wc, this._sc);
  }

  toRequest(): QueryRequest {
    const tag = this._tag;
    const wc = this._wc;
    const sc = this._sc;
    if ((tag & FAST_BLOCK_MASK) !== 0 || (tag & LIMIT_OFFSET_MASK) !== LIMIT_OFFSET_MASK || wc === 0 || sc === 0) {
      return toRequestSlow(this as unknown as AnyBuilder);
    }
    const wArr = wc > 1 ? new Array<FilterNode>(wc) : undefined;
    const sArr = new Array<SortSpec>(sc);
    let singleWhere: FilterNode | undefined;
    let limit = 0;
    let offset = 0;
    let limitSeen = false;
    let offsetSeen = false;
    let wi = wc - 1;
    let si = sc - 1;
    for (let cur: AnyBuilder | undefined = this as unknown as AnyBuilder; cur !== undefined; cur = cur._prev) {
      const kind = cur._tag & 15;
      if (kind === TAG_WHERE_SIMPLE) {
        const node: FilterNode = { op: cur._op as FilterNode['op'], field: cur._field, value: cur._val as JsonValue };
        if (wArr !== undefined) wArr[wi--] = node;
        else singleWhere = node;
      } else if (kind === TAG_WHERE_IS_NULL) {
        const node: FilterNode = cur._val === false ? { op: 'IsNull', field: cur._field, value: false } : { op: 'IsNull', field: cur._field };
        if (wArr !== undefined) wArr[wi--] = node;
        else singleWhere = node;
      } else if (kind === TAG_SORT) {
        sArr[si--] = { field: cur._field, direction: cur._op as WireSortDirection };
      } else if (kind === TAG_WHERE_NODE) {
        const node = cur._val as FilterNode;
        if (wArr !== undefined) wArr[wi--] = node;
        else singleWhere = node;
      } else if (kind === TAG_SORT_SPEC) {
        sArr[si--] = cur._val as SortSpec;
      } else if (kind === TAG_LIMIT) {
        if (!limitSeen) { limitSeen = true; limit = cur._val as number; }
      } else if (kind === TAG_OFFSET) {
        if (!offsetSeen) { offsetSeen = true; offset = cur._val as number; }
      }
    }
    return { where: wArr !== undefined ? { op: 'And', children: wArr } : (singleWhere as FilterNode), sort: sArr, limit, offset };
  }

  run(options?: RequestOptions): Promise<SdkResult<QueryResponse<TShape['data'] & TIncluded>>> {
    return this._root.execute(this.toRequest(), options) as Promise<SdkResult<QueryResponse<TShape['data'] & TIncluded>>>;
  }

  async first(options?: RequestOptions): Promise<SdkResult<StoredDocument<TShape['data'] & TIncluded> | null>> {
    const withLimit = spawn<TShape, TIncluded>(this, TAG_LIMIT | (this._tag & FLAGS_MASK) | FLAG_LIMIT, '', '', 1, this._wc, this._sc);
    const next = spawn<TShape, TIncluded>(withLimit, TAG_INCLUDE_TOTAL | (withLimit._tag & FLAGS_MASK) | FLAG_TOTAL, '', '', false, withLimit._wc, withLimit._sc);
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
      const noOff = spawn<TShape, TIncluded>(this, TAG_OFFSET | (this._tag & FLAGS_MASK) | FLAG_OFFSET, '', '', undefined, this._wc, this._sc);
      const withCur = spawn<TShape, TIncluded>(noOff, TAG_CURSOR | (noOff._tag & FLAGS_MASK) | FLAG_CURSOR, '', '', cursor, noOff._wc, noOff._sc);
      return spawn<TShape, TIncluded>(withCur, TAG_INCLUDE_TOTAL | (withCur._tag & FLAGS_MASK) | FLAG_TOTAL, '', '', false, withCur._wc, withCur._sc).run(options);
    }, this.#currentCursor());
  }

  async *streamItems(options?: RequestOptions): AsyncGenerator<SdkResult<StoredDocument<TShape['data'] & TIncluded>>, void, void> {
    for await (const page of this.includeTotal(false).streamPages(options)) {
      if (!page.ok) {
        yield page;
        return;
      }
      for (const item of page.data.items) yield ok(item);
    }
  }

  watch(options?: LiveSessionOptions): LiveQueryHandle<TShape['data'] & TIncluded> {
    const source = this[watchSourceOf];
    if (source === undefined) throw missingWatchSource('watch()');
    return source.watch(this, options);
  }

  subscribe(listener: QuerySnapshotListener<TShape['data'] & TIncluded>, options?: QuerySubscribeOptions): () => void {
    const source = this[watchSourceOf];
    if (source === undefined) throw missingWatchSource('subscribe()');
    const signal = options?.signal;
    if (signal?.aborted === true) return noopCleanup;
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
      if (!active) return;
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

  #currentCursor(): string | undefined {
    if ((this._tag & FLAG_CURSOR) === 0) return undefined;
    for (let cur: AnyBuilder | undefined = this as unknown as AnyBuilder; cur !== undefined; cur = cur._prev) {
      if ((cur._tag & 15) === TAG_CURSOR) return cur._val as string | undefined;
    }
    return undefined;
  }

  #andNode(node: FilterNode): QueryBuilder<TShape, TIncluded> {
    if (this._wc === 0 && node.op === 'And' && node.children !== undefined && node.children.length > 0) {
      return spawn(this, TAG_WHERE_ROOT_AND | (this._tag & FLAGS_MASK) | FLAG_COMPLEX_WHERE, '', '', node.children, node.children.length, this._sc);
    }
    return spawn(this, TAG_WHERE_NODE | (this._tag & FLAGS_MASK), '', '', node, this._wc + 1, this._sc);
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
