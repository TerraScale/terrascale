import type { AggregateGroupEntry, ComputedSelect, Expression } from './types-expression.js';
import type { AggregateRequest, QueryRequest, SortSpec, WireSortDirection } from './types.js';

export interface ExpressionSortEntry {
  readonly expr: Expression;
  readonly direction?: WireSortDirection;
}

export type WireSortEntry = SortSpec | ExpressionSortEntry;

export type QueryBody = Omit<QueryRequest, 'sort' | 'select' | 'computed'> & {
  readonly sort?: readonly WireSortEntry[];
  readonly select?: readonly (string | ComputedSelect)[];
};

export type AggregateBody = Omit<AggregateRequest, 'groupBy' | 'groups'> & {
  readonly groupBy?: readonly AggregateGroupEntry[];
};

export function hasQueryExpressions(request: QueryRequest): boolean {
  if (request.computed !== undefined && request.computed.length > 0) {
    return true;
  }
  const sort = request.sort;
  if (sort === undefined) {
    return false;
  }
  for (let i = 0; i < sort.length; i++) {
    if ((sort[i] as SortSpec).expr !== undefined) {
      return true;
    }
  }
  return false;
}

function wireSort(spec: SortSpec): WireSortEntry {
  if (spec.expr === undefined) {
    return spec;
  }
  return spec.direction === undefined ? { expr: spec.expr } : { expr: spec.expr, direction: spec.direction };
}

export function toQueryBody(request: QueryRequest): QueryRequest | QueryBody {
  if (request.computed === undefined && !hasQueryExpressions(request)) {
    return request;
  }
  const { sort, select, computed, ...rest } = request;
  const entries: readonly (string | ComputedSelect)[] =
    select === undefined ? (computed ?? []) : computed === undefined ? select : [...select, ...computed];
  return {
    ...rest,
    ...(sort === undefined ? {} : { sort: sort.map(wireSort) }),
    ...(entries.length === 0 ? {} : { select: entries }),
  };
}

export function toAggregateBody(request: AggregateRequest): AggregateRequest | AggregateBody {
  if (request.groups === undefined) {
    return request;
  }
  const { groupBy, groups, ...rest } = request;
  return { ...rest, groupBy: [...(groupBy ?? []), ...groups] };
}
