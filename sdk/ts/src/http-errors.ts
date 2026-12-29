import { FAILOVER_HEADER, failoverRegions, REGION_HEADER } from './affinity.js';
import type { PreparedRequest } from './request-types.js';
import { createSdkError, fail, ok, type SdkError, type SdkResult } from './result.js';
import type { ApiErrorOperation } from './types.js';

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

export function emptyResponseError(status: number): SdkError {
  return createSdkError('parse', 'empty_response', 'Expected a JSON response body but the body was empty.', status);
}

export function invalidJsonError(status: number, cause: unknown): SdkError {
  return createSdkError('parse', 'invalid_json', `Failed to parse JSON response: ${describe(cause)}`, status, cause);
}

export function parseJson<T>(text: string, status: number): SdkResult<T> {
  try {
    return ok(JSON.parse(text) as T);
  } catch (cause) {
    return fail(isBlank(text) ? emptyResponseError(status) : invalidJsonError(status, cause));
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

function pickOperation(body: Record<string, unknown> | null): ApiErrorOperation | undefined {
  const raw = body?.['operation'];
  if (!isRecord(raw) || typeof raw['index'] !== 'number' || !Number.isInteger(raw['index'])) {
    return undefined;
  }
  const collection = typeof raw['collection'] === 'string' ? raw['collection'] : undefined;
  const id = typeof raw['id'] === 'string' ? raw['id'] : undefined;
  return {
    index: raw['index'],
    ...(collection === undefined ? {} : { collection }),
    ...(id === undefined ? {} : { id }),
  };
}

export function httpError(response: Response, text: string): SdkError {
  const parsed = tryParse(text);
  const outer = isRecord(parsed) ? parsed : null;
  const nested = outer === null ? undefined : outer['error'];
  const body = isRecord(nested) ? nested : outer;
  const code = pickString(body, 'code', 'error') ?? fallbackCode(response.status);
  const message =
    pickString(body, 'message', 'error_description', 'detail', 'title') ??
    (body === null ? plainMessage(response, text) : undefined) ??
    statusMessage(response);
  const requestId = pickString(body, 'requestId') ?? response.headers.get(REQUEST_ID_HEADER) ?? undefined;
  const region = response.headers.get(REGION_HEADER)?.trim();
  return createSdkError('http', code, message, response.status, parsed, {
    requestId,
    retryAfterSeconds: retryAfterSeconds(response),
    region: region === '' ? undefined : region,
    failover: failoverRegions(response.headers.get(FAILOVER_HEADER)),
    operation: pickOperation(body),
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

const REDIRECT_STATUSES: ReadonlySet<number> = new Set([301, 302, 303, 307, 308]);

function redirectBase(location: string | null, url: string, pathWithQuery: string): string | null {
  if (location === null || location === '') {
    return null;
  }
  try {
    const target = new URL(location, url);
    const path = pathWithQuery.split('?', 1)[0] ?? '';
    const prefix = path !== '' && target.pathname.endsWith(path) ? target.pathname.slice(0, -path.length) : '';
    return `${target.origin}${prefix}`;
  } catch {
    return null;
  }
}

export function redirectError(request: PreparedRequest, response: Response): SdkError | null {
  if (request.init.redirect !== 'manual') {
    return null;
  }
  const followed = response.redirected === true;
  if (!followed && response.type !== 'opaqueredirect' && !REDIRECT_STATUSES.has(response.status)) {
    return null;
  }
  const base = redirectBase(followed ? response.url : response.headers.get('location'), request.url, request.pathWithQuery);
  const message =
    base === null
      ? 'This address redirects to another address. Use the final address as the base URL.'
      : `This address redirects to ${base}. Use that as the base URL.`;
  void response.body?.cancel().catch(() => undefined);
  return createSdkError('http', 'redirected', message, response.status === 0 ? null : response.status, undefined, {
    requestId: response.headers.get(REQUEST_ID_HEADER) ?? undefined,
    outcomeUnknown: followed ? true : undefined,
  });
}

const HEADER_NAME = /^[!#$%&'*+.^_`|~0-9A-Za-z-]+$/;

export function isHeaderValue(value: string): boolean {
  for (let index = 0; index < value.length; index++) {
    const code = value.charCodeAt(index);
    if ((code < 0x20 && code !== 0x09) || code === 0x7f || code > 0xff) {
      return false;
    }
  }
  return true;
}

export function headerPairs(init: unknown): [string, string][] {
  const pairs: [string, string][] = [];
  if (typeof init !== 'object' || init === null) {
    return pairs;
  }
  if (typeof Headers !== 'undefined' && init instanceof Headers) {
    init.forEach((value, name) => {
      pairs.push([name, value]);
    });
    return pairs;
  }
  const entries: readonly unknown[] = Symbol.iterator in init ? Array.from(init as Iterable<unknown>) : Object.entries(init);
  for (const entry of entries) {
    const pair = Array.isArray(entry) ? (entry as readonly unknown[]) : [];
    pairs.push(pair.length === 2 ? [String(pair[0]), String(pair[1])] : ['', '']);
  }
  return pairs;
}

function invalidHeaderName(init: unknown): string | null {
  for (const [name, value] of headerPairs(init)) {
    if (!HEADER_NAME.test(name) || !isHeaderValue(value)) {
      return HEADER_NAME.test(name) ? name : null;
    }
  }
  return null;
}

export function invalidHeadersError(init: unknown): SdkError {
  const name = invalidHeaderName(init);
  const subject = name === null ? 'A header' : `The ${name} header`;
  return createSdkError('invalid', 'invalid_request', `${subject} has a name or value that is not valid in HTTP; the request was not sent.`);
}

export function invalidTokenError(provided: boolean): SdkError {
  return provided
    ? createSdkError('network', 'token_unavailable', 'The token provider returned a token that is not a valid HTTP header value.')
    : createSdkError('invalid', 'invalid_request', 'The token or API key is not a valid HTTP header value; the request was not sent.');
}

export function callbackError(message: string, cause: unknown): SdkError {
  return createSdkError('network', 'callback_panicked', cause === undefined ? message : `${message}: ${describe(cause)}`, null, cause);
}

const INSPECT = Symbol.for('nodejs.util.inspect.custom');

const DENO_INSPECT = Symbol.for('Deno.customInspect');

export function withRedactedHeaders<T extends { readonly headers: Headers }>(target: T): T {
  const display = (): Record<string, unknown> => {
    const shown: Record<string, unknown> = {};
    const descriptors = Object.getOwnPropertyDescriptors(target);
    for (const key of Object.keys(descriptors)) {
      const descriptor = descriptors[key];
      if (descriptor !== undefined && 'value' in descriptor && typeof descriptor.value !== 'function') {
        shown[key] = descriptor.value;
      }
    }
    const names: string[] = [];
    target.headers.forEach((_value, name) => {
      names.push(name);
    });
    shown['headers'] = `Headers(${names.join(', ')})`;
    return shown;
  };
  Object.defineProperty(target, INSPECT, { value: display, enumerable: false });
  Object.defineProperty(target, DENO_INSPECT, { value: display, enumerable: false });
  return target;
}

export function unwrapItems<T>(result: SdkResult<unknown>, key = 'items'): SdkResult<T[]> {
  if (!result.ok) {
    return result;
  }
  const body = result.data;
  if (isRecord(body) && Array.isArray(body[key])) {
    return ok(body[key] as T[]);
  }
  return fail(createSdkError('parse', 'parse_error', `Expected a JSON object with a "${key}" array.`, null, body));
}

export function unwrapItemsOrArray<T>(result: SdkResult<unknown>): SdkResult<T[]> {
  if (result.ok && Array.isArray(result.data)) {
    return ok(result.data as T[]);
  }
  return unwrapItems<T>(result);
}

const MAX_TIMER_MS = 2_147_483_647;

export function resolveTimeout(
  requested: number | null | undefined,
  configured: number | null | undefined,
  defaultTimeoutMs: number,
): number | null {
  const value = requested !== undefined ? requested : configured === undefined ? defaultTimeoutMs : configured;
  if (value === null || !Number.isFinite(value) || value <= 0 || value > MAX_TIMER_MS) {
    return null;
  }
  return value;
}

export function directFailure(signal: AbortSignal | null, timeoutMs: number, cause: unknown): SdkError {
  return signal !== null && signal.aborted ? timeoutError(timeoutMs, cause) : networkError(cause);
}

export function isResponse(value: unknown): value is Response {
  if (typeof value !== 'object' || value === null) {
    return false;
  }
  const candidate = value as { readonly status?: unknown; readonly headers?: { readonly get?: unknown } | null };
  return typeof candidate.status === 'number' && typeof candidate.headers?.get === 'function';
}

export function inferContentType(body: unknown): string {
  if (typeof body === 'string') {
    return 'text/plain;charset=utf-8';
  }
  if (typeof Blob !== 'undefined' && body instanceof Blob && body.type !== '') {
    return body.type;
  }
  return 'application/octet-stream';
}

export interface JsonWithHeaders<T> {
  readonly data: T;
  readonly headers: Headers;
  readonly status: number;
}

export interface OpenResponse {
  readonly response: Response;
  readonly classify: (cause: unknown) => SdkError;
  readonly release: () => void;
}

export type OpenedResponse = OpenResponse & { readonly stopTimer: () => void };

async function readAll(opened: OpenedResponse): Promise<SdkResult<string>> {
  try {
    return ok(await opened.response.text());
  } catch (cause) {
    return fail({ ...opened.classify(cause), status: opened.response.status });
  } finally {
    opened.release();
  }
}

export async function consumeJson<T>(opened: OpenedResponse): Promise<SdkResult<T>> {
  const text = await readAll(opened);
  if (!text.ok) {
    return text;
  }
  const response = opened.response;
  return response.ok ? parseJson<T>(text.data, response.status) : fail(httpError(response, text.data));
}

export async function consumeText(opened: OpenedResponse): Promise<SdkResult<string>> {
  const text = await readAll(opened);
  if (!text.ok) {
    return text;
  }
  return opened.response.ok ? text : fail(httpError(opened.response, text.data));
}

export async function consumeJsonWithHeaders<T>(opened: OpenedResponse): Promise<SdkResult<JsonWithHeaders<T>>> {
  const parsed = await consumeJson<T>(opened);
  return parsed.ok ? ok({ data: parsed.data, headers: opened.response.headers, status: opened.response.status }) : parsed;
}

export async function consumeStream(opened: OpenedResponse, allowStatus: readonly number[] | undefined): Promise<SdkResult<OpenResponse>> {
  const response = opened.response;
  if (response.ok || allowStatus?.includes(response.status) === true) {
    opened.stopTimer();
    return ok(opened);
  }
  const text = await readAll(opened);
  return text.ok ? fail(httpError(response, text.data)) : text;
}

export function originHost(url: string): string | undefined {
  try {
    return new URL(url).hostname || undefined;
  } catch {
    return undefined;
  }
}
