export type SdkErrorKind = 'http' | 'network' | 'timeout' | 'aborted' | 'parse' | 'invalid';

export type SdkErrorCategory =
  | 'validation'
  | 'unauthorized'
  | 'plan_limit_exceeded'
  | 'forbidden'
  | 'not_found'
  | 'conflict'
  | 'payload_too_large'
  | 'rate_limited'
  | 'service_unavailable'
  | 'server'
  | 'unexpected'
  | 'network'
  | 'timeout'
  | 'aborted'
  | 'parse'
  | 'invalid';

export type KnownErrorCode =
  | 'unauthorized'
  | 'invalid_credentials'
  | 'forbidden'
  | 'conflict'
  | 'validation_error'
  | 'project_not_found'
  | 'database_not_found'
  | 'collection_not_found'
  | 'collection_exists'
  | 'document_not_found'
  | 'key_not_found'
  | 'bucket_not_found'
  | 'object_not_found'
  | 'invalid_key'
  | 'unique_violation'
  | 'foreign_key_violation'
  | 'storage_error'
  | 'plan_limit_exceeded'
  | 'plan_not_found'
  | 'plan_not_purchasable'
  | 'billing_not_configured'
  | 'no_billing_customer'
  | 'rate_limited'
  | 'oauth_client_not_found'
  | 'object_too_large'
  | 'backup_not_found'
  | 'backup_conflict'
  | 'backup_corrupt'
  | 'backup_too_large'
  | 'eviction_conflict'
  | 'database_empty'
  | 'tiering_disabled'
  | 'feature_unavailable'
  | 'storage_unavailable'
  | 'webhook_not_found'
  | 'webhook_limit_exceeded'
  | 'invalid_range'
  | 'invalid_database'
  | 'invalid_cursor'
  | 'realtime_capacity_exceeded'
  | 'not_found'
  | 'bad_request'
  | 'server_error'
  | 'http_error'
  | 'network_error'
  | 'timeout'
  | 'aborted'
  | 'parse_error'
  | 'invalid_request';

export type SdkErrorCode = KnownErrorCode | (string & {});

export interface SdkError {
  readonly kind: SdkErrorKind;
  readonly category: SdkErrorCategory;
  readonly status: number | null;
  readonly code: SdkErrorCode;
  readonly message: string;
  readonly requestId?: string;
  readonly retryAfterSeconds?: number;
  readonly cause?: unknown;
}

export interface SdkErrorDetails {
  readonly requestId?: string | undefined;
  readonly retryAfterSeconds?: number | undefined;
}

export interface SdkSuccess<T> {
  readonly ok: true;
  readonly data: T;
}

export interface SdkFailure {
  readonly ok: false;
  readonly error: SdkError;
}

export type SdkResult<T> = SdkSuccess<T> | SdkFailure;

export function ok<T>(data: T): SdkSuccess<T> {
  return { ok: true, data };
}

export function fail(error: SdkError): SdkFailure {
  return { ok: false, error };
}

export function mapResult<T, U>(result: SdkResult<T>, map: (data: T) => U): SdkResult<U> {
  return result.ok ? ok(map(result.data)) : result;
}

export function flatMapResult<T, U>(result: SdkResult<T>, map: (data: T) => SdkResult<U>): SdkResult<U> {
  return result.ok ? map(result.data) : result;
}

export function categorize(kind: SdkErrorKind, status: number | null): SdkErrorCategory {
  switch (kind) {
    case 'network':
    case 'timeout':
    case 'aborted':
    case 'parse':
    case 'invalid':
      return kind;
    case 'http':
      return categorizeStatus(status ?? 0);
  }
}

export function categorizeStatus(status: number): SdkErrorCategory {
  switch (status) {
    case 400:
    case 422:
      return 'validation';
    case 401:
      return 'unauthorized';
    case 402:
      return 'plan_limit_exceeded';
    case 403:
      return 'forbidden';
    case 404:
      return 'not_found';
    case 409:
      return 'conflict';
    case 413:
      return 'payload_too_large';
    case 429:
      return 'rate_limited';
    case 503:
      return 'service_unavailable';
    default:
      return status >= 500 ? 'server' : 'unexpected';
  }
}

export function isRetryable(error: SdkError): boolean {
  switch (error.category) {
    case 'rate_limited':
    case 'service_unavailable':
    case 'server':
    case 'network':
    case 'timeout':
      return true;
    case 'validation':
    case 'unauthorized':
    case 'plan_limit_exceeded':
    case 'forbidden':
    case 'not_found':
    case 'conflict':
    case 'payload_too_large':
    case 'unexpected':
    case 'aborted':
    case 'parse':
    case 'invalid':
      return false;
  }
}

export function createSdkError(
  kind: SdkErrorKind,
  code: SdkErrorCode,
  message: string,
  status: number | null = null,
  cause?: unknown,
  details?: SdkErrorDetails,
): SdkError {
  return {
    kind,
    category: categorize(kind, status),
    code,
    message,
    status,
    ...(cause === undefined ? {} : { cause }),
    ...(details?.requestId === undefined ? {} : { requestId: details.requestId }),
    ...(details?.retryAfterSeconds === undefined ? {} : { retryAfterSeconds: details.retryAfterSeconds }),
  };
}

export function isSdkError(value: unknown): value is SdkError {
  if (typeof value !== 'object' || value === null) {
    return false;
  }
  const candidate = value as Record<string, unknown>;
  return typeof candidate['kind'] === 'string' && typeof candidate['code'] === 'string' && typeof candidate['message'] === 'string';
}
