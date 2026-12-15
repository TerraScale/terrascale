import { createSdkError, fail, ok, type SdkError, type SdkResult } from './result.js';
import type { CreateCollectionRequest, JsonObject, JsonValue, StoredDocument } from './types.js';
import type { JobBackoff, JobRecord, JobsErrorCode, JobStatus } from './jobs-types.js';

export const DEFAULT_JOBS_COLLECTION = 'jobs';
export const DEFAULT_MAX_ATTEMPTS = 3;
export const DEFAULT_RETRY_DELAY_MS = 10_000;
export const MAX_RETRY_DELAY_MS = 3_600_000;
export const MIN_INTERVAL_MS = 1_000;
export const MAX_ATTEMPTS_LIMIT = 100;
export const MAX_ERROR_LENGTH = 2_000;

const STATUSES: readonly JobStatus[] = ['scheduled', 'running', 'succeeded', 'failed', 'cancelled'];
const COLLECTION_NAME = /^[a-z][a-z0-9_]{0,62}$/;
const JOB_NAME = /^[A-Za-z][A-Za-z0-9_.:-]{0,127}$/;
const JOB_ID = /^[A-Za-z0-9_-]{1,128}$/;

export function jobsCollectionRequest(name: string): CreateCollectionRequest {
  return {
    name,
    mode: 'Schema',
    fields: [
      { name: 'name', type: 'Text', required: true, maxLength: 128 },
      { name: 'payload', type: 'Json' },
      { name: 'status', type: 'Text', required: true, allowedValues: [...STATUSES] },
      { name: 'run_at', type: 'Whole', required: true },
      { name: 'slot_at', type: 'Whole', required: true },
      { name: 'due_at', type: 'Whole' },
      { name: 'interval_ms', type: 'Whole' },
      { name: 'attempt', type: 'Whole', required: true },
      { name: 'max_attempts', type: 'Whole', required: true },
      { name: 'retry_delay_ms', type: 'Whole', required: true },
      { name: 'backoff', type: 'Text', required: true, allowedValues: ['fixed', 'exponential'] },
      { name: 'lease_token', type: 'Text' },
      { name: 'lease_until', type: 'Whole' },
      { name: 'worker_id', type: 'Text' },
      { name: 'finished_token', type: 'Text' },
      { name: 'runs', type: 'Whole', required: true },
      { name: 'last_error', type: 'Text' },
      { name: 'last_run_at', type: 'Whole' },
      { name: 'completed_at', type: 'Whole' },
    ],
    indexes: [{ name: 'jobs_due', fields: ['due_at'] }],
  };
}

const JOB_ERROR_STATUS: Readonly<Record<JobsErrorCode, number | null>> = {
  jobs_region_not_single: null,
  jobs_invalid_options: null,
  jobs_invalid_record: null,
  job_not_found: 404,
  job_exists: 409,
  job_conflict: 409,
};

export function jobsError(code: JobsErrorCode, message: string, cause?: unknown): SdkError {
  const status = JOB_ERROR_STATUS[code];
  return createSdkError(status === null ? 'invalid' : 'http', code, message, status, cause);
}

export function invalid<T>(message: string): SdkResult<T> {
  return fail(jobsError('jobs_invalid_options', message));
}

export function isValidCollectionName(value: string): boolean {
  return COLLECTION_NAME.test(value);
}

export function isValidJobName(value: string): boolean {
  return JOB_NAME.test(value);
}

export function isValidJobId(value: string): boolean {
  return JOB_ID.test(value);
}

export function isConflict(error: SdkError): boolean {
  return error.code === 'precondition_failed' || error.status === 412;
}

export function isMissing(error: SdkError): boolean {
  return error.status === 404 || error.code === 'document_not_found';
}

export function toMillis(value: number | Date): number {
  return value instanceof Date ? value.getTime() : value;
}

export function isTimestamp(value: number): boolean {
  return Number.isSafeInteger(value) && value >= 0;
}

export function randomToken(): string {
  const bytes = new Uint8Array(16);
  crypto.getRandomValues(bytes);
  let out = '';
  for (let index = 0; index < bytes.length; index++) {
    out += (bytes[index] ?? 0).toString(16).padStart(2, '0');
  }
  return out;
}

export function truncateError(value: unknown): string {
  const text = value instanceof Error ? `${value.name}: ${value.message}` : typeof value === 'string' ? value : safeString(value);
  return text.length > MAX_ERROR_LENGTH ? text.slice(0, MAX_ERROR_LENGTH) : text;
}

function safeString(value: unknown): string {
  try {
    return String(value);
  } catch {
    return 'Job handler failed.';
  }
}

