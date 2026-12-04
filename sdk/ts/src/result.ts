export type SdkErrorKind = 'http' | 'network' | 'timeout' | 'aborted' | 'parse' | 'invalid';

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
  readonly status: number | null;
  readonly code: SdkErrorCode;
  readonly message: string;
  readonly cause?: unknown;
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

export function createSdkError(
  kind: SdkErrorKind,
  code: SdkErrorCode,
  message: string,
  status: number | null = null,
  cause?: unknown,
): SdkError {
  return cause === undefined ? { kind, code, message, status } : { kind, code, message, status, cause };
}

export function isSdkError(value: unknown): value is SdkError {
  if (typeof value !== 'object' || value === null) {
    return false;
  }
  const candidate = value as Record<string, unknown>;
  return typeof candidate['kind'] === 'string' && typeof candidate['code'] === 'string' && typeof candidate['message'] === 'string';
}
