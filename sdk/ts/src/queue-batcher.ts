import { isRecord, type RequestOptions, type RequestPath, type Transport } from './http.js';
import { abortedError } from './http-errors.js';
import { MAX_QUEUE_BATCH, utf8Length } from './queue-payload.js';
import { createSdkError, fail, ok, type SdkError, type SdkResult } from './result.js';
import type { QueueAckBatchResponse, QueueMutation, QueueSent } from './types-queues.js';

export const QUEUE_AUTO_BATCH_MAX_IN_FLIGHT = 16;
export const QUEUE_AUTO_BATCH_MAX_BYTES = 1_900_000;
const FALLBACK_CONCURRENCY = 8;

interface SendItem {
  readonly kind: 'send';
  readonly json: string;
  bytes: number;
  readonly idempotent: boolean;
  readonly authToken: string | null;
  readonly signal: AbortSignal | undefined;
  readonly resolve: (value: SdkResult<QueueSent>) => void;
  onAbort: (() => void) | undefined;
  cancelled: boolean;
  dispatched: boolean;
  settled: boolean;
}

interface AckItem {
  readonly kind: 'ack';
  readonly id: string;
  readonly lease: string;
  readonly json: string;
  bytes: number;
  readonly authToken: string | null;
  readonly signal: AbortSignal | undefined;
  readonly resolve: (value: SdkResult<QueueMutation>) => void;
  onAbort: (() => void) | undefined;
  cancelled: boolean;
  dispatched: boolean;
  settled: boolean;
}

type QueueItem = SendItem | AckItem;

function cloneError(error: SdkError): SdkError {
  return { ...error };
}

function closedError(): SdkError {
  return createSdkError('aborted', 'aborted', 'Client is closed.', null, undefined, { retryable: false, outcomeUnknown: false });
}

function leaseLostError(): SdkError {
  return createSdkError('http', 'lease_lost', 'The message lease is no longer active.', 409, undefined, { retryable: false, outcomeUnknown: false });
}

function isBatchContentError(error: SdkError): boolean {
  return error.kind === 'http' && (error.status === 400 || error.status === 413);
}

function exactJsonBytes(item: { json: string; bytes: number }): number {
  if (item.bytes < 0) {
    item.bytes = utf8Length(item.json);
  }
  return item.bytes;
}

function itemBytesWithin(batchBytes: number, item: { json: string; bytes: number }, sep: number): number | null {
  const rough = item.bytes >= 0 ? item.bytes : item.json.length;
  if (batchBytes + rough * 3 + sep <= QUEUE_AUTO_BATCH_MAX_BYTES) {
    return rough;
  }
  const exact = exactJsonBytes(item);
  return batchBytes + exact + sep <= QUEUE_AUTO_BATCH_MAX_BYTES ? exact : null;
}

function settleItem<T>(
  item: { settled: boolean; signal: AbortSignal | undefined; onAbort: (() => void) | undefined; resolve: (v: SdkResult<T>) => void },
  result: SdkResult<T>,
): void {
  if (item.settled) {
    return;
  }
  item.settled = true;
  if (item.onAbort !== undefined && item.signal !== undefined) {
    item.signal.removeEventListener('abort', item.onAbort);
    item.onAbort = undefined;
  }
  item.resolve(result);
}

export function canAutoBatchOptions(options: RequestOptions | undefined): boolean {
  if (options === undefined) {
    return true;
  }
  return (
    options.timeoutMs === undefined &&
    options.progressTimeoutMs === undefined &&
    options.maxAttempts === undefined &&
    options.headers === undefined &&
    (options.cache === undefined || options.cache === 'default')
  );
}

async function runBounded<T>(items: readonly T[], limit: number, fn: (item: T) => Promise<void>): Promise<void> {
  if (items.length <= limit) {
    await Promise.all(items.map(fn));
    return;
  }
  let next = 0;
  const workers = new Array<Promise<void>>(limit);
  for (let w = 0; w < limit; w++) {
    workers[w] = (async () => {
      while (next < items.length) {
        const index = next++;
        await fn(items[index]!);
      }
    })();
  }
  await Promise.all(workers);
}

