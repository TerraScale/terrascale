import type { CollectionHandle } from './collection.js';
import { fail, ok, type SdkError, type SdkResult } from './result.js';
import type { UntypedShape } from './schema.js';
import type { BulkWriteResponse } from './types-data.js';
import type { JsonValue, StoredDocument } from './types.js';
import {
  COMPLETED_UNSET,
  F,
  LEASE_FIELDS,
  MAX_LEASE_MESSAGES,
  MAX_QUEUE_KEY_LENGTH,
  MIN_VISIBILITY_TIMEOUT_MS,
  REASON_INVALID_PAYLOAD,
  REASON_MAX_ATTEMPTS,
  REASON_REJECTED,
  REQUEUE_UNSET,
  backoffMs,
  invalidQueue,
  isDuplicate,
  isDuration,
  isJsonValue,
  isStale,
  isValidKey,
  newLeaseId,
  newQueueRecord,
  parseState,
  queueDocumentId,
  queueError,
  readQueueRecord,
  truncateQueueError,
  type QueueRecord,
} from './queues-record.js';
import type {
  DeadLetterOptions,
  EnqueueOptions,
  LeaseOptions,
  ListDeadLettersOptions,
  QueueAckResult,
  QueueDeadLetter,
  QueueDeadLetterPage,
  QueueDeadLetterResult,
  QueueDeleteDeadLetterResult,
  QueueEnqueueResult,
  QueueExtendResult,
  QueueLease,
  QueueMessageState,
  QueueRequestOptions,
  QueueRequeueResult,
  QueueRetryResult,
  RequeueOptions,
  ResolvedQueueOptions,
  RetryOptions,
} from './queues-types.js';

const MAX_SCAN_ROUNDS = 4;
const MAX_ENQUEUE_ATTEMPTS = 3;

export type QueueStore = CollectionHandle<UntypedShape>;

export interface QueueHandleContext {
  readonly store: QueueStore;
  readonly options: ResolvedQueueOptions;
  readonly now: () => number;
  readonly invalid: SdkError | null;
}

type Claim<T> = { readonly kind: 'leased'; readonly lease: QueueLease<T> } | { readonly kind: 'skipped' } | { readonly kind: 'failed'; readonly error: SdkError };

function signalOf(options: QueueRequestOptions | undefined): { readonly signal?: AbortSignal } {
  return options?.signal === undefined ? {} : { signal: options.signal };
}

function settle<T>(result: SdkResult<unknown>, id: string, onOk: () => T): SdkResult<T | { readonly status: 'lease_lost'; readonly id: string }> {
  if (result.ok) {
    return ok(onOk());
  }
  return isStale(result.error) ? ok({ status: 'lease_lost', id }) : result;
}

export class QueueHandle<T = unknown> {
  readonly name: string;
  readonly #ctx: QueueHandleContext;
  readonly #decode: ((payload: unknown) => T) | undefined;
  readonly #invalid: SdkError | null;

  constructor(ctx: QueueHandleContext, name: string, invalid: SdkError | null, decode: ((payload: unknown) => T) | undefined) {
    this.#ctx = ctx;
    this.name = name;
    this.#invalid = ctx.invalid ?? invalid;
    this.#decode = decode;
  }

  get tenant(): string {
    return this.#ctx.options.tenant;
  }

  get collectionName(): string {
    return this.#ctx.options.collection;
  }

