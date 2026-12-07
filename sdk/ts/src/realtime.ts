import { describe, type OpenResponse, type RequestPath, type Transport } from './http.js';
import { createSdkError, fail, isRetryable, type SdkError, type SdkResult } from './result.js';
import { eventIdHlc, parseEventId, SseParser, topLevelHlc, type ServerSentEvent } from './sse.js';
import type { CollectionChangeEvent } from './types.js';
import type { RealtimeDocumentEvent } from './types-data.js';

export interface SubscribeOptions {
  readonly lastEventId?: string;
  readonly afterSeq?: number;
  readonly events?: readonly RealtimeDocumentEvent[];
  readonly documentId?: string;
  readonly reconnect?: boolean;
  readonly reconnectDelayMs?: number;
  readonly maxReconnectAttempts?: number;
  readonly idleTimeoutMs?: number | null;
  readonly signal?: AbortSignal;
  readonly headers?: HeadersInit;
}

export const DEFAULT_IDLE_TIMEOUT_MS = 60_000;

export { MAX_SSE_LINE_LENGTH, parseEventId, SseParser, type ParsedEventId, type ServerSentEvent } from './sse.js';

export type SubscriptionOpener = (lastEventId: string | undefined, signal: AbortSignal) => Promise<SdkResult<OpenResponse>>;

function stringField(body: Readonly<Record<string, unknown>>, key: string): string {
  const value = body[key];
  return typeof value === 'string' ? value : '';
}

function blankData(data: string): boolean {
  const first = data.charCodeAt(0);
  if (first === 123 || first === 91) {
    return false;
  }
  return data.trim() === '';
}

type MutableChange<T> = { -readonly [K in keyof CollectionChangeEvent<T>]: CollectionChangeEvent<T>[K] };

