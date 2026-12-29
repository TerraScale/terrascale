import { callbackError } from './http-errors.js';
import type { OpenResponse } from './http.js';
import { createSdkError, type SdkError } from './result.js';
import { DEFAULT_MAX_EVENT_BYTES, MIN_EVENT_BYTES, SseParser, type ServerSentEvent } from './sse.js';

export const DEFAULT_IDLE_TIMEOUT_MS = 60_000;

export const DEFAULT_RECONNECT_DELAY_MS = 1000;

export const MAX_RECONNECT_DELAY_MS = 30_000;

export type StreamEnd =
  | { readonly kind: 'aborted' }
  | { readonly kind: 'dropped'; readonly error: SdkError }
  | { readonly kind: 'oversized'; readonly error: SdkError }
  | { readonly kind: 'fatal'; readonly error: SdkError };

const ABORTED: StreamEnd = { kind: 'aborted' };

export function resolveIdle(value: number | null | undefined): number | null {
  if (value === undefined) {
    return DEFAULT_IDLE_TIMEOUT_MS;
  }
  return value === null || !Number.isFinite(value) || value <= 0 ? null : value;
}

export function resolveEventLimit(value: number | undefined, owner: string): number | SdkError {
  if (value === undefined) {
    return DEFAULT_MAX_EVENT_BYTES;
  }
  if (Number.isSafeInteger(value) && value >= MIN_EVENT_BYTES) {
    return value;
  }
  return createSdkError(
    'invalid',
    'validation_error',
    `${owner}.maxEventBytes must be an integer of at least ${MIN_EVENT_BYTES} bytes, the smallest event limit the server accepts; got ${String(value)}.`,
  );
}

export function reconnects(error: SdkError): boolean {
  switch (error.kind) {
    case 'network':
    case 'timeout':
      return true;
    case 'http': {
      const status = error.status;
      if (status === null) {
        return error.retryable === true;
      }
      return status >= 500 || status === 408 || status === 425 || status === 429;
    }
    case 'aborted':
    case 'parse':
    case 'invalid':
      return false;
  }
}

export function reconnectDelay(attempt: number, baseMs: number, maxMs: number, error: SdkError | null): number {
  const hinted = error?.retryAfterSeconds;
  if (hinted !== undefined && hinted > 0) {
    return Math.min(hinted * 1000, maxMs);
  }
  return Math.random() * Math.min(maxMs, baseMs * 2 ** Math.min(attempt, 16));
}

export function overflowError(parser: SseParser, label: string): SdkError {
  return createSdkError(
    'parse',
    'event_too_large',
    `An event on the ${label} exceeded the ${parser.maxLength}-byte limit; raise ${label === 'live stream' ? 'LiveSessionOptions' : 'SubscribeOptions'}.maxEventBytes to accept larger events. Reconnecting with backoff.`,
  );
}

export type StreamConsumeResult<TStop> = StreamEnd | { readonly kind: 'stopped'; readonly value: TStop };

export interface EventChunkReader {
  nextChunk(): Promise<readonly ServerSentEvent[] | StreamEnd>;
  close(): Promise<void>;
}

