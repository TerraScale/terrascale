import type { NativeQueueHandle, QueueMessage } from './queue.js';
import { intInRange, MAX_QUEUE_BATCH, MAX_QUEUE_ERROR_LENGTH, MAX_QUEUE_RECEIVE, MAX_QUEUE_WAIT_MS, MAX_VISIBILITY_SECONDS } from './queue-payload.js';
import { fail, isRetryable, ok, type SdkError, type SdkResult } from './result.js';
import { pause } from './retry.js';
import type { QueueLeaseRef } from './types-queues.js';

export type QueueDecision = 'ack' | 'retry' | { readonly retryDelayMs: number };

export type QueueHandler<T> = (message: QueueMessage<T>) => QueueDecision | void | Promise<QueueDecision | void>;

export interface QueueConsumeOptions {
  readonly signal?: AbortSignal;
  readonly concurrency?: number;
  readonly waitMs?: number;
  readonly visibilitySeconds?: number;
  readonly autoExtend?: boolean;
  readonly maxMessages?: number;
  readonly prefetch?: number;
  readonly maxAckBatch?: number;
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

interface HeldEntry<T> {
  readonly message: QueueMessage<T>;
  nextExtendAt: number;
  extending: boolean;
  leaseLost: boolean;
  removed: boolean;
}

const DEFAULT_WAIT_MS = 20_000;
const MIN_BACKOFF_MS = 250;
const MAX_BACKOFF_MS = 30_000;
const MAX_RETRY_DELAY_MS = 300_000;
const EXTEND_RETRY_MS = 2_000;
const MIN_EXTEND_MS = 500;
const FALLBACK_EXTEND_MS = 5_000;

function defaultRetryDelay(attempt: number): number {
  return Math.min(MAX_RETRY_DELAY_MS, 1000 * 2 ** Math.max(0, Math.min(attempt - 1, 16)));
}

function retryDelayFor(options: QueueConsumeOptions, message: QueueMessage<unknown>, cause: unknown): number {
  const configured = options.retryDelayMs;
  const value = configured === undefined ? defaultRetryDelay(message.attempt) : typeof configured === 'number' ? configured : configured(message, cause);
  return Number.isFinite(value) && value > 0 ? Math.floor(value) : 0;
}

function formatErrorText(cause: unknown): string {
  const raw = cause instanceof Error ? cause.message || cause.name : typeof cause === 'string' ? cause : String(cause);
  return raw.length > MAX_QUEUE_ERROR_LENGTH ? raw.slice(0, MAX_QUEUE_ERROR_LENGTH) : raw;
}

function aborted(signal: AbortSignal | undefined): boolean {
  return signal?.aborted === true;
}

function nextExtendTime(expiresAt: string, nowMs: number): number {
  const exp = Date.parse(expiresAt);
  if (!Number.isFinite(exp)) {
    return nowMs + FALLBACK_EXTEND_MS;
  }
  const remaining = exp - nowMs;
  return nowMs + Math.max(MIN_EXTEND_MS, Math.floor(remaining / 2));
}

class LeaseTracker<T> {
  readonly #queue: NativeQueueHandle<T>;
  readonly #visibilitySeconds: number | undefined;
  readonly #onError: ((error: SdkError) => void) | undefined;
  readonly #entries = new Set<HeldEntry<T>>();
  #timer: ReturnType<typeof setTimeout> | undefined;
  #scheduledAt = Number.POSITIVE_INFINITY;
  #stopped = false;

  constructor(queue: NativeQueueHandle<T>, options: QueueConsumeOptions) {
    this.#queue = queue;
    this.#visibilitySeconds = options.visibilitySeconds;
    this.#onError = options.onError;
  }

  track(message: QueueMessage<T>): HeldEntry<T> {
    const entry: HeldEntry<T> = {
      message,
      nextExtendAt: nextExtendTime(message.expiresAt, Date.now()),
      extending: false,
      leaseLost: false,
      removed: false,
    };
    this.#entries.add(entry);
    this.#ensureTimer(entry.nextExtendAt);
    return entry;
  }

