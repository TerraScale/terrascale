import type { NativeQueueHandle, QueueMessage } from './queue.js';
import type { QueueConsumeOptions } from './queue-consume.js';
import type { SdkError } from './result.js';
import type { QueueLeaseRef } from './types-queues.js';

const EXTEND_RETRY_MS = 2_000;
const MIN_EXTEND_MS = 500;
const FALLBACK_EXTEND_MS = 5_000;
const MAX_ACK_IN_FLIGHT = 10;
const CONSUME_ACK_BATCH = 100;

export interface Counters {
  received: number;
  acknowledged: number;
  retried: number;
  failed: number;
  leaseLost: number;
}

export interface HeldEntry<T> {
  readonly message: QueueMessage<T>;
  nextExtendAt: number;
  extending: boolean;
  leaseLost: boolean;
  removed: boolean;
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

export class LeaseTracker<T> {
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

export class AckBatcher<T> {
  readonly #queue: NativeQueueHandle<T>;
  readonly #maxBatch: number;
  readonly #counters: Counters;
  readonly #onError: ((error: SdkError) => void) | undefined;
  readonly #pending: QueueLeaseRef[] = [];
  readonly #drainWaiters: (() => void)[] = [];
  readonly #receivesSoon: () => boolean;
  #scheduled = false;
  #inFlight = 0;
  #draining = false;

  constructor(
    queue: NativeQueueHandle<T>,
    maxBatch: number,
    counters: Counters,
    onError: ((error: SdkError) => void) | undefined,
    receivesSoon: () => boolean,
  ) {
    this.#receivesSoon = receivesSoon;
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
        const flush = (): void => {
          this.#scheduled = false;
          this.#kick();
        };
        if (this.#receivesSoon()) {
          setTimeout(flush, 0);
        } else {
          queueMicrotask(flush);
        }
      }
      return;
    }
    if (this.#inFlight < MAX_ACK_IN_FLIGHT && this.#pending.length >= CONSUME_ACK_BATCH) {
      this.#kick();
    }
  }

  take(): QueueLeaseRef[] {
    return this.#draining ? [] : this.#pending.splice(0, this.#maxBatch);
  }

  restore(refs: readonly QueueLeaseRef[]): void {
    for (let i = 0; i < refs.length; i++) {
      this.enqueue(refs[i]!);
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
