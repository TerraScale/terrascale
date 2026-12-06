import {
  aggregateFunctionToWire,
  sortDirectionToWire,
  type AggregateFunction,
  type ComparisonOperator,
  type SortDirection,
} from './enums.js';
import { combine, comparison, resolveFilter, type FilterInput, type FilterValue } from './filter.js';
import type { RequestOptions } from './http.js';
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

interface Link<T> {
  readonly value: T;
  readonly prev: Link<T> | null;
  readonly size: number;
}

function linkOf<T>(items: readonly T[]): Link<T> | null {
  let link: Link<T> | null = null;
  for (let index = 0; index < items.length; index++) {
    link = { value: items[index] as T, prev: link, size: index + 1 };
  }
  return link;
}

function linkArray<T>(link: Link<T> | null): T[] {
  if (link === null) {
    return [];
  }
  const items = new Array<T>(link.size);
  let cursor: Link<T> | null = link;
  while (cursor !== null) {
    items[cursor.size - 1] = cursor.value;
    cursor = cursor.prev;
  }
  return items;
}

class Draft {
  readonly where: FilterNode | undefined;
  readonly ands: Link<FilterNode> | null;
  readonly sort: Link<SortSpec> | null;
  readonly include: readonly IncludeSpec[];
  readonly select: readonly string[] | undefined;
  readonly limit: number | undefined;
  readonly offset: number | undefined;
  readonly cursor: string | undefined;
  readonly includeTotal: boolean | undefined;

  constructor(
    where: FilterNode | undefined,
    ands: Link<FilterNode> | null,
    sort: Link<SortSpec> | null,
    include: readonly IncludeSpec[],
    select: readonly string[] | undefined,
    limit: number | undefined,
    offset: number | undefined,
    cursor: string | undefined,
    includeTotal: boolean | undefined,
  ) {
    this.where = where;
    this.ands = ands;
    this.sort = sort;
    this.include = include;
    this.select = select;
    this.limit = limit;
    this.offset = offset;
    this.cursor = cursor;
    this.includeTotal = includeTotal;
  }

  static from(state: QueryState): Draft {
    return new Draft(
      state.where,
      null,
      linkOf(state.sort),
      state.include,
      state.select,
      state.limit,
      state.offset,
      state.cursor,
      state.includeTotal,
    );
  }

  filter(): FilterNode | undefined {
    const ands = this.ands;
    if (ands === null) {
      return this.where;
    }
    const nodes = linkArray(ands);
    const base = this.where;
    const first = base === undefined ? (nodes[0] as FilterNode) : base;
    const from = base === undefined ? 1 : 0;
    if (from === nodes.length) {
      return first;
    }
    const prefix = first.op === 'And' && first.children !== undefined ? first.children : [first];
    const children = new Array<FilterNode>(prefix.length + nodes.length - from);
    let out = 0;
    for (let index = 0; index < prefix.length; index++) {
      children[out++] = prefix[index] as FilterNode;
    }
    for (let index = from; index < nodes.length; index++) {
      children[out++] = nodes[index] as FilterNode;
    }
    return { op: 'And', children };
  }

  and(node: FilterNode): Draft {
    const ands = this.ands;
    return new Draft(
      this.where,
      { value: node, prev: ands, size: ands === null ? 1 : ands.size + 1 },
      this.sort,
      this.include,
      this.select,
      this.limit,
      this.offset,
      this.cursor,
      this.includeTotal,
    );
  }

  or(node: FilterNode): Draft {
    const where = combine('Or', this.filter(), node);
    return new Draft(where, null, this.sort, this.include, this.select, this.limit, this.offset, this.cursor, this.includeTotal);
  }

  sorted(spec: SortSpec): Draft {
    const sort = this.sort;
    return new Draft(
      this.where,
      this.ands,
      { value: spec, prev: sort, size: sort === null ? 1 : sort.size + 1 },
      this.include,
      this.select,
      this.limit,
      this.offset,
      this.cursor,
      this.includeTotal,
    );
  }

  with(
    include: readonly IncludeSpec[],
    select: readonly string[] | undefined,
    limit: number | undefined,
    offset: number | undefined,
    cursor: string | undefined,
    includeTotal: boolean | undefined,
  ): Draft {
    return new Draft(this.where, this.ands, this.sort, include, select, limit, offset, cursor, includeTotal);
  }
}

