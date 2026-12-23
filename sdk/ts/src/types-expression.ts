import type { FilterNode, JsonValue } from './types.js';

export type WireExpressionValueType = 'Text' | 'Whole' | 'Real' | 'Bool' | 'DateTime';

export type WireExpressionFunction =
  | 'Add'
  | 'Sub'
  | 'Mul'
  | 'Div'
  | 'IntDiv'
  | 'Mod'
  | 'Neg'
  | 'Abs'
  | 'Round'
  | 'Floor'
  | 'Ceil'
  | 'Least'
  | 'Greatest'
  | 'If'
  | 'Coalesce'
  | 'Concat'
  | 'Length'
  | 'Substring'
  | 'Trim'
  | 'Year'
  | 'Month'
  | 'Day'
  | 'Hour'
  | 'Minute'
  | 'Weekday'
  | 'DateTrunc'
  | 'DateAdd'
  | 'DateDiff'
  | 'Now'
  | 'Size'
  | 'TypeOf';

export interface FieldExpression {
  readonly field: string;
}

export interface ValueExpression {
  readonly value: JsonValue;
  readonly type?: WireExpressionValueType;
}

export interface CallExpression {
  readonly op: WireExpressionFunction;
  readonly args: readonly Expression[];
}

export type Expression = FieldExpression | ValueExpression | CallExpression | FilterNode;

export interface ComputedSelect<TAs extends string = string> {
  readonly as: TAs;
  readonly expr: Expression;
}

export type AggregateGroupEntry = string | ComputedSelect;
