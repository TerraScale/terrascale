import { AFFINITY_HEADER, AffinityState } from './affinity.js';
import { bookmarkScope, newerMark, toMark, type BookmarkMark } from './bookmark.js';
import { abortedError, callbackError, consumeJson, consumeJsonWithHeaders, consumeStream, consumeText, describe, directFailure, emptyTokenError, httpError, inferContentType, invalidHeadersError, invalidTokenError, isHeaderValue, isResponse, networkError, parseJson, resolveTimeout, stalledError, timeoutError, type JsonWithHeaders, type OpenedResponse, type OpenResponse } from './http-errors.js';
import { appendQuery, trimTrailingSlashes, type RequestPath } from './http-path.js';
import { InFlightReads } from './in-flight-reads.js';
import { Stall, watchResponse, watchUpload } from './progress.js';
import { eligibleReadProjectKey, isInferredProjectPath, READ_TOKEN_HEADER, ReadTokenCache, resolveFilesBaseUrl } from './read-token.js';
import { databaseRouteKey, isPinFallbackError, RegionHintCache, REGIONS_HEADER } from './region-hint.js';
import { createSdkError, fail, ok, withRetryInfo, type SdkError, type SdkResult } from './result.js';
import { judge, pause, resolveAttempts, retryDelay } from './retry.js';
import type { CallSpec, JsonRequestOptions, PreparedRequest } from './request-types.js';
import { TokenSource, type TokenProvider } from './token.js';

