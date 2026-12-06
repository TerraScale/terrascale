import { isNewerBookmark, parseBookmark, type ParsedBookmark } from './bookmark.js';
import { createSdkError, fail, ok, type SdkError, type SdkResult } from './result.js';

export { isNewerBookmark, parseBookmark, type ParsedBookmark } from './bookmark.js';

export type FetchLike = (input: string, init?: RequestInit) => Promise<Response>;

export interface RequestOptions {
  readonly signal?: AbortSignal;
  readonly timeoutMs?: number | null;
  readonly headers?: HeadersInit;
}

export const DEFAULT_TIMEOUT_MS = 30_000;

export type UploadBody = Uint8Array | ArrayBuffer | Blob | string | ReadableStream<Uint8Array>;

export type HttpMethod = 'GET' | 'HEAD' | 'POST' | 'PUT' | 'PATCH' | 'DELETE';

export type QueryParams = Readonly<Record<string, string | undefined>>;

export interface TransportConfig {
  readonly baseUrl: string;
  readonly fetch: FetchLike | undefined;
  readonly headers: HeadersInit | undefined;
  readonly credentials: RequestCredentials | undefined;
  readonly timeoutMs: number | null | undefined;
  readonly forwardBookmarks?: boolean | undefined;
}

export interface SessionState {
  token: string | null;
  readonly apiKey: string | null;
  bookmark: string | null;
  parsedBookmark?: ParsedBookmark | null;
}

export type AuthState = SessionState;

export const BOOKMARK_HEADER = 'x-terrascale-bookmark';

export const BOOKMARK_STATUS_HEADER = 'x-terrascale-bookmark-status';

export const REQUEST_ID_HEADER = 'x-request-id';

export interface InvalidPath {
  readonly invalid: SdkError;
}

export type RequestPath = string | InvalidPath;

export interface CallSpec {
  readonly method: HttpMethod;
  readonly path: RequestPath;
  readonly query?: QueryParams | undefined;
  readonly json?: unknown;
  readonly body?: UploadBody | undefined;
  readonly contentType?: string | undefined;
  readonly accept?: string | undefined;
  readonly allowStatus?: readonly number[] | undefined;
  readonly options?: RequestOptions | undefined;
}

export type JsonRequestOptions = Omit<CallSpec, 'method' | 'path'>;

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

type PreparedRequest = {
  readonly url: string;
  readonly init: RequestInit & { duplex?: 'half' };
};

type OpenedResponse = OpenResponse & { readonly stopTimer: () => void };

type HeaderEntry = readonly [string, string];

const MAX_MESSAGE_LENGTH = 500;

const ANY_MEDIA_TYPE = ['*', '*'].join('/');

const JSON_MEDIA_TYPE = 'application/json';

const NOOP = (): void => undefined;

const defaultFetch: FetchLike = (input, init) => globalThis.fetch(input, init);

export class Transport {
  readonly #config: TransportConfig;
  readonly #auth: SessionState;
  readonly #root: string;
  readonly #fetch: FetchLike;
  readonly #defaultHeaders: readonly HeaderEntry[];
  readonly #headerError: SdkError | null;
  readonly #defaultAccept: boolean;
  readonly #defaultBookmark: boolean;
  #bookmarkSource: string | null;

  constructor(config: TransportConfig, auth: SessionState) {
    this.#config = config;
    this.#auth = auth;
    this.#root = trimTrailingSlashes(config.baseUrl);
    this.#fetch = config.fetch ?? defaultFetch;
    const entries: HeaderEntry[] = [];
    let headerError: SdkError | null = null;
    try {
      new Headers(config.headers).forEach((value, name) => {
        entries.push([name, value]);
      });
    } catch (cause) {
      headerError = createSdkError('invalid', 'invalid_request', `Failed to prepare request: ${describe(cause)}`, null, cause);
    }
    this.#defaultHeaders = entries;
    this.#headerError = headerError;
    this.#defaultAccept = entries.some(([name]) => name === 'accept');
    this.#defaultBookmark = entries.some(([name]) => name === BOOKMARK_HEADER);
    const parsed = parseBookmark(auth.bookmark);
    const bookmark = parsed === null ? null : (auth.bookmark?.trim() ?? null);
    auth.bookmark = bookmark;
    auth.parsedBookmark = parsed;
    this.#bookmarkSource = bookmark;
  }

