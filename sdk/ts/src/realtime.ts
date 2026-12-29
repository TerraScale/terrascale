import {
  DEFAULT_RECONNECT_DELAY_MS,
  MAX_RECONNECT_DELAY_MS,
  openEventChunks,
  reconnectDelay,
  reconnects,
  resolveEventLimit,
  resolveIdle,
  type StreamEnd,
} from './event-stream.js';
import { invalidHeadersError, isHeaderValue } from './http-errors.js';
import type { OpenResponse, RequestPath, Transport } from './http.js';
import { createSdkError, fail, ok, type SdkError, type SdkResult } from './result.js';
import { pause } from './retry.js';
import { eventIdHlc, parseEventId, topLevelHlc, type ServerSentEvent } from './sse.js';
import type { CollectionChangeEvent } from './types.js';
import type { RealtimeDocumentEvent } from './types-data.js';

export interface SubscribeOptions {
  readonly lastEventId?: string;
  readonly afterSeq?: number;
  readonly events?: readonly RealtimeDocumentEvent[];
  readonly documentId?: string;
  readonly reconnect?: boolean;
  readonly resync?: boolean;
  readonly reconnectDelayMs?: number;
  readonly maxReconnectAttempts?: number;
  readonly idleTimeoutMs?: number | null;
  readonly maxEventBytes?: number;
  readonly signal?: AbortSignal;
  readonly headers?: HeadersInit;
  readonly onOpen?: () => void;
}

export { DEFAULT_IDLE_TIMEOUT_MS } from './event-stream.js';

export { DEFAULT_MAX_EVENT_BYTES, MAX_SSE_LINE_LENGTH, MIN_EVENT_BYTES, parseEventId, SseParser, type ParsedEventId, type ServerSentEvent } from './sse.js';

export type SubscriptionOpener = (lastEventId: string | undefined, signal: AbortSignal) => Promise<SdkResult<OpenResponse>>;

type MutableChange<T> = { -readonly [K in keyof CollectionChangeEvent<T>]: CollectionChangeEvent<T>[K] };

export function toChangeEvent<T>(sse: ServerSentEvent, fallbackId: string | undefined): CollectionChangeEvent<T> | null {
  const data = sse.data;
  if (data.length === 0) {
    return null;
  }
  const first = data.charCodeAt(0);
  if (first === 91) {
    return null;
  }
  if (first !== 123 && data.trim() === '') {
    return null;
  }
  let raw: unknown;
  try {
    raw = JSON.parse(data);
  } catch {
    return null;
  }
  if (typeof raw !== 'object' || raw === null || Array.isArray(raw)) {
    return null;
  }
  const body = raw as {
    eventType?: unknown;
    lastEventId?: unknown;
    seq?: unknown;
    hlc?: unknown;
    document?: unknown;
    opId?: unknown;
    originNode?: unknown;
    database?: unknown;
    collection?: unknown;
    documentId?: unknown;
    timestamp?: unknown;
    documentOmitted?: unknown;
    reason?: unknown;
  };
  const declared = sse.event;
  const rawType = body.eventType;
  const eventType = declared !== '' && declared !== 'message' ? declared : (typeof rawType === 'string' ? rawType : '');
  const overflow = eventType === 'overflow';
  const rawLastId = overflow ? body.lastEventId : undefined;
  const payloadId = typeof rawLastId === 'string' ? rawLastId : '';
  const eventId = payloadId !== '' ? payloadId : (sse.id ?? fallbackId ?? '');
  const rawSeq = body.seq;
  const seq = typeof rawSeq === 'number' ? rawSeq : Number(parseEventId(eventId)?.seq ?? 0);
  const hlc = eventIdHlc(eventId) ?? exactHlc(data, body.hlc);
  const document = body.document;
  const rawOpId = body.opId;
  const opId = typeof rawOpId === 'string' ? rawOpId : '';
  const rawOrigin = body.originNode;
  const originNode = typeof rawOrigin === 'string' ? rawOrigin : '';
  const type = eventType === '' ? 'message' : eventType;
  const rawDb = body.database;
  const database = typeof rawDb === 'string' ? rawDb : '';
  const rawCol = body.collection;
  const collection = typeof rawCol === 'string' ? rawCol : '';
  const rawDocId = body.documentId;
  const documentId = typeof rawDocId === 'string' ? rawDocId : '';
  const rawTs = body.timestamp;
  const timestamp = typeof rawTs === 'string' ? rawTs : '';
  const rawOmitted = body.documentOmitted;
  const omitted = typeof rawOmitted === 'string' ? rawOmitted : '';
  const change: MutableChange<T> =
    document === undefined || omitted !== ''
      ? { eventId, seq, hlc, opId, originNode, eventType: type, database, collection, documentId, timestamp }
      : { eventId, seq, hlc, opId, originNode, eventType: type, database, collection, documentId, document: document as T | null, timestamp };
  if (omitted !== '') {
    change.documentOmitted = omitted;
  }
  if (overflow) {
    const rawReason = body.reason;
    change.overflowReason = typeof rawReason === 'string' ? rawReason : '';
  }
  return change;
}

