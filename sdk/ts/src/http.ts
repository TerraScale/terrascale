import { AFFINITY_HEADER, AffinityState } from './affinity.js';
import { bookmarkScope, newerMark, toMark, type BookmarkMark } from './bookmark.js';
import {
  abortedError,
  callbackError,
  describe,
  emptyTokenError,
  httpError,
  invalidHeadersError,
  invalidTokenError,
  isHeaderValue,
  isRecord,
  networkError,
  parseJson,
  stalledError,
  timeoutError,
} from './http-errors.js';
import { Stall, watchResponse, watchUpload } from './progress.js';
import { createSdkError, fail, ok, withRetryInfo, type SdkError, type SdkResult } from './result.js';
import { judge, pause, resolveAttempts, retryDelay } from './retry.js';
import { TokenSource, type TokenProvider } from './token.js';

export { isNewerBookmark, parseBookmark, type ParsedBookmark } from './bookmark.js';
export { describe, isRecord, REQUEST_ID_HEADER } from './http-errors.js';
export { DEFAULT_MAX_ATTEMPTS } from './retry.js';
export type { TokenProvider, TokenRequest } from './token.js';

export type FetchLike = (input: string, init?: RequestInit) => Promise<Response>;

export interface RequestOptions {
  readonly signal?: AbortSignal;
  readonly timeoutMs?: number | null;
  readonly progressTimeoutMs?: number | null;
  readonly maxAttempts?: number;
  readonly headers?: HeadersInit;
}

export const DEFAULT_TIMEOUT_MS = 30_000;

export const DEFAULT_PROGRESS_TIMEOUT_MS = 60_000;

export type UploadBody = Uint8Array | ArrayBuffer | Blob | string | ReadableStream<Uint8Array>;

export type HttpMethod = 'GET' | 'HEAD' | 'POST' | 'PUT' | 'PATCH' | 'DELETE';

export type QueryParams = Readonly<Record<string, string | undefined>>;

export interface TransportConfig {
  readonly baseUrl: string;
  readonly fetch: FetchLike | undefined;
  readonly headers: HeadersInit | undefined;
  readonly credentials: RequestCredentials | undefined;
  readonly timeoutMs: number | null | undefined;
  readonly progressTimeoutMs?: number | null | undefined;
  readonly maxAttempts?: number | undefined;
  readonly forwardBookmarks?: boolean | undefined;
}

export interface SessionState {
  token: string | null;
  readonly apiKey: string | null;
  bookmark: string | null;
  readonly exclusive?: boolean;
  readonly source?: TokenSource | undefined;
}

export type AuthState = SessionState;

export const BOOKMARK_HEADER = 'x-terrascale-bookmark';

export const BOOKMARK_STATUS_HEADER = 'x-terrascale-bookmark-status';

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
  readonly idempotent?: boolean | undefined;
  readonly transfer?: boolean | undefined;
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
  readonly headers: Headers;
  readonly stream: ReadableStream<Uint8Array> | null;
  readonly buffered: boolean;
  readonly authOverride: boolean;
  readonly scope: string;
};

type OpenedResponse = OpenResponse & { readonly stopTimer: () => void };

type Consume<T> = (opened: OpenedResponse) => Promise<SdkResult<T>>;

type Bearer = { readonly token: string | null; readonly provided: boolean };

type Limits = { readonly deadline: number | null; readonly timeoutMs: number | null; readonly progressMs: number | null };

type HeaderEntry = readonly [string, string];

const ANY_MEDIA_TYPE = ['*', '*'].join('/');

const JSON_MEDIA_TYPE = 'application/json';

const NOOP = (): void => undefined;

const NO_BEARER: Bearer = { token: null, provided: false };

const defaultFetch: FetchLike = (input, init) => globalThis.fetch(input, init);

export function tokenSource(provider: TokenProvider | undefined): TokenSource | undefined {
  return provider === undefined ? undefined : new TokenSource(provider);
}

