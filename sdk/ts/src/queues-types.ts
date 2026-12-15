export type QueueMessageState = 'ready' | 'leased' | 'done' | 'dead';

export type QueueErrorCode = 'queue_invalid_options' | 'queue_invalid_record';

export interface QueueClientOptions {
  readonly collection?: string;
  readonly tenant?: string;
  readonly visibilityTimeoutMs?: number;
  readonly maxAttempts?: number;
  readonly retryBaseDelayMs?: number;
  readonly retryMaxDelayMs?: number;
  readonly scanLimit?: number;
  readonly keepCompletedKeys?: boolean;
  readonly consumerId?: string;
  readonly now?: () => number;
}

export interface ResolvedQueueOptions {
  readonly collection: string;
  readonly tenant: string;
  readonly visibilityTimeoutMs: number;
  readonly maxAttempts: number;
  readonly retryBaseDelayMs: number;
  readonly retryMaxDelayMs: number;
  readonly scanLimit: number;
  readonly keepCompletedKeys: boolean;
  readonly consumerId: string;
}

export interface QueueRequestOptions {
  readonly signal?: AbortSignal;
}

export interface QueueHandleOptions<T> {
  readonly decode?: (payload: unknown) => T;
}

export interface EnqueueOptions extends QueueRequestOptions {
  readonly idempotencyKey?: string;
  readonly delayMs?: number;
  readonly maxAttempts?: number;
}

export interface LeaseOptions extends QueueRequestOptions {
  readonly visibilityTimeoutMs?: number;
}

export interface RetryOptions extends QueueRequestOptions {
  readonly error?: string;
  readonly delayMs?: number;
}

export interface DeadLetterOptions extends QueueRequestOptions {
  readonly error?: string;
}

export interface ListDeadLettersOptions extends QueueRequestOptions {
  readonly limit?: number;
  readonly cursor?: string | null;
}

export interface RequeueOptions extends QueueRequestOptions {
  readonly delayMs?: number;
}

export interface QueueStoreReady {
  readonly collection: string;
  readonly created: boolean;
}

export interface QueueEnqueued {
  readonly status: 'enqueued';
  readonly id: string;
  readonly key: string | null;
  readonly visibleAt: number;
}

export interface QueueDuplicate {
  readonly status: 'duplicate';
  readonly id: string;
  readonly key: string;
  readonly state: QueueMessageState;
  readonly attempts: number;
}

export type QueueEnqueueResult = QueueEnqueued | QueueDuplicate;

export interface QueueLease<T = unknown> {
  readonly id: string;
  readonly tenant: string;
  readonly queue: string;
  readonly key: string | null;
  readonly payload: T;
  readonly attempt: number;
  readonly maxAttempts: number;
  readonly enqueuedAt: number;
  readonly expiresAt: number;
  readonly leaseId: string;
  readonly version: string;
  readonly lastError: string | null;
}

export interface QueueLeaseLost {
  readonly status: 'lease_lost';
  readonly id: string;
}

export interface QueueLeaseExtended<T = unknown> {
  readonly status: 'extended';
  readonly lease: QueueLease<T>;
}

export interface QueueAcked {
  readonly status: 'acked';
  readonly id: string;
  readonly retained: boolean;
}

export interface QueueRetryScheduled {
  readonly status: 'retry_scheduled';
  readonly id: string;
  readonly attempt: number;
  readonly visibleAt: number;
}

export interface QueueDeadLettered {
  readonly status: 'dead_lettered';
  readonly id: string;
  readonly reason: string;
  readonly attempts: number;
}

export type QueueExtendResult<T = unknown> = QueueLeaseExtended<T> | QueueLeaseLost;

export type QueueAckResult = QueueAcked | QueueLeaseLost;

export type QueueRetryResult = QueueRetryScheduled | QueueDeadLettered | QueueLeaseLost;

export type QueueDeadLetterResult = QueueDeadLettered | QueueLeaseLost;

export interface QueueDeadLetter {
  readonly tenant: string;
  readonly queue: string;
  readonly id: string;
  readonly key: string | null;
  readonly reason: string;
  readonly attempts: number;
  readonly maxAttempts: number;
  readonly lastError: string | null;
  readonly enqueuedAt: number;
  readonly deadAt: number | null;
  readonly payload: unknown;
  readonly version: string;
}

export interface QueueDeadLetterPage {
  readonly items: readonly QueueDeadLetter[];
  readonly nextCursor: string | null;
}

export interface QueueRequeued {
  readonly status: 'requeued';
  readonly id: string;
  readonly visibleAt: number;
}

export interface QueueRecordChanged {
  readonly status: 'record_changed';
  readonly id: string;
}

export type QueueRequeueResult = QueueRequeued | QueueRecordChanged;

export interface QueueRecordDeleted {
  readonly status: 'deleted';
  readonly id: string;
}

export type QueueDeleteDeadLetterResult = QueueRecordDeleted | QueueRecordChanged;