class QueuePathBatcher {
  readonly #transport: Transport;
  readonly #sendPath: RequestPath;
  readonly #batchPath: RequestPath;
  readonly #ackPath: RequestPath;
  readonly #ackBatchPath: RequestPath;
  readonly #onIdle: () => void;
  readonly #sendPending: SendItem[] = [];
  readonly #ackPending: AckItem[] = [];
  readonly #idleWaiters: (() => void)[] = [];
  #sendHead = 0;
  #ackHead = 0;
  #sendInFlight = 0;
  #ackInFlight = 0;
  #sendFlushScheduled = false;
  #ackFlushScheduled = false;
  #closing = false;

  constructor(
    transport: Transport,
    sendPath: RequestPath,
    batchPath: RequestPath,
    ackPath: RequestPath,
    ackBatchPath: RequestPath,
    onIdle: () => void,
  ) {
    this.#transport = transport;
    this.#sendPath = sendPath;
    this.#batchPath = batchPath;
    this.#ackPath = ackPath;
    this.#ackBatchPath = ackBatchPath;
    this.#onIdle = onIdle;
  }

  enqueueSend(
    json: string,
    idempotent: boolean,
    signal: AbortSignal | undefined,
  ): Promise<SdkResult<QueueSent>> {
    if (this.#closing) {
      return Promise.resolve(fail(closedError()));
    }
    if (signal?.aborted === true) {
      return Promise.resolve(fail(abortedError(signal.reason)));
    }
    const authToken = this.#transport.token;
    if (this.#sendInFlight === 0 && this.#sendHead >= this.#sendPending.length && signal === undefined) {
      this.#sendInFlight++;
      const promise = this.#transport.fastPostJson<QueueSent>(this.#sendPath, json, idempotent, this.#optionsFor(authToken));
      void promise.then(
        () => {
          this.#sendInFlight--;
          this.#flushSends();
        },
        () => {
          this.#sendInFlight--;
          this.#flushSends();
        },
      );
      return promise;
    }
    return new Promise<SdkResult<QueueSent>>((resolve) => {
      const item: SendItem = {
        kind: 'send',
        json,
        bytes: -1,
        idempotent,
        authToken,
        signal,
        resolve,
        onAbort: undefined,
        cancelled: false,
        dispatched: false,
        settled: false,
      };
      this.#attachAbort(item);
      if (this.#sendInFlight === 0 && this.#sendHead >= this.#sendPending.length) {
        this.#sendSingle(item);
        return;
      }
      this.#sendPending.push(item);
      if (this.#sendInFlight < QUEUE_AUTO_BATCH_MAX_IN_FLIGHT && this.#sendPending.length - this.#sendHead >= MAX_QUEUE_BATCH) {
        this.#flushSends();
      } else {
        this.#maybeScheduleSend();
      }
    });
  }

  enqueueAck(
    id: string,
    lease: string,
    json: string,
    signal: AbortSignal | undefined,
  ): Promise<SdkResult<QueueMutation>> {
    if (this.#closing) {
      return Promise.resolve(fail(closedError()));
    }
    if (signal?.aborted === true) {
      return Promise.resolve(fail(abortedError(signal.reason)));
    }
    const authToken = this.#transport.token;
    if (this.#ackInFlight === 0 && this.#ackHead >= this.#ackPending.length && signal === undefined) {
      this.#ackInFlight++;
      const promise = this.#transport.fastPostJson<QueueMutation>(this.#ackPath, json, false, this.#optionsFor(authToken));
      void promise.then(
        () => {
          this.#ackInFlight--;
          this.#flushAcks();
        },
        () => {
          this.#ackInFlight--;
          this.#flushAcks();
        },
      );
      return promise;
    }
    return new Promise<SdkResult<QueueMutation>>((resolve) => {
      const item: AckItem = {
        kind: 'ack',
        id,
        lease,
        json,
        bytes: -1,
        authToken,
        signal,
        resolve,
        onAbort: undefined,
        cancelled: false,
        dispatched: false,
        settled: false,
      };
      this.#attachAbort(item);
      if (this.#ackInFlight === 0 && this.#ackHead >= this.#ackPending.length) {
        this.#ackSingle(item);
        return;
      }
      this.#ackPending.push(item);
      if (this.#ackInFlight < QUEUE_AUTO_BATCH_MAX_IN_FLIGHT && this.#ackPending.length - this.#ackHead >= MAX_QUEUE_BATCH) {
        this.#flushAcks();
      } else {
        this.#maybeScheduleAck();
      }
    });
  }

