import type { CollectionHandle } from './collection.js';
import type { DatabaseClient } from './database.js';
import { abortedError } from './http-errors.js';
import { fail, ok, type SdkResult } from './result.js';
import type { UntypedShape } from './schema.js';
import type { StoredDocument } from './types.js';
import { JobWorker } from './jobs-worker.js';
import {
  DEFAULT_JOBS_COLLECTION,
  DEFAULT_MAX_ATTEMPTS,
  DEFAULT_RETRY_DELAY_MS,
  MAX_ATTEMPTS_LIMIT,
  MAX_RETRY_DELAY_MS,
  MIN_INTERVAL_MS,
  invalid,
  isConflict,
  isMissing,
  isTimestamp,
  isValidCollectionName,
  isValidJobId,
  isValidJobName,
  jobsCollectionRequest,
  jobsError,
  newJobData,
  parseJob,
  toMillis,
  type ParsedJob,
} from './jobs-record.js';
import type {
  AnyJobRecord,
  JobBackoff,
  JobName,
  JobPage,
  JobPayloads,
  JobQueueOptions,
  JobRecord,
  JobSetupResult,
  JobHandlers,
  JobWorkerOptions,
  ListJobsOptions,
  ScheduleAtOptions,
  ScheduleEveryOptions,
  ScheduleJobOptions,
} from './jobs-types.js';

const CAS_ATTEMPTS = 8;
const REQUIRED_FIELDS: readonly string[] = jobsCollectionRequest(DEFAULT_JOBS_COLLECTION).fields?.map((spec) => spec.name) ?? [];

export type JobsCollection = CollectionHandle<UntypedShape>;

interface ResolvedRetry {
  readonly maxAttempts: number;
  readonly retryDelayMs: number;
  readonly backoff: JobBackoff;
}

function resolveRetry(options: ScheduleJobOptions | undefined): SdkResult<ResolvedRetry> {
  const maxAttempts = options?.maxAttempts ?? DEFAULT_MAX_ATTEMPTS;
  const retryDelayMs = options?.retryDelayMs ?? DEFAULT_RETRY_DELAY_MS;
  const backoff = options?.backoff ?? 'exponential';
  if (!Number.isSafeInteger(maxAttempts) || maxAttempts < 1 || maxAttempts > MAX_ATTEMPTS_LIMIT) {
    return invalid(`maxAttempts must be an integer from 1 to ${MAX_ATTEMPTS_LIMIT}.`);
  }
  if (!Number.isSafeInteger(retryDelayMs) || retryDelayMs < 0 || retryDelayMs > MAX_RETRY_DELAY_MS) {
    return invalid(`retryDelayMs must be an integer from 0 to ${MAX_RETRY_DELAY_MS}.`);
  }
  if (backoff !== 'fixed' && backoff !== 'exponential') {
    return invalid("backoff must be 'fixed' or 'exponential'.");
  }
  return ok({ maxAttempts, retryDelayMs, backoff });
}

