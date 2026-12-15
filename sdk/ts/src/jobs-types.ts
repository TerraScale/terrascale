import type { SdkError } from './result.js';
import type { JsonValue } from './types.js';

export type JobPayloads = { readonly [name: string]: JsonValue };

export type JobName<TJobs extends JobPayloads> = Extract<keyof TJobs, string>;

export type JobStatus = 'scheduled' | 'running' | 'succeeded' | 'failed' | 'cancelled';

export type JobBackoff = 'fixed' | 'exponential';

export type JobsErrorCode =
  | 'jobs_region_not_single'
  | 'jobs_invalid_options'
  | 'jobs_invalid_record'
  | 'job_not_found'
  | 'job_exists'
  | 'job_conflict';

export interface JobRecord<TName extends string = string, TPayload extends JsonValue = JsonValue> {
  readonly id: string;
  readonly name: TName;
  readonly payload: TPayload;
  readonly status: JobStatus;
  readonly runAt: number;
  readonly slotAt: number;
  readonly dueAt: number | null;
  readonly intervalMs: number | null;
  readonly attempt: number;
  readonly maxAttempts: number;
  readonly retryDelayMs: number;
  readonly backoff: JobBackoff;
  readonly leaseUntil: number | null;
  readonly workerId: string | null;
  readonly runs: number;
  readonly lastError: string | null;
  readonly lastRunAt: number | null;
  readonly completedAt: number | null;
  readonly createdAt: string;
  readonly updatedAt: string;
}

export type AnyJobRecord<TJobs extends JobPayloads> = {
  [K in JobName<TJobs>]: JobRecord<K, TJobs[K]>;
}[JobName<TJobs>];

export interface JobRetryOptions {
  readonly maxAttempts?: number;
  readonly retryDelayMs?: number;
  readonly backoff?: JobBackoff;
}

export interface ScheduleJobOptions extends JobRetryOptions {
  readonly id?: string;
  readonly signal?: AbortSignal;
}

export interface ScheduleAtOptions extends ScheduleJobOptions {
  readonly now?: number | Date;
}

export interface ScheduleEveryOptions extends ScheduleAtOptions {
  readonly startAt?: number | Date;
}

export interface JobQueueOptions {
  readonly collection?: string;
  readonly now?: () => number;
}

export interface JobSetupResult {
  readonly collection: string;
  readonly region: string;
  readonly created: boolean;
}

export interface ListJobsOptions<TName extends string = string> {
  readonly status?: JobStatus | readonly JobStatus[];
  readonly name?: TName | readonly TName[];
  readonly limit?: number;
  readonly cursor?: string;
  readonly signal?: AbortSignal;
}

export interface JobPage<TRecord> {
  readonly items: readonly TRecord[];
  readonly nextCursor: string | null;
}

export interface JobContext<TName extends string = string> {
  readonly id: string;
  readonly name: TName;
  readonly attempt: number;
  readonly maxAttempts: number;
  readonly scheduledAt: number;
  readonly runs: number;
  readonly intervalMs: number | null;
  readonly workerId: string;
  readonly signal: AbortSignal;
  leaseUntil(): number;
}

export type JobHandler<TPayload extends JsonValue, TName extends string = string> = (
  payload: TPayload,
  context: JobContext<TName>,
) => unknown;

export type JobHandlers<TJobs extends JobPayloads> = {
  readonly [K in JobName<TJobs>]?: JobHandler<TJobs[K], K>;
};

export type JobWorkerEvent =
  | { readonly type: 'claimed'; readonly id: string; readonly name: string; readonly attempt: number; readonly recovered: boolean }
  | { readonly type: 'finished'; readonly result: JobRunResult }
  | { readonly type: 'heartbeat_failed'; readonly id: string; readonly error: SdkError }
  | { readonly type: 'poll_failed'; readonly error: SdkError };

export interface JobWorkerOptions {
  readonly workerId?: string;
  readonly leaseMs?: number;
  readonly concurrency?: number;
  readonly pollMs?: number;
  readonly now?: () => number;
  readonly onEvent?: (event: JobWorkerEvent) => void;
}

export type JobRunOutcome =
  | 'succeeded'
  | 'rescheduled'
  | 'retry_scheduled'
  | 'failed'
  | 'cancelled'
  | 'lease_lost'
  | 'completion_unknown'
  | 'invalid_record';

export interface JobRunResult {
  readonly id: string;
  readonly name: string;
  readonly attempt: number;
  readonly outcome: JobRunOutcome;
  readonly error: string | null;
  readonly nextRunAt: number | null;
}

export interface JobRunReport {
  readonly now: number;
  readonly scanned: number;
  readonly claimed: number;
  readonly recovered: number;
  readonly contended: number;
  readonly results: readonly JobRunResult[];
}

export interface JobRunSummary {
  readonly iterations: number;
  readonly claimed: number;
  readonly results: number;
}
