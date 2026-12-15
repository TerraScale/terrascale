import type { DatabaseClient } from './database.js';
import { fail, ok, type SdkError, type SdkResult } from './result.js';
import type { CollectionDefinition } from './types.js';
import { QueueHandle, type QueueHandleContext, type QueueStore } from './queues-handle.js';
import {
  DEFAULT_QUEUE_COLLECTION,
  DEFAULT_QUEUE_MAX_ATTEMPTS,
  DEFAULT_RETRY_BASE_DELAY_MS,
  DEFAULT_RETRY_MAX_DELAY_MS,
  DEFAULT_SCAN_LIMIT,
  DEFAULT_VISIBILITY_TIMEOUT_MS,
  MAX_QUEUE_NAME_LENGTH,
  MAX_SCAN_LIMIT,
  MIN_VISIBILITY_TIMEOUT_MS,
  QUEUE_SCAN_INDEX,
  QUEUE_SCAN_INDEX_FIELDS,
  isDuration,
  isValidQueueCollection,
  isValidQueueName,
  isValidTenant,
  newLeaseId,
  queueError,
} from './queues-record.js';
import type { QueueClientOptions, QueueHandleOptions, QueueRequestOptions, QueueStoreReady, ResolvedQueueOptions } from './queues-types.js';

function resolve(options: QueueClientOptions | undefined): ResolvedQueueOptions {
  return {
    collection: options?.collection ?? DEFAULT_QUEUE_COLLECTION,
    tenant: options?.tenant ?? '',
    visibilityTimeoutMs: options?.visibilityTimeoutMs ?? DEFAULT_VISIBILITY_TIMEOUT_MS,
    maxAttempts: options?.maxAttempts ?? DEFAULT_QUEUE_MAX_ATTEMPTS,
    retryBaseDelayMs: options?.retryBaseDelayMs ?? DEFAULT_RETRY_BASE_DELAY_MS,
    retryMaxDelayMs: options?.retryMaxDelayMs ?? DEFAULT_RETRY_MAX_DELAY_MS,
    scanLimit: options?.scanLimit ?? DEFAULT_SCAN_LIMIT,
    keepCompletedKeys: options?.keepCompletedKeys ?? true,
    consumerId: options?.consumerId ?? `ts-${newLeaseId().slice(0, 12)}`,
  };
}

function validate(options: ResolvedQueueOptions): SdkError | null {
  const problem = (message: string): SdkError => queueError('queue_invalid_options', message);
  if (!isValidQueueCollection(options.collection)) {
    return problem('collection must be 1 to 63 lowercase letters, digits or _, starting with a letter.');
  }
  if (!isValidTenant(options.tenant)) {
    return problem(`tenant must be at most ${MAX_QUEUE_NAME_LENGTH} characters of letters, digits, '_', '-', '.' or ':'.`);
  }
  if (!Number.isSafeInteger(options.maxAttempts) || options.maxAttempts < 1) {
    return problem('maxAttempts must be a positive integer.');
  }
  if (!Number.isSafeInteger(options.scanLimit) || options.scanLimit < 1 || options.scanLimit > MAX_SCAN_LIMIT) {
    return problem(`scanLimit must be an integer from 1 to ${MAX_SCAN_LIMIT}.`);
  }
  if (!isDuration(options.visibilityTimeoutMs, MIN_VISIBILITY_TIMEOUT_MS)) {
    return problem(`visibilityTimeoutMs must be an integer of at least ${MIN_VISIBILITY_TIMEOUT_MS}.`);
  }
  if (!isDuration(options.retryBaseDelayMs, 0) || !isDuration(options.retryMaxDelayMs, options.retryBaseDelayMs)) {
    return problem('retryBaseDelayMs must be a non-negative integer and retryMaxDelayMs at least retryBaseDelayMs.');
  }
  if (options.consumerId.length === 0) {
    return problem('consumerId must not be empty.');
  }
  return null;
}

function hasScanIndex(definition: CollectionDefinition): boolean {
  for (const index of definition.indexes) {
    if (index.name === QUEUE_SCAN_INDEX) {
      return true;
    }
  }
  return false;
}

export class QueueClient {
  readonly db: DatabaseClient;
  readonly options: ResolvedQueueOptions;
  readonly #ctx: QueueHandleContext;
  readonly #now: () => number;

  constructor(db: DatabaseClient, options?: QueueClientOptions) {
    this.db = db;
    this.options = resolve(options);
    this.#now = options?.now ?? Date.now;
    this.#ctx = { store: db.collection(this.options.collection), options: this.options, now: this.#now, invalid: validate(this.options) };
  }

  get tenant(): string {
    return this.options.tenant;
  }

  get store(): QueueStore {
    return this.#ctx.store;
  }

  forTenant(tenant: string): QueueClient {
    return new QueueClient(this.db, { ...this.options, tenant, now: this.#now });
  }

  queue<T = unknown>(name: string, options?: QueueHandleOptions<T>): QueueHandle<T> {
    const invalid = isValidQueueName(name)
      ? null
      : queueError('queue_invalid_options', `Queue name must be 1 to ${MAX_QUEUE_NAME_LENGTH} characters of letters, digits, '_', '-', '.' or ':'.`);
    return new QueueHandle<T>(this.#ctx, name, invalid, options?.decode);
  }

  async ensure(options?: QueueRequestOptions): Promise<SdkResult<QueueStoreReady>> {
    if (this.#ctx.invalid !== null) {
      return fail(this.#ctx.invalid);
    }
    const request = options?.signal === undefined ? undefined : { signal: options.signal };
    const name = this.options.collection;
    const created = await this.db.createCollection({ name, mode: 'Schemaless' }, request);
    if (!created.ok && created.error.code !== 'collection_exists' && created.error.status !== 409) {
      return created;
    }
    const definition = created.ok ? created : await this.db.getCollection(name, request);
    if (!definition.ok) {
      return definition;
    }
    if (hasScanIndex(definition.data)) {
      return ok({ collection: name, created: created.ok });
    }
    const index = await this.#ctx.store.createIndex(QUEUE_SCAN_INDEX, QUEUE_SCAN_INDEX_FIELDS, request);
    if (!index.ok && index.error.status !== 409) {
      return index;
    }
    return ok({ collection: name, created: created.ok });
  }
}

export function createQueueClient(db: DatabaseClient, options?: QueueClientOptions): QueueClient {
  return new QueueClient(db, options);
}