  async enqueue(payload: T, options?: EnqueueOptions): Promise<SdkResult<QueueEnqueueResult>> {
    if (this.#invalid !== null) {
      return fail(this.#invalid);
    }
    const key = options?.idempotencyKey ?? null;
    if (key !== null && !isValidKey(key)) {
      return invalidQueue(`idempotencyKey must be 1 to ${MAX_QUEUE_KEY_LENGTH} characters without newlines.`);
    }
    const delayMs = options?.delayMs ?? 0;
    if (!isDuration(delayMs, 0)) {
      return invalidQueue('delayMs must be a non-negative integer.');
    }
    const maxAttempts = options?.maxAttempts ?? this.#ctx.options.maxAttempts;
    if (!Number.isSafeInteger(maxAttempts) || maxAttempts < 1) {
      return invalidQueue('maxAttempts must be a positive integer.');
    }
    const value: unknown = payload === undefined ? null : payload;
    if (!isJsonValue(value, 0)) {
      return invalidQueue('Queue payload must be plain JSON.');
    }
    const id = key === null ? null : queueDocumentId(this.tenant, this.name, key);
    let outcome: SdkResult<QueueEnqueueResult> = fail(queueError('queue_invalid_record', 'Enqueue did not complete.', 409));
    for (let attempt = 0; attempt < MAX_ENQUEUE_ATTEMPTS; attempt++) {
      const now = this.#ctx.now();
      const visibleAt = now + delayMs;
      const record = newQueueRecord(id, this.tenant, this.name, key, value as JsonValue, maxAttempts, now, visibleAt);
      const inserted = await this.#ctx.store.insert(record, signalOf(options));
      if (inserted.ok) {
        return ok({ status: 'enqueued', id: inserted.data.id, key, visibleAt });
      }
      if (id === null || key === null || !isDuplicate(inserted.error)) {
        return inserted;
      }
      outcome = await this.#readDuplicate(id, key, options);
      if (outcome.ok || outcome.error.code !== 'document_not_found') {
        return outcome;
      }
    }
    return outcome;
  }

  async lease(options?: LeaseOptions): Promise<SdkResult<QueueLease<T> | null>> {
    const batch = await this.leaseMany(1, options);
    return batch.ok ? ok(batch.data[0] ?? null) : batch;
  }

  async leaseMany(maxMessages: number, options?: LeaseOptions): Promise<SdkResult<QueueLease<T>[]>> {
    if (this.#invalid !== null) {
      return fail(this.#invalid);
    }
    if (!Number.isSafeInteger(maxMessages) || maxMessages < 1 || maxMessages > MAX_LEASE_MESSAGES) {
      return invalidQueue(`maxMessages must be an integer from 1 to ${MAX_LEASE_MESSAGES}.`);
    }
    const timeout = options?.visibilityTimeoutMs ?? this.#ctx.options.visibilityTimeoutMs;
    if (!isDuration(timeout, MIN_VISIBILITY_TIMEOUT_MS)) {
      return invalidQueue(`visibilityTimeoutMs must be an integer of at least ${MIN_VISIBILITY_TIMEOUT_MS}.`);
    }
    const leased: QueueLease<T>[] = [];
    const limit = Math.max(this.#ctx.options.scanLimit, maxMessages);
    for (let round = 0; round < MAX_SCAN_ROUNDS && leased.length < maxMessages; round++) {
      const now = this.#ctx.now();
      const page = await this.#ctx.store.list({
        where: { [F.tenant]: this.tenant, [F.queue]: this.name, [F.state]: { in: ['ready', 'leased'] }, [F.visibleAt]: { lte: now } },
        sort: [F.visibleAt],
        limit,
        includeTotal: false,
        cache: 'no-store',
        ...signalOf(options),
      });
      if (!page.ok) {
        return leased.length > 0 ? ok(leased) : page;
      }
      const candidates = page.data.items;
      if (candidates.length === 0) {
        break;
      }
      const start = round === 0 ? 0 : Math.floor(Math.random() * candidates.length);
      for (let index = 0; index < candidates.length && leased.length < maxMessages; index++) {
        const candidate = candidates[(start + index) % candidates.length];
        const record = candidate === undefined ? null : readQueueRecord(candidate);
        if (record === null || !this.#inScope(record) || (record.state !== 'ready' && record.state !== 'leased') || record.visibleAt > now) {
          continue;
        }
        const claim = await this.#claim(record, now, timeout, options);
        if (claim.kind === 'failed') {
          return leased.length > 0 ? ok(leased) : fail(claim.error);
        }
        if (claim.kind === 'leased') {
          leased.push(claim.lease);
        }
      }
      if (candidates.length < limit) {
        break;
      }
    }
    return ok(leased);
  }

  async extendLease(lease: QueueLease<T>, options?: LeaseOptions): Promise<SdkResult<QueueExtendResult<T>>> {
    if (this.#invalid !== null) {
      return fail(this.#invalid);
    }
    if (!lease?.version || !this.#inScope(lease)) {
      return invalidQueue('A versioned lease from this tenant and queue is required.');
    }
    const timeout = options?.visibilityTimeoutMs ?? this.#ctx.options.visibilityTimeoutMs;
    if (!isDuration(timeout, MIN_VISIBILITY_TIMEOUT_MS)) {
      return invalidQueue(`visibilityTimeoutMs must be an integer of at least ${MIN_VISIBILITY_TIMEOUT_MS}.`);
    }
    const expiresAt = this.#ctx.now() + timeout;
    const updated = await this.#ctx.store.update(lease.id, { [F.visibleAt]: expiresAt }, { expectedUpdatedAt: lease.version, ...signalOf(options) });
    if (updated.ok) {
      return ok({ status: 'extended', lease: { ...lease, expiresAt, version: updated.data.updatedAt } });
    }
    return isStale(updated.error) ? ok({ status: 'lease_lost', id: lease.id }) : updated;
  }

  async ack(lease: QueueLease<T>, options?: QueueRequestOptions): Promise<SdkResult<QueueAckResult>> {
    if (this.#invalid !== null) {
      return fail(this.#invalid);
    }
    if (!lease?.version || !this.#inScope(lease)) {
      return invalidQueue('A versioned lease from this tenant and queue is required.');
    }
    if (this.#ctx.options.keepCompletedKeys && lease.key !== null) {
      const retained = await this.#ctx.store.update(
        lease.id,
        { [F.state]: 'done', [F.finishedAt]: this.#ctx.now() },
        { expectedUpdatedAt: lease.version, unset: COMPLETED_UNSET, ...signalOf(options) },
      );
      return settle(retained, lease.id, () => ({ status: 'acked', id: lease.id, retained: true }) as const);
    }
    const deleted = await this.#ctx.store.delete(lease.id, { expectedUpdatedAt: lease.version, ...signalOf(options) });
    return settle(deleted, lease.id, () => ({ status: 'acked', id: lease.id, retained: false }) as const);
  }

  async retry(lease: QueueLease<T>, options?: RetryOptions): Promise<SdkResult<QueueRetryResult>> {
    if (this.#invalid !== null) {
      return fail(this.#invalid);
    }
    if (!lease?.version || !this.#inScope(lease)) {
      return invalidQueue('A versioned lease from this tenant and queue is required.');
    }
    const error = options?.error ?? null;
    if (lease.attempt >= lease.maxAttempts) {
      const exhausted = await this.#deadLetterRecord(lease.id, lease.version, REASON_MAX_ATTEMPTS, error, options);
      return settle(exhausted, lease.id, () => ({ status: 'dead_lettered', id: lease.id, reason: REASON_MAX_ATTEMPTS, attempts: lease.attempt }) as const);
    }
    const wait = options?.delayMs ?? backoffMs(lease.attempt, this.#ctx.options.retryBaseDelayMs, this.#ctx.options.retryMaxDelayMs);
    if (!isDuration(wait, 0)) {
      return invalidQueue('delayMs must be a non-negative integer.');
    }
    const visibleAt = this.#ctx.now() + wait;
    const updated = await this.#ctx.store.update(
      lease.id,
      { [F.state]: 'ready', [F.visibleAt]: visibleAt, ...(error === null ? {} : { [F.lastError]: truncateQueueError(error) }) },
      { expectedUpdatedAt: lease.version, unset: LEASE_FIELDS, ...signalOf(options) },
    );
    return settle(updated, lease.id, () => ({ status: 'retry_scheduled', id: lease.id, attempt: lease.attempt, visibleAt }) as const);
  }

  async deadLetter(lease: QueueLease<T>, options?: DeadLetterOptions): Promise<SdkResult<QueueDeadLetterResult>> {
    if (this.#invalid !== null) {
      return fail(this.#invalid);
    }
    if (!lease?.version || !this.#inScope(lease)) {
      return invalidQueue('A versioned lease from this tenant and queue is required.');
    }
    const updated = await this.#deadLetterRecord(lease.id, lease.version, REASON_REJECTED, options?.error ?? null, options);
    return settle(updated, lease.id, () => ({ status: 'dead_lettered', id: lease.id, reason: REASON_REJECTED, attempts: lease.attempt }) as const);
  }

  async listDeadLetters(options?: ListDeadLettersOptions): Promise<SdkResult<QueueDeadLetterPage>> {
    if (this.#invalid !== null) {
      return fail(this.#invalid);
    }
    const limit = options?.limit ?? 50;
    if (!Number.isSafeInteger(limit) || limit < 1 || limit > 100) {
      return invalidQueue('limit must be an integer from 1 to 100.');
    }
    const page = await this.#ctx.store.list({
      where: { [F.tenant]: this.tenant, [F.queue]: this.name, [F.state]: 'dead' },
      limit,
      includeTotal: false,
      cache: 'no-store',
      ...(options?.cursor === undefined || options.cursor === null ? {} : { cursor: options.cursor }),
      ...signalOf(options),
    });
    if (!page.ok) {
      return page;
    }
    const items: QueueDeadLetter[] = [];
    for (const item of page.data.items) {
      const record = readQueueRecord(item);
      if (record !== null && this.#inScope(record) && record.state === 'dead') {
        items.push({
          tenant: record.tenant,
          queue: record.queue,
          id: record.id,
          key: record.key,
          reason: record.deadReason ?? REASON_REJECTED,
          attempts: record.attempts,
          maxAttempts: record.maxAttempts,
          lastError: record.lastError,
          enqueuedAt: record.enqueuedAt,
          deadAt: record.finishedAt,
          payload: record.payload,
          version: record.version,
        });
      }
    }
    return ok({ items, nextCursor: page.data.nextCursor ?? null });
  }

  async requeue(letter: QueueDeadLetter, options?: RequeueOptions): Promise<SdkResult<QueueRequeueResult>> {
    if (this.#invalid !== null) {
      return fail(this.#invalid);
    }
    if (!letter?.version || !this.#inScope(letter)) {
      return invalidQueue('A versioned letter from this tenant and queue is required.');
    }
    const wait = options?.delayMs ?? 0;
    if (!isDuration(wait, 0)) {
      return invalidQueue('delayMs must be a non-negative integer.');
    }
    const visibleAt = this.#ctx.now() + wait;
    const updated = await this.#ctx.store.update(
      letter.id,
      { [F.state]: 'ready', [F.attempts]: 0, [F.visibleAt]: visibleAt },
      { expectedUpdatedAt: letter.version, unset: REQUEUE_UNSET, ...signalOf(options) },
    );
    if (updated.ok) {
      return ok({ status: 'requeued', id: letter.id, visibleAt });
    }
    return isStale(updated.error) ? ok({ status: 'record_changed', id: letter.id }) : updated;
  }

  async deleteDeadLetter(letter: QueueDeadLetter, options?: QueueRequestOptions): Promise<SdkResult<QueueDeleteDeadLetterResult>> {
    if (this.#invalid !== null) {
      return fail(this.#invalid);
    }
    if (!letter?.version || !this.#inScope(letter)) {
      return invalidQueue('A versioned letter from this tenant and queue is required.');
    }
    const deleted = await this.#ctx.store.delete(letter.id, { expectedUpdatedAt: letter.version, ...signalOf(options) });
    if (deleted.ok) {
      return ok({ status: 'deleted', id: letter.id });
    }
    return isStale(deleted.error) ? ok({ status: 'record_changed', id: letter.id }) : deleted;
  }

  async count(state: QueueMessageState, options?: QueueRequestOptions): Promise<SdkResult<number>> {
    if (this.#invalid !== null) {
      return fail(this.#invalid);
    }
    return this.#ctx.store.count({ [F.tenant]: this.tenant, [F.queue]: this.name, [F.state]: state }, signalOf(options));
  }

  async purgeCompleted(olderThanMs: number, options?: QueueRequestOptions): Promise<SdkResult<BulkWriteResponse>> {
    if (this.#invalid !== null) {
      return fail(this.#invalid);
    }
    if (!isDuration(olderThanMs, 0)) {
      return invalidQueue('olderThanMs must be a non-negative integer.');
    }
    const cutoff = this.#ctx.now() - olderThanMs;
    return this.#ctx.store.bulkDelete(
      { [F.tenant]: this.tenant, [F.queue]: this.name, [F.state]: 'done', [F.finishedAt]: { lt: cutoff } },
      signalOf(options),
    );
  }

  async #claim(record: QueueRecord, now: number, timeout: number, options: QueueRequestOptions | undefined): Promise<Claim<T>> {
    if (record.attempts >= record.maxAttempts) {
      return this.#skip(await this.#deadLetterRecord(record.id, record.version, REASON_MAX_ATTEMPTS, record.lastError, options));
    }
    const expiresAt = now + timeout;
    const leaseId = newLeaseId();
    const updated = await this.#ctx.store.update(
      record.id,
      {
        [F.state]: 'leased',
        [F.attempts]: record.attempts + 1,
        [F.visibleAt]: expiresAt,
        [F.leaseOwner]: this.#ctx.options.consumerId,
        [F.leaseId]: leaseId,
      },
      { expectedUpdatedAt: record.version, ...signalOf(options) },
    );
    if (!updated.ok) {
      return this.#skip(updated);
    }
    const decoded = this.#decodePayload(record.payload);
    if (!decoded.ok) {
      return this.#skip(await this.#deadLetterRecord(record.id, updated.data.updatedAt, REASON_INVALID_PAYLOAD, decoded.error, options));
    }
    return {
      kind: 'leased',
      lease: {
        id: record.id,
        tenant: record.tenant,
        queue: record.queue,
        key: record.key,
        payload: decoded.value,
        attempt: record.attempts + 1,
        maxAttempts: record.maxAttempts,
        enqueuedAt: record.enqueuedAt,
        expiresAt,
        leaseId,
        version: updated.data.updatedAt,
        lastError: record.lastError,
      },
    };
  }

  #decodePayload(payload: unknown): { readonly ok: true; readonly value: T } | { readonly ok: false; readonly error: string } {
    const value = payload === undefined ? null : payload;
    if (this.#decode === undefined) {
      return { ok: true, value: value as T };
    }
    try {
      return { ok: true, value: this.#decode(value) };
    } catch (error) {
      return { ok: false, error: error instanceof Error ? error.message : 'Payload could not be decoded.' };
    }
  }

  #skip(result: SdkResult<unknown>): Claim<T> {
    if (result.ok || isStale(result.error)) {
      return { kind: 'skipped' };
    }
    return { kind: 'failed', error: result.error };
  }

  #deadLetterRecord(
    id: string,
    version: string,
    reason: string,
    error: string | null,
    options: QueueRequestOptions | undefined,
  ): Promise<SdkResult<StoredDocument>> {
    return this.#ctx.store.update(
      id,
      {
        [F.state]: 'dead',
        [F.deadReason]: reason,
        [F.finishedAt]: this.#ctx.now(),
        ...(error === null ? {} : { [F.lastError]: truncateQueueError(error) }),
      },
      { expectedUpdatedAt: version, unset: LEASE_FIELDS, ...signalOf(options) },
    );
  }

  async #readDuplicate(id: string, key: string, options: QueueRequestOptions | undefined): Promise<SdkResult<QueueEnqueueResult>> {
    const existing = await this.#ctx.store.get(id, { cache: 'no-store', ...signalOf(options) });
    if (!existing.ok) {
      return existing;
    }
    const record = readQueueRecord(existing.data);
    if (record === null || !this.#inScope(record) || record.key !== key) {
      return fail(queueError('queue_invalid_record', `Document '${id}' exists but is not a message of queue '${this.name}' for this key.`, 409));
    }
    return ok({ status: 'duplicate', id, key, state: parseState(record.state), attempts: record.attempts });
  }

  #inScope(record: Pick<QueueRecord, 'tenant' | 'queue'>): boolean {
    return record.tenant === this.tenant && record.queue === this.name;
  }
}
