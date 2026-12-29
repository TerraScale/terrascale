import { abortedError, callbackError, directFailure, emptyTokenError, httpError, invalidHeadersError, invalidTokenError, isHeaderValue, isResponse, networkError, parseJson, redirectError, resolveTimeout, stalledError, timeoutError, type OpenedResponse } from './http-errors.js';
import type { FetchLike, SessionState } from './http.js';
import { setRequestHeader } from './http-prepare.js';
import { Stall, watchResponse, watchUpload } from './progress.js';
import type { ReadTokenCache } from './read-token.js';
import type { CallSpec, PreparedRequest, RevalidationContext } from './request-types.js';
import { createSdkError, fail, ok, withRetryInfo, type SdkError, type SdkResult } from './result.js';
import { isPinFallbackError, type RegionHintCache } from './region-hint.js';
import { judge, pause, retryDelay } from './retry.js';

export type DirectMode = 0 | 1 | 2;
export const MODE_JSON: DirectMode = 0;
export const MODE_TEXT: DirectMode = 1;
export const MODE_JSON_HEADERS: DirectMode = 2;

export type Consume<T> = (opened: OpenedResponse) => Promise<SdkResult<T>>;

export interface Limits {
  readonly deadline: number | null;
  readonly timeoutMs: number | null;
  readonly progressMs: number | null;
}

export interface AttemptOutcome<T> {
  readonly result: SdkResult<T>;
  readonly responseHeaders: Headers | null;
  readonly responseStatus: number | null;
  readonly notModified: boolean;
}

export type ObserveResponse = (request: PreparedRequest, response: Response, authEpoch: number) => void;

export interface ParsedDefaultHeaders {
  readonly defaultHeaders: Readonly<Record<string, string>>;
  readonly hasDefaultHeaders: boolean;
  readonly headerError: SdkError | null;
  readonly defaultAccept: boolean;
  readonly defaultBookmark: boolean;
  readonly defaultIfNoneMatch: boolean;
  readonly defaultAuth: string | null;
}

const NOOP = (): void => undefined;
const EMPTY_HEADERS: Readonly<Record<string, string>> = Object.freeze({});

const USE_SIGNAL_TIMEOUT =
  typeof AbortSignal !== 'undefined' &&
  typeof AbortSignal.timeout === 'function' &&
  typeof (globalThis as { readonly Bun?: unknown }).Bun !== 'undefined';

function abortController(controller: AbortController): void {
  controller.abort();
}

export function parseDefaultHeaders(headers: HeadersInit | undefined, bookmarkHeader: string): ParsedDefaultHeaders {
  let defaultHeaders: Readonly<Record<string, string>> = EMPTY_HEADERS;
  let hasDefaultHeaders = false;
  let defaultAccept = false;
  let defaultBookmark = false;
  let defaultIfNoneMatch = false;
  let defaultAuth: string | null = null;
  let headerError: SdkError | null = null;
  if (headers !== undefined) {
    const map: Record<string, string> = {};
    try {
      new Headers(headers).forEach((value, name) => {
        Object.defineProperty(map, name, { value, enumerable: true, writable: true, configurable: true });
        hasDefaultHeaders = true;
        if (name === 'accept') {
          defaultAccept = true;
        } else if (name === bookmarkHeader) {
          defaultBookmark = true;
        } else if (name === 'if-none-match') {
          defaultIfNoneMatch = value !== '';
        } else if (name === 'authorization') {
          defaultAuth = value;
        }
      });
      if (hasDefaultHeaders) {
        defaultHeaders = map;
      }
    } catch {
      headerError = invalidHeadersError(headers);
    }
  }
  return { defaultHeaders, hasDefaultHeaders, headerError, defaultAccept, defaultBookmark, defaultIfNoneMatch, defaultAuth };
}

export interface ResolvedAttemptAuth {
  readonly token: string | null;
  readonly provided: boolean;
  readonly usedEdgeToken: string | null;
  readonly usedEdgeTokenExpiresAtMs: number | null;
}