export function openEventChunks(
  opened: OpenResponse,
  signal: AbortSignal,
  idleMs: number | null,
  label: string,
  maxEventBytes: number,
  onChunk?: () => void,
): EventChunkReader | StreamEnd {
  const { response, release, classify } = opened;
  const body = response.body;
  if (body === null) {
    release();
    const message = `This runtime cannot stream response bodies, so the ${label} cannot be read.`;
    return { kind: 'fatal', error: createSdkError('invalid', 'unsupported_runtime', message, response.status) };
  }
  let reader: ReadableStreamDefaultReader<Uint8Array>;
  try {
    reader = body.getReader();
  } catch (cause) {
    release();
    return { kind: 'dropped', error: callbackError('The response body could not be read', cause) };
  }
  const parser = new SseParser(maxEventBytes);
  const events: ServerSentEvent[] = [];
  const cancel = (): void => {
    reader.cancel().catch(() => undefined);
  };
  let idled = false;
  let reading = false;
  let closed = false;
  let pendingDone = false;
  let pendingOverflow = false;
  let lastActivityAt = idleMs !== null ? Date.now() : 0;
  let timer: ReturnType<typeof setTimeout> | undefined;
  const armIdleTimer = (delayMs: number): void => {
    timer = setTimeout(() => {
      timer = undefined;
      if (!reading) {
        return;
      }
      const elapsed = Date.now() - lastActivityAt;
      if (elapsed >= (idleMs as number)) {
        idled = true;
        cancel();
        return;
      }
      armIdleTimer((idleMs as number) - elapsed);
    }, delayMs);
  };
  signal.addEventListener('abort', cancel, { once: true });
  return {
    async nextChunk(): Promise<readonly ServerSentEvent[] | StreamEnd> {
      for (;;) {
        if (signal.aborted) {
          return ABORTED;
        }
        if (pendingOverflow) {
          return { kind: 'oversized', error: overflowError(parser, label) };
        }
        if (pendingDone) {
          return { kind: 'dropped', error: createSdkError('network', 'stream_ended', `The ${label} ended.`) };
        }
        if (idleMs !== null) {
          lastActivityAt = Date.now();
          reading = true;
          if (timer === undefined) {
            armIdleTimer(idleMs);
          }
        }
        let chunk: ReadableStreamReadResult<Uint8Array>;
        try {
          chunk = await reader.read();
        } catch (cause) {
          return signal.aborted ? ABORTED : { kind: 'dropped', error: idled ? idleError(idleMs, label) : classify(cause) };
        } finally {
          reading = false;
        }
        if (signal.aborted) {
          return ABORTED;
        }
        if (idled) {
          return { kind: 'dropped', error: idleError(idleMs, label) };
        }
        if (idleMs !== null) {
          lastActivityAt = Date.now();
        }
        if (onChunk !== undefined) {
          onChunk();
        }
        events.length = 0;
        if (chunk.done) {
          parser.flushInto(events);
        } else {
          parser.pushInto(chunk.value, events);
        }
        if (events.length > 0) {
          pendingOverflow = parser.overflowed;
          pendingDone = chunk.done;
          return events;
        }
        if (parser.overflowed) {
          return { kind: 'oversized', error: overflowError(parser, label) };
        }
        if (chunk.done) {
          return { kind: 'dropped', error: createSdkError('network', 'stream_ended', `The ${label} ended.`) };
        }
      }
    },
    async close(): Promise<void> {
      if (closed) {
        return;
      }
      closed = true;
      if (timer !== undefined) {
        clearTimeout(timer);
      }
      signal.removeEventListener('abort', cancel);
      release();
      await reader.cancel().catch(() => undefined);
    },
  };
}

export async function consumeEventStream<TStop>(
  opened: OpenResponse,
  signal: AbortSignal,
  idleMs: number | null,
  label: string,
  maxEventBytes: number,
  onEvent: (sse: ServerSentEvent) => TStop | null,
  onChunk?: () => void,
  onChunkEnd?: () => void,
): Promise<StreamConsumeResult<TStop>> {
  const stream = openEventChunks(opened, signal, idleMs, label, maxEventBytes, onChunk);
  if ('kind' in stream) {
    return stream;
  }
  try {
    for (;;) {
      const step = await stream.nextChunk();
      if (!Array.isArray(step)) {
        return step as StreamEnd;
      }
      for (let index = 0; index < step.length; index++) {
        const stop = onEvent(step[index] as ServerSentEvent);
        if (stop !== null) {
          if (onChunkEnd !== undefined) {
            onChunkEnd();
          }
          return { kind: 'stopped', value: stop };
        }
        if (signal.aborted) {
          return ABORTED;
        }
      }
      if (onChunkEnd !== undefined) {
        onChunkEnd();
      }
    }
  } finally {
    await stream.close();
  }
}

export async function* readEventStream(
  opened: OpenResponse,
  signal: AbortSignal,
  idleMs: number | null,
  label: string,
  maxEventBytes: number,
  onChunk?: () => void,
): AsyncGenerator<ServerSentEvent, StreamEnd, undefined> {
  const stream = openEventChunks(opened, signal, idleMs, label, maxEventBytes, onChunk);
  if ('kind' in stream) {
    return stream;
  }
  try {
    for (;;) {
      const step = await stream.nextChunk();
      if (!Array.isArray(step)) {
        return step as StreamEnd;
      }
      for (let index = 0; index < step.length; index++) {
        yield step[index] as ServerSentEvent;
        if (signal.aborted) {
          return ABORTED;
        }
      }
    }
  } finally {
    await stream.close();
  }
}

function idleError(idleMs: number | null, label: string): SdkError {
  return createSdkError('timeout', 'idle_timeout', `No data or heartbeat received on the ${label} for ${idleMs ?? 0}ms.`);
}
