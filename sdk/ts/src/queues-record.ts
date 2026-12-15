import { createSdkError, fail, type SdkError, type SdkResult } from './result.js';
import { sha256Hex } from './sha256.js';
import type { JsonValue, StoredDocument } from './types.js';
import type { QueueMessageState } from './queues-types.js';

export const QUEUE_FORMAT_VERSION = 1;
export const DEFAULT_QUEUE_COLLECTION = 'queue_messages';
export const QUEUE_SCAN_INDEX = 'queue_scan';
export const DEFAULT_QUEUE_MAX_ATTEMPTS = 5;
export const DEFAULT_VISIBILITY_TIMEOUT_MS = 30_000;
export const MIN_VISIBILITY_TIMEOUT_MS = 1_000;
export const DEFAULT_RETRY_BASE_DELAY_MS = 1_000;
export const DEFAULT_RETRY_MAX_DELAY_MS = 300_000;
export const DEFAULT_SCAN_LIMIT = 16;
export const MAX_SCAN_LIMIT = 100;
export const MAX_LEASE_MESSAGES = 100;
export const MAX_QUEUE_NAME_LENGTH = 128;
export const MAX_QUEUE_KEY_LENGTH = 512;
export const MAX_QUEUE_ERROR_LENGTH = 2_048;

export const F = {
  format: 'format',
  tenant: 'tenant',
  queue: 'queue',
  key: 'key',
  state: 'state',
  payload: 'payload',
  attempts: 'attempts',
  maxAttempts: 'max_attempts',
  enqueuedAt: 'enqueued_at',
  visibleAt: 'visible_at',
  leaseOwner: 'lease_owner',
  leaseId: 'lease_id',
  lastError: 'last_error',
  deadReason: 'dead_reason',
  finishedAt: 'finished_at',
} as const;

export const REASON_MAX_ATTEMPTS = 'max_attempts';
export const REASON_REJECTED = 'rejected';
export const REASON_INVALID_PAYLOAD = 'invalid_payload';

export const QUEUE_SCAN_INDEX_FIELDS: readonly string[] = [F.tenant, F.queue, F.state, F.visibleAt];
export const LEASE_FIELDS: readonly string[] = [F.leaseOwner, F.leaseId];
export const COMPLETED_UNSET: readonly string[] = [F.payload, F.leaseOwner, F.leaseId, F.lastError];
export const REQUEUE_UNSET: readonly string[] = [F.deadReason, F.finishedAt, F.leaseOwner, F.leaseId];

const NAME = /^[A-Za-z0-9_.:-]*$/;
const COLLECTION = /^[a-z][a-z0-9_]{0,62}$/;
const STATES: readonly QueueMessageState[] = ['ready', 'leased', 'done', 'dead'];

export interface QueueRecord {
  readonly id: string;
  readonly version: string;
  readonly tenant: string;
  readonly queue: string;
  readonly key: string | null;
  readonly state: string;
  readonly payload: unknown;
  readonly attempts: number;
  readonly maxAttempts: number;
  readonly enqueuedAt: number;
  readonly visibleAt: number;
  readonly leaseOwner: string | null;
  readonly leaseId: string | null;
  readonly lastError: string | null;
  readonly deadReason: string | null;
  readonly finishedAt: number | null;
}

export function isValidQueueName(value: unknown): value is string {
  return typeof value === 'string' && value.length >= 1 && value.length <= MAX_QUEUE_NAME_LENGTH && NAME.test(value);
}

export function isValidTenant(value: unknown): value is string {
  return typeof value === 'string' && value.length <= MAX_QUEUE_NAME_LENGTH && NAME.test(value);
}

export function isValidKey(value: unknown): value is string {
  return (
    typeof value === 'string' &&
    value.length >= 1 &&
    value.length <= MAX_QUEUE_KEY_LENGTH &&
    !value.includes('\n') &&
    !value.includes('\0')
  );
}

export function isValidQueueCollection(value: unknown): value is string {
  return typeof value === 'string' && COLLECTION.test(value);
}

export function queueDocumentId(tenant: string, queue: string, key: string): string {
  return `q${sha256Hex(`${tenant}\n${queue}\n${key}`).slice(0, 40)}`;
}

export function truncateQueueError(value: string): string {
  return value.length <= MAX_QUEUE_ERROR_LENGTH ? value : value.slice(0, MAX_QUEUE_ERROR_LENGTH);
}

export function queueError(code: 'queue_invalid_options' | 'queue_invalid_record', message: string, status: number | null = null): SdkError {
  return createSdkError(status === null ? 'invalid' : 'http', code, message, status);
}

export function invalidQueue<T>(message: string): SdkResult<T> {
  return fail(queueError('queue_invalid_options', message));
}

