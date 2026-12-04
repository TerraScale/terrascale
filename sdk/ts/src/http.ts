import { createSdkError, fail, ok, type SdkError, type SdkResult } from './result.js';

export type FetchLike = (input: string, init?: RequestInit) => Promise<Response>;

export interface RequestOptions {
  readonly signal?: AbortSignal;
  readonly timeoutMs?: number;
  readonly headers?: HeadersInit;
}

export type UploadBody = Uint8Array | ArrayBuffer | Blob | string | ReadableStream<Uint8Array>;

export type HttpMethod = 'GET' | 'POST' | 'PUT' | 'PATCH' | 'DELETE';

export type QueryParams = Readonly<Record<string, string | undefined>>;

export interface TransportConfig {
  readonly baseUrl: string;
  readonly fetch: FetchLike | undefined;
  readonly headers: HeadersInit | undefined;
  readonly credentials: RequestCredentials | undefined;
  readonly timeoutMs: number | undefined;
  readonly forwardBookmarks?: boolean | undefined;
}

export interface SessionState {
  token: string | null;
  readonly apiKey: string | null;
  bookmark: string | null;
}

export type AuthState = SessionState;

export const BOOKMARK_HEADER = 'x-terrascale-bookmark';

export const BOOKMARK_STATUS_HEADER = 'x-terrascale-bookmark-status';

export const REQUEST_ID_HEADER = 'x-request-id';

export interface ParsedBookmark {
  readonly originNode: string;
  readonly seq: bigint;
  readonly hlc: bigint;
}

export function parseBookmark(raw: string | null | undefined): ParsedBookmark | null {
  if (raw === null || raw === undefined) {
    return null;
  }
  const text = raw.trim();
  const hlcSeparator = text.lastIndexOf(':');
  if (hlcSeparator <= 0) {
    return null;
  }
  const seqSeparator = text.lastIndexOf(':', hlcSeparator - 1);
  if (seqSeparator <= 0) {
    return null;
  }
  const originNode = text.slice(0, seqSeparator);
  const seqText = text.slice(seqSeparator + 1, hlcSeparator);
  const hlcText = text.slice(hlcSeparator + 1);
  if (originNode.trim() === '' || !/^[0-9]+$/.test(seqText) || !/^[0-9]+$/.test(hlcText)) {
    return null;
  }
  return { originNode, seq: BigInt(seqText), hlc: BigInt(hlcText) };
}

export function isNewerBookmark(candidate: ParsedBookmark, current: ParsedBookmark | null): boolean {
  if (current === null) {
    return true;
  }
  return candidate.hlc > current.hlc || (candidate.hlc === current.hlc && candidate.seq > current.seq);
}

export interface CallSpec {
  readonly method: HttpMethod;
  readonly path: string;
  readonly query?: QueryParams | undefined;
  readonly json?: unknown;
  readonly body?: UploadBody | undefined;
  readonly contentType?: string | undefined;
  readonly accept?: string | undefined;
  readonly options?: RequestOptions | undefined;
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

const MAX_MESSAGE_LENGTH = 500;

const ANY_MEDIA_TYPE = ['*', '*'].join('/');

export class Transport {
  readonly #config: TransportConfig;
  readonly #auth: SessionState;

  constructor(config: TransportConfig, auth: SessionState) {
    this.#config = config;
    this.#auth = auth;
    this.#auth.bookmark = parseBookmark(auth.bookmark) === null ? null : (auth.bookmark?.trim() ?? null);
  }

  get bookmark(): string | null {
    return this.#auth.bookmark;
  }

  setBookmark(bookmark: string | null): void {
    this.#auth.bookmark = bookmark === null || parseBookmark(bookmark) === null ? null : bookmark.trim();
  }

