import { filterOperatorToWire, type ComparisonOperator } from './enums.js';
import { isRecord } from './http-errors.js';
import type { Expression } from './types-expression.js';
import type { FilterNode, JsonPrimitive, JsonValue } from './types.js';

export type ExpressionComparisonOperator = Exclude<ComparisonOperator, 'isNull' | 'exists'>;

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
  inGroups(fields: readonly TField[], groups: readonly (readonly FilterValue[])[]): FilterNode;
  notInGroups(fields: readonly TField[], groups: readonly (readonly FilterValue[])[]): FilterNode;
  iContains(field: TField, value: string): FilterNode;
  arrayContains(field: TField, value: FilterValue): FilterNode;
  exists(field: TField, present?: boolean): FilterNode;
  and(...nodes: readonly FilterNode[]): FilterNode;
  or(...nodes: readonly FilterNode[]): FilterNode;
  not(node: FilterNode): FilterNode;
  relation(name: TRelation, where?: FilterInput): FilterNode;
  compare(op: ExpressionComparisonOperator, left: Expression, right: Expression): FilterNode;
  compareFields(op: ExpressionComparisonOperator, left: TField, right: TField): FilterNode;
  between(field: TField, low: FilterValue, high: FilterValue): FilterNode;
  betweenExpressions(subject: Expression, low: Expression, high: Expression): FilterNode;
  isEmpty(field: TField): FilterNode;
  isJsonNull(field: TField): FilterNode;
  isMissing(field: TField): FilterNode;
}

export interface ShorthandOperators {
  readonly eq?: FilterValue;
  readonly neq?: FilterValue;
  readonly gt?: FilterValue;
  readonly gte?: FilterValue;
  readonly lt?: FilterValue;
  readonly lte?: FilterValue;
  readonly in?: readonly FilterValue[];
  readonly notIn?: readonly FilterValue[];
  readonly contains?: string;
  readonly iContains?: string;
  readonly startsWith?: string;
  readonly endsWith?: string;
  readonly arrayContains?: FilterValue;
  readonly isNull?: boolean;
  readonly exists?: boolean;
  readonly relation?: true | null | ShorthandFilter;
}

export type ShorthandValue = JsonPrimitive | Date | ShorthandOperators;

export interface ShorthandRelationClause<TRelation extends string = string> {
  readonly name: TRelation;
  readonly where?: FilterInput;
}

export interface ShorthandLogical<TField extends string = string, TRelation extends string = string> {
  readonly $and?: readonly ShorthandFilter<TField, TRelation>[];
  readonly $or?: readonly ShorthandFilter<TField, TRelation>[];
  readonly $not?: ShorthandFilter<TField, TRelation>;
  readonly $relation?: ShorthandRelationClause<TRelation>;
}

export type LooseShorthandFilter = {
  readonly [key: string]:
    | ShorthandValue
    | LooseShorthandFilter
    | readonly LooseShorthandFilter[]
    | ShorthandRelationClause
    | undefined;
};

export type ShorthandFilter<TField extends string = string, TRelation extends string = string> = string extends TField
  ? LooseShorthandFilter
  : { readonly [K in TField | TRelation]?: ShorthandValue } & ShorthandLogical<TField, TRelation>;

export type FilterInput<TField extends string = string, TRelation extends string = string> =
  | FilterNode
  | ShorthandFilter<TField, TRelation>
  | ((f: FilterHelpers<TField, TRelation>) => FilterNode);

