import type { NativeQueueHandle, QueueMessage } from './queue.js';
import { intInRange, MAX_QUEUE_BATCH, MAX_QUEUE_ERROR_LENGTH, MAX_QUEUE_RECEIVE, MAX_QUEUE_WAIT_MS, MAX_VISIBILITY_SECONDS } from './queue-payload.js';
import { fail, isRetryable, NON_RETRYABLE_CODES, ok, type SdkError, type SdkResult } from './result.js';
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
const MAX_ACK_IN_FLIGHT = 4;
const MAX_CONSUME_RECEIVERS = 4;
const MAX_CONSUME_AHEAD = 500;
const CONSUME_AHEAD_TIME_MS = 500;
const CONSUME_ACK_BATCH = 100;

function nowHighResMs(): number {
  return typeof performance !== 'undefined' && typeof performance.now === 'function' ? performance.now() : Date.now();
}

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

function nextExtendTime(expiresAt: string, nowMs: number, visibilitySeconds?: number): number {
  const exp = Date.parse(expiresAt);
  const capMs = visibilitySeconds === undefined ? Number.POSITIVE_INFINITY : visibilitySeconds * 500;
  if (!Number.isFinite(exp)) {
    return nowMs + Math.min(FALLBACK_EXTEND_MS, Math.max(MIN_EXTEND_MS, capMs));
  }
  const remaining = exp - nowMs;
  const half = Math.floor(remaining / 2);
  return nowMs + Math.max(MIN_EXTEND_MS, Math.min(half, capMs));
}

function isTransientReceiveError(error: SdkError): boolean {
  if (isRetryable(error)) {
    return true;
  }
  if (NON_RETRYABLE_CODES.has(error.code)) {
    return false;
  }
  return error.kind === 'network' || error.kind === 'timeout' || (error.kind === 'http' && (error.status === 429 || error.status === 502 || error.status === 503 || error.status === 504));
}

function safeRetryDelayMs(raw: number): number {
  return Number.isFinite(raw) && raw > 0 ? Math.floor(raw) : 0;
}

