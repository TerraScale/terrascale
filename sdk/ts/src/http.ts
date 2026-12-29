import { AffinityState } from './affinity.js';
import { type BookmarkStatus, activeMark, bookmarkScope, newerMark, resolveBookmarkTtlMs, toMark, type BookmarkMark } from './bookmark.js';
import { CF_CACHE_STATUS_HEADER, ReadDiagnostics, type ReadDiagnosticsOptions, type ReadDiagnosticsSnapshot } from './diagnostics.js';
import { abortedError, originHost, consumeJson, consumeJsonWithHeaders, consumeStream, consumeText, resolveTimeout, timeoutError, type JsonWithHeaders, type OpenResponse } from './http-errors.js';
import { trimTrailingSlashes, type RequestPath } from './http-path.js';
import { prepareRequest, setRequestHeader, type PrepareContext } from './http-prepare.js';
import { applyReadToken, executeAttempt, MODE_JSON, MODE_JSON_HEADERS, MODE_TEXT, parseDefaultHeaders, resolveAttemptAuthSync, resolveRequestLimits, runFastPostJson, validateProvidedToken, type Consume, type DirectMode, type ResolvedAttemptAuth } from './http-send.js';
import { InFlightReads } from './in-flight-reads.js';
import { createReadBatcher, type ReadBatcher, type ReadBatchingOptions } from './read-batch.js';
import { isCoalesceSafeOptions, finalizeReadCacheSuccess, resolveTransportCacheScope, type CacheWriteContext, type ResolvedCacheScope } from './read-cache-transport.js';
import { createReadCache, isReadOnlyPostPath, type ReadCache, type ReadCacheEntryMeta, type ReadCacheMode, type ReadCacheOptions } from './read-cache.js';
import { READ_TOKEN_HEADER, ReadTokenCache, resolveFilesBaseUrl } from './read-token.js';
import { isPinFallbackError, RegionHintCache, REGIONS_HEADER, databaseRouteKey } from './region-hint.js';
import type { CallSpec, JsonRequestOptions, PreparedRequest, RevalidationContext } from './request-types.js';
import { createSdkError, fail, ok, withRetryInfo, type SdkError, type SdkResult } from './result.js';
import { isSocketReset, judge, pause, resolveAttempts, retryDelay } from './retry.js';
import { TokenSource, type TokenProvider } from './token.js';

export { isNewerBookmark, parseBookmark, type BookmarkStatus, type ParsedBookmark } from './bookmark.js';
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
  readonly cache?: ReadCacheMode;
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
  readonly recoverTransactions?: boolean | undefined;
  readonly maxAttempts?: number | undefined;
  readonly forwardBookmarks?: boolean | undefined;
  readonly bookmarkTtlMs?: number | undefined;
  readonly readBatching?: boolean | ReadBatchingOptions | undefined;
  readonly readCache?: boolean | ReadCacheOptions | undefined;
  readonly diagnostics?: ReadDiagnosticsOptions | undefined;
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

