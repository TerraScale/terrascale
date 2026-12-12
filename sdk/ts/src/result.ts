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
  | 'invalid_queue'
  | 'invalid_job'
  | 'job_key_reused'
  | 'job_conflict'
  | 'job_not_found'
  | 'queue_unavailable'
  | 'queue_full'
  | 'project_email_unavailable'
  | 'invalid_email'
  | 'compute_unavailable'
  | 'compute_reserved'
  | 'invalid_stack'
  | 'stack_not_found'
  | 'stack_conflict'
  | 'stack_stopping'
  | 'stack_capacity'
  | 'hosting_disabled'
  | 'invalid_app'
  | 'app_not_found'
  | 'app_conflict'
  | 'app_already_exists'
  | 'app_limit'
  | 'app_placement_changed'
  | 'app_region_excluded'
  | 'app_primary_required'
  | 'app_primary_unavailable'
  | 'app_storage_unavailable'
  | 'app_busy'
  | 'app_failed'
  | 'app_catalog_pending'
  | 'app_catalog_refreshing'
  | 'app_outcome_unconfirmed'
  | 'no_previous_release'
  | 'database_unavailable'
  | 'database_binding_changed'
  | 'invalid_range'
  | 'invalid_database'
  | 'invalid_cursor'
  | 'realtime_capacity_exceeded'
  | 'owner_session_required'
  | 'csrf_blocked'
  | 'internal_error'
  | 'database_busy'
  | 'insufficient_scope'
  | 'insufficient_role'
  | 'invite_not_found'
  | 'invite_email_mismatch'
  | 'member_not_found'
  | 'owner_immutable'
  | 'precondition_failed'
  | 'auth_busy'
  | 'cold_storage_unavailable'
  | 'payload_too_large'
  | 'object_storage_error'
  | 'object_storage_unavailable'
  | 'session_not_found'
  | 'index_not_found'
  | 'public_client'
  | 'invalid_events'
  | 'invalid_document_id'
  | 'invalid_limit'
  | 'invalid_return_url'
  | 'provider_not_supported'
  | 'provider_not_configured'
  | 'snapshot_stale'
  | 'snapshot_corrupt'
  | 'database_deleted'
  | 'webhook_ping_rate_limited'
  | 'service_unavailable'
  | 'unsupported_media_type'
  | 'invalid_grant'
  | 'invalid_client'
  | 'invalid_scope'
  | 'invalid_token'
  | 'unsupported_grant_type'
  | 'unsupported_token_type'
  | 'temporarily_unavailable'
  | 'credentials_revoked'
  | 'api_key_revoked'
  | 'project_deleted'
  | 'idle_timeout'
  | 'stream_ended'
  | 'invalid_event_stream'
  | 'event_too_large'
  | 'callback_panicked'
  | 'signature_missing'
  | 'signature_malformed'
  | 'signature_expired'
  | 'signature_mismatch'
  | 'crypto_unavailable'
  | 'missing_secret'
  | 'empty_token'
  | 'token_unavailable'
  | 'unsupported_runtime'
  | 'invalid_spec'
  | 'invalid_query'
  | 'limit_exceeded'
  | 'storage_failure'
  | 'not_found'
  | 'bad_request'
  | 'server_error'
  | 'http_error'
  | 'network_error'
  | 'timeout'
  | 'aborted'
  | 'parse_error'
  | 'invalid_request'
  | 'invalid_document'
  | 'invalid_json'
  | 'empty_response'
  | 'delivery_in_progress'
  | 'user_not_found'
  | 'server_shutting_down'
  | 'unknown_region'
  | 'region_unavailable'
  | 'upstream_unavailable'
  | 'upstream_timeout'
  | 'email_unverified'
  | 'subscription_exists'
  | 'password_required'
  | 'invalid_password'
  | 'mfa_code_required'
  | 'reauthentication_required'
  | 'invalid_mfa_code'
  | 'invalid_mfa_challenge'
  | 'last_auth_method'
  | 'mfa_not_pending'
  | 'social_identity_not_found'
  | 'digest_mismatch'
  | 'settle_timeout'
  | 'invalid_bookmark'
  | 'project_mismatch'
  | 'query_timeout';

export type SdkErrorCode = KnownErrorCode | (string & {});

export interface SdkError {
  readonly kind: SdkErrorKind;
  readonly category: SdkErrorCategory;
  readonly status: number | null;
  readonly code: SdkErrorCode;
  readonly message: string;
  readonly requestId?: string;
  readonly retryAfterSeconds?: number;
  readonly retryable?: boolean;
  readonly outcomeUnknown?: boolean;
  readonly region?: string;
  readonly failover?: readonly string[];
  readonly cause?: unknown;
}

export interface SdkErrorDetails {
  readonly requestId?: string | undefined;
  readonly retryAfterSeconds?: number | undefined;
  readonly retryable?: boolean | undefined;
  readonly outcomeUnknown?: boolean | undefined;
  readonly region?: string | undefined;
  readonly failover?: readonly string[] | undefined;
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

export function isOk<T>(result: SdkResult<T>): result is SdkSuccess<T> {
  return result.ok;
}

export function isErr<T>(result: SdkResult<T>): result is SdkFailure {
  return !result.ok;
}

export function matchResult<T, R>(result: SdkResult<T>, onOk: (data: T) => R, onErr: (error: SdkError) => R): R {
  return result.ok ? onOk(result.data) : onErr(result.error);
}

export function unwrapOr<T>(result: SdkResult<T>, fallback: T): T {
  return result.ok ? result.data : fallback;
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
    case 416:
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
    case 412:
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

export const NON_RETRYABLE_CODES: ReadonlySet<string> = new Set([
  'feature_unavailable',
  'billing_not_configured',
  'provider_not_configured',
  'tiering_disabled',
  'query_timeout',
  'hosting_disabled',
  'project_email_unavailable',
  'app_region_excluded',
  'app_primary_required',
  'app_catalog_refreshing',
  'queue_full',
]);

export const OUTCOME_UNKNOWN_CODES: ReadonlySet<string> = new Set([
  'app_outcome_unconfirmed',
]);

export function isRetryable(error: SdkError): boolean {
  if (error.retryable !== undefined) {
    return error.retryable;
  }
  if (error.outcomeUnknown === true || OUTCOME_UNKNOWN_CODES.has(error.code) || NON_RETRYABLE_CODES.has(error.code)) {
    return false;
  }
  switch (error.category) {
    case 'rate_limited':
    case 'service_unavailable':
    case 'network':
    case 'timeout':
      return true;
    case 'server':
      return error.status === 502 || error.status === 504;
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
    ...(details?.retryable === undefined ? {} : { retryable: details.retryable }),
    ...(details?.outcomeUnknown === undefined
      ? OUTCOME_UNKNOWN_CODES.has(code)
        ? { outcomeUnknown: true }
        : {}
      : { outcomeUnknown: details.outcomeUnknown }),
    ...(details?.region === undefined ? {} : { region: details.region }),
    ...(details?.failover === undefined ? {} : { failover: details.failover }),
  };
}

export function withRetryInfo(error: SdkError, retryable: boolean, outcomeUnknown: boolean): SdkError {
  return { ...error, retryable, ...(outcomeUnknown ? { outcomeUnknown: true } : {}) };
}

export function isSdkError(value: unknown): value is SdkError {
  if (typeof value !== 'object' || value === null) {
    return false;
  }
  const candidate = value as Record<string, unknown>;
  return typeof candidate['kind'] === 'string' && typeof candidate['code'] === 'string' && typeof candidate['message'] === 'string';
}
