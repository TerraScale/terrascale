export type HostErrorCode =
  | "invalid_request"
  | "not_found"
  | "conflict"
  | "precondition_failed"
  | "forbidden"
  | "limit_exceeded"
  | "quota_exceeded"
  | "unavailable"
  | "wrong_region"
  | "timeout"
  | "blocked_address"
  | "upstream_failed"
  | "internal";

export interface HostError {
  readonly code: HostErrorCode;
  readonly message: string;
  readonly retryable: boolean;
}

export type Result<T, E = HostError> =
  | { readonly ok: true; readonly data: T }
  | { readonly ok: false; readonly error: E };

export function ok<T>(data: T): Result<T, never> {
  return { ok: true, data };
}

export function err<E>(error: E): Result<never, E> {
  return { ok: false, error };
}

export function isOk<T, E>(result: Result<T, E>): result is { readonly ok: true; readonly data: T } {
  return result.ok;
}

export function isErr<T, E>(result: Result<T, E>): result is { readonly ok: false; readonly error: E } {
  return !result.ok;
}

export function unwrapOr<T, E>(result: Result<T, E>, fallback: T): T {
  return result.ok ? result.data : fallback;
}

export function mapResult<T, U, E>(result: Result<T, E>, fn: (value: T) => U): Result<U, E> {
  return result.ok ? ok(fn(result.data)) : result;
}

export function matchResult<T, E, R>(
  result: Result<T, E>,
  handlers: {
    readonly ok: (data: T) => R;
    readonly err: (error: E) => R;
  },
): R {
  return result.ok ? handlers.ok(result.data) : handlers.err(result.error);
}

export function hostError(code: HostErrorCode, message: string, retryable = false): HostError {
  return { code, message, retryable };
}