export function toChangeEvent<T>(sse: ServerSentEvent, fallbackId: string | undefined): CollectionChangeEvent<T> | null {
  const data = sse.data;
  if (blankData(data)) {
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
  const body = raw as Record<string, unknown>;
  const declared = sse.event;
  const eventType = declared !== '' && declared !== 'message' ? declared : stringField(body, 'eventType');
  const overflow = eventType === 'overflow';
  const payloadId = overflow ? stringField(body, 'lastEventId') : '';
  const eventId = payloadId !== '' ? payloadId : (sse.id ?? fallbackId ?? '');
  const rawSeq = body['seq'];
  const seq = typeof rawSeq === 'number' ? rawSeq : Number(parseEventId(eventId)?.seq ?? 0);
  const hlc = eventIdHlc(eventId) ?? exactHlc(data, body['hlc']);
  const document = body['document'];
  const opId = stringField(body, 'opId');
  const originNode = stringField(body, 'originNode');
  const type = eventType === '' ? 'message' : eventType;
  const database = stringField(body, 'database');
  const collection = stringField(body, 'collection');
  const documentId = stringField(body, 'documentId');
  const timestamp = stringField(body, 'timestamp');
  const change: MutableChange<T> =
    document === undefined
      ? { eventId, seq, hlc, opId, originNode, eventType: type, database, collection, documentId, timestamp }
      : { eventId, seq, hlc, opId, originNode, eventType: type, database, collection, documentId, document: document as T | null, timestamp };
  if (overflow) {
    change.overflowReason = stringField(body, 'reason');
  }
  return change;
}

const MAX_BACKOFF_MS = 30_000;
const TERMINATION_EVENTS: ReadonlySet<string> = new Set(['shutdown', 'revoked', 'closed']);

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

function backoffMs(error: SdkError | null, attempts: number, baseMs: number): number {
  if (error !== null && error.retryAfterSeconds !== undefined && error.retryAfterSeconds > 0) {
    return Math.min(error.retryAfterSeconds * 1000, MAX_BACKOFF_MS);
  }
  return Math.min(baseMs * 2 ** Math.min(attempts, 16), MAX_BACKOFF_MS);
}

interface Termination {
  readonly event: string;
  readonly reason: string;
  readonly lastEventId: string | undefined;
}

function toTermination(sse: ServerSentEvent): Termination | null {
  if (!TERMINATION_EVENTS.has(sse.event)) {
    return null;
  }
  let body: unknown;
  try {
    body = JSON.parse(sse.data);
  } catch {
    body = null;
  }
  const record = typeof body === 'object' && body !== null && !Array.isArray(body) ? (body as Record<string, unknown>) : {};
  const reason = typeof record['reason'] === 'string' && record['reason'] !== '' ? record['reason'] : sse.event;
  const lastEventId = typeof record['lastEventId'] === 'string' && record['lastEventId'] !== '' ? record['lastEventId'] : undefined;
  return { event: sse.event, reason, lastEventId };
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

function resolveIdle(value: number | null | undefined): number | null {
  if (value === undefined) {
    return DEFAULT_IDLE_TIMEOUT_MS;
  }
  return value === null || !Number.isFinite(value) || value <= 0 ? null : value;
}

export function subscribeTo<T>(
  transport: Transport,
  path: RequestPath,
  options: SubscribeOptions,
  resumable: boolean,
): CollectionSubscription<T> {
  return new CollectionSubscription<T>((lastEventId, signal) => {
    let headers: Headers;
    try {
      headers = new Headers(options.headers);
    } catch (cause) {
      return Promise.resolve(fail(createSdkError('invalid', 'invalid_request', `Failed to prepare request: ${describe(cause)}`, null, cause)));
    }
    const resume = resumable && lastEventId !== undefined && lastEventId !== '';
    if (resume) {
      headers.set('last-event-id', lastEventId);
    }
    const afterSeq = resumable && !resume && options.afterSeq !== undefined ? String(options.afterSeq) : undefined;
    const events = options.events === undefined || options.events.length === 0 ? undefined : options.events.join(',');
    const documentId = options.documentId === undefined || options.documentId === '' ? undefined : options.documentId;
    return transport.stream({
      method: 'GET',
      path,
      query: { afterSeq, events, documentId },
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

  constructor(open: SubscriptionOpener, options: SubscribeOptions = {}, reauth?: () => Promise<boolean>) {
    this.#open = open;
    this.#options = options;
    this.#reauth = reauth;
    this.#lastEventId = options.lastEventId;
    if (options.signal !== undefined) {
      if (options.signal.aborted) {
        this.#controller.abort(options.signal.reason);
      } else {
        const signal = options.signal;
        const onAbort = (): void => this.close();
        signal.addEventListener('abort', onAbort, { once: true });
        this.#detach = () => signal.removeEventListener('abort', onAbort);
      }
    }
  }

  get lastEventId(): string | undefined {
    return this.#lastEventId;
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
    this.#release();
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
    return this.#run();
  }

  async *#run(): AsyncGenerator<CollectionChangeEvent<T>, void, undefined> {
    const signal = this.#controller.signal;
    const reconnect = this.#options.reconnect ?? true;
    const maxAttempts = this.#options.maxReconnectAttempts ?? 10;
    const idleMs = resolveIdle(this.#options.idleTimeoutMs);
    let delayMs = validDelay(this.#options.reconnectDelayMs);
    let attempts = 0;
    let connectedAt = 0;
    let reauthed = false;
    try {
      while (!signal.aborted) {
        const opened = await this.#open(this.#lastEventId, signal);
        if (!opened.ok) {
          if (signal.aborted) {
            break;
          }
          this.#error = opened.error;
          if (!reconnect || attempts >= maxAttempts || !isRetryable(opened.error)) {
            break;
          }
          const waitMs = backoffMs(opened.error, attempts, delayMs);
          attempts++;
          await sleep(waitMs, signal);
          continue;
        }
        const { response, release, classify } = opened.data;
        const body = response.body;
        if (body === null) {
          release();
          this.#error = createSdkError('parse', 'invalid_event_stream', 'The event stream response had no body.', response.status);
          break;
        }
        this.#error = null;
        connectedAt = Date.now();
        const reader = body.getReader();
        const parser = new SseParser();
        let idled = false;
        let idleTimer: ReturnType<typeof setTimeout> | undefined;
        const disarm = (): void => {
          if (idleTimer !== undefined) {
            clearTimeout(idleTimer);
            idleTimer = undefined;
          }
        };
        const arm = (): void => {
          disarm();
          if (idleMs !== null) {
            idleTimer = setTimeout(() => {
              idled = true;
              reader.cancel().catch(() => undefined);
            }, idleMs);
          }
        };
        const cancelRead = (): void => {
          reader.cancel().catch(() => undefined);
        };
        signal.addEventListener('abort', cancelRead, { once: true });
        let terminal = false;
        let dropError: SdkError | null = null;
        try {
          let reading = true;
          while (reading && !terminal) {
            let chunk: ReadableStreamReadResult<Uint8Array>;
            arm();
            try {
              chunk = await reader.read();
            } catch (cause) {
              dropError = signal.aborted ? null : idled ? idleError(idleMs) : classify(cause);
              break;
            } finally {
              disarm();
            }
            if (idled) {
              dropError = idleError(idleMs);
              break;
            }
            const events = chunk.done ? parser.flush() : parser.push(chunk.value);
            for (const sse of events) {
              delayMs = sse.retry === undefined ? delayMs : validDelay(sse.retry);
              if (sse.id !== undefined && sse.id !== '') {
                this.#lastEventId = sse.id;
              }
              const termination = toTermination(sse);
              if (termination !== null) {
                if (termination.lastEventId !== undefined) {
                  this.#lastEventId = termination.lastEventId;
                }
                dropError = terminationError(termination);
                terminal = termination.event !== 'shutdown';
                reading = false;
                break;
              }
              const change = toChangeEvent<T>(sse, this.#lastEventId);
              if (change === null) {
                continue;
              }
              if (change.eventType === 'overflow') {
                if (change.eventId !== '') {
                  this.#lastEventId = change.eventId;
                }
                terminal = true;
                yield change;
                break;
              }
              attempts = 0;
              reauthed = false;
              yield change;
            }
            if (parser.overflowed && !terminal) {
              dropError = overflowError(parser);
              terminal = true;
            }
            if (chunk.done) {
              reading = false;
            }
          }
        } finally {
          disarm();
          signal.removeEventListener('abort', cancelRead);
          release();
          await reader.cancel().catch(() => undefined);
        }
        if (signal.aborted) {
          break;
        }
        if (terminal) {
          this.#error = dropError;
          if (dropError?.status !== 401 || reauthed || this.#reauth === undefined || !(await this.#reauth()) || signal.aborted) {
            break;
          }
          reauthed = true;
          continue;
        }
        this.#error = dropError ?? createSdkError('network', 'stream_ended', 'The event stream ended.');
        if (Date.now() - connectedAt >= MAX_BACKOFF_MS) {
          attempts = 0;
        }
        if (!reconnect || attempts >= maxAttempts) {
          break;
        }
        const waitMs = backoffMs(null, attempts, delayMs);
        attempts++;
        await sleep(waitMs, signal);
      }
    } finally {
      this.#closed = true;
      this.#release();
    }
  }
}

function validDelay(raw: number | undefined): number {
  return raw !== undefined && Number.isFinite(raw) && raw >= 0 ? raw : 1000;
}

export function overflowError(parser: SseParser): SdkError {
  return createSdkError(
    'parse',
    'event_too_large',
    `An event stream line or event exceeded ${parser.maxLength} characters; the stream was closed.`,
  );
}

function idleError(idleMs: number | null): SdkError {
  return createSdkError('timeout', 'idle_timeout', `No data or heartbeat received on the event stream for ${idleMs ?? 0}ms.`);
}

function sleep(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve) => {
    if (signal.aborted) {
      resolve();
      return;
    }
    const timer = setTimeout(() => {
      signal.removeEventListener('abort', onAbort);
      resolve();
    }, ms);
    const onAbort = (): void => {
      clearTimeout(timer);
      resolve();
    };
    signal.addEventListener('abort', onAbort, { once: true });
  });
}