export type AttemptAuthStep =
  | { readonly ready: true; readonly result: SdkResult<ResolvedAttemptAuth> }
  | { readonly ready: false; readonly pending: Promise<SdkResult<string | null>> };

export function resolveAttemptAuthSync(auth: SessionState, renewedToken: string | null): AttemptAuthStep {
  if (renewedToken !== null) {
    return { ready: true, result: resolvedAuth(renewedToken, true) };
  }
  const raw = auth.token;
  if (raw !== null && raw !== '') {
    return { ready: true, result: resolvedAuth(raw, false) };
  }
  const hasApiKey = auth.apiKey !== null && auth.apiKey !== '';
  if (auth.exclusive === true || (raw === '' && hasApiKey)) {
    return { ready: true, result: fail(emptyTokenError()) };
  }
  if (raw === null && auth.source !== undefined) {
    return { ready: false, pending: auth.source.get() };
  }
  return { ready: true, result: resolvedAuth(hasApiKey ? auth.apiKey : null, false) };
}

export function validateProvidedToken(fetched: SdkResult<string | null>): SdkResult<ResolvedAttemptAuth> {
  return fetched.ok ? resolvedAuth(fetched.data, true) : fetched;
}

function resolvedAuth(token: string | null, provided: boolean): SdkResult<ResolvedAttemptAuth> {
  if (token !== null && !isHeaderValue(token)) {
    return fail(invalidTokenError(provided));
  }
  return ok({ token, provided, usedEdgeToken: null, usedEdgeTokenExpiresAtMs: null });
}

export function applyReadToken(
  resolved: ResolvedAttemptAuth,
  readTokens: ReadTokenCache,
  request: PreparedRequest,
  pinnedOrigin: string | null,
): ResolvedAttemptAuth {
  const cached = request.readProjectKey === null ? null : readTokens.get(request.readProjectKey, resolved.token);
  if (cached === null) {
    return resolved;
  }
  if (request.inferredProject) {
    request.url = `${pinnedOrigin ?? request.defaultRoot}/projects/${encodeURIComponent(cached.projectId)}${request.pathWithQuery}`;
  }
  return { token: cached.token, provided: false, usedEdgeToken: cached.token, usedEdgeTokenExpiresAtMs: cached.expiresAt * 1000 };
}

export function resolveRequestLimits(
  spec: CallSpec,
  configuredTimeoutMs: number | null | undefined,
  configuredProgressMs: number | null | undefined,
  defaultTimeoutMs: number,
  defaultProgressMs: number,
): Limits {
  const requested = spec.options?.timeoutMs;
  if (spec.transfer === true) {
    const timeoutMs = requested === undefined ? null : resolveTimeout(requested, null, defaultTimeoutMs);
    const progress = spec.options?.progressTimeoutMs;
    const progressMs = resolveTimeout(
      progress !== undefined ? progress : configuredProgressMs === undefined ? defaultProgressMs : configuredProgressMs,
      null,
      defaultTimeoutMs,
    );
    return { deadline: timeoutMs === null ? null : Date.now() + timeoutMs, timeoutMs, progressMs };
  }
  const timeoutMs = resolveTimeout(requested, configuredTimeoutMs, defaultTimeoutMs);
  return { deadline: timeoutMs === null ? null : Date.now() + timeoutMs, timeoutMs, progressMs: null };
}