  close(): Promise<void> {
    this.#closing = true;
    this.#flushSends();
    this.#flushAcks();
    if (this.#isIdle()) {
      return Promise.resolve();
    }
    return new Promise<void>((resolve) => {
      this.#idleWaiters.push(resolve);
    });
  }

  #optionsFor(authToken: string | null): RequestOptions | undefined {
    if (authToken === this.#transport.token) {
      return undefined;
    }
    if (authToken !== null && authToken !== '') {
      return { headers: { authorization: `Bearer ${authToken}` } };
    }
    return undefined;
  }

  #isIdle(): boolean {
    return (
      this.#sendInFlight === 0 &&
      this.#ackInFlight === 0 &&
      this.#sendHead >= this.#sendPending.length &&
      this.#ackHead >= this.#ackPending.length &&
      !this.#sendFlushScheduled &&
      !this.#ackFlushScheduled
    );
  }

  #checkIdle(): void {
    if (!this.#isIdle()) {
      return;
    }
    const waiters = this.#idleWaiters.splice(0, this.#idleWaiters.length);
    for (let i = 0; i < waiters.length; i++) {
      waiters[i]!();
    }
    this.#onIdle();
  }

  #attachAbort(item: QueueItem): void {
    const signal = item.signal;
    if (signal === undefined) {
      return;
    }
    const onAbort = (): void => {
      item.cancelled = true;
      settleItem(
        item as { settled: boolean; signal: AbortSignal | undefined; onAbort: (() => void) | undefined; resolve: (v: SdkResult<never>) => void },
        fail(abortedError(signal.reason)),
      );
      if (!item.dispatched) {
        this.#checkIdle();
      }
    };
    item.onAbort = onAbort;
    signal.addEventListener('abort', onAbort, { once: true });
  }

  #maybeScheduleSend(): void {
    if (this.#sendFlushScheduled || this.#sendInFlight >= QUEUE_AUTO_BATCH_MAX_IN_FLIGHT) {
      return;
    }
    this.#sendFlushScheduled = true;
    queueMicrotask(() => {
      this.#sendFlushScheduled = false;
      this.#flushSends();
    });
  }

  #maybeScheduleAck(): void {
    if (this.#ackFlushScheduled || this.#ackInFlight >= QUEUE_AUTO_BATCH_MAX_IN_FLIGHT) {
      return;
    }
    this.#ackFlushScheduled = true;
    queueMicrotask(() => {
      this.#ackFlushScheduled = false;
      this.#flushAcks();
    });
  }

  #popSendBatch(): SendItem[] {
    const batch: SendItem[] = [];
    let batchBytes = 14;
    let idempotent = false;
    let authToken: string | null = null;
    while (this.#sendHead < this.#sendPending.length && batch.length < MAX_QUEUE_BATCH) {
      const next = this.#sendPending[this.#sendHead]!;
      if (next.cancelled || next.settled) {
        this.#sendPending[this.#sendHead] = undefined as unknown as SendItem;
        this.#sendHead++;
        continue;
      }
      let itemLen: number;
      if (batch.length > 0) {
        if (next.idempotent !== idempotent || next.authToken !== authToken) {
          break;
        }
        const fit = itemBytesWithin(batchBytes, next, 1);
        if (fit === null) {
          break;
        }
        itemLen = fit;
      } else {
        idempotent = next.idempotent;
        authToken = next.authToken;
        itemLen = next.bytes >= 0 ? next.bytes : next.json.length;
      }
      this.#sendPending[this.#sendHead] = undefined as unknown as SendItem;
      this.#sendHead++;
      next.dispatched = true;
      batch.push(next);
      batchBytes += itemLen + (batch.length > 1 ? 1 : 0);
    }
    if (this.#sendHead >= this.#sendPending.length) {
      this.#sendPending.length = 0;
      this.#sendHead = 0;
    } else if (this.#sendHead > 64 && this.#sendHead * 2 >= this.#sendPending.length) {
      this.#sendPending.splice(0, this.#sendHead);
      this.#sendHead = 0;
    }
    return batch;
  }

  #popAckBatch(): AckItem[] {
    const batch: AckItem[] = [];
    let batchBytes = 14;
    let authToken: string | null = null;
    let seenIds: Set<string> | null = null;
    while (this.#ackHead < this.#ackPending.length && batch.length < MAX_QUEUE_BATCH) {
      const next = this.#ackPending[this.#ackHead]!;
      if (next.cancelled || next.settled) {
        this.#ackPending[this.#ackHead] = undefined as unknown as AckItem;
        this.#ackHead++;
        continue;
      }
      let itemLen: number;
      if (batch.length > 0) {
        if (next.authToken !== authToken) {
          break;
        }
        const fit = itemBytesWithin(batchBytes, next, 1);
        if (fit === null) {
          break;
        }
        itemLen = fit;
        if (batch.length === 1) {
          if (batch[0]!.id === next.id) {
            break;
          }
          seenIds = new Set([batch[0]!.id]);
        } else if (seenIds !== null && seenIds.has(next.id)) {
          break;
        }
      } else {
        authToken = next.authToken;
        itemLen = next.bytes >= 0 ? next.bytes : next.json.length;
      }
      this.#ackPending[this.#ackHead] = undefined as unknown as AckItem;
      this.#ackHead++;
      next.dispatched = true;
      batch.push(next);
      if (seenIds !== null) {
        seenIds.add(next.id);
      }
      batchBytes += itemLen + (batch.length > 1 ? 1 : 0);
    }
    if (this.#ackHead >= this.#ackPending.length) {
      this.#ackPending.length = 0;
      this.#ackHead = 0;
    } else if (this.#ackHead > 64 && this.#ackHead * 2 >= this.#ackPending.length) {
      this.#ackPending.splice(0, this.#ackHead);
      this.#ackHead = 0;
    }
    return batch;
  }

  #flushSends(): void {
    while (this.#sendInFlight < QUEUE_AUTO_BATCH_MAX_IN_FLIGHT) {
      const batch = this.#popSendBatch();
      if (batch.length === 0) {
        break;
      }
      if (batch.length === 1) {
        this.#sendSingle(batch[0]!);
      } else {
        this.#sendBatch(batch);
      }
    }
    this.#checkIdle();
  }

  #flushAcks(): void {
    while (this.#ackInFlight < QUEUE_AUTO_BATCH_MAX_IN_FLIGHT) {
      const batch = this.#popAckBatch();
      if (batch.length === 0) {
        break;
      }
      if (batch.length === 1) {
        this.#ackSingle(batch[0]!);
      } else {
        this.#ackBatch(batch);
      }
    }
    this.#checkIdle();
  }

  #sendSingle(item: SendItem): void {
    item.dispatched = true;
    this.#sendInFlight++;
    const options = this.#optionsFor(item.authToken);
    void this.#transport.fastPostJson<QueueSent>(this.#sendPath, item.json, item.idempotent, options).then(
      (result) => {
        settleItem(item, result);
        this.#sendInFlight--;
        this.#flushSends();
      },
      (cause: unknown) => {
        settleItem(item, fail(createSdkError('network', 'network_error', String(cause), null, cause, { retryable: false, outcomeUnknown: !item.idempotent })));
        this.#sendInFlight--;
        this.#flushSends();
      },
    );
  }

  #sendBatch(batch: SendItem[]): void {
    this.#sendInFlight++;
    let body = '{"messages":[';
    for (let i = 0; i < batch.length; i++) {
      if (i > 0) {
        body += ',';
      }
      body += batch[i]!.json;
    }
    body += ']}';
    const idempotent = batch[0]!.idempotent;
    const options = this.#optionsFor(batch[0]!.authToken);
    void this.#transport.fastPostJson<unknown>(this.#batchPath, body, idempotent, options).then(
      async (result) => {
        try {
          if (result.ok) {
            const data = result.data;
            const receipts = isRecord(data) && Array.isArray(data['messages']) ? (data['messages'] as QueueSent[]) : null;
            if (receipts === null || receipts.length !== batch.length) {
              const parseErr = createSdkError('parse', 'parse_error', 'Batch receipt count does not match sent messages.', null, undefined, { retryable: false, outcomeUnknown: true });
              for (let i = 0; i < batch.length; i++) {
                settleItem(batch[i]!, fail(cloneError(parseErr)));
              }
              return;
            }
            for (let i = 0; i < batch.length; i++) {
              const receipt = receipts[i]!;
              settleItem(batch[i]!, ok(receipt.replaced === undefined ? { id: receipt.id, duplicate: receipt.duplicate } : { id: receipt.id, duplicate: receipt.duplicate, replaced: receipt.replaced }));
            }
            return;
          }
          if (isBatchContentError(result.error)) {
            await this.#fallbackSendSingles(batch);
            return;
          }
          for (let i = 0; i < batch.length; i++) {
            settleItem(batch[i]!, fail(cloneError(result.error)));
          }
        } finally {
          this.#sendInFlight--;
          this.#flushSends();
        }
      },
      (cause: unknown) => {
        const err = createSdkError('network', 'network_error', String(cause), null, cause, { retryable: false, outcomeUnknown: !idempotent });
        for (let i = 0; i < batch.length; i++) {
          settleItem(batch[i]!, fail(cloneError(err)));
        }
        this.#sendInFlight--;
        this.#flushSends();
      },
    );
  }

  async #fallbackSendSingles(batch: SendItem[]): Promise<void> {
    await runBounded(batch, FALLBACK_CONCURRENCY, async (item) => {
      if (item.cancelled || item.settled) {
        return;
      }
      const base = this.#optionsFor(item.authToken);
      const options = item.signal === undefined ? base : base === undefined ? { signal: item.signal } : { ...base, signal: item.signal };
      const result = await this.#transport.fastPostJson<QueueSent>(this.#sendPath, item.json, item.idempotent, options);
      settleItem(item, result);
    });
  }

  #ackSingle(item: AckItem): void {
    item.dispatched = true;
    this.#ackInFlight++;
    const options = this.#optionsFor(item.authToken);
    void this.#transport.fastPostJson<QueueMutation>(this.#ackPath, item.json, false, options).then(
      (result) => {
        settleItem(item, result);
        this.#ackInFlight--;
        this.#flushAcks();
      },
      (cause: unknown) => {
        settleItem(item, fail(createSdkError('network', 'network_error', String(cause), null, cause, { retryable: false, outcomeUnknown: true })));
        this.#ackInFlight--;
        this.#flushAcks();
      },
    );
  }

  #ackBatch(batch: AckItem[]): void {
    this.#ackInFlight++;
    let body = '{"messages":[';
    for (let i = 0; i < batch.length; i++) {
      if (i > 0) {
        body += ',';
      }
      body += batch[i]!.json;
    }
    body += ']}';
    const options = this.#optionsFor(batch[0]!.authToken);
    void this.#transport.fastPostJson<QueueAckBatchResponse>(this.#ackBatchPath, body, false, options).then(
      async (result) => {
        try {
          if (result.ok) {
            const lostList = Array.isArray(result.data?.lost) ? result.data.lost : [];
            const lostSet = lostList.length === 0 ? null : new Set<string>(lostList);
            for (let i = 0; i < batch.length; i++) {
              const item = batch[i]!;
              if (lostSet !== null && lostSet.has(item.id)) {
                settleItem(item, fail(leaseLostError()));
              } else {
                settleItem(item, ok({ id: item.id }));
              }
            }
            return;
          }
          if (isBatchContentError(result.error)) {
            await this.#fallbackAckSingles(batch);
            return;
          }
          for (let i = 0; i < batch.length; i++) {
            settleItem(batch[i]!, fail(cloneError(result.error)));
          }
        } finally {
          this.#ackInFlight--;
          this.#flushAcks();
        }
      },
      (cause: unknown) => {
        const err = createSdkError('network', 'network_error', String(cause), null, cause, { retryable: false, outcomeUnknown: true });
        for (let i = 0; i < batch.length; i++) {
          settleItem(batch[i]!, fail(cloneError(err)));
        }
        this.#ackInFlight--;
        this.#flushAcks();
      },
    );
  }

  async #fallbackAckSingles(batch: AckItem[]): Promise<void> {
    await runBounded(batch, FALLBACK_CONCURRENCY, async (item) => {
      if (item.cancelled || item.settled) {
        return;
      }
      const base = this.#optionsFor(item.authToken);
      const options = item.signal === undefined ? base : base === undefined ? { signal: item.signal } : { ...base, signal: item.signal };
      const result = await this.#transport.fastPostJson<QueueMutation>(this.#ackPath, item.json, false, options);
      settleItem(item, result);
    });
  }
}