export function retryDelay(record: { readonly retryDelayMs: number; readonly backoff: JobBackoff }, attempt: number): number {
  if (record.backoff === 'fixed') {
    return Math.min(record.retryDelayMs, MAX_RETRY_DELAY_MS);
  }
  const exponent = Math.max(0, Math.min(attempt - 1, 30));
  return Math.min(record.retryDelayMs * 2 ** exponent, MAX_RETRY_DELAY_MS);
}

export function nextSlot(slotAt: number, intervalMs: number, now: number): number {
  const next = slotAt + intervalMs;
  if (next > now) {
    return next;
  }
  return slotAt + (Math.floor((now - slotAt) / intervalMs) + 1) * intervalMs;
}

function readInt(data: Record<string, unknown>, key: string): number | null | undefined {
  const value = data[key];
  if (value === null || value === undefined) {
    return null;
  }
  return typeof value === 'number' && Number.isSafeInteger(value) ? value : undefined;
}

function readText(data: Record<string, unknown>, key: string): string | null | undefined {
  const value = data[key];
  if (value === null || value === undefined) {
    return null;
  }
  return typeof value === 'string' ? value : undefined;
}

function isStatus(value: string | null | undefined): value is JobStatus {
  return value === 'scheduled' || value === 'running' || value === 'succeeded' || value === 'failed' || value === 'cancelled';
}

function isBackoff(value: string | null | undefined): value is JobBackoff {
  return value === 'fixed' || value === 'exponential';
}

export interface ParsedJob {
  readonly record: JobRecord;
  readonly leaseToken: string | null;
  readonly finishedToken: string | null;
}

export function parseJob(doc: StoredDocument): SdkResult<ParsedJob> {
  const data = doc.data as Record<string, unknown>;
  const name = readText(data, 'name');
  const status = readText(data, 'status');
  const backoff = readText(data, 'backoff');
  const runAt = readInt(data, 'run_at');
  const slotAt = readInt(data, 'slot_at');
  const attempt = readInt(data, 'attempt');
  const maxAttempts = readInt(data, 'max_attempts');
  const retryDelayMs = readInt(data, 'retry_delay_ms');
  const runs = readInt(data, 'runs');
  const dueAt = readInt(data, 'due_at');
  const intervalMs = readInt(data, 'interval_ms');
  const leaseUntil = readInt(data, 'lease_until');
  const lastRunAt = readInt(data, 'last_run_at');
  const completedAt = readInt(data, 'completed_at');
  const leaseToken = readText(data, 'lease_token');
  const finishedToken = readText(data, 'finished_token');
  const workerId = readText(data, 'worker_id');
  const lastError = readText(data, 'last_error');
  if (
    typeof name !== 'string' ||
    !isValidJobName(name) ||
    !isStatus(status) ||
    !isBackoff(backoff) ||
    typeof runAt !== 'number' ||
    typeof slotAt !== 'number' ||
    typeof attempt !== 'number' ||
    typeof maxAttempts !== 'number' ||
    maxAttempts < 1 ||
    typeof retryDelayMs !== 'number' ||
    typeof runs !== 'number' ||
    dueAt === undefined ||
    intervalMs === undefined ||
    (intervalMs !== null && intervalMs < MIN_INTERVAL_MS) ||
    leaseUntil === undefined ||
    lastRunAt === undefined ||
    completedAt === undefined ||
    leaseToken === undefined ||
    finishedToken === undefined ||
    workerId === undefined ||
    lastError === undefined
  ) {
    return fail(jobsError('jobs_invalid_record', `Job document '${doc.id}' does not match the jobs schema.`));
  }
  const payload = data['payload'];
  return ok({
    record: {
      id: doc.id,
      name,
      payload: (payload === undefined ? null : payload) as JsonValue,
      status,
      runAt,
      slotAt,
      dueAt,
      intervalMs,
      attempt,
      maxAttempts,
      retryDelayMs,
      backoff,
      leaseUntil,
      workerId,
      runs,
      lastError,
      lastRunAt,
      completedAt,
      createdAt: doc.createdAt,
      updatedAt: doc.updatedAt,
    },
    leaseToken,
    finishedToken,
  });
}

export function newJobData(
  name: string,
  payload: JsonValue,
  runAt: number,
  intervalMs: number | null,
  maxAttempts: number,
  retryDelayMs: number,
  backoff: JobBackoff,
): JsonObject {
  return {
    name,
    payload,
    status: 'scheduled',
    run_at: runAt,
    slot_at: runAt,
    due_at: runAt,
    interval_ms: intervalMs,
    attempt: 0,
    max_attempts: maxAttempts,
    retry_delay_ms: retryDelayMs,
    backoff,
    lease_token: null,
    lease_until: null,
    worker_id: null,
    finished_token: null,
    runs: 0,
    last_error: null,
    last_run_at: null,
    completed_at: null,
  };
}