  release(entry: HeldEntry<T>): void {
    entry.removed = true;
    this.#entries.delete(entry);
    if (this.#entries.size === 0 && this.#timer !== undefined) {
      clearTimeout(this.#timer);
      this.#timer = undefined;
      this.#scheduledAt = Number.POSITIVE_INFINITY;
    }
  }

  stop(): void {
    this.#stopped = true;
    this.#entries.clear();
    if (this.#timer !== undefined) {
      clearTimeout(this.#timer);
      this.#timer = undefined;
      this.#scheduledAt = Number.POSITIVE_INFINITY;
    }
  }

  #ensureTimer(targetAt: number): void {
    if (this.#stopped || targetAt >= this.#scheduledAt) {
      return;
    }
    if (this.#timer !== undefined) {
      clearTimeout(this.#timer);
    }
    this.#scheduledAt = targetAt;
    const delay = Math.max(0, targetAt - Date.now());
    this.#timer = setTimeout(() => {
      this.#timer = undefined;
      this.#scheduledAt = Number.POSITIVE_INFINITY;
      this.#sweep();
    }, delay);
  }

  #sweep(): void {
    if (this.#stopped) {
      return;
    }
    const nowMs = Date.now();
    let earliest = Number.POSITIVE_INFINITY;
    for (const entry of this.#entries) {
      if (entry.removed || entry.leaseLost || entry.extending) {
        continue;
      }
      if (entry.nextExtendAt <= nowMs) {
        entry.extending = true;
        const opts = this.#visibilitySeconds === undefined ? undefined : { visibilitySeconds: this.#visibilitySeconds };
        void this.#queue.extend(entry.message, opts).then((result) => {
          entry.extending = false;
          if (this.#stopped || entry.removed) {
            return;
          }
          if (result.ok) {
            const after = Date.now();
            entry.nextExtendAt = result.data.expiresAt != null
              ? nextExtendTime(result.data.expiresAt, after)
              : after + FALLBACK_EXTEND_MS;
            this.#ensureTimer(entry.nextExtendAt);
          } else if (result.error.code === 'lease_lost') {
            entry.leaseLost = true;
            this.release(entry);
          } else {
            this.#onError?.(result.error);
            entry.nextExtendAt = Date.now() + EXTEND_RETRY_MS;
            this.#ensureTimer(entry.nextExtendAt);
          }
        });
      } else if (entry.nextExtendAt < earliest) {
        earliest = entry.nextExtendAt;
      }
    }
    if (earliest !== Number.POSITIVE_INFINITY) {
      this.#ensureTimer(earliest);
    }
  }
}

class AckBatcher<T> {
  readonly #queue: NativeQueueHandle<T>;
  readonly #maxBatch: number;
  readonly #counters: Counters;
  readonly #onError: ((error: SdkError) => void) | undefined;
  readonly #pending: QueueLeaseRef[] = [];
  #scheduled = false;
  #inFlight: Promise<void> | null = null;

  constructor(queue: NativeQueueHandle<T>, maxBatch: number, counters: Counters, onError: ((error: SdkError) => void) | undefined) {
    this.#queue = queue;
    this.#maxBatch = maxBatch;
    this.#counters = counters;
    this.#onError = onError;
  }

  enqueue(ref: QueueLeaseRef): void {
    this.#pending.push(ref);
    if (this.#pending.length >= this.#maxBatch) {
      this.#kick();
    } else if (!this.#scheduled) {
      this.#scheduled = true;
      queueMicrotask(() => {
        this.#scheduled = false;
        this.#kick();
      });
    }
  }

  async drain(): Promise<void> {
    while (this.#pending.length > 0 || this.#inFlight !== null) {
      if (this.#inFlight !== null) {
        await this.#inFlight;
      } else {
        this.#kick();
      }
    }
  }

  #kick(): void {
    if (this.#inFlight !== null || this.#pending.length === 0) {
      return;
    }
    this.#inFlight = this.#flushLoop().finally(() => {
      this.#inFlight = null;
      if (this.#pending.length > 0) {
        this.#kick();
      }
    });
  }

  async #flushLoop(): Promise<void> {
    while (this.#pending.length > 0) {
      const count = Math.min(this.#maxBatch, this.#pending.length);
      if (count === 1) {
        const ref = this.#pending.shift()!;
        const result = await this.#queue.ack(ref);
        if (result.ok) {
          this.#counters.acknowledged++;
        } else if (result.error.code === 'lease_lost') {
          this.#counters.leaseLost++;
        } else {
          this.#onError?.(result.error);
        }
        continue;
      }
      const batch = this.#pending.splice(0, count);
      const result = await this.#queue.ackBatch(batch);
      if (result.ok) {
        this.#counters.acknowledged += result.data.acknowledged;
        this.#counters.leaseLost += result.data.lost.length;
      } else if (result.error.code === 'lease_lost') {
        this.#counters.leaseLost += batch.length;
      } else {
        this.#onError?.(result.error);
      }
    }
  }
}

