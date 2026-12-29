import { isRecord, type RequestOptions, type RequestPath, type Transport } from './http.js';
import {
  configurationError,
  intInRange,
  invalid,
  jsonStringLiteral,
  MAX_QUEUE_BATCH,
  MAX_QUEUE_RECEIVE,
  MAX_QUEUE_REPLAY_IDS,
  MAX_QUEUE_WAIT_MS,
  MAX_VISIBILITY_SECONDS,
  resourcePath,
  serializeBodyJson,
  serializeSendPayload,
  withSuffix,
} from './queue-payload.js';
import { consumeQueue, type QueueConsumeOptions, type QueueConsumeSummary, type QueueHandler } from './queue-consume.js';
import { fail, ok, type SdkResult } from './result.js';
import type {
  QueueAckBatchResponse,
  QueueBatchMessage,
  QueueConfiguration,
  QueueDeletedResponse,
  QueueDelivery,
  QueueLeaseRef,
  QueueMessageInfo,
  QueueMessagesResponse,
  QueueMessageState,
  QueueMutation,
  QueuePurgeResponse,
  QueuePurgeState,
  QueueReplayRequest,
  QueueReplayResponse,
  QueueSendOptions,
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
  readonly error?: string;
}

export interface QueueExtendOptions extends RequestOptions {
  readonly visibilitySeconds?: number;
}

export interface QueueListOptions extends RequestOptions {
  readonly limit?: number;
  readonly cursor?: string;
}

export interface QueueBrowseOptions extends RequestOptions {
  readonly state?: QueueMessageState;
  readonly limit?: number;
  readonly cursor?: string;
}

export interface QueueDeleteOptions extends RequestOptions {
  readonly force?: boolean;
}

export interface QueueMessage<T = unknown> extends QueueDelivery<T> {
  ack(options?: RequestOptions): Promise<SdkResult<QueueMutation>>;
  retry(options?: QueueRetryOptions): Promise<SdkResult<QueueMutation>>;
  extend(options?: QueueExtendOptions): Promise<SdkResult<QueueMutation>>;
}

const RECEIVE_TIMEOUT_MARGIN_MS = 10_000;
const MESSAGE_STATES = new Set<string>(['ready', 'delayed', 'in_flight', 'dead']);
const PURGE_STATES = new Set<string>(['ready', 'delayed', 'dead']);
const EMPTY_RECEIVE_BODY = '{}';

class BoundQueueMessage<T> implements QueueMessage<T> {
  readonly #queue: NativeQueueHandle<T>;
  readonly id: string;
  readonly lease: string;
  readonly body: T;
  readonly group?: string | null;
  readonly attempt: number;
  readonly enqueuedAt: string;
  readonly expiresAt: string;

  constructor(queue: NativeQueueHandle<T>, delivery: QueueDelivery<T>) {
    this.#queue = queue;
    this.id = delivery.id;
    this.lease = delivery.lease;
    this.body = delivery.body;
    if (delivery.group !== undefined) {
      this.group = delivery.group;
    }
    this.attempt = delivery.attempt;
    this.enqueuedAt = delivery.enqueuedAt;
    this.expiresAt = delivery.expiresAt;
  }

  ack(options?: RequestOptions): Promise<SdkResult<QueueMutation>> {
    return this.#queue.ack(this, options);
  }

  retry(options?: QueueRetryOptions): Promise<SdkResult<QueueMutation>> {
    return this.#queue.retry(this, options);
  }

  extend(options?: QueueExtendOptions): Promise<SdkResult<QueueMutation>> {
    return this.#queue.extend(this, options);
  }
}

export class NativeQueueHandle<T = unknown> {
  readonly name: string;
  readonly #transport: Transport;
  readonly #path: RequestPath;
  readonly #sendPath: RequestPath;
  readonly #batchPath: RequestPath;
  readonly #receivePath: RequestPath;
  readonly #ackPath: RequestPath;
  readonly #ackBatchPath: RequestPath;
  readonly #retryPath: RequestPath;
  readonly #extendPath: RequestPath;

