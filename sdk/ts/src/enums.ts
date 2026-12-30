import type {
  WireAggregateFunction,
  WireCollectionMode,
  WireFieldType,
  WireFilterOperator,
  WireOnDeleteAction,
  WireSortDirection,
  WireTransactionOpKind,
} from './types.js';

export type CollectionMode = 'schemaless' | 'schema' | 'hybrid';

export type FieldType = 'text' | 'whole' | 'real' | 'bool' | 'datetime' | 'json' | 'ref';

export type OnDeleteAction = 'restrict' | 'cascade' | 'setNull';

export type ComparisonOperator =
  | 'eq'
  | 'neq'
  | 'gt'
  | 'gte'
  | 'lt'
  | 'lte'
  | 'in'
  | 'contains'
  | 'startsWith'
  | 'endsWith'
  | 'isNull'
  | 'notIn'
  | 'iContains'
  | 'arrayContains'
  | 'exists';

export type FilterOperator = ComparisonOperator | 'and' | 'or' | 'not' | 'relation';

export type SortDirection = 'asc' | 'desc';

export type AggregateFunction = 'count' | 'sum' | 'avg' | 'min' | 'max';

export type TransactionOpKind = 'create' | 'update' | 'upsert' | 'delete' | 'enqueue' | 'ack' | 'check' | 'publish';

export const collectionModeToWire = {
  schemaless: 'Schemaless',
  schema: 'Schema',
  hybrid: 'Hybrid',
} as const satisfies Record<CollectionMode, WireCollectionMode>;

export const fieldTypeToWire = {
  text: 'Text',
  whole: 'Whole',
  real: 'Real',
  bool: 'Bool',
  datetime: 'DateTime',
  json: 'Json',
  ref: 'Ref',
} as const satisfies Record<FieldType, WireFieldType>;

export const onDeleteToWire = {
  restrict: 'Restrict',
  cascade: 'Cascade',
  setNull: 'SetNull',
} as const satisfies Record<OnDeleteAction, WireOnDeleteAction>;

export const filterOperatorToWire = {
  eq: 'Eq',
  neq: 'Neq',
  gt: 'Gt',
  gte: 'Gte',
  lt: 'Lt',
  lte: 'Lte',
  in: 'In',
  contains: 'Contains',
  startsWith: 'StartsWith',
  endsWith: 'EndsWith',
  isNull: 'IsNull',
  notIn: 'NotIn',
  iContains: 'IContains',
  arrayContains: 'ArrayContains',
  exists: 'Exists',
  and: 'And',
  or: 'Or',
  not: 'Not',
  relation: 'Relation',
} as const satisfies Record<FilterOperator, WireFilterOperator>;

export const sortDirectionToWire = {
  asc: 'Asc',
  desc: 'Desc',
} as const satisfies Record<SortDirection, WireSortDirection>;

export const aggregateFunctionToWire = {
  count: 'Count',
  sum: 'Sum',
  avg: 'Avg',
  min: 'Min',
  max: 'Max',
} as const satisfies Record<AggregateFunction, WireAggregateFunction>;

export const transactionOpToWire = {
  create: 'Create',
  update: 'Update',
  upsert: 'Upsert',
  delete: 'Delete',
  enqueue: 'Enqueue',
  ack: 'Ack',
  check: 'Check',
  publish: 'Publish',
} as const satisfies Record<TransactionOpKind, WireTransactionOpKind>;