export function toFilterValue(value: FilterValue | undefined): JsonValue {
  if (value === undefined) {
    return null;
  }
  if (typeof value !== 'object' || value === null) {
    return value;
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

function typeIs(field: string, name: 'null' | 'missing'): FilterNode {
  return { op: 'Eq', args: [{ op: 'TypeOf', args: [{ field }] }, { value: name }] };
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
    inGroups: (fields, groups) => ({ op: 'In', fields: [...fields], value: groups.map((group) => group.map((item) => toFilterValue(item))) }),
    notInGroups: (fields, groups) => ({ op: 'NotIn', fields: [...fields], value: groups.map((group) => group.map((item) => toFilterValue(item))) }),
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
    compare: (op, left, right) => ({ op: filterOperatorToWire[op], args: [left, right] }),
    compareFields: (op, left, right) => ({ op: filterOperatorToWire[op], args: [{ field: left }, { field: right }] }),
    between: (field, low, high) => ({ op: 'Between', field, value: [toFilterValue(low), toFilterValue(high)] }),
    betweenExpressions: (subject, low, high) => ({ op: 'Between', args: [subject, low, high] }),
    isEmpty: (field) => ({ op: 'IsEmpty', field }),
    isJsonNull: (field) => typeIs(field, 'null'),
    isMissing: (field) => typeIs(field, 'missing'),
  };
}

export const filter: FilterHelpers = createFilterHelpers();

const SHARED_HELPERS: FilterHelpers = Object.freeze(createFilterHelpers());

export function resolveFilter(input: LooseShorthandFilter): FilterNode;
export function resolveFilter<TField extends string, TRelation extends string>(input: FilterInput<TField, TRelation>): FilterNode;
export function resolveFilter<TField extends string, TRelation extends string>(
  input: FilterInput<TField, TRelation>,
): FilterNode {
  if (typeof input === 'function') {
    return input(SHARED_HELPERS as FilterHelpers<TField, TRelation>);
  }
  return compileNode(input as unknown as Readonly<Record<string, unknown>>);
}

const CANONICAL_KEYS: ReadonlySet<string> = new Set(['op', 'field', 'fields', 'value', 'children', 'relationname', 'relationfilter', 'args']);

const WIRE_OPERATORS: ReadonlySet<string> = new Set(
  [
    'Eq',
    'Neq',
    'Gt',
    'Gte',
    'Lt',
    'Lte',
    'In',
    'Contains',
    'StartsWith',
    'EndsWith',
    'IsNull',
    'And',
    'Or',
    'Not',
    'Relation',
    'NotIn',
    'IContains',
    'ArrayContains',
    'Exists',
    'Between',
    'IsEmpty',
  ].map((op) => op.toLowerCase()),
);

const SHORTHAND_OPERATORS: ReadonlyMap<string, ComparisonOperator> = new Map(
  (
    [
      'eq',
      'neq',
      'gt',
      'gte',
      'lt',
      'lte',
      'in',
      'notIn',
      'contains',
      'iContains',
      'startsWith',
      'endsWith',
      'arrayContains',
      'isNull',
      'exists',
    ] as const
  ).map((op) => [op.toLowerCase(), op] as const),
);

export function isCanonicalFilter(value: unknown): value is FilterNode {
  if (!isPlainObject(value)) {
    return false;
  }
  let hasOp = false;
  for (const key in value) {
    if (!Object.prototype.hasOwnProperty.call(value, key)) {
      continue;
    }
    const lower = key.toLowerCase();
    if (!CANONICAL_KEYS.has(lower)) {
      return false;
    }
    if (lower === 'op') {
      const op = value[key];
      if (typeof op !== 'string' || !WIRE_OPERATORS.has(op.toLowerCase())) {
        return false;
      }
      hasOp = true;
    }
  }
  return hasOp;
}

export function compileShorthand(shorthand: ShorthandFilter | LooseShorthandFilter): FilterNode {
  return compileNode(shorthand as Readonly<Record<string, unknown>>);
}

function isPlainObject(value: unknown): value is Readonly<Record<string, unknown>> {
  return isRecord(value) && !(value instanceof Date);
}

function definedEntries(value: Readonly<Record<string, unknown>>): [string, unknown][] {
  const entries: [string, unknown][] = [];
  for (const key of Object.keys(value)) {
    const item = value[key];
    if (item !== undefined) {
      entries.push([key, item]);
    }
  }
  return entries;
}

function raw(key: string, value: unknown): FilterNode {
  const node: Record<string, unknown> = {};
  Object.defineProperty(node, key, { value: normalize(value), enumerable: true, writable: true, configurable: true });
  return node as unknown as FilterNode;
}

function normalize(value: unknown): unknown {
  if (value instanceof Date) {
    return value.toISOString();
  }
  if (Array.isArray(value)) {
    return value.map((item: unknown) => normalize(item));
  }
  if (isPlainObject(value)) {
    const copy: Record<string, unknown> = {};
    for (const [key, item] of definedEntries(value)) {
      Object.defineProperty(copy, key, { value: normalize(item), enumerable: true, writable: true, configurable: true });
    }
    return copy;
  }
  return value;
}

function compileNode(value: Readonly<Record<string, unknown>>): FilterNode {
  if (!isPlainObject(value)) {
    return value as unknown as FilterNode;
  }
  if (isCanonicalFilter(value)) {
    return value;
  }
  const entries = definedEntries(value);
  if (entries.length === 1) {
    const [key, item] = entries[0] as [string, unknown];
    return compileEntry(key, item);
  }
  return { op: 'And', children: entries.map(([key, item]) => compileEntry(key, item)) };
}

function compileEntry(key: string, value: unknown): FilterNode {
  if (key.startsWith('$')) {
    return compileLogical(key, value);
  }
  if (key.trim() === '' || Array.isArray(value)) {
    return raw(key, value);
  }
  if (isPlainObject(value)) {
    const operators = definedEntries(value);
    if (operators.length === 0) {
      return raw(key, value);
    }
    if (operators.length === 1) {
      const [op, operand] = operators[0] as [string, unknown];
      return compileOperator(key, op, operand);
    }
    return { op: 'And', children: operators.map(([op, operand]) => compileOperator(key, op, operand)) };
  }
  return { op: 'Eq', field: key, value: toFilterValue(value as FilterValue) };
}

function compileLogical(key: string, value: unknown): FilterNode {
  switch (key.toLowerCase()) {
    case '$and':
    case '$or':
      return Array.isArray(value) && value.every(isPlainObject)
        ? { op: key.toLowerCase() === '$and' ? 'And' : 'Or', children: value.map((item) => compileNode(item)) }
        : raw(key, value);
    case '$not':
      return isPlainObject(value) ? { op: 'Not', children: [compileNode(value)] } : raw(key, value);
    case '$relation':
      return compileRelationClause(key, value);
    default:
      return raw(key, value);
  }
}

function compileRelationClause(key: string, value: unknown): FilterNode {
  if (!isPlainObject(value) || typeof value['name'] !== 'string' || value['name'].trim() === '') {
    return raw(key, value);
  }
  const where = value['where'];
  if (where === undefined || where === null) {
    return { op: 'Relation', relationName: value['name'] };
  }
  return typeof where === 'function' || isPlainObject(where)
    ? { op: 'Relation', relationName: value['name'], relationFilter: resolveFilter(where as FilterInput) }
    : raw(key, value);
}

function compileOperator(field: string, key: string, value: unknown): FilterNode {
  const name = (key.startsWith('$') ? key.slice(1) : key).toLowerCase();
  if (name === 'relation') {
    if (value === true || value === null) {
      return { op: 'Relation', relationName: field };
    }
    return isPlainObject(value) ? { op: 'Relation', relationName: field, relationFilter: compileNode(value) } : raw(field, { [key]: value });
  }
  const op = SHORTHAND_OPERATORS.get(name);
  if (op === undefined) {
    return raw(field, { [key]: value });
  }
  switch (op) {
    case 'in':
    case 'notIn':
      return comparison(field, op, value as readonly FilterValue[]);
    case 'isNull':
      return comparison(field, 'isNull', value !== false);
    case 'exists':
      return comparison(field, 'exists', value !== false);
    default:
      return compare(op, field, value as FilterValue);
  }
}
