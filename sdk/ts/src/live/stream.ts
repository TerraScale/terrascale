import type { OpenResponse } from '../http.js';
import { overflowError } from '../realtime.js';
import { SseParser, type ServerSentEvent } from '../sse.js';
import { createSdkError, type SdkError } from '../result.js';

export type StreamOutcome =
  | { readonly kind: 'ended'; readonly error: SdkError; readonly delivered: boolean; readonly retryMs: number | undefined; readonly shutdown: boolean }
  | { readonly kind: 'resync'; readonly delivered: boolean }
  | { readonly kind: 'terminal'; readonly status: 'error' | 'closed'; readonly error: SdkError }
  | { readonly kind: 'aborted' };

export type LiveEventHandler = (event: string, data: string, delivered: boolean, retryMs: number | undefined) => StreamOutcome | null;

function idleError(idleMs: number | null): SdkError {
  return createSdkError('timeout', 'idle_timeout', `No data or heartbeat received on the live stream for ${idleMs ?? 0}ms.`);
}

export async function consumeLiveStream(
  opened: OpenResponse,
  signal: AbortSignal,
  idleMs: number | null,
  onEvent: LiveEventHandler,
  onChunk?: () => void,
): Promise<StreamOutcome> {
  const { response, release, classify } = opened;
  const body = response.body;
  if (body === null) {
    release();
    const error = createSdkError('parse', 'invalid_event_stream', 'The live stream response had no body.', response.status);
    return { kind: 'ended', error, delivered: false, retryMs: undefined, shutdown: false };
  }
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
    if (idleMs !== null && Number.isFinite(idleMs) && idleMs > 0) {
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
  let delivered = false;
  let retryMs: number | undefined;
  try {
    for (;;) {
      let chunk: ReadableStreamReadResult<Uint8Array>;
      arm();
      try {
        chunk = await reader.read();
      } catch (cause) {
        if (signal.aborted) {
          return { kind: 'aborted' };
        }
        const error = idled ? idleError(idleMs) : classify(cause);
        return { kind: 'ended', error, delivered, retryMs, shutdown: false };
      } finally {
        disarm();
      }
      if (signal.aborted) {
        return { kind: 'aborted' };
      }
      if (idled) {
        return { kind: 'ended', error: idleError(idleMs), delivered, retryMs, shutdown: false };
      }
      onChunk?.();
      const events = chunk.done ? parser.flush() : parser.push(chunk.value);
      for (let index = 0; index < events.length; index++) {
        const sse = events[index] as ServerSentEvent;
        if (signal.aborted) {
          return { kind: 'aborted' };
        }
        retryMs = sse.retry ?? retryMs;
        const outcome = onEvent(sse.event, sse.data, delivered, retryMs);
        if (sse.event === 'live') {
          delivered = true;
        }
        if (outcome !== null) {
          return outcome;
        }
      }
      if (parser.overflowed) {
        return { kind: 'terminal', status: 'error', error: overflowError(parser) };
      }
      if (chunk.done) {
        const error = createSdkError('network', 'stream_ended', 'The live stream ended.');
        return { kind: 'ended', error, delivered, retryMs, shutdown: false };
      }
    }
  } finally {
    disarm();
    signal.removeEventListener('abort', cancelRead);
    release();
    await reader.cancel().catch(() => undefined);
  }
}