class QueueBatchRegistry {
  readonly #transport: Transport;
  readonly #batchers = new Map<string, QueuePathBatcher>();
  #closed = false;

  constructor(transport: Transport) {
    this.#transport = transport;
  }

  get(
    key: string,
    sendPath: RequestPath,
    batchPath: RequestPath,
    ackPath: RequestPath,
    ackBatchPath: RequestPath,
  ): QueuePathBatcher | null {
    if (this.#closed) {
      return null;
    }
    let batcher = this.#batchers.get(key);
    if (batcher === undefined) {
      batcher = new QueuePathBatcher(this.#transport, sendPath, batchPath, ackPath, ackBatchPath, () => {
        if (this.#batchers.get(key) === batcher) {
          this.#batchers.delete(key);
        }
      });
      this.#batchers.set(key, batcher);
    }
    return batcher;
  }

  close(): Promise<void> {
    this.#closed = true;
    const all = [...this.#batchers.values()];
    this.#batchers.clear();
    if (all.length === 0) {
      return Promise.resolve();
    }
    return Promise.all(all.map((b) => b.close())).then(() => undefined);
  }
}

const REGISTRIES = new WeakMap<Transport, QueueBatchRegistry>();
const AUTO_BATCH_DEFAULTS = new WeakMap<Transport, boolean>();