export async function consumeQueue<T>(
  queue: NativeQueueHandle<T>,
  handler: QueueHandler<T>,
  options: QueueConsumeOptions = {},
): Promise<SdkResult<QueueConsumeSummary>> {
  const problem =
    intInRange('concurrency', options.concurrency, 1, MAX_QUEUE_RECEIVE) ??
    intInRange('waitMs', options.waitMs, 0, MAX_QUEUE_WAIT_MS) ??
    intInRange('visibilitySeconds', options.visibilitySeconds, 1, MAX_VISIBILITY_SECONDS) ??
    intInRange('maxMessages', options.maxMessages, 1, Number.MAX_SAFE_INTEGER) ??
    intInRange('prefetch', options.prefetch, 0, MAX_QUEUE_RECEIVE) ??
    intInRange('maxAckBatch', options.maxAckBatch, 1, MAX_QUEUE_BATCH);
  if (problem !== null) {
    return fail(problem);
  }
  const signal = options.signal;
  const concurrency = options.concurrency ?? 1;
  const waitMs = options.waitMs ?? DEFAULT_WAIT_MS;
  const limitTotal = options.maxMessages ?? Number.POSITIVE_INFINITY;
  const maxAckBatch = options.maxAckBatch ?? MAX_QUEUE_BATCH;
  const prefetch = options.prefetch ?? (limitTotal === 1 ? 0 : Math.min(MAX_QUEUE_RECEIVE, concurrency));
  const autoExtend = options.autoExtend !== false;
  const counters: Counters = { received: 0, acknowledged: 0, retried: 0, failed: 0, leaseLost: 0 };
  const tracker = autoExtend ? new LeaseTracker<T>(queue, options) : null;
  const acker = new AckBatcher<T>(queue, maxAckBatch, counters, options.onError);

  const prefetched: HeldEntry<T>[] = [];
  let head = 0;
  let running = 0;
  let dispatching = false;
  let stopped = false;
  let failure: SdkError | null = null;
  let wakeFetch: (() => void) | null = null;
  let wakeDone: (() => void) | null = null;

  const notifyFetch = (): void => {
    const fn = wakeFetch;
    if (fn !== null) {
      wakeFetch = null;
      fn();
    }
  };

  const notifyDone = (): void => {
    const fn = wakeDone;
    if (fn !== null) {
      wakeDone = null;
      fn();
    }
  };

  const queueLen = (): number => prefetched.length - head;

  const popEntry = (): HeldEntry<T> | undefined => {
    if (head >= prefetched.length) {
      return undefined;
    }
    const entry = prefetched[head]!;
    prefetched[head] = undefined as unknown as HeldEntry<T>;
    head++;
    if (head === prefetched.length) {
      prefetched.length = 0;
      head = 0;
    } else if (head > 64 && head * 2 >= prefetched.length) {
      prefetched.splice(0, head);
      head = 0;
    }
    return entry;
  };

  const finishEntry = (entry: HeldEntry<T>): void => {
    tracker?.release(entry);
    running--;
    dispatch();
    notifyFetch();
    if (running === 0 && (stopped || aborted(signal) || (counters.received >= limitTotal && queueLen() === 0))) {
      notifyDone();
    }
  };

  const runEntry = (entry: HeldEntry<T>): void => {
    const message = entry.message;
    let outcome: QueueDecision | void | Promise<QueueDecision | void> = undefined;
    let thrown = false;
    let cause: unknown;
    try {
      outcome = handler(message);
    } catch (error) {
      thrown = true;
      cause = error;
    }
    if (!thrown && (outcome === undefined || outcome === 'ack')) {
      acker.enqueue(message);
      finishEntry(entry);
      return;
    }
    if (!thrown && (outcome === 'retry' || (typeof outcome === 'object' && outcome !== null && !(outcome instanceof Promise)))) {
      const delayMs = typeof outcome === 'object' ? Math.max(0, Math.floor((outcome as { readonly retryDelayMs: number }).retryDelayMs)) : 0;
      void message.retry(delayMs === 0 ? {} : { delayMs }).then((result) => {
        if (result.ok) {
          counters.retried++;
        } else if (result.error.code === 'lease_lost') {
          counters.leaseLost++;
        } else {
          options.onError?.(result.error);
        }
        finishEntry(entry);
      });
      return;
    }
    if (thrown) {
      counters.failed++;
      options.onHandlerError?.(cause, message as QueueMessage<unknown>);
      const delayMs = retryDelayFor(options, message as QueueMessage<unknown>, cause);
      const error = formatErrorText(cause);
      void message.retry(delayMs === 0 ? { error } : { delayMs, error }).then((result) => {
        if (result.ok) {
          counters.retried++;
        } else if (result.error.code === 'lease_lost') {
          counters.leaseLost++;
        } else {
          options.onError?.(result.error);
        }
        finishEntry(entry);
      });
      return;
    }
    void Promise.resolve(outcome).then(
      (decision) => {
        if (decision === 'retry' || (typeof decision === 'object' && decision !== null)) {
          const delayMs = typeof decision === 'object' ? Math.max(0, Math.floor(decision.retryDelayMs)) : 0;
          return message.retry(delayMs === 0 ? {} : { delayMs }).then((result) => {
            if (result.ok) {
              counters.retried++;
            } else if (result.error.code === 'lease_lost') {
              counters.leaseLost++;
            } else {
              options.onError?.(result.error);
            }
          });
        }
        acker.enqueue(message);
        return undefined;
      },
      (error: unknown) => {
        counters.failed++;
        options.onHandlerError?.(error, message as QueueMessage<unknown>);
        const delayMs = retryDelayFor(options, message as QueueMessage<unknown>, error);
        const text = formatErrorText(error);
        return message.retry(delayMs === 0 ? { error: text } : { delayMs, error: text }).then((result) => {
          if (result.ok) {
            counters.retried++;
          } else if (result.error.code === 'lease_lost') {
            counters.leaseLost++;
          } else {
            options.onError?.(result.error);
          }
        });
      },
    ).finally(() => finishEntry(entry));
  };

  const dispatch = (): void => {
    if (dispatching) {
      return;
    }
    dispatching = true;
    try {
      while (!stopped && !aborted(signal) && running < concurrency) {
        const entry = popEntry();
        if (entry === undefined) {
          return;
        }
        if (entry.leaseLost) {
          counters.leaseLost++;
          continue;
        }
        running++;
        runEntry(entry);
      }
    } finally {
      dispatching = false;
    }
  };

  const targetBuffer = concurrency + prefetch;
  let backoff = MIN_BACKOFF_MS;
  try {
    while (!stopped && !aborted(signal) && counters.received < limitTotal) {
      const held = running + queueLen();
      const room = Math.min(MAX_QUEUE_RECEIVE, targetBuffer - held, limitTotal - counters.received);
      if (room <= 0) {
        await new Promise<void>((resolve) => {
          wakeFetch = resolve;
        });
        continue;
      }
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
      const messages = received.data;
      if (aborted(signal)) {
        break;
      }
      for (let i = 0; i < messages.length; i++) {
        const message = messages[i]!;
        counters.received++;
        const entry: HeldEntry<T> = tracker !== null
          ? tracker.track(message)
          : { message, nextExtendAt: 0, extending: false, leaseLost: false, removed: false };
        prefetched.push(entry);
      }
      dispatch();
    }
    if (aborted(signal) || failure !== null) {
      stopped = true;
      while (true) {
        const unstarted = popEntry();
        if (unstarted === undefined) {
          break;
        }
        tracker?.release(unstarted);
      }
    }
    while (running > 0 || (!stopped && queueLen() > 0)) {
      dispatch();
      if (running === 0) {
        break;
      }
      await new Promise<void>((resolve) => {
        wakeDone = resolve;
      });
    }
    stopped = true;
    await acker.drain();
  } finally {
    tracker?.stop();
  }
  return failure === null ? ok({ ...counters }) : fail(failure);
}
