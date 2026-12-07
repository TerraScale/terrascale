import type { OpenResponse } from './http.js';
import { createSdkError, type SdkError } from './result.js';
import { SseParser, type ServerSentEvent } from './sse.js';

export const DEFAULT_IDLE_TIMEOUT_MS = 60_000;

export const DEFAULT_RECONNECT_DELAY_MS = 1000;

export const MAX_RECONNECT_DELAY_MS = 30_000;

export type StreamEnd =
  | { readonly kind: 'aborted' }
  | { readonly kind: 'dropped'; readonly error: SdkError }
  | { readonly kind: 'fatal'; readonly error: SdkError };

const ABORTED: StreamEnd = { kind: 'aborted' };

export function resolveIdle(value: number | null | undefined): number | null {
  if (value === undefined) {
    return DEFAULT_IDLE_TIMEOUT_MS;
  }
  return value === null || !Number.isFinite(value) || value <= 0 ? null : value;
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

export function overflowError(parser: SseParser): SdkError {
  return createSdkError(
    'parse',
    'event_too_large',
    `An event stream line or event exceeded ${parser.maxLength} characters; the stream was closed.`,
  );
}

export async function* readEventStream(
  opened: OpenResponse,
  signal: AbortSignal,
  idleMs: number | null,
  label: string,
  onChunk?: () => void,
): AsyncGenerator<ServerSentEvent, StreamEnd, undefined> {
  const { response, release, classify } = opened;
  const body = response.body;
  if (body === null) {
    release();
    const message = `This runtime cannot stream response bodies, so the ${label} cannot be read.`;
    return { kind: 'fatal', error: createSdkError('invalid', 'unsupported_runtime', message, response.status) };
  }
  const reader = body.getReader();
  const parser = new SseParser();
  const cancel = (): void => {
    reader.cancel().catch(() => undefined);
  };
  let idled = false;
  let timer: ReturnType<typeof setTimeout> | undefined;
  signal.addEventListener('abort', cancel, { once: true });
  try {
    for (;;) {
      if (idleMs !== null) {
        timer = setTimeout(() => {
          idled = true;
          cancel();
        }, idleMs);
      }
      let chunk: ReadableStreamReadResult<Uint8Array>;
      try {
        chunk = await reader.read();
      } catch (cause) {
        return signal.aborted ? ABORTED : { kind: 'dropped', error: idled ? idleError(idleMs, label) : classify(cause) };
      } finally {
        clearTimeout(timer);
      }
      if (signal.aborted) {
        return ABORTED;
      }
      if (idled) {
        return { kind: 'dropped', error: idleError(idleMs, label) };
      }
      onChunk?.();
      const events = chunk.done ? parser.flush() : parser.push(chunk.value);
      for (let index = 0; index < events.length; index++) {
        yield events[index] as ServerSentEvent;
        if (signal.aborted) {
          return ABORTED;
        }
      }
      if (parser.overflowed) {
        return { kind: 'fatal', error: overflowError(parser) };
      }
      if (chunk.done) {
        return { kind: 'dropped', error: createSdkError('network', 'stream_ended', `The ${label} ended.`) };
      }
    }
  } finally {
    clearTimeout(timer);
    signal.removeEventListener('abort', cancel);
    release();
    await reader.cancel().catch(() => undefined);
  }
}

function idleError(idleMs: number | null, label: string): SdkError {
  return createSdkError('timeout', 'idle_timeout', `No data or heartbeat received on the ${label} for ${idleMs ?? 0}ms.`);
}
