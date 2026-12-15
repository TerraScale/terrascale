import { unwrapItems, type RequestOptions, type RequestPath, type Transport } from './http.js';
import {
  configurationError,
  intInRange,
  invalid,
  MAX_QUEUE_BATCH,
  MAX_QUEUE_RECEIVE,
  MAX_QUEUE_WAIT_MS,
  MAX_VISIBILITY_SECONDS,
  resourcePath,
  toSendPayload,
  withSuffix,
} from './queue-payload.js';
import { consumeQueue, type QueueConsumeOptions, type QueueConsumeSummary, type QueueHandler } from './queue-consume.js';
import { fail, type SdkResult } from './result.js';
import type {
  QueueBatchMessage,
  QueueConfiguration,
  QueueDeadMessage,
  QueueDelivery,
  QueueLeaseRef,
  QueueMutation,
  QueueReplayed,
  QueueSendOptions,
  QueueSendPayload,
  QueueSent,
  QueueStats,
} from './types-queues.js';

export interface QueueSendRequestOptions extends QueueSendOptions, RequestOptions {}

export interface QueueReceiveOptions extends RequestOptions {
  readonly limit?: number;
  readonly waitMs?: number;
  readonly visibilitySeconds?: number;
}

export interface QueueRetryOptions extends RequestOptions {
  readonly delayMs?: number;
}

export interface QueueExtendOptions extends RequestOptions {
  readonly visibilitySeconds?: number;
}

export interface QueueMessage<T = unknown> extends QueueDelivery<T> {
  ack(options?: RequestOptions): Promise<SdkResult<QueueMutation>>;
  retry(options?: QueueRetryOptions): Promise<SdkResult<QueueMutation>>;
  extend(options?: QueueExtendOptions): Promise<SdkResult<QueueMutation>>;
}

const RECEIVE_TIMEOUT_MARGIN_MS = 10_000;

function sendOptionsOf(options: QueueSendRequestOptions | undefined): QueueSendOptions | undefined {
  if (options === undefined) {
    return undefined;
  }
  return {
    ...(options.delayMs === undefined ? {} : { delayMs: options.delayMs }),
    ...(options.deliverAt === undefined ? {} : { deliverAt: options.deliverAt }),
    ...(options.deduplicationId === undefined ? {} : { deduplicationId: options.deduplicationId }),
    ...(options.group === undefined ? {} : { group: options.group }),
  };
}

export class QueueHandle<T = unknown> {
  readonly name: string;
  readonly #transport: Transport;
  readonly #path: RequestPath;

  constructor(transport: Transport, queuesPath: RequestPath, name: string) {
    this.#transport = transport;
    this.name = name;
    this.#path = resourcePath(queuesPath, 'queue', name);
  }

  get path(): RequestPath {
    return this.#path;
  }

