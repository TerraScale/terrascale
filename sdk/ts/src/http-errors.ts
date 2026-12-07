import { createSdkError, fail, ok, type SdkError, type SdkResult } from './result.js';

export const REQUEST_ID_HEADER = 'x-request-id';

const MAX_MESSAGE_LENGTH = 500;

export function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

export function describe(cause: unknown): string {
  if (cause instanceof Error) {
    return cause.message;
  }
  return typeof cause === 'string' ? cause : String(cause);
}

function isBlank(text: string): boolean {
  for (let index = 0; index < text.length; index++) {
    const code = text.charCodeAt(index);
    if (code > 32 && !isUnicodeSpace(code)) {
      return false;
    }
  }
  return true;
}

function isUnicodeSpace(code: number): boolean {
  if (code < 0xa0) {
    return false;
  }
  return (
    code === 0xa0 ||
    code === 0x1680 ||
    (code >= 0x2000 && code <= 0x200a) ||
    code === 0x2028 ||
    code === 0x2029 ||
    code === 0x202f ||
    code === 0x205f ||
    code === 0x3000 ||
    code === 0xfeff
  );
}

export function parseJson<T>(text: string, status: number): SdkResult<T> {
  if (isBlank(text)) {
    return fail(createSdkError('parse', 'empty_response', 'Expected a JSON response body but the body was empty.', status));
  }
  try {
    return ok(JSON.parse(text) as T);
  } catch (cause) {
    return fail(createSdkError('parse', 'invalid_json', `Failed to parse JSON response: ${describe(cause)}`, status, cause));
  }
}

function tryParse(text: string): unknown {
  if (isBlank(text)) {
    return undefined;
  }
  try {
    return JSON.parse(text) as unknown;
  } catch {
    return undefined;
  }
}

function fallbackCode(status: number): string {
  switch (status) {
    case 400:
      return 'bad_request';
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
    case 412:
      return 'precondition_failed';
    case 413:
      return 'payload_too_large';
    case 416:
      return 'invalid_range';
    case 429:
      return 'rate_limited';
    case 503:
      return 'service_unavailable';
    default:
      return status >= 500 ? 'server_error' : 'http_error';
  }
}

function retryAfterSeconds(response: Response): number | undefined {
  const raw = response.headers.get('retry-after');
  if (raw === null || raw.trim() === '') {
    return undefined;
  }
  const trimmed = raw.trim();
  if (/^[0-9]+$/.test(trimmed)) {
    return Number(trimmed);
  }
  const date = Date.parse(trimmed);
  return Number.isNaN(date) ? undefined : Math.max(0, Math.ceil((date - Date.now()) / 1000));
}

function pickString(body: Record<string, unknown> | null, ...keys: readonly string[]): string | undefined {
  if (body === null) {
    return undefined;
  }
  for (const key of keys) {
    const value = body[key];
    if (typeof value === 'string' && value !== '') {
      return value;
    }
  }
  return undefined;
}

export function httpError(response: Response, text: string): SdkError {
  const parsed = tryParse(text);
  const body = isRecord(parsed) ? parsed : null;
  const code = pickString(body, 'code', 'error') ?? fallbackCode(response.status);
  const message =
    pickString(body, 'message', 'error_description', 'detail', 'title') ??
    (body === null ? plainMessage(response, text) : undefined) ??
    statusMessage(response);
  const requestId = pickString(body, 'requestId') ?? response.headers.get(REQUEST_ID_HEADER) ?? undefined;
  return createSdkError('http', code, message, response.status, parsed, {
    requestId,
    retryAfterSeconds: retryAfterSeconds(response),
  });
}

function statusMessage(response: Response): string {
  return response.statusText !== '' ? response.statusText : `Request failed with status ${response.status}.`;
}

function plainMessage(response: Response, text: string): string | undefined {
  const trimmed = text.trim();
  if (trimmed === '') {
    return undefined;
  }
  const contentType = response.headers.get('content-type') ?? '';
  if (/html|xml/i.test(contentType) || trimmed.startsWith('<')) {
    const title = /<title[^>]*>([^<]*)<\/title>/i.exec(trimmed)?.[1]?.replace(/\s+/g, ' ').trim() ?? '';
    const summary = title !== '' ? title : statusMessage(response);
    return `Upstream returned an HTML error page (HTTP ${response.status}): ${summary.slice(0, 200)}`;
  }
  return trimmed.replace(/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f]/g, '').slice(0, MAX_MESSAGE_LENGTH);
}

export function timeoutError(timeoutMs: number, cause: unknown): SdkError {
  return createSdkError('timeout', 'timeout', `Request timed out after ${timeoutMs}ms.`, null, cause);
}

export function stalledError(progressMs: number, cause: unknown): SdkError {
  return createSdkError('timeout', 'timeout', `Request made no progress for ${progressMs}ms.`, null, cause);
}

export function emptyTokenError(): SdkError {
  return createSdkError('invalid', 'empty_token', 'The supplied token is empty; the request was not sent.', null);
}

export function abortedError(cause: unknown): SdkError {
  return createSdkError('aborted', 'aborted', 'Request was aborted.', null, cause);
}

export function networkError(cause: unknown): SdkError {
  return createSdkError('network', 'network_error', `Network request failed: ${describe(cause)}`, null, cause);
}
