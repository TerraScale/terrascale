import { pathOf, type RequestOptions, type RequestPath, type Transport } from './http.js';
import { createSdkError, fail, ok, type SdkResult } from './result.js';
import type { JsonValue } from './types.js';

export type QueueJobStatus = 'pending' | 'leased' | 'completed' | 'cancelled' | 'failed';

export interface QueueJob {
  readonly id: string;
  readonly queue: string;
  readonly status: QueueJobStatus;
  readonly availableAt: string;
  readonly attempts: number;
  readonly createdAt: string;
  readonly completedAt?: string | null;
}

export interface JobLease<T = JsonValue> {
  readonly job: QueueJob;
  readonly receipt: string;
  readonly payload: NonNullable<T>;
  readonly expiresAt: string;
}

export interface EnqueueJobRequest<T = JsonValue> {
  readonly key: string;
  readonly payload: NonNullable<T>;
  readonly delaySeconds?: number;
}

export interface LeaseJobRequest {
  readonly seconds?: number;
}

export interface CompleteJobRequest {
  readonly receipt: string;
}

export interface ReleaseJobRequest extends CompleteJobRequest {
  readonly delaySeconds?: number;
}

export interface ProjectEmailRequest {
  readonly key: string;
  readonly to: string;
  readonly subject: string;
  readonly text: string;
  readonly delaySeconds?: number;
}

export class QueueClient<T = JsonValue> {
  readonly projectId: string;
  readonly name: string;
  readonly #transport: Transport;

  constructor(transport: Transport, projectId: string, name: string) {
    this.#transport = transport;
    this.projectId = projectId ?? '';
    this.name = name ?? '';
  }

  enqueue(input: EnqueueJobRequest<T>, options?: RequestOptions): Promise<SdkResult<QueueJob>> {
    return this.#transport.json<QueueJob>({ method: 'POST', path: this.#path('jobs'), json: input, idempotent: true, options });
  }

  get(id: string, options?: RequestOptions): Promise<SdkResult<QueueJob>> {
    return this.#transport.json<QueueJob>({ method: 'GET', path: this.#path('jobs', id), options });
  }

  async lease(input: LeaseJobRequest = {}, options?: RequestOptions): Promise<SdkResult<JobLease<T> | null>> {
    const result = await this.#transport.json<Partial<JobLease<T>>>({ method: 'POST', path: this.#path('lease'), json: input, options });
    if (!result.ok) {
      return result;
    }
    const lease = result.data;
    if (lease !== null && typeof lease === 'object' && !Array.isArray(lease)) {
      const { job, receipt, payload, expiresAt } = lease;
      if (job == null && receipt == null && payload == null && expiresAt == null) {
        return ok(null);
      }
      if (job?.status === 'leased' && typeof receipt === 'string' && payload != null && typeof expiresAt === 'string') {
        return ok({ job, receipt, payload, expiresAt });
      }
    }
    return fail(createSdkError('parse', 'invalid_json', 'Expected a job lease or an empty queue response.'));
  }

  complete(id: string, input: CompleteJobRequest, options?: RequestOptions): Promise<SdkResult<QueueJob>> {
    return this.#transport.json<QueueJob>({
      method: 'POST', path: this.#path('jobs', id, 'complete'), json: { receipt: input?.receipt }, idempotent: true, options,
    });
  }

  release(id: string, input: ReleaseJobRequest, options?: RequestOptions): Promise<SdkResult<QueueJob>> {
    return this.#transport.json<QueueJob>({
      method: 'POST', path: this.#path('jobs', id, 'release'),
      json: { receipt: input?.receipt, delaySeconds: input?.delaySeconds }, options,
    });
  }

  cancel(id: string, options?: RequestOptions): Promise<SdkResult<QueueJob>> {
    return this.#transport.json<QueueJob>({ method: 'POST', path: this.#path('jobs', id, 'cancel'), idempotent: true, options });
  }

  #path(...segments: string[]): RequestPath {
    return pathOf('projects', this.projectId, 'queues', this.name, ...segments);
  }
}

export class ProjectEmailClient {
  readonly projectId: string;
  readonly #transport: Transport;
  readonly #queue: QueueClient;

  constructor(transport: Transport, projectId: string) {
    this.projectId = projectId ?? '';
    this.#transport = transport;
    this.#queue = new QueueClient(transport, this.projectId, 'ts-email');
  }

  send(input: ProjectEmailRequest, options?: RequestOptions): Promise<SdkResult<QueueJob>> {
    return this.#transport.json<QueueJob>({
      method: 'POST', path: pathOf('projects', this.projectId, 'email'), json: input, idempotent: true, options,
    });
  }

  get(id: string, options?: RequestOptions): Promise<SdkResult<QueueJob>> {
    return this.#queue.get(id, options);
  }

  cancel(id: string, options?: RequestOptions): Promise<SdkResult<QueueJob>> {
    return this.#queue.cancel(id, options);
  }
}