const ANY_MEDIA_TYPE = ['*', '*'].join('/');
const JSON_MEDIA_TYPE = 'application/json';
const PERF = globalThis.performance;
const defaultFetch: FetchLike = (input, init) => globalThis.fetch(input, init);
const isAborted = (signal: AbortSignal | undefined): boolean => signal?.aborted === true;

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
  readonly #defaultIfNoneMatch: boolean;
  readonly #defaultAuth: string | null;
  readonly #bookmarkTtlMs: number;
  readonly #marks: Map<string, BookmarkMark>;
  readonly #affinity: AffinityState;
  readonly #reads = new InFlightReads();
  readonly #diagnostics: ReadDiagnostics;
  readonly #readCache: ReadCache | null;
  readonly #batcher: ReadBatcher | null;
  #readTokens: ReadTokenCache;
  readonly #regionHints: RegionHintCache;
  #pinned: BookmarkMark | null;
  #latest: BookmarkMark | null;
  #lastScope: string | null = null;
  #lastScopeMark: BookmarkMark | null = null;
  #lastBearer: string | null = null;
  #lastAuthHeader: string | null = null;
  #authEpoch = 0;
  #writeGeneration = 0;
  #pendingWrites = 0;
  #lastAuthScopeHash: string | null = null;
  readonly #fastAuth = (bearer: string | null): string | null => this.#formatAuth(bearer);
  readonly #prepareCtx: { -readonly [K in keyof PrepareContext]: PrepareContext[K] };
  readonly #observe = (request: PreparedRequest, response: Response, authEpoch: number): void => {
    this.#observeResponse(request, response, authEpoch);
  };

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
    this.#diagnostics = new ReadDiagnostics(config.diagnostics);
    this.#readCache = createReadCache(config.readCache, this.#diagnostics);
    this.#batcher = createReadBatcher(config.readBatching, this.#diagnostics);
    const parsedHeaders = parseDefaultHeaders(config.headers, BOOKMARK_HEADER);
    this.#defaultHeaders = parsedHeaders.defaultHeaders;
    this.#hasDefaultHeaders = parsedHeaders.hasDefaultHeaders;
    this.#headerError = parsedHeaders.headerError;
    this.#defaultAccept = parsedHeaders.defaultAccept;
    this.#defaultBookmark = parsedHeaders.defaultBookmark;
    this.#defaultIfNoneMatch = parsedHeaders.defaultIfNoneMatch;
    this.#defaultAuth = parsedHeaders.defaultAuth;
    this.#bookmarkTtlMs = resolveBookmarkTtlMs(config.bookmarkTtlMs);
    this.#marks = new Map(marks);
    this.#pinned = toMark(auth.bookmark);
    auth.bookmark = this.#pinned?.raw ?? null;
    let latest = this.#pinned;
    for (const [scopeKey, mark] of this.#marks) {
      latest = newerMark(latest, mark);
      this.#lastScope = scopeKey;
      this.#lastScopeMark = mark;
    }
    this.#latest = latest;
    this.#prepareCtx = {
      sessionRevision: this.sessionRevision,
      root: this.#root,
      filesRoot: this.#filesRoot,
      defaultHeaders: this.#defaultHeaders,
      hasDefaultHeaders: this.#hasDefaultHeaders,
      headerError: this.#headerError,
      defaultAccept: this.#defaultAccept,
      defaultBookmark: this.#defaultBookmark,
      defaultIfNoneMatch: this.#defaultIfNoneMatch,
      forwardBookmarks: this.#config.forwardBookmarks !== false,
      credentials: this.#config.credentials,
      exclusiveAuth: this.#auth.exclusive === true,
      marks: this.#marks,
      pinned: this.#pinned,
      affinity: this.#affinity.value,
      bookmarkHeader: BOOKMARK_HEADER,
      hasMarks: this.#marks.size > 0,
      lastScope: this.#lastScope,
      lastScopeMark: this.#lastScopeMark,
    };
  }

  transactionLimits(options?: RequestOptions): { deadline: number | null; attempts: number } | null {
    if (!this.#config.recoverTransactions || !this.#auth.apiKey || this.#auth.token !== null || this.#auth.source || this.#auth.exclusive) {
      return null;
    }
    const { deadline } = resolveRequestLimits(
      { method: 'POST', path: '/transactions', options },
      this.#config.timeoutMs, undefined, DEFAULT_TIMEOUT_MS, DEFAULT_PROGRESS_TIMEOUT_MS,
    );
    return { deadline, attempts: resolveAttempts(options?.maxAttempts, this.#config.maxAttempts) };
  }

  bookmarkStatus: BookmarkStatus | null = null;
  get bookmark(): string | null { return this.#latest?.raw ?? null; }
  get authEpoch(): number { return this.#authEpoch; }
  get writeGeneration(): number { return this.#writeGeneration; }
  get readBatcher(): ReadBatcher | null { return this.#batcher; }
  get hasReadCache(): boolean { return this.#readCache !== null; }
  getReadDiagnostics(): ReadDiagnosticsSnapshot { return this.#diagnostics.snapshot(); }
  resetReadDiagnostics(): void { this.#diagnostics.reset(); }
  flushReadBatches(): void { this.#batcher?.flushAll(); }

  activeBookmarkFor(path: string): string | null {
    if (this.#defaultBookmark) return this.#defaultHeaders[BOOKMARK_HEADER] ?? '';
    if (this.#config.forwardBookmarks === false) return null;
    if (this.#marks.size === 0) return this.#pinned?.raw ?? null;
    const scope = bookmarkScope(path);
    const scoped = scope === this.#lastScope ? this.#lastScopeMark : this.#marks.get(scope) ?? null;
    const active = activeMark(scoped, Date.now());
    if (scoped !== null && active === null) {
      this.#marks.delete(scope);
      if (scope === this.#lastScope) { this.#lastScope = null; this.#lastScopeMark = null; }
    }
    return newerMark(active, this.#pinned)?.raw ?? null;
  }

  async clearReadCache(): Promise<void> {
    if (this.#readCache === null) {
      return;
    }
    this.#writeGeneration++;
    const scope = await this.#resolveCacheScope(undefined);
    if (scope !== null) {
      await this.#readCache.purgeScope(scope.scopeHash, 'manual');
    } else if (this.#lastAuthScopeHash !== null) {
      await this.#readCache.purgeScope(this.#lastAuthScopeHash, 'manual');
    }
  }

  async tryLookupCachedRead<T>(
    routeKey: string,
    path: string,
    cacheMode: ReadCacheMode,
  ): Promise<{ readonly data: T; readonly stale: boolean } | null> {
    if (this.#pendingWrites > 0 || this.#readCache === null || cacheMode !== 'default' || this.activeBookmarkFor(path) !== null || this.#defaultIfNoneMatch) {
      return null;
    }
    const generation = this.#writeGeneration;
    const scope = await this.#resolveCacheScope(undefined);
    if (scope === null || generation !== this.#writeGeneration) {
      return null;
    }
    const lookup = await this.#readCache.lookup<T>(scope.scopeHash, routeKey, cacheMode);
    if (lookup.state !== 'hit' || generation !== this.#writeGeneration) {
      return null;
    }
    this.#diagnostics.recordCacheHit(routeKey, lookup.stale, lookup.sizeBytes);
    if (lookup.stale) {
      this.#scheduleBackgroundRevalidation(routeKey, scope, lookup.etag, lookup.data, lookup.sizeBytes);
    }
    return { data: lookup.data, stale: lookup.stale };
  }

  async storeDecomposedDocument(routeKey: string, data: unknown, meta: ReadCacheEntryMeta): Promise<void> {
    const rev = meta.sessionRevision ?? this.sessionRevision;
    if (this.#readCache !== null && meta.cacheable && this.#writeGeneration === meta.writeGeneration && this.sessionRevision === rev) {
      await this.#readCache.storeDecomposedDocument(meta.scopeHash, routeKey, data, meta, undefined, () => this.#writeGeneration !== meta.writeGeneration || this.sessionRevision !== rev);
    }
  }

  async storeDecomposedDocuments(entries: readonly { readonly routeKey: string; readonly data: unknown }[], meta: ReadCacheEntryMeta): Promise<void> {
    const rev = meta.sessionRevision ?? this.sessionRevision;
    if (this.#readCache !== null && meta.cacheable && entries.length > 0 && this.#writeGeneration === meta.writeGeneration && this.sessionRevision === rev) {
      await this.#readCache.storeDecomposedDocuments(meta.scopeHash, entries, meta, undefined, () => this.#writeGeneration !== meta.writeGeneration || this.sessionRevision !== rev);
    }
  }

  async deleteCachedRoute(routeKey: string): Promise<void> {
    if (this.#readCache === null) {
      return;
    }
    const scope = await this.#resolveCacheScope(undefined);
    if (scope !== null) {
      await this.#readCache.deleteRoute(scope.scopeHash, routeKey);
    }
  }

  setBookmark(bookmark: string | null): void {
    this.#batcher?.flushAll();
    const mark = toMark(bookmark);
    this.#pinned = mark;
    this.#latest = mark;
    this.#auth.bookmark = mark?.raw ?? null;
    if (mark === null) { this.#marks.clear(); this.#lastScope = null; this.#lastScopeMark = null; }
  }

  observeBookmark(raw: string | null, scope: string): void {
    if (raw === null) return;
    const now = Date.now();
    const expiresAt = this.#bookmarkTtlMs > 0 ? now + this.#bookmarkTtlMs : undefined;
    const currentRaw = scope === this.#lastScope ? this.#lastScopeMark : this.#marks.get(scope) ?? null;
    const current = activeMark(currentRaw, now);
    if (raw === current?.raw) {
      if (expiresAt !== undefined) {
        const refreshed = { raw: current.raw, parsed: current.parsed, expiresAt };
        this.#marks.set(scope, refreshed);
        this.#lastScope = scope;
        this.#lastScopeMark = refreshed;
      }
      return;
    }
    const mark = toMark(raw, expiresAt);
    if (mark !== null && newerMark(current, mark) === mark) {
      this.#marks.set(scope, mark);
      this.#lastScope = scope;
      this.#lastScopeMark = mark;
      this.#latest = newerMark(this.#latest, mark);
    }
  }

  get baseUrl(): string { return this.#config.baseUrl; }
  get filesBaseUrl(): string { return this.#filesRoot; }
  get token(): string | null { return this.#auth.token; }
  get refreshable(): boolean { return this.#auth.exclusive !== true && this.#auth.token === null && this.#auth.source !== undefined; }
  async authorization(): Promise<SdkResult<string | null>> {
    const { token, apiKey, source } = this.#auth;
    if (token === null && source !== undefined) { const fetched = await source.get(); return fetched.ok ? ok(this.#formatAuth(fetched.data)) : fetched; }
    return ok(this.#formatAuth(token || (token === null && apiKey ? apiKey : null)));
  }
  setToken(token: string | null): void {
    this.#batcher?.flushAll();
    const previousToken = this.#auth.token; const previousScope = this.#lastAuthScopeHash;
    if (token !== previousToken) {
      this.#writeGeneration++;
      this.#reads.clear();
      this.sessionRevision = ++Transport.#nextSessionRevision;
      this.#readTokens = new ReadTokenCache();
      if (this.#readCache !== null && previousToken !== null && previousToken !== '' && previousScope !== null && token === null) {
        void this.#readCache.purgeScope(previousScope, 'logout');
      }
      this.#lastAuthScopeHash = null;
    } else {
      this.#readTokens.clear();
    }
    this.#authEpoch++;
    this.#auth.token = token;
  }

  async refreshToken(): Promise<boolean> {
    this.#batcher?.flushAll();
    const source = this.refreshable ? this.#auth.source : undefined;
    if (source === undefined) {
      return false;
    }
    const previous = source.last;
    const refreshed = await source.refresh();
    const changed = refreshed.ok && refreshed.data !== null && refreshed.data !== previous;
    if (changed) {
      this.#writeGeneration++;
      this.#reads.clear();
      this.#authEpoch++;
      this.#readTokens.clear();
      this.#lastAuthScopeHash = null;
    }
    return changed;
  }

  withToken(token: string | null): Transport {
    return new Transport(
      this.#config,
      { token, apiKey: null, bookmark: this.#auth.bookmark, exclusive: true },
      this.#marks,
      this.#affinity.fork(),
      new ReadTokenCache(),
      this.#regionHints,
    );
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

  json<T>(spec: CallSpec): Promise<SdkResult<T>> { return this.#call<T>(spec, JSON_MEDIA_TYPE, MODE_JSON, consumeJson); }
  noContent(spec: CallSpec): Promise<SdkResult<void>> {
    return this.#call<void>(spec, JSON_MEDIA_TYPE, null, async (opened) => {
      const r = await consumeText(opened);
      return !r.ok ? r : opened.response.status === 204 ? ok(undefined) : fail(createSdkError('parse', 'parse_error', 'Expected HTTP 204 No Content.', opened.response.status));
    });
  }
  text(spec: CallSpec): Promise<SdkResult<string>> { return this.#call<string>(spec, spec.accept ?? ANY_MEDIA_TYPE, MODE_TEXT, consumeText); }
  jsonWithHeaders<T>(method: HttpMethod, path: RequestPath, options?: JsonRequestOptions): Promise<SdkResult<JsonWithHeaders<T>>> { return this.#call<JsonWithHeaders<T>>({ ...options, method, path }, JSON_MEDIA_TYPE, MODE_JSON_HEADERS, consumeJsonWithHeaders); }
  stream(spec: CallSpec): Promise<SdkResult<OpenResponse>> { return this.#call(spec, spec.accept ?? ANY_MEDIA_TYPE, null, (opened) => consumeStream(opened, spec.allowStatus)); }
  fastPostJson<T>(path: RequestPath, body: string, idempotent: boolean, options?: RequestOptions): Promise<SdkResult<T>> {
    if (typeof path !== 'string') return Promise.resolve(fail(path.invalid));
    if (this.#headerError !== null || this.#hasDefaultHeaders || options?.headers !== undefined || this.#config.credentials !== undefined) {
      return this.json<T>({ method: 'POST', path, body, contentType: JSON_MEDIA_TYPE, idempotent, options });
    }
    if (isAborted(options?.signal)) return Promise.resolve(fail(abortedError(options?.signal?.reason)));
    return runFastPostJson<T>({
      fetchFn: this.#fetch, root: this.#root, auth: this.#auth, formatAuth: this.#fastAuth,
      regionHints: this.#regionHints, dbKey: this.#regionHints.canPin ? databaseRouteKey(path) : null, path, body, idempotent,
      maxAttempts: resolveAttempts(options?.maxAttempts, this.#config.maxAttempts),
      timeoutMs: resolveTimeout(options?.timeoutMs, this.#config.timeoutMs, DEFAULT_TIMEOUT_MS), signal: options?.signal,
    });
  }

  async #call<T>(spec: CallSpec, accept: string, directMode: DirectMode | null, consume: Consume<T>): Promise<SdkResult<T>> {
    const external = spec.options?.signal;
    if (isAborted(external)) {
      return fail(abortedError(external?.reason));
    }
    const prepared = this.#prepare(spec, accept);
    if (!prepared.ok) {
      return prepared;
    }
    const request = prepared.data;
    const isMutation =
      spec.method !== 'GET' &&
      spec.method !== 'HEAD' &&
      !(spec.method === 'POST' && isReadOnlyPostPath(request.pathWithQuery));

    if (isMutation) {
      this.#batcher?.flushAll();
      this.#writeGeneration++;
      this.#reads.clear();
      this.#pendingWrites++;
      try {
        if (this.#readCache !== null && typeof spec.path === 'string') {
          const scope = await this.#resolveCacheScope(external);
          if (isAborted(external)) {
            return fail(abortedError(external?.reason));
          }
          if (scope !== null) {
            await this.#readCache.invalidateMutation(scope.scopeHash, spec.method, spec.path, spec.json);
          }
        }
        return await this.#sendPrepared(spec, request, directMode, consume, null, null);
      } finally {
        this.#pendingWrites--;
        this.#writeGeneration++;
        this.#reads.clear();
      }
    }

    const isEligibleJsonRead = directMode === MODE_JSON && request.isDocumentRead && spec.accept === undefined;
    if (isEligibleJsonRead && spec.batchInternal !== true && spec.backgroundRevalidation !== true) {
      this.#diagnostics.recordLogicalRead(1);
    }

    const privatePost = spec.method === 'POST' && spec.options?.headers === undefined &&
      !this.#auth.source && !!(this.#auth.apiKey || this.#auth.token) && !request.hasBookmark &&
      !request.hasIfNoneMatch && !request.authOverride && typeof request.init.body === 'string' &&
      !/"op":"now"/i.test(request.init.body);
    let cacheContext: CacheWriteContext | null = null;
    let revalidation: RevalidationContext | null = null;

    if (
      isEligibleJsonRead &&
      this.#readCache !== null &&
      this.#pendingWrites === 0 &&
      (spec.method === 'GET' || privatePost) &&
      !request.hasBookmark &&
      !request.authOverride &&
      !request.hasIfNoneMatch &&
      request.cacheMode !== 'no-store' &&
      spec.backgroundRevalidation !== true
    ) {
      const scope = await this.#resolveCacheScope(external);
      if (isAborted(external)) {
        return fail(abortedError(external?.reason));
      }
      if (scope !== null && this.#pendingWrites === 0) {
        if (privatePost) setRequestHeader(request, 'x-terrascale-read-cache', 'private');
        cacheContext = { scopeHash: scope.scopeHash, writeGeneration: this.#writeGeneration, maxExpiresAtMs: scope.maxExpiresAtMs };
        if (request.cacheMode !== 'reload') {
          const lookup = await this.#readCache.lookup<T>(scope.scopeHash, request.readRouteKey, request.cacheMode);
          if (isAborted(external) || request.revision !== this.sessionRevision) {
            return fail(abortedError(external?.reason));
          }
          if (lookup.state === 'hit') {
            this.#diagnostics.recordCacheHit(request.readRouteKey, lookup.stale, lookup.sizeBytes);
            if (lookup.stale) {
              this.#scheduleBackgroundRevalidation(request.readRouteKey, scope, lookup.etag, lookup.data, lookup.sizeBytes);
            }
            return ok(lookup.data);
          }
          if (lookup.state === 'revalidate') {
            setRequestHeader(request, 'if-none-match', lookup.etag);
            revalidation = {
              scopeHash: scope.scopeHash,
              routeKey: request.readRouteKey,
              data: lookup.data,
              etag: lookup.etag,
              sizeBytes: lookup.sizeBytes,
              writeGeneration: this.#writeGeneration,
              maxExpiresAtMs: scope.maxExpiresAtMs,
            };
          } else {
            this.#diagnostics.recordCacheMiss(request.readRouteKey);
          }
        }
      }
    }

    if (
      isEligibleJsonRead &&
      revalidation === null &&
      spec.backgroundRevalidation !== true &&
      (request.readProjectKey !== null || privatePost) &&
      this.#auth.apiKey &&
      this.#auth.token === null &&
      !this.#auth.source &&
      this.#defaultAuth === null &&
      isCoalesceSafeOptions(spec.options)
    ) {
      return this.#reads.join(
        request.revision,
        request.readRouteKey,
        () => this.#sendPrepared(spec, request, directMode, consume, cacheContext, revalidation),
        () => this.#diagnostics.recordCoalesced('in_flight', request.readRouteKey, 1),
      );
    }

    return this.#sendPrepared(spec, request, directMode, consume, cacheContext, revalidation);
  }

  async #sendPrepared<T>(
    spec: CallSpec,
    request: PreparedRequest,
    directMode: DirectMode | null,
    consume: Consume<T>,
    cacheContext: CacheWriteContext | null,
    revalidation: RevalidationContext | null,
  ): Promise<SdkResult<T>> {
    const external = spec.options?.signal;
    const replayable = request.stream === null;
    const idempotent = spec.idempotent ?? (spec.method === 'GET' || spec.method === 'HEAD');
    const maxAttempts = replayable ? resolveAttempts(spec.options?.maxAttempts, this.#config.maxAttempts) : 1;
    const limits = resolveRequestLimits(
      spec,
      this.#config.timeoutMs,
      this.#config.progressTimeoutMs,
      DEFAULT_TIMEOUT_MS,
      DEFAULT_PROGRESS_TIMEOUT_MS,
    );
    let refreshed = false;
    let edgeTokenFailed = false;
    let pinFallback = false;
    let renewedToken: string | null = null;
    let countedSend = false;

    for (let attempt = 1; ; attempt++) {
      const pinnedOrigin = !pinFallback && request.dbKey !== null ? this.#regionHints.get(request.dbKey) : null;
      if (pinnedOrigin !== null) {
        request.url = `${pinnedOrigin}${request.pathWithQuery}`;
      } else if (attempt > 1) {
        request.url = `${request.defaultRoot}${request.pathWithQuery}`;
      }
      const authEpoch = this.#authEpoch;
      const authStep = resolveAttemptAuthSync(this.#auth, renewedToken);
      const resolvedAuth = authStep.ready ? authStep.result : validateProvidedToken(await authStep.pending);
      if (!resolvedAuth.ok) {
        return resolvedAuth;
      }
      request.credential = resolvedAuth.data.token;
      const readable: boolean = !edgeTokenFailed && renewedToken === null && this.#authEpoch === authEpoch;
      const { token, provided, usedEdgeToken, usedEdgeTokenExpiresAtMs }: ResolvedAttemptAuth = readable
        ? applyReadToken(resolvedAuth.data, this.#readTokens, request, pinnedOrigin)
        : resolvedAuth.data;
      if (limits.deadline !== null && Date.now() >= limits.deadline) {
        return fail(withRetryInfo(timeoutError(limits.timeoutMs ?? 0, undefined), true, false));
      }
      if (external?.aborted === true || request.revision !== this.sessionRevision) {
        return fail(abortedError(external?.reason));
      }
      if (!countedSend && request.isDocumentRead && spec.backgroundRevalidation !== true) {
        countedSend = true;
        this.#diagnostics.recordReadRequestSent();
      }
      const started = PERF !== undefined ? PERF.now() : Date.now();
      const outcome = await executeAttempt(
        this.#fetch, this.#observe, request, this.#formatAuth(token), authEpoch, limits, external, directMode, consume, revalidation,
      );
      const result = outcome.result;
      if (result.ok) {
        if (this.#readCache !== null && outcome.responseHeaders !== null) {
          await finalizeReadCacheSuccess(
            this.#readCache, this.#diagnostics, spec, request,
            request.revision === this.sessionRevision && this.#authEpoch === authEpoch,
            this.#writeGeneration, cacheContext, revalidation, outcome.responseHeaders,
            outcome.responseStatus, outcome.notModified, result.data, usedEdgeTokenExpiresAtMs,
          );
        } else if (spec.onCacheMeta !== undefined) {
          spec.onCacheMeta(null);
        }
        return result;
      }
      const error = result.error.kind === 'network' || result.error.kind === 'timeout'
        ? {
            ...result.error,
            elapsedMs: Math.max(0, Math.round((PERF !== undefined ? PERF.now() : Date.now()) - started)),
            responseHeadersReceived: outcome.responseHeaders !== null,
            originHost: originHost(request.url),
          }
        : result.error;
      if (pinnedOrigin !== null && request.dbKey !== null && isPinFallbackError(error)) {
        this.#regionHints.markFailed(request.dbKey, pinnedOrigin);
        pinFallback = true;
      }
      if (spec.atomicWrite && (error.kind === 'parse' || error.kind === 'aborted'
        || (error.kind === 'http' && (error.status === 408 || (error.status !== null && error.status >= 500))))) {
        return fail(withRetryInfo(error, false, true));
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
      if (error.kind === 'http' && this.#readCache !== null) {
        if (error.status === 401 || error.status === 403) {
          const activeScope =
            cacheContext?.scopeHash ??
            revalidation?.scopeHash ??
            (await this.#resolveCacheScope(undefined))?.scopeHash ??
            this.#lastAuthScopeHash;
          this.#writeGeneration++;
          this.#readTokens.clear();
          if (activeScope !== null) {
            await this.#readCache.purgeScope(activeScope, 'revoked');
          }
        } else if (error.status === 404 && request.isDocumentRead) {
          const activeScope = cacheContext?.scopeHash ?? revalidation?.scopeHash ?? null;
          if (activeScope !== null) {
            await this.#readCache.deleteRoute(activeScope, request.readRouteKey);
          }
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
      const reset = attempt === 1 && idempotent && isSocketReset(error)
        && (spec.method === 'GET' || spec.method === 'HEAD' || (spec.method === 'POST' && isReadOnlyPostPath(request.pathWithQuery)));
      if (reset && typeof (globalThis as { readonly Bun?: unknown }).Bun !== 'undefined') {
        request.init.keepalive = false;
      }
      const delay = (reset || fallback) && error.retryAfterSeconds === undefined ? 0 : retryDelay(error, attempt);
      if (delay === null || (limits.deadline !== null && Date.now() + delay >= limits.deadline)) {
        return annotated;
      }
      if (delay > 0 && !(await pause(delay, external))) {
        return fail(abortedError(external?.reason));
      }
    }
  }

  #scheduleBackgroundRevalidation(
    routeKey: string,
    scope: ResolvedCacheScope,
    etag: string | null,
    cachedData: unknown,
    sizeBytes: number,
  ): void {
    const cache = this.#readCache;
    if (cache === null || !cache.tryStartRevalidation(scope.scopeHash, routeKey)) {
      return;
    }
    const startGen = this.#writeGeneration;
    const spec: CallSpec = { method: 'GET', path: routeKey, batchInternal: true, backgroundRevalidation: true };
    const prepared = this.#prepare(spec, JSON_MEDIA_TYPE);
    if (!prepared.ok) {
      cache.finishRevalidation(scope.scopeHash, routeKey);
      return;
    }
    const request = prepared.data;
    if (request.hasBookmark || request.authOverride) {
      cache.finishRevalidation(scope.scopeHash, routeKey);
      return;
    }
    let revalidation: RevalidationContext | null = null;
    if (etag !== null) {
      setRequestHeader(request, 'if-none-match', etag);
      revalidation = {
        scopeHash: scope.scopeHash,
        routeKey,
        data: cachedData,
        etag,
        sizeBytes,
        writeGeneration: startGen,
        maxExpiresAtMs: scope.maxExpiresAtMs,
      };
    }
    const cacheContext: CacheWriteContext = {
      scopeHash: scope.scopeHash,
      writeGeneration: startGen,
      maxExpiresAtMs: scope.maxExpiresAtMs,
    };
    void this.#sendPrepared(spec, request, MODE_JSON, consumeJson, cacheContext, revalidation)
      .catch(() => undefined)
      .finally(() => cache.finishRevalidation(scope.scopeHash, routeKey));
  }

  async #resolveCacheScope(external: AbortSignal | undefined): Promise<ResolvedCacheScope | null> {
    const resolved = await resolveTransportCacheScope(this.#readCache, this.#root, this.#auth, this.#defaultAuth, this.#defaultHeaders, external);
    if (resolved !== null) {
      this.#lastAuthScopeHash = resolved.scopeHash;
    }
    return resolved;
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

  #observeResponse(request: PreparedRequest, response: Response, authEpoch: number): void {
    if (request.revision !== this.sessionRevision) return;
    const method = request.init.method;
    if (method !== 'GET' && method !== 'HEAD' && !(method === 'POST' && isReadOnlyPostPath(request.pathWithQuery))) {
      this.#reads.clear();
    }
    const headers = response.headers;
    const status = response.status;
    if (request.isDocumentRead && (response.ok || status === 304)) {
      this.#diagnostics.recordCfResponse(request.pathWithQuery, headers.get(CF_CACHE_STATUS_HEADER));
    }
    this.bookmarkStatus = response.headers.get(BOOKMARK_STATUS_HEADER) as BookmarkStatus | null;
    this.observeBookmark(headers.get(BOOKMARK_HEADER), request.scope);
    this.#affinity.observe(method, headers);
    if (request.dbKey !== null && status < 500) {
      this.#regionHints.observe(request.dbKey, headers.get(REGIONS_HEADER));
    }
    if ((response.ok || status === 304) && !request.authOverride && this.#auth.exclusive !== true && this.#authEpoch === authEpoch) {
      this.#readTokens.observe(headers.get(READ_TOKEN_HEADER), request.inferredProject, request.credential);
    }
  }

  #prepare(spec: CallSpec, accept: string): SdkResult<PreparedRequest> {
    const ctx = this.#prepareCtx;
    ctx.sessionRevision = this.sessionRevision;
    ctx.pinned = this.#pinned;
    ctx.affinity = this.#affinity.value;
    ctx.hasMarks = this.#marks.size > 0;
    ctx.lastScope = this.#lastScope;
    ctx.lastScopeMark = this.#lastScopeMark;
    return prepareRequest(ctx, spec, accept);
  }
}