export function setDefaultQueueAutoBatch(transport: Transport, enabled: boolean): void {
  AUTO_BATCH_DEFAULTS.set(transport, enabled);
}

export function getDefaultQueueAutoBatch(transport: Transport): boolean {
  return AUTO_BATCH_DEFAULTS.get(transport) ?? true;
}

export function getQueueBatcher(
  transport: Transport,
  key: string,
  sendPath: RequestPath,
  batchPath: RequestPath,
  ackPath: RequestPath,
  ackBatchPath: RequestPath,
): QueuePathBatcher | null {
  let registry = REGISTRIES.get(transport);
  if (registry === undefined) {
    registry = new QueueBatchRegistry(transport);
    REGISTRIES.set(transport, registry);
  }
  return registry.get(key, sendPath, batchPath, ackPath, ackBatchPath);
}

export function closeQueueBatchers(transport: Transport): Promise<void> {
  let registry = REGISTRIES.get(transport);
  if (registry === undefined) {
    registry = new QueueBatchRegistry(transport);
    REGISTRIES.set(transport, registry);
  }
  return registry.close();
}

export function closedQueueResult<T>(): Promise<SdkResult<T>> {
  return Promise.resolve(fail(closedError()));
}

export function isQueueBatchRegistryIdle(transport: Transport): boolean {
  const registry = REGISTRIES.get(transport);
  return registry === undefined;
}
