import { fail, ok, type SdkError, type SdkResult } from './result.js';
import type { JsonObject, StoredDocument } from './types.js';
import type { JobQueue } from './jobs-queue.js';
import {
  isConflict,
  isMissing,
  jobsError,
  nextSlot,
  parseJob,
  randomToken,
  retryDelay,
  toMillis,
  truncateError,
} from './jobs-record.js';
import type {
  JobContext,
  JobHandler,
  JobHandlers,
  JobPayloads,
  JobRecord,
  JobRunOutcome,
  JobRunReport,
  JobRunResult,
  JobRunSummary,
  JobWorkerEvent,
  JobWorkerOptions,
} from './jobs-types.js';

export const DEFAULT_LEASE_MS = 60_000;
export const MIN_LEASE_MS = 5_000;
export const MAX_LEASE_MS = 3_600_000;
export const DEFAULT_POLL_MS = 5_000;
export const DEFAULT_CONCURRENCY = 4;
export const MAX_CONCURRENCY = 100;

const WORKER_ID = /^[A-Za-z0-9_.:-]{1,128}$/;
const COMPLETION_ATTEMPTS = 4;

type AnyHandler = JobHandler<never, string>;

interface Claim {
  readonly record: JobRecord;
  readonly token: string;
  readonly version: string;
  readonly leaseUntil: number;
  readonly offset: number;
}

interface Scan {
  readonly scanned: number;
  readonly recovered: number;
  readonly contended: number;
  readonly claims: readonly Claim[];
  readonly settled: readonly JobRunResult[];
}

function result(record: JobRecord, attempt: number, outcome: JobRunOutcome, error: string | null, nextRunAt: number | null): JobRunResult {
  return { id: record.id, name: record.name, attempt, outcome, error, nextRunAt };
}

function isUnknownOutcome(error: SdkError): boolean {
  return error.outcomeUnknown === true || error.kind === 'network' || error.kind === 'timeout';
}

function unrefTimer(timer: ReturnType<typeof setTimeout> | ReturnType<typeof setInterval>): void {
  (timer as { unref?: () => void }).unref?.();
}

function pause(ms: number, signal?: AbortSignal): Promise<void> {
  return new Promise((resolve) => {
    if (signal?.aborted === true) {
      resolve();
      return;
    }
    const done = (): void => {
      clearTimeout(timer);
      signal?.removeEventListener('abort', done);
      resolve();
    };
    const timer = setTimeout(done, ms);
    unrefTimer(timer);
    signal?.addEventListener('abort', done, { once: true });
  });
}

function checkInt(value: number, min: number, max: number, label: string): string | null {
  return Number.isSafeInteger(value) && value >= min && value <= max ? null : `${label} must be an integer from ${min} to ${max}.`;
}

export class JobWorker<TJobs extends JobPayloads = JobPayloads> {
  readonly workerId: string;
  readonly leaseMs: number;
  readonly concurrency: number;
  readonly pollMs: number;
  readonly #queue: JobQueue<TJobs>;
  readonly #handlers: ReadonlyMap<string, AnyHandler>;
  readonly #clock: () => number;
  readonly #onEvent: ((event: JobWorkerEvent) => void) | undefined;
  readonly #problem: string | null;
  #running = false;

  constructor(queue: JobQueue<TJobs>, handlers: JobHandlers<TJobs>, options?: JobWorkerOptions) {
    this.#queue = queue;
    this.workerId = options?.workerId ?? `worker-${randomToken().slice(0, 12)}`;
    this.leaseMs = options?.leaseMs ?? DEFAULT_LEASE_MS;
    this.concurrency = options?.concurrency ?? DEFAULT_CONCURRENCY;
    this.pollMs = options?.pollMs ?? DEFAULT_POLL_MS;
    this.#clock = options?.now ?? (() => queue.now());
    this.#onEvent = options?.onEvent;
    const map = new Map<string, AnyHandler>();
    for (const [name, handler] of Object.entries(handlers)) {
      if (typeof handler === 'function') {
        map.set(name, handler as AnyHandler);
      }
    }
    this.#handlers = map;
    this.#problem =
      (WORKER_ID.test(this.workerId) ? null : 'workerId must match ^[A-Za-z0-9_.:-]{1,128}$.') ??
      checkInt(this.leaseMs, MIN_LEASE_MS, MAX_LEASE_MS, 'leaseMs') ??
      checkInt(this.concurrency, 1, MAX_CONCURRENCY, 'concurrency') ??
      checkInt(this.pollMs, 100, 3_600_000, 'pollMs') ??
      (map.size === 0 ? 'Register at least one job handler.' : null);
  }