  constructor(transport: Transport, queuesPath: RequestPath, name: string) {
    this.#transport = transport;
    this.name = name;
    const base = resourcePath(queuesPath, 'queue', name);
    this.#path = base;
    this.#sendPath = withSuffix(base, '/send');
    this.#batchPath = withSuffix(base, '/batch');
    this.#receivePath = withSuffix(base, '/receive');
    this.#ackPath = withSuffix(base, '/ack');
    this.#ackBatchPath = withSuffix(base, '/ack/batch');
    this.#retryPath = withSuffix(base, '/retry');
    this.#extendPath = withSuffix(base, '/extend');
  }

  get path(): RequestPath {
    return this.#path;
  }

  get(options?: RequestOptions): Promise<SdkResult<QueueStats>> {
    return this.#transport.json<QueueStats>({ method: 'GET', path: this.#path, options });
  }

  send(body: T, options?: QueueSendRequestOptions): Promise<SdkResult<QueueSent>> {
    const serialized = serializeSendPayload(body, options);
    if (!serialized.ok) {
      return Promise.resolve(serialized);
    }
    return this.#transport.fastPostJson<QueueSent>(this.#sendPath, serialized.data.json, serialized.data.idempotent, options);
  }

  async sendBatch(messages: readonly QueueBatchMessage<T>[], options?: RequestOptions): Promise<SdkResult<QueueSent[]>> {
    const count = messages.length;
    if (count === 0 || count > MAX_QUEUE_BATCH) {
      return fail(invalid(`A queue batch holds 1 to ${MAX_QUEUE_BATCH} messages.`));
    }
    let idempotent = true;
    let body = '{"messages":[';
    for (let i = 0; i < count; i++) {
      const message = messages[i]!;
      const serialized = serializeSendPayload(message.body, message);
      if (!serialized.ok) {
        return serialized;
      }
      idempotent &&= serialized.data.idempotent;
      if (i > 0) {
        body += ',';
      }
      body += serialized.data.json;
    }
    body += ']}';
    const result = await this.#transport.fastPostJson<unknown>(this.#batchPath, body, idempotent, options);
    if (!result.ok) {
      return result;
    }
    const data = result.data;
    if (isRecord(data) && Array.isArray(data['messages'])) {
      return ok(data['messages'] as QueueSent[]);
    }
    return fail(invalid('Expected a JSON object with a "messages" array.', 'parse_error'));
  }

  async sendBodiesBatch(bodies: readonly T[], options?: RequestOptions): Promise<SdkResult<QueueSent[]>> {
    const count = bodies.length;
    if (count === 0 || count > MAX_QUEUE_BATCH) {
      return fail(invalid(`A queue batch holds 1 to ${MAX_QUEUE_BATCH} messages.`));
    }
    let body = '{"messages":[';
    for (let i = 0; i < count; i++) {
      const encoded = serializeBodyJson(bodies[i]);
      if (!encoded.ok) {
        return encoded;
      }
      body += i > 0 ? ',{"body":' : '{"body":';
      body += encoded.data;
      body += '}';
    }
    body += ']}';
    const result = await this.#transport.fastPostJson<unknown>(this.#batchPath, body, false, options);
    if (!result.ok) {
      return result;
    }
    const data = result.data;
    if (isRecord(data) && Array.isArray(data['messages'])) {
      return ok(data['messages'] as QueueSent[]);
    }
    return fail(invalid('Expected a JSON object with a "messages" array.', 'parse_error'));
  }

