import { toFilterValue, type FilterValue } from './filter.js';
import type { CallExpression, Expression, FieldExpression, ValueExpression, WireExpressionFunction, WireExpressionValueType } from './types-expression.js';

export type ExpressionValueType = 'text' | 'whole' | 'real' | 'bool' | 'datetime';

export type DateTruncUnit = 'year' | 'month' | 'week' | 'day' | 'hour' | 'minute';

export type DateStepUnit = 'second' | 'minute' | 'hour' | 'day' | 'week' | 'month' | 'year';

export type JsonTypeName = 'missing' | 'null' | 'text' | 'whole' | 'real' | 'bool' | 'array' | 'object';

export const expressionValueTypeToWire = {
  text: 'Text',
  whole: 'Whole',
  real: 'Real',
  bool: 'Bool',
  datetime: 'DateTime',
} as const satisfies Record<ExpressionValueType, WireExpressionValueType>;

export interface ExpressionBuilder<TField extends string = string> {
  field(name: TField): FieldExpression;
  value(value: FilterValue, type?: ExpressionValueType): ValueExpression;
  call(op: WireExpressionFunction, ...args: readonly Expression[]): CallExpression;
  add(...args: readonly Expression[]): CallExpression;
  sub(left: Expression, right: Expression): CallExpression;
  mul(...args: readonly Expression[]): CallExpression;
  div(left: Expression, right: Expression): CallExpression;
  intDiv(left: Expression, right: Expression): CallExpression;
  mod(left: Expression, right: Expression): CallExpression;
  neg(value: Expression): CallExpression;
  abs(value: Expression): CallExpression;
  round(value: Expression, digits?: number): CallExpression;
  floor(value: Expression): CallExpression;
  ceil(value: Expression): CallExpression;
  least(...args: readonly Expression[]): CallExpression;
  greatest(...args: readonly Expression[]): CallExpression;
  if(condition: Expression, then: Expression, otherwise: Expression): CallExpression;
  coalesce(...args: readonly Expression[]): CallExpression;
  concat(...args: readonly Expression[]): CallExpression;
  length(text: Expression): CallExpression;
  substring(text: Expression, start: Expression, length?: Expression): CallExpression;
  trim(text: Expression): CallExpression;
  year(dateTime: Expression, zone?: string): CallExpression;
  month(dateTime: Expression, zone?: string): CallExpression;
  day(dateTime: Expression, zone?: string): CallExpression;
  hour(dateTime: Expression, zone?: string): CallExpression;
  minute(dateTime: Expression, zone?: string): CallExpression;
  weekday(dateTime: Expression, zone?: string): CallExpression;
  dateTrunc(dateTime: Expression, unit: DateTruncUnit, zone?: string): CallExpression;
  dateAdd(dateTime: Expression, amount: Expression, unit: DateStepUnit): CallExpression;
  dateDiff(from: Expression, to: Expression, unit: DateStepUnit): CallExpression;
  now(): CallExpression;
  size(value: Expression): CallExpression;
  typeOf(value: Expression): CallExpression;
}

function literal(value: FilterValue, type?: ExpressionValueType): ValueExpression {
  if (value instanceof Date) {
    return { value: value.toISOString(), type: expressionValueTypeToWire[type ?? 'datetime'] };
  }
  const json = toFilterValue(value);
  return type === undefined ? { value: json } : { value: json, type: expressionValueTypeToWire[type] };
}

function call(op: WireExpressionFunction, ...args: readonly Expression[]): CallExpression {
  return { op, args: [...args] };
}

function text(value: string): ValueExpression {
  return { value };
}

function zoned(op: WireExpressionFunction, dateTime: Expression, zone: string | undefined): CallExpression {
  return zone === undefined ? call(op, dateTime) : call(op, dateTime, text(zone));
}

export function createExpressionBuilder<TField extends string = string>(): ExpressionBuilder<TField> {
  return {
    field: (name) => ({ field: name }),
    value: literal,
    call,
    add: (...args) => call('Add', ...args),
    sub: (left, right) => call('Sub', left, right),
    mul: (...args) => call('Mul', ...args),
    div: (left, right) => call('Div', left, right),
    intDiv: (left, right) => call('IntDiv', left, right),
    mod: (left, right) => call('Mod', left, right),
    neg: (value) => call('Neg', value),
    abs: (value) => call('Abs', value),
    round: (value, digits) => (digits === undefined ? call('Round', value) : call('Round', value, { value: digits })),
    floor: (value) => call('Floor', value),
    ceil: (value) => call('Ceil', value),
    least: (...args) => call('Least', ...args),
    greatest: (...args) => call('Greatest', ...args),
    if: (condition, then, otherwise) => call('If', condition, then, otherwise),
    coalesce: (...args) => call('Coalesce', ...args),
    concat: (...args) => call('Concat', ...args),
    length: (value) => call('Length', value),
    substring: (value, start, length) => (length === undefined ? call('Substring', value, start) : call('Substring', value, start, length)),
    trim: (value) => call('Trim', value),
    year: (dateTime, zone) => zoned('Year', dateTime, zone),
    month: (dateTime, zone) => zoned('Month', dateTime, zone),
    day: (dateTime, zone) => zoned('Day', dateTime, zone),
    hour: (dateTime, zone) => zoned('Hour', dateTime, zone),
    minute: (dateTime, zone) => zoned('Minute', dateTime, zone),
    weekday: (dateTime, zone) => zoned('Weekday', dateTime, zone),
    dateTrunc: (dateTime, unit, zone) =>
      zone === undefined ? call('DateTrunc', dateTime, text(unit)) : call('DateTrunc', dateTime, text(unit), text(zone)),
    dateAdd: (dateTime, amount, unit) => call('DateAdd', dateTime, amount, text(unit)),
    dateDiff: (from, to, unit) => call('DateDiff', from, to, text(unit)),
    now: () => call('Now'),
    size: (value) => call('Size', value),
    typeOf: (value) => call('TypeOf', value),
  };
}

export const expr: ExpressionBuilder = Object.freeze(createExpressionBuilder());
