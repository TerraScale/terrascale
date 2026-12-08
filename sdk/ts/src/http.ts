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
  networkError,
  parseJson,
  stalledError,
  timeoutError,
} from './http-errors.js';
import { appendQuery, trimTrailingSlashes, type QueryParams, type RequestPath } from './http-path.js';
import { Stall, watchResponse, watchUpload } from './progress.js';
import { createSdkError, fail, ok, withRetryInfo, type SdkError, type SdkResult } from './result.js';
import { judge, pause, resolveAttempts, retryDelay } from './retry.js';
import { TokenSource, type TokenProvider } from './token.js';

export { isNewerBookmark, parseBookmark, type ParsedBookmark } from './bookmark.js';
export { describe, isRecord, REQUEST_ID_HEADER, unwrapItems, unwrapItemsOrArray } from './http-errors.js';
export {
  appendSegment,
  appendStatic,
  buildUrl,
  isValidPath,
  joinPath,
  keyPath,
  pathOf,
  projectArgs,
  scopedPath,
} from './http-path.js';
export type { InvalidPath, QueryParams, RequestPath } from './http-path.js';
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
  readonly headerMap: Record<string, string> | null;
  readonly headers: Headers | null;
  readonly stream: ReadableStream<Uint8Array> | null;
  readonly buffered: boolean;
  readonly authOverride: boolean;
  readonly scope: string;
};

type OpenedResponse = OpenResponse & { readonly stopTimer: () => void };

type Consume<T> = (opened: OpenedResponse) => Promise<SdkResult<T>>;

type DirectMode = 0 | 1 | 2;

type Limits = { readonly deadline: number | null; readonly timeoutMs: number | null; readonly progressMs: number | null };

const MODE_JSON: DirectMode = 0;
const MODE_TEXT: DirectMode = 1;
const MODE_JSON_HEADERS: DirectMode = 2;
const ANY_MEDIA_TYPE = ['*', '*'].join('/');
const JSON_MEDIA_TYPE = 'application/json';
const NOOP = (): void => undefined;
const EMPTY_HEADERS: Readonly<Record<string, string>> = Object.freeze({});

const USE_SIGNAL_TIMEOUT =
  typeof AbortSignal !== 'undefined' &&
  typeof AbortSignal.timeout === 'function' &&
  typeof (globalThis as { readonly Bun?: unknown }).Bun !== 'undefined';

const defaultFetch: FetchLike = (input, init) => globalThis.fetch(input, init);

function abortController(controller: AbortController): void {
  controller.abort();
}

export function tokenSource(provider: TokenProvider | undefined): TokenSource | undefined {
  return provider === undefined ? undefined : new TokenSource(provider);
}

export class Transport {
  readonly #config: TransportConfig;
  readonly #auth: SessionState;
  readonly #root: string;
  readonly #fetch: FetchLike;
  readonly #defaultHeaders: Readonly<Record<string, string>>;
  readonly #hasDefaultHeaders: boolean;
  readonly #headerError: SdkError | null;
  readonly #defaultAccept: boolean;
  readonly #defaultBookmark: boolean;
  readonly #defaultAuth: string | null;
  readonly #marks: Map<string, BookmarkMark>;
  readonly #affinity: AffinityState;
  #pinned: BookmarkMark | null;
  #latest: BookmarkMark | null;
  #lastBearer: string | null = null;
  #lastAuthHeader: string | null = null;

