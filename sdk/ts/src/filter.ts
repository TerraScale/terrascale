import { filterOperatorToWire, type ComparisonOperator } from './enums.js';
import type { FilterNode, JsonValue } from './types.js';

export type FilterValue = JsonValue | Date;

export interface FilterHelpers<TField extends string = string, TRelation extends string = string> {
  eq(field: TField, value: FilterValue | undefined): FilterNode;
  neq(field: TField, value: FilterValue | undefined): FilterNode;
  gt(field: TField, value: FilterValue): FilterNode;
  gte(field: TField, value: FilterValue): FilterNode;
  lt(field: TField, value: FilterValue): FilterNode;
  lte(field: TField, value: FilterValue): FilterNode;
  in(field: TField, values: readonly FilterValue[]): FilterNode;
  contains(field: TField, value: string): FilterNode;
  startsWith(field: TField, value: string): FilterNode;
  endsWith(field: TField, value: string): FilterNode;
  isNull(field: TField): FilterNode;
  isNotNull(field: TField): FilterNode;
  notIn(field: TField, values: readonly FilterValue[]): FilterNode;
  iContains(field: TField, value: string): FilterNode;
  arrayContains(field: TField, value: FilterValue): FilterNode;
  exists(field: TField, present?: boolean): FilterNode;
  and(...nodes: readonly FilterNode[]): FilterNode;
  or(...nodes: readonly FilterNode[]): FilterNode;
  not(node: FilterNode): FilterNode;
  relation(name: TRelation, where?: FilterInput): FilterNode;
}

export type FilterInput<TField extends string = string, TRelation extends string = string> =
  | FilterNode
  | ((f: FilterHelpers<TField, TRelation>) => FilterNode);

export function toFilterValue(value: FilterValue | undefined): JsonValue {
  if (value === undefined) {
    return null;
  }
  if (value instanceof Date) {
    return value.toISOString();
  }
  if (Array.isArray(value)) {
    return value.map((item: FilterValue) => toFilterValue(item));
  }
  return value as JsonValue;
}

function compare(op: Exclude<ComparisonOperator, 'in' | 'notIn' | 'isNull' | 'exists'>, field: string, value: FilterValue | undefined): FilterNode {
  return { op: filterOperatorToWire[op], field, value: toFilterValue(value) };
}

export function comparison(
  field: string,
  op: ComparisonOperator,
  value?: FilterValue | readonly FilterValue[],
): FilterNode {
  switch (op) {
    case 'in':
    case 'notIn': {
      const values: readonly FilterValue[] = Array.isArray(value) ? value : value === undefined ? [] : [value as FilterValue];
      return { op: filterOperatorToWire[op], field, value: values.map((item) => toFilterValue(item)) };
    }
    case 'isNull':
      return value === false ? { op: 'IsNull', field, value: false } : { op: 'IsNull', field };
    case 'exists':
      return { op: 'Exists', field, value: value !== false };
    default:
      return compare(op, field, value as FilterValue | undefined);
  }
}

export function combine(op: 'And' | 'Or', left: FilterNode | undefined, right: FilterNode): FilterNode {
  if (left === undefined) {
    return right;
  }
  if (left.op === op && left.children !== undefined) {
    return { op, children: [...left.children, right] };
  }
  return { op, children: [left, right] };
}

export function createFilterHelpers<TField extends string = string, TRelation extends string = string>(): FilterHelpers<TField, TRelation> {
  return {
    eq: (field, value) => compare('eq', field, value),
    neq: (field, value) => compare('neq', field, value),
    gt: (field, value) => compare('gt', field, value),
    gte: (field, value) => compare('gte', field, value),
    lt: (field, value) => compare('lt', field, value),
    lte: (field, value) => compare('lte', field, value),
    in: (field, values) => comparison(field, 'in', values),
    contains: (field, value) => compare('contains', field, value),
    startsWith: (field, value) => compare('startsWith', field, value),
    endsWith: (field, value) => compare('endsWith', field, value),
    isNull: (field) => comparison(field, 'isNull'),
    isNotNull: (field) => comparison(field, 'isNull', false),
    notIn: (field, values) => comparison(field, 'notIn', values),
    iContains: (field, value) => compare('iContains', field, value),
    arrayContains: (field, value) => compare('arrayContains', field, value),
    exists: (field, present) => comparison(field, 'exists', present !== false),
    and: (...nodes) => ({ op: 'And', children: [...nodes] }),
    or: (...nodes) => ({ op: 'Or', children: [...nodes] }),
    not: (node) => ({ op: 'Not', children: [node] }),
    relation: (name, where) => {
      const relationFilter = where === undefined ? undefined : resolveFilter(where);
      return relationFilter === undefined
        ? { op: 'Relation', relationName: name }
        : { op: 'Relation', relationName: name, relationFilter };
    },
  };
}

export const filter: FilterHelpers = createFilterHelpers();

export function resolveFilter<TField extends string, TRelation extends string>(
  input: FilterInput<TField, TRelation>,
): FilterNode {
  return typeof input === 'function' ? input(createFilterHelpers<TField, TRelation>()) : input;
}
