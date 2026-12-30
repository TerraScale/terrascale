import { NON_RETRYABLE_CODES, type SdkError } from './result.js';

export const DEFAULT_MAX_ATTEMPTS = 3;

export const MAX_RETRY_AFTER_SECONDS = 5;

const BASE_DELAY_MS = 100;

const MAX_DELAY_MS = 2_000;

const CONNECT_CODES: ReadonlySet<string> = new Set([
  'ECONNREFUSED',
  'ENOTFOUND',
  'EAI_AGAIN',
  'EAI_NONAME',
  'EHOSTUNREACH',
  'ENETUNREACH',
  'ERR_TLS_CERT_ALTNAME_INVALID',
  'UND_ERR_CONNECT_TIMEOUT',
  'ConnectionRefused',
  'FailedToOpenSocket',
  'CERT_HAS_EXPIRED',
  'DEPTH_ZERO_SELF_SIGNED_CERT',
  'SELF_SIGNED_CERT_IN_CHAIN',
  'UNABLE_TO_GET_ISSUER_CERT_LOCALLY',
  'UNABLE_TO_VERIFY_LEAF_SIGNATURE',
]);

export interface RetryVerdict {
  readonly retry: boolean;
  readonly outcomeUnknown: boolean;
}

const RETRY: RetryVerdict = { retry: true, outcomeUnknown: false };

const FINAL: RetryVerdict = { retry: false, outcomeUnknown: false };

const UNKNOWN: RetryVerdict = { retry: false, outcomeUnknown: true };

export function resolveAttempts(requested: number | undefined, configured: number | undefined): number {
  const value = requested ?? configured ?? DEFAULT_MAX_ATTEMPTS;
  return Number.isFinite(value) && value >= 1 ? Math.floor(value) : 1;
}

export function judge(error: SdkError, idempotent: boolean, fallback = false): RetryVerdict {
  if (error.code === 'redirected') {
    return error.outcomeUnknown === true ? UNKNOWN : FINAL;
  }
  switch (error.kind) {
    case 'http':
      if (NON_RETRYABLE_CODES.has(error.code)) {
        return FINAL;
      }
      if (error.code === 'strong_owner_unavailable' || error.code === 'queue_moving' || error.status === 429 || (fallback && idempotent)) {
        return RETRY;
      }
      if (error.status === 502 || error.status === 503 || error.status === 504) {
        return idempotent ? RETRY : UNKNOWN;
      }
      return FINAL;
    case 'network':
      if (error.status === null && neverConnected(error.cause, 0)) {
        return RETRY;
      }
      return idempotent ? RETRY : UNKNOWN;
    case 'timeout':
      return idempotent ? RETRY : UNKNOWN;
    case 'aborted':
    case 'parse':
    case 'invalid':
      return FINAL;
  }
}

export function retryDelay(error: SdkError, attempt: number): number | null {
  const hinted = error.retryAfterSeconds;
  if (hinted !== undefined) {
    return hinted > MAX_RETRY_AFTER_SECONDS ? null : hinted * 1000;
  }
  return Math.random() * Math.min(MAX_DELAY_MS, BASE_DELAY_MS * 2 ** Math.min(attempt - 1, 16));
}

export function pause(ms: number, signal: AbortSignal | undefined): Promise<boolean> {
  return new Promise((resolve) => {
    if (signal?.aborted === true) {
      resolve(false);
      return;
    }
    const onAbort = (): void => {
      clearTimeout(timer);
      resolve(false);
    };
    const timer = setTimeout(() => {
      signal?.removeEventListener('abort', onAbort);
      resolve(true);
    }, ms);
    signal?.addEventListener('abort', onAbort, { once: true });
  });
}

function neverConnected(cause: unknown, depth: number): boolean {
  if (typeof cause !== 'object' || cause === null || depth > 4) {
    return false;
  }
  const record = cause as { readonly code?: unknown; readonly cause?: unknown; readonly errors?: unknown };
  const code = record.code;
  if (typeof code === 'string' && CONNECT_CODES.has(code)) {
    return true;
  }
  if (Array.isArray(record.errors) && record.errors.length > 0 && record.errors.every((inner: unknown) => neverConnected(inner, depth + 1))) {
    return true;
  }
  return neverConnected(record.cause, depth + 1);
}

export function isSocketReset(error: SdkError): boolean {
  if (error.kind !== 'network') return false;
  let cause = error.cause;
  for (let depth = 0; depth < 5 && typeof cause === 'object' && cause !== null; depth++) {
    if ('code' in cause && (cause.code === 'ECONNRESET' || cause.code === 'UND_ERR_SOCKET')) return true;
    cause = 'cause' in cause ? cause.cause : undefined;
  }
  return false;
}