  async receive(options?: QueueReceiveOptions): Promise<SdkResult<QueueMessage<T>[]>> {
    let limit: number | undefined;
    let waitMs: number | undefined;
    let visibilitySeconds: number | undefined;
    if (options !== undefined) {
      limit = options.limit;
      waitMs = options.waitMs;
      visibilitySeconds = options.visibilitySeconds;
      const problem =
        intInRange('limit', limit, 1, MAX_QUEUE_RECEIVE) ??
        intInRange('waitMs', waitMs, 0, MAX_QUEUE_WAIT_MS) ??
        intInRange('visibilitySeconds', visibilitySeconds, 1, MAX_VISIBILITY_SECONDS);
      if (problem !== null) {
        return fail(problem);
      }
    }
    let json: string;
    if (limit === undefined && waitMs === undefined && visibilitySeconds === undefined) {
      json = EMPTY_RECEIVE_BODY;
    } else {
      json = '{';
      let sep = '';
      if (limit !== undefined) {
        json += `"limit":${limit}`;
        sep = ',';
      }
      if (waitMs !== undefined) {
        json += `${sep}"waitMs":${waitMs}`;
        sep = ',';
      }
      if (visibilitySeconds !== undefined) {
        json += `${sep}"visibilitySeconds":${visibilitySeconds}`;
      }
      json += '}';
    }
    const requestOptions: RequestOptions | undefined =
      waitMs !== undefined && waitMs > 0 && options?.timeoutMs === undefined
        ? { ...options, timeoutMs: waitMs + RECEIVE_TIMEOUT_MARGIN_MS }
        : options;
    const result = await this.#transport.fastPostJson<unknown>(this.#receivePath, json, false, requestOptions);
    if (!result.ok) {
      return result;
    }
    const data = result.data;
    if (!isRecord(data) || !Array.isArray(data['messages'])) {
      return fail(invalid('Expected a JSON object with a "messages" array.', 'parse_error'));
    }
    const raw = data['messages'] as QueueDelivery<T>[];
    const messages = new Array<QueueMessage<T>>(raw.length);
    for (let i = 0; i < raw.length; i++) {
      messages[i] = new BoundQueueMessage(this, raw[i]!);
    }
    return ok(messages);
  }

  ack(message: QueueLeaseRef, options?: RequestOptions): Promise<SdkResult<QueueMutation>> {
    if (message.id === '' || message.lease === '') {
      return Promise.resolve(fail(invalid('A queue message id and lease are required.')));
    }
    const json = `{"id":${jsonStringLiteral(message.id)},"lease":${jsonStringLiteral(message.lease)}}`;
    return this.#transport.fastPostJson<QueueMutation>(this.#ackPath, json, false, options);
  }

  ackBatch(messages: readonly QueueLeaseRef[], options?: RequestOptions): Promise<SdkResult<QueueAckBatchResponse>> {
    const count = messages.length;
    if (count === 0 || count > MAX_QUEUE_BATCH) {
      return Promise.resolve(fail(invalid(`A queue ack batch holds 1 to ${MAX_QUEUE_BATCH} messages.`)));
    }
    let json = '{"messages":[';
    for (let i = 0; i < count; i++) {
      const m = messages[i]!;
      if (m.id === '' || m.lease === '') {
        return Promise.resolve(fail(invalid('A queue message id and lease are required.')));
      }
      if (i > 0) {
        json += ',';
      }
      json += `{"id":${jsonStringLiteral(m.id)},"lease":${jsonStringLiteral(m.lease)}}`;
    }
    json += ']}';
    return this.#transport.fastPostJson<QueueAckBatchResponse>(this.#ackBatchPath, json, false, options);
  }

  retry(message: QueueLeaseRef, options?: QueueRetryOptions): Promise<SdkResult<QueueMutation>> {
    if (message.id === '' || message.lease === '') {
      return Promise.resolve(fail(invalid('A queue message id and lease are required.')));
    }
    const delayMs = options?.delayMs;
    if (delayMs !== undefined && (!Number.isInteger(delayMs) || delayMs < 0)) {
      return Promise.resolve(fail(invalid('delayMs must be a non-negative integer.')));
    }
    let json = `{"id":${jsonStringLiteral(message.id)},"lease":${jsonStringLiteral(message.lease)}`;
    if (delayMs !== undefined) {
      json += `,"delayMs":${delayMs}`;
    }
    if (options?.error !== undefined) {
      json += `,"error":${jsonStringLiteral(options.error)}`;
    }
    json += '}';
    return this.#transport.fastPostJson<QueueMutation>(this.#retryPath, json, false, options);
  }

  extend(message: QueueLeaseRef, options?: QueueExtendOptions): Promise<SdkResult<QueueMutation>> {
    if (message.id === '' || message.lease === '') {
      return Promise.resolve(fail(invalid('A queue message id and lease are required.')));
    }
    const seconds = options?.visibilitySeconds;
    const problem = intInRange('visibilitySeconds', seconds, 1, MAX_VISIBILITY_SECONDS);
    if (problem !== null) {
      return Promise.resolve(fail(problem));
    }
    let json = `{"id":${jsonStringLiteral(message.id)},"lease":${jsonStringLiteral(message.lease)}`;
    if (seconds !== undefined) {
      json += `,"visibilitySeconds":${seconds}`;
    }
    json += '}';
    return this.#transport.fastPostJson<QueueMutation>(this.#extendPath, json, false, options);
  }

