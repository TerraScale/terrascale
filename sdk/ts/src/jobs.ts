import type { DatabaseClient } from './database.js';
import { JobQueue } from './jobs-queue.js';
import type { JobPayloads, JobQueueOptions } from './jobs-types.js';

export function createJobQueue<TJobs extends JobPayloads = JobPayloads>(db: DatabaseClient, options?: JobQueueOptions): JobQueue<TJobs> {
  return new JobQueue<TJobs>(db, options);
}

export { JobQueue, type JobsCollection } from './jobs-queue.js';
export {
  DEFAULT_CONCURRENCY,
  DEFAULT_LEASE_MS,
  DEFAULT_POLL_MS,
  MAX_CONCURRENCY,
  MAX_LEASE_MS,
  MIN_LEASE_MS,
  JobWorker,
} from './jobs-worker.js';
export {
  DEFAULT_JOBS_COLLECTION,
  DEFAULT_MAX_ATTEMPTS,
  DEFAULT_RETRY_DELAY_MS,
  MAX_ATTEMPTS_LIMIT,
  MAX_RETRY_DELAY_MS,
  MIN_INTERVAL_MS,
} from './jobs-record.js';
export type {
  AnyJobRecord,
  JobBackoff,
  JobContext,
  JobHandler,
  JobHandlers,
  JobName,
  JobPage,
  JobPayloads,
  JobQueueOptions,
  JobRecord,
  JobRetryOptions,
  JobRunOutcome,
  JobRunReport,
  JobRunResult,
  JobRunSummary,
  JobSetupResult,
  JobStatus,
  JobsErrorCode,
  JobWorkerEvent,
  JobWorkerOptions,
  ListJobsOptions,
  ScheduleAtOptions,
  ScheduleEveryOptions,
  ScheduleJobOptions,
} from './jobs-types.js';