export class Transport {
  readonly #config: TransportConfig;
  readonly #auth: SessionState;
  readonly #root: string;
  readonly #fetch: FetchLike;
  readonly #defaultHeaders: readonly HeaderEntry[];
  readonly #headerError: SdkError | null;
  readonly #defaultAccept: boolean;
  readonly #defaultBookmark: boolean;
  readonly #defaultAuth: string | null;
  readonly #marks: Map<string, BookmarkMark>;
  readonly #affinity: AffinityState;
  #pinned: BookmarkMark | null;
  #latest: BookmarkMark | null;

  constructor(config: TransportConfig, auth: SessionState, marks?: ReadonlyMap<string, BookmarkMark>, affinity?: AffinityState) {
    this.#config = config;
    this.#affinity = affinity ?? new AffinityState();
    this.#auth = auth;
    this.#root = trimTrailingSlashes(config.baseUrl);
    this.#fetch = config.fetch ?? defaultFetch;
    const entries: HeaderEntry[] = [];
    let headerError: SdkError | null = null;
    try {
      new Headers(config.headers).forEach((value, name) => {
        entries.push([name, value]);
      });
    } catch {
      headerError = invalidHeadersError(config.headers);
    }
    this.#defaultHeaders = entries;
    this.#headerError = headerError;
    this.#defaultAccept = entries.some(([name]) => name === 'accept');
    this.#defaultBookmark = entries.some(([name]) => name === BOOKMARK_HEADER);
    this.#defaultAuth = entries.find(([name]) => name === 'authorization')?.[1] ?? null;
    this.#marks = new Map(marks);
    this.#pinned = toMark(auth.bookmark);
    auth.bookmark = this.#pinned?.raw ?? null;
    let latest = this.#pinned;
    for (const mark of this.#marks.values()) {
      latest = newerMark(latest, mark);
    }
    this.#latest = latest;
  }

  get bookmark(): string | null {
    return this.#latest?.raw ?? null;
  }

  setBookmark(bookmark: string | null): void {
    const mark = toMark(bookmark);
    this.#pinned = mark;
    this.#latest = mark;
    this.#auth.bookmark = mark?.raw ?? null;
    if (mark === null) {
      this.#marks.clear();
    }
  }

  observeBookmark(raw: string | null, scope: string): void {
    if (raw === null) {
      return;
    }
    const current = this.#marks.get(scope);
    if (raw === current?.raw) {
      return;
    }
    const mark = toMark(raw);
    if (mark !== null && newerMark(current, mark) === mark) {
      this.#marks.set(scope, mark);
      this.#latest = newerMark(this.#latest, mark);
    }
  }

  get baseUrl(): string {
    return this.#config.baseUrl;
  }

  get token(): string | null {
    return this.#auth.token;
  }

  get refreshable(): boolean {
    return this.#auth.exclusive !== true && this.#auth.token === null && this.#auth.source !== undefined;
  }

  setToken(token: string | null): void {
    this.#auth.token = token;
  }

  async refreshToken(): Promise<boolean> {
    const source = this.refreshable ? this.#auth.source : undefined;
    if (source === undefined) {
      return false;
    }
    const previous = source.last;
    const refreshed = await source.refresh();
    return refreshed.ok && refreshed.data !== null && refreshed.data !== previous;
  }

