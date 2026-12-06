import {
  aggregateFunctionToWire,
  sortDirectionToWire,
  type AggregateFunction,
  type ComparisonOperator,
  type SortDirection,
} from './enums.js';
import { combine, comparison, resolveFilter, type FilterInput, type FilterValue } from './filter.js';
import type { RequestOptions } from './http.js';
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

export class QueryBuilder<TShape extends CollectionShape, TIncluded extends object = {}> {
  readonly #execute: QueryExecutor;
  readonly #state: QueryState;

  constructor(execute: QueryExecutor, state: QueryState = EMPTY_STATE) {
    this.#execute = execute;
    this.#state = state;
  }

  where(filter: FilterInput<TShape['field'], TShape['relation']>): QueryBuilder<TShape, TIncluded>;
  where<K extends TShape['field'], O extends ComparisonOperator>(
    field: K,
    op: O,
    ...value: WhereValueArgs<TShape['data'], K, O>
  ): QueryBuilder<TShape, TIncluded>;
  where(...args: unknown[]): QueryBuilder<TShape, TIncluded> {
    return this.#with({ where: combine('And', this.#state.where, toNode(args)) });
  }

  and(filter: FilterInput<TShape['field'], TShape['relation']>): QueryBuilder<TShape, TIncluded>;
  and<K extends TShape['field'], O extends ComparisonOperator>(
    field: K,
    op: O,
    ...value: WhereValueArgs<TShape['data'], K, O>
  ): QueryBuilder<TShape, TIncluded>;
  and(...args: unknown[]): QueryBuilder<TShape, TIncluded> {
    return this.#with({ where: combine('And', this.#state.where, toNode(args)) });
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
    return this.#with({ where: combine('And', this.#state.where, { op: 'Not', children: [resolveFilter(filter)] }) });
  }

  whereRelation(relation: TShape['relation'], where?: FilterInput): QueryBuilder<TShape, TIncluded> {
    const relationFilter = where === undefined ? undefined : resolveFilter(where);
    const node: FilterNode =
      relationFilter === undefined
        ? { op: 'Relation', relationName: relation }
        : { op: 'Relation', relationName: relation, relationFilter };
    return this.#with({ where: combine('And', this.#state.where, node) });
  }

  include<R extends TShape['relation'], A extends string = R>(
    relation: R,
    options?: IncludeOptions<A>,
  ): QueryBuilder<TShape, TIncluded & IncludedRelation<A>> {
    const spec = buildInclude(relation, options ?? {});
    return new QueryBuilder<TShape, TIncluded & IncludedRelation<A>>(this.#execute, {
      ...this.#state,
      include: [...this.#state.include, spec],
    });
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
    return {
      ...(state.where === undefined ? {} : { where: state.where }),
      ...(state.sort.length === 0 ? {} : { sort: [...state.sort] }),
      ...(state.include.length === 0 ? {} : { include: [...state.include] }),
      ...(state.select === undefined ? {} : { select: [...state.select] }),
      ...(state.limit === undefined ? {} : { limit: state.limit }),
      ...(state.offset === undefined ? {} : { offset: state.offset }),
      ...(state.cursor === undefined ? {} : { cursor: state.cursor }),
      ...(state.includeTotal === undefined ? {} : { includeTotal: state.includeTotal }),
    };
  }

  run(options?: RequestOptions): Promise<SdkResult<QueryResponse<TShape['data'] & TIncluded>>> {
    return this.#execute(this.toRequest(), options) as Promise<SdkResult<QueryResponse<TShape['data'] & TIncluded>>>;
  }

  async first(options?: RequestOptions): Promise<SdkResult<StoredDocument<TShape['data'] & TIncluded> | null>> {
    const result = await this.limit(1).run(options);
    return result.ok ? ok(result.data.items[0] ?? null) : result;
  }

  #with(patch: Partial<QueryState>): QueryBuilder<TShape, TIncluded> {
    return new QueryBuilder<TShape, TIncluded>(this.#execute, { ...this.#state, ...patch });
  }
}
