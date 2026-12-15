import type { QueueHandle, QueueMessage } from './queue.js';
import { intInRange, MAX_QUEUE_RECEIVE, MAX_QUEUE_WAIT_MS, MAX_VISIBILITY_SECONDS } from './queue-payload.js';
import { fail, isRetryable, ok, type SdkError, type SdkResult } from './result.js';
import { pause } from './retry.js';

export type QueueDecision = 'ack' | 'retry' | { readonly retryDelayMs: number };

export type QueueHandler<T> = (message: QueueMessage<T>) => QueueDecision | void | Promise<QueueDecision | void>;

export interface QueueConsumeOptions {
  readonly signal?: AbortSignal;
  readonly concurrency?: number;
  readonly waitMs?: number;
  readonly visibilitySeconds?: number;
  readonly autoExtend?: boolean;
  readonly maxMessages?: number;
  readonly retryDelayMs?: number | ((message: QueueMessage<unknown>, cause: unknown) => number);
  readonly onError?: (error: SdkError) => void;
  readonly onHandlerError?: (cause: unknown, message: QueueMessage<unknown>) => void;
}

export interface QueueConsumeSummary {
  readonly received: number;
  readonly acknowledged: number;
  readonly retried: number;
  readonly failed: number;
  readonly leaseLost: number;
}

interface Counters {
  received: number;
  acknowledged: number;
  retried: number;
  failed: number;
  leaseLost: number;
}

const DEFAULT_WAIT_MS = 20_000;
const MIN_BACKOFF_MS = 250;
const MAX_BACKOFF_MS = 30_000;
const MAX_RETRY_DELAY_MS = 300_000;
const EXTEND_RETRY_MS = 2_000;

function defaultRetryDelay(attempt: number): number {
  return Math.min(MAX_RETRY_DELAY_MS, 1000 * 2 ** Math.max(0, Math.min(attempt - 1, 16)));
}

function retryDelayFor(options: QueueConsumeOptions, message: QueueMessage<unknown>, cause: unknown): number {
  const configured = options.retryDelayMs;
  const value = configured === undefined ? defaultRetryDelay(message.attempt) : typeof configured === 'number' ? configured : configured(message, cause);
  return Number.isFinite(value) && value > 0 ? Math.floor(value) : 0;
}

function settled(counters: Counters, result: SdkResult<unknown>, onError: ((error: SdkError) => void) | undefined): boolean {
  if (result.ok) {
    return true;
  }
  if (result.error.code === 'lease_lost') {
    counters.leaseLost++;
  } else {
    onError?.(result.error);
  }
  return false;
}

function startExtender<T>(message: QueueMessage<T>, options: QueueConsumeOptions): () => void {
  let stopped = false;
  let timer: ReturnType<typeof setTimeout> | undefined;
  const schedule = (expiresAt: string): void => {
    const remaining = Date.parse(expiresAt) - Date.now();
    const delay = Number.isFinite(remaining) ? Math.max(500, Math.floor(remaining / 2)) : 5_000;
    timer = setTimeout(() => {
      void message.extend(options.visibilitySeconds === undefined ? {} : { visibilitySeconds: options.visibilitySeconds }).then((result) => {
        if (stopped) {
          return;
        }
        if (result.ok) {
          schedule(result.data.expiresAt ?? new Date(Date.now() + 2 * delay).toISOString());
        } else if (result.error.code === 'lease_lost') {
          stopped = true;
        } else {
          options.onError?.(result.error);
          schedule(new Date(Date.now() + EXTEND_RETRY_MS).toISOString());
        }
      });
    }, delay);
  };
  schedule(message.expiresAt);
  return () => {
    stopped = true;
    if (timer !== undefined) {
      clearTimeout(timer);
    }
  };
}