export function isStale(error: SdkError): boolean {
  return error.code === 'precondition_failed' || error.code === 'document_not_found' || error.status === 404 || error.status === 412;
}

export function isDuplicate(error: SdkError): boolean {
  return error.status === 409 || error.code === 'unique_violation' || error.code === 'conflict';
}

export function isDuration(value: number, min: number): boolean {
  return Number.isSafeInteger(value) && value >= min;
}

export function newLeaseId(): string {
  const bytes = new Uint8Array(16);
  crypto.getRandomValues(bytes);
  let out = '';
  for (let index = 0; index < bytes.length; index++) {
    out += (bytes[index] ?? 0).toString(16).padStart(2, '0');
  }
  return out;
}

export function isJsonValue(value: unknown, depth: number): value is JsonValue {
  if (depth > 64) {
    return false;
  }
  if (value === null || typeof value === 'string' || typeof value === 'boolean') {
    return true;
  }
  if (typeof value === 'number') {
    return Number.isFinite(value);
  }
  if (Array.isArray(value)) {
    for (const item of value) {
      if (!isJsonValue(item, depth + 1)) {
        return false;
      }
    }
    return true;
  }
  if (typeof value === 'object') {
    const proto: unknown = Object.getPrototypeOf(value);
    if (proto !== Object.prototype && proto !== null) {
      return false;
    }
    for (const item of Object.values(value)) {
      if (!isJsonValue(item, depth + 1)) {
        return false;
      }
    }
    return true;
  }
  return false;
}

export function newQueueRecord(
  id: string | null,
  tenant: string,
  queue: string,
  key: string | null,
  payload: JsonValue,
  maxAttempts: number,
  now: number,
  visibleAt: number,
): Record<string, JsonValue> {
  return {
    ...(id === null ? {} : { id }),
    [F.format]: QUEUE_FORMAT_VERSION,
    [F.tenant]: tenant,
    [F.queue]: queue,
    [F.key]: key,
    [F.state]: 'ready',
    [F.payload]: payload,
    [F.attempts]: 0,
    [F.maxAttempts]: maxAttempts,
    [F.enqueuedAt]: now,
    [F.visibleAt]: visibleAt,
  };
}

function str(data: Readonly<Record<string, unknown>>, name: string): string | null {
  const value = Object.hasOwn(data, name) ? data[name] : undefined;
  return typeof value === 'string' ? value : null;
}

function int(data: Readonly<Record<string, unknown>>, name: string, max: number): number | null {
  const value = Object.hasOwn(data, name) ? data[name] : undefined;
  return typeof value === 'number' && Number.isSafeInteger(value) && Math.abs(value) <= max ? value : null;
}

const INT32 = 2_147_483_647;

export function readQueueRecord(document: StoredDocument): QueueRecord | null {
  const data: unknown = document.data;
  if (typeof data !== 'object' || data === null || Array.isArray(data)) {
    return null;
  }
  const record = data as Readonly<Record<string, unknown>>;
  const format = int(record, F.format, INT32);
  const tenant = str(record, F.tenant);
  const queue = str(record, F.queue);
  const state = str(record, F.state);
  const attempts = int(record, F.attempts, INT32);
  const maxAttempts = int(record, F.maxAttempts, INT32);
  const enqueuedAt = int(record, F.enqueuedAt, Number.MAX_SAFE_INTEGER);
  const visibleAt = int(record, F.visibleAt, Number.MAX_SAFE_INTEGER);
  if (
    format !== QUEUE_FORMAT_VERSION ||
    tenant === null ||
    queue === null ||
    state === null ||
    attempts === null ||
    maxAttempts === null ||
    enqueuedAt === null ||
    visibleAt === null
  ) {
    return null;
  }
  return {
    id: document.id,
    version: document.updatedAt,
    tenant,
    queue,
    key: str(record, F.key),
    state,
    payload: Object.hasOwn(record, F.payload) ? record[F.payload] : undefined,
    attempts,
    maxAttempts,
    enqueuedAt,
    visibleAt,
    leaseOwner: str(record, F.leaseOwner),
    leaseId: str(record, F.leaseId),
    lastError: str(record, F.lastError),
    deadReason: str(record, F.deadReason),
    finishedAt: int(record, F.finishedAt, Number.MAX_SAFE_INTEGER),
  };
}

export function parseState(value: string): QueueMessageState {
  return (STATES as readonly string[]).includes(value) ? (value as QueueMessageState) : 'ready';
}

export function backoffMs(attempt: number, baseMs: number, maxMs: number): number {
  if (baseMs <= 0) {
    return 0;
  }
  const exponent = Math.max(0, Math.min(attempt - 1, 30));
  const scaled = baseMs * 2 ** exponent;
  return scaled > maxMs ? maxMs : scaled;
}