export function executeAttempt<T>(
  fetchFn: FetchLike,
  observe: ObserveResponse,
  request: PreparedRequest,
  authorization: string | null,
  authEpoch: number,
  limits: Limits,
  external: AbortSignal | undefined,
  directMode: DirectMode | null,
  consume: Consume<T>,
  revalidation: RevalidationContext | null,
): Promise<AttemptOutcome<T>> {
  const { init } = request;
  if (!request.authOverride) {
    setRequestHeader(request, 'authorization', authorization);
  }
  const remaining = limits.deadline === null ? null : Math.max(1, Math.ceil(limits.deadline - Date.now()));
  const progressMs = limits.progressMs;
  if (directMode !== null && external === undefined && progressMs === null) {
    if (remaining === null) {
      return sendDirectRequest(fetchFn, observe, request, authEpoch, null, undefined, 0, directMode, revalidation);
    }
    const timeoutMs = limits.timeoutMs ?? remaining;
    if (USE_SIGNAL_TIMEOUT) {
      const signal = AbortSignal.timeout(remaining);
      init.signal = signal;
      return sendDirectRequest(fetchFn, observe, request, authEpoch, signal, undefined, timeoutMs, directMode, revalidation);
    }
    const controller = new AbortController();
    init.signal = controller.signal;
    const timer = setTimeout(abortController, remaining, controller);
    return sendDirectRequest(fetchFn, observe, request, authEpoch, controller.signal, timer, timeoutMs, directMode, revalidation);
  }
  if (remaining === null && progressMs === null) {
    if (external === undefined) {
      return sendManagedRequest(fetchFn, observe, request, authEpoch, networkError, NOOP, NOOP, null, consume, revalidation);
    }
    init.signal = external;
    const classifyExternal = (cause: unknown): SdkError => (external.aborted ? abortedError(external.reason ?? cause) : networkError(cause));
    return sendManagedRequest(fetchFn, observe, request, authEpoch, classifyExternal, NOOP, NOOP, null, consume, revalidation);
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
  return sendManagedRequest(fetchFn, observe, request, authEpoch, classify, release, stopTimer, stall, consume, revalidation);
}

async function sendDirectRequest<T>(
  fetchFn: FetchLike,
  observe: ObserveResponse,
  request: PreparedRequest,
  authEpoch: number,
  signal: AbortSignal | null,
  timer: ReturnType<typeof setTimeout> | undefined,
  timeoutMs: number,
  mode: DirectMode,
  revalidation: RevalidationContext | null,
): Promise<AttemptOutcome<T>> {
  try {
    let pending: Promise<Response>;
    try {
      pending = fetchFn(request.url, request.init);
    } catch (cause) {
      return { result: fail(callbackError('The fetch function threw', cause)), responseHeaders: null, responseStatus: null, notModified: false };
    }
    let response: Response;
    try {
      response = await pending;
    } catch (cause) {
      return { result: fail(directFailure(signal, timeoutMs, cause)), responseHeaders: null, responseStatus: null, notModified: false };
    }
    if (!isResponse(response)) {
      return { result: fail(callbackError('The fetch function did not resolve to a Response', undefined)), responseHeaders: null, responseStatus: null, notModified: false };
    }
    const redirected = redirectError(request, response);
    if (redirected !== null) {
      return { result: fail(redirected), responseHeaders: null, responseStatus: null, notModified: false };
    }
    observe(request, response, authEpoch);
    if (response.status === 304 && revalidation !== null) {
      try {
        await response.text();
      } catch {
      }
      return {
        result: ok(structuredClone(revalidation.data) as T),
        responseHeaders: response.headers,
        responseStatus: 304,
        notModified: true,
      };
    }
    let text: string;
    try {
      text = await response.text();
    } catch (cause) {
      return { result: fail({ ...directFailure(signal, timeoutMs, cause), status: response.status }), responseHeaders: response.headers, responseStatus: response.status, notModified: false };
    }
    if (!response.ok) {
      return { result: fail(httpError(response, text)), responseHeaders: response.headers, responseStatus: response.status, notModified: false };
    }
    if (mode === MODE_TEXT) {
      return { result: ok(text as T), responseHeaders: response.headers, responseStatus: response.status, notModified: false };
    }
    const parsed = parseJson<T>(text, response.status);
    if (!parsed.ok) {
      return { result: parsed, responseHeaders: response.headers, responseStatus: response.status, notModified: false };
    }
    const finalResult: SdkResult<T> =
      mode === MODE_JSON_HEADERS
        ? ok({ data: parsed.data, headers: response.headers, status: response.status } as T)
        : parsed;
    return { result: finalResult, responseHeaders: response.headers, responseStatus: response.status, notModified: false };
  } finally {
    if (timer !== undefined) {
      clearTimeout(timer);
    }
  }
}

const JSON_REDIRECT_STATUSES: ReadonlySet<number> = new Set([301, 302, 303, 307, 308]);
const NO_AUTH_JSON_HEADERS: Readonly<Record<string, string>> = Object.freeze({
  'content-type': 'application/json',
  accept: 'application/json',
});
let lastFastAuth: string | null = null;
let lastFastHeaders: Readonly<Record<string, string>> = NO_AUTH_JSON_HEADERS;

function fastHeadersFor(authorization: string | null): Readonly<Record<string, string>> {
  if (authorization === null) {
    return NO_AUTH_JSON_HEADERS;
  }
  if (authorization !== lastFastAuth) {
    lastFastAuth = authorization;
    lastFastHeaders = Object.freeze({
      authorization,
      'content-type': 'application/json',
      accept: 'application/json',
    });
  }
  return lastFastHeaders;
}

export interface FastPostSpec {
  readonly fetchFn: FetchLike;
  readonly url: string;
  readonly defaultRoot: string;
  readonly path: string;
  readonly body: string;
  readonly authorization: string | null;
  readonly timeoutMs: number | null;
  readonly signal: AbortSignal | undefined;
  readonly readRegions: boolean;
}

export async function sendFastJson<T>(spec: FastPostSpec): Promise<{
  readonly result: SdkResult<T>;
  readonly status: number | null;
  readonly regionsHeader: string | null;
}> {
  const init: RequestInit = {
    method: 'POST',
    headers: fastHeadersFor(spec.authorization) as HeadersInit,
    body: spec.body,
    redirect: 'manual',
  };
  let timer: ReturnType<typeof setTimeout> | undefined;
  let controller: AbortController | undefined;
  let timedOut = false;
  let signal: AbortSignal | null = null;
  let onAbort: (() => void) | undefined;
  const external = spec.signal;
  if (external !== undefined) {
    if (external.aborted) {
      return { result: fail(abortedError(external.reason)), status: null, regionsHeader: null };
    }
    if (spec.timeoutMs === null) {
      signal = external;
      init.signal = external;
    } else {
      controller = new AbortController();
      onAbort = (): void => {
        controller?.abort(external.reason);
      };
      external.addEventListener('abort', onAbort, { once: true });
      timer = setTimeout(() => {
        timedOut = true;
        controller?.abort();
      }, spec.timeoutMs);
      signal = controller.signal;
      init.signal = signal;
    }
  } else if (spec.timeoutMs !== null) {
    if (USE_SIGNAL_TIMEOUT) {
      signal = AbortSignal.timeout(spec.timeoutMs);
      init.signal = signal;
    } else {
      controller = new AbortController();
      signal = controller.signal;
      init.signal = signal;
      timer = setTimeout(abortController, spec.timeoutMs, controller);
    }
  }
  try {
    let response: Response;
    try {
      response = await spec.fetchFn(spec.url, init);
    } catch (cause) {
      if (external?.aborted === true) {
        return { result: fail(abortedError(external.reason ?? cause)), status: null, regionsHeader: null };
      }
      if (timedOut || (external === undefined && signal !== null && signal.aborted)) {
        return { result: fail(timeoutError(spec.timeoutMs ?? 0, cause)), status: null, regionsHeader: null };
      }
      return { result: fail(networkError(cause)), status: null, regionsHeader: null };
    }
    if (!isResponse(response)) {
      return { result: fail(callbackError('The fetch function did not resolve to a Response', undefined)), status: null, regionsHeader: null };
    }
    if (response.redirected === true || response.type === 'opaqueredirect' || JSON_REDIRECT_STATUSES.has(response.status)) {
      void response.body?.cancel().catch(() => undefined);
      const location = response.redirected ? response.url : response.headers.get('location');
      let target = 'another address';
      if (location !== null && location !== '') {
        try {
          const parsedUrl = new URL(location, spec.url);
          const prefix = spec.path !== '' && parsedUrl.pathname.endsWith(spec.path) ? parsedUrl.pathname.slice(0, -spec.path.length) : '';
          target = `${parsedUrl.origin}${prefix}`;
        } catch {
        }
      }
      return {
        result: fail(
          createSdkError(
            'http',
            'redirected',
            target === 'another address'
              ? 'This address redirects to another address. Use the final address as the base URL.'
              : `This address redirects to ${target}. Use that as the base URL.`,
            response.status === 0 ? null : response.status,
          ),
        ),
        status: response.status,
        regionsHeader: null,
      };
    }
    const status = response.status;
    const regionsHeader = spec.readRegions && status < 500 ? response.headers.get('x-terrascale-regions') : null;
    if (!response.ok) {
      let text = '';
      try {
        text = await response.text();
      } catch (cause) {
        if (external?.aborted === true) {
          return { result: fail(abortedError(external.reason ?? cause)), status, regionsHeader };
        }
        return { result: fail({ ...directFailure(signal, spec.timeoutMs ?? 0, cause), status }), status, regionsHeader };
      }
      return { result: fail(httpError(response, text)), status, regionsHeader };
    }
    let data: T;
    try {
      data = (await response.json()) as T;
    } catch (cause) {
      if (external?.aborted === true) {
        return { result: fail(abortedError(external.reason ?? cause)), status, regionsHeader };
      }
      if (timedOut || (external === undefined && signal !== null && signal.aborted)) {
        return { result: fail({ ...directFailure(signal, spec.timeoutMs ?? 0, cause), status }), status, regionsHeader };
      }
      return { result: fail(createSdkError('parse', 'invalid_json', `Failed to parse JSON response: ${String(cause)}`, status, cause)), status, regionsHeader };
    }
    return { result: ok(data), status, regionsHeader };
  } finally {
    if (timer !== undefined) {
      clearTimeout(timer);
    }
    if (onAbort !== undefined && external !== undefined) {
      external.removeEventListener('abort', onAbort);
    }
  }
}

export interface FastPostLoopSpec {
  readonly fetchFn: FetchLike;
  readonly root: string;
  readonly auth: SessionState;
  readonly formatAuth: (token: string | null) => string | null;
  readonly regionHints: RegionHintCache;
  readonly dbKey: string | null;
  readonly path: string;
  readonly body: string;
  readonly idempotent: boolean;
  readonly maxAttempts: number;
  readonly timeoutMs: number | null;
  readonly signal: AbortSignal | undefined;
}

export async function runFastPostJson<T>(spec: FastPostLoopSpec): Promise<SdkResult<T>> {
  const deadline = spec.timeoutMs === null ? null : Date.now() + spec.timeoutMs;
  let refreshed = false;
  let pinFallback = false;
  let renewedToken: string | null = null;
  for (let attempt = 1; ; attempt++) {
    const pinned = !pinFallback && spec.dbKey !== null ? spec.regionHints.get(spec.dbKey) : null;
    const origin = pinned ?? spec.root;
    const authStep = resolveAttemptAuthSync(spec.auth, renewedToken);
    const resolvedAuth = authStep.ready ? authStep.result : validateProvidedToken(await authStep.pending);
    if (!resolvedAuth.ok) {
      return resolvedAuth;
    }
    const remaining = deadline === null ? null : Math.max(1, deadline - Date.now());
    if (deadline !== null && Date.now() >= deadline) {
      return fail(withRetryInfo(timeoutError(spec.timeoutMs ?? 0, undefined), true, false));
    }
    const { result, status, regionsHeader } = await sendFastJson<T>({
      fetchFn: spec.fetchFn,
      url: `${origin}${spec.path}`,
      defaultRoot: spec.root,
      path: spec.path,
      body: spec.body,
      authorization: spec.formatAuth(resolvedAuth.data.token),
      timeoutMs: remaining,
      signal: spec.signal,
      readRegions: spec.dbKey !== null,
    });
    if (spec.dbKey !== null && status !== null && status < 500 && regionsHeader !== null) {
      spec.regionHints.observe(spec.dbKey, regionsHeader);
    }
    if (result.ok) {
      return result;
    }
    const error = result.error;
    if (pinned !== null && spec.dbKey !== null && isPinFallbackError(error)) {
      spec.regionHints.markFailed(spec.dbKey, pinned);
      pinFallback = true;
    }
    if (error.kind === 'http' && error.status === 401 && resolvedAuth.data.provided && !refreshed) {
      refreshed = true;
      const source = spec.auth.source;
      const latest = source?.last ?? null;
      const next = latest !== null && latest !== resolvedAuth.data.token ? ok(latest) : await source?.refresh();
      if (next !== undefined && next.ok && next.data !== null && next.data !== resolvedAuth.data.token) {
        renewedToken = next.data;
        attempt--;
        continue;
      }
    }
    if (error.kind !== 'http' && error.kind !== 'network' && error.kind !== 'timeout') {
      return result;
    }
    const fallback = pinned !== null && pinFallback;
    const verdict = judge(error, spec.idempotent, fallback);
    const annotated = fail(withRetryInfo(error, verdict.retry, verdict.outcomeUnknown));
    if (!verdict.retry || attempt >= spec.maxAttempts) {
      return annotated;
    }
    const delay = fallback && error.retryAfterSeconds === undefined ? 0 : retryDelay(error, attempt);
    if (delay === null || (deadline !== null && Date.now() + delay >= deadline)) {
      return annotated;
    }
    if (delay > 0 && !(await pause(delay, spec.signal))) {
      return fail(abortedError(spec.signal?.reason));
    }
  }
}

async function sendManagedRequest<T>(
  fetchFn: FetchLike,
  observe: ObserveResponse,
  request: PreparedRequest,
  authEpoch: number,
  classify: (cause: unknown) => SdkError,
  release: () => void,
  stopTimer: () => void,
  stall: Stall | null,
  consume: Consume<T>,
  revalidation: RevalidationContext | null,
): Promise<AttemptOutcome<T>> {
  let pending: Promise<Response>;
  try {
    pending = fetchFn(request.url, request.init);
  } catch (cause) {
    release();
    return { result: fail(callbackError('The fetch function threw', cause)), responseHeaders: null, responseStatus: null, notModified: false };
  }
  let response: Response;
  try {
    response = await pending;
  } catch (cause) {
    release();
    return { result: fail(classify(cause)), responseHeaders: null, responseStatus: null, notModified: false };
  }
  if (!isResponse(response)) {
    release();
    return { result: fail(callbackError('The fetch function did not resolve to a Response', undefined)), responseHeaders: null, responseStatus: null, notModified: false };
  }
  const redirected = redirectError(request, response);
  if (redirected !== null) {
    release();
    return { result: fail(redirected), responseHeaders: null, responseStatus: null, notModified: false };
  }
  observe(request, response, authEpoch);
  if (response.status === 304 && revalidation !== null) {
    try {
      await response.text();
    } catch {
    } finally {
      release();
    }
    return {
      result: ok(structuredClone(revalidation.data) as T),
      responseHeaders: response.headers,
      responseStatus: 304,
      notModified: true,
    };
  }
  const result = await consume({ response: stall === null ? response : watchResponse(response, stall), classify, release, stopTimer });
  return { result, responseHeaders: response.headers, responseStatus: response.status, notModified: false };
}