export { isNewerBookmark, parseBookmark, type ParsedBookmark } from './bookmark.js';
export { describe, isRecord, REQUEST_ID_HEADER, unwrapItems, unwrapItemsOrArray, type JsonWithHeaders, type OpenResponse } from './http-errors.js';
export { appendSegment, appendStatic, buildUrl, isValidPath, joinPath, keyPath, pathOf, projectArgs, scopedPath } from './http-path.js';
export type { InvalidPath, QueryParams, RequestPath } from './http-path.js';
export { READ_TOKEN_HEADER } from './read-token.js';
export type { CallSpec, JsonRequestOptions } from './request-types.js';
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
  readonly filesBaseUrl?: string | null | undefined;
  readonly regionUrls?: Readonly<Record<string, string>> | undefined;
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
  static #nextSessionRevision = 0;
  sessionRevision = ++Transport.#nextSessionRevision;
  readonly #config: TransportConfig;
  readonly #auth: SessionState;
  readonly #root: string;
  readonly #filesRoot: string;
  readonly #fetch: FetchLike;
  readonly #defaultHeaders: Readonly<Record<string, string>>;
  readonly #hasDefaultHeaders: boolean;
  readonly #headerError: SdkError | null;
  readonly #defaultAccept: boolean;
  readonly #defaultBookmark: boolean;
  readonly #defaultAuth: string | null;
  readonly #marks: Map<string, BookmarkMark>;
  readonly #affinity: AffinityState;
  readonly #reads = new InFlightReads();
  #readTokens: ReadTokenCache;
  readonly #regionHints: RegionHintCache;
  #pinned: BookmarkMark | null;
  #latest: BookmarkMark | null;
  #lastBearer: string | null = null;
  #lastAuthHeader: string | null = null;
  #authEpoch = 0;

  constructor(
    config: TransportConfig,
    auth: SessionState,
    marks?: ReadonlyMap<string, BookmarkMark>,
    affinity?: AffinityState,
    readTokens?: ReadTokenCache,
    regionHints?: RegionHintCache,
  ) {
    this.#config = config;
    this.#affinity = affinity ?? new AffinityState();
    this.#readTokens = readTokens ?? new ReadTokenCache();
    this.#regionHints = regionHints ?? new RegionHintCache(config.baseUrl, config.regionUrls);
    this.#auth = auth;
    this.#root = trimTrailingSlashes(config.baseUrl);
    this.#filesRoot = resolveFilesBaseUrl(config.baseUrl, config.filesBaseUrl);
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

  get filesBaseUrl(): string {
    return this.#filesRoot;
  }

  get token(): string | null { return this.#auth.token; }
  get refreshable(): boolean { return this.#auth.exclusive !== true && this.#auth.token === null && this.#auth.source !== undefined; }

  setToken(token: string | null): void {
    if (token !== this.#auth.token) {
      this.sessionRevision = ++Transport.#nextSessionRevision;
      this.#readTokens = new ReadTokenCache();
    } else {
      this.#readTokens.clear();
    }
    this.#authEpoch++;
    this.#auth.token = token;
  }

  async refreshToken(): Promise<boolean> {
    const source = this.refreshable ? this.#auth.source : undefined;
    if (source === undefined) {
      return false;
    }
    const previous = source.last;
    const refreshed = await source.refresh();
    const changed = refreshed.ok && refreshed.data !== null && refreshed.data !== previous;
    if (changed) {
      this.#authEpoch++;
      this.#readTokens.clear();
    }
    return changed;
  }

  withToken(token: string | null): Transport {
    return new Transport(this.#config, { token, apiKey: null, bookmark: this.#auth.bookmark, exclusive: true }, this.#marks, this.#affinity.fork(), new ReadTokenCache(), this.#regionHints);
  }

  withHeaders(headers: HeadersInit): Transport {
    let merged: HeadersInit;
    let hasAuthHeader = false;
    try {
      const combined = new Headers(this.#config.headers);
      new Headers(headers).forEach((value, key) => {
        combined.set(key, value);
        hasAuthHeader ||= key === 'authorization';
      });
      merged = combined;
    } catch {
      merged = headers;
      hasAuthHeader = true;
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
      hasAuthHeader ? new ReadTokenCache() : this.#readTokens,
      this.#regionHints,
    );
  }

  json<T>(spec: CallSpec): Promise<SdkResult<T>> {
    return this.#call<T>(spec, JSON_MEDIA_TYPE, MODE_JSON, consumeJson);
  }

  noContent(spec: CallSpec): Promise<SdkResult<void>> {
    return this.#call<void>(spec, JSON_MEDIA_TYPE, null, async (opened) => {
      const result = await consumeText(opened);
      if (!result.ok) {
        return result;
      }
      const status = opened.response.status;
      return status === 204 ? ok(undefined) : fail(createSdkError('parse', 'parse_error', 'Expected HTTP 204 No Content.', status));
    });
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
    if (directMode === MODE_JSON && request.readProjectKey !== null && this.#auth.apiKey && this.#auth.token === null &&
        !this.#auth.source && spec.options === undefined && spec.accept === undefined && this.#defaultAuth === null) {
      return this.#reads.join(request.revision, request.url, () => this.#sendPrepared(spec, request, directMode, consume));
    }
    if (spec.method !== 'GET' && spec.method !== 'HEAD') this.#reads.clear();
    return this.#sendPrepared(spec, request, directMode, consume);
  }

  async #sendPrepared<T>(spec: CallSpec, request: PreparedRequest, directMode: DirectMode | null, consume: Consume<T>): Promise<SdkResult<T>> {
    const external = spec.options?.signal;
    const replayable = request.stream === null;
    const idempotent = spec.idempotent ?? (spec.method === 'GET' || spec.method === 'HEAD');
    const maxAttempts = replayable ? resolveAttempts(spec.options?.maxAttempts, this.#config.maxAttempts) : 1;
    const limits = this.#limits(spec);
    let refreshed = false;
    let edgeTokenFailed = false;
    let pinFallback = false;
    let renewedToken: string | null = null;
    for (let attempt = 1; ; attempt++) {
      const pinnedOrigin = !pinFallback && request.dbKey !== null ? this.#regionHints.get(request.dbKey) : null;
      request.url = `${pinnedOrigin ?? request.defaultRoot}${request.pathWithQuery}`;
      let token: string | null = null;
      let provided = false;
      let usedEdgeToken: string | null = null;
      const authEpoch = this.#authEpoch;
      const auth = this.#auth;
      const emptyTokenOverride = auth.token === '' && (auth.exclusive === true || (auth.apiKey !== null && auth.apiKey !== ''));
      if (
        !edgeTokenFailed &&
        !emptyTokenOverride &&
        renewedToken === null &&
        request.readProjectKey !== null &&
        auth.exclusive !== true
      ) {
        const cached = this.#readTokens.get(request.readProjectKey);
        if (cached !== null) {
          token = usedEdgeToken = cached.token;
          if (request.inferredProject) {
            request.url = `${pinnedOrigin ?? request.defaultRoot}/projects/${encodeURIComponent(cached.projectId)}${request.pathWithQuery}`;
          }
        }
      }
      if (usedEdgeToken === null) {
        if (renewedToken !== null) {
          token = renewedToken;
          provided = true;
        } else {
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
      }
      if (token !== null && !isHeaderValue(token)) {
        return fail(invalidTokenError(provided));
      }
      if (limits.deadline !== null && Date.now() >= limits.deadline) {
        return fail(withRetryInfo(timeoutError(limits.timeoutMs ?? 0, undefined), true, false));
      }
      const result = await this.#attempt(request, token, authEpoch, limits, external, directMode, consume);
      if (result.ok) {
        return result;
      }
      const error = result.error;
      if (pinnedOrigin !== null && request.dbKey !== null && isPinFallbackError(error)) {
        this.#regionHints.evict(request.dbKey, pinnedOrigin);
        pinFallback = true;
      }
      if (error.kind === 'http' && error.status === 401 && usedEdgeToken !== null && request.readProjectKey !== null && replayable) {
        this.#readTokens.evict(request.readProjectKey, usedEdgeToken);
        edgeTokenFailed = true;
        attempt--;
        continue;
      }
      if (error.kind === 'http' && error.status === 401 && provided && !request.authOverride && replayable && !refreshed) {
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
      const fallback = pinnedOrigin !== null && pinFallback;
      const verdict = judge(error, idempotent, fallback);
      const annotated = fail(withRetryInfo(error, verdict.retry, verdict.outcomeUnknown));
      if (!verdict.retry || attempt >= maxAttempts) {
        return annotated;
      }
      const delay = fallback && error.retryAfterSeconds === undefined ? 0 : retryDelay(error, attempt);
      if (delay === null || (limits.deadline !== null && Date.now() + delay >= limits.deadline)) {
        return annotated;
      }
      if (delay > 0 && !(await pause(delay, external))) {
        return fail(abortedError(external?.reason));
      }
    }
  }

  #limits(spec: CallSpec): Limits {
    const requested = spec.options?.timeoutMs;
    if (spec.transfer === true) {
      const timeoutMs = requested === undefined ? null : resolveTimeout(requested, null, DEFAULT_TIMEOUT_MS);
      const progress = spec.options?.progressTimeoutMs;
      const configured = this.#config.progressTimeoutMs;
      const progressMs = resolveTimeout(
        progress !== undefined ? progress : configured === undefined ? DEFAULT_PROGRESS_TIMEOUT_MS : configured,
        null,
        DEFAULT_TIMEOUT_MS,
      );
      return { deadline: timeoutMs === null ? null : Date.now() + timeoutMs, timeoutMs, progressMs };
    }
    const timeoutMs = resolveTimeout(requested, this.#config.timeoutMs, DEFAULT_TIMEOUT_MS);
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
    authEpoch: number,
    limits: Limits,
    external: AbortSignal | undefined,
    directMode: DirectMode | null,
    consume: Consume<T>,
  ): Promise<SdkResult<T>> {
    if (external?.aborted === true || request.revision !== this.sessionRevision) {
      return Promise.resolve(fail(abortedError(external?.reason)));
    }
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
        return this.#sendDirect(request, authEpoch, null, undefined, 0, directMode);
      }
      const timeoutMs = limits.timeoutMs ?? remaining;
      if (USE_SIGNAL_TIMEOUT) {
        const signal = AbortSignal.timeout(remaining);
        init.signal = signal;
        return this.#sendDirect(request, authEpoch, signal, undefined, timeoutMs, directMode);
      }
      const controller = new AbortController();
      init.signal = controller.signal;
      const timer = setTimeout(abortController, remaining, controller);
      return this.#sendDirect(request, authEpoch, controller.signal, timer, timeoutMs, directMode);
    }
    if (remaining === null && progressMs === null) {
      if (external === undefined) {
        return this.#send(request, authEpoch, networkError, NOOP, NOOP, null, consume);
      }
      init.signal = external;
      const classifyExternal = (cause: unknown): SdkError => (external.aborted ? abortedError(external.reason ?? cause) : networkError(cause));
      return this.#send(request, authEpoch, classifyExternal, NOOP, NOOP, null, consume);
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
    return this.#send(request, authEpoch, classify, release, stopTimer, stall, consume);
  }

  async #sendDirect<T>(
    request: PreparedRequest,
    authEpoch: number,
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
      this.#observeResponse(request, response, authEpoch);
      let text: string;
      try {
        text = await response.text();
      } catch (cause) {
        return fail({ ...directFailure(signal, timeoutMs, cause), status: response.status });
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
    authEpoch: number,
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
    this.#observeResponse(request, response, authEpoch);
    return consume({ response: stall === null ? response : watchResponse(response, stall), classify, release, stopTimer });
  }

  #observeResponse(request: PreparedRequest, response: Response, authEpoch: number): void {
    if (request.revision !== this.sessionRevision) {
      return;
    }
    if (request.init.method !== 'GET' && request.init.method !== 'HEAD') this.#reads.clear();
    this.observeBookmark(response.headers.get(BOOKMARK_HEADER), request.scope);
    this.#affinity.observe(request.init.method, response.headers);
    if (request.dbKey !== null && response.status < 500) {
      this.#regionHints.observe(request.dbKey, response.headers.get(REGIONS_HEADER));
    }
    if (response.ok && !request.authOverride && this.#auth.exclusive !== true && this.#authEpoch === authEpoch) {
      this.#readTokens.observe(response.headers.get(READ_TOKEN_HEADER), request.inferredProject);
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
      let hasBookmark = bookmark !== null || this.#defaultBookmark;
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
          hasBookmark ||= key === BOOKMARK_HEADER && value !== '';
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
        if (typeof ReadableStream !== 'undefined' && spec.body instanceof ReadableStream) {
          stream = spec.body;
          init.duplex = 'half';
        }
        init.body = spec.body as BodyInit;
      }
      const buffered = spec.json === undefined && spec.body !== undefined && stream === null;
      const defaultRoot = spec.files === true ? this.#filesRoot : this.#root;
      const pathWithQuery = spec.query === undefined ? path : appendQuery(path, spec.query);
      const dbKey = spec.files === true ? null : databaseRouteKey(path);
      const url = `${defaultRoot}${pathWithQuery}`;
      const readProjectKey = !hasBookmark && !authOverride && this.#auth.exclusive !== true ? eligibleReadProjectKey(spec.method, path) : null;
      const inferredProject = isInferredProjectPath(path);
      return ok({ url, revision: this.sessionRevision, defaultRoot, pathWithQuery, dbKey, init, headerMap, headers, stream, buffered, authOverride, scope, readProjectKey, inferredProject });
    } catch (cause) {
      return fail(createSdkError('invalid', 'invalid_request', `Failed to prepare request: ${describe(cause)}`, null, cause));
    }
  }
}