function exactHlc(data: string, parsed: unknown): string {
  const exact = topLevelHlc(data);
  if (exact !== undefined) {
    return exact;
  }
  if (typeof parsed === 'string') {
    return parsed;
  }
  return parsed === undefined || parsed === null ? '0' : String(parsed);
}

interface Termination {
  readonly event: string;
  readonly reason: string;
  readonly lastEventId: string | undefined;
}

function toTermination(sse: ServerSentEvent): Termination | null {
  const event = sse.event;
  if (event !== 'shutdown' && event !== 'revoked' && event !== 'closed') {
    return null;
  }
  let body: unknown;
  try {
    body = JSON.parse(sse.data);
  } catch {
    body = null;
  }
  const record = typeof body === 'object' && body !== null && !Array.isArray(body) ? (body as Record<string, unknown>) : {};
  const reason = typeof record['reason'] === 'string' && record['reason'] !== '' ? record['reason'] : event;
  const lastEventId = typeof record['lastEventId'] === 'string' && record['lastEventId'] !== '' ? record['lastEventId'] : undefined;
  return { event, reason, lastEventId };
}

function terminationError(termination: Termination): SdkError {
  switch (termination.event) {
    case 'shutdown':
      return createSdkError('network', 'server_shutting_down', `The server is shutting down (${termination.reason}).`);
    case 'revoked':
      return createSdkError('http', termination.reason, `The event stream was revoked (${termination.reason}).`, 401);
    default:
      return createSdkError('http', termination.reason, `The event stream was closed (${termination.reason}).`, 404);
  }
}

export function subscribeTo<T>(
  transport: Transport,
  path: RequestPath,
  options: SubscribeOptions,
  resumable: boolean,
): CollectionSubscription<T> {
  const limit = resolveEventLimit(options.maxEventBytes, 'SubscribeOptions');
  const maxEventBytes = typeof limit === 'number' ? String(limit) : undefined;
  return new CollectionSubscription<T>((lastEventId, signal) => {
    let headers: Headers;
    try {
      headers = new Headers(options.headers);
    } catch {
      return Promise.resolve(fail(invalidHeadersError(options.headers)));
    }
    if (resumable && lastEventId !== undefined && lastEventId !== '' && isHeaderValue(lastEventId)) {
      headers.set('last-event-id', lastEventId);
    }
    const afterSeq = resumable && lastEventId === undefined && options.afterSeq !== undefined ? String(options.afterSeq) : undefined;
    const events = options.events === undefined || options.events.length === 0 ? undefined : options.events.join(',');
    const documentId = options.documentId === undefined || options.documentId === '' ? undefined : options.documentId;
    return transport.stream({
      method: 'GET',
      path,
      query: { afterSeq, events, documentId, maxEventBytes },
      accept: 'text/event-stream',
      options: { signal, headers, maxAttempts: 1 },
    });
  }, options, () => transport.refreshToken());
}