function isThenable(value: unknown): value is PromiseLike<QueueDecision | void> {
  return typeof value === 'object' && value !== null && typeof (value as { readonly then?: unknown }).then === 'function';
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
      nextExtendAt: nextExtendTime(message.expiresAt, Date.now(), this.#visibilitySeconds),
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
        void this.#queue.extend(entry.message, opts).then(
          (result) => {
            entry.extending = false;
            if (this.#stopped || entry.removed) {
              return;
            }
            if (result.ok) {
              const after = Date.now();
              entry.nextExtendAt =
                result.data.expiresAt != null
                  ? nextExtendTime(result.data.expiresAt, after, this.#visibilitySeconds)
                  : after + Math.min(FALLBACK_EXTEND_MS, this.#visibilitySeconds === undefined ? FALLBACK_EXTEND_MS : Math.max(MIN_EXTEND_MS, this.#visibilitySeconds * 500));
              this.#ensureTimer(entry.nextExtendAt);
            } else if (result.error.code === 'lease_lost') {
              entry.leaseLost = true;
              this.release(entry);
            } else {
              this.#onError?.(result.error);
              entry.nextExtendAt = Date.now() + EXTEND_RETRY_MS;
              this.#ensureTimer(entry.nextExtendAt);
            }
          },
          () => {
            entry.extending = false;
          },
        );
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
  readonly #drainWaiters: (() => void)[] = [];
  #scheduled = false;
  #inFlight = 0;
  #draining = false;

  constructor(queue: NativeQueueHandle<T>, maxBatch: number, counters: Counters, onError: ((error: SdkError) => void) | undefined) {
    this.#queue = queue;
    this.#maxBatch = maxBatch;
    this.#counters = counters;
    this.#onError = onError;
  }

  enqueue(ref: QueueLeaseRef): void {
    this.#pending.push(ref);
    if (this.#inFlight === 0) {
      if (!this.#scheduled) {
        this.#scheduled = true;
        queueMicrotask(() => {
          this.#scheduled = false;
          this.#kick();
        });
      }
      return;
    }
    if (this.#inFlight < MAX_ACK_IN_FLIGHT && this.#pending.length >= CONSUME_ACK_BATCH) {
      this.#kick();
    }
  }

  async drain(): Promise<void> {
    this.#draining = true;
    this.#kick();
    if (this.#pending.length === 0 && this.#inFlight === 0) {
      return;
    }
    await new Promise<void>((resolve) => {
      this.#drainWaiters.push(resolve);
    });
  }

  #notifyDrain(): void {
    if (this.#pending.length > 0 || this.#inFlight > 0) {
      return;
    }
    const waiters = this.#drainWaiters.splice(0, this.#drainWaiters.length);
    for (let i = 0; i < waiters.length; i++) {
      waiters[i]!();
    }
  }

  #kick(): void {
    while (this.#pending.length > 0 && this.#inFlight < MAX_ACK_IN_FLIGHT) {
      if (this.#inFlight > 0 && !this.#draining && this.#pending.length < CONSUME_ACK_BATCH) {
        break;
      }
      const count = Math.min(this.#maxBatch, this.#pending.length);
      this.#inFlight++;
      if (count === 1) {
        const ref = this.#pending.shift()!;
        void this.#queue.ack(ref).then((result) => {
          if (result.ok) {
            this.#counters.acknowledged++;
          } else if (result.error.code === 'lease_lost') {
            this.#counters.leaseLost++;
          } else {
            this.#onError?.(result.error);
          }
        }).finally(() => {
          this.#inFlight--;
          this.#kick();
          this.#notifyDrain();
        });
      } else {
        const batch = this.#pending.splice(0, count);
        void this.#queue.ackBatch(batch).then((result) => {
          if (result.ok) {
            this.#counters.acknowledged += result.data.acknowledged;
            this.#counters.leaseLost += result.data.lost.length;
          } else if (result.error.code === 'lease_lost') {
            this.#counters.leaseLost += batch.length;
          } else {
            this.#onError?.(result.error);
          }
        }).finally(() => {
          this.#inFlight--;
          this.#kick();
          this.#notifyDrain();
        });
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
    intInRange('concurrency', options.concurrency, 1, MAX_QUEUE_BATCH) ??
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
  const fixed = options.prefetch !== undefined || limitTotal === 1;
  const base = fixed
    ? concurrency + (options.prefetch ?? 0)
    : concurrency + Math.min(concurrency, MAX_QUEUE_RECEIVE);
  const ceiling = fixed ? base : Math.max(base, MAX_CONSUME_AHEAD);
  const batch = MAX_QUEUE_RECEIVE;
  const autoExtend = options.autoExtend !== false;
  const counters: Counters = { received: 0, acknowledged: 0, retried: 0, failed: 0, leaseLost: 0 };
  const tracker = autoExtend ? new LeaseTracker<T>(queue, options) : null;
  const acker = new AckBatcher<T>(queue, maxAckBatch, counters, options.onError);

  const prefetched: HeldEntry<T>[] = [];
  let head = 0;
  let running = 0;
  let dispatching = false;
  let stopped = false;
  let recvStopped = false;
  let failure: SdkError | null = null;
  let receiveReserved = 0;
  let receiveInFlightMain = false;
  let extraInFlight = 0;
  let backlog = false;
  let handlerAvgMs = 0;
  let wakeMain: (() => void) | null = null;
  const wakeExtras: (() => void)[] = [];
  let wakeDone: (() => void) | null = null;
  let wakeDrainRecv: (() => void) | null = null;
  let backoff = MIN_BACKOFF_MS;
  let backoffUntil = 0;
  const released: QueueMessage<T>[] = [];

  const capacity = (): number => {
    if (handlerAvgMs <= 0 || ceiling === base) {
      return base;
    }
    const ahead = Math.floor((concurrency * CONSUME_AHEAD_TIME_MS) / handlerAvgMs);
    return Math.min(Math.max(ahead, base), ceiling);
  };

  const observeHandler = (spentMs: number): void => {
    const next = Math.max(spentMs, 0.001);
    if (handlerAvgMs <= 0) {
      handlerAvgMs = next;
    } else if (next < handlerAvgMs) {
      handlerAvgMs = Math.max(handlerAvgMs - (handlerAvgMs - next) / 8, 0.001);
    } else {
      handlerAvgMs = handlerAvgMs + (next - handlerAvgMs) / 2;
    }
  };

  const queueLen = (): number => prefetched.length - head;

  const reserveSlots = (): number => {
    const held = running + queueLen() + receiveReserved;
    const cap = capacity();
    const rawTake = Math.min(batch, cap - held);
    if (rawTake <= 0 || (held > 0 && rawTake < Math.min(batch, Math.ceil(cap / 2)))) {
      return 0;
    }
    const remaining = limitTotal - counters.received - receiveReserved;
    if (remaining <= 0) {
      return 0;
    }
    return Math.min(rawTake, remaining);
  };

  const notifyMain = (): void => {
    const fn = wakeMain;
    if (fn !== null) {
      wakeMain = null;
      fn();
    }
  };

  const notifyExtra = (force = false): void => {
    if ((!force && !backlog) || wakeExtras.length === 0) {
      return;
    }
    const fns = wakeExtras.splice(0, wakeExtras.length);
    for (let i = 0; i < fns.length; i++) {
      fns[i]!();
    }
  };

  const notifyAllReceivers = (): void => {
    notifyMain();
    notifyExtra(recvStopped || stopped || aborted(signal) || counters.received >= limitTotal);
    const drain = wakeDrainRecv;
    if (drain !== null && !receiveInFlightMain && extraInFlight === 0) {
      wakeDrainRecv = null;
      drain();
    }
  };

  const notifyDone = (): void => {
    const fn = wakeDone;
    if (fn !== null) {
      wakeDone = null;
      fn();
    }
  };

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
    notifyMain();
    notifyExtra();
    if (running === 0 && (stopped || aborted(signal) || (counters.received >= limitTotal && queueLen() === 0))) {
      notifyDone();
      notifyAllReceivers();
    }
  };

  const runEntry = (entry: HeldEntry<T>): void => {
    const message = entry.message;
    const started = nowHighResMs();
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
      observeHandler(nowHighResMs() - started);
      if (entry.leaseLost) {
        counters.leaseLost++;
      } else {
        acker.enqueue(message);
      }
      finishEntry(entry);
      return;
    }
    if (!thrown && (outcome === 'retry' || (typeof outcome === 'object' && outcome !== null && !isThenable(outcome)))) {
      observeHandler(nowHighResMs() - started);
      if (entry.leaseLost) {
        counters.leaseLost++;
        finishEntry(entry);
        return;
      }
      const delayMs = typeof outcome === 'object' ? safeRetryDelayMs((outcome as { readonly retryDelayMs: number }).retryDelayMs) : 0;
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
      observeHandler(nowHighResMs() - started);
      counters.failed++;
      options.onHandlerError?.(cause, message as QueueMessage<unknown>);
      if (entry.leaseLost) {
        counters.leaseLost++;
        finishEntry(entry);
        return;
      }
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
    const pending = outcome as PromiseLike<QueueDecision | void>;
    void pending.then(
      (decision) => {
        observeHandler(nowHighResMs() - started);
        if (entry.leaseLost) {
          counters.leaseLost++;
          return undefined;
        }
        if (decision === 'retry' || (typeof decision === 'object' && decision !== null)) {
          const delayMs = typeof decision === 'object' ? safeRetryDelayMs(decision.retryDelayMs) : 0;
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
        observeHandler(nowHighResMs() - started);
        counters.failed++;
        options.onHandlerError?.(error, message as QueueMessage<unknown>);
        if (entry.leaseLost) {
          counters.leaseLost++;
          return undefined;
        }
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
    ).then(() => finishEntry(entry), () => finishEntry(entry));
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
      if (running === 0 && (stopped || aborted(signal) || (counters.received >= limitTotal && queueLen() === 0))) {
        notifyDone();
        notifyAllReceivers();
      }
    }
  };

  const releaseMessages = async (messages: readonly QueueMessage<T>[]): Promise<void> => {
    if (messages.length === 0) {
      return;
    }
    let next = 0;
    const width = Math.min(8, messages.length);
    const tasks: Promise<void>[] = [];
    for (let i = 0; i < width; i++) {
      tasks.push(
        (async () => {
          while (next < messages.length) {
            const msg = messages[next++]!;
            await msg.retry({ delayMs: 0 }).catch(() => undefined);
          }
        })(),
      );
    }
    await Promise.all(tasks);
  };

  const receiveOptsVis = options.visibilitySeconds;
  const runOneReceive = (room: number, extra: boolean): Promise<void> => {
    if (extra) {
      extraInFlight++;
    } else {
      receiveInFlightMain = true;
    }
    receiveReserved += room;
    return queue.receive({
      limit: room,
      waitMs: extra ? 0 : waitMs,
      ...(receiveOptsVis === undefined ? {} : { visibilitySeconds: receiveOptsVis }),
      ...(signal === undefined ? {} : { signal }),
    }).then(
      (received) => {
        if (extra) {
          extraInFlight--;
        } else {
          receiveInFlightMain = false;
        }
        receiveReserved -= room;
        if (!received.ok) {
          if (received.error.kind === 'aborted' || aborted(signal)) {
            stopped = true;
          } else if (!isTransientReceiveError(received.error)) {
            failure ??= received.error;
            stopped = true;
          } else {
            options.onError?.(received.error);
            const wait = Math.max(backoff, (received.error.retryAfterSeconds ?? 0) * 1000);
            backoff = Math.min(MAX_BACKOFF_MS, backoff * 2);
            backoffUntil = Date.now() + wait;
          }
          notifyAllReceivers();
          return;
        }
        backoff = MIN_BACKOFF_MS;
        backoffUntil = 0;
        const messages = received.data;
        backlog = messages.length === room;
        if (stopped || aborted(signal)) {
          for (let i = 0; i < messages.length; i++) {
            released.push(messages[i]!);
          }
          notifyAllReceivers();
          return;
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
        notifyAllReceivers();
      },
      (cause: unknown) => {
        if (extra) {
          extraInFlight--;
        } else {
          receiveInFlightMain = false;
        }
        receiveReserved -= room;
        if (!aborted(signal)) {
          options.onError?.(cause as SdkError);
        }
        stopped = true;
        notifyAllReceivers();
      },
    );
  };

  const extraLoop = async (): Promise<void> => {
    while (!recvStopped && !stopped && !aborted(signal) && counters.received < limitTotal) {
      if (backoffUntil > 0) {
        const wait = backoffUntil - Date.now();
        if (wait > 0 && !(await pause(wait, signal))) {
          break;
        }
        continue;
      }
      if (!backlog) {
        await new Promise<void>((resolve) => {
          wakeExtras.push(resolve);
        });
        continue;
      }
      const room = reserveSlots();
      if (room <= 0) {
        await new Promise<void>((resolve) => {
          wakeExtras.push(resolve);
        });
        continue;
      }
      await runOneReceive(room, true);
    }
  };

  const extras: Promise<void>[] = [];
  if (MAX_CONSUME_RECEIVERS > 1) {
    for (let i = 1; i < MAX_CONSUME_RECEIVERS; i++) {
      extras.push(extraLoop());
    }
  }

  try {
    while (!stopped && !aborted(signal) && counters.received < limitTotal) {
      if (backoffUntil > 0) {
        const wait = backoffUntil - Date.now();
        if (wait > 0 && !(await pause(wait, signal))) {
          break;
        }
        backoffUntil = 0;
        continue;
      }
      const room = reserveSlots();
      if (room <= 0) {
        if (counters.received + receiveReserved >= limitTotal && !receiveInFlightMain && extraInFlight === 0) {
          break;
        }
        await new Promise<void>((resolve) => {
          wakeMain = resolve;
        });
        continue;
      }
      await runOneReceive(room, false);
    }
    recvStopped = true;
    backlog = false;
    notifyExtra(true);
    await Promise.all(extras);
    if (receiveInFlightMain || extraInFlight > 0) {
      await new Promise<void>((resolve) => {
        wakeDrainRecv = resolve;
      });
    }
    if (aborted(signal) || failure !== null) {
      while (true) {
        const unstarted = popEntry();
        if (unstarted === undefined) {
          break;
        }
        tracker?.release(unstarted);
        released.push(unstarted.message);
      }
    }
    while (running > 0 || (!aborted(signal) && failure === null && queueLen() > 0)) {
      dispatch();
      if (running === 0) {
        break;
      }
      await new Promise<void>((resolve) => {
        wakeDone = resolve;
      });
    }
    await Promise.all([acker.drain(), releaseMessages(released)]);
  } finally {
    tracker?.stop();
  }
  return failure === null ? ok({ ...counters }) : fail(failure);
}