  constructor(config: TransportConfig, auth: SessionState, marks?: ReadonlyMap<string, BookmarkMark>, affinity?: AffinityState) {
    this.#config = config;
    this.#affinity = affinity ?? new AffinityState();
    this.#auth = auth;
    this.#root = trimTrailingSlashes(config.baseUrl);
    this.#fetch = config.fetch ?? defaultFetch;
    let defaultHeaders: Readonly<Record<string, string>> = EMPTY_HEADERS;
    let hasDefaultHeaders = false;
    let defaultAccept = false;
    let defaultBookmark = false;
    let defaultAuth: string | null = null;
    let headerError: SdkError | null = null;
    if (config.headers !== undefined) {
      const map: Record<string, string> = {};
      try {
        new Headers(config.headers).forEach((value, name) => {
          Object.defineProperty(map, name, { value, enumerable: true, writable: true, configurable: true });
          hasDefaultHeaders = true;
          if (name === 'accept') {
            defaultAccept = true;
          } else if (name === BOOKMARK_HEADER) {
            defaultBookmark = true;
          } else if (name === 'authorization') {
            defaultAuth = value;
          }
        });
        if (hasDefaultHeaders) {
          defaultHeaders = map;
        }
      } catch {
        headerError = invalidHeadersError(config.headers);
      }
    }
    this.#defaultHeaders = defaultHeaders;
    this.#hasDefaultHeaders = hasDefaultHeaders;
    this.#headerError = headerError;
    this.#defaultAccept = defaultAccept;
    this.#defaultBookmark = defaultBookmark;
    this.#defaultAuth = defaultAuth;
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
    return this.#call<T>(spec, JSON_MEDIA_TYPE, MODE_JSON, consumeJson);
  }

  text(spec: CallSpec): Promise<SdkResult<string>> {
    return this.#call<string>(spec, spec.accept ?? ANY_MEDIA_TYPE, MODE_TEXT, consumeText);
  }

  jsonWithHeaders<T>(method: HttpMethod, path: RequestPath, options?: JsonRequestOptions): Promise<SdkResult<JsonWithHeaders<T>>> {
    return this.#call<JsonWithHeaders<T>>({ ...options, method, path }, JSON_MEDIA_TYPE, MODE_JSON_HEADERS, consumeJsonWithHeaders);
  }

  stream(spec: CallSpec): Promise<SdkResult<OpenResponse>> {
    return this.#call(spec, spec.accept ?? ANY_MEDIA_TYPE, null, (opened) => consumeStream(opened, spec.allowStatus));
  }