export class CollectionSubscription<T = Record<string, unknown>> implements AsyncIterable<CollectionChangeEvent<T>> {
  readonly #open: SubscriptionOpener;
  readonly #options: SubscribeOptions;
  readonly #reauth: (() => Promise<boolean>) | undefined;
  readonly #controller = new AbortController();
  #lastEventId: string | undefined;
  #error: SdkError | null = null;
  #closed = false;
  #started = false;
  #detach: (() => void) | undefined;
  readonly #ready: Promise<boolean>;
  #resolveReady: ((opened: boolean) => void) | undefined;

  constructor(open: SubscriptionOpener, options: SubscribeOptions = {}, reauth?: () => Promise<boolean>) {
    this.#open = open;
    this.#options = options;
    this.#reauth = reauth;
    this.#lastEventId = options.lastEventId;
    this.#ready = new Promise<boolean>((resolve) => {
      this.#resolveReady = resolve;
    });
    if (options.signal !== undefined) {
      if (options.signal.aborted) {
        this.#closed = true;
        this.#controller.abort(options.signal.reason);
        this.#signalReady(false);
      } else {
        const signal = options.signal;
        const onAbort = (): void => this.close();
        signal.addEventListener('abort', onAbort, { once: true });
        this.#detach = () => signal.removeEventListener('abort', onAbort);
      }
    }
  }

  get ready(): Promise<boolean> {
    return this.#ready;
  }

  #signalReady(opened: boolean): void {
    const resolve = this.#resolveReady;
    this.#resolveReady = undefined;
    resolve?.(opened);
  }

  get lastEventId(): string | undefined {
    return this.#lastEventId || undefined;
  }

  get error(): SdkError | null {
    return this.#error;
  }

  get closed(): boolean {
    return this.#closed;
  }

  close(): void {
    this.#closed = true;
    this.#controller.abort();
    this.#signalReady(false);
    this.#release();
  }

  async *results(): AsyncGenerator<SdkResult<CollectionChangeEvent<T>>, void, undefined> {
    for await (const change of this) {
      yield ok(change);
    }
    const error = this.#error;
    if (error !== null && !this.#controller.signal.aborted) {
      yield fail(error);
    }
  }

  #release(): void {
    const detach = this.#detach;
    this.#detach = undefined;
    detach?.();
  }

  [Symbol.asyncIterator](): AsyncIterator<CollectionChangeEvent<T>> {
    if (this.#started) {
      throw new Error('A collection subscription can only be iterated once.');
    }
    this.#started = true;
    const signal = this.#controller.signal;
    const reconnect = this.#options.reconnect ?? true;
    const maxAttempts = this.#options.maxReconnectAttempts ?? Number.POSITIVE_INFINITY;
    const resync = reconnect && maxAttempts > 0 && this.#options.resync !== false;
    const idleMs = resolveIdle(this.#options.idleTimeoutMs);
    let delayMs = validDelay(this.#options.reconnectDelayMs);
    let attempts = 0;
    let refreshed = false;
    let strike = false;
    let resynced: CollectionChangeEvent<T> | null = null;
    const limit = resolveEventLimit(this.#options.maxEventBytes, 'SubscribeOptions');
    let stream: ReturnType<typeof openEventChunks> | null = null;
    let chunk: readonly ServerSentEvent[] | null = null;
    let chunkIndex = 0;
    let failure: SdkError | null = null;
    let fatal = false;
    let done = false;
    let closing = false;
    let pendingResyncClose = false;
    const finish = async (): Promise<IteratorResult<CollectionChangeEvent<T>>> => {
      if (!done) {
        done = true;
        if (stream !== null && !('kind' in stream)) {
          const active = stream;
          stream = null;
          await active.close();
        }
        this.#closed = true;
        this.#signalReady(false);
        this.#release();
      }
      return { value: undefined, done: true };
    };
    const nextEvent = async (): Promise<IteratorResult<CollectionChangeEvent<T>>> => {
      if (done) {
        return { value: undefined, done: true };
      }
      if (typeof limit !== 'number') {
        this.#error = limit;
        return finish();
      }
      try {
        for (;;) {
          if (pendingResyncClose) {
            pendingResyncClose = false;
            if (signal.aborted) {
              return finish();
            }
            if (strike) {
              strike = false;
              attempts = 0;
              this.#error = null;
            }
          }
          if (chunk !== null) {
            while (chunkIndex < chunk.length) {
              if (signal.aborted) {
                return finish();
              }
              const sse = chunk[chunkIndex++] as ServerSentEvent;
              if (sse.retry !== undefined) {
                delayMs = validDelay(sse.retry);
              }
              if (sse.id !== undefined && sse.id !== '') {
                this.#lastEventId = sse.id;
              }
              const termination = toTermination(sse);
              if (termination !== null) {
                if (termination.lastEventId !== undefined) {
                  this.#lastEventId = termination.lastEventId;
                }
                failure = terminationError(termination);
                fatal = termination.event !== 'shutdown';
                chunk = null;
                break;
              }
              const change = toChangeEvent<T>(sse, this.#lastEventId);
              if (change === null) {
                continue;
              }
              if (change.eventType === 'overflow') {
                chunk = null;
                if (resync) {
                  resynced = change;
                  this.#lastEventId = '';
                  break;
                }
                if (change.eventId !== '') {
                  this.#lastEventId = change.eventId;
                }
                fatal = true;
                closing = true;
                return { value: change, done: false };
              }
              refreshed = false;
              if (strike) {
                strike = false;
                attempts = 0;
                this.#error = null;
              }
              return { value: change, done: false };
            }
            if (chunk !== null) {
              chunk = null;
            } else {
              if (stream !== null && !('kind' in stream)) {
                const active = stream;
                stream = null;
                await active.close();
              }
              if (closing) {
                return finish();
              }
              if (signal.aborted) {
                return finish();
              }
              this.#error = failure;
              if (fatal) {
                if (failure?.status !== 401 || refreshed || this.#reauth === undefined || !(await this.#reauth()) || signal.aborted) {
                  return finish();
                }
                refreshed = true;
                await pause(reconnectDelay(0, delayMs, MAX_RECONNECT_DELAY_MS, null), signal);
              } else {
                this.#error = failure ?? createSdkError('network', 'stream_ended', 'The event stream ended.');
                if (!reconnect || attempts >= maxAttempts) {
                  return finish();
                }
                await pause(reconnectDelay(attempts++, delayMs, MAX_RECONNECT_DELAY_MS, null), signal);
              }
              continue;
            }
          }
          if (stream !== null && !('kind' in stream)) {
            const step = await stream.nextChunk();
            if (Array.isArray(step)) {
              chunk = step;
              chunkIndex = 0;
              continue;
            }
            const end = step as StreamEnd;
            const active = stream;
            stream = null;
            await active.close();
            if (end.kind !== 'aborted') {
              failure = end.error;
              fatal = end.kind === 'fatal';
            }
            if (end.kind === 'oversized') {
              strike = true;
            }
            if (signal.aborted) {
              return finish();
            }
            this.#error = failure;
            if (fatal) {
              if (failure?.status !== 401 || refreshed || this.#reauth === undefined || !(await this.#reauth()) || signal.aborted) {
                return finish();
              }
              refreshed = true;
              await pause(reconnectDelay(0, delayMs, MAX_RECONNECT_DELAY_MS, null), signal);
            } else {
              this.#error = failure ?? createSdkError('network', 'stream_ended', 'The event stream ended.');
              if (!reconnect || attempts >= maxAttempts) {
                return finish();
              }
              await pause(reconnectDelay(attempts++, delayMs, MAX_RECONNECT_DELAY_MS, null), signal);
            }
            continue;
          }
          if (signal.aborted) {
            return finish();
          }
          failure = null;
          fatal = false;
          const opened = await this.#open(this.#lastEventId, signal);
          if (signal.aborted) {
            if (opened.ok) {
              await discard(opened.data);
            }
            return finish();
          }
          if (!opened.ok) {
            this.#error = opened.error;
            if (!reconnect || attempts >= maxAttempts || !reconnects(opened.error)) {
              return finish();
            }
            await pause(reconnectDelay(attempts++, delayMs, MAX_RECONNECT_DELAY_MS, opened.error), signal);
            continue;
          }
          if (!strike) {
            attempts = 0;
            this.#error = null;
          }
          this.#signalReady(true);
          try {
            this.#options.onOpen?.();
          } catch {}
          if (resynced !== null) {
            const change = resynced;
            resynced = null;
            stream = openEventChunks(opened.data, signal, idleMs, 'event stream', limit);
            if ('kind' in stream) {
              if (stream.kind !== 'aborted') {
                failure = stream.error;
                fatal = stream.kind === 'fatal';
              }
              if (stream.kind === 'oversized') {
                strike = true;
              }
              stream = null;
            }
            pendingResyncClose = true;
            return { value: change, done: false };
          }
          const openedStream = openEventChunks(opened.data, signal, idleMs, 'event stream', limit);
          if ('kind' in openedStream) {
            if (openedStream.kind !== 'aborted') {
              failure = openedStream.error;
              fatal = openedStream.kind === 'fatal';
            }
            if (openedStream.kind === 'oversized') {
              strike = true;
            }
            if (signal.aborted) {
              return finish();
            }
            this.#error = failure;
            if (fatal) {
              if (failure?.status !== 401 || refreshed || this.#reauth === undefined || !(await this.#reauth()) || signal.aborted) {
                return finish();
              }
              refreshed = true;
              await pause(reconnectDelay(0, delayMs, MAX_RECONNECT_DELAY_MS, null), signal);
            } else {
              this.#error = failure ?? createSdkError('network', 'stream_ended', 'The event stream ended.');
              if (!reconnect || attempts >= maxAttempts) {
                return finish();
              }
              await pause(reconnectDelay(attempts++, delayMs, MAX_RECONNECT_DELAY_MS, null), signal);
            }
            continue;
          }
          stream = openedStream;
        }
      } catch (err) {
        await finish();
        throw err;
      }
    };
    const self = this;
    return {
      next(): Promise<IteratorResult<CollectionChangeEvent<T>>> {
        if (!done && !pendingResyncClose && chunk !== null && !signal.aborted) {
          while (chunkIndex < chunk.length) {
            const sse = chunk[chunkIndex++] as ServerSentEvent;
            if (sse.retry !== undefined) {
              delayMs = validDelay(sse.retry);
            }
            if (sse.id !== undefined && sse.id !== '') {
              self.#lastEventId = sse.id;
            }
            const ev = sse.event;
            if (ev === 'shutdown' || ev === 'revoked' || ev === 'closed') {
              chunkIndex--;
              return nextEvent();
            }
            const change = toChangeEvent<T>(sse, self.#lastEventId);
            if (change === null) {
              continue;
            }
            if (change.eventType === 'overflow') {
              chunk = null;
              if (resync) {
                resynced = change;
                self.#lastEventId = '';
                return nextEvent();
              }
              if (change.eventId !== '') {
                self.#lastEventId = change.eventId;
              }
              fatal = true;
              closing = true;
              return Promise.resolve({ value: change, done: false });
            }
            refreshed = false;
            if (strike) {
              strike = false;
              attempts = 0;
              self.#error = null;
            }
            return Promise.resolve({ value: change, done: false });
          }
          chunk = null;
        }
        return nextEvent();
      },
      return(): Promise<IteratorResult<CollectionChangeEvent<T>>> {
        return finish();
      },
    };
  }
}

async function discard(opened: OpenResponse): Promise<void> {
  opened.release();
  await opened.response.body?.cancel().catch(() => undefined);
}

function validDelay(raw: number | undefined): number {
  return raw !== undefined && Number.isFinite(raw) && raw >= 0 ? raw : DEFAULT_RECONNECT_DELAY_MS;
}