  send(body: T, options?: QueueSendRequestOptions): Promise<SdkResult<QueueSent>> {
    const payload = toSendPayload(body, sendOptionsOf(options));
    if (!payload.ok) {
      return Promise.resolve(payload);
    }
    return this.#transport.json<QueueSent>({
      method: 'POST',
      path: withSuffix(this.#path, '/send'),
      json: payload.data,
      idempotent: payload.data.deduplicationId !== undefined,
      options,
    });
  }

  async sendBatch(messages: readonly QueueBatchMessage<T>[], options?: RequestOptions): Promise<SdkResult<QueueSent[]>> {
    if (messages.length === 0 || messages.length > MAX_QUEUE_BATCH) {
      return fail(invalid(`A queue batch holds 1 to ${MAX_QUEUE_BATCH} messages.`));
    }
    const payloads: QueueSendPayload[] = [];
    let idempotent = true;
    for (const message of messages) {
      const payload = toSendPayload(message.body, message);
      if (!payload.ok) {
        return payload;
      }
      idempotent &&= payload.data.deduplicationId !== undefined;
      payloads.push(payload.data);
    }
    const result = await this.#transport.json<unknown>({
      method: 'POST',
      path: withSuffix(this.#path, '/batch'),
      json: { messages: payloads },
      idempotent,
      options,
    });
    return unwrapItems<QueueSent>(result, 'messages');
  }

  async receive(options?: QueueReceiveOptions): Promise<SdkResult<QueueMessage<T>[]>> {
    const problem =
      intInRange('limit', options?.limit, 1, MAX_QUEUE_RECEIVE) ??
      intInRange('waitMs', options?.waitMs, 0, MAX_QUEUE_WAIT_MS) ??
      intInRange('visibilitySeconds', options?.visibilitySeconds, 1, MAX_VISIBILITY_SECONDS);
    if (problem !== null) {
      return fail(problem);
    }
    const waitMs = options?.waitMs ?? 0;
    const requestOptions: RequestOptions | undefined =
      waitMs > 0 && options?.timeoutMs === undefined ? { ...options, timeoutMs: waitMs + RECEIVE_TIMEOUT_MARGIN_MS } : options;
    const result = await this.#transport.json<unknown>({
      method: 'POST',
      path: withSuffix(this.#path, '/receive'),
      json: {
        ...(options?.limit === undefined ? {} : { limit: options.limit }),
        ...(options?.waitMs === undefined ? {} : { waitMs: options.waitMs }),
        ...(options?.visibilitySeconds === undefined ? {} : { visibilitySeconds: options.visibilitySeconds }),
      },
      options: requestOptions,
    });
    const deliveries = unwrapItems<QueueDelivery<T>>(result, 'messages');
    if (!deliveries.ok) {
      return deliveries;
    }
    const messages: QueueMessage<T>[] = [];
    for (const delivery of deliveries.data) {
      messages.push(this.#bind(delivery));
    }
    return { ok: true, data: messages };
  }

  ack(message: QueueLeaseRef, options?: RequestOptions): Promise<SdkResult<QueueMutation>> {
    return this.#lease('/ack', message, {}, options);
  }

  retry(message: QueueLeaseRef, options?: QueueRetryOptions): Promise<SdkResult<QueueMutation>> {
    const delayMs = options?.delayMs;
    if (delayMs !== undefined && (!Number.isInteger(delayMs) || delayMs < 0)) {
      return Promise.resolve(fail(invalid('delayMs must be a non-negative integer.')));
    }
    return this.#lease('/retry', message, delayMs === undefined ? {} : { delayMs }, options);
  }

  extend(message: QueueLeaseRef, options?: QueueExtendOptions): Promise<SdkResult<QueueMutation>> {
    const seconds = options?.visibilitySeconds;
    const problem = intInRange('visibilitySeconds', seconds, 1, MAX_VISIBILITY_SECONDS);
    if (problem !== null) {
      return Promise.resolve(fail(problem));
    }
    return this.#lease('/extend', message, seconds === undefined ? {} : { visibilitySeconds: seconds }, options);
  }

  configure(configuration: QueueConfiguration, options?: RequestOptions): Promise<SdkResult<QueueStats>> {
    const problem = configurationError(configuration);
    if (problem !== null) {
      return Promise.resolve(fail(problem));
    }
    return this.#transport.json<QueueStats>({
      method: 'POST',
      path: withSuffix(this.#path, '/configure'),
      json: {
        ...(configuration.maxAttempts === undefined ? {} : { maxAttempts: configuration.maxAttempts }),
        ...(configuration.visibilitySeconds === undefined ? {} : { visibilitySeconds: configuration.visibilitySeconds }),
      },
      idempotent: true,
      options,
    });
  }

  listDead(options?: RequestOptions): Promise<SdkResult<QueueDeadMessage<T>[]>> {
    return this.#transport
      .json<unknown>({ method: 'GET', path: withSuffix(this.#path, '/dead'), options })
      .then((result) => unwrapItems<QueueDeadMessage<T>>(result, 'messages'));
  }

  replay(id: string, options?: RequestOptions): Promise<SdkResult<QueueReplayed>> {
    if (id === '') {
      return Promise.resolve(fail(invalid('Message id must not be empty.')));
    }
    return this.#transport.json<QueueReplayed>({ method: 'POST', path: withSuffix(this.#path, '/replay'), json: { id }, options });
  }

  consume(handler: QueueHandler<T>, options?: QueueConsumeOptions): Promise<SdkResult<QueueConsumeSummary>> {
    return consumeQueue(this, handler, options);
  }

  #lease(suffix: string, message: QueueLeaseRef, extra: object, options: RequestOptions | undefined): Promise<SdkResult<QueueMutation>> {
    if (message.id === '' || message.lease === '') {
      return Promise.resolve(fail(invalid('A queue message id and lease are required.')));
    }
    return this.#transport.json<QueueMutation>({
      method: 'POST',
      path: withSuffix(this.#path, suffix),
      json: { id: message.id, lease: message.lease, ...extra },
      options,
    });
  }

  #bind(delivery: QueueDelivery<T>): QueueMessage<T> {
    const ref: QueueLeaseRef = { id: delivery.id, lease: delivery.lease };
    return {
      ...delivery,
      ack: (options) => this.ack(ref, options),
      retry: (options) => this.retry(ref, options),
      extend: (options) => this.extend(ref, options),
    };
  }
}