  withToken(token: string | null): Transport {
    return new Transport(this.#config, { token, apiKey: null, bookmark: this.#auth.bookmark, exclusive: true }, this.#marks, this.#affinity.fork());
  }

  withHeaders(headers: HeadersInit): Transport {
    let merged: HeadersInit;
    try {
      const combined = new Headers(this.#config.headers);
      new Headers(headers).forEach((value, key) => {
        combined.set(key, value);
      });
      merged = combined;
    } catch {
      merged = headers;
    }
    const auth = this.#auth;
    return new Transport(
      { ...this.#config, headers: merged },
      {
        token: auth.token,
        apiKey: auth.apiKey,
        bookmark: auth.bookmark,
        ...(auth.exclusive === true ? { exclusive: true } : {}),
        ...(auth.source === undefined ? {} : { source: auth.source }),
      },
      this.#marks,
      this.#affinity.fork(),
    );
  }

  json<T>(spec: CallSpec): Promise<SdkResult<T>> {
    return this.#call(spec, JSON_MEDIA_TYPE, async (opened) => {
      const text = await readAll(opened);
      if (!text.ok) {
        return text;
      }
      const response = opened.response;
      return response.ok ? parseJson<T>(text.data, response.status) : fail(httpError(response, text.data));
    });
  }

  text(spec: CallSpec): Promise<SdkResult<string>> {
    return this.#call(spec, spec.accept ?? ANY_MEDIA_TYPE, async (opened) => {
      const text = await readAll(opened);
      if (!text.ok) {
        return text;
      }
      return opened.response.ok ? text : fail(httpError(opened.response, text.data));
    });
  }

  jsonWithHeaders<T>(method: HttpMethod, path: RequestPath, options?: JsonRequestOptions): Promise<SdkResult<JsonWithHeaders<T>>> {
    return this.#call({ ...options, method, path }, JSON_MEDIA_TYPE, async (opened) => {
      const text = await readAll(opened);
      if (!text.ok) {
        return text;
      }
      const response = opened.response;
      if (!response.ok) {
        return fail(httpError(response, text.data));
      }
      const parsed = parseJson<T>(text.data, response.status);
      return parsed.ok ? ok({ data: parsed.data, headers: response.headers, status: response.status }) : parsed;
    });
  }

  stream(spec: CallSpec): Promise<SdkResult<OpenResponse>> {
    return this.#call(spec, spec.accept ?? ANY_MEDIA_TYPE, async (opened) => {
      const response = opened.response;
      if (response.ok || spec.allowStatus?.includes(response.status) === true) {
        opened.stopTimer();
        return ok(opened);
      }
      const text = await readAll(opened);
      return text.ok ? fail(httpError(response, text.data)) : text;
    });
  }

  async #call<T>(spec: CallSpec, accept: string, consume: Consume<T>): Promise<SdkResult<T>> {
    const external = spec.options?.signal;
    if (external?.aborted === true) {
      return fail(abortedError(external.reason));
    }
    const prepared = this.#prepare(spec, accept);
    if (!prepared.ok) {
      return prepared;
    }
    const request = prepared.data;
    const replayable = request.stream === null;
    const idempotent = spec.idempotent ?? (spec.method === 'GET' || spec.method === 'HEAD');
    const maxAttempts = replayable ? resolveAttempts(spec.options?.maxAttempts, this.#config.maxAttempts) : 1;
    const limits = this.#limits(spec);
    let refreshed = false;
    let renewed: Bearer | null = null;
    for (let attempt = 1; ; attempt++) {
      const bearer: SdkResult<Bearer> = renewed === null ? await this.#bearer() : ok(renewed);
      if (!bearer.ok) {
        return bearer;
      }
      if (bearer.data.token !== null && !isHeaderValue(bearer.data.token)) {
        return fail(invalidTokenError(bearer.data.provided));
      }
      const result = await this.#attempt(request, bearer.data.token, limits, external, consume);
      if (result.ok) {
        return result;
      }
      const error = result.error;
      if (error.status === 401 && bearer.data.provided && !request.authOverride && replayable && !refreshed) {
        refreshed = true;
        const source = this.#auth.source;
        const latest = source?.last ?? null;
        const next: SdkResult<string | null> | undefined = latest !== null && latest !== bearer.data.token ? ok(latest) : await source?.refresh();
        if (next !== undefined && next.ok && next.data !== null && next.data !== bearer.data.token) {
          renewed = { token: next.data, provided: true };
          attempt--;
          continue;
        }
      }
      if (error.kind !== 'http' && error.kind !== 'network' && error.kind !== 'timeout') {
        return result;
      }
      const verdict = judge(error, idempotent);
      const annotated = fail(withRetryInfo(error, verdict.retry, verdict.outcomeUnknown));
      if (!verdict.retry || attempt >= maxAttempts) {
        return annotated;
      }
      const delay = retryDelay(error, attempt);
      if (delay === null || (limits.deadline !== null && Date.now() + delay >= limits.deadline)) {
        return annotated;
      }
      if (!(await pause(delay, external))) {
        return fail(abortedError(external?.reason));
      }
    }
  }

  #limits(spec: CallSpec): Limits {
    const requested = spec.options?.timeoutMs;
    if (spec.transfer === true) {
      const timeoutMs = requested === undefined ? null : resolveTimeout(requested, null);
      const progress = spec.options?.progressTimeoutMs;
      const configured = this.#config.progressTimeoutMs;
      const progressMs = resolveTimeout(
        progress !== undefined ? progress : configured === undefined ? DEFAULT_PROGRESS_TIMEOUT_MS : configured,
        null,
      );
      return { deadline: timeoutMs === null ? null : Date.now() + timeoutMs, timeoutMs, progressMs };
    }
    const timeoutMs = resolveTimeout(requested, this.#config.timeoutMs);
    return { deadline: timeoutMs === null ? null : Date.now() + timeoutMs, timeoutMs, progressMs: null };
  }

  async #bearer(): Promise<SdkResult<Bearer>> {
    const auth = this.#auth;
    const token = auth.token;
    if (auth.exclusive === true) {
      return token === null || token === '' ? fail(emptyTokenError()) : ok({ token, provided: false });
    }
    if (token !== null) {
      if (token !== '') {
        return ok({ token, provided: false });
      }
      return auth.apiKey !== null && auth.apiKey !== '' ? fail(emptyTokenError()) : ok(NO_BEARER);
    }
    const source = auth.source;
    if (source !== undefined) {
      const provided = await source.get();
      return provided.ok ? ok({ token: provided.data, provided: true }) : provided;
    }
    return ok(auth.apiKey !== null && auth.apiKey !== '' ? { token: auth.apiKey, provided: false } : NO_BEARER);
  }

  async #attempt<T>(
    request: PreparedRequest,
    bearer: string | null,
    limits: Limits,
    external: AbortSignal | undefined,
    consume: Consume<T>,
  ): Promise<SdkResult<T>> {
    const { init, headers } = request;
    if (!request.authOverride) {
      const authorization = bearer === null ? this.#defaultAuth : `Bearer ${bearer}`;
      if (authorization === null) {
        headers.delete('authorization');
      } else {
        headers.set('authorization', authorization);
      }
    }
    const remaining = limits.deadline === null ? null : Math.max(1, limits.deadline - Date.now());
    const progressMs = limits.progressMs;
    if (remaining === null && progressMs === null) {
      if (external === undefined) {
        return this.#send(request, networkError, NOOP, NOOP, null, consume);
      }
      init.signal = external;
      const classifyExternal = (cause: unknown): SdkError => (external.aborted ? abortedError(external.reason ?? cause) : networkError(cause));
      return this.#send(request, classifyExternal, NOOP, NOOP, null, consume);
    }
    const controller = new AbortController();
    let timedOut = false;
    const onAbort = (): void => {
      controller.abort(external?.reason);
    };
    external?.addEventListener('abort', onAbort, { once: true });
    let timer: ReturnType<typeof setTimeout> | undefined =
      remaining === null
        ? undefined
        : setTimeout(() => {
            timedOut = true;
            controller.abort();
          }, remaining);
    const stall = progressMs === null ? null : new Stall(progressMs, () => controller.abort());
    const stopTimer = (): void => {
      if (timer !== undefined) {
        clearTimeout(timer);
        timer = undefined;
      }
    };
    let released = false;
    const release = (): void => {
      stopTimer();
      stall?.disarm();
      if (!released) {
        released = true;
        external?.removeEventListener('abort', onAbort);
      }
    };
    const classify = (cause: unknown): SdkError => {
      if (timedOut) {
        return timeoutError(limits.timeoutMs ?? remaining ?? 0, cause);
      }
      if (stall?.stalled === true) {
        return stalledError(progressMs ?? 0, cause);
      }
      if (controller.signal.aborted) {
        return abortedError(external?.reason ?? cause);
      }
      return networkError(cause);
    };
    init.signal = controller.signal;
    if (stall !== null) {
      if (request.stream !== null) {
        init.body = watchUpload(request.stream, stall);
        stall.arm();
      } else if (!request.buffered) {
        stall.arm();
      }
    }
    return this.#send(request, classify, release, stopTimer, stall, consume);
  }

  async #send<T>(
    request: PreparedRequest,
    classify: (cause: unknown) => SdkError,
    release: () => void,
    stopTimer: () => void,
    stall: Stall | null,
    consume: Consume<T>,
  ): Promise<SdkResult<T>> {
    let pending: Promise<Response>;
    try {
      pending = this.#fetch(request.url, request.init);
    } catch (cause) {
      release();
      return fail(callbackError('The fetch function threw', cause));
    }
    let response: Response;
    try {
      response = await pending;
    } catch (cause) {
      release();
      return fail(classify(cause));
    }
    if (!isResponse(response)) {
      release();
      return fail(callbackError('The fetch function did not resolve to a Response', undefined));
    }
    this.observeBookmark(response.headers.get(BOOKMARK_HEADER), request.scope);
    this.#affinity.observe(request.init.method, response.headers);
    return consume({ response: stall === null ? response : watchResponse(response, stall), classify, release, stopTimer });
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
      const scope = bookmarkScope(path);
      const bookmark = newerMark(this.#marks.get(scope), this.#pinned);
      if (this.#config.forwardBookmarks !== false && bookmark !== null && !this.#defaultBookmark) {
        headers.set(BOOKMARK_HEADER, bookmark.raw);
      }
      const affinity = this.#affinity.value;
      if (affinity !== null) {
        headers.set(AFFINITY_HEADER, affinity);
      }
      let authOverride = false;
      const extra = spec.options?.headers;
      if (extra !== undefined) {
        let parsed: Headers;
        try {
          parsed = new Headers(extra);
        } catch {
          return fail(invalidHeadersError(extra));
        }
        parsed.forEach((value, key) => {
          headers.set(key, value);
          authOverride ||= key === 'authorization';
        });
      }
      if (spec.accept !== undefined) {
        headers.set('accept', spec.accept);
      }
      const init: RequestInit & { duplex?: 'half' } = { method: spec.method, headers };
      if (this.#config.credentials !== undefined) {
        init.credentials = this.#config.credentials;
      }
      let stream: ReadableStream<Uint8Array> | null = null;
      if (spec.json !== undefined) {
        init.body = JSON.stringify(spec.json);
        headers.set('content-type', JSON_MEDIA_TYPE);
      } else if (spec.body !== undefined) {
        headers.set('content-type', spec.contentType ?? inferContentType(spec.body));
        if (isReadableStream(spec.body)) {
          stream = spec.body;
          init.duplex = 'half';
        }
        init.body = spec.body as BodyInit;
      }
      const buffered = spec.json === undefined && spec.body !== undefined && stream === null;
      return ok({ url: appendQuery(`${this.#root}${path}`, spec.query), init, headers, stream, buffered, authOverride, scope });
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
  if (hasLoneSurrogate(segment)) {
    return 'lone UTF-16 surrogates are not allowed.';
  }
  return null;
}

function hasLoneSurrogate(segment: string): boolean {
  const length = segment.length;
  for (let index = 0; index < length; index++) {
    const code = segment.charCodeAt(index);
    if (code < 0xd800 || code > 0xdfff) {
      continue;
    }
    const trail = code <= 0xdbff && index + 1 < length ? segment.charCodeAt(index + 1) : 0;
    if (trail < 0xdc00 || trail > 0xdfff) {
      return true;
    }
    index++;
  }
  return false;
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

function isResponse(value: unknown): value is Response {
  if (typeof value !== 'object' || value === null) {
    return false;
  }
  const candidate = value as { readonly status?: unknown; readonly headers?: { readonly get?: unknown } | null };
  return typeof candidate.status === 'number' && typeof candidate.headers?.get === 'function';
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

async function readAll(opened: OpenedResponse): Promise<SdkResult<string>> {
  try {
    return ok(await opened.response.text());
  } catch (cause) {
    return fail(opened.classify(cause));
  } finally {
    opened.release();
  }
}
