import type { OpenResponse, RequestPath, Transport } from './http.js';
import { createSdkError, isRetryable, type SdkError, type SdkResult } from './result.js';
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

export interface ServerSentEvent {
  readonly id: string | undefined;
  readonly event: string;
  readonly data: string;
  readonly retry: number | undefined;
}

export type SubscriptionOpener = (lastEventId: string | undefined, signal: AbortSignal) => Promise<SdkResult<OpenResponse>>;

export class SseParser {
  readonly #decoder = new TextDecoder('utf-8');
  #buffer = '';
  #id: string | undefined;
  #event: string | undefined;
  #data: string[] = [];
  #retry: number | undefined;

  push(chunk: Uint8Array | string): ServerSentEvent[] {
    this.#buffer += typeof chunk === 'string' ? chunk : this.#decoder.decode(chunk, { stream: true });
    return this.#drain(false);
  }

  flush(): ServerSentEvent[] {
    this.#buffer += this.#decoder.decode();
    const events = this.#drain(true);
    if (this.#buffer !== '') {
      this.#line(this.#buffer, events);
      this.#buffer = '';
    }
    return events;
  }

  #drain(final: boolean): ServerSentEvent[] {
    const events: ServerSentEvent[] = [];
    let start = 0;
    for (let index = 0; index < this.#buffer.length; index++) {
      const char = this.#buffer.charCodeAt(index);
      if (char !== 10 && char !== 13) {
        continue;
      }
      if (char === 13 && index === this.#buffer.length - 1 && !final) {
        break;
      }
      this.#line(this.#buffer.slice(start, index), events);
      if (char === 13 && this.#buffer.charCodeAt(index + 1) === 10) {
        index++;
      }
      start = index + 1;
    }
    this.#buffer = this.#buffer.slice(start);
    return events;
  }

  #line(line: string, events: ServerSentEvent[]): void {
    if (line === '') {
      if (this.#data.length > 0) {
        events.push({ id: this.#id, event: this.#event ?? 'message', data: this.#data.join('\n'), retry: this.#retry });
      }
      this.#event = undefined;
      this.#data = [];
      return;
    }
    if (line.startsWith(':')) {
      return;
    }
    const colon = line.indexOf(':');
    const field = colon < 0 ? line : line.slice(0, colon);
    let value = colon < 0 ? '' : line.slice(colon + 1);
    if (value.startsWith(' ')) {
      value = value.slice(1);
    }
    if (field === 'id') {
      this.#id = value;
    } else if (field === 'event') {
      this.#event = value;
    } else if (field === 'data') {
      this.#data.push(value);
    } else if (field === 'retry' && /^[0-9]+$/.test(value)) {
      this.#retry = Number(value);
    }
  }
}

export interface ParsedEventId {
  readonly nodeId: string | undefined;
  readonly restoreEpoch: number | undefined;
  readonly seq: string;
  readonly hlc: string | undefined;
}

const DIGITS = /^[0-9]+$/;

export function parseEventId(eventId: string): ParsedEventId | null {
  const parts = eventId.trim().split(':');
  if (parts.length >= 4) {
    const nodeId = parts.slice(0, -3).join(':');
    const [epoch, seq, hlc] = parts.slice(-3);
    if (nodeId === '' || epoch === undefined || seq === undefined || hlc === undefined) {
      return null;
    }
    return DIGITS.test(epoch) && DIGITS.test(seq) && DIGITS.test(hlc) ? { nodeId, restoreEpoch: Number(epoch), seq, hlc } : null;
  }
  if (parts.length === 3) {
    return null;
  }
  const [seq, hlc] = parts;
  if (seq === undefined || !DIGITS.test(seq) || (hlc !== undefined && !DIGITS.test(hlc))) {
    return null;
  }
  return { nodeId: undefined, restoreEpoch: undefined, seq, hlc };
}

export function toChangeEvent<T>(sse: ServerSentEvent, fallbackId: string | undefined): CollectionChangeEvent<T> | null {
  if (sse.data.trim() === '') {
    return null;
  }
  let raw: unknown;
  try {
    raw = JSON.parse(sse.data);
  } catch {
    return null;
  }
  if (typeof raw !== 'object' || raw === null || Array.isArray(raw)) {
    return null;
  }
  const body = raw as Record<string, unknown>;
  const text = (key: string): string => (typeof body[key] === 'string' ? (body[key] as string) : '');
  const eventType = sse.event !== '' && sse.event !== 'message' ? sse.event : text('eventType');
  const overflow = eventType === 'overflow';
  const payloadId = overflow && text('lastEventId') !== '' ? text('lastEventId') : undefined;
  const eventId = payloadId ?? sse.id ?? fallbackId ?? '';
  const parsedId = parseEventId(eventId);
  const document = body['document'];
  return {
    eventId,
    seq: typeof body['seq'] === 'number' ? body['seq'] : Number(parsedId?.seq ?? 0),
    hlc: parsedId?.hlc ?? exactHlc(sse.data, body['hlc']),
    opId: text('opId'),
    originNode: text('originNode'),
    eventType: eventType === '' ? 'message' : eventType,
    database: text('database'),
    collection: text('collection'),
    documentId: text('documentId'),
    ...(document === undefined ? {} : { document: document as T | null }),
    timestamp: text('timestamp'),
    ...(overflow ? { overflowReason: text('reason') } : {}),
  };
}

const HLC_PATTERN = /"hlc"\s*:\s*(?:"([0-9]+)"|([0-9]+))/;
const MAX_BACKOFF_MS = 30_000;
const TERMINATION_EVENTS: ReadonlySet<string> = new Set(['shutdown', 'revoked', 'closed']);

function exactHlc(data: string, parsed: unknown): string {
  const match = HLC_PATTERN.exec(data);
  if (match !== null) {
    return match[1] ?? match[2] ?? '0';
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
    const headers = new Headers(options.headers);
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
      options: { signal, headers },
    });
  }, options);
}

export class CollectionSubscription<T = Record<string, unknown>> implements AsyncIterable<CollectionChangeEvent<T>> {
  readonly #open: SubscriptionOpener;
  readonly #options: SubscribeOptions;
  readonly #controller = new AbortController();
  #lastEventId: string | undefined;
  #error: SdkError | null = null;
  #closed = false;
  #started = false;
  #detach: (() => void) | undefined;

  constructor(open: SubscriptionOpener, options: SubscribeOptions = {}) {
    this.#open = open;
    this.#options = options;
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
    let delayMs = this.#options.reconnectDelayMs ?? 1000;
    let attempts = 0;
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
              delayMs = sse.retry ?? delayMs;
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
              yield change;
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
          break;
        }
        this.#error = dropError ?? createSdkError('network', 'stream_ended', 'The event stream ended.');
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
