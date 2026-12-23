import { abortedError, callbackError, directFailure, emptyTokenError, httpError, invalidHeadersError, invalidTokenError, isHeaderValue, isResponse, networkError, parseJson, redirectError, resolveTimeout, stalledError, timeoutError, type OpenedResponse } from './http-errors.js';
import type { FetchLike, SessionState } from './http.js';
import { setRequestHeader } from './http-prepare.js';
import { Stall, watchResponse, watchUpload } from './progress.js';
import type { ReadTokenCache } from './read-token.js';
import type { CallSpec, PreparedRequest, RevalidationContext } from './request-types.js';
import { fail, ok, type SdkError, type SdkResult } from './result.js';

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

export function resolveAttemptAuthSync(
  auth: SessionState,
  readTokens: ReadTokenCache,
  request: PreparedRequest,
  pinnedOrigin: string | null,
  edgeTokenFailed: boolean,
  renewedToken: string | null,
): AttemptAuthStep {
  let token: string | null = null;
  let provided = false;
  let usedEdgeToken: string | null = null;
  let usedEdgeTokenExpiresAtMs: number | null = null;
  const emptyTokenOverride = auth.token === '' && (auth.exclusive === true || (auth.apiKey !== null && auth.apiKey !== ''));
  if (!edgeTokenFailed && !emptyTokenOverride && renewedToken === null && request.readProjectKey !== null && auth.exclusive !== true) {
    const cached = readTokens.get(request.readProjectKey);
    if (cached !== null) {
      token = usedEdgeToken = cached.token;
      usedEdgeTokenExpiresAtMs = cached.expiresAt * 1000;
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
          return { ready: true, result: fail(emptyTokenError()) };
        }
        token = raw;
      } else if (raw !== null) {
        if (raw !== '') {
          token = raw;
        } else if (auth.apiKey !== null && auth.apiKey !== '') {
          return { ready: true, result: fail(emptyTokenError()) };
        } else {
          token = null;
        }
      } else if (auth.source !== undefined) {
        return { ready: false, pending: auth.source.get() };
      } else {
        token = auth.apiKey !== null && auth.apiKey !== '' ? auth.apiKey : null;
      }
    }
  }
  if (token !== null && !isHeaderValue(token)) {
    return { ready: true, result: fail(invalidTokenError(provided)) };
  }
  return { ready: true, result: ok({ token, provided, usedEdgeToken, usedEdgeTokenExpiresAtMs }) };
}

export function validateProvidedToken(fetched: SdkResult<string | null>): SdkResult<ResolvedAttemptAuth> {
  if (!fetched.ok) {
    return fetched;
  }
  if (fetched.data !== null && !isHeaderValue(fetched.data)) {
    return fail(invalidTokenError(true));
  }
  return ok({ token: fetched.data, provided: true, usedEdgeToken: null, usedEdgeTokenExpiresAtMs: null });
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