  async #call<T>(spec: CallSpec, accept: string, directMode: DirectMode | null, consume: Consume<T>): Promise<SdkResult<T>> {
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
    let renewedToken: string | null = null;
    for (let attempt = 1; ; attempt++) {
      let token: string | null;
      let provided = false;
      if (renewedToken !== null) {
        token = renewedToken;
        provided = true;
      } else {
        const auth = this.#auth;
        const raw = auth.token;
        if (auth.exclusive === true) {
          if (raw === null || raw === '') {
            return fail(emptyTokenError());
          }
          token = raw;
        } else if (raw !== null) {
          if (raw !== '') {
            token = raw;
          } else if (auth.apiKey !== null && auth.apiKey !== '') {
            return fail(emptyTokenError());
          } else {
            token = null;
          }
        } else if (auth.source !== undefined) {
          const fetched = await auth.source.get();
          if (!fetched.ok) {
            return fetched;
          }
          token = fetched.data;
          provided = true;
        } else {
          token = auth.apiKey !== null && auth.apiKey !== '' ? auth.apiKey : null;
        }
      }
      if (token !== null && !isHeaderValue(token)) {
        return fail(invalidTokenError(provided));
      }
      const result = await this.#attempt(request, token, limits, external, directMode, consume);
      if (result.ok) {
        return result;
      }
      const error = result.error;
      if (error.status === 401 && provided && !request.authOverride && replayable && !refreshed) {
        refreshed = true;
        const source = this.#auth.source;
        const latest = source?.last ?? null;
        const next: SdkResult<string | null> | undefined = latest !== null && latest !== token ? ok(latest) : await source?.refresh();
        if (next !== undefined && next.ok && next.data !== null && next.data !== token) {
          renewedToken = next.data;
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

  #formatAuth(bearer: string | null): string | null {
    if (bearer === null) {
      return this.#defaultAuth;
    }
    if (bearer !== this.#lastBearer) {
      this.#lastBearer = bearer;
      this.#lastAuthHeader = `Bearer ${bearer}`;
    }
    return this.#lastAuthHeader;
  }

  #attempt<T>(
    request: PreparedRequest,
    bearer: string | null,
    limits: Limits,
    external: AbortSignal | undefined,
    directMode: DirectMode | null,
    consume: Consume<T>,
  ): Promise<SdkResult<T>> {
    const { init, headerMap, headers } = request;
    if (!request.authOverride) {
      const authorization = this.#formatAuth(bearer);
      if (headerMap !== null) {
        if (authorization === null) {
          delete headerMap['authorization'];
        } else {
          headerMap['authorization'] = authorization;
        }
      } else if (headers !== null) {
        if (authorization === null) {
          headers.delete('authorization');
        } else {
          headers.set('authorization', authorization);
        }
      }
    }
    const remaining = limits.deadline === null ? null : Math.max(1, Math.ceil(limits.deadline - Date.now()));
    const progressMs = limits.progressMs;
    if (directMode !== null && external === undefined && progressMs === null) {
      if (remaining === null) {
        return this.#sendDirect(request, null, undefined, 0, directMode);
      }
      const timeoutMs = limits.timeoutMs ?? remaining;
      if (USE_SIGNAL_TIMEOUT) {
        const signal = AbortSignal.timeout(remaining);
        init.signal = signal;
        return this.#sendDirect(request, signal, undefined, timeoutMs, directMode);
      }
      const controller = new AbortController();
      init.signal = controller.signal;
      const timer = setTimeout(abortController, remaining, controller);
      return this.#sendDirect(request, controller.signal, timer, timeoutMs, directMode);
    }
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

  async #sendDirect<T>(
    request: PreparedRequest,
    signal: AbortSignal | null,
    timer: ReturnType<typeof setTimeout> | undefined,
    timeoutMs: number,
    mode: DirectMode,
  ): Promise<SdkResult<T>> {
    try {
      let pending: Promise<Response>;
      try {
        pending = this.#fetch(request.url, request.init);
      } catch (cause) {
        return fail(callbackError('The fetch function threw', cause));
      }
      let response: Response;
      try {
        response = await pending;
      } catch (cause) {
        return fail(directFailure(signal, timeoutMs, cause));
      }
      if (!isResponse(response)) {
        return fail(callbackError('The fetch function did not resolve to a Response', undefined));
      }
      this.observeBookmark(response.headers.get(BOOKMARK_HEADER), request.scope);
      this.#affinity.observe(request.init.method, response.headers);
      let text: string;
      try {
        text = await response.text();
      } catch (cause) {
        return fail(directFailure(signal, timeoutMs, cause));
      }
      if (!response.ok) {
        return fail(httpError(response, text));
      }
      if (mode === MODE_TEXT) {
        return ok(text as T);
      }
      const parsed = parseJson(text, response.status);
      if (!parsed.ok) {
        return parsed;
      }
      return mode === MODE_JSON_HEADERS
        ? ok({ data: parsed.data, headers: response.headers, status: response.status } as T)
        : (parsed as SdkResult<T>);
    } finally {
      if (timer !== undefined) {
        clearTimeout(timer);
      }
    }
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
      const customHeaders = spec.options?.headers;
      const scope = bookmarkScope(path);
      const bookmark =
        this.#config.forwardBookmarks !== false && !this.#defaultBookmark
          ? newerMark(this.#marks.get(scope), this.#pinned)
          : null;
      const affinity = this.#affinity.value;
      let headerMap: Record<string, string> | null = null;
      let headers: Headers | null = null;
      let authOverride = false;
      if (customHeaders === undefined) {
        headerMap = this.#hasDefaultHeaders ? { ...this.#defaultHeaders } : {};
        if (spec.accept !== undefined) {
          headerMap['accept'] = spec.accept;
        } else if (!this.#defaultAccept) {
          headerMap['accept'] = accept;
        }
        if (bookmark !== null) {
          headerMap[BOOKMARK_HEADER] = bookmark.raw;
        }
        if (affinity !== null) {
          headerMap[AFFINITY_HEADER] = affinity;
        }
      } else {
        const built = new Headers();
        if (this.#hasDefaultHeaders) {
          for (const name in this.#defaultHeaders) {
            built.set(name, this.#defaultHeaders[name] as string);
          }
        }
        if (!this.#defaultAccept) {
          built.set('accept', accept);
        }
        if (bookmark !== null) {
          built.set(BOOKMARK_HEADER, bookmark.raw);
        }
        if (affinity !== null) {
          built.set(AFFINITY_HEADER, affinity);
        }
        let parsed: Headers;
        try {
          parsed = new Headers(customHeaders);
        } catch {
          return fail(invalidHeadersError(customHeaders));
        }
        parsed.forEach((value, key) => {
          built.set(key, value);
          authOverride ||= key === 'authorization';
        });
        if (spec.accept !== undefined) {
          built.set('accept', spec.accept);
        }
        headers = built;
      }
      const init: RequestInit & { duplex?: 'half' } = {
        method: spec.method,
        headers: headerMap ?? (headers as Headers),
      };
      if (this.#config.credentials !== undefined) {
        init.credentials = this.#config.credentials;
      }
      let stream: ReadableStream<Uint8Array> | null = null;
      if (spec.json !== undefined) {
        init.body = JSON.stringify(spec.json);
        if (headerMap !== null) {
          headerMap['content-type'] = JSON_MEDIA_TYPE;
        } else if (headers !== null) {
          headers.set('content-type', JSON_MEDIA_TYPE);
        }
      } else if (spec.body !== undefined) {
        const contentType = spec.contentType ?? inferContentType(spec.body);
        if (headerMap !== null) {
          headerMap['content-type'] = contentType;
        } else if (headers !== null) {
          headers.set('content-type', contentType);
        }
        if (isReadableStream(spec.body)) {
          stream = spec.body;
          init.duplex = 'half';
        }
        init.body = spec.body as BodyInit;
      }
      const buffered = spec.json === undefined && spec.body !== undefined && stream === null;
      const url = spec.query === undefined ? `${this.#root}${path}` : appendQuery(`${this.#root}${path}`, spec.query);
      return ok({ url, init, headerMap, headers, stream, buffered, authOverride, scope });
    } catch (cause) {
      return fail(createSdkError('invalid', 'invalid_request', `Failed to prepare request: ${describe(cause)}`, null, cause));
    }
  }
}

const MAX_TIMER_MS = 2_147_483_647;

function resolveTimeout(requested: number | null | undefined, configured: number | null | undefined): number | null {
  const value = requested !== undefined ? requested : configured === undefined ? DEFAULT_TIMEOUT_MS : configured;
  if (value === null || !Number.isFinite(value) || value <= 0 || value > MAX_TIMER_MS) {
    return null;
  }
  return value;
}

function directFailure(signal: AbortSignal | null, timeoutMs: number, cause: unknown): SdkError {
  return signal !== null && signal.aborted ? timeoutError(timeoutMs, cause) : networkError(cause);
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

async function consumeJson<T>(opened: OpenedResponse): Promise<SdkResult<T>> {
  const text = await readAll(opened);
  if (!text.ok) {
    return text;
  }
  const response = opened.response;
  return response.ok ? parseJson<T>(text.data, response.status) : fail(httpError(response, text.data));
}

async function consumeText(opened: OpenedResponse): Promise<SdkResult<string>> {
  const text = await readAll(opened);
  if (!text.ok) {
    return text;
  }
  return opened.response.ok ? text : fail(httpError(opened.response, text.data));
}

async function consumeJsonWithHeaders<T>(opened: OpenedResponse): Promise<SdkResult<JsonWithHeaders<T>>> {
  const parsed = await consumeJson<T>(opened);
  return parsed.ok ? ok({ data: parsed.data, headers: opened.response.headers, status: opened.response.status }) : parsed;
}

async function consumeStream(opened: OpenedResponse, allowStatus: readonly number[] | undefined): Promise<SdkResult<OpenResponse>> {
  const response = opened.response;
  if (response.ok || allowStatus?.includes(response.status) === true) {
    opened.stopTimer();
    return ok(opened);
  }
  const text = await readAll(opened);
  return text.ok ? fail(httpError(response, text.data)) : text;
}