async function handle<T>(handler: QueueHandler<T>, message: QueueMessage<T>, counters: Counters, options: QueueConsumeOptions): Promise<void> {
  const stop = options.autoExtend === false ? null : startExtender(message, options);
  let decision: QueueDecision | void = undefined;
  let thrown = false;
  let cause: unknown;
  try {
    decision = await handler(message);
  } catch (error) {
    thrown = true;
    cause = error;
  } finally {
    stop?.();
  }
  if (thrown) {
    counters.failed++;
    options.onHandlerError?.(cause, message as QueueMessage<unknown>);
    const delayMs = retryDelayFor(options, message as QueueMessage<unknown>, cause);
    if (settled(counters, await message.retry(delayMs === 0 ? {} : { delayMs }), options.onError)) {
      counters.retried++;
    }
    return;
  }
  if (decision === 'retry' || (typeof decision === 'object' && decision !== null)) {
    const delayMs = typeof decision === 'object' ? Math.max(0, Math.floor(decision.retryDelayMs)) : 0;
    if (settled(counters, await message.retry(delayMs === 0 ? {} : { delayMs }), options.onError)) {
      counters.retried++;
    }
    return;
  }
  if (settled(counters, await message.ack(), options.onError)) {
    counters.acknowledged++;
  }
}

function aborted(signal: AbortSignal | undefined): boolean {
  return signal?.aborted === true;
}

function snapshot(counters: Counters): QueueConsumeSummary {
  return { ...counters };
}

export async function consumeQueue<T>(
  queue: QueueHandle<T>,
  handler: QueueHandler<T>,
  options: QueueConsumeOptions = {},
): Promise<SdkResult<QueueConsumeSummary>> {
  const problem =
    intInRange('concurrency', options.concurrency, 1, MAX_QUEUE_RECEIVE) ??
    intInRange('waitMs', options.waitMs, 0, MAX_QUEUE_WAIT_MS) ??
    intInRange('visibilitySeconds', options.visibilitySeconds, 1, MAX_VISIBILITY_SECONDS) ??
    intInRange('maxMessages', options.maxMessages, 1, Number.MAX_SAFE_INTEGER);
  if (problem !== null) {
    return fail(problem);
  }
  const signal = options.signal;
  const concurrency = options.concurrency ?? 1;
  const waitMs = options.waitMs ?? DEFAULT_WAIT_MS;
  const limitTotal = options.maxMessages ?? Number.POSITIVE_INFINITY;
  const counters: Counters = { received: 0, acknowledged: 0, retried: 0, failed: 0, leaseLost: 0 };
  const running = new Set<Promise<void>>();
  let backoff = MIN_BACKOFF_MS;
  let failure: SdkError | null = null;
  while (!aborted(signal) && counters.received < limitTotal) {
    if (running.size >= concurrency) {
      await Promise.race(running);
      continue;
    }
    const room = Math.min(concurrency - running.size, limitTotal - counters.received);
    const received = await queue.receive({
      limit: room,
      waitMs,
      ...(options.visibilitySeconds === undefined ? {} : { visibilitySeconds: options.visibilitySeconds }),
      ...(signal === undefined ? {} : { signal }),
    });
    if (!received.ok) {
      if (received.error.kind === 'aborted' || aborted(signal)) {
        break;
      }
      if (!isRetryable(received.error)) {
        failure = received.error;
        break;
      }
      options.onError?.(received.error);
      const wait = Math.max(backoff, (received.error.retryAfterSeconds ?? 0) * 1000);
      backoff = Math.min(MAX_BACKOFF_MS, backoff * 2);
      if (!(await pause(wait, signal))) {
        break;
      }
      continue;
    }
    backoff = MIN_BACKOFF_MS;
    for (const message of received.data) {
      counters.received++;
      const task = handle(handler, message, counters, options).finally(() => {
        running.delete(task);
      });
      running.add(task);
    }
  }
  await Promise.all(running);
  return failure === null ? ok(snapshot(counters)) : fail(failure);
}