  async runOnce(now?: number | Date, options?: { readonly signal?: AbortSignal }): Promise<SdkResult<JobRunReport>> {
    const at = now === undefined ? this.#clock() : toMillis(now);
    const scan = await this.#scan(at, this.concurrency, options?.signal);
    if (!scan.ok) {
      return scan;
    }
    const finished = await Promise.all(scan.data.claims.map((claim) => this.#execute(claim, options?.signal)));
    return ok({
      now: at,
      scanned: scan.data.scanned,
      claimed: scan.data.claims.length,
      recovered: scan.data.recovered,
      contended: scan.data.contended,
      results: [...scan.data.settled, ...finished],
    });
  }

  async run(signal: AbortSignal): Promise<SdkResult<JobRunSummary>> {
    if (this.#running) {
      return fail(jobsError('jobs_invalid_options', 'This worker is already running.'));
    }
    this.#running = true;
    const inFlight = new Set<Promise<void>>();
    let iterations = 0;
    let claimed = 0;
    let results = 0;
    let failures = 0;
    try {
      while (!signal.aborted) {
        const free = this.concurrency - inFlight.size;
        if (free <= 0) {
          await Promise.race(inFlight);
          continue;
        }
        iterations++;
        const scan = await this.#scan(this.#clock(), free, signal);
        if (!scan.ok) {
          if (scan.error.kind === 'invalid' || scan.error.code === 'jobs_region_not_single') {
            await Promise.all(inFlight);
            return scan;
          }
          if (scan.error.kind === 'aborted' && signal.aborted) {
            break;
          }
          failures++;
          this.#emit({ type: 'poll_failed', error: scan.error });
          await pause(Math.min(this.pollMs * 2 ** Math.min(failures, 6), 60_000), signal);
          continue;
        }
        failures = 0;
        results += scan.data.settled.length;
        claimed += scan.data.claims.length;
        for (const claim of scan.data.claims) {
          const settle = (): void => {
            results++;
            inFlight.delete(task);
          };
          const task: Promise<void> = this.#execute(claim, signal).then(settle, settle);
          inFlight.add(task);
        }
        if (scan.data.claims.length === 0 && scan.data.settled.length === 0) {
          await Promise.race([pause(this.pollMs, signal), ...inFlight]);
        }
      }
      await Promise.all(inFlight);
      return ok({ iterations, claimed, results });
    } finally {
      this.#running = false;
    }
  }

  #emit(event: JobWorkerEvent): void {
    if (this.#onEvent === undefined) {
      return;
    }
    try {
      this.#onEvent(event);
    } catch {
      return;
    }
  }

  #finish(value: JobRunResult): JobRunResult {
    this.#emit({ type: 'finished', result: value });
    return value;
  }

  async #scan(now: number, slots: number, signal: AbortSignal | undefined): Promise<SdkResult<Scan>> {
    if (!Number.isSafeInteger(now) || now < 0 || !Number.isSafeInteger(now + this.leaseMs)) {
      return fail(jobsError('jobs_invalid_options', 'Use a valid epoch time in milliseconds.'));
    }
    const offset = now - this.#clock();
    if (this.#problem !== null) {
      return fail(jobsError('jobs_invalid_options', this.#problem));
    }
    const region = await this.#queue.verifyRegion(signal);
    if (!region.ok) {
      return region;
    }
    const page = await this.#queue.collection.list({
      where: {
        status: { in: ['scheduled', 'running'] },
        due_at: { lte: now },
        name: { in: [...this.#handlers.keys()] },
      },
      sort: ['due_at', 'id'],
      limit: Math.min(slots * 2, 500),
      includeTotal: false,
      cache: 'no-store',
      ...(signal === undefined ? {} : { signal }),
    });
    if (!page.ok) {
      return page;
    }
    const claims: Claim[] = [];
    const settled: JobRunResult[] = [];
    let recovered = 0;
    let contended = 0;
    for (const doc of page.data.items) {
      if (claims.length >= slots || signal?.aborted === true) {
        break;
      }
      const parsed = parseJob(doc);
      if (!parsed.ok) {
        const marked = await this.#markInvalid(doc);
        if (marked !== null) {
          settled.push(this.#finish(marked));
        }
        continue;
      }
      const record = parsed.data.record;
      const stale = record.status === 'running';
      if (stale && record.attempt >= record.maxAttempts) {
        const exhausted = await this.#exhaust(record, now);
        if (exhausted === null) {
          contended++;
        } else {
          recovered++;
          settled.push(this.#finish(exhausted));
        }
        continue;
      }
      const claim = await this.#claim(record, this.#clock() + offset, offset);
      if (!claim.ok) {
        if (claims.length === 0 && settled.length === 0) {
          return claim;
        }
        this.#emit({ type: 'poll_failed', error: claim.error });
        break;
      }
      if (claim.data === null) {
        contended++;
        continue;
      }
      if (stale) {
        recovered++;
      }
      this.#emit({ type: 'claimed', id: record.id, name: record.name, attempt: claim.data.record.attempt, recovered: stale });
      claims.push(claim.data);
    }
    return ok({ scanned: page.data.items.length, recovered, contended, claims, settled });
  }

  async #claim(record: JobRecord, now: number, offset: number): Promise<SdkResult<Claim | null>> {
    const token = randomToken();
    const leaseUntil = now + this.leaseMs;
    const attempt = record.attempt + 1;
    const updated = await this.#queue.collection.update(
      record.id,
      {
        status: 'running',
        attempt,
        lease_token: token,
        lease_until: leaseUntil,
        due_at: leaseUntil,
        worker_id: this.workerId,
        last_run_at: now,
      },
      { expectedUpdatedAt: record.updatedAt },
    );
    if (updated.ok) {
      return this.#claimFrom(updated.data, token, leaseUntil, offset);
    }
    if (isConflict(updated.error) || isMissing(updated.error)) {
      return ok(null);
    }
    if (!isUnknownOutcome(updated.error)) {
      return updated;
    }
    const check = await this.#queue.load(record.id);
    if (!check.ok || check.data === null || check.data.leaseToken !== token) {
      return ok(null);
    }
    return ok({ record: check.data.record, token, version: check.data.record.updatedAt, leaseUntil, offset });
  }

  #claimFrom(doc: StoredDocument, token: string, leaseUntil: number, offset: number): SdkResult<Claim | null> {
    const parsed = parseJob(doc);
    if (!parsed.ok) {
      return parsed;
    }
    return ok({ record: parsed.data.record, token, version: doc.updatedAt, leaseUntil, offset });
  }

