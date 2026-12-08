import type { FilterInput } from '../filter.js';
import {
  toIncludeSpec,
  type AggregateInput,
  type IncludeInput,
  type QueryBuilder,
  type SortInput,
} from '../query.js';
import { createSdkError, fail, type SdkError, type SdkErrorCategory, type SdkFailure } from '../result.js';
import type { CollectionShape } from '../schema.js';
import type { LiveQueryInput, LiveWireError } from './wire.js';

export interface LiveSessionOptions {
  readonly signal?: AbortSignal;
  readonly headers?: HeadersInit;
  readonly debounceMs?: number;
  readonly reconnectDelayMs?: number;
  readonly maxReconnectDelayMs?: number;
  readonly maxReconnectAttempts?: number;
  readonly idleTimeoutMs?: number | null;
  readonly maxEventBytes?: number;
  readonly verifyDigests?: boolean;
  readonly settleTimeoutMs?: number;
  readonly autoResync?: boolean;
}

export interface LiveNameOptions {
  readonly name?: string;
}

export interface LiveQueryOptions<TField extends string = string, TRelation extends string = string> extends LiveNameOptions {
  readonly where?: FilterInput<TField, TRelation>;
  readonly sort?: SortInput | readonly SortInput[];
  readonly include?: readonly IncludeInput[];
  readonly select?: readonly TField[];
  readonly limit?: number;
  readonly total?: boolean;
}

export type LiveQueryConfigure<TShape extends CollectionShape, TIncluded extends object = {}> = (
  query: QueryBuilder<TShape>,
) => QueryBuilder<TShape, TIncluded>;

export type LiveQueryArg<TShape extends CollectionShape, TIncluded extends object = {}> =
  | LiveQueryOptions<TShape['field'], TShape['relation']>
  | LiveQueryConfigure<TShape, TIncluded>;

export interface LiveDocOptions<TField extends string = string> extends LiveNameOptions {
  readonly include?: readonly IncludeInput[];
  readonly select?: readonly TField[];
}

export interface LiveSearchOptions<TField extends string = string, TRelation extends string = string> extends LiveNameOptions {
  readonly where?: FilterInput<TField, TRelation>;
  readonly limit?: number;
  readonly include?: readonly IncludeInput[];
  readonly select?: readonly TField[];
}

export type LiveAggregateOptions<TField extends string = string, TGroup extends string = string, TAs extends string = string> =
  AggregateInput<TField, TGroup, TAs> & LiveNameOptions;

export type Target = string | { readonly name: string };

export const DEFAULT_DEBOUNCE_MS = 16;

export const STALE_STREAM_MS = 30_000;

export function targetName(target: Target): string {
  return typeof target === 'string' ? target : target.name;
}

export function nonNegative(value: number | undefined, fallback: number): number {
  return value !== undefined && Number.isFinite(value) && value >= 0 ? value : fallback;
}

export function invalidInput(message: string): SdkError {
  return createSdkError('invalid', 'validation_error', message);
}

const WIRE_CATEGORIES: ReadonlyMap<string, SdkErrorCategory> = new Map<string, SdkErrorCategory>([
  ['invalid_spec', 'validation'],
  ['invalid_query', 'validation'],
  ['limit_exceeded', 'validation'],
  ['collection_not_found', 'not_found'],
  ['storage_failure', 'service_unavailable'],
  ['event_too_large', 'payload_too_large'],
]);

export function wireError(error: LiveWireError): SdkError {
  const category = WIRE_CATEGORIES.get(error.code) ?? (error.retryable ? 'service_unavailable' : 'unexpected');
  return { ...createSdkError('http', error.code, error.message, null, error, { retryable: error.retryable }), category };
}

export function rejectExecution(): Promise<SdkFailure> {
  return Promise.resolve(fail(invalidInput('Live query builders describe a live query and cannot be run directly.')));
}

export function withIncludes(include: readonly IncludeInput[] | undefined): Pick<LiveQueryInput, 'include'> {
  return include === undefined || include.length === 0 ? {} : { include: include.map(toIncludeSpec) };
}

export function withSelect(select: readonly string[] | undefined): Pick<LiveQueryInput, 'select'> {
  return select === undefined || select.length === 0 ? {} : { select: [...select] };
}
