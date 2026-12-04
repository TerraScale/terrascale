import type { OpenResponse } from './http.js';
import { createSdkError, isRetryable, type SdkError, type SdkResult } from './result.js';
import type { CollectionChangeEvent } from './types.js';

export interface SubscribeOptions {
  readonly lastEventId?: string;
  readonly afterSeq?: number;
  readonly reconnect?: boolean;
  readonly reconnectDelayMs?: number;
  readonly maxReconnectAttempts?: number;
  readonly signal?: AbortSignal;
  readonly headers?: HeadersInit;
}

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
      if (this.#data.length > 0 || this.#event !== undefined) {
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

export function toChangeEvent<T>(sse: ServerSentEvent, fallbackId: string | undefined): CollectionChangeEvent<T> | null {
  let raw: unknown;
  try {
    raw = sse.data.trim() === '' ? {} : JSON.parse(sse.data);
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
  const idMatch = EVENT_ID_PATTERN.exec(eventId);
  const document = body['document'];
  return {
    eventId,
    seq: typeof body['seq'] === 'number' ? body['seq'] : Number(idMatch?.[1] ?? 0),
    hlc: idMatch?.[2] ?? exactHlc(sse.data, body['hlc']),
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

const EVENT_ID_PATTERN = /^([0-9]+):([0-9]+)$/;
const HLC_PATTERN = /"hlc"\s*:\s*(?:"([0-9]+)"|([0-9]+))/;
const MAX_BACKOFF_MS = 30_000;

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

function backoffMs(error: SdkError, attempts: number, baseMs: number): number {
  if (error.retryAfterSeconds !== undefined && error.retryAfterSeconds > 0) {
    return Math.min(error.retryAfterSeconds * 1000, MAX_BACKOFF_MS);
  }
  return Math.min(baseMs * 2 ** Math.min(attempts, 16), MAX_BACKOFF_MS);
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
        const { response, release } = opened.data;
        const body = response.body;
        if (body === null) {
          release();
          this.#error = createSdkError('parse', 'invalid_event_stream', 'The event stream response had no body.', response.status);
          break;
        }
        this.#error = null;
        const reader = body.getReader();
        const parser = new SseParser();
        const cancelRead = (): void => {
          reader.cancel().catch(() => undefined);
        };
        signal.addEventListener('abort', cancelRead, { once: true });
        let overflowed = false;
        try {
          while (!overflowed) {
            let chunk: ReadableStreamReadResult<Uint8Array>;
            try {
              chunk = await reader.read();
            } catch {
              break;
            }
            const events = chunk.done ? parser.flush() : parser.push(chunk.value);
            for (const sse of events) {
              delayMs = sse.retry ?? delayMs;
              if (sse.id !== undefined && sse.id !== '') {
                this.#lastEventId = sse.id;
              }
              const change = toChangeEvent<T>(sse, this.#lastEventId);
              if (change === null) {
                continue;
              }
              if (change.eventType === 'overflow') {
                if (change.eventId !== '') {
                  this.#lastEventId = change.eventId;
                }
                overflowed = true;
                yield change;
                break;
              }
              attempts = 0;
              yield change;
            }
            if (chunk.done) {
              break;
            }
          }
        } finally {
          signal.removeEventListener('abort', cancelRead);
          release();
          await reader.cancel().catch(() => undefined);
        }
        if (overflowed || signal.aborted || !reconnect || attempts >= maxAttempts) {
          break;
        }
        attempts++;
        await sleep(delayMs, signal);
      }
    } finally {
      this.#closed = true;
      this.#release();
    }
  }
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