  configure(configuration: QueueConfiguration, options?: RequestOptions): Promise<SdkResult<QueueStats>> {
    const problem = configurationError(configuration);
    if (problem !== null) {
      return Promise.resolve(fail(problem));
    }
    return this.#transport.json<QueueStats>({
      method: 'PATCH',
      path: this.#path,
      json: {
        ...(configuration.maxAttempts === undefined ? {} : { maxAttempts: configuration.maxAttempts }),
        ...(configuration.visibilitySeconds === undefined ? {} : { visibilitySeconds: configuration.visibilitySeconds }),
      },
      idempotent: true,
      options,
    });
  }

  delete(options?: QueueDeleteOptions): Promise<SdkResult<QueueDeletedResponse>> {
    return this.#transport.json<QueueDeletedResponse>({
      method: 'DELETE',
      path: this.#path,
      query: options?.force ? { force: 'true' } : undefined,
      idempotent: true,
      options,
    });
  }

  listMessages(options?: QueueBrowseOptions): Promise<SdkResult<QueueMessagesResponse<T>>> {
    const state = options?.state ?? 'ready';
    if (!MESSAGE_STATES.has(state)) {
      return Promise.resolve(fail(invalid('state must be one of ready, delayed, in_flight or dead.')));
    }
    const problem = intInRange('limit', options?.limit, 1, 100);
    if (problem !== null) {
      return Promise.resolve(fail(problem));
    }
    return this.#transport.json<QueueMessagesResponse<T>>({
      method: 'GET',
      path: withSuffix(this.#path, '/messages'),
      query: {
        state,
        ...(options?.limit === undefined ? {} : { limit: String(options.limit) }),
        ...(options?.cursor === undefined ? {} : { cursor: options.cursor }),
      },
      options,
    });
  }

  getMessage(id: string, options?: RequestOptions): Promise<SdkResult<QueueMessageInfo<T>>> {
    if (id === '') {
      return Promise.resolve(fail(invalid('Message id must not be empty.')));
    }
    return this.#transport.json<QueueMessageInfo<T>>({
      method: 'GET',
      path: withSuffix(this.#path, `/messages/${encodeURIComponent(id)}`),
      options,
    });
  }

  replay(request: string | QueueReplayRequest, options?: RequestOptions): Promise<SdkResult<QueueReplayResponse>> {
    const body: QueueReplayRequest = typeof request === 'string' ? { id: request } : request;
    if ('id' in body) {
      if (body.id === '') {
        return Promise.resolve(fail(invalid('Message id must not be empty.')));
      }
    } else if ('ids' in body) {
      if (body.ids.length === 0 || body.ids.length > MAX_QUEUE_REPLAY_IDS) {
        return Promise.resolve(fail(invalid(`ids must contain 1 to ${MAX_QUEUE_REPLAY_IDS} message IDs.`)));
      }
    } else if (body.all !== true) {
      return Promise.resolve(fail(invalid('Supply exactly one of id, ids or all: true.')));
    }
    return this.#transport.json<QueueReplayResponse>({
      method: 'POST',
      path: withSuffix(this.#path, '/replay'),
      json: body,
      options,
    });
  }

  purge(state: QueuePurgeState, options?: RequestOptions): Promise<SdkResult<QueuePurgeResponse>> {
    if (!PURGE_STATES.has(state)) {
      return Promise.resolve(fail(invalid('state must be one of ready, delayed or dead.')));
    }
    return this.#transport.json<QueuePurgeResponse>({
      method: 'POST',
      path: withSuffix(this.#path, '/purge'),
      json: { state },
      options,
    });
  }

  consume(handler: QueueHandler<T>, options?: QueueConsumeOptions): Promise<SdkResult<QueueConsumeSummary>> {
    return consumeQueue(this, handler, options);
  }
}