  async #markInvalid(doc: StoredDocument): Promise<JobRunResult | null> {
    const updated = await this.#queue.collection.update(
      doc.id,
      { status: 'failed', due_at: null, lease_token: null, lease_until: null, last_error: 'Invalid job record.' },
      { expectedUpdatedAt: doc.updatedAt },
    );
    if (!updated.ok) {
      return null;
    }
    const name = typeof (doc.data as Record<string, unknown>)['name'] === 'string' ? String((doc.data as Record<string, unknown>)['name']) : '';
    return { id: doc.id, name, attempt: 0, outcome: 'invalid_record', error: 'Invalid job record.', nextRunAt: null };
  }

  async #exhaust(record: JobRecord, now: number): Promise<JobRunResult | null> {
    const error = `Lease expired after attempt ${record.attempt} of ${record.maxAttempts} before the job finished.`;
    const patch: JsonObject =
      record.intervalMs === null
        ? { status: 'failed', due_at: null, lease_token: null, lease_until: null, completed_at: now, last_error: error }
        : this.#reschedulePatch(record, now, error);
    const updated = await this.#queue.collection.update(record.id, patch, { expectedUpdatedAt: record.updatedAt });
    if (!updated.ok) {
      return null;
    }
    const next = record.intervalMs === null ? null : nextSlot(record.slotAt, record.intervalMs, now);
    return result(record, record.attempt, next === null ? 'failed' : 'rescheduled', error, next);
  }

  #reschedulePatch(record: JobRecord, now: number, error: string | null): JsonObject {
    const next = nextSlot(record.slotAt, record.intervalMs ?? 0, now);
    return {
      status: 'scheduled',
      run_at: next,
      slot_at: next,
      due_at: next,
      attempt: 0,
      lease_token: null,
      lease_until: null,
      last_error: error,
    };
  }

  async #execute(claim: Claim, shutdownSignal?: AbortSignal): Promise<JobRunResult> {
    const record = claim.record;
    const now = (): number => this.#clock() + claim.offset;
    const handler = this.#handlers.get(record.name);
    const controller = new AbortController();
    let version = claim.version;
    let leaseUntil = claim.leaseUntil;
    if (now() >= leaseUntil) {
      return this.#finish(result(record, record.attempt, 'lease_lost', null, null));
    }
    let lost = false;
    let chain: Promise<void> = Promise.resolve();
    let deadline: ReturnType<typeof setTimeout> | undefined;
    const armDeadline = (): void => {
      if (deadline !== undefined) {
        clearTimeout(deadline);
      }
      deadline = setTimeout(() => {
        lost = true;
        controller.abort(new Error('Job lease expired.'));
      }, Math.max(0, leaseUntil - now()));
      unrefTimer(deadline);
    };
    const beat = async (): Promise<void> => {
      if (lost || now() >= leaseUntil) {
        return;
      }
      const next = now() + this.leaseMs;
      const updated = await this.#queue.collection.update(
        record.id,
        { lease_until: next, due_at: next },
        { expectedUpdatedAt: version, signal: controller.signal },
      );
      if (lost) {
        return;
      }
      if (updated.ok) {
        version = updated.data.updatedAt;
        leaseUntil = next;
        armDeadline();
        return;
      }
      if (isConflict(updated.error) || isMissing(updated.error)) {
        lost = true;
        controller.abort(new Error('Job lease was lost.'));
        return;
      }
      this.#emit({ type: 'heartbeat_failed', id: record.id, error: updated.error });
    };
    armDeadline();
    const heartbeat = setInterval(() => {
      chain = chain.then(beat);
    }, Math.max(1_000, Math.floor(this.leaseMs / 3)));
    unrefTimer(heartbeat);
    const context: JobContext = {
      id: record.id,
      name: record.name,
      attempt: record.attempt,
      maxAttempts: record.maxAttempts,
      scheduledAt: record.slotAt,
      runs: record.runs,
      intervalMs: record.intervalMs,
      workerId: this.workerId,
      signal: controller.signal,
      leaseUntil: () => leaseUntil,
    };
    let failure: string | null = null;
    try {
      if (handler === undefined) {
        failure = `No handler is registered for job '${record.name}'.`;
      } else {
        await handler(record.payload as never, context);
      }
    } catch (error) {
      failure = truncateError(error);
    }
    clearInterval(heartbeat);
    await chain;
    if (deadline !== undefined) {
      clearTimeout(deadline);
    }
    if (lost || now() >= leaseUntil) {
      return this.#finish(await this.#classifyLost(record, claim.token, failure));
    }
    return this.#finish(await this.#complete(record, claim.token, version, failure, now(), shutdownSignal));
  }

  async #complete(
    record: JobRecord,
    token: string,
    version: string,
    failure: string | null,
    now: number,
    shutdownSignal?: AbortSignal,
  ): Promise<JobRunResult> {
    const release = { lease_token: null, lease_until: null, finished_token: token };
    let patch: JsonObject;
    let outcome: JobRunOutcome;
    let nextRunAt: number | null = null;
    if (failure === null) {
      if (record.intervalMs === null) {
        patch = { ...release, status: 'succeeded', due_at: null, completed_at: now, runs: record.runs + 1, last_error: null };
        outcome = 'succeeded';
      } else {
        nextRunAt = nextSlot(record.slotAt, record.intervalMs, now);
        patch = { ...this.#reschedulePatch(record, now, null), ...release, runs: record.runs + 1 };
        outcome = 'rescheduled';
      }
    } else if (record.attempt < record.maxAttempts) {
      nextRunAt = now + retryDelay(record, record.attempt);
      patch = { ...release, status: 'scheduled', run_at: nextRunAt, due_at: nextRunAt, last_error: failure };
      outcome = 'retry_scheduled';
    } else if (record.intervalMs === null) {
      patch = { ...release, status: 'failed', due_at: null, completed_at: now, last_error: failure };
      outcome = 'failed';
    } else {
      nextRunAt = nextSlot(record.slotAt, record.intervalMs, now);
      patch = { ...this.#reschedulePatch(record, now, failure), ...release };
      outcome = 'rescheduled';
    }
    let unknown = false;
    for (let attempt = 0; attempt < COMPLETION_ATTEMPTS; attempt++) {
      const updated = await this.#queue.collection.update(record.id, patch, { expectedUpdatedAt: version });
      if (updated.ok) {
        return result(record, record.attempt, outcome, failure, nextRunAt);
      }
      if (isConflict(updated.error) || isMissing(updated.error)) {
        const settled = await this.#queue.load(record.id);
        if (settled.ok && settled.data !== null && settled.data.finishedToken === token) {
          return result(record, record.attempt, outcome, failure, nextRunAt);
        }
        if (!settled.ok && unknown) {
          return result(record, record.attempt, 'completion_unknown', failure, null);
        }
        return this.#classifyLoaded(record, settled, failure);
      }
      unknown = isUnknownOutcome(updated.error);
      if (attempt + 1 < COMPLETION_ATTEMPTS) {
        await pause(100 * 2 ** attempt, shutdownSignal);
        if (shutdownSignal?.aborted === true) {
          break;
        }
      }
    }
    return result(record, record.attempt, 'completion_unknown', failure, null);
  }

  async #classifyLost(record: JobRecord, token: string, failure: string | null): Promise<JobRunResult> {
    const settled = await this.#queue.load(record.id);
    if (settled.ok && settled.data !== null && settled.data.finishedToken === token) {
      return result(record, record.attempt, 'lease_lost', failure, null);
    }
    return this.#classifyLoaded(record, settled, failure);
  }

  #classifyLoaded(
    record: JobRecord,
    settled: SdkResult<{ readonly record: JobRecord } | null>,
    failure: string | null,
  ): JobRunResult {
    if (settled.ok && (settled.data === null || settled.data.record.status === 'cancelled')) {
      return result(record, record.attempt, 'cancelled', failure, null);
    }
    return result(record, record.attempt, 'lease_lost', failure, null);
  }
}