const EMPTY_DRAFT = new Draft(undefined, null, null, EMPTY_STATE.include, undefined, undefined, undefined, undefined, undefined);

type MutableRequest = { -readonly [K in keyof QueryRequest]: QueryRequest[K] };

export class QueryBuilder<TShape extends CollectionShape, TIncluded extends object = {}> {
  readonly #execute: QueryExecutor;
  #draft: Draft;

  constructor(execute: QueryExecutor, state: QueryState = EMPTY_STATE) {
    this.#execute = execute;
    this.#draft = state === EMPTY_STATE ? EMPTY_DRAFT : Draft.from(state);
  }

  where(filter: FilterInput<TShape['field'], TShape['relation']>): QueryBuilder<TShape, TIncluded>;
  where<K extends TShape['field'], O extends ComparisonOperator>(
    field: K,
    op: O,
    ...value: WhereValueArgs<TShape['data'], K, O>
  ): QueryBuilder<TShape, TIncluded>;
  where(...args: unknown[]): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.and(toNode(args)));
  }

  and(filter: FilterInput<TShape['field'], TShape['relation']>): QueryBuilder<TShape, TIncluded>;
  and<K extends TShape['field'], O extends ComparisonOperator>(
    field: K,
    op: O,
    ...value: WhereValueArgs<TShape['data'], K, O>
  ): QueryBuilder<TShape, TIncluded>;
  and(...args: unknown[]): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.and(toNode(args)));
  }

  or(filter: FilterInput<TShape['field'], TShape['relation']>): QueryBuilder<TShape, TIncluded>;
  or<K extends TShape['field'], O extends ComparisonOperator>(
    field: K,
    op: O,
    ...value: WhereValueArgs<TShape['data'], K, O>
  ): QueryBuilder<TShape, TIncluded>;
  or(...args: unknown[]): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.or(toNode(args)));
  }

  not(filter: FilterInput<TShape['field'], TShape['relation']>): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.and({ op: 'Not', children: [resolveFilter(filter)] }));
  }

  whereRelation(relation: TShape['relation'], where?: FilterInput): QueryBuilder<TShape, TIncluded> {
    const relationFilter = where === undefined ? undefined : resolveFilter(where);
    const node: FilterNode =
      relationFilter === undefined
        ? { op: 'Relation', relationName: relation }
        : { op: 'Relation', relationName: relation, relationFilter };
    return this.#next(this.#draft.and(node));
  }

  whereEq<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K> | null): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.and(comparison(field, 'eq', value)));
  }

  whereNeq<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K> | null): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.and(comparison(field, 'neq', value)));
  }

  whereGt<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K>): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.and(comparison(field, 'gt', value)));
  }

  whereGte<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K>): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.and(comparison(field, 'gte', value)));
  }

  whereLt<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K>): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.and(comparison(field, 'lt', value)));
  }

  whereLte<K extends TShape['field']>(field: K, value: FilterValueFor<TShape['data'], K>): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.and(comparison(field, 'lte', value)));
  }

  whereIn<K extends TShape['field']>(field: K, values: readonly FilterValueFor<TShape['data'], K>[]): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.and(comparison(field, 'in', values)));
  }

  whereNotIn<K extends TShape['field']>(field: K, values: readonly FilterValueFor<TShape['data'], K>[]): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.and(comparison(field, 'notIn', values)));
  }

  whereContains<K extends TShape['field']>(field: K, value: string): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.and(comparison(field, 'contains', value)));
  }

  whereStartsWith<K extends TShape['field']>(field: K, value: string): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.and(comparison(field, 'startsWith', value)));
  }

  whereEndsWith<K extends TShape['field']>(field: K, value: string): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.and(comparison(field, 'endsWith', value)));
  }

  whereIsNull<K extends TShape['field']>(field: K): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.and(comparison(field, 'isNull')));
  }

  whereIsNotNull<K extends TShape['field']>(field: K): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.and(comparison(field, 'isNull', false)));
  }

  include<R extends TShape['relation'], A extends string = R>(
    relation: R,
    options?: IncludeOptions<A>,
  ): QueryBuilder<TShape, TIncluded & IncludedRelation<A>> {
    const spec = buildInclude(relation, options ?? {});
    const draft = this.#draft;
    const include = [...draft.include, spec];
    const next = new QueryBuilder<TShape, TIncluded & IncludedRelation<A>>(this.#execute, EMPTY_STATE);
    next.#draft = draft.with(include, draft.select, draft.limit, draft.offset, draft.cursor, draft.includeTotal);
    return next;
  }

  sort(field: TShape['field'], direction: SortDirection = 'asc'): QueryBuilder<TShape, TIncluded> {
    return this.#next(this.#draft.sorted({ field, direction: sortDirectionToWire[direction] }));
  }

  select(...fields: readonly TShape['field'][]): QueryBuilder<TShape, TIncluded> {
    const draft = this.#draft;
    return this.#next(draft.with(draft.include, [...fields], draft.limit, draft.offset, draft.cursor, draft.includeTotal));
  }

  limit(limit: number): QueryBuilder<TShape, TIncluded> {
    const draft = this.#draft;
    return this.#next(draft.with(draft.include, draft.select, limit, draft.offset, draft.cursor, draft.includeTotal));
  }

  offset(offset: number): QueryBuilder<TShape, TIncluded> {
    const draft = this.#draft;
    return this.#next(draft.with(draft.include, draft.select, draft.limit, offset, draft.cursor, draft.includeTotal));
  }

  cursor(cursor: string | null | undefined): QueryBuilder<TShape, TIncluded> {
    const draft = this.#draft;
    const next = cursor === null || cursor === '' ? undefined : cursor;
    return this.#next(draft.with(draft.include, draft.select, draft.limit, draft.offset, next, draft.includeTotal));
  }

  includeTotal(includeTotal: boolean = true): QueryBuilder<TShape, TIncluded> {
    const draft = this.#draft;
    return this.#next(draft.with(draft.include, draft.select, draft.limit, draft.offset, draft.cursor, includeTotal));
  }

  toRequest(): QueryRequest {
    const draft = this.#draft;
    const request: MutableRequest = {};
    const where = draft.filter();
    if (where !== undefined) {
      request.where = where;
    }
    if (draft.sort !== null) {
      request.sort = linkArray(draft.sort);
    }
    if (draft.include.length > 0) {
      request.include = draft.include.slice();
    }
    if (draft.select !== undefined) {
      request.select = draft.select.slice();
    }
    if (draft.limit !== undefined) {
      request.limit = draft.limit;
    }
    if (draft.offset !== undefined) {
      request.offset = draft.offset;
    }
    if (draft.cursor !== undefined) {
      request.cursor = draft.cursor;
    }
    if (draft.includeTotal !== undefined) {
      request.includeTotal = draft.includeTotal;
    }
    return request;
  }

  run(options?: RequestOptions): Promise<SdkResult<QueryResponse<TShape['data'] & TIncluded>>> {
    return this.#execute(this.toRequest(), options) as Promise<SdkResult<QueryResponse<TShape['data'] & TIncluded>>>;
  }

  async first(options?: RequestOptions): Promise<SdkResult<StoredDocument<TShape['data'] & TIncluded> | null>> {
    const draft = this.#draft;
    const result = await this.#next(draft.with(draft.include, draft.select, 1, draft.offset, draft.cursor, false)).run(options);
    return result.ok ? ok(result.data.items[0] ?? null) : result;
  }

  async *streamPages(options?: RequestOptions): AsyncGenerator<SdkResult<QueryResponse<TShape['data'] & TIncluded>>, void, void> {
    let first = true;
    const draft = this.#draft;
    yield* streamCursorPages<StoredDocument<TShape['data'] & TIncluded>, QueryResponse<TShape['data'] & TIncluded>>((cursor) => {
      const builder = first
        ? this
        : this.#next(draft.with(draft.include, draft.select, draft.limit, undefined, cursor, draft.includeTotal));
      first = false;
      return builder.run(options);
    }, draft.cursor);
  }

  async *streamItems(options?: RequestOptions): AsyncGenerator<SdkResult<StoredDocument<TShape['data'] & TIncluded>>, void, void> {
    for await (const page of this.streamPages(options)) {
      if (!page.ok) {
        yield page;
        return;
      }
      for (const item of page.data.items) {
        yield ok(item);
      }
    }
  }

  #next(draft: Draft): QueryBuilder<TShape, TIncluded> {
    const next = new QueryBuilder<TShape, TIncluded>(this.#execute, EMPTY_STATE);
    next.#draft = draft;
    return next;
  }
}