function isJsonValue(value: unknown, depth: number): boolean {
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

function pause(ms: number, signal?: AbortSignal): Promise<boolean> {
  return new Promise((resolve) => {
    if (signal?.aborted === true) {
      resolve(false);
      return;
    }
    const done = (completed: boolean): void => {
      clearTimeout(timer);
      signal?.removeEventListener('abort', onAbort);
      resolve(completed);
    };
    const onAbort = (): void => done(false);
    const timer = setTimeout(() => done(true), ms);
    (timer as { unref?: () => void }).unref?.();
    signal?.addEventListener('abort', onAbort, { once: true });
  });
}

export function asList<T>(value: T | readonly T[] | undefined): readonly T[] | undefined {
  if (value === undefined) {
    return undefined;
  }
  return Array.isArray(value) ? (value as readonly T[]) : [value as T];
}

export class JobQueue<TJobs extends JobPayloads = JobPayloads> {
  readonly db: DatabaseClient;
  readonly collectionName: string;
  readonly #now: () => number;
  readonly #collection: JobsCollection;
  #region: string | null = null;

  constructor(db: DatabaseClient, options?: JobQueueOptions) {
    this.db = db;
    this.collectionName = options?.collection ?? DEFAULT_JOBS_COLLECTION;
    this.#now = options?.now ?? Date.now;
    this.#collection = db.collection(this.collectionName);
  }

  get collection(): JobsCollection {
    return this.#collection;
  }

  now(): number {
    return this.#now();
  }

  worker(handlers: JobHandlers<TJobs>, options?: JobWorkerOptions): JobWorker<TJobs> {
    return new JobWorker(this, handlers, options);
  }

  async verifyRegion(signal?: AbortSignal): Promise<SdkResult<string>> {
    if (this.#region !== null) {
      return ok(this.#region);
    }
    const details = await this.db.get(signal === undefined ? undefined : { signal });
    if (!details.ok) {
      return details;
    }
    const regions = details.data.regions ?? [];
    const region = regions[0];
    if (regions.length !== 1 || region === undefined) {
      return fail(
        jobsError(
          'jobs_region_not_single',
          `Jobs need a database served from exactly one region; '${this.db.name}' is served from ${regions.length === 0 ? 'every region' : `[${regions.join(', ')}]`}. Create a dedicated database with one region.`,
        ),
      );
    }
    this.#region = region;
    return ok(region);
  }

  async setup(options?: { readonly signal?: AbortSignal }): Promise<SdkResult<JobSetupResult>> {
    if (!isValidCollectionName(this.collectionName)) {
      return invalid('collection must be a lowercase name such as jobs.');
    }
    const region = await this.verifyRegion(options?.signal);
    if (!region.ok) {
      return region;
    }
    const request = options?.signal === undefined ? undefined : { signal: options.signal };
    const created = await this.db.createCollection(jobsCollectionRequest(this.collectionName), request);
    if (created.ok) {
      return ok({ collection: this.collectionName, region: region.data, created: true });
    }
    if (created.error.status !== 409) {
      return created;
    }
    const existing = await this.db.getCollection(this.collectionName, request);
    if (!existing.ok) {
      return existing;
    }
    const names = new Set(existing.data.fields.map((spec) => spec.name));
    const missing = REQUIRED_FIELDS.filter((name) => !names.has(name));
    if (existing.data.mode !== 'Schema' || missing.length > 0) {
      return fail(
        jobsError(
          'jobs_invalid_record',
          `Collection '${this.collectionName}' exists but is not a jobs collection${missing.length > 0 ? ` (missing ${missing.join(', ')})` : ''}. Use a dedicated collection.`,
        ),
      );
    }
    return ok({ collection: this.collectionName, region: region.data, created: false });
  }

  schedule<K extends JobName<TJobs>>(name: K, payload: TJobs[K], options?: ScheduleJobOptions): Promise<SdkResult<JobRecord<K, TJobs[K]>>> {
    return this.at(this.#now(), name, payload, options);
  }

  after<K extends JobName<TJobs>>(
    delayMs: number,
    name: K,
    payload: TJobs[K],
    options?: ScheduleAtOptions,
  ): Promise<SdkResult<JobRecord<K, TJobs[K]>>> {
    if (!Number.isSafeInteger(delayMs) || delayMs < 0) {
      return Promise.resolve(invalid('delayMs must be a non-negative integer.'));
    }
    const now = options?.now === undefined ? this.#now() : toMillis(options.now);
    return this.#create(name, payload, now + delayMs, null, options);
  }

  at<K extends JobName<TJobs>>(
    when: number | Date,
    name: K,
    payload: TJobs[K],
    options?: ScheduleJobOptions,
  ): Promise<SdkResult<JobRecord<K, TJobs[K]>>> {
    return this.#create(name, payload, toMillis(when), null, options);
  }

  every<K extends JobName<TJobs>>(
    intervalMs: number,
    name: K,
    payload: TJobs[K],
    options?: ScheduleEveryOptions,
  ): Promise<SdkResult<JobRecord<K, TJobs[K]>>> {
    if (!Number.isSafeInteger(intervalMs) || intervalMs < MIN_INTERVAL_MS) {
      return Promise.resolve(invalid(`intervalMs must be an integer of at least ${MIN_INTERVAL_MS}.`));
    }
    const now = options?.now === undefined ? this.#now() : toMillis(options.now);
    const first = options?.startAt === undefined ? now + intervalMs : toMillis(options.startAt);
    return this.#create(name, payload, first, intervalMs, options);
  }

  async get(id: string, options?: { readonly signal?: AbortSignal }): Promise<SdkResult<AnyJobRecord<TJobs> | null>> {
    if (!isValidJobId(id)) {
      return invalid('Job id must match ^[A-Za-z0-9_-]{1,128}$.');
    }
    const loaded = await this.load(id, options?.signal);
    if (!loaded.ok) {
      return loaded;
    }
    return ok(loaded.data === null ? null : (loaded.data.record as AnyJobRecord<TJobs>));
  }

  async list(options?: ListJobsOptions<JobName<TJobs>>): Promise<SdkResult<JobPage<AnyJobRecord<TJobs>>>> {
    const limit = options?.limit ?? 50;
    if (!Number.isSafeInteger(limit) || limit < 1 || limit > 500) {
      return invalid('limit must be an integer from 1 to 500.');
    }
    const statuses = asList(options?.status);
    const names = asList(options?.name);
    const where = {
      ...(statuses === undefined ? {} : { status: { in: [...statuses] } }),
      ...(names === undefined ? {} : { name: { in: [...names] } }),
    };
    const page = await this.#collection.list({
      ...(statuses === undefined && names === undefined ? {} : { where }),
      sort: ['createdAt', 'id'],
      limit,
      includeTotal: false,
      cache: 'no-store',
      ...(options?.cursor === undefined ? {} : { cursor: options.cursor }),
      ...(options?.signal === undefined ? {} : { signal: options.signal }),
    });
    if (!page.ok) {
      return page;
    }
    const items: AnyJobRecord<TJobs>[] = [];
    for (const doc of page.data.items) {
      const parsed = parseJob(doc);
      if (parsed.ok) {
        items.push(parsed.data.record as AnyJobRecord<TJobs>);
      }
    }
    return ok({ items, nextCursor: page.data.nextCursor ?? null });
  }

  async cancel(id: string, options?: { readonly signal?: AbortSignal }): Promise<SdkResult<AnyJobRecord<TJobs>>> {
    if (!isValidJobId(id)) {
      return invalid('Job id must match ^[A-Za-z0-9_-]{1,128}$.');
    }
    for (let attempt = 0; attempt < CAS_ATTEMPTS; attempt++) {
      const loaded = await this.load(id, options?.signal);
      if (!loaded.ok) {
        return loaded;
      }
      if (loaded.data === null) {
        return fail(jobsError('job_not_found', `Job '${id}' does not exist.`));
      }
      const current = loaded.data.record;
      if (current.status === 'succeeded' || current.status === 'failed' || current.status === 'cancelled') {
        return ok(current as AnyJobRecord<TJobs>);
      }
      const updated = await this.#collection.update(
        id,
        { status: 'cancelled', due_at: null, lease_token: null, lease_until: null, completed_at: this.#now() },
        { expectedUpdatedAt: current.updatedAt, ...(options?.signal === undefined ? {} : { signal: options.signal }) },
      );
      if (updated.ok) {
        const parsed = parseJob(updated.data);
        return parsed.ok ? ok(parsed.data.record as AnyJobRecord<TJobs>) : parsed;
      }
      if (isMissing(updated.error)) {
        return fail(jobsError('job_not_found', `Job '${id}' does not exist.`));
      }
      if (!isConflict(updated.error)) {
        return updated;
      }
      if (!(await pause(20 * (attempt + 1), options?.signal))) {
        return fail(abortedError(options?.signal?.reason));
      }
    }
    return fail(jobsError('job_conflict', `Job '${id}' kept changing; cancellation did not apply. Try again.`));
  }

  async remove(id: string, options?: { readonly signal?: AbortSignal }): Promise<SdkResult<boolean>> {
    if (!isValidJobId(id)) {
      return invalid('Job id must match ^[A-Za-z0-9_-]{1,128}$.');
    }
    const removed = await this.#collection.delete(id, options?.signal === undefined ? undefined : { signal: options.signal });
    if (removed.ok) {
      return ok(true);
    }
    return isMissing(removed.error) ? ok(false) : removed;
  }

  async load(id: string, signal?: AbortSignal): Promise<SdkResult<ParsedJob | null>> {
    const doc = await this.#collection.get(id, { cache: 'no-store', ...(signal === undefined ? {} : { signal }) });
    if (!doc.ok) {
      return isMissing(doc.error) ? ok(null) : doc;
    }
    return parseJob(doc.data);
  }

  async #create<K extends JobName<TJobs>>(
    name: K,
    payload: TJobs[K],
    runAt: number,
    intervalMs: number | null,
    options: ScheduleJobOptions | undefined,
  ): Promise<SdkResult<JobRecord<K, TJobs[K]>>> {
    if (typeof name !== 'string' || !isValidJobName(name)) {
      return invalid('Job name must match ^[A-Za-z][A-Za-z0-9_.:-]{0,127}$.');
    }
    if (!isTimestamp(runAt)) {
      return invalid('The run time must be a non-negative integer of epoch milliseconds or a valid Date.');
    }
    if (!isJsonValue(payload, 0)) {
      return invalid('Job payload must be plain JSON.');
    }
    if (options?.id !== undefined && !isValidJobId(options.id)) {
      return invalid('Job id must match ^[A-Za-z0-9_-]{1,128}$.');
    }
    const retry = resolveRetry(options);
    if (!retry.ok) {
      return retry;
    }
    const data = newJobData(name, payload, runAt, intervalMs, retry.data.maxAttempts, retry.data.retryDelayMs, retry.data.backoff);
    const request = options?.signal === undefined ? undefined : { signal: options.signal };
    let stored: StoredDocument | null = null;
    if (options?.id === undefined) {
      const inserted = await this.#collection.insert(data, request);
      if (!inserted.ok) {
        return inserted;
      }
      stored = inserted.data;
    } else {
      const jobId = options.id;
      const tx = this.db.beginTransaction();
      tx.create(this.collectionName, data, { id: jobId });
      const committed = await tx.commit(request);
      if (!committed.ok) {
        return committed.error.status === 409 ? fail(jobsError('job_exists', `Job '${jobId}' already exists.`, committed.error)) : committed;
      }
      const document = committed.data.results[0]?.document;
      if (document === undefined) {
        const loaded = await this.load(jobId, options.signal);
        if (!loaded.ok) {
          return loaded;
        }
        if (loaded.data === null) {
          return fail(jobsError('job_not_found', `Job '${jobId}' was created but could not be read back.`));
        }
        return ok(loaded.data.record as JobRecord<K, TJobs[K]>);
      }
      stored = document;
    }
    const parsed = parseJob(stored);
    return parsed.ok ? ok(parsed.data.record as JobRecord<K, TJobs[K]>) : parsed;
  }
}
