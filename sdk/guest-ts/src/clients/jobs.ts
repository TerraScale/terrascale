import { callHost, compactObject } from "../host.ts";
import type { HostError, Result } from "../result.ts";

export interface JobScheduleOptions {
  readonly runAt?: string | number | Date;
  readonly delaySeconds?: number;
  readonly dedupeKey?: string;
  readonly maxAttempts?: number;
}

export interface JobScheduleResult {
  readonly id: string;
  readonly dueAt: string;
  readonly deduplicated: boolean;
}

export interface JobCancelResult {
  readonly id: string;
  readonly cancelled: boolean;
  readonly alreadyCancelled: boolean;
}

export interface JobRecord<T = unknown> {
  readonly id: string;
  readonly export: string;
  readonly payload: T;
  readonly dueAt: string;
  readonly state: string;
  readonly attempts: number;
  readonly maxAttempts: number;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly dedupeKey?: string;
  readonly lastError?: string;
  readonly finishedAt?: string;
}

export interface JobsClient {
  schedule<T = unknown>(
    exportName: string,
    payload: T,
    options?: JobScheduleOptions,
  ): Result<JobScheduleResult, HostError>;
  cancel(id: string): Result<JobCancelResult, HostError>;
  get<T = unknown>(id: string): Result<JobRecord<T>, HostError>;
}

export function createJobsClient(): JobsClient {
  return {
    schedule<T = unknown>(exportName: string, payload: T, options?: JobScheduleOptions) {
      const runAt = options?.runAt instanceof Date ? options.runAt.toISOString() : options?.runAt;
      return callHost<JobScheduleResult>(
        "ts_jobs",
        compactObject({
          op: "schedule",
          export: exportName,
          payload,
          runAt,
          delaySeconds: options?.delaySeconds,
          dedupeKey: options?.dedupeKey,
          maxAttempts: options?.maxAttempts,
        }),
      );
    },
    cancel(id) {
      return callHost<JobCancelResult>("ts_jobs", { op: "cancel", id });
    },
    get<T = unknown>(id: string) {
      return callHost<JobRecord<T>>("ts_jobs", { op: "get", id });
    },
  };
}