  get bookmark(): string | null {
    return this.#auth.bookmark;
  }

  setBookmark(bookmark: string | null): void {
    const parsed = bookmark === null ? null : parseBookmark(bookmark);
    this.#storeBookmark(parsed === null || bookmark === null ? null : bookmark.trim(), parsed);
  }

  observeBookmark(raw: string | null): void {
    if (raw === null || raw === this.#auth.bookmark) {
      return;
    }
    const candidate = parseBookmark(raw);
    if (candidate !== null && isNewerBookmark(candidate, this.#currentBookmark())) {
      this.#storeBookmark(raw.trim(), candidate);
    }
  }

  #currentBookmark(): ParsedBookmark | null {
    const auth = this.#auth;
    const cached = auth.parsedBookmark;
    if (cached !== undefined && auth.bookmark === this.#bookmarkSource) {
      return cached;
    }
    const parsed = parseBookmark(auth.bookmark);
    auth.parsedBookmark = parsed;
    this.#bookmarkSource = auth.bookmark;
    return parsed;
  }

  #storeBookmark(bookmark: string | null, parsed: ParsedBookmark | null): void {
    this.#auth.bookmark = bookmark;
    this.#auth.parsedBookmark = parsed;
    this.#bookmarkSource = bookmark;
  }

  get baseUrl(): string {
    return this.#config.baseUrl;
  }

  get token(): string | null {
    return this.#auth.token;
  }

  setToken(token: string | null): void {
    this.#auth.token = token;
  }

  withToken(token: string | null): Transport {
    return new Transport(this.#config, { token, apiKey: this.#auth.apiKey, bookmark: this.#auth.bookmark });
  }

  withHeaders(headers: HeadersInit): Transport {
    const merged = new Headers(this.#config.headers);
    new Headers(headers).forEach((value, key) => {
      merged.set(key, value);
    });
    return new Transport(
      { ...this.#config, headers: merged },
      { token: this.#auth.token, apiKey: this.#auth.apiKey, bookmark: this.#auth.bookmark },
    );
  }

  async json<T>(spec: CallSpec): Promise<SdkResult<T>> {
    const opened = await this.#open(spec, JSON_MEDIA_TYPE);
    if (!opened.ok) {
      return opened;
    }
    const { response, classify, release } = opened.data;
    let text: SdkResult<string>;
    try {
      text = await readText(response, classify);
    } finally {
      release();
    }
    if (!text.ok) {
      return text;
    }
    if (!response.ok) {
      return fail(httpError(response, text.data));
    }
    return parseJson<T>(text.data, response.status);
  }

  async text(spec: CallSpec): Promise<SdkResult<string>> {
    const opened = await this.#open(spec, spec.accept ?? ANY_MEDIA_TYPE);
    if (!opened.ok) {
      return opened;
    }
    const { response, classify, release } = opened.data;
    let text: SdkResult<string>;
    try {
      text = await readText(response, classify);
    } finally {
      release();
    }
    if (!text.ok) {
      return text;
    }
    return response.ok ? text : fail(httpError(response, text.data));
  }

  async jsonWithHeaders<T>(method: HttpMethod, path: RequestPath, options?: JsonRequestOptions): Promise<SdkResult<JsonWithHeaders<T>>> {
    const opened = await this.#open({ ...options, method, path }, JSON_MEDIA_TYPE);
    if (!opened.ok) {
      return opened;
    }
    const { response, classify, release } = opened.data;
    let text: SdkResult<string>;
    try {
      text = await readText(response, classify);
    } finally {
      release();
    }
    if (!text.ok) {
      return text;
    }
    if (!response.ok) {
      return fail(httpError(response, text.data));
    }
    const parsed = parseJson<T>(text.data, response.status);
    return parsed.ok ? ok({ data: parsed.data, headers: response.headers, status: response.status }) : parsed;
  }

  async stream(spec: CallSpec): Promise<SdkResult<OpenResponse>> {
    const opened = await this.#open(spec, spec.accept ?? ANY_MEDIA_TYPE);
    if (!opened.ok) {
      return opened;
    }
    const { response, classify, release, stopTimer } = opened.data;
    if (response.ok || spec.allowStatus?.includes(response.status) === true) {
      stopTimer();
      return opened;
    }
    const text = await readText(response, classify);
    release();
    return text.ok ? fail(httpError(response, text.data)) : text;
  }

  async #open(spec: CallSpec, accept: string): Promise<SdkResult<OpenedResponse>> {
    const external = spec.options?.signal;
    if (external?.aborted === true) {
      return fail(abortedError(external.reason));
    }
    const prepared = this.#prepare(spec, accept);
    if (!prepared.ok) {
      return prepared;
    }
    const { url, init } = prepared.data;
    const timeoutMs = resolveTimeout(spec.options?.timeoutMs, this.#config.timeoutMs);
    if (timeoutMs === null) {
      if (external === undefined) {
        return this.#send(url, init, accept, networkError, NOOP, NOOP);
      }
      init.signal = external;
      const classifyExternal = (cause: unknown): SdkError => (external.aborted ? abortedError(external.reason ?? cause) : networkError(cause));
      return this.#send(url, init, accept, classifyExternal, NOOP, NOOP);
    }
    const controller = new AbortController();
    let timedOut = false;
    const onAbort = (): void => {
      controller.abort(external?.reason);
    };
    external?.addEventListener('abort', onAbort, { once: true });
    let timer: ReturnType<typeof setTimeout> | undefined = setTimeout(() => {
      timedOut = true;
      controller.abort();
    }, timeoutMs);
    const stopTimer = (): void => {
      if (timer !== undefined) {
        clearTimeout(timer);
        timer = undefined;
      }
    };
    let released = false;
    const release = (): void => {
      stopTimer();
      if (!released) {
        released = true;
        external?.removeEventListener('abort', onAbort);
      }
    };
    const classify = (cause: unknown): SdkError => {
      if (timedOut) {
        return timeoutError(timeoutMs, cause);
      }
      if (controller.signal.aborted) {
        return abortedError(external?.reason ?? cause);
      }
      return networkError(cause);
    };
    init.signal = controller.signal;
    return this.#send(url, init, accept, classify, release, stopTimer);
  }

  async #send(
    url: string,
    init: RequestInit,
    accept: string,
    classify: (cause: unknown) => SdkError,
    release: () => void,
    stopTimer: () => void,
  ): Promise<SdkResult<OpenedResponse>> {
    try {
      const response = await this.#fetch(url, init);
      this.observeBookmark(response.headers.get(BOOKMARK_HEADER));
      if (response.ok && accept !== JSON_MEDIA_TYPE) {
        stopTimer();
      }
      return ok({ response, classify, release, stopTimer });
    } catch (cause) {
      release();
      return fail(classify(cause));
    }
  }

  #prepare(spec: CallSpec, accept: string): SdkResult<PreparedRequest> {
    const path = spec.path;
    if (typeof path !== 'string') {
      return fail(path.invalid);
    }
    if (this.#headerError !== null) {
      return fail(this.#headerError);
    }
    try {
      const headers = new Headers();
      for (const [name, value] of this.#defaultHeaders) {
        headers.set(name, value);
      }
      if (!this.#defaultAccept) {
        headers.set('accept', accept);
      }
      const token = this.#auth.token;
      const bearer = token !== null && token !== '' ? token : this.#auth.apiKey;
      if (bearer !== null && bearer !== '') {
        headers.set('authorization', `Bearer ${bearer}`);
      }
      const bookmark = this.#auth.bookmark;
      if (this.#config.forwardBookmarks !== false && bookmark !== null && !this.#defaultBookmark) {
        headers.set(BOOKMARK_HEADER, bookmark);
      }
      if (spec.options?.headers !== undefined) {
        new Headers(spec.options.headers).forEach((value, key) => {
          headers.set(key, value);
        });
      }
      if (spec.accept !== undefined) {
        headers.set('accept', spec.accept);
      }
      const init: RequestInit & { duplex?: 'half' } = { method: spec.method, headers };
      if (this.#config.credentials !== undefined) {
        init.credentials = this.#config.credentials;
      }
      if (spec.json !== undefined) {
        init.body = JSON.stringify(spec.json);
        headers.set('content-type', JSON_MEDIA_TYPE);
      } else if (spec.body !== undefined) {
        init.body = spec.body as BodyInit;
        headers.set('content-type', spec.contentType ?? inferContentType(spec.body));
        if (isReadableStream(spec.body)) {
          init.duplex = 'half';
        }
      }
      return ok({ url: appendQuery(`${this.#root}${path}`, spec.query), init });
    } catch (cause) {
      return fail(createSdkError('invalid', 'invalid_request', `Failed to prepare request: ${describe(cause)}`, null, cause));
    }
  }
}

export function pathOf(...segments: readonly string[]): RequestPath {
  const encoded: string[] = [];
  for (const segment of segments) {
    const problem = segmentProblem(segment);
    if (problem !== null) {
      return invalidPath(`Invalid path segment ${JSON.stringify(segment)}: ${problem}`);
    }
    encoded.push(encodeURIComponent(segment));
  }
  return `/${encoded.join('/')}`;
}

export function scopedPath(projectId: string | undefined, ...rest: readonly string[]): RequestPath {
  return projectId === undefined || projectId === '' ? pathOf(...rest) : pathOf('projects', projectId, ...rest);
}

export function projectArgs<T>(first: string | T | undefined, second: T | undefined): readonly [string | undefined, T | undefined] {
  if (typeof first === 'string') {
    return [first, second];
  }
  return first === undefined ? [undefined, second] : [undefined, first];
}

export function keyPath(key: string): RequestPath {
  const trimmed = key.replace(/^\/+/, '');
  if (trimmed === '') {
    return invalidPath('Object key must not be empty.');
  }
  const encoded: string[] = [];
  for (const segment of trimmed.split('/')) {
    const problem = segmentProblem(segment);
    if (problem !== null) {
      return invalidPath(`Invalid object key ${JSON.stringify(key)}: ${problem}`);
    }
    encoded.push(encodeURIComponent(segment));
  }
  return encoded.join('/');
}

export function joinPath(base: RequestPath, tail: RequestPath): RequestPath {
  if (typeof base !== 'string') {
    return base;
  }
  if (typeof tail !== 'string') {
    return tail;
  }
  return `${base}/${tail}`;
}

export function isValidPath(path: RequestPath): path is string {
  return typeof path === 'string';
}

function segmentProblem(segment: string): string | null {
  if (segment === '') {
    return 'empty path segments are not allowed.';
  }
  if (segment === '.' || segment === '..') {
    return "'.' and '..' path segments are not allowed.";
  }
  if (segment.includes('\\')) {
    return 'backslashes are not allowed.';
  }
  if (/[\u0000-\u001f\u007f]/.test(segment)) {
    return 'control characters are not allowed.';
  }
  return null;
}

function invalidPath(message: string): InvalidPath {
  return { invalid: createSdkError('invalid', 'validation_error', message) };
}

const MAX_TIMER_MS = 2_147_483_647;

function resolveTimeout(requested: number | null | undefined, configured: number | null | undefined): number | null {
  const value = requested !== undefined ? requested : configured === undefined ? DEFAULT_TIMEOUT_MS : configured;
  if (value === null || !Number.isFinite(value) || value <= 0 || value > MAX_TIMER_MS) {
    return null;
  }
  return value;
}

export function buildUrl(baseUrl: string, path: string, query?: QueryParams): string {
  return appendQuery(`${trimTrailingSlashes(baseUrl)}${path}`, query);
}

function trimTrailingSlashes(value: string): string {
  let end = value.length;
  while (end > 0 && value.charCodeAt(end - 1) === 47) {
    end--;
  }
  return end === value.length ? value : value.slice(0, end);
}

function appendQuery(url: string, query: QueryParams | undefined): string {
  if (query === undefined) {
    return url;
  }
  let search = '';
  for (const key in query) {
    if (!Object.prototype.hasOwnProperty.call(query, key)) {
      continue;
    }
    const value = query[key];
    if (value === undefined) {
      continue;
    }
    search += `${search === '' ? '?' : '&'}${formEncode(key)}=${formEncode(value)}`;
  }
  return search === '' ? url : `${url}${search}`;
}

const FORM_SAFE = /^[A-Za-z0-9*._-]*$/;

const FORM_UNSAFE = /%20|[!'()~]/g;

function formEscape(match: string): string {
  return match === '%20' ? '+' : `%${match.charCodeAt(0).toString(16).toUpperCase()}`;
}

function formEncode(value: string): string {
  if (FORM_SAFE.test(value)) {
    return value;
  }
  let encoded: string;
  try {
    encoded = encodeURIComponent(value);
  } catch {
    return new URLSearchParams([['', value]]).toString().slice(1);
  }
  return encoded.replace(FORM_UNSAFE, formEscape);
}

export function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

export function unwrapItems<T>(result: SdkResult<unknown>): SdkResult<T[]> {
  if (!result.ok) {
    return result;
  }
  const body = result.data;
  if (isRecord(body) && Array.isArray(body['items'])) {
    return ok(body['items'] as T[]);
  }
  return fail(createSdkError('parse', 'parse_error', 'Expected a JSON object with an "items" array.', null, body));
}

export function unwrapItemsOrArray<T>(result: SdkResult<unknown>): SdkResult<T[]> {
  if (result.ok && Array.isArray(result.data)) {
    return ok(result.data as T[]);
  }
  return unwrapItems<T>(result);
}

export function describe(cause: unknown): string {
  if (cause instanceof Error) {
    return cause.message;
  }
  return typeof cause === 'string' ? cause : String(cause);
}

function isReadableStream(body: UploadBody): body is ReadableStream<Uint8Array> {
  return typeof ReadableStream !== 'undefined' && body instanceof ReadableStream;
}

function inferContentType(body: UploadBody): string {
  if (typeof body === 'string') {
    return 'text/plain;charset=utf-8';
  }
  if (typeof Blob !== 'undefined' && body instanceof Blob && body.type !== '') {
    return body.type;
  }
  return 'application/octet-stream';
}

async function readText(response: Response, classify: (cause: unknown) => SdkError): Promise<SdkResult<string>> {
  try {
    return ok(await response.text());
  } catch (cause) {
    return fail(classify(cause));
  }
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

function parseJson<T>(text: string, status: number): SdkResult<T> {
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

function httpError(response: Response, text: string): SdkError {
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

function timeoutError(timeoutMs: number, cause: unknown): SdkError {
  return createSdkError('timeout', 'timeout', `Request timed out after ${timeoutMs}ms.`, null, cause);
}

function abortedError(cause: unknown): SdkError {
  return createSdkError('aborted', 'aborted', 'Request was aborted.', null, cause);
}

function networkError(cause: unknown): SdkError {
  return createSdkError('network', 'network_error', `Network request failed: ${describe(cause)}`, null, cause);
}