  observeBookmark(raw: string | null): void {
    const candidate = parseBookmark(raw);
    if (candidate !== null && raw !== null && isNewerBookmark(candidate, parseBookmark(this.#auth.bookmark))) {
      this.#auth.bookmark = raw.trim();
    }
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
    const opened = await this.#open(spec, 'application/json');
    if (!opened.ok) {
      return opened;
    }
    const { response, classify, release } = opened.data;
    const text = await readText(response, classify);
    release();
    if (!text.ok) {
      return text;
    }
    if (!response.ok) {
      return fail(httpError(response, text.data));
    }
    return parseJson<T>(text.data, response.status);
  }

  async stream(spec: CallSpec): Promise<SdkResult<OpenResponse>> {
    const opened = await this.#open(spec, spec.accept ?? ANY_MEDIA_TYPE);
    if (!opened.ok) {
      return opened;
    }
    const { response, classify, release } = opened.data;
    if (response.ok) {
      return opened;
    }
    const text = await readText(response, classify);
    release();
    return text.ok ? fail(httpError(response, text.data)) : text;
  }

  async #open(spec: CallSpec, accept: string): Promise<SdkResult<OpenResponse & { readonly stopTimer: () => void }>> {
    const external = spec.options?.signal;
    if (external?.aborted === true) {
      return fail(abortedError(external.reason));
    }
    const prepared = this.#prepare(spec, accept);
    if (!prepared.ok) {
      return prepared;
    }
    const controller = new AbortController();
    const timeoutMs = spec.options?.timeoutMs ?? this.#config.timeoutMs;
    let timedOut = false;
    const onAbort = (): void => {
      controller.abort(external?.reason);
    };
    external?.addEventListener('abort', onAbort, { once: true });
    let timer: ReturnType<typeof setTimeout> | undefined =
      timeoutMs !== undefined && Number.isFinite(timeoutMs) && timeoutMs > 0
        ? setTimeout(() => {
          timedOut = true;
          controller.abort();
        }, timeoutMs)
        : undefined;
    const stopTimer = (): void => {
      if (timer !== undefined) {
        clearTimeout(timer);
        timer = undefined;
      }
    };
    const release = (): void => {
      stopTimer();
      external?.removeEventListener('abort', onAbort);
    };
    const classify = (cause: unknown): SdkError => {
      if (timedOut) {
        return timeoutError(timeoutMs ?? 0, cause);
      }
      if (controller.signal.aborted) {
        return abortedError(external?.reason ?? cause);
      }
      return networkError(cause);
    };
    const fetchFn: FetchLike = this.#config.fetch ?? ((input, init) => globalThis.fetch(input, init));
    try {
      const response = await fetchFn(prepared.data.url, { ...prepared.data.init, signal: controller.signal });
      this.observeBookmark(response.headers.get(BOOKMARK_HEADER));
      if (response.ok && accept !== 'application/json') {
        stopTimer();
      }
      return ok({ response, classify, release, stopTimer });
    } catch (cause) {
      release();
      return fail(classify(cause));
    }
  }

  #prepare(spec: CallSpec, accept: string): SdkResult<PreparedRequest> {
    try {
      const headers = new Headers(this.#config.headers);
      if (!headers.has('accept')) {
        headers.set('accept', accept);
      }
      const bearer = this.#auth.token ?? this.#auth.apiKey;
      if (bearer !== null && bearer !== '') {
        headers.set('authorization', `Bearer ${bearer}`);
      }
      if (this.#config.forwardBookmarks !== false && this.#auth.bookmark !== null && !headers.has(BOOKMARK_HEADER)) {
        headers.set(BOOKMARK_HEADER, this.#auth.bookmark);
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
        headers.set('content-type', 'application/json');
      } else if (spec.body !== undefined) {
        init.body = spec.body as BodyInit;
        headers.set('content-type', spec.contentType ?? inferContentType(spec.body));
        if (isReadableStream(spec.body)) {
          init.duplex = 'half';
        }
      }
      return ok({ url: buildUrl(this.#config.baseUrl, spec.path, spec.query), init });
    } catch (cause) {
      return fail(createSdkError('invalid', 'invalid_request', `Failed to prepare request: ${describe(cause)}`, null, cause));
    }
  }
}

export function pathOf(...segments: readonly string[]): string {
  return `/${segments.map((segment) => encodeURIComponent(segment)).join('/')}`;
}

export function keyPath(key: string): string {
  return key
    .split('/')
    .map((segment) => encodeURIComponent(segment))
    .join('/');
}

export function buildUrl(baseUrl: string, path: string, query?: QueryParams): string {
  const root = baseUrl.replace(/\/+$/, '');
  const search = new URLSearchParams();
  for (const [key, value] of Object.entries(query ?? {})) {
    if (value !== undefined) {
      search.append(key, value);
    }
  }
  const qs = search.toString();
  return qs === '' ? `${root}${path}` : `${root}${path}?${qs}`;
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

function parseJson<T>(text: string, status: number): SdkResult<T> {
  if (text.trim() === '') {
    return fail(createSdkError('parse', 'parse_error', 'Expected a JSON response body but the body was empty.', status));
  }
  try {
    return ok(JSON.parse(text) as T);
  } catch (cause) {
    return fail(createSdkError('parse', 'parse_error', `Failed to parse JSON response: ${describe(cause)}`, status, cause));
  }
}

function tryParse(text: string): unknown {
  if (text.trim() === '') {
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
    case 413:
      return 'payload_too_large';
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
  const code = pickString(body, 'code') ?? fallbackCode(response.status);
  const trimmed = text.trim();
  const message =
    pickString(body, 'message', 'detail', 'title') ??
    (body === null && trimmed !== '' ? trimmed.slice(0, MAX_MESSAGE_LENGTH) : undefined) ??
    (response.statusText !== '' ? response.statusText : `Request failed with status ${response.status}.`);
  const requestId = pickString(body, 'requestId') ?? response.headers.get(REQUEST_ID_HEADER) ?? undefined;
  return createSdkError('http', code, message, response.status, parsed, {
    requestId,
    retryAfterSeconds: retryAfterSeconds(response),
  });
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
